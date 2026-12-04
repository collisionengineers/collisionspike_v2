using System.Globalization;
using Microsoft.EntityFrameworkCore;
using Pegasus.Core.Address;
using Pegasus.Core.Cases;
using Pegasus.Core.Identity;
using Pegasus.Core.Intake;
using Pegasus.Core.PrincipalApi;

namespace Pegasus.Infrastructure.Persistence;

internal static class CaseDataSnapshotFactory
{
    /// <summary>
    /// The source label of a contact the instruction's text named: it
    /// came from the instruction as a whole, not from one of its lines.
    /// </summary>
    private const string InstructionTextSourceLabel = "instruction text";

    /// <summary>The source label of a date taken from the Received date.</summary>
    private const string ReceiptDateSourceLabel = "SystemDefault:Receipt date";

    public static CaseDataSnapshotEntity CreateManual(
        CaseEntity caseEntity,
        CaseCompletenessEvaluation completenessEvaluation,
        DateTimeOffset createdAtUtc)
    {
        ArgumentNullException.ThrowIfNull(caseEntity);
        ArgumentNullException.ThrowIfNull(completenessEvaluation);
        return new()
        {
            WorkId = caseEntity.Id,
            CompletenessPolicyKey = completenessEvaluation.PolicyKey,
            CompletenessPolicyVersion = completenessEvaluation.PolicyVersion,
            CompletenessPolicySatisfied = completenessEvaluation.SatisfiesPolicy,
            AcceptedAtUtc = createdAtUtc
        };
    }

    /// <summary>
    /// The text a received item's instruction gives, in one statement: the
    /// e-mail's subject, as its reader recorded it, then the message body and
    /// each attachment's text, as the search projection holds them. Null when
    /// the item holds none, as an upload, a Principal API instruction or an
    /// image does not.
    /// </summary>
    public static async Task<string?> ReadInstructionTextAsync(
        PegasusDbContext context,
        IntakeReceiptEntity receipt,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(receipt);
        var documents = await context.IntakeSearchDocuments.AsNoTracking()
            .Where(item => item.IntakeReceiptId == receipt.Id && item.Text != null)
            .OrderBy(item => item.Ordinal)
            .Select(item => item.Text!)
            .ToListAsync(cancellationToken);
        string?[] parts = [EfIntakeReceiptStore.ReadSubject(receipt.EvidenceJson), .. documents];
        var text = string.Join('\n', parts.Where(part => !string.IsNullOrWhiteSpace(part)));
        return text.Length == 0 ? null : text;
    }

    /// <summary>
    /// The Claim Source the received item establishes for its Case.
    /// (<see cref="EstablishedIntakeClaimSource"/>). The
    /// active Claim Sources are read only for an item that names one, came
    /// through an intermediary or has instruction text.
    /// </summary>
    /// <param name="casePrincipalCode">The Principal the Case is made for.</param>
    /// <param name="instructionText">The text <see cref="ReadInstructionTextAsync"/> read.</param>
    public static async Task<EstablishedClaimSource?> EstablishClaimSourceAsync(
        PegasusDbContext context,
        IntakeReceiptEntity receipt,
        string casePrincipalCode,
        string? instructionText,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(receipt);
        // The review fields are read only where the snapshot itself reads
        // them, for an item with an instruction draft.
        InstructionReviewField[] fields = receipt.InstructionDraft is null
            ? []
            : EfIntakeReceiptStore.DeserializeFields(receipt.FieldsJson);
        var route = receipt.MailRouteDecision;
        var intermediaryPrincipalCode = route is not null
            && string.Equals(route.Disposition, "accepted", StringComparison.Ordinal)
            && string.Equals(
                route.RouteKind,
                EfIntakeReceiptStore.ToCode(MailRouteKind.Intermediary),
                StringComparison.Ordinal)
                ? route.PrincipalCode
                : null;
        if (!EstablishedIntakeClaimSource.HasEvidence(fields, intermediaryPrincipalCode, instructionText))
        {
            return null;
        }

        var claimSources = await EfContactDirectoryAdministration.ReadActiveByRoleAsync(
            context,
            ContactRole.ClaimSource,
            cancellationToken);
        return EstablishedIntakeClaimSource.For(
            fields,
            intermediaryPrincipalCode,
            route?.EffectiveSenderAddress,
            claimSources,
            casePrincipalCode,
            instructionText);
    }

    /// <summary>
    /// The Repairer the received item establishes for its Case
    /// (<see cref="EstablishedIntakeRepairer"/>). The
    /// active Repairers are read only for an item whose instruction names a
    /// repairer or an introducer, or has instruction text.
    /// </summary>
    /// <param name="casePrincipalCode">The Principal the Case is made for.</param>
    /// <param name="instructionText">The text <see cref="ReadInstructionTextAsync"/> read.</param>
    public static async Task<EstablishedRepairer?> EstablishRepairerAsync(
        PegasusDbContext context,
        IntakeReceiptEntity receipt,
        string casePrincipalCode,
        string? instructionText,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(receipt);
        // The review fields are read only where the snapshot itself reads
        // them, for an item with an instruction draft.
        InstructionReviewField[] fields = receipt.InstructionDraft is null
            ? []
            : EfIntakeReceiptStore.DeserializeFields(receipt.FieldsJson);
        if (!EstablishedIntakeRepairer.HasEvidence(fields, instructionText))
        {
            return null;
        }

        var repairers = await EfContactDirectoryAdministration.ReadActiveByRoleAsync(
            context,
            ContactRole.Repairer,
            cancellationToken);
        return EstablishedIntakeRepairer.For(fields, repairers, casePrincipalCode, instructionText);
    }

