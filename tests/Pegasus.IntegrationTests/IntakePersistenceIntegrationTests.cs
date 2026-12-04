using System.Globalization;
using System.Text.Json;
using Pegasus.Core.Cases;
using Pegasus.Core.Custody;
using Pegasus.Core.Intake;
using Pegasus.Core.Operations;
using Pegasus.Infrastructure;
using Pegasus.Infrastructure.Persistence;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Pegasus.IntegrationTests;

[Trait("Category", "SqlServer")]
public sealed class IntakePersistenceIntegrationTests
{
    private static readonly DateTimeOffset FixedTime =
        new(2031, 5, 6, 10, 30, 0, TimeSpan.Zero);

    [Fact]
    public async Task CommittedMigrationCreatesTheSqlServerSchema()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync(migrate: false);

        await database.MigrateAsync();

        await using var context = await database.CreateContextAsync();
        Assert.Equal(
            context.Database.GetMigrations().ToArray(),
            (await context.Database.GetAppliedMigrationsAsync()).ToArray());
        Assert.Empty(await context.Database.GetPendingMigrationsAsync());
        Assert.Equal(0, await database.ScalarAsync<int>(
            "SELECT COUNT(*) FROM sys.columns WHERE object_id = OBJECT_ID(N'IntakeOcrOperations') AND name = N'DocumentVersionId'"));
        Assert.Equal(1, await database.ScalarAsync<int>(
            "SELECT COUNT(*) FROM sys.columns WHERE object_id = OBJECT_ID(N'IntakeOcrOperations') AND name = N'IntakeAssetId' AND is_nullable = 0"));
        Assert.Equal(1, await database.ScalarAsync<int>(
            "SELECT COUNT(*) FROM sys.indexes WHERE object_id = OBJECT_ID(N'IntakeOcrOperations') AND name = N'IX_IntakeOcrOperations_IntakeAssetId'"));
        Assert.Equal(1, await database.ScalarAsync<int>(
            "SELECT COUNT(*) FROM sys.columns WHERE object_id = OBJECT_ID(N'DocumentContentCacheEntries') AND name = N'DocumentVersionId'"));
        // The Glass callback finds its session by this index; it is not unique.
        Assert.Equal(1, await database.ScalarAsync<int>(
            "SELECT COUNT(*) FROM sys.indexes WHERE object_id = OBJECT_ID(N'GlassRepairEstimateSessions') AND name = N'IX_GlassRepairEstimateSessions_CallbackDigest' AND is_unique = 0"));
        // Reply-header association seeks a Message-ID across every mailbox by this index (docs/product/intake.md v2).
        Assert.Equal(1, await database.ScalarAsync<int>(
            "SELECT COUNT(*) FROM sys.indexes WHERE object_id = OBJECT_ID(N'RetainedMailboxMessages') AND name = N'IX_RetainedMailboxMessages_FolderScope_CanonicalInternetMessageIdentity' AND is_unique = 0 AND has_filter = 1"));
        // The accept-recovery joins compare SQL Server's uniqueidentifier
        // conversion, which is UPPERCASE, against tokens .NET wrote lowercase
        // (Guid.ToString("N") for ExternalReceiptToken, "D" for AggregateId).
        // They therefore match only under a case-insensitive collation, and
        // nothing else in the repository pins that: there is no COLLATE in the
        // context or any migration, and the Bicep declares no database
        // collation, so production inherits the Azure default.
        //
        // If that ever became case-sensitive or binary, accept recovery would
        // become a permanent silent no-op — invisible even to the FirstFailure
        // diagnostics, because no exception is raised — and the ActionHistory
        // join would make every retained submission a permanent candidate,
        // reintroducing the bounded-window starvation this ticket removed.
        // Pinned here so the assumption fails loudly instead of silently.
        Assert.Equal(1, await database.ScalarAsync<int>(
            "SELECT CASE WHEN CONVERT(sysname, DATABASEPROPERTYEX(DB_NAME(), 'Collation'))"
            + " COLLATE Latin1_General_CI_AS LIKE '%[_]CI[_]%' THEN 1 ELSE 0 END"));

        // Graph item and conversation ids compare exactly, letter case included
        // (#2438): two items in one mailbox can differ only by one letter's case,
        // which the database's default collation above reads as one item. The
        // columns take the binary collation its neighbour already had, and the
        // default stays case-insensitive for accept recovery.
        Assert.Equal(1, await database.ScalarAsync<int>(
            "SELECT COUNT(*) FROM sys.columns WHERE object_id = OBJECT_ID(N'RetainedMailboxMessages')"
            + " AND name = N'ImmutableMessageId' AND collation_name = N'Latin1_General_100_BIN2'"));
        Assert.Equal(1, await database.ScalarAsync<int>(
            "SELECT COUNT(*) FROM sys.columns WHERE object_id = OBJECT_ID(N'RetainedMailboxMessages')"
            + " AND name = N'ConversationIdentity' AND collation_name = N'Latin1_General_100_BIN2'"));
        Assert.Equal(1, await database.ScalarAsync<int>(
            "SELECT COUNT(*) FROM sys.columns WHERE object_id = OBJECT_ID(N'CaseReportSentEvidence')"
            + " AND name = N'ImmutableItemIdentity' AND collation_name = N'Latin1_General_100_BIN2'"));
        Assert.Equal(1, await database.ScalarAsync<int>(
            "SELECT COUNT(*) FROM sys.columns WHERE object_id = OBJECT_ID(N'StaffMailSendOperations')"
            + " AND name = N'ObservedSentImmutableMessageId' AND collation_name = N'Latin1_General_100_BIN2'"));
        // The migration recreates the three indexes over those columns: each keeps
        // the uniqueness and the filter production has, so a recreate that drops
        // either fails here.
        Assert.Equal(1, await database.ScalarAsync<int>(
            "SELECT COUNT(*) FROM sys.indexes WHERE object_id = OBJECT_ID(N'RetainedMailboxMessages')"
            + " AND name = N'IX_RetainedMailboxMessages_MailboxId_ImmutableMessageId'"
            + " AND is_unique = 1 AND has_filter = 1"
            + " AND filter_definition LIKE N'%MailboxId%IS NOT NULL%'"));
        Assert.Equal(1, await database.ScalarAsync<int>(
            "SELECT COUNT(*) FROM sys.indexes WHERE object_id = OBJECT_ID(N'RetainedMailboxMessages')"
            + " AND name = N'IX_RetainedMailboxMessages_ConversationIdentity'"
            + " AND is_unique = 0 AND has_filter = 0"));
        Assert.Equal(1, await database.ScalarAsync<int>(
            "SELECT COUNT(*) FROM sys.indexes WHERE object_id = OBJECT_ID(N'CaseReportSentEvidence')"
            + " AND name = N'IX_CaseReportSentEvidence_MailboxIdentity_ImmutableItemIdentity'"
            + " AND is_unique = 1 AND has_filter = 1"
            + " AND filter_definition LIKE N'%MailboxIdentity%IS NOT NULL%'"
            + " AND filter_definition LIKE N'%ImmutableItemIdentity%IS NOT NULL%'"));

