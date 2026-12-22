using System.Data.Common;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Pegasus.Core.Cases;
using Pegasus.Core.Custody;
using Pegasus.Core.Identity;
using Pegasus.Core.ImageIntake;
using Pegasus.Core.Intake;
using Pegasus.Core.Intake.Unidentified;
using Pegasus.Core.Workflow;
using Pegasus.Infrastructure.Persistence;
using Pegasus.Web.Authentication;
using Pegasus.Web.Presentation;
using static Pegasus.IntegrationTests.CaseWebTestSupport;

namespace Pegasus.IntegrationTests;

/// <summary>
/// The review surface's own staff decision (v30 Upload E): Find within the
/// Cases the upload may join, the candidate cards, and adding uploaded
/// material to the chosen Case — exercised through the real Web host end to
/// end. The per-branch decision table itself is covered in
/// <see cref="UploadOutcomeQueriesTests"/>.
/// </summary>
[Trait("Category", "SqlServer")]
public sealed class UploadConfirmationWebTests
{
    [Fact]
    public async Task FindRendersMatchingCasesAsCandidatesToStaff()
    {
        using var factory = new IntakeWebApplicationFactory();
        using var client = IntakeWebDriver.CreateClient(factory);
        var caseId = await ImageIntakeTestData.SeedInstructionCaseAsync(
            factory, client, "AB12 CDE", "SEARCH-001");
        var upload = await IntakeWebDriver.UploadAsync(
            client,
            "receipt-scoped-search.eml",
            "message/rfc822",
            IntakeTestEvidence.CreateEmail(
                "receipt-scoped-search.eml",
                "QDOS instruction\r\nClaimant Name: Search Claimant\r\nClaim Number: SEARCH-DOC\r\nVehicle Registration: ZZ99 ZZZ").Content);
        var stagedReceiptId = IntakeWebDriver.ReceiptId(upload);
        var processed = await IntakeWebDriver.ProcessQueuedAsync(factory, upload);
        var receiptId = IntakeWebDriver.ReceiptId(processed);

        var caseReference = await CaseReferenceAsync(factory, caseId);
        var html = await IntakeWebDriver.GetHtmlAsync(client, $"/Upload/Status/{stagedReceiptId:D}?q=AB12%20CDE");

        // The match is a candidate card carrying the Case id as the decision's
        // value and its facts for the review dialog; nothing is preselected.
        Assert.Contains($"data-upload-candidate=\"{caseReference}\"", html, StringComparison.Ordinal);
        Assert.Contains($"value=\"{caseId:D}\"", html, StringComparison.Ordinal);
        Assert.Contains("data-registration=\"AB12", html, StringComparison.Ordinal);
        Assert.DoesNotContain($"value=\"{caseId:D}\"\n           form=\"upload-decision-form\"\n           checked", html.Replace("\r\n", "\n", StringComparison.Ordinal), StringComparison.Ordinal);
        Assert.Contains("value=\"AB12 CDE\"", html, StringComparison.Ordinal);

        // A term shorter than two characters finds nothing rather than the
        // whole case list, and says so.
        var shortTerm = await IntakeWebDriver.GetHtmlAsync(client, $"/Upload/Status/{stagedReceiptId:D}?q=A");
        Assert.DoesNotContain("data-upload-candidate=", shortTerm, StringComparison.Ordinal);
        Assert.Contains("No Cases or Triage items match", shortTerm, StringComparison.Ordinal);
    }

    [Fact]
    public async Task FindIsStaffOnly()
    {
        using var factory = new IntakeWebApplicationFactory(useIntegrationTestAuthentication: true);
        using var client = IntakeWebDriver.CreateClient(factory);

        using var anonymousRequest = new HttpRequestMessage(
            HttpMethod.Get,
            $"/Upload/Status/{Guid.NewGuid():D}?q=AB12");
        anonymousRequest.Headers.Add("X-Test-Anonymous", "1");
        using var anonymous = await client.SendAsync(anonymousRequest);
        Assert.Equal(HttpStatusCode.Redirect, anonymous.StatusCode);
        Assert.Contains(
            "/Account/SignIn",
            anonymous.Headers.Location!.OriginalString,
            StringComparison.Ordinal);

        using var rolelessRequest = new HttpRequestMessage(
            HttpMethod.Get,
            $"/Upload/Group/{Guid.NewGuid():D}?q=AB12");
        rolelessRequest.Headers.Add("X-Test-Roleless", "1");
        using var roleless = await client.SendAsync(rolelessRequest);
        Assert.Equal(HttpStatusCode.Forbidden, roleless.StatusCode);
    }

    /// <summary>
    /// The operator's own case (26 September 2026): a PDF of vehicle
    /// photographs with no readable plate, uploaded from the Case page. Add
    /// evidence declares the Case before the upload, so processing links the
    /// file there in the operator's name, files the PDF and its photographs
    /// on the Case, identifies nothing and makes no Unidentified item; the
    /// operator lands back on the Case's Files panel.
    /// </summary>
    [Fact]
    public async Task AddEvidenceFromACaseFilesThePdfAndItsPhotographsOnTheCaseWithNoUnidentifiedItem()
    {
        using var factory = new IntakeWebApplicationFactory();
        using var client = IntakeWebDriver.CreateClient(factory);
        var caseId = await ImageIntakeTestData.SeedInstructionCaseAsync(
            factory, client, "AB12 CDE", "DECLARED-CASE-01");
        var caseReference = await CaseReferenceAsync(factory, caseId);

        // Add evidence on the Case opens Upload for that Case, and the picker
        // states the destination it will declare; no Case is offered to pick.
        var casePage = await IntakeWebDriver.GetHtmlAsync(client, $"/Cases/{caseId:D}?section=files");
        Assert.Contains($"href=\"/Upload?caseId={caseId:D}\"", casePage, StringComparison.OrdinalIgnoreCase);
        var picker = await IntakeWebDriver.GetHtmlAsync(client, $"/Upload?caseId={caseId:D}");
        Assert.Contains("data-upload-declared", picker, StringComparison.Ordinal);
        Assert.Contains($"value=\"{caseId:D}\"", picker, StringComparison.OrdinalIgnoreCase);
        Assert.Contains(caseReference, picker, StringComparison.Ordinal);
        Assert.Contains("Adding to", picker, StringComparison.Ordinal);
        Assert.DoesNotContain("data-upload-candidate", picker, StringComparison.Ordinal);

        var upload = await IntakeWebDriver.UploadAsync(
            client,
            "vehicle-photographs.pdf",
            "application/pdf",
            IntakeTestEvidence.CreatePhotographPdf(2),
            declaredCaseId: caseId);
        Assert.Equal(HttpStatusCode.Redirect, upload.StatusCode);
        Assert.NotNull(upload.Location);
        Assert.StartsWith($"/Cases/{caseId:D}", upload.Location!.OriginalString, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("section=files", upload.Location.OriginalString, StringComparison.Ordinal);
        var landing = await IntakeWebDriver.GetHtmlAsync(client, upload.Location.OriginalString);
        Assert.Contains($"1 file received for {caseReference}", landing, StringComparison.Ordinal);

        var processed = await IntakeWebDriver.ProcessQueuedAsync(factory, upload);
        var receiptId = IntakeWebDriver.ReceiptId(processed);
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var receipt = await scope.ServiceProvider.GetRequiredService<IIntakeReceiptQueries>()
                .GetAsync(receiptId, CancellationToken.None);
            Assert.NotNull(receipt);
            Assert.Equal(caseId, receipt!.DeclaredCaseId);
            Assert.Equal(caseId, receipt.CurrentCaseId);
            Assert.True(receipt.AssociationWasStaffDecision);
            Assert.Equal(IntakeDecision.NeedsSorting, receipt.Decision);
            Assert.Contains(receipt.Evidence, evidence => evidence.Signal == IntakeEvidenceSignals.DeclaredDestination);
            Assert.Null(receipt.MailRouteDecision);
            Assert.Null(receipt.CaseMatchDecision);
            Assert.Empty(receipt.ScannedPdfPages);
            Assert.Equal(2, receipt.AssetRecords.Count(asset => asset.Kind == IntakeAssetKind.EmbeddedImage));
            Assert.Null(await scope.ServiceProvider.GetRequiredService<IUnidentifiedStore>()
                .GetByOriginAsync(UnidentifiedOrigin.Receipt(receiptId), CancellationToken.None));
        }

        // The PDF and both photographs are the Case's documents; nothing was
        // held. No type was chosen for the PDF, so it is Other.
        var filed = await FiledDocumentsAsync(factory, receiptId, caseId);
        Assert.Equal(3, filed.Count);
        Assert.Equal(1, filed.Count(document => document.SemanticRole == Pegasus.Core.Documents.DocumentSemanticRole.Other));
        Assert.Equal(2, filed.Count(document => document.SemanticRole == Pegasus.Core.Documents.DocumentSemanticRole.Image));
        var stagedReceiptId = await StagedReceiptIdAsync(factory, upload.ExternalReceiptToken!);
        var statusPage = await IntakeWebDriver.GetHtmlAsync(client, $"/Upload/Status/{stagedReceiptId:D}");
        Assert.Contains("data-upload-phase=\"attached\"", statusPage, StringComparison.Ordinal);
        Assert.Contains($"href=\"/Cases/{caseId:D}\"", statusPage, StringComparison.Ordinal);

        // A replay of the completed work item files nothing twice.
        await using (var replay = factory.Services.CreateAsyncScope())
        {
            await IntakeWebDriver.CreateProcessor(replay.ServiceProvider)
                .ExecuteAsync(stagedReceiptId, CancellationToken.None);
        }
        Assert.Equal(3, (await FiledDocumentsAsync(factory, receiptId, caseId)).Count);
    }

