namespace Pegasus.Infrastructure.Persistence;

internal sealed class CaseWorkflowEntity : IApplicationManagedConcurrencyToken
{
    public Guid CaseId { get; set; }
    public CaseEntity Case { get; set; } = null!;
    public required string State { get; set; }
    public string? PreHoldState { get; set; }
    // The current hold: when it was placed and the optional review date; both null outside Held.
    public DateTimeOffset? HeldAtUtc { get; set; }
    public DateOnly? HoldReviewOn { get; set; }
    // The reason the current hold was placed with, trimmed; cleared with the hold.
    public string? HoldReason { get; set; }
    // The hold waits for the repair invoice, and a confirmed Repair invoice
    // releases it; only a held Case carries it, and it clears with the hold.
    public bool HoldAwaitsRepairInvoice { get; set; }
    // When State last changed, so Review and Held ageing count from the transition.
    public DateTimeOffset? StateEnteredAtUtc { get; set; }
    public Guid? AssignedEngineerId { get; set; }
    // When the Engineer marked the garage authorised on a Garage authorisation
    // and invoice Audit; null until then and after Undo. Who did it is
    // the workflow event's actor.
    public DateTimeOffset? GarageAuthorisedAtUtc { get; set; }
    public Guid? SignOffEngineerId { get; set; }
    public Guid? ReportApprovalId { get; set; }
    public CaseReportApprovalEntity? ReportApproval { get; set; }
    public Guid? ReportSentEvidenceId { get; set; }
    public CaseReportSentEvidenceEntity? ReportSentEvidence { get; set; }
    public CaseDueWorkEntity? DueWork { get; set; }
    public string? ClosureOutcome { get; set; }
    // Whether a CaseQueries row is open; written only by CaseQueryLedger with the rows.
    public bool HasOpenQuery { get; set; }
    public Guid? ReplacementCaseId { get; set; }
    public CaseEntity? ReplacementCase { get; set; }
    public Guid? OriginalCaseId { get; set; }
    public CaseEntity? OriginalCase { get; set; }
    public DateTimeOffset? ArchivedAtUtc { get; set; }
    public string? ArchivedByKind { get; set; }
    public string? ArchivedBySubjectId { get; set; }
    public string? ArchivedByRolesJson { get; set; }
    public string? ArchiveReason { get; set; }
    public long Version { get; set; }
    public long EditLeaseGeneration { get; set; }
    // Server-only, short-lived replay recovery material; never project, log, or copy to history.
    public string? EditLeaseToken { get; set; }
    public string? EditLeaseTokenHash { get; set; }
    public string? EditLeaseRequestHash { get; set; }
    public string? EditLeaseHolder { get; set; }
    public string? EditLeaseHolderKind { get; set; }
    public string? EditLeaseOperationKey { get; set; }
    public DateTimeOffset? EditLeaseExpiresAtUtc { get; set; }

    /// <summary>
    /// The version the last write of the holder's connector left, while the lease stands: a write
    /// from the holder's own window that read an older one is refused
    /// (<see cref="Pegasus.Core.Workflow.CaseEditAuthority.RequireWriteVersion"/>).
    /// </summary>
    public long? EditLeaseConnectorVersion { get; set; }

    /// <summary>The lease the current write proved is being used through the holder's connector. Not stored.</summary>
    internal bool LeaseProvenViaConnector { get; set; }
    // The one request to edit against the lease: who asked, which holder they
    // asked, and the answer; null answer while unanswered. Cleared by Done and by a claim that
    // changes the holder, never by the holder's own save, which ends and re-claims the lease.
    public Guid? EditRequestId { get; set; }
    public string? EditRequesterKind { get; set; }
    public string? EditRequester { get; set; }
    public string? EditRequestHolder { get; set; }
    public string? EditRequestOperationKey { get; set; }
    public DateTimeOffset? EditRequestedAtUtc { get; set; }
    public string? EditRequestAnswer { get; set; }
    public Guid ConcurrencyToken { get; set; }
}

