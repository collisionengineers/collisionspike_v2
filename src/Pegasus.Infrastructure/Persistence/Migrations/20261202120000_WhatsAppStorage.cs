using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Pegasus.Infrastructure.Persistence.Migrations;

/// <summary>
/// Pegasus stores the WhatsApp chats and messages the office PC's reader
/// sends: the reader's own state row, the identity mappings, the chat
/// directory with its members and contact links, the retained messages with
/// their receipts and Case links, and two workflow settings (how long messages
/// not linked to a Case are kept, and whether photos from linked chats are
/// received). Additive: eight new tables and two defaulted columns on
/// WorkflowConfigurations; no row is rewritten.
/// </summary>
[DbContext(typeof(PegasusDbContext))]
[Migration("20261202120000_WhatsAppStorage")]
public partial class WhatsAppStorage : Migration
{
    private const string BinaryCollation = "Latin1_General_100_BIN2";

    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<int>(
            name: "WhatsAppRetentionDays",
            table: "WorkflowConfigurations",
            type: "int",
            nullable: false,
            defaultValue: 14);

        migrationBuilder.AddColumn<bool>(
            name: "WhatsAppAutoIngestLinkedChatImages",
            table: "WorkflowConfigurations",
            type: "bit",
            nullable: false,
            defaultValue: true);

        migrationBuilder.AddCheckConstraint(
            name: "CK_WorkflowConfigurations_WhatsAppRetentionDays",
            table: "WorkflowConfigurations",
            sql: "[WhatsAppRetentionDays] BETWEEN 1 AND 30");

