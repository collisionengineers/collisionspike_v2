using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Pegasus.Core.Cases;
using Pegasus.Core.Identity;
using Pegasus.Core.WhatsApp;
using Pegasus.Infrastructure.Persistence;

namespace Pegasus.IntegrationTests;

/// <summary>
/// Which Case a WhatsApp message is linked to by the sweep and by staff,
/// against a real database: the signals, a link staff ended staying ended,
/// and the history each link leaves on its Case.
/// </summary>
[Trait("Category", "SqlServer")]
public sealed class WhatsAppCaseAssociationPersistenceTests
{
    private const string ChatJid = "447700900200@s.whatsapp.net";
    private const string Author = "447700900200@s.whatsapp.net";
    private static readonly DateTimeOffset At = new(2031, 5, 6, 10, 30, 0, TimeSpan.Zero);
    private static readonly ActionActor Staff = ActionActor.Staff(Guid.NewGuid(), [StaffRole.User]);

    [Fact]
    public async Task AMessageNamingOneOpenCasesRegistrationIsLinkedOnceWithItsHistoryAndOthersAreLeftAlone()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var caseId = await SeedCaseAsync(database, 1, registration: "AB12 CDE");
        await ApplyAsync(
            database,
            Message("m-plate", At, "Hi, the car is AB12 CDE, thanks"),
            Message("m-chatter", At.AddMinutes(10), "no plate here"),
            Message("m-revoked", At.AddMinutes(20), "AB12 CDE") with { RevokedAtUtc = At.AddMinutes(21) });
        var sweep = SweepOf(database);

        Assert.Equal(new WhatsAppAssociationSummary(2, 1), await sweep.ExecuteAsync(100, CancellationToken.None));
        Assert.Equal(new WhatsAppAssociationSummary(1, 0), await sweep.ExecuteAsync(100, CancellationToken.None));

