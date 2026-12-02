using System.Globalization;
using Pegasus.Core.Operations;
using Pegasus.Core.WhatsApp;

namespace Pegasus.Web.Presentation;

public static partial class OperatorLabels
{
    /// <summary>
    /// Every operator-facing label on <c>/WhatsApp</c> and Case <c>Files → WhatsApp</c> (v56).
    /// No raw enum names, snake_case codes, JIDs or byte counts reach markup.
    /// </summary>
    public static class WhatsApp
    {
        public const string Title = "WhatsApp";
        public const string BackToIntegrations = "Back to Integrations";
        public const string TabLabel = "WhatsApp";
        public const string OpenInWhatsApp = "Open in WhatsApp";
        public const string ChatList = "Chat list";
        public const string ChatThread = "Chat thread";
        public const string View = "View";
        public const string Contact = "Contact";
        public const string Category = "Category";
        public const string SearchPlaceholder = "Search chats, phones or plates";
        public const string SelectChat = "Select a chat to view messages.";
        public const string NoChatsYet = "No chats yet.";
        public const string NoMatchingChats = "No chats match the current filters.";
        public const string SelectMessages = "Select";
        public const string Manage = "Manage";
        public const string GroupChat = "Group chat";
        public const string DirectChat = "Direct chat";
        public const string PendingAdminConfirmation = "Pending Administrator confirmation";
        public const string LinkedContact = "Linked contact";
        public const string NoContactLinked = "No contact linked.";
        public const string SelectMessagesHint = "Select messages to link to a Case";
        public const string Query = "Query";
        public const string SystemNotice = "System notice";
        public const string Poll = "Poll";
        public const string Event = "Event";
        public const string Sticker = "Sticker";
        public const string UnsupportedMessage = "Unsupported message";
        public const string NoMessagesKept = "No messages kept for this chat.";
        public const string NoLinkedMessages = "No WhatsApp messages linked to this Case.";
        public const string NoContactChats = "None of this Case's contacts have a linked WhatsApp chat.";
        public const string NoMatchingMessages = "No messages match the current filters.";
        public const string NextChats = "Next";
        public const string PreviousChats = "Previous";
        public const string LoadEarlierMessages = "Load earlier messages";
        public const string NewestMessages = "Newest messages";
        public const string LinkToCase = "Link to Case";
        public const string Unlink = "Unlink";
        public const string LinkedToThisCase = "Linked to this Case.";
        public const string UnlinkedFromThisCase = "Unlinked from this Case.";
        public const string Confirm = "Confirm";
        public const string Dismiss = "Dismiss";
        public const string EditNote = "Edit note";
        public const string AddContactLink = "Add contact link";
        public const string LinkToContactTitle = "Link to contact";
        public const string SaveLink = "Save link";
        public const string ContactSearchPlaceholder = "Contact name or type";
        public const string SaveNote = "Save note";
        public const string ContactNoteLabel = "How this chat relates to the contact";
        public const string FileCollection = "File collection";
        public const string FileCollectionFollow = "Follow setting";
        public const string FileCollectionOn = "On";
        public const string FileCollectionOff = "Off";
        public const string Save = "Save";
        public const string FileToCase = "File to Case";
        public const string RecordChase = "Record chase";
        public const string OpenQuery = "Open query";
        public const string ContactLinkSaved = "Contact link saved.";
        public const string ContactDismissed = "Suggested link dismissed.";
        public const string ContactUnlinked = "Contact link removed.";
        public const string ContactNoteSaved = "Note updated.";
        public const string FileCollectionSaved = "File collection updated.";
        public const string FiledToCaseImages = "Filed to Case Images.";
        public const string FiledToCaseDocuments = "Filed to Case Documents.";
        public const string ChaseRecordedNotice = "Chase recorded.";
        public const string QueryOpenedNotice = "Query opened.";
        public const string EditLeaseRequiredNotice = "Start editing the Case to perform this action.";
        public const string Clear = "Clear";
        public const string Receipts = "Receipts";
        public const string MessageReceipts = "Message receipts";
        public const string Recipient = "Recipient";
        public const string Members = "Members";
        public const string GroupAdmin = "Group admin";
        public const string Phone = "Phone";
        public const string Role = "Role";
        public const string Name = "Name";
        public const string AllMessages = "All messages";
        public const string NotOnThisCase = "Not on this Case";
        public const string SearchContactMessages = "Search contact messages";
        public const string MessageDeleted = "Message deleted";
        public const string Edited = "Edited";
        public const string EarlierMessageRemoved = "Earlier message no longer kept";
        public const string VoiceCall = "Voice call";
        public const string LocationShared = "Location shared";
        public const string ContactCard = "Contact card";
        public const string AudioNotCollected = "Audio not collected";
        public const string ReadyToFile = "Ready to file";
        public const string NotOnOfficePc = "Not on office PC";
        public const string WaitingForUpload = "Waiting for upload";
        public const string NotCollectedNoContact = "Not collected (no confirmed contact)";
        public const string NotCollectedOff = "Not collected (collection off)";
        public const string NotCollected = "Not collected";
        public const string NotCollectedVideo = "Not collected (video)";
        public const string FiledInImages = "Filed in Images";
        public const string FiledInDocuments = "Filed in Documents";
        public const string ChaseRecorded = "Chase recorded";
        public const string Suggested = "Suggested";
        public const string NoContact = "No contact";
        public const string DesktopClosed = "WhatsApp Desktop closed";
        public const string ConnectionStale = "WhatsApp connection stale";

