using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Pegasus.Core.Actors;
using Pegasus.Core.Identity;
using Pegasus.Core.Workflow;
using Pegasus.Infrastructure.Persistence;

namespace Pegasus.IntegrationTests;

[Trait("Category", "SqlServer")]
public sealed class StaffAccountAdministrationPersistenceTests
{
    private static readonly byte[] ReplacementSignature = [0x89, 0x50, 0x4e, 0x47, 0x0d, 0x0a, 0x1a, 0x0a, 0x01];

    [Fact]
    public async Task ActorDisplayNamesResolveManyStaffIdsInOneSqlCommand()
    {
        var commandCounter = new SqlStatementCounter();
        await using var database = await LocalDbTestDatabase.CreateAsync(
            configureDatabase: options => options.AddInterceptors(commandCounter),
            configureServices: IdentityPersistenceTestServices.Configure);
        await using var scope = database.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var userManager = services.GetRequiredService<UserManager<PegasusIdentityUser>>();
        var enabled = await CreateStaffAccountAsync(
            userManager, "actor-display-enabled", StaffRole.Administrator);
        var disabled = await CreateStaffAccountAsync(
            userManager, "actor-display-disabled", StaffRole.Engineer);
        disabled.IsEnabled = false;
        Assert.True((await userManager.UpdateAsync(disabled)).Succeeded);
        var missingId = Guid.NewGuid();

        commandCounter.Reset();
        var names = await ActorDisplayNames.ResolveStaffNamesAsync(
            services.GetRequiredService<IStaffAccountQueries>(),
            [enabled.Id, disabled.Id, enabled.Id, missingId, Guid.Empty],
            default);

        Assert.Equal(1, commandCounter.Count);
        // A name lookup never reads the password hash, the security stamps or
        // the sign-off signature bytes of the accounts it resolves.
        var statement = Assert.Single(commandCounter.Statements);
        Assert.DoesNotContain("[PasswordHash]", statement, StringComparison.Ordinal);
        Assert.DoesNotContain("[SecurityStamp]", statement, StringComparison.Ordinal);
        Assert.DoesNotContain("[ConcurrencyStamp]", statement, StringComparison.Ordinal);
        Assert.Contains("DATALENGTH(", statement, StringComparison.Ordinal);
        AssertSignatureReadOnlyAsItsLength(statement);
        Assert.Equal("actor-display-enabled", names[enabled.Id]);
        Assert.Equal("actor-display-disabled", names[disabled.Id]);
        Assert.False(names.ContainsKey(missingId));
        Assert.Equal(
            ActorDisplayNames.FormerStaff,
            ActorDisplayNames.Resolve(ActorKind.Staff, missingId.ToString("D"), names));

        // The names that were found are kept, so a repeat call sends nothing.
        var queries = services.GetRequiredService<IStaffAccountQueries>();
        commandCounter.Reset();
        var repeated = await ActorDisplayNames.ResolveStaffNamesAsync(
            queries, [enabled.Id, disabled.Id], default);
        Assert.Equal(0, commandCounter.Count);
        Assert.Equal("actor-display-enabled", repeated[enabled.Id]);
        Assert.Equal("actor-display-disabled", repeated[disabled.Id]);

        // Deleting an account evicts its name; the other stays kept.
        var version = (await queries.GetAsync(disabled.Id, default))!.Version;
        await services.GetRequiredService<IDeleteStaffAccountStore>().DeleteAsync(
            new(ActionActor.Staff(enabled.Id, [StaffRole.Administrator]), disabled.Id, null, "actor-display-delete", version),
            default);
        var afterDelete = await ActorDisplayNames.ResolveStaffNamesAsync(
            queries, [enabled.Id, disabled.Id], default);
        Assert.Equal("actor-display-enabled", afterDelete[enabled.Id]);
        Assert.Equal(
            ActorDisplayNames.FormerStaff,
            ActorDisplayNames.Resolve(ActorKind.Staff, disabled.Id.ToString("D"), afterDelete));
    }

