using Microsoft.EntityFrameworkCore;

namespace Pegasus.Infrastructure.Persistence;

/// <summary>
/// The one row Pegasus keeps about the WhatsApp reader on the office PC: its
/// last report and when Pegasus received it. Keyed by a constant so every
/// heartbeat updates the same row.
/// </summary>
internal sealed class WhatsAppBridgeStateEntity
{
    internal const string SingletonId = "default";

    public required string Id { get; set; }
    public string? HostMachineName { get; set; }
    public DateTimeOffset? LastHeartbeatUtc { get; set; }
    public DateTimeOffset? LastSuccessfulBatchUtc { get; set; }
    public DateTimeOffset? LastWalWriteUtc { get; set; }
    public bool WhatsAppProcessRunning { get; set; }
    public long? ManifestFileNumber { get; set; }
    public int LoadedKeyCount { get; set; }
    public int DecryptionFailureCount { get; set; }
    public int ProtobufFailureCount { get; set; }
    public int UndecodedRecordCount { get; set; }
    public string? UnresolvedKeyIdsJson { get; set; }
    public bool StoreResetDetected { get; set; }
    public long? DiskFreeBytes { get; set; }
    public string? LastFailureCode { get; set; }
}

/// <summary>WhatsApp's own privacy identifier for a person, and the phone number and names it stands for.</summary>
internal sealed class WhatsAppIdentityMappingEntity
{
    public required string LidJid { get; set; }
    public string? PhoneJid { get; set; }
    public string? NormalizedUkPhone { get; set; }
    public string? DisplayName { get; set; }
    public string? PushName { get; set; }
    public string? VerifiedBusinessName { get; set; }
    public bool IsAddressBookContact { get; set; }
    public DateTimeOffset UpdatedAtUtc { get; set; }
}

/// <summary>A WhatsApp group or one-to-one chat. The directory rows are kept for good.</summary>
internal sealed class WhatsAppChatEntity
{
    public Guid Id { get; set; }
    public required string ChatJid { get; set; }
    public required string DisplayName { get; set; }
    public bool IsGroup { get; set; }
    public string? CounterpartyPhoneNormalized { get; set; }
    public string? GroupDescription { get; set; }
    public string? GroupOwnerJid { get; set; }
    public int? MemberCount { get; set; }
    public bool IsAnnounceOnly { get; set; }
    public DateTimeOffset? LastActivityUtc { get; set; }
    public int UnreadCount { get; set; }
    public int UnreadMentionCount { get; set; }
    public DateTimeOffset? LastChatOpenedUtc { get; set; }
    public bool IsArchived { get; set; }
    public bool IsMuted { get; set; }
    public bool? AutoIngestImagesOverride { get; set; }

    /// <summary>Business, CE internal or private, as the audit seeded it; null when nobody has.</summary>
    public string? AuditSeedCategory { get; set; }
    public DateTimeOffset UpdatedAtUtc { get; set; }
    public long Version { get; set; }
}

internal sealed class WhatsAppGroupParticipantEntity
{
    public Guid ChatId { get; set; }
    public required string ParticipantJid { get; set; }
    public string? DisplayName { get; set; }
    public string? PhoneNormalized { get; set; }
    public bool IsAdmin { get; set; }
    public bool IsSuperAdmin { get; set; }
}

/// <summary>
/// A chat's standing link to a contact (an Organization): suggested by
/// evidence, confirmed or dismissed by staff.
/// </summary>
internal sealed class WhatsAppChatContactLinkEntity
{
    public Guid Id { get; set; }
    public Guid ChatId { get; set; }
    public Guid OrganizationId { get; set; }
    public required string State { get; set; }
    public required string EvidenceKind { get; set; }
    public string? EvidenceSummary { get; set; }
    public string? RelationshipNote { get; set; }
    public string? DecidedByActor { get; set; }
    public DateTimeOffset? DecidedAtUtc { get; set; }
    public DateTimeOffset CreatedAtUtc { get; set; }
    public required string OperationKey { get; set; }
    public long Version { get; set; }
}

