using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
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
        using var host = new IntakeWebApplicationFactory("Development", true, commandInterceptor: statements,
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
        statements.Reset();
        var thread = await reads.ListThreadAsync(chatId, new(null, null, 50), default);
        Assert.Equal(2, thread.Count);
        Assert.All(thread, row => Assert.Equal(holder, row.Message.IntakeRecord?.Id));
        Assert.True(statements.Count <= 4, statements.Describe());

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
        using var host = new IntakeWebApplicationFactory("Development", true, recognitionEngine: new FakeVrmRecognitionEngine());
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
    [InlineData(1)]
    [InlineData(2)]
    public async Task AnArchivedDestinationLeavesItsGroupUntouchedAndYieldsToTheNextGroup(int limit)
    {
        using var host = new IntakeWebApplicationFactory("Development", true, recognitionEngine: new FakeVrmRecognitionEngine());
        await using var scope = host.Services.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var database = await host.DatabaseAsync;
        var first = await CreateDestinationAsync(services, "MJ68WFB");
        var second = await CreateDestinationAsync(services, "AB12CDE");
        await SettlePicturesAsync(database, services, separate: true);
        await LinkAsync(database, first, "shot-0");
        await LinkAsync(database, second, "shot-1");
        await using var db = await database.CreateContextAsync();
        await db.CaseWorkflows.Where(row => row.CaseId == first)
            .ExecuteUpdateAsync(set => set.SetProperty(row => row.ArchivedAtUtc, At)
                .SetProperty(row => row.ArchivedByKind, nameof(ActorKind.Staff))
                .SetProperty(row => row.ArchivedBySubjectId, "staff-1")
                .SetProperty(row => row.ArchivedByRolesJson, "[]").SetProperty(row => row.ArchiveReason, "test"));

        var sweep = ActivatorUtilities.CreateInstance<ReconcileLinkedWhatsAppBursts>(services);
        var refused = new List<Guid>();
        Assert.Equal(limit - 1, await sweep.ExecuteAsync(limit, (group, _) => refused.Add(group), default));
        var untouched = Assert.Single(refused);
        if (limit == 1)
        {
            Assert.Equal(1, await sweep.ExecuteAsync(1, (group, _) => refused.Add(group), default));
        }
        Assert.Single(refused);
        Assert.Equal(untouched, await db.UnidentifiedItems.Where(row => row.State == nameof(UnidentifiedState.Open))
            .Select(row => row.OriginId).SingleAsync());
        Assert.Equal(second, await db.IntakeManualAssociations.Select(row => row.CaseId).SingleAsync());
    }

    private static ActionActor LinkActor() =>
        ActionActor.Staff(DevelopmentOfflineIdentity.AdministratorId, [StaffRole.Administrator]);

    private static async Task<Guid> CreateDestinationAsync(IServiceProvider services, string registration) =>
        (await services.GetRequiredService<ICreateManualCase>().ExecuteAsync(new(LinkActor(), $"case-{registration}",
            "QDOS", CaseType.Inspection, new(ClaimantName: "Test", ClaimNumber: $"WA-{registration}",
                VehicleRegistration: registration)), default)).CaseId;

    private static async Task SettlePicturesAsync(
        LocalDbTestDatabase database, IServiceProvider services, bool separate = false)
    {
        var later = At.AddSeconds(separate ? 180 : 10);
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
        foreach (var id in staged)
        {
            await IntakeWebDriver.DrainStagedAsync(services, id);
        }
        await IntakeWebDriver.ReconcileGroupedImageIntakeAsync(services);
        Assert.Equal(2, await bursts.LinkReceiptsAsync(10, default));
    }
}
