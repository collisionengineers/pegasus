using Microsoft.EntityFrameworkCore;
using Pegasus.Core.Cases;
using Pegasus.Core.Documents;
using Pegasus.Core.Vehicle;
using Pegasus.Infrastructure.Persistence;
using Xunit;
using Harness = Pegasus.IntegrationTests.CaseDataCompletenessPersistenceTests.CaseDataHarness;

namespace Pegasus.IntegrationTests;

/// <summary>
/// The Mileage source list read from real ledger rows: every figure kept for
/// this car, current figures only, one line per document and figure, named by
/// the file it was read from (operator, 7 December 2026).
/// </summary>
[Trait("Category", "SqlServer")]
public sealed class MileageSourceListPersistenceTests(CaseWorkspaceDatabase database)
    : IClassFixture<CaseWorkspaceDatabase>
{
    private static readonly DateTimeOffset Start = new(2031, 5, 6, 9, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task TheListNamesEachFigureByItsFileInLadderOrder()
    {
        await using var harness = await Harness.CreateAsync(database);
        Guid report, capture, creation, lookup, estimate;
        await using (var context = await harness.Factory.CreateDbContextAsync())
        {
            await ClearAsync(context, harness.CaseId);
            var version = await AddReportAsync(context, harness.CaseId, "Report.pdf", 1);
            var asset = AddAsset(context, harness.ReceiptId, "uploaded mail.eml, attachment 2: Check.pdf", "Check.pdf");
            AddAsset(context, harness.ReceiptId, "uploaded mail.eml, attachment 1: Report, page 2.pdf", "Report, page 2.pdf");
            report = Add(context, harness.CaseId, MileageCandidateSource.Document, 48_000, "Miles",
                version.ToString("D"), "Report.pdf", Start.AddDays(3));
            capture = Add(context, harness.CaseId, MileageCandidateSource.Document, 47_000, "Kilometres",
                asset.ToString("D"), "uploaded mail.eml, attachment 2: Check.pdf, page 1", Start.AddDays(2));
            creation = Add(context, harness.CaseId, MileageCandidateSource.Document, 51_000, null,
                harness.ReceiptId.ToString("D"), "PdfContent:uploaded mail.eml, attachment 1: Report, page 2.pdf, page 1",
                Start.AddDays(1));
            lookup = Add(context, harness.CaseId, MileageCandidateSource.ExactMot, 50_000, "Miles",
                Guid.NewGuid().ToString("D"), "dvsa", Start.AddDays(4), kind: CaseDataCodes.VehicleLookup,
                registration: "AB12CDE", decision: "Standing");
            estimate = Add(context, harness.CaseId, MileageCandidateSource.MotEstimate, 52_000, "Miles",
                Guid.NewGuid().ToString("D"), "dvsa", Start.AddDays(5), kind: CaseDataCodes.VehicleLookup,
                registration: "AB12CDE", check: "Failed");
            await context.SaveChangesAsync();
        }

        var lines = await harness.DataStore.GetMileageSourcesAsync(harness.CaseId, CaseWorkSelector.Current, default);

        Assert.Equal(new[] { lookup, report, capture, creation, estimate }, lines.Select(line => line.CandidateId));
        // Constant expectations as one string each (CA1861).
        Assert.Equal("|Report.pdf|Check.pdf|Report, page 2.pdf|", string.Join('|', lines.Select(line => line.FileName)));
        Assert.Equal("Miles Miles Kilometres Miles Miles", string.Join(' ', lines.Select(line => line.Unit)));
        Assert.Equal("True False False False False", string.Join(' ', lines.Select(line => line.Current)));
        Assert.Equal("False False False False True", string.Join(' ', lines.Select(line => line.FailedMotCheck)));
        Assert.Equal(CaseDataSourceKind.VehicleLookup, lines[0].Source.Kind);
        Assert.Equal(CaseDataSourceKind.IntakeEvidence, lines[1].Source.Kind);
    }

    [Fact]
    public async Task OnlyCurrentFiguresForThisCarAreListed()
    {
        await using var harness = await Harness.CreateAsync(database);
        Guid kept, afterReport, replacedByStaff, estimated, newestEstimate;
        await using (var context = await harness.Factory.CreateDbContextAsync())
        {
            await ClearAsync(context, harness.CaseId);
            string Id() => Guid.NewGuid().ToString("D");
            kept = Add(context, harness.CaseId, MileageCandidateSource.Document, 40_000, "Miles", Id(), "kept", Start);
            afterReport = Add(context, harness.CaseId, MileageCandidateSource.Document, 41_000, "Miles", Id(), "after",
                Start, decision: "RecordedAfterReportSent");
            replacedByStaff = Add(context, harness.CaseId, MileageCandidateSource.Document, 42_000, "Miles", Id(), "replaced",
                Start, decision: "Replaced", reason: "StaffValue");
            estimated = Add(context, harness.CaseId, MileageCandidateSource.Document, 43_000, "Miles", Id(), "estimated",
                Start, qualifier: "Estimated");
            Add(context, harness.CaseId, MileageCandidateSource.Document, 44_000, "Miles", Id(), "withdrawn",
                Start, decision: "Withdrawn");
            Add(context, harness.CaseId, MileageCandidateSource.Document, 45_000, "Miles", Id(), "re-read",
                Start, decision: "Replaced", reason: "ReaderVersionChanged");
            Add(context, harness.CaseId, MileageCandidateSource.Document, 46_000, "Miles", Id(), "other plate",
                Start, registration: "ZZ99ZZZ");
            Add(context, harness.CaseId, MileageCandidateSource.Document, 0, "Miles", Id(), "zero", Start, qualifier: "Zero");
            Add(context, harness.CaseId, MileageCandidateSource.Document, 47_000, "Miles", Id(), "not viewed",
                Start, qualifier: "NotReading");
            Add(context, harness.CaseId, MileageCandidateSource.Document, null, null, Id(), "blank", Start, qualifier: "Blank");
            Add(context, harness.CaseId, MileageCandidateSource.Dashboard, 48_000, "Miles", Id(), "dashboard", Start);
            Add(context, harness.CaseId, MileageCandidateSource.Staff, 49_000, "Miles", Id(), null, Start,
                kind: null, registration: "AB12CDE");
            Add(context, harness.CaseId, MileageCandidateSource.MotEstimate, 50_000, "Miles", Id(), "dvsa", Start,
                kind: CaseDataCodes.VehicleLookup, registration: "AB12CDE");
            newestEstimate = Add(context, harness.CaseId, MileageCandidateSource.MotEstimate, 51_000, "Miles", Id(), "dvsa",
                Start.AddDays(1), kind: CaseDataCodes.VehicleLookup, registration: "AB12CDE");
            Add(context, harness.CaseId, MileageCandidateSource.MotEstimate, 52_000, "Miles", Id(), "dvsa",
                Start.AddDays(2), kind: CaseDataCodes.VehicleLookup, registration: "ZZ99ZZZ");
            await context.SaveChangesAsync();
        }

        var lines = await harness.DataStore.GetMileageSourcesAsync(harness.CaseId, CaseWorkSelector.Current, default);

        Assert.Equal(
            new[] { kept, afterReport, replacedByStaff, estimated, newestEstimate }.Order(),
            lines.Select(line => line.CandidateId).Order());
        Assert.Equal(MileageCandidateQualifier.Estimated, lines.Single(line => line.CandidateId == estimated).Qualifier);
        Assert.All(lines, line => Assert.False(line.Current));
    }

    [Fact]
    public async Task OneLineStandsForEachDocumentFigureAndUnit()
    {
        await using var harness = await Harness.CreateAsync(database);
        Guid newer, kilometres, sameName;
        await using (var context = await harness.Factory.CreateDbContextAsync())
        {
            await ClearAsync(context, harness.CaseId);
            var document = Guid.NewGuid();
            var first = await AddReportAsync(context, harness.CaseId, "Report.pdf", 1, document);
            var second = await AddReportAsync(context, harness.CaseId, "Report.pdf", 2, document);
            var other = await AddReportAsync(context, harness.CaseId, "Report.pdf", 1);
            Add(context, harness.CaseId, MileageCandidateSource.Document, 48_000, "Miles", first.ToString("D"), "Report.pdf", Start);
            newer = Add(context, harness.CaseId, MileageCandidateSource.Document, 48_000, "Miles", second.ToString("D"),
                "Report.pdf", Start.AddDays(1));
            kilometres = Add(context, harness.CaseId, MileageCandidateSource.Document, 48_000, "Kilometres", second.ToString("D"),
                "Report.pdf", Start.AddDays(1));
            sameName = Add(context, harness.CaseId, MileageCandidateSource.Document, 48_000, "Miles", other.ToString("D"),
                "Report.pdf", Start);
            await context.SaveChangesAsync();
        }

        var lines = await harness.DataStore.GetMileageSourcesAsync(harness.CaseId, CaseWorkSelector.Current, default);

        Assert.Equal(new[] { newer, kilometres, sameName }.Order(), lines.Select(line => line.CandidateId).Order());
    }

    [Fact]
    public async Task APickedFigureIsTheCurrentLine()
    {
        await using var harness = await Harness.CreateAsync(database);
        Guid picked;
        await using (var context = await harness.Factory.CreateDbContextAsync())
        {
            await ClearAsync(context, harness.CaseId);
            var version = await AddReportAsync(context, harness.CaseId, "Report.pdf", 1);
            picked = Add(context, harness.CaseId, MileageCandidateSource.Document, 48_000, "Miles", version.ToString("D"),
                "Report.pdf", Start, decision: "Replaced", reason: "StaffValue");
            Add(context, harness.CaseId, MileageCandidateSource.Document, 48_000, "Miles", version.ToString("D"),
                "Report.pdf", Start.AddDays(1), occurrence: "second read");
            Add(context, harness.CaseId, MileageCandidateSource.Staff, 48_000, "Miles", "staff", null, Start.AddDays(2),
                kind: null, registration: "AB12CDE", decision: "Standing", picked: picked);
            await context.SaveChangesAsync();
        }

        var lines = await harness.DataStore.GetMileageSourcesAsync(harness.CaseId, CaseWorkSelector.Current, default);

        var line = Assert.Single(lines);
        Assert.Equal(picked, line.CandidateId);
        Assert.True(line.Current);
    }

    [Fact]
    public async Task AMissingCaseHasNoLines()
    {
        await using var harness = await Harness.CreateAsync(database);

        Assert.Empty(await harness.DataStore.GetMileageSourcesAsync(Guid.NewGuid(), CaseWorkSelector.Current, default));
    }

    private static async Task ClearAsync(PegasusDbContext context, Guid workId)
    {
        var old = await context.WorkMileageCandidates.Where(item => item.WorkId == workId).ToListAsync();
        var ids = old.Select(item => item.Id).ToArray();
        context.WorkMileageDecisions.RemoveRange(
            await context.WorkMileageDecisions.Where(item => ids.Contains(item.CandidateId)).ToListAsync());
        context.WorkMileageCandidates.RemoveRange(old);
    }

    private static async Task<Guid> AddReportAsync(
        PegasusDbContext context, Guid caseId, string fileName, int version, Guid? documentId = null)
    {
        var document = documentId ?? Guid.NewGuid();
        if (await context.Set<CaseDocumentEntity>().FindAsync(document) is null)
        {
            var ordinal = 900 + await context.Set<CaseDocumentEntity>().CountAsync(item => item.CaseId == caseId)
                + context.Set<CaseDocumentEntity>().Local.Count;
            context.Add(new CaseDocumentEntity
            {
                Id = document, CaseId = caseId, Ordinal = ordinal, SourceOccurrenceIdentity = $"mileage-source-{document:N}"
            });
        }

        var id = Guid.NewGuid();
        context.Add(new DocumentVersionEntity
        {
            Id = id, DocumentId = document, Version = version, FileName = fileName, MediaType = "application/pdf",
            ContentLength = 1, Sha256 = Convert.ToHexString(id.ToByteArray()).PadRight(64, '0'),
            CustodyStatus = DocumentCustodyStatus.Confirmed, CreatedAtUtc = Start, CreatedBy = "test", IsCurrent = true
        });
        return id;
    }

    private static Guid AddAsset(PegasusDbContext context, Guid receiptId, string label, string fileName)
    {
        var id = Guid.NewGuid();
        context.Add(new IntakeAssetEntity
        {
            Id = id, IntakeReceiptId = receiptId, SourceLabel = label, FileName = fileName,
            MediaType = "application/pdf", Kind = "attachment", Disposition = "attachment", ContentLength = 1,
            ContentHash = Convert.ToHexString(id.ToByteArray()).PadRight(64, '0'), StorageKey = $"test/{id:N}"
        });
        return id;
    }

    private static Guid Add(
        PegasusDbContext context,
        Guid workId,
        MileageCandidateSource source,
        long? value,
        string? unit,
        string identity,
        string? label,
        DateTimeOffset observedAt,
        string? kind = CaseDataCodes.IntakeEvidence,
        string? registration = null,
        string qualifier = "Reading",
        string decision = "Held",
        string? reason = null,
        string check = "Passed",
        Guid? picked = null,
        string? occurrence = null)
    {
        var id = Guid.NewGuid();
        context.WorkMileageCandidates.Add(new()
        {
            Id = id, WorkId = workId, SourceKind = source.ToString(), Rank = WorkMileagePolicy.GetRank(source),
            SourceIdentity = identity, DataSourceKind = kind, DataSourceLabel = label,
            Occurrence = occurrence ?? id.ToString("N"), Value = value, Unit = unit, ObservedAtUtc = observedAt,
            Qualifier = qualifier, Registration = registration, PolicyKey = "test", PolicyVersion = 1,
            PickedCandidateId = picked
        });
        context.WorkMileageDecisions.Add(new()
        {
            Id = Guid.NewGuid(), CandidateId = id, Sequence = 1, CheckOutcome = check,
            Decision = decision, DecisionReason = reason, DecidedAtUtc = observedAt
        });
        return id;
    }
}
