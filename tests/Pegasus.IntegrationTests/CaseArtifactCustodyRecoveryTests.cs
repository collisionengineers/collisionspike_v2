using System.Data.Common;
using System.Reflection;
using System.Security.Cryptography;
using Azure;
using Azure.Storage.Blobs;
using Azure.Storage.Blobs.Models;
using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Pegasus.Core.Assessment;
using Pegasus.Core.Cases;
using Pegasus.Core.Custody;
using Pegasus.Core.Documents;
using Pegasus.Core.Identity;
using Pegasus.Core.Intake;
using Pegasus.Core.Lifecycle;
using Pegasus.Core.Workflow;
using Pegasus.Infrastructure.Custody;
using Pegasus.Infrastructure.Intake;
using Pegasus.Infrastructure.Persistence;
using Pegasus.IntegrationTests.Support;

namespace Pegasus.IntegrationTests;

public sealed class CaseArtifactCustodyRecoveryTests
{
    [Fact]
    public async Task HoldingCustodyResolvesTheIntakeAssetByItsNFormatGuidAndConfirmsOneBoxFile()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var receiptId = Guid.NewGuid();
        var assetId = Guid.NewGuid();
        var bytes = "holding photo bytes"u8.ToArray();
        var hash = Convert.ToHexString(SHA256.HashData(bytes));
        await using (var db = await database.CreateContextAsync())
        {
            db.Add(new IntakeReceiptEntity
            {
                Id = receiptId,
                SourceFileName = "images.pdf",
                MediaType = "application/pdf",
                SourceLength = bytes.Length,
                SourceHash = hash,
                SourceChannel = "manual_upload",
                ExternalReceiptToken = $"holding:{Guid.NewGuid():N}",
                ReceivedAtUtc = DateTimeOffset.UtcNow,
                ProcessedAtUtc = DateTimeOffset.UtcNow,
                SourceReaderKey = "test",
                SourceReaderVersion = "1",
                Decision = "needs_sorting",
                DecisionReason = "Test.",
                EvidenceJson = "[]",
                FieldsJson = "[]",
                OcrCandidatesJson = "[]"
            });
            db.Add(new IntakeAssetEntity
            {
                Id = assetId,
                IntakeReceiptId = receiptId,
                SourceLabel = "uploaded images.pdf, page 1, image 1",
                FileName = "page-1-image-1.jpg",
                MediaType = "image/jpeg",
                Kind = "embedded_image",
                Disposition = "embedded",
                ContentLength = bytes.Length,
                ContentHash = hash,
                StorageKey = "test/holding-photo"
            });
            await db.SaveChangesAsync();
        }

        await using var scope = database.CreateAsyncScope();
        var factory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>();
        var box = new HoldingBox();
        var client = new BoxContentClient(
            new(
                new Uri("https://api.box.com/2.0/"),
                new Uri("https://upload.box.com/api/2.0/"),
                HoldingBox.RootId,
                "test", "test", "test", "test", "test", "test", HoldingBox.HoldingFolderId),
            new HttpClient(new HoldingBoxHandler(box)),
            new StaticBoxAuthorizationHeaderProvider(),
            TimeProvider.System,
            new MemoryCache(new MemoryCacheOptions()));
        var publisher = new RecordingCachePublisher();
        var custody = new EfCaseArtifactCustody(
            factory,
            new BoxDocumentContentStore(client),
            new MemoryArtifactStore(),
            TimeProvider.System,
            client,
            HoldingBox.HoldingFolderId,
            publisher);
        var request = new CaseArtifactCustodyRequest(
            ActionActor.SystemWorker("intake-processing"),
            null,
            receiptId,
            assetId.ToString("N"),
            $"intake:{receiptId:N}:{assetId:N}",
            "page-1-image-1.jpg",
            "image/jpeg",
            bytes.Length,
            hash,
            new MemoryStream(bytes, writable: false));

        var confirmed = await custody.RetainAsync(request, CancellationToken.None);
        var replay = await custody.RetainAsync(
            request with { Content = new MemoryStream(bytes, writable: false) },
            CancellationToken.None);

        Assert.Equal(CaseArtifactCustodyDisposition.Confirmed, confirmed.Disposition);
        Assert.Equal(("holding-file", "holding-version"),
            (confirmed.BoxFileId, confirmed.BoxVersionId));
        Assert.Equal(1, box.UploadCount);
        Assert.Equal(confirmed.BoxFileId, replay.BoxFileId);

        // The staged bytes were still in hand when Box confirmed the file, so the
        // asset's read-cache copy was published then, once, under the asset. The
        // replay uploaded nothing and published nothing.
        var published = Assert.Single(publisher.Published);
        Assert.Equal(DocumentContentCacheKey.ForIntakeAsset(assetId), published.Key);
        Assert.Equal(bytes, published.Bytes);
        Assert.Equal(hash.ToLowerInvariant(), published.Sha256);
        Assert.Equal(bytes.LongLength, published.ContentLength);
        await using var verify = await database.CreateContextAsync();
        var stored = await verify.Set<IntakeAssetEntity>().SingleAsync(item => item.Id == assetId);
        Assert.Equal("confirmed", stored.CustodyStatus);
        Assert.Equal(confirmed.BoxFileId, stored.BoxFileId);
        Assert.Equal(confirmed.BoxVersionId, stored.BoxVersionId);
        Assert.Equal(HoldingBox.HoldingFolderId, stored.BoxParentFolderId);

