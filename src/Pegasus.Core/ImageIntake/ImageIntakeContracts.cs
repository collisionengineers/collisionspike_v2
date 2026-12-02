using Pegasus.Core.Cases;
using Pegasus.Core.Identity;
using Pegasus.Core.Intake;

namespace Pegasus.Core.ImageIntake;

public sealed record ImageIntakeOrigin(
    Guid ReceiptId,
    IntakeSourceIdentity SourceIdentity,
    string SourceHash,
    Guid EvaluationRevisionId);

/// <summary>
/// A durable pre-Case record for image-only material with a usable normalised
/// VRM. It is never a Case, carries no case association of its own: whether it
/// is `Associated with Case` derives from its origin receipt's single current
/// case association, so record and receipt can never disagree. The Image
/// Intake Reference is permanent and never reused.
/// </summary>
public sealed record ImageIntakeRecord(
    Guid Id,
    ImageIntakeOrigin Origin,
    string NormalizedVehicleRegistration,
    string ImageIntakeReference,
    ImageInitiatedCaseState State = ImageInitiatedCaseState.AwaitingInstruction,
    Guid? MergedIntoCaseId = null,
    string? MergedIntoCaseReference = null,
    string? ClosureReason = null,
    DateTimeOffset? ClosedAtUtc = null,
    long LifecycleVersion = 0,
    Guid? SubmissionGroupId = null,
    Guid? PendingExternalWorkId = null,
    Guid? PrincipalId = null);

public enum ImageInitiatedCaseState
{
    AwaitingInstruction,
    MergedIntoInstructionCase,
    StaffClosed
}

public enum ImageCustodyState
{
    Pending,
    Confirmed,
    Merged,
    Failed
}

/// <summary>
/// Formats the registration-based identity `{normalised VRM}-{sequence}` with a
/// two-digit minimum sequence that expands past `-99` without reuse.
/// </summary>
public static class ImageIntakeReferenceFormat
{
    public static string Create(string normalizedVehicleRegistration, int sequence)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(normalizedVehicleRegistration);
        if (sequence < 1)
        {
            throw new ArgumentOutOfRangeException(
                nameof(sequence),
                "An Image Intake Reference sequence starts at 1.");
        }

        return $"{normalizedVehicleRegistration}-{sequence:00}";
    }
}

public sealed class ImageIntakeOperationConflictException(Guid originReceiptId, string operationKey)
    : InvalidOperationException(
        $"Operation '{operationKey}' was already applied to the image intake for receipt '{originReceiptId}' with different inputs.")
{
    public Guid OriginReceiptId { get; } = originReceiptId;

    public string OperationKey { get; } = operationKey;
}

public sealed class ImageIntakeCaseNotEligibleException(Guid caseId)
    : InvalidOperationException(
        $"Case '{caseId}' is not an eligible pre-report instructed case for Image-intake association.")
{
    public Guid CaseId { get; } = caseId;
}

/// <param name="SubmissionGroupId">
/// The <c>IntakeSubmissionGroup</c> this registration covers, when the whole
/// group is the registration unit: exactly one ImageIntake exists per group
/// (enforced by a unique index), <see cref="Origin"/> is the group's primary
/// member (its lowest-ordinal image-only member, so racing siblings compute
/// the same request), and the store moves every image-only member receipt to
/// `ImageIntakeRegistered` against the one reference in the same
/// transaction. Null for the legacy single-receipt path.
/// </param>
public sealed record RegisterImageIntakeRequest(
    ImageIntakeOrigin Origin,
    string NormalizedVehicleRegistration,
    ActionActor Actor,
    string OperationKey,
    string Reason,
    Guid? SubmissionGroupId = null);

public interface IRegisterImageIntake
{
    Task<ImageIntakeRecord> ExecuteAsync(
        RegisterImageIntakeRequest request,
        CancellationToken cancellationToken);
}

/// <param name="PhotographsAreCaseImages">
/// The record's merge has folded into the Case it is associated with, which
/// filed its photographs as that Case's images. The Case shows them as its
/// own, so it does not list them again under the record.
/// </param>
/// <param name="DeclaredIncidentDate">
/// The accident date a photo link's sender typed, read from the record's
/// group: it excludes a Case whose date contradicts it from pairing.
/// </param>
public sealed record ImageIntakeSummary(
    Guid Id,
    Guid OriginReceiptId,
    string ImageIntakeReference,
    string NormalizedVehicleRegistration,
    Guid? AssociatedCaseId,
    string? AssociatedCaseReference,
    DateTimeOffset RegisteredAtUtc,
    ImageCustodyState? Custody,
    ImageInitiatedCaseState State = ImageInitiatedCaseState.AwaitingInstruction,
    string? ClosureReason = null,
    int ImageCount = 0,
    IntakeSourceChannel Source = IntakeSourceChannel.ManualUpload,
    string? PrincipalCode = null,
    Guid? PrincipalId = null,
    int GroupExpectedMemberCount = 1,
    bool PhotographsAreCaseImages = false,
    DateOnly? DeclaredIncidentDate = null);

