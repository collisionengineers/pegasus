using System.Security.Cryptography;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Pegasus.Core.Intake;
using Pegasus.Core.Intake.Unidentified;
using Pegasus.Infrastructure.Persistence;

namespace Pegasus.IntegrationTests;

/// <summary>
/// The store that records a retained document's reading, on the real
/// migration, and genuine originals through the staff-upload path.
/// </summary>
[Trait("Category", "SqlServer")]
public sealed class RetainedInstructionAnalysisTests
{
    private const string QdosShapedBody =
        "QDOS\r\n"
        + "Our Client: Fixture Claimant\r\n"
        + "Our Client’s Vehicle: Ford Focus\r\n"
        + "Registration: AB12 CDE\r\n"
        + "Claimant Name: Fixture Claimant\r\n"
        + "Claim Number: 12345/1\r\n";

    [Fact]
    public async Task TheSameEvidenceReadInTwoPlacesRecordsDistinctCandidateRows()
    {
        using var factory = new IntakeWebApplicationFactory();
        var firstReceiptId = await RetainAsync(factory, QdosShapedBody, "twice-a.eml");
        var secondReceiptId = await RetainAsync(factory, QdosShapedBody, "twice-b.eml");

        await using var scope = factory.Services.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var queries = services.GetRequiredService<IIntakeReceiptQueries>();
        var firstReceipt = (await queries.GetAsync(firstReceiptId, CancellationToken.None))!;
        var secondReceipt = (await queries.GetAsync(secondReceiptId, CancellationToken.None))!;
        var firstAsset = firstReceipt.AssetRecords[0];
        var secondAsset = secondReceipt.AssetRecords[0];
        var store = new EfRetainedInstructionAnalysisStore(
            services.GetRequiredService<IDbContextFactory<PegasusDbContext>>());

        // One extractor candidate id, as identical bytes produce it everywhere.
        var extractorIds = new[] { Guid.NewGuid(), Guid.NewGuid() };
        var hash = new string('A', 64);

        var (inFirst, firstReplay) = await store.RecordAsync(
            SyntheticAnalysis(firstReceipt, firstAsset, "twice:a", hash, extractorIds),
            CancellationToken.None);
        var (inSecond, secondReplay) = await store.RecordAsync(
            SyntheticAnalysis(secondReceipt, secondAsset, "twice:b", hash, extractorIds),
            CancellationToken.None);
        // The same asset read again under a distinct operation key (OCR).
        var (ocr, ocrReplay) = await store.RecordAsync(
            SyntheticAnalysis(firstReceipt, firstAsset, "twice:ocr", hash, extractorIds),
            CancellationToken.None);

        Assert.False(firstReplay);
        Assert.False(secondReplay);
        Assert.False(ocrReplay);

        var sets = new[] { inFirst, inSecond, ocr }
            .Select(item => item.Candidates.Select(candidate => candidate.Id).ToHashSet())
            .ToArray();
        Assert.All(sets, set => Assert.Equal(2, set.Count));
        Assert.Empty(sets[0].Intersect(sets[1]));
        Assert.Empty(sets[0].Intersect(sets[2]));
        Assert.Empty(sets[1].Intersect(sets[2]));

        await using var context = await services
            .GetRequiredService<IDbContextFactory<PegasusDbContext>>()
            .CreateDbContextAsync();
        foreach (var (recorded, asset) in new[]
        {
            (inFirst, firstAsset), (inSecond, secondAsset), (ocr, firstAsset)
        })
        {
            var rows = await context.Set<IntakeSourceCandidateEntity>().AsNoTracking()
                .Where(item => item.AnalysisId == recorded.Id)
                .OrderBy(item => item.Field)
                .ToArrayAsync();
            Assert.Equal(
                recorded.Candidates.Select(candidate => candidate.Id).Order(),
                rows.Select(row => row.Id).Order());
            Assert.All(rows, row =>
            {
                Assert.Equal(asset.Id, row.IntakeAssetId);
                Assert.Equal(hash, row.SourceSha256);
                Assert.Null(row.DocumentVersionId);
            });
            Assert.Equal("Field A", rows[0].Field);
            Assert.Equal("Field B", rows[1].Field);
            Assert.Equal("raw a", rows[0].RawValue);
            Assert.Equal("raw b", rows[1].RawValue);
            Assert.All(rows, row => Assert.Equal(3, row.Occurrence));
            Assert.All(rows, row => Assert.Equal("fixture-reader", row.ReaderKey));
        }

        // Replay under each key returns the ids the first write returned.
        var (replayed, isReplay) = await store.RecordAsync(
            SyntheticAnalysis(secondReceipt, secondAsset, "twice:b", hash, extractorIds),
            CancellationToken.None);
        Assert.True(isReplay);
        Assert.Equal(inSecond.Id, replayed.Id);
        Assert.Equal(sets[1], replayed.Candidates.Select(candidate => candidate.Id).ToHashSet());

        // A moved receipt version is still refused.
        await Assert.ThrowsAsync<RetainedInstructionAnalysisConflictException>(
            () => store.RecordAsync(
                SyntheticAnalysis(secondReceipt, secondAsset, "twice:b", hash, extractorIds)
                    with { ExpectedReceiptVersion = secondReceipt.Version + 1 },
                CancellationToken.None));
    }

