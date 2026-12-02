
namespace Pegasus.Core.Identity;

public sealed record StaffAccountSummary(
    Guid Id,
    string UserName,
    bool IsEnabled,
    bool MustChangePassword,
    StaffRole Role)
{
    public long Version { get; init; }

    public StaffAccountSignOffState SignOff { get; init; } =
        StaffAccountSignOffState.NotConfigured;

    /// <summary>When the person last opened the Work Centre (Work Centre D8); null before their first open.</summary>
    public DateTimeOffset? WorkCentreLastSeenUtc { get; init; }
}

public sealed record StaffAccountSignOffState(
    bool IsSignOffEngineer,
    string? PrintedName,
    string? Qualifications,
    bool HasSignature,
    bool IsDefault)
{
    public static StaffAccountSignOffState NotConfigured { get; } =
        new(false, null, null, false, false);
}

/// <summary>
/// An eligible sign-off Engineer, without the signature bytes (up to 1 MiB):
/// those are read by <see cref="IStaffAccountQueries.GetSignOffSignatureAsync"/>
/// only where a report is composed.
/// </summary>
public sealed record SignOffEngineerProfile(
    Guid StaffId,
    string PrintedName,
    string? Qualifications,
    bool IsDefault);

public sealed record SignOffSignature(byte[] Content, string ContentType);

public sealed record ListStaffAccountsRequest(
    ActionActor Actor,
    int PageNumber = 1,
    int PageSize = ListStaffAccounts.DefaultPageSize);

/// <summary>
/// One page of the staff accounts and the count of every account, which the
/// list's heading shows on each page.
/// </summary>
public sealed record ListStaffAccountsResult(
    IReadOnlyList<StaffAccountSummary> Accounts,
    int PageNumber,
    int PageSize,
    bool HasPreviousPage,
    bool HasMoreAccounts,
    int TotalAccounts);

public sealed record GetStaffAccountRequest(
    ActionActor Actor,
    Guid StaffId);

public sealed record GetStaffAccountResult(StaffAccountSummary Account);

public sealed record CreateStaffAccountRequest(
    ActionActor Actor,
    string UserName,
    string TemporaryPassword,
    string OperationKey);

public sealed record CreateStaffAccountResult(
    StaffAccountSummary Account,
    bool WasReplay);

public sealed record DisableStaffAccountRequest(
    ActionActor Actor,
    Guid StaffId,
    string? Reason,
    string OperationKey,
    long ExpectedVersion = 0);

public sealed record DisableStaffAccountResult(
    StaffAccountSummary Account,
    bool WasReplay);

public sealed record UpdateStaffAccountSettingsRequest(
    ActionActor Actor,
    Guid StaffId,
    StaffRole Role,
    bool IsSignOffEngineer,
    string? PrintedName,
    string? Qualifications,
    byte[]? Signature,
    bool IsDefaultSignOffEngineer,
    string OperationKey,
    long ExpectedVersion,
    string? Reason = null);

public sealed record UpdateStaffAccountSettingsResult(
    StaffAccountSummary Account,
    bool WasReplay);

public sealed record EnableStaffAccountRequest(
    ActionActor Actor,
    Guid StaffId,
    string? Reason,
    string OperationKey,
    long ExpectedVersion = 0);

public sealed record EnableStaffAccountResult(
    StaffAccountSummary Account,
    bool WasReplay);

public sealed record ForceStaffLogoutRequest(
    ActionActor Actor,
    Guid StaffId,
    string? Reason,
    string OperationKey,
    long ExpectedVersion = 0);

public sealed record ForceStaffLogoutResult(
    Guid StaffId,
    bool WasReplay);

public sealed record ResetStaffPasswordRequest(
    ActionActor Actor,
    Guid StaffId,
    string? Reason,
    string OperationKey,
    long ExpectedVersion = 0);

public sealed class ResetStaffPasswordResult(
    Guid staffId,
    string temporaryPassword,
    bool wasReplay)
{
    public Guid StaffId { get; } = staffId;
    public string TemporaryPassword { get; } = temporaryPassword;
    public bool WasReplay { get; } = wasReplay;
    public override string ToString() => nameof(ResetStaffPasswordResult);
}

public sealed record DeleteStaffAccountRequest(
    ActionActor Actor,
    Guid StaffId,
    string? Reason,
    string OperationKey,
    long ExpectedVersion = 0);

