using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Pegasus.Infrastructure.Persistence.Migrations;

/// <summary>
/// The initial report of a Garage authorisation and invoice Audit and the
/// hold that waits for its repair invoice. CaseReportGenerations gains
/// <c>IsInitial</c>, so a send of an initial report is counted nowhere;
/// CaseWorkflows gains <c>HoldAwaitsRepairInvoice</c>, the mark of a hold a
/// confirmed Repair invoice releases, which only a held Case may carry;
/// Principals gains <c>AuditReportNameInitial</c>, the name its Audit's
/// initial report is filed under, null for the standard name. Additive: three
/// new columns, each false or null on every existing row, and a check
/// constraint those rows satisfy; no existing value is rewritten.
/// </summary>
[DbContext(typeof(PegasusDbContext))]
[Migration("20261203190000_InitialReportsAndTheRepairInvoiceHold")]
public partial class InitialReportsAndTheRepairInvoiceHold : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<bool>(
            name: "IsInitial",
            table: "CaseReportGenerations",
            type: "bit",
            nullable: false,
            defaultValue: false);

        migrationBuilder.AddColumn<bool>(
            name: "HoldAwaitsRepairInvoice",
            table: "CaseWorkflows",
            type: "bit",
            nullable: false,
            defaultValue: false);

        migrationBuilder.AddCheckConstraint(
            name: "CK_CaseWorkflows_HoldAwaitsRepairInvoice",
            table: "CaseWorkflows",
            sql: "[HoldAwaitsRepairInvoice] = 0 OR [HeldAtUtc] IS NOT NULL");

        migrationBuilder.AddColumn<string>(
            name: "AuditReportNameInitial",
            table: "Principals",
            type: "nvarchar(120)",
            maxLength: 120,
            nullable: true);
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropColumn(name: "AuditReportNameInitial", table: "Principals");
        migrationBuilder.DropCheckConstraint(
            name: "CK_CaseWorkflows_HoldAwaitsRepairInvoice", table: "CaseWorkflows");
        migrationBuilder.DropColumn(name: "HoldAwaitsRepairInvoice", table: "CaseWorkflows");
        migrationBuilder.DropColumn(name: "IsInitial", table: "CaseReportGenerations");
    }
}