        Assert.Equal(1, await database.ScalarAsync<int>(
            "SELECT COUNT(*) FROM sys.tables WHERE name = N'CaseAssessmentFields'"));
        Assert.Equal(1, await database.ScalarAsync<int>(
            "SELECT COUNT(*) FROM sys.tables WHERE name = N'CaseEstimateLines'"));
        Assert.Equal(1, await database.ScalarAsync<int>(
            "SELECT COUNT(*) FROM sys.tables WHERE name = N'CaseRepairSpecifications'"));
        Assert.Equal(1, await database.ScalarAsync<int>(
            "SELECT COUNT(*) FROM sys.tables WHERE name = N'SendToAiControl'"));
        Assert.Equal(1, await database.ScalarAsync<int>(
            "SELECT COUNT(*) FROM sys.tables WHERE name = N'OpenIddictApplications'"));
        Assert.Equal(1, await database.ScalarAsync<int>(
            "SELECT COUNT(*) FROM sys.tables WHERE name = N'OpenIddictAuthorizations'"));
        Assert.Equal(1, await database.ScalarAsync<int>(
            "SELECT COUNT(*) FROM sys.tables WHERE name = N'OpenIddictScopes'"));
        Assert.Equal(1, await database.ScalarAsync<int>(
            "SELECT COUNT(*) FROM sys.tables WHERE name = N'OpenIddictTokens'"));
        Assert.Equal(1, await database.ScalarAsync<int>(
            "SELECT COUNT(*) FROM sys.tables WHERE name = N'ImageIntakes'"));
        Assert.Equal(1, await database.ScalarAsync<int>(
            "SELECT COUNT(*) FROM sys.tables WHERE name = N'ImageIntakeSequences'"));
        Assert.Equal(1, await database.ScalarAsync<int>(
            "SELECT COUNT(*) FROM sys.tables WHERE name = N'ImageVrmSuggestions'"));
        Assert.Equal(1, await database.ScalarAsync<int>(
            "SELECT COUNT(*) FROM sys.tables WHERE name = N'IntakeReceipts'"));
        Assert.Equal(1, await database.ScalarAsync<int>(
            "SELECT COUNT(*) FROM sys.tables WHERE name = N'IntakeSearchDocuments'"));
        Assert.Equal(1, await database.ScalarAsync<int>(
            "SELECT COUNT(*) FROM sys.tables WHERE name = N'IntakeAssets'"));
        Assert.Equal(1, await database.ScalarAsync<int>(
            "SELECT COUNT(*) FROM sys.tables WHERE name = N'InstructionDrafts'"));
        Assert.Equal(1, await database.ScalarAsync<int>(
            "SELECT COUNT(*) FROM sys.tables WHERE name = N'IntakeReceiptEvents'"));
        Assert.Equal(1, await database.ScalarAsync<int>(
            "SELECT COUNT(*) FROM sys.tables WHERE name = N'Cases'"));
        Assert.Equal(1, await database.ScalarAsync<int>(
            "SELECT COUNT(*) FROM sys.tables WHERE name = N'CaseSequences'"));
        Assert.Equal(7, await database.ScalarAsync<int>(
            """
            SELECT COUNT(*)
            FROM sys.indexes
            WHERE object_id = OBJECT_ID(N'Cases')
              AND name IN (
                  N'IX_Cases_AuditReference',
                  N'IX_Cases_CreatedAtUtc',
                  N'IX_Cases_OriginIntakeReceiptId',
                  N'IX_Cases_PrincipalId',
                  N'IX_Cases_Reference',
                  N'IX_Cases_SequenceLineageId_Year_Sequence',
                  N'IX_Cases_StandaloneAuditEvidenceId')
            """));
        Assert.Equal(7, await database.ScalarAsync<int>(
            """
            SELECT COUNT(*)
            FROM sys.indexes
            WHERE object_id = OBJECT_ID(N'Cases')
              AND name LIKE N'IX_Cases[_]%'
            """));
        // The Work Centre's feed and queue reads are answered by their own
        // indexes: the included columns spare a lookup into each table. New
        // cases no longer reads the Automation actor's events, so their
        // index is gone. The vehicle lookup sweep reads the stored registration
        // from the field index and probes the requests by Case and registration.
        Assert.Equal(
            "CaseDataFields.IX_CaseDataFields_FieldName_ValueKind:FieldName,ValueKind|NormalizedRegistration;"
            + "CaseWorkflows.IX_CaseWorkflows_State:State|;"
            + "Cases.IX_Cases_CreatedAtUtc:CreatedAtUtc|Type;"
            + "VehicleLookupRequests.IX_VehicleLookupRequests_CaseId_Registration:CaseId,Registration|",
            await database.ScalarAsync<string>(
                """
                SELECT STRING_AGG(entry, N';') WITHIN GROUP (ORDER BY entry COLLATE Latin1_General_BIN2)
                FROM (
                    SELECT OBJECT_NAME(i.object_id) + N'.' + i.name + N':'
                        + (SELECT STRING_AGG(c.name, N',') WITHIN GROUP (ORDER BY ic.key_ordinal)
                           FROM sys.index_columns AS ic
                           JOIN sys.columns AS c ON c.object_id = ic.object_id AND c.column_id = ic.column_id
                           WHERE ic.object_id = i.object_id AND ic.index_id = i.index_id AND ic.is_included_column = 0)
                        + N'|'
                        + ISNULL((SELECT STRING_AGG(c.name, N',') WITHIN GROUP (ORDER BY c.name COLLATE Latin1_General_BIN2)
                           FROM sys.index_columns AS ic
                           JOIN sys.columns AS c ON c.object_id = ic.object_id AND c.column_id = ic.column_id
                           WHERE ic.object_id = i.object_id AND ic.index_id = i.index_id AND ic.is_included_column = 1), N'') AS entry
                    FROM sys.indexes AS i
                    WHERE i.name IN (
                        N'IX_CaseDataFields_FieldName_ValueKind',
                        N'IX_CaseWorkflowEvents_ActorKind_OccurredAtUtc',
                        N'IX_CaseWorkflows_State',
                        N'IX_Cases_CreatedAtUtc',
                        N'IX_VehicleLookupRequests_CaseId_Registration')
                ) AS indexes
                """));
        Assert.Equal(1, await database.ScalarAsync<int>(
            """
            SELECT COUNT(*)
            FROM sys.computed_columns
            WHERE object_id = OBJECT_ID(N'CaseDataFields')
              AND name = N'NormalizedRegistration'
              AND is_persisted = 1
            """));
        // The keyset pagers, the Open-task read, the pending-custody sweep and
        // the thumbnail sweep's live-entry probes (#2003) are answered by their
        // own indexes. The check above reads keys and
        // includes only, so this one also reads each key's direction and the
        // filter. SQL Server stores the filter wrapped in parentheses, so
        // spaces and parentheses are stripped before comparing.
        Assert.Equal(
            "CaseTasks.IX_CaseTasks_State:State ASC||;"
            + "CaseWorkflowEvents.IX_CaseWorkflowEvents_CaseId_OccurredAtUtc_Id:CaseId ASC,OccurredAtUtc DESC,Id DESC||;"
            + "DocumentContentCacheEntries.IX_DocumentContentCacheEntries_DocumentVersionId_Variant:DocumentVersionId ASC,Variant ASC|[DocumentVersionId]ISNOTNULL|ExpiresAtUtc;"
            + "DocumentOccurrences.IX_DocumentOccurrences_CaseId_RecordedAtUtc_Id:CaseId ASC,RecordedAtUtc DESC,Id DESC||;"
            + "DocumentVersions.IX_DocumentVersions_CustodyStatus:CustodyStatus ASC|[CustodyStatus]=N'Pending'|PendingContentStorageKey",
            await database.ScalarAsync<string>(
                """
                SELECT STRING_AGG(entry, N';') WITHIN GROUP (ORDER BY entry COLLATE Latin1_General_BIN2)
                FROM (
                    SELECT OBJECT_NAME(i.object_id) + N'.' + i.name + N':'
                        + (SELECT STRING_AGG(c.name + CASE WHEN ic.is_descending_key = 1 THEN N' DESC' ELSE N' ASC' END, N',')
                               WITHIN GROUP (ORDER BY ic.key_ordinal)
                           FROM sys.index_columns AS ic
                           JOIN sys.columns AS c ON c.object_id = ic.object_id AND c.column_id = ic.column_id
                           WHERE ic.object_id = i.object_id AND ic.index_id = i.index_id AND ic.is_included_column = 0)
                        + N'|'
                        + ISNULL(REPLACE(REPLACE(REPLACE(i.filter_definition, N' ', N''), N'(', N''), N')', N''), N'')
                        + N'|'
                        + ISNULL((SELECT STRING_AGG(c.name, N',') WITHIN GROUP (ORDER BY c.name COLLATE Latin1_General_BIN2)
                           FROM sys.index_columns AS ic
                           JOIN sys.columns AS c ON c.object_id = ic.object_id AND c.column_id = ic.column_id
                           WHERE ic.object_id = i.object_id AND ic.index_id = i.index_id AND ic.is_included_column = 1), N'') AS entry
                    FROM sys.indexes AS i
                    WHERE i.name IN (
                        N'IX_CaseTasks_State',
                        N'IX_CaseWorkflowEvents_CaseId_OccurredAtUtc_Id',
                        N'IX_DocumentContentCacheEntries_DocumentVersionId_Variant',
                        N'IX_DocumentOccurrences_CaseId_RecordedAtUtc_Id',
                        N'IX_DocumentVersions_CustodyStatus')
                ) AS indexes
                """));
        Assert.Equal(1, await database.ScalarAsync<int>(
            """
            SELECT COUNT(*)
            FROM sys.indexes
            WHERE object_id = OBJECT_ID(N'Cases')
              AND name = N'IX_Cases_AuditReference'
              AND is_unique = 1
              AND has_filter = 1
            """));
        Assert.Equal(1, await database.ScalarAsync<int>(
            """
            SELECT COUNT(*)
            FROM sys.indexes
            WHERE object_id = OBJECT_ID(N'Cases')
              AND name = N'IX_Cases_SequenceLineageId_Year_Sequence'
              AND is_unique = 1
              AND has_filter = 0
            """));
        Assert.Equal(1, await database.ScalarAsync<int>(
            "SELECT COUNT(*) FROM sys.tables WHERE name = N'CaseWorks'"));
        Assert.Equal(0, await database.ScalarAsync<int>(
            """
            SELECT COUNT(*)
            FROM [Cases] AS c
            WHERE NOT EXISTS (
                SELECT 1 FROM [CaseWorks] AS w
                WHERE w.[Id] = c.[Id] AND w.[CaseId] = c.[Id] AND w.[Kind] = N'primary')
            """));
        Assert.Equal(3, await database.ScalarAsync<int>(
            """
            SELECT COUNT(*)
            FROM sys.columns
            WHERE object_id = OBJECT_ID(N'CaseIntakeLinks')
              AND name IN (
                  N'ExpectedIntakeVersion',
                  N'AcceptanceCommandMaterialJson',
                  N'AcceptanceCommandFingerprint')
            """));
        Assert.Equal(1, await database.ScalarAsync<int>(
            "SELECT COUNT(*) FROM sys.tables WHERE name = N'CaseWorkflows'"));
        Assert.Equal(1, await database.ScalarAsync<int>(
            "SELECT COUNT(*) FROM sys.tables WHERE name = N'CaseWorkflowEvents'"));
        Assert.Equal(1, await database.ScalarAsync<int>(
            "SELECT COUNT(*) FROM sys.tables WHERE name = N'CaseDueWork'"));
        Assert.Equal(1, await database.ScalarAsync<int>(
            "SELECT COUNT(*) FROM sys.tables WHERE name = N'CaseManualChases'"));
        Assert.Equal(2, await database.ScalarAsync<int>(
            """
            SELECT COUNT(*) FROM sys.tables
            WHERE name IN (
                N'EditScopes',
                N'ContactPrincipalLinks')
            """));
        Assert.Equal(5, await database.ScalarAsync<int>(
            """
            SELECT COUNT(*) FROM sys.columns
            WHERE object_id = OBJECT_ID(N'Organizations')
              AND name IN (
                  N'Email', N'Telephone', N'Address',
                  N'Active', N'Postcode')
            """));
        Assert.Equal(3, await database.ScalarAsync<int>(
            """
            SELECT COUNT(*) FROM sys.columns
            WHERE object_id = OBJECT_ID(N'WorkflowConfigurations')
              AND name IN (N'RequireInstructions', N'RequireImages', N'ChaseIntervalDays')
            """));
        Assert.Equal(1, await database.ScalarAsync<int>(
            "SELECT COUNT(*) FROM sys.columns WHERE object_id = OBJECT_ID(N'Principals') AND name = N'ReportSendingRulesJson' AND is_nullable = 0"));
        Assert.Equal(1, await database.ScalarAsync<int>(
            "SELECT COUNT(*) FROM sys.columns WHERE object_id = OBJECT_ID(N'Cases') AND name = N'OriginIntakeReceiptId' AND is_nullable = 1"));
        Assert.Equal(7, await database.ScalarAsync<int>(
            """
            SELECT COUNT(*) FROM sys.columns
            WHERE object_id = OBJECT_ID(N'CaseDataSnapshots')
              AND is_nullable = 1
              AND name IN (
                  N'OriginIntakeReceiptId', N'OriginSourceChannel',
                  N'OriginExternalReceiptToken', N'OriginSourceHash',
                  N'OriginReceivedAtUtc', N'SourceReaderKey', N'SourceReaderVersion')
            """));
    }

    [Fact]
    public async Task EightConcurrentDistinctSourceIdentitiesPersistEightPreCaseDrafts()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();

        var records = await Task.WhenAll(Enumerable.Range(1, 8).Select(index =>
            database.StoreAsync(CreateDraft(index, IntakeDecision.CaseCreated))));

        Assert.Equal(8, records.Select(record => record.Id).Distinct().Count());
        Assert.All(records, record =>
        {
            Assert.NotNull(record.InstructionDraft);
        });
        Assert.Equal(8, await database.CountAsync("IntakeReceipts"));
        Assert.Equal(8, await database.CountAsync("InstructionDrafts"));
        Assert.Equal(8, await database.CountAsync("IntakeReceiptEvents"));
    }

    [Fact]
    public async Task EightConcurrentSameSourceIdentityCallsCreateOneReceiptAndDraft()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var draft = CreateDraft(1, IntakeDecision.CaseCreated);

        var records = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => database.StoreAsync(draft)));

        Assert.Single(records.Select(record => record.Id).Distinct());
        Assert.All(records, record =>
        {
            Assert.NotNull(record.InstructionDraft);
        });
        Assert.Equal(1, await database.CountAsync("IntakeReceipts"));
        Assert.Equal(1, await database.CountAsync("InstructionDrafts"));
        Assert.Equal(1, await database.CountAsync("IntakeReceiptEvents"));
    }

    [Fact]
    public async Task FailedReceiptEventInsertRollsBackReceiptAndTypedDraftBeforeRetry()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        await database.ExecuteAsync(
            "CREATE TRIGGER [FailReceiptEventInsert] ON [dbo].[IntakeReceiptEvents] INSTEAD OF INSERT AS " +
            "BEGIN THROW 51000, 'Deliberate integration-test receipt-event failure.', 1; END");
        var draft = CreateDraft(1, IntakeDecision.CaseCreated);

        await Assert.ThrowsAsync<DbUpdateException>(() => database.StoreAsync(draft));

        Assert.Equal(0, await database.CountAsync("IntakeReceipts"));
        Assert.Equal(0, await database.CountAsync("InstructionDrafts"));
        Assert.Equal(0, await database.CountAsync("IntakeReceiptEvents"));
        await database.ExecuteAsync("DROP TRIGGER [dbo].[FailReceiptEventInsert]");

        var retried = await database.StoreAsync(draft);

        Assert.NotNull(retried.InstructionDraft);
        Assert.Equal(1, await database.CountAsync("IntakeReceipts"));
        Assert.Equal(1, await database.CountAsync("InstructionDrafts"));
        Assert.Equal(1, await database.CountAsync("IntakeReceiptEvents"));
    }

    [Fact]
    public async Task ConfirmedDraftCannotCreateCaseOrReferenceCounterPersistence()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();

        var record = await database.StoreAsync(CreateDraft(1, IntakeDecision.CaseCreated));

        Assert.NotNull(record.InstructionDraft);
        Assert.Equal(1, await database.CountAsync("IntakeReceipts"));
        Assert.Equal(1, await database.CountAsync("IntakeReceiptEvents"));
        Assert.Equal(0, await database.CountAsync("Cases"));
        Assert.Equal(0, await database.CountAsync("CaseSequences"));
    }

    [Fact]
    public async Task DraftReceiptPersistsReceiptHistoryContents()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var draft = CreateDraft(1, IntakeDecision.CaseCreated);

        var record = await database.StoreAsync(draft);
        var receiptEvent = await database.ReadSingleReceiptEventAsync();

        Assert.Equal(record.Id, receiptEvent.IntakeReceiptId);
        Assert.Equal("intake_receipt_recorded", receiptEvent.EventType);
        Assert.Equal("LocalDB integration test", receiptEvent.Actor);
        Assert.Equal(FixedTime, receiptEvent.OccurredAtUtc);
        using var details = JsonDocument.Parse(receiptEvent.DetailsJson);
        Assert.Equal(1, details.RootElement.GetProperty("version").GetInt32());
        var data = details.RootElement.GetProperty("data");
        Assert.Equal("case_created", data.GetProperty("decision").GetString());
        Assert.Equal("manual_upload", data.GetProperty("sourceChannel").GetString());
        Assert.Equal(draft.SourceIdentity.ExternalReceiptToken,
            data.GetProperty("externalReceiptToken").GetString());
        Assert.False(data.TryGetProperty("caseReference", out _));
        Assert.False(data.TryGetProperty("caseCreationAuthorized", out _));
        Assert.Equal(draft.SourceHash, data.GetProperty("sourceHash").GetString());
    }

    [Fact]
    public async Task NeedsSortingFilterReturnsOnlyLiteralNeedsSortingReceipts()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        await database.StoreAsync(CreateDraft(1, IntakeDecision.NeedsSorting));
        await database.StoreAsync(CreateDraft(2, IntakeDecision.OcrRequired));
        await database.StoreAsync(CreateDraft(3, IntakeDecision.Unsupported));
        await database.StoreAsync(CreateDraft(4, IntakeDecision.TechnicalFailure));

        var result = await database.ListAsync(IntakeDecision.NeedsSorting);

        var receipt = Assert.Single(result);
        Assert.Equal(IntakeDecision.NeedsSorting, receipt.Decision);
        Assert.Equal("source-1.bin", receipt.SourceFileName);
    }

    [Fact]
    public async Task StandaloneAuditReportSurvivesTheReceiptRoundTrip()
    {
        // Regression for the Audit auto-create defect: the standalone Audit
        // report evaluation must survive the receipt persistence round-trip, or
        // the retry-from-durable-receipt replay records no Audit evidence and no
        // Audit case can ever mint. A real EF round-trip is required because the
        // unit test double returned the same in-memory object and hid this.
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var draft = CreateDraft(1, IntakeDecision.CaseCreated) with
        {
            MailClassificationDecision = MailClassificationResult.Classified(
                MailCategory.NewInstruction,
                [],
                "A standalone Audit instruction was identified.",
                "qdos-mail-classification",
                1,
                CaseType.Audit,
                new StandaloneAuditReportEvaluation(
                    "uploaded original.eml, attachment 1: original-report.pdf",
                    AuditAssessment.Repairable))
        };

        var stored = await database.StoreAsync(draft);
        var readBack = await database.GetReceiptAsync(stored.Id);

        Assert.NotNull(readBack);
        Assert.NotNull(readBack!.MailClassificationDecision);
        var report = readBack.MailClassificationDecision!.StandaloneAuditReport;
        Assert.NotNull(report);
        Assert.Equal(
            "uploaded original.eml, attachment 1: original-report.pdf",
            report!.AssetSourceLabel);
        Assert.Equal(AuditAssessment.Repairable, report.Assessment);
    }

    /// <summary>
    /// Several receipts are four statements, not four each: the receipts
    /// with their one-to-one parts, their Assets, their accepted Cases and
    /// their latest allocation attempts. The result follows the order asked,
    /// holds each receipt once and leaves out an id that has no receipt.
    /// </summary>
    [Fact]
    public async Task GetManyReadsReceiptsTogetherInTheOrderAskedAndSkipsWhatIsMissing()
    {
        var counter = new SqlStatementCounter();
        await using var database = await LocalDbTestDatabase.CreateAsync(
            configureDatabase: options => options.AddInterceptors(counter));
        var first = await database.StoreAsync(CreateDraft(1, IntakeDecision.CaseCreated));
        var second = await database.StoreAsync(CreateDraft(2, IntakeDecision.NeedsSorting));
        var third = await database.StoreAsync(CreateDraft(3, IntakeDecision.Unsupported));
        await using var scope = database.CreateAsyncScope();
        var queries = scope.ServiceProvider.GetRequiredService<IIntakeReceiptQueries>();
        counter.Reset();

        var receipts = await queries.GetManyAsync(
            [third.Id, first.Id, Guid.NewGuid(), third.Id, second.Id],
            CancellationToken.None);

        Assert.True(counter.Count <= 4, counter.Describe());
        Assert.Equal(new[] { third.Id, first.Id, second.Id }, receipts.Select(receipt => receipt.Id));
        foreach (var receipt in receipts)
        {
            var single = Assert.IsType<IntakeReceipt>(
                await queries.GetAsync(receipt.Id, CancellationToken.None));
            Assert.Equal(single.SourceFileName, receipt.SourceFileName);
            Assert.Equal(single.Decision, receipt.Decision);
            Assert.Equal(single.Version, receipt.Version);
            Assert.Equal(single.AssetRecords.Count, receipt.AssetRecords.Count);
        }

        counter.Reset();
        Assert.Empty(await queries.GetManyAsync([Guid.NewGuid()], CancellationToken.None));
        Assert.Equal(1, counter.Count);
    }

    private static IntakeReceiptDraft CreateDraft(
        int id,
        IntakeDecision decision) => new(
        $"source-{id}.bin",
        "application/octet-stream",
        id,
        id.ToString("X64", CultureInfo.InvariantCulture),
        new(IntakeSourceChannel.ManualUpload, id.ToString("x32", CultureInfo.InvariantCulture)),
        FixedTime,
        FixedTime,
        "LocalDB integration test",
        decision,
        $"{decision} integration-test decision",
        [new(IntakeEvidenceSource.SystemDefault, IntakeEvidenceStrength.Weak, IntakeEvidenceFinding.Information,
            "integration-test", "Persistence boundary evidence")],
        [new("Date of incident", "2031-05-06", [], false, false)],
        decision == IntakeDecision.CaseCreated
            ? new("QDOS", null, null, null, null, null, null, null, new DateOnly(2031, 5, 6), null)
            : null,
        [],
        null,
        null,
        "controlled_test_reader",
        "1",
        decision == IntakeDecision.CaseCreated ? QdosInstructionExtractionPolicy.Key : null,
        decision == IntakeDecision.CaseCreated ? QdosInstructionExtractionPolicy.Version : null);
}

