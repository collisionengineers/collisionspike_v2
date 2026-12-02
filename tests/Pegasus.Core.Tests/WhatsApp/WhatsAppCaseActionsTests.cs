using Pegasus.Core.Documents;
using Pegasus.Core.Identity;
using Pegasus.Core.Tasks;
using Pegasus.Core.WhatsApp;
using Pegasus.Core.Workflow;

namespace Pegasus.Core.Tests.WhatsApp;

/// <summary>What staff make from a linked WhatsApp message: a Case file, a chase, a query.</summary>
public sealed class WhatsAppCaseActionsTests
{
    private static readonly Guid CaseId = new("00000000-0000-0000-0000-00000000000a");
    private static readonly Guid MessageId = new("00000000-0000-0000-0000-0000000000f1");
    private static readonly DateTimeOffset At = new(2031, 5, 6, 10, 30, 0, TimeSpan.Zero);
    private static readonly ActionActor Staff = ActionActor.Staff(Guid.NewGuid(), [StaffRole.User]);
    private static readonly byte[] Bytes = [1, 2, 3];

    [Fact]
    public async Task AnImageIsFiledOnceThroughTheCasesDocumentAddAndTheOccurrenceIsKeptOnTheLink()
    {
        var links = new FakeLinks(Linked(mime: "image/jpeg"));
        var documents = new FakeAdd();
        var filing = Filing(links, documents, new FakeStaging(Bytes));

        var result = await filing.ExecuteAsync(Request(WhatsAppFileTarget.Image), CancellationToken.None);

        Assert.False(result.AlreadyFiled);
        Assert.Equal(documents.OccurrenceId, result.DocumentOccurrenceId);
        var command = Assert.Single(documents.Commands);
        Assert.Equal(DocumentSemanticRole.Image, command.SemanticRole);
        Assert.Equal(DocumentSource.StaffUpload, command.Source);
        Assert.Equal("whatsapp:" + MessageId.ToString("N"), command.SourceOccurrenceIdentity);
        Assert.Equal("file-1-document", command.OperationKey);
        Assert.Equal("whatsapp-20310506-103000-000000f1.jpg", command.FileName);
        Assert.Equal(Bytes, command.Content.ToArray());
        Assert.Equal(7, command.ExpectedCaseVersion);
        Assert.Equal("lease", command.EditLeaseToken);
        Assert.Equal(documents.OccurrenceId, links.Filed);
    }

    [Fact]
    public async Task ADocumentKeepsTheNameWhatsAppGaveAndIsOtherAndAFiledMessageAddsNothing()
    {
        var links = new FakeLinks(Linked(mime: "application/pdf", fileName: " Quote.pdf "));
        var documents = new FakeAdd();
        var filing = Filing(links, documents, new FakeStaging(Bytes));

        await filing.ExecuteAsync(Request(WhatsAppFileTarget.Document), CancellationToken.None);
        var command = Assert.Single(documents.Commands);
        Assert.Equal(DocumentSemanticRole.Other, command.SemanticRole);
        Assert.Equal("Quote.pdf", command.FileName);

        links.Message = Linked(mime: "application/pdf", promoted: documents.OccurrenceId);
        var again = await filing.ExecuteAsync(Request(WhatsAppFileTarget.Document), CancellationToken.None);
        Assert.True(again.AlreadyFiled);
        Assert.Equal(documents.OccurrenceId, again.DocumentOccurrenceId);
        Assert.Single(documents.Commands);
    }

