using System.Net;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Pegasus.Core.Actors;
using Pegasus.Core.Cases;
using Pegasus.Core.Identity;
using Pegasus.Core.ImageIntake;
using Pegasus.Core.Intake;
using Pegasus.Core.Intake.Unidentified;
using Pegasus.Core.Operations;
using Pegasus.Core.Workflow;
using Pegasus.Infrastructure.Persistence;
using Pegasus.Web.Authentication;
using OperatorLabels = Pegasus.Web.Presentation.OperatorLabels;
using static Pegasus.IntegrationTests.CaseWebTestSupport;

namespace Pegasus.IntegrationTests;

/// <summary>
/// Administration › Logs (13 September): the Action logs and Intake log tabs, the
/// Intake log's head-line counts, filters and row drawer with Re-evaluate, Retry
/// allocation and Retry OCR — one owner (the Logs handlers), Administrators only.
/// </summary>
[Trait("Category", "SqlServer")]
public sealed class LogsWebTests
{
    private static readonly DateTimeOffset ReceivedAtUtc = new(2031, 5, 6, 9, 31, 0, TimeSpan.Zero);

    /// <summary>Logs reads in words: a stored action code becomes wording, AI and API stay initialisms, and a result takes a capital (v41 A13).</summary>
    [Theory]
    [InlineData("ai_job_failed", "AI job failed")]
    [InlineData("principal_api_credential_issued", "Principal API credential issued")]
    [InlineData("SignInFailed", "Sign in failed")]
    [InlineData(Pegasus.Web.Mcp.AutomationClientRegistry.DesktopSignInEvent, OperatorLabels.DesktopSignIn.SignedInAction)]
    [InlineData(Pegasus.Web.Mcp.AutomationClientRegistry.DesktopSignInRefusedEvent, OperatorLabels.DesktopSignIn.RefusedAction)]
    public void AnActionCodeReadsAsWords(string code, string expected) =>
        Assert.Equal(expected, OperatorLabels.ActionLogAction(code));