        migrationBuilder.CreateTable(
            name: "WhatsAppBridgeStates",
            columns: table => new
            {
                Id = table.Column<string>(type: "nvarchar(32)", maxLength: 32, nullable: false),
                HostMachineName = table.Column<string>(type: "nvarchar(128)", maxLength: 128, nullable: true),
                LastHeartbeatUtc = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: true),
                LastSuccessfulBatchUtc = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: true),
                LastWalWriteUtc = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: true),
                WhatsAppProcessRunning = table.Column<bool>(type: "bit", nullable: false),
                ManifestFileNumber = table.Column<long>(type: "bigint", nullable: true),
                LoadedKeyCount = table.Column<int>(type: "int", nullable: false),
                DecryptionFailureCount = table.Column<int>(type: "int", nullable: false),
                ProtobufFailureCount = table.Column<int>(type: "int", nullable: false),
                UndecodedRecordCount = table.Column<int>(type: "int", nullable: false),
                UnresolvedKeyIdsJson = table.Column<string>(type: "nvarchar(200)", maxLength: 200, nullable: true),
                StoreResetDetected = table.Column<bool>(type: "bit", nullable: false),
                DiskFreeBytes = table.Column<long>(type: "bigint", nullable: true),
                LastFailureCode = table.Column<string>(type: "nvarchar(100)", maxLength: 100, nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_WhatsAppBridgeStates", x => x.Id);
            });

        migrationBuilder.CreateTable(
            name: "WhatsAppIdentityMappings",
            columns: table => new
            {
                LidJid = table.Column<string>(type: "nvarchar(128)", maxLength: 128, nullable: false, collation: BinaryCollation),
                PhoneJid = table.Column<string>(type: "nvarchar(128)", maxLength: 128, nullable: true, collation: BinaryCollation),
                NormalizedUkPhone = table.Column<string>(type: "nvarchar(32)", maxLength: 32, nullable: true),
                DisplayName = table.Column<string>(type: "nvarchar(300)", maxLength: 300, nullable: true),
                PushName = table.Column<string>(type: "nvarchar(300)", maxLength: 300, nullable: true),
                VerifiedBusinessName = table.Column<string>(type: "nvarchar(300)", maxLength: 300, nullable: true),
                IsAddressBookContact = table.Column<bool>(type: "bit", nullable: false),
                UpdatedAtUtc = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_WhatsAppIdentityMappings", x => x.LidJid);
            });

        migrationBuilder.CreateTable(
            name: "WhatsAppChats",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                ChatJid = table.Column<string>(type: "nvarchar(128)", maxLength: 128, nullable: false, collation: BinaryCollation),
                DisplayName = table.Column<string>(type: "nvarchar(300)", maxLength: 300, nullable: false),
                IsGroup = table.Column<bool>(type: "bit", nullable: false),
                CounterpartyPhoneNormalized = table.Column<string>(type: "nvarchar(32)", maxLength: 32, nullable: true),
                GroupDescription = table.Column<string>(type: "nvarchar(2000)", maxLength: 2000, nullable: true),
                GroupOwnerJid = table.Column<string>(type: "nvarchar(128)", maxLength: 128, nullable: true),
                MemberCount = table.Column<int>(type: "int", nullable: true),
                IsAnnounceOnly = table.Column<bool>(type: "bit", nullable: false),
                LastActivityUtc = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: true),
                UnreadCount = table.Column<int>(type: "int", nullable: false),
                UnreadMentionCount = table.Column<int>(type: "int", nullable: false),
                LastChatOpenedUtc = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: true),
                IsArchived = table.Column<bool>(type: "bit", nullable: false),
                IsMuted = table.Column<bool>(type: "bit", nullable: false),
                AutoIngestImagesOverride = table.Column<bool>(type: "bit", nullable: true),
                AuditSeedCategory = table.Column<string>(type: "nvarchar(40)", maxLength: 40, nullable: true),
                UpdatedAtUtc = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                Version = table.Column<long>(type: "bigint", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_WhatsAppChats", x => x.Id);
            });

        migrationBuilder.CreateTable(
            name: "WhatsAppGroupParticipants",
            columns: table => new
            {
                ChatId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                ParticipantJid = table.Column<string>(type: "nvarchar(128)", maxLength: 128, nullable: false, collation: BinaryCollation),
                DisplayName = table.Column<string>(type: "nvarchar(300)", maxLength: 300, nullable: true),
                PhoneNormalized = table.Column<string>(type: "nvarchar(32)", maxLength: 32, nullable: true),
                IsAdmin = table.Column<bool>(type: "bit", nullable: false),
                IsSuperAdmin = table.Column<bool>(type: "bit", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_WhatsAppGroupParticipants", x => new { x.ChatId, x.ParticipantJid });
                table.ForeignKey(
                    name: "FK_WhatsAppGroupParticipants_WhatsAppChats_ChatId",
                    column: x => x.ChatId,
                    principalTable: "WhatsAppChats",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Restrict);
            });

        migrationBuilder.CreateTable(
            name: "WhatsAppChatContactLinks",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                ChatId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                OrganizationId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                State = table.Column<string>(type: "nvarchar(20)", maxLength: 20, nullable: false),
                EvidenceKind = table.Column<string>(type: "nvarchar(40)", maxLength: 40, nullable: false),
                EvidenceSummary = table.Column<string>(type: "nvarchar(500)", maxLength: 500, nullable: true),
                RelationshipNote = table.Column<string>(type: "nvarchar(300)", maxLength: 300, nullable: true),
                DecidedByActor = table.Column<string>(type: "nvarchar(200)", maxLength: 200, nullable: true),
                DecidedAtUtc = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: true),
                CreatedAtUtc = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                OperationKey = table.Column<string>(type: "nvarchar(100)", maxLength: 100, nullable: false),
                Version = table.Column<long>(type: "bigint", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_WhatsAppChatContactLinks", x => x.Id);
                table.CheckConstraint(
                    "CK_WhatsAppChatContactLinks_State",
                    "[State] IN (N'Suggested', N'Confirmed', N'Dismissed')");
                table.ForeignKey(
                    name: "FK_WhatsAppChatContactLinks_Organizations_OrganizationId",
                    column: x => x.OrganizationId,
                    principalTable: "Organizations",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Restrict);
                table.ForeignKey(
                    name: "FK_WhatsAppChatContactLinks_WhatsAppChats_ChatId",
                    column: x => x.ChatId,
                    principalTable: "WhatsAppChats",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Restrict);
            });

        migrationBuilder.CreateTable(
            name: "RetainedWhatsAppMessages",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                ChatId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                ProviderMessageId = table.Column<string>(type: "nvarchar(200)", maxLength: 200, nullable: false, collation: BinaryCollation),
                RowId = table.Column<long>(type: "bigint", nullable: true),
                FromMe = table.Column<bool>(type: "bit", nullable: false),
                IsCollisionEngineersSender = table.Column<bool>(type: "bit", nullable: false),
                AuthorJid = table.Column<string>(type: "nvarchar(128)", maxLength: 128, nullable: true),
                SenderDisplayName = table.Column<string>(type: "nvarchar(300)", maxLength: 300, nullable: true),
                SenderPhoneNormalized = table.Column<string>(type: "nvarchar(32)", maxLength: 32, nullable: true),
                TimestampUtc = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                MessageType = table.Column<string>(type: "nvarchar(32)", maxLength: 32, nullable: false),
                Subtype = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: true),
                AckStatus = table.Column<int>(type: "int", nullable: true),
                IsUnreadInChat = table.Column<bool>(type: "bit", nullable: false),
                Body = table.Column<string>(type: "nvarchar(max)", nullable: true),
                Caption = table.Column<string>(type: "nvarchar(max)", nullable: true),
                FileName = table.Column<string>(type: "nvarchar(300)", maxLength: 300, nullable: true),
                MimeType = table.Column<string>(type: "nvarchar(128)", maxLength: 128, nullable: true),
                FileSize = table.Column<long>(type: "bigint", nullable: true),
                FileHash = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: true),
                IsMediaLocallyCachedOnHost = table.Column<bool>(type: "bit", nullable: false),
                StagedBlobKey = table.Column<string>(type: "nvarchar(200)", maxLength: 200, nullable: true),
                StagedBlobSha256 = table.Column<string>(type: "nchar(64)", fixedLength: true, maxLength: 64, nullable: true),
                MediaFetchRequested = table.Column<bool>(type: "bit", nullable: false),
                ParentAlbumMessageKey = table.Column<string>(type: "nvarchar(200)", maxLength: 200, nullable: true),
                QuotedStanzaId = table.Column<string>(type: "nvarchar(200)", maxLength: 200, nullable: true),
                QuotedParticipantJid = table.Column<string>(type: "nvarchar(128)", maxLength: 128, nullable: true),
                QuotedBody = table.Column<string>(type: "nvarchar(2000)", maxLength: 2000, nullable: true),
                ReactionsJson = table.Column<string>(type: "nvarchar(max)", nullable: true),
                FreshRegistrationsJson = table.Column<string>(type: "nvarchar(500)", maxLength: 500, nullable: true),
                QuotedRegistrationsJson = table.Column<string>(type: "nvarchar(500)", maxLength: 500, nullable: true),
                RevokedAtUtc = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: true),
                LatestEditTimestampUtc = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: true),
                MediaBurstKey = table.Column<string>(type: "nvarchar(200)", maxLength: 200, nullable: true),
                IntakeReceiptId = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                TriageDisposition = table.Column<string>(type: "nvarchar(32)", maxLength: 32, nullable: false),
                TriageDecidedByActor = table.Column<string>(type: "nvarchar(200)", maxLength: 200, nullable: true),
                TriageDecidedAtUtc = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: true),
                RetainedAtUtc = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                UpdatedAtUtc = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                Version = table.Column<long>(type: "bigint", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_RetainedWhatsAppMessages", x => x.Id);
                table.ForeignKey(
                    name: "FK_RetainedWhatsAppMessages_IntakeReceipts_IntakeReceiptId",
                    column: x => x.IntakeReceiptId,
                    principalTable: "IntakeReceipts",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Restrict);
                table.ForeignKey(
                    name: "FK_RetainedWhatsAppMessages_WhatsAppChats_ChatId",
                    column: x => x.ChatId,
                    principalTable: "WhatsAppChats",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Restrict);
            });

        migrationBuilder.CreateTable(
            name: "WhatsAppMessageReceipts",
            columns: table => new
            {
                MessageId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                ReceiverJid = table.Column<string>(type: "nvarchar(128)", maxLength: 128, nullable: false, collation: BinaryCollation),
                ReceiverDisplayName = table.Column<string>(type: "nvarchar(300)", maxLength: 300, nullable: true),
                DeliveredAtUtc = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: true),
                ReadAtUtc = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: true),
                PlayedAtUtc = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_WhatsAppMessageReceipts", x => new { x.MessageId, x.ReceiverJid });
                table.ForeignKey(
                    name: "FK_WhatsAppMessageReceipts_RetainedWhatsAppMessages_MessageId",
                    column: x => x.MessageId,
                    principalTable: "RetainedWhatsAppMessages",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateTable(
            name: "WhatsAppMessageCaseLinks",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                MessageId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                CaseId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                LinkedByActor = table.Column<string>(type: "nvarchar(200)", maxLength: 200, nullable: false),
                LinkedAtUtc = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                LinkReason = table.Column<string>(type: "nvarchar(1000)", maxLength: 1000, nullable: false),
                PolicyKey = table.Column<string>(type: "nvarchar(100)", maxLength: 100, nullable: true),
                PolicyVersion = table.Column<int>(type: "int", nullable: true),
                OperationKey = table.Column<string>(type: "nvarchar(100)", maxLength: 100, nullable: false),
                CaseManualChaseId = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                CaseQueryId = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                PromotedCaseDocumentId = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                UnlinkedAtUtc = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: true),
                UnlinkedByActor = table.Column<string>(type: "nvarchar(200)", maxLength: 200, nullable: true),
                UnlinkReason = table.Column<string>(type: "nvarchar(1000)", maxLength: 1000, nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_WhatsAppMessageCaseLinks", x => x.Id);
                table.ForeignKey(
                    name: "FK_WhatsAppMessageCaseLinks_Cases_CaseId",
                    column: x => x.CaseId,
                    principalTable: "Cases",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Restrict);
                table.ForeignKey(
                    name: "FK_WhatsAppMessageCaseLinks_RetainedWhatsAppMessages_MessageId",
                    column: x => x.MessageId,
                    principalTable: "RetainedWhatsAppMessages",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Restrict);
            });

        migrationBuilder.CreateIndex(
            name: "IX_WhatsAppIdentityMappings_NormalizedUkPhone",
            table: "WhatsAppIdentityMappings",
            column: "NormalizedUkPhone",
            filter: "[NormalizedUkPhone] IS NOT NULL");

        migrationBuilder.CreateIndex(
            name: "IX_WhatsAppChats_ChatJid",
            table: "WhatsAppChats",
            column: "ChatJid",
            unique: true);

        migrationBuilder.CreateIndex(
            name: "IX_WhatsAppChats_LastActivityUtc_Id",
            table: "WhatsAppChats",
            columns: new[] { "LastActivityUtc", "Id" },
            descending: new[] { true, false });

        migrationBuilder.CreateIndex(
            name: "IX_WhatsAppGroupParticipants_PhoneNormalized",
            table: "WhatsAppGroupParticipants",
            column: "PhoneNormalized",
            filter: "[PhoneNormalized] IS NOT NULL");

        migrationBuilder.CreateIndex(
            name: "IX_WhatsAppChatContactLinks_ChatId_OrganizationId",
            table: "WhatsAppChatContactLinks",
            columns: new[] { "ChatId", "OrganizationId" },
            unique: true);

        migrationBuilder.CreateIndex(
            name: "IX_WhatsAppChatContactLinks_OrganizationId",
            table: "WhatsAppChatContactLinks",
            column: "OrganizationId",
            filter: "[State] = N'Confirmed'");

        migrationBuilder.CreateIndex(
            name: "IX_RetainedWhatsAppMessages_ProviderMessageId",
            table: "RetainedWhatsAppMessages",
            column: "ProviderMessageId",
            unique: true);

        migrationBuilder.CreateIndex(
            name: "IX_RetainedWhatsAppMessages_ChatId_TimestampUtc_Id",
            table: "RetainedWhatsAppMessages",
            columns: new[] { "ChatId", "TimestampUtc", "Id" },
            descending: new[] { false, true, false });

        migrationBuilder.CreateIndex(
            name: "IX_RetainedWhatsAppMessages_TimestampUtc_Id",
            table: "RetainedWhatsAppMessages",
            columns: new[] { "TimestampUtc", "Id" },
            filter: "[IntakeReceiptId] IS NULL");

        migrationBuilder.CreateIndex(
            name: "IX_RetainedWhatsAppMessages_FileHash",
            table: "RetainedWhatsAppMessages",
            column: "FileHash",
            filter: "[FileHash] IS NOT NULL");

        migrationBuilder.CreateIndex(
            name: "IX_RetainedWhatsAppMessages_MediaBurstKey",
            table: "RetainedWhatsAppMessages",
            column: "MediaBurstKey",
            filter: "[MediaBurstKey] IS NOT NULL AND [IntakeReceiptId] IS NULL");

        migrationBuilder.CreateIndex(
            name: "IX_RetainedWhatsAppMessages_ChatId_TimestampUtc",
            table: "RetainedWhatsAppMessages",
            columns: new[] { "ChatId", "TimestampUtc" },
            descending: new[] { false, true },
            filter: "[TriageDisposition] = N'Undecided'");

        migrationBuilder.CreateIndex(
            name: "IX_RetainedWhatsAppMessages_IntakeReceiptId",
            table: "RetainedWhatsAppMessages",
            column: "IntakeReceiptId");

        migrationBuilder.CreateIndex(
            name: "IX_WhatsAppMessageCaseLinks_MessageId_CaseId",
            table: "WhatsAppMessageCaseLinks",
            columns: new[] { "MessageId", "CaseId" },
            unique: true,
            filter: "[UnlinkedAtUtc] IS NULL");

        migrationBuilder.CreateIndex(
            name: "IX_WhatsAppMessageCaseLinks_CaseId_OperationKey",
            table: "WhatsAppMessageCaseLinks",
            columns: new[] { "CaseId", "OperationKey" },
            unique: true);

        migrationBuilder.CreateIndex(
            name: "IX_WhatsAppMessageCaseLinks_CaseId_LinkedAtUtc",
            table: "WhatsAppMessageCaseLinks",
            columns: new[] { "CaseId", "LinkedAtUtc" },
            descending: new[] { false, true });

        // The runtime roles' grants on the new tables (RuntimePermissions.csv).
        // The Web receives the reader's batches and records staff's decisions,
        // so it reads, inserts and updates every table and deletes only a
        // group's old members. The Worker reads them all and deletes expired
        // unlinked messages and their receipts; nothing else deletes a row.
        migrationBuilder.Sql("""
            GRANT SELECT, INSERT, UPDATE ON OBJECT::[dbo].[WhatsAppBridgeStates] TO [pegasus_web_runtime_role];
            GRANT SELECT, INSERT, UPDATE ON OBJECT::[dbo].[WhatsAppIdentityMappings] TO [pegasus_web_runtime_role];
            GRANT SELECT, INSERT, UPDATE ON OBJECT::[dbo].[WhatsAppChats] TO [pegasus_web_runtime_role];
            GRANT SELECT, INSERT, UPDATE, DELETE ON OBJECT::[dbo].[WhatsAppGroupParticipants] TO [pegasus_web_runtime_role];
            GRANT SELECT, INSERT, UPDATE ON OBJECT::[dbo].[WhatsAppChatContactLinks] TO [pegasus_web_runtime_role];
            GRANT SELECT, INSERT, UPDATE ON OBJECT::[dbo].[RetainedWhatsAppMessages] TO [pegasus_web_runtime_role];
            GRANT SELECT, INSERT, UPDATE ON OBJECT::[dbo].[WhatsAppMessageReceipts] TO [pegasus_web_runtime_role];
            GRANT SELECT, INSERT, UPDATE ON OBJECT::[dbo].[WhatsAppMessageCaseLinks] TO [pegasus_web_runtime_role];
            DENY DELETE ON OBJECT::[dbo].[WhatsAppBridgeStates] TO [pegasus_web_runtime_role];
            DENY DELETE ON OBJECT::[dbo].[WhatsAppIdentityMappings] TO [pegasus_web_runtime_role];
            DENY DELETE ON OBJECT::[dbo].[WhatsAppChats] TO [pegasus_web_runtime_role];
            DENY DELETE ON OBJECT::[dbo].[WhatsAppChatContactLinks] TO [pegasus_web_runtime_role];
            DENY DELETE ON OBJECT::[dbo].[RetainedWhatsAppMessages] TO [pegasus_web_runtime_role];
            DENY DELETE ON OBJECT::[dbo].[WhatsAppMessageReceipts] TO [pegasus_web_runtime_role];
            DENY DELETE ON OBJECT::[dbo].[WhatsAppMessageCaseLinks] TO [pegasus_web_runtime_role];
            GRANT SELECT ON OBJECT::[dbo].[WhatsAppBridgeStates] TO [pegasus_worker_runtime_role];
            GRANT SELECT ON OBJECT::[dbo].[WhatsAppIdentityMappings] TO [pegasus_worker_runtime_role];
            GRANT SELECT ON OBJECT::[dbo].[WhatsAppChats] TO [pegasus_worker_runtime_role];
            GRANT SELECT ON OBJECT::[dbo].[WhatsAppGroupParticipants] TO [pegasus_worker_runtime_role];
            GRANT SELECT, INSERT ON OBJECT::[dbo].[WhatsAppChatContactLinks] TO [pegasus_worker_runtime_role];
            GRANT SELECT, INSERT, UPDATE, DELETE ON OBJECT::[dbo].[RetainedWhatsAppMessages] TO [pegasus_worker_runtime_role];
            GRANT SELECT, DELETE ON OBJECT::[dbo].[WhatsAppMessageReceipts] TO [pegasus_worker_runtime_role];
            GRANT SELECT, INSERT, UPDATE ON OBJECT::[dbo].[WhatsAppMessageCaseLinks] TO [pegasus_worker_runtime_role];
            DENY DELETE ON OBJECT::[dbo].[WhatsAppBridgeStates] TO [pegasus_worker_runtime_role];
            DENY DELETE ON OBJECT::[dbo].[WhatsAppIdentityMappings] TO [pegasus_worker_runtime_role];
            DENY DELETE ON OBJECT::[dbo].[WhatsAppChats] TO [pegasus_worker_runtime_role];
            DENY DELETE ON OBJECT::[dbo].[WhatsAppGroupParticipants] TO [pegasus_worker_runtime_role];
            DENY DELETE ON OBJECT::[dbo].[WhatsAppChatContactLinks] TO [pegasus_worker_runtime_role];
            DENY DELETE ON OBJECT::[dbo].[WhatsAppMessageCaseLinks] TO [pegasus_worker_runtime_role];
            """);
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(name: "WhatsAppMessageCaseLinks");
        migrationBuilder.DropTable(name: "WhatsAppMessageReceipts");
        migrationBuilder.DropTable(name: "RetainedWhatsAppMessages");
        migrationBuilder.DropTable(name: "WhatsAppChatContactLinks");
        migrationBuilder.DropTable(name: "WhatsAppGroupParticipants");
        migrationBuilder.DropTable(name: "WhatsAppChats");
        migrationBuilder.DropTable(name: "WhatsAppIdentityMappings");
        migrationBuilder.DropTable(name: "WhatsAppBridgeStates");
        migrationBuilder.DropCheckConstraint(
            name: "CK_WorkflowConfigurations_WhatsAppRetentionDays",
            table: "WorkflowConfigurations");
        migrationBuilder.DropColumn(name: "WhatsAppAutoIngestLinkedChatImages", table: "WorkflowConfigurations");
        migrationBuilder.DropColumn(name: "WhatsAppRetentionDays", table: "WorkflowConfigurations");
    }
}
