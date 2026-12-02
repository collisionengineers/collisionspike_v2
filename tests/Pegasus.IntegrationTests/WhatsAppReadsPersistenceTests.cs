using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Pegasus.Core.WhatsApp;
using Pegasus.Infrastructure.Persistence;

namespace Pegasus.IntegrationTests;

/// <summary>
/// What the Case page and the WhatsApp page read, against a real database:
/// the messages linked to a Case, the ones a contact's chats said, their
/// pages and chips, and which file may be opened.
/// </summary>
[Trait("Category", "SqlServer")]
public sealed class WhatsAppReadsPersistenceTests
{
    private const string ContactChat = "447700900301@s.whatsapp.net";
    private const string OtherChat = "447700900302@s.whatsapp.net";
    private static readonly DateTimeOffset At = new(2031, 5, 6, 10, 30, 0, TimeSpan.Zero);

    [Fact]
    public async Task ACasesMessagesArePagedNewestFirstWithTheirChipsAndAnEndedLinkIsNotOne()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var caseId = await SeedCaseAsync(database, 51);
        await ApplyAsync(
            database,
            Message("a1", ContactChat, At, "first") with { FreshRegistrations = ["AB12 CDE"] },
            Message("a2", ContactChat, At.AddMinutes(1), "second"),
            Message("b1", OtherChat, At.AddMinutes(2), "third"));
        await LinkAsync(database, caseId, "a1", automatic: true);
        await LinkAsync(database, caseId, "b1", automatic: false);
        await LinkAsync(database, caseId, "a2", automatic: false, ended: true);
        var reads = new EfWhatsAppReads(Factory(database));

        Assert.Equal(2, await reads.CountForCaseAsync(caseId, CancellationToken.None));
        Assert.Equal(0, await reads.CountForCaseAsync(Guid.NewGuid(), CancellationToken.None));
        var all = await reads.ListForCaseAsync(caseId, new(null, null, 10), CancellationToken.None);

        Assert.Equal(2, all.Count);
        Assert.Equal("third", all[0].Body);
        Assert.Equal("first", all[1].Body);
        Assert.Equal("Other garage", all[0].ChatName);
        Assert.Equal("A garage", all[1].ChatName);
        var chip = Assert.Single(all[1].Cases);
        Assert.Equal("QDOS31051", chip.CaseReference);
        Assert.True(chip.LinkedBySystem);
        Assert.False(Assert.Single(all[0].Cases).LinkedBySystem);
        Assert.Equal("AB12 CDE", Assert.Single(all[1].Registrations));

