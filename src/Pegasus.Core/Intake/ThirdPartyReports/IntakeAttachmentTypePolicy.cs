using System.Text.RegularExpressions;
using Pegasus.Core.Documents;

namespace Pegasus.Core.Intake.ThirdPartyReports;

/// <summary>
/// The type a new Case's mailed attachment is filed with when what it prints
/// says it is not an instruction.
/// Read from the attachment's own retained text, never its file name, except
/// for the one document that prints none (<see cref="ScannedFilingType"/>):
/// <list type="bullet">
/// <item>An Audatex costing that prints no assessment number, the invoice
/// form Exclusive Repair Network sends, is an External estimate. An Audatex
/// report that prints its assessment number is left as filed, so the Worker
/// types it by its header when it reads it.</item>
/// <item>A photo sheet, a PDF whose pages carry only photographs, is Other;
/// the photographs inside it are filed as Image on their own.</item>
/// <item>The documents that come with a vMobility repair: GT Estimate's
/// "Estimate Report w/o images" is an External estimate, vMobility's repair
/// invoice a Repair invoice, and its engineer's fee invoice and Authority Note
/// are Other.</item>
/// </list>
/// Anything else, and any document a report signature claims, has no type
/// here and is filed as an Instruction. A video or an archive prints nothing
/// and is Other. Recognising Audaglass reports changed
/// no filed type, so the Audaglass signature takes no part here.
/// An Audit of an original engineer's report types a recognised report
/// before this rule, from the report reading intake recorded for the file
/// (the Case's custody filing), so it is never an Instruction there.
/// </summary>
public static class IntakeAttachmentTypePolicy
{
    private static readonly Regex AudatexFooter = ThirdPartyRegex.Create(@"\bAudatex\s+System\b");
    private static readonly Regex AssessmentNumber = ThirdPartyRegex.Create(@"\bAssessment\s+Number\b");

    // Laird prints its photo sheet as its own document: its web address and
    // the "Vehicle Images" heading, without any of its report titles. The
    // photo sheet signature denies Laird's address, because a Laird report
    // carries the same heading over its appended photographs.
    private static readonly Regex LairdAddress = ThirdPartyRegex.Create(@"laird-assessors\.com");
    private static readonly Regex VehicleImagesHeading = ThirdPartyRegex.Create(@"\bVehicle\s+Images\b");

    // The documents that come with a vMobility repair. GT Estimate prints its
    // document titles as page headings; a document that only mentions one in
    // prose is not that document.
    private static readonly Regex GtEstimateTitle =
        ThirdPartyRegex.CreateMultiline(@"^[ \t]*Estimate\s+Report\s+w/o\s+images[ \t]*$");
    private static readonly Regex GtEngineerReportTitle =
        ThirdPartyRegex.CreateMultiline(@"^[ \t]*Engineer\s+Report(?:\s+w/o\s+Images)?[ \t]*$");
    private static readonly Regex GtEstimateFooter = ThirdPartyRegex.Create(@"\bGtEstimate\s+Web\b");
    private static readonly Regex AuthorityDetails = ThirdPartyRegex.Create(@"\bAuthority\s+Details\b");
    private static readonly Regex VMobilityClaimNumber = ThirdPartyRegex.Create(@"\bClaim\s+Number\s*:\s*(?<claim>VMG-\d+)\b");
    private static readonly Regex VMobilityIssuer = ThirdPartyRegex.Create(@"\bvMobility\s+Group\s+Limited\b");

    // A charged row prints its description, quantity, price and tax rate:
    // "Labour 1 971.00 20%".
    private const string ChargedRow = @"\s+\d+(?:\.\d+)?\s+[\d,]+\.\d{2}\s+\d+(?:\.\d+)?%";
    private static readonly Regex LabourRow = ThirdPartyRegex.Create(@"\bLabour" + ChargedRow);
    private static readonly Regex EngineeringFeeRow = ThirdPartyRegex.Create(@"\bEngineering\s+Fees?" + ChargedRow);

    // "Collection VMG-106977.pdf" and "collection note (1).pdf".
    private static readonly Regex CollectionNoteFileName =
        ThirdPartyRegex.Create(@"\ACollection(?:\s+note)?(?:\s+(?<claim>VMG-\d+))?(?:\s*\(\d+\))?\.pdf\z");

