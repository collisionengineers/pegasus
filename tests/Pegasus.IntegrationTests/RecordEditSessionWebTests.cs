using System.Globalization;
using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Pegasus.Core.Identity;
using Pegasus.Core.ImageIntake;
using Pegasus.Core.Intake;
using Pegasus.Core.Intake.Unidentified;
using Pegasus.Core.Triage;
using Pegasus.Core.Workflow;
using Pegasus.Infrastructure.Persistence;
using Pegasus.Web.Authentication;
using Pegasus.Web.Presentation;

namespace Pegasus.IntegrationTests;

/// <summary>
/// The one edit model on a Triage Case and an Unidentified item (operator, 24 December 2026:
/// "everything thats a case needs the same read only -> press edit / lease model that we use for
/// the main cases"): the page opens read only, Edit holds the record, a second member of staff sees
/// who is editing and asks for it, and nothing changes without the held scope. Vehicle images is
/// covered over the same scope in <see cref="ImageIntakeWebTests"/>.
/// </summary>
[Trait("Category", "SqlServer")]
public sealed class RecordEditSessionWebTests
{
    private const string ColleagueName = "bulk-000";

    private static readonly ActionActor Viewer =
        ActionActor.Staff(DevelopmentOfflineIdentity.AdministratorId, [StaffRole.Administrator]);

    [Theory]
    [InlineData(EditScopeKind.Triage)]
    [InlineData(EditScopeKind.Unidentified)]
    public async Task TheRecordOpensReadOnlyAndEditOffersItsChanges(EditScopeKind kind)
    {
        using var factory = new IntakeWebApplicationFactory();
        using var client = IntakeWebDriver.CreateClient(factory);
        var address = RecordEditTestDriver.Address(kind, await SeedAsync(factory, kind));

        var opened = await IntakeWebDriver.GetHtmlAsync(client, address);
        Assert.Contains("data-record-edit-form", opened, StringComparison.Ordinal);
        Assert.Null(RecordEditTestDriver.EditToken(opened));
        Assert.DoesNotContain(ChangeControl(kind), opened, StringComparison.Ordinal);
        Assert.Null(await RecordEditTestDriver.HolderAsync(factory, kind, RecordId(address)));

        var edit = await RecordEditTestDriver.PressEditAsync(client, address);
        Assert.Contains(ChangeControl(kind), edit.Html, StringComparison.Ordinal);
        Assert.Contains("case-edit-badge", edit.Html, StringComparison.Ordinal);
        Assert.DoesNotContain("data-record-edit-form", edit.Html, StringComparison.Ordinal);
        Assert.Equal(
            Viewer.SubjectId, await RecordEditTestDriver.HolderAsync(factory, kind, RecordId(address)));

        // Opened again, the record is still being edited: the same scope, resumed.
        Assert.Equal(edit.Token, RecordEditTestDriver.EditToken(await IntakeWebDriver.GetHtmlAsync(client, address)));
    }

    [Theory]
    [InlineData(EditScopeKind.Triage)]
    [InlineData(EditScopeKind.Unidentified)]
    public async Task AChangeIsRefusedWithoutTheScopeAndSavedUnderIt(EditScopeKind kind)
    {
        using var factory = new IntakeWebApplicationFactory();
        using var client = IntakeWebDriver.CreateClient(factory);
        var id = await SeedAsync(factory, kind);

        Assert.Contains(
            RecordEditSession.Expired, await ChangeAsync(factory, client, kind, id, token: null), StringComparison.Ordinal);
        Assert.Contains(
            RecordEditSession.Expired, await ChangeAsync(factory, client, kind, id, MadeUpToken), StringComparison.Ordinal);
        Assert.Equal(0, await VersionAsync(factory, kind, id));

        var edit = await RecordEditTestDriver.PressEditAsync(client, RecordEditTestDriver.Address(kind, id));
        var saved = await ChangeAsync(factory, client, kind, id, edit.Token);
        Assert.Equal(1, await VersionAsync(factory, kind, id));
        // A save leaves the edit open; closing the item ends it, as closing a Case ends its lease.
        Assert.Equal(
            kind == EditScopeKind.Triage ? edit.Token : null, RecordEditTestDriver.EditToken(saved));
        Assert.Equal(
            kind == EditScopeKind.Triage ? Viewer.SubjectId : null,
            await RecordEditTestDriver.HolderAsync(factory, kind, id));
    }

    [Theory]
    [InlineData(EditScopeKind.Triage)]
    [InlineData(EditScopeKind.Unidentified)]
    public async Task ASecondPersonSeesWhoIsEditingAndCannotChangeTheRecord(EditScopeKind kind)
    {
        using var factory = new IntakeWebApplicationFactory();
        using var client = IntakeWebDriver.CreateClient(factory);
        var id = await SeedAsync(factory, kind);
        var address = RecordEditTestDriver.Address(kind, id);
        var colleague = await ColleagueAsync(factory);
        var held = await RecordEditTestDriver.ClaimAsAsync(factory, kind, id, colleague);
        var sentence = $"{ColleagueName} is editing this {RecordEditSession.RecordName(kind)}.";

        var opened = await IntakeWebDriver.GetHtmlAsync(client, address);
        Assert.Matches($"data-edit-authority>.*?{ColleagueName} is editing\\s", Regex.Replace(opened, "\\s+", " "));
        Assert.Contains("data-record-ask-to-edit", opened, StringComparison.Ordinal);
        Assert.DoesNotContain("data-record-edit-form", opened, StringComparison.Ordinal);
        Assert.DoesNotContain("name=\"takeOver\"", opened, StringComparison.Ordinal);
        Assert.DoesNotContain(ChangeControl(kind), opened, StringComparison.Ordinal);

        Assert.Contains(sentence, await ChangeAsync(factory, client, kind, id, MadeUpToken), StringComparison.Ordinal);
        // A page drawn before the colleague began offers Edit; pressed, it names them and claims nothing.
        foreach (var takeOver in new[] { "false", "true" })
        {
            using var pressed = await RecordEditTestDriver.PostAsync(client, address, Handler(kind, "Edit"), new()
            {
                ["expectedVersion"] = "0",
                ["takeOver"] = takeOver
            });
            Assert.Equal(HttpStatusCode.OK, pressed.StatusCode);
            var refused = await pressed.Content.ReadAsStringAsync();
            Assert.Contains(sentence, refused, StringComparison.Ordinal);
            Assert.Null(RecordEditTestDriver.EditToken(refused));
        }

        Assert.Equal(0, await VersionAsync(factory, kind, id));
        Assert.Equal(held.Holder, await RecordEditTestDriver.HolderAsync(factory, kind, id));
    }

