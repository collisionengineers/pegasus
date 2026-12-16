using System.Globalization;
using Pegasus.Core.Cases;
using Pegasus.Core.Identity;
using Pegasus.Core.Intake;
using Pegasus.Core.Reports;
using Pegasus.Core.Workflow;

namespace Pegasus.Core.PrincipalApi;

/// <summary>
/// A Case as the Principal API returns it: identity, current primary claim
/// facts, activity timestamp, closure reason and the latest counted sent report
/// per work (primary work first), read from frozen snapshots only.
/// </summary>
public sealed record PrincipalCaseRead(
    string CaseReference,
    string CaseType,
    string? ClaimNumber,
    string? VehicleRegistration,
    DateTimeOffset CreatedAtUtc,
    DateTimeOffset LastActivityAtUtc,
    string? Closed,
    IReadOnlyList<PrincipalCaseReportRead> Reports);

/// <summary>
/// One work's latest counted sent report on a Principal API Case read.
/// Every figure comes from that generation's frozen snapshot; nothing is read
/// from the live Case.
/// </summary>
public sealed record PrincipalCaseReportRead(
    string Reference,
    string Kind,
    string Outcome,
    DateTimeOffset SentAtUtc,
    PrincipalCaseReportRepairCosts RepairCosts,
    PrincipalCaseReportTotalLoss? TotalLoss);

/// <summary>Printed repair-cost breakdown from a frozen report snapshot.</summary>
public sealed record PrincipalCaseReportRepairCosts(
    decimal Labour,
    decimal Paint,
    decimal Parts,
    decimal AdditionalCosts,
    decimal Net,
    decimal Vat,
    decimal Gross);

/// <summary>Total-loss valuation and settlement figures from a frozen report snapshot.</summary>
public sealed record PrincipalCaseReportTotalLoss(
    decimal PreAccidentValue,
    string SalvageCategory,
    decimal SalvageValue,
    decimal Settlement);

/// <summary>
/// Raw text values read from one frozen report generation's JSON snapshot,
/// before <see cref="PrincipalCaseReadPolicy"/> validates, reconciles and maps
/// them into <see cref="PrincipalCaseReportRead"/>.
/// </summary>
public sealed record FrozenPrincipalReportSnapshotValues(
    Guid GenerationId,
    string? OurReference,
    string? Outcome,
    string? PanelLabour,
    string? PaintLabour,
    string? Materials,
    string? Parts,
    string? Specialist,
    string? Net,
    string? Vat,
    string? Gross,
    string? EngineerValue,
    string? SalvageCategory,
    string? SalvageValue);

/// <summary>Query parameters for <see cref="ListPrincipalCases"/>.</summary>
public sealed record ListPrincipalCasesQuery(
    PrincipalCredentialAuthentication Credential,
    DateTimeOffset? SinceUtc = null,
    int? Limit = null,
    string? Cursor = null);

public interface IPrincipalCaseReadStore
{
    Task<KeysetPage<PrincipalCaseRead>> ListAsync(
        Guid principalId,
        DateTimeOffset? sinceUtc,
        KeysetPosition? after,
        int limit,
        CancellationToken cancellationToken);

    Task<PrincipalCaseRead?> GetByReferenceAsync(
        Guid principalId,
        string reference,
        CancellationToken cancellationToken);
}

/// <summary>
/// The single Core owner of Principal API Case-read policy: eligibility,
/// vocabulary mapping, activity-instant calculation, frozen-snapshot figure
/// mapping and reconciliation, and query-parameter parsing.
/// </summary>
public static class PrincipalCaseReadPolicy
{
    /// <summary>Maximum length of a Case/PO or Audit report reference (Cases.AuditReference is nvarchar(43)).</summary>
    public const int MaximumReferenceLength = 43;

    /// <summary>Workflow states excluded from Principal API Case reads.</summary>
    public static readonly IReadOnlyList<CaseLifecycleState> ExcludedWorkflowStates =
    [
        CaseLifecycleState.CreatedInError,
        CaseLifecycleState.SourceEmailUnlinked
    ];

    private static readonly string[] Rfc3339UtcFormats =
    [
        "yyyy-MM-dd'T'HH:mm:ss'Z'",
        "yyyy-MM-dd'T'HH:mm:ss.f'Z'",
        "yyyy-MM-dd'T'HH:mm:ss.ff'Z'",
        "yyyy-MM-dd'T'HH:mm:ss.fff'Z'",
        "yyyy-MM-dd'T'HH:mm:ss.ffff'Z'",
        "yyyy-MM-dd'T'HH:mm:ss.fffff'Z'",
        "yyyy-MM-dd'T'HH:mm:ss.ffffff'Z'",
        "yyyy-MM-dd'T'HH:mm:ss.fffffff'Z'"
    ];

