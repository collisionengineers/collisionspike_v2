using System.Globalization;
using System.Linq.Expressions;
using Microsoft.EntityFrameworkCore;
using Pegasus.Core.Cases;
using Pegasus.Core.Intake;
using Pegasus.Core.Workflow;

namespace Pegasus.Infrastructure.Persistence;

/// <summary>
/// The case-match read model: normalized identity keys per accepted case, maintained in
/// the same transaction as the case-data writers so an inbound email can never miss a
/// just-accepted case. Lifecycle state is deliberately not a column — the candidate
/// query joins CaseWorkflows, so state transitions need no index maintenance.
/// </summary>
internal sealed class CaseMatchIndexEntity
{
    public Guid CaseId { get; set; }
    public CaseEntity Case { get; set; } = null!;
    public required string PrincipalCode { get; set; }
    public string? DurableClaimToken { get; set; }
    public string? NormalizedVrm { get; set; }
    public string? NormalizedSurname { get; set; }
    public string? NormalizedFirstInitial { get; set; }
    public DateOnly? IncidentDate { get; set; }
    public required string MatchPolicyKey { get; set; }
    public int MatchPolicyVersion { get; set; }
    public DateTimeOffset UpdatedAtUtc { get; set; }
}

internal sealed class IntakeCaseMatchDecisionEntity
{
    public Guid IntakeReceiptId { get; set; }
    public IntakeReceiptEntity IntakeReceipt { get; set; } = null!;
    public required string Outcome { get; set; }
    public Guid? MatchedCaseId { get; set; }
    public Guid? RedirectedFromCaseId { get; set; }
    public required string MatchKeysJson { get; set; }
    public required string CandidatesJson { get; set; }
    public required string Reason { get; set; }
    public required string PolicyKey { get; set; }
    public int PolicyVersion { get; set; }
}

