using Pegasus.Core.Identity;
using Pegasus.Core.Intake;
using Pegasus.Core.Intake.Unidentified;

namespace Pegasus.Core.ImageIntake;

/// <summary>
/// The one decision table for an image submission group: a manual upload of
/// more than one image, or a photo link's batch that settled with no Case.
/// Recognition is evaluated across the whole group, so a close-up that
/// has no plate cannot detach itself from an overview that identifies the
/// vehicle. No group associates a Case while it routes.
/// </summary>
public enum ImageIntakeGroupRoutingDecision
{
    WaitingForMembers,
    WaitingForRecognition,
    HandOffToImageIntake,
    RouteToUnidentified,
    TechnicalFailure
}

public sealed record ImageIntakeGroupMemberRecognition(
    Guid ReceiptId,
    bool IsTerminal,
    VrmRecognitionOutcomeKind Outcome,
    string? NormalizedRegistration,
    double? Confidence,
    string? FailureCode = null,
    // A member whose file could not be read (Upload planning, 13 September). It
    // travels with the group and never decides for it: it is neither a
    // recognition failure nor a vote, and a group of nothing but such members
    // is one Unidentified item.
    bool CouldNotBeRead = false);

public sealed record ImageIntakeGroupRoutingResult(
    ImageIntakeGroupRoutingDecision Decision,
    string? NormalizedRegistration,
    string ReasonCode);

public static class ImageIntakeGroupRoutingPolicy
{
    internal static RegisterUnidentifiedRequest BuildUnidentifiedRegistrationRequest(
        IntakeSubmissionGroup group,
        string reason) => new(
            UnidentifiedOrigin.SubmissionGroup(group.Id),
            reason switch
            {
                "conflicting_vrms" => UnidentifiedReasonCode.ConflictingIdentification,
                "group_no_accepted_vrm" => UnidentifiedReasonCode.NoUsableIdentification,
                "group_could_not_be_read" => UnidentifiedReasonCode.CouldNotBeRead,
                _ => UnidentifiedReasonCode.TechnicalProcessingFailure
            },
            reason,
            ActionActor.SystemWorker(ImageIntakeAutomation.ActorId),
            $"unidentified:image-group:{group.Id:N}",
            group.ReceivedAtUtc);

    public static ImageIntakeGroupRoutingResult Evaluate(
        IReadOnlyList<ImageIntakeGroupMemberRecognition> members,
        int expectedMemberCount)
    {
        ArgumentNullException.ThrowIfNull(members);
        ArgumentOutOfRangeException.ThrowIfLessThan(expectedMemberCount, 1);

        if (members.Count < expectedMemberCount)
        {
            return new(
                ImageIntakeGroupRoutingDecision.WaitingForMembers,
                null,
                "group_members_incomplete");
        }

        // A member that could not be read is flagged on its row and travels with
        // the group; it neither waits for recognition nor vetoes the others.
        var readable = members.Where(member => !member.CouldNotBeRead).ToArray();
        if (readable.Length == 0)
        {
            return new(
                ImageIntakeGroupRoutingDecision.RouteToUnidentified,
                null,
                "group_could_not_be_read");
        }

        if (readable.Any(member => !member.IsTerminal))
        {
            return new(
                ImageIntakeGroupRoutingDecision.WaitingForRecognition,
                null,
                "group_recognition_incomplete");
        }

        if (readable.Any(member => member.Outcome is VrmRecognitionOutcomeKind.TechnicalFailure
                or VrmRecognitionOutcomeKind.Unavailable))
        {
            return new(
                ImageIntakeGroupRoutingDecision.TechnicalFailure,
                null,
                "group_recognition_failure");
        }

        var registrations = VrmRecognitionProvisionalBar.DistinctAcceptedRegistrations(readable);

        // One accepted registration hands the group to Image intake whatever
        // Cases carry it: no group associates while it routes.
        var reason = registrations.Length switch
        {
            0 => "group_no_accepted_vrm",
            1 => "group_single_vrm",
            _ => "conflicting_vrms"
        };
        var decision = registrations.Length == 1
            ? ImageIntakeGroupRoutingDecision.HandOffToImageIntake
            : ImageIntakeGroupRoutingDecision.RouteToUnidentified;
        return new(
            decision,
            registrations.Length == 1 ? registrations[0] : null,
            reason);
    }
}
