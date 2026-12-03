using System.Net;
using System.Reflection;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Pegasus.Core.Actors;
using Pegasus.Core.AiWork;
using Pegasus.Core.Documents;
using Pegasus.Core.Identity;
using Pegasus.Core.Operations;
using Pegasus.Infrastructure.Persistence;
using Pegasus.Web.Authentication;
using Pegasus.Web.Pages.Administration;
using Pegasus.Web.Presentation;

namespace Pegasus.IntegrationTests;

[Trait("Category", "SqlServer")]
public sealed class AdministrationSearchAccountWebTests
{
    [Fact]
    public async Task CanonicalAdministrationSearchAndPasswordRoutesRenderRealCallers()
    {
        using var factory = new IntakeWebApplicationFactory();
        using var client = IntakeWebDriver.CreateClient(factory);

        foreach (var route in new[]
                 {
                     "/Administration/Configuration",
                     "/Administration/Mailboxes",
                     "/Account/PasswordChange"
                 })
        {
            using var response = await client.GetAsync(route);
            response.EnsureSuccessStatusCode();
            var html = await response.Content.ReadAsStringAsync();
            Assert.Contains("<main", html, StringComparison.OrdinalIgnoreCase);
        }

        using var administration = await client.GetAsync("/Administration");
        var administrationHtml = await administration.Content.ReadAsStringAsync();
        Assert.Contains("/Administration/Configuration", administrationHtml, StringComparison.Ordinal);
        Assert.Contains("/Administration/Mailboxes", administrationHtml, StringComparison.Ordinal);

        // The Action logs card is now Logs.
        Assert.Contains("href=\"/Administration/Logs\"", administrationHtml, StringComparison.Ordinal);

        using var shell = await client.GetAsync("/Notifications?handler=ShellDialog&name=account");
        var shellHtml = await shell.Content.ReadAsStringAsync();

        Assert.Contains("href=\"/Account/PasswordChange\"", shellHtml, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AdministrationAndPasswordFormsRenderAntiforgeryTokens()
    {
        using var factory = new IntakeWebApplicationFactory();
        using var client = IntakeWebDriver.CreateClient(factory);

        foreach (var route in new[]
                 {
                     "/Administration/Configuration",
                     "/Administration/Mailboxes",
                     "/Account/PasswordChange"
                 })
        {
            using var response = await client.GetAsync(route);
            response.EnsureSuccessStatusCode();
            var html = await response.Content.ReadAsStringAsync();
            Assert.Contains("name=\"__RequestVerificationToken\"", html, StringComparison.Ordinal);
        }
    }

    /// <summary>
    /// Change password: each password field carries the Show / Hide control the
    /// sign-in page has, and the submit button sits directly in the form
    /// (v41 S6, signed off 19 October 2026).
    /// </summary>
    [Fact]
    public async Task PasswordChangeFieldsCarryShowHideAndTheSubmitButtonSitsInTheForm()
    {
        using var factory = new IntakeWebApplicationFactory();
        using var client = IntakeWebDriver.CreateClient(factory);

        using var response = await client.GetAsync("/Account/PasswordChange");
        response.EnsureSuccessStatusCode();
        var html = await response.Content.ReadAsStringAsync();

        foreach (var field in new[] { "CurrentPassword", "NewPassword", "ConfirmPassword" })
        {
            Assert.Contains(
                $"data-password-reveal aria-controls=\"{field}\" aria-pressed=\"false\" aria-label=\"Show password\" hidden>Show</button>",
                html,
                StringComparison.Ordinal);
        }

        // The form tag helper closes the form with the request verification token.
        Assert.Matches(
            "</div>\\s*<button type=\"submit\" class=\"btn btn--primary\"[^>]*>Change password</button>\\s*(<input[^>]*>\\s*)?</form>",
            html);
    }

    [Theory]
    [InlineData("", "NewPassword123", "NewPassword123", "Enter your current password.")]
    [InlineData("ShortCurrent", "Sh0rt!", "Sh0rt!", "The new password must be at least 8 characters.")]
    [InlineData("MismatchCurrent", "NewPassword123", "ConfirmPassword123", "The passwords do not match.")]
    [InlineData("WrongCurrent", "NewPassword123", "NewPassword123", "The current password is incorrect.")]
    public async Task PasswordChangeRefusalsShowErrorsWithoutReRenderingPasswords(
        string currentPassword,
        string newPassword,
        string confirmPassword,
        string expectedError)
    {
        using var factory = new IntakeWebApplicationFactory();
        using var client = IntakeWebDriver.CreateClient(factory);
        using var page = await client.GetAsync("/Account/PasswordChange");
        var pageHtml = await page.Content.ReadAsStringAsync();
        page.EnsureSuccessStatusCode();

        using var response = await client.PostAsync(
            "/Account/PasswordChange",
            new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["__RequestVerificationToken"] = FormValue(pageHtml, "__RequestVerificationToken"),
                ["OperationKey"] = FormValue(pageHtml, "OperationKey"),
                ["CurrentPassword"] = currentPassword,
                ["NewPassword"] = newPassword,
                ["ConfirmPassword"] = confirmPassword
            }));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var html = await response.Content.ReadAsStringAsync();
        Assert.Contains(expectedError, html, StringComparison.Ordinal);
        Assert.Equal(string.Empty, InputValueOrEmpty(html, "CurrentPassword"));
        Assert.Equal(string.Empty, InputValueOrEmpty(html, "NewPassword"));
        Assert.Equal(string.Empty, InputValueOrEmpty(html, "ConfirmPassword"));
        foreach (var password in new[] { currentPassword, newPassword, confirmPassword })
        {
            if (!string.IsNullOrEmpty(password))
            {
                Assert.DoesNotContain(password, html, StringComparison.Ordinal);
            }
        }
    }

    [Fact]
    public async Task AdministrationRoutesDenyARequestWithoutCurrentAdministratorRole()
    {
        using var factory = new IntakeWebApplicationFactory(useIntegrationTestAuthentication: false);
        _ = factory.Services;
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var userManager = scope.ServiceProvider.GetRequiredService<UserManager<PegasusIdentityUser>>();
            var user = await userManager.FindByIdAsync(
                DevelopmentOfflineIdentity.AdministratorId.ToString("D"));
            Assert.NotNull(user);
            Assert.True(await userManager.RemoveFromRoleAsync(
                user,
                StaffRoleNames.Administrator) is { Succeeded: true });
        }

