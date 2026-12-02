using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Pegasus.Infrastructure.Persistence.Migrations;

/// <summary>
/// What the office PC's reader decodes and did not send: a retained WhatsApp
/// message gains the small JPEG WhatsApp keeps in it, a shared location's words
/// and coordinates, and a poll's and an event's name. Additive: six nullable
/// columns; no stored row changes.
/// </summary>
[DbContext(typeof(PegasusDbContext))]
[Migration("20261203170000_WhatsAppReaderFields")]
public partial class WhatsAppReaderFields : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<byte[]>(
            name: "Thumbnail",
            table: "RetainedWhatsAppMessages",
            type: "varbinary(max)",
            nullable: true);

        migrationBuilder.AddColumn<string>(
            name: "LocationText",
            table: "RetainedWhatsAppMessages",
            type: "nvarchar(500)",
            maxLength: 500,
            nullable: true);

        migrationBuilder.AddColumn<double>(
            name: "Latitude",
            table: "RetainedWhatsAppMessages",
            type: "float",
            nullable: true);

        migrationBuilder.AddColumn<double>(
            name: "Longitude",
            table: "RetainedWhatsAppMessages",
            type: "float",
            nullable: true);

        migrationBuilder.AddColumn<string>(
            name: "PollName",
            table: "RetainedWhatsAppMessages",
            type: "nvarchar(300)",
            maxLength: 300,
            nullable: true);

        migrationBuilder.AddColumn<string>(
            name: "EventName",
            table: "RetainedWhatsAppMessages",
            type: "nvarchar(300)",
            maxLength: 300,
            nullable: true);
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropColumn(name: "EventName", table: "RetainedWhatsAppMessages");
        migrationBuilder.DropColumn(name: "PollName", table: "RetainedWhatsAppMessages");
        migrationBuilder.DropColumn(name: "Longitude", table: "RetainedWhatsAppMessages");
        migrationBuilder.DropColumn(name: "Latitude", table: "RetainedWhatsAppMessages");
        migrationBuilder.DropColumn(name: "LocationText", table: "RetainedWhatsAppMessages");
        migrationBuilder.DropColumn(name: "Thumbnail", table: "RetainedWhatsAppMessages");
    }
}
