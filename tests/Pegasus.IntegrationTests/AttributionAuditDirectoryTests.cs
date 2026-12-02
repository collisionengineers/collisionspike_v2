using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Pegasus.Infrastructure.Persistence;
using Pegasus.Infrastructure.Persistence.Migrations;

namespace Pegasus.IntegrationTests;

/// <summary>
/// The attribution audit's directory changes, met over records shaped as
/// production holds them before the migration: Principals inactive and at the
/// seeded fee, contacts with nothing in them, rules and notes in their
/// earlier wording. They are restated, a record the migration may not touch
/// is left alone, and met a second time nothing changes. Invented names and
/// numbers only.
/// </summary>
[Trait("Category", "SqlServer")]
public sealed class AttributionAuditDirectoryTests
{
    private const string ParkersOrganization = "00000000-0000-4000-8000-0000000fa001";
    private const string CanOrganization = "00000000-0000-4000-8000-0000000fa002";

    [Fact]
    public async Task ProductionShapedRecordsAreRestatedAndTheSecondRunChangesNothing()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        await using var scope = database.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<PegasusDbContext>();
        // ExecuteSqlRaw reads braces as placeholders, and the rules are JSON.
        Task<int> RawAsync(string sql) => context.Database.ExecuteSqlRawAsync(
            sql.Replace("{", "{{", StringComparison.Ordinal).Replace("}", "}}", StringComparison.Ordinal));
        async Task<string> RulesAsync(string code) => await context.Principals.AsNoTracking()
            .Where(principal => principal.Code == code)
            .Select(principal => principal.ReportSendingRulesJson)
            .SingleAsync();
        async Task<Guid> ContactIdAsync(string role, string name) => await context.Organizations.AsNoTracking()
            .Where(item => item.Role == role && item.Name == name)
            .Select(item => item.Id)
            .SingleAsync();
        Task<string?> NotesAsync(string code) => context.Organizations.AsNoTracking()
            .Where(item => item.Principals.Any(principal => principal.Code == code))
            .Select(item => item.NotesOnEveryCase)
            .SingleAsync();
        Task SetRulesAsync(string code, string json) => context.Principals
            .Where(principal => principal.Code == code)
            .ExecuteUpdateAsync(setters => setters.SetProperty(principal => principal.ReportSendingRulesJson, json));
        async Task<string> StoredAsync() => JsonSerializer.Serialize(new
        {
            Organizations = await context.Organizations.AsNoTracking().OrderBy(item => item.Id)
                .Select(item => new
                {
                    item.Id, item.Name, item.Role, item.Active, item.Email, item.Telephone, item.Address, item.Postcode,
                    item.NotesOnEveryCase, item.Version
                }).ToArrayAsync(),
            Principals = await context.Principals.AsNoTracking().OrderBy(item => item.Code)
                .Select(item => new
                {
                    item.Code, item.IsActive, item.DefaultFee, item.InspectionMode, item.DefaultInspectionLocationLabel,
                    item.DefaultInspectionAddress, item.DefaultInspectionPostcode, item.ReportSendingRulesJson
                }).ToArrayAsync(),
            Links = await context.Set<ContactPrincipalLinkEntity>().AsNoTracking()
                .OrderBy(item => item.PrincipalId).ThenBy(item => item.OrganizationId)
                .Select(item => new { item.PrincipalId, item.OrganizationId }).ToArrayAsync()
        });

