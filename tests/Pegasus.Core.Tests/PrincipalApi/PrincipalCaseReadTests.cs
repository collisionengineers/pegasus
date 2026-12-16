using System.Globalization;
using System.Text.Json;
using Pegasus.Core.Cases;
using Pegasus.Core.Identity;
using Pegasus.Core.Intake;
using Pegasus.Core.PrincipalApi;
using Pegasus.Core.Reports;
using Pegasus.Core.Workflow;

namespace Pegasus.Core.Tests.PrincipalApi;

public sealed class PrincipalCaseReadTests
{
    private static readonly Guid PrincipalId = Guid.Parse("0f149cac-e1d4-4a57-925f-7c35d33d7f5b");
    private static readonly Guid OtherPrincipalId = Guid.Parse("7a1b2c3d-0000-4000-8000-000000000001");
    private static readonly Guid GenerationId = Guid.Parse("11111111-2222-3333-4444-555555555555");
    private static readonly DateTimeOffset SentAt = new(2026, 12, 2, 11, 0, 0, TimeSpan.Zero);

    private static readonly PrincipalCredentialAuthentication ActiveCredential =
        new(PrincipalId, "AAAAAAAAAAAAAAAA", PrincipalCredentialState.Active);

    private static readonly PrincipalCredentialAuthentication PausedCredential =
        new(PrincipalId, "AAAAAAAAAAAAAAAA", PrincipalCredentialState.Paused);

    private static readonly PrincipalCredentialAuthentication OtherPrincipalCredential =
        new(OtherPrincipalId, "BBBBBBBBBBBBBBBB", PrincipalCredentialState.Active);

    [Fact]
    public void MapReportComputesRepairCostsSettlementAndTwoDecimalJson()
    {
        var snapshot = new FrozenPrincipalReportSnapshotValues(
            GenerationId,
            OurReference: "a.PCH26061-p",
            Outcome: ((int)AssessmentReportOutcome.TotalLoss).ToString(CultureInfo.InvariantCulture),
            PanelLabour: "800",
            PaintLabour: "400.5",
            Materials: "350",
            Parts: "2400.25",
            Specialist: "150",
            Net: "4100.75",
            Vat: "820.15",
            Gross: "4920.9",
            EngineerValue: "7461",
            SalvageCategory: "N",
            SalvageValue: "746.1");

        var report = PrincipalCaseReadPolicy.MapReport(
            CaseType.InspectionAndAudit,
            CaseWorkKind.Audit,
            SentAt,
            snapshot);

        Assert.Equal("a.PCH26061-p", report.Reference);
        Assert.Equal("audit", report.Kind);
        Assert.Equal("total-loss", report.Outcome);
        Assert.Equal(SentAt, report.SentAtUtc);
        Assert.Equal(1200.50m, report.RepairCosts.Labour);
        Assert.Equal(350.00m, report.RepairCosts.Paint);
        Assert.Equal(2400.25m, report.RepairCosts.Parts);
        Assert.Equal(150.00m, report.RepairCosts.AdditionalCosts);
        Assert.Equal(4100.75m, report.RepairCosts.Net);
        Assert.Equal(820.15m, report.RepairCosts.Vat);
        Assert.Equal(4920.90m, report.RepairCosts.Gross);
        Assert.Equal(
            report.RepairCosts.Net,
            report.RepairCosts.Labour + report.RepairCosts.Paint + report.RepairCosts.Parts + report.RepairCosts.AdditionalCosts);
        Assert.Equal(report.RepairCosts.Gross, report.RepairCosts.Net + report.RepairCosts.Vat);

        Assert.NotNull(report.TotalLoss);
        Assert.Equal(7461.00m, report.TotalLoss.PreAccidentValue);
        Assert.Equal("N", report.TotalLoss.SalvageCategory);
        Assert.Equal(746.10m, report.TotalLoss.SalvageValue);
        Assert.Equal(6714.90m, report.TotalLoss.Settlement);

        // Money serialises as JSON numbers with two decimal places.
        var json = JsonSerializer.Serialize(report, PrincipalInstructionJson.Options);
        Assert.Contains("\"labour\":1200.50", json, StringComparison.Ordinal);
        Assert.Contains("\"paint\":350.00", json, StringComparison.Ordinal);
        Assert.Contains("\"gross\":4920.90", json, StringComparison.Ordinal);
        Assert.Contains("\"preAccidentValue\":7461.00", json, StringComparison.Ordinal);
        Assert.Contains("\"salvageValue\":746.10", json, StringComparison.Ordinal);
        Assert.Contains("\"settlement\":6714.90", json, StringComparison.Ordinal);
    }

