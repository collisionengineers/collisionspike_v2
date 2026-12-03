using Pegasus.Core.Identity;
using Pegasus.Core.Workflow;

namespace Pegasus.Core.Tests.Workflow;

public sealed class CaseEditAuthorityTests
{
    private static readonly Guid CaseId = Guid.Parse("2f1c1d9e-1f4a-4f22-9a5c-2c8d3f6b7a10");
    private static readonly DateTimeOffset Now =
        new(2031, 5, 6, 10, 30, 0, TimeSpan.Zero);
    private const string Holder = "6f0c2c9a-33b1-4f5d-8a2e-9b7c1d4e5f60";
    private static readonly ActionActor HolderActor =
        ActionActor.Staff(Guid.Parse(Holder), [StaffRole.User]);

    [Fact]
    public void StaleVersionIsRefusedBeforeAnyLeaseQuestionIsAsked()
    {
        var exception = Assert.Throws<CaseVersionConflictException>(() =>
            CaseEditAuthority.RequireVersion(CaseId, caseVersion: 8, expectedVersion: 7));

        Assert.Equal(CaseId, exception.CaseId);
        Assert.Equal(7, exception.ExpectedVersion);
        Assert.Equal(8, exception.ActualVersion);
    }

    /// <summary>
    /// Editing never expires while the page is open (operator, 6 October 2026): a holder whose
    /// lease lapsed while nobody claimed the Case still presents the retained token, and carries
    /// on, staff or the Automation Actor alike (operator, 7 October 2026). A token that no longer
    /// matches (a colleague claimed the lapsed Case) has no edit authority.
    /// </summary>
    [Fact]
    public void AHoldersLapsedLeaseNobodyClaimedCarriesOn()
    {
        Require(leaseExpiresAtUtc: Now);
        Require(leaseExpiresAtUtc: Now.AddDays(-1));

        var automation = ActionActor.Automation("pegasus-automation");
        Require(
            actor: automation,
            retainedLeaseHolderKind: ActorKind.Automation,
            retainedLeaseHolder: automation.SubjectId,
            leaseExpiresAtUtc: Now);

        var expired = Assert.Throws<CaseEditLeaseExpiredException>(() =>
            Require(leaseExpiresAtUtc: Now, presentedTokenMatchesRetainedHash: false));
        Assert.Equal(CaseId, expired.CaseId);
        Assert.Equal(4, expired.CaseVersion);
        Assert.Throws<CaseEditLeaseExpiredException>(() =>
            Require(leaseExpiresAtUtc: Now, retainedLeaseHolder: Guid.NewGuid().ToString("D")));
        Assert.Throws<CaseEditLeaseExpiredException>(() =>
            Require(
                actor: automation,
                retainedLeaseHolderKind: ActorKind.Automation,
                retainedLeaseHolder: automation.SubjectId,
                leaseExpiresAtUtc: Now,
                presentedTokenMatchesRetainedHash: false));
    }

    /// <summary>
    /// A record edit scope (an Image Intake record or a Triage Case) keeps the immediate takeover:
    /// a staff-held scope may be taken over by a colleague or the
    /// Automation Actor (operator, 7 October 2026), and a scope the Automation Actor holds by a
    /// member of staff only (operator, 15 and 16 October 2026). A scope retained without a kind
    /// belongs to nobody, and an actor without the casework right takes nothing over.
    /// </summary>
    [Fact]
    public void ARecordScopeIsStillTakenOverAtOnceByStaffAndAStaffScopeByTheActor()
    {
        var colleague = ActionActor.Staff(Guid.NewGuid(), [StaffRole.User]);
        var automation = ActionActor.Automation("pegasus-automation");
        var systemWorker = ActionActor.SystemWorker("case-worker");
        var principal = ActionActor.Principal(Guid.NewGuid());

        Assert.True(CaseEditAuthority.CanTakeOverRecordScope(ActorKind.Staff, colleague));
        Assert.True(CaseEditAuthority.CanTakeOverRecordScope(ActorKind.Staff, automation));
        Assert.True(CaseEditAuthority.CanTakeOverRecordScope(ActorKind.Automation, colleague));

        Assert.False(CaseEditAuthority.CanTakeOverRecordScope(ActorKind.Automation, automation));
        Assert.False(CaseEditAuthority.CanTakeOverRecordScope(null, colleague));
        Assert.False(CaseEditAuthority.CanTakeOverRecordScope(null, automation));
        foreach (ActorKind? holderKind in new ActorKind?[] { ActorKind.Staff, ActorKind.Automation, null })
        {
            Assert.False(CaseEditAuthority.CanTakeOverRecordScope(holderKind, systemWorker));
            Assert.False(CaseEditAuthority.CanTakeOverRecordScope(holderKind, principal));
        }
    }

