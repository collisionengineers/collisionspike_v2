using System.Net;
using Microsoft.EntityFrameworkCore;
using Pegasus.Core.Documents;
using Pegasus.Infrastructure.Persistence;

namespace Pegasus.Infrastructure.Custody;

/// <summary>
/// Box answered 404 for one version's content after the file itself passed its
/// checks. It is the 404 it always was to every caller that does not name it.
/// </summary>
internal sealed class BoxVersionNotHeldException(HttpRequestException innerException)
    : HttpRequestException(innerException.Message, innerException, HttpStatusCode.NotFound);

/// <summary>
/// Gives a read of a document version its typed refusal when Box no longer
/// holds the version.
/// </summary>
internal static class RetainedVersionReads
{
    /// <summary>
    /// Runs <paramref name="read"/>; a version Box no longer holds becomes
    /// <see cref="RetainedVersionUnavailableException"/>, and every other
    /// failure is left as it is.
    /// </summary>
    public static async Task<T> ReadAsync<T>(
        IDbContextFactory<PegasusDbContext> dbContextFactory,
        Guid? documentVersionId,
        Func<Task<T>> read,
        CancellationToken cancellationToken)
    {
        try
        {
            return await read();
        }
        catch (Exception exception) when (documentVersionId is not null && IsNotHeld(exception))
        {
            var number = await VersionNumberAsync(
                dbContextFactory, documentVersionId.Value, cancellationToken);
            if (number == 0)
            {
                throw;
            }
            throw new RetainedVersionUnavailableException(number, exception);
        }
    }

    private static bool IsNotHeld(Exception exception) =>
        exception is BoxVersionNotHeldException
        || exception.InnerException is BoxVersionNotHeldException;

    /// <summary>
    /// The version's place among the Case's versions filed into the same Box
    /// file. A series' regenerations are documents of their own, so a
    /// document's version number does not say it.
    /// </summary>
    private static async Task<int> VersionNumberAsync(
        IDbContextFactory<PegasusDbContext> dbContextFactory,
        Guid documentVersionId,
        CancellationToken cancellationToken)
    {
        await using var db = await dbContextFactory.CreateDbContextAsync(cancellationToken);
        var versions = db.Set<DocumentVersionEntity>().AsNoTracking();
        var documents = db.Set<CaseDocumentEntity>().AsNoTracking();
        return await (
            from asked in versions
            join askedDocument in documents on asked.DocumentId equals askedDocument.Id
            from filed in versions
            join filedDocument in documents on filed.DocumentId equals filedDocument.Id
            where asked.Id == documentVersionId
                && filedDocument.CaseId == askedDocument.CaseId
                && filed.BoxFileId == asked.BoxFileId
                && filed.BoxVersionId != null
                && filed.CreatedAtUtc <= asked.CreatedAtUtc
            select filed.BoxVersionId)
            .Distinct()
            .CountAsync(cancellationToken);
    }
}