    private static readonly string[] Rfc3339OffsetFormats =
    [
        "yyyy-MM-dd'T'HH:mm:sszzz",
        "yyyy-MM-dd'T'HH:mm:ss.fzzz",
        "yyyy-MM-dd'T'HH:mm:ss.ffzzz",
        "yyyy-MM-dd'T'HH:mm:ss.fffzzz",
        "yyyy-MM-dd'T'HH:mm:ss.ffffzzz",
        "yyyy-MM-dd'T'HH:mm:ss.fffffzzz",
        "yyyy-MM-dd'T'HH:mm:ss.ffffffzzz",
        "yyyy-MM-dd'T'HH:mm:ss.fffffffzzz"
    ];

    public static bool IsEligible(
        Guid credentialPrincipalId,
        Guid casePrincipalId,
        CaseType caseType,
        CaseLifecycleState workflowState) =>
        casePrincipalId == credentialPrincipalId
        && caseType != CaseType.Triage
        && workflowState is not (CaseLifecycleState.CreatedInError or CaseLifecycleState.SourceEmailUnlinked);

    public static bool IsValidReference(string? reference) =>
        !string.IsNullOrWhiteSpace(reference) && reference.Length <= MaximumReferenceLength;

    /// <summary>
    /// Reuses <see cref="PrincipalInstructionVocabulary.WireName"/> so the read
    /// contract and submission contract keep one vocabulary for Case types.
    /// </summary>
    public static string CaseTypeWireName(CaseType caseType)
    {
        if (caseType == CaseType.Triage)
        {
            throw new InvalidDataException("Triage cases are not readable on the Principal API.");
        }

        return PrincipalInstructionVocabulary.WireName(caseType);
    }

    public static string? ClosedWireName(CaseClosureOutcome? outcome) => outcome switch
    {
        null => null,
        CaseClosureOutcome.PrincipalCancelled => "principal-cancelled",
        CaseClosureOutcome.CollisionEngineersRejected => "collision-engineers-rejected",
        _ => throw new InvalidDataException(
            $"Closure outcome '{outcome}' is not eligible for Principal API Case reads.")
    };

    public static string ReportKindWireName(CaseType caseType, CaseWorkKind workKind)
    {
        if (caseType == CaseType.Triage
            || (caseType == CaseType.Inspection && workKind == CaseWorkKind.Audit)
            || !Enum.IsDefined(caseType)
            || !Enum.IsDefined(workKind))
        {
            throw new InvalidDataException(
                $"Unsupported Principal API report work combination ({caseType}, {workKind}).");
        }

        if (CaseWorkPolicy.IsSecondAuditReport(caseType, workKind))
        {
            return "second-audit";
        }

        return CaseWorkPolicy.IsAuditReport(caseType, workKind) ? "audit" : "inspection";
    }

    public static string OutcomeWireName(AssessmentReportOutcome outcome) => outcome switch
    {
        AssessmentReportOutcome.TotalLoss => "total-loss",
        AssessmentReportOutcome.Repairable => "repairable",
        AssessmentReportOutcome.CashInLieu => "cash-in-lieu",
        AssessmentReportOutcome.ContractRepair => "contract-repair",
        _ => throw new InvalidDataException($"Unknown assessment report outcome '{(int)outcome}'.")
    };

    /// <summary>
    /// The Case's activity instant: the greatest of creation, workflow stage
    /// entry, counted-send recording instants and undone declared-mark instants,
    /// ignoring absent parts.
    /// </summary>
    public static DateTimeOffset LastActivityAtUtc(
        DateTimeOffset createdAtUtc,
        DateTimeOffset? stateEnteredAtUtc,
        DateTimeOffset? latestSendRecordedAtUtc,
        DateTimeOffset? latestUndoneDeclaredSendAtUtc)
    {
        var latest = createdAtUtc;
        if (stateEnteredAtUtc is { } stateEntered && stateEntered > latest)
        {
            latest = stateEntered;
        }

        if (latestSendRecordedAtUtc is { } sendRecorded && sendRecorded > latest)
        {
            latest = sendRecorded;
        }

        if (latestUndoneDeclaredSendAtUtc is { } undone && undone > latest)
        {
            latest = undone;
        }

        return latest;
    }