        // A contact's own page (Administration › Contacts).
        public const string Chat = "Chat";
        public const string LastActivity = "Last activity";
        public const string Confirmed = "Confirmed";
        public const string LinkChat = "Link a chat";
        public const string NoChatsLinkedToContact = "No WhatsApp chats linked to this contact.";

        public static string LinkedToCaseTab(int count) =>
            string.Create(CultureInfo.InvariantCulture, $"Linked to Case ({count})");

        public static string AllFromContactTab(string? contactName) =>
            string.IsNullOrWhiteSpace(contactName) ? "All from contact" : $"All from {contactName}";

        public static string KeptMessagesFrom(DateTimeOffset receivedAtUtc) =>
            $"Kept messages from {OfficeDate(receivedAtUtc)} onwards";

        public static string LinkedTo(string caseReference) => $"Linked to {caseReference}.";

        public static string UnlinkExistingRoleFirst(string? role) =>
            string.IsNullOrWhiteSpace(role)
                ? "A contact of that role is already linked to this chat."
                : $"Unlink existing {ContactRoleLabel(role)} first.";

        public static string AlbumPhotosCount(int count) =>
            string.Create(CultureInfo.InvariantCulture, $"{count} photos");

        public static string ChatListTime(DateTimeOffset atUtc, DateTimeOffset nowUtc) =>
            string.Equals(OfficeDate(atUtc), OfficeDate(nowUtc), StringComparison.Ordinal)
                ? OfficeClock(atUtc)
                : OfficeDate(atUtc);

        public static string SenderDisplayName(
            bool fromMe,
            bool isCollisionEngineersSender,
            string? senderName,
            string? senderPhone,
            string fallbackChatName)
        {
            if (fromMe)
            {
                return "Collision Engineers";
            }

            if (!string.IsNullOrWhiteSpace(senderName)
                && !(isCollisionEngineersSender && string.Equals(senderName.Trim(), "Me", StringComparison.OrdinalIgnoreCase)))
            {
                return senderName;
            }

            if (isCollisionEngineersSender)
            {
                return "Collision Engineers";
            }

            return !string.IsNullOrWhiteSpace(senderPhone) ? senderPhone : fallbackChatName;
        }

