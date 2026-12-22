namespace Pegasus.Web.Presentation;

/// <summary>The Split images dialog of a Vehicle images record or an Unidentified item.</summary>
public sealed record SplitImagesDialog(Guid RecordId, IReadOnlyDictionary<string, string> HiddenFields)
{
    public const string FormId = "split-images-form";
}
