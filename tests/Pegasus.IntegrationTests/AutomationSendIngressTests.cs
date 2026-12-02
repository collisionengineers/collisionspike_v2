using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Pegasus.Core.AiWork;
using Pegasus.Core.Cases;
using Pegasus.Core.Identity;
using Pegasus.Core.Operations;
using Pegasus.Core.Reports;
using Pegasus.Infrastructure.Persistence;
using Pegasus.Web.Presentation;
using Pegasus.Web.Mcp;
using static Pegasus.IntegrationTests.AutomationMcpTestSupport;

namespace Pegasus.IntegrationTests;

/// <summary>
/// Caller-equivalent evidence for the Automation Actor's outward sending:
/// real HTTP against the gated /mcp surface and real
/// LocalDB persistence. The send boundaries themselves are recorded, so each
/// test proves the tool hands the staff command the Automation Actor and what
/// staff would choose; the boundaries' own persistence is proved by
/// StaffMailSendPersistenceTests and the report delivery tests.
/// </summary>
[Trait("Category", "SqlServer")]
public sealed class AutomationSendIngressTests
{
    private static readonly string[] Handler = ["handler@principal.example"];
    private static readonly string[] Desk = ["desk@principal.example"];
    private static readonly string[] Invoice = ["Invoice"];
    private static readonly string[] FeeNote = ["FeeNote"];
    private static readonly string[] NoCompanion = [];
    private static readonly string[] SentFileNames = ["PK12 TMZ Repairable report.pdf"];
    private static readonly string[] NotAnAddress = ["not an address"];

    private const string SendScopes = "automation.cases automation.send";

    [Fact]
    public async Task SendingNeedsTheSendScope()
    {
        using var factory = new IntakeWebApplicationFactory(TimeProvider.System);
        using var mcpFactory = WithAutomationMcp(factory);
        var caseId = await SeedAcceptedCaseAsync(mcpFactory);
        using var client = mcpFactory.CreateClient();
        // Every casework scope but sending: a grant can hold casework without sending.
        var token = await RequestTokenAsync(client, AllScopes + " automation.jobs");

        using (var mail = await PostMcpAsync(client, token, ToolCallPayload(1, "pegasus_mail_send", new
        {
            mode = "chaser",
            caseId,
            expectedVersion = 0,
            subject = "Subject",
            body = "Body",
            operationKey = "mcp:no-send-scope-mail",
            to = Handler,
        })))
        {
            await AssertScopeDeniedAsync(mail, AutomationMcp.SendScope);
        }
        using (var report = await PostMcpAsync(client, token, ToolCallPayload(2, "pegasus_report_send", new
        {
            caseId,
            expectedVersion = 0,
            operationKey = "mcp:no-send-scope-report",
            coveringMessage = "Please find our report attached.",
        })))
        {
            await AssertScopeDeniedAsync(report, AutomationMcp.SendScope);
        }

        // Each send tool refuses the token before it runs.
        Assert.Equal(2, await CountScopeDenialsAsync(factory));
    }

    [Fact]
    public async Task ReportSendHandsTheStaffCommandTheAutomationActorAndTheChosenDelivery()
    {
        var generationId = Guid.NewGuid();
        var sends = new RecordingReportSend();
        var mailbox = OutgoingMailbox();
        using var factory = new IntakeWebApplicationFactory(TimeProvider.System);
        using var mcpFactory = WithAutomationMcp(factory).WithWebHostBuilder(builder =>
            builder.ConfigureServices(services =>
            {
                services.RemoveAll<ISendCaseReport>();
                services.AddSingleton<ISendCaseReport>(sends);
                services.RemoveAll<IApprovedMailboxStore>();
                services.AddSingleton<IApprovedMailboxStore>(new FixedMailboxes(mailbox));
                WithCurrentGeneration(services, generationId);
            }));
        var caseId = await SeedAcceptedCaseAsync(mcpFactory);
        using var client = mcpFactory.CreateClient();
        var token = await RequestTokenAsync(client, SendScopes);
        await EnsureInReviewAsync(mcpFactory, client, token, caseId);
        var version = await GetWorkflowVersionAsync(mcpFactory, caseId);

        using (var badAttach = await PostMcpAsync(client, token, ToolCallPayload(10, "pegasus_report_send", new
        {
            caseId,
            expectedVersion = version,
            operationKey = "mcp:report-send-bad-attach",
            coveringMessage = "Please find our report attached.",
            attach = Invoice,
        })))
        {
            Assert.Contains("attach takes", await ReadErrorTextAsync(badAttach), StringComparison.Ordinal);
        }
        Assert.Empty(sends.Requests);

        using var sent = await PostMcpAsync(client, token, ToolCallPayload(11, "pegasus_report_send", new
        {
            caseId,
            expectedVersion = version,
            operationKey = "mcp:report-send",
            coveringMessage = "Please find our report attached.",
            to = Handler,
            cc = Desk,
            attach = FeeNote,
            fromMailbox = mailbox.Address,
            subject = "Our report on PK12 TMZ",
            attachmentNames = new Dictionary<string, string> { ["FeeNote"] = "Fee.pdf" },
        }));
        var result = await ReadStructuredContentAsync(sent);
        Assert.Equal(generationId, result.GetProperty("generationId").GetGuid());
        Assert.Equal(nameof(StaffMailState.Submitted), result.GetProperty("state").GetString());
        Assert.Equal("current", result.GetProperty("work").GetString());

        var request = Assert.Single(sends.Requests);
        Assert.Equal(ActorKind.Automation, request.Actor.Kind);
        Assert.Equal(ClientId, request.Actor.SubjectId);
        Assert.Equal(caseId, request.CaseId);
        Assert.Equal(version, request.ExpectedCaseVersion);
        Assert.False(string.IsNullOrWhiteSpace(request.LeaseToken));
        Assert.Equal(generationId, request.GenerationId);
        Assert.Equal(CurrentGeneration.Version, request.ExpectedGenerationVersion);
        Assert.Equal("mcp:report-send", request.OperationKey);
        Assert.Equal("Please find our report attached.", request.CoveringMessage);
        Assert.Equal(["handler@principal.example"], request.ReviewedRecipients!.To);
        Assert.Equal(["desk@principal.example"], request.ReviewedRecipients.Cc);
        // The subject and the documents' names, as the Case page's composer posts them (v48).
        Assert.Equal("Our report on PK12 TMZ", request.Subject);
        Assert.Equal("Fee.pdf", request.AttachmentNames![CaseReportArtifactKind.FeeNote]);
        Assert.Single(request.AttachmentNames);
        Assert.Equal([CaseReportArtifactKind.FeeNote], request.Attach);
        Assert.Equal(CaseWorkSelector.Current, request.Work);
        // No instruction e-mail to reply to: the report leaves the named Outgoing mailbox.
        Assert.Equal(mailbox.Id, request.FromMailboxId);
        // Delete case correspondence was not asked for.
        Assert.False(request.TidiesCaseCorrespondence);

        Assert.Equal(1, await (await factory.DatabaseAsync).ScalarAsync<int>(
            $"""
            SELECT COUNT(*) FROM ActionHistory
            WHERE AggregateType = N'automation_mcp'
              AND ActorKind = N'Automation'
              AND EventKind = N'pegasus_report_send'
              AND AggregateId = N'{caseId:D}'
              AND Outcome = N'Succeeded'
            """));
    }

