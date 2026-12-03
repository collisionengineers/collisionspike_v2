using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Pegasus.Infrastructure.Persistence.Migrations;

/// <summary>
/// A hold keeps the reason it was placed with: CaseWorkflows gains
/// <c>HoldReason</c>, which a Held Case's Next action and the Cases list's
/// Current work read. Every Case Held when this runs takes the reason of its
/// latest <c>case_held</c> workflow event. Additive: one nullable column, one
/// update that fills only that new column, and a check constraint that the
/// filled rows satisfy; no existing value is rewritten.
/// </summary>
[DbContext(typeof(PegasusDbContext))]
[Migration("20261203180000_HoldReasonIsStored")]
public partial class HoldReasonIsStored : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<string>(
            name: "HoldReason",
            table: "CaseWorkflows",
            type: "nvarchar(500)",
            maxLength: 500,
            nullable: true);

        if (ActiveProvider == "Microsoft.EntityFrameworkCore.SqlServer")
        {
            migrationBuilder.Sql(BackfillSql);
        }

        migrationBuilder.AddCheckConstraint(
            name: "CK_CaseWorkflows_HoldReason",
            table: "CaseWorkflows",
            sql: "[HoldReason] IS NULL OR [HeldAtUtc] IS NOT NULL");
    }

    /// <summary>
    /// Each Held Case's reason from its latest <c>case_held</c> event, newest
    /// by time and then by version. Only a row with its hold's start recorded
    /// and no reason yet is filled, so the check constraint holds and a second
    /// run changes nothing. Held apart so a test can run it again.
    /// </summary>
    internal const string BackfillSql =
        """
        UPDATE [workflow] SET [HoldReason] = LEFT([held].[Reason], 500)
        FROM [dbo].[CaseWorkflows] AS [workflow]
        CROSS APPLY (
            SELECT TOP (1) [event].[Reason]
            FROM [dbo].[CaseWorkflowEvents] AS [event]
            WHERE [event].[CaseId] = [workflow].[CaseId] AND [event].[EventType] = N'case_held'
            ORDER BY [event].[OccurredAtUtc] DESC, [event].[AfterVersion] DESC
        ) AS [held]
        WHERE [workflow].[State] = N'Held'
            AND [workflow].[HeldAtUtc] IS NOT NULL
            AND [workflow].[HoldReason] IS NULL
            AND [held].[Reason] IS NOT NULL;
        """;

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropCheckConstraint(name: "CK_CaseWorkflows_HoldReason", table: "CaseWorkflows");
        migrationBuilder.DropColumn(name: "HoldReason", table: "CaseWorkflows");
    }
}