    public static CaseDataSnapshotEntity Create(
        CaseEntity caseEntity,
        IntakeReceiptEntity receipt,
        CaseAcceptanceRequest request,
        DateTimeOffset acceptedAtUtc,
        EstablishedClaimSource? claimSource = null,
        EstablishedRepairer? repairer = null)
    {
        ArgumentNullException.ThrowIfNull(caseEntity);
        ArgumentNullException.ThrowIfNull(receipt);
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(request.CompletenessEvaluation);

        if (caseEntity.OriginIntakeReceiptId != receipt.Id
            || request.IntakeReceiptId != receipt.Id)
        {
            throw new InvalidDataException(
                "The accepted case origin does not match the intake receipt snapshot.");
        }

        if (request.AcceptedInspectionDeadline != receipt.InstructionDraft?.InspectionDate)
        {
            throw new InvalidOperationException(
                "The accepted inspection deadline must match the reviewed intake evidence.");
        }

        var snapshot = new CaseDataSnapshotEntity
        {
            WorkId = caseEntity.Id,
            OriginIntakeReceiptId = receipt.Id,
            OriginSourceChannel = receipt.SourceChannel,
            OriginExternalReceiptToken = receipt.ExternalReceiptToken,
            OriginSourceHash = receipt.SourceHash,
            OriginReceivedAtUtc = receipt.ReceivedAtUtc,
            SourceReaderKey = receipt.SourceReaderKey,
            SourceReaderVersion = receipt.SourceReaderVersion,
            ExtractionPolicyKey = receipt.ExtractionPolicyKey,
            ExtractionPolicyVersion = receipt.ExtractionPolicyVersion,
            CompletenessPolicyKey = request.CompletenessEvaluation.PolicyKey,
            CompletenessPolicyVersion = request.CompletenessEvaluation.PolicyVersion,
            CompletenessPolicySatisfied = request.CompletenessEvaluation.SatisfiesPolicy,
            AcceptedAtUtc = acceptedAtUtc
        };

        AddPrincipalFact(snapshot, receipt, request, acceptedAtUtc);
        AddInstructionSuggestions(snapshot, receipt);
        AddInspectionDate(snapshot, receipt, request.CaseType, acceptedAtUtc);
        AddClaimSource(snapshot, receipt, request, claimSource, acceptedAtUtc);
        AddRepairer(snapshot, receipt, request, repairer, acceptedAtUtc);
        AddResolvedInspection(
            snapshot,
            receipt,
            request.PrincipalInspectionMode == CaseInspectionMode.ImageBasedAssessment);
        if (request.PrincipalInspectionMode == CaseInspectionMode.ImageBasedAssessment)
        {
            AddPrincipalInspectionMode(
                snapshot,
                request.PrincipalCode,
                request.Actor.SubjectId,
                receipt.Id.ToString("D"),
                acceptedAtUtc);
        }
        AddAcceptedDeadline(snapshot, receipt, request, acceptedAtUtc);
        return snapshot;
    }

    /// <summary>
    /// An image-based Principal's inspection mode, applied to a new Case:
    /// the exact Image Based Assessment address and mode, with the
    /// Principal setting's provenance. A receipt-backed Case names its receipt
    /// as the source; a Case created directly names the actor who created it.
    /// </summary>
    internal static void AddPrincipalInspectionMode(
        CaseDataSnapshotEntity snapshot,
        string principalCode,
        string actorSubjectId,
        string sourceIdentity,
        DateTimeOffset acceptedAtUtc)
    {
        // The Principal setting determines the mode even when the instruction
        // carried a physical location or staff resolved one at intake; those
        // remain as suggestion rows and staff may still override on the case.
        snapshot.Fields.RemoveAll(item =>
            item.FieldName is CaseDataFieldNames.InspectionAddress or CaseDataFieldNames.InspectionMode
            && item.ValueKind == CaseDataCodes.Confirmed);
        var sourceLabel = $"principal setting:{principalCode}";
        snapshot.Fields.Add(new()
        {
            WorkId = snapshot.WorkId,
            Snapshot = snapshot,
            FieldName = CaseDataFieldNames.InspectionAddress,
            ValueKind = CaseDataCodes.Confirmed,
            ValueType = CaseDataCodes.Text,
            Value = Ext18InspectionAddressPolicy.ImageBasedAssessment,
            SourceKind = CaseDataCodes.PrincipalSetting,
            SourceIdentity = sourceIdentity,
            SourceLabel = sourceLabel,
            PolicyKey = PrincipalInspectionModePolicy.PolicyKey,
            PolicyVersion = PrincipalInspectionModePolicy.PolicyVersion,
            ConfirmedByActor = actorSubjectId,
            ConfirmedAtUtc = acceptedAtUtc
        });
        snapshot.Fields.Add(new()
        {
            WorkId = snapshot.WorkId,
            Snapshot = snapshot,
            FieldName = CaseDataFieldNames.InspectionMode,
            ValueKind = CaseDataCodes.Confirmed,
            ValueType = CaseDataCodes.InspectionMode,
            Value = PrincipalInspectionModePolicy.ImageBasedAssessmentCode,
            SourceKind = CaseDataCodes.PrincipalSetting,
            SourceIdentity = sourceIdentity,
            SourceLabel = sourceLabel,
            PolicyKey = PrincipalInspectionModePolicy.PolicyKey,
            PolicyVersion = PrincipalInspectionModePolicy.PolicyVersion,
            ConfirmedByActor = actorSubjectId,
            ConfirmedAtUtc = acceptedAtUtc
        });
    }