/// <summary>
/// Where a disposable test database's schema came from.
/// </summary>
internal enum LocalDbSchemaOrigin
{
    /// <summary>No migration was applied.</summary>
    Empty,

    /// <summary>The migration stream was applied to this database.</summary>
    Migrated,

    /// <summary>The once-per-run migrated template was restored.</summary>
    Template
}

internal sealed class LocalDbTestDatabase : IAsyncDisposable
{
    internal const string Prefix = "Pegasus_Test_";

    /// <summary>
    /// How long a database-lifecycle statement may take.
    /// </summary>
    /// <remarks>
    /// CREATE, RESTORE, BACKUP and DROP all queue behind one another on the
    /// instance, so with test classes running in parallel the 30-second
    /// default turns load into a failure that looks like a timeout. One
    /// number, because they contend for the same thing.
    /// </remarks>
    internal const int LifecycleCommandTimeoutSeconds = 300;

    /// <summary>
    /// Overrides the data source for the SQL Server instance these tests use.
    /// </summary>
    /// <remarks>
    /// SQL Server Express LocalDB exists only on Windows. Leaving this unset
    /// keeps the Windows default exactly as it was; setting it lets a Linux
    /// workstation point the same tests at a SQL Server container. The engine,
    /// migration stream and assertions are identical either way.
    /// </remarks>
    private const string DataSourceVariable = "PEGASUS_TEST_SQL_DATASOURCE";
    private const string UserVariable = "PEGASUS_TEST_SQL_USER";
    private const string PasswordVariable = "PEGASUS_TEST_SQL_PASSWORD";

