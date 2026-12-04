using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Pegasus.Infrastructure.Persistence.Migrations;

/// <summary>
/// A Principal's rule raises Case alerts, pins Case notes and notifies the
/// Engineer (operator, 4 December 2026). An alert and a note pin record who
/// did it as a member of staff or as a rule, exactly one of the two, and the
/// bell gains the rule's cause.
/// <para>
/// Migration class: non-additive. <c>CaseAlerts.RaisedByStaffId</c> and
/// <c>CaseNotePins.PinnedByStaffId</c> become nullable beside a new rule id,
/// with a check that exactly one is set; the bell's cause check gains
/// <c>PrincipalRule</c>. Every existing row is a member of staff's and passes
/// unchanged. Recovery boundary: a release before this one reads a staff id
/// on every alert and pin and only the causes it knows, so before rolling
/// back, the rows a rule wrote since (alerts and pins with a rule id, bell
/// rows of cause <c>PrincipalRule</c>) are removed or the rollback waits;
/// <see cref="Down"/> refuses while any exists rather than losing them.
/// </para>
/// </summary>
[DbContext(typeof(PegasusDbContext))]
[Migration("20261204060000_PrincipalRuleAlertsAndPins")]
public partial class PrincipalRuleAlertsAndPins : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AlterColumn<Guid>(
            name: "RaisedByStaffId",
            table: "CaseAlerts",
            type: "uniqueidentifier",
            nullable: true,
            oldClrType: typeof(Guid),
            oldType: "uniqueidentifier");

        migrationBuilder.AddColumn<Guid>(
            name: "RaisedByRuleId",
            table: "CaseAlerts",
            type: "uniqueidentifier",
            nullable: true);

        migrationBuilder.AlterColumn<Guid>(
            name: "PinnedByStaffId",
            table: "CaseNotePins",
            type: "uniqueidentifier",
            nullable: true,
            oldClrType: typeof(Guid),
            oldType: "uniqueidentifier");

        migrationBuilder.AddColumn<Guid>(
            name: "PinnedByRuleId",
            table: "CaseNotePins",
            type: "uniqueidentifier",
            nullable: true);

        migrationBuilder.AddCheckConstraint(
            name: "CK_CaseAlerts_RaisedBy",
            table: "CaseAlerts",
            sql: "([RaisedByStaffId] IS NOT NULL AND [RaisedByRuleId] IS NULL) OR ([RaisedByStaffId] IS NULL AND [RaisedByRuleId] IS NOT NULL)");

        migrationBuilder.AddCheckConstraint(
            name: "CK_CaseNotePins_PinnedBy",
            table: "CaseNotePins",
            sql: "([PinnedByStaffId] IS NOT NULL AND [PinnedByRuleId] IS NULL) OR ([PinnedByStaffId] IS NULL AND [PinnedByRuleId] IS NOT NULL)");

        migrationBuilder.Sql("""
            ALTER TABLE [dbo].[StaffNotifications] DROP CONSTRAINT [CK_StaffNotifications_Cause];
            ALTER TABLE [dbo].[StaffNotifications] WITH CHECK ADD CONSTRAINT [CK_StaffNotifications_Cause]
                CHECK ([Cause] IN ('AiDraftReady', 'CaseAssigned', 'EditedByOther', 'EmailReceived', 'QueryReceived', 'CancellationReceived', 'QueryAssigned', 'PhotosReceived', 'PrincipalRule'));
            """);
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        // Nothing a rule wrote is lost silently: the rollback waits until
        // those rows are dealt with.
        migrationBuilder.Sql("""
            IF EXISTS (SELECT 1 FROM [dbo].[CaseAlerts] WHERE [RaisedByRuleId] IS NOT NULL)
                OR EXISTS (SELECT 1 FROM [dbo].[CaseNotePins] WHERE [PinnedByRuleId] IS NOT NULL)
                OR EXISTS (SELECT 1 FROM [dbo].[StaffNotifications] WHERE [Cause] = N'PrincipalRule')
                THROW 51000, N'Rows a Principal''s rule wrote exist; remove them before rolling back.', 1;
            ALTER TABLE [dbo].[StaffNotifications] DROP CONSTRAINT [CK_StaffNotifications_Cause];
            ALTER TABLE [dbo].[StaffNotifications] WITH CHECK ADD CONSTRAINT [CK_StaffNotifications_Cause]
                CHECK ([Cause] IN ('AiDraftReady', 'CaseAssigned', 'EditedByOther', 'EmailReceived', 'QueryReceived', 'CancellationReceived', 'QueryAssigned', 'PhotosReceived'));
            """);

        migrationBuilder.DropCheckConstraint(
            name: "CK_CaseNotePins_PinnedBy",
            table: "CaseNotePins");

        migrationBuilder.DropCheckConstraint(
            name: "CK_CaseAlerts_RaisedBy",
            table: "CaseAlerts");

        migrationBuilder.DropColumn(
            name: "PinnedByRuleId",
            table: "CaseNotePins");

        migrationBuilder.AlterColumn<Guid>(
            name: "PinnedByStaffId",
            table: "CaseNotePins",
            type: "uniqueidentifier",
            nullable: false,
            oldClrType: typeof(Guid),
            oldType: "uniqueidentifier",
            oldNullable: true);

        migrationBuilder.DropColumn(
            name: "RaisedByRuleId",
            table: "CaseAlerts");

        migrationBuilder.AlterColumn<Guid>(
            name: "RaisedByStaffId",
            table: "CaseAlerts",
            type: "uniqueidentifier",
            nullable: false,
            oldClrType: typeof(Guid),
            oldType: "uniqueidentifier",
            oldNullable: true);
    }
}
