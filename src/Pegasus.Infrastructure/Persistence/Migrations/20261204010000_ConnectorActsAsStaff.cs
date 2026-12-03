using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Pegasus.Infrastructure.Persistence.Migrations;

/// <summary>
/// What a member of staff's connector did: the mark on a Case's and a Triage
/// Case's history and on a mail send, whose observed Sent item writes history
/// later, and the version a connector's write left on an edit lease it keeps.
/// Additive: five new columns, two of them nullable and three defaulting to
/// false; no row is rewritten.
/// </summary>
[DbContext(typeof(PegasusDbContext))]
[Migration("20261204010000_ConnectorActsAsStaff")]
public partial class ConnectorActsAsStaff : Migration
{
    private const string Mark = "ViaConnector";
    private static readonly string[] MarkedTables = ["CaseWorkflowEvents", "TriageHistory", "StaffMailSendOperations"];

    protected override void Up(MigrationBuilder migrationBuilder)
    {
        foreach (var table in MarkedTables)
        {
            migrationBuilder.AddColumn<bool>(
                name: Mark,
                table: table,
                type: "bit",
                nullable: false,
                defaultValue: false);
        }

        migrationBuilder.AddColumn<long>(
            name: "EditLeaseConnectorVersion",
            table: "CaseWorkflows",
            type: "bigint",
            nullable: true);
        migrationBuilder.AddColumn<long>(
            name: "ConnectorVersion",
            table: "EditScopes",
            type: "bigint",
            nullable: true);
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropColumn(name: "ConnectorVersion", table: "EditScopes");
        migrationBuilder.DropColumn(name: "EditLeaseConnectorVersion", table: "CaseWorkflows");
        foreach (var table in MarkedTables)
        {
            migrationBuilder.DropColumn(name: Mark, table: table);
        }
    }
}
