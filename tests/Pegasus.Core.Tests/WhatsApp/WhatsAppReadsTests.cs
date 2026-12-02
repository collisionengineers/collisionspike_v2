using Pegasus.Core.Identity;
using Pegasus.Core.WhatsApp;

namespace Pegasus.Core.Tests.WhatsApp;

/// <summary>What the Case page and the WhatsApp page may read, and how a page and a file are asked for.</summary>
public sealed class WhatsAppReadsTests
{
    private static readonly Guid CaseId = new("00000000-0000-0000-0000-00000000000a");
    private static readonly Guid MessageId = new("00000000-0000-0000-0000-0000000000f1");
    private static readonly DateTimeOffset At = new(2031, 5, 6, 10, 30, 0, TimeSpan.Zero);

    [Fact]
    public void APageIsOneToAHundredMessagesAndHasAPositionOnlyWithBothParts()
    {
        Assert.Equal(WhatsAppPage.DefaultTake, new WhatsAppPage(null, null, 0).Normalized().Take);
        Assert.Equal(WhatsAppPage.MaximumTake, new WhatsAppPage(null, null, 5000).Normalized().Take);
        Assert.Equal(7, new WhatsAppPage(null, null, 7).Normalized().Take);

        var half = new WhatsAppPage(At, null, 10).Normalized();
        Assert.Null(half.BeforeUtc);
        Assert.Null(half.BeforeId);
        var whole = new WhatsAppPage(At, MessageId, 10).Normalized();
        Assert.Equal(At, whole.BeforeUtc);
        Assert.Equal(MessageId, whole.BeforeId);
    }

    [Fact]
    public async Task OnlyStaffAndAutomationReadAndTheStoreIsAskedForANormalizedPage()
    {
        var reads = new RecordingReads();
        var read = new ReadCaseWhatsApp(reads);
        var staff = ActionActor.Staff(Guid.NewGuid(), [StaffRole.User]);
        var principal = ActionActor.Principal(Guid.NewGuid());

        await Assert.ThrowsAsync<StaffAuthorizationException>(() => read.CountAsync(principal, CaseId, CancellationToken.None));
        await Assert.ThrowsAsync<StaffAuthorizationException>(() => read.LinkedAsync(principal, CaseId, null, CancellationToken.None));
        await Assert.ThrowsAsync<StaffAuthorizationException>(() => read.FromContactAsync(principal, CaseId, null, CancellationToken.None));
        await Assert.ThrowsAsync<ArgumentException>(() => read.CountAsync(staff, Guid.Empty, CancellationToken.None));
        await Assert.ThrowsAsync<ArgumentException>(() => read.FromContactAsync(staff, Guid.Empty, null, CancellationToken.None));
        Assert.Null(reads.Page);

        Assert.Equal(3, await read.CountAsync(staff, CaseId, CancellationToken.None));
        await read.LinkedAsync(staff, CaseId, new WhatsAppPage(null, null, 9999), CancellationToken.None);
        Assert.Equal(WhatsAppPage.MaximumTake, reads.Page!.Take);
        await read.FromContactAsync(staff, CaseId, null, CancellationToken.None);
        Assert.Equal(WhatsAppPage.DefaultTake, reads.Page.Take);
    }

    [Fact]
    public async Task AFileOpensWithItsTypeOrAGenericOneAndNothingKeptReadsAsNothing()
    {
        var reads = new RecordingReads { Media = new("whatsapp-staging/" + new string('A', 64), "image/jpeg", "plate.jpg") };
        var staging = new RecordingStaging { Content = "bytes"u8.ToArray() };
        var open = new ReadWhatsAppMedia(reads, staging);
        var staff = ActionActor.Staff(Guid.NewGuid(), [StaffRole.User]);

        await Assert.ThrowsAsync<StaffAuthorizationException>(
            () => open.ExecuteAsync(ActionActor.Principal(Guid.NewGuid()), MessageId, CancellationToken.None));
        await Assert.ThrowsAsync<ArgumentException>(() => open.ExecuteAsync(staff, Guid.Empty, CancellationToken.None));

        var file = await open.ExecuteAsync(staff, MessageId, CancellationToken.None);
        Assert.Equal("image/jpeg", file!.ContentType);
        Assert.Equal("plate.jpg", file.FileName);
        Assert.Equal("bytes"u8.ToArray(), file.Content.ToArray());

        reads.Media = new(reads.Media!.StorageKey, " ", null);
        Assert.Equal(ReadWhatsAppMedia.FallbackContentType, (await open.ExecuteAsync(staff, MessageId, CancellationToken.None))!.ContentType);

        staging.Content = null;
        Assert.Null(await open.ExecuteAsync(staff, MessageId, CancellationToken.None));
        reads.Media = null;
        Assert.Null(await open.ExecuteAsync(staff, MessageId, CancellationToken.None));
    }

