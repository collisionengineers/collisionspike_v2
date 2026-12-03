using Pegasus.Core.Actors;
using Pegasus.Core.AiWork;
using Pegasus.Core.Lifecycle;
using Pegasus.Core.Notifications;
using Pegasus.Core.Cases;
using Pegasus.Core.Identity;
using Pegasus.Core.ImageIntake;
using Pegasus.Core.Intake;

namespace Pegasus.Core.Tests.Intake;

/// <summary>
/// The bounds and the authorisation the mail workspace reads through, and the
/// freshness rule the screen puts in front of an operator.
/// </summary>
public sealed class RetainedMailTests
{
    private static readonly Guid MailboxA = Guid.Parse("11111111-1111-1111-1111-111111111111");
    private static readonly Guid MailboxB = Guid.Parse("22222222-2222-2222-2222-222222222222");
    [Fact]
    public void SearchProjectionKeepsDuplicateAttachmentNamesAsDistinctOccurrences()
    {
        const string readableLabel = "message, attachment 1: estimate.pdf";
        var read = new IntakeSourceReadResult(
            IntakeSourceReadStatus.Readable,
            [new(IntakeEvidenceSource.PdfContent, readableLabel, "searchable text")],
            [],
            [],
            false,
            Assets: [new(readableLabel, "estimate.pdf", "application/pdf", ReadOnlyMemory<byte>.Empty,
                IntakeAssetKind.Attachment, IntakeAssetDisposition.Attachment)],
            Attachments:
            [
                new("estimate.pdf", "application/pdf", 10, 0, readableLabel),
                new("estimate.pdf", "application/octet-stream", 10, 1)
            ]);

        var attachments = IntakeSearchProjection.Create(read, routeDecision: null)
            .Where(item => item.AttachmentOrdinal is not null)
            .OrderBy(item => item.AttachmentOrdinal)
            .ToArray();

        Assert.True(attachments[0].IsSearchable);
        Assert.False(attachments[1].IsSearchable);
        Assert.Equal([0, 1], attachments.Select(item => item.AttachmentOrdinal));
    }

    [Fact]
    public void SearchProjectionCleansTheSameForwardedBodyThatDetailDisplays()
    {
        const string body = "Wrapper [cid:signature]\r\nFrom: Provider <sender@qdosassist.co.uk>\r\n"
            + "Sent: yesterday\r\nTo: intake\r\nSubject: Instruction\r\n\r\nVisible instruction";
        var read = new IntakeSourceReadResult(
            IntakeSourceReadStatus.Readable,
            [new(IntakeEvidenceSource.EmailBody, "message, email body", body)],
            [],
            [],
            false);
        var route = new MailRouteEvaluationResult(
            MailRouteDisposition.Accepted,
            new("QDOS", MailRouteKind.DirectPrincipal, "QDOS"),
            [],
            "Accepted.",
            "policy",
            1,
            [new("forwarder@collisionengineers.co.uk", "message")],
            [new("sender@qdosassist.co.uk", "message, inline forwarded-message header")],
            new("sender@qdosassist.co.uk", "message, inline forwarded-message header"));

        var root = Assert.Single(IntakeSearchProjection.Create(read, route));

        Assert.Equal(
            StaffForwardBodyCleaner.Clean(body, isStaffForward: true),
            root.Text);
        Assert.DoesNotContain("Wrapper", root.Text, StringComparison.Ordinal);
        Assert.DoesNotContain("cid:", root.Text, StringComparison.OrdinalIgnoreCase);
    }

    private static readonly DateTimeOffset NowUtc = new(2031, 9, 1, 8, 0, 0, TimeSpan.Zero);

    [Theory]
    [InlineData(0, 25)]
    [InlineData(10_001, 25)]
    [InlineData(1, 0)]
    [InlineData(1, 101)]
    public async Task ListRefusesAPageOrSizeOutsideTheSupportedRange(int page, int pageSize)
    {
        var queries = new Queries();

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() =>
            new ListRetainedMail(queries).ExecuteAsync(
                Caseworker(),
                new(null, MailFolderScope.Inbox),
                page,
                pageSize,
                CancellationToken.None));