public sealed record DeleteStaffAccountResult(
    Guid StaffId,
    bool CredentialsCleared,
    bool WasReplay);

public sealed record StaffAccountQuerySlice(
    IReadOnlyList<StaffAccountSummary> Accounts,
    bool HasMoreAccounts);

public interface IStaffAccountQueries
{
    Task<StaffAccountQuerySlice> ListAsync(
        int offset,
        int limit,
        CancellationToken cancellationToken);

    Task<StaffAccountSummary?> GetAsync(
        Guid staffId,
        CancellationToken cancellationToken);

    Task<IReadOnlyList<StaffAccountSummary>> GetManyAsync(
        IReadOnlyCollection<Guid> staffIds,
        CancellationToken cancellationToken);

    /// <summary>
    /// The current username of each id that names an account; an id with no
    /// account is absent.
    /// </summary>
    async Task<IReadOnlyDictionary<Guid, string>> GetNamesAsync(
        IReadOnlyCollection<Guid> staffIds,
        CancellationToken cancellationToken) =>
        (await GetManyAsync(staffIds, cancellationToken))
            .ToDictionary(account => account.Id, account => account.UserName);

    /// <summary>
    /// The username of every account, disabled ones included: what a person
    /// picker offers, with no cap, so an account past the hundredth is still
    /// offered and kept (#1542). This form walks <see cref="ListAsync"/>; the
    /// SQL store reads the two columns in one statement.
    /// </summary>
    async Task<IReadOnlyDictionary<Guid, string>> ListNamesAsync(CancellationToken cancellationToken)
    {
        var names = new Dictionary<Guid, string>();
        for (var offset = 0; ; offset += ListStaffAccounts.MaximumPageSize)
        {
            var slice = await ListAsync(offset, ListStaffAccounts.MaximumPageSize, cancellationToken);
            foreach (var account in slice.Accounts)
            {
                names[account.Id] = account.UserName;
            }

            if (!slice.HasMoreAccounts)
            {
                return names;
            }
        }
    }

    /// <summary>How many accounts there are; the SQL store counts them in one statement.</summary>
    async Task<int> CountAsync(CancellationToken cancellationToken) =>
        (await ListNamesAsync(cancellationToken)).Count;

    Task<IReadOnlyList<SignOffEngineerProfile>> ListSignOffEngineersAsync(
        CancellationToken cancellationToken);

    /// <summary>The signature of an eligible sign-off Engineer, or null when the account is not eligible.</summary>
    Task<SignOffSignature?> GetSignOffSignatureAsync(
        Guid staffId,
        CancellationToken cancellationToken);
}

public interface ICreateStaffAccountStore
{
    Task<CreateStaffAccountResult> CreateAsync(
        CreateStaffAccountRequest request,
        CancellationToken cancellationToken);
}

public interface IDisableStaffAccountStore
{
    Task<DisableStaffAccountResult> DisableAsync(
        DisableStaffAccountRequest request,
        CancellationToken cancellationToken);
}

public interface IUpdateStaffAccountSettingsStore
{
    Task<UpdateStaffAccountSettingsResult> UpdateAsync(
        UpdateStaffAccountSettingsRequest request,
        CancellationToken cancellationToken);
}

public interface IEnableStaffAccountStore
{
    Task<EnableStaffAccountResult> EnableAsync(
        EnableStaffAccountRequest request,
        CancellationToken cancellationToken);
}

public interface IForceStaffLogoutStore
{
    Task<ForceStaffLogoutResult> ForceLogoutAsync(
        ForceStaffLogoutRequest request,
        CancellationToken cancellationToken);
}

public interface IResetStaffPasswordStore
{
    Task<ResetStaffPasswordResult> ResetPasswordAsync(
        ResetStaffPasswordRequest request,
        CancellationToken cancellationToken);
}

public interface IDeleteStaffAccountStore
{
    Task<DeleteStaffAccountResult> DeleteAsync(
        DeleteStaffAccountRequest request,
        CancellationToken cancellationToken);
}

public interface IGetStaffAccount
{
    Task<GetStaffAccountResult?> ExecuteAsync(
        GetStaffAccountRequest request,
        CancellationToken cancellationToken);
}

public interface ICreateStaffAccount
{
    Task<CreateStaffAccountResult> ExecuteAsync(
        CreateStaffAccountRequest request,
        CancellationToken cancellationToken);
}

