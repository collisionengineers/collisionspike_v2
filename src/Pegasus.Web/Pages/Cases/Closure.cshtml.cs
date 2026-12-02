using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Pegasus.Core.Identity;
using Pegasus.Core.Lifecycle;
using Pegasus.Core.Operations;
using Pegasus.Core.Workflow;
using Pegasus.Infrastructure.Email;

namespace Pegasus.Web.Pages.Cases;

/// <summary>
/// The Case workspace's post-report and lifecycle outcomes: the four named
/// terminal outcomes, reopening through the destination gates, and archiving. Every action
/// redirects back to the workspace.
/// </summary>
[Authorize(
    Roles = StaffRoleNames.Administrator + "," + StaffRoleNames.Engineer + "," + StaffRoleNames.User)]
[ResponseCache(Location = ResponseCacheLocation.None, NoStore = true)]
public sealed class ClosureModel(
    ICloseCase closeCase,
    IReopenCase reopenCase,
    ReturnCaseToEngineer returnToEngineer,
    IArchiveCase archiveCase,
    ICaseWorkflowQueries workflows,
    CaseEditLeases leases,
    IStaffMailSend staffMailSend,
    ICaseInstructionEmailQueries instructionEmails,
    ILogger<ClosureModel> logger) : CaseMutationPageModel(logger), Pegasus.Web.Presentation.IShellFreeGet
{
    /// <summary>
    /// The landing values that open the Case's e-mail dialogue on the Case
    /// rejection template: <c>compose</c> is <see cref="RejectionReply"/> with
    /// <c>open</c> naming the instruction e-mail, else
    /// <see cref="RejectionNewMessage"/>.
    /// </summary>
    public const string RejectionReply = "reply";
    public const string RejectionNewMessage = "new";

    /// <summary>
    /// An action taken inside the edit session keeps it unless the Case is
    /// now terminal or archived (operator, 9 October 2026).
    /// </summary>
    protected override (ICaseWorkflowQueries Workflows, CaseEditLeases Leases)? LeaseReclaim => (workflows, leases);

    public IActionResult OnGet() => NotFound();

    /// <summary>
    /// The Case workspace's adverse disposition. The outcome is nullable and
    /// checked because the chooser is required: an omitted or unrecognised
    /// value must be refused, not fall through to the enum's default, which
    /// would complete the Case instead of closing it. Which outcomes exist for
    /// the current state is Core's decision and is applied by
    /// <see cref="ICloseCase"/> itself.
    /// </summary>
    /// <remarks>
    /// <paramref name="emailPrincipal"/> is the dialog's tick: once a Case is
    /// closed as Collision Engineers rejected, it returns to the Case with the
    /// e-mail dialogue opening on the Case rejection template, as a reply to
    /// the instruction e-mail or, for a Case with none, as a new message. The
    /// close has already been recorded; the e-mail is sent, or not, in the
    /// dialogue. A refused close, another outcome or no tick returns as it
    /// always did.
    /// </remarks>
    public async Task<IActionResult> OnPostCloseAsync(
        Guid id,
        long expectedVersion,
        string operationKey,
        string reason,
        string? editLeaseToken,
        CaseClosureOutcome? outcome,
        bool emailPrincipal,
        CancellationToken cancellationToken)
    {
        var closed = false;
        var result = await ExecuteCaseCommandUnderLeaseAsync(
            id,
            expectedVersion,
            editLeaseToken,
            "close",
            async (actor, lease) =>
            {
                await closeCase.ExecuteAsync(
                    new(
                        id,
                        expectedVersion,
                        actor,
                        operationKey,
                        reason,
                        lease,
                        RequireOutcome(outcome)),
                    cancellationToken);
                closed = true;
            },
            "The selected terminal outcome was recorded.");
        if (!closed
            || !emailPrincipal
            || outcome != CaseClosureOutcome.CollisionEngineersRejected
            || staffMailSend is UnavailableStaffMailSend)
        {
            return result;
        }

        var instruction = await instructionEmails.GetAsync(id, cancellationToken);
        return RedirectToPage(
            "/Cases/Details",
            new
            {
                id,
                view = ReturnView,
                section = ReturnSection,
                open = instruction?.RetainedMessageId,
                compose = instruction is null ? RejectionNewMessage : RejectionReply,
                template = instruction is null ? null : nameof(EmailTemplatePurpose.CaseRejection)
            });
    }

    private static CaseClosureOutcome RequireOutcome(CaseClosureOutcome? outcome) =>
        outcome is { } selected && Enum.IsDefined(selected)
            ? selected
            : throw new InvalidOperationException("A closure outcome is required.");

    /// <summary>
    /// Return to work: the closed Case's dialog posts the stage to
    /// return to and a reason, in or out of an edit session, as Archive does.
    /// </summary>
    public Task<IActionResult> OnPostReopenAsync(
        Guid id,
        long expectedVersion,
        string operationKey,
        string reason,
        string? editLeaseToken,
        CaseReopenDestination? destination,
        CancellationToken cancellationToken) =>
        ExecuteCaseCommandUnderLeaseAsync(
            id,
            expectedVersion,
            editLeaseToken,
            "reopen",
            (actor, lease) => reopenCase.ExecuteAsync(
                new(
                    id,
                    expectedVersion,
                    actor,
                    operationKey,
                    reason,
                    lease,
                    destination),
                cancellationToken),
            "The case was reopened through the selected destination gates.");

    public Task<IActionResult> OnPostReturnToEngineerAsync(
        Guid id,
        long expectedVersion,
        string operationKey,
        string reason,
        string? editLeaseToken,
        CancellationToken cancellationToken) =>
        ExecuteCaseCommandUnderLeaseAsync(
            id,
            expectedVersion,
            editLeaseToken,
            "return_to_engineer",
            (actor, lease) => returnToEngineer.ExecuteAsync(
                new(id, expectedVersion, actor, operationKey, reason, lease),
                cancellationToken),
            "The case was returned to Engineer.");

    public Task<IActionResult> OnPostArchiveAsync(
        Guid id,
        long expectedVersion,
        string operationKey,
        string reason,
        string? editLeaseToken,
        CancellationToken cancellationToken) =>
        ExecuteCaseCommandUnderLeaseAsync(
            id,
            expectedVersion,
            editLeaseToken,
            "archive_case",
            (actor, lease) => archiveCase.ExecuteAsync(
                new(id, expectedVersion, actor, operationKey, reason, lease),
                cancellationToken),
            "The terminal case was archived and is now read-only.");
}
