using System.Net;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Pegasus.Core.Cases;
using Pegasus.Core.Intake;
using Pegasus.Core.Workflow;
using Pegasus.Infrastructure.Persistence;
using Pegasus.Web.Mcp;
using static Pegasus.IntegrationTests.AutomationMcpTestSupport;

namespace Pegasus.IntegrationTests;

/// <summary>
/// Queue and intake caller evidence for the Automation Actor's casework
/// parity: reading and accepting a received item, creating a Case
/// directly and dismissing a Work Centre record, through the gated /mcp host
/// and the same Core commands as staff. Unidentified reopen and close are in
/// <see cref="AutomationIntakeSubmitIngressTests"/>, Triage assignment and
/// notes in <see cref="AutomationIntakeParityIngressTests"/>, mail in
/// <see cref="AutomationMailIngressTests"/> and AI jobs in
/// <see cref="AutomationAiJobIngressTests"/>.
/// </summary>
[Trait("Category", "SqlServer")]
public sealed class AutomationQueueIngressTests
{
    [Fact]
    public async Task TheActorReadsAndAcceptsAReceivedItem()
    {
        using var factory = new IntakeWebApplicationFactory(TimeProvider.System);
        using var mcpFactory = WithAutomationMcp(factory);
        _ = await SeedAcceptedCaseAsync(mcpFactory);
        var receipt = await AllocationTestData.StoreDefinitiveReceiptAsync(
            mcpFactory.Services,
            CaseType.Inspection,
            QdosPrincipal.Code);
        using var client = mcpFactory.CreateClient();
        var token = await RequestTokenAsync(client, "automation.intake");

        long version;
        using (var response = await PostMcpAsync(client, token, ToolCallPayload(1, "pegasus_intake_get", new { receiptId = receipt.Id })))
        {
            var detail = await ReadStructuredContentAsync(response);
            Assert.Equal("case_created", detail.GetProperty("decision").GetString());
            Assert.Equal("Inspection", detail.GetProperty("classifiedCaseType").GetString());
            // The registration is the one identity-critical fact, and the
            // item has it; a missing claimant name or claim number refuses
            // nothing.
            Assert.Empty(detail.GetProperty("missingIdentityFields").EnumerateArray());
            version = detail.GetProperty("version").GetInt64();
        }

        // allocate takes no draft field: it retries the recorded command.
        using (var refused = await PostMcpAsync(client, token, ToolCallPayload(3, "pegasus_intake_action", new
        {
            receiptId = receipt.Id,
            action = "allocate",
            expectedReceiptVersion = version,
            expectedAttemptId = Guid.NewGuid(),
            reason = "Retry.",
            claimantName = "Automation Claimant",
            operationKey = "mcp:intake-allocate-draft"
        })))
        {
            Assert.Contains("recorded command", await ReadErrorTextAsync(refused), StringComparison.Ordinal);
        }

        // An image-based Principal needs no address settled, so its Case's
        // instruction is not held back for one.
        await (await factory.DatabaseAsync).ExecuteAsync(
            $"UPDATE Principals SET InspectionMode = N'{PrincipalInspectionModePolicy.ImageBasedAssessmentCode}' WHERE Code = N'{QdosPrincipal.Code}'");

        Guid caseId;
        using (var response = await PostMcpAsync(client, token, ToolCallPayload(5, "pegasus_intake_action", new
        {
            receiptId = receipt.Id,
            action = "accept",
            expectedReceiptVersion = version,
            claimantName = "Automation Claimant",
            claimNumber = "AUTO-1",
            operationKey = "mcp:intake-accept"
        })))
        {
            var accepted = await ReadStructuredContentAsync(response);
            Assert.Equal("Succeeded", accepted.GetProperty("allocationStatus").GetString());
            caseId = accepted.GetProperty("caseId").GetGuid();
            Assert.False(string.IsNullOrWhiteSpace(accepted.GetProperty("caseReference").GetString()));
        }

        using (var response = await PostMcpAsync(client, token, ToolCallPayload(6, "pegasus_intake_get", new { receiptId = receipt.Id })))
        {
            var detail = await ReadStructuredContentAsync(response);
            Assert.Equal(caseId, detail.GetProperty("caseId").GetGuid());
            Assert.Equal("Automation Claimant", detail.GetProperty("draft").GetProperty("claimantName").GetString());
        }

        Assert.Equal(1, await (await factory.DatabaseAsync).ScalarAsync<int>(
            $"""
            SELECT COUNT(*) FROM CaseHistory
            WHERE CaseId = '{caseId:D}'
              AND EventType = N'case_accepted'
              AND Actor = N'{ClientId}'
            """));
        Assert.Equal(1, await (await factory.DatabaseAsync).ScalarAsync<int>(
            $"SELECT CAST(InstructionComplete AS int) FROM Cases WHERE Id = '{caseId:D}'"));
    }

    /// <summary>
    /// An unsettled inspection address does not refuse the Case. A
    /// physical-address Principal's Case is created with the address blank and
    /// starts Not ready, its instruction naming Inspection address as missing,
    /// as a Case made from New case with a blank address does.
    /// </summary>
    [Fact]
    public async Task AnUnsettledInspectionAddressDoesNotRefuseTheCaseWhichStartsNotReadyNamingIt()
    {
        using var factory = new IntakeWebApplicationFactory(TimeProvider.System);
        using var mcpFactory = WithAutomationMcp(factory);
        _ = await SeedAcceptedCaseAsync(mcpFactory);
        await (await factory.DatabaseAsync).ExecuteAsync(
            $"UPDATE Principals SET InspectionMode = N'{PrincipalInspectionModePolicy.PhysicalAddressCode}' WHERE Code = N'{QdosPrincipal.Code}'");
        var receipt = await AllocationTestData.StoreDefinitiveReceiptAsync(
            mcpFactory.Services,
            CaseType.Inspection,
            QdosPrincipal.Code);
        using var client = mcpFactory.CreateClient();
        var token = await RequestTokenAsync(client, "automation.intake");

        long version;
        using (var response = await PostMcpAsync(client, token, ToolCallPayload(1, "pegasus_intake_get", new { receiptId = receipt.Id })))
        {
            var detail = await ReadStructuredContentAsync(response);
            Assert.Equal("Unresolved", detail.GetProperty("inspectionAddressState").GetString());
            Assert.Equal(QdosPrincipal.Code, detail.GetProperty("establishedPrincipalCode").GetString());
            version = detail.GetProperty("version").GetInt64();
        }

        Guid caseId;
        using (var response = await PostMcpAsync(client, token, ToolCallPayload(2, "pegasus_intake_action", new
        {
            receiptId = receipt.Id,
            action = "accept",
            expectedReceiptVersion = version,
            claimantName = "Automation Claimant",
            claimNumber = "AUTO-2",
            operationKey = "mcp:intake-accept-no-address"
        })))
        {
            var accepted = await ReadStructuredContentAsync(response);
            Assert.Equal("Succeeded", accepted.GetProperty("allocationStatus").GetString());
            caseId = accepted.GetProperty("caseId").GetGuid();
        }

        var database = await factory.DatabaseAsync;
        Assert.Equal(0, await database.ScalarAsync<int>(
            $"SELECT CAST(InstructionComplete AS int) FROM Cases WHERE Id = '{caseId:D}'"));
        await using var scope = mcpFactory.Services.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<PegasusDbContext>();
        Assert.Equal(
            nameof(CaseLifecycleState.NotReady),
            (await context.CaseWorkflows.AsNoTracking().SingleAsync(item => item.CaseId == caseId)).State);
        var snapshot = await EfCaseDataStore.SnapshotQuery(context, tracking: false)
            .SingleAsync(item => item.WorkId == caseId);
        Assert.Contains("Inspection address", CaseInstructionCompleteness.Missing(snapshot));
    }

