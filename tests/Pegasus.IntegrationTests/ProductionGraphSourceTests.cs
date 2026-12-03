using System.Net;
using System.Security.Cryptography;
using System.Text;
using Azure.Core;
using Microsoft.Extensions.Logging;
using MimeKit;
using Pegasus.Core.Identity;
using Pegasus.Core.Intake;
using Pegasus.Core.Operations;
using Pegasus.Core.Workflow;
using Pegasus.Infrastructure.Email;
using Pegasus.Infrastructure.Intake;

namespace Pegasus.IntegrationTests;

public sealed class ProductionGraphSourceTests
{
    [Fact]
    public async Task StaffMailCreatesDraftWithImmutablePreferenceAndOperationMarker()
    {
        HttpRequestMessage? observed = null;
        string? body = null;
        var handler = new DelegateHandler(request =>
        {
            observed = request;
            body = request.Content!.ReadAsStringAsync().GetAwaiter().GetResult();
            return Response(HttpStatusCode.Created, "{\"id\":\"immutable-draft\"}");
        });
        var options = Options();
        var sender = new GraphStaffMailSender(
            new GraphMailClient(new FixedCredential(), options.BaseUri, new HttpClient(handler)),
            new HttpClient(new DelegateHandler(_ => throw new InvalidOperationException())),
            new UploadProgressFake());
        var operationId = Guid.NewGuid();
        var mailboxId = Guid.NewGuid();

        var result = await sender.CreateDraftAsync(
            new(mailboxId, "mailbox-id", 4, 10_000_000),
            Operation(operationId) with { PayloadHash = "PAYLOAD-HASH" },
            StaffCommand(operationId) with
            {
                ApprovedMailboxId = mailboxId,
                ExpectedMailboxGeneration = 4
            },
            CancellationToken.None);

        Assert.Equal("immutable-draft", result.ImmutableDraftId);
        Assert.Equal(HttpMethod.Post, observed!.Method);
        Assert.Equal("/v1.0/users/mailbox-id/messages", observed.RequestUri!.AbsolutePath);
        Assert.Equal("IdType=\"ImmutableId\"", observed.Headers.GetValues("Prefer").Single());
        await using var mimeBytes = new MemoryStream(Convert.FromBase64String(body!));
        var message = await MimeMessage.LoadAsync(mimeBytes);
        Assert.Equal(operationId.ToString("D"), message.Headers["X-Pegasus-Operation-Id"]);
        Assert.Equal(mailboxId.ToString("D"), message.Headers["X-Pegasus-Mailbox-Id"]);
        Assert.Equal("4", message.Headers["X-Pegasus-Mailbox-Generation"]);
        Assert.Equal("PAYLOAD-HASH", message.Headers["X-Pegasus-Payload-Sha256"]);
        Assert.Equal("Subject", message.Subject);
        Assert.NotNull(message.TextBody);
        Assert.Equal("Body", message.TextBody.TrimEnd('\r', '\n'));
        Assert.Equal("recipient@example.invalid", Assert.Single(message.To.Mailboxes).Address);
    }

    /// <summary>
    /// The approved-mailbox search walks each mailbox's folders, hidden and
    /// child folders and every page included, and issues Graph's message
    /// search in each folder that holds mail, with the quoted term, the header
    /// fields and the cap and no ordering. The hits come back newest first; a
    /// mailbox the tenant refuses is reported unavailable beside the one that
    /// answered, and the result is still available.
    /// </summary>
    [Fact]
    public async Task ApprovedMailboxSearchSearchesEveryFolderHoldingMailAndReportsARefusedMailboxUnavailable()
    {
        var requests = new System.Collections.Concurrent.ConcurrentQueue<HttpRequestMessage>();
        static string Hit(string id, string received) =>
            $$$"""{"value":[{"id":"{{{id}}}","subject":"RE: QDOS26070","from":{"emailAddress":{"address":"claims@example.invalid"}},"receivedDateTime":"{{{received}}}","bodyPreview":"Chasing the report"}]}""";
        var handler = new DelegateHandler(request =>
        {
            requests.Enqueue(request);
            var path = request.RequestUri!.AbsolutePath;
            var query = request.RequestUri.Query;
            return path switch
            {
                _ when path.StartsWith("/v1.0/users/refused/", StringComparison.Ordinal) => Response(HttpStatusCode.Forbidden, "{}"),
                "/v1.0/users/admitted/mailFolders" when query.Contains("skip", StringComparison.Ordinal) => Response(
                    HttpStatusCode.OK,
                    """{"value":[{"id":"f-sent","totalItemCount":3,"childFolderCount":0}]}"""),
                "/v1.0/users/admitted/mailFolders" => Response(
                    HttpStatusCode.OK,
                    """{"value":[{"id":"f-inbox","totalItemCount":2,"childFolderCount":1},{"id":"f-deleted","totalItemCount":5,"childFolderCount":0},{"id":"f-empty","totalItemCount":0,"childFolderCount":0}],"@odata.nextLink":"https://graph.microsoft.com/v1.0/users/admitted/mailFolders?includeHiddenFolders=true&$skip=3"}"""),
                "/v1.0/users/admitted/mailFolders/f-inbox/childFolders" => Response(
                    HttpStatusCode.OK,
                    """{"value":[{"id":"f-child","totalItemCount":1,"childFolderCount":0}]}"""),
                "/v1.0/users/admitted/mailFolders/f-inbox/messages" => Response(HttpStatusCode.OK, Hit("m1", "2031-05-06T10:30:00Z")),
                "/v1.0/users/admitted/mailFolders/f-deleted/messages" => Response(HttpStatusCode.OK, Hit("m2", "2031-05-07T09:00:00Z")),
                "/v1.0/users/admitted/mailFolders/f-sent/messages" => Response(HttpStatusCode.OK, Hit("m3", "2031-05-05T08:00:00Z")),
                "/v1.0/users/admitted/mailFolders/f-child/messages" => Response(HttpStatusCode.OK, """{"value":[]}"""),
                _ => Response(HttpStatusCode.NotFound, "{}"),
            };
        });
        var admitted = Guid.NewGuid();
        var refused = Guid.NewGuid();
        var source = new GraphApprovedMailboxSearchSource(
            new GraphMailClient(new FixedCredential(), Options().BaseUri, new HttpClient(handler)),
            new SearchableMailboxes(
            [
                // Whatever a mailbox is used for, it is searched once activated.
                Searchable(admitted, "admitted", "desk@example.invalid", ApprovedMailboxRouteScope.Outgoing),
                Searchable(refused, "refused", "info@example.invalid"),
                Searchable(Guid.NewGuid(), "never-activated", "later@example.invalid", ApprovedMailboxRouteScope.Incoming)
                    with { ActivatedAtUtc = null }
            ]));

        var result = await source.SearchAsync(null, "QDOS26070", 10, CancellationToken.None);

        var listing = requests.First(request => request.RequestUri!.AbsolutePath == "/v1.0/users/admitted/mailFolders");
        Assert.Contains("includeHiddenFolders=true", listing.RequestUri!.Query, StringComparison.Ordinal);
        Assert.Contains(requests, request => request.RequestUri!.AbsolutePath == "/v1.0/users/admitted/mailFolders/f-inbox/childFolders");
        var searches = requests.Where(request => request.RequestUri!.AbsolutePath.EndsWith("/messages", StringComparison.Ordinal)).ToArray();
        Assert.Equal(
            ["f-child", "f-deleted", "f-inbox", "f-sent"],
            searches.Select(request => request.RequestUri!.AbsolutePath.Split('/')[^2]).Order(StringComparer.Ordinal));
        foreach (var search in searches)
        {
            Assert.Equal(HttpMethod.Get, search.Method);
            Assert.Contains("$search=%22QDOS26070%22", search.RequestUri!.Query, StringComparison.Ordinal);
            Assert.Contains("$select=id,subject,from,receivedDateTime,bodyPreview", search.RequestUri.Query, StringComparison.Ordinal);
            Assert.EndsWith("&$top=10", search.RequestUri.Query, StringComparison.Ordinal);
            Assert.DoesNotContain("$orderby", search.RequestUri.Query, StringComparison.Ordinal);
            Assert.DoesNotContain("$filter", search.RequestUri.Query, StringComparison.Ordinal);
            Assert.Equal("IdType=\"ImmutableId\"", search.Headers.GetValues("Prefer").Single());
        }
        Assert.DoesNotContain(requests, request => request.RequestUri!.AbsolutePath == "/v1.0/users/admitted/messages");
        Assert.Equal(["m2", "m1", "m3"], result.Items.Select(item => item.MessageId));
        var item = result.Items[1];
        Assert.Equal(admitted, item.MailboxId);
        Assert.Equal("RE: QDOS26070", item.Subject);
        Assert.Equal("claims@example.invalid", item.SenderAddress);
        Assert.Equal(new DateTimeOffset(2031, 5, 6, 10, 30, 0, TimeSpan.Zero), item.ReceivedAtUtc);
        Assert.Equal("Chasing the report", item.Preview);
        Assert.Equal(["desk@example.invalid", "info@example.invalid"], result.Mailboxes.Select(mailbox => mailbox.MailboxAddress));
        Assert.Equal(OldSystemLookupState.Available, result.Mailboxes.Single(mailbox => mailbox.MailboxId == admitted).State);
        Assert.Equal(OldSystemLookupState.Unavailable, result.Mailboxes.Single(mailbox => mailbox.MailboxId == refused).State);
        Assert.Equal(OldSystemLookupState.Available, result.State);
        Assert.False(result.IsTruncated);
        Assert.Equal("\"a \\\"quoted\\\" term\"", GraphMailClient.QuoteSearchTerm("a \"quoted\" term"));
    }

    /// <summary>A folder whose search fails fails its mailbox rather than hiding the folder.</summary>
    [Fact]
    public async Task AFolderSearchThatFailsMakesItsMailboxUnavailable()
    {
        var handler = new DelegateHandler(request => request.RequestUri!.AbsolutePath switch
        {
            "/v1.0/users/admitted/mailFolders" => Response(
                HttpStatusCode.OK,
                """{"value":[{"id":"f-inbox","totalItemCount":2},{"id":"f-deleted","totalItemCount":5}]}"""),
            "/v1.0/users/admitted/mailFolders/f-deleted/messages" => Response(HttpStatusCode.ServiceUnavailable, "{}"),
            _ => Response(HttpStatusCode.OK, """{"value":[]}"""),
        });
        var admitted = Guid.NewGuid();
        var source = new GraphApprovedMailboxSearchSource(
            new GraphMailClient(new FixedCredential(), Options().BaseUri, new HttpClient(handler)),
            new SearchableMailboxes([Searchable(admitted, "admitted", "desk@example.invalid")]));

        var result = await source.SearchAsync(admitted, "QDOS26070", 10, CancellationToken.None);

        Assert.Empty(result.Items);
        Assert.Equal(OldSystemLookupState.Unavailable, Assert.Single(result.Mailboxes).State);
        Assert.Equal(OldSystemLookupState.Unavailable, result.State);
    }

    private static ApprovedMailbox Searchable(
        Guid id,
        string graphId,
        string address,
        params ApprovedMailboxRouteScope[] routeScopes) =>
        new(id, address, routeScopes, graphId, "inbox", "sent", true, DateTimeOffset.UnixEpoch, 1, 1);

    private sealed class SearchableMailboxes(IReadOnlyList<ApprovedMailbox> items) : IApprovedMailboxStore
    {
        public Task<IReadOnlyList<ApprovedMailbox>> ListAsync(CancellationToken cancellationToken) =>
            Task.FromResult(items);

        public Task<ApprovedMailbox> UpdateAsync(
            UpdateApprovedMailboxRequest request, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("The mailbox search changes no mailbox.");

        public Task<bool> IsApprovedAsync(
            string mailboxAddress,
            ApprovedMailboxRouteScope routeScope,
            CancellationToken cancellationToken) =>
            throw new InvalidOperationException("The mailbox search asks for no route.");
    }

    [Fact]
    public async Task KnownGraphDraftRejectionIsTypedAndNeverSends()
    {
        var requests = 0;
        var options = Options();
        var sender = new GraphStaffMailSender(
            new GraphMailClient(new FixedCredential(), options.BaseUri,
                new HttpClient(new DelegateHandler(_ =>
                {
                    requests++;
                    return Response(HttpStatusCode.BadRequest, "{}");
                }))),
            new HttpClient(new DelegateHandler(_ => throw new InvalidOperationException())),
            new UploadProgressFake());

        await Assert.ThrowsAsync<StaffMailTransportRejectedException>(() =>
            sender.CreateDraftAsync(
                new(Guid.NewGuid(), "mailbox-id", 1, 10_000_000),
                Operation(Guid.NewGuid()) with { PayloadHash = "PAYLOAD-HASH" },
                StaffCommand(Guid.NewGuid()),
                CancellationToken.None));

        Assert.Equal(1, requests);
    }

    [Fact]
    public async Task StaffMailSendRequiresAndAcceptsExact202Response()
    {
        HttpRequestMessage? observed = null;
        var options = Options();
        var sender = new GraphStaffMailSender(
            new GraphMailClient(new FixedCredential(), options.BaseUri,
                new HttpClient(new DelegateHandler(request =>
                {
                    observed = request;
                    return Response(HttpStatusCode.Accepted, string.Empty);
                }))),
            new HttpClient(new DelegateHandler(_ => throw new InvalidOperationException())),
            new UploadProgressFake());

        var result = await sender.SendDraftAsync(
            new(Guid.NewGuid(), "mailbox-id", 2, 10_000_000),
            "immutable-draft", CancellationToken.None);

        Assert.Equal(HttpMethod.Post, observed!.Method);
        Assert.Equal(
            "/v1.0/users/mailbox-id/messages/immutable-draft/send",
            observed.RequestUri!.AbsolutePath);
        Assert.Equal(TimeSpan.Zero, result.SubmittedAtUtc.Offset);
    }

    [Fact]
    public async Task AttachmentRetryCompletesVerifiedExistingContentWithoutPostingDuplicate()
    {
        var bytes = new byte[] { 4, 3, 2, 1 };
        var attachment = new StaffMailAttachment(Guid.NewGuid(), Guid.NewGuid(),
            Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes)),
            bytes.Length, "report.pdf", "application/pdf");
        var writes = 0;
        var handler = new DelegateHandler(request =>
        {
            if (request.Method != HttpMethod.Get) writes++;
            return Response(HttpStatusCode.OK, ReconciliationBody(request, bytes));
        });
        var progress = new UploadProgressFake
        {
            Current = new(null, DateTimeOffset.MaxValue, 0)
        };
        var options = Options();
        var sender = new GraphStaffMailSender(
            new GraphMailClient(new FixedCredential(), options.BaseUri, new HttpClient(handler)),
            new HttpClient(new DelegateHandler(_ => throw new InvalidOperationException())), progress);

        await sender.AttachAsync(new(Guid.NewGuid(), "mailbox-id", 1, 10_000_000),
            Guid.NewGuid(), "draft", attachment, new MemoryStream(bytes), CancellationToken.None);

