using Pegasus.Core.Identity;
using Pegasus.Core.Intake;
using Pegasus.Core.Intake.ThirdPartyReports;
using Pegasus.Core.Custody;

namespace Pegasus.Core.ImageIntake;

/// <summary>The reasons automatic association leaves a registered image record to staff.</summary>
public enum ImageIntakeAutomationWithheld
{
    /// <summary>A known Principal has no eligible Case with this registration.</summary>
    PrincipalDisagrees,

    /// <summary>More than one eligible Case, or candidate, fits the registration.</summary>
    RegistrationAmbiguous
}

/// <summary>
/// The incident date as an excluding rule, never a matching one: a
/// Case whose incident date differs from the accident date a photo link's
/// sender typed is not a candidate for its photos, at the routing, at the
/// settle and at the record's later pairing; a date missing on either side
/// excludes nothing.
/// </summary>
public static class IncidentDateExclusion
{
    public static bool Admits(ImageIntakeCaseCandidate candidate, DateOnly? declaredIncidentDate)
    {
        ArgumentNullException.ThrowIfNull(candidate);
        return declaredIncidentDate is null
            || candidate.IncidentDate is null
            || candidate.IncidentDate == declaredIncidentDate;
    }
}

public sealed record ImageIntakePairingResult(
    int Candidates,
    int Merged,
    int Failures,
    string? FirstFailure = null);

/// <summary>
/// One owner for both arrival orders, registered-receipt replay and the existing
/// reconciliation timer. Registration and association remain durable if a later
/// step fails; the next pass retries only the unfinished work.
/// </summary>
public interface IImageIntakeCasePairing
{
    Task<ImageIntakePairingResult> PairAcceptedCaseAsync(Guid caseId, CancellationToken cancellationToken);

    /// <summary>
    /// Pairs one registered receipt. A caller that has just read the registration
    /// passes it as <paramref name="registered"/> so it is not read again.
    /// </summary>
    Task<ImageIntakePairingResult> PairRegisteredReceiptAsync(
        Guid receiptId,
        CancellationToken cancellationToken,
        ImageIntakeDetail? registered = null);

    Task<ImageIntakePairingResult> ReconcileAsync(int maximumItems, CancellationToken cancellationToken);

}

