using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Pegasus.Core.WhatsApp;
using Pegasus.Infrastructure.Persistence;

namespace Pegasus.IntegrationTests;

/// <summary>
/// The office PC reader's surface through the composed Web host: absent
/// until a token is configured, bearer-only with a security event on every
/// refusal, idempotent on replay, and strict about the files it keeps.
/// </summary>
[Trait("Category", "SqlServer")]
public sealed class WhatsAppBridgeWebTests
{
    private const string Token = "whatsapp-test-token-0123456789";
    private const string GroupJid = "120363043077428456@g.us";
    private const string OtherJid = "447700900002@s.whatsapp.net";
    private const string State = "/api/whatsapp/state";
    private const string Ingest = "/api/whatsapp/ingest";
    private const string Heartbeat = "/api/whatsapp/heartbeat";
    private static readonly DateTimeOffset At = IntakeWebApplicationFactory.FixedUtcNow;

    private static WebApplicationFactory<Program> WithBridge(IntakeWebApplicationFactory factory) =>
        factory.WithWebHostBuilder(builder => builder.UseSetting("WhatsApp:BridgeToken", Token));

    /// <summary>
    /// With no token configured every path under the surface is a 404
    /// problem document for an anonymous caller too, never the sign-in
    /// redirect the staff fallback policy gives a path nothing took.
    /// </summary>
    [Fact]
    public async Task WithNoTokenConfiguredEveryEndpointIsA404Problem()
    {
        using var factory = new IntakeWebApplicationFactory(useIntegrationTestAuthentication: true);
        using var client = AnonymousClient(factory);

        using (var state = await client.GetAsync(State))
        {
            await AssertProblemAsync(state, HttpStatusCode.NotFound);
        }
        using (var ingest = await client.PostAsync(Ingest, Json(new { batchId = Guid.NewGuid() })))
        {
            await AssertProblemAsync(ingest, HttpStatusCode.NotFound);
        }
        using (var media = await client.PutAsync("/api/whatsapp/media/anything", new StringContent("x")))
        {
            await AssertProblemAsync(media, HttpStatusCode.NotFound);
        }
        using (var heartbeat = await client.PostAsync(Heartbeat, Json(new { })))
        {
            await AssertProblemAsync(heartbeat, HttpStatusCode.NotFound);
        }
    }

