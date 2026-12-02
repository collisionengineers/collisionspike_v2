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
        await Assert.ThrowsAsync<StaffAuthorizationException>(() => read.FromContactAsync(principal, CaseId, null, null, CancellationToken.None));
        await Assert.ThrowsAsync<ArgumentException>(() => read.CountAsync(staff, Guid.Empty, CancellationToken.None));
        await Assert.ThrowsAsync<ArgumentException>(() => read.FromContactAsync(staff, Guid.Empty, null, null, CancellationToken.None));
        Assert.Null(reads.Page);

        Assert.Equal(3, await read.CountAsync(staff, CaseId, CancellationToken.None));
        await read.LinkedAsync(staff, CaseId, new WhatsAppPage(null, null, 9999), CancellationToken.None);
        Assert.Equal(WhatsAppPage.MaximumTake, reads.Page!.Take);
        await read.FromContactAsync(staff, CaseId, null, null, CancellationToken.None);
        Assert.Equal(WhatsAppPage.DefaultTake, reads.Page.Take);
        Assert.Null(reads.Filter!.Text);
        Assert.Null(reads.Filter.SinceUtc);

        await read.FromContactAsync(
            staff, CaseId, new WhatsAppContactFeedFilter(At, "  AB12  ", CaseId), null, CancellationToken.None);
        Assert.Equal(At, reads.Filter!.SinceUtc);
        Assert.Equal("AB12", reads.Filter.Text);
        Assert.Equal(CaseId, reads.Filter.NotOnCaseId);
        Assert.Null(reads.Filter.Registration);

        await read.FromContactAsync(
            staff, CaseId, new WhatsAppContactFeedFilter(null, "  ", null, "  ab12 cde  "), null, CancellationToken.None);
        Assert.Null(reads.Filter!.Text);
        Assert.Equal("ab12 cde", reads.Filter.Registration);
        await read.FromContactAsync(
            staff, CaseId, new WhatsAppContactFeedFilter(null, null, null, new string('x', 500)), null, CancellationToken.None);
        Assert.Equal(WhatsAppChatQuery.MaximumSearchLength, reads.Filter!.Registration!.Length);
    }

    [Fact]
    public async Task ACasesContactsAreReadOnlyForStaffAndAutomationAndNeedACase()
    {
        var read = new ReadCaseWhatsApp(new RecordingReads());
        var staff = ActionActor.Staff(Guid.NewGuid(), [StaffRole.User]);

        var contact = Assert.Single(await read.ContactsAsync(staff, CaseId, CancellationToken.None));
        Assert.Equal("principal", contact.Role);
        await Assert.ThrowsAsync<StaffAuthorizationException>(
            () => read.ContactsAsync(ActionActor.Principal(Guid.NewGuid()), CaseId, CancellationToken.None));
        await Assert.ThrowsAsync<ArgumentException>(() => read.ContactsAsync(staff, Guid.Empty, CancellationToken.None));
    }

    [Theory]
    [InlineData("Private", true)]
    [InlineData("CE internal", true)]
    [InlineData("Business", false)]
    [InlineData("private", false)]
    [InlineData(null, false)]
    public void OnlyPrivateAndCeInternalChatsAreHiddenFromTheDefaultList(string? category, bool hidden) =>
        Assert.Equal(hidden, WhatsAppAuditCategories.HiddenByDefault(category));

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
    public async Task AMessagesSmallPictureOpensAsAJpegForStaffAndReadsAsNothingWithoutOne()
    {
        var reads = new RecordingReads { Thumbnail = "bytes"u8.ToArray() };
        var open = new ReadWhatsAppMedia(reads, new RecordingStaging());
        var staff = ActionActor.Staff(Guid.NewGuid(), [StaffRole.User]);

        await Assert.ThrowsAsync<StaffAuthorizationException>(
            () => open.ThumbnailAsync(ActionActor.Principal(Guid.NewGuid()), MessageId, CancellationToken.None));
        await Assert.ThrowsAsync<ArgumentException>(() => open.ThumbnailAsync(staff, Guid.Empty, CancellationToken.None));

        var picture = await open.ThumbnailAsync(staff, MessageId, CancellationToken.None);
        Assert.Equal("image/jpeg", picture!.ContentType);
        Assert.Null(picture.FileName);
        Assert.Equal("bytes"u8.ToArray(), picture.Content.ToArray());

        reads.Thumbnail = null;
        Assert.Null(await open.ThumbnailAsync(staff, MessageId, CancellationToken.None));
    }

    [Fact]
    public async Task AWindowIsAskedForFiveEitherSideByDefaultAtMostTwentyAndNeedsItsMessage()
    {
        var reads = new RecordingReads();
        var read = new ReadWhatsAppChats(reads);
        var staff = ActionActor.Staff(Guid.NewGuid(), [StaffRole.User]);

        await Assert.ThrowsAsync<StaffAuthorizationException>(
            () => read.WindowAsync(ActionActor.Principal(Guid.NewGuid()), MessageId, null, null, CancellationToken.None));
        await Assert.ThrowsAsync<ArgumentException>(() => read.WindowAsync(staff, Guid.Empty, null, null, CancellationToken.None));
        Assert.Null(reads.Window);

        await read.WindowAsync(staff, MessageId, null, null, CancellationToken.None);
        Assert.Equal((5, 5), reads.Window);
        await read.WindowAsync(staff, MessageId, 500, -3, CancellationToken.None);
        Assert.Equal((20, 0), reads.Window);
        await read.WindowAsync(staff, MessageId, 0, 7, CancellationToken.None);
        Assert.Equal((0, 7), reads.Window);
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
        await read.ListAsync(
            staff, new(WhatsAppChatScope.Unread, null, 0, 10, WhatsAppContactFilter.NoContact, "  Business "), CancellationToken.None);
        Assert.Equal(WhatsAppContactFilter.NoContact, reads.Chats.Contact);
        Assert.Equal("Business", reads.Chats.AuditSeedCategory);
        await read.ListAsync(staff, null, CancellationToken.None);
        Assert.Equal(WhatsAppChatScope.All, reads.Chats.Scope);
        Assert.Equal(WhatsAppContactFilter.Any, reads.Chats.Contact);
        Assert.Null(reads.Chats.Search);
        Assert.Equal(WhatsAppPage.DefaultTake, reads.Chats.Take);

        Assert.Null(await read.ThreadAsync(staff, MessageId, null, CancellationToken.None));
        Assert.Null(reads.Page);
    }

    [Fact]
    public async Task OnlyAdministratorsSetAChatsFileIntake()
    {
        var commands = new RecordingCommands();
        var set = new SetWhatsAppChatFileIntake(commands, new FixedTimeProvider(At));
        var staff = ActionActor.Staff(Guid.NewGuid(), [StaffRole.User]);
        var administrator = ActionActor.Staff(Guid.NewGuid(), [StaffRole.Administrator]);

        await Assert.ThrowsAsync<StaffAuthorizationException>(
            () => set.ExecuteAsync(new(staff, CaseId, true, 1, "k"), CancellationToken.None));
        await Assert.ThrowsAsync<ArgumentException>(
            () => set.ExecuteAsync(new(administrator, Guid.Empty, true, 1, "k"), CancellationToken.None));
        await Assert.ThrowsAsync<ArgumentException>(
            () => set.ExecuteAsync(new(administrator, CaseId, true, -1, "k"), CancellationToken.None));
        await Assert.ThrowsAsync<ArgumentException>(
            () => set.ExecuteAsync(new(administrator, CaseId, true, 1, "  "), CancellationToken.None));
        await Assert.ThrowsAsync<ArgumentException>(
            () => set.ExecuteAsync(new(administrator, CaseId, true, 1, new string('k', 101)), CancellationToken.None));
        Assert.Null(commands.Change);

        await set.ExecuteAsync(new(administrator, CaseId, null, 3, " key "), CancellationToken.None);
        Assert.Equal("key", commands.Change!.OperationKey);
        Assert.Null(commands.Change.Collect);
        Assert.Equal(At, commands.ChangedAt);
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

    [Fact]
    public async Task AContactsChatsNeedAContactAndABlankNameOrNoContactsReadNothing()
    {
        var reads = new RecordingReads();
        var chats = new ReadWhatsAppChats(reads);
        var staff = ActionActor.Staff(Guid.NewGuid(), [StaffRole.Administrator]);

        await Assert.ThrowsAsync<ArgumentException>(() => chats.ForContactAsync(staff, Guid.Empty, CancellationToken.None));
        await Assert.ThrowsAsync<ArgumentException>(() => chats.FindForContactAsync(staff, Guid.Empty, "oak", CancellationToken.None));
        Assert.Empty(await chats.FindForContactAsync(staff, Guid.NewGuid(), "  ", CancellationToken.None));
        Assert.Null(reads.FoundBy);
        await chats.FindForContactAsync(staff, Guid.NewGuid(), "  oak  ", CancellationToken.None);
        Assert.Equal("oak", reads.FoundBy);
        await chats.FindForContactAsync(staff, Guid.NewGuid(), new string('x', 300), CancellationToken.None);
        Assert.Equal(WhatsAppChatQuery.MaximumSearchLength, reads.FoundBy!.Length);
        Assert.Empty(await chats.CountConfirmedAsync(staff, [], CancellationToken.None));
        Assert.Equal(0, reads.ContactCounts);
    }

    private sealed class RecordingReads : IWhatsAppReads
    {
        public WhatsAppPage? Page { get; private set; }
        public WhatsAppChatQuery? Chats { get; private set; }
        public string? Searched { get; private set; }
        public WhatsAppMediaReference? Media { get; set; }

        public Task<WhatsAppChatPage> ListChatsAsync(WhatsAppChatQuery query, CancellationToken cancellationToken)
        {
            Chats = query;
            return Task.FromResult(new WhatsAppChatPage([], 0));
        }

        public Task<WhatsAppChatHeader?> ReadChatAsync(Guid chatId, CancellationToken cancellationToken) =>
            Task.FromResult<WhatsAppChatHeader?>(null);

        public string? FoundBy { get; private set; }
        public int ContactCounts { get; private set; }

        public Task<IReadOnlyList<WhatsAppContactChat>> ListContactChatsAsync(
            Guid organizationId, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<WhatsAppContactChat>>([]);

        public Task<IReadOnlyList<WhatsAppContactChat>> FindChatsForContactAsync(
            Guid organizationId, string text, CancellationToken cancellationToken)
        {
            FoundBy = text;
            return Task.FromResult<IReadOnlyList<WhatsAppContactChat>>([]);
        }

        public Task<IReadOnlyDictionary<Guid, int>> CountConfirmedChatsAsync(
            IReadOnlyList<Guid> organizationIds, CancellationToken cancellationToken)
        {
            ContactCounts++;
            return Task.FromResult<IReadOnlyDictionary<Guid, int>>(new Dictionary<Guid, int>());
        }

        public (int Before, int After)? Window { get; private set; }

        public Task<WhatsAppMessageWindow?> ReadWindowAsync(
            Guid messageId, int before, int after, CancellationToken cancellationToken)
        {
            Window = (before, after);
            return Task.FromResult<WhatsAppMessageWindow?>(null);
        }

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

        public Task<IReadOnlyList<WhatsAppCaseContact>> ListCaseContactsAsync(
            Guid caseId, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<WhatsAppCaseContact>>([new(Guid.NewGuid(), "Oakwood", "principal")]);

        public Task<IReadOnlyList<WhatsAppMessageRow>> ListForCaseAsync(
            Guid caseId, WhatsAppPage page, CancellationToken cancellationToken)
        {
            Page = page;
            return Task.FromResult<IReadOnlyList<WhatsAppMessageRow>>([]);
        }

        public WhatsAppContactFeedFilter? Filter { get; private set; }

        public Task<IReadOnlyList<WhatsAppMessageRow>> ListFromContactAsync(
            Guid organizationId, WhatsAppContactFeedFilter filter, WhatsAppPage page, CancellationToken cancellationToken)
        {
            Filter = filter;
            Page = page;
            return Task.FromResult<IReadOnlyList<WhatsAppMessageRow>>([]);
        }

        public Task<WhatsAppMediaReference?> FindMediaAsync(Guid messageId, CancellationToken cancellationToken) =>
            Task.FromResult(Media);

        public byte[]? Thumbnail { get; set; }

        public Task<byte[]?> FindThumbnailAsync(Guid messageId, CancellationToken cancellationToken) =>
            Task.FromResult(Thumbnail);
    }

    private sealed class FixedTimeProvider(DateTimeOffset utcNow) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => utcNow;
    }

    private sealed class RecordingCommands : IWhatsAppChatFileIntake
    {
        public WhatsAppChatFileIntakeChange? Change { get; private set; }
        public DateTimeOffset? ChangedAt { get; private set; }

        public Task<WhatsAppChatFileIntakeResult> SetAsync(
            WhatsAppChatFileIntakeChange change, DateTimeOffset nowUtc, CancellationToken cancellationToken)
        {
            Change = change;
            ChangedAt = nowUtc;
            return Task.FromResult(new WhatsAppChatFileIntakeResult(change.Collect, change.ExpectedVersion + 1, false));
        }
    }

    private sealed class RecordingStaging : IWhatsAppMediaStaging
    {
        public byte[]? Content { get; set; }

        public Task<string> StoreAsync(
            string sha256, ReadOnlyMemory<byte> content, string contentType, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<ReadOnlyMemory<byte>?> ReadAsync(string storageKey, CancellationToken cancellationToken) =>
            Task.FromResult<ReadOnlyMemory<byte>?>(Content is null ? default(ReadOnlyMemory<byte>?) : new ReadOnlyMemory<byte>(Content));

        public Task DeleteAsync(string storageKey, CancellationToken cancellationToken) => Task.CompletedTask;
    }
}