        var firstPage = await reads.ListForCaseAsync(caseId, new(null, null, 1), CancellationToken.None);
        var next = await reads.ListForCaseAsync(
            caseId, new(firstPage[0].TimestampUtc, firstPage[0].MessageId, 1), CancellationToken.None);
        Assert.Equal("third", Assert.Single(firstPage).Body);
        Assert.Equal("first", Assert.Single(next).Body);
        Assert.Empty(await reads.ListForCaseAsync(
            caseId, new(next[0].TimestampUtc, next[0].MessageId, 1), CancellationToken.None));
    }

    [Fact]
    public async Task AContactsFeedHoldsEveryMessageOfItsConfirmedChatsAndOnlyThose()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var caseId = await SeedCaseAsync(database, 52);
        var confirmed = await AddContactAsync(database, "Oakwood Repairs");
        var dismissed = await AddContactAsync(database, "Elsewhere Ltd");
        await ApplyAsync(
            database,
            Message("a1", ContactChat, At, "first"),
            Message("a2", ContactChat, At.AddMinutes(1), "second"),
            Message("b1", OtherChat, At.AddMinutes(2), "elsewhere"));
        await ConfirmChatAsync(database, ContactChat, confirmed, WhatsAppLinkStates.Confirmed);
        await ConfirmChatAsync(database, OtherChat, dismissed, WhatsAppLinkStates.Dismissed);
        await LinkAsync(database, caseId, "a1", automatic: false);
        var reads = new EfWhatsAppReads(Factory(database));

        var feed = await reads.ListFromContactAsync(confirmed, new(null, null, 10), CancellationToken.None);

        Assert.Equal(2, feed.Count);
        Assert.Equal("second", feed[0].Body);
        Assert.Equal("first", feed[1].Body);
        Assert.Empty(feed[0].Cases);
        Assert.Single(feed[1].Cases);
        Assert.Empty(await reads.ListFromContactAsync(dismissed, new(null, null, 10), CancellationToken.None));
    }

    [Fact]
    public async Task OnlyAKeptFileOfAMessageThatIsNotRevokedCanBeOpened()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        await ApplyAsync(
            database,
            Message("kept", ContactChat, At, null) with { MessageType = "image", FileHash = new string('A', 64), MimeType = "image/jpeg", FileName = "plate.jpg" },
            Message("not-kept", ContactChat, At.AddMinutes(1), null) with { MessageType = "image", FileHash = new string('B', 64) },
            Message("revoked", ContactChat, At.AddMinutes(2), null) with { MessageType = "image", FileHash = new string('C', 64), RevokedAtUtc = At.AddMinutes(3) });
        var store = new EfWhatsAppStore(Factory(database));
        await store.RecordStagedMediaAsync("kept", WhatsAppMediaKeys.KeyOf(new string('A', 64)), new string('A', 64), At, CancellationToken.None);
        await store.RecordStagedMediaAsync("revoked", WhatsAppMediaKeys.KeyOf(new string('C', 64)), new string('C', 64), At, CancellationToken.None);
        var reads = new EfWhatsAppReads(Factory(database));

        var reference = await reads.FindMediaAsync(await MessageIdAsync(database, "kept"), CancellationToken.None);

        Assert.Equal("image/jpeg", reference!.MimeType);
        Assert.Equal("plate.jpg", reference.FileName);
        Assert.Equal(WhatsAppMediaKeys.KeyOf(new string('A', 64)), reference.StorageKey);
        Assert.Null(await reads.FindMediaAsync(await MessageIdAsync(database, "not-kept"), CancellationToken.None));
        Assert.Null(await reads.FindMediaAsync(await MessageIdAsync(database, "revoked"), CancellationToken.None));
        Assert.Null(await reads.FindMediaAsync(Guid.NewGuid(), CancellationToken.None));
    }

    private static PooledDbContextFactory<PegasusDbContext> Factory(LocalDbTestDatabase database) =>
        new(new DbContextOptionsBuilder<PegasusDbContext>().UseSqlServer(database.ConnectionString).Options);

    private static async Task ApplyAsync(LocalDbTestDatabase database, params WhatsAppMessageInput[] messages) =>
        await new EfWhatsAppStore(Factory(database)).ApplyBatchAsync(
            new(
                Guid.NewGuid(), false, At,
                new WhatsAppHealthInput("OFFICE-PC", true, 1, 1, 1, 0, 0, 0, null, false, At, 1),
                null,
                [
                    new WhatsAppChatInput(ContactChat, "A garage", false, null, null, null, null, null, false, At, 0, 0, null, false, false),
                    new WhatsAppChatInput(OtherChat, "Other garage", false, null, null, null, null, null, false, At, 0, 0, null, false, false)
                ],
                null,
                messages,
                null,
                null,
                null),
            WhatsAppOwnNumbers.None,
            At,
            CancellationToken.None);

    private static WhatsAppMessageInput Message(string id, string chatJid, DateTimeOffset at, string? body) =>
        new(
            id, null, chatJid, false, null, null, null, at, "chat", null, null, false, body, null, null,
            null, null, null, false, null, null, null, null, null, null, null, null, null);

    private static Task<Guid> MessageIdAsync(LocalDbTestDatabase database, string providerMessageId) =>
        database.ScalarAsync<Guid>($"SELECT Id FROM RetainedWhatsAppMessages WHERE ProviderMessageId = N'{providerMessageId}'");

    private static async Task LinkAsync(
        LocalDbTestDatabase database, Guid caseId, string providerMessageId, bool automatic, bool ended = false)
    {
        var messageId = await MessageIdAsync(database, providerMessageId);
        await using var context = await database.CreateContextAsync();
        context.Add(new WhatsAppMessageCaseLinkEntity
        {
            Id = Guid.NewGuid(),
            MessageId = messageId,
            CaseId = caseId,
            LinkedByActor = automatic ? EfWhatsAppCaseAssociationStore.SystemActorId : "staff-1",
            LinkedAtUtc = At,
            LinkReason = "staff",
            OperationKey = "key-" + providerMessageId,
            UnlinkedAtUtc = ended ? At.AddMinutes(5) : null,
            UnlinkedByActor = ended ? "staff-1" : null,
            UnlinkReason = ended ? "wrong Case" : null
        });
        await context.SaveChangesAsync();
    }

    private static async Task<Guid> AddContactAsync(LocalDbTestDatabase database, string name)
    {
        await using var context = await database.CreateContextAsync();
        var id = Guid.NewGuid();
        context.Add(new OrganizationEntity { Role = "repairer", Id = id, Name = name, Active = true, Version = 0 });
        await context.SaveChangesAsync();
        return id;
    }

    private static async Task ConfirmChatAsync(
        LocalDbTestDatabase database, string chatJid, Guid organizationId, string state)
    {
        var chatId = await database.ScalarAsync<Guid>($"SELECT Id FROM WhatsAppChats WHERE ChatJid = N'{chatJid}'");
        await using var context = await database.CreateContextAsync();
        context.Add(new WhatsAppChatContactLinkEntity
        {
            Id = Guid.NewGuid(),
            ChatId = chatId,
            OrganizationId = organizationId,
            State = state,
            EvidenceKind = WhatsAppLinkEvidence.Staff,
            CreatedAtUtc = At,
            OperationKey = "chat-" + chatJid,
            Version = 1
        });
        await context.SaveChangesAsync();
    }

    /// <summary>A QDOS Case with no workflow: enough to be named on a link.</summary>
    private static async Task<Guid> SeedCaseAsync(LocalDbTestDatabase database, int sequence)
    {
        await using var context = await database.CreateContextAsync();
        var principal = await SeededPrincipals.QdosAsync(context);
        var id = Guid.NewGuid();
        context.Add(new CaseEntity
        {
            Id = id,
            PrincipalId = principal.Id,
            SequenceLineageId = principal.SequenceLineageId,
            Year = 2031,
            Sequence = sequence,
            Reference = $"QDOS31{sequence:000}",
            Type = "inspection",
            InitialState = "NotReady",
            CustodyState = "confirmed",
            CreatedAtUtc = At,
            ConcurrencyToken = Guid.NewGuid()
        });
        await context.SaveChangesAsync();
        return id;
    }
}