    [Fact]
    public async Task AMissingOrWrongTokenIs401WithASecurityEventAndNeverASignInRedirect()
    {
        using var factory = new IntakeWebApplicationFactory(useIntegrationTestAuthentication: true);
        using var api = WithBridge(factory);
        using var client = AnonymousClient(api);

        using (var missing = await client.GetAsync(State))
        {
            await AssertProblemAsync(missing, HttpStatusCode.Unauthorized);
            Assert.Contains("pegasus-whatsapp-bridge", missing.Headers.WwwAuthenticate.ToString(), StringComparison.Ordinal);
        }
        using (var wrong = await SendAsync(client, HttpMethod.Get, State, Token + "x"))
        {
            await AssertProblemAsync(wrong, HttpStatusCode.Unauthorized);
            Assert.DoesNotContain(Token, await wrong.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        }
        using (var shorter = await SendAsync(client, HttpMethod.Get, State, Token[..^1]))
        {
            await AssertProblemAsync(shorter, HttpStatusCode.Unauthorized);
        }

        var database = await factory.DatabaseAsync;
        Assert.Equal(1, await database.ScalarAsync<int>(
            "SELECT COUNT(*) FROM SecurityEvents WHERE ReasonCode = N'whatsapp_bridge_token_missing' AND Outcome = N'Denied'"));
        Assert.Equal(2, await database.ScalarAsync<int>(
            "SELECT COUNT(*) FROM SecurityEvents WHERE ReasonCode = N'whatsapp_bridge_token_rejected' AND Outcome = N'Denied'"));
        Assert.Equal(0, await database.ScalarAsync<int>(
            $"SELECT COUNT(*) FROM SecurityEvents WHERE SubjectId LIKE N'%{Token}%' OR ReasonCode LIKE N'%{Token}%'"));
    }

    [Fact]
    public async Task ARoutePastTheSurfaceIs404AndAMethodItDoesNotTakeIs405()
    {
        using var factory = new IntakeWebApplicationFactory(useIntegrationTestAuthentication: true);
        using var api = WithBridge(factory);
        using var client = AnonymousClient(api);

        using (var unknown = await SendAsync(client, HttpMethod.Get, "/api/whatsapp/other", Token))
        {
            await AssertProblemAsync(unknown, HttpStatusCode.NotFound);
        }
        using (var wrongMethod = await client.PostAsync(State, Json(new { })))
        {
            await AssertProblemAsync(wrongMethod, HttpStatusCode.MethodNotAllowed);
            Assert.Contains("GET", wrongMethod.Content.Headers.Allow);
        }
    }

    [Fact]
    public async Task ABatchStoresOnceAndTheSameBatchSentAgainAddsNothing()
    {
        using var factory = new IntakeWebApplicationFactory(useIntegrationTestAuthentication: true);
        using var api = WithBridge(factory);
        using var client = AnonymousClient(api);
        var database = await factory.DatabaseAsync;
        var batchId = Guid.NewGuid();

        using (var first = await PostAsync(client, Ingest, TextBatch(batchId)))
        {
            Assert.Equal(HttpStatusCode.OK, first.StatusCode);
            var answer = await ReadJsonAsync(first);
            Assert.Equal(2, answer.GetProperty("acceptedMessages").GetInt32());
            Assert.Equal(0, answer.GetProperty("updatedMessages").GetInt32());
            Assert.Equal(14, answer.GetProperty("retentionDays").GetInt32());
            Assert.Empty(answer.GetProperty("mediaEligibleChatJids").EnumerateArray());
            Assert.Empty(answer.GetProperty("requestedMedia").EnumerateArray());
        }

        using (var replay = await PostAsync(client, Ingest, TextBatch(batchId)))
        {
            Assert.Equal(HttpStatusCode.OK, replay.StatusCode);
            var answer = await ReadJsonAsync(replay);
            Assert.Equal(0, answer.GetProperty("acceptedMessages").GetInt32());
            Assert.Equal(0, answer.GetProperty("updatedMessages").GetInt32());
        }

        Assert.Equal(2, await database.ScalarAsync<int>("SELECT COUNT(*) FROM RetainedWhatsAppMessages"));
        Assert.Equal(1, await database.ScalarAsync<int>("SELECT COUNT(*) FROM WhatsAppChats"));
        Assert.Equal(2, await database.ScalarAsync<int>("SELECT COUNT(*) FROM WhatsAppGroupParticipants"));
        Assert.Equal(1, await database.ScalarAsync<int>("SELECT COUNT(*) FROM WhatsAppMessageReceipts"));
        Assert.Equal(1, await database.ScalarAsync<int>("SELECT COUNT(*) FROM WhatsAppBridgeStates"));
        Assert.Equal(1, await database.ScalarAsync<int>(
            "SELECT COUNT(*) FROM WhatsAppBridgeStates WHERE HostMachineName = N'OFFICE-PC' AND LastSuccessfulBatchUtc IS NOT NULL"));
        Assert.Equal(1, await database.ScalarAsync<int>(
            "SELECT COUNT(*) FROM RetainedWhatsAppMessages WHERE FromMe = 1 AND IsCollisionEngineersSender = 1"));
    }

    [Fact]
    public async Task ABatchTheSurfaceCannotReadIs400AndAHeartbeatRecordsTheReader()
    {
        using var factory = new IntakeWebApplicationFactory(useIntegrationTestAuthentication: true);
        using var api = WithBridge(factory);
        using var client = AnonymousClient(api);
        var database = await factory.DatabaseAsync;

        using (var noId = await PostAsync(client, Ingest, TextBatch(Guid.Empty)))
        {
            await AssertProblemAsync(noId, HttpStatusCode.BadRequest);
        }
        using (var noHealth = await PostAsync(client, Ingest, new { batchId = Guid.NewGuid() }))
        {
            await AssertProblemAsync(noHealth, HttpStatusCode.BadRequest);
        }
        Assert.Equal(0, await database.ScalarAsync<int>("SELECT COUNT(*) FROM WhatsAppBridgeStates"));

        using (var beat = await PostAsync(client, Heartbeat, Health()))
        {
            Assert.Equal(HttpStatusCode.OK, beat.StatusCode);
            Assert.Equal(14, (await ReadJsonAsync(beat)).GetProperty("retentionDays").GetInt32());
        }
        Assert.Equal(1, await database.ScalarAsync<int>(
            "SELECT COUNT(*) FROM WhatsAppBridgeStates WHERE LastHeartbeatUtc IS NOT NULL AND LastSuccessfulBatchUtc IS NULL"));
    }

    [Fact]
    public async Task AFileIsKeptOnlyForAWantedChatAndOnlyWhenItsContentMatchesItsHash()
    {
        using var factory = new IntakeWebApplicationFactory(useIntegrationTestAuthentication: true);
        using var api = WithBridge(factory);
        using var client = AnonymousClient(api);
        var database = await factory.DatabaseAsync;
        var content = Encoding.UTF8.GetBytes("not really a picture, but the bytes are the bytes");
        var digest = SHA256.HashData(content);
        var hash = Convert.ToBase64String(digest);
        var hex = Convert.ToHexString(digest);

        using (var ingested = await PostAsync(client, Ingest, ImageBatch(hash)))
        {
            Assert.Equal(HttpStatusCode.OK, ingested.StatusCode);
        }

        // No confirmed contact link yet: the chat's files are not wanted.
        using (var unwanted = await PutMediaAsync(client, "img-wanted", content, "image/jpeg", hash))
        {
            await AssertProblemAsync(unwanted, HttpStatusCode.UnprocessableEntity);
        }

        await ConfirmLinkAsync(database, GroupJid);
        using (var state = await SendAsync(client, HttpMethod.Get, State, Token))
        {
            var chats = (await ReadJsonAsync(state)).GetProperty("mediaEligibleChatJids")
                .EnumerateArray().Select(item => item.GetString()).ToList();
            Assert.Equal(GroupJid, Assert.Single(chats));
        }

        using (var wrongHash = await PutMediaAsync(client, "img-wanted", content, "image/jpeg", Convert.ToBase64String(SHA256.HashData("another file"u8))))
        {
            await AssertProblemAsync(wrongHash, HttpStatusCode.UnprocessableEntity);
        }
        using (var wrongHex = await PutMediaAsync(client, "img-wanted", content, "image/jpeg", hash, new string('A', 64)))
        {
            await AssertProblemAsync(wrongHex, HttpStatusCode.UnprocessableEntity);
        }
        using (var notAPicture = await PutMediaAsync(client, "img-wanted", content, "text/plain", hash))
        {
            await AssertProblemAsync(notAPicture, HttpStatusCode.UnsupportedMediaType);
        }
        using (var unknown = await PutMediaAsync(client, "no-such-message", content, "image/jpeg", hash))
        {
            await AssertProblemAsync(unknown, HttpStatusCode.NotFound);
        }

        for (var attempt = 0; attempt < 2; attempt++)
        {
            using var stored = await PutMediaAsync(client, "img-wanted", content, "image/jpeg", hash, hex.ToLowerInvariant());
            Assert.Equal(HttpStatusCode.OK, stored.StatusCode);
            Assert.Equal("whatsapp-staging/" + hex, (await ReadJsonAsync(stored)).GetProperty("storageKey").GetString());
        }

        Assert.Equal(1, await database.ScalarAsync<int>(
            $"SELECT COUNT(*) FROM RetainedWhatsAppMessages WHERE ProviderMessageId = N'img-wanted' AND StagedBlobKey = N'whatsapp-staging/{hex}' AND StagedBlobSha256 = N'{hex}'"));
        await using var scope = api.Services.CreateAsyncScope();
        var kept = await scope.ServiceProvider.GetRequiredService<IWhatsAppMediaStaging>()
            .ReadAsync("whatsapp-staging/" + hex, CancellationToken.None);
        Assert.NotNull(kept);
        Assert.Equal(content, kept.Value.ToArray());
    }

    [Fact]
    public async Task ARefusedRateIsA429ProblemWithRetryAfterAndASecurityEvent()
    {
        const int permitted = Pegasus.Web.WhatsApp.WhatsAppApi.RequestsPerCallerPerMinute;
        using var factory = new IntakeWebApplicationFactory(useIntegrationTestAuthentication: true);
        using var api = WithBridge(factory);
        using var client = AnonymousClient(api);

        for (var attempt = 0; attempt < permitted; attempt++)
        {
            using var admitted = await SendAsync(client, HttpMethod.Get, State, Token);
            Assert.Equal(HttpStatusCode.OK, admitted.StatusCode);
        }

        using var limited = await SendAsync(client, HttpMethod.Get, State, Token);
        await AssertProblemAsync(limited, HttpStatusCode.TooManyRequests);
        Assert.Equal(TimeSpan.FromSeconds(60), limited.Headers.RetryAfter?.Delta);
        Assert.Equal(1, await (await factory.DatabaseAsync).ScalarAsync<int>(
            "SELECT COUNT(*) FROM SecurityEvents WHERE ReasonCode = N'whatsapp_bridge_rate_limited' AND Outcome = N'Denied'"));
    }

    private static object Health() => new
    {
        hostMachineName = "OFFICE-PC",
        whatsAppProcessRunning = true,
        manifestFileNumber = 41,
        liveSstableCount = 3,
        loadedKeyCount = 12,
        decryptionFailureCount = 0,
        protobufFailureCount = 0,
        undecodedRecordCount = 0,
        storeResetDetected = false
    };

    private static object TextBatch(Guid batchId) => new
    {
        batchId,
        isBootstrapChunk = true,
        sentAtUtc = At,
        health = Health(),
        chats = new[]
        {
            new { chatJid = GroupJid, displayName = "Garage group", isGroup = true, unreadCount = 2 }
        },
        participants = new[]
        {
            new
            {
                groupChatJid = GroupJid,
                replaceRoster = true,
                members = new[]
                {
                    new { participantJid = OtherJid, displayName = "Member", isAdmin = true },
                    new { participantJid = "447700900003@s.whatsapp.net", displayName = "Other member", isAdmin = false }
                }
            }
        },
        messages = new[]
        {
            new
            {
                providerMessageId = "txt-1", chatJid = GroupJid, fromMe = true, timestampUtc = At.AddMinutes(-5),
                messageType = "chat", body = "Please send the photos", aMemberOfALaterReader = "ignored"
            },
            new
            {
                providerMessageId = "txt-2", chatJid = GroupJid, fromMe = false, timestampUtc = At.AddMinutes(-4),
                messageType = "chat", body = "Will do", aMemberOfALaterReader = "ignored"
            }
        },
        receipts = new[]
        {
            new { providerMessageId = "txt-1", receiverJid = OtherJid, deliveredAtUtc = (DateTimeOffset?)At.AddMinutes(-4) }
        }
    };

    private static object ImageBatch(string fileHash) => new
    {
        batchId = Guid.NewGuid(),
        sentAtUtc = At,
        health = Health(),
        chats = new[] { new { chatJid = GroupJid, displayName = "Garage group", isGroup = true } },
        messages = new[]
        {
            new
            {
                providerMessageId = "img-wanted", chatJid = GroupJid, fromMe = false, timestampUtc = At.AddMinutes(-3),
                messageType = "image", mimeType = "image/jpeg", fileHash, isMediaLocallyCached = true
            }
        }
    };

    private static async Task ConfirmLinkAsync(LocalDbTestDatabase database, string chatJid)
    {
        await using var context = await database.CreateContextAsync();
        var chatId = await context.Set<WhatsAppChatEntity>()
            .Where(chat => chat.ChatJid == chatJid)
            .Select(chat => chat.Id)
            .SingleAsync();
        var organizationId = Guid.NewGuid();
        context.Add(new OrganizationEntity { Role = "repairer", Id = organizationId, Name = "WhatsApp bridge test", Version = 0 });
        context.Add(new WhatsAppChatContactLinkEntity
        {
            Id = Guid.NewGuid(),
            ChatId = chatId,
            OrganizationId = organizationId,
            State = "Confirmed",
            EvidenceKind = "test",
            CreatedAtUtc = At,
            OperationKey = "bridge-test"
        });
        await context.SaveChangesAsync();
    }

    private static async Task<HttpResponseMessage> PutMediaAsync(
        HttpClient client,
        string providerMessageId,
        byte[] content,
        string contentType,
        string fileHash,
        string? contentSha256 = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Put, "/api/whatsapp/media/" + Uri.EscapeDataString(providerMessageId));
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", Token);
        request.Headers.Add("X-WhatsApp-FileHash", fileHash);
        if (contentSha256 is not null)
        {
            request.Headers.Add("X-Content-Sha256", contentSha256);
        }

        request.Content = new ByteArrayContent(content);
        request.Content.Headers.ContentType = new MediaTypeHeaderValue(contentType);
        return await client.SendAsync(request);
    }

