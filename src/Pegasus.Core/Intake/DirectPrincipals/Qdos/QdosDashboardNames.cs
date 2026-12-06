namespace Pegasus.Core.Intake;

public sealed partial class QdosInstructionExtractionPolicy
{
    /// <summary>Whether the Principal's retained name explicitly identifies a mileage photo.</summary>
    public static bool NamesDashboardPhoto(string? fileName)
    {
        if (string.IsNullOrWhiteSpace(fileName)) return false;
        var compact = new string(fileName.Where(char.IsLetterOrDigit).ToArray());
        return !compact.Contains("nomileageshown", StringComparison.OrdinalIgnoreCase)
            && !compact.Contains("nomileage", StringComparison.OrdinalIgnoreCase)
            && compact.Contains("mileage", StringComparison.OrdinalIgnoreCase);
    }
}