    /// <summary>
    /// deleteCaseCorrespondence is the Send report dialog's Delete case
    /// correspondence tick: the report send carries it to the
    /// staff command.
    /// </summary>
    [Fact]
    public async Task ReportSendCarriesDeleteCaseCorrespondence()
    {
        var generationId = Guid.NewGuid();
        var sends = new RecordingReportSend();
        var mailbox = OutgoingMailbox();
        using var factory = new IntakeWebApplicationFactory(TimeProvider.System);
        using var mcpFactory = WithAutomationMcp(factory).WithWebHostBuilder(builder =>
            builder.ConfigureServices(services =>
            {
                services.RemoveAll<ISendCaseReport>();
                services.AddSingleton<ISendCaseReport>(sends);
                services.RemoveAll<IApprovedMailboxStore>();
                services.AddSingleton<IApprovedMailboxStore>(new FixedMailboxes(mailbox));
                WithCurrentGeneration(services, generationId);
            }));
        var caseId = await SeedAcceptedCaseAsync(mcpFactory);
        using var client = mcpFactory.CreateClient();
        var token = await RequestTokenAsync(client, SendScopes);
        await EnsureInReviewAsync(mcpFactory, client, token, caseId);
        var version = await GetWorkflowVersionAsync(mcpFactory, caseId);

        using var sent = await PostMcpAsync(client, token, ToolCallPayload(16, "pegasus_report_send", new
        {
            caseId,
            expectedVersion = version,
            operationKey = "mcp:report-send-delete-correspondence",
            coveringMessage = "Please find our report attached.",
            to = Handler,
            fromMailbox = mailbox.Address,
            deleteCaseCorrespondence = true,
        }));
        var result = await ReadStructuredContentAsync(sent);
        Assert.Equal(nameof(StaffMailState.Submitted), result.GetProperty("state").GetString());

        var request = Assert.Single(sends.Requests);
        Assert.Equal(caseId, request.CaseId);
        Assert.True(request.TidiesCaseCorrespondence);
        // No offered Case file was named, nor any Case file renamed.
        Assert.Null(request.OfferedFileIds);
        Assert.Null(request.CaseFileNames);
    }

    /// <summary>
    /// caseDocumentIds names the offered Case files to attach, as the Send
    /// report dialog's unticked rows do when ticked: the send carries
    /// them to the staff command, which refuses one the plan does not offer.
    /// caseDocumentNames carries the names given the Case's files by
    /// occurrence, a blank one dropped; a key that is not an
    /// occurrence identifier is refused before anything is sent.
    /// </summary>
    [Fact]
    public async Task ReportSendCarriesTheOfferedCaseFilesNamed()
    {
        var generationId = Guid.NewGuid();
        var sends = new RecordingReportSend();
        var mailbox = OutgoingMailbox();
        var invoice = Guid.NewGuid();
        var estimate = Guid.NewGuid();
        using var factory = new IntakeWebApplicationFactory(TimeProvider.System);
        using var mcpFactory = WithAutomationMcp(factory).WithWebHostBuilder(builder =>
            builder.ConfigureServices(services =>
            {
                services.RemoveAll<ISendCaseReport>();
                services.AddSingleton<ISendCaseReport>(sends);
                services.RemoveAll<IApprovedMailboxStore>();
                services.AddSingleton<IApprovedMailboxStore>(new FixedMailboxes(mailbox));
                WithCurrentGeneration(services, generationId);
            }));
        var caseId = await SeedAcceptedCaseAsync(mcpFactory);
        using var client = mcpFactory.CreateClient();
        var token = await RequestTokenAsync(client, SendScopes);
        await EnsureInReviewAsync(mcpFactory, client, token, caseId);
        var version = await GetWorkflowVersionAsync(mcpFactory, caseId);

        using var sent = await PostMcpAsync(client, token, ToolCallPayload(17, "pegasus_report_send", new
        {
            caseId,
            expectedVersion = version,
            operationKey = "mcp:report-send-offered-files",
            coveringMessage = "Please find our report attached.",
            to = Handler,
            fromMailbox = mailbox.Address,
            caseDocumentIds = new[] { invoice, estimate },
            caseDocumentNames = new Dictionary<string, string>
            {
                [invoice.ToString("D")] = "Repair invoice.jpg",
                [estimate.ToString("D")] = " "
            },
        }));
        var result = await ReadStructuredContentAsync(sent);
        Assert.Equal(nameof(StaffMailState.Submitted), result.GetProperty("state").GetString());

        var request = Assert.Single(sends.Requests);
        Assert.Equal(caseId, request.CaseId);
        Assert.Equal([invoice, estimate], request.OfferedFileIds);
        var named = Assert.Single(request.CaseFileNames!);
        Assert.Equal((invoice, "Repair invoice.jpg"), (named.Key, named.Value));

        using var refused = await PostMcpAsync(client, token, ToolCallPayload(18, "pegasus_report_send", new
        {
            caseId,
            expectedVersion = version,
            operationKey = "mcp:report-send-offered-file-names",
            coveringMessage = "Please find our report attached.",
            to = Handler,
            fromMailbox = mailbox.Address,
            caseDocumentNames = new Dictionary<string, string> { ["invoice"] = "Repair invoice.jpg" },
        }));
        Assert.Contains(
            "caseDocumentNames is keyed by the occurrence identifiers",
            await ReadErrorTextAsync(refused),
            StringComparison.Ordinal);
        Assert.Single(sends.Requests);
    }

    [Fact]
    public async Task OmittedRecipientsSendToThePrincipalsSuggestedRecipients()
    {
        var sends = new RecordingReportSend();
        var generationId = Guid.NewGuid();
        using var factory = new IntakeWebApplicationFactory(TimeProvider.System);
        using var mcpFactory = WithAutomationMcp(factory).WithWebHostBuilder(builder =>
            builder.ConfigureServices(services =>
            {
                services.RemoveAll<ISendCaseReport>();
                services.AddSingleton<ISendCaseReport>(sends);
                WithCurrentGeneration(services, generationId);
            }));
        var caseId = await SeedAcceptedCaseAsync(mcpFactory);
        using var client = mcpFactory.CreateClient();
        var token = await RequestTokenAsync(client, SendScopes);
        await EnsureInReviewAsync(mcpFactory, client, token, caseId);
        var version = await GetWorkflowVersionAsync(mcpFactory, caseId);

        using var sent = await PostMcpAsync(client, token, ToolCallPayload(12, "pegasus_report_send", new
        {
            caseId,
            expectedVersion = version,
            operationKey = "mcp:report-send-suggested",
            coveringMessage = "Please find our report attached.",
        }));
        _ = await ReadStructuredContentAsync(sent);

        var request = Assert.Single(sends.Requests);
        // No review: the send boundary addresses the Principal's suggested recipients.
        Assert.Null(request.ReviewedRecipients);
        // No choice: every confirmed document the generation holds attaches.
        Assert.Null(request.Attach);
    }

