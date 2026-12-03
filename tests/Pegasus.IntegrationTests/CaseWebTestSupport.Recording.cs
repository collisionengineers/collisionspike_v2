using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Pegasus.Core.Actors;
using Pegasus.Core.Address;
using Pegasus.Core.Assessment;
using Pegasus.Core.Cases;
using Pegasus.Core.Documents;
using Pegasus.Core.Identity;
using Pegasus.Core.Intake;
using Pegasus.Core.Lifecycle;
using Pegasus.Core.Reports;
using Pegasus.Core.Tasks;
using Pegasus.Core.Vehicle;
using Pegasus.Core.Workflow;
using Pegasus.Web.Presentation;

namespace Pegasus.IntegrationTests;

internal static partial class CaseWebTestSupport
{
    internal sealed partial class RecordingCaseDetailsStore :
        ICaseAssetPreparationQueries
    {
        /// <summary>The case's image preparations, when a test supplies them.</summary>
        public IReadOnlyList<CaseAssetPreparation> Preparations { get; set; } = [];

        Task<IReadOnlyList<CaseAssetPreparation>> ICaseAssetPreparationQueries.ListForCaseAsync(
            Guid caseId,
            CancellationToken cancellationToken) =>
            Task.FromResult(Current());

        Task<CaseAssetPreparation?> ICaseAssetPreparationQueries.GetForOccurrenceAsync(
            Guid caseId,
            Guid occurrenceId,
            CancellationToken cancellationToken) =>
            Task.FromResult(Preparations.SingleOrDefault(item =>
                item.CaseId == caseId && item.OccurrenceId == occurrenceId));

        private IReadOnlyList<CaseAssetPreparation> Current() =>
        [
            .. Preparations
                .OrderBy(item => item.InReport ? 0 : 1)
                .ThenBy(item => item.Order ?? int.MaxValue)
        ];
    }

    internal sealed partial class RecordingCaseDetailsStore :
        ICloseCase,
        IReopenCase,
        IArchiveCase
    {
        public List<CloseCaseRequest> Closures { get; } = [];
        public List<ReopenCaseRequest> Reopenings { get; } = [];
        public List<ArchiveCaseRequest> Archives { get; } = [];

        Task<CaseWorkflowRecord> ICloseCase.ExecuteAsync(
            CloseCaseRequest request,
            CancellationToken cancellationToken)
        {
            ThrowNextFailure();
            Closures.Add(request);
            ConsumeLease();
            return Task.FromResult(CreateWorkflow() with
            {
                State = CaseLifecycleState.PrincipalCancelled,
                ClosureOutcome = request.Outcome
            });
        }

        Task<CaseWorkflowRecord> IReopenCase.ExecuteAsync(
            ReopenCaseRequest request,
            CancellationToken cancellationToken)
        {
            ThrowNextFailure();
            Reopenings.Add(request);
            ConsumeLease();
            return Task.FromResult(CreateWorkflow() with
            {
                State = request.Destination == CaseReopenDestination.Review
                    ? CaseLifecycleState.Review
                    : CaseLifecycleState.NotReady
            });
        }

        Task<CaseWorkflowRecord> IArchiveCase.ExecuteAsync(
            ArchiveCaseRequest request,
            CancellationToken cancellationToken)
        {
            ThrowNextFailure();
            Archives.Add(request);
            ConsumeLease();
            return Task.FromResult(CreateWorkflow() with
            {
                Archive = new(_now, request.Actor, request.Reason)
            });
        }
    }