    /// <summary>
    /// An accepted mail route establishes the item's Principal with no
    /// draft, so accept needs no principalCode; an instruction profile that
    /// conflicts with the route leaves the item with none.
    /// </summary>
    [Fact]
    public async Task AnAcceptedRouteWithNoDraftGivesAcceptItsPrincipalUnlessTheProfileConflicts()
    {
        using var factory = new IntakeWebApplicationFactory(TimeProvider.System);
        using var mcpFactory = WithAutomationMcp(factory);
        _ = await SeedAcceptedCaseAsync(mcpFactory);
        var route = Route(MailRouteDisposition.Accepted, QdosPrincipal.Code, "handler@qdos-route.example");
        var informal = await StoreUnprofiledReceiptAsync(mcpFactory.Services, route, []);
        var conflicting = await StoreUnprofiledReceiptAsync(
            mcpFactory.Services,
            route,
            [
                new(
                    IntakeEvidenceSource.SystemDefault,
                    IntakeEvidenceStrength.Strong,
                    IntakeEvidenceFinding.Information,
                    IntakeEvidenceSignals.ConflictingInstructionSelection,
                    "Another Principal's instruction profile was selected.")
            ]);
        using var client = mcpFactory.CreateClient();
        var token = await RequestTokenAsync(client, "automation.intake");

        long version;
        Guid routeCaseId;
        using (var response = await PostMcpAsync(client, token, ToolCallPayload(1, "pegasus_intake_get", new { receiptId = informal.Id })))
        {
            var detail = await ReadStructuredContentAsync(response);
            Assert.Equal(QdosPrincipal.Code, detail.GetProperty("establishedPrincipalCode").GetString());
            Assert.True(IsAbsent(detail, "senderDirectoryPrincipalCode"));
            Assert.False(detail.GetProperty("websiteEnquiry").GetBoolean());
            version = detail.GetProperty("version").GetInt64();
        }

        using (var response = await PostMcpAsync(client, token, ToolCallPayload(2, "pegasus_intake_action", new
        {
            receiptId = informal.Id,
            action = "accept",
            expectedReceiptVersion = version,
            claimantName = "Route Claimant",
            claimNumber = "ROUTE-1",
            vehicleRegistration = "RT12UTE",
            operationKey = "mcp:intake-accept-route-principal"
        })))
        {
            var accepted = await ReadStructuredContentAsync(response);
            Assert.Equal("Succeeded", accepted.GetProperty("allocationStatus").GetString());
            Assert.StartsWith(QdosPrincipal.Code, accepted.GetProperty("caseReference").GetString(), StringComparison.Ordinal);
            routeCaseId = accepted.GetProperty("caseId").GetGuid();
        }

        // Nothing was extracted from this item, so it has no extraction
        // policy: its facts are the ones keyed on Create case and are kept as
        // that, under the acceptance policy. Requiring an extraction policy
        // for them refused every Case from an item with no profile.
        await using (var scope = mcpFactory.Services.CreateAsyncScope())
        {
            var context = scope.ServiceProvider.GetRequiredService<PegasusDbContext>();
            var claimant = await context.CaseDataFields.AsNoTracking()
                .SingleAsync(item => item.WorkId == routeCaseId
                    && item.FieldName == CaseDataFieldNames.ClaimantName
                    && item.ValueKind == CaseDataCodes.Fact);
            Assert.Equal("Route Claimant", claimant.Value);
            Assert.Equal(CaseDataCodes.StaffCorrection, claimant.SourceKind);
            Assert.Null(await context.IntakeReceipts.AsNoTracking()
                .Where(item => item.Id == informal.Id)
                .Select(item => item.ExtractionPolicyKey)
                .SingleAsync());
        }

        using (var response = await PostMcpAsync(client, token, ToolCallPayload(3, "pegasus_intake_get", new { receiptId = conflicting.Id })))
        {
            var detail = await ReadStructuredContentAsync(response);
            Assert.True(IsAbsent(detail, "establishedPrincipalCode"));
            version = detail.GetProperty("version").GetInt64();
        }

        using (var refused = await PostMcpAsync(client, token, ToolCallPayload(4, "pegasus_intake_action", new
        {
            receiptId = conflicting.Id,
            action = "accept",
            expectedReceiptVersion = version,
            claimantName = "Route Claimant",
            claimNumber = "ROUTE-2",
            vehicleRegistration = "RT13UTE",
            operationKey = "mcp:intake-accept-conflicting-profile"
        })))
        {
            Assert.Contains("principal code is required", await ReadErrorTextAsync(refused), StringComparison.Ordinal);
        }
    }

