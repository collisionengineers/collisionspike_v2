using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Pegasus.Core.Documents;
using Pegasus.Core.Identity;
using Pegasus.Core.Workflow;
using Pegasus.Web.Presentation;

namespace Pegasus.Web.Pages.Cases;

/// <summary>
/// The Case workspace's document custody actions: logical removal,
/// image tags and whether the report uses an image. Every action redirects back
/// to the workspace.
/// </summary>
[Authorize(
    Roles = StaffRoleNames.Administrator + "," + StaffRoleNames.Engineer + "," + StaffRoleNames.User)]
[ResponseCache(Location = ResponseCacheLocation.None, NoStore = true)]
[RequestSizeLimit(VideoSnapshotPolicy.MaximumSnapshotBytes + 64 * 1024)]
public sealed class CustodyModel(
    ILogicallyRemoveDocument logicallyRemoveDocument,
    ISnapshotCaseVideo snapshotCaseVideo,
    MarkAsOriginalReport markAsOriginalReport,
    ISetDocumentType setDocumentType,
    ITagCaseImage tagCaseImage,
    IUntagCaseImage untagCaseImage,
    ISetCaseImageInReport setCaseImageInReport,
    ICreateImageTag createImageTag,
    ICaseWorkflowQueries workflows,
    CaseEditLeases leases,
    ILogger<CustodyModel> logger) : CaseMutationPageModel(logger), Pegasus.Web.Presentation.IShellFreeGet
{
    /// <summary>
    /// Tagging and removing are immediate posts inside the edit
    /// session (v25 decision F): after one succeeds the session carries on.
    /// </summary>
    protected override (ICaseWorkflowQueries Workflows, CaseEditLeases Leases)? LeaseReclaim => (workflows, leases);

    public IActionResult OnGet() => NotFound();

    private RedirectToPageResult RedirectToFiles(Guid id) =>
        RedirectToPage("/Cases/Details", new { id, section = "files", view = ReturnView });

    public Task<IActionResult> OnPostRemoveDocumentAsync(
        Guid id,
        Guid occurrenceId,
        long expectedVersion,
        string operationKey,
        string reason,
        string editLeaseToken,
        CancellationToken cancellationToken) =>
        ExecuteTransportCommandAsync(
            id,
            editLeaseToken,
            "remove_document",
            actor => logicallyRemoveDocument.ExecuteAsync(
                new(
                    id,
                    occurrenceId,
                    actor,
                    reason,
                    operationKey,
                    expectedVersion,
                    editLeaseToken),
                cancellationToken),
            "The document occurrence was logically removed; custody content and history were retained.",
            RedirectToFiles,
            keepEditing: true);

    public Task<IActionResult> OnPostMarkAsOriginalReportAsync(
        Guid id,
        Guid occurrenceId,
        Guid versionId,
        long expectedVersion,
        string operationKey,
        string editLeaseToken,
        CancellationToken cancellationToken) =>
        ExecuteCaseCommandAsync(
            id,
            editLeaseToken,
            "mark_as_original_report",
            actor => markAsOriginalReport.ExecuteAsync(
                new(
                    id,
                    expectedVersion,
                    actor,
                    operationKey,
                    editLeaseToken,
                    occurrenceId,
                    versionId),
                cancellationToken),
            "The original report was recorded.",
            RedirectToFiles,
            keepEditing: true);

    /// <summary>
    /// Change type on a Documents row:
    /// posted at once from the row's dialog with the type and a reason, under
    /// the session's lease; Core refuses Original source, Audit report's own
    /// route, Image on a non-image file and the type the row already has.
    /// </summary>
    public Task<IActionResult> OnPostSetDocumentTypeAsync(
        Guid id,
        Guid occurrenceId,
        Guid versionId,
        DocumentSemanticRole semanticRole,
        long expectedVersion,
        string operationKey,
        string reason,
        string editLeaseToken,
        CancellationToken cancellationToken) =>
        ExecuteTransportCommandAsync(
            id,
            editLeaseToken,
            "set_document_type",
            actor => setDocumentType.ExecuteAsync(
                new(
                    id,
                    occurrenceId,
                    versionId,
                    semanticRole,
                    actor,
                    reason,
                    operationKey,
                    expectedVersion,
                    editLeaseToken),
                cancellationToken),
            CaseWorkspaceLabels.Files.TypeWasChanged,
            RedirectToFiles,
            keepEditing: true);

    /// <summary>
    /// A tile's tag buttons share one form and so one operation key; each tag
    /// is its own action, so the key it records is the posted one with the tag.
    /// Pressing another tag after a lost response meets the Case's own guard,
    /// not a replay of the first tag.
    /// </summary>
    private static string TagOperationKey(string operationKey, Guid tagId) =>
        string.IsNullOrWhiteSpace(operationKey) ? operationKey : $"{operationKey}:{tagId:N}";

    public Task<IActionResult> OnPostTagImageAsync(
        Guid id,
        Guid occurrenceId,
        Guid tagId,
        long expectedVersion,
        string operationKey,
        string editLeaseToken,
        CancellationToken cancellationToken) =>
        ExecuteTransportCommandAsync(
            id,
            editLeaseToken,
            "tag_case_image",
            actor => tagCaseImage.ExecuteAsync(
                new(
                    id,
                    occurrenceId,
                    tagId,
                    actor,
                    TagOperationKey(operationKey, tagId),
                    expectedVersion,
                    editLeaseToken),
                cancellationToken),
            CaseWorkspaceLabels.ImageTags.WasApplied,
            RedirectToDetailsFilesImages,
            keepEditing: true);

    public Task<IActionResult> OnPostUntagImageAsync(
        Guid id,
        Guid occurrenceId,
        Guid tagId,
        long expectedVersion,
        string operationKey,
        string editLeaseToken,
        CancellationToken cancellationToken) =>
        ExecuteTransportCommandAsync(
            id,
            editLeaseToken,
            "untag_case_image",
            actor => untagCaseImage.ExecuteAsync(
                new(
                    id,
                    occurrenceId,
                    tagId,
                    actor,
                    TagOperationKey(operationKey, tagId),
                    expectedVersion,
                    editLeaseToken),
                cancellationToken),
            CaseWorkspaceLabels.ImageTags.WasRemoved,
            RedirectToDetailsFilesImages,
            keepEditing: true);

    /// <summary>
    /// In report on an image tile or in the viewer (operator, 26 September
    /// 2026): posted at once, like a tag, so readiness reads it on the next
    /// view without a Case save; the edit session carries on.
    /// </summary>
    public Task<IActionResult> OnPostSetImageInReportAsync(
        Guid id,
        Guid occurrenceId,
        bool inReport,
        long expectedVersion,
        string operationKey,
        string editLeaseToken,
        CancellationToken cancellationToken) =>
        ExecuteTransportCommandAsync(
            id,
            editLeaseToken,
            "set_case_image_in_report",
            actor => setCaseImageInReport.ExecuteAsync(
                new(
                    id,
                    occurrenceId,
                    inReport,
                    actor,
                    operationKey,
                    expectedVersion,
                    editLeaseToken),
                cancellationToken),
            inReport ? CaseWorkspaceLabels.ReportImages.PutInReport : CaseWorkspaceLabels.ReportImages.TakenOutOfReport,
            RedirectToDetailsFilesImages,
            keepEditing: true);

    /// <summary>
    /// Adds a word to the shared tag vocabulary from the picker on a Case's
    /// image. The vocabulary is not the Case, so this consumes neither the
    /// Case version nor the edit lease: the editor keeps editing and the new
    /// tag is there to apply.
    /// </summary>
    public async Task<IActionResult> OnPostCreateImageTagAsync(
        Guid id,
        string? name,
        ImageTagColour colour,
        string operationKey,
        string editLeaseToken,
        CancellationToken cancellationToken)
    {
        if (!TryGetActor(out var actor))
        {
            return Forbid();
        }
        if (string.IsNullOrWhiteSpace(name))
        {
            PreserveLeaseState(id, editLeaseToken);
            TempData["CaseError"] = CaseWorkspaceLabels.ImageTags.NameRequired;
            return RedirectToDetailsFilesImages(id);
        }

        try
        {
            await createImageTag.ExecuteAsync(
                new(name, colour, actor, operationKey),
                cancellationToken);
            PreserveLeaseState(id, editLeaseToken);
            TempData["CaseStatus"] = CaseWorkspaceLabels.ImageTags.WasCreated;
        }
        catch (StaffAuthorizationException)
        {
            ClearLeaseState();
            return Forbid();
        }
        catch (ImageTagNameInUseException)
        {
            PreserveLeaseState(id, editLeaseToken);
            TempData["CaseError"] = CaseWorkspaceLabels.ImageTags.NameInUse;
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            LogCaseCommandFailed(logger, id, "create_image_tag", exception);
            PreserveLeaseState(id, editLeaseToken);
            TempData["CaseError"] = CaseWorkspaceLabels.ImageTags.NotCreated;
        }

        return RedirectToDetailsFilesImages(id);
    }

    /// <summary>
    /// Files a still JPEG or PNG frame captured from a Case video onto the
    /// Case's Images set without requiring or breaking an edit lease.
    /// </summary>
    public async Task<IActionResult> OnPostSnapshotVideoAsync(
        Guid id,
        Guid videoOccurrenceId,
        long timestampMs,
        string operationKey,
        IFormFile? snapshot,
        string? editLeaseToken,
        CancellationToken cancellationToken)
    {
        if (!TryGetActor(out var actor))
        {
            return Forbid();
        }
        if (snapshot is null
            || snapshot.Length <= 0
            || snapshot.Length > VideoSnapshotPolicy.MaximumSnapshotBytes)
        {
            PreserveLeaseState(id, editLeaseToken);
            TempData["CaseError"] = CaseWorkspaceLabels.Viewer.SnapshotFailed;
            return RedirectToDetailsFilesImages(id);
        }

        try
        {
            using var buffer = new MemoryStream(
                (int)Math.Min(snapshot.Length, 16 * 1024 * 1024));
            await using (var stream = snapshot.OpenReadStream())
            {
                await stream.CopyToAsync(buffer, cancellationToken);
            }
            if (buffer.Length <= 0 || buffer.Length > VideoSnapshotPolicy.MaximumSnapshotBytes)
            {
                PreserveLeaseState(id, editLeaseToken);
                TempData["CaseError"] = CaseWorkspaceLabels.Viewer.SnapshotFailed;
                return RedirectToDetailsFilesImages(id);
            }

            await snapshotCaseVideo.ExecuteAsync(
                new(
                    id,
                    videoOccurrenceId,
                    timestampMs,
                    snapshot.ContentType ?? string.Empty,
                    new ReadOnlyMemory<byte>(buffer.GetBuffer(), 0, (int)buffer.Length),
                    actor,
                    operationKey),
                cancellationToken);
            PreserveLeaseState(id, editLeaseToken);
            TempData["CaseStatus"] = CaseWorkspaceLabels.Viewer.SnapshotAdded;
        }
        catch (StaffAuthorizationException)
        {
            ClearLeaseState();
            return Forbid();
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            LogCaseCommandFailed(logger, id, "snapshot_case_video", exception);
            PreserveLeaseState(id, editLeaseToken);
            TempData["CaseError"] = CaseWorkspaceLabels.Viewer.SnapshotFailed;
        }

        return RedirectToDetailsFilesImages(id);
    }

}
