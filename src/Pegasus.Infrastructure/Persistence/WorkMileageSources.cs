using Microsoft.EntityFrameworkCore;
using Pegasus.Core.Cases;
using Pegasus.Core.Intake;
using Pegasus.Core.Vehicle;

namespace Pegasus.Infrastructure.Persistence;

/// <summary>
/// The Mileage source list: every figure kept for this car, current figures
/// only (operator, 7 December 2026), read from the work's mileage ledger.
/// </summary>
/// <remarks>
/// Listed: a figure from a document, the instruction, a photo link or a
/// vehicle lookup, for this car, still current, and a reading (or a figure
/// its document marks estimated, extrapolated or researched). Left out: staff
/// figures, a figure for another registration, one withdrawn or replaced by a
/// re-read, a zero, blank or not-a-reading figure, dashboard photo figures,
/// and every MOT estimate but the newest. A figure that arrived after the
/// report was sent is listed. One line per document, figure and unit, the
/// newest read standing for it. Ladder order, newest first within a rank.
/// </remarks>
internal static class WorkMileageSources
{
    /// <summary>Whether a kept candidate is one staff may pick, judged on its latest decision.</summary>
    internal static bool Listable(
        WorkMileageCandidateEntity candidate,
        WorkMileageDecisionEntity? latest,
        string? registration)
    {
        ArgumentNullException.ThrowIfNull(candidate);
        if (!Enum.TryParse<MileageCandidateSource>(candidate.SourceKind, out var source)
            || source is MileageCandidateSource.Staff or MileageCandidateSource.Dashboard or MileageCandidateSource.UnlabelledPhoto
            || candidate.Value is not > 0
            || !Enum.TryParse<MileageCandidateQualifier>(candidate.Qualifier, out var qualifier)
            || qualifier is not (MileageCandidateQualifier.Reading or MileageCandidateQualifier.Estimated
                or MileageCandidateQualifier.Extrapolated or MileageCandidateQualifier.Researched)
            || latest is null
            || latest.Decision == "Withdrawn"
            || latest is { Decision: "Replaced", DecisionReason: "ReaderVersionChanged" })
        {
            return false;
        }

        return WorkMileagePolicy.IsForWork(
            new(candidate.Id, source, candidate.Value, null, candidate.ObservedAtUtc, candidate.Registration,
                qualifier, MileageCheckOutcome.NotCheckedYet),
            registration);
    }

    /// <summary>
    /// The candidate the work's figure stands on: the standing row, or the
    /// row a standing staff pick names. Null when the figure is staff-typed
    /// or the box is empty.
    /// </summary>
    internal static Guid? Standing(WorkMileageLedger ledger)
    {
        ArgumentNullException.ThrowIfNull(ledger);
        var standing = ledger.Candidates
            .Select(candidate => (Candidate: candidate, Latest: ledger.Latest(candidate.Id)))
            .Where(item => item.Latest?.Decision == "Standing")
            .OrderByDescending(item => item.Latest!.DecidedAtUtc)
            .ThenByDescending(item => item.Candidate.ObservedAtUtc)
            .Select(item => item.Candidate)
            .FirstOrDefault();
        return standing is null ? null
            : standing.SourceKind == nameof(MileageCandidateSource.Staff)
                ? standing.PickedCandidateId is { } pickedId ? ledger.ResolvePickedSource(pickedId)?.Id : null
            : standing.Id;
    }

    /// <summary>The work's Mileage source lines, filtered, one per document and figure, in ladder order.</summary>
    internal static async Task<List<MileageSourceLine>> ReadAsync(
        PegasusDbContext context,
        Guid workId,
        string? registration,
        CancellationToken cancellationToken)
        => await ReadAsync(
            context, await WorkMileageLedger.LoadAsync(context, workId, cancellationToken), registration, cancellationToken);

