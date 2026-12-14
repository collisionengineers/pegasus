using Pegasus.Core.Assessment;
using Pegasus.Core.Documents;
using Pegasus.Core.Identity;
using Pegasus.Core.Intake;

namespace Pegasus.Core.Tests.Documents;

public sealed class AddCaseDocumentTests
{
    private static readonly OriginalReportRead Read = new(OriginalReportReadState.NotRecognised);

    [Fact]
    public async Task OnlyAnAuditReportIsReadBeforeItIsFiled()
    {
        var store = new RecordingStore();
        var reader = new RecordingReader();
        var sut = new AddCaseDocument(store, reader);

        await sut.ExecuteAsync(Command(DocumentSemanticRole.ExternalEstimate));
        await sut.ExecuteAsync(Command(DocumentSemanticRole.AuditReport));

        Assert.Equal(("report.pdf", "application/pdf", 3), Assert.Single(reader.Reads));
        Assert.Collection(
            store.Reads,
            read => Assert.Null(read),
            read => Assert.Equal(Read, read));
    }

    [Fact]
    public async Task FindingAReplayPassesTheCommandStraightToTheStoreWithoutReadingTheReport()
    {
        var command = Command(DocumentSemanticRole.AuditReport);
        var documentId = Guid.NewGuid();
        var versionId = Guid.NewGuid();
        var replay = new AddCaseDocumentResult(
            new(Guid.NewGuid(), command.CaseId, documentId, versionId, command.SemanticRole,
                command.Source, command.SourceOccurrenceIdentity, DateTimeOffset.UnixEpoch, []),
            new(versionId, documentId, 1, command.FileName, command.MediaType, command.Content.Length,
                new string('a', 64), DocumentCustodyStatus.Pending, DateTimeOffset.UnixEpoch, command.Actor.SubjectId, true, false, null),
            true);
        var store = new RecordingStore { Replay = replay };
        var reader = new RecordingReader();
        using var source = new CancellationTokenSource();

        var found = await new AddCaseDocument(store, reader).FindReplayAsync(command, source.Token);

        Assert.Same(replay, found);
        Assert.Equal((command, source.Token), Assert.Single(store.ReplayRequests));
        Assert.Empty(reader.Reads);
        Assert.Empty(store.Reads);
    }

    [Fact]
    public async Task PerformCaseworkIsRequiredBeforeTheFileIsRead()
    {
        var store = new RecordingStore();
        var reader = new RecordingReader();
        var sut = new AddCaseDocument(store, reader);

        await Assert.ThrowsAsync<StaffAuthorizationException>(() => sut.ExecuteAsync(
            Command(DocumentSemanticRole.AuditReport) with { Actor = ActionActor.Principal(Guid.NewGuid()) }));

        Assert.Empty(reader.Reads);
        Assert.Empty(store.Reads);
    }

    private static AddCaseDocumentCommand Command(DocumentSemanticRole role) => new(
        Guid.NewGuid(),
        "report.pdf",
        "application/pdf",
        "PDF"u8.ToArray(),
        role,
        DocumentSource.StaffUpload,
        "added-report",
        ActionActor.Staff(Guid.NewGuid(), [StaffRole.User]),
        "add-report",
        4,
        "lease-token");

    private sealed class RecordingStore : IAddCaseDocumentStore
    {
        public List<OriginalReportRead?> Reads { get; } = [];

        public AddCaseDocumentResult? Replay { get; init; }
        public List<(AddCaseDocumentCommand, CancellationToken)> ReplayRequests { get; } = [];

        public Task<AddCaseDocumentResult?> FindReplayAsync(
            AddCaseDocumentCommand command, CancellationToken cancellationToken)
        {
            ReplayRequests.Add((command, cancellationToken));
            return Task.FromResult(Replay);
        }

        public Task<AddCaseDocumentResult> AddAsync(
            AddCaseDocumentCommand command, OriginalReportRead? read, CancellationToken cancellationToken = default)
        {
            Reads.Add(read);
            return Task.FromResult<AddCaseDocumentResult>(null!);
        }
    }

    private sealed class RecordingReader : IReadOriginalReport
    {
        public List<(string FileName, string MediaType, int Length)> Reads { get; } = [];

        public Task<OriginalReportRead> ForContentAsync(
            string fileName, string mediaType, ReadOnlyMemory<byte> content, CancellationToken cancellationToken)
        {
            Reads.Add((fileName, mediaType, content.Length));
            return Task.FromResult(Read);
        }

        public Task<OriginalReportRead> ForDocumentAsync(
            ActionActor actor, Guid caseId, Guid occurrenceId, Guid versionId, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<OriginalReportReading?> ForIntakeAsync(
            Guid receiptId, Guid standaloneAuditEvidenceId, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<OriginalReportRecognition> RecogniseFiledAssetAsync(
            Guid receiptId, IntakeAssetRecord asset, CancellationToken cancellationToken) =>
            throw new NotSupportedException();
    }
}
