using System.Text.Json;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Pegasus.Core.Cases;
using Pegasus.Core.Notifications;
using Pegasus.Core.Workflow;

namespace Pegasus.Infrastructure.Persistence;

/// <summary>
/// An operator note is a case workflow event like any other, so it lands on the
/// same timeline as the system's own entries and inherits their ordering,
/// attribution and append-only guarantees without a second store to keep in
/// step.
///
/// It must be <see cref="CaseWorkflowEventEntity"/> specifically: the Notes tab
/// reads `CaseWorkflowEvents` (`EfCaseQueryStore`), and the first version of
/// this store wrote to `CaseHistory` instead — a different table with a
/// different purpose. The note was persisted, the page reported success, and
/// the timeline stayed empty. Nothing failed loudly, which is why only running
/// the page found it.
/// </summary>
internal sealed class EfCaseNoteStore(IDbContextFactory<PegasusDbContext> contextFactory)
    : ICaseNoteStore
{
    public async Task AddAsync(
        AddCaseNoteRequest request,
        DateTimeOffset occurredAtUtc,
        CancellationToken cancellationToken)
    {
        if (request.Note.Length > AddCaseNote.MaximumLength)
        {
            throw new ArgumentException(
                $"A note cannot exceed {AddCaseNote.MaximumLength} characters.",
                nameof(request));
        }

        var requestHash = RequestHash(request);
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        var workflow = await context.CaseWorkflows
            .SingleOrDefaultAsync(item => item.CaseId == request.CaseId, cancellationToken)
            ?? throw new KeyNotFoundException($"Case '{request.CaseId}' was not found.");

        // Replay protection is the operation key, as everywhere else: a resubmitted
        // form must not leave the case wearing the same note twice.
        var replay = await context.CaseWorkflowEvents
            .AsNoTracking()
            .Where(
                item => item.CaseId == request.CaseId
                    && item.OperationKey == request.OperationKey)
            .Select(item => item.RequestHash)
            .SingleOrDefaultAsync(cancellationToken);
        if (replay is not null)
        {
            EnsureExactReplay(replay, requestHash);
            return;
        }

        // A note records itself and changes nothing about the case, so the
        // before and after versions are equal and the workflow row is untouched.
        var entry = CaseRecordEvents.Entry(
            workflow,
            request.Actor,
            AddCaseNote.EventType,
            request.OperationKey,
            requestHash,
            request.Note,
            occurredAtUtc);
        context.CaseWorkflowEvents.Add(entry);
        if (request.Pin)
        {
            // A closed or archived Case takes the note but no pin.
            CaseMutationGuard.RequireMutable(workflow);
            context.CaseNotePins.Add(Pin(entry, StaffNotificationPolicy.StaffId(request.Actor), occurredAtUtc));
            context.CaseWorkflowEvents.Add(CaseRecordEvents.Entry(
                workflow,
                request.Actor,
                SetCaseNotePin.PinnedEventType,
                OneCommandEditAuthority.DeriveOperationKey(request.OperationKey, ":pin"),
                requestHash,
                request.Note,
                occurredAtUtc));
        }

        try
        {
            await context.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException exception) when (exception.GetBaseException() is SqlException { Number: 2601 or 2627 })
        {
            // The operation-key index is the race-safe idempotency boundary.
            // Only a winning note with this key makes the losing submission a
            // replay; every other database failure must remain visible.
            await using var replayContext = await contextFactory.CreateDbContextAsync(cancellationToken);
            var concurrentReplay = await replayContext.CaseWorkflowEvents
                .AsNoTracking()
                .Where(
                    item => item.CaseId == request.CaseId
                        && item.OperationKey == request.OperationKey)
                .Select(item => item.RequestHash)
                .SingleOrDefaultAsync(cancellationToken);
            if (concurrentReplay is null)
            {
                throw;
            }
            EnsureExactReplay(concurrentReplay, requestHash);
        }
    }

    public Task SetPinnedAsync(
        SetCaseNotePinRequest request,
        Guid staffId,
        DateTimeOffset occurredAtUtc,
        CancellationToken cancellationToken) =>
        CaseRecordEvents.ActAsync(
            contextFactory,
            new(
                request.CaseId,
                request.Actor,
                request.OperationKey,
                request.Pinned ? SetCaseNotePin.PinnedEventType : SetCaseNotePin.UnpinnedEventType,
                request.NoteId.ToString("N")),
            occurredAtUtc,
            async (context, _) =>
            {
                var note = await context.CaseWorkflowEvents.SingleOrDefaultAsync(
                    item => item.Id == request.NoteId
                        && item.CaseId == request.CaseId
                        && item.EventType == AddCaseNote.EventType,
                    cancellationToken)
                    ?? throw new KeyNotFoundException($"Case note '{request.NoteId}' was not found.");
                var pin = await context.CaseNotePins.SingleOrDefaultAsync(
                    item => item.NoteId == request.NoteId, cancellationToken);
                if (pin is not null == request.Pinned)
                {
                    return null;
                }

                if (pin is null)
                {
                    context.CaseNotePins.Add(Pin(note, staffId, occurredAtUtc));
                }
                else
                {
                    context.CaseNotePins.Remove(pin);
                }

                return note.Reason ?? string.Empty;
            },
            cancellationToken);

    private static CaseNotePinEntity Pin(CaseWorkflowEventEntity note, Guid? staffId, DateTimeOffset occurredAtUtc) =>
        new()
        {
            NoteId = note.Id,
            CaseId = note.CaseId,
            PinnedByStaffId = staffId ?? throw new InvalidOperationException("Only a member of staff pins a Case note."),
            PinnedAtUtc = occurredAtUtc
        };

    private static string RequestHash(AddCaseNoteRequest request) =>
        CaseOperationReplay.Hash(JsonSerializer.Serialize(new
        {
            request.CaseId,
            ActorKind = request.Actor.Kind.ToString(),
            request.Actor.SubjectId,
            Roles = request.Actor.Roles.OrderBy(role => role).ToArray(),
            request.OperationKey,
            request.Note,
            request.Pin
        }));

    private static void EnsureExactReplay(string recordedHash, string requestHash)
    {
        if (!CaseOperationReplay.FixedTimeEquals(recordedHash, requestHash))
        {
            throw new InvalidOperationException(
                "This operation key is already associated with a different Case note.");
        }
    }
}
