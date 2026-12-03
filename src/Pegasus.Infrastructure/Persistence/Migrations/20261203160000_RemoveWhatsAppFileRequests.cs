using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Pegasus.Infrastructure.Persistence.Migrations;

/// <summary>
/// Staff no longer ask the office PC for a WhatsApp message's file one by one:
/// drops <c>RetainedWhatsAppMessages.MediaFetchRequested</c>, the flag that act
/// set. Non-additive: which files were asked for is not kept. The history entry
/// each ask left, and every file already held, stay.
/// </summary>
[DbContext(typeof(PegasusDbContext))]
[Migration("20261203160000_RemoveWhatsAppFileRequests")]
public partial class RemoveWhatsAppFileRequests : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder) =>
        migrationBuilder.DropColumn(name: "MediaFetchRequested", table: "RetainedWhatsAppMessages");

    protected override void Down(MigrationBuilder migrationBuilder) =>
        migrationBuilder.AddColumn<bool>(
            name: "MediaFetchRequested",
            table: "RetainedWhatsAppMessages",
            type: "bit",
            nullable: false,
            defaultValue: false);
}
