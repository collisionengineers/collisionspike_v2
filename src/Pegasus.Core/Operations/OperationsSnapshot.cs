using Pegasus.Core.Actors;
using Pegasus.Core.AiWork;
using Pegasus.Core.Cases;
using Pegasus.Core.Identity;
using Pegasus.Core.ImageIntake;
using Pegasus.Core.Intake;
using Pegasus.Core.Intake.Unidentified;
using Pegasus.Core.Notifications;
using Pegasus.Core.Tasks;
using Pegasus.Core.Triage;
using Pegasus.Core.Workflow;

namespace Pegasus.Core.Operations;

/// <summary>
/// Office or Mine (Work Centre P2): Office is everything but a With Engineer
/// Case its Engineer holds (#1213); Mine is the rows whose owner is the
/// signed-in person plus the unowned rows of the kinds they can take.
/// </summary>
public enum NeedsAttentionScope
{
    Office,
    Mine
}

/// <summary>
/// One read of the Needs attention list: the scope, an optional kind filter
/// (P3) and the page (D4, fifty rows). Counts are of the whole filtered list,
/// never of the page.
/// </summary>
/// <remarks>
/// <see cref="OpenAiJobs"/> and <see cref="Configuration"/> are what a caller
/// that already read them hands over so the snapshot does not read them again
/// (the Work Centre's AI jobs section needs the same two reads). Absent, the
/// snapshot reads them itself. <see cref="Dismissals"/> is the section's handle
/// on a dismissal lookup shared with the AI jobs section; absent, the snapshot
/// reads its own.
/// </remarks>
public sealed record NeedsAttentionQuery(
    ActionActor Actor,
    NeedsAttentionScope Scope = NeedsAttentionScope.Office,
    int Page = 1,
    IReadOnlyCollection<NeedsAttentionKind>? Kinds = null,
    DateTimeOffset? AsOfUtc = null,
    string? Search = null,
    IReadOnlyList<AiJobRecord>? OpenAiJobs = null,
    CaseWorkflowConfiguration? Configuration = null,
    IWorkCentreDismissalLookup? Dismissals = null);

public sealed record NeedsAttentionPage(
    IReadOnlyList<NeedsAttentionItem> Items,
    int Page,
    int PageSize,
    int TotalCount,
    IReadOnlyDictionary<NeedsAttentionKind, int> KindCounts,
    int OverdueCount,
    int TodayCount,
    int LaterCount)
{
    public int TotalPages => TotalCount == 0 ? 1 : (int)Math.Ceiling((double)TotalCount / PageSize);
}

/// <summary>
/// The Work Centre metric strip (D7): Not ready, Review, Held, Unidentified and,
/// last, Triages — the active Triage Cases (Open, Awaiting information and
/// Finding recorded), counted apart from the ordinary Case stages because a
/// Triage Case has its own lifecycle.
/// </summary>
public sealed record WorkCentreMetrics(int NotReady, int Review, int Held, int Unidentified, int Triages);

/// <summary>
/// What the Work Centre shows.
/// </summary>
/// <remarks>
/// The staged-artifact inventory is deliberately absent. It listed raw storage
/// keys, byte counts and reconciliation dispositions on the operator's home
/// screen with no link to the receipt, work item or failure behind any of them
/// — a diagnostic nobody on that screen could act on. Reconciliation itself is
/// unchanged and remains the Worker's job. Failed external work is absent too
/// (D1): it is retried in the record it belongs to.
/// </remarks>
public sealed record OperationsSnapshot(
    DateTimeOffset AsOfUtc,
    int TriageCount,
    int UnidentifiedCount,
    IReadOnlyList<CaseDueWork> DueWork,
    CaseStageCounts CaseStages,
    IReadOnlyList<NeedsAttentionItem> NeedsAttention)
{
    /// <summary>The page the <see cref="NeedsAttention"/> rows came from, with the whole-list counts.</summary>
    public NeedsAttentionPage Attention { get; init; } = new(NeedsAttention, 1, GetOperationsSnapshot.PageSize, NeedsAttention.Count, new Dictionary<NeedsAttentionKind, int>(), 0, 0, 0);

    public WorkCentreMetrics Metrics { get; init; } = new(CaseStages.NotReady, CaseStages.Review, CaseStages.Held, UnidentifiedCount, TriageCount);
}

public interface IGetOperationsSnapshot
{
    /// <summary>The Office view, page one.</summary>
    Task<OperationsSnapshot> ExecuteAsync(
        ActionActor actor,
        CancellationToken cancellationToken = default);