    /// <summary>
    /// A photograph added from a Case is itself the uploaded source, and it is
    /// filed as one of the Case's images: it is drawn on the Images tab, not as
    /// a Documents row (operator, 2 October 2026).
    /// </summary>
    [Fact]
    public async Task APhotographAddedFromACaseIsFiledAsOneOfItsImages()
    {
        using var factory = new IntakeWebApplicationFactory();
        using var client = IntakeWebDriver.CreateClient(factory);
        var caseId = await ImageIntakeTestData.SeedInstructionCaseAsync(
            factory, client, "AB12 CDE", "DECLARED-PHOTO-01");

        var upload = await IntakeWebDriver.UploadAsync(
            client,
            "vehicle-front.jpg",
            "image/jpeg",
            [0xFF, 0xD8, 0xFF, 0xE0, 0x00, 0x10, 0x4A, 0x46, 0x49, 0x46, 0x00, 0x01],
            declaredCaseId: caseId);
        Assert.Equal(HttpStatusCode.Redirect, upload.StatusCode);
        var processed = await IntakeWebDriver.ProcessQueuedAsync(factory, upload);
        var receiptId = IntakeWebDriver.ReceiptId(processed);

        var filed = Assert.Single(await FiledDocumentsAsync(factory, receiptId, caseId));
        Assert.Equal(Pegasus.Core.Documents.DocumentSemanticRole.Image, filed.SemanticRole);
        var files = await IntakeWebDriver.GetHtmlAsync(client, $"/Cases/{caseId:D}?section=files");
        Assert.Contains($"data-image-tile=\"{filed.Id}\"", files, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain($"data-document-row=\"{filed.Id}\"", files, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// A Garage authorisation and invoice Audit that lacks only its External
    /// estimate enters Review when the estimate uploaded from the Case is
    /// filed, in the same processing pass, not on the Worker's next sweep.
    /// </summary>
    [Fact]
    public async Task AnEstimateUploadedToAGarageAuditMovesItWhenItIsFiled()
    {
        using var factory = new IntakeWebApplicationFactory();
        using var client = IntakeWebDriver.CreateClient(factory);
        var caseId = await ImageIntakeTestData.SeedInstructionCaseAsync(
            factory, client, "AB12 GAR", "DECLARED-GARAGE-01",
            additionalLines: IntakeTestEvidence.QdosReadinessDetails);
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            await using var context = await scope.ServiceProvider
                .GetRequiredService<IDbContextFactory<PegasusDbContext>>().CreateDbContextAsync();
            var workflow = await context.CaseWorkflows
                .Include(item => item.Case)
                .SingleAsync(item => item.CaseId == caseId);
            workflow.Case.Type = CaseTypeCodes.Audit;
            workflow.Case.AuditWorkflow = Pegasus.Core.Cases.PrincipalAuditWorkflowPolicy.GarageAuthorisationAndInvoiceCode;
            workflow.Case.ImagesComplete = true;
            workflow.State = nameof(CaseLifecycleState.NotReady);
            workflow.AssignedEngineerId = null;
            // It has never been past Not ready.
            (await context.CaseDataSnapshots.SingleAsync(item => item.WorkId == caseId))
                .CompletenessPolicySatisfied = false;
            // The Case folder exists, so the upload is filed, not left pending.
            workflow.Case.CustodyState = "confirmed";
            workflow.Case.CustodyRootRemoteId = "case-root";
            // Only the garage's estimate is missing.
            Assert.True(workflow.Case.InstructionComplete);
            await context.SaveChangesAsync();
        }

        var upload = await IntakeWebDriver.UploadAsync(
            client,
            "garage-estimate.pdf",
            "application/pdf",
            // No photographs: a photograph's filing completes the images and
            // moves the Case by that route, not this one.
            IntakeTestEvidence.CreatePdf("Garage estimate for AB12 GAR"),
            declaredCaseId: caseId,
            documentType: Pegasus.Core.Documents.DocumentSemanticRole.ExternalEstimate);
        Assert.Equal(HttpStatusCode.Redirect, upload.StatusCode);
        var processed = await IntakeWebDriver.ProcessQueuedAsync(factory, upload);
        var receiptId = IntakeWebDriver.ReceiptId(processed);
        await using (var replay = factory.Services.CreateAsyncScope())
        {
            await IntakeWebDriver.ReplayCompletedWorkAsync(replay.ServiceProvider, receiptId);
        }
        var estimate = Assert.Single(
            await FiledDocumentsAsync(factory, receiptId, caseId),
            document => document.SemanticRole == Pegasus.Core.Documents.DocumentSemanticRole.ExternalEstimate);

        await using var readScope = factory.Services.CreateAsyncScope();
        await using var read = await readScope.ServiceProvider
            .GetRequiredService<IDbContextFactory<PegasusDbContext>>().CreateDbContextAsync();
        Assert.Equal(
            Pegasus.Core.Documents.DocumentCustodyStatus.Confirmed,
            (await read.Set<DocumentVersionEntity>().AsNoTracking()
                .SingleAsync(version => version.Id == estimate.VersionId)).CustodyStatus);
        Assert.Equal(
            nameof(CaseLifecycleState.Review),
            (await read.CaseWorkflows.AsNoTracking().SingleAsync(item => item.CaseId == caseId)).State);
        var completed = await read.CaseWorkflowEvents.AsNoTracking()
            .SingleAsync(item => item.CaseId == caseId
                && item.EventType == Pegasus.Core.Lifecycle.GarageAuthorisationPolicy.RequirementsCompletedEventType);
        Assert.Equal(
            Pegasus.Core.Lifecycle.GarageAuthorisationPolicy.ExternalEstimateFiledReason, completed.Reason);
    }

    /// <summary>
    /// A Garage authorisation and invoice Audit held awaiting its repair
    /// invoice returns to With Engineer when the Repair invoice uploaded from
    /// the Case is filed, in the same processing pass, not on the Worker's
    /// next sweep.
    /// </summary>
    [Fact]
    public async Task ARepairInvoiceUploadedToAHeldGarageAuditReleasesItWhenItIsFiled()
    {
        using var factory = new IntakeWebApplicationFactory();
        using var client = IntakeWebDriver.CreateClient(factory);
        var caseId = await ImageIntakeTestData.SeedInstructionCaseAsync(
            factory, client, "AB12 INV", "DECLARED-GARAGE-02");
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            await using var context = await scope.ServiceProvider
                .GetRequiredService<IDbContextFactory<PegasusDbContext>>().CreateDbContextAsync();
            var workflow = await context.CaseWorkflows
                .Include(item => item.Case)
                .SingleAsync(item => item.CaseId == caseId);
            var now = factory.Services.GetRequiredService<TimeProvider>().GetUtcNow();
            workflow.Case.Type = CaseTypeCodes.Audit;
            workflow.Case.AuditWorkflow = Pegasus.Core.Cases.PrincipalAuditWorkflowPolicy.GarageAuthorisationAndInvoiceCode;
            workflow.Case.ImagesComplete = true;
            // Held by its initial report's send, as the hold leaves it.
            workflow.State = nameof(CaseLifecycleState.Held);
            workflow.PreHoldState = nameof(CaseLifecycleState.ReportPreparation);
            workflow.HeldAtUtc = now;
            workflow.HoldReason = Pegasus.Core.Lifecycle.GarageAuthorisationPolicy.AwaitingRepairInvoice;
            workflow.HoldAwaitsRepairInvoice = true;
            workflow.StateEnteredAtUtc = now;
            workflow.GarageAuthorisedAtUtc = now;
            // The Case folder exists, so the upload is filed, not left pending.
            workflow.Case.CustodyState = "confirmed";
            workflow.Case.CustodyRootRemoteId = "case-root";
            await context.SaveChangesAsync();
        }

        var upload = await IntakeWebDriver.UploadAsync(
            client,
            "repair-invoice.pdf",
            "application/pdf",
            IntakeTestEvidence.CreatePdf("Repair invoice for AB12 INV"),
            declaredCaseId: caseId,
            documentType: Pegasus.Core.Documents.DocumentSemanticRole.RepairInvoice);
        Assert.Equal(HttpStatusCode.Redirect, upload.StatusCode);
        var processed = await IntakeWebDriver.ProcessQueuedAsync(factory, upload);
        var receiptId = IntakeWebDriver.ReceiptId(processed);
        await using (var replay = factory.Services.CreateAsyncScope())
        {
            await IntakeWebDriver.ReplayCompletedWorkAsync(replay.ServiceProvider, receiptId);
        }
        Assert.Single(
            await FiledDocumentsAsync(factory, receiptId, caseId),
            document => document.SemanticRole == Pegasus.Core.Documents.DocumentSemanticRole.RepairInvoice);

        await using var readScope = factory.Services.CreateAsyncScope();
        await using var read = await readScope.ServiceProvider
            .GetRequiredService<IDbContextFactory<PegasusDbContext>>().CreateDbContextAsync();
        var released = await read.CaseWorkflows.AsNoTracking().SingleAsync(item => item.CaseId == caseId);
        Assert.Equal(nameof(CaseLifecycleState.ReportPreparation), released.State);
        Assert.False(released.HoldAwaitsRepairInvoice);
        Assert.Null(released.HoldReason);
        var returned = await read.CaseWorkflowEvents.AsNoTracking()
            .SingleAsync(item => item.CaseId == caseId
                && item.EventType == Pegasus.Core.Lifecycle.GarageAuthorisationPolicy.ReturnedEventType);
        Assert.Equal(
            Pegasus.Core.Lifecycle.GarageAuthorisationPolicy.RepairInvoiceFiledReason, returned.Reason);
    }

    /// <summary>
    /// A file added from a Case takes the type chosen for it on its row:
    /// the declared picker offers the
    /// upload types with Other chosen, an ordinary upload offers none, the
    /// choice is recorded on the receipt and the file is filed as that type.
    /// A replay of the same upload keeps the type first recorded.
    /// </summary>
    [Fact]
    public async Task AFileAddedFromACaseIsFiledAsTheTypeChosenForIt()
    {
        using var factory = new IntakeWebApplicationFactory();
        using var client = IntakeWebDriver.CreateClient(factory);
        var caseId = await ImageIntakeTestData.SeedInstructionCaseAsync(
            factory, client, "AB12 CDE", "DECLARED-TYPE-01");

        var picker = await IntakeWebDriver.GetHtmlAsync(client, $"/Upload?caseId={caseId:D}");
        Assert.Contains("data-upload-type-template", picker, StringComparison.Ordinal);
        foreach (var role in Pegasus.Core.Documents.DocumentTypePolicy.UploadChoices)
        {
            Assert.Contains($"<option value=\"{role}\"", picker, StringComparison.Ordinal);
        }
        Assert.DoesNotContain("<option value=\"EngineerReport\"", picker, StringComparison.Ordinal);
        Assert.DoesNotContain($"<option value=\"{Pegasus.Core.Documents.DocumentSemanticRole.AuditReport}\"", picker, StringComparison.Ordinal);
        Assert.DoesNotContain($"<option value=\"{Pegasus.Core.Documents.DocumentSemanticRole.Image}\"", picker, StringComparison.Ordinal);
        Assert.Contains($"<option value=\"{Pegasus.Core.Documents.DocumentSemanticRole.Other}\" selected", picker, StringComparison.Ordinal);
        var ordinary = await IntakeWebDriver.GetHtmlAsync(client, "/Upload");
        Assert.DoesNotContain("data-upload-type-template", ordinary, StringComparison.Ordinal);

        var bytes = IntakeTestEvidence.CreatePhotographPdf(1);
        var refused = await IntakeWebDriver.UploadAsync(
            client, "report.pdf", "application/pdf", bytes,
            declaredCaseId: caseId, documentType: Pegasus.Core.Documents.DocumentSemanticRole.EngineerReport);
        Assert.Equal(HttpStatusCode.OK, refused.StatusCode);
        Assert.Contains("File 1 has a type that is not offered.", refused.ResponseBody, StringComparison.Ordinal);

        var upload = await IntakeWebDriver.UploadAsync(
            client,
            "estimate.pdf",
            "application/pdf",
            bytes,
            declaredCaseId: caseId,
            documentType: Pegasus.Core.Documents.DocumentSemanticRole.ExternalEstimate);
        Assert.Equal(HttpStatusCode.Redirect, upload.StatusCode);
        var processed = await IntakeWebDriver.ProcessQueuedAsync(factory, upload);
        var receiptId = IntakeWebDriver.ReceiptId(processed);
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var receipt = await scope.ServiceProvider.GetRequiredService<IIntakeReceiptQueries>()
                .GetAsync(receiptId, CancellationToken.None);
            Assert.NotNull(receipt);
            Assert.Equal(caseId, receipt!.DeclaredCaseId);
            Assert.Equal(Pegasus.Core.Documents.DocumentSemanticRole.ExternalEstimate, receipt.DeclaredDocumentType);
        }
        var filed = await FiledDocumentsAsync(factory, receiptId, caseId);
        Assert.Equal(1, filed.Count(document => document.SemanticRole == Pegasus.Core.Documents.DocumentSemanticRole.ExternalEstimate));
        Assert.Equal(1, filed.Count(document => document.SemanticRole == Pegasus.Core.Documents.DocumentSemanticRole.Image));

        // The same upload again, with another type: the first decision stands.
        var replay = await IntakeWebDriver.UploadAsync(
            client,
            "estimate.pdf",
            "application/pdf",
            bytes,
            externalReceiptToken: upload.ExternalReceiptToken,
            declaredCaseId: caseId,
            documentType: Pegasus.Core.Documents.DocumentSemanticRole.Correspondence);
        Assert.Equal(HttpStatusCode.Redirect, replay.StatusCode);
        var landing = await IntakeWebDriver.GetHtmlAsync(client, replay.Location!.OriginalString);
        Assert.Contains("Already received for", landing, StringComparison.Ordinal);
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var receipt = await scope.ServiceProvider.GetRequiredService<IIntakeReceiptQueries>()
                .GetAsync(receiptId, CancellationToken.None);
            Assert.Equal(Pegasus.Core.Documents.DocumentSemanticRole.ExternalEstimate, receipt!.DeclaredDocumentType);
        }
    }

    [Fact]
    public async Task TheWorkerKeepsAnEarlierEngineerReportDeclarationButCannotFileItAsANewDocument()
    {
        using var factory = new IntakeWebApplicationFactory();
        using var client = IntakeWebDriver.CreateClient(factory);
        var caseId = await ImageIntakeTestData.SeedInstructionCaseAsync(
            factory, client, "AB12 CDE", "DECLARED-RETIRED-01");
        var upload = await IntakeWebDriver.UploadAsync(
            client, "report.pdf", "application/pdf", IntakeTestEvidence.CreatePhotographPdf(1),
            declaredCaseId: caseId, documentType: Pegasus.Core.Documents.DocumentSemanticRole.Other);
        Assert.Equal(HttpStatusCode.Redirect, upload.StatusCode);

        // The upload was staged when staff could still choose Engineer report.
        await using var scope = factory.Services.CreateAsyncScope();
        var services = scope.ServiceProvider;
        await using var db = await services.GetRequiredService<IDbContextFactory<PegasusDbContext>>()
            .CreateDbContextAsync();
        var staged = await db.IntakeStagedReceipts.SingleAsync(item => item.DeclaredCaseId == caseId);
        staged.DeclaredDocumentType = nameof(Pegasus.Core.Documents.DocumentSemanticRole.EngineerReport);
        await db.SaveChangesAsync();

        var dispatcher = new DispatchPendingIntakeWork(
            services.GetRequiredService<IIntakeWorkStore>(),
            new IntakeWebDriver.NoOpIntakeWorkEnqueuer(),
            services.GetRequiredService<TimeProvider>());
        Assert.Equal(1, await dispatcher.ExecuteAsync(1));
        var result = await IntakeWebDriver.CreateProcessor(services).ExecuteAsync(staged.Id);
        Assert.Equal(QueuedIntakeProcessingOutcome.RetryScheduled, result);

        var receiptId = await db.IntakeReceipts
            .Where(item => item.SourceChannel == staged.SourceChannel
                && item.ExternalReceiptToken == staged.ExternalReceiptToken)
            .Select(item => item.Id).SingleAsync();
        var receipt = await services.GetRequiredService<IIntakeReceiptQueries>()
            .GetAsync(receiptId, CancellationToken.None);
        Assert.NotNull(receipt);
        Assert.Equal(caseId, receipt.CurrentCaseId);
        Assert.Equal(Pegasus.Core.Documents.DocumentSemanticRole.EngineerReport, receipt.DeclaredDocumentType);
        var source = Assert.IsType<IntakeAssetRecord>(IntakeFileIdentity.SourceAsset(receipt));
        var sourceKey = AutomaticCaseEvidencePromotionOperationKey.For(caseId, receiptId, source.Id);
        Assert.DoesNotContain(await FiledDocumentsAsync(factory, receiptId, caseId), file => file.OperationKey == sourceKey);
    }

    /// <summary>
    /// Files added from a Case are on it in the same processing pass while
    /// the Case is being edited, whoever holds the lease, and the lease is
    /// left standing.
    /// </summary>
    [Fact]
    public async Task AFileAddedFromACaseBeingEditedIsFiledAtOnceAndTheLeaseStands()
    {
        using var factory = new IntakeWebApplicationFactory();
        using var client = IntakeWebDriver.CreateClient(factory);
        var caseId = await ImageIntakeTestData.SeedInstructionCaseAsync(
            factory, client, "AB12 CDE", "DECLARED-LEASE-01");
        var holder = Guid.NewGuid().ToString();
        await using (var db = await (await factory.DatabaseAsync).CreateContextAsync())
        {
            await db.CaseWorkflows.Where(value => value.CaseId == caseId).ExecuteUpdateAsync(update => update
                .SetProperty(value => value.EditLeaseHolder, holder)
                .SetProperty(value => value.EditLeaseHolderKind, nameof(ActorKind.Staff))
                .SetProperty(value => value.EditLeaseTokenHash, new string('A', 64))
                .SetProperty(value => value.EditLeaseExpiresAtUtc, DateTimeOffset.MaxValue));
        }

        var upload = await IntakeWebDriver.UploadAsync(
            client,
            "letter.pdf",
            "application/pdf",
            IntakeTestEvidence.CreatePhotographPdf(1),
            declaredCaseId: caseId);
        Assert.Equal(HttpStatusCode.Redirect, upload.StatusCode);
        var processed = await IntakeWebDriver.ProcessQueuedAsync(factory, upload);

        Assert.NotEmpty(await FiledDocumentsAsync(factory, IntakeWebDriver.ReceiptId(processed), caseId));
        await using var verify = await (await factory.DatabaseAsync).CreateContextAsync();
        var lease = await verify.CaseWorkflows.AsNoTracking()
            .Where(value => value.CaseId == caseId)
            .Select(value => new { value.EditLeaseHolder, value.EditLeaseExpiresAtUtc })
            .SingleAsync();
        Assert.Equal(holder, lease.EditLeaseHolder);
        Assert.Equal(DateTimeOffset.MaxValue, lease.EditLeaseExpiresAtUtc);
    }

    /// <summary>
    /// The picker's words (operator, 26 September 2026): no subtitle under
    /// Upload and no sentence under the declared Case, whose card alone says
    /// where the files go; the limits read in megabytes through the one size
    /// label, with or without a declared Case.
    /// </summary>
    [Fact]
    public async Task ThePickerCarriesNoNarrationAndStatesItsLimitsInMegabytes()
    {
        using var factory = new IntakeWebApplicationFactory();
        using var client = IntakeWebDriver.CreateClient(factory);
        var caseId = await ImageIntakeTestData.SeedInstructionCaseAsync(
            factory, client, "AB12 CDE", "PICKER-WORDS-01");
        var caseReference = await CaseReferenceAsync(factory, caseId);

        foreach (var url in new[] { "/Upload", $"/Upload?caseId={caseId:D}" })
        {
            var picker = await IntakeWebDriver.GetHtmlAsync(client, url);
            Assert.DoesNotContain("up-subtitle", picker, StringComparison.Ordinal);
            Assert.DoesNotContain("up-explainer", picker, StringComparison.Ordinal);
            Assert.Contains("75 files maximum", picker, StringComparison.Ordinal);
            Assert.Contains("100.0 MB per file", picker, StringComparison.Ordinal);
            Assert.Contains("200.0 MB per upload", picker, StringComparison.Ordinal);
            Assert.Contains("data-max-bytes=\"100000000\"", picker, StringComparison.Ordinal);
            Assert.Contains("data-max-total=\"200000000\"", picker, StringComparison.Ordinal);
            // The visible copy only: the page also carries the anti-forgery token
            // and asset hashes, random text that can spell "MiB" (#1978).
            Assert.DoesNotContain("MiB", VisibleText(picker), StringComparison.Ordinal);
        }

        // The declared card still carries the reference, registration ·
        // claimant, Principal and stage; nothing is said beneath it.
        var declared = await IntakeWebDriver.GetHtmlAsync(client, $"/Upload?caseId={caseId:D}");
        Assert.Contains("data-upload-declared", declared, StringComparison.Ordinal);
        Assert.Contains("data-upload-destination", declared, StringComparison.Ordinal);
        Assert.Contains(caseReference, declared, StringComparison.Ordinal);
        Assert.Contains("AB12", declared, StringComparison.Ordinal);
        Assert.Contains("Fixture Claimant", declared, StringComparison.Ordinal);
        Assert.Contains($"<p>{QdosPrincipal.Code}</p>", declared, StringComparison.Ordinal);
        Assert.Contains("class=\"status status--navy\">Review</span>", declared, StringComparison.Ordinal);
        Assert.DoesNotContain("go straight to this Case", declared, StringComparison.Ordinal);
    }

    /// <summary>
    /// The initial Upload surface is one record sheet (v42 Upload E, Design E):
    /// its head states where the files go and the limits on both routes, a
    /// declared Case also offers the way back to it, and every hook the
    /// picker's script and the form own is still there.
    /// </summary>
    [Fact]
    public async Task TheInitialUploadIsOneRecordSheet()
    {
        using var factory = new IntakeWebApplicationFactory();
        using var client = IntakeWebDriver.CreateClient(factory);
        var caseId = await ImageIntakeTestData.SeedInstructionCaseAsync(
            factory, client, "AB12 CDE", "RECORD-SHEET-01");
        var caseReference = await CaseReferenceAsync(factory, caseId);
        var limits = string.Join(
            "\\s*",
            new[]
            {
                $"<span>{Pegasus.Web.Pages.UploadModel.MaximumFileCount} files maximum</span>",
                $"<span>{OperatorLabels.FileSize(Pegasus.Web.Pages.UploadModel.MaximumFileBytes)} per file</span>",
                $"<span>{OperatorLabels.FileSize(Pegasus.Web.Pages.UploadModel.MaximumTotalBytes)} per upload</span>"
            }.Select(Regex.Escape));

        var rail = await IntakeWebDriver.GetHtmlAsync(client, "/Upload");
        var declared = await IntakeWebDriver.GetHtmlAsync(client, $"/Upload?caseId={caseId:D}");

        foreach (var sheet in new[] { rail, declared })
        {
            // The page is one record: the head, its stripe, the body and the
            // one action bar are the shared record vocabulary.
            Assert.Contains("<header class=\"record-head\">", sheet, StringComparison.Ordinal);
            Assert.Contains("class=\"record-accent\"", sheet, StringComparison.Ordinal);
            Assert.Contains("class=\"record-body\"", sheet, StringComparison.Ordinal);
            Assert.Contains("class=\"record-bar\"", sheet, StringComparison.Ordinal);

            // The limits sit in the head's identity row, in megabytes, on
            // both routes and from their one owner.
            Assert.Matches($"<div class=\"record-identity\">\\s*{limits}", sheet);
            Assert.Contains(
                $"data-max-files=\"{Pegasus.Web.Pages.UploadModel.MaximumFileCount}\"",
                sheet,
                StringComparison.Ordinal);
            Assert.Contains(
                $"data-max-bytes=\"{Pegasus.Web.Pages.UploadModel.MaximumFileBytes}\"",
                sheet,
                StringComparison.Ordinal);
            Assert.Contains(
                $"data-max-total=\"{Pegasus.Web.Pages.UploadModel.MaximumTotalBytes}\"",
                sheet,
                StringComparison.Ordinal);

            // Every hook the picker's script and the form own is unchanged.
            foreach (var hook in new[]
                     {
                         "data-upload-select", "data-upload-form", "data-drop",
                         "data-select-heading", "data-select-errors", "data-select-error-list",
                         "data-select-actions", "data-select-summary", "data-select-submit",
                         "data-select-submit-label", "data-select-files", "data-select-list",
                         "data-select-count"
                     })
            {
                Assert.Contains(hook, sheet, StringComparison.Ordinal);
            }

            // The native file input and its label stay the control.
            var fileInput = Regex.Match(sheet, "<input[^>]*\\bid=\"Upload\"[^>]*>");
            Assert.True(fileInput.Success, "The page must render the native file input.");
            Assert.Contains("type=\"file\"", fileInput.Value, StringComparison.Ordinal);
            Assert.Contains("multiple", fileInput.Value, StringComparison.Ordinal);
            var chooseLabel = Regex.Match(sheet, "<label[^>]*\\bfor=\"Upload\"[^>]*>");
            Assert.True(chooseLabel.Success, "The page must render the file input's own label.");
            Assert.Contains("data-select-choose", chooseLabel.Value, StringComparison.Ordinal);
        }

        // The rail's own route declares no Case: its head is the product's
        // Upload and there is nothing to go back to.
        Assert.Contains($"<h1>{OperatorLabels.Upload.Title}</h1>", rail, StringComparison.Ordinal);
        Assert.DoesNotContain("record-head-end", rail, StringComparison.Ordinal);
        Assert.DoesNotContain("data-upload-declared", rail, StringComparison.Ordinal);
        Assert.DoesNotContain(OperatorLabels.Upload.BackToCase(caseReference), rail, StringComparison.Ordinal);

        // Add evidence declares the Case: the head names it, carries the
        // destination's own facts, and offers the way back to it.
        Assert.Contains(
            $"<h1>{OperatorLabels.Upload.Title} · {caseReference}</h1>",
            declared,
            StringComparison.Ordinal);
        Assert.Contains(OperatorLabels.Upload.AddingTo, declared, StringComparison.Ordinal);
        Assert.Contains("data-upload-declared", declared, StringComparison.Ordinal);
        Assert.Contains("data-upload-destination", declared, StringComparison.Ordinal);
        Assert.Contains($"value=\"{caseId:D}\"", declared, StringComparison.OrdinalIgnoreCase);
        Assert.Contains(
            $"href=\"/Cases/{caseId:D}\"",
            declared,
            StringComparison.OrdinalIgnoreCase);
        Assert.Contains(
            OperatorLabels.Upload.BackToCase(caseReference),
            declared,
            StringComparison.Ordinal);
    }

    /// <summary>
    /// The same PDF through the generic Upload page: no plate, no principal,
    /// so it becomes an Unidentified item and waits for a destination. Adding
    /// it to a Case commits the link and resolves the item at once, and hands
    /// filing to the Worker, whose replay of the receipt's work files the PDF
    /// and its photographs on that Case; no sweep runs in this test.
    /// </summary>
    [Fact]
    public async Task TheWorkerReplayFilesALinkedReceiptsEvidenceAndSettlesItsUnidentifiedItem()
    {
        using var factory = new IntakeWebApplicationFactory();
        using var client = IntakeWebDriver.CreateClient(factory);
        var caseId = await ImageIntakeTestData.SeedInstructionCaseAsync(
            factory, client, "AB12 CDE", "ATTACH-PHOTOS-01");

        var upload = await IntakeWebDriver.UploadAsync(
            client, "vehicle-photographs.pdf", "application/pdf", IntakeTestEvidence.CreatePhotographPdf(2, seed: 7));
        var stagedReceiptId = IntakeWebDriver.ReceiptId(upload);
        var processed = await IntakeWebDriver.ProcessQueuedAsync(factory, upload);
        var receiptId = IntakeWebDriver.ReceiptId(processed);
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var item = await scope.ServiceProvider.GetRequiredService<IUnidentifiedStore>()
                .GetByOriginAsync(UnidentifiedOrigin.Receipt(receiptId), CancellationToken.None);
            Assert.NotNull(item);
            Assert.Equal(UnidentifiedState.Open, item!.State);
        }

        // The review shows the photographs the PDF holds, before any decision.
        var statusPage = await IntakeWebDriver.GetHtmlAsync(client, $"/Upload/Status/{stagedReceiptId:D}");
        Assert.Contains("data-upload-phase=\"decision\"", statusPage, StringComparison.Ordinal);
        Assert.Contains("2 photographs found in this file", statusPage, StringComparison.Ordinal);
        Assert.Contains($"/Received/{receiptId:D}/Asset/", statusPage, StringComparison.OrdinalIgnoreCase);
        // The URL names the staged receipt, and the page's receipt, outcome and
        // offered decision are the processed receipt's (ProcessedReceiptId
        // ?? StagedReceiptId, the id every read on the page uses).
        Assert.NotEqual(stagedReceiptId, receiptId);
        Assert.Contains($"name=\"receiptId\" value=\"{receiptId:D}\"", statusPage, StringComparison.Ordinal);
        Assert.DoesNotContain($"name=\"receiptId\" value=\"{stagedReceiptId:D}\"", statusPage, StringComparison.Ordinal);

        var (receiptVersion, caseVersion) = await AttachmentVersionsAsync(factory, receiptId, caseId);
        var redirect = await PostAttachAsync(
            client,
            $"/Upload/Status/{stagedReceiptId:D}?handler=Attach",
            receiptId,
            caseId: caseId,
            operationId: Guid.NewGuid(),
            receiptVersion: receiptVersion,
            caseVersion: caseVersion);
        Assert.Equal(HttpStatusCode.Redirect, redirect);

        await AssertLinkedAsync(factory, receiptId, caseId);
        // The request filed nothing: filing is the Worker's.
        Assert.Empty(await FiledDocumentsAsync(factory, receiptId, caseId));
        // The Unidentified item was resolved by the Attach itself, before any
        // Worker replay or sweep.
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var item = await scope.ServiceProvider.GetRequiredService<IUnidentifiedStore>()
                .GetByOriginAsync(UnidentifiedOrigin.Receipt(receiptId), CancellationToken.None);
            Assert.NotNull(item);
            Assert.Equal(UnidentifiedState.Resolved, item!.State);
            Assert.Equal(caseId.ToString("N"), item.ResolutionTargetId);
        }
        await using (var replay = factory.Services.CreateAsyncScope())
        {
            await IntakeWebDriver.ReplayLinkedFilingAsync(replay.ServiceProvider, receiptId);
        }

        var filed = await FiledDocumentsAsync(factory, receiptId, caseId);
        Assert.Equal(3, filed.Count);
        Assert.Equal(1, filed.Count(document => document.SemanticRole == Pegasus.Core.Documents.DocumentSemanticRole.OriginalSource));
        Assert.Equal(2, filed.Count(document => document.SemanticRole == Pegasus.Core.Documents.DocumentSemanticRole.Image));
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var item = await scope.ServiceProvider.GetRequiredService<IUnidentifiedStore>()
                .GetByOriginAsync(UnidentifiedOrigin.Receipt(receiptId), CancellationToken.None);
            Assert.NotNull(item);
            Assert.Equal(UnidentifiedState.Resolved, item!.State);
            Assert.Equal(UnidentifiedResolutionTargetKind.InstructionCase, item.ResolutionTargetKind);
            Assert.Equal(caseId.ToString("N"), item.ResolutionTargetId);
        }
        var afterPage = await IntakeWebDriver.GetHtmlAsync(client, $"/Upload/Status/{stagedReceiptId:D}");
        Assert.Contains("data-upload-phase=\"attached\"", afterPage, StringComparison.Ordinal);
    }

    /// <summary>
    /// An Audit created without its original report, given the report later
    /// through Add evidence on the Case or through Upload and Add to an
    /// existing case (#901): the filed report is recognised as the Audit's
    /// original report and Original report missing clears.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AReportAddedToAnAuditMissingItIsRecognisedAsItsOriginalReport(bool fromTheCase)
    {
        using var factory = new IntakeWebApplicationFactory();
        using var client = IntakeWebDriver.CreateClient(factory);
        var caseId = await ImageIntakeTestData.SeedInstructionCaseAsync(
            factory, client, "AB12 CDE", fromTheCase ? "AUDIT-REPORT-01" : "AUDIT-REPORT-02");
        await using (var scope = factory.Services.CreateAsyncScope())
        await using (var db = await scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>()
            .CreateDbContextAsync())
        {
            (await db.Cases.SingleAsync(value => value.Id == caseId)).Type = "audit";
            await db.SaveChangesAsync();
        }
        Assert.Contains(
            "Original report missing",
            await IntakeWebDriver.GetHtmlAsync(client, $"/Cases/{caseId:D}"),
            StringComparison.Ordinal);

        var report = IntakeTestEvidence.CreatePdf(
            "Engineer Repairable Report",
            "Our Ref: 00077570/PK Roadworthy: No Connexus Vehicle Assessors");
        var upload = await IntakeWebDriver.UploadAsync(
            client, "connexus-report.pdf", "application/pdf", report,
            declaredCaseId: fromTheCase ? caseId : null);
        var processed = await IntakeWebDriver.ProcessQueuedAsync(factory, upload);
        var receiptId = IntakeWebDriver.ReceiptId(processed);
        if (!fromTheCase)
        {
            var stagedReceiptId = IntakeWebDriver.ReceiptId(upload);
            var (receiptVersion, caseVersion) = await AttachmentVersionsAsync(factory, receiptId, caseId);
            Assert.Equal(HttpStatusCode.Redirect, await PostAttachAsync(
                client,
                $"/Upload/Status/{stagedReceiptId:D}?handler=Attach",
                receiptId,
                caseId: caseId,
                operationId: Guid.NewGuid(),
                receiptVersion: receiptVersion,
                caseVersion: caseVersion));
            await using var replay = factory.Services.CreateAsyncScope();
            await IntakeWebDriver.ReplayLinkedFilingAsync(replay.ServiceProvider, receiptId);
        }

        var filed = Assert.Single(await FiledDocumentsAsync(factory, receiptId, caseId));
        Assert.Equal(Pegasus.Core.Documents.DocumentSemanticRole.AuditReport, filed.SemanticRole);
        Assert.DoesNotContain(
            "Original report missing",
            await IntakeWebDriver.GetHtmlAsync(client, $"/Cases/{caseId:D}"),
            StringComparison.Ordinal);
    }

    /// <summary>
    /// a.QDOS26102 (operator, 12 October 2026): a manually uploaded
    /// third-party report suggests the Case its printed registration and claim
    /// reference match in the case-match index. The suggestion is never a
    /// selection; staff confirm it and Attach links the upload there.
    /// </summary>
    [Fact]
    public async Task AnUploadedThirdPartyReportSuggestsTheIndexedCaseAndAttachLinksIt()
    {
        using var factory = new IntakeWebApplicationFactory();
        using var client = IntakeWebDriver.CreateClient(factory);
        var caseId = await ImageIntakeTestData.SeedInstructionCaseAsync(
            factory, client, "AK24 UYD", "LAIRD-REPORT-01");
        var caseReference = await CaseReferenceAsync(factory, caseId);

        var report = IntakeTestEvidence.CreatePdf(
            "Supplementary Report Your Reference JF/48913/1 Further to our report regarding your client's, "
            + "registration AK24UYD. Email: enquiries@laird-assessors.com");
        var upload = await IntakeWebDriver.UploadAsync(
            client, "Bodyshopsuppreport.pdf", "application/pdf", report);
        var stagedReceiptId = IntakeWebDriver.ReceiptId(upload);
        var processed = await IntakeWebDriver.ProcessQueuedAsync(factory, upload);
        var receiptId = IntakeWebDriver.ReceiptId(processed);

        var statusPage = await IntakeWebDriver.GetHtmlAsync(client, $"/Upload/Status/{stagedReceiptId:D}");
        Assert.Contains("data-upload-phase=\"decision\"", statusPage, StringComparison.Ordinal);
        Assert.Contains($"data-upload-candidate=\"{caseReference}\"", statusPage, StringComparison.Ordinal);
        Assert.DoesNotContain("checked=\"checked\"", statusPage, StringComparison.Ordinal);

        var (receiptVersion, caseVersion) = await AttachmentVersionsAsync(factory, receiptId, caseId);
        Assert.Equal(HttpStatusCode.Redirect, await PostAttachAsync(
            client,
            $"/Upload/Status/{stagedReceiptId:D}?handler=Attach",
            receiptId,
            caseId: caseId,
            operationId: Guid.NewGuid(),
            receiptVersion: receiptVersion,
            caseVersion: caseVersion));
        await AssertLinkedAsync(factory, receiptId, caseId);
    }

    [Fact]
    public async Task AddEvidenceRefusesAnUnknownCaseAndStagesNothing()
    {
        using var factory = new IntakeWebApplicationFactory();
        using var client = IntakeWebDriver.CreateClient(factory);
        var unknownCaseId = Guid.NewGuid();

        var picker = await IntakeWebDriver.GetHtmlAsync(client, $"/Upload?caseId={unknownCaseId:D}");
        Assert.Contains("data-upload-declared-unavailable", picker, StringComparison.Ordinal);
        Assert.DoesNotContain("data-upload-declared>", picker, StringComparison.Ordinal);

        var form = await IntakeWebDriver.GetUploadFormTokensAsync(client);
        var refused = await IntakeWebDriver.PostUploadAsync(
            client,
            form.AntiforgeryToken,
            "vehicle-photographs.pdf",
            "application/pdf",
            IntakeTestEvidence.CreatePhotographPdf(1),
            form.ExternalReceiptToken,
            declaredCaseId: unknownCaseId);
        Assert.Equal(HttpStatusCode.OK, refused.StatusCode);
        Assert.Contains("This Case is not available for evidence", refused.ResponseBody, StringComparison.Ordinal);

        await using var scope = factory.Services.CreateAsyncScope();
        Assert.Null(await scope.ServiceProvider.GetRequiredService<IIntakeWorkStore>().FindBySourceIdentityAsync(
            new IntakeSourceIdentity(IntakeSourceChannel.ManualUpload, form.ExternalReceiptToken),
            CancellationToken.None));
    }

    [Fact]
    public async Task AttachAddsAnUnmatchedInstructionUploadToTheChosenCaseAndReplaysSafely()
    {
        using var factory = new IntakeWebApplicationFactory();
        using var client = IntakeWebDriver.CreateClient(factory);
        var caseId = await ImageIntakeTestData.SeedInstructionCaseAsync(
            factory, client, "AB12 CDE", "ATTACH-CASE-01");

        var email = IntakeTestEvidence.CreateEmail(
            "unmatched-instruction.eml",
            "QDOS instruction\r\nClaimant Name: Attach Claimant\r\nClaim Number: ATTACH-DOC-01\r\nVehicle Registration: CD34 EFG");
        var upload = await IntakeWebDriver.UploadAsync(
            client, email.FileName, email.MediaType, email.Content);
        var stagedReceiptId = IntakeWebDriver.ReceiptId(upload);
        var processed = await IntakeWebDriver.ProcessQueuedAsync(factory, upload);
        var receiptId = IntakeWebDriver.ReceiptId(processed);

        var statusPage = await IntakeWebDriver.GetHtmlAsync(client, $"/Upload/Status/{stagedReceiptId:D}");
        Assert.Contains("data-upload-phase=\"decision\"", statusPage, StringComparison.Ordinal);
        Assert.Contains("Find the right Case", statusPage, StringComparison.Ordinal);
        Assert.Contains("Review new Case proposal", statusPage, StringComparison.Ordinal);
        Assert.Contains("Leave undecided", statusPage, StringComparison.Ordinal);
        var (receiptVersion, caseVersion) = await AttachmentVersionsAsync(factory, receiptId, caseId);
        var operationId = Guid.NewGuid();

        var redirect = await PostAttachAsync(
            client,
            $"/Upload/Status/{stagedReceiptId:D}?handler=Attach",
            receiptId,
            caseId: caseId,
            operationId: operationId,
            receiptVersion: receiptVersion,
            caseVersion: caseVersion);
        Assert.Equal(HttpStatusCode.Redirect, redirect);

        await AssertLinkedAsync(factory, receiptId, caseId);
        // The link hands filing to the Worker: the request filed
        // nothing, and the Worker's replay of the receipt's work files it.
        Assert.Empty(await FiledDocumentsAsync(factory, receiptId, caseId));
        await using (var replayScope = factory.Services.CreateAsyncScope())
        {
            await IntakeWebDriver.ReplayLinkedFilingAsync(replayScope.ServiceProvider, receiptId);
        }
        await AssertFiledOnCaseAsync(factory, receiptId, caseId, minimumDocuments: 1);
        var afterPage = await IntakeWebDriver.GetHtmlAsync(client, $"/Upload/Status/{stagedReceiptId:D}");
        Assert.Contains("data-upload-phase=\"attached\"", afterPage, StringComparison.Ordinal);
        Assert.Contains("Added to Case", afterPage, StringComparison.Ordinal);
        Assert.DoesNotContain("Review and add to Case", afterPage, StringComparison.Ordinal);
        Assert.DoesNotContain("automatically associated", afterPage, StringComparison.Ordinal);
        // The case this upload now belongs to is reached only through the
        // association the attach recorded, not through an accepted case link
        // of its own: the destination card still opens it.
        Assert.Contains($"href=\"/Cases/{caseId:D}\"", afterPage, StringComparison.Ordinal);
        Assert.Contains("data-upload-destination", afterPage, StringComparison.Ordinal);
        Assert.DoesNotContain("Open receipt", afterPage, StringComparison.Ordinal);

        // The same decision submitted again changes nothing and still reports
        // the same settled destination.
        var replay = await PostAttachAsync(
            client,
            $"/Upload/Status/{stagedReceiptId:D}?handler=Attach",
            receiptId,
            caseId: caseId,
            operationId: operationId,
            receiptVersion: receiptVersion,
            caseVersion: caseVersion);
        Assert.Equal(HttpStatusCode.Redirect, replay);
        await AssertLinkedAsync(factory, receiptId, caseId);
    }

    [Fact]
    public async Task AttachMergesARegisteredImageGroupIntoACaseTypedByReference()
    {
        using var factory = new IntakeWebApplicationFactory(
            "Development",
            true,
            recognitionEngine: new FakeVrmRecognitionEngine("AB12CDE"));
        using var client = IntakeWebDriver.CreateClient(factory);
        // The fixture case's registration does not match the images' VRM, so
        // automation abstains from associating and the group registers as a
        // new vehicle-image case awaiting the staff decision.
        var caseId = await ImageIntakeTestData.SeedInstructionCaseAsync(
            factory, client, "XY34 ZZZ", "IMAGE-MERGE-01");
        var caseReference = await CaseReferenceAsync(factory, caseId);

        var form = await IntakeWebDriver.GetUploadFormTokensAsync(client);
        var upload = await IntakeWebDriver.PostUploadManyAsync(
            client,
            form.AntiforgeryToken,
            form.ExternalReceiptToken,
            [
                ("overview.png", "image/png", Convert.FromBase64String(MultiFormatFixture.TinyPngBase64)),
                ("close-up.png", "image/png", Convert.FromBase64String(MultiFormatFixture.TinyPngBase64))
            ]);
        Assert.Equal(HttpStatusCode.Redirect, upload.StatusCode);
        var groupId = Guid.Parse(upload.Location!.OriginalString.Split('/').Last());
        var processed = await IntakeWebDriver.ProcessQueuedAsync(factory, upload);
        var memberReceiptId = IntakeWebDriver.ReceiptId(processed);

        Guid originReceiptId;
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            // The members' drain order can leave one member's group outcome
            // pending for the Worker's reconcile sweep; run it as the Worker
            // would so the test observes the group's settled state.
            await IntakeWebDriver.ReconcileGroupedImageIntakeAsync(scope.ServiceProvider);
            var detail = await scope.ServiceProvider
                .GetRequiredService<IImageIntakeQueries>()
                .GetByOriginReceiptAsync(memberReceiptId, CancellationToken.None);
            Assert.NotNull(detail);
            Assert.Equal(ImageInitiatedCaseState.AwaitingInstruction, detail!.State);
            originReceiptId = detail.Record.Origin.ReceiptId;
        }

        var groupPage = await IntakeWebDriver.GetHtmlAsync(client, $"/Upload/Group/{groupId:D}");
        // The automatic Image intake registration is a subordinate record
        // link under the one Case decision.
        Assert.Contains("data-upload-record", groupPage, StringComparison.Ordinal);
        Assert.Contains("Registered automatically", groupPage, StringComparison.Ordinal);
        Assert.Contains("Review and add to Case", groupPage, StringComparison.Ordinal);
        // The decision form carries every actual member receipt, not the
        // registered image record's origin repeated for each file.
        Assert.Equal(2, SplitOccurrences(GroupAttachForm(groupPage), "receiptVersions[").Count());

        // Typed input takes a server-rendered confirmation step before the
        // write, binding every member's reviewed receipt version and the
        // target Case version.
        var confirmation = await ConfirmGroupAttachAsync(
            factory, client, groupId, caseId, caseReference);
        Assert.Equal(HttpStatusCode.Redirect, confirmation.StatusCode);

        await using (var scope = factory.Services.CreateAsyncScope())
        {
            await using var db = await scope.ServiceProvider
                .GetRequiredService<IDbContextFactory<PegasusDbContext>>()
                .CreateDbContextAsync();
            var association = await db.IntakeManualAssociations
                .SingleAsync(item => item.IntakeReceiptId == originReceiptId);
            Assert.Equal(nameof(ActorKind.Staff), association.ActorKind);
            Assert.Null(association.Reason);

            var detail = await scope.ServiceProvider
                .GetRequiredService<IImageIntakeQueries>()
                .GetByOriginReceiptAsync(memberReceiptId, CancellationToken.None);
            Assert.Equal(ImageInitiatedCaseState.MergedIntoInstructionCase, detail!.State);
            Assert.Equal(caseId, detail.MergedIntoCaseId);
        }

        await AssertLinkedAsync(factory, originReceiptId, caseId);
        var afterPage = await IntakeWebDriver.GetHtmlAsync(client, $"/Upload/Group/{groupId:D}");
        Assert.Contains("Added to Case", afterPage, StringComparison.Ordinal);
        Assert.DoesNotContain("Review and add to Case", afterPage, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ALetterheadPhotographPdfUploadOffersTheCaseItsPlateNames()
    {
        // The operator's case of 28 October 2026: an assessor's "Vehicle
        // Images" sheet carries letterhead text and the photographs. The text
        // layer files it as a file; the photographs are still read and
        // the plate offers the Case for staff to confirm.
        using var factory = new IntakeWebApplicationFactory(
            "Development",
            true,
            recognitionEngine: new FakeVrmRecognitionEngine("SH65HTL"));
        using var client = IntakeWebDriver.CreateClient(factory);
        var caseId = await ImageIntakeTestData.SeedInstructionCaseAsync(
            factory, client, "SH65 HTL", "LAIRD-IMAGES-01");

        var upload = await IntakeWebDriver.UploadAsync(
            client,
            "1_Images-V1.pdf",
            "application/pdf",
            IntakeTestEvidence.CreatePhotographPdf(
                2,
                letterhead: "Our Reference 26-1972727/2630559 Your Reference REB/49932/1 Date 26th Oct 2026 "
                    + "Vehicle Images VAT: 759313217 Email: enquiries@laird-assessors.com Page 1 of 1"),
            Guid.NewGuid().ToString("N"));
        var stagedReceiptId = IntakeWebDriver.ReceiptId(upload);
        var processed = await IntakeWebDriver.ProcessQueuedAsync(factory, upload);
        var receiptId = IntakeWebDriver.ReceiptId(processed);

        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var receipt = await scope.ServiceProvider.GetRequiredService<IIntakeReceiptQueries>()
                .GetAsync(receiptId, CancellationToken.None);
            Assert.NotNull(receipt);
            Assert.Contains(receipt!.Evidence, evidence => evidence.Signal == IntakeEvidenceSignals.RecognizedNonImageDocument);
            Assert.Equal(2, receipt.AssetRecords.Count(asset => asset.Kind == IntakeAssetKind.EmbeddedImage));
            Assert.Null(receipt.CurrentCaseId);
            Assert.Null(await scope.ServiceProvider.GetRequiredService<IUnidentifiedStore>()
                .GetByOriginAsync(UnidentifiedOrigin.Receipt(receiptId), CancellationToken.None));
        }

        // Filed as a file: no Image intake record and no folder, as for a
        // waiting image upload.
        Assert.Equal(0, await AllocationTestData.CountAsync(factory.Services, "ImageIntakes"));
        await AssertNoRecordFolderQueuedAsync(factory);

        var caseReference = await CaseReferenceAsync(factory, caseId);
        var statusPage = await IntakeWebDriver.GetHtmlAsync(client, $"/Upload/Status/{stagedReceiptId:D}");
        Assert.Contains("data-upload-phase=\"decision\"", statusPage, StringComparison.Ordinal);
        Assert.Contains($"data-upload-candidate=\"{caseReference}\"", statusPage, StringComparison.Ordinal);
        Assert.DoesNotContain("checked=\"checked\"", statusPage, StringComparison.Ordinal);
        Assert.DoesNotContain("data-upload-record", statusPage, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ManualUploadWithAUniqueImageMatchRegistersStraightAwayAndStillOffersTheCase()
    {
        using var factory = new IntakeWebApplicationFactory(
            "Development",
            true,
            recognitionEngine: new FakeVrmRecognitionEngine("AB12CDE"));
        using var client = IntakeWebDriver.CreateClient(factory);
        var caseId = await ImageIntakeTestData.SeedInstructionCaseAsync(
            factory, client, "AB12 CDE", "AUTO-ASSOC-01");

        var upload = await IntakeWebDriver.UploadAsync(
            client,
            "vehicle.png",
            "image/png",
            Convert.FromBase64String(MultiFormatFixture.TinyPngBase64),
            Guid.NewGuid().ToString("N"));
        var stagedReceiptId = IntakeWebDriver.ReceiptId(upload);
        _ = await IntakeWebDriver.ProcessQueuedAsync(factory, upload);

        // No 2-hour match wait: the manual upload registers unassigned Vehicle
        // images straight away while still offering the matched Case for staff
        // confirmation and surfacing the record on the Case page.
        Assert.Equal(1, await AllocationTestData.CountAsync(factory.Services, "ImageIntakes"));

        var caseReference = await CaseReferenceAsync(factory, caseId);
        var statusPage = await IntakeWebDriver.GetHtmlAsync(client, $"/Upload/Status/{stagedReceiptId:D}");
        Assert.Contains("data-upload-record", statusPage, StringComparison.Ordinal);
        Assert.Contains($"data-upload-candidate=\"{caseReference}\"", statusPage, StringComparison.Ordinal);
        Assert.DoesNotContain("checked=\"checked\"", statusPage, StringComparison.Ordinal);
        Assert.DoesNotContain("automatically associated with case", statusPage, StringComparison.Ordinal);
        Assert.DoesNotContain($"href=\"/Cases/{caseId:D}\"", statusPage, StringComparison.OrdinalIgnoreCase);

        var casePage = await IntakeWebDriver.GetHtmlAsync(client, $"/Cases/{caseId:D}");
        Assert.Contains("data-matching-unassigned-images", casePage, StringComparison.Ordinal);
        Assert.Contains(
            Pegasus.Web.Presentation.CaseWorkspaceLabels.Frame.MatchingUnassignedVehicleImages,
            WebUtility.HtmlDecode(casePage),
            StringComparison.Ordinal);
        Assert.Contains("AB12CDE-01", casePage, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AddToACaseLinksAndMergesARegisteredManualImageUpload()
    {
        using var factory = new IntakeWebApplicationFactory(
            "Development",
            true,
            recognitionEngine: new FakeVrmRecognitionEngine("AB12CDE"));
        using var client = IntakeWebDriver.CreateClient(factory);
        var caseId = await ImageIntakeTestData.SeedInstructionCaseAsync(
            factory, client, "AB12 CDE", "WAIT-ADD-01");
        await ImageIntakeTestData.ProcessCustodyAsync(factory, ExternalWorkKinds.CreateCaseCustody);

        var upload = await IntakeWebDriver.UploadAsync(
            client,
            "vehicle.png",
            "image/png",
            Convert.FromBase64String(MultiFormatFixture.TinyPngBase64),
            Guid.NewGuid().ToString("N"));
        var stagedReceiptId = IntakeWebDriver.ReceiptId(upload);
        var processed = await IntakeWebDriver.ProcessQueuedAsync(factory, upload);
        var receiptId = IntakeWebDriver.ReceiptId(processed);
        Assert.Equal(1, await AllocationTestData.CountAsync(factory.Services, "ImageIntakes"));
        await ImageIntakeTestData.ProcessImageCaseCustodyAsync(factory);
        var (receiptVersion, caseVersion) = await AttachmentVersionsAsync(factory, receiptId, caseId);

        var redirect = await PostAttachAsync(
            client,
            $"/Upload/Status/{stagedReceiptId:D}?handler=Attach",
            receiptId,
            caseId: caseId,
            operationId: Guid.NewGuid(),
            receiptVersion: receiptVersion,
            caseVersion: caseVersion);
        Assert.Equal(HttpStatusCode.Redirect, redirect);

        await AssertLinkedAsync(factory, receiptId, caseId);
        await using (var replay = factory.Services.CreateAsyncScope())
        {
            await IntakeWebDriver.ReplayCompletedWorkAsync(replay.ServiceProvider, receiptId);
        }
        await ImageIntakeTestData.ProcessCustodyAsync(factory, ExternalWorkKinds.MergeImageCaseCustody);

        await using (var afterDb = await (await factory.DatabaseAsync).CreateContextAsync())
        {
            var versions = await (
                from occurrence in afterDb.Set<DocumentOccurrenceEntity>().AsNoTracking()
                join version in afterDb.Set<DocumentVersionEntity>().AsNoTracking()
                    on occurrence.VersionId equals version.Id
                where occurrence.CaseId == caseId
                    && occurrence.SemanticRole == Pegasus.Core.Documents.DocumentSemanticRole.Image
                select version).ToArrayAsync();
            var filed = Assert.Single(versions);
            Assert.Equal(Pegasus.Core.Documents.DocumentCustodyStatus.Confirmed, filed.CustodyStatus);
        }
        Assert.Equal(1, await AllocationTestData.CountAsync(factory.Services, "ImageIntakes"));
        await using var scope = factory.Services.CreateAsyncScope();
        var detail = await scope.ServiceProvider.GetRequiredService<IImageIntakeQueries>()
            .GetByOriginReceiptAsync(receiptId, CancellationToken.None);
        Assert.NotNull(detail);
        Assert.Equal(ImageInitiatedCaseState.MergedIntoInstructionCase, detail!.State);
        Assert.Equal(caseId, detail.MergedIntoCaseId);

        // Once merged, the Case page no longer shows the unassigned-images notice.
        var casePage = await IntakeWebDriver.GetHtmlAsync(client, $"/Cases/{caseId:D}");
        Assert.DoesNotContain("data-matching-unassigned-images", casePage, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AddToACaseLinksAndMergesARegisteredManualImageGroup()
    {
        using var factory = new IntakeWebApplicationFactory(
            "Development",
            true,
            recognitionEngine: new FakeVrmRecognitionEngine("AB12CDE"));
        using var client = IntakeWebDriver.CreateClient(factory);
        var caseId = await ImageIntakeTestData.SeedInstructionCaseAsync(
            factory, client, "AB12 CDE", "WAIT-GROUP-01");
        await ImageIntakeTestData.ProcessCustodyAsync(factory, ExternalWorkKinds.CreateCaseCustody);
        await using (var setupDb = await (await factory.DatabaseAsync).CreateContextAsync())
        {
            await setupDb.Cases.Where(value => value.Id == caseId).ExecuteUpdateAsync(update => update
                .SetProperty(value => value.ImagesComplete, false));
        }
        var caseReference = await CaseReferenceAsync(factory, caseId);

        var png = Convert.FromBase64String(MultiFormatFixture.TinyPngBase64);
        var form = await IntakeWebDriver.GetUploadFormTokensAsync(client);
        var upload = await IntakeWebDriver.PostUploadManyAsync(
            client,
            form.AntiforgeryToken,
            form.ExternalReceiptToken,
            Enumerable.Range(0, 5)
                .Select(index => ($"IMG_{8096 + index}.png", "image/png", (byte[])[.. png, (byte)index]))
                .ToArray());
        var groupId = Guid.Parse(upload.Location!.OriginalString.Split('/').Last());
        _ = await IntakeWebDriver.ProcessQueuedAsync(factory, upload);
        await using (var sweep = factory.Services.CreateAsyncScope())
        {
            await IntakeWebDriver.ReconcileGroupedImageIntakeAsync(sweep.ServiceProvider);
        }

        // All five images register as one Vehicle images group straight away
        // and still offer Add to an existing case to link and merge them.
        Assert.Equal(1, await AllocationTestData.CountAsync(factory.Services, "ImageIntakes"));
        await ImageIntakeTestData.ProcessImageCaseCustodyAsync(factory);
        var confirmation = await ConfirmGroupAttachAsync(factory, client, groupId, caseId, caseReference);
        Assert.Equal(HttpStatusCode.Redirect, confirmation.StatusCode);
        var memberReceiptIds = confirmation.ReceiptVersions.Keys.ToArray();
        Assert.Equal(5, memberReceiptIds.Length);

        await Task.WhenAll(memberReceiptIds.Select(async receiptId =>
        {
            await AssertLinkedAsync(factory, receiptId, caseId);
            await using var replay = factory.Services.CreateAsyncScope();
            await IntakeWebDriver.ReplayCompletedWorkAsync(replay.ServiceProvider, receiptId);
        }));
        await ImageIntakeTestData.ProcessCustodyAsync(factory, ExternalWorkKinds.MergeImageCaseCustody);

        await using (var afterDb = await (await factory.DatabaseAsync).CreateContextAsync())
        {
            var versions = await (
                from occurrence in afterDb.Set<DocumentOccurrenceEntity>().AsNoTracking()
                join version in afterDb.Set<DocumentVersionEntity>().AsNoTracking()
                    on occurrence.VersionId equals version.Id
                where occurrence.CaseId == caseId
                    && occurrence.SemanticRole == Pegasus.Core.Documents.DocumentSemanticRole.Image
                select version).ToArrayAsync();
            Assert.Equal(5, versions.Length);
            Assert.All(versions, version =>
                Assert.Equal(Pegasus.Core.Documents.DocumentCustodyStatus.Confirmed, version.CustodyStatus));
            Assert.True((await afterDb.Cases.AsNoTracking().SingleAsync(value => value.Id == caseId)).ImagesComplete);
        }

        Assert.Equal(1, await AllocationTestData.CountAsync(factory.Services, "ImageIntakes"));
    }

    private static async Task AssertNoRecordFolderQueuedAsync(IntakeWebApplicationFactory factory)
    {
        await using var context = await (await factory.DatabaseAsync).CreateContextAsync();
        Assert.False(await context.ExternalWorkItems.AsNoTracking()
            .AnyAsync(item => item.Kind == ExternalWorkKinds.CreateImageCaseCustody));
    }

    [Fact]
    public async Task AttachWithoutAResolvableReferenceFailsClosed()
    {
        using var factory = new IntakeWebApplicationFactory();
        using var client = IntakeWebDriver.CreateClient(factory);

        var email = IntakeTestEvidence.CreateEmail(
            "unmatched-failclosed.eml",
            "QDOS instruction\r\nClaimant Name: Closed Claimant\r\nClaim Number: CLOSED-01\r\nVehicle Registration: EF56 GHJ");
        var upload = await IntakeWebDriver.UploadAsync(
            client, email.FileName, email.MediaType, email.Content);
        var stagedReceiptId = IntakeWebDriver.ReceiptId(upload);
        var processed = await IntakeWebDriver.ProcessQueuedAsync(factory, upload);
        var receiptId = IntakeWebDriver.ReceiptId(processed);
        var (receiptVersion, _) = await AttachmentVersionsAsync(factory, receiptId, null);

        var operationId = Guid.NewGuid();
        var token = await IntakeWebDriver.GetAntiforgeryTokenAsync(client);
        using var response = await client.PostAsync(
            $"/Upload/Status/{stagedReceiptId:D}?handler=Attach",
            new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["__RequestVerificationToken"] = token,
                ["receiptId"] = receiptId.ToString("D"),
                ["reference"] = "NO-SUCH-CASE",
                ["operationId"] = operationId.ToString("D"),
                ["receiptVersion"] = receiptVersion.ToString(CultureInfo.InvariantCulture)
            }));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var failedPage = await response.Content.ReadAsStringAsync();
        Assert.Contains("No single viable case matched", failedPage, StringComparison.Ordinal);
        Assert.DoesNotContain("Reason for adding to this case", failedPage, StringComparison.Ordinal);
        // The same page operation is kept for the corrected decision.
        Assert.Contains(operationId.ToString("D"), failedPage, StringComparison.Ordinal);

        // The failed typed first step is a recoverable form error, not a
        // redirect that drops the staff decision they need to correct.
        await using var scope = factory.Services.CreateAsyncScope();
        var receipt = await scope.ServiceProvider
            .GetRequiredService<IIntakeReceiptQueries>()
            .GetAsync(receiptId, CancellationToken.None);
        Assert.Null(receipt!.CurrentCaseId);
    }

    private static async Task<string> CaseReferenceAsync(
        IntakeWebApplicationFactory factory,
        Guid caseId)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var workflow = await scope.ServiceProvider
            .GetRequiredService<ICaseWorkflowStore>()
            .GetAsync(caseId, CancellationToken.None);
        return workflow!.Identity.Reference;
    }

    [Fact]
    public async Task AnUndecidedGroupShowsOneSubmissionDecisionInsteadOfPerFileOffers()
    {
        // No readable VRM: automation abstains, both members go to
        // Unidentified, and the submission needs one staff decision.
        using var factory = new IntakeWebApplicationFactory(
            "Development",
            true,
            recognitionEngine: new FakeVrmRecognitionEngine());
        using var client = IntakeWebDriver.CreateClient(factory);

        var form = await IntakeWebDriver.GetUploadFormTokensAsync(client);
        var upload = await IntakeWebDriver.PostUploadManyAsync(
            client,
            form.AntiforgeryToken,
            form.ExternalReceiptToken,
            [
                ("overview.png", "image/png", Convert.FromBase64String(MultiFormatFixture.TinyPngBase64)),
                ("close-up.png", "image/png", Convert.FromBase64String(MultiFormatFixture.TinyPngBase64))
            ]);
        Assert.Equal(HttpStatusCode.Redirect, upload.StatusCode);
        var groupId = Guid.Parse(upload.Location!.OriginalString.Split('/').Last());
        Guid[] stagedReceiptIds;
        await using (var lookupScope = factory.Services.CreateAsyncScope())
        {
            var group = await lookupScope.ServiceProvider
                .GetRequiredService<IIntakeSubmissionGroupStore>()
                .GetAsync(groupId)
                ?? throw new InvalidOperationException("The upload group was not persisted.");
            stagedReceiptIds = group.Members
                .OrderBy(member => member.Ordinal)
                .Select(member => member.StagedReceiptId)
                .ToArray();
        }

        // The normal test helper drains whichever same-due work item the
        // store chooses next. Dispatch both members first, then process their
        // recorded submission order so the rail's U references are stable.
        await using (var dispatchScope = factory.Services.CreateAsyncScope())
        {
            var dispatcher = new DispatchPendingIntakeWork(
                dispatchScope.ServiceProvider.GetRequiredService<IIntakeWorkStore>(),
                new IntakeWebDriver.NoOpIntakeWorkEnqueuer(),
                dispatchScope.ServiceProvider.GetRequiredService<TimeProvider>());
            Assert.Equal(2, await dispatcher.ExecuteAsync(2));
        }

        await using (var processScope = factory.Services.CreateAsyncScope())
        {
            var processor = IntakeWebDriver.CreateProcessor(processScope.ServiceProvider);
            await processor.ExecuteAsync(stagedReceiptIds[0]);
            await processor.ExecuteAsync(stagedReceiptIds[1]);
        }

        await using (var reconcileScope = factory.Services.CreateAsyncScope())
        {
            await IntakeWebDriver.ReconcileGroupedImageIntakeAsync(reconcileScope.ServiceProvider);
        }

        var groupPage = await IntakeWebDriver.GetHtmlAsync(client, $"/Upload/Group/{groupId:D}");
        Assert.Contains("data-upload-phase=\"decision\"", groupPage, StringComparison.Ordinal);
        Assert.Contains("Find the right Case", groupPage, StringComparison.Ordinal);
        // Exactly one decision surface: one Review action for the whole
        // upload and no per-file offers. The images the upload left in its one
        // Unidentified item get one Register images form for the whole upload,
        // never one per file.
        Assert.Single(SplitOccurrences(groupPage, "data-upload-review-button"));
        Assert.DoesNotContain(">Create a case<", groupPage, StringComparison.Ordinal);
        Assert.DoesNotContain(">Review<", groupPage, StringComparison.Ordinal);
        Assert.Single(SplitOccurrences(groupPage, "data-upload-register-open"));
        Assert.Single(SplitOccurrences(groupPage, "name=\"vehicleRegistration\""));
        Assert.Single(SplitOccurrences(groupPage, "name=\"reason\""));
        // Image members are inspected through the inline image route.
        Assert.Contains("/Image", groupPage, StringComparison.Ordinal);
        Assert.Contains("data-upload-inspect=\"1\"", groupPage, StringComparison.Ordinal);
        // Leaving and discarding stay separate from the primary flow.
        Assert.Contains("data-upload-leave", groupPage, StringComparison.Ordinal);
        Assert.Contains("data-upload-dialog=\"upload-discard\"", groupPage, StringComparison.Ordinal);
        Assert.Contains("name=\"consequencesConfirmed\"", groupPage, StringComparison.Ordinal);
    }

    /// <summary>
    /// A terminal group poll reads each member's whole receipt once, and the
    /// case suggestions may read them again. It once read each member's
    /// receipt a second time to build the member's outcome, which is why a
    /// three-file group cost seven whole-receipt reads here (three for the
    /// members, three for their outcomes and one for the suggestions' first
    /// receipt, which finds no candidate and stops). It now costs four: the
    /// three members' reads and that one suggestion read. This fixture's
    /// images have no readable registration, so no Case is a candidate and
    /// the suggestions stop at the first receipt. The drawn page adds one
    /// batched read of the members for the Register images offer,
    /// whose Unidentified item context reads every member in one statement,
    /// so the ceiling is five whatever the group's size.
    /// </summary>
    [Fact]
    public async Task ATerminalGroupPollReadsEachMembersReceiptOnce()
    {
        var counter = new SqlStatementCounter();
        using var factory = new IntakeWebApplicationFactory(
            "Development",
            true,
            recognitionEngine: new FakeVrmRecognitionEngine(),
            commandInterceptor: counter);
        using var client = IntakeWebDriver.CreateClient(factory);
        var png = Convert.FromBase64String(MultiFormatFixture.TinyPngBase64);
        var form = await IntakeWebDriver.GetUploadFormTokensAsync(client);
        var upload = await IntakeWebDriver.PostUploadManyAsync(
            client,
            form.AntiforgeryToken,
            form.ExternalReceiptToken,
            [
                ("overview.png", "image/png", png),
                ("close-up.png", "image/png", png),
                ("rear.png", "image/png", png)
            ]);
        Assert.Equal(HttpStatusCode.Redirect, upload.StatusCode);
        var groupId = Guid.Parse(upload.Location!.OriginalString.Split('/').Last());
        await IntakeWebDriver.ProcessQueuedAsync(factory, upload);
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            await IntakeWebDriver.ReconcileGroupedImageIntakeAsync(scope.ServiceProvider);
        }

        counter.Reset();
        var page = await IntakeWebDriver.GetHtmlAsync(client, $"/Upload/Group/{groupId:D}");

        Assert.Contains("data-upload-phase=\"decision\"", page, StringComparison.Ordinal);
        Assert.InRange(counter.WholeReceiptReads(), 0, 5);
    }

    [Fact]
    public async Task AnUnmatchedEmailGroupShowsCancelWithoutImageRegistration()
    {
        using var factory = new IntakeWebApplicationFactory();
        using var client = IntakeWebDriver.CreateClient(factory);

        var firstEmail = IntakeTestEvidence.CreateEmail(
            "unmatched-group-first.eml",
            "QDOS instruction\r\nClaimant Name: Group Claimant\r\nClaim Number: UNMATCHED-GROUP-01\r\nVehicle Registration: CD34 EFG");
        var secondEmail = IntakeTestEvidence.CreateEmail(
            "unmatched-group-second.eml",
            "QDOS instruction\r\nClaimant Name: Group Claimant\r\nClaim Number: UNMATCHED-GROUP-02\r\nVehicle Registration: CD34 EFG");
        var form = await IntakeWebDriver.GetUploadFormTokensAsync(client);
        var upload = await IntakeWebDriver.PostUploadManyAsync(
            client,
            form.AntiforgeryToken,
            form.ExternalReceiptToken,
            [
                (firstEmail.FileName, firstEmail.MediaType, firstEmail.Content),
                (secondEmail.FileName, secondEmail.MediaType, secondEmail.Content)
            ]);
        Assert.Equal(HttpStatusCode.Redirect, upload.StatusCode);
        var groupId = Guid.Parse(upload.Location!.OriginalString.Split('/').Last());

        await IntakeWebDriver.ProcessQueuedAsync(factory, upload);

        var groupPage = await IntakeWebDriver.GetHtmlAsync(client, $"/Upload/Group/{groupId:D}");
        Assert.Contains("data-upload-phase=\"decision\"", groupPage, StringComparison.Ordinal);
        Assert.Contains("Review and add to Case", groupPage, StringComparison.Ordinal);
        Assert.Contains("data-upload-leave", groupPage, StringComparison.Ordinal);
        Assert.Contains(">Leave undecided</a>", groupPage, StringComparison.Ordinal);
        Assert.DoesNotContain("data-upload-record", groupPage, StringComparison.Ordinal);
        Assert.DoesNotContain("name=\"vehicleRegistration\"", groupPage, StringComparison.Ordinal);
    }

    /// <summary>
    /// A Leave post on an upload whose Leave declines no image match writes
    /// nothing and returns to Upload, as the plain link the page shows there
    /// does.
    /// </summary>
    [Fact]
    public async Task ALeavePostWhereLeaveDeclinesNoImageMatchWritesNothingAndReturnsToUpload()
    {
        using var factory = new IntakeWebApplicationFactory();
        using var client = IntakeWebDriver.CreateClient(factory);
        var firstEmail = IntakeTestEvidence.CreateEmail(
            "leave-group-first.eml",
            "QDOS instruction\r\nClaimant Name: Leave Claimant\r\nClaim Number: LEAVE-GROUP-01\r\nVehicle Registration: CD34 EFG");
        var secondEmail = IntakeTestEvidence.CreateEmail(
            "leave-group-second.eml",
            "QDOS instruction\r\nClaimant Name: Leave Claimant\r\nClaim Number: LEAVE-GROUP-02\r\nVehicle Registration: CD34 EFG");
        var form = await IntakeWebDriver.GetUploadFormTokensAsync(client);
        var upload = await IntakeWebDriver.PostUploadManyAsync(
            client,
            form.AntiforgeryToken,
            form.ExternalReceiptToken,
            [
                (firstEmail.FileName, firstEmail.MediaType, firstEmail.Content),
                (secondEmail.FileName, secondEmail.MediaType, secondEmail.Content)
            ]);
        Assert.Equal(HttpStatusCode.Redirect, upload.StatusCode);
        var groupId = Guid.Parse(upload.Location!.OriginalString.Split('/').Last());
        await IntakeWebDriver.ProcessQueuedAsync(factory, upload);
        var groupPage = await IntakeWebDriver.GetHtmlAsync(client, $"/Upload/Group/{groupId:D}");
        Assert.Contains(">Leave undecided</a>", groupPage, StringComparison.Ordinal);
        long versionBefore;
        await using (var before = factory.Services.CreateAsyncScope())
        {
            versionBefore = (await before.ServiceProvider.GetRequiredService<IIntakeSubmissionGroupStore>()
                .GetAsync(groupId, CancellationToken.None))!.Version;
        }

        var token = await IntakeWebDriver.GetAntiforgeryTokenAsync(client);
        using var leave = await client.PostAsync(
            $"/Upload/Group/{groupId:D}?handler=Leave",
            new FormUrlEncodedContent(new Dictionary<string, string> { ["__RequestVerificationToken"] = token }));

        Assert.Equal(HttpStatusCode.Redirect, leave.StatusCode);
        Assert.Equal("/Upload", leave.Headers.Location!.OriginalString);
        await using var scope = factory.Services.CreateAsyncScope();
        var group = await scope.ServiceProvider.GetRequiredService<IIntakeSubmissionGroupStore>()
            .GetAsync(groupId, CancellationToken.None);
        Assert.Null(group!.ImageMatchDeclined);
        Assert.Equal(versionBefore, group.Version);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TheFirstWorkerCompletionSeesTheWholeUploadAndCannotInterruptItsLinks(bool sameBytes)
    {
        using var factory = new IntakeWebApplicationFactory(
            "Development", true, recognitionEngine: new FakeVrmRecognitionEngine());
        using var client = IntakeWebDriver.CreateClient(factory);
        var (groupId, caseId, reference) = await PrepareGroupAttachmentAsync(factory, client, sameBytes);
        // The host discards queue publications. Finish creating the Case folder
        // before staff review the version, or the first photograph stays pending.
        await ImageIntakeTestData.ProcessCustodyAsync(factory, ExternalWorkKinds.CreateCaseCustody);
        await using var db = await (await factory.DatabaseAsync).CreateContextAsync();
        var target = await db.Cases.AsNoTracking().SingleAsync(item => item.Id == caseId);
        Assert.Equal("confirmed", target.CustodyState);
        Assert.False(string.IsNullOrWhiteSpace(target.CustodyRootRemoteId));
        Assert.False(target.ImagesComplete);

        var worker = new FileFirstMemberImmediately(factory, groupId, caseId);
        var custodyCalls = new CustodyCallsRefused();
        using var attachmentFactory = factory.WithWebHostBuilder(builder =>
            builder.ConfigureServices(services =>
            {
                services.RemoveAll<ICaseArtifactCustody>();
                services.AddSingleton<ICaseArtifactCustody>(custodyCalls);
                services.RemoveAll<IIntakeWorkEnqueuer>();
                services.AddSingleton<IIntakeWorkEnqueuer>(worker);
            }));
        using var attachmentClient = attachmentFactory.CreateClient(
            new Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        var confirmation = await ConfirmGroupAttachAsync(factory, attachmentClient, groupId, caseId, reference);

        // The enqueuer runs the real Worker before returning to LinkIntake.
        // With a transaction per member, it saw only one link, advanced the
        // Case and invalidated the reviewed version for the next member.
        Assert.True(worker.VersionAfterFiling > worker.VersionBeforeFiling);
        Assert.Equal(confirmation.CaseVersion + 2, worker.VersionBeforeFiling);
        Assert.Equal(2, worker.LinksBeforeFiling);
        Assert.Equal(UnidentifiedState.Resolved, worker.StateBeforeFiling);
        Assert.Equal(HttpStatusCode.Redirect, confirmation.StatusCode);
        Assert.Equal(0, custodyCalls.Calls);
        Assert.Equal(2, worker.Enqueued.Count);
        Assert.Equal(2, worker.Enqueued.Distinct().Count());

        var ids = confirmation.ReceiptVersions.Keys.ToArray();
        var completion = await db.IntakeMutationHistory.AsNoTracking().SingleAsync(item =>
            item.IntakeReceiptId == ids[0] && item.CaseId == caseId
            && item.EventType == "intake_case_evidence_promotion_completed");
        Assert.Equal(worker.VersionBeforeFiling, completion.BeforeCaseVersion);
        Assert.Equal(worker.VersionAfterFiling, completion.AfterCaseVersion);
        Assert.True(await db.Cases.AnyAsync(item => item.Id == caseId && item.ImagesComplete));
        Assert.Equal(2, await db.IntakeMutationHistory.CountAsync(item =>
            ids.Contains(item.IntakeReceiptId) && item.CaseId == caseId && item.EventType == "intake_case_linked"));
        foreach (var id in ids)
        {
            await AssertLinkedAsync(factory, id, caseId);
        }
        await using var scope = factory.Services.CreateAsyncScope();
        await IntakeWebDriver.ReplayLinkedFilingAsync(scope.ServiceProvider, ids[1]);
        var groupItem = await scope.ServiceProvider.GetRequiredService<IUnidentifiedStore>()
            .GetByOriginAsync(UnidentifiedOrigin.SubmissionGroup(groupId), CancellationToken.None);
        Assert.NotNull(groupItem);
        Assert.Equal(UnidentifiedResolutionTargetKind.InstructionCase, groupItem.ResolutionTargetKind);
        Assert.Equal(caseId.ToString("N"), groupItem.ResolutionTargetId);
        var afterPage = await IntakeWebDriver.GetHtmlAsync(client, $"/Upload/Group/{groupId:D}");
        Assert.DoesNotContain("data-upload-phase=\"decision\"", afterPage, StringComparison.Ordinal);
        Assert.Contains("Added to Case", afterPage, StringComparison.Ordinal);
        Assert.Contains($"href=\"/Cases/{caseId:D}\"", afterPage, StringComparison.Ordinal);
        Assert.DoesNotContain("name=\"reason\"", afterPage, StringComparison.Ordinal);

        var historyCount = await db.IntakeMutationHistory.CountAsync();
        Assert.Equal(HttpStatusCode.Redirect,
            await RetryGroupAttachmentAsync(attachmentClient, groupId, caseId, reference, confirmation));
        Assert.Equal(historyCount, await db.IntakeMutationHistory.CountAsync());
        Assert.Equal(2, worker.Enqueued.Count);
        Assert.Equal(1, await db.UnidentifiedHistory.CountAsync(item =>
            item.UnidentifiedItemId == groupItem.Id && item.NewState == nameof(UnidentifiedState.Resolved)));
    }

    [Theory]
    [InlineData(false, 2)]
    [InlineData(true, 1)]
    public async Task FailureBeforeCommitRollsBackEveryLinkAndTheSameFormCanRetryEvenIfTheCommitReplyIsLost(
        bool sameBytes, int expectedFiled)
    {
        using var factory = new IntakeWebApplicationFactory(
            "Development", true, recognitionEngine: new FakeVrmRecognitionEngine());
        using var client = IntakeWebDriver.CreateClient(factory);
        var (groupId, caseId, reference) = await PrepareGroupAttachmentAsync(factory, client, sameBytes);
        var worker = new FileFirstMemberImmediately(factory, groupId, caseId);
        var faults = new InterruptGroupCommit(caseId);
        using var attachmentFactory = factory.WithWebHostBuilder(builder =>
            builder.ConfigureServices(services =>
            {
                services.RemoveAll<IIntakeWorkEnqueuer>();
                services.AddSingleton<IIntakeWorkEnqueuer>(worker);
                services.ConfigureDbContext<PegasusDbContext>(
                    options => options.AddInterceptors(faults), ServiceLifetime.Singleton);
            }));
        using var attachmentClient = attachmentFactory.CreateClient(
            new Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        await using var db = await (await factory.DatabaseAsync).CreateContextAsync();
        var historyCount = await db.IntakeMutationHistory.CountAsync();
        var confirmation = await ConfirmGroupAttachAsync(factory, attachmentClient, groupId, caseId, reference);
        Assert.True(faults.InterruptedBeforeCommit);
        var ids = confirmation.ReceiptVersions.Keys.ToArray();
        var filings =
            from filing in db.Set<CaseImageFilingEntity>().AsNoTracking()
            join asset in db.IntakeAssets on filing.IntakeAssetId equals asset.Id
            where filing.CaseId == caseId && ids.Contains(asset.IntakeReceiptId)
            select new { asset.IntakeReceiptId, filing.OwnsHash, filing.VersionId, filing.ReleasedAtUtc };
        Assert.Empty(await filings.ToListAsync());
        Assert.Equal(HttpStatusCode.OK, confirmation.StatusCode);
        Assert.Contains("Nothing from this submission could be added to that case.", confirmation.Body, StringComparison.Ordinal);
        Assert.Contains("data-dialog=\"upload-confirm\" data-dialog-open-on-load=\"true\"", confirmation.Body, StringComparison.Ordinal);
        Assert.Equal(2, SplitOccurrences(GroupAttachForm(confirmation.Body), "name=\"receiptVersions[").Count());
        Assert.Equal(confirmation.CaseVersion, await CaseVersionAsync(factory, caseId));
        Assert.Equal(historyCount, await db.IntakeMutationHistory.CountAsync());
        Assert.Empty(worker.Enqueued);
        await using var scope = factory.Services.CreateAsyncScope();
        var unidentified = scope.ServiceProvider.GetRequiredService<IUnidentifiedStore>();
        var origin = UnidentifiedOrigin.SubmissionGroup(groupId);
        Assert.Equal(UnidentifiedState.Open, (await unidentified.GetByOriginAsync(origin, CancellationToken.None))!.State);
        foreach (var (id, version) in confirmation.ReceiptVersions)
        {
            var receipt = await scope.ServiceProvider.GetRequiredService<IIntakeReceiptQueries>()
                .GetAsync(id, CancellationToken.None);
            Assert.Null(receipt!.CurrentCaseId);
            Assert.Equal(version, receipt.Version);
            Assert.Empty(await FiledDocumentsAsync(factory, id, caseId));
        }

        // The second write commits but the caller loses the reply. Only a
        // fresh read of the identical links can acknowledge this as success.
        Assert.Equal(HttpStatusCode.Redirect,
            await RetryGroupAttachmentAsync(attachmentClient, groupId, caseId, reference, confirmation));
        Assert.True(faults.InterruptedAfterCommit);
        Assert.Empty(worker.Enqueued);
        Assert.Equal(UnidentifiedState.Resolved, (await unidentified.GetByOriginAsync(origin, CancellationToken.None))!.State);
        foreach (var id in ids)
        {
            await AssertLinkedAsync(factory, id, caseId);
        }

        // The lost acknowledgement prevented the direct handoff. Both links
        // reach the sweep, but an already-held picture completes without a filing.
        var replay = await ActivatorUtilities.CreateInstance<ReplayCaseFilings>(scope.ServiceProvider).ExecuteAsync(50);
        Assert.Equal(2, replay.Candidates);
        Assert.Equal(expectedFiled, replay.Filed);
        Assert.Equal(0, replay.Failures);
        var decisions = await filings.ToListAsync();
        Assert.Equal(expectedFiled, decisions.Count(item => item.OwnsHash));
        foreach (var id in ids)
        {
            var decision = Assert.Single(decisions, item => item.IntakeReceiptId == id);
            Assert.Null(decision.ReleasedAtUtc);
            var documents = await FiledDocumentsAsync(factory, id, caseId);
            if (decision.OwnsHash)
            {
                Assert.Equal(Assert.Single(documents).VersionId, decision.VersionId);
            }
            else
            {
                Assert.Null(decision.VersionId);
                Assert.Empty(documents);
                Assert.Single(await db.IntakeMutationHistory.Where(item => item.IntakeReceiptId == id
                    && item.CaseId == caseId && item.EventType == "intake_case_evidence_promotion_completed")
                    .ToListAsync());
            }
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task WorkingMemberWithAnOpenSiblingWithholdsTheGroupDecision(bool offerCreation)
    {
        using var factory = new IntakeWebApplicationFactory(
            "Development",
            true,
            recognitionEngine: new FakeVrmRecognitionEngine());
        using var uploadClient = IntakeWebDriver.CreateClient(factory);
        var form = await IntakeWebDriver.GetUploadFormTokensAsync(uploadClient);
        var upload = await IntakeWebDriver.PostUploadManyAsync(
            uploadClient,
            form.AntiforgeryToken,
            form.ExternalReceiptToken,
            [
                ("overview.png", "image/png", Convert.FromBase64String(MultiFormatFixture.TinyPngBase64)),
                ("close-up.png", "image/png", Convert.FromBase64String(MultiFormatFixture.TinyPngBase64))
            ]);
        var groupId = Guid.Parse(upload.Location!.OriginalString.Split('/').Last());
        await IntakeWebDriver.ProcessQueuedAsync(factory, upload);

        IntakeSubmissionGroup group;
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            group = (await scope.ServiceProvider
                .GetRequiredService<IIntakeSubmissionGroupStore>()
                .GetAsync(groupId, CancellationToken.None))!;
        }

        using var pageFactory = factory.WithWebHostBuilder(builder =>
            builder.ConfigureServices(services =>
            {
                services.RemoveAll<IUploadOutcomeQueries>();
                services.AddSingleton<IUploadOutcomeQueries>(
                    new WorkingAndOpenGroupOutcomes(group.Members[0].StagedReceiptId, offerCreation));
            }));
        using var pageClient = pageFactory.CreateClient();

        var html = await IntakeWebDriver.GetHtmlAsync(pageClient, $"/Upload/Group/{groupId:D}");

        Assert.Contains("data-auto-refresh=\"2000\"", html, StringComparison.Ordinal);
        // Still processing: the decision waits, and nothing is offered per file.
        Assert.Contains("data-upload-phase=\"pending\"", html, StringComparison.Ordinal);
        Assert.DoesNotContain("data-upload-phase=\"decision\"", html, StringComparison.Ordinal);
        Assert.DoesNotContain("Review and add to Case", html, StringComparison.Ordinal);
        Assert.DoesNotContain("data-upload-search", html, StringComparison.Ordinal);
        Assert.DoesNotContain("Review new Case proposal", html, StringComparison.Ordinal);
        Assert.DoesNotContain("data-upload-dialog=\"upload-discard\"", html, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("processing")]
    [InlineData("all-failed")]
    [InlineData("missing-receipt")]
    [InlineData("missing-member")]
    [InlineData("omitted-ready-member")]
    [InlineData("different-case")]
    [InlineData("different-operation")]
    [InlineData("stale-member")]
    public async Task IncompleteGroupPostChangesNoAssociationOrHistory(string condition)
    {
        using var factory = new IntakeWebApplicationFactory(
            "Development", true, recognitionEngine: new FakeVrmRecognitionEngine());
        using var client = IntakeWebDriver.CreateClient(factory);
        var caseId = await ImageIntakeTestData.SeedInstructionCaseAsync(
            factory, client, "XY34 ZZZ", "GROUP-READINESS-01");
        var firstEmail = IntakeTestEvidence.CreateEmail("first-instruction.eml",
            "QDOS instruction\r\nClaimant Name: Attach Claimant\r\nClaim Number: GROUP-DOC-01\r\nVehicle Registration: CD34 EFG");
        var secondEmail = IntakeTestEvidence.CreateEmail("second-instruction.eml",
            "QDOS instruction\r\nClaimant Name: Attach Claimant\r\nClaim Number: GROUP-DOC-02\r\nVehicle Registration: CD34 EFG");
        (string, string, byte[])[] files = condition is "different-case" or "different-operation" or "stale-member"
            ? [(firstEmail.FileName, firstEmail.MediaType, firstEmail.Content),
               (secondEmail.FileName, secondEmail.MediaType, secondEmail.Content)]
            : [("overview.png", "image/png", Convert.FromBase64String(MultiFormatFixture.TinyPngBase64)),
               ("close-up.png", "image/png", Convert.FromBase64String(MultiFormatFixture.TinyPngBase64))];
        var form = await IntakeWebDriver.GetUploadFormTokensAsync(client);
        var upload = await IntakeWebDriver.PostUploadManyAsync(client,
            form.AntiforgeryToken, form.ExternalReceiptToken, files);
        var groupId = Guid.Parse(upload.Location!.OriginalString.Split('/').Last());
        await IntakeWebDriver.ProcessQueuedAsync(factory, upload);
        await using var scope = factory.Services.CreateAsyncScope();
        await IntakeWebDriver.ReconcileGroupedImageIntakeAsync(scope.ServiceProvider);
        var group = (await scope.ServiceProvider.GetRequiredService<IIntakeSubmissionGroupStore>()
            .GetAsync(groupId, CancellationToken.None))!;
        var statuses = scope.ServiceProvider.GetRequiredService<IQueuedIntakeStatusQueries>();
        var receipts = scope.ServiceProvider.GetRequiredService<IIntakeReceiptQueries>();
        var before = new List<IntakeReceipt>();
        foreach (var member in group.Members)
        {
            var status = (await statuses.GetAsync(member.StagedReceiptId, CancellationToken.None))!;
            before.Add((await receipts.GetAsync(status.ProcessedReceiptId!.Value, CancellationToken.None))!);
        }
        var reviewedVersions = before.ToDictionary(receipt => receipt.Id, receipt => receipt.Version);
        await using var db = await scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>()
            .CreateDbContextAsync();
        var sibling = group.Members[1].StagedReceiptId;
        if (condition == "processing")
        {
            await db.Database.ExecuteSqlInterpolatedAsync(
                $"UPDATE IntakeWorkItems SET State = {"processing"} WHERE StagedReceiptId = {sibling}");
        }
        else if (condition == "all-failed")
        {
            foreach (var member in group.Members)
            {
                var memberStagedId = member.StagedReceiptId;
                await db.Database.ExecuteSqlInterpolatedAsync(
                    $"UPDATE IntakeWorkItems SET State = {"failed"}, ProcessedReceiptId = NULL, FailureCode = {"processing_failed"} WHERE StagedReceiptId = {memberStagedId}");
            }
        }
        else if (condition == "missing-receipt")
        {
            var unavailableReceipt = Guid.NewGuid();
            await db.Database.ExecuteSqlInterpolatedAsync(
                $"UPDATE IntakeWorkItems SET ProcessedReceiptId = {unavailableReceipt} WHERE StagedReceiptId = {sibling}");
        }
        else if (condition == "missing-member")
        {
            await db.Database.ExecuteSqlInterpolatedAsync(
                $"UPDATE IntakeSubmissionGroups SET ExpectedMemberCount = ExpectedMemberCount + 1 WHERE Id = {groupId}");
        }
        else if (condition == "stale-member")
        {
            await db.Database.ExecuteSqlInterpolatedAsync(
                $"UPDATE IntakeReceipts SET Version = Version + 1 WHERE Id = {before[1].Id}");
        }
        else if (condition is "different-case" or "different-operation")
        {
            var priorCaseId = condition == "different-case"
                ? await ImageIntakeTestData.SeedInstructionCaseAsync(factory, client, "EF56 HJK", "GROUP-OTHER-01")
                : caseId;
            var actor = ActionActor.Staff(DevelopmentOfflineIdentity.AdministratorId, [StaffRole.Administrator]);
            var lease = await scope.ServiceProvider.GetRequiredService<CaseEditLeases>().ClaimAsync(
                new(priorCaseId, await CaseVersionAsync(factory, priorCaseId), actor, "group-prior-decision-lease"),
                CancellationToken.None);
            await scope.ServiceProvider.GetRequiredService<ILinkIntake>().ExecuteAsync(
                new(before[1].Id, priorCaseId, before[1].Version, lease.Version, lease.Token, actor,
                    "group-prior-decision", "Staff previously associated this separate instruction."));
        }
        before[1] = (await receipts.GetAsync(before[1].Id, CancellationToken.None))!;
        var caseVersion = await CaseVersionAsync(factory, caseId);
        Assert.Null(before[0].CurrentCaseId);
        if (condition is "different-case" or "different-operation" or "stale-member")
        {
            var actor = ActionActor.Staff(DevelopmentOfflineIdentity.AdministratorId, [StaffRole.Administrator]);
            var available = await scope.ServiceProvider.GetRequiredService<IIntakeAssociationDestinationQueries>()
                .GetAsync(before[0], caseId, actor, CancellationToken.None);
            Assert.NotNull(available);
            Assert.Equal(caseVersion, available.Version);
        }
        var historyBefore = await db.Database.SqlQueryRaw<int>(
            "SELECT COUNT(*) AS Value FROM IntakeMutationHistory").SingleAsync();
        var fields = new Dictionary<string, string>
        {
            ["caseId"] = caseId.ToString("D"),
            ["reference"] = await CaseReferenceAsync(factory, caseId),
            ["operationId"] = Guid.NewGuid().ToString("D"),
            ["caseVersion"] = caseVersion.ToString(CultureInfo.InvariantCulture),
            [$"receiptVersions[{before[0].Id:D}]"] = reviewedVersions[before[0].Id].ToString(CultureInfo.InvariantCulture)
        };
        Assert.Equal(HttpStatusCode.OK, await PostGroupHandlerAsync(
            client, $"/Upload/Group/{groupId:D}?handler=AttachGroup", fields));
        if (condition != "omitted-ready-member")
        {
            fields[$"receiptVersions[{before[1].Id:D}]"] = reviewedVersions[before[1].Id].ToString(CultureInfo.InvariantCulture);
            Assert.Equal(HttpStatusCode.OK, await PostGroupHandlerAsync(
                client, $"/Upload/Group/{groupId:D}?handler=AttachGroup", fields));
        }
        foreach (var original in before)
        {
            var after = (await receipts.GetAsync(original.Id, CancellationToken.None))!;
            Assert.Equal(original.CurrentCaseId, after.CurrentCaseId);
            Assert.Equal(original.Version, after.Version);
            Assert.Equal(original.ManualAssociationOperationKey, after.ManualAssociationOperationKey);
        }
        Assert.Equal(caseVersion, await CaseVersionAsync(factory, caseId));
        Assert.Equal(historyBefore, await db.Database.SqlQueryRaw<int>(
            "SELECT COUNT(*) AS Value FROM IntakeMutationHistory").SingleAsync());
    }

    /// <summary>
    /// The XHR progress contract (<c>X-Upload-Progress: 1</c>): returns 200 JSON
    /// <c>{ redirectUrl }</c> across all three destinations without following a
    /// 302 (so <c>TempData["CaseStatus"]</c> survives to the browser's single
    /// navigation onto the Case Files panel), and returns 400 JSON
    /// <c>{ errors }</c> on validation failure so the browser keeps the selected
    /// files and replay token intact.
    /// </summary>
    [Fact]
    public async Task UploadWithProgressHeaderReturnsRedirectJsonAndPreservesCaseStatusNotice()
    {
        using var factory = new IntakeWebApplicationFactory();
        using var client = IntakeWebDriver.CreateClient(factory);
        var caseId = await ImageIntakeTestData.SeedInstructionCaseAsync(
            factory, client, "PR24 XHR", "PROGRESS-001");
        var caseReference = await CaseReferenceAsync(factory, caseId);
        var png = Convert.FromBase64String(MultiFormatFixture.TinyPngBase64);

        // 1. Declared Case upload: 200 JSON { redirectUrl }, follow-up GET displays TempData["CaseStatus"] and pending notice.
        var declaredForm = await IntakeWebDriver.GetUploadFormTokensAsync(client);
        using (var response = await PostUploadWithProgressHeaderAsync(
            client,
            $"/Upload?caseId={caseId:D}",
            declaredForm.AntiforgeryToken,
            declaredForm.ExternalReceiptToken,
            caseId,
            [("front.png", "image/png", png)]))
        {
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            var redirectUrl = json.RootElement.GetProperty("redirectUrl").GetString();
            Assert.NotNull(redirectUrl);
            Assert.Contains($"/Cases/{caseId:D}", redirectUrl, StringComparison.Ordinal);
            Assert.Contains("section=files", redirectUrl, StringComparison.Ordinal);

            var casePage = await IntakeWebDriver.GetHtmlAsync(client, redirectUrl);
            Assert.Contains(
                OperatorLabels.Upload.ReceivedForCase(1, caseReference),
                casePage,
                StringComparison.Ordinal);
            Assert.Contains(
                OperatorLabels.Upload.DeclaredUploadsPending(1),
                casePage,
                StringComparison.Ordinal);
        }

        // 2. Single bare upload + duplicate replay: 200 JSON { redirectUrl } to /Upload/Status/{id} (then duplicate=true).
        var singleForm = await IntakeWebDriver.GetUploadFormTokensAsync(client);
        using (var first = await PostUploadWithProgressHeaderAsync(
            client,
            "/Upload",
            singleForm.AntiforgeryToken,
            singleForm.ExternalReceiptToken,
            declaredCaseId: null,
            [("single.png", "image/png", png)]))
        {
            Assert.Equal(HttpStatusCode.OK, first.StatusCode);
            using var json = JsonDocument.Parse(await first.Content.ReadAsStringAsync());
            var redirectUrl = json.RootElement.GetProperty("redirectUrl").GetString();
            Assert.NotNull(redirectUrl);
            Assert.StartsWith("/Upload/Status/", redirectUrl, StringComparison.Ordinal);
            Assert.DoesNotContain("duplicate=true", redirectUrl, StringComparison.Ordinal);
        }
        using (var replay = await PostUploadWithProgressHeaderAsync(
            client,
            "/Upload",
            singleForm.AntiforgeryToken,
            singleForm.ExternalReceiptToken,
            declaredCaseId: null,
            [("single.png", "image/png", png)]))
        {
            Assert.Equal(HttpStatusCode.OK, replay.StatusCode);
            using var json = JsonDocument.Parse(await replay.Content.ReadAsStringAsync());
            var redirectUrl = json.RootElement.GetProperty("redirectUrl").GetString();
            Assert.NotNull(redirectUrl);
            Assert.Contains("duplicate=true", redirectUrl, StringComparison.Ordinal);
        }

        // 3. Multi-file bare upload: 200 JSON { redirectUrl } to /Upload/Group/{id}.
        var groupForm = await IntakeWebDriver.GetUploadFormTokensAsync(client);
        using (var multi = await PostUploadWithProgressHeaderAsync(
            client,
            "/Upload",
            groupForm.AntiforgeryToken,
            groupForm.ExternalReceiptToken,
            declaredCaseId: null,
            [("one.png", "image/png", png), ("two.png", "image/png", png)]))
        {
            Assert.Equal(HttpStatusCode.OK, multi.StatusCode);
            using var json = JsonDocument.Parse(await multi.Content.ReadAsStringAsync());
            var redirectUrl = json.RootElement.GetProperty("redirectUrl").GetString();
            Assert.NotNull(redirectUrl);
            Assert.StartsWith("/Upload/Group/", redirectUrl, StringComparison.Ordinal);
        }

        // 4. Validation error with X-Upload-Progress: 1 returns 400 JSON { errors }, never 302.
        var emptyForm = await IntakeWebDriver.GetUploadFormTokensAsync(client);
        using (var invalid = await PostUploadWithProgressHeaderAsync(
            client,
            "/Upload",
            emptyForm.AntiforgeryToken,
            emptyForm.ExternalReceiptToken,
            declaredCaseId: null,
            []))
        {
            Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
            using var json = JsonDocument.Parse(await invalid.Content.ReadAsStringAsync());
            var errors = json.RootElement.GetProperty("errors").EnumerateArray()
                .Select(item => item.GetString())
                .ToArray();
            Assert.Contains("Choose a file to upload.", errors);
        }
    }

    /// <summary>
    /// Once every file in a multi-file upload is terminal (<c>Complete</c> or
    /// <c>Failed</c>) and at least one completed, Add to an existing case adds
    /// the completed files and leaves the failed original unlinked (shown as
    /// Not processed), while Discard closes the whole group including the failed
    /// file; the single-file status page still redirects group members back to
    /// the group page.
    /// </summary>
    [Fact]
    public async Task TerminalGroupWithFailedMemberAttachesCompletedFilesAndDiscardsWholeGroup()
    {
        using var factory = new IntakeWebApplicationFactory(
            "Development",
            true,
            recognitionEngine: new FakeVrmRecognitionEngine());
        using var client = IntakeWebDriver.CreateClient(factory);
        var caseId = await ImageIntakeTestData.SeedInstructionCaseAsync(
            factory, client, "PF24 GRP", "PARTIAL-FAIL-01");
        var caseReference = await CaseReferenceAsync(factory, caseId);
        var png = Convert.FromBase64String(MultiFormatFixture.TinyPngBase64);

        // Group 1: one completed image, one terminally failed member -> Attach completed file.
        var form1 = await IntakeWebDriver.GetUploadFormTokensAsync(client);
        var upload1 = await IntakeWebDriver.PostUploadManyAsync(
            client,
            form1.AntiforgeryToken,
            form1.ExternalReceiptToken,
            [("good.png", "image/png", png), ("failed.png", "image/png", png)]);
        var groupId1 = Guid.Parse(upload1.Location!.OriginalString.Split('/').Last());
        await IntakeWebDriver.ProcessQueuedAsync(factory, upload1);
        Guid completedReceiptId;
        Guid completedStagedId;
        long completedVersion;
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            await IntakeWebDriver.ReconcileGroupedImageIntakeAsync(scope.ServiceProvider);
            var group = (await scope.ServiceProvider.GetRequiredService<IIntakeSubmissionGroupStore>()
                .GetAsync(groupId1, CancellationToken.None))!;
            completedStagedId = group.Members[0].StagedReceiptId;
            var failedStagedId = group.Members[1].StagedReceiptId;
            var status0 = (await scope.ServiceProvider.GetRequiredService<IQueuedIntakeStatusQueries>()
                .GetAsync(completedStagedId, CancellationToken.None))!;
            completedReceiptId = status0.ProcessedReceiptId!.Value;
            completedVersion = (await scope.ServiceProvider.GetRequiredService<IIntakeReceiptQueries>()
                .GetAsync(completedReceiptId, CancellationToken.None))!.Version;
            await using var db = await scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>()
                .CreateDbContextAsync();
            await db.Database.ExecuteSqlInterpolatedAsync(
                $"UPDATE IntakeWorkItems SET State = {"failed"}, ProcessedReceiptId = NULL, FailureCode = {"processing_failed"} WHERE StagedReceiptId = {failedStagedId}");
        }

        // Single-file status page still redirects group members to the group page.
        using (var singlePage = await client.GetAsync($"/Upload/Status/{completedStagedId:D}"))
        {
            Assert.Equal(HttpStatusCode.Redirect, singlePage.StatusCode);
            Assert.Contains($"/Upload/Group/{groupId1:D}", singlePage.Headers.Location!.OriginalString, StringComparison.Ordinal);
        }

        var decisionPage = await IntakeWebDriver.GetHtmlAsync(client, $"/Upload/Group/{groupId1:D}");
        Assert.Contains("data-upload-phase=\"decision\"", decisionPage, StringComparison.Ordinal);
        Assert.Contains("<details class=\"up-files\" open", decisionPage, StringComparison.Ordinal);
        Assert.Contains(OperatorLabels.Upload.StateReady, decisionPage, StringComparison.Ordinal);
        Assert.Contains(OperatorLabels.Upload.StateFailed, decisionPage, StringComparison.Ordinal);
        Assert.Contains($"name=\"receiptVersions[{completedReceiptId:D}]\"", GroupAttachForm(decisionPage), StringComparison.Ordinal);
        Assert.Contains(OperatorLabels.Upload.AddFilesTitle(1), decisionPage, StringComparison.Ordinal);
        Assert.Contains("id=\"upload-discard\"", decisionPage, StringComparison.Ordinal);

        var attachFields = new Dictionary<string, string>
        {
            ["caseId"] = caseId.ToString("D"),
            ["reference"] = caseReference,
            ["operationId"] = Guid.NewGuid().ToString("D"),
            ["caseVersion"] = (await CaseVersionAsync(factory, caseId)).ToString(CultureInfo.InvariantCulture),
            [$"receiptVersions[{completedReceiptId:D}]"] = completedVersion.ToString(CultureInfo.InvariantCulture)
        };
        Assert.Equal(
            HttpStatusCode.Redirect,
            await PostGroupHandlerAsync(client, $"/Upload/Group/{groupId1:D}?handler=AttachGroup", attachFields));
        await AssertLinkedAsync(factory, completedReceiptId, caseId);

        var attachedPage = await IntakeWebDriver.GetHtmlAsync(client, $"/Upload/Group/{groupId1:D}");
        Assert.Contains("data-upload-phase=\"attached\"", attachedPage, StringComparison.Ordinal);
        Assert.Contains(OperatorLabels.Upload.AttachedSentence(1), attachedPage, StringComparison.Ordinal);
        Assert.Contains("<details class=\"up-files\" open", attachedPage, StringComparison.Ordinal);
        Assert.Contains(OperatorLabels.Upload.StateAdded, attachedPage, StringComparison.Ordinal);
        Assert.Contains(OperatorLabels.Upload.StateFailed, attachedPage, StringComparison.Ordinal);

        // Group 2: one completed image, one terminally failed member -> Discard closes the whole group.
        // Distinct bytes from Group 1 so duplicate-upload settlement does not discard it against caseId.
        var form2 = await IntakeWebDriver.GetUploadFormTokensAsync(client);
        byte[] png2 = [.. png, 2];
        var upload2 = await IntakeWebDriver.PostUploadManyAsync(
            client,
            form2.AntiforgeryToken,
            form2.ExternalReceiptToken,
            [("keep.png", "image/png", png2), ("broken.png", "image/png", png2)]);
        var groupId2 = Guid.Parse(upload2.Location!.OriginalString.Split('/').Last());
        await IntakeWebDriver.ProcessQueuedAsync(factory, upload2);
        Guid discardReceiptId;
        long discardReceiptVersion;
        long discardGroupVersion;
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            await IntakeWebDriver.ReconcileGroupedImageIntakeAsync(scope.ServiceProvider);
            var group = (await scope.ServiceProvider.GetRequiredService<IIntakeSubmissionGroupStore>()
                .GetAsync(groupId2, CancellationToken.None))!;
            discardGroupVersion = group.Version;
            var status0 = (await scope.ServiceProvider.GetRequiredService<IQueuedIntakeStatusQueries>()
                .GetAsync(group.Members[0].StagedReceiptId, CancellationToken.None))!;
            discardReceiptId = status0.ProcessedReceiptId!.Value;
            discardReceiptVersion = (await scope.ServiceProvider.GetRequiredService<IIntakeReceiptQueries>()
                .GetAsync(discardReceiptId, CancellationToken.None))!.Version;
            var failedStagedId = group.Members[1].StagedReceiptId;
            await using var db = await scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>()
                .CreateDbContextAsync();
            await db.Database.ExecuteSqlInterpolatedAsync(
                $"UPDATE IntakeWorkItems SET State = {"failed"}, ProcessedReceiptId = NULL, FailureCode = {"processing_failed"} WHERE StagedReceiptId = {failedStagedId}");
        }

        var discardFields = new Dictionary<string, string>
        {
            ["groupVersion"] = discardGroupVersion.ToString(CultureInfo.InvariantCulture),
            ["operationId"] = Guid.NewGuid().ToString("D"),
            ["consequencesConfirmed"] = "true",
            [$"receiptVersions[{discardReceiptId:D}]"] = discardReceiptVersion.ToString(CultureInfo.InvariantCulture)
        };
        Assert.Equal(
            HttpStatusCode.Redirect,
            await PostGroupHandlerAsync(client, $"/Upload/Group/{groupId2:D}?handler=DiscardGroup", discardFields));
        var discardedPage = await IntakeWebDriver.GetHtmlAsync(client, $"/Upload/Group/{groupId2:D}");
        Assert.Contains("data-upload-phase=\"discarded\"", discardedPage, StringComparison.Ordinal);
        Assert.Contains(OperatorLabels.Upload.StateDiscarded, discardedPage, StringComparison.Ordinal);

        // Group 3: one completed image + one failed sibling that ALREADY persisted a linked receipt -> blocked from Attach and Discard.
        var form3 = await IntakeWebDriver.GetUploadFormTokensAsync(client);
        byte[] png3 = [.. png, 3];
        var upload3 = await IntakeWebDriver.PostUploadManyAsync(
            client,
            form3.AntiforgeryToken,
            form3.ExternalReceiptToken,
            [("open.png", "image/png", png3), ("failed-linked.png", "image/png", png3)]);
        var groupId3 = Guid.Parse(upload3.Location!.OriginalString.Split('/').Last());
        await IntakeWebDriver.ProcessQueuedAsync(factory, upload3);
        Guid openReceiptId3;
        long openReceiptVersion3;
        long groupVersion3;
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            await IntakeWebDriver.ReconcileGroupedImageIntakeAsync(scope.ServiceProvider);
            var group = (await scope.ServiceProvider.GetRequiredService<IIntakeSubmissionGroupStore>()
                .GetAsync(groupId3, CancellationToken.None))!;
            groupVersion3 = group.Version;
            var status0 = (await scope.ServiceProvider.GetRequiredService<IQueuedIntakeStatusQueries>()
                .GetAsync(group.Members[0].StagedReceiptId, CancellationToken.None))!;
            openReceiptId3 = status0.ProcessedReceiptId!.Value;
            openReceiptVersion3 = (await scope.ServiceProvider.GetRequiredService<IIntakeReceiptQueries>()
                .GetAsync(openReceiptId3, CancellationToken.None))!.Version;
            var status1 = (await scope.ServiceProvider.GetRequiredService<IQueuedIntakeStatusQueries>()
                .GetAsync(group.Members[1].StagedReceiptId, CancellationToken.None))!;
            var linkedReceiptId = status1.ProcessedReceiptId!.Value;
            var linkedReceipt = (await scope.ServiceProvider.GetRequiredService<IIntakeReceiptQueries>()
                .GetAsync(linkedReceiptId, CancellationToken.None))!;
            var actor = ActionActor.Staff(DevelopmentOfflineIdentity.AdministratorId, [StaffRole.Administrator]);
            var lease = await scope.ServiceProvider.GetRequiredService<CaseEditLeases>().ClaimAsync(
                new(caseId, await CaseVersionAsync(factory, caseId), actor, "failed-linked-sibling-lease"),
                CancellationToken.None);
            await scope.ServiceProvider.GetRequiredService<ILinkIntake>().ExecuteAsync(
                new(linkedReceiptId, caseId, linkedReceipt.Version, lease.Version, lease.Token, actor,
                    "failed-linked-sibling-link", "Linked before post-association failure."));
            var failedStagedId = group.Members[1].StagedReceiptId;
            await using var db = await scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>()
                .CreateDbContextAsync();
            await db.Database.ExecuteSqlInterpolatedAsync(
                $"UPDATE IntakeWorkItems SET State = {"failed"}, FailureCode = {"processing_failed"} WHERE StagedReceiptId = {failedStagedId}");
        }

        var blockedPage = await IntakeWebDriver.GetHtmlAsync(client, $"/Upload/Group/{groupId3:D}");
        Assert.DoesNotContain("data-upload-phase=\"decision\"", blockedPage, StringComparison.Ordinal);
        Assert.DoesNotContain("id=\"upload-discard\"", blockedPage, StringComparison.Ordinal);
        var blockedAttachFields = new Dictionary<string, string>
        {
            ["caseId"] = caseId.ToString("D"),
            ["reference"] = caseReference,
            ["operationId"] = Guid.NewGuid().ToString("D"),
            ["caseVersion"] = (await CaseVersionAsync(factory, caseId)).ToString(CultureInfo.InvariantCulture),
            [$"receiptVersions[{openReceiptId3:D}]"] = openReceiptVersion3.ToString(CultureInfo.InvariantCulture)
        };
        Assert.Equal(
            HttpStatusCode.OK,
            await PostGroupHandlerAsync(client, $"/Upload/Group/{groupId3:D}?handler=AttachGroup", blockedAttachFields));
        var blockedDiscardFields = new Dictionary<string, string>
        {
            ["groupVersion"] = groupVersion3.ToString(CultureInfo.InvariantCulture),
            ["operationId"] = Guid.NewGuid().ToString("D"),
            ["consequencesConfirmed"] = "true",
            [$"receiptVersions[{openReceiptId3:D}]"] = openReceiptVersion3.ToString(CultureInfo.InvariantCulture)
        };
        Assert.Equal(
            HttpStatusCode.Redirect,
            await PostGroupHandlerAsync(client, $"/Upload/Group/{groupId3:D}?handler=DiscardGroup", blockedDiscardFields));
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var receiptAfter = await scope.ServiceProvider.GetRequiredService<IIntakeReceiptQueries>()
                .GetAsync(openReceiptId3, CancellationToken.None);
            Assert.Null(receiptAfter!.CurrentCaseId);
            var groupAfter = await scope.ServiceProvider.GetRequiredService<IIntakeSubmissionGroupStore>()
                .GetAsync(groupId3, CancellationToken.None);
            Assert.Null(groupAfter!.Discard);
        }
    }

    /// <summary>
    /// Authorizing Web Attach/Discard on a partial-failure group follows the
    /// persisted destination tables (never the bare reader Decision or display
    /// Outcome): a failed sibling with a persisted succeeded allocation or
    /// Image registration blocks Attach and Discard even when its receipt
    /// carries <c>needs_sorting</c>, whereas a bare <c>case_created</c> reader
    /// decision without any persisted destination does not block the completed
    /// sibling.
    /// </summary>
    [Theory]
    [InlineData("allocation", true)]
    [InlineData("image", true)]
    [InlineData("image-group-member", true)]
    [InlineData("bare-case-created", false)]
    public async Task FailedSiblingPersistedDestinationRulesGateWebAttachAndDiscard(
        string scenario,
        bool expectBlocked)
    {
        using var factory = new IntakeWebApplicationFactory(
            "Development",
            true,
            recognitionEngine: scenario == "image-group-member"
                ? new FakeVrmRecognitionEngine("FD24REG")
                : new FakeVrmRecognitionEngine());
        using var client = IntakeWebDriver.CreateClient(factory);
        var caseId = await ImageIntakeTestData.SeedInstructionCaseAsync(
            factory, client, "FD24 WEB", $"WEB-{scenario.ToUpperInvariant()}");
        var caseReference = await CaseReferenceAsync(factory, caseId);
        var png = Convert.FromBase64String(MultiFormatFixture.TinyPngBase64);

        var form = await IntakeWebDriver.GetUploadFormTokensAsync(client);
        var upload = await IntakeWebDriver.PostUploadManyAsync(
            client,
            form.AntiforgeryToken,
            form.ExternalReceiptToken,
            [("completed.png", "image/png", png), ("failed-sibling.png", "image/png", png)]);
        var groupId = Guid.Parse(upload.Location!.OriginalString.Split('/').Last());
        await IntakeWebDriver.ProcessQueuedAsync(factory, upload);

        Guid openReceiptId;
        long openReceiptVersion;
        long groupVersion;
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            await IntakeWebDriver.ReconcileGroupedImageIntakeAsync(scope.ServiceProvider);
            var group = (await scope.ServiceProvider.GetRequiredService<IIntakeSubmissionGroupStore>()
                .GetAsync(groupId, CancellationToken.None))!;
            groupVersion = group.Version;
            var statuses = scope.ServiceProvider.GetRequiredService<IQueuedIntakeStatusQueries>();
            var receipts = scope.ServiceProvider.GetRequiredService<IIntakeReceiptQueries>();
            openReceiptId = (await statuses.GetAsync(group.Members[0].StagedReceiptId, CancellationToken.None))!
                .ProcessedReceiptId!.Value;
            openReceiptVersion = (await receipts.GetAsync(openReceiptId, CancellationToken.None))!.Version;
            var failedStagedId = group.Members[1].StagedReceiptId;
            var failedReceiptId = (await statuses.GetAsync(failedStagedId, CancellationToken.None))!
                .ProcessedReceiptId!.Value;

            await using var db = await scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>()
                .CreateDbContextAsync();
            await db.Database.ExecuteSqlInterpolatedAsync(
                $"UPDATE IntakeWorkItems SET State = {"failed"}, FailureCode = {"processing_failed"} WHERE StagedReceiptId = {failedStagedId}");
            if (scenario == "allocation")
            {
                db.IntakeAllocationAttempts.Add(new()
                {
                    Id = Guid.NewGuid(), IntakeReceiptId = failedReceiptId, AttemptNumber = 1,
                    Kind = "automatic", Status = "succeeded", ExpectedReceiptVersion = 0,
                    PrincipalCode = "QDOS", ActorKind = nameof(ActorKind.SystemWorker),
                    ActorSubjectId = "test-worker",
                    ActorRolesJson = "[]", OperationKey = $"alloc:{failedReceiptId:N}",
                    CommandHash = new string('a', 64), Reason = "seed",
                    StartedAtUtc = IntakeWebApplicationFactory.FixedUtcNow,
                    CompletedAtUtc = IntakeWebApplicationFactory.FixedUtcNow
                });
                await db.SaveChangesAsync();
            }
            else if (scenario == "image")
            {
                db.ImageIntakes.Add(new()
                {
                    Id = Guid.NewGuid(), OriginReceiptId = failedReceiptId, SourceChannel = "manual_upload",
                    ExternalReceiptToken = $"img-{failedReceiptId:N}", SourceHash = new string('b', 64),
                    EvaluationRevisionId = Guid.NewGuid(), SubmissionGroupId = null,
                    NormalizedVehicleRegistration = "FD24IMG", ImageIntakeReference = $"IMG-WEB-{failedReceiptId:N}"[..18],
                    CreatedAtUtc = IntakeWebApplicationFactory.FixedUtcNow, CreatedByActorKind = "Staff",
                    CreatedByActorSubjectId = DevelopmentOfflineIdentity.AdministratorId.ToString("D"),
                    Reason = "seed", CreationOperationKey = $"img:{failedReceiptId:N}",
                    RequestFingerprint = new string('b', 64), LifecycleState = "awaiting_instruction",
                    LifecycleVersion = 1, CustodyState = "pending"
                });
                await db.SaveChangesAsync();
            }
            else if (scenario == "image-group-member")
            {
                // Both photos were registered into one Vehicle images record
                // (member 0 as origin, member 1 as registered non-origin member)
                // before member 1 failed on a later pass.
                var registration = await db.ImageIntakes.AsNoTracking()
                    .SingleAsync(item => item.SubmissionGroupId == groupId);
                Assert.Equal(openReceiptId, registration.OriginReceiptId);
                Assert.NotEqual(failedReceiptId, registration.OriginReceiptId);
            }
            else
            {
                // Bare reader Decision = case_created with NO persisted link/allocation/image.
                await db.Database.ExecuteSqlInterpolatedAsync(
                    $"UPDATE IntakeReceipts SET Decision = {"case_created"} WHERE Id = {failedReceiptId}");
            }
        }

        var page = await IntakeWebDriver.GetHtmlAsync(client, $"/Upload/Group/{groupId:D}");
        var attachFields = new Dictionary<string, string>
        {
            ["caseId"] = caseId.ToString("D"),
            ["reference"] = caseReference,
            ["operationId"] = Guid.NewGuid().ToString("D"),
            ["caseVersion"] = (await CaseVersionAsync(factory, caseId)).ToString(CultureInfo.InvariantCulture),
            [$"receiptVersions[{openReceiptId:D}]"] = openReceiptVersion.ToString(CultureInfo.InvariantCulture)
        };
        if (expectBlocked)
        {
            Assert.DoesNotContain("data-upload-phase=\"decision\"", page, StringComparison.Ordinal);
            Assert.DoesNotContain("id=\"upload-discard\"", page, StringComparison.Ordinal);
            Assert.Equal(
                HttpStatusCode.OK,
                await PostGroupHandlerAsync(client, $"/Upload/Group/{groupId:D}?handler=AttachGroup", attachFields));
            var discardFields = new Dictionary<string, string>
            {
                ["groupVersion"] = groupVersion.ToString(CultureInfo.InvariantCulture),
                ["operationId"] = Guid.NewGuid().ToString("D"),
                ["consequencesConfirmed"] = "true",
                [$"receiptVersions[{openReceiptId:D}]"] = openReceiptVersion.ToString(CultureInfo.InvariantCulture)
            };
            Assert.Equal(
                HttpStatusCode.Redirect,
                await PostGroupHandlerAsync(client, $"/Upload/Group/{groupId:D}?handler=DiscardGroup", discardFields));
            await using var scope = factory.Services.CreateAsyncScope();
            Assert.Null((await scope.ServiceProvider.GetRequiredService<IIntakeReceiptQueries>()
                .GetAsync(openReceiptId, CancellationToken.None))!.CurrentCaseId);
            Assert.Null((await scope.ServiceProvider.GetRequiredService<IIntakeSubmissionGroupStore>()
                .GetAsync(groupId, CancellationToken.None))!.Discard);
        }
        else
        {
            Assert.Contains("data-upload-phase=\"decision\"", page, StringComparison.Ordinal);
            Assert.Contains("id=\"upload-discard\"", page, StringComparison.Ordinal);
            Assert.Equal(
                HttpStatusCode.Redirect,
                await PostGroupHandlerAsync(client, $"/Upload/Group/{groupId:D}?handler=AttachGroup", attachFields));
            await AssertLinkedAsync(factory, openReceiptId, caseId);
        }
    }

    /// <summary>
    /// Case Files (on both ordinary Cases and Triage Cases) and the
    /// <c>?handler=DeclaredUploads</c> status endpoint report pending,
    /// retained-unlinked (e.g. Case archived before worker drain), and failed
    /// declared uploads while staying quiet once a declared upload has been
    /// linked to the Case.
    /// </summary>
    [Fact]
    public async Task CaseAndTriageFilesReportDeclaredUploadPendingRetainedUnlinkedAndFailed()
    {
        using var factory = new IntakeWebApplicationFactory();
        using var client = IntakeWebDriver.CreateClient(factory);
        var caseId = await ImageIntakeTestData.SeedInstructionCaseAsync(
            factory, client, "CF24 DCL", "DECLARED-001");
        CaseIdentity triage;
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            triage = await scope.ServiceProvider.GetRequiredService<ICreateManualCase>().ExecuteAsync(
                new(
                    ActionActor.Staff(DevelopmentOfflineIdentity.AdministratorId, [StaffRole.Administrator]),
                    "declared-uploads-triage",
                    "QDOS",
                    CaseType.Triage,
                    new(VehicleRegistration: "TR24 DCL")),
                CancellationToken.None);
        }
        var png = Convert.FromBase64String(MultiFormatFixture.TinyPngBase64);

        // Ordinary Case: pending declared upload.
        var caseForm1 = await IntakeWebDriver.GetUploadFormTokensAsync(client);
        using (var response = await PostUploadWithProgressHeaderAsync(
            client,
            $"/Upload?caseId={caseId:D}",
            caseForm1.AntiforgeryToken,
            caseForm1.ExternalReceiptToken,
            caseId,
            [("pending.png", "image/png", png)]))
        {
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        }

        var pendingHtml = await IntakeWebDriver.GetHtmlAsync(client, $"/Cases/{caseId:D}?section=files");
        Assert.Contains("data-declared-uploads", pendingHtml, StringComparison.Ordinal);
        Assert.Contains(OperatorLabels.Upload.DeclaredUploadsPending(1), pendingHtml, StringComparison.Ordinal);
        await AssertDeclaredUploadsJsonAsync(client, caseId, pending: 1, retainedUnlinked: 0, failed: 0);

        // Mark that declared upload terminally failed.
        var stagedId1 = await StagedReceiptIdAsync(factory, caseForm1.ExternalReceiptToken);
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            await using var db = await scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>()
                .CreateDbContextAsync();
            await db.Database.ExecuteSqlInterpolatedAsync(
                $"UPDATE IntakeWorkItems SET State = {"failed"}, ProcessedReceiptId = NULL, FailureCode = {"processing_failed"} WHERE StagedReceiptId = {stagedId1}");
        }

        var failedHtml = await IntakeWebDriver.GetHtmlAsync(client, $"/Cases/{caseId:D}?section=files");
        Assert.Contains(OperatorLabels.Upload.DeclaredUploadsFailed(1), failedHtml, StringComparison.Ordinal);
        await AssertDeclaredUploadsJsonAsync(client, caseId, pending: 0, retainedUnlinked: 0, failed: 1);

        // Two more declared uploads that completed without ever being linked to the Case (e.g. Case archived before drain).
        var caseForm2 = await IntakeWebDriver.GetUploadFormTokensAsync(client);
        using (var response = await PostUploadWithProgressHeaderAsync(
            client,
            $"/Upload?caseId={caseId:D}",
            caseForm2.AntiforgeryToken,
            caseForm2.ExternalReceiptToken,
            caseId,
            [("unlinked-a.png", "image/png", png), ("unlinked-b.png", "image/png", png)]))
        {
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        }
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            await using var db = await scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>()
                .CreateDbContextAsync();
            var unlinkedWorkItems = await db.IntakeWorkItems
                .Where(work => db.IntakeStagedReceipts.Any(staged =>
                    staged.Id == work.StagedReceiptId
                    && staged.DeclaredCaseId == caseId
                    && staged.Id != stagedId1))
                .ToArrayAsync();
            Assert.Equal(2, unlinkedWorkItems.Length);
            foreach (var work in unlinkedWorkItems)
            {
                var receiptId = Guid.NewGuid();
                db.IntakeReceipts.Add(new IntakeReceiptEntity
                {
                    Id = receiptId,
                    SourceFileName = "unlinked.png",
                    MediaType = "image/png",
                    SourceLength = png.Length,
                    SourceHash = new string('d', 64),
                    SourceChannel = "manual_upload",
                    ExternalReceiptToken = $"unlinked-{receiptId:N}",
                    ReceivedAtUtc = IntakeWebApplicationFactory.FixedUtcNow,
                    ProcessedAtUtc = IntakeWebApplicationFactory.FixedUtcNow,
                    SourceReaderKey = "test",
                    SourceReaderVersion = "1",
                    Version = 1,
                    Decision = "needs_sorting",
                    DecisionReason = "archived_before_filing",
                    EvidenceJson = "[]",
                    FieldsJson = "[]",
                    OcrCandidatesJson = "[]"
                });
                work.State = "completed";
                work.ProcessedReceiptId = receiptId;
                work.CompletedAtUtc = IntakeWebApplicationFactory.FixedUtcNow;
            }
            await db.SaveChangesAsync();
        }

        var unlinkedHtml = await IntakeWebDriver.GetHtmlAsync(client, $"/Cases/{caseId:D}?section=files");
        Assert.Contains(OperatorLabels.Upload.DeclaredUploadsRetainedUnlinked(2), unlinkedHtml, StringComparison.Ordinal);
        Assert.Contains(OperatorLabels.Upload.DeclaredUploadsFailed(1), unlinkedHtml, StringComparison.Ordinal);
        await AssertDeclaredUploadsJsonAsync(client, caseId, pending: 0, retainedUnlinked: 2, failed: 1);

        // A declared upload that already linked to the Case before failing on a
        // later step must NOT be counted as failed (filing takes precedence),
        // and terminal outcomes from uploads received >1h ago that settled
        // recently stay visible while older settled ones drop out.
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            await using var db = await scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>()
                .CreateDbContextAsync();
            var failedButFiledStagedId = Guid.NewGuid();
            var failedButFiledReceiptId = Guid.NewGuid();
            var longWaitFailedStagedId = Guid.NewGuid();
            var longWaitUnlinkedStagedId = Guid.NewGuid();
            var longWaitUnlinkedReceiptId = Guid.NewGuid();
            var staleFailedStagedId = Guid.NewGuid();
            var twoHoursAgo = IntakeWebApplicationFactory.FixedUtcNow.AddHours(-2);
            var threeHoursAgo = IntakeWebApplicationFactory.FixedUtcNow.AddHours(-3);
            var fiveMinutesAgo = IntakeWebApplicationFactory.FixedUtcNow.AddMinutes(-5);
            db.AddRange(
                // Failed AFTER linking to the Case -> must not increment failed.
                new IntakeStagedReceiptEntity
                {
                    Id = failedButFiledStagedId, DeclaredCaseId = caseId,
                    SourceFileName = "linked-then-failed.png", MediaType = "image/png", SourceLength = png.Length,
                    SourceHash = new string('e', 64), SourceChannel = "manual_upload",
                    ExternalReceiptToken = $"linked-failed-{failedButFiledStagedId:N}",
                    ReceivedAtUtc = fiveMinutesAgo, Actor = "staff:test",
                    StorageKey = $"manual/{failedButFiledStagedId:N}", StagedAtUtc = fiveMinutesAgo
                },
                new IntakeReceiptEntity
                {
                    Id = failedButFiledReceiptId, SourceFileName = "linked-then-failed.png", MediaType = "image/png",
                    SourceLength = png.Length, SourceHash = new string('e', 64), SourceChannel = "manual_upload",
                    ExternalReceiptToken = $"linked-failed-{failedButFiledStagedId:N}",
                    ReceivedAtUtc = fiveMinutesAgo, ProcessedAtUtc = fiveMinutesAgo,
                    SourceReaderKey = "test", SourceReaderVersion = "1", Version = 1,
                    Decision = "needs_sorting", DecisionReason = "declared",
                    EvidenceJson = "[]", FieldsJson = "[]", OcrCandidatesJson = "[]"
                },
                new IntakeWorkItemEntity
                {
                    Id = Guid.NewGuid(), StagedReceiptId = failedButFiledStagedId,
                    OperationKey = $"manual-upload:linked-failed:{failedButFiledStagedId:N}",
                    State = "failed", AttemptCount = 5, DueAtUtc = fiveMinutesAgo,
                    ProcessedReceiptId = failedButFiledReceiptId, FailureCode = "processing_failed"
                },
                new IntakeManualAssociationEntity
                {
                    IntakeReceiptId = failedButFiledReceiptId, CaseId = caseId, IsActive = true, Version = 1,
                    LinkedAtUtc = fiveMinutesAgo, ActorKind = "Staff",
                    ActorSubjectId = DevelopmentOfflineIdentity.AdministratorId.ToString("D"),
                    ActorRolesJson = "[\"Administrator\"]", LastOperationKey = $"link:{failedButFiledReceiptId:N}"
                },
                // Received >1h ago, failed 5m ago -> must still be reported.
                new IntakeStagedReceiptEntity
                {
                    Id = longWaitFailedStagedId, DeclaredCaseId = caseId,
                    SourceFileName = "long-wait-failed.png", MediaType = "image/png", SourceLength = png.Length,
                    SourceHash = new string('f', 64), SourceChannel = "manual_upload",
                    ExternalReceiptToken = $"long-failed-{longWaitFailedStagedId:N}",
                    ReceivedAtUtc = twoHoursAgo, Actor = "staff:test",
                    StorageKey = $"manual/{longWaitFailedStagedId:N}", StagedAtUtc = twoHoursAgo
                },
                new IntakeWorkItemEntity
                {
                    Id = Guid.NewGuid(), StagedReceiptId = longWaitFailedStagedId,
                    OperationKey = $"manual-upload:long-failed:{longWaitFailedStagedId:N}",
                    State = "failed", AttemptCount = 5, DueAtUtc = fiveMinutesAgo,
                    ProcessedReceiptId = null, FailureCode = "processing_failed"
                },
                // Received >1h ago, completed unlinked 5m ago -> must still be reported.
                new IntakeStagedReceiptEntity
                {
                    Id = longWaitUnlinkedStagedId, DeclaredCaseId = caseId,
                    SourceFileName = "long-wait-unlinked.png", MediaType = "image/png", SourceLength = png.Length,
                    SourceHash = new string('1', 64), SourceChannel = "manual_upload",
                    ExternalReceiptToken = $"long-unlinked-{longWaitUnlinkedStagedId:N}",
                    ReceivedAtUtc = twoHoursAgo, Actor = "staff:test",
                    StorageKey = $"manual/{longWaitUnlinkedStagedId:N}", StagedAtUtc = twoHoursAgo
                },
                new IntakeReceiptEntity
                {
                    Id = longWaitUnlinkedReceiptId, SourceFileName = "long-wait-unlinked.png", MediaType = "image/png",
                    SourceLength = png.Length, SourceHash = new string('1', 64), SourceChannel = "manual_upload",
                    ExternalReceiptToken = $"long-unlinked-{longWaitUnlinkedStagedId:N}",
                    ReceivedAtUtc = twoHoursAgo, ProcessedAtUtc = fiveMinutesAgo,
                    SourceReaderKey = "test", SourceReaderVersion = "1", Version = 1,
                    Decision = "needs_sorting", DecisionReason = "archived_before_filing",
                    EvidenceJson = "[]", FieldsJson = "[]", OcrCandidatesJson = "[]"
                },
                new IntakeWorkItemEntity
                {
                    Id = Guid.NewGuid(), StagedReceiptId = longWaitUnlinkedStagedId,
                    OperationKey = $"manual-upload:long-unlinked:{longWaitUnlinkedStagedId:N}",
                    State = "completed", AttemptCount = 3, DueAtUtc = twoHoursAgo,
                    ProcessedReceiptId = longWaitUnlinkedReceiptId, CompletedAtUtc = fiveMinutesAgo
                },
                // Received and settled >1h ago -> must drop out.
                new IntakeStagedReceiptEntity
                {
                    Id = staleFailedStagedId, DeclaredCaseId = caseId,
                    SourceFileName = "stale-failed.png", MediaType = "image/png", SourceLength = png.Length,
                    SourceHash = new string('2', 64), SourceChannel = "manual_upload",
                    ExternalReceiptToken = $"stale-failed-{staleFailedStagedId:N}",
                    ReceivedAtUtc = threeHoursAgo, Actor = "staff:test",
                    StorageKey = $"manual/{staleFailedStagedId:N}", StagedAtUtc = threeHoursAgo
                },
                new IntakeWorkItemEntity
                {
                    Id = Guid.NewGuid(), StagedReceiptId = staleFailedStagedId,
                    OperationKey = $"manual-upload:stale-failed:{staleFailedStagedId:N}",
                    State = "failed", AttemptCount = 5, DueAtUtc = threeHoursAgo,
                    ProcessedReceiptId = null, FailureCode = "processing_failed"
                });
            await db.SaveChangesAsync();
        }

        // Expect: 2 earlier unlinked + 1 long-wait unlinked = 3; 1 earlier failed + 1 long-wait failed = 2 (linked-then-failed and stale excluded).
        await AssertDeclaredUploadsJsonAsync(client, caseId, pending: 0, retainedUnlinked: 3, failed: 2);

        // Triage Case: pending declared upload renders inside #section-files and answers ?handler=DeclaredUploads.
        var triageForm = await IntakeWebDriver.GetUploadFormTokensAsync(client);
        using (var response = await PostUploadWithProgressHeaderAsync(
            client,
            $"/Upload?caseId={triage.CaseId:D}",
            triageForm.AntiforgeryToken,
            triageForm.ExternalReceiptToken,
            triage.CaseId,
            [("triage-photo.png", "image/png", png)]))
        {
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        }

        var triageHtml = await IntakeWebDriver.GetHtmlAsync(client, $"/Cases/{triage.CaseId:D}");
        Assert.Contains(OperatorLabels.Upload.DeclaredUploadsPending(1), triageHtml, StringComparison.Ordinal);
        Assert.Contains(
            $"data-declared-uploads-url=\"/Cases/{triage.CaseId:D}?handler=DeclaredUploads\"",
            triageHtml,
            StringComparison.Ordinal);
        await AssertDeclaredUploadsJsonAsync(client, triage.CaseId, pending: 1, retainedUnlinked: 0, failed: 0);
    }

    private static async Task<HttpResponseMessage> PostUploadWithProgressHeaderAsync(
        HttpClient client,
        string url,
        string antiforgeryToken,
        string externalReceiptToken,
        Guid? declaredCaseId,
        IReadOnlyList<(string Name, string MediaType, byte[] Bytes)> files)
    {
        var multipart = new MultipartFormDataContent();
        multipart.Add(new StringContent(antiforgeryToken), "__RequestVerificationToken");
        multipart.Add(new StringContent(externalReceiptToken), "ExternalReceiptToken");
        if (declaredCaseId is { } caseId)
        {
            multipart.Add(new StringContent(caseId.ToString("D")), "DeclaredCaseId");
        }
        foreach (var item in files)
        {
            var content = new ByteArrayContent(item.Bytes);
            content.Headers.ContentType = MediaTypeHeaderValue.Parse(item.MediaType);
            multipart.Add(content, "Upload", item.Name);
        }

        using var request = new HttpRequestMessage(HttpMethod.Post, url) { Content = multipart };
        request.Headers.Add("X-Upload-Progress", "1");
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        return await client.SendAsync(request);
    }

    private static async Task AssertDeclaredUploadsJsonAsync(
        HttpClient client,
        Guid caseId,
        int pending,
        int retainedUnlinked,
        int failed)
    {
        using var response = await client.GetAsync($"/Cases/{caseId:D}?handler=DeclaredUploads");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.True(response.Headers.CacheControl?.NoStore);
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var root = json.RootElement;
        Assert.Equal(pending, root.GetProperty("pending").GetInt32());
        Assert.Equal(retainedUnlinked, root.GetProperty("retainedUnlinked").GetInt32());
        Assert.Equal(failed, root.GetProperty("failed").GetInt32());
    }

    private static string GroupAttachForm(string page)
    {
        var action = page.IndexOf("handler=AttachGroup", StringComparison.Ordinal);
        Assert.True(action >= 0, "The group attachment confirmation form is missing.");
        var start = page.LastIndexOf("<form", action, StringComparison.Ordinal);
        var end = page.IndexOf("</form>", action, StringComparison.Ordinal);
        Assert.True(start >= 0 && end > start, "The group attachment form is incomplete.");
        return page[start..end];
    }

    private static IEnumerable<int> SplitOccurrences(string haystack, string needle)
    {
        var index = 0;
        while ((index = haystack.IndexOf(needle, index, StringComparison.Ordinal)) >= 0)
        {
            yield return index;
            index += needle.Length;
        }
    }

    private static async Task<HttpStatusCode> PostGroupHandlerAsync(
        HttpClient client,
        string url,
        Dictionary<string, string> fields)
    {
        var token = await IntakeWebDriver.GetAntiforgeryTokenAsync(client);
        fields["__RequestVerificationToken"] = token;
        using var response = await client.PostAsync(url, new FormUrlEncodedContent(fields));
        if (response.StatusCode == HttpStatusCode.InternalServerError)
        {
            var body = await response.Content.ReadAsStringAsync();
            Assert.Fail("500: " + body[..Math.Min(body.Length, 4000)]);
        }
        return response.StatusCode;
    }

    private static async Task<HttpStatusCode> PostAttachAsync(
        HttpClient client,
        string url,
        Guid receiptId,
        Guid? caseId = null,
        string? reference = null,
        Guid? operationId = null,
        long? receiptVersion = null,
        long? caseVersion = null)
    {
        var token = await IntakeWebDriver.GetAntiforgeryTokenAsync(client);
        var fields = new Dictionary<string, string>
        {
            ["__RequestVerificationToken"] = token,
            ["receiptId"] = receiptId.ToString("D"),
            ["operationId"] = (operationId ?? Guid.NewGuid()).ToString("D")
        };
        if (receiptVersion is { } reviewedReceiptVersion)
        {
            fields["receiptVersion"] = reviewedReceiptVersion.ToString(CultureInfo.InvariantCulture);
        }
        if (caseVersion is { } reviewedCaseVersion)
        {
            fields["caseVersion"] = reviewedCaseVersion.ToString(CultureInfo.InvariantCulture);
        }
        if (caseId is { } chosen)
        {
            fields["caseId"] = chosen.ToString("D");
        }
        if (reference is not null)
        {
            fields["reference"] = reference;
        }

        using var response = await client.PostAsync(url, new FormUrlEncodedContent(fields));
        return response.StatusCode;
    }

    private static async Task<(long ReceiptVersion, long? CaseVersion)> AttachmentVersionsAsync(
        IntakeWebApplicationFactory factory,
        Guid receiptId,
        Guid? caseId)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var receipt = await scope.ServiceProvider
            .GetRequiredService<IIntakeReceiptQueries>()
            .GetAsync(receiptId, CancellationToken.None);
        Assert.NotNull(receipt);
        if (caseId is null)
        {
            return (receipt!.Version, null);
        }

        var workflow = await scope.ServiceProvider
            .GetRequiredService<ICaseWorkflowStore>()
            .GetAsync(caseId.Value, CancellationToken.None);
        Assert.NotNull(workflow);
        return (receipt!.Version, workflow!.Version);
    }

    private static async Task<(Guid GroupId, Guid CaseId, string Reference)> PrepareGroupAttachmentAsync(
        IntakeWebApplicationFactory factory, HttpClient client, bool sameBytes)
    {
        var caseId = await ImageIntakeTestData.SeedInstructionCaseAsync(
            factory, client, "XY34 ZZZ", "GROUP-ATTACH-01");
        // The seed Case normally has all its pictures. Make filing the
        // first photograph a real change to the Case's image completeness.
        await using var db = await (await factory.DatabaseAsync).CreateContextAsync();
        await db.Cases.Where(item => item.Id == caseId)
            .ExecuteUpdateAsync(update => update.SetProperty(item => item.ImagesComplete, false));
        var form = await IntakeWebDriver.GetUploadFormTokensAsync(client);
        var first = MultiFormatFixture.Photograph(1, SkiaSharp.SKEncodedImageFormat.Png);
        var second = sameBytes ? first : MultiFormatFixture.Photograph(2, SkiaSharp.SKEncodedImageFormat.Png);
        var upload = await IntakeWebDriver.PostUploadManyAsync(
            client, form.AntiforgeryToken, form.ExternalReceiptToken,
            [("overview.png", "image/png", first), ("close-up.png", "image/png", second)]);
        var groupId = Guid.Parse(upload.Location!.OriginalString.Split('/').Last());
        await IntakeWebDriver.ProcessQueuedAsync(factory, upload);
        await using var scope = factory.Services.CreateAsyncScope();
        await IntakeWebDriver.ReconcileGroupedImageIntakeAsync(scope.ServiceProvider);
        return (groupId, caseId, await CaseReferenceAsync(factory, caseId));
    }

    private static Task<HttpStatusCode> RetryGroupAttachmentAsync(
        HttpClient client, Guid groupId, Guid caseId, string reference, GroupAttachConfirmation confirmation)
    {
        var fields = new Dictionary<string, string>
        {
            ["caseId"] = caseId.ToString("D"),
            ["reference"] = reference,
            ["operationId"] = confirmation.OperationId.ToString("D"),
            ["caseVersion"] = confirmation.CaseVersion.ToString(CultureInfo.InvariantCulture)
        };
        foreach (var (id, version) in confirmation.ReceiptVersions)
        {
            fields[$"receiptVersions[{id:D}]"] = version.ToString(CultureInfo.InvariantCulture);
        }
        return PostGroupHandlerAsync(client, $"/Upload/Group/{groupId:D}?handler=AttachGroup", fields);
    }

    private static async Task<GroupAttachConfirmation> ConfirmGroupAttachAsync(
        IntakeWebApplicationFactory factory,
        HttpClient client,
        Guid groupId,
        Guid caseId,
        string reference)
    {
        var operationId = Guid.NewGuid();
        var receiptVersions = new Dictionary<Guid, long>();
        var fields = new Dictionary<string, string>
        {
            ["reference"] = reference,
            ["operationId"] = operationId.ToString("D")
        };

        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var group = await scope.ServiceProvider
                .GetRequiredService<IIntakeSubmissionGroupStore>()
                .GetAsync(groupId, CancellationToken.None);
            Assert.NotNull(group);
            var statuses = scope.ServiceProvider.GetRequiredService<IQueuedIntakeStatusQueries>();
            var receipts = scope.ServiceProvider.GetRequiredService<IIntakeReceiptQueries>();
            foreach (var member in group!.Members)
            {
                var status = await statuses.GetAsync(member.StagedReceiptId, CancellationToken.None);
                Assert.NotNull(status);
                var receiptId = status!.ProcessedReceiptId ?? status.StagedReceiptId;
                var receipt = await receipts.GetAsync(receiptId, CancellationToken.None);
                Assert.NotNull(receipt);
                fields[$"receiptVersions[{receiptId:D}]"] = receipt!.Version.ToString(CultureInfo.InvariantCulture);
                receiptVersions[receiptId] = receipt.Version;
            }
        }

        var prepare = await PostGroupHandlerAsync(
            client, $"/Upload/Group/{groupId:D}?handler=AttachGroup", fields);
        Assert.Equal(HttpStatusCode.OK, prepare);

        var caseVersion = await CaseVersionAsync(factory, caseId);
        fields["caseId"] = caseId.ToString("D");
        fields["caseVersion"] = caseVersion.ToString(CultureInfo.InvariantCulture);
        fields["__RequestVerificationToken"] = await IntakeWebDriver.GetAntiforgeryTokenAsync(client);
        using var response = await client.PostAsync(
            $"/Upload/Group/{groupId:D}?handler=AttachGroup", new FormUrlEncodedContent(fields));
        var body = await response.Content.ReadAsStringAsync();
        Assert.NotEqual(HttpStatusCode.InternalServerError, response.StatusCode);
        return new(response.StatusCode, operationId, receiptVersions, caseVersion, body);
    }

    private static async Task<long> CaseVersionAsync(
        IntakeWebApplicationFactory factory,
        Guid caseId)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var workflow = await scope.ServiceProvider
            .GetRequiredService<ICaseWorkflowStore>()
            .GetAsync(caseId, CancellationToken.None);
        Assert.NotNull(workflow);
        return workflow!.Version;
    }

    private sealed record GroupAttachConfirmation(
        HttpStatusCode StatusCode,
        Guid OperationId,
        IReadOnlyDictionary<Guid, long> ReceiptVersions,
        long CaseVersion,
        string Body);

    private static async Task AssertLinkedAsync(
        IntakeWebApplicationFactory factory,
        Guid receiptId,
        Guid caseId)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var receipt = await scope.ServiceProvider
            .GetRequiredService<IIntakeReceiptQueries>()
            .GetAsync(receiptId, CancellationToken.None);
        Assert.NotNull(receipt);
        Assert.Equal(caseId, receipt!.CurrentCaseId);
        Assert.NotNull(receipt.ManualAssociationVersion);
    }

    /// <summary>The Case documents the receipt's evidence filing recorded, whatever their custody state.</summary>
    private static async Task<IReadOnlyList<DocumentOccurrenceEntity>> FiledDocumentsAsync(
        IntakeWebApplicationFactory factory,
        Guid receiptId,
        Guid caseId)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        await using var db = await scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>()
            .CreateDbContextAsync();
        var prefix = $"case-intake:{caseId:N}:{receiptId:N}:";
        return await db.Set<DocumentOccurrenceEntity>().AsNoTracking()
            .Where(occurrence => occurrence.CaseId == caseId && occurrence.OperationKey.StartsWith(prefix))
            .ToListAsync();
    }

    private static async Task AssertFiledOnCaseAsync(
        IntakeWebApplicationFactory factory,
        Guid receiptId,
        Guid caseId,
        int minimumDocuments)
    {
        var filed = await FiledDocumentsAsync(factory, receiptId, caseId);
        Assert.True(
            filed.Count >= minimumDocuments,
            $"The staff link files the uploaded material on the Case; {filed.Count} document(s) were filed.");
    }

    private static async Task<Guid> StagedReceiptIdAsync(IntakeWebApplicationFactory factory, string externalReceiptToken)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var staged = await scope.ServiceProvider.GetRequiredService<IIntakeWorkStore>().FindBySourceIdentityAsync(
            new IntakeSourceIdentity(IntakeSourceChannel.ManualUpload, externalReceiptToken),
            CancellationToken.None);
        Assert.NotNull(staged);
        return staged!.Id;
    }

    /// <summary>The Web host's custody for a request that must not file: any call is counted and refused.</summary>
    private sealed class CustodyCallsRefused : ICaseArtifactCustody
    {
        private int _calls;

        public int Calls => Volatile.Read(ref _calls);

        public Task<CaseArtifactCustodyResult> RetainAsync(
            CaseArtifactCustodyRequest request,
            CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _calls);
            throw new InvalidOperationException("A staff link must not file in the Web request.");
        }
    }

    private sealed class FileFirstMemberImmediately(
        IntakeWebApplicationFactory factory, Guid groupId, Guid caseId) : IIntakeWorkEnqueuer
    {
        public List<Guid> Enqueued { get; } = [];
        public int LinksBeforeFiling { get; private set; }
        public UnidentifiedState? StateBeforeFiling { get; private set; }
        public long VersionBeforeFiling { get; private set; }
        public long VersionAfterFiling { get; private set; }

        public async Task EnqueueAsync(Guid stagedReceiptId, CancellationToken cancellationToken)
        {
            Enqueued.Add(stagedReceiptId);
            if (Enqueued.Count != 1)
            {
                return;
            }

            // A separate scope on the original host has the real custody
            // implementation. Observe committed state before replay can settle anything.
            await using var scope = factory.Services.CreateAsyncScope();
            await using var db = await (await factory.DatabaseAsync).CreateContextAsync();
            // Acceptance also linked the instruction. Count only this upload's
            // processed receipts, even when two members have identical bytes.
            LinksBeforeFiling = await (
                from member in db.IntakeSubmissionGroupMembers
                join work in db.IntakeWorkItems on member.StagedReceiptId equals work.StagedReceiptId
                join link in db.IntakeManualAssociations on work.ProcessedReceiptId equals (Guid?)link.IntakeReceiptId
                where member.GroupId == groupId && link.CaseId == caseId && link.IsActive
                select link.IntakeReceiptId)
                .Distinct()
                .CountAsync(cancellationToken);
            StateBeforeFiling = (await scope.ServiceProvider.GetRequiredService<IUnidentifiedStore>()
                .GetByOriginAsync(UnidentifiedOrigin.SubmissionGroup(groupId), cancellationToken))?.State;
            VersionBeforeFiling = await CaseVersionAsync(factory, caseId);
            await IntakeWebDriver.CreateProcessor(scope.ServiceProvider).ExecuteAsync(stagedReceiptId, cancellationToken);
            VersionAfterFiling = await CaseVersionAsync(factory, caseId);
        }
    }

    // Both faults occur after SaveChanges has written the two associations
    // and the group resolution. Only the second transaction actually commits.
    private sealed class InterruptGroupCommit(Guid caseId) : DbTransactionInterceptor
    {
        public bool InterruptedBeforeCommit { get; private set; }
        public bool InterruptedAfterCommit { get; private set; }

        private bool IsGroupWrite(DbContext? context) =>
            context is PegasusDbContext db
            && db.IntakeManualAssociations.Local.Count(item => item.CaseId == caseId && item.IsActive) == 2
            && db.UnidentifiedHistory.Local.Any(item => item.NewState == nameof(UnidentifiedState.Resolved));

        public override ValueTask<InterceptionResult> TransactionCommittingAsync(
            DbTransaction transaction, TransactionEventData eventData, InterceptionResult result,
            CancellationToken cancellationToken = default)
        {
            if (!InterruptedBeforeCommit && IsGroupWrite(eventData.Context))
            {
                InterruptedBeforeCommit = true;
                throw new TimeoutException();
            }

            return ValueTask.FromResult(result);
        }

        public override Task TransactionCommittedAsync(
            DbTransaction transaction, TransactionEndEventData eventData, CancellationToken cancellationToken = default)
        {
            if (IsGroupWrite(eventData.Context))
            {
                InterruptedAfterCommit = true;
                throw new TimeoutException();
            }

            return Task.CompletedTask;
        }
    }

    private sealed class WorkingAndOpenGroupOutcomes(Guid workingStagedReceiptId, bool offerCreation) : IUploadOutcomeQueries
    {
        public Task<UploadOutcomeView> BuildAsync(
            QueuedIntakeStatus status,
            IntakeReceipt? receipt,
            Guid? submissionGroupId,
            ActionActor actor,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(status.StagedReceiptId == workingStagedReceiptId
                ? new UploadOutcomeView(
                    UploadOutcomeKind.Working,
                    "Processing",
                    "The submission is being processed.",
                    null,
                    null)
                : new UploadOutcomeView(
                    offerCreation ? UploadOutcomeKind.ReadyToCreate : UploadOutcomeKind.NeedsReview,
                    offerCreation ? "Choose a case destination" : "Needs review",
                    "This needs a staff decision.",
                    offerCreation
                        ? new("Create a new case", $"/Cases/Create?receiptId={status.ProcessedReceiptId:D}")
                        : new("Review", $"/Unidentified/{Guid.NewGuid():D}"),
                    null,
                    new(status.ProcessedReceiptId ?? status.StagedReceiptId, 0)));
    }
}
