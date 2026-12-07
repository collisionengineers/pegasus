using System.Globalization;
using System.Text.RegularExpressions;

namespace Pegasus.Core.ImageIntake;

public sealed record DashboardTextBox(int Left, int Top, int Right, int Bottom);
public sealed record DashboardTextLine(string Text, double Confidence, DashboardTextBox Box);
public enum DashboardMileageUnit { Unknown, Miles, Kilometres }
public enum DashboardDeclineReason { NoCandidate, LowConfidence, NoBand, Ambiguous, AmbiguousUnit, ArtifactMissing, ArtifactReadFailure, ArtifactIntegrityFailure, RecognitionFailure, ImageDimensionsExcessive, TimedOut }
public sealed record DashboardMileageBand(double FloorMiles, double CeilingMiles);
public sealed record DashboardMileageRead(int Figure, DashboardMileageUnit Unit, DashboardTextLine Line);
public sealed record DashboardMileageParseResult(DashboardMileageRead? Read, DashboardDeclineReason? DeclineReason);

/// <summary>Frozen display-line rules; the optional band does not establish the source of a figure.</summary>
public static class DashboardMileageParser
{
    private const string Unit = @"(?:miles|mile|mls|mles|mi|kms|km|ml|m)";
    private const string Number = @"(?:[0-9]{4,7}|[0-9]{1,3},[0-9]{3})";
    private const string Value = @"(?<num>" + Number + @")(?:\.(?<tenth>[0-9]))?\s*(?<unit>" + Unit + @")?";
    private const string TripValue = @"(?:(?:trip\s*(?:[ab]\s*[:=]?\s*)?|[ab]\s*[:=]?\s*)[0-9]{1,7}(?:\.[0-9])?|[0-9]{1,7}\.[0-9])(?:\s*" + Unit + @")?";
    private const string Prefix = @"\s*(?<label>total|odometer|odo)?\s*(?<colon>:)?\s*";
    private const RegexOptions Options = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;
    private static readonly Regex Normal = new(@"^" + Prefix + Value + @"\s*$", Options);
    private static readonly Regex Trail = new(@"^" + Prefix + Value + @"\s+" + TripValue + @"\s*$", Options);
    private static readonly Regex Lead = new(@"^\s*" + TripValue + @"\s+" + Prefix + Value + @"\s*$", Options);
    private static readonly Regex Label = new(@"^\s*(total|odometer|odo)\s*:?\s*$", Options);
    private static readonly Regex Trip = new(@"^\s*(?:trip\b|[ab]\s*[:=]?(?=\s|[0-9]))", Options);