    Task<OperationsSnapshot> ExecuteAsync(
        NeedsAttentionQuery query,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// The Work Centre's rules that need no store: which rows are "mine", what a row
/// is due at, and how the list orders (Work Centre D2, D3, P2).
/// </summary>
public static class NeedsAttentionPolicy
{
    /// <summary>
    /// Unassigned Case and Triage rows are open to every staff member, so Mine
    /// lists them (P8). Taking one is an assignment to the person taking it
    /// (#1213: Take, or the Case's dialog). A With Engineer row is its
    /// Engineer's, so nobody takes it.
    /// </summary>
    public static bool CanTake(NeedsAttentionKind kind, ActionActor actor)
    {
        ArgumentNullException.ThrowIfNull(actor);
        return actor.Kind == ActorKind.Staff
            && kind is NeedsAttentionKind.UnassignedEngineer or NeedsAttentionKind.Triage;
    }

    /// <summary>
    /// Whether this row offers Take. A Query row does when it is Unassigned;
    /// an assigned query is already someone's, so Mine shows it without Take.
    /// </summary>
    public static bool CanTake(NeedsAttentionItem item, ActionActor actor)
    {
        ArgumentNullException.ThrowIfNull(item);
        ArgumentNullException.ThrowIfNull(actor);
        return item.Kind == NeedsAttentionKind.Query
            ? actor.Kind == ActorKind.Staff && item.OwnerStaffId is null
            : item.OwnerStaffId is null && CanTake(item.Kind, actor);
    }

    /// <summary>The Owner column when a row's person slot is empty.</summary>
    public const string UnassignedOwner = "Unassigned";

    /// <summary>The Owner column when the row is not held by a person.</summary>
    public const string NoPersonOwner = "No owner";

    /// <summary>
    /// The Work Centre Owner column. A named person is that name. A row whose
    /// kind has a person slot and nobody in it reads <see cref="UnassignedOwner"/>.
    /// A row whose kind is not held by a person reads <see cref="NoPersonOwner"/>.
    /// Find searches this string.
    /// </summary>
    public static string OwnerText(NeedsAttentionKind kind, string? name) =>
        string.IsNullOrWhiteSpace(name)
            ? HasPersonSlot(kind) ? UnassignedOwner : NoPersonOwner
            : name;

    private static bool HasPersonSlot(NeedsAttentionKind kind) => kind switch
    {
        NeedsAttentionKind.HeldDecision
            or NeedsAttentionKind.ReviewCase
            or NeedsAttentionKind.UnassignedEngineer
            or NeedsAttentionKind.Triage
            or NeedsAttentionKind.VehicleImagesPaired
            or NeedsAttentionKind.OpenTasks
            or NeedsAttentionKind.WithEngineer
            or NeedsAttentionKind.Query => true,
        NeedsAttentionKind.CaseChase
            or NeedsAttentionKind.Unidentified
            or NeedsAttentionKind.AiDraft => false,
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, "Every row kind decides its person slot."),
    };

    /// <summary>
    /// Find within Needs attention (v30 WB): a case-insensitive match on the
    /// row's reference, title, detail or owner. Kinds are the chips' business,
    /// so kind names are not searched.
    /// </summary>
    public static bool Matches(NeedsAttentionItem item, string? search)
    {
        ArgumentNullException.ThrowIfNull(item);
        var term = search?.Trim();
        if (string.IsNullOrEmpty(term))
        {
            return true;
        }

        return Contains(item.Reference) || Contains(item.Title) || Contains(item.Detail) || Contains(item.Owner);

        bool Contains(string? value) =>
            value is not null && value.Contains(term, StringComparison.OrdinalIgnoreCase);
    }

    public static bool IsMine(NeedsAttentionItem item, ActionActor actor)
    {
        ArgumentNullException.ThrowIfNull(item);
        var me = StaffNotificationPolicy.StaffId(actor);
        // A Query is mine only when it is assigned to the viewer. An
        // Unassigned query stays on Office, where it can be taken.
        if (item.Kind == NeedsAttentionKind.Query)
        {
            return item.OwnerStaffId == me;
        }

        return item.OwnerStaffId is { } owner
            ? owner == me
            : CanTake(item.Kind, actor);
    }

    /// <summary>
    /// Whether a scope lists a kind at all: Office lists every kind but With
    /// Engineer, whose row is its Engineer's Mine only (operator, 15 October
    /// 2026, #1213 ruling 2).
    /// </summary>
    public static bool Holds(NeedsAttentionScope scope, NeedsAttentionKind kind) =>
        scope == NeedsAttentionScope.Mine || kind != NeedsAttentionKind.WithEngineer;

    /// <summary>Whether a row is in the scope: a kind it <see cref="Holds"/>, and on Mine, <see cref="IsMine"/>.</summary>
    public static bool InScope(NeedsAttentionItem item, NeedsAttentionScope scope, ActionActor actor)
    {
        ArgumentNullException.ThrowIfNull(item);
        if (!Holds(scope, item.Kind))
        {
            return false;
        }

        // Office lists each Unassigned open query; Mine lists those assigned to the viewer.
        if (item.Kind == NeedsAttentionKind.Query)
        {
            return scope == NeedsAttentionScope.Mine
                ? IsMine(item, actor)
                : item.OwnerStaffId is null;
        }

        return scope != NeedsAttentionScope.Mine || IsMine(item, actor);
    }

    public static NeedsAttentionPriority Priority(
        DateTimeOffset? due,
        DateTimeOffset asOfUtc,
        DateTimeOffset dayEndUtc) => due switch
    {
        { } instant when instant <= asOfUtc => NeedsAttentionPriority.Overdue,
        // Due at the midnight that ends today is due today: a target of 0 lands
        // exactly there.
        { } instant when instant <= dayEndUtc => NeedsAttentionPriority.Today,
        _ => NeedsAttentionPriority.Normal
    };

    /// <summary>A held Case is due on its review date when given, else held + the Held decision target.</summary>
    public static DateTimeOffset? HeldDueAt(DateOnly? reviewOn, DateTimeOffset? heldAtUtc, int heldTargetDays) =>
        reviewOn is { } date
            ? WorkTargets.EndOfDay(date)
            : heldAtUtc is { } held
                ? WorkTargets.DueAt(held, heldTargetDays)
                : null;

    /// <summary>Due instant first, undated last, then received, then reference (D2).</summary>
    public static IOrderedEnumerable<NeedsAttentionItem> Order(IEnumerable<NeedsAttentionItem> items) =>
        items
            .OrderBy(item => item.Due ?? DateTimeOffset.MaxValue)
            .ThenBy(item => item.Received ?? DateTimeOffset.MaxValue)
            .ThenBy(item => item.Reference, StringComparer.Ordinal);
}

public sealed class GetOperationsSnapshot(
    IListTriage listTriage,
    ICaseDueWorkQueries dueWorkQueries,
    IDashboardQueries dashboardQueries,
    ISearchCases searchCases,
    IUnidentifiedStore unidentifiedStore,
    IStaffAccountQueries staffAccounts,
    ICaseWorkflowConfiguration workflowConfiguration,
    IWorkCentreDismissalStore dismissals,
    TimeProvider timeProvider,
    IAiJobQueries? aiJobs = null,
    ICaseWorkflowQueries? workflows = null) : IGetOperationsSnapshot
{
    /// <summary>The list's page size (D4): paged, never cut.</summary>
    public const int PageSize = 50;

    private const int SourcePageSize = 100;

    private readonly IListTriage listTriage =
        listTriage ?? throw new ArgumentNullException(nameof(listTriage));
    private readonly ICaseDueWorkQueries dueWorkQueries =
        dueWorkQueries ?? throw new ArgumentNullException(nameof(dueWorkQueries));
    private readonly IDashboardQueries dashboardQueries =
        dashboardQueries ?? throw new ArgumentNullException(nameof(dashboardQueries));
    private readonly ISearchCases searchCases =
        searchCases ?? throw new ArgumentNullException(nameof(searchCases));
    private readonly IUnidentifiedStore unidentifiedStore =
        unidentifiedStore ?? throw new ArgumentNullException(nameof(unidentifiedStore));
    private readonly IStaffAccountQueries staffAccounts =
        staffAccounts ?? throw new ArgumentNullException(nameof(staffAccounts));
    private readonly ICaseWorkflowConfiguration workflowConfiguration =
        workflowConfiguration ?? throw new ArgumentNullException(nameof(workflowConfiguration));
    private readonly IWorkCentreDismissalStore dismissals =
        dismissals ?? throw new ArgumentNullException(nameof(dismissals));
    private readonly TimeProvider timeProvider =
        timeProvider ?? throw new ArgumentNullException(nameof(timeProvider));

    public Task<OperationsSnapshot> ExecuteAsync(
        ActionActor actor,
        CancellationToken cancellationToken = default) =>
        ExecuteAsync(new NeedsAttentionQuery(actor), cancellationToken);

    public async Task<OperationsSnapshot> ExecuteAsync(
        NeedsAttentionQuery query,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        ArgumentNullException.ThrowIfNull(query.Actor);
        StaffAuthorization.Require(query.Actor, StaffAccessRight.PerformCasework);
        if (query.Page < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(query), "The page must be positive.");
        }

        var asOfUtc = query.AsOfUtc ?? timeProvider.GetUtcNow();
        // These adapters create independent contexts. The actor-name enrichment
        // below remains sequential because it uses the scoped identity context.
        var attentionRead = FetchAttentionInputsAsync(
            query.Actor, query.Scope, asOfUtc, query.OpenAiJobs, query.Configuration, cancellationToken);
        var stagesRead = dashboardQueries.GetCaseStageCountsAsync(cancellationToken);
        // The Triages metric counts every active Triage Case; the attention
        // inputs already hold the two no-finding states, so only the Finding
        // recorded total is read here.
        var findingRecordedRead = listTriage.CountAsync(
            query.Actor, [TriageState.FindingRecorded], cancellationToken);
        await Task.WhenAll(attentionRead, stagesRead, findingRecordedRead);
        var inputs = await attentionRead;
        var caseStages = await stagesRead;
        var findingRecordedTriageCount = await findingRecordedRead;
        var all = await ComposeNeedsAttentionAsync(asOfUtc, inputs, query.Dismissals ?? dismissals, cancellationToken);
        var page = Page(all, query, asOfUtc);
        if (page.Items.Count == 0 && query.Page > page.TotalPages)
        {
            // A page past the end (the list shrank) lands on the last page, cut
            // from the list already read rather than read again.
            page = Page(all, query with { Page = page.TotalPages }, asOfUtc);
        }

        return new(
            asOfUtc,
            inputs.TriageTotalCount,
            inputs.Unidentified.Count,
            inputs.DueWork,
            caseStages,
            page.Items)
        {
            Attention = page,
            Metrics = new(caseStages.NotReady, caseStages.Review, caseStages.Held, inputs.Unidentified.Count,
                inputs.TriageTotalCount + findingRecordedTriageCount)
        };
    }