    /// <summary>
    /// An empty attach is a choice of no companion, so the send boundary
    /// attaches the report alone; the result
    /// lists the file names the e-mail carries.
    /// </summary>
    [Fact]
    public async Task AnEmptyAttachIsTheReportAloneAndTheResultListsTheFilesSent()
    {
        var sends = new RecordingReportSend();
        var generationId = Guid.NewGuid();
        using var factory = new IntakeWebApplicationFactory(TimeProvider.System);
        using var mcpFactory = WithAutomationMcp(factory).WithWebHostBuilder(builder =>
            builder.ConfigureServices(services =>
            {
                services.RemoveAll<ISendCaseReport>();
                services.AddSingleton<ISendCaseReport>(sends);
                WithCurrentGeneration(services, generationId);
            }));
        var caseId = await SeedAcceptedCaseAsync(mcpFactory);
        using var client = mcpFactory.CreateClient();
        var token = await RequestTokenAsync(client, SendScopes);
        await EnsureInReviewAsync(mcpFactory, client, token, caseId);
        var version = await GetWorkflowVersionAsync(mcpFactory, caseId);

        using var sent = await PostMcpAsync(client, token, ToolCallPayload(13, "pegasus_report_send", new
        {
            caseId,
            expectedVersion = version,
            operationKey = "mcp:report-send-report-alone",
            coveringMessage = "Please find our report attached.",
            attach = NoCompanion,
        }));
        var result = await ReadStructuredContentAsync(sent);

        var request = Assert.Single(sends.Requests);
        Assert.NotNull(request.Attach);
        Assert.Empty(request.Attach);
        Assert.Equal(
            SentFileNames,
            result.GetProperty("attachments").EnumerateArray().Select(name => name.GetString()!).ToArray());
    }

    /// <summary>
    /// #1910: attachmentNames reads as the Case page posts its names. A blank
    /// name keeps the document's delivery name, as an unrenamed Files row
    /// does, and a kind named twice once its key is trimmed is refused in
    /// words, before anything is sent.
    /// </summary>
    [Fact]
    public async Task ABlankAttachmentNameKeepsTheDeliveryNameAndAKindNamedTwiceIsRefused()
    {
        var sends = new RecordingReportSend();
        var generationId = Guid.NewGuid();
        using var factory = new IntakeWebApplicationFactory(TimeProvider.System);
        using var mcpFactory = WithAutomationMcp(factory).WithWebHostBuilder(builder =>
            builder.ConfigureServices(services =>
            {
                services.RemoveAll<ISendCaseReport>();
                services.AddSingleton<ISendCaseReport>(sends);
                WithCurrentGeneration(services, generationId);
            }));
        var caseId = await SeedAcceptedCaseAsync(mcpFactory);
        using var client = mcpFactory.CreateClient();
        var token = await RequestTokenAsync(client, SendScopes);
        await EnsureInReviewAsync(mcpFactory, client, token, caseId);
        var version = await GetWorkflowVersionAsync(mcpFactory, caseId);

        using (var twice = await PostMcpAsync(client, token, ToolCallPayload(14, "pegasus_report_send", new
        {
            caseId,
            expectedVersion = version,
            operationKey = "mcp:report-send-named-twice",
            coveringMessage = "Please find our report attached.",
            attachmentNames = new Dictionary<string, string>
            {
                ["FeeNote"] = "Fee.pdf",
                [" FeeNote "] = "Our fee.pdf",
            },
        })))
        {
            Assert.Contains("names FeeNote more than once", await ReadErrorTextAsync(twice), StringComparison.Ordinal);
        }
        Assert.Empty(sends.Requests);

        using var blank = await PostMcpAsync(client, token, ToolCallPayload(15, "pegasus_report_send", new
        {
            caseId,
            expectedVersion = version,
            operationKey = "mcp:report-send-blank-name",
            coveringMessage = "Please find our report attached.",
            attachmentNames = new Dictionary<string, string>
            {
                ["AssessmentReport"] = "  ",
                ["FeeNote"] = "Our fee.pdf",
            },
        }));
        await ReadStructuredContentAsync(blank);

        var request = Assert.Single(sends.Requests);
        var names = Assert.IsAssignableFrom<IReadOnlyDictionary<CaseReportArtifactKind, string>>(request.AttachmentNames);
        Assert.Equal("Our fee.pdf", Assert.Single(names, pair => pair.Key == CaseReportArtifactKind.FeeNote).Value);
        Assert.False(names.ContainsKey(CaseReportArtifactKind.AssessmentReport));
    }

    /// <summary>
    /// A report send whose provider answer is ambiguous answers its Unknown
    /// operation and the file names the e-mail carries, as a returned Unknown
    /// does, never "The automation action failed.".
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AReportSendWithAnUnknownOutcomeAnswersItsUnknownOperation(bool timedOut)
    {
        var sends = new RecordingReportSend { ProviderFault = AmbiguousProviderAnswer(timedOut) };
        var generationId = Guid.NewGuid();
        using var factory = new IntakeWebApplicationFactory(TimeProvider.System);
        using var mcpFactory = WithAutomationMcp(factory).WithWebHostBuilder(builder =>
            builder.ConfigureServices(services =>
            {
                services.RemoveAll<ISendCaseReport>();
                services.AddSingleton<ISendCaseReport>(sends);
                WithCurrentGeneration(services, generationId);
            }));
        var caseId = await SeedAcceptedCaseAsync(mcpFactory);
        using var client = mcpFactory.CreateClient();
        var token = await RequestTokenAsync(client, SendScopes);
        await EnsureInReviewAsync(mcpFactory, client, token, caseId);
        var version = await GetWorkflowVersionAsync(mcpFactory, caseId);

        using var sent = await PostMcpAsync(client, token, ToolCallPayload(14, "pegasus_report_send", new
        {
            caseId,
            expectedVersion = version,
            operationKey = "mcp:report-send-unknown",
            coveringMessage = "Please find our report attached.",
            attach = NoCompanion,
        }));
        var result = await ReadStructuredContentAsync(sent);

        Assert.Single(sends.Requests);
        Assert.Equal(nameof(StaffMailState.Unknown), result.GetProperty("state").GetString());
        Assert.Equal(
            SentFileNames,
            result.GetProperty("attachments").EnumerateArray().Select(name => name.GetString()!).ToArray());
    }

    /// <summary>
    /// A mail send whose provider answer is ambiguous answers its Unknown
    /// operation, as a returned Unknown does, and is recorded as a call that
    /// succeeded, never "The automation action failed.".
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AMailSendWithAnUnknownOutcomeAnswersItsUnknownOperation(bool timedOut)
    {
        var mail = new RecordingMailSend { ProviderFault = AmbiguousProviderAnswer(timedOut) };
        var mailbox = OutgoingMailbox();
        using var factory = new IntakeWebApplicationFactory(TimeProvider.System);
        using var mcpFactory = WithMailSend(factory, mail, mailbox);
        var caseId = await SeedAcceptedCaseAsync(mcpFactory);
        using var client = mcpFactory.CreateClient();
        var token = await RequestTokenAsync(client, SendScopes);
        var version = await GetWorkflowVersionAsync(mcpFactory, caseId);

        using var sent = await PostMcpAsync(client, token, ToolCallPayload(27, "pegasus_mail_send", new
        {
            mode = "chaser",
            caseId,
            expectedVersion = version,
            subject = "Images",
            body = "Please send the images.",
            operationKey = "mcp:mail-unknown",
            to = Handler,
            fromMailbox = mailbox.Address,
        }));
        var result = await ReadStructuredContentAsync(sent);

        Assert.Single(mail.Commands);
        Assert.Equal(nameof(StaffMailState.Unknown), result.GetProperty("state").GetString());
        Assert.Equal("provider_outcome_unknown", result.GetProperty("failureCode").GetString());
        Assert.Equal(1, await (await factory.DatabaseAsync).ScalarAsync<int>(
            $"""
            SELECT COUNT(*) FROM ActionHistory
            WHERE AggregateType = N'automation_mcp'
              AND EventKind = N'pegasus_mail_send'
              AND AggregateId = N'{caseId:D}'
              AND Outcome = N'Succeeded'
            """));
    }

