using System.Net;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Pegasus.Core.Identity;
using Pegasus.Core.Intake;
using Pegasus.Infrastructure.Persistence;
using Pegasus.Web.Presentation;

namespace Pegasus.IntegrationTests;

/// <summary>
/// The administration surface is where a mailbox address is turned into an approved
/// mailbox, so it is where the fail-closed, immutability, and no-internal-identifier
/// rules must be visible to a person rather than only to a unit test (MAIL-002).
/// </summary>
[Trait("Category", "SqlServer")]
public sealed partial class ApprovedMailboxAdministrationWebTests
{
    private const string NewAddress = "estate@collisionengineers.co.uk";

    [Fact]
    public async Task NonAdministratorCannotOpenMailSettings()
    {
        using var factory = new IntakeWebApplicationFactory(useIntegrationTestAuthentication: true);
        using var client = IntakeWebDriver.CreateClient(factory);
        client.DefaultRequestHeaders.Add("X-Test-Roles", "User");

        using var response = await client.GetAsync("/Administration/Mailboxes");

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [Fact]
    public async Task NonAdministratorCannotPostMailSettingsHandlers()
    {
        using var factory = new IntakeWebApplicationFactory(useIntegrationTestAuthentication: true);
        using var client = IntakeWebDriver.CreateClient(factory);
        client.DefaultRequestHeaders.Add("X-Test-Roles", "User");

        using var response = await client.PostAsync(
            "/Administration/Mailboxes?handler=Update",
            new FormUrlEncodedContent(new Dictionary<string, string>()));

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [Fact]
    public async Task AdministratorSeesTheAdminLayoutTableAndApplicableHandlers()
    {
        using var factory = new IntakeWebApplicationFactory();
        using var client = IntakeWebDriver.CreateClient(factory);

        var page = await GetPageAsync(client);

        Assert.Contains("class=\"admin-layout\"", page, StringComparison.Ordinal);
        Assert.Contains("<h1>Mail settings</h1>", page, StringComparison.Ordinal);
        Assert.Contains("aria-current=\"page\"", page, StringComparison.Ordinal);
        Assert.Contains("<caption class=\"sr-only\">Approved mailboxes</caption>", page, StringComparison.Ordinal);
        Assert.Contains("<th scope=\"col\">Mailbox</th>", page, StringComparison.Ordinal);
        Assert.Contains("<th scope=\"col\">Used for</th>", page, StringComparison.Ordinal);
        Assert.Contains("<th scope=\"col\">Last checked</th>", page, StringComparison.Ordinal);
        Assert.Contains("<th scope=\"col\">State</th>", page, StringComparison.Ordinal);
        await using (var countScope = factory.Services.CreateAsyncScope())
        {
            var countFactory = countScope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>();
            await using var countContext = await countFactory.CreateDbContextAsync();
            var mailboxCount = await countContext.ApprovedMailboxes.CountAsync();
            Assert.Contains(
                $"<p class=\"panel-title-meta\">{OperatorLabels.MailSettings.MailboxCount(mailboxCount)}</p>",
                page,
                StringComparison.Ordinal);
        }

        Assert.Contains("?mailboxId=", page, StringComparison.Ordinal);
        Assert.Contains("data-dialog=\"new-mailbox-dialog\"", page, StringComparison.Ordinal);
        Assert.DoesNotContain("default-sender", page, StringComparison.Ordinal);
        Assert.DoesNotContain("https://github.com/", page, StringComparison.Ordinal);
        Assert.Contains("<legend>Used for</legend>", page, StringComparison.Ordinal);
        Assert.Contains("value=\"Incoming\"", page, StringComparison.Ordinal);
        Assert.Contains("value=\"Outgoing\"", page, StringComparison.Ordinal);
        Assert.DoesNotContain("size limit", page, StringComparison.OrdinalIgnoreCase);

        var mailboxId = TestMailboxId.From("instructions").ToString("D");
        var editing = await OpenMailboxEditAsync(client, mailboxId, MailboxVersion(page, mailboxId), page);
        Assert.Contains("Mailbox settings", editing, StringComparison.Ordinal);
        Assert.DoesNotContain("HeartbeatMailboxEdit", editing, StringComparison.Ordinal);
        Assert.DoesNotContain("LeaseToken", editing, StringComparison.Ordinal);
        Assert.Contains("?handler=Update", editing, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AddingAnAddressResolvesItsIdentityWithoutExposingItOnThePage()
    {
        var resolution = new ApprovedMailboxIdentityResolution(
            "resolved-mailbox-id",
            "resolved-inbox-id",
            "resolved-sent-id");
        using var factory = new IntakeWebApplicationFactory(
            "Development",
            true,
            approvedMailboxIdentityResolver: new StubResolver(resolution));
        using var client = IntakeWebDriver.CreateClient(factory);

        var page = await GetPageAsync(client);
        var response = await PostAsync(client, new()
        {
            ["MailboxForm.MailboxId"] = NewMailboxId(page),
            ["MailboxForm.ExpectedVersion"] = "0",
            ["MailboxForm.OperationKey"] = OperationKey(page),
            ["MailboxForm.Address"] = NewAddress,
            ["MailboxForm.SelectedRouteScopes"] = "Incoming",
            ["MailboxForm.SelectedState"] = "Approved",
            ["__RequestVerificationToken"] = AntiforgeryToken(page)
        });

        Assert.Equal(HttpStatusCode.Found, response.StatusCode);
        var reloaded = await GetPageAsync(client);
        Assert.Contains(NewAddress, reloaded, StringComparison.Ordinal);
        // The resolved identity is bound in the database and never rendered.
        Assert.DoesNotContain("resolved-mailbox-id", reloaded, StringComparison.Ordinal);
        Assert.DoesNotContain("resolved-inbox-id", reloaded, StringComparison.Ordinal);
        Assert.DoesNotContain("resolved-sent-id", reloaded, StringComparison.Ordinal);
        // Discovery and the read-access check both passed, so this mailbox really
        // is waiting for its first poll — unlike the seeded row beside it, which
        // has neither and says so.
        Assert.Contains(OperatorLabels.MailSettings.NotYetPolled, reloaded, StringComparison.Ordinal);
        Assert.Contains(OperatorLabels.MailSettings.NotActivated, reloaded, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AnAddressThatCannotBeResolvedIsRefusedWithoutCreatingARow()
    {
        using var factory = new IntakeWebApplicationFactory(
            "Development",
            true,
            approvedMailboxIdentityResolver: new StubResolver(resolution: null));
        using var client = IntakeWebDriver.CreateClient(factory);

        var page = await GetPageAsync(client);
        var response = await PostAsync(client, new()
        {
            ["MailboxForm.MailboxId"] = NewMailboxId(page),
            ["MailboxForm.ExpectedVersion"] = "0",
            ["MailboxForm.OperationKey"] = OperationKey(page),
            ["MailboxForm.Address"] = NewAddress,
            ["MailboxForm.SelectedRouteScopes"] = "Incoming",
            ["MailboxForm.SelectedState"] = "Approved",
            ["__RequestVerificationToken"] = AntiforgeryToken(page)
        });

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var html = await response.Content.ReadAsStringAsync();
        Assert.Contains("The address could not be found in the mail system.", html, StringComparison.Ordinal);
        Assert.Equal(1, ErrorSummaryCount(html));
        Assert.Null(await StoredMailboxAsync(factory, NewAddress));
    }

    [Fact]
    public async Task ReadAccessIsCheckedBeforeApprovalAndFailureDoesNotEnableTheMailbox()
    {
        var resolver = new AccessResolver(new("resolved-mailbox-id", "resolved-inbox-id", "resolved-sent-id"), canRead: false);
        using var factory = new IntakeWebApplicationFactory(
            "Development", true, approvedMailboxIdentityResolver: resolver);
        using var client = IntakeWebDriver.CreateClient(factory);
        var page = await GetPageAsync(client);

        var response = await PostAsync(client, new()
        {
            ["MailboxForm.MailboxId"] = NewMailboxId(page),
            ["MailboxForm.ExpectedVersion"] = "0",
            ["MailboxForm.OperationKey"] = OperationKey(page),
            ["MailboxForm.Address"] = NewAddress,
            ["MailboxForm.SelectedRouteScopes"] = "Incoming",
            ["MailboxForm.SelectedState"] = "Approved",
            ["__RequestVerificationToken"] = AntiforgeryToken(page)
        });

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(1, resolver.AccessChecks);
        Assert.Contains("could not verify read access", await response.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        Assert.Null(await StoredMailboxAsync(factory, NewAddress));
    }

    /// <summary>
    /// A Disabled row saves before the tenant grant: the address and read-access
    /// checks run only when the saved state is Approved.
    /// </summary>
    [Fact]
    public async Task ANewDisabledMailboxSavesWithoutResolvingItsAddress()
    {
        using var factory = new IntakeWebApplicationFactory(
            "Development", true, approvedMailboxIdentityResolver: new StubResolver(resolution: null));
        using var client = IntakeWebDriver.CreateClient(factory);

        var mailboxId = await AddDisabledMailboxAsync(client);

        var stored = await StoredMailboxAsync(factory, NewAddress);
        Assert.NotNull(stored);
        Assert.Equal(ApprovedMailboxState.Disabled.ToString(), stored.State);
        Assert.Null(stored.MailboxIdentity);
        Assert.Null(stored.ActivatedAtUtc);
        Assert.Equal(0, stored.MailboxGeneration);
        var page = await GetPageAsync(client);
        var editing = BetweenTagsWhitespaceRegex().Replace(
            await OpenMailboxEditAsync(client, mailboxId, 1, page),
            "><");
        Assert.Contains(
            $"<dt>{OperatorLabels.MailSettings.Activation}</dt><dd>{OperatorLabels.MailSettings.NotActivated}</dd>",
            editing,
            StringComparison.Ordinal);
    }

    [Fact]
    public async Task ANewDisabledMailboxSavesWithoutCheckingReadAccess()
    {
        var resolver = new AccessResolver(
            new("resolved-mailbox-id", "resolved-inbox-id", "resolved-sent-id"),
            canRead: false);
        using var factory = new IntakeWebApplicationFactory(
            "Development", true, approvedMailboxIdentityResolver: resolver);
        using var client = IntakeWebDriver.CreateClient(factory);

        await AddDisabledMailboxAsync(client);

        Assert.Equal(0, resolver.Resolutions);
        Assert.Equal(0, resolver.AccessChecks);
        var stored = await StoredMailboxAsync(factory, NewAddress);
        Assert.NotNull(stored);
        Assert.Equal(ApprovedMailboxState.Disabled.ToString(), stored.State);
        Assert.Null(stored.MailboxIdentity);
        Assert.Null(stored.ActivatedAtUtc);
    }

    [Fact]
    public async Task DisabledMailboxCanChangeCoordinatesThenReenableWithANewGeneration()
    {
        var replacementAddress = "replacement@collisionengineers.co.uk";
        var resolver = new SequencedResolver(
            new("first-mailbox-id", "first-inbox-id", "first-sent-id"),
            new("replacement-mailbox-id", "replacement-inbox-id", "replacement-sent-id"));
        using var factory = new IntakeWebApplicationFactory(
            "Development", true, approvedMailboxIdentityResolver: resolver);
        using var client = IntakeWebDriver.CreateClient(factory);

        var page = await GetPageAsync(client);
        var mailboxId = NewMailboxId(page);
        var created = await PostAsync(client, new()
        {
            ["MailboxForm.MailboxId"] = mailboxId,
            ["MailboxForm.ExpectedVersion"] = "0",
            ["MailboxForm.OperationKey"] = OperationKey(page),
            ["MailboxForm.Address"] = NewAddress,
            ["MailboxForm.SelectedRouteScopes"] = "Incoming",
            ["MailboxForm.SelectedState"] = "Approved",
            ["__RequestVerificationToken"] = AntiforgeryToken(page)
        });
        Assert.Equal(HttpStatusCode.Found, created.StatusCode);

        var approved = await GetPageAsync(client);
        var approvedEdit = await OpenMailboxEditAsync(client, mailboxId, 1, approved);
        var disabled = await PostAsync(client, new()
        {
            ["MailboxForm.MailboxId"] = mailboxId,
            ["MailboxForm.ExpectedVersion"] = "1",
            ["MailboxForm.OperationKey"] = Guid.NewGuid().ToString("N"),
            ["MailboxForm.Address"] = NewAddress,
            ["MailboxForm.SelectedRouteScopes"] = "Incoming",
            ["MailboxForm.SelectedState"] = "Disabled",
            ["__RequestVerificationToken"] = AntiforgeryToken(approvedEdit)
        });
        Assert.Equal(HttpStatusCode.Found, disabled.StatusCode);

        var disabledPage = await GetPageAsync(client);
        var disabledEdit = await OpenMailboxEditAsync(client, mailboxId, 2, disabledPage);
        var replaced = await PostAsync(client, new()
        {
            ["MailboxForm.MailboxId"] = mailboxId,
            ["MailboxForm.ExpectedVersion"] = "2",
            ["MailboxForm.OperationKey"] = Guid.NewGuid().ToString("N"),
            ["MailboxForm.Address"] = replacementAddress,
            ["MailboxForm.SelectedRouteScopes"] = "Incoming",
            ["MailboxForm.SelectedState"] = "Disabled",
            ["__RequestVerificationToken"] = AntiforgeryToken(disabledEdit)
        });
        Assert.Equal(HttpStatusCode.Found, replaced.StatusCode);
        // Saved Disabled, the new address is not checked, and the old address's
        // identities do not follow it.
        Assert.Equal(1, resolver.Resolutions);
        var awaitingCheck = await StoredMailboxAsync(factory, replacementAddress);
        Assert.NotNull(awaitingCheck);
        Assert.Null(awaitingCheck.MailboxIdentity);
        Assert.Null(awaitingCheck.InboxFolderIdentity);
        Assert.Null(awaitingCheck.SentFolderIdentity);

        var replacement = await GetPageAsync(client);
        var replacementEdit = await OpenMailboxEditAsync(client, mailboxId, 3, replacement);
        var reenabled = await PostAsync(client, new()
        {
            ["MailboxForm.MailboxId"] = mailboxId,
            ["MailboxForm.ExpectedVersion"] = "3",
            ["MailboxForm.OperationKey"] = Guid.NewGuid().ToString("N"),
            ["MailboxForm.Address"] = replacementAddress,
            ["MailboxForm.SelectedRouteScopes"] = "Incoming",
            ["MailboxForm.SelectedState"] = "Approved",
            ["__RequestVerificationToken"] = AntiforgeryToken(replacementEdit)
        });
        Assert.Equal(HttpStatusCode.Found, reenabled.StatusCode);

        var stored = await StoredMailboxAsync(factory, replacementAddress);
        Assert.NotNull(stored);
        Assert.Equal(Guid.Parse(mailboxId), stored.Id);
        Assert.Equal("replacement-mailbox-id", stored.MailboxIdentity);
        Assert.Equal(3, stored.MailboxGeneration);
        Assert.Equal(ApprovedMailboxState.Approved.ToString(), stored.State);
        Assert.Equal(2, resolver.Resolutions);
    }

    [Fact]
    public async Task ApprovedMailboxCanBeDisabledThenReactivatedWithItsStoredIdentity()
    {
        var resolution = new ApprovedMailboxIdentityResolution(
            "resolved-mailbox-id", "resolved-inbox-id", "resolved-sent-id");
        var resolver = new AccessResolver(resolution,
            canRead: true);
        var timeProvider = new MutableTimeProvider(
            new(2031, 5, 6, 10, 30, 0, TimeSpan.Zero));
        using var factory = new IntakeWebApplicationFactory(
            "Development", true, timeProvider: timeProvider,
            approvedMailboxIdentityResolver: resolver);
        using var client = IntakeWebDriver.CreateClient(factory);

        var page = await GetPageAsync(client);
        var mailboxId = NewMailboxId(page);
        var created = await PostAsync(client, new()
        {
            ["MailboxForm.MailboxId"] = mailboxId,
            ["MailboxForm.ExpectedVersion"] = "0",
            ["MailboxForm.OperationKey"] = OperationKey(page),
            ["MailboxForm.Address"] = NewAddress,
            ["MailboxForm.SelectedRouteScopes"] = "Incoming",
            ["MailboxForm.SelectedState"] = "Approved",
            ["__RequestVerificationToken"] = AntiforgeryToken(page)
        });
        Assert.Equal(HttpStatusCode.Found, created.StatusCode);

        DateTimeOffset originalActivation;
        await using (var initialScope = factory.Services.CreateAsyncScope())
        {
            var initialContextFactory = initialScope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>();
            await using var initialContext = await initialContextFactory.CreateDbContextAsync();
            originalActivation = (await initialContext.ApprovedMailboxes.SingleAsync(item =>
                item.Id == Guid.Parse(mailboxId))).ActivatedAtUtc!.Value;
        }

        var approved = await GetPageAsync(client);
        var approvedEditing = await OpenMailboxEditAsync(client, mailboxId, 1, approved);
        var disabled = await PostAsync(client, new()
        {
            ["MailboxForm.MailboxId"] = mailboxId,
            ["MailboxForm.ExpectedVersion"] = "1",
            ["MailboxForm.OperationKey"] = Guid.NewGuid().ToString("N"),
            ["MailboxForm.Address"] = NewAddress,
            ["MailboxForm.SelectedRouteScopes"] = "Incoming",
            ["MailboxForm.SelectedState"] = "Disabled",
            ["__RequestVerificationToken"] = AntiforgeryToken(approvedEditing)
        });
        Assert.Equal(HttpStatusCode.Found, disabled.StatusCode);

        var reactivationTime = originalActivation.AddHours(1);
        timeProvider.UtcNow = reactivationTime;
        var disabledPage = await GetPageAsync(client);
        var editing = await OpenMailboxEditAsync(client, mailboxId, 2, disabledPage);
        var reenabled = await PostAsync(client, new()
        {
            ["MailboxForm.MailboxId"] = mailboxId,
            ["MailboxForm.ExpectedVersion"] = "2",
            ["MailboxForm.OperationKey"] = Guid.NewGuid().ToString("N"),
            ["MailboxForm.Address"] = NewAddress.ToUpperInvariant(),
            ["MailboxForm.SelectedRouteScopes"] = "Incoming",
            ["MailboxForm.SelectedState"] = "Approved",
            ["__RequestVerificationToken"] = AntiforgeryToken(editing)
        });
        Assert.Equal(HttpStatusCode.Found, reenabled.StatusCode);
        Assert.Equal(1, resolver.Resolutions);
        Assert.Equal(2, resolver.AccessChecks);
        Assert.NotNull(resolver.LastCheckedMailbox);
        Assert.Equal(resolution.MailboxIdentity, resolver.LastCheckedMailbox.MailboxIdentity);
        Assert.Equal(resolution.InboxFolderIdentity, resolver.LastCheckedMailbox.InboxFolderIdentity);
        Assert.Equal(resolution.SentFolderIdentity, resolver.LastCheckedMailbox.SentFolderIdentity);

        await using var scope = factory.Services.CreateAsyncScope();
        var contextFactory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>();
        await using var context = await contextFactory.CreateDbContextAsync();
        var stored = await context.ApprovedMailboxes.SingleAsync(item =>
            item.Id == Guid.Parse(mailboxId));
        Assert.Equal("resolved-mailbox-id", stored.MailboxIdentity);
        Assert.Equal("resolved-inbox-id", stored.InboxFolderIdentity);
        Assert.Equal("resolved-sent-id", stored.SentFolderIdentity);
        Assert.Equal(ApprovedMailboxState.Approved.ToString(), stored.State);
        Assert.Equal(3, stored.MailboxGeneration);
        Assert.Equal(reactivationTime, stored.ActivatedAtUtc);
        Assert.NotEqual(originalActivation, stored.ActivatedAtUtc);
    }

    [Fact]
    public async Task DisabledBoundMailboxReactivationFailsClosedWhenReadAccessIsDenied()
    {
        var resolver = new AccessResolver(
            new("resolved-mailbox-id", "resolved-inbox-id", "resolved-sent-id"),
            canRead: true);
        using var factory = new IntakeWebApplicationFactory(
            "Development", true, approvedMailboxIdentityResolver: resolver);
        using var client = IntakeWebDriver.CreateClient(factory);

        var page = await GetPageAsync(client);
        var mailboxId = NewMailboxId(page);
        var created = await PostAsync(client, new()
        {
            ["MailboxForm.MailboxId"] = mailboxId,
            ["MailboxForm.ExpectedVersion"] = "0",
            ["MailboxForm.OperationKey"] = OperationKey(page),
            ["MailboxForm.Address"] = NewAddress,
            ["MailboxForm.SelectedRouteScopes"] = "Incoming",
            ["MailboxForm.SelectedState"] = "Approved",
            ["__RequestVerificationToken"] = AntiforgeryToken(page)
        });
        Assert.Equal(HttpStatusCode.Found, created.StatusCode);

        var approved = await GetPageAsync(client);
        var approvedEditing = await OpenMailboxEditAsync(client, mailboxId, 1, approved);
        var disabling = await PostAsync(client, new()
        {
            ["MailboxForm.MailboxId"] = mailboxId,
            ["MailboxForm.ExpectedVersion"] = "1",
            ["MailboxForm.OperationKey"] = Guid.NewGuid().ToString("N"),
            ["MailboxForm.Address"] = NewAddress,
            ["MailboxForm.SelectedRouteScopes"] = "Incoming",
            ["MailboxForm.SelectedState"] = "Disabled",
            ["__RequestVerificationToken"] = AntiforgeryToken(approvedEditing)
        });
        Assert.Equal(HttpStatusCode.Found, disabling.StatusCode);

        resolver.CanRead = false;
        var disabled = await GetPageAsync(client);
        var editing = await OpenMailboxEditAsync(client, mailboxId, 2, disabled);
        var reenabled = await PostAsync(client, new()
        {
            ["MailboxForm.MailboxId"] = mailboxId,
            ["MailboxForm.ExpectedVersion"] = "2",
            ["MailboxForm.OperationKey"] = Guid.NewGuid().ToString("N"),
            ["MailboxForm.Address"] = NewAddress,
            ["MailboxForm.SelectedRouteScopes"] = "Incoming",
            ["MailboxForm.SelectedState"] = "Approved",
            ["__RequestVerificationToken"] = AntiforgeryToken(editing)
        });

        Assert.Equal(HttpStatusCode.OK, reenabled.StatusCode);
        Assert.Equal(1, resolver.Resolutions);
        Assert.Equal(2, resolver.AccessChecks);
        Assert.NotNull(resolver.LastCheckedMailbox);
        Assert.Equal("resolved-mailbox-id", resolver.LastCheckedMailbox.MailboxIdentity);
        Assert.Equal("resolved-inbox-id", resolver.LastCheckedMailbox.InboxFolderIdentity);
        Assert.Equal("resolved-sent-id", resolver.LastCheckedMailbox.SentFolderIdentity);
        Assert.Contains(
            "could not verify read access",
            await reenabled.Content.ReadAsStringAsync(),
            StringComparison.Ordinal);

        await using var scope = factory.Services.CreateAsyncScope();
        var contextFactory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>();
        await using var context = await contextFactory.CreateDbContextAsync();
        var stored = await context.ApprovedMailboxes.SingleAsync(item =>
            item.Id == Guid.Parse(mailboxId));
        Assert.Equal(ApprovedMailboxState.Disabled.ToString(), stored.State);
        // The refused re-enable left the row as the Disable saved it.
        Assert.Equal(2, stored.MailboxGeneration);
        Assert.Equal(2, stored.Version);
    }

    [Fact]
    public async Task RebindingAnEstablishedMailboxsAddressIsRefusedWithTheImmutabilityReason()
    {
        var resolution = new ApprovedMailboxIdentityResolution(
            "estate-mailbox-id",
            "estate-inbox-id",
            "estate-sent-id");
        using var factory = new IntakeWebApplicationFactory(
            "Development",
            true,
            approvedMailboxIdentityResolver: new StubResolver(resolution));
        using var client = IntakeWebDriver.CreateClient(factory);

        var page = await GetPageAsync(client);
        var mailboxId = NewMailboxId(page);
        var created = await PostAsync(client, new()
        {
            ["MailboxForm.MailboxId"] = mailboxId,
            ["MailboxForm.ExpectedVersion"] = "0",
            ["MailboxForm.OperationKey"] = OperationKey(page),
            ["MailboxForm.Address"] = NewAddress,
            ["MailboxForm.SelectedRouteScopes"] = "Incoming",
            ["MailboxForm.SelectedState"] = "Approved",
            ["__RequestVerificationToken"] = AntiforgeryToken(page)
        });
        Assert.Equal(HttpStatusCode.Found, created.StatusCode);

        var reloaded = await GetPageAsync(client);
        var editing = await OpenMailboxEditAsync(client, mailboxId, 1, reloaded);
        var response = await PostAsync(client, new()
        {
            ["MailboxForm.MailboxId"] = mailboxId,
            ["MailboxForm.ExpectedVersion"] = "1",
            ["MailboxForm.OperationKey"] = Guid.NewGuid().ToString("N"),
            ["MailboxForm.Address"] = "a-different-address@collisionengineers.co.uk",
            ["MailboxForm.SelectedRouteScopes"] = "Incoming",
            ["MailboxForm.SelectedState"] = "Approved",
            ["__RequestVerificationToken"] = AntiforgeryToken(editing)
        });

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var html = await response.Content.ReadAsStringAsync();
        Assert.Contains("cannot be changed once saved", html, StringComparison.Ordinal);
        Assert.Equal(1, ErrorSummaryCount(html));
        Assert.DoesNotContain(
            "a-different-address@collisionengineers.co.uk",
            await GetPageAsync(client),
            StringComparison.Ordinal);
    }

    [Fact]
    public async Task ThePageNeverShowsMailboxOrFolderIdentifiersOrDuplicatedRunbookNarration()
    {
        using var factory = new IntakeWebApplicationFactory();
        using var client = IntakeWebDriver.CreateClient(factory);

        var page = await GetPageAsync(client);

        // The Exchange-tenant-permission explanation and mailbox_access_denied
        // failure mode are operational documentation, owned by docs/runbook.md's
        // "Approved mailbox estate" section, not UI copy (design authority:
        // docs/design/README.md "Design principles", no lede/subtitle narration).
        Assert.DoesNotContain("does not grant Exchange access", page, StringComparison.Ordinal);
        Assert.DoesNotContain("mailbox_access_denied", page, StringComparison.Ordinal);
        // No internal identifier is ever asked for or shown, for any role
        // (docs/design/README.md "Enforced presentation rules", "No raw identifiers";
        // operator statement 2026-08-20).
        Assert.DoesNotContain("Mailbox identity", page, StringComparison.Ordinal);
        Assert.DoesNotContain("Inbox folder identity", page, StringComparison.Ordinal);
        Assert.DoesNotContain("Sent folder identity", page, StringComparison.Ordinal);
        Assert.DoesNotContain("name=\"MailboxIdentity\"", page, StringComparison.Ordinal);
        Assert.DoesNotContain("name=\"InboxFolderIdentity\"", page, StringComparison.Ordinal);
        Assert.DoesNotContain("name=\"SentFolderIdentity\"", page, StringComparison.Ordinal);
        Assert.DoesNotContain("Version</th>", page, StringComparison.Ordinal);
        // The per-mailbox polling column is present for the seeded mailbox and
        // reports the stored evidence: nothing has resolved this address, so no
        // poll is pending for it and none can be.
        Assert.Contains(OperatorLabels.MailSettings.NotActivated, page, StringComparison.Ordinal);
        Assert.DoesNotContain(OperatorLabels.MailSettings.NotYetPolled, page, StringComparison.Ordinal);
        // Per-mailbox access state is disclosed in Settings without a mutation.
        var mailboxId = TestMailboxId.From("instructions").ToString("D");
        var editing = await OpenMailboxEditAsync(client, mailboxId, MailboxVersion(page, mailboxId), page);
        var normalizedEditing = BetweenTagsWhitespaceRegex().Replace(editing, "><");
        Assert.Contains("<dt>Activation</dt><dd>Not activated</dd>", normalizedEditing, StringComparison.Ordinal);
        Assert.Contains("<dt>Subscription</dt><dd>None.</dd>", normalizedEditing, StringComparison.Ordinal);
    }

    /// <summary>A subscription past its expiry is never shown as Active.</summary>
    [Theory]
    [InlineData(ApprovedMailboxSubscriptionLifecycleState.Active, 1, null, "Active. Expires 02 Sep 2026 10:05.")]
    [InlineData(ApprovedMailboxSubscriptionLifecycleState.Active, 0, null, "Expired 02 Sep 2026 10:05.")]
    [InlineData(ApprovedMailboxSubscriptionLifecycleState.Active, -1, null, "Expired 02 Sep 2026 10:05.")]
    [InlineData(ApprovedMailboxSubscriptionLifecycleState.Missed, -1, "graph_subscription_renew_failed",
        "Missed. Expired 02 Sep 2026 10:05. Last failure: Graph subscription renew failed.")]
    [InlineData(ApprovedMailboxSubscriptionLifecycleState.Removed, -1, null, "Removed. Expired 02 Sep 2026 10:05.")]
    public void ASubscriptionPastItsExpiryReadsExpiredNotActive(
        ApprovedMailboxSubscriptionLifecycleState state,
        int minutesBeforeExpiry,
        string? failureCode,
        string expected)
    {
        var expiresAtUtc = new DateTimeOffset(2026, 9, 2, 9, 5, 0, TimeSpan.Zero);
        var subscription = new ApprovedMailboxSubscription(
            Guid.NewGuid(), "subscription-id", "users/mailbox-id/messages", expiresAtUtc, state,
            expiresAtUtc.AddDays(-5), failureCode, 1);

        // Positive is before the expiry, zero the expiry itself, negative after it.
        var nowUtc = expiresAtUtc.AddMinutes(-minutesBeforeExpiry);

        Assert.Equal(expected, OperatorLabels.MailSettings.SubscriptionStatus(subscription, nowUtc));
    }

    [Fact]
    public async Task ThePageShowsActivationAndSubscriptionHealthPerMailbox()
    {
        using var factory = new IntakeWebApplicationFactory();
        using var client = IntakeWebDriver.CreateClient(factory);
        var mailboxId = TestMailboxId.From("instructions");
        var activatedAtUtc = new DateTimeOffset(2026, 8, 27, 10, 20, 33, TimeSpan.Zero);
        var expiresAtUtc = new DateTimeOffset(2031, 9, 2, 9, 5, 0, TimeSpan.Zero);
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var contextFactory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>();
            await using (var context = await contextFactory.CreateDbContextAsync())
            {
                var mailbox = await context.ApprovedMailboxes.SingleAsync(item => item.Id == mailboxId);
                mailbox.ActivatedAtUtc = activatedAtUtc;
                var poll = await context.ApprovedInboxPollStates
                    .SingleOrDefaultAsync(item => item.ApprovedMailboxId == mailboxId);
                if (poll is null)
                {
                    poll = new()
                    {
                        ApprovedMailboxId = mailboxId,
                        MailboxAddress = mailbox.Address,
                        ScopeFingerprint = new string('0', 64),
                        ActivatedAtUtc = activatedAtUtc,
                        StartBoundaryUtc = activatedAtUtc,
                        DueAtUtc = activatedAtUtc
                    };
                    context.ApprovedInboxPollStates.Add(poll);
                }
                poll.StartBoundaryUtc = activatedAtUtc;
                poll.Generation = 1;
                poll.LastCompletedAtUtc = new DateTimeOffset(
                    2031, 5, 6, 10, 20, 0, TimeSpan.Zero);
                poll.LastFailureCode = "graph_unavailable";
                await context.SaveChangesAsync();
            }

            await scope.ServiceProvider.GetRequiredService<IApprovedMailboxSubscriptionStore>().SaveAsync(
                new(
                    mailboxId,
                    "subscription-id",
                    "users/mailbox-id/mailFolders/inbox-id/messages",
                    expiresAtUtc,
                    ApprovedMailboxSubscriptionLifecycleState.Missed,
                    activatedAtUtc.AddHours(6),
                    "graph_subscription_renew_failed",
                    1),
                null,
                CancellationToken.None);
        }

        var page = await GetPageAsync(client);

        // The compact row shows the last completed poll's time; full access and
        // subscription details require the mailbox Settings dialog.
        Assert.Contains("<td class=\"nowrap\">06 May 2031 11:20</td>", page, StringComparison.Ordinal);
        var mailboxIdValue = mailboxId.ToString("D");
        var editing = await OpenMailboxEditAsync(client, mailboxIdValue, MailboxVersion(page, mailboxIdValue), page);
        var normalizedEditing = BetweenTagsWhitespaceRegex().Replace(editing, "><");

        // Office time (Europe/London) for both instants: BST is UTC+1.
        Assert.Contains("<dt>Activation</dt><dd>27 Aug 2026 11:20</dd>", normalizedEditing, StringComparison.Ordinal);
        Assert.Contains(
            "<dt>Subscription</dt><dd>Missed. Expires 02 Sep 2031 10:05. Last failure: Graph subscription renew failed.</dd>",
            normalizedEditing,
            StringComparison.Ordinal);
        Assert.DoesNotContain("subscription-id", editing, StringComparison.Ordinal);
        Assert.DoesNotContain("mailFolders", editing, StringComparison.Ordinal);
        Assert.Contains("<dt>Last success</dt><dd>06 May 2031 11:20</dd>", normalizedEditing, StringComparison.Ordinal);
        Assert.Contains("<dt>Freshness</dt><dd>Fresh</dd>", normalizedEditing, StringComparison.Ordinal);
        Assert.Contains(
            $"<dt>Last error</dt><dd>{OperatorLabels.MailSettings.LastError("graph_unavailable")}</dd>",
            normalizedEditing,
            StringComparison.Ordinal);
        var health = await client.GetStringAsync("/Administration/Health");
        Assert.Contains("instructions@collisionengineers.co.uk", health, StringComparison.Ordinal);
        Assert.Contains("Needs attention", health, StringComparison.Ordinal);
        Assert.Contains("Microsoft Graph", health, StringComparison.Ordinal);
        Assert.DoesNotContain("graph_unavailable", health, StringComparison.Ordinal);
        Assert.DoesNotContain("<th>Latest evidence</th>", health, StringComparison.Ordinal);
        Assert.DoesNotContain("Recorded counts and processing times", health, StringComparison.Ordinal);
        Assert.DoesNotContain("Mailbox freshness", health, StringComparison.Ordinal);
        Assert.Contains("<td>Incoming</td>", page, StringComparison.Ordinal);
    }

    /// <summary>Opening Settings loads the selected mailbox without changing it.</summary>
    [Fact]
    public async Task OpeningMailboxSettingsDoesNotMutateTheMailbox()
    {
        using var factory = new IntakeWebApplicationFactory();
        using var client = IntakeWebDriver.CreateClient(factory);
        var mailboxId = TestMailboxId.From("instructions");

        var page = await GetPageAsync(client);
        var version = MailboxVersion(page, mailboxId.ToString("D"));
        var settings = await OpenMailboxEditAsync(client, mailboxId.ToString("D"), version, page);

        Assert.Contains("Mailbox settings", settings, StringComparison.Ordinal);
        Assert.DoesNotContain("Take over", settings, StringComparison.Ordinal);
        await using var scope = factory.Services.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<PegasusDbContext>();
        Assert.Equal(version, await context.ApprovedMailboxes.AsNoTracking()
            .Where(item => item.Id == mailboxId)
            .Select(item => item.Version)
            .SingleAsync());
    }

    private static async Task<string> GetPageAsync(HttpClient client)
    {
        using var response = await client.GetAsync("/Administration/Mailboxes");
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadAsStringAsync();
    }

    /// <summary>The stored row for <paramref name="address"/>, read back from the database.</summary>
    private static async Task<ApprovedMailboxEntity?> StoredMailboxAsync(
        IntakeWebApplicationFactory factory,
        string address)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var contextFactory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>();
        await using var context = await contextFactory.CreateDbContextAsync();
        return await context.ApprovedMailboxes.AsNoTracking()
            .SingleOrDefaultAsync(item => item.Address == address);
    }

    /// <summary>Adds <see cref="NewAddress"/> as a Disabled Incoming row and returns its id.</summary>
    private static async Task<string> AddDisabledMailboxAsync(HttpClient client)
    {
        var page = await GetPageAsync(client);
        var mailboxId = NewMailboxId(page);
        var response = await PostAsync(client, new()
        {
            ["MailboxForm.MailboxId"] = mailboxId,
            ["MailboxForm.ExpectedVersion"] = "0",
            ["MailboxForm.OperationKey"] = OperationKey(page),
            ["MailboxForm.Address"] = NewAddress,
            ["MailboxForm.SelectedRouteScopes"] = "Incoming",
            ["MailboxForm.SelectedState"] = "Disabled",
            ["__RequestVerificationToken"] = AntiforgeryToken(page)
        });
        Assert.Equal(HttpStatusCode.Found, response.StatusCode);
        return mailboxId;
    }

    /// <summary>A refused post names its errors in one summary, in the dialog that was posted.</summary>
    private static int ErrorSummaryCount(string html) =>
        Regex.Count(html, "class=\"validation-summary\"", RegexOptions.CultureInvariant);

    private static Task<HttpResponseMessage> PostAsync(
        HttpClient client,
        Dictionary<string, string> fields) =>
        client.PostAsync(
            "/Administration/Mailboxes?handler=Update",
            new FormUrlEncodedContent(fields));

    private static async Task<string> OpenMailboxEditAsync(
        HttpClient client,
        string mailboxId,
        int expectedVersion,
        string page)
    {
        var settingsLink = Regex.Match(
            page,
            "href=\"/Administration/Mailboxes\\?mailboxId=" + Regex.Escape(mailboxId)
                + "&amp;expectedVersion=(?<version>\\d+)\"");
        Assert.True(settingsLink.Success, "The mailbox row must render its versioned Settings link.");
        Assert.Equal(
            expectedVersion.ToString(System.Globalization.CultureInfo.InvariantCulture),
            settingsLink.Groups["version"].Value);
        using var response = await client.GetAsync(
            $"/Administration/Mailboxes?mailboxId={Uri.EscapeDataString(mailboxId)}&expectedVersion={expectedVersion}");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return await response.Content.ReadAsStringAsync();
    }

    private static string MailboxOperationKey(string html, string mailboxId) =>
        OperationKeyTagRegex().Matches(MailboxSettingsForm(html, mailboxId))
            .Select(match => Value(match.Value))
            .Single(value => !string.IsNullOrWhiteSpace(value));

    private static int MailboxVersion(string html, string mailboxId)
    {
        var link = Regex.Match(
            html,
            "href=\"/Administration/Mailboxes\\?mailboxId=" + Regex.Escape(mailboxId)
                + "&amp;expectedVersion=(?<version>\\d+)\"");
        Assert.True(link.Success, "The mailbox row must render its versioned Settings link.");
        return int.Parse(link.Groups["version"].Value, System.Globalization.CultureInfo.InvariantCulture);
    }

    private static string MailboxSettingsForm(string html, string mailboxId) =>
        FormRegex().Matches(html)
            .Select(match => match.Groups["form"].Value)
            .Single(form => form.Contains("mailbox-settings-form-", StringComparison.Ordinal)
                && NewMailboxIdTagRegex().Matches(form)
                    .Select(match => Value(match.Value))
                    .Any(value => string.Equals(value, mailboxId, StringComparison.OrdinalIgnoreCase)));

    private static string AntiforgeryToken(string html) =>
        Value(AntiforgeryTagRegex().Match(html).Value);

    // The add form is the last of these on the page; the earlier ones belong to the
    // per-row update forms.
    private static string NewMailboxId(string html) =>
        Value(NewMailboxIdTagRegex().Matches(html)[^1].Value);

    private static string OperationKey(string html) =>
        Value(OperationKeyTagRegex().Matches(html)[^1].Value);

    private static string Value(string tag)
    {
        var match = ValueRegex().Match(tag);
        Assert.True(match.Success, $"No value attribute in '{tag}'.");
        return match.Groups["value"].Value;
    }

    private sealed class StubResolver(ApprovedMailboxIdentityResolution? resolution)
        : IResolveApprovedMailboxIdentity, ICheckApprovedMailboxAccess
    {
        public Task<ApprovedMailboxIdentityResolution?> ResolveAsync(
            string address,
            CancellationToken cancellationToken) => Task.FromResult(resolution);

        public Task<bool> CanReadInboxAsync(
            ApprovedMailboxIdentityResolution mailbox,
            CancellationToken cancellationToken) => Task.FromResult(true);
    }

    private sealed class SequencedResolver(params ApprovedMailboxIdentityResolution[] resolutions)
        : IResolveApprovedMailboxIdentity, ICheckApprovedMailboxAccess
    {
        private int _index;

        public int Resolutions { get; private set; }

        public Task<ApprovedMailboxIdentityResolution?> ResolveAsync(
            string address,
            CancellationToken cancellationToken)
        {
            Resolutions++;
            return Task.FromResult<ApprovedMailboxIdentityResolution?>(
                resolutions[Math.Min(_index++, resolutions.Length - 1)]);
        }

        public Task<bool> CanReadInboxAsync(
            ApprovedMailboxIdentityResolution mailbox,
            CancellationToken cancellationToken) => Task.FromResult(true);
    }

    private sealed class AccessResolver(
        ApprovedMailboxIdentityResolution resolution,
        bool canRead) : IResolveApprovedMailboxIdentity, ICheckApprovedMailboxAccess
    {
        public int Resolutions { get; private set; }

        public int AccessChecks { get; private set; }

        public bool CanRead { get; set; } = canRead;

        public ApprovedMailboxIdentityResolution? LastCheckedMailbox { get; private set; }

        public Task<ApprovedMailboxIdentityResolution?> ResolveAsync(
            string address,
            CancellationToken cancellationToken)
        {
            Resolutions++;
            return Task.FromResult<ApprovedMailboxIdentityResolution?>(resolution);
        }

        public Task<bool> CanReadInboxAsync(
            ApprovedMailboxIdentityResolution mailbox,
            CancellationToken cancellationToken)
        {
            AccessChecks++;
            LastCheckedMailbox = mailbox;
            return Task.FromResult(CanRead);
        }
    }

    private sealed class MutableTimeProvider(DateTimeOffset utcNow) : TimeProvider
    {
        public DateTimeOffset UtcNow { get; set; } = utcNow;

        public override DateTimeOffset GetUtcNow() => UtcNow;
    }

    [GeneratedRegex("<input[^>]*name=\"__RequestVerificationToken\"[^>]*>", RegexOptions.IgnoreCase)]
    private static partial Regex AntiforgeryTagRegex();

    [GeneratedRegex("<input[^>]*name=\"MailboxForm\\.MailboxId\"[^>]*>", RegexOptions.IgnoreCase)]
    private static partial Regex NewMailboxIdTagRegex();

    [GeneratedRegex("<input[^>]*name=\"MailboxForm\\.OperationKey\"[^>]*>", RegexOptions.IgnoreCase)]
    private static partial Regex OperationKeyTagRegex();

    [GeneratedRegex("(?<form><form\\b[^>]*>.*?</form>)", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex FormRegex();


    [GeneratedRegex("value=\"(?<value>[^\"]*)\"", RegexOptions.IgnoreCase)]
    private static partial Regex ValueRegex();

    [GeneratedRegex(@">\s+<")]
    private static partial Regex BetweenTagsWhitespaceRegex();
}