public sealed record ImageIntakeLifecycleEvent(
    Guid Id,
    Guid ImageIntakeId,
    string EventType,
    ActionActor Actor,
    DateTimeOffset OccurredAtUtc,
    string Reason,
    string OperationKey,
    long BeforeVersion,
    long AfterVersion,
    Guid? CaseId = null,
    string? CaseReference = null);

/// <summary>
/// The record plus the context that is not part of it: when it was registered
/// and the origin receipt's current Case association. The Image-initiated
/// lifecycle is not restated here — <see cref="Record"/> is its one owner and
/// these forward to it, so the two can never disagree. Lifecycle history is a
/// separate read (<see cref="IImageIntakeStore.ListHistoryAsync"/>): only the
/// Image-initiated Case page renders it. <see cref="DeclaredIncidentDate"/>
/// is the accident date a photo link's sender typed, read from the record's
/// group as its expected member count is.
/// </summary>
public sealed record ImageIntakeDetail(
    ImageIntakeRecord Record,
    DateTimeOffset RegisteredAtUtc,
    Guid? AssociatedCaseId,
    string? AssociatedCaseReference,
    ImageCustodyState? Custody = null,
    string? PrincipalCode = null,
    int GroupExpectedMemberCount = 1,
    long? AssociatedCaseVersion = null,
    DateOnly? DeclaredIncidentDate = null)
{
    public ImageInitiatedCaseState State => Record.State;

    public Guid? MergedIntoCaseId => Record.MergedIntoCaseId;

    public string? MergedIntoCaseReference => Record.MergedIntoCaseReference;

    public string? ClosureReason => Record.ClosureReason;

    public DateTimeOffset? ClosedAtUtc => Record.ClosedAtUtc;

    public long LifecycleVersion => Record.LifecycleVersion;
}

/// <summary>
/// What <see cref="IImageIntakeQueries.GetByOriginReceiptsAsync"/> found for a
/// set of receipts: <see cref="ReceiptIds"/> are those that reach an Image
/// Intake record (their own, or their submission group's), and
/// <see cref="First"/> is the full detail of the first asked receipt that does.
/// </summary>
public sealed record ImageIntakeOriginRecords(IReadOnlySet<Guid> ReceiptIds, ImageIntakeDetail? First);

/// <summary>
/// The formal Case reference is deliberately not carried on this request: the
/// store resolves it from the persisted Case by <see cref="CaseId"/> inside the
/// same transaction, so a caller can never record a stale or mistyped
/// reference on the merge event or on the Image intake row.
/// </summary>
public sealed record MergeImageInitiatedCaseRequest(
    Guid ImageIntakeId,
    Guid CaseId,
    ActionActor Actor,
    string OperationKey,
    string Reason,
    long ExpectedVersion,
    long? ExpectedStaffOriginAssociationVersion = null)
{
    public string EditLeaseToken { get; init; } = string.Empty;
}

public sealed record CloseImageInitiatedCaseRequest(
    Guid ImageIntakeId,
    ActionActor Actor,
    string OperationKey,
    string Reason,
    long ExpectedVersion)
{
    public string EditLeaseToken { get; init; } = string.Empty;
}

/// <summary>
/// Records, replaces or clears the optional known principal on an Image
/// Intake. A null <see cref="PrincipalId"/> is the `Not known` state — a
/// legitimate value staff may return to, not an error. There is no operation
/// key: the value is replaceable and clearable, so a replay probe returning
/// the current record (which is only correct for a terminal transition) would
/// be wrong here; <see cref="ExpectedVersion"/> alone guards the write.
/// </summary>
public sealed record SetImageIntakePrincipalRequest(
    Guid ImageIntakeId,
    Guid? PrincipalId,
    ActionActor Actor,
    long ExpectedVersion)
{
    public string EditLeaseToken { get; init; } = string.Empty;
}

