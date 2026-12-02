using System.Globalization;
using Pegasus.Core.Cases;
using Pegasus.Core.Documents;
using Pegasus.Core.Identity;
using Pegasus.Core.Intake;

namespace Pegasus.Core.Operations;

/// <summary>
/// One file a send may attach. <see cref="SourceId"/> is what it is read
/// from: the Case document version, or the intake asset of a Triage reply.
/// </summary>
public sealed record StaffMailAttachmentOption(
    string Selection, string FileName, string MediaType, long ContentLength,
    Guid SourceId = default);

public sealed class StaffMailAttachmentSelectionException(string message)
    : InvalidOperationException(message);

/// <summary>
/// A Case's sendable files and what a selection of them resolved to. A refused
/// selection leaves <see cref="Attachments"/> empty and its reason in
/// <see cref="SelectionError"/>, so a redisplay still has the options.
/// </summary>
public sealed record StaffMailCaseSelection(
    IReadOnlyList<StaffMailAttachmentOption> Options,
    IReadOnlyList<StaffMailAttachment> Attachments,
    string? SelectionError);

public interface IStaffMailAttachmentResolver
{
    Task<IReadOnlyList<StaffMailAttachmentOption>> ListCaseAsync(
        ActionActor actor, Guid caseId, CancellationToken cancellationToken);

    Task<IReadOnlyList<StaffMailAttachment>> ResolveCaseAsync(
        ActionActor actor, Guid caseId, IReadOnlyList<string> selections,
        CancellationToken cancellationToken);

    /// <summary>
    /// The Case's options together with the selections resolved against them,
    /// from one read of the Case's documents.
    /// </summary>
    async Task<StaffMailCaseSelection> SelectCaseAsync(
        ActionActor actor, Guid caseId, IReadOnlyList<string> selections,
        CancellationToken cancellationToken)
    {
        var options = await ListCaseAsync(actor, caseId, cancellationToken);
        try
        {
            return new(options, await ResolveCaseAsync(actor, caseId, selections, cancellationToken), null);
        }
        catch (StaffMailAttachmentSelectionException exception)
        {
            return new(options, [], exception.Message);
        }
    }

    Task<IReadOnlyList<StaffMailAttachmentOption>> ListIntakeAsync(
        ActionActor actor, Guid receiptId, CancellationToken cancellationToken);

    /// <summary>
    /// The receipt's sendable attachments from a receipt the caller has already
    /// read, so the page does not read it twice.
    /// </summary>
    Task<IReadOnlyList<StaffMailAttachmentOption>> ListIntakeAsync(
        ActionActor actor, IntakeReceipt receipt, CancellationToken cancellationToken) =>
        ListIntakeAsync(actor, receipt.Id, cancellationToken);

    Task<IReadOnlyList<StaffMailAttachment>> ResolveIntakeAsync(
        ActionActor actor, Guid receiptId, IReadOnlyList<string> selections,
        CancellationToken cancellationToken);
}