    [Theory]
    [InlineData(EditScopeKind.Triage)]
    [InlineData(EditScopeKind.Unidentified)]
    public async Task AnUnansweredRequestOffersTakeOverAnywayOnlyAfterTheAnswerWindow(EditScopeKind kind)
    {
        var clock = Clock();
        using var factory = new IntakeWebApplicationFactory(clock);
        using var client = IntakeWebDriver.CreateClient(factory);
        var id = await SeedAsync(factory, kind);
        var address = RecordEditTestDriver.Address(kind, id);
        await RecordEditTestDriver.ClaimAsAsync(factory, kind, id, await ColleagueAsync(factory));

        using (var asked = await RecordEditTestDriver.PostAsync(client, address, Handler(kind, "RequestEdit"), new()
        {
            ["expectedVersion"] = "0",
            ["operationKey"] = Guid.NewGuid().ToString("N")
        }, script: true))
        {
            Assert.Equal("pending", (await JsonAsync(asked)).GetProperty("state").GetString());
        }

        var waiting = await IntakeWebDriver.GetHtmlAsync(client, address);
        Assert.Contains("data-edit-request-waiting", waiting, StringComparison.Ordinal);
        Assert.Contains("data-record-edit-watch", waiting, StringComparison.Ordinal);
        Assert.Contains("data-record-edit-withdraw", waiting, StringComparison.Ordinal);
        Assert.DoesNotContain("data-record-ask-to-edit", waiting, StringComparison.Ordinal);
        Assert.DoesNotContain("name=\"takeOver\"", waiting, StringComparison.Ordinal);
        using (var watched = await RecordEditTestDriver.PostAsync(
            client, address, Handler(kind, "WatchEditRequest"), [], script: true))
        {
            var view = await JsonAsync(watched);
            Assert.Equal(ColleagueName, view.GetProperty("holder").GetProperty("name").GetString());
            Assert.True(view.GetProperty("request").GetProperty("isViewer").GetBoolean());
        }

        clock.Advance(CaseEditAuthority.RequestAnswerWindow + TimeSpan.FromSeconds(1));
        var unanswered = await IntakeWebDriver.GetHtmlAsync(client, address);
        Assert.Contains(CaseWorkspaceLabels.Frame.TakeOverAnyway, unanswered, StringComparison.Ordinal);
        Assert.Contains("name=\"takeOver\" value=\"true\"", unanswered, StringComparison.Ordinal);

        var edit = await RecordEditTestDriver.PressEditAsync(client, address);
        Assert.Contains(ChangeControl(kind), edit.Html, StringComparison.Ordinal);
        Assert.Equal(Viewer.SubjectId, await RecordEditTestDriver.HolderAsync(factory, kind, id));
    }

    [Theory]
    [InlineData(EditScopeKind.Triage)]
    [InlineData(EditScopeKind.Unidentified)]
    public async Task TheHolderDeniesThenAcceptsARequestToEdit(EditScopeKind kind)
    {
        using var factory = new IntakeWebApplicationFactory();
        using var client = IntakeWebDriver.CreateClient(factory);
        var id = await SeedAsync(factory, kind);
        var address = RecordEditTestDriver.Address(kind, id);
        var colleague = await ColleagueAsync(factory);
        var edit = await RecordEditTestDriver.PressEditAsync(client, address);

        await AnswerAsync("decline");
        Assert.Equal(edit.Token, RecordEditTestDriver.EditToken(await IntakeWebDriver.GetHtmlAsync(client, address)));

        await AnswerAsync("accept");
        Assert.Equal(colleague.SubjectId, await RecordEditTestDriver.HolderAsync(factory, kind, id));
        var after = await IntakeWebDriver.GetHtmlAsync(client, address);
        Assert.Null(RecordEditTestDriver.EditToken(after));
        Assert.Contains("data-record-ask-to-edit", after, StringComparison.Ordinal);
        Assert.Contains(
            $"{ColleagueName} is editing this {RecordEditSession.RecordName(kind)}.",
            await ChangeAsync(factory, client, kind, id, edit.Token),
            StringComparison.Ordinal);
        Assert.Equal(0, await VersionAsync(factory, kind, id));

        async Task AnswerAsync(string answer)
        {
            Guid requestId;
            await using (var scope = factory.Services.CreateAsyncScope())
            {
                var raised = await scope.ServiceProvider.GetRequiredService<IEditScopeRequests>().RaiseRequestAsync(
                    new(kind, id, 0, colleague, $"ask-{answer}"), CancellationToken.None);
                requestId = Assert.IsType<CaseEditRequestSnapshot>(raised.Request).Id;
            }

            var asked = await IntakeWebDriver.GetHtmlAsync(client, address);
            Assert.Contains(
                CaseWorkspaceLabels.Frame.AsksToEditRecord(ColleagueName, RecordEditSession.RecordName(kind)),
                asked,
                StringComparison.Ordinal);
            using var answered = await RecordEditTestDriver.PostAsync(
                client, address, Handler(kind, "AnswerEditRequest"), new()
                {
                    ["requestId"] = requestId.ToString("D"),
                    ["answer"] = answer,
                    ["editLeaseToken"] = edit.Token
                }, script: true);
            Assert.Equal(HttpStatusCode.NoContent, answered.StatusCode);
        }
    }