/// <summary>
/// Corrects the registration an Image intake carries when the plate reader
/// misread it. The Image reference is kept, so the record's Box folder and
/// history keep their name. Guarded by <see cref="ExpectedVersion"/> and the
/// record's edit scope, as <see cref="SetImageIntakePrincipalRequest"/> is.
/// </summary>
public sealed record CorrectImageIntakeRegistrationRequest(
    Guid ImageIntakeId,
    string NormalizedVehicleRegistration,
    ActionActor Actor,
    long ExpectedVersion)
{
    public string EditLeaseToken { get; init; } = string.Empty;
}

/// <summary>
/// One retained image of an Image-initiated Case, in stored group order. The
/// receipt id addresses the bytes through the authorised intake image
/// endpoint; the file name is the operator-facing identity (and alt text).
/// </summary>
public sealed record ImageIntakeImage(
    Guid ReceiptId,
    string FileName,
    string MediaType,
    IncomingArtifactCustodyState CustodyState = IncomingArtifactCustodyState.Unknown)
{
    /// <summary>The retained image asset, which carries the image's pre-Case crop, tags and custody identity.</summary>
    public Guid? AssetId { get; init; }

    /// <summary>The retained asset's content hash, which names its address.</summary>
    public string? ContentHash { get; init; }

    /// <summary>
    /// The crop and rotation recorded on the image (no tags). It is null only
    /// when no preparation row exists; a cleared crop keeps its row, with
    /// <see cref="PreCaseImagePreparation.IsPrepared"/> false. The batched image
    /// list sets it from the same query, so the Case Files page names each
    /// tile's rendering, recorded crop included, without a read of its own.
    /// </summary>
    public PreCaseImagePreparation? Preparation { get; init; }
}

public interface IImageIntakeQueries
{
    /// <summary>
    /// Image intakes newest first. <paramref name="associated"/> keeps only
    /// those with (<see langword="true"/>) or without (<see langword="false"/>)
    /// a current Case, and <paramref name="state"/> only those in that
    /// lifecycle state; <see langword="null"/> applies no filter.
    /// </summary>
    Task<IReadOnlyList<ImageIntakeSummary>> ListAsync(
        bool? associated,
        ImageInitiatedCaseState? state,
        CancellationToken cancellationToken);

    /// <summary>
    /// One offset window of <see cref="ListAsync"/>: <paramref name="take"/>
    /// rows after <paramref name="skip"/> in the same newest-first order. The
    /// database applies the filter and the window, so rows outside it are
    /// never read. Default: unsupported.
    /// </summary>
    Task<IReadOnlyList<ImageIntakeSummary>> ListWindowAsync(
        bool? associated,
        ImageInitiatedCaseState? state,
        int skip,
        int take,
        CancellationToken cancellationToken) =>
        Task.FromException<IReadOnlyList<ImageIntakeSummary>>(
            new NotSupportedException("Image intake offset windows are not available."));

    /// <summary>
    /// The zero-based place of <paramref name="id"/> in the
    /// <see cref="ListAsync"/> order for the same filter, or
    /// <see langword="null"/> when that list does not hold it. Default:
    /// unsupported.
    /// </summary>
    Task<int?> ListPositionAsync(
        bool? associated,
        ImageInitiatedCaseState? state,
        Guid id,
        CancellationToken cancellationToken) =>
        Task.FromException<int?>(
            new NotSupportedException("Image intake list positions are not available."));

    /// <summary>
    /// The registered image receipts this Image intake covers — its origin
    /// plus, for a group registration, every durable image-only member —
    /// ordered by the submission ordinal and restricted to image media. A
    /// later queue decision never removes a member from association guards.
    /// </summary>
    Task<IReadOnlyList<ImageIntakeImage>> ListImagesAsync(
        Guid imageIntakeId,
        CancellationToken cancellationToken) =>
        Task.FromResult<IReadOnlyList<ImageIntakeImage>>([]);

    Task<IReadOnlyDictionary<Guid, IReadOnlyList<ImageIntakeImage>>> ListImagesAsync(
        IReadOnlyCollection<Guid> imageIntakeIds,
        CancellationToken cancellationToken);

    Task<ImageIntakeDetail?> GetAsync(Guid id, CancellationToken cancellationToken);

    /// <summary>
    /// Whether an Image Intake with this identity exists, for a caller that
    /// needs nothing else; <see cref="GetAsync"/> reads its association and
    /// group besides.
    /// </summary>
    Task<bool> ExistsAsync(Guid id, CancellationToken cancellationToken);

    Task<ImageIntakeDetail?> GetByReferenceAsync(
        string imageIntakeReference,
        CancellationToken cancellationToken);

    Task<ImageIntakeDetail?> GetByOriginReceiptAsync(
        Guid intakeReceiptId,
        CancellationToken cancellationToken);