    [Fact]
    public async Task OnlyAJpegOrPngIsFiledAsAnImageAndAWebpIsFiledAsADocument()
    {
        var documents = new FakeAdd();
        var refusing = Filing(new FakeLinks(Linked(mime: "image/webp")), documents, new FakeStaging(Bytes));
        var refused = await Assert.ThrowsAsync<WhatsAppCaseLinkException>(
            () => refusing.ExecuteAsync(Request(WhatsAppFileTarget.Image), CancellationToken.None));
        Assert.Equal(WhatsAppCaseLinkError.NotAnImage, refused.Error);
        Assert.Empty(documents.Commands);

        var filing = Filing(new FakeLinks(Linked(mime: "image/webp")), documents, new FakeStaging(Bytes));
        await filing.ExecuteAsync(Request(WhatsAppFileTarget.Document), CancellationToken.None);
        var command = Assert.Single(documents.Commands);
        Assert.Equal(DocumentSemanticRole.Other, command.SemanticRole);
        Assert.Equal("image/webp", command.MediaType);
        Assert.EndsWith(".webp", command.FileName, StringComparison.Ordinal);

        var upper = Filing(new FakeLinks(Linked(mime: " IMAGE/PNG ")), documents, new FakeStaging(Bytes));
        await upper.ExecuteAsync(Request(WhatsAppFileTarget.Image), CancellationToken.None);
        Assert.Equal(DocumentSemanticRole.Image, documents.Commands[^1].SemanticRole);
    }

    [Theory]
    [InlineData("a/b.jpg")]
    [InlineData("a\\b.jpg")]
    [InlineData("..")]
    [InlineData(".")]
    [InlineData("bad\u0007name.jpg")]
    public void AFileNameTheDocumentStoreWouldRefuseIsReplacedByAGeneratedOne(string given) =>
        Assert.Equal(
            "whatsapp-20310506-103000-000000f1.jpg",
            FileWhatsAppMediaToCase.FileNameOf(Linked(mime: "image/jpeg", fileName: given)));

    [Fact]
    public void AFileNameLongerThanTheDocumentStoreAllowsIsReplacedAndOneAtTheLimitIsKept()
    {
        var atLimit = new string('n', 251) + ".jpg";

        Assert.Equal(atLimit, FileWhatsAppMediaToCase.FileNameOf(Linked(fileName: atLimit)));
        Assert.Equal(
            "whatsapp-20310506-103000-000000f1.jpg",
            FileWhatsAppMediaToCase.FileNameOf(Linked(fileName: new string('n', 252) + ".jpg")));
    }

    [Fact]
    public async Task NothingIsFiledForAMessageNotLinkedRevokedWithoutAFileOrAPdfAsAnImage()
    {
        var documents = new FakeAdd();
        async Task<WhatsAppCaseLinkError> Refused(WhatsAppLinkedMessage? message, WhatsAppFileTarget target, byte[]? staged = null)
        {
            var filing = Filing(new FakeLinks(message), documents, new FakeStaging(staged));
            return (await Assert.ThrowsAsync<WhatsAppCaseLinkException>(
                () => filing.ExecuteAsync(Request(target), CancellationToken.None))).Error;
        }

        Assert.Equal(WhatsAppCaseLinkError.LinkNotFound, await Refused(null, WhatsAppFileTarget.Image));
        Assert.Equal(WhatsAppCaseLinkError.NoFileToFile, await Refused(Linked(mime: "image/png", revoked: true), WhatsAppFileTarget.Image, Bytes));
        Assert.Equal(WhatsAppCaseLinkError.NoFileToFile, await Refused(Linked(mime: null, key: null), WhatsAppFileTarget.Document, Bytes));
        Assert.Equal(WhatsAppCaseLinkError.NoFileToFile, await Refused(Linked(mime: "image/png"), WhatsAppFileTarget.Image, null));
        Assert.Equal(WhatsAppCaseLinkError.NotAnImage, await Refused(Linked(mime: "application/pdf"), WhatsAppFileTarget.Image, Bytes));
        Assert.Empty(documents.Commands);

        var principal = Filing(new FakeLinks(Linked(mime: "image/png")), documents, new FakeStaging(Bytes));
        await Assert.ThrowsAsync<StaffAuthorizationException>(() => principal.ExecuteAsync(
            Request(WhatsAppFileTarget.Image) with { Actor = ActionActor.Principal(Guid.NewGuid()) }, CancellationToken.None));
        await Assert.ThrowsAsync<ArgumentException>(() => principal.ExecuteAsync(
            Request(WhatsAppFileTarget.Image) with { EditLeaseToken = " " }, CancellationToken.None));
        await Assert.ThrowsAsync<ArgumentException>(() => principal.ExecuteAsync(
            Request(WhatsAppFileTarget.Image) with { OperationKey = new string('k', 61) }, CancellationToken.None));
    }

