using Pegasus.Core.Identity;
using Pegasus.Core.Operations;
using Pegasus.Core.Custody;
using Pegasus.Infrastructure.Persistence;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.EntityFrameworkCore;

namespace Pegasus.IntegrationTests;

[Trait("Category", "SqlServer")]
public sealed class OperationsPersistenceTests
{
    private static readonly DateTimeOffset FixedUtcNow =
        new(2031, 5, 6, 10, 30, 0, TimeSpan.Zero);

    [Fact]
    public async Task RequestProjectionReturnsRetryableExternalFailures()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var ids = await SeedRequestOperationsAsync(database);

        await using var scope = database.CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<IRequestOperationsProjectionStore>();
        var result = await store.GetAsync(100, FixedUtcNow, CancellationToken.None);

        Assert.Contains(result.Items, item => item.Id == ids.RetryableFailureId);
        Assert.DoesNotContain(result.Items, item => item.Id == ids.LeasedFailureId);
        Assert.All(result.Items, item => Assert.True(item.CanRetry));
    }

    [Fact]
    public async Task PreviouslyFailedDashboardWorkIsNotListedAsACustodyFailure()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var ids = await SeedRequestOperationsAsync(database);
        var photoId = Guid.NewGuid();
        await using (var context = await database.CreateContextAsync())
        {
            var photo = Work(photoId, ids.CaseId, null);
            photo.Kind = ExternalWorkKinds.DashboardPhoto;
            context.ExternalWorkItems.Add(photo);
            await context.SaveChangesAsync();
        }
        await using var scope = database.CreateAsyncScope();
        var result = await scope.ServiceProvider.GetRequiredService<IRequestOperationsProjectionStore>()
            .GetAsync(100, FixedUtcNow, CancellationToken.None);
        Assert.DoesNotContain(result.Items, item => item.Id == photoId);
        Assert.Contains(result.Items, item => item.Id == ids.RetryableFailureId);
    }

    [Fact]
    public async Task RequestProjectionIsBoundedAndSaysWhenTheLimitIsReached()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var ids = await SeedRequestOperationsAsync(database);

        await using (var context = await database.CreateContextAsync())
        {
            const int additionalUnleasedFailures = 100;

            var expiredLease = Work(Guid.NewGuid(), ids.CaseId, FixedUtcNow.AddMinutes(-1));
            var tokenWithoutExpiry = Work(Guid.NewGuid(), ids.CaseId, null);
            tokenWithoutExpiry.LeaseToken = "incomplete-lease";
            var expiryWithoutToken = Work(Guid.NewGuid(), ids.CaseId, null);
            expiryWithoutToken.LeaseExpiresAtUtc = FixedUtcNow.AddMinutes(-1);

            var operations = Enumerable.Range(0, additionalUnleasedFailures)
                    .Select(_ => Work(Guid.NewGuid(), ids.CaseId, null))
                    .Cast<object>()
                .Append(expiredLease)
                .Append(tokenWithoutExpiry)
                .Append(expiryWithoutToken);
            context.AddRange(operations);
            await context.SaveChangesAsync();
        }

        await using var scope = database.CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<IRequestOperationsProjectionStore>();
        var visible = await store.GetAsync(100, FixedUtcNow, CancellationToken.None);

        Assert.True(visible.LimitReached);
        Assert.Equal(100, visible.Items.Length);
        Assert.All(visible.Items, item =>
        {
            Assert.Equal(RequestOperationState.Failed, item.State);
            Assert.True(item.CanRetry);
        });
    }

    [Fact]
    public async Task OnlyALaterCompletedLookupOnTheSameCaseAnswersAFailedOne()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var ids = await SeedRequestOperationsAsync(database);
        var otherCaseId = await SeedAnotherCaseAsync(database, ids.CaseId);
        var earlier = Lookup(ids.CaseId, "completed", FixedUtcNow.AddHours(-3));
        var unanswered = Lookup(ids.CaseId, "failed", FixedUtcNow.AddHours(-2));
        var answered = Lookup(otherCaseId, "failed", FixedUtcNow.AddHours(-2));
        var later = Lookup(otherCaseId, "completed", FixedUtcNow.AddHours(-1));
        await using (var context = await database.CreateContextAsync())
        {
            context.ExternalWorkItems.AddRange(earlier, unanswered, answered, later);
            await context.SaveChangesAsync();
        }

        await using var scope = database.CreateAsyncScope();
        var result = await scope.ServiceProvider.GetRequiredService<IRequestOperationsProjectionStore>()
            .GetAsync(100, FixedUtcNow, CancellationToken.None);

        Assert.Contains(result.Items, item => item.Id == unanswered.Id);
        Assert.DoesNotContain(result.Items, item => item.Id == answered.Id);
    }

    [Fact]
    public async Task AnAnsweredLookupTakesNoPlaceWithinTheLimit()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var ids = await SeedRequestOperationsAsync(database);
        await using (var context = await database.CreateContextAsync())
        {
            // Both are newer than the outstanding failure the seed leaves.
            context.ExternalWorkItems.AddRange(
                Lookup(ids.CaseId, "failed", FixedUtcNow.AddHours(1)),
                Lookup(ids.CaseId, "completed", FixedUtcNow.AddHours(2)));
            await context.SaveChangesAsync();
        }

        await using var scope = database.CreateAsyncScope();
        var result = await scope.ServiceProvider.GetRequiredService<IRequestOperationsProjectionStore>()
            .GetAsync(1, FixedUtcNow, CancellationToken.None);

        Assert.Equal(ids.RetryableFailureId, Assert.Single(result.Items).Id);
        Assert.False(result.LimitReached);
    }

    [Fact]
    public async Task AFailedFileStopsNeedingAttentionOnceItHasReachedACase()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var ids = await SeedRequestOperationsAsync(database);
        var receiptId = Guid.NewGuid();
        var stagedId = Guid.NewGuid();
        await using (var context = await database.CreateContextAsync())
        {
            context.Add(Receipt(receiptId, "manual_upload", "failed-file.pdf", FixedUtcNow));
            context.IntakeStagedReceipts.Add(new IntakeStagedReceiptEntity
            {
                Id = stagedId,
                SourceFileName = "failed-file.pdf",
                MediaType = "application/pdf",
                SourceLength = 1,
                SourceHash = new string('2', 64),
                SourceChannel = "manual_upload",
                ExternalReceiptToken = $"operations:{stagedId:N}",
                ReceivedAtUtc = FixedUtcNow,
                Actor = "worker",
                StorageKey = $"staged/{stagedId:N}",
                StagedAtUtc = FixedUtcNow,
                WorkItem = new IntakeWorkItemEntity
                {
                    Id = Guid.NewGuid(),
                    StagedReceiptId = stagedId,
                    OperationKey = $"operations-intake:{stagedId:N}",
                    State = "failed",
                    AttemptCount = 1,
                    DueAtUtc = FixedUtcNow,
                    ProcessedReceiptId = receiptId,
                    FailureCode = "intake_processing_failure"
                }
            });
            await context.SaveChangesAsync();
        }

        await using var scope = database.CreateAsyncScope();
        var health = scope.ServiceProvider.GetRequiredService<IServiceHealthQueries>();
        Assert.Equal(1, (await health.GetIntakeDispatchHealthAsync(CancellationToken.None)).Failed);

        await using (var context = await database.CreateContextAsync())
        {
            context.IntakeManualAssociations.Add(new IntakeManualAssociationEntity
            {
                IntakeReceiptId = receiptId,
                CaseId = ids.CaseId,
                IsActive = true,
                Version = 0,
                LinkedAtUtc = FixedUtcNow,
                ActorKind = "Staff",
                ActorSubjectId = "operations-staff",
                ActorRolesJson = "[]",
                Reason = "Linked by hand.",
                LastOperationKey = $"operations-link:{Guid.NewGuid():N}"
            });
            await context.SaveChangesAsync();
        }

        Assert.Equal(0, (await health.GetIntakeDispatchHealthAsync(CancellationToken.None)).Failed);
    }

    [Fact]
    public async Task FailedIntakeCountKeepsTheLogCompositionAndDoesNotGrowStatements()
    {
        var counter = new SqlStatementCounter();
        await using var database = await LocalDbTestDatabase.CreateAsync(
            configureDatabase: options => options.AddInterceptors(counter));
        var ids = await SeedRequestOperationsAsync(database);
        var onCase = Guid.NewGuid();
        var unlinked = Guid.NewGuid();
        var retried = Guid.NewGuid();
        var allocated = Guid.NewGuid();
        var laterFailure = Guid.NewGuid();
        var accepted = Guid.NewGuid();
        await using (var context = await database.CreateContextAsync())
        {
            SeedFailedReceipt(context, onCase, "failed");
            SeedFailedReceipt(context, unlinked, "failed");
            SeedFailedReceipt(context, retried, "retry_scheduled");
            SeedFailedReceipt(context, allocated, "failed");
            SeedFailedReceipt(context, laterFailure, "failed");
            SeedFailedReceipt(context, accepted, "failed");
            context.CaseIntakeLinks.Add(new CaseIntakeLinkEntity
            {
                IntakeReceiptId = accepted, CaseId = ids.CaseId, CustodyWorkId = ids.RetryableFailureId,
                LinkedAtUtc = FixedUtcNow, ActorKind = "Staff", ActorSubjectId = "operations-staff",
                ActorRolesJson = "[]", Reason = "Accepted", OperationKey = $"operations-accept:{Guid.NewGuid():N}"
            });
            context.IntakeManualAssociations.AddRange(
                Association(onCase, ids.CaseId, active: true),
                Association(unlinked, ids.CaseId, active: false));
            context.IntakeAllocationAttempts.AddRange(
                Allocation(allocated, ids.CaseId, 1, "succeeded"),
                Allocation(laterFailure, ids.CaseId, 1, "succeeded"),
                Allocation(laterFailure, null, 2, "failed"),
                Allocation(unlinked, ids.CaseId, 1, "succeeded"));
            await context.SaveChangesAsync();
        }

        await using var scope = database.CreateAsyncScope();
        var health = scope.ServiceProvider.GetRequiredService<IServiceHealthQueries>();
        counter.Reset();
        Assert.Equal(2, (await health.GetIntakeDispatchHealthAsync(CancellationToken.None)).Failed);
        var initial = counter.Count;

        await using (var context = await database.CreateContextAsync())
        {
            for (var i = 0; i < 20; i++)
            {
                var id = Guid.NewGuid();
                SeedFailedReceipt(context, id, "failed");
                context.IntakeManualAssociations.Add(Association(id, ids.CaseId, active: true));
            }
            await context.SaveChangesAsync();
        }
        counter.Reset();
        Assert.Equal(2, (await health.GetIntakeDispatchHealthAsync(CancellationToken.None)).Failed);
        var withTwenty = counter.Count;

        await using (var context = await database.CreateContextAsync())
        {
            for (var i = 0; i < 20; i++)
            {
                var id = Guid.NewGuid();
                SeedFailedReceipt(context, id, "failed");
                context.IntakeManualAssociations.Add(Association(id, ids.CaseId, active: true));
            }
            await context.SaveChangesAsync();
        }
        counter.Reset();
        Assert.Equal(2, (await health.GetIntakeDispatchHealthAsync(CancellationToken.None)).Failed);
        Assert.True(initial > 0);
        Assert.Equal(initial, withTwenty);
        Assert.Equal(withTwenty, counter.Count);
        var countRead = Assert.Single(counter.Reads.Where(read =>
            read.CommandText.Contains("[IntakeReceipts]", StringComparison.Ordinal)));
        Assert.Equal(1, countRead.Rows);
    }

    private static void SeedFailedReceipt(PegasusDbContext context, Guid receiptId, string state)
    {
        var stagedId = Guid.NewGuid();
        context.IntakeReceipts.Add(Receipt(receiptId, "manual_upload", "failed-file.pdf", FixedUtcNow));
        context.IntakeStagedReceipts.Add(new IntakeStagedReceiptEntity
        {
            Id = stagedId,
            SourceFileName = "failed-file.pdf",
            MediaType = "application/pdf",
            SourceLength = 1,
            SourceHash = new string('2', 64),
            SourceChannel = "manual_upload",
            ExternalReceiptToken = $"operations:{stagedId:N}",
            ReceivedAtUtc = FixedUtcNow,
            Actor = "worker",
            StorageKey = $"staged/{stagedId:N}",
            StagedAtUtc = FixedUtcNow,
            WorkItem = new IntakeWorkItemEntity
            {
                Id = Guid.NewGuid(), StagedReceiptId = stagedId,
                OperationKey = $"operations-intake:{stagedId:N}", State = state,
                AttemptCount = 1, DueAtUtc = FixedUtcNow, ProcessedReceiptId = receiptId,
                FailureCode = "intake_processing_failure"
            }
        });
    }

    private static IntakeManualAssociationEntity Association(Guid receiptId, Guid caseId, bool active) => new()
    {
        IntakeReceiptId = receiptId, CaseId = caseId, IsActive = active, Version = 0,
        LinkedAtUtc = FixedUtcNow, ActorKind = "Staff", ActorSubjectId = "operations-staff",
        ActorRolesJson = "[]", Reason = "Linked by hand.", LastOperationKey = $"operations-link:{Guid.NewGuid():N}"
    };

    private static IntakeAllocationAttemptEntity Allocation(Guid receiptId, Guid? caseId, int number, string status) => new()
    {
        Id = Guid.NewGuid(), IntakeReceiptId = receiptId, AttemptNumber = number,
        Kind = "automatic", Status = status, PrincipalCode = "OPS", ActorKind = "Staff",
        ActorSubjectId = "operations-staff", ActorRolesJson = "[]",
        OperationKey = $"operations-allocation:{Guid.NewGuid():N}", CommandHash = new string('a', 64),
        Reason = "Operations test", StartedAtUtc = FixedUtcNow, CaseId = caseId
    };

    private static async Task<Guid> SeedAnotherCaseAsync(LocalDbTestDatabase database, Guid beside)
    {
        await using var context = await database.CreateContextAsync();
        var first = await context.Cases.AsNoTracking().SingleAsync(item => item.Id == beside);
        var receiptId = Guid.NewGuid();
        var caseId = Guid.NewGuid();
        context.AddRange(
            Receipt(receiptId, "manual_upload", "another-origin.pdf", FixedUtcNow),
            new CaseEntity
            {
                Id = caseId,
                PrincipalId = first.PrincipalId,
                SequenceLineageId = first.SequenceLineageId,
                Year = first.Year,
                Sequence = first.Sequence + 1,
                Reference = "OPS-ANOTHER",
                Type = first.Type,
                InitialState = first.InitialState,
                CustodyState = first.CustodyState,
                OriginIntakeReceiptId = receiptId,
                CreatedAtUtc = FixedUtcNow,
                Version = 1,
                ConcurrencyToken = Guid.NewGuid()
            });
        await context.SaveChangesAsync();
        return caseId;
    }

    private static ExternalWorkItemEntity Lookup(Guid caseId, string state, DateTimeOffset at) => new()
    {
        Id = Guid.NewGuid(),
        CaseId = caseId,
        Kind = ExternalWorkKinds.VehicleLookup,
        OperationKey = $"work:{Guid.NewGuid():N}",
        State = state,
        AttemptCount = 1,
        DueAtUtc = at,
        CompletedAtUtc = state == "completed" ? at : null,
        FailureCode = state == "failed" ? "dvla_invalid" : null
    };

    private static async Task<(Guid CaseId, Guid RetryableFailureId, Guid LeasedFailureId)> SeedRequestOperationsAsync(
        LocalDbTestDatabase database)
    {
        await using var context = await database.CreateContextAsync();
        var organizationId = Guid.NewGuid();
        var lineageId = Guid.NewGuid();
        var principalId = Guid.NewGuid();
        var receiptId = Guid.NewGuid();
        var caseId = Guid.NewGuid();
        var retryableFailureId = Guid.NewGuid();
        var leasedFailureId = Guid.NewGuid();
        context.AddRange(
            new OrganizationEntity { Role = "principal", Id = organizationId, Name = "Request operations test", Version = 0 },
            new PrincipalSequenceLineageEntity { Id = lineageId, CreatedAtUtc = FixedUtcNow },
            new PrincipalEntity
            {
                Id = principalId,
                OrganizationId = organizationId,
                Code = "OPS",
                SequenceLineageId = lineageId,
                IsActive = true,
                Version = 0
            },
            Receipt(receiptId, "manual_upload", "request-origin.pdf", FixedUtcNow),
            new CaseEntity
            {
                Id = caseId,
                PrincipalId = principalId,
                SequenceLineageId = lineageId,
                Year = 2031,
                Sequence = 2,
                Reference = "OPS-REQUEST",
                Type = "inspection",
                InitialState = "NotReady",
                CustodyState = "Pending",
                OriginIntakeReceiptId = receiptId,
                CreatedAtUtc = FixedUtcNow,
                Version = 1,
                ConcurrencyToken = Guid.NewGuid()
            },
            new CaseWorkflowEntity
            {
                CaseId = caseId,
                State = "NotReady",
                Version = 1,
                ConcurrencyToken = Guid.NewGuid()
            },
            Work(retryableFailureId, caseId, null),
            Work(leasedFailureId, caseId, FixedUtcNow.AddHours(1)));
        await context.SaveChangesAsync();
        return (caseId, retryableFailureId, leasedFailureId);
    }

    private static IntakeReceiptEntity Receipt(
        Guid id,
        string channel,
        string fileName,
        DateTimeOffset receivedAt) => new()
    {
        Id = id,
        SourceFileName = fileName,
        MediaType = "application/pdf",
        SourceLength = 1,
        SourceHash = new string('0', 64),
        SourceChannel = channel,
        ExternalReceiptToken = $"operations:{id:N}",
        ReceivedAtUtc = receivedAt,
        ProcessedAtUtc = receivedAt,
        SourceReaderKey = "operations-test",
        SourceReaderVersion = "1",
        Version = 0,
        Decision = "case_created",
        DecisionReason = "Operations test",
        EvidenceJson = "[]",
        FieldsJson = "[]",
        OcrCandidatesJson = "[]"
    };

    private static ExternalWorkItemEntity Work(Guid id, Guid caseId, DateTimeOffset? leaseExpiry) => new()
    {
        Id = id,
        CaseId = caseId,
        Kind = "case_custody",
        OperationKey = $"work:{id:N}",
        State = "failed",
        AttemptCount = 2,
        DueAtUtc = FixedUtcNow,
        LeaseToken = leaseExpiry is null ? null : "leased",
        LeaseExpiresAtUtc = leaseExpiry,
        FailureCode = "failed",
        FailureReason = "Operations test failure"
    };
}