    /// <summary>
    /// For an item whose sender matched no route, the read
    /// names the one active Principal Contact the sender belongs to, a code
    /// accept then takes; two Principals on one domain name neither, and the
    /// website form's sender is a website enquiry with no Principal.
    /// </summary>
    [Fact]
    public async Task ASenderWithNoRouteIsNamedItsOneDirectoryPrincipal()
    {
        using var factory = new IntakeWebApplicationFactory(TimeProvider.System);
        using var mcpFactory = WithAutomationMcp(factory);
        _ = await SeedAcceptedCaseAsync(mcpFactory);
        var database = await factory.DatabaseAsync;
        _ = await AllocationTestData.SeedPrincipalAsync(mcpFactory.Services, "ZSEND");
        await database.ExecuteAsync(
            "UPDATE Organizations SET Email = N'desk@zsend-law.example' WHERE Id = (SELECT OrganizationId FROM Principals WHERE Code = N'ZSEND')");
        var fromThePrincipal = await StoreUnprofiledReceiptAsync(
            mcpFactory.Services, Route(MailRouteDisposition.NoMatch, null, "fee.earner@zsend-law.example"), []);
        var afterASecondPrincipal = await StoreUnprofiledReceiptAsync(
            mcpFactory.Services, Route(MailRouteDisposition.NoMatch, null, "another@zsend-law.example"), []);
        var fromTheWebsite = await StoreUnprofiledReceiptAsync(
            mcpFactory.Services, Route(MailRouteDisposition.NoMatch, null, WebsiteEnquiryMail.SenderAddress), []);
        using var client = mcpFactory.CreateClient();
        var token = await RequestTokenAsync(client, "automation.intake");

        long version;
        using (var response = await PostMcpAsync(client, token, ToolCallPayload(1, "pegasus_intake_get", new { receiptId = fromThePrincipal.Id })))
        {
            var detail = await ReadStructuredContentAsync(response);
            Assert.True(IsAbsent(detail, "establishedPrincipalCode"));
            Assert.Equal("ZSEND", detail.GetProperty("senderDirectoryPrincipalCode").GetString());
            version = detail.GetProperty("version").GetInt64();
        }

        using (var response = await PostMcpAsync(client, token, ToolCallPayload(2, "pegasus_intake_action", new
        {
            receiptId = fromThePrincipal.Id,
            action = "accept",
            expectedReceiptVersion = version,
            principalCode = "ZSEND",
            claimantName = "Directory Claimant",
            claimNumber = "DIR-1",
            vehicleRegistration = "DR12ECT",
            operationKey = "mcp:intake-accept-directory-principal"
        })))
        {
            var accepted = await ReadStructuredContentAsync(response);
            Assert.Equal("Succeeded", accepted.GetProperty("allocationStatus").GetString());
            Assert.StartsWith("ZSEND", accepted.GetProperty("caseReference").GetString(), StringComparison.Ordinal);
        }

        _ = await AllocationTestData.SeedPrincipalAsync(mcpFactory.Services, "ZSEN2");
        await database.ExecuteAsync(
            "UPDATE Organizations SET Email = N'accounts@zsend-law.example' WHERE Id = (SELECT OrganizationId FROM Principals WHERE Code = N'ZSEN2')");
        using (var response = await PostMcpAsync(client, token, ToolCallPayload(3, "pegasus_intake_get", new { receiptId = afterASecondPrincipal.Id })))
        {
            var detail = await ReadStructuredContentAsync(response);
            Assert.True(IsAbsent(detail, "senderDirectoryPrincipalCode"));
            Assert.False(detail.GetProperty("websiteEnquiry").GetBoolean());
        }

        using (var response = await PostMcpAsync(client, token, ToolCallPayload(4, "pegasus_intake_get", new { receiptId = fromTheWebsite.Id })))
        {
            var detail = await ReadStructuredContentAsync(response);
            Assert.True(detail.GetProperty("websiteEnquiry").GetBoolean());
            Assert.True(IsAbsent(detail, "establishedPrincipalCode"));
            Assert.True(IsAbsent(detail, "senderDirectoryPrincipalCode"));
        }
    }

    /// <summary>
    /// A sender the directory ties to several Principals: the read lists
    /// exactly those and names none; accept takes one of them only, Accident
    /// Specialists' own only when the e-mail's text asks for a private report,
    /// and never Claim Specialists'.
    /// </summary>
    [Fact]
    public async Task ASenderTiedToSeveralPrincipalsMayHaveOneOfThemNamedWhenTheEmailSaysSo()
    {
        using var factory = new IntakeWebApplicationFactory(TimeProvider.System);
        using var mcpFactory = WithAutomationMcp(factory);
        _ = await SeedAcceptedCaseAsync(mcpFactory);
        var database = await factory.DatabaseAsync;
        await database.ExecuteAsync(
            "UPDATE Principals SET IsActive = 1 WHERE Code IN (N'ACSP', N'CS', N'RJS')");
        await database.ExecuteAsync(
            "UPDATE Organizations SET Email = N'desk@shared-firm.example' WHERE Id IN (SELECT OrganizationId FROM Principals WHERE Code IN (N'ACSP', N'CS', N'RJS'))");
        var withoutTheWords = await StoreUnprofiledReceiptAsync(
            mcpFactory.Services, Route(MailRouteDisposition.NoMatch, null, "fee.earner@shared-firm.example"), [],
            "Please can you inspect the vehicle for our client.");
        var withTheWords = await StoreUnprofiledReceiptAsync(
            mcpFactory.Services, Route(MailRouteDisposition.NoMatch, null, "fee.earner@shared-firm.example"), [],
            "Our client needs a Private Report on the vehicle.");
        using var client = mcpFactory.CreateClient();
        var token = await RequestTokenAsync(client, "automation.intake");

        long Version(System.Text.Json.JsonElement detail) => detail.GetProperty("version").GetInt64();
        async Task<string> RefusedAsync(Guid receiptId, long version, string principalCode, int id)
        {
            using var refused = await PostMcpAsync(client, token, ToolCallPayload(id, "pegasus_intake_action", new
            {
                receiptId,
                action = "accept",
                expectedReceiptVersion = version,
                principalCode,
                claimantName = "Shared Claimant",
                claimNumber = "SHARED-" + id,
                vehicleRegistration = "SH12RED",
                operationKey = "mcp:intake-accept-shared-" + id
            }));
            return await ReadErrorTextAsync(refused);
        }

        long versionWithout;
        using (var response = await PostMcpAsync(client, token, ToolCallPayload(1, "pegasus_intake_get", new { receiptId = withoutTheWords.Id })))
        {
            var detail = await ReadStructuredContentAsync(response);
            Assert.True(IsAbsent(detail, "senderDirectoryPrincipalCode"));
            Assert.Equal(
                SharedFirmPrincipals,
                detail.GetProperty("senderDirectoryPrincipalChoices").EnumerateArray().Select(item => item.GetString()).ToArray());
            versionWithout = Version(detail);
        }

        Assert.Contains("not one of the Principals", await RefusedAsync(withoutTheWords.Id, versionWithout, "QDOS", 2), StringComparison.Ordinal);
        Assert.Contains("private report", await RefusedAsync(withoutTheWords.Id, versionWithout, "ACSP", 3), StringComparison.Ordinal);

        long versionWith;
        using (var response = await PostMcpAsync(client, token, ToolCallPayload(5, "pegasus_intake_get", new { receiptId = withTheWords.Id })))
        {
            versionWith = Version(await ReadStructuredContentAsync(response));
        }

        Assert.Contains("is never made from e-mail", await RefusedAsync(withTheWords.Id, versionWith, "CS", 4), StringComparison.Ordinal);

        using (var response = await PostMcpAsync(client, token, ToolCallPayload(6, "pegasus_intake_action", new
        {
            receiptId = withTheWords.Id,
            action = "accept",
            expectedReceiptVersion = versionWith,
            principalCode = "ACSP",
            claimantName = "Shared Claimant",
            claimNumber = "SHARED-6",
            vehicleRegistration = "SH12RED",
            operationKey = "mcp:intake-accept-shared-6"
        })))
        {
            var accepted = await ReadStructuredContentAsync(response);
            Assert.Equal("Succeeded", accepted.GetProperty("allocationStatus").GetString());
            Assert.StartsWith("ACSP", accepted.GetProperty("caseReference").GetString(), StringComparison.Ordinal);
        }
    }

