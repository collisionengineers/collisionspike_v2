using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Pegasus.Core.AiWork;
using Pegasus.Core.Cases;
using Pegasus.Core.Identity;
using Pegasus.Core.Intake;
using Pegasus.Core.Lifecycle;
using Pegasus.Core.Workflow;
using Pegasus.Infrastructure.Email;
using Pegasus.Infrastructure.Persistence;
using Pegasus.Web.Authentication;
using Pegasus.Web.Presentation;
using static Pegasus.IntegrationTests.CaseWebTestSupport;

namespace Pegasus.IntegrationTests;

/// <summary>
/// The mail workspace through the real page pipeline: what an operator sees, what
/// the filters carry, and the fact that nothing on it can change anything.
/// </summary>
[Trait("Category", "SqlServer")]
public sealed class MailWorkspaceWebTests
{
    private static readonly DateTimeOffset NowUtc = new(2031, 5, 6, 10, 30, 0, TimeSpan.Zero);
    // The Category select holds the eleven categories only: No Case Found is a scope (v41 I1).
    private const string FirstMailboxId = "instructions";
    private static string FirstMailboxFilter => TestMailboxId.From(FirstMailboxId).ToString("D");
    private const string FirstMailboxAddress = "instructions@collisionengineers.co.uk";
    private const string SecondMailboxId = "reports";
    private const string SecondMailboxAddress = "reports@collisionengineers.co.uk";

    /// <summary>The Inbox rows as a row list; the shell's notification list carries the same hook on every page.</summary>
    private const string InboxRowList = "<div class=\"inbox-ledger\" data-row-list>";

    /// <summary>
    /// The Inbox's message dialog is the record's Dialog handler: the same
    /// exact-message read, actor and refusals as the record page, drawn as a
    /// fragment, and like it a read that changes nothing (v41 I2).
    /// </summary>
    [Fact]
    public async Task TheInboxDialogFragmentIsAuthenticatedExactEvidenceAndChangesNothing()
    {
        using var factory = new IntakeWebApplicationFactory(useIntegrationTestAuthentication: true);
        var messageId = Assert.Single(await SeedAsync(
            factory, FirstMailboxId, FirstMailboxAddress, count: 1));
        using var client = IntakeWebDriver.CreateClient(factory);

        // The list draws the mount for the dialog and links each subject to the record.
        var list = await GetHtmlAsync(client, "/Inbox");
        Assert.Contains("data-mail-workspace", list, StringComparison.Ordinal);
        Assert.Contains("data-mail-dialog-root", list, StringComparison.Ordinal);
        Assert.Contains("data-mail-open", MailRow(list, messageId), StringComparison.Ordinal);

        bool readBefore;
        int classificationHistoryBefore;
        int associationHistoryBefore;
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var contextFactory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>();
            await using var context = await contextFactory.CreateDbContextAsync();
            readBefore = await context.RetainedMailboxMessages
                .Where(item => item.Id == messageId)
                .Select(item => item.IsRead)
                .SingleAsync();
            classificationHistoryBefore = await context.IntakeMailClassificationHistory.CountAsync();
            associationHistoryBefore = await context.IntakeMutationHistory.CountAsync();
        }

        using var response = await client.GetAsync($"/Inbox/{messageId:D}?handler=Dialog&mailbox={FirstMailboxFilter}");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("text/html", response.Content.Headers.ContentType?.MediaType);
        var fragment = await response.Content.ReadAsStringAsync();
        Assert.DoesNotContain("<html", fragment, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("data-dialog=\"mailMessageDialog\"", fragment, StringComparison.Ordinal);
        Assert.Contains($"data-mail-message=\"{messageId:D}\"", fragment, StringComparison.Ordinal);
        Assert.Contains($"Message 0 from {FirstMailboxId}", fragment, StringComparison.Ordinal);
        Assert.Contains("Please inspect the vehicle at the address supplied.", fragment, StringComparison.Ordinal);
        // The head carries Previous and Next (v41 I6); the list's context rides every link.
        Assert.Contains($"aria-label=\"{OperatorLabels.Inbox.PreviousMessage}\"", fragment, StringComparison.Ordinal);
        Assert.Contains($"aria-label=\"{OperatorLabels.Inbox.NextMessage}\"", fragment, StringComparison.Ordinal);
        Assert.Contains($"mailbox={FirstMailboxFilter}", fragment, StringComparison.Ordinal);
        // One column and no tabs (v54 D1): one stack, the opened message the only one unfolded.
        Assert.DoesNotContain("class=\"tabs\"", fragment, StringComparison.Ordinal);
        Assert.DoesNotContain("section=", fragment, StringComparison.Ordinal);
        Assert.Equal(1, CountOccurrences(fragment, "data-mail-stack"));
        var opened = Assert.Single(OpenMessages(fragment));
        Assert.Contains("data-mail-opened", opened, StringComparison.Ordinal);
        Assert.Contains($"data-mail-msg=\"{messageId:D}\"", opened, StringComparison.Ordinal);

        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var contextFactory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>();
            await using var context = await contextFactory.CreateDbContextAsync();
            Assert.Equal(readBefore, await context.RetainedMailboxMessages
                .Where(item => item.Id == messageId)
                .Select(item => item.IsRead)
                .SingleAsync());
            Assert.Equal(classificationHistoryBefore, await context.IntakeMailClassificationHistory.CountAsync());
            Assert.Equal(associationHistoryBefore, await context.IntakeMutationHistory.CountAsync());
        }

