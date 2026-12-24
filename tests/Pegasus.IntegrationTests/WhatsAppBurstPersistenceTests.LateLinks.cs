using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Pegasus.Core.Cases;
using Pegasus.Core.Custody;
using Pegasus.Core.Documents;
using Pegasus.Core.Identity;
using Pegasus.Core.ImageIntake;
using Pegasus.Core.Intake;
using Pegasus.Core.Intake.Unidentified;
using Pegasus.Core.WhatsApp;
using Pegasus.Core.Workflow;
using Pegasus.Infrastructure.Intake;
using Pegasus.Infrastructure.Persistence;
using Pegasus.Web.Authentication;

namespace Pegasus.IntegrationTests;

public sealed partial class WhatsAppBurstPersistenceTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ALateLinkTakesTheWholeRecordOnceAndTheFeedShowsItsHolderUntilThen(bool identified)
    {
        var statements = new SqlStatementCounter();
        var clock = new SweepClock();
        using var host = new IntakeWebApplicationFactory("Development", true, clock, commandInterceptor: statements,
            recognitionEngine: new FakeVrmRecognitionEngine(identified ? "SB12RHK" : null));
        using var configured = host.WithWebHostBuilder(builder =>
            builder.UseSetting("WhatsApp:Readers:office1:Token", "test-whatsapp-pages-token"));
        using var client = IntakeWebDriver.CreateClient(configured);
        await using var scope = configured.Services.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var database = await host.DatabaseAsync;
        var destination = await CreateDestinationAsync(services, "MJ68WFB");
        await ImageIntakeTestData.ProcessCustodyAsync(host, ExternalWorkKinds.CreateCaseCustody);
        await SettlePicturesAsync(database, services);
        await using var db = await database.CreateContextAsync();
        var ids = await db.Set<RetainedWhatsAppMessageEntity>().OrderBy(row => row.TimestampUtc)
            .Select(row => row.Id).ToArrayAsync();
        Assert.Equal(2, ids.Length);
        var chatId = await ChatIdAsync(database);
        Guid holder;
        string reference;
        if (identified)
        {
            var image = await db.ImageIntakes.AsNoTracking().SingleAsync();
            Assert.Equal("SB12RHK", image.NormalizedVehicleRegistration);
            holder = image.Id;
            reference = image.ImageIntakeReference;
            await ImageIntakeTestData.ProcessImageCaseCustodyAsync(host);
        }
        else
        {
            var item = await db.UnidentifiedItems.AsNoTracking().SingleAsync();
            Assert.Equal(nameof(UnidentifiedState.Open), item.State);
            holder = item.Id;
            reference = item.Reference;
        }
        var path = identified ? "VehicleImages" : "Unidentified";
        var chat = $"/WhatsApp?chatId={chatId:D}";
        var tab = $"/Cases/{destination:D}?handler=WhatsAppTab&mode=linked";
        var link = services.GetRequiredService<IWhatsAppCaseAssociationStore>();
        var sweep = ActivatorUtilities.CreateInstance<ReconcileLinkedWhatsAppBursts>(services);
        var failures = new List<Exception>();
        Task<int> RunAsync() => sweep.ExecuteAsync(5, (_, error) => failures.Add(error), default);

        // The first choice alone cannot move the record.
        await link.LinkAsync(new(LinkActor(), destination, [ids[0]], null, "first"), At, default);
        Assert.Equal(0, await RunAsync());
        Assert.Empty(await db.IntakeManualAssociations.ToListAsync());
        await link.LinkAsync(new(LinkActor(), destination, [ids[1]], null, "second"), At, default);
        Assert.False(await db.Cases.Where(row => row.Id == destination).Select(row => row.ImagesComplete).SingleAsync());

        foreach (var route in new[] { chat, tab })
        {
            var html = await IntakeWebDriver.GetHtmlAsync(client, route);
            Assert.Contains($"/{path}/{holder:D}", html, StringComparison.OrdinalIgnoreCase);
            Assert.Contains($">{reference}</a>", html, StringComparison.Ordinal);
        }
        var reads = services.GetRequiredService<IWhatsAppReads>();
        statements.Reset();
        var messages = await reads.ListForCaseAsync(destination, new(null, null, 50), default);
        Assert.Equal(2, messages.Count);
        Assert.All(messages, row => Assert.Equal(holder, row.IntakeRecord?.Id));
        Assert.True(statements.Count <= 4, statements.Describe());
        Assert.Equal(0, statements.CountContaining("[ImageIntakes]", "ROW_NUMBER("));
        statements.Reset();
        var thread = await reads.ListThreadAsync(chatId, new(null, null, 50), default);
        Assert.Equal(2, thread.Count);
        Assert.All(thread, row => Assert.Equal(holder, row.Message.IntakeRecord?.Id));
        Assert.True(statements.Count <= 4, statements.Describe());
        Assert.Equal(0, statements.CountContaining("[ImageIntakes]", "ROW_NUMBER("));

        // Start a fresh pass with only the persisted links, as after deployment.
        Assert.Equal(1, await RunAsync());
        Assert.Empty(failures);
        if (identified)
        {
            Assert.Equal(destination, await db.ImageIntakes.Select(row => row.MergedIntoCaseId).SingleAsync());
            await ImageIntakeTestData.ProcessCustodyAsync(host, ExternalWorkKinds.MergeImageCaseCustody);
        }
        else
        {
            var resolved = await db.UnidentifiedItems.AsNoTracking().SingleAsync();
            Assert.Equal(nameof(UnidentifiedState.Resolved), resolved.State);
            Assert.Equal(destination.ToString("N"), resolved.ResolutionTargetId);
            Assert.Equal(WhatsAppBurstIntake.DeclaredDestinationReason, resolved.ResolutionReason);
            var replay = await ActivatorUtilities.CreateInstance<ReplayCaseFilings>(services).ExecuteAsync(50, default);
            Assert.Equal(0, replay.Failures);
        }

        clock.AdvanceMinutes(15);
        Assert.Equal(0, await RunAsync());
        Assert.Empty(failures);
        Assert.Equal(2, await db.IntakeManualAssociations.CountAsync(row => row.IsActive && row.CaseId == destination
            && row.ActorKind == nameof(ActorKind.SystemWorker) && row.Reason == WhatsAppBurstIntake.DeclaredDestinationReason));
        Assert.True(await db.Cases.Where(row => row.Id == destination).Select(row => row.ImagesComplete).SingleAsync());
        Assert.Equal("MJ68WFB", await db.CaseDataFields.Where(row => row.WorkId == destination
            && row.FieldName == CaseDataFieldNames.VehicleRegistration).Select(row => row.Value).SingleAsync());
        Assert.Equal(2, await db.Set<DocumentOccurrenceEntity>().CountAsync(row =>
            row.CaseId == destination && row.SemanticRole == DocumentSemanticRole.Image));
        Assert.All(await reads.ListForCaseAsync(destination, new(null, null, 50), default), row =>
        {
            Assert.Null(row.IntakeRecord);
            Assert.True(Assert.Single(row.Cases).HeldOnCaseByContent);
        });
    }

    [Fact]
    public async Task OnlyOneCommonCaseCanTakeABurstAndAnUnlinkBeforeTheWriteWins()
    {
        var clock = new SweepClock();
        using var host = new IntakeWebApplicationFactory("Development", true, clock, recognitionEngine: new FakeVrmRecognitionEngine());
        await using var scope = host.Services.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var database = await host.DatabaseAsync;
        var first = await CreateDestinationAsync(services, "MJ68WFB");
        var second = await CreateDestinationAsync(services, "AB12CDE");
        await SettlePicturesAsync(database, services);
        var store = services.GetRequiredService<ILinkedWhatsAppBurstStore>();
        await LinkAsync(database, first, "shot-0");
        await LinkAsync(database, second, "shot-1");
        Assert.Empty(await store.ListLinkedBurstsAsync(5, default));
        await LinkAsync(database, first, "shot-1", operationKey: "both-on-first");
        var candidate = Assert.Single(await store.ListLinkedBurstsAsync(5, default));
        Assert.Equal(first, candidate.CaseId);
        await LinkAsync(database, second, "shot-0", operationKey: "both-on-second");
        Assert.Empty(await store.ListLinkedBurstsAsync(5, default));
        await using var db = await database.CreateContextAsync();
        await db.Set<WhatsAppMessageCaseLinkEntity>().Where(row => row.OperationKey == "both-on-first")
            .ExecuteUpdateAsync(set => set.SetProperty(row => row.UnlinkedAtUtc, At.AddMinutes(1))
                .SetProperty(row => row.UnlinkedByActor, "staff-1").SetProperty(row => row.UnlinkReason, "wrong Case"));
        await Assert.ThrowsAsync<IntakeAssociationConflictException>(() => store.LinkBurstAsync(candidate, default));
        clock.AdvanceMinutes(14);
        Assert.Empty(await store.ListLinkedBurstsAsync(5, default));
        clock.AdvanceMinutes(1);
        var changed = Assert.Single(await store.ListLinkedBurstsAsync(5, default));
        Assert.Equal(second, changed.CaseId);
        Assert.Empty(await db.IntakeManualAssociations.ToListAsync());

        // Staff had linked and then unlinked a receipt. Even the previously
        // listed choice must respect that history and roll the whole set back.
        var receiptId = await db.Set<RetainedWhatsAppMessageEntity>().Where(row => row.ProviderMessageId == "shot-1")
            .Select(row => row.IntakeReceiptId).SingleAsync();
        db.IntakeManualAssociations.Add(new IntakeManualAssociationEntity
        {
            IntakeReceiptId = receiptId!.Value, CaseId = first, Version = 1, IsActive = false,
            LinkedAtUtc = At, UnlinkedAtUtc = At.AddMinutes(1), ActorKind = nameof(ActorKind.Staff),
            ActorSubjectId = "staff-1", ActorRolesJson = "[]", Reason = "wrong Case", LastOperationKey = "withdrawn"
        });
        await db.SaveChangesAsync();
        Assert.Empty(await store.ListLinkedBurstsAsync(5, default));
        await Assert.ThrowsAsync<IntakeVersionConflictException>(() => store.LinkBurstAsync(changed, default));
        Assert.False(await db.IntakeManualAssociations.AnyAsync(row => row.IsActive));
        Assert.False(await db.Set<CaseImageFilingEntity>().AnyAsync());
        Assert.Equal(nameof(UnidentifiedState.Open), await db.UnidentifiedItems.Select(row => row.State).SingleAsync());
    }

    private static Task<Guid> PictureIdAsync(PegasusDbContext db, Guid receiptId) =>
        db.IntakeAssets.Where(asset => asset.IntakeReceiptId == receiptId).Select(asset => asset.Id).SingleAsync();

    /// <summary>
    /// A set with two cars, its first picture split off: that picture's message
    /// neither chooses the Case of the set it was sent in nor is linked to it.
    /// </summary>
    [Fact]
    public async Task APictureSplitOffASetNoLongerSpeaksForIt()
    {
        using var host = new IntakeWebApplicationFactory("Development", true, new SweepClock(),
            recognitionEngine: new FakeVrmRecognitionEngine());
        await using var scope = host.Services.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var database = await host.DatabaseAsync;
        var first = await CreateDestinationAsync(services, "MJ68WFB");
        var second = await CreateDestinationAsync(services, "AB12CDE");
        await SettlePicturesAsync(database, services);
        await using var db = await database.CreateContextAsync();
        var messages = await db.Set<RetainedWhatsAppMessageEntity>().AsNoTracking()
            .ToDictionaryAsync(row => row.ProviderMessageId);
        var item = await db.UnidentifiedItems.AsNoTracking().SingleAsync();
        var ticked = await PictureIdAsync(db, messages["shot-0"].IntakeReceiptId!.Value);
        var edit = await RecordEditTestDriver.ClaimAsAsync(host, EditScopeKind.Unidentified, item.Id, LinkActor());
        var made = await services.GetRequiredService<SplitImageIntake>().ExecuteAsync(new(
            IntakeRecord.Unidentified(item.Id), [ticked], "XY34ZZZ",
            LinkActor(), "split-first", "Another car.")
        {
            EditLeaseToken = edit.Token
        }, default);

        await LinkAsync(database, first, "shot-0");
        await LinkAsync(database, second, "shot-1");
        var candidate = Assert.Single(await services.GetRequiredService<ILinkedWhatsAppBurstStore>()
            .ListLinkedBurstsAsync(5, default));
        Assert.Equal(second, candidate.CaseId);
        Assert.Null(candidate.ImageIntakeId);

        string[] kept = [WhatsAppBurstIntake.MemberToken(messages["shot-0"].Id, 1)];
        var rest = await EfImageSourceResolution.WindowAsync(db, kept, default);
        Assert.Equal(messages["shot-1"].Id, Assert.Single(rest!.Members));
        var split = await EfImageSourceResolution.WindowAsync(db, [made.Record.Origin.SourceIdentity.ExternalReceiptToken], default);
        Assert.Equal(messages["shot-0"].Id, Assert.Single(split!.Members));
        Assert.Equal(nameof(UnidentifiedState.Open), await db.UnidentifiedItems.Select(row => row.State).SingleAsync());
    }

    /// <summary>
    /// A close of the item, or a link of the picture that would stay, is under
    /// way: the split waits for it, then refuses and moves nothing.
    /// </summary>
    [Theory]
    [InlineData("close")]
    [InlineData("link")]
    public async Task ASplitWaitsForACompetingChangeAndThenMovesNothing(string change)
    {
        using var host = new IntakeWebApplicationFactory("Development", true, new SweepClock(),
            recognitionEngine: new FakeVrmRecognitionEngine());
        await using var scope = host.Services.CreateAsyncScope();
        var database = await host.DatabaseAsync;
        var caseId = await CreateDestinationAsync(scope.ServiceProvider, "MJ68WFB");
        await SettlePicturesAsync(database, scope.ServiceProvider);
        await using var rival = await database.CreateContextAsync();
        var receiptIds = await rival.Set<RetainedWhatsAppMessageEntity>()
            .ToDictionaryAsync(row => row.ProviderMessageId, row => row.IntakeReceiptId!.Value);
        var itemId = await rival.UnidentifiedItems.Select(row => row.Id).SingleAsync();
        var ticked = await PictureIdAsync(rival, receiptIds["shot-0"]);
        var edit = await RecordEditTestDriver.ClaimAsAsync(host, EditScopeKind.Unidentified, itemId, LinkActor());

        await using var changing = await rival.Database.BeginTransactionAsync();
        if (change == "close")
        {
            Assert.NotNull(await EfUnidentifiedStore.LockItemAsync(rival, itemId, default));
        }
        else
        {
            await EfIntakeReceiptStore.LockAsync(rival, receiptIds["shot-1"], default);
        }
        // The split locks the group, then the item, then its edit scope, then the receipts.
        var gate = new LockStatementGate(expected: change == "close" ? 2 : 4);
        var store = new EfImageIntakeStore(new PooledDbContextFactory<PegasusDbContext>(
            new DbContextOptionsBuilder<PegasusDbContext>()
                .UseSqlServer(database.ConnectionString)
                .AddInterceptors(gate)
                .Options));
        var split = Task.Run(() => store.SplitAsync(new(
            IntakeRecord.Unidentified(itemId), [ticked], "XY34ZZZ", LinkActor(), "split-waiting", "Another car.")
        {
            EditLeaseToken = edit.Token
        }, default));
        if (await Task.WhenAny(gate.Reached.Task, split, Task.Delay(TimeSpan.FromMinutes(2))) == split)
        {
            // A split that ended before it reached the lock reports its own failure.
            await split;
        }
        Assert.True(gate.Reached.Task.IsCompleted, "The split never reached the lock.");
        if (change == "close")
        {
            var item = await rival.UnidentifiedItems.SingleAsync();
            item.State = nameof(UnidentifiedState.Resolved);
            item.ResolvedAtUtc = At;
            item.ResolvedByActorKind = nameof(ActorKind.Staff);
            item.ResolvedByActorSubjectId = LinkActor().SubjectId;
            item.ResolvedByActorRolesJson = "[]";
            item.ResolutionReason = "Not needed.";
            item.ResolutionTargetKind = nameof(UnidentifiedResolutionTargetKind.Closed);
            item.ResolutionTargetId = CloseUnidentified.ClosedTargetId;
            item.Version++;
        }
        else
        {
            var receipt = await rival.IntakeReceipts.SingleAsync(row => row.Id == receiptIds["shot-1"]);
            receipt.ManualAssociation = new()
            {
                IntakeReceiptId = receipt.Id,
                IntakeReceipt = receipt,
                CaseId = caseId,
                Case = await rival.Cases.SingleAsync(row => row.Id == caseId),
                IsActive = true,
                LinkedAtUtc = At,
                ActorKind = nameof(ActorKind.Staff),
                ActorSubjectId = LinkActor().SubjectId,
                ActorRolesJson = "[]",
                LastOperationKey = "link-waiting"
            };
            receipt.Version++;
        }
        await rival.SaveChangesAsync();
        await changing.CommitAsync();

        Assert.Equal(ImageIntakeSplitRules.NotOffered,
            (await Assert.ThrowsAsync<InvalidOperationException>(() => split)).Message);
        Assert.Empty(await rival.ImageIntakes.ToListAsync());
        Assert.Equal(2, (await rival.IntakeSubmissionGroups.AsNoTracking().Include(row => row.Members).SingleAsync()).Members.Count);
    }

    [Fact]
    public async Task ClosingVehicleImagesAfterDiscoveryKeepsTheRecordAndItsChip()
    {
        using var host = new IntakeWebApplicationFactory("Development", true,
            recognitionEngine: new FakeVrmRecognitionEngine("SB12RHK"));
        await using var scope = host.Services.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var database = await host.DatabaseAsync;
        var target = await CreateDestinationAsync(services, "MJ68WFB");
        await SettlePicturesAsync(database, services);
        await LinkAsync(database, target, "shot-0");
        await LinkAsync(database, target, "shot-1");
        var store = services.GetRequiredService<ILinkedWhatsAppBurstStore>();
        var candidate = Assert.Single(await store.ListLinkedBurstsAsync(5, default));
        var id = candidate.ImageIntakeId!.Value;
        var lease = await services.GetRequiredService<IEditScopeLeases>().ClaimAsync(
            new(EditScopeKind.ImageIntake, id, candidate.RecordVersion, LinkActor(), "close-lease"), default);
        await services.GetRequiredService<IImageIntakeStore>().CloseAsync(
            new(id, LinkActor(), "close", "No instruction.", candidate.RecordVersion) { EditLeaseToken = lease.Token }, default);

        Assert.Empty(await store.ListLinkedBurstsAsync(5, default));
        await Assert.ThrowsAsync<IntakeVersionConflictException>(() => store.LinkBurstAsync(candidate, default));
        await using var db = await database.CreateContextAsync();
        Assert.Empty(await db.IntakeManualAssociations.ToListAsync());
        var messages = await services.GetRequiredService<IWhatsAppReads>().ListForCaseAsync(target, new(null, null, 50), default);
        Assert.Equal(2, messages.Count);
        Assert.All(messages, row => Assert.Equal(id, row.IntakeRecord?.Id));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AnArchiveOrALiveEditAfterDiscoveryGuardsTheWriteAndLeavesTheNextSlotFree(bool archive)
    {
        var clock = new SweepClock();
        using var host = new IntakeWebApplicationFactory("Development", true, clock, recognitionEngine: new FakeVrmRecognitionEngine());
        await using var scope = host.Services.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var database = await host.DatabaseAsync;
        var first = await CreateDestinationAsync(services, "MJ68WFB");
        var second = await CreateDestinationAsync(services, "AB12CDE");
        await SettlePicturesAsync(database, services, separate: true);
        await LinkAsync(database, first, "shot-0");
        await LinkAsync(database, second, "shot-1");
        var store = services.GetRequiredService<ILinkedWhatsAppBurstStore>();
        var stale = Assert.Single(await store.ListLinkedBurstsAsync(1, default));
        Assert.Equal(first, stale.CaseId);
        await using var db = await database.CreateContextAsync();
        var workflow = await db.CaseWorkflows.SingleAsync(row => row.CaseId == first);
        if (archive)
        {
            workflow.ArchivedAtUtc = At;
            workflow.ArchivedByKind = nameof(ActorKind.Staff);
            workflow.ArchivedBySubjectId = "staff-1";
            workflow.ArchivedByRolesJson = "[]";
            workflow.ArchiveReason = "test";
            await db.SaveChangesAsync();
            await Assert.ThrowsAsync<CaseArchivedException>(() => store.LinkBurstAsync(stale, default));
        }
        else
        {
            workflow.EditLeaseHolder = "staff-1";
            workflow.EditLeaseHolderKind = nameof(ActorKind.Staff);
            workflow.EditLeaseTokenHash = new string('A', 64);
            workflow.EditLeaseExpiresAtUtc = clock.GetUtcNow().AddMinutes(25);
            await db.SaveChangesAsync();
            await Assert.ThrowsAsync<IntakeAssociationConflictException>(() => store.LinkBurstAsync(stale, default));
        }

        var sweep = ActivatorUtilities.CreateInstance<ReconcileLinkedWhatsAppBursts>(services);
        // The refusal has reached its retry time. An archive or a live
        // edit must still leave the one available slot for the next Case.
        clock.AdvanceMinutes(15);
        var refused = new List<Guid>();
        Assert.Equal(1, await sweep.ExecuteAsync(1, (group, _) => refused.Add(group), default));
        Assert.Empty(await store.ListLinkedBurstsAsync(5, default));
        Assert.Equal(stale.GroupId, await db.UnidentifiedItems.Where(row => row.State == nameof(UnidentifiedState.Open))
            .Select(row => row.OriginId).SingleAsync());
        Assert.Equal(second, await db.IntakeManualAssociations.Select(row => row.CaseId).SingleAsync());
        if (!archive)
        {
            clock.AdvanceMinutes(10);
            Assert.Equal(1, await sweep.ExecuteAsync(1, (group, _) => refused.Add(group), default));
            Assert.True(await db.IntakeManualAssociations.AnyAsync(row => row.CaseId == first));
        }
        Assert.Empty(refused);
    }

    /// <summary>
    /// The listing runs every minute. Its cost follows the open sets, not the
    /// history: a fixed few statements however many sets wait, a cut run among them.
    /// </summary>
    [Fact]
    public async Task TheLateLinkListingSendsAFixedFewStatementsForSeveralOpenSetsAndACutRun()
    {
        var statements = new SqlStatementCounter();
        using var host = new IntakeWebApplicationFactory("Development", true,
            recognitionEngine: new FakeVrmRecognitionEngine(), commandInterceptor: statements);
        await using var scope = host.Services.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var database = await host.DatabaseAsync;
        var first = await CreateDestinationAsync(services, "MJ68WFB");
        var second = await CreateDestinationAsync(services, "AB12CDE");
        await SettlePicturesAsync(database, services, separate: true);
        await LinkAsync(database, first, "shot-0");
        await LinkAsync(database, second, "shot-1");

        // The second set becomes one part of a run cut by size. The run's other
        // part holds a picture nobody has linked yet.
        await using var db = await database.CreateContextAsync();
        var shot = await MessageIdAsync(database, "shot-1");
        var runKey = await db.Set<WhatsAppBurstClaimMemberEntity>().Where(row => row.MessageId == shot)
            .Select(row => row.FirstMessageId).SingleAsync();
        var claim = await db.Set<WhatsAppBurstClaimEntity>().AsNoTracking().SingleAsync(row => row.FirstMessageId == runKey);
        await ApplyAsync(database, Image("shot-2", At.AddSeconds(500)));
        var part = await MessageIdAsync(database, "shot-2");
        await db.Set<WhatsAppBurstClaimEntity>().Where(row => row.FirstMessageId == runKey)
            .ExecuteUpdateAsync(set => set.SetProperty(row => row.RunKey, runKey));
        db.Set<WhatsAppBurstClaimEntity>().Add(new WhatsAppBurstClaimEntity
        {
            FirstMessageId = part,
            ChatId = claim.ChatId,
            SubmissionToken = "run-part",
            State = WhatsAppBurstClaimStates.Submitted,
            FirstTimestampUtc = At.AddSeconds(500),
            ClaimedAtUtc = At.AddMinutes(1),
            RunKey = runKey
        });
        db.Set<WhatsAppBurstClaimMemberEntity>().Add(new WhatsAppBurstClaimMemberEntity
        {
            MessageId = part,
            FirstMessageId = part,
            Ordinal = 0,
            MemberToken = "run-part-member",
            TimestampUtc = At.AddSeconds(500),
            StagedBlobKey = "run-part-key",
            MimeType = "image/jpeg",
            FileName = "shot-2.jpg"
        });
        await db.SaveChangesAsync();
        var store = services.GetRequiredService<ILinkedWhatsAppBurstStore>();

        statements.Reset();
        var listed = await store.ListLinkedBurstsAsync(5, default);
        Assert.True(statements.Count <= 6, statements.Describe());
        Assert.Equal(first, Assert.Single(listed).CaseId);

        await LinkAsync(database, second, "shot-2");
        statements.Reset();
        listed = await store.ListLinkedBurstsAsync(5, default);
        Assert.True(statements.Count <= 6, statements.Describe());
        Assert.Equal(2, listed.Count);
        Assert.Contains(listed, row => row.CaseId == first);
        Assert.Contains(listed, row => row.CaseId == second && row.FirstMessageId == runKey);
    }

    /// <summary>
    /// The late link check follows the rule a set files by when it arrives. A
    /// second Case that only system links put on every picture does not
    /// compete: the set is listed for the Case staff linked every picture to,
    /// or, with system links alone, for the Case that carries the typed
    /// registration. Two Cases staff linked every picture to leave the choice
    /// to the typed registration, and without one nothing is listed.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ASecondCaseOnEveryPictureBySystemLinksDoesNotCompeteOnTheLateLinkList(bool typed)
    {
        using var host = new IntakeWebApplicationFactory("Development", true, recognitionEngine: new FakeVrmRecognitionEngine());
        await using var scope = host.Services.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var database = await host.DatabaseAsync;
        var first = await CreateDestinationAsync(services, "MJ68WFB");
        var second = await CreateDestinationAsync(services, "AB12CDE");
        await SettlePicturesAsync(database, services);
        await LinkAsync(database, first, "shot-0");
        await LinkAsync(database, first, "shot-1");
        await LinkAsync(database, second, "shot-0", operationKey: "second-shot-0");
        await LinkAsync(database, second, "shot-1", operationKey: "second-shot-1");
        await using var db = await database.CreateContextAsync();
        await db.Set<WhatsAppMessageCaseLinkEntity>().Where(row => typed || row.CaseId == second)
            .ExecuteUpdateAsync(set => set
                .SetProperty(row => row.LinkedByActor, WhatsAppCaseAssociationPolicy.SystemActorId)
                .SetProperty(row => row.LinkReason, "quoted_reply"));
        if (typed)
        {
            await db.Set<CaseMatchIndexEntity>().Where(row => row.CaseId == first).ExecuteDeleteAsync();
            await IndexAsync(database, first, "MJ68WFB");
            await db.Set<WhatsAppBurstClaimEntity>().ExecuteUpdateAsync(set => set
                .SetProperty(row => row.TypedRegistration, "MJ68WFB"));
        }
        var store = services.GetRequiredService<ILinkedWhatsAppBurstStore>();
        Assert.Equal(first, Assert.Single(await store.ListLinkedBurstsAsync(5, default)).CaseId);

        // Staff link both Cases on every picture: two Cases by staff, so staff
        // links choose neither, and only a typed registration decides.
        await db.Set<WhatsAppMessageCaseLinkEntity>().ExecuteUpdateAsync(set => set
            .SetProperty(row => row.LinkedByActor, "staff-1")
            .SetProperty(row => row.LinkReason, "staff"));
        var listed = await store.ListLinkedBurstsAsync(5, default);
        if (typed)
        {
            Assert.Equal(first, Assert.Single(listed).CaseId);
        }
        else
        {
            Assert.Empty(listed);
        }
    }

    private sealed class SweepClock : TimeProvider
    {
        private DateTimeOffset now = At.AddMinutes(10);

        public override DateTimeOffset GetUtcNow() => now;

        internal void AdvanceMinutes(int minutes) => now = now.AddMinutes(minutes);
    }

    [Fact]
    public async Task APreviousCarsMergeCannotDeclareTheNextBurstWhileItIsSettling()
    {
        var clock = new SweepClock();
        using var host = new IntakeWebApplicationFactory("Development", true, clock, recognitionEngine: new TwoPlates());
        await using var scope = host.Services.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var database = await host.DatabaseAsync;
        var target = await CreateDestinationAsync(services, "MJ68WFB");
        await ImageIntakeTestData.ProcessCustodyAsync(host, ExternalWorkKinds.CreateCaseCustody);
        var secondTime = At.AddMinutes(8);
        await ApplyAsync(database, Image("first-car", At), Image("second-car", secondTime));
        await EnableChatMediaAsync(database);
        var staging = new InMemoryStaging();
        await StageContentAsync(database, staging, "default", "first-car", MultiFormatFixture.Photograph(1), At);
        await StageContentAsync(database, staging, "default", "second-car", MultiFormatFixture.Photograph(2), secondTime);
        var bursts = services.GetRequiredService<IWhatsAppBurstStore>();
        var submission = services.GetRequiredService<IGroupedIntakeSubmission>();
        var firstTick = new SettleWhatsAppMediaBursts(bursts, staging, submission, new FixedTimeProvider(secondTime.AddSeconds(30)));
        Assert.Equal(1, (await firstTick.ExecuteAsync(5, default)).Images);
        await using var db = await database.CreateContextAsync();
        var firstReceipt = await db.IntakeSubmissionGroupMembers.Select(row => row.StagedReceiptId).SingleAsync();
        await IntakeWebDriver.DrainStagedAsync(services, firstReceipt);
        await IntakeWebDriver.ReconcileGroupedImageIntakeAsync(services);
        await bursts.LinkReceiptsAsync(10, default);
        await LinkAsync(database, target, "first-car");
        var sweep = ActivatorUtilities.CreateInstance<ReconcileLinkedWhatsAppBursts>(services);
        var failures = new List<Exception>();
        Assert.Equal(1, await sweep.ExecuteAsync(5, (_, error) => failures.Add(error), default));
        Assert.Empty(failures);
        var secondId = await db.Set<RetainedWhatsAppMessageEntity>().Where(row => row.ProviderMessageId == "second-car")
            .Select(row => row.Id).SingleAsync();
        // The merge links the first car's own picture and no other picture.
        Assert.Empty(await db.Set<WhatsAppMessageCaseLinkEntity>().AsNoTracking()
            .Where(row => row.MessageId == secondId).ToArrayAsync());

        var secondTick = new SettleWhatsAppMediaBursts(bursts, staging, submission, new FixedTimeProvider(At.AddMinutes(11)));
        Assert.Equal(1, (await secondTick.ExecuteAsync(5, default)).Images);
        var secondClaim = await db.Set<WhatsAppBurstClaimEntity>().AsNoTracking().SingleAsync(row => row.FirstMessageId == secondId);
        Assert.Null(secondClaim.DeclaredCaseId);
        var staged = await db.IntakeSubmissionGroupMembers.Select(row => row.StagedReceiptId).ToArrayAsync();
        foreach (var id in staged.Where(id => id != firstReceipt))
        {
            await IntakeWebDriver.DrainStagedAsync(services, id);
        }
        await IntakeWebDriver.ReconcileGroupedImageIntakeAsync(services);
        var secondImage = await db.ImageIntakes.AsNoTracking().SingleAsync(row => row.NormalizedVehicleRegistration == "AB12CDE");
        Assert.Null(secondImage.MergedIntoCaseId);
    }

    [Theory]
    [InlineData("burst_or_album_sibling", false, false)]
    [InlineData("image_correspondence", false, false)]
    [InlineData("image_on_case", false, false)]
    [InlineData("burst_or_album_sibling,vehicle_registration", false, true)]
    [InlineData("quoted_reply", false, true)]
    [InlineData("staff", true, true)]
    [InlineData("image_correspondence", true, true)]
    public async Task OnlyEligibleLinksDeclareAtSettlement(string reason, bool staff, bool declares)
    {
        using var host = new IntakeWebApplicationFactory("Development", true, recognitionEngine: new FakeVrmRecognitionEngine());
        await using var scope = host.Services.CreateAsyncScope();
        var database = await host.DatabaseAsync;
        var target = await CreateDestinationAsync(scope.ServiceProvider, "MJ68WFB");
        await ApplyAsync(database, Image("settle-0", At), Image("settle-1", At.AddSeconds(10)));
        await ReadyAsync(database, wanted: true);
        await LinkAsync(database, target, "settle-0");
        await LinkAsync(database, target, "settle-1");
        await using var db = await database.CreateContextAsync();
        if (reason != "staff")
        {
            await db.Set<WhatsAppMessageCaseLinkEntity>().ExecuteUpdateAsync(set => set
                .SetProperty(row => row.LinkedByActor, WhatsAppCaseAssociationPolicy.SystemActorId)
                .SetProperty(row => row.LinkReason, reason));
        }
        if (staff && reason != "staff")
        {
            var ids = await db.Set<RetainedWhatsAppMessageEntity>().Select(row => row.Id).ToArrayAsync();
            var store = scope.ServiceProvider.GetRequiredService<IWhatsAppCaseAssociationStore>();
            Assert.Equal(2, (await store.LinkAsync(new(LinkActor(), target, ids, null, "confirm-before-settle"),
                At.AddMinutes(1), default)).AlreadyLinked);
        }
        var burst = Assert.Single(await StoreOf(database).ListSettledAsync(At.AddMinutes(2), 10, default));
        Assert.Equal(declares ? target : (Guid?)null, WhatsAppBurstIntake.DeclaredCase([.. burst.LinkedCaseIds.Values]));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ASiblingOnlyLinkReadsThePhotographWhileAStaffLinkFilesWithoutReading(bool staff)
    {
        var reader = new CountingPlateReader();
        using var host = new IntakeWebApplicationFactory("Development", true, recognitionEngine: reader);
        await using var scope = host.Services.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var database = await host.DatabaseAsync;
        var target = await CreateDestinationAsync(services, "MJ68WFB");
        await ImageIntakeTestData.ProcessCustodyAsync(host, ExternalWorkKinds.CreateCaseCustody);
        await ApplyAsync(database, Image("settle-photo", At));
        await EnableChatMediaAsync(database);
        var staging = new InMemoryStaging();
        await StageContentAsync(database, staging, "default", "settle-photo", MultiFormatFixture.Photograph(1), At);
        await LinkAsync(database, target, "settle-photo");
        await using var db = await database.CreateContextAsync();
        if (!staff)
        {
            await db.Set<WhatsAppMessageCaseLinkEntity>().ExecuteUpdateAsync(set => set
                .SetProperty(row => row.LinkedByActor, WhatsAppCaseAssociationPolicy.SystemActorId)
                .SetProperty(row => row.LinkReason, WhatsAppCaseAssociationPolicy.BurstOrAlbumSiblingReason));
        }
        var settle = new SettleWhatsAppMediaBursts(services.GetRequiredService<IWhatsAppBurstStore>(), staging,
            services.GetRequiredService<IGroupedIntakeSubmission>(), new FixedTimeProvider(At.AddMinutes(2)));
        Assert.Equal(1, (await settle.ExecuteAsync(5, default)).Images);
        var claim = await db.Set<WhatsAppBurstClaimEntity>().AsNoTracking().SingleAsync();
        Assert.Equal(staff ? target : (Guid?)null, claim.DeclaredCaseId);
        var staged = await db.IntakeSubmissionGroupMembers.Select(row => row.StagedReceiptId).SingleAsync();
        await IntakeWebDriver.DrainStagedAsync(services, staged);
        await IntakeWebDriver.ReconcileGroupedImageIntakeAsync(services);
        if (staff)
        {
            Assert.Equal(0, reader.Calls);
            Assert.True(await db.IntakeManualAssociations.AnyAsync(row => row.CaseId == target));
        }
        else
        {
            Assert.True(reader.Calls > 0);
            var image = await db.ImageIntakes.AsNoTracking().SingleAsync();
            Assert.Equal("AB12CDE", image.NormalizedVehicleRegistration);
            Assert.Null(image.MergedIntoCaseId);
        }
    }

    private sealed class CountingPlateReader : IVrmRecognitionEngine
    {
        public int Calls { get; private set; }

        public Task<VrmRecognitionResult> RecognizeAsync(ReadOnlyMemory<byte> imageBytes, CancellationToken cancellationToken)
        {
            Calls++;
            return new FakeVrmRecognitionEngine("AB12CDE").RecognizeAsync(imageBytes, cancellationToken);
        }
    }

    [Fact]
    public async Task MergingOneCarLinksNoOtherPictureAndAnOldNearbyLinkNeedsStaffToConfirm()
    {
        var clock = new SweepClock();
        using var host = new IntakeWebApplicationFactory("Development", true, clock, recognitionEngine: new TwoPlates());
        await using var scope = host.Services.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var database = await host.DatabaseAsync;
        var target = await CreateDestinationAsync(services, "MJ68WFB");
        await SettlePicturesAsync(database, services, separate: true);
        await LinkAsync(database, target, "shot-0");
        var store = services.GetRequiredService<ILinkedWhatsAppBurstStore>();
        var sweep = ActivatorUtilities.CreateInstance<ReconcileLinkedWhatsAppBursts>(services);
        var failures = new List<Exception>();
        Task<int> RunAsync() => sweep.ExecuteAsync(5, (_, error) => failures.Add(error), default);
        Assert.Equal(1, await RunAsync());
        await using var db = await database.CreateContextAsync();
        Assert.Equal(target, await db.ImageIntakes.Where(row => row.NormalizedVehicleRegistration == "SB12RHK")
            .Select(row => row.MergedIntoCaseId).SingleAsync());
        var second = await db.ImageIntakes.AsNoTracking().SingleAsync(row => row.NormalizedVehicleRegistration == "AB12CDE");
        var messageId = await db.Set<RetainedWhatsAppMessageEntity>().Where(row => row.ProviderMessageId == "shot-1")
            .Select(row => row.Id).SingleAsync();
        var links = db.Set<WhatsAppMessageCaseLinkEntity>().AsNoTracking().Where(row => row.MessageId == messageId);
        // The merge and the sweep link the first car's own picture and never the
        // other car's picture.
        Assert.Empty(await links.ToArrayAsync());
        Assert.Equal(0, await RunAsync());
        Assert.Empty(await links.ToArrayAsync());
        // A nearby link made before the merge only linked text is kept as it
        // stands (a system link, not eligible to declare) until staff confirm it.
        await LinkAsync(database, target, "shot-1");
        await db.Set<WhatsAppMessageCaseLinkEntity>().Where(row => row.MessageId == messageId).ExecuteUpdateAsync(set => set
            .SetProperty(row => row.LinkedByActor, WhatsAppCaseAssociationPolicy.SystemActorId)
            .SetProperty(row => row.LinkReason, WhatsAppCaseAssociationPolicy.ImageCorrespondenceReason)
            .SetProperty(row => row.PolicyKey, WhatsAppCaseAssociationPolicy.PolicyKey)
            .SetProperty(row => row.PolicyVersion, WhatsAppCaseAssociationPolicy.PolicyVersion));
        var nearby = await links.SingleAsync();
        Assert.Equal("image_correspondence", nearby.LinkReason);
        Assert.Equal(target, nearby.CaseId);
        Assert.Equal(0, await RunAsync());
        var stale = new LinkedWhatsAppBurst(messageId, second.SubmissionGroupId!.Value, target, second.Id, second.LifecycleVersion);
        await Assert.ThrowsAsync<IntakeAssociationConflictException>(() => store.LinkBurstAsync(stale, default));
        Assert.Null(await db.ImageIntakes.Where(row => row.Id == second.Id).Select(row => row.MergedIntoCaseId).SingleAsync());
        clock.AdvanceMinutes(15);
        Assert.Empty(await store.ListLinkedBurstsAsync(5, default));

        var staff = services.GetRequiredService<IWhatsAppCaseAssociationStore>();
        var choice = new WhatsAppManualCaseLink(LinkActor(), target, [messageId], null, "confirm-neighbour");
        var when = clock.GetUtcNow();
        var answer = await staff.LinkAsync(choice, when, default);
        Assert.Equal(0, answer.Linked);
        Assert.Equal(1, answer.AlreadyLinked);
        Assert.Equal(1, (await staff.LinkAsync(choice, when.AddMinutes(1), default)).AlreadyLinked);
        var confirmed = await links.SingleAsync();
        Assert.Equal(nearby.Id, confirmed.Id);
        Assert.Equal(LinkActor().SubjectId, confirmed.LinkedByActor);
        Assert.Equal("staff", confirmed.LinkReason);
        Assert.Equal(when, confirmed.LinkedAtUtc);
        Assert.Null(confirmed.PolicyKey);
        Assert.Null(confirmed.PolicyVersion);
        Assert.Equal(1, await database.ScalarAsync<int>(
            $"SELECT COUNT(*) FROM ActionHistory WHERE AggregateId = N'{target:D}' AND EventKind = N'whatsapp_message_linked' AND CorrelationId = N'confirm-neighbour'"));
        Assert.Equal(1, await RunAsync());
        Assert.Equal(0, await RunAsync());
        Assert.Empty(failures);
        Assert.Equal(target, await db.ImageIntakes.Where(row => row.Id == second.Id).Select(row => row.MergedIntoCaseId).SingleAsync());
    }

    [Fact]
    public async Task OneStaffChoiceAndAnOldSiblingLinkCannotMoveAMixedSetUntilStaffConfirmTheSecondMessage()
    {
        var clock = new SweepClock();
        using var host = new IntakeWebApplicationFactory("Development", true, clock, recognitionEngine: new TwoPlates());
        await using var scope = host.Services.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var database = await host.DatabaseAsync;
        var target = await CreateDestinationAsync(services, "SB12RHK");
        await SettlePicturesAsync(database, services);
        await using var db = await database.CreateContextAsync();
        var ids = await db.Set<RetainedWhatsAppMessageEntity>().OrderBy(row => row.TimestampUtc)
            .Select(row => row.Id).ToArrayAsync();
        var links = services.GetRequiredService<IWhatsAppCaseAssociationStore>();
        await links.LinkAsync(new(LinkActor(), target, [ids[0]], null, "first-car"), clock.GetUtcNow(), default);

        var association = new AssociateRetainedWhatsAppWithCase(links, new(), clock);
        Assert.Equal(0, (await association.ExecuteAsync(10, default)).Linked);
        var second = db.Set<WhatsAppMessageCaseLinkEntity>().AsNoTracking().Where(row => row.MessageId == ids[1]);
        Assert.False(await second.AnyAsync());

        // An existing v3 neighbour link still stands. Only the first
        // photograph has been chosen by staff so far.
        var oldId = Guid.NewGuid();
        db.Add(new WhatsAppMessageCaseLinkEntity
        {
            Id = oldId,
            MessageId = ids[1],
            CaseId = target,
            LinkedByActor = WhatsAppCaseAssociationPolicy.SystemActorId,
            LinkedAtUtc = clock.GetUtcNow(),
            LinkReason = "burst_or_album_sibling",
            PolicyKey = WhatsAppCaseAssociationPolicy.PolicyKey,
            PolicyVersion = 3,
            OperationKey = $"whatsapp-association:{ids[1]:N}"
        });
        await db.SaveChangesAsync();
        Assert.Equal(0, (await association.ExecuteAsync(10, default)).Linked);
        var sibling = await second.SingleAsync();
        Assert.Equal(oldId, sibling.Id);
        Assert.Equal(3, sibling.PolicyVersion);
        Assert.Equal(target, sibling.CaseId);
        Assert.Equal("burst_or_album_sibling", sibling.LinkReason);
        var sweep = ActivatorUtilities.CreateInstance<ReconcileLinkedWhatsAppBursts>(services);
        var failures = new List<Exception>();
        Task<int> RunAsync() => sweep.ExecuteAsync(5, (_, error) => failures.Add(error), default);
        Assert.Equal(0, await RunAsync());
        Assert.Equal(nameof(UnidentifiedState.Open), await db.UnidentifiedItems.Select(row => row.State).SingleAsync());
        Assert.Empty(await db.IntakeManualAssociations.ToListAsync());

        var confirm = new WhatsAppManualCaseLink(LinkActor(), target, [ids[1]], "confirmed", "second-car");
        Assert.Equal(1, (await links.LinkAsync(confirm, clock.GetUtcNow(), default)).AlreadyLinked);
        var confirmed = await second.SingleAsync();
        Assert.Equal(sibling.Id, confirmed.Id);
        Assert.Equal(LinkActor().SubjectId, confirmed.LinkedByActor);
        Assert.Equal("confirmed", confirmed.LinkReason);
        Assert.Equal(1, await RunAsync());
        Assert.Empty(failures);
        Assert.Equal(target.ToString("N"), await db.UnidentifiedItems.Select(row => row.ResolutionTargetId).SingleAsync());
        Assert.Equal(2, await db.IntakeManualAssociations.CountAsync(row => row.CaseId == target));
    }

    [Theory]
    [InlineData("image_on_case")]
    [InlineData("burst_or_album_sibling")]
    [InlineData("burst_or_album_sibling,vehicle_registration")]
    [InlineData("quoted_reply")]
    public async Task ASystemLinkNeverDeclaresTheDestinationOfASetWithNoTypedRegistration(string reason)
    {
        using var host = new IntakeWebApplicationFactory("Development", true, recognitionEngine: new FakeVrmRecognitionEngine());
        await using var scope = host.Services.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var database = await host.DatabaseAsync;
        var target = await CreateDestinationAsync(services, "MJ68WFB");
        await SettlePicturesAsync(database, services);
        await LinkAsync(database, target, "shot-0");
        await LinkAsync(database, target, "shot-1");
        var store = services.GetRequiredService<ILinkedWhatsAppBurstStore>();
        var candidate = Assert.Single(await store.ListLinkedBurstsAsync(5, default));
        await using var db = await database.CreateContextAsync();
        await db.Set<WhatsAppMessageCaseLinkEntity>().Where(row => row.OperationKey == "key-shot-1")
            .ExecuteUpdateAsync(set => set.SetProperty(row => row.LinkedByActor, WhatsAppCaseAssociationPolicy.SystemActorId)
                .SetProperty(row => row.LinkReason, reason));
        Assert.Empty(await store.ListLinkedBurstsAsync(5, default));
        await Assert.ThrowsAsync<IntakeAssociationConflictException>(() => store.LinkBurstAsync(candidate, default));
        Assert.Empty(await db.IntakeManualAssociations.ToListAsync());
    }

    private sealed class TwoPlates : IVrmRecognitionEngine
    {
        public Task<VrmRecognitionResult> RecognizeAsync(ReadOnlyMemory<byte> imageBytes, CancellationToken cancellationToken) =>
            new FakeVrmRecognitionEngine(imageBytes.Span.SequenceEqual(MultiFormatFixture.Photograph(1)) ? "SB12RHK" : "AB12CDE")
                .RecognizeAsync(imageBytes, cancellationToken);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    public async Task AnUnreadableSiblingMustBeLinkedButDoesNotBlockTheRecordsPictures(bool identified, bool separateDecision)
    {
        using var host = new IntakeWebApplicationFactory("Development", true,
            recognitionEngine: new FakeVrmRecognitionEngine(identified ? "SB12RHK" : null));
        using var configured = host.WithWebHostBuilder(builder =>
            builder.ConfigureServices(collection => collection.AddSingleton<IIntakeSourceReader, SecondPictureUnreadable>()));
        await using var scope = configured.Services.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var database = await host.DatabaseAsync;
        var target = await CreateDestinationAsync(services, "MJ68WFB");
        await ImageIntakeTestData.ProcessCustodyAsync(host, ExternalWorkKinds.CreateCaseCustody);
        await SettlePicturesAsync(database, services);
        await using var db = await database.CreateContextAsync();
        var unreadable = await db.IntakeReceipts.Where(row => row.Decision == "technical_failure")
            .Select(row => row.Id).SingleAsync();
        if (identified)
        {
            var image = await db.ImageIntakes.AsNoTracking().SingleAsync();
            Assert.NotEqual(unreadable, image.OriginReceiptId);
            await ImageIntakeTestData.ProcessImageCaseCustodyAsync(host);
        }
        var store = services.GetRequiredService<ILinkedWhatsAppBurstStore>();
        await LinkAsync(database, target, "shot-0");
        Assert.Empty(await store.ListLinkedBurstsAsync(5, default));
        await LinkAsync(database, target, "shot-1");
        var choice = Assert.Single(await store.ListLinkedBurstsAsync(5, default));
        var chat = await services.GetRequiredService<IWhatsAppReads>().ListForCaseAsync(target, new(null, null, 50), default);
        var unreadableRow = Assert.Single(chat, message => message.ProviderMessageId == "shot-1");
        var item = await db.UnidentifiedItems.SingleAsync(row => row.OriginId == (identified ? unreadable : choice.GroupId));
        Assert.Equal(item.Id, unreadableRow.IntakeRecord?.Id);
        if (separateDecision)
        {
            // Exercise a stored association of the separate receipt. The
            // ordinary link page does not offer a file in technical failure.
            db.IntakeManualAssociations.Add(new IntakeManualAssociationEntity
            {
                IntakeReceiptId = unreadable, CaseId = target, Version = 1, IsActive = true,
                LinkedAtUtc = At, ActorKind = nameof(ActorKind.Staff), ActorSubjectId = "staff-1",
                ActorRolesJson = "[]", LastOperationKey = "separate-choice"
            });
            await db.SaveChangesAsync();
            Assert.Equal(choice, Assert.Single(await store.ListLinkedBurstsAsync(5, default)));
        }
        await store.LinkBurstAsync(choice, default);
        Assert.Empty(await store.ListLinkedBurstsAsync(5, default));
        if (identified)
        {
            var image = await db.ImageIntakes.AsNoTracking().SingleAsync();
            var associations = await db.IntakeManualAssociations.AsNoTracking().ToListAsync();
            if (separateDecision)
            {
                var earlier = Assert.Single(associations, row => row.IntakeReceiptId == unreadable);
                Assert.Equal("separate-choice", earlier.LastOperationKey);
                Assert.True(earlier.IsActive);
                Assert.Equal(1, earlier.Version);
                associations.Remove(earlier);
            }
            Assert.Equal(image.OriginReceiptId, Assert.Single(associations).IntakeReceiptId);
            Assert.Equal(target, image.MergedIntoCaseId);
            await ImageIntakeTestData.ProcessCustodyAsync(host, ExternalWorkKinds.MergeImageCaseCustody);
        }
        else
        {
            Assert.Equal(target.ToString("N"), await db.UnidentifiedItems.Where(row => row.OriginId == choice.GroupId)
                .Select(row => row.ResolutionTargetId).SingleAsync());
            Assert.True(await db.IntakeManualAssociations.AnyAsync(row => row.IntakeReceiptId == unreadable && row.CaseId == target));
            var replay = await ActivatorUtilities.CreateInstance<ReplayCaseFilings>(services).ExecuteAsync(50, default);
            Assert.Equal(0, replay.Failures);
        }
        Assert.Equal(identified ? 1 : 2, await db.Set<DocumentOccurrenceEntity>().CountAsync(row =>
            row.CaseId == target && row.SemanticRole == DocumentSemanticRole.Image));
    }

    private sealed class SecondPictureUnreadable(TimeProvider timeProvider) : IIntakeSourceReader
    {
        private readonly MimeKitPdfPigOpenXmlIntakeSourceReader reader = new(timeProvider);

        public Task<IntakeSourceReadResult> ReadAsync(IntakeSource source, CancellationToken cancellationToken) =>
            source.Content.Span.SequenceEqual(MultiFormatFixture.Photograph(2))
                ? Task.FromResult(new IntakeSourceReadResult(IntakeSourceReadStatus.TechnicalFailure, [], [], [], false,
                    "source_reader_failure", "Test reader failure."))
                : reader.ReadAsync(source, cancellationToken);
    }

    [Fact]
    public async Task TheRemainingMessageCanDeclareATriageAfterTheFirstIsRevoked()
    {
        using var host = new IntakeWebApplicationFactory("Development", true, recognitionEngine: new FakeVrmRecognitionEngine());
        await using var scope = host.Services.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var database = await host.DatabaseAsync;
        var triage = await services.GetRequiredService<ICreateManualCase>().ExecuteAsync(
            new(LinkActor(), "triage", "QDOS", CaseType.Triage, new(VehicleRegistration: "MJ68WFB")), default);
        await ImageIntakeTestData.ProcessCustodyAsync(host, ExternalWorkKinds.CreateCaseCustody);
        await SettlePicturesAsync(database, services);
        await LinkAsync(database, triage.CaseId, "shot-1");
        await using var db = await database.CreateContextAsync();
        await db.Set<RetainedWhatsAppMessageEntity>().Where(row => row.ProviderMessageId == "shot-0")
            .ExecuteUpdateAsync(set => set.SetProperty(row => row.RevokedAtUtc, At.AddMinutes(10)));
        var store = services.GetRequiredService<ILinkedWhatsAppBurstStore>();
        var candidate = Assert.Single(await store.ListLinkedBurstsAsync(1, default));
        await store.LinkBurstAsync(candidate, default);
        var resolved = await db.UnidentifiedItems.SingleAsync();
        Assert.Equal(nameof(UnidentifiedResolutionTargetKind.Triage), resolved.ResolutionTargetKind);
        Assert.Equal(triage.CaseId.ToString("N"), resolved.ResolutionTargetId);
        var replay = await ActivatorUtilities.CreateInstance<ReplayCaseFilings>(services).ExecuteAsync(50, default);
        Assert.Equal(0, replay.Failures);
        Assert.Equal(2, await db.Set<DocumentOccurrenceEntity>().CountAsync(row =>
            row.CaseId == triage.CaseId && row.SemanticRole == DocumentSemanticRole.Image));
    }

    private static ActionActor LinkActor() =>
        ActionActor.Staff(DevelopmentOfflineIdentity.AdministratorId, [StaffRole.Administrator]);

    private static async Task<Guid> CreateDestinationAsync(IServiceProvider services, string registration) =>
        (await services.GetRequiredService<ICreateManualCase>().ExecuteAsync(new(LinkActor(), $"case-{registration}",
            "QDOS", CaseType.Inspection, new(ClaimantName: "Test", ClaimNumber: $"WA-{registration}",
                VehicleRegistration: registration)), default)).CaseId;

    private static async Task<Guid[]> SubmitPicturesAsync(
        LocalDbTestDatabase database, IServiceProvider services, bool separate)
    {
        var later = At.AddSeconds(separate ? 480 : 10);
        await ApplyAsync(database, Image("shot-0", At), Image("shot-1", later));
        await EnableChatMediaAsync(database);
        var staging = new InMemoryStaging();
        await StageContentAsync(database, staging, "default", "shot-0", MultiFormatFixture.Photograph(1), At);
        await StageContentAsync(database, staging, "default", "shot-1", MultiFormatFixture.Photograph(2), later);
        var bursts = services.GetRequiredService<IWhatsAppBurstStore>();
        var settle = new SettleWhatsAppMediaBursts(bursts, staging, services.GetRequiredService<IGroupedIntakeSubmission>(),
            new FixedTimeProvider(At.AddMinutes(10)));
        Assert.Equal(2, (await settle.ExecuteAsync(5, default)).Images);
        await using var db = await database.CreateContextAsync();
        var staged = await db.IntakeSubmissionGroupMembers.OrderBy(row => row.Ordinal)
            .Select(row => row.StagedReceiptId).ToArrayAsync();
        Assert.Equal(2, staged.Length);
        return staged;
    }

    private static async Task SettlePicturesAsync(
        LocalDbTestDatabase database, IServiceProvider services, bool separate = false)
    {
        var staged = await SubmitPicturesAsync(database, services, separate);
        var bursts = services.GetRequiredService<IWhatsAppBurstStore>();
        foreach (var id in staged)
        {
            await IntakeWebDriver.DrainStagedAsync(services, id);
        }
        await IntakeWebDriver.ReconcileGroupedImageIntakeAsync(services);
        Assert.Equal(2, await bursts.LinkReceiptsAsync(10, default));
    }
}
