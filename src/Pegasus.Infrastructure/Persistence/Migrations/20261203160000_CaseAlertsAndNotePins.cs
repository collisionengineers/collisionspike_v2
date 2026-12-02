using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Pegasus.Infrastructure.Persistence.Migrations;

/// <summary>
/// Case alerts with each member of staff's acknowledgement of them, and the
/// Case notes pinned to the sidebar. The acts' history events change nothing on
/// the Case and carry the Case's version as it stands, so they join the event
/// types the unique version index leaves out. Additive: three new tables, and
/// that index swapped for the same index with a narrower filter; no row is
/// rewritten.
/// </summary>
[DbContext(typeof(PegasusDbContext))]
[Migration("20261203160000_CaseAlertsAndNotePins")]
public partial class CaseAlertsAndNotePins : Migration
{
    private const string EventsTable = "CaseWorkflowEvents";
    private const string VersionIndex = "IX_CaseWorkflowEvents_CaseId_AfterVersion";
    private const string PreviousVersionFilter =
        "[EventType] <> 'operator_note' AND [EventType] <> 'case_guidance_applied' "
        + "AND [EventType] <> 'case_report_draft_previewed' AND [EventType] <> 'case_report_artifact_downloaded' "
        + "AND [EventType] <> 'case_estimate_document_previewed' AND [EventType] <> 'edit_lease_taken_over' AND [EventType] <> 'market_research_attached' "
        + "AND [EventType] <> 'correspondence_sent' "
        + "AND [EventType] <> 'instruction_moved_to_deleted_items' AND [EventType] <> 'instruction_move_failed' "
        + "AND [EventType] <> 'correspondence_moved_to_deleted_items' AND [EventType] <> 'correspondence_move_failed' "
        + "AND [EventType] <> 'market_research_submitted'";
    private const string VersionFilter = PreviousVersionFilter
        + " AND [EventType] <> 'case_alert_raised' AND [EventType] <> 'case_alert_acknowledged' "
        + "AND [EventType] <> 'case_alert_cancelled' AND [EventType] <> 'note_pinned' AND [EventType] <> 'note_unpinned'";
    private static readonly string[] VersionColumns = ["CaseId", "AfterVersion"];
    private static readonly string[] AlertColumns = ["CaseId", "RaisedAtUtc"];
    private static readonly string[] PinColumns = ["CaseId", "PinnedAtUtc"];

    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropIndex(name: VersionIndex, table: EventsTable);
        migrationBuilder.CreateIndex(
            name: VersionIndex,
            table: EventsTable,
            columns: VersionColumns,
            unique: true,
            filter: VersionFilter);

        migrationBuilder.CreateTable(
            name: "CaseAlerts",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                CaseId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                Text = table.Column<string>(type: "nvarchar(500)", maxLength: 500, nullable: false),
                RaisedByStaffId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                RaisedAtUtc = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                CancelledByStaffId = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                CancelledAtUtc = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_CaseAlerts", x => x.Id);
                table.CheckConstraint(
                    "CK_CaseAlerts_Cancellation",
                    "([CancelledByStaffId] IS NULL AND [CancelledAtUtc] IS NULL) OR ([CancelledByStaffId] IS NOT NULL AND [CancelledAtUtc] IS NOT NULL)");
                table.ForeignKey(
                    name: "FK_CaseAlerts_CaseWorkflows_CaseId",
                    column: x => x.CaseId,
                    principalTable: "CaseWorkflows",
                    principalColumn: "CaseId",
                    onDelete: ReferentialAction.Restrict);
            });

        migrationBuilder.CreateTable(
            name: "CaseNotePins",
            columns: table => new
            {
                NoteId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                CaseId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                PinnedByStaffId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                PinnedAtUtc = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_CaseNotePins", x => x.NoteId);
                table.ForeignKey(
                    name: "FK_CaseNotePins_CaseWorkflowEvents_NoteId",
                    column: x => x.NoteId,
                    principalTable: "CaseWorkflowEvents",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Restrict);
            });

        migrationBuilder.CreateTable(
            name: "CaseAlertAcknowledgements",
            columns: table => new
            {
                AlertId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                StaffId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                AcknowledgedAtUtc = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_CaseAlertAcknowledgements", x => new { x.AlertId, x.StaffId });
                table.ForeignKey(
                    name: "FK_CaseAlertAcknowledgements_CaseAlerts_AlertId",
                    column: x => x.AlertId,
                    principalTable: "CaseAlerts",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Restrict);
            });

        migrationBuilder.CreateIndex(
            name: "IX_CaseAlerts_CaseId_RaisedAtUtc",
            table: "CaseAlerts",
            columns: AlertColumns);

        migrationBuilder.CreateIndex(
            name: "IX_CaseNotePins_CaseId_PinnedAtUtc",
            table: "CaseNotePins",
            columns: PinColumns);

        // The runtime roles' grants on the new tables (RuntimePermissions.csv):
        // the Web raises, acknowledges, cancels, pins and unpins; an unpinned
        // note's pin row is deleted, and the Worker touches none of them.
        migrationBuilder.Sql("""
            GRANT SELECT, INSERT, UPDATE ON OBJECT::[dbo].[CaseAlerts] TO [pegasus_web_runtime_role];
            DENY DELETE ON OBJECT::[dbo].[CaseAlerts] TO [pegasus_web_runtime_role];
            DENY DELETE ON OBJECT::[dbo].[CaseAlerts] TO [pegasus_worker_runtime_role];
            GRANT SELECT, INSERT ON OBJECT::[dbo].[CaseAlertAcknowledgements] TO [pegasus_web_runtime_role];
            DENY UPDATE, DELETE ON OBJECT::[dbo].[CaseAlertAcknowledgements] TO [pegasus_web_runtime_role];
            DENY DELETE ON OBJECT::[dbo].[CaseAlertAcknowledgements] TO [pegasus_worker_runtime_role];
            GRANT SELECT, INSERT, DELETE ON OBJECT::[dbo].[CaseNotePins] TO [pegasus_web_runtime_role];
            DENY UPDATE ON OBJECT::[dbo].[CaseNotePins] TO [pegasus_web_runtime_role];
            DENY DELETE ON OBJECT::[dbo].[CaseNotePins] TO [pegasus_worker_runtime_role];
            """);
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(name: "CaseAlertAcknowledgements");
        migrationBuilder.DropTable(name: "CaseAlerts");
        migrationBuilder.DropTable(name: "CaseNotePins");
        migrationBuilder.DropIndex(name: VersionIndex, table: EventsTable);
        migrationBuilder.CreateIndex(
            name: VersionIndex,
            table: EventsTable,
            columns: VersionColumns,
            unique: true,
            filter: PreviousVersionFilter);
    }
}
