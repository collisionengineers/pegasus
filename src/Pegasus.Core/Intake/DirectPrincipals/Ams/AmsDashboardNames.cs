namespace Pegasus.Core.Intake;

public sealed partial class AmsInstructionExtractionPolicy
{
    /// <summary>Whether the Principal's retained name explicitly identifies a mileage photo.</summary>
    public static bool NamesDashboardPhoto(string? fileName) =>
        !string.IsNullOrWhiteSpace(fileName)
        && Path.GetFileNameWithoutExtension(fileName).StartsWith("Podometer", StringComparison.OrdinalIgnoreCase);
}
