using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Pegasus.Infrastructure.Persistence.Migrations;

/// <summary>
/// Scheduled Case tasks: CaseTasks gain <c>ScheduledStage</c>, the stage a task waits
/// for, and <c>TakesOverNextAction</c>, whether an open task is the Case's Next action
/// in place of the computed step, and may now be <c>Scheduled</c>. Additive: two columns
/// (one nullable, one defaulted), a grant of UPDATE on CaseTasks to the Worker's runtime role, and a state check that also admits the new state; every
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

        // The state check is replaced by one that admits one more value: it widens, so every
        // row that passed it still passes. Raw SQL because the model builder can only drop and
        // add a check, which reads as narrowing.
        migrationBuilder.Sql(
            "ALTER TABLE [CaseTasks] DROP CONSTRAINT [CK_CaseTasks_State];" +
            "ALTER TABLE [CaseTasks] ADD CONSTRAINT [CK_CaseTasks_State] CHECK ([State] IN ('Open', 'Scheduled', 'Completed', 'Cancelled'));");
        migrationBuilder.AddCheckConstraint(
            name: "CK_CaseTasks_ScheduledStage",
            table: "CaseTasks",
            sql: "([ScheduledStage] IS NULL OR [ScheduledStage] IN ('NotReady', 'Review', 'ReportPreparation', 'ReportSent')) AND ([State] <> 'Scheduled' OR [ScheduledStage] IS NOT NULL)");

        // The Worker moves Cases between stages, and that save opens or cancels a Case's
        // waiting tasks, so it may now update them.
        if (ActiveProvider == "Microsoft.EntityFrameworkCore.SqlServer")
        {
            migrationBuilder.Sql(
                "GRANT UPDATE ON OBJECT::[dbo].[CaseTasks] TO [pegasus_worker_runtime_role];");
        }
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        if (ActiveProvider == "Microsoft.EntityFrameworkCore.SqlServer")
        {
            migrationBuilder.Sql(
                "REVOKE UPDATE ON OBJECT::[dbo].[CaseTasks] FROM [pegasus_worker_runtime_role];");
        }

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