    private static void AddPrincipalFact(
        CaseDataSnapshotEntity snapshot,
        IntakeReceiptEntity receipt,
        CaseAcceptanceRequest request,
        DateTimeOffset acceptedAtUtc)
    {
        var route = receipt.MailRouteDecision;
        string value;
        string sourceKind;
        string sourceLabel;
        string policyKey;
        int policyVersion;
        if (route is not null
            && string.Equals(route.Disposition, "accepted", StringComparison.Ordinal)
            && !string.IsNullOrWhiteSpace(route.PrincipalCode))
        {
            RequirePolicy(route.PolicyKey, route.PolicyVersion, "mail-route");
            value = route.PrincipalCode.Trim();
            sourceKind = CaseDataCodes.MailRoute;
            sourceLabel = string.IsNullOrWhiteSpace(route.RouteOwnerCode)
                ? "accepted mail route"
                : route.RouteOwnerCode;
            policyKey = route.PolicyKey!;
            policyVersion = route.PolicyVersion;
        }
        else if (route is null
            && EfIntakeReceiptStore.ParseSourceChannel(receipt.SourceChannel)
                == IntakeSourceChannel.PrincipalApi
            // Only automatic allocation's PrincipalCode is the credential
            // binding's. AttemptAutomaticAsync derives it from
            // EstablishedPrincipalCode(receipt, binding) and acts as
            // ActionActor.SystemWorker (IntakeAllocation.cs:259,283); the staff
            // create path takes whatever an operator keyed, and staff can key a
            // different principal entirely to correct a Principal that posted
            // under the wrong account. Labelling that "authenticated credential
            // binding" would export a provenance to the case export archive that no
            // credential ever supplied — the same falsehood AddExtractedValue
            // avoids forty lines below by mapping a person-keyed value to
            // StaffCorrection. A staff-created case records the Principal the
            // operator themselves allocated, as their own confirmation, below.
            && request.Actor.Kind == ActorKind.SystemWorker
            && !string.IsNullOrWhiteSpace(request.PrincipalCode))
        {
            // The Principal comes from the authenticated credential binding,
            // not from a value declared in the instruction body.
            value = request.PrincipalCode.Trim();
            sourceKind = CaseDataCodes.PrincipalApi;
            sourceLabel = "authenticated credential binding";
            policyKey = PrincipalInstructionPolicy.PolicyKey;
            policyVersion = PrincipalInstructionPolicy.PolicyVersion;
        }
        else
        {
            AddStaffAllocatedPrincipal(
                snapshot,
                request.Actor,
                request.PrincipalCode,
                request.CompletenessEvaluation.PolicyKey,
                request.CompletenessEvaluation.PolicyVersion,
                acceptedAtUtc);
            return;
        }

        snapshot.Fields.Add(new()
        {
            WorkId = snapshot.WorkId,
            Snapshot = snapshot,
            FieldName = CaseDataFieldNames.PrincipalCode,
            ValueKind = CaseDataCodes.Fact,
            ValueType = CaseDataCodes.Text,
            Value = value,
            SourceKind = sourceKind,
            SourceIdentity = receipt.Id.ToString("D"),
            SourceLabel = sourceLabel,
            PolicyKey = policyKey,
            PolicyVersion = policyVersion
        });
    }

    /// <summary>
    /// The Principal a staff member or the Automation Actor
    /// allocated the case to, where neither an accepted mail route nor a
    /// credential binding supplied one. A manual
    /// upload is the ordinary case: the uniquely selected document profile only
    /// proposes a Principal and the operator decides, so the accepted value is
    /// theirs whether they took the proposal or overrode it to correct a
    /// document that named the wrong party. It is therefore recorded as their
    /// confirmation at acceptance, not as something a document or a credential
    /// stated. A confirmation is a casework decision, so a system-worker caller
    /// without a route or binding records nothing here. Recording nothing left the case with no Principal at all:
    /// the case export wrote an empty Work Provider and the case-match index
    /// projected no row, so images never associated automatically. A Case
    /// created directly records it the same way, naming the actor as its
    /// source because it has no receipt.
    /// </summary>
    internal static void AddStaffAllocatedPrincipal(
        CaseDataSnapshotEntity snapshot,
        ActionActor actor,
        string? principalCode,
        string? policyKey,
        int? policyVersion,
        DateTimeOffset acceptedAtUtc)
    {
        if (actor.Kind is not (ActorKind.Staff or ActorKind.Automation)
            || string.IsNullOrWhiteSpace(principalCode))
        {
            return;
        }

        RequirePolicy(policyKey, policyVersion, "case acceptance");
        UpsertConfirmed(
            snapshot,
            CaseDataFieldNames.PrincipalCode,
            CaseDataCodes.Text,
            principalCode.Trim(),
            actor.SubjectId,
            acceptedAtUtc,
            policyKey!,
            policyVersion!.Value,
            CaseDataCodes.CaseAcceptance,
            "staff-accepted principal allocation",
            fallbackSourceIdentity: actor.SubjectId);
    }