    /// <summary>
    /// Maps one work's frozen snapshot values into the wire report object.
    /// A missing, unparseable or non-reconciling figure throws
    /// <see cref="InvalidDataException"/>: it is never defaulted to zero.
    /// </summary>
    public static PrincipalCaseReportRead MapReport(
        CaseType caseType,
        CaseWorkKind workKind,
        DateTimeOffset sentAtUtc,
        FrozenPrincipalReportSnapshotValues snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        if (string.IsNullOrWhiteSpace(snapshot.OurReference))
        {
            throw new InvalidDataException(
                $"The frozen snapshot of report generation '{snapshot.GenerationId}' has no report reference.");
        }

        var outcome = ParseOutcome(snapshot.GenerationId, snapshot.Outcome);
        var panelLabour = RequireMoney(snapshot.GenerationId, snapshot.PanelLabour, "panelLabour");
        var paintLabour = RequireMoney(snapshot.GenerationId, snapshot.PaintLabour, "paintLabour");
        var materials = RequireMoney(snapshot.GenerationId, snapshot.Materials, "materials");
        var parts = RequireMoney(snapshot.GenerationId, snapshot.Parts, "parts");
        var specialist = RequireMoney(snapshot.GenerationId, snapshot.Specialist, "specialist");
        var net = RequireMoney(snapshot.GenerationId, snapshot.Net, "net");
        var vat = RequireMoney(snapshot.GenerationId, snapshot.Vat, "vat");
        var gross = RequireMoney(snapshot.GenerationId, snapshot.Gross, "gross");

        var labour = panelLabour + paintLabour;
        if (labour + materials + parts + specialist != net || net + vat != gross)
        {
            throw new InvalidDataException(
                $"The frozen snapshot of report generation '{snapshot.GenerationId}' has repair costs that do not reconcile.");
        }

        var repairCosts = new PrincipalCaseReportRepairCosts(
            Labour: TwoDecimals(labour),
            Paint: TwoDecimals(materials),
            Parts: TwoDecimals(parts),
            AdditionalCosts: TwoDecimals(specialist),
            Net: TwoDecimals(net),
            Vat: TwoDecimals(vat),
            Gross: TwoDecimals(gross));

        PrincipalCaseReportTotalLoss? totalLoss = null;
        if (outcome == AssessmentReportOutcome.TotalLoss)
        {
            var preAccidentValue = RequireMoney(snapshot.GenerationId, snapshot.EngineerValue, "engineerValue");
            if (string.IsNullOrWhiteSpace(snapshot.SalvageCategory))
            {
                throw new InvalidDataException(
                    $"The frozen snapshot of report generation '{snapshot.GenerationId}' has no salvage category.");
            }

            var salvageValue = RequireMoney(snapshot.GenerationId, snapshot.SalvageValue, "salvageValue");
            totalLoss = new PrincipalCaseReportTotalLoss(
                PreAccidentValue: TwoDecimals(preAccidentValue),
                SalvageCategory: snapshot.SalvageCategory,
                SalvageValue: TwoDecimals(salvageValue),
                Settlement: TwoDecimals(preAccidentValue - salvageValue));
        }

        return new PrincipalCaseReportRead(
            Reference: snapshot.OurReference,
            Kind: ReportKindWireName(caseType, workKind),
            Outcome: OutcomeWireName(outcome),
            SentAtUtc: sentAtUtc,
            RepairCosts: repairCosts,
            TotalLoss: totalLoss);
    }

    /// <summary>
    /// Parses <c>since</c>: an RFC 3339 instant with an explicit offset
    /// (<c>2026-12-01T09:30:00Z</c>, <c>2026-12-01T10:30:00+01:00</c>) or a
    /// calendar date (<c>2026-12-01</c>, read as 00:00:00 UTC).
    /// </summary>
    public static bool TryParseSince(string? value, out DateTimeOffset utcInstant)
    {
        utcInstant = default;
        if (string.IsNullOrEmpty(value))
        {
            return false;
        }

        if (value.Length == 10)
        {
            if (DateOnly.TryParseExact(
                value,
                "yyyy-MM-dd",
                CultureInfo.InvariantCulture,
                DateTimeStyles.None,
                out var date))
            {
                utcInstant = new DateTimeOffset(date, TimeOnly.MinValue, TimeSpan.Zero);
                return true;
            }

            return false;
        }

        if (value.Length < 20 || (value[10] != 'T' && value[10] != 't'))
        {
            return false;
        }

        // Normalise ASCII 't'/'z' to uppercase so exact formats accept RFC 3339's
        // case-insensitive designators without accepting arbitrary characters.
        var candidate = value;
        if (candidate[10] == 't' || candidate[^1] == 'z')
        {
            var chars = candidate.ToCharArray();
            if (chars[10] == 't')
            {
                chars[10] = 'T';
            }

            if (chars[^1] == 'z')
            {
                chars[^1] = 'Z';
            }

            candidate = new string(chars);
        }

        if (candidate[^1] == 'Z')
        {
            return DateTimeOffset.TryParseExact(
                candidate,
                Rfc3339UtcFormats,
                CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
                out utcInstant);
        }

        if (candidate.Length >= 25
            && candidate[^3] == ':'
            && (candidate[^6] == '+' || candidate[^6] == '-')
            && DateTimeOffset.TryParseExact(
                candidate,
                Rfc3339OffsetFormats,
                CultureInfo.InvariantCulture,
                DateTimeStyles.AdjustToUniversal,
                out utcInstant))
        {
            return true;
        }

        return false;
    }

