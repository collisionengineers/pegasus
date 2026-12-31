using System.Security.Cryptography;
using System.Text;
using Pegasus.Core.Custody;
using Pegasus.Core.Documents;
using Pegasus.Core.Identity;
using Pegasus.Core.Intake.ThirdPartyReports;

namespace Pegasus.Core.Intake;

/// <summary>
/// Files the retained evidence from a system-associated receipt on its already
/// matched Case: its source email, its documents and its selected photographs.
/// A receipt filed here is not held; holding custody and Case custody use
/// different operation identities, and confirmation in the holding area is
/// not filing. Once filed, an open Audit awaiting its original report has it
/// recognised among the filed files. A recording that waits for a
/// Case editor neither fails nor holds back the filing:
/// <see cref="RetryDeferredOriginalReportRecognition"/> records it once the
/// lease ends (#1981). A definitive instruction then fills the Case's empty
/// details (<see cref="InstructionCaseFill"/>); a failed fill throws to the
/// receipt's processing retry, and the files stay filed.
/// </summary>
public sealed class PromoteAssociatedIntakeCaseEvidence(
    IIntakeArtifactStore artifactStore,
    ICaseArtifactCustody custody,
    IAutomaticCaseEvidencePromotionStore promotionStore,
    RecogniseFiledOriginalReport? recogniseOriginalReport = null,
    FillCaseFromVehicleCapture? captureFill = null,
    IFillCaseFromInstruction? instructionFill = null)
{
    private static readonly ActionActor SystemWorkerActor =
        ActionActor.SystemWorker("intake-processing");

    public async Task<AutomaticCaseEvidencePromotionOutcome> ExecuteAsync(
        IntakeReceipt receipt,
        long? associationVersion = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(receipt);
        if (receipt.CurrentCaseId is not { } caseId)
        {
            return AutomaticCaseEvidencePromotionOutcome.NotApplicable;
        }

        // A registered Image intake reaches the Case through its merge: the
        // fold moves the Vehicle images folder into the Case folder and files
        // what it held, documents and photographs alike, on the Case. Filing them here as well would place them on the Case twice.
        if (receipt.Decision == IntakeDecision.ImageIntakeRegistered)
        {
            return AutomaticCaseEvidencePromotionOutcome.NotApplicable;
        }

        var outcome = await FileAsync(receipt, caseId, associationVersion, cancellationToken);
        if (outcome != AutomaticCaseEvidencePromotionOutcome.Failed)
        {
            if (recogniseOriginalReport is not null)
            {
                await recogniseOriginalReport.ExecuteAsync(caseId, receipt, cancellationToken);
            }

            // A capture PDF's vehicle identity fills the Case its evidence
            // joined; a receipt without one fills nothing.
            if (captureFill is not null)
            {
                await captureFill.ExecuteAsync(caseId, receipt.Id, cancellationToken);
            }

            // A later definitive instruction fills the details its Case has
            // empty, whoever linked it.
            if (instructionFill is not null
                && InstructionCaseFill.IsDefinitive(
                    receipt.Decision, receipt.ExtractionPolicyKey, receipt.InstructionDraft is not null))
            {
                await instructionFill.FillAsync(caseId, receipt.Id, cancellationToken);
            }
        }

        return outcome;
    }

    private async Task<AutomaticCaseEvidencePromotionOutcome> FileAsync(
        IntakeReceipt receipt,
        Guid caseId,
        long? associationVersion,
        CancellationToken cancellationToken)
    {
        // A matched follow-up is filed whether or not it carries photographs:
        // its email and documents belong on the Case too (operator, 23 September 2026).
        // A receipt that retained nothing has nothing to file.
        if (receipt.AssetRecords.Count == 0)
        {
            return AutomaticCaseEvidencePromotionOutcome.NotApplicable;
        }
        var assets = SelectAssets(receipt, associationVersion is not null);
        if (assets.Length == 0)
        {
            return AutomaticCaseEvidencePromotionOutcome.NotApplicable;
        }

        // The first occurrence of a hash wins the reservation. Prefer the
        // attachment over an embedded copy even when its asset id sorts
        // later. Keep every placement for the decision and retain the
        // receipt's own order for the actual writes and proofs below.
        var pictures = InstructionEvidenceImages.Ordered(assets).Select(asset => asset.Id).ToArray();
        var preparation = await promotionStore.PrepareAsync(
            new(
                receipt.Id,
                caseId,
                pictures.Union(assets.Select(asset => asset.Id)).ToArray(),
                pictures.Length != 0,
                PhotoCapture.PhotoCaptureIntakeRules.DefersCaseImageCompletion(receipt.SourceIdentity.Channel),
                associationVersion),
            cancellationToken);
        if (preparation.Disposition != AutomaticCaseEvidencePromotionPreparationDisposition.Ready)
        {
            return AutomaticCaseEvidencePromotionOutcome.NotApplicable;
        }

        // Proofs and completion count only the admitted part of the original plan.
        var pending = preparation.WaitingAssetIds is { Count: > 0 };
        if (preparation.WaitingAssetIds is { Count: > 0 } waiting)
        {
            assets = [.. assets.Where(asset => !waiting.Contains(asset.Id))];
        }
        if (preparation.SkippedAssetIds is { Count: > 0 } skipped)
        {
            assets = [.. assets.Where(asset => !skipped.Contains(asset.Id))];
            if (assets.Length == 0)
            {
                return pending ? AutomaticCaseEvidencePromotionOutcome.Pending
                    : AutomaticCaseEvidencePromotionOutcome.AlreadyHeld;
            }
        }
        // A file removed from the Case is not filed again: nothing is left
        // to file for it (operator, 31 December 2026).
        if (preparation.RemovedAssetIds is { Count: > 0 } removed)
        {
            assets = [.. assets.Where(asset => !removed.Contains(asset.Id))];
            if (assets.Length == 0)
            {
                return pending ? AutomaticCaseEvidencePromotionOutcome.Pending
                    : AutomaticCaseEvidencePromotionOutcome.NotApplicable;
            }
        }
        var failed = false;
        var incomplete = false;
        var failures = new List<CaseEvidenceFileFailure>();
        await using var batch = custody.BeginDocumentBatch();
        foreach (var asset in assets)
        {
            var retained = await RetainAssetAsync(receipt, asset, preparation, associationVersion,
                completionProofs: null, failures, cancellationToken);
            if (retained is null)
            {
                continue;
            }
            pending |= retained.Disposition is CaseArtifactCustodyDisposition.Pending
                or CaseArtifactCustodyDisposition.Unknown;
            failed |= retained.Disposition == CaseArtifactCustodyDisposition.Failed;
        }

        // Confirmed files are proved again as a set after all writes finish.
        // A sibling's remote failure then belongs to that sibling and cannot
        // roll back another file's already committed confirmation.
        if (associationVersion is not null && !pending && !failed && failures.Count == 0)
        {
            var proofs = new List<CaseArtifactFilingProof>();
            for (var index = 0; index < assets.Length; index++)
            {
                var asset = assets[index];
                var finish = index == assets.Length - 1 && failures.Count == 0 && !pending && !failed;
                var retained = await RetainAssetAsync(receipt, asset, preparation, associationVersion,
                    finish ? proofs.ToArray() : null, failures, cancellationToken);
                if (retained is null)
                {
                    continue;
                }
                pending |= retained.Disposition is CaseArtifactCustodyDisposition.Pending
                    or CaseArtifactCustodyDisposition.Unknown;
                failed |= retained.Disposition == CaseArtifactCustodyDisposition.Failed;
                incomplete |= retained.FilingIncomplete;
                if (retained.Disposition == CaseArtifactCustodyDisposition.Confirmed && retained.FilingProof is { } proof)
                {
                    proofs.Add(proof);
                }
                else if (retained.Disposition == CaseArtifactCustodyDisposition.Confirmed)
                {
                    failures.Add(new(asset.Id, "artifact_integrity_failure"));
                }
            }
        }

        if (failures.Count > 0)
        {
            throw new CaseEvidenceFileFailuresException(failures);
        }
        if (incomplete)
        {
            throw new IntakeDependencyUnavailableException("The associated Case is no longer safe for evidence filing.");
        }

        return failed ? AutomaticCaseEvidencePromotionOutcome.Failed
            : pending ? AutomaticCaseEvidencePromotionOutcome.Pending
            : AutomaticCaseEvidencePromotionOutcome.Confirmed;
    }

    private async Task<CaseArtifactCustodyResult?> RetainAssetAsync(
        IntakeReceipt receipt,
        IntakeAssetRecord asset,
        AutomaticCaseEvidencePromotionPreparation preparation,
        long? associationVersion,
        CaseArtifactFilingProof[]? completionProofs,
        List<CaseEvidenceFileFailure> failures,
        CancellationToken cancellationToken)
    {
        ReadOnlyMemory<byte> content;
        try
        {
            if (!HasUsableMetadata(asset))
            {
                throw new IntakeArtifactIntegrityException();
            }
            content = await artifactStore.ReadAsync(asset.StorageKey, cancellationToken)
                ?? throw new FileNotFoundException($"The retained intake asset '{asset.Id}' is unavailable.");
            Verify(asset, content.Span);
        }
        catch (Exception exception) when (associationVersion is not null && IntakeExceptionPolicy.IsRecoverable(exception))
        {
            failures.Add(new(asset.Id, exception is IntakeArtifactIntegrityException
                ? "artifact_integrity_failure" : "artifact_read_failure", exception));
            return null;
        }
        await using var stream = DocumentContentCachePublisherExtensions.StreamOf(content);
        try
        {
            return await custody.RetainAsync(
                new(
                    SystemWorkerActor,
                    preparation.CaseId,
                    receipt.Id,
                    asset.Id.ToString("N"),
                    AutomaticCaseEvidencePromotionOperationKey.For(
                        preparation.CaseId, receipt.Id, asset.Id),
                    asset.FileName,
                    asset.MediaType,
                    asset.ContentLength,
                    asset.ContentHash,
                    stream,
                    // A file a member of staff uploaded to a declared Case
                    // takes the type they chose for it;
                    // a photo link's file the type its capture declared by its
                    // kind, with or without a Case when it arrived.
                    IntakeCaseEvidenceRoles.ForReceipt(asset, receipt.SourceIdentity.Channel,
                        receipt.HasDeclaredDestination, receipt.DeclaredDocumentType),
                    DocumentSource.Intake,
                    preparation.ExpectedCaseVersion,
                    IsAutomaticIntakeEvidencePromotion: true,
                    PromotionSourceChannel: receipt.SourceIdentity.Channel,
                    // The bytes were just read, and verified, from this copy.
                    RetainedStorageKey: asset.StorageKey,
                    ExpectedAssociationVersion: associationVersion,
                    CompletionProofs: completionProofs,
                    ImageReservationId: preparation.Reservations is { } reservations
                        && reservations.TryGetValue(asset.Id, out var id) ? id : null), cancellationToken);
        }
        catch (CaseArtifactRemovedException)
        {
            // Removed from the Case since the plan was read: nothing is left
            // to file for it, and the next plan names it as removed.
            return null;
        }
        catch (Exception exception) when (associationVersion is not null
            && exception is (IntakeArtifactIntegrityException or InvalidDataException or FileNotFoundException
                or IntakeDependencyUnavailableException))
        {
            failures.Add(new(asset.Id, exception switch
            {
                FileNotFoundException => "artifact_read_failure",
                IntakeDependencyUnavailableException => "intake_processing_failure",
                _ => "artifact_integrity_failure"
            }, exception));
            return null;
        }
    }

    private static IntakeAssetRecord[] SelectAssets(IntakeReceipt receipt, bool includeInvalid)
    {
        if (IntakeFileIdentity.SourceAsset(receipt) is null)
        {
            throw new IntakeArtifactIntegrityException();
        }
        return IntakeFileIdentity.Ordered(receipt)
            .Where(asset => asset.Kind == IntakeAssetKind.Source
                && asset.Disposition == IntakeAssetDisposition.Source
                || asset.Kind == IntakeAssetKind.Attachment
                && asset.Disposition == IntakeAssetDisposition.Attachment
                || InstructionEvidenceImages.IsImage(asset.MediaType))
            .Where(asset => includeInvalid || HasUsableMetadata(asset))
            .DistinctBy(asset => asset.Id)
            .ToArray();
    }

    private static bool HasUsableMetadata(IntakeAssetRecord asset) =>
        asset.ContentLength > 0 && asset.ContentHash.Length == 64
        && !string.IsNullOrWhiteSpace(asset.StorageKey)
        && !string.IsNullOrWhiteSpace(asset.FileName)
        && !string.IsNullOrWhiteSpace(asset.MediaType);

    private static void Verify(IntakeAssetRecord asset, ReadOnlySpan<byte> content)
    {
        if (content.Length != asset.ContentLength
            || !string.Equals(
                Convert.ToHexString(SHA256.HashData(content)), asset.ContentHash,
                StringComparison.OrdinalIgnoreCase))
        {
            throw new IntakeArtifactIntegrityException();
        }
    }
}

