using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Pegasus.Core.Identity;
using Pegasus.Core.WhatsApp;
using Pegasus.Web.WhatsApp;

namespace Pegasus.Web.Pages.WhatsApp;

/// <summary>
/// Streams a retained WhatsApp file kept by Pegasus for the shared Evidence
/// viewer and Save as action, or, asked for its thumbnail, the small picture
/// the message itself carries. Absent (404) when WhatsApp is not configured,
/// the message is revoked or there is nothing to show.
/// </summary>
[Authorize(
    Roles = StaffRoleNames.Administrator + "," + StaffRoleNames.Engineer + "," + StaffRoleNames.User)]
[ResponseCache(Location = ResponseCacheLocation.None, NoStore = true)]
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
        bool thumbnail = false,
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
            file = thumbnail
                ? await readMedia.ThumbnailAsync(actor, messageId, cancellationToken)
                : await readMedia.ExecuteAsync(actor, messageId, cancellationToken);
        }
        catch (StaffAuthorizationException)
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

        var forceDownload = download || !InlineSafeTypes.Contains(file.ContentType);
        var downloadName = forceDownload
            ? (string.IsNullOrWhiteSpace(file.FileName) ? $"whatsapp-{messageId:N}" : file.FileName)
            : null;
        return downloadName is not null
            ? File(file.Content.ToArray(), file.ContentType, downloadName)
            : File(file.Content.ToArray(), file.ContentType);
    }
}