    private static void AddInstructionSuggestions(
        CaseDataSnapshotEntity snapshot,
        IntakeReceiptEntity receipt)
    {
        var draft = receipt.InstructionDraft;
        if (draft is null)
        {
            return;
        }

        var fields = EfIntakeReceiptStore.DeserializeFields(receipt.FieldsJson);
        AddExtractedValue(snapshot, receipt, fields, CaseDataFieldNames.ClaimantName, CaseDataCodes.Text, draft.ClaimantName);
        AddExtractedValue(snapshot, receipt, fields, CaseDataFieldNames.ClaimNumber, CaseDataCodes.Text, draft.ClaimNumber);
        AddExtractedValue(snapshot, receipt, fields, CaseDataFieldNames.VehicleRegistration, CaseDataCodes.Text, draft.VehicleRegistration);
        var vehicleDescription = fields.SingleOrDefault(
            field => field.ToCaseDataFieldName() == CaseDataFieldNames.VehicleDescription);
        AddExtractedValue(
            snapshot,
            receipt,
            vehicleDescription,
            CaseDataFieldNames.VehicleDescription,
            CaseDataCodes.Text,
            vehicleDescription?.SuggestedValue);
        AddExtractedValue(snapshot, receipt, fields, CaseDataFieldNames.VehicleMake, CaseDataCodes.Text, draft.VehicleMake);
        AddExtractedValue(snapshot, receipt, fields, CaseDataFieldNames.VehicleModel, CaseDataCodes.Text, draft.VehicleModel);
        AddExtractedValue(
            snapshot,
            receipt,
            fields,
            CaseDataFieldNames.VehicleMileage,
            CaseDataCodes.Integer,
            draft.VehicleMileage?.ToString(CultureInfo.InvariantCulture));
        AddExtractedValue(snapshot, receipt, fields, CaseDataFieldNames.AccidentCircumstances, CaseDataCodes.Text, draft.AccidentCircumstances);
        AddExtractedValue(
            snapshot,
            receipt,
            fields,
            CaseDataFieldNames.IncidentDate,
            CaseDataCodes.Date,
            Date(draft.DateOfIncident));
        AddExtractedValue(snapshot, receipt, fields, CaseDataFieldNames.ClaimantContactNumber, CaseDataCodes.Text, draft.ClaimantContactNumber);
        AddExtractedValue(snapshot, receipt, fields, CaseDataFieldNames.ClaimantAddress, CaseDataCodes.Text, draft.ClaimantAddress);
        AddExtractedValue(snapshot, receipt, fields, CaseDataFieldNames.VatStatus, CaseDataCodes.Text, draft.VatStatus);
        AddExtractedValue(snapshot, receipt, fields, CaseDataFieldNames.VehicleMileageUnit, CaseDataCodes.Text, draft.VehicleMileageUnit);
        var addressField = fields.SingleOrDefault(
            field => field.ToCaseDataFieldName() == CaseDataFieldNames.InspectionAddress);
        var suggestedInspectionAddress = addressField?.SuggestedValue ?? draft.InspectionAddress;
        AddExtractedValue(
            snapshot,
            receipt,
            addressField,
            CaseDataFieldNames.InspectionAddress,
            CaseDataCodes.Text,
            suggestedInspectionAddress);

        if (!string.IsNullOrWhiteSpace(suggestedInspectionAddress))
        {
            AddExtractedValue(
                snapshot,
                receipt,
                addressField,
                CaseDataFieldNames.InspectionMode,
                CaseDataCodes.InspectionMode,
                string.Equals(
                    suggestedInspectionAddress,
                    Ext18InspectionAddressPolicy.ImageBasedAssessment,
                    StringComparison.Ordinal)
                    ? "image_based_assessment"
                    : "physical_address");
        }

        // The repairer the instruction named. No typed draft member
        // carries it, so the review field itself is the source — the same
        // route the vehicle description takes above. Unambiguous extracted
        // text becomes the Case's working repairer facts; AddRepairer links
        // it to the Contacts directory Repairer of that name.
        AddExtractedRepairerFact(snapshot, receipt, fields, CaseDataFieldNames.RepairerName);
        AddExtractedRepairerFact(snapshot, receipt, fields, CaseDataFieldNames.RepairerAddress);
        AddThirdPartyInsurer(snapshot, receipt, fields);

        var mileageField = fields.SingleOrDefault(
            field => field.ToCaseDataFieldName() == CaseDataFieldNames.VehicleMileage);
        if (draft.VehicleMileageUnit is null
            && mileageField?.SuggestedValue is { } suggestedMileage
            && HasExplicitMilesUnit(suggestedMileage))
        {
            AddExtractedValue(
                snapshot,
                receipt,
                mileageField,
                CaseDataFieldNames.VehicleMileageUnit,
                CaseDataCodes.Text,
                "miles");
        }
    }

