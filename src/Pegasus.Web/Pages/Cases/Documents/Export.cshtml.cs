using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Pegasus.Core.CaseExport;
using Pegasus.Core.Documents;
using Pegasus.Core.Identity;

namespace Pegasus.Web.Pages.Cases.Documents;

[Authorize(
    Roles = StaffRoleNames.Administrator + "," + StaffRoleNames.Engineer + "," + StaffRoleNames.User)]
[ResponseCache(Location = ResponseCacheLocation.None, NoStore = true)]
public sealed partial class ExportModel(
    IExportCaseBundle exportCaseBundle,
    ILogger<ExportModel> logger) : CaseMutationPageModel(logger), Pegasus.Web.Presentation.IShellFreeGet
{
    /// <summary>
    /// Export answered a GET with the archive until it became a POST, so a
    /// bookmark, a browser history entry or a stale link can still point here.
    /// Without a handler Razor Pages renders the (contentless) page and returns
    /// a blank 200, which reads as a broken route; this sends them to the case
    /// instead. It cannot export: producing the package is the POST below.
    /// </summary>
    public IActionResult OnGet(Guid caseId) =>
        caseId == Guid.Empty ? NotFound() : RedirectToDetails(caseId);

    /// <summary>
    /// The case's own export — the archive of its photographs and the
    /// thirteen mapped fields, offered on every standard Case.
    ///
    /// A POST, because the export records an action-history row, and a GET
    /// that records one is a hazard: a browser prefetch or an ordinary refresh
    /// would both fire it, and it carries no antiforgery token.
    ///
    /// It takes no case version or edit lease. Its operation key makes the
    /// action-history record replay-safe.
    /// </summary>
    public async Task<IActionResult> OnPostBundleAsync(
        Guid caseId,
        string operationKey,
        CancellationToken cancellationToken)
    {
        if (caseId == Guid.Empty)
        {
            return NotFound();
        }
        if (!TryGetActor(out var actor))
        {
            return Forbid();
        }

        try
        {
            var export = await exportCaseBundle.ExecuteAsync(
                new(caseId, actor, RequireOperationKey(operationKey)),
                cancellationToken);
            if (export is null)
            {
                return NotFound();
            }
            if (export.Bundle is not { } bundle
                || SafeArchiveName(bundle.FileName) is not { } fileName)
            {
                return Refuse(caseId, export.BlockingReasons.Count > 0
                    ? string.Join(" ", export.BlockingReasons)
                    : "The case could not be exported.");
            }

            Response.Headers.CacheControl = "private, no-store";
            Response.Headers.XContentTypeOptions = "nosniff";
            Response.Headers["Content-Digest"] =
                $"sha-256=:{Convert.ToBase64String(Convert.FromHexString(bundle.Sha256))}:";
            return File(DocumentContentCachePublisherExtensions.StreamOf(bundle.Content), "application/zip", fileName);
        }
        catch (StaffAuthorizationException)
        {
            return Forbid();
        }
        catch (RetainedVersionUnavailableException exception)
        {
            LogDocumentExportFailed(logger, caseId, exception);
            return Refuse(caseId, exception.Message);
        }
        // An export reads every photograph out of Box, so a custody
        // transport failure is an ordinary way for it to fail. Without
        // HttpRequestException here the operator got the generic error page
        // instead of their case with a reason on it.

        catch (Exception exception) when (exception is ArgumentException
            or InvalidOperationException
            or InvalidDataException
            or IOException
            or HttpRequestException
            or UnauthorizedAccessException)
        {
            LogDocumentExportFailed(logger, caseId, exception);
            return Refuse(caseId, "The case could not be exported.");
        }
    }

    /// <summary>
    /// The page fetches the archive (site.js <c>data-busy-download</c>) so its
    /// button stays busy until the file arrives; that fetch reads a refusal's
    /// reason from the body and shows it. A plain post reads it on the Case.
    /// </summary>
    private IActionResult Refuse(Guid caseId, string reason)
    {
        if (IsScriptRequest)
        {
            return new ContentResult
            {
                StatusCode = StatusCodes.Status422UnprocessableEntity,
                Content = reason,
                ContentType = "text/plain; charset=utf-8"
            };
        }
        TempData["CaseError"] = reason;
        return RedirectToDetails(caseId);
    }

    private static string? SafeArchiveName(string value) =>
        IsSafeArchiveName(value, Path.GetFileName(value)) ? value : null;

    private static bool IsSafeArchiveName(string original, string fileName) =>
        !string.IsNullOrWhiteSpace(fileName)
        && fileName.Length <= 255
        && fileName is not "." and not ".."
        && fileName.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)
        && string.Equals(fileName, original, StringComparison.Ordinal)
        && !fileName.Contains('/', StringComparison.Ordinal)
        && !fileName.Contains('\\', StringComparison.Ordinal)
        && !fileName.Any(char.IsControl);

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "Case document export failed for case {CaseId}.")]
    private static partial void LogDocumentExportFailed(
        ILogger logger,
        Guid caseId,
        Exception exception);
}
