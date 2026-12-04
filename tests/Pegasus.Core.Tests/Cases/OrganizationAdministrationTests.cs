using Pegasus.Core.Cases;
using Pegasus.Core.Identity;
using Pegasus.Core.Reports;

namespace Pegasus.Core.Tests.Cases;

public sealed class OrganizationAdministrationTests
{
    private static readonly ActionActor Administrator =
        ActionActor.Staff(Guid.Parse("63f98d69-5368-48b8-b25d-a61ec91f6905"), [StaffRole.Administrator]);

    [Fact]
    public async Task PrincipalCommandsNormalizeCodesAndOptionalChangeReasons()
    {
        var store = new RecordingStore();
        var replace = new ReplacePrincipal(store);
        var principalId = Guid.NewGuid();

        await replace.ExecuteAsync(
            new(
                principalId,
                4,
                " qdos3 ",
                Administrator,
                " replace-principal ",
                " successor required ",
                4),
            default);

        var replacement = Assert.Single(store.PrincipalReplacements);
        Assert.Equal("QDOS3", replacement.SuccessorCode);
        Assert.Equal("successor required", replacement.Reason);
        Assert.Equal(4, replacement.ExpectedContactVersion);
        Assert.Equal("replace-principal", replacement.OperationKey);
    }

    [Fact]
    public async Task NonAdministratorCannotReachMutationOrQueryPorts()
    {
        var actor = ActionActor.Staff(Guid.NewGuid(), [StaffRole.Engineer]);
        var store = new RecordingStore();
        var queries = new RecordingQueries();

        await Assert.ThrowsAsync<StaffAuthorizationException>(() =>
            new ReplacePrincipal(store).ExecuteAsync(
                new(Guid.NewGuid(), 0, "DENIED", actor, "denied-replace", null, 0),
                default));

        await Assert.ThrowsAsync<StaffAuthorizationException>(() =>
            new GetPrincipal(queries).ExecuteAsync(actor, Guid.NewGuid(), default));

        Assert.Empty(store.PrincipalReplacements);
        Assert.Equal(0, queries.GetCalls);
    }

    [Fact]
    public async Task InvalidReplacementVersionFailsBeforePersistenceAndABlankReasonIsOptional()
    {
        var store = new RecordingStore();
        var command = new ReplacePrincipal(store);
        var request = new ReplacePrincipalRequest(
            Guid.NewGuid(),
            -1,
            "NEXT",
            Administrator,
            "replace",
            "reason",
            0);

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(
            () => command.ExecuteAsync(request, default));
        Assert.Empty(store.PrincipalReplacements);

        await command.ExecuteAsync(request with { ExpectedVersion = 0, Reason = " " }, default);
        Assert.Null(Assert.Single(store.PrincipalReplacements).Reason);
    }

    [Fact]
    public void ReplacementPolicyLinksSuccessorWithoutMutatingOriginalIdentity()
    {
        var predecessor = new Principal(
            Guid.NewGuid(),
            Guid.NewGuid(),
            "QDOS",
            Guid.NewGuid(),
            null,
            null,
            true,
            3,
            CaseInspectionMode.PhysicalAddress,
            PrincipalReportSendingRules.Default);
        var successorId = Guid.NewGuid();

        var replacement = OrganizationAdministrationPolicy.PlanPrincipalReplacement(
            predecessor,
            3,
            successorId,
            " next ",
            codeAlreadyExists: false);

        Assert.True(predecessor.IsActive);
        Assert.Null(predecessor.SuccessorId);
        Assert.Equal("QDOS", predecessor.Code);
        Assert.False(replacement.Predecessor.IsActive);
        Assert.Equal(successorId, replacement.Predecessor.SuccessorId);
        Assert.Equal(4, replacement.Predecessor.Version);
        Assert.Equal("NEXT", replacement.Successor.Code);
        Assert.Equal(predecessor.OrganizationId, replacement.Successor.OrganizationId);
        Assert.Equal(predecessor.SequenceLineageId, replacement.Successor.SequenceLineageId);
        Assert.Equal(predecessor.Id, replacement.Successor.PredecessorId);
        Assert.True(replacement.Successor.IsActive);
        Assert.Equal(0, replacement.Successor.Version);
    }

