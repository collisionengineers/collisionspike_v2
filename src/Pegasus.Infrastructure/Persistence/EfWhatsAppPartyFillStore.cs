using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Pegasus.Core.Cases;
using Pegasus.Core.Identity;
using Pegasus.Core.Lifecycle;
using Pegasus.Core.WhatsApp;
using Pegasus.Core.Workflow;

namespace Pegasus.Infrastructure.Persistence;

/// <summary>
/// The party fill's reads and its write. A Case's empty Claim Source or
/// Repairer is filled as system work under the Case's workflow lock, the way a
/// photo link fills the Case's empty fields: the Case version advances once,
/// whoever is editing keeps their session, and the history names the values
/// written so a Save prepared before the fill keeps them
/// (<see cref="EfVehicleLookupWorkStore.FilledCaseDataSinceAsync"/>). A closed
/// or archived Case, a Triage Case and an inactive contact fill nothing.
/// </summary>
internal sealed class EfWhatsAppPartyFillStore(
    IDbContextFactory<PegasusDbContext> contextFactory) : IWhatsAppPartyFillStore
{
    public const string EventType = "whatsapp_party_filled";

    private const string ClaimSourceRole = "claim_source";
    private const string RepairerRole = "repairer";

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public async Task<IReadOnlyList<Guid>> ListCasesAsync(
        Guid? afterCaseId,
        int maximum,
        CancellationToken cancellationToken)
    {
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        var terminal = CaseLifecycleRules.TerminalStateNames();
        var hasAfter = afterCaseId is not null;
        var afterId = afterCaseId ?? Guid.Empty;
        return await (
                from link in context.Set<WhatsAppMessageCaseLinkEntity>().AsNoTracking()
                where link.UnlinkedAtUtc == null && (!hasAfter || link.CaseId.CompareTo(afterId) > 0)
                join message in context.Set<RetainedWhatsAppMessageEntity>() on link.MessageId equals message.Id
                join contact in context.Set<WhatsAppChatContactLinkEntity>() on message.ChatId equals contact.ChatId
                join organization in context.Organizations on contact.OrganizationId equals organization.Id
                join workflow in context.CaseWorkflows on link.CaseId equals workflow.CaseId
                where contact.State == WhatsAppLinkStates.Confirmed
                    && organization.Active
                    && (organization.Role == ClaimSourceRole || organization.Role == RepairerRole)
                    && workflow.ArchivedAtUtc == null
                    && !terminal.Contains(workflow.State)
                select link.CaseId)
            .Distinct()
            .OrderBy(caseId => caseId)
            .Take(maximum)
            .ToListAsync(cancellationToken);
    }

    public async Task<WhatsAppPartyEvidence?> ReadEvidenceAsync(Guid caseId, CancellationToken cancellationToken)
    {
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        var workflow = await context.CaseWorkflows.AsNoTracking()
            .Where(item => item.CaseId == caseId)
            .Select(item => new { item.State, item.ArchivedAtUtc })
            .SingleOrDefaultAsync(cancellationToken);
        if (workflow is null
            || workflow.ArchivedAtUtc is not null
            || !Enum.TryParse<CaseLifecycleState>(workflow.State, ignoreCase: false, out var state)
            || CaseLifecycleRules.IsTerminal(state))
        {
            return null;
        }

        var workId = await CaseWorkScope.CurrentIdAsync(context, caseId, cancellationToken);
        var held = await context.CaseDataFields.AsNoTracking()
            .Where(field => field.WorkId == workId
                && field.ValueKind != CaseDataCodes.Suggestion
                && (field.FieldName == CaseDataFieldNames.ClaimSourceId
                    || field.FieldName == CaseDataFieldNames.ClaimSourceName
                    || field.FieldName == CaseDataFieldNames.RepairerId
                    || field.FieldName == CaseDataFieldNames.RepairerName))
            .Select(field => field.FieldName)
            .ToListAsync(cancellationToken);
        var claimSourceHeld = held.Contains(CaseDataFieldNames.ClaimSourceId)
            || held.Contains(CaseDataFieldNames.ClaimSourceName);
        var repairerHeld = held.Contains(CaseDataFieldNames.RepairerId)
            || held.Contains(CaseDataFieldNames.RepairerName);
        if (claimSourceHeld && repairerHeld)
        {
            return new(caseId, [], []);
        }

        var contacts = await (
                from link in context.Set<WhatsAppMessageCaseLinkEntity>().AsNoTracking()
                where link.CaseId == caseId && link.UnlinkedAtUtc == null
                join message in context.Set<RetainedWhatsAppMessageEntity>() on link.MessageId equals message.Id
                join contact in context.Set<WhatsAppChatContactLinkEntity>() on message.ChatId equals contact.ChatId
                join organization in context.Organizations on contact.OrganizationId equals organization.Id
                where contact.State == WhatsAppLinkStates.Confirmed
                    && organization.Active
                    && (organization.Role == ClaimSourceRole || organization.Role == RepairerRole)
                select new { OrganizationId = organization.Id, organization.Role })
            .Distinct()
            .ToListAsync(cancellationToken);
        List<Guid> claimSources = claimSourceHeld
            ? []
            : contacts.Where(item => item.Role == ClaimSourceRole).Select(item => item.OrganizationId).ToList();
        List<Guid> repairers = repairerHeld
            ? []
            : contacts.Where(item => item.Role == RepairerRole).Select(item => item.OrganizationId).ToList();
        return new(caseId, claimSources, repairers);
    }

    public Task<bool> FillAsync(
        WhatsAppPartyFill fill,
        DateTimeOffset nowUtc,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(fill);
        return StoreConcurrencyRetry.ExecuteAsync(
            token => FillOnceAsync(fill, nowUtc, token),
            cancellationToken);
    }

    private async Task<bool> FillOnceAsync(
        WhatsAppPartyFill fill,
        DateTimeOffset nowUtc,
        CancellationToken cancellationToken)
    {
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        await using var transaction = await context.Database.BeginReadCommittedAsync(cancellationToken);
        await EfCaseWorkflowStore.AcquireWorkflowMutationLockAsync(context, fill.CaseId, cancellationToken);
        var workflow = await context.CaseWorkflows
            .Include(item => item.Case)
            .SingleOrDefaultAsync(item => item.CaseId == fill.CaseId, cancellationToken);
        if (workflow is null
            || workflow.ArchivedAtUtc is not null
            || !Enum.TryParse<CaseLifecycleState>(workflow.State, ignoreCase: false, out var state)
            || CaseLifecycleRules.IsTerminal(state))
        {
            return false;
        }

        var role = fill.Role == WhatsAppPartyRole.ClaimSource ? ClaimSourceRole : RepairerRole;
        var organization = await context.Organizations.AsNoTracking()
            .SingleOrDefaultAsync(
                item => item.Id == fill.OrganizationId && item.Active && item.Role == role,
                cancellationToken);
        if (organization is null)
        {
            return false;
        }

        var workId = await CaseWorkScope.CurrentIdAsync(context, fill.CaseId, cancellationToken);
        var fields = await context.CaseDataFields
            .Where(item => item.WorkId == workId)
            .ToListAsync(cancellationToken);
        var (idName, nameName) = fill.Role == WhatsAppPartyRole.ClaimSource
            ? (CaseDataFieldNames.ClaimSourceId, CaseDataFieldNames.ClaimSourceName)
            : (CaseDataFieldNames.RepairerId, CaseDataFieldNames.RepairerName);
        // The party is empty only where nothing is held for it and staff did not
        // empty it: a fact, a confirmed value and a cleared box all count.
        if (fields.Exists(item => item.ValueKind != CaseDataCodes.Suggestion
            && (item.FieldName == idName || item.FieldName == nameName)))
        {
            return false;
        }

        var written = new List<string>();
        void Put(string fieldName, string valueType, string? value)
        {
            if (string.IsNullOrWhiteSpace(value))
            {
                return;
            }

            // A value staff confirmed, or emptied, for a field of its own is theirs.
            if (fields.Exists(item => item.FieldName == fieldName && item.ValueKind == CaseDataCodes.Confirmed))
            {
                return;
            }

            var fact = fields.Find(item => item.FieldName == fieldName && item.ValueKind == CaseDataCodes.Fact);
            if (fact is null)
            {
                fact = new CaseDataFieldEntity
                {
                    WorkId = workId,
                    FieldName = fieldName,
                    ValueKind = CaseDataCodes.Fact,
                    ValueType = valueType,
                    Value = value.Trim(),
                    SourceKind = CaseDataCodes.IntakeEvidence,
                    SourceIdentity = organization.Id.ToString("D"),
                    SourceLabel = WhatsAppPartyFillPolicy.SourceLabel,
                    PolicyKey = WhatsAppPartyFillPolicy.PolicyKey,
                    PolicyVersion = WhatsAppPartyFillPolicy.PolicyVersion
                };
                context.CaseDataFields.Add(fact);
                fields.Add(fact);
            }
            else
            {
                fact.ValueType = valueType;
                fact.Value = value.Trim();
                fact.SourceKind = CaseDataCodes.IntakeEvidence;
                fact.SourceIdentity = organization.Id.ToString("D");
                fact.SourceLabel = WhatsAppPartyFillPolicy.SourceLabel;
                fact.PolicyKey = WhatsAppPartyFillPolicy.PolicyKey;
                fact.PolicyVersion = WhatsAppPartyFillPolicy.PolicyVersion;
            }

            written.Add(fieldName);
        }

        var version = organization.Version.ToString(CultureInfo.InvariantCulture);
        if (fill.Role == WhatsAppPartyRole.ClaimSource)
        {
            Put(CaseDataFieldNames.ClaimSourceId, CaseDataCodes.Text, organization.Id.ToString("D"));
            Put(CaseDataFieldNames.ClaimSourceVersion, CaseDataCodes.Integer, version);
            Put(CaseDataFieldNames.ClaimSourceName, CaseDataCodes.Text, organization.Name);
            Put(CaseDataFieldNames.ClaimSourceContactTelephone, CaseDataCodes.Text, organization.Telephone);
            Put(CaseDataFieldNames.ClaimSourceContactEmailAddress, CaseDataCodes.Text, organization.Email);
        }
        else
        {
            Put(CaseDataFieldNames.RepairerId, CaseDataCodes.Text, organization.Id.ToString("D"));
            Put(CaseDataFieldNames.RepairerVersion, CaseDataCodes.Integer, version);
            Put(CaseDataFieldNames.RepairerName, CaseDataCodes.Text, organization.Name);
        }

        if (written.Count == 0)
        {
            return false;
        }

        var beforeVersion = workflow.Version;
        CaseMutationGuard.Advance(workflow);
        var resultJson = JsonSerializer.Serialize(
            new { Facts = written, Role = role, OrganizationId = organization.Id },
            JsonOptions);
        var actorKind = ActorKind.Automation.ToString();
        const string reason = "A WhatsApp chat's contact filled the Case's empty party.";
        var operationKey = $"whatsapp-party-fill:{fill.CaseId:N}:{role}";
        context.CaseWorkflowEvents.Add(new()
        {
            Id = Guid.NewGuid(),
            CaseId = fill.CaseId,
            Workflow = workflow,
            EventType = EventType,
            OperationKey = $"{operationKey}:{beforeVersion}",
            RequestHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(resultJson))),
            ActorKind = actorKind,
            ActorSubjectId = WhatsAppPartyFillPolicy.RecorderId,
            ActorRolesJson = "[]",
            Reason = reason,
            OccurredAtUtc = nowUtc,
            BeforeVersion = beforeVersion,
            AfterVersion = workflow.Version,
            ResultJson = resultJson
        });
        context.ActionHistory.Add(new()
        {
            Id = Guid.NewGuid(),
            AggregateType = "case",
            AggregateId = fill.CaseId.ToString("D"),
            EventKind = EventType,
            ActorKind = actorKind,
            ActorSubjectId = WhatsAppPartyFillPolicy.RecorderId,
            ActorRolesJson = "[]",
            OccurredAtUtc = nowUtc,
            Outcome = "Succeeded",
            CorrelationId = operationKey,
            Reason = reason,
            BeforeJson = null,
            AfterJson = resultJson,
            PolicyVersion = $"{WhatsAppPartyFillPolicy.PolicyKey}/v{WhatsAppPartyFillPolicy.PolicyVersion}"
        });
        await context.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return true;
    }
}
