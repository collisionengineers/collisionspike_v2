using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Pegasus.Infrastructure.Persistence.Migrations;

/// <summary>
/// Scheduled Case tasks: CaseTasks gain <c>ScheduledStage</c>, the stage a task waits
/// for, and <c>TakesOverNextAction</c>, whether an open task is the Case's Next action
/// in place of the computed step, and may now be <c>Scheduled</c>. Additive: two columns
/// (one nullable, one defaulted) and a state check that also admits the new state; every
/// existing row keeps its values and passes both checks.
/// </summary>
[DbContext(typeof(PegasusDbContext))]
[Migration("20261203170000_ScheduledCaseTasks")]
public partial class ScheduledCaseTasks : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<string>(
            name: "ScheduledStage",
            table: "CaseTasks",
            type: "nvarchar(40)",
            maxLength: 40,
            nullable: true);

        migrationBuilder.AddColumn<bool>(
            name: "TakesOverNextAction",
            table: "CaseTasks",
            type: "bit",
            nullable: false,
            defaultValue: false);

        migrationBuilder.DropCheckConstraint(name: "CK_CaseTasks_State", table: "CaseTasks");
        migrationBuilder.AddCheckConstraint(
            name: "CK_CaseTasks_State",
            table: "CaseTasks",
            sql: "[State] IN ('Open', 'Scheduled', 'Completed', 'Cancelled')");
        migrationBuilder.AddCheckConstraint(
            name: "CK_CaseTasks_ScheduledStage",
            table: "CaseTasks",
            sql: "([ScheduledStage] IS NULL OR [ScheduledStage] IN ('NotReady', 'Review', 'ReportPreparation', 'ReportSent')) AND ([State] <> 'Scheduled' OR [ScheduledStage] IS NOT NULL)");
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        // A task still waiting for its stage has no place in the earlier states.
        migrationBuilder.Sql("UPDATE [CaseTasks] SET [State] = N'Cancelled' WHERE [State] = N'Scheduled'");
        migrationBuilder.DropCheckConstraint(name: "CK_CaseTasks_ScheduledStage", table: "CaseTasks");
        migrationBuilder.DropCheckConstraint(name: "CK_CaseTasks_State", table: "CaseTasks");
        migrationBuilder.AddCheckConstraint(
            name: "CK_CaseTasks_State",
            table: "CaseTasks",
            sql: "[State] IN ('Open', 'Completed', 'Cancelled')");
        migrationBuilder.DropColumn(name: "TakesOverNextAction", table: "CaseTasks");
        migrationBuilder.DropColumn(name: "ScheduledStage", table: "CaseTasks");
    }
}
