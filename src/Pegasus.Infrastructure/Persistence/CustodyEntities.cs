using Pegasus.Core.Assessment;
using Pegasus.Core.Documents;

namespace Pegasus.Infrastructure.Persistence;

internal sealed class CaseDocumentEntity
{
    public Guid Id { get; set; }
    public Guid CaseId { get; set; }
    public int Ordinal { get; set; }
    public string SourceOccurrenceIdentity { get; set; } = string.Empty;

    // The Box folder the document is filed in (CaseCustodyFolders).
    public string CustodyFolder { get; set; } = CaseCustodyFolders.Case;

    // The subfolder of that folder the document is kept in, for a document
    // that is not one of the Case's own documents: null, or the one subfolder
    // a Case's folder has (CaseCustodyFolders.MarketResearch).
    public string? CustodySubfolder { get; set; }

    // The series a regenerated document belongs to: a later document of the
    // same series in the same folder is filed as a new version of its Box file
    // (CaseArtifactCustodyRequest.SeriesIdentity). Null outside any series.
    public string? SeriesIdentity { get; set; }
}

/// <summary>
/// One Case image arrival. An owner can precede the Box write and keeps its
/// hash on removal. Only a proved abandonment can release it. A duplicate
/// keeps its own identity so a staff override can file it exactly once,
/// without taking the first arrival's ownership.
/// </summary>
internal sealed class CaseImageFilingEntity
{
    public Guid Id { get; set; }
    public Guid CaseId { get; set; }
    public string OperationKey { get; set; } = string.Empty;
    public string Sha256 { get; set; } = string.Empty;
    public Guid? IntakeAssetId { get; set; }
    public Guid? StagedReceiptId { get; set; }
    public string? RequestFingerprint { get; set; }
    public bool OwnsHash { get; set; }
    public DateTimeOffset RecordedAtUtc { get; set; }
    public Guid? VersionId { get; set; }
    public DateTimeOffset? ReleasedAtUtc { get; set; }
    public string? OverriddenBy { get; set; }
    public DateTimeOffset? OverriddenAtUtc { get; set; }
}

internal sealed class DocumentVersionEntity
{
    public Guid Id { get; set; }
    public Guid DocumentId { get; set; }
    public int Version { get; set; }
    public string FileName { get; set; } = string.Empty;
    public string MediaType { get; set; } = string.Empty;
    public long ContentLength { get; set; }
    public string Sha256 { get; set; } = string.Empty;
    public string? BoxFileId { get; set; }
    public string? BoxVersionId { get; set; }
    public string? PendingContentStorageKey { get; set; }
    public DocumentCustodyStatus CustodyStatus { get; set; }
    public DateTimeOffset CreatedAtUtc { get; set; }
    public string CreatedBy { get; set; } = string.Empty;
    public bool IsCurrent { get; set; }
    public bool IsLogicallyRemoved { get; set; }
    public string? RemovalReason { get; set; }
    public string? RemovalOperationKey { get; set; }

    /// <summary>
    /// True once when a pending version is recorded that no request will
    /// upload: a mail-linked or directly added file recorded for the Case's
    /// main folder while that Case still has no Box root and before any upload
    /// call begins, or a document Generate report leaves to the Worker. The
    /// sweep offers it on its next run once the document's folder exists,
    /// without the inline grace, and consumes it to false before that one
    /// early upload. Null for older rows and every other path.
    /// </summary>
    public bool? CanFileBeforeInlineGrace { get; set; }

    /// <summary>Whether the Worker read this version as an estimate; null until it has.</summary>
    public bool? IsRecognisedEstimate { get; set; }

    /// <summary>
    /// The format a recognised estimate was read in; null until it has been
    /// read or for a version that is not one, empty when a recognised
    /// version's format could not be determined.
    /// </summary>
    public string? RecognisedEstimateProvider { get; set; }
}

internal sealed class DocumentOccurrenceEntity
{
    public Guid Id { get; set; }
    public Guid CaseId { get; set; }
    public Guid DocumentId { get; set; }
    public Guid VersionId { get; set; }
    public int Ordinal { get; set; }
    public DocumentSemanticRole SemanticRole { get; set; }
    public DocumentSource Source { get; set; }
    public string SourceOccurrenceIdentity { get; set; } = string.Empty;
    public DateTimeOffset RecordedAtUtc { get; set; }
    public string OperationKey { get; set; } = string.Empty;

    /// <summary>Whether the report uses this image; a new image is in it (operator, 26 September 2026).</summary>
    public bool InReport { get; set; } = true;

    /// <summary>The image's place among the images in the report.</summary>
    public int? SupportingOrder { get; set; }
    public short RotationDegrees { get; set; }
    public decimal? CropLeft { get; set; }
    public decimal? CropTop { get; set; }
    public decimal? CropWidth { get; set; }
    public decimal? CropHeight { get; set; }
    public long PreparationVersion { get; set; }
    public string? PreparedBy { get; set; }
    public DateTimeOffset? PreparedAtUtc { get; set; }

    /// <summary>Whether this image prints on a page of its own (v28 P41).</summary>
    public bool PreparationFullPage { get; set; }

    /// <summary>
    /// When the document was marked as an original report, which orders a
    /// Case's marked reports. Null on one filed as the original report at
    /// intake, or marked before the time was kept: those come first. Cleared
    /// when the document's type changes away.
    /// </summary>
    public DateTimeOffset? OriginalReportMarkedAtUtc { get; set; }

    /// <summary>How the marked report's reading ended; null until it has been read.</summary>
    public OriginalReportReadState? OriginalReportReadState { get; set; }
}

/// <summary>
/// One value of one report marked as an original report
/// (<see cref="OriginalReportFields"/>). A standalone Audit's first marked
/// report keeps its four details as the Case's assessment fields instead; every
/// other value of a marked report is here. A row with no value is one somebody
/// cleared, so a later reading does not put it back.
/// </summary>
internal sealed class OriginalReportValueEntity
{
    public Guid OccurrenceId { get; set; }
    public required string FieldPath { get; set; }

    /// <summary>0, or the printed valuation adjustment's place in print order.</summary>
    public int Position { get; set; }
    public string? Value { get; set; }

    /// <summary>The label the report printed beside a valuation adjustment.</summary>
    public string? Label { get; set; }
    public required string RecordedByKind { get; set; }
    public required string RecordedBy { get; set; }
    public DateTimeOffset RecordedAtUtc { get; set; }
}

/// <summary>
/// One entry of the shared image-tag vocabulary (Overview, Close-up, Third
/// party, Reflection and whatever staff add). Global, not case-scoped: the
/// same word means the same thing on every case.
/// </summary>
internal sealed class ImageTagEntity
{
    public Guid Id { get; set; }
    public string Name { get; set; } = string.Empty;
    public string NormalizedName { get; set; } = string.Empty;
    public string Colour { get; set; } = string.Empty;
    public bool IsBuiltIn { get; set; }
    public DateTimeOffset CreatedAtUtc { get; set; }
    public string CreatedBy { get; set; } = string.Empty;
    public string CreateOperationKey { get; set; } = string.Empty;
    public long Version { get; set; }
}

/// <summary>One tag on one image occurrence, with who put it there and when.</summary>
internal sealed class DocumentOccurrenceTagEntity
{
    public Guid OccurrenceId { get; set; }
    public Guid TagId { get; set; }
    public string AppliedByKind { get; set; } = string.Empty;
    public string AppliedBySubjectId { get; set; } = string.Empty;
    public DateTimeOffset AppliedAtUtc { get; set; }
    public string OperationKey { get; set; } = string.Empty;
}