        var link = Assert.Single(await LinksOfAsync(database, "m-plate"));
        Assert.Equal(caseId, link.CaseId);
        Assert.Equal("whatsapp-association", link.LinkedByActor);
        Assert.Equal("vehicle_registration", link.LinkReason);
        Assert.Equal(WhatsAppCaseAssociationPolicy.PolicyKey, link.PolicyKey);
        Assert.Equal(1, await database.ScalarAsync<int>("SELECT COUNT(*) FROM WhatsAppMessageCaseLinks"));
        Assert.Equal(
            1,
            await database.ScalarAsync<int>(
                $"SELECT COUNT(*) FROM ActionHistory WHERE AggregateType = N'case' AND AggregateId = N'{caseId:D}' AND EventKind = N'whatsapp_message_linked' AND PolicyVersion = N'whatsapp-case-association/v1'"));
    }

    [Fact]
    public async Task ACaseTwoCasesShareWaitsUntilAReferenceNamesOneOfThem()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var first = await SeedCaseAsync(database, 11, registration: "XY34 ZZZ");
        await SeedCaseAsync(database, 12, registration: "XY34 ZZZ", claimToken: "CLAIM-48450");
        await ApplyAsync(
            database,
            Message("m-shared", At, "it is XY34 ZZZ"),
            Message("m-reference", At.AddMinutes(10), "QDOS31011 is XY34 ZZZ"),
            Message("m-claim", At.AddMinutes(20), "ref CLAIM-48450, plate XY34 ZZZ"));

        await SweepOf(database).ExecuteAsync(100, CancellationToken.None);

        Assert.Empty(await LinksOfAsync(database, "m-shared"));
        var byReference = Assert.Single(await LinksOfAsync(database, "m-reference"));
        Assert.Equal(first, byReference.CaseId);
        Assert.Equal("case_or_claim_reference,vehicle_registration", byReference.LinkReason);
        var byClaim = Assert.Single(await LinksOfAsync(database, "m-claim"));
        Assert.NotEqual(first, byClaim.CaseId);
    }

    [Fact]
    public async Task AQuotedReplyAnAlbumAndASendersBurstFollowTheMessagesAlreadyLinked()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var caseId = await SeedCaseAsync(database, 21, registration: "CD56 EFG");
        await ApplyAsync(
            database,
            Message("m-1", At, "CD56 EFG") with { AuthorJid = Author },
            Message("m-burst", At.AddSeconds(20), null) with { AuthorJid = Author, MessageType = "image" },
            Message("m-late", At.AddSeconds(200), null) with { AuthorJid = Author, MessageType = "image" },
            Message("m-reply", At.AddMinutes(10), "yes please") with { QuotedStanzaId = "m-1", AuthorJid = "other@s.whatsapp.net" },
            Message("m-album-1", At.AddMinutes(60), "CD56 EFG") with { ParentAlbumMessageKey = "ALB1", AuthorJid = Author },
            Message("m-album-2", At.AddMinutes(90), null) with { ParentAlbumMessageKey = "ALB1", AuthorJid = "other@s.whatsapp.net", MessageType = "image" });

        var summary = await SweepOf(database).ExecuteAsync(100, CancellationToken.None);

        Assert.Equal(new WhatsAppAssociationSummary(6, 5), summary);
        Assert.Equal("quoted_reply", Assert.Single(await LinksOfAsync(database, "m-reply")).LinkReason);
        Assert.Equal("burst_or_album_sibling", Assert.Single(await LinksOfAsync(database, "m-burst")).LinkReason);
        Assert.Equal("burst_or_album_sibling", Assert.Single(await LinksOfAsync(database, "m-album-2")).LinkReason);
        Assert.Empty(await LinksOfAsync(database, "m-late"));
        await using var reading = await database.CreateContextAsync();
        Assert.All(
            await reading.Set<WhatsAppMessageCaseLinkEntity>().AsNoTracking().ToListAsync(),
            item => Assert.Equal(caseId, item.CaseId));
    }

    [Fact]
    public async Task AReplyQuotesTheBareStanzaIdOfAMessageStoredUnderItsFullKey()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var caseId = await SeedCaseAsync(database, 41, registration: "MN12 OPQ");
        var plain = "false_" + ChatJid + "_3EB0AAA";
        var withAuthor = "false_120363043077428456@g.us_3EB0CCC_" + Author;
        await ApplyAsync(
            database,
            Message(plain, At, "MN12 OPQ"),
            Message(withAuthor, At.AddMinutes(5), "MN12 OPQ"),
            Message("r-plain", At.AddMinutes(10), "yes") with { QuotedStanzaId = "3EB0AAA", AuthorJid = "other@s.whatsapp.net" },
            Message("r-author", At.AddMinutes(20), "yes") with { QuotedStanzaId = "3EB0CCC", AuthorJid = "other@s.whatsapp.net" },
            Message("r-partial", At.AddMinutes(30), "yes") with { QuotedStanzaId = "3EB0", AuthorJid = "other@s.whatsapp.net" });

        await SweepOf(database).ExecuteAsync(100, CancellationToken.None);

        Assert.Equal("quoted_reply", Assert.Single(await LinksOfAsync(database, "r-plain")).LinkReason);
        Assert.Equal("quoted_reply", Assert.Single(await LinksOfAsync(database, "r-author")).LinkReason);
        Assert.Empty(await LinksOfAsync(database, "r-partial"));
        Assert.Equal(caseId, Assert.Single(await LinksOfAsync(database, "r-plain")).CaseId);
    }

    [Fact]
    public async Task AMessageStaffUnlinkedIsNeverLinkedAgainByTheSweepButStaffMayLinkItAgain()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var caseId = await SeedCaseAsync(database, 31, registration: "GH78 IJK");
        var otherCaseId = await SeedCaseAsync(database, 32);
        await ApplyAsync(database, Message("m-1", At, "GH78 IJK is the car"));
        var messageId = await MessageIdAsync(database, "m-1");
        var store = new EfWhatsAppCaseAssociationStore(Factory(database));
        var link = new LinkWhatsAppMessagesToCase(store, new FixedTimeProvider(At));
        var unlink = new UnlinkWhatsAppMessageFromCase(store, new FixedTimeProvider(At.AddMinutes(1)));

        var made = await link.ExecuteAsync(new(Staff, otherCaseId, [messageId], "asked by phone", "link-1"), CancellationToken.None);
        Assert.Equal(new WhatsAppLinkMessagesResult(1, 0), made);
        Assert.Equal(
            new WhatsAppLinkMessagesResult(0, 1),
            await link.ExecuteAsync(new(Staff, otherCaseId, [messageId], "asked by phone", "link-1"), CancellationToken.None));
        Assert.Equal(
            new WhatsAppLinkMessagesResult(0, 1),
            await link.ExecuteAsync(new(Staff, otherCaseId, [messageId], null, "link-2"), CancellationToken.None));

        var ended = await unlink.ExecuteAsync(new(Staff, otherCaseId, messageId, "wrong Case", "unlink-1"), CancellationToken.None);
        Assert.False(ended.Replayed);
        Assert.True((await unlink.ExecuteAsync(new(Staff, otherCaseId, messageId, "wrong Case", "unlink-1"), CancellationToken.None)).Replayed);
        Assert.Equal(
            WhatsAppCaseLinkError.LinkNotFound,
            await ErrorAsync(() => unlink.ExecuteAsync(new(Staff, otherCaseId, messageId, null, "unlink-2"), CancellationToken.None)));
        var row = Assert.Single(await LinksOfAsync(database, "m-1"));
        Assert.Equal(Staff.SubjectId, row.LinkedByActor);
        Assert.Equal("asked by phone", row.LinkReason);
        Assert.Equal(At.AddMinutes(1), row.UnlinkedAtUtc);
        Assert.Equal("wrong Case", row.UnlinkReason);
        Assert.Equal(Staff.SubjectId, row.UnlinkedByActor);

        // The text names a registration one Case carries, but the message has a link row.
        Assert.Equal(new WhatsAppAssociationSummary(0, 0), await SweepOf(database).ExecuteAsync(100, CancellationToken.None));
        Assert.Equal(1, await database.ScalarAsync<int>("SELECT COUNT(*) FROM WhatsAppMessageCaseLinks"));

        // The same key never relinks what was unlinked; a new key makes a new link.
        Assert.Equal(
            new WhatsAppLinkMessagesResult(0, 1),
            await link.ExecuteAsync(new(Staff, otherCaseId, [messageId], null, "link-1"), CancellationToken.None));
        Assert.Equal(
            new WhatsAppLinkMessagesResult(1, 0),
            await link.ExecuteAsync(new(Staff, caseId, [messageId], null, "link-3"), CancellationToken.None));
        Assert.Equal(2, await database.ScalarAsync<int>("SELECT COUNT(*) FROM WhatsAppMessageCaseLinks"));
        Assert.Equal(
            1,
            await database.ScalarAsync<int>(
                $"SELECT COUNT(*) FROM ActionHistory WHERE AggregateId = N'{otherCaseId:D}' AND EventKind = N'whatsapp_message_unlinked'"));
        Assert.Equal(
            1,
            await database.ScalarAsync<int>(
                $"SELECT COUNT(*) FROM ActionHistory WHERE AggregateId = N'{otherCaseId:D}' AND EventKind = N'whatsapp_message_linked'"));
    }

    [Fact]
    public async Task ManyMessagesAreLinkedTogetherOrNotAtAllAndAnArchivedOrUnknownCaseTakesNone()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var caseId = await SeedCaseAsync(database, 41);
        var closedId = await SeedCaseAsync(database, 42, linkable: false);
        await ApplyAsync(database, Message("m-1", At, "one"), Message("m-2", At.AddMinutes(5), "two"));
        var first = await MessageIdAsync(database, "m-1");
        var second = await MessageIdAsync(database, "m-2");
        var link = new LinkWhatsAppMessagesToCase(new EfWhatsAppCaseAssociationStore(Factory(database)), new FixedTimeProvider(At));

        Assert.Equal(
            WhatsAppCaseLinkError.CaseNotLinkable,
            await ErrorAsync(() => link.ExecuteAsync(new(Staff, closedId, [first], null, "k-1"), CancellationToken.None)));
        Assert.Equal(
            WhatsAppCaseLinkError.CaseNotFound,
            await ErrorAsync(() => link.ExecuteAsync(new(Staff, Guid.NewGuid(), [first], null, "k-2"), CancellationToken.None)));
        Assert.Equal(
            WhatsAppCaseLinkError.MessageNotFound,
            await ErrorAsync(() => link.ExecuteAsync(new(Staff, caseId, [first, Guid.NewGuid()], null, "k-3"), CancellationToken.None)));
        Assert.Equal(0, await database.ScalarAsync<int>("SELECT COUNT(*) FROM WhatsAppMessageCaseLinks"));

        Assert.Equal(
            new WhatsAppLinkMessagesResult(2, 0),
            await link.ExecuteAsync(new(Staff, caseId, [first, second], null, "k-4"), CancellationToken.None));
        Assert.Equal(
            "staff",
            await database.ScalarAsync<string>("SELECT TOP 1 LinkReason FROM WhatsAppMessageCaseLinks"));
        Assert.Equal(
            1,
            await database.ScalarAsync<int>(
                $"SELECT COUNT(*) FROM ActionHistory WHERE AggregateId = N'{caseId:D}' AND EventKind = N'whatsapp_message_linked'"));
    }

    [Fact]
    public async Task ALinkedMessageIsKeptPastRetentionWhetherItsLinkStandsOrWasEnded()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var caseId = await SeedCaseAsync(database, 51, registration: "KL90 MNO");
        await ApplyAsync(
            database,
            Message("m-linked", At.AddDays(-30), "KL90 MNO"),
            Message("m-unlinked", At.AddDays(-30).AddHours(1), "free text"),
            Message("m-chatter", At.AddDays(-30).AddHours(2), "free text"));
        await SweepOf(database).ExecuteAsync(100, CancellationToken.None);
        var unlinked = await MessageIdAsync(database, "m-unlinked");
        var store = new EfWhatsAppCaseAssociationStore(Factory(database));
        await new LinkWhatsAppMessagesToCase(store, new FixedTimeProvider(At))
            .ExecuteAsync(new(Staff, caseId, [unlinked], null, "p-1"), CancellationToken.None);
        await new UnlinkWhatsAppMessageFromCase(store, new FixedTimeProvider(At))
            .ExecuteAsync(new(Staff, caseId, unlinked, null, "p-2"), CancellationToken.None);

        var purged = await new EfWhatsAppStore(Factory(database)).PurgeExpiredAsync(At.AddDays(-14), 500, CancellationToken.None);

        Assert.Equal(1, purged.DeletedMessages);
        Assert.Equal(
            "m-linked,m-unlinked",
            await database.ScalarAsync<string>(
                "SELECT STRING_AGG(ProviderMessageId, N',') WITHIN GROUP (ORDER BY ProviderMessageId) FROM RetainedWhatsAppMessages"));
    }

    [Fact]
    public async Task NewlyRetainedMessagesLinkAheadOfAnUndecidedBacklogAcrossTicksAndMessagesWhoseCaseComesLaterStillLink()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        await ApplyAtAsync(
            database,
            At,
            Message("old-1", At, "hello"),
            Message("old-2", At.AddSeconds(10), "checking"),
            Message("old-3", At.AddSeconds(20), "still checking"),
            Message("old-4", At.AddSeconds(30), "thanks"),
            Message("old-5", At.AddSeconds(40), "noted"),
            Message("old-6", At.AddSeconds(50), "ok"),
            Message("old-waiting", At.AddMinutes(1), "car is EF34 GHI"));
        var store = new EfWhatsAppCaseAssociationStore(Factory(database));
        var cursor = new WhatsAppAssociationSweepCursor();

        // Tick 1 reads the newest 2 (old-waiting, old-6) and the oldest 2 (old-1, old-2); no Case exists yet.
        var tick1 = await new AssociateRetainedWhatsAppWithCase(store, cursor, new FixedTimeProvider(At.AddMinutes(10)))
            .ExecuteAsync(2, CancellationToken.None);
        Assert.Equal(new WhatsAppAssociationSummary(4, 0), tick1);
        Assert.Empty(await LinksOfAsync(database, "old-waiting"));

        // A photo arrives first with no plate; Tick 2 tries it before its text arrives, so it cannot link yet.
        await ApplyAtAsync(
            database,
            At.AddMinutes(10).AddSeconds(20),
            Message("photo-first", At.AddMinutes(10).AddSeconds(20), null) with { AuthorJid = Author, MessageType = "image" });
        var tick2 = await new AssociateRetainedWhatsAppWithCase(store, cursor, new FixedTimeProvider(At.AddMinutes(11)))
            .ExecuteAsync(2, CancellationToken.None);
        Assert.Equal(0, tick2.Linked);
        Assert.Empty(await LinksOfAsync(database, "photo-first"));

        // The plate text is stamped before Tick 2 started (in-flight commit / clock skew) and arrives for Tick 3.
        var caseNow = await SeedCaseAsync(database, 61, registration: "AB12 CDE");
        await ApplyAtAsync(
            database,
            At.AddMinutes(10).AddSeconds(55),
            Message("plate-second", At.AddMinutes(10).AddSeconds(55), "photos for AB12 CDE") with { AuthorJid = Author });
        var tick3 = await new AssociateRetainedWhatsAppWithCase(store, cursor, new FixedTimeProvider(At.AddMinutes(12)))
            .ExecuteAsync(2, CancellationToken.None);
        Assert.Equal(1, tick3.Linked);
        Assert.Equal(caseNow, Assert.Single(await LinksOfAsync(database, "plate-second")).CaseId);

        // On Tick 4, photo-first is still within the 3-minute overlap, sees plate-second linked, and links as its sibling;
        // meanwhile the circular pass reaches old-waiting after its Case was created.
        var caseLater = await SeedCaseAsync(database, 62, registration: "EF34 GHI");
        var tick4 = await new AssociateRetainedWhatsAppWithCase(store, cursor, new FixedTimeProvider(At.AddMinutes(13)))
            .ExecuteAsync(2, CancellationToken.None);
        Assert.Equal(2, tick4.Linked);
        Assert.Equal("burst_or_album_sibling", Assert.Single(await LinksOfAsync(database, "photo-first")).LinkReason);
        Assert.Equal(caseNow, Assert.Single(await LinksOfAsync(database, "photo-first")).CaseId);
        Assert.Equal(caseLater, Assert.Single(await LinksOfAsync(database, "old-waiting")).CaseId);
    }

    private static async Task<WhatsAppCaseLinkError> ErrorAsync(Func<Task> action) =>
        (await Assert.ThrowsAsync<WhatsAppCaseLinkException>(action)).Error;

    private static PooledDbContextFactory<PegasusDbContext> Factory(LocalDbTestDatabase database) =>
        new(new DbContextOptionsBuilder<PegasusDbContext>().UseSqlServer(database.ConnectionString).Options);

    private static AssociateRetainedWhatsAppWithCase SweepOf(LocalDbTestDatabase database) =>
        new(
            new EfWhatsAppCaseAssociationStore(Factory(database)),
            new WhatsAppAssociationSweepCursor(),
            new FixedTimeProvider(At));

    private static Task ApplyAsync(LocalDbTestDatabase database, params WhatsAppMessageInput[] messages) =>
        ApplyAtAsync(database, At, messages);

    private static async Task ApplyAtAsync(
        LocalDbTestDatabase database,
        DateTimeOffset retainedAt,
        params WhatsAppMessageInput[] messages) =>
        await new EfWhatsAppStore(Factory(database)).ApplyBatchAsync(
            new(
                Guid.NewGuid(), false, retainedAt,
                new WhatsAppHealthInput("OFFICE-PC", true, 1, 1, 1, 0, 0, 0, null, false, retainedAt, 1),
                null,
                [new WhatsAppChatInput(ChatJid, "A garage", false, null, null, null, null, null, false, retainedAt, 0, 0, null, false, false)],
                null,
                messages,
                null,
                null,
                null),
            WhatsAppOwnNumbers.None,
            retainedAt,
            CancellationToken.None);

    private static WhatsAppMessageInput Message(string id, DateTimeOffset at, string? body) =>
        new(
            id, null, ChatJid, false, null, null, null, at, "chat", null, null, false, body, null, null,
            null, null, null, false, null, null, null, null, null, null, null, null, null);

    private static Task<Guid> MessageIdAsync(LocalDbTestDatabase database, string providerMessageId) =>
        database.ScalarAsync<Guid>($"SELECT Id FROM RetainedWhatsAppMessages WHERE ProviderMessageId = N'{providerMessageId}'");

    private static async Task<List<WhatsAppMessageCaseLinkEntity>> LinksOfAsync(
        LocalDbTestDatabase database, string providerMessageId)
    {
        await using var context = await database.CreateContextAsync();
        return await (
                from link in context.Set<WhatsAppMessageCaseLinkEntity>()
                join message in context.Set<RetainedWhatsAppMessageEntity>() on link.MessageId equals message.Id
                where message.ProviderMessageId == providerMessageId
                orderby link.LinkedAtUtc
                select link)
            .AsNoTracking()
            .ToListAsync();
    }

    /// <summary>
    /// A QDOS Case with an open workflow (or, with <paramref name="linkable"/>
    /// false, none, so it takes no link), optionally carrying a registration
    /// and a claim reference.
    /// </summary>
    private static async Task<Guid> SeedCaseAsync(
        LocalDbTestDatabase database,
        int sequence,
        string? registration = null,
        string? claimToken = null,
        bool linkable = true)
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
        if (linkable)
        {
            context.AddRange(
                new CaseWorkflowEntity { CaseId = id, State = "NotReady", Version = 0, ConcurrencyToken = Guid.NewGuid() },
                new CaseDataSnapshotEntity
                {
                    WorkId = id, CompletenessPolicyKey = "case_completeness", CompletenessPolicyVersion = 1,
                    CompletenessPolicySatisfied = false, AcceptedAtUtc = At
                },
                new CaseMatchIndexEntity
                {
                    CaseId = id, PrincipalCode = "QDOS", DurableClaimToken = claimToken,
                    MatchPolicyKey = "principal_case_match", MatchPolicyVersion = 1, UpdatedAtUtc = At
                });
            if (registration is not null)
            {
                context.Add(new CaseDataFieldEntity
                {
                    WorkId = id, FieldName = CaseDataFieldNames.VehicleRegistration, ValueKind = CaseDataCodes.Confirmed,
                    ValueType = CaseDataCodes.Text, Value = registration, SourceKind = "intake_evidence",
                    SourceIdentity = "registration", SourceLabel = "WhatsApp association fixture",
                    PolicyKey = "whatsapp-association-fixture", PolicyVersion = 1,
                    ConfirmedByActor = "staff", ConfirmedAtUtc = At
                });
            }
        }

        await context.SaveChangesAsync();
        return id;
    }

    private sealed class FixedTimeProvider(DateTimeOffset utcNow) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => utcNow;
    }
}