/// <summary>
/// One query on a Case: a tagged post-report e-mail (its receipt) or a
/// staff-logged query (channel and details). Open while ClosedAtUtc is null.
/// Only <see cref="CaseQueryLedger"/> writes rows.
/// </summary>
internal sealed class CaseQueryEntity
{
    public Guid Id { get; set; }
    public Guid CaseId { get; set; }
    public CaseWorkflowEntity Workflow { get; set; } = null!;
    public required string Source { get; set; }
    public Guid? IntakeReceiptId { get; set; }
    public string? Channel { get; set; }
    public string? Details { get; set; }
    public DateTimeOffset RaisedAtUtc { get; set; }
    public required string RaisedByKind { get; set; }
    public required string RaisedBySubjectId { get; set; }
    public required string RaisedOperationKey { get; set; }
    public string? ClosedAs { get; set; }
    public DateTimeOffset? ClosedAtUtc { get; set; }
    public string? ClosedByKind { get; set; }
    public string? ClosedBySubjectId { get; set; }
    public Guid? ResolvedByMailOperationId { get; set; }
    // Unassigned until taken or assigned. Only CaseQueryLedger writes these.
    public Guid? AssigneeStaffId { get; set; }
    public DateTimeOffset? AssignedAtUtc { get; set; }
}

internal sealed class CaseWorkflowEventEntity
{
    public Guid Id { get; set; }
    public Guid CaseId { get; set; }
    public CaseWorkflowEntity Workflow { get; set; } = null!;
    public required string EventType { get; set; }
    public required string OperationKey { get; set; }
    public required string RequestHash { get; set; }
    public required string ActorKind { get; set; }

    /// <summary>The member of staff acted through their connector.</summary>
    public bool ViaConnector { get; set; }

    public required string ActorSubjectId { get; set; }
    public required string ActorRolesJson { get; set; }
    public string? Reason { get; set; }
    public DateTimeOffset OccurredAtUtc { get; set; }
    public long BeforeVersion { get; set; }
    public long AfterVersion { get; set; }
    public string? ResultJson { get; set; }
}

internal sealed class CaseEditLeaseOperationEntity
{
    public Guid CaseId { get; set; }
    public CaseWorkflowEntity Workflow { get; set; } = null!;
    public required string OperationKey { get; set; }
    public required string OperationKind { get; set; }
    public required string RequestHash { get; set; }
    public required string ActorKind { get; set; }
    public required string ActorSubjectId { get; set; }
    public required string ActorRolesJson { get; set; }
    public DateTimeOffset CompletedAtUtc { get; set; }
    public long ResultVersion { get; set; }
    public string? ResultTokenHash { get; set; }
    public DateTimeOffset? ResultExpiresAtUtc { get; set; }
}

internal sealed class CaseReportApprovalEntity
{
    public Guid Id { get; set; }
    public Guid CaseId { get; set; }
    public required string ArtifactIdentity { get; set; }
    public required string ArtifactSha256 { get; set; }
    public required string ApprovedByKind { get; set; }
    public required string ApprovedBySubjectId { get; set; }
    public required string ApprovedByRolesJson { get; set; }
    public DateTimeOffset ApprovedAtUtc { get; set; }
}

internal sealed class CaseReportSentEvidenceEntity
{
    public Guid Id { get; set; }
    public Guid? CaseId { get; set; }
    public required string MailboxIdentity { get; set; }
    public required string SentFolderIdentity { get; set; }
    public required string ImmutableItemIdentity { get; set; }
    public required string InternetMessageIdentity { get; set; }
    public required string ConversationIdentity { get; set; }
    public required string ReplyChainIdentity { get; set; }
    public required string SourceOccurrenceIdentity { get; set; }
    public required string SourceSha256 { get; set; }
    public required string MimeSha256 { get; set; }
    public DateTimeOffset SentAtUtc { get; set; }
    public DateTimeOffset DiscoveredAtUtc { get; set; }
    public required string DiscoveredByKind { get; set; }
    public required string DiscoveredBySubjectId { get; set; }
    public required string RetentionOperationKey { get; set; }
    public required string RetentionRequestHash { get; set; }
    public DateTimeOffset? LinkedAtUtc { get; set; }
    public string? LinkedByKind { get; set; }
    public string? LinkedBySubjectId { get; set; }
    public string? LinkedByRolesJson { get; set; }
}

internal sealed class CaseDueWorkEntity : IApplicationManagedConcurrencyToken
{
    private DateTimeOffset? nextChaseAtUtc;

