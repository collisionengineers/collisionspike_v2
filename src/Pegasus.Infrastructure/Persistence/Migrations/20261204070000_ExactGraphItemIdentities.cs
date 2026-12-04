using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Pegasus.Infrastructure.Persistence.Migrations;

/// <summary>
/// Graph item and conversation ids compare exactly (#2438): two ids in one
/// mailbox can differ only by letter case, and the database's case-insensitive
/// collation read them as one item. Four columns take a binary collation and the
/// three indexes over them are recreated. The Sent evidence index keeps the
/// filter the Baseline created it with, although the model carries none.
/// Non-additive, destructive route: no stored value changes, and once case-only
/// twins are stored the old collation cannot be put back.
/// </summary>
[DbContext(typeof(PegasusDbContext))]
[Migration("20261204070000_ExactGraphItemIdentities")]
public partial class ExactGraphItemIdentities : Migration
{
    private const string BinaryCollation = "Latin1_General_100_BIN2";

    protected override void Up(MigrationBuilder migrationBuilder)
    {
        // This migration carries no target model, so EF rebuilds no index
        // itself: each one is dropped and created here.
        migrationBuilder.DropIndex(
            name: "IX_RetainedMailboxMessages_MailboxId_ImmutableMessageId",
            table: "RetainedMailboxMessages");

        migrationBuilder.DropIndex(
            name: "IX_RetainedMailboxMessages_ConversationIdentity",
            table: "RetainedMailboxMessages");

        migrationBuilder.DropIndex(
            name: "IX_CaseReportSentEvidence_MailboxIdentity_ImmutableItemIdentity",
            table: "CaseReportSentEvidence");

        migrationBuilder.AlterColumn<string>(
            name: "ImmutableMessageId",
            table: "RetainedMailboxMessages",
            type: "nvarchar(500)",
            maxLength: 500,
            nullable: false,
            collation: BinaryCollation,
            oldClrType: typeof(string),
            oldType: "nvarchar(500)",
            oldMaxLength: 500,
            oldNullable: false);

        migrationBuilder.AlterColumn<string>(
            name: "ConversationIdentity",
            table: "RetainedMailboxMessages",
            type: "nvarchar(500)",
            maxLength: 500,
            nullable: true,
            collation: BinaryCollation,
            oldClrType: typeof(string),
            oldType: "nvarchar(500)",
            oldMaxLength: 500,
            oldNullable: true);

        migrationBuilder.AlterColumn<string>(
            name: "ImmutableItemIdentity",
            table: "CaseReportSentEvidence",
            type: "nvarchar(500)",
            maxLength: 500,
            nullable: false,
            collation: BinaryCollation,
            oldClrType: typeof(string),
            oldType: "nvarchar(500)",
            oldMaxLength: 500,
            oldNullable: false);

        migrationBuilder.AlterColumn<string>(
            name: "ObservedSentImmutableMessageId",
            table: "StaffMailSendOperations",
            type: "nvarchar(500)",
            maxLength: 500,
            nullable: true,
            collation: BinaryCollation,
            oldClrType: typeof(string),
            oldType: "nvarchar(500)",
            oldMaxLength: 500,
            oldNullable: true);

        migrationBuilder.CreateIndex(
            name: "IX_RetainedMailboxMessages_MailboxId_ImmutableMessageId",
            table: "RetainedMailboxMessages",
            columns: new[] { "MailboxId", "ImmutableMessageId" },
            unique: true,
            filter: "[MailboxId] IS NOT NULL");

        migrationBuilder.CreateIndex(
            name: "IX_RetainedMailboxMessages_ConversationIdentity",
            table: "RetainedMailboxMessages",
            column: "ConversationIdentity");

        migrationBuilder.CreateIndex(
            name: "IX_CaseReportSentEvidence_MailboxIdentity_ImmutableItemIdentity",
            table: "CaseReportSentEvidence",
            columns: new[] { "MailboxIdentity", "ImmutableItemIdentity" },
            unique: true,
            filter: "[MailboxIdentity] IS NOT NULL AND [ImmutableItemIdentity] IS NOT NULL");
    }

    protected override void Down(MigrationBuilder migrationBuilder) =>
        throw new NotSupportedException(
            "Graph ids that differ only by letter case may be stored; the case-insensitive collation is not restored.");
}
