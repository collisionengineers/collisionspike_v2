using System.Globalization;
using System.Net;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Pegasus.Core.Actors;
using Pegasus.Core.Identity;
using Pegasus.Core.Intake;
using Pegasus.Core.Operations;
using Pegasus.Core.Triage;
using Pegasus.Infrastructure.Persistence;
using Pegasus.Web.Authentication;

namespace Pegasus.IntegrationTests;

[Trait("Category", "SqlServer")]
public sealed partial class QdosTriageIntegrationTests
{
    private static readonly DateTimeOffset ChaserNowUtc = new(2031, 5, 6, 10, 30, 0, TimeSpan.Zero);

    [Fact]
    public async Task GetWhenTriageOriginIsMailboxRendersChaserSectionWithPrefilledValues()
    {
        var send = new RecordingStaffMailSend();
        using var baseFactory = new IntakeWebApplicationFactory(useIntegrationTestAuthentication: true);
        using var factory = ConfigureStaffSend(baseFactory, send);
        using var client = factory.CreateClient();

        var fixture = await SeedMailboxTriageAsync(factory);

        using var response = await client.GetAsync($"/Cases/{fixture.TriageCaseId}");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var html = await response.Content.ReadAsStringAsync();

        // The chaser is sent from the composer over the record (v31), and
        // the request e-mail is the Correspondence tab's row.
        Assert.Contains("data-dialog=\"triage-compose-dialog\"", html, StringComparison.Ordinal);
        Assert.Contains("data-triage-reply-form", html, StringComparison.Ordinal);
        Assert.Contains("Send chaser", html, StringComparison.Ordinal);
        Assert.Contains("data-correspondence-row=", html, StringComparison.Ordinal);
        Assert.Contains("reply@example.invalid", html, StringComparison.Ordinal);
        Assert.Contains("Re: Originating triage subject", html, StringComparison.Ordinal);
        Assert.Equal(0, send.SendCalls);
    }

    [Fact]
    public async Task GetWhenTriageOriginIsNotMailboxOmitsChaserSection()
    {
        var send = new RecordingStaffMailSend();
        using var baseFactory = new IntakeWebApplicationFactory(useIntegrationTestAuthentication: true);
        using var factory = ConfigureStaffSend(baseFactory, send);
        using var client = factory.CreateClient();

        var fixture = await SeedNonMailboxTriageAsync(factory);

        using var response = await client.GetAsync($"/Cases/{fixture.TriageCaseId}");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var html = await response.Content.ReadAsStringAsync();

        Assert.DoesNotContain("triage-compose-dialog", html, StringComparison.Ordinal);
        Assert.DoesNotContain("Send chaser", html, StringComparison.Ordinal);
        Assert.Equal(0, send.SendCalls);
    }