public interface IDisableStaffAccount
{
    Task<DisableStaffAccountResult> ExecuteAsync(
        DisableStaffAccountRequest request,
        CancellationToken cancellationToken);
}

public interface IUpdateStaffAccountSettings
{
    Task<UpdateStaffAccountSettingsResult> ExecuteAsync(
        UpdateStaffAccountSettingsRequest request,
        CancellationToken cancellationToken);
}

public interface IForceStaffLogout
{
    Task<ForceStaffLogoutResult> ExecuteAsync(
        ForceStaffLogoutRequest request,
        CancellationToken cancellationToken);
}

public interface IResetStaffPassword
{
    Task<ResetStaffPasswordResult> ExecuteAsync(
        ResetStaffPasswordRequest request,
        CancellationToken cancellationToken);
}

public interface IDeleteStaffAccount
{
    Task<DeleteStaffAccountResult> ExecuteAsync(
        DeleteStaffAccountRequest request,
        CancellationToken cancellationToken);
}

public sealed class ListStaffAccounts(IStaffAccountQueries queries)
{
    public const int MaximumPageSize = 100;

    /// <summary>The Staff accounts list's page: 50 accounts.</summary>
    public const int DefaultPageSize = 50;

    /// <summary>The last page of <see cref="DefaultPageSize"/> whose first row's offset fits an <see cref="int"/>.</summary>
    public const int MaximumPageNumber = int.MaxValue / DefaultPageSize;

    private readonly IStaffAccountQueries _queries =
        queries ?? throw new ArgumentNullException(nameof(queries));

    public async Task<ListStaffAccountsResult> ExecuteAsync(
        ListStaffAccountsRequest request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(request.Actor);
        StaffAuthorization.Require(request.Actor, StaffAccessRight.ManageStaffAccounts);
        ValidatePage(request.PageNumber, request.PageSize);

        var offset = ((long)request.PageNumber - 1L) * request.PageSize;
        if (offset > int.MaxValue)
        {
            throw new ArgumentOutOfRangeException(
                nameof(request),
                "The requested staff-account page is outside the supported range.");
        }

        var sliceRead = _queries.ListAsync(
            (int)offset,
            request.PageSize,
            cancellationToken);
        var countRead = _queries.CountAsync(cancellationToken);
        await Task.WhenAll(sliceRead, countRead);
        var slice = await sliceRead;
        return new(
            slice.Accounts,
            request.PageNumber,
            request.PageSize,
            request.PageNumber > 1,
            slice.HasMoreAccounts,
            await countRead);
    }

    internal static void ValidateMaximumResults(int maximumResults, string parameterName)
    {
        if (maximumResults < 1 || maximumResults > MaximumPageSize)
        {
            throw new ArgumentOutOfRangeException(
                parameterName,
                $"Staff-account queries must request between 1 and {MaximumPageSize} rows.");
        }
    }

    private static void ValidatePage(int pageNumber, int pageSize)
    {
        if (pageNumber < 1)
        {
            throw new ArgumentOutOfRangeException(
                nameof(pageNumber),
                "The staff-account page number must be positive.");
        }

        ValidateMaximumResults(pageSize, nameof(pageSize));
    }
}

public sealed class GetStaffAccount(IStaffAccountQueries queries)
    : IGetStaffAccount
{
    private readonly IStaffAccountQueries _queries =
        queries ?? throw new ArgumentNullException(nameof(queries));

    public async Task<GetStaffAccountResult?> ExecuteAsync(
        GetStaffAccountRequest request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(request.Actor);
        StaffAuthorization.Require(request.Actor, StaffAccessRight.ManageStaffAccounts);
        StaffAccountAdministrationPolicy.RequireStaffId(request.StaffId);

        var account = await _queries.GetAsync(request.StaffId, cancellationToken);
        return account is null ? null : new(account);
    }
}

public sealed class CreateStaffAccount(ICreateStaffAccountStore store)
    : ICreateStaffAccount
{
    private readonly ICreateStaffAccountStore _store =
        store ?? throw new ArgumentNullException(nameof(store));

    public Task<CreateStaffAccountResult> ExecuteAsync(
        CreateStaffAccountRequest request,
        CancellationToken cancellationToken) =>
        _store.CreateAsync(
            StaffAccountAdministrationPolicy.Normalize(request),
            cancellationToken);
}

