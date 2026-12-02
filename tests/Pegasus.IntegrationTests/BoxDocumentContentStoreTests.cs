using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Web;
using Pegasus.Core.Documents;
using Pegasus.Infrastructure.Custody;

namespace Pegasus.IntegrationTests;

/// <summary>
/// Behavioral proof for the production managed-document content store against
/// an in-memory Box: the managed layout, hash/length verification, replay
/// semantics, delete idempotence, and durable case-root addressing. No
/// network call is made.
///
/// The Box read gate is one per process, and the gate and retry tests here
/// time how reads share it, so the class runs alone rather than beside other
/// classes reading through that gate.
/// </summary>
[Collection(BoxReadGateSerialTests.Name)]
public sealed class BoxDocumentContentStoreTests
{
    private const string BoxConfigJson = """
        {"boxAppSettings":{"clientID":"client-id","appAuth":{"publicKeyID":"key-id","privateKey":"private-key","passphrase":"passphrase"}},"enterpriseID":"enterprise-id"}
        """;
    private const string ApprovedRootId = "405543781910";
    private const string CaseRootId = "case-root-id";

    private static readonly Guid CaseId = Guid.Parse("10213243-5465-7687-98a9-bacbdcedfe0f");
    private static readonly Guid VersionId = Guid.Parse("20314253-6475-8697-a8b9-cadbecfd0e1f");
    private static readonly Guid OccurrenceId = Guid.Parse("30415263-7485-96a7-b8c9-daebfc0d1e2f");
    private static readonly Guid DocumentId = Guid.Parse("40516273-8495-a6b7-c8d9-eafb0c1d2e3f");
    private const string CaseReference = "QDOS31001";

    [Fact]
    public async Task StoreThenOpenReadRoundTripsThroughTheManagedLayout()
    {
        var box = new InMemoryBox();
        box.BindCaseRoot();
        var store = CreateStore(box);
        var content = Encoding.UTF8.GetBytes("managed document content");
        var hash = Sha256(content);

        var written = await store.StoreVersionAsync(Address(), content, hash, CancellationToken.None);

        var expectedPath = $"{CaseReference}/002 evidence.jpg";
        Assert.True(box.PathExists(expectedPath), $"Expected Box path {expectedPath} to exist.");

        await using var stream = await store.OpenReadVersionAsync(
            Persisted(Address(), written), hash, content.Length, CancellationToken.None);
        using var buffer = new MemoryStream();
        await stream.CopyToAsync(buffer);
        Assert.Equal(content, buffer.ToArray());
    }

    [Fact]
    public async Task OtherRoleAddressUsesThePersistedCaseRootAndManagedOrdinal()
    {
        var box = new InMemoryBox();
        box.BindCaseRoot();
        var store = CreateStore(box);
        var content = Encoding.UTF8.GetBytes("other evidence");
        var address = Address() with
        {
            FileName = "other evidence.txt",
            MediaType = "text/plain"
        };

        await store.StoreVersionAsync(address, content, Sha256(content), CancellationToken.None);

        Assert.True(box.PathExists($"{CaseReference}/002 other evidence.txt"));
    }

    [Fact]
    public async Task StreamStoreStagesNonSeekableContentAndPreservesTheCallerStream()
    {
        var box = new InMemoryBox();
        box.BindCaseRoot();
        var store = CreateStore(box);
        var bytes = Encoding.UTF8.GetBytes("streamed managed document content");
        using var content = new ChunkedReadStream(bytes, 3);

        var written = await store.StoreVersionAsync(
            Address(),
            content,
            bytes.LongLength,
            Sha256(bytes),
            CancellationToken.None);

        Assert.Equal(DocumentContentWriteDisposition.Created, written.Disposition);
        Assert.True(content.CanRead);
        Assert.True(content.ReadCount > 1);
        Assert.True(box.PathExists($"{CaseReference}/002 evidence.jpg"));
    }

    [Fact]
    public async Task StreamStoreRejectsAnInvalidHashBeforeWritingToBox()
    {
        var box = new InMemoryBox();
        box.BindCaseRoot();
        var store = CreateStore(box);
        var bytes = Encoding.UTF8.GetBytes("streamed content with the wrong declared hash");
        using var content = new ChunkedReadStream(bytes, 2);

        await Assert.ThrowsAsync<InvalidDataException>(() => store.StoreVersionAsync(
            Address(),
            content,
            bytes.LongLength,
            Sha256(Encoding.UTF8.GetBytes("different content")),
            CancellationToken.None));

        Assert.Equal(1, box.UploadCount);
        Assert.False(box.PathExists($"{CaseReference}/002 evidence.jpg"));
    }

    [Fact]
    public async Task IdenticalRepeatStoreIsAReplayNotASecondUpload()
    {
        var box = new InMemoryBox();
        box.BindCaseRoot();
        var store = CreateStore(box);
        var content = Encoding.UTF8.GetBytes("replayed content");
        var hash = Sha256(content);

        var first = await store.StoreVersionAsync(Address(), content, hash, CancellationToken.None);
        var uploadsAfterFirst = box.UploadCount;
        var replay = await store.StoreVersionAsync(Address(), content, hash, CancellationToken.None);

        Assert.Equal(DocumentContentWriteDisposition.Created, first.Disposition);
        Assert.Equal(DocumentContentWriteDisposition.Replay, replay.Disposition);
        Assert.Equal($"version-{first.RemoteId}", first.BoxVersionId);
        Assert.Equal(first.BoxVersionId, replay.BoxVersionId);
        // Flat layout: the case binding and the content. The occurrence and
        // version binding sidecars went with the folders that held them.
        Assert.Equal(2, uploadsAfterFirst);
        Assert.Equal(2, box.UploadCount);
    }

    /// <summary>
    /// A document costs the read that proves its folder and its upload. Before,
    /// it cost six: the folder walked, the name looked up, the folder walked
    /// again, the upload, then the new file and its folder read back.
    /// </summary>
    [Fact]
    public async Task AFileCostsOneReadOfItsFolderAndItsUpload()
    {
        var box = new InMemoryBox();
        box.BindCaseRoot();
        var store = CreateStore(box);

        for (var ordinal = 1; ordinal <= 3; ordinal++)
        {
            var content = Encoding.UTF8.GetBytes($"photograph {ordinal}");
            var before = box.RequestCount;

            await store.StoreVersionAsync(
                Address(ordinal, $"photo-{ordinal}.jpg"), content, Sha256(content), CancellationToken.None);

            Assert.Equal(2, box.RequestCount - before);
        }
    }

    /// <summary>
    /// A batch of writes into one folder reads the folder once, for the batch
    /// only: the next write after the batch proves the folder again.
    /// </summary>
    [Fact]
    public async Task AFolderIsProvedOncePerBatchAndAgainAfterIt()
    {
        var box = new InMemoryBox();
        box.BindCaseRoot();
        var store = CreateStore(box);
        var requests = new List<int>();

        using (store.BeginFolderProofBatch())
        {
            for (var ordinal = 1; ordinal <= 3; ordinal++)
            {
                var content = Encoding.UTF8.GetBytes($"batched photograph {ordinal}");
                var before = box.RequestCount;
                await store.StoreVersionAsync(
                    Address(ordinal, $"batched-{ordinal}.jpg"), content, Sha256(content), CancellationToken.None);
                requests.Add(box.RequestCount - before);
            }
        }
        var afterContent = Encoding.UTF8.GetBytes("photograph after the batch");
        var afterBefore = box.RequestCount;
        await store.StoreVersionAsync(
            Address(4, "after.jpg"), afterContent, Sha256(afterContent), CancellationToken.None);

        Assert.Equal([2, 1, 1], requests);
        Assert.Equal(2, box.RequestCount - afterBefore);
    }

    /// <summary>
    /// Writes running at the same time inside one batch share the one read
    /// that proves their folder, and a dropped proof is read again.
    /// </summary>
    [Fact]
    public async Task ConcurrentProofsOfOneFolderInABatchShareOneReadUntilDropped()
    {
        var box = new InMemoryBox();
        box.BindCaseRoot();
        var store = CreateStore(box);

        using (store.BeginFolderProofBatch())
        {
            var before = box.RequestCount;
            var proofs = await Task.WhenAll(Enumerable.Range(0, 4)
                .Select(_ => store.ProveFolderAsync(CaseRootId, CancellationToken.None)));
            Assert.All(proofs, proof => Assert.Equal(CaseRootId, proof.Id));
            Assert.Equal(1, box.RequestCount - before);

            store.DropProof(CaseRootId);
            await store.ProveFolderAsync(CaseRootId, CancellationToken.None);
            Assert.Equal(2, box.RequestCount - before);
        }
    }

    /// <summary>
    /// The retry reads use is the one holding custody's upload
    /// uses: an unavailable Box is asked again, a refusal is the answer at once.
    /// </summary>
    [Fact]
    public async Task ATransientFailureIsRetriedAndARefusalIsNot()
    {
        var transientAttempts = 0;
        var answer = await BoxDocumentContentStore.RetryTransientAsync(
            _ => ++transientAttempts == 1
                ? throw new HttpRequestException("unavailable", null, HttpStatusCode.ServiceUnavailable)
                : Task.FromResult("answered"),
            CancellationToken.None);
        Assert.Equal("answered", answer);
        Assert.Equal(2, transientAttempts);

        var refusedAttempts = 0;
        await Assert.ThrowsAsync<HttpRequestException>(() => BoxDocumentContentStore.RetryTransientAsync<string>(
            _ =>
            {
                refusedAttempts++;
                throw new HttpRequestException("gone", null, HttpStatusCode.NotFound);
            },
            CancellationToken.None));
        Assert.Equal(1, refusedAttempts);
    }