/// <param name="Cause">The exception that failed the file, kept so the attempt's one diagnostic names it; none for a confirmation that came back without its proof.</param>
internal sealed record CaseEvidenceFileFailure(Guid AssetId, string FailureCode, Exception? Cause = null);

internal sealed class CaseEvidenceFileFailuresException(List<CaseEvidenceFileFailure> failures) : Exception
{
    public IReadOnlyList<CaseEvidenceFileFailure> Failures { get; } = failures;
}

public enum AutomaticCaseEvidencePromotionOutcome
{
    NotApplicable,
    Pending,
    Failed,
    Confirmed,
    AlreadyHeld
}

public enum AutomaticCaseEvidencePromotionPreparationDisposition
{
    NotApplicable,
    Ready
}

/// <param name="RemovedAssetIds">
/// The planned files that were recorded on the Case and have since been
/// removed from it. Nothing is left to file for one.
/// </param>
public sealed record AutomaticCaseEvidencePromotionPreparation(
    AutomaticCaseEvidencePromotionPreparationDisposition Disposition,
    Guid CaseId = default,
    long ExpectedCaseVersion = 0,
    IReadOnlyDictionary<Guid, Guid>? Reservations = null,
    IReadOnlyCollection<Guid>? SkippedAssetIds = null,
    IReadOnlyCollection<Guid>? WaitingAssetIds = null,
    IReadOnlyCollection<Guid>? RemovedAssetIds = null);