    /// <summary>
    /// The list, the single-account read and the batch read build the same
    /// summary: enabled state, role, version and the sign-off facts, with "has
    /// a signature" worked out in SQL from the stored length (an empty
    /// signature is none).
    /// </summary>
    [Fact]
    public async Task EveryAccountReadCarriesTheSameSummaryWithoutTheSignatureBytes()
    {
        var counter = new SqlStatementCounter();
        await using var database = await LocalDbTestDatabase.CreateAsync(
            configureDatabase: options => options.AddInterceptors(counter),
            configureServices: IdentityPersistenceTestServices.Configure);
        await using var scope = database.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var userManager = services.GetRequiredService<UserManager<PegasusIdentityUser>>();
        var signed = await CreateSignOffAccountAsync(
            userManager, "summary-signed", enabled: true, signed: true, StaffRole.Engineer);
        var unsigned = await CreateSignOffAccountAsync(
            userManager, "summary-unsigned", enabled: false, signed: false, StaffRole.User);
        var plain = await CreateStaffAccountAsync(userManager, "summary-plain", StaffRole.Administrator);
        var queries = services.GetRequiredService<IStaffAccountQueries>();

        counter.Reset();
        var slice = await queries.ListAsync(0, 10, default);
        var listStatements = counter.Statements;
        var many = await queries.GetManyAsync([signed.Id, unsigned.Id, plain.Id], default);

        Assert.Equal(3, slice.Accounts.Count);
        foreach (var listed in slice.Accounts)
        {
            counter.Reset();
            var single = Assert.IsType<StaffAccountSummary>(await queries.GetAsync(listed.Id, default));
            // The single-account read carries neither the password hash nor
            // the signature bytes, and reads the role in the same statement.
            var singleStatements = counter.Statements;
            Assert.All(singleStatements, statement =>
            {
                Assert.DoesNotContain("[PasswordHash]", statement, StringComparison.Ordinal);
                Assert.DoesNotContain("[SecurityStamp]", statement, StringComparison.Ordinal);
                AssertSignatureReadOnlyAsItsLength(statement);
            });
            Assert.Contains("DATALENGTH(", Assert.Single(singleStatements), StringComparison.Ordinal);
            Assert.Equal(single, listed);
            Assert.Equal(single, Assert.Single(many, item => item.Id == listed.Id));
        }

        var signedSummary = Assert.Single(slice.Accounts, item => item.Id == signed.Id);
        Assert.True(signedSummary.SignOff.HasSignature);
        Assert.True(signedSummary.SignOff.IsSignOffEngineer);
        Assert.Equal(StaffRole.Engineer, signedSummary.Role);
        Assert.False(Assert.Single(slice.Accounts, item => item.Id == unsigned.Id).SignOff.HasSignature);
        Assert.False(Assert.Single(slice.Accounts, item => item.Id == unsigned.Id).IsEnabled);
        Assert.False(Assert.Single(slice.Accounts, item => item.Id == plain.Id).SignOff.HasSignature);
        Assert.All(listStatements, statement =>
        {
            Assert.DoesNotContain("[PasswordHash]", statement, StringComparison.Ordinal);
            Assert.DoesNotContain("[SecurityStamp]", statement, StringComparison.Ordinal);
            AssertSignatureReadOnlyAsItsLength(statement);
        });
        // The list is the users and then their roles.
        Assert.Equal(2, listStatements.Count);
    }

    [Fact]
    public async Task BatchStaffReadKeepsTheExactlyOneRoleInvariant()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync(
            configureServices: IdentityPersistenceTestServices.Configure);
        await using var scope = database.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var userManager = services.GetRequiredService<UserManager<PegasusIdentityUser>>();
        var single = await CreateStaffAccountAsync(
            userManager, "batch-single-role", StaffRole.Engineer);
        // The unique index on AspNetUserRoles.UserId makes a second role
        // impossible; the reachable breach is an account with no role row.
        var roleless = new PegasusIdentityUser { Id = Guid.NewGuid(), UserName = "batch-no-role" };
        Assert.True((await userManager.CreateAsync(roleless, "Password-1")).Succeeded);
        var queries = services.GetRequiredService<IStaffAccountQueries>();