    private readonly ServiceProvider services;
    private bool disposed;

    private static string BuildConnectionString(string databaseName)
    {
        var dataSource = Environment.GetEnvironmentVariable(DataSourceVariable);
        var builder = new SqlConnectionStringBuilder
        {
            InitialCatalog = databaseName,
            // Four parallel collections (xunit.runner.json) drive DDL against
            // one LocalDB instance, so an ordinary open queues behind it: CI
            // measured 13999-14014 ms against the previous 15s budget. 60s
            // clears that and still fails a wedged instance inside the
            // 20-minute job timeout.
            ConnectTimeout = 60,
            MultipleActiveResultSets = true
        };

        if (string.IsNullOrWhiteSpace(dataSource))
        {
            builder.DataSource = @"(localdb)\MSSQLLocalDB";
            builder.IntegratedSecurity = true;
            builder.Encrypt = false;
            return builder.ConnectionString;
        }

        builder.DataSource = dataSource;
        var user = Environment.GetEnvironmentVariable(UserVariable);
        var password = Environment.GetEnvironmentVariable(PasswordVariable);
        if (string.IsNullOrWhiteSpace(user) || string.IsNullOrWhiteSpace(password))
        {
            throw new InvalidOperationException(
                $"{DataSourceVariable} is set, so {UserVariable} and {PasswordVariable} are also required.");
        }

        builder.UserID = user;
        builder.Password = password;
        builder.IntegratedSecurity = false;
        // The container presents a self-signed certificate.
        builder.Encrypt = true;
        builder.TrustServerCertificate = true;
        return builder.ConnectionString;
    }

