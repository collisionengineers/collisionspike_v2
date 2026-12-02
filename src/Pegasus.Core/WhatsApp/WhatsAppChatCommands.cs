using Pegasus.Core.Identity;

namespace Pegasus.Core.WhatsApp;

/// <summary>
/// Whether files from one chat are received into Image Intake: the setting
/// for the chat (on or off), or nothing, so the chat follows the standing
/// setting for linked chats.
/// </summary>
public sealed record WhatsAppChatFileIntakeChange(
    ActionActor Actor,
    Guid ChatId,
    bool? Collect,
    long ExpectedVersion,
    string OperationKey);

public sealed record WhatsAppChatFileIntakeResult(bool? Collect, long Version, bool Replayed);

public interface IWhatsAppChatFileIntake
{
    Task<WhatsAppChatFileIntakeResult> SetAsync(
        WhatsAppChatFileIntakeChange change,
        DateTimeOffset nowUtc,
        CancellationToken cancellationToken);
}

/// <summary>
/// An Administrator sets whether one chat's files are received. It moves the
/// chat only from the version the caller read, leaves a history entry, and
/// is safe to send twice with the same operation key. Refusals are
/// <see cref="WhatsAppLinkException"/> with <see cref="WhatsAppLinkError.ChatNotFound"/>,
/// <see cref="WhatsAppLinkError.StaleVersion"/> or <see cref="WhatsAppLinkError.OperationConflict"/>.
/// </summary>
public sealed class SetWhatsAppChatFileIntake(IWhatsAppChatFileIntake store, TimeProvider timeProvider)
{
    public const int MaximumOperationKeyLength = 100;

    public Task<WhatsAppChatFileIntakeResult> ExecuteAsync(
        WhatsAppChatFileIntakeChange change,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(change);
        StaffAuthorization.Require(change.Actor, StaffAccessRight.ManageOrganizationsAndPrincipals);
        if (change.ChatId == Guid.Empty
            || change.ExpectedVersion < 0
            || string.IsNullOrWhiteSpace(change.OperationKey)
            || change.OperationKey.Trim().Length > MaximumOperationKeyLength)
        {
            throw new ArgumentException("A setting needs a chat, its version and an operation key of at most 100 characters.");
        }

        return store.SetAsync(
            change with { OperationKey = change.OperationKey.Trim() },
            timeProvider.GetUtcNow(),
            cancellationToken);
    }
}