        // Two Principals production holds inactive, at the seeded fee and on a
        // physical address with no location, one with a telephone of "1".
        await RawAsync(
            $$"""
            INSERT INTO [dbo].[Organizations] ([Active], [Address], [Email], [Id], [Name], [NotesOnEveryCase], [Postcode], [Role], [Telephone], [Version]) VALUES
                (0, NULL, NULL, '{{ParkersOrganization}}', N'Fixture Parkers', NULL, NULL, N'principal', NULL, 0),
                (0, NULL, NULL, '{{CanOrganization}}', N'Fixture Can', NULL, NULL, N'principal', N'1', 0);
            INSERT INTO [dbo].[PrincipalSequenceLineages] ([CreatedAtUtc], [Id]) VALUES
                ('2026-11-01T00:00:00+00:00', '00000000-0000-4000-8000-0000000fb001'),
                ('2026-11-01T00:00:00+00:00', '00000000-0000-4000-8000-0000000fb002');
            INSERT INTO [dbo].[Principals] ([AuditWorkflow], [Code], [DefaultFee], [DefaultInspectionAddress], [DefaultInspectionLocationLabel], [DefaultInspectionPostcode], [DefaultInspectionSourceKind], [Id], [InspectionMode], [InvoicePaymentTerms], [InvoiceVatNumber], [IsActive], [OrganizationId], [PredecessorId], [PrincipalInvoice], [ReferenceScheme], [ReportSendingRulesJson], [SequenceLineageId], [SuccessorId], [Version]) VALUES
                (N'original_engineer_report', N'PARKERS', 180.00, NULL, NULL, NULL, NULL, '00000000-0000-4000-8000-0000000fc001', N'physical_address', NULL, NULL, 0, '{{ParkersOrganization}}', NULL, N'none', N'principal_sequence', N'{"everyCase":[{"kind":"ReplyAll"}],"rules":[]}', '00000000-0000-4000-8000-0000000fb001', NULL, 0),
                (N'original_engineer_report', N'CAN', 180.00, NULL, NULL, NULL, NULL, '00000000-0000-4000-8000-0000000fc002', N'physical_address', NULL, NULL, 0, '{{CanOrganization}}', NULL, N'none', N'principal_sequence', N'{"everyCase":[{"kind":"ReplyAll"}],"rules":[]}', '00000000-0000-4000-8000-0000000fb002', NULL, 0);
            """);
        // Contacts as production holds them: empty, active, and linked as the
        // earlier wording had them.
        await RawAsync(
            """
            INSERT INTO [dbo].[Organizations] ([Active], [Address], [Email], [Id], [Name], [NotesOnEveryCase], [Postcode], [Role], [Telephone], [Version]) VALUES
                (1, NULL, NULL, '00000000-0000-4000-8000-0000000fa101', N'Samore Rentals', NULL, NULL, N'claim_source', NULL, 0),
                (1, NULL, NULL, '00000000-0000-4000-8000-0000000fa102', N'Easyclaim', NULL, NULL, N'claim_source', NULL, 0),
                (1, NULL, NULL, '00000000-0000-4000-8000-0000000fa103', N'30 Brewery Street', NULL, N'B6 4JB', N'repairer', NULL, 0);
            INSERT INTO [dbo].[ContactPrincipalLinks] ([PrincipalId], [OrganizationId])
            SELECT [p].[Id], '00000000-0000-4000-8000-0000000fa103' FROM [dbo].[Principals] AS [p] WHERE [p].[Code] IN (N'BC', N'BLACK');
            """);
        // SWADE active, as the baseline seeds it; the Principal PHOUSE under its earlier name.
        await RawAsync(
            """
            UPDATE [o] SET [Active] = 1 FROM [dbo].[Organizations] AS [o] INNER JOIN [dbo].[Principals] AS [p] ON [p].[OrganizationId] = [o].[Id] WHERE [p].[Code] = N'SWADE';
            UPDATE [dbo].[Principals] SET [IsActive] = 1 WHERE [Code] = N'SWADE';
            UPDATE [o] SET [Name] = N'Parkhouse' FROM [dbo].[Organizations] AS [o] INNER JOIN [dbo].[Principals] AS [p] ON [p].[OrganizationId] = [o].[Id] WHERE [p].[Code] = N'PHOUSE';
            UPDATE [dbo].[Principals] SET [DefaultFee] = 180.00;
            """);
        // Rules in their earlier wording.
        var rapidClaimsBureau = (await ContactIdAsync("claim_source", "Rapid Claims Bureau")).ToString("D");
        var rapidRentalSolutions = (await ContactIdAsync("claim_source", "Rapid Rental Solutions")).ToString("D");
        var kbsBefore = (await RulesAsync("KBS")).Replace(rapidClaimsBureau, rapidRentalSolutions, StringComparison.OrdinalIgnoreCase);
        Assert.NotEqual(await RulesAsync("KBS"), kbsBefore);
        await SetRulesAsync("KBS", kbsBefore);
        await SetRulesAsync("FRZ", (await RulesAsync("FRZ")).Replace("WhatsApp On Track", "WhatsApp Swade", StringComparison.Ordinal));
        await SetRulesAsync("PCH", (await RulesAsync("PCH")).Replace("\"kind\":\"Hold\",\"text\":\"Check the report", "\"kind\":\"Task\",\"text\":\"Check the report", StringComparison.Ordinal));
        await SetRulesAsync("MIDAS", (await RulesAsync("MIDAS")).Replace(",{\"kind\":\"Attach\",\"file\":\"FeeNoteSeparate\"}", string.Empty, StringComparison.Ordinal));
        var defaultRules = EfOrganizationAdministration.DefaultReportSendingJson;
        await SetRulesAsync("MBH", defaultRules);
        await SetRulesAsync("LEX", defaultRules);
        await context.Organizations
            .Where(item => item.Principals.Any(principal => principal.Code == "MBH"))
            .ExecuteUpdateAsync(setters => setters.SetProperty(
                item => item.NotesOnEveryCase,
                "Inbox: Engineers\r\nSending Report: Fee does not need sending separately - copy in Alisonnorris@wigansolicitors.com"));
        var kbsPreviously = await RulesAsync("KBS");
        var restate = AttributionAuditDirectory.RestateSql;

        await RawAsync(restate);