    private LocalDbTestDatabase(
        string databaseName,
        Action<DbContextOptionsBuilder>? configureDatabase,
        Func<IServiceProvider, string>? localArtifactRootFactory,
        Action<IServiceCollection>? configureServices)
    {
        DatabaseName = databaseName;
        ConnectionString = BuildConnectionString(databaseName);

        var serviceCollection = new ServiceCollection();
        serviceCollection.AddPegasusInfrastructure(
            (_, options) =>
            {
                options.UseSqlServer(ConnectionString);
                configureDatabase?.Invoke(options);
            },
            localArtifactRootFactory);
        // This database harness has no queue transport. Production composition
        // supplies the mandatory publishers; persistence tests replace only that
        // transport boundary while exercising the durable outbox state.
        serviceCollection.AddScoped<ICommittedIntakeWorkPublisher, DiscardingCommittedWorkPublisher>();
        serviceCollection.AddScoped<ICommittedExternalWorkPublisher, DiscardingCommittedWorkPublisher>();
        configureServices?.Invoke(serviceCollection);
        services = serviceCollection.BuildServiceProvider(validateScopes: true);
    }

    public string DatabaseName { get; }

    public string ConnectionString { get; }

    /// <summary>
    /// How this database got its schema. A test that means to exercise the
    /// template must assert this, or a broken template is a slow pass.
    /// </summary>
    public LocalDbSchemaOrigin SchemaOrigin { get; private set; } = LocalDbSchemaOrigin.Empty;