    /// <summary>
    /// A verified stream is stored without being hashed or copied again, and
    /// lands where the verifying overload would put it.
    /// </summary>
    [Fact]
    public async Task AVerifiedStreamIsStoredAsItIs()
    {
        var box = new InMemoryBox();
        box.BindCaseRoot();
        var store = CreateStore(box);
        var bytes = Encoding.UTF8.GetBytes("already verified content");
        using var content = new MemoryStream(bytes);

        var written = await store.StoreVerifiedStreamAsync(
            Address(), content, bytes.LongLength, Sha256(bytes), CancellationToken.None);

        Assert.Equal(DocumentContentWriteDisposition.Created, written.Disposition);
        Assert.True(box.PathExists($"{CaseReference}/002 evidence.jpg"));
        Assert.Equal(0, content.Position);
    }

    /// <summary>
    /// A document of the Audit is filed in the Audit's a. folder, inside the
    /// Case folder. The store cannot tell that folder from the Case's, so it
    /// proves the folder's place under the approved root: one read more.
    /// </summary>
    [Fact]
    public async Task AFileInTheAuditFolderIsProvedAllTheWayUpToTheApprovedRoot()
    {
        var box = new InMemoryBox();
        box.BindCaseRoot();
        var auditFolder = box.CreateFolderPath($"{CaseReference}/a.{CaseReference}");
        var store = CreateStore(box);
        var content = Encoding.UTF8.GetBytes("audit report");
        var before = box.RequestCount;

        await store.StoreVersionAsync(
            Address() with { CaseRootRemoteId = auditFolder }, content, Sha256(content), default);

        Assert.Equal(3, box.RequestCount - before);
        Assert.True(box.PathExists($"{CaseReference}/a.{CaseReference}/002 evidence.jpg"));
    }

    [Fact]
    public async Task AFolderMovedOutOfTheRootIsNeverUploadedInto()
    {
        var box = new InMemoryBox();
        box.BindCaseRoot();
        box.MoveOutsideApprovedRoot(CaseRootId);
        var store = CreateStore(box);
        var content = Encoding.UTF8.GetBytes("moved folder");
        var uploads = box.UploadCount;

        await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            store.StoreVersionAsync(Address(), content, Sha256(content), default));

