using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Pegasus.Core.Identity;
using Pegasus.Core.Intake;
using Pegasus.Infrastructure.Persistence;
using Pegasus.Web.Presentation;

namespace Pegasus.IntegrationTests;

/// <summary>
/// The upload group page's small status call at
/// <c>/Upload/Group/{id}?handler=Status</c>, which the page's script asks
/// between reloads until every file is settled: whether anything is still
/// moving, how long to wait before asking again, and each member's queue
/// state. The page itself owns the delay; the call only repeats it.
/// </summary>
[Trait("Category", "SqlServer")]
public sealed class UploadGroupStatusPollingWebTests
{
    [Fact]
    public async Task AGroupStillBeingReceivedAnswersMovingWithTheMinimumDelay()
    {
        using var factory = new IntakeWebApplicationFactory();
        using var client = IntakeWebDriver.CreateClient(factory);
        var (_, groupId) = await UploadTwoImagesAsync(client);

        using var response = await client.GetAsync(StatusAddress(groupId));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("application/json", response.Content.Headers.ContentType?.MediaType);
        Assert.True(response.Headers.CacheControl?.NoStore);
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var answer = json.RootElement;
        Assert.True(answer.GetProperty("moving").GetBoolean());
        Assert.Equal(2000, answer.GetProperty("nextDelayMs").GetInt32());
        var members = answer.GetProperty("members").EnumerateArray().ToArray();
        Assert.All(members, member => Assert.Equal("received", member.GetProperty("state").GetString()));
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var group = await scope.ServiceProvider.GetRequiredService<IIntakeSubmissionGroupStore>()
                .GetAsync(groupId, CancellationToken.None);
            Assert.Equal(
                group!.Members.Select(member => member.StagedReceiptId),
                members.Select(member => member.GetProperty("id").GetGuid()));
        }

        var page = await IntakeWebDriver.GetHtmlAsync(client, $"/Upload/Group/{groupId:D}");
        Assert.Contains("data-auto-refresh=\"2000\"", page, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AGroupWithEveryMemberSettledAnswersNotMovingAndNoDelay()
    {
        using var factory = new IntakeWebApplicationFactory(
            "Development",
            true,
            recognitionEngine: new FakeVrmRecognitionEngine());
        using var client = IntakeWebDriver.CreateClient(factory);
        var (upload, groupId) = await UploadTwoImagesAsync(client);
        await IntakeWebDriver.ProcessQueuedAsync(factory, upload);
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            await IntakeWebDriver.ReconcileGroupedImageIntakeAsync(scope.ServiceProvider);
        }

        var answer = await GetStatusAsync(client, groupId);

        Assert.False(answer.Moving);
        Assert.Null(answer.NextDelayMs);
        Assert.All(answer.States, state => Assert.Equal("complete", state));
        var page = await IntakeWebDriver.GetHtmlAsync(client, $"/Upload/Group/{groupId:D}");
        Assert.Contains("data-upload-phase=\"decision\"", page, StringComparison.Ordinal);
        Assert.DoesNotMatch("data-auto-refresh=\"[1-9]", page);
    }

    [Fact]
    public async Task AWorkingMemberOrARetryDueMemberSetsTheDelayThePageWouldSet()
    {
        using var factory = new IntakeWebApplicationFactory(
            "Development",
            true,
            recognitionEngine: new FakeVrmRecognitionEngine());
        using var client = IntakeWebDriver.CreateClient(factory);
        var (upload, groupId) = await UploadTwoImagesAsync(client);
        await IntakeWebDriver.ProcessQueuedAsync(factory, upload);
        IntakeSubmissionGroup group;
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            await IntakeWebDriver.ReconcileGroupedImageIntakeAsync(scope.ServiceProvider);
            group = (await scope.ServiceProvider.GetRequiredService<IIntakeSubmissionGroupStore>()
                .GetAsync(groupId, CancellationToken.None))!;
        }
        var member = group.Members[0].StagedReceiptId;

