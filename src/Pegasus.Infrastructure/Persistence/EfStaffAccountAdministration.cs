using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.AspNetCore.Identity;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Pegasus.Core.Identity;
using Pegasus.Core.Lifecycle;
using Pegasus.Core.Workflow;

namespace Pegasus.Infrastructure.Persistence;

public sealed class EfStaffAccountAdministration(
    PegasusDbContext context,
    UserManager<PegasusIdentityUser> userManager,
    StaffAccountReads accountReads,
    TimeProvider timeProvider)
    : ICreateStaffAccountStore,
      IDisableStaffAccountStore,
      IUpdateStaffAccountSettingsStore,
      IEnableStaffAccountStore,
      IForceStaffLogoutStore,
      IResetStaffPasswordStore,
      IDeleteStaffAccountStore
{
    public async Task<CreateStaffAccountResult> CreateAsync(
        CreateStaffAccountRequest request,
        CancellationToken cancellationToken)
    {
        var normalizedUserName = NormalizeUserName(request.UserName);
        await using var transaction = await context.Database.BeginReadCommittedAsync(cancellationToken);
        // The user name's row, or the gap a new one would fill, is the first
        // lock, so a second create of the name waits, then replays or is
        // refused as a duplicate.
        await context.Database.ExecuteSqlAsync(
            $"SELECT 1 FROM [AspNetUsers] WITH (UPDLOCK, HOLDLOCK) WHERE [NormalizedUserName] = {normalizedUserName}",
            cancellationToken);
        var replay = await FindOperationAsync(request.OperationKey, cancellationToken);
        if (replay is not null)
        {
            if (replay.EventKind != "staff_account_created"
                || !Guid.TryParse(replay.AggregateId, out var replayStaffId))
            {
                throw OperationConflict();
            }

            var replayUser = await FindUserAsync(replayStaffId, cancellationToken);
            if (!string.Equals(
                    replayUser.NormalizedUserName,
                    normalizedUserName,
                    StringComparison.Ordinal))
            {
                throw OperationConflict();
            }

            var replayRole = await GetRoleAsync(replayUser);
            await transaction.CommitAsync(cancellationToken);
            return new(
                EfStaffAccountQueries.Summary(replayUser, replayRole),
                WasReplay: true);
        }

        if (await context.Users.AnyAsync(
                item => item.NormalizedUserName == normalizedUserName,
                cancellationToken))
        {
            throw new StaffAccountAdministrationException(
                StaffAccountAdministrationError.DuplicateUserName);
        }

        var account = await CreateUserCoreAsync(
            request.Actor,
            request.UserName,
            request.TemporaryPassword,
            StaffRole.User,
            "staff_account_created",
            request.OperationKey,
            cancellationToken);
        await context.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return new(account, WasReplay: false);
    }

    public async Task<DisableStaffAccountResult> DisableAsync(
        DisableStaffAccountRequest request,
        CancellationToken cancellationToken)
    {
        return await RunMappedAsync(() => DisableCoreAsync(request, cancellationToken));
    }

    private async Task<DisableStaffAccountResult> DisableCoreAsync(
        DisableStaffAccountRequest request,
        CancellationToken cancellationToken)
    {
        // Serializable: the last enabled Administrator is a rule over every
        // account, and no one row covers it.
        await using var transaction = await context.Database.BeginSerializableAsync(cancellationToken);
        var replay = await FindOperationAsync(request.OperationKey, cancellationToken);
        if (replay is not null)
        {
            if (replay.AggregateId != request.StaffId.ToString("D")
                || replay.EventKind != "staff_account_disabled"
                || !string.Equals(replay.Reason, request.Reason, StringComparison.Ordinal))
            {
                throw OperationConflict();
            }

            var replayUser = await FindUserAsync(request.StaffId, cancellationToken);
            var replayRole = await GetRoleAsync(replayUser);
            await transaction.CommitAsync(cancellationToken);
            return new(
                EfStaffAccountQueries.Summary(
                    replayUser,
                    replayRole),
                WasReplay: true);
        }

        var user = await FindUserAsync(request.StaffId, cancellationToken);
        RequireExpectedVersion(user, request.ExpectedVersion);
        var role = await GetRoleAsync(user);
        if (user.IsEnabled
            && role == StaffRole.Administrator
            && await CountEnabledAdministratorsAsync(cancellationToken) <= 1)
        {
            throw new StaffAccountAdministrationException(
                StaffAccountAdministrationError.LastAdministrator);
        }

        var before = Snapshot(user, role);
        user.IsEnabled = false;
        user.Version++;
        if (before != Snapshot(user, role))
        {
            ThrowIfFailed(await userManager.UpdateSecurityStampAsync(user));
        }

        await EfEditScopeStore.ClearForActorAsync(
            context,
            ActionActor.Staff(user.Id, [role]),
            cancellationToken);

        var now = timeProvider.GetUtcNow();
        AddHistory(
            request.Actor,
            user.Id,
            "staff_account_disabled",
            request.OperationKey,
            before,
            Snapshot(user, role),
            now,
            request.Reason);
        AddSecurityEvent(
            SecurityEventType.SecurityStampChanged,
            user.Id.ToString("D"),
            request.Actor,
            request.OperationKey,
            "staff_account_disabled",
            now);
        await context.SaveChangesAsync(cancellationToken);
        await InvalidateChangedSignatoriesAsync(now, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        accountReads.Evict(user.Id);
        return new(
            EfStaffAccountQueries.Summary(
                user,
                role),
            WasReplay: false);
    }

    public async Task<UpdateStaffAccountSettingsResult> UpdateAsync(
        UpdateStaffAccountSettingsRequest request,
        CancellationToken cancellationToken)
    {
        return await RunMappedAsync(() => UpdateSettingsCoreAsync(request, cancellationToken));
    }

    private async Task<UpdateStaffAccountSettingsResult> UpdateSettingsCoreAsync(
        UpdateStaffAccountSettingsRequest request,
        CancellationToken cancellationToken)
    {
        // Serializable: the last enabled Administrator is a rule over every
        // account, and no one row covers it.
        await using var transaction = await context.Database.BeginSerializableAsync(cancellationToken);
        var replay = await FindOperationAsync(request.OperationKey, cancellationToken);
        if (replay is not null)
        {
            if (replay.AggregateId != request.StaffId.ToString("D")
                || replay.EventKind != "staff_account_settings_updated"
                || !string.Equals(replay.Reason, request.Reason, StringComparison.Ordinal)
                || !RecordedSettingsEqual(replay.AfterJson, request))
            {
                throw OperationConflict();
            }

            var replayUser = await FindUserAsync(request.StaffId, cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            return new(
                EfStaffAccountQueries.Summary(
                    replayUser,
                    await GetRoleAsync(replayUser)),
                WasReplay: true);
        }

        var user = await FindUserAsync(request.StaffId, cancellationToken);
        RequireExpectedVersion(user, request.ExpectedVersion);
        var currentRole = await GetRoleAsync(user);
        if (user.IsEnabled
            && currentRole == StaffRole.Administrator
            && request.Role != StaffRole.Administrator
            && await CountEnabledAdministratorsAsync(cancellationToken) <= 1)
        {
            throw new StaffAccountAdministrationException(
                StaffAccountAdministrationError.LastAdministrator);
        }

        var before = Snapshot(user, currentRole);
        var roleChanged = currentRole != request.Role;
        if (roleChanged
            && Guid.TryParse(request.Actor.SubjectId, out var actorId)
            && actorId == user.Id)
        {
            throw new StaffAccountAdministrationException(
                StaffAccountAdministrationError.SelfAction);
        }
        if (roleChanged)
        {
            ThrowIfFailed(await userManager.RemoveFromRoleAsync(user, RoleName(currentRole)));
            ThrowIfFailed(await userManager.AddToRoleAsync(user, RoleName(request.Role)));
            ThrowIfFailed(await userManager.UpdateSecurityStampAsync(user));
        }

        var previousDefault = await context.Users.SingleOrDefaultAsync(
            item => item.IsDefaultSignOffEngineer,
            cancellationToken);
        ApplySignOffSettings(user, request, previousDefault);
        if (previousDefault is not null
            && previousDefault.Id != user.Id
            && !previousDefault.IsDefaultSignOffEngineer)
        {
            previousDefault.Version++;
        }
        var settingsChanged = before != Snapshot(user, request.Role);
        if (settingsChanged)
        {
            user.Version++;
        }

        var now = timeProvider.GetUtcNow();
        AddHistory(
            request.Actor,
            user.Id,
            "staff_account_settings_updated",
            request.OperationKey,
            before,
            Snapshot(user, request.Role),
            now,
            request.Reason);
        if (roleChanged)
        {
            AddSecurityEvent(
                SecurityEventType.SecurityStampChanged,
                user.Id.ToString("D"),
                request.Actor,
                request.OperationKey,
                "staff_account_settings_updated",
                now);
            await EfEditScopeStore.ClearForActorAsync(
                context,
                ActionActor.Staff(user.Id, [request.Role]),
                cancellationToken);
        }

        await context.SaveChangesAsync(cancellationToken);
        if (settingsChanged)
        {
            await InvalidateChangedSignatoriesAsync(now, cancellationToken);
        }
        await transaction.CommitAsync(cancellationToken);
        accountReads.Evict(user.Id);
        return new(
            EfStaffAccountQueries.Summary(
                user,
                request.Role),
            WasReplay: false);
    }

    public async Task<EnableStaffAccountResult> EnableAsync(
        EnableStaffAccountRequest request,
        CancellationToken cancellationToken) =>
        await RunMappedAsync(() => EnableCoreAsync(request, cancellationToken));

    private async Task<EnableStaffAccountResult> EnableCoreAsync(
        EnableStaffAccountRequest request,
        CancellationToken cancellationToken)
    {
        await using var transaction = await context.Database.BeginReadCommittedAsync(cancellationToken);
        var replay = await FindOperationAsync(request.OperationKey, cancellationToken);
        if (replay is not null)
        {
            if (replay.AggregateId != request.StaffId.ToString("D")
                || replay.EventKind != "staff_account_enabled"
                || !string.Equals(replay.Reason, request.Reason, StringComparison.Ordinal))
            {
                throw OperationConflict();
            }

            await transaction.CommitAsync(cancellationToken);
            var replayUser = await FindUserAsync(request.StaffId, cancellationToken);
            return new(
                EfStaffAccountQueries.Summary(replayUser, await GetRoleAsync(replayUser)),
                WasReplay: true);
        }

        var user = await FindUserAsync(request.StaffId, cancellationToken);
        RequireExpectedVersion(user, request.ExpectedVersion);
        var role = await GetRoleAsync(user);
        var before = Snapshot(user, role);
        user.IsEnabled = true;
        user.Version++;
        if (before != Snapshot(user, role))
        {
            ThrowIfFailed(await userManager.UpdateSecurityStampAsync(user));
        }

        var now = timeProvider.GetUtcNow();
        AddHistory(
            request.Actor,
            user.Id,
            "staff_account_enabled",
            request.OperationKey,
            before,
            Snapshot(user, role),
            now,
            request.Reason);
        await EfEditScopeStore.ClearForActorAsync(
            context, ActionActor.Staff(user.Id, [role]), cancellationToken);
        await context.SaveChangesAsync(cancellationToken);
        await InvalidateChangedSignatoriesAsync(now, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        accountReads.Evict(user.Id);
        return new(EfStaffAccountQueries.Summary(user, role), WasReplay: false);
    }

    public async Task<ForceStaffLogoutResult> ForceLogoutAsync(
        ForceStaffLogoutRequest request,
        CancellationToken cancellationToken) =>
        await RunMappedAsync(() => ForceLogoutCoreAsync(request, cancellationToken));

    private async Task<ForceStaffLogoutResult> ForceLogoutCoreAsync(
        ForceStaffLogoutRequest request,
        CancellationToken cancellationToken)
    {
        await using var transaction = await context.Database.BeginReadCommittedAsync(cancellationToken);
        var replay = await FindOperationAsync(request.OperationKey, cancellationToken);
        if (replay is not null)
        {
            EnsureReplay(replay, request.StaffId, "staff_logout_forced", request.Reason);
            await transaction.CommitAsync(cancellationToken);
            return new(request.StaffId, WasReplay: true);
        }

        var user = await FindUserAsync(request.StaffId, cancellationToken);
        RequireExpectedVersion(user, request.ExpectedVersion);
        var role = await GetRoleAsync(user);
        var before = Snapshot(user, role);
        user.Version++;
        ThrowIfFailed(await userManager.UpdateSecurityStampAsync(user));
        var now = timeProvider.GetUtcNow();
        AddHistory(
            request.Actor,
            user.Id,
            "staff_logout_forced",
            request.OperationKey,
            before,
            Snapshot(user, role),
            now,
            request.Reason);
        AddSecurityEvent(
            SecurityEventType.SecurityStampChanged,
            user.Id.ToString("D"),
            request.Actor,
            request.OperationKey,
            "staff_logout_forced",
            now);
        await EfEditScopeStore.ClearForActorAsync(
            context, ActionActor.Staff(user.Id, [role]), cancellationToken);
        await context.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        accountReads.Evict(user.Id);
        return new(user.Id, WasReplay: false);
    }

    public async Task<ResetStaffPasswordResult> ResetPasswordAsync(
        ResetStaffPasswordRequest request,
        CancellationToken cancellationToken) =>
        await RunMappedAsync(() => ResetPasswordCoreAsync(request, cancellationToken));

    private async Task<ResetStaffPasswordResult> ResetPasswordCoreAsync(
        ResetStaffPasswordRequest request,
        CancellationToken cancellationToken)
    {
        await using var transaction = await context.Database.BeginReadCommittedAsync(cancellationToken);
        if (await FindOperationAsync(request.OperationKey, cancellationToken) is not null)
        {
            // The generated value is deliberately never persisted, so it cannot be
            // revealed again by replaying an administrator request.
            throw OperationConflict();
        }

        var user = await FindUserAsync(request.StaffId, cancellationToken);
        // The version first: a request rendered before another Administrator
        // disabled the account is stale, and asks for a reload.
        RequireExpectedVersion(user, request.ExpectedVersion);
        if (!user.IsEnabled)
        {
            throw new StaffAccountAdministrationException(
                StaffAccountAdministrationError.DisabledAccount);
        }

        var role = await GetRoleAsync(user);
        var temporaryPassword = GenerateTemporaryPassword();
        var before = Snapshot(user, role);
        user.Version++;
        user.PasswordHash = userManager.PasswordHasher.HashPassword(user, temporaryPassword);
        user.MustChangePassword = true;
        ThrowIfFailed(await userManager.UpdateSecurityStampAsync(user));
        var now = timeProvider.GetUtcNow();
        AddHistory(
            request.Actor,
            user.Id,
            "staff_password_reset",
            request.OperationKey,
            before,
            Snapshot(user, role),
            now,
            request.Reason);
        AddSecurityEvent(
            SecurityEventType.PasswordChanged,
            user.Id.ToString("D"),
            request.Actor,
            request.OperationKey,
            "staff_password_reset",
            now);
        await EfEditScopeStore.ClearForActorAsync(
            context, ActionActor.Staff(user.Id, [role]), cancellationToken);
        await context.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        accountReads.Evict(user.Id);
        return new(
            user.Id,
            temporaryPassword,
            wasReplay: false);
    }

    public async Task<DeleteStaffAccountResult> DeleteAsync(
        DeleteStaffAccountRequest request,
        CancellationToken cancellationToken) =>
        await RunMappedAsync(() => DeleteCoreAsync(request, cancellationToken));

    private async Task<DeleteStaffAccountResult> DeleteCoreAsync(
        DeleteStaffAccountRequest request,
        CancellationToken cancellationToken)
    {
        // Serializable: the last enabled Administrator and the open Cases the
        // account is Engineer on are rules over many rows, and no one row
        // covers them.
        await using var transaction = await context.Database.BeginSerializableAsync(cancellationToken);
        var replay = await FindOperationAsync(request.OperationKey, cancellationToken);
        if (replay is not null)
        {
            EnsureReplay(replay, request.StaffId, "staff_account_deleted", request.Reason);
            await transaction.CommitAsync(cancellationToken);
            return new(
                request.StaffId,
                CredentialsCleared: true,
                WasReplay: true);
        }

        var user = await FindUserAsync(request.StaffId, cancellationToken);
        RequireExpectedVersion(user, request.ExpectedVersion);
        var role = await GetRoleAsync(user);
        if (user.IsEnabled
            && role == StaffRole.Administrator
            && await CountEnabledAdministratorsAsync(cancellationToken) <= 1)
        {
            throw new StaffAccountAdministrationException(
                StaffAccountAdministrationError.LastAdministrator);
        }

        if (await IsEngineerOnOpenCasesAsync(user.Id, cancellationToken))
        {
            throw new StaffAccountAdministrationException(
                StaffAccountAdministrationError.AssignedToOpenCases);
        }

        var before = Snapshot(user, role);
        // The row goes. What it can no longer answer for is settled first: its
        // edit scopes are released, and the rows keyed on it removed or
        // detached. The history row keeps the account as it was, under its own
        // id.
        await EfEditScopeStore.ClearForActorAsync(
            context, ActionActor.Staff(user.Id, [role]), cancellationToken);
        await RemoveDependentsAsync(user.Id, cancellationToken);
        var now = timeProvider.GetUtcNow();
        AddHistory(
            request.Actor,
            user.Id,
            "staff_account_deleted",
            request.OperationKey,
            before,
            Snapshot(user, role),
            now,
            request.Reason);
        AddSecurityEvent(
            SecurityEventType.SecurityStampChanged,
            user.Id.ToString("D"),
            request.Actor,
            request.OperationKey,
            "staff_account_deleted",
            now);
        context.Users.Remove(user);
        await context.SaveChangesAsync(cancellationToken);
        await InvalidateChangedSignatoriesAsync(now, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        accountReads.Evict(user.Id);
        return new(
            user.Id,
            CredentialsCleared: true,
            WasReplay: false);
    }

    private async Task InvalidateChangedSignatoriesAsync(
        DateTimeOffset nowUtc, CancellationToken cancellationToken)
    {
        // The profile writes above are saved inside the still-open transaction,
        // so the ordinary eligible-profile query sees exactly the new tuple.
        await EfCaseReportGenerationStore.MarkChangedSignatoriesStaleAsync(
            context, nowUtc, cancellationToken);
        await context.SaveChangesAsync(cancellationToken);
    }

    private async Task<StaffAccountSummary> CreateUserCoreAsync(
        ActionActor actor,
        string userName,
        string temporaryPassword,
        StaffRole role,
        string eventKind,
        string operationKey,
        CancellationToken cancellationToken)
    {
        var normalizedUserName = NormalizeUserName(userName);
        {
            var normalizedRoleName = RoleName(role).ToUpperInvariant();
            if (!await context.Roles.AnyAsync(
                    item => item.NormalizedName == normalizedRoleName,
                    cancellationToken))
            {
                throw new InvalidOperationException(
                    "The required staff role has not been initialized.");
            }
        }

        var user = new PegasusIdentityUser
        {
            Id = Guid.NewGuid(),
            UserName = userName,
            NormalizedUserName = normalizedUserName,
            IsEnabled = true,
            MustChangePassword = true,
            LockoutEnabled = false,
            SecurityStamp = Guid.NewGuid().ToString("N"),
            ConcurrencyStamp = Guid.NewGuid().ToString("N")
        };
        ThrowIfFailed(await userManager.CreateAsync(user, temporaryPassword));
        ThrowIfFailed(await userManager.AddToRoleAsync(user, RoleName(role)));

        AddHistory(
            actor,
            user.Id,
            eventKind,
            operationKey,
            beforeJson: null,
            Snapshot(user, role),
            timeProvider.GetUtcNow());
        return EfStaffAccountQueries.Summary(user, role);
    }

    private Task<ActionHistoryEntity?> FindOperationAsync(
        string operationKey,
        CancellationToken cancellationToken) =>
        context.ActionHistory.SingleOrDefaultAsync(
            item => item.AggregateType == "staff_account"
                && item.CorrelationId == operationKey,
            cancellationToken);

    private async Task<PegasusIdentityUser> FindUserAsync(
        Guid staffId,
        CancellationToken cancellationToken) =>
        await context.Users.SingleOrDefaultAsync(item => item.Id == staffId, cancellationToken)
            ?? throw new StaffAccountAdministrationException(
                StaffAccountAdministrationError.StaffAccountNotFound);

    private async Task<int> CountEnabledAdministratorsAsync(
        CancellationToken cancellationToken)
    {
        var administratorRoleName = StaffRoleNames.Administrator.ToUpperInvariant();
        return await (
            from user in context.Users
            join userRole in context.UserRoles on user.Id equals userRole.UserId
            join role in context.Roles on userRole.RoleId equals role.Id
            where user.IsEnabled && role.NormalizedName == administratorRoleName
            select user.Id)
            .Distinct()
            .CountAsync(cancellationToken);
    }

    /// <summary>
    /// Whether the account is the assigned or Sign-off Engineer on a case that is still
    /// open. Those cases are reassigned before the account can go; a closed case keeps
    /// the id in its history and nothing resolves it again.
    /// </summary>
    private async Task<bool> IsEngineerOnOpenCasesAsync(Guid staffId, CancellationToken cancellationToken)
    {
        var closedStates = Enum.GetValues<CaseLifecycleState>()
            .Where(CaseLifecycleRules.IsClosed)
            .Select(state => state.ToString())
            .ToArray();
        return await context.CaseWorkflows.AsNoTracking().AnyAsync(
            item => (item.AssignedEngineerId == staffId || item.SignOffEngineerId == staffId)
                && item.ArchivedAtUtc == null
                && !closedStates.Contains(item.State),
            cancellationToken);
    }

    /// <summary>
    /// The rows that key on the account by foreign key or by id: the Principal API credential
    /// and its Glass's sessions are the account's own and go with it; a task it was
    /// assigned is left unassigned; its notifications have nobody to read them.
    /// </summary>
    private async Task RemoveDependentsAsync(Guid staffId, CancellationToken cancellationToken)
    {
        context.Set<UserExternalCredentialEntity>().RemoveRange(
            await context.Set<UserExternalCredentialEntity>()
                .Where(item => item.UserId == staffId)
                .ToListAsync(cancellationToken));
        context.Set<GlassRepairEstimateSessionEntity>().RemoveRange(
            await context.Set<GlassRepairEstimateSessionEntity>()
                .Where(item => item.UserId == staffId)
                .ToListAsync(cancellationToken));
        context.Set<StaffNotificationEntity>().RemoveRange(
            await context.Set<StaffNotificationEntity>()
                .Where(item => item.StaffId == staffId)
                .ToListAsync(cancellationToken));
        foreach (var task in await context.CaseTasks
                     .Where(item => item.AssigneeId == staffId)
                     .ToListAsync(cancellationToken))
        {
            task.AssigneeId = null;
        }
    }

    private static void EnsureReplay(
        ActionHistoryEntity replay,
        Guid staffId,
        string eventKind,
        string? reason)
    {
        if (replay.AggregateId != staffId.ToString("D")
            || replay.EventKind != eventKind
            || !string.Equals(replay.Reason, reason, StringComparison.Ordinal))
        {
            throw OperationConflict();
        }
    }

    private static string GenerateTemporaryPassword() =>
        Convert.ToBase64String(RandomNumberGenerator.GetBytes(24))
            .Replace('+', 'A')
            .Replace('/', 'b');

    private async Task<StaffRole> GetRoleAsync(PegasusIdentityUser user)
    {
        var roleNames = await userManager.GetRolesAsync(user);
        return roleNames.Count == 1
            ? EfStaffAccountQueries.ParseRole(roleNames.Single())
            : throw new StaffAccountAdministrationException(
                StaffAccountAdministrationError.InvalidAccount);
    }

    private static void ApplySignOffSettings(
        PegasusIdentityUser user,
        UpdateStaffAccountSettingsRequest request,
        PegasusIdentityUser? previousDefault)
    {
        if (request.IsDefaultSignOffEngineer
            && !SignOffEngineerEligibility.IsEligible(
                user.IsEnabled,
                request.IsSignOffEngineer,
                request.Signature ?? user.SignOffSignature))
        {
            throw new StaffAccountAdministrationException(
                StaffAccountAdministrationError.IneligibleSignOffEngineer);
        }

        user.IsSignOffEngineer = request.IsSignOffEngineer;
        user.SignOffPrintedName = request.IsSignOffEngineer ? request.PrintedName : null;
        user.SignOffQualifications = request.IsSignOffEngineer ? request.Qualifications : null;
        if (request.Signature is not null)
        {
            user.SignOffSignature = request.Signature;
            user.SignOffSignatureDigest = SignatureDigest(request.Signature);
        }

        if (!request.IsSignOffEngineer)
        {
            user.SignOffSignature = null;
            user.SignOffSignatureDigest = null;
        }

        if (request.IsDefaultSignOffEngineer
            && previousDefault is not null
            && previousDefault.Id != user.Id)
        {
            previousDefault.IsDefaultSignOffEngineer = false;
        }

        user.IsDefaultSignOffEngineer = request.IsDefaultSignOffEngineer;
    }

    private void AddHistory(
        ActionActor actor,
        Guid staffId,
        string eventKind,
        string operationKey,
        string? beforeJson,
        string afterJson,
        DateTimeOffset occurredAtUtc,
        string? reason = null)
    {
        context.ActionHistory.Add(new ActionHistoryEntity
        {
            Id = Guid.NewGuid(),
            AggregateType = "staff_account",
            AggregateId = staffId.ToString("D"),
            EventKind = eventKind,
            ActorKind = actor.Kind.ToString(),
            ActorSubjectId = actor.SubjectId,
            ActorRolesJson = JsonSerializer.Serialize(
                actor.Roles.OrderBy(role => role).Select(RoleName)),
            OccurredAtUtc = occurredAtUtc,
            Outcome = "succeeded",
            CorrelationId = operationKey,
            Reason = reason,
            BeforeJson = beforeJson,
            AfterJson = afterJson
        });
    }

    /// <summary>
    /// Records a security event about a staff account. <paramref name="subjectId"/>
    /// is the account the change landed on; <paramref name="actor"/> is the
    /// operator who made it, so the Action logs view names a person rather than
    /// reading the target back as the actor.
    /// </summary>
    private void AddSecurityEvent(
        SecurityEventType type,
        string subjectId,
        ActionActor actor,
        string correlationId,
        string reasonCode,
        DateTimeOffset occurredAtUtc)
    {
        context.SecurityEvents.Add(new SecurityEventEntity
        {
            Id = Guid.NewGuid(),
            Type = type.ToString(),
            Outcome = SecurityEventOutcome.Succeeded.ToString(),
            SubjectId = subjectId,
            OccurredAtUtc = occurredAtUtc,
            CorrelationId = correlationId,
            ReasonCode = reasonCode,
            ActorKind = actor.Kind.ToString(),
            ActorSubjectId = actor.SubjectId
        });
    }

    private static string Snapshot(
        PegasusIdentityUser user,
        StaffRole role) =>
        JsonSerializer.Serialize(new
        {
            user.Id,
            user.UserName,
            user.IsEnabled,
            user.MustChangePassword,
            Role = RoleName(role),
            user.IsSignOffEngineer,
            user.SignOffPrintedName,
            user.SignOffQualifications,
            user.SignOffSignatureDigest,
            user.IsDefaultSignOffEngineer
        });

    private static bool RecordedSettingsEqual(
        string? afterJson,
        UpdateStaffAccountSettingsRequest request)
    {
        if (afterJson is null)
        {
            return false;
        }

        using var document = JsonDocument.Parse(afterJson);
        var root = document.RootElement;
        if (!root.TryGetProperty("Role", out var roleElement)
            || roleElement.ValueKind != JsonValueKind.String
            || EfStaffAccountQueries.ParseRole(roleElement.GetString() ?? string.Empty) != request.Role
            || !root.TryGetProperty("IsSignOffEngineer", out var signOff)
            || signOff.GetBoolean() != request.IsSignOffEngineer
            || !JsonTextEquals(root, "SignOffPrintedName", request.IsSignOffEngineer ? request.PrintedName : null)
            || !JsonTextEquals(root, "SignOffQualifications", request.IsSignOffEngineer ? request.Qualifications : null)
            || !root.TryGetProperty("IsDefaultSignOffEngineer", out var defaultSignOff)
            || defaultSignOff.GetBoolean() != request.IsDefaultSignOffEngineer)
        {
            return false;
        }

        return request.Signature is null
            || JsonTextEquals(
                root,
                "SignOffSignatureDigest",
                SignatureDigest(request.Signature));
    }

    private static bool JsonTextEquals(
        JsonElement root,
        string propertyName,
        string? expected)
    {
        if (!root.TryGetProperty(propertyName, out var property))
        {
            return false;
        }

        var actual = property.ValueKind == JsonValueKind.Null
            ? null
            : property.GetString();
        return string.Equals(actual, expected, StringComparison.Ordinal);
    }

    private static string SignatureDigest(byte[] signature) =>
        Convert.ToHexStringLower(SHA256.HashData(signature));

    private string NormalizeUserName(string userName) =>
        userManager.NormalizeName(userName)
            ?? throw new StaffAccountAdministrationException(
                StaffAccountAdministrationError.InvalidAccount);

    private static StaffAccountAdministrationException OperationConflict() =>
        new(StaffAccountAdministrationError.OperationConflict);

    private static void RequireExpectedVersion(PegasusIdentityUser user, long expectedVersion)
    {
        if (user.Version != expectedVersion)
        {
            throw new StaffAccountAdministrationException(
                StaffAccountAdministrationError.StaleVersion);
        }
    }

    /// <summary>
    /// A change another Administrator got to first (an EF concurrency conflict,
    /// or this transaction chosen as a deadlock victim) is a stale version and
    /// asks for a reload; a duplicate key is a reused operation key.
    /// </summary>
    internal static StaffAccountAdministrationError? ConcurrencyError(Exception exception)
    {
        for (var current = exception; current is not null; current = current.InnerException)
        {
            switch (current)
            {
                case DbUpdateConcurrencyException:
                case SqlException { Number: 1205 }:
                    return StaffAccountAdministrationError.StaleVersion;
                case SqlException { Number: 2601 or 2627 }:
                    return StaffAccountAdministrationError.OperationConflict;
            }
        }

        return null;
    }

    private static async Task<T> RunMappedAsync<T>(Func<Task<T>> operation)
    {
        try
        {
            return await operation();
        }
        catch (Exception exception) when (ConcurrencyError(exception) is not null)
        {
            throw new StaffAccountAdministrationException(ConcurrencyError(exception)!.Value);
        }
    }

    private static string RoleName(StaffRole role) => role switch
    {
        StaffRole.Administrator => StaffRoleNames.Administrator,
        StaffRole.Engineer => StaffRoleNames.Engineer,
        StaffRole.User => StaffRoleNames.User,
        _ => throw new ArgumentOutOfRangeException(nameof(role))
    };

    private static readonly string ConcurrencyFailureCode = new IdentityErrorDescriber().ConcurrencyFailure().Code;

    private static void ThrowIfFailed(IdentityResult result)
    {
        if (!result.Succeeded)
        {
            // Identity reports a concurrent change as a failed result, not an exception.
            throw new StaffAccountAdministrationException(
                result.Errors.Any(error => error.Code == ConcurrencyFailureCode)
                    ? StaffAccountAdministrationError.StaleVersion
                    : StaffAccountAdministrationError.InvalidAccount);
        }
    }
}