        Assert.Empty(queries.Scopes);
    }

    [Fact]
    public async Task ListRefusesAFolderScopeThatIsNotDefined()
    {
        var queries = new Queries();

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() =>
            new ListRetainedMail(queries).ExecuteAsync(
                Caseworker(),
                new(null, (MailFolderScope)7),
                1,
                25,
                CancellationToken.None));

        Assert.Empty(queries.Scopes);
    }

    [Fact]
    public async Task ListRefusesAMailboxIdentityLongerThanTheColumn()
    {
        var queries = new Queries();

        await Assert.ThrowsAsync<ArgumentException>(() =>
            new ListRetainedMail(queries).ExecuteAsync(
                Caseworker(),
                new(Guid.Empty, MailFolderScope.Inbox),
                1,
                25,
                CancellationToken.None));

        Assert.Empty(queries.Scopes);
    }

    [Fact]
    public async Task ListRequiresCaseworkAuthorization()
    {
        var queries = new Queries();

        await Assert.ThrowsAsync<StaffAuthorizationException>(() =>
            new ListRetainedMail(queries).ExecuteAsync(
                ActionActor.Principal(Guid.NewGuid()),
                new(null, MailFolderScope.Inbox),
                1,
                25,
                CancellationToken.None));

        Assert.Empty(queries.Scopes);
    }

    [Fact]
    public async Task ListPassesTheRequestedScopeThrough()
    {
        var queries = new Queries();

        await new ListRetainedMail(queries).ExecuteAsync(
            Caseworker(),
            new(MailboxA, MailFolderScope.Sent),
            3,
            25,
            CancellationToken.None);

        var scope = Assert.Single(queries.Scopes);
        Assert.Equal(MailboxA, scope.Scope.MailboxId);
        Assert.Equal(MailFolderScope.Sent, scope.Scope.Folder);
        Assert.Equal(3, scope.Page);
        Assert.Equal(25, scope.PageSize);
    }

    [Fact]
    public async Task ListPassesOneTrimmedSearchTermThroughToTheExistingQueryPort()
    {
        var queries = new Queries();

        await new ListRetainedMail(queries).ExecuteAsync(
            Caseworker(),
            new(MailboxA, MailFolderScope.Inbox, "  estimate  "),
            1,
            25,
            CancellationToken.None);

        Assert.Equal("estimate", Assert.Single(queries.Scopes).Scope.SearchTerm);
    }

    [Fact]
    public async Task MatchesOfAnotherTermAreRefused()
    {
        var queries = new Queries();
        var list = new ListRetainedMail(queries);
        var found = await list.FindSearchMatchesAsync(Caseworker(), "  estimate  ");
        var scope = new MailWorkspaceScope(MailboxA, MailFolderScope.Inbox, "estimate") { SearchMatches = found };

        await list.ExecuteAsync(Caseworker(), scope, 1, 25);

        Assert.Same(found, Assert.Single(queries.Scopes).Scope.SearchMatches);
        await Assert.ThrowsAsync<ArgumentException>(() =>
            list.ExecuteAsync(Caseworker(), scope with { SearchTerm = "invoice" }, 1, 25));
    }

    [Fact]
    public async Task MatchesOfAnotherPrincipalAreRefused()
    {
        var list = new ListRetainedMail(new Queries());
        var found = await list.FindSearchMatchesAsync(Caseworker(), "estimate", " QDOS ");
        var scope = new MailWorkspaceScope(MailboxA, MailFolderScope.Inbox, "estimate", "QDOS") { SearchMatches = found };

        await list.ExecuteAsync(Caseworker(), scope, 1, 25);

        await Assert.ThrowsAsync<ArgumentException>(() =>
            list.ExecuteAsync(Caseworker(), scope with { PrincipalCode = "PCH" }, 1, 25));
        await Assert.ThrowsAsync<ArgumentException>(() =>
            list.ExecuteAsync(Caseworker(), scope with { PrincipalCode = null }, 1, 25));
    }

    [Fact]
    public async Task CountRequiresCaseworkAuthorization()
    {
        var queries = new Queries();

        await Assert.ThrowsAsync<StaffAuthorizationException>(() =>
            new ListRetainedMail(queries).CountManyAsync(
                ActionActor.Principal(Guid.NewGuid()),
                [new(null, MailFolderScope.Inbox)],
                CancellationToken.None));

        Assert.Empty(queries.CountedScopes);
    }

    [Fact]
    public async Task CursorListKeepsTheToolsCursorScopeSoAnEarlierCursorStillDecodes()
    {
        var queries = new Queries();
        var protector = new RecordingCursorProtector();
        var actor = Caseworker();
        var newest = new RetainedMailSummary(
            Guid.NewGuid(), MailboxA, "mailbox@example.test", null, null, null,
            null, null, NowUtc, true, 0, null, null, null, null);
        queries.CursorPageToReturn = new([newest], HasMore: true, HasUnretainedHistory: true);
        var list = new ListRetainedMailByCursor(queries, protector);

        var first = await list.ExecuteAsync(
            actor,
            new(MailboxA, MailFolderScope.Inbox, DismissedOnly: true),
            null,
            null,
            CancellationToken.None);

        // The scope the pegasus_mail_list tool minted its cursors under.
        var toolScope = CursorPaging.CreateScope(
            "pegasus_mail_list", actor, MailboxA.ToString("D"), "dismissed", "received-id-desc");
        var issued = Assert.Single(protector.Protected);
        Assert.Equal(toolScope, issued.Scope);
        Assert.Equal(CursorPaging.EncodeUtcTimestamp(NowUtc), issued.SortKey);
        Assert.Equal(newest.Id, issued.Id);
        Assert.Equal(issued.Cursor, first.NextCursor);
        Assert.True(first.HasUnretainedHistory);
        Assert.Equal(CursorPaging.DefaultLimit, queries.CursorReads[0].Limit);
        Assert.Null(queries.CursorReads[0].BeforeId);

        queries.CursorPageToReturn = new([], HasMore: false, HasUnretainedHistory: false);
        var second = await list.ExecuteAsync(
            actor,
            new(MailboxA, MailFolderScope.Inbox, DismissedOnly: true),
            first.NextCursor,
            25,
            CancellationToken.None);

        Assert.Null(second.NextCursor);
        Assert.Equal(NowUtc, queries.CursorReads[1].BeforeReceivedAtUtc);
        Assert.Equal(newest.Id, queries.CursorReads[1].BeforeId);
        Assert.Equal(25, queries.CursorReads[1].Limit);

        // A cursor from the Inbox scope does not apply to the dismissed one.
        await Assert.ThrowsAsync<CursorRejectedException>(() =>
            list.ExecuteAsync(
                actor,
                new(MailboxA, MailFolderScope.Inbox),
                first.NextCursor,
                null,
                CancellationToken.None));
        Assert.Equal(2, queries.CursorReads.Count);
    }

    [Fact]
    public async Task CountNormalizesTheScopeExactlyAsTheListDoes()
    {
        var queries = new Queries();

        await new ListRetainedMail(queries).CountManyAsync(
            Caseworker(),
            [new(MailboxA, MailFolderScope.Inbox, "  estimate  ", UnreadOnly: true)],
            CancellationToken.None);

        var scope = Assert.Single(queries.CountedScopes);
        Assert.Equal(MailboxA, scope.MailboxId);
        Assert.Equal(MailFolderScope.Inbox, scope.Folder);
        Assert.Equal("estimate", scope.SearchTerm);
        Assert.True(scope.UnreadOnly);
        // The count refuses what the list refuses, through the same guards.
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() =>
            new ListRetainedMail(queries).CountManyAsync(
                Caseworker(),
                [new(null, (MailFolderScope)7)],
                CancellationToken.None));
        await Assert.ThrowsAsync<ArgumentException>(() =>
            new ListRetainedMail(queries).CountManyAsync(
                Caseworker(),
                [new(null, MailFolderScope.Inbox, new string('x', 201))],
                CancellationToken.None));
        Assert.Single(queries.CountedScopes);
    }

    [Fact]
    public async Task ListAcceptsAllAndNoCaseFoundAndAPrincipalFilter()
    {
        var queries = new Queries();
        var list = new ListRetainedMail(queries);

        await list.ExecuteAsync(
            Caseworker(),
            new(null, MailFolderScope.Inbox),
            1,
            25,
            CancellationToken.None);
        await list.ExecuteAsync(
            Caseworker(),
            new(null, MailFolderScope.Inbox, NoCaseFound: true, PrincipalCode: " QDOS "),
            1,
            25,
            CancellationToken.None);

        Assert.Equal(2, queries.Scopes.Count);
        Assert.Null(queries.Scopes[0].Scope.PrincipalCode);
        Assert.True(queries.Scopes[1].Scope.NoCaseFound);
        Assert.Equal("QDOS", queries.Scopes[1].Scope.PrincipalCode);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public async Task ListRefusesAnEmptySearchTerm(string searchTerm)
    {
        var queries = new Queries();

        await Assert.ThrowsAsync<ArgumentException>(() =>
            new ListRetainedMail(queries).ExecuteAsync(
                Caseworker(),
                new(null, MailFolderScope.Inbox, searchTerm),
                1,
                25,
                CancellationToken.None));

        Assert.Empty(queries.Scopes);
    }


    [Fact]
    public async Task GetRequiresCaseworkAuthorizationAndAnIdentifier()
    {
        var queries = new Queries();

        await Assert.ThrowsAsync<StaffAuthorizationException>(() =>
            new GetRetainedMail(queries, new NoStaffAccounts()).ExecuteAsync(
                ActionActor.Principal(Guid.NewGuid()),
                Guid.NewGuid(),
                CancellationToken.None));
        await Assert.ThrowsAsync<ArgumentException>(() =>
            new GetRetainedMail(queries, new NoStaffAccounts()).ExecuteAsync(
                Caseworker(),
                Guid.Empty,
                CancellationToken.None));
        await Assert.ThrowsAsync<StaffAuthorizationException>(() =>
            new GetRetainedMail(queries, new NoStaffAccounts())
                .ExecuteByOriginReceiptAsync(
                    ActionActor.Principal(Guid.NewGuid()),
                    Guid.NewGuid(),
                    CancellationToken.None));
        await Assert.ThrowsAsync<ArgumentException>(() =>
            new GetRetainedMail(queries, new NoStaffAccounts())
                .ExecuteByOriginReceiptAsync(
                    Caseworker(),
                    Guid.Empty,
                CancellationToken.None));
    }

    [Fact]
    public async Task PreviewRequiresCaseworkAnIdentifierAndASummaryOfTheSameMessage()
    {
        var queries = new Queries();
        var sut = new GetRetainedMailPreview(queries);
        var summary = Detail("mailbox-a", Unclassified()).Summary;

        await Assert.ThrowsAsync<StaffAuthorizationException>(() =>
            sut.ExecuteAsync(ActionActor.Principal(Guid.NewGuid()), summary.Id, summary));
        await Assert.ThrowsAsync<ArgumentException>(() =>
            sut.ExecuteAsync(Caseworker(), Guid.Empty));
        await Assert.ThrowsAsync<ArgumentException>(() =>
            sut.ExecuteAsync(Caseworker(), Guid.NewGuid(), summary));

        Assert.Empty(queries.PreviewReads);
    }

    [Fact]
    public async Task PreviewPassesTheListRowThroughUntouchedAndReadsNothingElse()
    {
        var detail = ClassifiedDetail("mailbox-a", MailCategory.Cancellation);
        var queries = new Queries { DetailToReturn = detail };

        var preview = await new GetRetainedMailPreview(queries).ExecuteAsync(
            Caseworker(), detail.Summary.Id, detail.Summary);

        Assert.NotNull(preview);
        Assert.Same(detail.Summary, preview.Summary);
        Assert.Equal(detail.Classification!.Current, preview.Classification);
        var read = Assert.Single(queries.PreviewReads);
        Assert.Equal(detail.Summary.Id, read.Id);
        Assert.Same(detail.Summary, read.Summary);
        Assert.Equal(0, queries.FullReads);
    }

    [Fact]
    public async Task PreviewWithoutARowAsksTheStoreToReadTheSummaryItself()
    {
        var detail = ClassifiedDetail("mailbox-a", MailCategory.Cancellation);
        var queries = new Queries { DetailToReturn = detail };

        await new GetRetainedMailPreview(queries).ExecuteAsync(Caseworker(), detail.Summary.Id);

        Assert.Null(Assert.Single(queries.PreviewReads).Summary);
    }

    [Fact]
    public async Task GetAsksForTheConversationOnlyWhenTheCallerDoes()
    {
        var detail = ClassifiedDetail("mailbox-a", MailCategory.Cancellation);
        var queries = new Queries { DetailToReturn = detail };
        var sut = new GetRetainedMail(queries, new NoStaffAccounts());

        await sut.ExecuteAsync(Caseworker(), detail.Summary.Id, CancellationToken.None);
        await sut.ExecuteAsync(Caseworker(), detail.Summary.Id, null, withConversation: true, CancellationToken.None);

        Assert.Equal(2, queries.ConversationAsked.Count);
        Assert.False(queries.ConversationAsked[0]);
        Assert.True(queries.ConversationAsked[1]);
    }

    private static MailClassificationDossier Unclassified() =>
        new(1, MailClassificationResult.Unclassified([], "Fixture.", "test", 1), "system-worker:poll", NowUtc, []);

    [Fact]
    public async Task GetByOriginReceiptUsesTheAuthorizedReceiptLookup()
    {
        var originReceiptId = Guid.NewGuid();
        var queries = new Queries
        {
            DetailToReturn = Detail(
                "mailbox-a",
                new(1, MailClassificationResult.Unclassified([], "Fixture.", "test", 1),
                    "system-worker:poll", NowUtc, []))
        };

        var result = await new GetRetainedMail(
            queries,
            new NoStaffAccounts()).ExecuteByOriginReceiptAsync(
                Caseworker(),
                originReceiptId,
                CancellationToken.None);

        Assert.NotNull(result);
        Assert.Equal(originReceiptId, queries.OriginReceiptId);
    }

    [Fact]
    public async Task FindIdBySourceNeedsCaseworkAndReadsByTheTokenAlone()
    {
        var messageId = Guid.NewGuid();
        var source = new IntakeSourceIdentity(IntakeSourceChannel.Mailbox, "token-a");
        var queries = new Queries { IdToReturnForToken = messageId };
        var getRetainedMail = new GetRetainedMail(queries, new NoStaffAccounts());

        await Assert.ThrowsAsync<StaffAuthorizationException>(() =>
            getRetainedMail.FindIdBySourceAsync(
                ActionActor.Principal(Guid.NewGuid()),
                source,
                CancellationToken.None));

        var id = await getRetainedMail.FindIdBySourceAsync(
            Caseworker(),
            source,
            CancellationToken.None);

        Assert.Equal(messageId, id);
        Assert.Equal(["token-a"], queries.TokenReads);
        Assert.Null(queries.OriginReceiptId);
        Assert.Equal(0, queries.FullReads);

        queries.IdToReturnForToken = null;
        Assert.Null(await getRetainedMail.FindIdBySourceAsync(
            Caseworker(),
            source,
            CancellationToken.None));
    }

    [Theory]
    [InlineData(IntakeSourceChannel.ManualUpload)]
    [InlineData(IntakeSourceChannel.Automation)]
    [InlineData(IntakeSourceChannel.PrincipalApi)]
    public async Task FindIdBySourceIsNullWithoutAReadForANonMailboxSource(IntakeSourceChannel channel)
    {
        var queries = new Queries { IdToReturnForToken = Guid.NewGuid() };
        var getRetainedMail = new GetRetainedMail(queries, new NoStaffAccounts());

        Assert.Null(await getRetainedMail.FindIdBySourceAsync(
            Caseworker(),
            new(channel, "token-a"),
            CancellationToken.None));
        Assert.Empty(queries.TokenReads);
    }

    [Fact]
    public async Task FindReceiptIdNeedsCaseworkAndReturnsOnlyTheReceiptIdentifier()
    {
        var receiptId = Guid.NewGuid();
        var detail = Detail(
            "mailbox-a",
            new(1, MailClassificationResult.Unclassified([], "Fixture.", "test", 1),
                "system-worker:poll", NowUtc, []));
        detail = detail with { Summary = detail.Summary with { IntakeReceiptId = receiptId } };
        var queries = new Queries { DetailToReturn = detail };
        var getRetainedMail = new GetRetainedMail(queries, new NoStaffAccounts());

        await Assert.ThrowsAsync<StaffAuthorizationException>(() =>
            getRetainedMail.FindReceiptIdAsync(
                ActionActor.Principal(Guid.NewGuid()),
                detail.Summary.Id,
                CancellationToken.None));
        await Assert.ThrowsAsync<ArgumentException>(() =>
            getRetainedMail.FindReceiptIdAsync(
                Caseworker(),
                Guid.Empty,
                CancellationToken.None));

        Assert.Equal(
            receiptId,
            await getRetainedMail.FindReceiptIdAsync(Caseworker(), detail.Summary.Id, CancellationToken.None));

        queries.DetailToReturn = null;
        Assert.Null(await getRetainedMail.FindReceiptIdAsync(
            Caseworker(),
            detail.Summary.Id,
            CancellationToken.None));
    }

    [Fact]
    public async Task GetResolvesTheClassificationActorsToOperatorFacingNamesAndNeverTheRawSubjectId()
    {
        var staffId = Guid.NewGuid();
        var result = MailClassificationResult.Unclassified([], "No match.", "policy", 1);
        var dossier = new MailClassificationDossier(
            2,
            result,
            $"staff:{staffId:D}",
            NowUtc,
            [
                new(1, result, result, "system-worker:poll", "Automatic classification.", NowUtc.AddDays(-1)),
                new(2, result, result, $"staff:{staffId:D}", "Corrected.", NowUtc)
            ]);
        var summary = new RetainedMailSummary(
            Guid.NewGuid(), MailboxA, "mailbox-a@example.test", null, null, null,
            null, null, NowUtc, true, 0, null, null, null, null);
        var detail = new RetainedMailDetail(
            summary, [], [], ["reply@example.invalid"], null, [], [], MailFolderScope.Inbox, null, null,
            "immutable-message", "<message@example.invalid>", "conversation", dossier);
        var queries = new Queries { DetailToReturn = detail };
        var staffAccounts = new FixedStaffAccounts(staffId, "alex");

        var resolved = await new GetRetainedMail(queries, staffAccounts).ExecuteAsync(
            Caseworker(),
            summary.Id,
            CancellationToken.None);

        Assert.Equal("alex", resolved!.Classification!.CurrentActorDisplayName);
        Assert.Equal(ActorDisplayNames.SystemWorker, resolved.Classification.History[0].ActorDisplayName);
        Assert.Equal("alex", resolved.Classification.History[1].ActorDisplayName);
        Assert.DoesNotContain(staffId.ToString("D"), resolved.Classification.CurrentActorDisplayName, StringComparison.OrdinalIgnoreCase);
        foreach (var entry in resolved.Classification.History)
        {
            Assert.DoesNotContain(staffId.ToString("D"), entry.ActorDisplayName, StringComparison.OrdinalIgnoreCase);
        }
    }

    [Fact]
    public async Task CorrectionPreservesEvidenceAndAppendsAnAttributedBeforeAfterEntry()
    {
        var original = MailClassificationResult.Unclassified(
            [new("principal-route", false, "No accepted Principal route matched.")],
            "No supported category matched.",
            "shared-mail-policy",
            7);
        var store = new ClassificationStore(new(1, original, "system-worker:poll", NowUtc.AddMinutes(-1), []));
        var staffId = Guid.NewGuid();
        var sut = new CorrectRetainedMailClassification(store, new FixedTimeProvider(NowUtc));

        var result = await sut.ExecuteAsync(
            ActionActor.Staff(staffId, [StaffRole.User]),
            new(Guid.NewGuid(), 1, MailCategory.Cancellation,
                "Confirmed from the retained message."));

        Assert.Equal(2, result!.Version);
        Assert.Equal("shared-mail-policy", result.Current.PolicyKey);
        Assert.Equal(7, result.Current.PolicyVersion);
        Assert.Equal(original.Predicates, result.Current.Predicates);
        var history = Assert.Single(result.History);
        Assert.Same(original, history.Before);
        Assert.Equal(result.Current, history.After);
        Assert.Equal($"staff:{staffId:D}", history.Actor);
        Assert.Equal(NowUtc, history.CorrectedAtUtc);
    }

    [Fact]
    public async Task CorrectionFailsClosedForAStaleVersionWithoutWriting()
    {
        var original = MailClassificationResult.Unclassified([], "No match.", "policy", 1);
        var store = new ClassificationStore(new(2, original, "system-worker:poll", NowUtc.AddMinutes(-1), []));
        var sut = new CorrectRetainedMailClassification(store, new FixedTimeProvider(NowUtc));

        await Assert.ThrowsAsync<MailClassificationConcurrencyException>(() => sut.ExecuteAsync(
            Caseworker(),
            new(Guid.NewGuid(), 1, MailCategory.Cancellation, "Reviewed.")));

        Assert.Equal(0, store.AppendCount);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public async Task CorrectionRequiresAnAttributableReason(string reason)
    {
        var original = MailClassificationResult.Unclassified([], "No match.", "policy", 1);
        var store = new ClassificationStore(new(1, original, "system-worker:poll", NowUtc.AddMinutes(-1), []));

        await Assert.ThrowsAsync<ArgumentException>(() =>
            new CorrectRetainedMailClassification(store, new FixedTimeProvider(NowUtc)).ExecuteAsync(
                Caseworker(),
                new(Guid.NewGuid(), 1, MailCategory.Cancellation, reason)));

        Assert.Equal(0, store.AppendCount);
    }

    [Fact]
    public async Task CorrectionToANewInstructionStoresTheChosenCaseType()
    {
        var original = MailClassificationResult.Unclassified([], "No match.", "policy", 1);
        var store = new ClassificationStore(new(1, original, "system-worker:poll", NowUtc.AddMinutes(-1), []));
        var sut = new CorrectRetainedMailClassification(store, new FixedTimeProvider(NowUtc));

        var result = await sut.ExecuteAsync(
            Caseworker(),
            new(Guid.NewGuid(), 1, MailCategory.NewInstruction,
                "Instruction read from the retained message.", CaseType.InspectionAndAudit));

        Assert.Equal(CaseType.InspectionAndAudit, result!.Current.CaseType);
        Assert.Null(result.Current.StandaloneAuditReport);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(CaseType.Triage)]
    public async Task CorrectionToANewInstructionRequiresOneOfTheThreeWorkTypes(CaseType? caseType)
    {
        var original = MailClassificationResult.Unclassified([], "No match.", "policy", 1);
        var store = new ClassificationStore(new(1, original, "system-worker:poll", NowUtc.AddMinutes(-1), []));

        await Assert.ThrowsAnyAsync<ArgumentException>(() =>
            new CorrectRetainedMailClassification(store, new FixedTimeProvider(NowUtc)).ExecuteAsync(
                Caseworker(),
                new(Guid.NewGuid(), 1, MailCategory.NewInstruction,
                    "Reviewed.", caseType)));

        Assert.Equal(0, store.AppendCount);
    }

    [Fact]
    public async Task CorrectionOutsideANewInstructionCarriesNoCaseType()
    {
        var original = MailClassificationResult.Unclassified([], "No match.", "policy", 1);
        var store = new ClassificationStore(new(1, original, "system-worker:poll", NowUtc.AddMinutes(-1), []));

        await Assert.ThrowsAsync<ArgumentException>(() =>
            new CorrectRetainedMailClassification(store, new FixedTimeProvider(NowUtc)).ExecuteAsync(
                Caseworker(),
                new(Guid.NewGuid(), 1, MailCategory.Cancellation,
                    "Reviewed.", CaseType.Inspection)));

        Assert.Equal(0, store.AppendCount);
    }

    [Fact]
    public async Task CorrectionToUnclassifiedRecordsAnUnclassifiedResultAndCarriesNoCaseType()
    {
        var original = MailClassificationResult.Classified(
            MailCategory.Cancellation,
            [new("subject.automatic-reply", true, "The subject carries the generated prefix.")],
            "Read.",
            "policy",
            3);
        var store = new ClassificationStore(new(1, original, "system-worker:poll", NowUtc.AddMinutes(-1), []));
        var sut = new CorrectRetainedMailClassification(store, new FixedTimeProvider(NowUtc));

        await Assert.ThrowsAsync<ArgumentException>(() => sut.ExecuteAsync(
            Caseworker(),
            new(Guid.NewGuid(), 1, null, "Reviewed.", CaseType.Inspection)));
        Assert.Equal(0, store.AppendCount);

        var result = await sut.ExecuteAsync(
            Caseworker(),
            new(Guid.NewGuid(), 1, null, "Not one of these."));

        Assert.Equal(MailClassificationOutcome.Unclassified, result!.Current.Outcome);
        Assert.Null(result.Current.Category);
        Assert.Null(result.Current.CaseType);
        Assert.Equal(original.Predicates, result.Current.Predicates);
        Assert.Equal("policy", result.Current.PolicyKey);
        Assert.Equal(3, result.Current.PolicyVersion);
        Assert.Equal(1, store.AppendCount);
    }

    /// <summary>
    /// A correction never opens or withdraws a query (operator, 27 October
    /// 2026): only the Case's Engineer is told, and only when the message
    /// becomes a cancellation it was not before.
    /// </summary>
    [Fact]
    public async Task ACorrectionToACancellationOnALinkedCaseTellsTheCaseEngineerOnce()
    {
        var caseId = Guid.NewGuid();
        var original = MailClassificationResult.Unclassified([], "No match.", "policy", 1);
        var store = new ClassificationStore(new(1, original, "system-worker:poll", NowUtc.AddMinutes(-1), []))
        {
            LinkedCaseId = caseId
        };
        var notifier = new RecordingCaseNotifier();
        var sut = new CorrectRetainedMailClassification(store, new FixedTimeProvider(NowUtc), notifier);

        await sut.ExecuteAsync(
            Caseworker(),
            new(Guid.NewGuid(), 1, MailCategory.Cancellation, "The Principal cancelled."));
        // Correcting a cancellation to a cancellation again raises nothing new.
        var cancelled = MailClassificationResult.Classified(
            MailCategory.Cancellation, [], "Read.", "policy", 1);
        var secondStore = new ClassificationStore(new(2, cancelled, "staff:x", NowUtc, [])) { LinkedCaseId = caseId };
        await new CorrectRetainedMailClassification(secondStore, new FixedTimeProvider(NowUtc), notifier).ExecuteAsync(
            Caseworker(),
            new(Guid.NewGuid(), 2, MailCategory.Cancellation, "Same thing."));

        Assert.Equal([(StaffNotificationCause.CancellationReceived, caseId)], notifier.Raised);
    }

    [Fact]
    public void ClassificationFactoryRejectsAnUndefinedCategory()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            MailClassificationResult.Classified((MailCategory)999, [], "Read.", "policy", 1));
    }

    [Fact]
    public void FreshnessIsUnavailableWhenNothingHasEverPolled() =>
        Assert.Equal(
            new MailFreshness(MailFreshnessState.Unavailable, null),
            GetRetainedMailFreshness.Evaluate([], NowUtc));

    [Fact]
    public void FreshnessIsUnavailableWhenEveryMailboxIsBackingOffAfterAFailure() =>
        Assert.Equal(
            MailFreshnessState.Unavailable,
            GetRetainedMailFreshness.Evaluate(
                [
                    new(MailboxA, NowUtc.AddMinutes(-1), "mailbox_access_denied", NowUtc.AddMinutes(1)),
                    new(MailboxB, NowUtc.AddMinutes(-2), "mailbox_poll_failure", NowUtc.AddMinutes(2))
                ],
                NowUtc).State);

    [Fact]
    public void OneHealthyMailboxIsEnoughToReportTheNewestSuccessfulPoll()
    {
        var freshness = GetRetainedMailFreshness.Evaluate(
            [
                new(MailboxA, NowUtc.AddMinutes(-1), "mailbox_access_denied", NowUtc.AddMinutes(1)),
                new(MailboxB, NowUtc.AddSeconds(-30), null, NowUtc)
            ],
            NowUtc);

        Assert.Equal(MailFreshnessState.Current, freshness.State);
        Assert.Equal(NowUtc.AddSeconds(-30), freshness.LastSuccessfulUpdateAtUtc);
    }

    [Fact]
    public void FreshnessTurnsStaleOnceThePollIsOlderThanTheThreshold()
    {
        var justInside = GetRetainedMailFreshness.Evaluate(
            [new(MailboxA, NowUtc - GetRetainedMailFreshness.StaleAfter, null, NowUtc)],
            NowUtc);
        var justOutside = GetRetainedMailFreshness.Evaluate(
            [new(MailboxA, NowUtc - GetRetainedMailFreshness.StaleAfter - TimeSpan.FromSeconds(1), null, NowUtc)],
            NowUtc);

        Assert.Equal(MailFreshnessState.Current, justInside.State);
        Assert.Equal(MailFreshnessState.Stale, justOutside.State);
    }

    [Fact]
    public void AMailboxThatHasNeverCompletedAPollIsUnavailableRatherThanInfinitelyStale() =>
        Assert.Equal(
            new MailFreshness(MailFreshnessState.Unavailable, null),
            GetRetainedMailFreshness.Evaluate(
                [new(MailboxA, null, null, NowUtc)],
                NowUtc));
    /// <summary>
    /// The photo registrations read back what the Worker recorded: one agreed
    /// read at the bar, none, or a disagreement; a read below the bar is none.
    /// Nothing is recognised or written.
    /// </summary>
    [Theory]
    [InlineData("", RetainedMailPhotoReadState.None, null, 0)]
    [InlineData("SH65HTL:0.95|SH65HTL:0.91", RetainedMailPhotoReadState.Read, "SH65HTL", 1)]
    [InlineData("SH65HTL:0.95|AB12CDE:0.95", RetainedMailPhotoReadState.Disagree, null, 2)]
    [InlineData("SH65HTL:0.95|AB12CDE:0.40", RetainedMailPhotoReadState.Read, "SH65HTL", 1)]
    public async Task PhotoRegistrationsAreTheRecordedReadsAtTheAcceptedBar(
        string reads,
        RetainedMailPhotoReadState expectedState,
        string? expectedRegistration,
        int expectedReadCount)
    {
        var receiptId = Guid.NewGuid();
        var detail = Detail(
            "mailbox-a",
            new(1, MailClassificationResult.Unclassified([], "Fixture.", "test", 1),
                "system-worker:poll", NowUtc, []));
        detail = detail with { Summary = detail.Summary with { IntakeReceiptId = receiptId } };
        var queries = new Queries { DetailToReturn = detail };
        var suggestions = new RecordedSuggestions(
            receiptId, reads.Split('|', StringSplitOptions.RemoveEmptyEntries));
        var photoRegistrations = new GetRetainedMailPhotoRegistrations(queries, suggestions);

        await Assert.ThrowsAsync<StaffAuthorizationException>(() =>
            photoRegistrations.ExecuteAsync(ActionActor.Principal(Guid.NewGuid()), detail.Summary.Id));
        var result = Assert.IsType<RetainedMailPhotoRegistrations>(
            await photoRegistrations.ExecuteAsync(Caseworker(), detail.Summary.Id));

        Assert.Equal(expectedState, result.State);
        Assert.Equal(expectedRegistration, result.Registration);
        Assert.Equal(expectedReadCount, result.ReadRegistrations.Count);
        Assert.Equal(0, suggestions.Writes);

        queries.DetailToReturn = null;
        Assert.Null(await photoRegistrations.ExecuteAsync(Caseworker(), detail.Summary.Id));
    }

    private sealed class RecordedSuggestions(Guid receiptId, string[] reads) : IVrmSuggestionStore
    {
        internal int Writes { get; private set; }

        public Task<ImageVrmSuggestion> RecordAsync(
            ImageVrmSuggestionDraft draft,
            CancellationToken cancellationToken)
        {
            Writes++;
            throw new NotSupportedException();
        }

        public Task<IReadOnlyList<ImageVrmSuggestion>> ListForReceiptAsync(
            Guid intakeReceiptId,
            CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<ImageVrmSuggestion>>(intakeReceiptId != receiptId
                ? []
                : reads.Select(read => read.Split(':')).Select(parts => new ImageVrmSuggestion(
                    Guid.NewGuid(), receiptId, Guid.NewGuid(), "storage", new string('a', 64),
                    "fast-alpr-onnx", "1", string.Empty, VrmRecognitionOutcomeKind.Suggested,
                    parts[0], double.Parse(parts[1], System.Globalization.CultureInfo.InvariantCulture),
                    null, null, NowUtc, ImageVrmSuggestionDisposition.Pending, null, null, null)).ToArray());

        public Task<IReadOnlyDictionary<Guid, IReadOnlyList<ImageVrmSuggestion>>> ListForReceiptsAsync(
            IReadOnlyCollection<Guid> intakeReceiptIds,
            CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<ImageVrmSuggestion> SetDispositionAsync(
            ImageVrmSuggestionDispositionRequest request,
            CancellationToken cancellationToken)
        {
            Writes++;
            throw new NotSupportedException();
        }
    }

    private static ActionActor Caseworker() =>
        ActionActor.Staff(Guid.NewGuid(), [StaffRole.Administrator]);

    private static RetainedMailDetail ClassifiedDetail(
        string mailboxId,
        MailCategory category,
        int classificationVersion = 1) => Detail(
            mailboxId,
            new(
                classificationVersion,
                MailClassificationResult.Classified(category, [], "Classified.", "classification-policy", 1),
                "system-worker:poll",
                NowUtc,
                []));

    private static RetainedMailDetail Detail(
        string mailboxId,
        MailClassificationDossier dossier)
    {
        var summary = new RetainedMailSummary(
            Guid.NewGuid(), MailboxId(mailboxId), "mailbox@example.test", null, null, null,
            null, null, NowUtc, true, 0, null, null, null, null);
        return new(summary, [], [], ["reply@example.invalid"], null, [], [], MailFolderScope.Inbox,
            dossier.Current.Outcome, null, $"immutable-{mailboxId}",
            $"<{mailboxId}@example.invalid>", $"conversation-{mailboxId}", dossier);
    }

    private static Guid MailboxId(string value) => value switch
    {
        "mailbox-a" => MailboxA,
        "mailbox-b" => MailboxB,
        _ => Guid.Parse("33333333-3333-3333-3333-333333333333")
    };

    private sealed class RecordingCursorProtector : ICursorProtector
    {
        public List<(string Scope, string SortKey, Guid Id, string Cursor)> Protected { get; } = [];

        public string Protect(string scope, string sortKey, Guid id)
        {
            var cursor = $"cursor-{Protected.Count + 1}";
            Protected.Add((scope, sortKey, id, cursor));
            return cursor;
        }

        public (string SortKey, Guid Id) Unprotect(string cursor, string scope)
        {
            var issued = Protected.Find(item => string.Equals(item.Cursor, cursor, StringComparison.Ordinal));
            return issued.Cursor is not null && string.Equals(issued.Scope, scope, StringComparison.Ordinal)
                ? (issued.SortKey, issued.Id)
                : throw new CursorRejectedException();
        }
    }

    private sealed class Queries : IRetainedMailQueries
    {
        internal List<(MailWorkspaceScope Scope, int Page, int PageSize)> Scopes { get; } = [];

        internal List<MailWorkspaceScope> CountedScopes { get; } = [];

        internal RetainedMailDetail? DetailToReturn { get; set; }

        internal List<(Guid Id, RetainedMailSummary? Summary)> PreviewReads { get; } = [];

        internal int FullReads { get; private set; }

        internal List<bool> ConversationAsked { get; } = [];

        internal Guid? OriginReceiptId { get; private set; }

        internal List<string> TokenReads { get; } = [];

        internal Guid? IdToReturnForToken { get; set; }

        public Task<Guid?> FindIdByExternalReceiptTokenAsync(
            string externalReceiptToken,
            CancellationToken cancellationToken)
        {
            TokenReads.Add(externalReceiptToken);
            return Task.FromResult(IdToReturnForToken);
        }

        public Task<RetainedMailSearchMatches> FindSearchMatchesAsync(string searchTerm, string? principalCode, CancellationToken cancellationToken) =>
            Task.FromResult(new RetainedMailSearchMatches(searchTerm, [], principalCode));

        public Task<RetainedMailPage> ListAsync(
            MailWorkspaceScope scope,
            int page,
            int pageSize,
            CancellationToken cancellationToken)
        {
            Scopes.Add((scope, page, pageSize));
            return Task.FromResult(new RetainedMailPage([], page, pageSize, 0, false));
        }

        internal List<(MailWorkspaceScope Scope, DateTimeOffset? BeforeReceivedAtUtc, Guid? BeforeId, int Limit)> CursorReads { get; } = [];

        internal RetainedMailCursorPage CursorPageToReturn { get; set; } = new([], false, false);

        public Task<RetainedMailCursorPage> ListByCursorAsync(
            MailWorkspaceScope scope,
            DateTimeOffset? beforeReceivedAtUtc,
            Guid? beforeId,
            int limit,
            CancellationToken cancellationToken)
        {
            CursorReads.Add((scope, beforeReceivedAtUtc, beforeId, limit));
            return Task.FromResult(CursorPageToReturn);
        }

        public Task<IReadOnlyList<int>> CountManyAsync(
            IReadOnlyList<MailWorkspaceScope> scopes,
            CancellationToken cancellationToken)
        {
            CountedScopes.AddRange(scopes);
            return Task.FromResult<IReadOnlyList<int>>(scopes.Select(_ => 0).ToArray());
        }

        public Task<RetainedMailDetail?> GetAsync(
            Guid id,
            CancellationToken cancellationToken,
            string? searchTerm = null,
            bool withConversation = false)
        {
            FullReads++;
            ConversationAsked.Add(withConversation);
            return Task.FromResult(DetailToReturn);
        }

        public Task<RetainedMailPreview?> GetPreviewAsync(
            Guid id,
            RetainedMailSummary? summary,
            CancellationToken cancellationToken)
        {
            PreviewReads.Add((id, summary));
            return Task.FromResult(DetailToReturn is { } detail
                ? new RetainedMailPreview(
                    summary ?? detail.Summary,
                    detail.Attachments,
                    detail.Classification?.Current,
                    detail.Folder)
                : null);
        }

        public Task<RetainedMailDetail?> GetByOriginReceiptAsync(
            Guid originReceiptId,
            CancellationToken cancellationToken)
        {
            OriginReceiptId = originReceiptId;
            return Task.FromResult(DetailToReturn);
        }

        public Task<IReadOnlyList<RetainedMailMailbox>> ListMailboxesAsync(
            CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<RetainedMailMailbox>>([]);

        public Task<IReadOnlyList<string>> ListPrincipalsAsync(CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<string>>([]);

        public Task<IReadOnlyList<MailPollHealth>> ListPollHealthAsync(
            CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<MailPollHealth>>([]);

        public Task<RetainedMailAttachmentTextRead?> ReadAttachmentTextAsync(
            Guid id,
            int attachmentOrdinal,
            int maximumCharacters,
            CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<int> CountAwaitingAutomationDecisionAsync(CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<RetainedMailOriginal?> GetOriginalAsync(Guid id, CancellationToken cancellationToken) =>
            throw new NotSupportedException();
    }


    private sealed class ClassificationStore(MailClassificationDossier dossier)
        : IRetainedMailClassificationStore
    {
        internal int AppendCount { get; private set; }

        internal Guid? LinkedCaseId { get; init; }

        public Task<MailClassificationDossier?> GetClassificationAsync(
            Guid messageId,
            CancellationToken cancellationToken) => Task.FromResult<MailClassificationDossier?>(dossier);

        public Task<MailClassificationCorrectionResult> AppendCorrectionAsync(
            Guid messageId,
            int expectedVersion,
            MailClassificationResult before,
            MailClassificationResult after,
            ActionActor actor,
            string reason,
            DateTimeOffset correctedAtUtc,
            CancellationToken cancellationToken)
        {
            AppendCount++;
            var packed = MailClassificationActor.Format(actor);
            return Task.FromResult(new MailClassificationCorrectionResult(
                new MailClassificationDossier(
                    expectedVersion + 1,
                    after,
                    packed,
                    correctedAtUtc,
                    [.. dossier.History, new(expectedVersion + 1, before, after, packed, reason, correctedAtUtc)]),
                LinkedCaseId));
        }
    }

    private sealed class RecordingCaseNotifier : ICaseStaffNotifier
    {
        internal List<(StaffNotificationCause Cause, Guid CaseId)> Raised { get; } = [];

        public Task<StaffNotification?> NotifyAsync(
            StaffNotificationCause cause,
            Guid caseId,
            ActionActor? actor,
            string? section,
            string? registration,
            CancellationToken cancellationToken)
        {
            Raised.Add((cause, caseId));
            return Task.FromResult<StaffNotification?>(null);
        }

        public Task<StaffNotification?> NotifyAsync(
            StaffNotificationCause cause,
            Guid caseId,
            string reference,
            Guid? assignedEngineerId,
            ActionActor? actor,
            string? section,
            string? registration,
            CancellationToken cancellationToken) =>
            throw new NotSupportedException("A correction reads the Case's reference itself.");

        public Task<StaffNotification?> NotifyMailArrivalAsync(
            Guid caseId,
            Guid intakeReceiptId,
            ActionActor? actor,
            CancellationToken cancellationToken) =>
            throw new NotSupportedException("A correction raises its cause itself.");

        public Task<StaffNotification?> NotifyCancellationReceivedAsync(
            Guid caseId,
            ActionActor? actor,
            CancellationToken cancellationToken)
        {
            Raised.Add((StaffNotificationCause.CancellationReceived, caseId));
            return Task.FromResult<StaffNotification?>(null);
        }

        public Task<StaffNotification?> NotifyAiDraftReadyAsync(AiJobRecord job, CancellationToken cancellationToken) =>
            Task.FromResult<StaffNotification?>(null);
    }

    private sealed class FixedTimeProvider(DateTimeOffset utcNow) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => utcNow;
    }

    /// <summary>Unused by these tests: every case here fails closed before a lookup would happen.</summary>
    private sealed class NoStaffAccounts : IStaffAccountQueries
    {
        public Task<StaffAccountQuerySlice> ListAsync(
            int offset,
            int limit,
            CancellationToken cancellationToken) =>
            throw new NotSupportedException("Not used by these tests.");

        public Task<StaffAccountSummary?> GetAsync(Guid staffId, CancellationToken cancellationToken) =>
            throw new NotSupportedException("Not used by these tests.");

        public Task<IReadOnlyList<StaffAccountSummary>> GetManyAsync(
            IReadOnlyCollection<Guid> staffIds,
            CancellationToken cancellationToken) =>
            throw new NotSupportedException("Not used by these tests.");

        public Task<SignOffSignature?> GetSignOffSignatureAsync(Guid staffId, CancellationToken cancellationToken) =>
            throw new NotSupportedException("Not used by these tests.");

        public Task<IReadOnlyList<SignOffEngineerProfile>> ListSignOffEngineersAsync(
            CancellationToken cancellationToken) =>
            throw new NotSupportedException("Not used by these tests.");
    }

    private sealed class FixedStaffAccounts(Guid staffId, string userName) : IStaffAccountQueries
    {
        public Task<StaffAccountQuerySlice> ListAsync(
            int offset,
            int limit,
            CancellationToken cancellationToken) =>
            throw new NotSupportedException("Not used by these tests.");

        public Task<StaffAccountSummary?> GetAsync(Guid id, CancellationToken cancellationToken) =>
            Task.FromResult(id == staffId
                ? new StaffAccountSummary(staffId, userName, true, false, StaffRole.User)
                : null);

        public Task<IReadOnlyList<StaffAccountSummary>> GetManyAsync(
            IReadOnlyCollection<Guid> staffIds,
            CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<StaffAccountSummary>>(
                staffIds.Contains(staffId)
                    ? [new(staffId, userName, true, false, StaffRole.User)]
                    : []);

        public Task<SignOffSignature?> GetSignOffSignatureAsync(Guid staffId, CancellationToken cancellationToken) =>
            throw new NotSupportedException("Not used by these tests.");

        public Task<IReadOnlyList<SignOffEngineerProfile>> ListSignOffEngineersAsync(
            CancellationToken cancellationToken) =>
            throw new NotSupportedException("Not used by these tests.");
    }
}