    private static NeedsAttentionPage Page(
        IReadOnlyList<NeedsAttentionItem> all,
        NeedsAttentionQuery query,
        DateTimeOffset asOfUtc)
    {
        var (_, dayEndUtc, _) = LondonCalendar.DayAndWeekBoundariesAt(asOfUtc);
        // The kind chips count the scope's whole list, before the kind filter (P3),
        // so a filtered page still states what every other chip would show.
        var scoped = all.Where(item => NeedsAttentionPolicy.InScope(item, query.Scope, query.Actor)).ToArray();
        var kindCounts = Enum.GetValues<NeedsAttentionKind>()
            .ToDictionary(kind => kind, kind => scoped.Count(item => item.Kind == kind));
        IEnumerable<NeedsAttentionItem> filtered = scoped;
        if (query.Kinds is { Count: > 0 } kinds)
        {
            filtered = filtered.Where(item => kinds.Contains(item.Kind));
        }

        // The search term narrows the whole scoped list before paging (v30 WB).
        filtered = filtered.Where(item => NeedsAttentionPolicy.Matches(item, query.Search));

        var list = filtered.ToArray();
        var overdue = list.Count(item => NeedsAttentionPolicy.Priority(item.Due, asOfUtc, dayEndUtc) == NeedsAttentionPriority.Overdue);
        var today = list.Count(item => NeedsAttentionPolicy.Priority(item.Due, asOfUtc, dayEndUtc) == NeedsAttentionPriority.Today);
        return new(
            list.Skip((query.Page - 1) * PageSize).Take(PageSize).ToArray(),
            query.Page,
            PageSize,
            list.Length,
            kindCounts,
            overdue,
            today,
            list.Length - overdue - today);
    }

