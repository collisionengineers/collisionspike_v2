using Microsoft.EntityFrameworkCore;
using Pegasus.Core.WhatsApp;

namespace Pegasus.Infrastructure.Persistence;

/// <summary>
/// The decision a WhatsApp message carries when staff or the Automation mark it
/// as needing no Case. Only an undecided message with no standing link is
/// changed, so a decision made by anyone is never overwritten.
/// </summary>
internal sealed class EfWhatsAppTriageStore(
    IDbContextFactory<PegasusDbContext> contextFactory) : IWhatsAppTriageStore
{
    private const string Undecided = EfWhatsAppStore.UndecidedDisposition;
    private const string MessageAggregate = "whatsapp_message";
    private const string PolicyVersion = "whatsapp-triage/v1";

    public Task<IReadOnlyList<WhatsAppMarkedMessage>> MarkAsync(
        WhatsAppMarkNoCase request,
        DateTimeOffset nowUtc,
        CancellationToken cancellationToken) =>
        StoreConcurrencyRetry.ExecuteAsync(
            token => MarkOnceAsync(request, nowUtc, token),
            cancellationToken);

    internal static string CodeOf(WhatsAppTriageDecision decision) => decision.ToString();

    private async Task<IReadOnlyList<WhatsAppMarkedMessage>> MarkOnceAsync(
        WhatsAppMarkNoCase request,
        DateTimeOffset nowUtc,
        CancellationToken cancellationToken)
    {
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        await using var transaction = await context.Database.BeginReadCommittedAsync(cancellationToken);
        var ids = request.MessageIds.ToArray();
        var messages = (await context.Set<RetainedWhatsAppMessageEntity>()
                .Where(message => ids.Contains(message.Id))
                .ToListAsync(cancellationToken))
            .ToDictionary(message => message.Id);
        var linked = (await context.Set<WhatsAppMessageCaseLinkEntity>()
                .AsNoTracking()
                .Where(link => ids.Contains(link.MessageId) && link.UnlinkedAtUtc == null)
                .Select(link => link.MessageId)
                .ToListAsync(cancellationToken))
            .ToHashSet();
        var decision = CodeOf(request.Decision);
        var outcomes = new List<WhatsAppMarkedMessage>(ids.Length);
        foreach (var id in ids)
        {
            if (!messages.TryGetValue(id, out var message))
            {
                outcomes.Add(new(id, WhatsAppMarkOutcome.NotFound));
            }
            else if (string.Equals(message.TriageDisposition, decision, StringComparison.Ordinal))
            {
                outcomes.Add(new(id, WhatsAppMarkOutcome.AlreadyMarked));
            }
            else if (!string.Equals(message.TriageDisposition, Undecided, StringComparison.Ordinal))
            {
                outcomes.Add(new(id, WhatsAppMarkOutcome.AlreadyDecided));
            }
            else if (linked.Contains(id))
            {
                outcomes.Add(new(id, WhatsAppMarkOutcome.StandsLinked));
            }
            else
            {
                message.TriageDisposition = decision;
                message.TriageDecidedByActor = request.Actor.SubjectId;
                message.TriageDecidedAtUtc = nowUtc;
                message.UpdatedAtUtc = nowUtc;
                message.Version++;
                EfOrganizationAdministration.AddHistory(
                    context,
                    MessageAggregate,
                    id,
                    "whatsapp_message_marked",
                    request.Actor,
                    request.OperationKey,
                    nowUtc,
                    request.Reason,
                    new Decision(Undecided),
                    new Decision(decision),
                    PolicyVersion);
                outcomes.Add(new(id, WhatsAppMarkOutcome.Marked));
            }
        }

        if (outcomes.Any(item => item.Outcome == WhatsAppMarkOutcome.Marked))
        {
            await context.SaveChangesAsync(cancellationToken);
        }

        await transaction.CommitAsync(cancellationToken);
        return outcomes;
    }

    private sealed record Decision(string TriageDisposition);
}