        using (var working = factory.WithWebHostBuilder(builder =>
            builder.ConfigureServices(services =>
            {
                services.RemoveAll<IUploadOutcomeQueries>();
                services.AddSingleton<IUploadOutcomeQueries>(new OneMemberWorking(member));
            })))
        {
            using var workingClient = IntakeWebDriver.CreateClient(working);
            await AssertStatusEqualsThePageAsync(workingClient, groupId, 2000);
        }

        using (var retryDue = factory.WithWebHostBuilder(builder =>
            builder.ConfigureServices(services =>
            {
                services.RemoveAll<IQueuedIntakeStatusQueries>();
                services.AddScoped<IQueuedIntakeStatusQueries>(provider => new OneMemberRetryDue(
                    new EfQueuedIntakeStatusQueries(
                        provider.GetRequiredService<IDbContextFactory<PegasusDbContext>>()),
                    member,
                    IntakeWebApplicationFactory.FixedUtcNow.AddSeconds(30)));
            })))
        {
            using var retryDueClient = IntakeWebDriver.CreateClient(retryDue);
            await AssertStatusEqualsThePageAsync(retryDueClient, groupId, 30000);

            using var statusResponse = await retryDueClient.GetAsync(StatusAddress(groupId));
            Assert.Equal(HttpStatusCode.OK, statusResponse.StatusCode);
            using var statusJson = JsonDocument.Parse(await statusResponse.Content.ReadAsStringAsync());
            var root = statusJson.RootElement;
            Assert.Equal("pending", root.GetProperty("phase").GetString());
            Assert.Equal(1, root.GetProperty("processedCount").GetInt32());
            Assert.Equal(1, root.GetProperty("retryingCount").GetInt32());
            var statusMembers = root.GetProperty("members").EnumerateArray().ToArray();
            var retryingMember = Assert.Single(statusMembers, item => item.GetProperty("id").GetGuid() == member);
            Assert.Equal(OperatorLabels.Upload.StateRetrying, retryingMember.GetProperty("label").GetString());
            Assert.Equal("is-running", retryingMember.GetProperty("tone").GetString());
            Assert.True(retryingMember.GetProperty("retrying").GetBoolean());
            var readyMember = Assert.Single(statusMembers, item => item.GetProperty("id").GetGuid() != member);
            Assert.Equal(OperatorLabels.Upload.StateReady, readyMember.GetProperty("label").GetString());
            Assert.Equal(string.Empty, readyMember.GetProperty("tone").GetString());
            Assert.False(readyMember.GetProperty("retrying").GetBoolean());

            var retryPage = await IntakeWebDriver.GetHtmlAsync(retryDueClient, $"/Upload/Group/{groupId:D}");
            Assert.Contains("<details class=\"up-files\" open", retryPage, StringComparison.Ordinal);
            Assert.Contains(
                OperatorLabels.Upload.PendingProgressSentence(1, 2, 1),
                retryPage,
                StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task ThePageOffersPollingAndKeepsItsRefreshButton()
    {
        using var factory = new IntakeWebApplicationFactory();
        using var client = IntakeWebDriver.CreateClient(factory);
        var (_, groupId) = await UploadTwoImagesAsync(client);

        var page = await IntakeWebDriver.GetHtmlAsync(client, $"/Upload/Group/{groupId:D}");

        Assert.Contains("data-upload-phase=\"pending\"", page, StringComparison.Ordinal);
        var surface = Regex.Match(page, "<[^>]*\\bdata-auto-refresh=\"[^\"]*\"[^>]*>");
        Assert.True(surface.Success);
        Assert.Contains(
            $"data-status-url=\"/Upload/Group/{groupId:D}?handler=Status\"",
            surface.Value,
            StringComparison.Ordinal);
        Assert.Contains("data-refresh-form", page, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TheStatusCallIsStaffOnlyAndAnUnknownGroupIsNotFound()
    {
        using var factory = new IntakeWebApplicationFactory(useIntegrationTestAuthentication: true);
        using var client = IntakeWebDriver.CreateClient(factory);
        var address = StatusAddress(Guid.NewGuid());

        using var anonymousRequest = new HttpRequestMessage(HttpMethod.Get, address);
        anonymousRequest.Headers.Add("X-Test-Anonymous", "1");
        using var anonymous = await client.SendAsync(anonymousRequest);
        Assert.Equal(HttpStatusCode.Redirect, anonymous.StatusCode);
        Assert.Contains(
            "/Account/SignIn",
            anonymous.Headers.Location!.OriginalString,
            StringComparison.Ordinal);

        using var rolelessRequest = new HttpRequestMessage(HttpMethod.Get, address);
        rolelessRequest.Headers.Add("X-Test-Roleless", "1");
        using var roleless = await client.SendAsync(rolelessRequest);
        Assert.Equal(HttpStatusCode.Forbidden, roleless.StatusCode);

        using var unknown = await client.GetAsync(address);
        Assert.Equal(HttpStatusCode.NotFound, unknown.StatusCode);
    }

    /// <summary>
    /// The status call asks only for the members' moving states: the members'
    /// whole receipts in one read, and never the case suggestions the page draws
    /// (the terminal page of the same group reads more receipts for them, pinned
    /// by <c>UploadConfirmationWebTests</c>).
    /// </summary>
    [Fact]
    public async Task TheStatusCallReadsTheMembersReceiptsTogetherAndNoSuggestions()
    {
        var counter = new SqlStatementCounter();
        using var factory = new IntakeWebApplicationFactory(
            "Development",
            true,
            recognitionEngine: new FakeVrmRecognitionEngine(),
            commandInterceptor: counter);
        using var client = IntakeWebDriver.CreateClient(factory);
        var (upload, groupId) = await UploadImagesAsync(client, "overview.png", "close-up.png", "rear.png");
        await IntakeWebDriver.ProcessQueuedAsync(factory, upload);
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            await IntakeWebDriver.ReconcileGroupedImageIntakeAsync(scope.ServiceProvider);
        }

        counter.Reset();
        var answer = await GetStatusAsync(client, groupId);

        Assert.False(answer.Moving);
        Assert.Equal("decision", answer.Phase);
        Assert.Equal(3, answer.ProcessedCount);
        Assert.Equal(0, answer.RetryingCount);
        Assert.Equal(1, counter.WholeReceiptReads());
        Assert.Equal(0, counter.CountContaining("CaseImageFilings"));

        counter.Reset();
        await IntakeWebDriver.GetHtmlAsync(client, upload.Location!.OriginalString);
        Assert.Equal(1, counter.CountContaining("CaseImageFilings", "UnidentifiedItems"));
    }

    /// <summary>
    /// The members' statuses are one statement and their receipts one call:
    /// under ten statements with the upload's own, with the outcomes stubbed.
    /// </summary>
    [Fact]
    public async Task LoadingAnUploadCostsNoMoreStatementsForSixFilesThanForThree()
    {
        var three = await CountLoadStatementsAsync("overview.png", "close-up.png", "rear.png");
        var six = await CountLoadStatementsAsync(
            "overview.png", "close-up.png", "rear.png", "left.png", "right.png", "interior.png");

        Assert.Equal(three, six);
        Assert.InRange(six, 1, 9);
    }

    /// <summary>
    /// The finished files' outcomes are read together too, whatever the files
    /// came to: unread pictures, pictures registered as vehicle images, and
    /// pictures of a vehicle that already has a Case. Each file's outcome is
    /// the one it has read alone, apart from the suggestions the upload offers
    /// itself.
    /// </summary>
    [Theory]
    [InlineData(null, false, UploadOutcomeKind.NeedsReview)]
    [InlineData("AB12CDE", false, UploadOutcomeKind.ImageCaseRegistered)]
    [InlineData("AB12CDE", true, null)]
    public async Task AFinishedUploadCostsNoMoreStatementsForSixFilesThanForThree(
        string? registrationRead, bool hasCase, UploadOutcomeKind? expected)
    {
        var three = await CountFinishedLoadStatementsAsync(
            registrationRead, hasCase, expected, "overview.png", "close-up.png", "rear.png");
        var six = await CountFinishedLoadStatementsAsync(
            registrationRead, hasCase, expected,
            "overview.png", "close-up.png", "rear.png", "left.png", "right.png", "interior.png");

        Assert.Equal(three, six);
    }

    /// <summary>
    /// A capture PDF beside a photograph whose plate cannot be read, in either
    /// order, while a Case holds the registration the PDF prints: both files
    /// need review, and each reads as it does alone.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ACapturePdfBesideAnUnreadPhotographReadsAsEachFileDoesAlone(bool pdfFirst)
    {
        using var factory = new IntakeWebApplicationFactory(
            "Development",
            true,
            recognitionEngine: new FakeVrmRecognitionEngine());
        using var client = IntakeWebDriver.CreateClient(factory);
        await ImageIntakeTestData.SeedInstructionCaseAsync(factory, client, "AB12 CDE", "GROUP-CAPTURE-01");
        (string Name, string MediaType, byte[] Bytes) pdf = (
            "LINE_LEVEL_ESTIMATE.pdf",
            "application/pdf",
            ImageIntakeWebTests.CapturePdf(
                ImageIntakeWebTests.CaptureImage(800, 600, seed: 1, noisy: false),
                ImageIntakeWebTests.CaptureImage(400, 533, seed: 2, noisy: true)));
        var photograph = Photograph("overview.png");
        var groupId = await FinishUploadAsync(
            factory, client, pdfFirst ? [pdf, photograph] : [photograph, pdf]);
        await using var scope = factory.Services.CreateAsyncScope();
        var outcomes = scope.ServiceProvider.GetRequiredService<IUploadOutcomeQueries>();

        var state = await LoadStateAsync(scope.ServiceProvider, outcomes, groupId);

        Assert.Equal(2, state.Members.Count);
        await AssertEachFileReadsAsAloneAsync(outcomes, state, groupId, UploadOutcomeKind.NeedsReview);
    }

    [Fact]
    public async Task FailedMemberIsNotCountedAsProcessedInInitialRenderOrPoll()
    {
        using var factory = new IntakeWebApplicationFactory(
            "Development",
            true,
            recognitionEngine: new FakeVrmRecognitionEngine());
        using var client = IntakeWebDriver.CreateClient(factory);
        var (upload, groupId) = await UploadTwoImagesAsync(client);
        await IntakeWebDriver.ProcessQueuedAsync(factory, upload);
        Guid failedStagedId;
        Guid retryingStagedId;
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var group = (await scope.ServiceProvider.GetRequiredService<IIntakeSubmissionGroupStore>()
                .GetAsync(groupId, CancellationToken.None))!;
            failedStagedId = group.Members[0].StagedReceiptId;
            retryingStagedId = group.Members[1].StagedReceiptId;
            await using var db = await scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>()
                .CreateDbContextAsync();
            await db.Database.ExecuteSqlInterpolatedAsync(
                $"UPDATE IntakeWorkItems SET State = {"failed"}, ProcessedReceiptId = NULL, FailureCode = {"processing_failed"} WHERE StagedReceiptId = {failedStagedId}");
        }

        using var retryDue = factory.WithWebHostBuilder(builder =>
            builder.ConfigureServices(services =>
            {
                services.RemoveAll<IQueuedIntakeStatusQueries>();
                services.AddScoped<IQueuedIntakeStatusQueries>(provider => new OneMemberRetryDue(
                    new EfQueuedIntakeStatusQueries(
                        provider.GetRequiredService<IDbContextFactory<PegasusDbContext>>()),
                    retryingStagedId,
                    IntakeWebApplicationFactory.FixedUtcNow.AddSeconds(30)));
            }));
        using var retryClient = IntakeWebDriver.CreateClient(retryDue);

        using var statusResponse = await retryClient.GetAsync(StatusAddress(groupId));
        Assert.Equal(HttpStatusCode.OK, statusResponse.StatusCode);
        using var json = JsonDocument.Parse(await statusResponse.Content.ReadAsStringAsync());
        var root = json.RootElement;
        Assert.True(root.GetProperty("moving").GetBoolean());
        Assert.Equal("pending", root.GetProperty("phase").GetString());
        Assert.Equal(0, root.GetProperty("processedCount").GetInt32());
        Assert.Equal(1, root.GetProperty("retryingCount").GetInt32());
        var members = root.GetProperty("members").EnumerateArray().ToArray();
        var failedMember = Assert.Single(members, item => item.GetProperty("id").GetGuid() == failedStagedId);
        Assert.Equal(OperatorLabels.Upload.StateFailed, failedMember.GetProperty("label").GetString());
        Assert.Equal("is-error", failedMember.GetProperty("tone").GetString());
        var retryingMember = Assert.Single(members, item => item.GetProperty("id").GetGuid() == retryingStagedId);
        Assert.Equal(OperatorLabels.Upload.StateRetrying, retryingMember.GetProperty("label").GetString());

        var html = await IntakeWebDriver.GetHtmlAsync(retryClient, $"/Upload/Group/{groupId:D}");
        Assert.Contains(
            OperatorLabels.Upload.PendingProgressSentence(0, 2, 1),
            html,
            StringComparison.Ordinal);
        Assert.DoesNotContain("1 of 2 files processed", html, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TheStatusCallNeverLabelsALeftOutDuplicatePictureAsAddedAndReadsNoFilings()
    {
        var counter = new SqlStatementCounter();
        using var factory = new IntakeWebApplicationFactory(
            "Development",
            true,
            recognitionEngine: new FakeVrmRecognitionEngine("AB12CDE"),
            commandInterceptor: counter);
        using var client = IntakeWebDriver.CreateClient(factory);
        var caseId = await ImageIntakeTestData.SeedInstructionCaseAsync(
            factory, client, "AB12 CDE", "DUP-POLL-01");
        await ImageIntakeTestData.ProcessCustodyAsync(factory, Pegasus.Core.Custody.ExternalWorkKinds.CreateCaseCustody);

        var png = Convert.FromBase64String(MultiFormatFixture.TinyPngBase64);
        byte[] photoOne = [.. png, 1];
        byte[] photoTwo = [.. png, 2];

        var firstForm = await IntakeWebDriver.GetUploadFormTokensAsync(client);
        var prior = await IntakeWebDriver.PostUploadAsync(
            client, firstForm.AntiforgeryToken, "photo-1.png", "image/png", photoOne,
            firstForm.ExternalReceiptToken, declaredCaseId: caseId);
        await IntakeWebDriver.ProcessQueuedAsync(factory, prior);

        var groupForm = await IntakeWebDriver.GetUploadFormTokensAsync(client);
        var upload = await IntakeWebDriver.PostUploadManyAsync(
            client,
            groupForm.AntiforgeryToken,
            groupForm.ExternalReceiptToken,
            [("photo-1.png", "image/png", photoOne), ("photo-2.png", "image/png", photoTwo)],
            declaredCaseId: caseId);
        Assert.Equal(HttpStatusCode.Redirect, upload.StatusCode);
        // A declared upload redirects to the Case. Its submission token
        // identifies the group independently of that destination.
        Guid groupId;
        Guid duplicateStagedId;
        Guid secondStagedId;
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var group = await scope.ServiceProvider.GetRequiredService<IIntakeSubmissionGroupStore>()
                .FindAsync(IntakeSourceChannel.ManualUpload, groupForm.ExternalReceiptToken, CancellationToken.None);
            Assert.NotNull(group);
            groupId = group.Id;
            duplicateStagedId = group.Members.Single(member => member.SourceFileName == "photo-1.png").StagedReceiptId;
            secondStagedId = group.Members.Single(member => member.SourceFileName == "photo-2.png").StagedReceiptId;
            // The host discards queue publications. Dispatch by id so the
            // second member stays pending until after the first poll.
            await scope.ServiceProvider.GetRequiredService<DispatchPendingIntakeWork>()
                .ExecuteCommittedAsync(duplicateStagedId, CancellationToken.None);
            var processor = IntakeWebDriver.CreateProcessor(scope.ServiceProvider);
            Assert.Equal(
                QueuedIntakeProcessingOutcome.Completed,
                await processor.ExecuteAsync(duplicateStagedId, CancellationToken.None));
        }

        // While the second picture is still queued, the status poll must not query
        // CaseImageFilings and must never label the left-out duplicate as Added.
        counter.Reset();
        using (var response = await client.GetAsync(StatusAddress(groupId)))
        {
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            var root = json.RootElement;
            Assert.True(root.GetProperty("moving").GetBoolean());
            var members = root.GetProperty("members").EnumerateArray().ToArray();
            var duplicateMember = Assert.Single(members, item => item.GetProperty("id").GetGuid() == duplicateStagedId);
            Assert.Equal("complete", duplicateMember.GetProperty("state").GetString());
            Assert.Equal(JsonValueKind.Null, duplicateMember.GetProperty("label").ValueKind);
            Assert.Equal(JsonValueKind.Null, duplicateMember.GetProperty("tone").ValueKind);
            var pendingMember = Assert.Single(members, item => item.GetProperty("id").GetGuid() == secondStagedId);
            Assert.Equal("received", pendingMember.GetProperty("state").GetString());
            Assert.Equal(OperatorLabels.Upload.StateReceived, pendingMember.GetProperty("label").GetString());
        }
        Assert.Equal(0, counter.CountContaining("CaseImageFilings"));

        // The full page marks the left-out row with its notice so polling never overwrites it.
        var midHtml = await IntakeWebDriver.GetHtmlAsync(client, $"/Upload/Group/{groupId:D}");
        Assert.Contains(OperatorLabels.DuplicateImageNotice, midHtml, StringComparison.Ordinal);
        Assert.Contains("data-upload-file-notice", midHtml, StringComparison.Ordinal);
        // Check the command EF actually sends. The separate origin probes
        // avoid the receipt-or-group join that needed a SQL worktable.
        var offers = Assert.Single(counter.ReaderStatements, sql =>
            sql.Contains("[CaseImageFilings]", StringComparison.Ordinal));
        Assert.Contains("UNION ALL", offers, StringComparison.Ordinal);
        Assert.Equal(2, offers.Split("[UnidentifiedItems]", StringSplitOptions.None).Length - 1);

        await using (var scope = factory.Services.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<DispatchPendingIntakeWork>()
                .ExecuteCommittedAsync(secondStagedId, CancellationToken.None);
            var processor = IntakeWebDriver.CreateProcessor(scope.ServiceProvider);
            Assert.Equal(
                QueuedIntakeProcessingOutcome.Completed,
                await processor.ExecuteAsync(secondStagedId, CancellationToken.None));
        }

        counter.Reset();
        using (var doneResponse = await client.GetAsync(StatusAddress(groupId)))
        {
            Assert.Equal(HttpStatusCode.OK, doneResponse.StatusCode);
            using var doneJson = JsonDocument.Parse(await doneResponse.Content.ReadAsStringAsync());
            var doneRoot = doneJson.RootElement;
            Assert.False(doneRoot.GetProperty("moving").GetBoolean());
            var doneMembers = doneRoot.GetProperty("members").EnumerateArray().ToArray();
            var duplicateMember = Assert.Single(doneMembers, item => item.GetProperty("id").GetGuid() == duplicateStagedId);
            Assert.Equal(JsonValueKind.Null, duplicateMember.GetProperty("label").ValueKind);
            var addedMember = Assert.Single(doneMembers, item => item.GetProperty("id").GetGuid() == secondStagedId);
            Assert.Equal(OperatorLabels.Upload.StateAdded, addedMember.GetProperty("label").GetString());
            Assert.Equal("is-done", addedMember.GetProperty("tone").GetString());
        }
        Assert.Equal(0, counter.CountContaining("CaseImageFilings"));
    }

    private static async Task<int> CountLoadStatementsAsync(params string[] fileNames)
    {
        var counter = new SqlStatementCounter();
        using var factory = new IntakeWebApplicationFactory(
            "Development",
            true,
            recognitionEngine: new FakeVrmRecognitionEngine(),
            commandInterceptor: counter);
        using var client = IntakeWebDriver.CreateClient(factory);
        var groupId = await FinishUploadAsync(factory, client, [.. fileNames.Select(Photograph)]);
        await using var scope = factory.Services.CreateAsyncScope();

        counter.Reset();
        var state = await LoadStateAsync(scope.ServiceProvider, new OneMemberWorking(Guid.Empty), groupId);
        var statements = counter.Count;

        Assert.Equal(fileNames.Length, state.Members.Count);
        Assert.All(state.Members, member =>
        {
            Assert.Equal(QueuedIntakeStatusKind.Complete, member.Status?.Status);
            Assert.Equal(member.Status!.ProcessedReceiptId, member.Receipt?.Id);
        });
        return statements;
    }

    private static async Task<int> CountFinishedLoadStatementsAsync(
        string? registrationRead,
        bool hasCase,
        UploadOutcomeKind? expected,
        params string[] fileNames)
    {
        var counter = new SqlStatementCounter();
        using var factory = new IntakeWebApplicationFactory(
            "Development",
            true,
            recognitionEngine: new FakeVrmRecognitionEngine(registrationRead),
            commandInterceptor: counter);
        using var client = IntakeWebDriver.CreateClient(factory);
        if (hasCase)
        {
            await ImageIntakeTestData.SeedInstructionCaseAsync(factory, client, "AB12 CDE", "GROUP-READS-01");
        }
        var groupId = await FinishUploadAsync(factory, client, [.. fileNames.Select(Photograph)]);
        await using var scope = factory.Services.CreateAsyncScope();
        var outcomes = scope.ServiceProvider.GetRequiredService<IUploadOutcomeQueries>();

        counter.Reset();
        var state = await LoadStateAsync(scope.ServiceProvider, outcomes, groupId);
        var statements = counter.Count;

        Assert.Equal(fileNames.Length, state.Members.Count);
        await AssertEachFileReadsAsAloneAsync(outcomes, state, groupId, expected);
        return statements;
    }

    /// <summary>
    /// Each file's outcome is the one it has read alone, apart from the
    /// suggestions the upload offers itself.
    /// </summary>
    private static async Task AssertEachFileReadsAsAloneAsync(
        IUploadOutcomeQueries outcomes,
        UploadGroupState state,
        Guid groupId,
        UploadOutcomeKind? expected)
    {
        var actor = ActionActor.Staff(Guid.NewGuid(), [StaffRole.User]);
        foreach (var member in state.Members)
        {
            var together = Assert.IsType<UploadOutcomeView>(member.Outcome);
            var alone = await outcomes.BuildAsync(member.Status!, member.Receipt, groupId, actor);
            Assert.Equal(WithoutSuggestions(alone), WithoutSuggestions(together));
            if (expected is { } kind)
            {
                Assert.Equal(kind, together.Kind);
            }
        }
    }

    private static UploadOutcomeView WithoutSuggestions(UploadOutcomeView view) =>
        view with { Attach = view.Attach is { } attach ? attach with { Suggestions = null } : null };

    private static async Task<Guid> FinishUploadAsync(
        IntakeWebApplicationFactory factory,
        HttpClient client,
        (string Name, string MediaType, byte[] Bytes)[] files)
    {
        var (upload, groupId) = await UploadFilesAsync(client, files);
        await IntakeWebDriver.ProcessQueuedAsync(factory, upload);
        await using var scope = factory.Services.CreateAsyncScope();
        await IntakeWebDriver.ReconcileGroupedImageIntakeAsync(scope.ServiceProvider);
        return groupId;
    }

    private static async Task<UploadGroupState> LoadStateAsync(
        IServiceProvider services, IUploadOutcomeQueries outcomes, Guid groupId) =>
        Assert.IsType<UploadGroupState>(await UploadGroupState.LoadAsync(
            services.GetRequiredService<IIntakeSubmissionGroupStore>(),
            services.GetRequiredService<IQueuedIntakeStatusQueries>(),
            services.GetRequiredService<IGetIntake>(),
            outcomes,
            groupId,
            ActionActor.Staff(Guid.NewGuid(), [StaffRole.User]),
            CancellationToken.None));

    private static string StatusAddress(Guid groupId) => $"/Upload/Group/{groupId:D}?handler=Status";

    private static Task<(UploadResult Upload, Guid GroupId)> UploadTwoImagesAsync(HttpClient client) =>
        UploadImagesAsync(client, "overview.png", "close-up.png");

    private static (string Name, string MediaType, byte[] Bytes) Photograph(string fileName) =>
        (fileName, "image/png", Convert.FromBase64String(MultiFormatFixture.TinyPngBase64));

    private static Task<(UploadResult Upload, Guid GroupId)> UploadImagesAsync(
        HttpClient client,
        params string[] fileNames) =>
        UploadFilesAsync(client, [.. fileNames.Select(Photograph)]);

    private static async Task<(UploadResult Upload, Guid GroupId)> UploadFilesAsync(
        HttpClient client,
        (string Name, string MediaType, byte[] Bytes)[] files)
    {
        var form = await IntakeWebDriver.GetUploadFormTokensAsync(client);
        var upload = await IntakeWebDriver.PostUploadManyAsync(
            client,
            form.AntiforgeryToken,
            form.ExternalReceiptToken,
            files);
        Assert.Equal(HttpStatusCode.Redirect, upload.StatusCode);
        return (upload, Guid.Parse(upload.Location!.OriginalString.Split('/').Last()));
    }

    private static async Task<StatusAnswer> GetStatusAsync(HttpClient client, Guid groupId)
    {
        using var response = await client.GetAsync(StatusAddress(groupId));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var answer = json.RootElement;
        var delay = answer.GetProperty("nextDelayMs");
        return new(
            answer.GetProperty("moving").GetBoolean(),
            delay.ValueKind == JsonValueKind.Null ? null : delay.GetInt32(),
            answer.GetProperty("members").EnumerateArray()
                .Select(member => member.GetProperty("state").GetString()!)
                .ToArray(),
            answer.TryGetProperty("phase", out var phaseProp) && phaseProp.ValueKind == JsonValueKind.String
                ? phaseProp.GetString()
                : null,
            answer.GetProperty("processedCount").GetInt32(),
            answer.GetProperty("retryingCount").GetInt32());
    }

    private static async Task AssertStatusEqualsThePageAsync(HttpClient client, Guid groupId, int expectedDelay)
    {
        var answer = await GetStatusAsync(client, groupId);
        Assert.True(answer.Moving);
        Assert.Equal(expectedDelay, answer.NextDelayMs);
        var page = await IntakeWebDriver.GetHtmlAsync(client, $"/Upload/Group/{groupId:D}");
        Assert.Contains($"data-auto-refresh=\"{expectedDelay}\"", page, StringComparison.Ordinal);
    }

    private sealed record StatusAnswer(
        bool Moving,
        int? NextDelayMs,
        IReadOnlyList<string> States,
        string? Phase,
        int ProcessedCount,
        int RetryingCount);

    /// <summary>One member's group-level outcome is still resolving; the rest await a staff decision.</summary>
    private sealed class OneMemberWorking(Guid workingStagedReceiptId) : IUploadOutcomeQueries
    {
        public Task<UploadOutcomeView> BuildAsync(
            QueuedIntakeStatus status,
            IntakeReceipt? receipt,
            Guid? submissionGroupId,
            ActionActor actor,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(new UploadOutcomeView(
                status.StagedReceiptId == workingStagedReceiptId
                    ? UploadOutcomeKind.Working
                    : UploadOutcomeKind.NeedsReview,
                "State",
                "Message",
                null,
                null));
    }

    /// <summary>One member reads Processing with its next attempt already scheduled.</summary>
    internal sealed class OneMemberRetryDue(
        IQueuedIntakeStatusQueries inner,
        Guid stagedReceiptId,
        DateTimeOffset dueAtUtc) : IQueuedIntakeStatusQueries
    {
        public async Task<QueuedIntakeStatus?> GetAsync(
            Guid id,
            CancellationToken cancellationToken = default)
        {
            var status = await inner.GetAsync(id, cancellationToken);
            return status is not null && id == stagedReceiptId
                ? status with { Status = QueuedIntakeStatusKind.Processing, RetryDueAtUtc = dueAtUtc }
                : status;
        }

        public Task<QueuedIntakeStatus?> FindBySourceIdentityAsync(
            IntakeSourceIdentity sourceIdentity,
            CancellationToken cancellationToken = default) =>
            inner.FindBySourceIdentityAsync(sourceIdentity, cancellationToken);

        public Task<IntakeStagedReceipt?> GetStagedReceiptAsync(
            Guid id,
            CancellationToken cancellationToken = default) =>
            inner.GetStagedReceiptAsync(id, cancellationToken);
    }
}
