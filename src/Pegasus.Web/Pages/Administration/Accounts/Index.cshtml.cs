using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Pegasus.Core.Identity;
using Pegasus.Web.Presentation;

namespace Pegasus.Web.Pages.Administration.Accounts;

/// <summary>The compact staff-account administration area.</summary>
/// <remarks>
/// Each account's Glass's repair-estimate credential is managed in a dialog on
/// this page, deep-linked with <c>?glassStaffId=</c> exactly as the settings
/// dialog is with <c>?editStaffId=</c>, so the credential never owns a page of
/// its own whose only content is a modal. The secret is write-only: no handler,
/// TempData entry or rendered field ever carries a password back to the
/// browser, and the submitted password is dropped from ModelState as soon as it
/// has been read so a refused post cannot redisplay it. Both the staff account
/// and the credential retain independent expected-version checks. Each dialog
/// resolves its account on its own, not from the list page behind it, so a deep
/// link or a post reaches an account beyond the first page of the list.
/// </remarks>
[Authorize(Policy = StaffRoleNames.Administrator)]
public sealed class IndexModel(
    ListStaffAccounts listStaffAccounts,
    IGetStaffAccount getStaffAccount,
    ICreateStaffAccount createStaffAccount,
    IUpdateStaffAccountSettings updateStaffAccountSettings,
    IDisableStaffAccount disableStaffAccount,
    EnableStaffAccount enableStaffAccount,
    IForceStaffLogout forceStaffLogout,
    IResetStaffPassword resetStaffPassword,
    IDeleteStaffAccount deleteStaffAccount,
    IPerUserExternalCredentialAdministration externalCredentials) : AdministrationPageModel
{
    private const ExternalCredentialProvider GlassProvider =
        ExternalCredentialProvider.GlassRepairEstimate;

    public IReadOnlyList<StaffAccountRow> Rows { get; private set; } = [];
    public bool HasMoreAccounts { get; private set; }
    public int TotalAccounts { get; private set; }

    /// <summary>The list's page; below 1 reads 1, as the Contacts list does.</summary>
    [BindProperty(SupportsGet = true)] public int PageNumber { get; set; } = 1;
    public string NewUserName { get; private set; } = string.Empty;
    public string CreateOperationKey { get; private set; } = NewOperationKey();
    public bool CreatePostSubmitted { get; private set; }
    public Guid SettingsPostStaffId { get; private set; }

    /// <summary>The account whose settings dialog is open, resolved on its own.</summary>
    public StaffAccountRow? SettingsRow { get; private set; }

    /// <summary>
    /// The Role the dialog selects: the one a refused post carried when it
    /// names a defined Role, otherwise the stored one (a refused
    /// settings change keeps the entered values).
    /// </summary>
    public StaffRole? SettingsPostRole => postedRole ?? SettingsRow?.Account.Role;
    private StaffRole? postedRole;
    public bool SettingsPostIsSignOffEngineer { get; private set; }
    public string SettingsPostPrintedName { get; private set; } = string.Empty;
    public string SettingsPostQualifications { get; private set; } = string.Empty;
    public bool SettingsPostIsDefault { get; private set; }
    public long SettingsPostVersion { get; private set; }
    public string? ResetTemporaryPassword { get; private set; }

    /// <summary>The staff account whose Glass's credential the dialog administers.</summary>
    public StaffAccountSummary? GlassAccount { get; private set; }

    /// <summary>What the store holds for that Engineer. Never the secret.</summary>
    public PerUserExternalCredentialStatus? GlassStatus { get; private set; }

    /// <summary>The external account name, kept over a failed post.</summary>
    public string GlassUsername { get; private set; } = string.Empty;

    /// <summary>The chip's word for the stored credential's state.</summary>
    public string GlassStateName => GlassStatus is not { Configured: true }
        ? CaseWorkspaceLabels.GlassCredential.NotSet
        : GlassStatus.Enabled
            ? CaseWorkspaceLabels.GlassCredential.Enabled
            : CaseWorkspaceLabels.GlassCredential.DisabledState;

    public long GlassExpectedVersion { get; private set; }

    public long GlassExpectedStaffAccountVersion { get; private set; }

    public async Task<IActionResult> OnGetAsync(
        Guid? editStaffId,
        Guid? glassStaffId,
        CancellationToken cancellationToken)
    {
        if (!TryGetActor(out var actor)) return Forbid();
        await LoadAsync(actor, cancellationToken);
        if (glassStaffId is { } glassId)
        {
            return await LoadGlassAsync(actor, glassId, cancellationToken) ? Page() : NotFound();
        }
        if (editStaffId is not { } staffId) return Page();

        // Opening Settings changes nothing, so it loads the current version
        // itself; each change the dialog posts carries that version and a
        // stale one is refused there.
        var row = await ResolveRowAsync(actor, staffId, cancellationToken);
        if (row is null) return NotFound();
        var account = row.Account;
        SettingsRow = row;
        SettingsPostStaffId = staffId;
        SettingsPostIsSignOffEngineer = account.SignOff.IsSignOffEngineer;
        SettingsPostPrintedName = account.SignOff.PrintedName ?? string.Empty;
        SettingsPostQualifications = account.SignOff.Qualifications ?? string.Empty;
        SettingsPostIsDefault = account.SignOff.IsDefault;
        SettingsPostVersion = account.Version;
        return Page();
    }

    public Task<IActionResult> OnPostSaveGlassAsync(
        Guid staffId,
        string? username,
        string? password,
        long expectedVersion,
        long expectedStaffAccountVersion,
        CancellationToken cancellationToken)
    {
        GlassUsername = username?.Trim() ?? string.Empty;
        // The submitted secret is read once, here, and removed before any
        // redisplay can reach the model state it would otherwise sit in.
        ModelState.Remove("password");
        return RunGlassAsync(
            staffId,
            expectedVersion,
            expectedStaffAccountVersion,
            async (actor, token) =>
            {
                if (!ValidateGlassCredential(username, password))
                {
                    return null;
                }

                await externalCredentials.ReplaceAsync(
                    actor,
                    staffId,
                    GlassProvider,
                    expectedVersion,
                    expectedStaffAccountVersion,
                    GlassUsername,
                    password!,
                    enabled: true,
                    token);
                return CaseWorkspaceLabels.GlassCredential.Saved;
            },
            cancellationToken);
    }

    public Task<IActionResult> OnPostClearGlassAsync(
        Guid staffId,
        long expectedVersion,
        long expectedStaffAccountVersion,
        CancellationToken cancellationToken) =>
        RunGlassAsync(
            staffId,
            expectedVersion,
            expectedStaffAccountVersion,
            async (actor, token) =>
            {
                await externalCredentials.ClearAsync(
                    actor,
                    staffId,
                    GlassProvider,
                    expectedVersion,
                    expectedStaffAccountVersion,
                    token);
                return CaseWorkspaceLabels.GlassCredential.Cleared;
            },
            cancellationToken);

    private async Task<IActionResult> RunGlassAsync(
        Guid staffId,
        long submittedCredentialVersion,
        long submittedAccountVersion,
        Func<ActionActor, CancellationToken, Task<string?>> operation,
        CancellationToken cancellationToken)
    {
        if (!TryGetActor(out var actor)) return Forbid();
        string? confirmation = null;
        try
        {
            confirmation = await operation(actor, cancellationToken);
            if (confirmation is not null)
            {
                TempData["Confirmation"] = confirmation;
                return RedirectToPage(new { glassStaffId = staffId });
            }
        }
        catch (StaffAuthorizationException)
        {
            return Forbid();
        }
        catch (ArgumentException)
        {
            ModelState.AddModelError(
                string.Empty,
                CaseWorkspaceLabels.GlassCredential.NotAccepted);
        }
        catch (DbUpdateConcurrencyException)
        {
            ModelState.AddModelError(
                string.Empty,
                "The staff account or Glass's credential changed. Reload this page before trying again.");
        }

        await LoadAsync(actor, cancellationToken);
        if (!await LoadGlassAsync(actor, staffId, cancellationToken)) return NotFound();
        // The failed form keeps the versions it was submitted with until the
        // operator reloads the page explicitly.
        GlassExpectedVersion = submittedCredentialVersion;
        GlassExpectedStaffAccountVersion = submittedAccountVersion;
        return Page();
    }

    private bool ValidateGlassCredential(string? username, string? password)
    {
        var valid = true;
        if (string.IsNullOrWhiteSpace(username))
        {
            ModelState.AddModelError(
                string.Empty,
                CaseWorkspaceLabels.GlassCredential.UsernameRequired);
            valid = false;
        }
        if (string.IsNullOrWhiteSpace(password))
        {
            ModelState.AddModelError(
                string.Empty,
                CaseWorkspaceLabels.GlassCredential.PasswordRequired);
            valid = false;
        }

        return valid;
    }

    private async Task<bool> LoadGlassAsync(
        ActionActor actor,
        Guid staffId,
        CancellationToken cancellationToken)
    {
        var row = await ResolveRowAsync(actor, staffId, cancellationToken);
        if (row is null)
        {
            return false;
        }

        var account = row.Account;
        GlassAccount = account;
        GlassStatus = await externalCredentials.GetAsync(actor, staffId, GlassProvider, cancellationToken);
        GlassExpectedVersion = GlassStatus.Version;
        GlassExpectedStaffAccountVersion = account.Version;
        if (GlassUsername.Length == 0)
        {
            GlassUsername = GlassStatus.Username ?? string.Empty;
        }

        return true;
    }

    public Task<IActionResult> OnPostCreateAsync(
        string? userName,
        string? temporaryPassword,
        string? operationKey,
        CancellationToken cancellationToken)
    {
        CreatePostSubmitted = true;
        NewUserName = userName?.Trim() ?? string.Empty;
        return RunAsync(async actor =>
        {
            if (!ValidateOperationKey(operationKey)
                | !Require(NewUserName, "Enter a username.")
                | !Require(temporaryPassword, "Enter a temporary password.")) return null;
            await createStaffAccount.ExecuteAsync(
                new(actor, NewUserName, temporaryPassword!, operationKey!), cancellationToken);
            return "The staff account was created and must change its password at first sign-in.";
        }, cancellationToken);
    }

    public Task<IActionResult> OnPostSettingsAsync(
        Guid staffId,
        string? role,
        bool isSignOffEngineer,
        string? printedName,
        string? qualifications,
        bool isDefaultSignOffEngineer,
        IFormFile? signature,
        long expectedVersion,
        string? operationKey,
        CancellationToken cancellationToken)
    {
        SettingsPostStaffId = staffId;
        SettingsPostIsSignOffEngineer = isSignOffEngineer;
        SettingsPostPrintedName = printedName ?? string.Empty;
        SettingsPostQualifications = qualifications ?? string.Empty;
        SettingsPostIsDefault = isDefaultSignOffEngineer;
        SettingsPostVersion = expectedVersion;
        if (Enum.TryParse<StaffRole>(role, ignoreCase: false, out var selectedRole)
            && Enum.IsDefined(selectedRole))
        {
            postedRole = selectedRole;
        }
        return RunAsync(async actor =>
        {
            if (!RequireStaffId(staffId) || !ValidateOperationKey(operationKey))
            {
                return null;
            }
            if (postedRole is not { } chosenRole)
            {
                ModelState.AddModelError(string.Empty, "Select a supported staff role.");
                return null;
            }
            if (isSignOffEngineer && !Require(printedName, OperatorLabels.StaffAccounts.PrintedNameRequired))
            {
                return null;
            }

            var signatureBytes = await ReadSignatureAsync(signature, cancellationToken);
            if (!ModelState.IsValid) return null;
            try
            {
                await updateStaffAccountSettings.ExecuteAsync(
                    new(
                        actor, staffId, chosenRole, isSignOffEngineer, printedName, qualifications,
                        signatureBytes, isDefaultSignOffEngineer, operationKey!, expectedVersion),
                    cancellationToken);
            }
            catch (ArgumentException exception)
                when (exception.ParamName == nameof(UpdateStaffAccountSettingsRequest.Signature))
            {
                // Core reads the bytes (SignOffSignaturePolicy); the browser's
                // content type alone does not make a file a PNG.
                ModelState.AddModelError(string.Empty, OperatorLabels.StaffAccounts.SignatureInvalid);
                return null;
            }
            return "Account settings saved.";
        }, cancellationToken);
    }

    public Task<IActionResult> OnPostDisableAsync(Guid staffId, long expectedVersion, string? operationKey,
        CancellationToken cancellationToken) => RunAdministrativeActionAsync(staffId, operationKey,
        (actor, validKey) => disableStaffAccount.ExecuteAsync(new(actor, staffId, Reason: null, validKey, expectedVersion), cancellationToken),
        "The account was disabled. Existing browser sessions were revoked.", cancellationToken);

    public Task<IActionResult> OnPostEnableAsync(Guid staffId, long expectedVersion, string? operationKey,
        CancellationToken cancellationToken) => RunAdministrativeActionAsync(staffId, operationKey,
        (actor, validKey) => enableStaffAccount.ExecuteAsync(new(actor, staffId, Reason: null, validKey, expectedVersion), cancellationToken),
        "The account was enabled.", cancellationToken);

    public Task<IActionResult> OnPostForceLogoutAsync(Guid staffId, long expectedVersion, string? operationKey,
        CancellationToken cancellationToken) => RunAdministrativeActionAsync(staffId, operationKey,
        (actor, validKey) => forceStaffLogout.ExecuteAsync(new(actor, staffId, Reason: null, validKey, expectedVersion), cancellationToken),
        "Existing browser sessions were revoked.", cancellationToken);

    public async Task<IActionResult> OnPostResetPasswordAsync(Guid staffId, long expectedVersion, string? operationKey,
        CancellationToken cancellationToken)
    {
        if (!TryGetActor(out var actor)) return Forbid();
        if (!ValidateOperationKey(operationKey) | !RequireStaffId(staffId))
        {
            await LoadAsync(actor, cancellationToken);
            return Page();
        }
        try
        {
            ResetTemporaryPassword = (await resetStaffPassword.ExecuteAsync(
                new(actor, staffId, Reason: null, operationKey!, expectedVersion), cancellationToken)).TemporaryPassword;
            Response.Headers.CacheControl = "no-store, no-cache";
            Response.Headers.Pragma = "no-cache";
        }
        catch (StaffAccountAdministrationException exception) { ModelState.AddModelError(string.Empty, MutationErrorMessage(exception.Error)); }
        catch (ArgumentException) { ModelState.AddModelError(string.Empty, "The change was not accepted."); }
        await LoadAsync(actor, cancellationToken);
        return Page();
    }

    public Task<IActionResult> OnPostDeleteAsync(Guid staffId, long expectedVersion, string? operationKey,
        CancellationToken cancellationToken) => RunAdministrativeActionAsync(staffId, operationKey,
        (actor, validKey) => deleteStaffAccount.ExecuteAsync(new(actor, staffId, Reason: null, validKey, expectedVersion), cancellationToken),
        "The account was deleted.", cancellationToken);

    private async Task<byte[]?> ReadSignatureAsync(IFormFile? signature, CancellationToken cancellationToken)
    {
        if (signature is null) return null;
        if (!string.Equals(signature.ContentType, SignOffSignaturePolicy.MediaType, StringComparison.OrdinalIgnoreCase)
            || signature.Length <= 0 || signature.Length > SignOffSignaturePolicy.MaximumBytes)
        {
            ModelState.AddModelError(string.Empty, OperatorLabels.StaffAccounts.SignatureInvalid);
            return null;
        }
        await using var content = new MemoryStream((int)signature.Length);
        await signature.CopyToAsync(content, cancellationToken);
        return content.ToArray();
    }

    private Task<IActionResult> RunAdministrativeActionAsync(Guid staffId, string? operationKey,
        Func<ActionActor, string, Task> action, string confirmation, CancellationToken cancellationToken) => RunAsync(async actor =>
    {
        if (!ValidateOperationKey(operationKey) | !RequireStaffId(staffId)) return null;
        await action(actor, operationKey!);
        return confirmation;
    }, cancellationToken);

    private async Task<IActionResult> RunAsync(Func<ActionActor, Task<string?>> operation, CancellationToken cancellationToken)
    {
        if (!TryGetActor(out var actor)) return Forbid();
        string? confirmation = null;
        try { confirmation = await operation(actor); }
        catch (StaffAccountAdministrationException exception) { ModelState.AddModelError(string.Empty, MutationErrorMessage(exception.Error)); }
        catch (ArgumentException) { ModelState.AddModelError(string.Empty, "The change was not accepted."); }
        if (confirmation is not null)
        {
            TempData["Confirmation"] = confirmation;
            return RedirectToPage();
        }
        CreateOperationKey = NewOperationKey();
        await LoadAsync(actor, cancellationToken);
        SettingsRow = await ResolveRowAsync(actor, SettingsPostStaffId, cancellationToken);
        return Page();
    }

    private bool ValidateOperationKey(string? operationKey)
    {
        if (IsOperationKeyValid(operationKey)) return true;
        ModelState.AddModelError(string.Empty, "The form has expired. Retry the operation.");
        return false;
    }

    private bool RequireStaffId(Guid staffId)
    {
        if (staffId != Guid.Empty) return true;
        ModelState.AddModelError(string.Empty, "The form has expired. Retry the operation.");
        return false;
    }

    private bool Require(string? value, string message)
    {
        if (!string.IsNullOrWhiteSpace(value)) return true;
        ModelState.AddModelError(string.Empty, message);
        return false;
    }

    private static string MutationErrorMessage(StaffAccountAdministrationError error) => error switch
    {
        StaffAccountAdministrationError.StaffAccountNotFound => "The staff account no longer exists.",
        StaffAccountAdministrationError.StaleVersion => "The staff account changed. Reload and try again.",
        StaffAccountAdministrationError.DuplicateUserName => "That username is already assigned.",
        StaffAccountAdministrationError.LastAdministrator => "The change was denied because at least one enabled Administrator must remain.",
        StaffAccountAdministrationError.AssignedToOpenCases => "The account is the Engineer or Sign-off Engineer on open cases. Reassign those cases first.",
        StaffAccountAdministrationError.SelfAction => "An account cannot act on itself.",
        StaffAccountAdministrationError.OperationConflict => "The form was already used for a different operation. Retry from the current page.",
        StaffAccountAdministrationError.SignOffPrintedNameRequired => OperatorLabels.StaffAccounts.PrintedNameRequired,
        StaffAccountAdministrationError.IneligibleSignOffEngineer => OperatorLabels.StaffAccounts.DefaultRequiresEligible,
        _ => "The change was not accepted."
    };

    private async Task LoadAsync(ActionActor actor, CancellationToken cancellationToken)
    {
        // One page of 50 with a pager (#1542); a POST redisplays page 1.
        PageNumber = Math.Clamp(PageNumber, 1, ListStaffAccounts.MaximumPageNumber);
        var accounts = await listStaffAccounts.ExecuteAsync(new(actor, PageNumber), cancellationToken);
        HasMoreAccounts = accounts.HasMoreAccounts;
        TotalAccounts = accounts.TotalAccounts;
        var currentOperatorId = CurrentOperatorId(actor);
        var glassByAccount = await externalCredentials.GetManyAsync(
            actor,
            accounts.Accounts.Select(account => account.Id).ToArray(),
            GlassProvider,
            cancellationToken);
        var rows = new List<StaffAccountRow>(accounts.Accounts.Count);
        foreach (var account in accounts.Accounts)
        {
            // Decision M (v26): the Glass's column puts each account's credential on
            // the list; the credential itself is still managed from the account.
            rows.Add(new StaffAccountRow(
                account,
                account.Id == currentOperatorId,
                glassByAccount.GetValueOrDefault(account.Id)));
        }
        Rows = rows;
    }

    /// <summary>
    /// One account by id, read directly rather than found in <see cref="Rows"/>:
    /// the list holds only the page shown, and a dialog must open for any
    /// account. An empty id is no account; so is an unknown one.
    /// </summary>
    private async Task<StaffAccountRow?> ResolveRowAsync(
        ActionActor actor,
        Guid staffId,
        CancellationToken cancellationToken)
    {
        if (staffId == Guid.Empty)
        {
            return null;
        }

        var result = await getStaffAccount.ExecuteAsync(new(actor, staffId), cancellationToken);
        return result is null
            ? null
            : new StaffAccountRow(result.Account, result.Account.Id == CurrentOperatorId(actor));
    }

    private static Guid? CurrentOperatorId(ActionActor actor) =>
        Guid.TryParse(actor.SubjectId, out var id) ? id : null;
}

public sealed record StaffAccountRow(
    StaffAccountSummary Account,
    bool IsCurrentOperator,
    PerUserExternalCredentialStatus? Glass = null)
{
    /// <summary>The Glass's column: Not set, Disabled, or the login username.</summary>
    public string GlassLabel => Glass switch
    {
        null or { Configured: false } => CaseWorkspaceLabels.GlassCredential.NotSet,
        { Enabled: false } => "Disabled",
        { Username: { Length: > 0 } username } => username,
        _ => "Set"
    };
}