    /// <summary>
    /// Every staff write ends its lease or replaces its token (a session save), so a token
    /// that still matches proves only system work moved the Case since the page read it: the write
    /// is accepted from that older version. A version from the future is refused.
    /// </summary>
    [Fact]
    public void UnderAProvenLeaseAVersionMovedOnlyBySystemWorkIsAccepted()
    {
        CaseEditAuthority.RequireVersionUnderLease(CaseId, caseVersion: 9, expectedVersion: 9);
        CaseEditAuthority.RequireVersionUnderLease(CaseId, caseVersion: 9, expectedVersion: 7);

        var exception = Assert.Throws<CaseVersionConflictException>(() =>
            CaseEditAuthority.RequireVersionUnderLease(CaseId, caseVersion: 9, expectedVersion: 10));
        Assert.Equal(10, exception.ExpectedVersion);
        Assert.Equal(9, exception.ActualVersion);
    }

    /// <summary>
    /// A staff write ends the lease it was made under, unless it is a Case save that carries the
    /// holder's session on (<see cref="CaseEditAuthority.WriteContinuesSession"/>), which keeps
    /// the lease and replaces its token instead.
    /// </summary>
    [Fact]
    public void AStaffWriteEndsItsLease() =>
        Assert.True(CaseEditAuthority.WriteEndsLease(ActorKind.Staff, keepsLease: false, viaConnector: false));

    /// <summary>
    /// Only a member of staff's own session save carries the session on, and only while the Case
    /// stays editable: the Automation Actor's lease already
    /// stands across its writes with one token, a save that did not ask ends the lease, and a
    /// write that leaves the Case terminal ends it as any other does.
    /// </summary>
    [Theory]
    [InlineData(ActorKind.Staff, true, false, true)]
    [InlineData(ActorKind.Automation, true, false, false)]
    [InlineData(ActorKind.Staff, false, false, false)]
    [InlineData(ActorKind.Staff, true, true, false)]
    [InlineData(null, true, false, false)]
    public void OnlyAStaffSessionSaveThatLeavesTheCaseEditableContinuesTheSession(
        ActorKind? retainedLeaseHolderKind,
        bool continuesSession,
        bool leavesCaseTerminal,
        bool expected) =>
        Assert.Equal(
            expected,
            CaseEditAuthority.WriteContinuesSession(retainedLeaseHolderKind, continuesSession, leavesCaseTerminal));

    /// <summary>
    /// The Automation Actor's write keeps its lease until pegasus_edit_end releases it (operator,
    /// 8 October 2026).
    /// </summary>
    [Fact]
    public void AnAutomationWriteKeepsItsLease()
    {
        Assert.False(CaseEditAuthority.WriteEndsLease(ActorKind.Automation, keepsLease: false, viaConnector: false));
        Assert.False(CaseEditAuthority.WriteEndsLease(ActorKind.Automation, keepsLease: true, viaConnector: false));
    }

    /// <summary>
    /// A connector's write keeps the lease of the person it acts as: one lease stands across its
    /// writes until pegasus_edit_end releases it or it expires.
    /// </summary>
    [Fact]
    public void AConnectorsWriteKeepsItsPersonsLease()
    {
        Assert.False(CaseEditAuthority.WriteEndsLease(ActorKind.Staff, keepsLease: false, viaConnector: true));
        Assert.False(CaseEditAuthority.WriteEndsLease(ActorKind.Staff, keepsLease: true, viaConnector: true));
    }

    /// <summary>
    /// A Glass's return landing its estimate under the staff member's own session keeps their
    /// lease (operator, 6 October 2026).
    /// </summary>
    [Fact]
    public void AWriteThatKeepsTheLeaseLeavesAStaffLeaseStanding() =>
        Assert.False(CaseEditAuthority.WriteEndsLease(ActorKind.Staff, keepsLease: true, viaConnector: false));

