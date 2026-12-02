using Pegasus.Core.Identity;
using Pegasus.Core.Lifecycle;
using Pegasus.Core.Reports;

namespace Pegasus.Core.Cases;

/// <summary>The one type of an external organisation, chosen when it is added
/// and never changed. A Principal remains a policy-bearing record; a contact of
/// any other type may be linked to Principals.</summary>
public enum ContactRole
{
    Principal,
    ClaimSource,
    Repairer
}

/// <summary>
/// One directory organisation as the Contacts pages, a save's receipt and its
/// history read it. A Principal contact also carries its current Principal's
/// Case defaults, which its Save edits: the default fee, the default
/// inspection location and the Send from mailbox.
/// </summary>
public sealed record ContactDirectoryRecord(
    Guid OrganizationId,
    string Name,
    string? Email,
    string? Telephone,
    string? Address,
    string? Postcode,
    bool Active,
    ContactRole Role,
    long Version,
    DateTimeOffset? LastCaseReceivedAtUtc,
    string? LastCaseReference,
    IReadOnlyList<Guid>? LinkedPrincipalIds = null,
    IReadOnlyList<Guid>? OwnPrincipalIds = null,
    string? NotesOnEveryCase = null,
    string? PrincipalCode = null,
    CaseInspectionMode? PrincipalInspectionMode = null,
    decimal? DefaultFee = null,
    string? DefaultInspectionLocationLabel = null,
    string? DefaultInspectionAddress = null,
    string? DefaultInspectionPostcode = null,
    string? SendFromMailbox = null,
    string AuditReports = ClaimSourceAuditReportsPolicy.AllowCode);

/// <summary>One directory organisation as a choice or a possible match offers it: the
/// facts a Case link copies and a list draws, and the codes of the Principals it is
/// linked to, which put it first in a Case of one of them. None of the Principal facts
/// or latest Case that <see cref="ContactDirectoryRecord"/> carries for the Contacts
/// pages, receipts and history.</summary>
public sealed record ContactChoice(
    Guid OrganizationId,
    string Name,
    ContactRole Role,
    long Version,
    string? Email,
    string? Telephone,
    string? Address,
    string? Postcode,
    string? NotesOnEveryCase,
    IReadOnlyList<string>? LinkedPrincipalCodes = null)
{
    /// <summary>Whether this organisation is linked to the Principal with this code.</summary>
    public bool IsLinkedTo(string? principalCode) =>
        !string.IsNullOrWhiteSpace(principalCode)
        && LinkedPrincipalCodes is { } codes
        && codes.Contains(principalCode.Trim(), StringComparer.OrdinalIgnoreCase);
}

public sealed record ContactDirectoryQuery(
    ActionActor Actor,
    ContactRole Role,
    string? Search = null,
    int PageNumber = 1);

/// <summary>One page of one type's contacts, in name order. <paramref name="HasNextPage"/>
/// is true only when a further contact follows this page.</summary>
public sealed record ContactDirectoryPage(
    IReadOnlyList<ContactDirectoryRecord> Items,
    int PageNumber,
    bool HasNextPage);

/// <summary>
/// One contact's save. For a Principal it also carries the current
/// Principal's Case defaults:
/// <paramref name="PrincipalInspectionMode"/>, which applies to Cases made
/// afterwards; <paramref name="DefaultFee"/>, required on an existing
/// Principal and the standard fee when a new one gives none; the default
/// inspection location, which Image Based Assessment clears and which is
/// optional for a physical address; and <paramref name="SendFromMailbox"/>.
/// None of them is valid for another type. <paramref name="AuditReports"/> is a
/// Claim Source's own setting (<see cref="ClaimSourceAuditReports"/> by its
/// code) and is valid for no other type except as Allow.
/// </summary>
public sealed record SaveContactRequest(
    ActionActor Actor,
    Guid OrganizationId,
    long ExpectedVersion,
    string Name,
    string? Email,
    string? Telephone,
    string? Address,
    string? Postcode,
    bool Active,
    ContactRole Role,
    string? PrincipalCode,
    CaseInspectionMode PrincipalInspectionMode,
    IReadOnlyList<Guid> LinkedPrincipalIds,
    string OperationKey,
    string? NotesOnEveryCase = null,
    decimal? DefaultFee = null,
    string? DefaultInspectionLocationLabel = null,
    string? DefaultInspectionAddress = null,
    string? DefaultInspectionPostcode = null,
    string? SendFromMailbox = null,
    string AuditReports = ClaimSourceAuditReportsPolicy.AllowCode);

