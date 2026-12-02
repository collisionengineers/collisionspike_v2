using System.Globalization;
using Pegasus.Core.Intake;

namespace Pegasus.Core.WhatsApp;

/// <summary>
/// What the intake pipeline does for a WhatsApp burst's receipts, named here
/// once so it asks instead of re-deriving it from the channel.
/// </summary>
public static class WhatsAppBurstIntake
{
    public const string SettleActorId = "whatsapp-burst-settle";

    /// <summary>The Intake log's reason for a WhatsApp image that is identified from its photographs.</summary>
    public const string WaitingReason = "WhatsApp image: identified from its photographs; no instruction was read.";

    /// <summary>The Intake log's reason for a WhatsApp image filed on the Case its message is linked to.</summary>
    public const string DeclaredDestinationReason = "Destination: the Case the WhatsApp message is linked to.";

    /// <summary>The largest gap between two images of one sender that keeps them one burst.</summary>
    public static readonly TimeSpan Gap = TimeSpan.FromSeconds(WhatsAppCaseAssociationPolicy.BurstSeconds);

    /// <summary>How long a burst stays quiet before it settles.</summary>
    public static readonly TimeSpan Quiet = TimeSpan.FromSeconds(90);

    /// <summary>How long after the message's time a burst waits for the office PC to send a file it has cached before settling without it.</summary>
    public static readonly TimeSpan FileWait = TimeSpan.FromHours(1);

    /// <summary>The least a burst waits from when Pegasus retains a message before settling without an unstaged file, whether cached on the office PC or not.</summary>
    public static readonly TimeSpan UncachedFileWait = TimeSpan.FromMinutes(5);

    /// <summary>
    /// What a message keeps instead of a token when its image can never be filed
    /// (no file that can be read, one larger than a file may be, or a burst
    /// whose group no longer matches what it holds), so it is not listed again.
    /// </summary>
    public const string SkippedKey = "wa-skipped";

    /// <summary>The submission token of one burst, named by its first message.</summary>
    public static string GroupToken(Guid firstMessageId) =>
        string.Create(CultureInfo.InvariantCulture, $"wa-{firstMessageId:N}");

    /// <summary>The token of the burst's member at <paramref name="ordinal"/>, as <see cref="GroupedIntakeMemberToken"/> shapes it.</summary>
    public static string MemberToken(Guid firstMessageId, int ordinal) =>
        GroupedIntakeMemberToken.Create(GroupToken(firstMessageId), ordinal);

    /// <summary>
    /// The Case a burst files to without reading it: the one Case common to
    /// every message's standing links. A burst with a message that has no
    /// link, or with no single Case common to all its messages, is read like
    /// any other.
    /// </summary>
    public static Guid? DeclaredCase(IReadOnlyCollection<IReadOnlyCollection<Guid>> linkedCaseIdsByMessage)
    {
        if (linkedCaseIdsByMessage.Count == 0 || linkedCaseIdsByMessage.Any(item => item.Count == 0))
        {
            return null;
        }

        var common = linkedCaseIdsByMessage.Skip(1).Aggregate(
            linkedCaseIdsByMessage.First().Distinct(),
            (shared, next) => shared.Intersect(next)).ToList();
        return common is [var only] ? only : null;
    }
}