        public static bool IsSystemNoticeType(string? messageType) =>
            string.Equals(messageType, "gp2", StringComparison.OrdinalIgnoreCase)
            || string.Equals(messageType, "e2e_notification", StringComparison.OrdinalIgnoreCase)
            || string.Equals(messageType, "notification", StringComparison.OrdinalIgnoreCase)
            || string.Equals(messageType, "notification_template", StringComparison.OrdinalIgnoreCase)
            || string.Equals(messageType, "protocol", StringComparison.OrdinalIgnoreCase);

        public static string FormatCoordinates(double? latitude, double? longitude) =>
            latitude is { } lat && longitude is { } lon
                ? string.Create(CultureInfo.InvariantCulture, $"{lat:0.#####}, {lon:0.#####}")
                : string.Empty;

        public static string UncachedMediaLabel(
            bool isVideo,
            bool linkAsksForFile,
            bool cachedOnOfficePc,
            bool hasConfirmedContact,
            bool? autoIngestOverride) =>
            isVideo
                ? NotCollectedVideo
                : linkAsksForFile
                    ? WaitingForUpload
                    : !cachedOnOfficePc
                        ? NotOnOfficePc
                        : !hasConfirmedContact
                            ? NotCollectedNoContact
                            : autoIngestOverride == false
                                ? NotCollectedOff
                                : NotCollected;

        public static string FallbackMessageTypeLabel(string? messageType) =>
            (messageType ?? string.Empty).Trim().ToLowerInvariant() switch
            {
                "call_log" => VoiceCall,
                "location" or "live_location" => LocationShared,
                "vcard" => ContactCard,
                "audio" or "ptt" => AudioNotCollected,
                "poll_creation" => Poll,
                "event_creation" => Event,
                "sticker" => Sticker,
                _ when IsSystemNoticeType(messageType) => SystemNotice,
                _ => UnsupportedMessage
            };
        public static string ShowingChatsRange(int skip, int shown, int total)
        {
            if (shown == 0 || total == 0)
            {
                return string.Create(CultureInfo.InvariantCulture, $"Showing 0 of {total} chats");
            }

            return skip == 0
                ? string.Create(CultureInfo.InvariantCulture, $"Showing {shown} of {total} chats")
                : string.Create(CultureInfo.InvariantCulture, $"Showing {skip + 1}–{skip + shown} of {total} chats");
        }

        public static string MembersCount(int count) =>
            count == 1 ? "1 member" : string.Create(CultureInfo.InvariantCulture, $"{count} members");

        /// <summary>A chat marked unread on the office PC without an unread message reads -1.</summary>
        public static string UnreadOnWhatsApp(int count) =>
            count < 0
                ? "Marked unread on WhatsApp"
                : string.Create(CultureInfo.InvariantCulture, $"{count} unread on WhatsApp");

        public static string UnlinkedFrom(string caseReference) => $"Unlinked from {caseReference}";
        public static string UnlinkFrom(string caseReference) => $"Unlink from {caseReference}";
        public static string OnCase(string caseReference) => $"On {caseReference}";
        public static string MentionsVrm(string registration) => $"Mentions {registration}";
        public static string MentionsVrmNotOnCase(string registration) => $"Mentions {registration} · Not on this Case";

        public static string Scope(WhatsAppChatScope scope) => scope switch
        {
            WhatsAppChatScope.All => "All chats",
            WhatsAppChatScope.Groups => "Groups",
            WhatsAppChatScope.Direct => "Direct",
            WhatsAppChatScope.NeedsCase => "Needs Case",
            WhatsAppChatScope.Unread => "Unread",
            WhatsAppChatScope.SuggestedLinks => "Suggested links",
            _ => Humanise(scope.ToString())
        };