    private static AssessmentReportOutcome ParseOutcome(Guid generationId, string? raw)
    {
        if (int.TryParse(raw, NumberStyles.None, CultureInfo.InvariantCulture, out var numeric)
            && Enum.IsDefined((AssessmentReportOutcome)numeric))
        {
            return (AssessmentReportOutcome)numeric;
        }

        throw new InvalidDataException(
            $"The frozen snapshot of report generation '{generationId}' has no valid outcome.");
    }

    private static decimal RequireMoney(Guid generationId, string? raw, string fieldName) =>
        decimal.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out var value)
            ? value
            : throw new InvalidDataException(
                $"The frozen snapshot of report generation '{generationId}' has no valid '{fieldName}' figure.");

    private static decimal TwoDecimals(decimal value) =>
        decimal.Round(value, 2, MidpointRounding.AwayFromZero) + 0.00m;
}

public sealed class ListPrincipalCases(
    IPrincipalCaseReadStore store,
    ICursorProtector cursorProtector)
{
    public const string QueryName = "principal.cases.list";
    public const string OrderName = "created-asc,id-asc";

    private readonly IPrincipalCaseReadStore store =
        store ?? throw new ArgumentNullException(nameof(store));

    private readonly ICursorProtector cursorProtector =
        cursorProtector ?? throw new ArgumentNullException(nameof(cursorProtector));

    public async Task<CursorPage<PrincipalCaseRead>> ExecuteAsync(
        ListPrincipalCasesQuery query,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(query);
        ArgumentNullException.ThrowIfNull(query.Credential);
        var actor = PrincipalSubmissionPolicy.Actor(query.Credential);
        // A paused credential still reads its own eligible Cases, matching
        // submission result reads.
        StaffAuthorization.Require(actor, StaffAccessRight.SubmitPrincipalInstruction);

        var limit = CursorPaging.NormalizeLimit(query.Limit);
        var sinceUtc = query.SinceUtc?.ToUniversalTime();
        var scope = CursorPaging.CreateScope(
            QueryName,
            actor,
            OrderName,
            sinceUtc is { } instant ? CursorPaging.EncodeUtcTimestamp(instant) : null,
            limit.ToString(CultureInfo.InvariantCulture));
        var after = Decode(query.Cursor, scope);

        var page = await store.ListAsync(
            query.Credential.PrincipalId,
            sinceUtc,
            after,
            limit,
            cancellationToken);

        return new CursorPage<PrincipalCaseRead>(
            page.Items,
            page.Next is { } next
                ? cursorProtector.Protect(
                    scope,
                    CursorPaging.EncodeUtcTimestamp(next.SortKey),
                    next.Id)
                : null);
    }

    private KeysetPosition? Decode(string? cursor, string scope)
    {
        if (cursor is null)
        {
            return null;
        }

        var (sortKey, id) = cursorProtector.Unprotect(cursor, scope);
        return new KeysetPosition(CursorPaging.DecodeUtcTimestamp(sortKey), id);
    }
}

public sealed class GetPrincipalCase(IPrincipalCaseReadStore store)
{
    private readonly IPrincipalCaseReadStore store =
        store ?? throw new ArgumentNullException(nameof(store));

    public async Task<PrincipalCaseRead?> ExecuteAsync(
        PrincipalCredentialAuthentication credential,
        string reference,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(credential);
        var actor = PrincipalSubmissionPolicy.Actor(credential);
        // A paused credential still reads its own eligible Cases, matching
        // submission result reads.
        StaffAuthorization.Require(actor, StaffAccessRight.SubmitPrincipalInstruction);

        if (!PrincipalCaseReadPolicy.IsValidReference(reference))
        {
            return null;
        }

        return await store.GetByReferenceAsync(credential.PrincipalId, reference, cancellationToken);
    }
}
