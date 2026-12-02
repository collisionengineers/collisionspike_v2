using Microsoft.AspNetCore.Mvc;
using Pegasus.Core.Cases;
using Pegasus.Core.WhatsApp;
using Pegasus.Web.Presentation;

namespace Pegasus.Web.Pages.Cases;

public sealed record CaseWhatsAppContactOption(Guid OrganizationId, string Name, string Label);

public sealed record CaseWhatsAppTabView(
    Guid CaseId,
    string CaseReference,
    string? Registration,
    DateTimeOffset? ReceivedAtUtc,
    bool IsArchived,
    string Mode,
    int LinkedCount,
    IReadOnlyList<WhatsAppMessageRow> LinkedMessages,
    IReadOnlyList<CaseWhatsAppContactOption> ContactOptions,
    Guid? SelectedOrganizationId,
    string? SelectedContactName,
    string ContactFilter,
    string? SearchText,
    IReadOnlyList<WhatsAppMessageRow> ContactMessages,
    bool HasEarlierMessages,
    bool IsViewingEarlierPage,
    DateTimeOffset? OldestMessageUtc,
    Guid? OldestMessageId);

/// <summary>
/// The Case <c>Files → WhatsApp · N</c> tab (v56 Stage 2, PR P6a).
/// On Case GET only one COUNT query runs (and only when WhatsApp is configured);
/// linked messages and the <c>All from contact</c> feed load lazily here.
/// </summary>
public sealed partial class DetailsModel
{
    public const int DefaultCaseWhatsAppTake = 50;

    public bool WhatsAppConfigured =>
        whatsAppBridge?.IsConfigured == true && readCaseWhatsApp is not null;

    public int WhatsAppLinkedCount { get; private set; }

    public async Task<IActionResult> OnGetWhatsAppTabAsync(
        Guid id,
        string? mode = "linked",
        Guid? organizationId = null,
        string? filter = "all",
        string? search = null,
        DateTimeOffset? beforeUtc = null,
        Guid? beforeId = null,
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
        string caseReference;
        string? registration;
        DateTimeOffset? receivedAtUtc;
        bool isArchived;

        if (frame is not null)
        {
            caseReference = frame.Workflow.Identity.Reference;
            registration = frame.Summary.Registration;
            receivedAtUtc = frame.Summary.ReceivedAtUtc;
            isArchived = frame.Workflow.Archive is not null;
        }
        else
        {
            var triagePorts = HttpContext.RequestServices.GetService<TriageCasePorts>();
            var triage = triagePorts is null
                ? null
                : await triagePorts.GetTriage.ExecuteAsync(new(id, actor), cancellationToken);
            if (triage is null)
            {
                return NotFound();
            }

            caseReference = triage.Record.Reference;
            registration = triage.Record.NormalizedVehicleRegistration;
            receivedAtUtc = null;
            isArchived = false;
        }

        var activeMode = string.Equals(mode, "contact", StringComparison.OrdinalIgnoreCase)
            ? "contact"
            : "linked";
        var normalizedFilter = filter is "vrm" or "not-on-case" or "vrm-not-on-case" ? filter : "all";

        IReadOnlyList<WhatsAppMessageRow> linkedMessages = [];
        IReadOnlyList<WhatsAppMessageRow> contactMessages = [];
        var contactOptions = new List<CaseWhatsAppContactOption>();
        Guid? selectedOrg = null;
        string? selectedContactName = null;
        var linkedCount = 0;
        var hasEarlier = false;
        var isEarlierPage = beforeUtc is not null && beforeId is not null;
        DateTimeOffset? oldestUtc = null;
        Guid? oldestId = null;

        try
        {
            linkedCount = await readCaseWhatsApp!.CountAsync(actor, id, cancellationToken);
            var caseContacts = await readCaseWhatsApp.ContactsAsync(actor, id, cancellationToken);
            foreach (var contact in caseContacts)
            {
                var roleLabel = OperatorLabels.WhatsApp.ContactRoleLabel(contact.Role);
                var label = string.IsNullOrWhiteSpace(roleLabel)
                    ? contact.Name
                    : $"{contact.Name} · {roleLabel}";
                contactOptions.Add(new(contact.OrganizationId, contact.Name, label));
            }

            var selected = organizationId is { } requested
                ? contactOptions.FirstOrDefault(item => item.OrganizationId == requested)
                : null;
            selected ??= contactOptions.Count > 0 ? contactOptions[0] : null;
            selectedOrg = selected?.OrganizationId;
            selectedContactName = selected?.Name;

            var page = new WhatsAppPage(beforeUtc, beforeId, DefaultCaseWhatsAppTake + 1);

            if (activeMode == "linked")
            {
                var raw = await readCaseWhatsApp.LinkedAsync(actor, id, page, cancellationToken);
                hasEarlier = raw.Count > DefaultCaseWhatsAppTake;
                var slice = hasEarlier ? raw.Take(DefaultCaseWhatsAppTake).ToList() : raw;
                if (slice.Count > 0)
                {
                    oldestUtc = slice[^1].TimestampUtc;
                    oldestId = slice[^1].MessageId;
                }

                linkedMessages = [.. slice.Reverse()];
            }
            else if (selectedOrg is { } orgId)
            {
                var vrm = string.IsNullOrWhiteSpace(registration) ? null : registration.Trim();
                var textQuery = string.IsNullOrWhiteSpace(search) ? null : search.Trim();
                var registrationFilter = normalizedFilter is "vrm" or "vrm-not-on-case" ? vrm : null;
                Guid? notOnCaseId = normalizedFilter is "not-on-case" or "vrm-not-on-case" ? id : null;
                var feedFilter = new WhatsAppContactFeedFilter(receivedAtUtc, textQuery, notOnCaseId, registrationFilter);
                var raw = await readCaseWhatsApp.FromContactAsync(actor, orgId, feedFilter, page, cancellationToken);
                hasEarlier = raw.Count > DefaultCaseWhatsAppTake;
                var slice = hasEarlier ? raw.Take(DefaultCaseWhatsAppTake).ToList() : raw;
                if (slice.Count > 0)
                {
                    oldestUtc = slice[^1].TimestampUtc;
                    oldestId = slice[^1].MessageId;
                }

                contactMessages = [.. slice.Reverse()];
            }
        }
        catch (UnauthorizedAccessException)
        {
            return Forbid();
        }

        var view = new CaseWhatsAppTabView(
            id,
            caseReference,
            registration,
            receivedAtUtc,
            isArchived,
            activeMode,
            linkedCount,
            linkedMessages,
            contactOptions,
            selectedOrg,
            selectedContactName,
            normalizedFilter,
            search,
            contactMessages,
            hasEarlier,
            isEarlierPage,
            oldestUtc,
            oldestId);

        return Partial("Cases/Shared/_CaseWhatsApp", view);
    }