    /// <summary>
    /// <see cref="GetByOriginReceiptAsync"/> for a set of receipts: which of
    /// them reach a record, and the detail of the first, in the order given,
    /// that does. The default asks each receipt in turn.
    /// </summary>
    async Task<ImageIntakeOriginRecords> GetByOriginReceiptsAsync(
        IReadOnlyList<Guid> intakeReceiptIds,
        CancellationToken cancellationToken)
    {
        var found = new HashSet<Guid>();
        ImageIntakeDetail? first = null;
        foreach (var intakeReceiptId in intakeReceiptIds.Distinct())
        {
            if (await GetByOriginReceiptAsync(intakeReceiptId, cancellationToken) is { } detail)
            {
                found.Add(intakeReceiptId);
                first ??= detail;
            }
        }

        return new(found, first);
    }

    /// <summary>
    /// The record <see cref="GetByOriginReceiptAsync"/> resolves for a receipt
    /// (its own registration, else its group's), for a caller that needs the
    /// identity, reference or group alone: the detail reads the association,
    /// the Case reference and the group count besides.
    /// </summary>
    Task<ImageIntakeRecord?> GetRecordByOriginReceiptAsync(
        Guid intakeReceiptId,
        CancellationToken cancellationToken);

    Task<IReadOnlyList<ImageIntakeSummary>> ListForCaseAsync(
        Guid caseId,
        CancellationToken cancellationToken);

    Task<IReadOnlyList<ImageIntakeSummary>> SearchByRegistrationAsync(
        string normalizedVehicleRegistration,
        CancellationToken cancellationToken);

    /// <summary>
    /// The active principals a staff member may record against an Image
    /// Intake, ordered by code. The organisation administration query is
    /// paginated and gated behind `ManageOrganizationsAndPrincipals`, so it
    /// cannot serve this page. The default fails closed rather than returning
    /// an empty option list that would silently look like `no principals
    /// exist` when an implementation is missing.
    /// </summary>
    Task<IReadOnlyList<Principal>> ListActivePrincipalsAsync(
        CancellationToken cancellationToken) =>
        Task.FromException<IReadOnlyList<Principal>>(
            new NotSupportedException("Active principal options are not available."));

    /// <summary>
    /// The codes of those same active principals, ordered by code, for Search's
    /// Principal filter (v41 W2): the filter needs no more than the codes, so
    /// no principal's settings are read or mapped. Fails closed like the list.
    /// </summary>
    Task<IReadOnlyList<string>> ListActivePrincipalCodesAsync(
        CancellationToken cancellationToken) =>
        Task.FromException<IReadOnlyList<string>>(
            new NotSupportedException("Active principal options are not available."));

    /// <summary>
    /// The active principals' codes offered as completions on Create case: the
    /// same list less the standing Private customer record, which a one-off
    /// reaches only through its tick.
    /// </summary>
    Task<IReadOnlyList<string>> ListNewCasePrincipalCodesAsync(
        CancellationToken cancellationToken) =>
        Task.FromException<IReadOnlyList<string>>(
            new NotSupportedException("Active principal options are not available."));
}

/// <summary>
/// The historical result for an exact committed registration. A replay probe
/// returns <see langword="null"/> only for an unseen operation key; a committed
/// key with a different request fingerprint throws
/// <see cref="ImageIntakeOperationConflictException"/>.
/// </summary>
public sealed record ImageIntakeOperationReplay(ImageIntakeRecord Result);

/// <summary>
/// Persists Image-intake registrations. Registration allocates the next
/// per-VRM Image Intake Reference atomically (a reference is never reused),
/// verifies the origin against the persisted receipt and evaluation revision,
/// and moves the receipt's decision to `ImageIntakeRegistered` in the same
/// transaction. Registration identity is immutable after creation — only the
/// Image-initiated lifecycle columns change, and only through
/// <see cref="MergeAsync"/>/<see cref="CloseAsync"/>; case association lives
/// exclusively on the origin receipt. The optional known principal is the one
/// exception: it is not registration identity and is recorded, replaced or
/// cleared through <see cref="SetPrincipalAsync"/> alone. A misread
/// registration is the other: staff replace it through
/// <see cref="CorrectRegistrationAsync"/>, which keeps the Image reference.
/// </summary>
public interface IImageIntakeStore : IImageIntakeQueries
{
    Task<IReadOnlyList<ImageIntakeSummary>> ListPendingPairingAsync(
        int maximumItems,
        Guid? caseId,
        CancellationToken cancellationToken);

    Task<ImageIntakeOperationReplay?> ProbeRegisterReplayAsync(
        RegisterImageIntakeRequest request,
        CancellationToken cancellationToken);