    [Fact]
    public async Task AChaseIsRecordedByTheCasesChaseOnTheWhatsAppChannelAndKeptOnTheLinkOnlyOnce()
    {
        var links = new FakeLinks(Linked());
        var chases = new FakeChase();
        var chase = new RecordWhatsAppCaseChase(links, chases, new FixedTime(At));
        var record = new ManualChaseRecord(CaseId, 3, "lease", Staff, " chase-1 ", "Phone", "Oakwood", At.AddMinutes(-1), "Spoke");

        await chase.ExecuteAsync(new(MessageId, record), CancellationToken.None);

        var sent = Assert.Single(chases.Records);
        Assert.Equal("WhatsApp", sent.Channel);
        Assert.Equal("chase-1", sent.OperationKey);
        Assert.Equal("chase-1", links.ChaseKey);

        links.Message = Linked(chase: Guid.NewGuid());
        Assert.Equal(
            WhatsAppCaseLinkError.AlreadyRecorded,
            (await Assert.ThrowsAsync<WhatsAppCaseLinkException>(
                () => chase.ExecuteAsync(new(MessageId, record), CancellationToken.None))).Error);
        links.Message = null;
        Assert.Equal(
            WhatsAppCaseLinkError.LinkNotFound,
            (await Assert.ThrowsAsync<WhatsAppCaseLinkException>(
                () => chase.ExecuteAsync(new(MessageId, record), CancellationToken.None))).Error);
        Assert.Single(chases.Records);
    }

    [Fact]
    public async Task AQueryIsOpenedByTheCasesQueryOnTheWhatsAppChannelAndKeptOnTheLinkOnlyOnce()
    {
        var links = new FakeLinks(Linked());
        var queries = new FakeQuery();
        var open = new OpenWhatsAppCaseQuery(links, queries, new FixedTime(At));
        var request = new WhatsAppQueryOnMessage(Staff, CaseId, MessageId, " q-1 ", "details");

        var id = await open.ExecuteAsync(request, CancellationToken.None);

        Assert.Equal(queries.QueryId, id);
        var sent = Assert.Single(queries.Requests);
        Assert.Equal(CaseQueryChannel.WhatsApp, sent.Channel);
        Assert.Null(sent.RetainedMessageId);
        Assert.Equal("q-1", sent.OperationKey);
        Assert.Equal(id, links.QueryId);

        links.Message = Linked(query: Guid.NewGuid());
        Assert.Equal(
            WhatsAppCaseLinkError.AlreadyRecorded,
            (await Assert.ThrowsAsync<WhatsAppCaseLinkException>(() => open.ExecuteAsync(request, CancellationToken.None))).Error);
        await Assert.ThrowsAsync<StaffAuthorizationException>(
            () => open.ExecuteAsync(request with { Actor = ActionActor.Principal(Guid.NewGuid()) }, CancellationToken.None));
        Assert.Single(queries.Requests);
    }

    private static WhatsAppFileToCase Request(WhatsAppFileTarget target) =>
        new(Staff, CaseId, MessageId, target, "file-1", 7, "lease");

    private static FileWhatsAppMediaToCase Filing(FakeLinks links, FakeAdd documents, FakeStaging staging) =>
        new(links, staging, documents, new FixedTime(At));

    private static WhatsAppLinkedMessage Linked(
        string? mime = "image/jpeg",
        string? fileName = null,
        string? key = "whatsapp-staging/" + "AB",
        bool revoked = false,
        Guid? promoted = null,
        Guid? chase = null,
        Guid? query = null) =>
        new(Guid.NewGuid(), MessageId, At, "image", key, fileName, mime, revoked, promoted, chase, query);

