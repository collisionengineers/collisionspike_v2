using Pegasus.Core.Intake;
using Pegasus.Core.Workflow;

namespace Pegasus.Core.Identity;

/// <summary>
/// What Pegasus may do with one approved mailbox. Incoming reads its Inbox into
/// intake; Outgoing sends staff mail as it and reads its Sent Items as the evidence
/// of what left. A mailbox with neither stays registered and subscribed, and
/// only the mailbox search reads it. Which business route a message takes is decided
/// per message by classification, never by the mailbox it arrived in.
/// </summary>
public enum ApprovedMailboxRouteScope
{
    Incoming,
    Outgoing
}

public sealed record ApprovedMailbox(
    Guid Id,
    string Address,
    IReadOnlyList<ApprovedMailboxRouteScope> RouteScopes,
    string? MailboxIdentity,
    string? InboxFolderIdentity,
    string? SentFolderIdentity,
    bool IdentityIsBound,
    DateTimeOffset? ActivatedAtUtc,
    int Version,
    long Generation = 0)
{
    /// <summary>
    /// The one send-ready rule: staff mail leaves only an activated, identified
    /// Outgoing mailbox whose Sent Items Pegasus can read back.
    /// </summary>
    public bool CanSend =>
        RouteScopes.Contains(ApprovedMailboxRouteScope.Outgoing)
        && ActivatedAtUtc is not null
        && IdentityIsBound
        && SentFolderIdentity is not null
        && Generation > 0;
}

public static class ApprovedMailboxSending
{
    /// <summary>The mailbox <paramref name="mailboxId"/> names when it can send; none otherwise.</summary>
    public static ApprovedMailbox? Sender(this IEnumerable<ApprovedMailbox> mailboxes, Guid mailboxId) =>
        mailboxes.SingleOrDefault(mailbox => mailbox.Id == mailboxId && mailbox.CanSend);
}

public sealed record UpdateApprovedMailboxRequest(
    Guid MailboxId,
    string Address,
    IReadOnlyCollection<ApprovedMailboxRouteScope> RouteScopes,
    int ExpectedVersion,
    ActionActor Actor,
    string OperationKey,
    string? MailboxIdentity = null,
    string? InboxFolderIdentity = null,
    string? SentFolderIdentity = null);

/// <summary>
/// One mailbox the approved estate says inbound-intake polling may read, with the
/// exact tenant identity the read needs. Only fully identified, activated,
/// Incoming rows are ever offered.
/// </summary>
public sealed record ApprovedIntakeMailbox(
    Guid ApprovedMailboxId,
    string GraphMailboxId,
    string Address,
    string InboxFolderIdentity,
    DateTimeOffset ActivatedAtUtc,
    long Generation = 1);

public interface IApprovedIntakeMailboxes
{
    Task<IReadOnlyList<ApprovedIntakeMailbox>> ListPollableAsync(
        CancellationToken cancellationToken);

    async Task<ApprovedIntakeMailbox?> GetPollableAsync(
        Guid approvedMailboxId,
        CancellationToken cancellationToken) =>
        (await ListPollableAsync(cancellationToken))
            .SingleOrDefault(item => item.ApprovedMailboxId == approvedMailboxId);
}

/// <summary>
/// What inbound-intake polling has actually managed for one mailbox. Read-only: the
/// administration surface reports it, and nothing writes it from there.
/// </summary>
public sealed record ApprovedMailboxPollStatus(
    Guid ApprovedMailboxId,
    string MailboxAddress,
    DateTimeOffset DueAtUtc,
    DateTimeOffset? LastCompletedAtUtc,
    string? LastFailureCode,
    DateTimeOffset StartBoundaryUtc = default,
    long Generation = 0)
{
    public bool IsFresh(DateTimeOffset nowUtc) =>
        LastCompletedAtUtc is { } completed
        && nowUtc - completed <= GetRetainedMailFreshness.StaleAfter;
}

public interface IApprovedMailboxPollStatusQueries
{
    Task<IReadOnlyList<ApprovedMailboxPollStatus>> ListAsync(CancellationToken cancellationToken);
}

/// <summary>
/// The exact Graph identities behind one mailbox address: the tenant mailbox id and its
/// well-known Inbox and Sent-items folder ids. Administration never asks an operator for
/// these — see <see cref="IResolveApprovedMailboxIdentity"/>.
/// </summary>
public sealed record ApprovedMailboxIdentityResolution(
    string MailboxIdentity,
    string InboxFolderIdentity,
    string SentFolderIdentity);

/// <summary>
/// Resolves an approved-mailbox address to its exact Graph mailbox and well-known folder
/// identities, so the administration surface can add a mailbox from an address alone.
/// Returns null when the address cannot be resolved — not found in the tenant, or the
/// resolution transport itself failed — and the caller fails closed: no row is created,
/// and the operator sees only that the address could not be resolved, never why.
/// </summary>
public interface IResolveApprovedMailboxIdentity
{
    Task<ApprovedMailboxIdentityResolution?> ResolveAsync(
        string address,
        CancellationToken cancellationToken);
}

public interface ICheckApprovedMailboxAccess
{
    Task<bool> CanReadInboxAsync(
        ApprovedMailboxIdentityResolution mailbox,
        CancellationToken cancellationToken);
}

