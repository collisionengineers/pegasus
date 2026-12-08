namespace Pegasus.Core.Intake;

/// <summary>
/// The one owner of the lines that name a file the reader passed over: a
/// file type it does not read, a video over the cap it keeps, an archive it
/// could not or did not open. The reader records each line on the reading as
/// the issue <see cref="IntakeEvidenceSignals.AttachmentNotKept"/>, the
/// receipt keeps it as evidence, and a Case names the file on its history
/// with the same line once the message's files are filed on it. A passed-over
/// file is never dropped silently, and every line is one an operator can read
/// as it stands.
/// </summary>
public static class PassedOverAttachments
{
    /// <summary>The Case history event that names one passed-over file.</summary>
    public const string HistoryEventType = "attachment_not_kept";

    /// <param name="fileName">The file as the message names it; inside an archive, the archive's name and the file's.</param>
    public static string FileTypeNotRead(string fileName) =>
        $"{fileName} was not kept: this file type is not read.";

    public static string VideoOverCap(string fileName) =>
        $"{fileName} was not kept: it is larger than the video Pegasus keeps.";

    public static string ArchiveUnreadable(string fileName) =>
        $"{fileName} could not be opened: it may be password-protected or damaged; its files are not on the Case.";

    public static string ArchiveOverBound(string fileName) =>
        $"{fileName} was not opened: it holds more files, or expands larger, than Pegasus opens.";

    public static string NestedArchive(string fileName) =>
        $"{fileName} was not opened: it is an archive inside an archive.";

    /// <summary>
    /// An archive kind Pegasus does not open, such as RAR or 7Z. The file
    /// itself is kept as an attachment of the message, so it is on the Case.
    /// </summary>
    public static string ArchiveKindNotOpened(string fileName) =>
        $"{fileName} was kept but not opened: Pegasus does not open this kind of archive.";

    /// <summary>The passed-over files a receipt's evidence names, in reading order.</summary>
    public static IReadOnlyList<string> Lines(IReadOnlyList<IntakeEvidence> evidence)
    {
        ArgumentNullException.ThrowIfNull(evidence);
        return evidence
            .Where(item => item.Signal == IntakeEvidenceSignals.AttachmentNotKept)
            .Select(item => item.Detail)
            .ToArray();
    }
}