    internal sealed partial class RecordingCaseDetailsStore :
        IAddCaseDocument,
        ISnapshotCaseVideo,
        ILogicallyRemoveDocument,
        ITagCaseImage,
        IUntagCaseImage,
        ISetCaseImageInReport,
        ICreateImageTag,
        IMarkAsOriginalReportStore,
        ISetDocumentType
    {
        /// <summary>The case's documents, when a test supplies them.</summary>
        public IReadOnlyList<CaseDocument> CaseDocuments { get; set; } = [];

        public List<AddCaseDocumentCommand> DocumentUploads { get; } = [];
        public List<SnapshotCaseVideoCommand> VideoSnapshots { get; } = [];
        public List<LogicallyRemoveDocumentCommand> DocumentRemovals { get; } = [];
        public List<TagCaseImageCommand> ImageTagsApplied { get; } = [];
        public List<UntagCaseImageCommand> ImageTagsRemoved { get; } = [];
        public List<SetCaseImageInReportCommand> ImagesSetInReport { get; } = [];
        public List<CreateImageTagCommand> ImageTagsCreated { get; } = [];
        public List<MarkAsOriginalReportCommand> OriginalReportMarks { get; } = [];
        public List<SetDocumentTypeCommand> DocumentTypeChanges { get; } = [];

        Task<AddCaseDocumentResult> IAddCaseDocument.ExecuteAsync(
            AddCaseDocumentCommand command,
            CancellationToken cancellationToken)
        {
            ThrowNextFailure();
            DocumentUploads.Add(command with { Content = command.Content.ToArray() });
            ConsumeLease();
            var documentId = Guid.NewGuid();
            var versionId = Guid.NewGuid();
            return Task.FromResult(new AddCaseDocumentResult(
                new(
                    Guid.NewGuid(),
                    CaseId,
                    documentId,
                    versionId,
                    command.SemanticRole,
                    command.Source,
                    command.SourceOccurrenceIdentity,
                    _now,
                    []),
                new(
                    versionId,
                    documentId,
                    1,
                    command.FileName,
                    command.MediaType,
                    command.Content.Length,
                    new string('c', 64),
                    DocumentCustodyStatus.Pending,
                    _now,
                    command.Actor.SubjectId,
                    true,
                    false,
                    null),
                IsReplay: false));
        }

        Task<AddCaseDocumentResult> ISnapshotCaseVideo.ExecuteAsync(
            SnapshotCaseVideoCommand command,
            CancellationToken cancellationToken)
        {
            ThrowNextFailure();
            VideoSnapshots.Add(command with { Content = command.Content.ToArray() });
            CaseVersion++;
            var documentId = Guid.NewGuid();
            var versionId = Guid.NewGuid();
            var fileName = VideoSnapshotPolicy.FileNameFor("walkaround.mp4", command.TimestampMs, command.MediaType);
            return Task.FromResult(new AddCaseDocumentResult(
                new(
                    Guid.NewGuid(),
                    CaseId,
                    documentId,
                    versionId,
                    DocumentSemanticRole.Image,
                    DocumentSource.StaffUpload,
                    VideoSnapshotPolicy.SourceOccurrenceIdentityFor(
                        command.VideoOccurrenceId,
                        command.TimestampMs,
                        command.OperationKey),
                    _now,
                    []),
                new(
                    versionId,
                    documentId,
                    1,
                    fileName,
                    VideoSnapshotPolicy.NormalizeImageMediaType(command.MediaType),
                    command.Content.Length,
                    new string('d', 64),
                    DocumentCustodyStatus.Confirmed,
                    _now,
                    command.Actor.SubjectId,
                    true,
                    false,
                    null),
                IsReplay: false));
        }

        Task ILogicallyRemoveDocument.ExecuteAsync(
            LogicallyRemoveDocumentCommand command,
            CancellationToken cancellationToken)
        {
            ThrowNextFailure();
            DocumentRemovals.Add(command);
            ConsumeLease();
            return Task.CompletedTask;
        }

        Task ISetDocumentType.ExecuteAsync(
            SetDocumentTypeCommand command,
            CancellationToken cancellationToken)
        {
            ThrowNextFailure();
            DocumentTypeChanges.Add(command);
            ConsumeLease();
            return Task.CompletedTask;
        }

        Task ITagCaseImage.ExecuteAsync(
            TagCaseImageCommand command,
            CancellationToken cancellationToken)
        {
            ThrowNextFailure();
            ImageTagsApplied.Add(command);
            ConsumeLease();
            return Task.CompletedTask;
        }

        Task IUntagCaseImage.ExecuteAsync(
            UntagCaseImageCommand command,
            CancellationToken cancellationToken)
        {
            ThrowNextFailure();
            ImageTagsRemoved.Add(command);
            ConsumeLease();
            return Task.CompletedTask;
        }

        Task ISetCaseImageInReport.ExecuteAsync(
            SetCaseImageInReportCommand command,
            CancellationToken cancellationToken)
        {
            ThrowNextFailure();
            ImagesSetInReport.Add(command);
            ConsumeLease();
            return Task.CompletedTask;
        }

        Task<CreateImageTagResult> ICreateImageTag.ExecuteAsync(
            CreateImageTagCommand command,
            CancellationToken cancellationToken)
        {
            ThrowNextFailure();
            ImageTagsCreated.Add(command);
            return Task.FromResult(new CreateImageTagResult(
                new ImageTag(Guid.NewGuid(), command.Name, command.Colour, IsBuiltIn: false, Version: 1),
                IsReplay: false));
        }

        Task<OriginalReportRecorded> IMarkAsOriginalReportStore.MarkAsOriginalReportAsync(
            MarkAsOriginalReportCommand command,
            OriginalReportReading? reading,
            CancellationToken cancellationToken)
        {
            ThrowNextFailure();
            OriginalReportMarks.Add(command);
            ConsumeLease();
            var document = CaseDocuments.Single(value =>
                value.Occurrences.Any(occurrence => occurrence.Id == command.DocumentOccurrenceId));
            var occurrence = document.Occurrences.Single(value => value.Id == command.DocumentOccurrenceId);
            var version = document.Versions.Single(value => value.Id == occurrence.VersionId);
            CaseDocuments = CaseDocuments
                .Select(value => value.Id == document.Id
                    ? value with
                    {
                        Occurrences = value.Occurrences
                            .Select(item => item.Id == occurrence.Id
                                ? item with { SemanticRole = DocumentSemanticRole.AuditReport }
                                : item)
                            .ToArray()
                    }
                    : value)
                .ToArray();
            return Task.FromResult(new OriginalReportRecorded(
                command.CaseId,
                occurrence.Id,
                version.FileName,
                command.ExpectedVersion + 1));
        }
    }

