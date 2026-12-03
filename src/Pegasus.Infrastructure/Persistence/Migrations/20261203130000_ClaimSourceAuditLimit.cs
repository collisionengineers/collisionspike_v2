using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Pegasus.Infrastructure.Persistence.Migrations;

/// <summary>
/// A Claim Source's Audit reports setting: Organizations gain
/// <c>AuditReports</c> (allow, total_loss or never), which Create audit asks of
/// the Claim Source an Inspection + Audit Case names. Every contact holds
/// <c>allow</c>. Right Choice Insurance Brokers is set to <c>total_loss</c> and
/// Hastings Insurance to <c>never</c> where each exists as a Claim Source
/// still holding <c>allow</c>; a database without one leaves it unset.
/// Additive: one defaulted column with its check constraint, and two guarded
/// updates that set only that new column; no existing value is rewritten and
/// no Audit already created changes.
/// </summary>
[DbContext(typeof(PegasusDbContext))]
[Migration("20261203130000_ClaimSourceAuditLimit")]
public partial class ClaimSourceAuditLimit : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<string>(
            name: "AuditReports",
            table: "Organizations",
            type: "nvarchar(20)",
            maxLength: 20,
            nullable: false,
            defaultValue: "allow");

        migrationBuilder.AddCheckConstraint(
            name: "CK_Organizations_AuditReports",
            table: "Organizations",
            sql: "[AuditReports] IN ('allow', 'total_loss', 'never')");

        if (ActiveProvider == "Microsoft.EntityFrameworkCore.SqlServer")
        {
            migrationBuilder.Sql(SetSql);
        }
    }

    /// <summary>
    /// Right Choice's "if total loss, do not produce an Audit report" and
    /// Hastings Insurance's "do not produce an audit report", as the Claim
    /// Source setting. Each update matches the Claim Source by name and acts
    /// only while it still holds the default, so a second run, or a setting an
    /// Administrator has already changed, is left alone. Held apart so a test
    /// can run it again.
    /// </summary>
    internal const string SetSql =
        """
        UPDATE [dbo].[Organizations] SET [AuditReports] = N'total_loss'
        WHERE [Role] = N'claim_source' AND [NormalizedName] = N'RIGHT CHOICE INSURANCE BROKERS' AND [AuditReports] = N'allow';
        UPDATE [dbo].[Organizations] SET [AuditReports] = N'never'
        WHERE [Role] = N'claim_source' AND [NormalizedName] = N'HASTINGS INSURANCE' AND [AuditReports] = N'allow';
        """;

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropCheckConstraint(name: "CK_Organizations_AuditReports", table: "Organizations");
        migrationBuilder.DropColumn(name: "AuditReports", table: "Organizations");
    }
}