/// <param name="DefersCaseImageCompletion">
/// A photo link's photos complete the Case's images when the capture settles,
/// not as each one files. False, the default, for every other receipt,
/// and for every plan recorded before the flag existed.
/// </param>
public sealed record AutomaticCaseEvidencePromotionRequest(
    Guid IntakeReceiptId,
    Guid CaseId,
    IReadOnlyList<Guid> AssetIds,
    bool HasSelectedPhotographs,
    bool DefersCaseImageCompletion = false,
    long? AssociationVersion = null);

public sealed record AutomaticCaseEvidencePromotionPlan(
    IReadOnlyList<Guid> AssetIds,
    bool HasSelectedPhotographs,
    bool DefersCaseImageCompletion = false,
    IReadOnlyDictionary<Guid, Guid>? Reservations = null,
    IReadOnlyCollection<Guid>? SkippedAssetIds = null,
    bool WaitingForImages = false);

/// <summary>Durably establishes one Case-filing plan before content is handed to custody.</summary>
public interface IAutomaticCaseEvidencePromotionStore
{
    Task<AutomaticCaseEvidencePromotionPreparation> PrepareAsync(
        AutomaticCaseEvidencePromotionRequest request,
        CancellationToken cancellationToken);
}

public static class AutomaticCaseEvidencePromotionOperationKey
{
    public static string For(Guid caseId, Guid receiptId, Guid assetId) =>
        $"case-intake:{caseId:N}:{receiptId:N}:{assetId:N}";

