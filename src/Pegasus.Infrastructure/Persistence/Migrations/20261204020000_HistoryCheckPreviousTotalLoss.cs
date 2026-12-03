using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Pegasus.Infrastructure.Persistence.Migrations;

/// <summary>
/// Experian previous total loss pre-selection: CaseWorks gains
/// <c>HistoryCheckPreviousTotalLoss</c>, recording whether the latest Experian
/// vehicle history check found a write-off so Valuation opens with Previous
/// total loss pre-selected at 20 % when no valuation is saved yet. Additive:
/// one non-nullable bit column defaulting to false; no existing row is
/// rewritten.
/// </summary>
[DbContext(typeof(PegasusDbContext))]
[Migration("20261204020000_HistoryCheckPreviousTotalLoss")]
public partial class HistoryCheckPreviousTotalLoss : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<bool>(
            name: "HistoryCheckPreviousTotalLoss",
            table: "CaseWorks",
            type: "bit",
            nullable: false,
            defaultValue: false);
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropColumn(
            name: "HistoryCheckPreviousTotalLoss",
            table: "CaseWorks");
    }
}
