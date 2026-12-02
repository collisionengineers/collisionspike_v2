using Microsoft.AspNetCore.Mvc;
using Pegasus.Core.Cases;
using Pegasus.Core.WhatsApp;
using Pegasus.Web.Presentation;

namespace Pegasus.Web.Pages.Cases;

public sealed record CaseWhatsAppContactOption(Guid OrganizationId, string Label);

public sealed record CaseWhatsAppTabView(
    Guid CaseId,
    string CaseReference,
    string? Registration,
    DateTimeOffset ReceivedAtUtc,
    bool IsArchived,
    string Mode,
    IReadOnlyList<WhatsAppMessageRow> LinkedMessages,
    IReadOnlyList<CaseWhatsAppContactOption> ContactOptions,
    Guid? SelectedOrganizationId,
    string ContactFilter,
    string? SearchText,
    IReadOnlyList<WhatsAppMessageRow> ContactMessages);

/// <summary>
/// The Case <c>Files → WhatsApp · N</c> tab (v56 Stage 2, PR P6a).
/// On Case GET only one COUNT query runs (and only when WhatsApp is configured);
/// linked messages and the <c>All from contact</c> feed load lazily here.
/// </summary>
public sealed partial class DetailsModel
{
    public bool WhatsAppConfigured =>
        whatsAppBridge?.IsConfigured == true && readCaseWhatsApp is not null;

    public int WhatsAppLinkedCount { get; private set; }

    public async Task<IActionResult> OnGetWhatsAppTabAsync(
        Guid id,
        string? mode = "linked",
        Guid? organizationId = null,
        string? filter = "all",
        string? search = null,
        CancellationToken cancellationToken = default)
    {
        if (!WhatsAppConfigured)
        {
            return NotFound();
        }

        if (!TryGetActor(out var actor))
        {
            return Forbid();
        }

        var frame = await getCasePageFrame.ExecuteAsync(new(id, actor), cancellationToken);
        if (frame is null)
        {
            return NotFound();
        }

        var workflow = frame.Workflow;
        var summary = frame.Summary;
        var data = frame.Data;
        var activeMode = string.Equals(mode, "contact", StringComparison.OrdinalIgnoreCase)
            ? "contact"
            : "linked";
        var normalizedFilter = filter is "vrm" or "not-on-case" or "vrm-not-on-case" ? filter : "all";

        IReadOnlyList<WhatsAppMessageRow> linkedMessages = [];
        IReadOnlyList<WhatsAppMessageRow> contactMessages = [];
        var contactOptions = new List<CaseWhatsAppContactOption>();
        Guid? selectedOrg = null;

        try
        {
            if (activeMode == "linked")
            {
                var newestFirst = await readCaseWhatsApp!.LinkedAsync(
                    actor, id, WhatsAppPage.Newest, cancellationToken);
                linkedMessages = [.. newestFirst.Reverse()];
            }
            else
            {
                if (data?.Workspace?.Repairer is { DirectoryOrganizationId: { } repairerId } repairer)
                {
                    var name = string.IsNullOrWhiteSpace(repairer.Name) ? "Repairer" : repairer.Name;
                    contactOptions.Add(new(repairerId, $"{name} · Repairer"));
                }

                if (data?.Workspace?.ClaimSource is { ClaimSourceId: { } claimSourceId } cs)
                {
                    var name = string.IsNullOrWhiteSpace(cs.Name) ? "Claim Source" : cs.Name;
                    if (!contactOptions.Any(item => item.OrganizationId == claimSourceId))
                    {
                        contactOptions.Add(new(claimSourceId, $"{name} · Claim Source"));
                    }
                }

                var principals = await contactDirectory.ListByRoleAsync(actor, ContactRole.Principal, cancellationToken);
                var principalChoice = principals.FirstOrDefault(item =>
                    item.LinkedPrincipalCodes?.Contains(workflow.Identity.PrincipalCode, StringComparer.OrdinalIgnoreCase) == true);
                if (principalChoice is not null && !contactOptions.Any(item => item.OrganizationId == principalChoice.OrganizationId))
                {
                    contactOptions.Add(new(principalChoice.OrganizationId, $"{principalChoice.Name} · Principal"));
                }

                selectedOrg = organizationId is { } requested && contactOptions.Any(item => item.OrganizationId == requested)
                    ? requested
                    : contactOptions.FirstOrDefault()?.OrganizationId;

                if (selectedOrg is { } orgId)
                {
                    var vrm = string.IsNullOrWhiteSpace(summary.Registration) ? null : summary.Registration.Trim();
                    var textQuery = !string.IsNullOrWhiteSpace(search)
                        ? search.Trim()
                        : normalizedFilter is "vrm" or "vrm-not-on-case" ? vrm : null;
                    Guid? notOnCaseId = normalizedFilter is "not-on-case" or "vrm-not-on-case" ? id : null;
                    var feedFilter = new WhatsAppContactFeedFilter(summary.ReceivedAtUtc, textQuery, notOnCaseId);
                    var newestFirst = await readCaseWhatsApp!.FromContactAsync(
                        actor, orgId, feedFilter, WhatsAppPage.Newest, cancellationToken);
                    contactMessages = [.. newestFirst.Reverse()];
                }
            }
        }
        catch (UnauthorizedAccessException)
        {
            return Forbid();
        }

        var view = new CaseWhatsAppTabView(
            id,
            workflow.Identity.Reference,
            summary.Registration,
            summary.ReceivedAtUtc,
            workflow.Archive is not null,
            activeMode,
            linkedMessages,
            contactOptions,
            selectedOrg,
            normalizedFilter,
            search,
            contactMessages);

        return Partial("Cases/Shared/_CaseWhatsApp", view);
    }

