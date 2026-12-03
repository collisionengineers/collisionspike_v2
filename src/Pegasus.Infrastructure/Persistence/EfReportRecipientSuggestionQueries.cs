using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Pegasus.Core.Assessment;
using Pegasus.Core.Cases;
using Pegasus.Core.Intake;
using Pegasus.Core.Operations;
using Pegasus.Core.Reports;

namespace Pegasus.Infrastructure.Persistence;

/// <summary>
/// Reads the report dispatch facts of a Case: the Principal, its report
/// sending rules and its report names, the retained instruction e-mail and the mailbox holding it,
/// the Case's Claim Source, Repairer, type and outcome, the work whose report
/// is being sent, the filed estimates, the files the Principal's Offer ticks
/// may offer, and whether the vehicle is a previous job.
/// </summary>
public sealed class EfReportRecipientSuggestionQueries(
    IDbContextFactory<PegasusDbContext> contextFactory) : IReportRecipientSuggestionQueries
{
    private static readonly JsonSerializerOptions RetainedJsonOptions = new(JsonSerializerDefaults.Web);

    public async Task<ReportDispatchFacts?> GetAsync(
        Guid caseId,
        CaseWorkSelector work,
        CancellationToken cancellationToken)
    {
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        var row = await (from @case in context.Cases.AsNoTracking()
                         join principal in context.Principals.AsNoTracking() on @case.PrincipalId equals principal.Id
                         join receipt in context.Set<IntakeReceiptEntity>().AsNoTracking() on @case.OriginIntakeReceiptId equals receipt.Id into receipts
                         from receipt in receipts.DefaultIfEmpty()
                         join route in context.IntakeMailRouteDecisions.AsNoTracking() on receipt.Id equals route.IntakeReceiptId into routes
                         from route in routes.DefaultIfEmpty()
                         where @case.Id == caseId
                         select new
                         {
                             @case.PrincipalId,
                             @case.Reference,
                             @case.AuditReference,
                             @case.Type,
                             @case.AuditWorkflow,
                             @case.Year,
                             @case.Sequence,
                             HasPrimaryWork = context.CaseWorks.Any(item => item.CaseId == @case.Id && item.Kind == CaseWorkKinds.Primary),
                             HasAuditWork = context.CaseWorks.Any(item => item.CaseId == @case.Id && item.Kind == CaseWorkKinds.Audit),
                             PrincipalCode = principal.Code,
                             PrincipalName = principal.Organization.Name,
                             principal.ReportSendingRulesJson,
                             principal.InspectionReportNameFirst,
                             principal.InspectionReportNameResend,
                             principal.AuditReportNameFirst,
                             principal.AuditReportNameResend,
                             principal.AuditReportNameInitial,
                             ReceiptChannel = receipt == null ? null : receipt.SourceChannel,
                             ReceiptToken = receipt == null ? null : receipt.ExternalReceiptToken,
                             // The route's own effective sender only: an unresolved
                             // sender adds no address, as the chaser reads it.
                             EffectiveSender = route == null
                                 ? null
                                 : route.EffectiveSenderAddress
                         })
            .SingleOrDefaultAsync(cancellationToken);
        if (row is null)
        {
            return null;
        }

        // The email names the report of the work it delivers.
        if (!row.HasPrimaryWork) throw new InvalidDataException($"Case '{caseId}' has no primary work.");
        // Same rule as CaseWorkSet.Select: Current is Audit when Audit work exists, else Primary.
        var workKind = work == CaseWorkSelector.Current && row.HasAuditWork ? CaseWorkKind.Audit : CaseWorkKind.Primary;
        var reportReference = CaseReferenceFormat.ReportReference(
            new CaseIdentity(caseId, row.PrincipalCode, row.Year, row.Sequence, row.Reference, row.AuditReference),
            workKind);
        var rules = EfOrganizationAdministration.ReadReportSending(row.ReportSendingRulesJson);

        // The instruction the Case was opened from. A message in a polled
        // mailbox is replied to; an uploaded e-mail sits in no mailbox, so it
        // gives nothing to reply from.
        ReportInstructionMessage? instruction = null;
        if (!string.IsNullOrEmpty(row.ReceiptToken))
        {
            var retained = await context.RetainedMailboxMessages.AsNoTracking()
                .Where(message => message.ExternalReceiptToken == row.ReceiptToken)
                .OrderBy(message => message.MailboxId == null)
                .ThenBy(message => message.Id)
                .Select(message => new
                {
                    message.Id,
                    message.MailboxId,
                    message.MailboxAddress,
                    message.ImmutableMessageId,
                    message.InternetMessageIdentity,
                    message.ConversationIdentity,
                    message.CcAddressesJson,
                    message.Subject,
                    message.SenderAddress,
                    message.BodyPlainText
                })
                .FirstOrDefaultAsync(cancellationToken);
            if (retained is not null && row.ReceiptChannel == "mailbox" && retained.MailboxId is { } mailboxId)
            {
                // A staff forward held in instructions@ is answered as
                // though the original had arrived directly, so its Cc is
                // the original's own, less the mailbox that forwarded it.
                var cc = StaffMailAnswer.OriginalSender(
                        retained.MailboxAddress, retained.SenderAddress, row.EffectiveSender) is null
                    ? JsonSerializer.Deserialize<string[]>(retained.CcAddressesJson, RetainedJsonOptions) ?? []
                    : StaffForwardBodyCleaner.ForwardedRecipients(retained.BodyPlainText ?? string.Empty).Cc
                        .Where(address => !string.Equals(
                            address, retained.SenderAddress?.Trim(), StringComparison.OrdinalIgnoreCase))
                        .ToArray();
                instruction = new ReportInstructionMessage(
                    retained.Id,
                    mailboxId,
                    retained.MailboxAddress,
                    retained.ImmutableMessageId,
                    retained.InternetMessageIdentity,
                    retained.ConversationIdentity,
                    row.EffectiveSender,
                    cc,
                    retained.Subject,
                    retained.SenderAddress);
            }
        }

        // The Case's own facts, for the work being delivered: each is the
        // accepted value, confirmed or else the intake fact.
        var workIds = CaseWorkScope.SelectedIds(context, caseId, work);
        var fields = await context.CaseDataFields.AsNoTracking()
            .Where(field => workIds.Contains(field.WorkId)
                && (field.FieldName == CaseDataFieldNames.ClaimSourceId
                    || field.FieldName == CaseDataFieldNames.RepairerId
                    || field.FieldName == CaseDataFieldNames.VehicleRegistration
                    || field.FieldName == CaseDataFieldNames.InHire))
            .ToArrayAsync(cancellationToken);
        var claimSourceId = ContactId(CaseDataFieldValues.Accepted(fields, CaseDataFieldNames.ClaimSourceId));
        var repairerId = ContactId(CaseDataFieldValues.Accepted(fields, CaseDataFieldNames.RepairerId));
        var registration = CaseDataFieldValues.Accepted(fields, CaseDataFieldNames.VehicleRegistration);
        var inHire = CaseDataFieldValues.Accepted(fields, CaseDataFieldNames.InHire) switch
        {
            "true" => true,
            "false" => false,
            _ => (bool?)null
        };
        var outcome = await context.CaseAssessmentFields.AsNoTracking()
            .Where(field => workIds.Contains(field.WorkId) && field.FieldPath == AssessmentVocabulary.Outcome)
            .Select(field => field.Value)
            .FirstOrDefaultAsync(cancellationToken);

        // "Previous job" is read only when a rule names it.
        var previousJob = rules.Names(ReportSendingFact.PreviousJob)
            && CaseRegistration.Normalize(registration) is { } vehicle
            && await PreviousJobAsync(context, caseId, row.PrincipalId, vehicle, cancellationToken);

        // The Case's External estimates and Repair invoices are read only
        // when an action can offer them, and its CE estimates only on a
        // Garage authorisation and invoice Audit, whose initial report's
        // send offers them.
        var offers = rules.MayAttach(ReportSendingFile.OfferExternalEstimates)
            || rules.MayAttach(ReportSendingFile.OfferRepairInvoices)
            || CaseGarage.Applies(row.Type, row.AuditWorkflow);
        IReadOnlyList<OfferedCaseFile> offerable = offers
            ? await EfFiledEstimateAttachmentQueries.ReadOfferableAsync(context, caseId, cancellationToken)
            : [];

        // The names of the contacts the Case chose and the rules name, for the
        // rule labels.
        var contactIds = new[] { claimSourceId, repairerId }
            .OfType<Guid>()
            .Concat(rules.Rules
                .SelectMany(rule => rule.If.SelectMany(group => group))
                .Where(condition => condition.Fact is ReportSendingFact.ClaimSource or ReportSendingFact.Repairer)
                .SelectMany(condition => condition.Values)
                .Select(value => Guid.TryParse(value, out var id) ? id : Guid.Empty)
                .Where(id => id != Guid.Empty))
            .Distinct()
            .ToArray();
        var names = contactIds.Length == 0
            ? new Dictionary<Guid, string>()
            : await context.Organizations.AsNoTracking()
                .Where(organization => contactIds.Contains(organization.Id))
                .ToDictionaryAsync(organization => organization.Id, organization => organization.Name, cancellationToken);

        return new ReportDispatchFacts(
            reportReference,
            registration,
            row.PrincipalName,
            rules,
            instruction,
            claimSourceId,
            claimSourceId is { } claimSource && names.TryGetValue(claimSource, out var claimSourceName) ? claimSourceName : null,
            repairerId,
            repairerId is { } repairer && names.TryGetValue(repairer, out var repairerName) ? repairerName : null,
            outcome)
        {
            OriginalSender = row.EffectiveSender,
            CaseType = CaseTypeCodes.Parse(row.Type),
            ReportNames = new(
                row.InspectionReportNameFirst,
                row.InspectionReportNameResend,
                row.AuditReportNameFirst,
                row.AuditReportNameResend,
                row.AuditReportNameInitial),
            ReportWork = workKind,
            ContactNames = names,
            FiledEstimates = await EfFiledEstimateAttachmentQueries.ReadAsync(context, caseId, cancellationToken),
            OfferableFiles = offerable,
            PreviousJob = previousJob,
            InHire = inHire
        };
    }

    /// <summary>
    /// Whether another Case of the Principal whose accepted registration is
    /// <paramref name="vehicle"/> (compared without spaces, hyphens or case,
    /// as the Cases search compares it) has a report send that left: one
    /// accepted or observed in Sent, as the send history counts it. An
    /// initial report's send does not make a Previous job.
    /// </summary>
    private static Task<bool> PreviousJobAsync(
        PegasusDbContext context, Guid caseId, Guid principalId, string vehicle, CancellationToken cancellationToken)
    {
        var sameVehicle =
            from work in context.CaseWorks.AsNoTracking()
            join field in context.CaseDataFields.AsNoTracking() on work.Id equals field.WorkId
            where work.CaseId != caseId
                && field.FieldName == CaseDataFieldNames.VehicleRegistration
                && (field.ValueKind == CaseDataCodes.Confirmed
                    || (field.ValueKind == CaseDataCodes.Fact
                        && !context.CaseDataFields.Any(confirmed => confirmed.WorkId == field.WorkId
                            && confirmed.FieldName == CaseDataFieldNames.VehicleRegistration
                            && confirmed.ValueKind == CaseDataCodes.Confirmed)))
                && field.Value.Replace(" ", "").Replace("-", "") == vehicle
            select work.CaseId;
        return (from send in context.Set<StaffMailSendOperationEntity>().AsNoTracking()
                join generation in context.Set<CaseReportGenerationEntity>().AsNoTracking() on send.ContextId equals generation.Id
                join other in context.Cases.AsNoTracking() on generation.CaseId equals other.Id
                where send.Purpose == StaffMailPurpose.CaseReport
                    && !generation.IsInitial
                    && (send.State == StaffMailState.Submitted || send.State == StaffMailState.Sent)
                    && other.PrincipalId == principalId
                    && sameVehicle.Contains(other.Id)
                select send.Id)
            .AnyAsync(cancellationToken);
    }

    private static Guid? ContactId(string? value) =>
        Guid.TryParse(value, out var id) && id != Guid.Empty ? id : null;
}