        using var unknown = await client.GetAsync($"/Inbox/{Guid.NewGuid():D}?handler=Dialog");
        Assert.Equal(HttpStatusCode.NotFound, unknown.StatusCode);
        using var rolelessRequest = new HttpRequestMessage(
            HttpMethod.Get,
            $"/Inbox/{messageId:D}?handler=Dialog");
        rolelessRequest.Headers.Add("X-Test-Roleless", "1");
        using var roleless = await client.SendAsync(rolelessRequest);
        Assert.Equal(HttpStatusCode.Forbidden, roleless.StatusCode);
    }

    /// <summary>
    /// A message as sent (v54 D5 to D8) is its own document under
    /// its own policy: no script, no form, pictures and inline styles only,
    /// framed by Pegasus alone and sandboxed. A message whose original cannot be
    /// read (a seeded message keeps none) is the empty answer, never kept by the
    /// browser; an unknown message is 404 and an actor with no role is refused.
    /// </summary>
    [Fact]
    public async Task AMessageAsSentIsItsOwnSandboxedDocumentAndTheEmptyAnswerWithoutAnOriginal()
    {
        using var factory = new IntakeWebApplicationFactory(useIntegrationTestAuthentication: true);
        var messageId = Assert.Single(await SeedAsync(
            factory, FirstMailboxId, FirstMailboxAddress, count: 1));
        using var client = IntakeWebDriver.CreateClient(factory);

        using var response = await client.GetAsync($"/Inbox/{messageId:D}/AsSent");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("text/html", response.Content.Headers.ContentType?.MediaType);
        Assert.Equal("utf-8", response.Content.Headers.ContentType?.CharSet);
        Assert.Equal(
            "default-src 'none'; img-src data: https: http:; style-src 'unsafe-inline'; font-src data:; "
            + "form-action 'none'; base-uri 'none'; frame-ancestors 'self'; "
            + "sandbox allow-same-origin allow-popups allow-popups-to-escape-sandbox",
            Assert.Single(response.Headers.GetValues("Content-Security-Policy")));
        Assert.Equal("nosniff", Assert.Single(response.Headers.GetValues("X-Content-Type-Options")));
        Assert.Equal("no-referrer", Assert.Single(response.Headers.GetValues("Referrer-Policy")));
        Assert.Equal("noindex", Assert.Single(response.Headers.GetValues("X-Robots-Tag")));
        Assert.True(response.Headers.CacheControl!.NoStore);
        Assert.True(response.Headers.CacheControl.Private);
        Assert.Null(response.Headers.ETag);
        var document = await response.Content.ReadAsStringAsync();
        Assert.Equal(
            "<!DOCTYPE html><html data-mail-as-sent=\"none\"><head><meta charset=\"utf-8\"></head><body></body></html>",
            document);

        using var unknown = await client.GetAsync($"/Inbox/{Guid.NewGuid():D}/AsSent");
        Assert.Equal(HttpStatusCode.NotFound, unknown.StatusCode);

        using var rolelessRequest = new HttpRequestMessage(HttpMethod.Get, $"/Inbox/{messageId:D}/AsSent");
        rolelessRequest.Headers.Add("X-Test-Roleless", "1");
        using var roleless = await client.SendAsync(rolelessRequest);
        Assert.Equal(HttpStatusCode.Forbidden, roleless.StatusCode);
    }

    /// <summary>
    /// A kept original with formatting answers its rendered document: whole,
    /// with no script, named by its version, kept by the browser for a week
    /// when its address carries <c>v</c> and checked again when it does not,
    /// and not sent again to a browser that holds it.
    /// </summary>
    [Fact]
    public async Task AMessageWithFormattingAnswersItsRenderedDocumentNamedByItsVersion()
    {
        using var factory = new IntakeWebApplicationFactory(useIntegrationTestAuthentication: true);
        _ = await SeedAsync(factory, FirstMailboxId, FirstMailboxAddress, count: 0);
        var original = Encoding.UTF8.GetBytes("""
            From: A Sender <sender@example.invalid>
            To: intake@collisionengineers.co.uk
            Subject: Formatted instruction
            Message-ID: <formatted-0@example.invalid>
            MIME-Version: 1.0
            Content-Type: multipart/alternative; boundary="part"

            --part
            Content-Type: text/plain; charset=utf-8

            Please inspect the vehicle at the address supplied.
            --part
            Content-Type: text/html; charset=utf-8

            <html><body><p>Please <b>inspect</b> the vehicle at the address supplied.</p><script>alert(1)</script><a href="https://example.invalid/claim">Claim</a></body></html>
            --part--

            """.ReplaceLineEndings("\r\n"));
        var hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(original));
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            _ = await scope.ServiceProvider.GetRequiredService<IIntakeArtifactStore>()
                .StoreAsync(hash, original, CancellationToken.None);
            await scope.ServiceProvider.GetRequiredService<EfRetainedMailboxMessageStore>().RetainAsync(
                new(
                    TestMailboxId.From(FirstMailboxId),
                    FirstMailboxAddress,
                    "formatted-0",
                    $"{FirstMailboxId.Length}:{FirstMailboxId}formatted-0",
                    NowUtc.AddMinutes(-5),
                    original.Length,
                    hash,
                    new(
                        "inbox",
                        $"conversation-{FirstMailboxId}-formatted",
                        "<formatted-0@example.invalid>",
                        [],
                        "sender@example.invalid",
                        "A Sender",
                        ["intake@collisionengineers.co.uk"],
                        [],
                        ["sender@example.invalid"],
                        "Formatted instruction",
                        "Please inspect the vehicle at the address supplied.",
                        [],
                        IsRead: false,
                        HasHtmlBody: true),
                    NowUtc),
                CancellationToken.None);
        }
        var messageId = await MessageIdAsync(factory, FirstMailboxId, "formatted-0");
        using var client = IntakeWebDriver.CreateClient(factory);

        using var kept = await client.GetAsync($"/Inbox/{messageId:D}/AsSent?v={hash}");
        Assert.Equal(HttpStatusCode.OK, kept.StatusCode);
        Assert.Equal("text/html", kept.Content.Headers.ContentType?.MediaType);
        Assert.Equal(
            "default-src 'none'; img-src data: https: http:; style-src 'unsafe-inline'; font-src data:; "
            + "form-action 'none'; base-uri 'none'; frame-ancestors 'self'; "
            + "sandbox allow-same-origin allow-popups allow-popups-to-escape-sandbox",
            Assert.Single(kept.Headers.GetValues("Content-Security-Policy")));
        Assert.Equal("nosniff", Assert.Single(kept.Headers.GetValues("X-Content-Type-Options")));
        var document = await kept.Content.ReadAsStringAsync();
        Assert.StartsWith("<!DOCTYPE html>", document, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("<script", document, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("data-mail-as-sent=\"none\"", document, StringComparison.Ordinal);
        Assert.Contains("inspect", document, StringComparison.Ordinal);
        var etag = kept.Headers.ETag;
        Assert.NotNull(etag);
        Assert.True(kept.Headers.CacheControl!.Private);
        Assert.Equal(TimeSpan.FromDays(7), kept.Headers.CacheControl.MaxAge);

        using var unversioned = await client.GetAsync($"/Inbox/{messageId:D}/AsSent");
        Assert.Equal(HttpStatusCode.OK, unversioned.StatusCode);
        Assert.True(unversioned.Headers.CacheControl!.NoCache);
        Assert.Null(unversioned.Headers.CacheControl.MaxAge);
        Assert.Equal(etag, unversioned.Headers.ETag);

        using var revalidation = new HttpRequestMessage(HttpMethod.Get, $"/Inbox/{messageId:D}/AsSent?v={hash}");
        revalidation.Headers.IfNoneMatch.Add(etag);
        using var held = await client.SendAsync(revalidation);
        Assert.Equal(HttpStatusCode.NotModified, held.StatusCode);
    }

    /// <summary>
    /// A received message kept with its receipt offers its view as sent (v54
    /// D5, D6): the record keeps its plain text and adds the holder naming the
    /// view's address and the small switch, both hidden until the script shows
    /// the view. A message no receipt holds offers neither.
    /// </summary>
    [Fact]
    public async Task AMessageKeptWithItsOriginalOffersItsViewAsSentBesideItsPlainText()
    {
        using var factory = new IntakeWebApplicationFactory(useIntegrationTestAuthentication: true);
        var ids = await SeedAsync(factory, FirstMailboxId, FirstMailboxAddress, count: 2);
        // ids[0] is the newer message, kept as identity -1; only it has a receipt.
        await StoreClassificationAsync(factory, FirstMailboxId, FirstMailboxId + "-1");
        using var client = IntakeWebDriver.CreateClient(factory);

        foreach (var path in new[] { $"/Inbox/{ids[0]:D}?handler=Dialog", $"/Inbox/{ids[0]:D}" })
        {
            var html = await GetHtmlAsync(client, path);
            var offered = Between(html, $"data-mail-msg=\"{ids[0]:D}\"", "</details>");
            Assert.Contains($"data-mail-sent-src=\"/Inbox/{ids[0]:D}/AsSent", offered, StringComparison.Ordinal);
            Assert.Matches("<div class=\"mail-sent\" data-mail-sent[^>]*\\shidden", offered);
            Assert.Contains($"data-mail-sent-title=\"{OperatorLabels.Inbox.AsSent}\"", offered, StringComparison.Ordinal);
            var button = Regex.Match(offered, "<button[^>]*data-mail-format[^>]*>").Value;
            Assert.Contains($"aria-label=\"{OperatorLabels.Inbox.PlainText}\"", button, StringComparison.Ordinal);
            Assert.Contains("aria-pressed=\"false\"", button, StringComparison.Ordinal);
            Assert.Contains($"title=\"{OperatorLabels.Inbox.PlainText}\"", button, StringComparison.Ordinal);
            Assert.Contains($"data-mail-format-as-sent=\"{OperatorLabels.Inbox.AsSent}\"", button, StringComparison.Ordinal);
            Assert.Matches("\\shidden>$", button);
            Assert.Contains("icon-text", offered, StringComparison.Ordinal);
            // The plain text is still in the response, shown.
            Assert.Contains("<div class=\"mail-text\" data-mail-text>", offered, StringComparison.Ordinal);
            Assert.Contains("Please inspect the vehicle at the address supplied.", offered, StringComparison.Ordinal);

            var plain = Between(html, $"data-mail-msg=\"{ids[1]:D}\"", "</details>");
            Assert.DoesNotContain("data-mail-sent", plain, StringComparison.Ordinal);
            Assert.DoesNotContain("data-mail-format", plain, StringComparison.Ordinal);
            Assert.Contains("Please inspect the vehicle at the address supplied.", plain, StringComparison.Ordinal);
        }
    }

    /// <summary>
    /// C08: the workspace contract says mailbox/folder/search/queue/unread/
    /// sort/page are URL and retained-query state only — opening, filtering or
    /// changing the unread scope never reaches Outlook or writes
    /// a classification correction. <see cref="RecordingClassificationStore"/>
    /// stands in for <see cref="CorrectRetainedMailClassification"/>'s store
    /// and is asserted at zero after every read action below.
    /// </summary>
    [Fact]
    public async Task OpenFilterUnreadAndSortNeverWriteThroughTheRetainedMailPorts()
    {
        var classificationStore = new RecordingClassificationStore();
        using var baseFactory = new IntakeWebApplicationFactory(useIntegrationTestAuthentication: true);
        var ids = await SeedAsync(baseFactory, FirstMailboxId, FirstMailboxAddress, count: 3);
        for (var index = 0; index < ids.Length; index++)
        {
            await StoreMailClassificationAsync(
                baseFactory,
                FirstMailboxId,
                $"{FirstMailboxId}-{index}",
                MailClassificationResult.Classified(
                    MailCategory.NewInstruction,
                    [],
                    "A new instruction was recognised.",
                    "fixture",
                    1));
        }
        using var factory = baseFactory.WithWebHostBuilder(builder =>
            builder.ConfigureServices(services =>
            {
                services.RemoveAll<IRetainedMailClassificationStore>();
                services.AddScoped<IRetainedMailClassificationStore>(_ => classificationStore);
            }));
        using var client = IntakeWebDriver.CreateClient(factory);

        // Open the list, filter it every way the workspace contract names,
        // then open and return from the full message —
        // carrying the exact same query string a real navigation would.
        // A category is not an Inbox filter. TryParseQueue accepts only an
        // absent value or no_case_found. The unfiltered scope is the absent
        // parameter.
        // "sort" has no "asc"/"desc" sentinel either: TryParseSort accepts
        // only the absent value (newest) or "oldest" — the same two states
        // the sort toggle link itself draws (Index.cshtml.cs OldestFirst /
        // RefreshFields), so "oldest" is the value that exercises the
        // round-trip instead of hitting that same 404.
        // "search" matches against the attachment file name or an
        // IntakeReceipts search document (BuildMatches) — never the seeded
        // subject/body text, and SeedAsync writes no IntakeReceipts row — so
        // "estimate" (the attachment every seeded row carries) is the term
        // that actually leaves rows in the filtered list; a term that
        // matches nothing would render zero rows and no row link at all.
        var query = $"mailbox={FirstMailboxFilter}&folder=inbox&search=estimate&sort=oldest";
        await GetHtmlAsync(client, "/Inbox");
        var listHtml = await GetHtmlAsync(client, $"/Inbox?{query}");

        // Prove a row actually rendered under this filtered query before
        // reading anything off it, then read the "unread"/"sort" tokens off
        // that rendered row's own link (Index.cshtml's row <a>) rather than
        // asserting a guessed ordered substring — the sort *toggle* link
        // deliberately carries the opposite value, so only the row link
        // proves what this query round-trips.
        var triggerIndex = listHtml.IndexOf("data-mail-open", StringComparison.Ordinal);
        Assert.True(triggerIndex >= 0, "expected at least one rendered row (data-mail-open) for this query.");
        var rowAnchorStart = listHtml.LastIndexOf("<a", triggerIndex, StringComparison.Ordinal);
        var rowAnchorEnd = listHtml.IndexOf('>', triggerIndex);
        Assert.True(rowAnchorStart >= 0 && rowAnchorEnd > triggerIndex,
            "expected data-mail-open inside a complete row anchor.");
        var rowAnchor = listHtml[rowAnchorStart..(rowAnchorEnd + 1)];
        var rowHrefMatch = Regex.Match(rowAnchor, "href=\"(?<href>[^\"]+)\"", RegexOptions.IgnoreCase);
        Assert.True(rowHrefMatch.Success, $"expected the rendered row anchor to carry an href: {rowAnchor}");
        var rowHref = WebUtility.HtmlDecode(rowHrefMatch.Groups["href"].Value);
        // No Unread scope (Inbox, 13 September): the row link never carries one.
        Assert.DoesNotContain("unread=", rowHref, StringComparison.Ordinal);
        Assert.Contains("sort=oldest", rowHref, StringComparison.Ordinal);

        // The dialog's fragment reads the same exact message and writes nothing.
        using (var dialogResponse = await client.GetAsync($"/Inbox/{ids[0]:D}?{query}&handler=Dialog"))
        {
            Assert.Equal(HttpStatusCode.OK, dialogResponse.StatusCode);
        }

        var messageHtml = await GetHtmlAsync(client, $"/Inbox/{ids[0]:D}?{query}");
        // "Back to Inbox" carries the mailbox the operator navigated with —
        // the query state is preserved, not reset to the default. The
        // anchor tag helper resolves asp-page/asp-route-* into a plain
        // href before the response is ever rendered, so match the rendered
        // form, not the source-only tag-helper attribute.
        var backLinkMarkup = Between(messageHtml, "<a class=\"btn\" href=\"/Inbox", "Back to Inbox");
        Assert.Contains($"mailbox={FirstMailboxFilter}", backLinkMarkup, StringComparison.Ordinal);

        // The message page carries the list's query forward on every internal
        // link (Reply and Dismiss use the same asp-route-* set). The route value is the
        // mailbox id, not the seed key.
        Assert.Contains($"mailbox={FirstMailboxFilter}", messageHtml, StringComparison.Ordinal);
        Assert.Contains("search=estimate", messageHtml, StringComparison.Ordinal);
        Assert.Contains("sort=oldest", messageHtml, StringComparison.Ordinal);

        Assert.Equal(0, classificationStore.CorrectionCalls);
    }

    /// <summary>
    /// The unlink-cancels-case rule's operator-facing half. The unlink dialog warns, naming the
    /// case, only when unlinking actually cancels it — that is, when the
    /// receipt's current link is the case its own acceptance created. A receipt
    /// merely associated with some other case gets no warning, because
    /// unlinking it leaves that case alone.
    ///
    /// The flag is proved in CaseAcceptanceReplayTests. What is proved here is
    /// the rendering, which is the half an operator actually reads and the half
    /// nothing else covered — the same one-line-wiring gap that let case notes
    /// ship a note nobody could see.
    /// </summary>
    [Fact]
    public async Task TheUnlinkDialogWarnsOnlyWhenUnlinkingCancelsTheCase()
    {
        using var factory = new IntakeWebApplicationFactory(useIntegrationTestAuthentication: true);
        var messageId = Assert.Single(await SeedAsync(
            factory, FirstMailboxId, FirstMailboxAddress, count: 1));
        await StoreClassificationAsync(factory, FirstMailboxId, FirstMailboxId + "-0");
        var receiptId = await ReceiptIdAsync(factory, FirstMailboxId, FirstMailboxId + "-0");
        using var client = IntakeWebDriver.CreateClient(factory);

        // This receipt's own acceptance creates the case, so unlinking it takes
        // the case's only source away.
        var outcome = await AcceptReceiptAsync(factory, receiptId);

        var page = await GetHtmlAsync(
            client, $"/Inbox/{messageId:D}?mailbox={FirstMailboxFilter}");
        Assert.Contains(
            $"Unlinking this email cancels case {outcome.Identity.Reference}.",
            page,
            StringComparison.Ordinal);

        var submission = DialogSubmission(
            page,
            "UnlinkCase",
            "The email that created this case was unlinked.");
        using var unlink = await client.PostAsync(
            submission.Action,
            new FormUrlEncodedContent(submission.Fields));
        Assert.Equal(HttpStatusCode.Redirect, unlink.StatusCode);

        // The case is cancelled, and the receipt is no longer any case's source,
        // so nothing later claims an unlink would cancel anything.
        Assert.Equal(
            CaseLifecycleState.SourceEmailUnlinked,
            await ReadCaseStateAsync(factory.Services, outcome.Identity.CaseId));
        var unlinked = await GetHtmlAsync(
            client, $"/Inbox/{messageId:D}?mailbox={FirstMailboxFilter}");
        Assert.DoesNotContain("cancels case", unlinked, StringComparison.Ordinal);
    }

    /// <summary>
    /// What the Inbox pages cost in SQL commands against the real stores
    /// (Roadmap Lane D, parts D1 and D3): the message page of a message linked to
    /// a Case, the list, and the message dialog's fragment, which is the same
    /// record. The message page reads the Case header, not the whole Case; the
    /// list reads only its rows and counts, nothing per message. All three counts
    /// are ceilings, so growth in one is seen, and a failure lists every command
    /// sent.
    /// </summary>
    [Fact]
    public async Task TheInboxPagesSendTheirPinnedStatements()
    {
        var counter = new SqlStatementCounter();
        using var factory = new IntakeWebApplicationFactory(
            "Development", true, useIntegrationTestAuthentication: true, commandInterceptor: counter);
        var messageId = Assert.Single(await SeedAsync(
            factory, FirstMailboxId, FirstMailboxAddress, count: 1));
        await StoreClassificationAsync(factory, FirstMailboxId, FirstMailboxId + "-0");
        var receiptId = await ReceiptIdAsync(factory, FirstMailboxId, FirstMailboxId + "-0");
        _ = await AcceptReceiptAsync(factory, receiptId);
        using var client = IntakeWebDriver.CreateClient(factory);
        // The first request of each page pays one-off work; the count is the second.
        _ = await GetHtmlAsync(client, $"/Inbox/{messageId:D}");
        _ = await GetHtmlAsync(client, "/Inbox");
        _ = await GetHtmlAsync(client, $"/Inbox/{messageId:D}?handler=Dialog");

        counter.Reset();
        var message = await GetHtmlAsync(client, $"/Inbox/{messageId:D}");
        var messageCommands = counter.Count;
        var messageDescription = counter.Describe();
        // An intake read is its receipt statement and its Assets statement: the receipt statement alone.
        var classificationDecisionReads = counter.CountMentioning(
            "[IntakeMailClassificationDecisions]", without: "[IntakeAssets]");
        Assert.Contains(messageId.ToString("D"), message, StringComparison.Ordinal);

        counter.Reset();
        var list = await GetHtmlAsync(client, "/Inbox");
        var listCommands = counter.Count;
        var listDescription = counter.Describe();
        Assert.Contains($"data-mail-row=\"{messageId:D}\"", list, StringComparison.OrdinalIgnoreCase);

        counter.Reset();
        _ = await GetHtmlAsync(client, $"/Inbox/{messageId:D}?handler=Dialog");
        var dialogCommands = counter.Count;
        var dialogDescription = counter.Describe();

        Assert.True(
            messageCommands <= InboxMessageCommands,
            $"The Inbox message page sent {messageCommands} SQL commands; at most {InboxMessageCommands} are allowed."
            + Environment.NewLine + messageDescription);
        Assert.Equal(2, classificationDecisionReads);
        Assert.True(
            listCommands <= InboxListCommands,
            $"The Inbox list sent {listCommands} SQL commands; at most {InboxListCommands} are allowed."
            + Environment.NewLine + listDescription);
        // The dialog is the record, so it holds to the record's ceiling.
        Assert.True(
            dialogCommands <= InboxMessageCommands,
            $"The Inbox message dialog sent {dialogCommands} SQL commands; at most {InboxMessageCommands} are allowed."
            + Environment.NewLine + dialogDescription);
    }

    /// <summary>
    /// The message read also loads the linked Case's type, principal and vehicle,
    /// and that message's query, for the ledger and the context bar. Those two
    /// statements are not already on the Case header read the page makes for
    /// Place on Hold and Close case.
    /// </summary>
    private const int InboxMessageCommands = 20;

    /// <summary>
    /// The v42 ledger adds two batched reads over the page's rows — the linked
    /// Cases' type, Principal and vehicle for the Case cell, and the rows' open
    /// queries for the Query chip — and the Principal filter's one list.
    /// </summary>
    private const int InboxListCommands = 12;

    /// <summary>
    /// The Inbox list reads nothing once per row: the same request over six
    /// messages sends the same commands as over three. Every message is
    /// retained, classified and linked to a Case, so each row carries the
    /// facts the list looks up for it.
    /// </summary>
    [Fact]
    public async Task TheInboxListSendsTheSameStatementsForSixMessagesAsForThree()
    {
        var counter = new SqlStatementCounter();
        using var factory = new IntakeWebApplicationFactory(
            "Development", true, useIntegrationTestAuthentication: true, commandInterceptor: counter);
        var selectedId = (await SeedAcceptedMessagesAsync(
            factory, FirstMailboxId, FirstMailboxAddress, count: 3))[0];
        using var client = IntakeWebDriver.CreateClient(factory);
        var route = $"/Inbox?selected={selectedId:D}";
        // The first request pays one-off work; the counts are later ones.
        _ = await GetHtmlAsync(client, route);

        counter.Reset();
        _ = await GetHtmlAsync(client, route);
        var withThreeMessages = counter.Count;
        var withThreeDescription = counter.Describe();

        // Three more messages, in the second mailbox, same request.
        _ = await SeedAcceptedMessagesAsync(
            factory, SecondMailboxId, SecondMailboxAddress, count: 3);
        counter.Reset();
        var html = await GetHtmlAsync(client, route);
        var withSixMessages = counter.Count;
        var withSixDescription = counter.Describe();

        Assert.True(withThreeMessages > 0, "The interceptor observed no commands at all.");
        for (var index = 0; index < 3; index++)
        {
            Assert.Contains($"Message {index} from {SecondMailboxId}", html, StringComparison.Ordinal);
        }

        Assert.True(
            withThreeMessages == withSixMessages,
            $"The Inbox list grew with the messages: {withThreeMessages} commands for three and {withSixMessages} for six."
            + Environment.NewLine + "Three messages:" + Environment.NewLine + withThreeDescription
            + Environment.NewLine + "Six messages:" + Environment.NewLine + withSixDescription);
    }

    /// <summary>
    /// The Case / PO picker's search reads each destination's workflow state,
    /// version, archived flag and Triage version from the search rows
    /// themselves: no statement reads the workflow or Triage table without the
    /// Case search's own join.
    /// </summary>
    [Fact]
    public async Task TheCaseOptionsSearchReadsNoWorkflowOrTriageRowOfItsOwn()
    {
        var counter = new SqlStatementCounter();
        using var factory = new IntakeWebApplicationFactory(
            "Development", true, useIntegrationTestAuthentication: true, commandInterceptor: counter);
        var messageId = Assert.Single(await SeedAsync(
            factory, FirstMailboxId, FirstMailboxAddress, count: 1));
        await StoreClassificationAsync(factory, FirstMailboxId, FirstMailboxId + "-0");
        var receiptId = await ReceiptIdAsync(factory, FirstMailboxId, FirstMailboxId + "-0");
        _ = await ImageIntakeTestData.SeedCaseAsync(
            factory.Services, receiptId, "MAIL35001", nameof(CaseLifecycleState.Review));
        using var client = IntakeWebDriver.CreateClient(factory);
        var route = $"/Inbox/{messageId:D}?handler=LinkCaseOptions&q=MAIL35001";
        // The first request pays one-off work; the count is the second.
        _ = await client.GetAsync(route);

        counter.Reset();
        using var options = await client.GetAsync(route);
        Assert.Equal(HttpStatusCode.OK, options.StatusCode);
        Assert.Contains("value=\"MAIL35001\"", await options.Content.ReadAsStringAsync(), StringComparison.Ordinal);

        var ownReads = counter.CountMentioning("[CaseWorkflows]", without: "[Cases]")
            + counter.CountMentioning("[Triage]", without: "[Cases]");
        Assert.True(
            ownReads == 0,
            $"The Case options search sent {ownReads} workflow or Triage statements of its own."
            + Environment.NewLine + counter.Describe());
    }

    [Fact]
    public async Task ExactMessageCanBeLinkedUnlinkedAndLinkedToAReplacementInOneStepEach()
    {
        using var factory = new IntakeWebApplicationFactory(useIntegrationTestAuthentication: true);
        var messageId = Assert.Single(await SeedAsync(
            factory, FirstMailboxId, FirstMailboxAddress, count: 1));
        await StoreClassificationAsync(factory, FirstMailboxId, FirstMailboxId + "-0");
        _ = Assert.Single(await SeedAsync(
            factory, SecondMailboxId, SecondMailboxAddress, count: 1));
        await StoreClassificationAsync(factory, SecondMailboxId, SecondMailboxId + "-0");
        var receiptId = await ReceiptIdAsync(factory, FirstMailboxId, FirstMailboxId + "-0");
        var replacementOriginId = await ReceiptIdAsync(factory, SecondMailboxId, SecondMailboxId + "-0");
        var firstCaseId = await ImageIntakeTestData.SeedCaseAsync(
            factory.Services, receiptId, "MAIL31001", nameof(Pegasus.Core.Workflow.CaseLifecycleState.Review));
        var replacementCaseId = await ImageIntakeTestData.SeedCaseAsync(
            factory.Services, replacementOriginId, "MAIL31002", nameof(Pegasus.Core.Workflow.CaseLifecycleState.Review));
        using var client = IntakeWebDriver.CreateClient(factory);

        // The record carries the Case / PO picker and its Link to Case button; typing
        // fetches the Cases the receipt may be linked to, and choosing one writes nothing.
        var record = await GetHtmlAsync(
            client,
            $"/Inbox/{messageId:D}?mailbox={FirstMailboxFilter}&pageNumber=2");
        Assert.Contains($">{OperatorLabels.Inbox.LinkToCase}</button>", record, StringComparison.Ordinal);
        Assert.Contains(
            $"data-case-picker-url=\"/Inbox/{messageId:D}?handler=LinkCaseOptions\"",
            record,
            StringComparison.Ordinal);
        using (var options = await client.GetAsync($"/Inbox/{messageId:D}?handler=LinkCaseOptions&q=MAIL31001"))
        {
            Assert.Equal(HttpStatusCode.OK, options.StatusCode);
            var optionsHtml = await options.Content.ReadAsStringAsync();
            Assert.Contains("role=\"listbox\"", optionsHtml, StringComparison.Ordinal);
            Assert.Contains("value=\"MAIL31001\"", optionsHtml, StringComparison.Ordinal);
        }
        await AssertAssociationStateAsync(factory, receiptId, expectedCaseId: null, expectedHistoryCount: 0);

        // One POST: the Case / PO and the reason arrive together.
        var linkSubmission = DialogSubmission(
            record,
            "LinkCase",
            "The retained message names this exact Case/PO.",
            "MAIL31001");
        using var link = await client.PostAsync(
            linkSubmission.Action,
            new FormUrlEncodedContent(linkSubmission.Fields));
        Assert.Equal(HttpStatusCode.Redirect, link.StatusCode);
        Assert.Contains($"mailbox={FirstMailboxFilter}", link.Headers.Location!.ToString(), StringComparison.Ordinal);
        Assert.Contains("pageNumber=2", link.Headers.Location.ToString(), StringComparison.Ordinal);

        var linked = await GetHtmlAsync(client, link.Headers.Location.ToString());
        Assert.Contains("Message linked to the confirmed case.", linked, StringComparison.Ordinal);
        Assert.Contains($">{OperatorLabels.Inbox.Unlink}</button>", linked, StringComparison.Ordinal);
        Assert.Contains($">{OperatorLabels.Inbox.Change}</button>", linked, StringComparison.Ordinal);
        Assert.Contains($">{OperatorLabels.Inbox.ChangeLinkedCase}</h2>", linked, StringComparison.Ordinal);
        Assert.Contains("data-mail-change-case", linked, StringComparison.Ordinal);
        // The links land on the Case page with its dialog drawn open, as Tasks does.
        Assert.Contains("dialog=hold", linked, StringComparison.Ordinal);
        Assert.Contains("dialog=close", linked, StringComparison.Ordinal);
        Assert.DoesNotContain("handler=OpenQuery", linked, StringComparison.Ordinal);
        await AssertAssociationStateAsync(factory, receiptId, firstCaseId, expectedHistoryCount: 1);

        // The same post again finds the receipt moved on and writes nothing.
        using (var linkReplay = await client.PostAsync(
            linkSubmission.Action,
            new FormUrlEncodedContent(linkSubmission.Fields)))
        {
            Assert.Equal(HttpStatusCode.OK, linkReplay.StatusCode);
            Assert.Contains(
                "The message or case changed. Reload it, review the current target, and try again.",
                await linkReplay.Content.ReadAsStringAsync(),
                StringComparison.Ordinal);
        }
        await AssertAssociationStateAsync(factory, receiptId, firstCaseId, expectedHistoryCount: 1);

        var unlinkSubmission = DialogSubmission(
            linked,
            "UnlinkCase",
            "The message belongs to a different Case/PO.");
        using var unlink = await client.PostAsync(
            unlinkSubmission.Action,
            new FormUrlEncodedContent(unlinkSubmission.Fields));
        Assert.Equal(HttpStatusCode.Redirect, unlink.StatusCode);

        var unlinked = await GetHtmlAsync(client, unlink.Headers.Location!.ToString());
        Assert.Contains("Message unlinked from the confirmed case.", unlinked, StringComparison.Ordinal);
        Assert.Contains($">{OperatorLabels.Inbox.LinkToCase}</button>", unlinked, StringComparison.Ordinal);

        using (var unlinkReplay = await client.PostAsync(
            unlinkSubmission.Action,
            new FormUrlEncodedContent(unlinkSubmission.Fields)))
        {
            Assert.Equal(HttpStatusCode.OK, unlinkReplay.StatusCode);
        }
        await AssertAssociationStateAsync(factory, receiptId, expectedCaseId: null, expectedHistoryCount: 2);

        var replacement = await GetHtmlAsync(client, $"/Inbox/{messageId:D}");
        var relinkSubmission = DialogSubmission(
            replacement,
            "LinkCase",
            "The replacement Case/PO was separately searched and confirmed.",
            "MAIL31002");
        using var relink = await client.PostAsync(
            relinkSubmission.Action,
            new FormUrlEncodedContent(relinkSubmission.Fields));
        Assert.Equal(HttpStatusCode.Redirect, relink.StatusCode);

        await using var scope = factory.Services.CreateAsyncScope();
        var contextFactory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>();
        await using var context = await contextFactory.CreateDbContextAsync();
        var association = await context.IntakeManualAssociations.SingleAsync(item => item.IntakeReceiptId == receiptId);
        Assert.True(association.IsActive);
        Assert.Equal(replacementCaseId, association.CaseId);
        Assert.Equal(3, await context.IntakeMutationHistory.CountAsync(item => item.IntakeReceiptId == receiptId));
        Assert.Null((await context.CaseWorkflows.SingleAsync(item => item.CaseId == firstCaseId)).EditLeaseToken);
        Assert.Null((await context.CaseWorkflows.SingleAsync(item => item.CaseId == replacementCaseId)).EditLeaseToken);
    }

    /// <summary>
    /// Change linked Case (v41 I9, I13) is the existing Unlink and the existing
    /// Link to Case in one post with one reason: two history entries, each under
    /// its own edit authority. A Case / PO that names no Case, or a Case a
    /// colleague is editing, stops it before anything is unlinked.
    /// </summary>
    [Fact]
    public async Task ChangeLinkedCaseUnlinksAndLinksInOnePostWithOneReasonAndTwoHistoryEntries()
    {
        using var factory = new IntakeWebApplicationFactory(useIntegrationTestAuthentication: true);
        var messageId = Assert.Single(await SeedAsync(
            factory, FirstMailboxId, FirstMailboxAddress, count: 1));
        await StoreClassificationAsync(factory, FirstMailboxId, FirstMailboxId + "-0");
        _ = Assert.Single(await SeedAsync(
            factory, SecondMailboxId, SecondMailboxAddress, count: 1));
        await StoreClassificationAsync(factory, SecondMailboxId, SecondMailboxId + "-0");
        var receiptId = await ReceiptIdAsync(factory, FirstMailboxId, FirstMailboxId + "-0");
        var otherOriginId = await ReceiptIdAsync(factory, SecondMailboxId, SecondMailboxId + "-0");
        var firstCaseId = await ImageIntakeTestData.SeedCaseAsync(
            factory.Services, receiptId, "MAIL33001", nameof(CaseLifecycleState.Review));
        var newCaseId = await ImageIntakeTestData.SeedCaseAsync(
            factory.Services, otherOriginId, "MAIL33002", nameof(CaseLifecycleState.Review));
        using var client = IntakeWebDriver.CreateClient(factory);

        var record = await GetHtmlAsync(client, $"/Inbox/{messageId:D}");
        var link = DialogSubmission(record, "LinkCase", "The message names this Case/PO.", "MAIL33001");
        using (var linked = await client.PostAsync(link.Action, new FormUrlEncodedContent(link.Fields)))
        {
            Assert.Equal(HttpStatusCode.Redirect, linked.StatusCode);
        }
        await AssertAssociationStateAsync(factory, receiptId, firstCaseId, expectedHistoryCount: 1);

        var page = await GetHtmlAsync(client, $"/Inbox/{messageId:D}");

        // A reference that names no Case is refused before the message is unlinked.
        var unknown = DialogSubmission(page, "ChangeLinkedCase", "Moved to the right Case.", "NO-SUCH-CASE");
        using (var refused = await client.PostAsync(unknown.Action, new FormUrlEncodedContent(unknown.Fields)))
        {
            Assert.Equal(HttpStatusCode.OK, refused.StatusCode);
            Assert.Contains(
                "Choose one Case by its Case / PO reference.",
                await refused.Content.ReadAsStringAsync(),
                StringComparison.Ordinal);
        }
        await AssertAssociationStateAsync(factory, receiptId, firstCaseId, expectedHistoryCount: 1);

        // A colleague is editing the new Case: its authority is claimed before the
        // message is unlinked, so the message stays linked to the first Case.
        await using (var colleagueScope = factory.Services.CreateAsyncScope())
        {
            var colleague = ActionActor.Staff(Guid.NewGuid(), [StaffRole.Administrator]);
            var held = await colleagueScope.ServiceProvider
                .GetRequiredService<CaseEditLeases>()
                .ClaimAsync(
                    new(newCaseId, 0, colleague, $"mail-test-colleague:{Guid.NewGuid():N}"),
                    CancellationToken.None);
            var busy = DialogSubmission(page, "ChangeLinkedCase", "Moved to the right Case.", "MAIL33002");
            using (var refusedBusy = await client.PostAsync(busy.Action, new FormUrlEncodedContent(busy.Fields)))
            {
                Assert.Equal(HttpStatusCode.OK, refusedBusy.StatusCode);
                Assert.Contains(
                    "This case is currently being edited. Reload and try again later.",
                    await refusedBusy.Content.ReadAsStringAsync(),
                    StringComparison.Ordinal);
            }
            await AssertAssociationStateAsync(factory, receiptId, firstCaseId, expectedHistoryCount: 1);
            Assert.Null(await CaseLeaseTokenAsync(factory, firstCaseId));
            await colleagueScope.ServiceProvider
                .GetRequiredService<CaseEditLeases>()
                .ReleaseAsync(
                    new(newCaseId, colleague, $"mail-test-colleague-release:{Guid.NewGuid():N}", held.Token),
                    CancellationToken.None);
        }

        // The record is drawn again, so the retry carries fresh confirmation keys.
        var change = DialogSubmission(
            await GetHtmlAsync(client, $"/Inbox/{messageId:D}"),
            "ChangeLinkedCase",
            "Moved to the right Case.",
            "MAIL33002");
        using (var changed = await client.PostAsync(change.Action, new FormUrlEncodedContent(change.Fields)))
        {
            Assert.Equal(HttpStatusCode.Redirect, changed.StatusCode);
        }

        await AssertAssociationStateAsync(factory, receiptId, newCaseId, expectedHistoryCount: 3);
        await using var scope = factory.Services.CreateAsyncScope();
        var contextFactory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>();
        await using var context = await contextFactory.CreateDbContextAsync();
        Assert.Null((await context.CaseWorkflows.SingleAsync(item => item.CaseId == firstCaseId)).EditLeaseToken);
        Assert.Null((await context.CaseWorkflows.SingleAsync(item => item.CaseId == newCaseId)).EditLeaseToken);
    }

    /// <summary>
    /// A linked message's Case / PO picker lists Cases (v41 I13): typing finds
    /// another Case, never the one the message is linked to, and the reason
    /// dialog then re-links the message to the chosen Case in one step.
    /// </summary>
    [Fact]
    public async Task ALinkedMessagesPickerListsCasesAndChangeLinkedCaseRelinksItInOneStep()
    {
        using var factory = new IntakeWebApplicationFactory(useIntegrationTestAuthentication: true);
        var messageId = Assert.Single(await SeedAsync(
            factory, FirstMailboxId, FirstMailboxAddress, count: 1));
        await StoreClassificationAsync(factory, FirstMailboxId, FirstMailboxId + "-0");
        _ = Assert.Single(await SeedAsync(
            factory, SecondMailboxId, SecondMailboxAddress, count: 1));
        await StoreClassificationAsync(factory, SecondMailboxId, SecondMailboxId + "-0");
        var receiptId = await ReceiptIdAsync(factory, FirstMailboxId, FirstMailboxId + "-0");
        var otherOriginId = await ReceiptIdAsync(factory, SecondMailboxId, SecondMailboxId + "-0");
        var firstCaseId = await ImageIntakeTestData.SeedCaseAsync(
            factory.Services, receiptId, "MAIL34001", nameof(CaseLifecycleState.Review));
        var newCaseId = await ImageIntakeTestData.SeedCaseAsync(
            factory.Services, otherOriginId, "MAIL34002", nameof(CaseLifecycleState.Review));
        using var client = IntakeWebDriver.CreateClient(factory);

        var link = DialogSubmission(
            await GetHtmlAsync(client, $"/Inbox/{messageId:D}"),
            "LinkCase",
            "The message names this Case/PO.",
            "MAIL34001");
        using (var linked = await client.PostAsync(link.Action, new FormUrlEncodedContent(link.Fields)))
        {
            Assert.Equal(HttpStatusCode.Redirect, linked.StatusCode);
        }
        await AssertAssociationStateAsync(factory, receiptId, firstCaseId, expectedHistoryCount: 1);

        // The linked record's picker belongs to the Change linked Case dialog; typing lists another Case.
        var page = await GetHtmlAsync(client, $"/Inbox/{messageId:D}");
        var changeDialog = Between(page, "id=\"changeLinkedCaseDialog\"", "</form>");
        Assert.Contains("id=\"changeLinkedCaseDialog_casePo\" name=\"caseReference\"", changeDialog, StringComparison.Ordinal);
        Assert.DoesNotContain("name=\"caseReference\"", Between(page, "data-mail-settings", "</details>"), StringComparison.Ordinal);
        using (var options = await client.GetAsync($"/Inbox/{messageId:D}?handler=LinkCaseOptions&q=MAIL34002"))
        {
            Assert.Equal(HttpStatusCode.OK, options.StatusCode);
            var optionsHtml = await options.Content.ReadAsStringAsync();
            Assert.Contains("role=\"listbox\"", optionsHtml, StringComparison.Ordinal);
            Assert.Contains("value=\"MAIL34002\"", optionsHtml, StringComparison.Ordinal);
        }
        // The Case the message is linked to is not offered as the Case to change to.
        using (var own = await client.GetAsync($"/Inbox/{messageId:D}?handler=LinkCaseOptions&q=MAIL34001"))
        {
            Assert.Equal(HttpStatusCode.OK, own.StatusCode);
            Assert.DoesNotContain("value=\"MAIL34001\"", await own.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        }
        await AssertAssociationStateAsync(factory, receiptId, firstCaseId, expectedHistoryCount: 1);

        // Choosing the option only fills the field; the reason dialog's one post re-links.
        var change = DialogSubmission(page, "ChangeLinkedCase", "Moved to the right Case.", "MAIL34002");
        using (var changed = await client.PostAsync(change.Action, new FormUrlEncodedContent(change.Fields)))
        {
            Assert.Equal(HttpStatusCode.Redirect, changed.StatusCode);
        }
        await AssertAssociationStateAsync(factory, receiptId, newCaseId, expectedHistoryCount: 3);
    }

    /// <summary>
    /// Automatic association links a message without asking its decision, so a
    /// linked message can carry one that leaves nothing to link (Unsupported). It
    /// is offered no Change linked Case, and a post that names a Case anyway is
    /// refused with Core's sentence before the new Case is claimed or the
    /// message is unlinked: it stays linked and its Case is not cancelled.
    /// </summary>
    [Fact]
    public async Task ALinkedMessageWhoseDecisionCannotBeLinkedOffersNoChangeAndARefusedPostWritesNothing()
    {
        using var factory = new IntakeWebApplicationFactory(useIntegrationTestAuthentication: true);
        var messageId = Assert.Single(await SeedAsync(
            factory, FirstMailboxId, FirstMailboxAddress, count: 1));
        await StoreOutcomeReceiptAsync(
            factory, FirstMailboxId, FirstMailboxId + "-0", IntakeDecision.Unsupported);
        _ = Assert.Single(await SeedAsync(
            factory, SecondMailboxId, SecondMailboxAddress, count: 1));
        await StoreClassificationAsync(factory, SecondMailboxId, SecondMailboxId + "-0");
        var receiptId = await ReceiptIdAsync(factory, FirstMailboxId, FirstMailboxId + "-0");
        var otherOriginId = await ReceiptIdAsync(factory, SecondMailboxId, SecondMailboxId + "-0");
        var linkedCaseId = await ImageIntakeTestData.SeedCaseAsync(
            factory.Services, receiptId, "MAIL35001", nameof(CaseLifecycleState.Review));
        var otherCaseId = await ImageIntakeTestData.SeedCaseAsync(
            factory.Services, otherOriginId, "MAIL35002", nameof(CaseLifecycleState.Review));
        await MailboxIntakeTestData.LinkReceiptAsync(factory.Services, receiptId, linkedCaseId);
        using var client = IntakeWebDriver.CreateClient(factory);

        var page = await GetHtmlAsync(client, $"/Inbox/{messageId:D}");
        Assert.Contains($">{OperatorLabels.Inbox.Unlink}</button>", page, StringComparison.Ordinal);
        Assert.DoesNotContain($">{OperatorLabels.Inbox.Change}</button>", page, StringComparison.Ordinal);
        Assert.DoesNotContain("changeLinkedCaseDialog", page, StringComparison.Ordinal);

        // A stale page or another client can still post it: the Unlink dialog's
        // keys, to the Change handler, with the Case typed.
        var unlink = DialogSubmission(page, "UnlinkCase", "Moved to the right Case.");
        var change = new AssociationPost(
            unlink.Action.Replace("handler=UnlinkCase", "handler=ChangeLinkedCase", StringComparison.Ordinal),
            new(unlink.Fields)
            {
                ["caseReference"] = "MAIL35002",
                ["linkLeaseOperationKey"] = Guid.NewGuid().ToString("N"),
                ["linkOperationKey"] = Guid.NewGuid().ToString("D")
            });
        using (var refused = await client.PostAsync(change.Action, new FormUrlEncodedContent(change.Fields)))
        {
            Assert.Equal(HttpStatusCode.OK, refused.StatusCode);
            Assert.Contains(
                OperatorLabels.IntakeCannotBecomeCaseReason(IntakeDecision.Unsupported),
                await refused.Content.ReadAsStringAsync(),
                StringComparison.Ordinal);
        }

        await AssertAssociationStateAsync(factory, receiptId, linkedCaseId, expectedHistoryCount: 0);
        Assert.Equal(CaseLifecycleState.Review, await ReadCaseStateAsync(factory.Services, linkedCaseId));
        Assert.Null(await CaseLeaseTokenAsync(factory, linkedCaseId));
        Assert.Null(await CaseLeaseTokenAsync(factory, otherCaseId));
    }

    /// <summary>
    /// The same decision on a message no Case holds: Link to Case, its reason
    /// dialog and the Case / PO picker are not drawn, and a post that names a
    /// Case anyway is refused with Core's sentence before any Case is searched
    /// or claimed, leaving the message unlinked.
    /// </summary>
    [Fact]
    public async Task AnUnlinkedMessageWhoseDecisionCannotBeLinkedOffersNoLinkAndARefusedPostWritesNothing()
    {
        using var factory = new IntakeWebApplicationFactory(useIntegrationTestAuthentication: true);
        var messageId = Assert.Single(await SeedAsync(
            factory, FirstMailboxId, FirstMailboxAddress, count: 1));
        await StoreOutcomeReceiptAsync(
            factory, FirstMailboxId, FirstMailboxId + "-0", IntakeDecision.Unsupported);
        _ = Assert.Single(await SeedAsync(
            factory, SecondMailboxId, SecondMailboxAddress, count: 1));
        await StoreClassificationAsync(factory, SecondMailboxId, SecondMailboxId + "-0");
        var receiptId = await ReceiptIdAsync(factory, FirstMailboxId, FirstMailboxId + "-0");
        var otherOriginId = await ReceiptIdAsync(factory, SecondMailboxId, SecondMailboxId + "-0");
        var otherCaseId = await ImageIntakeTestData.SeedCaseAsync(
            factory.Services, otherOriginId, "MAIL36001", nameof(CaseLifecycleState.Review));
        using var client = IntakeWebDriver.CreateClient(factory);

        var page = await GetHtmlAsync(client, $"/Inbox/{messageId:D}");
        Assert.DoesNotContain($">{OperatorLabels.Inbox.LinkToCase}</button>", page, StringComparison.Ordinal);
        Assert.DoesNotContain("linkCaseDialog", page, StringComparison.Ordinal);
        Assert.DoesNotContain("name=\"caseReference\"", page, StringComparison.Ordinal);

        // A stale page or another client can still post it: the dialog's keys, with the Case typed.
        long receiptVersion;
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var contextFactory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>();
            await using var context = await contextFactory.CreateDbContextAsync();
            receiptVersion = await context.IntakeReceipts
                .Where(item => item.Id == receiptId)
                .Select(item => item.Version)
                .SingleAsync();
        }
        using (var refused = await client.PostAsync(
            $"/Inbox/{messageId:D}?handler=LinkCase",
            new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["__RequestVerificationToken"] = AntiforgeryToken(page),
                ["expectedIntakeVersion"] = receiptVersion.ToString(System.Globalization.CultureInfo.InvariantCulture),
                ["leaseOperationKey"] = Guid.NewGuid().ToString("N"),
                ["operationKey"] = Guid.NewGuid().ToString("D"),
                ["Reason"] = "The message names this Case/PO.",
                ["caseReference"] = "MAIL36001"
            })))
        {
            Assert.Equal(HttpStatusCode.OK, refused.StatusCode);
            Assert.Contains(
                OperatorLabels.IntakeCannotBecomeCaseReason(IntakeDecision.Unsupported),
                await refused.Content.ReadAsStringAsync(),
                StringComparison.Ordinal);
        }

        await AssertAssociationStateAsync(factory, receiptId, expectedCaseId: null, expectedHistoryCount: 0);
        Assert.Null(await CaseLeaseTokenAsync(factory, otherCaseId));
    }

    [Fact]
    public async Task LinkedPostReportMessageCreatesAQueryResponseJobFromTheRecord()
    {
        using var factory = new IntakeWebApplicationFactory(useIntegrationTestAuthentication: true);
        using var client = IntakeWebDriver.CreateClient(factory);
        var (messageId, caseId, linked) = await SeedLinkedPostReportQueryAsync(factory, client);
        Assert.Contains("handler=MarkQueryDone", linked, StringComparison.Ordinal);
        Assert.Contains(OperatorLabels.StaffMail.MarkQueryDone, linked, StringComparison.Ordinal);
        Assert.DoesNotContain("data-mail-change-case", linked, StringComparison.Ordinal);
        Assert.Contains("handler=CreateQueryResponse", linked, StringComparison.Ordinal);
        Assert.Contains($">{OperatorLabels.QueryResponseJobs.Create}</span>", linked, StringComparison.Ordinal);
        var createForm = AssociationForm(linked, "CreateQueryResponse");
        using var create = await client.PostAsync(
            AssociationAction(createForm, "CreateQueryResponse"),
            new FormUrlEncodedContent(HiddenFields(createForm)));
        Assert.Equal(HttpStatusCode.Redirect, create.StatusCode);

        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var jobs = await scope.ServiceProvider
                .GetRequiredService<IAiJobQueries>()
                .ListOpenForSubjectAsync(caseId, CancellationToken.None);
            var job = Assert.Single(jobs);
            Assert.Equal(AiJobKind.QueryResponse, job.Kind);
            Assert.Equal(AiJobSubjectKind.Case, job.SubjectKind);
            Assert.Equal(caseId, job.SubjectId);
            Assert.Equal("AUTO14001", job.SubjectReference);
            Assert.Equal(messageId.ToString("D"), job.Instruction);
            Assert.Equal(ActorKind.Staff, job.CreatedByKind);
            Assert.Equal(DevelopmentOfflineIdentity.AdministratorId.ToString("D"), job.CreatedBy);
            Assert.Equal(AiJobState.Queued, job.State);
        }

        var rendered = await GetHtmlAsync(client, create.Headers.Location!.ToString());
        Assert.Contains(OperatorLabels.QueryResponseJobs.Created, rendered, StringComparison.Ordinal);

        // The foot reads the live job in place of the start button.
        Guid jobId;
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            jobId = Assert.Single(await scope.ServiceProvider
                .GetRequiredService<IAiJobQueries>()
                .ListOpenForSubjectAsync(caseId, CancellationToken.None)).JobId;
        }
        Assert.DoesNotContain("handler=CreateQueryResponse", rendered, StringComparison.Ordinal);
        Assert.Contains($"data-query-ai-pending=\"{jobId:D}\"", rendered, StringComparison.Ordinal);
        Assert.Contains("Queued</span>", Between(rendered, $"data-query-ai-pending=\"{jobId:D}\"", "</span>") + "</span>", StringComparison.Ordinal);

        await WriteDraftReplyAsync(factory, jobId, messageId, "Dear Ms Patel, thank you for your e-mail.");
        // Without staff mail the draft is reported as ready; the composer is not offered.
        var ready = await GetHtmlAsync(client, $"/Inbox/{messageId:D}");
        Assert.Contains($"data-query-ai-pending=\"{jobId:D}\"", ready, StringComparison.Ordinal);
        Assert.Contains("Draft ready</span>", Between(ready, $"data-query-ai-pending=\"{jobId:D}\"", "</span>") + "</span>", StringComparison.Ordinal);
        Assert.DoesNotContain("data-query-ai-draft=", ready, StringComparison.Ordinal);
    }

    /// <summary>
    /// One retained message whose classification opens a query, linked by
    /// staff to a Report sent Case: the Query response job's source.
    /// </summary>
    private static async Task<(Guid MessageId, Guid CaseId, string Linked)> SeedLinkedPostReportQueryAsync(
        IntakeWebApplicationFactory factory, HttpClient client)
    {
        var messageId = Assert.Single(await SeedAsync(
            factory, FirstMailboxId, FirstMailboxAddress, count: 1));
        await StoreMailClassificationAsync(
            factory,
            FirstMailboxId,
            FirstMailboxId + "-0",
            MailClassificationResult.Unclassified(
                [],
                "Matched query criteria.",
                "principal_mail_classification",
                4,
                opensQuery: true));
        var receiptId = await ReceiptIdAsync(factory, FirstMailboxId, FirstMailboxId + "-0");
        var caseId = await ImageIntakeTestData.SeedCaseAsync(
            factory.Services,
            receiptId,
            "AUTO14001",
            nameof(CaseLifecycleState.ReportSent));

        var linked = await LinkThroughTheRecordAsync(
            client, messageId, "AUTO14001", "The retained post-report query names this Case/PO.");
        return (messageId, caseId, linked);
    }

    /// <summary>
    /// Links a message to a Case in one step, as the record's Link to Case does
    /// (v41 I13): the Case / PO and the reason in one post. Returns the record it lands on.
    /// </summary>
    private static async Task<string> LinkThroughTheRecordAsync(
        HttpClient client,
        Guid messageId,
        string caseReference,
        string reason,
        string context = "")
    {
        var record = await GetHtmlAsync(client, $"/Inbox/{messageId:D}{context}");
        var submission = DialogSubmission(record, "LinkCase", reason, caseReference);
        using var link = await client.PostAsync(
            submission.Action,
            new FormUrlEncodedContent(submission.Fields));
        Assert.Equal(HttpStatusCode.Redirect, link.StatusCode);
        return await GetHtmlAsync(client, link.Headers.Location!.ToString());
    }

    /// <summary>The external client takes the job and writes its draft reply, as the Automation Actor's tools do.</summary>
    private static async Task WriteDraftReplyAsync(
        IntakeWebApplicationFactory factory, Guid jobId, Guid messageId, string text)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<IAiJobStore>();
        // The lease is read against the host's clock, which the test host fixes.
        var now = scope.ServiceProvider.GetRequiredService<TimeProvider>().GetUtcNow();
        var client = ActionActor.Automation("draft-client");
        var job = (await store.GetAsync(jobId, CancellationToken.None))!;
        var taken = await store.TransitionAsync(
            new AiJobTransition(
                job.JobId, job.Version, AiJobState.Taken, client, $"mcp:{Guid.NewGuid():N}",
                LeaseExpiresAtUtc: now + AiJobPolicy.LeaseDuration),
            CancellationToken.None);
        await store.TransitionAsync(
            new AiJobTransition(
                taken.JobId, taken.Version, AiJobState.DraftReady, client, $"mcp:{Guid.NewGuid():N}",
                Result: new AiJobResult(AiJobResultKind.DraftReply, messageId.ToString("D"), text)),
            CancellationToken.None);
    }

    [Fact]
    public async Task QueryResponsePostRefusesAMessageOutsideTheLinkedPostReportSource()
    {
        using var factory = new IntakeWebApplicationFactory(useIntegrationTestAuthentication: true);
        var messageId = Assert.Single(await SeedAsync(
            factory, FirstMailboxId, FirstMailboxAddress, count: 1));
        using var client = IntakeWebDriver.CreateClient(factory);
        var page = await GetHtmlAsync(client, $"/Inbox/{messageId:D}");

        Assert.DoesNotContain("handler=CreateQueryResponse", page, StringComparison.Ordinal);
        using var response = await client.PostAsync(
            $"/Inbox/{messageId:D}?handler=CreateQueryResponse",
            new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["__RequestVerificationToken"] = AntiforgeryToken(page),
                ["operationKey"] = $"query-response:{Guid.NewGuid():N}"
            }));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains(
            "This message is not a linked post-report message.",
            await response.Content.ReadAsStringAsync(),
            StringComparison.Ordinal);
        await using var scope = factory.Services.CreateAsyncScope();
        var contextFactory = scope.ServiceProvider
            .GetRequiredService<IDbContextFactory<PegasusDbContext>>();
        await using var context = await contextFactory.CreateDbContextAsync();
        Assert.Empty(await context.AiJobs.ToListAsync());
    }

    [Fact]
    public async Task AssociationPostRefusesRolelessAndStaleReviewedStateWithoutWriting()
    {
        using var factory = new IntakeWebApplicationFactory(useIntegrationTestAuthentication: true);
        var messageId = Assert.Single(await SeedAsync(
            factory, FirstMailboxId, FirstMailboxAddress, count: 1));
        await StoreClassificationAsync(factory, FirstMailboxId, FirstMailboxId + "-0");
        var receiptId = await ReceiptIdAsync(factory, FirstMailboxId, FirstMailboxId + "-0");
        var caseId = await ImageIntakeTestData.SeedCaseAsync(
            factory.Services, receiptId, "MAIL31999", nameof(Pegasus.Core.Workflow.CaseLifecycleState.Review));
        using var client = IntakeWebDriver.CreateClient(factory);
        var record = await GetHtmlAsync(client, $"/Inbox/{messageId:D}");
        var submission = DialogSubmission(
            record,
            "LinkCase",
            "Reviewed exact retained-message evidence.",
            "MAIL31999");
        using var rolelessRequest = new HttpRequestMessage(HttpMethod.Post, submission.Action)
        {
            Content = new FormUrlEncodedContent(submission.Fields)
        };
        rolelessRequest.Headers.Add("X-Test-Roleless", "1");
        using var roleless = await client.SendAsync(rolelessRequest);
        Assert.Equal(HttpStatusCode.Forbidden, roleless.StatusCode);

        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var contextFactory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>();
            await using var context = await contextFactory.CreateDbContextAsync();
            await context.IntakeReceipts
                .Where(item => item.Id == receiptId)
                .ExecuteUpdateAsync(update => update.SetProperty(item => item.Version, item => item.Version + 1));
        }

        using var stale = await client.PostAsync(
            submission.Action,
            new FormUrlEncodedContent(submission.Fields));
        Assert.Equal(HttpStatusCode.OK, stale.StatusCode);
        Assert.Contains(
            "The message or case changed. Reload it, review the current target, and try again.",
            await stale.Content.ReadAsStringAsync(),
            StringComparison.Ordinal);

        await using var verificationScope = factory.Services.CreateAsyncScope();
        var verificationFactory = verificationScope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>();
        await using var verification = await verificationFactory.CreateDbContextAsync();
        Assert.Empty(await verification.IntakeManualAssociations.Where(item => item.IntakeReceiptId == receiptId).ToListAsync());
        Assert.Empty(await verification.IntakeMutationHistory.Where(item => item.IntakeReceiptId == receiptId).ToListAsync());
        Assert.Null((await verification.CaseWorkflows.SingleAsync(item => item.CaseId == caseId)).EditLeaseToken);

        var actor = ActionActor.Staff(
            DevelopmentOfflineIdentity.AdministratorId,
            [StaffRole.Administrator]);
        var retryLease = await verificationScope.ServiceProvider
            .GetRequiredService<CaseEditLeases>()
            .ClaimAsync(
                new(caseId, 0, actor, $"mail-test-retry:{Guid.NewGuid():N}"),
                CancellationToken.None);
        Assert.Equal(caseId, retryLease.CaseId);
    }

    [Fact]
    public async Task AnAssociationPostNamesItsMessageItsVersionAndItsAction()
    {
        using var factory = new IntakeWebApplicationFactory(useIntegrationTestAuthentication: true);
        _ = await SeedAsync(factory, FirstMailboxId, FirstMailboxAddress, count: 2);
        await StoreClassificationAsync(factory, FirstMailboxId, FirstMailboxId + "-0");
        await StoreClassificationAsync(factory, FirstMailboxId, FirstMailboxId + "-1");
        var messageA = await MessageIdAsync(factory, FirstMailboxId, FirstMailboxId + "-0");
        var messageB = await MessageIdAsync(factory, FirstMailboxId, FirstMailboxId + "-1");
        var receiptA = await ReceiptIdAsync(factory, FirstMailboxId, FirstMailboxId + "-0");
        var receiptB = await ReceiptIdAsync(factory, FirstMailboxId, FirstMailboxId + "-1");
        var caseId = await ImageIntakeTestData.SeedCaseAsync(
            factory.Services, receiptA, "MAIL-BIND", nameof(CaseLifecycleState.Review));
        using var client = IntakeWebDriver.CreateClient(factory);

        var recordA = await GetHtmlAsync(client, $"/Inbox/{messageA:D}");
        var linkA = DialogSubmission(
            recordA,
            "LinkCase",
            "The exact retained message belongs to this Case/PO.",
            "MAIL-BIND");

        // Message B stands at another version, so A's confirmation moved onto B writes nothing.
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var contextFactory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>();
            await using var context = await contextFactory.CreateDbContextAsync();
            await context.IntakeReceipts
                .Where(item => item.Id == receiptB)
                .ExecuteUpdateAsync(update => update.SetProperty(item => item.Version, item => item.Version + 1));
        }
        using var crossMessage = await client.PostAsync(
            linkA.Action.Replace(messageA.ToString("D"), messageB.ToString("D"), StringComparison.Ordinal),
            new FormUrlEncodedContent(linkA.Fields));
        Assert.Equal(HttpStatusCode.OK, crossMessage.StatusCode);
        Assert.Contains(
            "The message or case changed",
            await crossMessage.Content.ReadAsStringAsync(),
            StringComparison.Ordinal);
        await AssertAssociationStateAsync(factory, receiptA, expectedCaseId: null, expectedHistoryCount: 0);
        await AssertAssociationStateAsync(factory, receiptB, expectedCaseId: null, expectedHistoryCount: 0);

        using var linked = await client.PostAsync(
            linkA.Action,
            new FormUrlEncodedContent(linkA.Fields));
        Assert.Equal(HttpStatusCode.Redirect, linked.StatusCode);

        // A link's fields posted to Unlink, the other action, name no linked Case.
        using var linkAsUnlink = await client.PostAsync(
            linkA.Action.Replace("handler=LinkCase", "handler=UnlinkCase", StringComparison.Ordinal),
            new FormUrlEncodedContent(linkA.Fields));
        Assert.Equal(HttpStatusCode.OK, linkAsUnlink.StatusCode);
        Assert.Contains(
            "The message or case changed",
            await linkAsUnlink.Content.ReadAsStringAsync(),
            StringComparison.Ordinal);
        await AssertAssociationStateAsync(factory, receiptA, caseId, expectedHistoryCount: 1);

        // An unlink's fields posted to Link: the message already holds a Case.
        var linkedPage = await GetHtmlAsync(client, linked.Headers.Location!.ToString());
        var unlink = DialogSubmission(
            linkedPage,
            "UnlinkCase",
            "The exact retained message must be unlinked from this Case/PO.");
        using var unlinkAsLink = await client.PostAsync(
            unlink.Action.Replace("handler=UnlinkCase", "handler=LinkCase", StringComparison.Ordinal),
            new FormUrlEncodedContent(unlink.Fields));
        Assert.Equal(HttpStatusCode.OK, unlinkAsLink.StatusCode);
        Assert.Contains(
            "The message or case changed",
            await unlinkAsLink.Content.ReadAsStringAsync(),
            StringComparison.Ordinal);
        await AssertAssociationStateAsync(factory, receiptA, caseId, expectedHistoryCount: 1);
    }

    /// <summary>
    /// A link that fails for good after its edit authority was claimed gives the
    /// authority back; when that release itself fails, the form comes back with
    /// its confirmation, so the retry is the same confirmation and settles it.
    /// </summary>
    [Fact]
    public async Task FailedLeaseReleaseRetainsTheExactConfirmationUntilTheRetrySettlesIt()
    {
        using var baseFactory = new IntakeWebApplicationFactory(useIntegrationTestAuthentication: true);
        var releaseFailures = new ReleaseFailureGate();
        var linkFailures = new ReleaseFailureGate();
        var messageId = Assert.Single(await SeedAsync(
            baseFactory, FirstMailboxId, FirstMailboxAddress, count: 1));
        await StoreClassificationAsync(baseFactory, FirstMailboxId, FirstMailboxId + "-0");
        var receiptId = await ReceiptIdAsync(baseFactory, FirstMailboxId, FirstMailboxId + "-0");
        var caseId = await ImageIntakeTestData.SeedCaseAsync(
            baseFactory.Services, receiptId, "MAIL-RELEASE", nameof(CaseLifecycleState.Review));
        using var factory = baseFactory.WithWebHostBuilder(builder =>
            builder.ConfigureServices(services =>
            {
                services.RemoveAll<ILeaseCaseForEdit>();
                services.AddScoped<ILeaseCaseForEdit>(services =>
                    new FailOnceReleaseLeases(
                        services.GetRequiredService<ICaseWorkflowStore>(),
                        releaseFailures));
                services.RemoveAll<ILinkIntake>();
                services.AddScoped<ILinkIntake>(services =>
                    new FailingFirstLinkIntake(
                        ActivatorUtilities.CreateInstance<LinkIntake>(services),
                        linkFailures));
            }));
        using var client = IntakeWebDriver.CreateClient(factory);
        var record = await GetHtmlAsync(client, $"/Inbox/{messageId:D}");
        var submission = DialogSubmission(
            record,
            "LinkCase",
            "Reviewed exact retained-message evidence.",
            "MAIL-RELEASE");

        using var failedRelease = await client.PostAsync(
            submission.Action,
            new FormUrlEncodedContent(submission.Fields));
        Assert.Equal(HttpStatusCode.OK, failedRelease.StatusCode);
        var retryPage = await failedRelease.Content.ReadAsStringAsync();
        Assert.Contains("edit authority could not be released", retryPage, StringComparison.Ordinal);
        Assert.Equal(1, releaseFailures.AttemptCount);
        Assert.NotNull(await CaseLeaseTokenAsync(baseFactory, caseId));
        await AssertAssociationStateAsync(baseFactory, receiptId, expectedCaseId: null, expectedHistoryCount: 0);

        // The form came back with the same confirmation, so its retry claims the same authority.
        var retry = DialogSubmission(
            retryPage,
            "LinkCase",
            "Reviewed exact retained-message evidence.",
            "MAIL-RELEASE");
        Assert.Equal(submission.Fields["leaseOperationKey"], retry.Fields["leaseOperationKey"]);
        Assert.Equal(submission.Fields["operationKey"], retry.Fields["operationKey"]);
        using var settled = await client.PostAsync(
            retry.Action,
            new FormUrlEncodedContent(retry.Fields));
        Assert.Equal(HttpStatusCode.Redirect, settled.StatusCode);

        await AssertAssociationStateAsync(baseFactory, receiptId, caseId, expectedHistoryCount: 1);
        Assert.Null(await CaseLeaseTokenAsync(baseFactory, caseId));
        Assert.Equal(1, releaseFailures.AttemptCount);
    }

    /// <summary>
    /// The Link to Case options are one button each, whose accessible name holds
    /// the Case / PO, the registration and the claimant, so nothing but the name
    /// is needed to choose. Choosing one writes nothing.
    /// </summary>
    [Fact]
    public async Task TheLinkOptionsAreOneButtonEachWhoseNameContainsEveryVisibleIdentityFact()
    {
        using var factory = new IntakeWebApplicationFactory(useIntegrationTestAuthentication: true);
        using var client = IntakeWebDriver.CreateClient(factory);
        var caseId = await ImageIntakeTestData.SeedInstructionCaseAsync(
            factory, client, "AB12 CDE", "MAIL-A11Y");
        var caseReference = await CaseReferenceAsync(factory, caseId);
        var messageId = Assert.Single(await SeedAsync(
            factory, FirstMailboxId, FirstMailboxAddress, count: 1));
        await StoreClassificationAsync(factory, FirstMailboxId, FirstMailboxId + "-0");

        var html = await GetHtmlAsync(client, $"/Inbox/{messageId:D}?handler=LinkCaseOptions&q=AB12%20CDE");
        var option = Regex.Match(
            html,
            $"<button[^>]*role=\"option\"[^>]*value=\"{Regex.Escape(caseReference)}\"[^>]*>(.*?)</button>",
            RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.CultureInvariant);

        Assert.True(option.Success, "The matching Case must be one option button.");
        Assert.Single(
            Regex.Matches(html, "role=\"option\"", RegexOptions.CultureInvariant).Cast<Match>());
        var accessibleName = Regex.Replace(
            WebUtility.HtmlDecode(option.Groups[1].Value),
            "<[^>]+>",
            string.Empty,
            RegexOptions.CultureInvariant);
        Assert.Contains(caseReference, accessibleName, StringComparison.Ordinal);
        Assert.Contains("AB12CDE", accessibleName.Replace(" ", string.Empty, StringComparison.Ordinal), StringComparison.Ordinal);
        Assert.Contains("Fixture Claimant", accessibleName, StringComparison.Ordinal);
        await AssertAssociationStateAsync(
            factory,
            await ReceiptIdAsync(factory, FirstMailboxId, FirstMailboxId + "-0"),
            expectedCaseId: null,
            expectedHistoryCount: 0);
    }

    [Fact]
    public async Task TheDefaultViewIsEveryMailboxNewestFirstWithExcerptsAndNoMutation()
    {
        using var factory = new IntakeWebApplicationFactory();
        await SeedAsync(factory, FirstMailboxId, FirstMailboxAddress, count: 2);
        await SeedAsync(factory, SecondMailboxId, SecondMailboxAddress, count: 1);
        using var client = IntakeWebDriver.CreateClient(factory);

        var html = await GetHtmlAsync(client, "/Inbox");

        Assert.Contains("instructions@collisionengineers.co.uk", html, StringComparison.Ordinal);
        Assert.Contains("reports@collisionengineers.co.uk", html, StringComparison.Ordinal);
        Assert.Contains("Message 1 from instructions", html, StringComparison.Ordinal);
        // The ledger row (v42 I): the unread dot and class, the Type of an
        // unlinked message with no category as the neutral No Case Found chip,
        // the subject with its one-line
        // excerpt beneath, the sender, and the received date with its clock.
        Assert.Equal(3, CountOccurrences(html, "inbox-ledger-row unread"));
        Assert.Equal(3, CountOccurrences(html, "class=\"unread-indicator\""));
        Assert.Equal(3, CountOccurrences(html, $"<span class=\"status status--neutral\">{OperatorLabels.Inbox.NoCaseFound}</span>"));
        Assert.DoesNotContain(OperatorLabels.Inbox.Correspondence, Between(html, "data-row-list", "data-mail-dialog-root"), StringComparison.Ordinal);
        Assert.Equal(3, CountOccurrences(html, "<span class=\"row-excerpt\">Please inspect the vehicle at the address supplied.</span>"));
        Assert.Equal(3, CountOccurrences(html, "<span class=\"inbox-sender-addr\">"));
        Assert.Equal(3, CountOccurrences(html, "<small class=\"tabular\">"));

        // Newest first: the second message of the first mailbox is the newest.
        var newest = html.IndexOf("Message 1 from instructions", StringComparison.Ordinal);
        var oldest = html.IndexOf("Message 0 from instructions", StringComparison.Ordinal);
        Assert.True(newest < oldest, "The list must default to newest received first.");

        // Reading changes nothing. The only POST forms are the rows' Dismiss
        // actions, one per row, and the one bulk form above the list; the
        // shell's dialogs arrive when they open.
        Assert.Equal(3, CountOccurrences(html, "handler=Dismiss"));
        Assert.Equal(1, CountOccurrences(html, "id=\"mail-bulk\""));
        // The bulk form and the three dismissals.
        Assert.Equal(1 + 3, CountOccurrences(html, "method=\"post\""));
    }

    /// <summary>
    /// A received message offers Reply on its row and on its record (v42 I)
    /// whenever a mailbox can send, the one it arrived in or another, since
    /// staff choose From; the row's other
    /// action is Dismiss. While no mailbox can send, a row offers Dismiss
    /// alone and its record no Reply.
    /// </summary>
    [Fact]
    public async Task AMessageOffersReplyOnItsRowAndRecordWhenAnyMailboxCanSend()
    {
        using var baseFactory = new IntakeWebApplicationFactory();
        var sendingId = Assert.Single(await SeedAsync(baseFactory, FirstMailboxId, FirstMailboxAddress, count: 1));
        var receivingId = Assert.Single(await SeedAsync(baseFactory, SecondMailboxId, SecondMailboxAddress, count: 1));
        using var factory = baseFactory.WithWebHostBuilder(builder =>
            builder.ConfigureServices(services =>
            {
                services.RemoveAll<Pegasus.Core.Operations.IStaffMailSend>();
                services.AddSingleton<Pegasus.Core.Operations.IStaffMailSend>(
                    new CaseWebTestSupport.OfferedStaffMailSend());
            }));
        using var client = IntakeWebDriver.CreateClient(factory);

        var unsent = await GetHtmlAsync(client, $"/Inbox?selected={sendingId:D}");
        var unsentRow = MailRow(unsent, receivingId);
        Assert.Contains("handler=Dismiss", unsentRow, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("data-mail-row-reply", unsentRow, StringComparison.Ordinal);
        Assert.DoesNotContain("data-mail-row-reply", MailRow(unsent, sendingId), StringComparison.Ordinal);
        Assert.DoesNotContain(
            "compose=reply", await GetHtmlAsync(client, $"/Inbox/{receivingId:D}"), StringComparison.Ordinal);

        await MakeSendReadyAsync(baseFactory, FirstMailboxId);
        var html = await GetHtmlAsync(client, $"/Inbox?selected={sendingId:D}");

        var sendingRow = MailRow(html, sendingId);
        Assert.Contains("handler=Dismiss", sendingRow, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("data-mail-row-reply", sendingRow, StringComparison.Ordinal);
        Assert.Contains($"/Inbox/{sendingId:D}?", sendingRow, StringComparison.Ordinal);
        Assert.Contains("compose=reply", sendingRow, StringComparison.Ordinal);
        var receivingRow = MailRow(html, receivingId);
        Assert.Contains("handler=Dismiss", receivingRow, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("data-mail-row-reply", receivingRow, StringComparison.Ordinal);

        var sending = await GetHtmlAsync(client, $"/Inbox/{sendingId:D}");
        Assert.Contains("compose=reply", sending, StringComparison.Ordinal);
        Assert.Contains($">{OperatorLabels.StaffMail.Reply}</span>", sending, StringComparison.Ordinal);
        var receiving = await GetHtmlAsync(client, $"/Inbox/{receivingId:D}");
        Assert.Contains("compose=reply", receiving, StringComparison.Ordinal);
    }

    /// <summary>Without staff mail the record offers no Reply, even for a mailbox that can send.</summary>
    [Fact]
    public async Task WithoutStaffMailTheInboxOffersNoReply()
    {
        using var factory = new IntakeWebApplicationFactory();
        var messageId = Assert.Single(await SeedAsync(factory, FirstMailboxId, FirstMailboxAddress, count: 1));
        await MakeSendReadyAsync(factory, FirstMailboxId);
        using var client = IntakeWebDriver.CreateClient(factory);

        var record = await GetHtmlAsync(client, $"/Inbox/{messageId:D}");

        Assert.DoesNotContain("compose=reply", record, StringComparison.Ordinal);
        Assert.DoesNotContain($">{OperatorLabels.StaffMail.Reply}</span>", record, StringComparison.Ordinal);
    }

    /// <summary>
    /// The row (26 September 2026): the subject opens the message with the
    /// list's query values, the selection mark sits on the row where the shared
    /// highlight rule reads it, and the list carries the row-list keyboard hook.
    /// </summary>
    [Fact]
    public async Task TheSubjectOpensTheMessageAndTheSelectedRowCarriesTheMark()
    {
        using var factory = new IntakeWebApplicationFactory();
        var ids = await SeedAsync(factory, FirstMailboxId, FirstMailboxAddress, count: 2);
        using var client = IntakeWebDriver.CreateClient(factory);

        var html = await GetHtmlAsync(
            client,
            $"/Inbox?mailbox={FirstMailboxFilter}&sort=oldest&selected={ids[1]:D}");

        Assert.Contains(InboxRowList, html, StringComparison.Ordinal);
        var selectedRow = MailRow(html, ids[1]);
        var otherRow = MailRow(html, ids[0]);
        Assert.Contains("aria-current=\"true\"", selectedRow, StringComparison.Ordinal);
        Assert.DoesNotContain("aria-current", otherRow, StringComparison.Ordinal);

        // The subject anchor targets the message and carries the list's
        // values; it no longer carries a selection or a tooltip of itself.
        var subject = Between(selectedRow, "<a class=\"row-title\"", "</a>");
        Assert.Contains($"href=\"/Inbox/{ids[1]:D}?", subject, StringComparison.Ordinal);
        Assert.Contains($"mailbox={FirstMailboxFilter}", subject, StringComparison.Ordinal);
        Assert.Contains("sort=oldest", subject, StringComparison.Ordinal);
        Assert.DoesNotContain("selected=", subject, StringComparison.Ordinal);
        Assert.DoesNotContain("title=", subject, StringComparison.Ordinal);
        // Script opens it in the dialog; the link is the record page, as it always was.
        Assert.Contains("data-mail-open", subject, StringComparison.Ordinal);
    }

    /// <summary>
    /// The ledger row counts attachments in its pill beside the subject (v42 I);
    /// the message names every file on a row under it, with its Type and size
    /// (v54 D10).
    /// </summary>
    [Fact]
    public async Task TheRowCountsAttachmentsWhileTheMessageNamesThem()
    {
        using var factory = new IntakeWebApplicationFactory();
        var messageId = Assert.Single(await SeedAsync(
            factory,
            FirstMailboxId,
            FirstMailboxAddress,
            count: 1,
            attachments:
            [
                new("front.jpg", "image/jpeg", 4096),
                new("rear.png", "image/png", 4096),
                new("estimate.pdf", "application/pdf", 2048)
            ]));
        using var client = IntakeWebDriver.CreateClient(factory);

        var row = MailRow(await GetHtmlAsync(client, "/Inbox"), messageId);
        Assert.Contains($"class=\"mail-att-pill\" title=\"{OperatorLabels.Inbox.AttachmentCount(3)}\"", row, StringComparison.Ordinal);
        Assert.DoesNotContain("front.jpg", row, StringComparison.Ordinal);

        var record = await GetHtmlAsync(client, $"/Inbox/{messageId:D}");
        var files = WebUtility.HtmlDecode(Between(record, "data-mail-files", "</details>"));
        Assert.Equal(3, CountOccurrences(files, "data-mail-file>"));
        Assert.Contains("front.jpg", files, StringComparison.Ordinal);
        Assert.Contains("rear.png", files, StringComparison.Ordinal);
        Assert.Contains("estimate.pdf", files, StringComparison.Ordinal);
        Assert.Contains($"{OperatorLabels.Inbox.Image} · under 0.1 MB", files, StringComparison.Ordinal);
        Assert.Contains($"{OperatorLabels.Inbox.Pdf} · under 0.1 MB", files, StringComparison.Ordinal);
        // The opened message's row counts its files with the list's own pill.
        Assert.Contains($"class=\"mail-att-pill\" title=\"{OperatorLabels.Inbox.AttachmentCount(3)}\"", record, StringComparison.Ordinal);
    }

    /// <summary>
    /// A message's files are one viewer set (v54 D10, D11): a
    /// retained PDF is viewed inline, a Word file Box holds as its PDF
    /// rendering, and one it does not hold reads Preview unavailable; each has
    /// its Download, and no row offers Open file. The Inbox draws the viewer
    /// the rows open, with no pre-Case image tools.
    /// </summary>
    [Fact]
    public async Task AMessagesFilesAreOneViewerSetWithViewAndDownload()
    {
        using var factory = new IntakeWebApplicationFactory(useIntegrationTestAuthentication: true);
        var messageId = Assert.Single(await SeedAsync(
            factory,
            FirstMailboxId,
            FirstMailboxAddress,
            count: 1,
            attachments:
            [
                new("estimate.pdf", "application/pdf", 2048),
                new("report.docx", IntakeUploadFilePolicy.DocxMediaType, 4096),
                new("letter.docx", IntakeUploadFilePolicy.DocxMediaType, 4096)
            ]));
        await StoreClassificationAsync(factory, FirstMailboxId, FirstMailboxId + "-0");
        var receiptId = await ReceiptIdAsync(factory, FirstMailboxId, FirstMailboxId + "-0");
        var pdfAssetId = Guid.NewGuid();
        var unheldWordAssetId = Guid.NewGuid();
        var heldWordAssetId = Guid.NewGuid();
        await SeedAttachmentAssetAsync(factory, receiptId, 0, pdfAssetId, "estimate.pdf", "application/pdf", heldInBox: true);
        await SeedAttachmentAssetAsync(factory, receiptId, 1, unheldWordAssetId, "report.docx", IntakeUploadFilePolicy.DocxMediaType, heldInBox: false);
        await SeedAttachmentAssetAsync(factory, receiptId, 2, heldWordAssetId, "letter.docx", IntakeUploadFilePolicy.DocxMediaType, heldInBox: true);
        using var client = IntakeWebDriver.CreateClient(factory);

        var dialog = await GetHtmlAsync(client, $"/Inbox/{messageId:D}?handler=Dialog");
        var files = WebUtility.HtmlDecode(Between(dialog, "data-mail-files", "</details>"));
        Assert.StartsWith("data-mail-files data-evidence-set", files, StringComparison.Ordinal);
        Assert.Equal(3, CountOccurrences(files, "data-mail-file>"));
        Assert.DoesNotContain("Open file", files, StringComparison.Ordinal);
        Assert.DoesNotContain("class=\"status", files, StringComparison.Ordinal);

        // The PDF: View opens the viewer inline, and saves the file itself.
        var pdfAsset = $"/Received/{receiptId:D}/Asset/{pdfAssetId:D}";
        Assert.Equal(1, CountOccurrences(files, "data-evidence-item"));
        Assert.Contains($"href=\"{pdfAsset}?inline=true\"", files, StringComparison.Ordinal);
        Assert.Contains("data-media-type=\"application/pdf\"", files, StringComparison.Ordinal);
        Assert.Contains("data-file-name=\"estimate.pdf\"", files, StringComparison.Ordinal);
        Assert.Contains($"data-download-href=\"{pdfAsset}\"", files, StringComparison.Ordinal);

        // The Word file Box holds is viewed as its PDF rendering.
        var heldWord = $"/Received/{receiptId:D}/Asset/{heldWordAssetId:D}";
        Assert.Equal(1, CountOccurrences(files, "data-document-preview"));
        Assert.Contains($"href=\"{heldWord}?handler=Pdf&renderer={Pegasus.Core.Documents.CaseDocumentPreviews.RenditionIdentity}\"", files, StringComparison.Ordinal);
        Assert.Contains($"data-download-href=\"{heldWord}\"", files, StringComparison.Ordinal);

        // The Word file Box does not hold: Preview unavailable, and its Download.
        Assert.Equal(1, CountOccurrences(files, "data-mail-unavailable"));
        Assert.Contains($"data-mail-unavailable>{OperatorLabels.Inbox.PreviewUnavailable}</span>", files, StringComparison.Ordinal);
        Assert.Contains($"href=\"/Received/{receiptId:D}/Asset/{unheldWordAssetId:D}\" download", files, StringComparison.Ordinal);
        Assert.Contains($"aria-label=\"{CaseWorkspaceLabels.Viewer.Download} report.docx\"", files, StringComparison.Ordinal);
        Assert.Equal(3, CountOccurrences(files, "icon-download"));

        var inbox = await GetHtmlAsync(client, "/Inbox");
        Assert.Contains("data-evidence-viewer", inbox, StringComparison.Ordinal);
        Assert.DoesNotContain("data-precase-tools", inbox, StringComparison.Ordinal);
    }

    /// <summary>
    /// The Type cell (v42 H, I): a category is its status chip with the work
    /// type beneath a New instruction as a plain neutral chip; Correspondence is
    /// a neutral chip.
    /// </summary>
    [Theory]
    [InlineData(MailCategory.NewInstruction, "Audit", "navy", "Audit", "/Inbox")]
    [InlineData(MailCategory.TriageRequest, null, "amber", null, "/Inbox")]
    // An unlinked cancellation waits in No Case Found (D2).
    [InlineData(MailCategory.Cancellation, null, "neutral", null, "/Inbox?queue=no_case_found")]
    // A Pre-Pegasus case leaves No Case Found and lists in All.
    [InlineData(MailCategory.PrePegasusCase, null, "neutral", null, "/Inbox")]
    public async Task TheTypeCellIsTheCategorysChipWithTheWorkTypeBeneath(
        MailCategory category, string? caseType, string tone, string? sub, string list)
    {
        using var factory = new IntakeWebApplicationFactory();
        var messageId = Assert.Single(await SeedAsync(factory, FirstMailboxId, FirstMailboxAddress, count: 1));
        await StoreMailClassificationAsync(
            factory,
            FirstMailboxId,
            FirstMailboxId + "-0",
            MailClassificationResult.Classified(
                category, [], "Fixture.", "fixture", 1,
                caseType is null ? null : Enum.Parse<Pegasus.Core.Cases.CaseType>(caseType)));
        using var client = IntakeWebDriver.CreateClient(factory);

        var row = MailRow(await GetHtmlAsync(client, list), messageId);
        var type = Between(row, "<div class=\"inbox-cell-type\">", "</div>");
        Assert.Contains($"<span class=\"status status--{tone}\">{OperatorLabels.MailClassification(category)}</span>", type, StringComparison.Ordinal);
        Assert.Equal(sub is not null, type.Contains("inbox-type-work", StringComparison.Ordinal));
        if (sub is not null)
        {
            Assert.Contains($"<span class=\"status status--neutral status--plain inbox-type-work\">{sub}</span>", type, StringComparison.Ordinal);
        }
        Assert.DoesNotContain(OperatorLabels.Inbox.Correspondence, type, StringComparison.Ordinal);
    }

    /// <summary>
    /// A message that opened a Triage: the Case cell carries the t. reference
    /// and the Type cell the Type label. The cog menu's Case section shows the
    /// same reference.
    /// </summary>
    [Fact]
    public async Task AMessageThatOpenedATriageShowsItsReference()
    {
        using var factory = new IntakeWebApplicationFactory();
        var messageId = Assert.Single(await SeedAsync(factory, FirstMailboxId, FirstMailboxAddress, count: 1));
        await StoreOutcomeReceiptAsync(factory, FirstMailboxId, FirstMailboxId + "-0", IntakeDecision.NeedsSorting);
        var receiptId = await ReceiptIdAsync(factory, FirstMailboxId, FirstMailboxId + "-0");
        var triageCaseId = await MailboxIntakeTestData.SeedTriageCaseAsync(factory.Services, receiptId, "t.QDOS31007");
        using var client = IntakeWebDriver.CreateClient(factory);

        var html = await GetHtmlAsync(client, "/Inbox");

        var row = MailRow(html, messageId);
        Assert.Contains(OperatorLabels.Inbox.Correspondence, row, StringComparison.Ordinal);
        Assert.Contains($"<a class=\"mail-row-case\" href=\"/Cases/{triageCaseId:D}\">t.QDOS31007</a>", row, StringComparison.Ordinal);

        var record = await GetHtmlAsync(client, $"/Inbox/{messageId:D}");
        var settings = Between(record, "data-mail-settings", "</details>");
        Assert.Contains($"<span class=\"mail-decision-label\">{OperatorLabels.Inbox.Case}</span>", settings, StringComparison.Ordinal);
        Assert.Contains($"<a href=\"/Cases/{triageCaseId:D}\">t.QDOS31007</a>", settings, StringComparison.Ordinal);
    }

    /// <summary>
    /// The Case cell follows the Case's own reference, not how the message came
    /// to it: a message staff linked to a Triage Case it did not open shows
    /// that reference, and its record offers Unlink and Change linked Case.
    /// </summary>
    [Fact]
    public async Task AMessageLinkedToATriageCaseShowsItsReference()
    {
        using var factory = new IntakeWebApplicationFactory();
        var messageId = Assert.Single(await SeedAsync(factory, FirstMailboxId, FirstMailboxAddress, count: 1));
        await StoreOutcomeReceiptAsync(factory, FirstMailboxId, FirstMailboxId + "-0", IntakeDecision.NeedsSorting);
        var receiptId = await ReceiptIdAsync(factory, FirstMailboxId, FirstMailboxId + "-0");
        var triageCaseId = await MailboxIntakeTestData.SeedTriageCaseAsync(factory.Services, originReceiptId: null, "t.QDOS31008");
        await MailboxIntakeTestData.LinkReceiptAsync(factory.Services, receiptId, triageCaseId);
        using var client = IntakeWebDriver.CreateClient(factory);

        var html = await GetHtmlAsync(client, "/Inbox");
        Assert.Contains($"<a class=\"mail-row-case\" href=\"/Cases/{triageCaseId:D}\">t.QDOS31008</a>", MailRow(html, messageId), StringComparison.Ordinal);

        var record = await GetHtmlAsync(client, $"/Inbox/{messageId:D}");
        var settings = Between(record, "data-mail-settings", "</details>");
        Assert.Contains($"<a href=\"/Cases/{triageCaseId:D}\">t.QDOS31008</a>", settings, StringComparison.Ordinal);
        Assert.Contains($">{OperatorLabels.Inbox.Unlink}</button>", record, StringComparison.Ordinal);
        Assert.Contains($">{OperatorLabels.Inbox.Change}</button>", record, StringComparison.Ordinal);
    }

    /// <summary>
    /// The full message agrees with itself: a message that opened a Triage and
    /// is linked to no Case shows that Triage as its Case, with its t.
    /// reference, and Link to Case stays available because linking to an
    /// instruction Case is a separate act.
    /// </summary>
    [Fact]
    public async Task TheRecordShowsTheTriageTheMessageOpenedAndStillOffersLinkToCase()
    {
        using var factory = new IntakeWebApplicationFactory();
        var messageId = Assert.Single(await SeedAsync(factory, FirstMailboxId, FirstMailboxAddress, count: 1));
        await StoreOutcomeReceiptAsync(factory, FirstMailboxId, FirstMailboxId + "-0", IntakeDecision.NeedsSorting);
        var receiptId = await ReceiptIdAsync(factory, FirstMailboxId, FirstMailboxId + "-0");
        var triageCaseId = await MailboxIntakeTestData.SeedTriageCaseAsync(factory.Services, receiptId, "t.QDOS31010");
        using var client = IntakeWebDriver.CreateClient(factory);

        var record = await GetHtmlAsync(client, $"/Inbox/{messageId:D}");

        Assert.Contains($"<a href=\"/Cases/{triageCaseId:D}\">t.QDOS31010</a>", record, StringComparison.Ordinal);
        Assert.Contains($">{OperatorLabels.Inbox.LinkToCase}</button>", record, StringComparison.Ordinal);
        Assert.Contains("id=\"linkCaseDialog_casePo\" name=\"caseReference\"", Between(record, "id=\"linkCaseDialog\"", "</form>"), StringComparison.Ordinal);
    }

    [Fact]
    public async Task AnUnlinkedMessageReadsNoneInTheCaseCell()
    {
        using var factory = new IntakeWebApplicationFactory();
        var messageId = Assert.Single(await SeedAsync(factory, FirstMailboxId, FirstMailboxAddress, count: 1));
        await StoreOutcomeReceiptAsync(factory, FirstMailboxId, FirstMailboxId + "-0", IntakeDecision.NeedsSorting);
        using var client = IntakeWebDriver.CreateClient(factory);

        var html = await GetHtmlAsync(client, "/Inbox");

        var row = MailRow(html, messageId);
        Assert.Contains($">{OperatorLabels.Inbox.NoCase}<", row, StringComparison.Ordinal);
        // No category and no Case reads No Case Found, never Correspondence.
        Assert.Contains($"<span class=\"status status--neutral\">{OperatorLabels.Inbox.NoCaseFound}</span>", row, StringComparison.Ordinal);
        Assert.DoesNotContain(OperatorLabels.Inbox.Correspondence, row, StringComparison.Ordinal);
        Assert.DoesNotContain(">Unidentified<", row, StringComparison.Ordinal);
    }

    /// <summary>
    /// Three tabs, the ledger, a principal filter, and a bulk bar that stays
    /// hidden until a row is ticked. Sent and Deleted Items are not addresses.
    /// </summary>
    [Fact]
    public async Task TheInboxHasThreeTabsALedgerAndAHiddenBulkBar()
    {
        using var factory = new IntakeWebApplicationFactory();
        await SeedAsync(factory, FirstMailboxId, FirstMailboxAddress, count: 3);
        using var client = IntakeWebDriver.CreateClient(factory);

        var html = await GetHtmlAsync(client, "/Inbox");
        var tabs = Between(html, "data-mail-scopes", "</nav>");
        Assert.Contains(OperatorLabels.Inbox.All, tabs, StringComparison.Ordinal);
        Assert.Contains(OperatorLabels.Inbox.NoCaseFound, tabs, StringComparison.Ordinal);
        Assert.Contains(OperatorLabels.Inbox.DismissedScope, tabs, StringComparison.Ordinal);
        Assert.Equal(3, CountOccurrences(tabs, "class=\"tab\""));
        Assert.DoesNotContain("Sent Items", tabs, StringComparison.Ordinal);
        Assert.DoesNotContain("Deleted", tabs, StringComparison.Ordinal);
        Assert.DoesNotContain("id=\"queue-filter\"", html, StringComparison.Ordinal);
        Assert.DoesNotContain("id=\"bulkClassifyDialog\"", html, StringComparison.Ordinal);

        var head = Between(html, "inbox-ledger-head", "</div>");
        Assert.Contains(OperatorLabels.Inbox.Case, head, StringComparison.Ordinal);
        Assert.Contains(OperatorLabels.Inbox.Type, head, StringComparison.Ordinal);
        Assert.Contains(OperatorLabels.CaseWorkspace.Subject, head, StringComparison.Ordinal);
        Assert.Contains(OperatorLabels.CaseWorkspace.Sender, head, StringComparison.Ordinal);
        Assert.Contains(OperatorLabels.CaseWorkspace.Received, head, StringComparison.Ordinal);
        Assert.Contains("data-mail-tick-all", html, StringComparison.Ordinal);
        Assert.Contains("id=\"principal-filter\"", html, StringComparison.Ordinal);
        Assert.Contains("id=\"mail-bulk\"", html, StringComparison.Ordinal);
        Assert.Contains("hidden=\"", Between(html, "id=\"mail-bulk\"", ">"), StringComparison.Ordinal);
        Assert.Contains("<span class=\"tab-count tabular\">3</span>", html, StringComparison.Ordinal);
        Assert.Contains("Message 2 from instructions", html, StringComparison.Ordinal);

        // The Dismissed scope is a real query: nothing dismissed yet, so it is empty
        // and pressed, and the incoming rows are not in it.
        var dismissed = await GetHtmlAsync(client, "/Inbox?folder=dismissed");
        Assert.Contains("No dismissed messages.", dismissed, StringComparison.Ordinal);
        Assert.DoesNotContain("Message 2 from instructions", dismissed, StringComparison.Ordinal);
        Assert.Contains("aria-current=\"page\"", dismissed, StringComparison.Ordinal);

        // The sort toggle flips the received order server-side. The arrow is
        // rendered through the HTML encoder (an expression, not markup text),
        // so the page carries the entity form of the glyph; the literal
        // chunk is "Received " followed by that entity.
        var oldest = await GetHtmlAsync(client, "/Inbox?sort=oldest");
        var newestIndex = oldest.IndexOf("Message 2 from instructions", StringComparison.Ordinal);
        var middleIndex = oldest.IndexOf("Message 1 from instructions", StringComparison.Ordinal);
        Assert.True(newestIndex > middleIndex, "sort=oldest must list the newest message last.");
        Assert.Contains("Received &#x2191;", oldest, StringComparison.Ordinal);
        Assert.DoesNotContain("&#x2193;", oldest, StringComparison.Ordinal);
        Assert.Contains("sort=oldest", oldest, StringComparison.Ordinal);
        var newest = await GetHtmlAsync(client, "/Inbox");
        Assert.Contains("Received &#x2193;", newest, StringComparison.Ordinal);

        // An unknown sort or folder value is refused.
        using var badSort = await client.GetAsync("/Inbox?sort=newest-first");
        using var badFolder = await client.GetAsync("/Inbox?folder=unread");
        using var sent = await client.GetAsync("/Inbox?folder=sent");
        using var deleted = await client.GetAsync("/Inbox?folder=deleted");
        Assert.Equal(HttpStatusCode.NotFound, badSort.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, badFolder.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, sent.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, deleted.StatusCode);
    }

    [Fact]
    public async Task ScopingAndPagingCarryTheMailboxFolderAndPageForward()
    {
        using var factory = new IntakeWebApplicationFactory();
        var ids = await SeedAsync(factory, FirstMailboxId, FirstMailboxAddress, count: 30);
        using var client = IntakeWebDriver.CreateClient(factory);

        var scoped = await GetHtmlAsync(client, $"/Inbox?mailbox={FirstMailboxFilter}");

        Assert.Contains($"/Inbox?mailbox={FirstMailboxFilter}&amp;pageNumber=2", scoped, StringComparison.Ordinal);
        Assert.Contains("Page 1 of 2", scoped, StringComparison.Ordinal);

        var secondPage = await GetHtmlAsync(client, $"/Inbox?mailbox={FirstMailboxFilter}&pageNumber=2");
        Assert.Contains("Page 2 of 2", secondPage, StringComparison.Ordinal);
        // The row link carries the exact list position back into detail.
        Assert.Contains($"mailbox={FirstMailboxFilter}&amp;pageNumber=2", secondPage, StringComparison.Ordinal);

        // The oldest-first order survives the message round-trip: the pane's
        // full-detail entry opens the message with it, Back returns to the same
        // scope and order, and so does the record's own Dismiss.
        var oldest = await GetHtmlAsync(
            client,
            $"/Inbox?mailbox={FirstMailboxFilter}&sort=oldest&pageNumber=2");
        Assert.Contains("sort=oldest&amp;pageNumber=2", oldest, StringComparison.Ordinal);

        var detail = await GetHtmlAsync(
            client,
            $"/Inbox/{ids[0]:D}?mailbox={FirstMailboxFilter}&sort=oldest&pageNumber=2");
        Assert.Contains(
            $"/Inbox?mailbox={FirstMailboxFilter}&amp;sort=oldest&amp;pageNumber=2",
            detail,
            StringComparison.Ordinal);
        var dismissForm = Regex.Match(detail, "<form[^>]*data-message-dismissal=\"dismiss\"[^>]*>").Value;
        Assert.Contains("sort=oldest", dismissForm, StringComparison.Ordinal);
        Assert.Contains("pageNumber=2", dismissForm, StringComparison.Ordinal);
        // One column: no section rides any of the record's links.
        Assert.DoesNotContain("section=", Between(detail, "<article class=\"record\">", "</article>"), StringComparison.Ordinal);
    }

    [Fact]
    public async Task TheRefreshFormCarriesTheActiveFilterAndPage()
    {
        using var factory = new IntakeWebApplicationFactory();
        await SeedAsync(factory, FirstMailboxId, FirstMailboxAddress, count: 30);
        using var client = IntakeWebDriver.CreateClient(factory);

        var html = await GetHtmlAsync(client, $"/Inbox?mailbox={FirstMailboxFilter}&pageNumber=2");

        // Refresh reruns the query the operator is looking at. A bare GET form
        // submits nothing and silently resets the screen to page one of
        // everything, which the requirement forbids.
        var form = Between(html, "<form method=\"get\" data-refresh-form>", "</form>");
        Assert.Contains(
            $"name=\"mailbox\" value=\"{FirstMailboxFilter}\"",
            form,
            StringComparison.Ordinal);
        Assert.Contains("name=\"pageNumber\" value=\"2\"", form, StringComparison.Ordinal);
    }

    [Fact]
    public async Task FreshnessReportsTheLastSuccessfulPollAndTurnsStale()
    {
        var clock = new MovableTimeProvider(NowUtc);
        using var factory = new IntakeWebApplicationFactory(clock);
        await SeedAsync(
            factory,
            FirstMailboxId,
            FirstMailboxAddress,
            count: 1,
            lastCompletedAtUtc: NowUtc.AddMinutes(-1));
        using var client = IntakeWebDriver.CreateClient(factory);

        var current = await GetHtmlAsync(client, "/Inbox");
        Assert.Contains("Current ·", current, StringComparison.Ordinal);
        Assert.DoesNotContain(">Stale<", current, StringComparison.Ordinal);

        clock.Advance(GetRetainedMailFreshness.StaleAfter + TimeSpan.FromMinutes(1));
        var stale = await GetHtmlAsync(client, "/Inbox");

        Assert.Contains(">Stale<", stale, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AMailboxThatHasNeverPolledReportsUnavailableRatherThanAnOldTime()
    {
        using var factory = new IntakeWebApplicationFactory();
        using var client = IntakeWebDriver.CreateClient(factory);

        var html = await GetHtmlAsync(client, "/Inbox");

        Assert.Contains(OperatorLabels.Freshness.Never, html, StringComparison.Ordinal);
        Assert.Contains(">Unavailable<", html, StringComparison.Ordinal);
        Assert.Contains("No mail has been received.", html, StringComparison.Ordinal);
    }

    [Fact]
    public async Task SearchFiltersRetainedRowsAndCarriesTheTermThroughPagingAndDetail()
    {
        using var factory = new IntakeWebApplicationFactory();
        await SeedAsync(factory, FirstMailboxId, FirstMailboxAddress, count: 30);
        for (var index = 0; index < 30; index++)
        {
            await StoreSearchProjectionAsync(
                factory,
                FirstMailboxId,
                $"{FirstMailboxId}-{index}",
                "Please inspect the vehicle at the address supplied.");
        }
        using var client = IntakeWebDriver.CreateClient(factory);

        var html = await GetHtmlAsync(client, "/Inbox?search=inspect");

        Assert.Contains("name=\"search\" value=\"inspect\"", html, StringComparison.Ordinal);
        Assert.Contains("search=inspect&amp;pageNumber=2", html, StringComparison.Ordinal);
        Assert.Contains("search=inspect", html, StringComparison.Ordinal);
    }

    /// <summary>The list and every scope count of one search share one read of the search text.</summary>
    [Fact]
    public async Task ASearchReadsTheSearchTextOnce()
    {
        var counter = new SqlStatementCounter();
        using var factory = new IntakeWebApplicationFactory(
            "Development", true, useIntegrationTestAuthentication: false, commandInterceptor: counter);
        await SeedAsync(factory, FirstMailboxId, FirstMailboxAddress, count: 2);
        await SeedPrincipalAsync(factory.Services);
        await StoreSearchProjectionAsync(
            factory, FirstMailboxId, FirstMailboxId + "-0", "Please inspect the vehicle.", principalCode: "QDOS");
        using var client = IntakeWebDriver.CreateClient(factory);
        _ = await GetHtmlAsync(client, "/Inbox?search=inspect");

        counter.Reset();
        var html = await GetHtmlAsync(client, "/Inbox?search=inspect");

        Assert.Contains("Message 0 from", html, StringComparison.Ordinal);
        Assert.DoesNotContain("Message 1 from", html, StringComparison.Ordinal);
        Assert.True(
            counter.CountMatching(sql => sql.Contains("[Text] LIKE", StringComparison.Ordinal)) == 1,
            counter.Describe());
        Assert.True(counter.CountContaining("[NoCaseFoundCount]") == 1, counter.Describe());
        Assert.True(counter.CountContaining("UNION ALL", "[DismissedAtUtc]") == 0, counter.Describe());

        // A Principal with no messages stops after resolving the Principal and never reads search text.
        counter.Reset();
        html = await GetHtmlAsync(client, "/Inbox?search=inspect&principal=NO-SUCH");

        Assert.DoesNotContain("Message 0 from", html, StringComparison.Ordinal);
        Assert.True(
            counter.CountContaining("[RetainedMailboxMessages]", "[Principals]") == 1,
            counter.Describe());
        Assert.True(
            counter.CountMatching(sql => sql.Contains("[Text] LIKE", StringComparison.Ordinal)) == 0,
            counter.Describe());

        // A matching Principal resolves its messages once and seeks only their search text once.
        counter.Reset();
        html = await GetHtmlAsync(client, "/Inbox?search=inspect&principal=QDOS");

        Assert.Contains("Message 0 from", html, StringComparison.Ordinal);
        Assert.DoesNotContain("Message 1 from", html, StringComparison.Ordinal);
        Assert.True(
            counter.CountContaining("[RetainedMailboxMessages]", "[Principals]") == 1,
            counter.Describe());
        Assert.True(
            counter.CountContaining("[Text] LIKE", "FORCESEEK") == 1,
            counter.Describe());
        Assert.True(
            counter.CountMatching(sql => sql.Contains("[Text] LIKE", StringComparison.Ordinal)) == 1,
            counter.Describe());
        Assert.True(counter.CountContaining("[NoCaseFoundCount]") == 1, counter.Describe());
        Assert.True(counter.CountContaining("UNION ALL", "[DismissedAtUtc]") == 0, counter.Describe());

        // A no-search Principal list composes the Principal filter in SQL without round-tripping ids as JSON.
        counter.Reset();
        html = await GetHtmlAsync(client, "/Inbox?principal=QDOS");

        Assert.Contains("Message 0 from", html, StringComparison.Ordinal);
        Assert.DoesNotContain("Message 1 from", html, StringComparison.Ordinal);
        Assert.True(
            counter.CountContaining("OPENJSON", "[RetainedMailboxMessages]") == 0,
            counter.Describe());
        Assert.True(counter.CountContaining("[NoCaseFoundCount]") == 1, counter.Describe());
        Assert.True(counter.CountContaining("UNION ALL", "[DismissedAtUtc]") == 0, counter.Describe());

        // The filtered search has already been warmed; adding a matching row
        // must not add any statements to the full request.
        counter.Reset();
        _ = await GetHtmlAsync(client, "/Inbox?search=inspect&principal=QDOS");
        var oneMatchCommands = counter.Count;
        await StoreSearchProjectionAsync(
            factory, FirstMailboxId, FirstMailboxId + "-1", "Please inspect the vehicle.", principalCode: "QDOS");
        counter.Reset();
        html = await GetHtmlAsync(client, "/Inbox?search=inspect&principal=QDOS");
        Assert.Contains("Message 0 from", html, StringComparison.Ordinal);
        Assert.Contains("Message 1 from", html, StringComparison.Ordinal);
        Assert.True(counter.Count == oneMatchCommands, counter.Describe());
    }

    [Fact]
    public async Task SearchDistinguishesNoMatchAndInvalidInputFromNoReceivedMail()
    {
        using var factory = new IntakeWebApplicationFactory();
        await SeedAsync(factory, FirstMailboxId, FirstMailboxAddress, count: 1);
        using var client = IntakeWebDriver.CreateClient(factory);

        var noMatch = await GetHtmlAsync(client, "/Inbox?search=definitely-not-present");
        await GetHtmlAsync(client, "/Inbox?search=%20%20%20");
        var overlong = await GetHtmlAsync(client, $"/Inbox?search={new string('x', 201)}");

        Assert.Contains("No emails matched “definitely-not-present”.", noMatch, StringComparison.Ordinal);
        Assert.DoesNotContain("No mail has been received.", noMatch, StringComparison.Ordinal);
        Assert.Contains("Search terms must be 200 characters or fewer.", overlong, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AuthenticatedMailViewsAreDistinctAccessibleAndPreservedThroughDetail()
    {
        using var factory = new IntakeWebApplicationFactory(useIntegrationTestAuthentication: true);
        var ids = await SeedAsync(factory, FirstMailboxId, FirstMailboxAddress, count: 6);
        var classifications = new[]
        {
            MailClassificationResult.Classified(MailCategory.NewInstruction, [], "fixture", "test", 1),
            MailClassificationResult.Classified(MailCategory.Cancellation, [], "fixture", "test", 1),
            MailClassificationResult.Classified(MailCategory.Cancellation, [], "fixture", "test", 1),
            MailClassificationResult.Unclassified([], "fixture", "test", 1),
            MailClassificationResult.Classified(MailCategory.TriageRequest, [], "fixture", "test", 1),
            MailClassificationResult.Classified(MailCategory.Cancellation, [], "fixture", "test", 1)
        };
        for (var index = 0; index < classifications.Length; index++)
        {
            await StoreMailClassificationAsync(
                factory,
                FirstMailboxId,
                $"{FirstMailboxId}-{index}",
                classifications[index]);
        }
        // Message 0 stands linked to a Case, so No Case Found leaves it out.
        var linkedReceiptId = await ReceiptIdAsync(factory, FirstMailboxId, $"{FirstMailboxId}-0");
        var linkedCaseId = await ImageIntakeTestData.SeedCaseAsync(
            factory.Services,
            linkedReceiptId,
            "MAIL-VIEWS-LINK",
            nameof(CaseLifecycleState.Review));
        await MailboxIntakeTestData.LinkReceiptAsync(factory.Services, linkedReceiptId, linkedCaseId);
        using var client = IntakeWebDriver.CreateClient(factory);

        var all = await GetHtmlAsync(client, "/Inbox");
        Assert.DoesNotContain("id=\"queue-filter\"", all, StringComparison.Ordinal);
        Assert.Contains("id=\"principal-filter\"", all, StringComparison.Ordinal);
        Assert.Contains("Message 0 from instructions", all, StringComparison.Ordinal);
        // All lists every message, the unlinked ones included.
        foreach (var listed in new[] { 1, 2, 3, 4, 5 })
        {
            Assert.Contains($"Message {listed} from instructions", all, StringComparison.Ordinal);
        }
        // SeedAsync returns newest first, so the Triage request is not ids[4].
        var triageId = await MessageIdAsync(factory, FirstMailboxId, $"{FirstMailboxId}-4");
        Assert.Contains($">{OperatorLabels.Inbox.NoCase}<", MailRow(all, triageId), StringComparison.Ordinal);

        var noCaseFound = await GetHtmlAsync(client, "/Inbox?queue=no_case_found");
        Assert.DoesNotContain("Message 0 from instructions", noCaseFound, StringComparison.Ordinal);
        foreach (var unlinked in new[] { 1, 2, 3, 4, 5 })
        {
            Assert.Contains($"Message {unlinked} from instructions", noCaseFound, StringComparison.Ordinal);
        }

        var detail = await GetHtmlAsync(client, $"/Inbox/{ids[5]:D}?queue=no_case_found");
        Assert.Contains("queue=no_case_found", detail, StringComparison.Ordinal);
        using var deleted = await client.GetAsync("/Inbox?folder=deleted");
        using var sent = await client.GetAsync("/Inbox?folder=sent");
        using var oldCategory = await client.GetAsync("/Inbox?queue=cancellation");
        Assert.Equal(HttpStatusCode.NotFound, deleted.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, sent.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, oldCategory.StatusCode);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task InvalidMailViewContextStopsEveryExactMessagePostBeforeMutation(
        bool unknownFolder)
    {
        using var factory = new IntakeWebApplicationFactory(useIntegrationTestAuthentication: true);
        var baseFactory = factory;
        _ = await SeedAsync(baseFactory, FirstMailboxId, FirstMailboxAddress, count: 3);
        for (var index = 0; index < 3; index++)
        {
            await StoreClassifiedInstructionAsync(
                baseFactory,
                FirstMailboxId,
                $"{FirstMailboxId}-{index}");
        }
        var linkMessageId = await MessageIdAsync(baseFactory, FirstMailboxId, FirstMailboxId + "-0");
        var unlinkMessageId = await MessageIdAsync(baseFactory, FirstMailboxId, FirstMailboxId + "-1");
        var actionMessageId = await MessageIdAsync(baseFactory, FirstMailboxId, FirstMailboxId + "-2");
        var linkReceiptId = await ReceiptIdAsync(baseFactory, FirstMailboxId, FirstMailboxId + "-0");
        var unlinkReceiptId = await ReceiptIdAsync(baseFactory, FirstMailboxId, FirstMailboxId + "-1");
        var actionReceiptId = await ReceiptIdAsync(baseFactory, FirstMailboxId, FirstMailboxId + "-2");
        var linkCaseId = await ImageIntakeTestData.SeedCaseAsync(
            baseFactory.Services,
            linkReceiptId,
            "MAIL-CONTEXT-LINK",
            nameof(CaseLifecycleState.Review));
        var unlinkCaseId = await ImageIntakeTestData.SeedCaseAsync(
            baseFactory.Services,
            unlinkReceiptId,
            "MAIL-CONTEXT-UNLINK",
            nameof(CaseLifecycleState.Review));
        using var client = IntakeWebDriver.CreateClient(factory);

        string Forge(string action) => unknownFolder
            ? $"{action}&folder=deleted"
            : $"{action}&queue=needs-sorting";

        // One post names its context: a forged one stops before the Case's authority
        // is claimed, so nothing is written and nothing is left held.
        var linkRecord = await GetHtmlAsync(client, $"/Inbox/{linkMessageId:D}");
        var linkSubmission = DialogSubmission(
            linkRecord,
            "LinkCase",
            "The exact retained message belongs to this Case/PO.",
            "MAIL-CONTEXT-LINK");
        await PostNotFoundAsync(
            client,
            Forge(linkSubmission.Action),
            linkSubmission.Fields);
        await AssertAssociationStateAsync(baseFactory, linkReceiptId, expectedCaseId: null, expectedHistoryCount: 0);
        Assert.Null(await CaseLeaseTokenAsync(baseFactory, linkCaseId));

        var linkedPage = await LinkThroughTheRecordAsync(
            client,
            unlinkMessageId,
            "MAIL-CONTEXT-UNLINK",
            "The exact retained message belongs to this Case/PO.",
            string.Empty);
        var unlinkSubmission = DialogSubmission(
            linkedPage,
            "UnlinkCase",
            "The message belongs to a different Case/PO.");
        await PostNotFoundAsync(
            client,
            Forge(unlinkSubmission.Action),
            unlinkSubmission.Fields);
        await AssertAssociationStateAsync(baseFactory, unlinkReceiptId, unlinkCaseId, expectedHistoryCount: 1);
        Assert.Null(await CaseLeaseTokenAsync(baseFactory, unlinkCaseId));

        var actionPage = await GetHtmlAsync(
            client,
            $"/Inbox/{actionMessageId:D}");
        var correctionFields = new Dictionary<string, string>
        {
            ["__RequestVerificationToken"] = AntiforgeryToken(actionPage),
            ["ExpectedClassificationVersion"] = "1",
            ["ClassificationKey"] = MailClassificationSelection.CorrespondenceKey,
            ["CorrectionReason"] = MailClassificationSelection.CorrectedFromInboxReason
        };
        await PostNotFoundAsync(
            client,
            Forge(ClassificationFormAction(actionPage)),
            correctionFields);

        await using var scope = baseFactory.Services.CreateAsyncScope();
        var contextFactory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>();
        await using var context = await contextFactory.CreateDbContextAsync();
        Assert.Equal(
            1,
            await context.IntakeMailClassificationDecisions
                .Where(item => item.IntakeReceiptId == actionReceiptId)
                .Select(item => item.Version)
                .SingleAsync());
        Assert.Empty(await context.IntakeMailClassificationHistory
            .Where(item => item.IntakeReceiptId == actionReceiptId)
            .ToListAsync());
    }

    /// <summary>
    /// Back to Inbox carries the message it leaves as the selection, so the
    /// list returns with that row pinned rather than its first row.
    /// </summary>
    [Fact]
    public async Task BackToInboxPinsTheMessageItLeft()
    {
        using var factory = new IntakeWebApplicationFactory();
        var ids = await SeedAsync(factory, FirstMailboxId, FirstMailboxAddress, count: 2);
        using var client = IntakeWebDriver.CreateClient(factory);
        var list = await GetHtmlAsync(client, $"/Inbox?mailbox={FirstMailboxFilter}");
        var left = MailRow(list, ids[0]).Contains("aria-current", StringComparison.Ordinal) ? ids[1] : ids[0];
        var other = left == ids[0] ? ids[1] : ids[0];

        var message = await GetHtmlAsync(client, $"/Inbox/{left:D}?mailbox={FirstMailboxFilter}");
        var back = WebUtility.HtmlDecode(Regex.Match(
            message,
            "<a class=\"btn\" href=\"(?<href>/Inbox\\?[^\"]*)\">\\s*<svg class=\"icon\" aria-hidden=\"true\"><use href=\"[^\"]*#icon-arrow-right\" />").Groups["href"].Value);
        Assert.Contains($"mailbox={FirstMailboxFilter}", back, StringComparison.Ordinal);
        Assert.Contains($"selected={left:D}", back, StringComparison.Ordinal);

        var returned = await GetHtmlAsync(client, back);
        Assert.Contains("aria-current=\"true\"", MailRow(returned, left), StringComparison.Ordinal);
        Assert.DoesNotContain("aria-current", MailRow(returned, other), StringComparison.Ordinal);
    }

    [Fact]
    public async Task AnUnknownFolderScopeIsNotFound()
    {
        using var factory = new IntakeWebApplicationFactory();
        using var client = IntakeWebDriver.CreateClient(factory);

        using var response = await client.GetAsync("/Inbox?folder=archive");

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    /// <summary>
    /// The record is one column (v54 D1, D10, D12): the conversation oldest
    /// first with the opened message unfolded, its text and its files with
    /// their sizes, and no outcome chip for a message no receipt has processed.
    /// </summary>
    [Fact]
    public async Task MessageDetailShowsTheConversationBodyFilesAndTheWayBack()
    {
        using var factory = new IntakeWebApplicationFactory();
        var ids = await SeedAsync(factory, FirstMailboxId, FirstMailboxAddress, count: 2);
        using var client = IntakeWebDriver.CreateClient(factory);

        var query = $"?mailbox={FirstMailboxFilter}&pageNumber=1";
        var message = await GetHtmlAsync(client, $"/Inbox/{ids[0]:D}{query}");

        Assert.Contains("Please inspect the vehicle", message, StringComparison.Ordinal);
        Assert.Contains("intake@collisionengineers.co.uk", message, StringComparison.Ordinal);
        Assert.Contains("data-mail-settings", message, StringComparison.Ordinal);
        Assert.Contains(OperatorLabels.Inbox.MessageSettings, message, StringComparison.Ordinal);
        Assert.Contains($">{OperatorLabels.Inbox.NoCase}</strong>", message, StringComparison.Ordinal);
        // Back reconstructs the exact list position.
        Assert.Contains($"/Inbox?mailbox={FirstMailboxFilter}", message, StringComparison.Ordinal);
        // The record's only POST is Dismiss (Inbox, 13 September); the shell's dialogs arrive when they open.
        Assert.Equal(1, CountOccurrences(message, "method=\"post\""));
        Assert.Contains("data-message-dismissal=\"dismiss\"", message, StringComparison.Ordinal);

        // The conversation, oldest first, is in the one response: the earlier
        // message folded, the opened one unfolded.
        var stack = Between(message, "data-mail-stack", "<div class=\"dialog-foot\">");
        var earlier = stack.IndexOf($"data-mail-msg=\"{ids[1]:D}\"", StringComparison.Ordinal);
        var opened = stack.IndexOf($"data-mail-msg=\"{ids[0]:D}\"", StringComparison.Ordinal);
        Assert.True(earlier >= 0 && opened > earlier, "The conversation is not drawn oldest first.");
        Assert.Contains($"data-mail-msg=\"{ids[0]:D}\"", Assert.Single(OpenMessages(stack)), StringComparison.Ordinal);
        Assert.Contains($">{OperatorLabels.Inbox.Received}<", stack, StringComparison.Ordinal);

        var files = Between(stack, "data-mail-files", "</details>");
        Assert.Contains("estimate.pdf", files, StringComparison.Ordinal);
        // Megabytes, never bytes.
        Assert.Contains("under 0.1 MB", files, StringComparison.Ordinal);
        // The byte count standing alone, not inside a random key or identifier.
        Assert.DoesNotMatch(@"(?<![0-9A-Za-z-])2048(?![0-9A-Za-z-])", stack);
        // No receipt has processed the message, so the head states no outcome beyond its Type.
        Assert.DoesNotContain("data-mail-outcome", message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task MessageDetailBeforeClassificationExistsShowsOnlyPopulatedDecisionRows()
    {
        using var factory = new IntakeWebApplicationFactory();
        var ids = await SeedAsync(factory, FirstMailboxId, FirstMailboxAddress, count: 1);
        using var client = IntakeWebDriver.CreateClient(factory);

        var html = await GetHtmlAsync(client, $"/Inbox/{ids[0]:D}");

        // No classification yet: the cog menu is there, and only the Case row
        // is populated. Type and Decided wait for a decision.
        Assert.Contains("data-mail-settings", html, StringComparison.Ordinal);
        Assert.Contains(OperatorLabels.Inbox.MessageSettings, html, StringComparison.Ordinal);
        Assert.Contains($">{OperatorLabels.Inbox.NoCase}</strong>", html, StringComparison.Ordinal);
        Assert.DoesNotContain("id=\"mailTypeSelect\"", html, StringComparison.Ordinal);
        Assert.DoesNotContain($">{OperatorLabels.Inbox.Decided}<", html, StringComparison.Ordinal);
        // The record's Dismiss.
        Assert.Equal(1, CountOccurrences(html, "method=\"post\""));
        // The page draws the dialog's head: the context bar under the one
        // subject, the cog once, among the page's actions; no dark record head.
        Assert.DoesNotContain("record-head", html, StringComparison.Ordinal);
        Assert.Equal(1, CountOccurrences(html, "data-mail-context-bar"));
        Assert.Equal(1, CountOccurrences(html, "data-mail-settings"));
        Assert.Contains("data-mail-context-bar", Between(html, "class=\"page-title\"", "class=\"page-actions\""), StringComparison.Ordinal);
        Assert.Contains("data-mail-settings", Between(html, "class=\"page-actions\"", "Back to Inbox"), StringComparison.Ordinal);
    }

    [Fact]
    public async Task MessageDetailExplainsTheVersionedDecisionAndOffersExactMessageCorrection()
    {
        using var factory = new IntakeWebApplicationFactory();
        var ids = await SeedAsync(factory, FirstMailboxId, FirstMailboxAddress, count: 1);
        await StoreClassificationAsync(factory, FirstMailboxId, FirstMailboxId + "-0");
        using var client = IntakeWebDriver.CreateClient(factory);

        var html = await GetHtmlAsync(client, $"/Inbox/{ids[0]:D}");

        // The Decision card carries the decision in operator words; policy
        // keys, versions, predicate rows and prose never reach the page.
        Assert.Contains("class=\"mail-context-bar\"", html, StringComparison.Ordinal);
        Assert.Contains("data-mail-settings", html, StringComparison.Ordinal);
        var settings = Between(html, "data-mail-settings", "</details>");
        var caseAt = settings.IndexOf(OperatorLabels.Inbox.Case, StringComparison.Ordinal);
        var typeAt = settings.IndexOf(OperatorLabels.Inbox.Type, StringComparison.Ordinal);
        var decidedAt = settings.IndexOf("Decided", StringComparison.Ordinal);
        Assert.True(caseAt >= 0 && typeAt > caseAt && decidedAt > typeAt);
        Assert.DoesNotContain("data-mail-change-case", settings, StringComparison.Ordinal);
        var options = Regex.Matches(Between(html, "id=\"mailTypeSelect\"", "</select>"), "value=\"(?<value>[^\"]*)\"")
            .Select(match => match.Groups["value"].Value)
            .ToArray();
        Assert.Equal(MailClassificationSelection.TypeSelectOptions.Select(option => option.Value).ToArray(), options);
        // Unlinked with no category: the context bar and the no-category option
        // read No Case Found, not Correspondence.
        Assert.Contains($"data-context-type>{OperatorLabels.Inbox.NoCaseFound}</strong>", html, StringComparison.Ordinal);
        Assert.Matches(
            $"value=\"{MailClassificationSelection.CorrespondenceKey}\"[^>]*>{OperatorLabels.Inbox.NoCaseFound}</option>",
            Between(html, "id=\"mailTypeSelect\"", "</select>"));
        Assert.DoesNotContain(OperatorLabels.Inbox.Correspondence, Between(html, "id=\"mailTypeSelect\"", "</select>"), StringComparison.Ordinal);
        // An unlinked message has no Destination row.
        Assert.DoesNotContain("<span>Destination</span>", html, StringComparison.Ordinal);
        Assert.DoesNotContain("shared-mail-policy", html, StringComparison.Ordinal);
        Assert.DoesNotContain("sender-domain", html, StringComparison.Ordinal);
        Assert.DoesNotContain("mail_operational_destination", html, StringComparison.Ordinal);
        // A chip applies at once: it posts the exact decision version it corrects and
        // the fixed reason, so no reason is typed.
        Assert.Contains("name=\"ExpectedClassificationVersion\"", html, StringComparison.Ordinal);
        Assert.Contains("value=\"1\"", html, StringComparison.Ordinal);
        Assert.Contains(
            $"name=\"CorrectionReason\" value=\"{MailClassificationSelection.CorrectedFromInboxReason}\"",
            html,
            StringComparison.Ordinal);
        // The persisted "system-worker:..." actor resolves to the
        // operator-facing word beside the time, never the raw stored value.
        Assert.Contains("· Automatic", html, StringComparison.Ordinal);
        Assert.DoesNotContain("system-worker:approved-inbox-poller", html, StringComparison.Ordinal);
        // No corrections yet, so no Corrections card.
        Assert.DoesNotContain(">Corrections<", html, StringComparison.Ordinal);
    }

    [Fact]
    public async Task MessageDetailShowsTheCategoryOfAClassifiedDecision()
    {
        using var factory = new IntakeWebApplicationFactory();
        var ids = await SeedAsync(factory, FirstMailboxId, FirstMailboxAddress, count: 1);
        await StoreClassifiedInstructionAsync(factory, FirstMailboxId, FirstMailboxId + "-0");
        using var client = IntakeWebDriver.CreateClient(factory);

        var html = await GetHtmlAsync(client, $"/Inbox/{ids[0]:D}");

        // The category alone: no destination, folder recommendation or move.
        Assert.Contains(OperatorLabels.MailClassification(MailCategory.NewInstruction), html, StringComparison.Ordinal);
        Assert.Contains(
            MailClassificationSelection.Combined(MailCategory.NewInstruction, CaseType.Inspection),
            html,
            StringComparison.Ordinal);
        Assert.DoesNotContain("<span>Destination</span>", html, StringComparison.Ordinal);
        Assert.DoesNotContain(">Folder</span>", html, StringComparison.Ordinal);
        Assert.DoesNotContain("Move to", html, StringComparison.Ordinal);
        Assert.DoesNotContain("moveFolderDialog", html, StringComparison.Ordinal);
        Assert.DoesNotContain("MoveToRecommendedFolder", html, StringComparison.Ordinal);
    }

    [Fact]
    public async Task CraftedOrOversizedCorrectionsFailClosedWithoutHistoryWrites()
    {
        using var factory = new IntakeWebApplicationFactory();
        var ids = await SeedAsync(factory, FirstMailboxId, FirstMailboxAddress, count: 1);
        await StoreClassificationAsync(factory, FirstMailboxId, FirstMailboxId + "-0");
        using var client = IntakeWebDriver.CreateClient(factory);
        var route = $"/Inbox/{ids[0]:D}?handler=CorrectClassification";
        var attempts = new[]
        {
            new Dictionary<string, string> { ["ClassificationKey"] = "received:General:autoreply" },
            new Dictionary<string, string> { ["ClassificationKey"] = "other-received" },
            new Dictionary<string, string> { ["ClassificationKey"] = "Query" },
            new Dictionary<string, string> { ["ClassificationKey"] = "unidentified" }
        };

        foreach (var attempt in attempts)
        {
            var page = await GetHtmlAsync(client, $"/Inbox/{ids[0]:D}");
            attempt["__RequestVerificationToken"] = AntiforgeryToken(page);
            attempt["ExpectedClassificationVersion"] = "1";
            attempt["CorrectionReason"] = "Reviewed retained evidence.";
            using var response = await client.PostAsync(route, new FormUrlEncodedContent(attempt));
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.Contains(
                MailClassificationSelection.UnknownSelectionMessage,
                await response.Content.ReadAsStringAsync(),
                StringComparison.Ordinal);
        }

        await using var scope = factory.Services.CreateAsyncScope();
        var contextFactory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>();
        await using var context = await contextFactory.CreateDbContextAsync();
        Assert.Equal(1, await context.IntakeMailClassificationDecisions.Select(item => item.Version).SingleAsync());
        Assert.Empty(await context.IntakeMailClassificationHistory.ToListAsync());
    }

    [Fact]
    public async Task TheTypeSelectPostsTheCombinedValueAndTheSplitForm()
    {
        using var factory = new IntakeWebApplicationFactory();
        var ids = await SeedAsync(factory, FirstMailboxId, FirstMailboxAddress, count: 1);
        await StoreClassificationAsync(factory, FirstMailboxId, FirstMailboxId + "-0");
        using var client = IntakeWebDriver.CreateClient(factory);
        var route = $"/Inbox/{ids[0]:D}?handler=CorrectClassification";

        var page = await GetHtmlAsync(client, $"/Inbox/{ids[0]:D}");
        Assert.Equal(
            MailClassificationSelection.TypeSelectOptions.Select(option => option.Value).ToArray(),
            Regex.Matches(Between(page, "id=\"mailTypeSelect\"", "</select>"), "value=\"(?<value>[^\"]*)\"")
                .Select(match => match.Groups["value"].Value)
                .ToArray());

        using (var missing = await client.PostAsync(route, new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["__RequestVerificationToken"] = AntiforgeryToken(page),
            ["ExpectedClassificationVersion"] = "1",
            ["ClassificationKey"] = "new-instruction",
            ["CorrectionReason"] = MailClassificationSelection.CorrectedFromInboxReason
        })))
        {
            Assert.Equal(HttpStatusCode.OK, missing.StatusCode);
            Assert.Contains(
                MailClassificationSelection.UnknownSelectionMessage,
                await missing.Content.ReadAsStringAsync(),
                StringComparison.Ordinal);
        }

        page = await GetHtmlAsync(client, $"/Inbox/{ids[0]:D}");
        using (var corrected = await client.PostAsync(route, new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["__RequestVerificationToken"] = AntiforgeryToken(page),
            ["ExpectedClassificationVersion"] = "1",
            ["ClassificationKey"] = MailClassificationSelection.Combined(
                MailCategory.NewInstruction, CaseType.Inspection),
            ["CorrectionReason"] = MailClassificationSelection.CorrectedFromInboxReason
        })))
        {
            Assert.Equal(HttpStatusCode.Redirect, corrected.StatusCode);
        }

        await using var scope = factory.Services.CreateAsyncScope();
        var contextFactory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>();
        await using var context = await contextFactory.CreateDbContextAsync();
        var decision = await context.IntakeMailClassificationDecisions.SingleAsync();
        Assert.Equal(2, decision.Version);
        Assert.Equal(CaseTypeCodes.ToCode(CaseType.Inspection), decision.CaseType);
        page = await GetHtmlAsync(client, $"/Inbox/{ids[0]:D}");
        using (var split = await client.PostAsync(route, new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["__RequestVerificationToken"] = AntiforgeryToken(page),
            ["ExpectedClassificationVersion"] = "2",
            ["ClassificationKey"] = "new-instruction",
            ["WorkType"] = nameof(CaseType.Audit),
            ["CorrectionReason"] = MailClassificationSelection.CorrectedFromInboxReason
        })))
        {
            Assert.Equal(HttpStatusCode.Redirect, split.StatusCode);
        }

        context.ChangeTracker.Clear();
        decision = await context.IntakeMailClassificationDecisions.SingleAsync();
        Assert.Equal(3, decision.Version);
        Assert.Equal(CaseTypeCodes.ToCode(CaseType.Audit), decision.CaseType);
        var history = await context.IntakeMailClassificationHistory.ToListAsync();
        Assert.Equal(2, history.Count);
        Assert.All(history, item => Assert.Equal(
            MailClassificationSelection.CorrectedFromInboxReason, item.Reason));

        // The corrected classification offers its one next action, Create case,
        // against the message's receipt; nothing ran on its own.
        var offered = await GetHtmlAsync(client, $"/Inbox/{ids[0]:D}");
        Assert.Contains("data-offered-action=\"CreateCase\"", offered, StringComparison.Ordinal);
        Assert.Contains($"href=\"/Cases/Create?receiptId={decision.IntakeReceiptId:D}\"", offered, StringComparison.Ordinal);
    }

    [Fact]
    public async Task InvalidSearchContextOnACorrectionReloadReturnsASupportedResponseWithoutWrites()
    {
        using var factory = new IntakeWebApplicationFactory();
        var ids = await SeedAsync(factory, FirstMailboxId, FirstMailboxAddress, count: 1);
        await StoreClassificationAsync(factory, FirstMailboxId, FirstMailboxId + "-0");
        using var client = IntakeWebDriver.CreateClient(factory);

        foreach (var (search, expectedStatus) in new[]
        {
            ("   ", HttpStatusCode.OK),
            (new string('s', 201), HttpStatusCode.NotFound)
        })
        {
            var page = await GetHtmlAsync(client, $"/Inbox/{ids[0]:D}");
            var form = new Dictionary<string, string>
            {
                ["__RequestVerificationToken"] = AntiforgeryToken(page),
                ["ExpectedClassificationVersion"] = "1",
                ["ClassificationKey"] = "not-a-category",
                ["CorrectionReason"] = "Reviewed retained evidence."
            };
            var route = $"/Inbox/{ids[0]:D}?handler=CorrectClassification&search={Uri.EscapeDataString(search)}";

            using var response = await client.PostAsync(route, new FormUrlEncodedContent(form));

            Assert.Equal(expectedStatus, response.StatusCode);
        }

        await using var scope = factory.Services.CreateAsyncScope();
        var contextFactory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>();
        await using var context = await contextFactory.CreateDbContextAsync();
        Assert.Equal(1, await context.IntakeMailClassificationDecisions.Select(item => item.Version).SingleAsync());
        Assert.Empty(await context.IntakeMailClassificationHistory.ToListAsync());
    }

    [Fact]
    public async Task AForwardedMessageShowsTheProvenOriginalSenderAndItsForwarder()
    {
        using var factory = new IntakeWebApplicationFactory();
        var ids = await SeedAsync(factory, FirstMailboxId, FirstMailboxAddress, count: 1);
        await StoreForwardedRouteAsync(factory, FirstMailboxId, FirstMailboxId + "-0");
        using var client = IntakeWebDriver.CreateClient(factory);

        var inbox = await GetHtmlAsync(client, "/Inbox");
        var detail = await GetHtmlAsync(client, "/Inbox/" + ids[0].ToString("D"));

        // The ledger's Sender cell is the proved original sender. The forwarder
        // is on the record's route line, not the row.
        Assert.Contains("original@qdosassist.co.uk", MailRow(inbox, ids[0]), StringComparison.Ordinal);
        Assert.Contains("original@qdosassist.co.uk", detail, StringComparison.Ordinal);
        Assert.Contains("Forwarded by A Sender", detail, StringComparison.Ordinal);
        Assert.Contains("sender@example.invalid", detail, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AMessageOpenedFromAScopeItIsNotInStillRendersWithTheWayBack()
    {
        using var factory = new IntakeWebApplicationFactory();
        var ids = await SeedAsync(factory, FirstMailboxId, FirstMailboxAddress, count: 1);
        using var client = IntakeWebDriver.CreateClient(factory);

        var html = await GetHtmlAsync(
            client,
            $"/Inbox/{ids[0]:D}?mailbox={TestMailboxId.From(SecondMailboxId):D}");

        Assert.Contains(
            "This message is no longer in the view you opened it from.",
            html,
            StringComparison.Ordinal);
        Assert.Contains("Back to Inbox", html, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ALinkedOrUnreceiptedMessageIsOutsideTheNoCaseFoundViewWhileAnUnlinkedMessageRemains()
    {
        using var factory = new IntakeWebApplicationFactory();
        await SeedAsync(factory, FirstMailboxId, FirstMailboxAddress, count: 3);
        await StoreClassificationAsync(factory, FirstMailboxId, FirstMailboxId + "-0");
        await StoreClassificationAsync(factory, FirstMailboxId, FirstMailboxId + "-1");
        var linkedMessageId = await MessageIdAsync(factory, FirstMailboxId, FirstMailboxId + "-0");
        var openMessageId = await MessageIdAsync(factory, FirstMailboxId, FirstMailboxId + "-1");
        var unreceiptedMessageId = await MessageIdAsync(factory, FirstMailboxId, FirstMailboxId + "-2");
        var linkedReceiptId = await ReceiptIdAsync(factory, FirstMailboxId, FirstMailboxId + "-0");
        var caseId = await ImageIntakeTestData.SeedCaseAsync(
            factory.Services, linkedReceiptId, "MAIL-NO-CASE-FOUND", nameof(CaseLifecycleState.Review));
        await MailboxIntakeTestData.LinkReceiptAsync(factory.Services, linkedReceiptId, caseId);

        using var client = IntakeWebDriver.CreateClient(factory);
        var linked = await GetHtmlAsync(
            client,
            $"/Inbox/{linkedMessageId:D}?queue=no_case_found");
        var unreceipted = await GetHtmlAsync(
            client,
            $"/Inbox/{unreceiptedMessageId:D}?queue=no_case_found");
        var open = await GetHtmlAsync(
            client,
            $"/Inbox/{openMessageId:D}?queue=no_case_found");

        Assert.Contains(
            "This message is no longer in the view you opened it from.",
            linked,
            StringComparison.Ordinal);
        Assert.Contains(
            "This message is no longer in the view you opened it from.",
            unreceipted,
            StringComparison.Ordinal);
        Assert.DoesNotContain(
            "This message is no longer in the view you opened it from.",
            open,
            StringComparison.Ordinal);
    }

    /// <summary>
    /// A message decided to be a Pre-Pegasus case has left No Case Found by
    /// that decision alone, so opened from that view it says so, and opened
    /// from All it does not.
    /// </summary>
    [Fact]
    public async Task APrePegasusCaseMessageIsOutsideTheNoCaseFoundViewAndInsideAll()
    {
        using var factory = new IntakeWebApplicationFactory();
        await SeedAsync(factory, FirstMailboxId, FirstMailboxAddress, count: 2);
        await StoreMailClassificationAsync(
            factory,
            FirstMailboxId,
            FirstMailboxId + "-0",
            MailClassificationResult.Classified(MailCategory.PrePegasusCase, [], "Fixture.", "fixture", 1));
        await StoreClassificationAsync(factory, FirstMailboxId, FirstMailboxId + "-1");
        var prePegasusMessageId = await MessageIdAsync(factory, FirstMailboxId, FirstMailboxId + "-0");
        var openMessageId = await MessageIdAsync(factory, FirstMailboxId, FirstMailboxId + "-1");

        using var client = IntakeWebDriver.CreateClient(factory);
        var fromNoCaseFound = await GetHtmlAsync(
            client,
            $"/Inbox/{prePegasusMessageId:D}?queue=no_case_found");
        var fromAll = await GetHtmlAsync(client, $"/Inbox/{prePegasusMessageId:D}");
        var open = await GetHtmlAsync(
            client,
            $"/Inbox/{openMessageId:D}?queue=no_case_found");

        Assert.Contains(
            "This message is no longer in the view you opened it from.",
            fromNoCaseFound,
            StringComparison.Ordinal);
        Assert.DoesNotContain(
            "This message is no longer in the view you opened it from.",
            fromAll,
            StringComparison.Ordinal);
        Assert.DoesNotContain(
            "This message is no longer in the view you opened it from.",
            open,
            StringComparison.Ordinal);
    }

    /// <summary>
    /// The outcome chip names the category for a Pre-Pegasus case, as it
    /// names Triage for a Triage request, instead of the scope the message
    /// has left.
    /// </summary>
    [Fact]
    public void ThePrePegasusCaseOutcomeChipNamesTheCategoryNotNoCaseFound()
    {
        var summary = new RetainedMailSummary(
            Guid.NewGuid(), Guid.NewGuid(), "desk@example.test", null, null, null,
            "Chasing QDOS26070", null, DateTimeOffset.UtcNow, true, 0,
            IntakeDecision.NeedsSorting, Guid.NewGuid(), null, null,
            Classification: MailClassificationResult.Classified(
                MailCategory.PrePegasusCase, [], "fixture", "fixture", 1));

        Assert.Equal(
            OperatorLabels.MailClassification(MailCategory.PrePegasusCase),
            Pegasus.Web.Pages.Mail.MessageModel.OutcomeLabel(summary));
        Assert.Equal(
            OperatorLabels.Inbox.NoCaseFound,
            Pegasus.Web.Pages.Mail.MessageModel.OutcomeLabel(summary with { Classification = null }));
    }

    [Fact]
    public async Task AnUnknownMessageIsNotFound()
    {
        using var factory = new IntakeWebApplicationFactory();
        using var client = IntakeWebDriver.CreateClient(factory);

        using var response = await client.GetAsync($"/Inbox/{Guid.NewGuid():D}");

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    /// <summary>
    /// Dismiss on the row (Inbox, 13 September): the message leaves every incoming
    /// scope and the counts, appears only under Dismissed, and Restore brings it
    /// back. Nothing is deleted.
    /// </summary>
    [Fact]
    public async Task DismissFromTheRowMovesTheMessageToDismissedAndRestoreBringsItBack()
    {
        using var factory = new IntakeWebApplicationFactory();
        var ids = await SeedAsync(factory, FirstMailboxId, FirstMailboxAddress, count: 2);
        using var client = IntakeWebDriver.CreateClient(factory);
        var dismissedId = ids[0];

        var list = await GetHtmlAsync(client, "/Inbox");
        var dismissForm = RowActionForm(list, "dismiss", dismissedId);
        using (var dismiss = await client.PostAsync(
            FormAction(dismissForm),
            new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["__RequestVerificationToken"] = FormInput(list, "__RequestVerificationToken"),
                ["id"] = dismissedId.ToString("D"),
                ["operationKey"] = FormInput(dismissForm, "operationKey")
            })))
        {
            Assert.Equal(HttpStatusCode.Redirect, dismiss.StatusCode);
            Assert.Equal("/Inbox", dismiss.Headers.Location?.OriginalString);
        }

        var incoming = await GetHtmlAsync(client, "/Inbox");
        Assert.DoesNotContain($"data-mail-row=\"{dismissedId:D}\"", incoming, StringComparison.OrdinalIgnoreCase);
        Assert.Contains($"data-mail-row=\"{ids[1]:D}\"", incoming, StringComparison.OrdinalIgnoreCase);

        var dismissed = await GetHtmlAsync(client, "/Inbox?folder=dismissed");
        Assert.Contains($"data-mail-row=\"{dismissedId:D}\"", dismissed, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain($"data-mail-row=\"{ids[1]:D}\"", dismissed, StringComparison.OrdinalIgnoreCase);
        var restoreForm = RowActionForm(dismissed, "restore", dismissedId);
        Assert.Contains("folder=dismissed", WebUtility.HtmlDecode(FormAction(restoreForm)), StringComparison.Ordinal);

        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var contextFactory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>();
            await using var context = await contextFactory.CreateDbContextAsync();
            Assert.NotNull(await context.RetainedMailboxMessages
                .Where(item => item.Id == dismissedId)
                .Select(item => item.DismissedAtUtc)
                .SingleAsync());
        }

        using (var restore = await client.PostAsync(
            WebUtility.HtmlDecode(FormAction(restoreForm)),
            new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["__RequestVerificationToken"] = FormInput(dismissed, "__RequestVerificationToken"),
                ["id"] = dismissedId.ToString("D"),
                ["operationKey"] = FormInput(restoreForm, "operationKey")
            })))
        {
            Assert.Equal(HttpStatusCode.Redirect, restore.StatusCode);
            Assert.Equal("/Inbox?folder=dismissed", restore.Headers.Location?.OriginalString);
        }

        Assert.Contains("No dismissed messages.", await GetHtmlAsync(client, "/Inbox?folder=dismissed"), StringComparison.Ordinal);
        Assert.Contains($"data-mail-row=\"{dismissedId:D}\"", await GetHtmlAsync(client, "/Inbox"), StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Ticked rows (operator, 15 October 2026): the row's own Dismiss, and
    /// Restore from the Dismissed scope, once per ticked message, each with its
    /// own history entry; an unticked message is untouched.
    /// </summary>
    [Fact]
    public async Task BulkDismissAndRestoreApplyTheSingleCommandToEachTickedMessage()
    {
        using var factory = new IntakeWebApplicationFactory();
        var ids = await SeedAsync(factory, FirstMailboxId, FirstMailboxAddress, count: 3);
        using var client = IntakeWebDriver.CreateClient(factory);
        var token = AntiforgeryToken(await GetHtmlAsync(client, "/Inbox"));
        Guid[] ticked = [ids[0], ids[1]];

        using (var dismiss = await client.PostAsync(
            "/Inbox?handler=BulkDismiss",
            BulkForm(token, ticked, ("operationKey", Guid.NewGuid().ToString("N")))))
        {
            Assert.Equal(HttpStatusCode.Redirect, dismiss.StatusCode);
            Assert.Equal("/Inbox", dismiss.Headers.Location?.OriginalString);
        }

        Assert.Equal(OperatorLabels.Inbox.DismissedNotice, Confirmation(await GetHtmlAsync(client, "/Inbox")));
        Assert.Equal(ticked.Order(), await DismissedMessagesAsync(factory));
        Assert.Equal(2, await DismissalHistoryCountAsync(factory, "retained_mail_dismissed"));

        using (var restore = await client.PostAsync(
            "/Inbox?folder=dismissed&handler=BulkRestore",
            BulkForm(token, ticked, ("operationKey", Guid.NewGuid().ToString("N")))))
        {
            Assert.Equal(HttpStatusCode.Redirect, restore.StatusCode);
            Assert.Equal("/Inbox?folder=dismissed", restore.Headers.Location?.OriginalString);
        }

        Assert.Equal(OperatorLabels.Inbox.RestoredNotice, Confirmation(await GetHtmlAsync(client, "/Inbox?folder=dismissed")));
        Assert.Empty(await DismissedMessagesAsync(factory));
        Assert.Equal(2, await DismissalHistoryCountAsync(factory, "retained_mail_restored"));
    }

    /// <summary>
    /// The same bulk form posted twice: Dismiss replays each message's keyed
    /// act, and the correction's second post finds the version it named
    /// already moved on, so neither writes a second history entry.
    /// </summary>
    [Fact]
    public async Task ABulkPostIsReplayedNotRepeated()
    {
        using var factory = new IntakeWebApplicationFactory();
        await SeedAsync(factory, FirstMailboxId, FirstMailboxAddress, count: 3);
        var messages = new Guid[3];
        for (var index = 0; index < messages.Length; index++)
        {
            await StoreClassificationAsync(factory, FirstMailboxId, $"{FirstMailboxId}-{index}");
            messages[index] = await MessageIdAsync(factory, FirstMailboxId, $"{FirstMailboxId}-{index}");
        }
        using var client = IntakeWebDriver.CreateClient(factory);
        var token = AntiforgeryToken(await GetHtmlAsync(client, "/Inbox"));
        var operationKey = Guid.NewGuid().ToString("N");

        for (var post = 0; post < 2; post++)
        {
            using var dismiss = await client.PostAsync(
                "/Inbox?handler=BulkDismiss",
                BulkForm(token, messages[..2], ("operationKey", operationKey)));
            Assert.Equal(HttpStatusCode.Redirect, dismiss.StatusCode);

        }

        Assert.Equal(2, await DismissalHistoryCountAsync(factory, "retained_mail_dismissed"));
    }

    [Fact]
    public async Task BulkPostsFailClosedOnAnInvalidListContextAndWithoutCaseworkRight()
    {
        using var factory = new IntakeWebApplicationFactory(useIntegrationTestAuthentication: true);
        await SeedAsync(factory, FirstMailboxId, FirstMailboxAddress, count: 2);
        var messages = new Guid[2];
        for (var index = 0; index < messages.Length; index++)
        {
            await StoreClassificationAsync(factory, FirstMailboxId, $"{FirstMailboxId}-{index}");
            messages[index] = await MessageIdAsync(factory, FirstMailboxId, $"{FirstMailboxId}-{index}");
        }
        using var client = IntakeWebDriver.CreateClient(factory);
        var token = AntiforgeryToken(await GetHtmlAsync(client, "/Inbox"));
        (string Name, string Value)[] correction =
        [
            ($"versions[{messages[0]:D}]", "1"),
            ($"versions[{messages[1]:D}]", "1"),
            ("ClassificationKey", MailCategories.Code(MailCategory.Cancellation)),
            ("CorrectionReason", "Reviewed retained evidence."),
            ("operationKey", Guid.NewGuid().ToString("N"))
        ];

        foreach (var route in new[]
        {
            "/Inbox?queue=not-a-category&handler=BulkDismiss",
            "/Inbox?sort=newest&handler=BulkDismiss",
            "/Inbox?folder=elsewhere&handler=BulkRestore",
            "/Inbox?folder=dismissed&handler=BulkDismiss",
            "/Inbox?handler=BulkRestore",
            "/Inbox?folder=sent&handler=BulkDismiss",
            "/Inbox?folder=deleted&handler=BulkDismiss"
        })
        {
            using var response = await client.PostAsync(route, BulkForm(token, messages, correction));
            Assert.True(HttpStatusCode.NotFound == response.StatusCode, $"{route} answered {response.StatusCode}.");
        }

        foreach (var route in new[]
        {
            "/Inbox?handler=BulkDismiss",
            "/Inbox?folder=dismissed&handler=BulkRestore"
        })
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, route)
            {
                Content = BulkForm(token, messages, correction)
            };
            request.Headers.Add("X-Test-Roleless", "1");
            using var roleless = await client.SendAsync(request);
            Assert.True(HttpStatusCode.Forbidden == roleless.StatusCode, $"{route} answered {roleless.StatusCode}.");
        }

        Assert.Empty(await DismissedMessagesAsync(factory));
        Assert.Equal(0, await DismissalHistoryCountAsync(factory, "retained_mail_dismissed"));
        Assert.Equal(0, await DismissalHistoryCountAsync(factory, "retained_mail_restored"));
        await using var scope = factory.Services.CreateAsyncScope();
        var contextFactory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>();
        await using var context = await contextFactory.CreateDbContextAsync();
        Assert.All(await context.IntakeMailClassificationDecisions.ToListAsync(), item => Assert.Equal(1, item.Version));
        Assert.Empty(await context.IntakeMailClassificationHistory.ToListAsync());
    }

    /// <summary>
    /// Row ticks and one bulk form: a tick in the gutter of every row in All incoming,
    /// No Case Found and Dismissed, each named by its message's subject; one form
    /// above the list with a bare count and Dismiss, or Restore in Dismissed. There
    /// is no Correct classification. The rendered form posts to each handler, and
    /// each applies to the messages it names.
    /// </summary>
    [Fact]
    public async Task TheListOffersTickboxesAndOneBulkFormInTheScopesTheDrawingShows()
    {
        using var factory = new IntakeWebApplicationFactory();
        var ids = await SeedAsync(factory, FirstMailboxId, FirstMailboxAddress, count: 3);
        for (var index = 0; index < ids.Length; index++)
        {
            // Each row reads New instruction; All lists every message either way.
            await StoreClassifiedInstructionAsync(factory, FirstMailboxId, $"{FirstMailboxId}-{index}");
        }
        using var client = IntakeWebDriver.CreateClient(factory);

        var incoming = await GetHtmlAsync(client, "/Inbox");
        Assert.Equal(1, CountOccurrences(incoming, "id=\"mail-bulk\""));
        Assert.Equal(3, RowTicks(incoming));
        Assert.Contains("<span class=\"inbox-bulk-count tabular\" data-bulk-count>0</span>", incoming, StringComparison.Ordinal);
        Assert.Contains($">{OperatorLabels.Inbox.Dismiss}</span>", Between(incoming, "id=\"mail-bulk\"", "</form>"), StringComparison.Ordinal);
        Assert.DoesNotContain("id=\"bulkClassifyDialog\"", incoming, StringComparison.Ordinal);
        Assert.Contains("hidden=\"", Between(incoming, "id=\"mail-bulk\"", ">"), StringComparison.Ordinal);
        foreach (var (id, index) in ids.Select((id, index) => (id, ids.Length - 1 - index)))
        {
            var row = MailRow(incoming, id);
            Assert.Contains($"aria-label=\"Message {index} from {FirstMailboxId}\"", row, StringComparison.Ordinal);
        }
        var noCaseFound = await GetHtmlAsync(client, "/Inbox?queue=no_case_found");
        Assert.Equal(3, RowTicks(noCaseFound));

        // The rendered form posts: Dismiss for two of the three ticked, then Restore from Dismissed.
        var token = AntiforgeryToken(incoming);
        var operationKey = HiddenValue(Between(incoming, "id=\"mail-bulk\"", "</form>"), "operationKey");
        using (var dismiss = await client.PostAsync(
            BulkAction(incoming, "BulkDismiss"),
            BulkForm(token, ids[..2], ("operationKey", operationKey))))
        {
            Assert.Equal(HttpStatusCode.Redirect, dismiss.StatusCode);
        }
        Assert.Equal(ids[..2].Order(), await DismissedMessagesAsync(factory));

        var dismissed = await GetHtmlAsync(client, "/Inbox?folder=dismissed");
        Assert.Equal(2, RowTicks(dismissed));
        Assert.Contains($">{OperatorLabels.Inbox.Restore}</span>", Between(dismissed, "id=\"mail-bulk\"", "</form>"), StringComparison.Ordinal);
        using (var restore = await client.PostAsync(
            BulkAction(dismissed, "BulkRestore"),
            BulkForm(
                AntiforgeryToken(dismissed),
                ids[..2],
                ("operationKey", HiddenValue(Between(dismissed, "id=\"mail-bulk\"", "</form>"), "operationKey")))))
        {
            Assert.Equal(HttpStatusCode.Redirect, restore.StatusCode);
        }
        Assert.Empty(await DismissedMessagesAsync(factory));
    }

    /// <summary>
    /// A refused correction shows its sentences where the operator sees them: on the
    /// record, beside the Case type a New instruction asks for, and on the list, in the
    /// dialog it came from, which opens again over the rows that were ticked.
    /// </summary>
    [Fact]
    public async Task ARefusedCorrectionIsVisibleOnTheRecordAndOnTheList()
    {
        using var factory = new IntakeWebApplicationFactory();
        var ids = await SeedAsync(factory, FirstMailboxId, FirstMailboxAddress, count: 2);
        for (var index = 0; index < ids.Length; index++)
        {
            await StoreClassificationAsync(factory, FirstMailboxId, $"{FirstMailboxId}-{index}");
        }
        using var client = IntakeWebDriver.CreateClient(factory);

        var record = await GetHtmlAsync(client, $"/Inbox/{ids[0]:D}");
        using (var refused = await client.PostAsync(
            ClassificationFormAction(record),
            new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["__RequestVerificationToken"] = AntiforgeryToken(record),
                ["ExpectedClassificationVersion"] = "1",
                ["ClassificationKey"] = "query",
                ["CorrectionReason"] = MailClassificationSelection.CorrectedFromInboxReason
            })))
        {
            Assert.Equal(HttpStatusCode.OK, refused.StatusCode);
            Assert.Contains(
                MailClassificationSelection.UnknownSelectionMessage,
                await refused.Content.ReadAsStringAsync(),
                StringComparison.Ordinal);
        }
    }

    /// <summary>
    /// Dismiss in the message dialog (v41 I10): the post names the message the list
    /// reads after this one, and the Inbox opens it; with none, the Inbox shows the list.
    /// </summary>
    [Fact]
    public async Task DismissInTheDialogLandsOnTheFollowingMessage()
    {
        using var factory = new IntakeWebApplicationFactory();
        var ids = await SeedAsync(factory, FirstMailboxId, FirstMailboxAddress, count: 3);
        using var client = IntakeWebDriver.CreateClient(factory);

        var dialog = await GetHtmlAsync(
            client, $"/Inbox/{ids[1]:D}?handler=Dialog&mailbox={FirstMailboxFilter}");
        var form = Regex.Match(
            dialog,
            "<form[^>]*data-message-dismissal=\"dismiss\"[^>]*>[\\s\\S]*?</form>").Value;
        var action = FormAction(form);
        Assert.Contains("dialog=true", action, StringComparison.Ordinal);
        Assert.Contains("name=\"next\"", form, StringComparison.Ordinal);

        using (var dismiss = await client.PostAsync(
            action,
            new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["__RequestVerificationToken"] = FormInput(dialog, "__RequestVerificationToken"),
                ["operationKey"] = FormInput(form, "operationKey"),
                ["next"] = ids[2].ToString("D")
            })))
        {
            Assert.Equal(HttpStatusCode.Redirect, dismiss.StatusCode);
            var location = dismiss.Headers.Location!.ToString();
            Assert.StartsWith("/Inbox?", location, StringComparison.Ordinal);
            Assert.Contains($"open={ids[2]:D}", location, StringComparison.Ordinal);
            Assert.Contains($"selected={ids[2]:D}", location, StringComparison.Ordinal);
            Assert.Contains($"mailbox={FirstMailboxFilter}", location, StringComparison.Ordinal);
        }
        Assert.Equal([ids[1]], await DismissedMessagesAsync(factory));

        // A message with no following one and none before it: the Inbox shows the list.
        var last = await GetHtmlAsync(client, $"/Inbox/{ids[2]:D}?handler=Dialog");
        var lastForm = Regex.Match(
            last,
            "<form[^>]*data-message-dismissal=\"dismiss\"[^>]*>[\\s\\S]*?</form>").Value;
        using (var dismissLast = await client.PostAsync(
            FormAction(lastForm),
            new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["__RequestVerificationToken"] = FormInput(last, "__RequestVerificationToken"),
                ["operationKey"] = FormInput(lastForm, "operationKey"),
                ["next"] = string.Empty
            })))
        {
            Assert.Equal(HttpStatusCode.Redirect, dismissLast.StatusCode);
            Assert.Equal("/Inbox", dismissLast.Headers.Location?.OriginalString);
        }
    }

    /// <summary>
    /// A Sent item is in a Case's Correspondence without being linked
    /// to it, as the Sent item of a send made for the Case. Opened from that
    /// Case, the dialog carries the Case back on its forms, states no Inbox
    /// scope, and its Dismiss lands on the Case's Correspondence.
    /// </summary>
    [Fact]
    public async Task ASentItemInACasesCorrespondenceReturnsToTheCase()
    {
        using var factory = new IntakeWebApplicationFactory(useIntegrationTestAuthentication: true);
        _ = Assert.Single(await SeedAsync(factory, FirstMailboxId, FirstMailboxAddress, count: 1));
        await StoreClassificationAsync(factory, FirstMailboxId, FirstMailboxId + "-0");
        var caseId = (await AcceptReceiptAsync(
            factory, await ReceiptIdAsync(factory, FirstMailboxId, FirstMailboxId + "-0"))).Identity.CaseId;
        await SeedSentMessageAsync(
            factory, FirstMailboxId, FirstMailboxAddress, "We can inspect the vehicle on Thursday at ten.");
        var sentId = await MessageIdAsync(factory, FirstMailboxId, SentMessageIdentity);
        await SeedCorrespondenceSendAsync(factory, caseId, FirstMailboxId, SentMessageIdentity);
        using var client = IntakeWebDriver.CreateClient(factory);

        // The Case's Correspondence lists the Sent item.
        var casePage = await GetHtmlAsync(client, $"/Cases/{caseId:D}?section=files");
        Assert.Contains($"data-mail-row=\"{sentId:D}\"", casePage, StringComparison.OrdinalIgnoreCase);

        var dialog = await GetHtmlAsync(
            client, $"/Inbox/{sentId:D}?handler=Dialog&returnCase={caseId:D}&returnSection=files");
        Assert.DoesNotContain(
            "This message is no longer in the view you opened it from.", dialog, StringComparison.Ordinal);
        var form = Regex.Match(
            dialog,
            "<form[^>]*data-message-dismissal=\"dismiss\"[^>]*>[\\s\\S]*?</form>").Value;
        var action = FormAction(form);
        Assert.Contains("dialog=true", action, StringComparison.Ordinal);
        Assert.Contains($"returnCase={caseId:D}", action, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("returnSection=files", action, StringComparison.Ordinal);

        using var dismiss = await client.PostAsync(
            action,
            new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["__RequestVerificationToken"] = FormInput(dialog, "__RequestVerificationToken"),
                ["operationKey"] = FormInput(form, "operationKey"),
                ["next"] = string.Empty
            }));
        Assert.Equal(HttpStatusCode.Redirect, dismiss.StatusCode);
        var location = dismiss.Headers.Location?.OriginalString ?? string.Empty;
        Assert.StartsWith($"/Cases/{caseId:D}?", location, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("section=files", location, StringComparison.Ordinal);
        Assert.EndsWith("#case-files-correspondence", location, StringComparison.Ordinal);
    }

    /// <summary>
    /// Opened from the Case it is linked to while the member of
    /// staff holds that Case's edit lease, the dialog offers neither Change nor
    /// Unlink for it; with no lease held it offers Unlink.
    /// </summary>
    [Fact]
    public async Task WhileTheCaseIsEditedItsDialogOffersNoChangeOrUnlink()
    {
        using var factory = new IntakeWebApplicationFactory(useIntegrationTestAuthentication: true);
        var messageId = Assert.Single(await SeedAsync(factory, FirstMailboxId, FirstMailboxAddress, count: 1));
        await StoreClassificationAsync(factory, FirstMailboxId, FirstMailboxId + "-0");
        var caseId = (await AcceptReceiptAsync(
            factory, await ReceiptIdAsync(factory, FirstMailboxId, FirstMailboxId + "-0"))).Identity.CaseId;
        using var client = IntakeWebDriver.CreateClient(factory);
        var fromCase = $"/Inbox/{messageId:D}?handler=Dialog&returnCase={caseId:D}&returnSection=files";

        var reading = await GetHtmlAsync(client, fromCase);
        Assert.Contains("data-dialog-open=\"unlinkCaseDialog\"", reading, StringComparison.Ordinal);

        // The signed-in Administrator takes the Case's edit lease, as Edit does.
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var workflow = await scope.ServiceProvider.GetRequiredService<ICaseWorkflowQueries>()
                .GetAsync(caseId, CancellationToken.None);
            _ = await scope.ServiceProvider.GetRequiredService<ILeaseCaseForEdit>().ClaimAsync(
                new ClaimCaseEditLeaseRequest(
                    caseId,
                    workflow!.Version,
                    ActionActor.Staff(DevelopmentOfflineIdentity.AdministratorId, [StaffRole.Administrator]),
                    $"dialog-edit-lease:{caseId:N}"),
                CancellationToken.None);
        }

        var editing = await GetHtmlAsync(client, fromCase);
        Assert.DoesNotContain("data-dialog-open=\"unlinkCaseDialog\"", editing, StringComparison.Ordinal);
        Assert.DoesNotContain("data-dialog-open=\"changeLinkedCaseDialog\"", editing, StringComparison.Ordinal);
        Assert.DoesNotContain("data-dialog=\"unlinkCaseDialog\"", editing, StringComparison.Ordinal);
        // The Inbox's own dialog is not the Case page's edit session.
        Assert.Contains(
            "data-dialog-open=\"unlinkCaseDialog\"",
            await GetHtmlAsync(client, $"/Inbox/{messageId:D}?handler=Dialog"),
            StringComparison.Ordinal);
    }

    /// <summary>
    /// Register images (v41 I17): the offer sits in the record's foot and its dialog
    /// posts from the record. The message's image-only receipt becomes a
    /// vehicle-images record under the registration staff give.
    /// </summary>
    [Fact]
    public async Task RegisterImagesPostsFromTheRecord()
    {
        using var factory = new IntakeWebApplicationFactory(
            "Development",
            true,
            recognitionEngine: new FakeVrmRecognitionEngine());
        using var client = IntakeWebDriver.CreateClient(factory);
        var receiptId = await MailboxIntakeTestData.SubmitAndProcessAsync(
            factory.Services,
            "vehicle.png",
            "image/png",
            Convert.FromBase64String(MultiFormatFixture.TinyPngBase64));
        var messageId = await TriageFromIntakeIntegrationTests.RetainAsThePollWouldAsync(
            factory, receiptId, "register-images", "Photographs of the vehicle");

        var record = await GetHtmlAsync(client, $"/Inbox/{messageId:D}");
        Assert.Contains("data-offered-action=\"RegisterImages\"", record, StringComparison.Ordinal);
        var form = AssociationForm(record, "RegisterImages");
        var fields = HiddenFields(form);
        fields["vehicleRegistration"] = "ab12 cde";
        fields["reason"] = "Staff read the registration from the retained image.";
        using (var register = await client.PostAsync(
            AssociationAction(form, "RegisterImages"),
            new FormUrlEncodedContent(fields)))
        {
            Assert.Equal(HttpStatusCode.Redirect, register.StatusCode);
            var landed = await GetHtmlAsync(client, register.Headers.Location!.ToString());
            Assert.Contains("Registered as vehicle images AB12CDE-01.", landed, StringComparison.Ordinal);
        }

        await using var scope = factory.Services.CreateAsyncScope();
        var receipt = await scope.ServiceProvider.GetRequiredService<IIntakeReceiptQueries>()
            .GetAsync(receiptId, CancellationToken.None);
        Assert.Equal(IntakeDecision.ImageIntakeRegistered, receipt!.Decision);
    }

    /// <summary>The action the rendered bulk form's control for a handler posts to.</summary>
    private static string BulkAction(string html, string handler)
    {
        var match = Regex.Match(html, $"formaction=\"(?<action>[^\"]*handler={handler}[^\"]*)\"");
        Assert.True(match.Success, $"The bulk control for {handler} was not rendered.");
        return WebUtility.HtmlDecode(match.Groups["action"].Value);
    }

    private static FormUrlEncodedContent BulkForm(
        string token,
        IEnumerable<Guid> ticked,
        params (string Name, string Value)[] fields)
    {
        var form = new List<KeyValuePair<string, string>> { new("__RequestVerificationToken", token) };
        form.AddRange(ticked.Select(id => new KeyValuePair<string, string>("ids", id.ToString("D"))));
        form.AddRange(fields.Select(field => new KeyValuePair<string, string>(field.Name, field.Value)));
        return new FormUrlEncodedContent(form);
    }

    /// <summary>The shell's one-time confirmation notice, or null when the page carries none.</summary>
    private static string? Confirmation(string html)
    {
        var match = Regex.Match(html, "data-confirmation>[\\s\\S]*?<span>(?<text>[^<]*)</span>");
        return match.Success ? WebUtility.HtmlDecode(match.Groups["text"].Value) : null;
    }

    private static async Task<Guid[]> DismissedMessagesAsync(IntakeWebApplicationFactory factory)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var contextFactory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>();
        await using var context = await contextFactory.CreateDbContextAsync();
        return (await context.RetainedMailboxMessages
            .Where(item => item.DismissedAtUtc != null)
            .Select(item => item.Id)
            .ToArrayAsync())
            .Order()
            .ToArray();
    }

    private static async Task<int> DismissalHistoryCountAsync(IntakeWebApplicationFactory factory, string eventKind)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var contextFactory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>();
        await using var context = await contextFactory.CreateDbContextAsync();
        return await context.ActionHistory
            .CountAsync(item => item.AggregateType == "retained_mail" && item.EventKind == eventKind);
    }

    /// <summary>
    /// The message record carries Dismiss (Restore once dismissed), and its
    /// files carry no outcome of their own (v54 D10): the outcome is the
    /// message's, said once in the head, and nothing links to a receipt.
    /// </summary>
    [Fact]
    public async Task TheMessageRecordDismissesAndItsFilesCarryNoOutcomeOfTheirOwn()
    {
        using var factory = new IntakeWebApplicationFactory();
        var messageId = Assert.Single(await SeedAsync(factory, FirstMailboxId, FirstMailboxAddress, count: 1));
        using var client = IntakeWebDriver.CreateClient(factory);

        var record = await GetHtmlAsync(client, $"/Inbox/{messageId:D}");
        Assert.Contains("data-message-dismissal=\"dismiss\"", record, StringComparison.Ordinal);
        Assert.DoesNotContain("data-record-kind", record, StringComparison.Ordinal);

        var files = Between(record, "data-mail-files", "</details>");
        Assert.Contains("estimate.pdf", files, StringComparison.Ordinal);
        Assert.DoesNotContain("class=\"status", files, StringComparison.Ordinal);
        Assert.DoesNotContain("Retained", files, StringComparison.Ordinal);
        // The seeded message has no intake receipt yet: nothing has an outcome to state.
        Assert.DoesNotContain("data-mail-outcome", record, StringComparison.Ordinal);

        var dismissForm = Regex.Match(record, "<form[^>]*data-message-dismissal=\"dismiss\"[^>]*>[\\s\\S]*?</form>").Value;
        using (var dismiss = await client.PostAsync(
            WebUtility.HtmlDecode(FormAction(dismissForm)),
            new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["__RequestVerificationToken"] = FormInput(record, "__RequestVerificationToken"),
                ["operationKey"] = FormInput(dismissForm, "operationKey")
            })))
        {
            Assert.Equal(HttpStatusCode.Redirect, dismiss.StatusCode);
            Assert.StartsWith($"/Inbox/{messageId:D}", dismiss.Headers.Location?.OriginalString ?? string.Empty, StringComparison.OrdinalIgnoreCase);
        }

        var dismissedRecord = await GetHtmlAsync(client, $"/Inbox/{messageId:D}?folder=dismissed");
        Assert.Contains("data-message-dismissal=\"restore\"", dismissedRecord, StringComparison.Ordinal);
        Assert.DoesNotContain("This message is no longer in the view you opened it from.", dismissedRecord, StringComparison.Ordinal);
    }

    /// <summary>
    /// The conversation is every kept message of it in the mailbox, received or
    /// sent, each marked with its direction (v54 D2), and all of it is in the
    /// one fragment: the folded message unfolds in place without a fetch.
    /// </summary>
    [Fact]
    public async Task TheDialogStacksTheConversationsSentAndReceivedMessagesWithTheirDirections()
    {
        using var factory = new IntakeWebApplicationFactory(useIntegrationTestAuthentication: true);
        var messageId = Assert.Single(await SeedAsync(factory, FirstMailboxId, FirstMailboxAddress, count: 1));
        await SeedSentMessageAsync(
            factory, FirstMailboxId, FirstMailboxAddress, "We can inspect the vehicle on Thursday at ten.");
        var sentId = await MessageIdAsync(factory, FirstMailboxId, SentMessageIdentity);
        using var client = IntakeWebDriver.CreateClient(factory);

        var fragment = await GetHtmlAsync(client, $"/Inbox/{messageId:D}?handler=Dialog");

        var stack = Between(fragment, "data-mail-stack", "<div class=\"dialog-foot\">");
        Assert.Equal(2, CountOccurrences(stack, "data-mail-msg="));
        var sent = stack.IndexOf($"data-mail-msg=\"{sentId:D}\" data-mail-dir=\"sent\"", StringComparison.Ordinal);
        var received = stack.IndexOf($"data-mail-msg=\"{messageId:D}\" data-mail-dir=\"received\"", StringComparison.Ordinal);
        Assert.True(sent >= 0 && received > sent, "The Sent message and the received one are not stacked oldest first.");
        Assert.Contains($">{OperatorLabels.Inbox.Sent}</span>", stack, StringComparison.Ordinal);
        Assert.Contains($">{OperatorLabels.Inbox.Received}</span>", stack, StringComparison.Ordinal);
        Assert.Contains("We can inspect the vehicle on Thursday at ten.", stack, StringComparison.Ordinal);
        Assert.Contains($"data-mail-msg=\"{messageId:D}\"", Assert.Single(OpenMessages(stack)), StringComparison.Ordinal);
    }

    /// <summary>
    /// The outcome is the message's, said once as a chip beside its Case in the
    /// head (v54 D12), however many files the message carries; the Case beside
    /// it carries the link, and no file row carries an outcome.
    /// </summary>
    [Fact]
    public async Task TheOutcomeIsSaidOnceInTheHeadForAMessageWithTwoAttachments()
    {
        using var factory = new IntakeWebApplicationFactory(useIntegrationTestAuthentication: true);
        var messageId = Assert.Single(await SeedAsync(
            factory,
            FirstMailboxId,
            FirstMailboxAddress,
            count: 1,
            attachments:
            [
                new("estimate.pdf", "application/pdf", 2048),
                new("front.jpg", "image/jpeg", 4096)
            ]));
        await StoreClassificationAsync(factory, FirstMailboxId, FirstMailboxId + "-0");
        var accepted = await AcceptReceiptAsync(
            factory, await ReceiptIdAsync(factory, FirstMailboxId, FirstMailboxId + "-0"));
        using var client = IntakeWebDriver.CreateClient(factory);

        var record = await GetHtmlAsync(client, $"/Inbox/{messageId:D}");

        Assert.Equal(1, CountOccurrences(record, "data-mail-outcome"));
        var bar = Between(record, "data-mail-context-bar", "</div>");
        Assert.Contains("data-mail-outcome=\"Case created\"", bar, StringComparison.Ordinal);
        Assert.Contains("<span class=\"status status--green\">Case created</span>", bar, StringComparison.Ordinal);
        Assert.Equal(1, CountOccurrences(bar, $"href=\"/Cases/{accepted.Identity.CaseId:D}\""));
        var files = Between(record, "data-mail-files", "</details>");
        Assert.Equal(2, CountOccurrences(files, "data-mail-file>"));
        Assert.DoesNotContain("class=\"status", files, StringComparison.Ordinal);
    }

    /// <summary>
    /// The sender's paragraphs (v54 D9): a blank line starts a paragraph and a
    /// single line break stays a line break inside it, in the dialog, which
    /// the Case page opens too.
    /// </summary>
    [Fact]
    public async Task ABlankLineStartsAParagraphAndASingleLineBreakStaysInIt()
    {
        using var factory = new IntakeWebApplicationFactory(useIntegrationTestAuthentication: true);
        var messageId = Assert.Single(await SeedAsync(
            factory,
            FirstMailboxId,
            FirstMailboxAddress,
            count: 1,
            body: "Good morning,\n\nThe vehicle is at the bodyshop.\nIt can be seen on Thursday.\n\nKind regards"));
        using var client = IntakeWebDriver.CreateClient(factory);

        var dialog = await GetHtmlAsync(client, $"/Inbox/{messageId:D}?handler=Dialog");
        var text = Between(dialog, "data-mail-text", "</div>");
        Assert.Matches(TwoLineParagraph, text);
        Assert.Matches(@"<p>\s*Good morning,\s*</p>", text);
    }

    /// <summary>One paragraph of two lines: one <c>p</c> holding a <c>br</c>.</summary>
    private const string TwoLineParagraph =
        @"<p>\s*The vehicle is at the bodyshop\.\s*<br\s*/?>\s*It can be seen on Thursday\.\s*</p>";

    /// <summary>Row gutter ticks, not the select-all whose attribute contains the same prefix.</summary>
    private static int RowTicks(string html) =>
        CountOccurrences(html, "data-mail-tick") - CountOccurrences(html, "data-mail-tick-all");

    private static string RowActionForm(string html, string action, Guid messageId)
    {
        var handler = string.Equals(action, "restore", StringComparison.OrdinalIgnoreCase)
            ? "Restore"
            : "Dismiss";
        var row = MailRow(html, messageId);
        var form = Regex.Match(
            row,
            $"<form\\b[^>]*\\bhandler={handler}\\b[^>]*>[\\s\\S]*?</form>",
            RegexOptions.IgnoreCase);
        Assert.True(form.Success, $"The {action} row action for {messageId:D} was not rendered.");
        return form.Value;
    }

    private static string ClassificationFormAction(string html) =>
        FormAction(Between(html, "id=\"mailClassificationForm\"", "</form>"));

    private static string FormAction(string form)
    {
        // Anchored on a preceding space so a handler query does not match.
        var match = Regex.Match(form, "\\saction=\"(?<action>[^\"]+)\"");
        Assert.True(match.Success, "The form has no action.");
        return WebUtility.HtmlDecode(match.Groups["action"].Value);
    }

    private static string FormInput(string html, string name)
    {
        var tag = Regex.Match(html, $"<input[^>]*name=\"{Regex.Escape(name)}\"[^>]*>");
        Assert.True(tag.Success, $"The input '{name}' was not rendered.");
        return WebUtility.HtmlDecode(Regex.Match(tag.Value, "value=\"(?<value>[^\"]*)\"").Groups["value"].Value);
    }

    private static async Task PostNotFoundAsync(
        HttpClient client,
        string route,
        IReadOnlyDictionary<string, string> fields)
    {
        using var response = await client.PostAsync(route, new FormUrlEncodedContent(fields));
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Fact]
    public async Task ANonmatchingThreadMemberIsMarkedOutsideTheActiveSearchView()
    {
        using var factory = new IntakeWebApplicationFactory();
        var ids = await SeedAsync(factory, FirstMailboxId, FirstMailboxAddress, count: 2);
        await StoreSearchProjectionAsync(
            factory,
            FirstMailboxId,
            FirstMailboxId + "-1",
            "Needle appears in the matching message.");
        await StoreSearchProjectionAsync(
            factory,
            FirstMailboxId,
            FirstMailboxId + "-0",
            "Different thread message body.");
        using var client = IntakeWebDriver.CreateClient(factory);

        var matching = await GetHtmlAsync(client, $"/Inbox/{ids[0]:D}?search=needle");
        var nonmatching = await GetHtmlAsync(client, $"/Inbox/{ids[1]:D}?search=needle");

        Assert.Contains("search=needle", matching, StringComparison.Ordinal);
        Assert.DoesNotContain(
            "This message is no longer in the view you opened it from.",
            matching,
            StringComparison.Ordinal);
        Assert.Contains(
            "This message is no longer in the view you opened it from.",
            nonmatching,
            StringComparison.Ordinal);
        Assert.Contains("search=needle", nonmatching, StringComparison.Ordinal);
    }

    /// <summary>The opening tags of the conversation's unfolded messages.</summary>
    private static string[] OpenMessages(string html) =>
        Regex.Matches(html, "<details\\b[^>]*\\sdata-mail-msg=[^>]*>")
            .Select(match => match.Value)
            .Where(tag => Regex.IsMatch(tag, "\\sopen(=|\\s|>)"))
            .ToArray();

    private static int CountOccurrences(string text, string value)
    {
        var count = 0;
        var index = text.IndexOf(value, StringComparison.Ordinal);
        while (index >= 0)
        {
            count++;
            index = text.IndexOf(value, index + value.Length, StringComparison.Ordinal);
        }

        return count;
    }

    private static string Between(string text, string start, string end)
    {
        var from = text.IndexOf(start, StringComparison.Ordinal);
        Assert.True(from >= 0, $"'{start}' was not rendered.");
        var to = text.IndexOf(end, from, StringComparison.Ordinal);
        Assert.True(to > from, $"'{end}' was not rendered after '{start}'.");
        return text[from..to];
    }

    private static string MailRow(string html, Guid messageId)
    {
        var marker = $"data-mail-row=\"{messageId:D}\"";
        var markerIndex = html.IndexOf(marker, StringComparison.Ordinal);
        Assert.True(markerIndex >= 0, $"The retained message row {messageId:D} was not rendered.");
        // The row's own actions cell is "inbox-row-actions": the boundary names the row class in full.
        const string rowStart = "<div class=\"inbox-row inbox-ledger-row";
        var start = html.LastIndexOf(rowStart, markerIndex, StringComparison.Ordinal);
        var next = html.IndexOf(rowStart, markerIndex + marker.Length, StringComparison.Ordinal);
        var end = next < 0 ? html.Length : next;
        Assert.True(start >= 0 && end > start, $"The retained message row {messageId:D} was incomplete.");
        return html[start..end];
    }

    private static string AssociationAction(string html, string handler)
    {
        var match = Regex.Match(
            html,
            $"<form method=\"post\" action=\"([^\"]*handler={Regex.Escape(handler)}[^\"]*)\"",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        Assert.True(match.Success, $"The {handler} confirmation action was not rendered.");
        return WebUtility.HtmlDecode(match.Groups[1].Value);
    }

    /// <summary>
    /// The one post a record's reason dialog makes (v41 I13): its rendered action and
    /// hidden fields, the reason, and the Case / PO the picker held, for a link.
    /// </summary>
    private static AssociationPost DialogSubmission(
        string html,
        string handler,
        string reason,
        string? caseReference = null)
    {
        var form = AssociationForm(html, handler);
        var fields = HiddenFields(form);
        fields["Reason"] = reason;
        if (caseReference is not null)
        {
            fields["caseReference"] = caseReference;
        }
        return new(AssociationAction(form, handler), fields);
    }

    private static string AssociationForm(string html, string handler)
    {
        var match = Regex.Match(
            html,
            $"<form method=\"post\" action=\"[^\"]*handler={Regex.Escape(handler)}[^\"]*\"[^>]*>.*?</form>",
            RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.CultureInvariant);
        Assert.True(match.Success, $"The {handler} form was not rendered.");
        return match.Value;
    }

    private static Dictionary<string, string> HiddenFields(string form) => Regex.Matches(
            form,
            "<input[^>]*name=\"([^\"]+)\"[^>]*value=\"([^\"]*)\"[^>]*>",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)
        .Cast<Match>()
        .ToDictionary(
            match => WebUtility.HtmlDecode(match.Groups[1].Value),
            match => WebUtility.HtmlDecode(match.Groups[2].Value),
            StringComparer.Ordinal);

    private static async Task AssertAssociationStateAsync(
        IntakeWebApplicationFactory factory,
        Guid receiptId,
        Guid? expectedCaseId,
        int expectedHistoryCount)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var contextFactory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>();
        await using var context = await contextFactory.CreateDbContextAsync();
        var association = await context.IntakeManualAssociations
            .SingleOrDefaultAsync(item => item.IntakeReceiptId == receiptId && item.IsActive);
        Assert.Equal(expectedCaseId, association?.CaseId);
        Assert.Equal(
            expectedHistoryCount,
            await context.IntakeMutationHistory.CountAsync(item => item.IntakeReceiptId == receiptId));
    }

    private static async Task<string?> CaseLeaseTokenAsync(
        IntakeWebApplicationFactory factory,
        Guid caseId)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var contextFactory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>();
        await using var context = await contextFactory.CreateDbContextAsync();
        return await context.CaseWorkflows
            .Where(item => item.CaseId == caseId)
            .Select(item => item.EditLeaseToken)
            .SingleAsync();
    }

    private sealed record AssociationPost(
        string Action,
        Dictionary<string, string> Fields);

    private sealed class ReleaseFailureGate
    {
        private int attempts;

        public int AttemptCount => Volatile.Read(ref attempts);

        public bool FailThisAttempt() => Interlocked.Increment(ref attempts) == 1;
    }

    /// <summary>The first link fails for good, as a Core refusal does; every later one is the real command.</summary>
    private sealed class FailingFirstLinkIntake(ILinkIntake inner, ReleaseFailureGate gate) : ILinkIntake
    {
        public Task ExecuteAsync(
            LinkIntakeRequest request,
            CancellationToken cancellationToken = default) =>
            gate.FailThisAttempt()
                ? Task.FromException(new InvalidOperationException("Fixture link failure."))
                : inner.ExecuteAsync(request, cancellationToken);
    }

    /// <summary>The real lease port, whose first release times out.</summary>
    private sealed class FailOnceReleaseLeases(
        ILeaseCaseForEdit leases,
        ReleaseFailureGate failures) : ILeaseCaseForEdit
    {
        public Task<CaseEditRequestRaised> RaiseRequestAsync(RaiseCaseEditRequestRequest request, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task AnswerRequestAsync(AnswerCaseEditRequestRequest request, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<CaseEditRequestView> ReadRequestAsync(Guid caseId, ActionActor actor, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<CaseEditLease> ClaimAsync(
            ClaimCaseEditLeaseRequest request,
            CancellationToken cancellationToken) =>
            leases.ClaimAsync(request, cancellationToken);

        public Task<CaseEditLease> HeartbeatAsync(
            HeartbeatCaseEditLeaseRequest request,
            CancellationToken cancellationToken) =>
            leases.HeartbeatAsync(request, cancellationToken);

        public Task<CaseEditLease?> ResumeAsync(
            ResumeCaseEditLeaseRequest request,
            CancellationToken cancellationToken) =>
            leases.ResumeAsync(request, cancellationToken);

        public Task ReleaseAsync(
            ReleaseCaseEditLeaseRequest request,
            CancellationToken cancellationToken) =>
            failures.FailThisAttempt()
                ? Task.FromException(new TimeoutException("Fixture release timeout."))
                : leases.ReleaseAsync(request, cancellationToken);
    }

    /// <summary>
    /// Retains <paramref name="count"/> messages in a mailbox, classifies each and
    /// accepts its receipt into a Case, the way <c>TheInboxPagesSendTheirPinnedStatements</c> seeds its one.
    /// </summary>
    private static async Task<Guid[]> SeedAcceptedMessagesAsync(
        IntakeWebApplicationFactory factory,
        string mailboxId,
        string mailboxAddress,
        int count)
    {
        var messageIds = await SeedAsync(factory, mailboxId, mailboxAddress, count);
        for (var index = 0; index < count; index++)
        {
            var immutableMessageId = $"{mailboxId}-{index}";
            await StoreClassificationAsync(factory, mailboxId, immutableMessageId);
            _ = await AcceptReceiptAsync(
                factory, await ReceiptIdAsync(factory, mailboxId, immutableMessageId));
        }

        return messageIds;
    }

    /// <summary>
    /// Accepts a seeded mailbox receipt through the real acceptance command, so
    /// the resulting case is genuinely this receipt's own.
    /// </summary>
    private static async Task<CaseAcceptanceOutcome> AcceptReceiptAsync(
        IntakeWebApplicationFactory factory,
        Guid receiptId)
    {
        await SeedPrincipalAsync(factory.Services);
        await using var scope = factory.Services.CreateAsyncScope();
        var contextFactory = scope.ServiceProvider
            .GetRequiredService<IDbContextFactory<PegasusDbContext>>();
        long version;
        await using (var context = await contextFactory.CreateDbContextAsync())
        {
            version = await context.IntakeReceipts
                .AsNoTracking()
                .Where(item => item.Id == receiptId)
                .Select(item => item.Version)
                .SingleAsync();
        }

        return await scope.ServiceProvider.GetRequiredService<IAcceptIntake>()
            .ExecuteAsync(
                new(
                    receiptId,
                    version,
                    ActionActor.Staff(Guid.NewGuid(), [StaffRole.User]),
                    $"mail-unlink-accept:{Guid.NewGuid():N}",
                    CaseType.Inspection,
                    QdosPrincipal.Code,
                    new(true, true)),
                CancellationToken.None);
    }

    /// <summary>
    /// QDOS is one of the shared foundation migration's seeded principals, so
    /// this resolves the seed rather than inserting a second one of its own.
    /// </summary>
    private static async Task SeedPrincipalAsync(IServiceProvider services) =>
        await SeededPrincipals.QdosAsync(services);

    private static async Task<CaseLifecycleState> ReadCaseStateAsync(
        IServiceProvider services,
        Guid caseId)
    {
        await using var scope = services.CreateAsyncScope();
        var contextFactory = scope.ServiceProvider
            .GetRequiredService<IDbContextFactory<PegasusDbContext>>();
        await using var context = await contextFactory.CreateDbContextAsync();
        var state = await context.CaseWorkflows
            .AsNoTracking()
            .Where(item => item.CaseId == caseId)
            .Select(item => item.State)
            .SingleAsync();
        return Enum.Parse<CaseLifecycleState>(state);
    }

    private static async Task<Guid> ReceiptIdAsync(
        IntakeWebApplicationFactory factory,
        string mailboxId,
        string messageId)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var contextFactory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>();
        await using var context = await contextFactory.CreateDbContextAsync();
        var externalToken = $"{mailboxId.Length}:{mailboxId}{messageId}";
        return await context.IntakeReceipts
            .Where(item => item.SourceChannel == "mailbox" && item.ExternalReceiptToken == externalToken)
            .Select(item => item.Id)
            .SingleAsync();
    }

    /// <summary>
    /// Retains one of a receipt's attachments as an asset, labelled as the
    /// attachment search document that maps it to the message's file, with
    /// confirmed Box custody when <paramref name="heldInBox"/>.
    /// </summary>
    private static async Task SeedAttachmentAssetAsync(
        IntakeWebApplicationFactory factory,
        Guid receiptId,
        int attachmentOrdinal,
        Guid assetId,
        string fileName,
        string mediaType,
        bool heldInBox)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var contextFactory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>();
        await using var context = await contextFactory.CreateDbContextAsync();
        var sourceLabel = $"message, attachment {attachmentOrdinal + 1}";
        var asset = new IntakeAssetEntity
        {
            Id = assetId,
            IntakeReceiptId = receiptId,
            SourceLabel = sourceLabel,
            FileName = fileName,
            MediaType = mediaType,
            Kind = "attachment",
            Disposition = "attachment",
            ContentLength = 2048,
            ContentHash = new string('A', 64),
            StorageKey = $"test:{assetId:N}"
        };
        if (heldInBox)
        {
            asset.ConfirmCustody($"box-file-{assetId:N}", $"box-version-{assetId:N}", "box-folder");
        }
        context.Set<IntakeAssetEntity>().Add(asset);
        context.Set<IntakeSearchDocumentEntity>().Add(new IntakeSearchDocumentEntity
        {
            Id = Guid.NewGuid(),
            IntakeReceiptId = receiptId,
            Ordinal = 100 + attachmentOrdinal,
            AttachmentOrdinal = attachmentOrdinal,
            SourceLabel = sourceLabel,
            AttachmentFileName = fileName
        });
        await context.SaveChangesAsync();
    }

    private static async Task<Guid> MessageIdAsync(
        IntakeWebApplicationFactory factory,
        string mailboxId,
        string immutableMessageId)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var contextFactory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>();
        await using var context = await contextFactory.CreateDbContextAsync();
        return await context.RetainedMailboxMessages
            .Where(item => item.MailboxId == TestMailboxId.From(mailboxId) && item.ImmutableMessageId == immutableMessageId)
            .Select(item => item.Id)
            .SingleAsync();
    }

    private static async Task<string> CaseReferenceAsync(
        IntakeWebApplicationFactory factory,
        Guid caseId)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var contextFactory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>();
        await using var context = await contextFactory.CreateDbContextAsync();
        return await context.Cases
            .Where(item => item.Id == caseId)
            .Select(item => item.Reference)
            .SingleAsync();
    }

    private static string AntiforgeryToken(string html)
    {
        var match = Regex.Match(
            html,
            "<input[^>]*name=\"__RequestVerificationToken\"[^>]*value=\"([^\"]+)\"",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        Assert.True(match.Success, "The antiforgery token was not rendered.");
        return WebUtility.HtmlDecode(match.Groups[1].Value);
    }

    private static string HiddenValue(string html, string name)
    {
        var match = Regex.Match(
            html,
            $"<input[^>]*name=\"{Regex.Escape(name)}\"[^>]*value=\"([^\"]*)\"",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        Assert.True(match.Success, $"The hidden input '{name}' was not rendered.");
        return WebUtility.HtmlDecode(match.Groups[1].Value);
    }

    /// <summary>Makes a seeded mailbox able to send: Outgoing, with its Sent Items and a generation.</summary>
    private static async Task MakeSendReadyAsync(IntakeWebApplicationFactory factory, string mailboxId)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var contextFactory = scope.ServiceProvider
            .GetRequiredService<IDbContextFactory<PegasusDbContext>>();
        await using var context = await contextFactory.CreateDbContextAsync();
        var mailbox = await context.ApprovedMailboxes.SingleAsync(item => item.Id == TestMailboxId.From(mailboxId));
        mailbox.AllowOutgoing = true;
        mailbox.SentFolderIdentity = "sent-items";
        mailbox.MailboxGeneration = Math.Max(1, mailbox.MailboxGeneration);
        await context.SaveChangesAsync();
    }

    private static async Task<Guid[]> SeedAsync(
        IntakeWebApplicationFactory factory,
        string mailboxId,
        string mailboxAddress,
        int count,
        DateTimeOffset? lastCompletedAtUtc = null,
        IReadOnlyList<RetainedMailboxAttachment>? attachments = null,
        string? body = null)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var contextFactory = scope.ServiceProvider
            .GetRequiredService<IDbContextFactory<PegasusDbContext>>();
        await using (var context = await contextFactory.CreateDbContextAsync())
        {
            var approvedMailboxId = await TestMailboxId.EnsureApprovedAsync(
                context, mailboxId, mailboxAddress, NowUtc.AddDays(-1));
            if (!await context.ApprovedInboxPollStates.AnyAsync(item => item.ApprovedMailboxId == approvedMailboxId))
            {
                context.ApprovedInboxPollStates.Add(new()
                {
                    ApprovedMailboxId = approvedMailboxId,
                    MailboxAddress = mailboxAddress,
                    ScopeFingerprint = new string('A', 64),
                    ActivatedAtUtc = NowUtc.AddDays(-1),
                    DueAtUtc = NowUtc,
                    LastCompletedAtUtc = lastCompletedAtUtc ?? NowUtc.AddMinutes(-1)
                });
                await context.SaveChangesAsync();
            }
        }

        var store = scope.ServiceProvider.GetRequiredService<EfRetainedMailboxMessageStore>();
        for (var index = 0; index < count; index++)
        {
            var identity = $"{mailboxId}-{index}";
            await store.RetainAsync(
                new(
                    TestMailboxId.From(mailboxId),
                    mailboxAddress,
                    identity,
                    $"{mailboxId.Length}:{mailboxId}{identity}",
                    NowUtc.AddMinutes(-count + index),
                    1024,
                    new string('A', 64),
                    new(
                        "inbox",
                        $"conversation-{mailboxId}",
                        $"<{identity}@example.invalid>",
                        [],
                        "sender@example.invalid",
                        "A Sender",
                        ["intake@collisionengineers.co.uk"],
                        [],
                        // A reader stores the sender as the reply address when the message names no Reply-To.
                        ["sender@example.invalid"],
                        $"Message {index} from {mailboxId}",
                        body ?? "Please inspect the vehicle at the address supplied.",
                        attachments ?? [new("estimate.pdf", "application/pdf", 2048)],
                        IsRead: false),
                    NowUtc),
                CancellationToken.None);
        }

        await using var readContext = await contextFactory.CreateDbContextAsync();
        return await readContext.RetainedMailboxMessages
            .AsNoTracking()
            .Where(item => item.MailboxId == TestMailboxId.From(mailboxId))
            .OrderByDescending(item => item.ReceivedAtUtc)
            .Select(item => item.Id)
            .ToArrayAsync();
    }

    /// <summary>The immutable id of the message <see cref="SeedSentMessageAsync"/> keeps.</summary>
    private const string SentMessageIdentity = "sent-0";

    /// <summary>
    /// Keeps a message staff sent from the mailbox, in its Sent Items and in the
    /// conversation <see cref="SeedAsync"/> keeps its messages in, half an hour
    /// before them.
    /// </summary>
    private static async Task SeedSentMessageAsync(
        IntakeWebApplicationFactory factory,
        string mailboxId,
        string mailboxAddress,
        string body)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<EfRetainedMailboxMessageStore>().RetainAsync(
            new(
                TestMailboxId.From(mailboxId),
                mailboxAddress,
                SentMessageIdentity,
                $"{mailboxId.Length}:{mailboxId}{SentMessageIdentity}",
                NowUtc.AddMinutes(-30),
                1024,
                new string('C', 64),
                new(
                    "sent-items",
                    $"conversation-{mailboxId}",
                    $"<{SentMessageIdentity}@example.invalid>",
                    [],
                    mailboxAddress,
                    "Desk",
                    ["sender@example.invalid"],
                    [],
                    [],
                    $"Inspection for {mailboxId}",
                    body,
                    [],
                    IsRead: true),
                NowUtc,
                MailFolderScope.Sent),
            CancellationToken.None);
    }

    /// <summary>
    /// A send made for the Case that its Sent item <paramref name="immutableMessageId"/>
    /// in <paramref name="mailboxId"/> was observed for, so the Case's
    /// Correspondence lists that Sent item.
    /// </summary>
    private static async Task SeedCorrespondenceSendAsync(
        IntakeWebApplicationFactory factory,
        Guid caseId,
        string mailboxId,
        string immutableMessageId)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var contextFactory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>();
        await using var context = await contextFactory.CreateDbContextAsync();
        var operationId = Guid.NewGuid();
        context.Set<StaffMailSendOperationEntity>().Add(new()
        {
            Id = operationId,
            ActorKind = ActorKind.Staff,
            ActorSubjectId = DevelopmentOfflineIdentity.AdministratorId.ToString("D"),
            MailboxId = TestMailboxId.From(mailboxId),
            MailboxGeneration = 1,
            OperationKey = $"case-correspondence-{operationId:N}",
            PayloadHash = new string('d', 64),
            Purpose = Pegasus.Core.Operations.StaffMailPurpose.GeneralCorrespondence,
            ContextId = caseId,
            ContextVersion = 1,
            ComposeMode = Pegasus.Core.Operations.StaffMailComposeMode.New,
            RecipientsJson = "[]",
            Subject = "Inspection",
            Body = "We can inspect the vehicle on Thursday at ten.",
            AttachmentsJson = "[]",
            State = Pegasus.Core.Operations.StaffMailState.Sent,
            AttemptStage = Pegasus.Core.Operations.StaffMailAttemptStage.ObserveSent,
            CorrelationMarker = $"marker-{operationId:N}",
            CreatedAtUtc = NowUtc.AddMinutes(-32),
            RequestedAtUtc = NowUtc.AddMinutes(-32),
            ObservedSentImmutableMessageId = immutableMessageId,
            ProviderSentAtUtc = NowUtc.AddMinutes(-31),
            ObservedSentAtUtc = NowUtc.AddMinutes(-30),
            Version = 3,
            ConcurrencyToken = Guid.NewGuid()
        });
        await context.SaveChangesAsync();
    }

    private static Task StoreForwardedRouteAsync(
        IntakeWebApplicationFactory factory,
        string mailboxId,
        string messageId) =>
        StoreOutcomeReceiptAsync(factory, mailboxId, messageId, IntakeDecision.NeedsSorting);

    private static async Task StoreOutcomeReceiptAsync(
        IntakeWebApplicationFactory factory,
        string mailboxId,
        string messageId,
        IntakeDecision decision)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<IIntakeReceiptStore>().StoreAsync(
            new(
                SourceFileName: "forwarded.eml",
                MediaType: "message/rfc822",
                SourceLength: 1,
                SourceHash: new string('B', 64),
                SourceIdentity: new(IntakeSourceChannel.Mailbox, mailboxId.Length + ":" + mailboxId + messageId),
                ReceivedAtUtc: NowUtc,
                ProcessedAtUtc: NowUtc,
                Actor: "system-worker:approved-inbox-poller",
                Decision: decision,
                DecisionReason: "Fixture evaluation.",
                Evidence: [],
                Fields: [],
                InstructionDraft: null,
                MissingFields: [],
                FailureCode: null,
                FailureReason: null,
                SourceReaderKey: "protocol_reader",
                SourceReaderVersion: "1",
                ExtractionPolicyKey: "protocol_policy",
                ExtractionPolicyVersion: 1,
                Assets: [],
                MailRouteDecision: new(
                    MailRouteDisposition.Accepted,
                    new("QDOS", MailRouteKind.DirectPrincipal, "QDOS"),
                    [],
                    "Fixture accepted route.",
                    "qdos_mail_route",
                    1,
                    [new("desk@collisionengineers.co.uk", "transport")],
                    [new("original@qdosassist.co.uk", "inline forward")],
                    new("original@qdosassist.co.uk", "inline forward"))),
            CancellationToken.None);
    }

    private static async Task StoreClassificationAsync(
        IntakeWebApplicationFactory factory,
        string mailboxId,
        string messageId)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<IIntakeReceiptStore>().StoreAsync(
            new(
                SourceFileName: "classified.eml",
                MediaType: "message/rfc822",
                SourceLength: 1,
                SourceHash: new string('D', 64),
                SourceIdentity: new(IntakeSourceChannel.Mailbox, mailboxId.Length + ":" + mailboxId + messageId),
                ReceivedAtUtc: NowUtc,
                ProcessedAtUtc: NowUtc,
                Actor: "system-worker:approved-inbox-poller",
                Decision: IntakeDecision.NeedsSorting,
                DecisionReason: "Fixture evaluation.",
                Evidence: [],
                Fields: [],
                InstructionDraft: null,
                MissingFields: [],
                FailureCode: null,
                FailureReason: null,
                SourceReaderKey: "protocol_reader",
                SourceReaderVersion: "1",
                ExtractionPolicyKey: "protocol_policy",
                ExtractionPolicyVersion: 1,
                Assets: [],
                MailClassificationDecision: MailClassificationResult.Unclassified(
                    [new("sender-domain", false, "The sender domain is not recognized.")],
                    "No supported category matched.",
                    "shared-mail-policy",
                    3)),
            CancellationToken.None);
    }

    private static async Task StoreMailClassificationAsync(
        IntakeWebApplicationFactory factory,
        string mailboxId,
        string messageId,
        MailClassificationResult classification)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<IIntakeReceiptStore>().StoreAsync(
            new(
                SourceFileName: "mail-view.eml",
                MediaType: "message/rfc822",
                SourceLength: 1,
                SourceHash: new string('F', 64),
                SourceIdentity: new(
                    IntakeSourceChannel.Mailbox,
                    mailboxId.Length + ":" + mailboxId + messageId),
                ReceivedAtUtc: NowUtc,
                ProcessedAtUtc: NowUtc,
                Actor: "system-worker:approved-inbox-poller",
                Decision: IntakeDecision.NeedsSorting,
                DecisionReason: "Fixture evaluation.",
                Evidence: [],
                Fields: [],
                InstructionDraft: null,
                MissingFields: [],
                FailureCode: null,
                FailureReason: null,
                SourceReaderKey: "protocol_reader",
                SourceReaderVersion: "1",
                ExtractionPolicyKey: "protocol_policy",
                ExtractionPolicyVersion: 1,
                Assets: [],
                MailClassificationDecision: classification),
            CancellationToken.None);
    }

    private static async Task StoreClassifiedInstructionAsync(
        IntakeWebApplicationFactory factory,
        string mailboxId,
        string messageId)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<IIntakeReceiptStore>().StoreAsync(
            new(
                SourceFileName: "classified-instruction.eml",
                MediaType: "message/rfc822",
                SourceLength: 1,
                SourceHash: new string('E', 64),
                SourceIdentity: new(IntakeSourceChannel.Mailbox, mailboxId.Length + ":" + mailboxId + messageId),
                ReceivedAtUtc: NowUtc,
                ProcessedAtUtc: NowUtc,
                Actor: "system-worker:approved-inbox-poller",
                Decision: IntakeDecision.NeedsSorting,
                DecisionReason: "Fixture evaluation.",
                Evidence: [],
                Fields: [],
                InstructionDraft: null,
                MissingFields: [],
                FailureCode: null,
                FailureReason: null,
                SourceReaderKey: "protocol_reader",
                SourceReaderVersion: "1",
                ExtractionPolicyKey: "protocol_policy",
                ExtractionPolicyVersion: 1,
                Assets: [],
                MailClassificationDecision: MailClassificationResult.Classified(
                    MailCategory.NewInstruction,
                    [new("attachment.engineer-notification", true, "An attached document contains the generated title.")],
                    "An accepted Inspection instruction was recognised.",
                    "qdos_mail_classification",
                    3)),
            CancellationToken.None);
    }

    private sealed class MovableTimeProvider(DateTimeOffset utcNow) : TimeProvider
    {
        private DateTimeOffset now = utcNow;

        internal void Advance(TimeSpan amount) => now = now.Add(amount);

        public override DateTimeOffset GetUtcNow() => now;
    }

    /// <summary>
    /// C08: <see cref="CorrectRetainedMailClassification"/>'s store, recorded
    /// rather than backed by real persistence — no read/open/preview/filter
    /// path calls it, so a call here is itself the proof of an accidental
    /// write.
    /// </summary>
    private sealed class RecordingClassificationStore : IRetainedMailClassificationStore
    {
        public int CorrectionCalls { get; private set; }

        public Task<MailClassificationDossier?> GetClassificationAsync(
            Guid messageId, CancellationToken cancellationToken) =>
            Task.FromResult<MailClassificationDossier?>(null);

        public Task<MailClassificationCorrectionResult> AppendCorrectionAsync(
            Guid messageId,
            int expectedVersion,
            MailClassificationResult before,
            MailClassificationResult after,
            ActionActor actor,
            string reason,
            DateTimeOffset correctedAtUtc,
            CancellationToken cancellationToken)
        {
            CorrectionCalls++;
            throw new InvalidOperationException(
                "A read-only mail workspace action attempted to write a classification correction.");
        }
    }

    private static async Task StoreSearchProjectionAsync(
        IntakeWebApplicationFactory factory,
        string mailboxId,
        string messageId,
        string body,
        string? principalCode = null)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<IIntakeReceiptStore>().StoreAsync(
            new(
                SourceFileName: "search.eml",
                MediaType: "message/rfc822",
                SourceLength: 1,
                SourceHash: new string('F', 64),
                SourceIdentity: new(
                    IntakeSourceChannel.Mailbox,
                    mailboxId.Length + ":" + mailboxId + messageId),
                ReceivedAtUtc: NowUtc,
                ProcessedAtUtc: NowUtc,
                Actor: "system-worker:approved-inbox-poller",
                Decision: IntakeDecision.NeedsSorting,
                DecisionReason: "Fixture evaluation.",
                Evidence: [],
                Fields: [],
                InstructionDraft: null,
                MissingFields: [],
                FailureCode: null,
                FailureReason: null,
                SourceReaderKey: "protocol_reader",
                SourceReaderVersion: "1",
                ExtractionPolicyKey: "protocol_policy",
                ExtractionPolicyVersion: 1,
                Assets: [],
                MailRouteDecision: principalCode is null
                    ? null
                    : new(
                        MailRouteDisposition.Accepted,
                        new(principalCode, MailRouteKind.DirectPrincipal, principalCode),
                        [],
                        "Fixture accepted route.",
                        "fixture_mail_route",
                        1,
                        [],
                        [],
                        null),
                SearchDocuments: [new("message body", null, body)]),
            CancellationToken.None);
    }

}