    [Fact]
    public void ASuccessorInheritsItsPredecessorsDefaultFee()
    {
        var predecessor = Principal(version: 3) with { DefaultFee = 210.00m };

        var replacement = OrganizationAdministrationPolicy.PlanPrincipalReplacement(
            predecessor,
            3,
            Guid.NewGuid(),
            "NEXT",
            codeAlreadyExists: false);

        Assert.Equal(210.00m, replacement.Successor.DefaultFee);
    }

    /// <summary>A successor code starts on the predecessor's Send from and Report images.</summary>
    [Fact]
    public void ASuccessorInheritsItsPredecessorsSendFromAndReportImages()
    {
        var predecessor = Principal(version: 3) with
        {
            SendFromMailbox = "engineers@collisionengineers.co.uk",
            ReportImages = false
        };

        var replacement = OrganizationAdministrationPolicy.PlanPrincipalReplacement(
            predecessor,
            3,
            Guid.NewGuid(),
            "NEXT",
            codeAlreadyExists: false);

        Assert.Equal("engineers@collisionengineers.co.uk", replacement.Successor.SendFromMailbox);
        Assert.False(replacement.Successor.ReportImages);
        Assert.False(replacement.Predecessor.ReportImages);
    }

    /// <summary>A successor code prints the fee note VAT number its predecessor did.</summary>
    [Fact]
    public void ASuccessorInheritsItsPredecessorsFeeNoteVatNumber()
    {
        var predecessor = Principal(version: 3) with { FeeNoteVatNumber = "GB 123 4567 89" };

        var replacement = OrganizationAdministrationPolicy.PlanPrincipalReplacement(
            predecessor,
            3,
            Guid.NewGuid(),
            "NEXT",
            codeAlreadyExists: false);

        Assert.Equal("GB 123 4567 89", replacement.Successor.FeeNoteVatNumber);
        Assert.Equal("GB 123 4567 89", replacement.Predecessor.FeeNoteVatNumber);
    }

    /// <summary>
    /// The fee note VAT number is saved with the report settings, kept as
    /// typed, and moves the version only when it changes. An empty box and
    /// the standard number are both the standard number.
    /// </summary>
    [Fact]
    public void TheFeeNoteVatNumberChangesWithTheReportSettings()
    {
        var current = Principal(version: 3);
        Assert.Null(current.FeeNoteVatNumber);

        var updated = OrganizationAdministrationPolicy.PlanPrincipalReportSettingsUpdate(
            current,
            expectedVersion: 3,
            reportImages: true,
            reportNames: null,
            feeNoteVatNumber: "  GB 123 4567 89 ");

        Assert.Equal("GB 123 4567 89", updated.FeeNoteVatNumber);
        Assert.Equal(current.DefaultFee, updated.DefaultFee);
        Assert.Equal(4, updated.Version);
        Assert.Equal(4, OrganizationAdministrationPolicy.PlanPrincipalReportSettingsUpdate(
            updated,
            expectedVersion: 4,
            reportImages: true,
            reportNames: null,
            feeNoteVatNumber: "GB 123 4567 89").Version);

        var cleared = OrganizationAdministrationPolicy.PlanPrincipalReportSettingsUpdate(
            updated,
            expectedVersion: 4,
            reportImages: true,
            reportNames: null,
            feeNoteVatNumber: "   ");
        Assert.Null(cleared.FeeNoteVatNumber);
        Assert.Equal(5, cleared.Version);

        var standard = OrganizationAdministrationPolicy.PlanPrincipalReportSettingsUpdate(
            current,
            expectedVersion: 3,
            reportImages: true,
            reportNames: null,
            feeNoteVatNumber: AssessmentReportContract.VatNumber);
        Assert.Null(standard.FeeNoteVatNumber);
        Assert.Equal(3, standard.Version);
    }

