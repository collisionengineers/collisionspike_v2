using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Pegasus.Infrastructure.Persistence.Migrations;

/// <summary>
/// An Image Intake record's edit scope takes a request to edit as a Case lease
/// does: the scope row holds the one request standing against it (who asked, the
/// holder asked, when, the operation key and the answer). Additive: seven nullable
/// columns and two check constraints on EditScopes, which no existing row
/// violates; no row is rewritten.
/// </summary>
[DbContext(typeof(PegasusDbContext))]
[Migration("20261203120000_EditScopeRequests")]
public partial class EditScopeRequests : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<string>(
            name: "EditRequestAnswer",
            table: "EditScopes",
            type: "nvarchar(16)",
            maxLength: 16,
            nullable: true);

        migrationBuilder.AddColumn<string>(
            name: "EditRequestHolder",
            table: "EditScopes",
            type: "nvarchar(200)",
            maxLength: 200,
            nullable: true);

        migrationBuilder.AddColumn<Guid>(
            name: "EditRequestId",
            table: "EditScopes",
            type: "uniqueidentifier",
            nullable: true);

        migrationBuilder.AddColumn<string>(
            name: "EditRequestOperationKey",
            table: "EditScopes",
            type: "nvarchar(100)",
            maxLength: 100,
            nullable: true);

        migrationBuilder.AddColumn<DateTimeOffset>(
            name: "EditRequestedAtUtc",
            table: "EditScopes",
            type: "datetimeoffset",
            nullable: true);

        migrationBuilder.AddColumn<string>(
            name: "EditRequester",
            table: "EditScopes",
            type: "nvarchar(200)",
            maxLength: 200,
            nullable: true);

        migrationBuilder.AddColumn<string>(
            name: "EditRequesterKind",
            table: "EditScopes",
            type: "nvarchar(40)",
            maxLength: 40,
            nullable: true);

        migrationBuilder.AddCheckConstraint(
            name: "CK_EditScopes_EditRequestAnswer",
            table: "EditScopes",
            sql: "[EditRequestAnswer] IS NULL OR [EditRequestAnswer] IN ('accepted', 'declined', 'withdrawn')");

        migrationBuilder.AddCheckConstraint(
            name: "CK_EditScopes_EditRequestShape",
            table: "EditScopes",
            sql: "([EditRequestId] IS NULL AND [EditRequesterKind] IS NULL AND [EditRequester] IS NULL AND [EditRequestHolder] IS NULL AND [EditRequestOperationKey] IS NULL AND [EditRequestedAtUtc] IS NULL AND [EditRequestAnswer] IS NULL) OR ([EditRequestId] IS NOT NULL AND [EditRequesterKind] IS NOT NULL AND [EditRequester] IS NOT NULL AND [EditRequestHolder] IS NOT NULL AND [EditRequestOperationKey] IS NOT NULL AND [EditRequestedAtUtc] IS NOT NULL)");
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropCheckConstraint(name: "CK_EditScopes_EditRequestShape", table: "EditScopes");
        migrationBuilder.DropCheckConstraint(name: "CK_EditScopes_EditRequestAnswer", table: "EditScopes");
        migrationBuilder.DropColumn(name: "EditRequesterKind", table: "EditScopes");
        migrationBuilder.DropColumn(name: "EditRequester", table: "EditScopes");
        migrationBuilder.DropColumn(name: "EditRequestedAtUtc", table: "EditScopes");
        migrationBuilder.DropColumn(name: "EditRequestOperationKey", table: "EditScopes");
        migrationBuilder.DropColumn(name: "EditRequestId", table: "EditScopes");
        migrationBuilder.DropColumn(name: "EditRequestHolder", table: "EditScopes");
        migrationBuilder.DropColumn(name: "EditRequestAnswer", table: "EditScopes");
    }
}