    /// <summary>
    /// A lease lasts five minutes, and a record edit scope lasts as long as a Case lease.
    /// </summary>
    [Fact]
    public void ALeaseLastsFiveMinutes()
    {
        Assert.Equal(TimeSpan.FromMinutes(5), CaseEditAuthority.LeaseDuration);
        Assert.Equal(CaseEditAuthority.LeaseDuration, EditScopeAuthority.Duration);
    }

    [Fact]
    public void MissingPresentedTokenRetainedHashOrHolderIsRefusedAsHavingNoEditAuthority()
    {
        Assert.Throws<CaseEditLeaseExpiredException>(() =>
            Require(presentedLeaseToken: "   "));
        Assert.Throws<CaseEditLeaseExpiredException>(() =>
            Require(hasRetainedLeaseTokenHash: false));
        Assert.Throws<CaseEditLeaseExpiredException>(() =>
            Require(retainedLeaseHolder: null));
    }

    [Fact]
    public void WrongHolderIsRefusedEvenWhenTheTokenMatches()
    {
        var exception = Assert.Throws<CaseEditLeaseConflictException>(() =>
            Require(retainedLeaseHolder: Guid.NewGuid().ToString("D")));

        Assert.Equal(CaseId, exception.CaseId);
        Assert.Equal(4, exception.CaseVersion);
    }

    /// <summary>
    /// A holder is an actor identity, kind and subject together. The Automation
    /// Actor presenting the live token under the same subject text as the staff holder is a
    /// competitor, and so is a staff account under an Automation holder's subject.
    /// </summary>
    [Fact]
    public void TheSameSubjectUnderADifferentActorKindIsRefusedEvenWhenTheTokenMatches()
    {
        Assert.Throws<CaseEditLeaseConflictException>(() =>
            Require(actor: ActionActor.Automation(Holder)));
        Assert.Throws<CaseEditLeaseConflictException>(() =>
            Require(
                actor: HolderActor,
                retainedLeaseHolderKind: ActorKind.Automation));

        var automation = ActionActor.Automation("pegasus-automation");
        Require(
            actor: automation,
            retainedLeaseHolderKind: ActorKind.Automation,
            retainedLeaseHolder: automation.SubjectId);
    }

    /// <summary>
    /// A lease retained before the holder's kind was recorded belongs to nobody: it is still
    /// held, so it is not expired, but no actor of any kind can use it.
    /// </summary>
    [Fact]
    public void AHolderRetainedWithoutAKindIsNobodysUntilItExpires()
    {
        Assert.Throws<CaseEditLeaseConflictException>(() =>
            Require(retainedLeaseHolderKind: null));
        Assert.False(CaseEditAuthority.IsHolder(null, Holder, HolderActor));
        Assert.False(CaseEditAuthority.IsHolder(null, Holder, ActionActor.Automation(Holder)));
    }

    [Fact]
    public void OnlyTheExactKindAndSubjectIsTheHolder()
    {
        Assert.True(CaseEditAuthority.IsHolder(ActorKind.Staff, Holder, HolderActor));
        Assert.False(CaseEditAuthority.IsHolder(ActorKind.Automation, Holder, HolderActor));
        Assert.False(CaseEditAuthority.IsHolder(
            ActorKind.Staff,
            Guid.NewGuid().ToString("D"),
            HolderActor));
        Assert.False(CaseEditAuthority.IsHolder(ActorKind.Staff, null, HolderActor));
        Assert.False(CaseEditAuthority.IsHolder(ActorKind.Staff, " ", HolderActor));
        Assert.True(CaseEditAuthority.IsHolder(
            ActorKind.Automation,
            "pegasus-automation",
            ActionActor.Automation("pegasus-automation")));
    }

    [Fact]
    public void UnprovableTokenIsRefusedEvenForTheHolder()
    {
        var exception = Assert.Throws<CaseEditLeaseConflictException>(() =>
            Require(presentedTokenMatchesRetainedHash: false));

        Assert.Equal(CaseId, exception.CaseId);
    }

    [Fact]
    public void HolderPresentingTheLiveTokenAtTheLoadedVersionIsAllowed()
    {
        CaseEditAuthority.RequireVersion(CaseId, caseVersion: 4, expectedVersion: 4);
        Require();
    }

