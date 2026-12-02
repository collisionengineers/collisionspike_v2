using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Pegasus.Core.ImageIntake;
using Pegasus.Core.Intake;
using Pegasus.Core.Intake.Unidentified;
using Pegasus.Infrastructure.Persistence;

namespace Pegasus.IntegrationTests;

/// <summary>
/// Reproduces the production race directly against LocalDB — two
/// members of one image group processed by independent, concurrent durable
/// work items must never split (one registered, the sibling stranded at
/// <c>needs_sorting</c> through the instruction fallback). Also covers the
/// reconciliation sweep that recovers a straggler exactly like the production
/// evidence (a receipt that lost its registration race and was left with
/// neither an Image Intake nor an Unidentified reference) without manual SQL.
/// </summary>
[Trait("Category", "SqlServer")]
public sealed class GroupedImageIntakeConcurrencyTests
{
    private const int Iterations = 12;

    [Fact]
    public async Task UnreadableImageGroupHasOneUnidentifiedOutcomeAndLeavesTheSweep()
    {
        using var factory = new IntakeWebApplicationFactory("Development", true,
            recognitionEngine: new FakeVrmRecognitionEngine());
        using var client = IntakeWebDriver.CreateClient(factory);
        var form = await IntakeWebDriver.GetUploadFormTokensAsync(client);
        var upload = await IntakeWebDriver.PostUploadManyAsync(client,
            form.AntiforgeryToken, form.ExternalReceiptToken,
            [("overview.png", "image/png", TinyPngBytes), ("close-up.png", "image/png", TinyPngBytes)]);
        var groupId = Guid.Parse(upload.Location!.OriginalString.Split('/').Last());
        await IntakeWebDriver.ProcessQueuedAsync(factory, upload);

        await using var scope = factory.Services.CreateAsyncScope();
        var groupStore = scope.ServiceProvider.GetRequiredService<IIntakeSubmissionGroupStore>();
        var group = Assert.IsType<IntakeSubmissionGroup>(await groupStore.GetAsync(groupId));
        var processor = IntakeWebDriver.CreateProcessor(scope.ServiceProvider);
        foreach (var member in group.Members)
        {
            await processor.ExecuteAsync(member.StagedReceiptId);
        }

        var item = Assert.Single(await scope.ServiceProvider.GetRequiredService<IUnidentifiedStore>().ListAsync());
        Assert.Equal(UnidentifiedOrigin.SubmissionGroup(groupId), item.Origin);
        Assert.Equal(UnidentifiedReasonCode.NoUsableIdentification, item.ReasonCode);
        Assert.Empty(await groupStore.ListPendingImageGroupReceiptsAsync(1));
        Assert.Equal(0, await AllocationTestData.CountAsync(factory.Services, "ImageIntakes"));
        // The group resolved Unidentified, so every member is in holding.
        var custody = await MemberCustodyAsync(factory, groupId);
        Assert.Equal(2, custody.Length);
        Assert.All(custody, state => Assert.Equal("confirmed", state));
    }

    /// <summary>
    /// A group with a member that never arrives holds nothing while it is
    /// pending, a redelivery past the window included; the sweep's escape then
    /// holds every member that has a receipt before it registers the group
    /// Unidentified. The window is judged on the SQL
    /// server's clock, so the group's stored receipt time is moved back rather
    /// than the application clock forward.
    /// </summary>
    [Fact]
    public async Task AMissingMemberGroupHoldsNothingThenEveryMemberAtTheEscape()
    {
        using var factory = new IntakeWebApplicationFactory("Development", true,
            recognitionEngine: new FakeVrmRecognitionEngine("AB12CDE"));
        using var client = IntakeWebDriver.CreateClient(factory);
        var form = await IntakeWebDriver.GetUploadFormTokensAsync(client);
        var upload = await IntakeWebDriver.PostUploadManyAsync(client,
            form.AntiforgeryToken, form.ExternalReceiptToken,
            [("overview.png", "image/png", TinyPngBytes), ("close-up.png", "image/png", TinyPngBytes)]);
        var groupId = Guid.Parse(upload.Location!.OriginalString.Split('/').Last());
        Guid firstStagedReceiptId;
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var group = await scope.ServiceProvider.GetRequiredService<IIntakeSubmissionGroupStore>()
                .GetAsync(groupId);
            firstStagedReceiptId = group!.Members.Single(member => member.Ordinal == 0).StagedReceiptId;
            await new DispatchPendingIntakeWork(
                scope.ServiceProvider.GetRequiredService<IIntakeWorkStore>(),
                new IntakeWebDriver.NoOpIntakeWorkEnqueuer(),
                scope.ServiceProvider.GetRequiredService<TimeProvider>()).ExecuteAsync(10);
        }

