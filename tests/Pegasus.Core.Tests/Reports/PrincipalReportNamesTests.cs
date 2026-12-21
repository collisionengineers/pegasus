using Pegasus.Core.Reports;

namespace Pegasus.Core.Tests.Reports;

/// <summary>What a Principal's reports are called, as its report settings save them.</summary>
public sealed class PrincipalReportNamesTests
{
    [Fact]
    public void NamesAreTrimmedAndAnEmptyOneIsTheStandardName()
    {
        var normalized = PrincipalReportNames.Normalize(new(" {REG} Initial ", "  ", null, "{reg}_{case ref}_AUDIT"));

        Assert.Equal(new PrincipalReportNames("{REG} Initial", null, null, "{reg}_{case ref}_AUDIT"), normalized);
        Assert.Equal(PrincipalReportNames.None, PrincipalReportNames.Normalize(null));
        Assert.Equal(normalized, PrincipalReportNames.Normalize(normalized));
    }

    [Theory]
    [InlineData("{ref} Initial")]
    [InlineData("{VRM}")]
    [InlineData("{CASEREF}")]
    public void AnUnknownTokenIsRefusedNamingItsReport(string name)
    {
        var inspection = Assert.Throws<ReportNamesException>(() => PrincipalReportNames.Normalize(new(name, null, null, null)));
        Assert.Equal(ReportNamesRule.UnknownToken, inspection.Rule);
        Assert.Equal(ReportNameGroup.InspectionOnly, inspection.Group);

        var audit = Assert.Throws<ReportNamesException>(() => PrincipalReportNames.Normalize(new(null, null, null, name)));
        Assert.Equal(ReportNameGroup.AuditOnly, audit.Group);

        var inspectionAuditInspection = Assert.Throws<ReportNamesException>(() =>
            PrincipalReportNames.Normalize(new(null, null, null, null, InspectionAndAuditInspectionFirst: name)));
        Assert.Equal(ReportNameGroup.InspectionAndAuditInspection, inspectionAuditInspection.Group);

        var inspectionAuditAudit = Assert.Throws<ReportNamesException>(() =>
            PrincipalReportNames.Normalize(new(null, null, null, null, InspectionAndAuditAuditResend: name)));
        Assert.Equal(ReportNameGroup.InspectionAndAuditAudit, inspectionAuditAudit.Group);

        var auditWithSecondAudit = Assert.Throws<ReportNamesException>(() =>
            PrincipalReportNames.Normalize(new(null, null, null, null, AuditWithSecondAuditFirst: name)));
        Assert.Equal(ReportNameGroup.AuditWithSecondAudit, auditWithSecondAudit.Group);

        var secondAudit = Assert.Throws<ReportNamesException>(() =>
            PrincipalReportNames.Normalize(new(null, null, null, null, SecondAuditFirst: name)));
        Assert.Equal(ReportNameGroup.SecondAudit, secondAudit.Group);
    }

    /// <summary>
    /// The Audit report's Initial name is saved as its First send name is:
    /// trimmed, empty as the standard name, and refused, naming Audit only,
    /// for an unknown token or a result too long to file.
    /// </summary>
    [Fact]
    public void TheInitialNameIsCheckedAsTheAuditsFirstSendNameIs()
    {
        Assert.Equal(
            "{REG}_{CASE REF}_INITIAL",
            PrincipalReportNames.Normalize(new(null, null, null, null, " {REG}_{CASE REF}_INITIAL ")).AuditInitial);
        Assert.Null(PrincipalReportNames.Normalize(new(null, null, null, null, "   ")).AuditInitial);

        var unknown = Assert.Throws<ReportNamesException>(() =>
            PrincipalReportNames.Normalize(new(null, null, null, null, "{VRM} initial")));
        Assert.Equal(ReportNamesRule.UnknownToken, unknown.Rule);
        Assert.Equal(ReportNameGroup.AuditOnly, unknown.Group);

        const string tokens = "{CASE REF} {REG} {OUTCOME}";
        Assert.NotNull(PrincipalReportNames.Normalize(new(null, null, null, null, tokens + new string('x', 36))).AuditInitial);
        var tooLong = Assert.Throws<ReportNamesException>(() =>
            PrincipalReportNames.Normalize(new(null, null, null, null, tokens + new string('x', 37))));
        Assert.Equal(ReportNamesRule.TooLong, tooLong.Rule);
        Assert.Equal(ReportNameGroup.AuditOnly, tooLong.Group);
    }

