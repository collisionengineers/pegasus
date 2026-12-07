using System.Text.RegularExpressions;
using Pegasus.Core.Vehicle;

namespace Pegasus.Core.Intake;

/// <summary>
/// A printed mileage value read by <see cref="DocumentMileage.ReadPrinted"/>.
/// </summary>
/// <param name="Value">The figure printed at the start of the value.</param>
/// <param name="Unit">"kilometres" or "miles" where a unit was printed after it, else null.</param>
/// <param name="Words">The words printed after the figure and its unit, or null.</param>
/// <param name="NotReading">Whether those words make the figure not a reading.</param>
/// <param name="Qualifier">The figure's qualifier, as the work's mileage records it.</param>
public sealed record PrintedMileage(
    long Value,
    string? Unit,
    string? Words,
    bool NotReading,
    MileageCandidateQualifier Qualifier);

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
    /// Reads a value printed as a figure, its unit where printed, and any
    /// words after them, such as an instruction's mileage field kept whole
    /// ("48,000 miles estimated"). The words are judged by the same rule as a
    /// report's mileage line (<see cref="QualifierSaysNotAReading"/>), and the
    /// qualifier is <see cref="Qualifier"/>'s. Null when the value does not
    /// start with a figure.
    /// </summary>
    public static PrintedMileage? ReadPrinted(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        var match = LeadingPrintedValueRegex().Match(text);
        if (!match.Success || InstructionFieldEngine.ParseMileage(match.Groups["value"].Value) is not { } value)
        {
            return null;
        }

        var words = match.Groups["words"].Value.Trim();
        var notReading = QualifierSaysNotAReading(words);
        return new(
            value,
            UnitOf(match.Groups["value"].Value),
            words.Length == 0 ? null : words,
            notReading,
            Qualifier(value, text, notReading));
    }

    /// <summary>
    /// The text an instruction reader stores for a mileage line, from the
    /// figure it matched (<paramref name="value"/>, with its unit) and the rest
    /// of that line: the words after it, up to the next column of a flattened
    /// table row. Where nothing (or punctuation alone), "Viewed" or "Provided by" follows, the figure
    /// is a reading and is stored as the figure and unit alone, so the draft
    /// fills with it; any other words are stored with it, so the figure does
    /// not parse and fills nothing, and the Create Case list judges it by
    /// <see cref="ReadPrinted"/>: offered with its word where the words say
    /// estimated, extrapolated or researched, otherwise not offered.
    /// </summary>
    internal static string LineText(string value, string? restOfLine)
    {
        var boundary = restOfLine is null ? null : ColumnBoundaryRegex().Match(restOfLine);
        var words = (boundary is { Success: true } ? restOfLine![..boundary.Index] : restOfLine)?.Trim();
        // Punctuation alone ("45,000 miles.") is not a word.
        return string.IsNullOrEmpty(words)
            || !words.Any(char.IsLetterOrDigit)
            || ReadPrinted($"{value} {words}") is not { NotReading: true }
                ? value
                : $"{value} {words}";
    }

    /// <summary>
    /// The qualifier the work's mileage records for a document figure: a zero
    /// or no figure, a reading, or for a figure that is not a reading the
    /// document's own word, extrapolated, researched or estimated, where its
    /// printed text says one.
    /// </summary>
    public static MileageCandidateQualifier Qualifier(long? value, string? raw, bool notReading)
    {
        if (value == 0) return MileageCandidateQualifier.Zero;
        if (value is null) return MileageCandidateQualifier.Blank;
        if (!notReading) return MileageCandidateQualifier.Reading;
        if (raw?.Contains("extrapolat", StringComparison.OrdinalIgnoreCase) == true) return MileageCandidateQualifier.Extrapolated;
        if (raw?.Contains("research", StringComparison.OrdinalIgnoreCase) == true) return MileageCandidateQualifier.Researched;
        if (raw?.Contains("estimat", StringComparison.OrdinalIgnoreCase) == true) return MileageCandidateQualifier.Estimated;
        return MileageCandidateQualifier.NotReading;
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

    [GeneratedRegex(@"[\t|\r\n]|\s{2,}|\s+:", RegexOptions.CultureInvariant, 100)]
    private static partial Regex ColumnBoundaryRegex();

    [GeneratedRegex(@"^\s*(?<value>" + PrintedValuePattern + @")(?<words>.*)$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Singleline, 100)]
    private static partial Regex LeadingPrintedValueRegex();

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
