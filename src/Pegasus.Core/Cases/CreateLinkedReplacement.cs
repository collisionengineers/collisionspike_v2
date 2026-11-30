using Pegasus.Core.Identity;
using Pegasus.Core.Custody;
using Pegasus.Core.Intake;

namespace Pegasus.Core.Cases;

/// <summary>
/// The only wrong-principal correction path. The persistence port closes the immutable
/// original, allocates the corrected identity, and records reciprocal linkage in one commit.
/// The same commit cancels the original's open tasks, each with the correction's reason
/// (operator, 16 October 2026).
/// </summary>
public sealed class CreateLinkedReplacement(
    ILinkedCaseReplacementStore store,
    ICommittedExternalWorkPublisher committedExternalWorkPublisher) : ICreateLinkedReplacement
{
    private readonly ILinkedCaseReplacementStore _store =
        store ?? throw new ArgumentNullException(nameof(store));

    public async Task<CaseAcceptanceOutcome> ExecuteAsync(
        CreateLinkedReplacementRequest request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.CaseId == Guid.Empty)
        {
            throw new ArgumentException("The original case identifier is required.", nameof(request));
        }

        if (request.ExpectedVersion < 0)
        {
            throw new ArgumentOutOfRangeException(
                nameof(request),
                "The expected case version cannot be negative.");
        }

        ArgumentNullException.ThrowIfNull(request.Actor);
        StaffAuthorization.Require(request.Actor, StaffAccessRight.PerformCasework);
        RequireText(request.OperationKey, 100, "An operation key is required.", nameof(request));
        RequireText(request.Reason, 500, "A replacement reason is required.", nameof(request));
        RequireText(request.EditLeaseToken, 128, "An active edit lease token is required.", nameof(request));
        var principalCode = CasePrincipalCode.Normalize(request.ReplacementPrincipalCode);

        var origin = await _store.GetOriginChannelAsync(request.CaseId, cancellationToken);
        if (!CorrectPrincipalPolicy.IsOffered(origin))
        {
            throw new InvalidOperationException(CorrectPrincipalPolicy.RefusalMessage);
        }

        var outcome = await _store.CreateAsync(
            request with
            {
                OperationKey = request.OperationKey.Trim(),
                Reason = request.Reason.Trim(),
                EditLeaseToken = request.EditLeaseToken.Trim(),
                ReplacementPrincipalCode = principalCode
            },
            cancellationToken);
        if (!outcome.IsDuplicate)
        {
            await committedExternalWorkPublisher.PublishAsync(
                outcome.CustodyWorkId,
                cancellationToken);
        }

        return outcome;
    }

    private static void RequireText(
        string value,
        int maximumLength,
        string message,
        string parameterName)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            throw new ArgumentException(message, parameterName);
        }

        if (value.Trim().Length > maximumLength)
        {
            throw new ArgumentOutOfRangeException(
                parameterName,
                $"The value cannot exceed {maximumLength} characters.");
        }
    }
}

/// <summary>
/// Correct principal is not offered on a Case that came in through the Principal API:
/// the key's Principal is known, so a mistaken instruction is closed or rejected, never
/// re-principalled (operator, 30 November 2026; R1363). One rule for the use case and the
/// Case page.
/// </summary>
public static class CorrectPrincipalPolicy
{
    public const string RefusalMessage = "A Case that came in through the Principal API keeps its Principal.";

    public static bool IsOffered(IntakeSourceChannel? originChannel) =>
        originChannel != IntakeSourceChannel.PrincipalApi;
}
