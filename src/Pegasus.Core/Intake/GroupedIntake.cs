namespace Pegasus.Core.Intake;

public sealed record IntakeSubmissionGroup(
    Guid Id,
    IntakeSourceChannel Channel,
    string SubmissionToken,
    int ExpectedMemberCount,
    string Actor,
    DateTimeOffset ReceivedAtUtc,
    IReadOnlyList<IntakeSubmissionGroupMember> Members,
    Guid? ParentReceiptId = null,
    long Version = 0,
    IntakeSubmissionGroupDiscard? Discard = null,
    ImageMatchDeclined? ImageMatchDeclined = null)
{
    /// <summary>
    /// Whether this submission declared more than one member. Every manual
    /// upload is a submission group, but the grouped image
    /// decision table scopes itself to "a manual upload [that] contains more
    /// than one image" — a one-member group is a lone image governed by the
    /// single-image rules, and this property is the one owner of that
    /// distinction.
    /// </summary>
    public bool HasSiblingMembers => ExpectedMemberCount > 1;

    /// <summary>
    /// The store's clock, the SQL server's, as the read that returned this
    /// group took it: the "now" <see cref="IntakeEscapeWindow"/> judges the
    /// group at. Null on a group a write returned.
    /// </summary>
    public DateTimeOffset? ReadAtUtc { get; init; }

    /// <summary>
    /// The registration the submission declared for its images, which stands
    /// in for plate recognition in the group's routing: a photo link's
    /// capture carries the registration its sender typed. Null for
    /// a submission whose images are read for their plates.
    /// </summary>
    public string? DeclaredRegistration { get; init; }

    /// <summary>
    /// The accident date a photo link's sender typed, which the record the
    /// group registers carries so that it never pairs with a Case whose
    /// incident date contradicts it. Null
    /// when none was typed and for every other submission.
    /// </summary>
    public DateOnly? DeclaredIncidentDate { get; init; }
}

/// <summary>
/// Staff left a manual upload's matched Cases undecided (operator, 11 October
/// 2026): its images register as an Image-initiated Case instead of waiting.
/// </summary>
public sealed record ImageMatchDeclined(string ActorSubjectId, DateTimeOffset DeclinedAtUtc);

/// <summary>The terminal staff decision recorded for a discarded submission.</summary>
public sealed record IntakeSubmissionGroupDiscard(
    string ActorKind,
    string ActorSubjectId,
    DateTimeOffset DiscardedAtUtc,
    string OperationKey,
    string RequestFingerprint);

public sealed record IntakeSubmissionGroupMember(
    Guid GroupId,
    int Ordinal,
    Guid StagedReceiptId,
    string SourceFileName,
    string SourceHash,
    bool IsDuplicate)
{
    /// <summary>
    /// Processing could not read this member (Upload planning, 13 September): it is
    /// flagged on its row and travels with the group to the group's one destination,
    /// never split off. Null until the member has been processed.
    /// </summary>
    public bool? CouldNotBeRead { get; init; }

    /// <summary>The processed receipt behind this member, once processing has run.</summary>
    public Guid? ProcessedReceiptId { get; init; }
}

public sealed record StreamedGroupedIntakeFile(int Ordinal, StreamedIntakeSource Source);

/// <param name="DeclaredCaseId">
/// The one destination the member of staff chose before uploading (Add
/// evidence on a Case page): the submission's one decision, stamped on every
/// file. Null for an upload whose destination is still to be chosen.
/// </param>
public sealed record StreamedGroupedIntakeSubmissionRequest(string SubmissionToken, string Actor,
    DateTimeOffset ReceivedAtUtc, IReadOnlyList<StreamedGroupedIntakeFile> Files,
    IntakeSourceChannel Channel, Guid? ParentReceiptId = null, Guid? DeclaredCaseId = null);

public sealed record GroupedIntakeSubmissionResult(
    IntakeSubmissionGroup Group,
    IReadOnlyList<IntakeSubmissionGroupMember> Members);

public interface IIntakeSubmissionGroupStore
{
    /// <summary>
    /// One member of each unresolved image group, oldest group first, up to
    /// <paramref name="maximumItems"/>: the receipts
    /// <see cref="ReconcileGroupedImageIntake"/> re-drives. Case-associated
    /// receipts are <see cref="ReplayCaseFilings"/>'s.
    /// </summary>
    Task<IReadOnlyList<Guid>> ListPendingImageGroupReceiptsAsync(
        int maximumItems,
        CancellationToken cancellationToken = default);

    Task<IntakeSubmissionGroup?> GetAsync(
        Guid groupId,
        CancellationToken cancellationToken = default);

