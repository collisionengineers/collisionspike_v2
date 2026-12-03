namespace Pegasus.Core.WhatsApp;

/// <summary>The two Case parties a chat's contact can fill.</summary>
public enum WhatsAppPartyRole
{
    ClaimSource,
    Repairer
}

/// <summary>
/// The confirmed contacts of the chats a Case's standing messages came from,
/// for each party the Case holds nothing for. A role the Case already holds a
/// value for, or one staff emptied, has no contact here.
/// </summary>
public sealed record WhatsAppPartyEvidence(
    Guid CaseId,
    IReadOnlyList<Guid> ClaimSourceIds,
    IReadOnlyList<Guid> RepairerIds);

/// <summary>One empty party of a Case, and the contact that fills it.</summary>
public sealed record WhatsAppPartyFill(Guid CaseId, WhatsAppPartyRole Role, Guid OrganizationId);

/// <summary>
/// When a chat's contact fills a Case's party. A Case's empty Claim Source or
/// Repairer is filled from the one Claim Source or Repairer contact confirmed
/// for the chats its standing WhatsApp messages came from; two different
/// contacts of one type leave that party empty for staff, a Principal fills
/// nothing, and a party the Case holds anything for, or staff cleared, is
/// never changed.
/// </summary>
public static class WhatsAppPartyFillPolicy
{
    public const string PolicyKey = "whatsapp-party-enrichment";
    public const int PolicyVersion = 1;

    /// <summary>The Automation actor the fill is recorded as.</summary>
    public const string RecorderId = "whatsapp-party-fill";

    /// <summary>What the filled values record as their source.</summary>
    public const string SourceLabel = "WhatsApp chat contact";

    public static IReadOnlyList<WhatsAppPartyFill> Decide(WhatsAppPartyEvidence evidence)
    {
        ArgumentNullException.ThrowIfNull(evidence);
        var fills = new List<WhatsAppPartyFill>();
        Add(fills, evidence.CaseId, WhatsAppPartyRole.ClaimSource, evidence.ClaimSourceIds);
        Add(fills, evidence.CaseId, WhatsAppPartyRole.Repairer, evidence.RepairerIds);
        return fills;
    }

    private static void Add(
        List<WhatsAppPartyFill> fills,
        Guid caseId,
        WhatsAppPartyRole role,
        IReadOnlyList<Guid> organizationIds)
    {
        var distinct = organizationIds.Distinct().ToArray();
        if (distinct.Length == 1)
        {
            fills.Add(new(caseId, role, distinct[0]));
        }
    }
}

/// <summary>Where the party fill resumes, so a Case that never fills cannot hold the front of the queue.</summary>
public sealed class WhatsAppPartyFillCursor
{
    public Guid? After { get; set; }
}

public sealed record WhatsAppPartyFillSummary(int Read, int Filled);

/// <summary>What the party fill reads and writes.</summary>
public interface IWhatsAppPartyFillStore
{
    /// <summary>
    /// The next open Cases after <paramref name="afterCaseId"/>, by id, that
    /// have a standing WhatsApp message from a chat with a confirmed active
    /// Claim Source or Repairer contact.
    /// </summary>
    Task<IReadOnlyList<Guid>> ListCasesAsync(Guid? afterCaseId, int maximum, CancellationToken cancellationToken);

    /// <summary>The Case's evidence, or null when it is gone, archived or closed.</summary>
    Task<WhatsAppPartyEvidence?> ReadEvidenceAsync(Guid caseId, CancellationToken cancellationToken);

    /// <summary>
    /// Fills the party when it is still empty, the Case still open and the
    /// contact still active; false when nothing was written.
    /// </summary>
    Task<bool> FillAsync(WhatsAppPartyFill fill, DateTimeOffset nowUtc, CancellationToken cancellationToken);
}

/// <summary>
/// Fills the empty Claim Source or Repairer of the Cases a few WhatsApp chats'
/// messages stand linked to, from those chats' confirmed contacts. It reads a
/// few Cases each tick and resumes where it stopped.
/// </summary>
public sealed class FillCasePartiesFromWhatsApp(
    IWhatsAppPartyFillStore store,
    WhatsAppPartyFillCursor cursor,
    TimeProvider timeProvider)
{
    public async Task<WhatsAppPartyFillSummary> ExecuteAsync(int maximumCases, CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maximumCases);
        var page = await store.ListCasesAsync(cursor.After, maximumCases, cancellationToken);
        var filled = 0;
        foreach (var caseId in page)
        {
            var evidence = await store.ReadEvidenceAsync(caseId, cancellationToken);
            if (evidence is null)
            {
                continue;
            }

            foreach (var fill in WhatsAppPartyFillPolicy.Decide(evidence))
            {
                if (await store.FillAsync(fill, timeProvider.GetUtcNow(), cancellationToken))
                {
                    filled++;
                }
            }
        }

        // A short page is the end of the queue: the next tick starts again.
        cursor.After = page.Count < maximumCases ? null : page[^1];
        return new(page.Count, filled);
    }
}