    /// <summary>At most 20 characters, so the fee note's footer stays one line.</summary>
    [Fact]
    public void AFeeNoteVatNumberOverTwentyCharactersIsRefused()
    {
        var longest = new string('7', AssessmentReportContract.MaximumVatNumberLength);
        Assert.Equal(20, longest.Length);
        Assert.Equal(longest, AssessmentReportContract.NormalizeVatNumber(longest));

        Assert.Throws<ArgumentException>(() =>
            OrganizationAdministrationPolicy.PlanPrincipalReportSettingsUpdate(
                Principal(version: 3),
                expectedVersion: 3,
                reportImages: true,
                reportNames: null,
                feeNoteVatNumber: longest + "7"));
    }

    /// <summary>
    /// A successor code keeps the Audit workflow its
    /// predecessor's Audits took, and its own invoice with what it prints.
    /// </summary>
    [Fact]
    public void ASuccessorInheritsItsPredecessorsAuditWorkflowAndInvoice()
    {
        var predecessor = Principal(version: 3) with
        {
            AuditWorkflow = AuditWorkflowKind.GarageAuthorisationAndInvoice,
            PrincipalInvoice = PrincipalInvoiceKind.UlaInvoice,
            InvoiceVatNumber = "GB 123 4567 89",
            InvoicePaymentTerms = "30 days"
        };

        var replacement = OrganizationAdministrationPolicy.PlanPrincipalReplacement(
            predecessor,
            3,
            Guid.NewGuid(),
            "NEXT",
            codeAlreadyExists: false);

        Assert.Equal(AuditWorkflowKind.GarageAuthorisationAndInvoice, replacement.Successor.AuditWorkflow);
        Assert.Equal(PrincipalInvoiceKind.UlaInvoice, replacement.Successor.PrincipalInvoice);
        Assert.Equal("GB 123 4567 89", replacement.Successor.InvoiceVatNumber);
        Assert.Equal("30 days", replacement.Successor.InvoicePaymentTerms);
    }

    /// <summary>
    /// The Audit workflow and the Principal's own invoice, with its VAT number
    /// and payment terms, are saved with the report settings and move the
    /// version only when one of them changes.
    /// </summary>
    [Fact]
    public void TheAuditWorkflowAndTheInvoiceChangeWithTheReportSettings()
    {
        var current = Principal(version: 3);
        Assert.Equal(AuditWorkflowKind.OriginalEngineerReport, current.AuditWorkflow);
        Assert.Equal(PrincipalInvoiceKind.None, current.PrincipalInvoice);

        var updated = OrganizationAdministrationPolicy.PlanPrincipalReportSettingsUpdate(
            current,
            expectedVersion: 3,
            reportImages: true,
            reportNames: null,
            auditWorkflow: AuditWorkflowKind.GarageAuthorisationAndInvoice,
            principalInvoice: PrincipalInvoiceKind.UlaInvoice,
            invoiceVatNumber: "  GB 123 4567 89 ",
            invoicePaymentTerms: " 30 days ");

        Assert.Equal(AuditWorkflowKind.GarageAuthorisationAndInvoice, updated.AuditWorkflow);
        Assert.Equal(PrincipalInvoiceKind.UlaInvoice, updated.PrincipalInvoice);
        Assert.Equal("GB 123 4567 89", updated.InvoiceVatNumber);
        Assert.Equal("30 days", updated.InvoicePaymentTerms);
        Assert.Equal(4, updated.Version);

        var unchanged = OrganizationAdministrationPolicy.PlanPrincipalReportSettingsUpdate(
            updated,
            expectedVersion: 4,
            reportImages: true,
            reportNames: null,
            auditWorkflow: AuditWorkflowKind.GarageAuthorisationAndInvoice,
            principalInvoice: PrincipalInvoiceKind.UlaInvoice,
            invoiceVatNumber: "GB 123 4567 89",
            invoicePaymentTerms: "30 days");
        Assert.Equal(4, unchanged.Version);

        var cleared = OrganizationAdministrationPolicy.PlanPrincipalReportSettingsUpdate(
            updated,
            expectedVersion: 4,
            reportImages: true,
            reportNames: null,
            auditWorkflow: AuditWorkflowKind.GarageAuthorisationAndInvoice,
            principalInvoice: PrincipalInvoiceKind.UlaInvoice,
            invoiceVatNumber: "   ",
            invoicePaymentTerms: null);
        Assert.Null(cleared.InvoiceVatNumber);
        Assert.Null(cleared.InvoicePaymentTerms);
        Assert.Equal(5, cleared.Version);
    }