    [Fact]
    public void MapReportFormatsZeroMoneyWithTwoDecimalsAndPreservesNoSalvageCategory()
    {
        var snapshot = new FrozenPrincipalReportSnapshotValues(
            GenerationId,
            OurReference: "PCH26099-p",
            Outcome: ((int)AssessmentReportOutcome.TotalLoss).ToString(CultureInfo.InvariantCulture),
            PanelLabour: "0",
            PaintLabour: "0",
            Materials: "0",
            Parts: "100",
            Specialist: "0",
            Net: "100",
            Vat: "20",
            Gross: "120",
            EngineerValue: "6301",
            SalvageCategory: AssessmentReportContract.NoSalvageCategory,
            SalvageValue: "0");

        var report = PrincipalCaseReadPolicy.MapReport(
            CaseType.Inspection,
            CaseWorkKind.Primary,
            SentAt,
            snapshot);

        Assert.NotNull(report.TotalLoss);
        Assert.Equal("N/A", report.TotalLoss.SalvageCategory);
        Assert.Equal(6301.00m, report.TotalLoss.Settlement);

        var json = JsonSerializer.Serialize(report, PrincipalInstructionJson.Options);
        Assert.Contains("\"labour\":0.00", json, StringComparison.Ordinal);
        Assert.Contains("\"paint\":0.00", json, StringComparison.Ordinal);
        Assert.Contains("\"additionalCosts\":0.00", json, StringComparison.Ordinal);
        Assert.Contains("\"preAccidentValue\":6301.00", json, StringComparison.Ordinal);
        Assert.Contains("\"salvageCategory\":\"N/A\"", json, StringComparison.Ordinal);
        Assert.Contains("\"salvageValue\":0.00", json, StringComparison.Ordinal);
        Assert.Contains("\"settlement\":6301.00", json, StringComparison.Ordinal);
    }

    [Fact]
    public void ReportSendPolicyLatestBreaksSentTimeTiesByDotNetGuidOrder()
    {
        var workId = Guid.NewGuid();
        var lowerId = Guid.Parse("00000000-0000-0000-0000-000000000001");
        var higherId = Guid.Parse("00000000-0000-0000-0000-000000000002");
        var earlier = (WorkId: workId, SentAtUtc: SentAt.AddMinutes(-5), SendId: Guid.Parse("ffffffff-ffff-ffff-ffff-ffffffffffff"));
        var tieLow = (WorkId: workId, SentAtUtc: SentAt, SendId: lowerId);
        var tieHigh = (WorkId: workId, SentAtUtc: SentAt, SendId: higherId);

        var latest = Assert.Single(ReportSendPolicy.Latest(
            [tieHigh, earlier, tieLow],
            row => row.WorkId,
            row => row.SentAtUtc,
            row => row.SendId));

        Assert.Equal(higherId, latest.SendId);
    }

    [Theory]
    [InlineData(AssessmentReportOutcome.Repairable, "repairable")]
    [InlineData(AssessmentReportOutcome.CashInLieu, "cash-in-lieu")]
    [InlineData(AssessmentReportOutcome.ContractRepair, "contract-repair")]
    public void MapReportLeavesTotalLossNullForNonTotalLossOutcomes(
        AssessmentReportOutcome outcome,
        string expectedOutcome)
    {
        var snapshot = ValidRepairableSnapshot(outcome);

        var report = PrincipalCaseReadPolicy.MapReport(
            CaseType.Inspection,
            CaseWorkKind.Primary,
            SentAt,
            snapshot);

        Assert.Equal(expectedOutcome, report.Outcome);
        Assert.Null(report.TotalLoss);
        Assert.Equal(1000.00m, report.RepairCosts.Net);
        Assert.Equal(1200.00m, report.RepairCosts.Gross);
    }

    [Fact]
    public void MapReportRejectsNonReconcilingNetOrGross()
    {
        var badNet = ValidRepairableSnapshot(AssessmentReportOutcome.Repairable) with { Net = "999.99" };
        var badGross = ValidRepairableSnapshot(AssessmentReportOutcome.Repairable) with { Gross = "1200.01" };

        Assert.Throws<InvalidDataException>(() =>
            PrincipalCaseReadPolicy.MapReport(CaseType.Inspection, CaseWorkKind.Primary, SentAt, badNet));
        Assert.Throws<InvalidDataException>(() =>
            PrincipalCaseReadPolicy.MapReport(CaseType.Inspection, CaseWorkKind.Primary, SentAt, badGross));
    }