internal static class CaseMatchModelConfiguration
{
    public static void Configure(ModelBuilder builder)
    {
        builder.Entity<CaseMatchIndexEntity>(entity =>
        {
            entity.ToTable("CaseMatchIndex");
            entity.HasKey(item => item.CaseId);
            entity.Property(item => item.PrincipalCode).HasMaxLength(100).IsRequired();
            entity.Property(item => item.DurableClaimToken).HasMaxLength(100);
            entity.Property(item => item.NormalizedVrm).HasMaxLength(20);
            entity.Property(item => item.NormalizedSurname).HasMaxLength(100);
            entity.Property(item => item.NormalizedFirstInitial).HasMaxLength(1);
            entity.Property(item => item.MatchPolicyKey).HasMaxLength(100).IsRequired();
            entity.HasIndex(item => new { item.PrincipalCode, item.DurableClaimToken });
            entity.HasIndex(item => new { item.PrincipalCode, item.NormalizedVrm });
            entity.HasIndex(item => new { item.PrincipalCode, item.NormalizedSurname });
            entity.HasOne(item => item.Case)
                .WithOne()
                .HasForeignKey<CaseMatchIndexEntity>(item => item.CaseId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        builder.Entity<IntakeCaseMatchDecisionEntity>(entity =>
        {
            entity.ToTable("IntakeCaseMatchDecisions");
            entity.HasKey(item => item.IntakeReceiptId);
            entity.Property(item => item.Outcome).HasMaxLength(40).IsRequired();
            entity.Property(item => item.MatchKeysJson).IsRequired();
            entity.Property(item => item.CandidatesJson).IsRequired();
            entity.Property(item => item.Reason).HasMaxLength(500).IsRequired();
            entity.Property(item => item.PolicyKey).HasMaxLength(100).IsRequired();
            entity.HasOne(item => item.IntakeReceipt)
                .WithOne(item => item.CaseMatchDecision)
                .HasForeignKey<IntakeCaseMatchDecisionEntity>(item => item.IntakeReceiptId)
                .OnDelete(DeleteBehavior.Cascade);
        });
    }
}

/// <summary>
/// Derives the index row for a case from its current typed case data through the
/// Principal's one normalization grammar (Confirmed value wins over Suggestion over
/// Fact, matching CaseField semantics). Returns null when the case has no Principal; a
/// Principal with no instruction profile is indexed by <see cref="DeclaredCaseMatchPolicy"/>.
/// </summary>
internal static class CaseMatchIndexProjector
{
    public static CaseMatchIndexEntity? Project(
        CaseEntity caseEntity,
        IReadOnlyList<CaseDataFieldEntity> fields,
        IEnumerable<IPrincipalCaseMatchPolicy> policies,
        DateTimeOffset updatedAtUtc)
    {
        // A Triage Case is never an intake match target: it is not a definitive
        // instruction, and a later instruction is a Case of its own.
        if (string.Equals(caseEntity.Type, CaseTypeCodes.Triage, StringComparison.Ordinal))
        {
            return null;
        }

        var principal = CurrentValue(fields, CaseDataFieldNames.PrincipalCode);
        if (principal is null)
        {
            return null;
        }

        // Every Principal's Cases are indexed, so a declared instruction from
        // a Principal with no instruction profile is matched too.
        var policy = DeclaredCaseMatchPolicy.For(policies, principal);

        var keys = policy.DeriveIndexKeys(new(
            CurrentValue(fields, CaseDataFieldNames.ClaimNumber),
            CurrentValue(fields, CaseDataFieldNames.VehicleRegistration),
            CurrentValue(fields, CaseDataFieldNames.ClaimantName),
            ParseDate(CurrentValue(fields, CaseDataFieldNames.IncidentDate))));
        return new()
        {
            CaseId = caseEntity.Id,
            Case = caseEntity,
            PrincipalCode = principal!,
            DurableClaimToken = keys.DurableClaimToken,
            NormalizedVrm = keys.NormalizedVrm,
            NormalizedSurname = keys.NormalizedSurname,
            NormalizedFirstInitial = keys.NormalizedFirstInitial,
            IncidentDate = keys.IncidentDate,
            MatchPolicyKey = policy.PolicyKey,
            MatchPolicyVersion = policy.PolicyVersion,
            UpdatedAtUtc = updatedAtUtc
        };
    }

    public static void Apply(
        PegasusDbContext context,
        CaseMatchIndexEntity? existing,
        CaseMatchIndexEntity? projected)
    {
        if (projected is null)
        {
            if (existing is not null)
            {
                context.Remove(existing);
            }
            return;
        }

        if (existing is null)
        {
            context.CaseMatchIndex.Add(projected);
            return;
        }

        existing.PrincipalCode = projected.PrincipalCode;
        existing.DurableClaimToken = projected.DurableClaimToken;
        existing.NormalizedVrm = projected.NormalizedVrm;
        existing.NormalizedSurname = projected.NormalizedSurname;
        existing.NormalizedFirstInitial = projected.NormalizedFirstInitial;
        existing.IncidentDate = projected.IncidentDate;
        existing.MatchPolicyKey = projected.MatchPolicyKey;
        existing.MatchPolicyVersion = projected.MatchPolicyVersion;
        existing.UpdatedAtUtc = projected.UpdatedAtUtc;
    }

    private static string? CurrentValue(
        IReadOnlyList<CaseDataFieldEntity> fields,
        string fieldName)
    {
        var byKind = fields
            .Where(field => field.FieldName == fieldName)
            .ToDictionary(field => field.ValueKind, field => field.Value);
        var value = byKind.GetValueOrDefault(CaseDataCodes.Confirmed)
            ?? byKind.GetValueOrDefault(CaseDataCodes.Suggestion)
            ?? byKind.GetValueOrDefault(CaseDataCodes.Fact);
        return string.IsNullOrWhiteSpace(value) ? null : value;
    }

    private static DateOnly? ParseDate(string? value) =>
        DateOnly.TryParseExact(
            value,
            "yyyy-MM-dd",
            CultureInfo.InvariantCulture,
            DateTimeStyles.None,
            out var date)
            ? date
            : null;
}

public sealed class EfCaseMatchIndex : ICaseMatchCandidateQueries
{
    private readonly IDbContextFactory<PegasusDbContext>? _contextFactory;
    private readonly PegasusDbContext? _transactionContext;

    public EfCaseMatchIndex(IDbContextFactory<PegasusDbContext> contextFactory) =>
        _contextFactory = contextFactory;

    internal EfCaseMatchIndex(PegasusDbContext transactionContext) =>
        _transactionContext = transactionContext;

    public async Task<IReadOnlyList<CaseMatchCandidate>> FindByAnyKeyAsync(
        string principalCode,
        CaseMatchKeys keys,
        CancellationToken cancellationToken)
    {
        if (_transactionContext is not null)
        {
            return await FindByAnyKeyAsync(_transactionContext, principalCode, keys, cancellationToken);
        }

        await using var context = await _contextFactory!.CreateDbContextAsync(cancellationToken);
        return await FindByAnyKeyAsync(context, principalCode, keys, cancellationToken);
    }

    private static async Task<IReadOnlyList<CaseMatchCandidate>> FindByAnyKeyAsync(
        PegasusDbContext context,
        string principalCode,
        CaseMatchKeys keys,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(principalCode);
        ArgumentNullException.ThrowIfNull(keys);

        var claim = keys.DurableClaimToken;
        var vrm = keys.NormalizedVrm;
        var surname = keys.NormalizedSurname;
        return await ReadCandidatesAsync(
            context,
            item => item.PrincipalCode == principalCode
                && ((claim != null && item.DurableClaimToken == claim)
                    || (vrm != null && item.NormalizedVrm == vrm)
                    || (surname != null && item.NormalizedSurname == surname)),
            cancellationToken);
    }

    internal static async Task<IReadOnlyList<CaseMatchCandidate>> ReadCandidatesAsync(
        PegasusDbContext context,
        Expression<Func<CaseMatchIndexEntity, bool>> predicate,
        CancellationToken cancellationToken)
    {
        var rows = await context.CaseMatchIndex
            .AsNoTracking()
            .Where(predicate)
            .Join(
                context.CaseWorkflows.AsNoTracking(),
                index => index.CaseId,
                workflow => workflow.CaseId,
                (index, workflow) => new
                {
                    Index = index,
                    workflow.State,
                    workflow.ReplacementCaseId
                })
            .ToListAsync(cancellationToken);

        return rows
            .Select(row => new CaseMatchCandidate(
                row.Index.CaseId,
                row.Index.PrincipalCode,
                row.Index.DurableClaimToken,
                row.Index.NormalizedVrm,
                row.Index.NormalizedSurname,
                row.Index.NormalizedFirstInitial,
                row.Index.IncidentDate,
                Enum.Parse<CaseLifecycleState>(row.State),
                row.ReplacementCaseId))
            .ToArray();
    }

    public async Task<CaseMatchCandidate?> FindByCaseIdAsync(
        Guid caseId,
        CancellationToken cancellationToken)
    {
        if (_transactionContext is not null)
        {
            return await FindByCaseIdAsync(_transactionContext, caseId, cancellationToken);
        }

        await using var context = await _contextFactory!.CreateDbContextAsync(cancellationToken);
        return await FindByCaseIdAsync(context, caseId, cancellationToken);
    }

    private static async Task<CaseMatchCandidate?> FindByCaseIdAsync(
        PegasusDbContext context,
        Guid caseId,
        CancellationToken cancellationToken)
    {
        var row = await context.CaseMatchIndex
            .AsNoTracking()
            .Where(item => item.CaseId == caseId)
            .Join(
                context.CaseWorkflows.AsNoTracking(),
                index => index.CaseId,
                workflow => workflow.CaseId,
                (index, workflow) => new
                {
                    Index = index,
                    workflow.State,
                    workflow.ReplacementCaseId
                })
            .SingleOrDefaultAsync(cancellationToken);
        return row is null
            ? null
            : new(
                row.Index.CaseId,
                row.Index.PrincipalCode,
                row.Index.DurableClaimToken,
                row.Index.NormalizedVrm,
                row.Index.NormalizedSurname,
                row.Index.NormalizedFirstInitial,
                row.Index.IncidentDate,
                Enum.Parse<CaseLifecycleState>(row.State),
                row.ReplacementCaseId);
    }
}

/// <summary>
/// The match-index rows that a page of Triage Cases can match, read in one
/// statement. It answers <see cref="FindByAnyKeyAsync"/> from those rows by
/// the predicate <see cref="EfCaseMatchIndex"/> sends the database, and leaves
/// <see cref="FindByCaseIdAsync"/> (a Created in error replacement) to it.
/// </summary>
internal sealed class CaseMatchIndexSnapshot : ICaseMatchCandidateQueries
{
    private readonly IReadOnlyList<CaseMatchCandidate> _rows;
    private readonly ICaseMatchCandidateQueries _hops;

    private CaseMatchIndexSnapshot(IReadOnlyList<CaseMatchCandidate> rows, ICaseMatchCandidateQueries hops)
    {
        _rows = rows;
        _hops = hops;
    }

    /// <summary>
    /// Reads every row of the wanted Principals matching any wanted key, which
    /// holds every row each (Principal, keys) pair would find. No statement
    /// is sent when no pair has a key.
    /// </summary>
    public static async Task<CaseMatchIndexSnapshot> ReadAsync(
        PegasusDbContext context,
        IReadOnlyList<(string PrincipalCode, CaseMatchIndexKeys Keys)> wanted,
        CancellationToken cancellationToken)
    {
        var hops = new EfCaseMatchIndex(context);
        var principalCodes = wanted.Select(item => item.PrincipalCode).Distinct().ToList();
        var claims = wanted.Select(item => item.Keys.DurableClaimToken).Where(key => key is not null).Distinct().ToList();
        var vrms = wanted.Select(item => item.Keys.NormalizedVrm).Where(key => key is not null).Distinct().ToList();
        var surnames = wanted.Select(item => item.Keys.NormalizedSurname).Where(key => key is not null).Distinct().ToList();
        if (claims.Count + vrms.Count + surnames.Count == 0)
        {
            return new([], hops);
        }

        var rows = await EfCaseMatchIndex.ReadCandidatesAsync(
            context,
            item => principalCodes.Contains(item.PrincipalCode)
                && (claims.Contains(item.DurableClaimToken)
                    || vrms.Contains(item.NormalizedVrm)
                    || surnames.Contains(item.NormalizedSurname)),
            cancellationToken);
        return new(rows, hops);
    }

    public Task<IReadOnlyList<CaseMatchCandidate>> FindByAnyKeyAsync(
        string principalCode,
        CaseMatchKeys keys,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(principalCode);
        ArgumentNullException.ThrowIfNull(keys);

        // No CaseMatchIndex column sets its own collation, so the database
        // compares these without regard to case, and so does this. The
        // incident date never selects a candidate.
        IReadOnlyList<CaseMatchCandidate> matches = [.. _rows.Where(row =>
            Same(row.PrincipalCode, principalCode)
            && ((keys.DurableClaimToken is not null && Same(row.DurableClaimToken, keys.DurableClaimToken))
                || (keys.NormalizedVrm is not null && Same(row.NormalizedVrm, keys.NormalizedVrm))
                || (keys.NormalizedSurname is not null && Same(row.NormalizedSurname, keys.NormalizedSurname))))];
        return Task.FromResult(matches);
    }

    public Task<CaseMatchCandidate?> FindByCaseIdAsync(Guid caseId, CancellationToken cancellationToken) =>
        _hops.FindByCaseIdAsync(caseId, cancellationToken);

    private static bool Same(string? left, string? right) =>
        string.Equals(left, right, StringComparison.OrdinalIgnoreCase);
}
