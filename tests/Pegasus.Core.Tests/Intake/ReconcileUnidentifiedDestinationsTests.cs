using System.Security.Cryptography;
using Pegasus.Core.Identity;
using Pegasus.Core.ImageIntake;
using Pegasus.Core.Intake;
using Pegasus.Core.Intake.Unidentified;
using Pegasus.Core.Triage;

namespace Pegasus.Core.Tests.Intake;

public sealed class ReconcileUnidentifiedDestinationsTests
{
    private static readonly byte[] ImageBytes = [1, 2, 3, 4, 5];
    private static readonly string ImageHash = Convert.ToHexString(SHA256.HashData(ImageBytes));
    private static readonly DateTimeOffset Now = new(2031, 8, 9, 10, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task PromotedImageReceiptResolvesItsOpenItemToTheImageIntake()
    {
        var harness = new Harness();
        var receipt = Receipt(Guid.NewGuid(), IntakeDecision.ImageIntakeRegistered);
        harness.Receipts.Receipts[receipt.Id] = receipt;
        var item = harness.AddOpenItem(1, UnidentifiedOrigin.Receipt(receipt.Id));
        var intakeId = Guid.NewGuid();
        harness.ImageIntakes.DetailsByOriginReceipt[receipt.Id] = Detail(intakeId, receipt, "AB12CDE-01");

        var result = await harness.Reconciler.ExecuteAsync(50);

        Assert.Equal(new ReconcileUnidentifiedDestinationsResult(1, 1, 0, 0), result);
        var resolve = Assert.Single(harness.Resolve.Requests);
        Assert.Equal(item.Id, resolve.UnidentifiedItemId);
        Assert.Equal(UnidentifiedResolutionTargetKind.ImageIntake, resolve.TargetKind);
        Assert.Equal(intakeId.ToString("N"), resolve.TargetId);
        Assert.Equal("AB12CDE-01", resolve.TargetReference);
        Assert.Equal(ActorKind.Automation, resolve.Actor.Kind);
        Assert.Equal(
            ReconcileUnidentifiedDestinations.AutomationActorId,
            resolve.Actor.SubjectId);

        // The key is the ITEM's own version, never the receipt's: a destination
        // change need not mutate the receipt, so a receipt-keyed re-resolve
        // rebuilds a key its own first resolution already took.
        Assert.Equal(
            $"intake-unidentified-reconcile:{item.Id:N}:{item.Version}",
            resolve.OperationKey);
    }

    [Fact]
    public async Task TheSweepReusesTheListedItemInsteadOfLookingItUpByOriginAgain()
    {
        var harness = new Harness();
        var receipt = Receipt(Guid.NewGuid(), IntakeDecision.ImageIntakeRegistered);
        harness.Receipts.Receipts[receipt.Id] = receipt;
        harness.AddOpenItem(1, UnidentifiedOrigin.Receipt(receipt.Id));
        harness.ImageIntakes.DetailsByOriginReceipt[receipt.Id] = Detail(Guid.NewGuid(), receipt, "AB12CDE-01");

        var result = await harness.Reconciler.ExecuteAsync(50);

        Assert.Equal(new ReconcileUnidentifiedDestinationsResult(1, 1, 0, 0), result);
        Assert.Equal(0, harness.Store.ReceiptOriginLookups);
    }

    [Fact]
    public async Task TheSweepReadsTheImageIntakeRecordAloneNotTheDetail()
    {
        var harness = new Harness();
        var receipt = Receipt(Guid.NewGuid(), IntakeDecision.ImageIntakeRegistered);
        harness.Receipts.Receipts[receipt.Id] = receipt;
        harness.AddOpenItem(1, UnidentifiedOrigin.Receipt(receipt.Id));
        var intakeId = Guid.NewGuid();
        harness.ImageIntakes.DetailsByOriginReceipt[receipt.Id] = Detail(intakeId, receipt, "AB12CDE-01");

        await harness.Reconciler.ExecuteAsync(50);

        Assert.Equal(intakeId.ToString("N"), Assert.Single(harness.Resolve.Requests).TargetId);
        Assert.Equal(1, harness.ImageIntakes.RecordReads);
        Assert.Equal(0, harness.ImageIntakes.DetailReads);
    }

    [Fact]
    public async Task CaseCreatedReceiptResolvesToTheInstructionCase()
    {
        var harness = new Harness();
        var caseId = Guid.NewGuid();
        var receipt = Receipt(
            Guid.NewGuid(),
            IntakeDecision.CaseCreated,
            acceptedCaseId: caseId,
            acceptedCaseReference: "QDOS26009");
        harness.Receipts.Receipts[receipt.Id] = receipt;
        harness.AddOpenItem(2, UnidentifiedOrigin.Receipt(receipt.Id));

        var result = await harness.Reconciler.ExecuteAsync(50);

        Assert.Equal(1, result.Resolved);
        var resolve = Assert.Single(harness.Resolve.Requests);
        Assert.Equal(UnidentifiedResolutionTargetKind.InstructionCase, resolve.TargetKind);
        Assert.Equal(caseId.ToString("N"), resolve.TargetId);
        Assert.Equal("QDOS26009", resolve.TargetReference);
    }

    // Statement 1 (PR 639 preservation table §4) — the rule the supersession pass exists for.
    [Fact]
    public async Task ManuallyLinkedUnidentifiedReceiptResolvesToTheInstructionCase()
    {
        var harness = new Harness();
        var caseId = Guid.NewGuid();
        // A manual link never rewrites the immutable processing decision, so
        // the receipt is still NeedsSorting and still unidentified-eligible.
        var receipt = ManuallyLinked(
            Receipt(Guid.NewGuid(), IntakeDecision.NeedsSorting),
            caseId,
            "QDOS26030",
            associationVersion: 1);
        harness.Receipts.Receipts[receipt.Id] = receipt;
        var item = harness.AddOpenItem(1, UnidentifiedOrigin.Receipt(receipt.Id));

        var result = await harness.Reconciler.ExecuteAsync(50);

        Assert.Equal(new ReconcileUnidentifiedDestinationsResult(1, 1, 0, 0), result);
        var resolve = Assert.Single(harness.Resolve.Requests);
        Assert.Equal(item.Id, resolve.UnidentifiedItemId);
        Assert.Equal(UnidentifiedResolutionTargetKind.InstructionCase, resolve.TargetKind);
        Assert.Equal(caseId.ToString("N"), resolve.TargetId);
        Assert.Equal("QDOS26030", resolve.TargetReference);
        // The link only needs to know whether the Case is a Triage: the record, never the detail.
        Assert.Equal(0, harness.Triages.DetailCalls);
    }

    // Statement 2 — established precedence beats the trailing manual-link branch.
    [Fact]
    public async Task AManuallyLinkedImageReceiptStillResolvesToTheImageIntake()
    {
        var harness = new Harness();
        var receipt = ManuallyLinked(
            Receipt(Guid.NewGuid(), IntakeDecision.ImageIntakeRegistered),
            Guid.NewGuid(),
            "QDOS26031",
            associationVersion: 1);
        harness.Receipts.Receipts[receipt.Id] = receipt;
        harness.AddOpenItem(1, UnidentifiedOrigin.Receipt(receipt.Id));
        var intakeId = Guid.NewGuid();
        harness.ImageIntakes.DetailsByOriginReceipt[receipt.Id] = Detail(intakeId, receipt, "AB12CDE-01");

        await harness.Reconciler.ExecuteAsync(50);

        var resolve = Assert.Single(harness.Resolve.Requests);
        Assert.Equal(UnidentifiedResolutionTargetKind.ImageIntake, resolve.TargetKind);
        Assert.Equal(intakeId.ToString("N"), resolve.TargetId);
    }

    // Statement 3 — a Triage also outranks the trailing manual-link branch.
    [Fact]
    public async Task AManuallyLinkedTriageRequestStillResolvesToTheTriage()
    {
        var harness = new Harness();
        var receipt = ManuallyLinked(
            TriageRequestReceipt(Guid.NewGuid()),
            Guid.NewGuid(),
            "QDOS26032",
            associationVersion: 1);
        harness.Receipts.Receipts[receipt.Id] = receipt;
        harness.AddOpenItem(1, UnidentifiedOrigin.Receipt(receipt.Id));
        var triageId = Guid.NewGuid();
        harness.Triages.SummariesByOriginReceipt[receipt.Id] = Triage(triageId, "VO75DFJ");

        await harness.Reconciler.ExecuteAsync(50);

        var resolve = Assert.Single(harness.Resolve.Requests);
        Assert.Equal(UnidentifiedResolutionTargetKind.Triage, resolve.TargetKind);
        Assert.Equal(triageId.ToString("N"), resolve.TargetId);
        Assert.Equal("VO75DFJ", resolve.TargetReference);
    }

    // A Triage Case is a staff link destination too: the manual link resolves as a Triage.
    [Fact]
    public async Task AReceiptStaffLinkedToATriageCaseResolvesToTheTriage()
    {
        var harness = new Harness();
        var triageCaseId = Guid.NewGuid();
        var receipt = ManuallyLinked(
            Receipt(Guid.NewGuid(), IntakeDecision.NeedsSorting),
            triageCaseId,
            "t.QDOS26033",
            associationVersion: 1);
        harness.Receipts.Receipts[receipt.Id] = receipt;
        harness.AddOpenItem(1, UnidentifiedOrigin.Receipt(receipt.Id));
        harness.Triages.TriageCases[triageCaseId] = TriageCase(triageCaseId, "t.QDOS26033");

        await harness.Reconciler.ExecuteAsync(50);

        var resolve = Assert.Single(harness.Resolve.Requests);
        Assert.Equal(UnidentifiedResolutionTargetKind.Triage, resolve.TargetKind);
        Assert.Equal(triageCaseId.ToString("N"), resolve.TargetId);
        Assert.Equal("t.QDOS26033", resolve.TargetReference);
        Assert.Equal(0, harness.Triages.DetailCalls);
    }

    // Statement 4.
    [Fact]
    public async Task StillUnidentifiedReceiptsAreNeverForceClosed()
    {
        var harness = new Harness();
        // Image-only material still awaiting sorting, and a terminal
        // unsupported receipt: both remain legitimately Unidentified.
        var pendingImage = Receipt(Guid.NewGuid(), IntakeDecision.NeedsSorting);
        var unsupported = Receipt(Guid.NewGuid(), IntakeDecision.Unsupported, mediaType: "application/zip");
        harness.Receipts.Receipts[pendingImage.Id] = pendingImage;
        harness.Receipts.Receipts[unsupported.Id] = unsupported;
        harness.AddOpenItem(3, UnidentifiedOrigin.Receipt(pendingImage.Id));
        harness.AddOpenItem(4, UnidentifiedOrigin.Receipt(unsupported.Id));

        var result = await harness.Reconciler.ExecuteAsync(50);

        Assert.Equal(new ReconcileUnidentifiedDestinationsResult(2, 0, 0, 0), result);
        Assert.Empty(harness.Resolve.Requests);
    }

    [Fact]
    public async Task IncompleteGroupOriginItemsRemainOpen()
    {
        var harness = new Harness();
        harness.AddOpenItem(5, UnidentifiedOrigin.SubmissionGroup(Guid.NewGuid()));

        var result = await harness.Reconciler.ExecuteAsync(50);

        Assert.Equal(new ReconcileUnidentifiedDestinationsResult(1, 0, 0, 0), result);
        Assert.Empty(harness.Resolve.Requests);
    }

    [Fact]
    public async Task CompleteGroupAtOneCaseResolvesItsGroupOriginItem()
    {
        var harness = new Harness();
        var groupId = Guid.NewGuid();
        var caseId = Guid.NewGuid();
        var firstStaged = Guid.NewGuid();
        var secondStaged = Guid.NewGuid();
        var first = ManuallyLinked(Receipt(Guid.NewGuid(), IntakeDecision.NeedsSorting), caseId, "QDOS26100", 1);
        var second = ManuallyLinked(Receipt(Guid.NewGuid(), IntakeDecision.NeedsSorting), caseId, "QDOS26100", 1);
        harness.Receipts.Receipts[first.Id] = first;
        harness.Receipts.Receipts[second.Id] = second;
        harness.Groups.Groups[groupId] = new(
            groupId,
            IntakeSourceChannel.ManualUpload,
            "group-origin",
            2,
            "staff",
            Now,
            [
                new(groupId, 0, firstStaged, "first.jpg", ImageHash, false),
                new(groupId, 1, secondStaged, "second.jpg", ImageHash, false)
            ]);
        harness.Statuses.Statuses[firstStaged] = new(
            firstStaged, "first.jpg", Now, QueuedIntakeStatusKind.Complete, first.Id, null);
        harness.Statuses.Statuses[secondStaged] = new(
            secondStaged, "second.jpg", Now, QueuedIntakeStatusKind.Complete, second.Id, null);
        var item = harness.AddOpenItem(6, UnidentifiedOrigin.SubmissionGroup(groupId));

        var result = await harness.Reconciler.ExecuteAsync(50);

        Assert.Equal(new ReconcileUnidentifiedDestinationsResult(1, 1, 0, 0), result);
        var resolve = Assert.Single(harness.Resolve.Requests);
        Assert.Equal(item.Id, resolve.UnidentifiedItemId);
        Assert.Equal(UnidentifiedResolutionTargetKind.InstructionCase, resolve.TargetKind);
        Assert.Equal(caseId.ToString("N"), resolve.TargetId);
        Assert.Equal("QDOS26100", resolve.TargetReference);
    }

    [Fact]
    public async Task AGroupRegisteredAsOneImageIntakeResolvesItsGroupOriginItem()
    {
        var harness = new Harness();
        var groupId = Guid.NewGuid();
        var first = Receipt(Guid.NewGuid(), IntakeDecision.ImageIntakeRegistered);
        var second = Receipt(Guid.NewGuid(), IntakeDecision.ImageIntakeRegistered);
        harness.AddCompleteGroup(groupId, first, second);
        var intakeId = Guid.NewGuid();
        var detail = Detail(intakeId, first, "AB12CDE-01");
        harness.ImageIntakes.DetailsByOriginReceipt[first.Id] =
            detail with { Record = detail.Record with { SubmissionGroupId = groupId } };
        var item = harness.AddOpenItem(6, UnidentifiedOrigin.SubmissionGroup(groupId));

        var written = await harness.Reconciler.SynchronizeForSubmissionGroupAsync(groupId, CancellationToken.None);

        Assert.True(written);
        var resolve = Assert.Single(harness.Resolve.Requests);
        Assert.Equal(item.Id, resolve.UnidentifiedItemId);
        Assert.Equal(UnidentifiedResolutionTargetKind.ImageIntake, resolve.TargetKind);
        Assert.Equal(intakeId.ToString("N"), resolve.TargetId);
        Assert.Equal("AB12CDE-01", resolve.TargetReference);
    }

    [Fact]
    public async Task AMemberRegisteredOutsideItsGroupLeavesTheGroupOriginItemOpen()
    {
        var harness = new Harness();
        var groupId = Guid.NewGuid();
        var first = Receipt(Guid.NewGuid(), IntakeDecision.ImageIntakeRegistered);
        var second = Receipt(Guid.NewGuid(), IntakeDecision.NeedsSorting);
        harness.AddCompleteGroup(groupId, first, second);
        harness.ImageIntakes.DetailsByOriginReceipt[first.Id] = Detail(Guid.NewGuid(), first, "AB12CDE-01");
        harness.AddOpenItem(6, UnidentifiedOrigin.SubmissionGroup(groupId));

        var written = await harness.Reconciler.SynchronizeForSubmissionGroupAsync(groupId, CancellationToken.None);

        Assert.False(written);
        Assert.Empty(harness.Resolve.Requests);
    }

    [Theory]
    [InlineData("eligible", true)]
    [InlineData("member-at-case", false)]
    [InlineData("member-registered", false)]
    [InlineData("member-unprocessed", false)]
    [InlineData("item-closed", false)]
    public async Task AnUploadGroupItemOffersRegisterImagesOnlyWhileTheWholeGroupIsUndecided(
        string shape,
        bool expected)
    {
        var harness = new Harness();
        var groupId = Guid.NewGuid();
        var first = Receipt(Guid.NewGuid(), IntakeDecision.NeedsSorting);
        var second = shape switch
        {
            "member-at-case" => ManuallyLinked(
                Receipt(Guid.NewGuid(), IntakeDecision.NeedsSorting), Guid.NewGuid(), "QDOS26100", 1),
            "member-registered" => Receipt(Guid.NewGuid(), IntakeDecision.ImageIntakeRegistered),
            _ => Receipt(Guid.NewGuid(), IntakeDecision.NeedsSorting)
        };
        harness.AddCompleteGroup(groupId, first, second);
        if (shape == "member-unprocessed")
        {
            harness.Receipts.Receipts.Remove(second.Id);
        }
        var origin = UnidentifiedOrigin.SubmissionGroup(groupId);
        var item = shape == "item-closed"
            ? harness.AddResolvedItem(
                6, origin, ActionActor.Staff(Guid.NewGuid(), [StaffRole.Engineer]),
                UnidentifiedResolutionTargetKind.Closed, "closed", null)
            : harness.AddOpenItem(6, origin);
        var context = new GetUnidentifiedItemContext(
            harness.Store,
            harness.Receipts,
            harness.ImageIntakes,
            harness.Triages,
            new GetIntakeOfferedActions(
                harness.ImageIntakes,
                harness.Triages,
                new FixedPrincipalGate(null),
                new UnusedVrmSuggestions()),
            harness.Groups);

        var result = await context.ExecuteAsync(
            ActionActor.Staff(Guid.NewGuid(), [StaffRole.Engineer]),
            item.Id,
            CancellationToken.None);

        Assert.NotNull(result);
        Assert.Null(result.Receipt);
        Assert.False(result.CanOpenTriage);
        Assert.Equal(groupId, result.SubmissionGroup?.Id);
        Assert.Equal(expected, result.CanRegisterImages);
        Assert.Equal(expected ? first.Id : null, result.GroupRegistrationReceipt?.Id);
    }

    [Fact]
    public async Task AResolveFailureIsCountedAndNeverStopsTheSweep()
    {
        var harness = new Harness();
        var failing = Receipt(Guid.NewGuid(), IntakeDecision.ImageIntakeRegistered);
        var succeeding = Receipt(Guid.NewGuid(), IntakeDecision.ImageIntakeRegistered);
        harness.Receipts.Receipts[failing.Id] = failing;
        harness.Receipts.Receipts[succeeding.Id] = succeeding;
        var failingItem = harness.AddOpenItem(6, UnidentifiedOrigin.Receipt(failing.Id));
        harness.AddOpenItem(7, UnidentifiedOrigin.Receipt(succeeding.Id));
        harness.ImageIntakes.DetailsByOriginReceipt[failing.Id] = Detail(Guid.NewGuid(), failing, "AB12CDE-01");
        harness.ImageIntakes.DetailsByOriginReceipt[succeeding.Id] = Detail(Guid.NewGuid(), succeeding, "AB12CDE-02");
        harness.Resolve.FailForOperationKeys.Add(
            $"intake-unidentified-reconcile:{failingItem.Id:N}:{failingItem.Version}");

        var result = await harness.Reconciler.ExecuteAsync(50);

        Assert.Equal(new ReconcileUnidentifiedDestinationsResult(2, 1, 0, 1), result);
    }

    [Fact]
    public async Task AnAlreadyResolvedItemWithAnUnchangedDestinationIsANoOp()
    {
        var harness = new Harness();
        var receipt = Receipt(Guid.NewGuid(), IntakeDecision.ImageIntakeRegistered);
        var intakeId = Guid.NewGuid();
        harness.ImageIntakes.DetailsByOriginReceipt[receipt.Id] = Detail(intakeId, receipt, "AB12CDE-01");
        harness.AddAutomationResolvedItem(
            8,
            UnidentifiedOrigin.Receipt(receipt.Id),
            UnidentifiedResolutionTargetKind.ImageIntake,
            intakeId.ToString("N"),
            "AB12CDE-01");

        var written = await harness.Reconciler.SynchronizeForReceiptAsync(receipt, CancellationToken.None);

        Assert.False(written);
        Assert.Empty(harness.Resolve.Requests);
        Assert.Empty(harness.Store.ReopenRequests);
    }

    [Fact]
    public async Task ATriageRequestWhoseTriageNowExistsResolvesItsStaleOpenItem()
    {
        // The operator's own transition: material waits in Unidentified until a
        // registration is known, "then open the Triage". A staff re-evaluation
        // reaches it — the second pass reads the registration and opens the
        // Triage, and the U-reference minted by the first pass is then stale.
        // Without a Triage destination it stayed open beside the Triage
        // forever, and the same material sat in two queues.
        var harness = new Harness();
        var receipt = TriageRequestReceipt(Guid.NewGuid());
        harness.Receipts.Receipts[receipt.Id] = receipt;
        var item = harness.AddOpenItem(1, UnidentifiedOrigin.Receipt(receipt.Id));
        var triageId = Guid.NewGuid();
        harness.Triages.SummariesByOriginReceipt[receipt.Id] = Triage(triageId, "VO75DFJ");

        var result = await harness.Reconciler.ExecuteAsync(50);

        Assert.Equal(new ReconcileUnidentifiedDestinationsResult(1, 1, 0, 0), result);
        var resolve = Assert.Single(harness.Resolve.Requests);
        Assert.Equal(item.Id, resolve.UnidentifiedItemId);
        Assert.Equal(UnidentifiedResolutionTargetKind.Triage, resolve.TargetKind);
        Assert.Equal(triageId.ToString("N"), resolve.TargetId);
        Assert.Equal("VO75DFJ", resolve.TargetReference);
    }

    [Fact]
    public async Task ATriageRequestStillWaitingForItsRegistrationKeepsItsOpenItem()
    {
        // The other half of the same rule: no Triage exists yet, so the
        // Unidentified item is not stale and must not be force-closed.
        var harness = new Harness();
        var receipt = TriageRequestReceipt(Guid.NewGuid());
        harness.Receipts.Receipts[receipt.Id] = receipt;
        harness.AddOpenItem(1, UnidentifiedOrigin.Receipt(receipt.Id));

        var result = await harness.Reconciler.ExecuteAsync(50);

        Assert.Equal(new ReconcileUnidentifiedDestinationsResult(1, 0, 0, 0), result);
        Assert.Empty(harness.Resolve.Requests);
    }

    // Statement 5.
    [Fact]
    public async Task AStaffResolutionIsNeverReopenedOrReTargeted()
    {
        var harness = new Harness();
        var receipt = ManuallyLinked(
            Receipt(Guid.NewGuid(), IntakeDecision.NeedsSorting),
            Guid.NewGuid(),
            "QDOS26040",
            associationVersion: 7);
        harness.Receipts.Receipts[receipt.Id] = receipt;
        var item = harness.AddResolvedItem(
            9,
            UnidentifiedOrigin.Receipt(receipt.Id),
            ActionActor.Staff(Guid.NewGuid(), [StaffRole.User]),
            UnidentifiedResolutionTargetKind.ExternalReference,
            "a-staff-decision",
            null);
        harness.Store.RecheckItems.Add(item.Id);

        var result = await harness.Reconciler.ExecuteAsync(50);

        // The recheck row is still examined — and therefore counted — but the
        // sweep writes nothing at all for a resolution it does not own.
        Assert.Equal(new ReconcileUnidentifiedDestinationsResult(1, 0, 0, 0), result);
        Assert.Empty(harness.Store.ReopenRequests);
        Assert.Empty(harness.Resolve.Requests);
        Assert.Empty(harness.Store.RecheckMarks);

        // And directly, past the queue: still no write.
        Assert.False(await harness.Reconciler.SynchronizeForReceiptAsync(receipt, CancellationToken.None));
    }

    // Statement 6.
    [Fact]
    public async Task AWithdrawnDestinationReopensTheItemAndClearsEveryResolutionField()
    {
        var harness = new Harness();
        var caseId = Guid.NewGuid();
        var receipt = ManuallyLinked(
            Receipt(Guid.NewGuid(), IntakeDecision.NeedsSorting),
            caseId,
            "QDOS26041",
            associationVersion: 1);
        harness.Receipts.Receipts[receipt.Id] = receipt;
        var item = harness.AddAutomationResolvedItem(
            10,
            UnidentifiedOrigin.Receipt(receipt.Id),
            UnidentifiedResolutionTargetKind.InstructionCase,
            caseId.ToString("N"),
            "QDOS26041");
        harness.Store.RecheckItems.Add(item.Id);

        // Unlink: the association moves on and names no case any more.
        harness.Receipts.Receipts[receipt.Id] = Unlinked(receipt, associationVersion: 2);

        var result = await harness.Reconciler.ExecuteAsync(50);

        Assert.Equal(new ReconcileUnidentifiedDestinationsResult(1, 0, 1, 0), result);
        var reopen = Assert.Single(harness.Store.ReopenRequests);
        Assert.Equal(item.Id, reopen.UnidentifiedItemId);
        Assert.Equal(item.Version, reopen.ExpectedVersion);
        Assert.Equal(ActorKind.Automation, reopen.Actor.Kind);
        Assert.Empty(harness.Resolve.Requests);

        var reopened = Assert.Single(harness.Store.Items);
        Assert.Equal(UnidentifiedState.Open, reopened.State);
        Assert.Null(reopened.ResolvedAtUtc);
        Assert.Null(reopened.ResolvedBy);
        Assert.Null(reopened.ResolutionReason);
        Assert.Null(reopened.ResolutionTargetKind);
        Assert.Null(reopened.ResolutionTargetId);
        Assert.Null(reopened.ResolutionTargetReference);
        Assert.Equal(item.Version + 1, reopened.Version);
    }

    // Statement 7.
    [Fact]
    public async Task AChangedDestinationReopensAndReResolvesInTheSamePass()
    {
        var harness = new Harness();
        var caseA = Guid.NewGuid();
        var caseB = Guid.NewGuid();
        var receipt = ManuallyLinked(
            Receipt(Guid.NewGuid(), IntakeDecision.NeedsSorting),
            caseA,
            "QDOS26050",
            associationVersion: 1);
        harness.Receipts.Receipts[receipt.Id] = receipt;
        var item = harness.AddAutomationResolvedItem(
            11,
            UnidentifiedOrigin.Receipt(receipt.Id),
            UnidentifiedResolutionTargetKind.InstructionCase,
            caseA.ToString("N"),
            "QDOS26050");
        harness.Store.RecheckItems.Add(item.Id);

        harness.Receipts.Receipts[receipt.Id] = ManuallyLinked(receipt, caseB, "QDOS26051", associationVersion: 3);

        var result = await harness.Reconciler.ExecuteAsync(50);

        Assert.Equal(new ReconcileUnidentifiedDestinationsResult(1, 0, 1, 0), result);
        Assert.Single(harness.Store.ReopenRequests);
        var resolve = Assert.Single(harness.Resolve.Requests);
        Assert.Equal(UnidentifiedResolutionTargetKind.InstructionCase, resolve.TargetKind);
        Assert.Equal(caseB.ToString("N"), resolve.TargetId);
        Assert.Equal("QDOS26051", resolve.TargetReference);

        // The re-resolve is applied at the version the reopen produced.
        Assert.Equal(item.Version + 1, resolve.ExpectedVersion);
    }

    // Statement 8 — operation-key uniqueness per transition, at a receipt whose
    // own Version never moves.
    [Fact]
    public async Task TwoSuccessiveCorrectionsProduceFourDistinctOperationKeys()
    {
        var harness = new Harness();
        var caseId = Guid.NewGuid();
        var receipt = ManuallyLinked(
            TriageRequestReceipt(Guid.NewGuid()),
            caseId,
            "QDOS26060",
            associationVersion: 1);
        harness.Receipts.Receipts[receipt.Id] = receipt;
        var item = harness.AddAutomationResolvedItem(
            12,
            UnidentifiedOrigin.Receipt(receipt.Id),
            UnidentifiedResolutionTargetKind.InstructionCase,
            caseId.ToString("N"),
            "QDOS26060");
        harness.Store.RecheckItems.Add(item.Id);

        // Correction one: a Triage is opened for the already-linked receipt.
        // Opening a Triage leaves the receipt itself untouched.
        var triageId = Guid.NewGuid();
        harness.Triages.SummariesByOriginReceipt[receipt.Id] = Triage(triageId, "VO75DFJ");
        await harness.Reconciler.ExecuteAsync(50);

        // Correction two: the Triage's registration is corrected. Again the
        // receipt's own Version does not move.
        harness.Triages.SummariesByOriginReceipt[receipt.Id] = Triage(triageId, "VO75DFK");
        harness.Store.RecheckItems.Clear();
        harness.Store.RecheckItems.Add(item.Id);
        await harness.Reconciler.ExecuteAsync(50);

        Assert.Equal(receipt.Version, harness.Receipts.Receipts[receipt.Id].Version);
        string[] keys =
        [
            .. harness.Store.ReopenRequests.Select(request => request.OperationKey),
            .. harness.Resolve.Requests.Select(request => request.OperationKey)
        ];
        Assert.Equal(4, keys.Length);
        Assert.Equal(4, keys.Distinct(StringComparer.Ordinal).Count());
    }

    // Statement 9 — replay stability: a reopen that commits and a re-resolve
    // that fails must present the SAME resolve key on the retry.
    [Fact]
    public async Task ARetriedReResolvePresentsTheSameOperationKey()
    {
        var harness = new Harness();
        var caseA = Guid.NewGuid();
        var caseB = Guid.NewGuid();
        var receipt = ManuallyLinked(
            Receipt(Guid.NewGuid(), IntakeDecision.NeedsSorting),
            caseA,
            "QDOS26070",
            associationVersion: 1);
        harness.Receipts.Receipts[receipt.Id] = receipt;
        var item = harness.AddAutomationResolvedItem(
            13,
            UnidentifiedOrigin.Receipt(receipt.Id),
            UnidentifiedResolutionTargetKind.InstructionCase,
            caseA.ToString("N"),
            "QDOS26070");
        harness.Store.RecheckItems.Add(item.Id);
        harness.Receipts.Receipts[receipt.Id] = ManuallyLinked(receipt, caseB, "QDOS26071", associationVersion: 3);

        var expectedResolveKey = $"intake-unidentified-reconcile:{item.Id:N}:{item.Version + 1}";
        harness.Resolve.FailForOperationKeys.Add(expectedResolveKey);

        var first = await harness.Reconciler.ExecuteAsync(50);

        Assert.Equal(new ReconcileUnidentifiedDestinationsResult(1, 0, 0, 1), first);
        Assert.Single(harness.Store.ReopenRequests);
        Assert.Empty(harness.Resolve.Requests);
        // The failed correction left the recheck incomplete (statement 12).
        Assert.Empty(harness.Store.RecheckMarks);

        // Next sweep: the item is Open again, so the open loop picks it up and
        // rebuilds the identical key — the store replays rather than rejecting.
        harness.Resolve.FailForOperationKeys.Clear();
        harness.Store.RecheckItems.Clear();

        var second = await harness.Reconciler.ExecuteAsync(50);

        Assert.Equal(new ReconcileUnidentifiedDestinationsResult(1, 1, 0, 0), second);
        var resolve = Assert.Single(harness.Resolve.Requests);
        Assert.Equal(expectedResolveKey, resolve.OperationKey);
    }

    // Statements 10 and 11.
    [Fact]
    public async Task ACompletedNoChangeRecheckRecordsTheAssociationVersionThisPassRead()
    {
        var harness = new Harness();
        var caseId = Guid.NewGuid();
        var receipt = ManuallyLinked(
            Receipt(Guid.NewGuid(), IntakeDecision.NeedsSorting),
            caseId,
            "QDOS26080",
            associationVersion: 5);
        harness.Receipts.Receipts[receipt.Id] = receipt;
        var item = harness.AddAutomationResolvedItem(
            14,
            UnidentifiedOrigin.Receipt(receipt.Id),
            UnidentifiedResolutionTargetKind.InstructionCase,
            caseId.ToString("N"),
            "QDOS26080");
        harness.Store.RecheckItems.Add(item.Id);

        var result = await harness.Reconciler.ExecuteAsync(50);

        // Nothing changed, so no resolution is written — yet the recheck is
        // completed, or the row would hold the head of the bounded page for
        // ever and starve every later stale resolution.
        Assert.Equal(new ReconcileUnidentifiedDestinationsResult(1, 0, 0, 0), result);
        Assert.Empty(harness.Resolve.Requests);
        Assert.Empty(harness.Store.ReopenRequests);
        var mark = Assert.Single(harness.Store.RecheckMarks);
        Assert.Equal(item.Id, mark.ItemId);
        // Statement 11: the version recorded is the one THIS pass read, never
        // "now" — an association that moves mid-pass is picked up next pass.
        Assert.Equal(5, mark.AssociationVersion);
    }

    // Statement 12.
    [Fact]
    public async Task AFailedCorrectionCountsAFailureAndLeavesTheRecheckIncomplete()
    {
        var harness = new Harness();
        var caseA = Guid.NewGuid();
        var receipt = ManuallyLinked(
            Receipt(Guid.NewGuid(), IntakeDecision.NeedsSorting),
            caseA,
            "QDOS26090",
            associationVersion: 1);
        harness.Receipts.Receipts[receipt.Id] = receipt;
        var item = harness.AddAutomationResolvedItem(
            15,
            UnidentifiedOrigin.Receipt(receipt.Id),
            UnidentifiedResolutionTargetKind.InstructionCase,
            caseA.ToString("N"),
            "QDOS26090");
        harness.Store.RecheckItems.Add(item.Id);
        harness.Receipts.Receipts[receipt.Id] = Unlinked(receipt, associationVersion: 2);
        harness.Store.FailReopenForItems.Add(item.Id);

        var result = await harness.Reconciler.ExecuteAsync(50);

        Assert.Equal(new ReconcileUnidentifiedDestinationsResult(1, 0, 0, 1), result);
        Assert.Empty(harness.Store.RecheckMarks);
        Assert.Equal(UnidentifiedState.Resolved, Assert.Single(harness.Store.Items).State);
    }

    [Fact]
    public async Task AGroupItemReadsItsMemberReceiptsAsOneSet()
    {
        var harness = new Harness();
        var groupId = Guid.NewGuid();
        var first = Receipt(Guid.NewGuid(), IntakeDecision.NeedsSorting);
        var second = Receipt(Guid.NewGuid(), IntakeDecision.NeedsSorting);
        var third = Receipt(Guid.NewGuid(), IntakeDecision.NeedsSorting);
        var unprocessed = Receipt(Guid.NewGuid(), IntakeDecision.NeedsSorting);
        harness.AddCompleteGroup(groupId, first, second, third, unprocessed);
        harness.Receipts.Receipts.Remove(unprocessed.Id);
        var item = harness.AddOpenItem(6, UnidentifiedOrigin.SubmissionGroup(groupId));

        var result = await GroupContext(harness).ExecuteAsync(
            ActionActor.Staff(Guid.NewGuid(), [StaffRole.Engineer]),
            item.Id,
            CancellationToken.None);

        Assert.NotNull(result);
        Assert.Equal(1, harness.Receipts.GetManyCalls);
        Assert.Equal(0, harness.Receipts.GetCalls);
        // The members' Image Intake origins are one set read, shared by the
        // offers and the group's search; the group discards Open the Triage,
        // so no Triage is read.
        Assert.Equal(new[] { first.Id, second.Id, third.Id }, Assert.Single(harness.ImageIntakes.OriginSetReads));
        Assert.Empty(harness.ImageIntakes.OriginReads);
        Assert.Empty(harness.Triages.OriginReads);
        Assert.Equal(new[] { first.Id, second.Id, third.Id }, result.MemberReceipts.Select(receipt => receipt.Id));
        // A member with no receipt still means the group is not complete.
        Assert.False(result.CanRegisterImages);
        Assert.Null(result.GroupRegistrationReceipt);
    }

    [Fact]
    public async Task GroupRegistrationOffersEqualEachReceiptOnItsOwn()
    {
        var harness = new Harness();
        var image = Receipt(Guid.NewGuid(), IntakeDecision.NeedsSorting);
        var registered = Receipt(Guid.NewGuid(), IntakeDecision.ImageIntakeRegistered);
        var pdf = Receipt(Guid.NewGuid(), IntakeDecision.NeedsSorting, "application/pdf");
        var triage = TriageRequestReceipt(Guid.NewGuid()) with
        {
            Evidence =
            [
                new IntakeEvidence(
                    IntakeEvidenceSource.SystemDefault,
                    IntakeEvidenceStrength.Strong,
                    IntakeEvidenceFinding.AcceptedTriageMatch,
                    "AB12CDE",
                    "Accepted Triage fixture.",
                    "fixture-match",
                    1)
            ]
        };
        var needsOcr = Receipt(Guid.NewGuid(), IntakeDecision.OcrRequired, "application/pdf");
        harness.ImageIntakes.DetailsByOriginReceipt[registered.Id] = Detail(Guid.NewGuid(), registered, "AB12CDE-01");
        var vrm = new UnusedVrmSuggestions();
        vrm.Readings[image.Id] = [Reading(image.Id, "AB12CDE")];
        var offers = new GetIntakeOfferedActions(
            harness.ImageIntakes, harness.Triages, new FixedPrincipalGate(Guid.NewGuid()), vrm);
        var actor = ActionActor.Staff(Guid.NewGuid(), [StaffRole.Engineer]);
        IntakeReceipt[] receipts = [image, registered, pdf, triage, needsOcr];

        var group = await offers.ExecuteForGroupAsync(actor, receipts, CancellationToken.None);

        Assert.Equal(receipts.Length, group.Members.Count);
        for (var index = 0; index < receipts.Length; index++)
        {
            var alone = await offers.ExecuteAsync(actor, receipts[index], CancellationToken.None);
            Assert.Equal(alone.CanRegisterImages, group.Members[index].CanRegisterImages);
            Assert.Equal(alone.RegistrationReadings, group.Members[index].RegistrationReadings);
        }

        Assert.True(group.Members[0].CanRegisterImages);
        Assert.Single(group.Members[0].RegistrationReadings);
        Assert.False(group.Members[1].CanRegisterImages);
        Assert.Same(harness.ImageIntakes.DetailsByOriginReceipt[registered.Id], group.ImageIntake);
    }

    [Fact]
    public async Task GroupRegistrationOffersReadReadingsOnceForEveryMember()
    {
        var harness = new Harness();
        var vrm = new UnusedVrmSuggestions();
        var offers = new GetIntakeOfferedActions(
            harness.ImageIntakes, harness.Triages, new FixedPrincipalGate(null), vrm);
        var actor = ActionActor.Staff(Guid.NewGuid(), [StaffRole.Engineer]);
        var pdf = Receipt(Guid.NewGuid(), IntakeDecision.NeedsSorting, "application/pdf");
        vrm.Readings[pdf.Id] = [Reading(pdf.Id, "AB12CDE")];

        var group = await offers.ExecuteForGroupAsync(
            actor,
            [
                Receipt(Guid.NewGuid(), IntakeDecision.NeedsSorting),
                Receipt(Guid.NewGuid(), IntakeDecision.NeedsSorting),
                pdf
            ],
            CancellationToken.None);

        // One read over all three, the non-eligible member's included: the
        // group page draws every member's readings from it.
        Assert.Equal(1, vrm.SetReads);
        Assert.Equal(3, Assert.Single(vrm.SetReadIds).Count);
        Assert.Equal(0, vrm.SingleReads);
        Assert.Single(group.ReadingsByReceipt[pdf.Id]);
        Assert.Empty(group.Members[2].RegistrationReadings);

        // No receipts: no read at all.
        await offers.ExecuteForGroupAsync(actor, [], CancellationToken.None);

        Assert.Equal(1, vrm.SetReads);
    }

    [Fact]
    public async Task GroupRegistrationOffersReadTheMembersOriginsAsOneSetAndNoTriage()
    {
        var harness = new Harness();
        var offers = new GetIntakeOfferedActions(
            harness.ImageIntakes, harness.Triages, new FixedPrincipalGate(Guid.NewGuid()), new UnusedVrmSuggestions());
        var actor = ActionActor.Staff(Guid.NewGuid(), [StaffRole.Engineer]);
        var first = Receipt(Guid.NewGuid(), IntakeDecision.NeedsSorting);
        var second = Receipt(Guid.NewGuid(), IntakeDecision.NeedsSorting);
        var pdf = Receipt(Guid.NewGuid(), IntakeDecision.NeedsSorting, "application/pdf");

        // Nothing registered: one set read over the three members, whatever
        // their number or kind.
        var none = await offers.ExecuteForGroupAsync(actor, [first, second, pdf], CancellationToken.None);

        Assert.Equal(new[] { first.Id, second.Id, pdf.Id }, Assert.Single(harness.ImageIntakes.OriginSetReads));
        Assert.Null(none.ImageIntake);
        Assert.True(none.Members[0].CanRegisterImages);
        Assert.True(none.Members[1].CanRegisterImages);
        Assert.False(none.Members[2].CanRegisterImages);

        // A member that reaches a record is not offered Register images, and
        // the record is the group's.
        harness.ImageIntakes.OriginSetReads.Clear();
        var registered = Receipt(Guid.NewGuid(), IntakeDecision.ImageIntakeRegistered);
        harness.ImageIntakes.DetailsByOriginReceipt[first.Id] = Detail(Guid.NewGuid(), first, "AB12CDE-01");

        var group = await offers.ExecuteForGroupAsync(actor, [registered, pdf, first, second], CancellationToken.None);

        Assert.Single(harness.ImageIntakes.OriginSetReads);
        Assert.False(group.Members[2].CanRegisterImages);
        Assert.True(group.Members[3].CanRegisterImages);
        Assert.Same(harness.ImageIntakes.DetailsByOriginReceipt[first.Id], group.ImageIntake);
        Assert.Empty(harness.ImageIntakes.OriginReads);
        Assert.Empty(harness.Triages.OriginReads);
    }

    /// <summary>
    /// Open the Triage opens a Triage Case, which takes the receipt's
    /// Principal, so it is offered only once the receipt established one
    /// (decision S).
    /// </summary>
    [Theory]
    [InlineData(true, true)]
    [InlineData(false, false)]
    public async Task OpenTheTriageIsOfferedOnlyWhenTheReceiptEstablishedItsPrincipal(
        bool established,
        bool expected)
    {
        var harness = new Harness();
        var receipt = TriageRequestReceipt(Guid.NewGuid()) with
        {
            Evidence =
            [
                new IntakeEvidence(
                    IntakeEvidenceSource.SystemDefault,
                    IntakeEvidenceStrength.Strong,
                    IntakeEvidenceFinding.AcceptedTriageMatch,
                    "AB12CDE",
                    "Accepted Triage fixture.",
                    "fixture-match",
                    1)
            ]
        };
        harness.Receipts.Receipts[receipt.Id] = receipt;
        var item = harness.AddOpenItem(1, UnidentifiedOrigin.Receipt(receipt.Id));
        var context = new GetUnidentifiedItemContext(
            harness.Store,
            harness.Receipts,
            harness.ImageIntakes,
            harness.Triages,
            new GetIntakeOfferedActions(
                harness.ImageIntakes,
                harness.Triages,
                new FixedPrincipalGate(established ? Guid.NewGuid() : null),
                new UnusedVrmSuggestions()),
            harness.Groups);

        var result = await context.ExecuteAsync(
            ActionActor.Staff(Guid.NewGuid(), [StaffRole.Engineer]),
            item.Id,
            CancellationToken.None);

        Assert.NotNull(result);
        Assert.Equal(expected, result.CanOpenTriage);
    }

    /// <summary>
    /// R1361: a Principal API submission is accepted or rejected when it
    /// arrives, so it offers none of Create case, Open the Triage and Register
    /// images, alone or in a group, though the same material from an upload
    /// offers all three.
    /// </summary>
    [Fact]
    public async Task APrincipalApiSubmissionIsOfferedNothing()
    {
        var harness = new Harness();
        var vrm = new UnusedVrmSuggestions();
        var offers = new GetIntakeOfferedActions(
            harness.ImageIntakes, harness.Triages, new FixedPrincipalGate(Guid.NewGuid()), vrm);
        var actor = ActionActor.Staff(Guid.NewGuid(), [StaffRole.Engineer]);
        var upload = Receipt(Guid.NewGuid(), IntakeDecision.NeedsSorting) with
        {
            Evidence =
            [
                new IntakeEvidence(
                    IntakeEvidenceSource.SystemDefault,
                    IntakeEvidenceStrength.Strong,
                    IntakeEvidenceFinding.AcceptedTriageMatch,
                    "AB12CDE",
                    "Accepted Triage fixture.",
                    "fixture-match",
                    1)
            ]
        };
        var submission = upload with
        {
            SourceIdentity = new IntakeSourceIdentity(IntakeSourceChannel.PrincipalApi, upload.Id.ToString("N"))
        };
        vrm.Readings[upload.Id] = [Reading(upload.Id, "AB12CDE")];

        var uploadOffer = await offers.ExecuteAsync(actor, upload, CancellationToken.None);
        var submissionOffer = await offers.ExecuteAsync(actor, submission, CancellationToken.None);
        var group = await offers.ExecuteForGroupAsync(actor, [submission], CancellationToken.None);

        Assert.True(uploadOffer.CanCreateCase);
        Assert.True(uploadOffer.CanOpenTriage);
        Assert.True(uploadOffer.CanRegisterImages);
        Assert.False(submissionOffer.CanCreateCase);
        Assert.False(submissionOffer.CanOpenTriage);
        Assert.False(submissionOffer.CanRegisterImages);
        Assert.Empty(submissionOffer.RegistrationReadings);
        var member = Assert.Single(group.Members);
        Assert.False(member.CanRegisterImages);
        Assert.Empty(member.RegistrationReadings);
    }

    /// <summary>
    /// The sweep examines the oldest open items up to its bound and no more. The
    /// fake store keeps the interface's default for the bounded read, so this also
    /// covers that default.
    /// </summary>
    [Fact]
    public async Task TheSweepExaminesOnlyTheOldestOpenItemsUpToItsBound()
    {
        var harness = new Harness();
        var items = new List<UnidentifiedItem>();
        foreach (var sequence in new long[] { 1, 2, 3 })
        {
            var receipt = Receipt(Guid.NewGuid(), IntakeDecision.ImageIntakeRegistered);
            harness.Receipts.Receipts[receipt.Id] = receipt;
            items.Add(harness.AddOpenItem(sequence, UnidentifiedOrigin.Receipt(receipt.Id)));
            harness.ImageIntakes.DetailsByOriginReceipt[receipt.Id] =
                Detail(Guid.NewGuid(), receipt, $"AB12CD{sequence}-01");
        }

        var result = await harness.Reconciler.ExecuteAsync(2);

        Assert.Equal(new ReconcileUnidentifiedDestinationsResult(2, 2, 0, 0), result);
        Assert.Equal(
            items.Take(2).Select(item => item.Id),
            harness.Resolve.Requests.Select(request => request.UnidentifiedItemId));
    }

    private static GetUnidentifiedItemContext GroupContext(Harness harness) =>
        new(
            harness.Store,
            harness.Receipts,
            harness.ImageIntakes,
            harness.Triages,
            new GetIntakeOfferedActions(
                harness.ImageIntakes,
                harness.Triages,
                new FixedPrincipalGate(null),
                new UnusedVrmSuggestions()),
            harness.Groups);

    private static ImageVrmSuggestion Reading(Guid receiptId, string registration) =>
        new(
            Guid.NewGuid(),
            receiptId,
            Guid.NewGuid(),
            "storage/0",
            ImageHash,
            "fixture-engine",
            "1",
            "fixture-models",
            VrmRecognitionOutcomeKind.Suggested,
            registration,
            0.9,
            null,
            null,
            Now,
            ImageVrmSuggestionDisposition.Pending,
            null,
            null,
            null);

    private sealed class FixedPrincipalGate(Guid? principalId) : ITriagePrincipalGate
    {
        public Task<Guid?> GetEstablishedPrincipalIdAsync(Guid receiptId, CancellationToken cancellationToken) =>
            Task.FromResult(principalId);

        public Task<bool> ThreadHoldsCaseOrTriageAsync(Guid receiptId, CancellationToken cancellationToken) =>
            Task.FromResult(false);
    }

    private sealed class UnusedVrmSuggestions : IVrmSuggestionStore
    {
        public Dictionary<Guid, IReadOnlyList<ImageVrmSuggestion>> Readings { get; } = [];

        public int SingleReads { get; private set; }

        public int SetReads => SetReadIds.Count;

        public List<IReadOnlyCollection<Guid>> SetReadIds { get; } = [];

        public Task<ImageVrmSuggestion> RecordAsync(
            ImageVrmSuggestionDraft draft,
            CancellationToken cancellationToken) =>
            throw new NotSupportedException("Not used by these tests.");

        public Task<IReadOnlyList<ImageVrmSuggestion>> ListForReceiptAsync(
            Guid intakeReceiptId,
            CancellationToken cancellationToken)
        {
            SingleReads++;
            return Task.FromResult(Readings.TryGetValue(intakeReceiptId, out var found) ? found : []);
        }

        public Task<IReadOnlyDictionary<Guid, IReadOnlyList<ImageVrmSuggestion>>> ListForReceiptsAsync(
            IReadOnlyCollection<Guid> intakeReceiptIds,
            CancellationToken cancellationToken)
        {
            SetReadIds.Add(intakeReceiptIds);
            return Task.FromResult<IReadOnlyDictionary<Guid, IReadOnlyList<ImageVrmSuggestion>>>(
                intakeReceiptIds.Distinct().ToDictionary(
                    id => id,
                    id => Readings.TryGetValue(id, out var found) ? found : []));
        }

        public Task<ImageVrmSuggestion> SetDispositionAsync(
            ImageVrmSuggestionDispositionRequest request,
            CancellationToken cancellationToken) =>
            throw new NotSupportedException("Not used by these tests.");
    }

    private static TriageSummary Triage(Guid id, string registration) =>
        new(
            id,
            registration,
            TriageState.Open,
            AssigneeId: null,
            LinkedInstructionCaseId: null,
            Now,
            Version: 0,
            Reference: "t.QDOS26001",
            PrincipalCode: "QDOS");

    private static TriageDetail TriageCase(Guid caseId, string reference) =>
        new(
            new TriageRecord(
                caseId,
                Origin: null,
                "VO75DFJ",
                TriageState.Open,
                AssigneeId: null,
                LinkedInstructionCaseId: null,
                Version: 0,
                reference,
                Guid.NewGuid()),
            Now,
            [],
            [],
            [],
            []);

    private static IntakeReceipt ManuallyLinked(
        IntakeReceipt receipt,
        Guid caseId,
        string caseReference,
        long associationVersion) =>
        receipt with
        {
            ManualLinkedCaseId = caseId,
            ManualLinkedCaseReference = caseReference,
            ManualAssociationVersion = associationVersion,
            ManualAssociationActorKind = ActorKind.Staff
        };

    private static IntakeReceipt Unlinked(IntakeReceipt receipt, long associationVersion) =>
        receipt with
        {
            ManualLinkedCaseId = null,
            ManualLinkedCaseReference = null,
            ManualAssociationVersion = associationVersion,
            ManualAssociationActorKind = ActorKind.Staff
        };

    private static IntakeReceipt TriageRequestReceipt(Guid id) =>
        Receipt(id, IntakeDecision.NeedsSorting, "message/rfc822") with
        {
            MailClassificationDecision = MailClassificationResult.Classified(
                MailCategory.TriageRequest,
                [new("subject.engineer-triage", true, "The subject opens with the generated Triage line.")],
                "Exactly one accepted classification predicate family matched.",
                PrincipalMailClassificationPolicy.Key,
                PrincipalMailClassificationPolicy.Version)
        };

    private static IntakeReceipt Receipt(
        Guid id,
        IntakeDecision decision,
        string mediaType = "image/jpeg",
        Guid? acceptedCaseId = null,
        string? acceptedCaseReference = null) =>
        new(
            id,
            "vehicle.jpg",
            mediaType,
            ImageBytes.Length,
            ImageHash,
            new IntakeSourceIdentity(IntakeSourceChannel.ManualUpload, id.ToString("N")),
            Now,
            Now,
            decision,
            "Recorded by the pipeline.",
            [],
            [],
            null,
            [],
            null,
            null,
            false,
            "intake_source_reader",
            "1",
            null,
            null,
            [
                new IntakeAssetRecord(
                    Guid.NewGuid(),
                    "uploaded source",
                    "vehicle.jpg",
                    mediaType,
                    IntakeAssetKind.Source,
                    IntakeAssetDisposition.Source,
                    ImageBytes.Length,
                    ImageHash,
                    "storage/0",
                    null,
                    null,
                    null,
                    null)
            ],
            Version: 3,
            AcceptedCaseId: acceptedCaseId,
            AcceptedCaseReference: acceptedCaseReference);

    private static ImageIntakeDetail Detail(Guid intakeId, IntakeReceipt receipt, string reference) =>
        new(
            new ImageIntakeRecord(
                intakeId,
                new ImageIntakeOrigin(
                    receipt.Id,
                    receipt.SourceIdentity,
                    receipt.SourceHash.ToLowerInvariant(),
                    Guid.NewGuid()),
                "AB12CDE",
                reference),
            Now,
            null,
            null);

    internal sealed class Harness
    {
        public Harness()
        {
            Resolve = new FakeResolveUnidentified(Store);
            Reconciler = new ReconcileUnidentifiedDestinations(
                Store,
                Resolve,
                Receipts,
                ImageIntakes,
                Triages,
                TimeProvider.System,
                Groups,
                Statuses);
        }

        public FakeUnidentifiedStore Store { get; } = new();

        public FakeResolveUnidentified Resolve { get; }

        public FakeReceiptQueries Receipts { get; } = new();

        public FakeSubmissionGroupStore Groups { get; } = new();

        public FakeQueuedIntakeStatuses Statuses { get; } = new();

        public FakeImageIntakeQueries ImageIntakes { get; } = new();

        public FakeTriageQueries Triages { get; } = new();

        public ReconcileUnidentifiedDestinations Reconciler { get; }

        /// <summary>A complete manual upload group whose members were processed into these receipts.</summary>
        public void AddCompleteGroup(Guid groupId, params IntakeReceipt[] receipts)
        {
            var members = new List<IntakeSubmissionGroupMember>();
            for (var ordinal = 0; ordinal < receipts.Length; ordinal++)
            {
                var staged = Guid.NewGuid();
                var fileName = $"member-{ordinal}.jpg";
                Receipts.Receipts[receipts[ordinal].Id] = receipts[ordinal];
                members.Add(new(groupId, ordinal, staged, fileName, ImageHash, false)
                {
                    ProcessedReceiptId = receipts[ordinal].Id
                });
                Statuses.Statuses[staged] = new(
                    staged, fileName, Now, QueuedIntakeStatusKind.Complete, receipts[ordinal].Id, null);
            }

            Groups.Groups[groupId] = new(
                groupId,
                IntakeSourceChannel.ManualUpload,
                $"group-{groupId:N}",
                receipts.Length,
                "staff",
                Now,
                members);
        }

        public UnidentifiedItem AddOpenItem(long sequence, UnidentifiedOrigin origin)
        {
            var item = new UnidentifiedItem(
                Guid.NewGuid(),
                sequence,
                UnidentifiedReferenceFormat.Create(sequence),
                origin,
                UnidentifiedReasonCode.NoUsableIdentification,
                "Recorded safe detail.",
                UnidentifiedState.Open,
                Now,
                null,
                ActionActor.SystemWorker("intake-processing"),
                null,
                null,
                null,
                null,
                null,
                0);
            Store.Items.Add(item);
            return item;
        }

        /// <summary>
        /// An item this reconciliation itself resolved — the only shape the
        /// recheck sweep may ever write to.
        /// </summary>
        public UnidentifiedItem AddAutomationResolvedItem(
            long sequence,
            UnidentifiedOrigin origin,
            UnidentifiedResolutionTargetKind targetKind,
            string targetId,
            string? targetReference) =>
            AddResolvedItem(
                sequence,
                origin,
                ActionActor.Automation(ReconcileUnidentifiedDestinations.AutomationActorId),
                targetKind,
                targetId,
                targetReference);

        public UnidentifiedItem AddResolvedItem(
            long sequence,
            UnidentifiedOrigin origin,
            ActionActor resolvedBy,
            UnidentifiedResolutionTargetKind targetKind,
            string targetId,
            string? targetReference)
        {
            var item = new UnidentifiedItem(
                Guid.NewGuid(),
                sequence,
                UnidentifiedReferenceFormat.Create(sequence),
                origin,
                UnidentifiedReasonCode.NoUsableIdentification,
                "Recorded safe detail.",
                UnidentifiedState.Resolved,
                Now,
                Now,
                ActionActor.SystemWorker("intake-processing"),
                resolvedBy,
                "Previously resolved.",
                targetKind,
                targetId,
                targetReference,
                1);
            Store.Items.Add(item);
            return item;
        }
    }

    internal sealed class FakeUnidentifiedStore : IUnidentifiedStore
    {
        public List<UnidentifiedItem> Items { get; } = [];

        public int ReceiptOriginLookups { get; private set; }

        /// <summary>Item ids the recheck queue hands back this pass.</summary>
        public HashSet<Guid> RecheckItems { get; } = [];

        public HashSet<Guid> FailReopenForItems { get; } = [];

        public List<ReopenUnidentifiedRequest> ReopenRequests { get; } = [];

        public List<(Guid ItemId, long AssociationVersion)> RecheckMarks { get; } = [];

        public void Replace(UnidentifiedItem item)
        {
            var index = Items.FindIndex(candidate => candidate.Id == item.Id);
            Items[index] = item;
        }

        public Task<UnidentifiedRegisterResult> RegisterAsync(
            RegisterUnidentifiedRequest request,
            CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public Task<UnidentifiedResolveResult> ResolveAsync(
            ResolveUnidentifiedRequest request,
            CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public Task<UnidentifiedReopenResult> ReopenAsync(
            ReopenUnidentifiedRequest request,
            CancellationToken cancellationToken = default)
        {
            UnidentifiedValidation.ValidateReopen(request);
            if (FailReopenForItems.Contains(request.UnidentifiedItemId))
            {
                throw new UnidentifiedVersionConflictException();
            }

            var existing = Items.Single(item => item.Id == request.UnidentifiedItemId);
            if (existing.Version != request.ExpectedVersion
                || existing.State != UnidentifiedState.Resolved)
            {
                throw new UnidentifiedVersionConflictException();
            }

            ReopenRequests.Add(request);
            var reopened = existing with
            {
                State = UnidentifiedState.Open,
                ResolvedAtUtc = null,
                ResolvedBy = null,
                ResolutionReason = null,
                ResolutionTargetKind = null,
                ResolutionTargetId = null,
                ResolutionTargetReference = null,
                Version = existing.Version + 1
            };
            Replace(reopened);
            return Task.FromResult(new UnidentifiedReopenResult(
                reopened,
                new UnidentifiedHistoryEntry(
                    Guid.NewGuid(),
                    request.UnidentifiedItemId,
                    UnidentifiedState.Resolved,
                    UnidentifiedState.Open,
                    request.Actor,
                    request.ReopenedAtUtc,
                    request.Reason,
                    request.OperationKey,
                    null,
                    null,
                    null),
                false));
        }

        public Task<IReadOnlyList<UnidentifiedItem>> ListResolutionsToRecheckAsync(
            int maximum,
            CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<UnidentifiedItem>>(
                Items
                    .Where(item => RecheckItems.Contains(item.Id)
                        && item.State == UnidentifiedState.Resolved)
                    .OrderBy(item => item.Sequence)
                    .Take(maximum)
                    .ToArray());

        public Task MarkResolutionRecheckedAsync(
            Guid unidentifiedItemId,
            long associationVersion,
            CancellationToken cancellationToken = default)
        {
            // Mirrors EfUnidentifiedStore: the update is scoped to the
            // still-resolved item, so a watermark is never resurrected onto a
            // resolution the same pass reopened and left open.
            var item = Items.SingleOrDefault(candidate => candidate.Id == unidentifiedItemId);
            if (item is not { State: UnidentifiedState.Resolved })
            {
                return Task.CompletedTask;
            }

            RecheckMarks.Add((unidentifiedItemId, associationVersion));
            RecheckItems.Remove(unidentifiedItemId);
            return Task.CompletedTask;
        }

        public Task<UnidentifiedItem?> GetAsync(Guid id, CancellationToken cancellationToken = default) =>
            Task.FromResult(Items.FirstOrDefault(item => item.Id == id));

        public Task<UnidentifiedItem?> GetByReferenceAsync(
            string reference,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(Items.FirstOrDefault(item => item.Reference == reference));

        public Task<UnidentifiedItem?> GetByOriginAsync(
            UnidentifiedOrigin origin,
            CancellationToken cancellationToken = default)
        {
            if (origin.Kind == UnidentifiedOriginKind.Receipt)
            {
                ReceiptOriginLookups++;
            }

            return Task.FromResult(Items.FirstOrDefault(item => item.Origin == origin));
        }

        public Task<IReadOnlyList<UnidentifiedItem>> ListAsync(
            UnidentifiedState? state = UnidentifiedState.Open,
            CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<UnidentifiedItem>>(
                Items.Where(item => state is null || item.State == state).ToArray());

        public Task<int> CountOpenAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(Items.Count(item => item.State == UnidentifiedState.Open));

        public Task<IReadOnlyList<UnidentifiedQueueRow>> ListQueueAsync(
            UnidentifiedMediaKind? mediaKind,
            CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public Task<IReadOnlyList<UnidentifiedHistoryEntry>> HistoryAsync(
            Guid unidentifiedItemId,
            CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    /// <summary>
    /// Advances the stored item's version exactly as the real resolve does, so
    /// each transition in a pass builds its key from a version of its own.
    /// </summary>
    internal sealed class FakeResolveUnidentified(FakeUnidentifiedStore store) : IResolveUnidentified
    {
        public List<ResolveUnidentifiedRequest> Requests { get; } = [];

        public HashSet<string> FailForOperationKeys { get; } = [];

        /// <summary>When set, every resolution fails with it.</summary>
        public Exception? Failure { get; set; }

        public Task<UnidentifiedResolveResult> ExecuteAsync(
            ResolveUnidentifiedRequest request,
            CancellationToken cancellationToken = default)
        {
            if (Failure is not null)
            {
                throw Failure;
            }

            if (FailForOperationKeys.Contains(request.OperationKey))
            {
                throw new InvalidOperationException("Simulated transient resolution failure.");
            }

            Requests.Add(request);
            var existing = store.Items.Single(item => item.Id == request.UnidentifiedItemId);
            var resolved = existing with
            {
                State = UnidentifiedState.Resolved,
                ResolvedAtUtc = request.ResolvedAtUtc,
                ResolvedBy = request.Actor,
                ResolutionReason = request.Reason,
                ResolutionTargetKind = request.TargetKind,
                ResolutionTargetId = request.TargetId,
                ResolutionTargetReference = request.TargetReference,
                Version = existing.Version + 1
            };
            store.Replace(resolved);
            return Task.FromResult(new UnidentifiedResolveResult(
                resolved,
                new UnidentifiedHistoryEntry(
                    Guid.NewGuid(),
                    request.UnidentifiedItemId,
                    UnidentifiedState.Open,
                    UnidentifiedState.Resolved,
                    request.Actor,
                    request.ResolvedAtUtc,
                    request.Reason,
                    request.OperationKey,
                    request.TargetKind,
                    request.TargetId,
                    request.TargetReference),
                false));
        }
    }

    internal sealed class FakeReceiptQueries : IIntakeReceiptQueries
    {
        public Dictionary<Guid, IntakeReceipt> Receipts { get; } = [];

        public int GetCalls { get; private set; }

        public int GetManyCalls { get; private set; }

        public Task<IntakeReceipt?> GetAsync(Guid id, CancellationToken cancellationToken)
        {
            GetCalls++;
            return Task.FromResult(Receipts.TryGetValue(id, out var receipt) ? receipt : null);
        }

        public Task<IReadOnlyList<IntakeReceipt>> GetManyAsync(
            IReadOnlyCollection<Guid> ids,
            CancellationToken cancellationToken)
        {
            GetManyCalls++;
            return Task.FromResult<IReadOnlyList<IntakeReceipt>>(
                ids.Distinct().Select(id => Receipts.GetValueOrDefault(id)).OfType<IntakeReceipt>().ToArray());
        }
    }

    internal sealed class FakeQueuedIntakeStatuses : IQueuedIntakeStatusQueries
    {
        public Dictionary<Guid, QueuedIntakeStatus> Statuses { get; } = [];

        public Task<QueuedIntakeStatus?> GetAsync(
            Guid stagedReceiptId,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(Statuses.TryGetValue(stagedReceiptId, out var status) ? status : null);

        public Task<QueuedIntakeStatus?> FindBySourceIdentityAsync(
            IntakeSourceIdentity sourceIdentity,
            CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<IntakeStagedReceipt?> GetStagedReceiptAsync(
            Guid stagedReceiptId,
            CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
    }

    internal sealed class FakeSubmissionGroupStore : IIntakeSubmissionGroupStore
    {
        public Dictionary<Guid, IntakeSubmissionGroup> Groups { get; } = [];

        public Task<IReadOnlyList<Guid>> ListPendingImageGroupReceiptsAsync(
            int maximumItems,
            CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<Guid>>([]);

        public Task<IntakeSubmissionGroup?> GetAsync(
            Guid groupId,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(Groups.TryGetValue(groupId, out var group) ? group : null);

        public Task<IntakeSubmissionGroup?> FindAsync(
            IntakeSourceChannel channel,
            string submissionToken,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(Groups.Values.FirstOrDefault(group =>
                group.Channel == channel && group.SubmissionToken == submissionToken));

        public Task<IntakeSubmissionGroup> GetOrCreateAsync(
            Guid groupId,
            IntakeSourceChannel channel,
            string submissionToken,
            int expectedMemberCount,
            string actor,
            DateTimeOffset receivedAtUtc,
            Guid? parentReceiptId,
            CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public Task<IntakeSubmissionGroupMember> AddMemberAsync(
            Guid groupId,
            int ordinal,
            ReceivedIntake received,
            CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public Task<IReadOnlyList<IntakeSubmissionGroupMember>> ListMembersAsync(
            Guid groupId,
            CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<IntakeSubmissionGroupMember>>(
                Groups.TryGetValue(groupId, out var group) ? group.Members : []);
    }

    internal sealed class FakeTriageQueries : ITriageQueries
    {
        public Dictionary<Guid, TriageSummary> SummariesByOriginReceipt { get; } = [];

        public Dictionary<Guid, TriageDetail> TriageCases { get; } = [];

        public Task<IReadOnlyList<TriageSummary>> ListAsync(
            IReadOnlyCollection<TriageState>? state,
            CancellationToken cancellationToken) =>
            throw new NotSupportedException("Not used by these tests.");

        public Task<int> CountAsync(IReadOnlyCollection<TriageState>? state, CancellationToken cancellationToken) =>
            Task.FromResult(0);

        public Task<TriageRecord?> GetRecordAsync(Guid caseId, CancellationToken cancellationToken) =>
            Task.FromResult(TriageCases.TryGetValue(caseId, out var detail) ? detail.Record : null);

        public int DetailCalls { get; private set; }

        public Task<TriageDetail?> GetAsync(Guid caseId, CancellationToken cancellationToken)
        {
            DetailCalls++;
            return Task.FromResult(TriageCases.TryGetValue(caseId, out var detail) ? detail : null);
        }

        public List<Guid> OriginReads { get; } = [];

        public Task<TriageSummary?> GetByOriginReceiptAsync(
            Guid originReceiptId,
            CancellationToken cancellationToken)
        {
            OriginReads.Add(originReceiptId);
            return Task.FromResult(SummariesByOriginReceipt.TryGetValue(originReceiptId, out var summary)
                ? summary
                : null);
        }
    }

    internal sealed class FakeImageIntakeQueries : IImageIntakeQueries
    {
        public Dictionary<Guid, ImageIntakeDetail> DetailsByOriginReceipt { get; } = [];

        public Task<IReadOnlyList<ImageIntakeSummary>> ListAsync(
            bool? associated,
            ImageInitiatedCaseState? state,
            CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<ImageIntakeSummary>>([]);

        public Task<IReadOnlyDictionary<Guid, IReadOnlyList<ImageIntakeImage>>> ListImagesAsync(
            IReadOnlyCollection<Guid> imageIntakeIds,
            CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyDictionary<Guid, IReadOnlyList<ImageIntakeImage>>>(
                new Dictionary<Guid, IReadOnlyList<ImageIntakeImage>>());

        public HashSet<Guid> ExistingIds { get; } = [];

        public int GetCalls { get; private set; }

        public int ExistsCalls { get; private set; }

        public Task<ImageIntakeDetail?> GetAsync(Guid id, CancellationToken cancellationToken)
        {
            GetCalls++;
            return Task.FromResult<ImageIntakeDetail?>(null);
        }

        public Task<bool> ExistsAsync(Guid id, CancellationToken cancellationToken)
        {
            ExistsCalls++;
            return Task.FromResult(ExistingIds.Contains(id));
        }

        public Task<ImageIntakeDetail?> GetByReferenceAsync(
            string imageIntakeReference,
            CancellationToken cancellationToken) =>
            Task.FromResult<ImageIntakeDetail?>(null);

        public List<Guid> OriginReads { get; } = [];

        public int DetailReads { get; private set; }

        public Task<ImageIntakeDetail?> GetByOriginReceiptAsync(
            Guid intakeReceiptId,
            CancellationToken cancellationToken)
        {
            OriginReads.Add(intakeReceiptId);
            DetailReads++;
            return Task.FromResult(
                DetailsByOriginReceipt.TryGetValue(intakeReceiptId, out var detail) ? detail : null);
        }

        public List<IReadOnlyList<Guid>> OriginSetReads { get; } = [];

        public Task<ImageIntakeOriginRecords> GetByOriginReceiptsAsync(
            IReadOnlyList<Guid> intakeReceiptIds,
            CancellationToken cancellationToken)
        {
            OriginSetReads.Add(intakeReceiptIds);
            var found = intakeReceiptIds.Where(DetailsByOriginReceipt.ContainsKey).ToHashSet();
            return Task.FromResult(new ImageIntakeOriginRecords(
                found,
                intakeReceiptIds.Where(found.Contains).Select(id => DetailsByOriginReceipt[id]).FirstOrDefault()));
        }

        public int RecordReads { get; private set; }

        public Task<ImageIntakeRecord?> GetRecordByOriginReceiptAsync(
            Guid intakeReceiptId,
            CancellationToken cancellationToken)
        {
            RecordReads++;
            return Task.FromResult(
                DetailsByOriginReceipt.TryGetValue(intakeReceiptId, out var detail) ? detail.Record : null);
        }

        public Task<IReadOnlyList<ImageIntakeSummary>> ListForCaseAsync(
            Guid caseId,
            CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<ImageIntakeSummary>>([]);

        public Task<IReadOnlyList<ImageIntakeSummary>> SearchByRegistrationAsync(
            string normalizedVehicleRegistration,
            CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<ImageIntakeSummary>>([]);
    }
}