public interface IContactDirectoryQueries
{
    Task<ContactDirectoryRecord?> GetAsync(ActionActor actor, Guid organizationId, CancellationToken cancellationToken);
    Task<ContactDirectoryPage> ListAsync(ContactDirectoryQuery query, CancellationToken cancellationToken);
    /// <summary>
    /// Every active directory organisation holding one role, for the case
    /// screens that let a member of staff link one to a Case. Casework
    /// authority, not directory administration.
    /// </summary>
    Task<IReadOnlyList<ContactChoice>> ListByRoleAsync(
        ActionActor actor, ContactRole role, CancellationToken cancellationToken);
    Task<IReadOnlyList<ContactChoice>> FindPossibleMatchesAsync(
        ActionActor actor, string name, CancellationToken cancellationToken);
    /// <summary>
    /// The Principals a contact may link: every active one and, for
    /// <paramref name="contactId"/>, the inactive ones it already links, so a
    /// save of that contact keeps them (operator, 16 October 2026).
    /// </summary>
    Task<IReadOnlyList<PrincipalAdministrationDetails>> ListPrincipalChoicesAsync(
        ActionActor actor, Guid? contactId, CancellationToken cancellationToken);
}

public static class ContactDirectoryQueriesExtensions
{
    /// <summary>
    /// The active directory organisation holding <paramref name="role"/> with
    /// this identifier, or null when there is none, for the case screens that
    /// link one to a Case. Each caller keeps its own refusal.
    /// </summary>
    public static async Task<ContactChoice?> FindActiveByRoleAsync(
        this IContactDirectoryQueries queries,
        ActionActor actor,
        ContactRole role,
        Guid organizationId,
        CancellationToken cancellationToken) =>
        (await queries.ListByRoleAsync(actor, role, cancellationToken))
        .SingleOrDefault(item => item.OrganizationId == organizationId);
}

public interface IContactDirectoryAdministration
{
    Task<ContactDirectoryRecord> SaveAsync(SaveContactRequest request, CancellationToken cancellationToken);
}

public enum ContactDirectoryError
{
    ContactNotFound,
    DuplicateOrganizationName,
    DuplicatePrincipalCode,
    InvalidPrincipalAssociation,
    StaleVersion,
    OperationConflict
}

public sealed class ContactDirectoryException(ContactDirectoryError error)
    : Exception("The contact could not be saved.")
{
    public ContactDirectoryError Error { get; } = error;
}

public static partial class ContactDirectoryPolicy
{
    public const int MaximumNameLength = 300;
    public const int MaximumEmailLength = 320;
    public const int MaximumTelephoneLength = 50;
    public const int MaximumAddressLength = 1000;
    public const int MaximumPostcodeLength = 20;
    public const int MaximumNotesOnEveryCaseLength = 2000;
    public const int MaximumDefaultInspectionLocationLabelLength = 200;
    public const int MaximumDefaultInspectionAddressLength = 1000;
    public const int MaximumOperationKeyLength = 100;
    public const int PageSize = 50;
    public const int MaximumPage = int.MaxValue / PageSize;

    /// <summary>The page a list is asked for, held within 1 to <see cref="MaximumPage"/>
    /// so the offset of its first row always fits an <see cref="int"/>.</summary>
    public static int NormalizePage(int pageNumber) => Math.Clamp(pageNumber, 1, MaximumPage);

    public static SaveContactRequest Normalize(SaveContactRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        StaffAuthorization.Require(request.Actor, StaffAccessRight.ManageOrganizationsAndPrincipals);
        if (request.OrganizationId == Guid.Empty)
        {
            throw new ArgumentException("A contact identifier is required.", nameof(request));
        }
        if (request.ExpectedVersion < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(request), "The expected version cannot be negative.");
        }