    /// <summary>
    /// mode chaser is the Case's Send chaser (operator, 12 October 2026): a
    /// Case with no instruction e-mail to reply to sends a new message from
    /// the Outgoing mailbox fromMailbox names, recorded as the Case's chaser.
    /// </summary>
    [Fact]
    public async Task AChaserWithoutAnInstructionEmailIsANewMessageFromTheNamedMailbox()
    {
        var mail = new RecordingMailSend();
        var mailbox = OutgoingMailbox();
        using var factory = new IntakeWebApplicationFactory(TimeProvider.System);
        using var mcpFactory = WithMailSend(factory, mail, mailbox);
        var caseId = await SeedAcceptedCaseAsync(mcpFactory);
        using var client = mcpFactory.CreateClient();
        var token = await RequestTokenAsync(client, SendScopes);
        var version = await GetWorkflowVersionAsync(mcpFactory, caseId);

        // Refusals before anything is sent.
        using (var stale = await PostMcpAsync(client, token, ToolCallPayload(20, "pegasus_mail_send", new
        {
            mode = "chaser", caseId, expectedVersion = version + 7, subject = "Images", body = "Please send the images.",
            operationKey = "mcp:mail-stale", to = Handler, fromMailbox = mailbox.Address,
        })))
        {
            Assert.Contains("changed since it was read", await ReadErrorTextAsync(stale), StringComparison.Ordinal);
        }
        using (var noMessage = await PostMcpAsync(client, token, ToolCallPayload(21, "pegasus_mail_send", new
        {
            mode = "reply", caseId, expectedVersion = version, subject = "Re: Images", body = "Thanks.",
            operationKey = "mcp:mail-reply-no-message",
        })))
        {
            Assert.Contains("needs messageId", await ReadErrorTextAsync(noMessage), StringComparison.Ordinal);
        }
        using (var badAddress = await PostMcpAsync(client, token, ToolCallPayload(22, "pegasus_mail_send", new
        {
            mode = "chaser", caseId, expectedVersion = version, subject = "Images", body = "Please send the images.",
            operationKey = "mcp:mail-bad-address", to = NotAnAddress, fromMailbox = mailbox.Address,
        })))
        {
            Assert.Contains("plain e-mail address", await ReadErrorTextAsync(badAddress), StringComparison.Ordinal);
        }
        using (var noFrom = await PostMcpAsync(client, token, ToolCallPayload(24, "pegasus_mail_send", new
        {
            mode = "chaser", caseId, expectedVersion = version, subject = "Images", body = "Please send the images.",
            operationKey = "mcp:mail-no-from", to = Handler,
        })))
        {
            Assert.Contains(new CaseMailSenderRequiredException().Message, await ReadErrorTextAsync(noFrom), StringComparison.Ordinal);
        }
        using (var unknownFrom = await PostMcpAsync(client, token, ToolCallPayload(25, "pegasus_mail_send", new
        {
            mode = "chaser", caseId, expectedVersion = version, subject = "Images", body = "Please send the images.",
            operationKey = "mcp:mail-unknown-from", to = Handler, fromMailbox = "someone@example.invalid",
        })))
        {
            Assert.Contains("not an Outgoing approved mailbox", await ReadErrorTextAsync(unknownFrom), StringComparison.Ordinal);
        }
        using (var forwardFrom = await PostMcpAsync(client, token, ToolCallPayload(26, "pegasus_mail_send", new
        {
            mode = "forward", caseId, expectedVersion = version, subject = "Fw: Images", body = "For you.",
            operationKey = "mcp:mail-forward-from", to = Handler, fromMailbox = mailbox.Address,
        })))
        {
            Assert.Contains("fromMailbox does not apply to forward", await ReadErrorTextAsync(forwardFrom), StringComparison.Ordinal);
        }
        Assert.Empty(mail.Commands);

        using var sent = await PostMcpAsync(client, token, ToolCallPayload(23, "pegasus_mail_send", new
        {
            mode = "chaser",
            caseId,
            expectedVersion = version,
            subject = "Images",
            body = "Please send the images.",
            operationKey = "mcp:mail-new",
            to = Handler,
            cc = Desk,
            fromMailbox = mailbox.Address,
        }));
        var result = await ReadStructuredContentAsync(sent);
        Assert.Equal("chaser", result.GetProperty("mode").GetString());
        Assert.Equal(nameof(StaffMailPurpose.CaseChaser), result.GetProperty("purpose").GetString());
        Assert.Equal(nameof(StaffMailState.Submitted), result.GetProperty("state").GetString());
        Assert.Equal(caseId, result.GetProperty("caseId").GetGuid());
        Assert.True(!result.TryGetProperty("messageId", out var answered)
            || answered.ValueKind == JsonValueKind.Null);

        var command = Assert.Single(mail.Commands);
        Assert.Equal(ActorKind.Automation, command.Actor.Kind);
        Assert.Equal(ClientId, command.Actor.SubjectId);
        Assert.Equal(mailbox.Id, command.ApprovedMailboxId);
        Assert.Equal(mailbox.Generation, command.ExpectedMailboxGeneration);
        Assert.Equal(StaffMailPurpose.CaseChaser, command.Purpose);
        Assert.Equal(caseId, command.ContextId);
        Assert.Equal(version, command.ExpectedContextVersion);
        Assert.Equal(StaffMailComposeMode.New, command.ComposeMode);
        Assert.Null(command.OriginalMessage);
        Assert.Equal(["handler@principal.example"], command.To.Select(item => item.Address));
        Assert.Equal(["desk@principal.example"], command.Cc.Select(item => item.Address));
        Assert.Equal("Images", command.Subject);
        Assert.Equal("Please send the images.", command.Body);
        Assert.Empty(command.Attachments);
        Assert.Equal("mcp:mail-new", command.OperationKey);

        Assert.Equal(1, await (await factory.DatabaseAsync).ScalarAsync<int>(
            $"""
            SELECT COUNT(*) FROM ActionHistory
            WHERE AggregateType = N'automation_mcp'
              AND ActorKind = N'Automation'
              AND EventKind = N'pegasus_mail_send'
              AND AggregateId = N'{caseId:D}'
              AND Outcome = N'Succeeded'
            """));
    }