    [Theory]
    [InlineData("missing-ref")]
    [InlineData("missing-outcome")]
    [InlineData("unknown-outcome")]
    [InlineData("missing-panel-labour")]
    [InlineData("missing-gross")]
    [InlineData("missing-pav")]
    [InlineData("missing-salvage-category")]
    [InlineData("missing-salvage-value")]
    public void MapReportRejectsMissingOrInvalidFrozenFigures(string faultKey)
    {
        var validTotalLoss = new FrozenPrincipalReportSnapshotValues(
            GenerationId,
            OurReference: "PCH26061-p",
            Outcome: ((int)AssessmentReportOutcome.TotalLoss).ToString(CultureInfo.InvariantCulture),
            PanelLabour: "300.00",
            PaintLabour: "200.00",
            Materials: "100.00",
            Parts: "350.00",
            Specialist: "50.00",
            Net: "1000.00",
            Vat: "200.00",
            Gross: "1200.00",
            EngineerValue: "5000.00",
            SalvageCategory: "N",
            SalvageValue: "500.00");

        var faulty = faultKey switch
        {
            "missing-ref" => validTotalLoss with { OurReference = "  " },
            "missing-outcome" => validTotalLoss with { Outcome = null },
            "unknown-outcome" => validTotalLoss with { Outcome = "99" },
            "missing-panel-labour" => validTotalLoss with { PanelLabour = null },
            "missing-gross" => validTotalLoss with { Gross = "not-a-number" },
            "missing-pav" => validTotalLoss with { EngineerValue = null },
            "missing-salvage-category" => validTotalLoss with { SalvageCategory = "" },
            "missing-salvage-value" => validTotalLoss with { SalvageValue = null },
            _ => throw new InvalidOperationException($"Unknown fault key '{faultKey}'.")
        };

        Assert.Throws<InvalidDataException>(() =>
            PrincipalCaseReadPolicy.MapReport(CaseType.Inspection, CaseWorkKind.Primary, SentAt, faulty));
    }

    [Theory]
    [InlineData(CaseType.Inspection, CaseWorkKind.Primary, "inspection")]
    [InlineData(CaseType.InspectionAndAudit, CaseWorkKind.Primary, "inspection")]
    [InlineData(CaseType.InspectionAndAudit, CaseWorkKind.Audit, "audit")]
    [InlineData(CaseType.Audit, CaseWorkKind.Primary, "audit")]
    [InlineData(CaseType.Audit, CaseWorkKind.Audit, "second-audit")]
    public void ReportKindMapsAllFiveValidCaseTypeAndWorkPairs(
        CaseType caseType,
        CaseWorkKind workKind,
        string expectedKind)
    {
        Assert.Equal(expectedKind, PrincipalCaseReadPolicy.ReportKindWireName(caseType, workKind));
    }

    [Theory]
    [InlineData(CaseType.Inspection, CaseWorkKind.Audit)]
    [InlineData(CaseType.Triage, CaseWorkKind.Primary)]
    [InlineData(CaseType.Triage, CaseWorkKind.Audit)]
    public void ReportKindRejectsInvalidCaseTypeAndWorkPairs(CaseType caseType, CaseWorkKind workKind)
    {
        Assert.Throws<InvalidDataException>(() => PrincipalCaseReadPolicy.ReportKindWireName(caseType, workKind));
    }

    [Theory]
    [InlineData(CaseType.Inspection, "inspection")]
    [InlineData(CaseType.Audit, "audit")]
    [InlineData(CaseType.InspectionAndAudit, "auditreport")]
    public void CaseTypeWireNameReusesSubmissionVocabulary(CaseType caseType, string expected)
    {
        Assert.Equal(expected, PrincipalCaseReadPolicy.CaseTypeWireName(caseType));
    }

    [Fact]
    public void CaseTypeWireNameRejectsTriage()
    {
        Assert.Throws<InvalidDataException>(() => PrincipalCaseReadPolicy.CaseTypeWireName(CaseType.Triage));
    }

    [Theory]
    [InlineData(AssessmentReportOutcome.TotalLoss, "total-loss")]
    [InlineData(AssessmentReportOutcome.Repairable, "repairable")]
    [InlineData(AssessmentReportOutcome.CashInLieu, "cash-in-lieu")]
    [InlineData(AssessmentReportOutcome.ContractRepair, "contract-repair")]
    public void OutcomeWireNameUsesHyphenatedContractWords(AssessmentReportOutcome outcome, string expected)
    {
        Assert.Equal(expected, PrincipalCaseReadPolicy.OutcomeWireName(outcome));
    }

