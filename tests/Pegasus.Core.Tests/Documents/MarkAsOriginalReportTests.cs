using Pegasus.Core.Assessment;
using Pegasus.Core.Cases;
using Pegasus.Core.Documents;
using Pegasus.Core.Identity;
using Pegasus.Core.Intake;
using Pegasus.Core.Workflow;

namespace Pegasus.Core.Tests.Documents;

public sealed class MarkAsOriginalReportTests
{
    private static readonly ActionActor Staff =
        ActionActor.Staff(Guid.NewGuid(), [StaffRole.User]);

    [Fact]
    public async Task PerformCaseworkIsRequired()
    {
        var store = new RecordingStore();
        var reader = new RecordingReader(Reading);
        var sut = new MarkAsOriginalReport(store, reader);

        await Assert.ThrowsAsync<StaffAuthorizationException>(() => sut.ExecuteAsync(
            Request() with { Actor = ActionActor.Principal(Guid.NewGuid()) }));

        Assert.Empty(store.Commands);
        Assert.Empty(reader.Reads);
    }

    [Fact]
    public async Task ADocumentVersionIsRequired()
    {
        var store = new RecordingStore();
        var sut = new MarkAsOriginalReport(store, new RecordingReader(Reading));

        await Assert.ThrowsAsync<ArgumentException>(() => sut.ExecuteAsync(
            Request() with { DocumentVersionId = Guid.Empty }));

        Assert.Empty(store.Commands);
    }

    [Fact]
    public void AClosedCaseIsRefused()
    {
        Assert.Throws<InvalidOperationException>(() =>
            OriginalReportPolicy.RequireEligible(
                CaseType.Audit,
                AuditWorkflowKind.OriginalEngineerReport,
                CaseLifecycleState.PrincipalCancelled,
                DocumentSemanticRole.Instruction));
    }

    [Fact]
    public void ANonAuditCaseIsRefused()
    {
        Assert.Throws<InvalidOperationException>(() =>
            OriginalReportPolicy.RequireEligible(
                CaseType.Inspection,
                AuditWorkflowKind.OriginalEngineerReport,
                CaseLifecycleState.NotReady,
                DocumentSemanticRole.Instruction));
    }

    [Fact]
    public void AnImageOccurrenceIsRefused()
    {
        Assert.Throws<InvalidOperationException>(() =>
            OriginalReportPolicy.RequireEligible(
                CaseType.Audit,
                AuditWorkflowKind.OriginalEngineerReport,
                CaseLifecycleState.NotReady,
                DocumentSemanticRole.Image));
    }

    /// <summary>
    /// A Garage authorisation and invoice Audit has no original report:
    /// none is missing, none awaits
    /// recognition and none may be marked.
    /// </summary>
    [Fact]
    public void AGarageAuthorisationAuditHasNoOriginalReport()
    {
        Assert.False(OriginalReportPolicy.IsMissing(
            CaseType.Audit, AuditWorkflowKind.GarageAuthorisationAndInvoice, null, false));
        Assert.False(OriginalReportPolicy.ReadsTheDocuments(
            CaseType.Audit, AuditWorkflowKind.GarageAuthorisationAndInvoice, null));
        Assert.False(OriginalReportPolicy.AwaitsRecognition(
            CaseType.Audit, AuditWorkflowKind.GarageAuthorisationAndInvoice, CaseLifecycleState.NotReady, false, null, false));
        var refused = Assert.Throws<InvalidOperationException>(() =>
            OriginalReportPolicy.RequireEligible(
                CaseType.Audit,
                AuditWorkflowKind.GarageAuthorisationAndInvoice,
                CaseLifecycleState.NotReady,
                DocumentSemanticRole.Other));
        Assert.Equal(PrincipalAuditWorkflowPolicy.NoOriginalReport, refused.Message);
    }

    [Fact]
    public async Task AnOpenAuditDocumentReachesTheStoreWithItsOwnReading()
    {
        var store = new RecordingStore();
        var reader = new RecordingReader(Reading);
        var sut = new MarkAsOriginalReport(store, reader);
        var request = Request();

        var result = await sut.ExecuteAsync(request);

        Assert.Equal(request, Assert.Single(store.Commands));
        Assert.Equal(Reading, Assert.Single(store.Readings));
        Assert.Equal(
            (request.Actor, request.CaseId, request.DocumentOccurrenceId, request.DocumentVersionId),
            Assert.Single(reader.Reads));
        Assert.Equal(request.DocumentOccurrenceId, result.DocumentOccurrenceId);
    }

    [Fact]
    public async Task ADocumentThatCannotBeReadIsStillMarked()
    {
        var store = new RecordingStore();
        var sut = new MarkAsOriginalReport(store, new RecordingReader(null));

        await sut.ExecuteAsync(Request());

        Assert.Single(store.Commands);
        Assert.Null(Assert.Single(store.Readings));
    }

