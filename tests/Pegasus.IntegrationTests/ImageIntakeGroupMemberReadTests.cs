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
        var group = Guid.NewGuid();
        var otherGroup = Guid.NewGuid();
        var first = Receipts();
        var revised = Receipts();
        var demoted = Receipts();
        var unevaluated = Receipts();
        var other = Receipts();
        var otherUnregistered = Receipts();
        await using (var context = await factory.CreateDbContextAsync())
        {
            context.AddRange(Group(group), Group(otherGroup));
            foreach (var member in new[] { first, revised, demoted, unevaluated, other, otherUnregistered })
            {
                context.AddRange(StagedReceipt(member.Staged), Receipt(member.Earlier), Receipt(member.Latest));
            }
            // The two groups' ordinals interleave and the members are added
            // out of ordinal order, so the order read back is each group's
            // ordinal order and nothing else.
            context.AddRange(
                Member(group, 6, unevaluated.Staged),
                Member(otherGroup, 3, otherUnregistered.Staged),
                Member(group, 4, demoted.Staged),
                Member(group, 2, revised.Staged),
                Member(otherGroup, 1, other.Staged),
                Member(group, 0, first.Staged),
                Evaluation(first.Staged, first.Latest, 1),
                // Registered twice: still one member.
                Registered(first.Latest),
                Registered(first.Latest),
                // A later registered revision supersedes a registered one.
                Evaluation(revised.Staged, revised.Earlier, 1),
                Evaluation(revised.Staged, revised.Latest, 2),
                Registered(revised.Earlier),
                Registered(revised.Latest),
                // A later unregistered revision supersedes a registered one.
                Evaluation(demoted.Staged, demoted.Earlier, 1),
                Evaluation(demoted.Staged, demoted.Latest, 2),
                Registered(demoted.Earlier),
                Evaluation(other.Staged, other.Latest, 1),
                Registered(other.Latest),
                Evaluation(otherUnregistered.Staged, otherUnregistered.Latest, 1));
            await context.SaveChangesAsync();
        }

        commands.Reset();
        await using (var context = await factory.CreateDbContextAsync())
        {
            var all = await EfImageIntakeStore.ResolveGroupMemberReceiptsAsync(
                context, [group, otherGroup], false, CancellationToken.None);
            Assert.Equal(2, all.Count);
            Assert.Equal(
                new (int Ordinal, Guid ProcessedReceiptId)[] { (0, first.Latest), (2, revised.Latest), (4, demoted.Latest) },
                all[group]);
            Assert.Equal(
                new (int Ordinal, Guid ProcessedReceiptId)[] { (1, other.Latest), (3, otherUnregistered.Latest) },
                all[otherGroup]);

            var registered = await EfImageIntakeStore.ResolveGroupMemberReceiptsAsync(
                context, [group, otherGroup], true, CancellationToken.None);
            Assert.Equal(2, registered.Count);
            Assert.Equal(
                new (int Ordinal, Guid ProcessedReceiptId)[] { (0, first.Latest), (2, revised.Latest) },
                registered[group]);
            Assert.Equal(
                new (int Ordinal, Guid ProcessedReceiptId)[] { (1, other.Latest) },
                registered[otherGroup]);
        }

        var reads = commands.Statements
            .Where(text => text.Contains("[IntakeSubmissionGroupMembers]", StringComparison.Ordinal))
            .ToArray();
        Assert.Equal(2, reads.Length);
        Assert.All(reads, text => Assert.DoesNotContain("ROW_NUMBER", text, StringComparison.Ordinal));
    }

    /// <summary>A member's staged receipt and the receipts its evaluations may name.</summary>
    private sealed record MemberReceipts(Guid Staged, Guid Earlier, Guid Latest);

    private static MemberReceipts Receipts() => new(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());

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
        OperationKey = $"register:{Guid.NewGuid():N}", RequestFingerprint = "test", OccurredAtUtc = At,
        ExpectedIntakeVersion = 1, BeforeIntakeVersion = 1, AfterIntakeVersion = 2
    };
}
