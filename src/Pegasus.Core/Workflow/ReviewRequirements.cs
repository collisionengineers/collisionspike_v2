using System.Security.Cryptography;
using System.Text;
using Pegasus.Core.Cases;
using Pegasus.Core.Intake;

namespace Pegasus.Core.Workflow;

/// <summary>
/// A Principal's own requirements for leaving Not ready, as the gate reads
/// them: the instruction items it no longer asks for (by Case field name),
/// the extras it asks for, and a digest of the requirements alone.
/// </summary>
public sealed record PrincipalReviewRequirements(
    IReadOnlySet<string> WaivedFields,
    bool RequireInspectionDate,
    bool RequireInHireTold,
    string Digest)
{
    /// <summary>The instruction item each relaxable requirement is, by Case field name.</summary>
    public static IReadOnlyDictionary<PrincipalRequirement, string> ItemFields { get; } =
        new Dictionary<PrincipalRequirement, string>
        {
            [PrincipalRequirement.ClaimantName] = CaseDataFieldNames.ClaimantName,
            [PrincipalRequirement.ClaimNumber] = CaseDataFieldNames.ClaimNumber,
            [PrincipalRequirement.VehicleMake] = CaseDataFieldNames.VehicleMake,
            [PrincipalRequirement.VehicleModel] = CaseDataFieldNames.VehicleModel,
            [PrincipalRequirement.AccidentCircumstances] = CaseDataFieldNames.AccidentCircumstances,
            [PrincipalRequirement.IncidentDate] = CaseDataFieldNames.IncidentDate,
            [PrincipalRequirement.InspectionAddress] = CaseDataFieldNames.InspectionAddress
        };

    public static PrincipalReviewRequirements From(PrincipalWorkflow workflow)
    {
        ArgumentNullException.ThrowIfNull(workflow);
        var waived = workflow.Requirements
            .Where(choice => choice.Setting == PrincipalRequirementSetting.NotRequired
                && ItemFields.ContainsKey(choice.Requirement))
            .Select(choice => ItemFields[choice.Requirement])
            .ToHashSet(StringComparer.Ordinal);
        var material = string.Join(
            ",",
            workflow.Requirements
                .OrderBy(choice => choice.Requirement)
                .Select(choice => $"{choice.Requirement}={choice.Setting}"));
        var digest = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(material)))[..12];
        return new(
            waived,
            workflow.SettingFor(PrincipalRequirement.InspectionDate) == PrincipalRequirementSetting.Required,
            workflow.SettingFor(PrincipalRequirement.InHireTold) == PrincipalRequirementSetting.Required,
            digest);
    }
}

/// <summary>
/// The Case facts a Principal's own requirements read, as the Case holds them
/// now: the required instruction items its data does not answer (by Case
/// field name), and whether its Inspection date and In hire are recorded.
/// </summary>
public sealed record CaseRequirementFacts(
    IReadOnlySet<string> MissingInstructionFields,
    bool InspectionDateRecorded,
    bool InHireTold)
{
    /// <param name="privateCustomer">A one-off Case is asked no claim number.</param>
    public static CaseRequirementFacts From(CaseEditableData data, bool privateCustomer)
    {
        ArgumentNullException.ThrowIfNull(data);
        var missing = InstructionDraftCompleteness.MissingCaseFieldNames(data, privateCustomer);
        return new(
            InstructionDraftFields.All
                .Where(field => missing.Contains(field.Label, StringComparer.Ordinal))
                .Select(field => field.CaseDataFieldName)
                .ToHashSet(StringComparer.Ordinal),
            data.InspectionDate is not null,
            data.InHire is not null);
    }

    /// <summary>
    /// The same facts for a Case the automatic route created: it counts its
    /// instruction complete except the claim facts its data does not answer
    /// (cases.md, The automatic route), and a Principal's relaxed items keep
    /// that credit.
    /// </summary>
    public CaseRequirementFacts WithAutomaticCredit(IReadOnlyList<string> missingClaimFieldLabels)
    {
        ArgumentNullException.ThrowIfNull(missingClaimFieldLabels);
        return this with
        {
            MissingInstructionFields = InstructionDraftFields.All
                .Where(field => missingClaimFieldLabels.Contains(field.Label, StringComparer.Ordinal))
                .Select(field => field.CaseDataFieldName)
                .ToHashSet(StringComparer.Ordinal)
        };
    }
}
