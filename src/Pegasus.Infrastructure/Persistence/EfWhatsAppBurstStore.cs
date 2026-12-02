using Microsoft.EntityFrameworkCore;
using Pegasus.Core.Intake;
using Pegasus.Core.WhatsApp;

namespace Pegasus.Infrastructure.Persistence;

/// <summary>
/// Finds the images a chat whose files Pegasus wants has sent together, once
/// they are quiet, and keeps on each message what its image was submitted
/// under. The submission itself is Core's.
/// </summary>
internal sealed class EfWhatsAppBurstStore(IDbContextFactory<PegasusDbContext> contextFactory) : IWhatsAppBurstStore
{
    /// <summary>How many unsubmitted images one pass reads; the oldest first.</summary>
    private const int CandidateLimit = 600;

    public async Task<IReadOnlyList<WhatsAppBurst>> ListSettledAsync(
        DateTimeOffset nowUtc,
        int maximumBursts,
        CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maximumBursts);
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        var configuration = await EfWorkflowConfigurationStore.ReadAsync(context, cancellationToken);
        var chats = EfWhatsAppStore.EligibleChats(context, configuration.WhatsAppAutoIngestLinkedChatImages);
        var cachedGiveUpBefore = nowUtc - WhatsAppBurstIntake.FileWait;
        var uncachedGiveUpBefore = nowUtc - WhatsAppBurstIntake.UncachedFileWait;
        var candidates = await (
                from message in context.Set<RetainedWhatsAppMessageEntity>()
                join chat in chats on message.ChatId equals chat.Id
                where !message.FromMe
                    && !message.IsCollisionEngineersSender
                    && message.RevokedAtUtc == null
                    && message.MediaBurstKey == null
                    && message.IntakeReceiptId == null
                    && (message.MimeType == "image/jpeg" || message.MimeType == "image/png")
                    && message.MessageType != "sticker"
                    // A file the office PC has cached is on its way and waits up to
                    // an hour from the message's time; one the PC does not have
                    // waits five minutes from when Pegasus retained the message, so
                    // catch-up batches still get five minutes before settling without it.
                    && (message.StagedBlobKey != null
                        || (message.IsMediaLocallyCachedOnHost && message.TimestampUtc > cachedGiveUpBefore)
                        || (!message.IsMediaLocallyCachedOnHost && message.RetainedAtUtc > uncachedGiveUpBefore))
                orderby message.TimestampUtc, message.Id
                select new Candidate(
                    message.Id,
                    message.ChatId,
                    chat.IsGroup,
                    message.AuthorJid,
                    message.ParentAlbumMessageKey,
                    message.TimestampUtc,
                    message.StagedBlobKey,
                    message.MimeType!,
                    message.FileName))
            .Take(CandidateLimit)
            .AsNoTracking()
            .ToListAsync(cancellationToken);

        // A read that stopped at its limit may have stopped inside a burst:
        // bursts that reach its end wait for the next pass.
        var readEnd = candidates.Count == CandidateLimit
            ? candidates[^1].TimestampUtc - WhatsAppBurstIntake.Gap
            : DateTimeOffset.MaxValue;
        var settled = new List<List<Candidate>>();
        foreach (var burst in Split(candidates))
        {
            var last = burst[^1].TimestampUtc;
            var quiet = last + WhatsAppBurstIntake.Quiet <= nowUtc;
            var waiting = burst.Any(item => item.StagedBlobKey is null);
            if (quiet && !waiting && last < readEnd)
            {
                settled.Add(burst);
            }
        }

        var chosen = settled
            .OrderBy(burst => burst[0].TimestampUtc)
            .ThenBy(burst => burst[0].MessageId)
            .Take(maximumBursts)
            .ToList();
        if (chosen.Count == 0)
        {
            return [];
        }