    [Theory]
    [InlineData(EditScopeKind.Triage)]
    [InlineData(EditScopeKind.Unidentified)]
    public async Task ALapsedEditResumesUntilSomebodyElseTakesTheRecord(EditScopeKind kind)
    {
        var clock = Clock();
        using var factory = new IntakeWebApplicationFactory(clock);
        using var client = IntakeWebDriver.CreateClient(factory);
        var id = await SeedAsync(factory, kind);
        var address = RecordEditTestDriver.Address(kind, id);
        var edit = await RecordEditTestDriver.PressEditAsync(client, address);

        clock.Advance(EditScopeAuthority.Duration + TimeSpan.FromSeconds(1));
        var lapsed = await IntakeWebDriver.GetHtmlAsync(client, address);
        Assert.Null(RecordEditTestDriver.EditToken(lapsed));
        Assert.Contains("data-record-edit-form", lapsed, StringComparison.Ordinal);

        // Nobody has taken it: the page that slept through its heartbeats picks the edit up again.
        Assert.Equal(HttpStatusCode.OK, await HeartbeatAsync());
        Assert.Equal(edit.Token, RecordEditTestDriver.EditToken(await IntakeWebDriver.GetHtmlAsync(client, address)));

        clock.Advance(EditScopeAuthority.Duration + TimeSpan.FromSeconds(1));
        await RecordEditTestDriver.ClaimAsAsync(factory, kind, id, await ColleagueAsync(factory));
        Assert.Equal(HttpStatusCode.Conflict, await HeartbeatAsync());
        Assert.Contains(
            $"{ColleagueName} is editing this {RecordEditSession.RecordName(kind)}.",
            await ChangeAsync(factory, client, kind, id, edit.Token),
            StringComparison.Ordinal);
        Assert.Equal(0, await VersionAsync(factory, kind, id));

        async Task<HttpStatusCode> HeartbeatAsync()
        {
            using var beat = await RecordEditTestDriver.PostAsync(
                client, address, Handler(kind, "HeartbeatEdit"), new() { ["editLeaseToken"] = edit.Token }, script: true);
            return beat.StatusCode;
        }
    }

    [Theory]
    [InlineData(EditScopeKind.Triage, "CancelEdit", HttpStatusCode.Redirect)]
    [InlineData(EditScopeKind.Triage, "ReleaseScopeBeacon", HttpStatusCode.NoContent)]
    [InlineData(EditScopeKind.Unidentified, "CancelEdit", HttpStatusCode.Redirect)]
    [InlineData(EditScopeKind.Unidentified, "ReleaseScopeBeacon", HttpStatusCode.NoContent)]
    public async Task CancelAndTheLeavingBeaconGiveTheRecordBack(
        EditScopeKind kind, string handler, HttpStatusCode answer)
    {
        using var factory = new IntakeWebApplicationFactory();
        using var client = IntakeWebDriver.CreateClient(factory);
        var id = await SeedAsync(factory, kind);
        var address = RecordEditTestDriver.Address(kind, id);
        var edit = await RecordEditTestDriver.PressEditAsync(client, address);

        using var left = await RecordEditTestDriver.PostAsync(
            client, address, Handler(kind, handler), new() { ["editLeaseToken"] = edit.Token });

        Assert.Equal(answer, left.StatusCode);
        Assert.Null(await RecordEditTestDriver.HolderAsync(factory, kind, id));
        Assert.Null(RecordEditTestDriver.EditToken(await IntakeWebDriver.GetHtmlAsync(client, address)));
        Assert.Equal(0, await VersionAsync(factory, kind, id));
    }

    /// <summary>
    /// A closed record offers no Edit. Its Reopen holds the record for that one command, as a
    /// closed Case's does, so it is refused while a colleague holds it and leaves nothing held.
    /// </summary>
    [Theory]
    [InlineData(EditScopeKind.Triage)]
    [InlineData(EditScopeKind.Unidentified)]
    public async Task AClosedRecordOffersNoEditAndReopensUnderAScopeOfItsOwn(EditScopeKind kind)
    {
        using var factory = new IntakeWebApplicationFactory();
        using var client = IntakeWebDriver.CreateClient(factory);
        var id = await SeedAsync(factory, kind);
        var address = RecordEditTestDriver.Address(kind, id);
        var edit = await RecordEditTestDriver.PressEditAsync(client, address);
        await PostChangeAsync(client, kind, id, 0, edit.Token, closes: true);
        Assert.Equal(1, await VersionAsync(factory, kind, id));
        var closed = await IntakeWebDriver.GetHtmlAsync(client, address);
        Assert.DoesNotContain("data-record-edit-form", closed, StringComparison.Ordinal);
        Assert.Null(RecordEditTestDriver.EditToken(closed));

        var colleague = await ColleagueAsync(factory);
        var held = await RecordEditTestDriver.ClaimAsAsync(factory, kind, id, colleague, expectedVersion: 1);
        Assert.Contains(
            $"{ColleagueName} is editing this {RecordEditSession.RecordName(kind)}.",
            await ReopenAsync(),
            StringComparison.Ordinal);
        Assert.Equal(1, await VersionAsync(factory, kind, id));

        await using (var scope = factory.Services.CreateAsyncScope())
        {
            // A closed record's scope is never kept alive; it lapses unless it is released.
            var scopes = scope.ServiceProvider.GetRequiredService<IEditScopeLeases>();
            await Assert.ThrowsAsync<EditScopeExpiredException>(() =>
                scopes.HeartbeatAsync(new(kind, id, colleague, held.Token), CancellationToken.None));
            await scopes.ReleaseAsync(
                new(kind, id, colleague, "colleague-release", held.Token), CancellationToken.None);
        }
        var reopened = await ReopenAsync();
        Assert.Equal(2, await VersionAsync(factory, kind, id));
        Assert.Contains("data-record-edit-form", reopened, StringComparison.Ordinal);
        Assert.Null(await RecordEditTestDriver.HolderAsync(factory, kind, id));

        async Task<string> ReopenAsync()
        {
            var fields = new Dictionary<string, string>
            {
                ["expectedVersion"] = "1",
                ["operationKey"] = Guid.NewGuid().ToString("N"),
                ["reason"] = "Closed by mistake."
            };
            if (kind == EditScopeKind.Triage)
            {
                fields["actionName"] = "reopen";
            }
            using var response = await RecordEditTestDriver.PostAsync(
                client, address, kind == EditScopeKind.Triage ? "TriageAction" : "Reopen", fields);
            return await PageAsync(client, address, response);
        }
    }