        if (!Enum.IsDefined(request.Role))
        {
            throw new ArgumentException("Select a contact type.", nameof(request));
        }
        var isPrincipal = request.Role == ContactRole.Principal;
        if (isPrincipal && string.IsNullOrWhiteSpace(request.PrincipalCode))
        {
            throw new ArgumentException("A principal code is required for a principal contact.", nameof(request));
        }
        if (!isPrincipal && !string.IsNullOrWhiteSpace(request.PrincipalCode))
        {
            throw new ArgumentException("A principal code is only valid for a principal contact.", nameof(request));
        }
        var linkedPrincipalIds = request.LinkedPrincipalIds ?? [];
        if (linkedPrincipalIds.Any(id => id == Guid.Empty) || linkedPrincipalIds.Distinct().Count() != linkedPrincipalIds.Count)
        {
            throw new ArgumentException("Each linked principal must be selected once.", nameof(request));
        }
        if (linkedPrincipalIds.Count > 0 && isPrincipal)
        {
            throw new ArgumentException("A principal contact cannot link to a principal.", nameof(request));
        }
        if (!isPrincipal
            && (request.DefaultFee is not null
                || !string.IsNullOrWhiteSpace(request.DefaultInspectionLocationLabel)
                || !string.IsNullOrWhiteSpace(request.DefaultInspectionAddress)
                || !string.IsNullOrWhiteSpace(request.DefaultInspectionPostcode)
                || !string.IsNullOrWhiteSpace(request.SendFromMailbox)))
        {
            throw new ArgumentException("A Principal's Case defaults are only valid for a principal contact.", nameof(request));
        }
        if (!Enum.IsDefined(request.PrincipalInspectionMode))
        {
            throw Refused("The inspection mode is not one of the choices.", nameof(request.PrincipalInspectionMode));
        }
        if (!ClaimSourceAuditReportsPolicy.IsKnown(request.AuditReports))
        {
            throw Refused("The Audit reports setting is not one of the choices.", nameof(request.AuditReports));
        }
        if (request.Role != ContactRole.ClaimSource && request.AuditReports != ClaimSourceAuditReportsPolicy.AllowCode)
        {
            throw Refused("An Audit reports setting is only valid for a Claim Source.", nameof(request.AuditReports));
        }
        if (request.DefaultFee is { } fee)
        {
            PrincipalDefaultFeePolicy.Require(fee, nameof(request.DefaultFee));
        }
        var location = DefaultInspectionLocation(
            request.PrincipalInspectionMode,
            request.DefaultInspectionLocationLabel,
            request.DefaultInspectionAddress,
            request.DefaultInspectionPostcode);
        var sendFrom = string.IsNullOrWhiteSpace(request.SendFromMailbox)
            ? null
            : PrincipalReportSendingRules.IsAddress(request.SendFromMailbox)
                ? Required(request.SendFromMailbox, MaximumEmailLength, nameof(request.SendFromMailbox))
                : throw Refused("The Send from mailbox must be one e-mail address.", nameof(request.SendFromMailbox));

