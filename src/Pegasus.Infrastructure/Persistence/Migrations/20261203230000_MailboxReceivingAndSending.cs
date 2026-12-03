using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Pegasus.Infrastructure.Persistence.Migrations;

/// <summary>
/// A mailbox is described by its two uses alone: a Disabled one becomes one with
/// neither, every other keeps what it had, and <c>ApprovedMailboxes.State</c> is
/// dropped. The Web identity may now add the poll state it creates when a use is
/// switched on. Non-additive: which mailboxes were Disabled, and the uses a
/// Disabled one had ticked, are not kept.
/// </summary>
[DbContext(typeof(PegasusDbContext))]
[Migration("20261203230000_MailboxReceivingAndSending")]
public partial class MailboxReceivingAndSending : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql(
            "UPDATE [ApprovedMailboxes] SET [AllowIncoming] = 0, [AllowOutgoing] = 0 WHERE [State] = N'Disabled';");
        migrationBuilder.DropColumn(name: "State", table: "ApprovedMailboxes");

        if (ActiveProvider == "Microsoft.EntityFrameworkCore.SqlServer")
        {
            migrationBuilder.Sql(
                "GRANT INSERT ON OBJECT::[dbo].[ApprovedInboxPollStates] TO [pegasus_web_runtime_role];");
            migrationBuilder.Sql(
                "GRANT INSERT ON OBJECT::[dbo].[ApprovedSentPollStates] TO [pegasus_web_runtime_role];");
        }
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        if (ActiveProvider == "Microsoft.EntityFrameworkCore.SqlServer")
        {
            migrationBuilder.Sql(
                "REVOKE INSERT ON OBJECT::[dbo].[ApprovedInboxPollStates] FROM [pegasus_web_runtime_role];");
            migrationBuilder.Sql(
                "REVOKE INSERT ON OBJECT::[dbo].[ApprovedSentPollStates] FROM [pegasus_web_runtime_role];");
        }

        migrationBuilder.AddColumn<string>(
            name: "State",
            table: "ApprovedMailboxes",
            type: "nvarchar(40)",
            maxLength: 40,
            nullable: false,
            defaultValue: "Approved");
    }
}