    private static async Task<HttpResponseMessage> PostAsync(HttpClient client, string path, object body)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, path);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", Token);
        request.Content = Json(body);
        return await client.SendAsync(request);
    }

    private static async Task<HttpResponseMessage> SendAsync(
        HttpClient client,
        HttpMethod method,
        string path,
        string token)
    {
        using var request = new HttpRequestMessage(method, path);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return await client.SendAsync(request);
    }

    private static StringContent Json(object body) =>
        new(JsonSerializer.Serialize(body, JsonSerializerOptions.Web), Encoding.UTF8, "application/json");

    private static async Task<JsonElement> ReadJsonAsync(HttpResponseMessage response)
    {
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return document.RootElement.Clone();
    }

    /// <summary>A client the integration-test scheme leaves anonymous, so a path the staff fallback policy meets is challenged as it is in production.</summary>
    private static HttpClient AnonymousClient(WebApplicationFactory<Program> factory)
    {
        var client = IntakeWebDriver.CreateClient(factory);
        client.DefaultRequestHeaders.Add("X-Test-Anonymous", "true");
        return client;
    }

    /// <summary>The surface's problem document, and never a redirect.</summary>
    private static async Task AssertProblemAsync(HttpResponseMessage response, HttpStatusCode status)
    {
        Assert.Equal(status, response.StatusCode);
        Assert.Null(response.Headers.Location);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
        Assert.Equal((int)status, (await ReadJsonAsync(response)).GetProperty("status").GetInt32());
    }
}
