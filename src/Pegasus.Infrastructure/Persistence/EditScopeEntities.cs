namespace Pegasus.Infrastructure.Persistence;

/// <summary>
/// One active staff edit claim for one typed mutable record. Rows are removed
/// as the owning mutation commits or the editor cancels; expired rows are
/// treated as unheld and replaced by a later claim.
/// </summary>
internal sealed class EditScopeEntity
{
    public required string ScopeKind { get; set; }
    public Guid RecordId { get; set; }
    public required string HolderKind { get; set; }
    public required string Holder { get; set; }
    public required string TokenHash { get; set; }

    /// <summary>
    /// The token itself, retained as the Case lease retains its own, so the holder's own claim
    /// resumes it and a replayed claim returns it. Only a token the retained hash
    /// proves is ever handed back.
    /// </summary>
    public string? Token { get; set; }

    /// <summary>The details of the claim that last issued or resumed the scope, which a replay repeats.</summary>
    public string? ClaimRequestHash { get; set; }
    public long ExpectedVersion { get; set; }
    public long Generation { get; set; }
    public DateTimeOffset ExpiresAtUtc { get; set; }

    /// <summary>
    /// The version the last write of the holder's connector left, while the scope stands, as a
    /// Case lease keeps its own (<see cref="CaseWorkflowEntity.EditLeaseConnectorVersion"/>).
    /// </summary>
    public long? ConnectorVersion { get; set; }

    /// <summary>The scope the current write proved is being used through the holder's connector. Not stored.</summary>
    internal bool ProvenViaConnector { get; set; }

    // The one request to edit against the scope, as a Case lease holds its own
    // (CaseWorkflowEntity): who asked, the holder they asked, and the answer, null
    // while unanswered. It lives and dies with the row, so it never outlives the
    // scope, and a claim that does not resume the holder's own scope clears it.
    public Guid? EditRequestId { get; set; }
    public string? EditRequesterKind { get; set; }
    public string? EditRequester { get; set; }
    public string? EditRequestHolder { get; set; }
    public string? EditRequestOperationKey { get; set; }
    public DateTimeOffset? EditRequestedAtUtc { get; set; }
    public string? EditRequestAnswer { get; set; }
}
