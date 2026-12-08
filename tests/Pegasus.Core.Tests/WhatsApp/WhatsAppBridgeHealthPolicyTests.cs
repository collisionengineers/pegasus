using Pegasus.Core;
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

    private static readonly string[] ThreeReaders = ["alex", "office2", "office3"];
    private static readonly string[] TwoReaders = ["alex", "office2"];

    [Fact]
    public void AMissingRetentionIsRefusedAndTheDefaultIsTheLongestKept()
    {
        Assert.False(WhatsAppRetention.Accepts(null));
        Assert.Equal(WhatsAppRetention.MaximumDays, WhatsAppRetention.DefaultDays);
    }

    [Theory]
    [InlineData("alex", "alex")]
    [InlineData("  Office_PC-2 ", "office_pc-2")]
    [InlineData("123", "123")]
    public void ReaderIdsNormalizeToLowercaseAsciiSlugs(string input, string expected)
    {
        Assert.True(WhatsAppReaderIds.IsValid(input));
        Assert.Equal(expected, WhatsAppReaderIds.Normalize(input));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("-leading-dash")]
    [InlineData("_leading_under")]
    [InlineData("has space")]
    [InlineData("bad.dot")]
    [InlineData("this-reader-id-is-over-thirty-two-chars")]
    public void InvalidReaderIdsAreRefused(string? input)
    {
        Assert.False(WhatsAppReaderIds.IsValid(input));
        Assert.Throws<ArgumentException>(() => WhatsAppReaderIds.Normalize(input));
    }

    [Fact]
    public void ReaderLabelCombinesConfiguredIdAndDistinctHostMachineName()
    {
        Assert.Equal("alex (CEALEX-MAY25)", WhatsAppBridgeHealthPolicy.ReaderLabel("alex", "CEALEX-MAY25"));
        Assert.Equal("alex", WhatsAppBridgeHealthPolicy.ReaderLabel("alex", null));
        Assert.Equal("alex", WhatsAppBridgeHealthPolicy.ReaderLabel("alex", "   "));
        Assert.Equal("alex", WhatsAppBridgeHealthPolicy.ReaderLabel("alex", "ALEX"));
    }

    [Fact]
    public void AssessDistinguishesSilentHeartbeatClosedDesktopFaultsAndStoreActivity()
    {
        var silent = WhatsAppBridgeHealthPolicy.Assess(
            StateAt(Now.AddMinutes(-6), report => report with { WhatsAppProcessRunning = false }),
            Now);
        Assert.Equal(ServiceHealthState.Partial, silent.State);
        Assert.Equal(WhatsAppBridgeHealthReason.HeartbeatSilent, silent.Reason);
        Assert.Equal(WhatsAppBridgeHealthPolicy.ConnectionStaleCode, silent.ReasonCode);
        Assert.Null(silent.FailureCode);

        var closed = WhatsAppBridgeHealthPolicy.Assess(
            StateAt(Now.AddSeconds(-30), report => report with { WhatsAppProcessRunning = false }),
            Now);
        Assert.Equal(ServiceHealthState.Partial, closed.State);
        Assert.Equal(WhatsAppBridgeHealthReason.DesktopClosed, closed.Reason);
        Assert.Equal(WhatsAppBridgeHealthPolicy.DesktopClosedCode, closed.ReasonCode);
        Assert.Null(closed.FailureCode);

        var laggingWalWithFreshBatch = new WhatsAppBridgeState(
            "alex",
            new WhatsAppBridgeHealthReport("CEALEX", true, 41, 12, 0, 0, 0, null, false, Now.AddHours(-5), 100),
            Now.AddSeconds(-30),
            Now.AddMinutes(-2),
            null) { LastStoreChangeUtc = Now.AddMinutes(-2) };
        var fresh = WhatsAppBridgeHealthPolicy.Assess(laggingWalWithFreshBatch, Now, TimeSpan.FromHours(2));
        Assert.Equal(ServiceHealthState.Current, fresh.State);
        Assert.Equal(Now.AddMinutes(-2), fresh.LastStoreActivityUtc);

        var staleStore = new WhatsAppBridgeState(
            "alex",
            new WhatsAppBridgeHealthReport("CEALEX", true, 41, 12, 0, 0, 0, null, false, Now.AddHours(-3), 100),
            Now.AddSeconds(-30),
            Now.AddHours(-3),
            null);
        Assert.Equal(ServiceHealthState.Partial, WhatsAppBridgeHealthPolicy.Assess(staleStore, Now).State);
        var staleWithLimit = WhatsAppBridgeHealthPolicy.Assess(staleStore, Now, TimeSpan.FromHours(2));
        Assert.Equal(ServiceHealthState.Partial, staleWithLimit.State);
        Assert.Equal(WhatsAppBridgeHealthReason.StoreUnchanged, staleWithLimit.Reason);
    }

    [Fact]
    public void ResolveReadersIncludesNeverReportedAndSelectPrimaryKeepsStaffCurrentWhenAnyReaderIsCurrent()
    {
        var alexCurrent = StateAt(Now.AddSeconds(-20), readerId: "alex", host: "CEALEX-MAY25");
        var office2Closed = StateAt(
            Now.AddSeconds(-10),
            report => report with { WhatsAppProcessRunning = false },
            readerId: "office2",
            host: "OFFICE-2");
        var historicDefault = StateAt(Now.AddDays(-2), readerId: WhatsAppReaderIds.Default, host: "OLD-PC");

        var resolved = WhatsAppBridgeHealthPolicy.ResolveReaders(
            ThreeReaders,
            [historicDefault, alexCurrent, office2Closed],
            Now);

        Assert.Equal(3, resolved.Count);
        Assert.Equal("alex", resolved[0].ReaderId);
        Assert.Equal("alex (CEALEX-MAY25)", resolved[0].Label);
        Assert.Equal(ServiceHealthState.Current, resolved[0].Assessment.State);
        Assert.Equal("office2", resolved[1].ReaderId);
        Assert.Equal("office2 (OFFICE-2)", resolved[1].Label);
        Assert.Equal(ServiceHealthState.Partial, resolved[1].Assessment.State);
        Assert.Equal("office3", resolved[2].ReaderId);
        Assert.Equal("office3", resolved[2].Label);
        Assert.Equal(ServiceHealthState.Configured, resolved[2].Assessment.State);
        Assert.Equal(WhatsAppBridgeHealthReason.NeverReported, resolved[2].Assessment.Reason);

        var primary = WhatsAppBridgeHealthPolicy.SelectPrimaryForStaff(resolved);
        Assert.NotNull(primary);
        Assert.Equal("alex", primary.ReaderId);
        Assert.Equal(ServiceHealthState.Current, primary.Assessment.State);

        var noneCurrent = WhatsAppBridgeHealthPolicy.ResolveReaders(
            TwoReaders,
            [office2Closed],
            Now);
        var degradedPrimary = WhatsAppBridgeHealthPolicy.SelectPrimaryForStaff(noneCurrent);
        Assert.NotNull(degradedPrimary);
        Assert.Equal("office2", degradedPrimary.ReaderId);
        Assert.Equal(ServiceHealthState.Partial, degradedPrimary.Assessment.State);
    }

    [Fact]
    public void OnlyOneStaleReaderDoesNotMakeTheSharedSurfaceStale()
    {
        var staleTime = LondonCalendar.ToUtc(new DateTime(2026, 12, 8, 8, 30, 0));
        var now = LondonCalendar.ToUtc(new DateTime(2026, 12, 8, 10, 31, 0));
        var stale = StateAt(now, report => report with { LastWalWriteUtc = staleTime }, readerId: "alex");
        var current = StateAt(now, readerId: "office2");
        var readers = WhatsAppBridgeHealthPolicy.ResolveReaders(TwoReaders, [stale, current], now);
        Assert.Equal(WhatsAppBridgeHealthReason.StoreUnchanged, readers[0].Assessment.Reason);
        Assert.Equal(ServiceHealthState.Current, WhatsAppBridgeHealthPolicy.SelectPrimaryForStaff(readers)!.Assessment.State);
        var bothStale = WhatsAppBridgeHealthPolicy.ResolveReaders(TwoReaders,
            [stale, current with { Report = current.Report with { LastWalWriteUtc = staleTime } }], now);
        Assert.Equal(ServiceHealthState.Partial, WhatsAppBridgeHealthPolicy.SelectPrimaryForStaff(bothStale)!.Assessment.State);
    }

    [Fact]
    public void StoreActivityPausesOutsideWorkingHours()
    {
        var evening = LondonCalendar.ToUtc(new DateTime(2026, 12, 8, 16, 30, 0));
        var boundary = LondonCalendar.ToUtc(new DateTime(2026, 12, 9, 9, 30, 0));
        var state = StateAt(boundary, report => report with { LastWalWriteUtc = evening });
        Assert.Equal(ServiceHealthState.Current, WhatsAppBridgeHealthPolicy.Assess(state, boundary).State);
        var later = boundary.AddMinutes(1);
        Assert.Equal(WhatsAppBridgeHealthReason.StoreUnchanged,
            WhatsAppBridgeHealthPolicy.Assess(state with { LastHeartbeatUtc = later }, later).Reason);
    }

    [Fact]
    public void StoreActivityUsesOnlyWorkingMinutesAcrossWeekendClockChange()
    {
        var friday = LondonCalendar.ToUtc(new DateTime(2026, 10, 23, 16, 30, 0));
        var mondayBoundary = LondonCalendar.ToUtc(new DateTime(2026, 10, 26, 9, 30, 0));
        var mondayLate = mondayBoundary.AddMinutes(1);
        var state = new WhatsAppBridgeState("alex",
            new WhatsAppBridgeHealthReport("PC", true, 1, 1, 0, 0, 0, null, false, friday, null),
            mondayBoundary, mondayBoundary, null);
        Assert.Equal(ServiceHealthState.Current, WhatsAppBridgeHealthPolicy.Assess(state, mondayBoundary).State);
        var late = state with { LastHeartbeatUtc = mondayLate, LastSuccessfulBatchUtc = mondayLate };
        var assessed = WhatsAppBridgeHealthPolicy.Assess(late, mondayLate);
        Assert.Equal(WhatsAppBridgeHealthReason.StoreUnchanged, assessed.Reason);
        Assert.Equal(WhatsAppBridgeHealthPolicy.StoreUnchangedCode, assessed.ReasonCode);
        var changed = late with { LastStoreChangeUtc = mondayLate };
        Assert.Equal(ServiceHealthState.Current, WhatsAppBridgeHealthPolicy.Assess(changed, mondayLate).State);
    }

    private static WhatsAppBridgeState StateAt(
        DateTimeOffset? heartbeatUtc,
        Func<WhatsAppBridgeHealthReport, WhatsAppBridgeHealthReport>? change = null,
        string readerId = WhatsAppReaderIds.Default,
        string host = "OFFICE-PC")
    {
        var report = new WhatsAppBridgeHealthReport(
            host, true, 41, 12, 0, 0, 0, null, false, heartbeatUtc, 5_000_000_000);
        return new(readerId, change is null ? report : change(report), heartbeatUtc, heartbeatUtc, null);
    }
}
