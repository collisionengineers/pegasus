using System.Text.RegularExpressions;
using Pegasus.Core.Cases;

namespace Pegasus.Core.Reports;

/// <summary>
/// What a Principal's reports are called, filed and sent: six Case-type and
/// work groups — Inspection only, Audit only, Inspection + Audit's Inspection
/// and Audit reports, and Audit with second Audit's Audit and Second Audit
/// reports — each for a first send and for a re-send, plus Audit only's
/// initial report. A name is text with the tokens <c>{REG}</c>, <c>{CASE
/// REF}</c> and <c>{OUTCOME}</c>, in any letter case. An empty name is the
/// standard name
/// (<see cref="CaseReportDeliveryNaming"/>).
/// </summary>
/// <remarks>
/// A report generated after its work was already sent is filed under its
/// Re-send name; an attachment takes its Re-send name whenever its work was
/// sent before. An initial report (<see cref="AssessmentReportSnapshot.InitialReport"/>)
/// on an Audit only Case takes its Initial name, whatever was sent before;
/// once a second Audit exists, new generations and later sends of the first
/// Audit take the Audit with second Audit name.
/// </remarks>
public sealed record PrincipalReportNames(
    string? InspectionFirst,
    string? InspectionResend,
    string? AuditFirst,
    string? AuditResend,
    string? AuditInitial = null,
    string? SecondAuditFirst = null,
    string? SecondAuditResend = null,
    string? InspectionAndAuditInspectionFirst = null,
    string? InspectionAndAuditInspectionResend = null,
    string? InspectionAndAuditAuditFirst = null,
    string? InspectionAndAuditAuditResend = null,
    string? AuditWithSecondAuditFirst = null,
    string? AuditWithSecondAuditResend = null)
{
    public static PrincipalReportNames None { get; } = new(null, null, null, null);

    /// <summary>The tokens a name may use, as the Report generation tab offers them.</summary>
    public static IReadOnlyList<string> Tokens { get; } = [Registration, CaseReference, Outcome];

    public const string Registration = "REG";
    public const string CaseReference = "CASE REF";
    public const string Outcome = "OUTCOME";

    /// <summary>
    /// Custody's longest file name, the extension included
    /// (<c>CustodyNames.SafeName</c>): a name that could make a longer one
    /// cannot be filed, so it is refused when it is saved.
    /// </summary>
    public const int MaximumFileNameLength = 120;

    /// <summary>The longest value each token can print.</summary>
    private static readonly Dictionary<string, int> LongestValue = new(StringComparer.Ordinal)
    {
        [Registration] = CaseDataLimits.VehicleRegistration,
        // An Audit report's reference: a. + the Case/PO and its -p suffix.
        [CaseReference] = 43,
        [Outcome] = Enum.GetValues<AssessmentReportOutcome>()
            .Max(outcome => CaseReportDeliveryNaming.OutcomeWords(outcome).Length),
    };

    private static readonly Regex TokenPattern = new(@"\{([^{}]*)\}", RegexOptions.CultureInvariant);

    /// <summary>Which report group names this report.</summary>
    public static ReportNameGroup GroupFor(CaseType? caseType, CaseWorkKind workKind, bool hasAuditWork = false) =>
        (caseType ?? CaseType.Inspection, workKind) switch
        {
            (CaseType.Audit, CaseWorkKind.Audit) => ReportNameGroup.SecondAudit,
            (CaseType.Audit, _) => hasAuditWork ? ReportNameGroup.AuditWithSecondAudit : ReportNameGroup.AuditOnly,
            (CaseType.InspectionAndAudit, CaseWorkKind.Audit) => ReportNameGroup.InspectionAndAuditAudit,
            (CaseType.InspectionAndAudit, _) => ReportNameGroup.InspectionAndAuditInspection,
            _ => ReportNameGroup.InspectionOnly,
        };

    /// <summary>The name this group takes, or null for the standard name.</summary>
    public string? For(ReportNameGroup group, bool resend, bool initial = false) => group switch
    {
        ReportNameGroup.InspectionOnly => resend ? InspectionResend : InspectionFirst,
        ReportNameGroup.AuditOnly when initial => AuditInitial,
        ReportNameGroup.AuditOnly => resend ? AuditResend : AuditFirst,
        ReportNameGroup.InspectionAndAuditInspection => resend ? InspectionAndAuditInspectionResend : InspectionAndAuditInspectionFirst,
        ReportNameGroup.InspectionAndAuditAudit => resend ? InspectionAndAuditAuditResend : InspectionAndAuditAuditFirst,
        ReportNameGroup.AuditWithSecondAudit => resend ? AuditWithSecondAuditResend : AuditWithSecondAuditFirst,
        ReportNameGroup.SecondAudit => resend ? SecondAuditResend : SecondAuditFirst,
        _ => throw new ArgumentOutOfRangeException(nameof(group))
    };

    /// <summary>The name this work's report takes, or null for the standard name.</summary>
    public string? For(
        CaseType? caseType,
        CaseWorkKind workKind,
        int sentCount,
        bool initial = false,
        bool hasAuditWork = false) =>
        For(GroupFor(caseType, workKind, hasAuditWork), sentCount > 0, initial);

    /// <summary>
    /// The one shape stored names take: trimmed, empty as none, every token
    /// known and every result short enough to file.
    /// </summary>
    public static PrincipalReportNames Normalize(PrincipalReportNames? names)
    {
        if (names is null)
        {
            return None;
        }
        return new(
            Name(names.InspectionFirst, ReportNameGroup.InspectionOnly),
            Name(names.InspectionResend, ReportNameGroup.InspectionOnly),
            Name(names.AuditFirst, ReportNameGroup.AuditOnly),
            Name(names.AuditResend, ReportNameGroup.AuditOnly),
            Name(names.AuditInitial, ReportNameGroup.AuditOnly),
            Name(names.SecondAuditFirst, ReportNameGroup.SecondAudit),
            Name(names.SecondAuditResend, ReportNameGroup.SecondAudit),
            Name(names.InspectionAndAuditInspectionFirst, ReportNameGroup.InspectionAndAuditInspection),
            Name(names.InspectionAndAuditInspectionResend, ReportNameGroup.InspectionAndAuditInspection),
            Name(names.InspectionAndAuditAuditFirst, ReportNameGroup.InspectionAndAuditAudit),
            Name(names.InspectionAndAuditAuditResend, ReportNameGroup.InspectionAndAuditAudit),
            Name(names.AuditWithSecondAuditFirst, ReportNameGroup.AuditWithSecondAudit),
            Name(names.AuditWithSecondAuditResend, ReportNameGroup.AuditWithSecondAudit));
    }

    /// <summary>
    /// <paramref name="name"/> with each token replaced by its value; a token
    /// with no value leaves nothing. A token is matched in any letter case.
    /// </summary>
    public static string Fill(string name, string caseReference, string? registration, string? outcome)
    {
        ArgumentNullException.ThrowIfNull(name);
        return TokenPattern.Replace(name, match => Canonical(match.Groups[1].Value) switch
        {
            Registration => registration?.Trim() ?? string.Empty,
            CaseReference => caseReference.Trim(),
            Outcome => outcome?.Trim() ?? string.Empty,
            _ => match.Value,
        });
    }

    private static string? Name(string? value, ReportNameGroup group)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }
        var trimmed = value.Trim();
        var longest = trimmed.Length + CaseReportDeliveryNaming.Extension.Length;
        foreach (Match match in TokenPattern.Matches(trimmed))
        {
            var token = Canonical(match.Groups[1].Value);
            if (!LongestValue.TryGetValue(token, out var length))
            {
                throw new ReportNamesException(ReportNamesRule.UnknownToken, group);
            }
            longest += length - match.Length;
        }
        if (longest > MaximumFileNameLength)
        {
            throw new ReportNamesException(ReportNamesRule.TooLong, group);
        }
        return trimmed;
    }

    /// <summary>A token as written, in upper case with its spaces closed to one.</summary>
    private static string Canonical(string token) =>
        string.Join(' ', token.Split(' ', StringSplitOptions.RemoveEmptyEntries)).ToUpperInvariant();
}

public enum ReportNamesRule
{
    UnknownToken,
    TooLong
}

/// <summary>Which report's names a name is: the Report generation settings' six groups.</summary>
public enum ReportNameGroup
{
    InspectionOnly,
    AuditOnly,
    InspectionAndAuditInspection,
    InspectionAndAuditAudit,
    AuditWithSecondAudit,
    SecondAudit
}

/// <summary>A report name that cannot be saved, and the report it is for.</summary>
public sealed class ReportNamesException(ReportNamesRule rule, ReportNameGroup group)
    : ArgumentException("The report names are not valid.")
{
    public ReportNamesRule Rule { get; } = rule;

    public ReportNameGroup Group { get; } = group;
}