    public SqlConnection CreateConnection() => new(ConnectionString);

    public AsyncServiceScope CreateAsyncScope() => services.CreateAsyncScope();

    public static async Task<LocalDbTestDatabase> CreateAsync(
        bool migrate = true,
        Action<DbContextOptionsBuilder>? configureDatabase = null,
        Func<IServiceProvider, string>? localArtifactRootFactory = null,
        Action<IServiceCollection>? configureServices = null,
        bool useTemplate = true)
    {
        var database = new LocalDbTestDatabase(
            Prefix + Guid.NewGuid().ToString("N"),
            configureDatabase,
            localArtifactRootFactory,
            configureServices);
        try
        {
            // An unmigrated database is what several tests are about, so the
            // template is only ever a substitute for migrating.
            var template = migrate && useTemplate
                ? await LocalDbTemplateDatabase.GetAsync()
                : null;
            if (template is not null)
            {
                await database.RestoreFromTemplateAsync(template);
                database.SchemaOrigin = LocalDbSchemaOrigin.Template;
                return database;
            }

            await database.CreateEmptyDatabaseAsync();
            if (migrate)
            {
                await database.MigrateAsync();
                await database.SetCaseReferenceSuffixAsync(enabled: false);
                database.SchemaOrigin = LocalDbSchemaOrigin.Migrated;
            }

            return database;
        }
        catch
        {
            await database.DisposeAsync();
            throw;
        }
    }