    public async Task<IActionResult> OnPostLinkWhatsAppAsync(
        Guid id,
        Guid[]? messageIds,
        string? caseReference,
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

        var isTriage = await getCaseKind.ExecuteAsync(id, cancellationToken) == CaseType.Triage;
        var ids = (messageIds ?? []).Where(mid => mid != Guid.Empty).Distinct().ToArray();
        if (ids.Length == 0)
        {
            SetWhatsAppNotice(isTriage, isError: true, OperatorLabels.ActionNotApplied);
            return RedirectToCaseWhatsApp(id, isTriage);
        }

        try
        {
            var key = string.IsNullOrWhiteSpace(operationKey) ? NewOperationKey() : operationKey.Trim();
            await linkWhatsAppMessagesToCase.ExecuteAsync(
                new WhatsAppManualCaseLink(actor, id, ids, reason, key),
                cancellationToken);
            SetWhatsAppNotice(
                isTriage,
                isError: false,
                string.IsNullOrWhiteSpace(caseReference)
                    ? OperatorLabels.WhatsApp.LinkedToThisCase
                    : OperatorLabels.WhatsApp.LinkedTo(caseReference));
        }
        catch (WhatsAppCaseLinkException ex)
        {
            SetWhatsAppNotice(isTriage, isError: true, OperatorLabels.WhatsApp.CaseLinkErrorText(ex.Error));
        }
        catch (ArgumentException)
        {
            SetWhatsAppNotice(isTriage, isError: true, OperatorLabels.ActionNotApplied);
        }
        catch (UnauthorizedAccessException)
        {
            return Forbid();
        }

        return RedirectToCaseWhatsApp(id, isTriage);
    }

    public async Task<IActionResult> OnPostUnlinkWhatsAppAsync(
        Guid id,
        Guid messageId,
        string? caseReference,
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

        var isTriage = await getCaseKind.ExecuteAsync(id, cancellationToken) == CaseType.Triage;
        try
        {
            var key = string.IsNullOrWhiteSpace(operationKey) ? NewOperationKey() : operationKey.Trim();
            await unlinkWhatsAppMessageFromCase.ExecuteAsync(
                new WhatsAppManualCaseUnlink(actor, id, messageId, reason, key),
                cancellationToken);
            SetWhatsAppNotice(
                isTriage,
                isError: false,
                string.IsNullOrWhiteSpace(caseReference)
                    ? OperatorLabels.WhatsApp.UnlinkedFromThisCase
                    : OperatorLabels.WhatsApp.UnlinkedFrom(caseReference) + ".");
        }
        catch (WhatsAppCaseLinkException ex)
        {
            SetWhatsAppNotice(isTriage, isError: true, OperatorLabels.WhatsApp.CaseLinkErrorText(ex.Error));
        }
        catch (ArgumentException)
        {
            SetWhatsAppNotice(isTriage, isError: true, OperatorLabels.ActionNotApplied);
        }
        catch (UnauthorizedAccessException)
        {
            return Forbid();
        }

        return RedirectToCaseWhatsApp(id, isTriage);
    }

    private void SetWhatsAppNotice(bool isTriage, bool isError, string text)
    {
        if (isTriage)
        {
            TempData["TriageStatus"] = text;
            return;
        }

        TempData[isError ? ErrorTempDataKey : StatusTempDataKey] = text;
    }

    private RedirectToPageResult RedirectToCaseWhatsApp(Guid id, bool isTriage) =>
        isTriage
            ? RedirectToPage("/Cases/Details", null, new { id }, "triage-files-whatsapp")
            : RedirectToPage("/Cases/Details", null, new { id, section = "files", view = ReturnView }, "case-files-whatsapp");
}
