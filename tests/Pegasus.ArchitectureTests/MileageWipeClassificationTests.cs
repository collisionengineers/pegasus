namespace Pegasus.ArchitectureTests;

public sealed class MileageWipeClassificationTests
{
    [Theory]
    [InlineData("WorkMileageCandidates")]
    [InlineData("WorkMileageDecisions")]
    [InlineData("WorkMileageEmptyStates")]
    [InlineData("DashboardMileageReadings")]
    [InlineData("IntakeRecordNotes")]
    public void MileageAndIntakeNotesAreClassifiedAsWipedCaseData(string table)
    {
        var script = File.ReadAllText(Path.Combine(RepositoryRoot.Find(), "scripts", "Invoke-IntakeDataWipe.ps1"));
        var start = script.IndexOf("$wipeTables = @(", StringComparison.Ordinal);
        var end = script.IndexOf(')', start);
        Assert.True(start >= 0 && end > start);
        Assert.Contains($"'{table}'", script[start..end], StringComparison.Ordinal);
    }
}
