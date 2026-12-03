using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Azure.Core;
using Pegasus.Core.Identity;

namespace Pegasus.Infrastructure.Email;

public sealed class GraphMailboxChangeSubscriptions(
    TokenCredential credential,
    GraphApprovedMailboxOptions options,
    HttpClient httpClient)
{
    public async Task<ApprovedMailboxSubscription> MaintainAsync(
        ApprovedMailboxSubscriptionMaintenanceCandidate candidate,
        Uri callbackUri,
        string clientState,
        DateTimeOffset nowUtc,
        CancellationToken cancellationToken)
    {
        var expiry = nowUtc.AddDays(6);
        var resource = Resource(candidate.GraphMailboxId);
        var current = candidate.Subscription;
        var canRenew = current is not null
            && current.LifecycleState != ApprovedMailboxSubscriptionLifecycleState.Removed
            && current.ExpiresAtUtc > nowUtc
            && current.Generation == candidate.Generation
            && string.Equals(current.Resource, resource, StringComparison.Ordinal);
        using var request = canRenew
            ? new HttpRequestMessage(
                HttpMethod.Patch,
                new Uri(options.BaseUri, $"subscriptions/{Uri.EscapeDataString(current!.SubscriptionId)}"))
            : new HttpRequestMessage(HttpMethod.Post, new Uri(options.BaseUri, "subscriptions"));
        if (!canRenew)
        {
            // A new subscription notifies with immutable ids, as every Graph read
            // here asks for. A renewal cannot change that: a subscription keeps the
            // id form it was created with.
            request.Headers.TryAddWithoutValidation("Prefer", "IdType=\"ImmutableId\"");
        }

        request.Content = JsonContent.Create(!canRenew
            ? new
            {
                changeType = "created",
                notificationUrl = callbackUri.AbsoluteUri,
                lifecycleNotificationUrl = callbackUri.AbsoluteUri,
                resource,
                expirationDateTime = expiry,
                clientState,
                includeResourceData = false
            }
            : (object)new { expirationDateTime = expiry });
        var token = await credential.GetTokenAsync(GraphToken.Context, cancellationToken);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token.Token);
        var replaced = !canRenew
            && current is not null
            && current.ExpiresAtUtc > nowUtc
            && !string.Equals(current.Resource, resource, StringComparison.Ordinal)
                ? current
                : null;
        using var response = await httpClient.SendAsync(request, cancellationToken);
        response.EnsureSuccessStatusCode();
        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        using var document = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken);
        var root = document.RootElement;
        var subscriptionId = root.TryGetProperty("id", out var idValue)
            ? idValue.GetString()
            : current?.SubscriptionId;
        var actualExpiry = root.TryGetProperty("expirationDateTime", out var expiryValue)
            && expiryValue.TryGetDateTimeOffset(out var parsedExpiry)
                ? parsedExpiry
                : expiry;
        if (string.IsNullOrWhiteSpace(subscriptionId))
        {
            throw new InvalidDataException("Microsoft Graph returned no subscription identifier.");
        }

        if (replaced is not null)
        {
            await DeleteReplacedAsync(replaced.SubscriptionId, token.Token, cancellationToken);
        }

        return new(
            candidate.ApprovedMailboxId,
            subscriptionId,
            resource,
            actualExpiry,
            ApprovedMailboxSubscriptionLifecycleState.Active,
            nowUtc,
            null,
            candidate.Generation);
    }

    /// <summary>Every message of the mailbox, in whichever folder: received and sent.</summary>
    public static string Resource(string mailboxId) =>
        $"users/{Uri.EscapeDataString(mailboxId)}/messages";

    /// <summary>
    /// Ends a subscription over other messages than the one that replaced it. One
    /// that cannot be ended lapses at its own expiry, and its notifications are
    /// refused meanwhile, so nothing here fails the replacement.
    /// </summary>
    private async Task DeleteReplacedAsync(
        string subscriptionId,
        string accessToken,
        CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(
            HttpMethod.Delete,
            new Uri(options.BaseUri, $"subscriptions/{Uri.EscapeDataString(subscriptionId)}"));
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        try
        {
            using var response = await httpClient.SendAsync(request, cancellationToken);
        }
        catch (HttpRequestException)
        {
        }
        catch (TaskCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
        }
    }
}