    [Fact]
    public void AnExpiryInThePastIsNotHeldAndAnExpiryInTheFutureIs()
    {
        Assert.False(CaseEditAuthority.IsHeld(null, Now));
        Assert.False(CaseEditAuthority.IsHeld(Now.AddMinutes(-1), Now));
        Assert.False(CaseEditAuthority.IsHeld(Now, Now));
        Assert.True(CaseEditAuthority.IsHeld(Now.AddMinutes(1), Now));
    }

    /// <summary>
    /// The holder is the staff member, not the window: only their own live lease is resumed, and
    /// a colleague's, an expired one, or one whose kind was never recorded is not theirs to resume.
    /// The Automation Actor never resumes, even its own lease: each session claims and fails closed.
    /// </summary>
    [Fact]
    public void OnlyTheHoldersOwnLiveLeaseIsResumed()
    {
        var live = Now.AddMinutes(3);

        Assert.True(CaseEditAuthority.CanResume(ActorKind.Staff, Holder, live, HolderActor, Now));
        Assert.False(CaseEditAuthority.CanResume(ActorKind.Staff, Holder, Now, HolderActor, Now));
        Assert.False(CaseEditAuthority.CanResume(ActorKind.Staff, Holder, null, HolderActor, Now));
        Assert.False(CaseEditAuthority.CanResume(
            ActorKind.Staff,
            Guid.NewGuid().ToString("D"),
            live,
            HolderActor,
            Now));
        Assert.False(CaseEditAuthority.CanResume(null, Holder, live, HolderActor, Now));
        Assert.False(CaseEditAuthority.CanResume(
            ActorKind.Staff,
            Holder,
            live,
            ActionActor.Automation(Holder),
            Now));
        Assert.False(CaseEditAuthority.CanResume(
            ActorKind.Automation,
            "pegasus-automation",
            live,
            ActionActor.Automation("pegasus-automation"),
            Now));
    }

    [Fact]
    public void TheIssuedTokenLengthIsTheOneContractEveryValidatorShares() =>
        Assert.Equal(64, CaseEditAuthority.LeaseTokenLength);

    [Fact]
    public async Task TheHolderIsDisclosedByStaffAccountNameAndNeverByItsIdentifier()
    {
        var staffId = Guid.NewGuid();
        var accounts = new StubStaffAccounts(staffId, "r.hughes");
        var viewer = ActionActor.Staff(Guid.NewGuid(), [StaffRole.User]);

        var holder = await new DescribeCaseEditAuthorityHolder(accounts).ExecuteAsync(
            ActorKind.Staff,
            staffId.ToString("D"),
            viewer,
            default);

        Assert.Equal("r.hughes", holder.DisplayName);
        Assert.Equal(staffId, accounts.Requested);
    }

    [Fact]
    public async Task AnUnresolvableHolderIsDescribedWithoutAnIdentifier()
    {
        var accounts = new StubStaffAccounts(Guid.NewGuid(), "r.hughes");
        var viewer = ActionActor.Staff(Guid.NewGuid(), [StaffRole.User]);
        var describe = new DescribeCaseEditAuthorityHolder(accounts);

        Assert.Null((await describe.ExecuteAsync(
            ActorKind.Staff,
            Guid.NewGuid().ToString("D"),
            viewer,
            default)).DisplayName);
        Assert.Null((await describe.ExecuteAsync(
            ActorKind.Staff,
            "automation",
            viewer,
            default)).DisplayName);
        Assert.Null((await describe.ExecuteAsync(
            ActorKind.Staff,
            Guid.Empty.ToString("D"),
            viewer,
            default)).DisplayName);
    }

