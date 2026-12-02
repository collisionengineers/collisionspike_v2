using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Pegasus.Core.Identity;
using Pegasus.Core.WhatsApp;
using Pegasus.Infrastructure.Persistence;

namespace Pegasus.IntegrationTests;

/// <summary>
/// The chat-to-contact links against a real database: what the hourly pass
/// offers, how an Administrator's decisions move a link and what each
/// leaves in history, and what a confirmed link changes for the reader.
/// </summary>
[Trait("Category", "SqlServer")]
public sealed class WhatsAppContactLinkPersistenceTests
{
    private const string DirectChatJid = "441234567890@s.whatsapp.net";
    private const string GroupJid = "120363043077428456@g.us";
    private static readonly DateTimeOffset At = new(2031, 5, 6, 10, 30, 0, TimeSpan.Zero);
    private static readonly WhatsAppOwnNumbers Own = new("07700 900123".Split(';'));
    private static readonly ActionActor Administrator = ActionActor.Staff(Guid.NewGuid(), [StaffRole.Administrator]);

    [Fact]
    public async Task ThePassOffersAMatchOnceWithHistoryAndAdministratorsDecisionsMoveItThroughItsStates()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var oakwoodId = await AddContactAsync(database, "Oakwood Repairs", "01234 567890", "repairer");
        var chatId = await SeedChatsAsync(database);
        var pass = new SuggestWhatsAppContactLinks(LinksOf(database), Own, new FixedTimeProvider(At));

        Assert.Equal(1, await pass.ExecuteAsync(CancellationToken.None));
        Assert.Equal(0, await pass.ExecuteAsync(CancellationToken.None));
        var suggested = await ReadLinkAsync(database);
        Assert.Equal((chatId, oakwoodId), (suggested.ChatId, suggested.OrganizationId));
        Assert.Equal(WhatsAppLinkStates.Suggested, suggested.State);
        Assert.Equal(WhatsAppLinkEvidence.Phone, suggested.EvidenceKind);
        Assert.Equal("phone=441234567890", suggested.EvidenceSummary);
        Assert.Equal(1L, suggested.Version);
        Assert.Equal(1, await HistoryCountAsync(database, suggested.Id, "whatsapp_link_suggested"));

        var decide = new DecideWhatsAppChatContactLink(LinksOf(database), new FixedTimeProvider(At));
        var confirmed = await decide.ExecuteAsync(
            Decision(chatId, oakwoodId, WhatsAppLinkAction.Confirm, 1, "confirm-1"), CancellationToken.None);
        Assert.Equal((WhatsAppLinkStates.Confirmed, 2L, false), (confirmed.State, confirmed.Version, confirmed.Replayed));
        var replay = await decide.ExecuteAsync(
            Decision(chatId, oakwoodId, WhatsAppLinkAction.Confirm, 1, "confirm-1"), CancellationToken.None);
        Assert.Equal((2L, true), (replay.Version, replay.Replayed));
        var stored = await ReadLinkAsync(database);
        Assert.Equal(Administrator.SubjectId, stored.DecidedByActor);
        Assert.Equal(At, stored.DecidedAtUtc);
        Assert.Equal(1, await HistoryCountAsync(database, stored.Id, "whatsapp_link_confirmed"));

        Assert.Equal(
            WhatsAppLinkError.StaleVersion,
            await ErrorAsync(() => decide.ExecuteAsync(
                Decision(chatId, oakwoodId, WhatsAppLinkAction.Unlink, 1, "unlink-stale"), CancellationToken.None)));
        var unlinked = await decide.ExecuteAsync(
            Decision(chatId, oakwoodId, WhatsAppLinkAction.Unlink, 2, "unlink-1"), CancellationToken.None);
        Assert.Equal((WhatsAppLinkStates.Dismissed, 3L), (unlinked.State, unlinked.Version));
        Assert.Equal(0, await pass.ExecuteAsync(CancellationToken.None));
        Assert.Equal(1, await database.ScalarAsync<int>("SELECT COUNT(*) FROM WhatsAppChatContactLinks"));