    /// <summary>
    /// The lines over a loaded ledger: the list the page shows and the only
    /// lines a posted pick may name.
    /// </summary>
    internal static async Task<List<MileageSourceLine>> ReadAsync(
        PegasusDbContext context,
        WorkMileageLedger ledger,
        string? registration,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(ledger);
        var current = Standing(ledger);
        var listed = ledger.Candidates
            .Select(candidate => (Candidate: candidate, Latest: ledger.Latest(candidate.Id)))
            .Where(item => Listable(item.Candidate, item.Latest, registration))
            .ToList();
        // Only the newest MOT estimate is current.
        var newestEstimate = listed
            .Where(item => item.Candidate.SourceKind == nameof(MileageCandidateSource.MotEstimate))
            .OrderByDescending(item => item.Candidate.ObservedAtUtc)
            .Select(item => (Guid?)item.Candidate.Id)
            .FirstOrDefault();
        listed.RemoveAll(item => item.Candidate.SourceKind == nameof(MileageCandidateSource.MotEstimate)
            && item.Candidate.Id != newestEstimate);
        if (listed.Count == 0)
        {
            return [];
        }

        var documents = await DocumentsAsync(context, listed.Select(item => item.Candidate).ToList(), cancellationToken);
        return listed
            .Select(item =>
            {
                var document = documents.GetValueOrDefault(item.Candidate.Id);
                // A unitless figure shows and picks as miles.
                var unit = Enum.TryParse<VehicleMileageUnit>(item.Candidate.Unit, out var stored)
                    ? stored : VehicleMileageUnit.Miles;
                return (item.Candidate, item.Latest, Document: document, Unit: unit);
            })
            // One line per document, figure and unit: the standing row where it
            // is one of them (so the line the list stands on is the one the
            // store compares), else the newest read.
            .GroupBy(item => (item.Candidate.SourceKind, item.Document.Identity, item.Candidate.Value, item.Unit))
            .Select(group => group
                .OrderByDescending(item => item.Candidate.Id == current)
                .ThenByDescending(item => item.Candidate.ObservedAtUtc)
                .First())
            .OrderBy(item => WorkMileagePolicy.GetRank(Enum.Parse<MileageCandidateSource>(item.Candidate.SourceKind)))
            .ThenByDescending(item => item.Candidate.ObservedAtUtc)
            .Select(item => new MileageSourceLine(
                item.Candidate.Id,
                new CaseDataSource(
                    EfCaseDataStore.ParseSourceKind(item.Candidate.DataSourceKind ?? CaseDataCodes.IntakeEvidence),
                    item.Candidate.SourceIdentity,
                    item.Candidate.DataSourceLabel ?? string.Empty,
                    item.Candidate.PolicyKey,
                    item.Candidate.PolicyVersion),
                item.Document.FileName,
                item.Candidate.Value!.Value,
                item.Unit,
                Enum.Parse<MileageCandidateQualifier>(item.Candidate.Qualifier),
                item.Latest?.CheckOutcome == nameof(MileageCheckOutcome.Failed),
                item.Candidate.Id == current))
            .ToList();
    }

    /// <summary>
    /// The document each figure was read from, found by what the row's source
    /// identity names: a filed document version (an original report), an
    /// intake asset (a capture document), or the receipt a Case was created
    /// from, whose asset the reading's own label begins with. A figure from no
    /// file (a lookup) has none.
    /// </summary>
    private static async Task<Dictionary<Guid, (string? Identity, string? FileName)>> DocumentsAsync(
        PegasusDbContext context,
        List<WorkMileageCandidateEntity> candidates,
        CancellationToken cancellationToken)
    {
        var ids = candidates
            .Where(item => item.DataSourceKind is CaseDataCodes.IntakeEvidence or CaseDataCodes.PrincipalApi)
            .Select(item => Guid.TryParse(item.SourceIdentity, out var id) ? id : Guid.Empty)
            .Where(id => id != Guid.Empty)
            .Distinct()
            .ToArray();
        var versions = new List<DocumentVersionEntity>();
        var assets = new List<IntakeAssetEntity>();
        if (ids.Length > 0)
        {
            versions = await context.Set<DocumentVersionEntity>().AsNoTracking()
                .Where(item => ids.Contains(item.Id))
                .ToListAsync(cancellationToken);
            assets = await context.IntakeAssets.AsNoTracking()
                .Where(item => ids.Contains(item.Id) || ids.Contains(item.IntakeReceiptId))
                .ToListAsync(cancellationToken);
        }
        var receiptAssets = assets
            .GroupBy(item => item.IntakeReceiptId)
            .ToDictionary(group => group.Key, group => group.Select(EfIntakeReceiptStore.MapAsset).ToList());

        var documents = new Dictionary<Guid, (string? Identity, string? FileName)>();
        foreach (var candidate in candidates)
        {
            if (candidate.DataSourceKind is not (CaseDataCodes.IntakeEvidence or CaseDataCodes.PrincipalApi))
            {
                documents[candidate.Id] = (null, null);
                continue;
            }

            _ = Guid.TryParse(candidate.SourceIdentity, out var id);
            if (versions.Find(item => item.Id == id) is { } version)
            {
                documents[candidate.Id] = ($"document:{version.DocumentId:D}", version.FileName);
            }
            else if (assets.Find(item => item.Id == id) is { } asset)
            {
                documents[candidate.Id] = ($"asset:{asset.Id:D}", asset.FileName);
            }
            else if (receiptAssets.TryGetValue(id, out var receipt)
                && SplitCreationLabel(candidate.DataSourceLabel) is var (source, label)
                && IntakeSourceLabels.DocumentOf(receipt, source, label) is { } document)
            {
                documents[candidate.Id] = ($"asset:{document.Id:D}", document.FileName);
            }
            else
            {
                // No file found: the reading keeps a line of its own per label.
                documents[candidate.Id] = ($"label:{candidate.SourceIdentity}:{candidate.DataSourceLabel}", null);
            }
        }

        return documents;
    }

    /// <summary>
    /// A creation row's label is "{IntakeEvidenceSource}:{reader label}"
    /// (<see cref="CaseDataSnapshotFactory"/>); the enum name holds no colon.
    /// </summary>
    internal static (IntakeEvidenceSource Source, string Label)? SplitCreationLabel(string? stored)
    {
        var colon = stored?.IndexOf(':', StringComparison.Ordinal) ?? -1;
        return colon > 0 && Enum.TryParse<IntakeEvidenceSource>(stored![..colon], out var source)
            ? (source, stored[(colon + 1)..])
            : null;
    }
}