public sealed class DisableStaffAccount(IDisableStaffAccountStore store)
    : IDisableStaffAccount
{
    private readonly IDisableStaffAccountStore _store =
        store ?? throw new ArgumentNullException(nameof(store));

    public Task<DisableStaffAccountResult> ExecuteAsync(
        DisableStaffAccountRequest request,
        CancellationToken cancellationToken) =>
        _store.DisableAsync(
            StaffAccountAdministrationPolicy.Normalize(request),
            cancellationToken);
}

public sealed class UpdateStaffAccountSettings(IUpdateStaffAccountSettingsStore store)
    : IUpdateStaffAccountSettings
{
    private readonly IUpdateStaffAccountSettingsStore _store =
        store ?? throw new ArgumentNullException(nameof(store));

    public Task<UpdateStaffAccountSettingsResult> ExecuteAsync(
        UpdateStaffAccountSettingsRequest request,
        CancellationToken cancellationToken) =>
        _store.UpdateAsync(
            StaffAccountAdministrationPolicy.Normalize(request),
            cancellationToken);
}

public sealed class EnableStaffAccount(IEnableStaffAccountStore store)
{
    private readonly IEnableStaffAccountStore _store =
        store ?? throw new ArgumentNullException(nameof(store));

    public Task<EnableStaffAccountResult> ExecuteAsync(
        EnableStaffAccountRequest request,
        CancellationToken cancellationToken) =>
        _store.EnableAsync(
            StaffAccountAdministrationPolicy.Normalize(request),
            cancellationToken);
}

public sealed class ForceStaffLogout(IForceStaffLogoutStore store) : IForceStaffLogout
{
    private readonly IForceStaffLogoutStore _store =
        store ?? throw new ArgumentNullException(nameof(store));

    public Task<ForceStaffLogoutResult> ExecuteAsync(
        ForceStaffLogoutRequest request,
        CancellationToken cancellationToken) =>
        _store.ForceLogoutAsync(StaffAccountAdministrationPolicy.Normalize(request), cancellationToken);
}

public sealed class ResetStaffPassword(IResetStaffPasswordStore store) : IResetStaffPassword
{
    private readonly IResetStaffPasswordStore _store =
        store ?? throw new ArgumentNullException(nameof(store));

    public Task<ResetStaffPasswordResult> ExecuteAsync(
        ResetStaffPasswordRequest request,
        CancellationToken cancellationToken) =>
        _store.ResetPasswordAsync(StaffAccountAdministrationPolicy.Normalize(request), cancellationToken);
}

public sealed class DeleteStaffAccount(IDeleteStaffAccountStore store) : IDeleteStaffAccount
{
    private readonly IDeleteStaffAccountStore _store =
        store ?? throw new ArgumentNullException(nameof(store));

    public Task<DeleteStaffAccountResult> ExecuteAsync(
        DeleteStaffAccountRequest request,
        CancellationToken cancellationToken) =>
        _store.DeleteAsync(StaffAccountAdministrationPolicy.Normalize(request), cancellationToken);
}

public static class SignOffSignaturePolicy
{
    public const string MediaType = "image/png";
    public const int MaximumBytes = 1024 * 1024;

    private static ReadOnlySpan<byte> PngSignature =>
        [0x89, 0x50, 0x4e, 0x47, 0x0d, 0x0a, 0x1a, 0x0a];

    public static byte[]? Validate(byte[]? signature, string parameterName)
    {
        if (signature is null)
        {
            return null;
        }

        if (signature.Length == 0
            || signature.Length > MaximumBytes
            || !signature.AsSpan().StartsWith(PngSignature))
        {
            throw new ArgumentException(
                "The signature must be a non-empty PNG image no larger than 1 MiB.",
                parameterName);
        }

        return signature.ToArray();
    }
}

public static class SignOffEngineerEligibility
{
    public static bool IsEligible(
        bool isEnabled,
        bool isSignOffEngineer,
        byte[]? signature) =>
        IsEligible(isEnabled, isSignOffEngineer, signature is { Length: > 0 });

    public static bool IsEligible(
        bool isEnabled,
        bool isSignOffEngineer,
        bool hasSignature) =>
        isEnabled
        && isSignOffEngineer
        && hasSignature;
}