    internal sealed partial class RecordingCaseDetailsStore :
        IGetAssessmentAccess,
        IGetAssessmentWorkspace,
        ICaseReportSnapshotSource,
        ICaseWorkspaceStore
    {
        public int MetadataReads { get; private set; }

        Task<SaveCaseWorkspaceResult> ICaseWorkspaceStore.SaveAsync(
            SaveCaseWorkspaceRequest request,
            CancellationToken cancellationToken,
            IReadOnlyList<SignOffEngineerProfile>? signOffProfiles) =>
            ((ISaveCaseWorkspace)this).ExecuteAsync(request, cancellationToken);

        /// <summary>The Engineer's Value the Case holds, for a test that needs one saved.</summary>
        public string? EngineerValue { get; set; }

        /// <summary>Whether Experian recorded a previous total loss on this work.</summary>
        public bool HistoryCheckPreviousTotalLoss { get; set; }

        /// <summary>Further assessment values the Case holds, recorded by staff, for a test that needs them.</summary>
        public Dictionary<string, string> AssessmentFields { get; } = new(StringComparer.Ordinal);

        private CaseAssessmentProjection EngineeringAssessment() => new(
            CaseId, "QDOS3100042", CaseVersion, State, null,
            [new(AssessmentVocabulary.ReportDate, "2031-05-06", ActorKind.Staff,
                "recorded-engineer", _now),
             .. EngineerValue is null
                ? Array.Empty<AssessmentFieldValue>()
                : [new AssessmentFieldValue(AssessmentVocabulary.ValueEngineer, EngineerValue, ActorKind.Staff,
                    "recorded-engineer", _now)],
             .. AssessmentFields.Select(field => new AssessmentFieldValue(
                 field.Key, field.Value, ActorKind.Staff, "recorded-engineer", _now))],
            [], new("AB12CDE", null, null, null, null, null, "tbc", null, DateOnly.FromDateTime(_now.UtcDateTime), null,
                null, "Case claimant", "CLM-42"))
        {
            HistoryCheckPreviousTotalLoss = HistoryCheckPreviousTotalLoss
        };

        Task<AssessmentAccessState?> IGetAssessmentAccess.ExecuteAsync(
            GetAssessmentAccessQuery query, CancellationToken cancellationToken) =>
            Task.FromResult<AssessmentAccessState?>(new(State));

        Task<AssessmentWorkspace?> IGetAssessmentWorkspace.ExecuteAsync(
            GetAssessmentWorkspaceQuery query, CancellationToken cancellationToken) =>
            Task.FromResult<AssessmentWorkspace?>(AssessmentWorkspaceTestData.Create(EngineeringAssessment()) with
            {
                Data = DataOverride ?? CreateData(),
                LatestVehicleObservation = VehicleLookupEvidence?.LatestObservation
            });

        Task<CaseReportFreezeInputs?> ICaseReportSnapshotSource.GetAsync(
            Guid caseId, ActionActor actor, CaseWorkSelector work, ReportProjectionReuse? reuse, CancellationToken cancellationToken)
        {
            MetadataReads++;
            var assessment = EngineeringAssessment();
            return Task.FromResult<CaseReportFreezeInputs?>(new CaseReportFreezeInputs(
                new(assessment, assessment.Reference, [], null, [], []),
                // The Case's own Engineer, whose absence is a report blocker (#1213 ruling 3).
                new(assessment, null, AssignedEngineerId, [], null, null, [], new Dictionary<Guid, Pegasus.Core.Documents.DocumentVersion>()),
                assessment.Reference, CaseVersion));
        }

        public List<HeartbeatCaseEditLeaseRequest> LeaseHeartbeats { get; } = [];
        public List<ReleaseCaseEditLeaseRequest> LeaseReleases { get; } = [];

        Task<CaseEditLease> ILeaseCaseForEdit.HeartbeatAsync(
            HeartbeatCaseEditLeaseRequest request,
            CancellationToken cancellationToken)
        {
            ThrowNextFailure();
            LeaseHeartbeats.Add(request);
            return Task.FromResult(new CaseEditLease(
                request.CaseId,
                request.LeaseToken,
                request.Actor.SubjectId,
                CaseVersion,
                _now.AddMinutes(5)));
        }

        Task ILeaseCaseForEdit.ReleaseAsync(
            ReleaseCaseEditLeaseRequest request,
            CancellationToken cancellationToken)
        {
            ThrowNextFailure();
            LeaseReleases.Add(request);
            _leaseHolder = null;
            _leaseOperationKey = null;
            return Task.CompletedTask;
        }
    }

