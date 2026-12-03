using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Pegasus.Infrastructure.Persistence.Migrations;

/// <summary>
/// Moves production's three live Garage authorisation and invoice Audits
/// (a.ULA26001-p, a.ULA26003-p and a.ULA26004-p) onto the initial report
/// flow, and takes the United Legal Assistance Bodyshop Pricing Guide pages
/// out of every Case's images (operator, 2 December 2026).
///
/// Before the flow existed staff retyped a file as Repair invoice to unblock
/// Generate, sent the report and held the Case by hand. The rows that
/// workaround left are named here by their production ids, read on 2 December
/// 2026, so a database that does not hold them is not changed by that part:
/// only for a Case still held by hand, with its garage authorised: its sent
/// report becomes an initial report, the Sent item retained for it stops being
/// Report sent evidence and its poll outcome reads unmatched (as the Sent Items
/// poll now records an initial report), its send gains the History line an
/// initial send leaves, its retyped file becomes a CE estimate,
/// and its hold becomes the repair invoice hold over With Engineer, with any
/// held chase stopped. A Case staff have moved on is left alone, whole. The
/// pictures are named by the SHA-256 of their bytes and removed as Remove
/// file removes a file, on whichever Case holds one; the report of a Case
/// either part changes goes stale, as it does after the same change by hand.
///
/// Non-additive: it rewrites and deletes stored rows, so it runs on the
/// destructive route and is forward-only once it has begun. Every statement
/// is guarded by the state it changes, so a second run changes nothing.
/// </summary>
[DbContext(typeof(PegasusDbContext))]
[Migration("20261203200000_LiveGarageAuditsMoveToTheInitialReportFlow")]
public partial class LiveGarageAuditsMoveToTheInitialReportFlow : Migration
{
    /// <summary>The History event of a converted Case; its label is the reason.</summary>
    internal const string ConvertedEventType = "case_moved_to_initial_report_flow";

    internal const string ConvertedReason = "Moved to the initial report flow.";

    /// <summary>The reason a removed picture's History line gives.</summary>
    internal const string PictureRemovedReason = "Non-vehicle image removed.";