public static class StaffAccountAdministrationPolicy
{
    public const int MaximumUserNameLength = 256;
    public const int MaximumPasswordLength = 256;
    public const int MinimumPasswordLength = 8;
    public const int MaximumReasonLength = 1000;
    public const int MaximumOperationKeyLength = 100;
    public const int MaximumSignOffPrintedNameLength = 256;
    public const int MaximumSignOffQualificationsLength = 500;

    public static CreateStaffAccountRequest Normalize(CreateStaffAccountRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        RequireAdministrator(request.Actor, StaffAccessRight.ManageStaffAccounts);
        ValidateTemporaryPassword(request.TemporaryPassword, nameof(request.TemporaryPassword));

        return request with
        {
            UserName = NormalizeRequiredText(
                request.UserName,
                MaximumUserNameLength,
                nameof(request.UserName)),
            OperationKey = NormalizeRequiredText(
                request.OperationKey,
                MaximumOperationKeyLength,
                nameof(request.OperationKey))
        };
    }

    public static DisableStaffAccountRequest Normalize(DisableStaffAccountRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        RequireAdministrator(request.Actor, StaffAccessRight.ManageStaffAccounts);
        RequireStaffId(request.StaffId);
        RequireDifferentStaffAccount(request.Actor, request.StaffId);
        RequireExpectedVersion(request.ExpectedVersion);
        var normalized = request with
        {
            Reason = NormalizeOptionalText(
                request.Reason,
                MaximumReasonLength,
                nameof(request.Reason)),
            OperationKey = NormalizeRequiredText(
                request.OperationKey,
                MaximumOperationKeyLength,
                nameof(request.OperationKey))
        };
        return normalized;
    }

    public static UpdateStaffAccountSettingsRequest Normalize(UpdateStaffAccountSettingsRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        RequireAdministrator(request.Actor, StaffAccessRight.ManageStaffAccounts);
        RequireStaffId(request.StaffId);
        if (!Enum.IsDefined(request.Role))
        {
            throw new ArgumentException(
                "A staff account requires one recognized current role.",
                nameof(request));
        }
        if (request.ExpectedVersion < 0)
        {
            throw new ArgumentOutOfRangeException(
                nameof(request),
                "The account version cannot be negative.");
        }

        var isSignOffEngineer = request.IsSignOffEngineer;
        var isDefaultSignOffEngineer = isSignOffEngineer
            && request.IsDefaultSignOffEngineer;
        var printedName = isSignOffEngineer
            ? NormalizeOptionalText(
                request.PrintedName,
                MaximumSignOffPrintedNameLength,
                nameof(request.PrintedName))
            : null;
        if (isSignOffEngineer && printedName is null)
        {
            throw new StaffAccountAdministrationException(
                StaffAccountAdministrationError.SignOffPrintedNameRequired);
        }

        var normalized = request with
        {
            PrintedName = printedName,
            Qualifications = isSignOffEngineer
                ? NormalizeOptionalText(
                    request.Qualifications,
                    MaximumSignOffQualificationsLength,
                    nameof(request.Qualifications))
                : null,
            Signature = isSignOffEngineer
                ? SignOffSignaturePolicy.Validate(request.Signature, nameof(request.Signature))
                : null,
            IsSignOffEngineer = isSignOffEngineer,
            IsDefaultSignOffEngineer = isDefaultSignOffEngineer,
            OperationKey = NormalizeRequiredText(
                request.OperationKey,
                MaximumOperationKeyLength,
                nameof(request.OperationKey)),
            Reason = NormalizeOptionalText(
                request.Reason,
                MaximumReasonLength,
                nameof(request.Reason))
        };
        return normalized;
    }

    public static EnableStaffAccountRequest Normalize(EnableStaffAccountRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        RequireAdministrator(request.Actor, StaffAccessRight.ManageStaffAccounts);
        RequireStaffId(request.StaffId);
        RequireExpectedVersion(request.ExpectedVersion);
        var normalized = request with
        {
            Reason = NormalizeOptionalText(
                request.Reason,
                MaximumReasonLength,
                nameof(request.Reason)),
            OperationKey = NormalizeRequiredText(
                request.OperationKey,
                MaximumOperationKeyLength,
                nameof(request.OperationKey))
        };
        return normalized;
    }

    public static ForceStaffLogoutRequest Normalize(ForceStaffLogoutRequest request)
    {
        var normalized = NormalizeAdministrativeAction(
            request,
            request.Actor,
            request.StaffId,
            request.Reason,
            request.OperationKey,
            (reason, operationKey) => request with
        {
            Reason = reason,
            OperationKey = operationKey
        });
        RequireExpectedVersion(normalized.ExpectedVersion);
        return normalized;
    }