    internal sealed partial class RecordingCaseDetailsStore :
        ICreateCaseTask,
        IAssignCaseTask,
        ICompleteCaseTask,
        ICancelCaseTask,
        ILinkReportEvidence,
        IUnlinkReportEvidence
    {
        public List<CreateCaseTaskRequest> TaskCreations { get; } = [];
        public List<AssignCaseTaskRequest> TaskAssignments { get; } = [];
        public List<CompleteCaseTaskRequest> TaskCompletions { get; } = [];
        public List<CancelCaseTaskRequest> TaskCancellations { get; } = [];
        public List<LinkReportEvidenceRequest> EvidenceLinks { get; } = [];
        public List<UnlinkReportEvidenceRequest> EvidenceUnlinks { get; } = [];

        Task<CaseTaskRecord> ICreateCaseTask.ExecuteAsync(
            CreateCaseTaskRequest request,
            CancellationToken cancellationToken)
        {
            ThrowNextFailure();
            TaskCreations.Add(request);
            ConsumeLease();
            var waits = request.ScheduledStage is { } scheduled
                && !CaseTaskSchedule.IsReached(scheduled, State);
            return Task.FromResult(TaskRecord(
                request.TaskId,
                request.Description,
                request.AssigneeId,
                waits ? CaseTaskState.Scheduled : CaseTaskState.Open,
                1,
                request.ScheduledStage,
                request.TakesOverNextAction));
        }

        Task<CaseTaskRecord> IAssignCaseTask.ExecuteAsync(
            AssignCaseTaskRequest request,
            CancellationToken cancellationToken)
        {
            ThrowNextFailure();
            TaskAssignments.Add(request);
            ConsumeLease();
            return Task.FromResult(TaskRecord(request.TaskId, "task", request.AssigneeId, CaseTaskState.Open, request.ExpectedTaskVersion + 1));
        }

        Task<CaseTaskRecord> ICompleteCaseTask.ExecuteAsync(
            CompleteCaseTaskRequest request,
            CancellationToken cancellationToken)
        {
            ThrowNextFailure();
            TaskCompletions.Add(request);
            ConsumeLease();
            return Task.FromResult(TaskRecord(request.TaskId, "task", null, CaseTaskState.Completed, request.ExpectedTaskVersion + 1));
        }

        Task<CaseTaskRecord> ICancelCaseTask.ExecuteAsync(
            CancelCaseTaskRequest request,
            CancellationToken cancellationToken)
        {
            ThrowNextFailure();
            TaskCancellations.Add(request);
            ConsumeLease();
            return Task.FromResult(TaskRecord(request.TaskId, "task", null, CaseTaskState.Cancelled, request.ExpectedTaskVersion + 1));
        }

        Task<LinkReportEvidenceResult> ILinkReportEvidence.ExecuteAsync(
            LinkReportEvidenceRequest request,
            CancellationToken cancellationToken)
        {
            ThrowNextFailure();
            EvidenceLinks.Add(request);
            ConsumeLease();
            return Task.FromResult(new LinkReportEvidenceResult(CreateWorkflow(), []));
        }

        Task<CaseWorkflowRecord> IUnlinkReportEvidence.ExecuteAsync(
            UnlinkReportEvidenceRequest request,
            CancellationToken cancellationToken)
        {
            ThrowNextFailure();
            EvidenceUnlinks.Add(request);
            ConsumeLease();
            return Task.FromResult(CreateWorkflow());
        }

        private CaseTaskRecord TaskRecord(
            Guid taskId,
            string description,
            Guid? assigneeId,
            CaseTaskState state,
            long version,
            CaseLifecycleState? scheduledStage = null,
            bool takesOverNextAction = false) =>
            new(taskId, CaseId, description, assigneeId, state, version, CaseVersion + 1, scheduledStage, takesOverNextAction);
    }

