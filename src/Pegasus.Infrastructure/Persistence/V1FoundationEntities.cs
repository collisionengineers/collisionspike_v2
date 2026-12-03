namespace Pegasus.Infrastructure.Persistence;

internal sealed class UserExternalCredentialEntity : IApplicationManagedConcurrencyToken
{
    public Guid Id { get; set; }
    public required string Provider { get; set; }
    public Guid UserId { get; set; }
    public required string NormalizedAccountKey { get; set; }
    public bool Enabled { get; set; }
    public long CredentialGeneration { get; set; }
    public required string ProtectedCredential { get; set; }
    public required string UpdatedBy { get; set; }
    public DateTimeOffset UpdatedAtUtc { get; set; }
    public long Version { get; set; }
    public Guid ConcurrencyToken { get; set; }
}

/// <summary>
/// One integration's login: its values protected with the
/// Web host's key ring under the row's <see cref="Generation"/>, never in
/// plain text. An empty <see cref="ProtectedLogin"/> is a login not set.
/// </summary>
internal sealed class IntegrationLoginEntity : IApplicationManagedConcurrencyToken
{
    public required string Id { get; set; }
    public required string ProtectedLogin { get; set; }

    /// <summary>A Brego sign-in that waits for the code Brego e-mailed, protected under its own purpose until it expires.</summary>
    public string? ProtectedPendingLink { get; set; }
    public DateTimeOffset? PendingLinkExpiresAtUtc { get; set; }
    public long Generation { get; set; }
    public required string UpdatedBy { get; set; }
    public DateTimeOffset UpdatedAtUtc { get; set; }
    public long Version { get; set; }
    public Guid ConcurrencyToken { get; set; }
}

internal sealed class StaffMailSendOperationEntity : IApplicationManagedConcurrencyToken
{
    public Guid Id { get; set; }

    /// <summary>Who sent it: a member of staff or the Automation Actor.</summary>
    public Pegasus.Core.Identity.ActorKind ActorKind { get; set; }
    public required string ActorSubjectId { get; set; }

    /// <summary>The member of staff sent it through their connector.</summary>
    public bool ViaConnector { get; set; }

    public Guid MailboxId { get; set; }
    public long MailboxGeneration { get; set; }
    public required string OperationKey { get; set; }
    public required string PayloadHash { get; set; }
    public Pegasus.Core.Operations.StaffMailPurpose Purpose { get; set; }
    public Guid ContextId { get; set; }
    public long ContextVersion { get; set; }

    /// <summary>
    /// The other work's report generation a Case report send also carries, at
    /// its frozen version (operator, 12 October 2026); null on any other send.
    /// </summary>
    public Guid? SecondContextId { get; set; }
    public long? SecondContextVersion { get; set; }
    public Pegasus.Core.Operations.StaffMailComposeMode ComposeMode { get; set; }
    public Guid? OriginalRetainedMessageId { get; set; }
    public string? OriginalImmutableMessageId { get; set; }
    public string? OriginalInternetMessageId { get; set; }
    public string? OriginalConversationId { get; set; }
    /// <summary>The reply's "Also resolve query" tick: the Case's open queries resolve on observed Sent.</summary>
    public bool ResolvesCaseQueries { get; set; }
    public required string RecipientsJson { get; set; }
    public required string Subject { get; set; }
    public required string Body { get; set; }
    public required string AttachmentsJson { get; set; }
    public Pegasus.Core.Operations.StaffMailState State { get; set; }
    public Pegasus.Core.Operations.StaffMailAttemptStage? AttemptStage { get; set; }
    public string? DraftImmutableId { get; set; }
    public string? ProtectedUploadSession { get; set; }
    public DateTimeOffset? UploadSessionExpiresAtUtc { get; set; }
    public required string CorrelationMarker { get; set; }
    public DateTimeOffset CreatedAtUtc { get; set; }
    public DateTimeOffset RequestedAtUtc { get; set; }
    public DateTimeOffset? LastAttemptAtUtc { get; set; }
    public DateTimeOffset? SubmittedAtUtc { get; set; }
    public string? ObservedSentImmutableMessageId { get; set; }
    public DateTimeOffset? ProviderSentAtUtc { get; set; }
    public DateTimeOffset? ObservedSentAtUtc { get; set; }
    public string? LastError { get; set; }
    public string? ReconciliationContinuation { get; set; }

