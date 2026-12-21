using System.Data.Common;
using System.Globalization;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Pegasus.Core.Custody;
using Pegasus.Core.Documents;
using Pegasus.Infrastructure.Persistence;

namespace Pegasus.IntegrationTests;

public sealed partial class DocumentCustodyDurabilityTests
{
    private static CaseImageCandidate Candidate(string operation) =>
        new(operation, DocumentSemanticRole.Image, "image/jpeg", new string('a', 64));

    // The initial and fold writers commit a reservation before their remote
    // work. Direct adds can bind the version in the reservation transaction.
    // Use independent connections. Never let the loser count a mere promise
    // of a future version as a held photograph.
    [Theory]
    [InlineData("initial:source", "case-intake:mail", true)]
    [InlineData("case-intake:upload", "fold:record", true)]
    [InlineData("fold:one", "fold:two", true)]
    [InlineData("triage:copy", "photo:original", true)]
    [InlineData("whatsapp:hand", "whatsapp:burst", false)]
    [InlineData("automation:add", "case-intake:upload", false)]
    public async Task OnlyOneWriterCanClaimTheSamePictureOnACase(string first, string second, bool split)
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var caseId = await SeedCaseAsync(database);
        var now = DateTimeOffset.UtcNow;
        await using var winner = await database.CreateContextAsync();
        await using var claim = await winner.Database.BeginReadCommittedAsync(CancellationToken.None);
        var owner = (await EfDocumentCustodyStore.ReserveCaseImagesAsync(
            winner, caseId, [Candidate(first)], now, CancellationToken.None))[first];
        Assert.True(owner.OwnsHash);

        var started = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task<CaseImageFilingEntity> ContendAsync()
        {
            await using var other = await database.CreateContextAsync();
            await using var attempt = await other.Database.BeginReadCommittedAsync(CancellationToken.None);
            started.TrySetResult(((SqlConnection)other.Database.GetDbConnection()).ServerProcessId);
            var rows = await EfDocumentCustodyStore.ReserveCaseImagesAsync(other, caseId,
                [Candidate(second) with { Sha256 = new string('A', 64) }], now, CancellationToken.None);
            await attempt.CommitAsync();
            return rows[second];
        }