/// <summary>
/// One WhatsApp message Pegasus retains. A row not linked to a Case, and not
/// the source of an Image Intake item, is deleted once it passes the
/// retention days; the rest are kept.
/// </summary>
internal sealed class RetainedWhatsAppMessageEntity
{
    public Guid Id { get; set; }
    public Guid ChatId { get; set; }
    public required string ProviderMessageId { get; set; }
    public long? RowId { get; set; }
    public bool FromMe { get; set; }
    public bool IsCollisionEngineersSender { get; set; }
    public string? AuthorJid { get; set; }
    public string? SenderDisplayName { get; set; }
    public string? SenderPhoneNormalized { get; set; }
    public DateTimeOffset TimestampUtc { get; set; }
    public required string MessageType { get; set; }
    public string? Subtype { get; set; }
    public int? AckStatus { get; set; }
    public bool IsUnreadInChat { get; set; }
    public string? Body { get; set; }
    public string? Caption { get; set; }
    public string? FileName { get; set; }
    public string? MimeType { get; set; }
    public long? FileSize { get; set; }
    public string? FileHash { get; set; }
    public bool IsMediaLocallyCachedOnHost { get; set; }
    public string? StagedBlobKey { get; set; }
    public string? StagedBlobSha256 { get; set; }
    public bool MediaFetchRequested { get; set; }
    public byte[]? Thumbnail { get; set; }
    public string? LocationText { get; set; }
    public double? Latitude { get; set; }
    public double? Longitude { get; set; }
    public string? PollName { get; set; }
    public string? EventName { get; set; }
    public string? ParentAlbumMessageKey { get; set; }
    public string? QuotedStanzaId { get; set; }
    public string? QuotedParticipantJid { get; set; }
    public string? QuotedBody { get; set; }
    public string? ReactionsJson { get; set; }
    public string? FreshRegistrationsJson { get; set; }
    public string? QuotedRegistrationsJson { get; set; }
    public DateTimeOffset? RevokedAtUtc { get; set; }
    public DateTimeOffset? LatestEditTimestampUtc { get; set; }
    public string? MediaBurstKey { get; set; }
    public Guid? IntakeReceiptId { get; set; }
    public required string TriageDisposition { get; set; }
    public string? TriageDecidedByActor { get; set; }
    public DateTimeOffset? TriageDecidedAtUtc { get; set; }
    public DateTimeOffset RetainedAtUtc { get; set; }
    public DateTimeOffset UpdatedAtUtc { get; set; }
    public long Version { get; set; }
}

internal sealed class WhatsAppMessageReceiptEntity
{
    public Guid MessageId { get; set; }
    public required string ReceiverJid { get; set; }
    public string? ReceiverDisplayName { get; set; }
    public DateTimeOffset? DeliveredAtUtc { get; set; }
    public DateTimeOffset? ReadAtUtc { get; set; }
    public DateTimeOffset? PlayedAtUtc { get; set; }
}

/// <summary>A message filed on a Case. While the row is not unlinked it keeps the message from the retention purge.</summary>
internal sealed class WhatsAppMessageCaseLinkEntity
{
    public Guid Id { get; set; }
    public Guid MessageId { get; set; }
    public Guid CaseId { get; set; }
    public required string LinkedByActor { get; set; }
    public DateTimeOffset LinkedAtUtc { get; set; }
    public required string LinkReason { get; set; }
    public string? PolicyKey { get; set; }
    public int? PolicyVersion { get; set; }
    public required string OperationKey { get; set; }
    public Guid? CaseManualChaseId { get; set; }
    public Guid? CaseQueryId { get; set; }
    public Guid? PromotedCaseDocumentId { get; set; }
    public DateTimeOffset? UnlinkedAtUtc { get; set; }
    public string? UnlinkedByActor { get; set; }
    public string? UnlinkReason { get; set; }
}

internal static class WhatsAppModelConfiguration
{
    // Provider ids and JIDs are compared byte for byte, never case-folded.
    private const string BinaryCollation = "Latin1_General_100_BIN2";