        // Only the first member is processed: its group waits for the second.
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            Assert.Equal(
                QueuedIntakeProcessingOutcome.RetryScheduled,
                await IntakeWebDriver.CreateProcessor(scope.ServiceProvider).ExecuteAsync(firstStagedReceiptId));
        }
        await BackDateGroupPastTheWindowAsync(factory, groupId);
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            Assert.Equal(
                QueuedIntakeProcessingOutcome.RetryScheduled,
                await IntakeWebDriver.CreateProcessor(scope.ServiceProvider).ExecuteAsync(firstStagedReceiptId));
        }
        Assert.Null(Assert.Single(await MemberCustodyAsync(factory, groupId)));

        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var processor = IntakeWebDriver.CreateProcessor(scope.ServiceProvider);
            var result = await ActivatorUtilities.CreateInstance<ReconcileGroupedImageIntake>(
                    scope.ServiceProvider, (IProcessQueuedIntake)processor)
                .ExecuteAsync(10);
            Assert.Equal(new ReconcileGroupedImageIntakeResult(1, 1, 1, 0), result);
            var item = Assert.Single(await scope.ServiceProvider.GetRequiredService<IUnidentifiedStore>().ListAsync());
            Assert.Equal(UnidentifiedOrigin.SubmissionGroup(groupId), item.Origin);
        }
        Assert.Equal("confirmed", Assert.Single(await MemberCustodyAsync(factory, groupId)));
    }

    /// <summary>
    /// The group read carries the SQL server's clock, read in the same
    /// statement, not the application's: the factory's clock stands in 2031.
    /// </summary>
    [Fact]
    public async Task TheGroupReadCarriesTheSqlClockNotTheApplicationClock()
    {
        var commands = new SqlStatementCounter();
        using var factory = new IntakeWebApplicationFactory("Development", true,
            recognitionEngine: new FakeVrmRecognitionEngine(), commandInterceptor: commands);
        using var client = IntakeWebDriver.CreateClient(factory);
        var form = await IntakeWebDriver.GetUploadFormTokensAsync(client);
        var upload = await IntakeWebDriver.PostUploadManyAsync(client,
            form.AntiforgeryToken, form.ExternalReceiptToken,
            [("overview.png", "image/png", TinyPngBytes), ("close-up.png", "image/png", TinyPngBytes)]);
        var groupId = Guid.Parse(upload.Location!.OriginalString.Split('/').Last());

        await using var scope = factory.Services.CreateAsyncScope();
        commands.Reset();
        var group = await scope.ServiceProvider.GetRequiredService<IIntakeSubmissionGroupStore>().GetAsync(groupId);

        var readAtUtc = Assert.IsType<DateTimeOffset>(group!.ReadAtUtc);
        Assert.InRange(readAtUtc, DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow.AddMinutes(5));
        Assert.Equal(1, commands.CountMentioning("SYSUTCDATETIME()"));
    }

    [Fact]
    public async Task ConcurrentGroupMembersNeverSplitAcrossRepeatedRuns()
    {
        var clock = new AdvanceableTimeProvider(new DateTimeOffset(2031, 5, 6, 10, 30, 0, TimeSpan.Zero));
        using var factory = new IntakeWebApplicationFactory(
            "Development",
            true,
            timeProvider: clock,
            recognitionEngine: new FakeVrmRecognitionEngine("AB12CDE"));
        using var client = IntakeWebDriver.CreateClient(factory);

        for (var iteration = 0; iteration < Iterations; iteration++)
        {
            var form = await IntakeWebDriver.GetUploadFormTokensAsync(client);
            var upload = await IntakeWebDriver.PostUploadManyAsync(
                client,
                form.AntiforgeryToken,
                form.ExternalReceiptToken,
                [
                    ($"overview-{iteration}.png", "image/png", TinyPngBytes),
                    ($"close-up-{iteration}.png", "image/png", TinyPngBytes)
                ]);
            Assert.Equal(System.Net.HttpStatusCode.Redirect, upload.StatusCode);
            var groupId = Guid.Parse(upload.Location!.OriginalString.Split('/').Last());

            Guid[] stagedReceiptIds;
            await using (var lookupScope = factory.Services.CreateAsyncScope())
            {
                var groups = lookupScope.ServiceProvider.GetRequiredService<IIntakeSubmissionGroupStore>();
                var group = await groups.GetAsync(groupId)
                    ?? throw new InvalidOperationException("The submission group was not persisted.");
                stagedReceiptIds = group.Members
                    .OrderBy(member => member.Ordinal)
                    .Select(member => member.StagedReceiptId)
                    .ToArray();
            }
            Assert.Equal(2, stagedReceiptIds.Length);

            // ProcessQueuedIntake.ExecuteAsync only claims work already
            // dispatched/dispatching/processing; move both members past
            // pending->dispatched first (no-op enqueue -- the actual
            // processing below is what races) so the concurrent race is the
            // ClaimProcessingAsync/CompleteProcessingAsync/automation path
            // itself, exactly like two independent queue-trigger deliveries.
            await using (var dispatchOnlyScope = factory.Services.CreateAsyncScope())
            {
                var dispatchOnly = new DispatchPendingIntakeWork(
                    dispatchOnlyScope.ServiceProvider.GetRequiredService<IIntakeWorkStore>(),
                    new IntakeWebDriver.NoOpIntakeWorkEnqueuer(),
                    clock);
                await dispatchOnly.ExecuteAsync(10);
            }

            // The race itself: both members' durable work processed by
            // independent, concurrent scopes -- mirrors two independent
            // Worker queue-trigger invocations racing the same group.
            await Task.WhenAll(stagedReceiptIds.Select(
                id => ProcessWithDeadlockRetryAsync(factory.Services, id)));

            // A member whose own outcome is still pending after the race
            // is recovered one of two ways: if it was deferred (this
            // ticket's fix -- GroupPending, work item left Completed),
            // calling ProcessQueuedIntake again directly is safe and cheap
            // (the replay branch, same mechanism the reconciliation sweep
            // uses). If instead a genuine transient fault hit the
            // evaluation phase itself (pre-existing, unrelated retry
            // machinery), the work item is RetryScheduled with a future
            // due time and needs a real dispatch pass once that time
            // arrives -- advance the clock and dispatch to cover it.
            for (var round = 0; round < 6 && !await AllMembersRegisteredAsync(stagedReceiptIds); round++)
            {
                await Task.WhenAll(stagedReceiptIds.Select(
                    id => ProcessWithDeadlockRetryAsync(factory.Services, id)));
                clock.Advance(TimeSpan.FromMinutes(3));
                await using var redriveScope = factory.Services.CreateAsyncScope();
                var redriveDispatcher = new DispatchPendingIntakeWork(
                    redriveScope.ServiceProvider.GetRequiredService<IIntakeWorkStore>(),
                    new ImmediateEnqueuer(factory.Services),
                    clock);
                await redriveDispatcher.ExecuteAsync(10);
            }

            await using var assertScope = factory.Services.CreateAsyncScope();
            var receiptQueries = assertScope.ServiceProvider.GetRequiredService<IIntakeReceiptQueries>();
            var imageIntakeQueries = assertScope.ServiceProvider.GetRequiredService<IImageIntakeQueries>();
            var assertWorkStore = assertScope.ServiceProvider.GetRequiredService<IIntakeWorkStore>();
            var receipts = new List<IntakeReceipt>();
            foreach (var stagedReceiptId in stagedReceiptIds)
            {
                var completed = await assertWorkStore.GetCompletedEvaluationAsync(stagedReceiptId, CancellationToken.None);
                if (completed is null)
                {
                    var workItem = await IntakeWorkItemReads.FindAsync(assertScope.ServiceProvider, stagedReceiptId);
                    Assert.Fail(
                        $"iteration={iteration} stagedReceiptId={stagedReceiptId} has no completed evaluation. " +
                        $"workItem: State={workItem?.State} Attempts={workItem?.AttemptCount} Due={workItem?.DueAtUtc} " +
                        $"Lease={workItem?.LeaseToken} LeaseExpires={workItem?.LeaseExpiresAtUtc} FailureCode={workItem?.FailureCode}");
                }

                var receipt = await receiptQueries.GetAsync(completed!.ProcessedReceiptId, CancellationToken.None);
                Assert.NotNull(receipt);
                receipts.Add(receipt!);
            }

            var references = new HashSet<string>(StringComparer.Ordinal);
            var intakeIds = new HashSet<Guid>();
            foreach (var receipt in receipts)
            {
                // The one atomic outcome, on every run: registered, never a
                // stranded needs_sorting/instruction-fallback escape.
                Assert.Equal(IntakeDecision.ImageIntakeRegistered, receipt.Decision);
                var detail = await imageIntakeQueries.GetByOriginReceiptAsync(receipt.Id, CancellationToken.None);
                Assert.NotNull(detail);
                Assert.Equal("AB12CDE", detail!.Record.NormalizedVehicleRegistration);
                Assert.Equal(groupId, detail.Record.SubmissionGroupId);
                references.Add(detail.Record.ImageIntakeReference);
                intakeIds.Add(detail.Record.Id);
            }

            // The group is the registration unit — every member
            // resolves to the SAME single ImageIntake (one reference, one
            // row), never one registration per member.
            Assert.Single(references);
            Assert.Single(intakeIds);
        }

        async Task<bool> AllMembersRegisteredAsync(IReadOnlyList<Guid> stagedReceiptIds)
        {
            await using var scope = factory.Services.CreateAsyncScope();
            var workStore = scope.ServiceProvider.GetRequiredService<IIntakeWorkStore>();
            var receiptQueries = scope.ServiceProvider.GetRequiredService<IIntakeReceiptQueries>();
            foreach (var stagedReceiptId in stagedReceiptIds)
            {
                var completed = await workStore.GetCompletedEvaluationAsync(stagedReceiptId, CancellationToken.None);
                if (completed is null)
                {
                    return false;
                }

                var receipt = await receiptQueries.GetAsync(completed.ProcessedReceiptId, CancellationToken.None);
                if (receipt?.Decision != IntakeDecision.ImageIntakeRegistered)
                {
                    return false;
                }
            }

            return true;
        }
    }

    [Fact]
    public async Task AWaitingUploadIsRegisteredBySweepPastTheWindowAndNeverEscapedToUnidentified()
    {
        using var factory = new IntakeWebApplicationFactory(
            "Development",
            true,
            recognitionEngine: new FakeVrmRecognitionEngine("AB12CDE"));
        using var client = IntakeWebDriver.CreateClient(factory);
        _ = await ImageIntakeTestData.SeedInstructionCaseAsync(
            factory, client, "AB12 CDE", "WAIT-SWEEP-01");
        var upload = await IntakeWebDriver.UploadAsync(
            client,
            "vehicle.png",
            "image/png",
            Convert.FromBase64String(MultiFormatFixture.TinyPngBase64),
            Guid.NewGuid().ToString("N"));
        var processed = await IntakeWebDriver.ProcessQueuedAsync(factory, upload);
        var receiptId = IntakeWebDriver.ReceiptId(processed);

        // Inside the window the upload waits: the sweep lists it, re-drives it
        // and registers nothing, neither an Image intake nor an Unidentified item.
        Guid groupId;
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var groups = scope.ServiceProvider.GetRequiredService<IIntakeSubmissionGroupStore>();
            var pending = await groups.ListPendingImageGroupReceiptsAsync(10);
            Assert.Equal(receiptId, Assert.Single(pending));
            var receipt = await scope.ServiceProvider.GetRequiredService<IIntakeReceiptQueries>()
                .GetAsync(receiptId, CancellationToken.None);
            groupId = (await groups.FindForMemberSourceAsync(receipt!.SourceIdentity))!.Id;
            await IntakeWebDriver.ReconcileGroupedImageIntakeAsync(scope.ServiceProvider);
            Assert.Empty(await scope.ServiceProvider.GetRequiredService<IUnidentifiedStore>().ListAsync());
        }
        Assert.Equal(0, await AllocationTestData.CountAsync(factory.Services, "ImageIntakes"));

        await BackDateGroupPastTheWindowAsync(factory, groupId);
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            await IntakeWebDriver.ReconcileGroupedImageIntakeAsync(scope.ServiceProvider);
            Assert.NotNull(await scope.ServiceProvider.GetRequiredService<IImageIntakeQueries>()
                .GetByOriginReceiptAsync(receiptId, CancellationToken.None));
            Assert.Empty(await scope.ServiceProvider.GetRequiredService<IUnidentifiedStore>().ListAsync());
        }
        Assert.Equal(1, await AllocationTestData.CountAsync(factory.Services, "ImageIntakes"));
    }

    [Fact]
    public async Task ADeclinedMatchRoundTripsAndIsRecordedOnce()
    {
        using var factory = new IntakeWebApplicationFactory(
            "Development",
            true,
            recognitionEngine: new FakeVrmRecognitionEngine());
        using var client = IntakeWebDriver.CreateClient(factory);
        var form = await IntakeWebDriver.GetUploadFormTokensAsync(client);
        var upload = await IntakeWebDriver.PostUploadManyAsync(client,
            form.AntiforgeryToken, form.ExternalReceiptToken,
            [("overview.png", "image/png", TinyPngBytes), ("close-up.png", "image/png", TinyPngBytes)]);
        var groupId = Guid.Parse(upload.Location!.OriginalString.Split('/').Last());

        await using var scope = factory.Services.CreateAsyncScope();
        var groups = scope.ServiceProvider.GetRequiredService<IIntakeSubmissionGroupStore>();
        Assert.Null((await groups.GetAsync(groupId))!.ImageMatchDeclined);
        var firstAt = new DateTimeOffset(2031, 5, 6, 11, 0, 0, TimeSpan.Zero);

        await groups.DeclineImageMatchAsync(groupId, "staff-1", firstAt);
        await groups.DeclineImageMatchAsync(groupId, "staff-2", firstAt.AddMinutes(5));

        var declined = (await groups.GetAsync(groupId))!.ImageMatchDeclined;
        Assert.Equal(new ImageMatchDeclined("staff-1", firstAt), declined);
        await using var context = await (await factory.DatabaseAsync).CreateContextAsync();
        var history = await context.IntakeSubmissionGroupHistory.AsNoTracking()
            .Where(item => item.GroupId == groupId && item.EventType == "image_match_declined")
            .ToListAsync();
        Assert.Equal($"image-match-decline:{groupId:N}", Assert.Single(history).OperationKey);
    }

    [Fact]
    public async Task ReconciliationRecoversAStrandedGroupMember()
    {
        // Mirrors the production shape exactly: one member registers its own
        // Image Intake normally, the sibling ends up stuck at needs_sorting
        // carrying the generic instruction-fallback reason, with no Image
        // Intake and no Unidentified registration -- the pre-fix shape the
        // production evidence showed. That exact combination is reproduced
        // directly against the store (rather than via the nondeterministic
        // race) so this test asserts the reconciliation mechanism in
        // isolation: given a stranded member, does the product's own
        // mechanism -- not manual SQL -- recover it.
        using var factory = new IntakeWebApplicationFactory(
            "Development",
            true,
            recognitionEngine: new FakeVrmRecognitionEngine("AB12CDE"));
        using var client = IntakeWebDriver.CreateClient(factory);
        var form = await IntakeWebDriver.GetUploadFormTokensAsync(client);
        var upload = await IntakeWebDriver.PostUploadManyAsync(
            client,
            form.AntiforgeryToken,
            form.ExternalReceiptToken,
            [
                ("overview.png", "image/png", TinyPngBytes),
                ("close-up.png", "image/png", TinyPngBytes)
            ]);
        var groupId = Guid.Parse(upload.Location!.OriginalString.Split('/').Last());

        Guid[] stagedReceiptIds;
        await using (var lookupScope = factory.Services.CreateAsyncScope())
        {
            var groups = lookupScope.ServiceProvider.GetRequiredService<IIntakeSubmissionGroupStore>();
            var group = await groups.GetAsync(groupId)
                ?? throw new InvalidOperationException("The submission group was not persisted.");
            stagedReceiptIds = group.Members
                .OrderBy(member => member.Ordinal)
                .Select(member => member.StagedReceiptId)
                .ToArray();
        }

        // Move both members past pending->dispatched (ProcessQueuedIntake
        // only claims already-dispatched work), then process them
        // sequentially (no contention): both register successfully, exactly
        // like a clean, non-racing group.
        await using (var dispatchOnlyScope = factory.Services.CreateAsyncScope())
        {
            var dispatchOnly = new DispatchPendingIntakeWork(
                dispatchOnlyScope.ServiceProvider.GetRequiredService<IIntakeWorkStore>(),
                new IntakeWebDriver.NoOpIntakeWorkEnqueuer(),
                dispatchOnlyScope.ServiceProvider.GetRequiredService<TimeProvider>());
            await dispatchOnly.ExecuteAsync(10);
        }

        Guid strandedReceiptId;
        await using (var firstScope = factory.Services.CreateAsyncScope())
        {
            var processor = ActivatorUtilities.CreateInstance<ProcessQueuedIntake>(firstScope.ServiceProvider);
            await processor.ExecuteAsync(stagedReceiptIds[0]);
        }

        await using (var secondScope = factory.Services.CreateAsyncScope())
        {
            var processor = ActivatorUtilities.CreateInstance<ProcessQueuedIntake>(secondScope.ServiceProvider);
            var workStore = secondScope.ServiceProvider.GetRequiredService<IIntakeWorkStore>();
            await processor.ExecuteAsync(stagedReceiptIds[1]);
            var completed = await workStore.GetCompletedEvaluationAsync(stagedReceiptIds[1], CancellationToken.None);
            strandedReceiptId = completed!.ProcessedReceiptId;
        }

        // The ordinary sequential group path settles every member before the
        // recovery fixture below removes the late member's registration history.
        await using (var lateMemberScope = factory.Services.CreateAsyncScope())
        {
            var receiptQueries = lateMemberScope.ServiceProvider.GetRequiredService<IIntakeReceiptQueries>();
            var imageIntakeQueries = lateMemberScope.ServiceProvider.GetRequiredService<IImageIntakeQueries>();
            var lateMember = await receiptQueries.GetAsync(strandedReceiptId, CancellationToken.None);
            Assert.NotNull(lateMember);
            Assert.Equal(IntakeDecision.ImageIntakeRegistered, lateMember!.Decision);
            var lateMemberDetail = await imageIntakeQueries.GetByOriginReceiptAsync(
                strandedReceiptId,
                CancellationToken.None);
            Assert.NotNull(lateMemberDetail);
            Assert.Equal(groupId, lateMemberDetail!.Record.SubmissionGroupId);
        }

        // Construct the deterministic late-member state: its evaluation and
        // the group's one registration exist, but no registration history was
        // written for this receipt because that evaluation arrived after the
        // winner's group transaction. Before the fix, replay could not find
        // the group registration and left this needs_sorting decision behind.
        await using (var contextFactoryScope = factory.Services.CreateAsyncScope())
        {
            var contextFactory = contextFactoryScope.ServiceProvider
                .GetRequiredService<IDbContextFactory<PegasusDbContext>>();
            await using var context = await contextFactory.CreateDbContextAsync();
            var receipt = await context.IntakeReceipts.SingleAsync(item => item.Id == strandedReceiptId);
            receipt.Decision = "needs_sorting";
            receipt.DecisionReason =
                "Unrecognised Principal";
            receipt.FailureCode = null;
            receipt.FailureReason = null;
            receipt.Version++;
            var registrationHistory = await context.IntakeMutationHistory
                .Where(item => item.IntakeReceiptId == strandedReceiptId
                    && (item.EventType == "image_intake_registered"
                        || item.EventType == "image_intake_registration_reasserted"))
                .ToArrayAsync();
            context.IntakeMutationHistory.RemoveRange(registrationHistory);
            await context.SaveChangesAsync();
        }

        await using (var strandedScope = factory.Services.CreateAsyncScope())
        {
            var receiptQueries = strandedScope.ServiceProvider.GetRequiredService<IIntakeReceiptQueries>();
            var workStore = strandedScope.ServiceProvider.GetRequiredService<IIntakeWorkStore>();
            var strandedReceipt = await receiptQueries.GetAsync(strandedReceiptId, CancellationToken.None);
            Assert.Equal(IntakeDecision.NeedsSorting, strandedReceipt!.Decision);
            Assert.NotNull(await workStore.GetCompletedEvaluationAsync(
                stagedReceiptIds[1],
                CancellationToken.None));
            var contextFactory = strandedScope.ServiceProvider
                .GetRequiredService<IDbContextFactory<PegasusDbContext>>();
            await using var context = await contextFactory.CreateDbContextAsync();
            Assert.True(await context.ImageIntakes.AnyAsync(item => item.SubmissionGroupId == groupId));
            Assert.Empty(await context.IntakeMutationHistory
                .Where(item => item.IntakeReceiptId == strandedReceiptId
                    && (item.EventType == "image_intake_registered"
                        || item.EventType == "image_intake_registration_reasserted"))
                .ToArrayAsync());
        }

        // Reconcile: this is the product's own mechanism recovering the
        // straggler -- no manual SQL. It re-drives the member's already-
        // completed work item synchronously (the safe replay branch), so no
        // separate redispatch step is needed afterwards.
        ReconcileGroupedImageIntakeResult reconcileResult;
        // Newer unrelated NeedsSorting documents must not occupy the bounded
        // candidate page ahead of this older image group.
        for (var index = 0; index < 3; index++)
        {
            var unrelated = await AllocationTestData.StoreDefinitiveReceiptAsync(
                factory.Services, Pegasus.Core.Cases.CaseType.Inspection, "QDOS");
            await using var unrelatedScope = factory.Services.CreateAsyncScope();
            await using var unrelatedContext = await unrelatedScope.ServiceProvider
                .GetRequiredService<IDbContextFactory<PegasusDbContext>>().CreateDbContextAsync();
            var entity = await unrelatedContext.IntakeReceipts.SingleAsync(item => item.Id == unrelated.Id);
            entity.Decision = "needs_sorting";
            entity.ReceivedAtUtc = unrelatedScope.ServiceProvider.GetRequiredService<TimeProvider>().GetUtcNow().AddDays(1);
            await unrelatedContext.SaveChangesAsync();
        }
        await using (var reconcileScope = factory.Services.CreateAsyncScope())
        {
            var processor = ActivatorUtilities.CreateInstance<ProcessQueuedIntake>(reconcileScope.ServiceProvider);
            var reconciler = ActivatorUtilities.CreateInstance<ReconcileGroupedImageIntake>(
                reconcileScope.ServiceProvider,
                (IProcessQueuedIntake)processor);
            reconcileResult = await reconciler.ExecuteAsync(1);
        }
        Assert.True(
            reconcileResult.Candidates >= 1,
            $"Reconciliation must find the stranded group member as a candidate. {reconcileResult}");
        Assert.True(
            reconcileResult.Retried >= 1,
            $"Reconciliation must re-drive the stranded member within its retry window. {reconcileResult}");

        await using var finalScope = factory.Services.CreateAsyncScope();
        var finalReceiptQueries = finalScope.ServiceProvider.GetRequiredService<IIntakeReceiptQueries>();
        var finalImageIntakeQueries = finalScope.ServiceProvider.GetRequiredService<IImageIntakeQueries>();
        var finalReceipt = await finalReceiptQueries.GetAsync(strandedReceiptId, CancellationToken.None);
        Assert.NotNull(finalReceipt);
        Assert.Equal(IntakeDecision.ImageIntakeRegistered, finalReceipt!.Decision);
        var finalDetail = await finalImageIntakeQueries.GetByOriginReceiptAsync(strandedReceiptId, CancellationToken.None);
        Assert.NotNull(finalDetail);
        Assert.Equal("AB12CDE", finalDetail!.Record.NormalizedVehicleRegistration);
        // The straggler resolved into the group's ONE registration -- the
        // group-aware lookup reaches it from the member receipt, and no
        // second reference was allocated for the recovery.
        Assert.Equal(groupId, finalDetail.Record.SubmissionGroupId);
    }

    private static readonly byte[] TinyPngBytes = Convert.FromBase64String(MultiFormatFixture.TinyPngBase64);

    /// <summary>
    /// Moves the group's stored receipt time back past its escape window on
    /// the SQL server's clock, the clock the window is judged on.
    /// </summary>
    private static async Task BackDateGroupPastTheWindowAsync(IntakeWebApplicationFactory factory, Guid groupId)
    {
        await using var context = await factory.Database.CreateContextAsync();
        var receivedAtUtc = DateTimeOffset.UtcNow - IntakeEscapeWindow.Length - TimeSpan.FromMinutes(5);
        Assert.Equal(1, await context.IntakeSubmissionGroups
            .Where(group => group.Id == groupId)
            .ExecuteUpdateAsync(update => update.SetProperty(group => group.ReceivedAtUtc, receivedAtUtc)));
    }

    /// <summary>The custody state of each processed member's retained files, in member order.</summary>
    private static async Task<string?[]> MemberCustodyAsync(IntakeWebApplicationFactory factory, Guid groupId)
    {
        await using var context = await factory.Database.CreateContextAsync();
        return await (
                from member in context.IntakeSubmissionGroupMembers.AsNoTracking()
                join work in context.IntakeWorkItems.AsNoTracking() on member.StagedReceiptId equals work.StagedReceiptId
                join asset in context.IntakeAssets.AsNoTracking() on work.ProcessedReceiptId equals (Guid?)asset.IntakeReceiptId
                where member.GroupId == groupId
                orderby member.Ordinal
                select asset.CustodyStatus)
            .ToArrayAsync();
    }

    /// <summary>
    /// Processes one staged receipt in its own scope, standing in for a Worker
    /// queue-trigger delivery. Racing deliveries legitimately deadlock against
    /// each other (SQL error 1205) -- production retries such a delivery from
    /// the queue, so the test retries here rather than failing the race it is
    /// deliberately provoking.
    /// </summary>
    private static async Task ProcessWithDeadlockRetryAsync(
        IServiceProvider services,
        Guid stagedReceiptId,
        CancellationToken cancellationToken = default)
    {
        const int maximumAttempts = 5;
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                await using var scope = services.CreateAsyncScope();
                var processor = ActivatorUtilities.CreateInstance<ProcessQueuedIntake>(scope.ServiceProvider);
                await processor.ExecuteAsync(stagedReceiptId, cancellationToken);
                return;
            }
            catch (SqlException exception) when (exception.Number == 1205 && attempt < maximumAttempts)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(25 * attempt), cancellationToken);
            }
        }
    }
    private sealed class AdvanceableTimeProvider(DateTimeOffset utcNow) : TimeProvider
    {
        private DateTimeOffset now = utcNow;

        public override DateTimeOffset GetUtcNow() => now;

        public void Advance(TimeSpan by) => now = now.Add(by);
    }

    private sealed class ImmediateEnqueuer(IServiceProvider services) : IIntakeWorkEnqueuer
    {
        public Task EnqueueAsync(Guid stagedReceiptId, CancellationToken cancellationToken) =>
            ProcessWithDeadlockRetryAsync(services, stagedReceiptId, cancellationToken);
    }
}