    public async Task MigrateAsync()
    {
        await using var context = await CreateContextAsync();
        await context.Database.MigrateAsync();
    }

    public async Task<PegasusDbContext> CreateContextAsync()
    {
        var factory = services.GetRequiredService<IDbContextFactory<PegasusDbContext>>();
        return await factory.CreateDbContextAsync();
    }

    public async Task<IntakeReceipt> StoreAsync(IntakeReceiptDraft draft)
    {
        await using var scope = services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<IIntakeReceiptStore>()
            .StoreAsync(draft, CancellationToken.None);
    }

    public async Task<IntakeReceipt?> GetReceiptAsync(Guid id)
    {
        await using var scope = services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<IIntakeReceiptQueries>()
            .GetAsync(id, CancellationToken.None);
    }

    public async Task<IReadOnlyList<IntakeReceiptSummary>> ListAsync(IntakeDecision decision)
    {
        await using var scope = services.CreateAsyncScope();
        return (await scope.ServiceProvider.GetRequiredService<IIntakeReceiptQueries>()
            .ListByCursorAsync(decision, null, 100, CancellationToken.None)).Items;
    }

    public Task<int> CountAsync(string tableName)
    {
        var allowed = tableName switch
        {
            "IntakeReceipts" or "InstructionDrafts" or "IntakeReceiptEvents"
                or "Cases" or "CaseSequences" => tableName,
            _ => throw new ArgumentOutOfRangeException(nameof(tableName))
        };
        return ScalarAsync<int>($"SELECT COUNT(*) FROM [{allowed}]");
    }

    public async Task<T> ScalarAsync<T>(string commandText)
    {
        await using var connection = CreateConnection();
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = commandText;
        var value = await command.ExecuteScalarAsync();
        Assert.NotNull(value);
        return value is T result
            ? result
            : (T)Convert.ChangeType(value, typeof(T), CultureInfo.InvariantCulture);
    }

    /// <summary>
    /// The temporary Case/PO suffix switch. Production ships it on, but
    /// the suite's databases start with it off, and so the template does
    /// too: the references the suite asserts are the permanent form, and only
    /// the suffix's own tests switch it on.
    /// </summary>
    public Task SetCaseReferenceSuffixAsync(bool enabled) =>
        ExecuteAsync(
            $"""
            MERGE [SendToAiControl] AS [target]
            USING (SELECT N'{SendToAiControlEntity.CaseReferenceSuffixId}' AS [Id]) AS [source]
            ON [target].[Id] = [source].[Id]
            WHEN MATCHED THEN UPDATE SET [Enabled] = {(enabled ? 1 : 0)}
            WHEN NOT MATCHED THEN INSERT ([Id], [Enabled], [Version]) VALUES ([source].[Id], {(enabled ? 1 : 0)}, 0);
            """);

