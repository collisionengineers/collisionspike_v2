using Microsoft.EntityFrameworkCore;
using Pegasus.Core.Assessment;
using Pegasus.Core.Cases;
using Pegasus.Core.Lifecycle;

namespace Pegasus.Infrastructure.Persistence;

/// <summary>
/// The Claim Source rule of an Inspection + Audit Case, read live: Create audit
/// asks it inside its transaction and the Case page and Cases list ask it with
/// the frame, so all three see the setting as the Administrator last saved it.
/// </summary>
internal static class EfCaseAuditLimit
{
    private const string TotalLossOutcome = "total_loss";

    /// <summary>
    /// The rule of the Claim Source the Case's <paramref name="workId"/> names,
    /// or null when the Case names none or its Claim Source allows Audit
    /// reports. The Inspection's outcome is read only when the setting turns on it.
    /// </summary>
    public static async Task<CaseAuditLimit?> ReadAsync(
        PegasusDbContext context, Guid workId, CancellationToken cancellationToken)
    {
        var recorded = await context.CaseDataFields.AsNoTracking()
            .Where(field => field.WorkId == workId
                && field.FieldName == CaseDataFieldNames.ClaimSourceId
                && (field.ValueKind == CaseDataCodes.Confirmed || field.ValueKind == CaseDataCodes.Fact))
            // Staff's confirmed row (an emptied box reads as none) before a fill's fact.
            .OrderBy(field => field.ValueKind == CaseDataCodes.Confirmed ? 0 : 1)
            .Select(field => field.Value)
            .FirstOrDefaultAsync(cancellationToken);
        if (!Guid.TryParse(recorded, out var claimSourceId))
        {
            return null;
        }

        var source = await context.Organizations.AsNoTracking()
            .Where(item => item.Id == claimSourceId && item.Role == "claim_source")
            .Select(item => new { item.Name, item.AuditReports })
            .FirstOrDefaultAsync(cancellationToken);
        if (source is null || source.AuditReports == ClaimSourceAuditReportsPolicy.AllowCode)
        {
            return null;
        }

        var setting = ClaimSourceAuditReportsPolicy.Parse(source.AuditReports);
        var totalLoss = setting == ClaimSourceAuditReports.NotOnTotalLoss
            && await context.CaseAssessmentFields.AsNoTracking()
                .AnyAsync(
                    field => field.WorkId == workId
                        && field.FieldPath == AssessmentVocabulary.Outcome
                        && field.Value == TotalLossOutcome,
                    cancellationToken);
        return new(source.Name, setting, totalLoss);
    }
}
