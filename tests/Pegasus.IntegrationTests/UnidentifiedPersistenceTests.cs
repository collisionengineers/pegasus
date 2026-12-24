using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Pegasus.Core;
using Pegasus.Core.Cases;
using Pegasus.Core.Identity;
using Pegasus.Core.ImageIntake;
using Pegasus.Core.Intake;
using Pegasus.Core.Intake.Unidentified;
using Pegasus.Core.Workflow;
using Pegasus.Infrastructure.Persistence;

namespace Pegasus.IntegrationTests;

/// <summary>
/// EfUnidentifiedStore against the real migration: the history-truncation,
/// replay-fingerprint, and destination-validation fixes from the Unidentified
/// review, which had no persistence-level coverage.
/// </summary>
[Trait("Category", "SqlServer")]
public sealed class UnidentifiedPersistenceTests
{
    private static readonly DateTimeOffset CreatedAtUtc =
        new(2031, 8, 9, 10, 0, 0, TimeSpan.Zero);

    private static readonly ActionActor Editor = ActionActor.Automation("test-worker");

    [Fact]
    public async Task ResolutionStopsNotesUntilReopenAndKeepsEarlierPagesAndAuthors()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        await using var scope = database.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var item = await RegisterAsync(services.GetRequiredService<IRegisterUnidentified>(), Guid.NewGuid());
        var store = services.GetRequiredService<IUnidentifiedStore>();
        var add = services.GetRequiredService<AddIntakeRecordNote>();
        var notes = services.GetRequiredService<IIntakeRecordTimelineStore>();
        var record = IntakeRecord.Unidentified(item.Id);
        var request = new AddIntakeRecordNoteRequest(record, ActionActor.Automation("test-worker"), "first", "First");
        var token = CancellationToken.None;
        await add.ExecuteAsync(request, token);
        var edit = await ClaimAsync(services, item);
        var (resolved, _) = await TransitionAsync(store, "resolve", item, "resolve-item", edit);
        await add.ExecuteAsync(request, token);
        var next = request with { OperationKey = "next", Note = "Next" };
        await Assert.ThrowsAsync<UnidentifiedVersionConflictException>(() => add.ExecuteAsync(next, token));
        var first = Assert.Single((await notes.ListNotesAsync(record, 1, token)).Items);
        Assert.Equal(nameof(ActorKind.Automation), first.ActorKind);
        Assert.Equal("test-worker", first.Actor);

