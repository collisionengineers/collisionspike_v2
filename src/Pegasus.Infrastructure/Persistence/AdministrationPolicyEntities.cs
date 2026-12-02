using Pegasus.Core.PhotoCapture;

namespace Pegasus.Infrastructure.Persistence;

internal sealed class WorkflowConfigurationEntity
{
    public required string Id { get; set; }
    public int Version { get; set; }
    public bool RequireInstructions { get; set; } = true;
    public bool RequireImages { get; set; } = true;
    public int ChaseIntervalDays { get; set; } = 7;
    public int UnidentifiedTargetDays { get; set; }
    public int TriageTargetDays { get; set; } = 1;
    public int HeldTargetDays { get; set; } = 7;
    public int ReviewTargetDays { get; set; } = 1;
    public int AiDraftTargetDays { get; set; } = 1;

    // How long WhatsApp messages not linked to a Case are kept, and whether photos
    // from linked chats are received into Image Intake.
    public int WhatsAppRetentionDays { get; set; } = Pegasus.Core.WhatsApp.WhatsAppRetention.DefaultDays;
    public bool WhatsAppAutoIngestLinkedChatImages { get; set; } = true;

    // What the photo link Send page starts with and which lifetimes it
    // offers; each defaults to the constant Send used before them.
    public string PhotoLinkStartMode { get; set; } = AdministrationPolicyModelConfiguration.PhotoLinkStartModeDefault;
    public bool PhotoLinkStartLiveCameraOnly { get; set; } = true;
    public bool PhotoLinkStartOriginals { get; set; } = true;
    public string PhotoLinkLifetimesOffered { get; set; } = AdministrationPolicyModelConfiguration.PhotoLinkLifetimesOfferedDefault;
    public int PhotoLinkDefaultLifetimeDays { get; set; } = CaptureLimits.DefaultLifetimeDays;
}

internal sealed class ApprovedMailboxEntity
{
    public Guid Id { get; set; }
    public required string Address { get; set; }
    public bool AllowIncoming { get; set; }
    public bool AllowOutgoing { get; set; }
    public long MailboxGeneration { get; set; }
    public required string State { get; set; }

    /// <summary>
    /// The exact tenant identities the poll needs. Null means an administrator has not
    /// supplied them yet, which is only allowed while the row is Disabled. Once
    /// written they are immutable, because the mailbox identity is the primary key of
    /// the per-mailbox cursor row.
    /// </summary>
    public string? MailboxIdentity { get; set; }
    public string? InboxFolderIdentity { get; set; }
    public string? SentFolderIdentity { get; set; }
    public DateTimeOffset? ActivatedAtUtc { get; set; }
    public int Version { get; set; }
}

internal sealed class ApprovedMailboxSubscriptionEntity
{
    public Guid ApprovedMailboxId { get; set; }
    public ApprovedMailboxEntity ApprovedMailbox { get; set; } = null!;
    public required string SubscriptionId { get; set; }
    public required string Resource { get; set; }
    public DateTimeOffset ExpiresAtUtc { get; set; }
    public required string LifecycleState { get; set; }
    public long Generation { get; set; }
    public DateTimeOffset? LastMaintainedAtUtc { get; set; }
    public string? LastMaintenanceFailureCode { get; set; }
}
