using System.Text.Json;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Pegasus.Core.Actors;
using Pegasus.Core.Cases;
using Pegasus.Core.Address;
using Pegasus.Core.Identity;
using Pegasus.Core.Workflow;

namespace Pegasus.Infrastructure.Persistence;

/// <summary>The one directory writer for external organisations, each of one
/// type. Principal policy stays on <see cref="PrincipalEntity"/>; this store
/// never copies credentials or report policy into a contact row.</summary>
public sealed class EfContactDirectoryAdministration(
    IDbContextFactory<PegasusDbContext> contextFactory,
    TimeProvider timeProvider,
    IMemoryCache cache)
    : IContactDirectoryAdministration, IContactDirectoryQueries
{
    private const string SaveKind = "save_contact";
    private readonly IDbContextFactory<PegasusDbContext> _contextFactory = contextFactory;
    private readonly TimeProvider _timeProvider = timeProvider;
    private readonly IMemoryCache _cache = cache;

    // A private key type, so no other IMemoryCache user can collide with an entry.
    private readonly record struct ChoicesKey(ContactRole Role);

    // Every role's list is one family: a save can move a contact between roles
    // or deactivate it, so one commit evicts them all (#1950).
    private static readonly object ChoicesFamily = new();

    public Task<ContactDirectoryRecord> SaveAsync(SaveContactRequest request, CancellationToken cancellationToken)
    {
        var normalized = ContactDirectoryPolicy.Normalize(request);
        return StoreConcurrencyRetry.ExecuteAsync(
            token => SaveOnceAsync(normalized, token), cancellationToken, IsRetryable);
    }

    public async Task<ContactDirectoryRecord?> GetAsync(ActionActor actor, Guid organizationId, CancellationToken cancellationToken)
    {
        StaffAuthorization.Require(actor, StaffAccessRight.ManageOrganizationsAndPrincipals);
        if (organizationId == Guid.Empty) throw new ArgumentException("A contact identifier is required.", nameof(organizationId));
        await using var context = await _contextFactory.CreateDbContextAsync(cancellationToken);
        var entity = await context.Organizations.AsNoTracking()
            .Include(item => item.PrincipalLinks)
            .Include(item => item.Principals)
            .SingleOrDefaultAsync(item => item.Id == organizationId, cancellationToken);
        if (entity is null) return null;
        var latest = await LatestCaseRows(context)
            .Where(item => item.OrganizationId == entity.Id)
            .FirstOrDefaultAsync(cancellationToken);
        return ToRecord(entity, latest);
    }

    public async Task<ContactDirectoryPage> ListAsync(ContactDirectoryQuery query, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(query);
        StaffAuthorization.Require(query.Actor, StaffAccessRight.ManageOrganizationsAndPrincipals);
        var pageNumber = ContactDirectoryPolicy.NormalizePage(query.PageNumber);
        var prefix = query.Search?.Trim();
        var role = ToCode(query.Role);
        await using var context = await _contextFactory.CreateDbContextAsync(cancellationToken);
        var contacts = context.Organizations.AsNoTracking().Where(item => item.Role == role);
        // A Principal is found by the start of its name or of any code it holds, an
        // earlier one included; every other type by its name only.
        if (!string.IsNullOrWhiteSpace(prefix))
        {
            contacts = query.Role == ContactRole.Principal
                ? contacts.Where(item => item.Name.StartsWith(prefix)
                    || context.Principals.Any(principal => principal.OrganizationId == item.Id && principal.Code.StartsWith(prefix)))
                : contacts.Where(item => item.Name.StartsWith(prefix));
        }
        // Each panel of the list is ordered by name (operator, 13 October 2026). One row more
        // than the page is read, so a following page is known without a count.
        var ids = await contacts.OrderBy(item => item.Name).ThenBy(item => item.Id).Select(item => item.Id)
            .Skip((pageNumber - 1) * ContactDirectoryPolicy.PageSize)
            .Take(ContactDirectoryPolicy.PageSize + 1)
            .ToArrayAsync(cancellationToken);
        var pageIds = ids.Take(ContactDirectoryPolicy.PageSize).ToArray();
        var pageLatest = pageIds.Length == 0
            ? new Dictionary<Guid, LatestCaseRow>()
            : await LatestCaseRows(context)
                .Where(item => pageIds.Contains(item.OrganizationId))
                .ToDictionaryAsync(item => item.OrganizationId, cancellationToken);
        var items = await LoadRecordsAsync(context, pageIds, pageLatest, cancellationToken);
        return new(items, pageNumber, ids.Length > ContactDirectoryPolicy.PageSize);
    }

    public async Task<IReadOnlyList<ContactChoice>> FindPossibleMatchesAsync(ActionActor actor, string name, CancellationToken cancellationToken)
    {
        StaffAuthorization.Require(actor, StaffAccessRight.ManageOrganizationsAndPrincipals);
        var normalized = name?.Trim() ?? string.Empty;
        // Any name is checked, one character included;
        // only an empty one has nothing to match.
        if (normalized.Length == 0) return [];
        await using var context = await _contextFactory.CreateDbContextAsync(cancellationToken);
        return await ReadChoicesAsync(
            context.Organizations.AsNoTracking()
                .Where(item => item.Name.StartsWith(normalized)).OrderBy(item => item.Name).ThenBy(item => item.Id)
                .Take(10),
            cancellationToken);
    }

    /// <summary>
    /// The active contacts of one role, kept in <see cref="IMemoryCache"/> until
    /// a contact save evicts every role's list. The authorisation check runs on
    /// every call, kept or not.
    /// </summary>
    public Task<IReadOnlyList<ContactChoice>> ListByRoleAsync(
        ActionActor actor,
        ContactRole role,
        CancellationToken cancellationToken)
    {
        StaffAuthorization.Require(actor, StaffAccessRight.PerformCasework);
        return EvictableCacheEntry.GetOrReadAsync(
            _cache,
            new ChoicesKey(role),
            ChoicesFamily,
            StaffSessionPolicy.AccountReadLifetime,
            slidingWindow: null,
            token => ReadByRoleAsync(role, token),
            cancellationToken);
    }

    private async Task<IReadOnlyList<ContactChoice>> ReadByRoleAsync(
        ContactRole role,
        CancellationToken cancellationToken)
    {
        await using var context = await _contextFactory.CreateDbContextAsync(cancellationToken);
        return await ReadActiveByRoleAsync(context, role, cancellationToken);
    }

    /// <summary>
    /// The active contacts of one role in name order, each with the codes of
    /// the Principals it is linked to, in one statement. The role lists read
    /// it, and so does the intake acceptance, inside its own transaction, to
    /// fill a new Case's Claim Source and Repairer.
    /// </summary>
    internal static Task<IReadOnlyList<ContactChoice>> ReadActiveByRoleAsync(
        PegasusDbContext context,
        ContactRole role,
        CancellationToken cancellationToken)
    {
        var roleCode = ToCode(role);
        return ReadLinkedChoicesAsync(
            context.Organizations.AsNoTracking()
                .Where(item => item.Active && item.Role == roleCode)
                .OrderBy(item => item.Name)
                .ThenBy(item => item.Id),
            cancellationToken);
    }

    public async Task<IReadOnlyList<PrincipalAdministrationDetails>> ListPrincipalChoicesAsync(ActionActor actor, Guid? contactId, CancellationToken cancellationToken)
    {
        StaffAuthorization.Require(actor, StaffAccessRight.ManageOrganizationsAndPrincipals);
        await using var context = await _contextFactory.CreateDbContextAsync(cancellationToken);
        var rows = await context.Principals.AsNoTracking().Include(item => item.Organization)
            .Where(item => item.IsActive || (contactId != null && item.ContactLinks.Any(link => link.OrganizationId == contactId)))
            .OrderBy(item => item.Organization.Name).ThenBy(item => item.Code).ToArrayAsync(cancellationToken);
        return rows.Select(ToPrincipalChoice).ToArray();
    }

    private async Task<ContactDirectoryRecord> SaveOnceAsync(SaveContactRequest request, CancellationToken cancellationToken)
    {
        var requestHash = EfOrganizationAdministration.HashRequest(new
        {
            command = SaveKind, request.OrganizationId, request.ExpectedVersion, request.Name,
            request.Email, request.Telephone, request.Address, request.Postcode, request.Active, request.Role, request.PrincipalCode,
            request.PrincipalInspectionMode, request.LinkedPrincipalIds, request.NotesOnEveryCase,
            request.DefaultFee, request.DefaultInspectionLocationLabel, request.DefaultInspectionAddress,
            request.DefaultInspectionPostcode, request.SendFromMailbox, request.AuditReports
        });
        await using var context = await _contextFactory.CreateDbContextAsync(cancellationToken);
        await using var transaction = await context.Database.BeginReadCommittedAsync(cancellationToken);
        var receipt = await EfOrganizationAdministration.FindReceiptAsync(context, request.OperationKey, cancellationToken);
        if (receipt is not null)
        {
            if (receipt.CommandKind != SaveKind || !EfOrganizationAdministration.SameHash(receipt.RequestHash, requestHash))
                throw new ContactDirectoryException(ContactDirectoryError.OperationConflict);
            var replay = JsonSerializer.Deserialize<ContactDirectoryRecord>(receipt.ResultJson, EfOrganizationAdministration.SerializerOptions)
                ?? throw new ContactDirectoryException(ContactDirectoryError.OperationConflict);
            await transaction.CommitAsync(cancellationToken);
            return replay;
        }

        var entity = await context.Organizations.Include(item => item.PrincipalLinks).Include(item => item.Principals)
            .SingleOrDefaultAsync(item => item.Id == request.OrganizationId, cancellationToken);
        var creating = entity is null;
        if (creating)
        {
            if (request.ExpectedVersion != 0) throw new ContactDirectoryException(ContactDirectoryError.StaleVersion);
            var normalizedName = request.Name.ToUpperInvariant();
            var roleCode = ToCode(request.Role);
            if (await context.Organizations.AnyAsync(item => item.NormalizedName == normalizedName && item.Role == roleCode, cancellationToken))
                throw new ContactDirectoryException(ContactDirectoryError.DuplicateOrganizationName);
            entity = new OrganizationEntity { Id = request.OrganizationId, Name = request.Name, Role = ToCode(request.Role), Version = 0 };
            context.Organizations.Add(entity);
        }
        else if (entity!.Role != ToCode(request.Role))
        {
            // The type is chosen when the contact is added and never changes.
            throw new ArgumentException("A contact's type cannot change.", nameof(request));
        }
        else if (entity!.Version != request.ExpectedVersion)
        {
            throw new ContactDirectoryException(ContactDirectoryError.StaleVersion);
        }
        var before = creating ? null : ToRecord(entity!);
        var changed = entity!.Name != request.Name || entity.Email != request.Email
            || entity.Telephone != request.Telephone || entity.Address != request.Address || entity.Postcode != request.Postcode || entity.Active != request.Active
            || entity.NotesOnEveryCase != request.NotesOnEveryCase || entity.AuditReports != request.AuditReports;
        entity.Name = request.Name; entity.Email = request.Email;
        entity.Telephone = request.Telephone; entity.Address = request.Address; entity.Postcode = request.Postcode; entity.Active = request.Active;
        entity.NotesOnEveryCase = request.NotesOnEveryCase;
        entity.AuditReports = request.AuditReports;

        var isPrincipal = request.Role == ContactRole.Principal;
        var creatingPrincipal = isPrincipal && entity.Principals.Count == 0;
        // A Principal contact's save carries its Case defaults: the fee
        // is required on an existing Principal and standard on a new one that
        // posts none.
        var defaultFee = isPrincipal ? ContactDirectoryPolicy.PrincipalDefaultFee(request, creatingPrincipal) : 0m;
        if (creatingPrincipal)
        {
            if (await context.Principals.AnyAsync(item => item.Code == request.PrincipalCode, cancellationToken))
                throw new ContactDirectoryException(ContactDirectoryError.DuplicatePrincipalCode);
            var lineage = new PrincipalSequenceLineageEntity { Id = Guid.NewGuid(), CreatedAtUtc = _timeProvider.GetUtcNow() };
            context.PrincipalSequenceLineages.Add(lineage);
            var created = new PrincipalEntity { Id = Guid.NewGuid(), OrganizationId = entity.Id, Code = request.PrincipalCode!, SequenceLineageId = lineage.Id, SequenceLineage = lineage, IsActive = entity.Active, InspectionMode = PrincipalInspectionModePolicy.ToCode(request.PrincipalInspectionMode), DefaultFee = defaultFee, SendFromMailbox = request.SendFromMailbox, ReportSendingRulesJson = EfOrganizationAdministration.DefaultReportSendingJson, Version = 0 };
            WriteDefaultInspectionLocation(created, request);
            entity.Principals.Add(created);
            changed = true;
        }
        foreach (var principal in entity.Principals.Where(item => item.SuccessorId is null))
        {
            var principalChanged = false;
            if (principal.IsActive != entity.Active)
            {
                principal.IsActive = entity.Active;
                principalChanged = true;
            }
            // An existing Principal takes the posted mode (operator, 16 October
            // 2026); it applies to the Cases made afterwards, and no Case already
            // made is rewritten.
            var inspectionMode = PrincipalInspectionModePolicy.ToCode(request.PrincipalInspectionMode);
            if (principal.InspectionMode != inspectionMode)
            {
                principal.InspectionMode = inspectionMode;
                principalChanged = true;
            }
            if (isPrincipal)
            {
                if (principal.DefaultFee != defaultFee)
                {
                    principal.DefaultFee = defaultFee;
                    principalChanged = true;
                }
                if (principal.SendFromMailbox != request.SendFromMailbox)
                {
                    principal.SendFromMailbox = request.SendFromMailbox;
                    principalChanged = true;
                }
                if (principal.DefaultInspectionLocationLabel != request.DefaultInspectionLocationLabel
                    || principal.DefaultInspectionAddress != request.DefaultInspectionAddress
                    || principal.DefaultInspectionPostcode != request.DefaultInspectionPostcode)
                {
                    WriteDefaultInspectionLocation(principal, request);
                    principalChanged = true;
                }
            }
            // A change to the Principal moves its version as well as the
            // contact's, so a Principal form drawn before it is stale.
            if (principalChanged)
            {
                principal.Version = checked(principal.Version + 1);
                changed = true;
            }
        }

        // A link may name an inactive Principal (operator, 16 October 2026).
        var requestedPrincipalIds = request.LinkedPrincipalIds.ToArray();
        var principals = await context.Principals
            .Where(item => requestedPrincipalIds.Contains(item.Id))
            .ToArrayAsync(cancellationToken);
        if (principals.Length != requestedPrincipalIds.Length || principals.Any(item => item.OrganizationId == entity.Id))
            throw new ContactDirectoryException(ContactDirectoryError.InvalidPrincipalAssociation);
        var existingLinks = entity.PrincipalLinks.ToArray();
        changed |= !existingLinks.Select(link => link.PrincipalId).ToHashSet().SetEquals(requestedPrincipalIds);
        context.RemoveRange(existingLinks);
        foreach (var principalId in requestedPrincipalIds)
        {
            context.Add(new ContactPrincipalLinkEntity { PrincipalId = principalId, OrganizationId = entity.Id });
        }
        entity.Version = changed ? checked(entity.Version + 1) : entity.Version;
        var result = ToRecord(entity, linkedPrincipalIds: requestedPrincipalIds);
        var now = _timeProvider.GetUtcNow();
        EfOrganizationAdministration.AddReceipt(context, request.OperationKey, SaveKind, requestHash, result, now);
        EfOrganizationAdministration.AddHistory(context, "contact", entity.Id, creating ? "contact_created" : "contact_saved", request.Actor, request.OperationKey, now, null, before, result);
        try { await context.SaveChangesAsync(cancellationToken); }
        catch (DbUpdateException exception) when (exception.GetBaseException() is SqlException { Number: 2601 or 2627 }) { throw new ContactDirectoryException(ContactDirectoryError.DuplicateOrganizationName); }
        await transaction.CommitAsync(cancellationToken);
        EvictableCacheEntry.EvictFamily(_cache, ChoicesFamily);
        return result;
    }

    /// <summary>
    /// A Principal's default inspection location as the save normalised it,
    /// with its source as the Principal's own location form wrote it: a
    /// location staff type is "manual", and none has no source.
    /// </summary>
    private static void WriteDefaultInspectionLocation(PrincipalEntity principal, SaveContactRequest request)
    {
        principal.DefaultInspectionLocationLabel = request.DefaultInspectionLocationLabel;
        principal.DefaultInspectionAddress = request.DefaultInspectionAddress;
        principal.DefaultInspectionPostcode = request.DefaultInspectionPostcode;
        principal.DefaultInspectionSourceKind = request.DefaultInspectionAddress is null ? null : "manual";
        principal.DefaultInspectionSourceRecordId = null;
        principal.DefaultInspectionSourceVersion = null;
    }

    /// <summary>
    /// The possible matches' read: the organisation's own columns and nothing
    /// else, since a match draws no Principal link.
    /// </summary>
    private static async Task<IReadOnlyList<ContactChoice>> ReadChoicesAsync(
        IQueryable<OrganizationEntity> ordered,
        CancellationToken cancellationToken)
    {
        var rows = await ordered
            .Select(item => new
            {
                item.Id,
                item.Name,
                item.Role,
                item.Version,
                item.Email,
                item.Telephone,
                item.Address,
                item.Postcode,
                item.NotesOnEveryCase
            })
            .ToArrayAsync(cancellationToken);
        return rows
            .Select(row => new ContactChoice(
                row.Id, row.Name, ParseRole(row.Role), row.Version, row.Email,
                row.Telephone, row.Address, row.Postcode, row.NotesOnEveryCase))
            .ToArray();
    }

    /// <summary>
    /// A role list's read: the same columns and, in the same statement, the
    /// codes of the Principals each organisation is linked to, which order a
    /// Case's list.
    /// </summary>
    private static async Task<IReadOnlyList<ContactChoice>> ReadLinkedChoicesAsync(
        IQueryable<OrganizationEntity> ordered,
        CancellationToken cancellationToken)
    {
        var rows = await ordered
            .Select(item => new
            {
                item.Id,
                item.Name,
                item.Role,
                item.Version,
                item.Email,
                item.Telephone,
                item.Address,
                item.Postcode,
                item.NotesOnEveryCase,
                LinkedPrincipalCodes = item.PrincipalLinks.Select(link => link.Principal.Code).ToList()
            })
            .ToArrayAsync(cancellationToken);
        return rows
            .Select(row => new ContactChoice(
                row.Id, row.Name, ParseRole(row.Role), row.Version, row.Email,
                row.Telephone, row.Address, row.Postcode, row.NotesOnEveryCase,
                [.. row.LinkedPrincipalCodes.Order(StringComparer.Ordinal)]))
            .ToArray();
    }

    private static async Task<IReadOnlyList<ContactDirectoryRecord>> LoadRecordsAsync(
        PegasusDbContext context,
        Guid[] orderedIds,
        IReadOnlyDictionary<Guid, LatestCaseRow> latestCases,
        CancellationToken cancellationToken)
    {
        if (orderedIds.Length == 0) return [];
        var entities = await context.Organizations.AsNoTracking()
            .Where(item => orderedIds.Contains(item.Id))
            .Include(item => item.PrincipalLinks)
            .Include(item => item.Principals)
            .ToDictionaryAsync(item => item.Id, cancellationToken);
        return orderedIds.Select(id => ToRecord(
                entities[id],
                latestCases.GetValueOrDefault(id)))
            .ToArray();
    }

    private static IQueryable<LatestCaseRow> LatestCaseRows(PegasusDbContext context)
    {
        var principalCases =
            from @case in context.Cases.AsNoTracking()
            join principal in context.Principals.AsNoTracking() on @case.PrincipalId equals principal.Id
            join snapshot in context.CaseDataSnapshots.AsNoTracking() on @case.Id equals snapshot.WorkId into snapshots
            from snapshot in snapshots.DefaultIfEmpty()
            select new
            {
                OrganizationId = principal.OrganizationId,
                ReceivedAtUtc = @case.CorrectedReceivedAtUtc ?? snapshot.OriginReceivedAtUtc ?? @case.CreatedAtUtc,
                Reference = @case.Reference
            };

        var snapshotCases =
            from field in context.CaseDataFields.AsNoTracking()
            join snapshot in context.CaseDataSnapshots.AsNoTracking() on field.WorkId equals snapshot.WorkId
            join @case in context.Cases.AsNoTracking() on snapshot.WorkId equals @case.Id
            join sourceKind in context.CaseDataFields.AsNoTracking()
                on new { field.WorkId, FieldName = CaseDataFieldNames.InspectionLocationSourceKind }
                equals new { sourceKind.WorkId, sourceKind.FieldName } into sourceKinds
            from sourceKind in sourceKinds.DefaultIfEmpty()
            join organization in context.Organizations.AsNoTracking() on field.Value equals organization.Id.ToString()
            where field.FieldName == CaseDataFieldNames.ClaimSourceId
                || field.FieldName == CaseDataFieldNames.RepairerId
                || (field.FieldName == CaseDataFieldNames.InspectionLocationSourceId
                    && sourceKind.Value == InspectionLocationSourceKind.Directory.ToString())
            select new
            {
                OrganizationId = organization.Id,
                ReceivedAtUtc = @case.CorrectedReceivedAtUtc ?? snapshot.OriginReceivedAtUtc ?? @case.CreatedAtUtc,
                Reference = @case.Reference
            };

        var candidates = principalCases.Concat(snapshotCases);
        var latestDates = candidates
            .GroupBy(item => item.OrganizationId)
            .Select(group => new
            {
                OrganizationId = group.Key,
                ReceivedAtUtc = group.Max(item => item.ReceivedAtUtc)
            });

        return
            from candidate in candidates
            join latestDate in latestDates
                on new { candidate.OrganizationId, candidate.ReceivedAtUtc }
                equals new { latestDate.OrganizationId, latestDate.ReceivedAtUtc }
            group candidate by new { candidate.OrganizationId, candidate.ReceivedAtUtc } into grouped
            select new LatestCaseRow
            {
                OrganizationId = grouped.Key.OrganizationId,
                ReceivedAtUtc = grouped.Key.ReceivedAtUtc,
                Reference = grouped.Min(item => item.Reference)!
            };
    }

    private static ContactDirectoryRecord ToRecord(
        OrganizationEntity entity,
        LatestCaseRow? latestCase = null,
        IReadOnlyList<Guid>? linkedPrincipalIds = null)
    {
        var links = (linkedPrincipalIds ?? entity.PrincipalLinks.Select(item => item.PrincipalId)).Order().ToArray();
        // The current Principal, the one without a successor: the mode and Case
        // defaults a save compares with and writes.
        var current = entity.Principals.FirstOrDefault(item => item.SuccessorId is null);
        return new(
            entity.Id,
            entity.Name,
            entity.Email,
            entity.Telephone,
            entity.Address,
            entity.Postcode,
            entity.Active,
            ParseRole(entity.Role),
            entity.Version,
            latestCase?.ReceivedAtUtc,
            latestCase?.Reference,
            links,
            entity.Principals.Select(item => item.Id).Order().ToArray(),
            entity.NotesOnEveryCase,
            entity.Principals.OrderByDescending(item => item.IsActive).ThenBy(item => item.Code, StringComparer.Ordinal)
                .Select(item => item.Code).FirstOrDefault(),
            current is null ? null : PrincipalInspectionModePolicy.Parse(current.InspectionMode),
            current?.DefaultFee,
            current?.DefaultInspectionLocationLabel,
            current?.DefaultInspectionAddress,
            current?.DefaultInspectionPostcode,
            current?.SendFromMailbox,
            entity.AuditReports);
    }

    private sealed class LatestCaseRow
    {
        public Guid OrganizationId { get; init; }
        public DateTimeOffset ReceivedAtUtc { get; init; }
        public string Reference { get; init; } = string.Empty;
    }

    private static PrincipalAdministrationDetails ToPrincipalChoice(PrincipalEntity item) => new(item.Organization.Name, new(item.Id, item.OrganizationId, item.Code, item.SequenceLineageId, item.PredecessorId, item.SuccessorId, item.IsActive, item.Version, 0, PrincipalInspectionModePolicy.Parse(item.InspectionMode), EfOrganizationAdministration.ReadReportSending(item.ReportSendingRulesJson), SendFromMailbox: item.SendFromMailbox, ReportImages: item.ReportImages));
    private static string ToCode(ContactRole role) => role switch { ContactRole.Principal => "principal", ContactRole.ClaimSource => "claim_source", ContactRole.Repairer => "repairer", _ => throw new ArgumentOutOfRangeException(nameof(role)) };
    private static ContactRole ParseRole(string role) => role switch { "principal" => ContactRole.Principal, "claim_source" => ContactRole.ClaimSource, "repairer" => ContactRole.Repairer, _ => throw new InvalidOperationException("The contact role is invalid.") };
    private static bool IsRetryable(Exception error) => error is ContactDirectoryException { Error: ContactDirectoryError.StaleVersion or ContactDirectoryError.DuplicateOrganizationName or ContactDirectoryError.DuplicatePrincipalCode } || error is SqlException { Number: 1205 or 2601 or 2627 } || error.InnerException is not null && IsRetryable(error.InnerException);
}