        public static string ContactFilterLabel(WhatsAppContactFilter filter) => filter switch
        {
            WhatsAppContactFilter.Any => "All contacts",
            WhatsAppContactFilter.Principal => "Principal",
            WhatsAppContactFilter.ClaimSource => "Claim Source",
            WhatsAppContactFilter.Repairer => "Repairer",
            WhatsAppContactFilter.Suggested => "Suggested",
            WhatsAppContactFilter.NoContact => "No contact",
            _ => Humanise(filter.ToString())
        };

        public static string CategoryLabel(string? category) => category switch
        {
            null or "" => "Business",
            WhatsAppAuditCategories.Business => "Business",
            WhatsAppAuditCategories.CeInternal => "CE internal",
            WhatsAppAuditCategories.Private => "Private",
            WhatsAppAuditCategories.All => "All categories",
            _ => category
        };

        public static string ContactRoleLabel(string? role) =>
            (role ?? string.Empty).Trim().ToLowerInvariant() switch
            {
                "principal" => "Principal",
                "claim_source" or "claimsource" or "claim source" => "Claim Source",
                "repairer" => "Repairer",
                "" => NoContact,
                _ => Humanise(role!)
            };

        /// <summary>
        /// Operator-facing evidence sentence for a suggested chat-to-contact link.
        /// Audit-seeded evidence words (audit=contact_details|mail|messages|name_only)
        /// are proposed for operator sign-off in PR P6a ("Waiting for the operator").
        /// </summary>
        public static string SuggestionEvidence(string? kind, string? summary)
        {
            var value = ExtractSummaryValue(summary);
            return kind switch
            {
                WhatsAppLinkEvidence.Phone => string.IsNullOrWhiteSpace(value)
                    ? "Matched by phone"
                    : $"Matched by phone ({value})",
                WhatsAppLinkEvidence.SharedMembers => string.IsNullOrWhiteSpace(value)
                    ? "Matched by shared group members"
                    : $"Matched by shared group members ({value})",
                WhatsAppLinkEvidence.Name => "Matched by chat name",
                "audit" => value switch
                {
                    "contact_details" => "Matched in audit by contact details",
                    "mail" => "Matched in audit by e-mail history",
                    "messages" => "Matched in audit by message history",
                    "name_only" => "Matched in audit by chat name",
                    _ => "Matched in audit"
                },
                WhatsAppLinkEvidence.Staff => "Linked by staff",
                _ => "Suggested match"
            };
        }

        private static string? ExtractSummaryValue(string? summary)
        {
            if (string.IsNullOrWhiteSpace(summary))
            {
                return null;
            }

            var eq = summary.IndexOf('=', StringComparison.Ordinal);
            return eq >= 0 && eq < summary.Length - 1 ? summary[(eq + 1)..].Trim() : summary.Trim();
        }

        public static string AckLabel(int? ackStatus) => ackStatus switch
        {
            0 => "Pending",
            1 => "Sent",
            2 => "Delivered",
            3 => "Read",
            4 => "Played",
            -1 => "Failed",
            _ => string.Empty
        };

        public static string AckTone(int? ackStatus) => ackStatus switch
        {
            -1 => "status--red",
            0 => "status--amber",
            3 or 4 => "status--blue",
            _ => "status--neutral"
        };

        public static string HealthSummary(WhatsAppBridgeState? state, DateTimeOffset nowUtc)
        {
            var health = WhatsAppBridgeHealthPolicy.State(state, nowUtc);
            if (health == ServiceHealthState.Configured || state?.LastHeartbeatUtc is not { } heartbeat)
            {
                return "No recorded activity";
            }

            var reportClock = OfficeClock(heartbeat);
            var batchPart = state.LastSuccessfulBatchUtc is { } batch ? $" · Last batch {OfficeClock(batch)}" : string.Empty;
            if (health == ServiceHealthState.Failed)
            {
                var faults = state.Report.DecryptionFailureCount
                    + state.Report.ProtobufFailureCount
                    + state.Report.UndecodedRecordCount;
                return faults > 0
                    ? string.Create(CultureInfo.InvariantCulture, $"Failed · Could not read {faults} messages · Last report {reportClock}")
                    : $"Failed · Last report {reportClock}";
            }

            if (health == ServiceHealthState.Partial)
            {
                return !state.Report.WhatsAppProcessRunning
                    ? $"Partial · {DesktopClosed} · Last report {reportClock}"
                    : $"Partial · {ConnectionStale} · Last report {reportClock}";
            }

            return $"Current · Last report {reportClock}{batchPart}";
        }