    /// <summary>
    /// The new Case's Inspection date: the date a person typed while creating
    /// it (<see cref="CaseDataPolicy.InspectionDateTypedByAPerson"/>), else the
    /// date the item was received. A standalone Audit
    /// (<see cref="CaseDataPolicy.TakesReceivedInspectionDate"/>) takes the
    /// draft's date here, which its original report's date then replaces where
    /// one is read.
    /// </summary>
    private static void AddInspectionDate(
        CaseDataSnapshotEntity snapshot,
        IntakeReceiptEntity receipt,
        CaseType caseType,
        DateTimeOffset acceptedAtUtc)
    {
        var draftDate = receipt.InstructionDraft?.InspectionDate;
        InstructionReviewField[] fields = draftDate is null
            ? []
            : EfIntakeReceiptStore.DeserializeFields(receipt.FieldsJson);
        var candidates = fields
            .Where(field => field.ToCaseDataFieldName() == CaseDataFieldNames.InspectionDate)
            .SelectMany(field => field.Candidates)
            .ToArray();
        var typed = CaseDataPolicy.InspectionDateTypedByAPerson(draftDate, candidates);
        if (typed is not null || !CaseDataPolicy.TakesReceivedInspectionDate(caseType))
        {
            // A standalone Audit takes the date the instruction gives, never
            // the day received that stands in where it gives none.
            if (typed is null && CaseDataPolicy.IsDefaultedInspectionDate(draftDate, candidates))
            {
                return;
            }

            AddExtractedValue(snapshot, receipt, fields, CaseDataFieldNames.InspectionDate, CaseDataCodes.Date, Date(draftDate));
            return;
        }

        AddReceivedInspectionDate(
            snapshot,
            CaseDataPolicy.ReceivedDate(receipt.ReceivedAtUtc, acceptedAtUtc),
            receipt.Id.ToString("D"));
    }

    /// <summary>
    /// The Received date as a new Case's Inspection date: Pegasus's own value,
    /// which a later edit replaces or clears. A receipt-backed Case names its
    /// receipt as the source; a Case created directly names its creator.
    /// </summary>
    internal static void AddReceivedInspectionDate(
        CaseDataSnapshotEntity snapshot,
        DateOnly receivedDate,
        string sourceIdentity) =>
        snapshot.Fields.Add(new()
        {
            WorkId = snapshot.WorkId,
            Snapshot = snapshot,
            FieldName = CaseDataFieldNames.InspectionDate,
            ValueKind = CaseDataCodes.Fact,
            ValueType = CaseDataCodes.Date,
            Value = receivedDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            SourceKind = CaseDataCodes.CaseAcceptance,
            SourceIdentity = sourceIdentity,
            SourceLabel = ReceiptDateSourceLabel,
            PolicyKey = CaseDataPolicy.ReceivedInspectionDatePolicyKey,
            PolicyVersion = CaseDataPolicy.ReceivedInspectionDatePolicyVersion
        });

    /// <summary>
    /// The Claim Source the received item established, copied onto the new
    /// Case as a staff choice on the Case is: the directory record's identity,
    /// version, name and contact, as confirmed rows a later edit replaces or
    /// clears. Its provenance is the instruction that named it, the mail
    /// route that proved its sender, or the instruction text that named it.
    /// </summary>
    private static void AddClaimSource(
        CaseDataSnapshotEntity snapshot,
        IntakeReceiptEntity receipt,
        CaseAcceptanceRequest request,
        EstablishedClaimSource? established,
        DateTimeOffset acceptedAtUtc)
    {
        if (established is null)
        {
            return;
        }

        string sourceKind;
        string sourceLabel;
        string? evidencePolicyKey;
        int? evidencePolicyVersion;
        if (established.Origin == IntakeClaimSourceOrigin.Instruction)
        {
            var named = established.Field?.SuggestedValue;
            var candidates = established.Field?.Candidates ?? [];
            var candidate = candidates.FirstOrDefault(item =>
                    string.Equals(item.Value, named, StringComparison.OrdinalIgnoreCase))
                ?? (candidates.Count > 0 ? candidates[0] : null);
            sourceKind = candidate is null ? CaseDataCodes.IntakeEvidence : SourceKindOf(candidate.Source);
            sourceLabel = candidate is null
                ? "instruction claim source"
                : $"{candidate.Source}:{candidate.SourceLabel}";
            evidencePolicyKey = receipt.ExtractionPolicyKey;
            evidencePolicyVersion = receipt.ExtractionPolicyVersion;
        }
        else if (established.Origin == IntakeClaimSourceOrigin.InstructionText)
        {
            sourceKind = CaseDataCodes.IntakeEvidence;
            sourceLabel = InstructionTextSourceLabel;
            evidencePolicyKey = NamedInText.PolicyKey;
            evidencePolicyVersion = NamedInText.PolicyVersion;
        }
        else
        {
            var route = receipt.MailRouteDecision;
            var routeOwner = route?.RouteOwnerCode;
            sourceKind = CaseDataCodes.MailRoute;
            sourceLabel = string.IsNullOrWhiteSpace(routeOwner) ? "accepted mail route" : routeOwner;
            evidencePolicyKey = route?.PolicyKey;
            evidencePolicyVersion = route?.PolicyVersion;
        }
        // A fill is an addition to the Case, never a condition of it: evidence
        // with no policy identity fills nothing rather than refusing the Case.
        if (string.IsNullOrWhiteSpace(evidencePolicyKey) || evidencePolicyVersion is not >= 1)
        {
            return;
        }

        string policyKey = evidencePolicyKey;
        int policyVersion = evidencePolicyVersion.Value;
        var contact = established.ClaimSource;
        void Confirm(string fieldName, string valueType, string? value)
        {
            if (string.IsNullOrWhiteSpace(value))
            {
                return;
            }

            UpsertConfirmed(
                snapshot,
                fieldName,
                valueType,
                value,
                request.Actor.SubjectId,
                acceptedAtUtc,
                policyKey,
                policyVersion,
                sourceKind,
                sourceLabel,
                inheritUnderlying: false);
        }

        Confirm(CaseDataFieldNames.ClaimSourceId, CaseDataCodes.Text, contact.OrganizationId.ToString("D"));
        Confirm(
            CaseDataFieldNames.ClaimSourceVersion,
            CaseDataCodes.Integer,
            contact.Version.ToString(CultureInfo.InvariantCulture));
        Confirm(CaseDataFieldNames.ClaimSourceName, CaseDataCodes.Text, contact.Name);
        Confirm(CaseDataFieldNames.ClaimSourceContactTelephone, CaseDataCodes.Text, contact.Telephone);
        Confirm(CaseDataFieldNames.ClaimSourceContactEmailAddress, CaseDataCodes.Text, contact.Email);
    }