    /// <summary>
    /// The needs-attention sources, fetched in full because the counts are of
    /// the whole list and the page is cut afterwards (D4).
    /// </summary>
    private async Task<AttentionInputs> FetchAttentionInputsAsync(
        ActionActor actor,
        NeedsAttentionScope scope,
        DateTimeOffset asOfUtc,
        IReadOnlyList<AiJobRecord>? openAiJobs,
        CaseWorkflowConfiguration? preloadedConfiguration,
        CancellationToken cancellationToken)
    {
        // The Triage kind is work without a finding, so both no-finding states
        // are read together and split back by state.
        var triageRead = listTriage.ListAllAsync(
            actor, [TriageState.Open, TriageState.AwaitingInformation], cancellationToken);
        var dueRead = ReadDueWorkAsync(asOfUtc, cancellationToken);
        var heldAndReviewRead = ReadCasesAsync(
            actor, new(States: [CaseLifecycleState.Held, CaseLifecycleState.Review]), cancellationToken);
        // With Engineer (#1213): an Unassigned Case is every scope's, for an
        // Engineer to take; an assigned one is in its Engineer's Mine only, so
        // Office reads the Unassigned ones and Mine those and the viewer's, in
        // one read. No scope reads a With Engineer Case it would not list.
        var withEngineerRead = ReadCasesAsync(
            actor,
            new(
                States: [CaseLifecycleState.ReportPreparation],
                EngineerId: scope == NeedsAttentionScope.Mine ? StaffNotificationPolicy.StaffId(actor) : null,
                Unassigned: true),
            cancellationToken);
        var configurationRead = preloadedConfiguration is { } handed
            ? Task.FromResult(handed)
            : workflowConfiguration.GetCurrentAsync(cancellationToken);
        var ownRequirementsRead = workflowConfiguration.GetPrincipalsWithOwnRequirementsAsync(cancellationToken);
        var unidentifiedRead = unidentifiedStore.ListQueueAsync(null, cancellationToken);
        var openJobsRead = openAiJobs is not null
            ? Task.FromResult(openAiJobs)
            : aiJobs is null
                ? Task.FromResult<IReadOnlyList<AiJobRecord>>([])
                : aiJobs.ListOpenAsync(cancellationToken);
        var pairedRead = dashboardQueries.ListPairedVehicleImagesAwaitingStaffAsync(cancellationToken);
        var openTasksRead = dashboardQueries.ListOpenCaseTasksAsync(cancellationToken);
        var openQueriesRead = dashboardQueries.ListOpenQueriesForAttentionAsync(cancellationToken);
        await Task.WhenAll(triageRead, dueRead, heldAndReviewRead, withEngineerRead,
            configurationRead, ownRequirementsRead, unidentifiedRead, openJobsRead, pairedRead, openTasksRead, openQueriesRead);
        var ownRequirements = await ownRequirementsRead;
        var triage = await triageRead;
        var openTriage = triage.Where(item => item.State == TriageState.Open).ToArray();
        var awaitingTriage = triage.Where(item => item.State == TriageState.AwaitingInformation).ToArray();
        var dueWork = await dueRead;
        var heldAndReview = await heldAndReviewRead;
        var held = heldAndReview.Where(item => item.State == CaseLifecycleState.Held).ToArray();
        var review = heldAndReview.Where(item => item.State == CaseLifecycleState.Review).ToArray();
        var withEngineer = await withEngineerRead;
        var unassignedWithEngineer = withEngineer.Where(item => item.EngineerId is null).ToArray();
        var mineWithEngineer = withEngineer.Where(item => item.EngineerId is not null).ToArray();
        var configuration = await configurationRead;
        var unidentified = await unidentifiedRead;
        var drafts = AiDraftPolicy.Drafts(await openJobsRead, configuration.AiDraftTargetDays);
        var paired = await pairedRead;
        var openTasks = await openTasksRead;
        var openQueries = await openQueriesRead;

        // A Case in Review has passed the vehicle gate; one under its
        // Principal's own requirements, or admitted under them before the
        // Principal returned to the standard, keeps its admission.
        bool MeetsStandard(CaseSearchItem item) =>
            ownRequirements.Contains(item.Principal)
            || CaseCompletenessPolicy.Evaluate(
                new(item.InstructionComplete ?? false, item.ImagesComplete ?? false),
                configuration,
                CaseVehicleGate.Open).SatisfiesPolicy;
        var falling = review.Where(item => item.EngineerId is null && !MeetsStandard(item)).Select(item => item.CaseId).ToArray();
        var admitted = falling.Length == 0
            ? new HashSet<Guid>()
            : await workflowConfiguration.GetAdmittedUnderOwnRequirementsAsync(falling, cancellationToken);
        var reviewPartitions = review
            .Select(item => new
            {
                Item = item,
                IsReadyForEngineerAssignment = item.EngineerId is null
                    && (MeetsStandard(item) || admitted.Contains(item.CaseId))
            })
            .ToArray();

        return new AttentionInputs(
            configuration,
            dueWork,
            held,
            reviewPartitions.Where(partition => !partition.IsReadyForEngineerAssignment).Select(partition => partition.Item).ToArray(),
            [
                .. reviewPartitions.Where(partition => partition.IsReadyForEngineerAssignment).Select(partition => partition.Item),
                .. unassignedWithEngineer
            ],
            mineWithEngineer,
            unidentified,
            [.. openTriage, .. awaitingTriage],
            openTriage.Length + awaitingTriage.Length,
            drafts,
            paired,
            openTasks,
            openQueries);
    }