    /// <summary>
    /// Linking an item's material from another page claims nothing on the item, and is refused while
    /// a colleague edits it.
    /// </summary>
    [Fact]
    public async Task ALinkFromAnotherPageIsRefusedWhileAColleagueEditsTheItem()
    {
        using var factory = new IntakeWebApplicationFactory();
        using var client = IntakeWebDriver.CreateClient(factory);
        var caseId = await ImageIntakeTestData.SeedInstructionCaseAsync(factory, client, "AB12 CDE", "EDIT-MODEL-01");
        var (receiptId, itemId, _) = await UnidentifiedRecordWebTests.SeedOpenItemAsync(
            factory, UnidentifiedReasonCode.UnreadableOrCorruptContent);
        var colleague = await ColleagueAsync(factory);
        await RecordEditTestDriver.ClaimAsAsync(factory, EditScopeKind.Unidentified, itemId, colleague);

        await using var scope = factory.Services.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var receipt = await services.GetRequiredService<IIntakeReceiptQueries>().GetAsync(receiptId, CancellationToken.None);
        var lease = await ImageIntakePersistenceTests.ClaimLeaseAsync(services, caseId, Viewer, "link-held-item");

        var refused = await Assert.ThrowsAsync<EditScopeConflictException>(() =>
            services.GetRequiredService<ILinkIntake>().ExecuteAsync(
                new(receiptId, caseId, receipt!.Version, lease.Version, lease.Token, Viewer, "link-while-held", "Belongs to this Case."),
                CancellationToken.None));
        Assert.Equal((EditScopeKind.Unidentified, itemId), (refused.ScopeKind, refused.RecordId));
        Assert.Equal(0, await VersionAsync(factory, EditScopeKind.Unidentified, itemId));

        // The one editing the item is not refused by their own edit.
        await services.GetRequiredService<IEditScopeLeases>()
            .RequireMaterialFreeAsync([receiptId], colleague, CancellationToken.None);
    }

    /// <summary>
    /// Edit pressed on a record while a link of its material is being saved waits for the link, and
    /// is refused as changed once the link stands: the link goes on to close the record, and never
    /// under an edit that began meanwhile.
    /// </summary>
    [Theory]
    [InlineData(EditScopeKind.Unidentified)]
    [InlineData(EditScopeKind.ImageIntake)]
    public async Task AnEditPressedWhileALinkIsSavedIsRefusedOnceTheLinkStands(EditScopeKind kind)
    {
        using var factory = LinkFactory();
        using var client = IntakeWebDriver.CreateClient(factory);
        var (recordId, link) = await SeedLinkAsync(factory, client, kind);
        var colleague = await ColleagueAsync(factory);
        await using var scope = factory.Services.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var clock = services.GetRequiredService<TimeProvider>();
        var paused = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var letGo = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var links = new EfIntakeMutationStore(
            new GroupedImageIntakeConcurrencyTests.PauseBeforeSavingFactory(
                services.GetRequiredService<IDbContextFactory<PegasusDbContext>>(),
                context => context.ChangeTracker.Entries<IntakeManualAssociationEntity>()
                    .Any(entry => entry.State == EntityState.Added),
                paused,
                letGo),
            clock);

        var linking = Task.Run(() => links.LinkAsync(link, clock.GetUtcNow(), CancellationToken.None));
        if (await Task.WhenAny(paused.Task, linking) == linking)
        {
            // A link that ended before its save reports its own failure.
            await linking;
        }
        var editing = RecordEditTestDriver.ClaimAsAsync(factory, kind, recordId, colleague);
        try
        {
            await WaitUntilBlockedAsync(factory, editing);
        }
        finally
        {
            letGo.TrySetResult();
        }

        await linking;
        var refused = await Assert.ThrowsAsync<EditScopeVersionConflictException>(() => editing);
        Assert.Equal((kind, recordId), (refused.ScopeKind, refused.RecordId));
        Assert.Null(await RecordEditTestDriver.HolderAsync(factory, kind, recordId));
    }

    /// <summary>
    /// The other order: Edit has the record but has not finished being given it when a link of its
    /// material arrives. The link waits for the edit, sees it and is refused.
    /// </summary>
    [Theory]
    [InlineData(EditScopeKind.Unidentified)]
    [InlineData(EditScopeKind.ImageIntake)]
    public async Task ALinkThatMeetsAnEditBeingGivenIsRefused(EditScopeKind kind)
    {
        using var factory = LinkFactory();
        using var client = IntakeWebDriver.CreateClient(factory);
        var (recordId, link) = await SeedLinkAsync(factory, client, kind);
        var colleague = await ColleagueAsync(factory);
        await using var scope = factory.Services.CreateAsyncScope();
        var services = scope.ServiceProvider;

        await using var editor = await (await factory.DatabaseAsync).CreateContextAsync();
        await using var giving = await editor.Database.BeginReadCommittedAsync(CancellationToken.None);
        Assert.Null(await EfEditScopeStore.FindForUpdateAsync(editor, kind, recordId, CancellationToken.None));
        editor.Add(new EditScopeEntity
        {
            ScopeKind = kind.ToString(),
            RecordId = recordId,
            HolderKind = nameof(ActorKind.Staff),
            Holder = colleague.SubjectId,
            TokenHash = MadeUpToken,
            Generation = 1,
            ExpiresAtUtc = services.GetRequiredService<TimeProvider>().GetUtcNow() + EditScopeAuthority.Duration
        });
        await editor.SaveChangesAsync();

        var linking = services.GetRequiredService<ILinkIntake>().ExecuteAsync(link, CancellationToken.None);
        await WaitUntilBlockedAsync(factory, linking);
        await giving.CommitAsync();

        var refused = await Assert.ThrowsAsync<EditScopeConflictException>(() => linking);
        Assert.Equal((kind, recordId), (refused.ScopeKind, refused.RecordId));
        Assert.Null((await services.GetRequiredService<IIntakeReceiptQueries>()
            .GetAsync(link.ReceiptId, CancellationToken.None))!.CurrentCaseId);
    }

