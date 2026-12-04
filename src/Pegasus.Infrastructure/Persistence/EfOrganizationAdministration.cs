using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Pegasus.Core.Cases;
using Pegasus.Core.Identity;
using Pegasus.Core.Reports;
using Pegasus.Core.Workflow;

namespace Pegasus.Infrastructure.Persistence;

public sealed class EfOrganizationAdministration(
    IDbContextFactory<PegasusDbContext> contextFactory,
    TimeProvider timeProvider)
    : IOrganizationAdministrationStore,
      IOrganizationAdministrationQueries
{
    private const string UpdatePrincipalReportSettingsKind = "update_principal_report_settings";
    private const string UpdatePrincipalReportSendingKind = "update_principal_report_sending";
    private const string UpdatePrincipalWorkflowKind = "update_principal_workflow";
    private const string ReplacePrincipalKind = "replace_principal";
    private const string PolicyVersion = "organization-principal-administration/v1";
    internal static readonly JsonSerializerOptions SerializerOptions =
        new(JsonSerializerDefaults.Web);

    /// <summary>
    /// How a Principal's report sending rules are stored: camelCase names,
    /// enum names rather than numbers and no nulls, so the stored text can be
    /// read and written by hand.
    /// </summary>
    internal static readonly JsonSerializerOptions ReportSendingSerializerOptions =
        new(JsonSerializerDefaults.Web)
        {
            DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull,
            Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter() }
        };

    /// <summary>
    /// The stored text of <see cref="PrincipalReportSendingRules.Default"/>:
    /// what a new Principal row starts with.
    /// </summary>
    internal static readonly string DefaultReportSendingJson =
        ToReportSendingJson(PrincipalReportSendingRules.Default);

    private readonly IDbContextFactory<PegasusDbContext> _contextFactory =
        contextFactory ?? throw new ArgumentNullException(nameof(contextFactory));
    private readonly TimeProvider _timeProvider =
        timeProvider ?? throw new ArgumentNullException(nameof(timeProvider));

    public Task<Principal> ReplacePrincipalAsync(
        ReplacePrincipalRequest request,
        CancellationToken cancellationToken) =>
        ExecuteWithConcurrencyRetryAsync(
            token => ReplacePrincipalOnceAsync(request, token),
            cancellationToken);

    public Task<Principal> UpdatePrincipalReportSettingsAsync(
        UpdatePrincipalReportSettingsRequest request,
        CancellationToken cancellationToken) =>
        ExecuteWithConcurrencyRetryAsync(
            token => UpdatePrincipalReportSettingsOnceAsync(request, token),
            cancellationToken);

    public Task<Principal> UpdatePrincipalReportSendingAsync(
        UpdatePrincipalReportSendingRequest request,
        CancellationToken cancellationToken) =>
        ExecuteWithConcurrencyRetryAsync(
            token => UpdatePrincipalReportSendingOnceAsync(request, token),
            cancellationToken);

    public Task<Principal> UpdatePrincipalWorkflowAsync(
        UpdatePrincipalWorkflowRequest request,
        CancellationToken cancellationToken) =>
        ExecuteWithConcurrencyRetryAsync(
            token => UpdatePrincipalWorkflowOnceAsync(request, token),
            cancellationToken);

    /// <summary>
    /// Changes a principal's report settings: Report images, its report names,
    /// its fee note VAT number, its Audit workflow and its own invoice.
    ///
    /// The only principal attribute that changes in place. Everything else
    /// about a principal is immutable once work has been allocated against it,
    /// and a wrong principal is closed and replaced rather than edited — but a
    /// delivery route is not part of who the work belongs to, and a setting
    /// that could only be chosen at creation could never be switched on for
    /// the principals that already exist.
    ///
    /// It writes the same attributed permanent history every other
    /// administration operation writes, so switching the route on is as
    /// traceable as creating the principal was.
    /// </summary>
    private async Task<Principal> UpdatePrincipalReportSettingsOnceAsync(
        UpdatePrincipalReportSettingsRequest request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var requestHash = HashRequest(new
        {
            command = UpdatePrincipalReportSettingsKind,
            actor = ActorMaterial(request.Actor),
            request.PrincipalId,
            request.ExpectedVersion,
            request.ExpectedContactVersion,
            request.Reason,
            request.ReportImages,
            request.ReportNames,
            request.FeeNoteVatNumber,
            request.AuditWorkflow,
            request.PrincipalInvoice,
            request.InvoiceVatNumber,
            request.InvoicePaymentTerms
        });

        await using var context = await _contextFactory.CreateDbContextAsync(cancellationToken);
        await using var transaction = await context.Database.BeginReadCommittedAsync(cancellationToken);
        var receipt = await FindReceiptAsync(context, request.OperationKey, cancellationToken);
        if (receipt is not null)
        {
            var replay = ReadReplay<Principal>(
                receipt,
                UpdatePrincipalReportSettingsKind,
                requestHash);
            await transaction.CommitAsync(cancellationToken);
            return replay;
        }

        var entity = await context.Principals
            .Include(item => item.Organization)
            .SingleOrDefaultAsync(item => item.Id == request.PrincipalId, cancellationToken)
            ?? throw Error(OrganizationAdministrationError.PrincipalNotFound);
        var contact = RequireContactVersion(entity.Organization, request.ExpectedContactVersion);
        var before = ToPrincipal(entity);
        var result = OrganizationAdministrationPolicy.PlanPrincipalReportSettingsUpdate(
            before,
            request.ExpectedVersion,
            request.ReportImages,
            request.ReportNames,
            request.FeeNoteVatNumber,
            request.AuditWorkflow,
            request.PrincipalInvoice,
            request.InvoiceVatNumber,
            request.InvoicePaymentTerms);

        entity.ReportImages = result.ReportImages;
        WriteReportNames(entity, result.ReportNames);
        entity.FeeNoteVatNumber = result.FeeNoteVatNumber;
        entity.AuditWorkflow = PrincipalAuditWorkflowPolicy.ToCode(result.AuditWorkflow);
        entity.PrincipalInvoice = PrincipalInvoicePolicy.ToCode(result.PrincipalInvoice);
        entity.InvoiceVatNumber = result.InvoiceVatNumber;
        entity.InvoicePaymentTerms = result.InvoicePaymentTerms;
        entity.Version = result.Version;

        var now = _timeProvider.GetUtcNow();
        AddReceipt(
            context,
            request.OperationKey,
            UpdatePrincipalReportSettingsKind,
            requestHash,
            result,
            now);
        AddHistory(
            context,
            "principal",
            entity.Id,
            "principal_report_settings_updated",
            request.Actor,
            request.OperationKey,
            now,
            request.Reason,
            before,
            result);
        AdvancePrincipalContactVersion(contact);
        await SaveChangesAsync(context, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return result;
    }

    /// <summary>
    /// Replaces a principal's report sending rules in place, with the same
    /// receipt, attributed history and contact version the report settings carry.
    /// </summary>
    private async Task<Principal> UpdatePrincipalReportSendingOnceAsync(
        UpdatePrincipalReportSendingRequest request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var requestHash = HashRequest(new
        {
            command = UpdatePrincipalReportSendingKind,
            actor = ActorMaterial(request.Actor),
            request.PrincipalId,
            request.ExpectedVersion,
            request.ExpectedContactVersion,
            rules = request.Rules.Canonical()
        });

        await using var context = await _contextFactory.CreateDbContextAsync(cancellationToken);
        await using var transaction = await context.Database.BeginReadCommittedAsync(cancellationToken);
        var receipt = await FindReceiptAsync(context, request.OperationKey, cancellationToken);
        if (receipt is not null)
        {
            var replay = ReadReplay<Principal>(
                receipt,
                UpdatePrincipalReportSendingKind,
                requestHash);
            await transaction.CommitAsync(cancellationToken);
            return replay;
        }

        var entity = await context.Principals
            .Include(item => item.Organization)
            .SingleOrDefaultAsync(item => item.Id == request.PrincipalId, cancellationToken)
            ?? throw Error(OrganizationAdministrationError.PrincipalNotFound);
        var contact = RequireContactVersion(entity.Organization, request.ExpectedContactVersion);
        var before = ToPrincipal(entity);
        var result = OrganizationAdministrationPolicy.PlanPrincipalReportSendingUpdate(
            before,
            request.ExpectedVersion,
            request.Rules);

        entity.ReportSendingRulesJson = ToReportSendingJson(result.ReportSending);
        entity.Version = result.Version;

        var now = _timeProvider.GetUtcNow();
        AddReceipt(
            context,
            request.OperationKey,
            UpdatePrincipalReportSendingKind,
            requestHash,
            result,
            now);
        AddHistory(
            context,
            "principal",
            entity.Id,
            "principal_report_sending_updated",
            request.Actor,
            request.OperationKey,
            now,
            null,
            before,
            result);
        AdvancePrincipalContactVersion(contact);
        await SaveChangesAsync(context, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return result;
    }

    /// <summary>
    /// Replaces a principal's workflow in place, with the same receipt,
    /// attributed history and contact version its sending rules carry. The
    /// sending rules are not touched.
    /// </summary>
    private async Task<Principal> UpdatePrincipalWorkflowOnceAsync(
        UpdatePrincipalWorkflowRequest request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var requestHash = HashRequest(new
        {
            command = UpdatePrincipalWorkflowKind,
            actor = ActorMaterial(request.Actor),
            request.PrincipalId,
            request.ExpectedVersion,
            request.ExpectedContactVersion,
            workflow = request.Workflow.Canonical()
        });

        await using var context = await _contextFactory.CreateDbContextAsync(cancellationToken);
        await using var transaction = await context.Database.BeginReadCommittedAsync(cancellationToken);
        var receipt = await FindReceiptAsync(context, request.OperationKey, cancellationToken);
        if (receipt is not null)
        {
            var replay = ReadReplay<Principal>(receipt, UpdatePrincipalWorkflowKind, requestHash);
            await transaction.CommitAsync(cancellationToken);
            return replay;
        }

        var entity = await context.Principals
            .Include(item => item.Organization)
            .SingleOrDefaultAsync(item => item.Id == request.PrincipalId, cancellationToken)
            ?? throw Error(OrganizationAdministrationError.PrincipalNotFound);
        var contact = RequireContactVersion(entity.Organization, request.ExpectedContactVersion);
        var before = ToPrincipal(entity);
        var result = OrganizationAdministrationPolicy.PlanPrincipalWorkflowUpdate(
            before,
            request.ExpectedVersion,
            request.Workflow);

        entity.WorkflowJson = PrincipalWorkflow.ToStoredText(result.Workflow);
        entity.Version = result.Version;

        var now = _timeProvider.GetUtcNow();
        AddReceipt(context, request.OperationKey, UpdatePrincipalWorkflowKind, requestHash, result, now);
        AddHistory(
            context,
            "principal",
            entity.Id,
            "principal_workflow_updated",
            request.Actor,
            request.OperationKey,
            now,
            null,
            before,
            result);
        AdvancePrincipalContactVersion(contact);
        await SaveChangesAsync(context, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return result;
    }

    private async Task<Principal> ReplacePrincipalOnceAsync(
        ReplacePrincipalRequest request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var requestHash = HashRequest(new
        {
            command = ReplacePrincipalKind,
            actor = ActorMaterial(request.Actor),
            request.PrincipalId,
            request.ExpectedVersion,
            request.ExpectedContactVersion,
            request.SuccessorCode,
            request.Reason
        });

        await using var context = await _contextFactory.CreateDbContextAsync(cancellationToken);
        await using var transaction = await context.Database.BeginReadCommittedAsync(cancellationToken);
        var receipt = await FindReceiptAsync(context, request.OperationKey, cancellationToken);
        if (receipt is not null)
        {
            var replay = ReadReplay<Principal>(receipt, ReplacePrincipalKind, requestHash);
            await transaction.CommitAsync(cancellationToken);
            return replay;
        }

        var predecessor = await context.Principals
            .SingleOrDefaultAsync(item => item.Id == request.PrincipalId, cancellationToken)
            ?? throw Error(OrganizationAdministrationError.PrincipalNotFound);
        var contact = await RequirePrincipalContactVersionAsync(
            context, predecessor, request.ExpectedContactVersion, cancellationToken);
        var before = ToPrincipal(predecessor);
        var codeAlreadyExists = await context.Principals
            .AsNoTracking()
            .AnyAsync(
                item => item.Code == request.SuccessorCode,
                cancellationToken);
        var replacement = OrganizationAdministrationPolicy.PlanPrincipalReplacement(
            before,
            request.ExpectedVersion,
            Guid.NewGuid(),
            request.SuccessorCode,
            codeAlreadyExists);
        predecessor.IsActive = replacement.Predecessor.IsActive;
        predecessor.SuccessorId = replacement.Predecessor.SuccessorId;
        predecessor.Version = replacement.Predecessor.Version;
        var result = replacement.Successor;
        var successor = new PrincipalEntity
        {
            Id = result.Id,
            OrganizationId = result.OrganizationId,
            Code = result.Code,
            SequenceLineageId = result.SequenceLineageId,
            PredecessorId = result.PredecessorId,
            SuccessorId = result.SuccessorId,
            IsActive = result.IsActive,
            InspectionMode = PrincipalInspectionModePolicy.ToCode(result.InspectionMode),
            DefaultFee = result.DefaultFee,
            SendFromMailbox = result.SendFromMailbox,
            ReportImages = result.ReportImages,
            ReportSendingRulesJson = ToReportSendingJson(result.ReportSending),
            WorkflowJson = PrincipalWorkflow.ToStoredText(result.Workflow),
            InspectionReportNameFirst = result.ReportNames.InspectionFirst,
            InspectionReportNameResend = result.ReportNames.InspectionResend,
            AuditReportNameFirst = result.ReportNames.AuditFirst,
            AuditReportNameResend = result.ReportNames.AuditResend,
            AuditReportNameInitial = result.ReportNames.AuditInitial,
            FeeNoteVatNumber = result.FeeNoteVatNumber,
            AuditWorkflow = PrincipalAuditWorkflowPolicy.ToCode(result.AuditWorkflow),
            PrincipalInvoice = PrincipalInvoicePolicy.ToCode(result.PrincipalInvoice),
            InvoiceVatNumber = result.InvoiceVatNumber,
            InvoicePaymentTerms = result.InvoicePaymentTerms,
            // A successor code keeps the way its Cases are referenced, so a
            // replaced Private customer code still gives registration references.
            ReferenceScheme = predecessor.ReferenceScheme,
            DefaultInspectionLocationLabel = predecessor.DefaultInspectionLocationLabel,
            DefaultInspectionAddress = predecessor.DefaultInspectionAddress,
            DefaultInspectionPostcode = predecessor.DefaultInspectionPostcode,
            DefaultInspectionSourceKind = predecessor.DefaultInspectionSourceKind,
            DefaultInspectionSourceRecordId = predecessor.DefaultInspectionSourceRecordId,
            DefaultInspectionSourceVersion = predecessor.DefaultInspectionSourceVersion,
            Version = result.Version
        };
        var predecessorAfter = replacement.Predecessor;
        var now = _timeProvider.GetUtcNow();
        context.Principals.Add(successor);
        // The successor offers the predecessor's reviewed inspection locations;
        // the predecessor keeps its links, so its open Cases keep their list.
        var inspectionLocationIds = await context.InspectionLocationPrincipalLinks.AsNoTracking()
            .Where(link => link.PrincipalId == predecessor.Id)
            .Select(link => link.InspectionLocationId)
            .ToArrayAsync(cancellationToken);
        foreach (var inspectionLocationId in inspectionLocationIds)
        {
            context.InspectionLocationPrincipalLinks.Add(
                new() { PrincipalId = successor.Id, InspectionLocationId = inspectionLocationId });
        }
        AddReceipt(
            context,
            request.OperationKey,
            ReplacePrincipalKind,
            requestHash,
            result,
            now);
        AddHistory(
            context,
            "principal",
            predecessor.Id,
            "principal_replaced",
            request.Actor,
            request.OperationKey,
            now,
            request.Reason,
            before,
            predecessorAfter);
        AddHistory(
            context,
            "principal",
            successor.Id,
            "principal_created_as_successor",
            request.Actor,
            request.OperationKey,
            now,
            request.Reason,
            before: null,
            after: result);
        AdvancePrincipalContactVersion(contact);
        await SaveChangesAsync(context, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return result;
    }

    public async Task<PrincipalAdministrationDetails?> GetPrincipalAsync(
        Guid principalId, CancellationToken cancellationToken)
    {
        await using var context = await _contextFactory.CreateDbContextAsync(cancellationToken);
        var row = await context.Principals.AsNoTracking()
            .Where(item => item.Id == principalId)
            .Select(item => new
            {
                Principal = item,
                item.Organization.Name,
                item.Organization.NotesOnEveryCase,
                AllocatedCount = context.Cases.Count(caseItem => caseItem.PrincipalId == item.Id)
            })
            .SingleOrDefaultAsync(cancellationToken);
        return row is null ? null : new(row.Name, ToSummary(row.Principal, row.AllocatedCount, row.NotesOnEveryCase));
    }

    private static PrincipalAdministrationSummary ToSummary(
        PrincipalEntity entity,
        int allocatedCaseCount,
        string? notesOnEveryCase) =>
        new(
            entity.Id,
            entity.OrganizationId,
            entity.Code,
            entity.SequenceLineageId,
            entity.PredecessorId,
            entity.SuccessorId,
            entity.IsActive,
            entity.Version,
            allocatedCaseCount,
            PrincipalInspectionModePolicy.Parse(entity.InspectionMode),
            ReadReportSending(entity.ReportSendingRulesJson),
            entity.DefaultInspectionLocationLabel,
            entity.DefaultInspectionAddress,
            entity.DefaultInspectionPostcode,
            entity.DefaultInspectionSourceKind,
            entity.DefaultInspectionSourceRecordId is { Length: > 0 } sourceRecordId
                ? Guid.Parse(sourceRecordId)
                : null,
            entity.DefaultInspectionSourceVersion,
            notesOnEveryCase,
            entity.DefaultFee,
            ReadReportNames(entity),
            entity.FeeNoteVatNumber,
            PrincipalAuditWorkflowPolicy.Parse(entity.AuditWorkflow),
            PrincipalInvoicePolicy.Parse(entity.PrincipalInvoice),
            entity.InvoiceVatNumber,
            entity.InvoicePaymentTerms,
            entity.SendFromMailbox,
            entity.ReportImages,
            PrincipalWorkflow.FromStoredText(entity.WorkflowJson));

    internal static Principal ToPrincipal(PrincipalEntity entity) =>
        new(
            entity.Id,
            entity.OrganizationId,
            entity.Code,
            entity.SequenceLineageId,
            entity.PredecessorId,
            entity.SuccessorId,
            entity.IsActive,
            entity.Version,
            PrincipalInspectionModePolicy.Parse(entity.InspectionMode),
            ReadReportSending(entity.ReportSendingRulesJson),
            entity.Organization?.NotesOnEveryCase,
            entity.DefaultFee,
            ReadReportNames(entity),
            entity.FeeNoteVatNumber,
            PrincipalAuditWorkflowPolicy.Parse(entity.AuditWorkflow),
            PrincipalInvoicePolicy.Parse(entity.PrincipalInvoice),
            entity.InvoiceVatNumber,
            entity.InvoicePaymentTerms,
            entity.SendFromMailbox,
            entity.ReportImages,
            PrincipalWorkflow.FromStoredText(entity.WorkflowJson));

    /// <summary>A Principal's report names as its five columns hold them.</summary>
    internal static PrincipalReportNames ReadReportNames(PrincipalEntity entity) =>
        new(
            entity.InspectionReportNameFirst,
            entity.InspectionReportNameResend,
            entity.AuditReportNameFirst,
            entity.AuditReportNameResend,
            entity.AuditReportNameInitial);

    private static void WriteReportNames(PrincipalEntity entity, PrincipalReportNames names)
    {
        entity.InspectionReportNameFirst = names.InspectionFirst;
        entity.InspectionReportNameResend = names.InspectionResend;
        entity.AuditReportNameFirst = names.AuditFirst;
        entity.AuditReportNameResend = names.AuditResend;
        entity.AuditReportNameInitial = names.AuditInitial;
    }

    /// <summary>The stored text of a principal's rules.</summary>
    internal static string ToReportSendingJson(PrincipalReportSendingRules rules) =>
        JsonSerializer.Serialize(rules, ReportSendingSerializerOptions);

    /// <summary>
    /// Stored rules are read back through the same rules they were saved
    /// under. Only the built shape is read: text in any earlier shape
    /// fails as JSON.
    /// </summary>
    internal static PrincipalReportSendingRules ReadReportSending(string json) =>
        PrincipalReportSendingRules.Normalize(
            JsonSerializer.Deserialize<PrincipalReportSendingRules>(json, ReportSendingSerializerOptions)!);

    internal static async Task<OrganizationEntity> RequirePrincipalContactVersionAsync(
        PegasusDbContext context,
        PrincipalEntity principal,
        long expectedContactVersion,
        CancellationToken cancellationToken)
    {
        var contact = await context.Organizations.SingleAsync(
            item => item.Id == principal.OrganizationId,
            cancellationToken);
        return RequireContactVersion(contact, expectedContactVersion);
    }

    /// <summary>
    /// The contact version check for a Principal read with its Organization
    /// included, so no second read of the same row.
    /// </summary>
    internal static OrganizationEntity RequireContactVersion(
        OrganizationEntity contact,
        long expectedContactVersion)
    {
        if (contact.Version != expectedContactVersion)
        {
            throw Error(OrganizationAdministrationError.StaleVersion);
        }
        return contact;
    }

    internal static void AdvancePrincipalContactVersion(OrganizationEntity contact)
    {
        contact.Version = checked(contact.Version + 1);
    }

    internal static Task<OrganizationAdministrationOperationEntity?> FindReceiptAsync(
        PegasusDbContext context,
        string operationKey,
        CancellationToken cancellationToken) =>
        context.OrganizationAdministrationOperations
            .AsNoTracking()
            .SingleOrDefaultAsync(item => item.OperationKey == operationKey, cancellationToken);

    private static T ReadReplay<T>(
        OrganizationAdministrationOperationEntity receipt,
        string commandKind,
        string requestHash)
    {
        if (!string.Equals(receipt.CommandKind, commandKind, StringComparison.Ordinal)
            || !SameHash(receipt.RequestHash, requestHash))
        {
            throw Error(OrganizationAdministrationError.OperationConflict);
        }

        try
        {
            return JsonSerializer.Deserialize<T>(receipt.ResultJson, SerializerOptions)
                ?? throw Error(OrganizationAdministrationError.OperationConflict);
        }
        catch (JsonException)
        {
            throw Error(OrganizationAdministrationError.OperationConflict);
        }
    }

    internal static bool SameHash(string left, string right)
    {
        try
        {
            return CryptographicOperations.FixedTimeEquals(
                Convert.FromHexString(left),
                Convert.FromHexString(right));
        }
        catch (FormatException)
        {
            return false;
        }
    }

    internal static void AddReceipt<T>(
        PegasusDbContext context,
        string operationKey,
        string commandKind,
        string requestHash,
        T result,
        DateTimeOffset completedAtUtc) =>
        context.OrganizationAdministrationOperations.Add(new()
        {
            OperationKey = operationKey,
            CommandKind = commandKind,
            RequestHash = requestHash,
            ResultJson = JsonSerializer.Serialize(result, SerializerOptions),
            CompletedAtUtc = completedAtUtc
        });

    internal static void AddHistory(
        PegasusDbContext context,
        string aggregateType,
        Guid aggregateId,
        string eventKind,
        ActionActor actor,
        string operationKey,
        DateTimeOffset occurredAtUtc,
        string? reason,
        object? before,
        object after,
        string? policyVersion = null) =>
        context.ActionHistory.Add(new()
        {
            Id = Guid.NewGuid(),
            AggregateType = aggregateType,
            AggregateId = aggregateId.ToString("D"),
            EventKind = eventKind,
            ActorKind = actor.Kind.ToString(),
            ActorSubjectId = actor.SubjectId,
            ActorRolesJson = JsonSerializer.Serialize(
                actor.Roles.OrderBy(role => role).Select(role => role.ToString()),
                SerializerOptions),
            OccurredAtUtc = occurredAtUtc,
            Outcome = "Succeeded",
            CorrelationId = operationKey,
            Reason = reason,
            BeforeJson = before is null ? null : SerializeObject(before),
            AfterJson = SerializeObject(after),
            PolicyVersion = policyVersion ?? PolicyVersion
        });

    private static string SerializeObject(object value) =>
        JsonSerializer.Serialize(value, value.GetType(), SerializerOptions);

    private static ActorRequestMaterial ActorMaterial(ActionActor actor) =>
        new(
            actor.Kind.ToString(),
            actor.SubjectId,
            actor.Roles.OrderBy(role => role).Select(role => role.ToString()).ToArray());

    internal static string HashRequest<T>(T material) =>
        Convert.ToHexStringLower(
            SHA256.HashData(
                Encoding.UTF8.GetBytes(
                    JsonSerializer.Serialize(material, SerializerOptions))));

    private static Task<T> ExecuteWithConcurrencyRetryAsync<T>(
        Func<CancellationToken, Task<T>> operation,
        CancellationToken cancellationToken) =>
        StoreConcurrencyRetry.ExecuteAsync(operation, cancellationToken, IsRetryableConcurrencyFailure);

    private static bool IsRetryableConcurrencyFailure(Exception exception) =>
        exception switch
        {
            OrganizationAdministrationException
            {
                Error:
                    OrganizationAdministrationError.DuplicateOrganizationName
                    or OrganizationAdministrationError.DuplicatePrincipalCode
                    or OrganizationAdministrationError.StaleVersion
            } => true,
            SqlException { Number: 1205 or 2601 or 2627 } => true,
            DbUpdateException { InnerException: { } innerException } =>
                IsRetryableConcurrencyFailure(innerException),
            _ when exception.InnerException is not null =>
                IsRetryableConcurrencyFailure(exception.InnerException),
            _ => false
        };

    private static async Task SaveChangesAsync(
        PegasusDbContext context,
        CancellationToken cancellationToken)
    {
        try
        {
            await context.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateConcurrencyException)
        {
            throw Error(OrganizationAdministrationError.StaleVersion);
        }
        catch (DbUpdateException exception) when (
            TryMapUniqueConstraint(exception, out var error))
        {
            throw Error(error);
        }
    }

    private static bool TryMapUniqueConstraint(
        DbUpdateException exception,
        out OrganizationAdministrationError error)
    {
        if (exception.GetBaseException() is not SqlException { Number: 2601 or 2627 } sqlException)
        {
            error = default;
            return false;
        }

        if (sqlException.Message.Contains(
                "IX_Organizations_NormalizedName",
                StringComparison.OrdinalIgnoreCase))
        {
            error = OrganizationAdministrationError.DuplicateOrganizationName;
            return true;
        }
        if (sqlException.Message.Contains(
                "IX_Principals_Code",
                StringComparison.OrdinalIgnoreCase))
        {
            error = OrganizationAdministrationError.DuplicatePrincipalCode;
            return true;
        }

        error = default;
        return false;
    }

    private static OrganizationAdministrationException Error(
        OrganizationAdministrationError error) => new(error);

    private sealed record ActorRequestMaterial(
        string Kind,
        string SubjectId,
        string[] Roles);

}