        var wrongReceipt = request with
        {
            IntakeReceiptId = Guid.NewGuid(),
            Content = new MemoryStream(bytes, writable: false)
        };
        await Assert.ThrowsAsync<InvalidOperationException>(
            () => custody.RetainAsync(wrongReceipt, CancellationToken.None));
        var changedMetadata = request with
        {
            FileName = "different.jpg",
            Content = new MemoryStream(bytes, writable: false)
        };
        await Assert.ThrowsAsync<InvalidOperationException>(
            () => custody.RetainAsync(changedMetadata, CancellationToken.None));
    }

    /// <summary>
    /// One receipt's holding retention is one batch: the holding folder is
    /// proved once, nothing lists the holding folder, and each created file is
    /// confirmed from the SHA-1 in Box's answer to its upload, so nothing is
    /// downloaded.
    /// </summary>
    [Fact]
    public async Task HoldingCustodyInABatchProvesTheFolderOnceAndDownloadsNothing()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var receiptId = Guid.NewGuid();
        var first = (Id: Guid.NewGuid(), Bytes: "first holding photo"u8.ToArray());
        var second = (Id: Guid.NewGuid(), Bytes: "second holding photo"u8.ToArray());
        await SeedHoldingReceiptAsync(database, receiptId, first, second);
        await using var scope = database.CreateAsyncScope();
        var box = new HoldingBox();
        var custody = HoldingCustody(scope.ServiceProvider, box);

        var results = new List<CaseArtifactCustodyResult>();
        await using (custody.BeginDocumentBatch())
        {
            results.Add(await custody.RetainAsync(
                HoldingRequest(receiptId, first.Id, first.Bytes, "page-1-image-1.jpg"), CancellationToken.None));
            results.Add(await custody.RetainAsync(
                HoldingRequest(receiptId, second.Id, second.Bytes, "page-1-image-2.jpg"), CancellationToken.None));
        }

        Assert.All(results, result => Assert.Equal(CaseArtifactCustodyDisposition.Confirmed, result.Disposition));
        Assert.Equal(
            [
                $"GET /2.0/folders/{HoldingBox.HoldingFolderId}",
                "POST /api/2.0/files/content",
                "POST /api/2.0/files/content"
            ],
            box.Requests);
    }

    /// <summary>
    /// Inside a batch the read-cache publish of a filed file runs beside the
    /// next file's retention, the staged bytes it reads outlive the retention
    /// that staged them, and the batch ends only when the publish has: outside
    /// a batch the call waits for it, as before.
    /// </summary>
    [Fact]
    public async Task ABatchesFilingPublishesRunBesideTheNextRetentionAndTheBatchWaitsForThem()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var receiptId = Guid.NewGuid();
        var first = (Id: Guid.NewGuid(), Bytes: "first held publish photo"u8.ToArray());
        var second = (Id: Guid.NewGuid(), Bytes: "second held publish photo"u8.ToArray());
        await SeedHoldingReceiptAsync(database, receiptId, first, second);
        await using var scope = database.CreateAsyncScope();
        var publisher = new HeldCachePublisher();
        var custody = HoldingCustody(scope.ServiceProvider, new HoldingBox(), publisher);

        var batch = custody.BeginDocumentBatch();
        try
        {
            var retainedFirst = await custody.RetainAsync(
                HoldingRequest(receiptId, first.Id, first.Bytes, "page-1-image-1.jpg"), CancellationToken.None);
            await publisher.FirstStarted.WaitAsync(TimeSpan.FromSeconds(30));
            var retainedSecond = await custody.RetainAsync(
                HoldingRequest(receiptId, second.Id, second.Bytes, "page-1-image-2.jpg"), CancellationToken.None);

            Assert.Equal(CaseArtifactCustodyDisposition.Confirmed, retainedFirst.Disposition);
            Assert.Equal(CaseArtifactCustodyDisposition.Confirmed, retainedSecond.Disposition);
            Assert.Empty(publisher.Published);
            var ending = batch.DisposeAsync().AsTask();
            Assert.False(ending.IsCompleted);

            publisher.Release();
            await ending.WaitAsync(TimeSpan.FromSeconds(30));
        }
        finally
        {
            publisher.Release();
            await batch.DisposeAsync();
        }

        byte[][] expected = [first.Bytes, second.Bytes];
        Assert.Equal(expected, publisher.Published.OrderBy(copy => copy.Length).ToArray());
    }

    /// <summary>
    /// Box's own answer settles a holding upload: a name already holding the
    /// same bytes (409) is confirmed from that file once its bytes are read
    /// back, and a throttled upload (429) is tried again and confirmed.
    /// </summary>
    [Theory]
    [InlineData("conflict")]
    [InlineData("throttled")]
    public async Task HoldingCustodyIsConfirmedFromBoxsOwnAnswer(string answer)
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var receiptId = Guid.NewGuid();
        var asset = (Id: Guid.NewGuid(), Bytes: "holding photo Box answered"u8.ToArray());
        await SeedHoldingReceiptAsync(database, receiptId, asset);
        await using var scope = database.CreateAsyncScope();
        var box = new HoldingBox
        {
            NameAlreadyInUse = answer == "conflict",
            ThrottledUploads = answer == "throttled" ? 1 : 0
        };
        var custody = HoldingCustody(scope.ServiceProvider, box);

        var result = await custody.RetainAsync(
            HoldingRequest(receiptId, asset.Id, asset.Bytes, "page-1-image-1.jpg"), CancellationToken.None);

        Assert.Equal(CaseArtifactCustodyDisposition.Confirmed, result.Disposition);
        Assert.Equal(("holding-file", "holding-version"), (result.BoxFileId, result.BoxVersionId));
        Assert.Equal(
            answer == "throttled" ? 2 : 1,
            box.Requests.Count(request => request.StartsWith("POST ", StringComparison.Ordinal)));
        // Only the conflict looks the name up, to find the file Box says holds it.
        Assert.Equal(
            answer == "conflict",
            box.Requests.Contains($"GET /2.0/folders/{HoldingBox.HoldingFolderId}/items"));
        // Only the conflict downloads: it reads the file Box says holds the name.
        Assert.Equal(answer == "conflict", box.Requests.Contains("GET /2.0/files/holding-file/content"));
        await using var verify = await database.CreateContextAsync();
        var stored = await verify.Set<IntakeAssetEntity>().SingleAsync(item => item.Id == asset.Id);
        Assert.Equal("confirmed", stored.CustodyStatus);
        Assert.Equal("holding-file", stored.BoxFileId);
    }

    /// <summary>
    /// A created holding file is confirmed only on Box's own SHA-1 of the
    /// bytes: one that differs from the staged bytes' (<c>differs</c>), or none
    /// at all (<c>omitted</c>), fails custody. The asset stays unconfirmed,
    /// nothing is published to the read cache, and Box is asked for no
    /// download to settle it.
    /// </summary>
    [Theory]
    [InlineData("differs")]
    [InlineData("omitted")]
    public async Task HoldingCustodyIsNotConfirmedWithoutBoxsMatchingSha1(string answer)
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var receiptId = Guid.NewGuid();
        var asset = (Id: Guid.NewGuid(), Bytes: "holding photo Box summed wrongly"u8.ToArray());
        await SeedHoldingReceiptAsync(database, receiptId, asset);
        await using var scope = database.CreateAsyncScope();
        var box = new HoldingBox
        {
            ReportsAWrongSha1 = answer == "differs",
            OmitsSha1 = answer == "omitted"
        };
        var publisher = new RecordingCachePublisher();
        var custody = HoldingCustody(scope.ServiceProvider, box, publisher);

        await Assert.ThrowsAsync<InvalidDataException>(() => custody.RetainAsync(
            HoldingRequest(receiptId, asset.Id, asset.Bytes, "page-1-image-1.jpg"), CancellationToken.None));

        Assert.Equal(
            [$"GET /2.0/folders/{HoldingBox.HoldingFolderId}", "POST /api/2.0/files/content"],
            box.Requests);
        Assert.Empty(publisher.Published);
        await using var verify = await database.CreateContextAsync();
        var stored = await verify.Set<IntakeAssetEntity>().SingleAsync(item => item.Id == asset.Id);
        Assert.NotEqual("confirmed", stored.CustodyStatus);
    }

    /// <summary>
    /// Bytes read from the intake store's own content-addressed copy keep that
    /// copy as the pending copy, so the quarantine store is not written again;
    /// any other key is stored as before.
    /// </summary>
    [Fact]
    public async Task AnAdoptedStorageKeySkipsTheQuarantineStore()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var caseId = await SeedCaseAsync(database);
        await using var scope = database.CreateAsyncScope();
        var factory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>();
        var quarantine = new MemoryArtifactStore();
        var custody = new EfCaseArtifactCustody(
            factory, new SuccessfulContentStore(), quarantine, TimeProvider.System);
        var actor = ActionActor.Staff(Guid.NewGuid(), [StaffRole.Engineer]);
        var adopted = ArtifactRequest(actor, caseId, "read from the intake store"u8.ToArray());

        var result = await custody.RetainAsync(
            adopted with { RetainedStorageKey = $"test/{adopted.Sha256}" }, default);

        Assert.Equal(CaseArtifactCustodyDisposition.Confirmed, result.Disposition);
        Assert.Equal(0, quarantine.StoreCount);

        var elsewhere = ArtifactRequest(actor, caseId, "read from somewhere else"u8.ToArray());
        await custody.RetainAsync(elsewhere with { RetainedStorageKey = "elsewhere/copy" }, default);
        Assert.Equal(1, quarantine.StoreCount);
    }

    /// <summary>One needs-sorting receipt holding the given photographs, named page-1-image-1.jpg onwards.</summary>
    private static async Task SeedHoldingReceiptAsync(
        LocalDbTestDatabase database,
        Guid receiptId,
        params (Guid Id, byte[] Bytes)[] assets)
    {
        await using var db = await database.CreateContextAsync();
        db.Add(new IntakeReceiptEntity
        {
            Id = receiptId,
            SourceFileName = "images.pdf",
            MediaType = "application/pdf",
            SourceLength = 1,
            SourceHash = new string('0', 64),
            SourceChannel = "manual_upload",
            ExternalReceiptToken = $"holding:{Guid.NewGuid():N}",
            ReceivedAtUtc = DateTimeOffset.UtcNow,
            ProcessedAtUtc = DateTimeOffset.UtcNow,
            SourceReaderKey = "test",
            SourceReaderVersion = "1",
            Decision = "needs_sorting",
            DecisionReason = "Test.",
            EvidenceJson = "[]",
            FieldsJson = "[]",
            OcrCandidatesJson = "[]"
        });
        for (var index = 0; index < assets.Length; index++)
        {
            db.Add(new IntakeAssetEntity
            {
                Id = assets[index].Id,
                IntakeReceiptId = receiptId,
                SourceLabel = $"uploaded images.pdf, page 1, image {index + 1}",
                FileName = $"page-1-image-{index + 1}.jpg",
                MediaType = "image/jpeg",
                Kind = "embedded_image",
                Disposition = "embedded",
                ContentLength = assets[index].Bytes.Length,
                ContentHash = Convert.ToHexString(SHA256.HashData(assets[index].Bytes)),
                StorageKey = $"test/holding-photo-{index + 1}"
            });
        }
        await db.SaveChangesAsync();
    }

    private static EfCaseArtifactCustody HoldingCustody(
        IServiceProvider services,
        HoldingBox box,
        IDocumentContentCachePublisher? publisher = null)
    {
        var client = new BoxContentClient(
            new(
                new Uri("https://api.box.com/2.0/"),
                new Uri("https://upload.box.com/api/2.0/"),
                HoldingBox.RootId,
                "test", "test", "test", "test", "test", "test", HoldingBox.HoldingFolderId),
            new HttpClient(new HoldingBoxHandler(box)),
            new StaticBoxAuthorizationHeaderProvider(),
            TimeProvider.System,
            new MemoryCache(new MemoryCacheOptions()));
        return new EfCaseArtifactCustody(
            services.GetRequiredService<IDbContextFactory<PegasusDbContext>>(),
            new BoxDocumentContentStore(client),
            new MemoryArtifactStore(),
            TimeProvider.System,
            client,
            HoldingBox.HoldingFolderId,
            publisher);
    }

    private static CaseArtifactCustodyRequest HoldingRequest(
        Guid receiptId, Guid assetId, byte[] bytes, string fileName) => new(
        ActionActor.SystemWorker("intake-processing"),
        null,
        receiptId,
        assetId.ToString("N"),
        $"intake:{receiptId:N}:{assetId:N}",
        fileName,
        "image/jpeg",
        bytes.Length,
        Convert.ToHexString(SHA256.HashData(bytes)),
        new MemoryStream(bytes, writable: false));

    [Fact]
    public async Task IntakeAssetRetentionClaimsOnceAndKeepsConfirmedContentIdentity()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var receiptId = Guid.NewGuid();
        var assetId = Guid.NewGuid();
        var failedAssetId = Guid.NewGuid();
        var bytes = "intake image bytes"u8.ToArray();
        var hash = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
        var operationKey = IncomingArtifactOperationKey.ForIntake(receiptId, assetId);
        await using (var db = await database.CreateContextAsync())
        {
            db.Add(new IntakeReceiptEntity
            {
                Id = receiptId,
                SourceFileName = "images.pdf",
                MediaType = "application/pdf",
                SourceLength = bytes.Length,
                SourceHash = hash,
                SourceChannel = "manual_upload",
                ExternalReceiptToken = $"holding:{Guid.NewGuid():N}",
                ReceivedAtUtc = DateTimeOffset.UtcNow,
                ProcessedAtUtc = DateTimeOffset.UtcNow,
                SourceReaderKey = "test",
                SourceReaderVersion = "1",
                Decision = "needs_sorting",
                DecisionReason = "Test.",
                EvidenceJson = "[]",
                FieldsJson = "[]",
                OcrCandidatesJson = "[]"
            });
            db.Add(new IntakeAssetEntity
            {
                Id = assetId,
                IntakeReceiptId = receiptId,
                SourceLabel = "uploaded images.pdf, page 1, image 1",
                FileName = "page-1-image-1.jpg",
                MediaType = "image/jpeg",
                Kind = "embedded_image",
                Disposition = "embedded",
                ContentLength = bytes.Length,
                ContentHash = hash,
                StorageKey = "test/holding-photo"
            });
            db.Add(new IntakeAssetEntity
            {
                Id = failedAssetId,
                IntakeReceiptId = receiptId,
                SourceLabel = "uploaded images.pdf, page 1, image 2",
                FileName = "page-1-image-2.jpg",
                MediaType = "image/jpeg",
                Kind = "embedded_image",
                Disposition = "embedded",
                ContentLength = bytes.Length,
                ContentHash = hash,
                StorageKey = "test/holding-photo-2"
            });
            await db.SaveChangesAsync();
        }

        await using var scope = database.CreateAsyncScope();
        var contextFactory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>();
        var winner = new EfIncomingArtifactRetentionStore(contextFactory);
        var contender = new EfIncomingArtifactRetentionStore(contextFactory);
        var wrongReceiptKey = IncomingArtifactOperationKey.ForIntake(Guid.NewGuid(), assetId);

        Assert.Null(await winner.FindAsync(wrongReceiptKey, CancellationToken.None));
        Assert.False(await winner.TryClaimHandOverAsync(wrongReceiptKey, CancellationToken.None));
        await Assert.ThrowsAsync<ArgumentException>(
            () => winner.FindAsync($"public-upload:{receiptId:N}:{assetId:N}", CancellationToken.None));

        var claims = await Task.WhenAll(
            winner.TryClaimHandOverAsync(operationKey, CancellationToken.None),
            contender.TryClaimHandOverAsync(operationKey, CancellationToken.None));
        Assert.Equal(1, claims.Count(claim => claim));
        Assert.Equal(1, claims.Count(claim => !claim));

        var claimed = await winner.FindAsync(operationKey, CancellationToken.None);
        Assert.NotNull(claimed);
        Assert.Equal(IncomingArtifactCustodyState.Unknown, claimed.State);
        Assert.Equal(hash, claimed.Sha256);
        Assert.Equal(bytes.Length, claimed.ContentLength);

        await winner.RecordAsync(new(
            assetId,
            operationKey,
            IncomingArtifactCustodyState.Pending,
            Sha256: hash,
            ContentLength: bytes.Length), CancellationToken.None);
        var pending = await winner.FindAsync(operationKey, CancellationToken.None);
        Assert.NotNull(pending);
        Assert.Equal(IncomingArtifactCustodyState.Pending, pending.State);

        await winner.RecordAsync(new(
            assetId,
            operationKey,
            IncomingArtifactCustodyState.Confirmed,
            BoxFileId: "intake-file",
            BoxVersionId: "intake-version",
            Sha256: hash,
            ContentLength: bytes.Length), CancellationToken.None);
        await contender.RecordAsync(new(
            assetId,
            operationKey,
            IncomingArtifactCustodyState.Pending,
            BoxFileId: "late-file",
            BoxVersionId: "late-version",
            Sha256: new string('f', 64),
            ContentLength: bytes.Length + 1), CancellationToken.None);

        var confirmed = await winner.FindAsync(operationKey, CancellationToken.None);
        Assert.NotNull(confirmed);
        Assert.True(confirmed.IsConfirmed);
        Assert.Equal("intake-file", confirmed.BoxFileId);
        Assert.Equal("intake-version", confirmed.BoxVersionId);
        Assert.Equal(hash, confirmed.Sha256);
        Assert.Equal(bytes.Length, confirmed.ContentLength);

        var failedKey = IncomingArtifactOperationKey.ForIntake(receiptId, failedAssetId);
        await winner.RecordAsync(new(
            failedAssetId,
            failedKey,
            IncomingArtifactCustodyState.Failed,
            Sha256: hash,
            ContentLength: bytes.Length), CancellationToken.None);
        var failed = await winner.FindAsync(failedKey, CancellationToken.None);
        Assert.NotNull(failed);
        Assert.Equal(IncomingArtifactCustodyState.Failed, failed.State);
        Assert.Null(failed.BoxFileId);
        Assert.Null(failed.BoxVersionId);
    }

    [Fact]
    public async Task LocalLogicalReaderRejectsWrongReceiptCaseHashAndLengthBeforeReadingContent()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var caseId = await SeedCaseAsync(database);
        Guid receiptId;
        var assetId = Guid.NewGuid();
        await using (var db = await database.CreateContextAsync())
        {
            receiptId = await db.Cases.Where(value => value.Id == caseId)
                .Select(value => value.OriginIntakeReceiptId)
                .SingleAsync()
                ?? throw new InvalidOperationException("The seeded Case has no origin receipt.");
            db.Add(new IntakeAssetEntity
            {
                Id = assetId,
                IntakeReceiptId = receiptId,
                SourceLabel = "source",
                FileName = "source.eml",
                MediaType = "message/rfc822",
                Kind = "source",
                Disposition = "source",
                ContentLength = 3,
                ContentHash = Convert.ToHexString(SHA256.HashData("abc"u8)).ToLowerInvariant(),
                StorageKey = "not-read"
            });
            await db.SaveChangesAsync();
        }
        await using var scope = database.CreateAsyncScope();
        var factory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>();
        var artifacts = new CountingArtifactStore("abc"u8.ToArray());
        var reader = new LocalLogicalDocumentVersionReader(
            factory,
            new FailFirstContentStore(),
            artifacts);
        var actor = ActionActor.Staff(Guid.NewGuid(), [StaffRole.Engineer]);
        var hash = Convert.ToHexString(SHA256.HashData("abc"u8)).ToLowerInvariant();

        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => reader.OpenAsync(
            new(actor, null, null, assetId, Guid.NewGuid(), receiptId, hash, 3),
            CancellationToken.None));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => reader.OpenAsync(
            new(actor, null, null, assetId, caseId, Guid.NewGuid(), hash, 3),
            CancellationToken.None));
        await Assert.ThrowsAsync<InvalidDataException>(() => reader.OpenAsync(
            new(actor, null, null, assetId, caseId, receiptId, new string('a', 64), 3),
            CancellationToken.None));
        await Assert.ThrowsAsync<InvalidDataException>(() => reader.OpenAsync(
            new(actor, null, null, assetId, caseId, receiptId, hash, 4),
            CancellationToken.None));

        Assert.Equal(0, artifacts.ReadCount);

        var worker = ActionActor.SystemWorker("intake-processing");
        await using (var content = await reader.OpenAsync(
            new(worker, null, null, assetId, caseId, receiptId, hash, 3),
            CancellationToken.None))
        {
            var bytes = new byte[3];
            await content.Content.ReadExactlyAsync(bytes);
            Assert.Equal("abc"u8.ToArray(), bytes);
        }
        Assert.Equal(1, artifacts.ReadCount);

        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => reader.OpenAsync(
            new(worker, null, null, assetId, Guid.NewGuid(), receiptId, hash, 3),
            CancellationToken.None));
        await Assert.ThrowsAsync<StaffAuthorizationException>(() => reader.OpenAsync(
            new(ActionActor.Principal(Guid.NewGuid()), null, null, assetId, caseId, receiptId, hash, 3),
            CancellationToken.None));
        Assert.Equal(1, artifacts.ReadCount);
    }

    [Fact]
    public async Task FailedWriteLeavesOnePendingIntentAndReplayUsesTheSameVersionIdentity()
    {
        var root = Path.Combine(Path.GetTempPath(), "Pegasus.ArtifactRecovery", Guid.NewGuid().ToString("N"));
        try
        {
            await using var database = await LocalDbTestDatabase.CreateAsync(
                localArtifactRootFactory: _ => root);
            var caseId = await SeedCaseAsync(database);
            await using var scope = database.CreateAsyncScope();
            var factory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>();
            var intake = scope.ServiceProvider.GetRequiredService<IIntakeArtifactStore>();
            var quarantine = scope.ServiceProvider.GetRequiredService<IIntakeQuarantineArtifactStore>();
            var content = "generated report bytes"u8.ToArray();
            var hash = Convert.ToHexString(SHA256.HashData(content)).ToLowerInvariant();
            var store = new FailFirstContentStore();
            var custody = new EfCaseArtifactCustody(
                factory, store, quarantine, TimeProvider.System);
            var actor = ActionActor.Staff(Guid.NewGuid(), [StaffRole.Engineer]);
            var request = new CaseArtifactCustodyRequest(
                actor,
                caseId,
                null,
                "report-generation:17",
                "artifact-operation:17",
                "report.pdf",
                "application/pdf",
                content.LongLength,
                hash,
                new MemoryStream(content, writable: false));

            await Assert.ThrowsAsync<IOException>(
                () => custody.RetainAsync(request, CancellationToken.None));
            Guid pendingDocumentId;
            Guid pendingVersionId;
            Guid pendingOccurrenceId;
            await using (var db = await database.CreateContextAsync())
            {
                var pending = await db.Set<DocumentVersionEntity>().SingleAsync();
                pendingDocumentId = pending.DocumentId;
                pendingVersionId = pending.Id;
                Assert.Equal(DocumentCustodyStatus.Pending, pending.CustodyStatus);
                pendingOccurrenceId = (await db.Set<DocumentOccurrenceEntity>().SingleAsync()).Id;
                Assert.Equal(0, (await db.CaseWorkflows.SingleAsync()).Version);
            }

            // The provider result was lost, but the accepted Pending intent is
            // discoverable by the caller's original key without re-offering bytes.
            var recoveredPending = await custody.FindByOperationKeyAsync(
                actor, caseId, request.OperationKey, CancellationToken.None);
            Assert.NotNull(recoveredPending);
            Assert.Equal(CaseArtifactCustodyDisposition.Pending, recoveredPending!.Disposition);
            Assert.Equal(pendingVersionId, recoveredPending.VersionId);
            Assert.Equal(pendingDocumentId, recoveredPending.DocumentId);
            Assert.Equal(pendingOccurrenceId, recoveredPending.OccurrenceId);
            Assert.Equal(hash, recoveredPending.Sha256, ignoreCase: true);
            Assert.Equal(content.LongLength, recoveredPending.ContentLength);

            var restarted = new ReconcilePendingArtifactCustody(factory, store, intake, PastInlineFilingGrace());
            var replay = await restarted.ExecuteAsync(10, CancellationToken.None);

            Assert.Equal(1, replay.Confirmed);
            Assert.Equal(2, store.Addresses.Count);
            Assert.All(store.Addresses, address => Assert.Equal(pendingVersionId, address.VersionId));
            await using (var db = await database.CreateContextAsync())
            {
                Assert.Single(await db.Set<DocumentVersionEntity>().ToArrayAsync());
                Assert.Single(await db.Set<DocumentOccurrenceEntity>().ToArrayAsync());
                Assert.Equal(
                    DocumentCustodyStatus.Confirmed,
                    (await db.Set<DocumentVersionEntity>().SingleAsync()).CustodyStatus);
                Assert.Null((await db.Set<DocumentVersionEntity>().SingleAsync()).PendingContentStorageKey);
                // Custody confirms source evidence without consuming a staff edit.
                Assert.Equal(0, (await db.CaseWorkflows.SingleAsync()).Version);
                var confirmed = await db.Set<DocumentVersionEntity>().SingleAsync();
                confirmed.IsLogicallyRemoved = true;
                await db.SaveChangesAsync();
                await Assert.ThrowsAsync<FileNotFoundException>(() => custody.GetAsync(
                    actor, caseId, confirmed.DocumentId, confirmed.Id, pendingOccurrenceId, default));
            }
            await Assert.ThrowsAsync<FileNotFoundException>(() => custody.RetainAsync(
                request with { Content = new MemoryStream(content, writable: false) }, default));
        }
        finally
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }

    /// <summary>
    /// A regenerated document names its series, and custody files it into the
    /// Box file of the newest filed document of that series in the Case, inline
    /// and on reconciliation alike. Another series, or none, is a file of its
    /// own, and a version filed late never becomes the current version over a
    /// newer one of its series (operator, 4 November 2026).
    /// </summary>
    [Fact]
    public async Task ARegeneratedDocumentIsFiledIntoItsSeriesBoxFile()
    {
        var root = Path.Combine(Path.GetTempPath(), "Pegasus.ArtifactSeries", Guid.NewGuid().ToString("N"));
        try
        {
            await using var database = await LocalDbTestDatabase.CreateAsync(
                localArtifactRootFactory: _ => root);
            var caseId = await SeedCaseAsync(database);
            await using var scope = database.CreateAsyncScope();
            var factory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>();
            var intake = scope.ServiceProvider.GetRequiredService<IIntakeArtifactStore>();
            var quarantine = scope.ServiceProvider.GetRequiredService<IIntakeQuarantineArtifactStore>();
            var store = new SeriesRecordingContentStore();
            var custody = new EfCaseArtifactCustody(factory, store, quarantine, TimeProvider.System);
            var actor = ActionActor.Staff(Guid.NewGuid(), [StaffRole.Engineer]);
            const string Series = "case-report:work:AssessmentReport";
            CaseArtifactCustodyRequest Request(string key, string? series)
            {
                var content = Encoding.UTF8.GetBytes($"report {key}");
                return new(
                    actor, caseId, null, key, $"operation:{key}", "report.pdf", "application/pdf",
                    content.LongLength, Convert.ToHexStringLower(SHA256.HashData(content)),
                    new MemoryStream(content, writable: false), SeriesIdentity: series);
            }

            var first = await custody.RetainAsync(Request("first", Series), default);
            var second = await custody.RetainAsync(Request("second", Series), default);
            await custody.RetainAsync(Request("fee-note", "case-report:work:FeeNote"), default);
            await custody.RetainAsync(Request("unrelated", null), default);

            Assert.Null(store.Addresses[0].SeriesBoxFileId);
            Assert.Equal(first.BoxFileId, store.Addresses[1].SeriesBoxFileId);
            Assert.Equal(first.BoxFileId, second.BoxFileId);
            Assert.NotEqual(first.BoxVersionId, second.BoxVersionId);
            Assert.Null(store.Addresses[2].SeriesBoxFileId);
            Assert.Null(store.Addresses[3].SeriesBoxFileId);

            // Box is unreachable for the third; the fourth files at once; the
            // third is then filed by reconciliation as a file of its own.
            store.FailNext = 1;
            await Assert.ThrowsAsync<IOException>(() => custody.RetainAsync(Request("third", Series), default));
            var fourth = await custody.RetainAsync(Request("fourth", Series), default);
            Assert.Equal(first.BoxFileId, store.Addresses[^1].SeriesBoxFileId);
            Assert.Equal(first.BoxFileId, fourth.BoxFileId);

            var reconciled = await new ReconcilePendingArtifactCustody(
                factory, store, intake, PastInlineFilingGrace()).ExecuteAsync(10, default);

            Assert.Equal(1, reconciled.Confirmed);
            Assert.Null(store.Addresses[^1].SeriesBoxFileId);

            // A pending filing whose series has no newer filed version goes
            // into the series file when reconciliation files it.
            store.FailNext = 1;
            await Assert.ThrowsAsync<IOException>(() => custody.RetainAsync(Request("fifth", Series), default));
            reconciled = await new ReconcilePendingArtifactCustody(
                factory, store, intake, PastInlineFilingGrace()).ExecuteAsync(10, default);

            Assert.Equal(1, reconciled.Confirmed);
            Assert.Equal(first.BoxFileId, store.Addresses[^1].SeriesBoxFileId);
            await using var db = await database.CreateContextAsync();
            Assert.Equal(
                5,
                await db.Set<CaseDocumentEntity>().CountAsync(document => document.SeriesIdentity == Series));
        }
        finally
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }

    /// <summary>
    /// Reconciliation never files an older version of a series over a newer
    /// one still pending: the older is filed as a file of its own. The
    /// newer is then filed into the newest filed file of its series, which is
    /// by now the older one's own, since the sweep files the oldest first.
    /// </summary>
    [Fact]
    public async Task ALateVersionIsFiledAsAFileOfItsOwnWhenANewerOneOfItsSeriesIsStillPending()
    {
        var root = Path.Combine(Path.GetTempPath(), "Pegasus.ArtifactSeries", Guid.NewGuid().ToString("N"));
        try
        {
            await using var database = await LocalDbTestDatabase.CreateAsync(
                localArtifactRootFactory: _ => root);
            var caseId = await SeedCaseAsync(database);
            await using var scope = database.CreateAsyncScope();
            var factory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>();
            var intake = scope.ServiceProvider.GetRequiredService<IIntakeArtifactStore>();
            var quarantine = scope.ServiceProvider.GetRequiredService<IIntakeQuarantineArtifactStore>();
            var store = new SeriesRecordingContentStore();
            var custody = new EfCaseArtifactCustody(factory, store, quarantine, TimeProvider.System);
            var actor = ActionActor.Staff(Guid.NewGuid(), [StaffRole.Engineer]);
            const string Series = "case-report:work:AssessmentReport";
            CaseArtifactCustodyRequest Request(string key)
            {
                var content = Encoding.UTF8.GetBytes($"report {key}");
                return new(
                    actor, caseId, null, key, $"operation:{key}", "report.pdf", "application/pdf",
                    content.LongLength, Convert.ToHexStringLower(SHA256.HashData(content)),
                    new MemoryStream(content, writable: false), SeriesIdentity: Series);
            }
            var first = await custody.RetainAsync(Request("first"), default);
            // Box is unreachable for the next two, so both stay pending.
            store.FailNext = 2;
            await Assert.ThrowsAsync<IOException>(() => custody.RetainAsync(Request("second"), default));
            await Assert.ThrowsAsync<IOException>(() => custody.RetainAsync(Request("third"), default));
            Assert.All(store.Addresses.Skip(1), address => Assert.Equal(first.BoxFileId, address.SeriesBoxFileId));
            Guid second, third;
            await using (var db = await database.CreateContextAsync())
            {
                var versions = await db.Set<DocumentOccurrenceEntity>()
                    .Where(value => value.OperationKey == "operation:second" || value.OperationKey == "operation:third")
                    .ToDictionaryAsync(value => value.OperationKey, value => value.VersionId);
                (second, third) = (versions["operation:second"], versions["operation:third"]);
            }
            var inline = store.Addresses.Count;

            var reconciled = await new ReconcilePendingArtifactCustody(
                factory, store, intake, PastInlineFilingGrace()).ExecuteAsync(10, default);

            Assert.Equal(2, reconciled.Confirmed);
            var filed = store.Addresses.Skip(inline).ToDictionary(address => address.VersionId);
            Assert.Equal(2, filed.Count);
            Assert.Null(filed[second].SeriesBoxFileId);
            Assert.Equal($"box-file-{second:N}", filed[third].SeriesBoxFileId);
        }
        finally
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }

    /// <summary>
    /// A series file that took another version during the upload twice over
    /// files nothing: the member of staff is answered Pending and the version
    /// stays pending with its pending copy. A sweep that meets the same
    /// leaves it pending and says why; a later sweep files it into the series
    /// file.
    /// </summary>
    [Fact]
    public async Task ASeriesFileTakenTwiceDuringTheUploadLeavesTheVersionPendingUntilASweepFilesIt()
    {
        var root = Path.Combine(Path.GetTempPath(), "Pegasus.ArtifactSeries", Guid.NewGuid().ToString("N"));
        try
        {
            await using var database = await LocalDbTestDatabase.CreateAsync(
                localArtifactRootFactory: _ => root);
            var caseId = await SeedCaseAsync(database);
            await using var scope = database.CreateAsyncScope();
            var factory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>();
            var intake = scope.ServiceProvider.GetRequiredService<IIntakeArtifactStore>();
            var quarantine = scope.ServiceProvider.GetRequiredService<IIntakeQuarantineArtifactStore>();
            var store = new SeriesRecordingContentStore();
            var custody = new EfCaseArtifactCustody(factory, store, quarantine, TimeProvider.System);
            var actor = ActionActor.Staff(Guid.NewGuid(), [StaffRole.Engineer]);
            const string Series = "case-report:work:AssessmentReport";
            CaseArtifactCustodyRequest Request(string key)
            {
                var content = Encoding.UTF8.GetBytes($"report {key}");
                return new(
                    actor, caseId, null, key, $"operation:{key}", "report.pdf", "application/pdf",
                    content.LongLength, Convert.ToHexStringLower(SHA256.HashData(content)),
                    new MemoryStream(content, writable: false), SeriesIdentity: Series);
            }
            var first = await custody.RetainAsync(Request("first"), default);
            store.DeferNext = 1;

            var deferred = await custody.RetainAsync(Request("second"), default);

            Assert.Equal(CaseArtifactCustodyDisposition.Pending, deferred.Disposition);
            Assert.Equal("case_custody_pending", deferred.FailureCode);
            Assert.Null(deferred.BoxFileId);
            Assert.Equal(first.BoxFileId, store.Addresses[^1].SeriesBoxFileId);
            var versionId = deferred.VersionId!.Value;
            await using (var db = await database.CreateContextAsync())
            {
                var version = await db.Set<DocumentVersionEntity>().SingleAsync(value => value.Id == versionId);
                Assert.Equal(DocumentCustodyStatus.Pending, version.CustodyStatus);
                Assert.NotNull(version.PendingContentStorageKey);
                Assert.Equal(deferred.PendingContentStorageKey, version.PendingContentStorageKey);
                Assert.Null(version.BoxFileId);
            }

            store.DeferNext = 1;
            var contended = await new ReconcilePendingArtifactCustody(
                factory, store, intake, PastInlineFilingGrace()).ExecuteAsync(10, default);

            Assert.Equal((0, 1, 0), (contended.Confirmed, contended.Retained, contended.Failures));
            var aggregateId = versionId.ToString();
            await using (var db = await database.CreateContextAsync())
            {
                Assert.Equal(
                    DocumentCustodyStatus.Pending,
                    (await db.Set<DocumentVersionEntity>().SingleAsync(value => value.Id == versionId)).CustodyStatus);
                var attempt = await db.ActionHistory.SingleAsync(value =>
                    value.EventKind == "ArtifactCustodyReconciliationAttempt" && value.AggregateId == aggregateId);
                Assert.Equal("Retained", attempt.Outcome);
                Assert.Equal("SeriesFileContended", attempt.Reason);
            }

            var reconciled = await new ReconcilePendingArtifactCustody(
                factory, store, intake, PastInlineFilingGrace()).ExecuteAsync(10, default);

            Assert.Equal(1, reconciled.Confirmed);
            Assert.Equal(first.BoxFileId, store.Addresses[^1].SeriesBoxFileId);
            await using (var db = await database.CreateContextAsync())
            {
                var version = await db.Set<DocumentVersionEntity>().SingleAsync(value => value.Id == versionId);
                Assert.Equal(DocumentCustodyStatus.Confirmed, version.CustodyStatus);
                Assert.Equal(first.BoxFileId, version.BoxFileId);
                Assert.Null(version.PendingContentStorageKey);
            }
        }
        finally
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }

    /// <summary>
    /// A content store that answers every write with Box identities: the
    /// series file when the address names one, otherwise a file of the
    /// version's own. <see cref="FailNext"/> writes fail first, and
    /// <see cref="DeferNext"/> writes are answered Deferred with nothing filed.
    /// </summary>
    private sealed class SeriesRecordingContentStore : IDocumentContentStore
    {
        public List<ManagedDocumentContentAddress> Addresses { get; } = [];

        public int FailNext { get; set; }

        public int DeferNext { get; set; }

        private DocumentContentWriteResult Write(ManagedDocumentContentAddress address)
        {
            Addresses.Add(address);
            if (FailNext > 0)
            {
                FailNext--;
                throw new IOException("Injected write failure.");
            }
            if (DeferNext > 0)
            {
                DeferNext--;
                return new(DocumentContentWriteDisposition.Deferred, null, null);
            }
            return new(
                DocumentContentWriteDisposition.Created,
                address.SeriesBoxFileId ?? $"box-file-{address.VersionId:N}",
                $"box-version-{address.VersionId:N}");
        }

        public Task<DocumentContentWriteResult> StoreVersionAsync(
            ManagedDocumentContentAddress address, ReadOnlyMemory<byte> content,
            string expectedSha256, CancellationToken cancellationToken) =>
            Task.FromResult(Write(address));

        public Task<DocumentContentWriteResult> StoreVersionAsync(
            ManagedDocumentContentAddress address, Stream content, long contentLength,
            string expectedSha256, CancellationToken cancellationToken) =>
            Task.FromResult(Write(address));

        public Task StoreAsync(Guid caseId, string caseReference, Guid versionId, ReadOnlyMemory<byte> content, string expectedSha256, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<Stream> OpenReadAsync(Guid caseId, string caseReference, Guid versionId, string expectedSha256, long expectedLength, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task DeleteAsync(Guid caseId, string caseReference, Guid versionId, CancellationToken cancellationToken) => Task.CompletedTask;
    }

    /// <summary>
    /// Only an automatic intake promotion has a transport fault named for Core's
    /// retry. A member of staff's write sees the raw fault, and its version is
    /// recorded Pending all the same.
    /// </summary>
    [Fact]
    public async Task AStaffWriteThatFailsOverHttpRaisesTheRawFaultAndLeavesOnePendingVersion()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var caseId = await SeedCaseAsync(database);
        await using var scope = database.CreateAsyncScope();
        var factory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>();
        var store = new FailFirstContentStore(
            new HttpRequestException("Box returned 503.", null, HttpStatusCode.ServiceUnavailable));
        var custody = new EfCaseArtifactCustody(factory, store, new MemoryArtifactStore(), TimeProvider.System);

        await Assert.ThrowsAsync<HttpRequestException>(() => custody.RetainAsync(
            ArtifactRequest(
                ActionActor.Staff(Guid.NewGuid(), [StaffRole.Engineer]),
                caseId,
                "filed while Box is down"u8.ToArray()),
            default));

        await using var db = await database.CreateContextAsync();
        Assert.Equal(
            DocumentCustodyStatus.Pending,
            (await db.Set<DocumentVersionEntity>().SingleAsync()).CustodyStatus);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AutomaticCustodyPreservesLiveCaseAuthority(bool recover)
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var caseId = await SeedCaseAsync(database);
        await using var scope = database.CreateAsyncScope();
        var factory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>();
        var actor = ActionActor.Staff(Guid.NewGuid(), [StaffRole.Engineer]);
        var lease = await new CaseEditLeases(new EfCaseWorkflowStore(factory, TimeProvider.System), new InProcessCaseEditSignal())
            .ClaimAsync(new(caseId, 0, actor, "lease-custody"), default);
        IDocumentContentStore content = recover ? new FailFirstContentStore() : new SuccessfulContentStore();
        var artifacts = new MemoryArtifactStore();
        var custody = new EfCaseArtifactCustody(factory, content, artifacts, TimeProvider.System);
        var bytes = "request evidence"u8.ToArray();
        var request = ArtifactRequest(actor, caseId, bytes);
        if (recover)
        {
            await Assert.ThrowsAsync<IOException>(() => custody.RetainAsync(request, default));
            var result = await new ReconcilePendingArtifactCustody(factory, content, artifacts, PastInlineFilingGrace())
                .ExecuteAsync(10, default);
            Assert.Equal(1, result.Confirmed);
        }
        else
        {
            Assert.Equal(CaseArtifactCustodyDisposition.Confirmed,
                (await custody.RetainAsync(request, default)).Disposition);
        }
        var retained = await custody.FindByOperationKeyAsync(actor, caseId, request.OperationKey, default);
        var replay = await custody.RetainAsync(request with
        {
            Content = new MemoryStream(bytes, writable: false)
        }, default);
        Assert.NotNull(retained);
        Assert.Equal(retained.DocumentId, replay.DocumentId);
        Assert.Equal(retained.VersionId, replay.VersionId);
        Assert.Equal(retained.OccurrenceId, replay.OccurrenceId);
        await using var context = await factory.CreateDbContextAsync();
        Assert.Single(await context.Set<DocumentVersionEntity>().ToArrayAsync());
        Assert.Single(await context.Set<DocumentOccurrenceEntity>().ToArrayAsync());
        var workflow = await context.CaseWorkflows.SingleAsync();
        Assert.Equal(0, workflow.Version);
        Assert.Equal(lease.ExpiresAtUtc, workflow.EditLeaseExpiresAtUtc);
        CaseMutationGuard.Require(workflow, actor, 0, lease.Token, DateTimeOffset.UtcNow);
    }

    /// <summary>
    /// A guide valuation's report is filed while the Engineer who pressed Get
    /// valuation still holds the Case open with the figures unsaved:
    /// it must leave their version and lease standing so their Save still
    /// lands, and a second filing of the same report files nothing new.
    /// </summary>
    [Fact]
    public async Task AGuideValuationReportIsFiledWithoutTouchingTheOpenEditSession()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var caseId = await SeedCaseAsync(database);
        await using var scope = database.CreateAsyncScope();
        var factory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>();
        var actor = ActionActor.Staff(Guid.NewGuid(), [StaffRole.Engineer]);
        var lease = await new CaseEditLeases(new EfCaseWorkflowStore(factory, TimeProvider.System), new InProcessCaseEditSignal())
            .ClaimAsync(new(caseId, 0, actor, "lease-valuation"), default);
        var filing = new FileGuideValuationReport(
            new EfCaseArtifactCustody(factory, new SuccessfulContentStore(), new MemoryArtifactStore(), TimeProvider.System),
            new PdfPigPageTextExtractor());
        var request = new FileGuideValuationReportRequest(
            actor, caseId, ValuationSource.Glasses, "AB12CDE", new DateOnly(2031, 4, 1), new PdfReport());

        var filed = await filing.ExecuteAsync(request, default);
        var again = await filing.ExecuteAsync(request, default);

        Assert.Equal(CaseArtifactCustodyDisposition.Confirmed, filed.Disposition);
        Assert.Equal(filed.VersionId, again.VersionId);
        await using var context = await factory.CreateDbContextAsync();
        var version = Assert.Single(await context.Set<DocumentVersionEntity>().ToArrayAsync());
        Assert.Equal("Glass's valuation AB12CDE 2031-04.pdf", version.FileName);
        Assert.Equal("application/pdf", version.MediaType);
        var occurrence = Assert.Single(await context.Set<DocumentOccurrenceEntity>().ToArrayAsync());
        Assert.Equal(DocumentSemanticRole.ValuationEvidence, occurrence.SemanticRole);
        Assert.Equal("guide-valuation-report:Glasses:glass-stock:33636950", occurrence.OperationKey);
        var workflow = await context.CaseWorkflows.SingleAsync();
        Assert.Equal(0, workflow.Version);
        Assert.Equal(lease.ExpiresAtUtc, workflow.EditLeaseExpiresAtUtc);
        CaseMutationGuard.Require(workflow, actor, 0, lease.Token, DateTimeOffset.UtcNow);
    }

    private sealed class PdfReport : IGuideValuationReport
    {
        // Built once: a second fetch of the same report must answer the same
        // bytes, as the provider's file does, or the replay is a different file.
        private readonly byte[] _content = IntakeTestEvidence.CreatePdf("Vehicle Valuation Report - AB12CDE");

        public string Identity => "glass-stock:33636950";

        public Task<byte[]> FetchPdfAsync(CancellationToken cancellationToken) => Task.FromResult(_content);
    }

    /// <summary>
    /// The Worker's sweep can file a version while the request that recorded
    /// it is still writing the same bytes. The request's own confirmation then
    /// changes nothing, and it answers with what the stored row says.
    /// </summary>
    [Fact]
    public async Task AVersionFiledByReconciliationDuringTheWriteIsReturnedAsConfirmed()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var caseId = await SeedCaseAsync(database);
        await using var scope = database.CreateAsyncScope();
        var factory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>();
        var artifacts = new MemoryArtifactStore();
        var content = new ReconcilingContentStore(factory, artifacts);
        var custody = new EfCaseArtifactCustody(factory, content, artifacts, TimeProvider.System);
        var actor = ActionActor.Staff(Guid.NewGuid(), [StaffRole.Engineer]);
        var request = ArtifactRequest(actor, caseId, "generated report bytes"u8.ToArray());

        var result = await custody.RetainAsync(request, default);

        Assert.NotNull(content.Reconciled);
        Assert.Equal(1, content.Reconciled!.Confirmed);
        Assert.Equal(CaseArtifactCustodyDisposition.Confirmed, result.Disposition);
        // The identities are the ones reconciliation stored, not the request's.
        Assert.Equal(ReconcilingContentStore.ReconciledFileId, result.BoxFileId);
        Assert.Equal(ReconcilingContentStore.ReconciledVersionId, result.BoxVersionId);
        Assert.Null(result.FailureCode);
        Assert.Null(result.PendingContentStorageKey);
        await using var db = await database.CreateContextAsync();
        var version = await db.Set<DocumentVersionEntity>().SingleAsync();
        Assert.Equal(version.Id, result.VersionId);
        Assert.Equal(version.DocumentId, result.DocumentId);
        Assert.Equal(DocumentCustodyStatus.Confirmed, version.CustodyStatus);
        Assert.Equal(ReconcilingContentStore.ReconciledFileId, version.BoxFileId);
        Assert.Null(version.PendingContentStorageKey);
        Assert.Equal(
            result.OccurrenceId,
            (await db.Set<DocumentOccurrenceEntity>().SingleAsync()).Id);
    }

    /// <summary>
    /// A sibling's filing, or any other Case mutation, can raise the Case
    /// version while this filing writes its bytes. The confirmation rechecks
    /// the association, archive, state and lease, not the version, so the
    /// version is confirmed rather than stranded Pending (#1462, #1502;
    /// before PR 1465 the version had to match and this version stayed
    /// Pending). The completion row records the version the filing was
    /// planned against.
    /// </summary>
    [Fact]
    public async Task ASiblingBumpingTheCaseVersionMidFilingDoesNotStrandAPendingVersion()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var caseId = await SeedCaseAsync(database);
        var request = await AssociatedEvidenceRequestAsync(
            database, caseId, ActorKind.SystemWorker, expectedCaseVersion: 0,
            "sibling evidence"u8.ToArray(), planned: true);
        await using var scope = database.CreateAsyncScope();
        var factory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>();
        var content = new SuccessfulContentStore(async () =>
        {
            await using var sibling = await database.CreateContextAsync();
            await sibling.CaseWorkflows
                .Where(item => item.CaseId == caseId)
                .ExecuteUpdateAsync(update => update.SetProperty(item => item.Version, item => item.Version + 1));
        });
        var custody = new EfCaseArtifactCustody(factory, content, new MemoryArtifactStore(), TimeProvider.System);

        var result = await custody.RetainAsync(request, default);

        Assert.Equal(CaseArtifactCustodyDisposition.Confirmed, result.Disposition);
        await using var db = await database.CreateContextAsync();
        Assert.Equal(
            DocumentCustodyStatus.Confirmed,
            (await db.Set<DocumentVersionEntity>().SingleAsync()).CustodyStatus);
        Assert.Equal(1, (await db.CaseWorkflows.SingleAsync()).Version);
        var completionKey = $"case-intake-promotion-complete:{request.IntakeReceiptId!.Value:N}";
        var completed = await db.IntakeMutationHistory.SingleAsync(item => item.OperationKey == completionKey);
        Assert.Equal(
            ((long?)0, (long?)0, (long?)0),
            (completed.ExpectedCaseVersion, completed.BeforeCaseVersion, completed.AfterCaseVersion));
    }

    /// <summary>
    /// A member of staff who takes the Case's edit lease while an automatic
    /// filing writes its bytes does not hold it back: the version is
    /// confirmed in the same call and the lease stands.
    /// </summary>
    [Fact]
    public async Task ALeaseTakenMidFilingDoesNotHoldItBack()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var caseId = await SeedCaseAsync(database);
        var request = await AssociatedEvidenceRequestAsync(
            database, caseId, ActorKind.SystemWorker, expectedCaseVersion: 0,
            "leased evidence"u8.ToArray(), planned: true);
        await using var scope = database.CreateAsyncScope();
        var factory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>();
        var content = new SuccessfulContentStore(async () =>
        {
            await using var editor = await database.CreateContextAsync();
            await editor.CaseWorkflows
                .Where(item => item.CaseId == caseId)
                .ExecuteUpdateAsync(update => update
                    .SetProperty(item => item.EditLeaseHolder, "staff:test")
                    .SetProperty(item => item.EditLeaseHolderKind, nameof(ActorKind.Staff))
                    .SetProperty(item => item.EditLeaseTokenHash, new string('A', 64))
                    .SetProperty(item => item.EditLeaseExpiresAtUtc, DateTimeOffset.UtcNow.AddHours(1)));
        });
        var custody = new EfCaseArtifactCustody(factory, content, new MemoryArtifactStore(), TimeProvider.System);

        var filed = await custody.RetainAsync(request, default);

        Assert.Equal(CaseArtifactCustodyDisposition.Confirmed, filed.Disposition);
        await using var db = await database.CreateContextAsync();
        Assert.Equal(
            DocumentCustodyStatus.Confirmed,
            (await db.Set<DocumentVersionEntity>().SingleAsync()).CustodyStatus);
        Assert.Equal(
            "staff:test",
            await db.CaseWorkflows.Where(item => item.CaseId == caseId).Select(item => item.EditLeaseHolder).SingleAsync());
    }

    /// <summary>
    /// A photo link's photographs complete the Case's images when its capture
    /// settles, never as the first one files: the filing plan keeps
    /// the hold-back its request asked for, so the confirmed photograph
    /// leaves the images incomplete. The same filing without the hold-back
    /// completes them.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TheStoredPlanKeepsAPhotoLinksHoldBackOnTheCasesImages(bool defers)
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var caseId = await SeedCaseAsync(database);
        await using (var seed = await database.CreateContextAsync())
        {
            // Completing the images re-evaluates readiness from the Case's data.
            seed.Add(new CaseDataSnapshotEntity
            {
                WorkId = caseId,
                CompletenessPolicyKey = "case_completeness",
                CompletenessPolicyVersion = 1,
                CompletenessPolicySatisfied = false,
                AcceptedAtUtc = DateTimeOffset.UtcNow
            });
            await seed.SaveChangesAsync();
        }
        var request = await AssociatedEvidenceRequestAsync(
            database, caseId, ActorKind.SystemWorker, expectedCaseVersion: 0,
            "photo link evidence"u8.ToArray());
        var receiptId = request.IntakeReceiptId!.Value;
        await using var scope = database.CreateAsyncScope();
        var factory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>();

        var preparation = await new EfIntakeMutationStore(factory).PrepareAsync(
            new(
                receiptId,
                caseId,
                [Guid.ParseExact(request.OccurrenceIdentity, "N")],
                HasSelectedPhotographs: true,
                DefersCaseImageCompletion: defers),
            default);
        var filed = await new EfCaseArtifactCustody(
                factory, new SuccessfulContentStore(), new MemoryArtifactStore(), TimeProvider.System)
            .RetainAsync(request, default);

        Assert.Equal(AutomaticCaseEvidencePromotionPreparationDisposition.Ready, preparation.Disposition);
        Assert.Equal(CaseArtifactCustodyDisposition.Confirmed, filed.Disposition);
        await using var db = await database.CreateContextAsync();
        var plan = JsonSerializer.Deserialize<AutomaticCaseEvidencePromotionPlan>(
            (await db.IntakeMutationHistory.AsNoTracking()
                .SingleAsync(item => item.OperationKey == AutomaticCaseEvidencePromotionOperationKey.Plan(receiptId)))
            .AfterJson!);
        Assert.Equal(defers, plan!.DefersCaseImageCompletion);
        Assert.True(plan.HasSelectedPhotographs);
        Assert.True(await db.IntakeMutationHistory.AnyAsync(
            item => item.OperationKey == $"case-intake-promotion-complete:{receiptId:N}"));
        Assert.Equal(
            !defers,
            await db.Cases.Where(item => item.Id == caseId).Select(item => item.ImagesComplete).SingleAsync());
    }

    /// <summary>
    /// A deadlock in either custody step is retried by
    /// <c>StoreConcurrencyRetry</c> on a context of its own: the filing is
    /// confirmed, the bytes are written once, and the step that failed asked
    /// for one more context than the two steps need (#1502).
    /// </summary>
    [Theory]
    [InlineData("record", "INSERT INTO [CaseDocuments]")]
    [InlineData("confirm", "UPDATE |[BoxVersionId]")]
    public async Task ADeadlockInEitherCustodyStepIsRetriedOnAFreshContext(string step, string statement)
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var caseId = await SeedCaseAsync(database);
        var request = await AssociatedEvidenceRequestAsync(
            database, caseId, ActorKind.SystemWorker, expectedCaseVersion: 0,
            Encoding.UTF8.GetBytes($"{step} evidence"));
        var deadlock = new DeadlockOnceInterceptor(statement);
        var factory = new CountingContextFactory(InterceptedFactory(database, deadlock));
        var content = new SuccessfulContentStore();
        var custody = new EfCaseArtifactCustody(factory, content, new MemoryArtifactStore(), TimeProvider.System);

        var result = await custody.RetainAsync(request, default);

        Assert.Equal(CaseArtifactCustodyDisposition.Confirmed, result.Disposition);
        Assert.Equal(1, deadlock.Thrown);
        Assert.Equal(3, factory.Created);
        Assert.Equal(1, content.WriteCount);
        await using var db = await database.CreateContextAsync();
        var version = Assert.Single(await db.Set<DocumentVersionEntity>().ToArrayAsync());
        Assert.Equal(DocumentCustodyStatus.Confirmed, version.CustodyStatus);
    }

    /// <summary>
    /// Only an automatic filing takes the Case lock while it records its
    /// version; a member of staff's write takes only the confirmation's, which
    /// the report freeze shares. On a Triage Case, which has no workflow row,
    /// each lock is one command naming both rows (#1501).
    /// </summary>
    [Fact]
    public async Task OnlyTheAutomaticPathTakesTheLockAndATriageLockIsOneCommand()
    {
        var counter = new SqlStatementCounter();
        await using var database = await LocalDbTestDatabase.CreateAsync(
            configureDatabase: options => options.AddInterceptors(counter));
        var caseId = await SeedCaseAsync(database, triage: true);
        var bytes = "triage evidence"u8.ToArray();
        var automatic = await AssociatedEvidenceRequestAsync(
            database, caseId, ActorKind.Staff, expectedCaseVersion: 0, bytes);
        await using var scope = database.CreateAsyncScope();
        var factory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>();
        var custody = new EfCaseArtifactCustody(
            factory, new SuccessfulContentStore(), new MemoryArtifactStore(), TimeProvider.System);
        const string workflowLock = "[CaseWorkflows] WITH (UPDLOCK, HOLDLOCK)";
        const string triageLock = "[Triage] WITH (UPDLOCK, HOLDLOCK)";

        counter.Reset();
        var staff = await custody.RetainAsync(
            ArtifactRequest(ActionActor.Staff(Guid.NewGuid(), [StaffRole.Engineer]), caseId, bytes), default);
        var staffLocks = counter.CountContaining(workflowLock);
        counter.Reset();
        var filed = await custody.RetainAsync(automatic, default);

        Assert.Equal(CaseArtifactCustodyDisposition.Confirmed, staff.Disposition);
        Assert.Equal(CaseArtifactCustodyDisposition.Confirmed, filed.Disposition);
        Assert.Equal(1, staffLocks);
        Assert.Equal(2, counter.CountContaining(triageLock));
        Assert.Equal(2, counter.CountContaining(workflowLock, triageLock));
    }

    /// <summary>
    /// A filing on a Triage Case serializes on its Triage row, since it has no
    /// workflow row. A held Triage lock stands in for the first filing; the
    /// second, sent with no lock wait, is refused at once (SQL 1222) instead
    /// of filing beside it, and once the lock is released the same filing is
    /// confirmed (#1501).
    /// </summary>
    [Fact]
    public async Task TwoFilingsOnATriageCaseSerialize()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var caseId = await SeedCaseAsync(database, triage: true);
        var bytes = "linked evidence"u8.ToArray();
        var request = await AssociatedEvidenceRequestAsync(
            database, caseId, ActorKind.Staff, expectedCaseVersion: 0, bytes);
        var custody = new EfCaseArtifactCustody(
            InterceptedFactory(database, new NoLockWaitInterceptor()),
            new SuccessfulContentStore(),
            new MemoryArtifactStore(),
            TimeProvider.System);

        await using (var holder = await database.CreateContextAsync())
        {
            await using var held = await holder.Database.BeginTransactionAsync();
            await holder.Database.ExecuteSqlAsync(
                $"SELECT 1 FROM [Triage] WITH (UPDLOCK, HOLDLOCK) WHERE [CaseId] = {caseId}");

            var refused = await Assert.ThrowsAnyAsync<Exception>(() => custody.RetainAsync(request, default));

            Assert.Equal(1222, SqlErrorNumber(refused));
        }
        var filed = await custody.RetainAsync(
            request with { Content = new MemoryStream(bytes, writable: false) }, default);

        Assert.Equal(CaseArtifactCustodyDisposition.Confirmed, filed.Disposition);
    }

    /// <summary>
    /// Two member-of-staff writes to one Case take no lock while recording, so
    /// both can read the same next document ordinal. The unique ordinal index
    /// refuses the second insert (SQL 2627) and the record step is retried on
    /// a fresh context, so both are filed, on the next two ordinals (#1501).
    /// </summary>
    [Fact]
    public async Task TwoStaffWritesRacingOnAnOrdinalBothFile()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var caseId = await SeedCaseAsync(database);
        var barrier = new DocumentInsertBarrier(writers: 2);
        var custody = new EfCaseArtifactCustody(
            InterceptedFactory(database, barrier),
            new SuccessfulContentStore(),
            new MemoryArtifactStore(),
            TimeProvider.System);
        var actor = ActionActor.Staff(Guid.NewGuid(), [StaffRole.Engineer]);

        var results = await Task.WhenAll(
            Task.Run(() => custody.RetainAsync(ArtifactRequest(actor, caseId, "first report"u8.ToArray()), default)),
            Task.Run(() => custody.RetainAsync(ArtifactRequest(actor, caseId, "second report"u8.ToArray()), default)));

        Assert.All(results, result => Assert.Equal(CaseArtifactCustodyDisposition.Confirmed, result.Disposition));
        Assert.Equal(3, barrier.Inserts);
        await using var db = await database.CreateContextAsync();
        Assert.Collection(
            await db.Set<CaseDocumentEntity>()
                .Where(item => item.CaseId == caseId)
                .OrderBy(item => item.Ordinal)
                .Select(item => item.Ordinal)
                .ToArrayAsync(),
            ordinal => Assert.Equal(2, ordinal),
            ordinal => Assert.Equal(3, ordinal));
    }

    [Fact]
    public async Task StatusPreservesDispositionAndSelectsExactOccurrenceWhenVersionIsShared()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var caseId = await SeedCaseAsync(database);
        var documentId = Guid.NewGuid();
        var versionId = Guid.NewGuid();
        var firstOccurrenceId = Guid.NewGuid();
        var secondOccurrenceId = Guid.NewGuid();
        await using (var db = await database.CreateContextAsync())
        {
            db.Add(new CaseDocumentEntity
            {
                Id = documentId,
                CaseId = caseId,
                Ordinal = 1,
                SourceOccurrenceIdentity = "failed-custody"
            });
            db.Add(new DocumentVersionEntity
            {
                Id = versionId,
                DocumentId = documentId,
                Version = 1,
                FileName = "failed.pdf",
                MediaType = "application/pdf",
                ContentLength = 0,
                Sha256 = Convert.ToHexString(SHA256.HashData([])).ToLowerInvariant(),
                CustodyStatus = DocumentCustodyStatus.Failed,
                CreatedAtUtc = DateTimeOffset.UtcNow,
                CreatedBy = "test",
                IsCurrent = true
            });
            db.AddRange(new DocumentOccurrenceEntity
            {
                Id = firstOccurrenceId,
                CaseId = caseId,
                DocumentId = documentId,
                VersionId = versionId,
                Ordinal = 1,
                SemanticRole = DocumentSemanticRole.OriginalSource,
                Source = DocumentSource.Generated,
                SourceOccurrenceIdentity = "failed-custody",
                RecordedAtUtc = DateTimeOffset.UtcNow,
                OperationKey = "failed-custody"
            }, new DocumentOccurrenceEntity
            {
                Id = secondOccurrenceId,
                CaseId = caseId,
                DocumentId = documentId,
                VersionId = versionId,
                Ordinal = 2,
                SemanticRole = DocumentSemanticRole.OriginalSource,
                Source = DocumentSource.Generated,
                SourceOccurrenceIdentity = "failed-custody-repeated",
                RecordedAtUtc = DateTimeOffset.UtcNow,
                OperationKey = "failed-custody-repeated"
            });
            await db.SaveChangesAsync();
        }
        await using var scope = database.CreateAsyncScope();
        var factory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>();
        var custody = new EfCaseArtifactCustody(
            factory,
            new FailFirstContentStore(),
            new CountingArtifactStore(),
            TimeProvider.System);

        var result = await custody.GetAsync(
            ActionActor.Staff(Guid.NewGuid(), [StaffRole.Engineer]),
            caseId,
            documentId,
            versionId,
            firstOccurrenceId,
            default);

        Assert.Equal(CaseArtifactCustodyDisposition.Failed, result.Disposition);
        Assert.Equal(firstOccurrenceId, result.OccurrenceId);
        Assert.Equal("case_custody_failed", result.FailureCode);
        var repeated = await custody.GetAsync(
            ActionActor.Staff(Guid.NewGuid(), [StaffRole.Engineer]),
            caseId,
            documentId,
            versionId,
            secondOccurrenceId,
            default);
        Assert.Equal(secondOccurrenceId, repeated.OccurrenceId);
        await Assert.ThrowsAsync<FileNotFoundException>(() => custody.GetAsync(
            ActionActor.Staff(Guid.NewGuid(), [StaffRole.Engineer]),
            caseId,
            documentId,
            versionId,
            Guid.NewGuid(),
            default));
    }

    [Fact]
    public async Task ReconciliationRotatesRetainedRowsSoLaterPendingWorkIsSelected()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var caseId = await SeedCaseAsync(database);
        await using (var db = await database.CreateContextAsync())
        {
            var caseEntity = await db.Cases.SingleAsync(value => value.Id == caseId);
            caseEntity.CustodyRootRemoteId = null;
            for (var ordinal = 1; ordinal <= 2; ordinal++)
            {
                AddPendingVersion(db, caseId, ordinal);
            }
            await db.SaveChangesAsync();
        }
        await using var scope = database.CreateAsyncScope();
        var factory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>();
        var reconciler = new ReconcilePendingArtifactCustody(
            factory,
            new FailFirstContentStore(),
            new CountingArtifactStore());

        Assert.Equal(1, (await reconciler.ExecuteAsync(1, default)).Retained);
        Assert.Equal(1, (await reconciler.ExecuteAsync(1, default)).Retained);

        await using var verify = await database.CreateContextAsync();
        var attempts = await verify.ActionHistory
            .Where(value => value.EventKind == "ArtifactCustodyReconciliationAttempt")
            .Select(value => value.AggregateId)
            .Distinct()
            .ToArrayAsync();
        Assert.Equal(2, attempts.Length);
    }

    /// <summary>
    /// A version whose filing failed waits 1, 2, 4 and 8 minutes after its first
    /// four consecutive failures, then 10 minutes, and is not offered to the sweep
    /// until the wait has passed.
    /// </summary>
    [Theory]
    [InlineData(1, 30, false)]
    [InlineData(1, 120, true)]
    [InlineData(2, 90, false)]
    [InlineData(2, 150, true)]
    [InlineData(3, 200, false)]
    [InlineData(3, 250, true)]
    [InlineData(4, 420, false)]
    [InlineData(4, 540, true)]
    [InlineData(5, 540, false)]
    [InlineData(5, 660, true)]
    [InlineData(30, 540, false)]
    [InlineData(30, 660, true)]
    public async Task AFailedCandidateIsOfferedAgainOnlyOnceItsWaitHasPassed(
        int consecutiveFailures, int lastFailedSecondsAgo, bool triedAgain)
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var caseId = await SeedCaseAsync(database);
        var clock = new FixedClock(new DateTimeOffset(2031, 5, 1, 12, 0, 0, TimeSpan.Zero));
        await using (var db = await database.CreateContextAsync())
        {
            var versionId = AddPendingVersion(db, caseId, 1);
            for (var failure = 0; failure < consecutiveFailures; failure++)
            {
                AddAttempt(db, versionId, "Failed",
                    clock.GetUtcNow().AddSeconds(-lastFailedSecondsAgo).AddMinutes(-15 * failure));
            }
            await db.SaveChangesAsync();
        }
        await using var scope = database.CreateAsyncScope();
        var factory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>();
        var artifacts = new CountingArtifactStore();

        var result = await new ReconcilePendingArtifactCustody(
            factory, new SuccessfulContentStore(), artifacts, clock).ExecuteAsync(50, default);

        Assert.Equal(triedAgain ? 1 : 0, result.Candidates);
        Assert.Equal(triedAgain ? 1 : 0, artifacts.ReadCount);
    }

    /// <summary>
    /// A retained outcome that is not "its Case has no Box root" is not a
    /// failure. It never delays the version, whether it is the only attempt or
    /// newer than the failures before it.
    /// </summary>
    [Fact]
    public async Task ARetainedCandidateIsNeverSkipped()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var caseId = await SeedCaseAsync(database);
        var clock = new FixedClock(new DateTimeOffset(2031, 5, 1, 12, 0, 0, TimeSpan.Zero));
        await using (var db = await database.CreateContextAsync())
        {
            var retainedOnly = AddPendingVersion(db, caseId, 1);
            AddAttempt(db, retainedOnly, "Retained", clock.GetUtcNow().AddSeconds(-1));
            var retainedAfterFailures = AddPendingVersion(db, caseId, 2);
            AddAttempt(db, retainedAfterFailures, "Failed", clock.GetUtcNow().AddSeconds(-40));
            AddAttempt(db, retainedAfterFailures, "Failed", clock.GetUtcNow().AddSeconds(-30));
            AddAttempt(db, retainedAfterFailures, "Retained", clock.GetUtcNow().AddSeconds(-5));
            await db.SaveChangesAsync();
        }
        await using var scope = database.CreateAsyncScope();
        var factory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>();
        var artifacts = new CountingArtifactStore();

        var result = await new ReconcilePendingArtifactCustody(
            factory, new SuccessfulContentStore(), artifacts, clock).ExecuteAsync(50, default);

        Assert.Equal(2, result.Candidates);
        Assert.Equal(2, artifacts.ReadCount);
    }

    /// <summary>
    /// A version whose Case has no Box root is retained, and waits as a failed
    /// filing does (1, 2, 4, 8, then 10 minutes by consecutive attempts), so a
    /// Case that stays without a root costs one row per wait, not one per sweep.
    /// </summary>
    [Theory]
    [InlineData(1, 30, false)]
    [InlineData(1, 61, true)]
    [InlineData(2, 90, false)]
    [InlineData(2, 121, true)]
    [InlineData(5, 599, false)]
    [InlineData(5, 601, true)]
    public async Task AVersionWhoseCaseHasNoRootWaitsLikeAFailedFiling(
        int consecutiveAttempts, int lastAttemptSecondsAgo, bool triedAgain)
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var caseId = await SeedCaseAsync(database);
        var clock = new FixedClock(new DateTimeOffset(2031, 5, 1, 12, 0, 0, TimeSpan.Zero));
        await using (var db = await database.CreateContextAsync())
        {
            var versionId = AddPendingVersion(db, caseId, 1);
            for (var attempt = 0; attempt < consecutiveAttempts; attempt++)
            {
                AddAttempt(db, versionId, "Retained",
                    clock.GetUtcNow().AddSeconds(-lastAttemptSecondsAgo).AddMinutes(-15 * attempt),
                    retainedReason: "CaseRootUnavailable");
            }
            await db.SaveChangesAsync();
        }
        await using var scope = database.CreateAsyncScope();
        var factory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>();
        var artifacts = new CountingArtifactStore();

        var result = await new ReconcilePendingArtifactCustody(
            factory, new SuccessfulContentStore(), artifacts, clock).ExecuteAsync(50, default);

        Assert.Equal(triedAgain ? 1 : 0, result.Candidates);
        Assert.Equal(triedAgain ? 1 : 0, artifacts.ReadCount);
    }

    /// <summary>
    /// On a Case with no root the sweeps in a minute add one row for the
    /// version, not one each; the next sweep after the wait adds the second.
    /// </summary>
    [Fact]
    public async Task SweepsInsideTheWaitAddNoRowForAVersionOnACaseWithNoRoot()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var caseId = await SeedCaseAsync(database);
        var start = new DateTimeOffset(2031, 5, 1, 12, 0, 0, TimeSpan.Zero);
        await using (var db = await database.CreateContextAsync())
        {
            var caseEntity = await db.Cases.SingleAsync(value => value.Id == caseId);
            caseEntity.CustodyRootRemoteId = null;
            AddPendingVersion(db, caseId, 1);
            await db.SaveChangesAsync();
        }
        await using var scope = database.CreateAsyncScope();
        var factory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>();
        var artifacts = new CountingArtifactStore();

        async Task<int> SweepAtAsync(TimeSpan after) =>
            (await new ReconcilePendingArtifactCustody(
                factory, new SuccessfulContentStore(), artifacts, new FixedClock(start + after))
                .ExecuteAsync(50, default)).Retained;

        async Task<int> RowsAsync()
        {
            await using var verify = await database.CreateContextAsync();
            return await verify.ActionHistory.CountAsync(
                value => value.EventKind == "ArtifactCustodyReconciliationAttempt");
        }

        Assert.Equal(1, await SweepAtAsync(TimeSpan.Zero));
        Assert.Equal(0, await SweepAtAsync(TimeSpan.FromSeconds(20)));
        Assert.Equal(0, await SweepAtAsync(TimeSpan.FromSeconds(50)));
        Assert.Equal(1, await RowsAsync());
        Assert.Equal(1, await SweepAtAsync(TimeSpan.FromSeconds(61)));
        Assert.Equal(2, await RowsAsync());
        Assert.Equal(0, await SweepAtAsync(TimeSpan.FromSeconds(100)));
        Assert.Equal(2, await RowsAsync());
        Assert.Equal(0, artifacts.ReadCount);
    }

    /// <summary>
    /// Another retained outcome ends the count: the wait after the Case's root
    /// went missing does not carry past it.
    /// </summary>
    [Fact]
    public async Task AnotherRetainedOutcomeEndsTheNoRootWait()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var caseId = await SeedCaseAsync(database);
        var clock = new FixedClock(new DateTimeOffset(2031, 5, 1, 12, 0, 0, TimeSpan.Zero));
        await using (var db = await database.CreateContextAsync())
        {
            var versionId = AddPendingVersion(db, caseId, 1);
            AddAttempt(db, versionId, "Retained", clock.GetUtcNow().AddSeconds(-30),
                retainedReason: "CaseRootUnavailable");
            AddAttempt(db, versionId, "Retained", clock.GetUtcNow().AddSeconds(-10));
            await db.SaveChangesAsync();
        }
        await using var scope = database.CreateAsyncScope();
        var factory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>();
        var artifacts = new CountingArtifactStore();

        var result = await new ReconcilePendingArtifactCustody(
            factory, new SuccessfulContentStore(), artifacts, clock).ExecuteAsync(50, default);

        Assert.Equal(1, result.Candidates);
    }

    /// <summary>
    /// A version recorded moments ago belongs to the request that recorded it,
    /// which is filing it in Box under its fixed name. The sweep leaves it alone
    /// until the inline-filing grace has passed, so the two never upload the
    /// same name together (a.QDOS26101's Glass's return, 9 October 2026).
    /// </summary>
    [Theory]
    [InlineData(1, false)]
    [InlineData(119, false)]
    [InlineData(120, true)]
    [InlineData(600, true)]
    public async Task ANewlyRecordedVersionIsLeftToItsRequestUntilTheGraceHasPassed(
        int recordedSecondsAgo, bool offered)
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var caseId = await SeedCaseAsync(database);
        var clock = new FixedClock(new DateTimeOffset(2031, 5, 1, 12, 0, 0, TimeSpan.Zero));
        await using (var db = await database.CreateContextAsync())
        {
            var versionId = AddPendingVersion(db, caseId, 1);
            db.Set<DocumentVersionEntity>().Local.Single(value => value.Id == versionId).CreatedAtUtc =
                clock.GetUtcNow().AddSeconds(-recordedSecondsAgo);
            await db.SaveChangesAsync();
        }
        await using var scope = database.CreateAsyncScope();
        var factory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>();
        var artifacts = new CountingArtifactStore();

        var result = await new ReconcilePendingArtifactCustody(
            factory, new SuccessfulContentStore(), artifacts, clock).ExecuteAsync(50, default);

        Assert.Equal(offered ? 1 : 0, result.Candidates);
        Assert.Equal(offered ? 1 : 0, artifacts.ReadCount);
    }

    /// <summary>
    /// The wait counts the failures after the last retained outcome. Two failures
    /// in all would wait 2 minutes; the one after the retained outcome waits 1.
    /// </summary>
    [Fact]
    public async Task OnlyFailuresAfterTheLastRetainedOutcomeSetTheWait()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var caseId = await SeedCaseAsync(database);
        var clock = new FixedClock(new DateTimeOffset(2031, 5, 1, 12, 0, 0, TimeSpan.Zero));
        await using (var db = await database.CreateContextAsync())
        {
            var versionId = AddPendingVersion(db, caseId, 1);
            AddAttempt(db, versionId, "Failed", clock.GetUtcNow().AddMinutes(-9));
            AddAttempt(db, versionId, "Retained", clock.GetUtcNow().AddMinutes(-8));
            AddAttempt(db, versionId, "Failed", clock.GetUtcNow().AddSeconds(-90));
            await db.SaveChangesAsync();
        }
        await using var scope = database.CreateAsyncScope();
        var factory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>();
        var artifacts = new CountingArtifactStore();

        var result = await new ReconcilePendingArtifactCustody(
            factory, new SuccessfulContentStore(), artifacts, clock).ExecuteAsync(50, default);

        Assert.Equal(1, result.Candidates);
        Assert.Equal(1, artifacts.ReadCount);
    }

    /// <summary>
    /// The version that is still waiting sorts ahead of the fresh one, so it would
    /// take the only slot if the wait were decided after Take.
    /// </summary>
    [Fact]
    public async Task AWaitingCandidateDoesNotUseUpASlot()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var caseId = await SeedCaseAsync(database);
        var clock = new FixedClock(new DateTimeOffset(2031, 5, 1, 12, 0, 0, TimeSpan.Zero));
        Guid waitingId;
        Guid freshId;
        await using (var db = await database.CreateContextAsync())
        {
            waitingId = AddPendingVersion(db, caseId, 1);
            for (var failure = 0; failure < 5; failure++)
            {
                AddAttempt(db, waitingId, "Failed",
                    clock.GetUtcNow().AddMinutes(-9).AddMinutes(-15 * failure));
            }
            freshId = AddPendingVersion(db, caseId, 2);
            AddAttempt(db, freshId, "Retained", clock.GetUtcNow().AddMinutes(-1));
            await db.SaveChangesAsync();
        }
        await using var scope = database.CreateAsyncScope();
        var factory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>();
        var artifacts = new CountingArtifactStore();

        var result = await new ReconcilePendingArtifactCustody(
            factory, new SuccessfulContentStore(), artifacts, clock).ExecuteAsync(1, default);

        Assert.Equal(1, result.Candidates);
        await using var verify = await database.CreateContextAsync();
        var attempts = await verify.ActionHistory
            .Where(value => value.EventKind == "ArtifactCustodyReconciliationAttempt")
            .ToArrayAsync();
        Assert.Equal(5, attempts.Count(value => value.AggregateId == waitingId.ToString()));
        Assert.Equal(2, attempts.Count(value => value.AggregateId == freshId.ToString()));
    }

    /// <summary>
    /// The sweep swallows a failed candidate, so its log line is the only place
    /// that says why: the exception type and message, once, at Warning, and the
    /// type is returned for the Worker's count line.
    /// </summary>
    [Fact]
    public async Task AFailedAttemptLogsItsCauseOnceAtWarning()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var caseId = await SeedCaseAsync(database);
        Guid versionId;
        await using (var db = await database.CreateContextAsync())
        {
            versionId = AddPendingVersion(db, caseId, 1);
            await db.SaveChangesAsync();
        }
        await using var scope = database.CreateAsyncScope();
        var factory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>();
        var logger = new RecordingLogger();

        var result = await new ReconcilePendingArtifactCustody(
            factory, new SuccessfulContentStore(), new CountingArtifactStore(), TimeProvider.System, logger: logger)
            .ExecuteAsync(50, default);

        Assert.Equal(1, result.Failures);
        Assert.Equal(nameof(FileNotFoundException), result.FirstFailure);
        var entry = Assert.Single(logger.Entries);
        Assert.Equal(LogLevel.Warning, entry.Level);
        Assert.Contains(nameof(FileNotFoundException), entry.Message);
        Assert.Contains("Pending artifact content is unavailable.", entry.Message);
        Assert.Contains(versionId.ToString(), entry.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Null(entry.Exception);
    }

    /// <summary>
    /// The attempt row is bookkeeping. When it cannot be written the item still
    /// counts as failed, the failure is named in the log, and the next candidate
    /// is still tried.
    /// </summary>
    [Fact]
    public async Task AnAttemptThatCannotBeRecordedFailsOneItemAndTheSweepContinues()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var caseId = await SeedCaseAsync(database);
        await using (var db = await database.CreateContextAsync())
        {
            AddPendingVersion(db, caseId, 1);
            AddPendingVersion(db, caseId, 2);
            await db.SaveChangesAsync();
        }
        await using var scope = database.CreateAsyncScope();
        var inner = scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>();
        // Call 1 reads the candidates; call 2 is the first candidate's attempt record.
        var factory = new ThrowingContextFactory(inner, throwOnCall: 2);
        var artifacts = new CountingArtifactStore();
        var logger = new RecordingLogger();

        var result = await new ReconcilePendingArtifactCustody(
            factory, new SuccessfulContentStore(), artifacts, TimeProvider.System, logger: logger)
            .ExecuteAsync(50, default);

        Assert.Equal(2, result.Candidates);
        Assert.Equal(2, result.Failures);
        Assert.Equal(2, artifacts.ReadCount);
        await using var verify = await database.CreateContextAsync();
        Assert.Equal(1, await verify.ActionHistory.CountAsync(
            value => value.EventKind == "ArtifactCustodyReconciliationAttempt"));
        Assert.Contains(logger.Entries, entry => entry.Level == LogLevel.Warning
            && entry.Message.Contains("could not be recorded", StringComparison.Ordinal));
    }

    private static Guid AddPendingVersion(PegasusDbContext db, Guid caseId, int ordinal)
    {
        var documentId = Guid.NewGuid();
        var versionId = Guid.NewGuid();
        db.Add(new CaseDocumentEntity
        {
            Id = documentId,
            CaseId = caseId,
            Ordinal = ordinal,
            SourceOccurrenceIdentity = $"pending-{ordinal}"
        });
        db.Add(new DocumentVersionEntity
        {
            Id = versionId,
            DocumentId = documentId,
            Version = 1,
            FileName = $"pending-{ordinal}.pdf",
            MediaType = "application/pdf",
            ContentLength = 0,
            Sha256 = Convert.ToHexString(SHA256.HashData([])).ToLowerInvariant(),
            PendingContentStorageKey = $"pending-{ordinal}",
            CustodyStatus = DocumentCustodyStatus.Pending,
            CreatedAtUtc = DateTimeOffset.UnixEpoch.AddMinutes(ordinal),
            CreatedBy = "test",
            IsCurrent = true
        });
        db.Add(new DocumentOccurrenceEntity
        {
            Id = Guid.NewGuid(),
            CaseId = caseId,
            DocumentId = documentId,
            VersionId = versionId,
            Ordinal = ordinal,
            SemanticRole = DocumentSemanticRole.OriginalSource,
            Source = DocumentSource.Generated,
            SourceOccurrenceIdentity = $"pending-{ordinal}",
            RecordedAtUtc = DateTimeOffset.UnixEpoch.AddMinutes(ordinal),
            OperationKey = $"pending-{ordinal}"
        });
        return versionId;
    }

    /// <summary>
    /// A retained attempt defaults to a reason that does not delay the version
    /// (a contended series file); pass <c>CaseRootUnavailable</c> for the one that does.
    /// </summary>
    private static void AddAttempt(
        PegasusDbContext db,
        Guid versionId,
        string outcome,
        DateTimeOffset occurredAtUtc,
        string? retainedReason = null) =>
        db.Add(new ActionHistoryEntity
        {
            Id = Guid.NewGuid(),
            AggregateType = nameof(DocumentVersionEntity),
            AggregateId = versionId.ToString(),
            EventKind = "ArtifactCustodyReconciliationAttempt",
            ActorKind = nameof(ActorKind.SystemWorker),
            ActorSubjectId = "artifact-custody-reconciliation",
            ActorRolesJson = "[]",
            OccurredAtUtc = occurredAtUtc,
            Outcome = outcome,
            CorrelationId = versionId.ToString(),
            Reason = outcome == "Failed" ? "IOException" : retainedReason ?? "SeriesFileContended"
        });

    [Fact]
    public async Task SystemWorkerMayRetainCaseArtifactThroughExecuteSystemWorkRight()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var caseId = await SeedCaseAsync(database);
        await using var scope = database.CreateAsyncScope();
        var factory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>();
        var custody = new EfCaseArtifactCustody(
            factory, new SuccessfulContentStore(), new MemoryArtifactStore(), TimeProvider.System);
        var bytes = "worker evidence"u8.ToArray();

        var result = await custody.RetainAsync(
            ArtifactRequest(ActionActor.SystemWorker("custody-reconciler"), caseId, bytes), default);

        Assert.Equal(CaseArtifactCustodyDisposition.Confirmed, result.Disposition);
        await Assert.ThrowsAsync<StaffAuthorizationException>(() => custody.RetainAsync(
            ArtifactRequest(ActionActor.Principal(Guid.NewGuid()), caseId, bytes), default));
    }

    /// <summary>
    /// A file custody confirms on a Case is published to the read cache while
    /// its staged bytes are still in hand, under its version, and only once the
    /// version is confirmed and committed: the cache row refers to the version
    /// row, so an earlier publish could not even be recorded. A replay files
    /// nothing and publishes nothing.
    /// </summary>
    [Fact]
    public async Task AConfirmedCaseArtifactIsPublishedToTheReadCacheOnceItsVersionHasCommitted()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var caseId = await SeedCaseAsync(database);
        await using var scope = database.CreateAsyncScope();
        var factory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>();
        var statusWhenPublished = new List<DocumentCustodyStatus>();
        var publisher = new RecordingCachePublisher(async key =>
        {
            await using var db = await factory.CreateDbContextAsync();
            statusWhenPublished.Add((await db.Set<DocumentVersionEntity>().AsNoTracking()
                .SingleAsync(version => version.Id == key.DocumentVersionId)).CustodyStatus);
        });
        var custody = new EfCaseArtifactCustody(
            factory,
            new SuccessfulContentStore(),
            new MemoryArtifactStore(),
            TimeProvider.System,
            cachePublisher: publisher);
        var bytes = "a report the caller filed and still holds"u8.ToArray();
        var request = ArtifactRequest(ActionActor.Staff(Guid.NewGuid(), [StaffRole.Engineer]), caseId, bytes);

        var result = await custody.RetainAsync(request, default);
        var replay = await custody.RetainAsync(
            request with { Content = new MemoryStream(bytes, writable: false) }, default);

        Assert.Equal(CaseArtifactCustodyDisposition.Confirmed, result.Disposition);
        Assert.Equal(result.VersionId, replay.VersionId);
        var published = Assert.Single(publisher.Published);
        Assert.Equal(DocumentContentCacheKey.ForVersion(result.VersionId!.Value), published.Key);
        Assert.Equal(bytes, published.Bytes);
        Assert.Equal(Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant(), published.Sha256);
        Assert.Equal(bytes.LongLength, published.ContentLength);
        Assert.Equal([DocumentCustodyStatus.Confirmed], statusWhenPublished);
    }

    /// <summary>
    /// The read cache is an optimisation, never the record: when the blob store
    /// cannot take the copy the filing is still confirmed, and no cache entry
    /// exists for the first read to trip over.
    /// </summary>
    [Fact]
    public async Task ACachePublishThatFailsLeavesTheFilingConfirmed()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var caseId = await SeedCaseAsync(database);
        await using var scope = database.CreateAsyncScope();
        var factory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>();
        var box = new BoxContentClient(
            new(
                new Uri("https://api.box.com/2.0/"),
                new Uri("https://upload.box.com/api/2.0/"),
                HoldingBox.RootId,
                "test", "test", "test", "test", "test", "test", HoldingBox.HoldingFolderId),
            new HttpClient(new HoldingBoxHandler(new HoldingBox())),
            new StaticBoxAuthorizationHeaderProvider(),
            TimeProvider.System,
            new MemoryCache(new MemoryCacheOptions()));
        var cache = new CachedDocumentContentStore(
            factory, new UnavailableCacheContainer(), box, TimeProvider.System);
        var custody = new EfCaseArtifactCustody(
            factory,
            new SuccessfulContentStore(),
            new MemoryArtifactStore(),
            TimeProvider.System,
            cachePublisher: cache);

        var result = await custody.RetainAsync(
            ArtifactRequest(
                ActionActor.Staff(Guid.NewGuid(), [StaffRole.Engineer]),
                caseId,
                "filed while the cache is down"u8.ToArray()),
            default);

        Assert.Equal(CaseArtifactCustodyDisposition.Confirmed, result.Disposition);
        await using var db = await database.CreateContextAsync();
        Assert.Equal(
            DocumentCustodyStatus.Confirmed,
            (await db.Set<DocumentVersionEntity>().SingleAsync()).CustodyStatus);
        Assert.Empty(await db.Set<DocumentContentCacheEntryEntity>().ToArrayAsync());
    }

    /// <summary>
    /// A version the Worker's reconciliation files later is published the same
    /// way, from the bytes it read from the pending copy.
    /// </summary>
    [Fact]
    public async Task AVersionFiledByReconciliationIsPublishedToTheReadCache()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var caseId = await SeedCaseAsync(database);
        await using var scope = database.CreateAsyncScope();
        var factory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>();
        var content = new FailFirstContentStore();
        var artifacts = new MemoryArtifactStore();
        var custody = new EfCaseArtifactCustody(factory, content, artifacts, TimeProvider.System);
        var bytes = "filed later by reconciliation"u8.ToArray();
        await Assert.ThrowsAsync<IOException>(() => custody.RetainAsync(
            ArtifactRequest(ActionActor.Staff(Guid.NewGuid(), [StaffRole.Engineer]), caseId, bytes), default));
        var publisher = new RecordingCachePublisher();

        var reconciled = await new ReconcilePendingArtifactCustody(
                factory, content, artifacts, PastInlineFilingGrace(), publisher)
            .ExecuteAsync(10, default);

        Assert.Equal(1, reconciled.Confirmed);
        await using var db = await database.CreateContextAsync();
        var version = await db.Set<DocumentVersionEntity>().SingleAsync();
        var published = Assert.Single(publisher.Published);
        Assert.Equal(DocumentContentCacheKey.ForVersion(version.Id), published.Key);
        Assert.Equal(bytes, published.Bytes);
        Assert.Equal(version.Sha256, published.Sha256);
        Assert.Equal(version.ContentLength, published.ContentLength);
    }

    /// <summary>
    /// A full-size original is the next version of its photo's own Case image:
    /// (docs/product/photo-capture.md Routing and filing): one document, two versions, the one
    /// occurrence now naming the original, with its tags and report place
    /// untouched; Box takes the bytes as the next version of the photo's file.
    /// The same bytes again answer the version they made, and
    /// different bytes over an image that already has a later version are
    /// refused.
    /// </summary>
    [Fact]
    public async Task AnOriginalFilesAsTheNextVersionOfTheSameImageAndTheOccurrenceFollowsIt()
    {
        var root = Path.Combine(Path.GetTempPath(), "Pegasus.ArtifactVersions", Guid.NewGuid().ToString("N"));
        try
        {
            await using var database = await LocalDbTestDatabase.CreateAsync(
                localArtifactRootFactory: _ => root);
            var caseId = await SeedCaseAsync(database);
            await using var scope = database.CreateAsyncScope();
            var factory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>();
            var quarantine = scope.ServiceProvider.GetRequiredService<IIntakeQuarantineArtifactStore>();
            var store = new SeriesRecordingContentStore();
            var custody = new EfCaseArtifactCustody(factory, store, quarantine, TimeProvider.System);
            var staff = ActionActor.Staff(Guid.NewGuid(), [StaffRole.Engineer]);
            var photo = "compressed photo bytes"u8.ToArray();
            var filed = await custody.RetainAsync(
                new(
                    staff, caseId, null, Guid.NewGuid().ToString("N"), "photo:1",
                    "02-03 Front driver corner closer.jpg", "image/jpeg", photo.LongLength,
                    Convert.ToHexStringLower(SHA256.HashData(photo)), new MemoryStream(photo, writable: false),
                    SemanticRole: DocumentSemanticRole.Image, Source: DocumentSource.Intake),
                CancellationToken.None);
            Assert.Equal(CaseArtifactCustodyDisposition.Confirmed, filed.Disposition);
            await using (var db = await database.CreateContextAsync())
            {
                // What staff did to the photo before the original arrived.
                var occurrence = await db.Set<DocumentOccurrenceEntity>().SingleAsync(value => value.Id == filed.OccurrenceId);
                occurrence.InReport = false;
                occurrence.SupportingOrder = 3;
                db.Add(new DocumentOccurrenceTagEntity
                {
                    OccurrenceId = occurrence.Id,
                    TagId = ImageTagVocabulary.ThirdPartyId,
                    AppliedByKind = "Staff",
                    AppliedBySubjectId = staff.SubjectId,
                    AppliedAtUtc = DateTimeOffset.UtcNow,
                    OperationKey = "tag:1"
                });
                await db.SaveChangesAsync();
            }

            var original = "full-size original bytes"u8.ToArray();
            var worker = ActionActor.SystemWorker("photo-capture-original");
            CaseArtifactVersionRequest Request(byte[] content) => new(
                worker, caseId, filed.OccurrenceId!.Value, "02-03 Front driver corner closer.jpg", "image/jpeg",
                content.LongLength, Convert.ToHexStringLower(SHA256.HashData(content)),
                new MemoryStream(content, writable: false));

            var result = await custody.RetainNextVersionAsync(Request(original), CancellationToken.None);

            Assert.Equal(CaseArtifactCustodyDisposition.Confirmed, result.Disposition);
            Assert.Equal(filed.DocumentId, result.DocumentId);
            Assert.Equal(filed.OccurrenceId, result.OccurrenceId);
            Assert.NotEqual(filed.VersionId, result.VersionId);
            Assert.Equal(filed.BoxFileId, store.Addresses[^1].SeriesBoxFileId);
            Assert.Equal(2, store.Addresses[^1].Version);
            Assert.Equal(filed.BoxFileId, result.BoxFileId);
            Assert.NotEqual(filed.BoxVersionId, result.BoxVersionId);
            await using (var db = await database.CreateContextAsync())
            {
                Assert.Equal(1, await db.Set<CaseDocumentEntity>().CountAsync(value => value.CaseId == caseId));
                var versions = await db.Set<DocumentVersionEntity>()
                    .Where(value => value.DocumentId == filed.DocumentId)
                    .OrderBy(value => value.Version)
                    .ToListAsync();
                Assert.Equal(2, versions.Count);
                Assert.False(versions[0].IsCurrent);
                Assert.Equal(DocumentCustodyStatus.Confirmed, versions[0].CustodyStatus);
                Assert.True(versions[1].IsCurrent);
                Assert.Equal(DocumentCustodyStatus.Confirmed, versions[1].CustodyStatus);
                Assert.Equal(result.VersionId, versions[1].Id);
                Assert.Equal(original.LongLength, versions[1].ContentLength);
                var occurrence = await db.Set<DocumentOccurrenceEntity>().SingleAsync(value => value.CaseId == caseId);
                Assert.Equal(filed.OccurrenceId, occurrence.Id);
                Assert.Equal(result.VersionId, occurrence.VersionId);
                Assert.False(occurrence.InReport);
                Assert.Equal(3, occurrence.SupportingOrder);
                Assert.Equal(1, await db.Set<DocumentOccurrenceTagEntity>().CountAsync(value => value.OccurrenceId == occurrence.Id));
            }

            var writes = store.Addresses.Count;
            var replay = await custody.RetainNextVersionAsync(Request(original), CancellationToken.None);
            Assert.Equal(CaseArtifactCustodyDisposition.Confirmed, replay.Disposition);
            Assert.Equal(result.VersionId, replay.VersionId);
            Assert.Equal(writes, store.Addresses.Count);

            // Different bytes are a further version of the same image, on the same Box file.
            var further = await custody.RetainNextVersionAsync(Request("another original"u8.ToArray()), CancellationToken.None);
            Assert.Equal(CaseArtifactCustodyDisposition.Confirmed, further.Disposition);
            Assert.Equal(3, store.Addresses[^1].Version);
            Assert.Equal(filed.BoxFileId, store.Addresses[^1].SeriesBoxFileId);
            await using (var db = await database.CreateContextAsync())
            {
                Assert.Equal(3, await db.Set<DocumentVersionEntity>().CountAsync(value => value.DocumentId == filed.DocumentId));
                Assert.Equal(further.VersionId, (await db.Set<DocumentOccurrenceEntity>().SingleAsync(value => value.Id == filed.OccurrenceId)).VersionId);
            }
        }
        finally
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }

    /// <summary>
    /// A version is only added through the occurrence that names the image's
    /// current version: an occurrence left on a superseded version, as a staff
    /// add with the same source identity leaves one, is refused.
    /// </summary>
    [Fact]
    public async Task AnOccurrenceThatNoLongerNamesTheCurrentVersionTakesNoFurtherVersion()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var caseId = await SeedCaseAsync(database);
        await using var scope = database.CreateAsyncScope();
        var factory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>();
        var store = new SeriesRecordingContentStore();
        var custody = new EfCaseArtifactCustody(factory, store, new MemoryArtifactStore(), TimeProvider.System);
        var photo = "compressed photo bytes"u8.ToArray();
        var filed = await custody.RetainAsync(
            new(
                ActionActor.Staff(Guid.NewGuid(), [StaffRole.Engineer]), caseId, null, Guid.NewGuid().ToString("N"), "photo:1",
                "01-01 Front.jpg", "image/jpeg", photo.LongLength,
                Convert.ToHexStringLower(SHA256.HashData(photo)), new MemoryStream(photo, writable: false),
                SemanticRole: DocumentSemanticRole.Image, Source: DocumentSource.Intake),
            CancellationToken.None);
        await using (var db = await database.CreateContextAsync())
        {
            var first = await db.Set<DocumentVersionEntity>().SingleAsync(value => value.Id == filed.VersionId);
            first.IsCurrent = false;
            db.Add(new DocumentVersionEntity
            {
                Id = Guid.NewGuid(),
                DocumentId = first.DocumentId,
                Version = 2,
                FileName = first.FileName,
                MediaType = first.MediaType,
                ContentLength = 3,
                Sha256 = new string('b', 64),
                CustodyStatus = DocumentCustodyStatus.Confirmed,
                CreatedAtUtc = DateTimeOffset.UtcNow,
                CreatedBy = "Staff:test",
                IsCurrent = true,
                BoxFileId = "box-file-other",
                BoxVersionId = "box-version-other"
            });
            await db.SaveChangesAsync();
        }

        var original = "full-size original bytes"u8.ToArray();
        await Assert.ThrowsAsync<InvalidOperationException>(() => custody.RetainNextVersionAsync(
            new(
                ActionActor.SystemWorker("photo-capture-original"), caseId, filed.OccurrenceId!.Value, "01-01 Front.jpg", "image/jpeg",
                original.LongLength, Convert.ToHexStringLower(SHA256.HashData(original)),
                new MemoryStream(original, writable: false)),
            CancellationToken.None));
        await using (var check = await database.CreateContextAsync())
        {
            Assert.Equal(2, await check.Set<DocumentVersionEntity>().CountAsync(value => value.DocumentId == filed.DocumentId));
        }
    }

    /// <summary>
    /// An original whose upload failed is a pending version the photo's
    /// occurrence names, so reconciliation finds it like any other and files
    /// it onto the photo's own Box file.
    /// </summary>
    [Fact]
    public async Task AnOriginalLeftPendingIsFiledByReconciliationOntoThePhotosOwnBoxFile()
    {
        var root = Path.Combine(Path.GetTempPath(), "Pegasus.ArtifactVersions", Guid.NewGuid().ToString("N"));
        try
        {
            await using var database = await LocalDbTestDatabase.CreateAsync(
                localArtifactRootFactory: _ => root);
            var caseId = await SeedCaseAsync(database);
            await using var scope = database.CreateAsyncScope();
            var factory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>();
            var intake = scope.ServiceProvider.GetRequiredService<IIntakeArtifactStore>();
            var quarantine = scope.ServiceProvider.GetRequiredService<IIntakeQuarantineArtifactStore>();
            var store = new SeriesRecordingContentStore();
            var custody = new EfCaseArtifactCustody(factory, store, quarantine, TimeProvider.System);
            var photo = "compressed photo bytes"u8.ToArray();
            var filed = await custody.RetainAsync(
                new(
                    ActionActor.Staff(Guid.NewGuid(), [StaffRole.Engineer]), caseId, null, Guid.NewGuid().ToString("N"), "photo:1",
                    "01-01 Front.jpg", "image/jpeg", photo.LongLength,
                    Convert.ToHexStringLower(SHA256.HashData(photo)), new MemoryStream(photo, writable: false),
                    SemanticRole: DocumentSemanticRole.Image, Source: DocumentSource.Intake),
                CancellationToken.None);
            var original = "full-size original bytes"u8.ToArray();
            var request = new CaseArtifactVersionRequest(
                ActionActor.SystemWorker("photo-capture-original"), caseId, filed.OccurrenceId!.Value, "01-01 Front.jpg", "image/jpeg",
                original.LongLength, Convert.ToHexStringLower(SHA256.HashData(original)),
                new MemoryStream(original, writable: false));

            store.FailNext = 1;
            await Assert.ThrowsAsync<IOException>(() => custody.RetainNextVersionAsync(request, CancellationToken.None));
            Guid pendingVersionId;
            await using (var db = await database.CreateContextAsync())
            {
                var pending = await db.Set<DocumentVersionEntity>().SingleAsync(value => value.CustodyStatus == DocumentCustodyStatus.Pending);
                pendingVersionId = pending.Id;
                Assert.True(pending.IsCurrent);
                Assert.Equal(2, pending.Version);
                var occurrence = await db.Set<DocumentOccurrenceEntity>().SingleAsync(value => value.Id == filed.OccurrenceId);
                Assert.Equal(pending.Id, occurrence.VersionId);
            }

            var reconciled = await new ReconcilePendingArtifactCustody(
                factory, store, intake, PastInlineFilingGrace()).ExecuteAsync(10, CancellationToken.None);

            Assert.Equal(1, reconciled.Confirmed);
            Assert.Equal(pendingVersionId, store.Addresses[^1].VersionId);
            Assert.Equal(filed.BoxFileId, store.Addresses[^1].SeriesBoxFileId);
            await using (var db = await database.CreateContextAsync())
            {
                var confirmed = await db.Set<DocumentVersionEntity>().SingleAsync(value => value.Id == pendingVersionId);
                Assert.Equal(DocumentCustodyStatus.Confirmed, confirmed.CustodyStatus);
                Assert.Equal(filed.BoxFileId, confirmed.BoxFileId);
                Assert.True(confirmed.IsCurrent);
            }
        }
        finally
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }

    private static CaseArtifactCustodyRequest ArtifactRequest(
        ActionActor actor, Guid caseId, byte[] content) => new(
        actor, caseId, null, $"test:{Guid.NewGuid():N}", $"test:{Guid.NewGuid():N}",
        "evidence.txt", "text/plain", content.LongLength,
        Convert.ToHexString(SHA256.HashData(content)),
        new MemoryStream(content, writable: false));

    /// <summary>
    /// A Case with its origin receipt: a workflow Case in Not ready, or a
    /// Triage Case, which has a Triage row and no workflow.
    /// </summary>
    private static async Task<Guid> SeedCaseAsync(LocalDbTestDatabase database, bool triage = false)
    {
        await using var db = await database.CreateContextAsync();
        var seeded = await SeededPrincipals.QdosAsync(db);
        var receiptId = Guid.NewGuid();
        var caseId = Guid.NewGuid();
        if (triage)
        {
            db.Triage.Add(new TriageEntity
            {
                CaseId = caseId,
                NormalizedVehicleRegistration = "AB12CDE",
                State = "open",
                CreatedAtUtc = DateTimeOffset.UtcNow,
                CreationOperationKey = $"triage:{caseId:N}",
                Version = 0,
                ConcurrencyToken = Guid.NewGuid()
            });
        }
        else
        {
            db.CaseWorkflows.Add(new CaseWorkflowEntity
            {
                CaseId = caseId,
                State = "NotReady",
                Version = 0,
                ConcurrencyToken = Guid.NewGuid(),
            });
        }
        db.AddRange(
            new IntakeReceiptEntity
            {
                Id = receiptId,
                SourceFileName = "source.eml",
                MediaType = "message/rfc822",
                SourceLength = 1,
                SourceHash = new string('0', 64),
                SourceChannel = "manual_upload",
                ExternalReceiptToken = $"recovery:{Guid.NewGuid():N}",
                ReceivedAtUtc = DateTimeOffset.UtcNow,
                ProcessedAtUtc = DateTimeOffset.UtcNow,
                SourceReaderKey = "test",
                SourceReaderVersion = "1",
                Decision = "case_created",
                DecisionReason = "Test.",
                EvidenceJson = "[]",
                FieldsJson = "[]",
                OcrCandidatesJson = "[]"
            },
            new CaseEntity
            {
                Id = caseId,
                PrincipalId = seeded.Id,
                SequenceLineageId = seeded.SequenceLineageId,
                Year = 2031,
                Sequence = 1,
                Reference = "QDOS001",
                Type = triage ? "triage" : "inspection",
                InitialState = triage ? null : "NotReady",
                CustodyState = "confirmed",
                OriginIntakeReceiptId = receiptId,
                CustodyRootRemoteId = "case-root",
                CreatedAtUtc = DateTimeOffset.UtcNow,
                ConcurrencyToken = Guid.NewGuid()
            });
        await db.SaveChangesAsync();
        return caseId;
    }

    /// <summary>
    /// A second receipt with one retained asset, actively associated with the
    /// Case by <paramref name="associatedBy"/>, and the automatic filing of
    /// that asset planned at <paramref name="expectedCaseVersion"/>, as
    /// <see cref="PromoteAssociatedIntakeCaseEvidence"/> sends it. With
    /// <paramref name="planned"/>, the receipt's plan is recorded too (no
    /// selected photographs), so the filing's confirmation completes it.
    /// </summary>
    private static async Task<CaseArtifactCustodyRequest> AssociatedEvidenceRequestAsync(
        LocalDbTestDatabase database,
        Guid caseId,
        ActorKind associatedBy,
        long expectedCaseVersion,
        byte[] content,
        bool planned = false)
    {
        var receiptId = Guid.NewGuid();
        var assetId = Guid.NewGuid();
        var hash = Convert.ToHexStringLower(SHA256.HashData(content));
        await using (var db = await database.CreateContextAsync())
        {
            db.AddRange(
                new IntakeReceiptEntity
                {
                    Id = receiptId,
                    SourceFileName = "evidence.eml",
                    MediaType = "message/rfc822",
                    SourceLength = content.Length,
                    SourceHash = hash,
                    SourceChannel = "manual_upload",
                    ExternalReceiptToken = $"associated:{receiptId:N}",
                    ReceivedAtUtc = DateTimeOffset.UtcNow,
                    ProcessedAtUtc = DateTimeOffset.UtcNow,
                    SourceReaderKey = "test",
                    SourceReaderVersion = "1",
                    Decision = "needs_sorting",
                    DecisionReason = "Test.",
                    EvidenceJson = "[]",
                    FieldsJson = "[]",
                    OcrCandidatesJson = "[]"
                },
                new IntakeAssetEntity
                {
                    Id = assetId,
                    IntakeReceiptId = receiptId,
                    SourceLabel = "uploaded evidence.eml",
                    FileName = "evidence.txt",
                    MediaType = "text/plain",
                    Kind = "source",
                    Disposition = "source",
                    ContentLength = content.Length,
                    ContentHash = hash,
                    StorageKey = $"retained/{receiptId:N}"
                },
                new IntakeManualAssociationEntity
                {
                    IntakeReceiptId = receiptId,
                    CaseId = caseId,
                    IsActive = true,
                    Version = 1,
                    LinkedAtUtc = DateTimeOffset.UtcNow,
                    ActorKind = associatedBy.ToString(),
                    ActorSubjectId = "test",
                    ActorRolesJson = "[]",
                    LastOperationKey = $"link:{receiptId:N}"
                });
            if (planned)
            {
                db.Add(new IntakeMutationHistoryEntity
                {
                    Id = Guid.NewGuid(),
                    IntakeReceiptId = receiptId,
                    CaseId = caseId,
                    EventType = "intake_case_evidence_promotion_started",
                    ActorKind = nameof(ActorKind.SystemWorker),
                    ActorSubjectId = "intake-processing",
                    ActorRolesJson = "[]",
                    Reason = "Test.",
                    OperationKey = AutomaticCaseEvidencePromotionOperationKey.Plan(receiptId),
                    RequestFingerprint = new string('e', 64),
                    OccurredAtUtc = DateTimeOffset.UtcNow,
                    ExpectedCaseVersion = expectedCaseVersion,
                    BeforeCaseVersion = expectedCaseVersion,
                    AfterCaseVersion = expectedCaseVersion,
                    AfterJson = JsonSerializer.Serialize(new AutomaticCaseEvidencePromotionPlan([assetId], false))
                });
            }
            await db.SaveChangesAsync();
        }

        return new(
            ActionActor.SystemWorker("intake-processing"),
            caseId,
            receiptId,
            assetId.ToString("N"),
            AutomaticCaseEvidencePromotionOperationKey.For(caseId, receiptId, assetId),
            "evidence.txt",
            "text/plain",
            content.LongLength,
            hash,
            new MemoryStream(content, writable: false),
            Source: DocumentSource.Intake,
            ExpectedCaseVersion: expectedCaseVersion,
            IsAutomaticIntakeEvidencePromotion: true);
    }

    /// <summary>A context factory over the test database with the given interceptors.</summary>
    private static PooledDbContextFactory<PegasusDbContext> InterceptedFactory(
        LocalDbTestDatabase database, params IInterceptor[] interceptors) =>
        new(new DbContextOptionsBuilder<PegasusDbContext>()
            .UseSqlServer(database.ConnectionString)
            .AddInterceptors(interceptors)
            .Options);

    /// <summary>The number of the first SQL error in the exception's chain.</summary>
    private static int? SqlErrorNumber(Exception? exception) => exception switch
    {
        null => null,
        SqlException sql => sql.Number,
        _ => SqlErrorNumber(exception.InnerException)
    };

    /// <summary>
    /// A SqlException with the given error number, built through SqlClient's
    /// internal factory as <c>StoreConcurrencyRetryTests</c> builds one.
    /// </summary>
    private static SqlException Sql(int number)
    {
        const BindingFlags all = BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
        Type[] errorParameters =
            [typeof(int), typeof(byte), typeof(byte), typeof(string), typeof(string), typeof(string), typeof(int), typeof(Exception)];
        var error = typeof(SqlError).GetConstructor(all, binder: null, errorParameters, modifiers: null)!
            .Invoke([number, (byte)0, (byte)0, "server", "sample error", string.Empty, 1, null]);
        var errors = typeof(SqlErrorCollection).GetConstructor(all, binder: null, Type.EmptyTypes, modifiers: null)!
            .Invoke([]);
        typeof(SqlErrorCollection).GetMethod("Add", all, [typeof(SqlError)])!.Invoke(errors, [error]);
        return (SqlException)typeof(SqlException)
            .GetMethod("CreateException", all, [typeof(SqlErrorCollection), typeof(string), typeof(Guid), typeof(Exception)])!
            .Invoke(null, [errors, "16.0.0", Guid.NewGuid(), null])!;
    }

    /// <summary>Counts the contexts it hands out.</summary>
    private sealed class CountingContextFactory(
        IDbContextFactory<PegasusDbContext> inner) : IDbContextFactory<PegasusDbContext>
    {
        private int created;

        public int Created => created;

        public PegasusDbContext CreateDbContext()
        {
            Interlocked.Increment(ref created);
            return inner.CreateDbContext();
        }

        public Task<PegasusDbContext> CreateDbContextAsync(CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref created);
            return inner.CreateDbContextAsync(cancellationToken);
        }
    }

    /// <summary>
    /// Throws a deadlock (SQL 1205) once, from the first command whose text
    /// contains <paramref name="fragment"/>.
    /// </summary>
    private sealed class DeadlockOnceInterceptor(string fragment) : DbCommandInterceptor
    {
        private int thrown;

        public int Thrown => thrown;

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default)
        {
            ThrowOnce(command);
            return ValueTask.FromResult(result);
        }

        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<int> result,
            CancellationToken cancellationToken = default)
        {
            ThrowOnce(command);
            return ValueTask.FromResult(result);
        }

        private void ThrowOnce(DbCommand command)
        {
            if (fragment.Split('|').All(part => command.CommandText.Contains(part, StringComparison.Ordinal))
                && Interlocked.CompareExchange(ref thrown, 1, 0) == 0)
            {
                throw Sql(1205);
            }
        }
    }

    /// <summary>
    /// Holds each of the first <paramref name="writers"/> inserts into
    /// <c>[CaseDocuments]</c> until all of them have arrived, so racing writers
    /// have all read the same next ordinal; later commands pass straight
    /// through. A writer that never arrives, such as one waiting on a lock
    /// another holds here, fails the wait instead of hanging the test.
    /// </summary>
    private sealed class DocumentInsertBarrier(int writers) : DbCommandInterceptor
    {
        private readonly TaskCompletionSource allArrived = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int inserts;

        public int Inserts => inserts;

        public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default)
        {
            await ArriveAsync(command, cancellationToken);
            return result;
        }

        public override async ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<int> result,
            CancellationToken cancellationToken = default)
        {
            await ArriveAsync(command, cancellationToken);
            return result;
        }

        private async Task ArriveAsync(DbCommand command, CancellationToken cancellationToken)
        {
            if (!command.CommandText.Contains("INSERT INTO [CaseDocuments]", StringComparison.Ordinal))
            {
                return;
            }
            var arrival = Interlocked.Increment(ref inserts);
            if (arrival > writers)
            {
                return;
            }
            if (arrival == writers)
            {
                allArrived.TrySetResult();
            }
            await allArrived.Task.WaitAsync(TimeSpan.FromSeconds(30), cancellationToken);
        }
    }

    /// <summary>
    /// Sets each connection's lock wait to none, so a statement that meets a
    /// lock another session holds fails at once with SQL 1222.
    /// </summary>
    private sealed class NoLockWaitInterceptor : DbConnectionInterceptor
    {
        public override async Task ConnectionOpenedAsync(
            DbConnection connection, ConnectionEndEventData eventData,
            CancellationToken cancellationToken = default)
        {
            await using var command = connection.CreateCommand();
            command.CommandText = "SET LOCK_TIMEOUT 0";
            await command.ExecuteNonQueryAsync(cancellationToken);
        }
    }

    private sealed class FailFirstContentStore(Exception? failure = null) : IDocumentContentStore
    {
        private int calls;
        public List<ManagedDocumentContentAddress> Addresses { get; } = [];

        public Task<DocumentContentWriteResult> StoreVersionAsync(
            ManagedDocumentContentAddress address,
            ReadOnlyMemory<byte> content,
            string expectedSha256,
            CancellationToken cancellationToken)
        {
            Addresses.Add(address);
            if (Interlocked.Increment(ref calls) == 1)
            {
                throw failure ?? new IOException("Injected pre-write dependency failure.");
            }
            return Task.FromResult(new DocumentContentWriteResult(
                DocumentContentWriteDisposition.Created, null, null));
        }

        public Task<DocumentContentWriteResult> StoreVersionAsync(
            ManagedDocumentContentAddress address,
            Stream content,
            long contentLength,
            string expectedSha256,
            CancellationToken cancellationToken)
        {
            Addresses.Add(address);
            if (Interlocked.Increment(ref calls) == 1)
            {
                throw failure ?? new IOException("Injected pre-write dependency failure.");
            }
            return Task.FromResult(new DocumentContentWriteResult(
                DocumentContentWriteDisposition.Created, null, null));
        }

        public Task StoreAsync(Guid caseId, string caseReference, Guid versionId, ReadOnlyMemory<byte> content, string expectedSha256, CancellationToken cancellationToken) =>
            throw new NotSupportedException();
        public Task<Stream> OpenReadAsync(Guid caseId, string caseReference, Guid versionId, string expectedSha256, long expectedLength, CancellationToken cancellationToken) =>
            throw new NotSupportedException();
        public Task DeleteAsync(Guid caseId, string caseReference, Guid versionId, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("A failed save must not delete remote content.");
    }

    private sealed class FixedClock(DateTimeOffset utcNow) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => utcNow;
    }

    /// <summary>
    /// A sweep clock past the inline-filing grace of a version recorded now, so
    /// a test can reconcile what its request has just left pending.
    /// </summary>
    private static FixedClock PastInlineFilingGrace() =>
        new(DateTimeOffset.UtcNow + PendingCustodyRetryPolicy.InlineFilingGrace + TimeSpan.FromSeconds(1));

    /// <summary>Fails the context creation with the given call number, and only that one.</summary>
    private sealed class ThrowingContextFactory(
        IDbContextFactory<PegasusDbContext> inner, int throwOnCall) : IDbContextFactory<PegasusDbContext>
    {
        private int calls;

        public PegasusDbContext CreateDbContext() =>
            Interlocked.Increment(ref calls) == throwOnCall
                ? throw new InvalidOperationException("Injected context creation failure.")
                : inner.CreateDbContext();

        public Task<PegasusDbContext> CreateDbContextAsync(CancellationToken cancellationToken = default) =>
            Interlocked.Increment(ref calls) == throwOnCall
                ? throw new InvalidOperationException("Injected context creation failure.")
                : inner.CreateDbContextAsync(cancellationToken);
    }

    private sealed class RecordingLogger : ILogger<ReconcilePendingArtifactCustody>
    {
        public List<(LogLevel Level, string Message, Exception? Exception)> Entries { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter) =>
            Entries.Add((logLevel, formatter(state, exception), exception));
    }

    private sealed class CountingArtifactStore(ReadOnlyMemory<byte>? content = null)
        : IIntakeArtifactStore, IIntakeQuarantineArtifactStore
    {
        public int ReadCount { get; private set; }
        public Task<string> StoreAsync(string contentHash, ReadOnlyMemory<byte> content, CancellationToken cancellationToken) =>
            throw new NotSupportedException();
        public Task<StagedArtifactInventoryItem> StageAsync(Guid stagedReceiptId, string contentHash,
            Stream content, long contentLength, DateTimeOffset firstSeenAtUtc,
            CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<ReadOnlyMemory<byte>?> ReadByHashAsync(string contentHash, CancellationToken cancellationToken) =>
            Task.FromResult<ReadOnlyMemory<byte>?>(null);
        public Task<ReadOnlyMemory<byte>?> ReadAsync(string storageKey, CancellationToken cancellationToken)
        {
            ReadCount++;
            return Task.FromResult(content);
        }
        public Task<IntakeQuarantineArtifact> StoreStreamAsync(
            Stream content, long contentLength, CancellationToken cancellationToken) =>
            throw new NotSupportedException();
        public Task VerifyAsync(IntakeQuarantineArtifact artifact, CancellationToken cancellationToken) =>
            throw new NotSupportedException();
    }

    /// <summary>A cache container whose blobs refuse every upload.</summary>
    private sealed class UnavailableCacheContainer : BlobContainerClient
    {
        public override BlobClient GetBlobClient(string blobName) => new UnavailableCacheBlob();
    }

    private sealed class UnavailableCacheBlob : BlobClient
    {
        public override Task<Response<BlobContentInfo>> UploadAsync(
            Stream content,
            BlobUploadOptions options,
            CancellationToken cancellationToken = default) =>
            Task.FromException<Response<BlobContentInfo>>(
                new RequestFailedException(503, "The blob store is unavailable."));
    }

    /// <summary>
    /// Writes every version. <paramref name="duringWrite"/> runs inside the
    /// request's write, between its record and confirm steps.
    /// </summary>
    private sealed class SuccessfulContentStore(Func<Task>? duringWrite = null) : IDocumentContentStore
    {
        private int writes;
        public int WriteCount => writes;
        public Task<DocumentContentWriteResult> StoreVersionAsync(
            ManagedDocumentContentAddress address, ReadOnlyMemory<byte> content,
            string expectedSha256, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref writes);
            return Task.FromResult(new DocumentContentWriteResult(
                DocumentContentWriteDisposition.Created, null, null));
        }
        public async Task<DocumentContentWriteResult> StoreVersionAsync(
            ManagedDocumentContentAddress address, Stream content, long contentLength,
            string expectedSha256, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref writes);
            if (duringWrite is not null)
            {
                await duringWrite();
            }
            return new DocumentContentWriteResult(DocumentContentWriteDisposition.Created, null, null);
        }
        public Task StoreAsync(Guid caseId, string caseReference, Guid versionId, ReadOnlyMemory<byte> content, string expectedSha256, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<Stream> OpenReadAsync(Guid caseId, string caseReference, Guid versionId, string expectedSha256, long expectedLength, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task DeleteAsync(Guid caseId, string caseReference, Guid versionId, CancellationToken cancellationToken) => Task.CompletedTask;
    }

    /// <summary>
    /// A content store whose write for the request lets the Worker's
    /// reconciliation run to its end first, as a sweep past the inline-filing
    /// grace can while a slow write is still running. Each writer is answered
    /// with its own stored identities.
    /// </summary>
    private sealed class ReconcilingContentStore(
        IDbContextFactory<PegasusDbContext> factory,
        IIntakeArtifactStore artifacts) : IDocumentContentStore
    {
        internal const string ReconciledFileId = "reconciled-file";
        internal const string ReconciledVersionId = "reconciled-version";

        public PendingArtifactCustodyReconciliationResult? Reconciled { get; private set; }

        public Task<DocumentContentWriteResult> StoreVersionAsync(
            ManagedDocumentContentAddress address, ReadOnlyMemory<byte> content,
            string expectedSha256, CancellationToken cancellationToken) =>
            Task.FromResult(new DocumentContentWriteResult(
                DocumentContentWriteDisposition.Created, ReconciledFileId, ReconciledVersionId));

        public async Task<DocumentContentWriteResult> StoreVersionAsync(
            ManagedDocumentContentAddress address, Stream content, long contentLength,
            string expectedSha256, CancellationToken cancellationToken)
        {
            Reconciled = await new ReconcilePendingArtifactCustody(factory, this, artifacts, PastInlineFilingGrace())
                .ExecuteAsync(10, cancellationToken);
            return new(DocumentContentWriteDisposition.Replay, "request-file", "request-version");
        }

        public Task StoreAsync(Guid caseId, string caseReference, Guid versionId, ReadOnlyMemory<byte> content, string expectedSha256, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<Stream> OpenReadAsync(Guid caseId, string caseReference, Guid versionId, string expectedSha256, long expectedLength, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task DeleteAsync(Guid caseId, string caseReference, Guid versionId, CancellationToken cancellationToken) => throw new NotSupportedException();
    }

    private sealed class MemoryArtifactStore : IIntakeArtifactStore, IIntakeQuarantineArtifactStore
    {
        private readonly System.Collections.Concurrent.ConcurrentDictionary<string, ReadOnlyMemory<byte>> values = new();
        private int storeCount;
        public int StoreCount => storeCount;
        public Task<string> StoreAsync(string contentHash, ReadOnlyMemory<byte> content, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref storeCount);
            var key = $"test/{contentHash}";
            values[key] = content;
            return Task.FromResult(key);
        }
        public async Task<StagedArtifactInventoryItem> StageAsync(Guid stagedReceiptId, string contentHash,
            Stream content, long contentLength, DateTimeOffset firstSeenAtUtc,
            CancellationToken cancellationToken)
        {
            using var buffer = new MemoryStream();
            await content.CopyToAsync(buffer, cancellationToken);
            var storageKey = await StoreAsync(contentHash, buffer.ToArray(), cancellationToken);
            return new(storageKey, contentHash, contentLength, firstSeenAtUtc,
                StagedArtifactDisposition.Pending, string.Empty);
        }
        public Task<ReadOnlyMemory<byte>?> ReadByHashAsync(string contentHash, CancellationToken cancellationToken) =>
            Task.FromResult<ReadOnlyMemory<byte>?>(null);
        public Task<ReadOnlyMemory<byte>?> ReadAsync(string storageKey, CancellationToken cancellationToken) =>
            Task.FromResult(values.TryGetValue(storageKey, out var content)
                ? (ReadOnlyMemory<byte>?)content
                : null);

        public async Task<IntakeQuarantineArtifact> StoreStreamAsync(
            Stream content, long contentLength, CancellationToken cancellationToken)
        {
            using var buffer = new MemoryStream();
            await content.CopyToAsync(buffer, cancellationToken);
            if (buffer.Length != contentLength)
            {
                throw new InvalidDataException("Test artifact length mismatch.");
            }
            var value = buffer.ToArray();
            var hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(value));
            var key = await StoreAsync(hash, value, cancellationToken);
            return new IntakeQuarantineArtifact(key, hash, contentLength);
        }

        public Task VerifyAsync(IntakeQuarantineArtifact artifact, CancellationToken cancellationToken)
        {
            if (!values.TryGetValue(artifact.StorageKey, out var value)
                || value.Length != artifact.ContentLength
                || !string.Equals(
                    Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(value.Span)),
                    artifact.ContentHash,
                    StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidDataException("Test artifact verification failed.");
            }
            return Task.CompletedTask;
        }

        public IntakeQuarantineArtifact? TryAdopt(string storageKey, string sha256, long contentLength) =>
            string.Equals(storageKey, $"test/{sha256.ToUpperInvariant()}", StringComparison.Ordinal)
                ? new IntakeQuarantineArtifact(storageKey, sha256.ToUpperInvariant(), contentLength)
                : null;
    }

    private sealed class BlockingReadStream(byte[] content) : Stream
    {
        private int position;
        private bool blocked;
        public TaskCompletionSource ReadEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ReleaseRead { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => content.LongLength;
        public override long Position { get => position; set => throw new NotSupportedException(); }
        public override async ValueTask<int> ReadAsync(
            Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (!blocked)
            {
                blocked = true;
                ReadEntered.SetResult();
                await ReleaseRead.Task.WaitAsync(cancellationToken);
            }
            if (position >= content.Length)
                return 0;
            var count = Math.Min(buffer.Length, content.Length - position);
            content.AsMemory(position, count).CopyTo(buffer);
            position += count;
            return count;
        }
        public override int Read(byte[] buffer, int offset, int count) =>
            throw new NotSupportedException();
        public override void Flush() => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private sealed class CallbackArtifactStore(Func<Task> onStore)
        : IIntakeArtifactStore, IIntakeQuarantineArtifactStore
    {
        public int StoreCount { get; private set; }
        public async Task<string> StoreAsync(
            string contentHash, ReadOnlyMemory<byte> content,
            CancellationToken cancellationToken)
        {
            StoreCount++;
            await onStore();
            return $"test/{contentHash}";
        }
        public async Task<StagedArtifactInventoryItem> StageAsync(Guid stagedReceiptId,
            string contentHash, Stream content, long contentLength,
            DateTimeOffset firstSeenAtUtc, CancellationToken cancellationToken)
        {
            using var buffer = new MemoryStream();
            await content.CopyToAsync(buffer, cancellationToken);
            var storageKey = await StoreAsync(contentHash, buffer.ToArray(), cancellationToken);
            return new(storageKey, contentHash, contentLength, firstSeenAtUtc,
                StagedArtifactDisposition.Pending, string.Empty);
        }
        public Task<ReadOnlyMemory<byte>?> ReadByHashAsync(string contentHash, CancellationToken cancellationToken) =>
            Task.FromResult<ReadOnlyMemory<byte>?>(null);
        public Task<ReadOnlyMemory<byte>?> ReadAsync(
            string storageKey, CancellationToken cancellationToken) =>
            Task.FromResult<ReadOnlyMemory<byte>?>(null);

        public async Task<IntakeQuarantineArtifact> StoreStreamAsync(
            Stream content, long contentLength, CancellationToken cancellationToken)
        {
            using var buffer = new MemoryStream();
            await content.CopyToAsync(buffer, cancellationToken);
            if (buffer.Length != contentLength)
            {
                throw new InvalidDataException("Test artifact length mismatch.");
            }
            var hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(buffer.ToArray()));
            await onStore();
            StoreCount++;
            return new IntakeQuarantineArtifact($"test/{hash}", hash, contentLength);
        }

        public Task VerifyAsync(IntakeQuarantineArtifact artifact, CancellationToken cancellationToken) =>
            Task.CompletedTask;
    }

    private sealed class StaticBoxAuthorizationHeaderProvider : IBoxAuthorizationHeaderProvider
    {
        public Task<string> GetAuthorizationHeaderAsync(CancellationToken cancellationToken) =>
            Task.FromResult("Bearer test-token");

        public Task<bool> RenewIfDueAsync(CancellationToken cancellationToken) =>
            Task.FromResult(false);
    }

    /// <summary>
    /// A cache publisher that holds every publish until released, then reads
    /// the staged bytes it was handed, so a stream disposed too early fails it.
    /// </summary>
    private sealed class HeldCachePublisher : IDocumentContentCachePublisher
    {
        private readonly TaskCompletionSource firstStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly List<byte[]> published = [];

        public Task FirstStarted => firstStarted.Task;

        public IReadOnlyList<byte[]> Published
        {
            get { lock (published) { return [.. published]; } }
        }

        public void Release() => release.TrySetResult();

        public async Task PublishAsync(
            DocumentContentCacheKey key, Stream content, string sha256, long contentLength,
            CancellationToken cancellationToken)
        {
            firstStarted.TrySetResult();
            await release.Task.WaitAsync(cancellationToken);
            using var copy = new MemoryStream();
            content.Position = 0;
            await content.CopyToAsync(copy, cancellationToken);
            lock (published) { published.Add(copy.ToArray()); }
        }

        public Task PublishRetainedIntakeCopyAsync(
            DocumentContentCacheKey key, string storageKey, string sha256, long contentLength,
            CancellationToken cancellationToken) =>
            throw new NotSupportedException();
    }

    /// <summary>
    /// The minimum Box surface holding custody uses: the holding folder's
    /// proof and upload, which answers with the file's SHA-1 when the upload
    /// asks for it as Box does, and for a name already in use the folder
    /// listing and the occupying file. Keeping it local to this
    /// regression makes the test exercise the real Box adapter rather than a
    /// replacement custody implementation. Every request is recorded, so a
    /// test can state exactly what custody asked Box for.
    /// </summary>
    private sealed class HoldingBox
    {
        public const string RootId = "405543781910";
        public const string HoldingFolderId = "holding-folder";
        private readonly Dictionary<string, (string Name, byte[] Bytes)> files = [];
        public int UploadCount { get; private set; }
        public List<string> Requests { get; } = [];

        /// <summary>How many uploads Box answers 429 before it takes one.</summary>
        public int ThrottledUploads { get; set; }

        /// <summary>Every upload finds its name already holding these same bytes: Box's 409.</summary>
        public bool NameAlreadyInUse { get; set; }

        /// <summary>The SHA-1 Box answers a created upload with is not that of the uploaded bytes.</summary>
        public bool ReportsAWrongSha1 { get; set; }

        /// <summary>Box answers a created upload without a SHA-1, whatever the upload asked for.</summary>
        public bool OmitsSha1 { get; set; }

        public async Task<HttpResponseMessage> HandleAsync(HttpRequestMessage request)
        {
            var path = request.RequestUri!.AbsolutePath;
            Requests.Add($"{request.Method} {path}");
            if (request.Method == HttpMethod.Get && path == $"/2.0/folders/{HoldingFolderId}")
            {
                return Json(new
                {
                    id = HoldingFolderId,
                    type = "folder",
                    parent = new { id = RootId },
                    trashed_at = (string?)null
                });
            }

            if (request.Method == HttpMethod.Get && path == $"/2.0/folders/{HoldingFolderId}/items")
            {
                var entries = files.Select(file => new
                {
                    id = file.Key,
                    name = file.Value.Name,
                    type = "file",
                    file_version = new { id = VersionOf(file.Key) },
                    size = file.Value.Bytes.LongLength,
                    parent = new { id = HoldingFolderId }
                }).ToArray();
                return Json(new { entries });
            }

            if (request.Method == HttpMethod.Post && path == "/api/2.0/files/content")
            {
                if (ThrottledUploads > 0)
                {
                    ThrottledUploads--;
                    var throttled = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
                    throttled.Headers.RetryAfter =
                        new System.Net.Http.Headers.RetryConditionHeaderValue(TimeSpan.Zero);
                    return throttled;
                }
                var multipart = Assert.IsType<MultipartFormDataContent>(request.Content);
                var attributes = multipart.First(part =>
                    string.Equals(part.Headers.ContentDisposition?.Name?.Trim('\"'), "attributes", StringComparison.Ordinal));
                using var attributesJson = JsonDocument.Parse(await attributes.ReadAsStringAsync());
                var file = multipart.First(part =>
                    string.Equals(part.Headers.ContentDisposition?.Name?.Trim('\"'), "file", StringComparison.Ordinal));
                UploadCount++;
                var id = UploadCount == 1 ? "holding-file" : $"holding-file-{UploadCount}";
                var uploaded = await file.ReadAsByteArrayAsync();
                files[id] = (attributesJson.RootElement.GetProperty("name").GetString()!, uploaded);
                if (NameAlreadyInUse)
                {
                    return new(HttpStatusCode.Conflict)
                    {
                        Content = new StringContent(
                            JsonSerializer.Serialize(new { type = "error", status = 409, code = "item_name_in_use" }),
                            Encoding.UTF8,
                            "application/json")
                    };
                }
                var created = new Dictionary<string, object>
                {
                    ["id"] = id,
                    ["type"] = "file",
                    ["file_version"] = new { id = VersionOf(id) },
                    ["parent"] = new { id = HoldingFolderId }
                };
                // Box answers with the fields the upload names, and no others.
                if (AsksFor(request, "sha1") && !OmitsSha1)
                {
                    created["sha1"] = ReportsAWrongSha1 ? new string('0', 40) : Sha1Of(uploaded);
                }
                return Json(new { entries = new[] { created } });
            }

            foreach (var (id, stored) in files)
            {
                if (request.Method == HttpMethod.Get && path == $"/2.0/files/{id}")
                {
                    return Json(new
                    {
                        id,
                        type = "file",
                        parent = new { id = HoldingFolderId },
                        trashed_at = (string?)null
                    });
                }

                if (request.Method == HttpMethod.Get && path == $"/2.0/files/{id}/content")
                {
                    return new(HttpStatusCode.OK) { Content = new ByteArrayContent(stored.Bytes) };
                }
            }

            throw new InvalidOperationException($"Unexpected Box request: {request.Method} {request.RequestUri}");
        }

        private static string VersionOf(string fileId) => fileId.Replace("file", "version", StringComparison.Ordinal);

        /// <summary>Whether the request's <c>fields</c> query names <paramref name="field"/>.</summary>
        private static bool AsksFor(HttpRequestMessage request, string field) =>
            request.RequestUri!.Query.TrimStart('?').Split('&')
                .Select(pair => pair.Split('=', 2))
                .Any(pair => pair is ["fields", var list]
                    && list.Split(',').Contains(field, StringComparer.Ordinal));

        [System.Diagnostics.CodeAnalysis.SuppressMessage(
            "Security",
            "CA5350:Do Not Use Weak Cryptographic Algorithms",
            Justification = "Box's file sha1 is SHA-1; the double computes what Box does.")]
        private static string Sha1Of(byte[] bytes) => Convert.ToHexStringLower(SHA1.HashData(bytes));

        private static HttpResponseMessage Json<T>(T value) => new(HttpStatusCode.OK)
        {
            Content = new StringContent(JsonSerializer.Serialize(value), Encoding.UTF8, "application/json")
        };
    }

    private sealed class HoldingBoxHandler(HoldingBox box) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken) => box.HandleAsync(request);
    }
}