    /// <summary>The receipt and retained file a filing's <see cref="For"/> key names; null for any other key.</summary>
    public static (Guid ReceiptId, Guid AssetId)? Filing(string operationKey) =>
        operationKey.Split(':') is ["case-intake", _, var receipt, var asset]
        && Guid.TryParseExact(receipt, "N", out var receiptId)
        && Guid.TryParseExact(asset, "N", out var assetId)
            ? (receiptId, assetId)
            : null;

    /// <summary>
    /// The plan key a build before #2656 recorded for every filing that was
    /// not bound to an association version, one per receipt whatever its
    /// Case. Such a plan is still resumed and completed on its own Case
    /// (<see cref="Completion(Guid, long?)"/> with no version), and never
    /// blocks a later Case's plan.
    /// </summary>
    public static string Plan(Guid receiptId) => $"case-intake-promotion:{receiptId:N}";

    /// <summary>
    /// The plan key of a filing that is not bound to an association version:
    /// one per receipt and Case, so a receipt re-linked to another Case is
    /// planned and filed there (#2656).
    /// </summary>
    public static string Plan(Guid receiptId, Guid caseId) =>
        $"case-intake-promotion:{receiptId:N}:{caseId:N}";

    public static string Plan(Guid receiptId, long? associationVersion) => associationVersion is { } version
        ? $"case-intake-promotion:{receiptId:N}:{version}"
        : Plan(receiptId);

