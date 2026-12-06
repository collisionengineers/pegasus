using System.Text.RegularExpressions;

namespace Pegasus.Core.Intake;

/// <summary>
/// How a document prints the vehicle's odometer reading: the number, the unit
/// and the words that say the figure was not read from the vehicle. Every
/// document reader shares this one vocabulary.
/// </summary>
public static partial class DocumentMileage
{
    /// <summary>
    /// Digits, with a comma or one space between thousands, and an optional
    /// trailing ".0". "approx", "c." and "12k" are not numbers here.
    /// </summary>
    internal const string NumberPattern =
        @"(?<![\d.,])(?:\d{1,3}(?:,\d{3})+|\d{1,3}(?: \d{3})+|\d+)(?:\.0)?(?![\d]|[.,]\d)";

    /// <summary>A printed distance unit.</summary>
    internal const string UnitPattern = @"(?:kilomet(?:re|er)s?|kms?|miles?|mls|mi)\b";

    /// <summary>
    /// A value as an instruction prints it: the number and, where printed, its
    /// unit. A "k" shorthand is not read.
    /// </summary>
    internal const string PrintedValuePattern =
        NumberPattern + @"(?!\s?k\b)(?:\s*" + UnitPattern + ")?";

    /// <summary>
    /// "kilometres" or "miles" as the Case spells them, from the unit a value
    /// ends with; null when it ends with none.
    /// </summary>
    public static string? UnitOf(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        var match = TrailingUnitRegex().Match(value.TrimEnd());
        if (!match.Success)
        {
            return null;
        }

        return match.Groups["unit"].Value.StartsWith('k') || match.Groups["unit"].Value.StartsWith('K')
            ? "kilometres"
            : "miles";
    }

    /// <summary>
    /// Whether the words printed after the figure on its own line make it not
    /// a reading. Only nothing, "Viewed", or "Provided by" (such as by the
    /// repairing garage) leave it a reading; any other words ("Not Viewed",
    /// "Extrapolated", "ESTIMATED", "approx", "est.") make it evidence only.
    /// </summary>
    internal static bool QualifierSaysNotAReading(string? qualifier) =>
        !string.IsNullOrWhiteSpace(qualifier)
        && !ReadingQualifierRegex().IsMatch(qualifier.Trim());

    /// <summary>
    /// Whether the document says in a sentence that its mileage was not read
    /// from the vehicle. The sentences wrap across lines.
    /// </summary>
    internal static bool DocumentSaysNotAReading(string text) =>
        NotAReadingSentenceRegex().IsMatch(text);

    /// <summary>
    /// Whether the document is one of our own reports, which is never read
    /// back as a source: it prints the statement of truth's mileage sentence,
    /// or our e-mail address with the report's Vehicle Data block and its
    /// Odometer cell (<c>AssessmentReportContract.StatementOfTruth3</c>,
    /// <c>AssessmentReportWording.CompanyEmail</c> and <c>VehicleDataHeading</c>).
    /// </summary>
    internal static bool IsOwnReport(string text) =>
        OwnReportSentenceRegex().IsMatch(text)
        || (OwnReportAddressRegex().IsMatch(text)
            && OwnReportVehicleDataRegex().IsMatch(text)
            && OwnReportOdometerRegex().IsMatch(text));

    [GeneratedRegex(@"Our\s+valuation\s+is\s+based\s+on\s+the\s+mileage\s+information\s+provided",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 100)]
    private static partial Regex OwnReportSentenceRegex();

    [GeneratedRegex(@"engineers@collisionengineers\.co\.uk",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 100)]
    private static partial Regex OwnReportAddressRegex();

    [GeneratedRegex(@"Vehicle\s+Data", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 100)]
    private static partial Regex OwnReportVehicleDataRegex();

    [GeneratedRegex(@"\bOdometer\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 100)]
    private static partial Regex OwnReportOdometerRegex();

    [GeneratedRegex(
        @"(?:\d|\s)(?<unit>kilomet(?:re|er)s?|kms?|miles?|mls|mi)\.?$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
        100)]
    private static partial Regex TrailingUnitRegex();

    [GeneratedRegex(@"^(?:Viewed|Provided\s+by(?:\s+.*)?)$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 100)]
    private static partial Regex ReadingQualifierRegex();

    [GeneratedRegex(
        @"estimated\s+mileage\s+from\s+the\s+vehicle'?s'?\s+MOT"
            + @"|mileage\s+researched\s+on\s+the\s+MOT\s+website"
            + @"|mileage\s+has\s+been\s+calculated\s+from\s+online\s+MOT"
            + @"|mileage\s+reading\s+was\s+inaccessible"
            // Our own report's sentences for an online-data or average figure
            // (ReportWording.MileageSentence).
            + @"|mileage\s+has\s+been\s+calculated\s+from\s+online\s+data"
            + @"|mileage\s+has\s+been\s+based\s+on\s+average\s+mileage\s+for\s+the\s+vehicle['\u2019]?s\s+age\s+and\s+type",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
        100)]
    private static partial Regex NotAReadingSentenceRegex();
}