    internal sealed partial class RecordingCaseDetailsStore
    {
        /// <summary>The Case type the summary reports; a plain Inspection unless a test says otherwise.</summary>
        public CaseType SummaryCaseType { get; init; } = CaseType.Inspection;

        /// <summary>The retained standalone Audit evidence, when intake supplied one.</summary>
        public Guid? StandaloneAuditEvidenceId { get; init; }

        /// <summary>The Principal and Claim source records' notes the Case reads live.</summary>
        public CaseRecordNotes RecordNotes { get; init; } = new(null, null);

        /// <summary>The Claim Source rule the Case's frame carries, when a test names one.</summary>
        public CaseAuditLimit? AuditLimit { get; init; }

        /// <summary>The hold's review date the workflow reports.</summary>
        public DateOnly? HoldReviewOn { get; set; }

        /// <summary>The reason the hold was placed with, as the workflow reports it.</summary>
        public string? HoldReason { get; set; }

        /// <summary>Whether the hold is the repair invoice hold, as the workflow reports it.</summary>
        public bool HoldAwaitsRepairInvoice { get; set; }
    }

    internal sealed partial class RecordingCaseDetailsStore : IRequestVehicleLookup
    {
        public List<RequestVehicleLookupCommand> LookupRequests { get; } = [];

        /// <summary>The case's recorded vehicle lookups, when a test supplies them.</summary>
        public CaseVehicleEvidence? VehicleLookupEvidence { get; init; }

        /// <summary>
        /// Drops the vehicle values from the projection, so the section renders
        /// the state a case with no registration is actually in.
        /// </summary>
        public bool OmitVehicleValues { get; init; }

        Task<RequestedVehicleLookup> IRequestVehicleLookup.ExecuteAsync(
            RequestVehicleLookupCommand command,
            CancellationToken cancellationToken)
        {
            ThrowNextFailure();
            LookupRequests.Add(command);
            ConsumeLease();
            return Task.FromResult(new RequestedVehicleLookup(
                Guid.NewGuid(),
                CaseId,
                command.Registration,
                VehicleLookupWorkState.Pending,
                CaseVersion + 1,
                IsReplay: false));
        }
    }