    [Theory]
    [InlineData(CaseType.Audit, false, false, true)]
    [InlineData(CaseType.Audit, true, false, false)]
    [InlineData(CaseType.Audit, false, true, false)]
    [InlineData(CaseType.Inspection, false, false, false)]
    public void TheOriginalReportIsMissingOnlyOnAnAuditWithNeitherAFiledReportNorIntakeEvidence(
        CaseType caseType, bool hasIntakeEvidence, bool hasFiledReport, bool missing)
    {
        Assert.Equal(
            missing,
            OriginalReportPolicy.IsMissing(
                caseType, AuditWorkflowKind.OriginalEngineerReport, hasIntakeEvidence ? Guid.NewGuid() : null, hasFiledReport));
    }

    [Theory]
    [InlineData(CaseLifecycleState.NotReady, false, true)]
    [InlineData(CaseLifecycleState.Review, false, true)]
    [InlineData(CaseLifecycleState.ReportSent, false, true)]
    [InlineData(CaseLifecycleState.PrincipalCancelled, false, false)]
    [InlineData(CaseLifecycleState.NotReady, true, false)]
    public void OnlyAnOpenAuditMissingItsReportAwaitsRecognition(
        CaseLifecycleState state, bool archived, bool awaits)
    {
        Assert.Equal(
            awaits,
            OriginalReportPolicy.AwaitsRecognition(
                CaseType.Audit, AuditWorkflowKind.OriginalEngineerReport, state, archived, null, false));
        Assert.False(OriginalReportPolicy.AwaitsRecognition(
            CaseType.Audit, AuditWorkflowKind.OriginalEngineerReport, state, archived, null, true));
    }

    [Theory]
    [InlineData(IntakeAssetKind.Source, IntakeAssetDisposition.Source, "report.pdf", "application/pdf", true)]
    [InlineData(IntakeAssetKind.Attachment, IntakeAssetDisposition.Attachment, "report.pdf", "application/pdf", true)]
    [InlineData(IntakeAssetKind.Attachment, IntakeAssetDisposition.Attachment, "report.docx",
        "application/vnd.openxmlformats-officedocument.wordprocessingml.document", true)]
    [InlineData(IntakeAssetKind.Source, IntakeAssetDisposition.Source, "message.eml", "message/rfc822", false)]
    [InlineData(IntakeAssetKind.Attachment, IntakeAssetDisposition.Attachment, "forwarded", "message/rfc822", false)]
    [InlineData(IntakeAssetKind.Source, IntakeAssetDisposition.Source, "message.msg", "application/vnd.ms-outlook", false)]
    [InlineData(IntakeAssetKind.Source, IntakeAssetDisposition.Source, "photo.jpg", "image/jpeg", false)]
    [InlineData(IntakeAssetKind.Attachment, IntakeAssetDisposition.Attachment, "photo.png", "image/png", false)]
    [InlineData(IntakeAssetKind.EmbeddedImage, IntakeAssetDisposition.Embedded, "page-1.pdf", "application/pdf", false)]
    public void OnlyAReceivedFileOrAnAttachmentThatIsNeitherAPhotographNorAMessageMayBeTheReport(
        IntakeAssetKind kind, IntakeAssetDisposition disposition, string fileName, string mediaType, bool candidate)
    {
        Assert.Equal(
            candidate,
            OriginalReportPolicy.IsRecognitionCandidate(new(
                Guid.NewGuid(), fileName, fileName, mediaType, kind, disposition,
                10, new string('a', 64), "key", null, null, null, null)));
    }

    private static readonly OriginalReportReading Reading =
        new(new string('a', 64), "Laird Assessors", "2026-09-01", "roadworthy", "repairable", false);

    private static MarkAsOriginalReportCommand Request() => new(
        Guid.NewGuid(),
        4,
        Staff,
        "mark-original-report",
        "edit-lease-token",
        Guid.NewGuid(),
        Guid.NewGuid());

    private sealed class RecordingReader(OriginalReportReading? reading) : IReadOriginalReport
    {
        public List<(ActionActor, Guid, Guid, Guid)> Reads { get; } = [];

        public Task<OriginalReportReading?> ForIntakeAsync(
            Guid receiptId, Guid standaloneAuditEvidenceId, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<OriginalReportReading?> ForDocumentAsync(
            ActionActor actor, Guid caseId, Guid occurrenceId, Guid versionId, CancellationToken cancellationToken)
        {
            Reads.Add((actor, caseId, occurrenceId, versionId));
            return Task.FromResult(reading);
        }

        public Task<OriginalReportRecognition> RecogniseFiledAssetAsync(
            Guid receiptId, IntakeAssetRecord asset, CancellationToken cancellationToken) =>
            throw new NotSupportedException();
    }

    private sealed class RecordingStore : IMarkAsOriginalReportStore
    {
        public List<MarkAsOriginalReportCommand> Commands { get; } = [];

        public List<OriginalReportReading?> Readings { get; } = [];

        public Task<OriginalReportRecorded> MarkAsOriginalReportAsync(
            MarkAsOriginalReportCommand command,
            OriginalReportReading? reading,
            CancellationToken cancellationToken = default)
        {
            Commands.Add(command);
            Readings.Add(reading);
            return Task.FromResult(new OriginalReportRecorded(
                command.CaseId,
                command.DocumentOccurrenceId,
                "report.pdf",
                command.ExpectedVersion + 1));
        }
    }
}