    public static ResetStaffPasswordRequest Normalize(ResetStaffPasswordRequest request)
    {
        var normalized = NormalizeAdministrativeAction(
            request,
            request.Actor,
            request.StaffId,
            request.Reason,
            request.OperationKey,
            (reason, operationKey) => request with
        {
            Reason = reason,
            OperationKey = operationKey
        });
        RequireExpectedVersion(normalized.ExpectedVersion);
        return normalized;
    }

    public static DeleteStaffAccountRequest Normalize(DeleteStaffAccountRequest request)
    {
        var normalized = NormalizeAdministrativeAction(
            request,
            request.Actor,
            request.StaffId,
            request.Reason,
            request.OperationKey,
            (reason, operationKey) => request with
        {
            Reason = reason,
            OperationKey = operationKey
        });
        RequireExpectedVersion(normalized.ExpectedVersion);
        return normalized;
    }

    private static void RequireExpectedVersion(long expectedVersion)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(expectedVersion);
    }

    internal static void ValidateTemporaryPassword(string value, string parameterName)
    {
        ArgumentNullException.ThrowIfNull(value, parameterName);
        if (value.Length < MinimumPasswordLength || value.Length > MaximumPasswordLength)
        {
            throw new ArgumentException(
                $"The temporary password must contain between {MinimumPasswordLength} and " +
                $"{MaximumPasswordLength} characters.",
                parameterName);
        }
    }

    internal static void RequireStaffId(Guid staffId)
    {
        if (staffId == Guid.Empty)
        {
            throw new ArgumentException("A staff account identifier is required.", nameof(staffId));
        }
    }

    internal static void RequireDifferentStaffAccount(ActionActor actor, Guid staffId)
    {
        if (actor.Kind == ActorKind.Staff
            && Guid.TryParse(actor.SubjectId, out var actorStaffId)
            && actorStaffId == staffId)
        {
            throw new StaffAccountAdministrationException(
                StaffAccountAdministrationError.SelfAction);
        }
    }

    private static T NormalizeAdministrativeAction<T>(
        T request,
        ActionActor actor,
        Guid staffId,
        string? reason,
        string operationKey,
        Func<string?, string, T> normalized)
        where T : class
    {
        ArgumentNullException.ThrowIfNull(request);
        RequireAdministrator(actor, StaffAccessRight.ManageStaffAccounts);
        RequireStaffId(staffId);
        RequireDifferentStaffAccount(actor, staffId);
        return normalized(
            NormalizeOptionalText(reason, MaximumReasonLength, nameof(reason)),
            NormalizeRequiredText(operationKey, MaximumOperationKeyLength, nameof(operationKey)));
    }

    internal static string NormalizeRequiredText(
        string value,
        int maximumLength,
        string parameterName)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            throw new ArgumentException("A non-empty value is required.", parameterName);
        }

        var normalized = value.Trim();
        if (normalized.Length > maximumLength)
        {
            throw new ArgumentException(
                $"The value cannot exceed {maximumLength} characters.",
                parameterName);
        }

        return normalized;
    }

    internal static string? NormalizeOptionalText(
        string? value,
        int maximumLength,
        string parameterName)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        var normalized = value.Trim();
        if (normalized.Length > maximumLength)
        {
            throw new ArgumentException(
                $"The value cannot exceed {maximumLength} characters.",
                parameterName);
        }

        return normalized;
    }

    private static void RequireAdministrator(ActionActor actor, StaffAccessRight accessRight)
    {
        ArgumentNullException.ThrowIfNull(actor);
        StaffAuthorization.Require(actor, accessRight);
    }
}

public enum StaffAccountAdministrationError
{
    DuplicateUserName,
    InvalidAccount,
    StaffAccountNotFound,
    DisabledAccount,
    LastAdministrator,
    AssignedToOpenCases,
    SelfAction,
    OperationConflict,
    StaleVersion,
    SignOffPrintedNameRequired,
    IneligibleSignOffEngineer
}

public sealed class StaffAccountAdministrationException(
    StaffAccountAdministrationError error)
    : Exception("The staff account request could not be completed.")
{
    public StaffAccountAdministrationError Error { get; } = error;
}