        Assert.Equal(uploads, box.UploadCount);
    }

    /// <summary>
    /// A name Box already holds is accepted only for the same bytes, whichever
    /// way the content arrives, and the refusal leaves the file alone.
    /// </summary>
    [Fact]
    public async Task ARepeatStoreOfDifferentContentUnderTheSameNameIsRefused()
    {
        var box = new InMemoryBox();
        box.BindCaseRoot();
        var store = CreateStore(box);
        var original = Encoding.UTF8.GetBytes("AAAA original");
        var different = Encoding.UTF8.GetBytes("BBBB original");
        await store.StoreVersionAsync(Address(), original, Sha256(original), default);
        var uploads = box.UploadCount;

        var shorter = original[..^1];
        using var differentStream = new MemoryStream(different);
        using var shorterStream = new MemoryStream(shorter);

        await Assert.ThrowsAsync<InvalidDataException>(() =>
            store.StoreVersionAsync(Address(), different, Sha256(different), default));
        await Assert.ThrowsAsync<InvalidDataException>(() => store.StoreVersionAsync(
            Address(), differentStream, different.Length, Sha256(different), default));
        await Assert.ThrowsAsync<InvalidDataException>(() => store.StoreVersionAsync(
            Address(), shorterStream, shorter.Length, Sha256(shorter), default));

        Assert.Equal(uploads, box.UploadCount);
        Assert.Equal(0, box.DeleteCount);
    }

    /// <summary>
    /// A file that was already there is not this write's file to remove: only
    /// the write that created it can be rolled back.
    /// </summary>
    [Fact]
    public async Task AWriteThatFoundTheFileAlreadyThereCannotRollItBack()
    {
        var box = new InMemoryBox();
        box.BindCaseRoot();
        var content = Encoding.UTF8.GetBytes("filed once");
        var hash = Sha256(content);
        var first = await CreateStore(box).StoreVersionAsync(Address(), content, hash, default);
        var later = CreateStore(box);

        var replay = await later.StoreVersionAsync(Address(), content, hash, default);
        await later.DeleteAsync(CaseId, CaseReference, VersionId, default);

        Assert.Equal(DocumentContentWriteDisposition.Replay, replay.Disposition);
        Assert.Equal(first.RemoteId, replay.RemoteId);
        Assert.True(box.PathExists($"{CaseReference}/002 evidence.jpg"));
        Assert.Equal(0, box.DeleteCount);
    }

    /// <summary>
    /// The other 409 codes an upload can meet fail the write and file nothing.
    /// </summary>
    [Theory]
    [InlineData("name_temporarily_reserved")]
    [InlineData("operation_blocked_temporary")]
    [InlineData("conflict")]
    public async Task AnUploadConflictThatIsNotANameInUseFilesNothing(string code)
    {
        var box = new InMemoryBox();
        box.BindCaseRoot();
        box.NextUploadConflictCode = code;
        var store = CreateStore(box);
        var content = Encoding.UTF8.GetBytes("refused for now");
        var uploads = box.UploadCount;

        var failure = await Assert.ThrowsAsync<HttpRequestException>(() =>
            store.StoreVersionAsync(Address(), content, Sha256(content), default));

        Assert.Equal(HttpStatusCode.Conflict, failure.StatusCode);
        Assert.Equal(uploads, box.UploadCount);
        Assert.False(box.PathExists($"{CaseReference}/002 evidence.jpg"));
    }

    [Fact]
    public async Task PersistedVersionReadAndReplayDoNotDriftToANewerIdenticalVersion()
    {
        var box = new InMemoryBox();
        box.BindCaseRoot();
        var store = CreateStore(box);
        var content = Encoding.UTF8.GetBytes("version-pinned content");
        var hash = Sha256(content);
        var first = await store.StoreVersionAsync(Address(), content, hash, default);
        var persisted = Persisted(Address(), first);

        var newerVersion = box.AddVersion($"{CaseReference}/002 evidence.jpg", content);
        var replay = await store.StoreVersionAsync(persisted, content, hash, default);
        box.AddVersion(
            $"{CaseReference}/002 evidence.jpg",
            Encoding.UTF8.GetBytes("newer different current bytes"));
        await using var read = await store.OpenReadVersionAsync(
            persisted, hash, content.Length, default);

        Assert.Equal(content, await ReadAllAsync(read));
        Assert.Equal(first.BoxVersionId, replay.BoxVersionId);
        Assert.NotEqual(newerVersion, replay.BoxVersionId);
    }

    [Fact]
    public async Task RollbackRefusesToDeleteAFileThatAdvancedAfterThisWrite()
    {
        var box = new InMemoryBox();
        box.BindCaseRoot();
        var store = CreateStore(box);
        var content = Encoding.UTF8.GetBytes("created version");
        await store.StoreVersionAsync(Address(), content, Sha256(content), default);
        box.AddVersion($"{CaseReference}/002 evidence.jpg", Encoding.UTF8.GetBytes("new owner version"));

        await Assert.ThrowsAsync<InvalidDataException>(() =>
            store.DeleteAsync(CaseId, CaseReference, VersionId, default));

        Assert.True(box.PathExists($"{CaseReference}/002 evidence.jpg"));
        Assert.Equal(0, box.DeleteCount);
    }

    [Fact]
    public async Task PersistedExactVersionCannotBeReadThroughAnotherCaseRoot()
    {
        var box = new InMemoryBox();
        box.BindCaseRoot();
        var store = CreateStore(box);
        var content = Encoding.UTF8.GetBytes("case-owned content");
        var hash = Sha256(content);
        var written = await store.StoreVersionAsync(Address(), content, hash, default);
        var wrongCaseRoot = Persisted(Address(), written) with
        {
            CaseRootRemoteId = box.CreateFolderPath("QDOS39999")
        };

        await Assert.ThrowsAsync<InvalidDataException>(() =>
            store.OpenReadVersionAsync(wrongCaseRoot, hash, content.Length, default));
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            store.StoreVersionAsync(wrongCaseRoot, content, hash, default));
    }

    /// <summary>
    /// The one subfolder of a Case's folder. The store makes it in the
    /// Case's folder, a file addressed to it is filed in it, and that file is
    /// read back through the subfolder and not through the Case's folder.
    /// </summary>
    [Fact]
    public async Task AFileFiledInTheMarketResearchSubfolderIsReadBackThroughItAndNotThroughTheCaseFolder()
    {
        var box = new InMemoryBox();
        box.BindCaseRoot();
        var store = CreateStore(box);
        var content = Encoding.UTF8.GetBytes("advert screenshot");
        var hash = Sha256(content);

        var subfolder = await store.EnsureCaseSubfolderAsync(CaseRootId, "market-research", default);
        var address = Address(4, "advert-1.jpg") with { CaseRootRemoteId = subfolder };
        var written = await store.StoreVersionAsync(address, content, hash, default);

        Assert.NotEqual(CaseRootId, subfolder);
        Assert.True(box.PathExists($"{CaseReference}/market-research/004 advert-1.jpg"));
        Assert.False(box.PathExists($"{CaseReference}/004 advert-1.jpg"));
        await using (var read = await store.OpenReadVersionAsync(
            Persisted(address, written), hash, content.Length, default))
        {
            Assert.Equal(content, await ReadAllAsync(read));
        }
        await Assert.ThrowsAsync<InvalidDataException>(() => store.OpenReadVersionAsync(
            Persisted(address, written) with { CaseRootRemoteId = CaseRootId }, hash, content.Length, default));
    }

    [Fact]
    public async Task SimultaneousIdenticalStoresConvergeOnOneBoxFileAndVersion()
    {
        var box = new InMemoryBox();
        box.BindCaseRoot();
        var firstStore = CreateStore(box);
        var secondStore = CreateStore(box);
        var content = Encoding.UTF8.GetBytes("simultaneous custody content");
        var hash = Sha256(content);

        var results = await Task.WhenAll(
            firstStore.StoreVersionAsync(Address(), content, hash, CancellationToken.None),
            secondStore.StoreVersionAsync(Address(), content, hash, CancellationToken.None));

        Assert.Equal(2, box.UploadCount);
        Assert.Single(results.Select(value => value.RemoteId).Distinct());
        Assert.Single(results.Select(value => value.BoxVersionId).Distinct());
    }

    [Fact]
    public async Task StoreRejectsContentThatDoesNotMatchTheCustodyHash()
    {
        var box = new InMemoryBox();
        box.BindCaseRoot();
        var store = CreateStore(box);
        var content = Encoding.UTF8.GetBytes("actual content");
        var wrongHash = Sha256(Encoding.UTF8.GetBytes("different content"));

        await Assert.ThrowsAsync<InvalidDataException>(() =>
            store.StoreVersionAsync(Address(), content, wrongHash, CancellationToken.None));
        Assert.Equal(1, box.UploadCount);
    }

    [Fact]
    public async Task BoxContentFailsClosedWithoutThePersistedCaseRoot()
    {
        var box = new InMemoryBox();
        var store = CreateStore(box);
        var content = Encoding.UTF8.GetBytes("content");

        await Assert.ThrowsAsync<ArgumentException>(() => store.StoreVersionAsync(
            Address() with { CaseRootRemoteId = null },
            content,
            Sha256(content),
            CancellationToken.None));
        Assert.Equal(0, box.RequestCount);
    }

    [Fact]
    public async Task OpenReadFailsClosedWhenStoredContentDoesNotVerify()
    {
        var box = new InMemoryBox();
        box.BindCaseRoot();
        var store = CreateStore(box);
        var content = Encoding.UTF8.GetBytes("original content");
        var hash = Sha256(content);
        var written = await store.StoreVersionAsync(Address(), content, hash, CancellationToken.None);

        box.CorruptFile($"{CaseReference}/002 evidence.jpg");
        var filesBefore = TemporaryDownloadFiles();

        await Assert.ThrowsAsync<InvalidDataException>(() => store.OpenReadVersionAsync(
            Persisted(Address(), written), hash, content.Length, CancellationToken.None));

        Assert.Empty(TemporaryDownloadFiles().Except(filesBefore));
    }

    /// <summary>
    /// The length matches, so only the digest can refuse the content. The
    /// download is already on disk when the comparison runs, and the refusal
    /// deletes it and is not retried: those bytes are wrong, not late.
    /// </summary>
    [Fact]
    public async Task OpenReadFailsClosedWhenSameLengthContentHasADifferentHash()
    {
        var box = new InMemoryBox();
        box.BindCaseRoot();
        var store = CreateStore(box);
        var content = Encoding.UTF8.GetBytes("different");
        var hash = Sha256(content);
        var written = await store.StoreVersionAsync(Address(), content, hash, CancellationToken.None);
        box.CorruptFile($"{CaseReference}/002 evidence.jpg");
        var filesBefore = TemporaryDownloadFiles();
        var contentBefore = box.ContentRequestCount;

        var failure = await Assert.ThrowsAsync<InvalidDataException>(() => store.OpenReadVersionAsync(
            Persisted(Address(), written), hash, content.Length, CancellationToken.None));

        Assert.Equal("Document custody hash verification failed.", failure.Message);
        Assert.Equal(1, box.ContentRequestCount - contentBefore);
        Assert.Empty(TemporaryDownloadFiles().Except(filesBefore));
    }

    /// <summary>
    /// The rollback's delete rides the walk of the fence read just before it.
    /// A file directly under the Case folder costs two requests a walk (the
    /// file, then its folder, whose parent is the approved root): the exact
    /// version read walks once and downloads once (3), the fence read walks
    /// once (2), and the delete is one request (1), six in all where a second
    /// walk before the delete made it eight.
    /// </summary>
    [Fact]
    public async Task ARollbackDeleteReusesTheWalkOfTheFenceReadBeforeIt()
    {
        var box = new InMemoryBox();
        box.BindCaseRoot();
        var store = CreateStore(box);
        var content = Encoding.UTF8.GetBytes("deletable content");
        await store.StoreVersionAsync(Address(), content, Sha256(content), CancellationToken.None);
        var before = box.RequestCount;

        await store.DeleteAsync(CaseId, CaseReference, VersionId, CancellationToken.None);

        Assert.Equal(6, box.RequestCount - before);
        Assert.Equal(1, box.DeleteCount);
    }

    [Fact]
    public async Task UncommittedWriteRollbackIsTheOnlyDeleteAndNeverRemovesAcceptedCustody()
    {
        var box = new InMemoryBox();
        box.BindCaseRoot();
        var store = CreateStore(box);
        var content = Encoding.UTF8.GetBytes("deletable content");
        var hash = Sha256(content);
        var created = await store.StoreVersionAsync(Address(), content, hash, CancellationToken.None);

        await store.DeleteAsync(CaseId, CaseReference, VersionId, CancellationToken.None);
        await store.DeleteAsync(CaseId, CaseReference, VersionId, CancellationToken.None);

        Assert.Equal(DocumentContentWriteDisposition.Created, created.Disposition);
        Assert.False(box.PathExists($"{CaseReference}/002 evidence.jpg"));
        Assert.True(box.PathExists($"{CaseReference}/pegasus-case-binding.json"));
        Assert.Equal(1, box.DeleteCount);
        await Assert.ThrowsAsync<FileNotFoundException>(() => store.OpenReadVersionAsync(
            Persisted(Address(), created), hash, content.Length, CancellationToken.None));

        var wrongMedia = new InMemoryBox();
        wrongMedia.BindCaseRoot();
        var wrongMediaStore = CreateStore(wrongMedia);
        await wrongMediaStore.StoreVersionAsync(Address(), content, hash, default);
        wrongMedia.SetMediaType(
            $"{CaseReference}/002 evidence.jpg",
            "application/octet-stream");
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            wrongMediaStore.StoreVersionAsync(Address(), content, hash, default));

        var lostResponse = new InMemoryBox();
        lostResponse.BindCaseRoot();
        lostResponse.LoseNextUploadResponseForName = "002 evidence.jpg";
        var lostResponseStore = CreateStore(lostResponse);
        await Assert.ThrowsAsync<HttpRequestException>(() =>
            lostResponseStore.StoreVersionAsync(Address(), content, hash, default));
        var reconciled = await lostResponseStore.StoreVersionAsync(Address(), content, hash, default);
        Assert.Equal(DocumentContentWriteDisposition.Replay, reconciled.Disposition);
    }

    [Fact]
    public async Task ManagedReadUsesPersistedCaseRootWithoutListingApprovedRoot()
    {
        var box = new InMemoryBox();
        for (var i = 0; i < 1000; i++)
        {
            box.AddFolder(ApprovedRootId, $"aaaa-decoy-case-{i:D4}");
        }
        box.BindCaseRoot();
        var store = CreateStore(box);
        var content = Encoding.UTF8.GetBytes("second page content");
        var hash = Sha256(content);
        var written = await store.StoreVersionAsync(Address(), content, hash, CancellationToken.None);

        await using var stream = await store.OpenReadVersionAsync(
            Persisted(Address(), written), hash, content.Length, CancellationToken.None);
        using var buffer = new MemoryStream();
        await stream.CopyToAsync(buffer);

        Assert.Equal(content, buffer.ToArray());
        Assert.Equal(0, box.ApprovedRootListingCount);
    }

    /// <summary>
    /// A write trusts the case root id the database holds, as a read does. It
    /// proves that folder and never lists the approved root, however many
    /// Cases the root holds.
    /// </summary>
    [Fact]
    public async Task ManagedWriteUsesPersistedCaseRootWithoutListingApprovedRoot()
    {
        var box = new InMemoryBox();
        for (var i = 0; i < 1000; i++)
        {
            box.AddFolder(ApprovedRootId, $"aaaa-decoy-case-{i:D4}");
        }
        box.BindCaseRoot();
        var store = CreateStore(box);

        for (var ordinal = 1; ordinal <= 3; ordinal++)
        {
            var content = Encoding.UTF8.GetBytes($"photograph {ordinal}");
            var written = await store.StoreVersionAsync(
                Address(ordinal, $"photo-{ordinal}.jpg"), content, Sha256(content), CancellationToken.None);
            Assert.Equal(DocumentContentWriteDisposition.Created, written.Disposition);
        }

        Assert.Equal(0, box.ApprovedRootListingCount);
    }

    [Fact]
    public async Task OneManagedReadCostsThreeBoxRoundTrips()
    {
        // It used to cost nine — the case folder resolved, the file
        // found, its metadata re-fetched, and its ancestry walked twice more
        // before a byte moved. The listing that finds the file already carries
        // its size and parent, and the SHA-256 below is the real guarantee.
        var box = new InMemoryBox();
        box.BindCaseRoot();
        var store = CreateStore(box);
        var content = Encoding.UTF8.GetBytes("one read");
        var hash = Sha256(content);
        var written = await store.StoreVersionAsync(Address(), content, hash, CancellationToken.None);
        var before = box.RequestCount;

        await using var stream = await store.OpenReadVersionAsync(
            Persisted(Address(), written), hash, content.Length, CancellationToken.None);
        using var buffer = new MemoryStream();
        await stream.CopyToAsync(buffer);

        Assert.Equal(content, buffer.ToArray());
        Assert.Equal(3, box.RequestCount - before);
    }

    /// <summary>
    /// Box rate-limits per application, and a Case's gallery is the
    /// burst that finds the limit. A 429 on a read is Box saying "later", so
    /// the read waits and asks again instead of becoming a failed page element.
    /// </summary>
    [Fact]
    public async Task AThrottledSingleReadIsRetriedRatherThanFailed()
    {
        var box = new InMemoryBox();
        box.BindCaseRoot();
        var store = CreateStore(box);
        var content = Encoding.UTF8.GetBytes("throttled content");
        var hash = Sha256(content);
        var written = await store.StoreVersionAsync(Address(), content, hash, CancellationToken.None);
        box.ThrottleNextDownloads = 1;

        await using var stream = await store.OpenReadVersionAsync(
            Persisted(Address(), written), hash, content.Length, CancellationToken.None);
        using var buffer = new MemoryStream();
        await stream.CopyToAsync(buffer);

        Assert.Equal(content, buffer.ToArray());
        Assert.Equal(1, box.ThrottledDownloadCount);
        Assert.Equal(0, box.ThrottleNextDownloads);
    }

    /// <summary>
    /// The retry is bounded: a limit that does not lift is the caller's answer,
    /// carrying the status the caller maps to "try again shortly".
    /// </summary>
    [Fact]
    public async Task AReadThatStaysThrottledFailsWithItsStatusAfterItsAttempts()
    {
        var box = new InMemoryBox();
        box.BindCaseRoot();
        var store = CreateStore(box);
        var content = Encoding.UTF8.GetBytes("persistently throttled content");
        var hash = Sha256(content);
        var written = await store.StoreVersionAsync(Address(), content, hash, CancellationToken.None);
        box.ThrottleNextDownloads = 10;

        var failure = await Assert.ThrowsAsync<BoxThrottledException>(() =>
            store.OpenReadVersionAsync(
                Persisted(Address(), written), hash, content.Length, CancellationToken.None));

        Assert.Equal(HttpStatusCode.TooManyRequests, failure.StatusCode);
        Assert.Equal(3, box.ThrottledDownloadCount);
    }

    /// <summary>
    /// A read always asks for the file itself, but the Case folder's ancestry
    /// is remembered for ten minutes, so a repeat read is the file and its
    /// content only. After ten minutes the ancestry is walked again.
    /// </summary>
    [Fact]
    public async Task ARepeatReadRemembersTheCaseFolderForTenMinutes()
    {
        var box = new InMemoryBox();
        box.BindCaseRoot();
        var clock = new MutableClock();
        var store = CreateStore(box, clock);
        var content = Encoding.UTF8.GetBytes("remembered folder");
        var hash = Sha256(content);
        var address = Persisted(Address(), await store.StoreVersionAsync(Address(), content, hash, default));

        Assert.Equal(3, await CountReadRequestsAsync(box, store, address, hash, content));
        Assert.Equal(2, await CountReadRequestsAsync(box, store, address, hash, content));
        clock.Advance(TimeSpan.FromMinutes(9));
        Assert.Equal(2, await CountReadRequestsAsync(box, store, address, hash, content));
        clock.Advance(TimeSpan.FromMinutes(2));
        Assert.Equal(3, await CountReadRequestsAsync(box, store, address, hash, content));
    }

    /// <summary>
    /// The file's own trash state is checked on every read, remembered folder
    /// or not, and a refused read forgets the folder so the next read proves
    /// it again.
    /// </summary>
    [Fact]
    public async Task ATrashedFileIsRefusedAndTheRefusalForgetsTheFolder()
    {
        var box = new InMemoryBox();
        box.BindCaseRoot();
        var store = CreateStore(box, new MutableClock());
        var content = Encoding.UTF8.GetBytes("trashed file");
        var hash = Sha256(content);
        var address = Persisted(Address(), await store.StoreVersionAsync(Address(), content, hash, default));
        Assert.Equal(3, await CountReadRequestsAsync(box, store, address, hash, content));

        box.SetTrashed(address.BoxFileId!, trashed: true);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            store.OpenReadVersionAsync(address, hash, content.Length, default));

        box.SetTrashed(address.BoxFileId!, trashed: false);
        Assert.Equal(3, await CountReadRequestsAsync(box, store, address, hash, content));
    }

    /// <summary>
    /// The accepted delay: a Case folder moved out of the approved root outside
    /// Pegasus is still read while its proof is remembered, and refused once
    /// the memory lapses. A write is refused at once, because a write always
    /// proves the ancestry itself.
    /// </summary>
    [Fact]
    public async Task AFolderMovedOutOfTheRootIsReadUntilItsMemoryLapsesButNeverWritten()
    {
        var box = new InMemoryBox();
        box.BindCaseRoot();
        var clock = new MutableClock();
        var store = CreateStore(box, clock);
        var content = Encoding.UTF8.GetBytes("moved folder");
        var hash = Sha256(content);
        var address = Persisted(Address(), await store.StoreVersionAsync(Address(), content, hash, default));
        Assert.Equal(3, await CountReadRequestsAsync(box, store, address, hash, content));

        box.MoveOutsideApprovedRoot(CaseRootId);

        await using (var remembered = await store.OpenReadVersionAsync(address, hash, content.Length, default))
        {
            Assert.Equal(content, await ReadAllAsync(remembered));
        }
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            store.StoreVersionAsync(address, content, hash, default));

        // The refused write forgot the folder, so the next read proves it too.
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            store.OpenReadVersionAsync(address, hash, content.Length, default));
        clock.Advance(TimeSpan.FromMinutes(11));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            store.OpenReadVersionAsync(address, hash, content.Length, default));
    }

    /// <summary>
    /// Box's Retry-After reaches the retry: the read waits at least as long
    /// as Box asked, not just the shorter backoff.
    /// </summary>
    [Fact]
    public async Task AThrottledReadWaitsForBoxsRetryAfter()
    {
        var box = new InMemoryBox();
        box.BindCaseRoot();
        var store = CreateStore(box);
        var content = Encoding.UTF8.GetBytes("retry after");
        var hash = Sha256(content);
        var address = Persisted(Address(), await store.StoreVersionAsync(Address(), content, hash, default));
        box.ThrottleNextDownloads = 1;
        box.ThrottleRetryAfter = TimeSpan.FromSeconds(1);

        var started = System.Diagnostics.Stopwatch.GetTimestamp();
        await using var stream = await store.OpenReadVersionAsync(address, hash, content.Length, default);

        Assert.Equal(content, await ReadAllAsync(stream));
        Assert.Equal(1, box.ThrottledDownloadCount);
        Assert.True(
            System.Diagnostics.Stopwatch.GetElapsedTime(started) >= TimeSpan.FromMilliseconds(900),
            "The read retried before Box's Retry-After.");
    }

    [Fact]
    public void TheRetryWaitIsTheLongerOfRetryAfterAndBackoffAndNeverMoreThanTenSeconds()
    {
        var backoff = BoxDocumentContentStore.WaitBeforeRetry(new BoxThrottledException(null), 2);

        Assert.Equal(TimeSpan.FromMilliseconds(250), backoff);
        Assert.Equal(backoff, BoxDocumentContentStore.WaitBeforeRetry(
            new BoxThrottledException(TimeSpan.FromMilliseconds(10)), 2));
        Assert.Equal(TimeSpan.FromSeconds(3), BoxDocumentContentStore.WaitBeforeRetry(
            new BoxThrottledException(TimeSpan.FromSeconds(3)), 2));
        Assert.Equal(TimeSpan.FromSeconds(10), BoxDocumentContentStore.WaitBeforeRetry(
            new BoxThrottledException(TimeSpan.FromMinutes(5)), 2));
        Assert.Equal(backoff, BoxDocumentContentStore.WaitBeforeRetry(
            new HttpRequestException("unavailable", null, HttpStatusCode.ServiceUnavailable), 2));
    }

    /// <summary>
    /// A read waiting out a throttle holds no gate slot: four other reads can
    /// all be inside the gate together while it waits.
    /// </summary>
    [Fact]
    public async Task AReadWaitingOutAThrottleGivesItsGateSlotBack()
    {
        var attempts = 0;
        var waiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var throttled = BoxDocumentContentStore.ReadGatedWithRetryAsync(
            _ =>
            {
                if (Interlocked.Increment(ref attempts) == 1)
                {
                    waiting.TrySetResult();
                    throw new BoxThrottledException(TimeSpan.FromSeconds(3));
                }
                return Task.FromResult(0);
            },
            CancellationToken.None);
        await waiting.Task.WaitAsync(TimeSpan.FromSeconds(10));

        var inside = 0;
        var allInside = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var others = Enumerable.Range(1, 4)
            .Select(value => BoxDocumentContentStore.ReadGatedWithRetryAsync(
                async token =>
                {
                    if (Interlocked.Increment(ref inside) == 4)
                    {
                        allInside.TrySetResult();
                    }
                    await allInside.Task.WaitAsync(token);
                    return value;
                },
                CancellationToken.None))
            .ToArray();

        // Well inside the three-second wait: had the throttled read kept its
        // slot, only three could be inside until it finished.
        await allInside.Task.WaitAsync(TimeSpan.FromSeconds(2));
        var values = await Task.WhenAll(others);
        Assert.Equal([1, 2, 3, 4], values);
        Assert.Equal(0, await throttled);
        Assert.Equal(2, attempts);
    }

    /// <summary>
    /// The metadata request is held until Box has been asked for the content.
    /// A read that asked for the content only after the metadata came back
    /// would wait for the hold to time out and fail here.
    /// </summary>
    [Fact]
    public async Task AManagedReadAsksForTheContentWhileItsMetadataIsStillOutstanding()
    {
        var box = new InMemoryBox();
        box.BindCaseRoot();
        var store = CreateStore(box);
        var content = Encoding.UTF8.GetBytes("requested together");
        var hash = Sha256(content);
        var address = Persisted(Address(), await store.StoreVersionAsync(Address(), content, hash, default));
        box.HoldMetadataUntilContentRequested = true;
        var metadataBefore = box.FileMetadataRequestCount;
        var contentBefore = box.ContentRequestCount;

        await using var stream = await store.OpenReadVersionAsync(address, hash, content.Length, default);

        Assert.Equal(content, await ReadAllAsync(stream));
        Assert.Equal(1, box.FileMetadataRequestCount - metadataBefore);
        Assert.Equal(1, box.ContentRequestCount - contentBefore);
    }

    /// <summary>
    /// Every check still refuses the file, with the exception it always did,
    /// even though the content was already being fetched. The fetched bytes are
    /// not left behind: no temporary file outlives the refused read.
    /// </summary>
    [Theory]
    [InlineData("trashed")]
    [InlineData("wrong-parent")]
    [InlineData("missing-metadata")]
    public async Task ARefusedReadStillSurfacesItsOwnExceptionAndLeavesNoTemporaryFile(string refusal)
    {
        var box = new InMemoryBox();
        box.BindCaseRoot();
        var store = CreateStore(box, new MutableClock());
        var content = Encoding.UTF8.GetBytes("refused content");
        var hash = Sha256(content);
        var address = Persisted(Address(), await store.StoreVersionAsync(Address(), content, hash, default));
        Assert.Equal(3, await CountReadRequestsAsync(box, store, address, hash, content));
        var expected = typeof(UnauthorizedAccessException);
        switch (refusal)
        {
            case "trashed":
                box.SetTrashed(address.BoxFileId!, trashed: true);
                break;
            case "wrong-parent":
                address = address with { CaseRootRemoteId = box.CreateFolderPath("QDOS39999") };
                expected = typeof(InvalidDataException);
                break;
            default:
                box.FileMetadataStatus = HttpStatusCode.NotFound;
                expected = typeof(FileNotFoundException);
                break;
        }
        var filesBefore = TemporaryDownloadFiles();
        var contentRequestsBefore = box.ContentRequestCount;

        var failure = await Assert.ThrowsAsync(expected, () =>
            store.OpenReadVersionAsync(address, hash, content.Length, default));

        // Not the answer for a version Box dropped: the file itself failed.
        Assert.IsNotType<BoxVersionNotHeldException>(failure.InnerException);
        Assert.Equal(1, box.ContentRequestCount - contentRequestsBefore);
        Assert.Empty(TemporaryDownloadFiles().Except(filesBefore));
    }

    /// <summary>
    /// Good metadata and a failed content request: the content's own failure
    /// is the answer, as it was when the content was asked for afterwards, and
    /// it drops the remembered folder like any other not-found answer.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AMissingContentWithGoodMetadataSurfacesAsBeforeAndForgetsTheFolder(bool superseded)
    {
        var box = new InMemoryBox();
        box.BindCaseRoot();
        var store = CreateStore(box, new MutableClock());
        var content = Encoding.UTF8.GetBytes("content gone");
        var hash = Sha256(content);
        var address = Persisted(Address(), await store.StoreVersionAsync(Address(), content, hash, default));
        Assert.Equal(3, await CountReadRequestsAsync(box, store, address, hash, content));
        Assert.Equal(2, await CountReadRequestsAsync(box, store, address, hash, content));
        var filesBefore = TemporaryDownloadFiles();

        if (superseded)
        {
            box.AddVersion($"{CaseReference}/002 evidence.jpg", Encoding.UTF8.GetBytes("a later version"));
        }
        box.ContentStatus = HttpStatusCode.NotFound;
        var failure = await Assert.ThrowsAsync<FileNotFoundException>(() =>
            store.OpenReadVersionAsync(address, hash, content.Length, default));
        // Box has dropped a version only when the file has moved on from it.
        Assert.Equal(superseded, failure.InnerException is BoxVersionNotHeldException);
        box.ContentStatus = null;

        Assert.Empty(TemporaryDownloadFiles().Except(filesBefore));
        Assert.Equal(3, await CountReadRequestsAsync(box, store, address, hash, content));
    }

    /// <summary>
    /// Box's rate limit on the metadata request retries the whole read once,
    /// metadata and content together. The first attempt's content was already
    /// asked for and is discarded, so it is asked for again, and the retry
    /// serves the file.
    /// </summary>
    [Fact]
    public async Task AThrottledMetadataRequestRetriesTheWholeReadOnce()
    {
        var box = new InMemoryBox();
        box.BindCaseRoot();
        var store = CreateStore(box);
        var content = Encoding.UTF8.GetBytes("throttled metadata");
        var hash = Sha256(content);
        var address = Persisted(Address(), await store.StoreVersionAsync(Address(), content, hash, default));
        var metadataBefore = box.FileMetadataRequestCount;
        var contentBefore = box.ContentRequestCount;
        var filesBefore = TemporaryDownloadFiles();
        box.ThrottleNextMetadataRequests = 1;

        await using (var stream = await store.OpenReadVersionAsync(address, hash, content.Length, default))
        {
            Assert.Equal(content, await ReadAllAsync(stream));
        }

        Assert.Equal(1, box.ThrottledMetadataCount);
        Assert.Equal(2, box.FileMetadataRequestCount - metadataBefore);
        Assert.Equal(2, box.ContentRequestCount - contentBefore);
        Assert.Empty(TemporaryDownloadFiles().Except(filesBefore));
    }

    /// <summary>
    /// The same for the content request: the throttled content is asked for
    /// again and the metadata is asked for again on the retry, because the whole
    /// read is what is retried.
    /// </summary>
    [Fact]
    public async Task AThrottledContentRequestRetriesTheWholeReadOnce()
    {
        var box = new InMemoryBox();
        box.BindCaseRoot();
        var store = CreateStore(box);
        var content = Encoding.UTF8.GetBytes("throttled content");
        var hash = Sha256(content);
        var address = Persisted(Address(), await store.StoreVersionAsync(Address(), content, hash, default));
        var metadataBefore = box.FileMetadataRequestCount;
        var contentBefore = box.ContentRequestCount;
        box.ThrottleNextDownloads = 1;

        await using var stream = await store.OpenReadVersionAsync(address, hash, content.Length, default);

        Assert.Equal(content, await ReadAllAsync(stream));
        Assert.Equal(1, box.ThrottledDownloadCount);
        Assert.Equal(2, box.FileMetadataRequestCount - metadataBefore);
        Assert.Equal(2, box.ContentRequestCount - contentBefore);
    }

    /// <summary>
    /// The read hashes the download as it is written, so the verified copy is
    /// the temporary file itself, handed over with no second copy of the
    /// content: it is there while the caller holds the stream and gone when the
    /// caller disposes it.
    /// </summary>
    [Fact]
    public async Task AVerifiedReadIsTheDownloadedTemporaryFileAndDisposingItDeletesIt()
    {
        var box = new InMemoryBox();
        box.BindCaseRoot();
        var store = CreateStore(box);
        var content = Encoding.UTF8.GetBytes("verified download");
        var hash = Sha256(content);
        var address = Persisted(Address(), await store.StoreVersionAsync(Address(), content, hash, default));
        var filesBefore = TemporaryDownloadFiles();

        var stream = await store.OpenReadVersionAsync(address, hash, content.Length, default);
        try
        {
            Assert.NotEmpty(TemporaryDownloadFiles().Except(filesBefore));
            Assert.Equal(content, await ReadAllAsync(stream));
        }
        finally
        {
            await stream.DisposeAsync();
        }

        Assert.Empty(TemporaryDownloadFiles().Except(filesBefore));
    }

    private static HashSet<string> TemporaryDownloadFiles() =>
        Directory.EnumerateFiles(Path.GetTempPath(), "pegasus-box-version-*.tmp")
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

    private static async Task<int> CountReadRequestsAsync(
        InMemoryBox box,
        BoxDocumentContentStore store,
        ManagedDocumentContentAddress address,
        string hash,
        byte[] content)
    {
        var before = box.RequestCount;
        await using var stream = await store.OpenReadVersionAsync(address, hash, content.Length, default);
        Assert.Equal(content, await ReadAllAsync(stream));
        return box.RequestCount - before;
    }

    /// <summary>
    /// A regenerated document goes into Box as the next version of its
    /// series' file: the same file, a new version, the first file's name kept
    /// while the document's own name is the same, and no file of its own, and
    /// the earlier version still reads as it was (operator, 4 November 2026).
    /// The upload names the file's etag.
    /// </summary>
    [Fact]
    public async Task ARegenerationIsTheNextVersionOfItsSeriesFileAndKeepsItsName()
    {
        var box = new InMemoryBox();
        box.BindCaseRoot();
        var store = CreateStore(box);
        var earlier = Encoding.UTF8.GetBytes("the first report");
        var later = Encoding.UTF8.GetBytes("the regenerated report");
        var first = await store.StoreVersionAsync(
            Address(2, "report.pdf"), earlier, Sha256(earlier), CancellationToken.None);
        var nextAddress = SeriesAddress(3, "report.pdf", first.RemoteId!);

        var next = await store.StoreVersionAsync(nextAddress, later, Sha256(later), CancellationToken.None);

        Assert.Equal(DocumentContentWriteDisposition.Created, next.Disposition);
        Assert.Equal(first.RemoteId, next.RemoteId);
        Assert.NotEqual(first.BoxVersionId, next.BoxVersionId);
        Assert.True(box.PathExists($"{CaseReference}/002 report.pdf"));
        Assert.False(box.PathExists($"{CaseReference}/003 report.pdf"));
        var upload = Assert.Single(box.VersionUploads);
        Assert.Equal("1", upload.IfMatch);
        Assert.Equal("002 report.pdf", upload.Name);
        await using (var read = await store.OpenReadVersionAsync(
            Persisted(Address(2, "report.pdf"), first), Sha256(earlier), earlier.Length, CancellationToken.None))
        {
            Assert.Equal(earlier, await ReadAllAsync(read));
        }
        await using (var read = await store.OpenReadVersionAsync(
            Persisted(nextAddress, next), Sha256(later), later.Length, CancellationToken.None))
        {
            Assert.Equal(later, await ReadAllAsync(read));
        }
    }

    /// <summary>
    /// A regenerated document whose own name differs from its series file's
    /// renames the file with its new version: the file takes the document's
    /// name and number, so Box names it as Case documents do. The earlier version still reads as it was.
    /// </summary>
    [Fact]
    public async Task ARegenerationUnderANewNameRenamesItsSeriesFile()
    {
        var box = new InMemoryBox();
        box.BindCaseRoot();
        var store = CreateStore(box);
        var earlier = Encoding.UTF8.GetBytes("the first report");
        var later = Encoding.UTF8.GetBytes("the renamed report");
        var first = await store.StoreVersionAsync(
            Address(2, "QDOS26001 AB12CDE Repairable report.pdf"), earlier, Sha256(earlier), CancellationToken.None);
        var nextAddress = SeriesAddress(3, "AB12CDE_QDOS26001_AUDIT.pdf", first.RemoteId!);

        var next = await store.StoreVersionAsync(nextAddress, later, Sha256(later), CancellationToken.None);

        Assert.Equal(DocumentContentWriteDisposition.Created, next.Disposition);
        Assert.Equal(first.RemoteId, next.RemoteId);
        Assert.Equal("003 AB12CDE_QDOS26001_AUDIT.pdf", Assert.Single(box.VersionUploads).Name);
        Assert.True(box.PathExists($"{CaseReference}/003 AB12CDE_QDOS26001_AUDIT.pdf"));
        Assert.False(box.PathExists($"{CaseReference}/002 QDOS26001 AB12CDE Repairable report.pdf"));
        await using (var read = await store.OpenReadVersionAsync(
            Persisted(Address(2, "QDOS26001 AB12CDE Repairable report.pdf"), first), Sha256(earlier), earlier.Length,
            CancellationToken.None))
        {
            Assert.Equal(earlier, await ReadAllAsync(read));
        }
        await using (var read = await store.OpenReadVersionAsync(
            Persisted(nextAddress, next), Sha256(later), later.Length, CancellationToken.None))
        {
            Assert.Equal(later, await ReadAllAsync(read));
        }
    }

    /// <summary>
    /// A next version Box took whose answer was lost is found on the retry as
    /// the file's current version holding these bytes, so it is a replay and
    /// Box is not given the same version twice. From a stream as from memory.
    /// </summary>
    [Fact]
    public async Task ANextVersionWhoseAnswerWasLostIsAReplayNotAThirdVersion()
    {
        var box = new InMemoryBox();
        box.BindCaseRoot();
        var store = CreateStore(box);
        var earlier = Encoding.UTF8.GetBytes("the first estimate");
        var later = Encoding.UTF8.GetBytes("the reopened estimate");
        var first = await store.StoreVersionAsync(
            Address(2, "estimate.xml"), earlier, Sha256(earlier), CancellationToken.None);
        var nextAddress = SeriesAddress(3, "estimate.xml", first.RemoteId!);
        box.LoseNextVersionUploadResponse = true;

        await Assert.ThrowsAsync<HttpRequestException>(() => store.StoreVersionAsync(
            nextAddress, later, Sha256(later), CancellationToken.None));
        using var stream = new MemoryStream(later, writable: false);
        var replay = await store.StoreVerifiedStreamAsync(
            nextAddress, stream, later.Length, Sha256(later), CancellationToken.None);

        Assert.Equal(DocumentContentWriteDisposition.Replay, replay.Disposition);
        Assert.Equal(first.RemoteId, replay.RemoteId);
        Assert.Equal(1, box.VersionUploadCount);
        Assert.Equal(0L, stream.Position);
    }

    /// <summary>
    /// A version Box took between the read and the upload makes the upload a
    /// 412. The file is read again and the upload made once more; a second
    /// 412 files nothing and answers Deferred, which leaves the document
    /// pending.
    /// </summary>
    [Fact]
    public async Task AVersionTakenMeanwhileIsReadAgainOnceAndThenLeftPending()
    {
        var box = new InMemoryBox();
        box.BindCaseRoot();
        var store = CreateStore(box);
        var earlier = Encoding.UTF8.GetBytes("the first valuation");
        var first = await store.StoreVersionAsync(
            Address(2, "valuation.pdf"), earlier, Sha256(earlier), CancellationToken.None);
        var later = Encoding.UTF8.GetBytes("the later valuation");
        box.AdvanceBeforeNextVersionUploads = 1;

        var next = await store.StoreVersionAsync(
            SeriesAddress(3, "valuation.pdf", first.RemoteId!), later, Sha256(later), CancellationToken.None);

        Assert.Equal(DocumentContentWriteDisposition.Created, next.Disposition);
        Assert.Collection(
            box.VersionUploads,
            upload => Assert.Equal("1", upload.IfMatch),
            upload => Assert.Equal("2", upload.IfMatch));

        var last = Encoding.UTF8.GetBytes("the last valuation");
        box.AdvanceBeforeNextVersionUploads = 2;
        var deferred = await store.StoreVersionAsync(
            SeriesAddress(4, "valuation.pdf", first.RemoteId!), last, Sha256(last), CancellationToken.None);

        Assert.Equal(DocumentContentWriteDisposition.Deferred, deferred.Disposition);
        Assert.Null(deferred.RemoteId);
        Assert.Null(deferred.BoxVersionId);
        Assert.Equal(4, box.VersionUploadCount);
        Assert.False(box.PathExists($"{CaseReference}/004 valuation.pdf"));
    }

    /// <summary>
    /// A series file that is gone, in the trash or moved out of the Case
    /// folder leaves the regenerated document to be filed as a file of its
    /// own, as before.
    /// </summary>
    [Theory]
    [InlineData("missing")]
    [InlineData("trashed")]
    [InlineData("moved")]
    public async Task ASeriesFileNoLongerLiveInTheFolderLeavesTheDocumentAFileOfItsOwn(string state)
    {
        var box = new InMemoryBox();
        box.BindCaseRoot();
        var store = CreateStore(box);
        var earlier = Encoding.UTF8.GetBytes("the first image pack");
        var first = await store.StoreVersionAsync(
            Address(2, "images.pdf"), earlier, Sha256(earlier), CancellationToken.None);
        var seriesFileId = state == "missing" ? "file-gone" : first.RemoteId!;
        if (state == "trashed")
        {
            box.SetTrashed(first.RemoteId!, trashed: true);
        }
        if (state == "moved")
        {
            box.MoveOutsideApprovedRoot(first.RemoteId!);
        }
        var later = Encoding.UTF8.GetBytes("the regenerated image pack");

        var next = await store.StoreVersionAsync(
            SeriesAddress(3, "images.pdf", seriesFileId), later, Sha256(later), CancellationToken.None);

        Assert.Equal(DocumentContentWriteDisposition.Created, next.Disposition);
        Assert.NotEqual(first.RemoteId, next.RemoteId);
        Assert.True(box.PathExists($"{CaseReference}/003 images.pdf"));
        Assert.Equal(0, box.VersionUploadCount);
    }

    private static ManagedDocumentContentAddress SeriesAddress(int ordinal, string fileName, string seriesFileId) =>
        Address(ordinal, fileName) with
        {
            OccurrenceId = Guid.NewGuid(),
            DocumentId = Guid.NewGuid(),
            VersionId = Guid.NewGuid(),
            SeriesBoxFileId = seriesFileId
        };

    private static BoxDocumentContentStore CreateStore(InMemoryBox box, TimeProvider? clock = null)
    {
        var time = clock ?? TimeProvider.System;
        return new(
            new BoxContentClient(
                BoxCustodyOptions.Create(
                    "https://api.box.com/2.0/",
                    "https://upload.box.com/api/2.0/",
                    ApprovedRootId,
                    BoxConfigJson,
                    "client-secret",
                    "holding-folder"),
                new HttpClient(new InMemoryBoxHandler(box)),
                new StaticAuthorizationHeaderProvider(),
                time,
                TimeProviderMemoryCache.Create(time)));
    }

    private static ManagedDocumentContentAddress Address() =>
        Address(2, "evidence.jpg");

    private static ManagedDocumentContentAddress Address(int ordinal, string fileName) => new(
        CaseId,
        CaseReference,
        CaseRootId,
        OccurrenceId,
        ordinal,
        DocumentId,
        VersionId,
        1,
        fileName,
        "image/jpeg");

    private static ManagedDocumentContentAddress Persisted(
        ManagedDocumentContentAddress address,
        DocumentContentWriteResult write) =>
        address with { BoxFileId = write.RemoteId, BoxVersionId = write.BoxVersionId };

    private static string Sha256(byte[] content) =>
        Convert.ToHexString(SHA256.HashData(content)).ToLowerInvariant();

    private static async Task<byte[]> ReadAllAsync(Stream stream)
    {
        using var buffer = new MemoryStream();
        await stream.CopyToAsync(buffer);
        return buffer.ToArray();
    }

    private sealed class MutableClock : TimeProvider
    {
        private DateTimeOffset now = new(2031, 1, 1, 0, 0, 0, TimeSpan.Zero);

        public override DateTimeOffset GetUtcNow() => now;

        public void Advance(TimeSpan value) => now = now.Add(value);
    }

    private sealed class StaticAuthorizationHeaderProvider : IBoxAuthorizationHeaderProvider
    {
        public Task<string> GetAuthorizationHeaderAsync(CancellationToken cancellationToken) =>
            Task.FromResult("Bearer test-token");

        public Task<bool> RenewIfDueAsync(CancellationToken cancellationToken) =>
            Task.FromResult(false);
    }

    /// <summary>Minimal stateful Box: folders, files, paged listing.</summary>
    private sealed class InMemoryBox
    {
        private sealed record Node(
            string Id,
            string Name,
            string Type,
            string? ParentId,
            string? MediaType = null);

        private readonly Dictionary<string, Node> nodes = new(StringComparer.Ordinal);
        private readonly Dictionary<string, byte[]> fileBytes = new(StringComparer.Ordinal);
        private readonly Dictionary<string, string> currentVersions = new(StringComparer.Ordinal);
        private readonly Dictionary<(string FileId, string VersionId), byte[]> versionBytes = [];
        private readonly Dictionary<string, int> etags = new(StringComparer.Ordinal);
        private readonly Lock gate = new();
        private int nextId;

        public InMemoryBox() =>
            nodes[ApprovedRootId] = new Node(ApprovedRootId, "pegasus", "folder", null);

        public int UploadCount { get; private set; }
        public int DeleteCount { get; private set; }
        public int LargestItemsRequestOffset { get; private set; }
        public int ApprovedRootListingCount { get; private set; }
        /// <summary>
        /// Every Box round trip, whatever it is. The export's cost was
        /// never bytes — it was the number of requests made to move them.
        /// </summary>
        public int RequestCount { get; private set; }
        public string? LoseNextUploadResponseForName { get; set; }

        /// <summary>Every upload of an existing file's next version.</summary>
        public int VersionUploadCount { get; private set; }

        /// <summary>The <c>If-Match</c> and <c>name</c> each next-version upload carried, in order.</summary>
        public List<(string? IfMatch, string? Name)> VersionUploads { get; } = [];

        /// <summary>When set, the next next-version upload is taken but its answer is lost.</summary>
        public bool LoseNextVersionUploadResponse { get; set; }

        /// <summary>
        /// How many of the next next-version uploads find that Box took another
        /// version first: one is added, and the upload is answered 412.
        /// </summary>
        public int AdvanceBeforeNextVersionUploads { get; set; }

        private string EtagOf(string id) => etags.GetValueOrDefault(id, 1).ToString(CultureInfo.InvariantCulture);

        /// <summary>When set, the next upload is refused with a 409 carrying this Box error code.</summary>
        public string? NextUploadConflictCode { get; set; }

        /// <summary>
        /// How many of the next content downloads Box answers with its rate
        /// limit.
        /// </summary>
        public int ThrottleNextDownloads { get; set; }

        /// <summary>How many downloads have been refused that way.</summary>
        public int ThrottledDownloadCount { get; private set; }

        /// <summary>The Retry-After a throttled download carries, if any.</summary>
        public TimeSpan? ThrottleRetryAfter { get; set; }

        /// <summary>How many of the next file-metadata reads Box answers with its rate limit.</summary>
        public int ThrottleNextMetadataRequests { get; set; }

        /// <summary>How many file-metadata reads have been refused that way.</summary>
        public int ThrottledMetadataCount { get; private set; }

        /// <summary>Every file-metadata read a managed read makes, throttled or not.</summary>
        public int FileMetadataRequestCount { get; private set; }

        /// <summary>Every content download, throttled or not.</summary>
        public int ContentRequestCount { get; private set; }

        /// <summary>When set, a file-metadata read is answered with this status alone.</summary>
        public HttpStatusCode? FileMetadataStatus { get; set; }

        /// <summary>When set, a content download is answered with this status alone.</summary>
        public HttpStatusCode? ContentStatus { get; set; }

        /// <summary>
        /// When set, a file-metadata read is not answered until a content download
        /// has been asked for, so only a read that asks for both at once completes.
        /// </summary>
        public bool HoldMetadataUntilContentRequested { get; set; }

        /// <summary>Completes when the first content download reaches Box.</summary>
        public TaskCompletionSource ContentRequested { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        private readonly HashSet<string> trashed = new(StringComparer.Ordinal);

        public void SetTrashed(string id, bool trashed)
        {
            lock (gate)
            {
                if (trashed)
                {
                    this.trashed.Add(id);
                }
                else
                {
                    this.trashed.Remove(id);
                }
            }
        }

        /// <summary>
        /// Moves a folder or a file under a new folder that is not below the
        /// approved root, as someone could in Box itself.
        /// </summary>
        public void MoveOutsideApprovedRoot(string id)
        {
            lock (gate)
            {
                var outside = $"outside-{++nextId}";
                nodes[outside] = new Node(outside, "outside", "folder", null);
                nodes[id] = nodes[id] with { ParentId = outside };
            }
        }

        public string CreateFolderPath(string path)
        {
            var current = ApprovedRootId;
            foreach (var segment in path.Split('/'))
            {
                current = FindChild(current, segment, "folder")?.Id
                    ?? AddFolder(current, segment);
            }
            return current;
        }

        public string AddFolder(string parentId, string name)
        {
            var id = $"folder-{++nextId}";
            nodes[id] = new Node(id, name, "folder", parentId);
            return id;
        }

        public void BindCaseRoot()
        {
            if (FindChild(ApprovedRootId, CaseReference, "folder") is not null)
            {
                return;
            }
            const string root = CaseRootId;
            nodes[root] = new Node(root, CaseReference, "folder", ApprovedRootId);
            var bindingId = $"file-{++nextId}";
            nodes[bindingId] = new Node(
                bindingId, "pegasus-case-binding.json", "file", root, "application/json");
            fileBytes[bindingId] = JsonSerializer.SerializeToUtf8Bytes(new
            {
                schemaVersion = 1,
                caseId = CaseId,
                caseReference = CaseReference
            });
            currentVersions[bindingId] = $"version-{bindingId}";
            versionBytes[(bindingId, currentVersions[bindingId])] = fileBytes[bindingId];
            UploadCount++;
        }

        public bool PathExists(string path)
        {
            var current = ApprovedRootId;
            foreach (var segment in path.Split('/'))
            {
                var child = FindChild(current, segment, "folder") ?? FindChild(current, segment, "file");
                if (child is null)
                {
                    return false;
                }
                current = child.Id;
            }
            return true;
        }

        public void CorruptFile(string path)
        {
            var fileId = RequireByPath(path);
            fileBytes[fileId] = Encoding.UTF8.GetBytes("corrupted");
            versionBytes[(fileId, currentVersions[fileId])] = fileBytes[fileId];
        }

        public string AddVersion(string path, byte[] content) => AddVersionOf(RequireByPath(path), content);

        private string AddVersionOf(string fileId, byte[] content)
        {
            var versionId = $"version-{fileId}-{versionBytes.Keys.Count(key => key.FileId == fileId) + 1}";
            fileBytes[fileId] = content;
            currentVersions[fileId] = versionId;
            versionBytes[(fileId, versionId)] = content;
            etags[fileId] = etags.GetValueOrDefault(fileId, 1) + 1;
            return versionId;
        }

        public void SetMediaType(string path, string mediaType)
        {
            var fileId = RequireByPath(path);
            nodes[fileId] = nodes[fileId] with { MediaType = mediaType };
        }

        // Separate callers' single reads, such as the gallery's tiles, run
        // concurrently up to the read gate of four, so the dictionaries below are
        // reached from several threads at once. The real Box is a server; this
        // one is a Dictionary, and needs saying so.
        public HttpResponseMessage Handle(HttpRequestMessage request)
        {
            lock (gate)
            {
                RequestCount++;
                return HandleCore(request);
            }
        }

        private HttpResponseMessage HandleCore(HttpRequestMessage request)
        {
            var path = request.RequestUri!.AbsolutePath;
            var query = HttpUtility.ParseQueryString(request.RequestUri.Query);

            if (request.Method == HttpMethod.Get && path.StartsWith("/2.0/folders/", StringComparison.Ordinal)
                && path.EndsWith("/items", StringComparison.Ordinal))
            {
                var folderId = path["/2.0/folders/".Length..^"/items".Length];
                if (folderId == ApprovedRootId)
                {
                    ApprovedRootListingCount++;
                }
                var limit = int.Parse(query["limit"] ?? "1000", CultureInfo.InvariantCulture);
                var offset = int.Parse(query["offset"] ?? "0", CultureInfo.InvariantCulture);
                LargestItemsRequestOffset = Math.Max(LargestItemsRequestOffset, offset);
                var children = nodes.Values
                    .Where(node => node.ParentId == folderId)
                    .OrderBy(node => node.Id, StringComparer.Ordinal)
                    .Skip(offset)
                    .Take(limit)
                    .Select(node => new
                    {
                        id = node.Id,
                        name = node.Name,
                        type = node.Type,
                        etag = "1",
                        file_version = node.Type == "file" ? new { id = currentVersions[node.Id] } : null,
                        size = node.Type == "file" ? fileBytes[node.Id].LongLength : (long?)null,
                        content_type = node.MediaType,
                        parent = node.ParentId is null ? null : new { id = node.ParentId }
                    });
                return Json(JsonSerializer.Serialize(new { entries = children }));
            }

            if (IsFileMetadataRead(request.Method, path, query))
            {
                FileMetadataRequestCount++;
                if (ThrottleNextMetadataRequests > 0)
                {
                    ThrottleNextMetadataRequests--;
                    ThrottledMetadataCount++;
                    return new HttpResponseMessage(HttpStatusCode.TooManyRequests)
                    {
                        Content = new StringContent("""{"code":"rate_limit_exceeded"}""")
                    };
                }
                if (FileMetadataStatus is { } metadataStatus)
                {
                    return new HttpResponseMessage(metadataStatus);
                }
            }

            if (request.Method == HttpMethod.Get
                && (path.StartsWith("/2.0/folders/", StringComparison.Ordinal)
                    || path.StartsWith("/2.0/files/", StringComparison.Ordinal))
                && !path.EndsWith("/content", StringComparison.Ordinal))
            {
                var id = path[(path.LastIndexOf('/') + 1)..];
                if (!nodes.TryGetValue(id, out var node))
                {
                    return new HttpResponseMessage(HttpStatusCode.NotFound) { Content = new StringContent("missing") };
                }
                var parent = node.ParentId is null ? null : new { id = node.ParentId };
                return Json(JsonSerializer.Serialize(new
                {
                    id = node.Id,
                    name = node.Name,
                    type = node.Type,
                    etag = EtagOf(node.Id),
                    file_version = node.Type == "file" ? new { id = currentVersions[node.Id] } : null,
                    size = node.Type == "file" ? fileBytes[node.Id].LongLength : (long?)null,
                    content_type = node.MediaType,
                    parent,
                    trashed_at = trashed.Contains(node.Id) ? "2031-01-01T00:00:00Z" : null
                }));
            }

            if (request.Method == HttpMethod.Post && path == "/2.0/folders")
            {
                using var body = JsonDocument.Parse(ReadString(request.Content!));
                var name = body.RootElement.GetProperty("name").GetString()!;
                var parentId = body.RootElement.GetProperty("parent").GetProperty("id").GetString()!;
                var id = AddFolder(parentId, name);
                return Json(JsonSerializer.Serialize(new { id, name, type = "folder", etag = "1" }));
            }

            if (request.Method == HttpMethod.Post
                && path.StartsWith("/api/2.0/files/", StringComparison.Ordinal)
                && path.EndsWith("/content", StringComparison.Ordinal)
                && path != "/api/2.0/files/content")
            {
                var id = path["/api/2.0/files/".Length..^"/content".Length];
                if (!nodes.TryGetValue(id, out var node))
                {
                    return new HttpResponseMessage(HttpStatusCode.NotFound);
                }
                var multipart = Assert.IsType<MultipartFormDataContent>(request.Content);
                using var attributes = JsonDocument.Parse(ReadString(multipart.First(part =>
                    part.Headers.ContentDisposition?.Name?.Trim('"') == "attributes")));
                var ifMatch = request.Headers.TryGetValues("If-Match", out var values) ? values.Single() : null;
                VersionUploadCount++;
                VersionUploads.Add((ifMatch,
                    attributes.RootElement.TryGetProperty("name", out var name) ? name.GetString() : null));
                if (AdvanceBeforeNextVersionUploads > 0)
                {
                    AdvanceBeforeNextVersionUploads--;
                    AddVersionOf(id, Encoding.UTF8.GetBytes($"another version {etags.GetValueOrDefault(id, 1)}"));
                }
                if (ifMatch is not null && ifMatch != EtagOf(id))
                {
                    return new HttpResponseMessage(HttpStatusCode.PreconditionFailed);
                }
                var bytes = multipart.First(part =>
                        part.Headers.ContentDisposition?.Name?.Trim('"') == "file")
                    .ReadAsByteArrayAsync().GetAwaiter().GetResult();
                var versionId = AddVersionOf(id, bytes);
                // A version's name renames the file, as Box does.
                if (attributes.RootElement.TryGetProperty("name", out var renamed)
                    && renamed.GetString() is { Length: > 0 } newName
                    && newName != nodes[id].Name)
                {
                    nodes[id] = nodes[id] with { Name = newName };
                }
                node = nodes[id];
                if (LoseNextVersionUploadResponse)
                {
                    LoseNextVersionUploadResponse = false;
                    return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)
                    {
                        Content = new StringContent("lost version upload response")
                    };
                }
                return Json(JsonSerializer.Serialize(new
                {
                    entries = new[]
                    {
                        new
                        {
                            id,
                            name = node.Name,
                            type = "file",
                            etag = EtagOf(id),
                            file_version = new { id = versionId },
                            parent = new { id = node.ParentId }
                        }
                    }
                }));
            }

            if (request.Method == HttpMethod.Post && path == "/api/2.0/files/content")
            {
                var multipart = Assert.IsType<MultipartFormDataContent>(request.Content);
                var attributes = ReadString(multipart.First(part =>
                    part.Headers.ContentDisposition?.Name?.Trim('"') == "attributes"));
                using var parsed = JsonDocument.Parse(attributes);
                var name = parsed.RootElement.GetProperty("name").GetString()!;
                var parentId = parsed.RootElement.GetProperty("parent").GetProperty("id").GetString()!;
                if (NextUploadConflictCode is { } conflictCode)
                {
                    NextUploadConflictCode = null;
                    return new HttpResponseMessage(HttpStatusCode.Conflict)
                    {
                        Content = new StringContent(
                            JsonSerializer.Serialize(new { code = conflictCode }),
                            Encoding.UTF8,
                            "application/json")
                    };
                }
                if (FindChild(parentId, name, "file") is not null)
                {
                    return new HttpResponseMessage(HttpStatusCode.Conflict)
                    {
                        Content = new StringContent(
                            """{"code":"item_name_in_use"}""",
                            Encoding.UTF8,
                            "application/json")
                    };
                }
                var bytes = multipart.First(part =>
                        part.Headers.ContentDisposition?.Name?.Trim('"') == "file")
                    .ReadAsByteArrayAsync().GetAwaiter().GetResult();
                var mediaType = multipart.First(part =>
                        part.Headers.ContentDisposition?.Name?.Trim('"') == "file")
                    .Headers.ContentType?.MediaType;
                var id = $"file-{++nextId}";
                nodes[id] = new Node(id, name, "file", parentId, mediaType);
                fileBytes[id] = bytes;
                currentVersions[id] = $"version-{id}";
                versionBytes[(id, currentVersions[id])] = bytes;
                UploadCount++;
                if (string.Equals(LoseNextUploadResponseForName, name, StringComparison.Ordinal))
                {
                    LoseNextUploadResponseForName = null;
                    return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)
                    {
                        Content = new StringContent("lost upload response")
                    };
                }
                return Json(JsonSerializer.Serialize(new
                {
                    entries = new[]
                    {
                        new
                        {
                            id,
                            name,
                            type = "file",
                            etag = "1",
                            file_version = new { id = $"version-{id}" },
                            parent = new { id = parentId }
                        }
                    }
                }));
            }

            if (request.Method == HttpMethod.Get && path.StartsWith("/2.0/files/", StringComparison.Ordinal)
                && path.EndsWith("/content", StringComparison.Ordinal))
            {
                ContentRequestCount++;
                if (ContentStatus is { } contentStatus)
                {
                    return new HttpResponseMessage(contentStatus);
                }
                if (ThrottleNextDownloads > 0)
                {
                    ThrottleNextDownloads--;
                    ThrottledDownloadCount++;
                    var throttled = new HttpResponseMessage(HttpStatusCode.TooManyRequests)
                    {
                        Content = new StringContent("""{"code":"rate_limit_exceeded"}""")
                    };
                    if (ThrottleRetryAfter is { } retryAfter)
                    {
                        throttled.Headers.RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(retryAfter);
                    }
                    return throttled;
                }
                var id = path["/2.0/files/".Length..^"/content".Length];
                if (!currentVersions.TryGetValue(id, out var currentVersion))
                {
                    return new HttpResponseMessage(HttpStatusCode.NotFound);
                }
                var versionId = query["version"] ?? currentVersion;
                if (!versionBytes.TryGetValue((id, versionId), out var bytes))
                {
                    return new HttpResponseMessage(HttpStatusCode.NotFound);
                }
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new ByteArrayContent(bytes)
                };
            }

            if (request.Method == HttpMethod.Delete && path.StartsWith("/2.0/files/", StringComparison.Ordinal))
            {
                var id = path["/2.0/files/".Length..];
                nodes.Remove(id);
                fileBytes.Remove(id);
                currentVersions.Remove(id);
                foreach (var key in versionBytes.Keys.Where(key => key.FileId == id).ToArray())
                {
                    versionBytes.Remove(key);
                }
                DeleteCount++;
                return new HttpResponseMessage(HttpStatusCode.NoContent);
            }

            throw new InvalidOperationException($"Unexpected Box request: {request.Method} {request.RequestUri}");
        }

        /// <summary>
        /// The metadata read of one file that a managed read makes, told from the
        /// ancestry walk's lighter read of the same file by the fields it asks for.
        /// </summary>
        public static bool IsFileMetadataRead(
            HttpMethod method,
            string path,
            System.Collections.Specialized.NameValueCollection query) =>
            method == HttpMethod.Get
            && path.StartsWith("/2.0/files/", StringComparison.Ordinal)
            && !path.EndsWith("/content", StringComparison.Ordinal)
            && query["fields"]?.Contains("file_version", StringComparison.Ordinal) == true;

        private Node? FindChild(string parentId, string name, string type) =>
            nodes.Values.SingleOrDefault(node =>
                node.ParentId == parentId && node.Name == name && node.Type == type);

        private string RequireByPath(string path)
        {
            var current = ApprovedRootId;
            foreach (var segment in path.Split('/'))
            {
                current = (FindChild(current, segment, "folder") ?? FindChild(current, segment, "file"))?.Id
                    ?? throw new InvalidOperationException($"Missing Box path segment '{segment}'.");
            }
            return current;
        }

        private static string ReadString(HttpContent content) =>
            content.ReadAsStringAsync().GetAwaiter().GetResult();

        private static HttpResponseMessage Json(string body) =>
            new(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
    }

    private sealed class InMemoryBoxHandler(InMemoryBox box) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path.EndsWith("/content", StringComparison.Ordinal))
            {
                box.ContentRequested.TrySetResult();
            }
            else if (box.HoldMetadataUntilContentRequested
                && InMemoryBox.IsFileMetadataRead(
                    request.Method, path, HttpUtility.ParseQueryString(request.RequestUri.Query)))
            {
                await box.ContentRequested.Task.WaitAsync(TimeSpan.FromSeconds(10), cancellationToken);
            }
            return box.Handle(request);
        }
    }

    private sealed class ChunkedReadStream(byte[] bytes, int maximumReadLength) : Stream
    {
        private int position;
        private bool disposed;

        public int ReadCount { get; private set; }
        public override bool CanRead => !disposed;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => bytes.LongLength;
        public override long Position
        {
            get => position;
            set => throw new NotSupportedException();
        }

        public override void Flush() => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            disposed = true;
            base.Dispose(disposing);
        }

        public override int Read(byte[] buffer, int offset, int count) =>
            ReadAsync(buffer.AsMemory(offset, count), CancellationToken.None).AsTask().GetAwaiter().GetResult();

        public override ValueTask<int> ReadAsync(
            Memory<byte> buffer,
            CancellationToken cancellationToken = default)
        {
            if (position == bytes.Length)
            {
                return ValueTask.FromResult(0);
            }

            var count = Math.Min(Math.Min(buffer.Length, maximumReadLength), bytes.Length - position);
            bytes.AsSpan(position, count).CopyTo(buffer.Span);
            position += count;
            ReadCount++;
            return ValueTask.FromResult(count);
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}

/// <summary>
/// Tests that time the process-wide Box read gate. xUnit runs a collection
/// that disables parallelization after, and apart from, every parallel one.
/// </summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class BoxReadGateSerialTests
{
    public const string Name = "Box read gate";
}