    private async Task<IReadOnlyList<CaseSearchItem>> ReadCasesAsync(
        ActionActor actor,
        CaseSearchFilters filters,
        CancellationToken cancellationToken)
    {
        List<CaseSearchItem> items = [];
        for (var page = 1; ; page++)
        {
            var result = await searchCases.ExecuteAsync(
                new(actor, filters, page, SourcePageSize),
                cancellationToken);
            items.AddRange(result.Items);
            if (!result.HasNextPage)
            {
                break;
            }
        }

        return items;
    }

    private async Task<IReadOnlyList<CaseDueWork>> ReadDueWorkAsync(
        DateTimeOffset asOfUtc,
        CancellationToken cancellationToken)
    {
        List<CaseDueWork> items = [];
        for (var page = 1; ; page++)
        {
            var batch = await dueWorkQueries.GetDueAsync(
                asOfUtc, page, SourcePageSize, cancellationToken);
            items.AddRange(batch);
            if (batch.Count < SourcePageSize)
            {
                return items;
            }
        }
    }

    private readonly record struct AttentionInputs(
        CaseWorkflowConfiguration Configuration,
        IReadOnlyList<CaseDueWork> DueWork,
        IReadOnlyList<CaseSearchItem> Held,
        IReadOnlyList<CaseSearchItem> Review,
        IReadOnlyList<CaseSearchItem> UnassignedEngineer,
        IReadOnlyList<CaseSearchItem> WithEngineer,
        IReadOnlyList<UnidentifiedQueueRow> Unidentified,
        IReadOnlyList<TriageSummary> Triage,
        int TriageTotalCount,
        IReadOnlyList<AiDraft> Drafts,
        IReadOnlyList<PairedVehicleImagesCase> PairedVehicleImages,
        IReadOnlyList<OpenCaseTask> OpenTasks,
        IReadOnlyList<OpenQueryAttentionRow> OpenQueries);