    public async Task<IActionResult> OnPostLinkWhatsAppAsync(
        Guid id,
        Guid[]? messageIds,
        string? reason,
        string? operationKey,
        CancellationToken cancellationToken = default)
    {
        if (!WhatsAppConfigured || linkWhatsAppMessagesToCase is null)
        {
            return NotFound();
        }

        if (!TryGetActor(out var actor))
        {
            return Forbid();
        }

        var ids = (messageIds ?? []).Where(mid => mid != Guid.Empty).Distinct().ToArray();
        if (ids.Length == 0)
        {
            TempData[ErrorTempDataKey] = "Select at least one message to link.";
            return RedirectToCaseWhatsApp(id);
        }

        try
        {
            var key = string.IsNullOrWhiteSpace(operationKey) ? NewOperationKey() : operationKey.Trim();
            var result = await linkWhatsAppMessagesToCase.ExecuteAsync(
                new WhatsAppManualCaseLink(actor, id, ids, reason, key),
                cancellationToken);
            TempData[StatusTempDataKey] = result.Linked > 0
                ? $"Linked {result.Linked} {(result.Linked == 1 ? "message" : "messages")} to this Case."
                : "Already linked to this Case.";
        }
        catch (WhatsAppCaseLinkException ex)
        {
            TempData[ErrorTempDataKey] = OperatorLabels.WhatsApp.CaseLinkErrorText(ex.Error);
        }
        catch (ArgumentException ex)
        {
            TempData[ErrorTempDataKey] = ex.Message;
        }
        catch (UnauthorizedAccessException)
        {
            return Forbid();
        }

        return RedirectToCaseWhatsApp(id);
    }

    public async Task<IActionResult> OnPostUnlinkWhatsAppAsync(
        Guid id,
        Guid messageId,
        string? reason,
        string? operationKey,
        CancellationToken cancellationToken = default)
    {
        if (!WhatsAppConfigured || unlinkWhatsAppMessageFromCase is null)
        {
            return NotFound();
        }

        if (!TryGetActor(out var actor))
        {
            return Forbid();
        }

        try
        {
            var key = string.IsNullOrWhiteSpace(operationKey) ? NewOperationKey() : operationKey.Trim();
            await unlinkWhatsAppMessageFromCase.ExecuteAsync(
                new WhatsAppManualCaseUnlink(actor, id, messageId, reason, key),
                cancellationToken);
            TempData[StatusTempDataKey] = "Unlinked WhatsApp message from this Case.";
        }
        catch (WhatsAppCaseLinkException ex)
        {
            TempData[ErrorTempDataKey] = OperatorLabels.WhatsApp.CaseLinkErrorText(ex.Error);
        }
        catch (ArgumentException ex)
        {
            TempData[ErrorTempDataKey] = ex.Message;
        }
        catch (UnauthorizedAccessException)
        {
            return Forbid();
        }

        return RedirectToCaseWhatsApp(id);
    }

    private RedirectToPageResult RedirectToCaseWhatsApp(Guid id) =>
        RedirectToPage("/Cases/Details", null, new { id, section = "files", view = ReturnView }, "case-files-whatsapp");
}
