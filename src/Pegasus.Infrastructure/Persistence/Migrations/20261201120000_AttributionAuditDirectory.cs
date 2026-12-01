using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Pegasus.Infrastructure.Persistence.Migrations;

/// <summary>
/// The Contact records follow the operator's rulings on the WhatsApp and Box
/// attribution audit (operator, 1 December 2026; R1367 to R1409): seven new
/// Principals and six reactivated ones with their settings; each Principal's
/// default fee from its own fee notes, 150.00 before VAT where they show none,
/// and 150.00 for a new Principal (the column default); Claim Sources for
/// Oakwood's recurring introducers, for Hastings Insurance and On Track, and
/// the firms CE's WhatsApp identifies, with the Principal links their
/// evidence proves; the contact details those firms' own groups and mail
/// give; and the report sending rules the remaining notes state, with those
/// notes' "Sending Report:" passages removed. Non-additive and forward only:
/// it renames, deactivates and rewrites stored rows. Every step matches by
/// role and name, by code or by the exact stored text, inserts only what is
/// absent, fills only an empty field and rewrites a fee or a rule only while
/// it holds the value it replaces, so a record already changed by hand is
/// left as it is.
/// </summary>
[DbContext(typeof(PegasusDbContext))]
[Migration("20261201120000_AttributionAuditDirectory")]
public partial class AttributionAuditDirectory : Migration
{
    /// <summary>The directory changes, held apart so a test can run them again over records it seeded.</summary>
    internal const string RestateSql =
        """
        -- R1367-R1409 (operator, 1 December 2026): the WhatsApp and Box attribution audit's directory changes.
        -- Every step matches by role and name, by code or by the exact stored text, and inserts only what is absent,
        -- fills only an empty field, and rewrites a fee or a rule only while it still holds the value it replaces.

        -- R1376: the repairer at 30 Brewery Street is Samore's (Samore Cars) and leaves BC.
        DELETE [l] FROM [dbo].[ContactPrincipalLinks] AS [l] INNER JOIN [dbo].[Principals] AS [p] ON [p].[Id] = [l].[PrincipalId] INNER JOIN [dbo].[Organizations] AS [o] ON [o].[Id] = [l].[OrganizationId] WHERE [p].[Code] = N'BC' AND [o].[Role] = N'repairer' AND [o].[NormalizedName] = N'30 BREWERY STREET';
        UPDATE [dbo].[Organizations] SET [Name] = N'Samore Cars' WHERE [Role] = N'repairer' AND [NormalizedName] = N'30 BREWERY STREET' AND NOT EXISTS (SELECT 1 FROM [dbo].[Organizations] AS [o] WHERE [o].[Role] = N'repairer' AND [o].[NormalizedName] = N'SAMORE CARS');
        UPDATE [o] SET [Name] = N'Parkhouse Assist' FROM [dbo].[Organizations] AS [o] INNER JOIN [dbo].[Principals] AS [p] ON [p].[OrganizationId] = [o].[Id] WHERE [p].[Code] = N'PHOUSE' AND [o].[Name] IN (N'Parkhouse', N'Parkhouse Bodyshop');

        -- R1401: Easy Claim keeps sundeep@easyclaim.net, and Easyclaim is inactive.
        UPDATE [dbo].[Organizations] SET [Active] = 0 WHERE [Role] = N'claim_source' AND [NormalizedName] = N'EASYCLAIM';

        -- R1367, R1370, R1371, R1376, R1381, R1385, R1397, R1404, R1405, R1406, R1409: new contacts, inserted where their role holds no contact of that name.
        DECLARE @newContacts TABLE ([Id] uniqueidentifier NOT NULL, [Role] nvarchar(40) NOT NULL, [Name] nvarchar(300) NOT NULL, [Email] nvarchar(320) NULL, [Telephone] nvarchar(50) NULL, [Address] nvarchar(1000) NULL, [Postcode] nvarchar(20) NULL);
        INSERT INTO @newContacts ([Id], [Role], [Name], [Email], [Telephone], [Address], [Postcode]) VALUES
            ('00000000-0000-4000-8000-00000000f01c', N'claim_source', N'Atlas Bodyshop', NULL, NULL, NULL, NULL),
            ('00000000-0000-4000-8000-00000000f01d', N'claim_source', N'Autowise Accident Managementspeciali', NULL, NULL, NULL, NULL),
            ('00000000-0000-4000-8000-00000000f01e', N'claim_source', N'Blackhill Recovery', NULL, N'+44 7548664863', NULL, NULL),
            ('00000000-0000-4000-8000-00000000f01f', N'claim_source', N'Bothwell Accident Repair Ltd', NULL, NULL, NULL, NULL),
            ('00000000-0000-4000-8000-00000000f020', N'claim_source', N'Box Couriers Ltd', NULL, NULL, NULL, NULL),
            ('00000000-0000-4000-8000-00000000f021', N'claim_source', N'Call Accident Repair Centre Ltd', NULL, NULL, NULL, NULL),
            ('00000000-0000-4000-8000-00000000f022', N'claim_source', N'Call Danny Claims Ltd', NULL, N'+44 7570919269', NULL, NULL),
            ('00000000-0000-4000-8000-00000000f023', N'claim_source', N'Cb Cars Clydebank', NULL, NULL, NULL, NULL),
            ('00000000-0000-4000-8000-00000000f024', N'claim_source', N'Cd Body Repair', NULL, NULL, NULL, NULL),
            ('00000000-0000-4000-8000-00000000f025', N'claim_source', N'CS Accident Repair Garage Ltd', NULL, NULL, NULL, NULL),
            ('00000000-0000-4000-8000-00000000f026', N'claim_source', N'Dial A Tow', NULL, N'+44 7713118055', NULL, NULL),
            ('00000000-0000-4000-8000-00000000f027', N'claim_source', N'Excel Car Hire', NULL, N'+44 7977884109', NULL, NULL),
            ('00000000-0000-4000-8000-00000000f028', N'claim_source', N'First Accident Assistance', NULL, N'+44 7967045347', NULL, NULL),
            ('00000000-0000-4000-8000-00000000f029', N'claim_source', N'FM Autos Limited', NULL, NULL, NULL, NULL),
            ('00000000-0000-4000-8000-00000000f02a', N'claim_source', N'Genesis Coachworks', NULL, NULL, NULL, NULL),
            ('00000000-0000-4000-8000-00000000f02b', N'claim_source', N'Hamilton Auto Services', NULL, NULL, NULL, NULL),
            ('00000000-0000-4000-8000-00000000f02c', N'claim_source', N'Harry''s Auto Replacements', NULL, N'+44 7779777886', NULL, NULL),
            ('00000000-0000-4000-8000-00000000f02d', N'claim_source', N'Hastings Insurance', NULL, NULL, NULL, NULL),
            ('00000000-0000-4000-8000-00000000f02e', N'claim_source', N'Hollandhurst Body Repairs', NULL, NULL, NULL, NULL),
            ('00000000-0000-4000-8000-00000000f02f', N'claim_source', N'HSI Solutions', NULL, N'+44 7873964863', NULL, NULL),
            ('00000000-0000-4000-8000-00000000f030', N'claim_source', N'Kelvin Smith Insurance Brokers', NULL, NULL, NULL, NULL),
            ('00000000-0000-4000-8000-00000000f031', N'claim_source', N'Leven Coachworks', NULL, NULL, NULL, NULL),
            ('00000000-0000-4000-8000-00000000f032', N'claim_source', N'LPB Car Repairs', NULL, NULL, NULL, NULL),
            ('00000000-0000-4000-8000-00000000f033', N'claim_source', N'M.a Bodyshop Ltd', NULL, NULL, NULL, NULL),
            ('00000000-0000-4000-8000-00000000f034', N'claim_source', N'M8 Recovery', NULL, NULL, NULL, NULL),
            ('00000000-0000-4000-8000-00000000f035', N'claim_source', N'Madd Recovery', NULL, N'+44 7468040776', NULL, NULL),
            ('00000000-0000-4000-8000-00000000f036', N'claim_source', N'Mtcr Logistics', NULL, N'+44 7736672811', NULL, NULL),
            ('00000000-0000-4000-8000-00000000f037', N'claim_source', N'Navigate Motors', NULL, N'+44 3301222837', NULL, NULL),
            ('00000000-0000-4000-8000-00000000f038', N'claim_source', N'On Track', NULL, NULL, NULL, NULL),
            ('00000000-0000-4000-8000-00000000f039', N'claim_source', N'Prestige And Performance', NULL, NULL, NULL, NULL),
            ('00000000-0000-4000-8000-00000000f03a', N'claim_source', N'Propaint', NULL, NULL, NULL, NULL),
            ('00000000-0000-4000-8000-00000000f03b', N'claim_source', N'R.t.a Recovery And Storage Ltd', NULL, N'+44 7724541096', NULL, NULL),
            ('00000000-0000-4000-8000-00000000f03c', N'claim_source', N'Rapid Claims Bureau', NULL, N'+44 7583115768', NULL, NULL),
            ('00000000-0000-4000-8000-00000000f03d', N'claim_source', N'Sarah Dean', NULL, N'07480 756291', NULL, NULL),
            ('00000000-0000-4000-8000-00000000f03e', N'claim_source', N'Scott Gibson Bodyshop Limited', NULL, NULL, NULL, NULL),
            ('00000000-0000-4000-8000-00000000f03f', N'claim_source', N'Scottish Accident', NULL, NULL, NULL, NULL),
            ('00000000-0000-4000-8000-00000000f040', N'claim_source', N'Stirlingshire Recovery', NULL, NULL, NULL, NULL),
            ('00000000-0000-4000-8000-00000000f041', N'claim_source', N'The Claims Team Limited', NULL, NULL, NULL, NULL),
            ('00000000-0000-4000-8000-00000000f042', N'claim_source', N'Touchups', NULL, NULL, NULL, NULL),
            ('00000000-0000-4000-8000-00000000f043', N'claim_source', N'Undent It', NULL, NULL, NULL, NULL),
            ('00000000-0000-4000-8000-00000000f044', N'repairer', N'Atlas Bodyshop', NULL, N'+44 7961222620', NULL, NULL),
            ('00000000-0000-4000-8000-00000000f045', N'repairer', N'Auto-Bodz', NULL, N'+44 7897041724', NULL, NULL),
            ('00000000-0000-4000-8000-00000000f046', N'repairer', N'Call Accident Repair Centre', NULL, N'+44 7873213675', NULL, NULL),
            ('00000000-0000-4000-8000-00000000f047', N'repairer', N'Chanlan', NULL, N'+44 7547192270', NULL, NULL),
            ('00000000-0000-4000-8000-00000000f048', N'repairer', N'EK Accident Repair Garage Ltd', NULL, N'07375648880', N'Unit 54, 52 Wilson Place, East Kilbride, Glasgow', N'G74 4QD'),
            ('00000000-0000-4000-8000-00000000f049', N'repairer', N'Fix It Fast', NULL, N'+44 7770522872', NULL, NULL),
            ('00000000-0000-4000-8000-00000000f04a', N'repairer', N'I Mac Body Repair', NULL, N'+44 7950174757', NULL, NULL),
            ('00000000-0000-4000-8000-00000000f04b', N'repairer', N'Myles Coachworks', NULL, N'+44 7855583583', NULL, NULL),
            ('00000000-0000-4000-8000-00000000f04c', N'repairer', N'Paint Tec', NULL, N'+44 7848880996', NULL, NULL),
            ('00000000-0000-4000-8000-00000000f04d', N'repairer', N'Phoenix Bodyshop', NULL, N'+44 7811885555', NULL, NULL),
            ('00000000-0000-4000-8000-00000000f04e', N'repairer', N'Scuff&DingKing', NULL, N'+44 7598395652', NULL, NULL),
            ('00000000-0000-4000-8000-00000000f04f', N'repairer', N'Smart Paint Crash Repair', NULL, N'+44 7799146020', NULL, NULL),
            ('00000000-0000-4000-8000-00000000f050', N'repairer', N'Vale Accident Repair Centre', NULL, N'+44 7989055970', NULL, NULL),
            ('00000000-0000-4000-8000-00000000f051', N'repairer', N'West Malling Coachworks', NULL, N'+44 7947768065', NULL, NULL);
        INSERT INTO [dbo].[Organizations] ([Active], [Address], [Email], [Id], [Name], [NotesOnEveryCase], [Postcode], [Role], [Telephone], [Version])
        SELECT 1, [n].[Address], [n].[Email], [n].[Id], [n].[Name], NULL, [n].[Postcode], [n].[Role], [n].[Telephone], 0
        FROM @newContacts AS [n]
        WHERE NOT EXISTS (SELECT 1 FROM [dbo].[Organizations] AS [o] WHERE ([o].[Role] = [n].[Role] AND [o].[NormalizedName] = UPPER(LTRIM(RTRIM([n].[Name])))) OR [o].[Id] = [n].[Id]);

        -- R1376, R1397, R1401: contact details from the firms' own WhatsApp groups and mail, into empty fields only.
        DECLARE @fills TABLE ([Role] nvarchar(40) NOT NULL, [Name] nvarchar(300) NOT NULL, [Column] nvarchar(20) NOT NULL, [Value] nvarchar(1000) NOT NULL);
        INSERT INTO @fills ([Role], [Name], [Column], [Value]) VALUES
            (N'claim_source', N'Samore Rentals', N'Telephone', N'+44 7462 136036'),
            (N'claim_source', N'Samore Rentals', N'Address', N'30 Brewery Street, Aston, Birmingham'),
            (N'claim_source', N'Samore Rentals', N'Postcode', N'B6 4JB'),
            (N'claim_source', N'Easy Claim', N'Email', N'sundeep@easyclaim.net'),
            (N'claim_source', N'A76 Recovery Ltd', N'Telephone', N'07796634799'),
            (N'claim_source', N'C.A.R.S Collision Accident Recovery Service Ltd', N'Telephone', N'07547776371'),
            (N'claim_source', N'CarClaims', N'Email', N'info@carclaims.co.uk'),
            (N'claim_source', N'Claim Specialists', N'Telephone', N'07984582482'),
            (N'claim_source', N'Ecs Accident Repair Ltd', N'Telephone', N'07912937698'),
            (N'claim_source', N'Expert Claims', N'Telephone', N'07595531859'),
            (N'claim_source', N'J P Auto Repairs Clydebank Ltd', N'Telephone', N'07854691590'),
            (N'claim_source', N'O''malley Recovery', N'Telephone', N'07734080743'),
            (N'claim_source', N'Six Ways Marketing Ltd', N'Telephone', N'07534479566'),
            (N'claim_source', N'SMC', N'Telephone', N'07970936929'),
            (N'claim_source', N'The Coachworks', N'Telephone', N'07305676762'),
            (N'repairer', N'A2Z Bodyshop Ltd', N'Telephone', N'07882256070'),
            (N'repairer', N'Agmors Coachworks Ltd', N'Telephone', N'07584567252'),
            (N'repairer', N'Agmors Coachworks Ltd', N'Email', N'martinwilson@agmors.co.uk'),
            (N'repairer', N'Autowise Accident Management Specialists', N'Telephone', N'07503541597'),
            (N'repairer', N'Box Autos', N'Telephone', N'07450955591'),
            (N'repairer', N'Brasenose Garage', N'Telephone', N'07454016541'),
            (N'repairer', N'Cross Hands Motors', N'Telephone', N'07776055965'),
            (N'repairer', N'Dent Centre Glasgow', N'Telephone', N'07817439244'),
            (N'repairer', N'Dentzap', N'Telephone', N'07473844274'),
            (N'repairer', N'Dentzap', N'Email', N'stephen@dentzap.co.uk'),
            (N'repairer', N'Dunedin Autos T/As D A Body Shop', N'Telephone', N'07977015222'),
            (N'repairer', N'Frank Sime Repairs', N'Telephone', N'07930148185'),
            (N'repairer', N'Genesis Coachworks', N'Telephone', N'07427463533'),
            (N'repairer', N'iRevolution Repair Network', N'Email', N'repairs@irevolutionrepairnetwork.co.uk'),
            (N'repairer', N'Parkhead Vehicle Repair Centre', N'Telephone', N'07925438917'),
            (N'repairer', N'Pristine Bodyshop LTD', N'Telephone', N'07375727826'),
            (N'repairer', N'Protouch Automotive', N'Email', N'brad@protouchautomotive.co.uk'),
            (N'repairer', N'RS Coachworks', N'Telephone', N'07766142023'),
            (N'repairer', N'Stirling Bodyshop', N'Telephone', N'07723311096'),
            (N'repairer', N'The Underground Garage', N'Telephone', N'07508552552'),
            (N'repairer', N'Thomas Ash & Sons', N'Telephone', N'07391514535'),
            (N'repairer', N'Touch Ups', N'Telephone', N'07922632329'),
            (N'repairer', N'Touch Ups', N'Email', N'invoicing@touchupsglasgow.co.uk');
        UPDATE [o] SET [Email] = [f].[Value] FROM [dbo].[Organizations] AS [o] INNER JOIN @fills AS [f] ON [f].[Role] = [o].[Role] AND UPPER(LTRIM(RTRIM([f].[Name]))) = [o].[NormalizedName] AND [f].[Column] = N'Email' WHERE NULLIF(LTRIM(RTRIM([o].[Email])), N'') IS NULL;
        UPDATE [o] SET [Telephone] = [f].[Value] FROM [dbo].[Organizations] AS [o] INNER JOIN @fills AS [f] ON [f].[Role] = [o].[Role] AND UPPER(LTRIM(RTRIM([f].[Name]))) = [o].[NormalizedName] AND [f].[Column] = N'Telephone' WHERE NULLIF(LTRIM(RTRIM([o].[Telephone])), N'') IS NULL;
        UPDATE [o] SET [Address] = [f].[Value] FROM [dbo].[Organizations] AS [o] INNER JOIN @fills AS [f] ON [f].[Role] = [o].[Role] AND UPPER(LTRIM(RTRIM([f].[Name]))) = [o].[NormalizedName] AND [f].[Column] = N'Address' WHERE NULLIF(LTRIM(RTRIM([o].[Address])), N'') IS NULL;
        UPDATE [o] SET [Postcode] = [f].[Value] FROM [dbo].[Organizations] AS [o] INNER JOIN @fills AS [f] ON [f].[Role] = [o].[Role] AND UPPER(LTRIM(RTRIM([f].[Name]))) = [o].[NormalizedName] AND [f].[Column] = N'Postcode' WHERE NULLIF(LTRIM(RTRIM([o].[Postcode])), N'') IS NULL;

        -- R1374, R1380, R1383, R1389, R1393-R1396, R1403: the new Principals, each with its own sequence lineage and no notes.
        IF NOT EXISTS (SELECT 1 FROM [dbo].[Principals] WHERE [Code] = N'CHAUS') AND NOT EXISTS (SELECT 1 FROM [dbo].[Organizations] WHERE [Role] = N'principal' AND [NormalizedName] = N'COLLISION HAUS')
        BEGIN
            INSERT INTO [dbo].[Organizations] ([Active], [Address], [Email], [Id], [Name], [NotesOnEveryCase], [Postcode], [Role], [Telephone], [Version]) VALUES (1, N'110 Marsh Road, Luton', N'admin@collisionhaus.com', '00000000-0000-4000-8000-00000000d039', N'Collision Haus', NULL, N'LU3 2NL', N'principal', N'01582 325608', 0);
            INSERT INTO [dbo].[PrincipalSequenceLineages] ([CreatedAtUtc], [Id]) VALUES ('2026-12-01T12:00:00+00:00', '00000000-0000-4000-8000-00000000e039');
            INSERT INTO [dbo].[Principals] ([AuditWorkflow], [Code], [DefaultFee], [DefaultInspectionAddress], [DefaultInspectionLocationLabel], [DefaultInspectionPostcode], [DefaultInspectionSourceKind], [Id], [InspectionMode], [InvoicePaymentTerms], [InvoiceVatNumber], [IsActive], [OrganizationId], [PredecessorId], [PrincipalInvoice], [ReferenceScheme], [ReportSendingRulesJson], [SequenceLineageId], [SuccessorId], [Version]) VALUES (N'original_engineer_report', N'CHAUS', 150.00, N'110 Marsh Road, Luton', NULL, N'LU3 2NL', N'manual', '00000000-0000-4000-8000-00000000c039', N'physical_address', NULL, NULL, 1, '00000000-0000-4000-8000-00000000d039', NULL, N'none', N'principal_sequence', N'{"everyCase":[{"kind":"ReplyAll"},{"kind":"Hold","text":"WhatsApp the report to Midas to check before it is sent."},{"kind":"Attach","file":"FeeNoteSeparate"}],"rules":[]}', '00000000-0000-4000-8000-00000000e039', NULL, 0);
        END
        IF NOT EXISTS (SELECT 1 FROM [dbo].[Principals] WHERE [Code] = N'MCADE') AND NOT EXISTS (SELECT 1 FROM [dbo].[Organizations] WHERE [Role] = N'principal' AND [NormalizedName] = N'MOTORCADE COLLISION ASSIST')
        BEGIN
            INSERT INTO [dbo].[Organizations] ([Active], [Address], [Email], [Id], [Name], [NotesOnEveryCase], [Postcode], [Role], [Telephone], [Version]) VALUES (1, N'Suite C8, Basepoint Luton, Great Marlings, Butterfield, Luton', N'info@motorcadeassist.com', '00000000-0000-4000-8000-00000000d03a', N'Motorcade Collision Assist', NULL, N'LU2 8DL', N'principal', N'01582 321888', 0);
            INSERT INTO [dbo].[PrincipalSequenceLineages] ([CreatedAtUtc], [Id]) VALUES ('2026-12-01T12:00:00+00:00', '00000000-0000-4000-8000-00000000e03a');
            INSERT INTO [dbo].[Principals] ([AuditWorkflow], [Code], [DefaultFee], [DefaultInspectionAddress], [DefaultInspectionLocationLabel], [DefaultInspectionPostcode], [DefaultInspectionSourceKind], [Id], [InspectionMode], [InvoicePaymentTerms], [InvoiceVatNumber], [IsActive], [OrganizationId], [PredecessorId], [PrincipalInvoice], [ReferenceScheme], [ReportSendingRulesJson], [SequenceLineageId], [SuccessorId], [Version]) VALUES (N'original_engineer_report', N'MCADE', 150.00, N'110 Marsh Road, Luton', NULL, N'LU3 2NL', N'manual', '00000000-0000-4000-8000-00000000c03a', N'physical_address', NULL, NULL, 1, '00000000-0000-4000-8000-00000000d03a', NULL, N'none', N'principal_sequence', N'{"everyCase":[{"kind":"ReplyAll"},{"kind":"Hold","text":"WhatsApp the report to Midas to check before it is sent."},{"kind":"Attach","file":"FeeNoteSeparate"}],"rules":[]}', '00000000-0000-4000-8000-00000000e03a', NULL, 0);
        END
        IF NOT EXISTS (SELECT 1 FROM [dbo].[Principals] WHERE [Code] = N'PW') AND NOT EXISTS (SELECT 1 FROM [dbo].[Organizations] WHERE [Role] = N'principal' AND [NormalizedName] = N'PORTER WOOD LAW')
        BEGIN
            INSERT INTO [dbo].[Organizations] ([Active], [Address], [Email], [Id], [Name], [NotesOnEveryCase], [Postcode], [Role], [Telephone], [Version]) VALUES (1, N'Office 6, Reception Building, Chorley Business & Technology Centre, Euxton Lane, Euxton, Chorley', N'cwood@porterwoodlaw.co.uk', '00000000-0000-4000-8000-00000000d03b', N'Porter Wood Law', NULL, N'PR7 6TE', N'principal', N'01772 203303', 0);
            INSERT INTO [dbo].[PrincipalSequenceLineages] ([CreatedAtUtc], [Id]) VALUES ('2026-12-01T12:00:00+00:00', '00000000-0000-4000-8000-00000000e03b');
            INSERT INTO [dbo].[Principals] ([AuditWorkflow], [Code], [DefaultFee], [DefaultInspectionAddress], [DefaultInspectionLocationLabel], [DefaultInspectionPostcode], [DefaultInspectionSourceKind], [Id], [InspectionMode], [InvoicePaymentTerms], [InvoiceVatNumber], [IsActive], [OrganizationId], [PredecessorId], [PrincipalInvoice], [ReferenceScheme], [ReportSendingRulesJson], [SequenceLineageId], [SuccessorId], [Version]) VALUES (N'original_engineer_report', N'PW', 180.00, NULL, NULL, NULL, NULL, '00000000-0000-4000-8000-00000000c03b', N'image_based_assessment', NULL, NULL, 1, '00000000-0000-4000-8000-00000000d03b', NULL, N'none', N'principal_sequence', N'{"everyCase":[{"kind":"ReplyAll"},{"kind":"Attach","file":"FeeNoteSeparate"}],"rules":[]}', '00000000-0000-4000-8000-00000000e03b', NULL, 0);
        END
        IF NOT EXISTS (SELECT 1 FROM [dbo].[Principals] WHERE [Code] = N'NORTHONE') AND NOT EXISTS (SELECT 1 FROM [dbo].[Organizations] WHERE [Role] = N'principal' AND [NormalizedName] = N'NORTHONE SOLICITORS')
        BEGIN
            INSERT INTO [dbo].[Organizations] ([Active], [Address], [Email], [Id], [Name], [NotesOnEveryCase], [Postcode], [Role], [Telephone], [Version]) VALUES (1, N'Roopyal Chambers, 240-242 Roundhay Road, Leeds', N'ali@northonesolicitors.co.uk', '00000000-0000-4000-8000-00000000d03c', N'Northone Solicitors', NULL, N'LS8 5AA', N'principal', N'0113 249 8478', 0);
            INSERT INTO [dbo].[PrincipalSequenceLineages] ([CreatedAtUtc], [Id]) VALUES ('2026-12-01T12:00:00+00:00', '00000000-0000-4000-8000-00000000e03c');
            INSERT INTO [dbo].[Principals] ([AuditWorkflow], [Code], [DefaultFee], [DefaultInspectionAddress], [DefaultInspectionLocationLabel], [DefaultInspectionPostcode], [DefaultInspectionSourceKind], [Id], [InspectionMode], [InvoicePaymentTerms], [InvoiceVatNumber], [IsActive], [OrganizationId], [PredecessorId], [PrincipalInvoice], [ReferenceScheme], [ReportSendingRulesJson], [SequenceLineageId], [SuccessorId], [Version]) VALUES (N'original_engineer_report', N'NORTHONE', 200.00, NULL, NULL, NULL, NULL, '00000000-0000-4000-8000-00000000c03c', N'image_based_assessment', NULL, NULL, 1, '00000000-0000-4000-8000-00000000d03c', NULL, N'none', N'principal_sequence', N'{"everyCase":[{"kind":"ReplyAll"},{"kind":"Attach","file":"FeeNoteSeparate"}],"rules":[]}', '00000000-0000-4000-8000-00000000e03c', NULL, 0);
        END
        IF NOT EXISTS (SELECT 1 FROM [dbo].[Principals] WHERE [Code] = N'GILDEAS') AND NOT EXISTS (SELECT 1 FROM [dbo].[Organizations] WHERE [Role] = N'principal' AND [NormalizedName] = N'GILDEAS SOLICITORS')
        BEGIN
            INSERT INTO [dbo].[Organizations] ([Active], [Address], [Email], [Id], [Name], [NotesOnEveryCase], [Postcode], [Role], [Telephone], [Version]) VALUES (1, N'30 Melville Street, Edinburgh', N'ycrichton@gildeas.net', '00000000-0000-4000-8000-00000000d03d', N'Gildeas Solicitors', NULL, N'EH3 7HA', N'principal', N'0141 331 6071', 0);
            INSERT INTO [dbo].[PrincipalSequenceLineages] ([CreatedAtUtc], [Id]) VALUES ('2026-12-01T12:00:00+00:00', '00000000-0000-4000-8000-00000000e03d');
            INSERT INTO [dbo].[Principals] ([AuditWorkflow], [Code], [DefaultFee], [DefaultInspectionAddress], [DefaultInspectionLocationLabel], [DefaultInspectionPostcode], [DefaultInspectionSourceKind], [Id], [InspectionMode], [InvoicePaymentTerms], [InvoiceVatNumber], [IsActive], [OrganizationId], [PredecessorId], [PrincipalInvoice], [ReferenceScheme], [ReportSendingRulesJson], [SequenceLineageId], [SuccessorId], [Version]) VALUES (N'original_engineer_report', N'GILDEAS', 150.00, NULL, NULL, NULL, NULL, '00000000-0000-4000-8000-00000000c03d', N'physical_address', NULL, NULL, 1, '00000000-0000-4000-8000-00000000d03d', NULL, N'none', N'principal_sequence', N'{"everyCase":[{"kind":"ReplyAll"},{"kind":"Attach","file":"FeeNoteSeparate"}],"rules":[]}', '00000000-0000-4000-8000-00000000e03d', NULL, 0);
        END
        IF NOT EXISTS (SELECT 1 FROM [dbo].[Principals] WHERE [Code] = N'DMC') AND NOT EXISTS (SELECT 1 FROM [dbo].[Organizations] WHERE [Role] = N'principal' AND [NormalizedName] = N'DIRECT MOTOR CLAIMS')
        BEGIN
            INSERT INTO [dbo].[Organizations] ([Active], [Address], [Email], [Id], [Name], [NotesOnEveryCase], [Postcode], [Role], [Telephone], [Version]) VALUES (1, NULL, N'info@directmotorclaims.co.uk', '00000000-0000-4000-8000-00000000d03e', N'Direct Motor Claims', NULL, NULL, N'principal', N'07780 005926', 0);
            INSERT INTO [dbo].[PrincipalSequenceLineages] ([CreatedAtUtc], [Id]) VALUES ('2026-12-01T12:00:00+00:00', '00000000-0000-4000-8000-00000000e03e');
            INSERT INTO [dbo].[Principals] ([AuditWorkflow], [Code], [DefaultFee], [DefaultInspectionAddress], [DefaultInspectionLocationLabel], [DefaultInspectionPostcode], [DefaultInspectionSourceKind], [Id], [InspectionMode], [InvoicePaymentTerms], [InvoiceVatNumber], [IsActive], [OrganizationId], [PredecessorId], [PrincipalInvoice], [ReferenceScheme], [ReportSendingRulesJson], [SequenceLineageId], [SuccessorId], [Version]) VALUES (N'original_engineer_report', N'DMC', 150.00, NULL, NULL, NULL, NULL, '00000000-0000-4000-8000-00000000c03e', N'image_based_assessment', NULL, NULL, 1, '00000000-0000-4000-8000-00000000d03e', NULL, N'none', N'principal_sequence', N'{"everyCase":[{"kind":"ReplyAll"},{"kind":"Attach","file":"FeeNoteSeparate"},{"kind":"Task","text":"Send the report by WhatsApp."}],"rules":[]}', '00000000-0000-4000-8000-00000000e03e', NULL, 0);
        END
        IF NOT EXISTS (SELECT 1 FROM [dbo].[Principals] WHERE [Code] = N'HALO') AND NOT EXISTS (SELECT 1 FROM [dbo].[Organizations] WHERE [Role] = N'principal' AND [NormalizedName] = N'HALO ASSIST')
        BEGIN
            INSERT INTO [dbo].[Organizations] ([Active], [Address], [Email], [Id], [Name], [NotesOnEveryCase], [Postcode], [Role], [Telephone], [Version]) VALUES (1, NULL, N'david.williams@haloassist.co.uk', '00000000-0000-4000-8000-00000000d03f', N'Halo Assist', NULL, NULL, N'principal', N'07775 865295', 0);
            INSERT INTO [dbo].[PrincipalSequenceLineages] ([CreatedAtUtc], [Id]) VALUES ('2026-12-01T12:00:00+00:00', '00000000-0000-4000-8000-00000000e03f');
            INSERT INTO [dbo].[Principals] ([AuditWorkflow], [Code], [DefaultFee], [DefaultInspectionAddress], [DefaultInspectionLocationLabel], [DefaultInspectionPostcode], [DefaultInspectionSourceKind], [Id], [InspectionMode], [InvoicePaymentTerms], [InvoiceVatNumber], [IsActive], [OrganizationId], [PredecessorId], [PrincipalInvoice], [ReferenceScheme], [ReportSendingRulesJson], [SequenceLineageId], [SuccessorId], [Version]) VALUES (N'original_engineer_report', N'HALO', 150.00, NULL, NULL, NULL, NULL, '00000000-0000-4000-8000-00000000c03f', N'image_based_assessment', NULL, NULL, 1, '00000000-0000-4000-8000-00000000d03f', NULL, N'none', N'principal_sequence', N'{"everyCase":[{"kind":"ReplyAll"},{"kind":"Attach","file":"FeeNoteSeparate"}],"rules":[]}', '00000000-0000-4000-8000-00000000e03f', NULL, 0);
        END

        -- R1373: the Principals still instructing CE are active.
        UPDATE [o] SET [Active] = 1 FROM [dbo].[Organizations] AS [o] INNER JOIN [dbo].[Principals] AS [p] ON [p].[OrganizationId] = [o].[Id] WHERE [p].[Code] IN (N'PARKERS', N'RC', N'CAN', N'HVL', N'AA', N'WATERMANS');
        UPDATE [dbo].[Principals] SET [IsActive] = 1 WHERE [Code] IN (N'PARKERS', N'RC', N'CAN', N'HVL', N'AA', N'WATERMANS');

        -- R1373, R1388, R1391: inspection settings, where a Principal still has the seeded physical address and no default location.
        UPDATE [dbo].[Principals] SET [InspectionMode] = N'physical_address', [DefaultInspectionLocationLabel] = N'Star Motors', [DefaultInspectionAddress] = N'Big Yellow Self Storage, 400 Wick Lane, Bow, London', [DefaultInspectionPostcode] = N'E13 2JG', [DefaultInspectionSourceKind] = N'manual', [DefaultInspectionSourceRecordId] = NULL, [DefaultInspectionSourceVersion] = NULL WHERE [Code] = N'PARKERS' AND [InspectionMode] = N'physical_address' AND [DefaultInspectionAddress] IS NULL;
        UPDATE [dbo].[Principals] SET [InspectionMode] = N'physical_address', [DefaultInspectionLocationLabel] = N'Assisted Auto Repairs', [DefaultInspectionAddress] = N'Unit 10 Wheatland Business Park, Wheatland Lane, Wallasey', [DefaultInspectionPostcode] = N'CH44 7ER', [DefaultInspectionSourceKind] = N'manual', [DefaultInspectionSourceRecordId] = NULL, [DefaultInspectionSourceVersion] = NULL WHERE [Code] = N'HVL' AND [InspectionMode] = N'physical_address' AND [DefaultInspectionAddress] IS NULL;
        UPDATE [dbo].[Principals] SET [InspectionMode] = N'image_based_assessment', [DefaultInspectionLocationLabel] = NULL, [DefaultInspectionAddress] = NULL, [DefaultInspectionPostcode] = NULL, [DefaultInspectionSourceKind] = NULL, [DefaultInspectionSourceRecordId] = NULL, [DefaultInspectionSourceVersion] = NULL WHERE [Code] = N'CAN' AND [InspectionMode] = N'physical_address' AND [DefaultInspectionAddress] IS NULL;
        UPDATE [dbo].[Principals] SET [InspectionMode] = N'image_based_assessment', [DefaultInspectionLocationLabel] = NULL, [DefaultInspectionAddress] = NULL, [DefaultInspectionPostcode] = NULL, [DefaultInspectionSourceKind] = NULL, [DefaultInspectionSourceRecordId] = NULL, [DefaultInspectionSourceVersion] = NULL WHERE [Code] = N'AA' AND [InspectionMode] = N'physical_address' AND [DefaultInspectionAddress] IS NULL;

        -- R1369, R1373, R1386, R1388: the activated Principals' and FRZ's details, into empty fields (CAN's telephone held "1").
        UPDATE [o] SET [Telephone] = N'0141 473 2164' FROM [dbo].[Organizations] AS [o] INNER JOIN [dbo].[Principals] AS [p] ON [p].[OrganizationId] = [o].[Id] WHERE [p].[Code] = N'CAN' AND (NULLIF(LTRIM(RTRIM([o].[Telephone])), N'') IS NULL OR [o].[Telephone] = N'1');
        UPDATE [o] SET [Email] = N'jackson@havardlaw.co.uk' FROM [dbo].[Organizations] AS [o] INNER JOIN [dbo].[Principals] AS [p] ON [p].[OrganizationId] = [o].[Id] WHERE [p].[Code] = N'HVL' AND (NULLIF(LTRIM(RTRIM([o].[Email])), N'') IS NULL);
        UPDATE [o] SET [Telephone] = N'0151 556 1234' FROM [dbo].[Organizations] AS [o] INNER JOIN [dbo].[Principals] AS [p] ON [p].[OrganizationId] = [o].[Id] WHERE [p].[Code] = N'HVL' AND (NULLIF(LTRIM(RTRIM([o].[Telephone])), N'') IS NULL);
        UPDATE [o] SET [Email] = N'Harry.Hudson@TheAA.com' FROM [dbo].[Organizations] AS [o] INNER JOIN [dbo].[Principals] AS [p] ON [p].[OrganizationId] = [o].[Id] WHERE [p].[Code] = N'AA' AND (NULLIF(LTRIM(RTRIM([o].[Email])), N'') IS NULL);
        UPDATE [o] SET [Telephone] = N'0330 053 0337' FROM [dbo].[Organizations] AS [o] INNER JOIN [dbo].[Principals] AS [p] ON [p].[OrganizationId] = [o].[Id] WHERE [p].[Code] = N'AA' AND (NULLIF(LTRIM(RTRIM([o].[Telephone])), N'') IS NULL);
        UPDATE [o] SET [Email] = N'KateMurray@watermans.co.uk' FROM [dbo].[Organizations] AS [o] INNER JOIN [dbo].[Principals] AS [p] ON [p].[OrganizationId] = [o].[Id] WHERE [p].[Code] = N'WATERMANS' AND (NULLIF(LTRIM(RTRIM([o].[Email])), N'') IS NULL);
        UPDATE [o] SET [Telephone] = N'0131 555 7055' FROM [dbo].[Organizations] AS [o] INNER JOIN [dbo].[Principals] AS [p] ON [p].[OrganizationId] = [o].[Id] WHERE [p].[Code] = N'WATERMANS' AND (NULLIF(LTRIM(RTRIM([o].[Telephone])), N'') IS NULL);
        UPDATE [o] SET [Email] = N'ontrack789@gmail.com' FROM [dbo].[Organizations] AS [o] INNER JOIN [dbo].[Principals] AS [p] ON [p].[OrganizationId] = [o].[Id] WHERE [p].[Code] = N'FRZ' AND (NULLIF(LTRIM(RTRIM([o].[Email])), N'') IS NULL);

        -- R1379, R1383, R1407: each Principal's default fee is the agreed fee its own fee notes show, before VAT, and 150.00
        -- where they show none; only a fee still at the seeded 180.00 changes.
        UPDATE [dbo].[Principals] SET [DefaultFee] = 100.00 WHERE [DefaultFee] = 180.00 AND [Code] IN (N'ALS', N'AX');
        UPDATE [dbo].[Principals] SET [DefaultFee] = 125.00 WHERE [DefaultFee] = 180.00 AND [Code] IN (N'ROZZII');
        UPDATE [dbo].[Principals] SET [DefaultFee] = 150.00 WHERE [DefaultFee] = 180.00 AND [Code] IN (N'AA', N'ACSP', N'ALIS', N'ALISON', N'ALL', N'ARIANA', N'AS', N'ASLS', N'BAKER', N'CAN', N'CASTLE', N'CS', N'FA', N'FRZ', N'FW', N'GG', N'HTU', N'HVL', N'JMV', N'KERR', N'KMR', N'LEX', N'LPS', N'MATT', N'MBH', N'MIDAS', N'MOTORX', N'NATIONAL', N'PARKERS', N'PCH', N'PHOUSE', N'PRIVATE', N'R1AM', N'RELAY', N'RL', N'SBL', N'SIX', N'SS', N'STALLION', N'SWADE', N'TDP', N'TEST', N'THECARHIRE', N'TP', N'ULA', N'WALKER', N'WATERMANS', N'WIL', N'ZEN');
        UPDATE [dbo].[Principals] SET [DefaultFee] = 200.00 WHERE [DefaultFee] = 180.00 AND [Code] IN (N'TA');
        UPDATE [dbo].[Principals] SET [DefaultFee] = 80.00 WHERE [DefaultFee] = 180.00 AND [Code] IN (N'CW');

        -- R1367, R1370, R1376, R1381, R1397, R1404-R1406, R1408, R1409: Principal links, added where absent.
        DECLARE @links TABLE ([Code] nvarchar(20) NOT NULL, [Role] nvarchar(40) NOT NULL, [Name] nvarchar(300) NOT NULL);
        INSERT INTO @links ([Code], [Role], [Name]) VALUES
            (N'BC', N'claim_source', N'Rapid Rental Solutions'),
            (N'ALS', N'claim_source', N'A To Z Scotland Limited'),
            (N'SWAN', N'claim_source', N'Accident Specialists'),
            (N'AX', N'claim_source', N'Assured Accident Repairs Centre Ltd'),
            (N'OAK', N'claim_source', N'Auto Claims Assist Ltd'),
            (N'AX', N'claim_source', N'C.A.R.S Collision Accident Recovery Service Ltd'),
            (N'OAK', N'claim_source', N'Easdons'),
            (N'ALS', N'claim_source', N'Ecs Accident Repair Ltd'),
            (N'AX', N'claim_source', N'Glasgow Smart Repair'),
            (N'ALS', N'claim_source', N'Glasgow Smart Repair'),
            (N'QDOS', N'claim_source', N'Premier 1 Accident Repair Centre'),
            (N'KERR', N'claim_source', N'Premier 1 Accident Repair Centre'),
            (N'BLACK', N'claim_source', N'Six Ways Marketing Ltd'),
            (N'PARKERS', N'claim_source', N'Six Ways Marketing Ltd'),
            (N'SS', N'claim_source', N'Swinton'),
            (N'AX', N'claim_source', N'The Coachworks'),
            (N'AX', N'claim_source', N'Tradeston Performance'),
            (N'ALS', N'claim_source', N'Tradeston Performance'),
            (N'PCH', N'repairer', N'A R T Vehicle Solutions'),
            (N'AX', N'repairer', N'A2Z Bodyshop Ltd'),
            (N'PCH', N'repairer', N'Accident Repair Hub'),
            (N'QDOS', N'repairer', N'Accident Repair Hub'),
            (N'PCH', N'repairer', N'Accident Repair Hub - Brighton'),
            (N'QDOS', N'repairer', N'Accident Repair Hub - Brighton'),
            (N'AX', N'repairer', N'Agmors Coachworks Ltd'),
            (N'AX', N'repairer', N'Allan Murdoch Auto Body Repairs'),
            (N'SBL', N'repairer', N'Arc Fleet Services'),
            (N'PCH', N'repairer', N'Atkinsons Body Repair'),
            (N'PCH', N'repairer', N'Autocosse Autobody'),
            (N'QDOS', N'repairer', N'Autocosse Autobody'),
            (N'PCH', N'repairer', N'Autocraft Telford'),
            (N'PCH', N'repairer', N'Autohaus Werkshoppe Ltd'),
            (N'PCH', N'repairer', N'Automative Coachworks Ltd'),
            (N'QDOS', N'repairer', N'AUTOPRO'),
            (N'OAK', N'repairer', N'Autowise Accident Management Specialists'),
            (N'PCH', N'repairer', N'Autoworks Bodyshop Ltd'),
            (N'OAK', N'repairer', N'Balmoral Auto Repairs'),
            (N'QDOS', N'repairer', N'Balmoral Auto Repairs'),
            (N'QDOS', N'repairer', N'BN1 Body Repairs'),
            (N'AX', N'repairer', N'Bothwell ARC'),
            (N'SBL', N'repairer', N'Bothwell ARC'),
            (N'AX', N'repairer', N'Box Autos'),
            (N'OAK', N'repairer', N'Box Autos'),
            (N'SBL', N'repairer', N'Box Autos'),
            (N'ALS', N'repairer', N'Calder Coach Crafts Bodyshop'),
            (N'AX', N'repairer', N'Cb Cars Clydebank'),
            (N'OAK', N'repairer', N'CD Body Repairs'),
            (N'ALS', N'repairer', N'CD Body Repairs'),
            (N'PCH', N'repairer', N'Ceejay Autoworx'),
            (N'QDOS', N'repairer', N'Ceejay Autoworx'),
            (N'PCH', N'repairer', N'Chaplane Accident Repair Centre'),
            (N'PCH', N'repairer', N'Citygate Group Bodyshops'),
            (N'OAK', N'repairer', N'Clydeside ARC'),
            (N'ALS', N'repairer', N'Clydeside ARC'),
            (N'QDOS', N'repairer', N'Clydeside ARC'),
            (N'SBL', N'repairer', N'Clydeside ARC'),
            (N'PCH', N'repairer', N'Cosmetic Repair Solutions (Chesterfield)'),
            (N'PCH', N'repairer', N'Cougar Accident Repair Centre Limited'),
            (N'PCH', N'repairer', N'CRS Accident Repair Centre'),
            (N'QDOS', N'repairer', N'CRS Accident Repair Centre'),
            (N'ALS', N'repairer', N'CS Auto Repair'),
            (N'PCH', N'repairer', N'D Walton'),
            (N'QDOS', N'repairer', N'D Walton'),
            (N'PCH', N'repairer', N'Daniel Repairs Services Ltd'),
            (N'PCH', N'repairer', N'Delete-A-Dent'),
            (N'AX', N'repairer', N'Dent Centre Glasgow'),
            (N'PCH', N'repairer', N'Dentec Hillington Limited'),
            (N'PCH', N'repairer', N'Dentmagic Southwest Ltd'),
            (N'QDOS', N'repairer', N'Dentzap'),
            (N'PCH', N'repairer', N'Diamond cut refinishing solutions ltd'),
            (N'QDOS', N'repairer', N'Diamond cut refinishing solutions ltd'),
            (N'PCH', N'repairer', N'Drivven'),
            (N'QDOS', N'repairer', N'Dunedin Autos T/As D A Body Shop'),
            (N'PCH', N'repairer', N'EJ Bowman Limited'),
            (N'PCH', N'repairer', N'Elite Motor Solutions'),
            (N'QDOS', N'repairer', N'Elite Motor Solutions'),
            (N'PCH', N'repairer', N'Essex Emergency Services Ltd'),
            (N'PCH', N'repairer', N'Ethnic Engine Ltd'),
            (N'OAK', N'repairer', N'Fastlane Mercedes-Benz Heathrow'),
            (N'KERR', N'repairer', N'Fife Auto Tech'),
            (N'PCH', N'repairer', N'Fix Auto Sittingbourne'),
            (N'PCH', N'repairer', N'Fleetline Coachworks Ltd'),
            (N'AX', N'repairer', N'Frank Sime Repairs'),
            (N'OAK', N'repairer', N'Frank Sime Repairs'),
            (N'AX', N'repairer', N'G M Bodyshop'),
            (N'SBL', N'repairer', N'Gd Paintwork Ltd'),
            (N'PCH', N'repairer', N'Gd Paintwork Ltd'),
            (N'QDOS', N'repairer', N'General Auto Care'),
            (N'PCH', N'repairer', N'General Auto Care'),
            (N'AX', N'repairer', N'Genesis Coachworks'),
            (N'ALS', N'repairer', N'Genesis Coachworks'),
            (N'ALS', N'repairer', N'Gibbys Spraying Services'),
            (N'PCH', N'repairer', N'Gillibrand Accident Repair Centre'),
            (N'QDOS', N'repairer', N'Gillibrand Accident Repair Centre'),
            (N'ALS', N'repairer', N'Glasgow Smart Repair'),
            (N'SBL', N'repairer', N'Glasgow Smart Repair'),
            (N'PCH', N'repairer', N'Harwoods ARC Five Oaks'),
            (N'PCH', N'repairer', N'Harwoods Southampton Accident Repair Cen'),
            (N'KERR', N'repairer', N'Hatties Auto Body Repairs'),
            (N'PCH', N'repairer', N'Haverhill Steer'),
            (N'AX', N'repairer', N'Hollandhurst Body Repair Ltd'),
            (N'PCH', N'repairer', N'iM Accident Repair Centre'),
            (N'PCH', N'repairer', N'Impact Accident Repairs'),
            (N'PCH', N'repairer', N'Individual Specialist Cars'),
            (N'FW', N'repairer', N'Individual Specialist Cars'),
            (N'QDOS', N'repairer', N'Ingram Accident Repair Centre'),
            (N'AX', N'repairer', N'J Mullen Specialist Coachworks'),
            (N'QDOS', N'repairer', N'Jackson Accident Repair Centre'),
            (N'PCH', N'repairer', N'James Alpe Ltd'),
            (N'PCH', N'repairer', N'JCT600 Accident Repair Bradford'),
            (N'PCH', N'repairer', N'Jobling Arc Ltd'),
            (N'PCH', N'repairer', N'John Card Accident Repair Centre'),
            (N'QDOS', N'repairer', N'John Gemmell Coachworks'),
            (N'PCH', N'repairer', N'Junction Road Motor Company'),
            (N'QDOS', N'repairer', N'Junction Road Motor Company'),
            (N'QDOS', N'repairer', N'Ken Jervis Kia'),
            (N'QDOS', N'repairer', N'Ken Jervis Ltd'),
            (N'PCH', N'repairer', N'Krashtechnic Ltd'),
            (N'OAK', N'repairer', N'Lanarkshire ARC'),
            (N'PCH', N'repairer', N'Ld Autovogue Ltd'),
            (N'QDOS', N'repairer', N'Ld Autovogue Ltd'),
            (N'AX', N'repairer', N'Leven Coachworks'),
            (N'SBL', N'repairer', N'Leven Coachworks'),
            (N'PCH', N'repairer', N'Lookers Paint & Body Centre NE'),
            (N'AX', N'repairer', N'Lothian Bodyshop'),
            (N'OAK', N'repairer', N'LPB Body Repairs'),
            (N'PCH', N'repairer', N'LVS Coachworks'),
            (N'QDOS', N'repairer', N'LVS Coachworks'),
            (N'AX', N'repairer', N'M A Bodyshop'),
            (N'AX', N'repairer', N'McShanes Car Body Repair'),
            (N'ALS', N'repairer', N'McShanes Car Body Repair'),
            (N'AX', N'repairer', N'MFS Design'),
            (N'ALS', N'repairer', N'MFS Design'),
            (N'PCH', N'repairer', N'Miles Better Vehicle Solutions Ltd'),
            (N'QDOS', N'repairer', N'Miles Better Vehicle Solutions Ltd'),
            (N'PCH', N'repairer', N'Milton Keynes Motor Company'),
            (N'PCH', N'repairer', N'Motofix (High Wycombe)'),
            (N'PCH', N'repairer', N'Mustoes'),
            (N'PCH', N'repairer', N'Ocean Bodycentre'),
            (N'ALS', N'repairer', N'Parkhead Vehicle Repair Centre'),
            (N'AX', N'repairer', N'Parkhead Vehicle Repair Centre'),
            (N'SBL', N'repairer', N'Parkhouse Bodyshop'),
            (N'PCH', N'repairer', N'Parkway Prestige'),
            (N'PCH', N'repairer', N'Parkway Prestige ( Arc) Ltd'),
            (N'PCH', N'repairer', N'Peter Cooper'),
            (N'QDOS', N'repairer', N'Peter Cooper'),
            (N'PCH', N'repairer', N'Premier Body Repairs'),
            (N'AX', N'repairer', N'Prestige & Performance'),
            (N'ALS', N'repairer', N'Prestige & Performance'),
            (N'OAK', N'repairer', N'Prestige & Performance'),
            (N'PCH', N'repairer', N'Preston Farm body and paint'),
            (N'AX', N'repairer', N'Pristine Bodyshop LTD'),
            (N'PCH', N'repairer', N'QCD Revive Collision Centre'),
            (N'PCH', N'repairer', N'R&R Autos Bodyshop Ltd'),
            (N'PCH', N'repairer', N'Redhill Centre Finesse Accident Repair C'),
            (N'PCH', N'repairer', N'Repair & Restore Bodyshop'),
            (N'PCH', N'repairer', N'Rightway Paint and Body'),
            (N'QDOS', N'repairer', N'Rightway Paint and Body'),
            (N'PCH', N'repairer', N'Rightways Paint & Body Yorkshire'),
            (N'QDOS', N'repairer', N'Rightways Paint & Body Yorkshire'),
            (N'AX', N'repairer', N'RS Coachworks'),
            (N'QDOS', N'repairer', N'RSC Bodycentre'),
            (N'KERR', N'repairer', N'Scott Gibson'),
            (N'SBL', N'repairer', N'Scott Gibson'),
            (N'AX', N'repairer', N'Scottish Accident'),
            (N'PCH', N'repairer', N'Scuffed Up Limited'),
            (N'QDOS', N'repairer', N'Scuffed Up Limited'),
            (N'PCH', N'repairer', N'Select Autobodies'),
            (N'PCH', N'repairer', N'SJ Curtis'),
            (N'SBL', N'repairer', N'SJH Bodyworks'),
            (N'PCH', N'repairer', N'South East Automotive Ltd'),
            (N'QDOS', N'repairer', N'South East Automotive Ltd'),
            (N'QDOS', N'repairer', N'Southern Spray Centre'),
            (N'PCH', N'repairer', N'Specialists Accident Repair Group'),
            (N'PCH', N'repairer', N'Speedy Autos'),
            (N'PCH', N'repairer', N'Spray Shack Ltd'),
            (N'PCH', N'repairer', N'Steer Prestige Hull'),
            (N'PCH', N'repairer', N'Sutton Motor Homes'),
            (N'PCH', N'repairer', N'Swansway ARC'),
            (N'PCH', N'repairer', N'Taylors Vrc Ltd'),
            (N'ALS', N'repairer', N'The Claims Team'),
            (N'OAK', N'repairer', N'The Claims Team (Uzi)'),
            (N'AX', N'repairer', N'The Claims Team (Uzi)'),
            (N'PCH', N'repairer', N'THE REPAIR GROUP NW LTD'),
            (N'QDOS', N'repairer', N'THE REPAIR GROUP NW LTD'),
            (N'AX', N'repairer', N'The Underground Garage'),
            (N'PCH', N'repairer', N'Thompson Accident Repair'),
            (N'ALS', N'repairer', N'Touch Ups'),
            (N'ALS', N'repairer', N'Tradeston Performance'),
            (N'ALS', N'repairer', N'Ultimate Car Body Repairs Ltd'),
            (N'PCH', N'repairer', N'Vda Ltd'),
            (N'PCH', N'repairer', N'Walsh Auto Engineering Ltd'),
            (N'QDOS', N'repairer', N'Walsh Auto Engineering Ltd'),
            (N'AX', N'repairer', N'Well Street Customs'),
            (N'PCH', N'repairer', N'Werrens'),
            (N'AX', N'repairer', N'Westfoot Ltd T/A CB Cars'),
            (N'PCH', N'repairer', N'Wyndon Motors Ltd'),
            (N'PCH', N'repairer', N'Yeovil Car Magic'),
            (N'AX', N'repairer', N'Hatties Auto Body Repairs'),
            (N'OAK', N'repairer', N'Hatties Auto Body Repairs'),
            (N'OAK', N'claim_source', N'Atlas Bodyshop'),
            (N'OAK', N'claim_source', N'Autowise Accident Managementspeciali'),
            (N'ALS', N'claim_source', N'Blackhill Recovery'),
            (N'OAK', N'claim_source', N'Blackhill Recovery'),
            (N'OAK', N'claim_source', N'Bothwell Accident Repair Ltd'),
            (N'OAK', N'claim_source', N'Box Couriers Ltd'),
            (N'OAK', N'claim_source', N'Call Accident Repair Centre Ltd'),
            (N'ALS', N'claim_source', N'Call Danny Claims Ltd'),
            (N'OAK', N'claim_source', N'Call Danny Claims Ltd'),
            (N'OAK', N'claim_source', N'Cb Cars Clydebank'),
            (N'OAK', N'claim_source', N'Cd Body Repair'),
            (N'OAK', N'claim_source', N'CS Accident Repair Garage Ltd'),
            (N'OAK', N'claim_source', N'Dial A Tow'),
            (N'KBS', N'claim_source', N'Excel Car Hire'),
            (N'ALS', N'claim_source', N'First Accident Assistance'),
            (N'AX', N'claim_source', N'First Accident Assistance'),
            (N'FW', N'claim_source', N'First Accident Assistance'),
            (N'OAK', N'claim_source', N'First Accident Assistance'),
            (N'QDOS', N'claim_source', N'First Accident Assistance'),
            (N'OAK', N'claim_source', N'FM Autos Limited'),
            (N'OAK', N'claim_source', N'Genesis Coachworks'),
            (N'OAK', N'claim_source', N'Hamilton Auto Services'),
            (N'KBS', N'claim_source', N'Harry''s Auto Replacements'),
            (N'QDOS', N'claim_source', N'Hastings Insurance'),
            (N'OAK', N'claim_source', N'Hollandhurst Body Repairs'),
            (N'OAK', N'claim_source', N'Kelvin Smith Insurance Brokers'),
            (N'OAK', N'claim_source', N'Leven Coachworks'),
            (N'OAK', N'claim_source', N'LPB Car Repairs'),
            (N'OAK', N'claim_source', N'M.a Bodyshop Ltd'),
            (N'OAK', N'claim_source', N'M8 Recovery'),
            (N'OAK', N'claim_source', N'Madd Recovery'),
            (N'ALS', N'claim_source', N'Mtcr Logistics'),
            (N'AX', N'claim_source', N'Mtcr Logistics'),
            (N'OAK', N'claim_source', N'Mtcr Logistics'),
            (N'TEN', N'claim_source', N'Navigate Motors'),
            (N'AMS', N'claim_source', N'On Track'),
            (N'GG', N'claim_source', N'On Track'),
            (N'OAK', N'claim_source', N'Prestige And Performance'),
            (N'OAK', N'claim_source', N'Propaint'),
            (N'ALS', N'claim_source', N'R.t.a Recovery And Storage Ltd'),
            (N'AX', N'claim_source', N'R.t.a Recovery And Storage Ltd'),
            (N'OAK', N'claim_source', N'R.t.a Recovery And Storage Ltd'),
            (N'KBS', N'claim_source', N'Rapid Claims Bureau'),
            (N'BC', N'claim_source', N'Sarah Dean'),
            (N'PRIVATE', N'claim_source', N'Sarah Dean'),
            (N'OAK', N'claim_source', N'Scott Gibson Bodyshop Limited'),
            (N'OAK', N'claim_source', N'Scottish Accident'),
            (N'OAK', N'claim_source', N'Stirlingshire Recovery'),
            (N'OAK', N'claim_source', N'The Claims Team Limited'),
            (N'OAK', N'claim_source', N'Touchups'),
            (N'OAK', N'claim_source', N'Undent It'),
            (N'ALS', N'repairer', N'Atlas Bodyshop'),
            (N'AX', N'repairer', N'Atlas Bodyshop'),
            (N'OAK', N'repairer', N'Atlas Bodyshop'),
            (N'ALS', N'repairer', N'Auto-Bodz'),
            (N'AX', N'repairer', N'Auto-Bodz'),
            (N'OAK', N'repairer', N'Auto-Bodz'),
            (N'ALS', N'repairer', N'Call Accident Repair Centre'),
            (N'AX', N'repairer', N'Call Accident Repair Centre'),
            (N'OAK', N'repairer', N'Call Accident Repair Centre'),
            (N'DFD', N'repairer', N'Chanlan'),
            (N'OAK', N'repairer', N'EK Accident Repair Garage Ltd'),
            (N'ALS', N'repairer', N'Fix It Fast'),
            (N'AX', N'repairer', N'Fix It Fast'),
            (N'OAK', N'repairer', N'Fix It Fast'),
            (N'AX', N'repairer', N'I Mac Body Repair'),
            (N'OAK', N'repairer', N'I Mac Body Repair'),
            (N'KERR', N'repairer', N'Myles Coachworks'),
            (N'QDOS', N'repairer', N'Myles Coachworks'),
            (N'ALS', N'repairer', N'Paint Tec'),
            (N'AX', N'repairer', N'Paint Tec'),
            (N'OAK', N'repairer', N'Paint Tec'),
            (N'QDOS', N'repairer', N'Paint Tec'),
            (N'QDOS', N'repairer', N'Phoenix Bodyshop'),
            (N'AX', N'repairer', N'Scuff&DingKing'),
            (N'OAK', N'repairer', N'Scuff&DingKing'),
            (N'QDOS', N'repairer', N'Smart Paint Crash Repair'),
            (N'QDOS', N'repairer', N'West Malling Coachworks');
        INSERT INTO [dbo].[ContactPrincipalLinks] ([PrincipalId], [OrganizationId])
        SELECT DISTINCT [p].[Id], [o].[Id]
        FROM @links AS [k]
        INNER JOIN [dbo].[Principals] AS [p] ON [p].[Code] = [k].[Code]
        INNER JOIN [dbo].[Organizations] AS [o] ON [o].[Role] = [k].[Role] AND [o].[NormalizedName] = UPPER(LTRIM(RTRIM([k].[Name])))
        WHERE NOT EXISTS (SELECT 1 FROM [dbo].[ContactPrincipalLinks] AS [l] WHERE [l].[PrincipalId] = [p].[Id] AND [l].[OrganizationId] = [o].[Id]);

        DECLARE @contact1 nvarchar(36) = (SELECT LOWER(CONVERT(nvarchar(36), [Id])) FROM [dbo].[Organizations] WHERE [Role] = N'claim_source' AND [NormalizedName] = N'RAPID CLAIMS BUREAU');
        DECLARE @contact2 nvarchar(36) = (SELECT LOWER(CONVERT(nvarchar(36), [Id])) FROM [dbo].[Organizations] WHERE [Role] = N'claim_source' AND [NormalizedName] = N'HACKNEY SOLUTIONS');
        DECLARE @contact3 nvarchar(36) = (SELECT LOWER(CONVERT(nvarchar(36), [Id])) FROM [dbo].[Organizations] WHERE [Role] = N'claim_source' AND [NormalizedName] = N'ON TRACK');
        -- R1367, R1369, R1378, R1400: rules rewritten where they still hold the exact text they replace.
        UPDATE [dbo].[Principals] SET [ReportSendingRulesJson] = REPLACE([ReportSendingRulesJson], N'WhatsApp Swade to say the report has been sent.', N'WhatsApp On Track to say the report has been sent.') WHERE [Code] = N'FRZ' AND CHARINDEX(N'WhatsApp Swade to say the report has been sent.', [ReportSendingRulesJson]) > 0;
        UPDATE [dbo].[Principals] SET [ReportSendingRulesJson] = REPLACE([ReportSendingRulesJson], N'"values":["00000000-0000-4000-8000-00000000f005"]}]],"then":[{"kind":"Cc","addresses":["Rapidlongton@gmail.com"]}]', N'"values":["' + @contact1 + N'"]}]],"then":[{"kind":"Cc","addresses":["Rapidlongton@gmail.com"]}]') WHERE [Code] = N'KBS' AND CHARINDEX(N'"values":["00000000-0000-4000-8000-00000000f005"]}]],"then":[{"kind":"Cc","addresses":["Rapidlongton@gmail.com"]}]', [ReportSendingRulesJson]) > 0 AND @contact1 IS NOT NULL;
        UPDATE [dbo].[Principals] SET [ReportSendingRulesJson] = REPLACE([ReportSendingRulesJson], N'{"kind":"Task","text":"Check the report''s estimate against the Connexus Repair Rate Card."}', N'{"kind":"Hold","text":"Check the report''s estimate against the Connexus Repair Rate Card."}') WHERE [Code] = N'PCH' AND CHARINDEX(N'{"kind":"Task","text":"Check the report''s estimate against the Connexus Repair Rate Card."}', [ReportSendingRulesJson]) > 0;
        UPDATE [dbo].[Principals] SET [ReportSendingRulesJson] = REPLACE([ReportSendingRulesJson], N',{"kind":"Attach","file":"FeeNoteSeparate"}', N'') WHERE [Code] = N'MBH' AND CHARINDEX(N',{"kind":"Attach","file":"FeeNoteSeparate"}', [ReportSendingRulesJson]) > 0;
        UPDATE [dbo].[Principals] SET [ReportSendingRulesJson] = REPLACE([ReportSendingRulesJson], N',{"kind":"Attach","file":"FeeNoteSeparate"}', N'') WHERE [Code] = N'STALLION' AND CHARINDEX(N',{"kind":"Attach","file":"FeeNoteSeparate"}', [ReportSendingRulesJson]) > 0;
        UPDATE [dbo].[Principals] SET [ReportSendingRulesJson] = REPLACE([ReportSendingRulesJson], N',{"kind":"Attach","file":"FeeNoteSeparate"}', N'') WHERE [Code] = N'LEX' AND CHARINDEX(N',{"kind":"Attach","file":"FeeNoteSeparate"}', [ReportSendingRulesJson]) > 0;

        -- R1375, R1377, R1378, R1389, R1404: actions and rules added where the rules do not already hold them.
        UPDATE [dbo].[Principals] SET [ReportSendingRulesJson] = JSON_MODIFY([ReportSendingRulesJson], 'append $.everyCase', JSON_QUERY(N'{"kind":"Attach","file":"FeeNoteSeparate"}')) WHERE [Code] = N'MIDAS' AND ISJSON([ReportSendingRulesJson]) = 1 AND CHARINDEX(N'FeeNoteSeparate', [ReportSendingRulesJson]) = 0;
        UPDATE [dbo].[Principals] SET [ReportSendingRulesJson] = JSON_MODIFY([ReportSendingRulesJson], 'append $.everyCase', JSON_QUERY(N'{"kind":"Cc","addresses":["lamiaa.fadl@ac-solicitors.co.uk"]}')) WHERE [Code] = N'ALL' AND ISJSON([ReportSendingRulesJson]) = 1 AND CHARINDEX(N'lamiaa.fadl@ac-solicitors.co.uk', [ReportSendingRulesJson]) = 0;
        UPDATE [dbo].[Principals] SET [ReportSendingRulesJson] = JSON_MODIFY([ReportSendingRulesJson], 'append $.everyCase', JSON_QUERY(N'{"kind":"Task","text":"Send Omar a copy via Whatsapp"}')) WHERE [Code] = N'BAKER' AND ISJSON([ReportSendingRulesJson]) = 1 AND CHARINDEX(N'Send Omar a copy via Whatsapp', [ReportSendingRulesJson]) = 0;
        UPDATE [dbo].[Principals] SET [ReportSendingRulesJson] = JSON_MODIFY([ReportSendingRulesJson], 'append $.everyCase', JSON_QUERY(N'{"kind":"Task","text":"Send Omar a copy via Whatsapp"}')) WHERE [Code] = N'LPS' AND ISJSON([ReportSendingRulesJson]) = 1 AND CHARINDEX(N'Send Omar a copy via Whatsapp', [ReportSendingRulesJson]) = 0;
        UPDATE [dbo].[Principals] SET [ReportSendingRulesJson] = JSON_MODIFY([ReportSendingRulesJson], 'append $.everyCase', JSON_QUERY(N'{"kind":"Task","text":"Send back to Castle on Whats app group"}')) WHERE [Code] = N'CASTLE' AND ISJSON([ReportSendingRulesJson]) = 1 AND CHARINDEX(N'Send back to Castle on Whats app group', [ReportSendingRulesJson]) = 0;
        UPDATE [dbo].[Principals] SET [ReportSendingRulesJson] = JSON_MODIFY([ReportSendingRulesJson], 'append $.everyCase', JSON_QUERY(N'{"kind":"Hold","text":"Check with Castle first if they are ok for us to disclose report before sending to solicitors."}')) WHERE [Code] = N'MATT' AND ISJSON([ReportSendingRulesJson]) = 1 AND CHARINDEX(N'Check with Castle first', [ReportSendingRulesJson]) = 0;
        UPDATE [dbo].[Principals] SET [ReportSendingRulesJson] = JSON_MODIFY([ReportSendingRulesJson], 'append $.everyCase', JSON_QUERY(N'{"kind":"Cc","addresses":["Alisonnorris@wigansolicitors.com"]}')) WHERE [Code] = N'MBH' AND ISJSON([ReportSendingRulesJson]) = 1 AND CHARINDEX(N'Alisonnorris@wigansolicitors.com', [ReportSendingRulesJson]) = 0;
        UPDATE [dbo].[Principals] SET [ReportSendingRulesJson] = JSON_MODIFY([ReportSendingRulesJson], 'append $.everyCase', JSON_QUERY(N'{"kind":"Task","text":"Via Whatsapp - fee is paid prior to report writing"}')) WHERE [Code] = N'STALLION' AND ISJSON([ReportSendingRulesJson]) = 1 AND CHARINDEX(N'Via Whatsapp - fee is paid prior to report writing', [ReportSendingRulesJson]) = 0;
        UPDATE [dbo].[Principals] SET [ReportSendingRulesJson] = JSON_MODIFY([ReportSendingRulesJson], 'append $.everyCase', JSON_QUERY(N'{"kind":"NeverCc","addresses":["credithire@hackneysolutions.co.uk"]}')) WHERE [Code] = N'LEX' AND ISJSON([ReportSendingRulesJson]) = 1 AND CHARINDEX(N'credithire@hackneysolutions.co.uk', [ReportSendingRulesJson]) = 0;
        UPDATE [dbo].[Principals] SET [ReportSendingRulesJson] = JSON_MODIFY([ReportSendingRulesJson], 'append $.rules', JSON_QUERY(N'{"if":[[{"fact":"Outcome","values":["total_loss"]}]],"then":[{"kind":"Hold","text":"Confirm with Paul Mandy whether this total loss moves to Oakwood (hire only)."}]}')) WHERE [Code] = N'ALS' AND ISJSON([ReportSendingRulesJson]) = 1 AND CHARINDEX(N'Confirm with Paul Mandy', [ReportSendingRulesJson]) = 0;
        UPDATE [dbo].[Principals] SET [ReportSendingRulesJson] = JSON_MODIFY([ReportSendingRulesJson], 'append $.rules', JSON_QUERY(N'{"if":[[{"fact":"Outcome","values":["total_loss"]}]],"then":[{"kind":"Hold","text":"Confirm with Paul Mandy whether this total loss moves to Oakwood (hire only)."}]}')) WHERE [Code] = N'AX' AND ISJSON([ReportSendingRulesJson]) = 1 AND CHARINDEX(N'Confirm with Paul Mandy', [ReportSendingRulesJson]) = 0;
        UPDATE [dbo].[Principals] SET [ReportSendingRulesJson] = JSON_MODIFY([ReportSendingRulesJson], 'append $.rules', JSON_QUERY(N'{"if":[[{"fact":"ClaimSource","values":["' + @contact2 + N'"]}]],"then":[{"kind":"Hold","text":"Hackney hasn''t said whether the vehicle is in hire, so the TL threshold (74% in hire / 79% not in hire) can''t be confirmed. Get it from Hackney, with the inspection location, before sending."}]}')) WHERE [Code] = N'QCL' AND ISJSON([ReportSendingRulesJson]) = 1 AND CHARINDEX(N'Hackney hasn''t said whether', [ReportSendingRulesJson]) = 0 AND @contact2 IS NOT NULL;
        UPDATE [dbo].[Principals] SET [ReportSendingRulesJson] = JSON_MODIFY([ReportSendingRulesJson], 'append $.rules', JSON_QUERY(N'{"if":[[{"fact":"ClaimSource","values":["' + @contact3 + N'"]}]],"then":[{"kind":"Cc","addresses":["ontrack789@gmail.com"]}]}')) WHERE [Code] = N'AMS' AND ISJSON([ReportSendingRulesJson]) = 1 AND CHARINDEX(N'ontrack789@gmail.com', [ReportSendingRulesJson]) = 0 AND @contact3 IS NOT NULL;
        UPDATE [dbo].[Principals] SET [ReportSendingRulesJson] = JSON_MODIFY([ReportSendingRulesJson], 'append $.rules', JSON_QUERY(N'{"if":[[{"fact":"ClaimSource","values":["' + @contact3 + N'"]}]],"then":[{"kind":"Cc","addresses":["ontrack789@gmail.com"]}]}')) WHERE [Code] = N'GG' AND ISJSON([ReportSendingRulesJson]) = 1 AND CHARINDEX(N'ontrack789@gmail.com', [ReportSendingRulesJson]) = 0 AND @contact3 IS NOT NULL;

        -- R1378: the "Sending Report:" passages now held as rules leave the notes, each only where it ends its block.
        DECLARE @lineBreak nvarchar(2) = NCHAR(13) + NCHAR(10);
        DECLARE @blockEnd nvarchar(4) = @lineBreak + @lineBreak;
        UPDATE [o] SET [NotesOnEveryCase] = LEFT([r].[Notes], DATALENGTH([r].[Notes]) / 2 - 4) FROM [dbo].[Organizations] AS [o] INNER JOIN [dbo].[Principals] AS [p] ON [p].[OrganizationId] = [o].[Id] CROSS APPLY (SELECT REPLACE(CONVERT(nvarchar(max), [o].[NotesOnEveryCase]) + @blockEnd, @lineBreak + N'Sending Report: Fee note separate return to file handler and lamiaa.fadl@ac-solicitors.co.uk' + @blockEnd, @blockEnd) AS [Notes]) AS [r] WHERE [p].[Code] = N'ALL' AND [o].[NotesOnEveryCase] IS NOT NULL;
        UPDATE [o] SET [NotesOnEveryCase] = LEFT([r].[Notes], DATALENGTH([r].[Notes]) / 2 - 4) FROM [dbo].[Organizations] AS [o] INNER JOIN [dbo].[Principals] AS [p] ON [p].[OrganizationId] = [o].[Id] CROSS APPLY (SELECT REPLACE(CONVERT(nvarchar(max), [o].[NotesOnEveryCase]) + @blockEnd, @lineBreak + N'Sending Report: Fee note separately. Send Omar a copy via Whatsapp' + @blockEnd, @blockEnd) AS [Notes]) AS [r] WHERE [p].[Code] = N'BAKER' AND [o].[NotesOnEveryCase] IS NOT NULL;
        UPDATE [o] SET [NotesOnEveryCase] = LEFT([r].[Notes], DATALENGTH([r].[Notes]) / 2 - 4) FROM [dbo].[Organizations] AS [o] INNER JOIN [dbo].[Principals] AS [p] ON [p].[OrganizationId] = [o].[Id] CROSS APPLY (SELECT REPLACE(CONVERT(nvarchar(max), [o].[NotesOnEveryCase]) + @blockEnd, @lineBreak + N'Sending Report: Fee note separately. Send Omar a copy via Whatsapp' + @blockEnd, @blockEnd) AS [Notes]) AS [r] WHERE [p].[Code] = N'LPS' AND [o].[NotesOnEveryCase] IS NOT NULL;
        UPDATE [o] SET [NotesOnEveryCase] = LEFT([r].[Notes], DATALENGTH([r].[Notes]) / 2 - 4) FROM [dbo].[Organizations] AS [o] INNER JOIN [dbo].[Principals] AS [p] ON [p].[OrganizationId] = [o].[Id] CROSS APPLY (SELECT REPLACE(CONVERT(nvarchar(max), [o].[NotesOnEveryCase]) + @blockEnd, @lineBreak + N'Sending Report: Send back to Castle on Whats app group' + @blockEnd, @blockEnd) AS [Notes]) AS [r] WHERE [p].[Code] = N'CASTLE' AND [o].[NotesOnEveryCase] IS NOT NULL;
        UPDATE [o] SET [NotesOnEveryCase] = LEFT([r].[Notes], DATALENGTH([r].[Notes]) / 2 - 4) FROM [dbo].[Organizations] AS [o] INNER JOIN [dbo].[Principals] AS [p] ON [p].[OrganizationId] = [o].[Id] CROSS APPLY (SELECT REPLACE(CONVERT(nvarchar(max), [o].[NotesOnEveryCase]) + @blockEnd, @lineBreak + N'Sending Report: Fee note separate and copy in ontrack789@gmail.com' + @blockEnd, @blockEnd) AS [Notes]) AS [r] WHERE [p].[Code] = N'GG' AND [o].[NotesOnEveryCase] IS NOT NULL;
        UPDATE [o] SET [NotesOnEveryCase] = LEFT([r].[Notes], DATALENGTH([r].[Notes]) / 2 - 4) FROM [dbo].[Organizations] AS [o] INNER JOIN [dbo].[Principals] AS [p] ON [p].[OrganizationId] = [o].[Id] CROSS APPLY (SELECT REPLACE(CONVERT(nvarchar(max), [o].[NotesOnEveryCase]) + @blockEnd, @lineBreak + N'Sending Report: Fee note separate' + @blockEnd, @blockEnd) AS [Notes]) AS [r] WHERE [p].[Code] = N'GG' AND [o].[NotesOnEveryCase] IS NOT NULL;
        UPDATE [o] SET [NotesOnEveryCase] = LEFT([r].[Notes], DATALENGTH([r].[Notes]) / 2 - 4) FROM [dbo].[Organizations] AS [o] INNER JOIN [dbo].[Principals] AS [p] ON [p].[OrganizationId] = [o].[Id] CROSS APPLY (SELECT REPLACE(CONVERT(nvarchar(max), [o].[NotesOnEveryCase]) + @blockEnd, @lineBreak + N'Sending Report: Fee note does not need to be separate but copy in credithire@hackneysolutions.co.uk' + @blockEnd, @blockEnd) AS [Notes]) AS [r] WHERE [p].[Code] = N'LEX' AND [o].[NotesOnEveryCase] IS NOT NULL;
        UPDATE [o] SET [NotesOnEveryCase] = LEFT([r].[Notes], DATALENGTH([r].[Notes]) / 2 - 4) FROM [dbo].[Organizations] AS [o] INNER JOIN [dbo].[Principals] AS [p] ON [p].[OrganizationId] = [o].[Id] CROSS APPLY (SELECT REPLACE(CONVERT(nvarchar(max), [o].[NotesOnEveryCase]) + @blockEnd, @lineBreak + N'Sending Report: Check with Castle first if they are ok for us to disclose report before sending to solicitors. Also send fee separate' + @blockEnd, @blockEnd) AS [Notes]) AS [r] WHERE [p].[Code] = N'MATT' AND [o].[NotesOnEveryCase] IS NOT NULL;
        UPDATE [o] SET [NotesOnEveryCase] = LEFT([r].[Notes], DATALENGTH([r].[Notes]) / 2 - 4) FROM [dbo].[Organizations] AS [o] INNER JOIN [dbo].[Principals] AS [p] ON [p].[OrganizationId] = [o].[Id] CROSS APPLY (SELECT REPLACE(CONVERT(nvarchar(max), [o].[NotesOnEveryCase]) + @blockEnd, @lineBreak + N'Sending Report: Fee does not need sending separately - copy in Alisonnorris@wigansolicitors.com' + @blockEnd, @blockEnd) AS [Notes]) AS [r] WHERE [p].[Code] = N'MBH' AND [o].[NotesOnEveryCase] IS NOT NULL;
        UPDATE [o] SET [NotesOnEveryCase] = LEFT([r].[Notes], DATALENGTH([r].[Notes]) / 2 - 4) FROM [dbo].[Organizations] AS [o] INNER JOIN [dbo].[Principals] AS [p] ON [p].[OrganizationId] = [o].[Id] CROSS APPLY (SELECT REPLACE(CONVERT(nvarchar(max), [o].[NotesOnEveryCase]) + @blockEnd, @lineBreak + N'Sending Report: Via Whatsapp - fee is paid prior to report writing' + @blockEnd, @blockEnd) AS [Notes]) AS [r] WHERE [p].[Code] = N'STALLION' AND [o].[NotesOnEveryCase] IS NOT NULL;
        UPDATE [o] SET [NotesOnEveryCase] = LEFT([r].[Notes], DATALENGTH([r].[Notes]) / 2 - 4) FROM [dbo].[Organizations] AS [o] INNER JOIN [dbo].[Principals] AS [p] ON [p].[OrganizationId] = [o].[Id] CROSS APPLY (SELECT REPLACE(CONVERT(nvarchar(max), [o].[NotesOnEveryCase]) + @blockEnd, @lineBreak + N'Sending Report: Fee note separate return to file handler' + @blockEnd, @blockEnd) AS [Notes]) AS [r] WHERE [p].[Code] = N'RL' AND [o].[NotesOnEveryCase] IS NOT NULL;
        UPDATE [o] SET [NotesOnEveryCase] = LEFT([r].[Notes], DATALENGTH([r].[Notes]) / 2 - 4) FROM [dbo].[Organizations] AS [o] INNER JOIN [dbo].[Principals] AS [p] ON [p].[OrganizationId] = [o].[Id] CROSS APPLY (SELECT REPLACE(CONVERT(nvarchar(max), [o].[NotesOnEveryCase]) + @blockEnd, @lineBreak + N'Sending Report: Fee note separately' + @blockEnd, @blockEnd) AS [Notes]) AS [r] WHERE [p].[Code] = N'ROZZII' AND [o].[NotesOnEveryCase] IS NOT NULL;
        UPDATE [o] SET [NotesOnEveryCase] = LEFT([r].[Notes], DATALENGTH([r].[Notes]) / 2 - 4) FROM [dbo].[Organizations] AS [o] INNER JOIN [dbo].[Principals] AS [p] ON [p].[OrganizationId] = [o].[Id] CROSS APPLY (SELECT REPLACE(CONVERT(nvarchar(max), [o].[NotesOnEveryCase]) + @blockEnd, @lineBreak + N'Sending Report: Send back with fee note separate' + @blockEnd, @blockEnd) AS [Notes]) AS [r] WHERE [p].[Code] = N'TA' AND [o].[NotesOnEveryCase] IS NOT NULL;
        UPDATE [o] SET [NotesOnEveryCase] = LEFT([r].[Notes], DATALENGTH([r].[Notes]) / 2 - 4) FROM [dbo].[Organizations] AS [o] INNER JOIN [dbo].[Principals] AS [p] ON [p].[OrganizationId] = [o].[Id] CROSS APPLY (SELECT REPLACE(CONVERT(nvarchar(max), [o].[NotesOnEveryCase]) + @blockEnd, @lineBreak + N'Sending Report: Fee note separately' + @blockEnd, @blockEnd) AS [Notes]) AS [r] WHERE [p].[Code] = N'ZEN' AND [o].[NotesOnEveryCase] IS NOT NULL;
        """;

    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AlterColumn<decimal>(
            name: "DefaultFee",
            table: "Principals",
            type: "decimal(18,2)",
            precision: 18,
            scale: 2,
            nullable: false,
            defaultValue: 150.00m,
            oldClrType: typeof(decimal),
            oldType: "decimal(18,2)",
            oldPrecision: 18,
            oldScale: 2,
            oldDefaultValue: 180.00m);

        if (ActiveProvider == "Microsoft.EntityFrameworkCore.SqlServer")
        {
            migrationBuilder.Sql(RestateSql);
        }
    }

    protected override void Down(MigrationBuilder migrationBuilder) =>
        throw new NotSupportedException(
            "The Contact records follow the attribution audit's rulings; the earlier records are not restored.");
}