    public async Task ExecuteAsync(string commandText)
    {
        await using var connection = new SqlConnection(ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = commandText;
        await command.ExecuteNonQueryAsync();
    }

    /// <summary>
    /// Runs <paramref name="work"/> on a connection of its own whose session
    /// impersonates the database user <paramref name="userName"/>, and reverts
    /// before the connection closes.
    /// </summary>
    /// <remarks>
    /// <see cref="ConnectionString"/> has MARS on, and SQL Server refuses a
    /// session-level EXECUTE AS or REVERT while another request is still
    /// active on the session, which only MARS allows (issue #1986).
    /// Production has no MARS, so this connection has none either. It is not
    /// pooled, so a session is never returned to a pool while impersonating.
    /// </remarks>
    public async Task<T> AsDatabaseUserAsync<T>(
        string userName,
        Func<SqlConnection, Task<T>> work,
        CancellationToken cancellationToken = default)
    {
        var builder = new SqlConnectionStringBuilder(ConnectionString)
        {
            MultipleActiveResultSets = false,
            Pooling = false
        };
        await using var connection = new SqlConnection(builder.ConnectionString);
        await connection.OpenAsync(cancellationToken);
        await using var impersonation = connection.CreateCommand();
        impersonation.CommandText =
            $"EXECUTE AS USER = N'{userName.Replace("'", "''", StringComparison.Ordinal)}';";
        await impersonation.ExecuteNonQueryAsync(cancellationToken);
        try
        {
            return await work(connection);
        }
        finally
        {
            impersonation.CommandText = "REVERT;";
            await impersonation.ExecuteNonQueryAsync(CancellationToken.None);
        }
    }

    /// <summary>
    /// Runs <paramref name="work"/> as the database user
    /// <paramref name="userName"/>, as the overload that returns a value does.
    /// </summary>
    public Task AsDatabaseUserAsync(
        string userName,
        Func<SqlConnection, Task> work,
        CancellationToken cancellationToken = default) =>
        AsDatabaseUserAsync(
            userName,
            async connection =>
            {
                await work(connection);
                return true;
            },
            cancellationToken);

    public async Task<PersistedReceiptEvent> ReadSingleReceiptEventAsync()
    {
        await using var connection = new SqlConnection(ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText =
            "SELECT IntakeReceiptId, EventType, Actor, OccurredAtUtc, DetailsJson FROM IntakeReceiptEvents";
        await using var reader = await command.ExecuteReaderAsync();
        Assert.True(await reader.ReadAsync());
        var result = new PersistedReceiptEvent(
            reader.GetGuid(0),
            reader.GetString(1),
            reader.GetString(2),
            reader.GetFieldValue<DateTimeOffset>(3),
            reader.GetString(4));
        Assert.False(await reader.ReadAsync());
        return result;
    }

    public async ValueTask DisposeAsync()
    {
        if (disposed)
        {
            return;
        }

        disposed = true;
        await services.DisposeAsync();
        ValidateExactDisposableName(DatabaseName);

        await using var connection = new SqlConnection(MasterConnectionString());
        await connection.OpenAsync();
        await using (var drop = connection.CreateCommand())
        {
            drop.CommandText =
                $"IF DB_ID(@databaseName) IS NOT NULL BEGIN " +
                $"ALTER DATABASE [{DatabaseName}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; " +
                $"DROP DATABASE [{DatabaseName}]; END";
            drop.Parameters.AddWithValue("@databaseName", DatabaseName);
            drop.CommandTimeout = LifecycleCommandTimeoutSeconds;

            // CI hit 5061 here -- "a lock could not be placed ... Try again
            // later" -- with a parallel collection holding the instance.
            // Retry is the documented remedy; 10s of backoff, then the fifth
            // attempt rethrows.
            const int lockNotPlacedErrorNumber = 5061;
            const int maximumAttempts = 5;
            for (var attempt = 1; ; attempt++)
            {
                try
                {
                    await drop.ExecuteNonQueryAsync();
                    break;
                }
                catch (SqlException exception)
                    when (exception.Number == lockNotPlacedErrorNumber
                        && attempt < maximumAttempts)
                {
                    await Task.Delay(TimeSpan.FromSeconds(attempt));
                }
            }
        }

        await using var verify = connection.CreateCommand();
        verify.CommandText = "SELECT DB_ID(@databaseName)";
        verify.Parameters.AddWithValue("@databaseName", DatabaseName);
        Assert.Equal(DBNull.Value, await verify.ExecuteScalarAsync());
    }

    private async Task CreateEmptyDatabaseAsync()
    {
        ValidateExactDisposableName(DatabaseName);
        await using var connection = new SqlConnection(MasterConnectionString());
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = $"CREATE DATABASE [{DatabaseName}]";
        command.CommandTimeout = LifecycleCommandTimeoutSeconds;
        await command.ExecuteNonQueryAsync();
        // Azure SQL Database has read-committed snapshot on by default and
        // LocalDB has it off. The template is created here too, so
        // every restore carries the setting.
        command.CommandText = $"ALTER DATABASE [{DatabaseName}] SET READ_COMMITTED_SNAPSHOT ON";
        await command.ExecuteNonQueryAsync();
    }

    private async Task RestoreFromTemplateAsync(LocalDbTemplateSnapshot template)
    {
        // The restore creates the database, so it carries the same name guard
        // the create path carries.
        ValidateExactDisposableName(DatabaseName);
        await using var connection = new SqlConnection(MasterConnectionString());
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText =
            $"RESTORE DATABASE [{DatabaseName}] FROM DISK = @backupPath WITH " +
            "MOVE @dataLogicalName TO @dataFile, MOVE @logLogicalName TO @logFile, RECOVERY";
        command.Parameters.AddWithValue("@backupPath", template.BackupPath);
        command.Parameters.AddWithValue("@dataLogicalName", template.DataLogicalName);
        command.Parameters.AddWithValue(
            "@dataFile",
            LocalDbTemplateDatabase.Combine(template.DataDirectory, DatabaseName + ".mdf"));
        command.Parameters.AddWithValue("@logLogicalName", template.LogLogicalName);
        command.Parameters.AddWithValue(
            "@logFile",
            LocalDbTemplateDatabase.Combine(template.DataDirectory, DatabaseName + "_log.ldf"));
        command.CommandTimeout = LifecycleCommandTimeoutSeconds;
        await command.ExecuteNonQueryAsync();
    }

    internal static string MasterConnectionString() => BuildConnectionString("master");

    /// <summary>
    /// The exact shape of a disposable test database's name.
    /// </summary>
    /// <remarks>
    /// One definition, because every create, restore, and drop is guarded by
    /// it. Anything failing this rule belongs to someone else and is never
    /// touched.
    /// </remarks>
    internal static bool IsDisposableName(string databaseName) =>
        databaseName.StartsWith(Prefix, StringComparison.Ordinal)
        && databaseName.Length == Prefix.Length + 32
        && Guid.TryParseExact(databaseName[Prefix.Length..], "N", out _);

    private static void ValidateExactDisposableName(string databaseName) =>
        Assert.True(
            IsDisposableName(databaseName),
            $"'{databaseName}' is not a disposable test database name.");
}

/// <summary>
/// Contexts over one connection the caller has already opened and still owns,
/// so every store transaction runs in that connection's session: the
/// impersonated session <see cref="LocalDbTestDatabase"/> runs a database user's work on.
/// </summary>
internal sealed class ConnectedContextFactory(SqlConnection connection) : IDbContextFactory<PegasusDbContext>
{
    private readonly DbContextOptions<PegasusDbContext> options =
        new DbContextOptionsBuilder<PegasusDbContext>().UseSqlServer(connection).Options;

    public PegasusDbContext CreateDbContext() => new(options);
}

internal sealed record PersistedReceiptEvent(
    Guid IntakeReceiptId,
    string EventType,
    string Actor,
    DateTimeOffset OccurredAtUtc,
    string DetailsJson);