    /// <summary>
    /// The architecture (docs/architecture.md) keeps the Automation Actor attributable without impersonating staff, so the two
    /// unresolvable cases must stay apart. The retained kind decides, never the shape
    /// of the subject — a GUID-shaped Automation subject is still the Automation Actor, and a
    /// staff GUID with no account behind it is still a member of staff.
    /// </summary>
    [Fact]
    public async Task TheAutomationHolderIsNotDescribedAsAMemberOfStaff()
    {
        var accounts = new StubStaffAccounts(Guid.NewGuid(), "r.hughes");
        var viewer = ActionActor.Staff(Guid.NewGuid(), [StaffRole.User]);
        var describe = new DescribeCaseEditAuthorityHolder(accounts);

        var automation = await describe.ExecuteAsync(
            ActorKind.Automation,
            ActionActor.Automation("pegasus-automation").SubjectId,
            viewer,
            default);
        Assert.True(automation.IsAutomation);
        Assert.Null(automation.DisplayName);

        var guidShapedAutomation = await describe.ExecuteAsync(
            ActorKind.Automation,
            accounts.KnownStaffId.ToString("D"),
            viewer,
            default);
        Assert.True(guidShapedAutomation.IsAutomation);
        Assert.Null(guidShapedAutomation.DisplayName);
        Assert.Null(accounts.Requested);

        var unresolvedStaff = await describe.ExecuteAsync(
            ActorKind.Staff,
            Guid.NewGuid().ToString("D"),
            viewer,
            default);
        Assert.False(unresolvedStaff.IsAutomation);
        Assert.Null(unresolvedStaff.DisplayName);

        var namedStaff = await describe.ExecuteAsync(
            ActorKind.Staff,
            accounts.KnownStaffId.ToString("D"),
            viewer,
            default);
        Assert.False(namedStaff.IsAutomation);
        Assert.Equal("r.hughes", namedStaff.DisplayName);
    }

    [Fact]
    public async Task AHolderWithoutARetainedKindIsDescribedWithoutAnIdentifierOrAnAccountRead()
    {
        var accounts = new StubStaffAccounts(Guid.NewGuid(), "r.hughes");
        var viewer = ActionActor.Staff(Guid.NewGuid(), [StaffRole.User]);

        var holder = await new DescribeCaseEditAuthorityHolder(accounts).ExecuteAsync(
            null,
            accounts.KnownStaffId.ToString("D"),
            viewer,
            default);

        Assert.False(holder.IsAutomation);
        Assert.Null(holder.DisplayName);
        Assert.Null(accounts.Requested);
    }