    /// <summary>
    /// The marker is read from a staff forward's original, not its header block:
    /// a forward whose header subject says "Private Report" but whose message does
    /// not is refused, and one whose message asks for it is accepted.
    /// </summary>
    [Fact]
    public async Task AStaffForwardCarriesTheMarkerOnlyInItsOriginalMessage()
    {
        using var factory = new IntakeWebApplicationFactory(TimeProvider.System);
        using var mcpFactory = WithAutomationMcp(factory);
        _ = await SeedAcceptedCaseAsync(mcpFactory);
        var database = await factory.DatabaseAsync;
        await database.ExecuteAsync(
            "UPDATE Principals SET IsActive = 1 WHERE Code IN (N'ACSP', N'RJS')");
        await database.ExecuteAsync(
            "UPDATE Organizations SET Email = N'desk@forward-firm.example' WHERE Id IN (SELECT OrganizationId FROM Principals WHERE Code IN (N'ACSP', N'RJS'))");
        var forward = new MailRouteEvaluationResult(
            MailRouteDisposition.NoMatch,
            null,
            [],
            "Queue ingress test route.",
            "queue-ingress-test-route",
            1,
            [new("desk@collisionengineers.co.uk", "outer message")],
            [],
            new("fee.earner@forward-firm.example", "forwarded message"));
        const string header =
            "From: fee.earner@forward-firm.example\nSent: 1 December 2026 10:00\nTo: desk@collisionengineers.co.uk\nSubject: ";
        var headerOnly = await StoreUnprofiledReceiptAsync(
            mcpFactory.Services, forward, [], header + "Private Report\n\nPlease inspect the vehicle.");
        var asksForIt = await StoreUnprofiledReceiptAsync(
            mcpFactory.Services, forward, [], header + "New job\n\nPlease do a private report on the vehicle.");
        using var client = mcpFactory.CreateClient();
        var token = await RequestTokenAsync(client, "automation.intake");

        async Task<long> VersionAsync(Guid receiptId, int id)
        {
            using var response = await PostMcpAsync(client, token, ToolCallPayload(id, "pegasus_intake_get", new { receiptId }));
            return (await ReadStructuredContentAsync(response)).GetProperty("version").GetInt64();
        }

        var headerOnlyVersion = await VersionAsync(headerOnly.Id, 1);
        using (var refused = await PostMcpAsync(client, token, ToolCallPayload(2, "pegasus_intake_action", new
        {
            receiptId = headerOnly.Id,
            action = "accept",
            expectedReceiptVersion = headerOnlyVersion,
            principalCode = "ACSP",
            claimantName = "Forward Claimant",
            claimNumber = "FWD-1",
            vehicleRegistration = "FW12ARD",
            operationKey = "mcp:intake-accept-forward-header"
        })))
        {
            Assert.Contains("private report", await ReadErrorTextAsync(refused), StringComparison.Ordinal);
        }

        var asksVersion = await VersionAsync(asksForIt.Id, 3);
        using (var response = await PostMcpAsync(client, token, ToolCallPayload(4, "pegasus_intake_action", new
        {
            receiptId = asksForIt.Id,
            action = "accept",
            expectedReceiptVersion = asksVersion,
            principalCode = "ACSP",
            claimantName = "Forward Claimant",
            claimNumber = "FWD-2",
            vehicleRegistration = "FW12ARD",
            operationKey = "mcp:intake-accept-forward-message"
        })))
        {
            var accepted = await ReadStructuredContentAsync(response);
            Assert.Equal("Succeeded", accepted.GetProperty("allocationStatus").GetString());
        }
    }

    private static readonly string[] SharedFirmPrincipals = ["ACSP", "CS", "RJS"];

    private static bool IsAbsent(System.Text.Json.JsonElement element, string property) =>
        !element.TryGetProperty(property, out var value) || value.ValueKind == System.Text.Json.JsonValueKind.Null;

    private static MailRouteEvaluationResult Route(MailRouteDisposition disposition, string? principalCode, string sender) => new(
        disposition,
        principalCode is null ? null : new MailRouteSelection(principalCode, MailRouteKind.DirectPrincipal, principalCode),
        [],
        "Queue ingress test route.",
        "queue-ingress-test-route",
        1,
        [new(sender, "outer message")],
        [],
        new(sender, "outer message"));