        var ids = chosen.SelectMany(burst => burst.Select(item => item.MessageId)).ToList();
        var links = (await context.Set<WhatsAppMessageCaseLinkEntity>()
                .AsNoTracking()
                .Where(link => ids.Contains(link.MessageId) && link.UnlinkedAtUtc == null)
                .Select(link => new { link.MessageId, link.CaseId })
                .ToListAsync(cancellationToken))
            .ToLookup(link => link.MessageId, link => link.CaseId);
        return
        [
            .. chosen.Select(burst => new WhatsAppBurst(
                burst[0].MessageId,
                burst[0].ChatId,
                [.. burst.Select(item => new WhatsAppBurstImage(
                    item.MessageId,
                    item.TimestampUtc,
                    item.StagedBlobKey!,
                    item.MimeType,
                    FileNameOf(item)))],
                burst.ToDictionary(
                    item => item.MessageId,
                    item => (IReadOnlyList<Guid>)[.. links[item.MessageId].Distinct()])))
        ];
    }

    public async Task MarkSubmittedAsync(
        IReadOnlyList<WhatsAppBurstMember> members,
        DateTimeOffset nowUtc,
        CancellationToken cancellationToken)
    {
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        foreach (var member in members)
        {
            var token = member.MemberToken;
            await context.Set<RetainedWhatsAppMessageEntity>()
                .Where(item => item.Id == member.MessageId && item.MediaBurstKey == null)
                .ExecuteUpdateAsync(
                    setters => setters
                        .SetProperty(item => item.MediaBurstKey, token)
                        .SetProperty(item => item.UpdatedAtUtc, nowUtc)
                        .SetProperty(item => item.Version, item => item.Version + 1),
                    cancellationToken);
        }
    }

    public async Task<int> LinkReceiptsAsync(int maximum, CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maximum);
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        var channel = EfIntakeReceiptStore.ToCode(IntakeSourceChannel.WhatsApp);
        var found = await (
                from message in context.Set<RetainedWhatsAppMessageEntity>()
                join receipt in context.IntakeReceipts on message.MediaBurstKey equals receipt.ExternalReceiptToken
                where message.MediaBurstKey != null
                    && message.IntakeReceiptId == null
                    && receipt.SourceChannel == channel
                orderby message.TimestampUtc
                select new { message.Id, ReceiptId = receipt.Id })
            .Take(maximum)
            .AsNoTracking()
            .ToListAsync(cancellationToken);
        var set = 0;
        foreach (var item in found)
        {
            var receiptId = item.ReceiptId;
            set += await context.Set<RetainedWhatsAppMessageEntity>()
                .Where(message => message.Id == item.Id && message.IntakeReceiptId == null)
                .ExecuteUpdateAsync(
                    setters => setters.SetProperty(message => message.IntakeReceiptId, receiptId),
                    cancellationToken);
        }

        return set;
    }

    /// <summary>
    /// Unsubmitted images in time order, cut into bursts: one sender's images
    /// in one chat with no gap longer than <see cref="WhatsAppBurstIntake.Gap"/>,
    /// or of one album, at most
    /// <see cref="IntakeEnvelopeLimits.MaximumBatchFileCount"/> to a burst. A
    /// group's image with no author starts its own burst: anyone may have sent it.
    /// </summary>
    private static List<List<Candidate>> Split(List<Candidate> images)
    {
        var bursts = new List<List<Candidate>>();
        var open = new Dictionary<(Guid ChatId, string Sender), List<Candidate>>();
        foreach (var image in images)
        {
            var sender = image.IsGroup && image.AuthorJid is null
                ? "message:" + image.MessageId.ToString("N")
                : "author:" + image.AuthorJid;
            var joins = open.TryGetValue((image.ChatId, sender), out var current)
                && current.Count < IntakeEnvelopeLimits.MaximumBatchFileCount
                && (image.TimestampUtc - current[^1].TimestampUtc <= WhatsAppBurstIntake.Gap
                    || (image.AlbumKey is not null && image.AlbumKey == current[^1].AlbumKey));
            if (joins)
            {
                current!.Add(image);
            }
            else
            {
                var started = new List<Candidate> { image };
                open[(image.ChatId, sender)] = started;
                bursts.Add(started);
            }
        }

        return bursts;
    }

    private static string FileNameOf(Candidate item)
    {
        if (WhatsAppFileNames.Usable(item.FileName) is { } given)
        {
            return given;
        }

        var extension = string.Equals(item.MimeType, "image/png", StringComparison.Ordinal) ? ".png" : ".jpg";
        return string.Create(
            System.Globalization.CultureInfo.InvariantCulture,
            $"whatsapp-{item.TimestampUtc.UtcDateTime:yyyyMMdd-HHmmss}-{item.MessageId.ToString("N")[..8]}{extension}");
    }

    private sealed record Candidate(
        Guid MessageId,
        Guid ChatId,
        bool IsGroup,
        string? AuthorJid,
        string? AlbumKey,
        DateTimeOffset TimestampUtc,
        string? StagedBlobKey,
        string MimeType,
        string? FileName);
}