    [Fact]
    public async Task SendChaserWhenTriageOriginIsNotMailboxFailsValidationAndDoesNotSend()
    {
        var send = new RecordingStaffMailSend();
        using var baseFactory = new IntakeWebApplicationFactory(useIntegrationTestAuthentication: true);
        using var factory = ConfigureStaffSend(baseFactory, send);
        using var client = factory.CreateClient();

        var fixture = await SeedNonMailboxTriageAsync(factory);
        var token = await IntakeWebDriver.GetAntiforgeryTokenAsync(client);

        using var request = new HttpRequestMessage(
            HttpMethod.Post, $"/Cases/{fixture.TriageCaseId}?handler=TriageSendReply");
        request.Content = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["__RequestVerificationToken"] = token,
            ["expectedVersion"] = fixture.Version.ToString(CultureInfo.InvariantCulture),
            ["operationKey"] = $"retained:{Guid.NewGuid():N}:{Guid.NewGuid():N}",
            ["to"] = "provider@example.invalid",
            ["subject"] = "Chaser subject",
            ["body"] = "Chaser message body."
        });
        using var response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var html = await response.Content.ReadAsStringAsync();
        Assert.Contains(Pegasus.Web.Presentation.OperatorLabels.Triage.ReplyNeedsEmail, html, StringComparison.Ordinal);
        Assert.Equal(0, send.SendCalls);
    }

    [Fact]
    public async Task SendChaserWhenActorLacksCaseworkRightReturnsForbidden()
    {
        var send = new RecordingStaffMailSend();
        using var baseFactory = new IntakeWebApplicationFactory(useIntegrationTestAuthentication: true);
        using var factory = ConfigureStaffSend(baseFactory, send);
        using var client = factory.CreateClient();

        var fixture = await SeedMailboxTriageAsync(factory);
        var token = await IntakeWebDriver.GetAntiforgeryTokenAsync(client);

        using var request = new HttpRequestMessage(
            HttpMethod.Post, $"/Cases/{fixture.TriageCaseId}?handler=TriageSendReply");
        request.Headers.Add("X-Test-Roleless", "1");
        request.Content = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["__RequestVerificationToken"] = token,
            ["expectedVersion"] = fixture.Version.ToString(CultureInfo.InvariantCulture),
            ["operationKey"] = $"retained:{fixture.RetainedMessageId:N}:{Guid.NewGuid():N}",
            ["to"] = "provider@example.invalid",
            ["subject"] = "Chaser subject",
            ["body"] = "Chaser message body."
        });
        using var response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Equal(0, send.SendCalls);
    }

    [Fact]
    public async Task SendChaserWhenValidSendsChaserReplyAndRedirects()
    {
        var send = new RecordingStaffMailSend();
        using var baseFactory = new IntakeWebApplicationFactory(useIntegrationTestAuthentication: true);
        using var factory = ConfigureStaffSend(baseFactory, send);
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            AllowAutoRedirect = false
        });

        var fixture = await SeedMailboxTriageAsync(factory);
        var (operationKey, token) = await TriageChaserTokensAsync(client, $"/Cases/{fixture.TriageCaseId}");

        using var request = new HttpRequestMessage(
            HttpMethod.Post, $"/Cases/{fixture.TriageCaseId}?handler=TriageSendReply");
        request.Content = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["__RequestVerificationToken"] = token,
            ["expectedVersion"] = fixture.Version.ToString(CultureInfo.InvariantCulture),
            ["operationKey"] = operationKey,
            ["to"] = "reply@example.invalid",
            ["cc"] = "supervisor@example.invalid",
            ["subject"] = "Re: Originating triage subject",
            ["body"] = "Please supply the requested additional vehicle details."
        });
        using var response = await client.SendAsync(request);

        var responseHtml = await response.Content.ReadAsStringAsync();
        Assert.True(
            response.StatusCode == HttpStatusCode.Redirect,
            $"Expected redirect, received {(int)response.StatusCode}; validation: {ValidationFailure(responseHtml)}");
        Assert.Equal($"/Cases/{fixture.TriageCaseId:D}", response.Headers.Location?.OriginalString);

        Assert.Equal(1, send.SendCalls);
        var command = Assert.Single(send.Commands);
        Assert.Equal(StaffMailPurpose.TriageChaser, command.Purpose);
        Assert.Equal(fixture.TriageCaseId, command.ContextId);
        Assert.Equal(fixture.Version, command.ExpectedContextVersion);
        Assert.Equal(StaffMailComposeMode.Reply, command.ComposeMode);
        Assert.NotNull(command.OriginalMessage);
        Assert.Equal(fixture.RetainedMessageId, command.OriginalMessage.RetainedMessageId);
        Assert.Equal(fixture.MailboxId, command.OriginalMessage.ApprovedMailboxId);
        Assert.Equal(operationKey, command.OperationKey);
        Assert.Equal("reply@example.invalid", Assert.Single(command.To).Address);
        Assert.Equal("supervisor@example.invalid", Assert.Single(command.Cc).Address);
        Assert.Equal("Re: Originating triage subject", command.Subject);
        Assert.Equal("Please supply the requested additional vehicle details.", command.Body);
    }

    [Fact]
    public async Task SendChaserWhenStaleTriageVersionReturnsErrorWithoutSending()
    {
        var send = new RecordingStaffMailSend();
        using var baseFactory = new IntakeWebApplicationFactory(useIntegrationTestAuthentication: true);
        using var factory = ConfigureStaffSend(baseFactory, send);
        using var client = factory.CreateClient();

        var fixture = await SeedMailboxTriageAsync(factory);
        var token = await IntakeWebDriver.GetAntiforgeryTokenAsync(client);

        using var request = new HttpRequestMessage(
            HttpMethod.Post, $"/Cases/{fixture.TriageCaseId}?handler=TriageSendReply");
        request.Content = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["__RequestVerificationToken"] = token,
            ["expectedVersion"] = (fixture.Version + 5).ToString(CultureInfo.InvariantCulture),
            ["operationKey"] = $"retained:{fixture.RetainedMessageId:N}:{Guid.NewGuid():N}",
            ["to"] = "reply@example.invalid",
            ["subject"] = "Chaser subject",
            ["body"] = "Chaser body."
        });
        using var response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var html = await response.Content.ReadAsStringAsync();
        Assert.Contains("The triage record changed while this was being prepared.", html, StringComparison.Ordinal);
        Assert.Equal(0, send.SendCalls);
    }

    [Fact]
    public async Task SendChaserWhenOperationKeyIsInvalidFailsValidationWithoutSending()
    {
        var send = new RecordingStaffMailSend();
        using var baseFactory = new IntakeWebApplicationFactory(useIntegrationTestAuthentication: true);
        using var factory = ConfigureStaffSend(baseFactory, send);
        using var client = factory.CreateClient();

        var fixture = await SeedMailboxTriageAsync(factory);
        var token = await IntakeWebDriver.GetAntiforgeryTokenAsync(client);

        using var request = new HttpRequestMessage(
            HttpMethod.Post, $"/Cases/{fixture.TriageCaseId}?handler=TriageSendReply");
        request.Content = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["__RequestVerificationToken"] = token,
            ["expectedVersion"] = fixture.Version.ToString(CultureInfo.InvariantCulture),
            ["operationKey"] = "not-a-valid-retained-key",
            ["to"] = "reply@example.invalid",
            ["subject"] = "Chaser subject",
            ["body"] = "Chaser body."
        });
        using var response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var html = await response.Content.ReadAsStringAsync();
        Assert.Contains("The send operation key is invalid or has expired.", html, StringComparison.Ordinal);
        Assert.Equal(0, send.SendCalls);
    }

    [Fact]
    public async Task SendChaserRefusedBeforeTheSendReadsTheOriginMessageAndMailboxOnce()
    {
        var send = new RecordingStaffMailSend();
        var counts = new TriageReadCounts();
        using var baseFactory = new IntakeWebApplicationFactory(useIntegrationTestAuthentication: true);
        using var sendFactory = ConfigureStaffSend(baseFactory, send);
        using var factory = CountTriageReads(sendFactory, counts);
        using var client = factory.CreateClient();

        var fixture = await SeedMailboxTriageAsync(factory);
        var token = await IntakeWebDriver.GetAntiforgeryTokenAsync(client);
        counts.Reset();

        using var request = new HttpRequestMessage(
            HttpMethod.Post, $"/Cases/{fixture.TriageCaseId}?handler=TriageSendReply");
        request.Content = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["__RequestVerificationToken"] = token,
            ["expectedVersion"] = fixture.Version.ToString(CultureInfo.InvariantCulture),
            ["operationKey"] = "not-a-valid-retained-key",
            ["to"] = "reply@example.invalid",
            ["subject"] = "Chaser subject",
            ["body"] = "Chaser body."
        });
        using var response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var html = await response.Content.ReadAsStringAsync();
        Assert.Contains("The send operation key is invalid or has expired.", html, StringComparison.Ordinal);
        Assert.Equal(0, send.SendCalls);
        // The redraw reuses the message and the mailbox the refused send read.
        Assert.Equal(1, counts.OriginMessageReads);
        Assert.Equal(1, counts.MailboxLists);
    }

    [Fact]
    public async Task SendChaserWhenActiveOperationExistsReportsSendConflict()
    {
        var send = new RecordingStaffMailSend();
        using var baseFactory = new IntakeWebApplicationFactory(useIntegrationTestAuthentication: true);
        using var factory = ConfigureStaffSend(baseFactory, send);
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            AllowAutoRedirect = false
        });

        var fixture = await SeedMailboxTriageAsync(factory);
        var (firstKey, token) = await TriageChaserTokensAsync(client, $"/Cases/{fixture.TriageCaseId}");

        // First send establishes an active (Submitted) operation
        send.NextState = StaffMailState.Submitted;
        using (var firstRequest = new HttpRequestMessage(
            HttpMethod.Post, $"/Cases/{fixture.TriageCaseId}?handler=TriageSendReply"))
        {
            firstRequest.Content = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["__RequestVerificationToken"] = token,
                ["expectedVersion"] = fixture.Version.ToString(CultureInfo.InvariantCulture),
                ["operationKey"] = firstKey,
                ["to"] = "reply@example.invalid",
                ["subject"] = "Chaser subject",
                ["body"] = "Chaser body 1."
            });
            using var firstResponse = await client.SendAsync(firstRequest);
            var firstHtml = await firstResponse.Content.ReadAsStringAsync();
            Assert.True(
                firstResponse.StatusCode == HttpStatusCode.Redirect,
                $"Expected redirect, received {(int)firstResponse.StatusCode}; validation: {ValidationFailure(firstHtml)}");
        }
        Assert.Equal(1, send.SendCalls);

        // Second send with a fresh operation key for the same retained message must observe the send conflict
        var freshKey = $"retained:{fixture.RetainedMessageId:N}:{Guid.NewGuid():N}";
        using (var secondRequest = new HttpRequestMessage(
            HttpMethod.Post, $"/Cases/{fixture.TriageCaseId}?handler=TriageSendReply"))
        {
            secondRequest.Content = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["__RequestVerificationToken"] = token,
                ["expectedVersion"] = fixture.Version.ToString(CultureInfo.InvariantCulture),
                ["operationKey"] = freshKey,
                ["to"] = "reply@example.invalid",
                ["subject"] = "Chaser subject",
                ["body"] = "Chaser body 2."
            });
            using var secondResponse = await client.SendAsync(secondRequest);
            Assert.Equal(HttpStatusCode.OK, secondResponse.StatusCode);
            var html = await secondResponse.Content.ReadAsStringAsync();
            Assert.Contains("The existing correspondence operation must finish or be resolved before another action.", html, StringComparison.Ordinal);
        }
    }

    private static string ValidationFailure(string html)
    {
        var summary = ValidationSummaryRegex().Match(html);
        if (!summary.Success)
        {
            return "no validation summary";
        }

        var text = WebUtility.HtmlDecode(HtmlTagRegex().Replace(summary.Groups["items"].Value, " "))
            .Trim();
        return text.Length <= 500 ? text : text[..500];
    }

    [GeneratedRegex(
        "validation-summary-errors[^>]*>.*?<ul>(?<items>.*?)</ul>",
        RegexOptions.Singleline | RegexOptions.CultureInvariant)]
    private static partial Regex ValidationSummaryRegex();

    [GeneratedRegex("<[^>]+>", RegexOptions.CultureInvariant)]
    private static partial Regex HtmlTagRegex();

    [Fact]
    public async Task SendChaserWhenNonActiveOperationInvalidOperationThrownPropagatesException()
    {
        var send = new RecordingStaffMailSend
        {
            ThrowOnSend = new InvalidOperationException("Underlying provider failure.")
        };
        using var baseFactory = new IntakeWebApplicationFactory(useIntegrationTestAuthentication: true);
        using var factory = ConfigureStaffSend(baseFactory, send);
        using var client = factory.CreateClient();

        var fixture = await SeedMailboxTriageAsync(factory);
        var (operationKey, token) = await TriageChaserTokensAsync(client, $"/Cases/{fixture.TriageCaseId}");

        using var request = new HttpRequestMessage(
            HttpMethod.Post, $"/Cases/{fixture.TriageCaseId}?handler=TriageSendReply");
        request.Content = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["__RequestVerificationToken"] = token,
            ["expectedVersion"] = fixture.Version.ToString(CultureInfo.InvariantCulture),
            ["operationKey"] = operationKey,
            ["to"] = "reply@example.invalid",
            ["subject"] = "Chaser subject",
            ["body"] = "Chaser body."
        });
        using var response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);
        var html = await response.Content.ReadAsStringAsync();
        Assert.Contains("Underlying provider failure.", html, StringComparison.Ordinal);
        Assert.DoesNotContain("The existing correspondence operation must finish or be resolved before another action.", html, StringComparison.Ordinal);
        Assert.Equal(0, send.SendCalls);
    }

    /// <summary>
    /// Reply with finding: once Completed, the composer keeps the same To and
    /// the "Re:" subject and opens with the outcome template rendered from the
    /// recorded finding. The purpose is the state's, decided on the server,
    /// and the completion notice opens the composer.
    /// </summary>
    [Fact]
    public async Task ACompletedTriageRepliesWithOutcomeFromTheTemplate()
    {
        var send = new RecordingStaffMailSend();
        using var baseFactory = new IntakeWebApplicationFactory(useIntegrationTestAuthentication: true);
        using var factory = ConfigureStaffSend(baseFactory, send);
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            AllowAutoRedirect = false
        });

        var fixture = await SeedMailboxTriageAsync(factory);
        var antiforgery = await IntakeWebDriver.GetAntiforgeryTokenAsync(client);
        _ = await PostActionAsync(
            client,
            fixture.TriageCaseId,
            antiforgery,
            fixture.Version,
            "record_finding",
            "Reviewed the request images",
            KeyValuePair.Create("roadworthiness", nameof(RoadworthinessFinding.Unroadworthy)),
            KeyValuePair.Create("assessment", nameof(AssessmentFinding.TotalLoss)));
        var completed = await PostActionAsync(
            client,
            fixture.TriageCaseId,
            antiforgery,
            fixture.Version + 1,
            "complete",
            reason: null);

        Assert.Contains(Pegasus.Web.Presentation.OperatorLabels.Triage.Completed, completed, StringComparison.Ordinal);
        Assert.Contains(
            $"data-dialog-open=\"triage-compose-dialog\" data-triage-reply-link>{Pegasus.Web.Presentation.OperatorLabels.Triage.ReplyWithFinding}</button>",
            completed,
            StringComparison.Ordinal);

        using var pageResponse = await client.GetAsync($"/Cases/{fixture.TriageCaseId}");
        var page = await pageResponse.Content.ReadAsStringAsync();
        Assert.Contains("data-triage-correspondence=\"TriageOutcomeReply\"", page, StringComparison.Ordinal);
        Assert.Contains(
            $"<h2 id=\"triage-compose-dialog-title\" tabindex=\"-1\">{Pegasus.Web.Presentation.OperatorLabels.Triage.ReplyWithFinding}</h2>",
            page,
            StringComparison.Ordinal);
        Assert.DoesNotContain(">Send chaser</span>", page, StringComparison.Ordinal);
        Assert.Contains("value=\"reply@example.invalid\"", page, StringComparison.Ordinal);
        Assert.Contains("value=\"Re: Originating triage subject\"", page, StringComparison.Ordinal);
        // No template has been saved, so the reply opens with the built-in body.
        var expectedBody = EmailTemplates.Render(
            EmailTemplates.DefaultBody(EmailTemplatePurpose.TriageOutcomeReply),
            new TriageOutcomeReply(
                "AB12CDE",
                new TriageFinding(
                    Guid.Empty,
                    fixture.TriageCaseId,
                    RoadworthinessFinding.Unroadworthy,
                    AssessmentFinding.TotalLoss,
                    null,
                    string.Empty,
                    string.Empty,
                    string.Empty,
                    DateTimeOffset.UnixEpoch)).Values());
        Assert.Contains(expectedBody, WebUtility.HtmlDecode(page).Replace("\r\n", "\n", StringComparison.Ordinal), StringComparison.Ordinal);
        Assert.Contains("Roadworthiness: Unroadworthy", expectedBody, StringComparison.Ordinal);

        var (operationKey, token) = await TriageChaserTokensAsync(client, $"/Cases/{fixture.TriageCaseId}");
        using var request = new HttpRequestMessage(
            HttpMethod.Post, $"/Cases/{fixture.TriageCaseId}?handler=TriageSendReply");
        request.Content = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["__RequestVerificationToken"] = token,
            ["expectedVersion"] = (fixture.Version + 2).ToString(CultureInfo.InvariantCulture),
            ["operationKey"] = operationKey,
            ["to"] = "reply@example.invalid",
            ["subject"] = "Re: Originating triage subject",
            ["body"] = expectedBody
        });
        using var response = await client.SendAsync(request);
        var responseHtml = await response.Content.ReadAsStringAsync();
        Assert.True(
            response.StatusCode == HttpStatusCode.Redirect,
            $"Expected redirect, received {(int)response.StatusCode}; validation: {ValidationFailure(responseHtml)}");

        var command = Assert.Single(send.Commands);
        Assert.Equal(StaffMailPurpose.TriageOutcomeReply, command.Purpose);
        Assert.Equal(StaffMailComposeMode.Reply, command.ComposeMode);
        Assert.Equal(fixture.TriageCaseId, command.ContextId);
        Assert.Equal(fixture.Version + 2, command.ExpectedContextVersion);
        Assert.Equal(expectedBody, command.Body);
        Assert.False(command.TidiesCaseCorrespondence);
    }

    /// <summary>
    /// Delete case correspondence:
    /// Reply with finding offers the tick, unticked, and a ticked reply
    /// carries it to the send.
    /// </summary>
    [Fact]
    public async Task ReplyWithFindingOffersAndCarriesDeleteCaseCorrespondence()
    {
        var send = new RecordingStaffMailSend();
        using var baseFactory = new IntakeWebApplicationFactory(useIntegrationTestAuthentication: true);
        using var factory = ConfigureStaffSend(baseFactory, send);
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            AllowAutoRedirect = false
        });
        var fixture = await CompleteMailboxTriageAsync(factory, client);

        using var pageResponse = await client.GetAsync($"/Cases/{fixture.TriageCaseId}");
        var page = await pageResponse.Content.ReadAsStringAsync();
        Assert.Contains("data-triage-correspondence=\"TriageOutcomeReply\"", page, StringComparison.Ordinal);
        var tick = DeleteCaseCorrespondenceTick(page);
        Assert.Contains("type=\"checkbox\"", tick, StringComparison.Ordinal);
        Assert.Contains("name=\"deleteCaseCorrespondence\"", tick, StringComparison.Ordinal);
        Assert.DoesNotContain("checked", tick, StringComparison.Ordinal);
        Assert.Contains(
            Pegasus.Web.Presentation.OperatorLabels.StaffMail.DeleteCaseCorrespondence, page, StringComparison.Ordinal);

        var (operationKey, token) = await TriageChaserTokensAsync(client, $"/Cases/{fixture.TriageCaseId}");
        using var request = new HttpRequestMessage(
            HttpMethod.Post, $"/Cases/{fixture.TriageCaseId}?handler=TriageSendReply");
        request.Content = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["__RequestVerificationToken"] = token,
            ["expectedVersion"] = (fixture.Version + 2).ToString(CultureInfo.InvariantCulture),
            ["operationKey"] = operationKey,
            ["to"] = "reply@example.invalid",
            ["subject"] = "Re: Originating triage subject",
            ["body"] = "Our finding.",
            ["deleteCaseCorrespondence"] = "true"
        });
        using var response = await client.SendAsync(request);
        var responseHtml = await response.Content.ReadAsStringAsync();
        Assert.True(
            response.StatusCode == HttpStatusCode.Redirect,
            $"Expected redirect, received {(int)response.StatusCode}; validation: {ValidationFailure(responseHtml)}");

        var command = Assert.Single(send.Commands);
        Assert.Equal(StaffMailPurpose.TriageOutcomeReply, command.Purpose);
        Assert.True(command.TidiesCaseCorrespondence);
    }

    /// <summary>
    /// A refused Reply with finding comes back with the Delete case
    /// correspondence tick clear, though it was posted ticked.
    /// </summary>
    [Fact]
    public async Task ARefusedReplyWithFindingComesBackWithTheDeleteCaseCorrespondenceTickClear()
    {
        var send = new RecordingStaffMailSend();
        using var baseFactory = new IntakeWebApplicationFactory(useIntegrationTestAuthentication: true);
        using var factory = ConfigureStaffSend(baseFactory, send);
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            AllowAutoRedirect = false
        });
        var fixture = await CompleteMailboxTriageAsync(factory, client);
        var (operationKey, token) = await TriageChaserTokensAsync(client, $"/Cases/{fixture.TriageCaseId}");

        using var request = new HttpRequestMessage(
            HttpMethod.Post, $"/Cases/{fixture.TriageCaseId}?handler=TriageSendReply");
        request.Content = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["__RequestVerificationToken"] = token,
            ["expectedVersion"] = (fixture.Version + 5).ToString(CultureInfo.InvariantCulture),
            ["operationKey"] = operationKey,
            ["to"] = "reply@example.invalid",
            ["subject"] = "Re: Originating triage subject",
            ["body"] = "Our finding.",
            ["deleteCaseCorrespondence"] = "true"
        });
        using var response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var html = await response.Content.ReadAsStringAsync();
        Assert.Contains("The triage record changed while this was being prepared.", html, StringComparison.Ordinal);
        Assert.DoesNotContain("checked", DeleteCaseCorrespondenceTick(html), StringComparison.Ordinal);
        Assert.Equal(0, send.SendCalls);
    }

    /// <summary>
    /// The chaser never offers Delete case correspondence, and a
    /// chaser posted with the tick does not carry it to the send.
    /// </summary>
    [Fact]
    public async Task TheChaserNeitherOffersNorCarriesDeleteCaseCorrespondence()
    {
        var send = new RecordingStaffMailSend();
        using var baseFactory = new IntakeWebApplicationFactory(useIntegrationTestAuthentication: true);
        using var factory = ConfigureStaffSend(baseFactory, send);
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            AllowAutoRedirect = false
        });
        var fixture = await SeedMailboxTriageAsync(factory);

        using var pageResponse = await client.GetAsync($"/Cases/{fixture.TriageCaseId}");
        var page = await pageResponse.Content.ReadAsStringAsync();
        Assert.Contains("data-triage-correspondence=\"TriageChaser\"", page, StringComparison.Ordinal);
        Assert.DoesNotContain("data-delete-case-correspondence", page, StringComparison.Ordinal);

        var (operationKey, token) = await TriageChaserTokensAsync(client, $"/Cases/{fixture.TriageCaseId}");
        using var request = new HttpRequestMessage(
            HttpMethod.Post, $"/Cases/{fixture.TriageCaseId}?handler=TriageSendReply");
        request.Content = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["__RequestVerificationToken"] = token,
            ["expectedVersion"] = fixture.Version.ToString(CultureInfo.InvariantCulture),
            ["operationKey"] = operationKey,
            ["to"] = "reply@example.invalid",
            ["subject"] = "Re: Originating triage subject",
            ["body"] = "Please supply the requested additional vehicle details.",
            ["deleteCaseCorrespondence"] = "true"
        });
        using var response = await client.SendAsync(request);
        var responseHtml = await response.Content.ReadAsStringAsync();
        Assert.True(
            response.StatusCode == HttpStatusCode.Redirect,
            $"Expected redirect, received {(int)response.StatusCode}; validation: {ValidationFailure(responseHtml)}");

        var command = Assert.Single(send.Commands);
        Assert.Equal(StaffMailPurpose.TriageChaser, command.Purpose);
        Assert.False(command.TidiesCaseCorrespondence);
    }

    /// <summary>A mailbox Triage with its finding recorded and Completed, two versions on.</summary>
    private static async Task<TriageMailboxFixture> CompleteMailboxTriageAsync(
        WebApplicationFactory<Program> factory, HttpClient client)
    {
        var fixture = await SeedMailboxTriageAsync(factory);
        var antiforgery = await IntakeWebDriver.GetAntiforgeryTokenAsync(client);
        _ = await PostActionAsync(
            client,
            fixture.TriageCaseId,
            antiforgery,
            fixture.Version,
            "record_finding",
            "Reviewed the request images",
            KeyValuePair.Create("roadworthiness", nameof(RoadworthinessFinding.Roadworthy)));
        _ = await PostActionAsync(
            client, fixture.TriageCaseId, antiforgery, fixture.Version + 1, "complete", reason: null);
        return fixture;
    }

    /// <summary>The one Delete case correspondence input the page renders.</summary>
    private static string DeleteCaseCorrespondenceTick(string html)
    {
        var tick = Regex.Matches(
            html, "<input[^>]*data-delete-case-correspondence[^>]*>", RegexOptions.CultureInvariant);
        return Assert.Single(tick).Value;
    }

    /// <summary>
    /// Once an Administrator saves the Triage outcome reply template, Reply
    /// with outcome opens with that text rendered, not the built-in body
    /// (plan 02).
    /// </summary>
    [Fact]
    public async Task ACompletedTriageRepliesWithTheSavedTemplate()
    {
        var send = new RecordingStaffMailSend();
        using var baseFactory = new IntakeWebApplicationFactory(useIntegrationTestAuthentication: true);
        using var factory = ConfigureStaffSend(baseFactory, send);
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            AllowAutoRedirect = false
        });
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<UpdateEmailTemplate>().ExecuteAsync(
                new(
                    EmailTemplatePurpose.TriageOutcomeReply,
                    "Our finding for {registration}\nRoadworthiness: {roadworthiness}\nRepair outcome: {repair outcome}",
                    0,
                    ActionActor.Staff(DevelopmentOfflineIdentity.AdministratorId, [StaffRole.Administrator]),
                    Guid.NewGuid().ToString("N")),
                CancellationToken.None);
        }

        var fixture = await SeedMailboxTriageAsync(factory);
        var antiforgery = await IntakeWebDriver.GetAntiforgeryTokenAsync(client);
        _ = await PostActionAsync(
            client,
            fixture.TriageCaseId,
            antiforgery,
            fixture.Version,
            "record_finding",
            "Reviewed the request images",
            KeyValuePair.Create("roadworthiness", nameof(RoadworthinessFinding.Roadworthy)));
        _ = await PostActionAsync(client, fixture.TriageCaseId, antiforgery, fixture.Version + 1, "complete", reason: null);

        // Read as an Engineer: the saved template is an Administrator's
        // setting, but every staff member's reply renders it.
        using var pageRequest = new HttpRequestMessage(HttpMethod.Get, $"/Cases/{fixture.TriageCaseId}");
        pageRequest.Headers.Add("X-Test-Roles", nameof(StaffRole.Engineer));
        using var pageResponse = await client.SendAsync(pageRequest);
        Assert.Equal(HttpStatusCode.OK, pageResponse.StatusCode);
        var page = WebUtility.HtmlDecode(await pageResponse.Content.ReadAsStringAsync())
            .Replace("\r\n", "\n", StringComparison.Ordinal);

        Assert.Contains(">Our finding for AB12CDE\nRoadworthiness: Roadworthy</textarea>", page, StringComparison.Ordinal);
        Assert.DoesNotContain("Thank you for your triage request", page, StringComparison.Ordinal);
    }

    /// <summary>
    /// Without a send-capable mailbox a Completed Triage offers no reply: no
    /// panel and no link on the completion notice.
    /// </summary>
    [Fact]
    public async Task WithoutASendCapableMailboxACompletedTriageOffersNoReply()
    {
        var send = new RecordingStaffMailSend();
        using var baseFactory = new IntakeWebApplicationFactory(useIntegrationTestAuthentication: true);
        using var factory = ConfigureStaffSend(baseFactory, send, mailboxCanSend: false);
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            AllowAutoRedirect = false
        });

        var fixture = await SeedMailboxTriageAsync(factory);
        var antiforgery = await IntakeWebDriver.GetAntiforgeryTokenAsync(client);
        _ = await PostActionAsync(
            client,
            fixture.TriageCaseId,
            antiforgery,
            fixture.Version,
            "record_finding",
            "Reviewed the request images",
            KeyValuePair.Create("roadworthiness", nameof(RoadworthinessFinding.Roadworthy)));
        var completed = await PostActionAsync(
            client,
            fixture.TriageCaseId,
            antiforgery,
            fixture.Version + 1,
            "complete",
            reason: null);

        Assert.Contains(Pegasus.Web.Presentation.OperatorLabels.Triage.Completed, completed, StringComparison.Ordinal);
        Assert.DoesNotContain("data-triage-reply-link", completed, StringComparison.Ordinal);
        Assert.DoesNotContain("data-dialog=\"triage-compose-dialog\"", completed, StringComparison.Ordinal);
        Assert.DoesNotContain(Pegasus.Web.Presentation.OperatorLabels.Triage.ReplyWithFinding, completed, StringComparison.Ordinal);
        Assert.Equal(0, send.SendCalls);
    }

    /// <summary>
    /// Record finding with Complete Triage and Reply with finding ticked
    /// records, completes and opens the composer on the reply as the page
    /// loads, instead of the notice's link (operator, 5 October 2026).
    /// </summary>
    [Fact]
    public async Task RecordFindingWithBothTicksCompletesAndOpensTheReplyComposer()
    {
        var send = new RecordingStaffMailSend();
        using var baseFactory = new IntakeWebApplicationFactory(useIntegrationTestAuthentication: true);
        using var factory = ConfigureStaffSend(baseFactory, send);
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            AllowAutoRedirect = false
        });

        var fixture = await SeedMailboxTriageAsync(factory);
        using (var pageResponse = await client.GetAsync($"/Cases/{fixture.TriageCaseId}"))
        {
            var page = await pageResponse.Content.ReadAsStringAsync();
            Assert.Contains("name=\"replyWithFinding\" value=\"true\"", page, StringComparison.Ordinal);
        }

        var antiforgery = await IntakeWebDriver.GetAntiforgeryTokenAsync(client);
        var completed = await PostActionAsync(
            client,
            fixture.TriageCaseId,
            antiforgery,
            fixture.Version,
            "record_finding",
            "Reviewed the request images",
            KeyValuePair.Create("roadworthiness", nameof(RoadworthinessFinding.Roadworthy)),
            KeyValuePair.Create("completeTriage", "true"),
            KeyValuePair.Create("replyWithFinding", "true"));

        Assert.Contains(Pegasus.Web.Presentation.OperatorLabels.Triage.Completed, completed, StringComparison.Ordinal);
        Assert.Contains("data-dialog=\"triage-compose-dialog\" data-dialog-open-on-load=\"true\"", completed, StringComparison.Ordinal);
        Assert.Contains("data-triage-correspondence=\"TriageOutcomeReply\"", completed, StringComparison.Ordinal);
        Assert.DoesNotContain("data-triage-reply-link", completed, StringComparison.Ordinal);
        Assert.Equal(0, send.SendCalls);
    }

    /// <summary>
    /// While a send is in flight, Reply with finding is not offered: neither
    /// the composer nor the completion notice link, only the in-flight notice
    /// in the Correspondence tab.
    /// </summary>
    [Fact]
    public async Task ReplyWithFindingIsNotOfferedWhileASendIsInFlight()
    {
        var send = new RecordingStaffMailSend();
        using var baseFactory = new IntakeWebApplicationFactory(useIntegrationTestAuthentication: true);
        using var factory = ConfigureStaffSend(baseFactory, send);
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            AllowAutoRedirect = false
        });

        var fixture = await SeedMailboxTriageAsync(factory);
        var (operationKey, token) = await TriageChaserTokensAsync(client, $"/Cases/{fixture.TriageCaseId}");
        send.NextState = StaffMailState.Submitted;
        using (var chaser = new HttpRequestMessage(
            HttpMethod.Post, $"/Cases/{fixture.TriageCaseId}?handler=TriageSendReply"))
        {
            chaser.Content = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["__RequestVerificationToken"] = token,
                ["expectedVersion"] = fixture.Version.ToString(CultureInfo.InvariantCulture),
                ["operationKey"] = operationKey,
                ["to"] = "reply@example.invalid",
                ["subject"] = "Chaser subject",
                ["body"] = "Chaser body."
            });
            using var sent = await client.SendAsync(chaser);
            Assert.Equal(HttpStatusCode.Redirect, sent.StatusCode);
        }

        _ = await PostActionAsync(
            client,
            fixture.TriageCaseId,
            token,
            fixture.Version,
            "record_finding",
            "Reviewed the request images",
            KeyValuePair.Create("roadworthiness", nameof(RoadworthinessFinding.Roadworthy)));
        var completed = await PostActionAsync(
            client,
            fixture.TriageCaseId,
            token,
            fixture.Version + 1,
            "complete",
            reason: null);

        Assert.Contains(Pegasus.Web.Presentation.OperatorLabels.Triage.Completed, completed, StringComparison.Ordinal);
        Assert.DoesNotContain("data-triage-reply-link", completed, StringComparison.Ordinal);
        Assert.DoesNotContain("data-triage-reply-form", completed, StringComparison.Ordinal);
        Assert.Contains("The existing correspondence operation must finish or be resolved before another action.", completed, StringComparison.Ordinal);
        Assert.Equal(1, send.SendCalls);
    }

    /// <summary>
    /// Issue 1047: once the outcome reply is sent, Reply with finding is no
    /// longer offered — not in the ribbon, the completion notice or the
    /// Correspondence tab — and a page opened before the send lands on the sent
    /// reply instead of sending it again.
    /// </summary>
    [Fact]
    public async Task ASentReplyWithFindingIsNotOfferedAgain()
    {
        var send = new RecordingStaffMailSend();
        using var baseFactory = new IntakeWebApplicationFactory(useIntegrationTestAuthentication: true);
        using var factory = ConfigureStaffSend(baseFactory, send);
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            AllowAutoRedirect = false
        });

        var fixture = await SeedMailboxTriageAsync(factory);
        var antiforgery = await IntakeWebDriver.GetAntiforgeryTokenAsync(client);
        _ = await PostActionAsync(
            client,
            fixture.TriageCaseId,
            antiforgery,
            fixture.Version,
            "record_finding",
            "Reviewed the request images",
            KeyValuePair.Create("roadworthiness", nameof(RoadworthinessFinding.Roadworthy)));
        _ = await PostActionAsync(
            client,
            fixture.TriageCaseId,
            antiforgery,
            fixture.Version + 1,
            "complete",
            reason: null);
        var (operationKey, token) = await TriageChaserTokensAsync(client, $"/Cases/{fixture.TriageCaseId}");

        // Another member of staff's sent reply, as the send store records it.
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            await using var context = await scope.ServiceProvider
                .GetRequiredService<IDbContextFactory<PegasusDbContext>>()
                .CreateDbContextAsync();
            context.Add(new StaffMailSendOperationEntity
            {
                Id = Guid.NewGuid(),
                ActorSubjectId = Guid.NewGuid().ToString("D"),
                MailboxId = fixture.MailboxId,
                MailboxGeneration = 1,
                OperationKey = $"retained:{fixture.RetainedMessageId:N}:{Guid.NewGuid():N}",
                PayloadHash = new string('2', 64),
                Purpose = StaffMailPurpose.TriageOutcomeReply,
                ContextId = fixture.TriageCaseId,
                ContextVersion = fixture.Version + 2,
                ComposeMode = StaffMailComposeMode.Reply,
                OriginalRetainedMessageId = fixture.RetainedMessageId,
                RecipientsJson = "[]",
                Subject = "Re: Originating triage subject",
                Body = "Finding.",
                AttachmentsJson = "[]",
                State = StaffMailState.Sent,
                CorrelationMarker = "test",
                CreatedAtUtc = ChaserNowUtc,
                RequestedAtUtc = ChaserNowUtc,
                ObservedSentAtUtc = ChaserNowUtc,
                Version = 1,
                ConcurrencyToken = Guid.NewGuid()
            });
            await context.SaveChangesAsync();
        }

        using var pageResponse = await client.GetAsync($"/Cases/{fixture.TriageCaseId}");
        var page = await pageResponse.Content.ReadAsStringAsync();
        Assert.Equal(HttpStatusCode.OK, pageResponse.StatusCode);
        Assert.DoesNotContain("data-triage-reply-form", page, StringComparison.Ordinal);
        Assert.DoesNotContain("data-triage-reply-link", page, StringComparison.Ordinal);
        Assert.DoesNotContain(
            $">{Pegasus.Web.Presentation.OperatorLabels.Triage.ReplyWithFinding}<",
            page,
            StringComparison.Ordinal);

        using var request = new HttpRequestMessage(
            HttpMethod.Post, $"/Cases/{fixture.TriageCaseId}?handler=TriageSendReply");
        request.Content = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["__RequestVerificationToken"] = token,
            ["expectedVersion"] = (fixture.Version + 2).ToString(CultureInfo.InvariantCulture),
            ["operationKey"] = operationKey,
            ["to"] = "reply@example.invalid",
            ["subject"] = "Re: Originating triage subject",
            ["body"] = "Finding again."
        });
        using var response = await client.SendAsync(request);
        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        Assert.Equal(0, send.SendCalls);
    }

    /// <summary>
    /// Issue 1042: a request a member of Collision Engineers forwarded is
    /// answered to its original Principal sender, not the forwarding desk, and
    /// the forward's own "FW:" is dropped from the subject.
    /// </summary>
    [Fact]
    public async Task AStaffForwardedTriageRepliesToTheOriginalSender()
    {
        var send = new RecordingStaffMailSend();
        using var baseFactory = new IntakeWebApplicationFactory(useIntegrationTestAuthentication: true);
        using var factory = ConfigureStaffSend(baseFactory, send);
        using var client = factory.CreateClient();

        var fixture = await SeedMailboxTriageAsync(
            factory,
            senderAddress: "desk@collisionengineers.co.uk",
            replyToAddress: "desk@collisionengineers.co.uk",
            subject: "FW: Engineer Triage AB12CDE",
            body: ForwardedTriageBody);

        using var response = await client.GetAsync($"/Cases/{fixture.TriageCaseId}");
        var html = await response.Content.ReadAsStringAsync();
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains("value=\"randerson@qdosassist.co.uk\"", html, StringComparison.Ordinal);
        Assert.DoesNotContain("value=\"desk@collisionengineers.co.uk\"", html, StringComparison.Ordinal);
        Assert.Contains("value=\"Re: Engineer Triage AB12CDE\"", html, StringComparison.Ordinal);
        Assert.DoesNotContain("value=\"Re: FW:", html, StringComparison.Ordinal);
    }

    /// <summary>
    /// A staff forward held in instructions@ is answered as though it had
    /// arrived in the mailbox that forwarded it: From starts on that mailbox, which staff may change
    /// and the reply still names the forwarded message it answers.
    /// </summary>
    [Fact]
    public async Task AStaffForwardedTriageIsAnsweredFromTheMailboxThatForwardedIt()
    {
        const string forwarder = "triage-forwarder@collisionengineers.co.uk";
        var send = new RecordingStaffMailSend();
        using var baseFactory = new IntakeWebApplicationFactory(useIntegrationTestAuthentication: true);
        using var factory = ConfigureStaffSend(baseFactory, send);
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            AllowAutoRedirect = false
        });

        var forwarderId = await SeedSendingMailboxAsync(factory, forwarder);
        var fixture = await SeedMailboxTriageAsync(
            factory,
            senderAddress: forwarder,
            replyToAddress: forwarder,
            subject: "FW: Engineer Triage AB12CDE",
            body: ForwardedTriageBody,
            mailboxAddress: "instructions@collisionengineers.co.uk");

        using (var page = await client.GetAsync($"/Cases/{fixture.TriageCaseId}"))
        {
            var html = await page.Content.ReadAsStringAsync();
            Assert.Matches(
                new Regex(
                    $"<select id=\"triage-compose-dialog-from\" name=\"fromMailboxId\"[^>]*>.*?<option value=\"{forwarderId:D}\" selected=\"selected\">{Regex.Escape(forwarder)}</option>",
                    RegexOptions.Singleline | RegexOptions.CultureInvariant),
                html);
        }
        var (operationKey, token) = await TriageChaserTokensAsync(client, $"/Cases/{fixture.TriageCaseId}");
        using var request = new HttpRequestMessage(
            HttpMethod.Post, $"/Cases/{fixture.TriageCaseId}?handler=TriageSendReply");
        request.Content = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["__RequestVerificationToken"] = token,
            ["expectedVersion"] = fixture.Version.ToString(CultureInfo.InvariantCulture),
            ["operationKey"] = operationKey,
            ["to"] = "randerson@qdosassist.co.uk",
            ["subject"] = "Re: Engineer Triage AB12CDE",
            ["body"] = "Please supply the requested additional vehicle details."
        });
        using var response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        var command = Assert.Single(send.Commands);
        Assert.Equal(forwarderId, command.ApprovedMailboxId);
        Assert.Equal(StaffMailComposeMode.Reply, command.ComposeMode);
        Assert.Equal(fixture.RetainedMessageId, command.OriginalMessage?.RetainedMessageId);
    }

    /// <summary>
    /// Issue 1042: a forward inside the Principal's own organisation is
    /// answered to the colleague who sent it, with the subject as it came.
    /// </summary>
    [Fact]
    public async Task APrincipalsOwnForwardRepliesToItsSender()
    {
        var send = new RecordingStaffMailSend();
        using var baseFactory = new IntakeWebApplicationFactory(useIntegrationTestAuthentication: true);
        using var factory = ConfigureStaffSend(baseFactory, send);
        using var client = factory.CreateClient();

        var fixture = await SeedMailboxTriageAsync(
            factory,
            senderAddress: "colleague@qdosassist.co.uk",
            replyToAddress: "colleague@qdosassist.co.uk",
            subject: "FW: Engineer Triage AB12CDE",
            body: ForwardedTriageBody);

        using var response = await client.GetAsync($"/Cases/{fixture.TriageCaseId}");
        var html = await response.Content.ReadAsStringAsync();
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains("value=\"colleague@qdosassist.co.uk\"", html, StringComparison.Ordinal);
        Assert.DoesNotContain("value=\"randerson@qdosassist.co.uk\"", html, StringComparison.Ordinal);
        Assert.Contains("value=\"Re: FW: Engineer Triage AB12CDE\"", html, StringComparison.Ordinal);
    }

    private const string ForwardedTriageBody =
        "Please see below.\n\n" +
        "________________________________\n" +
        "From: Robin Anderson <randerson@qdosassist.co.uk>\n" +
        "Sent: 06 May 2031 09:00\n" +
        "To: Desk <desk@collisionengineers.co.uk>\n" +
        "Subject: Engineer Triage AB12CDE\n\n" +
        "Can you kindly advise if the vehicle would be considered repairable.";

    /// <summary>
    /// A refused send redisplays what the operator typed — To, Cc, Subject
    /// and Body — not the template again.
    /// </summary>
    /// <summary>
    /// A reply the mailbox provider refuses is an outcome, not a fault: the
    /// redirect lands on the record with the Failed status stated and the
    /// reply form offered again under a fresh operation key.
    /// </summary>
    [Fact]
    public async Task AFailedReplyStatesItsStatusAndOffersTheReplyAgain()
    {
        var send = new RecordingStaffMailSend { NextState = StaffMailState.Failed };
        using var baseFactory = new IntakeWebApplicationFactory(useIntegrationTestAuthentication: true);
        using var factory = ConfigureStaffSend(baseFactory, send);
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            AllowAutoRedirect = false
        });

        var fixture = await SeedMailboxTriageAsync(factory);
        var (operationKey, token) = await TriageChaserTokensAsync(client, $"/Cases/{fixture.TriageCaseId}");

        using var request = new HttpRequestMessage(
            HttpMethod.Post, $"/Cases/{fixture.TriageCaseId}?handler=TriageSendReply");
        request.Content = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["__RequestVerificationToken"] = token,
            ["expectedVersion"] = fixture.Version.ToString(CultureInfo.InvariantCulture),
            ["operationKey"] = operationKey,
            ["to"] = "reply@example.invalid",
            ["subject"] = "Re: Originating triage subject",
            ["body"] = "Please supply the requested additional vehicle details."
        });
        using var response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        Assert.Equal(1, send.SendCalls);

        using var reloaded = await client.GetAsync(response.Headers.Location);
        Assert.Equal(HttpStatusCode.OK, reloaded.StatusCode);
        var html = await reloaded.Content.ReadAsStringAsync();
        Assert.Contains(
            Pegasus.Web.Presentation.OperatorLabels.Triage.SendStatus(StaffMailPurpose.TriageChaser, StaffMailState.Failed),
            html,
            StringComparison.Ordinal);
        Assert.Contains("data-triage-reply-form", html, StringComparison.Ordinal);
        Assert.DoesNotContain($"value=\"{operationKey}\"", html, StringComparison.Ordinal);
    }

    /// <summary>
    /// A reply whose provider answer is ambiguous (a Graph server error or a
    /// timeout, which the engine records Unknown and throws) lands back on
    /// the record with "The send result is not yet known." and its Unknown
    /// latest send, never on the error page.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AReplyWithAnUnknownProviderOutcomeStaysOnTheRecordWithItsStatus(bool timedOut)
    {
        var send = new RecordingStaffMailSend
        {
            NextState = StaffMailState.Unknown,
            ProviderFault = timedOut
                ? new TaskCanceledException("The request timed out.", new TimeoutException())
                : new HttpRequestException(
                    "Microsoft Graph returned 503.", null, HttpStatusCode.ServiceUnavailable)
        };
        using var baseFactory = new IntakeWebApplicationFactory(useIntegrationTestAuthentication: true);
        using var factory = ConfigureStaffSend(baseFactory, send);
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            AllowAutoRedirect = false
        });

        var fixture = await SeedMailboxTriageAsync(factory);
        var (operationKey, token) = await TriageChaserTokensAsync(client, $"/Cases/{fixture.TriageCaseId}");

        using var request = new HttpRequestMessage(
            HttpMethod.Post, $"/Cases/{fixture.TriageCaseId}?handler=TriageSendReply");
        request.Content = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["__RequestVerificationToken"] = token,
            ["expectedVersion"] = fixture.Version.ToString(CultureInfo.InvariantCulture),
            ["operationKey"] = operationKey,
            ["to"] = "reply@example.invalid",
            ["subject"] = "Re: Originating triage subject",
            ["body"] = "Please supply the requested additional vehicle details."
        });
        using var response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        Assert.DoesNotContain("Error", response.Headers.Location!.OriginalString, StringComparison.Ordinal);
        Assert.Equal(1, send.SendCalls);

        using var reloaded = await client.GetAsync(response.Headers.Location);
        Assert.Equal(HttpStatusCode.OK, reloaded.StatusCode);
        var html = WebUtility.HtmlDecode(await reloaded.Content.ReadAsStringAsync());
        Assert.Contains(
            Pegasus.Web.Presentation.CaseWorkspaceLabels.ReportDelivery.SendUnknown,
            html,
            StringComparison.Ordinal);
        Assert.Contains(
            Pegasus.Web.Presentation.OperatorLabels.Triage.LatestSendStatus(StaffMailState.Unknown),
            html,
            StringComparison.Ordinal);
    }

    /// <summary>
    /// An Unknown reply does not block another, as on the Inbox reply: a replay under its key sends nothing again, and the record
    /// shows its Unknown status and offers the composer under a new key,
    /// whose send goes out.
    /// </summary>
    [Fact]
    public async Task AnUnknownReplyReplaysWithoutResendingAndAcceptsASecondReply()
    {
        var send = new RecordingStaffMailSend { NextState = StaffMailState.Unknown };
        using var baseFactory = new IntakeWebApplicationFactory(useIntegrationTestAuthentication: true);
        using var factory = ConfigureStaffSend(baseFactory, send);
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            AllowAutoRedirect = false
        });
        var fixture = await SeedMailboxTriageAsync(factory);
        var record = $"/Cases/{fixture.TriageCaseId}";
        var (firstKey, token) = await TriageChaserTokensAsync(client, record);

        async Task<HttpResponseMessage> PostReplyAsync(string operationKey, string body)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, $"{record}?handler=TriageSendReply");
            request.Content = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["__RequestVerificationToken"] = token,
                ["expectedVersion"] = fixture.Version.ToString(CultureInfo.InvariantCulture),
                ["operationKey"] = operationKey,
                ["to"] = "reply@example.invalid",
                ["subject"] = "Chaser subject",
                ["body"] = body
            });
            return await client.SendAsync(request);
        }

        using (var first = await PostReplyAsync(firstKey, "Chaser body 1."))
        {
            Assert.Equal(HttpStatusCode.Redirect, first.StatusCode);
        }
        using (var replay = await PostReplyAsync(firstKey, "Chaser body 1."))
        {
            Assert.Equal(HttpStatusCode.Redirect, replay.StatusCode);
        }
        Assert.Equal(1, send.SendCalls);

        using (var reloaded = await client.GetAsync(record))
        {
            var html = WebUtility.HtmlDecode(await reloaded.Content.ReadAsStringAsync());
            Assert.Contains(
                Pegasus.Web.Presentation.OperatorLabels.Triage.LatestSendStatus(StaffMailState.Unknown),
                html,
                StringComparison.Ordinal);
            Assert.Contains("data-triage-reply-form", html, StringComparison.Ordinal);
            Assert.DoesNotContain(
                "The existing correspondence operation must finish or be resolved before another action.",
                html,
                StringComparison.Ordinal);
        }
        var (secondKey, _) = await TriageChaserTokensAsync(client, record);
        Assert.NotEqual(firstKey, secondKey);

        send.NextState = StaffMailState.Submitted;
        using (var second = await PostReplyAsync(secondKey, "Chaser body 2."))
        {
            Assert.Equal(HttpStatusCode.Redirect, second.StatusCode);
        }
        Assert.Equal(2, send.SendCalls);
        Assert.NotEqual(send.Commands[0].OperationKey, send.Commands[1].OperationKey);
    }

    [Fact]
    public async Task ARefusedSendKeepsThePostedText()
    {
        var send = new RecordingStaffMailSend();
        using var baseFactory = new IntakeWebApplicationFactory(useIntegrationTestAuthentication: true);
        using var factory = ConfigureStaffSend(baseFactory, send);
        using var client = factory.CreateClient();

        var fixture = await SeedMailboxTriageAsync(factory);
        var token = await IntakeWebDriver.GetAntiforgeryTokenAsync(client);

        using var request = new HttpRequestMessage(
            HttpMethod.Post, $"/Cases/{fixture.TriageCaseId}?handler=TriageSendReply");
        request.Content = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["__RequestVerificationToken"] = token,
            ["expectedVersion"] = (fixture.Version + 5).ToString(CultureInfo.InvariantCulture),
            ["operationKey"] = $"retained:{fixture.RetainedMessageId:N}:{Guid.NewGuid():N}",
            ["to"] = "other@example.invalid",
            ["cc"] = "copy@example.invalid",
            ["subject"] = "Chaser subject as typed",
            ["body"] = "Chaser body as typed."
        });
        using var response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var html = await response.Content.ReadAsStringAsync();
        Assert.Contains("The triage record changed while this was being prepared.", html, StringComparison.Ordinal);
        Assert.Contains("value=\"other@example.invalid\"", html, StringComparison.Ordinal);
        Assert.Contains("value=\"copy@example.invalid\"", html, StringComparison.Ordinal);
        Assert.Contains("value=\"Chaser subject as typed\"", html, StringComparison.Ordinal);
        Assert.Contains(">Chaser body as typed.</textarea>", html, StringComparison.Ordinal);
        Assert.DoesNotContain("value=\"Re: Originating triage subject\"", html, StringComparison.Ordinal);
        Assert.Equal(0, send.SendCalls);
    }

    private static WebApplicationFactory<Program> ConfigureStaffSend(
        IntakeWebApplicationFactory baseFactory,
        RecordingStaffMailSend send,
        bool mailboxCanSend = true) =>
        baseFactory.WithWebHostBuilder(builder =>
            builder.ConfigureServices(services =>
            {
                services.RemoveAll<IStaffMailSend>();
                services.AddSingleton<IStaffMailSend>(send);
                if (!mailboxCanSend)
                {
                    services.RemoveAll<IApprovedMailboxStore>();
                    services.AddScoped<IApprovedMailboxStore>(provider =>
                        new WithoutOutgoingMailboxStore(
                            provider.GetRequiredService<EfApprovedMailboxStore>()));
                }
            }));

    private static async Task<(string OperationKey, string AntiforgeryToken)> TriageChaserTokensAsync(
        HttpClient client, string url)
    {
        using var response = await client.GetAsync(url);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var html = await response.Content.ReadAsStringAsync();

        var operationKeyTag = Regex.Match(
            html, "<input[^>]*name=\"operationKey\"[^>]*value=\"(?<val>retained:[^\"]*)\"[^>]*>", RegexOptions.IgnoreCase);
        Assert.True(operationKeyTag.Success, "Details must render a retained operationKey field.");
        var operationKey = WebUtility.HtmlDecode(operationKeyTag.Groups["val"].Value);

        var antiforgeryTag = Regex.Match(
            html, "<input[^>]*name=\"__RequestVerificationToken\"[^>]*value=\"(?<val>[^\"]*)\"[^>]*>", RegexOptions.IgnoreCase);
        Assert.True(antiforgeryTag.Success, "Details must render an antiforgery token.");
        var antiforgeryToken = WebUtility.HtmlDecode(antiforgeryTag.Groups["val"].Value);

        return (operationKey, antiforgeryToken);
    }

    /// <summary>A mailbox Triage as intake opens one; the Automation send tests seed theirs here too.</summary>
    internal sealed record TriageMailboxFixture(
        Guid TriageCaseId,
        long Version,
        Guid ReceiptId,
        Guid RetainedMessageId,
        Guid MailboxId,
        string MailboxAddress);

    internal static async Task<TriageMailboxFixture> SeedMailboxTriageAsync(
        WebApplicationFactory<Program> factory,
        string senderAddress = "sender@example.invalid",
        string? replyToAddress = "reply@example.invalid",
        string subject = "Originating triage subject",
        string body = "Originating triage body.",
        string mailboxAddress = "sc08-sender@collisionengineers.co.uk")
    {
        var externalToken = $"12:instructions{Guid.NewGuid():N}";
        const string immutableMessageId = "triage-msg-001";
        const string internetMessageId = "<triage-msg-001@example.invalid>";
        const string conversationId = "conv-triage-001";

        await using var scope = factory.Services.CreateAsyncScope();
        var contextFactory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>();
        await using (var context = await contextFactory.CreateDbContextAsync())
        {
            var mailbox = await context.ApprovedMailboxes
                .SingleOrDefaultAsync(m => m.Address == mailboxAddress);
            Guid mailboxId;
            if (mailbox is null)
            {
                mailboxId = Guid.NewGuid();
                context.ApprovedMailboxes.Add(new()
                {
                    Id = mailboxId,
                    Address = mailboxAddress,
                    State = "Approved",
                    AllowIncoming = true,
                    AllowOutgoing = true,
                    MailboxIdentity = "sc08-sender",
                    InboxFolderIdentity = "inbox",
                    SentFolderIdentity = "sent-items",
                    MailboxGeneration = 1,
                    Version = 1,
                    ActivatedAtUtc = ChaserNowUtc
                });
            }
            else
            {
                // A Triage reply leaves only a mailbox that can send.
                mailboxId = mailbox.Id;
                mailbox.AllowOutgoing = true;
                mailbox.MailboxIdentity ??= "sc08-sender";
                mailbox.SentFolderIdentity ??= "sent-items";
                mailbox.ActivatedAtUtc ??= ChaserNowUtc;
                if (mailbox.MailboxGeneration <= 0)
                    mailbox.MailboxGeneration = 1;
            }

            if (!await context.ApprovedInboxPollStates.AnyAsync(p => p.ApprovedMailboxId == mailboxId))
            {
                context.ApprovedInboxPollStates.Add(new()
                {
                    ApprovedMailboxId = mailboxId,
                    MailboxAddress = mailboxAddress,
                    ScopeFingerprint = new string('A', 64),
                    ActivatedAtUtc = ChaserNowUtc.AddDays(-1),
                    DueAtUtc = ChaserNowUtc,
                    LastCompletedAtUtc = ChaserNowUtc.AddMinutes(-1)
                });
            }

            await context.SaveChangesAsync();
        }

        var acceptedMatch = new IntakeEvidence(
            IntakeEvidenceSource.SystemDefault,
            IntakeEvidenceStrength.Strong,
            IntakeEvidenceFinding.AcceptedTriageMatch,
            "triage_signal",
            "Accepted triage match",
            "qdos_triage",
            1);
        var sourceIdentity = new IntakeSourceIdentity(IntakeSourceChannel.Mailbox, externalToken);
        var receiptId = await TriageQueuesWebTests.StoreMinimalReceiptAsync(
            scope.ServiceProvider,
            "triage-instruction.pdf",
            instructionDraft: QdosDraft("AB12CDE"),
            evidence: [acceptedMatch],
            sourceIdentity: sourceIdentity,
            sourceHash: new string('A', 64));
        var evaluationRevisionId = await TriageQueuesWebTests.StageAndCompleteEvaluationAsync(
            scope.ServiceProvider, receiptId);

        var store = scope.ServiceProvider.GetRequiredService<EfRetainedMailboxMessageStore>();
        await store.RetainAsync(
            new(
                await GetMailboxIdAsync(factory, mailboxAddress),
                mailboxAddress,
                immutableMessageId,
                externalToken,
                ChaserNowUtc,
                2048,
                new string('B', 64),
                new(
                    "inbox",
                    conversationId,
                    internetMessageId,
                    [],
                    senderAddress,
                    "Sender Name",
                    [mailboxAddress],
                    [],
                    replyToAddress is null ? [] : [replyToAddress],
                    subject,
                    body,
                    [],
                    IsRead: false),
                ChaserNowUtc),
            CancellationToken.None);

        await using var read = await contextFactory.CreateDbContextAsync();
        var messageId = await read.RetainedMailboxMessages
            .Where(item => item.ExternalReceiptToken == externalToken)
            .Select(item => item.Id)
            .SingleAsync();

        var createTriage = scope.ServiceProvider.GetRequiredService<ICreateTriageFromIntake>();
        var triageRecord = await createTriage.ExecuteAsync(
            new(
                new(receiptId, sourceIdentity, new string('A', 64), evaluationRevisionId),
                "AB12CDE",
                acceptedMatch,
                ActionActor.SystemWorker("intake-processing"),
                $"triage-init:{Guid.NewGuid():N}"),
            CancellationToken.None);

        return new(
            triageRecord.CaseId,
            triageRecord.Version,
            receiptId,
            messageId,
            await GetMailboxIdAsync(factory, mailboxAddress),
            mailboxAddress);
    }

    private static async Task<TriageMailboxFixture> SeedNonMailboxTriageAsync(
        WebApplicationFactory<Program> factory)
    {
        var externalToken = $"upload:{Guid.NewGuid():N}";
        var sourceIdentity = new IntakeSourceIdentity(
            IntakeSourceChannel.ManualUpload, externalToken);
        var acceptedMatch = new IntakeEvidence(
            IntakeEvidenceSource.SystemDefault,
            IntakeEvidenceStrength.Strong,
            IntakeEvidenceFinding.AcceptedTriageMatch,
            "triage_signal",
            "Accepted triage match",
            "qdos_triage",
            1);

        await using var scope = factory.Services.CreateAsyncScope();
        var receiptId = await TriageQueuesWebTests.StoreMinimalReceiptAsync(
            scope.ServiceProvider,
            "upload.pdf",
            instructionDraft: QdosDraft("XY99ZZZ"),
            evidence: [acceptedMatch],
            sourceIdentity: sourceIdentity,
            sourceHash: new string('C', 64));
        var evaluationRevisionId = await TriageQueuesWebTests.StageAndCompleteEvaluationAsync(
            scope.ServiceProvider, receiptId);
        var triageRecord = await scope.ServiceProvider
            .GetRequiredService<ICreateTriageFromIntake>()
            .ExecuteAsync(
                new(
                    new(receiptId, sourceIdentity, new string('C', 64), evaluationRevisionId),
                    "XY99ZZZ",
                    acceptedMatch,
                    ActionActor.SystemWorker("intake-processing"),
                    $"triage-init:{Guid.NewGuid():N}"),
                CancellationToken.None);

        return new(
            triageRecord.CaseId,
            triageRecord.Version,
            receiptId,
            Guid.Empty,
            Guid.Empty,
            string.Empty);
    }

    /// <summary>
    /// A Triage Case takes the Principal its receipt established, so the
    /// fixture receipt names QDOS.
    /// </summary>
    private static InstructionDraft QdosDraft(string registration) => new(
        SuggestedPrincipalCode: "QDOS",
        ClaimantName: null,
        ClaimNumber: null,
        VehicleRegistration: registration,
        VehicleMake: null,
        VehicleModel: null,
        VehicleMileage: null,
        AccidentCircumstances: null,
        DateOfIncident: null,
        InspectionAddress: null);

    /// <summary>An Approved, activated Outgoing mailbox at <paramref name="address"/>: one that can send.</summary>
    private static async Task<Guid> SeedSendingMailboxAsync(
        WebApplicationFactory<Program> factory,
        string address)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var contextFactory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>();
        await using var context = await contextFactory.CreateDbContextAsync();
        if (await context.ApprovedMailboxes.SingleOrDefaultAsync(m => m.Address == address) is { } existing)
        {
            return existing.Id;
        }
        var id = Guid.NewGuid();
        context.ApprovedMailboxes.Add(new()
        {
            Id = id,
            Address = address,
            State = "Approved",
            AllowIncoming = false,
            AllowOutgoing = true,
            MailboxIdentity = $"forwarder-{id:N}",
            InboxFolderIdentity = "inbox",
            SentFolderIdentity = "sent-items",
            MailboxGeneration = 1,
            Version = 1,
            ActivatedAtUtc = ChaserNowUtc
        });
        await context.SaveChangesAsync();
        return id;
    }

    private static async Task<Guid> GetMailboxIdAsync(
        WebApplicationFactory<Program> factory,
        string address)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<IApprovedMailboxStore>();
        var mailbox = (await store.ListAsync(CancellationToken.None))
            .Single(item => item.Address == address);
        return mailbox.Id;
    }

    /// <summary>
    /// The approved mailboxes as an estate where no mailbox is Outgoing, so
    /// none can send.
    /// </summary>
    private sealed class WithoutOutgoingMailboxStore(IApprovedMailboxStore inner) : IApprovedMailboxStore
    {
        public async Task<IReadOnlyList<ApprovedMailbox>> ListAsync(CancellationToken cancellationToken) =>
            (await inner.ListAsync(cancellationToken))
                .Select(mailbox => mailbox with
                {
                    RouteScopes = [.. mailbox.RouteScopes.Where(scope => scope != ApprovedMailboxRouteScope.Outgoing)]
                })
                .ToArray();

        public Task<ApprovedMailbox> UpdateAsync(
            UpdateApprovedMailboxRequest request, CancellationToken cancellationToken) =>
            inner.UpdateAsync(request, cancellationToken);

        public Task<bool> IsApprovedAsync(
            string mailboxAddress, ApprovedMailboxRouteScope routeScope, CancellationToken cancellationToken) =>
            inner.IsApprovedAsync(mailboxAddress, routeScope, cancellationToken);
    }

    /// <summary>How many times a request read the origin message and the approved mailboxes.</summary>
    private sealed class TriageReadCounts
    {
        public int OriginMessageReads { get; set; }

        public int MailboxLists { get; set; }

        public void Reset()
        {
            OriginMessageReads = 0;
            MailboxLists = 0;
        }
    }

    private static WebApplicationFactory<Program> CountTriageReads(
        WebApplicationFactory<Program> factory,
        TriageReadCounts counts) =>
        factory.WithWebHostBuilder(builder =>
            builder.ConfigureServices(services =>
            {
                services.RemoveAll<IApprovedMailboxStore>();
                services.AddScoped<IApprovedMailboxStore>(provider => new CountingMailboxStore(
                    provider.GetRequiredService<EfApprovedMailboxStore>(), counts));
                services.RemoveAll<IRetainedMailQueries>();
                services.AddScoped<IRetainedMailQueries>(provider => new CountingRetainedMailQueries(
                    provider.GetRequiredService<EfRetainedMailboxMessageStore>(), counts));
            }));

    private sealed class CountingMailboxStore(IApprovedMailboxStore inner, TriageReadCounts counts)
        : IApprovedMailboxStore
    {
        public Task<IReadOnlyList<ApprovedMailbox>> ListAsync(CancellationToken cancellationToken)
        {
            counts.MailboxLists++;
            return inner.ListAsync(cancellationToken);
        }

        public Task<ApprovedMailbox> UpdateAsync(
            UpdateApprovedMailboxRequest request, CancellationToken cancellationToken) =>
            inner.UpdateAsync(request, cancellationToken);

        public Task<bool> IsApprovedAsync(
            string mailboxAddress, ApprovedMailboxRouteScope routeScope, CancellationToken cancellationToken) =>
            inner.IsApprovedAsync(mailboxAddress, routeScope, cancellationToken);
    }

    private sealed class CountingRetainedMailQueries(IRetainedMailQueries inner, TriageReadCounts counts)
        : IRetainedMailQueries
    {
        public Task<RetainedMailSearchMatches> FindSearchMatchesAsync(string searchTerm, string? principalCode, CancellationToken cancellationToken) =>
            inner.FindSearchMatchesAsync(searchTerm, principalCode, cancellationToken);

        public Task<RetainedMailPage> ListAsync(
            MailWorkspaceScope scope, int page, int pageSize, CancellationToken cancellationToken) =>
            inner.ListAsync(scope, page, pageSize, cancellationToken);

        public Task<RetainedMailCursorPage> ListByCursorAsync(
            MailWorkspaceScope scope,
            DateTimeOffset? beforeReceivedAtUtc,
            Guid? beforeId,
            int limit,
            CancellationToken cancellationToken) =>
            inner.ListByCursorAsync(scope, beforeReceivedAtUtc, beforeId, limit, cancellationToken);

        public Task<IReadOnlyList<int>> CountManyAsync(
            IReadOnlyList<MailWorkspaceScope> scopes, CancellationToken cancellationToken) =>
            inner.CountManyAsync(scopes, cancellationToken);

        public Task<RetainedMailDetail?> GetAsync(
            Guid id, CancellationToken cancellationToken, string? searchTerm = null, bool withConversation = false) =>
            inner.GetAsync(id, cancellationToken, searchTerm, withConversation);

        public Task<RetainedMailPreview?> GetPreviewAsync(
            Guid id, RetainedMailSummary? summary, CancellationToken cancellationToken) =>
            inner.GetPreviewAsync(id, summary, cancellationToken);

        public Task<RetainedMailDetail?> GetByOriginReceiptAsync(
            Guid originReceiptId, CancellationToken cancellationToken)
        {
            counts.OriginMessageReads++;
            return inner.GetByOriginReceiptAsync(originReceiptId, cancellationToken);
        }

        public Task<Guid?> FindIdByExternalReceiptTokenAsync(
            string externalReceiptToken, CancellationToken cancellationToken) =>
            inner.FindIdByExternalReceiptTokenAsync(externalReceiptToken, cancellationToken);

        public Task<Guid?> FindReceiptIdAsync(Guid id, CancellationToken cancellationToken) =>
            inner.FindReceiptIdAsync(id, cancellationToken);

        public Task<RetainedMailOriginal?> GetOriginalAsync(Guid id, CancellationToken cancellationToken) =>
            inner.GetOriginalAsync(id, cancellationToken);

        public Task<IReadOnlyList<RetainedMailMailbox>> ListMailboxesAsync(
            CancellationToken cancellationToken) =>
            inner.ListMailboxesAsync(cancellationToken);

        public Task<IReadOnlyList<string>> ListPrincipalsAsync(CancellationToken cancellationToken) =>
            inner.ListPrincipalsAsync(cancellationToken);

        public Task<IReadOnlyList<MailPollHealth>> ListPollHealthAsync(
            CancellationToken cancellationToken) =>
            inner.ListPollHealthAsync(cancellationToken);

        public Task<RetainedMailAttachmentTextRead?> ReadAttachmentTextAsync(
            Guid id, int attachmentOrdinal, int maximumCharacters, CancellationToken cancellationToken) =>
            inner.ReadAttachmentTextAsync(id, attachmentOrdinal, maximumCharacters, cancellationToken);

        public Task<int> CountAwaitingAutomationDecisionAsync(CancellationToken cancellationToken) =>
            inner.CountAwaitingAutomationDecisionAsync(cancellationToken);
    }

    private sealed class RecordingStaffMailSend : IStaffMailSend
    {
        private readonly object sync = new();
        private readonly List<StaffMailSendCommand> commands = [];
        private readonly Dictionary<string, StaffMailOperation> byOperationKey = [];
        private readonly Dictionary<Guid, StaffMailOperation> byOperationId = [];

        public int SendCalls
        {
            get { lock (sync) return commands.Count; }
        }

        public StaffMailSendCommand[] Commands
        {
            get { lock (sync) return commands.ToArray(); }
        }

        public StaffMailState NextState { get; set; } = StaffMailState.Submitted;

        public DateTimeOffset NextPreparedAtUtc { get; set; } = ChaserNowUtc;

        public Exception? ThrowOnSend { get; set; }

        /// <summary>
        /// When set, a new send is recorded as <see cref="NextState"/> and then
        /// throws as the engine does on an ambiguous provider answer: this
        /// fault inside <see cref="StaffMailOutcomeUnknownException"/>.
        /// </summary>
        public Exception? ProviderFault { get; set; }

        public Task<StaffMailOperation> SendAsync(
            StaffMailSendCommand command, CancellationToken cancellationToken)
        {
            if (ThrowOnSend is { } failure)
            {
                throw failure;
            }

            lock (sync)
            {
                if (byOperationKey.TryGetValue(command.OperationKey, out var existing))
                {
                    return Task.FromResult(existing);
                }

                var originalId = command.OriginalMessage?.RetainedMessageId;
                if (originalId is not null && commands.Any(item =>
                        item.OriginalMessage?.RetainedMessageId == originalId
                        && IsActive(byOperationKey[item.OperationKey].State)))
                {
                    throw new InvalidOperationException(
                        "An active correspondence operation already exists for this retained message.");
                }

                commands.Add(command);
                var preparedAtUtc = NextPreparedAtUtc;
                var operation = new StaffMailOperation(
                    Guid.NewGuid(),
                    NextState,
                    StaffMailAttemptStage.CreateDraft,
                    Version: 1,
                    preparedAtUtc,
                    SubmittedAtUtc: NextState is StaffMailState.Submitted or StaffMailState.Sent
                        ? preparedAtUtc : null,
                    ObservedSentAtUtc: NextState is StaffMailState.Sent ? preparedAtUtc : null,
                    FailureCode: NextState is StaffMailState.Failed ? "test_failure" : null,
                    command.ApprovedMailboxId,
                    command.ExpectedMailboxGeneration,
                    "test_hash",
                    AttemptRequestedAtUtc: null,
                    UploadSessionExpiresAtUtc: null,
                    Purpose: command.Purpose,
                    ContextId: command.ContextId,
                    ExpectedContextVersion: command.ExpectedContextVersion,
                    OriginalRetainedMessageId: command.OriginalMessage?.RetainedMessageId);

                byOperationKey[command.OperationKey] = operation;
                byOperationId[operation.Id] = operation;
                if (ProviderFault is { } fault)
                {
                    throw new StaffMailOutcomeUnknownException(operation, fault);
                }
                return Task.FromResult(operation);
            }
        }

        public void SeedOperation(StaffMailOperation operation)
        {
            lock (sync)
            {
                byOperationId[operation.Id] = operation;
            }
        }

        public Task<StaffMailOperation?> GetAsync(
            ActionActor actor, Guid operationId, CancellationToken cancellationToken)
        {
            lock (sync)
            {
                byOperationId.TryGetValue(operationId, out var operation);
                return Task.FromResult(operation);
            }
        }

        public Task<StaffMailOperation?> GetLatestForOriginalAsync(
            ActionActor actor, Guid retainedMessageId, CancellationToken cancellationToken)
        {
            lock (sync)
            {
                var matching = commands
                    .Where(c => c.OriginalMessage?.RetainedMessageId == retainedMessageId)
                    .Select(c => byOperationKey[c.OperationKey])
                    .LastOrDefault();
                return Task.FromResult(matching);
            }
        }

        public Task<StaffMailOperation> CancelAsync(
            ActionActor actor, Guid operationId, long expectedVersion, CancellationToken cancellationToken)
        {
            throw new NotSupportedException();
        }

        /// <summary>An Unknown send does not hold the message: staff may send again.</summary>
        private static bool IsActive(StaffMailState state) =>
            state is not StaffMailState.Sent
                and not StaffMailState.Failed
                and not StaffMailState.Cancelled
                and not StaffMailState.Unknown;
    }
}
