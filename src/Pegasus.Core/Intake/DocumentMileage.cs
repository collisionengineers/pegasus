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
    /// Whether the words printed on the figure's own line say it is not a
    /// reading: an estimated, extrapolated or researched figure, one based on
    /// MOT data, or an inaccessible odometer. A figure printed alone, "Viewed",
    /// or "Provided by" (such as from the repairing garage) counts as a reading.
    /// </summary>
    internal static bool QualifierSaysNotAReading(string? qualifier) =>
        !string.IsNullOrWhiteSpace(qualifier)
        && NotAReadingQualifierRegex().IsMatch(qualifier);

    /// <summary>
    /// Whether the document says in a sentence that its mileage was not read
    /// from the vehicle. The sentences wrap across lines.
    /// </summary>
    internal static bool DocumentSaysNotAReading(string text) =>
        NotAReadingSentenceRegex().IsMatch(text);

    [GeneratedRegex(
        @"(?:\d|\s)(?<unit>kilomet(?:re|er)s?|kms?|miles?|mls|mi)\.?$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
        100)]
    private static partial Regex TrailingUnitRegex();

    [GeneratedRegex(
        @"\b(?:estimated?|extrapolated|researched|based\s+on\s+MOT|calculated\s+from\s+(?:online\s+)?MOT|inaccessible)\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
        100)]
    private static partial Regex NotAReadingQualifierRegex();

    [GeneratedRegex(
        @"estimated\s+mileage\s+from\s+the\s+vehicle'?s'?\s+MOT"
            + @"|mileage\s+researched\s+on\s+the\s+MOT\s+website"
            + @"|mileage\s+has\s+been\s+calculated\s+from\s+online\s+MOT"
            + @"|mileage\s+reading\s+was\s+inaccessible",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
        100)]
    private static partial Regex NotAReadingSentenceRegex();
}