        using var client = IntakeWebDriver.CreateClient(factory);
        foreach (var route in new[]
                 {
                     "/Administration/Configuration",
                     "/Administration/Mailboxes",
                     "/Administration/Logs"
                 })
        {
            using var response = await client.GetAsync(route);
            Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        }
    }

    [Fact]
    public void AdministrationPageModelsDeclareAdministratorPolicy()
    {
        Assert.Equal(
            StaffRoleNames.Administrator,
            typeof(ConfigurationModel).GetCustomAttribute<AuthorizeAttribute>()?.Policy);
        Assert.Equal(
            StaffRoleNames.Administrator,
            typeof(MailboxesModel).GetCustomAttribute<AuthorizeAttribute>()?.Policy);
        Assert.Equal(StaffRoleNames.Administrator, typeof(HealthModel).GetCustomAttribute<AuthorizeAttribute>()?.Policy);
        Assert.Equal(StaffRoleNames.Administrator, typeof(LogsModel).GetCustomAttribute<AuthorizeAttribute>()?.Policy);
        Assert.Equal(StaffRoleNames.Administrator, typeof(AiJobsModel).GetCustomAttribute<AuthorizeAttribute>()?.Policy);
        Assert.Equal(StaffRoleNames.Administrator, typeof(ReportsModel).GetCustomAttribute<AuthorizeAttribute>()?.Policy);
        Assert.Equal(StaffRoleNames.Administrator, typeof(PhotoLinksModel).GetCustomAttribute<AuthorizeAttribute>()?.Policy);
        Assert.Equal(StaffRoleNames.Administrator, typeof(IntegrationsModel).GetCustomAttribute<AuthorizeAttribute>()?.Policy);
        Assert.Equal(StaffRoleNames.Administrator, typeof(ClassifierModel).GetCustomAttribute<AuthorizeAttribute>()?.Policy);
    }

    [Theory]
    [InlineData("/Administration/Health")]
    [InlineData("/Administration/Logs")]
    [InlineData("/Administration/Logs?tab=intake")]
    [InlineData("/Administration/AiJobs")]
    [InlineData("/Administration/Reports")]
    [InlineData("/Administration/PhotoLinks")]
    [InlineData("/Administration/Classifier")]
    [InlineData("/Administration/Automation")]
    public async Task NewAdministrationRoutesForbidNonAdministrators(string route)
    {
        using var factory = new IntakeWebApplicationFactory(useIntegrationTestAuthentication: true);
        using var client = IntakeWebDriver.CreateClient(factory);
        client.DefaultRequestHeaders.Add("X-Test-Roles", "User");

        using var response = await client.GetAsync(route);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [Fact]
    public async Task ActionLogsSelectPeopleByDisplayName()
    {
        var now = DateTimeOffset.UtcNow;
        using var factory = new IntakeWebApplicationFactory();
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var contextFactory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>();
            await using var context = await contextFactory.CreateDbContextAsync();
            context.ActionHistory.AddRange(
                new ActionHistoryEntity
                {
                    Id = Guid.NewGuid(),
                    AggregateType = "Administration",
                    AggregateId = "selected-person",
                    EventKind = "selected_person_action",
                    ActorKind = "Staff",
                    ActorSubjectId = DevelopmentOfflineIdentity.AdministratorId.ToString("D"),
                    ActorRolesJson = "[]",
                    OccurredAtUtc = now,
                    Outcome = "Succeeded",
                    CorrelationId = "selected-person"
                },
                new ActionHistoryEntity
                {
                    Id = Guid.NewGuid(),
                    AggregateType = "Administration",
                    AggregateId = "other-person",
                    EventKind = "other_person_action",
                    ActorKind = "Staff",
                    ActorSubjectId = Guid.NewGuid().ToString("D"),
                    ActorRolesJson = "[]",
                    OccurredAtUtc = now,
                    Outcome = "Succeeded",
                    CorrelationId = "other-person"
                });
            await context.SaveChangesAsync();
        }

        using var client = IntakeWebDriver.CreateClient(factory);
        var from = Uri.EscapeDataString(now.AddDays(-1).ToString("O"));
        var to = Uri.EscapeDataString(now.AddDays(1).ToString("O"));
        var actor = DevelopmentOfflineIdentity.AdministratorId.ToString("D");

        var html = await client.GetStringAsync(
            $"/Administration/Logs?From={from}&To={to}&Actor={actor}");

        Assert.Contains($"value=\"{actor}\"", html, StringComparison.OrdinalIgnoreCase);
        Assert.Contains(DevelopmentOfflineIdentity.UserName, html, StringComparison.Ordinal);
        // The Action column reads the stored code in words and the Result column
        // one spelling, whichever way the writer spelt either (v41 A13).
        Assert.Contains(OperatorLabels.ActionLogAction("selected_person_action"), html, StringComparison.Ordinal);
        Assert.DoesNotContain(OperatorLabels.ActionLogAction("other_person_action"), html, StringComparison.Ordinal);
        Assert.Contains(">Succeeded</td>", html, StringComparison.Ordinal);
    }

    /// <summary>
    /// The Person filter offers every account, so one past the hundredth can
    /// be chosen and stays chosen (#1542).
    /// </summary>
    [Fact]
    public async Task ThePersonFilterOffersAnAccountBeyondTheHundredth()
    {
        using var factory = new IntakeWebApplicationFactory();
        await IntakeWebDriver.SeedUserAccountsAsync(factory, 101);
        var beyond = await IntakeWebDriver.StaffIdAsync(factory, "bulk-100");
        using var client = IntakeWebDriver.CreateClient(factory);

        var html = await client.GetStringAsync($"/Administration/Logs?Actor={beyond:D}");

        Assert.Matches(
            $"<option(?=[^>]*value=\"{beyond:D}\")(?=[^>]*selected=\"selected\")[^>]*>bulk-100</option>",
            html);
    }

    [Fact]
    public async Task ActionLogsBatchLinkAiJobRowsAndLeaveMissingJobsUnlabelled()
    {
        var subjectId = Guid.NewGuid();
        var missingJobId = Guid.NewGuid();
        using var factory = new IntakeWebApplicationFactory();
        // The job's history row is stamped by the app's own clock (a fixed
        // test time, not the wall clock), so the query window has to be
        // built from that same clock or the row falls outside it.
        var now = factory.Services.GetRequiredService<TimeProvider>().GetUtcNow();
        Guid jobId;
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var store = scope.ServiceProvider.GetRequiredService<IAiJobStore>();
            var created = await store.CreateAsync(
                new(
                    AiJobKind.UnidentifiedResolution,
                    AiJobSubjectKind.Unidentified,
                    subjectId,
                    "U777",
                    "Propose a destination for this Unidentified item.",
                    null,
                    null,
                    ActionActor.Staff(
                        DevelopmentOfflineIdentity.AdministratorId,
                        [StaffRole.Administrator]),
                    "wp4b-ai-job-action-log-link",
                    AiJobPolicy.DefaultExpiry),
                CancellationToken.None);
            jobId = created.JobId;
        }

        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var contextFactory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>();
            await using var context = await contextFactory.CreateDbContextAsync();
            context.ActionHistory.Add(new ActionHistoryEntity
            {
                Id = Guid.NewGuid(),
                AggregateType = "ai_job",
                AggregateId = missingJobId.ToString("D"),
                EventKind = "ai_job_missing_subject",
                ActorKind = nameof(ActorKind.Automation),
                ActorSubjectId = "pegasus-automation",
                ActorRolesJson = "[]",
                OccurredAtUtc = now,
                Outcome = "Succeeded",
                CorrelationId = "ai-job-missing-subject"
            });
            await context.SaveChangesAsync();
        }

        using var client = IntakeWebDriver.CreateClient(factory);
        var from = Uri.EscapeDataString(now.AddDays(-1).ToString("O"));
        var to = Uri.EscapeDataString(now.AddDays(1).ToString("O"));

        var html = await client.GetStringAsync(
            $"/Administration/Logs?From={from}&To={to}&Area=ai_job");

        // An AI job's recorded aggregate is the job, so the Reference column
        // alone would print a bare identifier. It resolves to the record the
        // job names, which is what makes this view the readable AI history
        // behind the Work Centre's AI jobs.
        Assert.Contains($"/Unidentified/{subjectId:D}", html, StringComparison.OrdinalIgnoreCase);
        Assert.Contains(">U777</a>", html, StringComparison.Ordinal);
        Assert.DoesNotContain(jobId.ToString("D"), html, StringComparison.OrdinalIgnoreCase);
        var missingJobRow = ActionLogRow(html, OperatorLabels.ActionLogAction("ai_job_missing_subject"));
        Assert.Contains("&#x2014;", missingJobRow, StringComparison.Ordinal);
        Assert.DoesNotContain(missingJobId.ToString("D"), missingJobRow, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task ActionLogPagerTraversesOneHundredAndOneFilteredRows()
    {
        const string actor = "pager-actor";
        var now = DateTimeOffset.UtcNow;
        using var factory = new IntakeWebApplicationFactory();
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var contextFactory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>();
            await using var context = await contextFactory.CreateDbContextAsync();
            context.ActionHistory.AddRange(Enumerable.Range(0, 101).Select(index => new ActionHistoryEntity
            {
                Id = Guid.NewGuid(),
                AggregateType = "Case",
                AggregateId = $"case-{index:000}",
                EventKind = $"action-{index:000}",
                ActorKind = "Staff",
                ActorSubjectId = actor,
                ActorRolesJson = "[]",
                OccurredAtUtc = now.AddMinutes(-index),
                Outcome = "Succeeded",
                CorrelationId = $"pager-{index:000}"
            }));
            await context.SaveChangesAsync();
        }

        using var client = IntakeWebDriver.CreateClient(factory);
        var from = Uri.EscapeDataString(now.AddDays(-1).ToString("O"));
        var to = Uri.EscapeDataString(now.AddDays(1).ToString("O"));
        var first = await client.GetStringAsync($"/Administration/Logs?From={from}&To={to}&Actor={actor}");
        Assert.Contains("Page 1", first, StringComparison.Ordinal);
        Assert.Contains("page=2", first, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Actor=pager-actor", first, StringComparison.OrdinalIgnoreCase);

        var second = await client.GetStringAsync($"/Administration/Logs?From={from}&To={to}&Actor={actor}&page=2");
        Assert.Contains("Page 2", second, StringComparison.Ordinal);
        Assert.Contains("page=1", second, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("page=3", second, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Actor=pager-actor", second, StringComparison.OrdinalIgnoreCase);

        var third = await client.GetStringAsync($"/Administration/Logs?From={from}&To={to}&Actor={actor}&page=3");
        Assert.Contains("Page 3", third, StringComparison.Ordinal);
        Assert.Contains("page=2", third, StringComparison.OrdinalIgnoreCase);
        Assert.Contains(OperatorLabels.ActionLogAction("action-100"), third, StringComparison.Ordinal);
        Assert.DoesNotContain("page=4", third, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task ActionLogPageValidationIsSeparateFromPeriodValidation()
    {
        using var factory = new IntakeWebApplicationFactory();
        using var client = IntakeWebDriver.CreateClient(factory);

        var html = await client.GetStringAsync("/Administration/Logs?page=0");

        Assert.Contains("Choose a valid page.", html, StringComparison.Ordinal);
        Assert.DoesNotContain(OperatorLabels.IntakeLog.PeriodInvalid, html, StringComparison.Ordinal);

        // A period that ends before it starts reads the Management Reports sentence.
        var reversed = await client.GetStringAsync(
            "/Administration/Logs?From=2026-09-10T12%3A00&To=2026-09-10T11%3A00");
        Assert.Contains(OperatorLabels.IntakeLog.PeriodInvalid, reversed, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ActionLogsUnifiesSecurityEventsAndFiltersTheDisplayedReference()
    {
        var now = DateTimeOffset.UtcNow;
        using var factory = new IntakeWebApplicationFactory();
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var contextFactory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>();
            await using var context = await contextFactory.CreateDbContextAsync();
            context.ActionHistory.Add(new ActionHistoryEntity
            {
                Id = Guid.NewGuid(),
                AggregateType = "Case",
                AggregateId = "case-reference",
                EventKind = "case_saved",
                ActorKind = "Staff",
                ActorSubjectId = "action-actor",
                ActorRolesJson = "[]",
                OccurredAtUtc = now.AddMinutes(-1),
                Outcome = "Succeeded",
                CorrelationId = "action-correlation"
            });
            context.SecurityEvents.Add(new SecurityEventEntity
            {
                Id = Guid.NewGuid(),
                Type = "SignInFailed",
                SubjectId = "security-subject",
                OccurredAtUtc = now,
                Outcome = "Denied",
                CorrelationId = "security-correlation",
                ReasonCode = "invalid_credentials"
            });
            await context.SaveChangesAsync();
        }

        using var client = IntakeWebDriver.CreateClient(factory);
        var from = Uri.EscapeDataString(now.AddDays(-1).ToString("O"));
        var to = Uri.EscapeDataString(now.AddDays(1).ToString("O"));

        var security = await client.GetStringAsync(
            $"/Administration/Logs?From={from}&To={to}&Area=Security&Record=security-subject");
        Assert.Contains(OperatorLabels.ActionLogAction("SignInFailed"), security, StringComparison.Ordinal);
        Assert.Contains("security-subject", security, StringComparison.Ordinal);
        Assert.DoesNotContain("case-reference", security, StringComparison.Ordinal);

        var action = await client.GetStringAsync(
            $"/Administration/Logs?From={from}&To={to}&Record=case-reference");
        Assert.Contains(OperatorLabels.ActionLogAction("case_saved"), action, StringComparison.Ordinal);
        Assert.Contains("case-reference", action, StringComparison.Ordinal);
        Assert.DoesNotContain("security-subject", action, StringComparison.Ordinal);

        var oldest = await client.GetStringAsync(
            $"/Administration/Logs?From={from}&To={to}&Sort=oldest");
        Assert.True(
            oldest.IndexOf("case-reference", StringComparison.Ordinal)
            < oldest.IndexOf("security-subject", StringComparison.Ordinal));
    }

    /// <summary>
    /// A security event names the account it was about, so before the acting
    /// principal was recorded every Security-area row read as an unknown user.
    /// The acting operator is now stored beside the subject, and the recorded
    /// kind is parsed case-insensitively because it is whatever a writer stored.
    /// </summary>
    [Fact]
    public async Task ActionLogsNameTheOperatorWhoActedOnASecurityEvent()
    {
        var now = DateTimeOffset.UtcNow;
        var targetAccount = Guid.NewGuid();
        using var factory = new IntakeWebApplicationFactory();
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var contextFactory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>();
            await using var context = await contextFactory.CreateDbContextAsync();
            context.SecurityEvents.Add(new SecurityEventEntity
            {
                Id = Guid.NewGuid(),
                Type = "SecurityStampChanged",
                SubjectId = targetAccount.ToString("D"),
                OccurredAtUtc = now,
                Outcome = "Succeeded",
                CorrelationId = "acting-operator-recorded",
                ReasonCode = "staff_account_disabled",
                ActorKind = "staff",
                ActorSubjectId = DevelopmentOfflineIdentity.AdministratorId.ToString("D")
            });
            await context.SaveChangesAsync();
        }

        using var client = IntakeWebDriver.CreateClient(factory);
        var from = Uri.EscapeDataString(now.AddDays(-1).ToString("O"));
        var to = Uri.EscapeDataString(now.AddDays(1).ToString("O"));

        var html = await client.GetStringAsync(
            $"/Administration/Logs?From={from}&To={to}&Area=Security");
        var row = ActionLogRow(html, OperatorLabels.ActionLogAction("SecurityStampChanged"));

        Assert.Contains(DevelopmentOfflineIdentity.UserName, row, StringComparison.Ordinal);
        Assert.DoesNotContain("Unknown user", row, StringComparison.Ordinal);
        Assert.DoesNotContain(
            DevelopmentOfflineIdentity.AdministratorId.ToString("D"),
            row,
            StringComparison.OrdinalIgnoreCase);

        // The person filter still finds the row by the account it was about,
        // and now also by the operator who acted.
        var byActor = await client.GetStringAsync(
            $"/Administration/Logs?From={from}&To={to}&Actor={DevelopmentOfflineIdentity.AdministratorId:D}");
        Assert.Contains(OperatorLabels.ActionLogAction("SecurityStampChanged"), byActor, StringComparison.Ordinal);
        var bySubject = await client.GetStringAsync(
            $"/Administration/Logs?From={from}&To={to}&Actor={targetAccount:D}");
        Assert.Contains(OperatorLabels.ActionLogAction("SecurityStampChanged"), bySubject, StringComparison.Ordinal);
    }

    /// <summary>
    /// Rows written before the acting principal was recorded are not backfilled
    /// with a guess: they are labelled by what the event is, which is honest and
    /// is never "Unknown user".
    /// </summary>
    [Fact]
    public async Task ALegacySecurityEventIsLabelledByWhatItIsRatherThanAnUnknownUser()
    {
        var now = DateTimeOffset.UtcNow;
        using var factory = new IntakeWebApplicationFactory();
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var contextFactory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>();
            await using var context = await contextFactory.CreateDbContextAsync();
            context.SecurityEvents.Add(new SecurityEventEntity
            {
                Id = Guid.NewGuid(),
                Type = "SignIn",
                SubjectId = "unknown",
                OccurredAtUtc = now,
                Outcome = "Denied",
                CorrelationId = "legacy-security-row",
                ReasonCode = "invalid_security_stamp"
            });
            await context.SaveChangesAsync();
        }

        using var client = IntakeWebDriver.CreateClient(factory);
        var from = Uri.EscapeDataString(now.AddDays(-1).ToString("O"));
        var to = Uri.EscapeDataString(now.AddDays(1).ToString("O"));

        var html = await client.GetStringAsync(
            $"/Administration/Logs?From={from}&To={to}&Area=Security");
        // The reason code is not a column; the recorded event type is.
        var row = ActionLogRow(html, OperatorLabels.ActionLogAction("SignIn"));

        Assert.Contains("Sign-in", row, StringComparison.Ordinal);
        Assert.DoesNotContain(ActorDisplayNames.UnknownStaff, row, StringComparison.Ordinal);
    }

    /// <summary>
    /// AI work, the application's own work and a colleague's work are three
    /// different answers to "who did this", and a removed colleague is a former
    /// colleague rather than an unknown one.
    /// </summary>
    [Fact]
    public async Task ActionLogsSeparateAiWorkSystemWorkAndFormerStaffFromColleagues()
    {
        var now = DateTimeOffset.UtcNow;
        var removedStaff = Guid.NewGuid();
        using var factory = new IntakeWebApplicationFactory();
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var contextFactory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>();
            await using var context = await contextFactory.CreateDbContextAsync();
            context.ActionHistory.AddRange(
                HistoryRow("ai_job", "ai-job-row", "ai_job_taken", "Automation", "pegasus-automation", now),
                HistoryRow("Case", "system-row", "case_chased", "SystemWorker", "worker", now.AddSeconds(-1)),
                HistoryRow("Case", "former-staff-row", "case_saved", "Staff", removedStaff.ToString("D"), now.AddSeconds(-2)));
            await context.SaveChangesAsync();
        }

        using var client = IntakeWebDriver.CreateClient(factory);
        var from = Uri.EscapeDataString(now.AddDays(-1).ToString("O"));
        var to = Uri.EscapeDataString(now.AddDays(1).ToString("O"));

        var html = await client.GetStringAsync($"/Administration/Logs?From={from}&To={to}");

        var aiRow = ActionLogRow(html, OperatorLabels.ActionLogAction("ai_job_taken"));
        Assert.Contains(">AI<", aiRow, StringComparison.Ordinal);
        Assert.Contains("AI job", aiRow, StringComparison.Ordinal);
        // The AI actor chip is the shared status chip (v41 A6).
        Assert.Contains($"<span class=\"status status--neutral\">{OperatorLabels.ActionLogAiActor}</span>", aiRow, StringComparison.Ordinal);

        var systemRow = ActionLogRow(html, OperatorLabels.ActionLogAction("case_chased"));
        Assert.Contains(OperatorLabels.SystemActorLabel, systemRow, StringComparison.Ordinal);
        Assert.DoesNotContain(">AI<", systemRow, StringComparison.Ordinal);

        var formerRow = ActionLogRow(html, "former-staff-row");
        Assert.Contains(ActorDisplayNames.FormerStaff, formerRow, StringComparison.Ordinal);
        Assert.DoesNotContain(ActorDisplayNames.UnknownStaff, formerRow, StringComparison.Ordinal);
        Assert.DoesNotContain(removedStaff.ToString("D"), formerRow, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// "What did the AI do" is a question about a class of actor, not about one
    /// subject id, so the log filters by actor kind as well as by person.
    /// </summary>
    [Fact]
    public async Task TheActorTypeFilterSelectsOneClassOfActor()
    {
        var now = DateTimeOffset.UtcNow;
        using var factory = new IntakeWebApplicationFactory();
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var contextFactory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>();
            await using var context = await contextFactory.CreateDbContextAsync();
            context.ActionHistory.AddRange(
                HistoryRow("ai_job", "kind-filter-ai", "ai_job_created", "Automation", "pegasus-automation", now),
                HistoryRow("Case", "kind-filter-staff", "case_saved", "Staff", DevelopmentOfflineIdentity.AdministratorId.ToString("D"), now.AddSeconds(-1)),
                HistoryRow("Case", "kind-filter-system", "case_chased", "SystemWorker", "worker", now.AddSeconds(-2)));
            context.SecurityEvents.Add(new SecurityEventEntity
            {
                Id = Guid.NewGuid(),
                Type = "PasswordChanged",
                SubjectId = DevelopmentOfflineIdentity.AdministratorId.ToString("D"),
                OccurredAtUtc = now.AddSeconds(-3),
                Outcome = "Succeeded",
                CorrelationId = "kind-filter-security",
                ReasonCode = "password_changed",
                ActorKind = "Staff",
                ActorSubjectId = DevelopmentOfflineIdentity.AdministratorId.ToString("D")
            });
            await context.SaveChangesAsync();
        }

        using var client = IntakeWebDriver.CreateClient(factory);
        var from = Uri.EscapeDataString(now.AddDays(-1).ToString("O"));
        var to = Uri.EscapeDataString(now.AddDays(1).ToString("O"));

        var ai = await client.GetStringAsync(
            $"/Administration/Logs?From={from}&To={to}&ActorType=Automation");
        Assert.Contains("kind-filter-ai", ai, StringComparison.Ordinal);
        Assert.DoesNotContain("kind-filter-staff", ai, StringComparison.Ordinal);
        Assert.DoesNotContain("kind-filter-system", ai, StringComparison.Ordinal);
        Assert.DoesNotContain(OperatorLabels.ActionLogAction("PasswordChanged"), ai, StringComparison.Ordinal);

        var staff = await client.GetStringAsync(
            $"/Administration/Logs?From={from}&To={to}&ActorType=Staff");
        Assert.Contains("kind-filter-staff", staff, StringComparison.Ordinal);
        Assert.Contains(OperatorLabels.ActionLogAction("PasswordChanged"), staff, StringComparison.Ordinal);
        Assert.DoesNotContain("kind-filter-ai", staff, StringComparison.Ordinal);

        var system = await client.GetStringAsync(
            $"/Administration/Logs?From={from}&To={to}&ActorType=SystemWorker");
        Assert.Contains("kind-filter-system", system, StringComparison.Ordinal);
        Assert.DoesNotContain("kind-filter-ai", system, StringComparison.Ordinal);

        // A value that is not an actor kind carries no meaning, so it is dropped
        // rather than turned into a refused request.
        var unrecognised = await client.GetStringAsync(
            $"/Administration/Logs?From={from}&To={to}&ActorType=not-a-kind");
        Assert.Contains("kind-filter-ai", unrecognised, StringComparison.Ordinal);
        Assert.Contains("kind-filter-staff", unrecognised, StringComparison.Ordinal);
    }

    /// <summary>
    /// Minutes are the smallest unit the log is filtered and read by: storage
    /// keeps its sub-second precision, but neither the period pickers nor the
    /// Time column show seconds, and a minute-only value still binds. The
    /// pickers are London office time, as the Time column is.
    /// </summary>
    [Fact]
    public async Task TheActionLogPeriodPickersAndTimeColumnStopAtMinutes()
    {
        // 10:43 UTC is 11:43 in London: British summer time.
        var occurredAt = new DateTimeOffset(2026, 9, 10, 10, 43, 27, 123, TimeSpan.Zero);
        using var factory = new IntakeWebApplicationFactory();
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var contextFactory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>();
            await using var context = await contextFactory.CreateDbContextAsync();
            context.ActionHistory.Add(HistoryRow(
                "Case", "minute-precision-row", "case_saved", "Staff",
                DevelopmentOfflineIdentity.AdministratorId.ToString("D"), occurredAt));
            await context.SaveChangesAsync();
        }

        using var client = IntakeWebDriver.CreateClient(factory);
        // One London hour, whatever the host's zone: read as UTC it would be
        // 12:00 to 13:00 London and miss the row.
        var html = await client.GetStringAsync(
            "/Administration/Logs?From=2026-09-10T11%3A00&To=2026-09-10T12%3A00");

        Assert.Contains("\"2026-09-10T11:00\"", html, StringComparison.Ordinal);
        Assert.Contains("\"2026-09-10T12:00\"", html, StringComparison.Ordinal);
        Assert.DoesNotContain("2026-09-10T11:00:00", html, StringComparison.Ordinal);
        Assert.Contains("step=\"60\"", html, StringComparison.Ordinal);
        // The sort and page links carry the same London window, with no offset.
        Assert.Contains("From=2026-09-10T11%3A00%3A00&amp;To=2026-09-10T12%3A00%3A00", html, StringComparison.Ordinal);

        var row = ActionLogRow(html, "minute-precision-row");
        Assert.Contains("10 Sep 2026 11:43", row, StringComparison.Ordinal);
        Assert.Contains(OperatorLabels.OfficeTime(occurredAt), row, StringComparison.Ordinal);
        // The machine-readable instant keeps full precision; the words do not.
        // Razor's attribute encoder writes the offset's '+' as &#x2B;.
        Assert.Contains(
            System.Text.Encodings.Web.HtmlEncoder.Default.Encode(occurredAt.ToString("O")),
            row,
            StringComparison.Ordinal);
        Assert.DoesNotContain(occurredAt.ToString("u"), row, StringComparison.Ordinal);
    }

    private static ActionHistoryEntity HistoryRow(
        string area,
        string reference,
        string eventKind,
        string actorKind,
        string actorSubjectId,
        DateTimeOffset occurredAtUtc) =>
        new()
        {
            Id = Guid.NewGuid(),
            AggregateType = area,
            AggregateId = reference,
            EventKind = eventKind,
            ActorKind = actorKind,
            ActorSubjectId = actorSubjectId,
            ActorRolesJson = "[]",
            OccurredAtUtc = occurredAtUtc,
            Outcome = "Succeeded",
            CorrelationId = reference
        };

    private static string ActionLogRow(string html, string content)
    {
        var match = Regex.Match(
            html,
            $"<tr>(?:(?!</tr>).)*{Regex.Escape(content)}(?:(?!</tr>).)*</tr>",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Singleline);
        Assert.True(match.Success, $"The action-log row containing '{content}' must render.");
        return match.Value;
    }

    [Fact]
    public async Task ActionLogsPagesACombinedSqlResultSet()
    {
        const string actor = "combined-page-actor";
        var now = DateTimeOffset.UtcNow;
        using var factory = new IntakeWebApplicationFactory();
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var contextFactory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>();
            await using var context = await contextFactory.CreateDbContextAsync();
            for (var index = 0; index < 51; index++)
            {
                var occurredAt = now.AddMinutes(-index);
                context.ActionHistory.Add(new ActionHistoryEntity
                {
                    Id = Guid.NewGuid(),
                    AggregateType = "Case",
                    AggregateId = $"combined-action-{index:000}",
                    EventKind = "case_saved",
                    ActorKind = "Staff",
                    ActorSubjectId = actor,
                    ActorRolesJson = "[]",
                    OccurredAtUtc = occurredAt,
                    Outcome = "Succeeded",
                    CorrelationId = $"combined-action-{index:000}"
                });
                context.SecurityEvents.Add(new SecurityEventEntity
                {
                    Id = Guid.NewGuid(),
                    Type = $"SignInFailed{index:000}",
                    SubjectId = actor,
                    OccurredAtUtc = occurredAt.AddSeconds(-30),
                    Outcome = "Denied",
                    CorrelationId = $"combined-security-{index:000}",
                    ReasonCode = "invalid_credentials"
                });
            }
            await context.SaveChangesAsync();
        }

        using var client = IntakeWebDriver.CreateClient(factory);
        var from = Uri.EscapeDataString(now.AddDays(-1).ToString("O"));
        var to = Uri.EscapeDataString(now.AddDays(1).ToString("O"));
        var page = await client.GetStringAsync(
            $"/Administration/Logs?From={from}&To={to}&Actor={actor}&page=3");

        Assert.Contains("combined-action-050", page, StringComparison.Ordinal);
        Assert.Contains(OperatorLabels.ActionLogAction("SignInFailed050"), page, StringComparison.Ordinal);
        Assert.DoesNotContain("page=4", page, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task ActionLogDefaultPagerKeepsItsInitialTimeWindow()
    {
        const string actor = "default-window-actor";
        using var factory = new IntakeWebApplicationFactory();
        var now = factory.Services.GetRequiredService<TimeProvider>().GetUtcNow();
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var contextFactory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>();
            await using var context = await contextFactory.CreateDbContextAsync();
            context.ActionHistory.AddRange(Enumerable.Range(0, 101).Select(index => new ActionHistoryEntity
            {
                Id = Guid.NewGuid(),
                AggregateType = "Case",
                AggregateId = $"default-window-{index:000}",
                EventKind = "case_saved",
                ActorKind = "Staff",
                ActorSubjectId = actor,
                ActorRolesJson = "[]",
                OccurredAtUtc = now.AddMinutes(-index - 1),
                Outcome = "Succeeded",
                CorrelationId = $"default-window-{index:000}"
            }));
            await context.SaveChangesAsync();
        }

        using var client = IntakeWebDriver.CreateClient(factory);
        var first = await client.GetStringAsync($"/Administration/Logs?Actor={actor}");
        var next = Regex.Match(first, "href=\"([^\"]*page=2[^\"]*)\"").Groups[1].Value
            .Replace("&amp;", "&", StringComparison.Ordinal);
        Assert.NotEmpty(next);
        Assert.Matches("(?:[?&]From=)[^&\"]+", next);
        Assert.Matches("(?:[?&]To=)[^&\"]+", next);
        Assert.Contains("default-window-000", first, StringComparison.Ordinal);
        Assert.DoesNotContain("default-window-050", first, StringComparison.Ordinal);

        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var contextFactory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>();
            await using var context = await contextFactory.CreateDbContextAsync();
            context.ActionHistory.Add(new ActionHistoryEntity
            {
                Id = Guid.NewGuid(),
                AggregateType = "Case",
                AggregateId = "default-window-newer",
                EventKind = "case_saved",
                ActorKind = "Staff",
                ActorSubjectId = actor,
                ActorRolesJson = "[]",
                OccurredAtUtc = now.AddMinutes(1),
                Outcome = "Succeeded",
                CorrelationId = "default-window-newer"
            });
            await context.SaveChangesAsync();
        }

        var second = await client.GetStringAsync(next);
        Assert.Contains("default-window-050", second, StringComparison.Ordinal);
        Assert.DoesNotContain("default-window-000", second, StringComparison.Ordinal);
        Assert.DoesNotContain("default-window-newer", second, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ReportsRendersReportsByPrincipalCountsAndTheMatchingCsvForThePeriod()
    {
        var from = new DateTimeOffset(2032, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var to = from.AddDays(31);
        var generatedAt = from.AddDays(2);
        var sentAt = from.AddDays(3);
        var resentAt = from.AddDays(4);
        using var factory = new IntakeWebApplicationFactory();
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var principal = await SeededPrincipals.QdosAsync(scope.ServiceProvider);
            var contextFactory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>();
            await using var context = await contextFactory.CreateDbContextAsync();
            var receiptId = Guid.NewGuid();
            var caseId = Guid.NewGuid();
            var generationId = Guid.NewGuid();
            var documentId = Guid.NewGuid();
            var versionId = Guid.NewGuid();
            var sha256 = new string('a', 64);
            context.AddRange(
                new IntakeReceiptEntity
                {
                    Id = receiptId,
                    SourceFileName = "origin.pdf",
                    MediaType = "application/pdf",
                    SourceLength = 1,
                    SourceHash = new string('1', 64),
                    SourceChannel = "manual_upload",
                    ExternalReceiptToken = $"origin:{receiptId:N}",
                    ReceivedAtUtc = from,
                    ProcessedAtUtc = from,
                    SourceReaderKey = "test",
                    SourceReaderVersion = "1",
                    Version = 0,
                    Decision = "case_created",
                    DecisionReason = "test",
                    EvidenceJson = "[]",
                    FieldsJson = "[]",
                    OcrCandidatesJson = "[]"
                },
                new CaseEntity
                {
                    Id = caseId,
                    PrincipalId = principal.Id,
                    SequenceLineageId = principal.SequenceLineageId,
                    Year = 2032,
                    Sequence = 1,
                    Reference = "QDOS32001",
                    Type = "inspection",
                    InitialState = "Review",
                    CustodyState = "Confirmed",
                    OriginIntakeReceiptId = receiptId,
                    CreatedAtUtc = from,
                    Version = 1,
                    ConcurrencyToken = Guid.NewGuid()
                },
                new CaseReportGenerationEntity
                {
                    Id = generationId,
                    CaseId = caseId,
                    WorkId = caseId,
                    CaseVersion = 1,
                    SnapshotHash = new string('b', 64),
                    SnapshotJson = "{\"agreedFee\":150.00}",
                    TemplateVersion = "test",
                    RendererVersion = "test",
                    State = "ready",
                    GeneratedAtUtc = generatedAt,
                    Version = 1
                },
                new CaseDocumentEntity
                {
                    Id = documentId,
                    CaseId = caseId,
                    Ordinal = 1,
                    SourceOccurrenceIdentity = "report-output"
                },
                new DocumentVersionEntity
                {
                    Id = versionId,
                    DocumentId = documentId,
                    Version = 1,
                    FileName = "report.pdf",
                    MediaType = "application/pdf",
                    ContentLength = 1,
                    Sha256 = sha256,
                    CustodyStatus = DocumentCustodyStatus.Confirmed,
                    CreatedAtUtc = generatedAt,
                    CreatedBy = "test",
                    IsCurrent = true
                },
                new GeneratedCaseArtifactEntity
                {
                    Id = Guid.NewGuid(),
                    GenerationId = generationId,
                    VersionId = versionId,
                    Kind = "AssessmentReport",
                    Sha256 = sha256,
                    State = "Confirmed",
                    OperationKey = $"artifact:{Guid.NewGuid():N}"
                },
                ReportSend(generationId, sentAt),
                // The same report again: a re-send.
                ReportSend(generationId, resentAt));
            await context.SaveChangesAsync();
        }

        using var client = IntakeWebDriver.CreateClient(factory);
        var fromParam = Uri.EscapeDataString(from.ToString("yyyy-MM-ddTHH:mm", System.Globalization.CultureInfo.InvariantCulture));
        var toParam = Uri.EscapeDataString(to.ToString("yyyy-MM-ddTHH:mm", System.Globalization.CultureInfo.InvariantCulture));

        var html = await client.GetStringAsync($"/Administration/Reports?tab=principals&from={fromParam}&to={toParam}");

        Assert.Contains("Reports by Principal", html, StringComparison.Ordinal);
        Assert.Contains("QDOS", html, StringComparison.Ordinal);
        Assert.Contains(">Re-sends</a>", html, StringComparison.Ordinal);
        Assert.DoesNotContain("Report types", html, StringComparison.Ordinal);
        Assert.DoesNotContain("generated artifact", html, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("pending or failed", html, StringComparison.OrdinalIgnoreCase);

        using var csvResponse = await client.GetAsync(
            $"/Administration/Reports?handler=PrincipalCsv&from={fromParam}&to={toParam}");
        csvResponse.EnsureSuccessStatusCode();
        Assert.StartsWith("text/csv", csvResponse.Content.Headers.ContentType?.MediaType, StringComparison.Ordinal);
        var csv = await csvResponse.Content.ReadAsStringAsync();
        Assert.Contains(
            "Principal,Reports sent,Reports sent · Inspection,Reports sent · Audit,"
            + "Re-sends,Re-sends · Inspection,Re-sends · Audit,"
            + "Agreed fees,Agreed fees · Inspection,Agreed fees · Audit\r\n",
            csv,
            StringComparison.Ordinal);
        // The report counts once, at its first send; the second send is a
        // re-send, and the fee frozen in the report counts once. An Inspection
        // Case's report, re-send and fee are all Inspection.
        Assert.Contains("QDOS,1,1,0,1,1,0,150.00,150.00,0.00\r\n", csv, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ReportsRendersTurnaroundHoldingAgeAndTheMatchingCsvForThePeriod()
    {
        var from = new DateTimeOffset(2032, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var to = from.AddDays(31);
        var generatedAt = from.AddDays(2);
        var sentAt = from.AddDays(4);
        var heldAt = from.AddDays(5);
        var resentAt = from.AddDays(6);
        using var factory = new IntakeWebApplicationFactory();
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var principal = await SeededPrincipals.QdosAsync(scope.ServiceProvider);
            var contextFactory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>();
            await using var context = await contextFactory.CreateDbContextAsync();
            var receiptId = Guid.NewGuid();
            var caseId = Guid.NewGuid();
            var generationId = Guid.NewGuid();
            var documentId = Guid.NewGuid();
            var versionId = Guid.NewGuid();
            var sha256 = new string('a', 64);
            context.AddRange(
                new IntakeReceiptEntity
                {
                    Id = receiptId,
                    SourceFileName = "origin.pdf",
                    MediaType = "application/pdf",
                    SourceLength = 1,
                    SourceHash = new string('1', 64),
                    SourceChannel = "manual_upload",
                    ExternalReceiptToken = $"origin:{receiptId:N}",
                    ReceivedAtUtc = from,
                    ProcessedAtUtc = from,
                    SourceReaderKey = "test",
                    SourceReaderVersion = "1",
                    Version = 0,
                    Decision = "case_created",
                    DecisionReason = "test",
                    EvidenceJson = "[]",
                    FieldsJson = "[]",
                    OcrCandidatesJson = "[]"
                },
                new CaseEntity
                {
                    Id = caseId,
                    PrincipalId = principal.Id,
                    SequenceLineageId = principal.SequenceLineageId,
                    Year = 2032,
                    Sequence = 2,
                    Reference = "QDOS32002",
                    Type = "inspection",
                    InitialState = "Review",
                    CustodyState = "Confirmed",
                    OriginIntakeReceiptId = receiptId,
                    CreatedAtUtc = from,
                    Version = 1,
                    ConcurrencyToken = Guid.NewGuid()
                },
                new CaseWorkflowEntity
                {
                    CaseId = caseId,
                    State = "Held",
                    PreHoldState = "Review",
                    Version = 1,
                    ConcurrencyToken = Guid.NewGuid()
                },
                new CaseWorkflowEventEntity
                {
                    Id = Guid.NewGuid(),
                    CaseId = caseId,
                    EventType = "case_held",
                    OperationKey = "hold:mi03-test",
                    RequestHash = new string('c', 64),
                    ActorKind = "Staff",
                    ActorSubjectId = Guid.NewGuid().ToString("D"),
                    ActorRolesJson = "[]",
                    Reason = "Waiting for evidence",
                    OccurredAtUtc = heldAt,
                    BeforeVersion = 0,
                    AfterVersion = 1
                },
                new CaseReportGenerationEntity
                {
                    Id = generationId,
                    CaseId = caseId,
                    WorkId = caseId,
                    CaseVersion = 1,
                    SnapshotHash = new string('b', 64),
                    SnapshotJson = "{\"agreedFee\":0.00}",
                    TemplateVersion = "test",
                    RendererVersion = "test",
                    State = "ready",
                    GeneratedAtUtc = generatedAt,
                    Version = 2
                },
                new CaseDocumentEntity
                {
                    Id = documentId,
                    CaseId = caseId,
                    Ordinal = 1,
                    SourceOccurrenceIdentity = "report-output"
                },
                new DocumentVersionEntity
                {
                    Id = versionId,
                    DocumentId = documentId,
                    Version = 1,
                    FileName = "report.pdf",
                    MediaType = "application/pdf",
                    ContentLength = 1,
                    Sha256 = sha256,
                    CustodyStatus = DocumentCustodyStatus.Confirmed,
                    CreatedAtUtc = generatedAt,
                    CreatedBy = "test",
                    IsCurrent = true
                },
                new GeneratedCaseArtifactEntity
                {
                    Id = Guid.NewGuid(),
                    GenerationId = generationId,
                    VersionId = versionId,
                    Kind = "AssessmentReport",
                    Sha256 = sha256,
                    State = "Confirmed",
                    OperationKey = $"artifact:{Guid.NewGuid():N}"
                },
                ReportSend(generationId, sentAt),
                // A re-send, which does not move the time to send.
                ReportSend(generationId, resentAt));
            await context.SaveChangesAsync();
        }

        using var client = IntakeWebDriver.CreateClient(factory);
        var fromParam = Uri.EscapeDataString(from.ToString("yyyy-MM-ddTHH:mm", System.Globalization.CultureInfo.InvariantCulture));
        var toParam = Uri.EscapeDataString(to.ToString("yyyy-MM-ddTHH:mm", System.Globalization.CultureInfo.InvariantCulture));

        var html = await client.GetStringAsync($"/Administration/Reports?tab=principals&from={fromParam}&to={toParam}");

        Assert.Contains("Turnaround", html, StringComparison.Ordinal);
        Assert.Contains("QDOS", html, StringComparison.Ordinal);
        // Held is now, so it is on the Queues tab.
        var queuesTab = await client.GetStringAsync($"/Administration/Reports?tab=queues&from={fromParam}&to={toParam}");
        Assert.Contains(OperatorLabels.OfficeTime(heldAt), queuesTab, StringComparison.Ordinal);
        // The time to the report's first send.
        Assert.Contains("4 days", html, StringComparison.Ordinal);
        Assert.DoesNotContain("missing origin", html, StringComparison.OrdinalIgnoreCase);

        using var csvResponse = await client.GetAsync(
            $"/Administration/Reports?handler=TurnaroundCsv&from={fromParam}&to={toParam}");
        csvResponse.EnsureSuccessStatusCode();
        Assert.StartsWith("text/csv", csvResponse.Content.Headers.ContentType?.MediaType, StringComparison.Ordinal);
        var csv = await csvResponse.Content.ReadAsStringAsync();
        Assert.Contains("Principal,Time to send\r\n", csv, StringComparison.Ordinal);
        // The first send was four days after receipt; counting the re-send too would make it five.
        Assert.Contains("QDOS,4 days\r\n", csv, StringComparison.Ordinal);

        // Held is now, so it is Queues' (item E), with the same holding age.
        using var queuesResponse = await client.GetAsync(
            $"/Administration/Reports?handler=QueuesCsv&from={fromParam}&to={toParam}");
        queuesResponse.EnsureSuccessStatusCode();
        var queues = await queuesResponse.Content.ReadAsStringAsync();
        Assert.Contains("Principal,Currently held,Oldest held since,Triages,Oldest Triage since", queues, StringComparison.Ordinal);
        Assert.Contains(
            $"QDOS,1,{Pegasus.Core.LondonCalendar.TimeAt(heldAt).ToString("yyyy-MM-dd HH:mm", System.Globalization.CultureInfo.InvariantCulture)},0,",
            queues,
            StringComparison.Ordinal);
    }

    /// <summary>An observed Case report e-mail that carried one report generation.</summary>
    private static StaffMailSendOperationEntity ReportSend(Guid generationId, DateTimeOffset sentAt) => new()
    {
        Id = Guid.NewGuid(),
        ActorSubjectId = Guid.NewGuid().ToString("D"),
        MailboxId = Guid.NewGuid(),
        MailboxGeneration = 1,
        OperationKey = $"send:{Guid.NewGuid():N}",
        PayloadHash = new string('2', 64),
        Purpose = StaffMailPurpose.CaseReport,
        ContextId = generationId,
        ContextVersion = 1,
        ComposeMode = StaffMailComposeMode.New,
        RecipientsJson = "[]",
        Subject = "report",
        Body = "report",
        AttachmentsJson = "[]",
        State = StaffMailState.Sent,
        CorrelationMarker = "test",
        CreatedAtUtc = sentAt,
        RequestedAtUtc = sentAt,
        ObservedSentAtUtc = sentAt,
        Version = 1,
        ConcurrencyToken = Guid.NewGuid()
    };

    private static string FormValue(string html, string name)
    {
        var tag = Regex.Match(
            html,
            $"<input[^>]*name=\"{Regex.Escape(name)}\"[^>]*>",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        Assert.True(tag.Success, $"The form must render '{name}'.");
        return InputValueOrEmpty(tag.Value, name);
    }

    private static string InputValueOrEmpty(string html, string name)
    {
        var tag = Regex.Match(
            html,
            $"<input[^>]*name=\"{Regex.Escape(name)}\"[^>]*>",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        Assert.True(tag.Success, $"The form must render '{name}'.");
        var value = Regex.Match(
            tag.Value,
            "value=\"(?<value>[^\"]*)\"",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        return value.Success ? System.Net.WebUtility.HtmlDecode(value.Groups["value"].Value) : string.Empty;
    }
}
