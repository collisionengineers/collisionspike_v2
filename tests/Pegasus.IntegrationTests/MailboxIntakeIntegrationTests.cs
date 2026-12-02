using System.Security.Cryptography;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Pegasus.Core.Identity;
using Pegasus.Core.ImageIntake;
using Pegasus.Core.Cases;
using Pegasus.Core.Intake;
using Pegasus.Infrastructure;
using Pegasus.Infrastructure.Intake;
using Pegasus.Infrastructure.Persistence;
using MimeKit;
using Microsoft.Extensions.DependencyInjection;

namespace Pegasus.IntegrationTests;

[Trait("Category", "SqlServer")]
public sealed class MailboxIntakeIntegrationTests
{
    private static readonly DateTimeOffset RecordedAtUtc =
        new(2031, 7, 8, 9, 10, 0, TimeSpan.Zero);

    private const string DefaultInboxFolderIdentity = "inbox";

    /// <summary>
    /// The mailbox envelope bound these tests run against.
    /// </summary>
    /// <remarks>
    /// The shipped bound is 150 MiB, and writing a file of that size to
    /// prove the boundary would cost more than the boundary is worth. The
    /// adapter and the poll take their bound as a parameter for exactly this
    /// reason, so both sides of it stay covered here while production keeps
    /// <see cref="IntakeEnvelopeLimits.MaximumMailboxContentLength"/>.
    /// </remarks>
    private const long TestMailboxContentLength = 256 * 1024;

    [Fact]
    public async Task StreamStageReplayForTheSameReceiptPreservesExistingMetadata()
    {
        var workingRoot = Path.Combine(
            Path.GetTempPath(),
            "Pegasus.StreamedArtifactReplayIntegrationTests",
            Guid.NewGuid().ToString("N"));
        var artifactRoot = Path.Combine(workingRoot, "artifacts");
        var content = new byte[] { 0x10, 0x20, 0x30, 0x40 };
        var contentHash = Convert.ToHexString(SHA256.HashData(content));
        var receiptId = Guid.NewGuid();
        var firstSeenAtUtc = RecordedAtUtc;

        try
        {
            using var artifactStore = new FileSystemIntakeArtifactStore(artifactRoot);
            using var initialContent = new MemoryStream(content, writable: false);
            var initial = await artifactStore.StageAsync(
                receiptId,
                contentHash,
                initialContent,
                content.Length,
                firstSeenAtUtc,
                CancellationToken.None);
            var failed = Assert.IsType<StagedArtifactInventoryItem>(
                await artifactStore.TrySetStagedDispositionAsync(
                    initial.StorageKey,
                    initial.ConcurrencyToken,
                    initial.Disposition,
                    StagedArtifactDisposition.Failed,
                    CancellationToken.None));

            using var replayContent = new MemoryStream(content, writable: false);
            var replay = await artifactStore.StageAsync(
                receiptId,
                contentHash,
                replayContent,
                content.Length,
                firstSeenAtUtc.AddMinutes(1),
                CancellationToken.None);

            Assert.Equal(failed.StorageKey, replay.StorageKey);
            Assert.Equal(StagedArtifactDisposition.Failed, replay.Disposition);
            Assert.Equal(failed.ConcurrencyToken, replay.ConcurrencyToken);
            Assert.Equal(firstSeenAtUtc, replay.FirstSeenAtUtc);
        }
        finally
        {
            if (Directory.Exists(workingRoot))
            {
                Directory.Delete(workingRoot, recursive: true);
            }
        }
    }

    [Fact]
    public async Task StreamStageRefusesAReplayWhenStoredBytesWereTamperedWithoutChangingLength()
    {
        var workingRoot = Path.Combine(
            Path.GetTempPath(),
            "Pegasus.StreamedArtifactTamperIntegrationTests",
            Guid.NewGuid().ToString("N"));
        var artifactRoot = Path.Combine(workingRoot, "artifacts");
        var content = new byte[] { 0x10, 0x20, 0x30, 0x40 };
        var contentHash = Convert.ToHexString(SHA256.HashData(content));
        var receiptId = Guid.NewGuid();

        try
        {
            using var artifactStore = new FileSystemIntakeArtifactStore(artifactRoot);
            using var initialContent = new MemoryStream(content, writable: false);
            var initial = await artifactStore.StageAsync(
                receiptId,
                contentHash,
                initialContent,
                content.Length,
                RecordedAtUtc,
                CancellationToken.None);
            var storedPath = Path.Combine(
                artifactRoot,
                initial.StorageKey.Replace('/', Path.DirectorySeparatorChar));
            var tampered = content.ToArray();
            tampered[^1] ^= 0x01;
            await File.WriteAllBytesAsync(storedPath, tampered);
            Assert.Equal(content.Length, new FileInfo(storedPath).Length);

            using var replayContent = new MemoryStream(content, writable: false);
            await Assert.ThrowsAsync<IntakeArtifactIntegrityException>(() => artifactStore.StageAsync(
                receiptId,
                contentHash,
                replayContent,
                content.Length,
                RecordedAtUtc,
                CancellationToken.None));

            await Assert.ThrowsAsync<IntakeArtifactIntegrityException>(() =>
                artifactStore.ReadAsync(initial.StorageKey, CancellationToken.None));
        }
        finally
        {
            if (Directory.Exists(workingRoot))
            {
                Directory.Delete(workingRoot, recursive: true);
            }
        }
    }

    [Fact]
    public async Task StreamedSourceMismatchOrDeclaredLengthMismatchCreatesNeitherReceiptNorStagingArtifact()
    {
        var workingRoot = Path.Combine(
            Path.GetTempPath(),
            "Pegasus.StreamedArtifactIngressIntegrationTests",
            Guid.NewGuid().ToString("N"));
        var artifactRoot = Path.Combine(workingRoot, "artifacts");
        var original = new byte[] { 0x10, 0x20, 0x30, 0x40 };
        var changed = original.ToArray();
        changed[^1] ^= 0x01;

        try
        {
            await using var database = await LocalDbTestDatabase.CreateAsync(
                localArtifactRootFactory: _ => artifactRoot,
                configureServices: services =>
                {
                    services.AddScoped<IIntakeWorkStore, EfIntakeWorkStore>();
                    services.AddScoped<ReceiveIntake>();
                });
            await using var scope = database.CreateAsyncScope();
            var submission = scope.ServiceProvider.GetRequiredService<ReceiveIntake>();
            var opens = 0;
            var changingSource = new StreamedIntakeSource(
                "evidence.pdf",
                "application/pdf",
                original.Length,
                _ => ValueTask.FromResult<Stream>(new MemoryStream(
                    ++opens == 1 ? original : changed,
                    writable: false)),
                RecordedAtUtc,
                "staff:integration-test",
                new(IntakeSourceChannel.ManualUpload, "changed-stream-source"));

            var retentionException = await Assert.ThrowsAsync<IntakeArtifactRetentionException>(() =>
                submission.ExecuteStreamedAsync(
                    changingSource,
                    "streamed-artifact-changing-source",
                    CancellationToken.None));
            Assert.IsType<IntakeArtifactIntegrityException>(retentionException.InnerException);

            var lengthMismatchSource = new StreamedIntakeSource(
                "evidence.pdf",
                "application/pdf",
                original.Length + 1L,
                _ => ValueTask.FromResult<Stream>(new MemoryStream(original, writable: false)),
                RecordedAtUtc,
                "staff:integration-test",
                new(IntakeSourceChannel.ManualUpload, "declared-length-mismatch"));
            await Assert.ThrowsAsync<InvalidDataException>(() => submission.ExecuteStreamedAsync(
                lengthMismatchSource,
                "streamed-artifact-declared-length-mismatch",
                CancellationToken.None));

            Assert.Equal(0L, await database.ScalarAsync<long>("SELECT COUNT(*) FROM IntakeStagedReceipts"));
            Assert.Equal(0L, await database.ScalarAsync<long>("SELECT COUNT(*) FROM IntakeReceipts"));
            var artifactStore = scope.ServiceProvider.GetRequiredService<IIntakeArtifactStore>();
            Assert.Empty((await artifactStore.ListStagedAsync(10, null, CancellationToken.None)).Items);
        }
        finally
        {
            if (Directory.Exists(workingRoot))
            {
                Directory.Delete(workingRoot, recursive: true);
            }
        }
    }

    [Fact]
    public async Task ReevaluationPreservesThePriorDecisionRecordsInPermanentHistory()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var sourceHash = new string('E', 64);
        var sourceAsset = new IntakeAssetRecord(
            Guid.NewGuid(),
            "uploaded source",
            "reevaluated.eml",
            "message/rfc822",
            IntakeAssetKind.Source,
            IntakeAssetDisposition.Source,
            1,
            sourceHash,
            "reevaluation-storage-key",
            null,
            null,
            null,
            null);
        var originalClassification = MailClassificationResult.Classified(
            MailCategory.NewInstruction,
            [new("attachment.audit-report-notification", true, "The generated title was present.")],
            "Exactly one accepted classification predicate family matched.",
            "qdos_mail_classification",
            1);
        var originalMatch = new CaseMatchEvaluationResult(
            CaseMatchOutcome.NoMatch,
            null,
            null,
            new("12345/1", null, null, null, null),
            [],
            "No case of the provider matches any extracted key.",
            "qdos_case_match",
            1);

        IntakeReceiptDraft Draft(
            IntakeDecision decision,
            MailClassificationResult? classification,
            CaseMatchEvaluationResult? match) => new(
            SourceFileName: "reevaluated.eml",
            MediaType: "message/rfc822",
            SourceLength: 1,
            SourceHash: sourceHash,
            SourceIdentity: new(IntakeSourceChannel.Mailbox, "reevaluation-history-token"),
            ReceivedAtUtc: RecordedAtUtc,
            ProcessedAtUtc: RecordedAtUtc,
            Actor: "system-worker:approved-inbox-poller",
            Decision: decision,
            DecisionReason: "Fixture evaluation.",
            Evidence: [],
            Fields: [],
            InstructionDraft: null,
            MissingFields: [],
            FailureCode: null,
            FailureReason: null,
            SourceReaderKey: "protocol_reader",
            SourceReaderVersion: "1",
            ExtractionPolicyKey: "protocol_policy",
            ExtractionPolicyVersion: 1,
            Assets: [sourceAsset],
            MailClassificationDecision: classification,
            CaseMatchDecision: match);

        await using var scope = database.CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<IIntakeReceiptStore>();
        var stored = await store.StoreAsync(
            Draft(IntakeDecision.NeedsSorting, originalClassification, originalMatch),
            CancellationToken.None);

        var reevaluatedClassification = MailClassificationResult.Unclassified(
            [new("attachment.audit-report-notification", false, "No generated title was present.")],
            "No accepted classification predicate matched; the message fails closed for staff review.",
            "qdos_mail_classification",
            1);
        await store.ReplaceEvaluationAsync(
            Draft(IntakeDecision.NeedsSorting, reevaluatedClassification, null),
            CancellationToken.None);

        await using var context = await scope.ServiceProvider
            .GetRequiredService<Microsoft.EntityFrameworkCore.IDbContextFactory<PegasusDbContext>>()
            .CreateDbContextAsync();
        var reevaluationEvent = Assert.Single(
            await context.IntakeReceiptEvents
                .AsNoTracking()
                .Where(item => item.IntakeReceiptId == stored.Id
                    && item.EventType == "intake_receipt_reevaluated")
                .ToListAsync());
        Assert.Contains("priorDecisions", reevaluationEvent.DetailsJson, StringComparison.Ordinal);
        Assert.Contains("audit", reevaluationEvent.DetailsJson, StringComparison.Ordinal);
        Assert.Contains("12345/1", reevaluationEvent.DetailsJson, StringComparison.Ordinal);

