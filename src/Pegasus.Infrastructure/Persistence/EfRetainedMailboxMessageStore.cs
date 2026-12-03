using System.Linq.Expressions;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Pegasus.Core.Cases;
using Pegasus.Core.Identity;
using Pegasus.Core.Intake;
using Pegasus.Core.Workflow;

namespace Pegasus.Infrastructure.Persistence;

/// <summary>
/// The retained-mail read model: written by the poll, read by the workspace.
/// </summary>
internal sealed class EfRetainedMailboxMessageStore(
    IDbContextFactory<PegasusDbContext> contextFactory,
    IMemoryCache cache)
    : IRetainedMailboxMessageStore, IRetainedMailQueries, IRetainedMailClassificationStore
{
    // The mailbox list is kept in IMemoryCache like a person's release note.
    // (a 30 s sliding window under the 300 s ceiling). A Mail settings save
    // evicts it; a mailbox first seen by a poll shows once the entry expires.
    private static readonly TimeSpan MailboxListSlidingWindow = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan MailboxListCeiling = Pegasus.Core.Actors.StaffSessionPolicy.AccountReadLifetime;

    private static readonly object MailboxListKey = new();

    /// <summary>Drops the kept mailbox list, so a read begun before this call is never kept.</summary>
    internal static void EvictMailboxList(IMemoryCache memoryCache) =>
        EvictableCacheEntry.Evict(memoryCache, MailboxListKey);

    /// <summary>The preview's excerpt: eight lines or this many characters, whichever comes first.</summary>
    private const int ExcerptLength = 600;
    private const int ExcerptLines = 8;
    /// <summary>
    /// How much of the receipt's cleaned body the read paths excerpt from: the
    /// excerpt's length again as headroom for the forwarded header block it
    /// skips, so a long paragraph is still long enough to cut.
    /// </summary>
    private const int BodyHeadLength = ExcerptLength * 2;
    /// <summary>The retained column's length (<see cref="MailboxModelConfiguration"/>); the read paths excerpt the receipt's body head instead.</summary>
    internal const int StoredExcerptLength = 400;
    /// <summary>The pipeline's actor kind as <see cref="MailClassificationActor"/> packs it.</summary>
    private const string PipelineActorPrefix = "system-worker:";
    private static readonly char[] LineOrSpace = [' ', '\n'];
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public async Task RetainAsync(
        RetainedMailboxMessage message,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(message);
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        var existing = await FindExistingAsync(context, message, cancellationToken);
        if (existing is not null)
        {
            VerifySameMessage(existing, message);
            return;
        }

        var entity = new RetainedMailboxMessageEntity
        {
            Id = Guid.NewGuid(),
            MailboxId = message.MailboxId,
            MailboxAddress = message.MailboxAddress,
            // Inbound polling writes Inbox rows and an uploaded email is retained
            // under the Upload scope, which the mailbox workspace leaves out. Sent
            // and Deleted Items are declared scopes with no writer yet, and the
            // workspace says so rather than hiding the tab.
            FolderScope = ToCode(message.Folder),
            FolderIdentity = message.Metadata.FolderIdentity,
            ImmutableMessageId = message.ImmutableMessageId,
            ConversationIdentity = message.Metadata.ConversationIdentity,
            InternetMessageIdentity = message.Metadata.InternetMessageIdentity,
            CanonicalInternetMessageIdentity = CanonicalInternetMessageIdentity(message),
            InReplyToIdentitiesJson = message.Metadata.InReplyToIdentities.Count == 0
                ? null
                : JsonSerializer.Serialize(message.Metadata.InReplyToIdentities, JsonOptions),
            ExternalReceiptToken = message.ExternalReceiptToken,
            SenderAddress = message.Metadata.SenderAddress,
            SenderDisplayName = message.Metadata.SenderDisplayName,
            ToAddressesJson = JsonSerializer.Serialize(message.Metadata.ToAddresses, JsonOptions),
            CcAddressesJson = JsonSerializer.Serialize(message.Metadata.CcAddresses, JsonOptions),
            ReplyToAddressesJson = JsonSerializer.Serialize(message.Metadata.ReplyToAddresses, JsonOptions),
            Subject = message.Metadata.Subject,
            BodyExcerpt = Excerpt(message.Metadata.BodyPlainText, StoredExcerptLength),
            BodyPlainText = message.Metadata.BodyPlainText,
            IsRead = message.Metadata.IsRead,
            SourceLength = message.SourceLength,
            SourceSha256 = message.SourceSha256,
            HasHtmlBody = message.Metadata.HasHtmlBody,
            ReceivedAtUtc = message.ReceivedAtUtc,
            RetainedAtUtc = message.RetainedAtUtc
        };
        var ordinal = 0;
        foreach (var attachment in message.Metadata.Attachments)
        {
            entity.Attachments.Add(new()
            {
                Id = Guid.NewGuid(),
                RetainedMailboxMessageId = entity.Id,
                RetainedMailboxMessage = entity,
                Ordinal = ordinal++,
                FileName = attachment.FileName,
                MediaType = attachment.MediaType,
                ContentLength = attachment.ContentLength
            });
        }

        context.RetainedMailboxMessages.Add(entity);
        try
        {
            await context.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException)
        {
            // Two ticks raced on the same redelivered message. The unique index
            // settled it, and the loser has nothing left to do because the row it
            // wanted to write is the row that is there. Anything else the database
            // refused is still a failure and still reaches the poll, which leaves
            // the cursor unadvanced.
            if (!await IsAlreadyRetainedAsync(message, cancellationToken))
            {
                throw;
            }
        }
    }

    public async Task<bool> HasRetainedMessageAsync(
        Guid mailboxId,
        string immutableMessageId,
        string canonicalInternetMessageIdentity,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(immutableMessageId);
        ArgumentException.ThrowIfNullOrWhiteSpace(canonicalInternetMessageIdentity);
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        // The canonical id is unique in the mailbox's Inbox, so this reads at most
        // one row. The item id is compared here, exactly, as the wake compares it:
        // the column takes the database's collation, which can ignore case, and
        // Graph ids do not.
        var inbox = ToCode(MailFolderScope.Inbox);
        var retainedImmutableMessageId = await context.RetainedMailboxMessages
            .AsNoTracking()
            .Where(item => item.MailboxId == mailboxId
                && item.FolderScope == inbox
                && item.CanonicalInternetMessageIdentity == canonicalInternetMessageIdentity)
            .Select(item => item.ImmutableMessageId)
            .SingleOrDefaultAsync(cancellationToken);
        return string.Equals(retainedImmutableMessageId, immutableMessageId, StringComparison.Ordinal);
    }

    public async Task<IReadOnlyList<int>> CountManyAsync(
        IReadOnlyList<MailWorkspaceScope> scopes,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(scopes);
        if (scopes.Count == 0)
        {
            return [];
        }

        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        var resolved = new MailWorkspaceScope[scopes.Count];
        RetainedMailSearchMatches? found = null;
        for (var index = 0; index < scopes.Count; index++)
        {
            var scope = scopes[index];
            if (scope.SearchMatches is null
                && found is not null
                && string.Equals(found.SearchTerm, scope.SearchTerm?.Trim(), StringComparison.Ordinal)
                && string.Equals(found.PrincipalCode, scope.PrincipalCode, StringComparison.Ordinal))
            {
                scope = scope with { SearchMatches = found };
            }
            scope = await WithSearchMatchesAsync(context, scope, cancellationToken);
            found = scope.SearchMatches ?? found;
            resolved[index] = scope;
        }

        if (await TryCountInboxScopesAsync(context, resolved, cancellationToken) is { } singleScanCounts)
        {
            return singleScanCounts;
        }

        IQueryable<int>? union = null;
        for (var index = 0; index < resolved.Length; index++)
        {
            var scopeIndex = index;
            var rows = BuildMatches(context, resolved[index]).Select(_ => scopeIndex);
            union = union is null ? rows : union.Concat(rows);
        }

        var grouped = await union!
            .GroupBy(index => index)
            .Select(group => new { Index = group.Key, Count = group.Count() })
            .ToDictionaryAsync(item => item.Index, item => item.Count, cancellationToken);
        return Enumerable.Range(0, resolved.Length)
            .Select(index => grouped.GetValueOrDefault(index))
            .ToArray();
    }

    public async Task<RetainedMailSearchMatches> FindSearchMatchesAsync(
        string searchTerm,
        string? principalCode,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(searchTerm);
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        return await FindSearchMatchesAsync(context, searchTerm.Trim(), principalCode, cancellationToken);
    }

    /// <summary>
    /// The match reads each table once, whatever the statistics say: left to
    /// itself the optimizer scans all the search text once per message when
    /// they describe small tables, so the joins are hash joins by hint. When
    /// narrowed to a Principal, the Principal's messages are resolved first
    /// and only their search documents and attachments are sought. The enum
    /// values are <see cref="MailSearchMatchKind"/>'s.
    /// </summary>
    private static async Task<RetainedMailSearchMatches> FindSearchMatchesAsync(
        PegasusDbContext context,
        string searchTerm,
        string? principalCode,
        CancellationToken cancellationToken)
    {
        var pattern = ContainsPattern(searchTerm);
        if (principalCode is not null)
        {
            var principalMessages = await FindPrincipalMessagesAsync(
                context, principalCode, cancellationToken);
            if (principalMessages.Count == 0)
            {
                return new(searchTerm, [], principalCode);
            }

            var principalHits = await FindPrincipalSearchHitsAsync(
                context, principalMessages, pattern, cancellationToken);
            return new(searchTerm, principalHits, principalCode);
        }

        var body = (int)MailSearchMatchKind.MessageBody;
        var fileName = (int)MailSearchMatchKind.AttachmentFileName;
        var content = (int)MailSearchMatchKind.AttachmentContent;
        var sent = ToCode(MailFolderScope.Sent);
        var hits = await context.Database.SqlQuery<RetainedMailSearchHit>($"""
            SELECT [m].[Id] AS [MessageId],
                CASE WHEN [d].[AttachmentFileName] IS NULL THEN {body} ELSE {content} END AS [Kind],
                [d].[AttachmentFileName] AS [AttachmentFileName],
                [d].[AttachmentOrdinal] AS [AttachmentOrdinal]
            FROM [dbo].[IntakeSearchDocuments] AS [d]
            INNER HASH JOIN [dbo].[IntakeReceipts] AS [r]
                ON [r].[Id] = [d].[IntakeReceiptId] AND [r].[SourceChannel] = N'mailbox'
            INNER HASH JOIN [dbo].[RetainedMailboxMessages] AS [m]
                ON [m].[ExternalReceiptToken] = [r].[ExternalReceiptToken]
            WHERE [d].[Text] LIKE {pattern} ESCAPE N'\'
            UNION ALL
            SELECT [a].[RetainedMailboxMessageId], {fileName}, [a].[FileName], [a].[Ordinal]
            FROM [dbo].[RetainedMailboxAttachments] AS [a]
            WHERE [a].[FileName] LIKE {pattern} ESCAPE N'\'
            UNION ALL
            SELECT [s].[Id], CAST(NULL AS int), CAST(NULL AS nvarchar(260)), CAST(NULL AS int)
            FROM [dbo].[RetainedMailboxMessages] AS [s]
            WHERE [s].[FolderScope] = {sent}
                AND ([s].[Subject] LIKE {pattern} ESCAPE N'\'
                    OR [s].[SenderAddress] LIKE {pattern} ESCAPE N'\'
                    OR [s].[BodyPlainText] LIKE {pattern} ESCAPE N'\')
            """).ToListAsync(cancellationToken);
        return new(searchTerm, hits, null);
    }

    private static Task<List<PrincipalMessageRow>> FindPrincipalMessagesAsync(
        PegasusDbContext context,
        string principalCode,
        CancellationToken cancellationToken)
    {
        var sent = ToCode(MailFolderScope.Sent);
        // OPTION (HASH JOIN) prevents stale-statistics nested-loop Cartesian scans of Cases
        // (measured 27.7 s / 28.8M reads for AX and 20.8 s / 22.2M reads for QDOS).
        var sql = $"""
            SELECT [r].[Id] AS [ReceiptId],
                [m].[Id] AS [MessageId],
                CASE WHEN [m].[FolderScope] = {{1}} THEN CAST(1 AS bit) ELSE CAST(0 AS bit) END AS [IsSent]
            FROM ({PrincipalReceiptIdsSql("{0}", hashJoins: false)}) AS [pr]
            INNER JOIN [dbo].[IntakeReceipts] AS [r]
                ON [r].[Id] = [pr].[IntakeReceiptId] AND [r].[SourceChannel] = N'mailbox'
            INNER JOIN [dbo].[RetainedMailboxMessages] AS [m]
                ON [m].[ExternalReceiptToken] = [r].[ExternalReceiptToken]
            OPTION (HASH JOIN)
            """;
        return context.Database
            .SqlQuery<PrincipalMessageRow>(FormattableStringFactory.Create(sql, principalCode, sent))
            .ToListAsync(cancellationToken);
    }

    private static async Task<List<RetainedMailSearchHit>> FindPrincipalSearchHitsAsync(
        PegasusDbContext context,
        List<PrincipalMessageRow> principalMessages,
        string pattern,
        CancellationToken cancellationToken)
    {
        var messagesJson = JsonSerializer.Serialize(principalMessages);
        var body = (int)MailSearchMatchKind.MessageBody;
        var fileName = (int)MailSearchMatchKind.AttachmentFileName;
        var content = (int)MailSearchMatchKind.AttachmentContent;
        // Document FORCESEEK prevents the measured full search scan (14.7k-22.1k reads including attachments).
        // Attachment FORCESEEK prevents the attachment scan included in that same measured search.
        var hits = await context.Database.SqlQuery<RetainedMailSearchHit>($"""
            SELECT [p].[MessageId] AS [MessageId],
                CASE WHEN [d].[AttachmentFileName] IS NULL THEN {body} ELSE {content} END AS [Kind],
                [d].[AttachmentFileName] AS [AttachmentFileName],
                [d].[AttachmentOrdinal] AS [AttachmentOrdinal]
            FROM OPENJSON({messagesJson}) WITH (
                [ReceiptId] uniqueidentifier '$.ReceiptId',
                [MessageId] uniqueidentifier '$.MessageId') AS [p]
            INNER LOOP JOIN [dbo].[IntakeSearchDocuments] AS [d] WITH (FORCESEEK)
                ON [d].[IntakeReceiptId] = [p].[ReceiptId]
            WHERE [d].[Text] LIKE {pattern} ESCAPE N'\'
            UNION ALL
            SELECT [p].[MessageId], {fileName}, [a].[FileName], [a].[Ordinal]
            FROM OPENJSON({messagesJson}) WITH (
                [ReceiptId] uniqueidentifier '$.ReceiptId',
                [MessageId] uniqueidentifier '$.MessageId') AS [p]
            INNER LOOP JOIN [dbo].[RetainedMailboxAttachments] AS [a] WITH (FORCESEEK)
                ON [a].[RetainedMailboxMessageId] = [p].[MessageId]
            WHERE [a].[FileName] LIKE {pattern} ESCAPE N'\'
            """).ToListAsync(cancellationToken);

        var sentIds = principalMessages
            .Where(row => row.IsSent)
            .Select(row => row.MessageId)
            .Distinct()
            .ToArray();
        if (sentIds.Length > 0)
        {
            var sentJson = JsonSerializer.Serialize(sentIds);
            var sent = ToCode(MailFolderScope.Sent);
            // FORCESEEK prevents the measured unfiltered scan of 13 MB of Sent bodies.
            var sentHits = await context.Database.SqlQuery<RetainedMailSearchHit>($"""
                SELECT [s].[Id] AS [MessageId],
                    CAST(NULL AS int) AS [Kind],
                    CAST(NULL AS nvarchar(260)) AS [AttachmentFileName],
                    CAST(NULL AS int) AS [AttachmentOrdinal]
                FROM OPENJSON({sentJson}) WITH ([Id] uniqueidentifier '$') AS [p]
                INNER LOOP JOIN [dbo].[RetainedMailboxMessages] AS [s] WITH (FORCESEEK)
                    ON [s].[Id] = [p].[Id]
                WHERE [s].[FolderScope] = {sent}
                    AND ([s].[Subject] LIKE {pattern} ESCAPE N'\'
                        OR [s].[SenderAddress] LIKE {pattern} ESCAPE N'\'
                        OR [s].[BodyPlainText] LIKE {pattern} ESCAPE N'\')
                """).ToListAsync(cancellationToken);
            hits.AddRange(sentHits);
        }

        return hits;
    }

    /// <summary>
    /// Counts the uniform Inbox scope rail (All, No Case Found, Dismissed) in
    /// one scan of <c>RetainedMailboxMessages</c> when every scope shares the
    /// same folder, mailbox, Principal and search matches.
    /// </summary>
    private static async Task<int[]?> TryCountInboxScopesAsync(
        PegasusDbContext context,
        MailWorkspaceScope[] scopes,
        CancellationToken cancellationToken)
    {
        var first = scopes[0];
        var anyNoCaseFound = false;
        foreach (var scope in scopes)
        {
            if (scope.Folder != first.Folder
                || scope.MailboxId != first.MailboxId
                || !string.Equals(scope.PrincipalCode, first.PrincipalCode, StringComparison.Ordinal)
                || !ReferenceEquals(scope.SearchMatches, first.SearchMatches)
                || scope.UnreadOnly
                || (scope.NoCaseFound && scope.DismissedOnly))
            {
                return null;
            }
            anyNoCaseFound |= scope.NoCaseFound;
        }

        var parameters = new List<object>();
        string AddParameter(object value)
        {
            var placeholder = FormattableString.Invariant($"{{{parameters.Count}}}");
            parameters.Add(value);
            return placeholder;
        }

        var principalCode = first.PrincipalCode is { } code
            && !string.Equals(first.SearchMatches?.PrincipalCode, code, StringComparison.Ordinal)
            ? code
            : null;
        var sql = new StringBuilder();
        sql.Append("SELECT\n")
            .Append("    ISNULL(SUM(CASE WHEN [m].[DismissedAtUtc] IS NULL THEN 1 ELSE 0 END), 0) AS [AllCount],\n")
            .Append(anyNoCaseFound
                ? "    ISNULL(SUM(CASE WHEN [m].[DismissedAtUtc] IS NULL AND [ncf].[ExternalReceiptToken] IS NOT NULL THEN 1 ELSE 0 END), 0) AS [NoCaseFoundCount],\n"
                : "    0 AS [NoCaseFoundCount],\n")
            .Append("    ISNULL(SUM(CASE WHEN [m].[DismissedAtUtc] IS NOT NULL THEN 1 ELSE 0 END), 0) AS [DismissedCount]\n");

        if (first.SearchMatches is { } searchMatches)
        {
            var ids = SearchMatchIds(searchMatches, first.Folder);
            if (ids.Length == 0)
            {
                return new int[scopes.Length];
            }

            var idsParam = AddParameter(JsonSerializer.Serialize(ids));
            sql.Append("FROM OPENJSON(").Append(idsParam).Append(") WITH ([Id] uniqueidentifier '$') AS [f]\n")
                .Append("INNER JOIN [dbo].[RetainedMailboxMessages] AS [m] ON [m].[Id] = [f].[Id]");
            if (principalCode is not null)
            {
                var principalParam = AddParameter(principalCode);
                sql.Append("\nINNER JOIN (\n    SELECT [r].[ExternalReceiptToken]\n    FROM (")
                    .Append(PrincipalReceiptIdsSql(principalParam, hashJoins: false))
                    .Append(") AS [pr]\n    INNER JOIN [dbo].[IntakeReceipts] AS [r]\n        ON [r].[Id] = [pr].[IntakeReceiptId] AND [r].[SourceChannel] = N'mailbox'\n) AS [pt] ON [pt].[ExternalReceiptToken] = [m].[ExternalReceiptToken]");
            }
        }
        else if (principalCode is not null)
        {
            var principalParam = AddParameter(principalCode);
            sql.Append("FROM (")
                .Append(PrincipalReceiptIdsSql(principalParam, hashJoins: false))
                .Append(") AS [pr]\nINNER JOIN [dbo].[IntakeReceipts] AS [r]\n    ON [r].[Id] = [pr].[IntakeReceiptId] AND [r].[SourceChannel] = N'mailbox'\nINNER JOIN [dbo].[RetainedMailboxMessages] AS [m]\n    ON [m].[ExternalReceiptToken] = [r].[ExternalReceiptToken]");
        }
        else
        {
            sql.Append("FROM [dbo].[RetainedMailboxMessages] AS [m]");
        }

        if (anyNoCaseFound)
        {
            var prePegasusParam = AddParameter(MailCategories.Code(MailCategory.PrePegasusCase));
            sql.Append("\nLEFT OUTER JOIN (")
                .Append(NoCaseFoundReceiptTokensSql(prePegasusParam, hashJoins: false))
                .Append(") AS [ncf] ON [ncf].[ExternalReceiptToken] = [m].[ExternalReceiptToken]");
        }

        var folderParam = AddParameter(ToCode(first.Folder));
        sql.Append("\nWHERE [m].[FolderScope] = ").Append(folderParam);
        if (first.MailboxId is { } mailboxId)
        {
            var mailboxParam = AddParameter(mailboxId);
            sql.Append("\n    AND [m].[MailboxId] = ").Append(mailboxParam);
        }
        if (first.SearchMatches is not null || principalCode is not null || anyNoCaseFound)
        {
            // OPTION (HASH JOIN) prevents stale-statistics nested-loop anti-joins on No Case Found
            // (measured 2.2-3.1 s / 457k reads) and Principal attribution.
            sql.Append("\nOPTION (HASH JOIN)");
        }

        // ToListAsync sends the statement verbatim without wrapping OPTION (HASH JOIN) in a derived table.
        var row = (await context.Database
            .SqlQuery<InboxScopeCountsRow>(FormattableStringFactory.Create(sql.ToString(), parameters.ToArray()))
            .ToListAsync(cancellationToken))[0];
        var counts = new int[scopes.Length];
        for (var index = 0; index < scopes.Length; index++)
        {
            var scope = scopes[index];
            counts[index] = scope.DismissedOnly
                ? row.DismissedCount
                : scope.NoCaseFound
                    ? row.NoCaseFoundCount
                    : row.AllCount;
        }

        return counts;
    }

    /// <summary>The scope with its search matched, read here unless the caller already holds it.</summary>
    private static async Task<MailWorkspaceScope> WithSearchMatchesAsync(
        PegasusDbContext context,
        MailWorkspaceScope scope,
        CancellationToken cancellationToken) =>
        scope.SearchTerm is { } searchTerm && scope.SearchMatches is null
            ? scope with
            {
                SearchMatches = await FindSearchMatchesAsync(
                    context, searchTerm.Trim(), scope.PrincipalCode, cancellationToken)
            }
            : scope;

    /// <summary>The LIKE pattern of a plain substring, under the escape character the statement names.</summary>
    private static string ContainsPattern(string term) => "%" + term
        .Replace("\\", "\\\\", StringComparison.Ordinal)
        .Replace("%", "\\%", StringComparison.Ordinal)
        .Replace("_", "\\_", StringComparison.Ordinal)
        .Replace("[", "\\[", StringComparison.Ordinal) + "%";

    public async Task<RetainedMailPage> ListAsync(
        MailWorkspaceScope scope,
        int page,
        int pageSize,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(scope);
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        scope = await WithSearchMatchesAsync(context, scope, cancellationToken);
        if (scope.SearchMatches is { } found && SearchMatchIds(found, scope.Folder).Length == 0)
        {
            return new(
                [],
                page,
                pageSize,
                0,
                await HasUnretainedHistoryAsync(context, scope, cancellationToken));
        }

        var matches = BuildMatches(context, scope);

        // Counted and paged in SQL. Reading every row to take twenty-five of them
        // makes the list slower the more mail is retained, which is the one thing a
        // mailbox is guaranteed to accumulate.
        var totalCount = await matches.CountAsync(cancellationToken);
        var ordered = scope.OldestFirst
            ? matches.OrderBy(item => item.ReceivedAtUtc).ThenBy(item => item.Id)
            : matches.OrderByDescending(item => item.ReceivedAtUtc).ThenByDescending(item => item.Id);
        var rows = await ordered
            .Skip((page - 1) * pageSize)
            .Take(pageSize)
            .Select(SummaryProjection)
            .ToListAsync(cancellationToken);

        rows = AddSearchMatches(rows, scope.SearchMatches);

        var summaries = await MapSummariesAsync(context, rows, cancellationToken);
        return new(
            summaries,
            page,
            pageSize,
            totalCount,
            // A page with rows proves the scope holds retained mail.
            summaries.Count == 0 && await HasUnretainedHistoryAsync(context, scope, cancellationToken));
    }

    public async Task<RetainedMailCursorPage> ListByCursorAsync(
        MailWorkspaceScope scope,
        DateTimeOffset? beforeReceivedAtUtc,
        Guid? beforeId,
        int limit,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(scope);
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        scope = await WithSearchMatchesAsync(context, scope, cancellationToken);
        if (scope.SearchMatches is { } found && SearchMatchIds(found, scope.Folder).Length == 0)
        {
            return new(
                [],
                false,
                await HasUnretainedHistoryAsync(context, scope, cancellationToken));
        }

        var matches = BuildMatches(context, scope);
        if (beforeReceivedAtUtc is not null)
        {
            var received = beforeReceivedAtUtc.Value;
            var id = beforeId!.Value;
            matches = matches.Where(item => item.ReceivedAtUtc < received
                || (item.ReceivedAtUtc == received && item.Id.CompareTo(id) < 0));
        }
        var rows = await matches
            .OrderByDescending(item => item.ReceivedAtUtc)
            .ThenByDescending(item => item.Id)
            .Take(limit + 1)
            .Select(SummaryProjection)
            .ToListAsync(cancellationToken);
        var hasMore = rows.Count > limit;
        var pageHadRows = rows.Count > 0;
        if (hasMore) rows.RemoveAt(rows.Count - 1);
        rows = AddSearchMatches(rows, scope.SearchMatches);
        return new(
            await MapSummariesAsync(context, rows, cancellationToken),
            hasMore,
            !pageHadRows && await HasUnretainedHistoryAsync(context, scope, cancellationToken));
    }

    public async Task<RetainedMailDetail?> GetAsync(
        Guid id,
        CancellationToken cancellationToken,
        string? searchTerm = null,
        bool withConversation = false)
    {
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        var entity = await context.RetainedMailboxMessages
            .AsNoTracking()
            .Include(item => item.Attachments)
            .SingleOrDefaultAsync(item => item.Id == id, cancellationToken);
        if (entity is null)
        {
            return null;
        }

        // Retained scope only: a matching conversation identity never reaches for a
        // message this application has not already retained. The scope is the
        // mailbox, not the folder: the mailbox's Sent messages of the
        // conversation are in the thread beside the mail they answer.
        List<RetainedMailboxMessageEntity>? members = null;
        List<RetainedMailThreadEntry> thread;
        if (entity.ConversationIdentity is null)
        {
            thread = [];
        }
        else if (withConversation)
        {
            // The conversation reads the members whole, attachments included,
            // and the thread is taken from them rather than read again.
            members = await context.RetainedMailboxMessages
                .AsNoTracking()
                .Include(item => item.Attachments)
                .Where(item => item.MailboxId == entity.MailboxId
                    && item.ConversationIdentity == entity.ConversationIdentity)
                .OrderBy(item => item.ReceivedAtUtc)
                .ThenBy(item => item.Id)
                .ToListAsync(cancellationToken);
            thread = [.. members.Select(item => new RetainedMailThreadEntry(
                item.Id,
                item.SenderDisplayName,
                item.SenderAddress,
                item.Subject,
                item.ReceivedAtUtc,
                ParseFolderScope(item.FolderScope)))];
        }
        else
        {
            thread = [.. (await context.RetainedMailboxMessages
                .AsNoTracking()
                .Where(item => item.MailboxId == entity.MailboxId
                    && item.ConversationIdentity == entity.ConversationIdentity)
                .OrderBy(item => item.ReceivedAtUtc)
                .ThenBy(item => item.Id)
                .Select(item => new
                {
                    item.Id,
                    item.SenderDisplayName,
                    item.SenderAddress,
                    item.Subject,
                    item.ReceivedAtUtc,
                    item.FolderScope
                })
                .ToListAsync(cancellationToken))
                .Select(item => new RetainedMailThreadEntry(
                    item.Id,
                    item.SenderDisplayName,
                    item.SenderAddress,
                    item.Subject,
                    item.ReceivedAtUtc,
                    ParseFolderScope(item.FolderScope)))];
        }

        // The receipt's classification decision is read here once, for the
        // message's classification and for its classification dossier.
        var receipt = await context.IntakeReceipts
            .AsNoTracking()
            .Where(item => item.SourceChannel == "mailbox"
                && item.ExternalReceiptToken == entity.ExternalReceiptToken)
            .Select(item => new
            {
                item.Id,
                IntakeDecision = item.Decision,
                Decision = item.MailClassificationDecision,
                Route = item.MailRouteDecision!.Disposition,
                EffectiveSenderAddress = item.MailRouteDecision!.EffectiveSenderAddress,
                RoutePrincipalCode = item.MailRouteDecision!.PrincipalCode,
                DraftRegistration = item.InstructionDraft == null
                    ? null
                    : item.InstructionDraft.VehicleRegistration,
                BodySearchText = item.SearchDocuments
                    .Where(document => document.AttachmentFileName == null)
                    .Select(document => document.Text)
                    .SingleOrDefault()
            })
            .SingleOrDefaultAsync(cancellationToken);
        var summaryRows = new List<SummaryRow>
        {
            new(
                entity.Id,
                entity.MailboxId ?? UploadedCorrespondence.MailboxId,
                entity.MailboxAddress,
                entity.SenderAddress,
                entity.SenderDisplayName,
                entity.Subject,
                entity.BodyExcerpt,
                entity.ReceivedAtUtc,
                entity.IsRead,
                entity.Attachments.Count,
                entity.ExternalReceiptToken,
                searchTerm is not null
                    && receipt?.BodySearchText?.Contains(
                        searchTerm,
                        StringComparison.OrdinalIgnoreCase) == true,
                entity.BodyPlainText,
                null,
                entity.DismissedAtUtc)
        };
        if (searchTerm is not null)
        {
            summaryRows = await AddSearchMatchesAsync(
                context,
                summaryRows,
                searchTerm,
                cancellationToken);
        }
        // The summary is built from the receipt read above, not a second read of it.
        var summary = (await MapSummariesAsync(
            context,
            summaryRows,
            cancellationToken,
            receipt is null
                ? []
                : [new ReceiptFacts(
                    receipt.Id,
                    entity.ExternalReceiptToken,
                    receipt.IntakeDecision,
                    receipt.Decision,
                    receipt.EffectiveSenderAddress,
                    receipt.BodySearchText is { } bodyText
                        ? bodyText[..Math.Min(bodyText.Length, BodyHeadLength)]
                        : null,
                    receipt.RoutePrincipalCode,
                    receipt.DraftRegistration)]))[0];

        // A staff forward is de-cluttered on read so existing (write-once) rows
        // are corrected too: the effective sender differs from the transport
        // sender exactly when the route unwrapped a Collision Engineers forward.
        var isStaffForward = summary.EffectiveSenderAddress is { } effectiveSender
            && !string.Equals(effectiveSender, entity.SenderAddress, StringComparison.OrdinalIgnoreCase);
        var body = receipt?.BodySearchText
            ?? StaffForwardBodyCleaner.Clean(entity.BodyPlainText ?? string.Empty, isStaffForward);

        // One read of attachment search documents and one of attachment
        // assets serve the opened message and, when the conversation is asked
        // for, every other member too. The opened message's receipt is the one
        // read above, so a conversation of one message sends nothing more.
        var openedReceipt = receipt is null
            ? null
            : new ConversationReceipt(
                receipt.Id,
                MailboxChannel,
                entity.ExternalReceiptToken,
                receipt.EffectiveSenderAddress,
                receipt.BodySearchText);
        var conversationMembers = withConversation ? members ?? [entity] : [];
        var conversationReceipts = await MemberReceiptsAsync(
            context,
            conversationMembers,
            entity.Id,
            openedReceipt,
            cancellationToken);
        Guid[] receiptIds = withConversation
            ? [.. conversationReceipts.Select(item => item.Id)]
            : receipt is null ? [] : [receipt.Id];
        var attachmentDocuments = receiptIds.Length == 0
            ? []
            : await context.Set<IntakeSearchDocumentEntity>().AsNoTracking()
                .Where(item => receiptIds.Contains(item.IntakeReceiptId)
                    && item.AttachmentOrdinal != null)
                .Select(item => new AttachmentDocumentRow(
                    item.IntakeReceiptId,
                    item.AttachmentOrdinal!.Value,
                    item.SourceLabel,
                    item.AttachmentFileName != null && item.Text != null))
                .ToListAsync(cancellationToken);
        var attachmentAssets = receiptIds.Length == 0
            ? []
            : await context.Set<IntakeAssetEntity>().AsNoTracking()
                .Where(item => receiptIds.Contains(item.IntakeReceiptId)
                    && item.Kind == "attachment")
                .Select(item => new AttachmentAssetRow(
                    item.IntakeReceiptId,
                    item.Id,
                    item.SourceLabel,
                    item.CustodyStatus == ConfirmedCustody
                        && item.BoxFileId != null
                        && item.BoxVersionId != null
                        && item.BoxParentFolderId != null))
                .ToListAsync(cancellationToken);
        var documentsByReceipt = attachmentDocuments.ToLookup(item => item.IntakeReceiptId);
        var assetsByReceipt = attachmentAssets.ToLookup(item => item.IntakeReceiptId);

        return new(
            summary,
            Deserialize(entity.ToAddressesJson),
            Deserialize(entity.CcAddressesJson),
            entity.ReplyToAddressesJson is null
                ? null
                : Deserialize(entity.ReplyToAddressesJson),
            body,
            receipt is null
                ? RetainedAttachments(entity.Attachments, [], [])
                : RetainedAttachments(
                    entity.Attachments,
                    [.. documentsByReceipt[receipt.Id]],
                    [.. assetsByReceipt[receipt.Id]]),
            thread,
            ParseFolderScope(entity.FolderScope),
            receipt?.Decision?.Outcome is { } classification
                ? ParseClassificationOutcome(classification)
                : null,
            receipt?.Route is { } route ? ParseRouteDisposition(route) : null,
            entity.ImmutableMessageId,
            entity.InternetMessageIdentity,
            entity.ConversationIdentity,
            await ClassificationDossierAsync(
                context,
                receipt?.Decision,
                cancellationToken),
            StaffForwardBodyCleaner.FreshBody(body, isStaffForward),
            withConversation
                ? Conversation(conversationMembers, conversationReceipts, documentsByReceipt, assetsByReceipt)
                : null);
    }

    // A polled message's receipt is on the mailbox channel; an uploaded
    // email's is on the manual-upload channel its upload was received on.
    private const string MailboxChannel = "mailbox";

    private static string ChannelOf(RetainedMailboxMessageEntity member) => ChannelOf(member.FolderScope);

    private static string ChannelOf(string folderScope) =>
        string.Equals(folderScope, ToCode(MailFolderScope.Upload), StringComparison.Ordinal)
            ? EfIntakeReceiptStore.ToCode(IntakeSourceChannel.ManualUpload)
            : MailboxChannel;

    /// <summary>
    /// The receipts of a conversation's members: the opened message's, which
    /// the caller already holds, and one read for every other member's. No
    /// statement when the opened message is the only member.
    /// </summary>
    private static async Task<List<ConversationReceipt>> MemberReceiptsAsync(
        PegasusDbContext context,
        List<RetainedMailboxMessageEntity> members,
        Guid openedId,
        ConversationReceipt? openedReceipt,
        CancellationToken cancellationToken)
    {
        List<ConversationReceipt> receipts = openedReceipt is null ? [] : [openedReceipt];
        // The opened message is read again only where its receipt was not found
        // on the mailbox channel (an uploaded email's is on another).
        var unread = members
            .Where(member => member.Id != openedId || openedReceipt is null)
            .ToList();
        if (unread.Count == 0)
        {
            return receipts;
        }

        var uploadChannel = EfIntakeReceiptStore.ToCode(IntakeSourceChannel.ManualUpload);
        var mailboxTokens = unread
            .Where(member => ChannelOf(member) == MailboxChannel)
            .Select(member => member.ExternalReceiptToken)
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        var uploadTokens = unread
            .Where(member => ChannelOf(member) == uploadChannel)
            .Select(member => member.ExternalReceiptToken)
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        receipts.AddRange(await context.IntakeReceipts
            .AsNoTracking()
            .Where(item => (item.SourceChannel == MailboxChannel && mailboxTokens.Contains(item.ExternalReceiptToken))
                || (item.SourceChannel == uploadChannel && uploadTokens.Contains(item.ExternalReceiptToken)))
            .Select(item => new ConversationReceipt(
                item.Id,
                item.SourceChannel,
                item.ExternalReceiptToken,
                item.MailRouteDecision == null ? null : item.MailRouteDecision.EffectiveSenderAddress,
                item.SearchDocuments
                    .Where(document => document.AttachmentFileName == null)
                    .Select(document => document.Text)
                    .SingleOrDefault()))
            .ToListAsync(cancellationToken));
        return receipts;
    }

    /// <summary>
    /// The conversation the e-mail dialogue stacks, from its kept members in
    /// this mailbox (any folder) and what was read of their receipts.
    /// </summary>
    private static IReadOnlyList<RetainedMailConversationMessage> Conversation(
        List<RetainedMailboxMessageEntity> members,
        List<ConversationReceipt> receipts,
        ILookup<Guid, AttachmentDocumentRow> documentsByReceipt,
        ILookup<Guid, AttachmentAssetRow> assetsByReceipt)
    {
        var receiptsByToken = receipts
            .GroupBy(item => (item.SourceChannel, item.ExternalReceiptToken))
            .ToDictionary(group => group.Key, group => group.First());
        var kept = new List<KeptConversationMessage>(members.Count);
        foreach (var member in members)
        {
            var memberReceipt = receiptsByToken.GetValueOrDefault((ChannelOf(member), member.ExternalReceiptToken));
            // The same unwrap the opened message's body gets.
            var isStaffForward = memberReceipt?.EffectiveSenderAddress is { } effectiveSender
                && !string.Equals(effectiveSender, member.SenderAddress, StringComparison.OrdinalIgnoreCase);
            var body = memberReceipt?.BodySearchText
                ?? StaffForwardBodyCleaner.Clean(member.BodyPlainText ?? string.Empty, isStaffForward);
            kept.Add(new KeptConversationMessage(
                member.Id,
                ParseFolderScope(member.FolderScope) == MailFolderScope.Sent
                    ? RetainedMailDirection.Sent
                    : RetainedMailDirection.Received,
                member.SenderDisplayName,
                member.SenderAddress,
                memberReceipt?.EffectiveSenderAddress,
                Deserialize(member.ToAddressesJson),
                Deserialize(member.CcAddressesJson),
                member.ReceivedAtUtc,
                body,
                memberReceipt is null
                    ? RetainedAttachments(member.Attachments, [], [])
                    : RetainedAttachments(
                        member.Attachments,
                        [.. documentsByReceipt[memberReceipt.Id]],
                        [.. assetsByReceipt[memberReceipt.Id]]),
                memberReceipt?.Id,
                member.HasHtmlBody,
                member.SourceSha256));
        }

        return RetainedMailConversationPolicy.Build(kept);
    }

    /// <summary>
    /// A retained message's attachments in order, each with whether its text
    /// was read and the receipt's asset it is, from that receipt's attachment
    /// search documents and attachment assets. The opened message and every
    /// member of its conversation are mapped here.
    /// </summary>
    private static RetainedMailAttachment[] RetainedAttachments(
        IEnumerable<RetainedMailboxAttachmentEntity> attachments,
        List<AttachmentDocumentRow> documents,
        List<AttachmentAssetRow> assets)
    {
        var searchableOrdinals = documents.Where(item => item.IsSearchable)
            .Select(item => item.Ordinal)
            .ToHashSet();
        var sourceLabelsByOrdinal = documents
            .GroupBy(item => item.Ordinal)
            .ToDictionary(
                group => group.Key,
                group => group.Select(item => item.SourceLabel).Distinct(StringComparer.Ordinal).ToArray());
        var assetsBySourceLabel = assets
            .GroupBy(item => item.SourceLabel, StringComparer.Ordinal)
            .ToDictionary(
                group => group.Key,
                group => group.DistinctBy(item => item.Id).ToArray(),
                StringComparer.Ordinal);
        return attachments
            .OrderBy(item => item.Ordinal)
            .Select(item =>
            {
                var asset = AttachmentAsset(item.Ordinal, sourceLabelsByOrdinal, assetsBySourceLabel);
                return new RetainedMailAttachment(
                    item.FileName,
                    item.MediaType,
                    item.ContentLength,
                    searchableOrdinals.Contains(item.Ordinal),
                    asset?.Id,
                    asset?.IsHeldInBox ?? false);
            })
            .ToArray();
    }

    /// <summary>
    /// The Inbox preview pane's read. A summary the caller already holds from the
    /// list is kept as it is, search matches included; without one the message's
    /// own summary is read. Neither reads the thread or the staff names.
    /// </summary>
    public async Task<RetainedMailPreview?> GetPreviewAsync(
        Guid id,
        RetainedMailSummary? summary,
        CancellationToken cancellationToken)
    {
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        string folderScope;
        IReadOnlyList<RetainedMailAttachment> attachments;
        if (summary is null)
        {
            var entity = await context.RetainedMailboxMessages
                .AsNoTracking()
                .Include(item => item.Attachments)
                .SingleOrDefaultAsync(item => item.Id == id, cancellationToken);
            if (entity is null)
            {
                return null;
            }

            summary = (await MapSummariesAsync(
                context,
                [
                    new SummaryRow(
                        entity.Id,
                        entity.MailboxId ?? UploadedCorrespondence.MailboxId,
                        entity.MailboxAddress,
                        entity.SenderAddress,
                        entity.SenderDisplayName,
                        entity.Subject,
                        entity.BodyExcerpt,
                        entity.ReceivedAtUtc,
                        entity.IsRead,
                        entity.Attachments.Count,
                        entity.ExternalReceiptToken,
                        false,
                        entity.BodyPlainText,
                        null,
                        entity.DismissedAtUtc)
                ],
                cancellationToken))[0];
            folderScope = entity.FolderScope;
            attachments = entity.Attachments
                .OrderBy(item => item.Ordinal)
                .Select(item => PreviewAttachment(item.FileName, item.MediaType, item.ContentLength))
                .ToArray();
        }
        else
        {
            // The summary the list read already holds the body-derived fields
            // and the classification, so only the folder scope and the
            // attachment rows are read.
            var held = await context.RetainedMailboxMessages
                .AsNoTracking()
                .Where(item => item.Id == id)
                .Select(item => new
                {
                    item.FolderScope,
                    Attachments = item.Attachments
                        .OrderBy(attachment => attachment.Ordinal)
                        .Select(attachment => new
                        {
                            attachment.FileName,
                            attachment.MediaType,
                            attachment.ContentLength
                        })
                        .ToList()
                })
                .SingleOrDefaultAsync(cancellationToken);
            if (held is null)
            {
                return null;
            }

            folderScope = held.FolderScope;
            attachments = held.Attachments
                .Select(item => PreviewAttachment(item.FileName, item.MediaType, item.ContentLength))
                .ToArray();
        }

        return new(summary, attachments, summary.Classification, ParseFolderScope(folderScope));
    }

    private static RetainedMailAttachment PreviewAttachment(string fileName, string mediaType, long contentLength) =>
        new(fileName, mediaType, contentLength, false, null);

    public async Task<RetainedMailDetail?> GetByOriginReceiptAsync(
        Guid originReceiptId,
        CancellationToken cancellationToken) =>
        await FindIdByOriginReceiptAsync(originReceiptId, cancellationToken) is { } retainedId
            ? await GetAsync(retainedId, cancellationToken)
            : null;

    private async Task<Guid?> FindIdByOriginReceiptAsync(
        Guid originReceiptId,
        CancellationToken cancellationToken)
    {
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        var retainedIds = await (
                from receipt in context.IntakeReceipts.AsNoTracking()
                join retained in context.RetainedMailboxMessages.AsNoTracking()
                    on receipt.ExternalReceiptToken equals retained.ExternalReceiptToken
                where receipt.Id == originReceiptId
                    && receipt.SourceChannel == "mailbox"
                    && receipt.ExternalReceiptToken != ""
                select retained.Id)
            .Take(2)
            .ToListAsync(cancellationToken);
        return SingleRetainedId(retainedIds, "The origin receipt");
    }

    public async Task<Guid?> FindIdByExternalReceiptTokenAsync(
        string externalReceiptToken,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrEmpty(externalReceiptToken))
        {
            return null;
        }

        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        var retainedIds = await context.RetainedMailboxMessages
            .AsNoTracking()
            .Where(retained => retained.ExternalReceiptToken == externalReceiptToken)
            .Select(retained => retained.Id)
            .Take(2)
            .ToListAsync(cancellationToken);
        return SingleRetainedId(retainedIds, "The external receipt token");
    }

    private static Guid? SingleRetainedId(List<Guid> retainedIds, string subject) =>
        retainedIds.Count switch
        {
            0 => null,
            1 => retainedIds[0],
            _ => throw new InvalidOperationException(
                $"{subject} matches more than one retained mailbox message.")
        };

    /// <summary>
    /// The message's receipt as the detail and the summaries find it (the
    /// mailbox receipt with the message's token), without loading the message,
    /// its attachments or its summary.
    /// </summary>
    public async Task<Guid?> FindReceiptIdAsync(
        Guid id,
        CancellationToken cancellationToken)
    {
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        return await (
                from retained in context.RetainedMailboxMessages.AsNoTracking()
                join receipt in context.IntakeReceipts.AsNoTracking()
                    on retained.ExternalReceiptToken equals receipt.ExternalReceiptToken
                where retained.Id == id && receipt.SourceChannel == "mailbox"
                select (Guid?)receipt.Id)
            .SingleOrDefaultAsync(cancellationToken);
    }

    /// <summary>
    /// What is known of a kept message's original, without loading its body:
    /// the row, then its receipt on the channel the conversation reads it on.
    /// </summary>
    public async Task<RetainedMailOriginal?> GetOriginalAsync(
        Guid id,
        CancellationToken cancellationToken)
    {
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        var row = await context.RetainedMailboxMessages
            .AsNoTracking()
            .Where(item => item.Id == id)
            .Select(item => new
            {
                item.ExternalReceiptToken,
                item.FolderScope,
                item.SourceSha256,
                item.SenderAddress,
                item.HasHtmlBody
            })
            .SingleOrDefaultAsync(cancellationToken);
        if (row is null)
        {
            return null;
        }

        var channel = ChannelOf(row.FolderScope);
        var receipt = await context.IntakeReceipts
            .AsNoTracking()
            .Where(item => item.SourceChannel == channel
                && item.ExternalReceiptToken == row.ExternalReceiptToken)
            .Select(item => new
            {
                item.Id,
                EffectiveSenderAddress = item.MailRouteDecision == null
                    ? null
                    : item.MailRouteDecision.EffectiveSenderAddress
            })
            .SingleOrDefaultAsync(cancellationToken);
        var isStaffForward = receipt?.EffectiveSenderAddress is { } effectiveSender
            && !string.IsNullOrWhiteSpace(effectiveSender)
            && !string.Equals(effectiveSender, row.SenderAddress, StringComparison.OrdinalIgnoreCase);
        return new RetainedMailOriginal(
            receipt?.Id,
            string.IsNullOrWhiteSpace(row.SourceSha256) ? null : row.SourceSha256.Trim(),
            ParseFolderScope(row.FolderScope),
            isStaffForward,
            row.HasHtmlBody);
    }

    public async Task<IReadOnlyList<string>> ListPrincipalsAsync(CancellationToken cancellationToken)
    {
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        return await context.Set<PrincipalEntity>().AsNoTracking()
            .Where(principal => principal.IsActive)
            .OrderBy(principal => principal.Code)
            .Select(principal => principal.Code)
            .ToArrayAsync(cancellationToken);
    }

    public Task<IReadOnlyList<RetainedMailMailbox>> ListMailboxesAsync(
        CancellationToken cancellationToken) =>
        EvictableCacheEntry.GetOrReadAsync(
            cache,
            MailboxListKey,
            MailboxListCeiling,
            MailboxListSlidingWindow,
            ReadMailboxesAsync,
            cancellationToken);

    private async Task<IReadOnlyList<RetainedMailMailbox>> ReadMailboxesAsync(
        CancellationToken cancellationToken)
    {
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        var mailboxes = await context.RetainedMailboxMessages
            .AsNoTracking()
            // Uploaded emails have no mailbox; they are read from their Case.
            .Where(item => item.FolderScope != ToCode(MailFolderScope.Upload))
            .GroupBy(item => new { item.MailboxId, item.MailboxAddress })
            .Select(group => new
            {
                MailboxId = group.Key.MailboxId ?? UploadedCorrespondence.MailboxId,
                group.Key.MailboxAddress
            })
            .ToListAsync(cancellationToken);
        var polled = await context.ApprovedMailboxes
            .AsNoTracking()
            .Where(item => item.AllowIncoming)
            .Select(item => item.Address)
            .ToListAsync(cancellationToken);
        var polledAddresses = polled.ToHashSet(StringComparer.OrdinalIgnoreCase);
        return mailboxes
            .Select(item => new RetainedMailMailbox(
                item.MailboxId,
                item.MailboxAddress,
                polledAddresses.Contains(item.MailboxAddress)))
            .OrderBy(item => item.MailboxAddress, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    public async Task<IReadOnlyList<MailPollHealth>> ListPollHealthAsync(
        CancellationToken cancellationToken)
    {
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        // Only a Receiving mailbox says how current the Inbox is.
        return await context.ApprovedInboxPollStates
            .AsNoTracking()
            .Where(item => context.ApprovedMailboxes.Any(
                mailbox => mailbox.Id == item.ApprovedMailboxId && mailbox.AllowIncoming))
            .Select(item => new MailPollHealth(
                item.ApprovedMailboxId,
                item.LastCompletedAtUtc,
                item.LastFailureCode,
                item.DueAtUtc))
            .ToListAsync(cancellationToken);
    }

    /// <summary>
    /// One attachment's name and extracted text in one statement. Retention
    /// numbers a message's attachments from 0 in list order, so the ordinal is
    /// the attachment's position in <see cref="GetAsync"/>'s list and the key
    /// the search projection writes. Only that attachment's row is read, first
    /// by ordinal as the projection wrote them, its text trimmed and cut in
    /// SQL. SQL's trim removes spaces only; the projection already stores each
    /// attachment's text trimmed (<see cref="IntakeSearchProjection"/>).
    /// </summary>
    public async Task<RetainedMailAttachmentTextRead?> ReadAttachmentTextAsync(
        Guid id,
        int attachmentOrdinal,
        int maximumCharacters,
        CancellationToken cancellationToken)
    {
        var length = maximumCharacters + 1;
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        return await context.RetainedMailboxMessages
            .AsNoTracking()
            .Where(item => item.Id == id)
            .Select(item => new RetainedMailAttachmentTextRead(
                item.Attachments.Count,
                item.Attachments
                    .Where(attachment => attachment.Ordinal == attachmentOrdinal)
                    .Select(attachment => attachment.FileName)
                    .FirstOrDefault(),
                item.Attachments
                    .Where(attachment => attachment.Ordinal == attachmentOrdinal)
                    .Select(attachment => attachment.MediaType)
                    .FirstOrDefault(),
                context.IntakeReceipts
                    .Where(receipt => receipt.SourceChannel == "mailbox"
                        && receipt.ExternalReceiptToken == item.ExternalReceiptToken)
                    .SelectMany(receipt => receipt.SearchDocuments)
                    .Where(document => document.AttachmentOrdinal == attachmentOrdinal)
                    .OrderBy(document => document.Ordinal)
                    .Select(document => document.Text == null
                        ? null
                        : document.Text.Trim().Substring(0, length))
                    .FirstOrDefault(),
                // Intake's copy of the attachment shares its search document's
                // label, as custody pairs them; its hash finds the OCR reading.
                context.IntakeReceipts
                    .Where(receipt => receipt.SourceChannel == "mailbox"
                        && receipt.ExternalReceiptToken == item.ExternalReceiptToken)
                    .SelectMany(receipt => receipt.SearchDocuments
                        .Where(document => document.AttachmentOrdinal == attachmentOrdinal)
                        .SelectMany(document => receipt.Assets
                            .Where(asset => asset.Kind == "attachment" && asset.SourceLabel == document.SourceLabel)
                            .Select(asset => asset.ContentHash)))
                    .FirstOrDefault()))
            .SingleOrDefaultAsync(cancellationToken);
    }

    public async Task<int> CountAwaitingAutomationDecisionAsync(CancellationToken cancellationToken)
    {
        const string unclassified = "unclassified";
        var inbox = ToCode(MailFolderScope.Inbox);
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        // Not through ApplyWorkspaceFilter, which this count guards; only the
        // no-Case predicate is shared. Pre-Pegasus mail is not excluded as No
        // Case Found excludes it: staff or the agent set that category, never
        // the pipeline, so such a decision is not counted anyway.
        var holdingNoCase = CurrentIntakeAssociations.ReceiptsHoldingNoCase(context);
        return await context.RetainedMailboxMessages
            .AsNoTracking()
            .Where(message => message.FolderScope == inbox && message.DismissedAtUtc == null)
            .CountAsync(
                message => context.IntakeReceipts.Any(receipt =>
                    receipt.SourceChannel == "mailbox"
                    && receipt.ExternalReceiptToken == message.ExternalReceiptToken
                    && receipt.MailClassificationDecision != null
                    && receipt.MailClassificationDecision.DecidedByActor.StartsWith(PipelineActorPrefix)
                    && (receipt.MailClassificationDecision.Outcome == unclassified
                        || holdingNoCase.Any(held => held.Id == receipt.Id))),
                cancellationToken);
    }

    public async Task<MailClassificationDossier?> GetClassificationAsync(
        Guid messageId,
        CancellationToken cancellationToken)
    {
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        return await LoadClassificationAsync(context, messageId, cancellationToken);
    }

    public async Task<MailClassificationCorrectionResult> AppendCorrectionAsync(
        Guid messageId,
        int expectedVersion,
        MailClassificationResult before,
        MailClassificationResult after,
        ActionActor actor,
        string reason,
        DateTimeOffset correctedAtUtc,
        CancellationToken cancellationToken)
    {
        var packedActor = MailClassificationActor.Format(actor);
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        await using var transaction = await context.Database.BeginReadCommittedAsync(cancellationToken);
        var retained = await context.RetainedMailboxMessages
            .SingleOrDefaultAsync(item => item.Id == messageId, cancellationToken)
            ?? throw new InvalidOperationException("The retained message no longer exists.");
        var receipt = await context.IntakeReceipts
            .Include(item => item.MailClassificationDecision)
            .Where(item => item.SourceChannel == "mailbox"
                && item.ExternalReceiptToken == retained.ExternalReceiptToken)
            .SingleOrDefaultAsync(cancellationToken);
        var decision = receipt?.MailClassificationDecision
            ?? throw new InvalidOperationException("The retained message has no classification decision.");
        if (decision.Version != expectedVersion
            || !string.Equals(
                SerializeSnapshot(EfIntakeReceiptStore.MapMailClassificationDecision(decision)),
                SerializeSnapshot(before),
                StringComparison.Ordinal))
        {
            throw new MailClassificationConcurrencyException();
        }

        // The Case this message is currently linked to, so a cancellation
        // correction can notify its Engineer. A category change does not open
        // or withdraw a query.
        var associations = await CurrentIntakeAssociations.ReadAsync(context, [receipt.Id], cancellationToken);
        var linkedCase = associations.Current.TryGetValue(receipt.Id, out var association) && !association.IsTriage
            ? association
            : null;

        Apply(after, decision);
        decision.Version++;
        decision.DecidedByActor = packedActor;
        decision.DecidedAtUtc = correctedAtUtc;
        // The accepted Triage match is the classification's evidence,
        // so a correction to or from Triage request writes or removes it and
        // the receipt moves on a version, as any change to it does.
        if (MailTriageMatch.Reconcile(EfIntakeReceiptStore.DeserializeEvidence(receipt.EvidenceJson), after) is { } evidence)
        {
            receipt.EvidenceJson = EfIntakeReceiptStore.SerializeEvidence(evidence);
            receipt.Version++;
        }
        var afterJson = SerializeSnapshot(after);
        context.IntakeMailClassificationHistory.Add(new()
        {
            Id = Guid.NewGuid(),
            IntakeReceiptId = decision.IntakeReceiptId,
            ClassificationDecision = decision,
            Version = decision.Version,
            BeforeJson = SerializeSnapshot(before),
            AfterJson = afterJson,
            Actor = packedActor,
            Reason = reason,
            CorrectedAtUtc = correctedAtUtc
        });

        try
        {
            await context.SaveChangesAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
        }
        catch (DbUpdateConcurrencyException)
        {
            throw new MailClassificationConcurrencyException();
        }

        var dossier = (await LoadClassificationAsync(context, messageId, cancellationToken))!;
        return new(dossier, linkedCase?.CaseId);
    }

    private static async Task<MailClassificationDossier?> LoadClassificationAsync(
        PegasusDbContext context,
        Guid messageId,
        CancellationToken cancellationToken)
    {
        var message = await context.RetainedMailboxMessages
            .AsNoTracking()
            .Where(item => item.Id == messageId)
            .Select(item => item.ExternalReceiptToken)
            .SingleOrDefaultAsync(cancellationToken);
        return message is null
            ? null
            : await LoadClassificationByTokenAsync(
                context,
                message,
                cancellationToken);
    }

    /// <summary>The classification dossier of the message whose receipt token is known.</summary>
    private static async Task<MailClassificationDossier?> LoadClassificationByTokenAsync(
        PegasusDbContext context,
        string externalReceiptToken,
        CancellationToken cancellationToken)
    {
        var decision = await context.IntakeReceipts
            .AsNoTracking()
            .Where(item => item.SourceChannel == "mailbox"
                && item.ExternalReceiptToken == externalReceiptToken)
            .Select(item => item.MailClassificationDecision)
            .SingleOrDefaultAsync(cancellationToken);
        return await ClassificationDossierAsync(context, decision, cancellationToken);
    }

    /// <summary>
    /// The classification dossier of a decision already read: only its
    /// correction history is read here. No decision, no dossier.
    /// </summary>
    private static async Task<MailClassificationDossier?> ClassificationDossierAsync(
        PegasusDbContext context,
        IntakeMailClassificationDecisionEntity? decision,
        CancellationToken cancellationToken)
    {
        if (decision is null)
        {
            return null;
        }
        var historyRows = await context.IntakeMailClassificationHistory
            .AsNoTracking()
            .Where(item => item.IntakeReceiptId == decision.IntakeReceiptId)
            .OrderBy(item => item.Version)
            .ToListAsync(cancellationToken);
        var history = historyRows
            .Select(item => new MailClassificationHistoryEntry(
                item.Version,
                DeserializeSnapshot(item.BeforeJson),
                DeserializeSnapshot(item.AfterJson),
                item.Actor,
                item.Reason,
                item.CorrectedAtUtc))
            .ToArray();
        return new(
            decision.Version,
            EfIntakeReceiptStore.MapMailClassificationDecision(decision),
            decision.DecidedByActor,
            decision.DecidedAtUtc,
            history);
    }

    private static void Apply(
        MailClassificationResult source,
        IntakeMailClassificationDecisionEntity target)
    {
        target.Outcome = source.Outcome switch
        {
            MailClassificationOutcome.Classified => "classified",
            MailClassificationOutcome.Unclassified => "unclassified",
            _ => throw new InvalidOperationException("Unknown mail classification outcome.")
        };
        target.Category = source.Category is { } category ? MailCategories.Code(category) : null;
        target.IsReplyContext = source.IsReplyContext;
        target.OpensQuery = source.OpensQuery;
        target.CaseType = source.CaseType is { } caseType
            ? CaseTypeCodes.ToCode(caseType)
            : null;
        target.StandaloneAuditReportAssetSourceLabel = source.StandaloneAuditReport?.AssetSourceLabel;
        target.StandaloneAuditReportAssessment = source.StandaloneAuditReport is { } report
            ? EfIntakeReceiptStore.ToCode(report.Assessment)
            : null;
        target.PredicatesJson = EfIntakeReceiptStore.SerializeEnvelope(source.Predicates);
        target.Reason = source.Reason;
        target.PolicyKey = source.PolicyKey;
        target.PolicyVersion = source.PolicyVersion;
    }

    private static AttachmentAssetRow? AttachmentAsset(
        int attachmentOrdinal,
        Dictionary<int, string[]> sourceLabelsByOrdinal,
        Dictionary<string, AttachmentAssetRow[]> assetsBySourceLabel)
    {
        if (!sourceLabelsByOrdinal.TryGetValue(attachmentOrdinal, out var sourceLabels)
            || sourceLabels.Length != 1
            || !assetsBySourceLabel.TryGetValue(sourceLabels[0], out var labelled)
            || labelled.Length != 1)
        {
            return null;
        }

        return labelled[0];
    }

    private static string SerializeSnapshot(MailClassificationResult value) =>
        JsonSerializer.Serialize(ClassificationSnapshot.From(value), JsonOptions);

    private static MailClassificationResult DeserializeSnapshot(string value) =>
        JsonSerializer.Deserialize<ClassificationSnapshot>(value, JsonOptions)?.ToResult()
        ?? throw new InvalidDataException("Classification history contains an invalid snapshot.");

    /// <summary>
    /// The persisted before/after shape of one correction. The category is its
    /// stored code, so a later reordering of the enum cannot reread history.
    /// </summary>
    private sealed record ClassificationSnapshot(
        MailClassificationOutcome Outcome,
        string? Category,
        bool IsReplyContext,
        IReadOnlyList<MailClassificationPredicateResult> Predicates,
        string Reason,
        string PolicyKey,
        int PolicyVersion,
        CaseType? CaseType,
        StandaloneAuditReportEvaluation? StandaloneAuditReport,
        bool OpensQuery = false)
    {
        public static ClassificationSnapshot From(MailClassificationResult value) => new(
            value.Outcome,
            value.Category is { } category ? MailCategories.Code(category) : null,
            value.IsReplyContext,
            value.Predicates,
            value.Reason,
            value.PolicyKey,
            value.PolicyVersion,
            value.CaseType,
            value.StandaloneAuditReport,
            value.OpensQuery);

        public MailClassificationResult ToResult() => new(
            Outcome,
            Category is null ? null : MailCategories.Parse(Category),
            Predicates,
            Reason,
            PolicyKey,
            PolicyVersion,
            CaseType,
            StandaloneAuditReport,
            IsReplyContext,
            OpensQuery);
    }

    private async Task<bool> IsAlreadyRetainedAsync(
        RetainedMailboxMessage message,
        CancellationToken cancellationToken)
    {
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        var existing = await FindExistingAsync(context, message, cancellationToken);
        if (existing is null)
        {
            return false;
        }

        VerifySameMessage(existing, message);
        return true;
    }

    private static async Task<RetainedMailboxMessageEntity?> FindExistingAsync(
        PegasusDbContext context,
        RetainedMailboxMessage message,
        CancellationToken cancellationToken)
    {
        // The Message-ID is unique per folder: the Sent copy of a message the
        // mailbox also received is its own item, not the Inbox row.
        // Each half matches one row at most, and they can be two rows: the item
        // itself is then the one already retained.
        var canonicalIdentity = CanonicalInternetMessageIdentity(message);
        var folder = ToCode(message.Folder);
        return await context.RetainedMailboxMessages
            .AsNoTracking()
            .Where(item => item.MailboxId == message.MailboxId
                && (item.ImmutableMessageId == message.ImmutableMessageId
                    || (canonicalIdentity != null
                        && item.FolderScope == folder
                        && item.CanonicalInternetMessageIdentity == canonicalIdentity)))
            .OrderBy(item => item.ImmutableMessageId == message.ImmutableMessageId ? 0 : 1)
            .ThenBy(item => item.RetainedAtUtc)
            .FirstOrDefaultAsync(cancellationToken);
    }

    private static void VerifySameMessage(
        RetainedMailboxMessageEntity existing,
        RetainedMailboxMessage message)
    {
        if (!string.Equals(
                existing.CanonicalInternetMessageIdentity,
                CanonicalInternetMessageIdentity(message),
                StringComparison.Ordinal)
            || !string.Equals(existing.SourceSha256, message.SourceSha256, StringComparison.Ordinal))
        {
            throw new InvalidDataException(
                "The mailbox item identities contradict an already retained message.");
        }
    }

    /// <summary>
    /// The canonical Message-ID, or null for a message retained without one: an
    /// uploaded email is identified by its bytes alone, so a re-saved copy of the
    /// same message is a second retained row rather than a contradiction.
    /// </summary>
    private static string? CanonicalInternetMessageIdentity(RetainedMailboxMessage message) =>
        message.Metadata.InternetMessageIdentity is { } identity
            ? MailboxMessageIdentity.CanonicalizeInternetMessageIdentity(identity)
            : null;

    /// <summary>
    /// True where a mailbox in scope has polled successfully but this scope holds no
    /// retained rows: the messages that poll brought in predate message-level
    /// retention and nothing reconstructs them.
    /// </summary>
    private static async Task<bool> HasUnretainedHistoryAsync(
        PegasusDbContext context,
        MailWorkspaceScope scope,
        CancellationToken cancellationToken)
    {
        if (scope.Folder is not (MailFolderScope.Inbox or MailFolderScope.Sent))
        {
            return false;
        }

        var retained = context.RetainedMailboxMessages.AsNoTracking()
            .Where(item => item.FolderScope == ToCode(scope.Folder));
        if (scope.MailboxId is { } mailboxId)
        {
            retained = retained.Where(item => item.MailboxId == mailboxId);
        }
        if (scope.Folder == MailFolderScope.Sent)
        {
            // The Sent poll keys its state by the provider's mailbox identity;
            // the approved mailbox row joins the two.
            var completedSentPolls = context.ApprovedSentPollStates
                .AsNoTracking()
                .Where(item => item.LastCompletedAtUtc != null);
            if (scope.MailboxId is { } sentMailboxId)
            {
                completedSentPolls = completedSentPolls.Where(item =>
                    context.ApprovedMailboxes.Any(mailbox =>
                        mailbox.Id == sentMailboxId && mailbox.Address == item.MailboxAddress));
            }
            return await completedSentPolls.AnyAsync(cancellationToken)
                && !await retained.AnyAsync(cancellationToken);
        }

        var completedPolls = context.ApprovedInboxPollStates
            .AsNoTracking()
            .Where(item => item.LastCompletedAtUtc != null);
        if (scope.MailboxId is { } inboxMailboxId)
        {
            completedPolls = completedPolls.Where(item => item.ApprovedMailboxId == inboxMailboxId);
        }

        return await completedPolls.AnyAsync(cancellationToken)
            && !await retained.AnyAsync(cancellationToken);
    }

    private static async Task<IReadOnlyList<RetainedMailSummary>> MapSummariesAsync(
        PegasusDbContext context,
        IReadOnlyList<SummaryRow> rows,
        CancellationToken cancellationToken,
        IReadOnlyList<ReceiptFacts>? knownReceipts = null)
    {
        if (rows.Count == 0)
        {
            return [];
        }

        // Six lookups for the whole page, never one per row; none for the
        // receipts a caller has already read.
        var tokens = rows.Select(item => item.ExternalReceiptToken).Distinct().ToArray();
        var receipts = knownReceipts ?? await context.IntakeReceipts
            .AsNoTracking()
            .Where(item => item.SourceChannel == "mailbox"
                && tokens.Contains(item.ExternalReceiptToken))
            .Select(item => new ReceiptFacts(
                item.Id,
                item.ExternalReceiptToken,
                item.Decision,
                item.MailClassificationDecision,
                item.MailRouteDecision == null
                    ? null
                    : item.MailRouteDecision.EffectiveSenderAddress,
                // Enough cleaned body to excerpt from once the forwarded
                // header block is skipped; never the whole document text.
                item.SearchDocuments
                    .Where(document => document.AttachmentFileName == null && document.Text != null)
                    .Select(document => document.Text!.Substring(0, BodyHeadLength))
                    .FirstOrDefault(),
                item.MailRouteDecision == null ? null : item.MailRouteDecision.PrincipalCode,
                item.InstructionDraft == null ? null : item.InstructionDraft.VehicleRegistration))
            .ToListAsync(cancellationToken);
        var receiptsByToken = receipts.ToDictionary(
            item => item.ExternalReceiptToken,
            StringComparer.Ordinal);
        var receiptIds = receipts.Select(item => item.Id).ToArray();
        var associations = await CurrentIntakeAssociations.ReadAsync(
            context,
            receiptIds,
            cancellationToken);
        var allocationStates = receiptIds.Length == 0
            ? new Dictionary<Guid, IntakeAllocationState>()
            : (await context.IntakeAllocationAttempts
                .AsNoTracking()
                .Where(item => receiptIds.Contains(item.IntakeReceiptId))
                .OrderByDescending(item => item.AttemptNumber)
                .ToListAsync(cancellationToken))
                .GroupBy(item => item.IntakeReceiptId)
                .ToDictionary(
                    group => group.Key,
                    group => IntakeAllocationState.FromAttempt(
                        EfIntakeAllocationStore.Map(group.First())));
        // A Triage opened from the receipt is the message's Case as much as an
        // instruction Case is; the intake log reads it the same way. The
        // unique index on Triage.OriginReceiptId allows one Triage per receipt,
        // whatever its state, so a cancelled Triage is never followed by a
        // second from the same receipt.
        var triageCases = receiptIds.Length == 0
            ? new Dictionary<Guid, CurrentIntakeAssociation>()
            : await context.Triage
                .AsNoTracking()
                .Where(item => item.OriginReceiptId != null && receiptIds.Contains(item.OriginReceiptId.Value))
                .Select(item => new
                {
                    ReceiptId = item.OriginReceiptId!.Value,
                    item.CaseId,
                    item.Case.Reference,
                    IsTriage = item.Case.Type == CaseTypeCodes.Triage
                })
                .ToDictionaryAsync(
                    item => item.ReceiptId,
                    item => new CurrentIntakeAssociation(item.CaseId, item.Reference, item.IsTriage),
                    cancellationToken);
        // One Cases read and one CaseQueries read for the page, never one per row.
        var pageCaseIds = associations.Current.Values.Select(item => item.CaseId)
            .Concat(allocationStates.Values.Where(item => item.CaseId is not null).Select(item => item.CaseId!.Value))
            .Concat(triageCases.Values.Select(item => item.CaseId))
            .Distinct()
            .ToArray();
        var caseFacts = pageCaseIds.Length == 0
            ? []
            : await (
                from caseEntity in context.Set<CaseEntity>().AsNoTracking()
                where pageCaseIds.Contains(caseEntity.Id)
                join principal in context.Set<PrincipalEntity>().AsNoTracking()
                    on caseEntity.PrincipalId equals principal.Id
                join registrationCandidate in context.CaseDataFields.AsNoTracking()
                        .Where(item => item.FieldName == CaseDataFieldNames.VehicleRegistration
                            && item.ValueKind == CaseDataCodes.Confirmed)
                    on caseEntity.Id equals registrationCandidate.WorkId into registrations
                from registration in registrations.DefaultIfEmpty()
                join factRegistrationCandidate in context.CaseDataFields.AsNoTracking()
                        .Where(item => item.FieldName == CaseDataFieldNames.VehicleRegistration
                            && item.ValueKind == CaseDataCodes.Fact)
                    on caseEntity.Id equals factRegistrationCandidate.WorkId into factRegistrations
                from factRegistration in factRegistrations.DefaultIfEmpty()
                join draftCandidate in context.Set<InstructionDraftEntity>().AsNoTracking()
                    on caseEntity.OriginIntakeReceiptId equals draftCandidate.IntakeReceiptId into drafts
                from draft in drafts.DefaultIfEmpty()
                select new
                {
                    caseEntity.Id,
                    caseEntity.Type,
                    PrincipalCode = principal.Code,
                    // The Case's accepted registration, as the Case rows read it:
                    // staff's, none where staff emptied it, else
                    // the extracted one, else the instruction draft's.
                    Registration = registration != null
                        ? (registration.Value == CaseDataFieldValues.ClearedValue ? null : registration.Value)
                        : factRegistration != null ? factRegistration.Value : draft.VehicleRegistration
                })
                .ToListAsync(cancellationToken);
        var casesById = caseFacts.ToDictionary(item => item.Id);
        var withdrawn = nameof(CaseQueryClosure.Withdrawn);
        var queryRows = receiptIds.Length == 0
            ? []
            : await (
                from query in context.CaseQueries.AsNoTracking()
                where query.IntakeReceiptId != null
                    && receiptIds.Contains(query.IntakeReceiptId.Value)
                    && query.ClosedAs != withdrawn
                join userCandidate in context.Users.AsNoTracking()
                    on query.AssigneeStaffId equals userCandidate.Id into users
                from user in users.DefaultIfEmpty()
                select new
                {
                    query.Id,
                    query.CaseId,
                    ReceiptId = query.IntakeReceiptId!.Value,
                    IsOpen = query.ClosedAtUtc == null,
                    AssignedTo = user == null ? null : user.UserName
                })
                .ToListAsync(cancellationToken);
        var queryByReceipt = queryRows
            .GroupBy(item => item.ReceiptId)
            .ToDictionary(
                group => group.Key,
                group => group.OrderByDescending(item => item.IsOpen).ThenBy(item => item.Id).First());
        return rows
            .Select(row =>
            {
                receiptsByToken.TryGetValue(row.ExternalReceiptToken, out var receipt);
                var linkedCase = receipt is null
                    ? null
                    : associations.Current.GetValueOrDefault(receipt.Id);
                var allocationState = receipt is null
                    ? null
                    : allocationStates.GetValueOrDefault(receipt.Id);
                // Once the association has been reversed the
                // allocation's record of the case it created no longer
                // stands in for it, or unlinking would visibly do nothing.
                var allocationCase = receipt is not null
                    && associations.AllocationMayStandIn(receipt.Id)
                        ? allocationState
                        : null;
                var triageCase = receipt is null
                    ? null
                    : triageCases.GetValueOrDefault(receipt.Id);
                // The manual acceptance route writes a CaseIntakeLinks row; the
                // automatic allocation route records its created case on the
                // succeeded attempt; a Triage request records the Triage Case it
                // opened. Any one of them is the case.
                var caseId = linkedCase?.CaseId ?? allocationCase?.CaseId ?? triageCase?.CaseId;
                var caseReference = linkedCase?.Reference ?? allocationCase?.CaseReference ?? triageCase?.Reference;
                // Whether that Case is a Triage is its own type, in the same
                // order: a message staff linked to a Triage Case is on a
                // Triage as surely as one that opened it. An allocation
                // records the type of the Case it created.
                var isTriageCase = linkedCase?.IsTriage
                    ?? (allocationCase?.CaseId is null
                        ? triageCase?.IsTriage
                        : allocationCase.AttemptedCaseType == CaseType.Triage)
                    ?? false;
                var classification = receipt?.Classification is null
                    ? null
                    : EfIntakeReceiptStore.MapMailClassificationDecision(receipt.Classification);
                var caseFact = caseId is { } resolvedCaseId
                    ? casesById.GetValueOrDefault(resolvedCaseId)
                    : null;
                var query = receipt is null ? null : queryByReceipt.GetValueOrDefault(receipt.Id);
                var messageQuery = query is null || query.CaseId != caseId
                    ? null
                    : new CaseQuerySummary(query.Id, query.IsOpen, query.AssignedTo);
                // MAIL-009: the route decision is authoritative but is written
                // by intake processing, a later hop. Until it exists the same
                // unwrap is applied to what retention already holds, so a
                // staff forward is never rendered as the forwarding desk.
                var effectiveSenderAddress = receipt?.EffectiveSenderAddress
                    ?? PrincipalMailRoutePolicy.ProvisionalEffectiveSender(
                        row.SenderAddress,
                        row.BodyHead);
                var isStaffForward = effectiveSenderAddress is { } effectiveSender
                    && !string.Equals(effectiveSender, row.SenderAddress, StringComparison.OrdinalIgnoreCase);
                // The preview line is the message as its sender wrote it: the
                // receipt's cleaned body with the forwarded header skipped.
                // Only when no receipt resolved does the stored raw excerpt
                // stand in, cleaned of the forwarder wrapper.
                var cleanedExcerpt = receipt?.BodyHead is { } bodyHead
                    ? Excerpt(StaffForwardBodyCleaner.TrimPrincipalFooter(
                        StaffForwardBodyCleaner.SplitForwardedHeader(bodyHead).Body))
                    : row.BodyExcerpt is { } excerpt
                        ? Excerpt(StaffForwardBodyCleaner.TrimPrincipalFooter(
                            StaffForwardBodyCleaner.SplitForwardedHeader(
                                StaffForwardBodyCleaner.Clean(excerpt, isStaffForward)).Body))
                        : null;
                if (string.IsNullOrWhiteSpace(cleanedExcerpt))
                {
                    cleanedExcerpt = null;
                }

                return new RetainedMailSummary(
                    row.Id,
                    row.MailboxId,
                    row.MailboxAddress,
                    row.SenderAddress,
                    row.SenderDisplayName,
                    effectiveSenderAddress,
                    row.Subject,
                    cleanedExcerpt,
                    row.ReceivedAtUtc,
                    row.IsRead,
                    row.AttachmentCount,
                    receipt is null
                        ? null
                        : EfIntakeReceiptStore.ParseDecision(receipt.Decision),
                    receipt?.Id,
                    caseId,
                    caseReference,
                    allocationState,
                    row.SearchMatches,
                    classification)
                {
                    DismissedAtUtc = row.DismissedAtUtc,
                    IsTriageCase = isTriageCase,
                    ClassificationVersion = receipt?.Classification?.Version,
                    ClassificationActor = receipt?.Classification?.DecidedByActor,
                    PrincipalCode = receipt?.RoutePrincipalCode ?? caseFact?.PrincipalCode,
                    VehicleSummary = string.IsNullOrWhiteSpace(caseFact?.Registration)
                        ? receipt?.DraftRegistration
                        : caseFact.Registration,
                    CaseType = caseFact is null ? null : CaseTypeCodes.Parse(caseFact.Type),
                    Query = messageQuery
                };
            })
            .ToArray();
    }

    /// <summary>
    /// The one filter pipeline for a workspace scope: folder, dismissal,
    /// mailbox, unread, search, Principal and No Case Found. The list
    /// pages it and the scope counts it; neither owns a second copy.
    /// </summary>
    private static IQueryable<RetainedMailboxMessageEntity> BuildMatches(
        PegasusDbContext context,
        MailWorkspaceScope scope)
    {
        var matches = WorkspaceMessages(context, scope)
            .AsNoTracking()
            .Where(item => item.FolderScope == ToCode(scope.Folder));
        // A dismissed message sits in the Dismissed scope and nowhere else.
        matches = scope.DismissedOnly
            ? matches.Where(item => item.DismissedAtUtc != null)
            : matches.Where(item => item.DismissedAtUtc == null);
        if (scope.MailboxId is { } mailboxId)
        {
            matches = matches.Where(item => item.MailboxId == mailboxId);
        }
        if (scope.UnreadOnly)
        {
            matches = matches.Where(item => !item.IsRead);
        }
        return matches;
    }

    /// <summary>
    /// The distinct message ids a search matched for one folder. A Sent item
    /// has no intake receipt to search, so its own retained subject, sender
    /// and text are what the search reads, beside its attachment names.
    /// </summary>
    private static Guid[] SearchMatchIds(
        RetainedMailSearchMatches found,
        MailFolderScope folder)
    {
        var sent = folder == MailFolderScope.Sent;
        return found.Hits
            .Where(hit => hit.Kind == MailSearchMatchKind.AttachmentFileName || (hit.Kind is null) == sent)
            .Select(hit => hit.MessageId)
            .Distinct()
            .ToArray();
    }

    /// <summary>
    /// Composes search hits, Principal attribution and No Case Found directly
    /// into one SQL source over <c>RetainedMailboxMessages</c>, so no-search
    /// lists never carry a Principal's or queue's message ids to the
    /// application and back as JSON.
    /// </summary>
    private static IQueryable<RetainedMailboxMessageEntity> WorkspaceMessages(
        PegasusDbContext context,
        MailWorkspaceScope scope)
    {
        var hasSearch = scope.SearchMatches is not null;
        // A search matched for this Principal holds no other's messages.
        var principalCode = scope.PrincipalCode is { } code
            && !string.Equals(scope.SearchMatches?.PrincipalCode, code, StringComparison.Ordinal)
            ? code
            : null;
        if (!hasSearch && principalCode is null && !scope.NoCaseFound)
        {
            return context.RetainedMailboxMessages;
        }

        var parameters = new List<object>();
        string AddParameter(object value)
        {
            var placeholder = FormattableString.Invariant($"{{{parameters.Count}}}");
            parameters.Add(value);
            return placeholder;
        }

        // EF Core wraps FromSqlInterpolated in a derived table where OPTION (HASH JOIN) is invalid;
        // local HASH JOIN hints prevent stale-statistics nested-loop scans of Cases and IntakeManualAssociations.
        var sql = new StringBuilder("SELECT [m].*\n");
        if (scope.SearchMatches is { } found)
        {
            var ids = AddParameter(JsonSerializer.Serialize(SearchMatchIds(found, scope.Folder)));
            sql.Append("FROM OPENJSON(").Append(ids).Append(") WITH ([Id] uniqueidentifier '$') AS [f]\n")
                .Append("INNER HASH JOIN [dbo].[RetainedMailboxMessages] AS [m] ON [m].[Id] = [f].[Id]");
            if (principalCode is not null)
            {
                var principal = AddParameter(principalCode);
                sql.Append("\nINNER HASH JOIN (\n    SELECT [r].[ExternalReceiptToken]\n    FROM (")
                    .Append(PrincipalReceiptIdsSql(principal, hashJoins: true))
                    .Append(") AS [pr]\n    INNER HASH JOIN [dbo].[IntakeReceipts] AS [r]\n        ON [r].[Id] = [pr].[IntakeReceiptId] AND [r].[SourceChannel] = N'mailbox'\n) AS [pt] ON [pt].[ExternalReceiptToken] = [m].[ExternalReceiptToken]");
            }
            if (scope.NoCaseFound)
            {
                var prePegasusCase = AddParameter(MailCategories.Code(MailCategory.PrePegasusCase));
                sql.Append("\nINNER HASH JOIN (")
                    .Append(NoCaseFoundReceiptTokensSql(prePegasusCase, hashJoins: true))
                    .Append(") AS [ncf] ON [ncf].[ExternalReceiptToken] = [m].[ExternalReceiptToken]");
            }
        }
        else if (principalCode is not null)
        {
            var principal = AddParameter(principalCode);
            sql.Append("FROM (")
                .Append(PrincipalReceiptIdsSql(principal, hashJoins: true))
                .Append(") AS [pr]\nINNER HASH JOIN [dbo].[IntakeReceipts] AS [r]\n    ON [r].[Id] = [pr].[IntakeReceiptId] AND [r].[SourceChannel] = N'mailbox'");
            if (scope.NoCaseFound)
            {
                var prePegasusCase = AddParameter(MailCategories.Code(MailCategory.PrePegasusCase));
                sql.Append("\nINNER HASH JOIN (")
                    .Append(NoCaseFoundReceiptTokensSql(prePegasusCase, hashJoins: true))
                    .Append(") AS [ncf] ON [ncf].[ExternalReceiptToken] = [r].[ExternalReceiptToken]");
            }
            sql.Append("\nINNER HASH JOIN [dbo].[RetainedMailboxMessages] AS [m]\n    ON [m].[ExternalReceiptToken] = [r].[ExternalReceiptToken]");
        }
        else
        {
            var prePegasusCase = AddParameter(MailCategories.Code(MailCategory.PrePegasusCase));
            sql.Append("FROM (")
                .Append(NoCaseFoundReceiptTokensSql(prePegasusCase, hashJoins: true))
                .Append(") AS [ncf]\nINNER HASH JOIN [dbo].[RetainedMailboxMessages] AS [m]\n    ON [m].[ExternalReceiptToken] = [ncf].[ExternalReceiptToken]");
        }

        return context.RetainedMailboxMessages.FromSqlInterpolated(
            FormattableStringFactory.Create(sql.ToString(), parameters.ToArray()));
    }

    /// <summary>
    /// The one definition of a Principal's receipts: routed to it, or standing
    /// with one of its Cases (active manual association, accepted link with no
    /// manual row, latest allocation attempt with no reversed manual row, or
    /// Triage origin).
    /// </summary>
    private static string PrincipalReceiptIdsSql(string principalParameter, bool hashJoins)
    {
        var inner = hashJoins ? "INNER HASH JOIN" : "INNER JOIN";
        var left = hashJoins ? "LEFT OUTER HASH JOIN" : "LEFT OUTER JOIN";
        return $"""
            SELECT [rd].[IntakeReceiptId]
            FROM [dbo].[IntakeMailRouteDecisions] AS [rd]
            WHERE [rd].[PrincipalCode] = {principalParameter}
            UNION
            SELECT [ma].[IntakeReceiptId]
            FROM [dbo].[Principals] AS [p]
            {inner} [dbo].[Cases] AS [c] ON [c].[PrincipalId] = [p].[Id]
            {inner} [dbo].[IntakeManualAssociations] AS [ma] ON [ma].[CaseId] = [c].[Id]
            WHERE [p].[Code] = {principalParameter} AND [ma].[IsActive] = 1
            UNION
            SELECT [cil].[IntakeReceiptId]
            FROM [dbo].[Principals] AS [p]
            {inner} [dbo].[Cases] AS [c] ON [c].[PrincipalId] = [p].[Id]
            {inner} [dbo].[CaseIntakeLinks] AS [cil] ON [cil].[CaseId] = [c].[Id]
            {left} [dbo].[IntakeManualAssociations] AS [ma] ON [ma].[IntakeReceiptId] = [cil].[IntakeReceiptId]
            WHERE [p].[Code] = {principalParameter} AND [ma].[IntakeReceiptId] IS NULL
            UNION
            SELECT [la].[IntakeReceiptId]
            FROM [dbo].[Principals] AS [p]
            {inner} [dbo].[Cases] AS [c] ON [c].[PrincipalId] = [p].[Id]
            {inner} (
                SELECT [IntakeReceiptId], [CaseId]
                FROM (
                    SELECT [IntakeReceiptId], [CaseId],
                        ROW_NUMBER() OVER (PARTITION BY [IntakeReceiptId] ORDER BY [AttemptNumber] DESC) AS [rn]
                    FROM [dbo].[IntakeAllocationAttempts]
                ) AS [aa]
                WHERE [aa].[rn] = 1
            ) AS [la] ON [la].[CaseId] = [c].[Id]
            {left} [dbo].[IntakeManualAssociations] AS [ma]
                ON [ma].[IntakeReceiptId] = [la].[IntakeReceiptId] AND [ma].[IsActive] = 0
            WHERE [p].[Code] = {principalParameter} AND [ma].[IntakeReceiptId] IS NULL
            UNION
            SELECT [t].[OriginReceiptId]
            FROM [dbo].[Principals] AS [p]
            {inner} [dbo].[Cases] AS [c] ON [c].[PrincipalId] = [p].[Id]
            {inner} [dbo].[Triage] AS [t] ON [t].[CaseId] = [c].[Id]
            WHERE [p].[Code] = {principalParameter}
            """;
    }

    /// <summary>
    /// The one definition of No Case Found mailbox receipts: holding no Case
    /// (<see cref="CurrentIntakeAssociations.ReceiptsHoldingNoCase"/>) and not
    /// classified as a Pre-Pegasus case.
    /// </summary>
    private static string NoCaseFoundReceiptTokensSql(string prePegasusCaseParameter, bool hashJoins)
    {
        var left = hashJoins ? "LEFT OUTER HASH JOIN" : "LEFT OUTER JOIN";
        return $"""
            SELECT [r].[ExternalReceiptToken]
            FROM [dbo].[IntakeReceipts] AS [r]
            {left} [dbo].[IntakeManualAssociations] AS [ma]
                ON [ma].[IntakeReceiptId] = [r].[Id]
            {left} [dbo].[CaseIntakeLinks] AS [cil]
                ON [cil].[IntakeReceiptId] = [r].[Id]
            {left} (
                SELECT [IntakeReceiptId], [CaseId]
                FROM (
                    SELECT [IntakeReceiptId], [CaseId],
                        ROW_NUMBER() OVER (PARTITION BY [IntakeReceiptId] ORDER BY [AttemptNumber] DESC) AS [rn]
                    FROM [dbo].[IntakeAllocationAttempts]
                ) AS [aa]
                WHERE [aa].[rn] = 1
            ) AS [la]
                ON [la].[IntakeReceiptId] = [r].[Id]
            {left} [dbo].[Triage] AS [t]
                ON [t].[OriginReceiptId] = [r].[Id]
            {left} [dbo].[IntakeMailClassificationDecisions] AS [mcd]
                ON [mcd].[IntakeReceiptId] = [r].[Id]
            WHERE [r].[SourceChannel] = N'mailbox'
                AND ([ma].[IntakeReceiptId] IS NULL OR [ma].[IsActive] = 0)
                AND ([ma].[IntakeReceiptId] IS NOT NULL OR [cil].[IntakeReceiptId] IS NULL)
                AND (([ma].[IntakeReceiptId] IS NOT NULL AND [ma].[IsActive] = 0) OR [la].[CaseId] IS NULL)
                AND [t].[OriginReceiptId] IS NULL
                AND ([mcd].[IntakeReceiptId] IS NULL
                    OR [mcd].[Outcome] <> N'classified'
                    OR [mcd].[Category] IS NULL
                    OR [mcd].[Category] <> {prePegasusCaseParameter})
            """;
    }

    /// <summary>
    /// The excerpt as the sender wrote it, line breaks kept: runs of spaces
    /// collapse, blank lines fall away, and it stops after
    /// <see cref="ExcerptLines"/> lines or at a word boundary before
    /// <paramref name="maxLength"/>, whichever comes first, with an ellipsis
    /// where it stopped. Retention stores it at the column's length; the read
    /// paths excerpt the receipt's cleaned body head at the preview's.
    /// </summary>
    internal static string? Excerpt(string? bodyPlainText, int maxLength = ExcerptLength)
    {
        if (string.IsNullOrWhiteSpace(bodyPlainText))
        {
            return null;
        }

        var lines = new List<string>(ExcerptLines);
        var length = 0;
        var moreLines = false;
        var remaining = bodyPlainText.AsSpan();
        while (!remaining.IsEmpty)
        {
            var newline = remaining.IndexOf('\n');
            var line = CollapseSpaces(newline < 0 ? remaining : remaining[..newline], maxLength);
            remaining = newline < 0 ? ReadOnlySpan<char>.Empty : remaining[(newline + 1)..];
            if (line.Length == 0)
            {
                continue;
            }
            if (lines.Count == ExcerptLines || length > maxLength)
            {
                moreLines = true;
                break;
            }

            lines.Add(line);
            length += line.Length + 1;
        }

        var text = string.Join('\n', lines);
        if (text.Length == 0)
        {
            return null;
        }
        if (!moreLines && text.Length <= maxLength)
        {
            return text;
        }
        // The ellipsis counts against the limit: the stored excerpt fills a
        // column of exactly that length, and one character over fails the
        // insert.
        if (text.Length < maxLength)
        {
            return text + "…";
        }

        var cut = text.LastIndexOfAny(LineOrSpace, maxLength - 1);
        return (cut > 0 ? text[..cut] : text[..(maxLength - 1)]) + "…";
    }

    /// <summary>
    /// One line with its runs of whitespace collapsed and its ends trimmed.
    /// It stops once it passes <paramref name="limit"/>: the excerpt cuts
    /// there anyway, and a body can be one very long line.
    /// </summary>
    private static string CollapseSpaces(ReadOnlySpan<char> line, int limit)
    {
        var collapsed = new StringBuilder(Math.Min(line.Length, limit + 1));
        var pendingSpace = false;
        foreach (var character in line)
        {
            if (collapsed.Length > limit)
            {
                break;
            }
            if (char.IsWhiteSpace(character))
            {
                pendingSpace = collapsed.Length > 0;
                continue;
            }

            if (pendingSpace)
            {
                collapsed.Append(' ');
                pendingSpace = false;
            }

            collapsed.Append(character);
        }

        return collapsed.ToString();
    }

    private static IReadOnlyList<string> Deserialize(string json) =>
        JsonSerializer.Deserialize<IReadOnlyList<string>>(json, JsonOptions) ?? [];

    internal static string ToCode(MailFolderScope value) => value switch
    {
        MailFolderScope.Inbox => "inbox",
        MailFolderScope.Sent => "sent",
        MailFolderScope.Upload => "upload",
        _ => throw new InvalidOperationException($"Unknown mail folder scope '{(int)value}'.")
    };

    private static MailFolderScope ParseFolderScope(string value) => value switch
    {
        "inbox" => MailFolderScope.Inbox,
        "sent" => MailFolderScope.Sent,
        "upload" => MailFolderScope.Upload,
        _ => throw new InvalidDataException($"Unknown persisted mail folder scope '{value}'.")
    };

    private static MailClassificationOutcome ParseClassificationOutcome(string value) => value switch
    {
        "classified" => MailClassificationOutcome.Classified,
        "unclassified" => MailClassificationOutcome.Unclassified,
        _ => throw new InvalidDataException($"Unknown persisted mail-classification outcome '{value}'.")
    };

    private static MailRouteDisposition ParseRouteDisposition(string value) => value switch
    {
        "accepted" => MailRouteDisposition.Accepted,
        "no_match" => MailRouteDisposition.NoMatch,
        "needs_sorting" => MailRouteDisposition.NeedsSorting,
        _ => throw new InvalidDataException($"Unknown persisted mail-route disposition '{value}'.")
    };

    /// <summary>One attachment search document of a receipt, without its text.</summary>
    private sealed record AttachmentDocumentRow(
        Guid IntakeReceiptId,
        int Ordinal,
        string SourceLabel,
        bool IsSearchable);

    /// <param name="IsHeldInBox">Custody confirmed the file in Box, as the durable read requires it.</param>
    private sealed record AttachmentAssetRow(
        Guid IntakeReceiptId,
        Guid Id,
        string SourceLabel,
        bool IsHeldInBox);

    /// <summary>The custody status a confirmed intake asset carries (<see cref="IntakeAssetEntity.ConfirmCustody"/>).</summary>
    private const string ConfirmedCustody = "confirmed";

    /// <summary>What the conversation reads of a member's receipt.</summary>
    private sealed record ConversationReceipt(
        Guid Id,
        string SourceChannel,
        string ExternalReceiptToken,
        string? EffectiveSenderAddress,
        string? BodySearchText);

    private sealed record ReceiptFacts(
        Guid Id,
        string ExternalReceiptToken,
        string Decision,
        IntakeMailClassificationDecisionEntity? Classification,
        string? EffectiveSenderAddress,
        string? BodyHead,
        string? RoutePrincipalCode = null,
        string? DraftRegistration = null);

    /// <summary>
    /// The one list-row projection, shared by the page and cursor lists so the
    /// two cannot read different columns.
    /// </summary>
    private static readonly Expression<Func<RetainedMailboxMessageEntity, SummaryRow>> SummaryProjection =
        item => new SummaryRow(
            item.Id,
            item.MailboxId ?? UploadedCorrespondence.MailboxId,
            item.MailboxAddress,
            item.SenderAddress,
            item.SenderDisplayName,
            item.Subject,
            item.BodyExcerpt,
            item.ReceivedAtUtc,
            item.IsRead,
            item.Attachments.Count,
            item.ExternalReceiptToken,
            // A searched row's body match is among the search's own matches.
            false,
            item.BodyPlainText == null
                ? null
                : item.BodyPlainText.Substring(0, 600),
            null,
            item.DismissedAtUtc);

    private sealed record SummaryRow(
        Guid Id,
        Guid MailboxId,
        string MailboxAddress,
        string? SenderAddress,
        string? SenderDisplayName,
        string? Subject,
        string? BodyExcerpt,
        DateTimeOffset ReceivedAtUtc,
        bool IsRead,
        int AttachmentCount,
        string ExternalReceiptToken,
        bool BodyMatched,
        // Enough retained body, blank lines intact, to read the forwarded
        // header block from. BodyExcerpt drops blank lines, so it cannot
        // answer this question (MAIL-009).
        string? BodyHead = null,
        IReadOnlyList<RetainedMailSearchMatch>? SearchMatches = null,
        DateTimeOffset? DismissedAtUtc = null);

    private sealed record PrincipalMessageRow(Guid ReceiptId, Guid MessageId, bool IsSent);

    private sealed record InboxScopeCountsRow(int AllCount, int NoCaseFoundCount, int DismissedCount);

    private static List<SummaryRow> AddSearchMatches(
        List<SummaryRow> rows,
        RetainedMailSearchMatches? found)
    {
        if (found is null || rows.Count == 0)
        {
            return rows;
        }

        var hits = found.Hits.Where(hit => hit.Kind is not null).ToLookup(hit => hit.MessageId);
        return rows.Select(row => row with
        {
            SearchMatches = hits[row.Id]
                .OrderBy(hit => hit.Kind)
                .ThenBy(hit => hit.AttachmentOrdinal)
                .Select(hit => new RetainedMailSearchMatch(
                    hit.Kind!.Value,
                    hit.AttachmentFileName,
                    hit.AttachmentOrdinal))
                .Distinct()
                .ToArray()
        }).ToList();
    }

    /// <summary>One message's matches, for the record opened from a search.</summary>
    private static async Task<List<SummaryRow>> AddSearchMatchesAsync(
        PegasusDbContext context,
        IReadOnlyList<SummaryRow> rows,
        string searchTerm,
        CancellationToken cancellationToken)
    {
        var messageIds = rows.Select(item => item.Id).ToArray();
        var tokens = rows.Select(item => item.ExternalReceiptToken).ToArray();
        var fileNameMatches = await context.RetainedMailboxAttachments
            .AsNoTracking()
            .Where(item => messageIds.Contains(item.RetainedMailboxMessageId)
                && item.FileName.Contains(searchTerm))
            .Select(item => new { item.RetainedMailboxMessageId, item.FileName, item.Ordinal })
            .ToListAsync(cancellationToken);
        var contentMatches = await context.IntakeReceipts
            .AsNoTracking()
            .Where(item => item.SourceChannel == "mailbox"
                && tokens.Contains(item.ExternalReceiptToken))
            .SelectMany(
                receipt => receipt.SearchDocuments
                    .Where(document => document.AttachmentFileName != null
                        && document.Text != null
                        && document.Text.Contains(searchTerm)),
                (receipt, document) => new
                {
                    receipt.ExternalReceiptToken,
                    document.AttachmentFileName,
                    document.AttachmentOrdinal
                })
            .ToListAsync(cancellationToken);

        return rows.Select(row =>
        {
            var found = new List<RetainedMailSearchMatch>();
            if (row.BodyMatched)
            {
                found.Add(new(MailSearchMatchKind.MessageBody));
            }
            found.AddRange(fileNameMatches
                .Where(item => item.RetainedMailboxMessageId == row.Id)
                .Select(item => new RetainedMailSearchMatch(
                    MailSearchMatchKind.AttachmentFileName,
                    item.FileName,
                    item.Ordinal)));
            found.AddRange(contentMatches
                .Where(item => item.ExternalReceiptToken == row.ExternalReceiptToken)
                .Select(item => new RetainedMailSearchMatch(
                    MailSearchMatchKind.AttachmentContent,
                    item.AttachmentFileName,
                    item.AttachmentOrdinal)));
            return row with { SearchMatches = found.Distinct().ToArray() };
        }).ToList();
    }
}