    public static void Configure(ModelBuilder builder)
    {
        builder.Entity<WhatsAppBridgeStateEntity>(entity =>
        {
            entity.ToTable("WhatsAppBridgeStates");
            entity.HasKey(item => item.Id);
            entity.Property(item => item.Id).HasMaxLength(32);
            entity.Property(item => item.HostMachineName).HasMaxLength(128);
            entity.Property(item => item.UnresolvedKeyIdsJson).HasMaxLength(200);
            entity.Property(item => item.LastFailureCode).HasMaxLength(100);
        });

        builder.Entity<WhatsAppIdentityMappingEntity>(entity =>
        {
            entity.ToTable("WhatsAppIdentityMappings");
            entity.HasKey(item => item.LidJid);
            entity.Property(item => item.LidJid).HasMaxLength(128).UseCollation(BinaryCollation);
            entity.Property(item => item.PhoneJid).HasMaxLength(128).UseCollation(BinaryCollation);
            entity.Property(item => item.NormalizedUkPhone).HasMaxLength(32);
            entity.Property(item => item.DisplayName).HasMaxLength(300);
            entity.Property(item => item.PushName).HasMaxLength(300);
            entity.Property(item => item.VerifiedBusinessName).HasMaxLength(300);
            entity.HasIndex(item => item.NormalizedUkPhone)
                .HasFilter("[NormalizedUkPhone] IS NOT NULL");
        });

        builder.Entity<WhatsAppChatEntity>(entity =>
        {
            entity.ToTable("WhatsAppChats");
            entity.HasKey(item => item.Id);
            entity.Property(item => item.Id).ValueGeneratedNever();
            entity.Property(item => item.ChatJid).HasMaxLength(128).UseCollation(BinaryCollation).IsRequired();
            entity.Property(item => item.DisplayName).HasMaxLength(300).IsRequired();
            entity.Property(item => item.CounterpartyPhoneNormalized).HasMaxLength(32);
            entity.Property(item => item.GroupDescription).HasMaxLength(2000);
            entity.Property(item => item.GroupOwnerJid).HasMaxLength(128);
            entity.Property(item => item.AuditSeedCategory).HasMaxLength(40);
            entity.Property(item => item.Version).IsConcurrencyToken();
            entity.HasIndex(item => item.ChatJid).IsUnique();
            entity.HasIndex(item => new { item.LastActivityUtc, item.Id })
                .IsDescending(true, false);
        });

        builder.Entity<WhatsAppGroupParticipantEntity>(entity =>
        {
            entity.ToTable("WhatsAppGroupParticipants");
            entity.HasKey(item => new { item.ChatId, item.ParticipantJid });
            entity.Property(item => item.ParticipantJid).HasMaxLength(128).UseCollation(BinaryCollation);
            entity.Property(item => item.DisplayName).HasMaxLength(300);
            entity.Property(item => item.PhoneNormalized).HasMaxLength(32);
            entity.HasIndex(item => item.PhoneNormalized)
                .HasFilter("[PhoneNormalized] IS NOT NULL");
            entity.HasOne<WhatsAppChatEntity>()
                .WithMany()
                .HasForeignKey(item => item.ChatId)
                .OnDelete(DeleteBehavior.Restrict);
        });

        builder.Entity<WhatsAppChatContactLinkEntity>(entity =>
        {
            entity.ToTable("WhatsAppChatContactLinks", table =>
            {
                table.HasCheckConstraint(
                    "CK_WhatsAppChatContactLinks_State",
                    "[State] IN (N'Suggested', N'Confirmed', N'Dismissed')");
            });
            entity.HasKey(item => item.Id);
            entity.Property(item => item.Id).ValueGeneratedNever();
            entity.Property(item => item.State).HasMaxLength(20).IsRequired();
            entity.Property(item => item.EvidenceKind).HasMaxLength(40).IsRequired();
            entity.Property(item => item.EvidenceSummary).HasMaxLength(500);
            entity.Property(item => item.RelationshipNote).HasMaxLength(300);
            entity.Property(item => item.DecidedByActor).HasMaxLength(200);
            entity.Property(item => item.OperationKey).HasMaxLength(100).IsRequired();
            entity.Property(item => item.Version).IsConcurrencyToken();
            entity.HasIndex(item => new { item.ChatId, item.OrganizationId }).IsUnique();
            entity.HasIndex(item => item.OrganizationId)
                .HasFilter("[State] = N'Confirmed'");
            entity.HasOne<WhatsAppChatEntity>()
                .WithMany()
                .HasForeignKey(item => item.ChatId)
                .OnDelete(DeleteBehavior.Restrict);
            entity.HasOne<OrganizationEntity>()
                .WithMany()
                .HasForeignKey(item => item.OrganizationId)
                .OnDelete(DeleteBehavior.Restrict);
        });

        builder.Entity<RetainedWhatsAppMessageEntity>(entity =>
        {
            entity.ToTable("RetainedWhatsAppMessages");
            entity.HasKey(item => item.Id);
            entity.Property(item => item.Id).ValueGeneratedNever();
            entity.Property(item => item.ProviderMessageId).HasMaxLength(200).UseCollation(BinaryCollation).IsRequired();
            entity.Property(item => item.AuthorJid).HasMaxLength(128);
            entity.Property(item => item.SenderDisplayName).HasMaxLength(300);
            entity.Property(item => item.SenderPhoneNormalized).HasMaxLength(32);
            entity.Property(item => item.MessageType).HasMaxLength(32).IsRequired();
            entity.Property(item => item.Subtype).HasMaxLength(64);
            entity.Property(item => item.Body).HasColumnType("nvarchar(max)");
            entity.Property(item => item.Caption).HasColumnType("nvarchar(max)");
            entity.Property(item => item.FileName).HasMaxLength(300);
            entity.Property(item => item.MimeType).HasMaxLength(128);
            entity.Property(item => item.FileHash).HasMaxLength(64);
            entity.Property(item => item.Version).IsConcurrencyToken();
            entity.Property(item => item.StagedBlobKey).HasMaxLength(200);
            entity.Property(item => item.StagedBlobSha256).HasMaxLength(64).IsFixedLength();
            entity.Property(item => item.Thumbnail).HasColumnType("varbinary(max)");
            entity.Property(item => item.LocationText).HasMaxLength(500);
            entity.Property(item => item.PollName).HasMaxLength(300);
            entity.Property(item => item.EventName).HasMaxLength(300);
            entity.Property(item => item.ParentAlbumMessageKey).HasMaxLength(200);
            entity.Property(item => item.QuotedStanzaId).HasMaxLength(200);
            entity.Property(item => item.QuotedParticipantJid).HasMaxLength(128);
            entity.Property(item => item.QuotedBody).HasMaxLength(2000);
            entity.Property(item => item.ReactionsJson).HasColumnType("nvarchar(max)");
            entity.Property(item => item.FreshRegistrationsJson).HasMaxLength(500);
            entity.Property(item => item.QuotedRegistrationsJson).HasMaxLength(500);
            entity.Property(item => item.MediaBurstKey).HasMaxLength(200);
            entity.Property(item => item.TriageDisposition).HasMaxLength(32).IsRequired();
            entity.Property(item => item.TriageDecidedByActor).HasMaxLength(200);
            entity.HasIndex(item => item.ProviderMessageId).IsUnique();
            entity.HasIndex(item => new { item.ChatId, item.TimestampUtc, item.Id })
                .IsDescending(false, true, false);
            // The hourly purge reads the oldest unfiled messages first.
            entity.HasIndex(item => new { item.TimestampUtc, item.Id })
                .HasFilter("[IntakeReceiptId] IS NULL");
            entity.HasIndex(item => item.FileHash)
                .HasFilter("[FileHash] IS NOT NULL");
            entity.HasIndex(item => item.MediaBurstKey)
                .HasFilter("[MediaBurstKey] IS NOT NULL AND [IntakeReceiptId] IS NULL");
            entity.HasIndex(item => new { item.ChatId, item.TimestampUtc })
                .IsDescending(false, true)
                .HasFilter("[TriageDisposition] = N'Undecided'");
            entity.HasOne<WhatsAppChatEntity>()
                .WithMany()
                .HasForeignKey(item => item.ChatId)
                .OnDelete(DeleteBehavior.Restrict);
            entity.HasOne<IntakeReceiptEntity>()
                .WithMany()
                .HasForeignKey(item => item.IntakeReceiptId)
                .OnDelete(DeleteBehavior.Restrict);
        });

        builder.Entity<WhatsAppMessageReceiptEntity>(entity =>
        {
            entity.ToTable("WhatsAppMessageReceipts");
            entity.HasKey(item => new { item.MessageId, item.ReceiverJid });
            entity.Property(item => item.ReceiverJid).HasMaxLength(128).UseCollation(BinaryCollation);
            entity.Property(item => item.ReceiverDisplayName).HasMaxLength(300);
            entity.HasOne<RetainedWhatsAppMessageEntity>()
                .WithMany()
                .HasForeignKey(item => item.MessageId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        builder.Entity<WhatsAppMessageCaseLinkEntity>(entity =>
        {
            entity.ToTable("WhatsAppMessageCaseLinks");
            entity.HasKey(item => item.Id);
            entity.Property(item => item.Id).ValueGeneratedNever();
            entity.Property(item => item.LinkedByActor).HasMaxLength(200).IsRequired();
            entity.Property(item => item.LinkReason).HasMaxLength(1000).IsRequired();
            entity.Property(item => item.PolicyKey).HasMaxLength(100);
            entity.Property(item => item.OperationKey).HasMaxLength(100).IsRequired();
            entity.Property(item => item.UnlinkedByActor).HasMaxLength(200);
            entity.Property(item => item.UnlinkReason).HasMaxLength(1000);
            // A message is on a Case once while it is linked; unlinking frees it.
            entity.HasIndex(item => new { item.MessageId, item.CaseId })
                .IsUnique()
                .HasFilter("[UnlinkedAtUtc] IS NULL");
            entity.HasIndex(item => new { item.CaseId, item.OperationKey }).IsUnique();
            entity.HasIndex(item => new { item.CaseId, item.LinkedAtUtc })
                .IsDescending(false, true);
            entity.HasOne<RetainedWhatsAppMessageEntity>()
                .WithMany()
                .HasForeignKey(item => item.MessageId)
                .OnDelete(DeleteBehavior.Restrict);
            entity.HasOne<CaseEntity>()
                .WithMany()
                .HasForeignKey(item => item.CaseId)
                .OnDelete(DeleteBehavior.Restrict);
        });
    }
}
