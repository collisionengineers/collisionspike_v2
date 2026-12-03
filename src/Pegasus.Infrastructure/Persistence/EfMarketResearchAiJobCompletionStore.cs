using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Pegasus.Core.AiWork;
using Pegasus.Core.Assessment;
using Pegasus.Core.Documents;
using Pegasus.Core.Identity;

namespace Pegasus.Infrastructure.Persistence;

internal sealed class EfMarketResearchAiJobCompletionStore(
    IDbContextFactory<PegasusDbContext> contextFactory,
    IDocumentContentStore contentStore,
    TimeProvider timeProvider,
    IDocumentContentCachePublisher? cachePublisher = null) : IMarketResearchAiJobCompletionStore
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private const string CompletedEventKind = "ai_job_completed";

    public async Task<MarketResearchAiJobCompletion> CompleteAsync(
        CompleteMarketResearchAiJobCommand command,
        CancellationToken cancellationToken)
    {
        var details = ValuationPolicy.ValidateMarketResearch(new(
            ValuationSource.AiMarketResearch,
            command.RecordedDate,
            command.RecordedTime,
            command.Mileage,
            command.RetailValue,
            null,
            command.GuideMonth));
        var documentCommand = MarketResearchFiling.ReportDocument(
            command.CaseId,
            command.FileName,
            command.MediaType,
            command.Content,
            $"ai-market-research:{command.JobId:D}",
            command.Actor,
            command.OperationKey);
        EfDocumentCustodyStore.ValidateAddCommand(documentCommand);
        var contentHash = EfDocumentCustodyStore.ComputeSha256(command.Content.Span);
        var completionHash = Hash(command, contentHash);

        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        await using var transaction = await context.Database.BeginReadCommittedAsync(cancellationToken);
        await EfCaseWorkflowStore.AcquireWorkflowMutationLockAsync(context, command.CaseId, cancellationToken);
        var job = await context.AiJobs.SingleOrDefaultAsync(
            item => item.JobId == command.JobId,
            cancellationToken)
            ?? throw new KeyNotFoundException("The AI job was not found.");
        var isReplay = await context.ActionHistory.AsNoTracking().AnyAsync(
            item => item.AggregateType == EfAiJobStore.AggregateType
                && item.AggregateId == job.JobId.ToString("D")
                && item.EventKind == CompletedEventKind
                && item.CorrelationId == command.OperationKey.Trim(),
            cancellationToken);
        if (isReplay)
        {
            if (!string.Equals(job.MarketResearchCompletionHash, completionHash, StringComparison.Ordinal))
            {
                throw new InvalidOperationException(
                    "The market research operation key was reused with different inputs.");
            }

            return await ReplayAsync(context, job, cancellationToken);
        }

        var now = Now();
        RequireTakenJob(job, command, now);
        var workflow = await context.CaseWorkflows
            .Include(item => item.Case)
            .SingleOrDefaultAsync(item => item.CaseId == command.CaseId, cancellationToken)
            ?? throw new KeyNotFoundException("The case was not found.");
        // The result is filed without the Case edit lease. A source card and
        // its findings file are not a Case field edit, and the Case is not
        // moved: the Engineer may be editing right now, and holding the lease
        // is what would otherwise stop the research returning. The open Case
        // and its version are left as they were.
        CaseMutationGuard.RequireOpen(workflow, command.Actor);
        var pending = await EfDocumentCustodyStore.PrepareAddAsync(
            context,
            contentStore,
            workflow,
            documentCommand,
            contentHash,
            now,
            cancellationToken);
        MarketResearchAiJobCompletion completed;
        try
        {
            var valuation = await MarketResearchFiling.WriteCardAsync(
                context,
                workflow,
                details,
                command.Actor,
                command.OperationKey,
                MarketResearchPolicy.AttachedEventType,
                "AI market research attached.",
                "AI market research attached, replacing the card for its month.",
                completionHash,
                now,
                cancellationToken);

            job.State = nameof(AiJobState.Completed);
            job.ClosedAtUtc = now;
            job.ClosureReason = null;
            job.Version++;
            job.LastOperationKey = command.OperationKey;
            job.ResultKind = nameof(AiJobResultKind.MarketResearch);
            job.ResultReference = pending.Result.Occurrence.Id.ToString("D");
            job.ResultText = null;
            job.LeaseExpiresAtUtc = null;
            job.MarketResearchDocumentOccurrenceId = pending.Result.Occurrence.Id;
            job.MarketResearchDocumentVersionId = pending.Result.Version.Id;
            job.MarketResearchValuationId = valuation.ValuationId;
            job.MarketResearchCompletionHash = completionHash;
            EfAiJobStore.AddHistory(
                context,
                job,
                CompletedEventKind,
                command.Actor,
                command.OperationKey,
                reason: null,
                now);

            await context.SaveChangesAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            completed = new(
                EfAiJobStore.Map(job, now),
                pending.Result,
                valuation,
                false);
        }
        catch (Exception exception)
        {
            await MarketResearchFiling.RollBackAsync(
                contextFactory,
                contentStore,
                transaction,
                command.CaseId,
                workflow.Case.Reference,
                [pending],
                exception);
            throw;
        }

        // The findings file is committed and in Box. The cache copy comes last,
        // outside the catch above, so it can never undo the completion.
        await EfDocumentCustodyStore.PublishAddedAsync(
            cachePublisher, pending, documentCommand.Content, cancellationToken);
        return completed;
    }

    private async Task<MarketResearchAiJobCompletion> ReplayAsync(
        PegasusDbContext context,
        AiJobEntity job,
        CancellationToken cancellationToken)
    {
        if (job.MarketResearchDocumentOccurrenceId is not { } occurrenceId
            || job.MarketResearchDocumentVersionId is not { } versionId
            || job.MarketResearchValuationId is not { } valuationId)
        {
            throw new InvalidDataException("The persisted market research result is incomplete.");
        }

        var occurrence = await context.Set<DocumentOccurrenceEntity>().AsNoTracking()
            .SingleAsync(item => item.Id == occurrenceId, cancellationToken);
        var version = await context.Set<DocumentVersionEntity>().AsNoTracking()
            .SingleAsync(item => item.Id == versionId, cancellationToken);
        var valuation = await context.CaseValuations.AsNoTracking()
            .SingleAsync(item => item.Id == valuationId, cancellationToken);
        return new(
            EfAiJobStore.Map(job, Now()),
            new(
                EfDocumentCustodyStore.ToOccurrence(occurrence),
                EfDocumentCustodyStore.ToVersion(version),
                true),
            EfValuationStore.Map(valuation),
            true);
    }

    private static void RequireTakenJob(
        AiJobEntity job,
        CompleteMarketResearchAiJobCommand command,
        DateTimeOffset now)
    {
        if (!string.Equals(job.Kind, nameof(AiJobKind.MarketResearch), StringComparison.Ordinal)
            || !string.Equals(job.SubjectKind, nameof(AiJobSubjectKind.Case), StringComparison.Ordinal)
            || job.SubjectId != command.CaseId)
        {
            throw new InvalidOperationException(
                "The AI job is not market research for the supplied case.");
        }
        var persisted = Enum.Parse<AiJobState>(job.State);
        var current = AiJobPolicy.EffectiveState(
            persisted,
            job.ExpiresAtUtc,
            job.LeaseExpiresAtUtc,
            now);
        if (!AiJobPolicy.IsLegalMarketResearchCompletion(current))
        {
            throw new InvalidOperationException(
                $"An AI job cannot move from {current} to {AiJobState.Completed}.");
        }
        if (!string.Equals(job.TakenBy, command.Actor.ClaimHolder, StringComparison.Ordinal))
        {
            throw new InvalidOperationException("The AI job is taken by another client.");
        }
        if (job.Version != command.ExpectedJobVersion)
        {
            throw new InvalidOperationException("The AI job changed concurrently; reload and retry.");
        }
    }

    private DateTimeOffset Now()
    {
        var now = timeProvider.GetUtcNow();
        return now.Offset == TimeSpan.Zero ? now : now.ToUniversalTime();
    }

    private static string Hash(CompleteMarketResearchAiJobCommand command, string contentHash)
    {
        var material = JsonSerializer.Serialize(new
        {
            command.JobId,
            command.CaseId,
            command.OperationKey,
            FileName = EfDocumentCustodyStore.GetSafeFileName(command.FileName),
            MediaType = command.MediaType.Trim(),
            ContentHash = contentHash,
            command.RecordedDate,
            command.RecordedTime,
            command.Mileage,
            command.RetailValue,
            ActorKind = command.Actor.Kind.ToString(),
            command.Actor.SubjectId
        }, JsonOptions);
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(material)));
    }
}