    /// <summary>
    /// Every needs-attention row, each read from the query that already backs
    /// its Cases tab, with its due instant from the workflow targets (D3),
    /// ordered by due instant, undated last, then received, then reference (D2).
    /// </summary>
    private async Task<IReadOnlyList<NeedsAttentionItem>> ComposeNeedsAttentionAsync(
        DateTimeOffset asOfUtc,
        AttentionInputs inputs,
        IWorkCentreDismissalLookup dismissalLookup,
        CancellationToken cancellationToken)
    {
        var (_, dayEndUtc, _) = LondonCalendar.DayAndWeekBoundariesAt(asOfUtc);
        var targets = inputs.Configuration;
        var draftOwners = await DraftOwnersAsync(inputs.Drafts, cancellationToken);
        // One Open tasks row per Case: its oldest open task names the row, a
        // newer one opened later qualifies it again past a dismissal.
        var caseTasks = inputs.OpenTasks
            .GroupBy(task => task.CaseId)
            .Select(group => group.OrderBy(task => task.CreatedAtUtc).ThenBy(task => task.TaskId).ToArray())
            .ToArray();
        var staffNames = await ActorDisplayNames.ResolveStaffNamesAsync(
            staffAccounts,
            inputs.Held.Select(item => item.EngineerId ?? Guid.Empty)
                .Concat(inputs.Review.Select(item => item.EngineerId ?? Guid.Empty))
                .Concat(inputs.WithEngineer.Select(item => item.EngineerId ?? Guid.Empty))
                .Concat(inputs.Triage.Select(record => record.AssigneeId ?? Guid.Empty))
                .Concat(draftOwners.Values.Select(id => id ?? Guid.Empty))
                .Concat(inputs.PairedVehicleImages.Select(row => row.EngineerId ?? Guid.Empty))
                .Concat(caseTasks.Select(tasks => TaskOwner(tasks[0]) ?? Guid.Empty))
                .Concat(inputs.OpenQueries.Select(query => query.AssigneeStaffId ?? Guid.Empty)),
            cancellationToken);

        var items = new List<NeedsAttentionItem>();
        foreach (var work in inputs.DueWork)
        {
            var due = CaseDuePolicy.DueAt(work.NextChaseAtUtc, work.DueBy);
            items.Add(new(
                NeedsAttentionKind.CaseChase,
                work.CaseId,
                work.Reference,
                work.MissingMaterialReason,
                Detail: null,
                work.State.ToString(),
                NeedsAttentionPolicy.Priority(due, asOfUtc, dayEndUtc),
                NeedsAttentionPolicy.OwnerText(NeedsAttentionKind.CaseChase, null),
                due,
                work.MostRecentOutcome,
                Source: null,
                Attempts: null)
            {
                Route = StaffNotificationPolicy.CaseRoute(work.CaseId),
                RecordRoute = StaffNotificationPolicy.CaseRoute(work.CaseId),
                // Each chase is its own occurrence; a due row always has its chase instant.
                QualifiedAtUtc = work.NextChaseAtUtc ?? DateTimeOffset.MinValue
            });
        }

        foreach (var held in inputs.Held)
        {
            var due = NeedsAttentionPolicy.HeldDueAt(held.HoldReviewOn, held.HeldAtUtc ?? held.StateEnteredAtUtc, targets.HeldTargetDays);
            items.Add(new(
                NeedsAttentionKind.HeldDecision,
                held.CaseId,
                held.Reference,
                held.Claimant ?? held.Reference,
                held.Principal,
                nameof(CaseLifecycleState.Held),
                NeedsAttentionPolicy.Priority(due, asOfUtc, dayEndUtc),
                NeedsAttentionPolicy.OwnerText(NeedsAttentionKind.HeldDecision, OwnerName(held.EngineerId, staffNames)),
                due,
                LastOutcome: null,
                held.Origin,
                Attempts: null,
                Received: held.ReceivedAtUtc)
            {
                OwnerStaffId = held.EngineerId,
                Route = StaffNotificationPolicy.CaseRoute(held.CaseId),
                RecordRoute = StaffNotificationPolicy.CaseRoute(held.CaseId),
                QualifiedAtUtc = held.HeldAtUtc ?? held.StateEnteredAtUtc ?? held.CreatedAtUtc
            });
        }

        foreach (var review in inputs.Review)
        {
            var due = WorkTargets.DueAt(review.StateEnteredAtUtc ?? review.CreatedAtUtc, targets.ReviewTargetDays);
            items.Add(new(
                NeedsAttentionKind.ReviewCase,
                review.CaseId,
                review.Reference,
                VehicleLabel(review),
                review.Principal,
                nameof(CaseLifecycleState.Review),
                NeedsAttentionPolicy.Priority(due, asOfUtc, dayEndUtc),
                NeedsAttentionPolicy.OwnerText(NeedsAttentionKind.ReviewCase, OwnerName(review.EngineerId, staffNames)),
                due,
                LastOutcome: null,
                review.Origin,
                Attempts: null,
                Received: review.ReceivedAtUtc)
            {
                OwnerStaffId = review.EngineerId,
                Route = StaffNotificationPolicy.CaseRoute(review.CaseId, "review"),
                RecordRoute = StaffNotificationPolicy.CaseRoute(review.CaseId),
                QualifiedAtUtc = review.StateEnteredAtUtc ?? review.CreatedAtUtc
            });
        }

        foreach (var unassigned in inputs.UnassignedEngineer)
        {
            var due = WorkTargets.DueAt(unassigned.StateEnteredAtUtc ?? unassigned.CreatedAtUtc, targets.ReviewTargetDays);
            items.Add(new(
                NeedsAttentionKind.UnassignedEngineer,
                unassigned.CaseId,
                unassigned.Reference,
                VehicleLabel(unassigned),
                unassigned.Principal,
                "Engineer assignment required",
                NeedsAttentionPolicy.Priority(due, asOfUtc, dayEndUtc),
                NeedsAttentionPolicy.OwnerText(NeedsAttentionKind.UnassignedEngineer, null),
                due,
                LastOutcome: null,
                unassigned.Origin,
                Attempts: null,
                Received: unassigned.ReceivedAtUtc)
            {
                Route = StaffNotificationPolicy.CaseRoute(unassigned.CaseId, "assign"),
                RecordRoute = StaffNotificationPolicy.CaseRoute(unassigned.CaseId),
                QualifiedAtUtc = unassigned.StateEnteredAtUtc ?? unassigned.CreatedAtUtc
            });
        }

        // A With Engineer Case its Engineer holds (#1213): its Engineer's row,
        // due at the Case's one due instant, undated when it has none.
        foreach (var assigned in inputs.WithEngineer)
        {
            items.Add(new(
                NeedsAttentionKind.WithEngineer,
                assigned.CaseId,
                assigned.Reference,
                VehicleLabel(assigned),
                assigned.Principal,
                nameof(CaseLifecycleState.ReportPreparation),
                NeedsAttentionPolicy.Priority(assigned.DueAtUtc, asOfUtc, dayEndUtc),
                NeedsAttentionPolicy.OwnerText(NeedsAttentionKind.WithEngineer, OwnerName(assigned.EngineerId, staffNames)),
                assigned.DueAtUtc,
                LastOutcome: null,
                assigned.Origin,
                Attempts: null,
                Received: assigned.ReceivedAtUtc)
            {
                OwnerStaffId = assigned.EngineerId,
                Route = StaffNotificationPolicy.CaseRoute(assigned.CaseId),
                RecordRoute = StaffNotificationPolicy.CaseRoute(assigned.CaseId),
                QualifiedAtUtc = assigned.StateEnteredAtUtc ?? assigned.CreatedAtUtc
            });
        }

        foreach (var row in inputs.Unidentified)
        {
            var due = WorkTargets.DueAt(row.ReceivedAtUtc, targets.UnidentifiedTargetDays);
            items.Add(new(
                NeedsAttentionKind.Unidentified,
                row.Id,
                row.Reference,
                row.FileName ?? row.EmailSubject ?? row.Reference,
                row.EmailSender,
                row.ReasonCode.ToString(),
                NeedsAttentionPolicy.Priority(due, asOfUtc, dayEndUtc),
                NeedsAttentionPolicy.OwnerText(NeedsAttentionKind.Unidentified, null),
                due,
                LastOutcome: null,
                row.MediaKind.ToString(),
                Attempts: null,
                Received: row.ReceivedAtUtc)
            {
                Route = StaffNotificationPolicy.UnidentifiedRoute(row.Id),
                RecordRoute = StaffNotificationPolicy.UnidentifiedRoute(row.Id),
                QualifiedAtUtc = row.OpenedAtUtc ?? row.ReceivedAtUtc
            });
        }

        foreach (var record in inputs.Triage)
        {
            var due = WorkTargets.DueAt(record.CreatedAtUtc, targets.TriageTargetDays);
            items.Add(new(
                NeedsAttentionKind.Triage,
                record.CaseId,
                record.Reference,
                record.NormalizedVehicleRegistration,
                Detail: null,
                record.State.ToString(),
                NeedsAttentionPolicy.Priority(due, asOfUtc, dayEndUtc),
                NeedsAttentionPolicy.OwnerText(NeedsAttentionKind.Triage, OwnerName(record.AssigneeId, staffNames)),
                due,
                LastOutcome: null,
                Source: null,
                Attempts: null,
                Received: record.CreatedAtUtc)
            {
                OwnerStaffId = record.AssigneeId,
                Route = StaffNotificationPolicy.CaseRoute(record.CaseId),
                RecordRoute = StaffNotificationPolicy.CaseRoute(record.CaseId),
                QualifiedAtUtc = record.StateEnteredAtUtc ?? record.CreatedAtUtc
            });
        }

        foreach (var draft in inputs.Drafts)
        {
            var owner = draftOwners.GetValueOrDefault(draft.Job.JobId);
            items.Add(new(
                NeedsAttentionKind.AiDraft,
                draft.Job.JobId,
                draft.Job.SubjectReference,
                draft.Job.Kind.ToString(),
                draft.Job.Instruction,
                nameof(AiJobState.DraftReady),
                NeedsAttentionPolicy.Priority(draft.DueAtUtc, asOfUtc, dayEndUtc),
                NeedsAttentionPolicy.OwnerText(NeedsAttentionKind.AiDraft, OwnerName(owner, staffNames)),
                draft.DueAtUtc,
                LastOutcome: null,
                Source: draft.Action.ToString(),
                Attempts: null,
                Received: draft.DraftWrittenAtUtc)
            {
                OwnerStaffId = owner,
                Route = draft.Route ?? string.Empty,
                RecordRoute = draft.Job.SubjectId is { } subjectId
                    ? draft.Job.SubjectKind switch
                    {
                        AiJobSubjectKind.Case => StaffNotificationPolicy.CaseRoute(subjectId),
                        AiJobSubjectKind.Unidentified => StaffNotificationPolicy.UnidentifiedRoute(subjectId),
                        _ => null
                    }
                    : null,
                QualifiedAtUtc = WorkCentreDismissalPolicy.AiJobQualifiedAt(draft.Job)
            });
        }

        foreach (var paired in inputs.PairedVehicleImages)
        {
            items.Add(new(
                NeedsAttentionKind.VehicleImagesPaired,
                paired.CaseId,
                paired.Reference,
                paired.ImageReference,
                paired.Principal,
                nameof(ImageInitiatedCaseState.MergedIntoInstructionCase),
                NeedsAttentionPolicy.Priority(paired.PairedAtUtc, asOfUtc, dayEndUtc),
                NeedsAttentionPolicy.OwnerText(NeedsAttentionKind.VehicleImagesPaired, OwnerName(paired.EngineerId, staffNames)),
                paired.PairedAtUtc,
                LastOutcome: null,
                Source: null,
                Attempts: null,
                Received: paired.ImagesRegisteredAtUtc)
            {
                OwnerStaffId = paired.EngineerId,
                Route = StaffNotificationPolicy.CaseRoute(paired.CaseId),
                RecordRoute = StaffNotificationPolicy.CaseRoute(paired.CaseId),
                QualifiedAtUtc = paired.PairedAtUtc
            });
        }

        foreach (var tasks in caseTasks)
        {
            var first = tasks[0];
            var owner = TaskOwner(first);
            items.Add(new(
                NeedsAttentionKind.OpenTasks,
                first.CaseId,
                first.Reference,
                VehicleLabel(first.VehicleMake, first.VehicleModel, first.Registration, first.Claimant, first.Reference),
                first.Principal,
                first.Description,
                NeedsAttentionPriority.Normal,
                NeedsAttentionPolicy.OwnerText(NeedsAttentionKind.OpenTasks, OwnerName(owner, staffNames)),
                Due: null,
                LastOutcome: null,
                Source: null,
                Attempts: null,
                Received: first.CreatedAtUtc)
            {
                OwnerStaffId = owner,
                MoreCount = tasks.Length - 1,
                Route = StaffNotificationPolicy.CaseTasksRoute(first.CaseId),
                RecordRoute = StaffNotificationPolicy.CaseRoute(first.CaseId),
                QualifiedAtUtc = tasks[^1].CreatedAtUtc
            });
        }

        foreach (var query in inputs.OpenQueries)
        {
            items.Add(new(
                NeedsAttentionKind.Query,
                query.QueryId,
                query.Reference,
                string.IsNullOrWhiteSpace(query.Title) ? query.Reference : query.Title,
                VehicleLabel(query.VehicleMake, query.VehicleModel, query.Registration, claimant: null, query.Reference),
                Reason: NeedsAttentionKind.Query.ToString(),
                NeedsAttentionPriority.Normal,
                NeedsAttentionPolicy.OwnerText(NeedsAttentionKind.Query, OwnerName(query.AssigneeStaffId, staffNames)),
                Due: null,
                LastOutcome: null,
                Source: null,
                Attempts: null,
                Received: query.RaisedAtUtc)
            {
                OwnerStaffId = query.AssigneeStaffId,
                Route = StaffNotificationPolicy.CaseRoute(query.CaseId, "queries"),
                RecordRoute = StaffNotificationPolicy.CaseRoute(query.CaseId),
                QualifiedAtUtc = query.RaisedAtUtc
            });
        }

        // Dismissed rows leave before the chips, counts and pages are taken.
        var shown = await WorkCentreDismissalPolicy.WithoutDismissedAsync(
            dismissalLookup,
            items.GroupBy(item => (item.Kind, item.Id)).Select(group => group.First()).ToArray(),
            item => item.Id,
            item => item.QualifiedAtUtc,
            cancellationToken);
        return NeedsAttentionPolicy.Order(shown).ToArray();
    }

