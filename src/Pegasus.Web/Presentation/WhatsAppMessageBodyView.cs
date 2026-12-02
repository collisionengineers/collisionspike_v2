using Pegasus.Core.WhatsApp;

namespace Pegasus.Web.Presentation;

/// <summary>POST target for the inline "Request file" control on an uncollected cached file.</summary>
public sealed record WhatsAppRequestFileAction(
    string Page,
    string Handler,
    Guid? RouteId = null,
    Guid? ChatId = null,
    WhatsAppChatScope? Scope = null,
    WhatsAppContactFilter? Contact = null,
    string? Category = null,
    string? Search = null,
    int? ChatSkip = null,
    DateTimeOffset? BeforeUtc = null,
    Guid? BeforeId = null);

/// <summary>View model for the shared WhatsApp message body and media card partial.</summary>
public sealed record WhatsAppMessageBodyView(
    WhatsAppMessageRow Message,
    bool HasConfirmedContact,
    bool? AutoIngestOverride = null,
    Guid? CaseId = null,
    WhatsAppRequestFileAction? RequestFile = null,
    string? QuotedSenderName = null,
    string? QuotedMessageElementId = null);
