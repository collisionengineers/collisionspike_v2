using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Pegasus.Core.Custody;
using Pegasus.Core.Intake;

namespace Pegasus.Infrastructure.Custody;

internal sealed class LocalCaseCustody(
    string rootPath,
    IIntakeArtifactStore intakeArtifactStore) : ICaseCustody
{
    private const string RootMetadataFileName = ".pegasus-case.json";
    private readonly string rootPath = Path.GetFullPath(rootPath);

    public async Task<CaseCustodyRoot> CreateCaseRootAsync(
        Guid caseId,
        string caseReference,
        string creationOwnerToken,
        string operationKey,
        CancellationToken cancellationToken)
    {
        ValidateIdentity(caseId, caseReference, operationKey);

        var relativeId = GetCaseRelativeId(caseId);
        var directory = Resolve(relativeId);
        Directory.CreateDirectory(directory);

        var metadataPath = Path.Combine(directory, RootMetadataFileName);
        var metadata = new CaseRootMetadata(caseId, caseReference, operationKey);
        await CreateOrValidateJsonAsync(
            metadataPath,
            metadata,
            existing => existing.CaseId == caseId
                && string.Equals(existing.Reference, caseReference, StringComparison.Ordinal)
                && string.Equals(existing.OperationKey, operationKey, StringComparison.Ordinal),
            cancellationToken);

        return new(caseId, relativeId, caseReference);
    }

    public async Task<CaseCustodyRoot> GetExistingCaseRootAsync(
        Guid caseId,
        string caseReference,
        CancellationToken cancellationToken)
    {
        ValidateCaseIdentity(caseId, caseReference);
        var root = new CaseCustodyRoot(
            caseId,
            GetCaseRelativeId(caseId),
            caseReference);
        await ValidateRootAsync(root, cancellationToken);
        return root;
    }

    public async Task<CustodyDocumentVersion> RetainAcceptedIntakeSourceAsync(
        CaseCustodyRoot root,
        IntakeSourceCustodyReference source,
        string operationKey,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(root);
        ArgumentNullException.ThrowIfNull(source);
        ValidateOperationKey(operationKey);
        await ValidateRootAsync(root, cancellationToken);
        var (content, expectedHash) = await ReadVerifiedSourceAsync(source, cancellationToken);
        var relativeId = $"{root.RemoteId}/documents/{source.IntakeReceiptId:N}/{expectedHash}";
        var directory = Resolve(relativeId);
        Directory.CreateDirectory(directory);
        var contentPath = Path.Combine(directory, "content");
        await CreateOrVerifyContentAsync(contentPath, content, expectedHash, cancellationToken);

        var metadata = new DocumentMetadata(
            source.IntakeReceiptId,
            source.SourceFileName,
            source.MediaType,
            expectedHash,
            operationKey);
        await CreateOrValidateJsonAsync(
            Path.Combine(directory, "metadata.json"),
            metadata,
            existing => existing == metadata,
            cancellationToken);

        return new(root.CaseId, relativeId, expectedHash, expectedHash);
    }

    public async Task<CustodyDocumentVersion> RetainAcceptedIntakeAttachmentAsync(
        CaseCustodyRoot root,
        IntakeSourceCustodyReference attachment,
        int ordinal,
        string operationKey,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(root);
        ArgumentNullException.ThrowIfNull(attachment);
        ArgumentOutOfRangeException.ThrowIfLessThan(ordinal, 2);
        ValidateOperationKey(operationKey);
        await ValidateRootAsync(root, cancellationToken);
        var (content, expectedHash) = await ReadVerifiedSourceAsync(attachment, cancellationToken);
        var relativeId =
            $"{root.RemoteId}/documents/{attachment.IntakeReceiptId:N}/attachments/{ordinal:D3}-{expectedHash}";
        var directory = Resolve(relativeId);
        Directory.CreateDirectory(directory);
        var contentPath = Path.Combine(directory, "content");
        await CreateOrVerifyContentAsync(contentPath, content, expectedHash, cancellationToken);

        var metadata = new DocumentMetadata(
            attachment.IntakeReceiptId,
            attachment.SourceFileName,
            attachment.MediaType,
            expectedHash,
            operationKey);
        await CreateOrValidateJsonAsync(
            Path.Combine(directory, "metadata.json"),
            metadata,
            existing => existing == metadata,
            cancellationToken);

        return new(root.CaseId, relativeId, expectedHash, expectedHash);
    }

    public async Task<CustodyDocumentVersion> RetainImageCaseAssetAsync(
        CaseCustodyRoot root,
        IntakeSourceCustodyReference source,
        int ordinal,
        string operationKey,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(root);
        ArgumentNullException.ThrowIfNull(source);
        ArgumentOutOfRangeException.ThrowIfLessThan(ordinal, 1);
        if (source.IntakeAssetId is not { } assetId || assetId == Guid.Empty)
        {
            throw new ArgumentException("Image intake custody requires a retained asset identity.", nameof(source));
        }
        ValidateOperationKey(operationKey);
        await ValidateRootAsync(root, cancellationToken);
        var (content, expectedHash) = await ReadVerifiedSourceAsync(source, cancellationToken);

        var relativeId = $"{root.RemoteId}/images/{ordinal:000}-{assetId:N}";
        var directory = Resolve(relativeId);
        Directory.CreateDirectory(directory);
        var contentPath = Path.Combine(directory, "content");
        await CreateOrVerifyContentAsync(contentPath, content, expectedHash, cancellationToken);
        var metadata = new ImageAssetMetadata(
            source.IntakeReceiptId,
            assetId,
            source.SourceFileName,
            source.MediaType,
            expectedHash,
            ordinal,
            operationKey);
        await CreateOrValidateJsonAsync(
            Path.Combine(directory, "metadata.json"),
            metadata,
            existing => existing == metadata,
            cancellationToken);
        // The file carries a version identity as a Box file does, so the
        // asset records where its copy is and the fold can file it on a Case.
        return new(root.CaseId, relativeId, expectedHash, expectedHash, expectedHash);
    }

    public async Task MergeImageCaseContentsAsync(
        CaseCustodyRoot imageRoot,
        CaseCustodyRoot caseRoot,
        string operationKey,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(imageRoot);
        ArgumentNullException.ThrowIfNull(caseRoot);
        ValidateOperationKey(operationKey);
        var imageDirectory = Resolve(imageRoot.RemoteId);
        if (!Directory.Exists(imageDirectory))
        {
            // A previous fold already emptied and removed the image-case
            // location but could not persist its completion; replay-safe.
            return;
        }
        await ValidateRootAsync(imageRoot, cancellationToken);
        await ValidateRootAsync(caseRoot, cancellationToken);

        var imagesDirectory = Path.Combine(imageDirectory, "images");
        if (Directory.Exists(imagesDirectory))
        {
            var destination = Path.Combine(Resolve(caseRoot.RemoteId), "images");
            Directory.CreateDirectory(destination);
            foreach (var entry in Directory.EnumerateDirectories(imagesDirectory))
            {
                var name = Path.GetFileName(entry);
                var target = Path.Combine(destination, name);
                if (Directory.Exists(target))
                {
                    target = Path.Combine(destination, $"{imageRoot.Reference} {name}");
                }
                Directory.Move(entry, target);
            }
            // Non-recursive: anything unexpectedly left fails the fold closed.
            Directory.Delete(imagesDirectory);
        }

        File.Delete(Path.Combine(imageDirectory, RootMetadataFileName));
        Directory.Delete(imageDirectory);
    }

    public async Task<string> CreateAuditReferenceFolderAsync(
        CaseCustodyRoot root,
        string auditReference,
        string creationOwnerToken,
        string operationKey,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(root);
        await ValidateRootAsync(root, cancellationToken);
        ArgumentException.ThrowIfNullOrWhiteSpace(auditReference);
        ValidateOperationKey(operationKey);

        var identity = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(auditReference)));
        var relativeId = $"{root.RemoteId}/audit/{identity}";
        var directory = Resolve(relativeId);
        Directory.CreateDirectory(directory);
        var metadata = new AuditFolderMetadata(auditReference, operationKey);
        await CreateOrValidateJsonAsync(
            Path.Combine(directory, "metadata.json"),
            metadata,
            existing => existing == metadata,
            cancellationToken);
        return relativeId;
    }

    private async Task<(ReadOnlyMemory<byte> Content, string Hash)> ReadVerifiedSourceAsync(
        IntakeSourceCustodyReference source,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(source.SourceFileName);
        ArgumentException.ThrowIfNullOrWhiteSpace(source.MediaType);
        ArgumentException.ThrowIfNullOrWhiteSpace(source.SourceObjectKey);

        var expectedHash = NormalizeSha256(source.SourceHash);
        var content = await intakeArtifactStore.ReadAsync(source.SourceObjectKey, cancellationToken)
            ?? throw new FileNotFoundException("The retained intake source is unavailable.");
        var actualHash = Convert.ToHexStringLower(SHA256.HashData(content.Span));
        if (!string.Equals(expectedHash, actualHash, StringComparison.Ordinal))
        {
            throw new InvalidDataException("The retained intake source failed its custody integrity check.");
        }
        return (content, expectedHash);
    }

    private async Task ValidateRootAsync(CaseCustodyRoot root, CancellationToken cancellationToken)
    {
        if (root.CaseId == Guid.Empty)
        {
            throw new ArgumentException("A case identifier is required.", nameof(root));
        }

        var expectedRemoteId = GetCaseRelativeId(root.CaseId);
        if (!string.Equals(root.RemoteId, expectedRemoteId, StringComparison.Ordinal))
        {
            throw new UnauthorizedAccessException("The custody root is outside the configured case scope.");
        }

        var metadataPath = Path.Combine(Resolve(expectedRemoteId), RootMetadataFileName);
        if (!File.Exists(metadataPath))
        {
            throw new InvalidOperationException("The case custody root has not been created.");
        }

        await using var stream = new FileStream(
            metadataPath,
            FileMode.Open,
            FileAccess.Read,
            FileShare.Read,
            4096,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        var metadata = await JsonSerializer.DeserializeAsync<CaseRootMetadata>(
            stream,
            cancellationToken: cancellationToken)
            ?? throw new InvalidDataException("The case custody root metadata is incomplete.");
        if (string.IsNullOrWhiteSpace(metadata.OperationKey))
        {
            throw new InvalidDataException("The case custody root metadata is incomplete.");
        }
        // A root recorded before its Case took the temporary -p suffix
        // still belongs to it; local custody keys the folder by Case id.
        if (metadata.CaseId != root.CaseId
            || !(string.Equals(metadata.Reference, root.Reference, StringComparison.Ordinal)
                || string.Equals(
                    metadata.Reference,
                    Pegasus.Core.Cases.CaseReferenceFormat.WithoutSuffix(root.Reference),
                    StringComparison.Ordinal)))
        {
            throw new UnauthorizedAccessException("The custody root does not belong to the requested case.");
        }
    }

    private string Resolve(string relativeId)
    {
        var normalized = relativeId.Replace('/', Path.DirectorySeparatorChar);
        var resolved = Path.GetFullPath(Path.Combine(rootPath, normalized));
        var rootPrefix = rootPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
            + Path.DirectorySeparatorChar;
        if (!resolved.StartsWith(rootPrefix, StringComparison.OrdinalIgnoreCase))
        {
            throw new UnauthorizedAccessException("The custody identifier is outside the configured root.");
        }

        return resolved;
    }

    private static async Task CreateOrVerifyContentAsync(
        string path,
        ReadOnlyMemory<byte> content,
        string expectedHash,
        CancellationToken cancellationToken)
    {
        if (!File.Exists(path))
        {
            var temporaryPath = CreateSiblingTemporaryPath(path);
            try
            {
                await using (var stream = new FileStream(
                                 temporaryPath,
                                 FileMode.CreateNew,
                                 FileAccess.Write,
                                 FileShare.None,
                                 64 * 1024,
                                 FileOptions.Asynchronous | FileOptions.WriteThrough))
                {
                    await stream.WriteAsync(content, cancellationToken);
                    await stream.FlushAsync(cancellationToken);
                    RandomAccess.FlushToDisk(stream.SafeFileHandle);
                }

                cancellationToken.ThrowIfCancellationRequested();
                try
                {
                    File.Move(temporaryPath, path, overwrite: false);
                    return;
                }
                catch (IOException) when (File.Exists(path))
                {
                    // An idempotent or concurrent call published the immutable content first.
                }
            }
            finally
            {
                if (File.Exists(temporaryPath))
                {
                    File.Delete(temporaryPath);
                }
            }
        }

        await using var existing = new FileStream(
            path,
            FileMode.Open,
            FileAccess.Read,
            FileShare.Read,
            64 * 1024,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        var actualHash = Convert.ToHexStringLower(await SHA256.HashDataAsync(existing, cancellationToken));
        if (!string.Equals(actualHash, expectedHash, StringComparison.Ordinal))
        {
            throw new InvalidDataException("Existing custody content does not match the expected hash.");
        }
    }

    private static async Task CreateOrValidateJsonAsync<T>(
        string path,
        T value,
        Func<T, bool> isExpected,
        CancellationToken cancellationToken)
    {
        if (!File.Exists(path))
        {
            var temporaryPath = CreateSiblingTemporaryPath(path);
            try
            {
                await using (var stream = new FileStream(
                                 temporaryPath,
                                 FileMode.CreateNew,
                                 FileAccess.Write,
                                 FileShare.None,
                                 4096,
                                 FileOptions.Asynchronous | FileOptions.WriteThrough))
                {
                    await JsonSerializer.SerializeAsync(
                        stream,
                        value,
                        cancellationToken: cancellationToken);
                    await stream.FlushAsync(cancellationToken);
                    RandomAccess.FlushToDisk(stream.SafeFileHandle);
                }

                cancellationToken.ThrowIfCancellationRequested();
                try
                {
                    File.Move(temporaryPath, path, overwrite: false);
                    return;
                }
                catch (IOException) when (File.Exists(path))
                {
                    // An idempotent or concurrent call published the immutable metadata first.
                }
            }
            finally
            {
                if (File.Exists(temporaryPath))
                {
                    File.Delete(temporaryPath);
                }
            }
        }

        await using var existingStream = new FileStream(
            path,
            FileMode.Open,
            FileAccess.Read,
            FileShare.Read,
            4096,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        var existing = await JsonSerializer.DeserializeAsync<T>(
                existingStream,
                cancellationToken: cancellationToken)
            ?? throw new InvalidDataException("Custody metadata is incomplete.");
        if (!isExpected(existing))
        {
            throw new InvalidOperationException("The custody operation conflicts with existing immutable metadata.");
        }
    }

    private static string CreateSiblingTemporaryPath(string path) =>
        Path.Combine(
            Path.GetDirectoryName(path)!,
            $".{Path.GetFileName(path)}.{Guid.NewGuid():N}.tmp");

    private static string GetCaseRelativeId(Guid caseId) => $"cases/{caseId:N}";

    private static void ValidateIdentity(Guid caseId, string caseReference, string operationKey)
    {
        ValidateCaseIdentity(caseId, caseReference);
        ValidateOperationKey(operationKey);
    }

    private static void ValidateCaseIdentity(Guid caseId, string caseReference)
    {
        if (caseId == Guid.Empty)
        {
            throw new ArgumentException("A case identifier is required.", nameof(caseId));
        }

        ArgumentException.ThrowIfNullOrWhiteSpace(caseReference);
    }

    private static void ValidateOperationKey(string operationKey) =>
        ArgumentException.ThrowIfNullOrWhiteSpace(operationKey);

    private static string NormalizeSha256(string value)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(value);
        if (value.Length != SHA256.HashSizeInBytes * 2 || !value.All(Uri.IsHexDigit))
        {
            throw new ArgumentException("A SHA-256 hash is required.", nameof(value));
        }

        return value.ToLowerInvariant();
    }

    private sealed record CaseRootMetadata(
        Guid CaseId,
        string Reference,
        string OperationKey);

    private sealed record DocumentMetadata(
        Guid IntakeReceiptId,
        string FileName,
        string MediaType,
        string Sha256,
        string OperationKey);

    private sealed record AuditFolderMetadata(string AuditReference, string OperationKey);

    private sealed record ImageAssetMetadata(
        Guid IntakeReceiptId,
        Guid IntakeAssetId,
        string FileName,
        string MediaType,
        string Sha256,
        int Ordinal,
        string OperationKey);
}

internal sealed class UnavailableCaseCustody : ICaseCustody
{
    public Task<CaseCustodyRoot> CreateCaseRootAsync(
        Guid caseId,
        string caseReference,
        string creationOwnerToken,
        string operationKey,
        CancellationToken cancellationToken) =>
        Unavailable<CaseCustodyRoot>();

    public Task<CaseCustodyRoot> GetExistingCaseRootAsync(
        Guid caseId,
        string caseReference,
        CancellationToken cancellationToken) =>
        Unavailable<CaseCustodyRoot>();

    public Task<CustodyDocumentVersion> RetainAcceptedIntakeSourceAsync(
        CaseCustodyRoot root,
        IntakeSourceCustodyReference source,
        string operationKey,
        CancellationToken cancellationToken) =>
        Unavailable<CustodyDocumentVersion>();

    public Task<string> CreateAuditReferenceFolderAsync(
        CaseCustodyRoot root,
        string auditReference,
        string creationOwnerToken,
        string operationKey,
        CancellationToken cancellationToken) =>
        Unavailable<string>();

    public Task<CustodyDocumentVersion> RetainImageCaseAssetAsync(
        CaseCustodyRoot root,
        IntakeSourceCustodyReference source,
        int ordinal,
        string operationKey,
        CancellationToken cancellationToken) =>
        Unavailable<CustodyDocumentVersion>();

    public Task MergeImageCaseContentsAsync(
        CaseCustodyRoot imageRoot,
        CaseCustodyRoot caseRoot,
        string operationKey,
        CancellationToken cancellationToken) =>
        Unavailable<CustodyDocumentVersion>();

    private static Task<T> Unavailable<T>() =>
        Task.FromException<T>(new CaseCustodyUnavailableException());
}