    /// <summary>
    /// The type <paramref name="documentText"/> gives its attachment, or null
    /// when it is filed as an Instruction.
    /// </summary>
    public static DocumentSemanticRole? FilingType(string? documentText)
    {
        if (string.IsNullOrWhiteSpace(documentText))
        {
            return null;
        }

        var document = ThirdPartySourcePage.Flatten(documentText);
        var signatures = ThirdPartyReportProfiles.FilingSignatures(documentText);
        if (signatures.Any(signature => signature.Role is ThirdPartyDocumentRole.EngineerReport
                or ThirdPartyDocumentRole.VehicleCapture))
        {
            return null;
        }

        if (AudatexFooter.IsMatch(document) && !AssessmentNumber.IsMatch(document))
        {
            return DocumentSemanticRole.ExternalEstimate;
        }

        if (VMobilityRepairType(document, ThirdPartySourcePage.NormalizeLines(documentText), signatures) is { } type)
        {
            return type;
        }

        return signatures switch
        {
            [{ Key: ThirdPartyReportProfiles.ImageEvidenceSignatureKey }] => DocumentSemanticRole.Other,
            [] when LairdAddress.IsMatch(document) && VehicleImagesHeading.IsMatch(document) =>
                DocumentSemanticRole.Other,
            _ => null
        };
    }

    /// <summary>
    /// The type of a document that comes with a vMobility repair, or null when
    /// the text is none of them or more than one: a file that binds several
    /// together, or carries the engineer's report, is filed as before.
    /// </summary>
    private static DocumentSemanticRole? VMobilityRepairType(
        string document,
        string lines,
        IReadOnlyList<ThirdPartyDocumentSignature> signatures)
    {
        if (GtEngineerReportTitle.IsMatch(lines))
        {
            return null;
        }

        var estimate = GtEstimateTitle.IsMatch(lines) && GtEstimateFooter.IsMatch(document);
        var authorityNote = PrincipalMailClassificationPolicy.PrintsAuthorityNoteTitle(lines)
            && AuthorityDetails.IsMatch(document)
            && VMobilityClaimNumber.IsMatch(document);
        var invoice = signatures is [{ Role: ThirdPartyDocumentRole.Invoice }] && VMobilityIssuer.IsMatch(document);
        var repair = invoice && LabourRow.IsMatch(document);
        var engineeringFee = invoice && EngineeringFeeRow.IsMatch(document);
        return (estimate, authorityNote, repair, engineeringFee) switch
        {
            (true, false, false, false) => DocumentSemanticRole.ExternalEstimate,
            (false, false, true, false) => DocumentSemanticRole.RepairInvoice,
            (false, true, false, false) or (false, false, false, true) => DocumentSemanticRole.Other,
            _ => null
        };
    }

    /// <summary>
    /// The type of the vMobility Collection note, a scanned page intake keeps
    /// no text for, or null. Nothing it prints can be read when it is filed, so
    /// it is known by its file name, and only beside a document of the same
    /// message that prints a vMobility claim number, which must be the one the
    /// file name carries when it carries one.
    /// </summary>
    /// <param name="documentText">The attachment's own retained text.</param>
    /// <param name="fileName">The attachment's file name.</param>
    /// <param name="messageTexts">The retained text of every attachment of the message.</param>
    public static DocumentSemanticRole? ScannedFilingType(
        string? documentText,
        string fileName,
        IEnumerable<string?> messageTexts)
    {
        ArgumentNullException.ThrowIfNull(fileName);
        ArgumentNullException.ThrowIfNull(messageTexts);
        if (!string.IsNullOrWhiteSpace(documentText)
            || CollectionNoteFileName.Match(fileName) is not { Success: true } name)
        {
            return null;
        }

        var named = name.Groups["claim"];
        return messageTexts
            .Where(text => !string.IsNullOrWhiteSpace(text))
            .SelectMany(text => VMobilityClaimNumber.Matches(ThirdPartySourcePage.Flatten(text!)))
            .Any(printed => !named.Success
                || string.Equals(printed.Groups["claim"].Value, named.Value, StringComparison.OrdinalIgnoreCase))
                ? DocumentSemanticRole.Other
                : null;
    }

    /// <summary>
    /// The type a new Case's mailed attachment is filed with when nothing it
    /// prints can say: a video or an archive is Other, as a photo sheet is.
    /// Null for any other type, which is filed as an Instruction.
    /// </summary>
    public static DocumentSemanticRole? UnprintedFilingType(string? mediaType) =>
        mediaType is not null
        && (string.Equals(mediaType, IntakeUploadFilePolicy.Mp4MediaType, StringComparison.OrdinalIgnoreCase)
            || string.Equals(mediaType, IntakeUploadFilePolicy.MovMediaType, StringComparison.OrdinalIgnoreCase)
            || IntakeUploadFilePolicy.IsArchiveMediaType(mediaType))
            ? DocumentSemanticRole.Other
            : null;
}