    /// <summary>
    /// A mailbox item no instruction profile was selected for: no draft, no
    /// extracted field, waiting for sorting, typed New instruction as the
    /// classifier leaves it before Create case.
    /// </summary>
    private static async Task<IntakeReceipt> StoreUnprofiledReceiptAsync(
        IServiceProvider services,
        MailRouteEvaluationResult route,
        IReadOnlyList<IntakeEvidence> evidence,
        string? messageBody = null)
    {
        var token = Guid.NewGuid().ToString("N");
        await using var scope = services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<IIntakeReceiptStore>().StoreAsync(
            new(
                "informal-message.eml",
                "message/rfc822",
                100,
                Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(token))),
                new(IntakeSourceChannel.Mailbox, token),
                DateTimeOffset.UtcNow,
                DateTimeOffset.UtcNow,
                "system-worker:approved-inbox-poller",
                IntakeDecision.NeedsSorting,
                "No agreeing instruction profile was identified.",
                evidence,
                [],
                null,
                [],
                null,
                null,
                "queue-ingress-test-reader",
                "1",
                null,
                null,
                MailRouteDecision: route,
                MailClassificationDecision: MailClassificationResult.Classified(
                    MailCategory.NewInstruction,
                    [],
                    "The sender asks for an inspection.",
                    "queue_ingress_test_classification",
                    1,
                    CaseType.Inspection),
                SearchDocuments: messageBody is null
                    ? null
                    : (IReadOnlyList<IntakeSearchDocument>)[new IntakeSearchDocument("message body", null, messageBody)]),
            CancellationToken.None);
    }

    /// <summary>
    /// The Actor settles an inspection address as the Create case
    /// page does. Its settlement is its own, in the intake history and in the
    /// Case's provenance, and never reads as a member of staff's.
    /// </summary>
    [Fact]
    public async Task TheActorSuppliesAnInspectionAddressAndTheCaseRecordsItAsTheAutomationActors()
    {
        using var factory = new IntakeWebApplicationFactory(TimeProvider.System);
        using var mcpFactory = WithAutomationMcp(factory);
        _ = await SeedAcceptedCaseAsync(mcpFactory);
        // A physical-address Principal: its address needs settling.
        await (await factory.DatabaseAsync).ExecuteAsync(
            $"UPDATE Principals SET InspectionMode = N'{PrincipalInspectionModePolicy.PhysicalAddressCode}' WHERE Code = N'{QdosPrincipal.Code}'");
        var receipt = await AllocationTestData.StoreDefinitiveReceiptAsync(
            mcpFactory.Services,
            CaseType.Inspection,
            QdosPrincipal.Code);
        using var client = mcpFactory.CreateClient();
        var token = await RequestTokenAsync(client, "automation.intake");

        long version;
        using (var response = await PostMcpAsync(client, token, ToolCallPayload(1, "pegasus_intake_get", new { receiptId = receipt.Id })))
        {
            var detail = await ReadStructuredContentAsync(response);
            Assert.Equal("Unresolved", detail.GetProperty("inspectionAddressState").GetString());
            version = detail.GetProperty("version").GetInt64();
        }

        // Nothing was suggested, so the address is supplied: without one, or
        // with a fingerprint for a suggestion that does not exist, nothing is
        // written.
        using (var refused = await PostMcpAsync(client, token, ToolCallPayload(2, "pegasus_intake_action", new
        {
            receiptId = receipt.Id,
            action = "resolve_inspection_address",
            expectedReceiptVersion = version,
            operationKey = "mcp:address-none"
        })))
        {
            Assert.Contains("give inspectionAddress", await ReadErrorTextAsync(refused), StringComparison.Ordinal);
        }
        using (var refused = await PostMcpAsync(client, token, ToolCallPayload(3, "pegasus_intake_action", new
        {
            receiptId = receipt.Id,
            action = "resolve_inspection_address",
            expectedReceiptVersion = version,
            inspectionAddress = "1 Example Street, Exampleton EX1 1EX",
            addressSuggestionFingerprint = new string('a', 64),
            operationKey = "mcp:address-fingerprint"
        })))
        {
            Assert.Contains("no addressSuggestionFingerprint", await ReadErrorTextAsync(refused), StringComparison.Ordinal);
        }
        using (var refused = await PostMcpAsync(client, token, ToolCallPayload(4, "pegasus_intake_action", new
        {
            receiptId = receipt.Id,
            action = "accept",
            expectedReceiptVersion = version,
            inspectionAddress = "1 Example Street, Exampleton EX1 1EX",
            operationKey = "mcp:address-on-accept"
        })))
        {
            Assert.Contains("belong to resolve_inspection_address", await ReadErrorTextAsync(refused), StringComparison.Ordinal);
        }

        long settledVersion;
        using (var response = await PostMcpAsync(client, token, ToolCallPayload(5, "pegasus_intake_action", new
        {
            receiptId = receipt.Id,
            action = "resolve_inspection_address",
            expectedReceiptVersion = version,
            inspectionAddress = "1 Example Street, Exampleton EX1 1EX",
            operationKey = "mcp:address-supply"
        })))
        {
            var settled = await ReadStructuredContentAsync(response);
            Assert.Equal("Supplied", settled.GetProperty("inspectionAddressState").GetString());
            Assert.Equal("1 Example Street, Exampleton EX1 1EX", settled.GetProperty("inspectionAddressResolvedValue").GetString());
            settledVersion = settled.GetProperty("receiptVersion").GetInt64();
            Assert.Equal(version + 1, settledVersion);
        }

        using (var response = await PostMcpAsync(client, token, ToolCallPayload(6, "pegasus_intake_get", new { receiptId = receipt.Id })))
        {
            var detail = await ReadStructuredContentAsync(response);
            Assert.Equal("Supplied", detail.GetProperty("inspectionAddressState").GetString());
            Assert.Equal("Automation", detail.GetProperty("inspectionAddressResolvedByKind").GetString());
            Assert.Equal(ClientId, detail.GetProperty("inspectionAddressResolvedBy").GetString());
        }
        Assert.Equal(1, await (await factory.DatabaseAsync).ScalarAsync<int>(
            $"""
            SELECT COUNT(*) FROM ActionHistory
            WHERE AggregateType = N'intake_receipt'
              AND AggregateId = '{receipt.Id:D}'
              AND EventKind = N'inspection_address_supplied'
              AND ActorKind = N'Automation'
              AND ActorSubjectId = N'{ClientId}'
              AND Reason LIKE N'%supplied by Automation%'
            """));

        Guid caseId;
        using (var response = await PostMcpAsync(client, token, ToolCallPayload(7, "pegasus_intake_action", new
        {
            receiptId = receipt.Id,
            action = "accept",
            expectedReceiptVersion = settledVersion,
            claimantName = "Automation Claimant",
            claimNumber = "AUTO-ADDR-1",
            operationKey = "mcp:address-accept"
        })))
        {
            var accepted = await ReadStructuredContentAsync(response);
            Assert.Equal("Succeeded", accepted.GetProperty("allocationStatus").GetString());
            caseId = accepted.GetProperty("caseId").GetGuid();
        }

        // The Case's address is the Actor's, labelled as such, never staff's.
        Assert.Equal(1, await (await factory.DatabaseAsync).ScalarAsync<int>(
            $"""
            SELECT COUNT(*) FROM CaseDataFields AS f
            INNER JOIN CaseWorks AS w ON w.Id = f.WorkId
            WHERE w.CaseId = '{caseId:D}'
              AND f.FieldName = N'inspection_address'
              AND f.ValueKind = N'confirmed'
              AND f.Value = N'1 Example Street, Exampleton EX1 1EX'
              AND f.ConfirmedByActor = N'{ClientId}'
              AND f.SourceLabel = N'Automation-supplied inspection address'
            """));
        Assert.Equal(0, await (await factory.DatabaseAsync).ScalarAsync<int>(
            $"""
            SELECT COUNT(*) FROM CaseDataFields AS f
            INNER JOIN CaseWorks AS w ON w.Id = f.WorkId
            WHERE w.CaseId = '{caseId:D}' AND f.SourceLabel LIKE N'staff-%inspection%'
            """));
    }

    [Fact]
    public async Task TheActorCreatesACaseDirectlyAndATriageCaseTakesOnlyItsRegistration()
    {
        using var factory = new IntakeWebApplicationFactory(TimeProvider.System);
        using var mcpFactory = WithAutomationMcp(factory);
        _ = await SeedAcceptedCaseAsync(mcpFactory);
        using var client = mcpFactory.CreateClient();
        var token = await RequestTokenAsync(client, "automation.intake");

        using (var refused = await PostMcpAsync(client, token, ToolCallPayload(1, "pegasus_case_create", new
        {
            principalCode = QdosPrincipal.Code,
            caseType = "Survey",
            vehicleRegistration = "AB12CDE",
            operationKey = "mcp:case-create-unknown"
        })))
        {
            Assert.Contains("Inspection, Audit, InspectionAndAudit or Triage", await ReadErrorTextAsync(refused), StringComparison.Ordinal);
        }

        // An Audit may be created directly, as staff may: it takes the
        // Audit's own a. reference.
        using (var response = await PostMcpAsync(client, token, ToolCallPayload(5, "pegasus_case_create", new
        {
            principalCode = QdosPrincipal.Code,
            caseType = "Audit",
            vehicleRegistration = "AB12CDE",
            claimantName = "Automation Audit Claimant",
            claimNumber = "AUTO-AUDIT-1",
            operationKey = "mcp:case-create-audit"
        })))
        {
            var created = await ReadStructuredContentAsync(response);
            Assert.StartsWith("a.", created.GetProperty("reference").GetString(), StringComparison.Ordinal);
        }

        using (var refused = await PostMcpAsync(client, token, ToolCallPayload(2, "pegasus_case_create", new
        {
            principalCode = QdosPrincipal.Code,
            caseType = "Triage",
            vehicleRegistration = "AB12CDE",
            claimantName = "Not for Triage",
            operationKey = "mcp:case-create-triage-claimant"
        })))
        {
            Assert.Contains("only principalCode and vehicleRegistration", await ReadErrorTextAsync(refused), StringComparison.Ordinal);
        }

        Guid caseId;
        using (var response = await PostMcpAsync(client, token, ToolCallPayload(3, "pegasus_case_create", new
        {
            principalCode = QdosPrincipal.Code,
            caseType = "Triage",
            vehicleRegistration = "AB12CDE",
            operationKey = "mcp:case-create-triage"
        })))
        {
            var created = await ReadStructuredContentAsync(response);
            caseId = created.GetProperty("caseId").GetGuid();
            Assert.False(string.IsNullOrWhiteSpace(created.GetProperty("reference").GetString()));
        }

        // A replay of the same key and facts returns the same Case.
        using (var response = await PostMcpAsync(client, token, ToolCallPayload(4, "pegasus_case_create", new
        {
            principalCode = QdosPrincipal.Code,
            caseType = "Triage",
            vehicleRegistration = "AB12CDE",
            operationKey = "mcp:case-create-triage"
        })))
        {
            Assert.Equal(caseId, (await ReadStructuredContentAsync(response)).GetProperty("caseId").GetGuid());
        }

        // Each call is its own history line: the creation and its replay.
        Assert.Equal(2, await (await factory.DatabaseAsync).ScalarAsync<int>(
            """
            SELECT COUNT(*) FROM ActionHistory
            WHERE AggregateType = N'automation_mcp'
              AND EventKind = N'pegasus_case_create'
              AND ActorKind = N'Automation'
              AND Outcome = N'Succeeded'
              AND CorrelationId = N'mcp:case-create-triage'
            """));
    }

    /// <summary>
    /// retry_custody with no token re-arms failed Case storage under the
    /// record's own edit authority held for the one command: a Case's lease,
    /// or a Triage Case's Triage edit scope at the Triage version.
    /// </summary>
    [Theory]
    [InlineData("Inspection", "CaseWorkflows")]
    [InlineData("Triage", "Triage")]
    public async Task RetryCustodyWithoutATokenHoldsTheRecordsOwnEditAuthority(string caseType, string versions)
    {
        using var factory = new IntakeWebApplicationFactory(TimeProvider.System);
        using var mcpFactory = WithAutomationMcp(factory);
        _ = await SeedAcceptedCaseAsync(mcpFactory);
        using var client = mcpFactory.CreateClient();
        var token = await RequestTokenAsync(client, "automation.intake automation.documents");
        var isTriage = caseType == "Triage";

        Guid caseId;
        using (var response = await PostMcpAsync(client, token, ToolCallPayload(1, "pegasus_case_create", new
        {
            principalCode = QdosPrincipal.Code,
            caseType,
            vehicleRegistration = "AB12CDE",
            claimantName = isTriage ? null : "Automation Retry Claimant",
            claimNumber = isTriage ? null : "AUTO-RETRY-1",
            operationKey = $"mcp:retry-custody-case-{caseType}"
        })))
        {
            caseId = (await ReadStructuredContentAsync(response)).GetProperty("caseId").GetGuid();
        }

        var database = await factory.DatabaseAsync;
        await database.ExecuteAsync(
            $"""
            UPDATE ExternalWorkItems
            SET State = N'failed', FailureCode = N'custody_dependency_failure'
            WHERE CaseId = '{caseId:D}' AND Kind = N'create_case_custody';
            UPDATE Cases SET CustodyState = N'failed' WHERE Id = '{caseId:D}';
            """);
        var version = await database.ScalarAsync<long>(
            $"SELECT Version FROM {versions} WHERE CaseId = '{caseId:D}'");

        long rearmedVersion;
        using (var response = await PostMcpAsync(client, token, ToolCallPayload(2, "pegasus_document_action", new
        {
            caseId,
            action = "retry_custody",
            retryTarget = "case_source",
            reason = "The storage failure was reviewed.",
            expectedVersion = version,
            operationKey = $"mcp:retry-custody-{caseType}"
        })))
        {
            var retried = await ReadStructuredContentAsync(response);
            Assert.Equal("Pending", retried.GetProperty("outcome").GetString());
            rearmedVersion = retried.GetProperty("caseVersion").GetInt64();
            Assert.True(rearmedVersion > version);
        }

        if (isTriage)
        {
            // The same command again claims a scope of its own and answers the
            // first call's version; a changed command under the key is refused.
            foreach (var (reason, outcome) in new[]
            {
                ("The storage failure was reviewed.", "Replay"),
                ("The storage failure was reviewed.", "Replay"),
                ("A different reason.", "Conflict")
            })
            {
                using var response = await PostMcpAsync(client, token, ToolCallPayload(3, "pegasus_document_action", new
                {
                    caseId,
                    action = "retry_custody",
                    retryTarget = "case_source",
                    reason,
                    expectedVersion = version,
                    operationKey = $"mcp:retry-custody-{caseType}"
                }));
                var repeated = await ReadStructuredContentAsync(response);
                Assert.Equal(outcome, repeated.GetProperty("outcome").GetString());
                if (outcome == "Replay")
                {
                    Assert.Equal(rearmedVersion, repeated.GetProperty("caseVersion").GetInt64());
                }
            }
            Assert.Equal(rearmedVersion, await database.ScalarAsync<long>(
                $"SELECT Version FROM Triage WHERE CaseId = '{caseId:D}'"));
        }

        Assert.Equal(1, await database.ScalarAsync<int>(
            $"""
            SELECT COUNT(*) FROM ExternalWorkItems
            WHERE CaseId = '{caseId:D}' AND Kind = N'create_case_custody'
              AND State = N'pending' AND FailureCode IS NULL
            """));
        // The authority was held for that command alone.
        Assert.Equal(0, await database.ScalarAsync<int>(
            $"SELECT COUNT(*) FROM EditScopes WHERE RecordId = '{caseId:D}'"));
        Assert.Equal(0, await database.ScalarAsync<int>(
            $"SELECT COUNT(*) FROM CaseWorkflows WHERE CaseId = '{caseId:D}' AND EditLeaseToken IS NOT NULL"));
    }

    /// <summary>
    /// The Actor creates a one-off
    /// Case for a private customer as New case does, naming no Principal; it
    /// is referenced by its registration, a second for the same vehicle by
    /// <c>.2</c>, and it is never a Triage nor given with a Principal code.
    /// </summary>
    [Fact]
    public async Task TheActorCreatesAOneOffForAPrivateCustomerReferencedByItsRegistration()
    {
        using var factory = new IntakeWebApplicationFactory(TimeProvider.System);
        using var mcpFactory = WithAutomationMcp(factory);
        _ = await SeedAcceptedCaseAsync(mcpFactory);
        using var client = mcpFactory.CreateClient();
        var token = await RequestTokenAsync(client, "automation.intake");

        using (var refused = await PostMcpAsync(client, token, ToolCallPayload(1, "pegasus_case_create", new
        {
            privateCustomer = true,
            principalCode = QdosPrincipal.Code,
            caseType = "Inspection",
            claimantName = "Pat Private",
            vehicleRegistration = "PV12ATE",
            operationKey = "mcp:case-create-private-both"
        })))
        {
            Assert.Contains("not both", await ReadErrorTextAsync(refused), StringComparison.Ordinal);
        }

        using (var refused = await PostMcpAsync(client, token, ToolCallPayload(2, "pegasus_case_create", new
        {
            privateCustomer = true,
            caseType = "Triage",
            vehicleRegistration = "PV12ATE",
            operationKey = "mcp:case-create-private-triage"
        })))
        {
            Assert.Contains("Inspection, Audit or InspectionAndAudit", await ReadErrorTextAsync(refused), StringComparison.Ordinal);
        }

        using (var refused = await PostMcpAsync(client, token, ToolCallPayload(3, "pegasus_case_create", new
        {
            privateCustomer = true,
            caseType = "Inspection",
            vehicleRegistration = "PV12ATE",
            operationKey = "mcp:case-create-private-no-claimant"
        })))
        {
            Assert.Contains("Claimant name", await ReadErrorTextAsync(refused), StringComparison.Ordinal);
        }

        Guid caseId;
        using (var response = await PostMcpAsync(client, token, ToolCallPayload(4, "pegasus_case_create", new
        {
            privateCustomer = true,
            caseType = "Inspection",
            claimantName = "Pat Private",
            claimantAddress = "1 Private Lane\nExampleton EX1 2AB",
            vehicleRegistration = "pv12 ate",
            operationKey = "mcp:case-create-private"
        })))
        {
            var created = await ReadStructuredContentAsync(response);
            caseId = created.GetProperty("caseId").GetGuid();
            Assert.Equal("PV12ATE", created.GetProperty("reference").GetString());
        }

        using (var response = await PostMcpAsync(client, token, ToolCallPayload(5, "pegasus_case_create", new
        {
            privateCustomer = true,
            caseType = "InspectionAndAudit",
            claimantName = "Pat Private",
            vehicleRegistration = "PV12ATE",
            operationKey = "mcp:case-create-private-again"
        })))
        {
            Assert.Equal("PV12ATE.2", (await ReadStructuredContentAsync(response)).GetProperty("reference").GetString());
        }

        Assert.Equal(1, await (await factory.DatabaseAsync).ScalarAsync<int>(
            $"""
            SELECT COUNT(*) FROM Cases AS c
            INNER JOIN Principals AS p ON p.Id = c.PrincipalId
            WHERE c.Id = '{caseId:D}' AND p.Code = N'PRIVATE' AND c.Reference = N'PV12ATE'
            """));
        Assert.Equal(1, await (await factory.DatabaseAsync).ScalarAsync<int>(
            $"""
            SELECT COUNT(*) FROM CaseDataFields AS f
            INNER JOIN CaseWorks AS w ON w.Id = f.WorkId
            WHERE w.CaseId = '{caseId:D}'
              AND f.FieldName = N'claimant_address'
              AND f.ValueKind = N'confirmed'
            """));
    }

    /// <summary>
    /// The Actor opens the Triage from an
    /// item classified as Triage request through the same command as Open the
    /// Triage on its message; the action is named in the tool's description,
    /// a stale version fails closed and a replay returns the same Triage Case.
    /// </summary>
    [Fact]
    public async Task TheActorOpensTheTriageFromATriageRequestAsTheMessageDoes()
    {
        using var factory = new IntakeWebApplicationFactory("Development", true);
        using var mcpFactory = WithAutomationMcp(factory);
        using var client = mcpFactory.CreateClient();
        var receiptId = await MailboxIntakeTestData.SubmitAndProcessAsync(
            mcpFactory.Services,
            IntakeTestEvidence.CreateEmail(
                "triage-request-open.eml",
                "Triage Only Request\r\n\r\nPlease find attached our client's images."));
        var token = await RequestTokenAsync(client, "automation.intake");

        using (var toolsResponse = await PostMcpAsync(client, token, ToolsListPayload(1)))
        {
            using var tools = await ReadJsonRpcAsync(toolsResponse);
            var intakeAction = tools.RootElement.GetProperty("result").GetProperty("tools").EnumerateArray()
                .Single(tool => tool.GetProperty("name").GetString() == "pegasus_intake_action");
            Assert.Contains("open_triage", intakeAction.GetProperty("description").GetString(), StringComparison.Ordinal);
            Assert.Contains(
                "open_triage",
                intakeAction.GetProperty("inputSchema").GetProperty("properties").GetProperty("action")
                    .GetProperty("description").GetString(),
                StringComparison.Ordinal);
        }

        long version;
        using (var response = await PostMcpAsync(client, token, ToolCallPayload(2, "pegasus_intake_get", new { receiptId })))
        {
            version = (await ReadStructuredContentAsync(response)).GetProperty("version").GetInt64();
        }

        foreach (var (rpcId, arguments, refusal) in new (int, object, string)[]
        {
            (3, new { receiptId, action = "open_triage", expectedReceiptVersion = version,
                claimantName = "Not for Triage", operationKey = "mcp:open-triage-field" },
                "open_triage takes only vehicleRegistration."),
            (4, new { receiptId, action = "open_triage", expectedReceiptVersion = version,
                operationKey = "mcp:open-triage-no-registration" },
                "A normalized vehicle registration is required."),
            (5, new { receiptId, action = "open_triage", expectedReceiptVersion = version + 1,
                vehicleRegistration = "VN64WNG", operationKey = "mcp:open-triage-stale" },
                "changed since it was read")
        })
        {
            using var refused = await PostMcpAsync(client, token, ToolCallPayload(rpcId, "pegasus_intake_action", arguments));
            Assert.Contains(refusal, await ReadErrorTextAsync(refused), StringComparison.Ordinal);
        }

        var caseId = Guid.Empty;
        foreach (var (rpcId, isReplay) in new[] { (6, false), (7, true) })
        {
            using var response = await PostMcpAsync(client, token, ToolCallPayload(rpcId, "pegasus_intake_action", new
            {
                receiptId,
                action = "open_triage",
                expectedReceiptVersion = version,
                vehicleRegistration = "vn64 wng",
                operationKey = "mcp:open-triage"
            }));
            var opened = await ReadStructuredContentAsync(response);
            Assert.Equal("open_triage", opened.GetProperty("action").GetString());
            Assert.Equal(isReplay, opened.GetProperty("isReplay").GetBoolean());
            Assert.StartsWith("t.QDOS", opened.GetProperty("caseReference").GetString(), StringComparison.Ordinal);
            caseId = opened.GetProperty("caseId").GetGuid();
        }

        // Another key on an item whose Triage is open is refused, as the
        // message no longer offers Open the Triage.
        using (var refused = await PostMcpAsync(client, token, ToolCallPayload(8, "pegasus_intake_action", new
        {
            receiptId,
            action = "open_triage",
            expectedReceiptVersion = version,
            vehicleRegistration = "VN64WNG",
            operationKey = "mcp:open-triage-again"
        })))
        {
            Assert.Contains("A Triage cannot be opened from this item.", await ReadErrorTextAsync(refused), StringComparison.Ordinal);
        }

        Assert.Equal(1, await factory.Database.ScalarAsync<int>(
            $"""
            SELECT COUNT(*) FROM Triage AS t
            INNER JOIN TriageHistory AS h ON h.TriageCaseId = t.CaseId
            WHERE t.CaseId = '{caseId:D}' AND t.OriginReceiptId = '{receiptId:D}'
              AND t.NormalizedVehicleRegistration = N'VN64WNG'
              AND h.EventType = N'triage_created' AND h.ActorKind = N'Automation'
            """));
    }

    [Fact]
    public async Task WorkCentreDismissNeedsTheCasesScopeAndHidesTheRecordInTheActorsName()
    {
        using var factory = new IntakeWebApplicationFactory(TimeProvider.System);
        using var mcpFactory = WithAutomationMcp(factory);
        using var client = mcpFactory.CreateClient();
        var recordId = Guid.NewGuid();

        var intakeOnly = await RequestTokenAsync(client, "automation.intake");
        using (var denied = await PostMcpAsync(client, intakeOnly, ToolCallPayload(1, "pegasus_work_centre_dismiss", new
        {
            recordId,
            operationKey = "mcp:dismiss-scope"
        })))
        {
            await AssertScopeDeniedAsync(denied, AutomationMcp.CasesScope);
        }

        var token = await RequestTokenAsync(client, "automation.cases");
        using (var response = await PostMcpAsync(client, token, ToolCallPayload(2, "pegasus_work_centre_dismiss", new
        {
            recordId,
            operationKey = "mcp:dismiss-1"
        })))
        {
            Assert.Equal(recordId, (await ReadStructuredContentAsync(response)).GetProperty("recordId").GetGuid());
        }

        Assert.Equal(1, await (await factory.DatabaseAsync).ScalarAsync<int>(
            $"""
            SELECT COUNT(*) FROM WorkCentreDismissals
            WHERE RecordId = '{recordId:D}' AND DismissedBySubjectId = N'{ClientId}'
            """));

        // The key only labels the call's history, so a dismissal without one
        // is made and recorded all the same.
        var keyless = Guid.NewGuid();
        using (var response = await PostMcpAsync(client, token, ToolCallPayload(3, "pegasus_work_centre_dismiss", new
        {
            recordId = keyless
        })))
        {
            Assert.Equal(keyless, (await ReadStructuredContentAsync(response)).GetProperty("recordId").GetGuid());
        }

        Assert.Equal(1, await (await factory.DatabaseAsync).ScalarAsync<int>(
            $"""
            SELECT COUNT(*) FROM WorkCentreDismissals
            WHERE RecordId = '{keyless:D}' AND DismissedBySubjectId = N'{ClientId}'
            """));
        Assert.Equal(1, await (await factory.DatabaseAsync).ScalarAsync<int>(
            $"""
            SELECT COUNT(*) FROM ActionHistory
            WHERE AggregateType = N'automation_mcp'
              AND AggregateId = N'{keyless:D}'
              AND EventKind = N'pegasus_work_centre_dismiss'
              AND Outcome = N'Succeeded'
            """));
    }

    [Fact]
    public async Task IntakeActsNeedTheIntakeScope()
    {
        using var factory = new IntakeWebApplicationFactory(TimeProvider.System);
        using var mcpFactory = WithAutomationMcp(factory);
        using var client = mcpFactory.CreateClient();
        var casesOnly = await RequestTokenAsync(client, "automation.cases");

        var payloads = new[]
        {
            ToolCallPayload(1, "pegasus_intake_get", new { receiptId = Guid.NewGuid() }),
            ToolCallPayload(2, "pegasus_intake_action", new
            {
                receiptId = Guid.NewGuid(),
                action = "accept",
                expectedReceiptVersion = 0,
                operationKey = "mcp:intake-scope"
            }),
            ToolCallPayload(3, "pegasus_case_create", new
            {
                principalCode = QdosPrincipal.Code,
                caseType = "Triage",
                vehicleRegistration = "AB12CDE",
                operationKey = "mcp:case-create-scope"
            })
        };
        foreach (var payload in payloads)
        {
            using var response = await PostMcpAsync(client, casesOnly, payload);
            await AssertScopeDeniedAsync(response, AutomationMcp.IntakeScope);
        }
    }
}