    internal const string ConversionSql = """
        DECLARE @now datetimeoffset = TODATETIMEOFFSET(SYSUTCDATETIME(), 0);
        DECLARE @actor nvarchar(200) = N'initial-report-conversion';

        -- The three live Cases, while each is still held by hand with its
        -- garage authorised and has not been converted.
        DECLARE @converted TABLE (CaseId uniqueidentifier PRIMARY KEY);
        INSERT INTO @converted (CaseId)
        SELECT c.[Id]
        FROM [Cases] AS c
        INNER JOIN [CaseWorkflows] AS w ON w.[CaseId] = c.[Id]
        WHERE c.[Reference] IN (N'a.ULA26001-p', N'a.ULA26003-p', N'a.ULA26004-p')
            AND c.[AuditWorkflow] = N'garage_authorisation_and_invoice'
            AND w.[State] = N'Held'
            AND w.[HeldAtUtc] IS NOT NULL
            AND w.[HoldAwaitsRepairInvoice] = 0
            AND w.[GarageAuthorisedAtUtc] IS NOT NULL
            AND w.[AssignedEngineerId] IS NOT NULL
            AND NOT EXISTS (
                SELECT 1 FROM [CaseWorkflowEvents] AS e
                WHERE e.[CaseId] = c.[Id] AND e.[EventType] = N'case_moved_to_initial_report_flow');

        -- The two reports sent before the invoice are initial reports.
        UPDATE [CaseReportGenerations]
        SET [IsInitial] = 1
        WHERE [Id] IN ('a26be25a-a2f8-4cc8-8f4f-5b5424a5075e', '73ee5379-1c5f-4610-83a6-775843381d68')
            AND [IsInitial] = 0
            AND [CaseId] IN (SELECT CaseId FROM @converted);

        -- Their Sent items are not Report sent evidence.
        DECLARE @evidence TABLE (Id uniqueidentifier PRIMARY KEY);
        INSERT INTO @evidence (Id)
        SELECT e.[Id]
        FROM [CaseReportSentEvidence] AS e
        INNER JOIN (VALUES
            (CAST('a3a7f1c7-40b5-3f5e-aa58-260f7313970e' AS uniqueidentifier), N'a.ULA26003-p'),
            (CAST('4cb149db-9f4c-da38-3963-3340b6a35af7' AS uniqueidentifier), N'a.ULA26004-p'))
            AS named (EvidenceId, Reference) ON named.EvidenceId = e.[Id]
        INNER JOIN [Cases] AS c ON c.[Reference] = named.Reference
        WHERE c.[Id] IN (SELECT CaseId FROM @converted);

        -- The Sent Items poll's stored outcomes for them read as it records
        -- an initial report's Sent item, so a re-presented item still matches.
        UPDATE [ApprovedSentPollOutcomes]
        SET [OutcomeKind] = N'Unmatched', [RelatedEvidenceId] = NULL, [FailureCode] = NULL
        WHERE [RelatedEvidenceId] IN (SELECT Id FROM @evidence);

        UPDATE [CaseWorks] SET [ReportSentEvidenceId] = NULL
        WHERE [ReportSentEvidenceId] IN (SELECT Id FROM @evidence);
        UPDATE [CaseWorkflows] SET [ReportSentEvidenceId] = NULL, [ConcurrencyToken] = NEWID()
        WHERE [ReportSentEvidenceId] IN (SELECT Id FROM @evidence);
        DELETE FROM [CaseReportSentEvidence] WHERE [Id] IN (SELECT Id FROM @evidence);

        -- The files retyped as Repair invoice to unblock Generate hold the
        -- authorised figures: CE estimates.
        UPDATE [DocumentOccurrences]
        SET [SemanticRole] = N'CeEstimate'
        WHERE [Id] IN (
                '347f4856-2faf-403b-869c-f1bb42e18c04',
                'd6e3f49d-f140-4bec-a1a5-4d3c3fc6634d',
                '62c2e754-8100-4a8b-bfa4-1737bedead9c')
            AND [SemanticRole] = N'RepairInvoice'
            AND [CaseId] IN (SELECT CaseId FROM @converted);

        -- A converted Case's sent report is an initial report now, so its send
        -- has the History line an initial send leaves, in the sender's name
        -- at the time it was sent: one line and one version, under the key
        -- the send's own line takes, so that send is never recorded again.
        DECLARE @sent TABLE (CaseId uniqueidentifier PRIMARY KEY, SendId uniqueidentifier NOT NULL);
        INSERT INTO @sent (CaseId, SendId)
        SELECT g.[CaseId], m.[Id]
        FROM [StaffMailSendOperations] AS m
        INNER JOIN [CaseReportGenerations] AS g
            ON g.[Id] = m.[ContextId] OR g.[Id] = m.[SecondContextId]
        WHERE m.[Id] IN (
                '3c96573c-1627-446b-b87c-b640ace2566b',
                'dd965b65-3630-4c47-8ffe-06eb1d8f8566')
            AND m.[Purpose] = N'CaseReport'
            AND m.[State] IN (N'Submitted', N'Sent')
            AND g.[IsInitial] = 1
            AND g.[CaseId] IN (SELECT CaseId FROM @converted);

        INSERT INTO [CaseWorkflowEvents] (
            [Id], [CaseId], [EventType], [OperationKey], [RequestHash], [ActorKind], [ActorSubjectId],
            [ActorRolesJson], [Reason], [OccurredAtUtc], [BeforeVersion], [AfterVersion])
        SELECT NEWID(), w.[CaseId], N'initial_report_sent', keyed.OperationKey,
            keyed.OperationKey, m.[ActorKind], m.[ActorSubjectId],
            ISNULL((
                SELECT TOP (1) h.[ActorRolesJson]
                FROM [ActionHistory] AS h
                WHERE h.[AggregateType] = N'StaffMailSend'
                    AND h.[AggregateId] = LOWER(CONVERT(nvarchar(36), m.[Id]))
                    AND h.[EventKind] = N'staff-mail-prepared'), N'[]'),
            N'Initial report sent.', ISNULL(m.[ProviderSentAtUtc], @now), w.[Version], w.[Version] + 1
        FROM @sent AS s
        INNER JOIN [CaseWorkflows] AS w ON w.[CaseId] = s.CaseId
        INNER JOIN [StaffMailSendOperations] AS m ON m.[Id] = s.SendId
        CROSS APPLY (SELECT N'initial-report-sent:'
            + LOWER(REPLACE(CONVERT(nvarchar(36), m.[Id]), N'-', N'')) AS OperationKey) AS keyed;

        UPDATE [CaseWorkflows]
        SET [Version] = [Version] + 1, [ConcurrencyToken] = NEWID()
        WHERE [CaseId] IN (SELECT CaseId FROM @sent);

        -- Each hold is the repair invoice hold, over With Engineer: one line
        -- of History and one version. A sent Case's line carries the key the
        -- send's own hold would, so that send never holds the Case again.
        INSERT INTO [CaseWorkflowEvents] (
            [Id], [CaseId], [EventType], [OperationKey], [RequestHash], [ActorKind], [ActorSubjectId],
            [ActorRolesJson], [Reason], [OccurredAtUtc], [BeforeVersion], [AfterVersion])
        SELECT NEWID(), w.[CaseId], N'case_moved_to_initial_report_flow', keyed.OperationKey,
            keyed.OperationKey, N'SystemWorker', @actor, N'[]',
            N'Moved to the initial report flow.', @now, w.[Version], w.[Version] + 1
        FROM [CaseWorkflows] AS w
        INNER JOIN [Cases] AS c ON c.[Id] = w.[CaseId]
        CROSS APPLY (SELECT CASE c.[Reference]
            WHEN N'a.ULA26003-p' THEN N'repair-invoice-hold:3c96573c1627446bb87cb640ace2566b'
            WHEN N'a.ULA26004-p' THEN N'repair-invoice-hold:dd965b6536304c478ffe06eb1d8f8566'
            ELSE N'initial-report-conversion' END AS OperationKey) AS keyed
        WHERE w.[CaseId] IN (SELECT CaseId FROM @converted);

        UPDATE [CaseWorkflows]
        SET [PreHoldState] = N'ReportPreparation',
            [HoldReason] = N'Awaiting repair invoice',
            [HoldAwaitsRepairInvoice] = 1,
            [Version] = [Version] + 1,
            [ConcurrencyToken] = NEWID()
        WHERE [CaseId] IN (SELECT CaseId FROM @converted);

        -- A hold placed from Not ready kept its chase; over With Engineer
        -- there is none, so it stops.
        UPDATE [CaseDueWork]
        SET [State] = N'Stopped',
            [NextChaseAtUtc] = NULL,
            [NextChaseAtUtcTicks] = NULL,
            [HeldAtUtc] = NULL,
            [RemainingChaseIntervalTicks] = NULL,
            [Version] = [Version] + 1,
            [ConcurrencyToken] = NEWID()
        WHERE [CaseId] IN (SELECT CaseId FROM @converted) AND [State] = N'Held';

        -- The Bodyshop Pricing Guide pages filed as Case images, by the
        -- SHA-256 of their bytes: removed as Remove file removes a file, one
        -- line of History and one version each.
        DECLARE @pictures TABLE (
            OccurrenceId uniqueidentifier PRIMARY KEY,
            VersionId uniqueidentifier NOT NULL,
            CaseId uniqueidentifier NOT NULL,
            Step bigint NOT NULL);
        INSERT INTO @pictures (OccurrenceId, VersionId, CaseId, Step)
        SELECT o.[Id], v.[Id], o.[CaseId],
            ROW_NUMBER() OVER (PARTITION BY o.[CaseId] ORDER BY o.[RecordedAtUtc], o.[Id])
        FROM [DocumentOccurrences] AS o
        INNER JOIN [DocumentVersions] AS v ON v.[Id] = o.[VersionId]
        INNER JOIN [CaseWorkflows] AS w ON w.[CaseId] = o.[CaseId]
        WHERE o.[SemanticRole] = N'Image'
            AND v.[IsLogicallyRemoved] = 0
            AND LOWER(v.[Sha256]) IN (
                N'7018199b282e5e69cf81f19e0c22d08c8e0b1cf8b3feb475c87a6fc17a9f0c52',
                N'e2c1969c98755f85ed7b0708359e3cb031bdb1bf1659c3cdcd5c6a7570e3815b',
                N'f2033d2a8c5984b557872f8fa9f2e1c88822377ad6754b2419567a8c0514c761',
                N'10e239f1cd4de77c64d2b37473d9091bad5e7687453054e8f876bc15b284dd6b');

        INSERT INTO [CaseWorkflowEvents] (
            [Id], [CaseId], [EventType], [OperationKey], [RequestHash], [ActorKind], [ActorSubjectId],
            [ActorRolesJson], [Reason], [OccurredAtUtc], [BeforeVersion], [AfterVersion])
        SELECT NEWID(), p.CaseId, N'case_document_removed',
            N'non-vehicle-image-removed:' + LOWER(REPLACE(CONVERT(nvarchar(36), p.OccurrenceId), N'-', N'')),
            N'non-vehicle-image-removed:' + LOWER(REPLACE(CONVERT(nvarchar(36), p.OccurrenceId), N'-', N'')),
            N'SystemWorker', @actor, N'[]', N'Non-vehicle image removed.', @now,
            w.[Version] + p.Step - 1, w.[Version] + p.Step
        FROM @pictures AS p
        INNER JOIN [CaseWorkflows] AS w ON w.[CaseId] = p.CaseId;

        UPDATE v
        SET v.[IsLogicallyRemoved] = 1,
            v.[IsCurrent] = 0,
            v.[RemovalReason] = N'Non-vehicle image removed.',
            v.[RemovalOperationKey] =
                N'non-vehicle-image-removed:' + LOWER(REPLACE(CONVERT(nvarchar(36), p.OccurrenceId), N'-', N''))
        FROM [DocumentVersions] AS v
        INNER JOIN @pictures AS p ON p.VersionId = v.[Id];

        UPDATE w
        SET w.[Version] = w.[Version] + removed.Pictures, w.[ConcurrencyToken] = NEWID()
        FROM [CaseWorkflows] AS w
        INNER JOIN (SELECT CaseId, COUNT(*) AS Pictures FROM @pictures GROUP BY CaseId) AS removed
            ON removed.CaseId = w.[CaseId];

        -- A Case either part changed has a changed source: its current
        -- report goes stale with the line every stale report records.
        DECLARE @stale TABLE (
            GenerationId uniqueidentifier PRIMARY KEY,
            CaseId uniqueidentifier NOT NULL,
            SnapshotHash nvarchar(64) NOT NULL,
            OperationKey nvarchar(100) NOT NULL);
        INSERT INTO @stale (GenerationId, CaseId, SnapshotHash, OperationKey)
        SELECT g.[Id], g.[CaseId], RTRIM(g.[SnapshotHash]),
            COALESCE(
                LEFT(JSON_VALUE(g.[SnapshotJson], '$.operationKey'), 100),
                LOWER(REPLACE(CONVERT(nvarchar(36), g.[Id]), N'-', N'')))
        FROM [CaseReportGenerations] AS g
        WHERE g.[SupersededById] IS NULL
            AND g.[State] <> N'Stale'
            AND g.[WorkId] = COALESCE(
                (SELECT TOP (1) k.[Id] FROM [CaseWorks] AS k WHERE k.[CaseId] = g.[CaseId] AND k.[Kind] = N'audit'),
                g.[CaseId])
            AND (g.[CaseId] IN (SELECT CaseId FROM @converted) OR g.[CaseId] IN (SELECT CaseId FROM @pictures));

        INSERT INTO [ActionHistory] (
            [Id], [AggregateType], [AggregateId], [EventKind], [ActorKind], [ActorSubjectId], [ActorRolesJson],
            [OccurredAtUtc], [Outcome], [CorrelationId], [Reason], [AfterJson], [PolicyVersion])
        SELECT NEWID(), N'case', LOWER(CONVERT(nvarchar(36), s.CaseId)), N'case_report_generation_stale',
            N'SystemWorker', N'case_report_generation/v1', N'[]', @now, N'Succeeded', s.OperationKey,
            N'source_documents_changed',
            N'{"generationId":"' + LOWER(CONVERT(nvarchar(36), s.GenerationId))
                + N'","snapshotHash":"' + s.SnapshotHash
                + N'","reasonCode":"source_documents_changed"}',
            N'case_report_generation/v1'
        FROM @stale AS s;

        UPDATE [CaseReportGenerations]
        SET [State] = N'Stale'
        WHERE [Id] IN (SELECT GenerationId FROM @stale);
        """;

    protected override void Up(MigrationBuilder migrationBuilder)
    {
        if (ActiveProvider == "Microsoft.EntityFrameworkCore.SqlServer")
        {
            migrationBuilder.Sql(ConversionSql);
        }
    }

    protected override void Down(MigrationBuilder migrationBuilder) =>
        throw new NotSupportedException(
            "The conversion of the live Garage authorisation and invoice Audits is forward-only: restore the "
            + "database to the point recorded before the release instead.");
}