    /// <summary>
    /// What a report send recorded: staff's answers, the holds they ticked, a Stop they
    /// overrode and the after-send list (ReportDispatchRecord). Null for other purposes.
    /// </summary>
    public string? ReportDispatchJson { get; set; }

    /// <summary>
    /// The tidy of the answered instruction after a confirmed report send:
    /// null while due, then Moved, AlreadyMoved, MessageMissing or Failed (the third
    /// failed attempt).
    /// </summary>
    public string? InstructionMoveState { get; set; }
    public int InstructionMoveAttempts { get; set; }
    public DateTimeOffset? InstructionMovedAtUtc { get; set; }
    public string? InstructionMoveFailureCode { get; set; }

    /// <summary>
    /// The send's Delete case correspondence tick: once the Sent item is
    /// observed, the Worker moves the Case's received e-mails to Deleted Items.
    /// </summary>
    public bool TidiesCaseCorrespondence { get; set; }

    /// <summary>
    /// The tidy of the Case's received e-mails after a ticked send is confirmed:
    /// null while due, then Done, or Failed (the third failed run).
    /// </summary>
    public string? CorrespondenceMoveState { get; set; }
    public int CorrespondenceMoveAttempts { get; set; }
    public DateTimeOffset? CorrespondenceMovedAtUtc { get; set; }
    public string? CorrespondenceMoveFailureCode { get; set; }
    public long Version { get; set; }
    public Guid ConcurrencyToken { get; set; }
}

internal sealed class ValuationPresetEntity : IApplicationManagedConcurrencyToken
{
    public Guid Id { get; set; }
    public required string Label { get; set; }
    public decimal SuggestedAmount { get; set; }
    public bool Active { get; set; }

    /// <summary>
    /// Set when the preset was removed from the maintained list. The row is
    /// kept so history and recorded valuations that name it stay readable.
    /// </summary>
    public DateTimeOffset? RemovedAtUtc { get; set; }
    public required string UpdatedBy { get; set; }
    public DateTimeOffset UpdatedAtUtc { get; set; }
    public long Version { get; set; }
    public Guid ConcurrencyToken { get; set; }
}

/// <summary>A shared Case list column preset. Removal is soft and frees the name.</summary>
internal sealed class CaseListPresetEntity : IApplicationManagedConcurrencyToken
{
    public Guid Id { get; set; }
    public required string Name { get; set; }

    /// <summary>The preset's column keys as a JSON array, in catalogue order.</summary>
    public required string ColumnKeysJson { get; set; }
    public DateTimeOffset? RemovedAtUtc { get; set; }
    public required string UpdatedBy { get; set; }
    public DateTimeOffset UpdatedAtUtc { get; set; }
    public long Version { get; set; }
    public Guid ConcurrencyToken { get; set; }
}

/// <summary>SQL Server's <c>JSON_VALUE</c>, so a report figure is read without loading its whole frozen snapshot.</summary>
internal static class SqlJson
{
    public static string? Value(string json, string path) =>
        throw new NotSupportedException("JSON_VALUE runs only in a database query.");
}

internal sealed class LabourRateCardEntity : IApplicationManagedConcurrencyToken
{
    public Guid Id { get; set; }
    public required string Label { get; set; }
    public decimal PanelRate { get; set; }
    public long Version { get; set; }
    public required string UpdatedBy { get; set; }
    public DateTimeOffset UpdatedAtUtc { get; set; }
    public Guid ConcurrencyToken { get; set; }
}