    [Fact]
    public void WhatsAppSendActionUsesVehicleImagesInTheActionLog()
    {
        var label = OperatorLabels.ActionLogAction("whatsapp_message_sent_to_vehicle_images");
        Assert.Contains("vehicle images", label, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("intake", label, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task ATimeoutShowsTheExistingUnavailableNoticeAndKeepsTheFilters()
    {
        var logs = new ActionLogTestLogger();
        using var baseFactory = IntakeWebApplicationFactory.WithoutDatabase();
        using var factory = baseFactory.WithWebHostBuilder(builder => builder.ConfigureServices(services =>
        {
            services.RemoveAll<IActionLogQueries>();
            services.AddSingleton<IActionLogQueries, TimedOutActionLogQueries>();
            services.AddSingleton<ILogger<Pegasus.Web.Pages.Administration.LogsModel>>(logs);
        }));
        using var client = CreateClient(factory);
        var actor = DevelopmentOfflineIdentity.AdministratorId.ToString("D");
        using var response = await client.GetAsync($"/Administration/Logs?Actor={actor}&Search=fixture-query&page=2");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var html = await response.Content.ReadAsStringAsync();
        Assert.Contains(OperatorLabels.WorkCentre.ActivityUnavailable, html, StringComparison.Ordinal);
        Assert.Contains("value=\"fixture-query\"", html, StringComparison.Ordinal);
        Assert.Matches($"<option value=\"{actor}\" selected=\"selected\">", html);
        Assert.DoesNotContain("No actions match these filters.", html, StringComparison.Ordinal);
        Assert.DoesNotContain("aria-label=\"Action log pages\"", html, StringComparison.Ordinal);
        var entry = Assert.Single(logs.Entries);
        Assert.Equal(LogLevel.Warning, entry.Level);
        Assert.Null(entry.Exception);
        Assert.Contains("action log", entry.Message, StringComparison.Ordinal);
        Assert.Contains("TimeoutException", entry.Message, StringComparison.Ordinal);
        Assert.Contains("fixture timeout", entry.Message, StringComparison.Ordinal);
    }

    private sealed class TimedOutActionLogQueries : IActionLogQueries
    {
        public Task<ActionLogPage> ListAsync(ActionLogFilter filter, CancellationToken cancellationToken) =>
            Task.FromException<ActionLogPage>(new TimeoutException("fixture timeout"));
    }

    private sealed class ActionLogTestLogger : ILogger<Pegasus.Web.Pages.Administration.LogsModel>
    {
        public List<(LogLevel Level, string Message, Exception? Exception)> Entries { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter) => Entries.Add((logLevel, formatter(state, exception), exception));
    }

    [Fact]
    public async Task ADirectoryTimeoutKeepsTheSelectedPersonForTheNextSubmission()
    {
        using var baseFactory = IntakeWebApplicationFactory.WithoutDatabase();
        using var factory = baseFactory.WithWebHostBuilder(builder => builder.ConfigureServices(services =>
        {
            services.RemoveAll<IStaffAccountQueries>();
            services.AddSingleton<IStaffAccountQueries, TimedOutDirectory>();
        }));
        using var client = CreateClient(factory);
        var actor = DevelopmentOfflineIdentity.AdministratorId.ToString("D");
        using var response = await client.GetAsync($"/Administration/Logs?Actor={actor}&Search=fixture-query");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var html = await response.Content.ReadAsStringAsync();
        Assert.Contains(OperatorLabels.WorkCentre.ActivityUnavailable, html, StringComparison.Ordinal);
        Assert.Matches($"<input[^>]*type=\"hidden\"[^>]*name=\"Actor\"[^>]*value=\"{actor}\"", html);
        Assert.Single(Regex.Matches(html, Regex.Escape(OperatorLabels.WorkCentre.ActivityUnavailable)));
        Assert.DoesNotContain("<select id=\"actor\"", html, StringComparison.Ordinal);
        Assert.DoesNotContain("No actions match these filters.", html, StringComparison.Ordinal);
    }

    private sealed class TimedOutDirectory : IStaffAccountQueries
    {
        private readonly StubStaffAccounts inner = new(DevelopmentOfflineIdentity.AdministratorId,
            DevelopmentOfflineIdentity.UserName, StaffRole.Administrator);

        public Task<IReadOnlyDictionary<Guid, string>> ListNamesAsync(CancellationToken cancellationToken) =>
            Task.FromException<IReadOnlyDictionary<Guid, string>>(new TimeoutException("directory timeout"));

        public Task<StaffAccountQuerySlice> ListAsync(int offset, int limit, CancellationToken cancellationToken) =>
            inner.ListAsync(offset, limit, cancellationToken);

        public Task<StaffAccountSummary?> GetAsync(Guid staffId, CancellationToken cancellationToken) =>
            inner.GetAsync(staffId, cancellationToken);

        public Task<IReadOnlyList<StaffAccountSummary>> GetManyAsync(IReadOnlyCollection<Guid> staffIds, CancellationToken cancellationToken) =>
            inner.GetManyAsync(staffIds, cancellationToken);

        public Task<IReadOnlyList<SignOffEngineerProfile>> ListSignOffEngineersAsync(CancellationToken cancellationToken) =>
            inner.ListSignOffEngineersAsync(cancellationToken);

        public Task<SignOffSignature?> GetSignOffSignatureAsync(Guid staffId, CancellationToken cancellationToken) =>
            inner.GetSignOffSignatureAsync(staffId, cancellationToken);
    }

    [Theory]
    [InlineData("succeeded", "Succeeded")]
    [InlineData("Denied", "Denied")]
    public void AResultReadsWithACapitalWhateverItsStoredSpelling(string stored, string expected) =>
        Assert.Equal(expected, OperatorLabels.ActionLogResult(stored));

    [Fact]
    public async Task TheLogsPageHasBothTabsAndTheIntakeLogReadsTheRealStore()
    {
        using var factory = new IntakeWebApplicationFactory();
        using var client = IntakeWebDriver.CreateClient(factory);

        var actionLogs = await GetHtmlAsync(client, "/Administration/Logs");
        Assert.Contains("<h1>Logs</h1>", actionLogs, StringComparison.Ordinal);
        Assert.Matches("<a class=\"tab\" href=\"/Administration/Logs\" aria-current=\"page\">Action logs</a>", actionLogs);
        Assert.Contains("href=\"/Administration/Logs?tab=intake\"", actionLogs, StringComparison.Ordinal);
        Assert.Contains("compact-log-filter", actionLogs, StringComparison.Ordinal);
        // The Action logs filter names its fields as its columns are headed (v41 A24).
        foreach (var label in new[] { "Search", "Action", "Reference", "Result" })
        {
            Assert.Contains($">{label}</label>", actionLogs, StringComparison.Ordinal);
        }

        var intake = await GetHtmlAsync(client, "/Administration/Logs?tab=intake");
        Assert.Matches("aria-current=\"page\" data-logs-tab=\"intake\">Intake log</a>", intake);
        Assert.Contains("data-intake-counts", intake, StringComparison.Ordinal);
        Assert.Contains("data-failed-intake", intake, StringComparison.Ordinal);
        Assert.Contains($">{OperatorLabels.IntakeLog.FailedFiles}</span>", intake, StringComparison.Ordinal);
        Assert.Contains($">{OperatorLabels.IntakeLog.OldestFileWaiting}</span>", intake, StringComparison.Ordinal);
        Assert.Contains(">All outcomes</option>", intake, StringComparison.Ordinal);
        Assert.Contains(">Added to Case</option>", intake, StringComparison.Ordinal);
        Assert.Contains(">Could not be read</option>", intake, StringComparison.Ordinal);
        Assert.Contains(">All sources</option>", intake, StringComparison.Ordinal);
        Assert.Contains("name=\"IntakePrincipal\"", intake, StringComparison.Ordinal);
        Assert.Contains("name=\"IntakeFrom\"", intake, StringComparison.Ordinal);
        // The Intake log's filter takes the Action logs structure (v41 A24).
        Assert.Contains("compact-log-filter", intake, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TheIntakeLogListsRowsOpensTheDrawerAndRunsItsThreeActions()
    {
        var log = new RecordingIntakeLog();
        using var baseFactory = IntakeWebApplicationFactory.WithoutDatabase();
        using var factory = Configure(baseFactory, log);
        using var client = CreateClient(factory);

        var list = await GetHtmlAsync(client, "/Administration/Logs?tab=intake&IntakeOutcome=ProcessingFailed");
        Assert.Equal(IntakeLogOutcome.ProcessingFailed, log.LastFilter?.Outcome);
        Assert.Contains($"data-intake-row=\"{log.ReceiptId:D}\"", list, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("<span class=\"metric-value\" data-failed-intake>3</span>", list, StringComparison.Ordinal);
        Assert.Contains("Processing failed", list, StringComparison.Ordinal);
        Assert.Contains("desk@collisionengineers.co.uk", list, StringComparison.Ordinal);
        // Razor encodes the middle dot in an expression.
        Assert.Contains("2 processing &#xB7; 3 allocation", list, StringComparison.Ordinal);
        Assert.Contains($"href=\"/Received/{log.ReceiptId:D}/Source\"", list, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("data-intake-drawer", list, StringComparison.Ordinal);

        var drawerRoute = $"/Administration/Logs?tab=intake&Receipt={log.ReceiptId:D}";
        var drawer = await GetHtmlAsync(client, drawerRoute);
        Assert.Contains($"data-intake-drawer=\"{log.ReceiptId:D}\"", drawer, StringComparison.OrdinalIgnoreCase);
        // The row opens in the shared dialog frame with the one close (v41 A24).
        Assert.Contains("data-dialog=\"intake-drawer\" data-dialog-open-on-load=\"true\"", drawer, StringComparison.Ordinal);
        Assert.Contains("class=\"dialog-close\"", drawer, StringComparison.Ordinal);
        Assert.Contains("Retained original", drawer, StringComparison.Ordinal);
        Assert.Contains("Processing evidence", drawer, StringComparison.Ordinal);
        Assert.Contains("AB12CDE", drawer, StringComparison.Ordinal);
        Assert.Contains("The PDF text layer was empty.", drawer, StringComparison.Ordinal);
        Assert.Contains("data-intake-action=\"reevaluate\"", drawer, StringComparison.Ordinal);
        Assert.Contains("data-intake-action=\"retry-allocation\"", drawer, StringComparison.Ordinal);
        Assert.Contains("data-intake-action=\"retry-ocr\"", drawer, StringComparison.Ordinal);

        var token = Input(drawer, "__RequestVerificationToken");
        var reevaluate = ActionForm(drawer, "reevaluate");
        using (var response = await client.PostAsync(
            "/Administration/Logs?handler=ReevaluateIntake",
            new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["__RequestVerificationToken"] = token,
                ["receiptId"] = log.ReceiptId.ToString("D"),
                ["expectedVersion"] = Input(reevaluate, "expectedVersion"),
                ["operationKey"] = Input(reevaluate, "operationKey"),
                ["reason"] = "The sender re-sent a readable copy.",
                ["returnUrl"] = Input(reevaluate, "returnUrl")
            })))
        {
            Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
            Assert.Equal(drawerRoute, response.Headers.Location?.OriginalString, ignoreCase: true);
        }
        var reevaluation = Assert.Single(log.Reevaluations);
        Assert.Equal(log.ReceiptId, reevaluation.ReceiptId);
        Assert.Equal(7, reevaluation.ExpectedVersion);
        Assert.Equal("The sender re-sent a readable copy.", reevaluation.Reason);
        Assert.Equal(ActorKind.Staff, reevaluation.Actor.Kind);

        // Open message sits beside Open file when the row carries its message.
        Assert.Contains($"href=\"/Inbox?open={log.MessageId:D}\" data-intake-open-message", drawer, StringComparison.OrdinalIgnoreCase);

        // Retry OCR is its own Core command with a reason, not a re-evaluation.
        var ocr = ActionForm(drawer, "retry-ocr");
        Assert.Contains("name=\"reason\"", ocr, StringComparison.Ordinal);
        using (var response = await client.PostAsync(
            "/Administration/Logs?handler=RetryIntakeOcr",
            new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["__RequestVerificationToken"] = token,
                ["receiptId"] = log.ReceiptId.ToString("D"),
                ["expectedVersion"] = Input(ocr, "expectedVersion"),
                ["operationKey"] = Input(ocr, "operationKey"),
                ["reason"] = "The OCR provider was unavailable.",
                ["returnUrl"] = Input(ocr, "returnUrl")
            })))
        {
            Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        }
        var ocrRetry = Assert.Single(log.OcrRetries);
        Assert.Equal("The OCR provider was unavailable.", ocrRetry.Reason);
        Assert.Equal(7, ocrRetry.ExpectedVersion);
        Assert.Single(log.Reevaluations);

        var allocation = ActionForm(drawer, "retry-allocation");
        using (var response = await client.PostAsync(
            "/Administration/Logs?handler=RetryIntakeAllocation",
            new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["__RequestVerificationToken"] = token,
                ["receiptId"] = log.ReceiptId.ToString("D"),
                ["expectedVersion"] = Input(allocation, "expectedVersion"),
                ["expectedAttemptId"] = Input(allocation, "expectedAttemptId"),
                ["operationKey"] = Input(allocation, "operationKey"),
                ["reason"] = "The principal code was corrected.",
                ["returnUrl"] = Input(allocation, "returnUrl")
            })))
        {
            Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        }
        var retry = Assert.Single(log.AllocationRetries);
        Assert.Equal(log.AttemptId, retry.ExpectedCurrentAttemptId);
        Assert.Equal("The principal code was corrected.", retry.Reason);

        // A reason is required; nothing is sent without one.
        using (var refused = await client.PostAsync(
            "/Administration/Logs?handler=ReevaluateIntake",
            new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["__RequestVerificationToken"] = token,
                ["receiptId"] = log.ReceiptId.ToString("D"),
                ["expectedVersion"] = "7",
                ["operationKey"] = Guid.NewGuid().ToString("N"),
                ["reason"] = " "
            })))
        {
            Assert.Equal(HttpStatusCode.Redirect, refused.StatusCode);
        }
        Assert.Single(log.Reevaluations);

