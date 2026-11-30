using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Pegasus.Core.Address;
using Pegasus.Core.Cases;
using Pegasus.Core.Identity;
using Pegasus.Core.ImageIntake;
using Pegasus.Core.Intake;
using Pegasus.Web.Presentation;

namespace Pegasus.Web.Pages.Cases;

/// <summary>
/// Where a received file becomes a case.
/// </summary>
/// <remarks>
/// The manual route used to be a form at the bottom of the received-item
/// screen, reached by finding the row in a list, and it refused anything but
/// an item that needed sorting. An upload now lands here directly with what
/// extraction found already in the boxes, and this is the only place in the
/// application that begins a staff allocation through <see cref="IAllocateIntake"/>.
///
/// <para><strong>One button.</strong> Creating a case takes up to three writes
/// — the corrected draft, the inspection address, and the acceptance itself.
/// They are sequenced here, on one submit, because
/// the operator's action is a single one: check the detail, create the case.
/// Three separate forms each demanding their own reason is the narration the
/// operator notes forbid.</para>
///
/// <para><strong>The version chain.</strong> Each write bumps the receipt
/// version, and each step takes the version the <em>previous step returned</em>
/// — never a re-read. Re-reading would reintroduce exactly the race the
/// acceptance replay guard exists to prevent: a version fetched after the fact
/// is not the version the operator reviewed.</para>
///
/// <para><strong>Replay.</strong> Every operation key derives from one
/// page-level operation id carried in a hidden field, so a double submit or a
/// retry after a mid-sequence failure replays the steps that already committed
/// instead of duplicating them. <see cref="ExpectedReceiptVersion"/> is
/// deliberately <em>not</em> advanced when a later step fails: the correction's
/// replay fingerprint includes the version it expected, so changing it would
/// turn a resumed submit into a conflict.</para>
/// </remarks>
[Authorize(
    Roles = StaffRoleNames.Administrator + "," + StaffRoleNames.Engineer + "," + StaffRoleNames.User)]
// The direct form's Files panel posts the same batch the Upload sheet does
// (R596), so it takes the same request limits.
[RequestSizeLimit(IntakeEnvelopeLimits.MaximumBatchContentLength)]
[RequestFormLimits(
    BufferBody = true,
    BufferBodyLengthLimit = IntakeEnvelopeLimits.MaximumBatchContentLength,
    MultipartBodyLengthLimit = IntakeEnvelopeLimits.MaximumBatchContentLength,
    MemoryBufferThreshold = 64 * 1024)]