    /// <summary>
    /// resolveQuery (operator, 11 October 2026) is the composer's Also resolve
    /// query tick: a reply carries it to the staff send command, which
    /// resolves the Case's open queries once the Sent item is observed, and
    /// any other mode refuses it before anything is sent.
    /// </summary>
    [Fact]
    public async Task ResolveQueryRidesAReplyAndIsRefusedOnAChaser()
    {
        const string graphId = "mcp-reply-query";
        const string address = "replies@collisionengineers.example";
        var mail = new RecordingMailSend();
        var mailbox = OutgoingMailbox() with { Id = TestMailboxId.From(graphId), Address = address };
        using var factory = new IntakeWebApplicationFactory(TimeProvider.System);
        using var mcpFactory = WithMailSend(factory, mail, mailbox);
        var caseId = await SeedAcceptedCaseAsync(mcpFactory);
        var messageId = await SeedRetainedMessageAsync(mcpFactory, graphId, address);
        using var client = mcpFactory.CreateClient();
        var token = await RequestTokenAsync(client, SendScopes);
        var version = await GetWorkflowVersionAsync(mcpFactory, caseId);

        using (var refused = await PostMcpAsync(client, token, ToolCallPayload(40, "pegasus_mail_send", new
        {
            mode = "chaser", caseId, expectedVersion = version, subject = "Images", body = "Please send the images.",
            operationKey = "mcp:mail-new-resolve", to = Handler, fromMailbox = address, markQueryDone = true,
        })))
        {
            Assert.Contains("markQueryDone applies to reply and reply_all only", await ReadErrorTextAsync(refused), StringComparison.Ordinal);
        }
        Assert.Empty(mail.Commands);

        using var sent = await PostMcpAsync(client, token, ToolCallPayload(41, "pegasus_mail_send", new
        {
            mode = "reply",
            caseId,
            expectedVersion = version,
            messageId,
            subject = "Re: The labour rate",
            body = "The labour rate is as reported.",
            operationKey = "mcp:mail-reply-resolve",
            markQueryDone = true,
        }));
        var result = await ReadStructuredContentAsync(sent);
        Assert.Equal("reply", result.GetProperty("mode").GetString());

        var command = Assert.Single(mail.Commands);
        Assert.Equal(StaffMailComposeMode.Reply, command.ComposeMode);
        Assert.Equal(messageId, command.OriginalMessage?.RetainedMessageId);
        Assert.Equal(caseId, command.ContextId);
        Assert.True(command.MarksQueryDone);
    }

    /// <summary>
    /// aiJobId is the Draft ready Query response job a reply was composed on:
    /// the reply carries it to the staff send command, and a send that leaves
    /// the job as it was says why in aiJobNotCompleted, in the composer's
    /// words (operator, 16 October 2026).
    /// </summary>
    [Fact]
    public async Task AReplyCarriesItsAiJobAndSaysWhenTheSendLeftItAsItWas()
    {
        const string graphId = "mcp-reply-ai-job";
        const string address = "ai-replies@collisionengineers.example";
        var mail = new RecordingMailSend { NextAiJobRefusal = AiJobConfirmRefusal.AlreadyCompleted };
        var mailbox = OutgoingMailbox() with { Id = TestMailboxId.From(graphId), Address = address };
        using var factory = new IntakeWebApplicationFactory(TimeProvider.System);
        using var mcpFactory = WithMailSend(factory, mail, mailbox);
        var caseId = await SeedAcceptedCaseAsync(mcpFactory);
        var messageId = await SeedRetainedMessageAsync(mcpFactory, graphId, address);
        using var client = mcpFactory.CreateClient();
        var token = await RequestTokenAsync(client, SendScopes);
        var version = await GetWorkflowVersionAsync(mcpFactory, caseId);
        var jobId = Guid.NewGuid();

        using var sent = await PostMcpAsync(client, token, ToolCallPayload(42, "pegasus_mail_send", new
        {
            mode = "reply",
            caseId,
            expectedVersion = version,
            messageId,
            subject = "Re: The labour rate",
            body = "The labour rate is as reported.",
            operationKey = "mcp:mail-reply-ai-job",
            aiJobId = jobId,
        }));
        var result = await ReadStructuredContentAsync(sent);

        Assert.Equal(
            OperatorLabels.QueryResponseJobs.NotCompleted(AiJobConfirmRefusal.AlreadyCompleted),
            result.GetProperty("aiJobNotCompleted").GetString());
        Assert.Equal(jobId, Assert.Single(mail.Commands).AiJobId);
    }

    /// <summary>
    /// deleteCaseCorrespondence is taken where the composers offer Delete case
    /// correspondence: a chaser, a forward and a reply to a message
    /// that holds no open query on the Case refuse it before anything is
    /// sent, and a reply to the message's open query carries it to the staff
    /// send command; a reply without it carries none.
    /// </summary>
    [Fact]
    public async Task DeleteCaseCorrespondenceRidesOnlyAReplyToTheMessagesOpenQuery()
    {
        const string graphId = "mcp-reply-delete";
        const string address = "delete-replies@collisionengineers.example";
        var mail = new RecordingMailSend();
        var mailbox = OutgoingMailbox() with { Id = TestMailboxId.From(graphId), Address = address };
        using var factory = new IntakeWebApplicationFactory(TimeProvider.System);
        using var mcpFactory = WithMailSend(factory, mail, mailbox);
        var caseId = await SeedAcceptedCaseAsync(mcpFactory);
        var messageId = await SeedRetainedMessageAsync(mcpFactory, graphId, address);
        using var client = mcpFactory.CreateClient();
        var token = await RequestTokenAsync(client, SendScopes);
        var version = await GetWorkflowVersionAsync(mcpFactory, caseId);

        using (var chaser = await PostMcpAsync(client, token, ToolCallPayload(60, "pegasus_mail_send", new
        {
            mode = "chaser", caseId, expectedVersion = version, subject = "Images", body = "Please send the images.",
            operationKey = "mcp:mail-chaser-delete", to = Handler, fromMailbox = address, deleteCaseCorrespondence = true,
        })))
        {
            Assert.Contains(
                "deleteCaseCorrespondence applies to reply, reply_all and triage_reply only.",
                await ReadErrorTextAsync(chaser),
                StringComparison.Ordinal);
        }
        using (var forward = await PostMcpAsync(client, token, ToolCallPayload(61, "pegasus_mail_send", new
        {
            mode = "forward", caseId, expectedVersion = version, messageId, subject = "Fw: The labour rate", body = "For you.",
            operationKey = "mcp:mail-forward-delete", to = Handler, deleteCaseCorrespondence = true,
        })))
        {
            Assert.Contains(
                "deleteCaseCorrespondence applies to reply, reply_all and triage_reply only.",
                await ReadErrorTextAsync(forward),
                StringComparison.Ordinal);
        }
        using (var noQuery = await PostMcpAsync(client, token, ToolCallPayload(62, "pegasus_mail_send", new
        {
            mode = "reply", caseId, expectedVersion = version, messageId, subject = "Re: The labour rate",
            body = "The labour rate is as reported.", operationKey = "mcp:mail-reply-no-query-delete",
            deleteCaseCorrespondence = true,
        })))
        {
            Assert.Contains(
                "deleteCaseCorrespondence applies to a reply to a message that holds an open query on the Case.",
                await ReadErrorTextAsync(noQuery),
                StringComparison.Ordinal);
        }
        Assert.Empty(mail.Commands);

        await OpenQueryOnMessageAsync(mcpFactory, caseId, messageId);
        version = await GetWorkflowVersionAsync(mcpFactory, caseId);

        using (var sent = await PostMcpAsync(client, token, ToolCallPayload(63, "pegasus_mail_send", new
        {
            mode = "reply",
            caseId,
            expectedVersion = version,
            messageId,
            subject = "Re: The labour rate",
            body = "The labour rate is as reported.",
            operationKey = "mcp:mail-reply-delete",
            deleteCaseCorrespondence = true,
        })))
        {
            var result = await ReadStructuredContentAsync(sent);
            Assert.Equal("reply", result.GetProperty("mode").GetString());
        }
        var command = Assert.Single(mail.Commands);
        Assert.Equal(StaffMailComposeMode.Reply, command.ComposeMode);
        Assert.Equal(messageId, command.OriginalMessage?.RetainedMessageId);
        Assert.Equal(caseId, command.ContextId);
        Assert.True(command.TidiesCaseCorrespondence);

        using (var unticked = await PostMcpAsync(client, token, ToolCallPayload(64, "pegasus_mail_send", new
        {
            mode = "reply",
            caseId,
            expectedVersion = version,
            messageId,
            subject = "Re: The labour rate",
            body = "The labour rate is as reported.",
            operationKey = "mcp:mail-reply-keep",
        })))
        {
            var result = await ReadStructuredContentAsync(unticked);
            Assert.Equal("reply", result.GetProperty("mode").GetString());
        }
        Assert.Equal(2, mail.Commands.Count);
        Assert.False(mail.Commands[1].TidiesCaseCorrespondence);
    }

