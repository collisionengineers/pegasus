using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Pegasus.Core.Intake;
using Pegasus.Infrastructure.Persistence;

namespace Pegasus.IntegrationTests;

/// <summary>
/// A submission group's member receipts against SQL Server: each member
/// resolves through its latest evaluation to that evaluation's processed
/// receipt, in member ordinal order, a member with no evaluation has none,
/// and the registered read keeps only receipts registered as image intake.
/// The latest evaluation is read per member, never by numbering every
/// evaluation in the table (#2674).
/// </summary>
[Trait("Category", "SqlServer")]
public sealed class ImageIntakeGroupMemberReadTests
{
    private static readonly DateTimeOffset At = new(2026, 12, 11, 9, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task EachMemberResolvesThroughItsLatestEvaluationInOrdinalOrder()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var commands = new SqlStatementCounter();
        var factory = new PooledDbContextFactory<PegasusDbContext>(
            new DbContextOptionsBuilder<PegasusDbContext>()
                .UseSqlServer(database.ConnectionString)
                .AddInterceptors(commands)
                .Options);
        var groupId = Guid.NewGuid();
        var otherGroupId = Guid.NewGuid();
        var revisedStaged = Guid.NewGuid();
        var supersededReceipt = Guid.NewGuid();
        var revisedReceipt = Guid.NewGuid();
        var unregisteredStaged = Guid.NewGuid();
        var unregisteredReceipt = Guid.NewGuid();
        var unevaluatedStaged = Guid.NewGuid();
        var firstStaged = Guid.NewGuid();
        var firstReceipt = Guid.NewGuid();
        var otherStaged = Guid.NewGuid();
        var otherReceipt = Guid.NewGuid();
        await using (var context = await factory.CreateDbContextAsync())
        {
            context.AddRange(Group(groupId), Group(otherGroupId));
            foreach (var staged in new[] { revisedStaged, unregisteredStaged, unevaluatedStaged, firstStaged, otherStaged })
            {
                context.Add(StagedReceipt(staged));
            }
            foreach (var receipt in new[] { supersededReceipt, revisedReceipt, unregisteredReceipt, firstReceipt, otherReceipt })
            {
                context.Add(Receipt(receipt));
            }
            // Members are added out of ordinal order, so the order read back
            // is the ordinal's and not the insertion's.
            context.AddRange(
                Member(groupId, 3, unevaluatedStaged),
                Member(groupId, 2, unregisteredStaged),
                Member(groupId, 1, revisedStaged),
                Member(groupId, 0, firstStaged),
                Member(otherGroupId, 0, otherStaged),
                Evaluation(revisedStaged, supersededReceipt, 1),
                Evaluation(revisedStaged, revisedReceipt, 2),
                Evaluation(unregisteredStaged, unregisteredReceipt, 1),
                Evaluation(firstStaged, firstReceipt, 1),
                Evaluation(otherStaged, otherReceipt, 1),
                Registered(firstReceipt),
                Registered(supersededReceipt),
                Registered(revisedReceipt),
                Registered(otherReceipt));
            await context.SaveChangesAsync();
        }

        commands.Reset();
        await using (var context = await factory.CreateDbContextAsync())
        {
            var members = await EfImageIntakeStore.ResolveGroupMemberReceiptsAsync(
                context, groupId, CancellationToken.None);
            Assert.Equal(
                new (int Ordinal, Guid ProcessedReceiptId)[] { (0, firstReceipt), (1, revisedReceipt), (2, unregisteredReceipt) },
                members);

            var registered = await EfImageIntakeStore.ResolveOrderedImageReceiptIdsAsync(
                context, firstReceipt, groupId, CancellationToken.None);
            Assert.Equal(new[] { firstReceipt, revisedReceipt }, registered);
        }

        var reads = commands.Statements
            .Where(text => text.Contains("[IntakeSubmissionGroupMembers]", StringComparison.Ordinal))
            .ToArray();
        Assert.Equal(2, reads.Length);
        Assert.All(reads, text => Assert.DoesNotContain("ROW_NUMBER", text, StringComparison.Ordinal));
    }

    private static IntakeSubmissionGroupEntity Group(Guid id) => new()
    {
        Id = id, SourceChannel = "manual_upload", SubmissionToken = id.ToString("N"),
        ExpectedMemberCount = 4, Actor = "staff:test", ReceivedAtUtc = At, Version = 1
    };

    private static IntakeSubmissionGroupMemberEntity Member(Guid groupId, int ordinal, Guid stagedReceiptId) => new()
    {
        Id = Guid.NewGuid(), GroupId = groupId, Ordinal = ordinal, StagedReceiptId = stagedReceiptId,
        SourceFileName = $"member-{ordinal}.jpg", SourceHash = new string('c', 64), AddedAtUtc = At
    };

    private static IntakeStagedReceiptEntity StagedReceipt(Guid id) => new()
    {
        Id = id, SourceFileName = "member.jpg", MediaType = "image/jpeg", SourceLength = 3,
        SourceHash = new string('c', 64), SourceChannel = "manual_upload", ExternalReceiptToken = id.ToString("N"),
        ReceivedAtUtc = At, Actor = "staff:test", StorageKey = $"manual/{id:N}", StagedAtUtc = At
    };

    private static IntakeReceiptEntity Receipt(Guid id) => new()
    {
        Id = id, SourceFileName = "member.jpg", MediaType = "image/jpeg", SourceLength = 3,
        SourceHash = new string('c', 64), SourceChannel = "manual_upload", ExternalReceiptToken = id.ToString("N"),
        ReceivedAtUtc = At, ProcessedAtUtc = At, SourceReaderKey = "test", SourceReaderVersion = "1", Version = 1,
        Decision = "needs_sorting", DecisionReason = "test",
        EvidenceJson = EfIntakeReceiptStore.SerializeEvidence([]),
        FieldsJson = EfIntakeReceiptStore.SerializeFields([]),
        OcrCandidatesJson = EfIntakeReceiptStore.SerializeEnvelope<IReadOnlyList<ScannedPdfOcrCandidate>>([])
    };

    private static IntakeEvaluationEntity Evaluation(Guid stagedReceiptId, Guid receiptId, int revision) => new()
    {
        Id = Guid.NewGuid(), StagedReceiptId = stagedReceiptId, ProcessedReceiptId = receiptId,
        Revision = revision, EvaluatedAtUtc = At.AddMinutes(revision)
    };

    private static IntakeMutationHistoryEntity Registered(Guid receiptId) => new()
    {
        Id = Guid.NewGuid(), IntakeReceiptId = receiptId, EventType = "image_intake_registered",
        ActorKind = "Staff", ActorSubjectId = "staff:test", ActorRolesJson = "[]",
        OperationKey = $"register:{receiptId:N}", RequestFingerprint = "test", OccurredAtUtc = At,
        ExpectedIntakeVersion = 1, BeforeIntakeVersion = 1, AfterIntakeVersion = 2
    };
}