    private sealed class FixedTime(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    private sealed class FakeLinks(WhatsAppLinkedMessage? message) : IWhatsAppCaseActionLinks
    {
        public WhatsAppLinkedMessage? Message { get; set; } = message;
        public Guid? Filed { get; private set; }
        public string? ChaseKey { get; private set; }
        public Guid? QueryId { get; private set; }

        public Task<WhatsAppLinkedMessage?> ReadAsync(Guid caseId, Guid messageId, CancellationToken cancellationToken) =>
            Task.FromResult(Message);

        public Task RecordFiledAsync(
            ActionActor actor, Guid caseId, Guid messageId, Guid documentOccurrenceId, string operationKey,
            DateTimeOffset nowUtc, CancellationToken cancellationToken)
        {
            Filed = documentOccurrenceId;
            return Task.CompletedTask;
        }

        public Task RecordChaseAsync(
            ActionActor actor, Guid caseId, Guid messageId, string chaseOperationKey, DateTimeOffset nowUtc,
            CancellationToken cancellationToken)
        {
            ChaseKey = chaseOperationKey;
            return Task.CompletedTask;
        }

        public Task RecordQueryAsync(
            ActionActor actor, Guid caseId, Guid messageId, Guid queryId, DateTimeOffset nowUtc,
            CancellationToken cancellationToken)
        {
            QueryId = queryId;
            return Task.CompletedTask;
        }
    }

    private sealed class FakeStaging(byte[]? content) : IWhatsAppMediaStaging
    {
        public Task<string> StoreAsync(string sha256, ReadOnlyMemory<byte> content, string contentType, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<ReadOnlyMemory<byte>?> ReadAsync(string storageKey, CancellationToken cancellationToken) =>
            Task.FromResult<ReadOnlyMemory<byte>?>(content is null ? default(ReadOnlyMemory<byte>?) : new ReadOnlyMemory<byte>(content));

        public Task DeleteAsync(string storageKey, CancellationToken cancellationToken) => throw new NotSupportedException();
    }

    private sealed class FakeAdd : IAddCaseDocument
    {
        public Guid OccurrenceId { get; } = Guid.NewGuid();
        public List<AddCaseDocumentCommand> Commands { get; } = [];

        public Task<AddCaseDocumentResult> ExecuteAsync(AddCaseDocumentCommand command, CancellationToken cancellationToken = default)
        {
            Commands.Add(command);
            var version = new DocumentVersion(
                Guid.NewGuid(), Guid.NewGuid(), 1, command.FileName, command.MediaType, command.Content.Length,
                new string('A', 64), DocumentCustodyStatus.Confirmed, At, "staff", true, false, null);
            var occurrence = new DocumentOccurrence(
                OccurrenceId, command.CaseId, version.DocumentId, version.Id, command.SemanticRole, command.Source,
                command.SourceOccurrenceIdentity, At, []);
            return Task.FromResult(new AddCaseDocumentResult(occurrence, version, false));
        }
    }

    private sealed class FakeChase : IRecordManualCaseChase
    {
        public List<ManualChaseRecord> Records { get; } = [];

        public Task<CaseDueWork> ExecuteAsync(ManualChaseRecord request, CancellationToken cancellationToken)
        {
            Records.Add(request);
            return Task.FromResult(new CaseDueWork(
                request.CaseId, "QDOS31001", "Report", null, CaseDueWorkState.Scheduled, null, null, null,
                request.Channel, request.Outcome, request.Note, 1));
        }
    }

    private sealed class FakeQuery : IOpenCaseQuery
    {
        public Guid QueryId { get; } = Guid.NewGuid();
        public List<OpenCaseQueryRequest> Requests { get; } = [];

        public Task<Guid> ExecuteAsync(OpenCaseQueryRequest request, CancellationToken cancellationToken)
        {
            Requests.Add(request);
            return Task.FromResult(QueryId);
        }
    }
}