        await TransitionAsync(store, "reopen", resolved, "reopen-item", edit);
        await add.ExecuteAsync(next, token);
        await using var context = await services.GetRequiredService<IDbContextFactory<PegasusDbContext>>()
            .CreateDbContextAsync(token);
        context.IntakeRecordNotes.AddRange(Enumerable.Range(1, CaseTimelinePage.Size - 1).Select(index =>
            new IntakeRecordNoteEntity
            {
                Id = Guid.NewGuid(),
                UnidentifiedItemId = item.Id,
                Note = "Earlier",
                ActorKind = first.ActorKind,
                ActorSubjectId = first.Actor,
                ActorRolesJson = "[]",
                OccurredAtUtc = first.OccurredAtUtc.AddDays(-index),
                OperationKey = $"earlier-{index}",
                RequestHash = new string('0', 64)
            }));
        await context.SaveChangesAsync(token);
        var newest = await notes.ListNotesAsync(record, 0, token);
        var oldest = await notes.ListNotesAsync(record, 99, token);
        Assert.Equal(CaseTimelinePage.Size + 1, newest.Total);
        Assert.Equal(CaseTimelinePage.Size, newest.Items.Count);
        Assert.Contains(newest.Items, note => note.EntryId == first.EntryId);
        Assert.Contains(newest.Items, note => note.Reason == "Next");
        Assert.Equal(2, oldest.Page);
        Assert.Equal(first.OccurredAtUtc.AddDays(1 - CaseTimelinePage.Size), Assert.Single(oldest.Items).OccurredAtUtc);
    }

    [Fact]
    public async Task ReadingsKeepTheirOrderAcrossTheHistoryPageBoundaryAlongsideEvents()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        await using var scope = database.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var item = await RegisterAsync(services.GetRequiredService<IRegisterUnidentified>(), Guid.NewGuid());
        var origin = Assert.Single(await services.GetRequiredService<IUnidentifiedStore>().HistoryAsync(item.Id));
        var token = CancellationToken.None;
        await using var context = await database.CreateContextAsync();
        var at = origin.OccurredAtUtc;
        context.Set<UnidentifiedHistoryEntity>().AddRange(Enumerable.Range(1, 55).Select(index =>
            new UnidentifiedHistoryEntity
            {
                Id = Guid.NewGuid(), UnidentifiedItemId = item.Id,
                PreviousState = nameof(UnidentifiedState.Open), NewState = nameof(UnidentifiedState.Resolved),
                ActorKind = nameof(ActorKind.Automation), ActorSubjectId = "test-worker", ActorRolesJson = "[]",
                OccurredAtUtc = at.AddMinutes(index), OperationKey = $"event-{index}", Reason = "Resolved"
            }));
        await context.SaveChangesAsync(token);

        ImageVrmSuggestion Reading(double minute) => new(
            Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), "fixture", new string('0', 64), "test", "1", "{}",
            VrmRecognitionOutcomeKind.Suggested, "AB12CDE", 0.9, null, null,
            at.AddMinutes(minute), ImageVrmSuggestionDisposition.Pending, null, null, null);
        // The first of two readings tied with the event at minute 8
        // takes the last place on page one. The other opens page two.
        ImageVrmSuggestion[] readings = [Reading(55.5), Reading(8), Reading(8), Reading(5.5)];
        var store = services.GetRequiredService<IIntakeRecordTimelineStore>();
        var record = IntakeRecord.Unidentified(item.Id);
        var first = await store.ListHistoryAsync(record, readings, 1, token);
        var second = await store.ListHistoryAsync(record, readings, 2, token);
        Assert.Equal(60, first.Total);
        Assert.Equal(60, second.Total);
        Assert.Equal(CaseTimelinePage.Size, first.Items.Count);
        Assert.Equal(10, second.Items.Count);
        Assert.Equal("event-8", first.Items[^2].Unidentified?.OperationKey);
        Assert.Equal(readings[1], first.Items[^1].Reading);
        Assert.Equal(readings[2], second.Items[0].Reading);
        Assert.Equal("event-7", second.Items[1].Unidentified?.OperationKey);
        Assert.Equal(readings[3], second.Items[3].Reading);
        var rows = first.Items.Concat(second.Items).ToArray();
        Assert.Equal(readings, rows.Select(row => row.Reading).OfType<ImageVrmSuggestion>());
        Assert.Equal(56, rows.Select(row => row.Unidentified).OfType<UnidentifiedHistoryEntry>()
            .DistinctBy(entry => entry.Id).Count());
    }

    [Fact]
    public async Task RegisteringAnOverlongSafeDetailTruncatesTheHistoryReasonInsteadOfFailing()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        await using var scope = database.CreateAsyncScope();
        var register = scope.ServiceProvider.GetRequiredService<IRegisterUnidentified>();
        var store = scope.ServiceProvider.GetRequiredService<IUnidentifiedStore>();

        // Exceeds UnidentifiedValidation.MaximumReasonLength (500) but stays
        // within MaximumDetailLength (1000), so registration itself is valid
        // and only the history row's narrower column is at risk.
        var overlongDetail = new string('a', 900);
        var origin = UnidentifiedOrigin.Receipt(Guid.NewGuid());

        var result = await register.ExecuteAsync(
            new(
                origin,
                UnidentifiedReasonCode.NoUsableIdentification,
                overlongDetail,
                ActionActor.SystemWorker("test-worker"),
                $"unidentified-test:{Guid.NewGuid():N}",
                CreatedAtUtc));

        Assert.Equal(overlongDetail, result.Item.SafeDetail);
        var history = await store.HistoryAsync(result.Item.Id);
        var entry = Assert.Single(history);
        Assert.Equal(500, entry.Reason.Length);
        Assert.Equal(overlongDetail[..500], entry.Reason);
    }

    [Fact]
    public async Task ResolvingWithAReusedKeyButADifferentTargetConflictsInsteadOfReplaying()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        await using var scope = database.CreateAsyncScope();
        var register = scope.ServiceProvider.GetRequiredService<IRegisterUnidentified>();
        var resolveStore = scope.ServiceProvider.GetRequiredService<IUnidentifiedStore>();
        var origin = UnidentifiedOrigin.Receipt(Guid.NewGuid());
        var registered = await register.ExecuteAsync(
            new(
                origin,
                UnidentifiedReasonCode.NoUsableIdentification,
                "test detail",
                ActionActor.SystemWorker("test-worker"),
                $"unidentified-test:{Guid.NewGuid():N}",
                CreatedAtUtc));
        var operationKey = $"unidentified-resolve-test:{Guid.NewGuid():N}";
        var actor = ActionActor.Automation("test-worker");

        // Resolve once as an ExternalReference.
        await ResolveOnceAsync(scope.ServiceProvider,
            new(
                registered.Item.Id,
                registered.Item.Version,
                actor,
                operationKey,
                "resolved",
                UnidentifiedResolutionTargetKind.ExternalReference,
                "target-1",
                null,
                CreatedAtUtc));

        // Reusing the same operation key with a different TargetKind must
        // conflict, not silently replay the first result.
        await Assert.ThrowsAsync<UnidentifiedOperationConflictException>(() =>
            resolveStore.ResolveAsync(
                new(
                    registered.Item.Id,
                    registered.Item.Version,
                    actor,
                    operationKey,
                    "resolved",
                    UnidentifiedResolutionTargetKind.Triage,
                    "target-1",
                    null,
                    CreatedAtUtc)));
    }

    /// <summary>
    /// #1484: two resolves, or two reopens, of one item under one key that
    /// arrive together are one transition. The item lock comes before the key
    /// probe, so the second waits for the first and replays it: one history
    /// row for the key, one version, and neither a version conflict nor a
    /// failed save. A stale version under another key still conflicts.
    /// </summary>
    [Theory]
    [InlineData("resolve")]
    [InlineData("reopen")]
    public async Task ATransitionWaitsForTheItemLockThenReplays(string transition)
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        await using var scope = database.CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<IUnidentifiedStore>();
        var item = await RegisterAsync(
            scope.ServiceProvider.GetRequiredService<IRegisterUnidentified>(),
            Guid.NewGuid());
        if (transition == "reopen")
        {
            item = (await RecordEditTestDriver.EditOnceAsync(
                scope.ServiceProvider,
                EditScopeKind.Unidentified,
                item.Id,
                Editor,
                held => TransitionAsync(store, "resolve", item, "unidentified-resolve-test:first", held))).Item;
        }
        var token = await ClaimAsync(scope.ServiceProvider, item);

        // A held item lock stops both transitions at their first statement,
        // so they meet the key probe together once it is released.
        await using var blocker = await database.CreateContextAsync();
        await using var blocking = await blocker.Database.BeginTransactionAsync();
        await blocker.Database.ExecuteSqlAsync(
            $"SELECT 1 FROM [UnidentifiedItems] WITH (UPDLOCK, HOLDLOCK) WHERE [Id] = {item.Id}");
        var gate = new LockStatementGate(expected: 2);
        var gated = new EfUnidentifiedStore(
            new PooledDbContextFactory<PegasusDbContext>(new DbContextOptionsBuilder<PegasusDbContext>()
                .UseSqlServer(database.ConnectionString)
                .AddInterceptors(gate)
                .Options));
        var operationKey = $"unidentified-{transition}-test:{Guid.NewGuid():N}";
        var transitions = new[]
        {
            Task.Run(() => TransitionAsync(gated, transition, item, operationKey, token)),
            Task.Run(() => TransitionAsync(gated, transition, item, operationKey, token))
        };
        var first = await Task.WhenAny(gate.Reached.Task, Task.WhenAny(transitions), Task.Delay(TimeSpan.FromMinutes(2)));
        if (first != gate.Reached.Task)
        {
            // A transition that ended before it reached the lock reports its own failure.
            await Task.WhenAll(transitions);
        }
        Assert.True(gate.Reached.Task.IsCompleted, "The transitions never reached the item lock.");
        await Task.Delay(TimeSpan.FromMilliseconds(500));
        await blocking.CommitAsync();

        var results = await Task.WhenAll(transitions);

        Assert.Single(results, result => !result.IsReplay);
        Assert.Single(results, result => result.IsReplay);
        Assert.All(results, result => Assert.Equal(item.Version + 1, result.Item.Version));
        Assert.Single(await store.HistoryAsync(item.Id), entry => entry.OperationKey == operationKey);
        await Assert.ThrowsAsync<UnidentifiedVersionConflictException>(() =>
            TransitionAsync(store, transition, item, $"unidentified-{transition}-test:stale", token));
    }

    /// <summary>
    /// #1484's incident: eight resolves of one item under one key in the same
    /// second. Whatever the interleaving, all eight succeed, one writes and
    /// seven replay, and the key has one history row.
    /// </summary>
    [Fact]
    public async Task EightParallelResolvesWithOneKeyWriteOneHistoryRow()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        await using var scope = database.CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<IUnidentifiedStore>();
        var item = await RegisterAsync(
            scope.ServiceProvider.GetRequiredService<IRegisterUnidentified>(),
            Guid.NewGuid());
        var operationKey = $"unidentified-resolve-test:{Guid.NewGuid():N}";
        var token = await ClaimAsync(scope.ServiceProvider, item);

        var results = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ =>
            Task.Run(() => TransitionAsync(store, "resolve", item, operationKey, token))));

        Assert.Single(results, result => !result.IsReplay);
        Assert.All(results, result => Assert.Equal(item.Version + 1, result.Item.Version));
        Assert.Single(await store.HistoryAsync(item.Id), entry => entry.OperationKey == operationKey);
    }

    /// <summary>
    /// One resolve to an external reference, or one reopen, of
    /// <paramref name="item"/> at its version under
    /// <paramref name="operationKey"/>, made under the edit scope <paramref name="token"/> proves.
    /// </summary>
    private static async Task<(UnidentifiedItem Item, bool IsReplay)> TransitionAsync(
        IUnidentifiedStore store,
        string transition,
        UnidentifiedItem item,
        string operationKey,
        string token)
    {
        if (transition == "resolve")
        {
            var resolved = await store.ResolveAsync(
                new(
                    item.Id,
                    item.Version,
                    Editor,
                    operationKey,
                    "resolved",
                    UnidentifiedResolutionTargetKind.ExternalReference,
                    "target-1",
                    null,
                    CreatedAtUtc)
                {
                    EditLeaseToken = token
                });
            return (resolved.Item, resolved.IsReplay);
        }

        var reopened = await store.ReopenAsync(
            new(item.Id, item.Version, Editor, operationKey, "reopened", CreatedAtUtc) { EditLeaseToken = token });
        return (reopened.Item, reopened.IsReplay);
    }

    private static async Task<string> ClaimAsync(IServiceProvider services, UnidentifiedItem item) =>
        (await services.GetRequiredService<IEditScopeLeases>().ClaimAsync(
            new(EditScopeKind.Unidentified, item.Id, item.Version, Editor, $"unidentified-edit:{Guid.NewGuid():N}"),
            CancellationToken.None)).Token;

    /// <summary>One resolution made under an edit scope of its own.</summary>
    private static Task<UnidentifiedResolveResult> ResolveOnceAsync(
        IServiceProvider services, ResolveUnidentifiedRequest request) =>
        RecordEditTestDriver.EditOnceAsync(
            services,
            EditScopeKind.Unidentified,
            request.UnidentifiedItemId,
            request.Actor,
            token => services.GetRequiredService<IUnidentifiedStore>()
                .ResolveAsync(request with { EditLeaseToken = token }));

    [Fact]
    public async Task AClosedQueueRowCarriesItsClosingReasonAndAnOpenRowNone()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        await using var scope = database.CreateAsyncScope();
        var register = scope.ServiceProvider.GetRequiredService<IRegisterUnidentified>();
        var store = scope.ServiceProvider.GetRequiredService<IUnidentifiedStore>();
        var actor = ActionActor.Automation("test-worker");
        async Task<UnidentifiedItem> RegisterAsync() => (await register.ExecuteAsync(
            new(
                UnidentifiedOrigin.Receipt(Guid.NewGuid()),
                UnidentifiedReasonCode.NoUsableIdentification,
                "test detail",
                ActionActor.SystemWorker("test-worker"),
                $"unidentified-test:{Guid.NewGuid():N}",
                CreatedAtUtc))).Item;
        var open = await RegisterAsync();
        var closed = await RegisterAsync();

        await ResolveOnceAsync(scope.ServiceProvider,
            new(
                closed.Id,
                closed.Version,
                actor,
                $"unidentified-close-test:{Guid.NewGuid():N}",
                "  No further action is required.  ",
                UnidentifiedResolutionTargetKind.Closed,
                CloseUnidentified.ClosedTargetId,
                null,
                CreatedAtUtc));

        var closedRow = Assert.Single(await store.ListClosedQueueAsync(null, 100));
        Assert.Equal(closed.Id, closedRow.Id);
        Assert.Equal("No further action is required.", closedRow.ResolutionReason);
        var openRow = Assert.Single(await store.ListQueueAsync(null));
        Assert.Equal(open.Id, openRow.Id);
        Assert.Null(openRow.ResolutionReason);
    }

    [Fact]
    public async Task ResolvingToANonexistentCaseIsRejectedBeforeChangingState()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        await using var scope = database.CreateAsyncScope();
        var register = scope.ServiceProvider.GetRequiredService<IRegisterUnidentified>();
        var resolve = scope.ServiceProvider.GetRequiredService<IResolveUnidentified>();
        var store = scope.ServiceProvider.GetRequiredService<IUnidentifiedStore>();
        var origin = UnidentifiedOrigin.Receipt(Guid.NewGuid());
        var registered = await register.ExecuteAsync(
            new(
                origin,
                UnidentifiedReasonCode.NoUsableIdentification,
                "test detail",
                ActionActor.SystemWorker("test-worker"),
                $"unidentified-test:{Guid.NewGuid():N}",
                CreatedAtUtc));

        await Assert.ThrowsAsync<UnidentifiedResolutionTargetNotFoundException>(() =>
            resolve.ExecuteAsync(
                new(
                    registered.Item.Id,
                    registered.Item.Version,
                    ActionActor.Automation("test-worker"),
                    $"unidentified-resolve-test:{Guid.NewGuid():N}",
                    "resolved",
                    UnidentifiedResolutionTargetKind.InstructionCase,
                    Guid.NewGuid().ToString("N"),
                    null,
                    CreatedAtUtc)));

        var reloaded = await store.GetAsync(registered.Item.Id);
        Assert.Equal(UnidentifiedState.Open, reloaded!.State);
    }

    /// <summary>
    /// The Unidentified tab filters: media kind is derived from the
    /// origin receipt's channel and content type, not a stored field, so this
    /// exercises the join and the classification together.
    /// </summary>
    [Fact]
    public async Task ListQueueClassifiesEachRowByItsReceiptsChannelAndContentType()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        await using var scope = database.CreateAsyncScope();
        var receiptStore = scope.ServiceProvider.GetRequiredService<IIntakeReceiptStore>();
        var register = scope.ServiceProvider.GetRequiredService<IRegisterUnidentified>();
        var store = scope.ServiceProvider.GetRequiredService<IUnidentifiedStore>();

        var emailReceiptId = await StoreReceiptAsync(
            receiptStore,
            IntakeSourceChannel.Mailbox,
            "message/rfc822",
            "unread-message.eml",
            subject: "Vehicle damage claim",
            senderAddress: "claimant@example.test");
        var imageReceiptId = await StoreReceiptAsync(
            receiptStore,
            IntakeSourceChannel.ManualUpload,
            "image/jpeg",
            "damage-photo.jpg");
        var documentReceiptId = await StoreReceiptAsync(
            receiptStore,
            IntakeSourceChannel.ManualUpload,
            "application/pdf",
            "instruction-letter.pdf");

        var emailItem = await RegisterAsync(register, emailReceiptId);
        var imageItem = await RegisterAsync(register, imageReceiptId);
        var documentItem = await RegisterAsync(register, documentReceiptId);

        var all = await store.ListQueueAsync(null);
        Assert.Contains(all, row => row.Id == emailItem.Id);
        Assert.Contains(all, row => row.Id == imageItem.Id);
        Assert.Contains(all, row => row.Id == documentItem.Id);

        var emailRow = Assert.Single(await store.ListQueueAsync(UnidentifiedMediaKind.Email), row => row.Id == emailItem.Id);
        Assert.Equal(UnidentifiedMediaKind.Email, emailRow.MediaKind);
        Assert.Equal(IntakeSourceChannel.Mailbox, emailRow.SourceChannel);
        Assert.Equal("Vehicle damage claim", emailRow.EmailSubject);
        Assert.Equal("claimant@example.test", emailRow.EmailSender);
        Assert.Null(emailRow.FileName);

        var imageRows = await store.ListQueueAsync(UnidentifiedMediaKind.Image);
        Assert.Contains(imageRows, row => row.Id == imageItem.Id);
        Assert.DoesNotContain(imageRows, row => row.Id == emailItem.Id || row.Id == documentItem.Id);
        var imageRow = Assert.Single(imageRows, row => row.Id == imageItem.Id);
        Assert.Equal(IntakeSourceChannel.ManualUpload, imageRow.SourceChannel);
        Assert.Equal("damage-photo.jpg", imageRow.FileName);

        var documentRows = await store.ListQueueAsync(null);
        var documentRow = Assert.Single(documentRows, row => row.Id == documentItem.Id);
        Assert.Equal(UnidentifiedMediaKind.Document, documentRow.MediaKind);
        Assert.Equal(IntakeSourceChannel.ManualUpload, documentRow.SourceChannel);
        Assert.Equal("instruction-letter.pdf", documentRow.FileName);
    }

    [Fact]
    public async Task ListQueueReadsTheChannelFromAGroupedOrigin()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        await using var scope = database.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var groupId = Guid.NewGuid();
        var channel = IntakeSourceChannel.WhatsApp;
        await services.GetRequiredService<IIntakeSubmissionGroupStore>().GetOrCreateAsync(
            groupId,
            channel,
            Guid.NewGuid().ToString("N"),
            1,
            "test-actor",
            CreatedAtUtc,
            null,
            cancellationToken: CancellationToken.None);
        var registered = await services.GetRequiredService<IRegisterUnidentified>().ExecuteAsync(
            new(
                UnidentifiedOrigin.SubmissionGroup(groupId),
                UnidentifiedReasonCode.NoUsableIdentification,
                "No readable registration was found.",
                ActionActor.SystemWorker("test-worker"),
                $"unidentified-group-test:{Guid.NewGuid():N}",
                CreatedAtUtc),
            CancellationToken.None);

        var row = Assert.Single(await services.GetRequiredService<IUnidentifiedStore>()
            .ListQueueAsync(null, CancellationToken.None));

        Assert.Equal(registered.Item.Id, row.Id);
        Assert.Equal(channel, row.SourceChannel);
    }

    /// <summary>
    /// Each queue read is one statement that reads the few origin columns a
    /// row shows: never the receipt's unrelated JSON columns, and the e-mail
    /// subject (which lives in the evidence JSON) only for an e-mail row.
    /// </summary>
    [Fact]
    public async Task TheQueueReadsOneStatementOfJustTheColumnsARowShows()
    {
        var counter = new SqlStatementCounter();
        await using var database = await LocalDbTestDatabase.CreateAsync(
            configureDatabase: options => options.AddInterceptors(counter));
        await using var scope = database.CreateAsyncScope();
        var receiptStore = scope.ServiceProvider.GetRequiredService<IIntakeReceiptStore>();
        var register = scope.ServiceProvider.GetRequiredService<IRegisterUnidentified>();
        var store = scope.ServiceProvider.GetRequiredService<IUnidentifiedStore>();
        var emailItem = await RegisterAsync(register, await StoreReceiptAsync(
            receiptStore,
            IntakeSourceChannel.Mailbox,
            "message/rfc822",
            "unread-message.eml",
            subject: "Vehicle damage claim",
            senderAddress: "claimant@example.test"));
        var imageItem = await RegisterAsync(register, await StoreReceiptAsync(
            receiptStore, IntakeSourceChannel.ManualUpload, "image/jpeg", "damage-photo.jpg"));
        var noReceiptItem = await RegisterAsync(register, Guid.NewGuid());

        counter.Reset();
        var all = await store.ListQueueAsync(null);

        Assert.Equal(1, counter.Count);
        var statement = Assert.Single(counter.Statements);
        Assert.DoesNotContain("[FieldsJson]", statement, StringComparison.Ordinal);
        Assert.DoesNotContain("[OcrCandidatesJson]", statement, StringComparison.Ordinal);
        Assert.Equal(3, all.Count);
        var email = Assert.Single(all, row => row.Id == emailItem.Id);
        Assert.Equal("Vehicle damage claim", email.EmailSubject);
        Assert.Equal("claimant@example.test", email.EmailSender);
        Assert.Equal("damage-photo.jpg", Assert.Single(all, row => row.Id == imageItem.Id).FileName);
        var orphan = Assert.Single(all, row => row.Id == noReceiptItem.Id);
        Assert.Equal(UnidentifiedMediaKind.Image, orphan.MediaKind);
        Assert.Null(orphan.FileName);

        counter.Reset();
        var emails = await store.ListQueueAsync(UnidentifiedMediaKind.Email);
        Assert.Equal(1, counter.Count);
        Assert.Equal(emailItem.Id, Assert.Single(emails).Id);
    }

    /// <summary>
    /// The Cases page pages the open queue newest first: windows of any size
    /// concatenate to the queue reversed with no row skipped or repeated, ties
    /// included; each window is one statement the database bounds and reads
    /// neither JSON column; the media-kind filter windows the same way; a bad
    /// window is refused.
    /// </summary>
    [Fact]
    public async Task TheOpenQueueWindowsPartitionTheQueueNewestFirstOneBoundedStatementEach()
    {
        var counter = new SqlStatementCounter();
        await using var database = await LocalDbTestDatabase.CreateAsync(
            configureDatabase: options => options.AddInterceptors(counter));
        await using var scope = database.CreateAsyncScope();
        var receiptStore = scope.ServiceProvider.GetRequiredService<IIntakeReceiptStore>();
        var register = scope.ServiceProvider.GetRequiredService<IRegisterUnidentified>();
        var store = scope.ServiceProvider.GetRequiredService<IUnidentifiedStore>();
        (IntakeSourceChannel Channel, string MediaType, string FileName)[] sources =
        [
            (IntakeSourceChannel.Mailbox, "message/rfc822", "window-0.eml"),
            (IntakeSourceChannel.ManualUpload, "image/jpeg", "window-1.jpg"),
            (IntakeSourceChannel.ManualUpload, "application/pdf", "window-2.pdf"),
            (IntakeSourceChannel.ManualUpload, "image/jpeg", "window-3.jpg"),
            (IntakeSourceChannel.ManualUpload, "image/png", "window-4.png")
        ];
        for (var index = 0; index < sources.Length; index++)
        {
            var (channel, mediaType, fileName) = sources[index];
            // Neighbours share a timestamp, so the Sequence tie-break decides them.
            await RegisterAsync(
                register,
                await StoreReceiptAsync(
                    receiptStore,
                    channel,
                    mediaType,
                    fileName,
                    subject: channel == IntakeSourceChannel.Mailbox ? "Window subject" : null,
                    senderAddress: channel == IntakeSourceChannel.Mailbox ? "window@example.test" : null),
                CreatedAtUtc.AddHours(index / 2));
        }

        var queue = await store.ListQueueAsync(null);
        var expected = queue.Reverse().Select(row => row.Id).ToArray();
        Assert.Equal(sources.Length, expected.Length);

        foreach (var size in new[] { 1, 2, sources.Length })
        {
            var windows = new List<UnidentifiedQueueRow>();
            for (var skip = 0; skip < sources.Length; skip += size)
            {
                windows.AddRange(await store.ListQueueWindowAsync(null, skip, size));
            }

            Assert.Equal(expected, windows.Select(row => row.Id));
        }

        Assert.Equal(
            CreatedAtUtc.AddHours(2),
            Assert.Single(await store.ListQueueWindowAsync(null, 0, 1)).ReceivedAtUtc);
        Assert.Empty(await store.ListQueueWindowAsync(null, sources.Length, 2));

        counter.Reset();
        var window = await store.ListQueueWindowAsync(null, 1, 2);
        Assert.Equal(expected[1..3], window.Select(row => row.Id));
        Assert.Equal(1, counter.Count);
        var read = Assert.Single(counter.Reads);
        Assert.Equal(2, read.Rows);
        Assert.DoesNotContain("[FieldsJson]", read.CommandText, StringComparison.Ordinal);
        Assert.DoesNotContain("[OcrCandidatesJson]", read.CommandText, StringComparison.Ordinal);

        var partitioned = new List<Guid>();
        foreach (var kind in Enum.GetValues<UnidentifiedMediaKind>())
        {
            var ofKind = await store.ListQueueWindowAsync(kind, 0, sources.Length);
            Assert.All(ofKind, row => Assert.Equal(kind, row.MediaKind));
            Assert.Equal(
                (await store.ListQueueAsync(kind)).Reverse().Select(row => row.Id),
                ofKind.Select(row => row.Id));
            partitioned.AddRange(ofKind.Select(row => row.Id));
        }

        Assert.Equal(expected.Order(), partitioned.Order());

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => store.ListQueueWindowAsync(null, -1, 1));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => store.ListQueueWindowAsync(null, 0, 0));
    }

    /// <summary>
    /// The Closed filter asks for its page size and the store returns only
    /// that many, newest closed first, in one statement.
    /// </summary>
    [Fact]
    public async Task TheClosedListIsBoundedInTheStoreAndNewestClosedFirst()
    {
        var counter = new SqlStatementCounter();
        await using var database = await LocalDbTestDatabase.CreateAsync(
            configureDatabase: options => options.AddInterceptors(counter));
        await using var scope = database.CreateAsyncScope();
        var receiptStore = scope.ServiceProvider.GetRequiredService<IIntakeReceiptStore>();
        var register = scope.ServiceProvider.GetRequiredService<IRegisterUnidentified>();
        var store = scope.ServiceProvider.GetRequiredService<IUnidentifiedStore>();
        var actor = ActionActor.Automation("test-worker");
        var closedIds = new List<Guid>();
        for (var index = 0; index < 4; index++)
        {
            var receiptId = await StoreReceiptAsync(
                receiptStore,
                index == 3 ? IntakeSourceChannel.Mailbox : IntakeSourceChannel.ManualUpload,
                index == 3 ? "message/rfc822" : "image/jpeg",
                $"closed-{index}.jpg");
            var item = await RegisterAsync(register, receiptId);
            await ResolveOnceAsync(scope.ServiceProvider,
                new(
                    item.Id,
                    item.Version,
                    actor,
                    $"unidentified-close-test:{Guid.NewGuid():N}",
                    $"Closed {index}.",
                    UnidentifiedResolutionTargetKind.Closed,
                    CloseUnidentified.ClosedTargetId,
                    null,
                    CreatedAtUtc.AddHours(index)));
            closedIds.Add(item.Id);
        }

        counter.Reset();
        var newestTwo = await store.ListClosedQueueAsync(null, 2);

        Assert.Equal(1, counter.Count);
        Assert.Equal(new[] { closedIds[3], closedIds[2] }, newestTwo.Select(row => row.Id));
        Assert.Equal("Closed 3.", newestTwo[0].ResolutionReason);
        Assert.Equal(4, (await store.ListClosedQueueAsync(null, 100)).Count);
        var imagesOnly = await store.ListClosedQueueAsync(UnidentifiedMediaKind.Image, 2);
        Assert.Equal(new[] { closedIds[2], closedIds[1] }, imagesOnly.Select(row => row.Id));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => store.ListClosedQueueAsync(null, 0));
    }

    private static async Task<UnidentifiedItem> RegisterAsync(
        IRegisterUnidentified register,
        Guid receiptId,
        DateTimeOffset? createdAtUtc = null)
    {
        var result = await register.ExecuteAsync(
            new(
                UnidentifiedOrigin.Receipt(receiptId),
                UnidentifiedReasonCode.NoUsableIdentification,
                "test detail",
                ActionActor.SystemWorker("test-worker"),
                $"unidentified-test:{Guid.NewGuid():N}",
                createdAtUtc ?? CreatedAtUtc));
        return result.Item;
    }

    private static async Task<Guid> StoreReceiptAsync(
        IIntakeReceiptStore receiptStore,
        IntakeSourceChannel channel,
        string mediaType,
        string sourceFileName,
        string? subject = null,
        string? senderAddress = null)
    {
        IReadOnlyList<IntakeEvidence> evidence = subject is null
            ? []
            : [new IntakeEvidence(
                IntakeEvidenceSource.Subject,
                IntakeEvidenceStrength.Strong,
                IntakeEvidenceFinding.Information,
                "subject",
                subject)];
        var mailRouteDecision = senderAddress is null
            ? null
            : new MailRouteEvaluationResult(
                MailRouteDisposition.NeedsSorting,
                null,
                [],
                "test route evaluation",
                "test-policy",
                1,
                [],
                [],
                new MailRouteIdentity(senderAddress, "transport"));

        var draft = new IntakeReceiptDraft(
            sourceFileName,
            mediaType,
            1024,
            Guid.NewGuid().ToString("N"),
            new IntakeSourceIdentity(channel, Guid.NewGuid().ToString("N")),
            CreatedAtUtc,
            CreatedAtUtc,
            "test-actor",
            IntakeDecision.NeedsSorting,
            "test decision reason",
            evidence,
            [],
            null,
            [],
            null,
            null,
            "test-reader",
            "1",
            null,
            null,
            MailRouteDecision: mailRouteDecision);

        var receipt = await receiptStore.StoreAsync(draft, CancellationToken.None);
        return receipt.Id;
    }

    /// <summary>
    /// The reopen and recheck members carry interface defaults so that
    /// in-memory doubles with no recheck queue stay honest (empty page, no
    /// watermark). That default is a trap for the one implementation that MUST
    /// override it: a production store silently inheriting it would report no
    /// stale resolutions for ever and the correction loop would never run. The
    /// queue window member's default fails closed, and the Cases page needs
    /// the production store to declare it.
    /// </summary>
    [Fact]
    public void TheProductionStoreDeclaresEveryReopenAndRecheckMemberItself()
    {
        var declared = typeof(Pegasus.Infrastructure.Persistence.EfUnidentifiedStore)
            .GetMethods(
                System.Reflection.BindingFlags.Public
                | System.Reflection.BindingFlags.Instance
                | System.Reflection.BindingFlags.DeclaredOnly)
            .Select(method => method.Name)
            .ToHashSet(StringComparer.Ordinal);

        Assert.Contains(nameof(IUnidentifiedStore.ReopenAsync), declared);
        Assert.Contains(nameof(IUnidentifiedStore.ListResolutionsToRecheckAsync), declared);
        Assert.Contains(nameof(IUnidentifiedStore.MarkResolutionRecheckedAsync), declared);
        Assert.Contains(nameof(IUnidentifiedStore.OldestOpenReceivedAtUtcAsync), declared);
        Assert.Contains(nameof(IUnidentifiedStore.ListQueueWindowAsync), declared);
    }

    /// <summary>#1156: Management Reports' Queues figures are two aggregates over the open items, not the queue's rows.</summary>
    [Fact]
    public async Task TheOldestOpenItemIsReadWithoutTheQueueAndIgnoresAClosedOne()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        await using var scope = database.CreateAsyncScope();
        var register = scope.ServiceProvider.GetRequiredService<IRegisterUnidentified>();
        var store = scope.ServiceProvider.GetRequiredService<IUnidentifiedStore>();
        Assert.Null(await store.OldestOpenReceivedAtUtcAsync());

        async Task<UnidentifiedItem> RegisterAtAsync(DateTimeOffset at) => (await register.ExecuteAsync(
            new(
                UnidentifiedOrigin.Receipt(Guid.NewGuid()),
                UnidentifiedReasonCode.NoUsableIdentification,
                "test detail",
                ActionActor.SystemWorker("test-worker"),
                $"unidentified-test:{Guid.NewGuid():N}",
                at))).Item;
        var closed = await RegisterAtAsync(CreatedAtUtc.AddHours(-1));
        await RegisterAtAsync(CreatedAtUtc);
        await RegisterAtAsync(CreatedAtUtc.AddHours(1));
        await ResolveOnceAsync(scope.ServiceProvider,
            new(
                closed.Id,
                closed.Version,
                ActionActor.Automation("test-worker"),
                $"unidentified-close-test:{Guid.NewGuid():N}",
                "No further action is required.",
                UnidentifiedResolutionTargetKind.Closed,
                CloseUnidentified.ClosedTargetId,
                null,
                CreatedAtUtc));

        Assert.Equal(CreatedAtUtc, await store.OldestOpenReceivedAtUtcAsync());
        Assert.Equal(2, await store.CountOpenAsync());
    }

    /// <summary>
    /// Keyset continuation over the Unidentified queue, against real SQL. The
    /// queue is oldest-first and moves constantly, so the pages must partition
    /// it exactly however small the page is.
    /// </summary>
    [Fact]
    public async Task TheUnidentifiedQueuePagesDeterministicallyByCursor()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        await using var scope = database.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var register = services.GetRequiredService<IRegisterUnidentified>();
        var store = services.GetRequiredService<IUnidentifiedStore>();

        for (var index = 0; index < 5; index++)
        {
            var receiptId = await StoreReceiptAsync(
                services.GetRequiredService<IIntakeReceiptStore>(),
                IntakeSourceChannel.ManualUpload,
                "application/pdf",
                $"cursor-{index}.pdf");
            await register.ExecuteAsync(
                new(
                    UnidentifiedOrigin.Receipt(receiptId),
                    UnidentifiedReasonCode.NoUsableIdentification,
                    "Retained for staff sorting.",
                    ActionActor.SystemWorker("intake-processing"),
                    $"unidentified-cursor-{index}",
                    CreatedAtUtc.AddMinutes(index)),
                CancellationToken.None);
        }

        var whole = await store.ListQueueAsync(null, CancellationToken.None);
        Assert.Equal(5, whole.Count);

        var actor = ActionActor.Staff(Guid.NewGuid(), [StaffRole.Administrator]);
        var list = new ListUnidentifiedQueueByCursor(
            store,
            new IntakeStablePersistenceTests.FakeCursorProtector());

        foreach (var pageSize in new[] { 1, 2, 5 })
        {
            var seen = new List<Guid>();
            string? cursor = null;
            var pages = 0;
            do
            {
                var page = await list.ExecuteAsync(new(actor, null, cursor, pageSize));
                Assert.True(page.Items.Count <= pageSize);
                seen.AddRange(page.Items.Select(item => item.Id));
                cursor = page.NextCursor;
                pages++;
                Assert.True(pages <= 10, "The continuation did not terminate.");
            }
            while (cursor is not null);

            Assert.Equal(whole.Select(row => row.Id), seen);
            Assert.Equal(seen.Count, seen.Distinct().Count());
        }
    }

    /// <summary>
    /// C01-R-1: the media-kind filter must not truncate the continuation.
    ///
    /// The queue is seeded so the OLDEST rows carry no matching row at all: with
    /// a page size of one, a filter applied after a bounded fetch window would
    /// return an empty page and a null cursor, and every matching row behind the
    /// non-matching ones would be silently unreachable. The filter runs in SQL
    /// beside the keyset bound and the Take, so the first page already holds the
    /// first matching row and the continuation ends only when the queue is
    /// exhausted.
    /// </summary>
    [Fact]
    public async Task AFilteredQueuePagesPastNonMatchingRowsWithoutDroppingAny()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        await using var scope = database.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var register = services.GetRequiredService<IRegisterUnidentified>();
        var store = services.GetRequiredService<IUnidentifiedStore>();

        // Oldest first: four documents, then two e-mails, then two images. Every
        // filter therefore has to page past rows that do not match it, and the
        // Email and Image filters have to page past four and six of them.
        (IntakeSourceChannel Channel, string MediaType)[] seeds =
        [
            (IntakeSourceChannel.ManualUpload, "application/pdf"),
            (IntakeSourceChannel.ManualUpload, "application/pdf"),
            (IntakeSourceChannel.Automation, "application/msword"),
            (IntakeSourceChannel.ManualUpload, "application/pdf"),
            (IntakeSourceChannel.Mailbox, "message/rfc822"),
            // A mailbox receipt is an e-mail whatever its content type is, so
            // this row must be caught by Email and NOT by Image.
            (IntakeSourceChannel.Mailbox, "image/jpeg"),
            (IntakeSourceChannel.ManualUpload, "image/jpeg"),
            // Upper case on purpose: the policy compares case-insensitively and
            // the SQL predicate must agree with it whatever the collation is.
            (IntakeSourceChannel.ManualUpload, "IMAGE/PNG")
        ];

        for (var index = 0; index < seeds.Length; index++)
        {
            var (channel, mediaType) = seeds[index];
            var receiptId = await StoreReceiptAsync(
                services.GetRequiredService<IIntakeReceiptStore>(),
                channel,
                mediaType,
                $"filtered-{index}{Path.GetExtension(mediaType) ?? string.Empty}");
            await register.ExecuteAsync(
                new(
                    UnidentifiedOrigin.Receipt(receiptId),
                    UnidentifiedReasonCode.NoUsableIdentification,
                    "Retained for staff sorting.",
                    ActionActor.SystemWorker("intake-processing"),
                    $"unidentified-filtered-{index}",
                    CreatedAtUtc.AddMinutes(index)),
                CancellationToken.None);
        }

        var actor = ActionActor.Staff(Guid.NewGuid(), [StaffRole.Administrator]);
        var list = new ListUnidentifiedQueueByCursor(
            store,
            new IntakeStablePersistenceTests.FakeCursorProtector());
        var whole = await store.ListQueueAsync(null, CancellationToken.None);
        Assert.Equal(seeds.Length, whole.Count);

        var byKind = new Dictionary<UnidentifiedMediaKind, List<Guid>>();
        foreach (var kind in new[]
        {
            UnidentifiedMediaKind.Document,
            UnidentifiedMediaKind.Email,
            UnidentifiedMediaKind.Image
        })
        {
            // Page size one: the smallest window, and the one that exposes an
            // after-the-fetch filter immediately.
            var seen = new List<Guid>();
            string? cursor = null;
            var pages = 0;
            do
            {
                var page = await list.ExecuteAsync(new(actor, kind, cursor, 1));
                Assert.True(page.Items.Count <= 1);
                // Every row a filtered page returns really is of that kind, as
                // the policy classifies it - which is what holds the SQL
                // predicate and UnidentifiedMediaKindPolicy together.
                Assert.All(page.Items, row => Assert.Equal(kind, row.MediaKind));
                seen.AddRange(page.Items.Select(row => row.Id));
                cursor = page.NextCursor;
                pages++;
                Assert.True(pages <= 20, "The filtered continuation did not terminate.");
            }
            while (cursor is not null);

            // The same rows, in the same order, as the unfiltered queue's own
            // rows of that kind: nothing skipped and nothing repeated.
            Assert.Equal(
                whole.Where(row => row.MediaKind == kind).Select(row => row.Id),
                seen);
            byKind[kind] = seen;
        }

        // The three filters partition the queue exactly. A row lost to a
        // truncated continuation, or claimed by two filters, breaks this.
        Assert.Equal(4, byKind[UnidentifiedMediaKind.Document].Count);
        Assert.Equal(2, byKind[UnidentifiedMediaKind.Email].Count);
        Assert.Equal(2, byKind[UnidentifiedMediaKind.Image].Count);
        Assert.Equal(
            whole.Select(row => row.Id).OrderBy(id => id),
            byKind.Values.SelectMany(ids => ids).OrderBy(id => id));

        // And a page large enough to hold every match still terminates with a
        // null cursor rather than offering an empty page after it.
        var single = await list.ExecuteAsync(new(actor, UnidentifiedMediaKind.Email, null, 50));
        Assert.Equal(2, single.Items.Count);
        Assert.Null(single.NextCursor);
    }
}