public sealed class ImageIntakeCasePairing(
    IImageIntakeStore imageIntakeStore,
    IImageIntakeCaseCandidates caseCandidates,
    IIntakeMutationStore intakeMutationStore,
    TimeProvider timeProvider,
    ICommittedExternalWorkPublisher committedExternalWorkPublisher,
    IIntakeReceiptQueries receiptQueries,
    FillCaseFromVehicleCapture? captureFill = null) : IImageIntakeCasePairing
{
    /// <summary>
    /// A known intake Principal is a hard scope on the candidate Cases, the
    /// way an established Principal is on the mail path
    /// (see [principals](../../../docs/product/principals.md)):
    /// only that Principal's Cases are candidates, and they are restricted
    /// BEFORE any uniqueness count. An unknown Principal leaves the full set.
    /// Within that scope a formal Case takes precedence over a Triage Case
    /// (<see cref="CaseAssociationEligibility.PreferFormalCases"/>).
    /// </summary>
    public static IReadOnlyList<ImageIntakeCaseCandidate> ScopeToPrincipal(
        IReadOnlyList<ImageIntakeCaseCandidate> candidates,
        Guid? principalId)
    {
        ArgumentNullException.ThrowIfNull(candidates);
        return CaseAssociationEligibility.PreferFormalCases(principalId is null
            ? candidates
            : candidates.Where(candidate => candidate.PrincipalId == principalId).ToArray());
    }

    /// <summary>
    /// The Case a registered record pairs with by itself, or null. A record a
    /// photo link made carries its sender's typed accident date
    /// (<paramref name="declaredIncidentDate"/>), which excludes, after the
    /// Principal scope, every Case whose date contradicts it
    /// (<see cref="IncidentDateExclusion"/>).
    /// </summary>
    public static ImageIntakeCaseCandidate? SelectRegisteredTarget(
        IReadOnlyList<ImageIntakeCaseCandidate> candidates,
        string registration,
        Guid? principalId,
        int groupExpectedMemberCount,
        IntakeSourceChannel sourceChannel,
        DateTimeOffset registeredAtUtc,
        DateOnly? declaredIncidentDate = null)
    {
        var scoped = ScopedAndAdmitted(candidates, principalId, declaredIncidentDate);
        // A registered registration is taken as it stands: no near-miss completion here.
        // Preserve single-image exact precedence and the group's stricter
        // complete-candidate-count rule from its original routing decision.
        var exact = scoped.Where(candidate => candidate.ConfirmedRegistration == registration).ToArray();
        return exact.Length == 1
            && (groupExpectedMemberCount <= 1 || scoped.Count == 1)
            // Manual upload (operator, 28 September 2026): a Case that already
            // existed when the images registered stays the staff decision the
            // upload offered; only a Case created afterwards pairs by itself.
            && (sourceChannel != IntakeSourceChannel.ManualUpload || exact[0].CreatedAtUtc > registeredAtUtc)
                ? exact[0]
                : null;
    }

    /// <summary>
    /// Why automatic association is withheld for a registered image record,
    /// from the same scope and counts <see cref="SelectRegisteredTarget"/>
    /// applies; null when there is nothing to explain (a target is selected,
    /// no Case carries the registration, or manual upload leaves it to staff).
    /// </summary>
    public static ImageIntakeAutomationWithheld? ExplainWithheld(
        IReadOnlyList<ImageIntakeCaseCandidate> candidates,
        string registration,
        Guid? principalId,
        int groupExpectedMemberCount,
        DateOnly? declaredIncidentDate = null)
    {
        var scoped = ScopedAndAdmitted(candidates, principalId, declaredIncidentDate);
        var exact = scoped.Count(candidate => candidate.ConfirmedRegistration == registration);
        if (exact == 0)
        {
            // A Case the typed date excludes is no Principal's disagreement.
            return principalId is not null
                && candidates.Any(candidate => candidate.ConfirmedRegistration == registration
                    && IncidentDateExclusion.Admits(candidate, declaredIncidentDate))
                    ? ImageIntakeAutomationWithheld.PrincipalDisagrees
                    : null;
        }

        return exact > 1 || (groupExpectedMemberCount > 1 && scoped.Count != 1)
            ? ImageIntakeAutomationWithheld.RegistrationAmbiguous
            : null;
    }

    /// <summary>The Principal's scope, then the typed date's exclusion.</summary>
    private static IReadOnlyList<ImageIntakeCaseCandidate> ScopedAndAdmitted(
        IReadOnlyList<ImageIntakeCaseCandidate> candidates,
        Guid? principalId,
        DateOnly? declaredIncidentDate)
    {
        var scoped = ScopeToPrincipal(candidates, principalId);
        return declaredIncidentDate is null
            ? scoped
            : scoped.Where(candidate => IncidentDateExclusion.Admits(candidate, declaredIncidentDate)).ToArray();
    }

    /// <summary>
    /// A manual group whose decision staff have started (any member carries a
    /// staff association decision, current or reversed) keeps their
    /// per-member links: it merges only once every member is linked and gains
    /// no automatic sibling link.
    /// </summary>
    public static bool AwaitsStaffCompletion(
        IntakeSourceChannel sourceChannel,
        bool staffStarted,
        bool everyMemberLinked) =>
        sourceChannel == IntakeSourceChannel.ManualUpload && staffStarted && !everyMemberLinked;

    public Task<ImageIntakePairingResult> PairAcceptedCaseAsync(Guid caseId, CancellationToken cancellationToken) =>
        caseId == Guid.Empty
            ? Task.FromResult(new ImageIntakePairingResult(0, 0, 0))
            : PairPendingAsync(50, caseId, cancellationToken);

    public Task<ImageIntakePairingResult> ReconcileAsync(int maximumItems, CancellationToken cancellationToken) =>
        PairPendingAsync(maximumItems, null, cancellationToken);

    private async Task<ImageIntakePairingResult> PairPendingAsync(
        int maximumItems,
        Guid? caseId,
        CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maximumItems);
        var pending = await imageIntakeStore.ListPendingPairingAsync(maximumItems, caseId, cancellationToken);
        var merged = 0;
        var failures = 0;
        string? firstFailure = null;
        foreach (var intake in pending)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var result = await PairRegisteredReceiptAsync(intake.OriginReceiptId, cancellationToken);
            merged += result.Merged;
            failures += result.Failures;
            firstFailure ??= result.FirstFailure;
        }

        return new(pending.Count, merged, failures, firstFailure);
    }

    public async Task<ImageIntakePairingResult> PairRegisteredReceiptAsync(
        Guid receiptId,
        CancellationToken cancellationToken,
        ImageIntakeDetail? registered = null)
    {
        try
        {
            var detail = registered
                ?? await imageIntakeStore.GetByOriginReceiptAsync(receiptId, cancellationToken);
            if (detail is null || detail.State != ImageInitiatedCaseState.AwaitingInstruction)
            {
                return new(0, 0, 0);
            }

            var actor = ActionActor.SystemWorker(ImageIntakeAutomation.ActorId);
            var originReceipt = await receiptQueries.GetAsync(detail.Record.Origin.ReceiptId, cancellationToken)
                ?? throw new KeyNotFoundException("The registered image origin is unavailable.");
            var channel = originReceipt.SourceIdentity.Channel;
            IReadOnlyList<ImageIntakeImage>? manualImages = null;
            var knownReceipts = new Dictionary<Guid, IntakeReceipt> { [originReceipt.Id] = originReceipt };
            if (channel == IntakeSourceChannel.ManualUpload)
            {
                // A manual group confirmation owns one explicit, reasoned
                // link per member.  Do not turn the first member link into
                // automatic sibling links: that would replace the page's
                // submitted operation identities and versions halfway through
                // its one staff decision.  Once every member is linked, the
                // existing pairing/merge path below remains the sole owner of
                // the Image-initiated Case lifecycle.  An untouched manual
                // group pairs only with a Case created after it registered.
                manualImages = await imageIntakeStore.ListImagesAsync(detail.Record.Id, cancellationToken);
                var manualMemberIds = manualImages.Select(image => image.ReceiptId)
                    .Prepend(detail.Record.Origin.ReceiptId)
                    .Distinct()
                    .ToArray();
                var manualMembers = await Task.WhenAll(manualMemberIds.Select(
                    memberId => receiptQueries.GetAsync(memberId, cancellationToken)));
                foreach (var manualMember in manualMembers)
                {
                    if (manualMember is not null)
                    {
                        knownReceipts[manualMember.Id] = manualMember;
                    }
                }

                if (AwaitsStaffCompletion(channel,
                        manualMembers.Any(member => member?.ManualAssociationActorKind == ActorKind.Staff),
                        manualMembers.All(member => member?.CurrentCaseId is not null)))
                {
                    return new(1, 0, 0);
                }
            }
            var staffOriginVersion = originReceipt.AssociationWasStaffDecision
                ? originReceipt.ManualAssociationVersion : null;
            var targetId = detail.AssociatedCaseId;
            // One scan per group link supplies the target and its Case version.
            // Each link then returns the version it recorded, which the next
            // member links against.
            ImageIntakeCaseCandidate? linkTarget = null;
            if (targetId is null)
            {
                var eligible = await caseCandidates.FindEligibleByRegistrationAsync(
                    detail.Record.NormalizedVehicleRegistration, cancellationToken);
                linkTarget = SelectRegisteredTarget(eligible, detail.Record.NormalizedVehicleRegistration,
                    detail.Record.PrincipalId, detail.GroupExpectedMemberCount, channel, detail.RegisteredAtUtc,
                    detail.DeclaredIncidentDate);
                if (linkTarget is null)
                {
                    return new(1, 0, 0);
                }

                targetId = linkTarget.CaseId;
            }

            var images = manualImages
                ?? await imageIntakeStore.ListImagesAsync(detail.Record.Id, cancellationToken);
            var receiptIds = images.Select(image => image.ReceiptId)
                .Prepend(detail.Record.Origin.ReceiptId).Distinct().ToArray();
            // The members not already read are read together, as the manual
            // path does; a missing receipt still fails at its turn below.
            var unreadIds = receiptIds.Where(id => !knownReceipts.ContainsKey(id)).ToArray();
            var unreadReceipts = await Task.WhenAll(unreadIds.Select(
                id => receiptQueries.GetAsync(id, cancellationToken)));
            for (var index = 0; index < unreadIds.Length; index++)
            {
                if (unreadReceipts[index] is { } unread)
                {
                    knownReceipts[unreadIds[index]] = unread;
                }
            }

            // The staff group destination is read once, for the first member
            // that needs a link; each link then returns the version it
            // recorded, which the next member links against.
            long? staffCaseVersion = null;
            foreach (var memberId in receiptIds)
            {
                var member = (knownReceipts.TryGetValue(memberId, out var known) ? known : null)
                    ?? throw new KeyNotFoundException("The registered image receipt is unavailable.");
                if (member.CurrentCaseId == targetId)
                {
                    continue;
                }
                if (member.CurrentCaseId is not null || member.ManualAssociationVersion is not null)
                {
                    throw new IntakeAssociationConflictException("A group member has a different association decision.");
                }

                // The store rechecks current uniqueness and the Case version
                // inside its write, so a Case another actor changed since the
                // scan fails this link and a later pass links it.
                long caseVersion;
                string reason;
                if (staffOriginVersion is not null)
                {
                    if (staffCaseVersion is null)
                    {
                        // The pass read supplies the destination; the store
                        // rechecks the association and the Case version inside
                        // its write, so a stale one fails this link and a
                        // later pass links it.
                        if (detail.AssociatedCaseId != targetId || detail.AssociatedCaseVersion is null)
                        {
                            throw new IntakeAssociationConflictException("The current staff group destination changed.");
                        }
                        staffCaseVersion = detail.AssociatedCaseVersion.Value;
                    }
                    caseVersion = staffCaseVersion.Value;
                    reason = "Complete the current reasoned staff group association.";
                }
                else
                {
                    if (linkTarget is null)
                    {
                        // The destination was recorded earlier, so no scan chose it yet.
                        var eligible = await caseCandidates.FindEligibleByRegistrationAsync(
                            detail.Record.NormalizedVehicleRegistration, cancellationToken);
                        linkTarget = SelectRegisteredTarget(eligible, detail.Record.NormalizedVehicleRegistration,
                            detail.Record.PrincipalId, detail.GroupExpectedMemberCount, channel, detail.RegisteredAtUtc,
                            detail.DeclaredIncidentDate);
                        if (linkTarget is null || linkTarget.CaseId != targetId)
                        {
                            throw new IntakeAssociationConflictException("The current image destination is no longer unique.");
                        }
                    }
                    caseVersion = linkTarget.CaseVersion;
                    reason = $"Automatic association: the confirmed registration matches case {linkTarget.CaseReference} unambiguously.";
                }
                var recordedVersion = await intakeMutationStore.AutoLinkAsync(
                    new(memberId, targetId.Value, caseVersion, actor,
                        $"image-intake-associate:{memberId:N}", reason, staffOriginVersion),
                    timeProvider.GetUtcNow(), cancellationToken);
                linkTarget = linkTarget is null ? null : linkTarget with { CaseVersion = recordedVersion };
                if (staffOriginVersion is not null)
                {
                    staffCaseVersion = recordedVersion;
                }
            }

            // The record the merge step read or wrote says whether the group
            // merged, so the detail is not read a second time.
            var current = await SyncMergeAfterLinkAsync(detail.Record.Origin.ReceiptId, targetId.Value, actor,
                staffOriginVersion, cancellationToken);
            var merged = current is not null && current.State == ImageInitiatedCaseState.MergedIntoInstructionCase
                && current.MergedIntoCaseId == targetId;
            if (!merged)
            {
                return new(1, 0, 0);
            }
            if (captureFill is not null)
            {
                // A capture PDF registered this Image intake: its vehicle
                // identity fills the Case it merged into.
                await captureFill.ExecuteAsync(targetId.Value, detail.Record.Origin.ReceiptId, cancellationToken);
            }
            return new(1, 1, 0);
        }
        catch (Exception exception) when (IntakeExceptionPolicy.IsRecoverable(exception))
        {
            var failure = exception.GetType().Name;
            return new(1, 0, 1, failure);
        }
    }

    private async Task<ImageIntakeRecord?> SyncMergeAfterLinkAsync(
        Guid originReceiptId,
        Guid caseId,
        ActionActor actor,
        long? staffOriginVersion,
        CancellationToken cancellationToken)
    {
        if (originReceiptId == Guid.Empty || caseId == Guid.Empty)
        {
            return null;
        }

        // The merge uses only the record's fields, so the record read is enough.
        var record = await imageIntakeStore.GetRecordByOriginReceiptAsync(originReceiptId, cancellationToken);
        if (record is null || record.State != ImageInitiatedCaseState.AwaitingInstruction)
        {
            return record;
        }

        var originId = record.Origin.ReceiptId;
        var merged = await imageIntakeStore.MergeAsync(
            new(record.Id, caseId, actor,
                $"image-intake-merge:{originId:N}",
                $"The Image-initiated case {record.ImageIntakeReference} was merged into the linked formal Case.",
                record.LifecycleVersion, staffOriginVersion), cancellationToken);
        if (merged.PendingExternalWorkId is { } workItemId)
        {
            await committedExternalWorkPublisher.PublishAsync(workItemId, cancellationToken);
        }

        return merged;
    }
}