    [Fact]
    public async Task TwoCallersClaimingOneKeyAtOnceCommitOneCandidateSet()
    {
        using var factory = new IntakeWebApplicationFactory();
        var receiptId = await RetainAsync(factory, QdosShapedBody, "race.eml");

        await using var scope = factory.Services.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var receipt = (await services.GetRequiredService<IIntakeReceiptQueries>()
            .GetAsync(receiptId, CancellationToken.None))!;
        var asset = receipt.AssetRecords[0];
        var contextFactory = services.GetRequiredService<IDbContextFactory<PegasusDbContext>>();
        var extractorIds = new[] { Guid.NewGuid(), Guid.NewGuid() };

        // Two independent stores, each with its own contexts, each proposing
        // its own analysis id for the same receipt, asset and key.
        var results = await Task.WhenAll(
            Enumerable.Range(0, 2).Select(_ => Task.Run(() =>
                new EfRetainedInstructionAnalysisStore(contextFactory).RecordAsync(
                    SyntheticAnalysis(receipt, asset, "race:key", new string('B', 64), extractorIds),
                    CancellationToken.None))));

        Assert.Equal(results[0].Analysis.Id, results[1].Analysis.Id);
        Assert.Equal(1, results.Count(result => !result.IsReplay));
        Assert.Equal(
            results[0].Analysis.Candidates.Select(candidate => candidate.Id).ToHashSet(),
            results[1].Analysis.Candidates.Select(candidate => candidate.Id).ToHashSet());

        await using var context = await contextFactory.CreateDbContextAsync();
        var row = await context.Set<RetainedInstructionAnalysisEntity>().AsNoTracking()
            .SingleAsync(item => item.IntakeReceiptId == receiptId && item.OperationKey == "race:key");
        Assert.Equal(results[0].Analysis.Id, row.Id);
        Assert.Equal(
            results[0].Analysis.Candidates.Select(candidate => candidate.Id).Order(),
            (await context.Set<IntakeSourceCandidateEntity>().AsNoTracking()
                .Where(item => item.AnalysisId == row.Id)
                .Select(item => item.Id)
                .ToArrayAsync()).Order());
    }

    private static RetainedInstructionAnalysis SyntheticAnalysis(
        IntakeReceipt receipt,
        IntakeAssetRecord asset,
        string operationKey,
        string sha256,
        Guid[] extractorIds) =>
        new(
            Guid.NewGuid(),
            receipt.Id,
            asset.Id,
            sha256,
            operationKey,
            RetainedInstructionAnalysisOutcome.Analyzed,
            receipt.Version,
            DateTimeOffset.UtcNow,
            [
                SyntheticCandidate(extractorIds[0], "Field A", "raw a"),
                SyntheticCandidate(extractorIds[1], "Field B", "raw b")
            ]);

    private static RetainedInstructionCandidate SyntheticCandidate(
        Guid id,
        string field,
        string rawValue) =>
        new(
            id,
            "fixture-role",
            field,
            null,
            null,
            rawValue,
            rawValue,
            null,
            null,
            "fixture.pdf",
            1,
            3,
            "fixture-reader",
            "1",
            "fixture-policy",
            "1",
            SourceCandidateDisposition.Usable);