    /// <summary>
    /// The Repairer the instruction established, linked on the new Case as a
    /// staff choice on the Case is: the directory record's identity, version
    /// and name, as confirmed rows a later edit replaces or clears. The
    /// address stays the one the instruction gave. Its provenance is the
    /// instruction line that named it, its repairer or its introducer, or the
    /// instruction text that named it.
    /// </summary>
    private static void AddRepairer(
        CaseDataSnapshotEntity snapshot,
        IntakeReceiptEntity receipt,
        CaseAcceptanceRequest request,
        EstablishedRepairer? established,
        DateTimeOffset acceptedAtUtc)
    {
        if (established is null)
        {
            return;
        }

        string? evidencePolicyKey;
        int? evidencePolicyVersion;
        string sourceKind;
        string sourceLabel;
        if (established.Field is { } field)
        {
            var named = field.SuggestedValue;
            var candidates = field.Candidates;
            var candidate = candidates.FirstOrDefault(item =>
                    string.Equals(item.Value, named, StringComparison.OrdinalIgnoreCase))
                ?? (candidates.Count > 0 ? candidates[0] : null);
            sourceLabel = candidate is null
                ? "instruction repairer"
                : $"{candidate.Source}:{candidate.SourceLabel}";
            sourceKind = candidate is null ? CaseDataCodes.IntakeEvidence : SourceKindOf(candidate.Source);
            evidencePolicyKey = receipt.ExtractionPolicyKey;
            evidencePolicyVersion = receipt.ExtractionPolicyVersion;
        }
        else
        {
            sourceKind = CaseDataCodes.IntakeEvidence;
            sourceLabel = InstructionTextSourceLabel;
            evidencePolicyKey = NamedInText.PolicyKey;
            evidencePolicyVersion = NamedInText.PolicyVersion;
        }
        // A fill is an addition to the Case, never a condition of it: evidence
        // with no policy identity fills nothing rather than refusing the Case.
        if (string.IsNullOrWhiteSpace(evidencePolicyKey) || evidencePolicyVersion is not >= 1)
        {
            return;
        }

        string policyKey = evidencePolicyKey;
        int policyVersion = evidencePolicyVersion.Value;
        var contact = established.Repairer;
        void Confirm(string fieldName, string valueType, string value) =>
            UpsertConfirmed(
                snapshot,
                fieldName,
                valueType,
                value,
                request.Actor.SubjectId,
                acceptedAtUtc,
                policyKey,
                policyVersion,
                sourceKind,
                sourceLabel,
                inheritUnderlying: false);

        Confirm(CaseDataFieldNames.RepairerId, CaseDataCodes.Text, contact.OrganizationId.ToString("D"));
        Confirm(
            CaseDataFieldNames.RepairerVersion,
            CaseDataCodes.Integer,
            contact.Version.ToString(CultureInfo.InvariantCulture));
        Confirm(CaseDataFieldNames.RepairerName, CaseDataCodes.Text, contact.Name);
    }

    /// <summary>
    /// The third party insurer the instruction named, kept only where it is a
    /// recognised name: the field is never free text.
    /// </summary>
    private static void AddThirdPartyInsurer(
        CaseDataSnapshotEntity snapshot,
        IntakeReceiptEntity receipt,
        IReadOnlyList<InstructionReviewField> fields)
    {
        var field = fields.SingleOrDefault(
            item => item.ToCaseDataFieldName() == CaseDataFieldNames.ThirdPartyInsurer);
        if (field?.SuggestedValue is { } insurer && ThirdPartyInsurers.Recognised.Contains(insurer))
        {
            AddExtractedValue(snapshot, receipt, field, CaseDataFieldNames.ThirdPartyInsurer, CaseDataCodes.Text, insurer);
        }
    }

    private static void AddExtractedRepairerFact(
        CaseDataSnapshotEntity snapshot,
        IntakeReceiptEntity receipt,
        IReadOnlyList<InstructionReviewField> fields,
        string fieldName)
    {
        var field = fields.SingleOrDefault(item => item.ToCaseDataFieldName() == fieldName);
        AddExtractedValue(snapshot, receipt, field, fieldName, CaseDataCodes.Text, field?.SuggestedValue);
    }