    /// <summary>
    /// A lapsed edit lets a link through. Once the link stands it is about to close the record, so
    /// the page that slept through its heartbeats does not pick the edit up again.
    /// </summary>
    [Theory]
    [InlineData(EditScopeKind.Unidentified)]
    [InlineData(EditScopeKind.ImageIntake)]
    public async Task ALapsedEditIsNotPickedUpAgainOnceALinkStands(EditScopeKind kind)
    {
        var clock = Clock();
        using var factory = LinkFactory(clock);
        using var client = IntakeWebDriver.CreateClient(factory);
        var (recordId, link) = await SeedLinkAsync(factory, client, kind);
        var colleague = await ColleagueAsync(factory);
        var edit = await RecordEditTestDriver.ClaimAsAsync(factory, kind, recordId, colleague);
        clock.Advance(EditScopeAuthority.Duration + TimeSpan.FromSeconds(1));
        await using var scope = factory.Services.CreateAsyncScope();
        await CommitLinkAsync(scope.ServiceProvider, link);

        var refused = await Assert.ThrowsAsync<EditScopeExpiredException>(() =>
            scope.ServiceProvider.GetRequiredService<IEditScopeLeases>().HeartbeatAsync(
                new(kind, recordId, colleague, edit.Token), CancellationToken.None));

        Assert.Equal((kind, recordId), (refused.ScopeKind, refused.RecordId));
        Assert.Null(await RecordEditTestDriver.HolderAsync(factory, kind, recordId));
    }

    /// <summary>Nor is a lapsed edit handed to the person who asked for it, once a link stands.</summary>
    [Theory]
    [InlineData(EditScopeKind.Unidentified)]
    [InlineData(EditScopeKind.ImageIntake)]
    public async Task ALapsedEditIsNotHandedOverOnceALinkStands(EditScopeKind kind)
    {
        var clock = Clock();
        using var factory = LinkFactory(clock);
        using var client = IntakeWebDriver.CreateClient(factory);
        var (recordId, link) = await SeedLinkAsync(factory, client, kind);
        var colleague = await ColleagueAsync(factory);
        var edit = await RecordEditTestDriver.ClaimAsAsync(factory, kind, recordId, colleague);
        await using var scope = factory.Services.CreateAsyncScope();
        var requests = scope.ServiceProvider.GetRequiredService<IEditScopeRequests>();
        var raised = await requests.RaiseRequestAsync(
            new(kind, recordId, 0, Viewer, "ask-before-link"), CancellationToken.None);
        var asked = Assert.IsType<CaseEditRequestSnapshot>(raised.Request);
        clock.Advance(EditScopeAuthority.Duration + TimeSpan.FromSeconds(1));
        await CommitLinkAsync(scope.ServiceProvider, link);

        var refused = await Assert.ThrowsAsync<EditScopeExpiredException>(() => requests.AnswerRequestAsync(
            new(kind, recordId, colleague, asked.Id, CaseEditRequestAnswer.Accepted, edit.Token),
            CancellationToken.None));

        Assert.Equal((kind, recordId), (refused.ScopeKind, refused.RecordId));
        Assert.Null(await RecordEditTestDriver.HolderAsync(factory, kind, recordId));
    }

    /// <summary>
    /// A save under a lapsed edit is made, and carries the edit on, unless a link stands: the record
    /// is about to close, so the edit stays ended.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ASaveUnderALapsedEditCarriesItOnOnlyWhileNoLinkStands(bool linked)
    {
        const EditScopeKind kind = EditScopeKind.ImageIntake;
        var clock = Clock();
        using var factory = LinkFactory(clock);
        using var client = IntakeWebDriver.CreateClient(factory);
        var principalId = await ImageIntakeTestData.SeedPrincipalAsync(factory.Services, "BETA");
        var (recordId, link) = await SeedLinkAsync(factory, client, kind);
        var colleague = await ColleagueAsync(factory);
        var edit = await RecordEditTestDriver.ClaimAsAsync(factory, kind, recordId, colleague);
        clock.Advance(EditScopeAuthority.Duration + TimeSpan.FromSeconds(1));
        await using var scope = factory.Services.CreateAsyncScope();
        if (linked)
        {
            await CommitLinkAsync(scope.ServiceProvider, link);
        }

        var saved = await scope.ServiceProvider.GetRequiredService<IImageIntakeStore>().SetPrincipalAsync(
            new(recordId, principalId, colleague, edit.RecordVersion) { EditLeaseToken = edit.Token },
            CancellationToken.None);

        Assert.Equal(principalId, saved.PrincipalId);
        Assert.Equal(
            linked ? null : colleague.SubjectId,
            await RecordEditTestDriver.HolderAsync(factory, kind, recordId));
    }

    /// <summary>
    /// Whatever kept a link from closing its record, the record is held for it no longer than an edit
    /// lasts, and then takes an edit.
    /// </summary>
    [Theory]
    [InlineData(EditScopeKind.Unidentified)]
    [InlineData(EditScopeKind.ImageIntake)]
    public async Task ARecordItsLinkHasNotClosedTakesAnEditOnceAnEditWouldHaveLapsed(EditScopeKind kind)
    {
        var clock = Clock();
        using var factory = LinkFactory(clock);
        using var client = IntakeWebDriver.CreateClient(factory);
        var (recordId, link) = await SeedLinkAsync(factory, client, kind);
        var colleague = await ColleagueAsync(factory);
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            await CommitLinkAsync(scope.ServiceProvider, link);
        }