        var reloaded = await scope.ServiceProvider
            .GetRequiredService<IIntakeReceiptQueries>()
            .GetAsync(stored.Id, CancellationToken.None);
        Assert.Equal(
            MailClassificationOutcome.Unclassified,
            reloaded?.MailClassificationDecision?.Outcome);
        Assert.Null(reloaded?.CaseMatchDecision);
    }

    [Fact]
    public async Task ReevaluationLeavesTheSameFinalSearchRows()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var sourceHash = new string('F', 64);
        var sourceAsset = new IntakeAssetRecord(
            Guid.NewGuid(), "uploaded source", "search.eml", "message/rfc822",
            IntakeAssetKind.Source, IntakeAssetDisposition.Source, 1, sourceHash,
            "search-storage-key", null, null, null, null);
        IntakeReceiptDraft Draft(IReadOnlyList<IntakeSearchDocument> documents) => new(
            SourceFileName: "search.eml",
            MediaType: "message/rfc822",
            SourceLength: 1,
            SourceHash: sourceHash,
            SourceIdentity: new(IntakeSourceChannel.Mailbox, "search-rows-token"),
            ReceivedAtUtc: RecordedAtUtc,
            ProcessedAtUtc: RecordedAtUtc,
            Actor: "system-worker:approved-inbox-poller",
            Decision: IntakeDecision.NeedsSorting,
            DecisionReason: "Fixture evaluation.",
            Evidence: [],
            Fields: [],
            InstructionDraft: null,
            MissingFields: [],
            FailureCode: null,
            FailureReason: null,
            SourceReaderKey: "protocol_reader",
            SourceReaderVersion: "1",
            ExtractionPolicyKey: "protocol_policy",
            ExtractionPolicyVersion: 1,
            Assets: [sourceAsset],
            SearchDocuments: documents);
        IntakeSearchDocument[] first =
        [
            new("body", null, "first body text"),
            new("attachment", "a.pdf", "first attachment text", 0)
        ];
        IntakeSearchDocument[] second =
        [
            new("body", null, "second body text"),
            new("attachment", "a.pdf", "second attachment text", 0)
        ];

        await using var scope = database.CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<IIntakeReceiptStore>();
        var stored = await store.StoreAsync(Draft(first), CancellationToken.None);
        await store.ReplaceEvaluationAsync(Draft(second), CancellationToken.None);
        await store.ReplaceEvaluationAsync(Draft(second), CancellationToken.None);

        await using var context = await database.CreateContextAsync();
        var rows = await context.IntakeSearchDocuments
            .AsNoTracking()
            .Where(item => item.IntakeReceiptId == stored.Id)
            .OrderBy(item => item.Ordinal)
            .ToListAsync();
        string?[] expectedText = ["second body text", "second attachment text"];
        Assert.Equal(expectedText, rows.Select(item => item.Text).ToArray());
        Assert.Equal([0, 1], rows.Select(item => item.Ordinal).ToArray());
    }

    [Fact]
    public async Task BatchAllocationStateIsTheHighestAttemptOfEachReceipt()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        IntakeReceiptDraft Draft(string token, string hash) => new(
            SourceFileName: token + ".eml",
            MediaType: "message/rfc822",
            SourceLength: 1,
            SourceHash: hash,
            SourceIdentity: new(IntakeSourceChannel.Mailbox, token),
            ReceivedAtUtc: RecordedAtUtc,
            ProcessedAtUtc: RecordedAtUtc,
            Actor: "system-worker:approved-inbox-poller",
            Decision: IntakeDecision.NeedsSorting,
            DecisionReason: "Fixture evaluation.",
            Evidence: [],
            Fields: [],
            InstructionDraft: null,
            MissingFields: [],
            FailureCode: null,
            FailureReason: null,
            SourceReaderKey: "protocol_reader",
            SourceReaderVersion: "1",
            ExtractionPolicyKey: "protocol_policy",
            ExtractionPolicyVersion: 1,
            Assets: []);

        await using var scope = database.CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<IIntakeReceiptStore>();
        var one = await store.StoreAsync(Draft("attempts-one", new string('1', 64)), CancellationToken.None);
        var two = await store.StoreAsync(Draft("attempts-two", new string('2', 64)), CancellationToken.None);

        await using (var context = await database.CreateContextAsync())
        {
            // Inserted out of order so the highest attempt is neither first nor last.
            foreach (var (receiptId, attempt) in new[] { (one.Id, 2L), (one.Id, 3L), (one.Id, 1L), (two.Id, 1L), (two.Id, 2L) })
            {
                var reference = $"QDOS2609{attempt}";
                await context.Database.ExecuteSqlInterpolatedAsync(
                    $"INSERT INTO IntakeAllocationAttempts (Id, IntakeReceiptId, AttemptNumber, Kind, Status, ExpectedReceiptVersion, CaseType, PrincipalCode, InstructionComplete, ImagesComplete, ActorKind, ActorSubjectId, ActorRolesJson, OperationKey, CommandHash, Reason, StartedAtUtc, CompletedAtUtc, CaseId, CaseReference) VALUES ({Guid.NewGuid()}, {receiptId}, {attempt}, {"automatic"}, {"succeeded"}, {0L}, {"inspection"}, {"QDOS"}, {true}, {false}, {"Automation"}, {"intake-processing"}, {"[]"}, {Guid.NewGuid().ToString("N")}, {new string('B', 64)}, {"Allocation fixture."}, {RecordedAtUtc}, {RecordedAtUtc}, {Guid.NewGuid()}, {reference})");
            }
        }

        var items = (await scope.ServiceProvider.GetRequiredService<IIntakeReceiptQueries>()
            .ListByCursorAsync(null, null, 100, CancellationToken.None)).Items;
        Assert.Equal(
            "QDOS26093",
            items.Single(item => item.Id == one.Id).AllocationState?.CaseReference);
        Assert.Equal(
            "QDOS26092",
            items.Single(item => item.Id == two.Id).AllocationState?.CaseReference);
    }

    [Fact]
    public async Task FullVersionedMailClassificationDecisionReloadsWithoutLosingAuditEvidence()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();

        var classified = MailClassificationResult.Classified(
            MailCategory.NewInstruction,
            [
                new("body.triage-only-request", false, "No email body contains the phrase."),
                new("attachment.audit-report-notification", true, "An attached document contains the generated title.")
            ],
            "Exactly one accepted classification predicate family matched.",
            "qdos_mail_classification",
            1,
            CaseType.Audit,
            isReplyContext: true);

        await using (var scope = database.CreateAsyncScope())
        {
            var store = scope.ServiceProvider.GetRequiredService<IIntakeReceiptStore>();
            var stored = await store.StoreAsync(
                new(
                    SourceFileName: "classification-audit.eml",
                    MediaType: "message/rfc822",
                    SourceLength: 1,
                    SourceHash: new string('B', 64),
                    SourceIdentity: new(IntakeSourceChannel.Mailbox, "classification-audit-token"),
                    ReceivedAtUtc: RecordedAtUtc,
                    ProcessedAtUtc: RecordedAtUtc,
                    Actor: "system-worker:approved-inbox-poller",
                    Decision: IntakeDecision.NeedsSorting,
                    DecisionReason: "The accepted route did not contain a reviewable instruction.",
                    Evidence: [],
                    Fields: [],
                    InstructionDraft: null,
                    MissingFields: [],
                    FailureCode: null,
                    FailureReason: null,
                    SourceReaderKey: "protocol_reader",
                    SourceReaderVersion: "1",
                    ExtractionPolicyKey: "protocol_policy",
                    ExtractionPolicyVersion: 1,
                    MailClassificationDecision: classified),
                CancellationToken.None);

            var reloaded = await scope.ServiceProvider
                .GetRequiredService<IIntakeReceiptQueries>()
                .GetAsync(stored.Id, CancellationToken.None);
            var audit = Assert.IsType<MailClassificationResult>(reloaded?.MailClassificationDecision);
            Assert.Equal(MailClassificationOutcome.Classified, audit.Outcome);
            Assert.Equal(MailCategory.NewInstruction, audit.Category);
            Assert.Equal(CaseType.Audit, audit.CaseType);
            Assert.True(audit.IsReplyContext);
            Assert.Equal("qdos_mail_classification", audit.PolicyKey);
            Assert.Equal(1, audit.PolicyVersion);
            Assert.Equal(2, audit.Predicates.Count);
        }
    }

    [Fact]
    public async Task UnclassifiedMailClassificationDecisionReloadsWithoutACategory()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();

        var ambiguous = MailClassificationResult.Unclassified(
            [new("body.triage-only-request", true, "An email body contains the phrase.")],
            "Predicates for more than one category matched simultaneously; no winner is invented.",
            "qdos_mail_classification",
            1);

        await using (var scope = database.CreateAsyncScope())
        {
            var store = scope.ServiceProvider.GetRequiredService<IIntakeReceiptStore>();
            var stored = await store.StoreAsync(
                new(
                    SourceFileName: "classification-ambiguous.eml",
                    MediaType: "message/rfc822",
                    SourceLength: 1,
                    SourceHash: new string('C', 64),
                    SourceIdentity: new(IntakeSourceChannel.Mailbox, "classification-ambiguous-token"),
                    ReceivedAtUtc: RecordedAtUtc,
                    ProcessedAtUtc: RecordedAtUtc,
                    Actor: "system-worker:approved-inbox-poller",
                    Decision: IntakeDecision.NeedsSorting,
                    DecisionReason: "Competing classification candidates require manual sorting.",
                    Evidence: [],
                    Fields: [],
                    InstructionDraft: null,
                    MissingFields: [],
                    FailureCode: null,
                    FailureReason: null,
                    SourceReaderKey: "protocol_reader",
                    SourceReaderVersion: "1",
                    ExtractionPolicyKey: "protocol_policy",
                    ExtractionPolicyVersion: 1,
                    MailClassificationDecision: ambiguous),
                CancellationToken.None);

            var reloaded = await scope.ServiceProvider
                .GetRequiredService<IIntakeReceiptQueries>()
                .GetAsync(stored.Id, CancellationToken.None);
            var audit = Assert.IsType<MailClassificationResult>(reloaded?.MailClassificationDecision);
            Assert.Equal(MailClassificationOutcome.Unclassified, audit.Outcome);
            Assert.Null(audit.Category);
            Assert.Null(audit.CaseType);
            Assert.Equal(ambiguous.Reason, audit.Reason);
            Assert.Single(audit.Predicates);
        }
    }

    [Fact]
    public async Task FullVersionedMailRouteDecisionReloadsWithoutLosingAuditEvidence()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();

        var decision = new MailRouteEvaluationResult(
            MailRouteDisposition.Accepted,
            new("QDOS", MailRouteKind.DirectPrincipal, "QDOS"),
            [
                new("direct.sender-exactly-one", true, "One transport sender was proved."),
                new("forward.staff-transport", true, "The outer sender is retained staff transport."),
                new("forward.original-exactly-one", true, "One attached original sender was proved."),
                new("direct.principal-identity", true, "The proved original uses the accepted route domain.")
            ],
            "The proved attached original selected the direct route.",
            "qdos_mail_route",
            2,
            [new("staff@collisionengineers.co.uk", "outer message")],
            [new("instructions@qdosassist.co.uk", "attached original")],
            new("instructions@qdosassist.co.uk", "attached original"));

        await using (var scope = database.CreateAsyncScope())
        {
            var store = scope.ServiceProvider.GetRequiredService<IIntakeReceiptStore>();
            var stored = await store.StoreAsync(
                new(
                    SourceFileName: "route-audit.eml",
                    MediaType: "message/rfc822",
                    SourceLength: 1,
                    SourceHash: new string('A', 64),
                    SourceIdentity: new(IntakeSourceChannel.Mailbox, "route-audit-token"),
                    ReceivedAtUtc: RecordedAtUtc,
                    ProcessedAtUtc: RecordedAtUtc,
                    Actor: "system-worker:approved-inbox-poller",
                    Decision: IntakeDecision.NeedsSorting,
                    DecisionReason: "The accepted route did not contain a reviewable instruction.",
                    Evidence: [],
                    Fields: [],
                    InstructionDraft: null,
                    MissingFields: [],
                    FailureCode: null,
                    FailureReason: null,
                    SourceReaderKey: "protocol_reader",
                    SourceReaderVersion: "1",
                    ExtractionPolicyKey: "protocol_policy",
                    ExtractionPolicyVersion: 1,
                    MailRouteDecision: decision),
                CancellationToken.None);

            var reloaded = await scope.ServiceProvider
                .GetRequiredService<IIntakeReceiptQueries>()
                .GetAsync(stored.Id, CancellationToken.None);
            var audit = Assert.IsType<MailRouteEvaluationResult>(reloaded?.MailRouteDecision);
            Assert.Equal(MailRouteDisposition.Accepted, audit.Disposition);
            Assert.Equal("QDOS", audit.SelectedRoute?.RouteOwnerCode);
            Assert.Equal(MailRouteKind.DirectPrincipal, audit.SelectedRoute?.Kind);
            Assert.Equal("QDOS", audit.SelectedRoute?.PrincipalCode);
            Assert.Equal("qdos_mail_route", audit.PolicyKey);
            Assert.Equal(2, audit.PolicyVersion);
            Assert.Equal(4, audit.Predicates.Count);
            Assert.Equal("staff@collisionengineers.co.uk", Assert.Single(audit.TransportIdentities).Address);
            Assert.Equal("instructions@qdosassist.co.uk", Assert.Single(audit.OriginalIdentities).Address);
            Assert.Equal("instructions@qdosassist.co.uk", audit.EffectiveSender?.Address);
            Assert.Equal("attached original", audit.EffectiveSender?.SourceLabel);
        }
    }

    [Fact]
    public async Task ImmutableLocalMailboxPollIsIdempotentAndEntersNormalDurableIntake()
    {
        var workingRoot = Path.Combine(
            Path.GetTempPath(),
            "Pegasus.MailboxIntakeIntegrationTests",
            Guid.NewGuid().ToString("N"));
        // The local root is now the root of a mailbox estate: each mailbox reads the
        // folder its lease names, directly beneath it.
        var inboxRoot = Path.Combine(workingRoot, "approved-inbox");
        var inboxFolder = Path.Combine(inboxRoot, DefaultInboxFolderIdentity);
        var artifactRoot = Path.Combine(workingRoot, "artifacts");
        Directory.CreateDirectory(inboxFolder);
        await File.WriteAllBytesAsync(
            Path.Combine(inboxFolder, "0001-forwarded.eml"),
            CreateInlineForwardedProtocolMessage());

        try
        {
            await using var database = await LocalDbTestDatabase.CreateAsync(
                localArtifactRootFactory: _ => artifactRoot,
                configureServices: services =>
                {
                    services.AddScoped<IIntakeWorkStore, EfIntakeWorkStore>();
                    services.AddScoped<ReceiveIntake>();
                    services.AddScoped<ProcessQueuedIntake>();
                    services.AddLocalApprovedInbox(_ => new(
                        LocalApprovedInboxOptions.RequiredRuntimeProfile,
                        inboxRoot));
                });
            await ActivateMailboxAsync(database, DateTimeOffset.UnixEpoch);

            Guid stagedReceiptId;
            await using (var scope = database.CreateAsyncScope())
            {
                var poll = scope.ServiceProvider.GetRequiredService<PollApprovedInbox>();
                var actor = ActionActor.SystemWorker("approved-inbox-poller");
                Assert.Equal(1, await poll.ExecuteAsync(10, actor, CancellationToken.None));
                Assert.Equal(0, await poll.ExecuteAsync(10, actor, CancellationToken.None));

                Assert.Equal(1L, await database.ScalarAsync<long>("SELECT COUNT(*) FROM IntakeStagedReceipts"));
                Assert.Equal(1L, await database.ScalarAsync<long>("SELECT COUNT(*) FROM IntakeWorkItems"));
                Assert.Equal(1L, await database.ScalarAsync<long>("SELECT COUNT(*) FROM ApprovedInboxPollStates"));

                var workStore = scope.ServiceProvider.GetRequiredService<IIntakeWorkStore>();
                var nowUtc = DateTimeOffset.UtcNow.AddMinutes(1);
                var work = Assert.IsType<IntakeWorkItem>(await workStore.ClaimDispatchAsync(
                    nowUtc,
                    TimeSpan.FromMinutes(1),
                    CancellationToken.None));
                stagedReceiptId = work.StagedReceiptId;
                await workStore.MarkDispatchedAsync(
                    work.Id,
                    Assert.IsType<string>(work.LeaseToken),
                    nowUtc,
                    CancellationToken.None);
                await IntakeWebDriver.CreateProcessor(scope.ServiceProvider)
                    .ExecuteAsync(stagedReceiptId, CancellationToken.None);
            }

            await using (var scope = database.CreateAsyncScope())
            {
                var queries = scope.ServiceProvider.GetRequiredService<IIntakeReceiptQueries>();
                var summary = Assert.Single((await queries.ListByCursorAsync(null, null, 100, CancellationToken.None)).Items);
                // The retained message is named by its subject, as the Graph
                // source names it, not by the file's name on the local disk.
                Assert.Equal("Forwarded protocol container.eml", summary.SourceFileName);
                var receipt = Assert.IsType<IntakeReceipt>(
                    await queries.GetAsync(summary.Id, CancellationToken.None));
                Assert.Equal(IntakeSourceChannel.Mailbox, receipt.SourceIdentity.Channel);
                Assert.Equal(IntakeDecision.CaseCreated, receipt.Decision);
                var route = Assert.IsType<MailRouteEvaluationResult>(receipt.MailRouteDecision);
                Assert.Equal(MailRouteDisposition.Accepted, route.Disposition);
                Assert.Equal(
                    "desk@collisionengineers.co.uk",
                    Assert.Single(route.TransportIdentities).Address);
                Assert.Equal("instructions@qdosassist.co.uk", Assert.Single(route.OriginalIdentities).Address);
                Assert.Equal("instructions@qdosassist.co.uk", route.EffectiveSender?.Address);
            }

            Assert.Equal(1L, await database.ScalarAsync<long>("SELECT COUNT(*) FROM IntakeReceipts"));
            Assert.Equal(1L, await database.ScalarAsync<long>("SELECT COUNT(*) FROM IntakeEvaluations"));
        }
        finally
        {
            if (Directory.Exists(workingRoot))
            {
                Directory.Delete(workingRoot, recursive: true);
            }
        }
    }

    [Fact]
    public async Task OtherwiseUnidentifiedMailKeepsPhotosOnOneParentImageReceipt()
    {
        var workingRoot = Path.Combine(
            Path.GetTempPath(),
            "Pegasus.MailboxImageIntakeIntegrationTests",
            Guid.NewGuid().ToString("N"));
        var inboxRoot = Path.Combine(workingRoot, "approved-inbox");
        var inboxFolder = Path.Combine(inboxRoot, DefaultInboxFolderIdentity);
        var artifactRoot = Path.Combine(workingRoot, "artifacts");
        Directory.CreateDirectory(inboxFolder);
        await File.WriteAllBytesAsync(
            Path.Combine(inboxFolder, "0001-vehicle-photos.eml"),
            CreateUnidentifiedVehiclePhotoMessage());

        try
        {
            await using var database = await LocalDbTestDatabase.CreateAsync(
                localArtifactRootFactory: _ => artifactRoot,
                configureServices: services =>
                {
                    services.AddScoped<IIntakeWorkStore, EfIntakeWorkStore>();
                    services.AddScoped<ReceiveIntake>();
                    services.AddScoped<IIntakeSubmission>(provider =>
                        provider.GetRequiredService<ReceiveIntake>());
                    services.AddScoped<SubmitGroupedIntake>();
                    services.AddScoped<IGroupedIntakeSubmission>(provider =>
                        provider.GetRequiredService<SubmitGroupedIntake>());
                    services.AddScoped<ProcessQueuedIntake>();
                    services.AddSingleton<IVrmRecognitionEngine>(
                        new FakeVrmRecognitionEngine("AB12CDE"));
                    services.AddLocalApprovedInbox(_ => new(
                        LocalApprovedInboxOptions.RequiredRuntimeProfile,
                        inboxRoot));
                });
            await ActivateMailboxAsync(database, DateTimeOffset.UnixEpoch);

            Guid stagedReceiptId;
            Guid parentReceiptId;
            await using (var scope = database.CreateAsyncScope())
            {
                var poll = scope.ServiceProvider.GetRequiredService<PollApprovedInbox>();
                var actor = ActionActor.SystemWorker("approved-inbox-poller");
                Assert.Equal(1, await poll.ExecuteAsync(10, actor, CancellationToken.None));

                var workStore = scope.ServiceProvider.GetRequiredService<IIntakeWorkStore>();
                var nowUtc = DateTimeOffset.UtcNow.AddMinutes(1);
                var work = Assert.IsType<IntakeWorkItem>(await workStore.ClaimDispatchAsync(
                    nowUtc,
                    TimeSpan.FromMinutes(1),
                    CancellationToken.None));
                stagedReceiptId = work.StagedReceiptId;
                await workStore.MarkDispatchedAsync(
                    work.Id,
                    Assert.IsType<string>(work.LeaseToken),
                    nowUtc,
                    CancellationToken.None);

                Assert.Equal(
                    QueuedIntakeProcessingOutcome.Completed,
                    await IntakeWebDriver.CreateProcessor(scope.ServiceProvider)
                        .ExecuteAsync(stagedReceiptId, CancellationToken.None));
            }

            await using (var scope = database.CreateAsyncScope())
            {
                var workStore = scope.ServiceProvider.GetRequiredService<IIntakeWorkStore>();
                var evaluation = Assert.IsType<IntakeEvaluationRevision>(
                    await workStore.GetCompletedEvaluationAsync(stagedReceiptId, CancellationToken.None));
                parentReceiptId = evaluation.ProcessedReceiptId;
                var receipt = Assert.IsType<IntakeReceipt>(await scope.ServiceProvider
                    .GetRequiredService<IIntakeReceiptQueries>().GetAsync(parentReceiptId, CancellationToken.None));
                Assert.Equal(IntakeSourceChannel.Mailbox, receipt.SourceIdentity.Channel);
                Assert.Equal(IntakeDecision.ImageIntakeRegistered, receipt.Decision);
                Assert.Equal(
                    ["vehicle-1.jpg", "vehicle-2.jpg", "vehicle-3.jpg"],
                    InstructionEvidenceImages.Select(receipt.AssetRecords)
                        .Select(asset => asset.FileName)
                        .OrderBy(fileName => fileName, StringComparer.Ordinal));
                Assert.DoesNotContain(receipt.AssetRecords, asset => asset.FileName == "logo.png");
                var outcome = Assert.IsType<RetainedMailOutcome>(await scope.ServiceProvider
                    .GetRequiredService<IGetRetainedMailOutcome>()
                    .ExecuteAsync(ActionActor.Staff(Guid.NewGuid(), [StaffRole.Administrator]), parentReceiptId));
                Assert.Equal(AttachmentOutcomeKind.VehicleImages, outcome.Kind);
                Assert.Equal(AttachmentOutcomeRecordKind.ImageIntake, Assert.IsType<AttachmentOutcomeRecord>(outcome.Record).Kind);
                var heldReceiptOutcome = await scope.ServiceProvider.GetRequiredService<IGetRetainedMailOutcome>()
                    .ExecuteAsync(
                        ActionActor.Staff(Guid.NewGuid(), [StaffRole.Administrator]),
                        parentReceiptId,
                        receipt: receipt);
                Assert.Equal(outcome, heldReceiptOutcome);
            }

            Assert.Equal(0L, await database.ScalarAsync<long>("SELECT COUNT(*) FROM UnidentifiedItems"));
            Assert.Equal(1L, await database.ScalarAsync<long>("SELECT COUNT(*) FROM IntakeStagedReceipts"));
            Assert.Equal(1L, await database.ScalarAsync<long>("SELECT COUNT(*) FROM IntakeReceipts"));

            await using (var replayScope = database.CreateAsyncScope())
            {
                Assert.Equal(
                    QueuedIntakeProcessingOutcome.NoOp,
                    await IntakeWebDriver.CreateProcessor(replayScope.ServiceProvider)
                        .ExecuteAsync(stagedReceiptId, CancellationToken.None));
            }
            Assert.Equal(0L, await database.ScalarAsync<long>("SELECT COUNT(*) FROM IntakeSubmissionGroups"));
            Assert.Equal(0L, await database.ScalarAsync<long>("SELECT COUNT(*) FROM UnidentifiedItems"));

            await using (var scope = database.CreateAsyncScope())
            {
                await IntakeWebDriver.ReconcileGroupedImageIntakeAsync(
                    scope.ServiceProvider,
                    CancellationToken.None);
                var imageQueries = scope.ServiceProvider.GetRequiredService<IImageIntakeQueries>();
                var imageIntake = Assert.Single(await imageQueries
                    .ListAsync(associated: false, state: null, CancellationToken.None));
                Assert.Equal("AB12CDE-01", imageIntake.ImageIntakeReference);
                Assert.Equal("AB12CDE", imageIntake.NormalizedVehicleRegistration);
                Assert.Equal(ImageInitiatedCaseState.AwaitingInstruction, imageIntake.State);
                Assert.Equal(parentReceiptId, imageIntake.OriginReceiptId);
                Assert.Equal(
                    ["vehicle-1.jpg", "vehicle-2.jpg", "vehicle-3.jpg"],
                    (await imageQueries.ListImagesAsync(imageIntake.Id, CancellationToken.None))
                        .Select(image => image.FileName)
                        .OrderBy(fileName => fileName, StringComparer.Ordinal));
            }
        }
        finally
        {
            if (Directory.Exists(workingRoot))
            {
                Directory.Delete(workingRoot, recursive: true);
            }
        }
    }

    [Fact]
    public async Task MalformedMailboxItemIsQuarantinedAndItsCursorDoesNotBlockLaterMail()
    {
        var workingRoot = Path.Combine(
            Path.GetTempPath(),
            "Pegasus.MailboxPoisonIntegrationTests",
            Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(workingRoot);
        var inboxRoot = Path.Combine(workingRoot, "approved-inbox");
        var inboxFolder = Path.Combine(inboxRoot, DefaultInboxFolderIdentity);
        Directory.CreateDirectory(inboxFolder);
        var poisonPath = Path.Combine(inboxFolder, "0001-poison.eml");
        await CreateSizedFileAsync(
            poisonPath,
            TestMailboxContentLength + 1L);
        var validContent = CreateForwardedProtocolMessage();
        await File.WriteAllBytesAsync(
            Path.Combine(inboxFolder, "0002-valid.eml"),
            validContent);

        try
        {
            var clock = new AdjustableTimeProvider(RecordedAtUtc);
            var artifactRoot = Path.Combine(workingRoot, "artifacts");
            var validHash = Convert.ToHexString(SHA256.HashData(validContent));
            using var artifactStore = new FailOnceForHashArtifactStore(artifactRoot, validHash);
            await using var database = await LocalDbTestDatabase.CreateAsync(
                localArtifactRootFactory: _ => artifactRoot,
                configureServices: services =>
                {
                    services.AddSingleton<TimeProvider>(clock);
                    services.AddSingleton<IIntakeArtifactStore>(artifactStore);
                    services.AddSingleton<IIntakeQuarantineArtifactStore>(artifactStore);
                    services.AddScoped<IIntakeWorkStore, EfIntakeWorkStore>();
                    services.AddScoped<ReceiveIntake>();
                    services.AddScoped<ProcessQueuedIntake>();
                    services.AddLocalApprovedInbox(_ => new(
                        LocalApprovedInboxOptions.RequiredRuntimeProfile,
                        inboxRoot,
                        maximumContentLength: TestMailboxContentLength));
                    services.AddScoped(provider => new PollApprovedInbox(
                        provider.GetRequiredService<IApprovedIntakeMailboxes>(),
                        provider.GetRequiredService<IApprovedMailboxPolicy>(),
                        provider.GetRequiredService<IApprovedInboxPollStore>(),
                        provider.GetRequiredService<IApprovedInboxSource>(),
                        provider.GetRequiredService<IIntakeArtifactStore>(),
                        provider.GetRequiredService<IIntakeQuarantineArtifactStore>(),
                        provider.GetRequiredService<ReceiveIntake>(),
                        provider.GetRequiredService<IRetainedMailboxMessageStore>(),
                        provider.GetRequiredService<IOwnReplyDropLog>(),
                        provider.GetRequiredService<TimeProvider>(),
                        TestMailboxContentLength));
                });

            await ActivateMailboxAsync(database, DateTimeOffset.UnixEpoch);
            string poisonStorageKey;
            await using (var firstScope = database.CreateAsyncScope())
            {
                var poll = firstScope.ServiceProvider.GetRequiredService<PollApprovedInbox>();
                var actor = ActionActor.SystemWorker("approved-inbox-poller");
                await Assert.ThrowsAsync<IntakeArtifactRetentionException>(() =>
                    poll.ExecuteAsync(10, actor, CancellationToken.None));

                await using var connection = database.CreateConnection();
                await connection.OpenAsync();
                await using var command = connection.CreateCommand();
                command.CommandText =
                    """
                    SELECT p.StorageKey, p.FailureCode, p.SourceLength, p.SourceHash,
                           p.CursorAfterMessage, s.[Cursor]
                    FROM ApprovedInboxPoisonMessages AS p
                    INNER JOIN ApprovedInboxPollStates AS s
                        ON s.ApprovedMailboxId = p.ApprovedMailboxId;
                    """;
                await using var reader = await command.ExecuteReaderAsync();
                Assert.True(await reader.ReadAsync());
                poisonStorageKey = reader.GetString(0);
                Assert.StartsWith("sha256/", poisonStorageKey, StringComparison.Ordinal);
                Assert.Equal("message_too_large", reader.GetString(1));
                Assert.Equal(
                    TestMailboxContentLength + 1L,
                    reader.GetInt64(2));
                Assert.Equal(64, reader.GetString(3).Length);
                Assert.Equal(reader.GetString(4), reader.GetString(5));
                Assert.False(await reader.ReadAsync());
            }

            var retainedPoison = await artifactStore.ReadAsync(
                poisonStorageKey,
                CancellationToken.None);
            Assert.True(retainedPoison.HasValue);
            Assert.Equal(
                TestMailboxContentLength + 1L,
                retainedPoison.Value.Length);
            Assert.Equal(
                Path.GetFileName(poisonStorageKey),
                Convert.ToHexString(SHA256.HashData(retainedPoison.Value.Span)));
            Assert.Equal(
                TestMailboxContentLength + 1L,
                new FileInfo(poisonPath).Length);

            clock.Advance(TimeSpan.FromSeconds(31));
            await using (var restartedScope = database.CreateAsyncScope())
            {
                var poll = restartedScope.ServiceProvider.GetRequiredService<PollApprovedInbox>();
                var actor = ActionActor.SystemWorker("approved-inbox-poller");
                Assert.Equal(1, await poll.ExecuteAsync(10, actor, CancellationToken.None));
                Assert.Equal(0, await poll.ExecuteAsync(10, actor, CancellationToken.None));

                var workStore = restartedScope.ServiceProvider.GetRequiredService<IIntakeWorkStore>();
                var work = Assert.IsType<IntakeWorkItem>(await workStore.ClaimDispatchAsync(
                    clock.GetUtcNow(),
                    TimeSpan.FromMinutes(1),
                    CancellationToken.None));
                await workStore.MarkDispatchedAsync(
                    work.Id,
                    Assert.IsType<string>(work.LeaseToken),
                    clock.GetUtcNow(),
                    CancellationToken.None);
                await IntakeWebDriver.CreateProcessor(restartedScope.ServiceProvider)
                    .ExecuteAsync(work.StagedReceiptId, CancellationToken.None);
            }

            Assert.Equal(1L, await database.ScalarAsync<long>("SELECT COUNT(*) FROM IntakeReceipts"));
            Assert.Equal(1L, await database.ScalarAsync<long>("SELECT COUNT(*) FROM IntakeStagedReceipts"));
            Assert.Equal(1L, await database.ScalarAsync<long>("SELECT COUNT(*) FROM ApprovedInboxPoisonMessages"));
        }
        finally
        {
            if (Directory.Exists(workingRoot))
            {
                Directory.Delete(workingRoot, recursive: true);
            }
        }
    }

    [Fact]
    public async Task LocalApprovedInboxMaterializesTheEnvelopeLimitAndStreamsOversizeRejection()
    {
        var workingRoot = Path.Combine(
            Path.GetTempPath(),
            "Pegasus.MailboxEnvelopeLimitIntegrationTests",
            Guid.NewGuid().ToString("N"));
        var inboxFolder = Path.Combine(workingRoot, DefaultInboxFolderIdentity);
        Directory.CreateDirectory(inboxFolder);
        await CreateSizedFileAsync(
            Path.Combine(inboxFolder, "0001-boundary.eml"),
            TestMailboxContentLength);
        await CreateSizedFileAsync(
            Path.Combine(inboxFolder, "0002-oversize.eml"),
            TestMailboxContentLength + 1L);

        try
        {
            var artifactRoot = Path.Combine(workingRoot, "artifacts");
            string nextCursor;
            string retainedStorageKey;
            string retainedHash;
            {
                using var artifactStore = new FileSystemIntakeArtifactStore(artifactRoot);
                var services = new ServiceCollection();
                services.AddSingleton<IIntakeArtifactStore>(artifactStore);
                services.AddSingleton<IIntakeQuarantineArtifactStore>(artifactStore);
                services.AddLocalApprovedInbox(_ => new(
                    LocalApprovedInboxOptions.RequiredRuntimeProfile,
                    workingRoot,
                    maximumContentLength: TestMailboxContentLength));
                await using var provider = services.BuildServiceProvider(validateScopes: true);
                var source = provider.GetRequiredService<IApprovedInboxSource>();
                var page = await source.ReadAsync(
                    new(
                        TestMailboxId.From("instructions"),
                        "instructions",
                        "instructions@collisionengineers.co.uk",
                        DefaultInboxFolderIdentity,
                        DateTimeOffset.MinValue,
                        null,
                        "boundary-lease"),
                    10,
                    CancellationToken.None);

                Assert.Equal(2, page.Messages.Count);
                var boundary = page.Messages[0];
                Assert.Equal(
                    TestMailboxContentLength,
                    boundary.MimeContent.Length);
                Assert.Null(boundary.SourceRejection);
                var oversize = page.Messages[1];
                Assert.True(oversize.MimeContent.IsEmpty);
                var rejection = Assert.IsType<ApprovedInboxSourceRejection>(
                    oversize.SourceRejection);
                Assert.Equal("message_too_large", rejection.FailureCode);
                Assert.Equal(
                    TestMailboxContentLength + 1L,
                    rejection.SourceLength);
                retainedHash = Assert.IsType<string>(rejection.SourceHash);
                Assert.Equal(64, retainedHash.Length);
                retainedStorageKey = Assert.IsType<string>(rejection.RetentionKey);
                Assert.Equal(
                    CreateArtifactStorageKey(retainedHash),
                    retainedStorageKey);
                nextCursor = page.NextCursor;
            }

            using var restartedArtifactStore = new FileSystemIntakeArtifactStore(artifactRoot);
            var restartedServices = new ServiceCollection();
            restartedServices.AddSingleton<IIntakeArtifactStore>(restartedArtifactStore);
            restartedServices.AddSingleton<IIntakeQuarantineArtifactStore>(
                restartedArtifactStore);
            restartedServices.AddLocalApprovedInbox(_ => new(
                LocalApprovedInboxOptions.RequiredRuntimeProfile,
                workingRoot,
                maximumContentLength: TestMailboxContentLength));
            await using var restartedProvider =
                restartedServices.BuildServiceProvider(validateScopes: true);
            var restartedSource =
                restartedProvider.GetRequiredService<IApprovedInboxSource>();
            var replay = await restartedSource.ReadAsync(
                new(
                    TestMailboxId.From("instructions"),
                    "instructions",
                    "instructions@collisionengineers.co.uk",
                    DefaultInboxFolderIdentity,
                    DateTimeOffset.MinValue,
                    nextCursor,
                    "restarted-boundary-lease"),
                10,
                CancellationToken.None);
            Assert.Empty(replay.Messages);
            var retained = await restartedArtifactStore.ReadAsync(
                retainedStorageKey,
                CancellationToken.None);
            Assert.True(retained.HasValue);
            Assert.Equal(
                TestMailboxContentLength + 1L,
                retained.Value.Length);
            Assert.Equal(
                retainedHash,
                Convert.ToHexString(SHA256.HashData(retained.Value.Span)));
        }
        finally
        {
            if (Directory.Exists(workingRoot))
            {
                Directory.Delete(workingRoot, recursive: true);
            }
        }
    }

    [Fact]
    public async Task IdentityConflictIsRetainedAndQuarantinedAcrossRestartWithoutBlockingReplay()
    {
        var workingRoot = Path.Combine(
            Path.GetTempPath(),
            "Pegasus.MailboxIdentityConflictIntegrationTests",
            Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(workingRoot);
        var artifactRoot = Path.Combine(workingRoot, "artifacts");
        var originalContent = CreateForwardedProtocolMessage();
        var conflictingContent = originalContent.ToArray();
        conflictingContent[^1] ^= 1;
        var laterContent = new byte[originalContent.Length + 2];
        originalContent.CopyTo(laterContent, 0);
        laterContent[^2] = (byte)'\r';
        laterContent[^1] = (byte)'\n';
        var originalHash = Convert.ToHexString(SHA256.HashData(originalContent));
        var conflictingHash = Convert.ToHexString(SHA256.HashData(conflictingContent));
        var laterHash = Convert.ToHexString(SHA256.HashData(laterContent));
        var inboxSource = new ConflictReplayApprovedInboxSource(
            originalContent,
            conflictingContent,
            laterContent);
        using var artifactStore = new FailOnceForHashArtifactStore(
            artifactRoot,
            conflictingHash);

        try
        {
            var clock = new AdjustableTimeProvider(RecordedAtUtc);
            await using var database = await LocalDbTestDatabase.CreateAsync(
                localArtifactRootFactory: _ => artifactRoot,
                configureServices: services =>
                {
                    services.AddSingleton<TimeProvider>(clock);
                    services.AddSingleton<IIntakeArtifactStore>(artifactStore);
                    services.AddSingleton<IIntakeQuarantineArtifactStore>(artifactStore);
                    services.AddScoped<IIntakeWorkStore, EfIntakeWorkStore>();
                    services.AddScoped<ReceiveIntake>();
                    services.AddLocalApprovedInbox(_ => new(
                        LocalApprovedInboxOptions.RequiredRuntimeProfile,
                        workingRoot));
                    services.AddSingleton<IApprovedInboxSource>(inboxSource);
                });
            await ActivateMailboxAsync(database, DateTimeOffset.UnixEpoch);
            var actor = ActionActor.SystemWorker("approved-inbox-poller");

            await using (var initialScope = database.CreateAsyncScope())
            {
                var poll = initialScope.ServiceProvider.GetRequiredService<PollApprovedInbox>();
                Assert.Equal(1, await poll.ExecuteAsync(10, actor, CancellationToken.None));
                await Assert.ThrowsAsync<IntakeArtifactRetentionException>(() =>
                    poll.ExecuteAsync(10, actor, CancellationToken.None));
            }

            Assert.Equal(
                "cursor-1",
                await database.ScalarAsync<string>(
                    "SELECT [Cursor] FROM ApprovedInboxPollStates"));
            Assert.Equal(
                0L,
                await database.ScalarAsync<long>(
                    "SELECT COUNT(*) FROM ApprovedInboxPoisonMessages"));
            Assert.Equal(
                1L,
                await database.ScalarAsync<long>(
                    "SELECT COUNT(*) FROM IntakeStagedReceipts"));
            Assert.Null(await artifactStore.ReadAsync(
                CreateArtifactStorageKey(conflictingHash),
                CancellationToken.None));

            clock.Advance(TimeSpan.FromSeconds(31));
            await using (var restartedScope = database.CreateAsyncScope())
            {
                var poll = restartedScope.ServiceProvider.GetRequiredService<PollApprovedInbox>();
                Assert.Equal(2, await poll.ExecuteAsync(10, actor, CancellationToken.None));
            }

            await using (var replayScope = database.CreateAsyncScope())
            {
                var poll = replayScope.ServiceProvider.GetRequiredService<PollApprovedInbox>();
                Assert.Equal(1, await poll.ExecuteAsync(10, actor, CancellationToken.None));
                Assert.Equal(0, await poll.ExecuteAsync(10, actor, CancellationToken.None));
            }

            await using (var connection = database.CreateConnection())
            {
                await connection.OpenAsync();
                await using var command = connection.CreateCommand();
                command.CommandText =
                    """
                    SELECT p.ImmutableMessageId, p.SourceLength, p.SourceHash,
                           p.OriginalSourceHash, p.EvidenceMarker, p.StorageKey,
                           p.FailureCode, s.[Cursor]
                    FROM ApprovedInboxPoisonMessages AS p
                    INNER JOIN ApprovedInboxPollStates AS s
                        ON s.ApprovedMailboxId = p.ApprovedMailboxId;
                    """;
                await using var reader = await command.ExecuteReaderAsync();
                Assert.True(await reader.ReadAsync());
                Assert.Equal("shared-immutable-message", reader.GetString(0));
                Assert.Equal(conflictingContent.LongLength, reader.GetInt64(1));
                Assert.Equal(conflictingHash, reader.GetString(2));
                Assert.Equal(originalHash, reader.GetString(3));
                Assert.Equal("identity_conflict", reader.GetString(4));
                Assert.Equal(
                    CreateArtifactStorageKey(conflictingHash),
                    reader.GetString(5));
                Assert.Equal("source_identity_conflict", reader.GetString(6));
                Assert.Equal("cursor-4", reader.GetString(7));
                Assert.False(await reader.ReadAsync());
            }

            Assert.Equal(
                2L,
                await database.ScalarAsync<long>("SELECT COUNT(*) FROM IntakeStagedReceipts"));
            Assert.Equal(
                1L,
                await database.ScalarAsync<long>("SELECT COUNT(*) FROM ApprovedInboxPoisonMessages"));
            Assert.True((await artifactStore.ReadAsync(
                CreateArtifactStorageKey(originalHash),
                CancellationToken.None)).HasValue);
            var retainedConflict = await artifactStore.ReadAsync(
                CreateArtifactStorageKey(conflictingHash),
                CancellationToken.None);
            Assert.True(retainedConflict.HasValue);
            Assert.True(retainedConflict.Value.Span.SequenceEqual(conflictingContent));
            Assert.True((await artifactStore.ReadAsync(
                CreateArtifactStorageKey(laterHash),
                CancellationToken.None)).HasValue);
        }
        finally
        {
            if (Directory.Exists(workingRoot))
            {
                Directory.Delete(workingRoot, recursive: true);
            }
        }
    }

    /// <summary>
    /// A received e-mail is downloaded once. The webhook wake downloads and retains it
    /// without moving the cursor; the five-minute sweep then meets the same message in
    /// the delta, does not download it, and moves the cursor past it. Real intake,
    /// retention and poll stores; only the Graph read is a double.
    /// </summary>
    [Fact]
    public async Task AMessageTheWakeRetainedIsNotDownloadedAgainByTheSweepAndTheCursorMoves()
    {
        var workingRoot = Path.Combine(
            Path.GetTempPath(),
            "Pegasus.MailboxWakeThenDeltaIntegrationTests",
            Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(workingRoot);
        var content = CreateForwardedProtocolMessage("<wake-once@example.invalid>");
        var inboxSource = new WakeThenDeltaApprovedInboxSource(
            content,
            WakeThenDeltaApprovedInboxSource.ImmutableMessageId,
            content,
            "<wake-once@example.invalid>");

        try
        {
            await using var database = await LocalDbTestDatabase.CreateAsync(
                localArtifactRootFactory: _ => Path.Combine(workingRoot, "artifacts"),
                configureServices: services =>
                {
                    services.AddSingleton<TimeProvider>(new AdjustableTimeProvider(RecordedAtUtc));
                    services.AddScoped<IIntakeWorkStore, EfIntakeWorkStore>();
                    services.AddScoped<ReceiveIntake>();
                    services.AddLocalApprovedInbox(_ => new(
                        LocalApprovedInboxOptions.RequiredRuntimeProfile,
                        workingRoot));
                    services.AddSingleton<IApprovedInboxSource>(inboxSource);
                });
            await ActivateMailboxAsync(database, DateTimeOffset.UnixEpoch);
            var mailboxId = TestMailboxId.From("instructions");
            var generation = await database.ScalarAsync<long>(
                $"SELECT MailboxGeneration FROM ApprovedMailboxes WHERE Id = '{mailboxId:D}'");
            var actor = ActionActor.SystemWorker("approved-inbox-poller");

            await using (var wakeScope = database.CreateAsyncScope())
            {
                var poll = wakeScope.ServiceProvider.GetRequiredService<PollApprovedInbox>();
                Assert.Equal(1, await poll.ExecuteNotificationAsync(
                    mailboxId, generation, WakeThenDeltaApprovedInboxSource.ImmutableMessageId,
                    actor, CancellationToken.None));
            }

            Assert.Equal(1, inboxSource.MimeReads);
            await using (var sweepScope = database.CreateAsyncScope())
            {
                var poll = sweepScope.ServiceProvider.GetRequiredService<PollApprovedInbox>();
                Assert.Equal(0, await poll.ExecuteAsync(10, actor, CancellationToken.None));
            }

            Assert.Equal(1, inboxSource.MimeReads);
            Assert.Equal(
                [(WakeThenDeltaApprovedInboxSource.ImmutableMessageId, "<wake-once@example.invalid>")],
                inboxSource.Asked);
            Assert.Equal(
                WakeThenDeltaApprovedInboxSource.CursorAfterTheMessage,
                await database.ScalarAsync<string>("SELECT [Cursor] FROM ApprovedInboxPollStates"));
            Assert.Equal(
                1L,
                await database.ScalarAsync<long>("SELECT COUNT(*) FROM IntakeStagedReceipts"));
            Assert.Equal(
                1L,
                await database.ScalarAsync<long>("SELECT COUNT(*) FROM RetainedMailboxMessages"));
        }
        finally
        {
            if (Directory.Exists(workingRoot))
            {
                Directory.Delete(workingRoot, recursive: true);
            }
        }
    }

    /// <summary>
    /// A second inbox item that reuses the Message-ID the wake retained, with other
    /// bytes, is not the retained message. The sweep downloads it, and intake
    /// quarantines it as a source identity conflict, the poison message staff see.
    /// The retained message and its receipt are unchanged.
    /// </summary>
    [Fact]
    public async Task ASecondItemReusingTheWakesMessageIdIsDownloadedAndQuarantinedAsAConflict()
    {
        var workingRoot = Path.Combine(
            Path.GetTempPath(),
            "Pegasus.MailboxWakeThenConflictIntegrationTests",
            Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(workingRoot);
        var originalContent = CreateForwardedProtocolMessage("<reused@example.invalid>");
        var conflictingContent = originalContent.ToArray();
        conflictingContent[^1] ^= 1;
        var originalHash = Convert.ToHexString(SHA256.HashData(originalContent));
        var conflictingHash = Convert.ToHexString(SHA256.HashData(conflictingContent));
        const string secondItemId = "second-immutable-message";
        var inboxSource = new WakeThenDeltaApprovedInboxSource(
            originalContent,
            secondItemId,
            conflictingContent,
            "<reused@example.invalid>");

        try
        {
            await using var database = await LocalDbTestDatabase.CreateAsync(
                localArtifactRootFactory: _ => Path.Combine(workingRoot, "artifacts"),
                configureServices: services =>
                {
                    services.AddSingleton<TimeProvider>(new AdjustableTimeProvider(RecordedAtUtc));
                    services.AddScoped<IIntakeWorkStore, EfIntakeWorkStore>();
                    services.AddScoped<ReceiveIntake>();
                    services.AddLocalApprovedInbox(_ => new(
                        LocalApprovedInboxOptions.RequiredRuntimeProfile,
                        workingRoot));
                    services.AddSingleton<IApprovedInboxSource>(inboxSource);
                });
            await ActivateMailboxAsync(database, DateTimeOffset.UnixEpoch);
            var mailboxId = TestMailboxId.From("instructions");
            var generation = await database.ScalarAsync<long>(
                $"SELECT MailboxGeneration FROM ApprovedMailboxes WHERE Id = '{mailboxId:D}'");
            var actor = ActionActor.SystemWorker("approved-inbox-poller");

            await using (var wakeScope = database.CreateAsyncScope())
            {
                var poll = wakeScope.ServiceProvider.GetRequiredService<PollApprovedInbox>();
                Assert.Equal(1, await poll.ExecuteNotificationAsync(
                    mailboxId, generation, WakeThenDeltaApprovedInboxSource.ImmutableMessageId,
                    actor, CancellationToken.None));
            }

            await using (var sweepScope = database.CreateAsyncScope())
            {
                var poll = sweepScope.ServiceProvider.GetRequiredService<PollApprovedInbox>();
                Assert.Equal(1, await poll.ExecuteAsync(10, actor, CancellationToken.None));
            }

            Assert.Equal(2, inboxSource.MimeReads);
            Assert.Equal([(secondItemId, "<reused@example.invalid>")], inboxSource.Asked);
            await using (var connection = database.CreateConnection())
            {
                await connection.OpenAsync();
                await using var command = connection.CreateCommand();
                command.CommandText =
                    """
                    SELECT p.ImmutableMessageId, p.SourceHash, p.OriginalSourceHash,
                           p.EvidenceMarker, p.FailureCode, s.[Cursor]
                    FROM ApprovedInboxPoisonMessages AS p
                    INNER JOIN ApprovedInboxPollStates AS s
                        ON s.ApprovedMailboxId = p.ApprovedMailboxId;
                    """;
                await using var reader = await command.ExecuteReaderAsync();
                Assert.True(await reader.ReadAsync());
                Assert.Equal(secondItemId, reader.GetString(0));
                Assert.Equal(conflictingHash, reader.GetString(1));
                Assert.Equal(originalHash, reader.GetString(2));
                Assert.Equal("identity_conflict", reader.GetString(3));
                Assert.Equal("source_identity_conflict", reader.GetString(4));
                Assert.Equal(WakeThenDeltaApprovedInboxSource.CursorAfterTheMessage, reader.GetString(5));
                Assert.False(await reader.ReadAsync());
            }

            Assert.Equal(
                1L,
                await database.ScalarAsync<long>("SELECT COUNT(*) FROM IntakeStagedReceipts"));
            Assert.Equal(
                WakeThenDeltaApprovedInboxSource.ImmutableMessageId,
                await database.ScalarAsync<string>("SELECT ImmutableMessageId FROM RetainedMailboxMessages"));
        }
        finally
        {
            if (Directory.Exists(workingRoot))
            {
                Directory.Delete(workingRoot, recursive: true);
            }
        }
    }

    /// <summary>
    /// A notification that finds another poll holding the mailbox's lease is
    /// recorded, not dropped. Once the holder completes, the pending-wake poll reads
    /// the delta, ingests the message once and clears the record.
    /// </summary>
    [Fact]
    public Task ANotificationThatFindsTheLeaseHeldIsRecordedAndIngestedOnceAfterTheHolderCompletes() =>
        WithPendingWakeDatabaseAsync(
            "Pegasus.MailboxPendingWakeHeldLeaseIntegrationTests",
            async (database, clock, inboxSource) =>
            {
                var mailboxId = TestMailboxId.From("instructions");
                var generation = await database.ScalarAsync<long>(
                    $"SELECT MailboxGeneration FROM ApprovedMailboxes WHERE Id = '{mailboxId:D}'");
                var actor = ActionActor.SystemWorker("approved-inbox-poller");
                await using var scope = database.CreateAsyncScope();
                var pollStore = scope.ServiceProvider.GetRequiredService<IApprovedInboxPollStore>();
                var poll = scope.ServiceProvider.GetRequiredService<PollApprovedInbox>();
                var holder = Assert.IsType<ApprovedInboxPollLease>(await pollStore.ClaimAsync(
                    await PollableMailboxAsync(scope.ServiceProvider), ApprovedInboxClaimKind.Sweep,
                    clock.GetUtcNow(), TimeSpan.FromMinutes(1), CancellationToken.None));

                Assert.Equal(0, await poll.ExecuteNotificationAsync(
                    mailboxId, generation, WakeThenDeltaApprovedInboxSource.ImmutableMessageId,
                    actor, CancellationToken.None));
                Assert.Equal([mailboxId], await pollStore.ListPendingWakeAsync(CancellationToken.None));
                Assert.Equal(0, inboxSource.MimeReads);

                await pollStore.CompleteAsync(
                    mailboxId, holder.LeaseToken, "holder-cursor", clock.GetUtcNow(), CancellationToken.None);
                Assert.Equal(1, await poll.ExecutePendingWakesAsync(10, actor, CancellationToken.None));
                Assert.Equal(0, await poll.ExecutePendingWakesAsync(10, actor, CancellationToken.None));

                Assert.Empty(await pollStore.ListPendingWakeAsync(CancellationToken.None));
                Assert.Equal(1, inboxSource.MimeReads);
                Assert.Equal(
                    1L,
                    await database.ScalarAsync<long>("SELECT COUNT(*) FROM IntakeStagedReceipts"));
            });

    /// <summary>
    /// A wake within the retry delay of a failed poll finds the mailbox not yet due.
    /// It is recorded, and the pending-wake poll answers it once the clock passes the
    /// mailbox's due time.
    /// </summary>
    [Fact]
    public Task AWakeThatFindsTheMailboxNotYetDueIsRecordedAndPolledOnceItIsDue() =>
        WithPendingWakeDatabaseAsync(
            "Pegasus.MailboxPendingWakeNotDueIntegrationTests",
            async (database, clock, inboxSource) =>
            {
                var mailboxId = TestMailboxId.From("instructions");
                var actor = ActionActor.SystemWorker("approved-inbox-poller");
                await using var scope = database.CreateAsyncScope();
                var pollStore = scope.ServiceProvider.GetRequiredService<IApprovedInboxPollStore>();
                var poll = scope.ServiceProvider.GetRequiredService<PollApprovedInbox>();
                var failed = Assert.IsType<ApprovedInboxPollLease>(await pollStore.ClaimAsync(
                    await PollableMailboxAsync(scope.ServiceProvider), ApprovedInboxClaimKind.Sweep,
                    clock.GetUtcNow(), TimeSpan.FromMinutes(1), CancellationToken.None));
                await pollStore.ReleaseAsync(
                    mailboxId, failed.LeaseToken, clock.GetUtcNow().AddSeconds(30),
                    "mailbox_poll_failure", CancellationToken.None);

                Assert.Equal(0, await poll.ExecuteMailboxAsync(mailboxId, 10, actor, CancellationToken.None));
                Assert.Equal(0, await poll.ExecutePendingWakesAsync(10, actor, CancellationToken.None));
                Assert.Equal([mailboxId], await pollStore.ListPendingWakeAsync(CancellationToken.None));

                clock.Advance(TimeSpan.FromSeconds(31));
                Assert.Equal(1, await poll.ExecutePendingWakesAsync(10, actor, CancellationToken.None));

                Assert.Empty(await pollStore.ListPendingWakeAsync(CancellationToken.None));
                Assert.Equal(1, inboxSource.MimeReads);
            });

    /// <summary>
    /// What the claim records, in the store itself: a blocked sweep records nothing,
    /// a blocked wake records itself, a granted message read leaves the record (it
    /// reads no delta), and a Graph scope rebind clears it with the cursor.
    /// </summary>
    [Fact]
    public Task ABlockedSweepRecordsNothingAGrantedMessageWakeKeepsTheRecordAndARebindClearsIt() =>
        WithPendingWakeDatabaseAsync(
            "Pegasus.MailboxPendingWakeStoreIntegrationTests",
            async (database, clock, _) =>
            {
                var nowUtc = clock.GetUtcNow();
                var leaseDuration = TimeSpan.FromMinutes(1);
                await using var scope = database.CreateAsyncScope();
                var pollStore = scope.ServiceProvider.GetRequiredService<IApprovedInboxPollStore>();
                var mailbox = await PollableMailboxAsync(scope.ServiceProvider);
                var holder = Assert.IsType<ApprovedInboxPollLease>(await pollStore.ClaimAsync(
                    mailbox, ApprovedInboxClaimKind.Sweep, nowUtc, leaseDuration, CancellationToken.None));

                Assert.Null(await pollStore.ClaimAsync(
                    mailbox, ApprovedInboxClaimKind.Sweep, nowUtc, leaseDuration, CancellationToken.None));
                Assert.Empty(await pollStore.ListPendingWakeAsync(CancellationToken.None));
                Assert.Null(await pollStore.ClaimAsync(
                    mailbox, ApprovedInboxClaimKind.MailboxWake, nowUtc, leaseDuration, CancellationToken.None));
                Assert.Equal(
                    [mailbox.ApprovedMailboxId],
                    await pollStore.ListPendingWakeAsync(CancellationToken.None));

                await pollStore.CompleteNotificationAsync(
                    mailbox.ApprovedMailboxId, holder.LeaseToken, CancellationToken.None);
                var messageRead = Assert.IsType<ApprovedInboxPollLease>(await pollStore.ClaimAsync(
                    mailbox, ApprovedInboxClaimKind.MessageWake, nowUtc, leaseDuration, CancellationToken.None));
                await pollStore.CompleteNotificationAsync(
                    mailbox.ApprovedMailboxId, messageRead.LeaseToken, CancellationToken.None);
                Assert.Equal(
                    [mailbox.ApprovedMailboxId],
                    await pollStore.ListPendingWakeAsync(CancellationToken.None));

                await database.ExecuteAsync($"""
                    UPDATE ApprovedMailboxes
                    SET InboxFolderIdentity = 'rebound-inbox', MailboxGeneration = MailboxGeneration + 1
                    WHERE Id = '{mailbox.ApprovedMailboxId:D}';
                    """);
                Assert.IsType<ApprovedInboxPollLease>(await pollStore.ClaimAsync(
                    await PollableMailboxAsync(scope.ServiceProvider), ApprovedInboxClaimKind.MessageWake,
                    nowUtc, leaseDuration, CancellationToken.None));
                Assert.Empty(await pollStore.ListPendingWakeAsync(CancellationToken.None));
            });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task KnownSourceTerminalOutcomeSurvivesRestartAndDoesNotBlockLaterMail(
        bool deleteObserved)
    {
        var workingRoot = Path.Combine(
            Path.GetTempPath(),
            "Pegasus.MailboxKnownSourceTerminalIntegrationTests",
            Guid.NewGuid().ToString("N"));
        var inboxFolder = Path.Combine(workingRoot, DefaultInboxFolderIdentity);
        Directory.CreateDirectory(inboxFolder);
        var itemPath = Path.Combine(inboxFolder, "0001-observed.eml");
        var laterPath = Path.Combine(inboxFolder, "0002-later.eml");
        var originalContent = CreateForwardedProtocolMessage("<observed@example.invalid>");
        var laterContent = CreateForwardedProtocolMessage("<later@example.invalid>");
        var changedContent = originalContent.ToArray();
        changedContent[^1] ^= 1;
        var originalHash = Convert.ToHexString(SHA256.HashData(originalContent));
        var changedHash = Convert.ToHexString(SHA256.HashData(changedContent));
        await File.WriteAllBytesAsync(itemPath, originalContent);

        try
        {
            var clock = new AdjustableTimeProvider(RecordedAtUtc);
            await using var database = await LocalDbTestDatabase.CreateAsync(
                localArtifactRootFactory: _ => Path.Combine(workingRoot, "artifacts"),
                configureServices: services =>
                {
                    services.AddSingleton<TimeProvider>(clock);
                    services.AddScoped<IIntakeWorkStore, EfIntakeWorkStore>();
                    services.AddScoped<ReceiveIntake>();
                    services.AddLocalApprovedInbox(_ => new(
                        LocalApprovedInboxOptions.RequiredRuntimeProfile,
                        workingRoot));
                });
            await ActivateMailboxAsync(database, DateTimeOffset.UnixEpoch);
            var actor = ActionActor.SystemWorker("approved-inbox-poller");
            await using (var initialScope = database.CreateAsyncScope())
            {
                var poll = initialScope.ServiceProvider.GetRequiredService<PollApprovedInbox>();
                Assert.Equal(1, await poll.ExecuteAsync(10, actor, CancellationToken.None));
            }

            if (deleteObserved)
            {
                File.Delete(itemPath);
            }
            else
            {
                await File.WriteAllBytesAsync(itemPath, changedContent);
            }

            await File.WriteAllBytesAsync(laterPath, laterContent);
            await using (var restartedScope = database.CreateAsyncScope())
            {
                var poll = restartedScope.ServiceProvider.GetRequiredService<PollApprovedInbox>();
                Assert.Equal(2, await poll.ExecuteAsync(10, actor, CancellationToken.None));
            }

            await using var verificationScope = database.CreateAsyncScope();
            var restartedPoll =
                verificationScope.ServiceProvider.GetRequiredService<PollApprovedInbox>();
            Assert.Equal(
                0,
                await restartedPoll.ExecuteAsync(10, actor, CancellationToken.None));
            Assert.Equal(
                2L,
                await database.ScalarAsync<long>("SELECT COUNT(*) FROM IntakeStagedReceipts"));
            Assert.Equal(
                1L,
                await database.ScalarAsync<long>("SELECT COUNT(*) FROM ApprovedInboxPoisonMessages"));

            string? storageKey;
            await using (var connection = database.CreateConnection())
            {
                await connection.OpenAsync();
                await using var command = connection.CreateCommand();
                command.CommandText =
                    """
                    SELECT SourceLength, SourceHash, OriginalSourceHash,
                           EvidenceMarker, StorageKey, FailureCode
                    FROM ApprovedInboxPoisonMessages;
                    """;
                await using var reader = await command.ExecuteReaderAsync();
                Assert.True(await reader.ReadAsync());
                Assert.Equal(originalHash, reader.GetString(2));
                if (deleteObserved)
                {
                    Assert.True(reader.IsDBNull(0));
                    Assert.True(reader.IsDBNull(1));
                    Assert.Equal("missing", reader.GetString(3));
                    Assert.True(reader.IsDBNull(4));
                    Assert.Equal("immutable_source_missing", reader.GetString(5));
                    storageKey = null;
                }
                else
                {
                    Assert.Equal(changedContent.LongLength, reader.GetInt64(0));
                    Assert.Equal(changedHash, reader.GetString(1));
                    Assert.Equal("changed", reader.GetString(3));
                    storageKey = reader.GetString(4);
                    Assert.Equal(
                        CreateArtifactStorageKey(changedHash),
                        storageKey);
                    Assert.Equal("immutable_source_changed", reader.GetString(5));
                }

                Assert.False(await reader.ReadAsync());
            }

            var artifactStore =
                verificationScope.ServiceProvider.GetRequiredService<IIntakeArtifactStore>();
            if (deleteObserved)
            {
                Assert.Null(storageKey);
            }
            else
            {
                var retainedChanged = await artifactStore.ReadAsync(
                    Assert.IsType<string>(storageKey),
                    CancellationToken.None);
                Assert.True(retainedChanged.HasValue);
                Assert.True(retainedChanged.Value.Span.SequenceEqual(changedContent));
            }
        }
        finally
        {
            if (Directory.Exists(workingRoot))
            {
                Directory.Delete(workingRoot, recursive: true);
            }
        }
    }

    [Fact]
    public void LocalApprovedInboxActivationFailsClosedOutsideOfflineProfile()
    {
        var exception = Assert.Throws<InvalidOperationException>(() => new LocalApprovedInboxOptions(
            "Production",
            Path.GetTempPath()));

        Assert.Contains("disabled", exception.Message, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// The Graph read as the wake and the sweep see it: the wake reads its message, and
    /// the delta lists one item with the same Internet message id and asks the mailbox
    /// whether it holds that item before it reads it. The delta item is either the
    /// wake's own message or another item with its own id and bytes.
    /// </summary>
    private sealed class WakeThenDeltaApprovedInboxSource(
        ReadOnlyMemory<byte> wakeContent,
        string deltaImmutableMessageId,
        ReadOnlyMemory<byte> deltaContent,
        string internetMessageIdentity) : IApprovedInboxSource
    {
        internal const string ImmutableMessageId = "wake-immutable-message";
        internal const string CursorAfterTheMessage = "cursor-after-the-message";

        internal int MimeReads { get; private set; }

        internal List<(string ImmutableMessageId, string InternetMessageIdentity)> Asked { get; } = [];

        private ApprovedInboxMessage Read(
            string immutableMessageId,
            ReadOnlyMemory<byte> content,
            string cursor)
        {
            MimeReads++;
            return new(immutableMessageId, $"{immutableMessageId}.eml", content, RecordedAtUtc, cursor)
            {
                RetainedMetadata = new(
                    DefaultInboxFolderIdentity,
                    "conversation-1",
                    internetMessageIdentity,
                    [],
                    "sender@example.invalid",
                    "Sender",
                    ["instructions@collisionengineers.co.uk"],
                    [],
                    ["sender@example.invalid"],
                    "Subject",
                    "Body",
                    [],
                    IsRead: false)
            };
        }

        public Task<ApprovedInboxMessage?> ReadNotifiedAsync(
            ApprovedInboxPollLease lease,
            string immutableMessageId,
            CancellationToken cancellationToken) =>
            Task.FromResult<ApprovedInboxMessage?>(Read(ImmutableMessageId, wakeContent, "not-a-scan-cursor"));

        public Task<ApprovedInboxPage> ReadAsync(
            ApprovedInboxPollLease lease,
            int maximumMessages,
            CancellationToken cancellationToken) =>
            throw new InvalidOperationException(
                "The sweep must offer the mailbox the chance to skip a retained message.");

        public async Task<ApprovedInboxPage> ReadAsync(
            ApprovedInboxPollLease lease,
            int maximumMessages,
            RetainedMessageCheck alreadyRetained,
            CancellationToken cancellationToken)
        {
            Asked.Add((deltaImmutableMessageId, internetMessageIdentity));
            return await alreadyRetained(deltaImmutableMessageId, internetMessageIdentity, cancellationToken)
                ? new([], CursorAfterTheMessage)
                : new([Read(deltaImmutableMessageId, deltaContent, CursorAfterTheMessage)], CursorAfterTheMessage);
        }
    }

    private sealed class ConflictReplayApprovedInboxSource(
        ReadOnlyMemory<byte> originalContent,
        ReadOnlyMemory<byte> conflictingContent,
        ReadOnlyMemory<byte> laterContent) : IApprovedInboxSource
    {
        public Task<ApprovedInboxPage> ReadAsync(
            ApprovedInboxPollLease lease,
            int maximumMessages,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var page = lease.Cursor switch
            {
                null => new ApprovedInboxPage(
                    [
                        new(
                            "shared-immutable-message",
                            "shared.eml",
                            originalContent,
                            RecordedAtUtc,
                            "cursor-1")
                    ],
                    "cursor-1"),
                "cursor-1" => new ApprovedInboxPage(
                    [
                        new(
                            "shared-immutable-message",
                            "shared.eml",
                            conflictingContent,
                            RecordedAtUtc,
                            "cursor-2"),
                        new(
                            "later-immutable-message",
                            "later.eml",
                            laterContent,
                            RecordedAtUtc.AddMinutes(1),
                            "cursor-3")
                    ],
                    "cursor-3"),
                "cursor-3" => new ApprovedInboxPage(
                    [
                        new(
                            "shared-immutable-message",
                            "shared.eml",
                            originalContent,
                            RecordedAtUtc,
                            "cursor-4")
                    ],
                    "cursor-4"),
                "cursor-4" => new ApprovedInboxPage([], "cursor-4"),
                _ => throw new InvalidDataException("The test source received an unknown cursor.")
            };
            if (page.Messages.Count > maximumMessages)
            {
                throw new InvalidOperationException("The requested test page is too small.");
            }

            return Task.FromResult(page);
        }
    }

    private sealed class FailOnceForHashArtifactStore(
        string rootPath,
        string failureHash) : IIntakeArtifactStore, IIntakeQuarantineArtifactStore, IDisposable
    {
        private readonly FileSystemIntakeArtifactStore inner = new(rootPath);
        private int remainingFailures = 1;

        public Task<string> StoreAsync(
            string contentHash,
            ReadOnlyMemory<byte> content,
            CancellationToken cancellationToken)
        {
            var actualHash = Convert.ToHexString(SHA256.HashData(content.Span));
            if (!string.Equals(actualHash, contentHash, StringComparison.Ordinal))
            {
                throw new IntakeArtifactIntegrityException();
            }

            if (string.Equals(contentHash, failureHash, StringComparison.Ordinal)
                && Interlocked.Exchange(ref remainingFailures, 0) == 1)
            {
                throw new IOException("Injected artifact retention failure.");
            }

            return inner.StoreAsync(contentHash, content, cancellationToken);
        }

        public Task<StagedArtifactInventoryItem> StageAsync(
            Guid stagedReceiptId,
            string contentHash,
            Stream content,
            long contentLength,
            DateTimeOffset firstSeenAtUtc,
            CancellationToken cancellationToken)
        {
            if (string.Equals(contentHash, failureHash, StringComparison.Ordinal)
                && Interlocked.Exchange(ref remainingFailures, 0) == 1)
            {
                throw new IOException("Injected artifact retention failure.");
            }

            return inner.StageAsync(
                stagedReceiptId,
                contentHash,
                content,
                contentLength,
                firstSeenAtUtc,
                cancellationToken);
        }

        public Task<ReadOnlyMemory<byte>?> ReadByHashAsync(string contentHash, CancellationToken cancellationToken) =>
            inner.ReadByHashAsync(contentHash, cancellationToken);

        public Task<ReadOnlyMemory<byte>?> ReadAsync(
            string storageKey,
            CancellationToken cancellationToken) =>
            inner.ReadAsync(storageKey, cancellationToken);

        public Task<IntakeQuarantineArtifact> StoreStreamAsync(
            Stream content,
            long contentLength,
            CancellationToken cancellationToken) =>
            inner.StoreStreamAsync(content, contentLength, cancellationToken);

        public Task VerifyAsync(
            IntakeQuarantineArtifact artifact,
            CancellationToken cancellationToken) =>
            inner.VerifyAsync(artifact, cancellationToken);

        public void Dispose()
        {
            inner.Dispose();
            GC.SuppressFinalize(this);
        }
    }

    private sealed class AdjustableTimeProvider(DateTimeOffset initialUtcNow) : TimeProvider
    {
        private DateTimeOffset currentUtcNow = initialUtcNow;

        public override DateTimeOffset GetUtcNow() => currentUtcNow;

        public void Advance(TimeSpan duration) => currentUtcNow = currentUtcNow.Add(duration);
    }

    private static async Task CreateSizedFileAsync(string path, long length)
    {
        await using var stream = new FileStream(
            path,
            FileMode.CreateNew,
            FileAccess.Write,
            FileShare.None,
            bufferSize: 1,
            FileOptions.Asynchronous);
        stream.SetLength(length);
        await stream.FlushAsync();
    }

    private static string CreateArtifactStorageKey(string contentHash) =>
        $"sha256/{contentHash[..2]}/{contentHash}";

    private static byte[] CreateForwardedProtocolMessage(string? messageId = null)
    {
        var original = new MimeMessage
        {
            Subject = "Attached protocol message",
            Body = new TextPart("plain") { Text = "Protocol-only attached content." }
        };
        original.From.Add(new MailboxAddress("Original", "original@example.invalid"));
        original.To.Add(new MailboxAddress("Inbox", "inbox@example.invalid"));

        var attached = new MessagePart
        {
            Message = original,
            ContentDisposition = new ContentDisposition(ContentDisposition.Attachment)
            {
                FileName = "original.eml"
            }
        };
        var outer = new MimeMessage
        {
            Subject = "Forwarded protocol container",
            Body = new Multipart("mixed")
            {
                new TextPart("plain") { Text = "Protocol-only outer content." },
                attached
            }
        };
        outer.From.Add(new MailboxAddress(
            "Technical Forwarder",
            "technical-forwarder@collisionengineers.co.uk"));
        outer.To.Add(new MailboxAddress("Approved Inbox", "instructions@collisionengineers.co.uk"));
        if (messageId is not null)
        {
            outer.MessageId = messageId;
        }

        using var stream = new MemoryStream();
        outer.WriteTo(stream);
        return stream.ToArray();
    }

    private static byte[] CreateUnidentifiedVehiclePhotoMessage()
    {
        var body = new Multipart("mixed")
        {
            new TextPart("plain") { Text = "Vehicle photographs attached." },
            // A decodable 1x1 logo: the photograph rule drops it by size. An
            // undecodable image has no size and is kept, so the vehicle
            // photographs below stay as they are.
            ImagePart("logo.png", ContentDisposition.Inline, Convert.FromBase64String(MultiFormatFixture.TinyPngBase64)),
            ImagePart("vehicle-1.jpg", ContentDisposition.Attachment, [1]),
            ImagePart("vehicle-2.jpg", ContentDisposition.Attachment, [2]),
            ImagePart("vehicle-3.jpg", ContentDisposition.Attachment, [3])
        };
        var message = new MimeMessage
        {
            Subject = "Vehicle photographs",
            Body = body
        };
        message.From.Add(new MailboxAddress(
            "Unrecognised sender",
            "unknown@example.invalid"));
        message.To.Add(new MailboxAddress(
            "Approved Inbox",
            "instructions@collisionengineers.co.uk"));

        using var stream = new MemoryStream();
        message.WriteTo(stream);
        return stream.ToArray();

        // Base64, as mail carries images: written as 7-bit text, a PNG's
        // signature bytes (CR LF among them) are mangled, the reader cannot
        // decode it, and an image of unknown size is kept.
        static MimePart ImagePart(string fileName, string disposition, byte[] bytes) =>
            new("image", fileName.EndsWith(".png", StringComparison.Ordinal) ? "png" : "jpeg")
            {
                FileName = fileName,
                ContentDisposition = new ContentDisposition(disposition),
                ContentTransferEncoding = ContentEncoding.Base64,
                Content = new MimeContent(new MemoryStream(bytes))
            };
    }

    /// <summary>
    /// Real intake, retention and poll stores over an activated mailbox whose delta
    /// lists one message, with a clock the test moves. Only the Graph read is a double.
    /// </summary>
    private static async Task WithPendingWakeDatabaseAsync(
        string workingFolder,
        Func<LocalDbTestDatabase, AdjustableTimeProvider, WakeThenDeltaApprovedInboxSource, Task> test)
    {
        var workingRoot = Path.Combine(Path.GetTempPath(), workingFolder, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(workingRoot);
        var content = CreateForwardedProtocolMessage("<pending-wake@example.invalid>");
        var inboxSource = new WakeThenDeltaApprovedInboxSource(
            content,
            WakeThenDeltaApprovedInboxSource.ImmutableMessageId,
            content,
            "<pending-wake@example.invalid>");
        var clock = new AdjustableTimeProvider(RecordedAtUtc);

        try
        {
            await using var database = await LocalDbTestDatabase.CreateAsync(
                localArtifactRootFactory: _ => Path.Combine(workingRoot, "artifacts"),
                configureServices: services =>
                {
                    services.AddSingleton<TimeProvider>(clock);
                    services.AddScoped<IIntakeWorkStore, EfIntakeWorkStore>();
                    services.AddScoped<ReceiveIntake>();
                    services.AddLocalApprovedInbox(_ => new(
                        LocalApprovedInboxOptions.RequiredRuntimeProfile,
                        workingRoot));
                    services.AddSingleton<IApprovedInboxSource>(inboxSource);
                });
            await ActivateMailboxAsync(database, DateTimeOffset.UnixEpoch);
            await test(database, clock, inboxSource);
        }
        finally
        {
            if (Directory.Exists(workingRoot))
            {
                Directory.Delete(workingRoot, recursive: true);
            }
        }
    }

    private static async Task<ApprovedIntakeMailbox> PollableMailboxAsync(IServiceProvider services) =>
        Assert.IsType<ApprovedIntakeMailbox>(await services
            .GetRequiredService<IApprovedIntakeMailboxes>()
            .GetPollableAsync(TestMailboxId.From("instructions"), CancellationToken.None));

    private static Task ActivateMailboxAsync(
        LocalDbTestDatabase database,
        DateTimeOffset activatedAtUtc) =>
        database.ExecuteAsync(
            $"""
            UPDATE ApprovedMailboxes
            SET MailboxIdentity = 'instructions', InboxFolderIdentity = '{DefaultInboxFolderIdentity}',
                ActivatedAtUtc = '{activatedAtUtc:O}'
            WHERE Id = '{TestMailboxId.From("instructions"):D}';
            """);

    private static readonly DateTimeOffset SeekNowUtc = new(2031, 6, 1, 9, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task IntakeDispatchClaimTakesTheEarliestDueItemOfEitherWaitingStateAndNeverOneNotYetDue()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var pending = await SeedIntakeWorkAsync(database, "pending", SeekNowUtc.AddMinutes(-1));
        var retry = await SeedIntakeWorkAsync(database, "retry_scheduled", SeekNowUtc.AddMinutes(-5));
        var notDue = await SeedIntakeWorkAsync(database, "pending", SeekNowUtc.AddMinutes(5));
        var store = await IntakeSeekStoreAsync(database);

        Assert.Equal(retry, (await ClaimIntakeAtSeekNowAsync(store))?.Id);
        Assert.Equal(pending, (await ClaimIntakeAtSeekNowAsync(store))?.Id);
        Assert.Null(await ClaimIntakeAtSeekNowAsync(store));
        Assert.Equal("pending", (await IntakeWorkAsync(database, notDue)).State);
    }

    [Fact]
    public async Task IntakeDispatchClaimFindsADueItemBehind300NotDueOnesInOneRowReads()
    {
        var counter = new SqlStatementCounter();
        await using var database = await LocalDbTestDatabase.CreateAsync(
            configureDatabase: options => options.AddInterceptors(counter));
        var store = await IntakeSeekStoreAsync(database);
        await SeedNotDueIntakeWorkAsync(database, 3);
        var first = await SeedIntakeWorkAsync(database, "pending", SeekNowUtc.AddMinutes(-1));
        counter.Reset();
        Assert.Equal(first, (await ClaimIntakeAtSeekNowAsync(store))?.Id);
        var statementsBehindThree = counter.Count;
        AssertIntakeOneRowReads(counter);

        await SeedNotDueIntakeWorkAsync(database, 297);
        var second = await SeedIntakeWorkAsync(database, "retry_scheduled", SeekNowUtc.AddMinutes(-1));
        counter.Reset();
        Assert.Equal(second, (await ClaimIntakeAtSeekNowAsync(store))?.Id);

        Assert.Equal(statementsBehindThree, counter.Count);
        AssertIntakeOneRowReads(counter);
    }

    [Fact]
    public async Task IntakeDispatchClaimBreaksADueTimeTieInSqlUniqueidentifierOrder()
    {
        var low = Guid.Parse("00000001-0000-0000-0000-000000000002");
        var high = Guid.Parse("00000002-0000-0000-0000-000000000001");
        await using var database = await LocalDbTestDatabase.CreateAsync();
        await SeedIntakeWorkAsync(database, "pending", SeekNowUtc.AddMinutes(-1), low);
        await SeedIntakeWorkAsync(database, "retry_scheduled", SeekNowUtc.AddMinutes(-1), high);
        Guid sqlFirst;
        await using (var context = await database.CreateContextAsync())
        {
            sqlFirst = await context.IntakeWorkItems
                .AsNoTracking()
                .Where(item => item.Id == low || item.Id == high)
                .OrderBy(item => item.DueAtUtc)
                .ThenBy(item => item.Id)
                .Select(item => item.Id)
                .FirstAsync();
        }

        // SQL compares a uniqueidentifier's last six bytes first, so the two
        // orders disagree and the claim shows which one it follows.
        Assert.True(low.CompareTo(high) < 0);
        Assert.Equal(high, sqlFirst);
        Assert.Equal(sqlFirst, (await ClaimIntakeAtSeekNowAsync(await IntakeSeekStoreAsync(database)))?.Id);
    }

    [Theory]
    [InlineData("a", "pending")]
    [InlineData("b", "retry_scheduled")]
    public async Task TwoConcurrentIntakeDispatchClaimsOfOneItemClaimItOnce(string row, string state)
    {
        Assert.NotEmpty(row);
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var workItemId = await SeedIntakeWorkAsync(database, state, SeekNowUtc.AddMinutes(-1));
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var claims = new[] { await IntakeSeekStoreAsync(database), await IntakeSeekStoreAsync(database) }
            .Select(store => Task.Run(async () =>
            {
                await gate.Task;
                try
                {
                    return (Claim: await ClaimIntakeAtSeekNowAsync(store), Error: (Exception?)null);
                }
                catch (Exception exception)
                {
                    return (Claim: (IntakeWorkItem?)null, Error: (Exception?)exception);
                }
            }))
            .ToArray();

        gate.SetResult();
        var outcomes = await Task.WhenAll(claims);

        var winner = Assert.Single(outcomes, outcome => outcome.Claim is not null).Claim!;
        var loser = Assert.Single(outcomes, outcome => outcome.Claim is null);
        // The loser finds the item claimed, or is a deadlock victim; never a second claim.
        Assert.True(
            loser.Error is null || loser.Error.GetBaseException() is SqlException { Number: 1205 },
            loser.Error?.ToString());
        Assert.Equal(workItemId, winner.Id);
        Assert.Equal(winner.LeaseToken, (await IntakeWorkAsync(database, workItemId)).LeaseToken);
    }

    private static async Task<EfIntakeWorkStore> IntakeSeekStoreAsync(LocalDbTestDatabase database)
    {
        await using var scope = database.CreateAsyncScope();
        return new(scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>());
    }

    private static Task<IntakeWorkItem?> ClaimIntakeAtSeekNowAsync(EfIntakeWorkStore store) =>
        store.ClaimDispatchAsync(SeekNowUtc, TimeSpan.FromMinutes(1), CancellationToken.None);

    private static async Task<Guid> SeedIntakeWorkAsync(
        LocalDbTestDatabase database,
        string state,
        DateTimeOffset dueAtUtc,
        Guid? id = null)
    {
        var workItemId = id ?? Guid.NewGuid();
        await using var context = await database.CreateContextAsync();
        context.AddRange(SeekIntakeRows(workItemId, state, dueAtUtc));
        await context.SaveChangesAsync();
        return workItemId;
    }

    private static async Task SeedNotDueIntakeWorkAsync(LocalDbTestDatabase database, int count)
    {
        await using var context = await database.CreateContextAsync();
        context.AddRange(Enumerable.Range(0, count)
            .SelectMany(index => SeekIntakeRows(
                Guid.NewGuid(), index % 2 == 0 ? "pending" : "retry_scheduled", SeekNowUtc.AddHours(1))));
        await context.SaveChangesAsync();
    }

    private static object[] SeekIntakeRows(Guid workItemId, string state, DateTimeOffset dueAtUtc)
    {
        var stagedReceiptId = Guid.NewGuid();
        return
        [
            new IntakeStagedReceiptEntity
            {
                Id = stagedReceiptId, SourceFileName = "seek.eml", MediaType = "message/rfc822",
                SourceLength = 3, SourceHash = new string('a', 64), SourceChannel = "manual_upload",
                ExternalReceiptToken = $"seek:{stagedReceiptId:N}", ReceivedAtUtc = dueAtUtc,
                Actor = "system:seek", StorageKey = $"seek/{stagedReceiptId:N}", StagedAtUtc = dueAtUtc
            },
            new IntakeWorkItemEntity
            {
                Id = workItemId, StagedReceiptId = stagedReceiptId, OperationKey = $"seek:{workItemId:N}",
                State = state, AttemptCount = state == "retry_scheduled" ? 1 : 0, DueAtUtc = dueAtUtc
            }
        ];
    }

    private static async Task<IntakeWorkItemEntity> IntakeWorkAsync(LocalDbTestDatabase database, Guid id)
    {
        await using var context = await database.CreateContextAsync();
        return await context.IntakeWorkItems.AsNoTracking().SingleAsync(item => item.Id == id);
    }

    private static void AssertIntakeOneRowReads(SqlStatementCounter counter)
    {
        var reads = counter.Reads
            .Where(read => read.CommandText.Contains("[IntakeWorkItems]", StringComparison.Ordinal))
            .ToArray();
        Assert.NotEmpty(reads);
        Assert.All(reads, read => Assert.True(read.Rows <= 1, $"{read.Rows} rows: {read.CommandText}"));
    }

    private static byte[] CreateInlineForwardedProtocolMessage()
    {
        var outer = new MimeMessage { Subject = "Forwarded protocol container" };
        var body = new BodyBuilder
        {
            TextBody = "From: QDOS Instructions <instructions@qdosassist.co.uk>\r\n"
                + "Sent: 11 August 2031 09:00\r\n"
                + "To: Instructions <instructions@collisionengineers.co.uk>\r\n"
                + "Subject: Protocol instruction\r\n\r\n"
                + "Protocol-only outer content."
        };
        body.Attachments.Add(
            "instruction.pdf",
            IntakeTestEvidence.CreateDefinitiveQdosInstructionDocument(),
            ContentType.Parse("application/pdf"));
        outer.Body = body.ToMessageBody();
        outer.From.Add(new MailboxAddress("Desk", "desk@collisionengineers.co.uk"));
        outer.To.Add(new MailboxAddress("Approved Inbox", "instructions@collisionengineers.co.uk"));

        using var stream = new MemoryStream();
        outer.WriteTo(stream);
        return stream.ToArray();
    }
}
