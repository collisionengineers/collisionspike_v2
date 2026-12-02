using Pegasus.Core.ImageIntake;

namespace Pegasus.Core.Tests.ImageIntake;

public sealed class ImageIntakeGroupRoutingPolicyTests
{
    [Fact]
    public void PlateOverviewAndUnreadableDamageCloseupShareOneCase()
    {
        var result = ImageIntakeGroupRoutingPolicy.Evaluate(
        [
            Member(VrmRecognitionOutcomeKind.Suggested, "AC04", 0.95),
            Member(VrmRecognitionOutcomeKind.NoReadableResult, null, null)
        ],
        expectedMemberCount: 2);

        Assert.Equal(ImageIntakeGroupRoutingDecision.HandOffToImageIntake, result.Decision);
        Assert.Equal("AC04", result.NormalizedRegistration);
    }

    [Fact]
    public void ConflictingReadsRouteToUnidentifiedWithSpecificReason()
    {
        var result = ImageIntakeGroupRoutingPolicy.Evaluate(
        [
            Member(VrmRecognitionOutcomeKind.Suggested, "AC04", 0.95),
            Member(VrmRecognitionOutcomeKind.Suggested, "BD05", 0.95)
        ],
        expectedMemberCount: 2);

        Assert.Equal(ImageIntakeGroupRoutingDecision.RouteToUnidentified, result.Decision);
        Assert.Equal("conflicting_vrms", result.ReasonCode);
    }

    [Fact]
    public void ATruncatedReadBesideTheFullReadIsOneRegistration()
    {
        var result = ImageIntakeGroupRoutingPolicy.Evaluate(
        [
            Member(VrmRecognitionOutcomeKind.Suggested, "AK24", 0.85),
            Member(VrmRecognitionOutcomeKind.Suggested, "AK24UYD", 0.89)
        ],
        expectedMemberCount: 2);

        Assert.Equal(ImageIntakeGroupRoutingDecision.HandOffToImageIntake, result.Decision);
        Assert.Equal("AK24UYD", result.NormalizedRegistration);
    }

    [Fact]
    public void TwoFullPlatesStillConflict()
    {
        var result = ImageIntakeGroupRoutingPolicy.Evaluate(
        [
            Member(VrmRecognitionOutcomeKind.Suggested, "AK24UYD", 0.89),
            Member(VrmRecognitionOutcomeKind.Suggested, "AK24UYE", 0.89)
        ],
        expectedMemberCount: 2);

        Assert.Equal(ImageIntakeGroupRoutingDecision.RouteToUnidentified, result.Decision);
        Assert.Equal("conflicting_vrms", result.ReasonCode);
    }

    [Fact]
    public void ConflictingPhotographsWithinOnePdfRouteToUnidentified()
    {
        var receiptId = Guid.NewGuid();
        var result = ImageIntakeGroupRoutingPolicy.Evaluate(
        [
            new(receiptId, true, VrmRecognitionOutcomeKind.Suggested, "AC04", 0.95),
            new(receiptId, true, VrmRecognitionOutcomeKind.Suggested, "BD05", 0.95)
        ],
        expectedMemberCount: 1);

        Assert.Equal(ImageIntakeGroupRoutingDecision.RouteToUnidentified, result.Decision);
        Assert.Equal("conflicting_vrms", result.ReasonCode);
    }

    [Fact]
    public void AllUnreadableImagesRouteToUnidentifiedWithSpecificReason()
    {
        var result = ImageIntakeGroupRoutingPolicy.Evaluate(
        [
            Member(VrmRecognitionOutcomeKind.NoReadableResult, null, null),
            Member(VrmRecognitionOutcomeKind.NoReadableResult, null, null)
        ],
        expectedMemberCount: 2);

        Assert.Equal(ImageIntakeGroupRoutingDecision.RouteToUnidentified, result.Decision);
        Assert.Equal("group_no_accepted_vrm", result.ReasonCode);
    }

    [Fact]
    public void IncompleteMemberWaitsWithoutRouting()
    {
        var result = ImageIntakeGroupRoutingPolicy.Evaluate(
            [Member(VrmRecognitionOutcomeKind.Suggested, "AC04", 0.95)],
            expectedMemberCount: 2);

        Assert.Equal(ImageIntakeGroupRoutingDecision.WaitingForMembers, result.Decision);
    }

    /// <summary>
    /// One usable registration hands the group to Image intake; no group
    /// associates a Case while it routes.
    /// </summary>
    [Fact]
    public void OneUsableVrmHandsOffToImageIntake()
    {
        var result = ImageIntakeGroupRoutingPolicy.Evaluate(
        [
            Member(VrmRecognitionOutcomeKind.Suggested, "AC04", 0.95),
            Member(VrmRecognitionOutcomeKind.NoReadableResult, null, null)
        ],
        expectedMemberCount: 2);

        Assert.Equal(ImageIntakeGroupRoutingDecision.HandOffToImageIntake, result.Decision);
        Assert.Equal("AC04", result.NormalizedRegistration);
        Assert.Equal("group_single_vrm", result.ReasonCode);
    }

    /// <summary>
    /// Upload planning, 13 September: a member that could not be read travels
    /// with the group. It is flagged on its row, never decides for the group, and
    /// a group of nothing but unreadable files is one Unidentified item.
    /// </summary>
    [Fact]
    public void AMemberThatCouldNotBeReadTravelsWithTheGroupAndDoesNotVetoIt()
    {
        var result = ImageIntakeGroupRoutingPolicy.Evaluate(
        [
            Member(VrmRecognitionOutcomeKind.Suggested, "AC04", 0.95),
            new(Guid.NewGuid(), false, VrmRecognitionOutcomeKind.TechnicalFailure, null, null, "corrupt", CouldNotBeRead: true)
        ],
        expectedMemberCount: 2);

        Assert.Equal(ImageIntakeGroupRoutingDecision.HandOffToImageIntake, result.Decision);
        Assert.Equal("AC04", result.NormalizedRegistration);
    }

    [Fact]
    public void AGroupOfOnlyUnreadableFilesIsOneUnidentifiedItem()
    {
        var result = ImageIntakeGroupRoutingPolicy.Evaluate(
        [
            new(Guid.NewGuid(), false, VrmRecognitionOutcomeKind.TechnicalFailure, null, null, "corrupt", CouldNotBeRead: true),
            new(Guid.NewGuid(), false, VrmRecognitionOutcomeKind.NoReadableResult, null, null, null, CouldNotBeRead: true)
        ],
        expectedMemberCount: 2);

        Assert.Equal(ImageIntakeGroupRoutingDecision.RouteToUnidentified, result.Decision);
        Assert.Equal("group_could_not_be_read", result.ReasonCode);
    }

    private static ImageIntakeGroupMemberRecognition Member(
        VrmRecognitionOutcomeKind outcome,
        string? registration,
        double? confidence) =>
        new(Guid.NewGuid(), true, outcome, registration, confidence);
}