    public Guid CaseId { get; set; }
    public CaseWorkflowEntity Workflow { get; set; } = null!;
    public required string MissingMaterialReason { get; set; }
    public DateOnly? DueBy { get; set; }
    public bool DueBySetByStaff { get; set; }
    public required string State { get; set; }
    public DateTimeOffset? NextChaseAtUtc
    {
        get => nextChaseAtUtc;
        set
        {
            nextChaseAtUtc = value?.ToUniversalTime();
            NextChaseAtUtcTicks = nextChaseAtUtc?.UtcDateTime.Ticks;
        }
    }
    public long? NextChaseAtUtcTicks { get; private set; }
    public DateTimeOffset? HeldAtUtc { get; set; }
    public long? RemainingChaseIntervalTicks { get; set; }
    public string? MostRecentChannel { get; set; }
    public string? MostRecentOutcome { get; set; }
    public string? MostRecentNote { get; set; }
    public long Version { get; set; }
    public Guid ConcurrencyToken { get; set; }
}

internal sealed class CaseManualChaseEntity
{
    public Guid Id { get; set; }
    public Guid CaseId { get; set; }
    public CaseDueWorkEntity DueWork { get; set; } = null!;
    public required string OperationKey { get; set; }
    public required string RequestHash { get; set; }
    public required string ActorKind { get; set; }
    public required string ActorSubjectId { get; set; }
    public required string ActorRolesJson { get; set; }
    public required string Channel { get; set; }
    public required string TargetPartyOrAddress { get; set; }
    public DateTimeOffset AttemptedAtUtc { get; set; }
    public required string Outcome { get; set; }
    public string? Note { get; set; }
    public long ResultingVersion { get; set; }
}

internal sealed class CaseTaskEntity : IApplicationManagedConcurrencyToken
{
    public Guid Id { get; set; }
    public Guid CaseId { get; set; }
    public CaseWorkflowEntity Workflow { get; set; } = null!;
    public required string Description { get; set; }
    public Guid? AssigneeId { get; set; }
    public required string State { get; set; }
    public long Version { get; set; }
    public Guid ConcurrencyToken { get; set; }

    /// <summary>When the task was created: the instant of its <c>case_task_created</c> history.</summary>
    public required DateTimeOffset CreatedAtUtc { get; set; }

    /// <summary>
    /// The staff member who created the task, null for system work. Not a foreign key: a
    /// removed staff account keeps the tasks it created.
    /// </summary>
    public Guid? CreatedByStaffId { get; set; }

    /// <summary>
    /// The stage the task was scheduled for, a <c>CaseLifecycleState</c> name; null for a task
    /// made for no stage. The task is Scheduled until the Case reaches it.
    /// </summary>
    public string? ScheduledStage { get; set; }

    /// <summary>Whether the task, once open, is the Case's Next action in place of the computed step.</summary>
    public bool TakesOverNextAction { get; set; }
}

/// <summary>
/// A Case alert, raised by a member of staff or by a Principal's rule (exactly
/// one of the two). The ids are not foreign keys: a removed staff account or
/// rule keeps the alerts it raised.
/// </summary>
internal sealed class CaseAlertEntity
{
    public Guid Id { get; set; }
    public Guid CaseId { get; set; }
    public required string Text { get; set; }
    public Guid? RaisedByStaffId { get; set; }
    public Guid? RaisedByRuleId { get; set; }
    public DateTimeOffset RaisedAtUtc { get; set; }
    public Guid? CancelledByStaffId { get; set; }
    public DateTimeOffset? CancelledAtUtc { get; set; }
}

/// <summary>One member of staff's acknowledgement of one alert.</summary>
internal sealed class CaseAlertAcknowledgementEntity
{
    public Guid AlertId { get; set; }
    public Guid StaffId { get; set; }
    public DateTimeOffset AcknowledgedAtUtc { get; set; }
}

/// <summary>
/// A pinned Case note. A note is an append-only workflow event, so its pin is a
/// row of its own, removed when the note is unpinned.
/// </summary>
internal sealed class CaseNotePinEntity
{
    public Guid NoteId { get; set; }
    public Guid CaseId { get; set; }

    /// <summary>The member of staff who pinned it, or null when a Principal's rule did (<see cref="PinnedByRuleId"/>).</summary>
    public Guid? PinnedByStaffId { get; set; }
    public Guid? PinnedByRuleId { get; set; }
    public DateTimeOffset PinnedAtUtc { get; set; }
}
