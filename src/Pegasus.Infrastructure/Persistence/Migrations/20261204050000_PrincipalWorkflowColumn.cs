using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Pegasus.Infrastructure.Persistence.Migrations;

/// <summary>
/// A Principal's workflow (operator, 4 December 2026): Principals gains
/// <c>WorkflowJson</c>, its requirements and rules apart from the office's
/// standard. Additive: one nullable column; null is the standard, so every
/// existing Principal keeps today's behaviour and no row is rewritten. A
/// release before this one ignores the column.
/// </summary>
[DbContext(typeof(PegasusDbContext))]
[Migration("20261204050000_PrincipalWorkflowColumn")]
public partial class PrincipalWorkflowColumn : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<string>(
            name: "WorkflowJson",
            table: "Principals",
            type: "nvarchar(max)",
            nullable: true);
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropColumn(
            name: "WorkflowJson",
            table: "Principals");
    }
}