    /// <summary>
    /// One genuine original per non-QDOS profile through the staff-upload and
    /// Worker path. A unique supported document profile produces the editable
    /// proposal the confirmation surface needs; it never establishes a mail
    /// route or allocates a Case/PO without the later staff decision.
    ///
    /// Every profile but QDOS. QDOS's automatic allocation belongs to the
    /// accepted mail route and is proved there by <c>QdosIntakeWebTests
    /// .StaffForwardedEmailStrongContentBeatsSenderAndRendersPersistedDraft</c>.
    /// This fixture set deliberately retains the non-QDOS representatives.
    ///
    /// A manual source has no trusted transport route. The selected profile is
    /// therefore a proposal only: the receipt retains no route, no Case
    /// association, no allocation, and no generated sequence. A successfully
    /// extracted proposal is not Unidentified; that queue remains for a source
    /// which cannot reach an eligible proposal or another real destination.
    /// </summary>
    [ReferencePackFact]
    [Trait("Category", "Corpus")]
    public async Task GenuineNonQdosOriginalsProduceManualProposalsWithoutAutomaticAllocation()
    {
        using var factory = new IntakeWebApplicationFactory();
        using var client = IntakeWebDriver.CreateClient(factory);
        var root = Top15InstructionCorpusTests.PackRoot();
        var samples = Top15InstructionCorpusTests.Expectations
            .Where(expectation =>
                !string.Equals(expectation.Profile, "QDOS", StringComparison.Ordinal))
            .GroupBy(expectation => expectation.Profile, StringComparer.Ordinal)
            .Select(group => group.First())
            .ToArray();
        Assert.Equal(20, samples.Length);

        var failures = new List<string>();
        foreach (var expectation in samples)
        {
            var name = Path.GetFileName(expectation.PackRelativePath);
            var absolute = Path.Combine(
                root,
                expectation.PackRelativePath.Replace('/', Path.DirectorySeparatorChar));
            if (!File.Exists(absolute))
            {
                failures.Add($"{name}: the pack does not carry this original.");
                continue;
            }

            var bytes = await File.ReadAllBytesAsync(absolute);
            var sha256 = Convert.ToHexStringLower(SHA256.HashData(bytes));
            if (!string.Equals(sha256, expectation.Sha256, StringComparison.OrdinalIgnoreCase))
            {
                failures.Add(
                    $"{name}: hashes to {sha256}, and the pack records {expectation.Sha256}.");
                continue;
            }

            var upload = await IntakeWebDriver.UploadAndProcessAsync(
                factory,
                client,
                name,
                Top15InstructionCorpusTests.MediaType(name),
                bytes,
                Guid.NewGuid().ToString("N"));
            var receiptId = IntakeWebDriver.ReceiptId(upload);

            await using var scope = factory.Services.CreateAsyncScope();
            var services = scope.ServiceProvider;
            var receipt = await services.GetRequiredService<IIntakeReceiptQueries>()
                .GetAsync(receiptId, CancellationToken.None);
            if (receipt is null)
            {
                failures.Add($"{name}: the upload retained no receipt.");
                continue;
            }

            if (receipt.Decision != IntakeDecision.CaseCreated)
            {
                failures.Add(
                    $"{name} ({expectation.Profile}): the manual upload did not produce "
                    + $"an eligible proposal - {receipt.Decision} ({receipt.DecisionReason}).");
            }

            if (receipt.MailRouteDecision is not null)
            {
                failures.Add(
                    $"{name} ({expectation.Profile}): a manual upload recorded a mail route.");
            }

            if (receipt.InstructionDraft?.SuggestedPrincipalCode != expectation.Profile)
            {
                failures.Add(
                    $"{name} ({expectation.Profile}): the extracted proposal did not retain "
                    + $"the selected profile principal.");
            }

            if (receipt.CurrentCaseId is not null
                || receipt.AcceptedCaseId is not null
                || receipt.ManualLinkedCaseId is not null
                || receipt.AllocationState is not null)
            {
                failures.Add(
                    $"{name} ({expectation.Profile}): the receipt carries an allocation "
                    + $"(accepted {receipt.AcceptedCaseId}, manual {receipt.ManualLinkedCaseId}).");
            }

            if (IntakeFileIdentity.SourceAsset(receipt) is not { } retained
                || !string.Equals(retained.ContentHash, sha256, StringComparison.OrdinalIgnoreCase))
            {
                failures.Add(
                    $"{name} ({expectation.Profile}): the original was not retained intact.");
            }

            var held = await services.GetRequiredService<IUnidentifiedStore>()
                .GetByOriginAsync(UnidentifiedOrigin.Receipt(receiptId), CancellationToken.None);
            if (held is not null)
            {
                failures.Add(
                    $"{name} ({expectation.Profile}): the eligible manual proposal was also "
                    + $"held as Unidentified ({held.State}).");
            }
        }

        await using (var scope = factory.Services.CreateAsyncScope())
        {
            await using var context = await scope.ServiceProvider
                .GetRequiredService<IDbContextFactory<PegasusDbContext>>()
                .CreateDbContextAsync();
            Assert.Equal(0, await context.Cases.CountAsync());
            Assert.Equal(0, await context.CaseSequences.CountAsync());
            Assert.Equal(0, await context.CaseIntakeLinks.CountAsync());
        }

        Assert.True(failures.Count == 0, string.Join(Environment.NewLine, failures));
    }

    /// <summary>
    /// Retains one e-mail as an intake receipt no route identifies: the sender
    /// is outside every accepted direct domain.
    /// </summary>
    private static async Task<Guid> RetainAsync(
        IntakeWebApplicationFactory factory,
        string body,
        string fileName)
    {
        using var client = IntakeWebDriver.CreateClient(factory);
        var email = IntakeTestEvidence.CreateEmail(
            fileName,
            body,
            senderAddress: "post@an-unrecognised-broker.example",
            subject: "Instruction paperwork");
        var upload = await IntakeWebDriver.UploadAndProcessAsync(
            factory,
            client,
            email.FileName,
            email.MediaType,
            email.Content,
            Guid.NewGuid().ToString("N"));
        return IntakeWebDriver.ReceiptId(upload);
    }
}
