using Pegasus.Core.Assessment;
using Pegasus.Core.Cases;
using Pegasus.Core.Documents;
using Pegasus.Core.Identity;
using Pegasus.Core.Tasks;
using Pegasus.Core.Vehicle;
using Pegasus.Core.Workflow;

namespace Pegasus.Core.Tests.Cases;

public sealed class CaseSectionQueryValidationTests
{
    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public void RefusesAFrameWithEitherCaseIdentityMismatch(bool summaryMatches, bool workflowMatches)
    {
        var requestedCaseId = Guid.NewGuid();
        var otherCaseId = Guid.NewGuid();
        var frame = Frame(
            summaryMatches ? requestedCaseId : otherCaseId,
            workflowMatches ? requestedCaseId : otherCaseId);

        var exception = Assert.Throws<ArgumentException>(() => CaseSectionQueries.Validate(new(
            requestedCaseId,
            ActionActor.Staff(Guid.NewGuid(), [StaffRole.User]),
            Frame: frame)));

        Assert.Contains("section frame", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task DirectSectionReadersReuseTheSuppliedFrame()
    {
        var caseId = Guid.NewGuid();
        var query = new GetCaseSectionQuery(
            caseId,
            ActionActor.Staff(Guid.NewGuid(), [StaffRole.User]),
            Data: Data(caseId),
            Frame: Frame(caseId));
        var store = new RecordingStore();

        var vehicle = new GetCaseVehicleSection(store, new EmptyWorkspace(), new EmptyCaseData(), new EmptyVehicleEvidence());
        var valuation = new GetCaseValuationSection(store, new EmptyWorkspace(), new EmptyCaseData());
        var vehicleResult = await vehicle.ExecuteAsync(query, CancellationToken.None);
        var valuationResult = await valuation.ExecuteAsync(query, CancellationToken.None);

        var notes = await new GetCaseNotesSection(store, new EmptyStaffAccounts())
            .ExecuteAsync(query, CancellationToken.None);
        var files = await new GetCaseFilesSection(store).ExecuteAsync(query, CancellationToken.None);

        Assert.NotNull(notes);
        Assert.Same(query.Frame, notes!.Frame);
        Assert.NotNull(files);
        Assert.Same(query.Frame, files!.Frame);
        Assert.NotNull(vehicleResult);
        Assert.Same(query.Frame, vehicleResult!.Frame);
        Assert.Same(query.Data, vehicleResult.Data);
        Assert.NotNull(valuationResult);
        Assert.Same(query.Frame, valuationResult!.Frame);
        Assert.Same(query.Data, valuationResult.Data);
        Assert.Same(query.Frame, store.FilesFrame);
        Assert.Equal(0, store.SectionFrameReads);
    }

    /// <summary>
    /// The workspace reads the Case's latest vehicle observation, so a
    /// workspace without one answers that the Case has none: the vehicle
    /// evidence is not read a second time to find out.
    /// </summary>
    [Fact]
    public async Task TheVehicleSectionTakesTheWorkspacesObservationEvenWhenThereIsNone()
    {
        var caseId = Guid.NewGuid();
        var workspace = Workspace(caseId);
        var evidence = new CountingVehicleEvidence();
        var query = new GetCaseSectionQuery(
            caseId,
            ActionActor.Staff(Guid.NewGuid(), [StaffRole.User]),
            workspace,
            HasAssessmentWorkspace: true,
            Frame: Frame(caseId));

        var section = await new GetCaseVehicleSection(
                new RecordingStore(), new EmptyWorkspace(), new EmptyCaseData(), evidence)
            .ExecuteAsync(query, CancellationToken.None);

        Assert.NotNull(section);
        Assert.Null(section!.LatestVehicleObservation);
        Assert.Same(workspace.Data, section.Data);
        Assert.Same(workspace.Assessment, section.Assessment);
        Assert.Equal(0, evidence.Reads);
    }

    /// <summary>
    /// A lazy vehicle or valuation body needs the section frame and the
    /// workspace, and neither needs the other, so the workspace read starts
    /// while the frame read is still outstanding (B3-03).
    /// </summary>
    [Theory]
    [InlineData("vehicle")]
    [InlineData("valuation")]
    public async Task ALazySectionStartsTheWorkspaceReadBesideTheFrameRead(string section)
    {
        var caseId = Guid.NewGuid();
        var frame = new TaskCompletionSource<CaseSectionFrame?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var store = new RecordingStore { SectionFrame = () => frame.Task };
        var workspace = new StubWorkspace(() => Task.FromResult<AssessmentWorkspace?>(Workspace(caseId)));
        var query = new GetCaseSectionQuery(caseId, ActionActor.Staff(Guid.NewGuid(), [StaffRole.User]));

        var read = section == "vehicle"
            ? new GetCaseVehicleSection(store, workspace, new EmptyCaseData(), new EmptyVehicleEvidence())
                .ExecuteAsync(query, CancellationToken.None).ContinueWith(item => item.Result?.Frame)
            : new GetCaseValuationSection(store, workspace, new EmptyCaseData())
                .ExecuteAsync(query, CancellationToken.None).ContinueWith(item => item.Result?.Frame);

        Assert.Equal(1, store.SectionFrameReads);
        Assert.Equal(1, workspace.Reads);
        Assert.False(read.IsCompleted);
        var expected = Frame(caseId);
        frame.SetResult(expected);
        Assert.Same(expected, await read);
    }

    /// <summary>
    /// A missing Case is a quiet null from the frame whatever the workspace
    /// read returned or faulted with, as the page frame already behaves.
    /// </summary>
    [Theory]
    [InlineData("vehicle")]
    [InlineData("valuation")]
    public async Task ALazySectionForAMissingCaseIsNullEvenWhenTheWorkspaceReadFaults(string section)
    {
        var caseId = Guid.NewGuid();
        var store = new RecordingStore { SectionFrame = () => Task.FromResult<CaseSectionFrame?>(null) };
        var workspace = new StubWorkspace(() => Task.FromException<AssessmentWorkspace?>(new InvalidDataException("no snapshot")));
        var query = new GetCaseSectionQuery(caseId, ActionActor.Staff(Guid.NewGuid(), [StaffRole.User]));

        var result = section == "vehicle"
            ? (object?)await new GetCaseVehicleSection(store, workspace, new EmptyCaseData(), new EmptyVehicleEvidence())
                .ExecuteAsync(query, CancellationToken.None)
            : await new GetCaseValuationSection(store, workspace, new EmptyCaseData())
                .ExecuteAsync(query, CancellationToken.None);

        Assert.Null(result);
        Assert.Equal(1, workspace.Reads);
    }

    /// <summary>A workspace fault on a Case that exists still fails the section.</summary>
    [Fact]
    public async Task ALazySectionStillFailsWhenTheWorkspaceReadFaultsForAnExistingCase()
    {
        var caseId = Guid.NewGuid();
        var store = new RecordingStore { SectionFrame = () => Task.FromResult<CaseSectionFrame?>(Frame(caseId)) };
        var workspace = new StubWorkspace(() => Task.FromException<AssessmentWorkspace?>(new InvalidDataException("no snapshot")));

        await Assert.ThrowsAsync<InvalidDataException>(() =>
            new GetCaseValuationSection(store, workspace, new EmptyCaseData()).ExecuteAsync(
                new(caseId, ActionActor.Staff(Guid.NewGuid(), [StaffRole.User])),
                CancellationToken.None));
    }

    /// <summary>
    /// The Tasks body names only enabled staff: a task held by an account no
    /// longer enabled has no name, so it reads Unassigned (operator, 22 October
    /// 2026). One read of the enabled staff gives the names and the Assign choices.
    /// </summary>
    [Fact]
    public async Task TheTasksSectionNamesOnlyEnabledAssigneesFromOneStaffRead()
    {
        var caseId = Guid.NewGuid();
        var enabled = new CaseEngineerChoice(Guid.NewGuid(), "enabled.engineer");
        var staff = new CountingStaff(enabled);
        var tasks = new FixedTasks(
            CaseTask(caseId, enabled.StaffId, CaseTaskState.Open),
            CaseTask(caseId, Guid.NewGuid(), CaseTaskState.Open));

        var section = await new GetCaseTasksSection(new RecordingStore(), tasks, staff).ExecuteAsync(
            new(caseId, ActionActor.Staff(Guid.NewGuid(), [StaffRole.User]), Frame: Frame(caseId)),
            CancellationToken.None);

        Assert.NotNull(section);
        var named = Assert.Single(section!.AssigneeNames);
        Assert.Equal(enabled.StaffId, named.Key);
        Assert.Equal(enabled.DisplayName, named.Value);
        Assert.Equal([enabled], section.AssigneeChoices);
        Assert.Equal(1, staff.Reads);
    }

    /// <summary>
    /// The enabled staff are read only while an Assign form can render or a task names an
    /// assignee: a closed, unassigned task draws neither an Assign nor a name.
    /// </summary>
    [Theory]
    [InlineData(CaseTaskState.Open, 1)]
    [InlineData(CaseTaskState.Completed, 0)]
    public async Task TheTasksSectionReadsTheEnabledStaffOnlyWhileATaskIsOpenOrAssigned(
        CaseTaskState state,
        int expectedReads)
    {
        var caseId = Guid.NewGuid();
        var staff = new CountingStaff(new CaseEngineerChoice(Guid.NewGuid(), "enabled.engineer"));

        await new GetCaseTasksSection(new RecordingStore(), new FixedTasks(CaseTask(caseId, null, state)), staff)
            .ExecuteAsync(
                new(caseId, ActionActor.Staff(Guid.NewGuid(), [StaffRole.User]), Frame: Frame(caseId)),
                CancellationToken.None);

        Assert.Equal(expectedReads, staff.Reads);
    }

    /// <summary>
    /// Where no Assign form can render (a Held or closed Case, a colleague
    /// editing) an open, unassigned task needs no roster; a task that names an
    /// assignee still reads it for the name.
    /// </summary>
    [Theory]
    [InlineData("held", CaseLifecycleState.Held, false, false, 0)]
    [InlineData("closed", CaseLifecycleState.PrincipalCancelled, false, false, 0)]
    [InlineData("colleague", CaseLifecycleState.Review, true, false, 0)]
    [InlineData("form", CaseLifecycleState.Review, false, false, 1)]
    [InlineData("held-assigned", CaseLifecycleState.Held, false, true, 1)]
    [InlineData("colleague-assigned", CaseLifecycleState.Review, true, true, 1)]
    public async Task TheTasksSectionSkipsTheEnabledStaffWhereNoAssignFormRenders(
        string name,
        CaseLifecycleState state,
        bool colleagueIsEditing,
        bool assigned,
        int expectedReads)
    {
        Assert.NotEmpty(name);
        var caseId = Guid.NewGuid();
        var staff = new CountingStaff(new CaseEngineerChoice(Guid.NewGuid(), "enabled.engineer"));
        var task = CaseTask(caseId, assigned ? Guid.NewGuid() : null, CaseTaskState.Open);

        await new GetCaseTasksSection(new RecordingStore(), new FixedTasks(task), staff).ExecuteAsync(
            new(
                caseId,
                ActionActor.Staff(Guid.NewGuid(), [StaffRole.User]),
                Frame: Frame(caseId, caseId, state),
                ColleagueIsEditing: colleagueIsEditing),
            CancellationToken.None);

        Assert.Equal(expectedReads, staff.Reads);
    }

    /// <summary>
    /// The Case page after a save hands in the data the save projected (#1951):
    /// while the frame shows the same version and state it is the page's data
    /// and the data is not read again.
    /// </summary>
    [Fact]
    public async Task ThePageFrameUsesSuppliedDataAtTheFramesVersionAndStateWithoutReadingIt()
    {
        var caseId = Guid.NewGuid();
        var supplied = Data(caseId);
        var data = new CountingCaseData(Data(caseId));
        var store = new RecordingStore { PageFrame = () => Task.FromResult<CasePageFrameData?>(PageFrame(caseId)) };

        var page = await new GetCasePageFrame(store, data, new EmptyStaffAccounts()).ExecuteAsync(
            new(caseId, ActionActor.Staff(Guid.NewGuid(), [StaffRole.User]), Data: supplied),
            CancellationToken.None);

        Assert.NotNull(page);
        Assert.Same(supplied, page!.Data);
        Assert.Equal(0, data.Reads);
    }

    /// <summary>
    /// Supplied data from another version or state than the frame shows is a
    /// write that landed in between: the data is read after the frame and the
    /// read's answer is the page's.
    /// </summary>
    [Theory]
    [InlineData(0L, CaseLifecycleState.Review)]
    [InlineData(1L, CaseLifecycleState.NotReady)]
    public async Task ThePageFrameReadsTheDataWhenTheSuppliedDataIsNotAtTheFramesVersionAndState(
        long suppliedVersion,
        CaseLifecycleState suppliedState)
    {
        var caseId = Guid.NewGuid();
        var current = Data(caseId);
        var data = new CountingCaseData(current);
        var store = new RecordingStore { PageFrame = () => Task.FromResult<CasePageFrameData?>(PageFrame(caseId)) };

        var page = await new GetCasePageFrame(store, data, new EmptyStaffAccounts()).ExecuteAsync(
            new(
                caseId,
                ActionActor.Staff(Guid.NewGuid(), [StaffRole.User]),
                Data: Data(caseId) with { Version = suppliedVersion, State = suppliedState }),
            CancellationToken.None);

        Assert.NotNull(page);
        Assert.Same(current, page!.Data);
        Assert.Equal(1, data.Reads);
    }

    /// <summary>With no data supplied the page frame reads it once, as before.</summary>
    [Fact]
    public async Task ThePageFrameReadsTheDataOnceWhenNoneIsSupplied()
    {
        var caseId = Guid.NewGuid();
        var current = Data(caseId);
        var data = new CountingCaseData(current);
        var store = new RecordingStore { PageFrame = () => Task.FromResult<CasePageFrameData?>(PageFrame(caseId)) };

        var page = await new GetCasePageFrame(store, data, new EmptyStaffAccounts()).ExecuteAsync(
            new(caseId, ActionActor.Staff(Guid.NewGuid(), [StaffRole.User])),
            CancellationToken.None);

        Assert.NotNull(page);
        Assert.Same(current, page!.Data);
        Assert.Equal(1, data.Reads);
    }

    /// <summary>What the store reads for the page's Next action and aside reaches the page frame.</summary>
    [Fact]
    public async Task ThePageFrameCarriesTheTakeoverTaskAlertsPinnedNotesAndOldestOpenQuery()
    {
        var caseId = Guid.NewGuid();
        var oldestOpenQuery = new CaseOpenQueryRoute(Guid.NewGuid(), CaseQuerySource.Mail, Guid.NewGuid());
        var takeover = new CaseOpenTask(Guid.NewGuid(), "Ring the claimant", TakesOverNextAction: true);
        var alert = new CaseAlert(Guid.NewGuid(), "Speak to the office first", Guid.NewGuid(), DateTimeOffset.UnixEpoch, []);
        var note = new CasePinnedNote(
            Guid.NewGuid(), "Keys are with the garage", Guid.NewGuid().ToString("D"), nameof(ActorKind.Staff), DateTimeOffset.UnixEpoch);
        var store = new RecordingStore
        {
            PageFrame = () => Task.FromResult<CasePageFrameData?>(PageFrame(caseId) with
            {
                OldestOpenQuery = oldestOpenQuery,
                TakeoverTask = takeover,
                Alerts = [alert],
                PinnedNotes = [note]
            })
        };

        var page = await new GetCasePageFrame(store, new CountingCaseData(Data(caseId)), new EmptyStaffAccounts()).ExecuteAsync(
            new(caseId, ActionActor.Staff(Guid.NewGuid(), [StaffRole.User])),
            CancellationToken.None);

        Assert.NotNull(page);
        Assert.Same(oldestOpenQuery, page.OldestOpenQuery);
        Assert.Same(takeover, page!.TakeoverTask);
        Assert.Equal(alert.AlertId, Assert.Single(page.Alerts).AlertId);
        Assert.Equal(note.NoteId, Assert.Single(page.PinnedNotes).NoteId);
    }

    private static CasePageFrameData PageFrame(Guid caseId) =>
        new(Frame(caseId), [], [], new CaseRecordNotes(null, null));

    private static CaseTaskRecord CaseTask(Guid caseId, Guid? assigneeId, CaseTaskState state) =>
        new(Guid.NewGuid(), caseId, "Collect the keys", assigneeId, state, 0, 1);

    private static AssessmentWorkspace Workspace(Guid caseId) => new(
        new(caseId, "QDOS3100001", "QDOS", null, CaseType.Inspection, CaseLifecycleState.Review, 1, null, null),
        Data(caseId),
        LatestVehicleObservation: null,
        new CaseAssessmentProjection(
            caseId,
            "QDOS3100001",
            1,
            CaseLifecycleState.Review,
            null,
            [],
            [],
            new AssessmentCaseOwnedData(
                null, null, null, null, null, null, "tbc", null,
                new DateOnly(1970, 1, 1), null, null, null, null)),
        CurrentSpecification: null);

    private static CaseSectionFrame Frame(Guid caseId) => Frame(caseId, caseId);

    private static CaseSectionFrame Frame(
        Guid summaryCaseId,
        Guid workflowCaseId,
        CaseLifecycleState state = CaseLifecycleState.Review)
    {
        var identity = new CaseIdentity(workflowCaseId, "QDOS", 2031, 1, "QDOS3100001");
        return new(
            new(
                summaryCaseId, identity.Reference, null, CaseType.Inspection, "QDOS",
                state, null, null, null, null,
                DateTimeOffset.UnixEpoch, "Email", DateTimeOffset.UnixEpoch),
            new(workflowCaseId, identity, state, null, null, null, null, null, null, null, 1),
            null,
            "case-root",
            CaseCustodyState.Confirmed);
    }

    private static CaseDataProjection Data(Guid caseId)
    {
        var text = new CaseField<string>(null, null, null);
        var date = new CaseField<DateOnly>(null, null, null);
        return new(
            new CaseIdentity(caseId, "QDOS", 2031, 1, "QDOS3100001"),
            new(null, null, null, null, null, null, null, null, null),
            DateTimeOffset.UnixEpoch,
            1,
            CaseLifecycleState.Review,
            new(new(false, false), new(false, "test", 1)),
            new(text),
            new(text, text, text),
            new(text),
            new(text, text, text, text, new(null, null, null), text),
            new(date, text),
            new(new DateOnly(1970, 1, 1), text),
            new(date, date, text, new(null, null, null)));
    }

    private sealed class RecordingStore : ICaseQueryStore
    {
        public int SectionFrameReads { get; private set; }
        public CaseSectionFrame? FilesFrame { get; private set; }

        /// <summary>The section frame read's answer; unset, a frame read is a failure.</summary>
        public Func<Task<CaseSectionFrame?>>? SectionFrame { get; init; }

        /// <summary>The page frame read's answer; unset, a page frame read is not supported.</summary>
        public Func<Task<CasePageFrameData?>>? PageFrame { get; init; }

        public Task<SearchCasesResult> SearchAsync(SearchCasesQuery query, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<CaseHeader?> GetHeaderAsync(GetCaseHeaderQuery query, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<CaseSectionFrame?> GetSectionFrameAsync(Guid caseId, CancellationToken cancellationToken)
        {
            SectionFrameReads++;
            return SectionFrame?.Invoke()
                ?? throw new InvalidOperationException("A direct section must reuse its supplied frame.");
        }

        public Task<CasePageFrameData?> GetPageFrameAsync(Guid caseId, CaseWorkSelector work, CancellationToken cancellationToken) =>
            PageFrame?.Invoke() ?? throw new NotSupportedException();

        public Task<CaseTimeline> ListTimelineAsync(
            Guid caseId, int notesPage, int historyPage, CancellationToken cancellationToken) =>
            Task.FromResult(new CaseTimeline(CaseTimelinePage.Empty, CaseTimelinePage.Empty));

        public Task<IReadOnlyList<CaseQueryItem>> ListCaseQueriesAsync(Guid caseId, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<CaseQueryItem>>([]);

        public Task<CaseFilesSectionData?> GetFilesSectionAsync(
            Guid caseId,
            bool includeDocuments,
            CaseSectionFrame? frame,
            CancellationToken cancellationToken)
        {
            FilesFrame = frame;
            return Task.FromResult<CaseFilesSectionData?>(new(
                frame ?? throw new InvalidOperationException("The direct Files section must pass its frame."),
                [],
                frame.CustodyFolderRemoteId,
                frame.CustodyState,
                []));
        }

        public Task<CaseRenderLeaseValidation?> GetRenderLeaseValidationAsync(
            Guid caseId,
            string presentedToken,
            CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<IReadOnlyDictionary<Guid, string>> GetReferencesAsync(
            IReadOnlyCollection<Guid> caseIds,
            CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<IReadOnlyList<CaseSearchItem>> SearchByCursorAsync(
            CaseSearchFilters filters,
            CaseSearchOrder order,
            DateTimeOffset? afterReceivedAtUtc,
            string? afterSortText,
            Guid? afterId,
            int fetchCount,
            CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<IReadOnlyList<CaseDocumentPageItem>> ListDocumentsByCursorAsync(
            Guid caseId,
            DateTimeOffset? afterRecordedAtUtc,
            Guid? afterId,
            int fetchCount,
            CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<IReadOnlyList<CaseHistoryEntry>> ListHistoryByCursorAsync(
            Guid caseId,
            DateTimeOffset? afterOccurredAtUtc,
            Guid? afterId,
            int fetchCount,
            CancellationToken cancellationToken) => throw new NotSupportedException();
    }

    private sealed class EmptyWorkspace : IGetAssessmentWorkspace
    {
        public Task<AssessmentWorkspace?> ExecuteAsync(
            GetAssessmentWorkspaceQuery query,
            CancellationToken cancellationToken) => Task.FromResult<AssessmentWorkspace?>(null);
    }

    /// <summary>A workspace read that counts its starts and answers with what it was given.</summary>
    private sealed class StubWorkspace(Func<Task<AssessmentWorkspace?>> read) : IGetAssessmentWorkspace
    {
        public int Reads { get; private set; }

        public Task<AssessmentWorkspace?> ExecuteAsync(
            GetAssessmentWorkspaceQuery query,
            CancellationToken cancellationToken)
        {
            Reads++;
            return read();
        }
    }

    private sealed class EmptyCaseData : ICaseDataQueries
    {
        public Task<CaseDataProjection?> GetAsync(Guid caseId, CaseWorkSelector work, CancellationToken cancellationToken) =>
            Task.FromResult<CaseDataProjection?>(null);
    }

    /// <summary>A Case data read that counts its starts and answers with what it was given.</summary>
    private sealed class CountingCaseData(CaseDataProjection answer) : ICaseDataQueries
    {
        public int Reads { get; private set; }

        public Task<CaseDataProjection?> GetAsync(Guid caseId, CaseWorkSelector work, CancellationToken cancellationToken)
        {
            Reads++;
            return Task.FromResult<CaseDataProjection?>(answer);
        }
    }

    private sealed class EmptyVehicleEvidence : IVehicleEvidenceQueries
    {
        public Task<CaseVehicleEvidence?> GetAsync(Guid caseId, CancellationToken cancellationToken) =>
            Task.FromResult<CaseVehicleEvidence?>(null);
    }

    private sealed class CountingVehicleEvidence : IVehicleEvidenceQueries
    {
        public int Reads { get; private set; }

        public Task<CaseVehicleEvidence?> GetAsync(Guid caseId, CancellationToken cancellationToken)
        {
            Reads++;
            return Task.FromResult<CaseVehicleEvidence?>(null);
        }
    }

    private sealed class FixedTasks(params CaseTaskRecord[] tasks) : ICaseTaskQueries
    {
        public Task<IReadOnlyList<CaseTaskRecord>> ListAsync(Guid caseId, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<CaseTaskRecord>>(tasks);

        public Task<bool> HasOpenAsync(Guid caseId, CancellationToken cancellationToken) =>
            Task.FromResult(tasks.Any(task => task.State == CaseTaskState.Open));

        public Task<CaseOpenTask?> FindTakeoverAsync(Guid caseId, CancellationToken cancellationToken) =>
            Task.FromResult<CaseOpenTask?>(null);
    }

    private sealed class CountingStaff(params CaseEngineerChoice[] enabled) : ICaseEngineerChoices
    {
        public int Reads { get; private set; }

        public Task<IReadOnlyList<CaseEngineerChoice>> GetAsync(ActionActor actor, CancellationToken cancellationToken)
        {
            Reads++;
            return Task.FromResult<IReadOnlyList<CaseEngineerChoice>>(enabled);
        }
    }

    private sealed class EmptyStaffAccounts : IStaffAccountQueries
    {
        public Task<StaffAccountQuerySlice> ListAsync(int offset, int limit, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<StaffAccountSummary?> GetAsync(Guid staffId, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<IReadOnlyList<StaffAccountSummary>> GetManyAsync(IReadOnlyCollection<Guid> staffIds, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<StaffAccountSummary>>([]);

        public Task<SignOffSignature?> GetSignOffSignatureAsync(Guid staffId, CancellationToken cancellationToken) =>
            throw new NotSupportedException("Not used by these tests.");

        public Task<IReadOnlyList<SignOffEngineerProfile>> ListSignOffEngineersAsync(CancellationToken cancellationToken) =>
            throw new NotSupportedException();
    }
}
