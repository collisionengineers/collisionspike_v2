using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Pegasus.Infrastructure.Persistence.Migrations;

/// <summary>
/// Additive: indexes undecided, non-revoked WhatsApp messages by
/// <c>RetainedAtUtc</c> descending so the minute Case-association pass finds
/// newly retained messages by a seek instead of scanning the retained messages.
/// </summary>
[DbContext(typeof(PegasusDbContext))]
[Migration("20261203160000_WhatsAppRecentAssociationIndex")]
public partial class WhatsAppRecentAssociationIndex : Migration
{
    private static readonly string[] IndexColumns = ["RetainedAtUtc", "TimestampUtc", "Id"];
    private static readonly bool[] IndexDescending = [true, true, true];

    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateIndex(
            name: "IX_RetainedWhatsAppMessages_RetainedAtUtc_TimestampUtc_Id",
            table: "RetainedWhatsAppMessages",
            columns: IndexColumns,
            descending: IndexDescending,
            filter: "[TriageDisposition] = N'Undecided' AND [RevokedAtUtc] IS NULL");
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropIndex(
            name: "IX_RetainedWhatsAppMessages_RetainedAtUtc_TimestampUtc_Id",
            table: "RetainedWhatsAppMessages");
    }
}
