using Pegasus.Core.Operations;
using Pegasus.Core.WhatsApp;

namespace Pegasus.Core.Tests.WhatsApp;

/// <summary>
/// The reader's Service health row: current while it reports within five
/// minutes, partial when it is stale or WhatsApp is closed, failed on
/// decryption or undecoded faults, and no recorded activity until it has
/// reported.
/// </summary>
public sealed class WhatsAppBridgeHealthPolicyTests
{
    private static readonly DateTimeOffset Now = new(2031, 5, 6, 10, 30, 0, TimeSpan.Zero);

    [Fact]
    public void AReaderThatReportedAMinuteAgoWithNoFaultsIsCurrent()
    {
        var state = StateAt(Now.AddMinutes(-1));

        Assert.Equal(ServiceHealthState.Current, WhatsAppBridgeHealthPolicy.State(state, Now));
        Assert.Null(WhatsAppBridgeHealthPolicy.FailureCode(state.Report));
    }

    [Fact]
    public void AReportExactlyFiveMinutesOldIsStillCurrentAndAMinuteLaterIsPartial()
    {
        Assert.Equal(
            ServiceHealthState.Current,
            WhatsAppBridgeHealthPolicy.State(StateAt(Now - WhatsAppBridgeHealthPolicy.CurrentWithin), Now));
        Assert.Equal(
            ServiceHealthState.Partial,
            WhatsAppBridgeHealthPolicy.State(
                StateAt(Now - WhatsAppBridgeHealthPolicy.CurrentWithin - TimeSpan.FromMinutes(1)), Now));
    }

    [Fact]
    public void WhatsAppBeingClosedMakesTheRowPartialEvenWhenTheReaderReportsNow()
    {
        var state = StateAt(Now.AddSeconds(-20), report => report with { WhatsAppProcessRunning = false });

        Assert.Equal(ServiceHealthState.Partial, WhatsAppBridgeHealthPolicy.State(state, Now));
    }

    [Fact]
    public void RecordsTheReaderCouldNotDecryptFailTheRow()
    {
        var state = StateAt(Now.AddSeconds(-20), report => report with { DecryptionFailureCount = 3 });

        Assert.Equal(ServiceHealthState.Failed, WhatsAppBridgeHealthPolicy.State(state, Now));
        Assert.Equal(WhatsAppBridgeHealthPolicy.DecryptFailureCode, WhatsAppBridgeHealthPolicy.FailureCode(state.Report));
    }

    [Fact]
    public void MessagesTheReaderHasNoKeyForFailTheRowAsDecryptFailures()
    {
        var state = StateAt(Now.AddSeconds(-20), report => report with { UnresolvedKeyIdsJson = "[\"7\"]" });

        Assert.Equal(ServiceHealthState.Failed, WhatsAppBridgeHealthPolicy.State(state, Now));
        Assert.Equal(WhatsAppBridgeHealthPolicy.DecryptFailureCode, WhatsAppBridgeHealthPolicy.FailureCode(state.Report));
    }

    [Theory]
    [InlineData("[]")]
    [InlineData("  [ ] ")]
    [InlineData("   ")]
    [InlineData(null)]
    public void NoKeysWithoutAnIdAreNotAFailure(string? unresolved)
    {
        var state = StateAt(Now.AddSeconds(-20), report => report with { UnresolvedKeyIdsJson = unresolved });

        Assert.Equal(ServiceHealthState.Current, WhatsAppBridgeHealthPolicy.State(state, Now));
        Assert.Null(WhatsAppBridgeHealthPolicy.FailureCode(state.Report));
    }

    [Fact]
    public void UndecodedOrUnparsedRecordsFailTheRowAndDecryptionNamesFirst()
    {
        var undecoded = StateAt(Now.AddSeconds(-20), report => report with { UndecodedRecordCount = 1 });
        var protobuf = StateAt(Now.AddSeconds(-20), report => report with { ProtobufFailureCount = 2 });
        var both = StateAt(
            Now.AddSeconds(-20),
            report => report with { DecryptionFailureCount = 1, UndecodedRecordCount = 1 });

        Assert.Equal(ServiceHealthState.Failed, WhatsAppBridgeHealthPolicy.State(undecoded, Now));
        Assert.Equal(WhatsAppBridgeHealthPolicy.UndecodedRecordsCode, WhatsAppBridgeHealthPolicy.FailureCode(undecoded.Report));
        Assert.Equal(WhatsAppBridgeHealthPolicy.UndecodedRecordsCode, WhatsAppBridgeHealthPolicy.FailureCode(protobuf.Report));
        Assert.Equal(WhatsAppBridgeHealthPolicy.DecryptFailureCode, WhatsAppBridgeHealthPolicy.FailureCode(both.Report));
    }

    [Fact]
    public void AFaultOutlastsAStaleHeartbeatSoTheRowStaysFailed()
    {
        var state = StateAt(Now.AddHours(-3), report => report with { DecryptionFailureCount = 1 });

        Assert.Equal(ServiceHealthState.Failed, WhatsAppBridgeHealthPolicy.State(state, Now));
    }

    [Fact]
    public void AReaderThatHasNeverReportedHasNoRecordedActivity()
    {
        Assert.Equal(ServiceHealthState.Configured, WhatsAppBridgeHealthPolicy.State(null, Now));
        Assert.Equal(
            ServiceHealthState.Configured,
            WhatsAppBridgeHealthPolicy.State(StateAt(null), Now));
    }

    [Theory]
    [InlineData(0, false)]
    [InlineData(1, true)]
    [InlineData(14, true)]
    [InlineData(15, false)]
    public void RetentionIsOneToFourteenWholeDays(int days, bool accepted)
    {
        Assert.Equal(accepted, WhatsAppRetention.Accepts(days));
    }

    [Fact]
    public void AMissingRetentionIsRefusedAndTheDefaultIsTheLongestKept()
    {
        Assert.False(WhatsAppRetention.Accepts(null));
        Assert.Equal(WhatsAppRetention.MaximumDays, WhatsAppRetention.DefaultDays);
    }

    private static WhatsAppBridgeState StateAt(
        DateTimeOffset? heartbeatUtc,
        Func<WhatsAppBridgeHealthReport, WhatsAppBridgeHealthReport>? change = null)
    {
        var report = new WhatsAppBridgeHealthReport(
            "OFFICE-PC", true, 41, 12, 0, 0, 0, null, false, heartbeatUtc, 5_000_000_000);
        return new(change is null ? report : change(report), heartbeatUtc, heartbeatUtc, null);
    }
}