        var first = await StoredAsync();
        var principals = await context.Principals.AsNoTracking().ToDictionaryAsync(item => item.Code);
        var organizations = await context.Organizations.AsNoTracking().ToDictionaryAsync(item => item.Id);
        // Reactivated, with the settings the audit gives them, and the fee their notes show.
        foreach (var (code, id) in new[] { ("PARKERS", ParkersOrganization), ("CAN", CanOrganization) })
        {
            Assert.True(principals[code].IsActive, code);
            Assert.True(organizations[Guid.Parse(id)].Active, code);
            Assert.Equal(150.00m, principals[code].DefaultFee);
        }
        Assert.Equal("Star Motors", principals["PARKERS"].DefaultInspectionLocationLabel);
        Assert.Equal("E13 2JG", principals["PARKERS"].DefaultInspectionPostcode);
        Assert.Equal("image_based_assessment", principals["CAN"].InspectionMode);
        Assert.Equal("0141 473 2164", organizations[Guid.Parse(CanOrganization)].Telephone);
        // SWADE is inactive, as a Principal and as a contact.
        Assert.False(principals["SWADE"].IsActive);
        Assert.False(organizations[principals["SWADE"].OrganizationId].Active);
        Assert.Equal("Parkhouse Assist", organizations[principals["PHOUSE"].OrganizationId].Name);
        // Each Principal's fee follows its fee notes.
        Assert.Equal(100.00m, principals["AX"].DefaultFee);
        Assert.Equal(125.00m, principals["ROZZII"].DefaultFee);
        Assert.Equal(80.00m, principals["CW"].DefaultFee);
        Assert.Equal(200.00m, principals["TA"].DefaultFee);
        Assert.Equal(150.00m, principals["MBH"].DefaultFee);
        // Contacts: Samore Rentals filled, Easyclaim retired, the garage at 30 Brewery Street Samore's.
        var samore = organizations[Guid.Parse("00000000-0000-4000-8000-0000000fa101")];
        Assert.Equal("+44 7462 136036", samore.Telephone);
        Assert.Equal("B6 4JB", samore.Postcode);
        Assert.False(organizations[Guid.Parse("00000000-0000-4000-8000-0000000fa102")].Active);
        var brewery = organizations[Guid.Parse("00000000-0000-4000-8000-0000000fa103")];
        Assert.Equal("Samore Cars", brewery.Name);
        Assert.Equal(
            ["BLACK"],
            await context.Set<ContactPrincipalLinkEntity>().AsNoTracking()
                .Where(link => link.OrganizationId == brewery.Id)
                .Select(link => link.Principal.Code)
                .ToArrayAsync());
        // Rules read the new wording, and the notes lose the sentence the rule now holds.
        Assert.Equal(kbsPreviously.Replace(rapidRentalSolutions, rapidClaimsBureau, StringComparison.OrdinalIgnoreCase), await RulesAsync("KBS"));
        Assert.Contains("WhatsApp On Track", await RulesAsync("FRZ"), StringComparison.Ordinal);
        Assert.Contains("\"kind\":\"Hold\",\"text\":\"Check the report", await RulesAsync("PCH"), StringComparison.Ordinal);
        Assert.Equal(1, Regex.Count(await RulesAsync("MIDAS"), "FeeNoteSeparate"));
        Assert.Contains("Alisonnorris@wigansolicitors.com", await RulesAsync("MBH"), StringComparison.Ordinal);
        Assert.DoesNotContain("FeeNoteSeparate", await RulesAsync("LEX"), StringComparison.Ordinal);
        Assert.Equal("Inbox: Engineers", await NotesAsync("MBH"));

        await RawAsync(restate);

        Assert.Equal(first, await StoredAsync());
    }

    [Fact]
    public async Task ARecordChangedByHandIsLeftAsItIs()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        await using var scope = database.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<PegasusDbContext>();
        // A fee staff set, and a Principal staff turned off, are not the values the migration replaces.
        await context.Principals.Where(principal => principal.Code == "AX")
            .ExecuteUpdateAsync(setters => setters.SetProperty(principal => principal.DefaultFee, 175.00m));
        await context.Principals.Where(principal => principal.Code == "CHAUS")
            .ExecuteUpdateAsync(setters => setters.SetProperty(principal => principal.IsActive, false));
        var before = await context.Principals.AsNoTracking().Where(principal => principal.Code == "AX" || principal.Code == "CHAUS")
            .OrderBy(principal => principal.Code).Select(principal => new { principal.DefaultFee, principal.IsActive }).ToArrayAsync();

        await context.Database.ExecuteSqlRawAsync(
            AttributionAuditDirectory.RestateSql.Replace("{", "{{", StringComparison.Ordinal).Replace("}", "}}", StringComparison.Ordinal));

        Assert.Equal(
            before,
            await context.Principals.AsNoTracking().Where(principal => principal.Code == "AX" || principal.Code == "CHAUS")
                .OrderBy(principal => principal.Code).Select(principal => new { principal.DefaultFee, principal.IsActive }).ToArrayAsync());
    }
}
