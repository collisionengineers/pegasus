namespace Pegasus.Infrastructure.Custody;

/// <summary>A direct Box proof found this exact folder absent or trashed, with the approved root readable.
/// The caller must still check that it is the Case's recorded root before placing a hold.</summary>
internal sealed class CaseFolderMissingException(string folderId)
    : UnauthorizedAccessException("The Box Case folder is absent or in the trash.")
{
    public string FolderId { get; } = folderId;
}