    [Fact]
    public void ClosedWireNameMapsEligibleOutcomesAndRejectsIneligibleOnes()
    {
        Assert.Null(PrincipalCaseReadPolicy.ClosedWireName(null));
        Assert.Equal("principal-cancelled", PrincipalCaseReadPolicy.ClosedWireName(CaseClosureOutcome.PrincipalCancelled));
        Assert.Equal(
            "collision-engineers-rejected",
            PrincipalCaseReadPolicy.ClosedWireName(CaseClosureOutcome.CollisionEngineersRejected));
        Assert.Throws<InvalidDataException>(() =>
            PrincipalCaseReadPolicy.ClosedWireName(CaseClosureOutcome.CreatedInError));
        Assert.Throws<InvalidDataException>(() =>
            PrincipalCaseReadPolicy.ClosedWireName(CaseClosureOutcome.SourceEmailUnlinked));
    }

    [Theory]
    [InlineData(CaseType.Inspection, CaseLifecycleState.Review, true)]
    [InlineData(CaseType.Audit, CaseLifecycleState.PrincipalCancelled, true)]
    [InlineData(CaseType.InspectionAndAudit, CaseLifecycleState.CollisionEngineersRejected, true)]
    [InlineData(CaseType.Triage, CaseLifecycleState.Review, false)]
    [InlineData(CaseType.Inspection, CaseLifecycleState.CreatedInError, false)]
    [InlineData(CaseType.Audit, CaseLifecycleState.SourceEmailUnlinked, false)]
    public void EligibilityEnforcesTypeAndWorkflowState(
        CaseType caseType,
        CaseLifecycleState workflowState,
        bool expected)
    {
        Assert.Equal(expected, PrincipalCaseReadPolicy.IsEligible(PrincipalId, PrincipalId, caseType, workflowState));
        Assert.False(PrincipalCaseReadPolicy.IsEligible(PrincipalId, OtherPrincipalId, caseType, workflowState));
    }

    [Fact]
    public void LastActivityAtUtcTakesGreatestNonNullInstant()
    {
        var t1 = new DateTimeOffset(2026, 12, 1, 9, 0, 0, TimeSpan.Zero);
        var t2 = new DateTimeOffset(2026, 12, 2, 9, 0, 0, TimeSpan.Zero);
        var t3 = new DateTimeOffset(2026, 12, 3, 9, 0, 0, TimeSpan.Zero);
        var t4 = new DateTimeOffset(2026, 12, 4, 9, 0, 0, TimeSpan.Zero);

        Assert.Equal(t1, PrincipalCaseReadPolicy.LastActivityAtUtc(t1, null, null, null));
        Assert.Equal(t2, PrincipalCaseReadPolicy.LastActivityAtUtc(t1, t2, null, null));
        Assert.Equal(t3, PrincipalCaseReadPolicy.LastActivityAtUtc(t1, t2, t3, null));
        Assert.Equal(t4, PrincipalCaseReadPolicy.LastActivityAtUtc(t1, t2, t3, t4));
        Assert.Equal(t4, PrincipalCaseReadPolicy.LastActivityAtUtc(t4, t2, t3, t1));
    }

    [Theory]
    [InlineData("date-only", "2026-12-01", "2026-12-01T00:00:00Z")]
    [InlineData("utc-seconds", "2026-12-01T09:30:00Z", "2026-12-01T09:30:00Z")]
    [InlineData("utc-lowercase", "2026-12-01t09:30:00z", "2026-12-01T09:30:00Z")]
    [InlineData("utc-millis", "2026-12-01T09:30:00.123Z", "2026-12-01T09:30:00.123Z")]
    [InlineData("utc-ticks", "2026-12-01T09:30:00.1234567Z", "2026-12-01T09:30:00.1234567Z")]
    [InlineData("pos-offset", "2026-12-01T10:30:00+01:00", "2026-12-01T09:30:00Z")]
    [InlineData("neg-offset", "2026-12-01T04:00:00-05:30", "2026-12-01T09:30:00Z")]
    [InlineData("pos-offset-frac", "2026-12-01T10:30:00.5+01:00", "2026-12-01T09:30:00.5Z")]
    public void TryParseSinceAcceptsRfc3339InstantsAndCalendarDates(
        string caseName,
        string input,
        string expectedUtc)
    {
        Assert.NotEmpty(caseName);
        Assert.True(PrincipalCaseReadPolicy.TryParseSince(input, out var parsed));
        Assert.Equal(TimeSpan.Zero, parsed.Offset);
        Assert.Equal(
            DateTimeOffset.Parse(expectedUtc, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind),
            parsed);
    }

