using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using ModelContextProtocol;
using Pegasus.Core.Address;
using Pegasus.Core.Cases;
using Pegasus.Core.Identity;
using Pegasus.Core.Intake;
using Pegasus.Core.PhotoCapture;
using Pegasus.Core.Workflow;

namespace Pegasus.Web.Mcp;

/// <summary>
/// Translates Core refusals into content-safe MCP errors. Domain exceptions
/// carry deliberately safe messages (version conflicts, lease state,
/// operation replays, validation refusals, a photo link's refusals) and pass through; anything
/// unexpected collapses to a generic failure so no infrastructure detail
/// crosses the boundary. The three edit-guard refusals name which guard
/// refused and the current case version, so the Automation Actor can reload
/// and reacquire rather than retry blindly; no token or other holder material
/// crosses the boundary with them. A refused request to edit names
/// why: already asked, declined or no answer.
/// </summary>
internal static class AutomationMcpErrors
{
    public const int MaximumDocumentBytes = Pegasus.Core.Documents.DocumentUploadLimits.MaximumContentBytes;

    public static async Task<TResult> ExecuteAsync<TResult>(
        AutomationActorContext context,
        Func<Task<TResult>> action)
    {
        ArgumentNullException.ThrowIfNull(context);
        try
        {
            return await action();
        }
        catch (McpException)
        {
            throw;
        }
        catch (StaffAuthorizationException)
        {
            // A member of staff reads the operator's sentence; the
            // Automation Actor the one that names it.
            throw new McpException(context.IsStaff
                ? Pegasus.Web.Presentation.OperatorLabels.DesktopSignIn.ActionNotAllowed
                : "The Automation actor is not authorized for this action.");
        }
        catch (CaseEditLeaseExpiredException exception)
        {
            throw new McpException(
                "Refused: no active edit authority is held for this case. The case is at version "
                + $"{exception.CaseVersion}; claim edit authority again with pegasus_edit_begin, "
                + "or omit editLeaseToken so the write holds the lease for its one command.");
        }
        catch (CaseEditLeaseConflictException exception)
        {
            throw new McpException(
                "Refused: case edit authority is already held. The case is at version "
                + $"{exception.CaseVersion}; if this caller holds it from pegasus_edit_begin, present "
                + "that editLeaseToken; if a member of staff is editing the Case, ask them to hand it "
                + "over with pegasus_edit_begin and takeOver true, which waits up to 45 seconds for "
                + "their answer; otherwise reload and reacquire rather than retrying.");
        }
        catch (CaseVersionConflictException exception)
        {
            throw new McpException(
                "Refused: the case changed since it was read. The case is at version "
                + $"{exception.ActualVersion}, not {exception.ExpectedVersion}; reload and "
                + "reacquire rather than retrying.");
        }
        catch (CaseEditRequestRefusedException exception)
        {
            throw new McpException(exception.Refusal switch
            {
                CaseEditRequestRefusal.AlreadyAsked =>
                    "Refused: another editor has already asked to edit this Case. The case is at version "
                    + $"{exception.CaseVersion}; ask again later.",
                CaseEditRequestRefusal.Declined =>
                    "Refused: the member of staff editing this Case declined. The case is at version "
                    + $"{exception.CaseVersion}; ask again later or wait for the Case to be free.",
                _ =>
                    "Refused: no answer to the request within 45 seconds. The case is at version "
                    + $"{exception.CaseVersion}; the Case is still held, ask again later."
            });
        }
        catch (EditScopeRequestRefusedException exception)
        {
            throw new McpException(exception.Refusal switch
            {
                CaseEditRequestRefusal.AlreadyAsked =>
                    "Refused: another editor has already asked to edit this Image Intake record; ask again later.",
                CaseEditRequestRefusal.Declined =>
                    "Refused: the member of staff editing this Image Intake record declined; ask again later "
                    + "or wait for the record to be free.",
                _ =>
                    "Refused: no answer to the request within 45 seconds; the Image Intake record is still held, "
                    + "ask again later."
            });
        }
        catch (Exception exception) when (
            exception is ArgumentException
                or InvalidOperationException
                or InvalidDataException
                or PhotoCaptureRefusalException
                or Pegasus.Core.Documents.RetainedVersionUnavailableException)
        {
            throw new McpException(Refusal(exception));
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception)
        {
            throw new McpException("The automation action failed.");
        }
    }

    /// <summary>
    /// A refusal's own sentence. An argument refusal's parameter name is the
    /// policy's internal variable, not one the caller sent, so it is left off.
    /// </summary>
    private static string Refusal(Exception exception) =>
        exception is ArgumentException { ParamName: { } name } argument
            ? argument.Message.Replace($" (Parameter '{name}')", string.Empty, StringComparison.Ordinal)
            : exception.Message;

    /// <summary>
    /// The intake refusals carry safe, fixed sentences of their own; they are
    /// not argument or state exceptions, so they are named here rather than
    /// collapsing to a generic failure. A stale read names the tool that
    /// reloads the item the caller acted on.
    /// </summary>
    public static async Task<TResult> IntakeRefusalsAsync<TResult>(
        string reloadTool,
        Func<Task<TResult>> action)
    {
        try
        {
            return await action();
        }
        catch (Exception exception) when (exception is IntakeVersionConflictException
            or IntakeAllocationConcurrencyException
            or InspectionAddressResolutionConcurrencyException)
        {
            throw new McpException($"The received item changed since it was read; reload it with {reloadTool} and retry.");
        }
        catch (Exception exception) when (exception is IntakeOperationConflictException
            or IntakeAllocationOperationConflictException
            or CaseAcceptanceOperationConflictException)
        {
            throw new McpException("The operation key was already used with different details.");
        }
        catch (PrincipalUnavailableException)
        {
            throw new McpException("The Principal is unavailable.");
        }
        catch (IntakeAssociationConflictException exception)
        {
            throw new McpException(exception.Message);
        }
    }