        // Retry OCR without a reason sends nothing either.
        using (var refusedOcr = await client.PostAsync(
            "/Administration/Logs?handler=RetryIntakeOcr",
            new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["__RequestVerificationToken"] = token,
                ["receiptId"] = log.ReceiptId.ToString("D"),
                ["expectedVersion"] = "7",
                ["operationKey"] = Guid.NewGuid().ToString("N")
            })))
        {
            Assert.Equal(HttpStatusCode.Redirect, refusedOcr.StatusCode);
        }
        Assert.Single(log.OcrRetries);
    }

    /// <summary>
    /// Retry OCR and Re-evaluate posted from the drawer run through the real
    /// Core and store: each records one action
    /// with its reason and the Administrator, the drawer stops offering a
    /// queued OCR retry, and a refusal shows the page's words.
    /// </summary>
    [Fact]
    public async Task TheIntakeLogActionsRunThroughTheRealCoreAndStore()
    {
        using var factory = new IntakeWebApplicationFactory();
        using var client = IntakeWebDriver.CreateClient(factory);
        var upload = await IntakeWebDriver.UploadAndProcessAsync(
            factory,
            client,
            "scan.png",
            "image/png",
            Convert.FromBase64String(MultiFormatFixture.TinyPngBase64),
            Guid.NewGuid().ToString("N"));
        var receiptId = IntakeWebDriver.ReceiptId(upload);
        Guid operationId;
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            operationId = await IntakeOcrRetryPersistenceTests.SeedFailedOcrAttemptAsync(
                scope.ServiceProvider, receiptId, DateTimeOffset.UtcNow.AddMinutes(-5));
        }

        var drawer = await GetHtmlAsync(client, $"/Administration/Logs?tab=intake&Receipt={receiptId:D}");
        drawer = await PostIntakeActionAsync(
            client, drawer, "RetryIntakeOcr", ActionForm(drawer, "retry-ocr"), "The OCR provider was unavailable.");
        Assert.Contains("OCR will be retried.", drawer, StringComparison.Ordinal);
        Assert.DoesNotContain("data-intake-action=\"retry-ocr\"", drawer, StringComparison.Ordinal);
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            await using var context = await scope.ServiceProvider
                .GetRequiredService<IDbContextFactory<PegasusDbContext>>()
                .CreateDbContextAsync();
            var work = await context.Set<ExternalWorkItemEntity>().AsNoTracking().SingleAsync(item => item.Id == operationId);
            Assert.Equal(ExternalWorkStatePersistence.Pending, work.State);
            Assert.Equal(0, work.AttemptCount);
            var recorded = Assert.Single(await HistoryAsync(context, receiptId, "intake_ocr_retry_queued"));
            Assert.Equal("The OCR provider was unavailable.", recorded.Reason);
            Assert.Equal(DevelopmentOfflineIdentity.AdministratorId.ToString("D"), recorded.ActorSubjectId);
        }

        // Retry OCR again, at the drawer's current version with a new key: the
        // store refuses it, in the page's own sentence for it (#1566).
        var current = ActionForm(drawer, "reevaluate");
        drawer = await PostIntakeActionAsync(
            client, drawer, "RetryIntakeOcr", current, "Again.",
            operationKey: Guid.NewGuid().ToString("N"));
        AssertDangerNotice(drawer, OperatorLabels.IntakeLog.OcrRetryNeedsFailure);

        var reevaluate = ActionForm(drawer, "reevaluate");
        var earlierVersion = Input(reevaluate, "expectedVersion");
        drawer = await PostIntakeActionAsync(
            client, drawer, "ReevaluateIntake", reevaluate, "The sender re-sent a readable copy.");
        Assert.Contains("Re-evaluation with current policy was queued.", drawer, StringComparison.Ordinal);

        // A repeat with a new key and the version it was read at is refused.
        drawer = await PostIntakeActionAsync(
            client, drawer, "ReevaluateIntake", ActionForm(drawer, "reevaluate"), "Once more.",
            expectedVersion: earlierVersion,
            operationKey: Guid.NewGuid().ToString("N"));
        Assert.Contains(
            "<div class=\"notice notice--danger\" role=\"alert\"><span>The received item changed. Reload it before trying again.</span></div>",
            drawer,
            StringComparison.Ordinal);
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            await using var context = await scope.ServiceProvider
                .GetRequiredService<IDbContextFactory<PegasusDbContext>>()
                .CreateDbContextAsync();
            var recorded = Assert.Single(await HistoryAsync(context, receiptId, "intake_reevaluation_queued"));
            Assert.Equal("The sender re-sent a readable copy.", recorded.Reason);
            Assert.Equal(DevelopmentOfflineIdentity.AdministratorId.ToString("D"), recorded.ActorSubjectId);
            Assert.Single(await HistoryAsync(context, receiptId, "intake_ocr_retry_queued"));
        }
    }

    /// <summary>
    /// Retry allocation posted from the drawer on the real Core and store: with
    /// the Principal absent it shows why and creates nothing; once the
    /// Principal exists it creates the Case once.
    /// </summary>
    [Fact]
    public async Task RetryAllocationFromTheIntakeLogCreatesTheCaseOnceAndAFailedRetryShowsItsReason()
    {
        using var factory = new IntakeWebApplicationFactory();
        using var client = IntakeWebDriver.CreateClient(factory);
        var receipt = await AllocationTestData.StoreDefinitiveReceiptAsync(
            factory.Services,
            CaseType.Inspection,
            "RECOVER");
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var first = await scope.ServiceProvider.GetRequiredService<IAllocateIntake>()
                .AttemptAutomaticAsync(scope.ServiceProvider, receipt.Id, Guid.NewGuid());
            Assert.Equal(IntakeAllocationProjectionStatus.FailedRecoverable, first?.State.Status);
        }

        var drawerRoute = $"/Administration/Logs?tab=intake&Receipt={receipt.Id:D}";
        var drawer = await GetHtmlAsync(client, drawerRoute);
        drawer = await PostIntakeActionAsync(
            client, drawer, "RetryIntakeAllocation", ActionForm(drawer, "retry-allocation"), "Retry before correction.");
        Assert.Contains("<div class=\"notice notice--danger\" role=\"alert\">", drawer, StringComparison.Ordinal);
        Assert.Equal(0, await AllocationTestData.CountAsync(factory.Services, "Cases"));

        await AllocationTestData.SeedPrincipalAsync(factory.Services, "RECOVER");
        drawer = await GetHtmlAsync(client, drawerRoute);
        drawer = await PostIntakeActionAsync(
            client, drawer, "RetryIntakeAllocation", ActionForm(drawer, "retry-allocation"), "The principal was added.");
        Assert.Contains("Allocation was retried and the case was created.", drawer, StringComparison.Ordinal);
        Assert.Equal(1, await AllocationTestData.CountAsync(factory.Services, "Cases"));
        Assert.Equal(1, await AllocationTestData.CountAsync(factory.Services, "CaseIntakeLinks"));
    }

    /// <summary>
    /// Re-evaluate on the real Core and store (#1566): the form is checked
    /// before anything else, so a blank key or a negative version reads as an
    /// expired form; an over-long reason, a file already being evaluated, a
    /// retained file that no longer matches and a closed Unidentified item each
    /// read the page's own sentence, never the store's, and never a
    /// server error. Nothing is recorded, and a closed Unidentified item is not
    /// offered Re-evaluate.
    /// </summary>
    [Fact]
    public async Task ReevaluateRefusalsOnTheRealStoreReadThePagesWordsAndRecordNothing()
    {
        using var factory = new IntakeWebApplicationFactory(
            "Development",
            true,
            recognitionEngine: new FakeVrmRecognitionEngine());
        using var client = IntakeWebDriver.CreateClient(factory);
        var upload = await IntakeWebDriver.UploadAndProcessAsync(
            factory,
            client,
            "scan.png",
            "image/png",
            Convert.FromBase64String(MultiFormatFixture.TinyPngBase64),
            Guid.NewGuid().ToString("N"));
        var receiptId = IntakeWebDriver.ReceiptId(upload);
        var drawerRoute = $"/Administration/Logs?tab=intake&Receipt={receiptId:D}";
        var drawer = await GetHtmlAsync(client, drawerRoute);
        var reevaluate = ActionForm(drawer, "reevaluate");

        var page = await PostIntakeActionAsync(
            client, drawer, "ReevaluateIntake", reevaluate, "Re-read the image.", operationKey: string.Empty);
        AssertDangerNotice(page, OperatorLabels.IntakeLog.Expired);
        page = await PostIntakeActionAsync(
            client, drawer, "ReevaluateIntake", reevaluate, "Re-read the image.", expectedVersion: "-1");
        AssertDangerNotice(page, OperatorLabels.IntakeLog.Expired);
        page = await PostIntakeActionAsync(
            client, drawer, "ReevaluateIntake", reevaluate, new string('r', 501));
        AssertDangerNotice(page, OperatorLabels.IntakeLog.ReasonTooLong);

        // Already being evaluated: the store refuses, in the page's words.
        await ChangeEvaluationWorkAsync(factory, receiptId, work =>
        {
            work.State = "processing";
            work.LeaseExpiresAtUtc = IntakeWebApplicationFactory.FixedUtcNow.AddHours(1);
        });
        page = await PostIntakeActionAsync(
            client, drawer, "ReevaluateIntake", reevaluate, "Re-read the image.",
            operationKey: Guid.NewGuid().ToString("N"));
        AssertDangerNotice(page, OperatorLabels.IntakeLog.AlreadyReevaluating);
        Assert.DoesNotContain("intake receipt", page, StringComparison.OrdinalIgnoreCase);

        // The retained source no longer matches the evaluation work: refused, not a 500.
        await ChangeEvaluationWorkAsync(factory, receiptId, work =>
        {
            work.State = "completed";
            work.LeaseExpiresAtUtc = null;
            work.StagedReceipt.SourceLength += 1;
        });
        page = await PostIntakeActionAsync(
            client, drawer, "ReevaluateIntake", reevaluate, "Re-read the image.",
            operationKey: Guid.NewGuid().ToString("N"));
        AssertDangerNotice(page, OperatorLabels.IntakeLog.RetainedFileMismatch);

        await using (var scope = factory.Services.CreateAsyncScope())
        {
            await using var context = await scope.ServiceProvider
                .GetRequiredService<IDbContextFactory<PegasusDbContext>>()
                .CreateDbContextAsync();
            Assert.Empty(await HistoryAsync(context, receiptId, "intake_reevaluation_queued"));

            var unidentified = await context.UnidentifiedItems.SingleAsync(item => item.OriginId == receiptId);
            unidentified.State = nameof(UnidentifiedState.Resolved);
            unidentified.ResolutionTargetKind = nameof(UnidentifiedResolutionTargetKind.Closed);
            await context.SaveChangesAsync();
        }

        // The form read before the item closed is refused in its own sentence.
        page = await PostIntakeActionAsync(
            client, drawer, "ReevaluateIntake", reevaluate, "Re-read the image.",
            operationKey: Guid.NewGuid().ToString("N"));
        AssertDangerNotice(page, OperatorLabels.IntakeLog.UnidentifiedClosed);

        drawer = await GetHtmlAsync(client, drawerRoute);
        Assert.Contains($"data-intake-drawer=\"{receiptId:D}\"", drawer, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("data-intake-action=\"reevaluate\"", drawer, StringComparison.Ordinal);
    }

    /// <summary>
    /// A receipt stored with no evaluation work is refused Re-evaluate in the
    /// page's sentence for it rather than a server error; once it has become a
    /// Case the drawer no longer offers Re-evaluate, and a form read before is
    /// refused in the Case sentence (#1566).
    /// </summary>
    [Fact]
    public async Task AReceiptThatBecameACaseIsNotOfferedReevaluate()
    {
        using var factory = new IntakeWebApplicationFactory();
        using var client = IntakeWebDriver.CreateClient(factory);
        var principal = $"L{Guid.NewGuid():N}"[..12].ToUpperInvariant();
        var receipt = await AllocationTestData.StoreDefinitiveReceiptAsync(
            factory.Services,
            CaseType.Inspection,
            principal);
        var drawerRoute = $"/Administration/Logs?tab=intake&Receipt={receipt.Id:D}";
        var drawer = await GetHtmlAsync(client, drawerRoute);
        var reevaluate = ActionForm(drawer, "reevaluate");
        var page = await PostIntakeActionAsync(
            client, drawer, "ReevaluateIntake", reevaluate, "Re-read the instruction.");
        AssertDangerNotice(page, OperatorLabels.IntakeLog.NeverEvaluated);

        await AllocationTestData.SeedPrincipalAsync(factory.Services, principal);
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var result = await scope.ServiceProvider.GetRequiredService<IAllocateIntake>()
                .AttemptAutomaticAsync(scope.ServiceProvider, receipt.Id, Guid.NewGuid());
            Assert.Equal(IntakeAllocationProjectionStatus.Succeeded, result?.State.Status);
        }
        Assert.Equal(1, await AllocationTestData.CountAsync(factory.Services, "CaseIntakeLinks"));

        // The form read before the Case existed, at the receipt's current
        // version, is refused in its own sentence.
        long currentVersion;
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            await using var context = await scope.ServiceProvider
                .GetRequiredService<IDbContextFactory<PegasusDbContext>>()
                .CreateDbContextAsync();
            currentVersion = (await context.IntakeReceipts.AsNoTracking().SingleAsync(item => item.Id == receipt.Id)).Version;
        }
        page = await PostIntakeActionAsync(
            client, drawer, "ReevaluateIntake", reevaluate, "Re-read the instruction.",
            expectedVersion: currentVersion.ToString(System.Globalization.CultureInfo.InvariantCulture),
            operationKey: Guid.NewGuid().ToString("N"));
        AssertDangerNotice(page, OperatorLabels.IntakeLog.BecameCase);

        drawer = await GetHtmlAsync(client, drawerRoute);
        Assert.Contains($"data-intake-drawer=\"{receipt.Id:D}\"", drawer, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("data-intake-action=\"reevaluate\"", drawer, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AStaleDrawerRetryOnASystemLinkedFileReturnsToTheDrawerWithTheNeutralSentence()
    {
        using var factory = new IntakeWebApplicationFactory();
        using var client = IntakeWebDriver.CreateClient(factory);
        var (failed, _, otherCaseId) = await QdosAllocationRecoveryTests.FailedBesideACaseAsync(
            factory.Services, "LOGSTALE");
        var drawerRoute = $"/Administration/Logs?tab=intake&Receipt={failed.Id:D}";
        var drawer = await GetHtmlAsync(client, drawerRoute);
        var retry = ActionForm(drawer, "retry-allocation");

        // The drawer was read before the association; the system made it.
        await QdosAllocationRecoveryTests.AssociateAsync(
            factory.Services, failed.Id, otherCaseId, isActive: true, ActorKind.SystemWorker);
        var page = await PostIntakeActionAsync(
            client, drawer, "RetryIntakeAllocation", retry, "Retry from the old drawer.");

        AssertDangerNotice(page, OperatorLabels.IntakeLog.AlreadyHasCase);
        Assert.Equal(1, await AllocationTestData.CountAsync(factory.Services, "Cases"));
    }

    [Fact]
    public async Task DirectUploadsLinkedMailMergedImagesAndClosedGroupsReadCorrectlyInTheIntakeLog()
    {
        using var factory = new IntakeWebApplicationFactory(
            "Development",
            true,
            recognitionEngine: new FakeVrmRecognitionEngine());
        using var client = IntakeWebDriver.CreateClient(factory);

        var seedReceipt = await AllocationTestData.StoreDefinitiveReceiptAsync(
            factory.Services,
            CaseType.Inspection,
            "QDOS31011");
        var caseId = await ImageIntakeTestData.SeedCaseAsync(
            factory.Services,
            seedReceipt.Id,
            "QDOS31011",
            nameof(CaseLifecycleState.Review));
        var otherReceipt = await AllocationTestData.StoreDefinitiveReceiptAsync(
            factory.Services,
            CaseType.Inspection,
            "QDOS31012");
        var otherCaseId = await ImageIntakeTestData.SeedCaseAsync(
            factory.Services,
            otherReceipt.Id,
            "QDOS31012",
            nameof(CaseLifecycleState.Review));

        // 1. Direct declared uploads (Add evidence): valid image + corrupt PDF (reader failure).
        var pngBytes = Convert.FromBase64String(MultiFormatFixture.TinyPngBase64);
        var declaredPhoto = await IntakeWebDriver.ProcessQueuedAsync(
            factory,
            await IntakeWebDriver.UploadAsync(
                client, "direct-photo.png", "image/png", pngBytes, declaredCaseId: caseId));
        var declaredPhotoId = IntakeWebDriver.ReceiptId(declaredPhoto);
        var declaredCorrupt = await IntakeWebDriver.ProcessQueuedAsync(
            factory,
            await IntakeWebDriver.UploadAsync(
                client, "corrupt-evidence.pdf", "application/pdf", "%PDF-not-valid"u8.ToArray(), declaredCaseId: caseId));
        var declaredCorruptId = IntakeWebDriver.ReceiptId(declaredCorrupt);

        // 2. E-mail linked to an existing Case.
        var linkedMailId = await MailboxIntakeTestData.SubmitAndProcessAsync(
            factory.Services,
            "linked-mail.png",
            "image/png",
            pngBytes);
        await MailboxIntakeTestData.LinkReceiptAsync(factory.Services, linkedMailId, caseId);

        // 3. Allocation-only, superseded allocation, reversed link, and relinked receipt.
        // Distinct bytes per upload so duplicate-upload settlement does not discard them against direct-photo.png.
        var allocationOnly = await IntakeWebDriver.UploadAndProcessAsync(
            factory, client, "alloc-only.png", "image/png", [.. pngBytes, 1], Guid.NewGuid().ToString("N"));
        var allocationOnlyId = IntakeWebDriver.ReceiptId(allocationOnly);
        var superseded = await IntakeWebDriver.UploadAndProcessAsync(
            factory, client, "alloc-superseded.png", "image/png", [.. pngBytes, 2], Guid.NewGuid().ToString("N"));
        var supersededId = IntakeWebDriver.ReceiptId(superseded);
        var reversed = await IntakeWebDriver.UploadAndProcessAsync(
            factory, client, "alloc-reversed.png", "image/png", [.. pngBytes, 3], Guid.NewGuid().ToString("N"));
        var reversedId = IntakeWebDriver.ReceiptId(reversed);
        var relinked = await IntakeWebDriver.UploadAndProcessAsync(
            factory, client, "alloc-relinked.png", "image/png", [.. pngBytes, 4], Guid.NewGuid().ToString("N"));
        var relinkedId = IntakeWebDriver.ReceiptId(relinked);

        await using (var scope = factory.Services.CreateAsyncScope())
        {
            await using var context = await scope.ServiceProvider
                .GetRequiredService<IDbContextFactory<PegasusDbContext>>()
                .CreateDbContextAsync();
            await context.Database.ExecuteSqlInterpolatedAsync(
                $"INSERT INTO IntakeAllocationAttempts (Id, IntakeReceiptId, AttemptNumber, Kind, Status, ExpectedReceiptVersion, CaseType, PrincipalCode, InstructionComplete, ImagesComplete, ActorKind, ActorSubjectId, ActorRolesJson, OperationKey, CommandHash, Reason, StartedAtUtc, CompletedAtUtc, CaseId, CaseReference) VALUES ({Guid.NewGuid()}, {allocationOnlyId}, {1L}, {"automatic"}, {"succeeded"}, {0L}, {"inspection"}, {"QDOS31011"}, {true}, {false}, {"Automation"}, {"intake-processing"}, {"[]"}, {$"log-alloc-only:{allocationOnlyId:N}"}, {new string('A', 64)}, {"Succeeded allocation."}, {ReceivedAtUtc}, {ReceivedAtUtc}, {caseId}, {"QDOS31011"})");
            await context.Database.ExecuteSqlInterpolatedAsync(
                $"INSERT INTO IntakeAllocationAttempts (Id, IntakeReceiptId, AttemptNumber, Kind, Status, ExpectedReceiptVersion, CaseType, PrincipalCode, InstructionComplete, ImagesComplete, ActorKind, ActorSubjectId, ActorRolesJson, OperationKey, CommandHash, Reason, StartedAtUtc, CompletedAtUtc, CaseId, CaseReference) VALUES ({Guid.NewGuid()}, {supersededId}, {1L}, {"automatic"}, {"succeeded"}, {0L}, {"inspection"}, {"QDOS31011"}, {true}, {false}, {"Automation"}, {"intake-processing"}, {"[]"}, {$"log-sup-1:{supersededId:N}"}, {new string('B', 64)}, {"Earlier succeeded."}, {ReceivedAtUtc}, {ReceivedAtUtc}, {caseId}, {"QDOS31011"})");
            await context.Database.ExecuteSqlInterpolatedAsync(
                $"INSERT INTO IntakeAllocationAttempts (Id, IntakeReceiptId, AttemptNumber, Kind, Status, ExpectedReceiptVersion, CaseType, PrincipalCode, InstructionComplete, ImagesComplete, ActorKind, ActorSubjectId, ActorRolesJson, OperationKey, CommandHash, Reason, StartedAtUtc, CompletedAtUtc, RecoveryDisposition) VALUES ({Guid.NewGuid()}, {supersededId}, {2L}, {"automatic"}, {"failed"}, {0L}, {"inspection"}, {"QDOS31011"}, {false}, {false}, {"Automation"}, {"intake-processing"}, {"[]"}, {$"log-sup-2:{supersededId:N}"}, {new string('C', 64)}, {"Later failed."}, {ReceivedAtUtc}, {ReceivedAtUtc}, {"retry_after_correction"})");
            await context.Database.ExecuteSqlInterpolatedAsync(
                $"INSERT INTO IntakeAllocationAttempts (Id, IntakeReceiptId, AttemptNumber, Kind, Status, ExpectedReceiptVersion, CaseType, PrincipalCode, InstructionComplete, ImagesComplete, ActorKind, ActorSubjectId, ActorRolesJson, OperationKey, CommandHash, Reason, StartedAtUtc, CompletedAtUtc, CaseId, CaseReference) VALUES ({Guid.NewGuid()}, {reversedId}, {1L}, {"automatic"}, {"succeeded"}, {0L}, {"inspection"}, {"QDOS31011"}, {true}, {false}, {"Automation"}, {"intake-processing"}, {"[]"}, {$"log-rev:{reversedId:N}"}, {new string('D', 64)}, {"Reversed allocation."}, {ReceivedAtUtc}, {ReceivedAtUtc}, {caseId}, {"QDOS31011"})");
            context.IntakeManualAssociations.Add(new()
            {
                IntakeReceiptId = reversedId,
                CaseId = caseId,
                IsActive = false,
                Version = 1,
                LinkedAtUtc = ReceivedAtUtc,
                UnlinkedAtUtc = ReceivedAtUtc.AddMinutes(1),
                ActorKind = ActorKind.Staff.ToString(),
                ActorSubjectId = DevelopmentOfflineIdentity.AdministratorId.ToString("D"),
                ActorRolesJson = "[\"Administrator\"]",
                Reason = "Unlinked in fixture.",
                LastOperationKey = $"log-rev-unlink:{reversedId:N}"
            });
            await context.Database.ExecuteSqlInterpolatedAsync(
                $"INSERT INTO IntakeAllocationAttempts (Id, IntakeReceiptId, AttemptNumber, Kind, Status, ExpectedReceiptVersion, CaseType, PrincipalCode, InstructionComplete, ImagesComplete, ActorKind, ActorSubjectId, ActorRolesJson, OperationKey, CommandHash, Reason, StartedAtUtc, CompletedAtUtc, CaseId, CaseReference) VALUES ({Guid.NewGuid()}, {relinkedId}, {1L}, {"automatic"}, {"succeeded"}, {0L}, {"inspection"}, {"QDOS31011"}, {true}, {false}, {"Automation"}, {"intake-processing"}, {"[]"}, {$"log-relink-alloc:{relinkedId:N}"}, {new string('E', 64)}, {"Created first case."}, {ReceivedAtUtc}, {ReceivedAtUtc}, {caseId}, {"QDOS31011"})");
            context.IntakeManualAssociations.Add(new()
            {
                IntakeReceiptId = relinkedId,
                CaseId = otherCaseId,
                IsActive = true,
                Version = 2,
                LinkedAtUtc = ReceivedAtUtc.AddMinutes(2),
                ActorKind = ActorKind.Staff.ToString(),
                ActorSubjectId = DevelopmentOfflineIdentity.AdministratorId.ToString("D"),
                ActorRolesJson = "[\"Administrator\"]",
                Reason = "Relinked to second case.",
                LastOperationKey = $"log-relink-active:{relinkedId:N}"
            });
            await context.SaveChangesAsync();
        }

        // 4. Two-photograph Image intake group (origin + member #2), plus a merged Image intake.
        var form = await IntakeWebDriver.GetUploadFormTokensAsync(client);
        var groupUpload = await IntakeWebDriver.PostUploadManyAsync(
            client,
            form.AntiforgeryToken,
            form.ExternalReceiptToken,
            [("group-1.png", "image/png", [.. pngBytes, 5]), ("group-2.png", "image/png", [.. pngBytes, 6])]);
        var groupId = Guid.Parse(groupUpload.Location!.OriginalString.Split('/').Last());
        Guid[] groupMemberIds;
        ImageIntakeRecord groupImageRecord;
        Guid mergedReceiptId;
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var services = scope.ServiceProvider;
            var group = await services.GetRequiredService<IIntakeSubmissionGroupStore>().GetAsync(groupId);
            var drained = new List<Guid>();
            foreach (var member in group!.Members.OrderBy(item => item.Ordinal))
            {
                await using var drainScope = factory.Services.CreateAsyncScope();
                drained.Add((await IntakeWebDriver.DrainStagedAsync(
                    drainScope.ServiceProvider, member.StagedReceiptId)).ProcessedReceiptId);
            }
            groupMemberIds = [.. drained];
            var origin = await services.GetRequiredService<IImageIntakeOriginResolver>()
                .ResolveOriginAsync(groupMemberIds[0], CancellationToken.None);
            groupImageRecord = await services.GetRequiredService<IRegisterImageIntake>().ExecuteAsync(
                new(
                    origin!,
                    "PF66CBO",
                    ActionActor.Staff(DevelopmentOfflineIdentity.AdministratorId, [StaffRole.Administrator]),
                    $"log-group-reg:{groupId:N}",
                    "Registered group.",
                    SubmissionGroupId: groupId),
                CancellationToken.None);

            var mergedUpload = await IntakeWebDriver.UploadAndProcessAsync(
                factory, client, "merged-photo.png", "image/png", [.. pngBytes, 7], Guid.NewGuid().ToString("N"));
            mergedReceiptId = IntakeWebDriver.ReceiptId(mergedUpload);
            var mergedOrigin = await services.GetRequiredService<IImageIntakeOriginResolver>()
                .ResolveOriginAsync(mergedReceiptId, CancellationToken.None);
            var mergedRecord = await services.GetRequiredService<IRegisterImageIntake>().ExecuteAsync(
                new(
                    mergedOrigin!,
                    "MX64RKN",
                    ActionActor.Staff(DevelopmentOfflineIdentity.AdministratorId, [StaffRole.Administrator]),
                    $"log-merged-reg:{mergedReceiptId:N}",
                    "Registered before merge."),
                CancellationToken.None);
            await MailboxIntakeTestData.LinkReceiptAsync(factory.Services, mergedReceiptId, caseId);
            await using var context = await services
                .GetRequiredService<IDbContextFactory<PegasusDbContext>>()
                .CreateDbContextAsync();
            var mergedEntity = await context.ImageIntakes.SingleAsync(item => item.Id == mergedRecord.Id);
            mergedEntity.LifecycleState = EfImageIntakeStore.ToCode(ImageInitiatedCaseState.MergedIntoInstructionCase);
            mergedEntity.MergedIntoCaseId = caseId;
            mergedEntity.MergedIntoCaseReference = "QDOS31011";
            await context.SaveChangesAsync();
        }

        // Added to Case filter + Principal + Case reference search (verify each row's exact Case link).
        var addedHtml = await GetHtmlAsync(client, "/Administration/Logs?tab=intake&IntakeOutcome=AddedToCase");
        foreach (var expectedOnFirstCase in new[] { declaredPhotoId, declaredCorruptId, linkedMailId, mergedReceiptId })
        {
            var row = ExtractIntakeRow(addedHtml, expectedOnFirstCase);
            Assert.Contains("<span class=\"status status--green\">Added to Case</span>", row, StringComparison.Ordinal);
            Assert.Contains($"href=\"/Cases/{caseId:D}\">QDOS31011</a>", row, StringComparison.OrdinalIgnoreCase);
        }
        var relinkedRow = ExtractIntakeRow(addedHtml, relinkedId);
        Assert.Contains("<span class=\"status status--green\">Added to Case</span>", relinkedRow, StringComparison.Ordinal);
        Assert.Contains($"href=\"/Cases/{otherCaseId:D}\">QDOS31012</a>", relinkedRow, StringComparison.OrdinalIgnoreCase);

        var filteredByCase = await GetHtmlAsync(client, "/Administration/Logs?tab=intake&IntakeOutcome=AddedToCase&IntakePrincipal=QDOS31011&IntakeText=QDOS31011");
        Assert.Contains($"data-intake-row=\"{declaredPhotoId:D}\"", filteredByCase, StringComparison.OrdinalIgnoreCase);
        Assert.Contains($"data-intake-row=\"{declaredCorruptId:D}\"", filteredByCase, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain($"data-intake-row=\"{relinkedId:D}\"", filteredByCase, StringComparison.OrdinalIgnoreCase);

        // Corrupt declared upload retains its actual reader failure evidence in the drawer.
        string corruptFailureReason;
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var corruptReceipt = await scope.ServiceProvider.GetRequiredService<IIntakeReceiptQueries>()
                .GetAsync(declaredCorruptId, CancellationToken.None);
            Assert.NotNull(corruptReceipt);
            Assert.False(string.IsNullOrWhiteSpace(corruptReceipt.FailureReason));
            corruptFailureReason = corruptReceipt.FailureReason;
        }
        var corruptDrawer = await GetHtmlAsync(client, $"/Administration/Logs?tab=intake&Receipt={declaredCorruptId:D}");
        Assert.Contains(
            $"<li><strong>Failure</strong><span>{System.Text.Encodings.Web.HtmlEncoder.Default.Encode(corruptFailureReason)}</span></li>",
            corruptDrawer,
            StringComparison.Ordinal);

        // Case created vs Allocation failed vs No Case Found.
        var createdHtml = await GetHtmlAsync(client, "/Administration/Logs?tab=intake&IntakeOutcome=CaseCreated");
        var allocationOnlyRow = ExtractIntakeRow(createdHtml, allocationOnlyId);
        Assert.Contains($"href=\"/Cases/{caseId:D}\">QDOS31011</a>", allocationOnlyRow, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain($"data-intake-row=\"{supersededId:D}\"", createdHtml, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain($"data-intake-row=\"{reversedId:D}\"", createdHtml, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain($"data-intake-row=\"{relinkedId:D}\"", createdHtml, StringComparison.OrdinalIgnoreCase);

        var failedAllocHtml = await GetHtmlAsync(client, "/Administration/Logs?tab=intake&IntakeOutcome=AllocationFailed");
        Assert.Contains($"data-intake-row=\"{supersededId:D}\"", failedAllocHtml, StringComparison.OrdinalIgnoreCase);

        var noCaseHtml = await GetHtmlAsync(client, "/Administration/Logs?tab=intake&IntakeOutcome=NoCaseFound");
        Assert.DoesNotContain($"data-intake-row=\"{declaredPhotoId:D}\"", noCaseHtml, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain($"data-intake-row=\"{declaredCorruptId:D}\"", noCaseHtml, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain($"data-intake-row=\"{linkedMailId:D}\"", noCaseHtml, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain($"data-intake-row=\"{mergedReceiptId:D}\"", noCaseHtml, StringComparison.OrdinalIgnoreCase);

        // Recomputing Decision to NeedsSorting after permanent registration still keeps the awaiting record under Vehicle images.
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            await using var context = await scope.ServiceProvider
                .GetRequiredService<IDbContextFactory<PegasusDbContext>>()
                .CreateDbContextAsync();
            var originEntity = await context.IntakeReceipts.SingleAsync(item => item.Id == groupMemberIds[0]);
            originEntity.Decision = EfIntakeReceiptStore.ToCode(IntakeDecision.NeedsSorting);
            await context.SaveChangesAsync();
        }

        // Both members of the awaiting two-photo group appear under Vehicle images with the group's Became link.
        var vehicleImagesHtml = await GetHtmlAsync(client, "/Administration/Logs?tab=intake&IntakeOutcome=VehicleImages");
        foreach (var memberId in groupMemberIds)
        {
            var memberRow = ExtractIntakeRow(vehicleImagesHtml, memberId);
            Assert.Contains($"href=\"/VehicleImages/{groupImageRecord.Id:D}\">{groupImageRecord.ImageIntakeReference}</a>", memberRow, StringComparison.OrdinalIgnoreCase);
        }

        // Close the two-photo group and recompute origin Decision to Unsupported and member #2 to TechnicalFailure with failed work: BOTH stay Closed with closure reason and Became link.
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<IImageIntakeStore>().CloseAsync(
                new(
                    groupImageRecord.Id,
                    ActionActor.Automation("pegasus-automation"),
                    $"log-group-close:{groupImageRecord.Id:N}",
                    "Duplicate of photographs uploaded directly on the Case.",
                    groupImageRecord.LifecycleVersion),
                CancellationToken.None);
            await using var context = await scope.ServiceProvider
                .GetRequiredService<IDbContextFactory<PegasusDbContext>>()
                .CreateDbContextAsync();
            var originEntity = await context.IntakeReceipts.SingleAsync(item => item.Id == groupMemberIds[0]);
            originEntity.Decision = EfIntakeReceiptStore.ToCode(IntakeDecision.Unsupported);
            var secondMemberEntity = await context.IntakeReceipts.SingleAsync(item => item.Id == groupMemberIds[1]);
            secondMemberEntity.Decision = EfIntakeReceiptStore.ToCode(IntakeDecision.TechnicalFailure);
            var secondMemberWork = await context.IntakeWorkItems.SingleAsync(work => work.ProcessedReceiptId == groupMemberIds[1]);
            secondMemberWork.State = "failed";
            await context.SaveChangesAsync();
        }

        var closedHtml = await GetHtmlAsync(client, "/Administration/Logs?tab=intake&IntakeOutcome=Closed");
        foreach (var memberId in groupMemberIds)
        {
            var memberRow = ExtractIntakeRow(closedHtml, memberId);
            Assert.Contains("Duplicate of photographs uploaded directly on the Case.", memberRow, StringComparison.Ordinal);
            Assert.Contains($"href=\"/VehicleImages/{groupImageRecord.Id:D}\">{groupImageRecord.ImageIntakeReference}</a>", memberRow, StringComparison.OrdinalIgnoreCase);
        }
        var couldNotBeReadHtml = await GetHtmlAsync(client, "/Administration/Logs?tab=intake&IntakeOutcome=CouldNotBeRead");
        Assert.DoesNotContain($"data-intake-row=\"{groupMemberIds[0]:D}\"", couldNotBeReadHtml, StringComparison.OrdinalIgnoreCase);
        var processingFailedHtml = await GetHtmlAsync(client, "/Administration/Logs?tab=intake&IntakeOutcome=ProcessingFailed");
        Assert.DoesNotContain($"data-intake-row=\"{groupMemberIds[1]:D}\"", processingFailedHtml, StringComparison.OrdinalIgnoreCase);
        var vehicleImagesAfterClose = await GetHtmlAsync(client, "/Administration/Logs?tab=intake&IntakeOutcome=VehicleImages");
        foreach (var memberId in groupMemberIds)
        {
            Assert.DoesNotContain($"data-intake-row=\"{memberId:D}\"", vehicleImagesAfterClose, StringComparison.OrdinalIgnoreCase);
        }
    }

    private static string ExtractIntakeRow(string html, Guid receiptId)
    {
        var match = Regex.Match(
            html,
            $"<tr[^>]*data-intake-row=\"{Regex.Escape(receiptId.ToString("D"))}\"[^>]*>.*?</tr>",
            RegexOptions.Singleline | RegexOptions.IgnoreCase);
        Assert.True(match.Success, $"Expected Intake log row for receipt {receiptId:D}.");
        return match.Value;
    }

    private static void AssertDangerNotice(string html, string notice) =>
        Assert.Contains(
            $"<div class=\"notice notice--danger\" role=\"alert\"><span>{System.Text.Encodings.Web.HtmlEncoder.Default.Encode(notice)}</span></div>",
            html,
            StringComparison.Ordinal);

    /// <summary>Changes the receipt's evaluation work, found as the store finds it: by its source identity.</summary>
    private static async Task ChangeEvaluationWorkAsync(
        IntakeWebApplicationFactory factory,
        Guid receiptId,
        Action<IntakeWorkItemEntity> change)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        await using var context = await scope.ServiceProvider
            .GetRequiredService<IDbContextFactory<PegasusDbContext>>()
            .CreateDbContextAsync();
        var receipt = await context.IntakeReceipts.AsNoTracking().SingleAsync(item => item.Id == receiptId);
        var work = await context.IntakeWorkItems
            .Include(item => item.StagedReceipt)
            .SingleAsync(item =>
                item.StagedReceipt.SourceChannel == receipt.SourceChannel
                && item.StagedReceipt.ExternalReceiptToken == receipt.ExternalReceiptToken);
        change(work);
        await context.SaveChangesAsync();
    }

    /// <summary>Posts one drawer action with the drawer's own values, then reads the page it returns to.</summary>
    private static async Task<string> PostIntakeActionAsync(
        HttpClient client,
        string drawer,
        string handler,
        string form,
        string reason,
        string? expectedVersion = null,
        string? operationKey = null)
    {
        var fields = new Dictionary<string, string>
        {
            ["__RequestVerificationToken"] = Input(drawer, "__RequestVerificationToken"),
            ["receiptId"] = Input(form, "receiptId"),
            ["expectedVersion"] = expectedVersion ?? Input(form, "expectedVersion"),
            ["operationKey"] = operationKey ?? Input(form, "operationKey"),
            ["reason"] = reason,
            ["returnUrl"] = Input(form, "returnUrl")
        };
        if (form.Contains("name=\"expectedAttemptId\"", StringComparison.Ordinal))
        {
            fields["expectedAttemptId"] = Input(form, "expectedAttemptId");
        }

        using var response = await client.PostAsync(
            $"/Administration/Logs?handler={handler}", new FormUrlEncodedContent(fields));
        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        return await GetHtmlAsync(client, response.Headers.Location!.OriginalString);
    }

    /// <summary>
    /// A reversed date range is refused after the counts and before the list is
    /// read, in the page's own approved sentence, the one Action logs shows for
    /// its period, rather than Core's exception text. To exactly one day before
    /// From is refused too, which Core's own check misses because To is sent as
    /// the start of the next day.
    /// </summary>
    [Theory]
    [InlineData("2026-12-10", "2026-12-01")]
    [InlineData("2026-12-10", "2026-12-09")]
    public async Task AReversedIntakeRangeShowsThePagesOwnSentence(string from, string to)
    {
        var log = new RecordingIntakeLog();
        using var baseFactory = IntakeWebApplicationFactory.WithoutDatabase();
        using var factory = Configure(baseFactory, log);
        using var client = CreateClient(factory);

        var html = await GetHtmlAsync(
            client, $"/Administration/Logs?tab=intake&IntakeFrom={from}&IntakeTo={to}");

        Assert.Contains(OperatorLabels.IntakeLog.PeriodInvalid, html, StringComparison.Ordinal);
        // The counts still show, and the list was never asked for.
        Assert.Contains("data-failed-intake", html, StringComparison.Ordinal);
        Assert.DoesNotContain("The date range is reversed", html, StringComparison.Ordinal);
        Assert.DoesNotContain("(Parameter", html, StringComparison.Ordinal);
        Assert.Empty(log.Filters);
    }

    /// <summary>One day, or a start with no end, is a range: it lists and is not refused.</summary>
    [Fact]
    public async Task AnOrderedOrOneSidedIntakeRangeLists()
    {
        var log = new RecordingIntakeLog();
        using var baseFactory = IntakeWebApplicationFactory.WithoutDatabase();
        using var factory = Configure(baseFactory, log);
        using var client = CreateClient(factory);

        var oneDay = await GetHtmlAsync(
            client, "/Administration/Logs?tab=intake&IntakeFrom=2026-12-10&IntakeTo=2026-12-10");
        var fromOnly = await GetHtmlAsync(client, "/Administration/Logs?tab=intake&IntakeFrom=2026-12-10");

        Assert.Equal(2, log.Filters.Count);
        Assert.DoesNotContain(OperatorLabels.IntakeLog.PeriodInvalid, oneDay, StringComparison.Ordinal);
        Assert.DoesNotContain(OperatorLabels.IntakeLog.PeriodInvalid, fromOnly, StringComparison.Ordinal);
    }

    /// <summary>
    /// An over-long search text is refused in the form's own approved over-long
    /// sentence before the list is read, not in Core's exception text.
    /// </summary>
    [Fact]
    public async Task AnOverlongIntakeSearchTextIsRefusedInTheFormsOwnSentence()
    {
        var log = new RecordingIntakeLog();
        using var baseFactory = IntakeWebApplicationFactory.WithoutDatabase();
        using var factory = Configure(baseFactory, log);
        using var client = CreateClient(factory);

        var text = new string('a', IntakeLogPolicy.MaximumTextLength + 1);
        var html = await GetHtmlAsync(client, $"/Administration/Logs?tab=intake&IntakeText={text}");

        Assert.Contains(
            "The search must be 200 characters or fewer.",
            html,
            StringComparison.Ordinal);
        Assert.DoesNotContain("(Parameter", html, StringComparison.Ordinal);
        Assert.Empty(log.Filters);
    }

    private static async Task<List<IntakeMutationHistoryEntity>> HistoryAsync(
        PegasusDbContext context, Guid receiptId, string eventType) =>
        await context.IntakeMutationHistory.AsNoTracking()
            .Where(item => item.IntakeReceiptId == receiptId && item.EventType == eventType)
            .ToListAsync();

    private static WebApplicationFactory<Program> Configure(IntakeWebApplicationFactory baseFactory, RecordingIntakeLog log) =>
        baseFactory.WithWebHostBuilder(builder => builder.ConfigureServices(services =>
        {
            services.RemoveAll<IListIntakeLog>();
            services.RemoveAll<IReevaluateIntake>();
            services.RemoveAll<IRetryIntakeOcr>();
            services.RemoveAll<IAllocateIntake>();
            services.AddSingleton<IListIntakeLog>(log);
            services.AddSingleton<IReevaluateIntake>(log);
            services.AddSingleton<IRetryIntakeOcr>(log);
            services.AddSingleton<IAllocateIntake>(log);
        }));

    private static HttpClient CreateClient(WebApplicationFactory<Program> factory) =>
        factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            AllowAutoRedirect = false,
            BaseAddress = new Uri("https://localhost")
        });

    private static string ActionForm(string html, string action)
    {
        var form = Regex.Match(html, $"<form[^>]*data-intake-action=\"{action}\"[^>]*>[\\s\\S]*?</form>");
        Assert.True(form.Success, $"The {action} form was not rendered.");
        return form.Value;
    }

    private static string Input(string html, string name)
    {
        var tag = Regex.Match(html, $"<input[^>]*name=\"{Regex.Escape(name)}\"[^>]*>");
        Assert.True(tag.Success, $"The input '{name}' was not rendered.");
        return WebUtility.HtmlDecode(Regex.Match(tag.Value, "value=\"(?<value>[^\"]*)\"").Groups["value"].Value);
    }

    private sealed class RecordingIntakeLog : IListIntakeLog, IReevaluateIntake, IRetryIntakeOcr, IAllocateIntake
    {
        public Guid ReceiptId { get; } = Guid.NewGuid();
        public Guid AttemptId { get; } = Guid.NewGuid();
        public Guid MessageId { get; } = Guid.NewGuid();
        public IntakeLogFilter? LastFilter { get; private set; }
        public List<IntakeLogFilter> Filters { get; } = [];
        public List<ReevaluateIntakeRequest> Reevaluations { get; } = [];
        public List<RetryIntakeOcrRequest> OcrRetries { get; } = [];
        public List<RetryIntakeAllocationRequest> AllocationRetries { get; } = [];

        private IntakeLogRow RowFor(IntakeLogOutcome outcome) => new(
            ReceiptId,
            ReceivedAtUtc,
            new IntakeLogSource(IntakeSourceChannel.Mailbox, "desk@collisionengineers.co.uk", "nduncombe@example.invalid"),
            "57709_1_LtrtoEngineerIn.pdf",
            Guid.NewGuid(),
            outcome,
            "The PDF text layer was empty.",
            null,
            2,
            3)
        {
            MessageId = MessageId
        };

        private IntakeLogRow Row => RowFor(LastFilter?.Outcome ?? IntakeLogOutcome.ProcessingFailed);

        private IntakeReceipt Receipt => new(
            ReceiptId,
            "57709_1_LtrtoEngineerIn.pdf",
            "application/pdf",
            102_400,
            new string('A', 64),
            new IntakeSourceIdentity(IntakeSourceChannel.Mailbox, "desk-token"),
            ReceivedAtUtc,
            ReceivedAtUtc.AddMinutes(1),
            IntakeDecision.TechnicalFailure,
            "Processing could not complete.",
            [],
            [],
            null,
            [],
            "unreadable_pdf",
            "The PDF text layer was empty.",
            false,
            "pdf",
            "1",
            null,
            null,
            Version: 7);

        public Task<IntakeLogPage> ExecuteAsync(ActionActor actor, IntakeLogFilter filter, int page, CancellationToken cancellationToken)
        {
            LastFilter = filter;
            Filters.Add(filter);
            return Task.FromResult(new IntakeLogPage([Row], page, IntakeLogPolicy.PageSize, 1));
        }

        public Task<IntakeReceipt> ExecuteAsync(RetryIntakeOcrRequest request, CancellationToken cancellationToken = default)
        {
            OcrRetries.Add(request);
            return Task.FromResult(Receipt);
        }

        public Task<IntakeLogCounts> CountsAsync(ActionActor actor, CancellationToken cancellationToken) =>
            Task.FromResult(new IntakeLogCounts(3, ReceivedAtUtc));

        public Task<IntakeLogDetail?> GetAsync(ActionActor actor, Guid receiptId, CancellationToken cancellationToken) =>
            Task.FromResult<IntakeLogDetail?>(receiptId != ReceiptId ? null : new IntakeLogDetail(
                Row,
                Receipt,
                [new ImageVrmSuggestion(
                    Guid.NewGuid(), ReceiptId, Guid.NewGuid(), "key", new string('B', 64), "engine", "1", "hash",
                    VrmRecognitionOutcomeKind.Suggested, "AB12CDE", 0.93, null, null, ReceivedAtUtc,
                    ImageVrmSuggestionDisposition.Pending, null, null, null)],
                [new IntakeAllocationState(
                    AttemptId,
                    IntakeAllocationProjectionStatus.FailedRecoverable,
                    null,
                    ReceivedAtUtc,
                    SafeReason: "The principal code was not recognised.")],
                new IntakeLogActions(CanReevaluate: true, CanRetryAllocation: true, CanRetryOcr: true)));

        public Task<IntakeReceipt> ExecuteAsync(ReevaluateIntakeRequest request, CancellationToken cancellationToken = default)
        {
            Reevaluations.Add(request);
            return Task.FromResult(Receipt);
        }

        public Task<IntakeAllocationResult?> AttemptAutomaticAsync(IntakeReceipt receipt, Guid evaluationId, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<IntakeAllocationResult> AttemptStaffCreateAsync(AcceptIntakeRequest request, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<IntakeAllocationResult> RetryAsync(RetryIntakeAllocationRequest request, CancellationToken cancellationToken = default)
        {
            AllocationRetries.Add(request);
            return Task.FromResult(new IntakeAllocationResult(
                new IntakeAllocationState(Guid.NewGuid(), IntakeAllocationProjectionStatus.Succeeded, null, ReceivedAtUtc, CaseId: Guid.NewGuid(), CaseReference: "QDOS31001"),
                IsReplay: false,
                IsSuppressed: false));
        }
    }
}