    /// <summary>The Invoice VAT number has at most 20 characters and the payment terms 100.</summary>
    [Fact]
    public void AnInvoiceVatNumberOrPaymentTermsOverTheirLengthIsRefused()
    {
        Assert.Throws<ArgumentException>(() =>
            OrganizationAdministrationPolicy.PlanPrincipalReportSettingsUpdate(
                Principal(version: 3),
                expectedVersion: 3,
                reportImages: true,
                reportNames: null,
                invoiceVatNumber: new string('7', PrincipalInvoicePolicy.MaximumVatNumberLength + 1)));
        Assert.Throws<ArgumentException>(() =>
            OrganizationAdministrationPolicy.PlanPrincipalReportSettingsUpdate(
                Principal(version: 3),
                expectedVersion: 3,
                reportImages: true,
                reportNames: null,
                invoicePaymentTerms: new string('t', PrincipalInvoicePolicy.MaximumPaymentTermsLength + 1)));
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            OrganizationAdministrationPolicy.PlanPrincipalReportSettingsUpdate(
                Principal(version: 3),
                expectedVersion: 3,
                reportImages: true,
                reportNames: null,
                auditWorkflow: (AuditWorkflowKind)99));
    }

    /// <summary>
    /// Report images is saved with the report settings and moves the version
    /// only when it changes; the default fee is the contact's Save's.
    /// </summary>
    [Fact]
    public void ReportImagesChangesWithTheReportSettings()
    {
        var current = Principal(version: 3);
        Assert.True(current.ReportImages);

        var updated = OrganizationAdministrationPolicy.PlanPrincipalReportSettingsUpdate(
            current,
            expectedVersion: 3,
            reportImages: false,
            reportNames: null);

        Assert.False(updated.ReportImages);
        Assert.Equal(current.DefaultFee, updated.DefaultFee);
        Assert.Equal(4, updated.Version);
        Assert.Equal(4, OrganizationAdministrationPolicy.PlanPrincipalReportSettingsUpdate(
            updated,
            expectedVersion: 4,
            reportImages: false,
            reportNames: null).Version);
    }

    /// <summary>
    /// The report names are saved with the report settings, normalized, and
    /// move the version only when they change.
    /// </summary>
    [Fact]
    public void TheReportNamesChangeWithTheReportSettings()
    {
        var current = Principal(version: 3);

        var updated = OrganizationAdministrationPolicy.PlanPrincipalReportSettingsUpdate(
            current,
            expectedVersion: 3,
            reportImages: true,
            reportNames: new(null, null, " {REG}_{CASE REF}_AUDIT ", ""));

        Assert.Equal(new Pegasus.Core.Reports.PrincipalReportNames(null, null, "{REG}_{CASE REF}_AUDIT", null), updated.ReportNames);
        Assert.Equal(4, updated.Version);
        Assert.Equal(4, OrganizationAdministrationPolicy.PlanPrincipalReportSettingsUpdate(
            updated,
            expectedVersion: 4,
            reportImages: true,
            reportNames: updated.ReportNames).Version);
        Assert.Throws<Pegasus.Core.Reports.ReportNamesException>(() =>
            OrganizationAdministrationPolicy.PlanPrincipalReportSettingsUpdate(
                updated,
                expectedVersion: 4,
                reportImages: true,
                reportNames: new("{ref}", null, null, null)));
    }

    [Fact]
    public void TheReportSettingsRequestCarriesReportImagesThroughNormalize()
    {
        var request = new UpdatePrincipalReportSettingsRequest(
            Guid.NewGuid(), 1, Administrator, " settings-op ", null, false, 1);

        var normalized = OrganizationAdministrationPolicy.Normalize(request);

        Assert.False(normalized.ReportImages);
        Assert.Equal("settings-op", normalized.OperationKey);
    }

    [Fact]
    public void ASuccessorInheritsItsPredecessorsReportSendingRules()
    {
        var predecessor = Principal(version: 3) with { ReportSending = SendingRules("one@example.com") };

        var replacement = OrganizationAdministrationPolicy.PlanPrincipalReplacement(
            predecessor,
            3,
            Guid.NewGuid(),
            "NEXT",
            codeAlreadyExists: false);

        Assert.Equal(SendingRules("one@example.com"), replacement.Successor.ReportSending);
        Assert.Equal(SendingRules("one@example.com"), replacement.Predecessor.ReportSending);
    }

    [Fact]
    public void TheReportSendingRulesChangeInPlaceAndMoveTheVersionOnlyWhenChanged()
    {
        var current = Principal(version: 3);

        var set = OrganizationAdministrationPolicy.PlanPrincipalReportSendingUpdate(
            current, 3, SendingRules("one@example.com"));
        Assert.Equal(SendingRules("one@example.com"), set.ReportSending);
        Assert.Equal(4, set.Version);
        Assert.Equal(current.Code, set.Code);
        Assert.Equal(current.DefaultFee, set.DefaultFee);

        var unchanged = OrganizationAdministrationPolicy.PlanPrincipalReportSendingUpdate(
            set, 4, SendingRules("ONE@example.com"));
        Assert.Equal(4, unchanged.Version);

        var changed = OrganizationAdministrationPolicy.PlanPrincipalReportSendingUpdate(
            set, 4, SendingRules("two@example.com"));
        Assert.Equal(5, changed.Version);
    }

    [Fact]
    public void TheReportSendingRulesAreNormalizedBeforeTheyAreKept()
    {
        var updated = OrganizationAdministrationPolicy.PlanPrincipalReportSendingUpdate(
            Principal(version: 3),
            3,
            new PrincipalReportSendingRules(
                [new(ReportSendingActionKind.Cc, [" one@example.com ", "", "ONE@example.com"])],
                []));

        Assert.Equal("one@example.com", Assert.Single(Assert.Single(updated.ReportSending.EveryCase).Addresses!));
    }

    [Fact]
    public void TheReportSendingRulesRefuseAStaleVersionAndADisabledPrincipal()
    {
        Assert.Equal(
            OrganizationAdministrationError.StaleVersion,
            Assert.Throws<OrganizationAdministrationException>(() =>
                OrganizationAdministrationPolicy.PlanPrincipalReportSendingUpdate(
                    Principal(version: 4), 3, SendingRules("one@example.com"))).Error);
        Assert.Equal(
            OrganizationAdministrationError.PrincipalInactive,
            Assert.Throws<OrganizationAdministrationException>(() =>
                OrganizationAdministrationPolicy.PlanPrincipalReportSendingUpdate(
                    Principal(version: 3) with { IsActive = false }, 3, SendingRules("one@example.com"))).Error);
    }

    [Fact]
    public void TheReportSendingRulesRefuseWhatNormalizeRefuses()
    {
        var error = Assert.Throws<ReportSendingRulesException>(() =>
            OrganizationAdministrationPolicy.PlanPrincipalReportSendingUpdate(
                Principal(version: 3), 3, SendingRules("not an address")));

        Assert.Equal(ReportSendingRulesRule.InvalidAddress, error.Rule);
    }

    [Fact]
    public async Task UpdatePrincipalReportSendingNormalizesBeforeCallingPersistence()
    {
        var store = new RecordingStore();
        var command = new UpdatePrincipalReportSending(store);

        await command.ExecuteAsync(
            new(Guid.NewGuid(), 2, Administrator, " sending-op ", SendingRules(" one@example.com "), 5),
            default);

        var request = Assert.Single(store.ReportSendingUpdates);
        Assert.Equal("sending-op", request.OperationKey);
        Assert.Equal("one@example.com", Assert.Single(Assert.Single(request.Rules.EveryCase).Addresses!));
        Assert.Equal(5, request.ExpectedContactVersion);
    }

    [Fact]
    public async Task UpdatePrincipalReportSendingRefusesBeforePersistence()
    {
        var store = new RecordingStore();
        var command = new UpdatePrincipalReportSending(store);

        await Assert.ThrowsAsync<StaffAuthorizationException>(() => command.ExecuteAsync(
            new(Guid.NewGuid(), 0, ActionActor.Staff(Guid.NewGuid(), [StaffRole.Engineer]), "denied", SendingRules("one@example.com"), 0),
            default));
        await Assert.ThrowsAsync<ReportSendingRulesException>(() => command.ExecuteAsync(
            new(Guid.NewGuid(), 0, Administrator, "invalid", SendingRules("not an address"), 0),
            default));

        Assert.Empty(store.ReportSendingUpdates);
    }

    /// <summary>
    /// EXT-04. The report settings change in place and nothing else does — the
    /// code, the organization and the lineage are what a replacement is for.
    /// </summary>
    [Fact]
    public void ReportSettingsChangeInPlaceAndMoveTheVersion()
    {
        var current = Principal(version: 3);

        var updated = OrganizationAdministrationPolicy.PlanPrincipalReportSettingsUpdate(
            current,
            expectedVersion: 3,
            reportImages: false,
            reportNames: null);

        Assert.False(updated.ReportImages);
        Assert.Equal(4, updated.Version);
        Assert.Equal(current.Id, updated.Id);
        Assert.Equal(current.Code, updated.Code);
        Assert.Equal(current.OrganizationId, updated.OrganizationId);
        Assert.Equal(current.SequenceLineageId, updated.SequenceLineageId);
    }

    /// <summary>
    /// Saving the settings unchanged is not a change, so it does not move the
    /// version and cannot invalidate another administrator's open form.
    /// </summary>
    [Fact]
    public void SavingUnchangedReportSettingsLeavesTheVersionAlone()
    {
        var current = Principal(version: 3);

        var updated = OrganizationAdministrationPolicy.PlanPrincipalReportSettingsUpdate(
            current,
            expectedVersion: 3,
            reportImages: true,
            reportNames: null);

        Assert.Equal(3, updated.Version);
    }

    /// <summary>
    /// A code outside the principal code rule is refused against the
    /// field the caller names, so the page can say which rule it failed.
    /// </summary>
    [Fact]
    public void APrincipalCodeRefusalNamesTheCallersField()
    {
        Assert.Equal("ACME2", OrganizationAdministrationPolicy.NormalizePrincipalCode(" acme2 ", "SuccessorCode"));
        var error = Assert.Throws<ArgumentException>(() =>
            OrganizationAdministrationPolicy.NormalizePrincipalCode("ACME-2", "SuccessorCode"));
        Assert.Equal("SuccessorCode", error.ParamName);
    }

    /// <summary>
    /// #1552: the contact's Save is the one writer of Notes on every Case, so a
    /// report settings change keeps the notes the Principal has.
    /// </summary>
    [Fact]
    public void ReportSettingsKeepTheNotesOnEveryCase()
    {
        var current = Principal(version: 3) with { NotesOnEveryCase = "Always copy the fleet manager." };

        var updated = OrganizationAdministrationPolicy.PlanPrincipalReportSettingsUpdate(
            current,
            expectedVersion: 3,
            reportImages: false,
            reportNames: null);

        Assert.Equal("Always copy the fleet manager.", updated.NotesOnEveryCase);
        Assert.Equal(4, updated.Version);
    }

    [Fact]
    public void ReportSettingsRefuseAStaleVersion()
    {
        var error = Assert.Throws<OrganizationAdministrationException>(() =>
            OrganizationAdministrationPolicy.PlanPrincipalReportSettingsUpdate(
                Principal(version: 4),
                expectedVersion: 3,
                reportImages: true,
                reportNames: null));

        Assert.Equal(OrganizationAdministrationError.StaleVersion, error.Error);
    }

    /// <summary>
    /// A replaced principal keeps its settings as a record of what it did.
    /// Its successor is the one that decides what happens next.
    /// </summary>
    [Fact]
    public void ADisabledPrincipalsReportSettingsCannotBeChanged()
    {
        var error = Assert.Throws<OrganizationAdministrationException>(() =>
            OrganizationAdministrationPolicy.PlanPrincipalReportSettingsUpdate(
                Principal(version: 3) with { IsActive = false },
                expectedVersion: 3,
                reportImages: true,
                reportNames: null));

        Assert.Equal(OrganizationAdministrationError.PrincipalInactive, error.Error);
    }

    private static PrincipalReportSendingRules SendingRules(string sendTo) =>
        new([new(ReportSendingActionKind.SendTo, [sendTo])], []);

    private static Principal Principal(long version) => new(
        Guid.NewGuid(),
        Guid.NewGuid(),
        "QDOS",
        Guid.NewGuid(),
        null,
        null,
        true,
        version,
        CaseInspectionMode.PhysicalAddress,
        PrincipalReportSendingRules.Default);

    private sealed class RecordingStore : IOrganizationAdministrationStore
    {
        public List<ReplacePrincipalRequest> PrincipalReplacements { get; } = [];
        public List<UpdatePrincipalReportSettingsRequest> ReportSettingsUpdates { get; } = [];

        public Task<Principal> UpdatePrincipalReportSettingsAsync(
            UpdatePrincipalReportSettingsRequest request,
            CancellationToken cancellationToken)
        {
            ReportSettingsUpdates.Add(request);
            return Task.FromResult(new Principal(
                request.PrincipalId,
                Guid.NewGuid(),
                "QDOS",
                Guid.NewGuid(),
                null,
                null,
                true,
                request.ExpectedVersion + 1,
                CaseInspectionMode.PhysicalAddress,
                PrincipalReportSendingRules.Default,
                ReportImages: request.ReportImages));
        }

        public List<UpdatePrincipalReportSendingRequest> ReportSendingUpdates { get; } = [];

        public Task<Principal> UpdatePrincipalReportSendingAsync(
            UpdatePrincipalReportSendingRequest request,
            CancellationToken cancellationToken)
        {
            ReportSendingUpdates.Add(request);
            return Task.FromResult(new Principal(
                request.PrincipalId,
                Guid.NewGuid(),
                "QDOS",
                Guid.NewGuid(),
                null,
                null,
                true,
                request.ExpectedVersion + 1,
                CaseInspectionMode.PhysicalAddress,
                request.Rules));
        }

        public List<UpdatePrincipalWorkflowRequest> WorkflowUpdates { get; } = [];

        public Task<Principal> UpdatePrincipalWorkflowAsync(
            UpdatePrincipalWorkflowRequest request,
            CancellationToken cancellationToken)
        {
            WorkflowUpdates.Add(request);
            return Task.FromResult(new Principal(
                request.PrincipalId,
                Guid.NewGuid(),
                "QDOS",
                Guid.NewGuid(),
                null,
                null,
                true,
                request.ExpectedVersion + 1,
                Workflow: request.Workflow));
        }

        public Task<Principal> ReplacePrincipalAsync(
            ReplacePrincipalRequest request,
            CancellationToken cancellationToken)
        {
            PrincipalReplacements.Add(request);
            return Task.FromResult(new Principal(
                Guid.NewGuid(),
                Guid.NewGuid(),
                request.SuccessorCode,
                Guid.NewGuid(),
                request.PrincipalId,
                null,
                true,
                0,
                CaseInspectionMode.PhysicalAddress,
                PrincipalReportSendingRules.Default));
        }
    }

    private sealed class RecordingQueries : IOrganizationAdministrationQueries
    {
        public int GetCalls { get; private set; }

        public Task<PrincipalAdministrationDetails?> GetPrincipalAsync(
            Guid principalId, CancellationToken cancellationToken)
        {
            GetCalls++;
            return Task.FromResult<PrincipalAdministrationDetails?>(null);
        }
    }
}