    /// <summary>
    /// The independent report-name pairs (#2567, #2630) are saved as the
    /// Audit's are: trimmed, empty as the standard name, and refused, naming
    /// their own group, for an unknown token or a result too long to file.
    /// </summary>
    [Fact]
    public void TheNewReportNameGroupsAreCheckedPerGroup()
    {
        var normalized = PrincipalReportNames.Normalize(
            new(
                null, null, null, null,
                SecondAuditFirst: " {REG}_{CASE REF}_SECOND ",
                SecondAuditResend: "   ",
                InspectionAndAuditInspectionFirst: " {REG}_IA_INSP ",
                InspectionAndAuditInspectionResend: " {REG}_IA_INSP. ",
                InspectionAndAuditAuditFirst: " {REG}_IA_AUDIT ",
                InspectionAndAuditAuditResend: "  ",
                AuditWithSecondAuditFirst: " {REG}_PAIRED_AUDIT ",
                AuditWithSecondAuditResend: " {REG}_PAIRED_AUDIT. "));
        Assert.Equal(
            new PrincipalReportNames(
                null, null, null, null, null,
                "{REG}_{CASE REF}_SECOND", null,
                "{REG}_IA_INSP", "{REG}_IA_INSP.",
                "{REG}_IA_AUDIT", null,
                "{REG}_PAIRED_AUDIT", "{REG}_PAIRED_AUDIT."),
            normalized);

        const string tokens = "{CASE REF} {REG} {OUTCOME}";
        Assert.NotNull(PrincipalReportNames.Normalize(
            new(null, null, null, null, SecondAuditResend: tokens + new string('x', 36))).SecondAuditResend);
        Assert.Equal(ReportNameGroup.SecondAudit, Assert.Throws<ReportNamesException>(() =>
            PrincipalReportNames.Normalize(new(null, null, null, null, SecondAuditFirst: tokens + new string('x', 37)))).Group);

        Assert.Equal(ReportNameGroup.InspectionAndAuditInspection, Assert.Throws<ReportNamesException>(() =>
            PrincipalReportNames.Normalize(new(null, null, null, null, InspectionAndAuditInspectionResend: tokens + new string('x', 37)))).Group);
        Assert.Equal(ReportNameGroup.InspectionAndAuditAudit, Assert.Throws<ReportNamesException>(() =>
            PrincipalReportNames.Normalize(new(null, null, null, null, InspectionAndAuditAuditFirst: tokens + new string('x', 37)))).Group);
        Assert.Equal(ReportNameGroup.AuditWithSecondAudit, Assert.Throws<ReportNamesException>(() =>
            PrincipalReportNames.Normalize(new(null, null, null, null, AuditWithSecondAuditResend: tokens + new string('x', 37)))).Group);
    }

    /// <summary>
    /// A name is refused when its longest result could not be filed: its
    /// text with each token at its longest value, and the extension, within
    /// custody's 120 characters.
    /// </summary>
    [Fact]
    public void ANameTooLongToFileIsRefused()
    {
        // 43 (reference) + 1 + 20 (registration) + 1 + 15 (outcome) + 4 (.pdf) = 84.
        const string tokens = "{CASE REF} {REG} {OUTCOME}";
        Assert.NotNull(PrincipalReportNames.Normalize(new(tokens + new string('x', 36), null, null, null)).InspectionFirst);

        var refused = Assert.Throws<ReportNamesException>(() =>
            PrincipalReportNames.Normalize(new(null, tokens + new string('x', 37), null, null)));
        Assert.Equal(ReportNamesRule.TooLong, refused.Rule);
        Assert.Equal(ReportNameGroup.InspectionOnly, refused.Group);
    }
}
