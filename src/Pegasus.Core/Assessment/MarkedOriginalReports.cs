namespace Pegasus.Core.Assessment;

/// <summary>One printed valuation adjustment, under the label the report printed beside it.</summary>
public sealed record OriginalReportAdjustment(string? Label, string Amount);

/// <summary>
/// One report marked as an original report on a Case, with every value kept for
/// it (<see cref="OriginalReportFields"/>), read from it or entered by staff.
/// A value it does not have is absent from <paramref name="Values"/>.
/// </summary>
public sealed record MarkedOriginalReport(
    Guid OccurrenceId,
    string FileName,
    OriginalReportReadState? ReadState,
    IReadOnlyDictionary<string, string> Values,
    IReadOnlyList<OriginalReportAdjustment> Adjustments)
{
    /// <summary>Whether anything was read from it or entered for it.</summary>
    public bool HasValues => Values.Count > 0 || Adjustments.Count > 0;

    /// <summary>
    /// Whether Pegasus tried it and could read nothing, and nobody has entered
    /// a value since. A report still to be read, or waiting for its text, is
    /// not one that could not be read.
    /// </summary>
    public bool CouldNotBeRead =>
        !HasValues
        && ReadState is OriginalReportReadState.NotRecognised or OriginalReportReadState.Unreadable;

    public string? Value(string path) => Values.GetValueOrDefault(path);
}

/// <summary>A Case's marked original reports, in the order they were marked.</summary>
public interface IMarkedOriginalReportQueries
{
    Task<IReadOnlyList<MarkedOriginalReport>> ListAsync(Guid caseId, CancellationToken cancellationToken);
}
