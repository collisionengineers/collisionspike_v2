using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Pegasus.Core.Assessment;
using Pegasus.Core.Cases;
using Pegasus.Core.Identity;
using Pegasus.Core.Intake;
using Pegasus.Core.PrincipalApi;
using Pegasus.Core.Workflow;
using Pegasus.Infrastructure.Persistence;
using Pegasus.Web.Presentation;

namespace Pegasus.IntegrationTests;

/// <summary>
/// API-01 through the composed Web host: the dedicated bearer scheme, the
/// Principal-bound intake path, idempotent replay, pause semantics and the
/// envelope bound. Processing is drained in-process exactly as the other
/// intake tests do, standing in for the Worker.
/// </summary>
[Trait("Category", "SqlServer")]
public sealed class PrincipalApiSubmissionTests
{
    private const string Submissions = "/api/principal/v1/submissions";
    private static readonly ActionActor Administrator = ActionActor.Staff(
        Guid.Parse("0f149cac-e1d4-4a57-925f-7c35d33d7f5b"),
        [StaffRole.Administrator]);

    private static WebApplicationFactory<Program> WithPrincipalApi(IntakeWebApplicationFactory factory) =>
        factory.WithWebHostBuilder(builder => builder.UseSetting("Features:PrincipalApi", "true"));

    [Fact]
    public async Task SurfaceIsAbsentUntilComposed()
    {
        using var factory = new IntakeWebApplicationFactory();
        using var client = IntakeWebDriver.CreateClient(factory);

        using var response = await client.PostAsync(
            Submissions,
            new StringContent("{}", Encoding.UTF8, "application/json"));

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    /// <summary>
    /// Off, the surface is absent for an anonymous caller too: a 404 problem
    /// document, not the sign-in redirect the staff fallback policy gives a
    /// path nothing took (R1342). The caller is genuinely anonymous, as a
    /// staff page still being sent to sign in shows.
    /// </summary>
    [Fact]
    public async Task AnAbsentSurfaceIsA404ProblemForAnAnonymousCaller()
    {
        using var factory = new IntakeWebApplicationFactory(useIntegrationTestAuthentication: true);
        using var client = AnonymousClient(factory);

        using (var staffPage = await client.GetAsync("/Cases"))
        {
            Assert.Equal(HttpStatusCode.Redirect, staffPage.StatusCode);
        }
        using (var read = await client.GetAsync(Submissions))
        {
            await AssertProblemAsync(read, HttpStatusCode.NotFound);
        }
        using (var submit = await client.PostAsync(
                   Submissions,
                   new StringContent("{}", Encoding.UTF8, "application/json")))
        {
            await AssertProblemAsync(submit, HttpStatusCode.NotFound);
        }
    }

    /// <summary>
    /// On, a route the surface does not have is a 404 problem document and a
    /// method a route does not take is a 405 problem document naming the one
    /// it does, for an anonymous or a credentialed caller alike; none is a
    /// sign-in redirect (R1342).
    /// </summary>
    [Fact]
    public async Task AnUnmatchedRouteOrMethodIsA404Or405ProblemNeverASignInRedirect()
    {
        using var factory = new IntakeWebApplicationFactory(useIntegrationTestAuthentication: true);
        using var api = WithPrincipalApi(factory);
        using var client = AnonymousClient(api);
        var secret = await IssueQdosCredentialAsync(api);

        using (var notAnId = await client.GetAsync($"{Submissions}/not-a-guid"))
        {
            await AssertProblemAsync(notAnId, HttpStatusCode.NotFound);
        }
        using (var otherVersion = await client.GetAsync("/api/principal/v2/submissions"))
        {
            await AssertProblemAsync(otherVersion, HttpStatusCode.NotFound);
        }
        using (var otherVersionSubmit = await client.PostAsync(
                   "/api/principal/v2/submissions",
                   new StringContent("{}", Encoding.UTF8, "application/json")))
        {
            await AssertProblemAsync(otherVersionSubmit, HttpStatusCode.NotFound);
        }
        using (var readCollection = await client.GetAsync(Submissions))
        {
            await AssertProblemAsync(readCollection, HttpStatusCode.MethodNotAllowed);
            Assert.Contains("POST", readCollection.Content.Headers.Allow);
        }
        using (var credentialedReadCollection = await SendAsync(client, HttpMethod.Get, Submissions, secret))
        {
            await AssertProblemAsync(credentialedReadCollection, HttpStatusCode.MethodNotAllowed);
            Assert.Contains("POST", credentialedReadCollection.Content.Headers.Allow);
        }
        using (var replace = await client.PutAsync(
                   $"{Submissions}/{Guid.NewGuid():D}",
                   new StringContent("{}", Encoding.UTF8, "application/json")))
        {
            await AssertProblemAsync(replace, HttpStatusCode.MethodNotAllowed);
            Assert.Contains("GET", replace.Content.Headers.Allow);
        }
    }

    /// <summary>
    /// A fault inside the API is a 500 problem document that says nothing of
    /// the fault, not an HTML error page, on a read and on a submission alike
    /// (R1342). A request the server could not read is the caller's fault and
    /// keeps the status the server gave it, here a 408, rather than a 500
    /// that tells the caller to try again. The test host runs as Development,
    /// so the developer exception page is the outer handler the surface's own
    /// catches before; elsewhere it is /Error. One host for all three.
    /// </summary>
    [Fact]
    public async Task AFaultIsA500ProblemAndNotAnHtmlErrorPage()
    {
        const string fault = "The submission store failed for this test.";
        const string unreadable = "X-Test-Unreadable";
        using var factory = new IntakeWebApplicationFactory();
        using var api = WithPrincipalApi(factory);
        using var faulting = api.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
        {
            services.RemoveAll<IPrincipalSubmissionStore>();
            services.AddScoped<IPrincipalSubmissionStore>(provider => throw Fault(provider));
        }));
        using var client = IntakeWebDriver.CreateClient(faulting);
        var secret = await IssueQdosCredentialAsync(faulting);