    private static void AddResolvedInspection(
        CaseDataSnapshotEntity snapshot,
        IntakeReceiptEntity receipt,
        bool principalIsImageBased)
    {
        if (receipt.InstructionDraft is null)
        {
            return;
        }

        // The same rule the create screen applies, asked of Core rather than
        // composed again here. An Image Based Assessment Principal needs nothing
        // settled first, and anything this adds for one is replaced by the
        // Principal's own recorded mode below.
        var resolution = InspectionAddressResolutionStore.CreateSnapshot(receipt);
        if (!InspectionAddressResolutionPolicy.SatisfiesCaseCreation(
                resolution.State,
                principalIsImageBased)
            || string.IsNullOrWhiteSpace(resolution.ResolvedValue)
            || resolution.ResolvedByKind is not { } settlerKind
            || string.IsNullOrWhiteSpace(resolution.ResolvedBy)
            || resolution.ResolvedAtUtc is not { } resolvedAtUtc)
        {
            return;
        }

        var actor = resolution.ResolvedBy;
        // Where the value came from, in the terms the case record keeps: an
        // accepted suggestion is the extraction the acceptance confirmed, and
        // both a correction and a supplied address are keyed values, as any
        // Case-data edit is. The label names who keyed it: a member of staff
        // or the Automation actor, never staff for the Actor.
        var sourceKind = resolution.State == InspectionAddressResolutionState.Accepted
            ? CaseDataCodes.CaseAcceptance
            : CaseDataCodes.StaffCorrection;
        // A corrected or supplied address is the settler's own: Create case's
        // draft writes the same value back to its review field as a keyed
        // candidate ("keyed by staff"), and inheriting that row's provenance
        // would name staff for the Automation actor.
        var inheritUnderlying = resolution.State == InspectionAddressResolutionState.Accepted;
        var settledBy = InspectionAddressResolutionPolicy.SettlerWord(settlerKind);
        var addressLabel = resolution.State switch
        {
            InspectionAddressResolutionState.Corrected => $"{settledBy}-corrected inspection address",
            InspectionAddressResolutionState.Supplied => $"{settledBy}-supplied inspection address",
            _ => "accepted inspection address"
        };
        var modeLabel = resolution.State switch
        {
            InspectionAddressResolutionState.Corrected => $"{settledBy}-corrected inspection mode",
            InspectionAddressResolutionState.Supplied => $"{settledBy}-supplied inspection mode",
            _ => "accepted inspection mode"
        };
        UpsertConfirmed(
            snapshot,
            CaseDataFieldNames.InspectionAddress,
            CaseDataCodes.Text,
            resolution.ResolvedValue,
            actor,
            resolvedAtUtc,
            Ext18InspectionAddressPolicy.PolicyKey,
            Ext18InspectionAddressPolicy.PolicyVersion,
            sourceKind,
            addressLabel,
            inheritUnderlying);
        UpsertConfirmed(
            snapshot,
            CaseDataFieldNames.InspectionMode,
            CaseDataCodes.InspectionMode,
            string.Equals(
                resolution.ResolvedValue,
                Ext18InspectionAddressPolicy.ImageBasedAssessment,
                StringComparison.Ordinal)
                ? "image_based_assessment"
                : "physical_address",
            actor,
            resolvedAtUtc,
            Ext18InspectionAddressPolicy.PolicyKey,
            Ext18InspectionAddressPolicy.PolicyVersion,
            sourceKind,
            modeLabel,
            inheritUnderlying);
    }

    private static void AddAcceptedDeadline(
        CaseDataSnapshotEntity snapshot,
        IntakeReceiptEntity receipt,
        CaseAcceptanceRequest request,
        DateTimeOffset acceptedAtUtc)
    {
        if (request.AcceptedInspectionDeadline is not { } deadline)
        {
            return;
        }

        UpsertConfirmed(
            snapshot,
            CaseDataFieldNames.InspectionDeadline,
            CaseDataCodes.Date,
            deadline.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            request.Actor.SubjectId,
            acceptedAtUtc,
            receipt.ExtractionPolicyKey ?? request.CompletenessEvaluation.PolicyKey,
            receipt.ExtractionPolicyVersion ?? request.CompletenessEvaluation.PolicyVersion);
    }

    private static void AddExtractedValue(
        CaseDataSnapshotEntity snapshot,
        IntakeReceiptEntity receipt,
        IReadOnlyList<InstructionReviewField> fields,
        string fieldName,
        string valueType,
        string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return;
        }

