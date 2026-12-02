using Pegasus.Core.Cases;
using Pegasus.Core.Identity;
using Pegasus.Core.Lifecycle;
using Pegasus.Core.Workflow;

namespace Pegasus.Core.Tests.Lifecycle;

/// <summary>
/// Report sent and queries (docs/product/cases.md): a query is
/// a record on the Case, raised by a post-report e-mail joining a Report sent
/// Case or logged by staff, and the Query stage follows the open-query mark.
/// </summary>
public sealed class CaseQueryRulesTests
{
    private static readonly Guid CaseId = Guid.NewGuid();

    [Theory]
    [InlineData("report-sent-query", true, true, false, true)]
    [InlineData("report-sent-already-open", true, true, true, false)]
    [InlineData("report-sent-ordinary-mail", true, false, false, false)]
    [InlineData("report-not-sent", false, true, false, false)]
    public void AQueryMessageRaisesAQueryOnlyOnceTheReportIsSent(
        string name,
        bool reportIsSent,
        bool isQuery,
        bool alreadyOpenForMessage,
        bool expected)
    {
        Assert.NotEmpty(name);
        Assert.Equal(expected, CaseQueryRules.OpensOnMailJoined(reportIsSent, isQuery, alreadyOpenForMessage));
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(false, false)]
    public void AMessageLeavingWithdrawsOnlyTheOpenQueryItRaised(bool openForMessage, bool expected) =>
        Assert.Equal(expected, CaseQueryRules.WithdrawsOnMailLeft(openForMessage));

    [Theory]
    [InlineData("flagged-open", true, true, true)]
    [InlineData("flagged-nothing-open", true, false, false)]
    [InlineData("unflagged-open", false, true, false)]
    public void OnlyAFlaggedReplyResolvesTheOpenQueries(string name, bool flagged, bool hasOpenQuery, bool expected)
    {
        Assert.NotEmpty(name);
        Assert.Equal(expected, CaseQueryRules.ResolvesOnObservedReply(flagged, hasOpenQuery));
    }

    [Theory]
    [InlineData("report-sent-open", CaseLifecycleState.ReportSent, true, true)]
    [InlineData("with-engineer-open", CaseLifecycleState.ReportPreparation, true, true)]
    [InlineData("held-open", CaseLifecycleState.Held, true, true)]
    [InlineData("report-sent-none", CaseLifecycleState.ReportSent, false, false)]
    [InlineData("cancelled-open", CaseLifecycleState.PrincipalCancelled, true, false)]
    public void TheQueryStageIsAnyOpenCaseWithAnOpenQuery(string name, CaseLifecycleState state, bool hasOpenQuery, bool expected)
    {
        Assert.NotEmpty(name);
        Assert.Equal(expected, CaseQueryRules.IsQueryStage(state, hasOpenQuery));
    }

    [Theory]
    [InlineData("report-sent", CaseLifecycleState.ReportSent, false, true)]
    [InlineData("report-sent-archived", CaseLifecycleState.ReportSent, true, false)]
    [InlineData("with-engineer", CaseLifecycleState.ReportPreparation, false, false)]
    [InlineData("review", CaseLifecycleState.Review, false, false)]
    public void AQueryIsLoggedOnlyOnceTheReportIsSent(string name, CaseLifecycleState state, bool archived, bool expected)
    {
        Assert.NotEmpty(name);
        Assert.Equal(expected, CaseQueryRules.CanOpen(Workflow(state, hasOpenQuery: false, archived)));
    }

