using Microsoft.Extensions.DependencyInjection;
using Pegasus.Core.Cases;
using Pegasus.Core.Identity;
using Pegasus.Core.Operations;
using Pegasus.Core.Tasks;
using Pegasus.Core.Workflow;
using Pegasus.Infrastructure.Persistence;

namespace Pegasus.IntegrationTests;

/// <summary>
/// The Work Centre's Open tasks read against SQL Server (docs/product/work-centre.md): every open task with its Case and the creation the task
/// stores, the instant its <c>case_task_created</c> history records, written by
/// the real task store;
/// completed and cancelled tasks are not read; and the Work Centre's one row
/// per Case returns past a dismissal when a newer task is opened.
/// </summary>
[Trait("Category", "SqlServer")]
public sealed class OpenCaseTasksPersistenceTests
{
    private static readonly DateTimeOffset StartUtc = new(2031, 5, 6, 9, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task OpenTasksAreReadWithTheirCreationAndTheWorkCentreListsOneRowPerCase()
    {
        var time = new MutableTimeProvider(StartUtc);
        await using var database = await LocalDbTestDatabase.CreateAsync(
            configureServices: services => services.AddSingleton<TimeProvider>(time));
        var creatorId = Guid.NewGuid();
        var assigneeId = Guid.NewGuid();
        var (twoTasksCaseId, oneTaskCaseId) = await SeedAsync(database, creatorId, assigneeId);
        var creator = ActionActor.Staff(creatorId, [StaffRole.User]);
        var reader = ActionActor.Staff(Guid.NewGuid(), [StaffRole.Administrator]);
        await using var scope = database.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var tasks = new TaskWriter(services, creator);

        // The Case with two open tasks: the older one assigned, the newer one
        // not; a completed and a cancelled task beside them are not read.
        var assigned = await tasks.CreateAsync(twoTasksCaseId, 1, "Chase the payment", assigneeId, "assigned");
        time.Advance(TimeSpan.FromHours(1));
        var unassigned = await tasks.CreateAsync(twoTasksCaseId, assigned.CaseVersion, "Send the invoice", null, "unassigned");
        time.Advance(TimeSpan.FromHours(1));
        var toComplete = await tasks.CreateAsync(twoTasksCaseId, unassigned.CaseVersion, "Book the inspection", null, "to-complete");
        var completed = await tasks.CompleteAsync(toComplete, "complete");
        var toCancel = await tasks.CreateAsync(twoTasksCaseId, completed.CaseVersion, "Request the estimate", null, "to-cancel");
        var cancelled = await tasks.CancelAsync(toCancel, "cancel");
        var only = await tasks.CreateAsync(oneTaskCaseId, 1, "Call the claimant", null, "only");

        var dashboard = services.GetRequiredService<IDashboardQueries>();
        var open = await dashboard.ListOpenCaseTasksAsync(CancellationToken.None);

        Assert.Equal(
            new HashSet<Guid> { assigned.Id, unassigned.Id, only.Id },
            open.Select(task => task.TaskId).ToHashSet());
        var first = Assert.Single(open, task => task.TaskId == assigned.Id);
        Assert.Equal(twoTasksCaseId, first.CaseId);
        Assert.Equal("OPEN31001", first.Reference);
        Assert.Equal(QdosPrincipal.Code, first.Principal);
        Assert.Equal("Chase the payment", first.Description);
        Assert.Equal(assigneeId, first.AssigneeId);
        Assert.Equal(StartUtc, first.CreatedAtUtc);
        Assert.Equal(creatorId, first.CreatedByStaffId);
        Assert.Null(Assert.Single(open, task => task.TaskId == unassigned.Id).AssigneeId);
        foreach (var created in new[] { assigned, unassigned, only })
        {
            await AssertStoredCreationIsTheHistoryAsync(database, created.Id);
        }

        var rows = await OpenTasksRowsAsync(services, reader);
        Assert.Equal(2, rows.Count);
        var twoTasks = Assert.Single(rows, row => row.Id == twoTasksCaseId);
        Assert.Equal("Chase the payment", twoTasks.Reason);
        Assert.Equal(1, twoTasks.MoreCount);
        Assert.Equal(assigneeId, twoTasks.OwnerStaffId);
        Assert.Null(twoTasks.Due);
        Assert.Equal(NeedsAttentionPriority.Normal, twoTasks.Priority);
        Assert.Equal($"/Cases/{twoTasksCaseId:D}?dialog=tasks", twoTasks.Route);
        // Without an assignee, the row belongs to the staff member who created the task.
        Assert.Equal(creatorId, Assert.Single(rows, row => row.Id == oneTaskCaseId).OwnerStaffId);

        // Dismissed, the Case's row stays hidden until a task is opened after it.
        time.Advance(TimeSpan.FromMinutes(5));
        await services.GetRequiredService<IWorkCentreDismissalStore>().DismissAsync(
            twoTasksCaseId, time.GetUtcNow(), creator, CancellationToken.None);
        Assert.DoesNotContain(await OpenTasksRowsAsync(services, reader), row => row.Id == twoTasksCaseId);

        time.Advance(TimeSpan.FromMinutes(5));
        await tasks.CreateAsync(twoTasksCaseId, cancelled.CaseVersion, "Chase the repairer", null, "after-dismissal");
        var returned = Assert.Single(await OpenTasksRowsAsync(services, reader), row => row.Id == twoTasksCaseId);
        Assert.Equal("Chase the payment", returned.Reason);
        Assert.Equal(2, returned.MoreCount);
    }

    /// <summary>
    /// The Work Centre's task and query rows read the Case's vehicle as the
    /// Case's own sections read it: a make and model only the vehicle
    /// lookup recorded show; staff's value wins over the looked-up one; and a
    /// model staff emptied shows nothing, neither the looked-up one nor the
    /// instruction draft's.
    /// </summary>
    [Fact]
    public async Task TaskAndQueryRowsReadTheCasesAcceptedVehicle()
    {
        var time = new MutableTimeProvider(StartUtc);
        await using var database = await LocalDbTestDatabase.CreateAsync(
            configureServices: services => services.AddSingleton<TimeProvider>(time));
        var creatorId = Guid.NewGuid();
        var (lookedUpCaseId, staffCaseId) = await SeedAsync(database, creatorId, Guid.NewGuid());
        await using (var context = await database.CreateContextAsync())
        {
            context.Add(Snapshot(
                lookedUpCaseId,
                Field(lookedUpCaseId, CaseDataFieldNames.VehicleMake, CaseDataCodes.Fact, "FORD"),
                Field(lookedUpCaseId, CaseDataFieldNames.VehicleModel, CaseDataCodes.Fact, "FREEDOM")));
            context.Add(Snapshot(
                staffCaseId,
                Field(staffCaseId, CaseDataFieldNames.VehicleMake, CaseDataCodes.Fact, "FORD"),
                Field(staffCaseId, CaseDataFieldNames.VehicleMake, CaseDataCodes.Confirmed, "Ford Motor"),
                Field(staffCaseId, CaseDataFieldNames.VehicleModel, CaseDataCodes.Fact, "FREEDOM"),
                Field(staffCaseId, CaseDataFieldNames.VehicleModel, CaseDataCodes.Confirmed, CaseDataFieldValues.ClearedValue)));
            var staffReceiptId = (await Microsoft.EntityFrameworkCore.EntityFrameworkQueryableExtensions.SingleAsync(
                context.Cases, item => item.Id == staffCaseId)).OriginIntakeReceiptId!.Value;
            context.Add(new InstructionDraftEntity { IntakeReceiptId = staffReceiptId, VehicleModel = "DRAFT MODEL" });
            foreach (var caseId in new[] { lookedUpCaseId, staffCaseId })
            {
                var queryId = Guid.NewGuid();
                context.Add(new CaseQueryEntity
                {
                    Id = queryId,
                    CaseId = caseId,
                    Source = "Staff",
                    Channel = "Phone",
                    Details = "Claimant asked when the inspection is.",
                    RaisedAtUtc = StartUtc,
                    RaisedByKind = nameof(ActorKind.Staff),
                    RaisedBySubjectId = creatorId.ToString("D"),
                    RaisedOperationKey = $"open-tasks-query:{queryId:N}"
                });
            }
            await context.SaveChangesAsync();
        }

        await using var scope = database.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var tasks = new TaskWriter(services, ActionActor.Staff(creatorId, [StaffRole.User]));
        await tasks.CreateAsync(lookedUpCaseId, 1, "Chase the repairer", null, "looked-up-vehicle");
        await tasks.CreateAsync(staffCaseId, 1, "Call the claimant", null, "staff-vehicle");
        var dashboard = services.GetRequiredService<IDashboardQueries>();

        var openTasks = await dashboard.ListOpenCaseTasksAsync(CancellationToken.None);
        var lookedUpTask = Assert.Single(openTasks, task => task.CaseId == lookedUpCaseId);
        Assert.Equal("FORD", lookedUpTask.VehicleMake);
        Assert.Equal("FREEDOM", lookedUpTask.VehicleModel);
        var staffTask = Assert.Single(openTasks, task => task.CaseId == staffCaseId);
        Assert.Equal("Ford Motor", staffTask.VehicleMake);
        Assert.Null(staffTask.VehicleModel);

        var openQueries = await dashboard.ListOpenQueriesForAttentionAsync(CancellationToken.None);
        var lookedUpQuery = Assert.Single(openQueries, query => query.CaseId == lookedUpCaseId);
        Assert.Equal("FORD", lookedUpQuery.VehicleMake);
        Assert.Equal("FREEDOM", lookedUpQuery.VehicleModel);
        var staffQuery = Assert.Single(openQueries, query => query.CaseId == staffCaseId);
        Assert.Equal("Ford Motor", staffQuery.VehicleMake);
        Assert.Null(staffQuery.VehicleModel);

        static CaseDataSnapshotEntity Snapshot(Guid caseId, params CaseDataFieldEntity[] fields) => new()
        {
            WorkId = caseId,
            CompletenessPolicyKey = "case-workflow",
            CompletenessPolicyVersion = 1,
            AcceptedAtUtc = StartUtc,
            Fields = [.. fields]
        };

        static CaseDataFieldEntity Field(Guid caseId, string fieldName, string valueKind, string value) => new()
        {
            WorkId = caseId,
            FieldName = fieldName,
            ValueKind = valueKind,
            ValueType = CaseDataCodes.Text,
            Value = value,
            SourceKind = valueKind == CaseDataCodes.Confirmed ? CaseDataCodes.StaffCorrection : CaseDataCodes.VehicleLookup,
            SourceIdentity = "open-tasks-vehicle",
            SourceLabel = "offline-replay/fixture-v1",
            PolicyKey = "vehicle-lookup-gap-fill",
            PolicyVersion = 1,
            ConfirmedByActor = valueKind == CaseDataCodes.Confirmed ? "open-tasks-staff" : null,
            ConfirmedAtUtc = valueKind == CaseDataCodes.Confirmed ? StartUtc : null
        };
    }

    /// <summary>The stored task row's creation is the instant its <c>case_task_created</c> history records.</summary>
    private static async Task AssertStoredCreationIsTheHistoryAsync(LocalDbTestDatabase database, Guid taskId)
    {
        var history = await database.ScalarAsync<DateTimeOffset>(
            $"SELECT OccurredAtUtc FROM ActionHistory WHERE AggregateType = N'case_task' AND EventKind = N'case_task_created' AND AggregateId = '{taskId:D}'");
        var stored = await database.ScalarAsync<DateTimeOffset>(
            $"SELECT CreatedAtUtc FROM CaseTasks WHERE Id = '{taskId:D}'");
        Assert.Equal(history, stored);
    }

    private static async Task<IReadOnlyList<NeedsAttentionItem>> OpenTasksRowsAsync(
        IServiceProvider services,
        ActionActor reader)
    {
        var snapshot = await services.GetRequiredService<IGetOperationsSnapshot>().ExecuteAsync(
            new NeedsAttentionQuery(reader, Kinds: [NeedsAttentionKind.OpenTasks]),
            CancellationToken.None);
        return snapshot.Attention.Items;
    }

    private static async Task<(Guid TwoTasksCaseId, Guid OneTaskCaseId)> SeedAsync(
        LocalDbTestDatabase database,
        Guid creatorId,
        Guid assigneeId)
    {
        await using var seedScope = database.CreateAsyncScope();
        var principal = await SeededPrincipals.QdosAsync(seedScope.ServiceProvider);
        await using var context = await database.CreateContextAsync();
        context.Users.AddRange(Staff(creatorId, "creator"), Staff(assigneeId, "assignee"));
        // A staff account is read with its one role, so both hold one.
        var role = await Microsoft.EntityFrameworkCore.EntityFrameworkQueryableExtensions.SingleOrDefaultAsync(
            context.Roles, row => row.NormalizedName == "ENGINEER");
        if (role is null)
        {
            role = new Microsoft.AspNetCore.Identity.IdentityRole<Guid>
            {
                Id = Guid.NewGuid(),
                Name = "Engineer",
                NormalizedName = "ENGINEER"
            };
            context.Roles.Add(role);
        }
        context.UserRoles.AddRange(
            new Microsoft.AspNetCore.Identity.IdentityUserRole<Guid> { UserId = creatorId, RoleId = role.Id },
            new Microsoft.AspNetCore.Identity.IdentityUserRole<Guid> { UserId = assigneeId, RoleId = role.Id });
        var twoTasksCaseId = AddCase(context, principal, "OPEN31001", 1);
        var oneTaskCaseId = AddCase(context, principal, "OPEN31002", 2);
        await context.SaveChangesAsync();
        await CaseWorkFixture.InsertPrimaryWorksAsync(context);
        return (twoTasksCaseId, oneTaskCaseId);
    }

    private static Guid AddCase(
        PegasusDbContext context,
        SeededPrincipalTestData principal,
        string reference,
        int sequence)
    {
        var receiptId = Guid.NewGuid();
        var caseId = Guid.NewGuid();
        context.AddRange(
            new IntakeReceiptEntity
            {
                Id = receiptId,
                SourceFileName = $"{reference}.pdf",
                MediaType = "application/pdf",
                SourceLength = 1,
                SourceHash = new string('0', 64),
                SourceChannel = "manual_upload",
                ExternalReceiptToken = $"open-tasks:{receiptId:N}",
                ReceivedAtUtc = StartUtc,
                ProcessedAtUtc = StartUtc,
                SourceReaderKey = "open-tasks-test",
                SourceReaderVersion = "1",
                Version = 0,
                Decision = "case_created",
                DecisionReason = "Open tasks test fixture.",
                EvidenceJson = "[]",
                FieldsJson = "[]",
                OcrCandidatesJson = "[]"
            },
            new CaseEntity
            {
                Id = caseId,
                PrincipalId = principal.Id,
                SequenceLineageId = principal.SequenceLineageId,
                Year = 2031,
                Sequence = sequence,
                Reference = reference,
                Type = "inspection",
                InitialState = "NotReady",
                CustodyState = "pending",
                OriginIntakeReceiptId = receiptId,
                CreatedAtUtc = StartUtc,
                Version = 1,
                ConcurrencyToken = Guid.NewGuid()
            },
            new CaseWorkflowEntity
            {
                CaseId = caseId,
                State = nameof(CaseLifecycleState.Review),
                Version = 1,
                ConcurrencyToken = Guid.NewGuid()
            });
        return caseId;
    }

    private static PegasusIdentityUser Staff(Guid id, string suffix) => new()
    {
        Id = id,
        UserName = $"{suffix}@example.test",
        NormalizedUserName = $"{suffix.ToUpperInvariant()}@EXAMPLE.TEST",
        Email = $"{suffix}@example.test",
        NormalizedEmail = $"{suffix.ToUpperInvariant()}@EXAMPLE.TEST",
        EmailConfirmed = true,
        IsEnabled = true,
        SecurityStamp = Guid.NewGuid().ToString("N"),
        ConcurrencyStamp = Guid.NewGuid().ToString("N")
    };

    /// <summary>Each change through the real use cases, under a lease claimed at the Case's version.</summary>
    private sealed class TaskWriter(IServiceProvider services, ActionActor actor)
    {
        private const string Reason = "The task is required for case progression";

        public async Task<CaseTaskRecord> CreateAsync(
            Guid caseId,
            long caseVersion,
            string description,
            Guid? assigneeId,
            string key)
        {
            var lease = await ClaimAsync(caseId, caseVersion, key);
            return await services.GetRequiredService<ICreateCaseTask>().ExecuteAsync(
                new(caseId, Guid.NewGuid(), caseVersion, actor, $"create-{key}", Reason, lease.Token, description, assigneeId),
                CancellationToken.None);
        }

        public async Task<CaseTaskRecord> CompleteAsync(CaseTaskRecord task, string key)
        {
            var lease = await ClaimAsync(task.CaseId, task.CaseVersion, key);
            return await services.GetRequiredService<ICompleteCaseTask>().ExecuteAsync(
                new(task.CaseId, task.Id, task.CaseVersion, task.Version, actor, $"complete-{key}", Reason, lease.Token),
                CancellationToken.None);
        }

        public async Task<CaseTaskRecord> CancelAsync(CaseTaskRecord task, string key)
        {
            var lease = await ClaimAsync(task.CaseId, task.CaseVersion, key);
            return await services.GetRequiredService<ICancelCaseTask>().ExecuteAsync(
                new(task.CaseId, task.Id, task.CaseVersion, task.Version, actor, $"cancel-{key}", Reason, lease.Token),
                CancellationToken.None);
        }

        private Task<CaseEditLease> ClaimAsync(Guid caseId, long caseVersion, string key) =>
            services.GetRequiredService<CaseEditLeases>().ClaimAsync(
                new(caseId, caseVersion, actor, $"claim-{key}"),
                CancellationToken.None);
    }

    /// <summary>
    /// CaseWorkflowEvents.OperationKey and ActionHistory.CorrelationId hold 100
    /// characters and an MCP link key may be 100 itself, so a task key that would
    /// not fit is derived from the link key's hash: bounded, stable and distinct per task.
    /// </summary>
    [Fact]
    public void ATaskOperationKeyFitsItsColumnWhateverTheLinkKeyLength()
    {
        Assert.Equal("link:task:1", ReportSentAfterSendTasks.TaskOperationKey("link", 1));
        var longKey = new string('k', 100);
        var first = ReportSentAfterSendTasks.TaskOperationKey(longKey, 0);
        Assert.True(first.Length <= 100, first);
        Assert.Equal(first, ReportSentAfterSendTasks.TaskOperationKey(longKey, 0));
        Assert.NotEqual(first, ReportSentAfterSendTasks.TaskOperationKey(longKey, 1));
    }

    private sealed class MutableTimeProvider(DateTimeOffset utcNow) : TimeProvider
    {
        private DateTimeOffset utcNow = utcNow;

        public override DateTimeOffset GetUtcNow() => utcNow;

        public void Advance(TimeSpan interval) => utcNow = utcNow.Add(interval);
    }
}