    // Rules 1-2: input lines, exact grammar, and trip-line exclusion.
    public static DashboardMileageParseResult Parse(
        IReadOnlyList<DashboardTextLine> lines,
        DashboardMileageBand? band = null,
        bool requireBand = false)
    {
        var valid = lines.Where(line => !string.IsNullOrWhiteSpace(line.Text)).ToArray();
        var labels = valid.Where(line => line.Confidence >= 0.85 && Label.IsMatch(line.Text)).ToArray();
        var candidates = new List<Candidate>();
        var lowConfidence = false;
        foreach (var line in valid)
        {
            var text = line.Text.Trim();
            var lead = Lead.Match(text);
            if (Trip.IsMatch(text) && !lead.Success)
            {
                continue;
            }

            var match = Normal.Match(text);
            if (!match.Success) match = Trail.Match(text);
            if (!match.Success) match = lead;
            if (!match.Success) continue;

            // Rule 3: a separate label must touch the same baseline.
            var labelled = match.Groups["label"].Success || labels.Any(label => AdjacentLabel(label.Box, line.Box));
            var rawUnit = match.Groups["unit"].Value.ToLowerInvariant();
            var unit = rawUnit switch
            {
                "km" or "kms" => DashboardMileageUnit.Kilometres,
                "mi" or "mile" or "miles" or "mls" or "mles" => DashboardMileageUnit.Miles,
                _ => DashboardMileageUnit.Unknown
            };
            var figure = int.Parse(match.Groups["num"].Value.Replace(",", "", StringComparison.Ordinal), CultureInfo.InvariantCulture);
            if (figure is < 1000 or > 999999) continue;

            // Rule 4: bare four-digit values require a label, unit token, or a nearby decimal line.
            var nearbyTrip = valid.Any(other => !ReferenceEquals(other, line)
                && other.Confidence >= 0.85
                && Normal.Match(other.Text.Trim()) is { Success: true } otherMatch
                && otherMatch.Groups["tenth"].Success
                && Nearby(line.Box, other.Box));
            if (figure < 10000 && !labelled && rawUnit.Length == 0 && !nearbyTrip) continue;
            var threshold = match.Groups["colon"].Success && unit != DashboardMileageUnit.Unknown ? 0.82 : 0.85;
            if (line.Confidence < threshold)
            {
                lowConfidence = true;
                continue;
            }

            candidates.Add(new Candidate(figure, unit, line, match.Groups["tenth"].Success));
        }

        // Rule 5: a nearby whole candidate makes a decimal candidate a trip.
        var whole = candidates.Where(candidate => !candidate.Fractional).ToArray();
        candidates.RemoveAll(candidate => candidate.Fractional && whole.Any(other => Nearby(candidate.Line.Box, other.Line.Box)));

        // Rule 6: the caller supplies a band; unknown units try both interpretations.
        if (requireBand && band is null) return Declined(DashboardDeclineReason.NoBand);
        if (band is not null)
        {
            var filtered = new List<Candidate>();
            foreach (var candidate in candidates)
            {
                var miles = candidate.Unit != DashboardMileageUnit.Kilometres && InBand(candidate.Figure, band);
                var kilometres = candidate.Unit != DashboardMileageUnit.Miles && InBand(candidate.Figure / 1.609344, band);
                if (!miles && !kilometres) continue;
                var unit = miles == kilometres ? DashboardMileageUnit.Unknown
                    : miles ? DashboardMileageUnit.Miles : DashboardMileageUnit.Kilometres;
                filtered.Add(candidate with { Unit = unit });
            }

            candidates = filtered;
        }

        if (candidates.Count == 0)
            return Declined(lowConfidence && band is null && !requireBand
                ? DashboardDeclineReason.LowConfidence : DashboardDeclineReason.NoCandidate);

        // Rule 7: all remaining figures and known units must agree; preserve the winning line.
        if (candidates.Select(candidate => candidate.Figure).Distinct().Skip(1).Any())
            return Declined(DashboardDeclineReason.Ambiguous);
        var units = candidates.Select(candidate => candidate.Unit)
            .Where(value => value != DashboardMileageUnit.Unknown).Distinct().ToArray();
        if (units.Length > 1) return Declined(DashboardDeclineReason.AmbiguousUnit);
        var winner = candidates.OrderByDescending(candidate => candidate.Line.Confidence)
            .ThenBy(candidate => candidate.Line.Box.Top)
            .ThenBy(candidate => candidate.Line.Box.Left)
            .ThenBy(candidate => candidate.Line.Text, StringComparer.Ordinal).First();
        return new(new(winner.Figure, units.Length == 0 ? DashboardMileageUnit.Unknown : units[0], winner.Line), null);
    }

    private static bool InBand(double miles, DashboardMileageBand band) => miles >= band.FloorMiles && miles <= band.CeilingMiles;
    private static bool AdjacentLabel(DashboardTextBox label, DashboardTextBox value)
    {
        var height = Math.Max(1, Math.Max(label.Bottom - label.Top, value.Bottom - value.Top));
        var gap = value.Left - label.Right;
        return gap >= -2 && gap <= 2 * height && Math.Abs(value.Bottom - label.Bottom) <= 0.25 * height;
    }

    private static bool Nearby(DashboardTextBox first, DashboardTextBox second)
    {
        var height = Math.Max(1, Math.Max(first.Bottom - first.Top, second.Bottom - second.Top));
        var dx = Math.Max(0, Math.Max(first.Left, second.Left) - Math.Min(first.Right, second.Right));
        var dy = Math.Max(0, Math.Max(first.Top, second.Top) - Math.Min(first.Bottom, second.Bottom));
        return dx <= 3 * height && dy <= 3 * height;
    }

    private static DashboardMileageParseResult Declined(DashboardDeclineReason reason) => new(null, reason);
    private sealed record Candidate(int Figure, DashboardMileageUnit Unit, DashboardTextLine Line, bool Fractional);
}
