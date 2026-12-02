using Pegasus.Core.WhatsApp;

namespace Pegasus.Web.Presentation;

/// <summary>View model for the shared WhatsApp message body and media card partial.</summary>
public sealed record WhatsAppMessageBodyView(
    WhatsAppMessageRow Message,
    bool HasConfirmedContact,
    bool? AutoIngestOverride = null,
    Guid? CaseId = null,
    string? QuotedSenderName = null,
    string? QuotedMessageElementId = null);