public interface IApprovedMailboxPolicy
{
    Task<bool> IsApprovedAsync(
        string mailboxAddress,
        ApprovedMailboxRouteScope routeScope,
        CancellationToken cancellationToken);
}

public interface IApprovedMailboxStore : IApprovedMailboxPolicy
{
    Task<IReadOnlyList<ApprovedMailbox>> ListAsync(CancellationToken cancellationToken);

    Task<ApprovedMailbox> UpdateAsync(
        UpdateApprovedMailboxRequest request,
        CancellationToken cancellationToken);
}

public sealed class ListApprovedMailboxes(IApprovedMailboxStore store)
{
    private readonly IApprovedMailboxStore _store =
        store ?? throw new ArgumentNullException(nameof(store));

    public Task<IReadOnlyList<ApprovedMailbox>> ExecuteAsync(
        ActionActor actor,
        CancellationToken cancellationToken)
    {
        StaffAuthorization.Require(actor, StaffAccessRight.ManageApprovedMailboxes);
        return _store.ListAsync(cancellationToken);
    }
}

public sealed class UpdateApprovedMailbox(IApprovedMailboxStore store)
{
    private readonly IApprovedMailboxStore _store =
        store ?? throw new ArgumentNullException(nameof(store));

    public Task<ApprovedMailbox> ExecuteAsync(
        UpdateApprovedMailboxRequest request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(request.Actor);
        StaffAuthorization.Require(request.Actor, StaffAccessRight.ManageApprovedMailboxes);
        if (request.MailboxId == Guid.Empty)
        {
            throw new ArgumentException("A mailbox identifier is required.", nameof(request));
        }
        if (request.ExpectedVersion < 0)
        {
            throw new ArgumentOutOfRangeException(
                nameof(request),
                "The expected mailbox version cannot be negative.");
        }
        ArgumentNullException.ThrowIfNull(request.RouteScopes);
        var routeScopes = request.RouteScopes.Distinct().OrderBy(scope => scope).ToArray();
        if (routeScopes.Any(scope => !Enum.IsDefined(scope)))
        {
            throw new ArgumentException(
                "Select only supported mailbox route scopes.",
                nameof(request));
        }

        var address = ApprovedMailboxAddress.Normalize(request.Address);

        // The tenant identities are what make a row pollable. Their shape is business
        // policy, so Core owns it; the page only reports what Core refused.
        var mailboxIdentity = NormalizeIdentity(request.MailboxIdentity, MaximumMailboxIdentityLength);
        var inboxFolderIdentity = NormalizeIdentity(request.InboxFolderIdentity, MaximumFolderIdentityLength);
        var sentFolderIdentity = NormalizeIdentity(request.SentFolderIdentity, MaximumFolderIdentityLength);
        // Every registered mailbox is subscribed to, whatever it is used for, so
        // none is saved without the identities that name it and its folders.
        if (mailboxIdentity is null || inboxFolderIdentity is null || sentFolderIdentity is null)
        {
            throw new ApprovedMailboxUpdateException(
                ApprovedMailboxUpdateError.MissingMailboxIdentity);
        }

        return _store.UpdateAsync(
            request with
            {
                Address = address,
                RouteScopes = routeScopes,
                MailboxIdentity = mailboxIdentity,
                InboxFolderIdentity = inboxFolderIdentity,
                SentFolderIdentity = sentFolderIdentity,
                OperationKey = RequireText(
                    request.OperationKey,
                    100,
                    "An operation key is required.")
            },
            cancellationToken);
    }

    /// <summary>
    /// A mailbox identity becomes the <c>ApprovedInboxPollStates</c> primary key, which
    /// is 100 characters; the folder identities mirror the 200-character Sent-state
    /// column. Both are exact tenant identifiers, so no whitespace and no control
    /// characters are admitted. Blank means "not supplied".
    /// </summary>
    private const int MaximumMailboxIdentityLength = 100;
    private const int MaximumFolderIdentityLength = 200;

    private static string? NormalizeIdentity(string? value, int maximumLength)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        var normalized = value.Trim();
        if (normalized.Length > maximumLength
            || normalized.Any(character => char.IsControl(character) || char.IsWhiteSpace(character)))
        {
            throw new ApprovedMailboxUpdateException(
                ApprovedMailboxUpdateError.InvalidMailboxIdentity);
        }

        return normalized;
    }

    private static string RequireText(string value, int maximumLength, string message)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            throw new ArgumentException(message);
        }

        var normalized = value.Trim();
        if (normalized.Length > maximumLength)
        {
            throw new ArgumentException($"The value cannot exceed {maximumLength} characters.");
        }

        return normalized;
    }
}

public enum ApprovedMailboxUpdateError
{
    NotFound,
    DuplicateAddress,
    VersionConflict,
    OperationConflict,
    MissingMailboxIdentity,
    InvalidMailboxIdentity,
    MailboxIdentityImmutable,
    DuplicateMailboxIdentity
}

public sealed class ApprovedMailboxUpdateException(ApprovedMailboxUpdateError error)
    : InvalidOperationException("The approved-mailbox change could not be completed.")
{
    public ApprovedMailboxUpdateError Error { get; } = error;
}
