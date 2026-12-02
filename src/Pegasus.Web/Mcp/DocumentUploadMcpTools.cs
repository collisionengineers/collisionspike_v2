using System.ComponentModel;
using ModelContextProtocol;
using ModelContextProtocol.Server;
using Pegasus.Core.Documents;

namespace Pegasus.Web.Mcp;

internal sealed record UploadBeginToolResult(
    Guid UploadId,
    int PartBytes,
    int PartCount,
    DateTimeOffset ExpiresAtUtc,
    IReadOnlyList<int> ReceivedParts,
    bool IsReplay,
    string OperationKey);

internal sealed record UploadPartToolResult(
    Guid UploadId,
    int PartNumber,
    string Sha256,
    bool IsReplay,
    string CorrelationId);

/// <summary>
/// A document too large for one tool argument, staged in parts for
/// <c>pegasus_document_add</c>, <c>pegasus_ai_job_complete_market_research</c>
/// or <c>pegasus_market_research_submit</c>: staging is adapter mechanics, so a
/// success writes no history row and only a refusal is appended. The upload
/// belongs to whoever the call is made for
/// (<see cref="AutomationActorContext.UploadOwner"/>): the Automation client,
/// not the grant, so a part staged under one grant is used under another of
/// the same client; or the member of staff signed in from Pegasus Desktop.
/// Results carry counters and identifiers, never content.
/// </summary>
[McpServerToolType]
internal sealed class DocumentUploadMcpTools(
    DocumentUploads uploads,
    AutomationActorResolver resolver,
    AutomationMcpAuditor auditor)
{
    private const string UploadPurpose = "document-upload";

    [McpServerTool(
        Name = "pegasus_upload_begin",
        Title = "Begin document upload",
        ReadOnly = false,
        Destructive = false,
        Idempotent = true,
        OpenWorld = false,
        UseStructuredContent = true)]
    [Description("Begins staging one document of at most 10 MiB in parts for pegasus_document_add, pegasus_ai_job_complete_market_research or pegasus_market_research_submit. Declare its size and SHA-256; the result gives the uploadId, the part size and count and when the upload expires. Replaying the same operation key with the same size and SHA-256 returns the same uploadId and the parts already received.")]
    public async Task<UploadBeginToolResult> BeginAsync(
        [Description("The whole document's size in bytes, 1 to 10485760.")] long totalBytes,
        [Description("The whole document's SHA-256, 64 hexadecimal digits.")] string sha256,
        [Description(AutomationToolText.OperationKey)] string operationKey,
        CancellationToken cancellationToken = default)
    {
        var context = await resolver.RequireAsync("pegasus_upload_begin", cancellationToken);
        var key = AutomationMcpErrors.RequireOperationKey(operationKey);
        var uploadId = AutomationMcpErrors.DeriveOperationGuid(
            UploadPurpose,
            context.UploadActor,
            key);
        return await auditor.RecordDenialAsync(
            context,
            "pegasus_upload_begin",
            uploadId.ToString("D"),
            key,
            () => AutomationMcpErrors.ExecuteAsync(context, async () =>
            {
                var ticket = await uploads.ExecuteAsync(
                    new BeginDocumentUploadRequest(uploadId, context.UploadOwner, totalBytes, sha256),
                    cancellationToken);
                return new UploadBeginToolResult(
                    ticket.UploadId,
                    ticket.PartBytes,
                    ticket.PartCount,
                    ticket.ExpiresAtUtc,
                    ticket.ReceivedParts,
                    ticket.IsReplay,
                    key);
            }),
            cancellationToken);
    }

    [McpServerTool(
        Name = "pegasus_upload_part",
        Title = "Send document upload part",
        ReadOnly = false,
        Destructive = false,
        Idempotent = true,
        OpenWorld = false,
        UseStructuredContent = true)]
    [Description("Sends one part of a staged upload from pegasus_upload_begin: every part is partBytes long but the last. The part's own SHA-256 is checked before it is stored, so a damaged part is refused and nothing is stored; sending the same bytes again under a part number is a no-op.")]
    public async Task<UploadPartToolResult> PartAsync(
        [Description("The uploadId from pegasus_upload_begin.")] Guid uploadId,
        [Description("The part number, 1 to partCount.")] int partNumber,
        [Description("The part's bytes encoded as base64, at most 65536 characters.")] string contentBase64,
        [Description("The part's own SHA-256, 64 hexadecimal digits.")] string sha256,
        CancellationToken cancellationToken = default)
    {
        var context = await resolver.RequireAsync("pegasus_upload_part", cancellationToken);
        return await auditor.RecordRefusalAsync(
            context,
            "pegasus_upload_part",
            AutomationMcpAuditor.Resource(uploadId),
            null,
            () => AutomationMcpErrors.ExecuteAsync(context, async () =>
            {
                AutomationMcpErrors.RequireId(uploadId, "upload identifier");
                var content = AutomationMcpErrors.DecodeContent(
                    contentBase64,
                    DocumentUploadLimits.PartBytes,
                    "The part content");
                var receipt = await uploads.ExecuteAsync(
                    new AppendDocumentUploadPartRequest(uploadId, context.UploadOwner, partNumber, content, sha256),
                    cancellationToken);
                return new UploadPartToolResult(
                    receipt.UploadId,
                    receipt.PartNumber,
                    receipt.Sha256,
                    receipt.IsReplay,
                    AutomationMcpAuditor.CorrelationId(context, null));
            }),
            cancellationToken);
    }

    /// <summary>
    /// The content of a consuming call: exactly one of the inline base64 and a
    /// staged upload, the upload opened whole and checked against its
    /// declaration before the call claims a lease or opens a transaction.
    /// </summary>
    internal static async Task<ReadOnlyMemory<byte>> ReadContentAsync(
        DocumentUploads uploads,
        AutomationActorContext context,
        string? contentBase64,
        Guid? uploadId,
        string description,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrEmpty(contentBase64) == (uploadId is null))
        {
            throw new McpException("Exactly one of contentBase64 and uploadId is required.");
        }

        if (uploadId is not { } staged)
        {
            return AutomationMcpErrors.DecodeContent(
                contentBase64!,
                AutomationMcpErrors.MaximumDocumentBytes,
                description);
        }

        AutomationMcpErrors.RequireId(staged, "upload identifier");
        var opened = await uploads.ExecuteAsync(new OpenDocumentUploadRequest(staged, context.UploadOwner), cancellationToken);
        return opened.Content;
    }
}