internal sealed class AppliedValuationSnapshotEntity
{
    public Guid Id { get; set; }
    public Guid WorkId { get; set; }
    public required string SnapshotJson { get; set; }
    public required string CalculationPolicyVersion { get; set; }
    public required string GeneratedByKind { get; set; }
    public required string GeneratedBySubjectId { get; set; }
    public required string SnapshotHash { get; set; }
    public decimal AcceptedEngineerValue { get; set; }
    public required string AcceptedBy { get; set; }
    public DateTimeOffset AcceptedAtUtc { get; set; }
    public required string Reason { get; set; }
    public required string PolicyVersion { get; set; }
}

/// <summary>
/// The calculation an applied valuation recorded, as columns: the query form
/// of the snapshot's JSON, which stays the immutable record the hash covers.
/// One row per snapshot, written with it.
/// </summary>
internal sealed class AppliedValuationCalculationEntity
{
    public Guid SnapshotId { get; set; }
    public long CaseVersion { get; set; }
    public Guid GuideValuationId { get; set; }
    public DateTimeOffset GuideValuationStampUtc { get; set; }
    public decimal GuideRetailValue { get; set; }
    public bool CommercialVatApplied { get; set; }
    public decimal CommercialVatAmount { get; set; }
    public decimal ValueIncludingVat { get; set; }
    public decimal? PriorTotalLossPercentage { get; set; }
    public decimal PriorTotalLossAmount { get; set; }
    public decimal AdditionsTotal { get; set; }
    public decimal ConditionDeduction { get; set; }
    public decimal Proposal { get; set; }
}

/// <summary>
/// One addition of an applied valuation, in its recorded order: the preset
/// identity and version it was applied at (empty for a custom addition), the
/// label and suggestion it carried, and the amount chosen.
/// </summary>
internal sealed class AppliedValuationAdditionEntity
{
    public Guid SnapshotId { get; set; }
    public int Ordinal { get; set; }
    public Guid PresetId { get; set; }
    public long PresetVersion { get; set; }
    public required string Label { get; set; }
    public decimal? SuggestedAmount { get; set; }
    public decimal Amount { get; set; }
}

internal sealed class GlassRepairEstimateSessionEntity : IApplicationManagedConcurrencyToken
{
    public Guid Id { get; set; }
    public Guid CaseId { get; set; }
    public Guid UserId { get; set; }
    public long CredentialGeneration { get; set; }
    public required string NormalizedAccountKey { get; set; }
    public string? ActiveAccountKey { get; set; }
    public required string OperationKey { get; set; }
    public Pegasus.Core.Assessment.GlassRepairEstimateSessionState State { get; set; }
    public DateTimeOffset CreatedAtUtc { get; set; }
    public DateTimeOffset UpdatedAtUtc { get; set; }
    public string? ProviderVehicleId { get; set; }
    public string? EreId { get; set; }
    public required string CallbackDigest { get; set; }
    public DateTimeOffset? CallbackConsumedAtUtc { get; set; }
    public required string ProtectedSession { get; set; }
    public string? ResultArtifactsJson { get; set; }
    // The rebuild of an outside repair spec this session runs, as JSON; null for an ordinary launch.
    public string? BuildJson { get; set; }
    // How the member of staff UserId names runs the session: Staff in the Glass's window, Automation through their connector.
    public string OwnerKind { get; set; } = GlassSessionOwner.Staff;
    // What a connector's session has done, as JSON; null for a session in the Glass's window.
    public string? AutomationJson { get; set; }
    public string? LastError { get; set; }
    public long Version { get; set; }
    public Guid ConcurrencyToken { get; set; }
}

/// <summary>The values of <see cref="GlassRepairEstimateSessionEntity.OwnerKind"/>.</summary>
internal static class GlassSessionOwner
{
    public const string Staff = nameof(Pegasus.Core.Identity.ActorKind.Staff);
    public const string Automation = nameof(Pegasus.Core.Identity.ActorKind.Automation);
}

