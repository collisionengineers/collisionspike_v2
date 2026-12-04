using Pegasus.Core.Cases;
using Pegasus.Core.Workflow;

namespace Pegasus.Core.Tests.Workflow;

/// <summary>
/// The Review gate as a Principal's own requirements change it: the standard
/// is untouched, a relaxed item passes on current facts without setting the
/// stored latch, and an extra is judged on current facts.
/// </summary>
public sealed class PrincipalReviewRequirementsTests
{
    private static readonly CaseWorkflowConfiguration Office = new("case-workflow", 2);

    private static PrincipalWorkflow Requiring(params PrincipalRequirementChoice[] choices) =>
        PrincipalWorkflow.Normalize(new(PrincipalWorkflow.CurrentVersion, choices, []));

    private static PrincipalRequirementChoice NotRequired(PrincipalRequirement requirement) =>
        new(requirement, PrincipalRequirementSetting.NotRequired);

    private static PrincipalRequirementChoice Required(PrincipalRequirement requirement) =>
        new(requirement, PrincipalRequirementSetting.Required);

    private static CaseRequirementFacts Facts(bool inspectionDate = true, bool inHire = true, params string[] missing) =>
        new(missing.ToHashSet(StringComparer.Ordinal), inspectionDate, inHire);

    [Fact]
    public void APrincipalWithNoRequirementsGetsTheOfficeConfigurationItself()
    {
        Assert.Same(Office, Office.ForPrincipal(PrincipalWorkflow.Standard));
    }

    [Fact]
    public void TheStandardReadsOnlyTheStoredLatchesWhateverTheCurrentFactsSay()
    {
        var facts = new CaseCompleteness(false, true) { Current = Facts() };

        Assert.Equal(["Instructions"], Office.MissingRequirements(facts, CaseVehicleGate.Open));
    }

    [Fact]
    public void ARelaxedItemLetsCurrentFactsPassTheInstructionWithoutTheLatch()
    {
        var configuration = Office.ForPrincipal(Requiring(NotRequired(PrincipalRequirement.AccidentCircumstances)));
        var onlyThatMissing = new CaseCompleteness(false, true)
        {
            Current = Facts(missing: [CaseDataFieldNames.AccidentCircumstances])
        };
        var anotherMissing = new CaseCompleteness(false, true)
        {
            Current = Facts(missing: [CaseDataFieldNames.AccidentCircumstances, CaseDataFieldNames.VehicleMake])
        };

        Assert.Empty(configuration.MissingRequirements(onlyThatMissing, CaseVehicleGate.Open));
        Assert.Equal(["Instructions"], configuration.MissingRequirements(anotherMissing, CaseVehicleGate.Open));
        Assert.False(onlyThatMissing.InstructionComplete);
    }

    [Fact]
    public void WithoutCurrentFactsOnlyTheLatchCounts()
    {
        var configuration = Office.ForPrincipal(Requiring(NotRequired(PrincipalRequirement.AccidentCircumstances)));

        Assert.Equal(
            ["Instructions"],
            configuration.MissingRequirements(new CaseCompleteness(false, true), CaseVehicleGate.Open));
    }

    [Fact]
    public void ImagesCanBeWaivedOrRequiredAgainstTheOffice()
    {
        var waived = Office.ForPrincipal(Requiring(NotRequired(PrincipalRequirement.Images)));
        var officeOff = Office with { RequireImages = false };
        var required = officeOff.ForPrincipal(Requiring(Required(PrincipalRequirement.Images)));
        var noImages = new CaseCompleteness(true, false);

        Assert.Empty(waived.MissingRequirements(noImages, CaseVehicleGate.Open));
        Assert.Equal(["Images"], required.MissingRequirements(noImages, CaseVehicleGate.Open));
        Assert.False(noImages.ImagesComplete);
    }

    [Fact]
    public void AnExtraIsJudgedOnCurrentFacts()
    {
        var configuration = Office.ForPrincipal(Requiring(
            Required(PrincipalRequirement.InspectionDate),
            Required(PrincipalRequirement.InHireTold)));

        Assert.Equal(
            [CaseWorkflowConfiguration.InspectionDateRequirement, CaseWorkflowConfiguration.InHireRequirement],
            configuration.MissingRequirements(
                new CaseCompleteness(true, true) { Current = Facts(inspectionDate: false, inHire: false) },
                CaseVehicleGate.Open));
        Assert.Empty(configuration.MissingRequirements(
            new CaseCompleteness(true, true) { Current = Facts() },
            CaseVehicleGate.Open));
    }

    [Fact]
    public void TheVehicleGateCannotBeRelaxed()
    {
        var configuration = Office.ForPrincipal(Requiring(NotRequired(PrincipalRequirement.Instructions)));

        Assert.Equal(
            [CaseWorkflowConfiguration.VehicleRegistrationRequirement, CaseWorkflowConfiguration.VehicleMileageRequirement],
            configuration.MissingRequirements(new CaseCompleteness(false, true), new CaseVehicleGate(false, false)));
    }

    [Fact]
    public void ACustomisedPrincipalHasItsOwnPolicyKeyThatOnlyItsRequirementsChange()
    {
        var images = Requiring(NotRequired(PrincipalRequirement.Images));
        var imagesWithARule = PrincipalWorkflow.Normalize(images with
        {
            Rules =
            [
                new(Guid.NewGuid(), true, PrincipalRuleEvent.CaseCreated, null, [],
                    [new(PrincipalRuleActionKind.SetInspectionDateToday)])
            ]
        });

        var key = Office.ForPrincipal(images).PolicyKey;

        Assert.StartsWith("case-workflow+p:", key, StringComparison.Ordinal);
        Assert.Equal(key, Office.ForPrincipal(imagesWithARule).PolicyKey);
        Assert.NotEqual(key, Office.ForPrincipal(Requiring(NotRequired(PrincipalRequirement.VehicleMake))).PolicyKey);
        Assert.Equal(Office.PolicyVersion, Office.ForPrincipal(images).PolicyVersion);
    }

    [Fact]
    public void TheAutomaticRouteKeepsItsCreditUnderARelaxedItem()
    {
        var facts = new CaseRequirementFacts(
            new HashSet<string>(StringComparer.Ordinal)
            {
                CaseDataFieldNames.ClaimantName,
                CaseDataFieldNames.AccidentCircumstances
            },
            true,
            false).WithAutomaticCredit(["Claimant name"]);

        Assert.Equal([CaseDataFieldNames.ClaimantName], facts.MissingInstructionFields);
    }
}