    /// <summary>
    /// Mutation tools take explicit caller idempotency keys prefixed
    /// <c>mcp:</c>, mirroring the existing command contracts (100-character
    /// maximum, no whitespace or control characters).
    /// </summary>
    public static string RequireOperationKey(string operationKey)
    {
        var normalized = operationKey?.Trim();
        if (string.IsNullOrEmpty(normalized)
            || !normalized.StartsWith("mcp:", StringComparison.Ordinal)
            || normalized.Length is <= 4 or > 100
            || normalized.Any(character =>
                char.IsWhiteSpace(character) || char.IsControl(character)))
        {
            throw new McpException(
                "A caller idempotency operation key is required: prefixed 'mcp:', "
                + "at most 100 characters, without whitespace or control characters.");
        }

        return normalized;
    }

    /// <summary>
    /// A command whose Core contract keys replays by a GUID (an inspection
    /// address change) takes one derived from the caller's key, the actor
    /// and the purpose, so replaying the same 'mcp:' key replays the command and
    /// no two actors or purposes share an identity.
    /// </summary>
    public static Guid DeriveOperationGuid(string purpose, ActionActor actor, string operationKey)
    {
        ArgumentNullException.ThrowIfNull(actor);
        return new(SHA256.HashData(
                Encoding.UTF8.GetBytes($"mcp/{purpose}/{actor.Kind}/{actor.SubjectId}/{operationKey}"))
            .AsSpan(0, 16));
    }

    public static Guid RequireId(Guid value, string name) =>
        value == Guid.Empty
            ? throw new McpException($"A non-empty {name} is required.")
            : value;

    /// <summary>
    /// An optional yyyy-MM-dd date: omitted or blank is none, and anything
    /// else that is not one is refused with the caller's own sentence.
    /// </summary>
    public static DateOnly? OptionalDate(string? value, string refusal) =>
        string.IsNullOrWhiteSpace(value)
            ? null
            : DateOnly.TryParseExact(value.Trim(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed)
                ? parsed
                : throw new McpException(refusal);

    /// <summary>A required yyyy-MM-dd date, refused with the same sentence when omitted.</summary>
    public static DateOnly RequireDate(string? value, string refusal) =>
        OptionalDate(value, refusal) ?? throw new McpException(refusal);

    /// <summary>
    /// An optional yyyy-MM month, as its first day: omitted or blank is none,
    /// and anything else that is not one is refused with the caller's own sentence.
    /// </summary>
    public static DateOnly? OptionalMonth(string? value, string refusal) =>
        string.IsNullOrWhiteSpace(value)
            ? null
            : DateOnly.TryParseExact(value.Trim(), "yyyy-MM", CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed)
                ? parsed
                : throw new McpException(refusal);

    /// <summary>A required yyyy-MM month, refused with the same sentence when omitted.</summary>
    public static DateOnly RequireMonth(string? value, string refusal) =>
        OptionalMonth(value, refusal) ?? throw new McpException(refusal);

    /// <summary>
    /// An enum value given by its name, in any case, never by its number;
    /// anything else is refused with the caller's own sentence.
    /// </summary>
    public static TEnum ParseName<TEnum>(string? value, string refusal)
        where TEnum : struct, Enum =>
        TryParseName<TEnum>(value, out var parsed) ? parsed : throw new McpException(refusal);

    /// <summary>As <see cref="ParseName{TEnum}"/>, for a caller that refuses more than a non-name.</summary>
    public static bool TryParseName<TEnum>(string? value, out TEnum parsed)
        where TEnum : struct, Enum =>
        Enum.TryParse<TEnum>(value?.Trim(), ignoreCase: true, out parsed)
            && Enum.IsDefined(parsed)
            && !int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out _);

    public static byte[] DecodeContent(string contentBase64, int maximumBytes, string description)
    {
        var maximumCharacters = ((maximumBytes + 2) / 3) * 4;
        if (string.IsNullOrWhiteSpace(contentBase64)
            || contentBase64.Length > maximumCharacters)
        {
            throw new McpException(
                $"{description} is required and must decode to at most {maximumBytes} bytes.");
        }

        byte[] content;
        try
        {
            content = Convert.FromBase64String(contentBase64);
        }
        catch (FormatException)
        {
            throw new McpException($"{description} is not valid base64.");
        }

        if (content.Length == 0 || content.Length > maximumBytes)
        {
            throw new McpException(
                $"{description} must decode to between 1 and {maximumBytes} bytes.");
        }

        return content;
    }

    public static string RequireFileName(string fileName)
    {
        var normalized = fileName?.Trim();
        if (string.IsNullOrEmpty(normalized)
            || normalized.Length > 255
            || !Path.GetFileName(normalized).Equals(normalized, StringComparison.Ordinal)
            || normalized is "." or "..")
        {
            throw new McpException(
                "A leaf file name of at most 255 characters without path components is required.");
        }

        return normalized;
    }

    public static string RequireMediaType(string mediaType)
    {
        var normalized = mediaType?.Trim();
        if (string.IsNullOrEmpty(normalized)
            || normalized.Length > 200
            || normalized.Any(char.IsControl))
        {
            throw new McpException("A media type of at most 200 characters is required.");
        }

        return normalized;
    }
}
