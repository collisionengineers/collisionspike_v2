using MimeKit;
using Pegasus.Core.Intake;

namespace Pegasus.Infrastructure.Intake;

/// <summary>
/// The decoded display view of one message.
/// </summary>
/// <remarks>
/// The members are the facts in the shape the retained-mail read model stores:
/// the subject and inert body text, one sender split into address and display
/// name, recipients and reply-to targets as addresses rather than a rendered
/// string, attachments with their decoded length, and the message and thread
/// identities. <see cref="HasHtmlBody"/> says whether the message whose text
/// <see cref="Body"/> carries has an HTML part, so it can be shown as sent.
/// </remarks>
public sealed record LocalEmailDisplay(
    string Subject,
    string Body,
    IReadOnlyList<string> ReplyToAddresses,
    string? SenderAddress = null,
    string? SenderDisplayName = null,
    IReadOnlyList<string>? ToAddresses = null,
    IReadOnlyList<string>? CcAddresses = null,
    IReadOnlyList<RetainedMailboxAttachment>? Attachments = null,
    string? MessageIdentity = null,
    string? ThreadIdentity = null,
    IReadOnlyList<string>? InReplyToIdentities = null,
    bool HasHtmlBody = false);

/// <summary>
/// Reads only decoded message display data. It never renders HTML or resolves resources.
/// </summary>
public static partial class LocalEmailDisplayReader
{
    public static async Task<LocalEmailDisplay> ReadAsync(
        Stream source,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(source);
        return Read(await MimeMessage.LoadAsync(source, cancellationToken));
    }

    /// <summary>
    /// The display view of a message the caller has already parsed.
    /// <paramref name="decodedLengths"/> carries attachment lengths the caller
    /// has already measured by decoding the same parts; any part not in it is
    /// measured here.
    /// </summary>
    public static LocalEmailDisplay Read(
        MimeMessage message,
        IReadOnlyDictionary<MimeEntity, long>? decodedLengths = null)
    {
        ArgumentNullException.ThrowIfNull(message);
        var body = BodyText(message);
        var textSource = message;
        var (shown, isAttachedOriginal) = ShownMessage(message);
        if (isAttachedOriginal)
        {
            var originalBody = BodyText(shown);
            if (!string.IsNullOrWhiteSpace(originalBody))
            {
                body = originalBody;
                textSource = shown;
            }
        }

        body = StaffForwardBodyCleaner.Clean(body ?? string.Empty, isAttachedOriginal);

        var sender = message.From.Mailboxes.FirstOrDefault();
        var hasReplyToHeader = message.Headers.Contains(HeaderId.ReplyTo);
        var replyToAddresses = Addresses(hasReplyToHeader ? message.ReplyTo : message.From);
        var attachments = Attachments(message, decodedLengths);
        return new LocalEmailDisplay(
            message.Subject ?? string.Empty,
            body ?? string.Empty,
            replyToAddresses,
            sender?.Address,
            string.IsNullOrWhiteSpace(sender?.Name) ? null : sender!.Name,
            Addresses(message.To),
            Addresses(message.Cc),
            attachments,
            NullIfBlank(message.MessageId),
            // The conversation this message belongs to, as the MIME can express it:
            // the root of its References chain, or itself where it starts one.
            NullIfBlank(message.References.FirstOrDefault()) ?? NullIfBlank(message.MessageId),
            ReplyIdentities(message),
            !string.IsNullOrWhiteSpace(textSource.HtmlBody));
    }

    /// <summary>
    /// The message a reader is shown. A staff forward that carries the
    /// provider's original as an attached message/rfc822 part shows that
    /// original rather than the forwarder's wrapper, which is often only a
    /// blank line and the Collision Engineers signature. Only a subject that
    /// marks the message as a forward makes the attached message the one
    /// shown, so an e-mail that merely attaches a prior .eml as evidence keeps
    /// its own top-level message.
    /// </summary>
    internal static (MimeMessage Message, bool IsAttachedOriginal) ShownMessage(MimeMessage message)
    {
        ArgumentNullException.ThrowIfNull(message);
        var attachedOriginal = FindAttachedOriginal(message);
        return attachedOriginal is not null && IsForwardSubject(message.Subject)
            ? (attachedOriginal, true)
            : (message, false);
    }

    /// <summary>The message's text, or the inert text of its HTML when it has no text part.</summary>
    private static string? BodyText(MimeMessage message)
    {
        var text = message.TextBody;
        if (string.IsNullOrWhiteSpace(text) && !string.IsNullOrWhiteSpace(message.HtmlBody))
        {
            text = HtmlMailText.ToText(message.HtmlBody);
        }

        return text;
    }