    /// <summary>
    /// triage_reply takes deleteCaseCorrespondence for the outcome reply alone:
    /// while the Triage's reply is still the chaser it is refused
    /// before anything is sent.
    /// </summary>
    [Fact]
    public async Task DeleteCaseCorrespondenceIsRefusedOnATriageChaser()
    {
        const string graphId = "mcp-triage-chaser";
        const string address = "triage-chaser@collisionengineers.example";
        var mail = new RecordingMailSend();
        var mailbox = OutgoingMailbox() with { Id = TestMailboxId.From(graphId), Address = address };
        using var factory = new IntakeWebApplicationFactory(TimeProvider.System);
        using var mcpFactory = WithMailSend(factory, mail, mailbox);
        await using (var scope = mcpFactory.Services.CreateAsyncScope())
        {
            // The Triage's request arrived in the mailbox the send rig answers from.
            var contextFactory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>();
            await using var context = await contextFactory.CreateDbContextAsync();
            await TestMailboxId.EnsureApprovedAsync(context, graphId, address, SeedUtcNow.AddDays(-1));
            await context.SaveChangesAsync();
        }
        var triage = await QdosTriageIntegrationTests.SeedMailboxTriageAsync(mcpFactory, mailboxAddress: address);
        using var client = mcpFactory.CreateClient();
        var token = await RequestTokenAsync(client, SendScopes);

        using var refused = await PostMcpAsync(client, token, ToolCallPayload(65, "pegasus_mail_send", new
        {
            mode = "triage_reply",
            caseId = triage.TriageCaseId,
            expectedVersion = triage.Version,
            subject = "Re: Originating triage subject",
            body = "Please supply the requested additional vehicle details.",
            operationKey = "mcp:triage-chaser-delete",
            deleteCaseCorrespondence = true,
        }));

        Assert.Contains(
            "deleteCaseCorrespondence applies to the Triage outcome reply, not the chaser.",
            await ReadErrorTextAsync(refused),
            StringComparison.Ordinal);
        Assert.Empty(mail.Commands);
    }

