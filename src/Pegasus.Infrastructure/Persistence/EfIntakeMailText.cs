using Microsoft.EntityFrameworkCore;
using Pegasus.Core.Intake;

namespace Pegasus.Infrastructure.Persistence;

/// <summary>
/// The message body intake kept for a received item: the search document with
/// no attachment name, which is the body projected from the reader's own
/// content.
/// </summary>
public sealed class EfIntakeMailText(IDbContextFactory<PegasusDbContext> contextFactory) : IIntakeMailText
{
    public async Task<string?> BodyTextAsync(Guid receiptId, CancellationToken cancellationToken)
    {
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        return await context.IntakeSearchDocuments.AsNoTracking()
            .Where(document => document.IntakeReceiptId == receiptId && document.AttachmentFileName == null)
            .OrderBy(document => document.Ordinal)
            .Select(document => document.Text)
            .FirstOrDefaultAsync(cancellationToken);
    }
}
