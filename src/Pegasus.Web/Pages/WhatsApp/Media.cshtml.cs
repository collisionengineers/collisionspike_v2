using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Pegasus.Core.Identity;
using Pegasus.Core.WhatsApp;
using Pegasus.Web.WhatsApp;

namespace Pegasus.Web.Pages.WhatsApp;

/// <summary>
/// Streams a retained WhatsApp file kept by Pegasus for the shared Evidence
/// viewer and Save as action. Absent (404) when WhatsApp is not configured,
/// the message is revoked or no file is kept.
/// </summary>
[Authorize(
    Roles = StaffRoleNames.Administrator + "," + StaffRoleNames.Engineer + "," + StaffRoleNames.User)]
public sealed class MediaModel(
    WhatsAppBridgeSettings whatsAppBridge,
    ReadWhatsAppMedia readMedia) : StaffPageModel
{
    private static readonly HashSet<string> InlineSafeTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        "image/jpeg",
        "image/png",
        "image/webp",
        "application/pdf"
    };

    public async Task<IActionResult> OnGetAsync(
        Guid messageId,
        bool download = false,
        CancellationToken cancellationToken = default)
    {
        if (!whatsAppBridge.IsConfigured)
        {
            return NotFound();
        }

        if (!TryGetActor(out var actor))
        {
            return Forbid();
        }

        WhatsAppMediaFile? file;
        try
        {
            file = await readMedia.ExecuteAsync(actor, messageId, cancellationToken);
        }
        catch (UnauthorizedAccessException)
        {
            return Forbid();
        }
        catch (ArgumentException)
        {
            return NotFound();
        }

        if (file is null)
        {
            return NotFound();
        }

        Response.Headers.XContentTypeOptions = "nosniff";
        // Staged content is addressed by SHA-256 and immutable while kept.
        Response.Headers.CacheControl = "private, max-age=3600";

        var forceDownload = download || !InlineSafeTypes.Contains(file.ContentType);
        var downloadName = forceDownload
            ? (string.IsNullOrWhiteSpace(file.FileName) ? $"whatsapp-{messageId:N}" : file.FileName)
            : null;
        return downloadName is not null
            ? File(file.Content.ToArray(), file.ContentType, downloadName)
            : File(file.Content.ToArray(), file.ContentType);
    }
}