        Assert.Equal(0, writes);
        Assert.True(progress.Completed);
    }

    [Fact]
    public async Task AttachmentReconciliationReadsMetadataFirstAndContentOnlyForAMatch()
    {
        var bytes = new byte[] { 4, 3, 2, 1 };
        var attachment = new StaffMailAttachment(Guid.NewGuid(), Guid.NewGuid(),
            Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes)),
            bytes.Length, "report.pdf", "application/pdf");
        var requests = new List<string>();
        var handler = new DelegateHandler(request =>
        {
            requests.Add(request.RequestUri!.PathAndQuery);
            return Response(HttpStatusCode.OK, ReconciliationBody(request, bytes));
        });
        var progress = new UploadProgressFake { Current = new(null, DateTimeOffset.MaxValue, 0) };
        var options = Options();
        var sender = new GraphStaffMailSender(
            new GraphMailClient(new FixedCredential(), options.BaseUri, new HttpClient(handler)),
            new HttpClient(new DelegateHandler(_ => throw new InvalidOperationException())), progress);

        await sender.AttachAsync(new(Guid.NewGuid(), "mailbox-id", 1, 10_000_000),
            Guid.NewGuid(), "draft", attachment, new MemoryStream(bytes), CancellationToken.None);

        Assert.Equal(2, requests.Count);
        Assert.DoesNotContain("contentBytes", requests[0]);
        Assert.Contains("$select=id,name,size,contentType", requests[0]);
        Assert.Contains("/attachments/att-1?$select=contentBytes", requests[1]);
    }

    [Fact]
    public async Task ASmallAttachmentIsPostedAsItsExactBase64ContentBytes()
    {
        var bytes = Enumerable.Range(0, 1000).Select(value => (byte)(value % 251)).ToArray();
        var attachment = new StaffMailAttachment(Guid.NewGuid(), Guid.NewGuid(),
            Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes)),
            bytes.Length, "report.pdf", "application/pdf");
        string? posted = null;
        var handler = new DelegateHandler(request =>
        {
            if (request.Method == HttpMethod.Post)
            {
                posted = request.Content!.ReadAsStringAsync().GetAwaiter().GetResult();
            }
            return Response(HttpStatusCode.Created, "{}");
        });
        var progress = new UploadProgressFake();
        var sender = new GraphStaffMailSender(
            new GraphMailClient(new FixedCredential(), Options().BaseUri, new HttpClient(handler)),
            new HttpClient(new DelegateHandler(_ => throw new InvalidOperationException())), progress);

        await sender.AttachAsync(new(Guid.NewGuid(), "mailbox-id", 1, 10_000_000),
            Guid.NewGuid(), "draft", attachment, new MemoryStream(bytes), CancellationToken.None);

        using var document = System.Text.Json.JsonDocument.Parse(posted!);
        Assert.Equal(
            Convert.ToBase64String(bytes),
            document.RootElement.GetProperty("contentBytes").GetString());
        Assert.True(progress.Completed);
    }

    private static readonly string[] LargeAttachmentRanges =
        ["bytes 0-3276799/7340032", "bytes 3276800-6553599/7340032", "bytes 6553600-7340031/7340032"];

    [Theory]
    [InlineData("https://outlook.office.com/api/v2.0/Users('u')/Messages('draft')/AttachmentSessions('s')?authtoken=t")]
    [InlineData("https://outlook.office365.com/api/gv1.0/users('u')/messages('draft')/AttachmentSessions('s')?authtoken=t")]
    public async Task ALargeAttachmentUploadsInRangesToGraphsOutlookSessionUrl(string sessionUrl)
    {
        var bytes = Enumerable.Range(0, 7 * 1024 * 1024).Select(value => (byte)(value % 251)).ToArray();
        var attachment = new StaffMailAttachment(Guid.NewGuid(), Guid.NewGuid(),
            Convert.ToHexString(SHA256.HashData(bytes)), bytes.Length, "report.pdf", "application/pdf");
        var graph = new DelegateHandler(request =>
        {
            Assert.EndsWith("/attachments/createUploadSession", request.RequestUri!.AbsolutePath);
            return Response(HttpStatusCode.Created, System.Text.Json.JsonSerializer.Serialize(new
            {
                uploadUrl = sessionUrl,
                expirationDateTime = DateTimeOffset.UtcNow.AddHours(1)
            }));
        });
        var uploaded = new MemoryStream();
        var ranges = new List<string>();
        var upload = new DelegateHandler(request =>
        {
            Assert.Equal(HttpMethod.Put, request.Method);
            Assert.Equal(sessionUrl, request.RequestUri!.AbsoluteUri);
            Assert.Null(request.Headers.Authorization);
            ranges.Add(request.Content!.Headers.ContentRange!.ToString());
            request.Content.CopyToAsync(uploaded).GetAwaiter().GetResult();
            return Response(HttpStatusCode.OK, "{}");
        });
        var progress = new UploadProgressFake();
        var sender = new GraphStaffMailSender(
            new GraphMailClient(new FixedCredential(), Options().BaseUri, new HttpClient(graph)),
            new HttpClient(upload), progress);

        await sender.AttachAsync(new(Guid.NewGuid(), "mailbox-id", 1, 10_000_000),
            Guid.NewGuid(), "draft", attachment, new MemoryStream(bytes), CancellationToken.None);

        Assert.Equal(bytes, uploaded.ToArray());
        Assert.Equal(LargeAttachmentRanges, ranges);
        Assert.True(progress.Completed);
    }

    [Theory]
    [InlineData("https://outlook.office.com.example.invalid/AttachmentSessions('s')")]
    [InlineData("https://outlook.office365.com.example.invalid/AttachmentSessions('s')")]
    [InlineData("http://outlook.office365.com/AttachmentSessions('s')")]
    public async Task ALargeAttachmentRefusesAnUploadSessionUrlOnAnotherHost(string uploadUrl)
    {
        var bytes = new byte[4 * 1024 * 1024];
        var attachment = new StaffMailAttachment(Guid.NewGuid(), Guid.NewGuid(),
            Convert.ToHexString(SHA256.HashData(bytes)), bytes.Length, "report.pdf", "application/pdf");
        var graph = new DelegateHandler(_ => Response(HttpStatusCode.Created,
            System.Text.Json.JsonSerializer.Serialize(new
            {
                uploadUrl,
                expirationDateTime = DateTimeOffset.UtcNow.AddHours(1)
            })));
        var progress = new UploadProgressFake();
        var sender = new GraphStaffMailSender(
            new GraphMailClient(new FixedCredential(), Options().BaseUri, new HttpClient(graph)),
            new HttpClient(new DelegateHandler(_ => throw new InvalidOperationException())), progress);

        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => sender.AttachAsync(
            new(Guid.NewGuid(), "mailbox-id", 1, 10_000_000),
            Guid.NewGuid(), "draft", attachment, new MemoryStream(bytes), CancellationToken.None));
        Assert.Null(progress.Current);
    }

    [Fact]
    public async Task AttachmentReconciliationIgnoresLargeNonMatchingAttachmentsWithoutFetchingContent()
    {
        var bytes = new byte[] { 4, 3, 2, 1 };
        var attachment = new StaffMailAttachment(Guid.NewGuid(), Guid.NewGuid(),
            Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes)),
            bytes.Length, "report.pdf", "application/pdf");
        var requests = 0;
        var paths = new List<string>();
        var handler = new DelegateHandler(request =>
        {
            paths.Add(request.RequestUri!.AbsolutePath);
            if (request.Method == HttpMethod.Get && request.RequestUri!.AbsolutePath.EndsWith("/attachments", StringComparison.Ordinal))
            {
                requests++;
                return Response(HttpStatusCode.OK, System.Text.Json.JsonSerializer.Serialize(new
                {
                    value = new[] { new { id = "big", name = "photos.zip", size = 900_000_000L,
                        contentType = "application/zip" } }
                }));
            }
            return Response(HttpStatusCode.Created, "{}");
        });
        var progress = new UploadProgressFake { Current = new(new Uri("https://graph.microsoft.com/upload/session"), DateTimeOffset.MaxValue, 0) };
        var options = Options();
        var sender = new GraphStaffMailSender(
            new GraphMailClient(new FixedCredential(), options.BaseUri, new HttpClient(handler)),
            new HttpClient(new DelegateHandler(_ => throw new InvalidOperationException())), progress);

        await sender.AttachAsync(new(Guid.NewGuid(), "mailbox-id", 1, 10_000_000),
            Guid.NewGuid(), "draft", attachment, new MemoryStream(bytes), CancellationToken.None);

        Assert.Equal(1, requests);
        Assert.DoesNotContain(paths, path => path.Contains("/attachments/big"));
        Assert.True(progress.Completed);
    }

    [Fact]
    public async Task ChunkRetryReadsProviderRangeBeforeWritingAgain()
    {
        var length = 3 * 1024 * 1024 + 1;
        var bytes = new byte[length];
        var attachment = new StaffMailAttachment(Guid.NewGuid(), Guid.NewGuid(),
            Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes)),
            bytes.Length, "large.pdf", "application/pdf");
        var putStart = -1L;
        var graph = new DelegateHandler(_ => Response(HttpStatusCode.OK, "{\"value\":[]}"));
        var upload = new DelegateHandler(request =>
        {
            if (request.Method == HttpMethod.Get)
                return Response(HttpStatusCode.OK, "{\"nextExpectedRanges\":[\"327680-\"]}");
            putStart = request.Content!.Headers.ContentRange!.From!.Value;
            return Response(HttpStatusCode.Created, "{}");
        });
        var progress = new UploadProgressFake
        {
            Current = new(new Uri("https://graph.microsoft.com/upload/session"),
                DateTimeOffset.UtcNow.AddMinutes(10), 655360)
        };
        var options = Options();
        var sender = new GraphStaffMailSender(
            new GraphMailClient(new FixedCredential(), options.BaseUri, new HttpClient(graph)),
            new HttpClient(upload), progress);

        await sender.AttachAsync(new(Guid.NewGuid(), "mailbox-id", 1, 10_000_000),
            Guid.NewGuid(), "draft", attachment, new MemoryStream(bytes), CancellationToken.None);

        Assert.Equal(327680, putStart);
        Assert.True(progress.Completed);
    }

    [Fact]
    public async Task LargeAttachmentUploadsEveryNonFinalChunkAtTheFullChunkSize()
    {
        const int chunkSize = 10 * 320 * 1024;
        var length = 2 * chunkSize + 1;
        var bytes = new byte[length];
        for (var i = 0; i < bytes.Length; i++)
            bytes[i] = (byte)(i % 251);
        var attachment = new StaffMailAttachment(Guid.NewGuid(), Guid.NewGuid(),
            Convert.ToHexString(SHA256.HashData(bytes)),
            bytes.Length, "large.pdf", "application/pdf");
        var puts = new List<(long From, long To, long Length, int BodyLength, string BodyHash)>();
        var graph = new DelegateHandler(_ => Response(HttpStatusCode.OK, "{\"value\":[]}"));
        var upload = new DelegateHandler(request =>
        {
            var range = request.Content!.Headers.ContentRange!;
            var body = request.Content.ReadAsByteArrayAsync().GetAwaiter().GetResult();
            puts.Add((range.From!.Value, range.To!.Value, range.Length!.Value, body.Length,
                Convert.ToHexString(SHA256.HashData(body))));
            return Response(HttpStatusCode.Created, "{}");
        });
        var progress = new UploadProgressFake
        {
            Current = new(new Uri("https://graph.microsoft.com/upload/session"),
                DateTimeOffset.UtcNow.AddMinutes(10), 0)
        };
        var options = Options();
        var sender = new GraphStaffMailSender(
            new GraphMailClient(new FixedCredential(), options.BaseUri, new HttpClient(graph)),
            new HttpClient(upload), progress);

        await sender.AttachAsync(new(Guid.NewGuid(), "mailbox-id", 1, 10_000_000),
            Guid.NewGuid(), "draft", attachment, new MemoryStream(bytes), CancellationToken.None);

        Assert.Equal(new long[] { 0, chunkSize, 2L * chunkSize }, puts.Select(put => put.From));
        Assert.Equal(new long[] { chunkSize - 1, 2L * chunkSize - 1, 2L * chunkSize },
            puts.Select(put => put.To));
        Assert.All(puts, put => Assert.Equal(length, put.Length));
        Assert.Equal(new[] { chunkSize, chunkSize, 1 }, puts.Select(put => put.BodyLength));
        Assert.Equal(
            new[]
            {
                Convert.ToHexString(SHA256.HashData(bytes.AsSpan(0, chunkSize))),
                Convert.ToHexString(SHA256.HashData(bytes.AsSpan(chunkSize, chunkSize))),
                Convert.ToHexString(SHA256.HashData(bytes.AsSpan(2 * chunkSize)))
            },
            puts.Select(put => put.BodyHash));
        Assert.True(progress.Completed);
    }

    [Fact]
    public async Task ExactMimeSizeValidationRejectsBeforeAnyGraphWrite()
    {
        var graphWrites = 0;
        var options = Options();
        var sender = new GraphStaffMailSender(
            new GraphMailClient(new FixedCredential(), options.BaseUri,
                new HttpClient(new DelegateHandler(_ => { graphWrites++; return Response(HttpStatusCode.OK, "{}"); }))),
            new HttpClient(new DelegateHandler(_ => throw new InvalidOperationException())),
            new UploadProgressFake());
        var command = StaffCommand(Guid.NewGuid()) with { Body = new string('\u20ac', 100) };

        await Assert.ThrowsAsync<InvalidDataException>(() =>
            sender.ValidateEncodedSizeAsync(new(Guid.NewGuid(), "mailbox-id", 1, 32),
                Operation(Guid.NewGuid()), command, [], CancellationToken.None));

        Assert.Equal(0, graphWrites);
    }

    [Fact]
    public async Task ExactMimeSizeValidationCountsFrozenCorrelationHeadersBeforeGraphWrite()
    {
        string? createdPayload = null;
        var options = Options();
        var mailboxId = Guid.NewGuid();
        var operationId = Guid.NewGuid();
        var command = StaffCommand(operationId) with
        {
            ApprovedMailboxId = mailboxId,
            ExpectedMailboxGeneration = 7
        };
        var operation = Operation(operationId) with
        {
            ApprovedMailboxId = mailboxId,
            MailboxGeneration = 7
        };
        var measuringSender = new GraphStaffMailSender(
            new GraphMailClient(new FixedCredential(), options.BaseUri,
                new HttpClient(new DelegateHandler(request =>
                {
                    createdPayload = request.Content!.ReadAsStringAsync().GetAwaiter().GetResult();
                    return Response(HttpStatusCode.Created, "{\"id\":\"draft\"}");
                }))),
            new HttpClient(new DelegateHandler(_ => throw new InvalidOperationException())),
            new UploadProgressFake());
        await measuringSender.CreateDraftAsync(
            new(mailboxId, "mailbox-id", 7, int.MaxValue), operation,
            command, CancellationToken.None);
        var exactMimeLength = Convert.FromBase64String(createdPayload!).LongLength;

        var validationGraphWrites = 0;
        var validatingSender = new GraphStaffMailSender(
            new GraphMailClient(new FixedCredential(), options.BaseUri,
                new HttpClient(new DelegateHandler(_ =>
                {
                    validationGraphWrites++;
                    return Response(HttpStatusCode.OK, "{}");
                }))),
            new HttpClient(new DelegateHandler(_ => throw new InvalidOperationException())),
            new UploadProgressFake());

        await Assert.ThrowsAsync<InvalidDataException>(() => validatingSender.ValidateEncodedSizeAsync(
            new(mailboxId, "mailbox-id", 7, exactMimeLength - 1),
            operation, command, [], CancellationToken.None));
        Assert.Equal(0, validationGraphWrites);
    }

    [Fact]
    public async Task AttachmentMimeSizeBoundaryIsExactAndAlwaysResetsContentStream()
    {
        var graphWrites = 0;
        var options = Options();
        var mailboxId = Guid.NewGuid();
        var operationId = Guid.NewGuid();
        var command = StaffCommand(operationId) with
        {
            ApprovedMailboxId = mailboxId,
            ExpectedMailboxGeneration = 9
        };
        var operation = Operation(operationId) with
        {
            ApprovedMailboxId = mailboxId,
            MailboxGeneration = 9
        };
        var bytes = Enumerable.Range(0, 4096).Select(value => (byte)(value % 251)).ToArray();
        var attachment = new StaffMailAttachment(
            Guid.NewGuid(), Guid.NewGuid(),
            Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes)),
            bytes.LongLength, "evidence.bin", "application/octet-stream");
        await using var content = new MemoryStream(bytes, writable: false);
        var sender = new GraphStaffMailSender(
            new GraphMailClient(new FixedCredential(), options.BaseUri,
                new HttpClient(new DelegateHandler(_ =>
                {
                    graphWrites++;
                    return Response(HttpStatusCode.OK, "{}");
                }))),
            new HttpClient(new DelegateHandler(_ => throw new InvalidOperationException())),
            new UploadProgressFake());

        long lower = 0;
        long upper = 64 * 1024;
        while (lower < upper)
        {
            var candidate = lower + ((upper - lower) / 2);
            content.Position = 137;
            try
            {
                await sender.ValidateEncodedSizeAsync(
                    new(mailboxId, "mailbox-id", 9, candidate), operation, command,
                    [new(attachment, content)], CancellationToken.None);
                upper = candidate;
            }
            catch (InvalidDataException)
            {
                lower = candidate + 1;
            }
            Assert.Equal(0, content.Position);
        }
        var exactSize = lower;

        content.Position = 211;
        await sender.ValidateEncodedSizeAsync(
            new(mailboxId, "mailbox-id", 9, exactSize), operation, command,
            [new(attachment, content)], CancellationToken.None);
        Assert.Equal(0, content.Position);

        content.Position = 307;
        await Assert.ThrowsAsync<InvalidDataException>(() => sender.ValidateEncodedSizeAsync(
            new(mailboxId, "mailbox-id", 9, exactSize - 1), operation, command,
            [new(attachment, content)], CancellationToken.None));
        Assert.Equal(0, content.Position);
        Assert.Equal(0, graphWrites);
    }

    [Fact]
    public async Task DraftReconciliationRejectsOversizedGraphJson()
    {
        var options = Options();
        var oversized = new string('x', 2 * 1024 * 1024 + 1);
        var sender = new GraphStaffMailSender(
            new GraphMailClient(new FixedCredential(), options.BaseUri,
                new HttpClient(new DelegateHandler(_ =>
                    Response(HttpStatusCode.OK, oversized)))),
            new HttpClient(new DelegateHandler(_ => throw new InvalidOperationException())),
            new UploadProgressFake());

        await Assert.ThrowsAsync<InvalidDataException>(() => sender.FindDraftAsync(
            new(Guid.NewGuid(), "mailbox-id", 1, 10_000_000),
            Operation(Guid.NewGuid()), CancellationToken.None));
    }

    [Fact]
    public async Task DraftReconciliationUsesDraftWindowAndRetainsCursorAtFiveHundredCandidates()
    {
        var requests = 0;
        var operationId = Guid.NewGuid();
        var options = Options();
        var handler = new DelegateHandler(request =>
        {
            requests++;
            if (requests == 1)
            {
                Assert.Contains("$top=50", Uri.UnescapeDataString(request.RequestUri!.Query),
                    StringComparison.Ordinal);
                Assert.Contains("createdDateTime ge 2026-09-06T09:55:00.0000000+00:00",
                    Uri.UnescapeDataString(request.RequestUri.Query), StringComparison.Ordinal);
                Assert.Contains("createdDateTime le 2026-09-06T11:00:00.0000000+00:00",
                    Uri.UnescapeDataString(request.RequestUri.Query), StringComparison.Ordinal);
            }
            Assert.Contains("/mailFolders/drafts/messages", request.RequestUri!.AbsolutePath,
                StringComparison.Ordinal);
            var values = Enumerable.Range(0, requests == 11 ? 1 : 50)
                .Select(index => requests is 1 or 11 && index == 0
                    ? System.Text.Json.JsonSerializer.Deserialize<object>(
                        DraftJson("replayed-draft", operationId, "PAYLOAD-HASH"))!
                    : (object)new
                {
                    id = $"other-{requests}-{index}",
                    internetMessageHeaders = Array.Empty<object>()
                }).ToArray();
            var valueJson = System.Text.Json.JsonSerializer.Serialize(values);
            var next = requests == 11 ? string.Empty
                : $",\"@odata.nextLink\":\"https://graph.microsoft.com/v1.0/users/mailbox-id/mailFolders/drafts/messages?$skiptoken={requests}\"";
            return Response(HttpStatusCode.OK, $"{{\"value\":{valueJson}{next}}}");
        });
        var sender = new GraphStaffMailSender(
            new GraphMailClient(new FixedCredential(), options.BaseUri, new HttpClient(handler)),
            new HttpClient(new DelegateHandler(_ => throw new InvalidOperationException())),
            new UploadProgressFake());

        var operation = Operation(operationId);
        var result = await sender.FindDraftAsync(
            new(Guid.Parse("11111111-1111-1111-1111-111111111111"), "mailbox-id", 1, 10_000_000),
            operation, CancellationToken.None);

        Assert.False(result.Complete);
        Assert.Null(result.Draft);
        Assert.NotNull(result.Continuation);
        Assert.Equal(10, requests);

        var resumed = await sender.FindDraftAsync(
            new(Guid.Parse("11111111-1111-1111-1111-111111111111"), "mailbox-id", 1, 10_000_000),
            operation with { ReconciliationContinuation = result.Continuation }, CancellationToken.None);
        Assert.True(resumed.Complete);
        Assert.Equal("replayed-draft", Assert.IsType<StaffMailDraftResult>(resumed.Draft).ImmutableDraftId);
        Assert.Null(resumed.Continuation);
        Assert.Equal(11, requests);
    }

    [Fact]
    public async Task DraftReconciliationRequiresAllFrozenMarkersAndRejectsMultipleMatches()
    {
        var operationId = Guid.NewGuid();
        var call = 0;
        var options = Options();
        var handler = new DelegateHandler(_ =>
        {
            call++;
            var values = call == 1
                ? new[] { DraftJson("draft-one", operationId, "PAYLOAD-HASH") }
                : new[]
                {
                    DraftJson("payload-mismatch", operationId, "OTHER-HASH"),
                    DraftJson("draft-two", operationId, "PAYLOAD-HASH")
                };
            var next = call == 1
                ? ",\"@odata.nextLink\":\"https://graph.microsoft.com/v1.0/users/mailbox-id/mailFolders/drafts/messages?$skiptoken=next\""
                : string.Empty;
            return Response(HttpStatusCode.OK, $"{{\"value\":[{string.Join(',', values)}]{next}}}");
        });
        var sender = new GraphStaffMailSender(
            new GraphMailClient(new FixedCredential(), options.BaseUri, new HttpClient(handler)),
            new HttpClient(new DelegateHandler(_ => throw new InvalidOperationException())),
            new UploadProgressFake());

        await Assert.ThrowsAsync<InvalidDataException>(() => sender.FindDraftAsync(
            new(Guid.Parse("11111111-1111-1111-1111-111111111111"), "mailbox-id", 1, 10_000_000),
            Operation(operationId), CancellationToken.None));
        Assert.Equal(2, call);
    }

    [Fact]
    public async Task DraftReconciliationRejectsProviderContinuationOutsideApprovedDraftsFolder()
    {
        var requests = 0;
        var options = Options();
        var sender = new GraphStaffMailSender(
            new GraphMailClient(new FixedCredential(), options.BaseUri,
                new HttpClient(new DelegateHandler(_ =>
                {
                    requests++;
                    return Response(HttpStatusCode.OK,
                        "{\"value\":[],\"@odata.nextLink\":\"https://graph.microsoft.com/v1.0/users/other-mailbox/mailFolders/inbox/messages?$skiptoken=wrong\"}");
                }))),
            new HttpClient(new DelegateHandler(_ => throw new InvalidOperationException())),
            new UploadProgressFake());

        await Assert.ThrowsAsync<InvalidDataException>(() => sender.FindDraftAsync(
            new(Guid.Parse("11111111-1111-1111-1111-111111111111"), "mailbox-id", 1, 10_000_000),
            Operation(Guid.NewGuid()), CancellationToken.None));

        Assert.Equal(1, requests);
    }

    [Fact]
    public async Task DraftReadyReconciliationReadsRecordedImmutableIdWithoutCreationWindowScan()
    {
        var operationId = Guid.NewGuid();
        Uri? requested = null;
        var options = Options();
        var sender = new GraphStaffMailSender(
            new GraphMailClient(new FixedCredential(), options.BaseUri,
                new HttpClient(new DelegateHandler(request =>
                {
                    requested = request.RequestUri;
                    return Response(HttpStatusCode.OK,
                        DraftJson("recorded-draft", operationId, "PAYLOAD-HASH", isDraft: true));
                }))),
            new HttpClient(new DelegateHandler(_ => throw new InvalidOperationException())),
            new UploadProgressFake());

        var result = await sender.FindDraftAsync(
            new(Guid.Parse("11111111-1111-1111-1111-111111111111"), "mailbox-id", 1, 10_000_000),
            Operation(operationId) with
            {
                State = StaffMailState.DraftReady,
                AttemptStage = StaffMailAttemptStage.Attach,
                AttemptRequestedAtUtc = new DateTimeOffset(2026, 9, 7, 12, 0, 0, TimeSpan.Zero),
                DraftImmutableId = "recorded-draft"
            }, CancellationToken.None);

        Assert.True(result.Complete);
        Assert.Equal("recorded-draft", Assert.IsType<StaffMailDraftResult>(result.Draft).ImmutableDraftId);
        Assert.Equal("/v1.0/users/mailbox-id/messages/recorded-draft", requested!.AbsolutePath);
        Assert.DoesNotContain("createdDateTime", requested.Query, StringComparison.Ordinal);
    }

    [Fact]
    public async Task DraftReadyReconciliationRejectsRecordedIdWithDifferentFrozenMarkers()
    {
        var operationId = Guid.NewGuid();
        var options = Options();
        var sender = new GraphStaffMailSender(
            new GraphMailClient(new FixedCredential(), options.BaseUri,
                new HttpClient(new DelegateHandler(_ => Response(HttpStatusCode.OK,
                    DraftJson("recorded-draft", operationId, "DIFFERENT-HASH", isDraft: true))))),
            new HttpClient(new DelegateHandler(_ => throw new InvalidOperationException())),
            new UploadProgressFake());

        await Assert.ThrowsAsync<InvalidDataException>(() => sender.FindDraftAsync(
            new(Guid.Parse("11111111-1111-1111-1111-111111111111"), "mailbox-id", 1, 10_000_000),
            Operation(operationId) with { DraftImmutableId = "recorded-draft" },
            CancellationToken.None));
    }

    private static string DraftJson(
        string id, Guid operationId, string payloadHash, bool? isDraft = null) =>
        System.Text.Json.JsonSerializer.Serialize(new
        {
            id,
            isDraft,
            internetMessageHeaders = new[]
            {
                new { name = "x-pegasus-operation-id", value = operationId.ToString("D") },
                new { name = "x-pegasus-mailbox-id", value = "11111111-1111-1111-1111-111111111111" },
                new { name = "x-pegasus-mailbox-generation", value = "1" },
                new { name = "x-pegasus-payload-sha256", value = payloadHash }
            }
        });

    private static StaffMailSendCommand StaffCommand(Guid operationId) => new(
        ActionActor.Staff(Guid.NewGuid(), [StaffRole.User]),
        Guid.NewGuid(), 1, StaffMailPurpose.GeneralCorrespondence,
        Guid.NewGuid(), 1, StaffMailComposeMode.New, null,
        [new("recipient@example.invalid", null)], [], "Subject", "Body", [],
        operationId.ToString("N"));

    private static StaffMailOperation Operation(Guid operationId, string? continuation = null) => new(
        operationId, StaffMailState.DraftCreating, StaffMailAttemptStage.CreateDraft, 1,
        new DateTimeOffset(2026, 9, 6, 8, 0, 0, TimeSpan.Zero), null, null, null,
        Guid.Parse("11111111-1111-1111-1111-111111111111"), 1, "PAYLOAD-HASH",
        new DateTimeOffset(2026, 9, 6, 10, 0, 0, TimeSpan.Zero), null,
        StaffMailPurpose.GeneralCorrespondence,
        Guid.Parse("22222222-2222-2222-2222-222222222222"), 1, null,
        continuation);
    [Fact]
    public async Task ChangeSubscriptionCreatesExactWholeMailboxBasicNotification()
    {
        HttpRequestMessage? observed = null;
        string? body = null;
        var handler = new DelegateHandler(request =>
        {
            observed = request;
            body = request.Content!.ReadAsStringAsync().GetAwaiter().GetResult();
            return Response(HttpStatusCode.Created,
                "{\"id\":\"11111111-2222-3333-4444-555555555555\",\"expirationDateTime\":\"2031-05-12T10:30:00Z\"}");
        });
        var adapter = new GraphMailboxChangeSubscriptions(
            new FixedCredential(), Options(), new HttpClient(handler));

        var result = await adapter.MaintainAsync(
            new(Guid.NewGuid(), "mailbox-id", null),
            new Uri("https://pegasus.example.test/hooks/microsoft-graph/mail"),
            "secret-state",
            new DateTimeOffset(2031, 5, 6, 10, 30, 0, TimeSpan.Zero),
            CancellationToken.None);

        Assert.Equal(HttpMethod.Post, observed!.Method);
        Assert.Equal("/v1.0/subscriptions", observed.RequestUri!.AbsolutePath);
        // A new subscription notifies with immutable ids, as every read here asks for.
        Assert.Equal("IdType=\"ImmutableId\"", string.Join(",", observed.Headers.GetValues("Prefer")));
        Assert.Contains("\"changeType\":\"created\"", body, StringComparison.Ordinal);
        Assert.Contains("\"resource\":\"users/mailbox-id/messages\"", body, StringComparison.Ordinal);
        Assert.Contains("\"includeResourceData\":false", body, StringComparison.Ordinal);
        Assert.Equal("11111111-2222-3333-4444-555555555555", result.SubscriptionId);
    }

    [Fact]
    public async Task ChangeSubscriptionRenewsActiveExactScopeWithPatch()
    {
        HttpRequestMessage? observed = null;
        var handler = new DelegateHandler(request =>
        {
            observed = request;
            return Response(HttpStatusCode.OK,
                "{\"id\":\"11111111-2222-3333-4444-555555555555\",\"expirationDateTime\":\"2031-05-12T10:30:00Z\"}");
        });
        var mailboxId = Guid.NewGuid();
        var subscription = new ApprovedMailboxSubscription(
            mailboxId,
            "11111111-2222-3333-4444-555555555555",
            "users/mailbox-id/messages",
            new DateTimeOffset(2031, 5, 7, 10, 30, 0, TimeSpan.Zero),
            ApprovedMailboxSubscriptionLifecycleState.Active,
            null,
            null,
            1);
        var adapter = new GraphMailboxChangeSubscriptions(
            new FixedCredential(), Options(), new HttpClient(handler));

        await adapter.MaintainAsync(
            new(mailboxId, "mailbox-id", subscription, 1),
            new Uri("https://pegasus.example.test/hooks/microsoft-graph/mail"),
            "secret-state",
            new DateTimeOffset(2031, 5, 6, 10, 30, 0, TimeSpan.Zero),
            CancellationToken.None);

        Assert.Equal(HttpMethod.Patch, observed!.Method);
        Assert.EndsWith("/subscriptions/11111111-2222-3333-4444-555555555555",
            observed.RequestUri!.AbsolutePath, StringComparison.Ordinal);
        // A renewal keeps the id form the subscription was created with.
        Assert.False(observed.Headers.Contains("Prefer"));
    }

    [Fact]
    public async Task InboxUsesImmutableIdsAndContinuesWithDeltaCursorWithoutMutation()
    {
        var requests = new List<(HttpMethod Method, string Uri, string? Prefer)>();
        var handler = new DelegateHandler(request =>
        {
            requests.Add((request.Method, request.RequestUri!.AbsoluteUri,
                request.Headers.TryGetValues("Prefer", out var values) ? values.Single() : null));
            return request.RequestUri.AbsolutePath.EndsWith("/$value", StringComparison.Ordinal)
                ? Response(HttpStatusCode.OK, "From: sender@example.test\r\nMessage-Id: <one@example.test>\r\n\r\nBody", "message/rfc822")
                : Response(HttpStatusCode.OK,
                    """{"value":[{"id":"immutable-1","parentFolderId":"inbox-folder","receivedDateTime":"2026-07-31T10:00:00Z"}],"@odata.deltaLink":"https://graph.microsoft.com/v1.0/users/mailbox-id/mailFolders/inbox-folder/messages/delta?$deltatoken=final"}""");
        });
        var options = Options();
        var source = new GraphApprovedInboxSource(
            new GraphMailClient(new FixedCredential(), options.BaseUri, new HttpClient(handler)),
            new NoQuarantineStore());

        var page = await source.ReadAsync(
            Lease(DefaultMailboxId, DefaultMailboxAddress, DefaultInboxFolderId, null, "lease"),
            10,
            CancellationToken.None);

        var message = Assert.Single(page.Messages);
        Assert.Equal("immutable-1", message.ImmutableMessageId);
        Assert.Equal(page.NextCursor, message.NextCursor);
        Assert.All(requests, request => Assert.Equal(HttpMethod.Get, request.Method));
        Assert.All(requests, request => Assert.Equal("IdType=\"ImmutableId\"", request.Prefer));
    }

    /// <summary>
    /// A retained message is named by its subject, on the poll and on the wake
    /// read alike (operator, 30 September 2026). The immutable id stays the
    /// identity; the name is not unique.
    /// </summary>
    [Theory]
    [InlineData("Subject: QDOS26001 instruction\r\n", "QDOS26001 instruction.eml")]
    [InlineData("Subject: Re: Claim 12/34?\r\n", "Re Claim 1234.eml")]
    [InlineData("", "Message.eml")]
    public async Task ARetainedInboxMessageIsNamedBySubjectOnThePollAndOnTheWakeRead(
        string subjectHeader,
        string expectedName)
    {
        var handler = new DelegateHandler(request =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path.EndsWith("/$value", StringComparison.Ordinal))
            {
                return Response(
                    HttpStatusCode.OK,
                    $"From: sender@example.test\r\nMessage-Id: <one@example.test>\r\n{subjectHeader}\r\nBody",
                    "message/rfc822");
            }
            return path.EndsWith("/messages/immutable-1", StringComparison.Ordinal)
                ? Response(HttpStatusCode.OK,
                    """{"id":"immutable-1","parentFolderId":"inbox-folder","receivedDateTime":"2026-07-31T10:00:00Z"}""")
                : Response(HttpStatusCode.OK,
                    """{"value":[{"id":"immutable-1","parentFolderId":"inbox-folder","receivedDateTime":"2026-07-31T10:00:00Z"}],"@odata.deltaLink":"https://graph.microsoft.com/v1.0/users/mailbox-id/mailFolders/inbox-folder/messages/delta?$deltatoken=final"}""");
        });
        var source = new GraphApprovedInboxSource(
            new GraphMailClient(new FixedCredential(), Options().BaseUri, new HttpClient(handler)),
            new NoQuarantineStore());
        var lease = Lease(DefaultMailboxId, DefaultMailboxAddress, DefaultInboxFolderId, null, "lease");

        var polled = Assert.Single((await source.ReadAsync(lease, 10, CancellationToken.None)).Messages);
        var notified = await source.ReadNotifiedAsync(lease, "immutable-1", CancellationToken.None);

        Assert.Equal("immutable-1", polled.ImmutableMessageId);
        Assert.Equal(expectedName, polled.FileName);
        Assert.Equal(expectedName, notified?.FileName);
    }

    [Fact]
    public async Task InboxSkipsMessagesBeforeTheActivationBoundaryAndAdvancesTheOpaqueCursor()
    {
        var requests = new List<string>();
        var handler = new DelegateHandler(request =>
        {
            requests.Add(request.RequestUri!.AbsolutePath);
            return Response(HttpStatusCode.OK,
                """{"value":[{"id":"historic","parentFolderId":"inbox-folder","receivedDateTime":"2026-07-31T09:59:59Z"}],"@odata.nextLink":"https://graph.microsoft.com/v1.0/users/mailbox-id/mailFolders/inbox-folder/messages/delta?$skiptoken=opaque"}""");
        });
        var options = Options();
        var source = new GraphApprovedInboxSource(
            new GraphMailClient(new FixedCredential(), options.BaseUri, new HttpClient(handler)),
            new NoQuarantineStore());
        var lease = Lease(DefaultMailboxId, DefaultMailboxAddress, DefaultInboxFolderId, null, "lease")
            with { StartBoundaryUtc = new DateTimeOffset(2026, 7, 31, 10, 0, 0, TimeSpan.Zero) };

        var page = await source.ReadAsync(lease, 10, CancellationToken.None);

        Assert.Empty(page.Messages);
        Assert.DoesNotContain(requests, path => path.EndsWith("/$value", StringComparison.Ordinal));
        var cursor = GraphCursor.Parse(page.NextCursor, new Uri("https://example.test"));
        Assert.Contains("$skiptoken=opaque", cursor.PageUri.Query, StringComparison.Ordinal);
    }

    [Fact]
    public async Task NotifiedInboxMessageIsVerifiedInTheExactFolderBeforeMimeIsRead()
    {
        var requests = new List<string>();
        var handler = new DelegateHandler(request =>
        {
            requests.Add(request.RequestUri!.AbsolutePath);
            return request.RequestUri.AbsolutePath.EndsWith("/$value", StringComparison.Ordinal)
                ? Response(HttpStatusCode.OK, "Message-Id: <one@example.test>\r\n\r\nBody", "message/rfc822")
                : Response(HttpStatusCode.OK,
                    """{"id":"immutable-1","parentFolderId":"inbox-folder","receivedDateTime":"2026-07-31T10:00:00Z"}""");
        });
        var options = Options();
        var source = new GraphApprovedInboxSource(
            new GraphMailClient(new FixedCredential(), options.BaseUri, new HttpClient(handler)),
            new NoQuarantineStore());

        var message = await source.ReadNotifiedAsync(
            Lease(DefaultMailboxId, DefaultMailboxAddress, DefaultInboxFolderId, null, "lease"),
            "immutable-1",
            CancellationToken.None);

        Assert.NotNull(message);
        Assert.Equal(2, requests.Count);
        Assert.EndsWith("/messages/immutable-1", requests[0], StringComparison.Ordinal);
        Assert.EndsWith("/messages/immutable-1/$value", requests[1], StringComparison.Ordinal);
    }

    /// <summary>
    /// A message moved out of the Inbox between its notification and the wake's
    /// read is not the wake's to read: no MIME is fetched and nothing is thrown,
    /// so the wake ends quietly and the sweep decides.
    /// </summary>
    [Fact]
    public async Task ANotifiedMessageMovedOutOfTheInboxIsNotReadAndIsNotAFailure()
    {
        var requests = new List<string>();
        var handler = new DelegateHandler(request =>
        {
            requests.Add(request.RequestUri!.AbsolutePath);
            return Response(HttpStatusCode.OK,
                """{"id":"immutable-1","parentFolderId":"deleted-folder","receivedDateTime":"2026-07-31T10:00:00Z"}""");
        });
        var source = new GraphApprovedInboxSource(
            new GraphMailClient(new FixedCredential(), Options().BaseUri, new HttpClient(handler)),
            new NoQuarantineStore());

        var message = await source.ReadNotifiedAsync(
            Lease(DefaultMailboxId, DefaultMailboxAddress, DefaultInboxFolderId, null, "lease"),
            "immutable-1",
            CancellationToken.None);

        Assert.Null(message);
        Assert.EndsWith("/messages/immutable-1", Assert.Single(requests), StringComparison.Ordinal);
    }

    [Fact]
    public async Task ANotifiedMessageAnsweredUnderAnotherIdIsRefused()
    {
        var handler = new DelegateHandler(_ => Response(HttpStatusCode.OK,
            """{"id":"another-message","parentFolderId":"inbox-folder","receivedDateTime":"2026-07-31T10:00:00Z"}"""));
        var source = new GraphApprovedInboxSource(
            new GraphMailClient(new FixedCredential(), Options().BaseUri, new HttpClient(handler)),
            new NoQuarantineStore());

        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => source.ReadNotifiedAsync(
            Lease(DefaultMailboxId, DefaultMailboxAddress, DefaultInboxFolderId, null, "lease"),
            "immutable-1",
            CancellationToken.None));
    }

    [Theory]
    [InlineData(-1, false)]
    [InlineData(0, true)]
    [InlineData(1, true)]
    public async Task NotifiedInboxUsesTheWipeBoundaryBeforeDownloadingMime(int secondsAfterCutoff, bool accepted)
    {
        var cutoff = new DateTimeOffset(2026, 7, 31, 10, 0, 0, TimeSpan.Zero);
        var mimeReads = 0;
        var handler = new DelegateHandler(request =>
        {
            if (request.RequestUri!.AbsolutePath.EndsWith("/$value", StringComparison.Ordinal))
            {
                mimeReads++;
                return Response(HttpStatusCode.OK, "Message-Id: <one@example.test>\r\n\r\nBody", "message/rfc822");
            }
            return Response(HttpStatusCode.OK,
                $$"""{"id":"immutable-1","parentFolderId":"inbox-folder","receivedDateTime":"{{cutoff.AddSeconds(secondsAfterCutoff):O}}"}""");
        });
        var source = new GraphApprovedInboxSource(
            new GraphMailClient(new FixedCredential(), Options().BaseUri, new HttpClient(handler)),
            new NoQuarantineStore());
        var lease = Lease(DefaultMailboxId, DefaultMailboxAddress, DefaultInboxFolderId, null, "lease")
            with { StartBoundaryUtc = cutoff };

        var message = await source.ReadNotifiedAsync(lease, "immutable-1", CancellationToken.None);

        Assert.Equal(accepted, message is not null);
        Assert.Equal(accepted ? 1 : 0, mimeReads);
    }

    [Fact]
    public async Task ExpiredDeltaCursorCannotReplayMailBeforeTheWipeButAdmitsNewMail()
    {
        var deltaReads = 0;
        var mimePaths = new List<string>();
        var handler = new DelegateHandler(request =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path.EndsWith("/$value", StringComparison.Ordinal))
            {
                mimePaths.Add(path);
                return Response(HttpStatusCode.OK, "Message-Id: <one@example.test>\r\n\r\nBody", "message/rfc822");
            }
            if (++deltaReads == 1)
            {
                return Response(HttpStatusCode.Gone, "{}");
            }
            return Response(HttpStatusCode.OK,
                """{"value":[{"id":"historic","parentFolderId":"inbox-folder","receivedDateTime":"2026-07-31T09:59:59Z"},{"id":"new","parentFolderId":"inbox-folder","receivedDateTime":"2026-07-31T10:00:00Z"}],"@odata.deltaLink":"https://graph.microsoft.com/v1.0/users/mailbox-id/mailFolders/inbox-folder/messages/delta?$deltatoken=reset"}""");
        });
        var source = new GraphApprovedInboxSource(
            new GraphMailClient(new FixedCredential(), Options().BaseUri, new HttpClient(handler)),
            new NoQuarantineStore());
        var cursor = GraphCursor.Serialize(new Uri(
            "https://graph.microsoft.com/v1.0/users/mailbox-id/mailFolders/inbox-folder/messages/delta?$deltatoken=stale"), 0);
        var lease = Lease(DefaultMailboxId, DefaultMailboxAddress, DefaultInboxFolderId, cursor, "lease")
            with { StartBoundaryUtc = new DateTimeOffset(2026, 7, 31, 10, 0, 0, TimeSpan.Zero) };

        var page = await source.ReadAsync(lease, 10, CancellationToken.None);

        Assert.Equal("new", Assert.Single(page.Messages).ImmutableMessageId);
        Assert.EndsWith("/messages/new/$value", Assert.Single(mimePaths), StringComparison.Ordinal);
        Assert.Equal(2, deltaReads);
    }

    /// <summary>
    /// Microsoft Graph guarantees only "at least the updated properties" on a sparse
    /// delta entry, so an already-known item can recur without receivedDateTime (e.g. a
    /// read/flag change) even though the initial call selected it. That must not stall
    /// the mailbox poll cursor the way it did in production (MAIL-029).
    /// </summary>
    [Fact]
    public async Task InboxSkipsASparseDeltaItemMissingReceivedDateTimeWithoutFetchingMime()
    {
        var requests = new List<string>();
        var handler = new DelegateHandler(request =>
        {
            requests.Add(request.RequestUri!.AbsolutePath);
            return Response(HttpStatusCode.OK,
                """{"value":[{"id":"sparse-update-1","parentFolderId":"inbox-folder"}],"@odata.deltaLink":"https://graph.microsoft.com/v1.0/users/mailbox-id/mailFolders/inbox-folder/messages/delta?$deltatoken=final"}""");
        });
        var options = Options();
        var source = new GraphApprovedInboxSource(
            new GraphMailClient(new FixedCredential(), options.BaseUri, new HttpClient(handler)),
            new NoQuarantineStore());

        var page = await source.ReadAsync(
            Lease(DefaultMailboxId, DefaultMailboxAddress, DefaultInboxFolderId, null, "lease"),
            10,
            CancellationToken.None);

        Assert.Empty(page.Messages);
        Assert.DoesNotContain(requests, path => path.EndsWith("/$value", StringComparison.Ordinal));
        var cursor = GraphCursor.Parse(page.NextCursor, new Uri("https://example.test"));
        Assert.Equal(
            "v1.0/users/mailbox-id/mailFolders/inbox-folder/messages/delta",
            cursor.PageUri.GetComponents(UriComponents.Path, UriFormat.Unescaped));
    }

    /// <summary>
    /// A present-but-unparseable receivedDateTime is a different, reportable fault from
    /// Graph genuinely omitting it, and must still surface rather than being silently
    /// treated as a benign sparse update (review finding on MAIL-029).
    /// </summary>
    [Fact]
    public async Task InboxThrowsOnAPresentButUnparseableReceivedDateTimeRatherThanSkipping()
    {
        var handler = new DelegateHandler(_ => Response(HttpStatusCode.OK,
            """{"value":[{"id":"corrupt-1","parentFolderId":"inbox-folder","receivedDateTime":"not-a-date"}],"@odata.deltaLink":"https://graph.microsoft.com/v1.0/users/mailbox-id/mailFolders/inbox-folder/messages/delta?$deltatoken=final"}"""));
        var options = Options();
        var source = new GraphApprovedInboxSource(
            new GraphMailClient(new FixedCredential(), options.BaseUri, new HttpClient(handler)),
            new NoQuarantineStore());

        await Assert.ThrowsAsync<InvalidDataException>(() => source.ReadAsync(
            Lease(DefaultMailboxId, DefaultMailboxAddress, DefaultInboxFolderId, null, "lease"),
            10,
            CancellationToken.None));
    }

    [Fact]
    public async Task InboxAcceptsTheGraphCanonicalODataCursorForTheExactFolder()
    {
        var handler = new DelegateHandler(_ => Response(
            HttpStatusCode.OK,
            """{"value":[],"@odata.deltaLink":"https://graph.microsoft.com/v1.0/users/mailbox-id/mailFolders('inbox-folder==')/messages/delta?$deltatoken=final"}"""));
        var options = GraphApprovedMailboxOptions.Create("https://graph.microsoft.com/v1.0/");
        var source = new GraphApprovedInboxSource(
            new GraphMailClient(new FixedCredential(), options.BaseUri, new HttpClient(handler)),
            new NoQuarantineStore());

        var page = await source.ReadAsync(
            Lease(DefaultMailboxId, DefaultMailboxAddress, "inbox-folder==", null, "lease"),
            10,
            CancellationToken.None);

        Assert.Empty(page.Messages);
        var cursor = GraphCursor.Parse(page.NextCursor, new Uri("https://example.test"));
        Assert.Equal(
            "v1.0/users/mailbox-id/mailFolders('inbox-folder==')/messages/delta",
            cursor.PageUri.GetComponents(UriComponents.Path, UriFormat.Unescaped));
    }

    /// <summary>
    /// The lease's own folder is what bounds the read. A persisted cursor pointing at a
    /// different folder of the same mailbox is refused before Graph is called, so the
    /// estate cannot be widened by a stale cursor.
    /// </summary>
    [Fact]
    public async Task InboxRejectsACursorForAnotherFolderOfTheSameMailboxBeforeCallingGraph()
    {
        var calls = 0;
        var handler = new DelegateHandler(_ => { calls++; return Response(HttpStatusCode.OK, "{}"); });
        var options = Options();
        var source = new GraphApprovedInboxSource(
            new GraphMailClient(new FixedCredential(), options.BaseUri, new HttpClient(handler)),
            new NoQuarantineStore());
        var otherFolderCursor = GraphCursor.Serialize(
            new Uri("https://graph.microsoft.com/v1.0/users/mailbox-id/mailFolders/other-folder/messages/delta?$deltatoken=x"),
            0);

        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => source.ReadAsync(
            Lease(DefaultMailboxId, DefaultMailboxAddress, DefaultInboxFolderId, otherFolderCursor, "lease"),
            10,
            CancellationToken.None));

        Assert.Equal(0, calls);
    }

    [Theory]
    [InlineData("has space", "inbox-folder")]
    [InlineData("mailbox-id", "has space")]
    [InlineData("mailbox-id", " ")]
    public async Task InboxRefusesALeaseWithoutAnExactMailboxAndFolderIdentity(
        string mailboxId,
        string inboxFolderIdentity)
    {
        var calls = 0;
        var handler = new DelegateHandler(_ => { calls++; return Response(HttpStatusCode.OK, "{}"); });
        var options = Options();
        var source = new GraphApprovedInboxSource(
            new GraphMailClient(new FixedCredential(), options.BaseUri, new HttpClient(handler)),
            new NoQuarantineStore());

        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => source.ReadAsync(
            Lease(mailboxId, DefaultMailboxAddress, inboxFolderIdentity, null, "lease"),
            10,
            CancellationToken.None));

        Assert.Equal(0, calls);
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized)]
    [InlineData(HttpStatusCode.Forbidden)]
    public async Task InboxReportsATenantThatHasNotAdmittedTheApplicationToThisMailbox(
        HttpStatusCode status)
    {
        var handler = new DelegateHandler(_ => Response(status, "{}"));
        var options = Options();
        var source = new GraphApprovedInboxSource(
            new GraphMailClient(new FixedCredential(), options.BaseUri, new HttpClient(handler)),
            new NoQuarantineStore());

        await Assert.ThrowsAsync<ApprovedMailboxAccessDeniedException>(() => source.ReadAsync(
            Lease(DefaultMailboxId, DefaultMailboxAddress, DefaultInboxFolderId, null, "lease"),
            10,
            CancellationToken.None));
    }

    /// <summary>
    /// The same singleton client reads a second mailbox in the same tick without being
    /// rebuilt, because it no longer closes over one mailbox.
    /// </summary>
    [Fact]
    public async Task OneClientReadsTwoMailboxesEachInsideItsOwnFolder()
    {
        var paths = new List<string>();
        var handler = new DelegateHandler(request =>
        {
            paths.Add(request.RequestUri!.AbsolutePath);
            var mailbox = request.RequestUri.AbsolutePath.Contains("mailbox-two", StringComparison.Ordinal)
                ? "mailbox-two"
                : "mailbox-id";
            var folder = string.Equals(mailbox, "mailbox-two", StringComparison.Ordinal)
                ? "inbox-two"
                : "inbox-folder";
            return Response(
                HttpStatusCode.OK,
                $$"""{"value":[],"@odata.deltaLink":"https://graph.microsoft.com/v1.0/users/{{mailbox}}/mailFolders/{{folder}}/messages/delta?$deltatoken=final"}""");
        });
        var options = Options();
        var source = new GraphApprovedInboxSource(
            new GraphMailClient(new FixedCredential(), options.BaseUri, new HttpClient(handler)),
            new NoQuarantineStore());

        await source.ReadAsync(
            Lease("mailbox-id", "a@collisionengineers.co.uk", "inbox-folder", null, "lease-1"),
            10,
            CancellationToken.None);
        await source.ReadAsync(
            Lease("mailbox-two", "b@collisionengineers.co.uk", "inbox-two", null, "lease-2"),
            10,
            CancellationToken.None);

        Assert.Contains(
            paths,
            path => path.Contains("mailbox-id/mailFolders/inbox-folder", StringComparison.Ordinal));
        Assert.Contains(
            paths,
            path => path.Contains("mailbox-two/mailFolders/inbox-two", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ExpiredDeltaCursorResetsToTheExactApprovedFolder()
    {
        var calls = 0;
        var handler = new DelegateHandler(request =>
        {
            calls++;
            if (calls == 1)
            {
                return Response(HttpStatusCode.Gone, "{}");
            }
            Assert.Contains("mailFolders/inbox-folder/messages/delta", request.RequestUri!.AbsoluteUri, StringComparison.Ordinal);
            return Response(HttpStatusCode.OK,
                """{"value":[],"@odata.deltaLink":"https://graph.microsoft.com/v1.0/users/mailbox-id/mailFolders/inbox-folder/messages/delta?$deltatoken=reset"}""");
        });
        var options = Options();
        var source = new GraphApprovedInboxSource(
            new GraphMailClient(new FixedCredential(), options.BaseUri, new HttpClient(handler)),
            new NoQuarantineStore());
        var staleCursor = GraphCursor.Serialize(
            new Uri("https://graph.microsoft.com/v1.0/users/mailbox-id/mailFolders/inbox-folder/messages/delta?$deltatoken=stale"),
            0);

        var page = await source.ReadAsync(
            Lease(DefaultMailboxId, DefaultMailboxAddress, DefaultInboxFolderId, staleCursor, "lease"),
            10,
            CancellationToken.None);

        Assert.Empty(page.Messages);
        Assert.Equal(2, calls);
    }

    [Fact]
    public async Task InboxRejectsPersistedCursorForAnotherFolderBeforeCallingGraph()
    {
        var calls = 0;
        var handler = new DelegateHandler(_ => { calls++; return Response(HttpStatusCode.OK, "{}"); });
        var options = Options();
        var source = new GraphApprovedInboxSource(
            new GraphMailClient(new FixedCredential(), options.BaseUri, new HttpClient(handler)),
            new NoQuarantineStore());
        var escapedCursor = GraphCursor.Serialize(
            new Uri("https://graph.microsoft.com/v1.0/users/other/mailFolders/other/messages/delta?$deltatoken=x"),
            0);

        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => source.ReadAsync(
            Lease(DefaultMailboxId, DefaultMailboxAddress, DefaultInboxFolderId, escapedCursor, "lease"),
            10,
            CancellationToken.None));

        Assert.Equal(0, calls);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("other-folder")]
    public async Task InboxRejectsAnItemOutsideTheExactApprovedFolderBeforeReadingMime(string? parentFolderId)
    {
        var mimeCalls = 0;
        var parentProperty = parentFolderId is null
            ? string.Empty
            : $",\"parentFolderId\":\"{parentFolderId}\"";
        var handler = new DelegateHandler(request =>
        {
            if (request.RequestUri!.AbsolutePath.EndsWith("/$value", StringComparison.Ordinal))
            {
                mimeCalls++;
                return Response(HttpStatusCode.OK, "Body", "message/rfc822");
            }
            return Response(HttpStatusCode.OK,
                $"{{\"value\":[{{\"id\":\"immutable-1\"{parentProperty},\"receivedDateTime\":\"2026-07-31T10:00:00Z\"}}],\"@odata.deltaLink\":\"https://graph.microsoft.com/v1.0/users/mailbox-id/mailFolders/inbox-folder/messages/delta?$deltatoken=final\"}}");
        });
        var options = Options();
        var source = new GraphApprovedInboxSource(
            new GraphMailClient(new FixedCredential(), options.BaseUri, new HttpClient(handler)),
            new NoQuarantineStore());

        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => source.ReadAsync(
            Lease(DefaultMailboxId, DefaultMailboxAddress, DefaultInboxFolderId, null, "lease"),
            10,
            CancellationToken.None));

        Assert.Equal(0, mimeCalls);
    }

    [Fact]
    public async Task SentThrottlingRetainsTheProviderRetryDelay()
    {
        var handler = new DelegateHandler(_ =>
        {
            var response = Response(HttpStatusCode.TooManyRequests, "{}");
            response.Headers.RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(TimeSpan.FromSeconds(17));
            return response;
        });
        var options = Options();
        var source = new GraphApprovedSentSource(
            new GraphMailClient(new FixedCredential(), options.BaseUri, new HttpClient(handler)),
            new KeptOriginals());

        var error = await Assert.ThrowsAsync<ApprovedSentSourceThrottledException>(() => source.ReadAsync(
            new(DefaultMailboxId, DefaultMailboxAddress, DefaultSentFolderId, null, "lease",
                Guid.NewGuid(), 1, new DateTimeOffset(2026, 7, 1, 0, 0, 0, TimeSpan.Zero)),
            10,
            CancellationToken.None));

        Assert.Equal(TimeSpan.FromSeconds(17), error.RetryAfter);
    }

    [Fact]
    public async Task SentDeltaParsesOperationMarkerAndExactMimeAttachmentHash()
    {
        var operationId = Guid.NewGuid();
        var approvedMailboxId = Guid.NewGuid();
        var attachmentBytes = new byte[] { 1, 2, 3, 4 };
        var mime = $"Message-Id: <sent@example.test>\r\nX-Pegasus-Operation-Id: {operationId:D}\r\nX-Pegasus-Mailbox-Id: {approvedMailboxId:D}\r\nX-Pegasus-Mailbox-Generation: 3\r\nX-Pegasus-Payload-Sha256: {new string('A', 64)}\r\nContent-Type: multipart/mixed; boundary=part\r\n\r\n--part\r\nContent-Type: text/plain\r\n\r\nBody\r\n--part\r\nContent-Type: application/pdf\r\nContent-Disposition: attachment; filename=report.pdf\r\nContent-Transfer-Encoding: base64\r\n\r\n{Convert.ToBase64String(attachmentBytes)}\r\n--part--\r\n";
        var handler = new DelegateHandler(request =>
            request.RequestUri!.AbsolutePath.EndsWith("/$value", StringComparison.Ordinal)
                ? Response(HttpStatusCode.OK, mime, "message/rfc822")
                : Response(HttpStatusCode.OK,
                    """{"value":[{"id":"immutable-sent","parentFolderId":"sent-items","sentDateTime":"2026-09-06T10:00:00Z","conversationId":"conversation","internetMessageId":"<sent@example.test>"}],"@odata.deltaLink":"https://graph.microsoft.com/v1.0/users/mailbox-id/mailFolders/sent-items/messages/delta?$deltatoken=final"}"""));
        var options = Options();
        var source = new GraphApprovedSentSource(
            new GraphMailClient(new FixedCredential(), options.BaseUri, new HttpClient(handler)),
            new KeptOriginals());
        var lease = new ApprovedSentPollLease(
            "mailbox-id", DefaultMailboxAddress, "sent-items", null, "lease",
            approvedMailboxId, 3, new DateTimeOffset(2026, 9, 6, 9, 0, 0, TimeSpan.Zero));

        var page = await source.ReadAsync(lease, 10, CancellationToken.None);

        var provenance = Assert.Single(page.Items).Provenance!;
        Assert.Equal(operationId, provenance.StaffMailOperationId);
        Assert.Equal(approvedMailboxId, provenance.StaffMailMailboxId);
        Assert.Equal(3, provenance.StaffMailMailboxGeneration);
        Assert.Equal(new string('A', 64), provenance.StaffMailPayloadHash);
        Assert.Equal(
            Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(attachmentBytes)),
            Assert.Single(provenance.AttachmentSha256!));
        Assert.Equal(new DateTimeOffset(2026, 9, 6, 10, 0, 0, TimeSpan.Zero), provenance.SentAtUtc);
    }

    [Fact]
    public async Task SentDeltaIgnoresCaseIdHeader()
    {
        var approvedMailboxId = Guid.NewGuid();
        var mime = $"Message-Id: <outlook@example.test>\r\nX-Pegasus-Case-Id: {Guid.NewGuid():D}\r\nContent-Type: text/plain\r\n\r\nReport attached\r\n";
        var handler = new DelegateHandler(request =>
            request.RequestUri!.AbsolutePath.EndsWith("/$value", StringComparison.Ordinal)
                ? Response(HttpStatusCode.OK, mime, "message/rfc822")
                : Response(HttpStatusCode.OK,
                    """{"value":[{"id":"immutable-outlook","parentFolderId":"sent-items","sentDateTime":"2026-09-06T10:00:00Z","conversationId":"conversation","internetMessageId":"<outlook@example.test>"}],"@odata.deltaLink":"https://graph.microsoft.com/v1.0/users/mailbox-id/mailFolders/sent-items/messages/delta?$deltatoken=final"}"""));
        var options = Options();
        var source = new GraphApprovedSentSource(
            new GraphMailClient(new FixedCredential(), options.BaseUri, new HttpClient(handler)),
            new KeptOriginals());
        var lease = new ApprovedSentPollLease(
            "mailbox-id", DefaultMailboxAddress, "sent-items", null, "lease",
            approvedMailboxId, 3, new DateTimeOffset(2026, 9, 6, 9, 0, 0, TimeSpan.Zero));

        var page = await source.ReadAsync(lease, 10, CancellationToken.None);

        var provenance = Assert.Single(page.Items).Provenance!;
        Assert.Empty(provenance.AuthoritativeCaseIdentities);
        Assert.Null(provenance.StaffMailOperationId);
    }

    [Fact]
    public async Task SentDeltaAdvancesPastHistoricItemsWithoutReadingOrRetainingMime()
    {
        var mimeReads = 0;
        var handler = new DelegateHandler(request =>
        {
            if (request.RequestUri!.AbsolutePath.EndsWith("/$value", StringComparison.Ordinal))
            {
                mimeReads++;
                return Response(HttpStatusCode.OK, "Message-Id: <old@example.test>\r\n\r\nOld", "message/rfc822");
            }
            return Response(HttpStatusCode.OK,
                """{"value":[{"id":"historic","parentFolderId":"sent-items","sentDateTime":"2026-09-06T08:59:59Z","conversationId":"old","internetMessageId":"<old@example.test>"}],"@odata.deltaLink":"https://graph.microsoft.com/v1.0/users/mailbox-id/mailFolders/sent-items/messages/delta?$deltatoken=final"}""");
        });
        var options = Options();
        var source = new GraphApprovedSentSource(
            new GraphMailClient(new FixedCredential(), options.BaseUri, new HttpClient(handler)),
            new KeptOriginals());

        var page = await source.ReadAsync(
            new("mailbox-id", DefaultMailboxAddress, "sent-items", null, "lease",
                Guid.NewGuid(), 2, new DateTimeOffset(2026, 9, 6, 9, 0, 0, TimeSpan.Zero)),
            10, CancellationToken.None);

        Assert.Empty(page.Items);
        Assert.False(page.HasMore);
        Assert.Equal(0, mimeReads);
        Assert.Contains("deltatoken", page.NextCursor, StringComparison.Ordinal);
    }

    /// <summary>
    /// A discovered Sent item's original is kept under its content hash, so it
    /// can be shown as it was sent, and the row records that it has HTML.
    /// </summary>
    [Fact]
    public async Task SentDeltaKeepsEachDiscoveredItemsOriginalUnderItsHash()
    {
        const string mime = "Message-Id: <kept@example.test>\r\nFrom: desk@example.test\r\nContent-Type: multipart/alternative; boundary=alt\r\n\r\n--alt\r\nContent-Type: text/plain\r\n\r\nBody\r\n--alt\r\nContent-Type: text/html\r\n\r\n<p>Body</p>\r\n--alt--\r\n";
        var handler = new DelegateHandler(request =>
            request.RequestUri!.AbsolutePath.EndsWith("/$value", StringComparison.Ordinal)
                ? Response(HttpStatusCode.OK, mime, "message/rfc822")
                : Response(HttpStatusCode.OK,
                    """{"value":[{"id":"immutable-sent","parentFolderId":"sent-items","sentDateTime":"2026-09-06T10:00:00Z","conversationId":"conversation","internetMessageId":"<kept@example.test>"}],"@odata.deltaLink":"https://graph.microsoft.com/v1.0/users/mailbox-id/mailFolders/sent-items/messages/delta?$deltatoken=final"}"""));
        var originals = new KeptOriginals();
        var source = new GraphApprovedSentSource(
            new GraphMailClient(new FixedCredential(), Options().BaseUri, new HttpClient(handler)),
            originals);

        var page = await source.ReadAsync(
            new("mailbox-id", DefaultMailboxAddress, "sent-items", null, "lease",
                Guid.NewGuid(), 2, new DateTimeOffset(2026, 9, 6, 9, 0, 0, TimeSpan.Zero)),
            10, CancellationToken.None);

        var item = Assert.Single(page.Items);
        var bytes = Encoding.ASCII.GetBytes(mime);
        var hash = Convert.ToHexString(SHA256.HashData(bytes));
        Assert.Equal(hash, item.SourceSha256);
        Assert.Equal(bytes, Assert.Single(originals.Kept, kept => kept.Key == hash).Value);
        Assert.True(item.RetainedMetadata!.HasHtmlBody);
    }

    /// <summary>A Sent item whose original cannot be kept is still reported; only the formatted view is lost.</summary>
    [Fact]
    public async Task SentDeltaReportsAnItemWhoseOriginalCannotBeKept()
    {
        var handler = new DelegateHandler(request =>
            request.RequestUri!.AbsolutePath.EndsWith("/$value", StringComparison.Ordinal)
                ? Response(HttpStatusCode.OK, "Message-Id: <unkept@example.test>\r\nContent-Type: text/plain\r\n\r\nBody", "message/rfc822")
                : Response(HttpStatusCode.OK,
                    """{"value":[{"id":"immutable-sent","parentFolderId":"sent-items","sentDateTime":"2026-09-06T10:00:00Z","conversationId":"conversation","internetMessageId":"<unkept@example.test>"}],"@odata.deltaLink":"https://graph.microsoft.com/v1.0/users/mailbox-id/mailFolders/sent-items/messages/delta?$deltatoken=final"}"""));
        var source = new GraphApprovedSentSource(
            new GraphMailClient(new FixedCredential(), Options().BaseUri, new HttpClient(handler)),
            new KeptOriginals(fails: true));

        var page = await source.ReadAsync(
            new("mailbox-id", DefaultMailboxAddress, "sent-items", null, "lease",
                Guid.NewGuid(), 2, new DateTimeOffset(2026, 9, 6, 9, 0, 0, TimeSpan.Zero)),
            10, CancellationToken.None);

        var item = Assert.Single(page.Items);
        Assert.Equal(ApprovedSentItemObservationKind.Discovered, item.ObservationKind);
        Assert.NotNull(item.Provenance);
    }

    [Fact]
    public async Task SentReadsAtMostTwoMessagesAtOnceAndKeepsDeltaOrderAndCursors()
    {
        static string Mime(string id) =>
            $"Message-Id: <{id}@example.test>\r\nContent-Type: text/plain\r\n\r\nBody {id}";

        var inFlight = 0;
        var peak = 0;
        var secondRead = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var handler = new AsyncHandler(async request =>
        {
            if (!request.RequestUri!.AbsolutePath.EndsWith("/$value", StringComparison.Ordinal))
            {
                return Response(HttpStatusCode.OK,
                    """{"value":[{"id":"sent-1","parentFolderId":"sent-items","sentDateTime":"2026-09-06T10:00:00Z","conversationId":"c","internetMessageId":"<sent-1@example.test>"},{"id":"sent-2","parentFolderId":"sent-items","sentDateTime":"2026-09-06T08:00:00Z","conversationId":"c","internetMessageId":"<sent-2@example.test>"},{"id":"sent-3","@removed":{"reason":"deleted"}},{"id":"sent-4","parentFolderId":"sent-items","sentDateTime":"2026-09-06T10:03:00Z","conversationId":"c","internetMessageId":"<sent-4@example.test>"},{"id":"sent-5","parentFolderId":"sent-items","sentDateTime":"2026-09-06T10:04:00Z","conversationId":"c","internetMessageId":"<sent-5@example.test>"}],"@odata.deltaLink":"https://graph.microsoft.com/v1.0/users/mailbox-id/mailFolders/sent-items/messages/delta?$deltatoken=final"}""");
            }

            var id = request.RequestUri.Segments[^2].TrimEnd('/');
            var now = Interlocked.Increment(ref inFlight);
            int seen;
            while ((seen = Volatile.Read(ref peak)) < now
                && Interlocked.CompareExchange(ref peak, now, seen) != seen)
            {
            }
            if (now >= 2)
            {
                secondRead.TrySetResult();
            }
            // Held until a second read is on the wire. A serial build never has one, so
            // it waits out the timeout and the peak assertion fails rather than hangs.
            await Task.WhenAny(secondRead.Task, Task.Delay(TimeSpan.FromSeconds(10)));
            secondRead.TrySetResult();
            await Task.Delay(50);
            Interlocked.Decrement(ref inFlight);
            return Response(HttpStatusCode.OK, Mime(id), "message/rfc822");
        });
        var source = new GraphApprovedSentSource(
            new GraphMailClient(new FixedCredential(), Options().BaseUri, new HttpClient(handler)),
            new KeptOriginals());

        var page = await source.ReadAsync(
            new("mailbox-id", DefaultMailboxAddress, "sent-items", null, "lease",
                Guid.NewGuid(), 2, new DateTimeOffset(2026, 9, 6, 9, 0, 0, TimeSpan.Zero)),
            4, CancellationToken.None);

        Assert.Equal(2, peak);
        Assert.Equal(3, page.Items.Count);
        Assert.Equal(ApprovedSentItemObservationKind.Discovered, page.Items[0].ObservationKind);
        Assert.Equal(ApprovedSentItemObservationKind.Deleted, page.Items[1].ObservationKind);
        Assert.Equal(ApprovedSentItemObservationKind.Discovered, page.Items[2].ObservationKind);
        Assert.Equal(
            [Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Encoding.ASCII.GetBytes(Mime("sent-1")))),
                Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Encoding.ASCII.GetBytes(Mime("sent-4"))))],
            page.Items.Where(item => item.ObservationKind == ApprovedSentItemObservationKind.Discovered)
                .Select(item => item.SourceSha256));
        Assert.Equal(
            [1, 3, 4],
            page.Items.Select(item =>
                GraphCursor.Parse(item.NextCursor, new Uri("https://example.test")).SkipCount));
        Assert.Equal(page.NextCursor, page.Items[^1].NextCursor);
        Assert.True(page.HasMore);
    }

    /// <summary>
    /// One throttled read fails the whole page, as a serial read did, with the
    /// throttle itself rather than an aggregate, and no page is returned.
    /// </summary>
    [Fact]
    public async Task SentPageFailsWholeWhenOneOfTheParallelReadsIsThrottled()
    {
        var handler = new AsyncHandler(async request =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (!path.EndsWith("/$value", StringComparison.Ordinal))
            {
                return Response(HttpStatusCode.OK,
                    """{"value":[{"id":"sent-1","parentFolderId":"sent-items","sentDateTime":"2026-09-06T10:00:00Z","conversationId":"c"},{"id":"sent-2","parentFolderId":"sent-items","sentDateTime":"2026-09-06T10:01:00Z","conversationId":"c"},{"id":"sent-3","parentFolderId":"sent-items","sentDateTime":"2026-09-06T10:02:00Z","conversationId":"c"}],"@odata.deltaLink":"https://graph.microsoft.com/v1.0/users/mailbox-id/mailFolders/sent-items/messages/delta?$deltatoken=final"}""");
            }

            await Task.Delay(10);
            return path.Contains("/sent-2/", StringComparison.Ordinal)
                ? Response(HttpStatusCode.TooManyRequests, "{}")
                : Response(HttpStatusCode.OK, "Message-Id: <m@example.test>\r\n\r\nBody", "message/rfc822");
        });
        var source = new GraphApprovedSentSource(
            new GraphMailClient(new FixedCredential(), Options().BaseUri, new HttpClient(handler)),
            new KeptOriginals());

        await Assert.ThrowsAsync<ApprovedSentSourceThrottledException>(() => source.ReadAsync(
            new("mailbox-id", DefaultMailboxAddress, "sent-items", null, "lease",
                Guid.NewGuid(), 2, new DateTimeOffset(2026, 9, 6, 9, 0, 0, TimeSpan.Zero)),
            10, CancellationToken.None));
    }

    /// <summary>
    /// The poll runs under the Worker's folded-job budget, which cancels it with the
    /// caller's token. A read in progress ends as a cancellation.
    /// </summary>
    [Fact]
    public async Task SentReadStopsWhenTheCallerCancels()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var handler = new CancellableAsyncHandler(async (request, token) =>
        {
            if (!request.RequestUri!.AbsolutePath.EndsWith("/$value", StringComparison.Ordinal))
            {
                return Response(HttpStatusCode.OK,
                    """{"value":[{"id":"sent-1","parentFolderId":"sent-items","sentDateTime":"2026-09-06T10:00:00Z","conversationId":"c"},{"id":"sent-2","parentFolderId":"sent-items","sentDateTime":"2026-09-06T10:01:00Z","conversationId":"c"}],"@odata.deltaLink":"https://graph.microsoft.com/v1.0/users/mailbox-id/mailFolders/sent-items/messages/delta?$deltatoken=final"}""");
            }

            started.TrySetResult();
            await Task.Delay(TimeSpan.FromSeconds(30), token);
            return Response(HttpStatusCode.OK, "Message-Id: <m@example.test>\r\n\r\nBody", "message/rfc822");
        });
        var source = new GraphApprovedSentSource(
            new GraphMailClient(new FixedCredential(), Options().BaseUri, new HttpClient(handler)),
            new KeptOriginals());
        using var cancellation = new CancellationTokenSource();

        var read = source.ReadAsync(
            new("mailbox-id", DefaultMailboxAddress, "sent-items", null, "lease",
                Guid.NewGuid(), 2, new DateTimeOffset(2026, 9, 6, 9, 0, 0, TimeSpan.Zero)),
            10, cancellation.Token);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(30));
        await cancellation.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => read);
    }

    /// <summary>
    /// The Inbox poll and the Sent poll of one mailbox, started together on one client,
    /// put at most two MIME reads on the mailbox between them; a webhook read of the
    /// same mailbox is not held behind them.
    /// </summary>
    [Fact]
    public async Task InboxAndSentPagesOfOneMailboxShareTwoReadsAndAWebhookReadIsNotHeld()
    {
        var inFlight = 0;
        var peak = 0;
        var pageReads = 0;
        var twoHeld = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var handler = new AsyncHandler(async request =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path.EndsWith("/messages/delta", StringComparison.Ordinal))
            {
                return path.Contains("/inbox-folder/", StringComparison.Ordinal)
                    ? Response(HttpStatusCode.OK,
                        """{"value":[{"id":"in-1","parentFolderId":"inbox-folder","receivedDateTime":"2026-07-31T10:00:00Z"},{"id":"in-2","parentFolderId":"inbox-folder","receivedDateTime":"2026-07-31T10:01:00Z"}],"@odata.deltaLink":"https://graph.microsoft.com/v1.0/users/mailbox-id/mailFolders/inbox-folder/messages/delta?$deltatoken=final"}""")
                    : Response(HttpStatusCode.OK,
                        """{"value":[{"id":"sent-1","parentFolderId":"sent-items","sentDateTime":"2026-09-06T10:00:00Z","conversationId":"c"},{"id":"sent-2","parentFolderId":"sent-items","sentDateTime":"2026-09-06T10:01:00Z","conversationId":"c"}],"@odata.deltaLink":"https://graph.microsoft.com/v1.0/users/mailbox-id/mailFolders/sent-items/messages/delta?$deltatoken=final"}""");
            }
            if (path.EndsWith("/messages/webhook-1", StringComparison.Ordinal))
            {
                return Response(HttpStatusCode.OK,
                    """{"id":"webhook-1","parentFolderId":"inbox-folder","receivedDateTime":"2026-07-31T10:02:00Z"}""");
            }

            var mime = Response(HttpStatusCode.OK, "Message-Id: <m@example.test>\r\n\r\nBody", "message/rfc822");
            if (path.Contains("/webhook-1/", StringComparison.Ordinal))
            {
                return mime;
            }

            var now = Interlocked.Increment(ref inFlight);
            int seen;
            while ((seen = Volatile.Read(ref peak)) < now
                && Interlocked.CompareExchange(ref peak, now, seen) != seen)
            {
            }
            if (Interlocked.Increment(ref pageReads) >= 2)
            {
                twoHeld.TrySetResult();
            }
            await release.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Interlocked.Decrement(ref inFlight);
            return mime;
        });
        var client = new GraphMailClient(new FixedCredential(), Options().BaseUri, new HttpClient(handler));
        var inbox = new GraphApprovedInboxSource(client, new NoQuarantineStore());
        var sent = new GraphApprovedSentSource(client, new KeptOriginals());

        var inboxRead = inbox.ReadAsync(
            Lease(DefaultMailboxId, DefaultMailboxAddress, DefaultInboxFolderId, null, "lease"),
            10, CancellationToken.None);
        var sentRead = sent.ReadAsync(
            new("mailbox-id", DefaultMailboxAddress, "sent-items", null, "lease",
                Guid.NewGuid(), 2, new DateTimeOffset(2026, 9, 6, 9, 0, 0, TimeSpan.Zero)),
            10, CancellationToken.None);
        await twoHeld.Task.WaitAsync(TimeSpan.FromSeconds(10));
        // Give any third read the time to reach the wire if the bound let it.
        await Task.Delay(200);
        var webhook = await inbox.ReadNotifiedAsync(
            Lease(DefaultMailboxId, DefaultMailboxAddress, DefaultInboxFolderId, null, "lease"),
            "webhook-1",
            CancellationToken.None);
        release.TrySetResult();
        await Task.WhenAll(inboxRead, sentRead);

        Assert.NotNull(webhook);
        Assert.Equal(2, peak);
    }

    [Fact]
    public async Task InboxCursorContinuesInsideAnOversizedGraphPageWithoutDroppingMessages()
    {
        var handler = new DelegateHandler(request => request.RequestUri!.AbsolutePath.EndsWith("/$value", StringComparison.Ordinal)
            ? Response(HttpStatusCode.OK, $"Message-Id: <{request.RequestUri.Segments[^2]}@example.test>\r\n\r\nBody", "message/rfc822")
            : Response(HttpStatusCode.OK,
                """{"value":[{"id":"immutable-1","parentFolderId":"inbox-folder","receivedDateTime":"2026-07-31T10:00:00Z"},{"id":"immutable-2","parentFolderId":"inbox-folder","receivedDateTime":"2026-07-31T10:01:00Z"}],"@odata.deltaLink":"https://graph.microsoft.com/v1.0/users/mailbox-id/mailFolders/inbox-folder/messages/delta?$deltatoken=final"}"""));
        var options = Options();
        var source = new GraphApprovedInboxSource(
            new GraphMailClient(new FixedCredential(), options.BaseUri, new HttpClient(handler)),
            new NoQuarantineStore());

        var first = await source.ReadAsync(
            Lease(DefaultMailboxId, DefaultMailboxAddress, DefaultInboxFolderId, null, "lease-1"),
            1,
            CancellationToken.None);
        var second = await source.ReadAsync(
            Lease(DefaultMailboxId, DefaultMailboxAddress, DefaultInboxFolderId, first.NextCursor, "lease-2"),
            1,
            CancellationToken.None);

        Assert.Equal("immutable-1", Assert.Single(first.Messages).ImmutableMessageId);
        Assert.Equal("immutable-2", Assert.Single(second.Messages).ImmutableMessageId);
        Assert.NotEqual(first.NextCursor, second.NextCursor);
    }

    /// <summary>
    /// The webhook wake already downloaded and retained a message, so the delta must
    /// not download it again. The mailbox is asked by the delta item's Graph id and
    /// Internet message id; an item it holds is neither read nor returned, and the
    /// cursors count its place, whether it is first, in the middle or last. Another
    /// item that reuses a retained Internet message id is still read.
    /// </summary>
    [Fact]
    public async Task InboxDoesNotDownloadADeltaItemTheMailboxAlreadyRetainedAndMovesPastIt()
    {
        var mimeReads = new List<string>();
        var handler = new DelegateHandler(request =>
        {
            if (request.RequestUri!.AbsolutePath.EndsWith("/$value", StringComparison.Ordinal))
            {
                mimeReads.Add(request.RequestUri.Segments[^2].TrimEnd('/'));
                return Response(HttpStatusCode.OK, "From: sender@example.test\r\n\r\nBody", "message/rfc822");
            }

            return Response(HttpStatusCode.OK,
                """{"value":[{"id":"retained-first","parentFolderId":"inbox-folder","receivedDateTime":"2026-07-31T10:00:00Z","internetMessageId":"<a@example.test>"},{"id":"reuses-a","parentFolderId":"inbox-folder","receivedDateTime":"2026-07-31T10:01:00Z","internetMessageId":"<a@example.test>"},{"id":"retained-last","parentFolderId":"inbox-folder","receivedDateTime":"2026-07-31T10:02:00Z","internetMessageId":"<c@example.test>"}],"@odata.deltaLink":"https://graph.microsoft.com/v1.0/users/mailbox-id/mailFolders/inbox-folder/messages/delta?$deltatoken=final"}""");
        });
        var options = Options();
        var source = new GraphApprovedInboxSource(
            new GraphMailClient(new FixedCredential(), options.BaseUri, new HttpClient(handler)),
            new NoQuarantineStore());
        var asked = new List<(string ImmutableMessageId, string InternetMessageIdentity)>();
        var retained = new HashSet<(string, string)>([
            ("retained-first", "<a@example.test>"),
            ("retained-last", "<c@example.test>")]);

        var page = await source.ReadAsync(
            Lease(DefaultMailboxId, DefaultMailboxAddress, DefaultInboxFolderId, null, "lease"),
            10,
            (immutableMessageId, internetMessageIdentity, _) =>
            {
                asked.Add((immutableMessageId, internetMessageIdentity));
                return Task.FromResult(retained.Contains((immutableMessageId, internetMessageIdentity)));
            },
            CancellationToken.None);

        Assert.Equal(
            [
                ("retained-first", "<a@example.test>"),
                ("reuses-a", "<a@example.test>"),
                ("retained-last", "<c@example.test>")
            ],
            asked);
        Assert.Equal(["reuses-a"], mimeReads);
        var message = Assert.Single(page.Messages);
        Assert.Equal("reuses-a", message.ImmutableMessageId);
        // The last message left in carries the cursor after the whole page, which
        // is past the retained item that follows it.
        Assert.Equal(page.NextCursor, message.NextCursor);
        Assert.Contains("deltatoken=final", page.NextCursor, StringComparison.Ordinal);
    }

    [Fact]
    public async Task InboxPageWhoseEveryItemIsAlreadyRetainedReturnsNoMessagesAndTheCursorAfterThem()
    {
        var requests = new List<string>();
        var handler = new DelegateHandler(request =>
        {
            requests.Add(request.RequestUri!.AbsolutePath);
            return Response(HttpStatusCode.OK,
                """{"value":[{"id":"retained-1","parentFolderId":"inbox-folder","receivedDateTime":"2026-07-31T10:00:00Z","internetMessageId":"<a@example.test>"}],"@odata.deltaLink":"https://graph.microsoft.com/v1.0/users/mailbox-id/mailFolders/inbox-folder/messages/delta?$deltatoken=final"}""");
        });
        var options = Options();
        var source = new GraphApprovedInboxSource(
            new GraphMailClient(new FixedCredential(), options.BaseUri, new HttpClient(handler)),
            new NoQuarantineStore());

        var page = await source.ReadAsync(
            Lease(DefaultMailboxId, DefaultMailboxAddress, DefaultInboxFolderId, null, "lease"),
            10,
            (_, _, _) => Task.FromResult(true),
            CancellationToken.None);

        Assert.Empty(page.Messages);
        Assert.DoesNotContain(requests, path => path.EndsWith("/$value", StringComparison.Ordinal));
        Assert.Contains("deltatoken=final", page.NextCursor, StringComparison.Ordinal);
    }

    /// <summary>
    /// The recovery poll reads a page's messages two at a time, the figure the
    /// Deleted Items search holds, and still returns them in delta order. The
    /// retained-message check stays serial and in page order, and each message
    /// carries the cursor for its own place in the page. The page is cut short of
    /// Graph's, and the item in the middle is already retained.
    /// </summary>
    [Fact]
    public async Task InboxReadsAtMostTwoMessagesAtOnceAndKeepsDeltaOrderAndCursors()
    {
        static string Mime(string id) =>
            $"From: sender@example.test\r\nSubject: Message {id}\r\nMessage-Id: <{id}@example.test>\r\n\r\nBody {id}";

        var inFlight = 0;
        var peak = 0;
        var secondRead = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var handler = new AsyncHandler(async request =>
        {
            if (!request.RequestUri!.AbsolutePath.EndsWith("/$value", StringComparison.Ordinal))
            {
                return Response(HttpStatusCode.OK,
                    """{"value":[{"id":"immutable-1","parentFolderId":"inbox-folder","receivedDateTime":"2026-07-31T10:00:00Z","internetMessageId":"<immutable-1@example.test>"},{"id":"immutable-2","parentFolderId":"inbox-folder","receivedDateTime":"2026-07-31T10:01:00Z","internetMessageId":"<immutable-2@example.test>"},{"id":"immutable-3","parentFolderId":"inbox-folder","receivedDateTime":"2026-07-31T10:02:00Z","internetMessageId":"<immutable-3@example.test>"},{"id":"immutable-4","parentFolderId":"inbox-folder","receivedDateTime":"2026-07-31T10:03:00Z","internetMessageId":"<immutable-4@example.test>"},{"id":"immutable-5","parentFolderId":"inbox-folder","receivedDateTime":"2026-07-31T10:04:00Z","internetMessageId":"<immutable-5@example.test>"}],"@odata.deltaLink":"https://graph.microsoft.com/v1.0/users/mailbox-id/mailFolders/inbox-folder/messages/delta?$deltatoken=final"}""");
            }

            var id = request.RequestUri.Segments[^2].TrimEnd('/');
            var now = Interlocked.Increment(ref inFlight);
            int seen;
            while ((seen = Volatile.Read(ref peak)) < now
                && Interlocked.CompareExchange(ref peak, now, seen) != seen)
            {
            }
            if (now >= 2)
            {
                secondRead.TrySetResult();
            }
            // Held until a second read is on the wire. A serial build never has one, so
            // it waits out the timeout and the peak assertion fails rather than hangs.
            await Task.WhenAny(secondRead.Task, Task.Delay(TimeSpan.FromSeconds(10)));
            secondRead.TrySetResult();
            await Task.Delay(50);
            Interlocked.Decrement(ref inFlight);
            return Response(HttpStatusCode.OK, Mime(id), "message/rfc822");
        });
        var source = new GraphApprovedInboxSource(
            new GraphMailClient(new FixedCredential(), Options().BaseUri, new HttpClient(handler)),
            new NoQuarantineStore());
        var asked = new List<string>();

        var page = await source.ReadAsync(
            Lease(DefaultMailboxId, DefaultMailboxAddress, DefaultInboxFolderId, null, "lease"),
            4,
            (immutableMessageId, _, _) =>
            {
                asked.Add(immutableMessageId);
                return Task.FromResult(immutableMessageId == "immutable-3");
            },
            CancellationToken.None);

        var expected = new[] { "immutable-1", "immutable-2", "immutable-4" };
        Assert.Equal(2, peak);
        Assert.Equal(["immutable-1", "immutable-2", "immutable-3", "immutable-4"], asked);
        Assert.Equal(expected, page.Messages.Select(message => message.ImmutableMessageId));
        Assert.Equal(
            expected.Select(id => $"Message {id}.eml"),
            page.Messages.Select(message => message.FileName));
        Assert.Equal(
            expected.Select(Mime),
            page.Messages.Select(message => Encoding.ASCII.GetString(message.MimeContent.Span)));
        Assert.Equal(
            [new DateTimeOffset(2026, 7, 31, 10, 0, 0, TimeSpan.Zero),
                new DateTimeOffset(2026, 7, 31, 10, 1, 0, TimeSpan.Zero),
                new DateTimeOffset(2026, 7, 31, 10, 3, 0, TimeSpan.Zero)],
            page.Messages.Select(message => message.ReceivedAtUtc));
        Assert.Equal(
            [1, 2, 4],
            page.Messages.Select(message =>
                GraphCursor.Parse(message.NextCursor, new Uri("https://example.test")).SkipCount));
        Assert.Equal(page.NextCursor, page.Messages[^1].NextCursor);
    }

    /// <summary>
    /// One throttled read fails the whole page, as a serial read did, with the
    /// throttle itself rather than an aggregate, and no page is returned.
    /// </summary>
    [Fact]
    public async Task InboxPageFailsWholeWhenOneOfTheParallelReadsIsThrottled()
    {
        var handler = new AsyncHandler(async request =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (!path.EndsWith("/$value", StringComparison.Ordinal))
            {
                return Response(HttpStatusCode.OK,
                    """{"value":[{"id":"immutable-1","parentFolderId":"inbox-folder","receivedDateTime":"2026-07-31T10:00:00Z"},{"id":"immutable-2","parentFolderId":"inbox-folder","receivedDateTime":"2026-07-31T10:01:00Z"},{"id":"immutable-3","parentFolderId":"inbox-folder","receivedDateTime":"2026-07-31T10:02:00Z"}],"@odata.deltaLink":"https://graph.microsoft.com/v1.0/users/mailbox-id/mailFolders/inbox-folder/messages/delta?$deltatoken=final"}""");
            }

            await Task.Delay(10);
            return path.Contains("/immutable-2/", StringComparison.Ordinal)
                ? Response(HttpStatusCode.TooManyRequests, "{}")
                : Response(HttpStatusCode.OK, "From: sender@example.test\r\n\r\nBody", "message/rfc822");
        });
        var source = new GraphApprovedInboxSource(
            new GraphMailClient(new FixedCredential(), Options().BaseUri, new HttpClient(handler)),
            new NoQuarantineStore());

        await Assert.ThrowsAsync<ApprovedSentSourceThrottledException>(() => source.ReadAsync(
            Lease(DefaultMailboxId, DefaultMailboxAddress, DefaultInboxFolderId, null, "lease"),
            10,
            CancellationToken.None));
    }

    /// <summary>
    /// The recovery poll runs under the Worker's folded-job budget, which cancels
    /// it with the caller's token. A read in progress ends as a cancellation, so
    /// the Worker records the budget and not a Graph fault.
    /// </summary>
    [Fact]
    public async Task InboxReadStopsWhenTheCallerCancels()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var handler = new CancellableAsyncHandler(async (request, token) =>
        {
            if (!request.RequestUri!.AbsolutePath.EndsWith("/$value", StringComparison.Ordinal))
            {
                return Response(HttpStatusCode.OK,
                    """{"value":[{"id":"immutable-1","parentFolderId":"inbox-folder","receivedDateTime":"2026-07-31T10:00:00Z"},{"id":"immutable-2","parentFolderId":"inbox-folder","receivedDateTime":"2026-07-31T10:01:00Z"}],"@odata.deltaLink":"https://graph.microsoft.com/v1.0/users/mailbox-id/mailFolders/inbox-folder/messages/delta?$deltatoken=final"}""");
            }

            started.TrySetResult();
            await Task.Delay(TimeSpan.FromSeconds(30), token);
            return Response(HttpStatusCode.OK, "From: sender@example.test\r\n\r\nBody", "message/rfc822");
        });
        var source = new GraphApprovedInboxSource(
            new GraphMailClient(new FixedCredential(), Options().BaseUri, new HttpClient(handler)),
            new NoQuarantineStore());
        using var cancellation = new CancellationTokenSource();

        var read = source.ReadAsync(
            Lease(DefaultMailboxId, DefaultMailboxAddress, DefaultInboxFolderId, null, "lease"),
            10,
            cancellation.Token);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(30));
        await cancellation.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => read);
    }

    /// <summary>
    /// Graph is not always able to give an Internet message id, and then there is
    /// nothing to ask: the item is downloaded as it always was, and the check is
    /// never called for it.
    /// </summary>
    [Fact]
    public async Task InboxDownloadsAnItemWithoutAnInternetMessageIdWithoutAskingTheMailbox()
    {
        var mimeReads = new List<string>();
        var handler = new DelegateHandler(request =>
        {
            if (request.RequestUri!.AbsolutePath.EndsWith("/$value", StringComparison.Ordinal))
            {
                mimeReads.Add(request.RequestUri.Segments[^2].TrimEnd('/'));
                return Response(HttpStatusCode.OK, "From: sender@example.test\r\n\r\nBody", "message/rfc822");
            }

            return Response(HttpStatusCode.OK,
                """{"value":[{"id":"no-internet-id","parentFolderId":"inbox-folder","receivedDateTime":"2026-07-31T10:00:00Z"}],"@odata.deltaLink":"https://graph.microsoft.com/v1.0/users/mailbox-id/mailFolders/inbox-folder/messages/delta?$deltatoken=final"}""");
        });
        var options = Options();
        var source = new GraphApprovedInboxSource(
            new GraphMailClient(new FixedCredential(), options.BaseUri, new HttpClient(handler)),
            new NoQuarantineStore());
        var asked = 0;

        var page = await source.ReadAsync(
            Lease(DefaultMailboxId, DefaultMailboxAddress, DefaultInboxFolderId, null, "lease"),
            10,
            (_, _, _) =>
            {
                asked++;
                return Task.FromResult(true);
            },
            CancellationToken.None);

        Assert.Equal(0, asked);
        Assert.Equal(["no-internet-id"], mimeReads);
        Assert.Equal("no-internet-id", Assert.Single(page.Messages).ImmutableMessageId);
    }

    // Core quarantines a message over the mailbox bound once it has been read. A body
    // Graph declares over the bound reaches the same quarantine without being read into
    // memory: the content here throws if anything buffers it.
    [Fact]
    public async Task InboxQuarantinesAMessageDeclaredOverTheBoundWithoutBufferingIt()
    {
        const int bound = 64;
        var body = MimeOfLength(bound + 1);
        var hash = Convert.ToHexString(SHA256.HashData(body));
        var root = Path.Combine(
            Path.GetTempPath(),
            "Pegasus.GraphMimeBoundTests",
            Guid.NewGuid().ToString("N"));
        try
        {
            using var store = new FileSystemIntakeArtifactStore(root);
            var source = new GraphApprovedInboxSource(
                new GraphMailClient(new FixedCredential(), Options().BaseUri, new HttpClient(
                    MimeHandler(() => new TestMimeContent(body, declaresLength: true, buffers: false)))),
                store,
                bound);
            var lease = Lease(DefaultMailboxId, DefaultMailboxAddress, DefaultInboxFolderId, null, "lease");

            var polled = Assert.Single((await source.ReadAsync(lease, 10, CancellationToken.None)).Messages);
            var notified = await source.ReadNotifiedAsync(lease, "immutable-1", CancellationToken.None);

            Assert.NotNull(notified);
            var expected = new ApprovedInboxSourceRejection(
                "message_too_large",
                bound + 1,
                hash,
                $"sha256/{hash[..2]}/{hash}");
            foreach (var message in new[] { polled, notified })
            {
                Assert.Equal(expected, message.SourceRejection);
                Assert.True(message.MimeContent.IsEmpty);
                Assert.Null(message.RetainedMetadata);
            }
            await store.VerifyAsync(new(expected.RetentionKey!, hash, bound + 1), CancellationToken.None);
        }
        finally
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }

    // At the bound, or with no declared length to judge by (a chunked response), the
    // message is read whole as before and the quarantine store is never touched. Core
    // still applies the bound to whatever arrives.
    [Theory]
    [InlineData(64, true)]
    [InlineData(65, false)]
    public async Task InboxReadsAMessageAtTheBoundOrWithoutADeclaredLengthWhole(int length, bool declaresLength)
    {
        const int bound = 64;
        var body = MimeOfLength(length);
        var source = new GraphApprovedInboxSource(
            new GraphMailClient(new FixedCredential(), Options().BaseUri, new HttpClient(
                MimeHandler(() => new TestMimeContent(body, declaresLength, buffers: true)))),
            new NoQuarantineStore(),
            bound);
        var lease = Lease(DefaultMailboxId, DefaultMailboxAddress, DefaultInboxFolderId, null, "lease");

        var polled = Assert.Single((await source.ReadAsync(lease, 10, CancellationToken.None)).Messages);
        var notified = await source.ReadNotifiedAsync(lease, "immutable-1", CancellationToken.None);

        Assert.NotNull(notified);
        foreach (var message in new[] { polled, notified })
        {
            Assert.Null(message.SourceRejection);
            Assert.Equal(body, message.MimeContent.ToArray());
            Assert.Equal("Bound", message.RetainedMetadata?.Subject);
        }
    }

    // Graph faulting while the quarantine store reads its body is a Graph read failure,
    // exactly as it is for a message read whole, not a retention failure.
    [Fact]
    public async Task InboxSurfacesAGraphReadFaultOnAnOversizedBodyAsTheReadFault()
    {
        const int bound = 64;
        var root = Path.Combine(
            Path.GetTempPath(),
            "Pegasus.GraphMimeBoundTests",
            Guid.NewGuid().ToString("N"));
        try
        {
            using var store = new FileSystemIntakeArtifactStore(root);
            var source = new GraphApprovedInboxSource(
                new GraphMailClient(new FixedCredential(), Options().BaseUri, new HttpClient(
                    MimeHandler(() => new FaultingMimeContent(bound + 1)))),
                store,
                bound);
            var lease = Lease(DefaultMailboxId, DefaultMailboxAddress, DefaultInboxFolderId, null, "lease");

            await Assert.ThrowsAsync<HttpIOException>(
                () => source.ReadAsync(lease, 10, CancellationToken.None));
            await Assert.ThrowsAsync<HttpIOException>(
                () => source.ReadNotifiedAsync(lease, "immutable-1", CancellationToken.None));
        }
        finally
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }

    // A fault in the quarantine store itself, after Graph's body read cleanly, is the
    // retention failure.
    [Fact]
    public async Task InboxReportsAQuarantineStoreFaultOnAnOversizedBodyAsARetentionFailure()
    {
        const int bound = 64;
        var body = MimeOfLength(bound + 1);
        var store = new WriteFaultQuarantineStore();
        var source = new GraphApprovedInboxSource(
            new GraphMailClient(new FixedCredential(), Options().BaseUri, new HttpClient(
                MimeHandler(() => new TestMimeContent(body, declaresLength: true, buffers: false)))),
            store,
            bound);
        var lease = Lease(DefaultMailboxId, DefaultMailboxAddress, DefaultInboxFolderId, null, "lease");

        var polled = await Assert.ThrowsAsync<IntakeArtifactRetentionException>(
            () => source.ReadAsync(lease, 10, CancellationToken.None));
        var notified = await Assert.ThrowsAsync<IntakeArtifactRetentionException>(
            () => source.ReadNotifiedAsync(lease, "immutable-1", CancellationToken.None));

        Assert.IsType<IOException>(polled.InnerException);
        Assert.IsType<IOException>(notified.InnerException);
        Assert.Equal(new long[] { bound + 1, bound + 1 }, store.BytesRead);
    }

    /// <summary>
    /// A staff forward's original Pegasus never retained is looked up in
    /// the mailbox that forwarded it by its Message-ID. Graph holds the header
    /// with its angle brackets and compares it without regard to case, so a
    /// retained reply identity, upper-cased and without brackets, is given
    /// the brackets and nothing else; a quote is doubled for the filter.
    /// </summary>
    [Theory]
    [InlineData("ABC'1@EXAMPLE.INVALID")]
    [InlineData("<ABC'1@EXAMPLE.INVALID>")]
    public async Task AMessageIsFoundInItsMailboxByItsMessageId(string retainedIdentity)
    {
        Uri? asked = null;
        string? prefer = null;
        using var handler = new DelegateHandler(request =>
        {
            asked = request.RequestUri;
            prefer = request.Headers.TryGetValues("Prefer", out var values) ? string.Join(",", values) : null;
            return Response(
                HttpStatusCode.OK,
                """{"value":[{"id":"immutable-1","parentFolderId":"inbox-folder"},{"id":"immutable-2","parentFolderId":"sent-folder"}]}""");
        });
        using var http = new HttpClient(handler);
        var mover = new GraphRetainedMessageMover(new GraphMailClient(new FixedCredential(), Options().BaseUri, http));

        var found = await mover.FindMessagesAsync("desk@collisionengineers.co.uk", retainedIdentity, CancellationToken.None);

        Assert.Equal(
            new[]
            {
                new MailboxMessageLocation("immutable-1", "inbox-folder"),
                new MailboxMessageLocation("immutable-2", "sent-folder")
            },
            found);
        Assert.NotNull(asked);
        Assert.Equal(
            "/v1.0/users/desk@collisionengineers.co.uk/messages",
            Uri.UnescapeDataString(asked!.AbsolutePath));
        var query = Uri.UnescapeDataString(asked.Query);
        Assert.Contains("$filter=internetMessageId eq '<ABC''1@EXAMPLE.INVALID>'", query, StringComparison.Ordinal);
        Assert.Contains("$select=id,parentFolderId", query, StringComparison.Ordinal);
        Assert.Equal("IdType=\"ImmutableId\"", prefer);
    }

    /// <summary>
    /// A failed Graph read names Graph's error code and the request ids Microsoft
    /// asks to be quoted, and never the response body, which may name a message or
    /// an address.
    /// </summary>
    [Fact]
    public async Task AFailedGraphReadNamesGraphsErrorCodeAndRequestIdsAndNoneOfTheBody()
    {
        var handler = new DelegateHandler(_ =>
        {
            var response = Response(
                HttpStatusCode.BadGateway,
                """{"error":{"code":"ErrorServerBusy","message":"Mailbox patient@example.invalid is busy: secret subject"}}""");
            response.Headers.TryAddWithoutValidation("request-id", "11111111-aaaa-bbbb-cccc-222222222222");
            response.Headers.TryAddWithoutValidation("client-request-id", "33333333-dddd-eeee-ffff-444444444444");
            return response;
        });
        using var http = new HttpClient(handler);
        var mover = new GraphRetainedMessageMover(new GraphMailClient(new FixedCredential(), Options().BaseUri, http));

        var fault = await Assert.ThrowsAsync<ApprovedMailboxServerFaultException>(
            () => mover.GetParentFolderIdAsync("mailbox-id", "immutable-1", CancellationToken.None));
        var error = Assert.IsType<HttpRequestException>(fault.InnerException);

        Assert.Equal(HttpStatusCode.BadGateway, error.StatusCode);
        Assert.StartsWith(
            "Microsoft Graph returned 502 (error code ErrorServerBusy, request-id 11111111-aaaa-bbbb-cccc-222222222222, client-request-id 33333333-dddd-eeee-ffff-444444444444); response length ",
            error.Message,
            StringComparison.Ordinal);
        Assert.DoesNotContain("patient@", error.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("secret subject", error.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("not json at all")]
    [InlineData("""{"error":{"code":"has spaces and <markup>"}}""")]
    [InlineData("""{"error":"ErrorServerBusy"}""")]
    public async Task AFailedGraphReadWithNothingSafeToQuoteKeepsTheShortForm(string body)
    {
        var handler = new DelegateHandler(_ => Response(HttpStatusCode.InternalServerError, body));
        using var http = new HttpClient(handler);
        var mover = new GraphRetainedMessageMover(new GraphMailClient(new FixedCredential(), Options().BaseUri, http));

        var fault = await Assert.ThrowsAsync<ApprovedMailboxServerFaultException>(
            () => mover.GetParentFolderIdAsync("mailbox-id", "immutable-1", CancellationToken.None));

        Assert.Equal($"Microsoft Graph returned 500; response length {body.Length}.", fault.Message);
    }

    /// <summary>
    /// A Graph 5xx on any tidy read or move reaches the tidies as the fault of the
    /// mailbox's server, with Graph's error code and request id still on it; any
    /// other failure keeps its own type.
    /// </summary>
    [Theory]
    [InlineData(HttpStatusCode.InternalServerError)]
    [InlineData(HttpStatusCode.BadGateway)]
    [InlineData(HttpStatusCode.ServiceUnavailable)]
    [InlineData(HttpStatusCode.GatewayTimeout)]
    public async Task AGraphServerErrorOnATidyCallIsTheFaultOfTheMailboxsServer(HttpStatusCode status)
    {
        var handler = new DelegateHandler(_ =>
        {
            var response = Response(status, """{"error":{"code":"ErrorServerBusy"}}""");
            response.Headers.TryAddWithoutValidation("request-id", "11111111-aaaa-bbbb-cccc-222222222222");
            return response;
        });
        using var http = new HttpClient(handler);
        var mover = new GraphRetainedMessageMover(new GraphMailClient(new FixedCredential(), Options().BaseUri, http));

        var reads = await Assert.ThrowsAsync<ApprovedMailboxServerFaultException>(
            () => mover.GetParentFolderIdAsync("mailbox-id", "immutable-1", CancellationToken.None));
        await Assert.ThrowsAsync<ApprovedMailboxServerFaultException>(
            () => mover.ResolveDeletedItemsFolderIdAsync("mailbox-id", CancellationToken.None));
        await Assert.ThrowsAsync<ApprovedMailboxServerFaultException>(
            () => mover.FindMessagesAsync("mailbox-id", "<a@sender.example>", CancellationToken.None));
        await Assert.ThrowsAsync<ApprovedMailboxServerFaultException>(
            () => mover.MoveAsync(new("mailbox-id", "inbox", "immutable-1", "deleted"), CancellationToken.None));

        var inner = Assert.IsType<HttpRequestException>(reads.InnerException);
        Assert.Equal(status, inner.StatusCode);
        Assert.Contains("ErrorServerBusy", reads.Message, StringComparison.Ordinal);
        Assert.Contains("11111111-aaaa-bbbb-cccc-222222222222", reads.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AGraphClientErrorOnATidyCallKeepsItsOwnType()
    {
        var handler = new DelegateHandler(_ => Response(HttpStatusCode.BadRequest, "{}"));
        using var http = new HttpClient(handler);
        var mover = new GraphRetainedMessageMover(new GraphMailClient(new FixedCredential(), Options().BaseUri, http));

        var error = await Assert.ThrowsAsync<HttpRequestException>(
            () => mover.ResolveDeletedItemsFolderIdAsync("mailbox-id", CancellationToken.None));

        Assert.Equal(HttpStatusCode.BadRequest, error.StatusCode);
    }

    [Fact]
    public async Task AFailedStaffMailCallNamesGraphsErrorCodeAndRequestIdsToo()
    {
        var options = Options();
        var sender = new GraphStaffMailSender(
            new GraphMailClient(new FixedCredential(), options.BaseUri,
                new HttpClient(new DelegateHandler(_ =>
                {
                    var response = Response(
                        HttpStatusCode.ServiceUnavailable,
                        """{"error":{"code":"MailboxNotEnabledForRESTAPI","message":"patient@example.invalid"}}""");
                    response.Headers.TryAddWithoutValidation("request-id", "11111111-aaaa-bbbb-cccc-222222222222");
                    return response;
                }))),
            new HttpClient(new DelegateHandler(_ => throw new InvalidOperationException())),
            new UploadProgressFake());

        var error = await Assert.ThrowsAsync<HttpRequestException>(() =>
            sender.CreateDraftAsync(
                new(Guid.NewGuid(), "mailbox-id", 1, 10_000_000),
                Operation(Guid.NewGuid()) with { PayloadHash = "PAYLOAD-HASH" },
                StaffCommand(Guid.NewGuid()),
                CancellationToken.None));

        Assert.Equal(HttpStatusCode.ServiceUnavailable, error.StatusCode);
        Assert.StartsWith(
            "Microsoft Graph returned 503 (error code MailboxNotEnabledForRESTAPI, request-id 11111111-aaaa-bbbb-cccc-222222222222); response length ",
            error.Message,
            StringComparison.Ordinal);
        Assert.DoesNotContain("patient@", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TheInboxLogsTheRestartAfterAnExpiredDeltaCursor()
    {
        var calls = 0;
        var handler = new DelegateHandler(_ =>
        {
            calls++;
            return calls == 1
                ? Response(HttpStatusCode.Gone, "{}")
                : Response(HttpStatusCode.OK,
                    """{"value":[],"@odata.deltaLink":"https://graph.microsoft.com/v1.0/users/mailbox-id/mailFolders/inbox-folder/messages/delta?$deltatoken=reset"}""");
        });
        var log = new RecordedLog<GraphApprovedInboxSource>();
        var source = new GraphApprovedInboxSource(
            new GraphMailClient(new FixedCredential(), Options().BaseUri, new HttpClient(handler)),
            new NoQuarantineStore(),
            logger: log);
        var staleCursor = GraphCursor.Serialize(
            new Uri("https://graph.microsoft.com/v1.0/users/mailbox-id/mailFolders/inbox-folder/messages/delta?$deltatoken=stale"),
            0);

        await source.ReadAsync(
            Lease(DefaultMailboxId, DefaultMailboxAddress, DefaultInboxFolderId, staleCursor, "lease"),
            10,
            CancellationToken.None);

        var entry = Assert.Single(log.Entries);
        Assert.Equal(LogLevel.Warning, entry.Level);
        Assert.Contains("11111111-1111-1111-1111-111111111111", entry.Message, StringComparison.Ordinal);
        Assert.Contains("Inbox", entry.Message, StringComparison.Ordinal);
        Assert.Contains("reading again from the initial delta link", entry.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(DefaultMailboxAddress, entry.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TheSentSourceLogsTheRestartAfterAnExpiredDeltaCursor()
    {
        var calls = 0;
        var handler = new DelegateHandler(_ =>
        {
            calls++;
            return calls == 1
                ? Response(HttpStatusCode.Gone, "{}")
                : Response(HttpStatusCode.OK,
                    """{"value":[],"@odata.deltaLink":"https://graph.microsoft.com/v1.0/users/mailbox-id/mailFolders/sent-folder/messages/delta?$deltatoken=reset"}""");
        });
        var log = new RecordedLog<GraphApprovedSentSource>();
        var source = new GraphApprovedSentSource(
            new GraphMailClient(new FixedCredential(), Options().BaseUri, new HttpClient(handler)),
            new KeptOriginals(),
            log);
        var staleCursor = GraphCursor.Serialize(
            new Uri("https://graph.microsoft.com/v1.0/users/mailbox-id/mailFolders/sent-folder/messages/delta?$deltatoken=stale"),
            0);
        var approvedMailboxId = Guid.NewGuid();

        await source.ReadAsync(
            new(DefaultMailboxId, DefaultMailboxAddress, DefaultSentFolderId, staleCursor, "lease",
                approvedMailboxId, 1, new DateTimeOffset(2026, 7, 1, 0, 0, 0, TimeSpan.Zero)),
            10,
            CancellationToken.None);

        var entry = Assert.Single(log.Entries);
        Assert.Equal(LogLevel.Warning, entry.Level);
        Assert.Contains(approvedMailboxId.ToString(), entry.Message, StringComparison.Ordinal);
        Assert.Contains("Sent Items", entry.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(DefaultMailboxAddress, entry.Message, StringComparison.Ordinal);
    }

    private const string DefaultMailboxId = "mailbox-id";
    private const string DefaultMailboxAddress = "instructions@collisionengineers.co.uk";
    private const string DefaultInboxFolderId = "inbox-folder";
    private const string DefaultSentFolderId = "sent-folder";

    private static GraphApprovedMailboxOptions Options() =>
        GraphApprovedMailboxOptions.Create("https://graph.microsoft.com/v1.0/");

    /// <summary>The Graph attachment listing (metadata only) or one attachment's content.</summary>
    private static string ReconciliationBody(HttpRequestMessage request, byte[] bytes) =>
        request.RequestUri!.AbsolutePath.EndsWith("/attachments", StringComparison.Ordinal)
            ? System.Text.Json.JsonSerializer.Serialize(new
            {
                value = new[] { new { id = "att-1", name = "report.pdf", size = bytes.Length,
                    contentType = "application/pdf" } }
            })
            : System.Text.Json.JsonSerializer.Serialize(new { contentBytes = Convert.ToBase64String(bytes) });

    private static HttpResponseMessage Response(HttpStatusCode status, string body, string mediaType = "application/json") =>
        new(status) { Content = new StringContent(body, Encoding.UTF8, mediaType) };

    private sealed class UploadProgressFake : IStaffMailUploadProgress
    {
        public StaffMailUploadSession? Current { get; set; }
        public bool Completed { get; private set; }
        public Task<StaffMailUploadSession?> GetAsync(Guid operationId, Guid attachmentVersionId,
            CancellationToken cancellationToken) => Task.FromResult(Current);

        public Task SaveAsync(Guid operationId, Guid attachmentVersionId,
            StaffMailUploadSession session, CancellationToken cancellationToken) { Current = session; return Task.CompletedTask; }

        public Task CompleteAsync(Guid operationId, Guid attachmentVersionId,
            CancellationToken cancellationToken) { Completed = true; return Task.CompletedTask; }
    }

    private sealed class RecordedLog<T> : ILogger<T>
    {
        public List<(LogLevel Level, string Message)> Entries { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            Entries.Add((logLevel, formatter(state, exception)));
    }

    private sealed class FixedCredential : TokenCredential
    {
        public override AccessToken GetToken(TokenRequestContext requestContext, CancellationToken cancellationToken) =>
            new("token", DateTimeOffset.UtcNow.AddHours(1));

        public override ValueTask<AccessToken> GetTokenAsync(TokenRequestContext requestContext, CancellationToken cancellationToken) =>
            ValueTask.FromResult(GetToken(requestContext, cancellationToken));
    }

    private sealed class DelegateHandler(Func<HttpRequestMessage, HttpResponseMessage> handler) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(handler(request));
    }

    private sealed class AsyncHandler(Func<HttpRequestMessage, Task<HttpResponseMessage>> handler) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            handler(request);
    }

    /// <summary>
    /// A handler that is handed the request's token, so a stub can wait on it.
    /// </summary>
    private sealed class CancellableAsyncHandler(
        Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> handler) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            handler(request, cancellationToken);
    }

    /// <summary>
    /// One Inbox message, immutable-1, served to both the delta sweep and the
    /// notified read, with its MIME body made fresh for each request.
    /// </summary>
    private static DelegateHandler MimeHandler(Func<HttpContent> mime) => new(request =>
    {
        var path = request.RequestUri!.AbsolutePath;
        if (path.EndsWith("/$value", StringComparison.Ordinal))
        {
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = mime() };
        }
        return path.EndsWith("/delta", StringComparison.Ordinal)
            ? Response(HttpStatusCode.OK,
                """{"value":[{"id":"immutable-1","parentFolderId":"inbox-folder","receivedDateTime":"2026-07-31T10:00:00Z"}],"@odata.deltaLink":"https://graph.microsoft.com/v1.0/users/mailbox-id/mailFolders/inbox-folder/messages/delta?$deltatoken=final"}""")
            : Response(HttpStatusCode.OK,
                """{"id":"immutable-1","parentFolderId":"inbox-folder","receivedDateTime":"2026-07-31T10:00:00Z"}""");
    });

    private static byte[] MimeOfLength(int length)
    {
        const string headers = "Subject: Bound\r\nMessage-Id: <bound@example.test>\r\n\r\n";
        return Encoding.ASCII.GetBytes(headers + new string('x', length - headers.Length));
    }

    /// <summary>
    /// A MIME body that can refuse to be buffered, so a streamed read is told apart
    /// from a buffered one, and can withhold its length, as a chunked response does.
    /// </summary>
    private sealed class TestMimeContent(byte[] body, bool declaresLength, bool buffers) : HttpContent
    {
        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) =>
            buffers
                ? stream.WriteAsync(body).AsTask()
                : throw new InvalidOperationException("The MIME body was buffered.");

        protected override Task<Stream> CreateContentReadStreamAsync() =>
            Task.FromResult<Stream>(new MemoryStream(body, writable: false));

        protected override bool TryComputeLength(out long length)
        {
            length = body.Length;
            return declaresLength;
        }
    }

    /// <summary>
    /// A MIME body Graph declares at a length and then fails to deliver: the
    /// connection drops before its first byte arrives.
    /// </summary>
    private sealed class FaultingMimeContent(long declaredLength) : HttpContent
    {
        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) =>
            throw new InvalidOperationException("The MIME body was buffered.");

        protected override Task<Stream> CreateContentReadStreamAsync() =>
            Task.FromResult<Stream>(new FaultingReadStream());

        protected override bool TryComputeLength(out long length)
        {
            length = declaredLength;
            return true;
        }

        private sealed class FaultingReadStream : Stream
        {
            public override bool CanRead => true;
            public override bool CanSeek => false;
            public override bool CanWrite => false;
            public override long Length => throw new NotSupportedException();
            public override long Position
            {
                get => throw new NotSupportedException();
                set => throw new NotSupportedException();
            }

            public override int Read(byte[] buffer, int offset, int count) => throw Fault();

            public override ValueTask<int> ReadAsync(
                Memory<byte> buffer,
                CancellationToken cancellationToken = default) =>
                ValueTask.FromException<int>(Fault());

            public override void Flush() => throw new NotSupportedException();
            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
            public override void SetLength(long value) => throw new NotSupportedException();
            public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

            private static HttpIOException Fault() =>
                new(HttpRequestError.ResponseEnded, "The response ended prematurely.");
        }
    }

    /// <summary>
    /// A quarantine store that reads the body to its end and then cannot write it.
    /// </summary>
    private sealed class WriteFaultQuarantineStore : IIntakeQuarantineArtifactStore
    {
        public List<long> BytesRead { get; } = [];

        public async Task<IntakeQuarantineArtifact> StoreStreamAsync(
            Stream content,
            long contentLength,
            CancellationToken cancellationToken)
        {
            using var counted = new MemoryStream();
            await content.CopyToAsync(counted, cancellationToken);
            BytesRead.Add(counted.Length);
            throw new IOException("The quarantine store could not write.");
        }

        public Task VerifyAsync(
            IntakeQuarantineArtifact artifact,
            CancellationToken cancellationToken) =>
            throw new InvalidOperationException("The source does not verify what it retained.");
    }

    /// <summary>
    /// The originals the Sent source keeps, by content hash; with
    /// <paramref name="fails"/> every store fails.
    /// </summary>
    private sealed class KeptOriginals(bool fails = false) : IIntakeArtifactStore
    {
        public System.Collections.Concurrent.ConcurrentDictionary<string, byte[]> Kept { get; } = new(StringComparer.Ordinal);

        public Task<string> StoreAsync(
            string contentHash,
            ReadOnlyMemory<byte> content,
            CancellationToken cancellationToken)
        {
            if (fails)
            {
                throw new IOException("The artifact store could not write.");
            }

            Kept[contentHash] = content.ToArray();
            return Task.FromResult($"sha256/{contentHash[..2]}/{contentHash}");
        }

        public Task<StagedArtifactInventoryItem> StageAsync(
            Guid stagedReceiptId, string contentHash, Stream content, long contentLength,
            DateTimeOffset firstSeenAtUtc, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("The Sent source does not stage.");

        public Task<ReadOnlyMemory<byte>?> ReadAsync(string storageKey, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("The Sent source does not read.");

        public Task<ReadOnlyMemory<byte>?> ReadByHashAsync(string contentHash, CancellationToken cancellationToken) =>
            Task.FromResult(Kept.TryGetValue(contentHash, out var content) ? (ReadOnlyMemory<byte>?)content : null);
    }

    /// <summary>
    /// The store a message within the mailbox bound must never reach.
    /// </summary>
    private sealed class NoQuarantineStore : IIntakeQuarantineArtifactStore
    {
        public Task<IntakeQuarantineArtifact> StoreStreamAsync(
            Stream content,
            long contentLength,
            CancellationToken cancellationToken) =>
            throw new InvalidOperationException("A message within the mailbox bound was quarantined.");

        public Task VerifyAsync(
            IntakeQuarantineArtifact artifact,
            CancellationToken cancellationToken) =>
            throw new InvalidOperationException("A message within the mailbox bound was quarantined.");
    }

    private sealed class MailboxEstate(IReadOnlyList<ApprovedIntakeMailbox> mailboxes)
        : IApprovedIntakeMailboxes
    {
        public Task<IReadOnlyList<ApprovedIntakeMailbox>> ListPollableAsync(
            CancellationToken cancellationToken) => Task.FromResult(mailboxes);
    }

    private static ApprovedIntakeMailbox Mailbox(string graphId, string address, string inboxFolderId) =>
        new(StableMailboxId(graphId), graphId, address, inboxFolderId, DateTimeOffset.MinValue);

    private static ApprovedInboxPollLease Lease(
        string graphId,
        string address,
        string inboxFolderId,
        string? cursor,
        string leaseToken) =>
        new(StableMailboxId(graphId), graphId, address, inboxFolderId, DateTimeOffset.MinValue, cursor, leaseToken);

    private static Guid StableMailboxId(string graphId) => graphId switch
    {
        "mailbox-two" => Guid.Parse("22222222-2222-2222-2222-222222222222"),
        "mailbox-zero" => Guid.Parse("00000000-0000-0000-0000-000000000010"),
        _ => Guid.Parse("11111111-1111-1111-1111-111111111111")
    };
}