        using (var read = await SendAsync(client, HttpMethod.Get, $"{Submissions}/{Guid.NewGuid():D}", secret))
        {
            await AssertProblemAsync(read, HttpStatusCode.InternalServerError);
            Assert.DoesNotContain(fault, await read.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        }
        using (var submit = await SubmitAsync(
                   client, secret, "fault-1", [("note.pdf", IntakeTestEvidence.CreatePdf("Provider test"))]))
        {
            await AssertProblemAsync(submit, HttpStatusCode.InternalServerError);
            Assert.DoesNotContain(fault, await submit.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        }
        using (var request = new HttpRequestMessage(HttpMethod.Get, $"{Submissions}/{Guid.NewGuid():D}"))
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", secret);
            request.Headers.Add(unreadable, "true");
            using var refused = await client.SendAsync(request);
            await AssertProblemAsync(refused, HttpStatusCode.RequestTimeout);
            Assert.DoesNotContain(fault, await refused.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        }
        Assert.Equal(0, await (await factory.DatabaseAsync).ScalarAsync<int>("SELECT COUNT(*) FROM PrincipalSubmissions"));

        static Exception Fault(IServiceProvider provider) =>
            provider.GetRequiredService<IHttpContextAccessor>().HttpContext?.Request.Headers.ContainsKey(unreadable) == true
                ? new BadHttpRequestException(fault, StatusCodes.Status408RequestTimeout)
                : new InvalidOperationException(fault);
    }

    /// <summary>
    /// The limiter's refusal under the surface is a problem document too,
    /// with its Retry-After and the rate-limit security event (R1342, R1364).
    /// A read of an id no submission has spends the caller's budget as any
    /// request does. Its own host, so no other test spends this window.
    /// </summary>
    [Fact]
    public async Task ARefusedRateIsA429ProblemWithRetryAfter()
    {
        const int permitted = Pegasus.Web.PrincipalApi.PrincipalApi.RequestsPerCallerPerMinute;
        using var factory = new IntakeWebApplicationFactory();
        using var api = WithPrincipalApi(factory);
        using var client = IntakeWebDriver.CreateClient(api);
        var secret = await IssueQdosCredentialAsync(api);
        var unknown = $"{Submissions}/{Guid.NewGuid():D}";

        for (var attempt = 0; attempt < permitted; attempt++)
        {
            using var admitted = await SendAsync(client, HttpMethod.Get, unknown, secret);
            Assert.Equal(HttpStatusCode.NotFound, admitted.StatusCode);
        }

        using var limited = await SendAsync(client, HttpMethod.Get, unknown, secret);

        await AssertProblemAsync(limited, HttpStatusCode.TooManyRequests);
        Assert.Equal(TimeSpan.FromSeconds(60), limited.Headers.RetryAfter?.Delta);
        Assert.Equal(1, await (await factory.DatabaseAsync).ScalarAsync<int>(
            """
            SELECT COUNT(*) FROM SecurityEvents
            WHERE ReasonCode = N'principal_api_rate_limited' AND Outcome = N'Denied'
            """));
    }

    [Fact]
    public async Task RefusedCredentialsAre401WithASecurityEventAndNeverASignInRedirect()
    {
        using var factory = new IntakeWebApplicationFactory();
        using var api = WithPrincipalApi(factory);
        using var client = IntakeWebDriver.CreateClient(api);
        var secret = await IssueQdosCredentialAsync(api);

        using (var anonymous = await client.GetAsync($"{Submissions}/{Guid.NewGuid():D}"))
        {
            Assert.Equal(HttpStatusCode.Unauthorized, anonymous.StatusCode);
            Assert.Contains("pegasus-principal-api", anonymous.Headers.WwwAuthenticate.ToString());
            Assert.Equal("application/problem+json", anonymous.Content.Headers.ContentType?.MediaType);
        }

        // Change the last character to one it is not. Appending a fixed "A"
        // silently produced the *same* secret whenever the issued one already
        // ended in "A" — one run in sixteen, not one in sixty-four: the last
        // character of the 43-character base64url tail carries only 4 bits, so
        // it has 16 possible values. That authenticated and failed this
        // assertion for no reason a reader could see.
        var wrongSecret = secret[..^1] + (secret[^1] == 'A' ? 'B' : 'A');
        using (var wrong = await SendAsync(client, HttpMethod.Get, $"{Submissions}/{Guid.NewGuid():D}", wrongSecret))
        {
            Assert.Equal(HttpStatusCode.Unauthorized, wrong.StatusCode);
            Assert.DoesNotContain(secret, await wrong.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        }

        Assert.Equal(1, await (await factory.DatabaseAsync).ScalarAsync<int>(
            """
            SELECT COUNT(*) FROM SecurityEvents
            WHERE ReasonCode = N'principal_credential_missing' AND Outcome = N'Denied'
            """));
        Assert.Equal(1, await (await factory.DatabaseAsync).ScalarAsync<int>(
            $"""
            SELECT COUNT(*) FROM SecurityEvents
            WHERE ReasonCode = N'principal_credential_rejected' AND Outcome = N'Denied'
              AND SubjectId = N'{secret.Substring(4, 16)}'
            """));
        Assert.Equal(0, await (await factory.DatabaseAsync).ScalarAsync<int>(
            $"SELECT COUNT(*) FROM SecurityEvents WHERE SubjectId LIKE N'%{secret}%'"));
    }

    [Fact]
    public async Task SubmissionIsReceivedBoundToThePrincipalAndResolvesToACaseAfterProcessing()
    {
        // The typed classification double stands in for the generated QDOS
        // document tells, exactly as the allocation-recovery tests do; the
        // route, extraction, allocation and action-history paths are real.
        // The host runs on the system clock, not the suite's fixed one: this
        // test asserts the recorded order of three history entries by their
        // own OccurredAtUtc, which a pinned clock would collapse into a tie.
        using var factory = new IntakeWebApplicationFactory(
            "Development",
            true,
            TimeProvider.System,
            mailClassificationPolicy: new ConsumerTypedClassificationPolicy());
        using var api = WithPrincipalApi(factory);
        using var client = IntakeWebDriver.CreateClient(api);
        var secret = await IssueQdosCredentialAsync(api);
        // A forwarded instruction whose sender is not a QDOS route: only the
        // credential binds it to QDOS.
        var email = IntakeTestEvidence.CreateEmail(
            "instruction.eml",
            "QDOS instruction\r\nClaimant Name: Provider Claimant\r\nClaim Number: PROV-001\r\nVehicle Registration: AB12 CDE",
            senderAddress: "intermediary@example.test");

        using var created = await SubmitAsync(
            client, secret, "order-1", [("instruction.eml", email.Content)], "PROV-001");
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var receipt = await ReadJsonAsync(created);
        var submissionId = receipt.GetProperty("submissionId").GetGuid();
        Assert.Equal($"{Submissions}/{submissionId:D}", created.Headers.Location?.OriginalString);
        Assert.False(receipt.GetProperty("replayed").GetBoolean());
        Assert.Equal("PROV-001", receipt.GetProperty("principalReference").GetString());
        Assert.False(receipt.TryGetProperty("files", out _));

        using (var pending = await SendAsync(client, HttpMethod.Get, $"{Submissions}/{submissionId:D}", secret))
        {
            Assert.Equal(HttpStatusCode.OK, pending.StatusCode);
            var result = await ReadJsonAsync(pending);
            Assert.Equal("Received", result.GetProperty("status").GetString());
            Assert.Equal(JsonValueKind.Null, result.GetProperty("caseReference").ValueKind);
        }

        // The same key with the same body: a replay, not a new submission.
        using (var replay = await SubmitAsync(
                   client, secret, "order-1", [("instruction.eml", email.Content)], "PROV-001"))
        {
            Assert.Equal(HttpStatusCode.OK, replay.StatusCode);
            var replayed = await ReadJsonAsync(replay);
            Assert.Equal(submissionId, replayed.GetProperty("submissionId").GetGuid());
            Assert.True(replayed.GetProperty("replayed").GetBoolean());
        }

        // The same key with a different body: refused, and nothing new retained.
        var differentEmail = IntakeTestEvidence.CreateEmail(
            "other.eml", "A different provider instruction", senderAddress: "intermediary@example.test");
        using (var conflict = await SubmitAsync(
                   client, secret, "order-1", [("other.eml", differentEmail.Content)], "PROV-001"))
        {
            Assert.Equal(HttpStatusCode.Conflict, conflict.StatusCode);
        }

        await DrainAsync(api, submissionId);

        using (var complete = await SendAsync(client, HttpMethod.Get, $"{Submissions}/{submissionId:D}", secret))
        {
            Assert.Equal(HttpStatusCode.OK, complete.StatusCode);
            var result = await ReadJsonAsync(complete);
            Assert.Equal("Complete", result.GetProperty("status").GetString());
            var caseReference = result.GetProperty("caseReference").GetString();
            Assert.False(string.IsNullOrWhiteSpace(caseReference));
            Assert.Equal("CaseCreated", result.GetProperty("decision").GetString());
            // The declared claimant and registration reached the case, and the
            // reference belongs to the Principal the credential authenticated.
            Assert.StartsWith(QdosPrincipal.Code, caseReference, StringComparison.Ordinal);
        }

        await using var scope = api.Services.CreateAsyncScope();
        var contextFactory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>();
        await using var context = await contextFactory.CreateDbContextAsync();
        var principalId = await context.Principals.Where(item => item.Code == QdosPrincipal.Code)
            .Select(item => item.Id).SingleAsync();
        var history = await context.ActionHistory.AsNoTracking()
            .Where(item => item.AggregateType == PrincipalSubmissionPolicy.ActionHistoryAggregateType)
            .OrderBy(item => item.OccurredAtUtc)
            .ToListAsync();
        Assert.Equal(["Accepted", "Replayed", "Refused"], history.Select(item => item.Outcome));
        Assert.All(history, item =>
        {
            Assert.Equal(nameof(ActorKind.Principal), item.ActorKind);
            Assert.Equal(principalId.ToString("D"), item.ActorSubjectId);
        });
        var staged = await context.IntakeStagedReceipts.AsNoTracking().SingleAsync();
        Assert.Equal("principal_api", staged.SourceChannel);
        Assert.Equal($"principal:{principalId:D}", staged.Actor);
        // One submission, one receipt: the request as sent, carrying its files
        // as attachments rather than scattering them across receipts.
        Assert.Equal(PrincipalInstructionPolicy.SourceFileName, staged.SourceFileName);
        Assert.Equal(submissionId.ToString("N"), staged.ExternalReceiptToken);
    }

    [Fact]
    public async Task AcceptRecoveryRepairsTheSqlCandidateAfterAnInterruptedAccept()
    {
        using var factory = new IntakeWebApplicationFactory();
        using var api = WithPrincipalApi(factory);
        using var client = IntakeWebDriver.CreateClient(api);
        var secret = await IssueQdosCredentialAsync(api);

        using var created = await SubmitAsync(
            client,
            secret,
            "recovery-1",
            [("note.pdf", IntakeTestEvidence.CreatePdf("Provider test"))]);
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var submissionId = (await ReadJsonAsync(created)).GetProperty("submissionId").GetGuid();

        await using var scope = api.Services.CreateAsyncScope();
        var contextFactory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>();
        await using (var context = await contextFactory.CreateDbContextAsync())
        {
            var oldReceivedAtUtc = DateTimeOffset.UtcNow.AddMinutes(-2);
            Assert.Equal(1, await context.Database.ExecuteSqlInterpolatedAsync(
                $"UPDATE PrincipalSubmissions SET ReceivedAtUtc = {oldReceivedAtUtc} WHERE Id = {submissionId}"));
        }

        // Old enough to be a candidate, but its Accepted history is still there.
        var beforeRepair = await scope.ServiceProvider
            .GetRequiredService<ReconcilePrincipalSubmissions>()
            .ExecuteAsync(50, CancellationToken.None);
        Assert.Equal(0, beforeRepair.Candidates);

        await using (var context = await contextFactory.CreateDbContextAsync())
        {
            Assert.Equal(1, await context.Database.ExecuteSqlInterpolatedAsync(
                $"DELETE FROM ActionHistory WHERE AggregateType = {PrincipalSubmissionPolicy.ActionHistoryAggregateType} AND AggregateId = {submissionId:D} AND Outcome = {"Accepted"}"));
        }

        var result = await scope.ServiceProvider
            .GetRequiredService<ReconcilePrincipalSubmissions>()
            .ExecuteAsync(50, CancellationToken.None);

        Assert.Equal(1, result.Candidates);
        Assert.Equal(1, result.Repaired);
        Assert.Equal(0, result.Failures);

        await using var verification = await contextFactory.CreateDbContextAsync();
        var history = await verification.ActionHistory
            .AsNoTracking()
            .Where(item => item.AggregateType == PrincipalSubmissionPolicy.ActionHistoryAggregateType
                && item.AggregateId == submissionId.ToString("D"))
            .ToListAsync();
        var accepted = Assert.Single(history);
        Assert.Equal("Accepted", accepted.Outcome);
        Assert.Equal(PrincipalSubmissionPolicy.OperationKey(submissionId), accepted.CorrelationId);
    }

    /// <summary>
    /// A bare reservation — a submission row whose intake retention never
    /// happened — can never be repaired here: nothing removes it, and only a
    /// same-key retry can complete it. It must therefore never occupy the
    /// bounded candidate window, or one storage outage's worth of them
    /// permanently starves every genuinely repairable submission behind them.
    /// </summary>
    [Fact]
    public async Task AcceptRecoveryIsNotStarvedByOlderBareReservations()
    {
        using var factory = new IntakeWebApplicationFactory();
        using var api = WithPrincipalApi(factory);
        using var client = IntakeWebDriver.CreateClient(api);
        var secret = await IssueQdosCredentialAsync(api);

        using var created = await SubmitAsync(
            client,
            secret,
            "starved-1",
            [("note.pdf", IntakeTestEvidence.CreatePdf("Provider test"))]);
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var submissionId = (await ReadJsonAsync(created)).GetProperty("submissionId").GetGuid();

        await using var scope = api.Services.CreateAsyncScope();
        var contextFactory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>();
        var interruptedAtUtc = DateTimeOffset.UtcNow.AddMinutes(-2);
        await using (var context = await contextFactory.CreateDbContextAsync())
        {
            Assert.Equal(1, await context.Database.ExecuteSqlInterpolatedAsync(
                $"UPDATE PrincipalSubmissions SET ReceivedAtUtc = {interruptedAtUtc} WHERE Id = {submissionId}"));
            Assert.Equal(1, await context.Database.ExecuteSqlInterpolatedAsync(
                $"DELETE FROM ActionHistory WHERE AggregateType = {PrincipalSubmissionPolicy.ActionHistoryAggregateType} AND AggregateId = {submissionId:D} AND Outcome = {"Accepted"}"));

            // A day older than the interrupted accept, so oldest-first
            // ordering puts every one of them ahead of it.
            var template = await context.PrincipalSubmissions
                .AsNoTracking()
                .SingleAsync(item => item.Id == submissionId);
            for (var index = 0; index < 60; index++)
            {
                context.PrincipalSubmissions.Add(new PrincipalSubmissionEntity
                {
                    Id = Guid.NewGuid(),
                    PrincipalId = template.PrincipalId,
                    ReceivedAtUtc = interruptedAtUtc.AddDays(-1),
                    DeclaredInstructionJson = template.DeclaredInstructionJson
                });
            }

            await context.SaveChangesAsync();
        }

        var result = await scope.ServiceProvider
            .GetRequiredService<ReconcilePrincipalSubmissions>()
            .ExecuteAsync(50, CancellationToken.None);

        Assert.Equal(1, result.Candidates);
        Assert.Equal(1, result.Repaired);
        Assert.Equal(0, result.Failures);
        await using var verification = await contextFactory.CreateDbContextAsync();
        var accepted = await verification.ActionHistory
            .AsNoTracking()
            .SingleAsync(item => item.AggregateType == PrincipalSubmissionPolicy.ActionHistoryAggregateType
                && item.AggregateId == submissionId.ToString("D"));
        Assert.Equal("Accepted", accepted.Outcome);
    }

    /// <summary>
    /// What stops two Accepted rows reaching permanent history is the derived
    /// identity, so it has to be the database refusing the second write rather
    /// than a time window nobody can hold.
    /// </summary>
    [Fact]
    public async Task ASecondAcceptedRowForOneSubmissionIsRefused()
    {
        using var factory = new IntakeWebApplicationFactory();
        using var api = WithPrincipalApi(factory);
        using var client = IntakeWebDriver.CreateClient(api);
        var secret = await IssueQdosCredentialAsync(api);

        using var created = await SubmitAsync(
            client,
            secret,
            "duplicate-accept-1",
            [("note.pdf", IntakeTestEvidence.CreatePdf("Provider test"))]);
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var submissionId = (await ReadJsonAsync(created)).GetProperty("submissionId").GetGuid();

        await using var scope = api.Services.CreateAsyncScope();
        var principalId = await QdosPrincipalIdAsync(scope.ServiceProvider);
        // Exactly what accept recovery would append for this submission,
        // arriving after the request appended its own row.
        var written = await scope.ServiceProvider.GetRequiredService<IActionHistoryWriter>().TryAppendAsync(
            new(
                PrincipalSubmissionPolicy.AcceptedHistoryId(submissionId),
                PrincipalSubmissionPolicy.ActionHistoryAggregateType,
                submissionId.ToString("D"),
                "Submitted",
                ActionActor.Principal(principalId),
                DateTimeOffset.UtcNow,
                "Accepted",
                PrincipalSubmissionPolicy.OperationKey(submissionId)),
            CancellationToken.None);

        Assert.False(written);
        var contextFactory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>();
        await using var context = await contextFactory.CreateDbContextAsync();
        var accepted = await context.ActionHistory
            .AsNoTracking()
            .SingleAsync(item => item.AggregateType == PrincipalSubmissionPolicy.ActionHistoryAggregateType
                && item.AggregateId == submissionId.ToString("D")
                && item.Outcome == "Accepted");
        // The row that stands is the request's own, with the request's
        // correlation id rather than the recovery operation key.
        Assert.NotEqual(PrincipalSubmissionPolicy.OperationKey(submissionId), accepted.CorrelationId);
    }

    [Fact]
    public async Task PausedCredentialIsRefusedForSubmissionAndStillReadsItsOwnResult()
    {
        using var factory = new IntakeWebApplicationFactory();
        using var api = WithPrincipalApi(factory);
        using var client = IntakeWebDriver.CreateClient(api);
        var secret = await IssueQdosCredentialAsync(api);
        using var created = await SubmitAsync(client, secret, "order-2", [("note.pdf", IntakeTestEvidence.CreatePdf("Provider test"))]);
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var submissionId = (await ReadJsonAsync(created)).GetProperty("submissionId").GetGuid();

        await PauseQdosCredentialAsync(api);

        using (var refused = await SubmitAsync(client, secret, "order-3", [("note.pdf", IntakeTestEvidence.CreatePdf("Provider test"))]))
        {
            Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);
        }
        using (var read = await SendAsync(client, HttpMethod.Get, $"{Submissions}/{submissionId:D}", secret))
        {
            Assert.Equal(HttpStatusCode.OK, read.StatusCode);
        }

        Assert.Equal(1, await (await factory.DatabaseAsync).ScalarAsync<int>(
            """
            SELECT COUNT(*) FROM SecurityEvents
            WHERE ReasonCode = N'principal_credential_paused' AND Outcome = N'Denied'
            """));
        Assert.Equal(1, await (await factory.DatabaseAsync).ScalarAsync<int>("SELECT COUNT(*) FROM PrincipalSubmissions"));
    }

    [Fact]
    public async Task PausedCredentialIsRefusedBeforeTheBodyIsParsed()
    {
        using var factory = new IntakeWebApplicationFactory();
        using var api = WithPrincipalApi(factory);
        using var client = IntakeWebDriver.CreateClient(api);
        var secret = await IssueQdosCredentialAsync(api);

        await PauseQdosCredentialAsync(api);

        // A plain 403 assertion on a valid body also passes on the unfixed code.
        // Malformed JSON makes this go 400 if the guard moves below the read and
        // parse. This pins refusal ahead of parsing; the adjacent read and parse
        // in SubmitAsync remain proven by inspection.
        using var request = new HttpRequestMessage(HttpMethod.Post, Submissions)
        {
            Content = new StringContent("{", Encoding.UTF8, "application/json")
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", secret);
        request.Headers.Add("Idempotency-Key", "paused-malformed-1");

        using var response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [Fact]
    public async Task EnvelopeOverTheProviderFileBoundIs413AndAnotherPrincipalNeverSeesTheSubmission()
    {
        using var factory = new IntakeWebApplicationFactory();
        using var api = WithPrincipalApi(factory);
        using var client = IntakeWebDriver.CreateClient(api);
        var secret = await IssueQdosCredentialAsync(api);

        using (var oversize = await SubmitAsync(
                   client, secret, "order-4",
                   [("big.pdf", new byte[IntakeEnvelopeLimits.MaximumPrincipalApiFileLength + 1])]))
        {
            Assert.Equal(HttpStatusCode.RequestEntityTooLarge, oversize.StatusCode);
        }
        using (var missingKey = await SubmitAsync(
                   client, secret, idempotencyKey: null,
                   [("note.pdf", IntakeTestEvidence.CreatePdf("Provider test"))]))
        {
            Assert.Equal(HttpStatusCode.BadRequest, missingKey.StatusCode);
        }
        Assert.Equal(0, await (await factory.DatabaseAsync).ScalarAsync<int>("SELECT COUNT(*) FROM PrincipalSubmissions"));

        using var created = await SubmitAsync(client, secret, "order-5", [("note.pdf", IntakeTestEvidence.CreatePdf("Provider test"))]);
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var submissionId = (await ReadJsonAsync(created)).GetProperty("submissionId").GetGuid();

        var otherSecret = await IssueOtherPrincipalCredentialAsync(api);
        using var foreign = await SendAsync(client, HttpMethod.Get, $"{Submissions}/{submissionId:D}", otherSecret);
        Assert.Equal(HttpStatusCode.NotFound, foreign.StatusCode);
    }

    [Fact]
    public async Task UnsupportedAndSpoofedAttachmentsAreRefusedBeforeReservation()
    {
        using var factory = new IntakeWebApplicationFactory();
        using var api = WithPrincipalApi(factory);
        using var client = IntakeWebDriver.CreateClient(api);
        var secret = await IssueQdosCredentialAsync(api);

        using var unsupported = await SubmitAsync(client, secret, "unsupported-file",
            [("run.exe", new byte[] { 0x4D, 0x5A })]);
        Assert.Equal(HttpStatusCode.BadRequest, unsupported.StatusCode);

        using var spoofed = await SubmitAsync(client, secret, "spoofed-file",
            [("photo.jpg", "not a JPEG"u8.ToArray())]);
        Assert.Equal(HttpStatusCode.BadRequest, spoofed.StatusCode);
        Assert.Equal(0, await (await factory.DatabaseAsync).ScalarAsync<int>("SELECT COUNT(*) FROM PrincipalSubmissions"));

        using var supported = await SubmitAsync(client, secret, "supported-file",
            [("photo.jpg", new byte[] { 0xFF, 0xD8, 0xFF, 0xD9 })]);
        Assert.Equal(HttpStatusCode.Created, supported.StatusCode);
    }

    [Fact]
    public async Task ADeclaredAuditTakesItsReferencePrefixFromTheDeclaredVerdict()
    {
        using var factory = new IntakeWebApplicationFactory("Development", true, TimeProvider.System);
        using var api = WithPrincipalApi(factory);
        using var client = IntakeWebDriver.CreateClient(api);
        var secret = await IssueQdosCredentialAsync(api);

        using var created = await SubmitAsync(
            client,
            secret,
            "audit-1",
            [("instruction.pdf", IntakeTestEvidence.CreatePdf("Instruction"))],
            caseType: "audit",
            originalReportVerdict: "total-loss",
            originalReport: ("original-report.pdf", IntakeTestEvidence.CreatePdf("Original report")));
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var submissionId = (await ReadJsonAsync(created)).GetProperty("submissionId").GetGuid();

        await DrainAsync(api, submissionId);

        using var complete = await SendAsync(client, HttpMethod.Get, $"{Submissions}/{submissionId:D}", secret);
        var result = await ReadJsonAsync(complete);
        var caseReference = result.GetProperty("caseReference").GetString();
        // The declared verdict records the total-loss assessment separately
        // from the Audit identity (FRD-01).
        Assert.StartsWith("a.", caseReference, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("inspection", null, "")]
    [InlineData("audit", "repairable", "a.")]
    public async Task AnInstructionWithNoFilesIsAcceptedAndAllocatesItsCase(
        string caseType,
        string? originalReportVerdict,
        string referencePrefix)
    {
        using var factory = new IntakeWebApplicationFactory("Development", true, TimeProvider.System);
        using var api = WithPrincipalApi(factory);
        using var client = IntakeWebDriver.CreateClient(api);
        var secret = await IssueQdosCredentialAsync(api);

        // Files are optional for every kind, an Audit included (operator,
        // 2026-09-28): the declaration alone opens the Case.
        using var created = await SubmitAsync(
            client,
            secret,
            "fileless-1",
            [],
            caseType: caseType,
            originalReportVerdict: originalReportVerdict);
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var submissionId = (await ReadJsonAsync(created)).GetProperty("submissionId").GetGuid();

        await DrainAsync(api, submissionId);

        using var complete = await SendAsync(client, HttpMethod.Get, $"{Submissions}/{submissionId:D}", secret);
        var caseReference = (await ReadJsonAsync(complete)).GetProperty("caseReference").GetString();
        Assert.StartsWith(referencePrefix, caseReference, StringComparison.Ordinal);

        // No report was retained, so no Audit evidence is recorded: an Audit
        // Case shows Original report missing until the report is filed. The
        // declared verdict is still the Case's assessment and fills Repairable
        // status at creation (#919).
        await using var scope = api.Services.CreateAsyncScope();
        var contextFactory = scope.ServiceProvider
            .GetRequiredService<IDbContextFactory<PegasusDbContext>>();
        await using var context = await contextFactory.CreateDbContextAsync();
        var allocated = await context.Cases.AsNoTracking().SingleAsync();
        Assert.EndsWith(allocated.Reference, caseReference, StringComparison.Ordinal);
        Assert.Null(allocated.StandaloneAuditEvidenceId);
        Assert.Equal(originalReportVerdict, allocated.StandaloneAuditAssessment);
        var outcome = await context.CaseAssessmentFields.AsNoTracking()
            .Where(item => item.WorkId == allocated.Id
                && item.FieldPath == AssessmentVocabulary.OriginalReportOutcome)
            .Select(item => item.Value)
            .SingleOrDefaultAsync();
        Assert.Equal(originalReportVerdict, outcome);
    }

    [Fact]
    public async Task ADeclaredTriageOpensATriageCaseAndReturnsItsTriageReference()
    {
        using var factory = new IntakeWebApplicationFactory("Development", true, TimeProvider.System);
        using var api = WithPrincipalApi(factory);
        using var client = IntakeWebDriver.CreateClient(api);
        var secret = await IssueQdosCredentialAsync(api);

        using var created = await SubmitAsync(
            client, secret, "triage-1",
            [("request.pdf", IntakeTestEvidence.CreatePdf("Triage"))],
            caseType: "triage");
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var submissionId = (await ReadJsonAsync(created)).GetProperty("submissionId").GetGuid();

        await DrainAsync(api, submissionId);

        using var complete = await SendAsync(client, HttpMethod.Get, $"{Submissions}/{submissionId:D}", secret);
        var result = await ReadJsonAsync(complete);
        // A Triage is a Case type: it opens a Triage Case, whose t. Case/PO is
        // the result's reference, and links no instruction receipt (FRD-03, FRD-09).
        // Its decision reads CaseCreated as any other Case's does, never
        // NeedsSorting (R1362).
        Assert.Equal("Complete", result.GetProperty("status").GetString());
        Assert.Equal("CaseCreated", result.GetProperty("decision").GetString());
        Assert.StartsWith("t.", result.GetProperty("caseReference").GetString(), StringComparison.Ordinal);
        Assert.Equal(1, await (await factory.DatabaseAsync).ScalarAsync<int>("SELECT COUNT(*) FROM Triage"));
        Assert.Equal(1, await (await factory.DatabaseAsync).ScalarAsync<int>("SELECT COUNT(*) FROM Cases WHERE Type = N'triage'"));
        Assert.Equal(0, await (await factory.DatabaseAsync).ScalarAsync<int>("SELECT COUNT(*) FROM CaseIntakeLinks"));
        // The Triage is the destination. Without this the same material also
        // sits in the Unidentified queue, which is the two-queues defect
        // already closed for the mail route.
        Assert.Equal(0, await (await factory.DatabaseAsync).ScalarAsync<int>("SELECT COUNT(*) FROM UnidentifiedItems"));
    }

    [Fact]
    public async Task AMalformedFieldIs400NamingTheFieldAndRetainsNothing()
    {
        using var factory = new IntakeWebApplicationFactory();
        using var api = WithPrincipalApi(factory);
        using var client = IntakeWebDriver.CreateClient(api);
        var secret = await IssueQdosCredentialAsync(api);

        using var badType = await SubmitAsync(
            client, secret, "bad-1",
            [("note.pdf", "x"u8.ToArray())],
            caseType: "not-a-case-type");

        Assert.Equal(HttpStatusCode.BadRequest, badType.StatusCode);
        Assert.Equal("caseType", (await ReadJsonAsync(badType)).GetProperty("field").GetString());
        Assert.Equal(0, await (await factory.DatabaseAsync).ScalarAsync<int>("SELECT COUNT(*) FROM PrincipalSubmissions"));
    }

    /// <summary>
    /// R1360: a submission with no <c>vehicle.registration</c> is refused at
    /// the door for every case type, a Triage included: a 400 naming the
    /// field, and nothing retained, so nothing waits for staff to sort it.
    /// One host for both case types.
    /// </summary>
    [Fact]
    public async Task AnInstructionWithNoRegistrationIs400NamingTheFieldAndRetainsNothing()
    {
        using var factory = new IntakeWebApplicationFactory();
        using var api = WithPrincipalApi(factory);
        using var client = IntakeWebDriver.CreateClient(api);
        var secret = await IssueQdosCredentialAsync(api);

        foreach (var caseType in new[] { "inspection", "triage" })
        {
            using var refused = await SubmitAsync(
                client,
                secret,
                $"no-registration-{caseType}",
                [("note.pdf", IntakeTestEvidence.CreatePdf("Provider test"))],
                caseType: caseType,
                registration: null);

            await AssertProblemAsync(refused, HttpStatusCode.BadRequest);
            Assert.Equal("vehicle.registration", (await ReadJsonAsync(refused)).GetProperty("field").GetString());
        }

        var database = await factory.DatabaseAsync;
        Assert.Equal(0, await database.ScalarAsync<int>("SELECT COUNT(*) FROM PrincipalSubmissions"));
        Assert.Equal(0, await database.ScalarAsync<int>("SELECT COUNT(*) FROM IntakeStagedReceipts"));
    }

    [Fact]
    public async Task APrincipalCreatedCaseReadsItsDataSnapshotBack()
    {
        // The snapshot records the origin channel exactly as the receipt wrote
        // it — "principal_api". Reading it back is the path the case export
        // and the assessment tools take through ICaseDataQueries, so a reader
        // that does not know the channel fails the case after allocation
        // rather than at submission, where nothing would have been retained.
        using var factory = new IntakeWebApplicationFactory(
            "Development",
            true,
            TimeProvider.System,
            mailClassificationPolicy: new ConsumerTypedClassificationPolicy());
        using var api = WithPrincipalApi(factory);
        using var client = IntakeWebDriver.CreateClient(api);
        var secret = await IssueQdosCredentialAsync(api);
        var email = IntakeTestEvidence.CreateEmail(
            "instruction.eml",
            "QDOS instruction\r\nClaimant Name: Provider Claimant\r\nClaim Number: PROV-002\r\nVehicle Registration: AB12 CDE",
            senderAddress: "intermediary@example.test");

        using var created = await SubmitAsync(
            client, secret, "order-2", [("instruction.eml", email.Content)], "PROV-002");
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var submissionId = (await ReadJsonAsync(created)).GetProperty("submissionId").GetGuid();

        await DrainAsync(api, submissionId);

        string caseReference;
        using (var complete = await SendAsync(client, HttpMethod.Get, $"{Submissions}/{submissionId:D}", secret))
        {
            Assert.Equal(HttpStatusCode.OK, complete.StatusCode);
            var result = await ReadJsonAsync(complete);
            Assert.Equal("CaseCreated", result.GetProperty("decision").GetString());
            caseReference = result.GetProperty("caseReference").GetString()
                ?? throw new InvalidOperationException(
                    "The completed submission carried no case reference.");
        }

        await using var scope = api.Services.CreateAsyncScope();
        var contextFactory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>();
        await using var context = await contextFactory.CreateDbContextAsync();
        var caseId = await context.Cases
            .Where(item => item.Reference == caseReference)
            .Select(item => item.Id)
            .SingleAsync();

        var projection = await scope.ServiceProvider.GetRequiredService<ICaseDataQueries>()
            .GetAsync(caseId, CaseWorkSelector.Current, CancellationToken.None);

        Assert.NotNull(projection);
        Assert.NotNull(projection.Principal.PrincipalCode.Current);
        var principalCode = projection.Principal.PrincipalCode.Current!;
        Assert.Equal(QdosPrincipal.Code, principalCode.Value);
        Assert.Equal(CaseDataSourceKind.PrincipalApi, principalCode.Source.Kind);
        Assert.Equal(PrincipalInstructionPolicy.PolicyKey, principalCode.Source.PolicyKey);
        Assert.Equal(PrincipalInstructionPolicy.PolicyVersion, principalCode.Source.PolicyVersion);
        var originChannel = Assert.IsType<IntakeSourceChannel>(projection.Origin.Channel);
        Assert.Equal(IntakeSourceChannel.PrincipalApi, originChannel);
        Assert.Equal(PrincipalInstructionPolicy.ReaderKey, projection.Origin.SourceReaderKey);
        Assert.Equal(PrincipalInstructionPolicy.ReaderVersion, projection.Origin.SourceReaderVersion);
        Assert.Equal(
            OperatorLabels.PrincipalSubmissionApi.Source,
            OperatorLabels.SourceChannel(originChannel));
        Assert.Equal(
            OperatorLabels.PrincipalSubmissionApi.Source,
            OperatorLabels.SourceChannel("principal_api"));
        Assert.NotNull(projection.Claimant.Name.Current);
        var claimantName = projection.Claimant.Name.Current!;
        Assert.Equal(CaseDataSourceKind.PrincipalApi, claimantName.Source.Kind);
        Assert.Equal(
            new OperatorLabels.SourceTagWord(OperatorLabels.PrincipalSubmissionApi.Source, string.Empty),
            OperatorLabels.SourceTag(claimantName.Source));
    }

    /// <summary>
    /// The SQL read behind a result's Principal check (FRD-09, R1361): the
    /// Case each Principal's submission created reads back that Principal,
    /// and an id no Case has reads null.
    /// </summary>
    [Fact]
    public async Task TheSubmissionStoreReadsEachCasePrincipalAndNullForNoCase()
    {
        using var factory = new IntakeWebApplicationFactory();
        using var api = WithPrincipalApi(factory);
        using var client = IntakeWebDriver.CreateClient(api);
        var qdosSecret = await IssueQdosCredentialAsync(api);
        var otherSecret = await IssueOtherPrincipalCredentialAsync(api);
        // The shapes the existing-case tests above allocate for each Principal.
        var qdosCase = await AllocatedCaseReferenceAsync(
            qdosSecret, "case-principal-qdos", "12345/1", [("instruction.pdf", IntakeTestEvidence.CreatePdf("Provider test"))]);
        var otherCase = await AllocatedCaseReferenceAsync(otherSecret, "case-principal-other", "OTH-0001", []);

        await using var scope = api.Services.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var store = services.GetRequiredService<IPrincipalSubmissionStore>();
        var contextFactory = services.GetRequiredService<IDbContextFactory<PegasusDbContext>>();
        await using var context = await contextFactory.CreateDbContextAsync();
        foreach (var (reference, code) in new[] { (qdosCase, QdosPrincipal.Code), (otherCase, "OTHER") })
        {
            var caseId = await context.Cases.AsNoTracking()
                .Where(item => item.Reference == reference)
                .Select(item => item.Id)
                .SingleAsync();
            var principalId = await context.Principals.AsNoTracking()
                .Where(item => item.Code == code && item.IsActive)
                .Select(item => item.Id)
                .SingleAsync();

            Assert.Equal(principalId, await store.GetCasePrincipalIdAsync(caseId, CancellationToken.None));
        }

        Assert.Null(await store.GetCasePrincipalIdAsync(Guid.NewGuid(), CancellationToken.None));

        async Task<string> AllocatedCaseReferenceAsync(
            string secret,
            string idempotencyKey,
            string claimNumber,
            IReadOnlyList<(string Name, byte[] Bytes)> files)
        {
            using var created = await SubmitAsync(client, secret, idempotencyKey, files, claimNumber: claimNumber);
            Assert.Equal(HttpStatusCode.Created, created.StatusCode);
            var submissionId = (await ReadJsonAsync(created)).GetProperty("submissionId").GetGuid();
            await DrainAsync(api, submissionId);
            using var complete = await SendAsync(client, HttpMethod.Get, $"{Submissions}/{submissionId:D}", secret);
            return (await ReadJsonAsync(complete)).GetProperty("caseReference").GetString()
                ?? throw new InvalidOperationException("The submission allocated no Case.");
        }
    }

    /// <summary>
    /// H13: API-01 is create-only. A second declared instruction naming the
    /// same claim as an existing Case is durably received (201, its own
    /// submission id, its staged receipt retained), then terminates in
    /// processing under principal_existing_case_match with no evaluation, no
    /// second Case, no PO and no new Case association.
    /// </summary>
    [Fact]
    public async Task ASubmissionMatchingAnExistingCaseIsRejectedWithoutMutationOrDuplicateAllocation()
    {
        using var factory = new IntakeWebApplicationFactory();
        using var api = WithPrincipalApi(factory);
        using var client = IntakeWebDriver.CreateClient(api);
        var secret = await IssueQdosCredentialAsync(api);

        // Statement 1: the first, unmatched submission creates exactly one Case
        // and exactly one link.
        using var first = await SubmitAsync(
            client,
            secret,
            "existing-case-1",
            [("instruction.pdf", IntakeTestEvidence.CreatePdf("Provider test"))]);
        Assert.Equal(HttpStatusCode.Created, first.StatusCode);
        var firstId = (await ReadJsonAsync(first)).GetProperty("submissionId").GetGuid();
        await DrainAsync(api, firstId);

        await using (var scope = api.Services.CreateAsyncScope())
        {
            var contextFactory = scope.ServiceProvider
                .GetRequiredService<IDbContextFactory<PegasusDbContext>>();
            await using var context = await contextFactory.CreateDbContextAsync();
            Assert.Equal(1, await context.Cases.CountAsync());
            Assert.Equal(1, await context.CaseIntakeLinks.CountAsync());
        }

        // Statement 2: HTTP acceptance is unchanged for the duplicate - the
        // envelope is durably received first, exactly as FRD-09 requires.
        using var repeated = await SubmitAsync(
            client,
            secret,
            "existing-case-2",
            [("instruction.pdf", IntakeTestEvidence.CreatePdf("Provider test"))]);
        Assert.Equal(HttpStatusCode.Created, repeated.StatusCode);
        var repeatedId = (await ReadJsonAsync(repeated)).GetProperty("submissionId").GetGuid();
        Assert.NotEqual(firstId, repeatedId);

        await using (var scope = api.Services.CreateAsyncScope())
        {
            var services = scope.ServiceProvider;

            // Statement 3: the retained staged receipt exists and is untouched.
            var staged = await StagedReceiptAsync(services, repeatedId);

            // Statement 4: processing terminates as Failed with no evaluation -
            // so no review fields, no draft and no allocation attempt.
            var (status, evaluation) = await DrainStagedToTerminalAsync(services, staged.Id);
            Assert.Equal(QueuedIntakeStatusKind.Failed, status.Status);
            Assert.Equal(PrincipalExistingCaseMatchException.FailureCode, status.FailureCode);
            Assert.Null(evaluation);
        }

        // Statement 5: the Principal-visible result names the code.
        using (var refused = await SendAsync(
            client,
            HttpMethod.Get,
            $"{Submissions}/{repeatedId:D}",
            secret))
        {
            Assert.Equal(HttpStatusCode.OK, refused.StatusCode);
            var result = await ReadJsonAsync(refused);
            Assert.Equal("Failed", result.GetProperty("status").GetString());
            Assert.Equal(
                PrincipalExistingCaseMatchException.FailureCode,
                result.GetProperty("failureCode").GetString());
            Assert.Equal(JsonValueKind.Null, result.GetProperty("caseReference").ValueKind);
        }

        // Statements 6 and 7: no duplicate allocation, no new link, no mutation
        // of the matched Case.
        await using (var scope = api.Services.CreateAsyncScope())
        {
            var contextFactory = scope.ServiceProvider
                .GetRequiredService<IDbContextFactory<PegasusDbContext>>();
            await using var context = await contextFactory.CreateDbContextAsync();
            Assert.Equal(1, await context.Cases.CountAsync());
            Assert.Equal(1, await context.CaseIntakeLinks.CountAsync());
        }
    }

    /// <summary>
    /// Statement 8: an AMBIGUOUS match takes the identical path. PR 646 never
    /// drove this branch through the API - it was proven only by shared code -
    /// so it is executed here.
    ///
    /// Ambiguity needs two candidates that BOTH survive the eliminator, and the
    /// eliminator is contradiction-driven: a declared claim reference that
    /// differs from a candidate's ELIMINATES that candidate rather than adding
    /// a second one. Two cases carrying different claim references are
    /// therefore never ambiguous - each is eliminated in turn and the outcome
    /// is NoMatch. The real ambiguity is a duplicate: two cases indexed on the
    /// SAME identity, which is what this fixture seeds.
    /// </summary>
    [Fact]
    public async Task AnAmbiguousExistingCaseMatchIsRejectedOnTheSamePath()
    {
        using var factory = new IntakeWebApplicationFactory();
        using var api = WithPrincipalApi(factory);
        using var client = IntakeWebDriver.CreateClient(api);
        var secret = await IssueQdosCredentialAsync(api);

        using var created = await SubmitAsync(
            client,
            secret,
            "ambiguous-1",
            [("instruction.pdf", IntakeTestEvidence.CreatePdf("Provider test"))],
            claimNumber: "12345/1");
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        await DrainAsync(api, (await ReadJsonAsync(created)).GetProperty("submissionId").GetGuid());

        await using (var scope = api.Services.CreateAsyncScope())
        {
            var contextFactory = scope.ServiceProvider
                .GetRequiredService<IDbContextFactory<PegasusDbContext>>();
            await using var context = await contextFactory.CreateDbContextAsync();
            Assert.Equal(1, await context.Cases.CountAsync());

            // A duplicate of the case just created: the same provider, the same
            // claim token, the same vehicle and the same claimant. Nothing about
            // the next declaration can tell them apart, which is exactly the
            // ambiguity the rejection exists for.
            var template = await context.Cases.AsNoTracking().SingleAsync();
            var indexed = await context.Set<CaseMatchIndexEntity>().AsNoTracking().SingleAsync();
            var duplicateId = Guid.NewGuid();
            await context.Database.ExecuteSqlInterpolatedAsync(
                $"INSERT INTO Cases (Id, PrincipalId, SequenceLineageId, Year, Sequence, Reference, Type, InitialState, CustodyState, OriginIntakeReceiptId, InstructionComplete, ImagesComplete, CreatedAtUtc, Version, ConcurrencyToken) VALUES ({duplicateId}, {template.PrincipalId}, {template.SequenceLineageId}, {template.Year}, {template.Sequence + 1}, {"QDOS29999"}, {template.Type}, {template.InitialState}, {template.CustodyState}, {template.OriginIntakeReceiptId}, {template.InstructionComplete}, {template.ImagesComplete}, {template.CreatedAtUtc}, {0L}, {Guid.NewGuid()})");
            await CaseWorkFixture.InsertPrimaryWorksAsync(context);

            // CaseWorkflows.State is the CaseLifecycleState enum name; the
            // candidate query joins this row and parses it. It is deliberately
            // NOT CreatedInError, which would send the candidate through the
            // replacement redirect instead of leaving it to survive.
            await context.Database.ExecuteSqlInterpolatedAsync(
                $"INSERT INTO CaseWorkflows (CaseId, State, Version, ConcurrencyToken) VALUES ({duplicateId}, {nameof(CaseLifecycleState.NotReady)}, {0L}, {Guid.NewGuid()})");
            context.Set<CaseMatchIndexEntity>().Add(new CaseMatchIndexEntity
            {
                CaseId = duplicateId,
                PrincipalCode = indexed.PrincipalCode,
                DurableClaimToken = indexed.DurableClaimToken,
                NormalizedVrm = indexed.NormalizedVrm,
                NormalizedSurname = indexed.NormalizedSurname,
                NormalizedFirstInitial = indexed.NormalizedFirstInitial,
                IncidentDate = indexed.IncidentDate,
                MatchPolicyKey = indexed.MatchPolicyKey,
                MatchPolicyVersion = indexed.MatchPolicyVersion,
                UpdatedAtUtc = indexed.UpdatedAtUtc
            });
            await context.SaveChangesAsync();
        }

        // The same declared facts again: both indexed cases hit on every key and
        // neither is contradicted, so two candidates survive.
        using var ambiguous = await SubmitAsync(
            client,
            secret,
            "ambiguous-2",
            [("instruction.pdf", IntakeTestEvidence.CreatePdf("Provider test"))],
            claimNumber: "12345/1");
        Assert.Equal(HttpStatusCode.Created, ambiguous.StatusCode);
        var ambiguousId = (await ReadJsonAsync(ambiguous)).GetProperty("submissionId").GetGuid();

        await using (var scope = api.Services.CreateAsyncScope())
        {
            var services = scope.ServiceProvider;
            var staged = await StagedReceiptAsync(services, ambiguousId);
            var (status, evaluation) = await DrainStagedToTerminalAsync(services, staged.Id);
            Assert.Equal(QueuedIntakeStatusKind.Failed, status.Status);
            Assert.Equal(PrincipalExistingCaseMatchException.FailureCode, status.FailureCode);
            Assert.Null(evaluation);
        }

        await using (var scope = api.Services.CreateAsyncScope())
        {
            var contextFactory = scope.ServiceProvider
                .GetRequiredService<IDbContextFactory<PegasusDbContext>>();
            await using var context = await contextFactory.CreateDbContextAsync();

            // Nothing was allocated: the two cases are the one created and the
            // one seeded, and the only link is the first submission's.
            Assert.Equal(2, await context.Cases.CountAsync());
            Assert.Equal(1, await context.CaseIntakeLinks.CountAsync());
        }
    }

    /// <summary>
    /// The other half of the same rule, and the reason the fixture above seeds a
    /// duplicate rather than a second distinct case: a declared claim reference
    /// that CONTRADICTS the only candidate eliminates it, so the submission is
    /// an ordinary create-only one and a second case is allocated.
    /// </summary>
    [Fact]
    public async Task ASubmissionContradictingTheExistingCaseCreatesItsOwnCase()
    {
        using var factory = new IntakeWebApplicationFactory();
        using var api = WithPrincipalApi(factory);
        using var client = IntakeWebDriver.CreateClient(api);
        var secret = await IssueQdosCredentialAsync(api);

        using var first = await SubmitAsync(
            client,
            secret,
            "contradicting-1",
            [("instruction.pdf", IntakeTestEvidence.CreatePdf("Provider test"))],
            claimNumber: "12345/1");
        Assert.Equal(HttpStatusCode.Created, first.StatusCode);
        await DrainAsync(api, (await ReadJsonAsync(first)).GetProperty("submissionId").GetGuid());

        using var second = await SubmitAsync(
            client,
            secret,
            "contradicting-2",
            [("instruction.pdf", IntakeTestEvidence.CreatePdf("Provider test"))],
            claimNumber: "12345/2");
        Assert.Equal(HttpStatusCode.Created, second.StatusCode);
        await DrainAsync(api, (await ReadJsonAsync(second)).GetProperty("submissionId").GetGuid());

        await using var scope = api.Services.CreateAsyncScope();
        var contextFactory = scope.ServiceProvider
            .GetRequiredService<IDbContextFactory<PegasusDbContext>>();
        await using var context = await contextFactory.CreateDbContextAsync();
        Assert.Equal(2, await context.Cases.CountAsync());
        Assert.Equal(2, await context.CaseIntakeLinks.CountAsync());
    }

    /// <summary>
    /// R1055: a Principal with no instruction profile, so no route-owned
    /// case-match policy, still has its Cases indexed and a second declaration
    /// of the same claim refused, rather than allocated as a duplicate.
    /// </summary>
    [Fact]
    public async Task APrincipalWithNoInstructionProfileIsRefusedForAClaimItAlreadyHas()
    {
        using var factory = new IntakeWebApplicationFactory();
        using var api = WithPrincipalApi(factory);
        using var client = IntakeWebDriver.CreateClient(api);
        var secret = await IssueOtherPrincipalCredentialAsync(api);

        using var first = await SubmitAsync(client, secret, "other-claim-1", [], claimNumber: "OTH-0001");
        Assert.Equal(HttpStatusCode.Created, first.StatusCode);
        await DrainAsync(api, (await ReadJsonAsync(first)).GetProperty("submissionId").GetGuid());

        await using (var scope = api.Services.CreateAsyncScope())
        {
            var contextFactory = scope.ServiceProvider
                .GetRequiredService<IDbContextFactory<PegasusDbContext>>();
            await using var context = await contextFactory.CreateDbContextAsync();
            Assert.Equal(1, await context.Cases.CountAsync());
            var indexed = await context.Set<CaseMatchIndexEntity>().AsNoTracking().SingleAsync();
            Assert.Equal("OTHER", indexed.PrincipalCode);
            Assert.Equal("OTH-0001", indexed.DurableClaimToken);
        }

        using var repeated = await SubmitAsync(client, secret, "other-claim-2", [], claimNumber: "oth-0001");
        Assert.Equal(HttpStatusCode.Created, repeated.StatusCode);
        var repeatedId = (await ReadJsonAsync(repeated)).GetProperty("submissionId").GetGuid();
        await using (var scope = api.Services.CreateAsyncScope())
        {
            var services = scope.ServiceProvider;
            var staged = await StagedReceiptAsync(services, repeatedId);
            var (status, _) = await DrainStagedToTerminalAsync(services, staged.Id);
            Assert.Equal(QueuedIntakeStatusKind.Failed, status.Status);
            Assert.Equal(PrincipalExistingCaseMatchException.FailureCode, status.FailureCode);

            var contextFactory = services.GetRequiredService<IDbContextFactory<PegasusDbContext>>();
            await using var context = await contextFactory.CreateDbContextAsync();
            Assert.Equal(1, await context.Cases.CountAsync());
        }
    }

    private static async Task<HttpResponseMessage> SubmitAsync(
        HttpClient client,
        string secret,
        string? idempotencyKey,
        IReadOnlyList<(string Name, byte[] Bytes)> files,
        string claimNumber = "12345/1",
        string caseType = "inspection",
        string? originalReportVerdict = null,
        (string Name, byte[] Bytes)? originalReport = null,
        string? registration = "AB12CDE")
    {
        var body = new Dictionary<string, object?>
        {
            ["claimNumber"] = claimNumber,
            ["caseType"] = caseType,
            ["originalReportVerdict"] = originalReportVerdict,
            ["claimant"] = new Dictionary<string, object?> { ["name"] = "Alex Mercer" },
            // Null leaves the member out, as a caller that never sent it would.
            ["vehicle"] = registration is null
                ? new Dictionary<string, object?>()
                : new Dictionary<string, object?> { ["registration"] = registration },
            ["files"] = files.Select(File).ToArray(),
            ["originalReport"] = originalReport is { } report ? File(report) : null
        };

        using var request = new HttpRequestMessage(HttpMethod.Post, Submissions)
        {
            Content = new StringContent(
                JsonSerializer.Serialize(body),
                Encoding.UTF8,
                "application/json")
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", secret);
        if (idempotencyKey is not null)
        {
            request.Headers.Add("Idempotency-Key", idempotencyKey);
        }

        return await client.SendAsync(request);

        static Dictionary<string, object?> File((string Name, byte[] Bytes) file) => new()
        {
            ["fileName"] = file.Name,
            ["contentBase64"] = Convert.ToBase64String(file.Bytes)
        };
    }

    private static async Task<HttpResponseMessage> SendAsync(
        HttpClient client,
        HttpMethod method,
        string path,
        string secret)
    {
        using var request = new HttpRequestMessage(method, path);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", secret);
        return await client.SendAsync(request);
    }

    private static async Task<JsonElement> ReadJsonAsync(HttpResponseMessage response)
    {
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return document.RootElement.Clone();
    }

    /// <summary>
    /// A client the integration-test scheme leaves anonymous, so a path the
    /// staff fallback policy meets is challenged to sign in as it is in
    /// production.
    /// </summary>
    private static HttpClient AnonymousClient(WebApplicationFactory<Program> factory)
    {
        var client = IntakeWebDriver.CreateClient(factory);
        client.DefaultRequestHeaders.Add("X-Test-Anonymous", "true");
        return client;
    }

    /// <summary>The contract's problem document, and never a redirect (R1342).</summary>
    private static async Task AssertProblemAsync(HttpResponseMessage response, HttpStatusCode status)
    {
        Assert.Equal(status, response.StatusCode);
        Assert.Null(response.Headers.Location);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
        Assert.Equal((int)status, (await ReadJsonAsync(response)).GetProperty("status").GetInt32());
    }

    private static async Task<Guid> QdosPrincipalIdAsync(IServiceProvider services)
    {
        var contextFactory = services.GetRequiredService<IDbContextFactory<PegasusDbContext>>();
        await using var context = await contextFactory.CreateDbContextAsync();
        return await context.Principals.Where(item => item.Code == QdosPrincipal.Code)
            .Select(item => item.Id).SingleAsync();
    }

    private static async Task<string> IssueQdosCredentialAsync(WebApplicationFactory<Program> api)
    {
        await using var scope = api.Services.CreateAsyncScope();
        var principalId = await QdosPrincipalIdAsync(scope.ServiceProvider);
        var issued = await scope.ServiceProvider.GetRequiredService<IIssuePrincipalCredential>().ExecuteAsync(
            await CredentialRequestAsync(
                scope.ServiceProvider,
                principalId,
                0,
                $"issue:{Guid.NewGuid():N}",
                "principal api test"),
            default);
        return issued.Secret ?? throw new InvalidOperationException("The issued secret was not returned.");
    }

    private static async Task PauseQdosCredentialAsync(WebApplicationFactory<Program> api)
    {
        await using var scope = api.Services.CreateAsyncScope();
        var principalId = await QdosPrincipalIdAsync(scope.ServiceProvider);
        var current = await scope.ServiceProvider.GetRequiredService<IGetPrincipalCredential>()
            .ExecuteAsync(Administrator, principalId, default)
            ?? throw new InvalidOperationException("The credential was not issued.");
        await scope.ServiceProvider.GetRequiredService<IPausePrincipalCredential>().ExecuteAsync(
            await CredentialRequestAsync(
                scope.ServiceProvider,
                principalId,
                current.Version,
                $"pause:{Guid.NewGuid():N}",
                "principal api test"),
            default);
    }

    private static async Task<string> IssueOtherPrincipalCredentialAsync(WebApplicationFactory<Program> api)
    {
        await using var scope = api.Services.CreateAsyncScope();
        var services = scope.ServiceProvider;
        await services.GetRequiredService<IContactDirectoryAdministration>().SaveAsync(
            new SaveContactRequest(
                Administrator, Guid.NewGuid(), 0, "Other Provider", null, null, null, null, true,
                ContactRole.Principal, "OTHER", CaseInspectionMode.PhysicalAddress, [],
                "principal-api:principal:other"),
            default);
        Guid principalId;
        await using (var context = await services.GetRequiredService<IDbContextFactory<PegasusDbContext>>()
            .CreateDbContextAsync())
        {
            principalId = await context.Principals.AsNoTracking()
                .Where(item => item.Code == "OTHER" && item.IsActive)
                .Select(item => item.Id)
                .SingleAsync();
        }
        var issued = await services.GetRequiredService<IIssuePrincipalCredential>().ExecuteAsync(
            await CredentialRequestAsync(
                services,
                principalId,
                0,
                "principal-api:issue:other",
                "principal api test"),
            default);
        return issued.Secret ?? throw new InvalidOperationException("The issued secret was not returned.");
    }

    private static async Task<PrincipalCredentialCommandRequest> CredentialRequestAsync(
        IServiceProvider services,
        Guid principalId,
        long expectedCredentialVersion,
        string operationKey,
        string reason)
    {
        var contextFactory = services.GetRequiredService<IDbContextFactory<PegasusDbContext>>();
        await using var context = await contextFactory.CreateDbContextAsync();
        var contact = await context.Principals.AsNoTracking()
            .Where(item => item.Id == principalId)
            .Select(item => new { ContactVersion = item.Organization.Version })
            .SingleAsync();
        return new(
            principalId,
            expectedCredentialVersion,
            Administrator,
            operationKey,
            reason,
            contact.ContactVersion);
    }

    /// <summary>
    /// Drains the submission's one staged receipt, standing in for the Worker
    /// timer and queue trigger. One submission is one receipt: its files are
    /// that receipt's attachments, not receipts of their own.
    /// </summary>
    private static async Task DrainAsync(WebApplicationFactory<Program> api, Guid submissionId)
    {
        await using var scope = api.Services.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var staged = await StagedReceiptAsync(services, submissionId);
        _ = await IntakeWebDriver.DrainStagedAsync(services, staged.Id);
    }

    private static async Task<IntakeStagedReceipt> StagedReceiptAsync(
        IServiceProvider services,
        Guid submissionId) =>
        await services.GetRequiredService<IIntakeWorkStore>().FindBySourceIdentityAsync(
            new(IntakeSourceChannel.PrincipalApi, PrincipalSubmissionPolicy.SubmissionToken(submissionId)),
            CancellationToken.None)
            ?? throw new InvalidOperationException("The submission was not retained as a staged receipt.");

    /// <summary>
    /// Pumps a staged receipt until its queued status is terminal - Complete OR
    /// Failed - and returns that status with the (possibly null) completed
    /// evaluation. <see cref="IntakeWebDriver.DrainStagedAsync"/> waits for an
    /// evaluation that a terminal input failure never produces, so it loops for
    /// ever on this shape. Mirrors that method's dispatch-then-late-dispatch
    /// retry so a frozen test clock cannot stall a backoff. Private to this
    /// class: the shared helper is Stream-A-owned test support.
    /// </summary>
    private static async Task<(QueuedIntakeStatus Status, IntakeEvaluationRevision? Evaluation)>
        DrainStagedToTerminalAsync(IServiceProvider services, Guid stagedReceiptId)
    {
        var workStore = services.GetRequiredService<IIntakeWorkStore>();
        var statuses = services.GetRequiredService<IQueuedIntakeStatusQueries>();
        var timeProvider = services.GetRequiredService<TimeProvider>();
        IIntakeWorkEnqueuer Enqueuer() =>
            new IntakeWebDriver.ImmediateIntakeWorkEnqueuer(IntakeWebDriver.CreateProcessor(services));

        while (true)
        {
            var status = await statuses.GetAsync(stagedReceiptId, CancellationToken.None)
                ?? throw new InvalidOperationException("The staged receipt has no queued status.");
            if (status.Status is QueuedIntakeStatusKind.Complete or QueuedIntakeStatusKind.Failed)
            {
                return (
                    status,
                    await workStore.GetCompletedEvaluationAsync(stagedReceiptId, CancellationToken.None));
            }

            var dispatched = await new DispatchPendingIntakeWork(workStore, Enqueuer(), timeProvider)
                .ExecuteAsync(1, CancellationToken.None);
            if (dispatched == 0)
            {
                dispatched = await new DispatchPendingIntakeWork(
                        workStore,
                        Enqueuer(),
                        new LateTimeProvider(timeProvider, TimeSpan.FromMinutes(10)))
                    .ExecuteAsync(1, CancellationToken.None);
            }

            Assert.Equal(1, dispatched);
        }
    }

    private sealed class LateTimeProvider(TimeProvider inner, TimeSpan offset) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => inner.GetUtcNow() + offset;
    }
}