    /// <summary>
    /// The message holds an open query on the Case, as the query ledger opens
    /// one for mail: the query names the receipt the message was retained
    /// under, here the Case's origin receipt.
    /// </summary>
    private static async Task OpenQueryOnMessageAsync(
        WebApplicationFactory<Program> factory, Guid caseId, Guid messageId)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var contextFactory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>();
        await using var context = await contextFactory.CreateDbContextAsync();
        var receiptId = await context.Cases.AsNoTracking()
            .Where(item => item.Id == caseId)
            .Select(item => item.OriginIntakeReceiptId)
            .SingleAsync()
            ?? throw new InvalidOperationException("The seeded case has no origin receipt.");
        var receiptToken = await context.IntakeReceipts.AsNoTracking()
            .Where(item => item.Id == receiptId)
            .Select(item => item.ExternalReceiptToken)
            .SingleAsync();
        var message = await context.RetainedMailboxMessages.SingleAsync(item => item.Id == messageId);
        message.ExternalReceiptToken = receiptToken;
        context.CaseQueries.Add(new()
        {
            Id = Guid.NewGuid(),
            CaseId = caseId,
            Source = nameof(Pegasus.Core.Workflow.CaseQuerySource.Mail),
            IntakeReceiptId = receiptId,
            RaisedAtUtc = SeedUtcNow,
            RaisedByKind = nameof(ActorKind.Staff),
            RaisedBySubjectId = Guid.NewGuid().ToString("D"),
            RaisedOperationKey = $"fixture-query:{Guid.NewGuid():N}"
        });
        var workflow = await context.CaseWorkflows.SingleAsync(item => item.CaseId == caseId);
        workflow.HasOpenQuery = true;
        await context.SaveChangesAsync();
    }

    /// <summary>
    /// A Case that arrived by an approved mailbox: mode chaser is a reply to
    /// its instruction e-mail, by default from the mailbox it arrived in, and
    /// from the Outgoing mailbox fromMailbox names, which still answers the
    /// instruction.
    /// </summary>
    [Fact]
    public async Task AChaserRepliesToTheInstructionEmailFromTheMailboxItArrivedInOrTheOneNamed()
    {
        const string graphId = "mcp-chaser-instruction";
        const string address = "instructions@collisionengineers.example";
        var mail = new RecordingMailSend();
        var mailbox = OutgoingMailbox() with { Id = TestMailboxId.From(graphId), Address = address };
        var other = OutgoingMailbox();
        using var factory = new IntakeWebApplicationFactory(TimeProvider.System);
        using var mcpFactory = WithMailSend(factory, mail, mailbox, other);
        var caseId = await SeedAcceptedCaseAsync(mcpFactory);
        var messageId = await SeedRetainedMessageAsync(mcpFactory, graphId, address);
        await (await factory.DatabaseAsync).ExecuteAsync(
            $"""
            UPDATE RetainedMailboxMessages
            SET ExternalReceiptToken = (
                SELECT receipt.ExternalReceiptToken
                FROM Cases c
                INNER JOIN IntakeReceipts receipt ON receipt.Id = c.OriginIntakeReceiptId
                WHERE c.Id = '{caseId:D}')
            WHERE Id = '{messageId:D}'
            """);
        using var client = mcpFactory.CreateClient();
        var token = await RequestTokenAsync(client, SendScopes);
        var version = await GetWorkflowVersionAsync(mcpFactory, caseId);

        using (var named = await PostMcpAsync(client, token, ToolCallPayload(50, "pegasus_mail_send", new
        {
            mode = "chaser", caseId, expectedVersion = version, subject = "Re: The labour rate", body = "Please send the images.",
            operationKey = "mcp:chaser-instruction-from", to = Handler, fromMailbox = other.Address,
        })))
        {
            var chosen = await ReadStructuredContentAsync(named);
            Assert.Equal(messageId, chosen.GetProperty("messageId").GetGuid());
        }
        var fromNamed = Assert.Single(mail.Commands);
        Assert.Equal(StaffMailComposeMode.Reply, fromNamed.ComposeMode);
        Assert.Equal(other.Id, fromNamed.ApprovedMailboxId);
        Assert.Equal(other.Generation, fromNamed.ExpectedMailboxGeneration);
        Assert.Equal(messageId, fromNamed.OriginalMessage?.RetainedMessageId);
        Assert.Equal(mailbox.Id, fromNamed.OriginalMessage?.ApprovedMailboxId);

        using var sent = await PostMcpAsync(client, token, ToolCallPayload(51, "pegasus_mail_send", new
        {
            mode = "chaser",
            caseId,
            expectedVersion = version,
            subject = "Re: The labour rate",
            body = "Please send the images.",
            operationKey = "mcp:chaser-instruction",
            to = Handler,
        }));
        var result = await ReadStructuredContentAsync(sent);
        Assert.Equal("chaser", result.GetProperty("mode").GetString());
        Assert.Equal(messageId, result.GetProperty("messageId").GetGuid());

        Assert.Equal(2, mail.Commands.Count);
        var command = mail.Commands[1];
        Assert.Equal(StaffMailPurpose.CaseChaser, command.Purpose);
        Assert.Equal(StaffMailComposeMode.Reply, command.ComposeMode);
        Assert.Equal(mailbox.Id, command.ApprovedMailboxId);
        Assert.Equal(messageId, command.OriginalMessage?.RetainedMessageId);
        Assert.Equal(caseId, command.ContextId);
        Assert.Equal(["handler@principal.example"], command.To.Select(item => item.Address));
    }

    /// <summary>
    /// A reply leaves the send-ready Outgoing mailbox fromMailbox names, as
    /// staff choose From, and still answers
    /// the message held in the other mailbox.
    /// </summary>
    [Fact]
    public async Task AReplyLeavesTheMailboxFromMailboxNames()
    {
        const string graphId = "mcp-reply-from";
        const string address = "reply-from@collisionengineers.example";
        var mail = new RecordingMailSend();
        var holding = OutgoingMailbox() with { Id = TestMailboxId.From(graphId), Address = address };
        var other = OutgoingMailbox();
        using var factory = new IntakeWebApplicationFactory(TimeProvider.System);
        using var mcpFactory = WithMailSend(factory, mail, holding, other);
        var caseId = await SeedAcceptedCaseAsync(mcpFactory);
        var messageId = await SeedRetainedMessageAsync(mcpFactory, graphId, address);
        using var client = mcpFactory.CreateClient();
        var token = await RequestTokenAsync(client, SendScopes);
        var version = await GetWorkflowVersionAsync(mcpFactory, caseId);

        using var sent = await PostMcpAsync(client, token, ToolCallPayload(52, "pegasus_mail_send", new
        {
            mode = "reply",
            caseId,
            expectedVersion = version,
            messageId,
            subject = "Re: The labour rate",
            body = "The labour rate is as reported.",
            operationKey = "mcp:mail-reply-from",
            fromMailbox = other.Address,
        }));
        var result = await ReadStructuredContentAsync(sent);
        Assert.Equal("reply", result.GetProperty("mode").GetString());
        Assert.Equal(messageId, result.GetProperty("messageId").GetGuid());

        var command = Assert.Single(mail.Commands);
        Assert.Equal(StaffMailComposeMode.Reply, command.ComposeMode);
        Assert.Equal(other.Id, command.ApprovedMailboxId);
        Assert.Equal(other.Generation, command.ExpectedMailboxGeneration);
        Assert.Equal(messageId, command.OriginalMessage?.RetainedMessageId);
        Assert.Equal(holding.Id, command.OriginalMessage?.ApprovedMailboxId);
    }

    /// <summary>One retained inbox message, written as the poller's retention path writes it.</summary>
    private static async Task<Guid> SeedRetainedMessageAsync(
        WebApplicationFactory<Program> factory,
        string graphId,
        string address)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var contextFactory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>();
        await using (var context = await contextFactory.CreateDbContextAsync())
        {
            await TestMailboxId.EnsureApprovedAsync(context, graphId, address, SeedUtcNow.AddDays(-1));
            await context.SaveChangesAsync();
        }

        const string identity = "mcp-reply-query-0";
        await scope.ServiceProvider.GetRequiredService<EfRetainedMailboxMessageStore>().RetainAsync(
            new(
                TestMailboxId.From(graphId),
                address,
                identity,
                $"{graphId.Length}:{graphId}{identity}",
                SeedUtcNow.AddMinutes(-5),
                1024,
                new string('A', 64),
                new(
                    "inbox",
                    "conversation-mcp-reply-query",
                    $"<{identity}@example.invalid>",
                    [],
                    "handler@principal.example",
                    "A Handler",
                    [address],
                    [],
                    ["handler@principal.example"],
                    "The labour rate",
                    "What labour rate did the report use?",
                    [],
                    IsRead: false),
                SeedUtcNow),
            CancellationToken.None);

        await using var readContext = await contextFactory.CreateDbContextAsync();
        return await readContext.RetainedMailboxMessages
            .AsNoTracking()
            .Where(item => item.MailboxId == TestMailboxId.From(graphId))
            .Select(item => item.Id)
            .SingleAsync();
    }

    /// <summary>
    /// Through the real engine the composition gates sending exactly as it
    /// gates staff: the DevelopmentOffline profile has no mail transport, so
    /// the send is refused with the staff wording and nothing is recorded.
    /// </summary>
    [Fact]
    public async Task WithoutAMailTransportTheSendIsRefusedAsStaffSendsAre()
    {
        using var factory = new IntakeWebApplicationFactory(TimeProvider.System);
        using var mcpFactory = WithAutomationMcp(factory).WithWebHostBuilder(builder =>
            builder.ConfigureServices(services =>
            {
                services.RemoveAll<IApprovedMailboxStore>();
                services.AddSingleton<IApprovedMailboxStore>(new FixedMailboxes(OutgoingMailbox()));
            }));
        var caseId = await SeedAcceptedCaseAsync(mcpFactory);
        using var client = mcpFactory.CreateClient();
        var token = await RequestTokenAsync(client, SendScopes);
        var version = await GetWorkflowVersionAsync(mcpFactory, caseId);

        using var refused = await PostMcpAsync(client, token, ToolCallPayload(30, "pegasus_mail_send", new
        {
            mode = "chaser", caseId, expectedVersion = version, subject = "Images", body = "Please send the images.",
            operationKey = "mcp:mail-offline", to = Handler, fromMailbox = "claims@collisionengineers.example",
        }));

        Assert.Contains("unavailable", await ReadErrorTextAsync(refused), StringComparison.OrdinalIgnoreCase);
        Assert.Equal(0, await (await factory.DatabaseAsync).ScalarAsync<int>("SELECT COUNT(*) FROM StaffMailSendOperations"));
    }

    /// <summary>The real generation store, answering one confirmed current generation for the work.</summary>
    private static void WithCurrentGeneration(IServiceCollection services, Guid generationId)
    {
        var registered = services.Last(item => item.ServiceType == typeof(ICaseReportGenerationStore));
        services.RemoveAll<ICaseReportGenerationStore>();
        services.AddScoped<ICaseReportGenerationStore>(provider => new CurrentGeneration(
            registered.ImplementationFactory is { } create
                ? (ICaseReportGenerationStore)create(provider)
                : (ICaseReportGenerationStore)ActivatorUtilities.CreateInstance(
                    provider, registered.ImplementationType!),
            generationId));
    }
    private static WebApplicationFactory<Program> WithMailSend(
        IntakeWebApplicationFactory factory,
        RecordingMailSend mail,
        params ApprovedMailbox[] mailboxes) =>
        WithAutomationMcp(factory).WithWebHostBuilder(builder =>
            builder.ConfigureServices(services =>
            {
                services.RemoveAll<IStaffMailSend>();
                services.AddSingleton<IStaffMailSend>(mail);
                services.RemoveAll<IApprovedMailboxStore>();
                services.AddSingleton<IApprovedMailboxStore>(new FixedMailboxes(mailboxes));
            }));

    /// <summary>An Outgoing mailbox that can send.</summary>
    private static ApprovedMailbox OutgoingMailbox() => new(
        Guid.NewGuid(),
        "claims@collisionengineers.example",
        [ApprovedMailboxRouteScope.Outgoing],
        ApprovedMailboxState.Approved,
        "graph-mailbox",
        "inbox",
        "sent-items",
        IdentityIsBound: true,
        ActivatedAtUtc: SeedUtcNow,
        Version: 1,
        Generation: 3);

    private sealed class FixedMailboxes(params ApprovedMailbox[] mailboxes) : IApprovedMailboxStore
    {
        public Task<IReadOnlyList<ApprovedMailbox>> ListAsync(CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<ApprovedMailbox>>(mailboxes);

        public Task<ApprovedMailbox> UpdateAsync(UpdateApprovedMailboxRequest request, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<bool> IsApprovedAsync(
            string mailboxAddress, ApprovedMailboxRouteScope routeScope, CancellationToken cancellationToken) =>
            Task.FromResult(mailboxes.Any(mailbox =>
                string.Equals(mailboxAddress, mailbox.Address, StringComparison.OrdinalIgnoreCase)
                && mailbox.RouteScopes.Contains(routeScope)));
    }

    private sealed class RecordingMailSend : IStaffMailSend
    {
        private readonly List<StaffMailSendCommand> commands = [];

        public IReadOnlyList<StaffMailSendCommand> Commands
        {
            get
            {
                lock (commands)
                {
                    return [.. commands];
                }
            }
        }

        /// <summary>The refused AI-job confirm a send that names a job returns.</summary>
        public AiJobConfirmRefusal? NextAiJobRefusal { get; init; }

        /// <summary>When set, the send is recorded Unknown and throws as the engine does on an ambiguous provider answer.</summary>
        public Exception? ProviderFault { get; init; }

        public Task<StaffMailOperation> SendAsync(StaffMailSendCommand command, CancellationToken cancellationToken)
        {
            lock (commands)
            {
                commands.Add(command);
            }
            if (ProviderFault is { } fault)
            {
                throw new StaffMailOutcomeUnknownException(
                    RecordedUnknown(Submitted(command.Purpose, command.ContextId, command.ApprovedMailboxId)), fault);
            }
            return Task.FromResult(Submitted(command.Purpose, command.ContextId, command.ApprovedMailboxId) with
            {
                AiJobRefusal = command.AiJobId is null ? null : NextAiJobRefusal
            });
        }

        public Task<StaffMailOperation?> GetAsync(ActionActor actor, Guid operationId, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<StaffMailOperation?> GetLatestForOriginalAsync(
            ActionActor actor, Guid retainedMessageId, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<StaffMailOperation> CancelAsync(
            ActionActor actor, Guid operationId, long expectedVersion, CancellationToken cancellationToken) =>
            throw new NotSupportedException();
    }

    private sealed class RecordingReportSend : ISendCaseReport
    {
        private readonly List<SendCaseReportRequest> requests = [];

        public IReadOnlyList<SendCaseReportRequest> Requests
        {
            get
            {
                lock (requests)
                {
                    return [.. requests];
                }
            }
        }

        /// <summary>
        /// When set, the send is recorded Unknown and throws as the report send
        /// does on an ambiguous provider answer, carrying the names it sends.
        /// </summary>
        public Exception? ProviderFault { get; init; }

        public Task<StaffMailOperation> ExecuteAsync(SendCaseReportRequest request, CancellationToken cancellationToken)
        {
            lock (requests)
            {
                requests.Add(request);
            }
            if (ProviderFault is { } fault)
            {
                throw new StaffMailOutcomeUnknownException(
                    RecordedUnknown(Submitted(StaffMailPurpose.CaseReport, request.GenerationId, Guid.NewGuid())) with
                    {
                        AttachmentFileNames = SentFileNames
                    },
                    fault);
            }
            return Task.FromResult(Submitted(StaffMailPurpose.CaseReport, request.GenerationId, Guid.NewGuid()) with
            {
                AttachmentFileNames = SentFileNames
            });
        }
    }

    /// <summary>The real generation store, with one confirmed current generation for the work.</summary>
    private sealed class CurrentGeneration(ICaseReportGenerationStore inner, Guid generationId) : ICaseReportGenerationStore
    {
        public const long Version = 2;

        private CaseReportGenerationRecord Record(Guid caseId) => new(
            generationId, caseId, 1, Version, new string('A', 64), null!, "template", "renderer",
            CaseReportGenerationState.Confirmed, SeedUtcNow, null, []);

        public Task<CaseReportGenerationRecord?> GetCurrentAsync(
            ActionActor actor, Guid caseId, CaseWorkSelector work, CancellationToken cancellationToken) =>
            Task.FromResult<CaseReportGenerationRecord?>(Record(caseId));

        public Task<IReadOnlyList<CaseReportGenerationRecord>> ListAsync(
            ActionActor actor, Guid caseId, CaseWorkSelector work, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<CaseReportGenerationRecord>>([Record(caseId)]);

        public Task<CaseReportFreezeResult> FreezeAsync(
            FreezeCaseReportGenerationRequest request, CancellationToken cancellationToken) =>
            inner.FreezeAsync(request, cancellationToken);

        public Task<CaseReportGenerationRecord> ConfirmArtifactAsync(
            ConfirmCaseReportArtifactRequest request, CancellationToken cancellationToken) =>
            inner.ConfirmArtifactAsync(request, cancellationToken);

        public Task<CaseReportGenerationRecord> RecordArtifactOutcomeAsync(
            RecordCaseReportArtifactOutcomeRequest request, CancellationToken cancellationToken) =>
            inner.RecordArtifactOutcomeAsync(request, cancellationToken);

        public Task<CaseReportGenerationRecord?> GetAsync(
            ActionActor actor, Guid caseId, Guid generationId, CancellationToken cancellationToken) =>
            inner.GetAsync(actor, caseId, generationId, cancellationToken);

        public Task<CaseReportGenerationRecord> GetForDeliveryAsync(
            SendCaseReportRequest request, CancellationToken cancellationToken) =>
            inner.GetForDeliveryAsync(request, cancellationToken);

        public Task<int> MarkStaleAsync(Guid caseId, string reasonCode, CancellationToken cancellationToken) =>
            inner.MarkStaleAsync(caseId, reasonCode, cancellationToken);

        public Task RecordDraftPreviewedAsync(
            RecordCaseReportDraftPreviewedRequest request, CancellationToken cancellationToken) =>
            inner.RecordDraftPreviewedAsync(request, cancellationToken);
    }

    private static StaffMailOperation Submitted(StaffMailPurpose purpose, Guid contextId, Guid mailboxId) => new(
        Guid.NewGuid(), StaffMailState.Submitted, StaffMailAttemptStage.ObserveSent, 5, SeedUtcNow,
        SeedUtcNow, null, null, mailboxId, 3, new string('A', 64), SeedUtcNow, null,
        purpose, contextId, 1, null);

    /// <summary>The operation as the engine records it when the provider's answer is ambiguous.</summary>
    private static StaffMailOperation RecordedUnknown(StaffMailOperation operation) => operation with
    {
        State = StaffMailState.Unknown,
        AttemptStage = StaffMailAttemptStage.Send,
        SubmittedAtUtc = null,
        FailureCode = "provider_outcome_unknown"
    };

    /// <summary>What Graph answers that leaves a send's outcome unknown: a 503, or no answer in time.</summary>
    private static Exception AmbiguousProviderAnswer(bool timedOut) => timedOut
        ? new TaskCanceledException("The request timed out.", new TimeoutException())
        : new HttpRequestException("Microsoft Graph returned 503.", null, HttpStatusCode.ServiceUnavailable);
}
