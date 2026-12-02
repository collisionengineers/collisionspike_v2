using Pegasus.Core.Intake;

namespace Pegasus.Core.Tests.Intake.CaseMatching;

public sealed class RegistrationCaseNarrowerTests
{
    private static readonly Guid CaseA = Guid.Parse("20000000-0000-0000-0000-000000000001");
    private static readonly Guid CaseB = Guid.Parse("20000000-0000-0000-0000-000000000002");
    private static readonly DateOnly Earlier = new(2031, 4, 1);
    private static readonly DateOnly Later = new(2031, 5, 1);

    [Fact]
    public void OneCaseIsTheAnswerWithOrWithoutADate()
    {
        MailAssociationRegistrationCandidate[] candidates = [new(CaseA, Earlier)];

        Assert.Equal(CaseA, RegistrationCaseNarrower.OnlyCase(candidates, null));
        Assert.Equal(CaseA, RegistrationCaseNarrower.OnlyCase(candidates, Earlier));
        Assert.Equal(CaseA, RegistrationCaseNarrower.OnlyCase(candidates, Later));
    }

    [Fact]
    public void TwoCasesWithNoDateStayTwo()
    {
        MailAssociationRegistrationCandidate[] candidates = [new(CaseA, Earlier), new(CaseB, Later)];

        Assert.Equal([CaseA, CaseB], RegistrationCaseNarrower.Narrow(candidates, null));
        Assert.Null(RegistrationCaseNarrower.OnlyCase(candidates, null));
    }

    [Fact]
    public void AnEqualIncidentDateKeepsOnlyThatCase()
    {
        MailAssociationRegistrationCandidate[] candidates = [new(CaseA, Earlier), new(CaseB, Later)];

        Assert.Equal(CaseB, RegistrationCaseNarrower.OnlyCase(candidates, Later));
    }

    [Fact]
    public void ADateThatMatchesNoneOfSeveralLeavesNone()
    {
        MailAssociationRegistrationCandidate[] candidates = [new(CaseA, Earlier), new(CaseB, null)];

        Assert.Empty(RegistrationCaseNarrower.Narrow(candidates, Later));
        Assert.Null(RegistrationCaseNarrower.OnlyCase(candidates, Later));
    }

    [Fact]
    public void ACaseListedTwiceIsOneCase()
    {
        MailAssociationRegistrationCandidate[] candidates = [new(CaseA, Earlier), new(CaseA, Earlier)];

        Assert.Equal(CaseA, RegistrationCaseNarrower.OnlyCase(candidates, Later));
    }

    [Fact]
    public void NoCandidatesIsNoCase()
    {
        Assert.Empty(RegistrationCaseNarrower.Narrow([], Earlier));
        Assert.Null(RegistrationCaseNarrower.OnlyCase([], null));
    }
}