    public static string Completion(Guid receiptId, long? associationVersion) => associationVersion is { } version
        ? $"case-intake-promotion-complete:{receiptId:N}:{version}"
        : $"case-intake-promotion-complete:{receiptId:N}";

    /// <summary>The completion key paired with <see cref="Plan(Guid, Guid)"/>.</summary>
    public static string Completion(Guid receiptId, Guid caseId) =>
        $"case-intake-promotion-complete:{receiptId:N}:{caseId:N}";

    public static string Verified(Guid receiptId, long associationVersion, Guid assetId) =>
        $"case-intake-verified:{Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
            FormattableString.Invariant($"{receiptId:N}:{associationVersion}:{assetId:N}"))))}";
}

/// <summary>
/// The source-occurrence identity a received photograph takes on its Case,
/// and its inverse. Filed by itself it is the intake asset's id
/// (<see cref="PromoteAssociatedIntakeCaseEvidence"/>); folded in with a
/// Vehicle images record it is the fold's own key for that photograph.
/// The Case page reads the asset back from either, so a photo
/// link's photographs keep their story on the Case however they came.
/// </summary>
public static class IntakeImageOccurrenceIdentity
{
    private const string FoldedPhotographSegment = ":photograph:";

    public static string Folded(string foldOperationKey, Guid assetId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(foldOperationKey);
        return $"{foldOperationKey}{FoldedPhotographSegment}{assetId:N}";
    }

    public static bool TryReadAssetId(string? occurrenceIdentity, out Guid assetId)
    {
        assetId = Guid.Empty;
        if (string.IsNullOrWhiteSpace(occurrenceIdentity))
        {
            return false;
        }

        var identity = occurrenceIdentity.Trim();
        var folded = identity.LastIndexOf(FoldedPhotographSegment, StringComparison.Ordinal);
        return Guid.TryParseExact(
            folded < 0 ? identity : identity[(folded + FoldedPhotographSegment.Length)..],
            "N",
            out assetId);
    }
}

/// <summary>
/// The role a retained intake file takes when it is filed on a Case, by this
/// filer, by the image fold or by Case creation: a photograph is an image,
/// even when it is the received file itself (a photograph uploaded to a
/// Case); any other received file is the original source, and anything else
/// is correspondence.
/// </summary>
public static class IntakeCaseEvidenceRoles
{
    public static DocumentSemanticRole ForReceipt(IntakeAssetRecord asset, IntakeSourceChannel channel,
        bool declared, DocumentSemanticRole? documentType)
    {
        ArgumentNullException.ThrowIfNull(asset);
        return asset.Kind != IntakeAssetKind.Source ? For(asset.Kind, asset.MediaType)
            : channel == IntakeSourceChannel.PhotoCapture ? ForPhotoCapture(asset.MediaType, documentType)
            : declared ? ForDeclaredUpload(asset.MediaType, documentType)
            : For(asset.Kind, asset.MediaType);
    }

    public static DocumentSemanticRole For(IntakeAssetKind kind, string mediaType) =>
        InstructionEvidenceImages.IsImage(mediaType) ? DocumentSemanticRole.Image
        : kind == IntakeAssetKind.Source ? DocumentSemanticRole.OriginalSource
        : DocumentSemanticRole.Correspondence;

    /// <summary>
    /// The role a file takes when a member of staff uploaded it to a declared
    /// Case: a photograph is an Image whatever was chosen; otherwise the type
    /// chosen for it, Other when none.
    /// </summary>
    public static DocumentSemanticRole ForDeclaredUpload(string mediaType, DocumentSemanticRole? chosen) =>
        InstructionEvidenceImages.IsImage(mediaType) ? DocumentSemanticRole.Image
        : chosen ?? DocumentTypePolicy.DefaultUploadType;

    /// <summary>
    /// The role a photo link's file takes: the type its capture declared for
    /// it by its kind, Other for paperwork and video whatever their format;
    /// a photograph declares none and is an Image.
    /// </summary>
    public static DocumentSemanticRole ForPhotoCapture(string mediaType, DocumentSemanticRole? declared) =>
        declared ?? ForDeclaredUpload(mediaType, chosen: null);
}