    /// <summary>
    /// Operator, 5 November 2026 (replacing 13 October 2026): the Inspection
    /// report's send moves an Inspection + Audit Case with no Audit to Report
    /// sent, so no With Engineer Case is a query window, whatever Sent evidence
    /// it holds (after Return to Engineer or Create audit).
    /// </summary>
    [Theory]
    [InlineData("inspection-audit-no-audit", CaseType.InspectionAndAudit, false)]
    [InlineData("inspection-audit-with-audit", CaseType.InspectionAndAudit, true)]
    [InlineData("inspection", CaseType.Inspection, false)]
    public void AQueryIsNotLoggedWithEngineerWhateverSentEvidenceItHolds(
        string name,
        CaseType caseType,
        bool hasAudit)
    {
        Assert.NotEmpty(name);
        var workflow = Workflow(CaseLifecycleState.ReportPreparation, hasOpenQuery: false) with
        {
            CaseType = caseType,
            Identity = new(CaseId, "QDOS", 2026, 1, "QDOS260001", hasAudit ? "a.QDOS260001" : null),
            ReportSentEvidence = SentEvidence()
        };

        Assert.False(CaseQueryRules.CanOpen(workflow));
    }

    private static ApprovedMailboxReportSentEvidence SentEvidence() => new(
        Guid.Parse("3e4f5a6b-7c8d-4e9f-a0b1-c2d3e4f5a6b7"),
        "reports@example.test",
        "sent-items",
        "item-1",
        "<message-1@example.test>",
        "conversation-1",
        "chain-1",
        "occurrence-1",
        new string('a', 64),
        new string('b', 64),
        new DateTimeOffset(2026, 10, 12, 9, 0, 0, TimeSpan.Zero),
        new DateTimeOffset(2026, 10, 12, 9, 5, 0, TimeSpan.Zero),
        ActionActor.SystemWorker("poller"),
        new DateTimeOffset(2026, 10, 12, 9, 5, 0, TimeSpan.Zero),
        ActionActor.SystemWorker("poller"));

    [Theory]
    [InlineData("open", true, false, true)]
    [InlineData("none", false, false, false)]
    [InlineData("open-archived", true, true, false)]
    public void MarkDoneIsLiveOnAnOpenQueryThatIsNotArchived(string name, bool isOpen, bool archived, bool expected)
    {
        Assert.NotEmpty(name);
        Assert.Equal(expected, CaseQueryRules.CanMarkDone(isOpen, archived));
    }

    [Theory]
    [InlineData("done", true, false, false, true)]
    [InlineData("withdrawn", false, false, false, false)]
    [InlineData("archived", true, true, false, false)]
    [InlineData("closed", true, false, true, false)]
    public void ReopenIsLiveOnADoneQueryThatIsNotArchivedOrClosed(
        string name, bool resolved, bool archived, bool closed, bool expected)
    {
        Assert.NotEmpty(name);
        Assert.Equal(expected, CaseQueryRules.CanReopen(resolved, archived, closed));
    }

    [Fact]
    public void OpenNamesAMessageOrAChannelNotBoth()
    {
        var actor = ActionActor.Staff(Guid.NewGuid(), [StaffRole.User]);
        CaseQueryRules.ValidateOpen(new(CaseId, actor, "open-message", Guid.NewGuid(), null, null));
        CaseQueryRules.ValidateOpen(new(CaseId, actor, "open-channel", null, CaseQueryChannel.Phone, "Called."));
        Assert.Throws<ArgumentException>(() =>
            CaseQueryRules.ValidateOpen(new(CaseId, actor, "both", Guid.NewGuid(), CaseQueryChannel.Phone, null)));
        Assert.Throws<ArgumentException>(() =>
            CaseQueryRules.ValidateOpen(new(CaseId, actor, "neither", null, null, null)));
    }

    internal static CaseWorkflowRecord Workflow(CaseLifecycleState state, bool hasOpenQuery, bool archived = false) => new(
        CaseId,
        new(CaseId, "QDOS", 2026, 1, "QDOS260001"),
        state,
        Guid.NewGuid(),
        null,
        null,
        null,
        null,
        null,
        null,
        4)
    {
        HasOpenQuery = hasOpenQuery,
        Archive = archived
            ? new(new(2026, 10, 11, 9, 0, 0, TimeSpan.Zero), Pegasus.Core.Identity.ActionActor.SystemWorker("archive"), "Done")
            : null
    };
}