        var one = Assert.Single(await queries.GetManyAsync([single.Id], default));
        Assert.Equal(StaffRole.Engineer, one.Role);
        await Assert.ThrowsAsync<InvalidOperationException>(() => queries.GetAsync(roleless.Id, default));
        await Assert.ThrowsAsync<InvalidOperationException>(() => queries.GetManyAsync([single.Id, roleless.Id], default));
    }

    [Fact]
    public async Task StaffAccountQueryProjectsOneRoleAndItsVersion()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync(
            configureServices: IdentityPersistenceTestServices.Configure);
        await using var scope = database.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var userManager = services.GetRequiredService<UserManager<PegasusIdentityUser>>();
        var user = new PegasusIdentityUser { Id = Guid.NewGuid(), UserName = "single-role" };

        Assert.True((await userManager.CreateAsync(user, "Password-1")).Succeeded);
        Assert.True((await userManager.AddToRoleAsync(user, StaffRoleNames.Engineer)).Succeeded);

        var account = await services.GetRequiredService<IStaffAccountQueries>().GetAsync(user.Id, default);

        Assert.NotNull(account);
        Assert.Equal(StaffRole.Engineer, account!.Role);
        Assert.Equal(0, account.Version);
    }

    [Fact]
    public async Task SignOffChoicesExcludeDisabledAndUnsignedAccounts()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync(
            configureServices: IdentityPersistenceTestServices.Configure);
        await using var scope = database.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var userManager = services.GetRequiredService<UserManager<PegasusIdentityUser>>();
        var valid = await CreateSignOffAccountAsync(
            userManager, "valid-sign-off", enabled: true, signed: true, StaffRole.User);
        _ = await CreateSignOffAccountAsync(userManager, "disabled-sign-off", enabled: false, signed: true);
        _ = await CreateSignOffAccountAsync(userManager, "unsigned-sign-off", enabled: true, signed: false);

        var choices = await services.GetRequiredService<IStaffAccountQueries>()
            .ListSignOffEngineersAsync(default);

        Assert.Equal(valid.Id, Assert.Single(choices).StaffId);

        var queries = services.GetRequiredService<IStaffAccountQueries>();
        var signature = await queries.GetSignOffSignatureAsync(valid.Id, default);
        Assert.Equal([0x89, 0x50, 0x4e, 0x47], signature?.Content);
        Assert.Equal(SignOffSignaturePolicy.MediaType, signature?.ContentType);
        foreach (var name in new[] { "disabled-sign-off", "unsigned-sign-off" })
        {
            var other = await userManager.FindByNameAsync(name);
            Assert.Null(await queries.GetSignOffSignatureAsync(other!.Id, default));
        }
    }

    /// <summary>
    /// The sign-off list and each signature are kept (#1950); a settings save
    /// that moves the default evicts the list for both accounts it changes, and
    /// disabling an account evicts its signature.
    /// </summary>
    [Fact]
    public async Task SignOffReadsAreKeptUntilAnAccountWriteEvictsThem()
    {
        var counter = new SqlStatementCounter();
        await using var database = await LocalDbTestDatabase.CreateAsync(
            configureDatabase: options => options.AddInterceptors(counter),
            configureServices: IdentityPersistenceTestServices.Configure);
        await using var scope = database.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var userManager = services.GetRequiredService<UserManager<PegasusIdentityUser>>();
        var administrator = await CreateStaffAccountAsync(
            userManager, "kept-sign-off-administrator", StaffRole.Administrator);
        var engineerA = await CreateSignOffAccountAsync(
            userManager, "kept-sign-off-a", enabled: true, signed: true);
        engineerA.IsDefaultSignOffEngineer = true;
        Assert.True((await userManager.UpdateAsync(engineerA)).Succeeded);
        var engineerB = await CreateSignOffAccountAsync(
            userManager, "kept-sign-off-b", enabled: true, signed: true);
        var queries = services.GetRequiredService<IStaffAccountQueries>();
        var versionB = (await queries.GetAsync(engineerB.Id, default))!.Version;

        counter.Reset();
        var cold = await queries.ListSignOffEngineersAsync(default);
        Assert.All(counter.Statements, AssertSignatureReadOnlyAsItsLength);
        var signatureA = await queries.GetSignOffSignatureAsync(engineerA.Id, default);
        Assert.Equal(2, cold.Count);
        Assert.True(Assert.Single(cold, item => item.StaffId == engineerA.Id).IsDefault);

        counter.Reset();
        Assert.Equal(cold, await queries.ListSignOffEngineersAsync(default));
        Assert.Same(signatureA, await queries.GetSignOffSignatureAsync(engineerA.Id, default));
        Assert.Equal(0, counter.Count);

        // B becomes the default under a new name and signature; A stops being it.
        var actor = ActionActor.Staff(administrator.Id, [StaffRole.Administrator]);
        var updated = await services.GetRequiredService<IUpdateStaffAccountSettingsStore>().UpdateAsync(
            new(
                actor,
                engineerB.Id,
                StaffRole.Engineer,
                IsSignOffEngineer: true,
                PrintedName: "Kept Sign-off B Renamed",
                Qualifications: null,
                Signature: ReplacementSignature,
                IsDefaultSignOffEngineer: true,
                OperationKey: "kept-sign-off-settings",
                ExpectedVersion: versionB),
            default);
        var afterSave = await queries.ListSignOffEngineersAsync(default);
        var listedB = Assert.Single(afterSave, item => item.StaffId == engineerB.Id);
        Assert.Equal("Kept Sign-off B Renamed", listedB.PrintedName);
        Assert.True(listedB.IsDefault);
        Assert.False(Assert.Single(afterSave, item => item.StaffId == engineerA.Id).IsDefault);
        Assert.Equal(ReplacementSignature, (await queries.GetSignOffSignatureAsync(engineerB.Id, default))?.Content);

        await services.GetRequiredService<IDisableStaffAccountStore>().DisableAsync(
            new(actor, engineerB.Id, null, "kept-sign-off-disable", updated.Account.Version),
            default);
        Assert.DoesNotContain(
            await queries.ListSignOffEngineersAsync(default),
            item => item.StaffId == engineerB.Id);
        Assert.Null(await queries.GetSignOffSignatureAsync(engineerB.Id, default));
    }

    [Fact]
    public async Task EveryEnabledStaffRoleIsEligibleForEngineerAssignment()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync(
            configureServices: IdentityPersistenceTestServices.Configure);
        await using var scope = database.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var userManager = services.GetRequiredService<UserManager<PegasusIdentityUser>>();
        var administrator = await CreateStaffAccountAsync(
            userManager, "administrator-engineer-choice", StaffRole.Administrator);
        var engineer = await CreateStaffAccountAsync(
            userManager, "engineer-choice", StaffRole.Engineer);
        var user = await CreateStaffAccountAsync(userManager, "user-choice", StaffRole.User);

        var actor = ActionActor.Staff(Guid.NewGuid(), [StaffRole.User]);
        var choices = await services.GetRequiredService<ICaseEngineerChoices>().GetAsync(actor, default);
        await using var eligibilityContext = await database.CreateContextAsync();
        var administratorEligibility = await EfCaseEngineerEligibility.ReadAsync(
            eligibilityContext, administrator.Id, default);

        Assert.Equal([administrator.Id, engineer.Id, user.Id], choices.Select(choice => choice.StaffId));
        Assert.True(administratorEligibility.AccountExists);
        Assert.True(administratorEligibility.IsEnabled);
    }

    [Fact]
    public async Task DeleteRefusesAnEngineerOnOpenCasesThenRemovesTheRowAndItsDependents()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync(
            configureServices: IdentityPersistenceTestServices.Configure);
        await using var scope = database.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var userManager = services.GetRequiredService<UserManager<PegasusIdentityUser>>();
        var administrator = await CreateStaffAccountAsync(
            userManager, "delete-administrator", StaffRole.Administrator);
        var engineer = await CreateStaffAccountAsync(userManager, "delete-engineer", StaffRole.Engineer);
        var actor = ActionActor.Staff(administrator.Id, [StaffRole.Administrator]);
        var context = services.GetRequiredService<PegasusDbContext>();
        var caseId = await SeedCaseAsync(context, "DEL-1", engineer.Id);
        context.Set<StaffNotificationEntity>().Add(new StaffNotificationEntity
        {
            Id = Guid.NewGuid(),
            StaffId = engineer.Id,
            CaseId = caseId,
            Reference = "DEL-1",
            Cause = nameof(Pegasus.Core.Notifications.StaffNotificationCause.CaseAssigned),
            Route = "/Cases/" + caseId.ToString("D"),
            RaisedAtUtc = DateTimeOffset.UtcNow
        });
        await context.SaveChangesAsync();
        var version = (await context.Users.AsNoTracking().SingleAsync(item => item.Id == engineer.Id)).Version;
        var delete = services.GetRequiredService<IDeleteStaffAccount>();

        // Open case: refused, and the account is still there.
        var refused = await Assert.ThrowsAsync<StaffAccountAdministrationException>(() =>
            delete.ExecuteAsync(new(actor, engineer.Id, null, "delete-open", version), default));
        Assert.Equal(StaffAccountAdministrationError.AssignedToOpenCases, refused.Error);
        Assert.NotNull(await context.Users.AsNoTracking().SingleOrDefaultAsync(item => item.Id == engineer.Id));

        var workflow = await context.CaseWorkflows.SingleAsync(item => item.CaseId == caseId);
        workflow.State = nameof(CaseLifecycleState.ReportSent);
        await context.SaveChangesAsync();

        var result = await delete.ExecuteAsync(
            new(actor, engineer.Id, null, "delete-closed", version), default);

        Assert.False(result.WasReplay);
        Assert.Null(await context.Users.AsNoTracking().SingleOrDefaultAsync(item => item.Id == engineer.Id));
        Assert.Empty(await context.UserRoles.AsNoTracking().Where(item => item.UserId == engineer.Id).ToListAsync());
        Assert.Empty(await context.Set<StaffNotificationEntity>().AsNoTracking()
            .Where(item => item.StaffId == engineer.Id).ToListAsync());
        var closed = await context.CaseWorkflows.AsNoTracking().SingleAsync(item => item.CaseId == caseId);
        Assert.Equal(engineer.Id, closed.AssignedEngineerId);
        Assert.Single(await context.ActionHistory.AsNoTracking()
            .Where(item => item.AggregateId == engineer.Id.ToString("D") && item.EventKind == "staff_account_deleted")
            .ToListAsync());

        // The same operation key is the same deletion, answered without a row to act on.
        var replay = await delete.ExecuteAsync(
            new(actor, engineer.Id, null, "delete-closed", version), default);
        Assert.True(replay.WasReplay);
    }

    /// <summary>
    /// #1546: a change another Administrator got to first, however the
    /// store sees it (EF's concurrency exception, or Identity's failed result
    /// when it saves the security stamp), is refused as a stale version and
    /// leaves the newer row as it was; it is not a 500 or "not accepted".
    /// </summary>
    [Theory]
    [InlineData("disable")]
    [InlineData("update")]
    [InlineData("enable")]
    [InlineData("force-logout")]
    [InlineData("reset-password")]
    [InlineData("delete")]
    public async Task AConcurrentChangeIsRefusedAsAStaleVersionAndLeavesTheNewerRow(string act)
    {
        var conflict = new ConcurrentChangeInterceptor();
        await using var database = await LocalDbTestDatabase.CreateAsync(
            configureServices: IdentityPersistenceTestServices.Configure,
            configureDatabase: options => options.AddInterceptors(conflict));
        await using var scope = database.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var userManager = services.GetRequiredService<UserManager<PegasusIdentityUser>>();
        var administrator = await CreateStaffAccountAsync(userManager, "stale-administrator", StaffRole.Administrator);
        var engineer = await CreateStaffAccountAsync(userManager, "stale-engineer", StaffRole.Engineer);
        var actor = ActionActor.Staff(administrator.Id, [StaffRole.Administrator]);
        var context = services.GetRequiredService<PegasusDbContext>();
        var before = await context.Users.AsNoTracking().SingleAsync(item => item.Id == engineer.Id);
        var key = "stale-" + act;
        conflict.Armed = true;

        var refused = await Assert.ThrowsAsync<StaffAccountAdministrationException>(() => act switch
        {
            "disable" => services.GetRequiredService<IDisableStaffAccount>()
                .ExecuteAsync(new(actor, engineer.Id, null, key, before.Version), default),
            "update" => services.GetRequiredService<IUpdateStaffAccountSettings>()
                .ExecuteAsync(new(actor, engineer.Id, StaffRole.User, false, null, null, null, false, key, before.Version), default),
            "enable" => services.GetRequiredService<EnableStaffAccount>()
                .ExecuteAsync(new(actor, engineer.Id, null, key, before.Version), default),
            "force-logout" => services.GetRequiredService<IForceStaffLogout>()
                .ExecuteAsync(new(actor, engineer.Id, null, key, before.Version), default),
            "reset-password" => services.GetRequiredService<IResetStaffPassword>()
                .ExecuteAsync(new(actor, engineer.Id, null, key, before.Version), default),
            _ => services.GetRequiredService<IDeleteStaffAccount>()
                .ExecuteAsync(new(actor, engineer.Id, null, key, before.Version), default)
        });

        Assert.Equal(StaffAccountAdministrationError.StaleVersion, refused.Error);
        conflict.Armed = false;
        var after = await context.Users.AsNoTracking().SingleAsync(item => item.Id == engineer.Id);
        Assert.Equal(before.Version, after.Version);
        Assert.Equal(before.IsEnabled, after.IsEnabled);
        Assert.Equal(before.PasswordHash, after.PasswordHash);
        Assert.Empty(await context.ActionHistory.AsNoTracking()
            .Where(item => item.AggregateId == engineer.Id.ToString("D") && item.EventKind.StartsWith("staff_"))
            .ToListAsync());
    }

    /// <summary>A concurrency exception, wrapped or not, is a stale version; any other fault maps to nothing.</summary>
    [Fact]
    public void ConcurrencyErrorsMapToTheStaleVersionAndNothingElse()
    {
        Assert.Equal(
            StaffAccountAdministrationError.StaleVersion,
            EfStaffAccountAdministration.ConcurrencyError(new DbUpdateConcurrencyException("x")));
        Assert.Equal(
            StaffAccountAdministrationError.StaleVersion,
            EfStaffAccountAdministration.ConcurrencyError(
                new InvalidOperationException("outer", new DbUpdateConcurrencyException("x"))));
        Assert.Null(EfStaffAccountAdministration.ConcurrencyError(new InvalidOperationException("other")));
    }

    private sealed class ConcurrentChangeInterceptor : SaveChangesInterceptor
    {
        public volatile bool Armed;

        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData,
            InterceptionResult<int> result,
            CancellationToken cancellationToken = default) =>
            Armed
                ? throw new DbUpdateConcurrencyException("Another Administrator changed the account first.")
                : base.SavingChangesAsync(eventData, result, cancellationToken);
    }

    /// <summary>
    /// The signature column appears only as its length, never as bytes.
    /// Asserting <c>DATALENGTH</c> alone would pass a query that read both.
    /// </summary>
    private static void AssertSignatureReadOnlyAsItsLength(string statement) =>
        Assert.DoesNotContain(
            "[SignOffSignature]",
            statement.Replace("DATALENGTH([a].[SignOffSignature])", string.Empty, StringComparison.Ordinal),
            StringComparison.Ordinal);

    private static async Task<Guid> SeedCaseAsync(PegasusDbContext context, string reference, Guid engineerId)
    {
        var occurredAtUtc = DateTimeOffset.UtcNow;
        var organizationId = Guid.NewGuid();
        var lineageId = Guid.NewGuid();
        var principalId = Guid.NewGuid();
        var receiptId = Guid.NewGuid();
        var caseId = Guid.NewGuid();
        context.AddRange(
            new OrganizationEntity { Role = "principal", Id = organizationId, Name = "Staff delete test " + reference, Version = 0 },
            new PrincipalSequenceLineageEntity { Id = lineageId, CreatedAtUtc = occurredAtUtc },
            new PrincipalEntity
            {
                Id = principalId,
                OrganizationId = organizationId,
                SequenceLineageId = lineageId,
                Code = reference,
                IsActive = true,
                Version = 0
            },
            new IntakeReceiptEntity
            {
                Id = receiptId,
                SourceFileName = "delete-origin.pdf",
                MediaType = "application/pdf",
                SourceLength = 1,
                SourceHash = new string('0', 64),
                SourceChannel = "manual_upload",
                ExternalReceiptToken = "delete:" + receiptId.ToString("N"),
                ReceivedAtUtc = occurredAtUtc,
                ProcessedAtUtc = occurredAtUtc,
                SourceReaderKey = "delete-test",
                SourceReaderVersion = "1",
                Version = 0,
                Decision = "case_created",
                DecisionReason = "Staff delete test",
                EvidenceJson = "[]",
                FieldsJson = "[]",
                OcrCandidatesJson = "[]"
            },
            new CaseEntity
            {
                Id = caseId,
                PrincipalId = principalId,
                SequenceLineageId = lineageId,
                Year = 2031,
                Sequence = 1,
                Reference = reference,
                Type = "inspection",
                InitialState = "NotReady",
                CustodyState = "confirmed",
                OriginIntakeReceiptId = receiptId,
                CreatedAtUtc = occurredAtUtc,
                Version = 1,
                ConcurrencyToken = Guid.NewGuid()
            },
            new CaseWorkflowEntity
            {
                CaseId = caseId,
                State = nameof(CaseLifecycleState.Review),
                AssignedEngineerId = engineerId,
                Version = 1,
                ConcurrencyToken = Guid.NewGuid()
            });
        await context.SaveChangesAsync();
        return caseId;
    }

    private static async Task<PegasusIdentityUser> CreateSignOffAccountAsync(
        UserManager<PegasusIdentityUser> userManager,
        string userName,
        bool enabled,
        bool signed,
        StaffRole role = StaffRole.Engineer)
    {
        var user = new PegasusIdentityUser
        {
            Id = Guid.NewGuid(),
            UserName = userName,
            IsEnabled = enabled,
            IsSignOffEngineer = true,
            SignOffPrintedName = userName,
            SignOffSignature = signed ? [0x89, 0x50, 0x4e, 0x47] : null
        };
        Assert.True((await userManager.CreateAsync(user, "Password-1")).Succeeded);
        Assert.True((await userManager.AddToRoleAsync(user, role.ToString())).Succeeded);
        return user;
    }

    private static async Task<PegasusIdentityUser> CreateStaffAccountAsync(
        UserManager<PegasusIdentityUser> userManager,
        string userName,
        StaffRole role)
    {
        var user = new PegasusIdentityUser { Id = Guid.NewGuid(), UserName = userName };
        Assert.True((await userManager.CreateAsync(user, "Password-1")).Succeeded);
        Assert.True((await userManager.AddToRoleAsync(user, role.ToString())).Succeeded);
        return user;
    }
}