        return request with
        {
            DefaultInspectionLocationLabel = location.Label,
            DefaultInspectionAddress = location.Address,
            DefaultInspectionPostcode = location.Postcode,
            SendFromMailbox = sendFrom,
            Name = Required(request.Name, MaximumNameLength, nameof(request.Name)),
            Email = Optional(request.Email, MaximumEmailLength, nameof(request.Email)),
            Telephone = OptionalTelephone(request.Telephone, MaximumTelephoneLength, nameof(request.Telephone)),
            Address = Optional(request.Address, MaximumAddressLength, nameof(request.Address)),
            Postcode = Optional(request.Postcode, MaximumPostcodeLength, nameof(request.Postcode)),
            // Only a Principal or Claim source record carries notes on every Case (decided
            // 13 September); for any other contact type the field is absent, not kept.
            NotesOnEveryCase = isPrincipal || request.Role == ContactRole.ClaimSource
                ? Optional(request.NotesOnEveryCase, MaximumNotesOnEveryCaseLength, nameof(request.NotesOnEveryCase))
                : null,
            LinkedPrincipalIds = linkedPrincipalIds,
            PrincipalCode = string.IsNullOrWhiteSpace(request.PrincipalCode)
                ? null : OrganizationAdministrationPolicy.NormalizePrincipalCode(request.PrincipalCode, nameof(request.PrincipalCode)),
            OperationKey = Required(request.OperationKey, MaximumOperationKeyLength, nameof(request.OperationKey))
        };
    }

    /// <summary>
    /// The fee a Principal contact's save writes: the posted one, or for a
    /// new Principal that posts none the standard fee. An existing Principal
    /// must post one.
    /// </summary>
    public static decimal PrincipalDefaultFee(SaveContactRequest request, bool creatingPrincipal)
    {
        ArgumentNullException.ThrowIfNull(request);
        return request.DefaultFee is { } fee
            ? PrincipalDefaultFeePolicy.Require(fee, nameof(request.DefaultFee))
            : creatingPrincipal
                ? PrincipalDefaultFeePolicy.Standard
                : throw Refused("A Principal's default fee is required.", nameof(request.DefaultFee));
    }

    /// <summary>
    /// A Principal's default inspection location for its mode: Image Based
    /// Assessment has none; a physical address may have none (no production
    /// Principal holds one), and a label or postcode needs the address.
    /// </summary>
    public static (string? Label, string? Address, string? Postcode) DefaultInspectionLocation(
        CaseInspectionMode mode,
        string? label,
        string? address,
        string? postcode)
    {
        if (mode == CaseInspectionMode.ImageBasedAssessment)
        {
            return (null, null, null);
        }
        var normalizedAddress = Optional(address, MaximumDefaultInspectionAddressLength, nameof(SaveContactRequest.DefaultInspectionAddress));
        var normalizedLabel = Optional(label, MaximumDefaultInspectionLocationLabelLength, nameof(SaveContactRequest.DefaultInspectionLocationLabel));
        var normalizedPostcode = Optional(postcode, MaximumPostcodeLength, nameof(SaveContactRequest.DefaultInspectionPostcode));
        if (normalizedAddress is null && (normalizedLabel is not null || normalizedPostcode is not null))
        {
            throw Refused(
                "A physical default inspection location requires an address.",
                nameof(SaveContactRequest.DefaultInspectionAddress));
        }
        return (normalizedLabel, normalizedAddress, normalizedPostcode);
    }

    /// <summary>
    /// A refusal keyed to the request field it is about, so the page can show
    /// it at that field: the field is not one of the method's own parameters.
    /// </summary>
    private static ArgumentException Refused(string message, string field) => new(message, field);

    internal static string Required(string value, int max, string name) =>
        OrganizationAdministrationPolicy.NormalizeRequiredText(value, max, name);

    internal static string? Optional(string? value, int max, string name) =>
        string.IsNullOrWhiteSpace(value) ? null : Required(value, max, name);

    /// <summary>
    /// UK numbers start with 0 and are commonly written with spaces (D7): a
    /// telephone is trimmed, its internal whitespace collapsed to single
    /// spaces, and then accepted only as digits, spaces and one optional
    /// leading <c>+</c>. Letters and other punctuation are refused as a field
    /// error, never silently dropped.
    /// </summary>
    internal static string? OptionalTelephone(string? value, int max, string name)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        var collapsed = TelephoneWhitespace().Replace(value.Trim(), " ");
        if (!TelephoneShape().IsMatch(collapsed))
        {
            throw new ArgumentException("Telephone must be digits.", name);
        }

        return Required(collapsed, max, name);
    }

    [System.Text.RegularExpressions.GeneratedRegex(@"\s+")]
    private static partial System.Text.RegularExpressions.Regex TelephoneWhitespace();

    [System.Text.RegularExpressions.GeneratedRegex(@"^\+?[0-9 ]+$")]
    private static partial System.Text.RegularExpressions.Regex TelephoneShape();
}
