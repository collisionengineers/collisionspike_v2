using Pegasus.Core.Intake;

namespace Pegasus.Core.WhatsApp;

/// <summary>One image of a burst whose file Pegasus holds.</summary>
public sealed record WhatsAppBurstImage(
    Guid MessageId,
    DateTimeOffset TimestampUtc,
    string StagedBlobKey,
    string MimeType,
    string FileName);

/// <summary>
/// Images one sender sent together in a chat whose files Pegasus wants, quiet
/// long enough to be filed as one. <paramref name="LinkedCaseIds"/> are the
/// Cases its messages stand linked to.
/// </summary>
public sealed record WhatsAppBurst(
    Guid FirstMessageId,
    Guid ChatId,
    IReadOnlyList<WhatsAppBurstImage> Images,
    IReadOnlyList<Guid> LinkedCaseIds);

/// <summary>A message and the receipt token its image was submitted under.</summary>
public sealed record WhatsAppBurstMember(Guid MessageId, string MemberToken);

public interface IWhatsAppBurstStore
{
    /// <summary>
    /// Up to <paramref name="maximumBursts"/> bursts, oldest first, that are
    /// quiet and whose files have all arrived (or have waited long enough),
    /// from chats whose files Pegasus wants, with no message of them submitted
    /// before.
    /// </summary>
    Task<IReadOnlyList<WhatsAppBurst>> ListSettledAsync(
        DateTimeOffset nowUtc,
        int maximumBursts,
        CancellationToken cancellationToken);

    /// <summary>
    /// Keeps on each message the token its image was submitted under, so the
    /// burst is not submitted again.
    /// </summary>
    Task MarkSubmittedAsync(
        IReadOnlyList<WhatsAppBurstMember> members,
        DateTimeOffset nowUtc,
        CancellationToken cancellationToken);

    /// <summary>
    /// Keeps on each submitted message the intake receipt its token names
    /// once that receipt exists; returns how many it set.
    /// </summary>
    Task<int> LinkReceiptsAsync(int maximum, CancellationToken cancellationToken);
}

/// <param name="Bursts">Bursts submitted this pass.</param>
/// <param name="Images">Images in them.</param>
/// <param name="Receipts">Messages whose receipt was found this pass.</param>
public sealed record WhatsAppBurstSummary(int Bursts, int Images, int Receipts);

/// <summary>
/// Images sent together in a chat whose files Pegasus wants are filed as one
/// intake submission once the burst is quiet. A burst whose messages stand
/// linked to one Case files there; any other is identified by what its
/// photographs read, as a photo link's batch is: one registration registers
/// Vehicle images (which pair with the one Case that carries it), none or
/// conflicting readings become one Unidentified item. Nothing here creates a
/// Case.
/// </summary>
public sealed class SettleWhatsAppMediaBursts(
    IWhatsAppBurstStore store,
    IWhatsAppMediaStaging staging,
    IGroupedIntakeSubmission submission,
    TimeProvider timeProvider)
{
    public async Task<WhatsAppBurstSummary> ExecuteAsync(int maximumBursts, CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maximumBursts);
        var now = timeProvider.GetUtcNow();
        var settled = await store.ListSettledAsync(now, maximumBursts, cancellationToken);
        var bursts = 0;
        var images = 0;
        foreach (var burst in settled)
        {
            int submitted;
            try
            {
                submitted = await SubmitAsync(burst, now, cancellationToken);
            }
            catch (Exception exception) when (exception is InvalidDataException or IntakeSourceIdentityConflictException)
            {
                // A burst whose earlier submission no longer matches what it
                // holds is left for staff; it does not stop the others.
                continue;
            }

            if (submitted > 0)
            {
                bursts++;
                images += submitted;
            }
        }

        var receipts = await store.LinkReceiptsAsync(maximumBursts * IntakeEnvelopeLimits.MaximumBatchFileCount, cancellationToken);
        return new(bursts, images, receipts);
    }

    private async Task<int> SubmitAsync(WhatsAppBurst burst, DateTimeOffset now, CancellationToken cancellationToken)
    {
        // The files are read now; one that cannot be read, or that would take
        // the submission past its size, is left out and filed with the next.
        var files = new List<(WhatsAppBurstImage Image, byte[] Content)>();
        long total = 0;
        foreach (var image in burst.Images.OrderBy(item => item.TimestampUtc).ThenBy(item => item.MessageId))
        {
            if (files.Count == IntakeEnvelopeLimits.MaximumBatchFileCount)
            {
                break;
            }

            var content = await staging.ReadAsync(image.StagedBlobKey, cancellationToken);
            if (content is not { Length: > 0 } read
                || total + read.Length > IntakeEnvelopeLimits.MaximumBatchContentLength - IntakeEnvelopeLimits.MultipartOverhead)
            {
                continue;
            }

            total += read.Length;
            files.Add((image, read.ToArray()));
        }

        if (files.Count == 0)
        {
            return 0;
        }

        // The group is named by the first image that goes, so a retry of a pass
        // that stopped part-way submits the same group and the same members.
        var first = files[0].Image.MessageId;
        var declaredCase = WhatsAppBurstIntake.DeclaredCase(burst.LinkedCaseIds);
        await submission.ExecuteStreamedAsync(
            new(
                WhatsAppBurstIntake.GroupToken(first),
                IntakeActorIdentity.WhatsAppBurst,
                files[0].Image.TimestampUtc,
                [.. files.Select((file, ordinal) => new StreamedGroupedIntakeFile(
                    ordinal,
                    new(
                        file.Image.FileName,
                        file.Image.MimeType,
                        file.Content.Length,
                        _ => ValueTask.FromResult<Stream>(new MemoryStream(file.Content, writable: false)),
                        file.Image.TimestampUtc,
                        IntakeActorIdentity.WhatsAppBurst,
                        new(IntakeSourceChannel.WhatsApp, WhatsAppBurstIntake.MemberToken(first, ordinal)))))],
                IntakeSourceChannel.WhatsApp,
                null,
                declaredCase),
            cancellationToken);
        await store.MarkSubmittedAsync(
            [.. files.Select((file, ordinal) => new WhatsAppBurstMember(
                file.Image.MessageId, WhatsAppBurstIntake.MemberToken(first, ordinal)))],
            now,
            cancellationToken);
        return files.Count;
    }
}