        clock.Advance(EditScopeAuthority.Duration - TimeSpan.FromSeconds(1));
        await Assert.ThrowsAsync<EditScopeVersionConflictException>(() =>
            RecordEditTestDriver.ClaimAsAsync(factory, kind, recordId, colleague));

        clock.Advance(TimeSpan.FromSeconds(1));
        await RecordEditTestDriver.ClaimAsAsync(factory, kind, recordId, colleague);
        Assert.Equal(colleague.SubjectId, await RecordEditTestDriver.HolderAsync(factory, kind, recordId));
    }

    /// <summary>An item staff reopened keeps its link and takes an edit: the link has closed it once already.</summary>
    [Fact]
    public async Task AnItemReopenedAfterItsLinkTakesAnEdit()
    {
        const EditScopeKind kind = EditScopeKind.Unidentified;
        using var factory = LinkFactory();
        using var client = IntakeWebDriver.CreateClient(factory);
        var (itemId, link) = await SeedLinkAsync(factory, client, kind);
        var colleague = await ColleagueAsync(factory);
        await using var scope = factory.Services.CreateAsyncScope();
        var services = scope.ServiceProvider;
        await services.GetRequiredService<ILinkIntake>().ExecuteAsync(link, CancellationToken.None);
        var store = services.GetRequiredService<IUnidentifiedStore>();
        var resolved = await store.GetAsync(itemId, CancellationToken.None);
        Assert.Equal(UnidentifiedState.Resolved, resolved!.State);
        await RecordEditTestDriver.EditOnceAsync(services, kind, itemId, Viewer, token => store.ReopenAsync(
            new(itemId, resolved.Version, Viewer, "reopen-linked", "Closed by mistake.",
                services.GetRequiredService<TimeProvider>().GetUtcNow())
            {
                EditLeaseToken = token
            },
            CancellationToken.None));

        await RecordEditTestDriver.ClaimAsAsync(factory, kind, itemId, colleague);

        Assert.Equal(colleague.SubjectId, await RecordEditTestDriver.HolderAsync(factory, kind, itemId));
        Assert.Equal(link.CaseId, (await services.GetRequiredService<IIntakeReceiptQueries>()
            .GetAsync(link.ReceiptId, CancellationToken.None))!.CurrentCaseId);
    }

    /// <summary>
    /// An upload's Add to an existing case holds the Triage Case for that one command: a link that
    /// is refused gives it back, so the uploader is not left editing it, and the same confirmation
    /// goes through once the refusal's cause is gone.
    /// </summary>
    [Fact]
    public async Task ARefusedUploadLinkGivesTheTriageCaseBack()
    {
        using var factory = new IntakeWebApplicationFactory();
        using var client = IntakeWebDriver.CreateClient(factory);
        var triageId = await SeedAsync(factory, EditScopeKind.Triage);
        var (receiptId, itemId, _) = await UnidentifiedRecordWebTests.SeedOpenItemAsync(
            factory, UnidentifiedReasonCode.UnreadableOrCorruptContent);
        var colleague = await ColleagueAsync(factory);
        var held = await RecordEditTestDriver.ClaimAsAsync(factory, EditScopeKind.Unidentified, itemId, colleague);

        await using var scope = factory.Services.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var receipt = await services.GetRequiredService<IIntakeReceiptQueries>().GetAsync(receiptId, CancellationToken.None);
        var confirmation = new UploadCaseAttachmentInput(Guid.NewGuid(), receipt!.Version, 0);
        var decision = services.GetRequiredService<IUploadCaseDecision>();

        var refused = await decision.AttachAsync(
            receiptId, triageId, reference: null, confirmation, Viewer, CancellationToken.None);
        Assert.False(refused.Succeeded);
        Assert.Equal(
            $"{ColleagueName} is editing this {RecordEditSession.RecordName(EditScopeKind.Unidentified)}.", refused.Message);
        Assert.Null(await RecordEditTestDriver.HolderAsync(factory, EditScopeKind.Triage, triageId));

        await services.GetRequiredService<IEditScopeLeases>().ReleaseAsync(
            new(EditScopeKind.Unidentified, itemId, colleague, "colleague-done", held.Token), CancellationToken.None);
        var linked = await decision.AttachAsync(
            receiptId, triageId, reference: null, confirmation, Viewer, CancellationToken.None);
        Assert.True(linked.Succeeded, linked.Message);
        Assert.Null(await RecordEditTestDriver.HolderAsync(factory, EditScopeKind.Triage, triageId));
    }

    /// <summary>
    /// A Triage Case open for editing in one tab takes its editor's own upload from another: the
    /// link runs under the edit they hold and leaves it standing.
    /// </summary>
    [Fact]
    public async Task AnUploadIsAddedToTheTriageCaseItsUploaderIsEditing()
    {
        using var factory = new IntakeWebApplicationFactory();
        using var client = IntakeWebDriver.CreateClient(factory);
        var triageId = await SeedAsync(factory, EditScopeKind.Triage);
        var (receiptId, _, _) = await UnidentifiedRecordWebTests.SeedOpenItemAsync(
            factory, UnidentifiedReasonCode.UnreadableOrCorruptContent);
        var address = RecordEditTestDriver.Address(EditScopeKind.Triage, triageId);
        var edit = await RecordEditTestDriver.PressEditAsync(client, address);

        await using var scope = factory.Services.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var receipt = await services.GetRequiredService<IIntakeReceiptQueries>().GetAsync(receiptId, CancellationToken.None);
        var linked = await services.GetRequiredService<IUploadCaseDecision>().AttachAsync(
            receiptId, triageId, reference: null, new(Guid.NewGuid(), receipt!.Version, 0), Viewer, CancellationToken.None);

        Assert.True(linked.Succeeded, linked.Message);
        Assert.Equal(edit.Token, RecordEditTestDriver.EditToken(await IntakeWebDriver.GetHtmlAsync(client, address)));
    }

    /// <summary>
    /// System work moves a record's version and leaves an edit of it standing, as it does a Case's:
    /// the page drawn before it is refused once as changed, and the page opened again carries the
    /// same edit on and saves. The poll that records a reply on a Triage Case is driven for real in
    /// <see cref="SentEvidencePollPersistenceTests"/>.
    /// </summary>
    [Theory]
    [InlineData(EditScopeKind.Triage)]
    [InlineData(EditScopeKind.Unidentified)]
    public async Task AnEditCarriesOnPastSystemWorkThatMovesTheVersion(EditScopeKind kind)
    {
        using var factory = new IntakeWebApplicationFactory();
        using var client = IntakeWebDriver.CreateClient(factory);
        var id = await SeedAsync(factory, kind);
        var address = RecordEditTestDriver.Address(kind, id);
        var edit = await RecordEditTestDriver.PressEditAsync(client, address);

        await MoveVersionAsync();
        var moved = await VersionAsync(factory, kind, id);
        Assert.True(moved > 0);

        Assert.DoesNotContain(
            RecordEditSession.Expired,
            await PostChangeAsync(client, kind, id, version: 0, edit.Token, closes: false),
            StringComparison.Ordinal);
        Assert.Equal(moved, await VersionAsync(factory, kind, id));

        Assert.Equal(edit.Token, RecordEditTestDriver.EditToken(await IntakeWebDriver.GetHtmlAsync(client, address)));
        await PostChangeAsync(client, kind, id, moved, edit.Token, closes: false);
        Assert.Equal(moved + 1, await VersionAsync(factory, kind, id));

        async Task MoveVersionAsync()
        {
            await using var context = await (await factory.DatabaseAsync).CreateContextAsync();
            if (kind == EditScopeKind.Triage)
            {
                await context.Triage.Where(triage => triage.CaseId == id).ExecuteUpdateAsync(update =>
                    update.SetProperty(triage => triage.Version, triage => triage.Version + 1));
                return;
            }

            await context.UnidentifiedItems.Where(item => item.Id == id).ExecuteUpdateAsync(update =>
                update.SetProperty(item => item.Version, item => item.Version + 1));
        }
    }

    /// <summary>
    /// The system resolves an item while a colleague edits it: their edit ends with the item, so the
    /// next member of staff reopens it at once.
    /// </summary>
    [Fact]
    public async Task AnItemTheSystemResolvesEndsTheEditLeftOnItAndIsReopenedByAnyone()
    {
        using var factory = new IntakeWebApplicationFactory();
        using var client = IntakeWebDriver.CreateClient(factory);
        var id = await SeedAsync(factory, EditScopeKind.Unidentified);
        var colleague = await ColleagueAsync(factory);
        var held = await RecordEditTestDriver.ClaimAsAsync(factory, EditScopeKind.Unidentified, id, colleague);

        await using var scope = factory.Services.CreateAsyncScope();
        var services = scope.ServiceProvider;
        await services.GetRequiredService<IUnidentifiedStore>().ResolveAsync(new(
            id, 0, ActionActor.Automation(ReconcileUnidentifiedDestinations.AutomationActorId),
            "system-resolve", "Resolved by the system.",
            UnidentifiedResolutionTargetKind.ExternalReference, "target-1", null,
            IntakeWebApplicationFactory.FixedUtcNow));

        Assert.Null(await RecordEditTestDriver.HolderAsync(factory, EditScopeKind.Unidentified, id));
        await Assert.ThrowsAsync<EditScopeExpiredException>(() =>
            services.GetRequiredService<IEditScopeLeases>().HeartbeatAsync(
                new(EditScopeKind.Unidentified, id, colleague, held.Token), CancellationToken.None));

        var address = RecordEditTestDriver.Address(EditScopeKind.Unidentified, id);
        using var response = await RecordEditTestDriver.PostAsync(client, address, "Reopen", new()
        {
            ["expectedVersion"] = "1",
            ["operationKey"] = Guid.NewGuid().ToString("N"),
            ["reason"] = "Closed by mistake."
        });
        var reopened = await PageAsync(client, address, response);
        Assert.Contains("data-record-edit-form", reopened, StringComparison.Ordinal);
        Assert.Equal(2, await VersionAsync(factory, EditScopeKind.Unidentified, id));
    }

    private static readonly string MadeUpToken = new('a', CaseEditAuthority.LeaseTokenLength);

    private static CaseWorkflowPersistenceTests.MutableTimeProvider Clock() =>
        new(IntakeWebApplicationFactory.FixedUtcNow);

    /// <summary>A control the page draws only while the record is being edited.</summary>
    private static string ChangeControl(EditScopeKind kind) => kind == EditScopeKind.Triage
        ? "data-dialog=\"triage-assign-dialog\""
        : "data-dialog=\"unidentified-close-dialog\"";

    private static string Handler(EditScopeKind kind, string name) =>
        kind == EditScopeKind.Triage ? "Triage" + name : name;

    private static Guid RecordId(string address) => Guid.Parse(address[(address.LastIndexOf('/') + 1)..]);

    private static IntakeWebApplicationFactory LinkFactory(TimeProvider? clock = null) =>
        new("Development", true, clock, recognitionEngine: new FakeVrmRecognitionEngine());

    /// <summary>The link as it stands committed, before the item is resolved or the pictures are merged for it.</summary>
    private static Task CommitLinkAsync(IServiceProvider services, LinkIntakeRequest link)
    {
        var clock = services.GetRequiredService<TimeProvider>();
        return new EfIntakeMutationStore(services.GetRequiredService<IDbContextFactory<PegasusDbContext>>(), clock)
            .LinkAsync(link, clock.GetUtcNow(), CancellationToken.None);
    }

    /// <summary>An open record, and the link of its material to a Case that the viewer is about to make.</summary>
    private static async Task<(Guid RecordId, LinkIntakeRequest Link)> SeedLinkAsync(
        IntakeWebApplicationFactory factory, HttpClient client, EditScopeKind kind)
    {
        var caseId = await ImageIntakeTestData.SeedInstructionCaseAsync(factory, client, "XY34 ZZZ", "EDIT-RACE-01");
        Guid recordId;
        Guid receiptId;
        await using var scope = factory.Services.CreateAsyncScope();
        var services = scope.ServiceProvider;
        if (kind == EditScopeKind.ImageIntake)
        {
            recordId = await ImageIntakeWebTests.RegisterImageIntakeForPrincipalAsync(factory, client);
            receiptId = (await services.GetRequiredService<IImageIntakeQueries>()
                .GetAsync(recordId, CancellationToken.None))!.Record.Origin.ReceiptId;
        }
        else
        {
            (receiptId, recordId, _) = await UnidentifiedRecordWebTests.SeedOpenItemAsync(
                factory, UnidentifiedReasonCode.UnreadableOrCorruptContent);
        }

        var receipt = await services.GetRequiredService<IIntakeReceiptQueries>()
            .GetAsync(receiptId, CancellationToken.None);
        var lease = await ImageIntakePersistenceTests.ClaimLeaseAsync(services, caseId, Viewer, "edit-race-lease");
        return (recordId, new(
            receiptId, caseId, receipt!.Version, lease.Version, lease.Token, Viewer, "edit-race-link",
            "Belongs to this Case."));
    }

    /// <summary>Returns once a writer waits on a lock the test holds; <paramref name="waiter"/> must not end first.</summary>
    private static async Task WaitUntilBlockedAsync(IntakeWebApplicationFactory factory, Task waiter)
    {
        await using var context = await (await factory.DatabaseAsync).CreateContextAsync();
        var giveUpAtUtc = DateTime.UtcNow + TimeSpan.FromSeconds(30);
        while (await context.Database.SqlQuery<int>($"""
            SELECT COUNT(*) AS [Value] FROM sys.dm_exec_requests
            WHERE database_id = DB_ID() AND blocking_session_id <> 0
            """).SingleAsync() == 0)
        {
            Assert.False(waiter.IsCompleted, "The second act did not wait for the first.");
            Assert.True(DateTime.UtcNow < giveUpAtUtc, "The second act never reached the first one's lock.");
            await Task.Delay(25);
        }
    }

    private static async Task<Guid> SeedAsync(IntakeWebApplicationFactory factory, EditScopeKind kind)
    {
        if (kind == EditScopeKind.Triage)
        {
            return await MailboxIntakeTestData.SeedTriageCaseAsync(factory.Services, originReceiptId: null, "t.QDOS31001");
        }

        var (_, itemId, _) = await UnidentifiedRecordWebTests.SeedOpenItemAsync(
            factory, UnidentifiedReasonCode.UnreadableOrCorruptContent);
        return itemId;
    }

    private static async Task<ActionActor> ColleagueAsync(IntakeWebApplicationFactory factory)
    {
        await IntakeWebDriver.SeedUserAccountsAsync(factory, 1);
        return ActionActor.Staff(await IntakeWebDriver.StaffIdAsync(factory, ColleagueName), [StaffRole.User]);
    }

    private static async Task<long> VersionAsync(IntakeWebApplicationFactory factory, EditScopeKind kind, Guid id)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        return kind == EditScopeKind.Triage
            ? (await scope.ServiceProvider.GetRequiredService<ITriageQueries>().GetAsync(id, CancellationToken.None))!
                .Record.Version
            : (await scope.ServiceProvider.GetRequiredService<IUnidentifiedStore>().GetAsync(id, CancellationToken.None))!
                .Version;
    }

    /// <summary>One change at the record's own version, and the page it leaves: Assign on a Triage Case, Close on an item.</summary>
    private static async Task<string> ChangeAsync(
        IntakeWebApplicationFactory factory, HttpClient client, EditScopeKind kind, Guid id, string? token) =>
        await PostChangeAsync(client, kind, id, await VersionAsync(factory, kind, id), token, closes: false);

    /// <summary><paramref name="closes"/> cancels a Triage Case instead; an item's change is its closure either way.</summary>
    private static async Task<string> PostChangeAsync(
        HttpClient client, EditScopeKind kind, Guid id, long version, string? token, bool closes)
    {
        var fields = new Dictionary<string, string>
        {
            ["expectedVersion"] = version.ToString(CultureInfo.InvariantCulture),
            ["operationKey"] = Guid.NewGuid().ToString("N"),
            ["editLeaseToken"] = token ?? string.Empty,
            ["reason"] = "Not one of ours."
        };
        if (kind == EditScopeKind.Triage)
        {
            fields["actionName"] = closes ? "cancel" : "assign";
            if (!closes)
            {
                fields["assigneeId"] = Viewer.SubjectId;
            }
        }
        var address = RecordEditTestDriver.Address(kind, id);
        using var response = await RecordEditTestDriver.PostAsync(
            client, address, kind == EditScopeKind.Triage ? "TriageAction" : "Close", fields);
        return await PageAsync(client, address, response);
    }

    /// <summary>The page a post leaves: a Triage action redraws it, an item's redirects to it.</summary>
    private static async Task<string> PageAsync(HttpClient client, string address, HttpResponseMessage response)
    {
        if (response.StatusCode == HttpStatusCode.Redirect)
        {
            return await IntakeWebDriver.GetHtmlAsync(client, address);
        }
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return await response.Content.ReadAsStringAsync();
    }

    private static async Task<JsonElement> JsonAsync(HttpResponseMessage response)
    {
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return document.RootElement.Clone();
    }
}