        var again = await decide.ExecuteAsync(
            Decision(chatId, oakwoodId, WhatsAppLinkAction.Confirm, 3, "confirm-2"), CancellationToken.None);
        Assert.Equal((WhatsAppLinkStates.Confirmed, 4L), (again.State, again.Version));
        Assert.Equal(
            4,
            await database.ScalarAsync<int>(
                $"SELECT COUNT(*) FROM ActionHistory WHERE AggregateType = N'whatsapp_chat_contact_link' AND AggregateId = N'{stored.Id:D}' AND PolicyVersion = N'whatsapp-chat-contact-links/v1'"));
    }

    [Fact]
    public async Task AChatKnownOnlyByAnLidIdIsMatchedByTheNumberTheReaderMappedItTo()
    {
        const string lidJid = "9988776655@lid";
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var oakwoodId = await AddContactAsync(database, "Oakwood Repairs", "01234 567890", "repairer");
        await new EfWhatsAppStore(Factory(database)).ApplyBatchAsync(
            new(
                Guid.NewGuid(), false, At,
                new WhatsAppHealthInput("OFFICE-PC", true, 1, 1, 1, 0, 0, 0, null, false, At, 1),
                [new WhatsAppIdentityInput(lidJid, "441234567890@s.whatsapp.net", "441234567890", null, null, null, false)],
                [Chat(lidJid, "A caller", false)],
                null, null, null, null, null),
            Own,
            At,
            CancellationToken.None);
        await using (var context = await database.CreateContextAsync())
        {
            await context.Database.ExecuteSqlRawAsync("UPDATE WhatsAppChats SET CounterpartyPhoneNormalized = NULL");
        }

        var pass = new SuggestWhatsAppContactLinks(LinksOf(database), Own, new FixedTimeProvider(At));

        Assert.Equal(1, await pass.ExecuteAsync(CancellationToken.None));
        var link = await ReadLinkAsync(database);
        Assert.Equal(oakwoodId, link.OrganizationId);
        Assert.Equal("phone=441234567890", link.EvidenceSummary);
    }

    [Fact]
    public async Task AChatHasAtMostOneConfirmedContactOfEachTypeAndEveryRefusalSaysWhy()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var firstRepairer = await AddContactAsync(database, "First Repairs", null, "repairer");
        var secondRepairer = await AddContactAsync(database, "Second Repairs", null, "repairer");
        var claimSource = await AddContactAsync(database, "Claims Ltd", null, "claim_source");
        var retired = await AddContactAsync(database, "Retired Repairs", null, "repairer", active: false);
        var chatId = await SeedChatsAsync(database);
        var decide = new DecideWhatsAppChatContactLink(LinksOf(database), new FixedTimeProvider(At));

        var made = await decide.ExecuteAsync(
            Decision(chatId, firstRepairer, WhatsAppLinkAction.Confirm, null, "a-1", "handler at the firm"), CancellationToken.None);
        Assert.Equal((WhatsAppLinkStates.Confirmed, 1L), (made.State, made.Version));
        var link = await database.ScalarAsync<string>(
            $"SELECT EvidenceKind + N'|' + RelationshipNote FROM WhatsAppChatContactLinks WHERE OrganizationId = '{firstRepairer:D}'");
        Assert.Equal("staff|handler at the firm", link);

        await decide.ExecuteAsync(Decision(chatId, claimSource, WhatsAppLinkAction.Confirm, null, "a-2"), CancellationToken.None);
        Assert.Equal(
            WhatsAppLinkError.RoleAlreadyLinked,
            await ErrorAsync(() => decide.ExecuteAsync(
                Decision(chatId, secondRepairer, WhatsAppLinkAction.Confirm, null, "a-3"), CancellationToken.None)));
        Assert.Equal(
            WhatsAppLinkError.ContactNotFound,
            await ErrorAsync(() => decide.ExecuteAsync(
                Decision(chatId, retired, WhatsAppLinkAction.Confirm, null, "a-4"), CancellationToken.None)));
        Assert.Equal(
            WhatsAppLinkError.ContactNotFound,
            await ErrorAsync(() => decide.ExecuteAsync(
                Decision(chatId, Guid.NewGuid(), WhatsAppLinkAction.Confirm, null, "a-5"), CancellationToken.None)));
        Assert.Equal(
            WhatsAppLinkError.ChatNotFound,
            await ErrorAsync(() => decide.ExecuteAsync(
                Decision(Guid.NewGuid(), firstRepairer, WhatsAppLinkAction.Confirm, null, "a-6"), CancellationToken.None)));
        Assert.Equal(
            WhatsAppLinkError.LinkNotFound,
            await ErrorAsync(() => decide.ExecuteAsync(
                Decision(chatId, secondRepairer, WhatsAppLinkAction.Unlink, 1, "a-7"), CancellationToken.None)));
        Assert.Equal(
            WhatsAppLinkError.InvalidTransition,
            await ErrorAsync(() => decide.ExecuteAsync(
                Decision(chatId, firstRepairer, WhatsAppLinkAction.Dismiss, 1, "a-8"), CancellationToken.None)));
        Assert.Equal(
            WhatsAppLinkError.OperationConflict,
            await ErrorAsync(() => decide.ExecuteAsync(
                Decision(chatId, firstRepairer, WhatsAppLinkAction.Unlink, 1, "a-1"), CancellationToken.None)));
        Assert.Equal(2, await database.ScalarAsync<int>("SELECT COUNT(*) FROM WhatsAppChatContactLinks"));
    }

    [Fact]
    public async Task ANoteIsChangedAndClearedInAnyStateAndASuggestionIsDismissedOnce()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var oakwoodId = await AddContactAsync(database, "Oakwood Repairs", "01234 567890", "repairer");
        var chatId = await SeedChatsAsync(database);
        await new SuggestWhatsAppContactLinks(LinksOf(database), Own, new FixedTimeProvider(At)).ExecuteAsync(CancellationToken.None);
        var decide = new DecideWhatsAppChatContactLink(LinksOf(database), new FixedTimeProvider(At));

        var noted = await decide.ExecuteAsync(
            Decision(chatId, oakwoodId, WhatsAppLinkAction.SetNote, 1, "n-1", "  the estimator  "), CancellationToken.None);
        Assert.Equal((WhatsAppLinkStates.Suggested, 2L), (noted.State, noted.Version));
        Assert.Equal("the estimator", (await ReadLinkAsync(database)).RelationshipNote);

        var cleared = await decide.ExecuteAsync(
            Decision(chatId, oakwoodId, WhatsAppLinkAction.SetNote, 2, "n-2", " "), CancellationToken.None);
        Assert.Equal(3L, cleared.Version);
        Assert.Null((await ReadLinkAsync(database)).RelationshipNote);

        var dismissed = await decide.ExecuteAsync(
            Decision(chatId, oakwoodId, WhatsAppLinkAction.Dismiss, 3, "n-3"), CancellationToken.None);
        Assert.Equal((WhatsAppLinkStates.Dismissed, 4L), (dismissed.State, dismissed.Version));
        Assert.Equal(
            WhatsAppLinkError.InvalidTransition,
            await ErrorAsync(() => decide.ExecuteAsync(
                Decision(chatId, oakwoodId, WhatsAppLinkAction.Dismiss, 4, "n-4"), CancellationToken.None)));
    }

    [Fact]
    public async Task AChatsFilesAreWantedOnlyWhileItsLinkIsConfirmed()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var oakwoodId = await AddContactAsync(database, "Oakwood Repairs", "01234 567890", "repairer");
        var chatId = await SeedChatsAsync(database);
        var decide = new DecideWhatsAppChatContactLink(LinksOf(database), new FixedTimeProvider(At));
        var store = new EfWhatsAppStore(Factory(database));

        Assert.Empty((await store.GetInstructionsAsync(CancellationToken.None)).MediaEligibleChatJids);
        await decide.ExecuteAsync(Decision(chatId, oakwoodId, WhatsAppLinkAction.Confirm, null, "w-1"), CancellationToken.None);
        Assert.Equal(DirectChatJid, Assert.Single((await store.GetInstructionsAsync(CancellationToken.None)).MediaEligibleChatJids));
        await decide.ExecuteAsync(Decision(chatId, oakwoodId, WhatsAppLinkAction.Unlink, 1, "w-2"), CancellationToken.None);
        Assert.Empty((await store.GetInstructionsAsync(CancellationToken.None)).MediaEligibleChatJids);
    }

    [Fact]
    public async Task TwoMembersAConfirmedGroupAlsoHasSuggestTheContactForANewGroup()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var oakwoodId = await AddContactAsync(database, "Oakwood Repairs", null, "repairer");
        await new EfWhatsAppStore(Factory(database)).ApplyBatchAsync(
            Batch(
                [Chat(GroupJid, "Oakwood chat", true), Chat("120363000000000001@g.us", "New group", true)],
                [
                    Roster(GroupJid, "447700900001", "447700900002", "447700900123"),
                    Roster("120363000000000001@g.us", "447700900001", "447700900002", "447700900009")
                ]),
            Own,
            At,
            CancellationToken.None);
        var oakwoodChat = await database.ScalarAsync<Guid>($"SELECT Id FROM WhatsAppChats WHERE ChatJid = N'{GroupJid}'");
        var decide = new DecideWhatsAppChatContactLink(LinksOf(database), new FixedTimeProvider(At));
        await decide.ExecuteAsync(Decision(oakwoodChat, oakwoodId, WhatsAppLinkAction.Confirm, null, "s-1"), CancellationToken.None);

        var added = await new SuggestWhatsAppContactLinks(LinksOf(database), Own, new FixedTimeProvider(At))
            .ExecuteAsync(CancellationToken.None);

        Assert.Equal(1, added);
        Assert.Equal(
            "shared_members|shared_members=2",
            await database.ScalarAsync<string>(
                "SELECT EvidenceKind + N'|' + EvidenceSummary FROM WhatsAppChatContactLinks WHERE State = N'Suggested'"));
    }

    private static WhatsAppLinkDecision Decision(
        Guid chatId,
        Guid organizationId,
        WhatsAppLinkAction action,
        long? expectedVersion,
        string key,
        string? note = null) =>
        new(Administrator, chatId, organizationId, action, expectedVersion, note, key);

    private static async Task<WhatsAppLinkError> ErrorAsync(Func<Task> action) =>
        (await Assert.ThrowsAsync<WhatsAppLinkException>(action)).Error;

    private static PooledDbContextFactory<PegasusDbContext> Factory(LocalDbTestDatabase database) =>
        new(new DbContextOptionsBuilder<PegasusDbContext>().UseSqlServer(database.ConnectionString).Options);

    private static EfWhatsAppContactLinks LinksOf(LocalDbTestDatabase database) => new(Factory(database));

    private static async Task<Guid> AddContactAsync(
        LocalDbTestDatabase database, string name, string? telephone, string role, bool active = true)
    {
        await using var context = await database.CreateContextAsync();
        var id = Guid.NewGuid();
        context.Add(new OrganizationEntity
        {
            Role = role, Id = id, Name = name, Telephone = telephone, Active = active, Version = 0
        });
        await context.SaveChangesAsync();
        return id;
    }

    /// <summary>A one-to-one chat with the number 01234 567890 and a group, both read in a batch.</summary>
    private static async Task<Guid> SeedChatsAsync(LocalDbTestDatabase database)
    {
        await new EfWhatsAppStore(Factory(database)).ApplyBatchAsync(
            Batch(
                [
                    new WhatsAppChatInput(
                        DirectChatJid, "A caller", false, "441234567890", null, null, null, null, false, At, 0, 0, null, false, false),
                    Chat(GroupJid, "Unrelated", true)
                ],
                []),
            Own,
            At,
            CancellationToken.None);
        return await database.ScalarAsync<Guid>($"SELECT Id FROM WhatsAppChats WHERE ChatJid = N'{DirectChatJid}'");
    }

    private static WhatsAppIngestBatch Batch(
        IReadOnlyList<WhatsAppChatInput> chats, IReadOnlyList<WhatsAppRosterInput> rosters) =>
        new(
            Guid.NewGuid(), false, At,
            new WhatsAppHealthInput("OFFICE-PC", true, 1, 1, 1, 0, 0, 0, null, false, At, 1),
            null, chats, rosters, null, null, null, null);

    private static WhatsAppChatInput Chat(string jid, string name, bool isGroup) =>
        new(jid, name, isGroup, null, null, null, null, null, false, At, 0, 0, null, false, false);

    private static WhatsAppRosterInput Roster(string groupJid, params string[] phones) =>
        new(
            groupJid,
            true,
            [.. phones.Select(phone => new WhatsAppParticipantInput(phone + "@s.whatsapp.net", phone, phone, false, false))]);

    private static async Task<WhatsAppChatContactLinkEntity> ReadLinkAsync(LocalDbTestDatabase database)
    {
        await using var context = await database.CreateContextAsync();
        return await context.Set<WhatsAppChatContactLinkEntity>().AsNoTracking().SingleAsync();
    }

    private static Task<int> HistoryCountAsync(LocalDbTestDatabase database, Guid linkId, string eventKind) =>
        database.ScalarAsync<int>(
            $"SELECT COUNT(*) FROM ActionHistory WHERE AggregateType = N'whatsapp_chat_contact_link' AND AggregateId = N'{linkId:D}' AND EventKind = N'{eventKind}'");

    private sealed class FixedTimeProvider(DateTimeOffset utcNow) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => utcNow;
    }
}
