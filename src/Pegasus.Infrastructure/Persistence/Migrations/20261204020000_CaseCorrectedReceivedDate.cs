using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Pegasus.Infrastructure.Persistence.Migrations;

/// <summary>
/// Cases gain <c>CorrectedReceivedAtUtc</c>, the Received date staff set. Additive: one
/// nullable column; every existing Case holds nothing and keeps the date it was received.
/// </summary>
[DbContext(typeof(PegasusDbContext))]
[Migration("20261204020000_CaseCorrectedReceivedDate")]
public partial class CaseCorrectedReceivedDate : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder) =>
        migrationBuilder.AddColumn<DateTimeOffset>(
            name: "CorrectedReceivedAtUtc",
            table: "Cases",
            type: "datetimeoffset",
            nullable: true);

    protected override void Down(MigrationBuilder migrationBuilder) =>
        migrationBuilder.DropColumn(
            name: "CorrectedReceivedAtUtc",
            table: "Cases");
}