    [Theory]
    [InlineData("empty", "")]
    [InlineData("spaces", "   ")]
    [InlineData("no-offset", "2026-12-01T09:30:00")]
    [InlineData("no-offset-frac", "2026-12-01T09:30:00.123")]
    [InlineData("space-sep", "2026-12-01 09:30:00Z")]
    [InlineData("trailing-dot", "2026-12-01T09:30:00.Z")]
    [InlineData("offset-no-colon", "2026-12-01T09:30:00+0100")]
    [InlineData("bad-calendar", "2026-02-30")]
    [InlineData("single-digit-month", "2026-2-01")]
    [InlineData("leading-space", " 2026-12-01")]
    [InlineData("garbage", "yesterday")]
    public void TryParseSinceRejectsNonConformantValues(string caseName, string input)
    {
        Assert.NotEmpty(caseName);
        Assert.False(PrincipalCaseReadPolicy.TryParseSince(input, out _));
    }

    [Theory]
    [InlineData(null, 50)]
    [InlineData(1, 1)]
    [InlineData(50, 50)]
    [InlineData(100, 100)]
    public async Task ListPrincipalCasesNormalizesLimitAndAllowsPausedCredential(int? requestedLimit, int expectedLimit)
    {
        var store = new RecordingStore();
        var useCase = new ListPrincipalCases(store, new FakeCursorProtector());

        var page = await useCase.ExecuteAsync(
            new ListPrincipalCasesQuery(PausedCredential, Limit: requestedLimit),
            CancellationToken.None);

        Assert.Empty(page.Items);
        Assert.Null(page.NextCursor);
        Assert.Equal(expectedLimit, store.LastLimit);
        Assert.Equal(PrincipalId, store.LastPrincipalId);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(101)]
    public async Task ListPrincipalCasesRejectsOutOfRangeLimit(int invalidLimit)
    {
        var useCase = new ListPrincipalCases(new RecordingStore(), new FakeCursorProtector());

        var exception = await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() =>
            useCase.ExecuteAsync(new ListPrincipalCasesQuery(ActiveCredential, Limit: invalidLimit), CancellationToken.None));
        Assert.Equal("limit", exception.ParamName);
    }

    [Fact]
    public async Task ListPrincipalCasesScopesCursorToPrincipalSinceAndLimit()
    {
        var protector = new FakeCursorProtector();
        var created = new DateTimeOffset(2026, 12, 1, 12, 0, 0, TimeSpan.Zero);
        var caseId = Guid.Parse("aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee");
        var store = new RecordingStore
        {
            NextPage = new KeysetPage<PrincipalCaseRead>([], new KeysetPosition(created, caseId))
        };
        var useCase = new ListPrincipalCases(store, protector);
        var sinceUtc = new DateTimeOffset(2026, 12, 1, 0, 0, 0, TimeSpan.Zero);

        // Even when statement two returns zero visible Cases (e.g. a Case became ineligible
        // between statements), NextCursor still carries statement one's scanned boundary.
        var first = await useCase.ExecuteAsync(
            new ListPrincipalCasesQuery(ActiveCredential, SinceUtc: sinceUtc, Limit: 25),
            CancellationToken.None);
        Assert.NotNull(first.NextCursor);
        Assert.Equal(sinceUtc, store.LastSinceUtc);

        // Same Principal, UTC-equivalent since (+01:00), and same limit succeeds.
        var sameInstantOffset = new DateTimeOffset(2026, 12, 1, 1, 0, 0, TimeSpan.FromHours(1));
        _ = await useCase.ExecuteAsync(
            new ListPrincipalCasesQuery(ActiveCredential, SinceUtc: sameInstantOffset, Limit: 25, Cursor: first.NextCursor),
            CancellationToken.None);
        Assert.Equal(new KeysetPosition(created, caseId), store.LastAfter);

        // Different Principal, different since, or different limit rejects the cursor.
        await Assert.ThrowsAsync<CursorRejectedException>(() => useCase.ExecuteAsync(
            new ListPrincipalCasesQuery(OtherPrincipalCredential, SinceUtc: sinceUtc, Limit: 25, Cursor: first.NextCursor),
            CancellationToken.None));
        await Assert.ThrowsAsync<CursorRejectedException>(() => useCase.ExecuteAsync(
            new ListPrincipalCasesQuery(ActiveCredential, SinceUtc: sinceUtc.AddDays(1), Limit: 25, Cursor: first.NextCursor),
            CancellationToken.None));
        await Assert.ThrowsAsync<CursorRejectedException>(() => useCase.ExecuteAsync(
            new ListPrincipalCasesQuery(ActiveCredential, SinceUtc: null, Limit: 25, Cursor: first.NextCursor),
            CancellationToken.None));
        await Assert.ThrowsAsync<CursorRejectedException>(() => useCase.ExecuteAsync(
            new ListPrincipalCasesQuery(ActiveCredential, SinceUtc: sinceUtc, Limit: 50, Cursor: first.NextCursor),
            CancellationToken.None));
    }

    [Fact]
    public async Task GetPrincipalCaseSkipsStoreWhenReferenceIsOverLimitOrBlank()
    {
        var store = new RecordingStore();
        var useCase = new GetPrincipalCase(store);

        Assert.Null(await useCase.ExecuteAsync(PausedCredential, string.Empty, CancellationToken.None));
        Assert.Null(await useCase.ExecuteAsync(PausedCredential, "   ", CancellationToken.None));
        Assert.Null(await useCase.ExecuteAsync(PausedCredential, new string('A', 44), CancellationToken.None));
        Assert.Equal(0, store.GetCalls);

        var maxLengthRef = new string('A', 43);
        _ = await useCase.ExecuteAsync(PausedCredential, maxLengthRef, CancellationToken.None);
        Assert.Equal(1, store.GetCalls);
        Assert.Equal(maxLengthRef, store.LastReference);
        Assert.Equal(PrincipalId, store.LastPrincipalId);
    }

    private static FrozenPrincipalReportSnapshotValues ValidRepairableSnapshot(AssessmentReportOutcome outcome) =>
        new(
            GenerationId,
            OurReference: "PCH26001-p",
            Outcome: ((int)outcome).ToString(CultureInfo.InvariantCulture),
            PanelLabour: "300.00",
            PaintLabour: "200.00",
            Materials: "100.00",
            Parts: "350.00",
            Specialist: "50.00",
            Net: "1000.00",
            Vat: "200.00",
            Gross: "1200.00",
            EngineerValue: "5000.00",
            SalvageCategory: null,
            SalvageValue: null);

    private sealed class RecordingStore : IPrincipalCaseReadStore
    {
        public KeysetPage<PrincipalCaseRead> NextPage { get; set; } = new([], null);
        public Guid? LastPrincipalId { get; private set; }
        public DateTimeOffset? LastSinceUtc { get; private set; }
        public KeysetPosition? LastAfter { get; private set; }
        public int? LastLimit { get; private set; }
        public string? LastReference { get; private set; }
        public int GetCalls { get; private set; }

        public Task<KeysetPage<PrincipalCaseRead>> ListAsync(
            Guid principalId,
            DateTimeOffset? sinceUtc,
            KeysetPosition? after,
            int limit,
            CancellationToken cancellationToken)
        {
            LastPrincipalId = principalId;
            LastSinceUtc = sinceUtc;
            LastAfter = after;
            LastLimit = limit;
            return Task.FromResult(NextPage);
        }

        public Task<PrincipalCaseRead?> GetByReferenceAsync(
            Guid principalId,
            string reference,
            CancellationToken cancellationToken)
        {
            GetCalls++;
            LastPrincipalId = principalId;
            LastReference = reference;
            return Task.FromResult<PrincipalCaseRead?>(null);
        }
    }

    private sealed class FakeCursorProtector : ICursorProtector
    {
        private readonly Dictionary<string, (string Scope, string SortKey, Guid Id)> issued = new(StringComparer.Ordinal);
        private int sequence;

        public string Protect(string scope, string sortKey, Guid id)
        {
            sequence++;
            var token = $"cursor-{sequence}";
            issued[token] = (scope, sortKey, id);
            return token;
        }

        public (string SortKey, Guid Id) Unprotect(string cursor, string scope)
        {
            if (!issued.TryGetValue(cursor, out var entry) || !string.Equals(entry.Scope, scope, StringComparison.Ordinal))
            {
                throw new CursorRejectedException();
            }

            return (entry.SortKey, entry.Id);
        }
    }
}