    Task<ImageIntakeRecord> RegisterAsync(
        RegisterImageIntakeRequest request,
        CancellationToken cancellationToken);

    /// <summary>
    /// Re-asserts `ImageIntakeRegistered` on a receipt that carries a
    /// registered Image intake but has fallen back to `Needs sorting` (a
    /// policy re-evaluation recomputes the decision without knowledge of the
    /// registration). Any other decision — including a reasoned staff block —
    /// stands untouched.
    /// </summary>
    Task EnsureRegisteredReceiptDecisionAsync(
        Guid intakeReceiptId,
        CancellationToken cancellationToken);

    Task<ImageIntakeRecord> MergeAsync(
        MergeImageInitiatedCaseRequest request,
        CancellationToken cancellationToken) =>
        Task.FromException<ImageIntakeRecord>(new NotSupportedException("Image-initiated lifecycle is not available."));

    Task<ImageIntakeRecord> CloseAsync(
        CloseImageInitiatedCaseRequest request,
        CancellationToken cancellationToken) =>
        Task.FromException<ImageIntakeRecord>(new NotSupportedException("Image-initiated lifecycle is not available."));

    /// <summary>
    /// Records, replaces or clears the optional known principal. This is not a
    /// lifecycle transition: it writes no lifecycle event, infers nothing from
    /// a registration match or a linked Case, and a same-value re-submission
    /// is a no-op that leaves the version alone.
    /// </summary>
    Task<ImageIntakeRecord> SetPrincipalAsync(
        SetImageIntakePrincipalRequest request,
        CancellationToken cancellationToken) =>
        Task.FromException<ImageIntakeRecord>(
            new NotSupportedException("Image Intake principal assignment is not available."));

    /// <summary>
    /// Replaces the registration of an Image intake still awaiting its Case
    /// and records the correction in its history. The Image reference and
    /// every stored decision keep their values; a same-value correction is a
    /// no-op that leaves the version alone.
    /// </summary>
    Task<ImageIntakeRecord> CorrectRegistrationAsync(
        CorrectImageIntakeRegistrationRequest request,
        CancellationToken cancellationToken) =>
        Task.FromException<ImageIntakeRecord>(
            new NotSupportedException("Image intake registration correction is not available."));

    Task<IReadOnlyList<ImageIntakeLifecycleEvent>> ListHistoryAsync(
        Guid imageIntakeId,
        CancellationToken cancellationToken) =>
        Task.FromResult<IReadOnlyList<ImageIntakeLifecycleEvent>>([]);
}

/// <summary>
/// Resolves the registration origin for a processed intake receipt: its source
/// identity, source hash, and latest completed evaluation revision (the
/// web/pipeline-facing receipt record does not expose the revision).
/// </summary>
public interface IImageIntakeOriginResolver
{
    Task<ImageIntakeOrigin?> ResolveOriginAsync(
        Guid intakeReceiptId,
        CancellationToken cancellationToken);
}

/// <summary>
/// Eligible pre-report instructed Cases, and open unlinked Triage Cases, whose
/// confirmed vehicle registration matches a normalised read under
/// <see cref="VrmRegistrationMatching"/> (exact, or the read missing exactly
/// one character of the confirmed value) — candidates for a reasoned staff
/// pick and for the automatic unambiguous match. Eligibility
/// (<see cref="Intake.CaseAssociationEligibility"/>, not archived) is enforced
/// by the query.
/// </summary>
public interface IImageIntakeCaseCandidates
{
    Task<IReadOnlyList<ImageIntakeCaseCandidate>> FindEligibleByRegistrationAsync(
        string normalizedVehicleRegistration,
        CancellationToken cancellationToken);
}

/// <param name="CreatedAtUtc">
/// When the Case was created. A manual-upload image record pairs automatically
/// only with a Case created after the record was registered.
/// </param>
/// <param name="PrincipalCode">
/// The Case Principal's code, active or not, so the record page can name it.
/// </param>
/// <param name="IsTriage">
/// Whether the candidate is a Triage Case; its version is then the Triage version.
/// </param>
/// <param name="IncidentDate">
/// The Case's accident date, when it holds one: an excluding rule for a photo
/// link's typed date, never a matching one.
/// </param>
public sealed record ImageIntakeCaseCandidate(
    Guid CaseId,
    string CaseReference,
    long CaseVersion,
    string ConfirmedRegistration,
    DateTimeOffset CreatedAtUtc,
    Guid? PrincipalId = null,
    string? PrincipalCode = null,
    bool IsTriage = false,
    DateOnly? IncidentDate = null);
