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

    /// <summary>How long a burst waits for the office PC to send a file before settling without it.</summary>
    public static readonly TimeSpan FileWait = TimeSpan.FromHours(1);

    /// <summary>The submission token of one burst, named by its first message.</summary>
    public static string GroupToken(Guid firstMessageId) =>
        string.Create(CultureInfo.InvariantCulture, $"wa-{firstMessageId:N}");

    /// <summary>The token of the burst's member at <paramref name="ordinal"/>, as <see cref="GroupedIntakeMemberToken"/> shapes it.</summary>
    public static string MemberToken(Guid firstMessageId, int ordinal) =>
        GroupedIntakeMemberToken.Create(GroupToken(firstMessageId), ordinal);

    /// <summary>The Case id a burst files to without reading it: the one Case every linked message of it stands linked to.</summary>
    public static Guid? DeclaredCase(IReadOnlyCollection<Guid> linkedCaseIds) =>
        linkedCaseIds.Distinct().ToList() is [var only] ? only : null;
}