        var sources = fields.Where(field => field.ToCaseDataFieldName() == fieldName).ToArray();
        // The typed draft already chose mobile or home telephone. Attribute
        // that exact choice, never repeat its priority rule. Equal values in
        // multiple review fields are the same printed fact, so retain the
        // first matching source; distinct values still fail closed.
        var field = sources.Length == 1
            ? sources[0]
            : sources.FirstOrDefault(item => string.Equals(item.SuggestedValue, value, StringComparison.Ordinal));
        AddExtractedValue(snapshot, receipt, field, fieldName, valueType, value);
    }

    private static void AddExtractedValue(
        CaseDataSnapshotEntity snapshot,
        IntakeReceiptEntity receipt,
        InstructionReviewField? field,
        string fieldName,
        string valueType,
        string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return;
        }

        // An item no instruction profile was selected for has no extraction
        // policy: nothing was extracted from it, and every value on its draft
        // is one a person keyed on Create case. Such a value is recorded under
        // the acceptance policy, as the Principal a person allocated and the
        // accepted deadline are. Requiring an extraction policy here refused
        // every Case from such an item. A value that claims to be extracted
        // still needs the policy that extracted it.
        var hasExtractionPolicy = !string.IsNullOrWhiteSpace(receipt.ExtractionPolicyKey)
            && receipt.ExtractionPolicyVersion is >= 1;
        if (hasExtractionPolicy || field is null)
        {
            RequirePolicy(receipt.ExtractionPolicyKey, receipt.ExtractionPolicyVersion, "instruction extraction");
        }
        if (field is null || field.HasConflict || field.Candidates.Count == 0)
        {
            throw new InvalidDataException(
                $"The accepted intake field '{fieldName}' has no unambiguous source provenance.");
        }

        var candidate = field.Candidates.Count == 1
            ? field.Candidates[0]
            : field.Candidates.FirstOrDefault(item =>
                string.Equals(item.Value, field.SuggestedValue, StringComparison.OrdinalIgnoreCase))
                ?? throw new InvalidDataException(
                    $"The accepted intake field '{fieldName}' has ambiguous source provenance.");
        if (!hasExtractionPolicy && candidate.Source != IntakeEvidenceSource.StaffCorrection)
        {
            RequirePolicy(receipt.ExtractionPolicyKey, receipt.ExtractionPolicyVersion, "instruction extraction");
        }
        snapshot.Fields.Add(new()
        {
            WorkId = snapshot.WorkId,
            Snapshot = snapshot,
            FieldName = fieldName,
            // Operator direction 2026-08-20: an unambiguous,
            // singly-provenanced extracted value is auto-added as the working
            // value (Fact), not parked as a suggestion awaiting confirmation.
            // Conflicted or ambiguous candidates never reach this method.
            ValueKind = CaseDataCodes.Fact,
            ValueType = valueType,
            Value = value,
            // A value a person keyed is not intake evidence, whatever else is
            // on the field. Recording it as evidence would have the case claim
            // the document said something it never said, and the confirmed row
            // inherits this kind, so the mislabelling would carry through.
            SourceKind = SourceKindOf(candidate.Source),
            SourceIdentity = receipt.Id.ToString("D"),
            SourceLabel = $"{candidate.Source}:{candidate.SourceLabel}",
            PolicyKey = hasExtractionPolicy ? receipt.ExtractionPolicyKey! : snapshot.CompletenessPolicyKey,
            PolicyVersion = hasExtractionPolicy ? receipt.ExtractionPolicyVersion!.Value : snapshot.CompletenessPolicyVersion
        });
    }

    private static string SourceKindOf(IntakeEvidenceSource source) => source switch
    {
        IntakeEvidenceSource.StaffCorrection => CaseDataCodes.StaffCorrection,
        // The Principal API is a provenance in its own
        // right. A value the instructing Principal stated is neither
        // something a document said nor something a person here keyed.
        IntakeEvidenceSource.PrincipalDeclaration => CaseDataCodes.PrincipalApi,
        _ => CaseDataCodes.IntakeEvidence
    };

    private static void UpsertConfirmed(
        CaseDataSnapshotEntity snapshot,
        string fieldName,
        string valueType,
        string value,
        string actor,
        DateTimeOffset confirmedAtUtc,
        string fallbackPolicyKey,
        int fallbackPolicyVersion,
        string fallbackSourceKind = CaseDataCodes.CaseAcceptance,
        string fallbackSourceLabel = "accepted case review",
        bool inheritUnderlying = true,
        string? fallbackSourceIdentity = null)
    {
        var underlying = inheritUnderlying
            ? snapshot.Fields.SingleOrDefault(
                item => item.FieldName == fieldName
                    && item.ValueKind is CaseDataCodes.Fact or CaseDataCodes.Suggestion
                    && string.Equals(item.Value, value, StringComparison.OrdinalIgnoreCase))
            : null;
        snapshot.Fields.RemoveAll(
            item => item.FieldName == fieldName && item.ValueKind == CaseDataCodes.Confirmed);
        snapshot.Fields.Add(new()
        {
            WorkId = snapshot.WorkId,
            Snapshot = snapshot,
            FieldName = fieldName,
            ValueKind = CaseDataCodes.Confirmed,
            ValueType = valueType,
            Value = value,
            SourceKind = underlying?.SourceKind ?? fallbackSourceKind,
            SourceIdentity = underlying?.SourceIdentity
                ?? snapshot.OriginIntakeReceiptId?.ToString("D")
                ?? fallbackSourceIdentity
                ?? throw new InvalidOperationException("Receipt-backed case data requires its intake receipt identity."),
            SourceLabel = underlying?.SourceLabel ?? fallbackSourceLabel,
            PolicyKey = underlying?.PolicyKey ?? fallbackPolicyKey,
            PolicyVersion = underlying?.PolicyVersion ?? fallbackPolicyVersion,
            ConfirmedByActor = actor,
            ConfirmedAtUtc = confirmedAtUtc
        });
    }

    private static string? Date(DateOnly? value) =>
        value?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    private static bool HasExplicitMilesUnit(string value)
    {
        var normalized = value.Trim();
        return normalized.EndsWith(" mi", StringComparison.OrdinalIgnoreCase)
            || normalized.EndsWith(" mile", StringComparison.OrdinalIgnoreCase)
            || normalized.EndsWith(" miles", StringComparison.OrdinalIgnoreCase);
    }

    private static void RequirePolicy(string? key, int? version, string source)
    {
        if (string.IsNullOrWhiteSpace(key) || version is null or < 1)
        {
            throw new InvalidDataException(
                $"The {source} policy identity is incomplete.");
        }
    }
}
