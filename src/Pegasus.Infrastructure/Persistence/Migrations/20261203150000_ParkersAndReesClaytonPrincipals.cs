using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Pegasus.Infrastructure.Persistence.Migrations;

/// <summary>
/// Parkers Solicitors, code <c>PARKERS</c>, and Rees Clayton Solicitors, code
/// <c>RC</c>. Each Principal is created, active, where a database holds
/// neither the code nor the name, so that its accepted mail route has its
/// Principal on a fresh database. Production already holds both records, which
/// this migration leaves exactly as they are. Additive: seeded rows only, no
/// row is changed; the default fee and the default report sending rules are the
/// column defaults.
/// </summary>
[DbContext(typeof(PegasusDbContext))]
[Migration("20261203150000_ParkersAndReesClaytonPrincipals")]
public partial class ParkersAndReesClaytonPrincipals : Migration
{
    internal const string ParkersOrganizationId = "00000000-0000-4000-8000-00000000D040";
    internal const string ParkersPrincipalId = "00000000-0000-4000-8000-00000000C040";
    internal const string ParkersLineageId = "00000000-0000-4000-8000-00000000E040";
    internal const string ReesClaytonOrganizationId = "00000000-0000-4000-8000-00000000D041";
    internal const string ReesClaytonPrincipalId = "00000000-0000-4000-8000-00000000C041";
    internal const string ReesClaytonLineageId = "00000000-0000-4000-8000-00000000E041";

    protected override void Up(MigrationBuilder migrationBuilder)
    {
        if (ActiveProvider == "Microsoft.EntityFrameworkCore.SqlServer")
        {
            migrationBuilder.Sql(SeedSql);
        }
    }

    /// <summary>
    /// The two Principals with a physical inspection address, the original
    /// engineer's report workflow and no address, telephone or e-mail. Held
    /// apart so a test can run it a second time.
    /// </summary>
    internal const string SeedSql =
        $$"""
        IF NOT EXISTS (SELECT 1 FROM [dbo].[Principals] WHERE [Code] = N'PARKERS')
            AND NOT EXISTS (SELECT 1 FROM [dbo].[Organizations] WHERE [Role] = N'principal' AND [NormalizedName] = N'PARKERS SOLICITORS')
        BEGIN
            INSERT INTO [dbo].[Organizations] ([Active], [Address], [Email], [Id], [Name], [NotesOnEveryCase], [Postcode], [Role], [Telephone], [Version]) VALUES (1, NULL, NULL, '{{ParkersOrganizationId}}', N'Parkers Solicitors', NULL, NULL, N'principal', NULL, 0);
            INSERT INTO [dbo].[PrincipalSequenceLineages] ([CreatedAtUtc], [Id]) VALUES ('2026-12-03T15:00:00+00:00', '{{ParkersLineageId}}');
            INSERT INTO [dbo].[Principals] ([AuditWorkflow], [Code], [Id], [InspectionMode], [InvoicePaymentTerms], [InvoiceVatNumber], [IsActive], [OrganizationId], [PredecessorId], [PrincipalInvoice], [ReferenceScheme], [SequenceLineageId], [SuccessorId], [Version]) VALUES (N'original_engineer_report', N'PARKERS', '{{ParkersPrincipalId}}', N'physical_address', NULL, NULL, 1, '{{ParkersOrganizationId}}', NULL, N'none', N'principal_sequence', '{{ParkersLineageId}}', NULL, 0);
        END

        IF NOT EXISTS (SELECT 1 FROM [dbo].[Principals] WHERE [Code] = N'RC')
            AND NOT EXISTS (SELECT 1 FROM [dbo].[Organizations] WHERE [Role] = N'principal' AND [NormalizedName] = N'REES CLAYTON SOLICITORS')
        BEGIN
            INSERT INTO [dbo].[Organizations] ([Active], [Address], [Email], [Id], [Name], [NotesOnEveryCase], [Postcode], [Role], [Telephone], [Version]) VALUES (1, NULL, NULL, '{{ReesClaytonOrganizationId}}', N'Rees Clayton Solicitors', NULL, NULL, N'principal', NULL, 0);
            INSERT INTO [dbo].[PrincipalSequenceLineages] ([CreatedAtUtc], [Id]) VALUES ('2026-12-03T15:00:00+00:00', '{{ReesClaytonLineageId}}');
            INSERT INTO [dbo].[Principals] ([AuditWorkflow], [Code], [Id], [InspectionMode], [InvoicePaymentTerms], [InvoiceVatNumber], [IsActive], [OrganizationId], [PredecessorId], [PrincipalInvoice], [ReferenceScheme], [SequenceLineageId], [SuccessorId], [Version]) VALUES (N'original_engineer_report', N'RC', '{{ReesClaytonPrincipalId}}', N'physical_address', NULL, NULL, 1, '{{ReesClaytonOrganizationId}}', NULL, N'none', N'principal_sequence', '{{ReesClaytonLineageId}}', NULL, 0);
        END
        """;

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        if (ActiveProvider == "Microsoft.EntityFrameworkCore.SqlServer")
        {
            // A seeded Principal goes only while nothing refers to it; one
            // that has Cases stays, as any other Principal would.
            migrationBuilder.Sql($"""
                IF NOT EXISTS (SELECT 1 FROM [dbo].[Cases] WHERE [PrincipalId] IN ('{ParkersPrincipalId}', '{ReesClaytonPrincipalId}'))
                    AND NOT EXISTS (SELECT 1 FROM [dbo].[Principals] WHERE [PredecessorId] IN ('{ParkersPrincipalId}', '{ReesClaytonPrincipalId}') OR [SuccessorId] IN ('{ParkersPrincipalId}', '{ReesClaytonPrincipalId}'))
                BEGIN
                    DELETE FROM [dbo].[ContactPrincipalLinks] WHERE [PrincipalId] IN ('{ParkersPrincipalId}', '{ReesClaytonPrincipalId}');
                    DELETE FROM [dbo].[Principals] WHERE [Id] IN ('{ParkersPrincipalId}', '{ReesClaytonPrincipalId}');
                    DELETE FROM [dbo].[CaseSequences] WHERE [SequenceLineageId] IN ('{ParkersLineageId}', '{ReesClaytonLineageId}');
                    DELETE FROM [dbo].[PrincipalSequenceLineages] WHERE [Id] IN ('{ParkersLineageId}', '{ReesClaytonLineageId}') AND NOT EXISTS (SELECT 1 FROM [dbo].[Principals] WHERE [SequenceLineageId] IN ('{ParkersLineageId}', '{ReesClaytonLineageId}'));
                    DELETE FROM [dbo].[Organizations] WHERE [Id] IN ('{ParkersOrganizationId}', '{ReesClaytonOrganizationId}') AND NOT EXISTS (SELECT 1 FROM [dbo].[Principals] WHERE [OrganizationId] IN ('{ParkersOrganizationId}', '{ReesClaytonOrganizationId}'));
                END
                """);
        }
    }
}