    internal sealed partial class RecordingCaseDetailsStore :
        IAssignCaseEngineer,
        ICreateLinkedReplacement
    {
        public List<AssignCaseEngineerRequest> EngineerAssignments { get; } = [];
        public List<CreateLinkedReplacementRequest> LinkedReplacements { get; } = [];

        Task<CaseWorkflowRecord> IAssignCaseEngineer.ExecuteAsync(
            AssignCaseEngineerRequest request,
            CancellationToken cancellationToken)
        {
            ThrowNextFailure();
            EngineerAssignments.Add(request);
            ConsumeLease();
            return Task.FromResult(CreateWorkflow() with
            {
                AssignedEngineerId = request.EngineerId,
                State = CaseLifecycleState.ReportPreparation
            });
        }

        Task<CaseAcceptanceOutcome> ICreateLinkedReplacement.ExecuteAsync(
            CreateLinkedReplacementRequest request,
            CancellationToken cancellationToken)
        {
            ThrowNextFailure();
            LinkedReplacements.Add(request);
            ConsumeLease();
            var replacementId = Guid.NewGuid();
            return Task.FromResult(new CaseAcceptanceOutcome(
                new(replacementId, request.ReplacementPrincipalCode, 2031, 1, $"{request.ReplacementPrincipalCode}3100001"),
                CaseInitialState.NotReady,
                CaseCustodyState.Pending,
                Guid.NewGuid(),
                IsDuplicate: false));
        }
    }

    /// <summary>
    /// Generate report as the page calls it: each request is recorded, and
    /// <see cref="During"/> lets a test observe the Case while the generation
    /// runs. By default the artifact is left Pending, so nothing is
    /// confirmed; <see cref="Outcome"/> answers otherwise,
    /// <see cref="Generation"/> is the generation it answers with, and
    /// <see cref="Failure"/> throws instead of answering. Each custody batch
    /// the caller opens is counted, and each request records how many were
    /// open when it ran.
    /// </summary>
    internal sealed class RecordingGenerateReport : IGenerateCaseReport
    {
        public List<GenerateCaseReportRequest> Requests { get; } = [];

        /// <summary>How many batches were open when each of <see cref="Requests"/> ran.</summary>
        public List<int> BatchDepthAtRequest { get; } = [];

        /// <summary>The batches begun and not yet disposed.</summary>
        public int OpenBatches { get; private set; }

        public int BatchesClosed { get; private set; }

        public Action? During { get; init; }

        public CaseReportGenerationOutcome Outcome { get; init; } = CaseReportGenerationOutcome.Pending;

        public CaseReportGenerationRecord? Generation { get; init; }

        public Exception? Failure { get; init; }

        public Task<CaseReportGenerationResult> ExecuteAsync(
            GenerateCaseReportRequest request,
            CancellationToken cancellationToken)
        {
            Requests.Add(request);
            BatchDepthAtRequest.Add(OpenBatches);
            During?.Invoke();
            if (Failure is not null)
            {
                throw Failure;
            }
            return Task.FromResult(new CaseReportGenerationResult(Outcome, Generation, []));
        }

        public IAsyncDisposable BeginBatch()
        {
            OpenBatches++;
            return new Batch(this);
        }

        private sealed class Batch(RecordingGenerateReport generator) : IAsyncDisposable
        {
            public ValueTask DisposeAsync()
            {
                generator.OpenBatches--;
                generator.BatchesClosed++;
                return ValueTask.CompletedTask;
            }
        }
    }

    internal sealed partial class RecordingCaseDetailsStore : IGetCaseTasksSection
    {
        /// <summary>The tasks the Tasks section reads, in the order the store lists them.</summary>
        public List<CaseTaskRecord> Tasks { get; } = [];

        /// <summary>The enabled staff the Tasks section reads: the Assign choices and the assignees it names.</summary>
        public List<CaseEngineerChoice> TaskStaff { get; } = [];

        Task<CaseTasksSection?> IGetCaseTasksSection.ExecuteAsync(
            GetCaseSectionQuery query,
            CancellationToken cancellationToken) =>
            Task.FromResult<CaseTasksSection?>(query.CaseId == CaseId
                ? new(
                    query.Frame ?? FocusedFrame(),
                    [.. Tasks],
                    TaskStaff
                        .Where(staff => Tasks.Exists(task => task.AssigneeId == staff.StaffId))
                        .ToDictionary(staff => staff.StaffId, staff => staff.DisplayName),
                    [.. TaskStaff])
                : null);
    }
}