    /// <summary>The Case's engineer for each draft on a Case, so Mine can find it (P2).</summary>
    private async Task<Dictionary<Guid, Guid?>> DraftOwnersAsync(
        IReadOnlyList<AiDraft> drafts,
        CancellationToken cancellationToken)
    {
        var owners = new Dictionary<Guid, Guid?>();
        if (workflows is null)
        {
            return owners;
        }

        var caseDrafts = drafts
            .Where(draft => draft.Job.SubjectKind == AiJobSubjectKind.Case && draft.Job.SubjectId is not null)
            .ToArray();
        if (caseDrafts.Length == 0)
        {
            return owners;
        }

        var engineers = await workflows.GetAssignedEngineersAsync(
            caseDrafts.Select(draft => draft.Job.SubjectId!.Value).Distinct().ToArray(),
            cancellationToken);
        foreach (var draft in caseDrafts)
        {
            owners[draft.Job.JobId] = engineers.GetValueOrDefault(draft.Job.SubjectId!.Value);
        }

        return owners;
    }

    private static string? OwnerName(Guid? staffId, IReadOnlyDictionary<Guid, string> staffNames) =>
        staffId is { } id
            ? ActorDisplayNames.Resolve(ActorKind.Staff, id.ToString(), staffNames)
            : null;

    /// <summary>An open task's owner: its assignee, else the staff member who created it.</summary>
    private static Guid? TaskOwner(OpenCaseTask task) => task.AssigneeId ?? task.CreatedByStaffId;

    private static string VehicleLabel(CaseSearchItem item) =>
        VehicleLabel(item.VehicleMake, item.VehicleModel, item.Registration, item.Claimant, item.Reference);

    private static string VehicleLabel(
        string? make,
        string? model,
        string? registration,
        string? claimant,
        string reference) => string.Join(
        " ",
        new[] { make, model, registration }
            .Where(value => !string.IsNullOrWhiteSpace(value))) switch
    {
        { Length: > 0 } vehicle => vehicle,
        _ => claimant ?? reference
    };
}