    [Fact]
    public async Task TheChatListIsAskedForANormalizedQueryAndAThreadNeedsItsChat()
    {
        var reads = new RecordingReads();
        var read = new ReadWhatsAppChats(reads);
        var staff = ActionActor.Staff(Guid.NewGuid(), [StaffRole.User]);
        var principal = ActionActor.Principal(Guid.NewGuid());

        await Assert.ThrowsAsync<StaffAuthorizationException>(() => read.ListAsync(principal, null, CancellationToken.None));
        await Assert.ThrowsAsync<StaffAuthorizationException>(() => read.ThreadAsync(principal, MessageId, null, CancellationToken.None));
        await Assert.ThrowsAsync<StaffAuthorizationException>(() => read.SearchAsync(principal, "plate", null, CancellationToken.None));
        await Assert.ThrowsAsync<ArgumentException>(() => read.ThreadAsync(staff, Guid.Empty, null, CancellationToken.None));
        Assert.Null(reads.Chats);

        await read.ListAsync(staff, new(WhatsAppChatScope.Groups, "  oakwood  ", -4, 9999), CancellationToken.None);
        Assert.Equal(WhatsAppChatScope.Groups, reads.Chats!.Scope);
        Assert.Equal("oakwood", reads.Chats.Search);
        Assert.Equal(0, reads.Chats.Skip);
        Assert.Equal(WhatsAppPage.MaximumTake, reads.Chats.Take);
        await read.ListAsync(staff, null, CancellationToken.None);
        Assert.Equal(WhatsAppChatScope.All, reads.Chats.Scope);
        Assert.Null(reads.Chats.Search);
        Assert.Equal(WhatsAppPage.DefaultTake, reads.Chats.Take);

        Assert.Null(await read.ThreadAsync(staff, MessageId, null, CancellationToken.None));
        Assert.Null(reads.Page);
    }

    [Fact]
    public async Task ABlankSearchFindsNothingWithoutAskingTheStoreAndALongOneIsCut()
    {
        var reads = new RecordingReads();
        var read = new ReadWhatsAppChats(reads);
        var staff = ActionActor.Staff(Guid.NewGuid(), [StaffRole.User]);

        Assert.Empty(await read.SearchAsync(staff, "   ", null, CancellationToken.None));
        Assert.Empty(await read.SearchAsync(staff, null, null, CancellationToken.None));
        Assert.Null(reads.Searched);

        await read.SearchAsync(staff, new string('x', 500), null, CancellationToken.None);
        Assert.Equal(WhatsAppChatQuery.MaximumSearchLength, reads.Searched!.Length);
    }

    private sealed class RecordingReads : IWhatsAppReads
    {
        public WhatsAppPage? Page { get; private set; }
        public WhatsAppChatQuery? Chats { get; private set; }
        public string? Searched { get; private set; }
        public WhatsAppMediaReference? Media { get; set; }

        public Task<IReadOnlyList<WhatsAppChatRow>> ListChatsAsync(WhatsAppChatQuery query, CancellationToken cancellationToken)
        {
            Chats = query;
            return Task.FromResult<IReadOnlyList<WhatsAppChatRow>>([]);
        }

        public Task<WhatsAppChatHeader?> ReadChatAsync(Guid chatId, CancellationToken cancellationToken) =>
            Task.FromResult<WhatsAppChatHeader?>(null);

        public Task<IReadOnlyList<WhatsAppThreadMessage>> ListThreadAsync(
            Guid chatId, WhatsAppPage page, CancellationToken cancellationToken)
        {
            Page = page;
            return Task.FromResult<IReadOnlyList<WhatsAppThreadMessage>>([]);
        }

        public Task<IReadOnlyList<WhatsAppMessageRow>> SearchMessagesAsync(
            string text, WhatsAppPage page, CancellationToken cancellationToken)
        {
            Searched = text;
            return Task.FromResult<IReadOnlyList<WhatsAppMessageRow>>([]);
        }

        public Task<int> CountForCaseAsync(Guid caseId, CancellationToken cancellationToken) => Task.FromResult(3);

        public Task<IReadOnlyList<WhatsAppMessageRow>> ListForCaseAsync(
            Guid caseId, WhatsAppPage page, CancellationToken cancellationToken)
        {
            Page = page;
            return Task.FromResult<IReadOnlyList<WhatsAppMessageRow>>([]);
        }

        public Task<IReadOnlyList<WhatsAppMessageRow>> ListFromContactAsync(
            Guid organizationId, WhatsAppPage page, CancellationToken cancellationToken)
        {
            Page = page;
            return Task.FromResult<IReadOnlyList<WhatsAppMessageRow>>([]);
        }

        public Task<WhatsAppMediaReference?> FindMediaAsync(Guid messageId, CancellationToken cancellationToken) =>
            Task.FromResult(Media);
    }

    private sealed class RecordingStaging : IWhatsAppMediaStaging
    {
        public byte[]? Content { get; set; }

        public Task<string> StoreAsync(
            string sha256, ReadOnlyMemory<byte> content, string contentType, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<ReadOnlyMemory<byte>?> ReadAsync(string storageKey, CancellationToken cancellationToken) =>
            Task.FromResult<ReadOnlyMemory<byte>?>(Content is null ? null : new ReadOnlyMemory<byte>(Content));

        public Task DeleteAsync(string storageKey, CancellationToken cancellationToken) => Task.CompletedTask;
    }
}