    /// <summary>
    /// The exact messages this one answers, from its In-Reply-To and References
    /// headers, in the one comparison representation storage uses. The first
    /// is the message it answers directly, which for a forward is the message
    /// forwarded: In-Reply-To, or the last of References where a
    /// client sent none. The rest of the thread follows. A header
    /// value outside the identity bound is dropped rather than poisoning the
    /// whole message, and the list is capped because it becomes a query bound.
    /// </summary>
    private static string[] ReplyIdentities(MimeMessage message)
    {
        var identities = new List<string>();
        var answered = string.IsNullOrWhiteSpace(message.InReplyTo)
            ? message.References.LastOrDefault()
            : message.InReplyTo;
        foreach (var value in message.References.Prepend(answered))
        {
            if (string.IsNullOrWhiteSpace(value))
            {
                continue;
            }

            string canonical;
            try
            {
                canonical = MailboxMessageIdentity.CanonicalizeInternetMessageIdentity(value);
            }
            catch (ArgumentException)
            {
                continue;
            }

            if (!identities.Contains(canonical, StringComparer.Ordinal))
            {
                identities.Add(canonical);
                if (identities.Count == MailboxMessageIdentity.MaximumReplyIdentities)
                {
                    break;
                }
            }
        }

        return identities.ToArray();
    }

    private static string[] Addresses(InternetAddressList list) =>
        list.Mailboxes
            .Select(mailbox => mailbox.Address)
            .Where(address => !string.IsNullOrWhiteSpace(address))
            .ToArray();

    /// <summary>
    /// The first attached original message (a <c>message/rfc822</c> part) in the
    /// body tree, if any. This is the provider's original when a staff member
    /// forwards it as an attachment rather than inline.
    /// </summary>
    private static MimeMessage? FindAttachedOriginal(MimeMessage message)
    {
        foreach (var entity in EnumerateEntities(message.Body))
        {
            if (entity is MessagePart { Message: { } nested })
            {
                return nested;
            }
        }

        return null;
    }

    private static IEnumerable<MimeEntity> EnumerateEntities(MimeEntity? entity)
    {
        if (entity is null)
        {
            yield break;
        }

        yield return entity;
        if (entity is Multipart multipart)
        {
            foreach (var child in multipart)
            {
                foreach (var descendant in EnumerateEntities(child))
                {
                    yield return descendant;
                }
            }
        }
    }

    /// <summary>
    /// Attachment names, media types and decoded lengths. The length is measured by
    /// decoding the part, because the encoded size a transfer encoding produces is
    /// not the size of the file an operator would receive.
    /// </summary>
    private static List<RetainedMailboxAttachment> Attachments(
        MimeMessage message,
        IReadOnlyDictionary<MimeEntity, long>? decodedLengths)
    {
        var attachments = new List<RetainedMailboxAttachment>();
        foreach (var part in message.Attachments)
        {
            var fileName = part.ContentDisposition?.FileName ?? part.ContentType.Name;
            if (string.IsNullOrWhiteSpace(fileName))
            {
                fileName = $"Unnamed attachment {attachments.Count + 1}";
            }

            attachments.Add(new(
                fileName,
                part.ContentType.MimeType,
                decodedLengths is not null && decodedLengths.TryGetValue(part, out var known)
                    ? known
                    : MeasureDecodedLength(part)));
        }

        return attachments;
    }

    private static long MeasureDecodedLength(MimeEntity entity)
    {
        using var counter = new CountingStream();
        switch (entity)
        {
            case MimePart part:
                part.Content?.DecodeTo(counter);
                break;
            case MessagePart rfc822:
                rfc822.Message?.WriteTo(counter);
                break;
            default:
                entity.WriteTo(counter);
                break;
        }

        return counter.Length;
    }

    private static string? NullIfBlank(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value;

    private static bool IsForwardSubject(string? subject)
    {
        if (subject is null)
        {
            return false;
        }

        var trimmed = subject.TrimStart();
        return trimmed.StartsWith("fw:", StringComparison.OrdinalIgnoreCase)
            || trimmed.StartsWith("fwd:", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Counts bytes without keeping them: an attachment's size is wanted, its
    /// content is not.
    /// </summary>
    private sealed class CountingStream : Stream
    {
        private long length;

        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => length;

        public override long Position
        {
            get => length;
            set => throw new NotSupportedException();
        }

        public override void Flush()
        {
        }

        public override int Read(byte[] buffer, int offset, int count) =>
            throw new NotSupportedException();

        public override long Seek(long offset, SeekOrigin origin) =>
            throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => length += count;

        public override void Write(ReadOnlySpan<byte> buffer) => length += buffer.Length;

        public override void WriteByte(byte value) => length++;
    }
}