        public static string HealthTone(WhatsAppBridgeState? state, DateTimeOffset nowUtc) =>
            WhatsAppBridgeHealthPolicy.State(state, nowUtc) switch
            {
                ServiceHealthState.Current => "status--green",
                ServiceHealthState.Partial => "status--amber",
                ServiceHealthState.Failed => "status--red",
                _ => "status--neutral"
            };

        public static string FormatFileSizeMb(long? bytes)
        {
            if (bytes is null or <= 0)
            {
                return string.Empty;
            }

            var mb = bytes.Value / (1024d * 1024d);
            return string.Create(CultureInfo.InvariantCulture, $"{mb:0.0} MB");
        }

        public static string CaseLinkErrorText(WhatsAppCaseLinkError error) => error switch
        {
            WhatsAppCaseLinkError.CaseNotFound => "The Case could not be found.",
            WhatsAppCaseLinkError.CaseNotLinkable => "An archived Case cannot have WhatsApp messages linked to it.",
            WhatsAppCaseLinkError.MessageNotFound => "One or more selected messages could not be found.",
            WhatsAppCaseLinkError.LinkNotFound => "The message is not linked to this Case.",
            WhatsAppCaseLinkError.NoFileToFile => "This message has no kept file to file to the Case.",
            WhatsAppCaseLinkError.NotAnImage => "Only image files can be filed in Images.",
            WhatsAppCaseLinkError.AlreadyRecorded => "That action has already been recorded for this message.",
            _ => ActionNotApplied
        };

        public static string ConfirmedContact(string? role, string? name) =>
            string.IsNullOrWhiteSpace(name)
                ? ContactLinkSaved
                : $"Confirmed {ContactRoleLabel(role)}: {name}.";

        public static string ContactLinkErrorText(WhatsAppLinkError error, string? role = null) => error switch
        {
            WhatsAppLinkError.ChatNotFound => "The chat could not be found.",
            WhatsAppLinkError.ContactNotFound => "The contact could not be found.",
            WhatsAppLinkError.LinkNotFound => "That contact link could not be found.",
            WhatsAppLinkError.StaleVersion => "Another change was saved first. Refresh and try again.",
            WhatsAppLinkError.InvalidTransition => "That contact link cannot be changed in its current state.",
            WhatsAppLinkError.RoleAlreadyLinked => UnlinkExistingRoleFirst(role),
            WhatsAppLinkError.OperationConflict => "That change has already been submitted with different details.",
            _ => ActionNotApplied
        };

        public static bool IsImageMime(string? mimeType, string? messageType) =>
            (!string.IsNullOrWhiteSpace(mimeType) && mimeType.StartsWith("image/", StringComparison.OrdinalIgnoreCase))
            || string.Equals(messageType, "image", StringComparison.OrdinalIgnoreCase)
            || string.Equals(messageType, "sticker", StringComparison.OrdinalIgnoreCase);

        public static bool IsPdfMime(string? mimeType, string? fileName) =>
            string.Equals(mimeType, "application/pdf", StringComparison.OrdinalIgnoreCase)
            || (!string.IsNullOrWhiteSpace(fileName) && fileName.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase));

        public static bool IsVideoType(string? mimeType, string? messageType) =>
            (!string.IsNullOrWhiteSpace(mimeType) && mimeType.StartsWith("video/", StringComparison.OrdinalIgnoreCase))
            || string.Equals(messageType, "video", StringComparison.OrdinalIgnoreCase);
    }
}
