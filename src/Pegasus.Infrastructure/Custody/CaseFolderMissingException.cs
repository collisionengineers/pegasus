namespace Pegasus.Infrastructure.Custody;

/// <summary>A direct Box proof found this exact folder absent, trashed or outside the approved parent.
/// The caller must still check that it is the Case's recorded root before placing a hold.</summary>
internal sealed class CaseFolderMissingException(string folderId)
    : UnauthorizedAccessException("The Box Case folder is absent or outside its expected parent.")
{
    public string FolderId { get; } = folderId;
}