    Task<IntakeSubmissionGroup?> FindAsync(
        IntakeSourceChannel channel,
        string submissionToken,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Finds the parent group for a processed child source token, whose shape
    /// <see cref="GroupedIntakeMemberToken"/> owns: an ordinal-zero member
    /// carries the submission token verbatim, later ordinals suffix it. The
    /// parent token is the durable group identity and is safe to use on replay.
    /// </summary>
    Task<IntakeSubmissionGroup?> FindForMemberSourceAsync(
        IntakeSourceIdentity sourceIdentity,
        CancellationToken cancellationToken = default) =>
        Task.FromResult<IntakeSubmissionGroup?>(null);

    /// <param name="expectedMemberCount">
    /// The total member count the originating submission declared. Recorded
    /// once at group creation and never revised by a later call — the
    /// wait-for-all-members-terminal rule compares the members durably
    /// present against this rather than against itself, so a group whose
    /// later files are still being staged is never evaluated as complete.
    /// </param>
    Task<IntakeSubmissionGroup> GetOrCreateAsync(
        Guid groupId,
        IntakeSourceChannel channel,
        string submissionToken,
        int expectedMemberCount,
        string actor,
        DateTimeOffset receivedAtUtc,
        Guid? parentReceiptId,
        CancellationToken cancellationToken = default);

    Task<IntakeSubmissionGroupMember> AddMemberAsync(
        Guid groupId,
        int ordinal,
        ReceivedIntake received,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<IntakeSubmissionGroupMember>> ListMembersAsync(
        Guid groupId,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Commits a manual-upload discard only when the current group, member
    /// roster and member receipts still match the reviewed request. The
    /// persistence owner performs every eligibility check in one serializable
    /// transaction, so a queue replay or an association cannot slip between a
    /// page read and this terminal decision.
    /// </summary>
    Task<DiscardIntakeSubmissionGroupResult> DiscardAsync(
        DiscardIntakeSubmissionGroupRequest request,
        DateTimeOffset discardedAtUtc,
        CancellationToken cancellationToken = default) =>
        Task.FromResult(DiscardIntakeSubmissionGroupResult.Conflict(
            "Discarding this submission is unavailable."));

    /// <summary>
    /// Records, once, that staff declined the matched Cases of a manual
    /// upload. Idempotent: a group already declined keeps its first decision.
    /// </summary>
    Task DeclineImageMatchAsync(
        Guid groupId,
        string staffSubjectId,
        DateTimeOffset declinedAtUtc,
        CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("Declining an image match is unavailable.");
}

public interface IGroupedIntakeSubmission
{
    Task<GroupedIntakeSubmissionResult> ExecuteStreamedAsync(
        StreamedGroupedIntakeSubmissionRequest request,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// The one place that defines a group member's external receipt token, so a
/// lookup built from a group's submission token and a member's ordinal always
/// agrees with the token the member was actually submitted under. A second,
/// drifted copy of this shape previously made image-intake group routing
/// unable to ever find an ordinal-zero member: it always queried for the
/// <c>:0</c>-suffixed shape while the member itself carried the bare
/// submission token.
/// </summary>
public static class GroupedIntakeMemberToken
{
    public static string Create(string submissionToken, int ordinal) =>
        ordinal == 0 ? submissionToken : $"{submissionToken}:{ordinal}";

    /// <summary>
    /// The parent submission tokens a member's external receipt token can
    /// name, in precedence order — the inverse of <see cref="Create"/>, kept
    /// here so the convention still has exactly one owner. A strict
    /// <c>:{ordinal}</c> suffix (positive, unsigned, no whitespace — the
    /// only suffix shape <see cref="Create"/> emits, which never produces
    /// <c>:0</c>) names its parent by stripping; the bare token itself is
    /// always a candidate, because an ordinal-0 member carries the parent
    /// token verbatim.
    /// </summary>
    public static IEnumerable<string> ParentTokenCandidates(string memberToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(memberToken);
        var separator = memberToken.LastIndexOf(':');
        var hasOrdinalSuffix = separator > 0
            && int.TryParse(
                memberToken[(separator + 1)..],
                System.Globalization.NumberStyles.None,
                System.Globalization.CultureInfo.InvariantCulture,
                out var ordinal)
            && ordinal >= 1;
        return hasOrdinalSuffix
            ? [memberToken[..separator], memberToken]
            : [memberToken];
    }
}

public sealed class SubmitGroupedIntake(
    IIntakeSubmission submission,
    IIntakeSubmissionGroupStore groupStore,
    TimeProvider timeProvider) : IGroupedIntakeSubmission
{
    public async Task<GroupedIntakeSubmissionResult> ExecuteStreamedAsync(StreamedGroupedIntakeSubmissionRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.SubmissionToken);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.Actor);
        if (request.Channel is not (IntakeSourceChannel.ManualUpload or IntakeSourceChannel.WhatsApp))
        {
            throw new ArgumentOutOfRangeException(
                nameof(request),
                "Streamed grouped intake is only supported for manual upload and WhatsApp.");
        }

        if (request.Files is null || request.Files.Count == 0)
        {
            throw new ArgumentException("At least one file is required.", nameof(request));
        }

        var files = request.Files.OrderBy(file => file.Ordinal).ToArray();
        if (files.Length > IntakeEnvelopeLimits.MaximumBatchFileCount)
        {
            throw new InvalidDataException("The upload batch exceeds its limit.");
        }

        if (files.Select(file => file.Ordinal).Distinct().Count() != files.Length
            || files[0].Ordinal != 0
            || files.Select((file, index) => file.Ordinal != index).Any(value => value))
        {
            throw new ArgumentException("Group file ordinals must be contiguous from zero.", nameof(request));
        }

        long aggregateLength = 0;
        foreach (var file in files)
        {
            ArgumentNullException.ThrowIfNull(file.Source);
            var childToken = GroupedIntakeMemberToken.Create(request.SubmissionToken, file.Ordinal);
            var childOperation = $"{OperationPrefix(request.Channel)}:{request.SubmissionToken}:{file.Ordinal}";
            var childSource = file.Source with
            {
                SourceIdentity = new IntakeSourceIdentity(request.Channel, childToken),
                DeclaredCaseId = request.DeclaredCaseId
            };
            ReceiveIntake.ValidateStreamedSource(childSource, childOperation);
            ReceiveIntake.ValidateStreamedSource(
                childSource with { Actor = request.Actor },
                childOperation);
            aggregateLength = checked(aggregateLength + childSource.ContentLength);
            if (aggregateLength > IntakeEnvelopeLimits.MaximumBatchContentLength
                - IntakeEnvelopeLimits.MultipartOverhead)
            {
                throw new InvalidDataException("The upload batch exceeds its limit.");
            }
        }

        var group = await groupStore.GetOrCreateAsync(
            Guid.NewGuid(),
            request.Channel,
            request.SubmissionToken,
            files.Length,
            request.Actor,
            request.ReceivedAtUtc == default ? timeProvider.GetUtcNow() : request.ReceivedAtUtc,
            request.ParentReceiptId,
            cancellationToken);
        var duplicates = new Dictionary<int, bool>(files.Length);
        var committed = new List<ReceivedIntake>(files.Length);
        var added = new List<IntakeSubmissionGroupMember>(files.Length);
        foreach (var file in files)
        {
            var existing = group.Members.FirstOrDefault(member => member.Ordinal == file.Ordinal);
            if (existing is not null)
            {
                var hash = await ReceiveIntake.StreamHashAsync(file.Source, cancellationToken);
                if (!string.Equals(existing.SourceHash, hash, StringComparison.Ordinal))
                {
                    throw new IntakeSourceIdentityConflictException(existing.SourceHash, hash);
                }

                duplicates[file.Ordinal] = true;
                continue;
            }

            var source = file.Source with
            {
                SourceIdentity = new(
                    request.Channel,
                    GroupedIntakeMemberToken.Create(request.SubmissionToken, file.Ordinal)),
                DeclaredCaseId = request.DeclaredCaseId
            };
            var received = await submission.ReceiveStreamedAsync(
                source,
                $"{OperationPrefix(request.Channel)}:{request.SubmissionToken}:{file.Ordinal}",
                cancellationToken);
            added.Add(await groupStore.AddMemberAsync(group.Id, file.Ordinal, received, cancellationToken));
            duplicates[file.Ordinal] = received.IsDuplicate;
            committed.Add(received);
        }

        // Publication follows the last member so the committed receipts publish together.
        await Task.WhenAll(committed.Select(received =>
            submission.PublishCommittedAsync(received, cancellationToken)));

        // The roster is the members the group already held plus the ones this
        // call added; no second read of the group is needed.
        var members = group.Members.Concat(added).OrderBy(member => member.Ordinal).ToArray();
        if (members.Length != files.Length)
        {
            throw new InvalidDataException("The submission group is missing a file member.");
        }

        members = members.Select(member => member with { IsDuplicate = duplicates[member.Ordinal] }).ToArray();
        return new(group with { Members = members }, members);
    }

    private static string OperationPrefix(IntakeSourceChannel channel) => channel switch
    {
        IntakeSourceChannel.ManualUpload => "manual-upload",
        IntakeSourceChannel.WhatsApp => "whatsapp",
        _ => throw new ArgumentOutOfRangeException(nameof(channel), channel, "Unsupported source channel.")
    };
}