public sealed partial class CreateModel(
    IGetIntake getIntake,
    ResolveIntake resolveIntake,
    IAllocateIntake allocateIntake,
    IntakeCaseCreation caseCreation,
    IInspectionAddressResolutionStore addressResolutionStore,
    IPrincipalInspectionModeStore principalInspectionModeStore,
    ICreateManualCase createManualCase,
    IContactDirectoryQueries contacts,
    IImageIntakeQueries principalQueries,
    IGroupedIntakeSubmission groupedSubmission,
    TimeProvider timeProvider,
    ILogger<CreateModel> logger,
    GetRetainedMail? getRetainedMail = null) : StaffPageModel
{
    /// <summary>The Inbox message the file came in, when it came by e-mail (Open message).</summary>
    public Guid? SourceMessageId { get; private set; }

    /// <summary>Open file: the retained original through the kept source route, never a receipt page.</summary>
    public string OpenFileHref => $"/Received/{Receipt.Id:D}/Source";

    /// <summary>A refused acceptance lands back here with its reason.</summary>
    [TempData(Key = "CreateCaseError")]
    public string? CreateError { get; set; }

    /// <summary>
    /// How the inspection address on this screen is being settled.
    /// </summary>
    /// <remarks>
    /// The choice is always explicit. EXT-18 prohibits inferring an address,
    /// and a screen that silently preferred one source over another would be
    /// inferring on the operator's behalf.
    /// </remarks>
    public enum AddressChoiceKind
    {
        UseFoundAddress,
        UseEnteredAddress
    }

    public IntakeReceipt Receipt { get; private set; } = null!;

    public InspectionAddressResolutionSnapshot AddressResolution { get; private set; } = null!;

    public bool PrincipalIsImageBased { get; private set; }

    public IReadOnlyList<ContactChoice> ClaimSourceChoices { get; private set; } = [];

    /// <summary>
    /// The active Principals' codes, the principal code box's completions; the
    /// Private customer record is reached by its tick instead (R602).
    /// </summary>
    public IReadOnlyList<string> PrincipalCodes { get; private set; } = [];

    [BindProperty]
    public bool IsManual { get; set; }

    /// <summary>The files chosen in the direct form's Files panel (R596).</summary>
    [BindProperty]
    public IFormFile[] Upload { get; set; } = [];

    /// <summary>
    /// The upload receipt for those files, rendered with the form beside
    /// <see cref="OperationId"/>: a re-post replays the Case and is the same
    /// upload, so it neither allocates nor stores twice.
    /// </summary>
    [BindProperty]
    public string? ExternalReceiptToken { get; set; }

    /// <summary>
    /// Set when the item cannot become a case at all, so the page states why
    /// instead of offering a button that would fail.
    /// </summary>
    public string? RefusalMessage { get; private set; }

    private Guid? StandaloneAuditEvidenceId { get; set; }

    [BindProperty]
    public Guid ReceiptId { get; set; }

    // Bound as nullable strings deliberately. Under nullable reference types a
    // non-nullable bound string is implicitly required, and these fields are
    // legitimately empty: there is no fingerprint when nothing was extracted,
    // and no Audit reason unless the case is an Audit. Their real rules are
    // stated below, in the operator's words, rather than by the binder.
    [BindProperty]
    public string? OperationId { get; set; }

    [BindProperty]
    public long ExpectedReceiptVersion { get; set; }

    [BindProperty]
    public string? AddressSuggestionFingerprint { get; set; }

    // This is rendered once with the page operation.  On a retry the address
    // snapshot is correctly settled by that operation, but we still have to
    // replay its request to recover the receipt version acceptance originally
    // used.  Recomputing from the latest snapshot would skip that write.
    [BindProperty]
    public bool RequiresAddressResolution { get; set; }

    [BindProperty]
    public string? PrincipalCode { get; set; }

    /// <summary>
    /// A one-off Case for a private customer: it names no Principal, belongs
    /// to the standing Private customer record and is referenced by its
    /// registration (operator, 31 October 2026; R574).
    /// </summary>
    [BindProperty]
    public bool IsPrivateCustomer { get; set; }

    /// <summary>The private customer's address, the report's addressee (R576).</summary>
    [BindProperty]
    public string? ClaimantAddress { get; set; }

    [BindProperty]
    public Guid? ClaimSourceId { get; set; }

    [BindProperty]
    public CaseType CaseType { get; set; } = CaseType.Inspection;

    [BindProperty]
    public string? SuggestedPrincipalCode { get; set; }

    [BindProperty]
    public string? ClaimantName { get; set; }

    [BindProperty]
    public string? ClaimNumber { get; set; }

    [BindProperty]
    public string? VehicleRegistration { get; set; }

    [BindProperty]
    public string? VehicleMake { get; set; }

    [BindProperty]
    public string? VehicleModel { get; set; }

    [BindProperty]
    public long? VehicleMileage { get; set; }

    [BindProperty]
    public string? VehicleMileageUnit { get; set; }

    [BindProperty]
    public string? AccidentCircumstances { get; set; }

    [BindProperty]
    public DateOnly? DateOfIncident { get; set; }

    [BindProperty]
    public DateOnly? InspectionDate { get; set; }

    [BindProperty]
    public AddressChoiceKind AddressChoice { get; set; } = AddressChoiceKind.UseFoundAddress;

    [BindProperty]
    public string? InspectionAddress { get; set; }

    /// <summary>
    /// The address extraction proposed, when it proposed exactly one.
    /// </summary>
    public InspectionAddressSuggestion? AddressSuggestion =>
        AddressResolution.Evaluation.Suggestion;

    /// <summary>
    /// Whether a person has already settled the address on an earlier attempt,
    /// in which case this screen shows it and does not ask again.
    /// </summary>
    public bool AddressAlreadySettled =>
        InspectionAddressResolutionPolicy.IsSettled(AddressResolution.State);

    /// <summary>
    /// Whether the operator is asked for an address at all.
    /// </summary>
    public bool AsksForAddress => !InspectionAddressResolutionPolicy.SatisfiesCaseCreation(
        AddressResolution.State,
        PrincipalIsImageBased);

    public InstructionDraftFieldsView DraftFields => new(
        new(
            SuggestedPrincipalCode,
            ClaimantName,
            ClaimNumber,
            VehicleRegistration,
            VehicleMake,
            VehicleModel,
            VehicleMileage,
            AccidentCircumstances,
            DateOfIncident,
            EffectiveInspectionAddress(),
            InspectionDate),
        Receipt.Fields,
        IncludePrincipalCode: false,
        IncludeInspectionAddress: false);

    /// <summary>
    /// The resolution state in words. The persisted enum name is not an
    /// operator label and never reaches the screen.
    /// </summary>
    public static string AddressStateLabel(InspectionAddressResolutionState state) => state switch
    {
        InspectionAddressResolutionState.Unresolved => "Not found",
        InspectionAddressResolutionState.Suggested => "Found in the document",
        InspectionAddressResolutionState.Accepted => "Confirmed",
        InspectionAddressResolutionState.Corrected => "Corrected by staff",
        InspectionAddressResolutionState.Supplied => "Entered by staff",
        _ => throw new InvalidOperationException(
            $"Unknown inspection-address resolution state '{(int)state}'.")
    };

    public async Task<IActionResult> OnGetAsync(
        Guid receiptId,
        CancellationToken cancellationToken = default)
    {
        // New case and Ctrl+N are a distinct staff path. They allocate a Case with
        // entered facts and no fictional received item or source document.
        if (receiptId == Guid.Empty)
        {
            if (!TryGetActor(out var actor))
            {
                return Forbid();
            }
            IsManual = true;
            OperationId = NewOperationKey();
            ExternalReceiptToken = NewOperationKey();
            CaseType = CaseType.Inspection;
            await PopulateManualChoicesAsync(actor, cancellationToken);
            return Page();
        }

        var loadResult = await LoadAsync(receiptId, cancellationToken);
        if (loadResult is not null)
        {
            return loadResult;
        }

        // A reference is allocated once and never reused, so an item that
        // already has a case is shown its case rather than a form that would
        // try to make a second one.
        if ((Receipt.AcceptedCaseId ?? Receipt.CurrentCaseId) is { } existingCaseId)
        {
            TempData["CaseDetailsStatus"] = "This item already has a case.";
            return RedirectToPage("/Cases/Details", new { id = existingCaseId });
        }

        RefusalMessage = DescribeRefusal();
        var draft = Receipt.InstructionDraft;
        SuggestedPrincipalCode = draft?.SuggestedPrincipalCode;
        // With no draft the item's accepted mail route still names its
        // Principal (R966), so the field opens filled as a draft fills it.
        PrincipalCode = draft?.SuggestedPrincipalCode
            ?? EstablishedIntakePrincipal.CodeFor(Receipt)
            ?? string.Empty;
        ClaimantName = draft?.ClaimantName;
        ClaimNumber = draft?.ClaimNumber;
        VehicleRegistration = draft?.VehicleRegistration;
        VehicleMake = draft?.VehicleMake;
        VehicleModel = draft?.VehicleModel;
        VehicleMileage = draft?.VehicleMileage;
        AccidentCircumstances = draft?.AccidentCircumstances;
        DateOfIncident = draft?.DateOfIncident;
        InspectionDate = draft?.InspectionDate;
        CaseType = Receipt.MailClassificationDecision?.CaseType ?? CaseType.Inspection;
        AddressChoice = AddressSuggestion is null
            ? AddressChoiceKind.UseEnteredAddress
            : AddressChoiceKind.UseFoundAddress;
        InspectionAddress = AddressSuggestion is null
            ? draft?.InspectionAddress ?? string.Empty
            : string.Empty;
        ReceiptId = Receipt.Id;
        OperationId = NewOperationKey();
        ExpectedReceiptVersion = Receipt.Version;
        AddressSuggestionFingerprint = AddressSuggestion?.Fingerprint ?? string.Empty;
        RequiresAddressResolution = AsksForAddress;
        return Page();
    }

    public async Task<IActionResult> OnPostCreateAsync(CancellationToken cancellationToken = default)
    {
        if (IsManual)
        {
            return await OnPostCreateManualAsync(cancellationToken);
        }

        var loadResult = await LoadAsync(ReceiptId, cancellationToken);
        if (loadResult is not null)
        {
            return loadResult;
        }

        RefusalMessage = DescribeRefusal();
        if (RefusalMessage is not null)
        {
            return Page();
        }

        if (!TryGetActor(out var actor))
        {
            return Forbid();
        }

        // Everything is checked before anything is written. A correction that
        // lands and is then refused by the acceptance gate leaves the item
        // blocked with no warning, which is precisely the trap this screen
        // exists to close.
        var postedDraft = ValidateAndBuildDraft();
        if (!Guid.TryParseExact(OperationId, "N", out var operationId))
        {
            ModelState.AddModelError(
                string.Empty,
                "This request is no longer valid. Reload the page and try again.");
        }
        if (ExpectedReceiptVersion < 0)
        {
            ModelState.AddModelError(
                string.Empty,
                "The reviewed details are missing. Reload the page and try again.");
        }
        if (!RequiresAddressResolution && AsksForAddress)
        {
            ModelState.AddModelError(
                string.Empty,
                "The inspection address still needs a staff decision. Reload the page and try again.");
        }
        if (!ModelState.IsValid)
        {
            return Page();
        }

        // Creation provenance is derived from the reviewed receipt. It is not
        // a staff reason field: the action itself is the attributable event.
        var reason = "Case created from reviewed intake.";
        var principalCode = PrincipalCode!;
        var completeness = new CaseCompleteness(
            InstructionComplete: true,
            ImagesComplete: IntakeCaseCreation.ImagesComplete(Receipt));

        var allocationStarted = false;
        var receiptReloaded = false;
        try
        {
            // 1. The corrected draft. Always run, never skipped on a
            //    "nothing changed" test: one code path, a decision normalised
            //    by Core's own completeness rule, and an honest record that a
            //    person keyed or confirmed these values.
            _ = await resolveIntake.ExecuteAsync(
                new(
                    Receipt.Id,
                    ExpectedReceiptVersion,
                    actor,
                    $"case-create-draft:{operationId:N}",
                    reason,
                    IntakeResolutionKind.CorrectDraft,
                    postedDraft),
                cancellationToken);
            // A correction replay returns the current receipt snapshot, which
            // can include later steps in this same page operation. The next
            // command must nevertheless retain the version chain the staff
            // reviewed: one correction advances that rendered version once.
            var version = ExpectedReceiptVersion + 1;

            // 2. The inspection address, where a person still has to settle it.
            if (RequiresAddressResolution)
            {
                var isSupplying = AddressSuggestion is null;
                await addressResolutionStore.ResolveAsync(
                    new(
                        Receipt.Id,
                        version,
                        isSupplying ? null : AddressSuggestionFingerprint,
                        isSupplying
                            ? InspectionAddressStaffDecision.SupplyAddress
                            : AddressChoice == AddressChoiceKind.UseFoundAddress
                                ? InspectionAddressStaffDecision.AcceptSuggestion
                                : InspectionAddressStaffDecision.CorrectSuggestion,
                        AddressChoice == AddressChoiceKind.UseFoundAddress && !isSupplying
                            ? null
                            : InspectionAddress,
                        actor,
                        DeriveOperationId(operationId, "address"),
                        HttpContext.TraceIdentifier),
                    cancellationToken);
                // The address operation advances the stable continuation once
                // whether it was newly applied or safely replayed. Its replay
                // snapshot can include a later acceptance, so it is not a
                // continuation version.
                version++;
            }

            // 3. The acceptance itself, at the version the last write returned.
            allocationStarted = true;
            var allocation = await allocateIntake.AttemptStaffCreateAsync(
                new(
                    Receipt.Id,
                    version,
                    actor,
                    $"intake-accept:{operationId:N}",
                    CaseType,
                    principalCode,
                    completeness,
                    StandaloneAuditEvidenceId,
                    postedDraft.InspectionDate),
                cancellationToken);

            if (allocation.State.Status != IntakeAllocationProjectionStatus.Succeeded
                || allocation.State.CaseId is not { } caseId)
            {
                // The acceptance transaction may have committed before a
                // later publisher/recovery action reported a fault.  Read the
                // receipt again before claiming no reference exists.
                if (await RedirectIfAcceptanceCommittedAsync(cancellationToken) is { } committed)
                {
                    return committed;
                }
                CreateError = allocation.State.SafeReason
                    ?? "The case could not be created. No reference was allocated. Reload and try again.";
                return RedirectToPage("/Cases/Create", new { receiptId = Receipt.Id });
            }

            TempData["CaseDetailsStatus"] =
                $"Case {allocation.State.AuditReference ?? allocation.State.CaseReference} was created.";
            return RedirectToPage("/Cases/Details", new { id = caseId });
        }
        catch (StaffAuthorizationException)
        {
            return Forbid();
        }
        catch (PrincipalSubmissionNotSortableException exception)
        {
            ModelState.AddModelError(string.Empty, exception.Message);
        }
        catch (InspectionAddressResolutionConcurrencyException)
        {
            ModelState.AddModelError(
                string.Empty,
                "The details changed while you were working. Check the inspection address and try again.");
        }
        catch (CaseAcceptanceOperationConflictException)
        {
            ModelState.AddModelError(
                string.Empty,
                "This item was already turned into a case using different details. Reload the page.");
        }
        catch (IntakeAllocationOperationConflictException)
        {
            ModelState.AddModelError(
                string.Empty,
                "This item was already turned into a case using different details. Reload the page.");
        }
        catch (Exception exception) when (
            exception is IntakeVersionConflictException or IntakeOperationConflictException)
        {
            LogCaseCreationConflicted(logger, Receipt.Id, exception);
            ModelState.AddModelError(
                string.Empty,
                "This item changed while you were working. Reload and try again.");
        }
        catch (Exception exception) when (IntakeExceptionPolicy.IsRecoverable(exception))
        {
            LogCaseCreationFailed(logger, Receipt.Id, exception);
            if (allocationStarted)
            {
                if (await RedirectIfAcceptanceCommittedAsync(cancellationToken) is { } committed)
                {
                    return committed;
                }
                receiptReloaded = true;
            }
            ModelState.AddModelError(
                string.Empty,
                "The case could not be confirmed. Reload the page before trying again.");
        }

        // The same operation id and the same expected version are re-rendered,
        // so pressing the button again resumes the sequence rather than
        // starting a second one. The address snapshot below is reloaded, so a
        // step that did commit is not asked for twice.
        if (!receiptReloaded)
        {
            await LoadAsync(ReceiptId, cancellationToken);
        }
        return Page();
    }

    private async Task<IActionResult> OnPostCreateManualAsync(CancellationToken cancellationToken)
    {
        if (!TryGetActor(out var actor))
        {
            return Forbid();
        }

        if (!Guid.TryParseExact(OperationId, "N", out var operationId))
        {
            ModelState.AddModelError(string.Empty, "This request is no longer valid. Reload the page and try again.");
        }
        if (IsPrivateCustomer)
        {
            // A one-off names no Principal: it belongs to the standing Private
            // customer record (R574).
            PrincipalCode = null;
        }
        else
        {
            PrincipalCode = (PrincipalCode ?? string.Empty).Trim().ToUpperInvariant();
            if (PrincipalCode.Length == 0)
            {
                ModelState.AddModelError(nameof(PrincipalCode), "Enter the principal code.");
            }
            else if (PrincipalCode.Length > CasePrincipalCode.MaximumLength)
            {
                ModelState.AddModelError(nameof(PrincipalCode), OperatorLabels.TooLong(OperatorLabels.PrincipalAdministration.CodeField, CasePrincipalCode.MaximumLength));
            }
        }
        if (!Enum.IsDefined(CaseType))
        {
            ModelState.AddModelError(nameof(CaseType), "Choose a valid case type.");
        }
        else if (IsPrivateCustomer && CaseType == CaseType.Triage)
        {
            // A one-off is never a Triage (R577).
            ModelState.AddModelError(nameof(CaseType), "Choose a valid case type.");
        }

        var mileageUnit = VehicleMileage.HasValue ? VehicleMileageUnit : null;
        await PopulateManualChoicesAsync(actor, cancellationToken);
        // A Triage Case asks only for its Principal and the registration; the
        // other manual fields are not part of it.
        var isTriage = CaseType == CaseType.Triage;
        var claimSource = isTriage ? null : ResolveClaimSource();
        var data = isTriage ? new CaseEditableData(VehicleRegistration: VehicleRegistration) : new CaseEditableData(
            ClaimantName,
            ClaimNumber,
            VehicleRegistration,
            VehicleMake,
            VehicleModel,
            VehicleMileage,
            mileageUnit,
            AccidentCircumstances,
            DateOfIncident,
            InspectionDate: InspectionDate,
            InspectionDeadline: InspectionDate,
            InspectionAddress: InspectionAddress,
            InspectionMode: CaseDataPolicy.InferInspectionMode(InspectionAddress),
            // The form asks a private customer's address only (R579).
            ClaimantAddress: IsPrivateCustomer ? ClaimantAddress : null,
            ClaimSourceId: claimSource?.OrganizationId,
            ClaimSourceVersion: claimSource?.Version,
            ClaimSourceName: claimSource?.Name,
            ClaimSourceContactTelephone: claimSource?.Telephone,
            ClaimSourceContactEmailAddress: claimSource?.Email);
        var draft = new InstructionDraft(
            PrincipalCode,
            data.ClaimantName,
            data.ClaimNumber,
            data.VehicleRegistration,
            data.VehicleMake,
            data.VehicleModel,
            data.VehicleMileage,
            data.AccidentCircumstances,
            data.IncidentDate,
            data.InspectionAddress,
            data.InspectionDate);
        var missingFields = ManualCaseCreationPolicy.MissingFieldNames(CaseType, IsPrivateCustomer, draft);
        foreach (var missing in missingFields)
        {
            ModelState.AddModelError(string.Empty, $"{missing} is needed before a case can be created.");
        }
        try
        {
            data = CaseDataPolicy.Normalize(data);
        }
        catch (ArgumentException exception)
        {
            ModelState.AddModelError(string.Empty, exception.Message);
        }
        catch (InvalidOperationException exception)
        {
            ModelState.AddModelError(string.Empty, exception.Message);
        }

        // The chosen files pass the Upload sheet's own checks before the Case
        // exists, so a refused file never leaves a Case behind it (R596).
        var uploader = IntakeActorIdentity.Staff(actor.SubjectId);
        IReadOnlyList<StreamedGroupedIntakeFile> files = [];
        if (Upload.Length > 0)
        {
            if (Guid.TryParseExact(ExternalReceiptToken, "N", out var token))
            {
                ExternalReceiptToken = token.ToString("N");
            }
            else
            {
                ModelState.AddModelError(
                    string.Empty,
                    "The upload receipt is invalid. Refresh the page and try again.");
            }
            var errorsBefore = ModelState.ErrorCount;
            UploadFormValidation.CheckLimits(Upload, ModelState, nameof(Upload));
            if (ModelState.ErrorCount == errorsBefore)
            {
                files = await UploadFormValidation.ReadAsync(
                    Upload,
                    Request.Form,
                    declared: true,
                    ExternalReceiptToken ?? string.Empty,
                    uploader,
                    timeProvider.GetUtcNow(),
                    ModelState,
                    nameof(Upload),
                    cancellationToken);
            }
        }
        if (!ModelState.IsValid)
        {
            return Page();
        }

        CaseIdentity identity;
        try
        {
            identity = await createManualCase.ExecuteAsync(
                new(actor, $"manual-case:{operationId:N}", PrincipalCode, CaseType, data),
                cancellationToken);
        }
        catch (StaffAuthorizationException)
        {
            return Forbid();
        }
        catch (PrincipalUnavailableException)
        {
            // A one-off has no Principal code field to put this against.
            ModelState.AddModelError(
                IsPrivateCustomer ? string.Empty : nameof(PrincipalCode),
                "This principal is unavailable.");
            return Page();
        }
        catch (Exception exception) when (exception is ArgumentException or InvalidOperationException)
        {
            ModelState.AddModelError(string.Empty, exception.Message);
            return Page();
        }

        var reference = identity.AuditReference ?? identity.Reference;
        if (files.Count == 0)
        {
            TempData["CaseDetailsStatus"] = $"Case {reference} was created.";
            return RedirectToPage("/Cases/Details", new { id = identity.CaseId });
        }

        // The Case exists, so whatever happens to its files the operator lands
        // on it: the files go through the declared-Case upload, exactly as Add
        // evidence sends them (FRD-18).
        try
        {
            var result = await groupedSubmission.ExecuteStreamedAsync(
                new StreamedGroupedIntakeSubmissionRequest(
                    ExternalReceiptToken!,
                    uploader,
                    timeProvider.GetUtcNow(),
                    files,
                    IntakeSourceChannel.ManualUpload,
                    DeclaredCaseId: identity.CaseId),
                cancellationToken);
            TempData["CaseStatus"] = $"Case {reference} was created. " + (result.Members.All(member => member.IsDuplicate)
                ? OperatorLabels.Upload.AlreadyReceivedForCase(reference)
                : OperatorLabels.Upload.ReceivedForCase(result.Members.Count, reference));
        }
        catch (Exception exception) when (
            exception is IntakeSourceIdentityConflictException or IntakeArtifactRetentionException
            || IntakeExceptionPolicy.IsRecoverable(exception))
        {
            LogCreatedCaseFilesFailed(logger, identity.CaseId, exception);
            TempData["CaseError"] = $"Case {reference} was created. Its files could not be stored; use Add evidence to try again.";
        }
        return RedirectToPage("/Cases/Details", new { id = identity.CaseId, section = "files" });
    }

    private async Task PopulateManualChoicesAsync(
        ActionActor actor,
        CancellationToken cancellationToken)
    {
        var claimSourcesRead = contacts.ListByRoleAsync(
            actor, ContactRole.ClaimSource, cancellationToken);
        var principalCodesRead = principalQueries.ListNewCasePrincipalCodesAsync(cancellationToken);
        await Task.WhenAll(claimSourcesRead, principalCodesRead);
        ClaimSourceChoices = await claimSourcesRead;
        PrincipalCodes = await principalCodesRead;
    }

    private ContactChoice? ResolveClaimSource()
    {
        if (ClaimSourceId is not { } claimSourceId)
        {
            return null;
        }

        var claimSource = ClaimSourceChoices.SingleOrDefault(item => item.OrganizationId == claimSourceId);
        if (claimSource is null)
        {
            ModelState.AddModelError(
                nameof(ClaimSourceId),
                "Select an active Claim Source from the directory.");
            return null;
        }

        return claimSource;
    }

    /// <summary>
    /// Validates every posted value and returns the draft the correction will
    /// write. Errors accumulate in <see cref="PageModel.ModelState"/>; the
    /// draft is returned regardless so the page can re-render what was typed.
    /// </summary>
    private InstructionDraft ValidateAndBuildDraft()
    {
        PrincipalCode = (PrincipalCode ?? string.Empty).Trim().ToUpperInvariant();
        if (PrincipalCode.Length == 0)
        {
            ModelState.AddModelError(nameof(PrincipalCode), "Enter the confirmed principal code.");
        }
        else if (PrincipalCode.Length > CasePrincipalCode.MaximumLength)
        {
            ModelState.AddModelError(
                nameof(PrincipalCode),
                OperatorLabels.TooLong(OperatorLabels.PrincipalAdministration.CodeField, CasePrincipalCode.MaximumLength));
        }

        if (!Enum.IsDefined(CaseType))
        {
            ModelState.AddModelError(nameof(CaseType), "Choose a valid case type.");
        }

        ValidateAddressChoice();
        ValidateAuditCannotBeManuallyCreated();

        var draft = new InstructionDraft(
            Optional(SuggestedPrincipalCode) ?? Optional(PrincipalCode),
            Optional(ClaimantName),
            Optional(ClaimNumber),
            Optional(VehicleRegistration),
            Optional(VehicleMake),
            Optional(VehicleModel),
            VehicleMileage,
            Optional(AccidentCircumstances),
            DateOfIncident,
            EffectiveInspectionAddress(),
            InspectionDate);
        // Only identity-critical detail blocks allocation. Thin ordinary detail
        // is retained on the case in `Not ready`, which is what the requirement
        // asks for once Principal and Case type are established.
        foreach (var missing in InstructionDraftCompleteness.MissingIdentityCriticalFieldNames(draft))
        {
            ModelState.AddModelError(
                string.Empty,
                $"{missing} is needed before this item can become a case.");
        }

        return draft;
    }

    private void ValidateAddressChoice()
    {
        if (!RequiresAddressResolution)
        {
            return;
        }

        if (AddressSuggestion is null)
        {
            // Nothing was extracted, so the only route is a person stating the
            // location. That is not inference and EXT-18 permits it.
            if (string.IsNullOrWhiteSpace(InspectionAddress))
            {
                ModelState.AddModelError(
                    nameof(InspectionAddress),
                    "Enter the inspection address. Nothing in the document said where the vehicle is.");
            }

            return;
        }

        if (!Enum.IsDefined(AddressChoice))
        {
            ModelState.AddModelError(
                nameof(AddressChoice),
                "Choose whether to use the address that was found or one you enter.");
            return;
        }

        if (AddressChoice == AddressChoiceKind.UseEnteredAddress
            && string.IsNullOrWhiteSpace(InspectionAddress))
        {
            ModelState.AddModelError(
                nameof(InspectionAddress),
                "Enter the inspection address you want to use instead.");
        }

        if (string.IsNullOrEmpty(AddressSuggestionFingerprint))
        {
            ModelState.AddModelError(
                string.Empty,
                "The address evidence on this page is stale. Reload and try again.");
        }
    }

    private void ValidateAuditCannotBeManuallyCreated()
    {
        if (CaseType == CaseType.Audit && !IsRetainedClassifiedAudit)
        {
            ModelState.AddModelError(nameof(CaseType), "Choose a valid case type.");
        }
    }

    /// <summary>
    /// The address that goes into the draft, so the completeness check and the
    /// panel above it agree about what the operator chose.
    /// </summary>
    private string? EffectiveInspectionAddress()
    {
        if (PrincipalIsImageBased)
        {
            // The principal's own recorded mode, not something derived from the
            // document. The address panel says as much, and Inspect at can
            // still be changed on the Case afterwards (R1079).
            return IntakeCaseCreation.ImageBasedInspectionAddress(AddressResolution);
        }

        if (AddressAlreadySettled)
        {
            return AddressResolution.ResolvedValue;
        }

        return AddressSuggestion is not null && AddressChoice == AddressChoiceKind.UseFoundAddress
            ? AddressSuggestion.Value
            : Optional(InspectionAddress);
    }

    private string? DescribeRefusal()
    {
        // Little or no text came out of the document, which is exactly the
        // hand-keyed case: the correction step normalises the decision, so it
        // is allowed through rather than refused.
        if (IntakeCaseCreation.AcceptsByHand(Receipt.Decision))
        {
            return null;
        }

        return OperatorLabels.IntakeCannotBecomeCaseReason(Receipt.Decision);
    }

    private async Task<IActionResult?> LoadAsync(Guid receiptId, CancellationToken cancellationToken)
    {
        if (!TryGetActor(out var actor))
        {
            return Forbid();
        }

        var receipt = await getIntake.ExecuteAsync(new(receiptId, actor), cancellationToken);
        if (receipt is null)
        {
            return NotFound();
        }

        Receipt = receipt;
        ReceiptId = receipt.Id;
        if (getRetainedMail is not null)
        {
            SourceMessageId = await getRetainedMail.FindIdBySourceAsync(actor, receipt.SourceIdentity, cancellationToken);
        }

        StandaloneAuditEvidenceId = await caseCreation.StandaloneAuditEvidenceIdAsync(
            receipt.Id, cancellationToken);
        // The mode belongs to the principal the case is actually allocated
        // against. On the first GET that is the extracted suggestion, but as
        // soon as an operator confirms a different principal it is theirs —
        // otherwise reassigning an extracted image-based draft to a
        // physical-address principal silently skips address confirmation and
        // records "Image Based Assessment" against a principal that inspects in
        // person.
        var effectivePrincipalCode = Optional(PrincipalCode)
            ?? EstablishedIntakePrincipal.CodeFor(receipt);
        PrincipalIsImageBased = await IsImageBasedAsync(effectivePrincipalCode, cancellationToken);
        PrincipalCodes = await principalQueries.ListNewCasePrincipalCodesAsync(cancellationToken);
        AddressResolution = await caseCreation.AddressResolutionAsync(receipt, cancellationToken);
        return null;
    }

    /// <summary>
    /// The allocation owner records the acceptance atomically, but work after
    /// that commit can still fault.  Never tell staff that no Case exists
    /// until this read proves it.  The same read is intentionally not used as
    /// a pre-submit shortcut: retries must reach Core so its operation hash
    /// can reject changed intent instead of silently opening the existing
    /// Case.
    /// </summary>
    private async Task<IActionResult?> RedirectIfAcceptanceCommittedAsync(
        CancellationToken cancellationToken)
    {
        if (await LoadAsync(ReceiptId, cancellationToken) is { } failure)
        {
            return failure;
        }

        if (Receipt.AcceptedCaseId is not { } acceptedCaseId)
        {
            return null;
        }

        TempData["CaseDetailsStatus"] = "The case was created. Some follow-up processing may still be pending.";
        return RedirectToPage("/Cases/Details", new { id = acceptedCaseId });
    }

    public bool IsRetainedClassifiedAudit =>
        Receipt.MailClassificationDecision?.CaseType == CaseType.Audit;

    private async Task<bool> IsImageBasedAsync(
        string? principalCode,
        CancellationToken cancellationToken) =>
        !string.IsNullOrWhiteSpace(principalCode)
        && await principalInspectionModeStore.GetForPrincipalAsync(
            principalCode.Trim().ToUpperInvariant(),
            cancellationToken) == CaseInspectionMode.ImageBasedAssessment;

    private static string? Optional(string? value)
    {
        var normalized = value?.Trim();
        return string.IsNullOrEmpty(normalized) ? null : normalized;
    }

    /// <summary>
    /// A stable identifier for one step of one submit, derived from the page's
    /// operation id, so a retry reuses it and replays rather than duplicating.
    /// </summary>
    private static Guid DeriveOperationId(Guid operationId, string purpose) =>
        new(SHA256.HashData(
            Encoding.UTF8.GetBytes($"case-create/{operationId:N}/{purpose}"))
            .AsSpan(0, 16));

    [LoggerMessage(
        EventId = 1211,
        Level = LogLevel.Warning,
        Message = "Case creation conflicted for intake receipt {ReceiptId}.")]
    private static partial void LogCaseCreationConflicted(
        ILogger logger,
        Guid receiptId,
        Exception exception);

    [LoggerMessage(
        EventId = 1216,
        Level = LogLevel.Warning,
        Message = "Case {CaseId} was created directly but its files could not be stored.")]
    private static partial void LogCreatedCaseFilesFailed(
        ILogger logger,
        Guid caseId,
        Exception exception);

    [LoggerMessage(
        EventId = 1212,
        Level = LogLevel.Warning,
        Message = "Case creation failed closed for intake receipt {ReceiptId}.")]
    private static partial void LogCaseCreationFailed(
        ILogger logger,
        Guid receiptId,
        Exception exception);
}