    /// <summary>
    /// The takeover history line names the previous holder by the one rule the holder chip uses:
    /// AI for the Automation Actor, the staff account name, and otherwise another member of
    /// staff, never the subject identifier.
    /// </summary>
    [Fact]
    public async Task TheTakeoverHistoryLineNeverNamesAHolderByItsIdentifier()
    {
        var staffId = Guid.NewGuid();
        var unresolvable = Guid.NewGuid().ToString("D");
        Task<string?> AccountName(Guid id, CancellationToken _) =>
            Task.FromResult(id == staffId ? "r.hughes" : null);

        Assert.Equal(
            "Edit lease taken over from r.hughes.",
            (await CaseEditAuthorityHolder.ResolveAsync(
                ActorKind.Staff, staffId.ToString("D"), AccountName, default)).TakeOverHistoryReason);
        Assert.Equal(
            "Edit lease taken over from AI.",
            (await CaseEditAuthorityHolder.ResolveAsync(
                ActorKind.Automation, staffId.ToString("D"), AccountName, default)).TakeOverHistoryReason);
        foreach (var (kind, subject) in new (ActorKind?, string)[]
        {
            (ActorKind.Staff, unresolvable),
            (ActorKind.Staff, "automation"),
            (null, staffId.ToString("D"))
        })
        {
            var reason = (await CaseEditAuthorityHolder.ResolveAsync(
                kind, subject, AccountName, default)).TakeOverHistoryReason;
            Assert.Equal("Edit lease taken over from another member of staff.", reason);
            Assert.DoesNotContain(subject, reason, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task DisclosingTheHolderRequiresCaseworkPermissionBeforeAnyAccountIsRead()
    {
        var accounts = new StubStaffAccounts(Guid.NewGuid(), "r.hughes");

        var exception = await Assert.ThrowsAsync<StaffAuthorizationException>(() =>
            new DescribeCaseEditAuthorityHolder(accounts).ExecuteAsync(
                ActorKind.Staff,
                Guid.NewGuid().ToString("D"),
                ActionActor.SystemWorker("case-worker"),
                default));

        Assert.Equal(StaffAccessRight.PerformCasework, exception.Permission);
        Assert.Null(accounts.Requested);
    }

    private sealed class StubStaffAccounts(Guid staffId, string userName) : IStaffAccountQueries
    {
        public Guid KnownStaffId => staffId;

        public Guid? Requested { get; private set; }

        public Task<StaffAccountSummary?> GetAsync(
            Guid requestedStaffId,
            CancellationToken cancellationToken) =>
            throw new NotSupportedException(
                "A holder's name is read through the cached name read.");

        public Task<IReadOnlyDictionary<Guid, string>> GetNamesAsync(
            IReadOnlyCollection<Guid> requestedStaffIds,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Requested = requestedStaffIds.Single();
            return Task.FromResult<IReadOnlyDictionary<Guid, string>>(
                requestedStaffIds.Contains(staffId)
                    ? new Dictionary<Guid, string> { [staffId] = userName }
                    : new Dictionary<Guid, string>());
        }

        public Task<IReadOnlyList<StaffAccountSummary>> GetManyAsync(
            IReadOnlyCollection<Guid> staffIds,
            CancellationToken cancellationToken) =>
            throw new NotSupportedException(
                "Disclosing one holder must not enumerate the staff directory.");

        public Task<StaffAccountQuerySlice> ListAsync(
            int offset,
            int limit,
            CancellationToken cancellationToken) =>
            throw new NotSupportedException(
                "Disclosing one holder must not enumerate the staff directory.");

        public Task<SignOffSignature?> GetSignOffSignatureAsync(Guid staffId, CancellationToken cancellationToken) =>
            throw new NotSupportedException("Not used by these tests.");

        public Task<IReadOnlyList<SignOffEngineerProfile>> ListSignOffEngineersAsync(
            CancellationToken cancellationToken) =>
            throw new NotSupportedException("Not used by these tests.");
    }

    [Fact]
    public void HeartbeatPicksUpTheHoldersLapsedLeaseUntilAnotherClaimsIt()
    {
        RequireHeartbeat(nowUtc: Now.AddMinutes(5).AddTicks(-1));
        RequireHeartbeat(nowUtc: Now.AddMinutes(5));
        RequireHeartbeat(nowUtc: Now.AddDays(1));
        Assert.Throws<CaseEditLeaseExpiredException>(() =>
            RequireHeartbeat(nowUtc: Now.AddDays(1), presentedTokenMatchesRetainedHash: false));
    }

    [Fact]
    public void HeartbeatIsRefusedWithoutATokenAHashOrAHolder()
    {
        Assert.Throws<CaseEditLeaseExpiredException>(() =>
            RequireHeartbeat(presentedLeaseToken: "   "));
        Assert.Throws<CaseEditLeaseExpiredException>(() =>
            RequireHeartbeat(hasRetainedLeaseTokenHash: false));
        Assert.Throws<CaseEditLeaseExpiredException>(() =>
            RequireHeartbeat(retainedLeaseHolder: null));
    }

    [Fact]
    public void HeartbeatIsAConflictAfterATakeoverOrUnderAnotherHolder()
    {
        Assert.Throws<CaseEditLeaseConflictException>(() =>
            RequireHeartbeat(presentedTokenMatchesRetainedHash: false));
        Assert.Throws<CaseEditLeaseConflictException>(() =>
            RequireHeartbeat(retainedLeaseHolder: Guid.NewGuid().ToString("D")));
        Assert.Throws<CaseEditLeaseConflictException>(() =>
            RequireHeartbeat(retainedLeaseHolderKind: ActorKind.Automation));
    }

    /// <summary>
    /// Anyone with the casework right, staff or the Automation Actor, may ask a member of staff
    /// who holds the live lease to hand it over. Nobody asks themself, and
    /// nobody asks the Automation Actor, which has no page to answer on; a lapsed lease is free to
    /// claim, not to ask for.
    /// </summary>
    [Fact]
    public void AnyoneWithCaseworkMayAskAStaffHolderAndNobodyAsksTheAutomationActor()
    {
        var colleague = ActionActor.Staff(Guid.NewGuid(), [StaffRole.User]);
        var automation = ActionActor.Automation("pegasus-automation");
        var live = Now.AddMinutes(4);

        Assert.True(CaseEditAuthority.CanRequest(ActorKind.Staff, Holder, live, colleague, Now));
        Assert.True(CaseEditAuthority.CanRequest(ActorKind.Staff, Holder, live, automation, Now));

        Assert.False(CaseEditAuthority.CanRequest(ActorKind.Staff, Holder, live, HolderActor, Now));
        Assert.False(CaseEditAuthority.CanRequest(ActorKind.Automation, "pegasus-automation", live, colleague, Now));
        Assert.False(CaseEditAuthority.CanRequest(ActorKind.Staff, Holder, Now, colleague, Now));
        Assert.False(CaseEditAuthority.CanRequest(null, Holder, live, colleague, Now));
        Assert.False(CaseEditAuthority.CanRequest(ActorKind.Staff, Holder, live, ActionActor.Principal(Guid.NewGuid()), Now));
        Assert.False(CaseEditAuthority.CanRequest(ActorKind.Staff, Holder, live, ActionActor.SystemWorker("w"), Now));
    }

    /// <summary>
    /// The holder has 45 seconds to answer: inside the window the request
    /// is pending, after it unanswered, and an answer ends both.
    /// </summary>
    [Fact]
    public void ARequestIsPendingForFortyFiveSecondsThenUnanswered()
    {
        Assert.Equal(TimeSpan.FromSeconds(45), CaseEditAuthority.RequestAnswerWindow);

        Assert.True(CaseEditAuthority.IsRequestPending(Now, null, Now.AddSeconds(44)));
        Assert.False(CaseEditAuthority.IsRequestUnanswered(Now, null, Now.AddSeconds(44)));
        Assert.False(CaseEditAuthority.IsRequestPending(Now, null, Now.AddSeconds(45)));
        Assert.True(CaseEditAuthority.IsRequestUnanswered(Now, null, Now.AddSeconds(45)));
        foreach (var answer in Enum.GetValues<CaseEditRequestAnswer>())
        {
            Assert.False(CaseEditAuthority.IsRequestPending(Now, answer, Now));
            Assert.False(CaseEditAuthority.IsRequestUnanswered(Now, answer, Now.AddMinutes(1)));
        }
    }

    /// <summary>
    /// A takeover follows a request: the member of staff who
    /// asked takes the lease once the holder they asked has left the request unanswered through
    /// its window, never after a decline, never while it is still pending, never once the lease
    /// has moved to someone else, and never anyone else's request. A lease the Automation Actor
    /// holds is taken over at once. The Automation Actor takes over nothing.
    /// </summary>
    [Fact]
    public void ATakeoverIsTheRequestersOwnAfterAnUnansweredRequestAndNeverTheAutomationActors()
    {
        var requester = ActionActor.Staff(Guid.NewGuid(), [StaffRole.User]);
        var other = ActionActor.Staff(Guid.NewGuid(), [StaffRole.Engineer]);
        var automation = ActionActor.Automation("pegasus-automation");
        var live = Now.AddMinutes(4);
        var unanswered = new CaseEditRequestSnapshot(
            Guid.NewGuid(), ActorKind.Staff, requester.SubjectId, Holder, Now.AddSeconds(-45), null);

        Assert.True(CaseEditAuthority.CanTakeOver(ActorKind.Staff, Holder, live, requester, unanswered, Now));
        Assert.True(CaseEditAuthority.CanTakeOver(ActorKind.Automation, "pegasus-automation", live, requester, null, Now));

        Assert.False(CaseEditAuthority.CanTakeOver(ActorKind.Staff, Holder, live, requester, null, Now));
        Assert.False(CaseEditAuthority.CanTakeOver(ActorKind.Staff, Holder, live, other, unanswered, Now));
        Assert.False(CaseEditAuthority.CanTakeOver(
            ActorKind.Staff, Holder, live, requester, unanswered with { RequestedAtUtc = Now.AddSeconds(-44) }, Now));
        Assert.False(CaseEditAuthority.CanTakeOver(
            ActorKind.Staff, Holder, live, requester, unanswered with { Answer = CaseEditRequestAnswer.Declined }, Now));
        Assert.False(CaseEditAuthority.CanTakeOver(
            ActorKind.Staff, other.SubjectId, live, requester, unanswered, Now));
        Assert.False(CaseEditAuthority.CanTakeOver(ActorKind.Staff, Holder, Now, requester, unanswered, Now));
        var automationAsked = unanswered with { RequesterKind = ActorKind.Automation, Requester = automation.SubjectId };
        Assert.False(CaseEditAuthority.CanTakeOver(ActorKind.Staff, Holder, live, automation, automationAsked, Now));
        Assert.False(CaseEditAuthority.CanTakeOver(ActorKind.Automation, "other-session", live, automation, null, Now));
        Assert.False(CaseEditAuthority.CanTakeOver(
            ActorKind.Staff, Holder, live, ActionActor.Principal(Guid.NewGuid()), unanswered, Now));
    }

    /// <summary>
    /// Only the member of staff the request was addressed to answers it, while it is unanswered;
    /// the lease itself is proven separately by their token.
    /// </summary>
    [Fact]
    public void OnlyTheHolderAskedAnswersAnUnansweredRequest()
    {
        var requester = ActionActor.Staff(Guid.NewGuid(), [StaffRole.User]);
        var request = new CaseEditRequestSnapshot(
            Guid.NewGuid(), ActorKind.Staff, requester.SubjectId, Holder, Now, null);

        Assert.True(CaseEditAuthority.CanAnswer(request, ActorKind.Staff, Holder, HolderActor));
        Assert.True(CaseEditAuthority.IsRequester(request, requester));

        Assert.False(CaseEditAuthority.CanAnswer(request, ActorKind.Staff, Holder, requester));
        Assert.False(CaseEditAuthority.CanAnswer(request, ActorKind.Staff, requester.SubjectId, HolderActor));
        Assert.False(CaseEditAuthority.CanAnswer(
            request with { Answer = CaseEditRequestAnswer.Accepted }, ActorKind.Staff, Holder, HolderActor));
        Assert.False(CaseEditAuthority.CanAnswer(request, ActorKind.Automation, Holder, HolderActor));
        Assert.False(CaseEditAuthority.IsRequester(request, HolderActor));
        Assert.False(CaseEditAuthority.IsRequester(
            request, ActionActor.Automation(requester.SubjectId)));
    }

    /// <summary>
    /// The hand-over history line names the requester by the holder rule: the account name, AI, or another member of staff, never an identifier.
    /// </summary>
    [Fact]
    public void TheHandOverHistoryLineNamesTheRequesterByTheHolderRule()
    {
        Assert.Equal(
            "Edit lease handed over to r.hughes at their request.",
            new CaseEditAuthorityHolder("r.hughes").HandOverHistoryReason);
        Assert.Equal(
            "Edit lease handed over to AI at their request.",
            CaseEditAuthorityHolder.Automation.HandOverHistoryReason);
        Assert.Equal(
            "Edit lease handed over to another member of staff at their request.",
            CaseEditAuthorityHolder.Unnamed.HandOverHistoryReason);
    }

    private static void RequireHeartbeat(
        string? presentedLeaseToken = "a-live-token",
        ActorKind? retainedLeaseHolderKind = ActorKind.Staff,
        string? retainedLeaseHolder = Holder,
        bool hasRetainedLeaseTokenHash = true,
        bool presentedTokenMatchesRetainedHash = true,
        DateTimeOffset? leaseExpiresAtUtc = null,
        DateTimeOffset? nowUtc = null) =>
        CaseEditAuthority.RequireHeartbeat(
            CaseId,
            caseVersion: 4,
            HolderActor,
            presentedLeaseToken,
            retainedLeaseHolderKind,
            retainedLeaseHolder,
            hasRetainedLeaseTokenHash,
            leaseExpiresAtUtc ?? Now.AddMinutes(5),
            presentedTokenMatchesRetainedHash,
            nowUtc ?? Now);

    private static void Require(
        string? presentedLeaseToken = "a-live-token",
        ActorKind? retainedLeaseHolderKind = ActorKind.Staff,
        string? retainedLeaseHolder = Holder,
        bool hasRetainedLeaseTokenHash = true,
        DateTimeOffset? leaseExpiresAtUtc = null,
        bool presentedTokenMatchesRetainedHash = true,
        ActionActor? actor = null) =>
        CaseEditAuthority.RequireLease(
            CaseId,
            caseVersion: 4,
            actor ?? HolderActor,
            presentedLeaseToken,
            retainedLeaseHolderKind,
            retainedLeaseHolder,
            hasRetainedLeaseTokenHash,
            leaseExpiresAtUtc ?? Now.AddMinutes(5),
            presentedTokenMatchesRetainedHash,
            Now);
}