public sealed class StaffMailAttachmentResolver(ICaseDocumentQueries caseDocuments, IGetIntake getIntake)
    : IStaffMailAttachmentResolver
{
    public async Task<IReadOnlyList<StaffMailAttachmentOption>> ListCaseAsync(
        ActionActor actor, Guid caseId, CancellationToken cancellationToken) =>
        (await ReadCaseAsync(actor, caseId, cancellationToken)).Select(ToOption).ToArray();

    public async Task<IReadOnlyList<StaffMailAttachment>> ResolveCaseAsync(
        ActionActor actor, Guid caseId, IReadOnlyList<string> selections,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(selections);
        return Resolve(await ReadCaseAsync(actor, caseId, cancellationToken), selections);
    }

    public async Task<StaffMailCaseSelection> SelectCaseAsync(
        ActionActor actor, Guid caseId, IReadOnlyList<string> selections,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(selections);
        var available = await ReadCaseAsync(actor, caseId, cancellationToken);
        var options = available.Select(ToOption).ToArray();
        try
        {
            return new(options, Resolve(available, selections), null);
        }
        catch (StaffMailAttachmentSelectionException exception)
        {
            return new(options, [], exception.Message);
        }
    }

    public async Task<IReadOnlyList<StaffMailAttachmentOption>> ListIntakeAsync(
        ActionActor actor, Guid receiptId, CancellationToken cancellationToken) =>
        (await ReadIntakeAsync(actor, receiptId, cancellationToken)).Select(ToOption).ToArray();

    public Task<IReadOnlyList<StaffMailAttachmentOption>> ListIntakeAsync(
        ActionActor actor, IntakeReceipt receipt, CancellationToken cancellationToken)
    {
        StaffAuthorization.Require(actor, StaffAccessRight.PerformCasework);
        return Task.FromResult<IReadOnlyList<StaffMailAttachmentOption>>(
            SendableIntakeAttachments(receipt).Select(ToOption).ToArray());
    }

    public async Task<IReadOnlyList<StaffMailAttachment>> ResolveIntakeAsync(
        ActionActor actor, Guid receiptId, IReadOnlyList<string> selections,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(selections);
        return Resolve(await ReadIntakeAsync(actor, receiptId, cancellationToken), selections);
    }

    private async Task<IReadOnlyList<StaffMailAttachment>> ReadCaseAsync(
        ActionActor actor, Guid caseId, CancellationToken cancellationToken)
    {
        StaffAuthorization.Require(actor, StaffAccessRight.PerformCasework);
        if (caseId == Guid.Empty)
        {
            throw new ArgumentException("A case identifier is required.", nameof(caseId));
        }

        var documents = await caseDocuments.ListAsync(caseId, cancellationToken);
        return CaseFiles.Live(documents)
            .Select(file => new StaffMailAttachment(
                file.Occurrence.DocumentId, file.Version.Id, file.Version.Sha256,
                file.Version.ContentLength, file.Version.FileName, file.Version.MediaType))
            .Where(IsSendable)
            .DistinctBy(SelectionOf, StringComparer.Ordinal)
            .ToArray();
    }

    private async Task<IReadOnlyList<StaffMailAttachment>> ReadIntakeAsync(
        ActionActor actor, Guid receiptId, CancellationToken cancellationToken)
    {
        var receipt = await getIntake.ExecuteAsync(new(receiptId, actor), cancellationToken)
            ?? throw new StaffMailAttachmentSelectionException(
                "The selected Triage attachments are no longer available.");
        return SendableIntakeAttachments(receipt);
    }

    private static StaffMailAttachment[] SendableIntakeAttachments(IntakeReceipt receipt) =>
        IntakeFileIdentity.Ordered(receipt)
            .Where(asset => asset.CustodyState == IncomingArtifactCustodyState.Confirmed)
            .Select(asset => new StaffMailAttachment(
                null, null, asset.ContentHash, asset.ContentLength,
                asset.FileName, asset.MediaType, asset.Id, receipt.Id))
            .Where(IsSendable)
            .DistinctBy(SelectionOf, StringComparer.Ordinal)
            .ToArray();

    private static List<StaffMailAttachment> Resolve(
        IReadOnlyList<StaffMailAttachment> available,
        IReadOnlyList<string> selections)
    {
        if (selections.Count == 0)
        {
            return [];
        }
        if (selections.Count != selections.Distinct(StringComparer.Ordinal).Count())
        {
            throw Changed();
        }

        var bySelection = available.ToDictionary(SelectionOf, StringComparer.Ordinal);
        var resolved = new List<StaffMailAttachment>(selections.Count);
        foreach (var selection in selections)
        {
            if (!bySelection.TryGetValue(selection, out var attachment))
            {
                throw Changed();
            }
            resolved.Add(attachment);
        }
        return resolved;
    }

    private static StaffMailAttachmentOption ToOption(StaffMailAttachment attachment) =>
        new(SelectionOf(attachment), attachment.FileName, attachment.MediaType,
            attachment.ContentLength, attachment.IntakeAssetId ?? attachment.VersionId ?? Guid.Empty);

    private static bool IsSendable(StaffMailAttachment attachment) =>
        attachment.ContentLength > 0
        && attachment.Sha256.Length == 64
        && !string.IsNullOrWhiteSpace(attachment.FileName)
        && !string.IsNullOrWhiteSpace(attachment.MediaType);

    private static string SelectionOf(StaffMailAttachment attachment)
    {
        var identity = attachment.IntakeAssetId is { } assetId
            ? $"I|{attachment.IntakeReceiptId:D}|{assetId:D}"
            : $"D|{attachment.DocumentId:D}|{attachment.VersionId:D}";
        return $"{identity}|{attachment.Sha256.ToUpperInvariant()}|{attachment.ContentLength.ToString(CultureInfo.InvariantCulture)}";
    }

    /// <summary>The refusal of a selected attachment the Case no longer offers as it was; a report send's offered files use it too.</summary>
    public const string SelectionChanged =
        "One or more selected attachments changed or are no longer available. Review the attachments and try again.";

    private static StaffMailAttachmentSelectionException Changed() => new(SelectionChanged);
}