internal sealed class CaseReportGenerationEntity
{
    public Guid Id { get; set; }
    public Guid CaseId { get; set; }
    // The work the report was made from; its snapshot, currency and
    // staleness are per work.
    public Guid WorkId { get; set; }
    public CaseWorkEntity Work { get; set; } = null!;
    public long CaseVersion { get; set; }
    public required string SnapshotHash { get; set; }
    public required string SnapshotJson { get; set; }
    public required string TemplateVersion { get; set; }
    public required string RendererVersion { get; set; }
    public required string State { get; set; }
    public DateTimeOffset GeneratedAtUtc { get; set; }
    public long Version { get; set; }
    public Guid? SupersededById { get; set; }
    // An initial report: a Garage authorisation and invoice Audit's report
    // before its repair invoice, whose sends are counted nowhere. Set from
    // the snapshot when the generation is created.
    public bool IsInitial { get; set; }
}

internal sealed class GeneratedCaseArtifactEntity
{
    public Guid Id { get; set; }
    public Guid GenerationId { get; set; }
    public Guid? VersionId { get; set; }
    public required string Kind { get; set; }
    public string? Sha256 { get; set; }
    public required string State { get; set; }
    public required string OperationKey { get; set; }
    public string? FailureCode { get; set; }
}

internal sealed class RetainedInstructionAnalysisEntity
{
    public Guid Id { get; set; }
    public Guid IntakeReceiptId { get; set; }
    public Guid IntakeAssetId { get; set; }
    public required string SourceSha256 { get; set; }
    public required string OperationKey { get; set; }
    public required string State { get; set; }
    public long ExpectedReceiptVersion { get; set; }
    public DateTimeOffset CompletedAtUtc { get; set; }
}

internal sealed class IntakeSourceCandidateEntity
{
    public Guid Id { get; set; }
    public Guid AnalysisId { get; set; }
    public Guid? DocumentVersionId { get; set; }
    public Guid? IntakeAssetId { get; set; }
    public required string SourceSha256 { get; set; }
    public int Occurrence { get; set; }
    public required string DocumentRole { get; set; }
    public required string Field { get; set; }
    public string? PartyRole { get; set; }
    public string? ReferenceRole { get; set; }
    public string? RawValue { get; set; }
    public string? NormalizedValue { get; set; }
    public string? Unit { get; set; }
    public string? Currency { get; set; }
    public required string LocatorJson { get; set; }
    public required string ReaderKey { get; set; }
    public required string ReaderVersion { get; set; }
    public required string PolicyKey { get; set; }
    public required string PolicyVersion { get; set; }
    public required string Disposition { get; set; }
}

internal sealed class IntakeOcrOperationEntity : IApplicationManagedConcurrencyToken
{
    public Guid Id { get; set; }
    public Guid IntakeAssetId { get; set; }
    public required string SourceSha256 { get; set; }
    public required string QualifiedPagesJson { get; set; }
    public required string OperationKey { get; set; }
    public required string State { get; set; }
    public string? ProviderOperationId { get; set; }
    public string? ResponseSha256 { get; set; }
    public string? ResultJson { get; set; }
    public string? LastError { get; set; }
    public DateTimeOffset? RetryAtUtc { get; set; }
    public long Version { get; set; }
    public Guid ConcurrencyToken { get; set; }
}

internal sealed class DocumentContentCacheEntryEntity : IApplicationManagedConcurrencyToken
{
    public Guid Id { get; set; }
    public Guid? DocumentVersionId { get; set; }
    public Guid? IntakeAssetId { get; set; }

    /// <summary>
    /// Which kind of cached object this row names: the empty string for the
    /// durable content itself, or a derived rendering's key.
    /// </summary>
    /// <remarks>
    /// The cache was one entry per source identity, so a derived thumbnail had
    /// nowhere to live: its row would have been refused by the same unique
    /// index, and read back as the content by the store. The variant is part of
    /// that index, so each kind keeps its own single entry.
    /// </remarks>
    public string Variant { get; set; } = string.Empty;
    public required string BlobIdentity { get; set; }
    public string? ETag { get; set; }
    public required string VerifiedSha256 { get; set; }
    public long VerifiedSize { get; set; }
    public DateTimeOffset ExpiresAtUtc { get; set; }
    public DateTimeOffset? ReadLeaseExpiresAtUtc { get; set; }
    public string? LastCleanupOutcome { get; set; }
    public long Version { get; set; }
    public Guid ConcurrencyToken { get; set; }
}