        var contender = ContendAsync();
        using (var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10)))
        await using (var observer = await database.CreateContextAsync())
        {
            var waiting = await started.Task.WaitAsync(timeout.Token);
            var holding = ((SqlConnection)winner.Database.GetDbConnection()).ServerProcessId;
            while (!await observer.Database.SqlQuery<int>($"""
                SELECT 1 AS [Value] FROM sys.dm_exec_requests
                WHERE session_id = {waiting} AND blocking_session_id = {holding}
                """).AnyAsync(timeout.Token))
            {
                await Task.Delay(25, timeout.Token);
            }
        }
        if (split)
        {
            await claim.CommitAsync();
            await Assert.ThrowsAsync<CaseImagePendingException>(() => contender);
            await using var completion = await database.CreateContextAsync();
            await using var transaction = await completion.Database.BeginReadCommittedAsync(CancellationToken.None);
            var resumed = (await EfDocumentCustodyStore.ReserveCaseImagesAsync(
                completion, caseId, [Candidate(first)], now, CancellationToken.None))[first];
            Assert.Equal(owner.Id, resumed.Id);
            resumed.VersionId = Guid.NewGuid();
            await StageImageAsync(completion, caseId, Guid.NewGuid(), resumed.VersionId.Value, Guid.NewGuid());
            await completion.SaveChangesAsync();
            await transaction.CommitAsync();
            contender = ContendAsync();
        }
        else
        {
            owner.VersionId = Guid.NewGuid();
            await StageImageAsync(winner, caseId, Guid.NewGuid(), owner.VersionId.Value, Guid.NewGuid());
            await winner.SaveChangesAsync();
            await claim.CommitAsync();
        }

        var skipped = await contender;
        Assert.False(skipped.OwnsHash);
        Assert.Null(skipped.VersionId);
        Assert.Equal(skipped.Id, (await ContendAsync()).Id);
        await using var check = await database.CreateContextAsync();
        Assert.Single(await check.Set<DocumentVersionEntity>().ToListAsync());
        Assert.Single(await check.Set<CaseImageFilingEntity>().Where(row => row.OwnsHash).ToListAsync());
    }

    [Fact]
    public async Task AnInteractiveClaimWaitEndsWithARetryableRefusalAndHonoursCancellation()
    {
        var calls = 0;
        var waits = new List<TimeSpan>();
        Task<int> Busy(CancellationToken token)
        {
            calls++;
            Assert.InRange(calls, 1, 4);
            throw new CaseImagePendingException();
        }
        Task Delay(TimeSpan wait, CancellationToken token)
        {
            waits.Add(wait);
            return Task.CompletedTask;
        }
        var refused = await Assert.ThrowsAsync<CaseImagePendingException>(() =>
            EfDocumentCustodyStore.AwaitImageClaimAsync(Busy, default, Delay));
        Assert.Equal(4, calls);
        Assert.Equal([TimeSpan.FromMilliseconds(500), TimeSpan.FromSeconds(1), TimeSpan.FromMilliseconds(1500)], waits);
        Assert.Contains("retryable", refused.Message, StringComparison.Ordinal);
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            EfDocumentCustodyStore.AwaitImageClaimAsync(Busy, cancelled.Token));
        Assert.Equal(4, calls);
    }

    [Fact]
    public async Task FailedCustodyFreesItsBoundClaimForTheNextArrival()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var caseId = await SeedCaseAsync(database);
        await using var db = await database.CreateContextAsync();
        await using var transaction = await db.Database.BeginReadCommittedAsync(default);
        var now = DateTimeOffset.UtcNow;
        var first = (await EfDocumentCustodyStore.ReserveCaseImagesAsync(
            db, caseId, [Candidate("first")], now, default))["first"];
        first.VersionId = Guid.NewGuid();
        await StageImageAsync(db, caseId, Guid.NewGuid(), first.VersionId.Value, Guid.NewGuid());
        await db.SaveChangesAsync();
        await db.Set<DocumentVersionEntity>().Where(row => row.Id == first.VersionId)
            .ExecuteUpdateAsync(set => set.SetProperty(row => row.CustodyStatus, DocumentCustodyStatus.Failed));
        var next = await EfDocumentCustodyStore.ReserveCaseImagesAsync(db, caseId, [Candidate("second")], now, default);
        Assert.True(next["second"].OwnsHash);
        await db.Entry(first).ReloadAsync();
        Assert.False(first.OwnsHash);
        Assert.NotNull(first.ReleasedAtUtc);
        await transaction.CommitAsync();
    }

    [Fact]
    public async Task DatabaseRejectsASecondOwnerEvenWithoutTheCaseLockAndARollbackFreesTheClaim()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var caseId = await SeedCaseAsync(database);
        await using (var lost = await database.CreateContextAsync())
        {
            await using var transaction = await lost.Database.BeginReadCommittedAsync(CancellationToken.None);
            await EfDocumentCustodyStore.ReserveCaseImagesAsync(
                lost, caseId, [Candidate("interrupted")], DateTimeOffset.UtcNow, CancellationToken.None);
            await transaction.RollbackAsync();
        }
        await using var one = await database.CreateContextAsync();
        await using var two = await database.CreateContextAsync();
        await using var first = await one.Database.BeginReadCommittedAsync(CancellationToken.None);
        var owner = (await EfDocumentCustodyStore.ReserveCaseImagesAsync(
            one, caseId, [Candidate("one")], DateTimeOffset.UtcNow, CancellationToken.None))["one"];
        Assert.True(owner.OwnsHash);
        two.Add(new CaseImageFilingEntity
        {
            Id = Guid.NewGuid(), CaseId = caseId, OperationKey = "two", Sha256 = owner.Sha256,
            OwnsHash = true, RecordedAtUtc = DateTimeOffset.UtcNow
        });
        var other = two.SaveChangesAsync();
        await first.CommitAsync();
        var error = await Assert.ThrowsAsync<DbUpdateException>(() => other);
        Assert.True(error.GetBaseException() is SqlException { Number: 2601 or 2627 });
    }

    [Fact]
    public async Task AnAbandonedReservationCannotBeBoundByTheLateWorkerOrBlockTheNextArrival()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var caseId = await SeedCaseAsync(database);
        await using var late = await database.CreateContextAsync();
        await using var first = await late.Database.BeginReadCommittedAsync(CancellationToken.None);
        var owner = (await EfDocumentCustodyStore.ReserveCaseImagesAsync(
            late, caseId, [Candidate("case-intake:one")], DateTimeOffset.UtcNow, CancellationToken.None))["case-intake:one"];
        await first.CommitAsync();
        await using (var withdrawal = await database.CreateContextAsync())
        {
            var abandoned = await withdrawal.Set<CaseImageFilingEntity>().SingleAsync();
            await EfDocumentCustodyStore.ReleaseAsync(withdrawal, caseId, [abandoned],
                [abandoned.Sha256], DateTimeOffset.UtcNow, CancellationToken.None);
            await withdrawal.SaveChangesAsync();
        }
        await using var other = await database.CreateContextAsync();
        await using var transaction = await other.Database.BeginReadCommittedAsync(CancellationToken.None);
        var replacement = (await EfDocumentCustodyStore.ReserveCaseImagesAsync(
            other, caseId, [Candidate("new")], DateTimeOffset.UtcNow, CancellationToken.None))["new"];
        Assert.True(replacement.OwnsHash);
        await transaction.CommitAsync();
        owner.VersionId = Guid.NewGuid();
        await StageImageAsync(late, caseId, Guid.NewGuid(), owner.VersionId.Value, Guid.NewGuid());
        await Assert.ThrowsAsync<DbUpdateConcurrencyException>(() => late.SaveChangesAsync());
        Assert.Empty(await other.Set<DocumentVersionEntity>().ToListAsync());
    }

    [Fact]
    public async Task SixtyImagesUseOneCommandAndIgnoreNeitherRemovedImagesNorPreexistingCopies()
    {
        var observer = new ReservationCounter();
        await using var database = await LocalDbTestDatabase.CreateAsync(
            configureDatabase: options => options.AddInterceptors(observer));
        var caseId = await SeedCaseAsync(database);
        var other = await SeedCaseAsync(database, sequence: 2);
        await SeedCurrentImageAsync(database, caseId);
        await SeedCurrentImageAsync(database, caseId);
        await using var db = await database.CreateContextAsync();
        var held = await db.Set<DocumentVersionEntity>().ToListAsync();
        Assert.Equal(2, held.Count);
        foreach (var image in held)
        {
            image.IsLogicallyRemoved = true;
            image.IsCurrent = false;
        }
        await db.SaveChangesAsync();
        var batch = Enumerable.Range(0, 60).Select(index => Candidate($"asset:{index}") with
        {
            Sha256 = index < 2 ? new string('a', 64) : (index / 2).ToString("x64", CultureInfo.InvariantCulture)
        }).ToArray();
        await using var transaction = await db.Database.BeginReadCommittedAsync(CancellationToken.None);
        var decisions = await EfDocumentCustodyStore.ReserveCaseImagesAsync(
            db, caseId, batch, DateTimeOffset.UtcNow, CancellationToken.None);
        Assert.Equal(1, observer.Count);
        Assert.Equal(60, decisions.Rows.Count);
        Assert.Equal(29, decisions.Rows.Values.Count(row => row.OwnsHash));
        Assert.False(decisions["asset:0"].OwnsHash);
        Assert.False(decisions["asset:1"].OwnsHash);
        Assert.True(decisions["asset:2"].OwnsHash);
        Assert.False(decisions["asset:3"].OwnsHash);
        var next = await EfDocumentCustodyStore.ReserveCaseImagesAsync(
            db, other, [batch[0]], DateTimeOffset.UtcNow, CancellationToken.None);
        Assert.True(next["asset:0"].OwnsHash);
        await Assert.ThrowsAsync<InvalidOperationException>(() => EfDocumentCustodyStore.ReserveCaseImagesAsync(
            db, caseId, [batch[0] with { Sha256 = new string('b', 64) }], DateTimeOffset.UtcNow, CancellationToken.None));
        await transaction.CommitAsync();
        var after = await db.Set<DocumentVersionEntity>().AsNoTracking().ToArrayAsync();
        Assert.Equal(held.Select(row => row.Id).Order(), after.Select(row => row.Id).Order());
        Assert.All(after, row => Assert.True(row.IsLogicallyRemoved));
    }

    [Fact]
    public async Task ConversationBadgeReadsSixtyPairsAcrossThreeCasesWithoutMixingTheirPictures()
    {
        var observer = new SqlStatementCounter();
        await using var database = await LocalDbTestDatabase.CreateAsync(
            configureDatabase: options => options.AddInterceptors(observer));
        var first = await SeedCaseAsync(database);
        var second = await SeedCaseAsync(database, sequence: 2);
        var third = await SeedCaseAsync(database, sequence: 3);
        var a = new string('a', 64);
        var b = new string('b', 64);
        await SeedCurrentImageAsync(database, first);
        await SeedCurrentImageAsync(database, first);
        var versionId = await VersionIdAsync(database, await SeedCurrentImageAsync(database, second));
        await SeedCurrentImageAsync(database, third);
        await using var db = await database.CreateContextAsync();
        await db.Set<DocumentVersionEntity>().Where(row => row.Id == versionId)
            .ExecuteUpdateAsync(set => set.SetProperty(row => row.Sha256, b));

        // The third Case also holds A, but no message on the page asks
        // about A on that Case. A cross product would report it anyway.
        var wanted = new List<EfDocumentCustodyStore.HeldImage>
        {
            new(first, a), new(first, b), new(second, a), new(second, b), new(third, b), new(third, new string('c', 64))
        };
        foreach (var number in Enumerable.Range(1, 18))
        {
            var missing = number.ToString("x64", CultureInfo.InvariantCulture);
            wanted.Add(new(first, missing));
            wanted.Add(new(second, missing));
            wanted.Add(new(third, missing));
        }
        observer.Reset();
        var held = await EfDocumentCustodyStore.HeldImagesAsync(db, [.. wanted], default);
        Assert.Equal(1, observer.CountContaining("CaseImageFilings", "DocumentVersions"));
        Assert.Equal(2, held.Length);
        Assert.Contains(new EfDocumentCustodyStore.HeldImage(first, a), held);
        Assert.Contains(new EfDocumentCustodyStore.HeldImage(second, b), held);
    }

    [Fact]
    public async Task AWaitingHashDoesNotBlockTheOtherFiftyNineAndAGrowingBatchRecognisesItsOwnFirstClaim()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var caseId = await SeedCaseAsync(database);
        await using var db = await database.CreateContextAsync();
        await using var transaction = await db.Database.BeginReadCommittedAsync(CancellationToken.None);
        var now = DateTimeOffset.UtcNow;
        var original = await EfDocumentCustodyStore.ReserveCaseImagesAsync(
            db, caseId, [Candidate(" first ")], now, CancellationToken.None);
        var batch = Enumerable.Range(0, 60).Select(index => Candidate($"upload:{index}") with
        {
            Sha256 = index == 0 ? new string('a', 64) : index.ToString("x64", CultureInfo.InvariantCulture)
        }).ToArray();
        var waiting = await EfDocumentCustodyStore.ReserveCaseImagesAsync(db, caseId, batch, now, CancellationToken.None);
        Assert.Equal("upload:0", Assert.Single(waiting.Waiting));
        Assert.Equal(59, waiting.Rows.Count);
        Assert.All(waiting.Rows.Values, row => Assert.True(row.OwnsHash));
        var grown = await EfDocumentCustodyStore.ReserveCaseImagesAsync(
            db, caseId, [Candidate("FIRST"), Candidate("second")], now, CancellationToken.None);
        Assert.Empty(grown.Waiting);
        Assert.Equal(original["first"].Id, grown["first"].Id);
        Assert.False(grown["second"].OwnsHash);

        await EfDocumentCustodyStore.ReleaseAsync(db, caseId, [original["first"]],
            [original["first"].Sha256], now, CancellationToken.None);
        await db.SaveChangesAsync();
        Assert.NotNull(grown["second"].ReleasedAtUtc);
        var retried = await EfDocumentCustodyStore.ReserveCaseImagesAsync(
            db, caseId, [Candidate("second"), Candidate("first")], now, CancellationToken.None);
        Assert.True(retried["second"].OwnsHash);
        Assert.False(retried["first"].OwnsHash);
        Assert.NotEqual(original["first"].Id, retried["first"].Id);
        await transaction.CommitAsync();
    }

    [Fact]
    public async Task AReplayedSkipCannotPreventANewArrivalFromTakingAnUnownedHash()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var caseId = await SeedCaseAsync(database);
        await using var db = await database.CreateContextAsync();
        db.Add(new CaseImageFilingEntity
        {
            Id = Guid.NewGuid(), CaseId = caseId, OperationKey = "earlier",
            Sha256 = new string('a', 64), OwnsHash = false, RecordedAtUtc = DateTimeOffset.UtcNow
        });
        await db.SaveChangesAsync();
        await using var transaction = await db.Database.BeginReadCommittedAsync(CancellationToken.None);
        var result = await EfDocumentCustodyStore.ReserveCaseImagesAsync(db, caseId,
            [Candidate("earlier"), Candidate("new"), Candidate("again")], DateTimeOffset.UtcNow, CancellationToken.None);
        Assert.False(result["earlier"].OwnsHash);
        Assert.True(result["new"].OwnsHash);
        Assert.False(result["again"].OwnsHash);
        await transaction.CommitAsync();
    }

    [Theory]
    [InlineData(ExternalWorkKinds.CreateCaseCustody)]
    [InlineData(ExternalWorkKinds.MergeImageCaseCustody)]
    [InlineData(ExternalWorkKinds.CopyTriageCaseFiles)]
    public async Task OnlyTheLastFailedAttemptEndsUnboundClaimsAndItsOwnDependentDecisions(string kind)
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var caseId = await SeedCaseAsync(database);
        await using var db = await database.CreateContextAsync();
        await using var transaction = await db.Database.BeginReadCommittedAsync(CancellationToken.None);
        var now = DateTimeOffset.UtcNow;
        var sourceId = Guid.NewGuid();
        var work = new ExternalWorkItemEntity
        {
            Id = Guid.NewGuid(), Kind = kind, State = ExternalWorkStatePersistence.Pending,
            CaseId = caseId, SourceCaseId = sourceId, OperationKey = "work"
        };
        var key = kind switch
        {
            ExternalWorkKinds.CopyTriageCaseFiles => $"triage-case-file:{sourceId:N}:{Guid.NewGuid():N}",
            ExternalWorkKinds.MergeImageCaseCustody => $"work:photograph:{Guid.NewGuid():N}",
            _ => "work:source"
        };
        var original = await EfDocumentCustodyStore.ReserveCaseImagesAsync(db, caseId,
            [Candidate(key), Candidate("repeated"), Candidate("other:source") with { Sha256 = new string('b', 64) }],
            now, CancellationToken.None);
        await EfDocumentCustodyStore.ReleaseFailedWorkAsync(db, work, now, CancellationToken.None);
        Assert.True(original[key].OwnsHash);
        work.State = ExternalWorkStatePersistence.Failed;
        await EfDocumentCustodyStore.ReleaseFailedWorkAsync(db, work, now, CancellationToken.None);
        await db.SaveChangesAsync();
        Assert.NotNull(original[key].ReleasedAtUtc);
        Assert.NotNull(original["repeated"].ReleasedAtUtc);
        Assert.True(original["other:source"].OwnsHash);
        var retry = await EfDocumentCustodyStore.ReserveCaseImagesAsync(db, caseId,
            [Candidate(key)], now, CancellationToken.None);
        Assert.True(retry[key].OwnsHash);
        Assert.NotEqual(original[key].Id, retry[key].Id);
        await transaction.CommitAsync();
    }

    [Fact]
    public async Task ACurrentRetypedFileWithNoClaimStillCountsByItsBytes()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var caseId = await SeedCaseAsync(database);
        var id = await SeedCurrentImageAsync(database, caseId);
        await using var db = await database.CreateContextAsync();
        var occurrence = await db.Set<DocumentOccurrenceEntity>().SingleAsync(item => item.Id == id);
        occurrence.SemanticRole = DocumentSemanticRole.Other;
        var old = await db.Set<DocumentVersionEntity>().SingleAsync(item => item.Id == occurrence.VersionId);
        old.MediaType = "application/octet-stream";
        await db.SaveChangesAsync();
        await using var transaction = await db.Database.BeginReadCommittedAsync(CancellationToken.None);
        var result = await EfDocumentCustodyStore.ReserveCaseImagesAsync(db, caseId,
            [Candidate("later") with { MediaType = "image/webp" }], DateTimeOffset.UtcNow, CancellationToken.None);
        Assert.False(result["later"].OwnsHash);
        await transaction.CommitAsync();
    }

    private sealed class ReservationCounter : DbCommandInterceptor
    {
        public int Count { get; private set; }

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default)
        {
            if (command.CommandText.Contains("INSERT dbo.CaseImageFilings", StringComparison.Ordinal))
            {
                Count++;
            }
            return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
        }
    }
}
