using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Identity;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Pegasus.Core.AiWork;
using Pegasus.Core.Assessment;
using Pegasus.Core.Cases;
using Pegasus.Core.Custody;
using Pegasus.Core.Documents;
using Pegasus.Core.Identity;
using Pegasus.Core.Lifecycle;
using Pegasus.Core.Operations;
using Pegasus.Core.Reports;
using Pegasus.Core.Tasks;
using Pegasus.Core.Vehicle;
using Pegasus.Core.Workflow;
using Pegasus.Infrastructure.Persistence;

namespace Pegasus.IntegrationTests;

/// <summary>
/// Create audit (Stage 2 slice 6): an Inspection + Audit Case in work gains
/// its Audit work under the same Case — one Cases row, one Case/PO — with a
/// full copy of the Inspection's data, and goes back to its Engineer, whether
/// or not its Inspection report was sent (operator, 1 October 2026).
/// </summary>
[Trait("Category", "SqlServer")]
public sealed class CreateAuditPersistenceTests
{
    private const string Reference = "QDOS31007";
    private const string AuditReference = "a.QDOS31007";
    private static readonly int[] CopiedSpecificationVersions = [1, 2, 4];
    private static readonly JsonSerializerOptions WebJson = new(JsonSerializerDefaults.Web);

    [Fact]
    public async Task EarlyOfferReadsTheOutcomeAndLivePrincipalAddressee()
    {
        await using var harness = await Harness.CreateAsync();
        var queries = harness.Services.GetRequiredService<ICaseQueryStore>();
        Assert.False((await queries.GetSectionFrameAsync(harness.CaseId, default))!.PrimaryCourtPartsChange);
        await harness.AddAssessmentFieldsAsync((AssessmentVocabulary.Outcome, "total_loss"));
        await using (var context = await harness.ContextAsync())
        {
            var workflow = await context.CaseWorkflows.Include(item => item.Case).ThenInclude(item => item.Principal)
                .SingleAsync(item => item.CaseId == harness.CaseId);
            workflow.Case.Principal.CourtPartsOmissions = (int)ReportCourtParts.FaoTheCourt;
            workflow.Case.Principal.ReportAddresseeMode = nameof(PrincipalReportAddresseeMode.TypedLines);
            workflow.Case.Principal.ReportAddresseeLines = "FAO The Court";
            await context.SaveChangesAsync();
        }
        Assert.True((await queries.GetSectionFrameAsync(harness.CaseId, default))!.PrimaryCourtPartsChange);
        await using (var context = await harness.ContextAsync())
        {
            var workflow = await context.CaseWorkflows.Include(item => item.Case).ThenInclude(item => item.Principal)
                .SingleAsync(item => item.CaseId == harness.CaseId);
            workflow.Case.Principal.ReportAddresseeLines = "Principal";
            await context.SaveChangesAsync();
        }
        Assert.False((await queries.GetSectionFrameAsync(harness.CaseId, default))!.PrimaryCourtPartsChange);
    }

    [Theory]
    [InlineData(null, AuditPrimaryReportIntent.Stale)]
    [InlineData(StaffMailState.Sending, AuditPrimaryReportIntent.None)]
    [InlineData(StaffMailState.Submitted, AuditPrimaryReportIntent.None)]
    [InlineData(StaffMailState.Sent, AuditPrimaryReportIntent.None)]
    [InlineData(StaffMailState.Unknown, AuditPrimaryReportIntent.None)]
    public async Task CreatingAuditStalesOnlyAnUnsentChangedPrimary(StaffMailState? sendState, AuditPrimaryReportIntent expected)
    {
        await using var harness = await Harness.CreateAsync();
        var generationId = await SeedCourtReportAsync(harness, deliverable: true);
        if (sendState is { } state)
        {
            var journal = new EfStaffMailSendStore(harness.Services.GetRequiredService<IDbContextFactory<PegasusDbContext>>());
            var command = new StaffMailSendCommand(harness.Actor, Guid.NewGuid(), 1, StaffMailPurpose.CaseReport,
                generationId, 1, StaffMailComposeMode.New, null, [], [], "Subject", "Body", [], "court-send");
            var send = await journal.PrepareAsync(command, new string('A', 64), DateTimeOffset.UtcNow, default);
            await using var context = await harness.ContextAsync();
            var entity = await context.Set<StaffMailSendOperationEntity>().SingleAsync(item => item.Id == send.Id);
            entity.State = state;
            await context.SaveChangesAsync();
        }
        var request = await harness.RequestAsync("court-audit");
        var result = await harness.CreateAudit.ExecuteAsync(request, default);
        Assert.Equal(expected, result.Intent);
        await using var read = await harness.ContextAsync();
        var generation = await read.Set<CaseReportGenerationEntity>().AsNoTracking().SingleAsync(item => item.Id == generationId);
        Assert.Equal(expected == AuditPrimaryReportIntent.Stale ? nameof(CaseReportGenerationState.Stale)
            : nameof(CaseReportGenerationState.Confirmed), generation.State);
        var replay = await harness.CreateAudit.ExecuteAsync(request, default);
        Assert.True(replay.IsReplay);
        Assert.Equal(expected, replay.Intent);
    }

    [Fact]
    public async Task TheDialogMustConfirmTheDeliverableGenerationItWouldReplace()
    {
        await using var harness = await Harness.CreateAsync();
        var generationId = await SeedCourtReportAsync(harness, deliverable: true);
        var request = (await harness.RequestAsync("court-confirm")) with
        {
            RendersReplacement = true, ConfirmsReplacement = true, ConfirmedReplacement = null
        };
        await Assert.ThrowsAsync<CaseVersionConflictException>(() => harness.CreateAudit.ExecuteAsync(request, default));
        await using var read = await harness.ContextAsync();
        Assert.False(await read.CaseWorks.AnyAsync(item => item.CaseId == harness.CaseId && item.Kind == CaseWorkKinds.Audit));
        Assert.Equal(nameof(CaseReportGenerationState.Confirmed),
            (await read.Set<CaseReportGenerationEntity>().SingleAsync(item => item.Id == generationId)).State);
    }

    [Fact]
    public async Task ADialogCannotConfirmAReplacementWhenThereIsNoGeneration()
    {
        await using var harness = await Harness.CreateAsync();
        var request = (await harness.RequestAsync("court-confirm-gone")) with
        {
            RendersReplacement = true, ConfirmsReplacement = true, ConfirmedReplacement = Guid.NewGuid()
        };
        await Assert.ThrowsAsync<CaseVersionConflictException>(() => harness.CreateAudit.ExecuteAsync(request, default));
        await using var read = await harness.ContextAsync();
        Assert.False(await read.CaseWorks.AnyAsync(item => item.CaseId == harness.CaseId && item.Kind == CaseWorkKinds.Audit));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TheReplacementDecisionUsesTheFrozenAddresseeRatherThanTheLiveOne(bool deliverable)
    {
        await using var harness = await Harness.CreateAsync();
        var generationId = await SeedCourtReportAsync(harness, deliverable);
        await using (var context = await harness.ContextAsync())
        {
            var workflow = await context.CaseWorkflows.Include(item => item.Case).ThenInclude(item => item.Principal)
                .SingleAsync(item => item.CaseId == harness.CaseId);
            workflow.Case.Principal.CourtPartsOmissions = (int)ReportCourtParts.FaoTheCourt;
            workflow.Case.Principal.ReportAddresseeReportFao = false;
            workflow.Case.Principal.ReportAddresseeFeeFao = false;
            await context.SaveChangesAsync();
        }
        var request = (await harness.RequestAsync("court-frozen-addressee")) with { RendersReplacement = true };
        var result = await harness.CreateAudit.ExecuteAsync(request, default);
        Assert.Equal(deliverable ? AuditPrimaryReportIntent.Replace : AuditPrimaryReportIntent.Stale, result.Intent);
        await using var read = await harness.ContextAsync();
        Assert.Equal(nameof(CaseReportGenerationState.Stale),
            (await read.Set<CaseReportGenerationEntity>().SingleAsync(item => item.Id == generationId)).State);
    }

    [Fact]
    public async Task ACallerWithoutReplacementPermissionStalesADeliverableReportWithoutPressing()
    {
        await using var harness = await Harness.CreateAsync();
        var generationId = await SeedCourtReportAsync(harness, deliverable: true);
        var result = await harness.CreateAudit.ExecuteAsync(await harness.RequestAsync("court-no-documents"), default);
        Assert.Equal(AuditPrimaryReportIntent.Stale, result.Intent);
        Assert.Equal(AuditPrimaryReportObservation.NotMade, result.Observed);
        Assert.Empty(result.ReplacementDocuments);
        await using var read = await harness.ContextAsync();
        Assert.Equal(nameof(CaseReportGenerationState.Stale),
            (await read.Set<CaseReportGenerationEntity>().SingleAsync(item => item.Id == generationId)).State);
    }

    [Fact]
    public async Task AnEmptyGridLeavesTheUnsentReportUntouched()
    {
        await using var harness = await Harness.CreateAsync();
        var generationId = await SeedCourtReportAsync(harness, deliverable: true);
        await using (var context = await harness.ContextAsync())
        {
            var workflow = await context.CaseWorkflows.Include(item => item.Case).ThenInclude(item => item.Principal)
                .SingleAsync(item => item.CaseId == harness.CaseId);
            workflow.Case.Principal.CourtPartsOmissions = 0;
            await context.SaveChangesAsync();
        }
        var request = (await harness.RequestAsync("court-empty-grid")) with { RendersReplacement = true };
        var result = await harness.CreateAudit.ExecuteAsync(request, default);
        Assert.Equal(AuditPrimaryReportIntent.None, result.Intent);
        Assert.Empty(result.ReplacementDocuments);
        await using var read = await harness.ContextAsync();
        Assert.Equal(nameof(CaseReportGenerationState.Confirmed),
            (await read.Set<CaseReportGenerationEntity>().SingleAsync(item => item.Id == generationId)).State);
    }

    [Theory]
    [InlineData("absent", AuditPrimaryReportObservation.NotMade)]
    [InlineData("undrawn", AuditPrimaryReportObservation.NotMade)]
    [InlineData("unconfirmed", AuditPrimaryReportObservation.Pending)]
    [InlineData("storing", AuditPrimaryReportObservation.Made)]
    [InlineData("stored-stale", AuditPrimaryReportObservation.Made)]
    [InlineData("failed", AuditPrimaryReportObservation.Failed)]
    public async Task AReplayReportsWhatTheKeyedReplacementActuallyRecorded(string filing, AuditPrimaryReportObservation expected)
    {
        await using var harness = await Harness.CreateAsync();
        await SeedCourtReportAsync(harness, deliverable: true);
        var request = (await harness.RequestAsync($"court-replay-{filing}")) with { RendersReplacement = true };
        var store = harness.Services.GetRequiredService<ICreateAuditStore>();
        var first = await store.CreateAsync(request, default);
        Assert.Equal(AuditPrimaryReportIntent.Replace, first.Result.Intent);
        if (filing != "absent")
        {
            var generationId = Guid.NewGuid();
            var hasVersion = filing is "storing" or "stored-stale";
            Guid? versionId = null;
            await using var context = await harness.ContextAsync();
            context.Set<CaseReportGenerationEntity>().Add(new()
            {
                Id = generationId, CaseId = harness.CaseId, WorkId = harness.CaseId, CaseVersion = request.ExpectedVersion + 1,
                SnapshotHash = new string('c', 64), SnapshotJson = ReportGenerationSnapshotFixture.Json(harness.CaseId, "court-replacement"),
                TemplateVersion = "test", RendererVersion = "test",
                State = filing == "stored-stale" ? nameof(CaseReportGenerationState.Stale) : nameof(CaseReportGenerationState.Pending),
                GeneratedAtUtc = DateTimeOffset.UtcNow, Version = 1
            });
            if (hasVersion)
            {
                var documentId = Guid.NewGuid();
                versionId = Guid.NewGuid();
                context.Set<CaseDocumentEntity>().Add(new() { Id = documentId, CaseId = harness.CaseId,
                    Ordinal = 100, SourceOccurrenceIdentity = $"replacement:{documentId:N}" });
                context.Set<DocumentVersionEntity>().Add(new() { Id = versionId.Value, DocumentId = documentId,
                    Version = 1, FileName = "replacement.pdf", MediaType = "application/pdf", ContentLength = 10,
                    Sha256 = new string('d', 64), CustodyStatus = DocumentCustodyStatus.Confirmed,
                    CreatedAtUtc = DateTimeOffset.UtcNow, CreatedBy = "test", IsCurrent = true });
            }
            var status = filing switch
            {
                "unconfirmed" => CaseReportArtifactStatus.Unknown,
                "stored-stale" => CaseReportArtifactStatus.Confirmed,
                "failed" => CaseReportArtifactStatus.Failed,
                _ => CaseReportArtifactStatus.Pending
            };
            context.Set<GeneratedCaseArtifactEntity>().Add(new()
            {
                Id = Guid.NewGuid(), GenerationId = generationId, VersionId = versionId,
                Kind = nameof(CaseReportArtifactKind.AssessmentReport), State = status.ToString(),
                Sha256 = status == CaseReportArtifactStatus.Confirmed ? new string('d', 64) : null,
                FailureCode = status == CaseReportArtifactStatus.Failed ? "fixture_failed" : null,
                OperationKey = AuditReplacementKeys.For(first.Result.AuditWorkId, CaseReportArtifactKind.AssessmentReport)
            });
            await context.SaveChangesAsync();
        }
        var replay = await store.CreateAsync(request, default);
        Assert.True(replay.Result.IsReplay);
        Assert.Equal(AuditPrimaryReportIntent.Replace, replay.Result.Intent);
        Assert.Equal(expected, replay.Result.Observed);
        Assert.Null(replay.Result.IssuedSessionToken);
        if (filing == "failed") Assert.Equal("fixture_failed", Assert.Single(replay.Result.ReplacementDocuments).FailureCode);
    }

    [Fact]
    public async Task AConfirmedReplacementRotatesThePageSessionTokenBeforeThePress()
    {
        await using var harness = await Harness.CreateAsync();
        var generationId = await SeedCourtReportAsync(harness, deliverable: true);
        var request = (await harness.RequestAsync("court-confirm-accepted")) with
        {
            RendersReplacement = true, ContinuesSession = true, ConfirmsReplacement = true,
            ConfirmedReplacement = generationId
        };
        var outcome = await harness.Services.GetRequiredService<ICreateAuditStore>().CreateAsync(request, default);
        Assert.Equal(AuditPrimaryReportIntent.Replace, outcome.Result.Intent);
        var token = Assert.IsType<string>(outcome.Result.IssuedSessionToken);
        Assert.NotEqual(request.EditLeaseToken, token);
        await using var read = await harness.ContextAsync();
        var workflow = await read.CaseWorkflows.SingleAsync(item => item.CaseId == harness.CaseId);
        Assert.Equal(CaseOperationReplay.Hash(token), workflow.EditLeaseTokenHash);
        Assert.Equal(nameof(CaseReportGenerationState.Stale),
            (await read.Set<CaseReportGenerationEntity>().SingleAsync(item => item.Id == generationId)).State);
        var beforeReplay = await harness.ReadEditAsync();
        var replay = await harness.Services.GetRequiredService<ICreateAuditStore>().CreateAsync(request, default);
        Assert.True(replay.Result.IsReplay);
        Assert.Null(replay.Result.IssuedSessionToken);
        Assert.Equal(token, replay.Result.RetainedSessionToken);
        Assert.Equal(beforeReplay, await harness.ReadEditAsync());
        await using (var changed = await harness.ContextAsync())
        {
            var other = await changed.CaseWorkflows.SingleAsync(item => item.CaseId == harness.CaseId);
            other.EditLeaseHolder = Guid.NewGuid().ToString("D");
            await changed.SaveChangesAsync();
        }
        var otherLease = await harness.ReadEditAsync();
        var replayAfterTakeover = await harness.Services.GetRequiredService<ICreateAuditStore>().CreateAsync(request, default);
        Assert.Null(replayAfterTakeover.Result.RetainedSessionToken);
        Assert.Equal(otherLease, await harness.ReadEditAsync());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task LinkedEvidenceOrAnActiveMarkKeepsTheExistingReport(bool evidence)
    {
        await using var harness = await Harness.CreateAsync();
        var generationId = await SeedCourtReportAsync(harness, deliverable: true);
        await using (var context = await harness.ContextAsync())
        {
            if (evidence)
            {
                var workflow = await context.CaseWorkflows.SingleAsync(item => item.CaseId == harness.CaseId);
                workflow.ReportSentEvidenceId = harness.EvidenceId;
            }
            else
            {
                context.CaseDeclaredReportSends.Add(new()
                {
                    Id = Guid.NewGuid(), WorkId = harness.CaseId, GenerationId = generationId,
                    Channel = nameof(ReportSendChannel.WhatsApp), MarkedAtUtc = DateTimeOffset.UtcNow,
                    MarkedByKind = nameof(ActorKind.Staff), MarkedBySubjectId = harness.Actor.SubjectId,
                    CreditedEngineerId = harness.EngineerId
                });
            }
            await context.SaveChangesAsync();
        }
        var result = await harness.CreateAudit.ExecuteAsync(await harness.RequestAsync("court-evidence"), default);
        Assert.Equal(AuditPrimaryReportIntent.None, result.Intent);
        await using var read = await harness.ContextAsync();
        Assert.Equal(nameof(CaseReportGenerationState.Confirmed),
            (await read.Set<CaseReportGenerationEntity>().SingleAsync(item => item.Id == generationId)).State);
    }

    /// <summary>
    /// An earlier version left, and the current one after it holds no file: it
    /// was never made, so Create audit retires it. One on its way to Box, or
    /// whose filing is not confirmed, was made and is left alone.
    /// </summary>
    [Theory]
    [InlineData("undrawn", AuditPrimaryReportIntent.Stale)]
    [InlineData("failed", AuditPrimaryReportIntent.Stale)]
    [InlineData("waiting", AuditPrimaryReportIntent.None)]
    [InlineData("unconfirmed", AuditPrimaryReportIntent.None)]
    public async Task CreateAuditRetiresANeverMadeVersionThoughAnEarlierOneWasSent(
        string filing, AuditPrimaryReportIntent expected)
    {
        await using var harness = await Harness.CreateAsync();
        var sentId = await SeedCourtReportAsync(harness, deliverable: true);
        var currentId = await SeedNextVersionAsync(harness, sentId, ordinal: 100, ReportCourtParts.None, filing);
        await using (var context = await harness.ContextAsync())
        {
            var workflow = await context.CaseWorkflows.SingleAsync(item => item.CaseId == harness.CaseId);
            workflow.ReportSentEvidenceId = harness.EvidenceId;
            await context.SaveChangesAsync();
        }

        var result = await harness.CreateAudit.ExecuteAsync(await harness.RequestAsync("court-never-made"), default);

        Assert.Equal(expected, result.Intent);
        Assert.Equal(expected == AuditPrimaryReportIntent.Stale
                ? nameof(CaseReportGenerationState.Stale) : nameof(CaseReportGenerationState.Pending),
            await GenerationStateAsync(harness, currentId));
        await AssertSentVersionIsUntouchedAsync(harness, sentId);
    }

    /// <summary>The mirror: a version frozen without the parts is not retried once the Audit is undone.</summary>
    [Theory]
    [InlineData("undrawn", AuditPrimaryReportIntent.Stale)]
    [InlineData("waiting", AuditPrimaryReportIntent.None)]
    public async Task UndoAuditRetiresANeverMadeVersionThoughAnEarlierOneWasSent(
        string filing, AuditPrimaryReportIntent expected)
    {
        await using var harness = await Harness.CreateAsync();
        var (auditId, sentId) = await SeedAuditedCourtReportAsync(harness, AllCourtParts);
        var currentId = await SeedNextVersionAsync(harness, sentId, ordinal: 101, AllCourtParts, filing);
        await using (var context = await harness.ContextAsync())
        {
            context.CaseDeclaredReportSends.Add(new()
            {
                Id = Guid.NewGuid(), WorkId = harness.CaseId, GenerationId = sentId,
                Channel = nameof(ReportSendChannel.WhatsApp), MarkedAtUtc = DateTimeOffset.UtcNow,
                MarkedByKind = nameof(ActorKind.Staff), MarkedBySubjectId = harness.Actor.SubjectId,
                CreditedEngineerId = harness.EngineerId
            });
            await context.SaveChangesAsync();
        }

        var result = await harness.Services.GetRequiredService<UndoAudit>().ExecuteAsync(
            await harness.UndoRequestAsync(auditId, "court-undo-never-made"), default);

        Assert.Equal(expected, result.Intent);
        Assert.Equal(expected == AuditPrimaryReportIntent.Stale
                ? nameof(CaseReportGenerationState.Stale) : nameof(CaseReportGenerationState.Pending),
            await GenerationStateAsync(harness, currentId));
        await AssertSentVersionIsUntouchedAsync(harness, sentId);
    }

    /// <summary>The version after <paramref name="earlierId"/>, Pending with its report as <paramref name="filing"/> says.</summary>
    private static async Task<Guid> SeedNextVersionAsync(
        Harness harness, Guid earlierId, int ordinal, ReportCourtParts omitted, string filing)
    {
        await using (var setup = await harness.ContextAsync())
        {
            (await setup.Set<CaseReportGenerationEntity>().SingleAsync(item => item.Id == earlierId)).State =
                nameof(CaseReportGenerationState.Stale);
            await setup.SaveChangesAsync();
        }
        var currentId = await SeedCourtReportAsync(harness, deliverable: filing == "waiting", ordinal, omitted);
        await using var context = await harness.ContextAsync();
        (await context.Set<CaseReportGenerationEntity>().SingleAsync(item => item.Id == earlierId)).SupersededById = currentId;
        (await context.Set<CaseReportGenerationEntity>().SingleAsync(item => item.Id == currentId)).State =
            nameof(CaseReportGenerationState.Pending);
        var artifact = await context.Set<GeneratedCaseArtifactEntity>().SingleAsync(item => item.GenerationId == currentId);
        artifact.State = filing switch
        {
            "failed" => nameof(CaseReportArtifactStatus.Failed),
            "unconfirmed" => nameof(CaseReportArtifactStatus.Unknown),
            _ => nameof(CaseReportArtifactStatus.Pending)
        };
        artifact.Sha256 = null;
        await context.SaveChangesAsync();
        return currentId;
    }

    private static async Task AssertSentVersionIsUntouchedAsync(Harness harness, Guid sentId)
    {
        await using var read = await harness.ContextAsync();
        var artifact = await read.Set<GeneratedCaseArtifactEntity>().SingleAsync(item => item.GenerationId == sentId);
        Assert.Equal(nameof(CaseReportArtifactStatus.Confirmed), artifact.State);
        Assert.NotNull(artifact.VersionId);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AReturnKeepsSentEvidenceForTheBoundaryButAnUnlinkDoesNot(bool returned)
    {
        await using var harness = await Harness.CreateAsync();
        var generationId = await SeedCourtReportAsync(harness, deliverable: true);
        await using (var setup = await harness.ContextAsync())
        {
            var workflow = await setup.CaseWorkflows.SingleAsync(item => item.CaseId == harness.CaseId);
            workflow.State = returned ? nameof(CaseLifecycleState.ReportSent) : nameof(CaseLifecycleState.ReportPreparation);
            workflow.ReportSentEvidenceId = harness.EvidenceId;
            var evidence = await setup.CaseReportSentEvidence.SingleAsync(item => item.Id == harness.EvidenceId);
            evidence.CaseId = harness.CaseId;
            await setup.SaveChangesAsync();
        }
        var (version, token) = await harness.ClaimAsync("court-remove-evidence");
        if (returned)
            await harness.Workflows.ReturnToEngineerAsync(new(harness.CaseId, version, harness.Actor,
                "court-return-evidence", "The report needs more work.", token), default);
        else
            await harness.Workflows.UnlinkReportEvidenceAsync(new(harness.CaseId, version, harness.Actor,
                "court-unlink-evidence", "The evidence was linked in error.", token, harness.EvidenceId), default);

        var history = await new EfCaseReportSendHistoryQueries(
            harness.Services.GetRequiredService<IDbContextFactory<PegasusDbContext>>())
            .GetAsync(harness.CaseId, CaseWorkSelector.Primary, default);
        Assert.Equal(returned, history.AnySend);
        var result = await harness.CreateAudit.ExecuteAsync(await harness.RequestAsync("court-after-evidence"), default);
        Assert.Equal(returned ? AuditPrimaryReportIntent.None : AuditPrimaryReportIntent.Stale, result.Intent);
        await using var read = await harness.ContextAsync();
        Assert.Equal(returned ? nameof(CaseReportGenerationState.Confirmed) : nameof(CaseReportGenerationState.Stale),
            (await read.Set<CaseReportGenerationEntity>().SingleAsync(item => item.Id == generationId)).State);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(false, true)]
    public async Task SendingAndCreatingTheAuditRespectTheSameWorkflowBoundary(bool sendingFirst, bool scheduled)
    {
        await using var harness = await Harness.CreateAsync();
        var generationId = await SeedCourtReportAsync(harness, deliverable: true);
        var journal = new EfStaffMailSendStore(harness.Services.GetRequiredService<IDbContextFactory<PegasusDbContext>>());
        var command = new StaffMailSendCommand(harness.Actor, Guid.NewGuid(), 1, StaffMailPurpose.CaseReport,
            generationId, 1, StaffMailComposeMode.New, null, [new("recipient@example.test", null)], [],
            "Subject", "Body", [], "court-race-send");
        var send = await journal.PrepareAsync(command, new string('a', 64), DateTimeOffset.UtcNow, default);
        send = await journal.TransitionAsync(harness.Actor.SubjectId, send.Id, send.Version,
            StaffMailState.DraftCreating, StaffMailAttemptStage.CreateDraft, null, null, null, null, default);
        send = await journal.TransitionAsync(harness.Actor.SubjectId, send.Id, send.Version,
            StaffMailState.DraftReady, StaffMailAttemptStage.Attach, "draft", null, null, null, default);
        ScheduledMailFence? fence = null;
        if (scheduled)
        {
            var scheduleId = Guid.NewGuid();
            await using var scheduleContext = await harness.ContextAsync();
            scheduleContext.Set<ScheduledMailEntity>().Add(new()
            {
                Id = scheduleId, CaseId = harness.CaseId, ActorSubjectId = harness.Actor.SubjectId,
                MailboxId = command.ApprovedMailboxId, OperationKey = command.OperationKey, Payload = "{}",
                DueUtc = DateTimeOffset.UtcNow, Version = 2, State = ScheduledMailState.Dispatching
            });
            await scheduleContext.SaveChangesAsync();
            fence = new(scheduleId, 2);
        }
        async Task<StaffMailOperation> StartSend() => await journal.TransitionAsync(harness.Actor.SubjectId,
            send.Id, send.Version, StaffMailState.Sending, StaffMailAttemptStage.Send, "draft", null, null, null, default, fence);
        if (sendingFirst) send = await StartSend();
        var audit = await harness.CreateAudit.ExecuteAsync(await harness.RequestAsync("court-race-audit"), default);
        Assert.Equal(sendingFirst ? AuditPrimaryReportIntent.None : AuditPrimaryReportIntent.Stale, audit.Intent);
        if (!sendingFirst) await Assert.ThrowsAsync<ReportSendNotReadyException>(StartSend);
        await using var context = await harness.ContextAsync();
        var generation = await context.Set<CaseReportGenerationEntity>().SingleAsync(item => item.Id == generationId);
        Assert.Equal(sendingFirst ? nameof(CaseReportGenerationState.Confirmed) : nameof(CaseReportGenerationState.Stale), generation.State);
    }

    [Theory]
    [InlineData("graph_rejected_403", false, false)]
    [InlineData("report_not_ready", false, false)]
    [InlineData("graph_rejected_403", true, false)]
    [InlineData("report_not_ready", true, false)]
    [InlineData("graph_rejected_403", false, true)]
    public async Task ADefinitivelyFailedInFlightSendStalesOnlyAnUnsentChangedPrimary(
        string failureCode, bool otherSentEvidence, bool alreadyOmitted)
    {
        await using var harness = await Harness.CreateAsync();
        var generationId = await SeedCourtReportAsync(harness, deliverable: true);
        if (alreadyOmitted)
        {
            await using var setup = await harness.ContextAsync();
            var row = await setup.Set<CaseReportGenerationEntity>().SingleAsync(item => item.Id == generationId);
            var snapshot = JsonNode.Parse(row.SnapshotJson)!;
            snapshot["report"]!["omittedCourtParts"] = 7;
            row.SnapshotJson = snapshot.ToJsonString();
            await setup.SaveChangesAsync();
        }
        var journal = new EfStaffMailSendStore(harness.Services.GetRequiredService<IDbContextFactory<PegasusDbContext>>());
        var command = new StaffMailSendCommand(harness.Actor, Guid.NewGuid(), 1, StaffMailPurpose.CaseReport,
            generationId, 1, StaffMailComposeMode.New, null, [new("recipient@example.test", null)], [],
            "Subject", "Body", [], "court-failed-inflight");
        var send = await journal.PrepareAsync(command, new string('a', 64), DateTimeOffset.UtcNow, default);
        send = await journal.TransitionAsync(harness.Actor.SubjectId, send.Id, send.Version,
            StaffMailState.DraftCreating, StaffMailAttemptStage.CreateDraft, null, null, null, null, default);
        send = await journal.TransitionAsync(harness.Actor.SubjectId, send.Id, send.Version,
            StaffMailState.DraftReady, StaffMailAttemptStage.Attach, "draft", null, null, null, default);
        send = await journal.TransitionAsync(harness.Actor.SubjectId, send.Id, send.Version,
            StaffMailState.Sending, StaffMailAttemptStage.Send, "draft", null, null, null, default);
        var audit = await harness.CreateAudit.ExecuteAsync(await harness.RequestAsync("court-failed-audit"), default);
        Assert.Equal(AuditPrimaryReportIntent.None, audit.Intent);
        if (otherSentEvidence)
        {
            await using var setup = await harness.ContextAsync();
            var primary = await setup.CaseWorks.SingleAsync(item => item.Id == harness.CaseId);
            primary.ReportSentEvidenceId = harness.EvidenceId;
            await setup.SaveChangesAsync();
        }
        var failed = await journal.TransitionAsync(harness.Actor.SubjectId, send.Id, send.Version,
            StaffMailState.Failed, StaffMailAttemptStage.Send, "draft", null, null, failureCode, default);
        Assert.Equal(StaffMailState.Failed, failed.State);
        await using var read = await harness.ContextAsync();
        var generation = await read.Set<CaseReportGenerationEntity>().SingleAsync(item => item.Id == generationId);
        Assert.Equal(otherSentEvidence || alreadyOmitted ? nameof(CaseReportGenerationState.Confirmed)
            : nameof(CaseReportGenerationState.Stale), generation.State);
    }

    [Fact]
    public async Task AFailedSendStartedAfterCreateAuditDoesNotApplyLaterGridChanges()
    {
        await using var harness = await Harness.CreateAsync();
        var generationId = await SeedCourtReportAsync(harness, deliverable: true);
        await using (var setup = await harness.ContextAsync())
        {
            var workflow = await setup.CaseWorkflows.Include(item => item.Case).ThenInclude(item => item.Principal)
                .SingleAsync(item => item.CaseId == harness.CaseId);
            workflow.Case.Principal.CourtPartsOmissions = 0;
            await setup.SaveChangesAsync();
        }
        var audit = await harness.CreateAudit.ExecuteAsync(await harness.RequestAsync("court-prior-audit"), default);
        Assert.Equal(AuditPrimaryReportIntent.None, audit.Intent);
        await using (var setup = await harness.ContextAsync())
        {
            var principal = await setup.Cases.Where(item => item.Id == harness.CaseId)
                .Select(item => item.Principal).SingleAsync();
            principal.CourtPartsOmissions = 7;
            await setup.SaveChangesAsync();
        }
        var journal = new EfStaffMailSendStore(harness.Services.GetRequiredService<IDbContextFactory<PegasusDbContext>>());
        var command = new StaffMailSendCommand(harness.Actor, Guid.NewGuid(), 1, StaffMailPurpose.CaseReport,
            generationId, 1, StaffMailComposeMode.New, null, [new("recipient@example.test", null)], [],
            "Subject", "Body", [], "court-send-after-audit");
        var send = await journal.PrepareAsync(command, new string('a', 64), DateTimeOffset.UtcNow, default);
        send = await journal.TransitionAsync(harness.Actor.SubjectId, send.Id, send.Version,
            StaffMailState.DraftCreating, StaffMailAttemptStage.CreateDraft, null, null, null, null, default);
        send = await journal.TransitionAsync(harness.Actor.SubjectId, send.Id, send.Version,
            StaffMailState.DraftReady, StaffMailAttemptStage.Attach, "draft", null, null, null, default);
        send = await journal.TransitionAsync(harness.Actor.SubjectId, send.Id, send.Version,
            StaffMailState.Sending, StaffMailAttemptStage.Send, "draft", null, null, null, default);
        await journal.TransitionAsync(harness.Actor.SubjectId, send.Id, send.Version,
            StaffMailState.Failed, StaffMailAttemptStage.Send, "draft", null, null, "graph_rejected_403", default);
        await using var read = await harness.ContextAsync();
        Assert.Equal(nameof(CaseReportGenerationState.Confirmed),
            (await read.Set<CaseReportGenerationEntity>().SingleAsync(item => item.Id == generationId)).State);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ASecondSendStartedAfterCreateAuditStalesTheReportWhenBothSendsFail(bool originalFailsFirst)
    {
        await using var harness = await Harness.CreateAsync();
        var generationId = await SeedCourtReportAsync(harness, deliverable: true);
        var journal = new EfStaffMailSendStore(harness.Services.GetRequiredService<IDbContextFactory<PegasusDbContext>>());

        async Task<StaffMailOperation> StartSendAsync(string operationKey)
        {
            var command = new StaffMailSendCommand(harness.Actor, Guid.NewGuid(), 1, StaffMailPurpose.CaseReport,
                generationId, 1, StaffMailComposeMode.New, null, [new("recipient@example.test", null)], [],
                "Subject", "Body", [], operationKey);
            var operation = await journal.PrepareAsync(command, new string('a', 64), DateTimeOffset.UtcNow, default);
            operation = await journal.TransitionAsync(harness.Actor.SubjectId, operation.Id, operation.Version,
                StaffMailState.DraftCreating, StaffMailAttemptStage.CreateDraft, null, null, null, null, default);
            operation = await journal.TransitionAsync(harness.Actor.SubjectId, operation.Id, operation.Version,
                StaffMailState.DraftReady, StaffMailAttemptStage.Attach, "draft", null, null, null, default);
            return await journal.TransitionAsync(harness.Actor.SubjectId, operation.Id, operation.Version,
                StaffMailState.Sending, StaffMailAttemptStage.Send, "draft", null, null, null, default);
        }

        var original = await StartSendAsync("court-overlap-original");
        var audit = await harness.CreateAudit.ExecuteAsync(await harness.RequestAsync("court-overlap-audit"), default);
        Assert.Equal(AuditPrimaryReportIntent.None, audit.Intent);
        var later = await StartSendAsync("court-overlap-later");
        var first = originalFailsFirst ? original : later;
        var second = originalFailsFirst ? later : original;
        await journal.TransitionAsync(harness.Actor.SubjectId, first.Id, first.Version,
            StaffMailState.Failed, StaffMailAttemptStage.Send, "draft", null, null, "graph_rejected_403", default);
        await using (var read = await harness.ContextAsync())
        {
            Assert.Equal(nameof(CaseReportGenerationState.Confirmed),
                (await read.Set<CaseReportGenerationEntity>().SingleAsync(item => item.Id == generationId)).State);
        }
        await journal.TransitionAsync(harness.Actor.SubjectId, second.Id, second.Version,
            StaffMailState.Failed, StaffMailAttemptStage.Send, "draft", null, null, "graph_rejected_403", default);
        await using var after = await harness.ContextAsync();
        Assert.Equal(nameof(CaseReportGenerationState.Stale),
            (await after.Set<CaseReportGenerationEntity>().SingleAsync(item => item.Id == generationId)).State);
    }

    [Theory]
    [InlineData("graph_rejected_403", "ahead")]
    [InlineData("report_not_ready", "equal")]
    public async Task AFailedSendStalesTheNewerReportTheAuditActuallySpared(string failureCode, string clock)
    {
        await using var harness = await Harness.CreateAsync();
        var firstId = await SeedCourtReportAsync(harness, deliverable: true);
        var journal = new EfStaffMailSendStore(harness.Services.GetRequiredService<IDbContextFactory<PegasusDbContext>>());
        var command = new StaffMailSendCommand(harness.Actor, Guid.NewGuid(), 1, StaffMailPurpose.CaseReport,
            firstId, 1, StaffMailComposeMode.New, null, [new("recipient@example.test", null)], [],
            "Subject", "Body", [], "court-superseded-send");
        var send = await journal.PrepareAsync(command, new string('a', 64), DateTimeOffset.UtcNow, default);
        send = await journal.TransitionAsync(harness.Actor.SubjectId, send.Id, send.Version,
            StaffMailState.DraftCreating, StaffMailAttemptStage.CreateDraft, null, null, null, null, default);
        send = await journal.TransitionAsync(harness.Actor.SubjectId, send.Id, send.Version,
            StaffMailState.DraftReady, StaffMailAttemptStage.Attach, "draft", null, null, null, default);
        send = await journal.TransitionAsync(harness.Actor.SubjectId, send.Id, send.Version,
            StaffMailState.Sending, StaffMailAttemptStage.Send, "draft", null, null, null, default);
        await using (var setup = await harness.ContextAsync())
        {
            var first = await setup.Set<CaseReportGenerationEntity>().SingleAsync(item => item.Id == firstId);
            first.State = nameof(CaseReportGenerationState.Stale);
            if (clock == "ahead")
            {
                var operation = await setup.Set<StaffMailSendOperationEntity>().SingleAsync(item => item.Id == send.Id);
                operation.LastAttemptAtUtc = DateTimeOffset.UtcNow.AddDays(1);
            }
            await setup.SaveChangesAsync();
        }
        var secondId = await SeedCourtReportAsync(harness, deliverable: true, ordinal: 100);
        await using (var setup = await harness.ContextAsync())
        {
            var first = await setup.Set<CaseReportGenerationEntity>().SingleAsync(item => item.Id == firstId);
            first.SupersededById = secondId;
            await setup.SaveChangesAsync();
        }
        var audit = await harness.CreateAudit.ExecuteAsync(await harness.RequestAsync("court-superseded-audit"), default);
        Assert.Equal(AuditPrimaryReportIntent.None, audit.Intent);
        if (clock == "ahead")
        {
            await using var setup = await harness.ContextAsync();
            var principal = await setup.Cases.Where(item => item.Id == harness.CaseId)
                .Select(item => item.Principal).SingleAsync();
            principal.CourtPartsOmissions = 0;
            await setup.SaveChangesAsync();
        }
        if (clock == "equal")
        {
            await using var setup = await harness.ContextAsync();
            var createdAt = await setup.CaseWorks.Where(item => item.Id == audit.AuditWorkId)
                .Select(item => item.CreatedAtUtc).SingleAsync();
            var operation = await setup.Set<StaffMailSendOperationEntity>().SingleAsync(item => item.Id == send.Id);
            operation.LastAttemptAtUtc = createdAt;
            await setup.SaveChangesAsync();
        }
        await journal.TransitionAsync(harness.Actor.SubjectId, send.Id, send.Version,
            StaffMailState.Failed, StaffMailAttemptStage.Send, "draft", null, null, failureCode, default);
        await using var read = await harness.ContextAsync();
        Assert.Equal(nameof(CaseReportGenerationState.Stale),
            (await read.Set<CaseReportGenerationEntity>().SingleAsync(item => item.Id == secondId)).State);
    }

    private const ReportCourtParts AllCourtParts = (ReportCourtParts)7;

    /// <summary>A Case with its Audit, and a first report made since that leaves out <paramref name="omitted"/>.</summary>
    private static async Task<(Guid AuditId, Guid ReportId)> SeedAuditedCourtReportAsync(
        Harness harness, ReportCourtParts omitted, bool deliverable = true)
    {
        await SeedCourtReportAsync(harness, deliverable: false);
        var audit = await harness.CreateAudit.ExecuteAsync(await harness.RequestAsync("court-undo-setup"), default);
        Assert.Equal(AuditPrimaryReportIntent.Stale, audit.Intent);
        return (audit.AuditWorkId, await SeedCourtReportAsync(harness, deliverable, ordinal: 100, omitted));
    }

    private static async Task<string> GenerationStateAsync(Harness harness, Guid generationId)
    {
        await using var read = await harness.ContextAsync();
        return await read.Set<CaseReportGenerationEntity>().Where(item => item.Id == generationId)
            .Select(item => item.State).SingleAsync();
    }

    private static async Task<(EfStaffMailSendStore Journal, StaffMailOperation Send)> StartCourtSendAsync(
        Harness harness, Guid generationId, string operationKey)
    {
        var journal = new EfStaffMailSendStore(harness.Services.GetRequiredService<IDbContextFactory<PegasusDbContext>>());
        var command = new StaffMailSendCommand(harness.Actor, Guid.NewGuid(), 1, StaffMailPurpose.CaseReport,
            generationId, 1, StaffMailComposeMode.New, null, [new("recipient@example.test", null)], [],
            "Subject", "Body", [], operationKey);
        var send = await journal.PrepareAsync(command, new string('a', 64), DateTimeOffset.UtcNow, default);
        send = await journal.TransitionAsync(harness.Actor.SubjectId, send.Id, send.Version,
            StaffMailState.DraftCreating, StaffMailAttemptStage.CreateDraft, null, null, null, null, default);
        send = await journal.TransitionAsync(harness.Actor.SubjectId, send.Id, send.Version,
            StaffMailState.DraftReady, StaffMailAttemptStage.Attach, "draft", null, null, null, default);
        return (journal, await journal.TransitionAsync(harness.Actor.SubjectId, send.Id, send.Version,
            StaffMailState.Sending, StaffMailAttemptStage.Send, "draft", null, null, null, default));
    }

    [Theory]
    [InlineData(true, true, true, AuditPrimaryReportIntent.Replace)]
    [InlineData(true, true, false, AuditPrimaryReportIntent.Stale)]
    [InlineData(true, false, true, AuditPrimaryReportIntent.Stale)]
    [InlineData(false, true, true, AuditPrimaryReportIntent.None)]
    public async Task UndoRemakesAnUnsentFirstReportThatLeftPartsOut(
        bool omitted, bool deliverable, bool renders, AuditPrimaryReportIntent expected)
    {
        await using var harness = await Harness.CreateAsync();
        var (auditId, reportId) = await SeedAuditedCourtReportAsync(
            harness, omitted ? AllCourtParts : ReportCourtParts.None, deliverable);
        var before = await GenerationStateAsync(harness, reportId);
        var undo = harness.Services.GetRequiredService<UndoAudit>();
        var request = (await harness.UndoRequestAsync(auditId, "court-undo")) with { RendersReplacement = renders };

        var result = await undo.ExecuteAsync(request, default);

        Assert.Equal(expected, result.Intent);
        Assert.Equal(expected == AuditPrimaryReportIntent.None ? before : nameof(CaseReportGenerationState.Stale),
            await GenerationStateAsync(harness, reportId));
        var replay = await undo.ExecuteAsync(request, default);
        Assert.True(replay.IsReplay);
        Assert.Equal((result.Intent, result.CommittedVersion, result.State),
            (replay.Intent, replay.CommittedVersion, replay.State));
        await Assert.ThrowsAsync<CaseOperationConflictException>(
            () => undo.ExecuteAsync(request with { RendersReplacement = !renders }, default));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TheUndoDialogMustConfirmTheReportItWouldReplace(bool namedAnother)
    {
        await using var harness = await Harness.CreateAsync();
        var (auditId, reportId) = await SeedAuditedCourtReportAsync(harness, AllCourtParts);
        var request = (await harness.UndoRequestAsync(auditId, "court-undo-confirm")) with
        {
            RendersReplacement = true, ConfirmsReplacement = true,
            ConfirmedReplacement = namedAnother ? Guid.NewGuid() : null
        };
        await Assert.ThrowsAsync<CaseVersionConflictException>(
            () => harness.Services.GetRequiredService<UndoAudit>().ExecuteAsync(request, default));
        Assert.Equal(nameof(CaseReportGenerationState.Confirmed), await GenerationStateAsync(harness, reportId));
        await using var read = await harness.ContextAsync();
        Assert.Equal(auditId, await CaseWorkScope.CurrentIdAsync(read, harness.CaseId, default));
    }

    /// <summary>
    /// A send in flight at Undo keeps the report until it fails. A second
    /// Audit made meanwhile leaves it alone only where the Principal's grid
    /// then leaves out the same parts; a grid changed after it counts for nothing.
    /// </summary>
    [Theory]
    [InlineData(null, null, true)]
    [InlineData(AllCourtParts, null, false)]
    [InlineData(ReportCourtParts.None, null, true)]
    [InlineData(ReportCourtParts.StatementPage, null, true)]
    [InlineData(AllCourtParts, ReportCourtParts.None, false)]
    public async Task AFailedSendAfterUndoStalesTheReportUnlessTheNextAuditLeavesOutTheSameParts(
        ReportCourtParts? gridAtCreate, ReportCourtParts? gridAfterCreate, bool stales)
    {
        await using var harness = await Harness.CreateAsync();
        var (auditId, reportId) = await SeedAuditedCourtReportAsync(harness, AllCourtParts);
        var (journal, send) = await StartCourtSendAsync(harness, reportId, "court-undo-inflight");
        var undone = await harness.Services.GetRequiredService<UndoAudit>().ExecuteAsync(
            (await harness.UndoRequestAsync(auditId, "court-undo-sending")) with { RendersReplacement = true }, default);
        Assert.Equal(AuditPrimaryReportIntent.None, undone.Intent);
        async Task SetGridAsync(ReportCourtParts totalLoss)
        {
            await using var setup = await harness.ContextAsync();
            (await setup.Cases.Include(item => item.Principal).SingleAsync(item => item.Id == harness.CaseId))
                .Principal.CourtPartsOmissions = (int)totalLoss;
            await setup.SaveChangesAsync();
        }
        if (gridAtCreate is { } grid)
        {
            await SetGridAsync(grid);
            var again = await harness.CreateAudit.ExecuteAsync(await harness.RequestAsync("court-create-again"), default);
            Assert.Equal(AuditPrimaryReportIntent.None, again.Intent);
        }
        if (gridAfterCreate is { } later)
        {
            await SetGridAsync(later);
        }

        await journal.TransitionAsync(harness.Actor.SubjectId, send.Id, send.Version,
            StaffMailState.Failed, StaffMailAttemptStage.Send, "draft", null, null, "graph_rejected_403", default);

        Assert.Equal(stales ? nameof(CaseReportGenerationState.Stale) : nameof(CaseReportGenerationState.Confirmed),
            await GenerationStateAsync(harness, reportId));
    }

    /// <summary>
    /// The first report sent and returned while no Audit stood stays a sent
    /// report when a second Audit follows the undone one.
    /// </summary>
    [Fact]
    public async Task ASendReturnedAfterUndoStillCountsWhenTheAuditIsCreatedAgain()
    {
        await using var harness = await Harness.CreateAsync();
        var (auditId, _) = await SeedAuditedCourtReportAsync(harness, AllCourtParts);
        await harness.Services.GetRequiredService<UndoAudit>().ExecuteAsync(
            await harness.UndoRequestAsync(auditId, "court-undo-first"), default);
        var reportId = await SeedCourtReportAsync(harness, deliverable: true, ordinal: 101);
        await using (var setup = await harness.ContextAsync())
        {
            var workflow = await setup.CaseWorkflows.SingleAsync(item => item.CaseId == harness.CaseId);
            workflow.State = nameof(CaseLifecycleState.ReportSent);
            workflow.ReportSentEvidenceId = harness.EvidenceId;
            (await setup.CaseReportSentEvidence.SingleAsync(item => item.Id == harness.EvidenceId)).CaseId = harness.CaseId;
            await setup.SaveChangesAsync();
        }
        var (version, token) = await harness.ClaimAsync("court-return-between");
        await harness.Workflows.ReturnToEngineerAsync(new(harness.CaseId, version, harness.Actor,
            "court-return-between-audits", "The report needs more work.", token), default);

        var again = await harness.CreateAudit.ExecuteAsync(await harness.RequestAsync("court-second-audit"), default);

        Assert.Equal(AuditPrimaryReportIntent.None, again.Intent);
        Assert.Equal(nameof(CaseReportGenerationState.Confirmed), await GenerationStateAsync(harness, reportId));
    }

    [Fact]
    public async Task APrimaryCarriedAsTheSecondReportCountsAsHavingLeft()
    {
        await using var harness = await Harness.CreateAsync();
        var primaryId = await SeedCourtReportAsync(harness, deliverable: false);
        var auditWorkId = Guid.NewGuid();
        var auditGenerationId = Guid.NewGuid();
        await using (var context = await harness.ContextAsync())
        {
            context.CaseWorks.Add(new() { Id = auditWorkId, CaseId = harness.CaseId,
                Kind = CaseWorkKinds.Audit, CreatedAtUtc = DateTimeOffset.UtcNow });
            context.Set<CaseReportGenerationEntity>().Add(new()
            {
                Id = auditGenerationId, CaseId = harness.CaseId, WorkId = auditWorkId, CaseVersion = 5,
                SnapshotHash = new string('c', 64), SnapshotJson = ReportGenerationSnapshotFixture.Json(harness.CaseId, "audit-report"),
                TemplateVersion = "test", RendererVersion = "test", State = nameof(CaseReportGenerationState.Pending),
                GeneratedAtUtc = DateTimeOffset.UtcNow, Version = 1
            });
            await context.SaveChangesAsync();
        }
        var journal = new EfStaffMailSendStore(harness.Services.GetRequiredService<IDbContextFactory<PegasusDbContext>>());
        var command = new StaffMailSendCommand(harness.Actor, Guid.NewGuid(), 1, StaffMailPurpose.CaseReport,
            auditGenerationId, 1, StaffMailComposeMode.New, null, [], [], "Subject", "Body", [], "court-second",
            SecondReport: new(primaryId, 1));
        var operation = await journal.PrepareAsync(command, new string('a', 64), DateTimeOffset.UtcNow, default);
        await using var read = await harness.ContextAsync();
        var send = await read.Set<StaffMailSendOperationEntity>().SingleAsync(item => item.Id == operation.Id);
        send.State = StaffMailState.Submitted;
        await read.SaveChangesAsync();
        Assert.True(await EfCaseReportSendHistoryQueries.AnySendAsync(read, harness.CaseId, harness.CaseId, default));
    }

    [Fact]
    public async Task SendingBothReportsRefusesWhenTheSecondPrimaryHasGoneStale()
    {
        await using var harness = await Harness.CreateAsync();
        var primaryId = await SeedCourtReportAsync(harness, deliverable: true);
        var audit = await harness.CreateAudit.ExecuteAsync(await harness.RequestAsync("court-second-audit"), default);
        var auditGenerationId = Guid.NewGuid();
        await using (var context = await harness.ContextAsync())
        {
            var primaryArtifact = await context.Set<GeneratedCaseArtifactEntity>().SingleAsync(item => item.GenerationId == primaryId);
            context.Set<CaseReportGenerationEntity>().Add(new()
            {
                Id = auditGenerationId, CaseId = harness.CaseId, WorkId = audit.AuditWorkId, CaseVersion = 5,
                SnapshotHash = new string('c', 64), SnapshotJson = ReportGenerationSnapshotFixture.Json(harness.CaseId, "audit-report"),
                TemplateVersion = "test", RendererVersion = "test", State = nameof(CaseReportGenerationState.Confirmed),
                GeneratedAtUtc = DateTimeOffset.UtcNow, Version = 1
            });
            context.Set<GeneratedCaseArtifactEntity>().Add(new()
            {
                Id = Guid.NewGuid(), GenerationId = auditGenerationId, VersionId = primaryArtifact.VersionId,
                Kind = nameof(CaseReportArtifactKind.AssessmentReport), State = nameof(CaseReportArtifactStatus.Confirmed),
                Sha256 = primaryArtifact.Sha256, OperationKey = "court-second-audit-report"
            });
            await context.SaveChangesAsync();
        }
        var journal = new EfStaffMailSendStore(harness.Services.GetRequiredService<IDbContextFactory<PegasusDbContext>>());
        var command = new StaffMailSendCommand(harness.Actor, Guid.NewGuid(), 1, StaffMailPurpose.CaseReport,
            auditGenerationId, 1, StaffMailComposeMode.New, null, [], [], "Subject", "Body", [], "court-second-send",
            SecondReport: new(primaryId, 1));
        var send = await journal.PrepareAsync(command, new string('a', 64), DateTimeOffset.UtcNow, default);
        send = await journal.TransitionAsync(harness.Actor.SubjectId, send.Id, send.Version,
            StaffMailState.DraftCreating, StaffMailAttemptStage.CreateDraft, null, null, null, null, default);
        send = await journal.TransitionAsync(harness.Actor.SubjectId, send.Id, send.Version,
            StaffMailState.DraftReady, StaffMailAttemptStage.Attach, "draft", null, null, null, default);
        await Assert.ThrowsAsync<ReportSendNotReadyException>(() => journal.TransitionAsync(harness.Actor.SubjectId,
            send.Id, send.Version, StaffMailState.Sending, StaffMailAttemptStage.Send, "draft", null, null, null, default));
    }

    [Fact]
    public async Task ABookedReportIsHeldWhenCreateAuditMakesItsCopyStale()
    {
        await using var harness = await Harness.CreateAsync();
        var generationId = await SeedCourtReportAsync(harness, deliverable: true);
        Guid mailboxId;
        StaffMailAttachment attachment;
        await using (var context = await harness.ContextAsync())
        {
            mailboxId = await context.ApprovedMailboxes.Select(item => item.Id).FirstAsync();
            var artifact = await context.Set<GeneratedCaseArtifactEntity>().SingleAsync(item => item.GenerationId == generationId);
            var version = await context.Set<DocumentVersionEntity>().SingleAsync(item => item.Id == artifact.VersionId);
            attachment = new(version.DocumentId, version.Id, version.Sha256, version.ContentLength,
                version.FileName, version.MediaType);
        }
        var request = await harness.RequestAsync("court-booked-audit");
        var command = new StaffMailSendCommand(harness.Actor, mailboxId, 1, StaffMailPurpose.CaseReport,
            generationId, 1, StaffMailComposeMode.New, null,
            [new("recipient@example.test", null)], [], "Subject", "Body", [attachment], "court-booked-send");
        var readiness = new ReportSendReadinessRequest(harness.Actor, harness.CaseId, generationId, 1, [attachment]);
        var item = new ScheduledMail(Guid.NewGuid(), harness.CaseId, request.ExpectedVersion,
            DateTimeOffset.UtcNow.AddMinutes(5), 1, ScheduledMailState.Pending, command, Report: readiness);
        var schedules = new EfScheduledMailStore(harness.Services.GetRequiredService<IDbContextFactory<PegasusDbContext>>());
        await schedules.BookAsync(item, default);
        Assert.DoesNotContain(ScheduledMailReasons.Report, await schedules.HoldReasonsAsync(item, default));
        await harness.CreateAudit.ExecuteAsync(request, default);
        Assert.Contains(ScheduledMailReasons.Report, await schedules.HoldReasonsAsync(item, default));
    }

    [Fact]
    public async Task AReportSendWaitsForTheWorkflowLockAndRechecksAfterIt()
    {
        await using var harness = await Harness.CreateAsync();
        var generationId = await SeedCourtReportAsync(harness, deliverable: true);
        var factory = harness.Services.GetRequiredService<IDbContextFactory<PegasusDbContext>>();
        var journal = new EfStaffMailSendStore(factory);
        var command = new StaffMailSendCommand(harness.Actor, Guid.NewGuid(), 1, StaffMailPurpose.CaseReport,
            generationId, 1, StaffMailComposeMode.New, null, [new("recipient@example.test", null)], [],
            "Subject", "Body", [], "court-lock-send");
        var send = await journal.PrepareAsync(command, new string('a', 64), DateTimeOffset.UtcNow, default);
        send = await journal.TransitionAsync(harness.Actor.SubjectId, send.Id, send.Version,
            StaffMailState.DraftCreating, StaffMailAttemptStage.CreateDraft, null, null, null, null, default);
        send = await journal.TransitionAsync(harness.Actor.SubjectId, send.Id, send.Version,
            StaffMailState.DraftReady, StaffMailAttemptStage.Attach, "draft", null, null, null, default);
        await using var context = await harness.ContextAsync();
        await using var transaction = await context.Database.BeginReadCommittedAsync(default);
        await EfCaseWorkflowStore.AcquireWorkflowMutationLockAsync(context, harness.CaseId, default);
        var sending = journal.TransitionAsync(harness.Actor.SubjectId, send.Id, send.Version,
            StaffMailState.Sending, StaffMailAttemptStage.Send, "draft", null, null, null, default);
        Assert.NotSame(sending, await Task.WhenAny(sending, Task.Delay(500)));
        await EfCaseReportGenerationStore.MarkWorkStaleAsync(context, harness.CaseId, harness.CaseId,
            CaseReportStaleReasons.ReportContentChanged, DateTimeOffset.UtcNow, default);
        await context.SaveChangesAsync();
        await transaction.CommitAsync();
        await Assert.ThrowsAsync<ReportSendNotReadyException>(() => sending);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TheSendRecheckAcceptsAStoringReportOnlyWithItsVersionHash(bool hasHash)
    {
        await using var harness = await Harness.CreateAsync();
        var generationId = await SeedCourtReportAsync(harness, deliverable: true);
        await using (var context = await harness.ContextAsync())
        {
            var artifact = await context.Set<GeneratedCaseArtifactEntity>().SingleAsync(item => item.GenerationId == generationId);
            artifact.State = nameof(CaseReportArtifactStatus.Pending);
            artifact.Sha256 = null;
            var version = await context.Set<DocumentVersionEntity>().SingleAsync(item => item.Id == artifact.VersionId);
            if (!hasHash) version.Sha256 = string.Empty;
            await context.SaveChangesAsync();
        }
        var journal = new EfStaffMailSendStore(harness.Services.GetRequiredService<IDbContextFactory<PegasusDbContext>>());
        var command = new StaffMailSendCommand(harness.Actor, Guid.NewGuid(), 1, StaffMailPurpose.CaseReport,
            generationId, 1, StaffMailComposeMode.New, null, [new("recipient@example.test", null)], [],
            "Subject", "Body", [], "court-storing-send");
        var send = await journal.PrepareAsync(command, new string('a', 64), DateTimeOffset.UtcNow, default);
        send = await journal.TransitionAsync(harness.Actor.SubjectId, send.Id, send.Version,
            StaffMailState.DraftCreating, StaffMailAttemptStage.CreateDraft, null, null, null, null, default);
        send = await journal.TransitionAsync(harness.Actor.SubjectId, send.Id, send.Version,
            StaffMailState.DraftReady, StaffMailAttemptStage.Attach, "draft", null, null, null, default);
        Task<StaffMailOperation> Start() => journal.TransitionAsync(harness.Actor.SubjectId, send.Id, send.Version,
            StaffMailState.Sending, StaffMailAttemptStage.Send, "draft", null, null, null, default);
        if (hasHash) Assert.Equal(StaffMailState.Sending, (await Start()).State);
        else await Assert.ThrowsAsync<ReportSendNotReadyException>(Start);
    }

    private static async Task<Guid> SeedCourtReportAsync(
        Harness harness, bool deliverable, int ordinal = 99, ReportCourtParts omitted = ReportCourtParts.None)
    {
        await using var context = await harness.ContextAsync();
        var workflow = await context.CaseWorkflows.Include(item => item.Case).ThenInclude(item => item.Principal)
            .SingleAsync(item => item.CaseId == harness.CaseId);
        workflow.ReportSentEvidenceId = null;
        workflow.State = nameof(CaseLifecycleState.ReportPreparation);
        workflow.Case.Principal.CourtPartsOmissions = 7;
        var generationId = Guid.NewGuid();
        var json = JsonNode.Parse(ReportGenerationSnapshotFixture.Json(harness.CaseId, "court-fixture"))!.AsObject();
        json["report"]!["outcome"] = 0;
        if (omitted != ReportCourtParts.None) json["report"]!["omittedCourtParts"] = (int)omitted;
        context.Set<CaseReportGenerationEntity>().Add(new()
        {
            Id = generationId, CaseId = harness.CaseId, WorkId = harness.CaseId, CaseVersion = workflow.Version,
            SnapshotHash = new string('a', 64), SnapshotJson = json.ToJsonString(), TemplateVersion = "test",
            RendererVersion = "test", State = deliverable ? nameof(CaseReportGenerationState.Confirmed) : nameof(CaseReportGenerationState.Pending),
            GeneratedAtUtc = DateTimeOffset.UtcNow, Version = 1
        });
        Guid? versionId = null;
        if (deliverable)
        {
            var documentId = Guid.NewGuid();
            versionId = Guid.NewGuid();
            context.Set<CaseDocumentEntity>().Add(new() { Id = documentId, CaseId = harness.CaseId,
                Ordinal = ordinal, SourceOccurrenceIdentity = $"court:{documentId:N}" });
            context.Set<DocumentVersionEntity>().Add(new() { Id = versionId.Value, DocumentId = documentId,
                Version = 1, FileName = "report.pdf", MediaType = "application/pdf", ContentLength = 10,
                Sha256 = new string('b', 64), CustodyStatus = DocumentCustodyStatus.Confirmed,
                CreatedAtUtc = DateTimeOffset.UtcNow, CreatedBy = "test", IsCurrent = true });
        }
        context.Set<GeneratedCaseArtifactEntity>().Add(new()
        {
            Id = Guid.NewGuid(), GenerationId = generationId, VersionId = versionId,
            Kind = nameof(CaseReportArtifactKind.AssessmentReport),
            State = deliverable ? nameof(CaseReportArtifactStatus.Confirmed) : nameof(CaseReportArtifactStatus.Pending),
            Sha256 = deliverable ? new string('b', 64) : null, OperationKey = $"court:{generationId:N}"
        });
        await context.SaveChangesAsync();
        return generationId;
    }

    /// <summary>The seeded Inspection's frozen calculation: the guide retail less a condition deduction.</summary>
    private static readonly ValuationCalculation SeededCalculation = new(
        GuideRetailValue: 12500m,
        CommercialVatApplied: false,
        CommercialVatAmount: 0m,
        ValueIncludingVat: 12500m,
        PriorTotalLossPercentage: null,
        PriorTotalLossAmount: 0m,
        Additions: [],
        AdditionsTotal: 0m,
        ConditionDeduction: 500m,
        Proposal: 12000m);

    [Fact]
    public async Task CreateAuditKeepsOneCaseAndCopiesTheInspectionIntoItsAuditWork()
    {
        await using var harness = await Harness.CreateAsync();
        var request = await harness.RequestAsync("create-audit");
        var before = await harness.Workflows.GetAsync(harness.CaseId, default);

        var result = await harness.CreateAudit.ExecuteAsync(request, default);

        Assert.False(result.IsReplay);
        Assert.Equal(AuditReference, result.AuditReference);
        Assert.Equal(harness.CaseId, result.Case.CaseId);
        Assert.Equal(Reference, result.Case.Reference);
        Assert.Equal(AuditReference, result.Case.AuditReference);
        Assert.NotNull(harness.Services.GetRequiredService<ICreateAudit>());

        await using var context = await harness.ContextAsync();
        Assert.Equal(1, await context.Cases.CountAsync(
            item => item.Reference == Reference || item.Reference == AuditReference));
        var caseEntity = await context.Cases.AsNoTracking().SingleAsync(item => item.Id == harness.CaseId);
        Assert.Equal(Reference, caseEntity.Reference);
        Assert.Equal(AuditReference, caseEntity.AuditReference);

        var works = await context.CaseWorks.AsNoTracking()
            .Where(item => item.CaseId == harness.CaseId)
            .ToListAsync();
        Assert.Equal(2, works.Count);
        var primary = Assert.Single(works, item => item.Kind == CaseWorkKinds.Primary);
        var audit = Assert.Single(works, item => item.Kind == CaseWorkKinds.Audit);
        Assert.Equal(harness.CaseId, primary.Id);
        Assert.Equal(result.AuditWorkId, audit.Id);
        Assert.Equal(harness.ApprovalId, primary.ReportApprovalId);
        Assert.Equal(harness.EvidenceId, primary.ReportSentEvidenceId);
        Assert.Null(audit.ReportApprovalId);
        Assert.Null(audit.ReportSentEvidenceId);

        var workflow = await context.CaseWorkflows.AsNoTracking().SingleAsync(item => item.CaseId == harness.CaseId);
        Assert.Equal(nameof(CaseLifecycleState.ReportPreparation), workflow.State);
        Assert.Null(workflow.ClosureOutcome);
        Assert.Equal(harness.EngineerId, workflow.AssignedEngineerId);
        Assert.Equal(harness.EngineerId, workflow.SignOffEngineerId);
        Assert.Null(workflow.ReportApprovalId);
        Assert.Null(workflow.ReportSentEvidenceId);
        Assert.Equal(before!.Version + 1, workflow.Version);
        Assert.Null(workflow.EditLeaseTokenHash);

        var custodyWork = await context.ExternalWorkItems.AsNoTracking()
            .SingleAsync(item => item.CaseId == harness.CaseId
                && item.Kind == ExternalWorkKinds.CreateAuditReferenceCustody);
        Assert.Equal($"audit-reference-custody:{harness.CaseId:N}", custodyWork.OperationKey);
        Assert.Equal("pending", custodyWork.State);
        Assert.False(string.IsNullOrWhiteSpace(custodyWork.AuditFolderCreationToken));
        Assert.Equal(custodyWork.Id, Assert.Single(harness.Publisher.Published));

        var history = await context.CaseWorkflowEvents.AsNoTracking()
            .SingleAsync(item => item.CaseId == harness.CaseId && item.OperationKey == "create-audit");
        Assert.Equal("audit_created", history.EventType);
        Assert.Equal($"Audit {AuditReference} created by {harness.EngineerUserName}", history.Reason);

        await AssertTheAuditIsAFullCopyAsync(context, harness, audit.Id);
    }

    [Fact]
    public async Task TheSentBoundaryBelongsToEachWork()
    {
        await using var harness = await Harness.CreateAsync();
        var result = await harness.CreateAudit.ExecuteAsync(await harness.RequestAsync("mileage-sent-boundary"), default);
        await using var context = await harness.ContextAsync();
        Assert.True(await WorkMileageSentBoundary.HasSentReportAsync(context, harness.CaseId, harness.CaseId, default));
        Assert.False(await WorkMileageSentBoundary.HasSentReportAsync(context, harness.CaseId, result.AuditWorkId, default));
    }

    [Fact]
    public async Task CreateAuditCanonicalizesCopiedMileageUnitAndPreservesItsProvenanceAndClear()
    {
        await using var harness = await Harness.CreateAsync();
        var clearedAt = DateTimeOffset.Parse("2026-11-01T10:00:00+00:00", System.Globalization.CultureInfo.InvariantCulture);
        await using (var context = await harness.ContextAsync())
        {
            var existing = await context.Set<CaseDataFieldEntity>()
                .Where(item => item.WorkId == harness.CaseId && item.FieldName == CaseDataFieldNames.VehicleMileageUnit)
                .ToListAsync();
            context.RemoveRange(existing);
            context.Set<CaseDataFieldEntity>().AddRange(
                new CaseDataFieldEntity
                {
                    WorkId = harness.CaseId,
                    FieldName = CaseDataFieldNames.VehicleMileageUnit,
                    ValueKind = CaseDataCodes.Fact,
                    ValueType = CaseDataCodes.Text,
                    Value = "Miles",
                    SourceKind = CaseDataCodes.IntakeEvidence,
                    SourceIdentity = "original-mileage-unit",
                    SourceLabel = "instructions.pdf",
                    PolicyKey = "instruction-reader",
                    PolicyVersion = 1
                },
                new CaseDataFieldEntity
                {
                    WorkId = harness.CaseId,
                    FieldName = CaseDataFieldNames.VehicleMileageUnit,
                    ValueKind = CaseDataCodes.Confirmed,
                    ValueType = CaseDataCodes.Text,
                    Value = string.Empty,
                    SourceKind = CaseDataCodes.StaffCorrection,
                    SourceIdentity = "cleared-mileage-unit",
                    SourceLabel = "Staff",
                    PolicyKey = "staff-correction",
                    PolicyVersion = 1,
                    ConfirmedByActor = "staff:test",
                    ConfirmedAtUtc = clearedAt
                });
            await context.SaveChangesAsync();
        }

        var result = await harness.CreateAudit.ExecuteAsync(await harness.RequestAsync("copy-normalized-mileage-unit"), default);

        await using var after = await harness.ContextAsync();
        var copiedFact = await after.Set<CaseDataFieldEntity>().SingleAsync(item => item.WorkId == result.AuditWorkId
            && item.FieldName == CaseDataFieldNames.VehicleMileageUnit && item.ValueKind == CaseDataCodes.Fact);
        Assert.Equal("miles", copiedFact.Value);
        Assert.Equal(CaseDataCodes.IntakeEvidence, copiedFact.SourceKind);
        Assert.Equal("original-mileage-unit", copiedFact.SourceIdentity);
        Assert.Equal("instructions.pdf", copiedFact.SourceLabel);
        Assert.Equal("instruction-reader", copiedFact.PolicyKey);
        var cleared = await after.Set<CaseDataFieldEntity>().SingleAsync(item => item.WorkId == result.AuditWorkId
            && item.FieldName == CaseDataFieldNames.VehicleMileageUnit && item.ValueKind == CaseDataCodes.Confirmed);
        Assert.Equal(string.Empty, cleared.Value);
        Assert.Equal("cleared-mileage-unit", cleared.SourceIdentity);
        Assert.Equal("staff:test", cleared.ConfirmedByActor);
        Assert.Equal(clearedAt, cleared.ConfirmedAtUtc);
    }

    [Fact]
    public async Task CreateAuditCopiesMileageCandidatesAndTheirDecisionsToItsOwnWork()
    {
        await using var harness = await Harness.CreateAsync();
        var candidateId = Guid.NewGuid();
        var now = DateTimeOffset.Parse("2026-11-01T10:00:00+00:00", System.Globalization.CultureInfo.InvariantCulture);
        await using (var context = await harness.ContextAsync())
        {
            context.WorkMileageCandidates.Add(new()
            {
                Id = candidateId,
                WorkId = harness.CaseId,
                SourceKind = "Document",
                Rank = 2,
                SourceIdentity = "report-1",
                Occurrence = "page-1",
                Value = 42_000,
                Unit = "Miles",
                ObservedAtUtc = now,
                Qualifier = "Reading",
                Registration = "AA11AAA",
                PolicyKey = "test-report",
                PolicyVersion = 1
            });
            context.WorkMileageDecisions.Add(new()
            {
                Id = Guid.NewGuid(), CandidateId = candidateId, Sequence = 1,
                CheckOutcome = "NotCheckedYet", Decision = "Standing", DecidedAtUtc = now
            });
            await context.SaveChangesAsync();
        }

        var result = await harness.CreateAudit.ExecuteAsync(await harness.RequestAsync("copy-mileage"), default);

        await using var after = await harness.ContextAsync();
        var copied = await after.WorkMileageCandidates.SingleAsync(item => item.WorkId == result.AuditWorkId);
        Assert.NotEqual(candidateId, copied.Id);
        Assert.Equal(42_000, copied.Value);
        Assert.Equal("Miles", copied.Unit);
        var decision = await after.WorkMileageDecisions.SingleAsync(item => item.CandidateId == copied.Id);
        Assert.Equal("NotCheckedYet", decision.CheckOutcome);
        Assert.Equal("Standing", decision.Decision);
        Assert.True(await after.WorkMileageCandidates.AnyAsync(item => item.Id == candidateId));
    }

    [Fact]
    public async Task AuditReconsidersAReadingReceivedAfterTheInspectionWasSent()
    {
        await using var harness = await Harness.CreateAsync();
        var now = DateTimeOffset.Parse("2026-11-01T10:00:00+00:00", System.Globalization.CultureInfo.InvariantCulture);
        await using (var context = await harness.ContextAsync())
        {
            var fields = await context.CaseDataFields.Where(item => item.WorkId == harness.CaseId
                && (item.FieldName == CaseDataFieldNames.VehicleMileage || item.FieldName == CaseDataFieldNames.VehicleMileageUnit)).ToListAsync();
            context.CaseDataFields.RemoveRange(fields);
            var candidate = new WorkMileageCandidateEntity
            {
                Id = Guid.NewGuid(), WorkId = harness.CaseId, SourceKind = "Document", Rank = 2,
                SourceIdentity = "late-report", DataSourceKind = CaseDataCodes.IntakeEvidence, DataSourceLabel = "report",
                Occurrence = "reader", Value = 42000, Unit = "Miles", ObservedAtUtc = now, Qualifier = "Reading",
                PolicyKey = "reader", PolicyVersion = 1
            };
            context.WorkMileageCandidates.Add(candidate);
            context.WorkMileageDecisions.Add(new()
            {
                Id = Guid.NewGuid(), CandidateId = candidate.Id, Sequence = 1, CheckOutcome = "NotCheckedYet",
                Decision = "RecordedAfterReportSent", DecidedAtUtc = now
            });
            await context.SaveChangesAsync();
        }
        var result = await harness.CreateAudit.ExecuteAsync(await harness.RequestAsync("reconsider-after-sent"), default);
        await using var after = await harness.ContextAsync();
        var fieldsAfter = await after.CaseDataFields.Where(item => item.WorkId == result.AuditWorkId).ToListAsync();
        Assert.Equal("42000", CaseDataFieldValues.Accepted(fieldsAfter, CaseDataFieldNames.VehicleMileage));
        var copied = await after.WorkMileageCandidates.SingleAsync(item => item.WorkId == result.AuditWorkId && item.SourceIdentity == "late-report");
        var history = await after.WorkMileageDecisions.Where(item => item.CandidateId == copied.Id).ToListAsync();
        Assert.DoesNotContain(history, item => item.Decision == "RecordedAfterReportSent");
        Assert.Equal("Standing", history.OrderByDescending(item => item.Sequence).First().Decision);
    }

    /// <summary>
    /// A Total loss Inspection: the Audit
    /// keeps every guide card with its values but has no valuation Selected,
    /// no Retail, Trade or Engineer's Value and no Salvage value; the Salvage
    /// category and the Current repair spec carry over, and the Inspection is
    /// untouched.
    /// </summary>
    [Fact]
    public async Task ATotalLossInspectionGivesTheAuditItsGuideCardsWithNoValuationSelectedAndNoSalvageValue()
    {
        await using var harness = await Harness.CreateAsync();
        await harness.AddAssessmentFieldsAsync(
            (AssessmentVocabulary.Outcome, "total_loss"),
            (AssessmentVocabulary.ValueRetail, "12500.00"),
            (AssessmentVocabulary.ValueTrade, "11000.00"),
            (AssessmentVocabulary.ValueEngineer, "12000.00"),
            (AssessmentVocabulary.SalvageCategory, "S"),
            (AssessmentVocabulary.SalvageValue, "2400.00"));

        var result = await harness.CreateAudit.ExecuteAsync(
            await harness.RequestAsync("create-audit-total-loss"), default);

        await using var context = await harness.ContextAsync();
        var auditFields = await context.CaseAssessmentFields.AsNoTracking()
            .Where(item => item.WorkId == result.AuditWorkId)
            .ToDictionaryAsync(item => item.FieldPath, item => item.Value);
        Assert.Equal("total_loss", auditFields[AssessmentVocabulary.Outcome]);
        Assert.Equal("S", auditFields[AssessmentVocabulary.SalvageCategory]);
        Assert.Equal("150.00", auditFields["assessment.fee"]);
        Assert.DoesNotContain(AssessmentVocabulary.ValueRetail, auditFields.Keys);
        Assert.DoesNotContain(AssessmentVocabulary.ValueTrade, auditFields.Keys);
        Assert.DoesNotContain(AssessmentVocabulary.ValueEngineer, auditFields.Keys);
        Assert.DoesNotContain(AssessmentVocabulary.SalvageValue, auditFields.Keys);

        var guide = await context.CaseValuations.AsNoTracking().SingleAsync(item => item.WorkId == result.AuditWorkId);
        Assert.Equal(12500m, guide.RetailValue);
        Assert.Equal(11000m, guide.TradeValue);
        Assert.False(await context.Set<AppliedValuationSnapshotEntity>()
            .AnyAsync(item => item.WorkId == result.AuditWorkId));
        var current = await context.CaseRepairSpecifications.AsNoTracking()
            .SingleAsync(item => item.WorkId == result.AuditWorkId && item.IsCurrent);
        Assert.Equal(2, current.Version);

        Assert.Equal(7, await context.CaseAssessmentFields.CountAsync(item => item.WorkId == harness.CaseId));
        Assert.True(await context.Set<AppliedValuationSnapshotEntity>()
            .AnyAsync(item => item.WorkId == harness.CaseId));
    }

    [Fact]
    public async Task ATotalLossInspectionLeavesOutAutoFilledPavCommentaryOnAuditWork()
    {
        await using var harness = await Harness.CreateAsync();
        await harness.AddAssessmentFieldsAsync((AssessmentVocabulary.Outcome, "total_loss"));
        await using (var context = await harness.ContextAsync())
        {
            var now = DateTimeOffset.UtcNow;
            context.CaseAssessmentFields.AddRange(
                new CaseAssessmentFieldEntity
                {
                    WorkId = harness.CaseId,
                    FieldPath = AssessmentVocabulary.ReportValuationCommentary,
                    Value = "true",
                    RecordedByKind = nameof(ActorKind.Automation),
                    RecordedBy = ValuationCommentaryFillPolicy.RecorderId,
                    RecordedAtUtc = now
                },
                new CaseAssessmentFieldEntity
                {
                    WorkId = harness.CaseId,
                    FieldPath = AssessmentVocabulary.ReportValuationCommentaryText,
                    Value = "Value based on Brego",
                    RecordedByKind = nameof(ActorKind.Automation),
                    RecordedBy = ValuationCommentaryFillPolicy.RecorderId,
                    RecordedAtUtc = now
                });
            await context.SaveChangesAsync();
        }

        var result = await harness.CreateAudit.ExecuteAsync(
            await harness.RequestAsync("create-audit-total-loss-pav-fill"), default);

        await using var verify = await harness.ContextAsync();
        var auditFields = await verify.CaseAssessmentFields.AsNoTracking()
            .Where(item => item.WorkId == result.AuditWorkId)
            .Select(item => item.FieldPath)
            .ToArrayAsync();
        Assert.DoesNotContain(AssessmentVocabulary.ReportValuationCommentary, auditFields);
        Assert.DoesNotContain(AssessmentVocabulary.ReportValuationCommentaryText, auditFields);
    }

    /// <summary>
    /// A Repairable, Cash in lieu or Contract repair Inspection: the Audit gets every repair spec and none is
    /// Current, as an AI draft arrives; the valuation and the Inspection's
    /// Current spec are unchanged.
    /// </summary>
    [Theory]
    [InlineData("repairable")]
    [InlineData("cash_in_lieu")]
    [InlineData("contract_repair")]
    public async Task ARepairableInspectionGivesTheAuditEveryRepairSpecWithNoneCurrent(string outcome)
    {
        await using var harness = await Harness.CreateAsync();
        await harness.AddAssessmentFieldsAsync(
            (AssessmentVocabulary.Outcome, outcome),
            (AssessmentVocabulary.ValueRetail, "12500.00"),
            (AssessmentVocabulary.ValueEngineer, "12000.00"));

        var result = await harness.CreateAudit.ExecuteAsync(
            await harness.RequestAsync($"create-audit-{outcome}"), default);

        await using var context = await harness.ContextAsync();
        var auditSpecifications = await context.CaseRepairSpecifications.AsNoTracking()
            .Where(item => item.WorkId == result.AuditWorkId)
            .ToListAsync();
        Assert.Equal(CopiedSpecificationVersions, auditSpecifications.Select(item => item.Version).Order());
        Assert.DoesNotContain(auditSpecifications, item => item.IsCurrent);
        var inspectionCurrent = await context.CaseRepairSpecifications.AsNoTracking()
            .SingleAsync(item => item.WorkId == harness.CaseId && item.IsCurrent);
        Assert.Equal(2, inspectionCurrent.Version);

        var auditFields = await context.CaseAssessmentFields.AsNoTracking()
            .Where(item => item.WorkId == result.AuditWorkId)
            .ToDictionaryAsync(item => item.FieldPath, item => item.Value);
        Assert.Equal("12500.00", auditFields[AssessmentVocabulary.ValueRetail]);
        Assert.Equal("12000.00", auditFields[AssessmentVocabulary.ValueEngineer]);
        Assert.True(await context.Set<AppliedValuationSnapshotEntity>()
            .AnyAsync(item => item.WorkId == result.AuditWorkId));
    }

    [Theory]
    [InlineData("before")]
    [InlineData("between")]
    [InlineData("after")]
    public async Task UndoAndRecreateKeepOneFolderAndReplayEachActAgainstItsOwnWork(string confirm)
    {
        await using var harness = await Harness.CreateAsync();
        var createA = await harness.RequestAsync("create-a");
        var a = await harness.CreateAudit.ExecuteAsync(createA, default);
        var custody = await harness.AuditCustodyWorkIdAsync();
        var processor = harness.CustodyProcessor(new AuditFolderCustody());
        await using var read = await harness.ContextAsync();
        var owner = await read.ExternalWorkItems.AsNoTracking().Where(item => item.Id == custody)
            .Select(item => item.AuditFolderCreationToken).SingleAsync();
        Assert.NotNull(owner);
        if (confirm == "before")
        {
            await processor.ExecuteAsync(custody, default);
        }

        var undo = harness.Services.GetRequiredService<UndoAudit>();
        var undoA = await harness.UndoRequestAsync(a.AuditWorkId, "undo-a");
        var undone = await undo.ExecuteAsync(undoA, default);
        Assert.False(undone.IsReplay);
        Assert.Equal(CaseLifecycleState.ReportSent, undone.State);
        Assert.Equal(a with { IsReplay = true }, await harness.CreateAudit.ExecuteAsync(createA, default));
        Assert.Equal(undone with { IsReplay = true }, await undo.ExecuteAsync(undoA, default));
        Assert.Equal(harness.CaseId, await CaseWorkScope.CurrentIdAsync(read, harness.CaseId, default));
        Assert.False((await CaseWorkScope.LoadSetAsync(read, harness.CaseId, default)).HasAudit);
        var restored = await read.CaseWorkflows.AsNoTracking().Include(item => item.Case)
            .SingleAsync(item => item.CaseId == harness.CaseId);
        Assert.Null(restored.Case.AuditReference);
        Assert.Equal(harness.ApprovalId, restored.ReportApprovalId);
        Assert.Equal(harness.EvidenceId, restored.ReportSentEvidenceId);
        Assert.Equal($"Audit {AuditReference} undone by {harness.EngineerUserName}", await read.CaseHistory
            .Where(row => row.CaseId == harness.CaseId && row.EventType == "audit_undone")
            .Select(row => row.Reason).SingleAsync());
        Assert.Equal(undoA.Reason, await read.ActionHistory.Where(row => row.CorrelationId == undoA.OperationKey)
            .Select(row => row.Reason).SingleAsync());
        if (confirm == "between")
        {
            await processor.ExecuteAsync(custody, default);
        }

        var createB = await harness.RequestAsync("create-b");
        var b = await harness.CreateAudit.ExecuteAsync(createB, default);
        Assert.NotEqual(a.AuditWorkId, b.AuditWorkId);
        Assert.Equal(a.AuditReference, b.AuditReference);
        Assert.Equal(custody, await harness.AuditCustodyWorkIdAsync());
        Assert.Single(harness.Publisher.Published);
        if (confirm == "after")
        {
            await processor.ExecuteAsync(custody, default);
        }

        Assert.Equal(a with { IsReplay = true }, await harness.CreateAudit.ExecuteAsync(createA, default));
        Assert.Equal(b with { IsReplay = true }, await harness.CreateAudit.ExecuteAsync(createB, default));
        Assert.Equal(undone with { IsReplay = true }, await undo.ExecuteAsync(undoA, default));
        await Assert.ThrowsAsync<CaseOperationConflictException>(
            () => undo.ExecuteAsync(undoA with { Reason = "Other reason" }, default));
        await Assert.ThrowsAsync<CaseOperationConflictException>(
            () => undo.ExecuteAsync(undoA with { AuditWorkId = b.AuditWorkId }, default));
        var stale = await harness.UndoRequestAsync(a.AuditWorkId, "undo-a-too-late");
        await Assert.ThrowsAsync<UndoAuditConflictException>(() => undo.ExecuteAsync(stale, default));

        Assert.NotNull(await read.CaseWorks.Where(row => row.Id == a.AuditWorkId)
            .Select(row => row.UndoneAtUtc).SingleAsync());
        Assert.Equal(b.AuditWorkId, await CaseWorkScope.CurrentIdAsync(read, harness.CaseId, default));
        Assert.Equal(b.AuditWorkId, (await CaseWorkScope.LoadSetAsync(read, harness.CaseId, default)).Current.Id);
        Assert.Equal(b.AuditWorkId, await CaseWorkScope.SelectedIds(
            read, harness.CaseId, CaseWorkSelector.Current).SingleAsync());
        Assert.Equal(owner, await read.ExternalWorkItems.Where(item => item.Id == custody)
            .Select(item => item.AuditFolderCreationToken).SingleAsync());
        Assert.Equal($"case-{Reference}/{AuditReference}", await read.Cases.Where(item => item.Id == harness.CaseId)
            .Select(item => item.AuditCustodyRemoteId).SingleAsync());
        Assert.Equal(1, await read.CaseHistory.CountAsync(
            row => row.CaseId == harness.CaseId && row.EventType == "audit_custody_confirmed"));
    }

    /// <summary>
    /// The chase the Case had before Create audit comes back whole, whatever
    /// a close and reopen of the Audit wrote over it, and only a Not ready Case
    /// has one. An Audit from before the history kept it is chased afresh.
    /// </summary>
    [Theory]
    [InlineData(nameof(CaseLifecycleState.NotReady), true, true)]
    [InlineData(nameof(CaseLifecycleState.NotReady), false, false)]
    [InlineData(nameof(CaseLifecycleState.NotReady), false, true)]
    [InlineData(nameof(CaseLifecycleState.ReportPreparation), true, true)]
    public async Task UndoRestoresTheChaseTheCaseHadBeforeTheAudit(string before, bool recorded, bool reopened)
    {
        await using var harness = await Harness.CreateAsync();
        var notReady = before == nameof(CaseLifecycleState.NotReady);
        var chaseAt = DateTimeOffset.UtcNow.AddDays(2);
        await harness.ResetToReportPreparationAsync(DateTimeOffset.UtcNow.AddHours(-3));
        await using (var setup = await harness.ContextAsync())
        {
            var workflow = await setup.CaseWorkflows.Include(item => item.DueWork)
                .SingleAsync(item => item.CaseId == harness.CaseId);
            workflow.State = before;
            if (workflow.DueWork is null)
            {
                setup.CaseDueWork.Add(new()
                {
                    CaseId = harness.CaseId, Workflow = workflow, MissingMaterialReason = "Images are missing",
                    State = nameof(CaseDueWorkState.Stopped)
                });
            }
            else
            {
                workflow.DueWork.MissingMaterialReason = "Images are missing";
            }
            await setup.SaveChangesAsync();
            var due = await setup.CaseDueWork.SingleAsync(item => item.CaseId == harness.CaseId);
            due.State = notReady ? nameof(CaseDueWorkState.Scheduled) : nameof(CaseDueWorkState.Stopped);
            due.NextChaseAtUtc = notReady ? chaseAt : null;
            await setup.SaveChangesAsync();
        }
        var created = await harness.CreateAudit.ExecuteAsync(await harness.RequestAsync("chase-create"), default);
        if (reopened)
        {
            var (closing, closeToken) = await harness.ClaimAsync("chase-close");
            await harness.Workflows.CloseAsync(new(harness.CaseId, closing, harness.Actor, "chase-close",
                "Closed for now.", closeToken, CaseClosureOutcome.PrincipalCancelled), default);
            var (reopening, reopenToken) = await harness.ClaimAsync("chase-reopen");
            await harness.Workflows.ReopenAsync(new(harness.CaseId, reopening, harness.Actor, "chase-reopen",
                "The garage is asked again.", reopenToken, CaseReopenDestination.NotReady), default);
            await using var late = await harness.ContextAsync();
            (await late.CaseDueWork.SingleAsync(item => item.CaseId == harness.CaseId)).NextChaseAtUtc =
                DateTimeOffset.UtcNow.AddDays(-1);
            await late.SaveChangesAsync();
        }
        if (!recorded)
        {
            // The history Create audit wrote before the chase was kept in it.
            await harness.ExecuteSqlAsync(
                "UPDATE ActionHistory SET BeforeJson = N'{\"State\":\"NotReady\"}' "
                + $"WHERE AggregateId = '{harness.CaseId:D}' AND CorrelationId = N'chase-create'");
        }

        var undone = await harness.Services.GetRequiredService<UndoAudit>().ExecuteAsync(
            await harness.UndoRequestAsync(created.AuditWorkId, "chase-undo"), default);

        Assert.Equal(before, undone.State.ToString());
        await using var read = await harness.ContextAsync();
        var chase = await read.CaseDueWork.AsNoTracking().SingleAsync(item => item.CaseId == harness.CaseId);
        if (!notReady)
        {
            Assert.Equal(nameof(CaseDueWorkState.Stopped), chase.State);
            Assert.Null(chase.NextChaseAtUtc);
            return;
        }
        Assert.Equal(
            (nameof(CaseDueWorkState.Scheduled), "Images are missing"),
            (chase.State, chase.MissingMaterialReason));
        Assert.True(chase.NextChaseAtUtc > DateTimeOffset.UtcNow);
        if (recorded)
        {
            Assert.Equal(chaseAt, chase.NextChaseAtUtc);
        }
    }

    [Fact]
    public async Task UndoRestoresThePrimaryEvidenceLinkedAfterCreation()
    {
        await using var harness = await Harness.CreateAsync();
        await harness.ResetToReportPreparationAsync(DateTimeOffset.UtcNow.AddHours(-3));
        var created = await harness.CreateAudit.ExecuteAsync(await harness.RequestAsync("create-before-send"), default);
        var now = DateTimeOffset.UtcNow;
        var evidence = await harness.Services.GetRequiredService<IRetainApprovedMailboxReportSentEvidence>()
            .ExecuteAsync(Evidence("late-primary", now.AddHours(-2), now.AddHours(-1)), default);
        await SeedReportSendAsync(harness, "late-primary", harness.CaseId);
        var link = await harness.LinkRequestAsync("late-primary", evidence.EvidenceId);
        await harness.Workflows.LinkReportEvidenceAsync(link with { Work = CaseWorkSelector.Primary }, default);

        var undo = harness.Services.GetRequiredService<UndoAudit>();
        var result = await undo.ExecuteAsync(await harness.UndoRequestAsync(created.AuditWorkId, "undo-late"), default);
        Assert.Equal(CaseLifecycleState.ReportSent, result.State);
        var workflow = await harness.Workflows.GetAsync(harness.CaseId, default);
        Assert.Equal(evidence.EvidenceId, workflow?.ReportSentEvidence?.EvidenceId);
    }

    [Fact]
    public async Task AReplayReturnsTheCommittedAuditAndASecondCreateIsRefused()
    {
        await using var harness = await Harness.CreateAsync();
        var request = await harness.RequestAsync("create-audit-once");

        var first = await harness.CreateAudit.ExecuteAsync(request, default);
        var replay = await harness.CreateAudit.ExecuteAsync(request, default);

        Assert.True(replay.IsReplay);
        Assert.Equal(first.AuditWorkId, replay.AuditWorkId);
        Assert.Equal(first.AuditReference, replay.AuditReference);
        Assert.Single(harness.Publisher.Published);

        var second = await harness.RequestAsync("create-audit-twice");
        var refused = await Assert.ThrowsAsync<AuditCreationException>(
            () => harness.CreateAudit.ExecuteAsync(second, default));
        Assert.Equal(AuditRefusal.AuditAlreadyExists, refused.Refusal);

        await using var context = await harness.ContextAsync();
        Assert.Equal(2, await context.CaseWorks.CountAsync(item => item.CaseId == harness.CaseId));
        Assert.Equal(1, await context.ExternalWorkItems.CountAsync(item => item.CaseId == harness.CaseId
            && item.Kind == ExternalWorkKinds.CreateAuditReferenceCustody));
    }

    [Theory]
    [InlineData(CaseLifecycleState.Held, AuditRefusal.Held)]
    [InlineData(CaseLifecycleState.PrincipalCancelled, AuditRefusal.Closed)]
    [InlineData(CaseLifecycleState.CollisionEngineersRejected, AuditRefusal.Closed)]
    public async Task CreateAuditIsRefusedOnAHeldOrClosedCaseAndLeavesTheCaseUntouched(
        CaseLifecycleState state,
        AuditRefusal refusal)
    {
        await using var harness = await Harness.CreateAsync();
        await harness.ExecuteSqlAsync(
            $"UPDATE CaseWorkflows SET State = '{state}' WHERE CaseId = '{harness.CaseId:D}'");
        var request = await harness.RequestAsync($"create-audit-{state}");

        var refused = await Assert.ThrowsAsync<AuditCreationException>(
            () => harness.CreateAudit.ExecuteAsync(request, default));

        Assert.Equal(refusal, refused.Refusal);
        await harness.AssertNoAuditAsync();
    }

    /// <summary>
    /// Create audit no longer waits for the Inspection report (operator,
    /// 1 October 2026): before it is approved or sent, the Audit is created
    /// all the same and the primary work records no approval and no Sent
    /// evidence, never a borrowed one.
    /// </summary>
    [Theory]
    [InlineData(CaseLifecycleState.NotReady)]
    [InlineData(CaseLifecycleState.Review)]
    [InlineData(CaseLifecycleState.ReportPreparation)]
    public async Task CreateAuditBeforeTheInspectionReportLeavesThePrimaryWorkWithoutReportEvidence(
        CaseLifecycleState state)
    {
        await using var harness = await Harness.CreateAsync();
        await harness.ExecuteSqlAsync(
            $"UPDATE CaseWorkflows SET State = '{state}', ReportApprovalId = NULL, ReportSentEvidenceId = NULL "
            + $"WHERE CaseId = '{harness.CaseId:D}'");
        await using (var beforeContext = await harness.ContextAsync())
        {
            var before = await beforeContext.CaseWorkflows.SingleAsync(item => item.CaseId == harness.CaseId);
            before.StateEnteredAtUtc = DateTimeOffset.Parse("2026-01-01T00:00:00+00:00", System.Globalization.CultureInfo.InvariantCulture);
            await beforeContext.SaveChangesAsync();
        }
        var request = await harness.RequestAsync($"create-audit-unsent-{state}");

        var result = await harness.CreateAudit.ExecuteAsync(request, default);

        Assert.False(result.IsReplay);
        Assert.Equal(AuditReference, result.AuditReference);
        await using var context = await harness.ContextAsync();
        var works = await context.CaseWorks.AsNoTracking()
            .Where(item => item.CaseId == harness.CaseId)
            .ToListAsync();
        var primary = Assert.Single(works, item => item.Kind == CaseWorkKinds.Primary);
        var audit = Assert.Single(works, item => item.Kind == CaseWorkKinds.Audit);
        Assert.Null(primary.ReportApprovalId);
        Assert.Null(primary.ReportSentEvidenceId);
        Assert.Null(audit.ReportApprovalId);
        Assert.Null(audit.ReportSentEvidenceId);
        var workflow = await context.CaseWorkflows.AsNoTracking().SingleAsync(item => item.CaseId == harness.CaseId);
        Assert.Equal(nameof(CaseLifecycleState.ReportPreparation), workflow.State);
        Assert.Equal(harness.EngineerId, workflow.AssignedEngineerId);
        Assert.Null(workflow.ReportApprovalId);
        Assert.Null(workflow.ReportSentEvidenceId);
        var caseEntity = await context.Cases.AsNoTracking().SingleAsync(item => item.Id == harness.CaseId);
        Assert.Equal(AuditReference, caseEntity.AuditReference);
        var history = await context.CaseWorkflowEvents.AsNoTracking()
            .SingleAsync(item => item.CaseId == harness.CaseId && item.OperationKey == request.OperationKey);
        Assert.Equal("audit_created", history.EventType);
        Assert.Equal(state == CaseLifecycleState.ReportPreparation
            ? DateTimeOffset.Parse("2026-01-01T00:00:00+00:00", System.Globalization.CultureInfo.InvariantCulture)
            : history.OccurredAtUtc, workflow.StateEnteredAtUtc);
    }

    [Fact]
    public async Task APostReportCaseWithoutSentEvidenceStillCreatesItsAudit()
    {
        await using var harness = await Harness.CreateAsync();
        await harness.ExecuteSqlAsync(
            $"UPDATE CaseWorkflows SET ReportSentEvidenceId = NULL WHERE CaseId = '{harness.CaseId:D}'");
        var request = await harness.RequestAsync("create-audit-unsent");

        var result = await harness.CreateAudit.ExecuteAsync(request, default);

        Assert.Equal(AuditReference, result.AuditReference);
        await using var context = await harness.ContextAsync();
        var primary = await context.CaseWorks.AsNoTracking()
            .SingleAsync(item => item.CaseId == harness.CaseId && item.Kind == CaseWorkKinds.Primary);
        Assert.Equal(harness.ApprovalId, primary.ReportApprovalId);
        Assert.Null(primary.ReportSentEvidenceId);
    }

    /// <summary>The store applies the Create audit rule to the Case it reads under its lock.</summary>
    [Fact]
    public async Task TheStoreRefusesAHeldCaseByItself()
    {
        await using var harness = await Harness.CreateAsync();
        var request = await harness.RequestAsync("create-audit-held-store");
        await harness.ExecuteSqlAsync(
            $"UPDATE CaseWorkflows SET State = 'Held' WHERE CaseId = '{harness.CaseId:D}'");
        var store = harness.Services.GetRequiredService<ICreateAuditStore>();

        var refused = await Assert.ThrowsAsync<AuditCreationException>(() => store.CreateAsync(request, default));

        Assert.Equal(AuditRefusal.Held, refused.Refusal);
        await harness.AssertNoAuditAsync();
    }

    /// <summary>
    /// The Claim Source's Audit reports setting is asked inside the store after
    /// every other refusal, for staff and the Automation alike: Never refuses on
    /// any outcome, "Do not produce an audit on Total loss" only on a total
    /// loss, and Allow never; a refusal names the Claim Source and its rule and
    /// leaves the Case untouched.
    /// </summary>
    [Theory]
    [InlineData("never-open", ClaimSourceAuditReportsPolicy.NeverCode, null, true)]
    [InlineData("never-repairable", ClaimSourceAuditReportsPolicy.NeverCode, "repairable", true)]
    [InlineData("tl-total-loss", ClaimSourceAuditReportsPolicy.NotOnTotalLossCode, "total_loss", true)]
    [InlineData("tl-repairable", ClaimSourceAuditReportsPolicy.NotOnTotalLossCode, "repairable", false)]
    [InlineData("tl-open", ClaimSourceAuditReportsPolicy.NotOnTotalLossCode, null, false)]
    [InlineData("allow-total-loss", ClaimSourceAuditReportsPolicy.AllowCode, "total_loss", false)]
    public async Task AClaimSourceRuleWithholdsTheAuditInTheStore(
        string name, string setting, string? outcome, bool refused)
    {
        Assert.NotEmpty(name);
        await using var harness = await Harness.CreateAsync();
        await harness.NameClaimSourceAsync("Alder Direct", setting);
        if (outcome is not null)
        {
            await harness.AddAssessmentFieldsAsync((AssessmentVocabulary.Outcome, outcome));
        }

        var request = await harness.RequestAsync("create-audit-claim-source-" + name);
        if (!refused)
        {
            Assert.False((await harness.CreateAudit.ExecuteAsync(request, default)).IsReplay);
            return;
        }

        var refusal = await Assert.ThrowsAsync<AuditCreationException>(
            () => harness.CreateAudit.ExecuteAsync(request, default));
        Assert.Equal(AuditRefusal.ClaimSourceLimit, refusal.Refusal);
        Assert.Equal(
            setting == ClaimSourceAuditReportsPolicy.NeverCode
                ? "Audit not produced — Alder Direct rule (no audit on any Case)."
                : "Audit not produced — Alder Direct rule (no audit on Total loss).",
            refusal.Message);
        await harness.AssertNoAuditAsync();
    }

    [Fact]
    public async Task AThirdPartyInsurerOfHastingsWithholdsCreateAuditWithoutAClaimSourceAndAheadOfAnAllowingClaimSource()
    {
        await using var withoutClaimSource = await Harness.CreateAsync();
        await withoutClaimSource.AddThirdPartyInsurerAsync(ThirdPartyInsurers.Hastings);
        var noSourceLimit = await ReadLimitAsync(withoutClaimSource);
        Assert.Equal(
            new CaseAuditLimit(ThirdPartyInsurers.Hastings, ClaimSourceAuditReports.Never, TotalLoss: false),
            noSourceLimit);

        var noSourceRequest = await withoutClaimSource.RequestAsync("hastings-without-claim-source");
        var noSourceRefusal = await Assert.ThrowsAsync<AuditCreationException>(
            () => withoutClaimSource.CreateAudit.ExecuteAsync(noSourceRequest, default));
        Assert.Equal(AuditRefusal.ClaimSourceLimit, noSourceRefusal.Refusal);
        Assert.Equal(
            "Audit not produced — Hastings rule (no audit on any Case).",
            noSourceRefusal.Message);
        await withoutClaimSource.AssertNoAuditAsync();

        await using var withClaimSource = await Harness.CreateAsync();
        await withClaimSource.NameClaimSourceAsync("Bracken Brokers", ClaimSourceAuditReportsPolicy.NotOnTotalLossCode);
        await withClaimSource.AddAssessmentFieldsAsync((AssessmentVocabulary.Outcome, "repairable"));
        await withClaimSource.AddThirdPartyInsurerAsync(ThirdPartyInsurers.Hastings);
        var claimSourceLimit = await ReadLimitAsync(withClaimSource);
        Assert.Equal(noSourceLimit, claimSourceLimit);

        var claimSourceRequest = await withClaimSource.RequestAsync("hastings-ahead-of-allowing-claim-source");
        var claimSourceRefusal = await Assert.ThrowsAsync<AuditCreationException>(
            () => withClaimSource.CreateAudit.ExecuteAsync(claimSourceRequest, default));
        Assert.Equal(AuditRefusal.ClaimSourceLimit, claimSourceRefusal.Refusal);
        Assert.Equal(
            "Audit not produced — Hastings rule (no audit on any Case).",
            claimSourceRefusal.Message);
        await withClaimSource.AssertNoAuditAsync();
    }

    [Fact]
    public async Task AConfirmedClearedClaimSourceDoesNotFallBackToItsIntakeFact()
    {
        await using var harness = await Harness.CreateAsync();
        await harness.AddClaimSourceFactAsync("Alder Direct", ClaimSourceAuditReportsPolicy.NeverCode);
        await harness.AddClearedClaimSourceAsync();

        Assert.Null(await ReadLimitAsync(harness));
    }

    /// <summary>
    /// The page's rule is read live from the Claim Source the Case names:
    /// none while it allows Audit reports, and the Inspection's outcome only
    /// where the setting turns on it. A Case's own state is refused first.
    /// </summary>
    [Fact]
    public async Task TheCaseReadsItsClaimSourceRuleLive()
    {
        await using var harness = await Harness.CreateAsync();
        Assert.Null(await ReadLimitAsync(harness));

        await harness.NameClaimSourceAsync("Bracken Brokers", ClaimSourceAuditReportsPolicy.NotOnTotalLossCode);
        var repairable = await ReadLimitAsync(harness);
        Assert.Equal(
            new CaseAuditLimit("Bracken Brokers", ClaimSourceAuditReports.NotOnTotalLoss, TotalLoss: false), repairable);
        Assert.False(repairable!.Withholds);

        await harness.AddAssessmentFieldsAsync((AssessmentVocabulary.Outcome, "total_loss"));
        Assert.True((await ReadLimitAsync(harness))!.Withholds);

        var request = await harness.RequestAsync("create-audit-held-claim-source");
        await harness.ExecuteSqlAsync(
            $"UPDATE CaseWorkflows SET State = 'Held' WHERE CaseId = '{harness.CaseId:D}'");
        var held = await Assert.ThrowsAsync<AuditCreationException>(
            () => harness.CreateAudit.ExecuteAsync(request, default));
        Assert.Equal(AuditRefusal.Held, held.Refusal);
    }

    private static async Task<CaseAuditLimit?> ReadLimitAsync(Harness harness)
    {
        await using var context = await harness.ContextAsync();
        return await EfCaseAuditLimit.ReadAsync(context, harness.CaseId, default);
    }

    /// <summary>
    /// The migration sets Right Choice to "no audit on Total loss" and Hastings
    /// Insurance to "no audit at all" where each is a Claim Source still on
    /// Allow, leaves a changed setting, another type and an absent Claim Source
    /// alone, and a second run changes nothing.
    /// </summary>
    /// <summary>
    /// Valuations and calculations made before the Inspection's registration
    /// changed are the previous vehicle's: the Audit does not take them.
    /// </summary>
    [Fact]
    public async Task CreateAuditLeavesThePreviousVehiclesValuationsOnTheInspection()
    {
        await using var harness = await Harness.CreateAsync();
        await using (var context = await harness.ContextAsync())
        {
            VehicleRegistrationChanges.Record(
                context,
                harness.CaseId,
                harness.CaseId,
                ActionActor.Staff(harness.EngineerId, [StaffRole.Engineer]),
                "plate-change",
                "AB12CDE",
                "BB22BBB",
                new DateTimeOffset(2100, 1, 1, 0, 0, 0, TimeSpan.Zero));
            await context.SaveChangesAsync();
        }

        var result = await harness.CreateAudit.ExecuteAsync(
            await harness.RequestAsync("create-audit-after-plate-change"), default);

        await using var after = await harness.ContextAsync();
        Assert.False(await after.CaseValuations.AnyAsync(item => item.WorkId == result.AuditWorkId));
        Assert.False(await after.Set<AppliedValuationSnapshotEntity>()
            .AnyAsync(item => item.WorkId == result.AuditWorkId));
        Assert.True(await after.CaseValuations.AnyAsync(item => item.WorkId == harness.CaseId));
        Assert.True(await after.Set<AppliedValuationSnapshotEntity>()
            .AnyAsync(item => item.WorkId == harness.CaseId));
    }

    /// <summary>Each work has its own vehicle: a correction on the Audit leaves the Inspection's alone.</summary>
    [Fact]
    public async Task ARegistrationChangeOnTheAuditLeavesTheInspectionsValuations()
    {
        await using var harness = await Harness.CreateAsync();
        var result = await harness.CreateAudit.ExecuteAsync(
            await harness.RequestAsync("create-audit-then-plate-change"), default);
        await using (var context = await harness.ContextAsync())
        {
            VehicleRegistrationChanges.Record(
                context,
                harness.CaseId,
                result.AuditWorkId,
                ActionActor.Staff(harness.EngineerId, [StaffRole.Engineer]),
                "audit-plate-change",
                "AB12CDE",
                "BB22BBB",
                new DateTimeOffset(2100, 1, 1, 0, 0, 0, TimeSpan.Zero));
            await context.SaveChangesAsync();
        }

        await using var after = await harness.ContextAsync();
        var current = await VehicleRegistrationChanges.CurrentValuations(after, after.CaseValuations).ToListAsync();
        Assert.DoesNotContain(current, item => item.WorkId == result.AuditWorkId);
        Assert.Contains(current, item => item.WorkId == harness.CaseId);
    }

    /// <summary>
    /// A registration corrected on the Audit is looked up as any corrected
    /// registration is: the sweep reads the Case's current work, and the answer
    /// fills it.
    /// </summary>
    [Fact]
    public async Task ARegistrationCorrectedOnTheAuditIsLookedUpAndItsDetailsReturn()
    {
        await using var harness = await Harness.CreateAsync();
        var created = await harness.CreateAudit.ExecuteAsync(
            await harness.RequestAsync("create-audit-then-lookup"), default);
        var sweep = new ReconcileAutomaticVehicleLookups(
            harness.Services.GetRequiredService<IAutomaticVehicleLookupStore>(),
            VehicleLookupAvailability.DevelopmentOfflineReplay);
        Assert.Equal(1, await sweep.ExecuteAsync(50, default));
        await CorrectAuditRegistrationAsync(harness, "BB22BBB");

        Assert.Equal(1, await sweep.ExecuteAsync(50, default));

        Guid workItemId;
        await using (var context = await harness.ContextAsync())
        {
            workItemId = await context.Set<VehicleLookupRequestEntity>()
                .Where(item => item.CaseId == harness.CaseId && item.Registration == "BB22BBB")
                .Select(item => item.WorkItemId)
                .SingleAsync();
        }
        var now = harness.Services.GetRequiredService<TimeProvider>().GetUtcNow();
        var workStore = harness.Services.GetRequiredService<IVehicleLookupWorkStore>();
        var claimed = Assert.IsType<VehicleLookupWorkItem>(
            await workStore.ClaimProcessingAsync(workItemId, now, TimeSpan.FromMinutes(5), default));
        await workStore.RecordOutcomeAsync(
            workItemId,
            claimed.LeaseToken!,
            VehicleLookupProcessedOutcome.Derive(new(
                "BB22BBB",
                VehicleLookupOutcome.Current,
                "offline-replay",
                "fixture-v1",
                "audit-correction-response",
                now,
                now,
                now,
                new("RENAULT", "CAPTUR", 2018, 1_461, "DIESEL"),
                [],
                null)),
            VehicleLookupWorkState.Completed,
            null,
            now,
            default);

        await using var after = await harness.ContextAsync();
        var facts = await after.CaseDataFields
            .Where(item => item.WorkId == created.AuditWorkId && item.ValueKind == CaseDataCodes.Fact)
            .ToDictionaryAsync(item => item.FieldName, item => item.Value);
        Assert.Equal("RENAULT", facts[CaseDataFieldNames.VehicleMake]);
        Assert.Equal("CAPTUR", facts[CaseDataFieldNames.VehicleModel]);
        Assert.Equal("2018", facts[CaseDataFieldNames.VehicleYear]);
        Assert.False(await after.CaseDataFields.AnyAsync(
            item => item.WorkId == harness.CaseId && item.FieldName == CaseDataFieldNames.VehicleMake));
    }

    /// <summary>
    /// While the Audit stands the sweep reads the Audit alone: a registration
    /// left on the Inspection is not looked up, though the Audit holds none.
    /// </summary>
    [Fact]
    public async Task ARegistrationLeftOnTheInspectionIsNotLookedUpWhileTheAuditStands()
    {
        await using var harness = await Harness.CreateAsync();
        var created = await harness.CreateAudit.ExecuteAsync(
            await harness.RequestAsync("create-audit-inspection-plate"), default);
        await harness.ExecuteSqlAsync(
            $"UPDATE CaseDataFields SET Value = 'CC33CCC' WHERE WorkId = '{harness.CaseId:D}' AND FieldName = '{CaseDataFieldNames.VehicleRegistration}'");
        await harness.ExecuteSqlAsync(
            $"DELETE FROM CaseDataFields WHERE WorkId = '{created.AuditWorkId:D}' AND FieldName = '{CaseDataFieldNames.VehicleRegistration}'");

        Assert.Equal(0, await LookupSweep(harness).ExecuteAsync(50, default));

        await using var after = await harness.ContextAsync();
        Assert.False(await after.Set<VehicleLookupRequestEntity>().AnyAsync(item => item.CaseId == harness.CaseId));
    }

    /// <summary>
    /// Once the Audit is undone the sweep reads the Inspection again: its
    /// registration is looked up, and the one the undone Audit held is not.
    /// </summary>
    [Fact]
    public async Task AnUndoneAuditsRegistrationIsNotLookedUp()
    {
        await using var harness = await Harness.CreateAsync();
        var created = await harness.CreateAudit.ExecuteAsync(
            await harness.RequestAsync("create-audit-undone-plate"), default);
        await harness.ExecuteSqlAsync(
            $"UPDATE CaseDataFields SET Value = 'BB22BBB' WHERE WorkId = '{created.AuditWorkId:D}' AND FieldName = '{CaseDataFieldNames.VehicleRegistration}'");
        await harness.Services.GetRequiredService<UndoAudit>().ExecuteAsync(
            await harness.UndoRequestAsync(created.AuditWorkId, "undo-audit-undone-plate"), default);

        await LookupSweep(harness).ExecuteAsync(50, default);

        await using var after = await harness.ContextAsync();
        var requested = await after.Set<VehicleLookupRequestEntity>()
            .Where(item => item.CaseId == harness.CaseId)
            .Select(item => item.Registration)
            .ToListAsync();
        Assert.Equal("AB12CDE", Assert.Single(requested));
    }

    private static ReconcileAutomaticVehicleLookups LookupSweep(Harness harness) => new(
        harness.Services.GetRequiredService<IAutomaticVehicleLookupStore>(),
        VehicleLookupAvailability.DevelopmentOfflineReplay);

    /// <summary>A queued lookup request is checked against the Audit's registration too.</summary>
    [Fact]
    public async Task AQueuedLookupRequestReadsTheAuditsRegistration()
    {
        await using var harness = await Harness.CreateAsync();
        await harness.CreateAudit.ExecuteAsync(
            await harness.RequestAsync("create-audit-then-request-lookup"), default);
        await CorrectAuditRegistrationAsync(harness, "BB22BBB");
        var (version, token) = await harness.ClaimAsync("audit-lookup-request");

        var requested = await harness.Services.GetRequiredService<IRequestVehicleLookupStore>().RequestAsync(
            new RequestVehicleLookupCommand(
                harness.CaseId, version, "BB22BBB", harness.Actor, "audit-lookup-request", token),
            default);

        Assert.Equal("BB22BBB", requested.Registration);
        Assert.Equal(VehicleLookupWorkState.Pending, requested.State);
    }

    private static async Task CorrectAuditRegistrationAsync(Harness harness, string registration)
    {
        var (version, token) = await harness.ClaimAsync("correct-audit-registration");
        await harness.Services.GetRequiredService<ICaseWorkspaceStore>().SaveAsync(
            new SaveCaseWorkspaceRequest(
                harness.CaseId,
                version,
                harness.Actor,
                "correct-audit-registration",
                "Registration corrected",
                token)
            {
                ClearVehicleData = true,
                Vehicle = new(registration, null, null, null, null)
            },
            default);
    }

    /// <summary>
    /// Research asked for before the Inspection's registration changed is the
    /// previous vehicle's whichever work it lands on and whenever it lands; the
    /// Audit starts from the Inspection's marks as they stood, and the
    /// Inspection's later changes are its own.
    /// </summary>
    [Fact]
    public async Task ResearchAskedBeforeTheInspectionsChangeIsNotCurrentOnEitherWorkWheneverItLands()
    {
        await using var harness = await Harness.CreateAsync();
        var actor = ActionActor.Staff(harness.EngineerId, [StaffRole.Engineer]);
        var asked = new DateTimeOffset(1999, 6, 1, 0, 0, 0, TimeSpan.Zero);
        var changed = new DateTimeOffset(2000, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var landed = new DateTimeOffset(2100, 1, 1, 0, 0, 0, TimeSpan.Zero);
        await using (var context = await harness.ContextAsync())
        {
            VehicleRegistrationChanges.Record(
                context, harness.CaseId, harness.CaseId, actor, "plate-change", "AB12CDE", "BB22BBB", changed);
            await context.SaveChangesAsync();
        }
        var result = await harness.CreateAudit.ExecuteAsync(
            await harness.RequestAsync("create-audit-then-late-research"), default);

        Guid Late(PegasusDbContext context, Guid workId, DateTimeOffset requestedAt)
        {
            var card = Guid.NewGuid();
            var job = Guid.NewGuid();
            context.CaseValuations.Add(new()
            {
                Id = card,
                WorkId = workId,
                Source = nameof(ValuationSource.AiMarketResearch),
                Date = new DateOnly(2030, 5, 6),
                Time = new TimeOnly(10, 30),
                GuideMonth = new DateOnly(2030, 4, 1),
                RetailValue = 9_000m,
                RecordedBy = "research",
                RecordedAtUtc = landed
            });
            context.AiJobs.Add(new()
            {
                JobId = job,
                Kind = nameof(AiJobKind.MarketResearch),
                SubjectKind = nameof(AiJobSubjectKind.Case),
                SubjectId = harness.CaseId,
                SubjectReference = "research",
                Instruction = "research",
                State = nameof(AiJobState.Completed),
                OperationKey = $"job-{job:N}",
                RequestHash = new string('B', 64),
                CreatedByKind = nameof(ActorKind.Staff),
                CreatedBy = harness.EngineerId.ToString(),
                CreatedAtUtc = requestedAt,
                ExpiresAtUtc = requestedAt.AddDays(1),
                ResultKind = nameof(AiJobResultKind.MarketResearch),
                MarketResearchDocumentOccurrenceId = Guid.NewGuid(),
                MarketResearchDocumentVersionId = Guid.NewGuid(),
                MarketResearchValuationId = card,
                MarketResearchCompletionHash = new string('C', 64)
            });
            return card;
        }

        Guid onAudit;
        Guid onInspection;
        Guid forTheNewVehicle;
        await using (var context = await harness.ContextAsync())
        {
            onAudit = Late(context, result.AuditWorkId, asked);
            onInspection = Late(context, harness.CaseId, asked);
            forTheNewVehicle = Late(context, harness.CaseId, changed.AddDays(1));
            // The Inspection changes again after the Audit exists.
            VehicleRegistrationChanges.Record(
                context, harness.CaseId, harness.CaseId, actor, "plate-change-2", "BB22BBB", "CC33CCC", landed.AddDays(1));
            await context.SaveChangesAsync();
        }

        await using var after = await harness.ContextAsync();
        var current = (await VehicleRegistrationChanges.CurrentValuations(after, after.CaseValuations).ToListAsync())
            .Select(item => item.Id)
            .ToArray();
        Assert.DoesNotContain(onAudit, current);
        Assert.DoesNotContain(onInspection, current);
        // Asked after the first change, it was the Inspection's new vehicle's
        // until the second change took that vehicle away too.
        Assert.DoesNotContain(forTheNewVehicle, current);
        // The second change is the Inspection's own: the Audit's copies stay.
        Assert.Contains(
            current,
            id => after.CaseValuations.Any(item => item.Id == id && item.WorkId == result.AuditWorkId));
    }

    /// <summary>
    /// Research taken while the Audit held another registration stays that
    /// vehicle's once the Audit is undone, though the Inspection has no change
    /// of its own: it is not the Case's pending request, its answer never
    /// replaces the Inspection's card, and asking again makes a new request.
    /// </summary>
    [Fact]
    public async Task ResearchTakenForAnUndoneAuditsVehicleNeverBecomesTheInspections()
    {
        await using var harness = await Harness.CreateAsync(withDocumentStorage: true);
        var research = new ResearchRun(harness);
        var card = await research.AnswerAsync(await research.TakeAsync("inspection"), 9_000m);
        Assert.Equal((card, 9_000m), await research.CurrentAsync());

        var audit = await harness.CreateAudit.ExecuteAsync(
            await harness.RequestAsync("create-audit-then-research"), default);
        var before = await research.TakeAsync("before-the-change");
        await research.ChangeAsync(audit.AuditWorkId, "AB12CDE", "BB22BBB");
        var another = await research.TakeAsync("another-vehicle");
        Assert.Equal(another.JobId, await research.PendingAsync());
        await harness.Services.GetRequiredService<UndoAudit>().ExecuteAsync(
            await harness.UndoRequestAsync(audit.AuditWorkId, "undo-audit-then-research"), default);

        Assert.Null(await research.PendingAsync());
        Assert.NotEqual(card, await research.AnswerAsync(another, 12_000m));
        Assert.NotEqual(card, await research.AnswerAsync(before, 12_500m));
        Assert.Equal((card, 9_000m), await research.CurrentAsync());
        var again = await research.TakeAsync("asked-again");
        Assert.Equal(again.JobId, await research.PendingAsync());

        // Research from Pegasus Desktop is judged by the registration it names.
        Assert.NotEqual(card, await research.SubmitAsync("desktop-another", "BB22 BBB", 13_000m));
        Assert.Equal((card, 9_000m), await research.CurrentAsync());
        Assert.Equal(again.JobId, await research.PendingAsync());
        Assert.Equal(card, await research.SubmitAsync("desktop-inspection", "AB12 CDE", 9_750m));
        Assert.Equal((card, 9_750m), await research.CurrentAsync());
    }

    /// <summary>
    /// Recording a first registration marks no change, so the Undo compares
    /// the two works' registrations: the Audit's first one is not the
    /// Inspection's, whatever the Inspection is given afterwards.
    /// </summary>
    [Fact]
    public async Task ResearchForTheAuditsFirstRegistrationIsNotTheInspectionsAfterUndo()
    {
        await using var harness = await Harness.CreateAsync(withDocumentStorage: true);
        var research = new ResearchRun(harness);
        var audit = await harness.CreateAudit.ExecuteAsync(
            await harness.RequestAsync("create-audit-first-plate"), default);
        // The Inspection holds none and the Audit its first: no change is marked.
        var inspections = await research.TakeRegistrationAwayAsync(harness.CaseId);
        await research.HoldAsync(audit.AuditWorkId, "BB22BBB");
        var another = await research.TakeAsync("first-plate");
        await harness.Services.GetRequiredService<UndoAudit>().ExecuteAsync(
            await harness.UndoRequestAsync(audit.AuditWorkId, "undo-audit-first-plate"), default);
        Assert.Null(await research.PendingAsync());

        await using (var context = await harness.ContextAsync())
        {
            context.CaseDataFields.Add(inspections);
            await context.SaveChangesAsync();
        }
        var card = await research.AnswerAsync(await research.TakeAsync("inspections-first-plate"), 9_000m);

        Assert.NotEqual(card, await research.AnswerAsync(another, 12_000m));
        Assert.NotEqual(card, await research.SubmitAsync("desktop-first-plate", "BB22 BBB", 13_000m));
        Assert.Equal((card, 9_000m), await research.CurrentAsync());
    }

    /// <summary>
    /// An Audit whose registration was changed and changed back is of the
    /// Inspection's vehicle again, and so is the research taken from then on.
    /// </summary>
    [Fact]
    public async Task ResearchTakenAfterTheAuditReturnedToTheInspectionsRegistrationSurvivesUndo()
    {
        await using var harness = await Harness.CreateAsync(withDocumentStorage: true);
        var research = new ResearchRun(harness);
        var card = await research.AnswerAsync(await research.TakeAsync("inspection"), 9_000m);
        var audit = await harness.CreateAudit.ExecuteAsync(
            await harness.RequestAsync("create-audit-there-and-back"), default);
        await research.ChangeAsync(audit.AuditWorkId, "AB12CDE", "BB22BBB");
        await research.ChangeAsync(audit.AuditWorkId, "BB22BBB", "AB12CDE");
        var returned = await research.TakeAsync("returned");
        await harness.Services.GetRequiredService<UndoAudit>().ExecuteAsync(
            await harness.UndoRequestAsync(audit.AuditWorkId, "undo-audit-there-and-back"), default);

        Assert.Equal(returned.JobId, await research.PendingAsync());
        Assert.Equal(card, await research.AnswerAsync(returned, 9_500m));
        Assert.Equal((card, 9_500m), await research.CurrentAsync());
    }

    /// <summary>
    /// A request taken while an Undo is in progress is ordered with it by the
    /// Case's lock: taken first it is the Audit's vehicle's, taken after it is
    /// the Inspection's.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ATakeAndAnUndoAtTheSameTimeAgreeOnWhichCameFirst(bool takeFirst)
    {
        await using var harness = await Harness.CreateAsync(withDocumentStorage: true);
        var research = new ResearchRun(harness);
        var card = await research.AnswerAsync(await research.TakeAsync("inspection"), 9_000m);
        var audit = await harness.CreateAudit.ExecuteAsync(
            await harness.RequestAsync("create-audit-overlap"), default);
        await research.ChangeAsync(audit.AuditWorkId, "AB12CDE", "BB22BBB");
        var asked = await research.AskAsync("overlap");
        var undo = await harness.UndoRequestAsync(audit.AuditWorkId, "undo-audit-overlap");
        await using var undoScope = harness.Services.CreateAsyncScope();
        var undoAudit = undoScope.ServiceProvider.GetRequiredService<UndoAudit>();

        Task<AiJobRecord>? taking = null;
        Task<UndoAuditResult>? undoing = null;
        await using (var holder = await harness.ContextAsync())
        await using (var transaction = await holder.Database.BeginReadCommittedAsync(default))
        {
            await EfCaseWorkflowStore.AcquireWorkflowMutationLockAsync(holder, harness.CaseId, default);
            for (var started = 0; started < 2; started++)
            {
                if (takeFirst == (started == 0))
                {
                    taking = research.TakeAsync(asked, "overlap");
                }
                else
                {
                    undoing = undoAudit.ExecuteAsync(undo, default);
                }
                await WaitForBlockedAsync(harness, started + 1);
            }
            await transaction.CommitAsync();
        }
        var taken = await taking!.WaitAsync(TimeSpan.FromSeconds(30));
        await undoing!.WaitAsync(TimeSpan.FromSeconds(30));

        Assert.Equal(takeFirst ? (Guid?)null : taken.JobId, await research.PendingAsync());
        var answered = await research.AnswerAsync(taken, 12_000m);
        Assert.Equal(takeFirst, answered != card);
        Assert.Equal((card, takeFirst ? 9_000m : 12_000m), await research.CurrentAsync());

        static async Task WaitForBlockedAsync(Harness harness, int requests)
        {
            await using var context = await harness.ContextAsync();
            var deadline = DateTimeOffset.UtcNow.AddSeconds(30);
            while (await context.Database.SqlQuery<int>($"""
                SELECT COUNT(*) AS [Value] FROM sys.dm_exec_requests
                WHERE database_id = DB_ID() AND blocking_session_id <> 0
                """).SingleAsync() < requests)
            {
                Assert.True(DateTimeOffset.UtcNow < deadline, "The act did not wait for the Case's lock.");
                await Task.Delay(20);
            }
        }
    }

    /// <summary>Market research on the harness's Case, asked, taken, answered and submitted.</summary>
    private sealed class ResearchRun(Harness harness)
    {
        private static readonly ActionActor Researcher = ActionActor.Automation("pegasus-automation");
        private readonly IAiJobStore jobs = harness.Services.GetRequiredService<IAiJobStore>();

        public Task<AiJobRecord> AskAsync(string key) => jobs.CreateAsync(
            new(
                AiJobKind.MarketResearch, AiJobSubjectKind.Case, harness.CaseId, Reference,
                "Research comparable vehicles.", null, null, harness.Actor, $"{key}-create",
                AiJobPolicy.DefaultExpiry),
            default);

        public Task<AiJobRecord> TakeAsync(AiJobRecord asked, string key) => jobs.TransitionAsync(
            new(
                asked.JobId, asked.Version, AiJobState.Taken, Researcher, $"{key}-take",
                LeaseExpiresAtUtc: DateTimeOffset.UtcNow + AiJobPolicy.LeaseDuration),
            default);

        public async Task<AiJobRecord> TakeAsync(string key) => await TakeAsync(await AskAsync(key), key);

        /// <summary>Files the answer and gives the card it was written on.</summary>
        public async Task<Guid> AnswerAsync(AiJobRecord job, decimal retail)
        {
            var key = job.JobId.ToString("N");
            var completed = await harness.Services.GetRequiredService<ICompleteMarketResearchAiJob>().ExecuteAsync(
                new(
                    job.JobId, job.Version, harness.CaseId, Researcher, $"{key}-complete", $"{key}.pdf",
                    "application/pdf", Encoding.UTF8.GetBytes(key), new DateOnly(2031, 5, 6),
                    new TimeOnly(10, 30), 42000, retail, new DateOnly(2031, 5, 1)),
                default);
            return completed.Valuation.ValuationId;
        }

        public async Task<Guid> SubmitAsync(string key, string registration, decimal proposed)
        {
            var record = new MarketResearchRecord(
                MarketResearchSubmissionPolicy.SchemaVersion, null, null, registration, null, 42000,
                null, null, null, [],
                new MarketResearchRecordValue(1, null, null, null, null, null, proposed, "average", null),
                null);
            var command = new SubmitMarketResearchCommand(
                harness.CaseId, harness.Actor, key, MarketResearchReview.Accepted,
                new DateOnly(2031, 5, 1), record, [], "staff:research");
            var recordJson = MarketResearchSubmissionPolicy.RecordJson(record);
            return (await harness.Services.GetRequiredService<IMarketResearchSubmissionStore>().SubmitAsync(
                new(command, MarketResearchSubmissionPolicy.InputHash(command, recordJson), recordJson, []),
                default)).ValuationId;
        }

        public async Task<Guid?> PendingAsync() =>
            (await harness.Services.GetRequiredService<IAiJobQueries>()
                .GetPendingMarketResearchAsync(harness.CaseId, default))?.JobId;

        /// <summary>The Inspection's one current research card.</summary>
        public async Task<(Guid Id, decimal Retail)> CurrentAsync()
        {
            await using var context = await harness.ContextAsync();
            var card = Assert.Single(await VehicleRegistrationChanges
                .CurrentValuations(context, context.CaseValuations.AsNoTracking())
                .Where(item => item.WorkId == harness.CaseId
                    && item.Source == nameof(ValuationSource.AiMarketResearch))
                .ToListAsync());
            return (card.Id, card.RetailValue!.Value);
        }

        /// <summary>A Case save that changes the work's registration: the value and its mark.</summary>
        public async Task ChangeAsync(Guid workId, string previous, string current)
        {
            await HoldAsync(workId, current);
            await using var context = await harness.ContextAsync();
            VehicleRegistrationChanges.Record(
                context, harness.CaseId, workId, harness.Actor, $"change-to-{current}", previous, current,
                DateTimeOffset.UtcNow);
            await context.SaveChangesAsync();
        }

        public Task HoldAsync(Guid workId, string registration) => harness.ExecuteSqlAsync(
            $"UPDATE CaseDataFields SET Value = '{registration}' WHERE WorkId = '{workId:D}' AND FieldName = '{CaseDataFieldNames.VehicleRegistration}'");

        public async Task<CaseDataFieldEntity> TakeRegistrationAwayAsync(Guid workId)
        {
            await using var context = await harness.ContextAsync();
            var held = context.CaseDataFields.AsNoTracking().Where(field =>
                field.WorkId == workId && field.FieldName == CaseDataFieldNames.VehicleRegistration);
            var field = await held.SingleAsync();
            await held.ExecuteDeleteAsync();
            return field;
        }
    }

    [Fact]
    public async Task TheMigrationSetsTheTwoClaimSourcesOnceAndOnlyWhereTheyAreOnAllow()
    {
        await using var harness = await Harness.CreateAsync();
        // The contacts migration already seeds Hastings Insurance as a Claim
        // Source (the name and role are unique), so it is added only where a
        // database lacks it, and every row starts on Allow.
        await harness.ExecuteSqlAsync(
            """
            INSERT INTO Organizations (Role, Id, Name, Version, AuditReports) VALUES
              (N'claim_source', '00000000-0000-4000-8000-0000000a0001', N'Right Choice Insurance Brokers', 0, N'allow'),
              (N'repairer', '00000000-0000-4000-8000-0000000a0003', N'Hastings Insurance', 0, N'allow'),
              (N'claim_source', '00000000-0000-4000-8000-0000000a0004', N'Alder Direct', 0, N'allow');
            IF NOT EXISTS (SELECT 1 FROM Organizations WHERE Role = N'claim_source' AND Name = N'Hastings Insurance')
                INSERT INTO Organizations (Role, Id, Name, Version, AuditReports)
                VALUES (N'claim_source', '00000000-0000-4000-8000-0000000a0002', N'Hastings Insurance', 0, N'allow');
            UPDATE Organizations SET AuditReports = N'allow' WHERE Role = N'claim_source' AND Name = N'Hastings Insurance';
            """);

        for (var run = 1; run <= 2; run++)
        {
            await harness.ExecuteSqlAsync(Pegasus.Infrastructure.Persistence.Migrations.ClaimSourceAuditLimit.SetSql);
            var settings = await SettingsAsync(harness);
            Assert.Equal("total_loss", settings["claim_source:Right Choice Insurance Brokers"]);
            Assert.Equal("never", settings["claim_source:Hastings Insurance"]);
            Assert.Equal("allow", settings["repairer:Hastings Insurance"]);
            Assert.Equal("allow", settings["claim_source:Alder Direct"]);
        }

        // A setting an Administrator has changed since is left alone.
        await harness.ExecuteSqlAsync(
            "UPDATE Organizations SET AuditReports = N'total_loss' WHERE Role = N'claim_source' AND Name = N'Hastings Insurance'");
        await harness.ExecuteSqlAsync(Pegasus.Infrastructure.Persistence.Migrations.ClaimSourceAuditLimit.SetSql);
        Assert.Equal("total_loss", (await SettingsAsync(harness))["claim_source:Hastings Insurance"]);
    }

    /// <summary>
    /// A standalone Audit Case (Original engineer report workflow) gains its
    /// second Audit work under <c>ap.{base}</c>: primary third-party
    /// <c>original_report.*</c> fields stay on the primary work and are never
    /// copied into the second Audit, while CE's primary outcome drives the
    /// starting resets and a replay answers identically.
    /// </summary>
    [Fact]
    public async Task CreateAuditOnAStandaloneAuditUsesApReferenceExcludesOriginalReportFieldsAndReplays()
    {
        await using var harness = await Harness.CreateAsync();
        await harness.ConvertToStandaloneAuditAsync("PCH", "a.PCH31007-p");
        await harness.AddAssessmentFieldsAsync(
            (AssessmentVocabulary.OriginalReportAssessor, "Connexus Assessors"),
            (AssessmentVocabulary.OriginalReportDate, "2031-04-28"),
            (AssessmentVocabulary.OriginalReportRoadworthiness, "unroadworthy"),
            (AssessmentVocabulary.OriginalReportOutcome, "total_loss"),
            (AssessmentVocabulary.Outcome, "total_loss"),
            (AssessmentVocabulary.ValueRetail, "12500.00"),
            (AssessmentVocabulary.ValueTrade, "11000.00"),
            (AssessmentVocabulary.ValueEngineer, "12000.00"),
            (AssessmentVocabulary.SalvageCategory, "N"),
            (AssessmentVocabulary.SalvageValue, "2200.00"));

        var request = await harness.RequestAsync("create-audit-standalone");
        var created = await harness.CreateAudit.ExecuteAsync(request, default);

        Assert.False(created.IsReplay);
        Assert.Equal("a.PCH31007-p", created.Case.Reference);
        Assert.Equal("ap.PCH31007-p", created.AuditReference);
        Assert.Equal("ap.PCH31007-p", created.Case.AuditReference);

        var replay = await harness.CreateAudit.ExecuteAsync(request, default);
        Assert.True(replay.IsReplay);
        Assert.Equal(created.AuditWorkId, replay.AuditWorkId);
        Assert.Equal("ap.PCH31007-p", replay.AuditReference);
        Assert.Single(harness.Publisher.Published);

        await using var context = await harness.ContextAsync();
        var caseEntity = await context.Cases.AsNoTracking().SingleAsync(item => item.Id == harness.CaseId);
        Assert.Equal("ap.PCH31007-p", caseEntity.AuditReference);
        var auditFields = await context.CaseAssessmentFields.AsNoTracking()
            .Where(item => item.WorkId == created.AuditWorkId)
            .ToDictionaryAsync(item => item.FieldPath, item => item.Value);
        Assert.Equal("total_loss", auditFields[AssessmentVocabulary.Outcome]);
        Assert.Equal("N", auditFields[AssessmentVocabulary.SalvageCategory]);
        Assert.DoesNotContain(AssessmentVocabulary.OriginalReportAssessor, auditFields.Keys);
        Assert.DoesNotContain(AssessmentVocabulary.OriginalReportDate, auditFields.Keys);
        Assert.DoesNotContain(AssessmentVocabulary.OriginalReportRoadworthiness, auditFields.Keys);
        Assert.DoesNotContain(AssessmentVocabulary.OriginalReportOutcome, auditFields.Keys);
        Assert.DoesNotContain(AssessmentVocabulary.ValueRetail, auditFields.Keys);
        Assert.DoesNotContain(AssessmentVocabulary.ValueTrade, auditFields.Keys);
        Assert.DoesNotContain(AssessmentVocabulary.ValueEngineer, auditFields.Keys);
        Assert.DoesNotContain(AssessmentVocabulary.SalvageValue, auditFields.Keys);

        // Primary retains its original_report.* facts untouched.
        var primaryOriginalFields = await context.CaseAssessmentFields.AsNoTracking()
            .Where(item => item.WorkId == harness.CaseId && item.FieldPath.StartsWith("original_report."))
            .ToDictionaryAsync(item => item.FieldPath, item => item.Value);
        Assert.Equal(4, primaryOriginalFields.Count);
        Assert.Equal("total_loss", primaryOriginalFields[AssessmentVocabulary.OriginalReportOutcome]);
    }

    [Fact]
    public async Task AGarageAuditIsRefusedInTheStoreWithItsApprovedMessage()
    {
        await using var harness = await Harness.CreateAsync();
        await harness.ConvertToStandaloneAuditAsync(
            "ULA", "a.ULA31007-p", AuditWorkflowKind.GarageAuthorisationAndInvoice);
        var request = await harness.RequestAsync("create-audit-garage");

        var refused = await Assert.ThrowsAsync<AuditCreationException>(
            () => harness.CreateAudit.ExecuteAsync(request, default));

        Assert.Equal(AuditRefusal.GarageAudit, refused.Refusal);
        Assert.Equal("A garage audit cannot have an audit created from it.", refused.Message);
        await harness.AssertNoAuditAsync();
    }

    /// <summary>
    /// Claim Source limits apply only to Inspection + Audit Cases: a standalone
    /// Audit naming a Never Claim Source is neither withheld on the frame nor
    /// refused under the store's lock.
    /// </summary>
    [Fact]
    public async Task ClaimSourceLimitsDoNotWithholdAStandaloneAuditInTheStoreOrOnTheFrame()
    {
        await using var harness = await Harness.CreateAsync();
        await harness.ConvertToStandaloneAuditAsync("PCH", "a.PCH31008-p");
        await harness.NameClaimSourceAsync("Alder Direct", ClaimSourceAuditReportsPolicy.NeverCode);

        var queries = harness.Services.GetRequiredService<ICaseQueryStore>();
        var frame = await queries.GetSectionFrameAsync(harness.CaseId, default);
        Assert.NotNull(frame);
        Assert.Null(frame.AuditLimit);

        var created = await harness.CreateAudit.ExecuteAsync(
            await harness.RequestAsync("create-audit-standalone-claim-source"), default);
        Assert.Equal("ap.PCH31008-p", created.AuditReference);
    }

    [Fact]
    public async Task TheAuditReferenceConstraintEnforcesExactFormatPerCaseType()
    {
        await using var harness = await Harness.CreateAsync();
        await harness.ConvertToStandaloneAuditAsync("PCH", "a.PCH31009-p");

        await Assert.ThrowsAsync<SqlException>(() => harness.ExecuteSqlAsync(
            $"UPDATE Cases SET AuditReference = N'a.a.PCH31009-p' WHERE Id = '{harness.CaseId:D}'"));
        await harness.ExecuteSqlAsync(
            $"UPDATE Cases SET AuditReference = N'ap.PCH31009-p' WHERE Id = '{harness.CaseId:D}'");

        await harness.ExecuteSqlAsync(
            $"UPDATE Cases SET AuditReference = NULL, Type = N'inspection', Reference = N'PCH31009-p' WHERE Id = '{harness.CaseId:D}'");
        await Assert.ThrowsAsync<SqlException>(() => harness.ExecuteSqlAsync(
            $"UPDATE Cases SET AuditReference = N'a.PCH31009-p' WHERE Id = '{harness.CaseId:D}'"));
    }

    /// <summary>
    /// Eligible unpaired Cases read the primary outcome when their grid can
    /// change a report. The earlier PCH Audit step also needs its original
    /// report outcome; paired, ineligible and empty-grid Cases do not add the
    /// early-offer read.
    /// </summary>
    [Fact]
    public async Task FramesReadOutcomesForEligibleCourtGridOrThePchAuditStep()
    {
        await using var harness = await Harness.CreateAsync();
        await harness.AddAssessmentFieldsAsync(
            (AssessmentVocabulary.OriginalReportOutcome, "total_loss"),
            (AssessmentVocabulary.Outcome, "repairable"));

        await using (var context = await harness.ContextAsync())
        {
            var pch = await context.Principals.SingleAsync(item => item.Code == "PCH");
            var caseEntity = await context.Cases.SingleAsync(item => item.Id == harness.CaseId);
            caseEntity.PrincipalId = pch.Id;
            caseEntity.SequenceLineageId = pch.SequenceLineageId;
            caseEntity.Reference = "PCH31010-p";
            caseEntity.Type = CaseTypeCodes.InspectionAndAudit;
            await context.SaveChangesAsync();
        }

        var queries = harness.Services.GetRequiredService<ICaseQueryStore>();
        var inspectionAndAuditFrame = await queries.GetSectionFrameAsync(harness.CaseId, default);
        Assert.NotNull(inspectionAndAuditFrame);
        Assert.Null(inspectionAndAuditFrame.PrimaryOriginalReportOutcome);
        Assert.Null(inspectionAndAuditFrame.PrimaryAssessmentOutcome);
        Assert.False(inspectionAndAuditFrame.PrimaryCourtPartsChange);
        Assert.False(AuditPolicy.TakesAuditStep(inspectionAndAuditFrame));

        await harness.ConvertToStandaloneAuditAsync("QDOS", "a.QDOS31010");
        await using (var context = await harness.ContextAsync())
        {
            var qdos = await context.Principals.SingleAsync(item => item.Code == "QDOS");
            qdos.CourtPartsOmissions = 56; // Repairable: all three parts.
            await context.SaveChangesAsync();
        }
        var nonPch = await queries.GetSectionFrameAsync(harness.CaseId, default);
        var nonPchPage = await queries.GetPageFrameAsync(harness.CaseId, default);
        Assert.NotNull(nonPch);
        Assert.NotNull(nonPchPage);
        Assert.Null(nonPch.PrimaryOriginalReportOutcome);
        Assert.Null(nonPch.PrimaryAssessmentOutcome);
        Assert.True(nonPch.PrimaryCourtPartsChange);
        Assert.True(nonPchPage.Frame.PrimaryCourtPartsChange);
        await using (var context = await harness.ContextAsync())
        {
            var qdos = await context.Principals.SingleAsync(item => item.Code == "QDOS");
            qdos.CourtPartsOmissions = 0;
            await context.SaveChangesAsync();
        }
        var emptyGrid = await queries.GetSectionFrameAsync(harness.CaseId, default);
        Assert.NotNull(emptyGrid);
        Assert.Null(emptyGrid.PrimaryAssessmentOutcome);
        Assert.False(emptyGrid.PrimaryCourtPartsChange);
        await using (var context = await harness.ContextAsync())
        {
            var qdos = await context.Principals.SingleAsync(item => item.Code == "QDOS");
            qdos.CourtPartsOmissions = 56;
            var workflow = await context.CaseWorkflows.SingleAsync(item => item.CaseId == harness.CaseId);
            workflow.State = nameof(CaseLifecycleState.Held);
            await context.SaveChangesAsync();
        }
        var held = await queries.GetSectionFrameAsync(harness.CaseId, default);
        Assert.NotNull(held);
        Assert.Null(held.PrimaryAssessmentOutcome);
        Assert.False(held.PrimaryCourtPartsChange);
        await using (var context = await harness.ContextAsync())
        {
            var workflow = await context.CaseWorkflows.SingleAsync(item => item.CaseId == harness.CaseId);
            workflow.State = nameof(CaseLifecycleState.ReportSent);
            await context.SaveChangesAsync();
        }

        await harness.ConvertToStandaloneAuditAsync("PCH", "a.PCH31010-p");

        var sectionFrame = await queries.GetSectionFrameAsync(harness.CaseId, default);
        var pageFrame = await queries.GetPageFrameAsync(harness.CaseId, default);

        Assert.NotNull(sectionFrame);
        Assert.NotNull(pageFrame);
        Assert.Equal("total_loss", sectionFrame.PrimaryOriginalReportOutcome);
        Assert.Equal("repairable", sectionFrame.PrimaryAssessmentOutcome);
        Assert.True(AuditPolicy.TakesAuditStep(sectionFrame));
        Assert.True(AuditPolicy.TakesAuditStep(pageFrame.Frame));

        await harness.CreateAudit.ExecuteAsync(await harness.RequestAsync("pair-pch-frame"), default);

        var pairedFrame = await queries.GetSectionFrameAsync(harness.CaseId, default);
        Assert.NotNull(pairedFrame);
        Assert.Null(pairedFrame.PrimaryOriginalReportOutcome);
        Assert.Null(pairedFrame.PrimaryAssessmentOutcome);
        Assert.False(AuditPolicy.TakesAuditStep(pairedFrame));
    }

    /// <summary>
    /// After a standalone Audit is paired, third-party <c>original_report.*</c>
    /// edits are refused on the current (Audit) work in both the direct
    /// assessment store and workspace save, while primary-scoped saves succeed.
    /// </summary>
    [Fact]
    public async Task PairedStandaloneAuditRefusesOriginalReportWritesOnAuditWorkAndAllowsPrimary()
    {
        await using var harness = await Harness.CreateAsync();
        await harness.ConvertToStandaloneAuditAsync("PCH", "a.PCH31011-p");
        var created = await harness.CreateAudit.ExecuteAsync(
            await harness.RequestAsync("pair-scope-guard"), default);

        var assessmentStore = harness.Services.GetRequiredService<ICaseAssessmentStore>();
        var (v1, t1) = await harness.ClaimAsync("assessment-scope-refused");
        var assessmentRefused = await Assert.ThrowsAsync<InvalidOperationException>(() => assessmentStore.SaveAsync(
            new SaveAssessmentRequest(
                harness.CaseId,
                v1,
                harness.Actor,
                "assessment-scope-refused",
                "Try writing original report to Audit work",
                t1,
                new Dictionary<string, string?> { [AssessmentVocabulary.OriginalReportOutcome] = "total_loss" }),
            default));
        Assert.Equal(PrincipalAuditWorkflowPolicy.OriginalReportFirstAuditOnly, assessmentRefused.Message);

        var workspaceStore = harness.Services.GetRequiredService<ICaseWorkspaceStore>();
        var (v2, t2) = await harness.ClaimAsync("workspace-current-scope-refused");
        var workspaceRefused = await Assert.ThrowsAsync<InvalidOperationException>(() => workspaceStore.SaveAsync(
            new SaveCaseWorkspaceRequest(
                harness.CaseId,
                v2,
                harness.Actor,
                "workspace-current-scope-refused",
                "Try writing original report to current work",
                t2)
            {
                Work = CaseWorkSelector.Current,
                Report = new(
                    new Dictionary<string, string?> { [AssessmentVocabulary.OriginalReportOutcome] = "total_loss" },
                    harness.EngineerId,
                    null)
            },
            default));
        Assert.Equal(PrincipalAuditWorkflowPolicy.OriginalReportFirstAuditOnly, workspaceRefused.Message);

        var (v3, t3) = await harness.ClaimAsync("workspace-primary-scope-ok");
        await workspaceStore.SaveAsync(
            new SaveCaseWorkspaceRequest(
                harness.CaseId,
                v3,
                harness.Actor,
                "workspace-primary-scope-ok",
                "Record original report outcome on primary work",
                t3)
            {
                Work = CaseWorkSelector.Primary,
                Report = new(
                    new Dictionary<string, string?> { [AssessmentVocabulary.OriginalReportOutcome] = "total_loss" },
                    harness.EngineerId,
                    null)
            },
            default);

        await using var context = await harness.ContextAsync();
        Assert.Equal(
            "total_loss",
            await context.CaseAssessmentFields
                .Where(item => item.WorkId == harness.CaseId && item.FieldPath == AssessmentVocabulary.OriginalReportOutcome)
                .Select(item => item.Value)
                .SingleAsync());
        Assert.False(await context.CaseAssessmentFields.AnyAsync(
            item => item.WorkId == created.AuditWorkId && item.FieldPath == AssessmentVocabulary.OriginalReportOutcome));
    }

    /// <summary>
    /// A late Mark as original report on a paired standalone Audit writes
    /// <c>original_report.*</c>, mileage and Inspection date exclusively to the
    /// primary work and stales only the primary work's report generation.
    /// </summary>
    [Fact]
    public async Task LateMarkAsOriginalReportOnAPairedStandaloneAuditWritesAndStalesPrimaryOnly()
    {
        await using var harness = await Harness.CreateAsync(withDocumentStorage: true);
        await harness.ConvertToStandaloneAuditAsync("PCH", "a.PCH31012-p");
        var created = await harness.CreateAudit.ExecuteAsync(
            await harness.RequestAsync("pair-before-late-mark"), default);

        var now = DateTimeOffset.UtcNow;
        var documentId = Guid.NewGuid();
        var versionId = Guid.NewGuid();
        var occurrenceId = Guid.NewGuid();
        var primaryGenerationId = Guid.NewGuid();
        var auditGenerationId = Guid.NewGuid();
        var sha = new string('a', 64);

        await using (var context = await harness.ContextAsync())
        {
            context.Set<CaseDocumentEntity>().Add(new CaseDocumentEntity
            {
                Id = documentId,
                CaseId = harness.CaseId,
                Ordinal = 1,
                SourceOccurrenceIdentity = $"late-orig-{documentId:N}"
            });
            context.Set<DocumentVersionEntity>().Add(new DocumentVersionEntity
            {
                Id = versionId,
                DocumentId = documentId,
                Version = 1,
                FileName = "LateReport.pdf",
                MediaType = "application/pdf",
                ContentLength = 1234,
                Sha256 = sha,
                CustodyStatus = DocumentCustodyStatus.Confirmed,
                CreatedAtUtc = now,
                CreatedBy = "staff",
                IsCurrent = true
            });
            context.Set<DocumentOccurrenceEntity>().Add(new DocumentOccurrenceEntity
            {
                Id = occurrenceId,
                CaseId = harness.CaseId,
                DocumentId = documentId,
                VersionId = versionId,
                Ordinal = 1,
                SemanticRole = DocumentSemanticRole.Instruction,
                Source = DocumentSource.StaffUpload,
                SourceOccurrenceIdentity = $"late-orig-{documentId:N}",
                RecordedAtUtc = now,
                OperationKey = $"late-orig-op-{occurrenceId:N}"
            });
            context.Set<CaseReportGenerationEntity>().AddRange(
                new CaseReportGenerationEntity
                {
                    Id = primaryGenerationId,
                    CaseId = harness.CaseId,
                    WorkId = harness.CaseId,
                    CaseVersion = 5,
                    SnapshotHash = new string('1', 64),
                    SnapshotJson = ReportGenerationSnapshotFixture.Json(harness.CaseId, "late-mark-primary"),
                    TemplateVersion = "v1",
                    RendererVersion = "v1",
                    State = nameof(CaseReportGenerationState.Confirmed),
                    GeneratedAtUtc = now.AddHours(-2),
                    Version = 1
                },
                new CaseReportGenerationEntity
                {
                    Id = auditGenerationId,
                    CaseId = harness.CaseId,
                    WorkId = created.AuditWorkId,
                    CaseVersion = 6,
                    SnapshotHash = new string('2', 64),
                    SnapshotJson = ReportGenerationSnapshotFixture.Json(harness.CaseId, "late-mark-audit"),
                    TemplateVersion = "v1",
                    RendererVersion = "v1",
                    State = nameof(CaseReportGenerationState.Confirmed),
                    GeneratedAtUtc = now.AddHours(-1),
                    Version = 1
                });
            await context.SaveChangesAsync();
        }

        var (version, leaseToken) = await harness.ClaimAsync("late-mark-original-report");
        var markStore = harness.Services.GetRequiredService<IMarkAsOriginalReportStore>();
        await markStore.MarkAsOriginalReportAsync(
            new MarkAsOriginalReportCommand(
                harness.CaseId,
                version,
                harness.Actor,
                "late-mark-original-report",
                leaseToken,
                occurrenceId,
                versionId),
            new OriginalReportReading(sha, "Connexus Assessors", "2031-05-03", "unroadworthy", "total_loss", false, 51234, "miles"),
            default);

        await using var verification = await harness.ContextAsync();
        var primaryCells = await verification.CaseAssessmentFields.AsNoTracking()
            .Where(item => item.WorkId == harness.CaseId && item.FieldPath.StartsWith("original_report."))
            .ToDictionaryAsync(item => item.FieldPath, item => item.Value);
        Assert.Equal("Connexus Assessors", primaryCells[AssessmentVocabulary.OriginalReportAssessor]);
        Assert.Equal("total_loss", primaryCells[AssessmentVocabulary.OriginalReportOutcome]);
        Assert.False(await verification.CaseAssessmentFields.AnyAsync(
            item => item.WorkId == created.AuditWorkId && item.FieldPath.StartsWith("original_report.")));

        Assert.Equal(
            "2031-05-03",
            await verification.CaseDataFields
                .Where(item => item.WorkId == harness.CaseId && item.FieldName == CaseDataFieldNames.InspectionDate)
                .Select(item => item.Value)
                .SingleAsync());
        Assert.False(await verification.CaseDataFields.AnyAsync(
            item => item.WorkId == created.AuditWorkId && item.FieldName == CaseDataFieldNames.InspectionDate));

        Assert.Equal(
            nameof(CaseReportGenerationState.Stale),
            await verification.Set<CaseReportGenerationEntity>()
                .Where(item => item.Id == primaryGenerationId)
                .Select(item => item.State)
                .SingleAsync());
        Assert.Equal(
            nameof(CaseReportGenerationState.Confirmed),
            await verification.Set<CaseReportGenerationEntity>()
                .Where(item => item.Id == auditGenerationId)
                .Select(item => item.State)
                .SingleAsync());
    }

    /// <summary>
    /// Correct principal on a paired standalone Audit closes the original as
    /// Created in error keeping both works and its <c>ap.</c> reference, while
    /// the replacement starts as an unpaired standalone Audit with primary
    /// Case data and no copied Audit work or findings.
    /// </summary>
    [Fact]
    public async Task CorrectPrincipalOnAPairedStandaloneAuditStartsReplacementWithoutTheCopy()
    {
        await using var harness = await Harness.CreateAsync();
        await harness.ConvertToStandaloneAuditAsync("PCH", "a.PCH31013-p");
        await harness.AddAssessmentFieldsAsync((AssessmentVocabulary.Outcome, "total_loss"));
        var created = await harness.CreateAudit.ExecuteAsync(
            await harness.RequestAsync("pair-before-correct-principal"), default);

        var (version, token) = await harness.ClaimAsync("correct-principal-paired-audit");
        var replacement = await new CreateLinkedReplacement(
                harness.Services.GetRequiredService<ILinkedCaseReplacementStore>(),
                harness.Publisher)
            .ExecuteAsync(
                new CreateLinkedReplacementRequest(
                    harness.CaseId,
                    version,
                    harness.Actor,
                    "correct-principal-paired-audit",
                    "Wrong Principal",
                    token,
                    "QDOS"),
                default);

        await using var context = await harness.ContextAsync();
        var originalCase = await context.Cases.AsNoTracking().SingleAsync(item => item.Id == harness.CaseId);
        var originalWorkflow = await context.CaseWorkflows.AsNoTracking().SingleAsync(item => item.CaseId == harness.CaseId);
        Assert.Equal(nameof(CaseLifecycleState.CreatedInError), originalWorkflow.State);
        Assert.Equal("ap.PCH31013-p", originalCase.AuditReference);
        Assert.Equal(2, await context.CaseWorks.CountAsync(item => item.CaseId == harness.CaseId));

        var replacementCase = await context.Cases.AsNoTracking().SingleAsync(item => item.Id == replacement.Identity.CaseId);
        Assert.Equal(CaseTypeCodes.Audit, replacementCase.Type);
        Assert.StartsWith("a.QDOS", replacementCase.Reference, StringComparison.Ordinal);
        Assert.Null(replacementCase.AuditReference);
        var replacementWork = await context.CaseWorks.AsNoTracking()
            .SingleAsync(item => item.CaseId == replacementCase.Id);
        Assert.Equal(CaseWorkKinds.Primary, replacementWork.Kind);
        Assert.False(await context.CaseAssessmentFields.AnyAsync(
            item => item.WorkId == replacementCase.Id && item.FieldPath == AssessmentVocabulary.Outcome));
        Assert.NotEqual(created.AuditWorkId, replacementWork.Id);
    }

    /// <summary>
    /// The PCH sending-rule data migration adds <c>"ap"</c> to PCH's exact
    /// <c>RefPrefix ["a"]</c> condition once, is idempotent, and leaves both
    /// other Principals and a customised PCH rule untouched.
    /// </summary>
    [Fact]
    public async Task PchSendingRuleMigrationAddsApOnceAndOnlyWhereTheAConditionStands()
    {
        await using var harness = await Harness.CreateAsync();
        const string beforeJson = """{"everyCase":[],"rules":[{"if":[[{"fact":"RefPrefix","values":["a"]}],[{"fact":"PreviousJob","values":[]}]],"then":[{"kind":"NeverCc","addresses":["repairs@irevolutionrepairnetwork.co.uk"]}]}]}""";
        const string expectedJson = """{"everyCase":[],"rules":[{"if":[[{"fact":"RefPrefix","values":["a","ap"]}],[{"fact":"PreviousJob","values":[]}]],"then":[{"kind":"NeverCc","addresses":["repairs@irevolutionrepairnetwork.co.uk"]}]}]}""";
        const string customJson = """{"everyCase":[],"rules":[{"if":[[{"fact":"RefPrefix","values":["b"]}]],"then":[{"kind":"NeverCc","addresses":["repairs@irevolutionrepairnetwork.co.uk"]}]}]}""";

        await using (var context = await harness.ContextAsync())
        {
            var pch = await context.Principals.SingleAsync(item => item.Code == "PCH");
            var qdos = await context.Principals.SingleAsync(item => item.Code == "QDOS");
            pch.ReportSendingRulesJson = beforeJson;
            qdos.ReportSendingRulesJson = beforeJson;
            await context.SaveChangesAsync();
        }

        for (var run = 1; run <= 2; run++)
        {
            await harness.ExecuteSqlAsync(
                Pegasus.Infrastructure.Persistence.Migrations.PchSendingRuleIncludesApPrefix.RewriteSql);
            await using var check = await harness.ContextAsync();
            Assert.Equal(
                expectedJson,
                await check.Principals.Where(item => item.Code == "PCH").Select(item => item.ReportSendingRulesJson).SingleAsync());
            Assert.Equal(
                beforeJson,
                await check.Principals.Where(item => item.Code == "QDOS").Select(item => item.ReportSendingRulesJson).SingleAsync());
        }

        await using (var context = await harness.ContextAsync())
        {
            var pch = await context.Principals.SingleAsync(item => item.Code == "PCH");
            pch.ReportSendingRulesJson = customJson;
            await context.SaveChangesAsync();
        }
        await harness.ExecuteSqlAsync(
            Pegasus.Infrastructure.Persistence.Migrations.PchSendingRuleIncludesApPrefix.RewriteSql);
        await using (var afterCustom = await harness.ContextAsync())
        {
            Assert.Equal(
                customJson,
                await afterCustom.Principals.Where(item => item.Code == "PCH").Select(item => item.ReportSendingRulesJson).SingleAsync());
        }
    }

    private static async Task<Dictionary<string, string>> SettingsAsync(Harness harness)
    {
        await using var context = await harness.ContextAsync();
        return await context.Organizations.AsNoTracking()
            .Where(item => item.Name == "Right Choice Insurance Brokers" || item.Name == "Hastings Insurance"
                || item.Name == "Alder Direct")
            .ToDictionaryAsync(item => item.Role + ":" + item.Name, item => item.AuditReports);
    }

    [Fact]
    public async Task ACaseWithNoAssignedEngineerIsRefusedAndLeavesTheCaseUntouched()
    {
        await using var harness = await Harness.CreateAsync();
        await harness.ExecuteSqlAsync(
            $"UPDATE CaseWorkflows SET AssignedEngineerId = NULL WHERE CaseId = '{harness.CaseId:D}'");
        var request = await harness.RequestAsync("create-audit-no-engineer");

        var refused = await Assert.ThrowsAsync<AuditCreationException>(
            () => harness.CreateAudit.ExecuteAsync(request, default));

        Assert.Equal(AuditRefusal.NoAssignedEngineer, refused.Refusal);
        await harness.AssertNoAuditAsync();
    }

    /// <summary>
    /// The store asks the assigned Engineer's eligibility under its lock, as Return to
    /// Engineer does, and not again for a replay of the Create audit it already committed.
    /// </summary>
    [Fact]
    public async Task ADisabledEngineerIsRefusedAndLeavesTheCaseUntouched()
    {
        await using var harness = await Harness.CreateAsync();
        var request = await harness.RequestAsync("create-audit-disabled-engineer");
        await harness.SetEngineerEnabledAsync(false);

        var refused = await Assert.ThrowsAsync<InvalidOperationException>(
            () => harness.CreateAudit.ExecuteAsync(request, default));

        Assert.Equal("The assigned staff account is disabled.", refused.Message);
        await harness.AssertNoAuditAsync();
    }

    [Fact]
    public async Task AReplayIsAnsweredEvenAfterTheEngineerIsDisabled()
    {
        await using var harness = await Harness.CreateAsync();
        var request = await harness.RequestAsync("create-audit-then-disable");
        var first = await harness.CreateAudit.ExecuteAsync(request, default);
        await harness.SetEngineerEnabledAsync(false);

        var replay = await harness.CreateAudit.ExecuteAsync(request, default);

        Assert.True(replay.IsReplay);
        Assert.Equal(first.AuditWorkId, replay.AuditWorkId);
        Assert.Equal(first.Case, replay.Case);
    }

    /// <summary>
    /// The Audit's report is sent after the Audit exists: evidence sent before
    /// it belongs to the Inspection and is refused; evidence sent after it links.
    /// </summary>
    [Fact]
    public async Task AuditSentEvidenceMustFollowTheCreationOfTheAudit()
    {
        await using var harness = await Harness.CreateAsync();
        await harness.CreateAudit.ExecuteAsync(await harness.RequestAsync("create-audit-evidence"), default);
        var retain = harness.Services.GetRequiredService<IRetainApprovedMailboxReportSentEvidence>();
        var now = DateTimeOffset.UtcNow;
        var older = await retain.ExecuteAsync(Evidence("older", now.AddHours(-2), now.AddHours(-1)), default);

        var olderLink = await harness.LinkRequestAsync("link-older", older.EvidenceId);
        var refused = await Assert.ThrowsAsync<InvalidOperationException>(
            () => harness.Workflows.LinkReportEvidenceAsync(olderLink, default));
        Assert.Equal("Retained Sent evidence must follow the creation of the Audit.", refused.Message);

        var later = DateTimeOffset.UtcNow;
        var newer = await retain.ExecuteAsync(Evidence("newer", later, later), default);
        await SeedReportSendAsync(harness, "newer", await harness.AuditWorkIdAsync());
        // The refusal left the lease held at the same version, so the second
        // link reuses it: a fresh take-over writes its event at the version
        // Create audit already occupies (#826).
        var linkedResult = await harness.Workflows.LinkReportEvidenceAsync(
            olderLink with { OperationKey = "link-newer", EvidenceId = newer.EvidenceId },
            default);
        var linked = linkedResult.Workflow;

        Assert.Equal(CaseLifecycleState.ReportSent, linked.State);
        Assert.Equal(newer.EvidenceId, linked.ReportSentEvidence?.EvidenceId);
        await using var context = await harness.ContextAsync();
        var primary = await context.CaseWorks.AsNoTracking().SingleAsync(item => item.Id == harness.CaseId);
        Assert.Equal(harness.EvidenceId, primary.ReportSentEvidenceId);
    }

    /// <summary>
    /// Operator, 5 November 2026 (replacing 13 October 2026): an Inspection +
    /// Audit Case need not have an Audit, so the Inspection report's Sent item
    /// with no Audit moves it to Report sent, where it takes a query. Create
    /// audit stays live there: it moves that evidence to the Inspection and
    /// returns the Case to With Engineer, and the Audit report's send reaches
    /// Report sent again.
    /// </summary>
    [Fact]
    public async Task TheInspectionReportSentWithoutAnAuditEndsTheWorkAndCreateAuditStillReturnsItToTheEngineer()
    {
        await using var harness = await Harness.CreateAsync();
        var now = DateTimeOffset.UtcNow;
        await harness.ResetToReportPreparationAsync(now.AddHours(-3));
        var retain = harness.Services.GetRequiredService<IRetainApprovedMailboxReportSentEvidence>();
        var inspection = await retain.ExecuteAsync(Evidence("inspection-first", now.AddHours(-2), now.AddHours(-1)), default);
        await SeedReportSendAsync(harness, "inspection-first", harness.CaseId);

        var link = await harness.LinkRequestAsync("link-inspection-first", inspection.EvidenceId);
        var linked = (await harness.Workflows.LinkReportEvidenceAsync(link, default)).Workflow;

        Assert.Equal(CaseLifecycleState.ReportSent, linked.State);
        Assert.Equal(inspection.EvidenceId, linked.ReportSentEvidence?.EvidenceId);
        Assert.Equal(CaseType.InspectionAndAudit, linked.CaseType);
        Assert.True(CaseQueryRules.CanOpen(linked));

        await harness.CreateAudit.ExecuteAsync(await harness.RequestAsync("create-audit-after-inspection-send"), default);
        await using (var context = await harness.ContextAsync())
        {
            var primary = await context.CaseWorks.AsNoTracking().SingleAsync(item => item.Id == harness.CaseId);
            Assert.Equal(inspection.EvidenceId, primary.ReportSentEvidenceId);
            var workflow = await context.CaseWorkflows.AsNoTracking().SingleAsync(item => item.CaseId == harness.CaseId);
            Assert.Equal(nameof(CaseLifecycleState.ReportPreparation), workflow.State);
            Assert.Null(workflow.ReportSentEvidenceId);
        }

        var later = DateTimeOffset.UtcNow;
        var audit = await retain.ExecuteAsync(Evidence("audit-after", later, later), default);
        await SeedReportSendAsync(harness, "audit-after", await harness.AuditWorkIdAsync());
        var auditLinked = (await harness.Workflows.LinkReportEvidenceAsync(
            await harness.LinkRequestAsync("link-audit-after", audit.EvidenceId),
            default)).Workflow;

        Assert.Equal(CaseLifecycleState.ReportSent, auditLinked.State);
        Assert.Equal(audit.EvidenceId, auditLinked.ReportSentEvidence?.EvidenceId);
    }

    /// <summary>
    /// The Worker's automatic link on the same shape: the committed link reads
    /// Report sent, and a replay of the same operation answers the same.
    /// </summary>
    [Fact]
    public async Task TheWorkersLinkOfTheInspectionReportWithoutAnAuditReadsReportSent()
    {
        await using var harness = await Harness.CreateAsync();
        var now = DateTimeOffset.UtcNow;
        await harness.ResetToReportPreparationAsync(now.AddHours(-3));
        var evidence = await harness.Services.GetRequiredService<IRetainApprovedMailboxReportSentEvidence>()
            .ExecuteAsync(Evidence("inspection-auto", now.AddHours(-1), now.AddHours(-1)), default);
        var autoLink = new AutoLinkReportEvidence(harness.Services.GetRequiredService<IAutoLinkReportEvidenceStore>());
        var request = new AutoLinkReportEvidenceRequest(
            harness.CaseId,
            evidence.EvidenceId,
            ActionActor.SystemWorker("sent-evidence-poll"),
            "auto-link-inspection-before-audit",
            "Exact approved-mailbox Sent evidence");

        var linked = await autoLink.ExecuteAsync(request, default);
        var replayed = await autoLink.ExecuteAsync(request, default);

        Assert.Equal(AutoLinkReportEvidenceDisposition.Linked, linked.Disposition);
        Assert.Equal(CaseLifecycleState.ReportSent, linked.Link!.State);
        Assert.True(linked.Link.OfCurrentWork);
        Assert.Equal(AutoLinkReportEvidenceDisposition.Linked, replayed.Disposition);
        Assert.Equal(CaseLifecycleState.ReportSent, replayed.Link!.State);
        await using var context = await harness.ContextAsync();
        var workflow = await context.CaseWorkflows.AsNoTracking().SingleAsync(item => item.CaseId == harness.CaseId);
        Assert.Equal(nameof(CaseLifecycleState.ReportSent), workflow.State);
        Assert.Equal(evidence.EvidenceId, workflow.ReportSentEvidenceId);
    }

    /// <summary>
    /// The Inspection report sent after Create audit (operator, 1 October
    /// 2026): its evidence links to the Inspection's own work, the Case's
    /// state stays the Audit's, and the Inspection takes one evidence only.
    /// </summary>
    [Fact]
    public async Task InspectionSentEvidenceAfterTheAuditLinksToTheInspectionAndLeavesTheCaseState()
    {
        await using var harness = await Harness.CreateAsync();
        await harness.ExecuteSqlAsync(
            $"UPDATE CaseWorkflows SET ReportSentEvidenceId = NULL WHERE CaseId = '{harness.CaseId:D}'");
        await harness.CreateAudit.ExecuteAsync(await harness.RequestAsync("create-audit-unsent-inspection"), default);
        await harness.ExecuteSqlAsync(
            $"UPDATE CaseWorkflows SET IsUrgent = 1 WHERE CaseId = '{harness.CaseId:D}'");
        var retain = harness.Services.GetRequiredService<IRetainApprovedMailboxReportSentEvidence>();
        var now = DateTimeOffset.UtcNow;
        var evidence = await retain.ExecuteAsync(Evidence("inspection", now.AddHours(-2), now.AddHours(-1)), default);
        await SeedReportSendAsync(harness, "inspection", harness.CaseId);

        var link = await harness.LinkRequestAsync("link-inspection", evidence.EvidenceId);
        var linkedResult = await harness.Workflows.LinkReportEvidenceAsync(
            link with { Work = CaseWorkSelector.Primary },
            default);
        var linked = linkedResult.Workflow;

        Assert.Equal(CaseLifecycleState.ReportPreparation, linked.State);
        Assert.True(linked.IsUrgent);
        Assert.Null(linked.ReportSentEvidence);
        await using (var context = await harness.ContextAsync())
        {
            var primary = await context.CaseWorks.AsNoTracking().SingleAsync(item => item.Id == harness.CaseId);
            Assert.Equal(evidence.EvidenceId, primary.ReportSentEvidenceId);
        }

        var second = await retain.ExecuteAsync(Evidence("inspection-again", now, now), default);
        var again = await harness.LinkRequestAsync("link-inspection-again", second.EvidenceId);
        var refused = await Assert.ThrowsAsync<InvalidOperationException>(
            () => harness.Workflows.LinkReportEvidenceAsync(again with { Work = CaseWorkSelector.Primary }, default));
        Assert.Equal("The case already has current report-Sent evidence.", refused.Message);
    }

    /// <summary>
    /// One send carried both reports (operator, 12 October 2026): the one Sent
    /// item links to the Audit, moving the Case to Report sent, and to the
    /// Inspection's own work. Unlinking the Audit's leaves the Inspection's
    /// link and the evidence the Case's.
    /// </summary>
    [Fact]
    public async Task OneSentItemCarryingBothReportsLinksToBothWorks()
    {
        await using var harness = await Harness.CreateAsync();
        await harness.ExecuteSqlAsync(
            $"UPDATE CaseWorkflows SET ReportSentEvidenceId = NULL WHERE CaseId = '{harness.CaseId:D}'");
        await harness.CreateAudit.ExecuteAsync(await harness.RequestAsync("create-audit-both-reports"), default);
        await using (var context = await harness.ContextAsync())
        {
            Assert.Null((await context.CaseWorks.AsNoTracking().SingleAsync(item => item.Id == harness.CaseId)).ReportSentEvidenceId);
        }
        var auditWorkId = await harness.AuditWorkIdAsync();
        var inspectionGeneration = Guid.NewGuid();
        var auditGeneration = Guid.NewGuid();
        foreach (var (generationId, workId) in new[] { (inspectionGeneration, harness.CaseId), (auditGeneration, auditWorkId) })
        {
            var snapshot = ReportGenerationSnapshotFixture.Json(harness.CaseId, $"generation-{generationId:N}");
            await using var context = await harness.ContextAsync();
            await context.Database.ExecuteSqlInterpolatedAsync(
                $"INSERT INTO CaseReportGenerations (Id, CaseId, CaseVersion, SnapshotHash, SnapshotJson, TemplateVersion, RendererVersion, State, GeneratedAtUtc, Version, WorkId) VALUES ({generationId}, {harness.CaseId}, {0L}, {new string('f', 64)}, {snapshot}, {"1"}, {"1"}, {"Confirmed"}, {DateTimeOffset.UtcNow}, {1L}, {workId})");
        }
        var now = DateTimeOffset.UtcNow;
        var evidence = await harness.Services.GetRequiredService<IRetainApprovedMailboxReportSentEvidence>()
            .ExecuteAsync(Evidence("both-reports", now, now), default);
        var autoLink = new AutoLinkReportEvidence(harness.Services.GetRequiredService<IAutoLinkReportEvidenceStore>());

        var linked = await autoLink.ExecuteAsync(
            new(harness.CaseId, evidence.EvidenceId, ActionActor.SystemWorker("sent-evidence-poll"),
                "auto-link-both-reports", "Exact approved-mailbox Sent evidence",
                auditGeneration, inspectionGeneration),
            default);

        Assert.Equal(AutoLinkReportEvidenceDisposition.Linked, linked.Disposition);
        Assert.Equal(CaseLifecycleState.ReportSent, linked.Link!.State);
        Assert.True(linked.Link.OfCurrentWork);
        await using (var context = await harness.ContextAsync())
        {
            var workflow = await context.CaseWorkflows.AsNoTracking().SingleAsync(item => item.CaseId == harness.CaseId);
            var primary = await context.CaseWorks.AsNoTracking().SingleAsync(item => item.Id == harness.CaseId);
            Assert.Equal(evidence.EvidenceId, workflow.ReportSentEvidenceId);
            Assert.Equal(evidence.EvidenceId, primary.ReportSentEvidenceId);
        }

        await using (var context = await harness.ContextAsync())
        {
            var fields = await context.CaseDataFields.Where(item => item.WorkId == auditWorkId
                && (item.FieldName == CaseDataFieldNames.VehicleMileage || item.FieldName == CaseDataFieldNames.VehicleMileageUnit)).ToListAsync();
            context.CaseDataFields.RemoveRange(fields);
            var candidate = new WorkMileageCandidateEntity
            {
                Id = Guid.NewGuid(), WorkId = auditWorkId, SourceKind = "Document", Rank = 2,
                SourceIdentity = "after-sent", DataSourceKind = CaseDataCodes.IntakeEvidence, DataSourceLabel = "report",
                Occurrence = "reader", Value = 42000, Unit = "Miles", ObservedAtUtc = now,
                Qualifier = "Reading", PolicyKey = "reader", PolicyVersion = 1
            };
            context.WorkMileageCandidates.Add(candidate);
            context.WorkMileageDecisions.Add(new() { Id = Guid.NewGuid(), CandidateId = candidate.Id, Sequence = 1,
                CheckOutcome = "NotCheckedYet", Decision = "RecordedAfterReportSent", DecidedAtUtc = now });
            await context.SaveChangesAsync();
        }

        // Unlink asks its state rule (only while Report preparation is active) of the
        // workflow it reads under its lock, so the Case is put back to With Engineer first.
        await harness.ExecuteSqlAsync(
            $"UPDATE CaseWorkflows SET State = 'ReportPreparation' WHERE CaseId = '{harness.CaseId:D}'");
        var (version, token) = await harness.ClaimAsync("unlink-audit-evidence");
        var unlinked = await harness.Workflows.UnlinkReportEvidenceAsync(
            new(harness.CaseId, version, harness.Actor, "unlink-audit-evidence", "Not the Audit report", token, evidence.EvidenceId),
            default);

        Assert.Equal(CaseLifecycleState.ReportPreparation, unlinked.State);
        await using (var context = await harness.ContextAsync())
        {
            var primary = await context.CaseWorks.AsNoTracking().SingleAsync(item => item.Id == harness.CaseId);
            var retained = await context.CaseReportSentEvidence.AsNoTracking().SingleAsync(item => item.Id == evidence.EvidenceId);
            Assert.Equal(evidence.EvidenceId, primary.ReportSentEvidenceId);
            Assert.Equal(harness.CaseId, retained.CaseId);
            var auditFields = await context.CaseDataFields.Where(item => item.WorkId == auditWorkId).ToListAsync();
            Assert.Equal("42000", CaseDataFieldValues.Accepted(auditFields, CaseDataFieldNames.VehicleMileage));
            var reconsidered = await context.WorkMileageCandidates.SingleAsync(item => item.WorkId == auditWorkId && item.SourceIdentity == "after-sent");
            var latest = await context.WorkMileageDecisions.Where(item => item.CandidateId == reconsidered.Id)
                .OrderByDescending(item => item.Sequence).FirstAsync();
            Assert.Equal("Standing", latest.Decision);
        }
    }

    /// <summary>
    /// Correct principal after Create audit starts the replacement from the
    /// Inspection's own values, never the Audit's, and the replacement carries
    /// no Audit report reference.
    /// </summary>
    [Fact]
    public async Task AReplacementAfterCreateAuditStartsFromTheInspectionValues()
    {
        await using var harness = await Harness.CreateAsync();
        var result = await harness.CreateAudit.ExecuteAsync(await harness.RequestAsync("create-audit-replace"), default);
        await harness.ExecuteSqlAsync(
            $"UPDATE CaseDataFields SET Value = 'Audit Claimant' WHERE WorkId = '{result.AuditWorkId:D}' AND FieldName = '{CaseDataFieldNames.ClaimantName}'");
        await using (var source = await harness.ContextAsync())
        {
            var candidate = new WorkMileageCandidateEntity
            {
                Id = Guid.NewGuid(), WorkId = harness.CaseId, SourceKind = "Document", Rank = 2,
                SourceIdentity = "inspection-late-report", DataSourceKind = CaseDataCodes.IntakeEvidence,
                DataSourceLabel = "report", Occurrence = "reader", Value = 42000, Unit = "Miles",
                ObservedAtUtc = DateTimeOffset.UtcNow, Qualifier = "Reading", PolicyKey = "reader", PolicyVersion = 1
            };
            source.WorkMileageCandidates.Add(candidate);
            source.WorkMileageDecisions.Add(new() { Id = Guid.NewGuid(), CandidateId = candidate.Id,
                Sequence = 1, CheckOutcome = "NotCheckedYet", Decision = "RecordedAfterReportSent", DecidedAtUtc = DateTimeOffset.UtcNow });
            await source.SaveChangesAsync();
        }
        await harness.SeedPrincipalAsync("AUDR");
        var (version, token) = await harness.ClaimAsync("replace-after-audit");
        var replace = new CreateLinkedReplacement(
            harness.Services.GetRequiredService<ILinkedCaseReplacementStore>(),
            new DiscardingCommittedWorkPublisher());

        var replacement = await replace.ExecuteAsync(
            new CreateLinkedReplacementRequest(
                harness.CaseId,
                version,
                harness.Actor,
                "replace-after-audit",
                "The case was allocated to the wrong principal",
                token,
                "AUDR"),
            default);

        await using var context = await harness.ContextAsync();
        var replacementCase = await context.Cases.AsNoTracking()
            .SingleAsync(item => item.Id == replacement.Identity.CaseId);
        Assert.Null(replacementCase.AuditReference);
        Assert.Equal(1, await context.CaseWorks.CountAsync(item => item.CaseId == replacementCase.Id));
        var claimant = await context.Set<CaseDataFieldEntity>().AsNoTracking()
            .Where(item => item.WorkId == replacementCase.Id
                && item.FieldName == CaseDataFieldNames.ClaimantName
                && item.ValueKind == "confirmed")
            .Select(item => item.Value)
            .SingleAsync();
        Assert.Equal("Jane Inspection", claimant);
        var copiedCandidate = await context.WorkMileageCandidates.SingleAsync(item => item.WorkId == replacementCase.Id
            && item.SourceIdentity == "inspection-late-report");
        var decisions = await context.WorkMileageDecisions.Where(item => item.CandidateId == copiedCandidate.Id).ToListAsync();
        Assert.DoesNotContain(decisions, item => item.Decision == "RecordedAfterReportSent");
    }

    /// <summary>
    /// The Audit's a. folder is not a workflow fact: confirming it records the
    /// folder and leaves whoever is editing the Audit their lease and version.
    /// </summary>
    [Fact]
    public async Task ConfirmingTheAuditFolderLeavesTheEditLeaseAndVersionAlone()
    {
        await using var harness = await Harness.CreateAsync();
        await harness.CreateAudit.ExecuteAsync(await harness.RequestAsync("create-audit-folder"), default);
        await harness.ClaimAsync("edit-while-the-folder-is-made");
        var editing = await harness.ReadEditAsync();
        var workId = await harness.AuditCustodyWorkIdAsync();

        await harness.CustodyProcessor(new AuditFolderCustody()).ExecuteAsync(workId, default);

        Assert.NotNull(editing.LeaseTokenHash);
        Assert.Equal(editing, await harness.ReadEditAsync());
        await using var context = await harness.ContextAsync();
        var caseEntity = await context.Cases.AsNoTracking().SingleAsync(item => item.Id == harness.CaseId);
        Assert.Equal($"case-{Reference}/{AuditReference}", caseEntity.AuditCustodyRemoteId);
        Assert.NotNull(caseEntity.AuditCustodyConfirmedAtUtc);
        Assert.Equal("completed", await context.ExternalWorkItems
            .Where(item => item.Id == workId)
            .Select(item => item.State)
            .SingleAsync());
        var confirmed = await context.CaseHistory.AsNoTracking()
            .SingleAsync(item => item.CaseId == harness.CaseId && item.EventType == "audit_custody_confirmed");
        Assert.Equal(editing.Version, confirmed.BeforeVersion);
        Assert.Equal(editing.Version, confirmed.AfterVersion);
    }

    /// <summary>A failed a. folder likewise leaves the editor's lease and version alone.</summary>
    [Fact]
    public async Task AFailedAuditFolderLeavesTheEditLeaseAndVersionAlone()
    {
        await using var harness = await Harness.CreateAsync();
        await harness.CreateAudit.ExecuteAsync(await harness.RequestAsync("create-audit-folder-fails"), default);
        await harness.ClaimAsync("edit-while-the-folder-fails");
        var editing = await harness.ReadEditAsync();
        var workId = await harness.AuditCustodyWorkIdAsync();

        await Assert.ThrowsAsync<HttpRequestException>(
            () => harness.CustodyProcessor(new AuditFolderCustody(fails: true)).ExecuteAsync(workId, default));

        Assert.NotNull(editing.LeaseTokenHash);
        Assert.Equal(editing, await harness.ReadEditAsync());
        await using var context = await harness.ContextAsync();
        Assert.Equal("failed", await context.ExternalWorkItems
            .Where(item => item.Id == workId)
            .Select(item => item.State)
            .SingleAsync());
        var failed = await context.CaseHistory.AsNoTracking()
            .SingleAsync(item => item.CaseId == harness.CaseId && item.EventType == "audit_custody_failed");
        Assert.Equal(editing.Version, failed.BeforeVersion);
        Assert.Equal(editing.Version, failed.AfterVersion);
    }

    /// <summary>
    /// Once the Audit exists its confirmed vehicle facts are the ones read,
    /// as the Case data read beside them is; the Inspection's stay its own.
    /// </summary>
    [Fact]
    public async Task VehicleEvidenceReadsTheAuditsConfirmedVehicleFacts()
    {
        await using var harness = await Harness.CreateAsync();
        await harness.ExecuteSqlAsync(
            $"UPDATE CaseDataFields SET ValueKind = 'confirmed', ConfirmedByActor = 'engineer', ConfirmedAtUtc = SYSDATETIMEOFFSET() WHERE WorkId = '{harness.CaseId:D}' AND FieldName = '{CaseDataFieldNames.VehicleRegistration}'");
        var result = await harness.CreateAudit.ExecuteAsync(await harness.RequestAsync("create-audit-vehicle"), default);
        await harness.ExecuteSqlAsync(
            $"UPDATE CaseDataFields SET Value = 'AU12DIT' WHERE WorkId = '{result.AuditWorkId:D}' AND FieldName = '{CaseDataFieldNames.VehicleRegistration}'");

        var evidence = await harness.Services.GetRequiredService<Pegasus.Core.Vehicle.IVehicleEvidenceQueries>()
            .GetAsync(harness.CaseId, default);

        Assert.Equal("AU12DIT", evidence?.Confirmed?.Registration?.Value);
    }

    /// <summary>
    /// Each work's report is assessed on that work's own Inspection date
    /// (issue #834): the Audit reads the date recorded on the Audit work, the
    /// Inspection keeps its own, and both print the one Case's received date.
    /// </summary>
    [Fact]
    public async Task AssessedDateReadsEachWorksOwnInspectionDate()
    {
        await using var harness = await Harness.CreateAsync();
        await using (var context = await harness.ContextAsync())
        {
            context.Set<CaseDataFieldEntity>().Add(new CaseDataFieldEntity
            {
                WorkId = harness.CaseId,
                FieldName = CaseDataFieldNames.InspectionDate,
                ValueKind = "confirmed",
                ValueType = "date",
                Value = "2031-05-20",
                SourceKind = "staff_correction",
                SourceIdentity = "create-audit-test",
                SourceLabel = "Staff",
                PolicyKey = "case-data",
                PolicyVersion = 1,
                ConfirmedByActor = "engineer",
                ConfirmedAtUtc = DateTimeOffset.UtcNow
            });
            await context.SaveChangesAsync();
        }
        var result = await harness.CreateAudit.ExecuteAsync(await harness.RequestAsync("create-audit-inspection-date"), default);
        await harness.ExecuteSqlAsync(
            $"UPDATE CaseDataFields SET Value = '2031-06-02' WHERE WorkId = '{result.AuditWorkId:D}' AND FieldName = '{CaseDataFieldNames.InspectionDate}'");

        var source = new EfAssessmentWorkspaceSource(
            harness.Services.GetRequiredService<IDbContextFactory<PegasusDbContext>>());
        var audit = Assert.IsType<AssessmentWorkspace>(
            await source.GetAsync(harness.CaseId, CaseWorkSelector.Current)).Assessment.CaseOwned;
        var inspection = Assert.IsType<AssessmentWorkspace>(
            await source.GetAsync(harness.CaseId, CaseWorkSelector.Primary)).Assessment.CaseOwned;

        Assert.Equal(new DateOnly(2031, 6, 2), audit.InspectionDate);
        Assert.Equal(new DateOnly(2031, 5, 20), inspection.InspectionDate);
        Assert.Equal(inspection.ReceivedDate, audit.ReceivedDate);
    }

    private static async Task AssertTheAuditIsAFullCopyAsync(PegasusDbContext context, Harness harness, Guid auditWorkId)
    {
        var sourceSnapshot = await context.CaseDataSnapshots.AsNoTracking()
            .Include(item => item.Fields)
            .SingleAsync(item => item.WorkId == harness.CaseId);
        var auditSnapshot = await context.CaseDataSnapshots.AsNoTracking()
            .Include(item => item.Fields)
            .SingleAsync(item => item.WorkId == auditWorkId);
        Assert.Equal("Audit contact", auditSnapshot.ClaimSourceOverrideContactName);
        Assert.Equal("0113 999 0014", auditSnapshot.ClaimSourceOverrideContactTelephone);
        Assert.Equal("audit-contact@example.test", auditSnapshot.ClaimSourceOverrideContactEmailAddress);
        Assert.Equal(sourceSnapshot.CompletenessPolicyKey, auditSnapshot.CompletenessPolicyKey);
        Assert.Equal(sourceSnapshot.AcceptedAtUtc, auditSnapshot.AcceptedAtUtc);
        Assert.Equal(
            sourceSnapshot.Fields.OrderBy(item => item.FieldName).ThenBy(item => item.ValueKind)
                .Select(item => (item.FieldName, item.ValueKind, item.Value, item.ConfirmedByActor, item.ConfirmedAtUtc)),
            auditSnapshot.Fields.OrderBy(item => item.FieldName).ThenBy(item => item.ValueKind)
                .Select(item => (item.FieldName, item.ValueKind, item.Value, item.ConfirmedByActor, item.ConfirmedAtUtc)));

        var auditFields = await context.CaseAssessmentFields.AsNoTracking()
            .Where(item => item.WorkId == auditWorkId)
            .ToListAsync();
        var fee = Assert.Single(auditFields);
        Assert.Equal("assessment.fee", fee.FieldPath);
        Assert.Equal("150.00", fee.Value);
        Assert.Equal(nameof(ActorKind.Staff), fee.RecordedByKind);

        var sourceSpecifications = await context.CaseRepairSpecifications.AsNoTracking()
            .Include(item => item.Lines)
            .Where(item => item.WorkId == harness.CaseId)
            .ToListAsync();
        var auditSpecifications = await context.CaseRepairSpecifications.AsNoTracking()
            .Include(item => item.Lines)
            .Where(item => item.WorkId == auditWorkId)
            .ToListAsync();
        Assert.Equal(CopiedSpecificationVersions, auditSpecifications.Select(item => item.Version).Order());
        Assert.Empty(auditSpecifications.Select(item => item.Id).Intersect(sourceSpecifications.Select(item => item.Id)));
        var earlier = Assert.Single(auditSpecifications, item => item.Version == 1);
        var current = Assert.Single(auditSpecifications, item => item.Version == 2);
        var draft = Assert.Single(auditSpecifications, item => item.Version == 4);
        Assert.False(earlier.IsCurrent);
        Assert.Equal(nameof(RepairSpecificationState.Draft), earlier.State);
        // A supplementary names a frozen version, which the Audit does not copy (v38 P3).
        Assert.Null(draft.SupplementaryOfSnapshotId);
        Assert.Null(draft.SupplementaryReason);
        Assert.Null(draft.SupplementaryStatement);
        // The Current choice is copied with the estimates: one Current Draft.
        Assert.True(current.IsCurrent);
        Assert.Equal(nameof(RepairSpecificationState.Draft), current.State);
        Assert.Single(auditSpecifications, item => item.IsCurrent);
        Assert.Equal(harness.AiJobId, current.AiJobId);
        Assert.Equal("specification-2", current.CreationOperationKey);
        // The Audit's copy belongs to the same Glass's estimate (operator, 6 October 2026).
        Assert.Equal("33584499", current.GlassVehicleId);
        Assert.Equal("1954488", current.GlassEstimateId);
        Assert.Equal("10203040", current.GlassNatCode);
        Assert.False(current.GlassPlaceholder);
        Assert.Equal("AB12CDE", current.GlassRegistration);
        Assert.Equal(33000, current.GlassMileageMiles);
        Assert.Null(earlier.GlassVehicleId);
        var sourceLine = Assert.Single(sourceSpecifications.Single(item => item.Version == 2).Lines);
        var line = Assert.Single(current.Lines);
        Assert.NotEqual(sourceLine.Id, line.Id);
        Assert.Equal(auditWorkId, line.WorkId);
        Assert.Equal(current.Id, line.RepairSpecificationId);
        Assert.Equal(sourceLine.Materials, line.Materials);
        Assert.Equal(sourceLine.OriginalValuesJson, line.OriginalValuesJson);
        Assert.Equal(sourceLine.SourceDocumentIdentity, line.SourceDocumentIdentity);
        Assert.Equal(sourceLine.SourceRowIdentity, line.SourceRowIdentity);
        Assert.Equal(sourceLine.AmendedBy, line.AmendedBy);
        Assert.Equal(sourceLine.AmendedAtUtc, line.AmendedAtUtc);
        Assert.Equal(sourceLine.Price, line.Price);

        Assert.False(await context.CaseRepairSpecificationSnapshots.AnyAsync(item => item.WorkId == auditWorkId));

        var guide = await context.CaseValuations.AsNoTracking().SingleAsync(item => item.WorkId == auditWorkId);
        Assert.NotEqual(harness.GuideValuationId, guide.Id);
        Assert.Equal(12500m, guide.RetailValue);
        Assert.Equal(harness.GuideStampUtc, guide.RecordedAtUtc);

        var applied = await context.Set<AppliedValuationSnapshotEntity>().AsNoTracking()
            .SingleAsync(item => item.WorkId == auditWorkId);
        Assert.NotEqual(harness.AppliedValuationId, applied.Id);
        Assert.Contains(guide.Id.ToString("D"), applied.SnapshotJson, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(harness.GuideValuationId.ToString("D"), applied.SnapshotJson, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(
            EfValuationStore.AppliedSnapshotHash(
                harness.CaseId, 3L, guide.Id, harness.GuideStampUtc, SeededCalculation, 12000m, "Adopted the guide figures"),
            applied.SnapshotHash);
        Assert.Equal(12000m, applied.AcceptedEngineerValue);
        // The copy carries the calculation rows the reads use, re-pointed at the
        // copied guide card like the JSON.
        var calculation = await context.Set<AppliedValuationCalculationEntity>().AsNoTracking()
            .SingleAsync(item => item.SnapshotId == applied.Id);
        Assert.Equal(guide.Id, calculation.GuideValuationId);
        Assert.Equal(3L, calculation.CaseVersion);
        Assert.Equal(12500m, calculation.GuideRetailValue);
        Assert.Equal(12000m, calculation.Proposal);
        Assert.Empty(await context.Set<AppliedValuationAdditionEntity>().AsNoTracking()
            .Where(item => item.SnapshotId == applied.Id).ToListAsync());

        var wording = await context.CaseReportWordings.AsNoTracking().SingleAsync(item => item.WorkId == auditWorkId);
        Assert.Equal("summary", wording.BlockKey);
        Assert.Equal("The Engineer's own summary.", wording.Text);
    }

    /// <summary>The report send of the work that <see cref="Evidence"/>'s Sent item of this suffix proves.</summary>
    private static async Task SeedReportSendAsync(Harness harness, string suffix, Guid workId)
    {
        var now = DateTimeOffset.UtcNow;
        var generationId = Guid.NewGuid();
        var operationId = Guid.NewGuid();
        await using var context = await harness.ContextAsync();
        context.Set<CaseReportGenerationEntity>().Add(new()
        {
            Id = generationId,
            CaseId = harness.CaseId,
            WorkId = workId,
            CaseVersion = 1,
            SnapshotHash = new string('d', 64),
            SnapshotJson = ReportGenerationSnapshotFixture.Json(harness.CaseId, $"send-{generationId:N}"),
            TemplateVersion = "test",
            RendererVersion = "test",
            State = nameof(CaseReportGenerationState.Confirmed),
            GeneratedAtUtc = now,
            Version = 1
        });
        context.Set<StaffMailSendOperationEntity>().Add(new()
        {
            Id = operationId,
            ActorSubjectId = harness.Actor.SubjectId,
            MailboxId = await context.ApprovedMailboxes
                .Where(item => item.Address == Harness.ApprovedMailboxAddress)
                .Select(item => item.Id)
                .SingleAsync(),
            MailboxGeneration = 1,
            OperationKey = $"send-report-{operationId:N}",
            PayloadHash = new string('d', 64),
            Purpose = StaffMailPurpose.CaseReport,
            ContextId = generationId,
            ContextVersion = 1,
            ComposeMode = StaffMailComposeMode.New,
            RecipientsJson = """{"To":[],"Cc":[]}""",
            Subject = "Report",
            Body = "Please see attached.",
            AttachmentsJson = "[]",
            State = StaffMailState.Sent,
            AttemptStage = StaffMailAttemptStage.ObserveSent,
            CorrelationMarker = $"marker-{operationId:N}",
            CreatedAtUtc = now,
            RequestedAtUtc = now,
            ObservedSentImmutableMessageId = $"immutable-item-{suffix}",
            ProviderSentAtUtc = now,
            ObservedSentAtUtc = now,
            Version = 3,
            ConcurrencyToken = Guid.NewGuid()
        });
        await context.SaveChangesAsync();
    }

    private static RetainApprovedMailboxReportSentEvidenceRequest Evidence(
        string suffix,
        DateTimeOffset sentAtUtc,
        DateTimeOffset discoveredAtUtc) => new(
            Guid.NewGuid(),
            Harness.ApprovedMailboxAddress,
            $"sent-folder-{suffix}",
            $"immutable-item-{suffix}",
            $"internet-message-{suffix}",
            $"conversation-{suffix}",
            $"reply-chain-{suffix}",
            $"source-occurrence-{suffix}",
            new string('a', 64),
            new string('b', 64),
            sentAtUtc,
            discoveredAtUtc,
            ActionActor.SystemWorker("approved-mailbox-evidence-ingestion"),
            $"retain-{suffix}");

    private sealed class RecordingPublisher : ICommittedExternalWorkPublisher
    {
        public List<Guid> Published { get; } = [];

        public Task PublishAsync(Guid workItemId, CancellationToken cancellationToken)
        {
            Published.Add(workItemId);
            return Task.CompletedTask;
        }
    }

    private sealed class RefusingReportGenerator : IGenerateCaseReport
    {
        public Task<CaseReportGenerationResult> ExecuteAsync(GenerateCaseReportRequest request, CancellationToken cancellationToken) =>
            Task.FromResult(new CaseReportGenerationResult(CaseReportGenerationOutcome.NotReady, null, []));
    }

    /// <summary>The Case folder already exists; the Audit's a. folder is made inside it, or the adapter fails.</summary>
    private sealed class AuditFolderCustody(bool fails = false) : ICaseCustody
    {
        public Task<CaseCustodyRoot> CreateCaseRootAsync(
            Guid caseId, string caseReference, string creationOwnerToken, string operationKey,
            CancellationToken cancellationToken) =>
            throw new NotSupportedException("The Case folder already exists.");

        public Task<CaseCustodyRoot> GetExistingCaseRootAsync(
            Guid caseId,
            string caseReference,
            CancellationToken cancellationToken) => Task.FromResult(
                new CaseCustodyRoot(caseId, $"case-{caseReference}", caseReference));

        public Task<CustodyDocumentVersion> RetainAcceptedIntakeSourceAsync(
            CaseCustodyRoot root, IntakeSourceCustodyReference source, string operationKey,
            CancellationToken cancellationToken) =>
            throw new NotSupportedException("An Audit folder retains no intake source.");

        public Task<string> CreateAuditReferenceFolderAsync(
            CaseCustodyRoot root, string auditReference, string creationOwnerToken, string operationKey,
            CancellationToken cancellationToken) => fails
                ? throw new HttpRequestException("Fixture adapter failure.")
                : Task.FromResult($"{root.RemoteId}/{auditReference}");
    }

    private sealed class Harness : IAsyncDisposable
    {
        public const string ApprovedMailboxIdentity = "instructions";
        public const string ApprovedMailboxAddress = "instructions@collisionengineers.co.uk";

        private readonly LocalDbTestDatabase database;
        private readonly AsyncServiceScope scope;

        private Harness(LocalDbTestDatabase database, AsyncServiceScope scope, Seed seed)
        {
            this.database = database;
            this.scope = scope;
            CaseId = seed.CaseId;
            EngineerId = seed.EngineerId;
            EngineerUserName = seed.EngineerUserName;
            ApprovalId = seed.ApprovalId;
            EvidenceId = seed.EvidenceId;
            GuideValuationId = seed.GuideValuationId;
            AppliedValuationId = seed.AppliedValuationId;
            GuideStampUtc = seed.GuideStampUtc;
            AiJobId = seed.AiJobId;
            Actor = ActionActor.Staff(seed.EngineerId, [StaffRole.Engineer]);
            var services = scope.ServiceProvider;
            Workflows = services.GetRequiredService<ICaseWorkflowStore>();
            Leases = services.GetRequiredService<ILeaseCaseForEdit>();
            CreateAudit = new Pegasus.Core.Lifecycle.CreateAudit(
                services.GetRequiredService<ICreateAuditStore>(),
                Publisher,
                services.GetRequiredService<CaseReportActs>());
        }

        public Guid CaseId { get; }
        public Guid EngineerId { get; }
        public string EngineerUserName { get; }
        public Guid ApprovalId { get; }
        public Guid EvidenceId { get; }
        public Guid GuideValuationId { get; }
        public Guid AppliedValuationId { get; }
        public DateTimeOffset GuideStampUtc { get; }
        public Guid AiJobId { get; }
        public ActionActor Actor { get; }
        public IServiceProvider Services => scope.ServiceProvider;
        public ICaseWorkflowStore Workflows { get; }
        public ILeaseCaseForEdit Leases { get; }
        public RecordingPublisher Publisher { get; } = new();
        public CreateAudit CreateAudit { get; }

        public Task<PegasusDbContext> ContextAsync() => database.CreateContextAsync();

        public Task ExecuteSqlAsync(string sql) => database.ExecuteAsync(sql);

        /// <summary>The Case names a Claim Source holding this Audit reports setting.</summary>
        public async Task NameClaimSourceAsync(string name, string setting)
        {
            var organizationId = Guid.NewGuid();
            await ExecuteSqlAsync(
                $"INSERT INTO Organizations (Role, Id, Name, Version, AuditReports) VALUES (N'claim_source', '{organizationId:D}', N'{name}', 0, N'{setting}')");
            await using var context = await ContextAsync();
            var snapshot = await context.CaseDataSnapshots.Include(item => item.Fields)
                .SingleAsync(item => item.WorkId == CaseId);
            snapshot.Fields.Add(Field(
                snapshot, CaseId, CaseDataFieldNames.ClaimSourceId, "confirmed", organizationId.ToString("D"),
                EngineerId.ToString("D"), DateTimeOffset.UtcNow));
            await context.SaveChangesAsync();
        }

        /// <summary>Adds an intake Claim Source fact backed by a withholding Claim Source.</summary>
        public async Task AddClaimSourceFactAsync(string name, string setting)
        {
            var organizationId = Guid.NewGuid();
            await ExecuteSqlAsync(
                $"INSERT INTO Organizations (Role, Id, Name, Version, AuditReports) VALUES (N'claim_source', '{organizationId:D}', N'{name}', 0, N'{setting}')");
            await using var context = await ContextAsync();
            var snapshot = await context.CaseDataSnapshots.Include(item => item.Fields)
                .SingleAsync(item => item.WorkId == CaseId);
            snapshot.Fields.Add(new CaseDataFieldEntity
            {
                WorkId = CaseId,
                Snapshot = snapshot,
                FieldName = CaseDataFieldNames.ClaimSourceId,
                ValueKind = CaseDataCodes.Fact,
                ValueType = CaseDataCodes.Text,
                Value = organizationId.ToString("D"),
                SourceKind = CaseDataCodes.IntakeEvidence,
                SourceIdentity = "test-claim-source",
                SourceLabel = "instruction.pdf",
                PolicyKey = "qdos-instruction",
                PolicyVersion = 1
            });
            await context.SaveChangesAsync();
        }

        /// <summary>Adds a staff-cleared Confirmed Claim Source row.</summary>
        public async Task AddClearedClaimSourceAsync()
        {
            await using var context = await ContextAsync();
            var snapshot = await context.CaseDataSnapshots.Include(item => item.Fields)
                .SingleAsync(item => item.WorkId == CaseId);
            snapshot.Fields.Add(Field(
                snapshot,
                CaseId,
                CaseDataFieldNames.ClaimSourceId,
                CaseDataCodes.Confirmed,
                CaseDataFieldValues.ClearedValue,
                EngineerId.ToString("D"),
                DateTimeOffset.UtcNow));
            await context.SaveChangesAsync();
        }

        /// <summary>Adds the instruction's read-only third-party insurer fact to the seeded Inspection.</summary>
        public async Task AddThirdPartyInsurerAsync(string insurer)
        {
            await using var context = await ContextAsync();
            var snapshot = await context.CaseDataSnapshots.Include(item => item.Fields)
                .SingleAsync(item => item.WorkId == CaseId);
            snapshot.Fields.Add(new CaseDataFieldEntity
            {
                WorkId = CaseId,
                Snapshot = snapshot,
                FieldName = CaseDataFieldNames.ThirdPartyInsurer,
                ValueKind = CaseDataCodes.Fact,
                ValueType = CaseDataCodes.Text,
                Value = insurer,
                SourceKind = CaseDataCodes.IntakeEvidence,
                SourceIdentity = "test-third-party-insurer",
                SourceLabel = "instruction.pdf",
                PolicyKey = "qdos-instruction",
                PolicyVersion = 1
            });
            await context.SaveChangesAsync();
        }

        /// <summary>Adds assessment fields to the Inspection's work, as its Engineer recorded them.</summary>
        public async Task AddAssessmentFieldsAsync(params (string Path, string Value)[] fields)
        {
            await using var context = await database.CreateContextAsync();
            foreach (var (path, value) in fields)
            {
                context.CaseAssessmentFields.Add(new CaseAssessmentFieldEntity
                {
                    WorkId = CaseId,
                    FieldPath = path,
                    Value = value,
                    RecordedByKind = nameof(ActorKind.Staff),
                    RecordedBy = EngineerId.ToString("D"),
                    RecordedAtUtc = DateTimeOffset.UtcNow.AddDays(-4)
                });
            }

            await context.SaveChangesAsync();
        }

        public async Task SetEngineerEnabledAsync(bool isEnabled)
        {
            await using var context = await ContextAsync();
            var engineer = await context.Users.SingleAsync(item => item.Id == EngineerId);
            engineer.IsEnabled = isEnabled;
            await context.SaveChangesAsync();
        }

        /// <summary>Converts the seeded Case into a standalone Audit of the named seeded Principal.</summary>
        public async Task ConvertToStandaloneAuditAsync(
            string principalCode,
            string reference,
            AuditWorkflowKind auditWorkflow = AuditWorkflowKind.OriginalEngineerReport)
        {
            await using var context = await ContextAsync();
            var principal = await context.Principals.SingleAsync(item => item.Code == principalCode);
            var caseEntity = await context.Cases.SingleAsync(item => item.Id == CaseId);
            caseEntity.PrincipalId = principal.Id;
            caseEntity.SequenceLineageId = principal.SequenceLineageId;
            caseEntity.Reference = reference;
            caseEntity.AuditReference = null;
            caseEntity.Type = CaseTypeCodes.Audit;
            caseEntity.AuditWorkflow = PrincipalAuditWorkflowPolicy.ToCode(auditWorkflow);
            await context.SaveChangesAsync();
        }

        /// <summary>A second active Principal, so Correct principal has somewhere to go.</summary>
        public async Task SeedPrincipalAsync(string code)
        {
            var organizationId = Guid.NewGuid();
            var lineageId = Guid.NewGuid();
            await ExecuteSqlAsync(
                $"INSERT INTO Organizations (Role, Id, Name, Version) VALUES (N'principal', '{organizationId:D}', N'{code} provider', 0)");
            await ExecuteSqlAsync(
                $"INSERT INTO PrincipalSequenceLineages (Id, CreatedAtUtc) VALUES ('{lineageId:D}', '2026-01-01 00:00:00 +00:00')");
            await ExecuteSqlAsync(
                $"INSERT INTO Principals (Id, OrganizationId, Code, SequenceLineageId, PredecessorId, SuccessorId, IsActive, Version) VALUES ('{Guid.NewGuid():D}', '{organizationId:D}', N'{code}', '{lineageId:D}', NULL, NULL, 1, 0)");
        }

        public async Task<UndoAuditRequest> UndoRequestAsync(Guid workId, string operationKey)
        {
            var (version, token) = await ClaimAsync(operationKey);
            return new(CaseId, version, Actor, operationKey, "Created in error", token, workId);
        }

        public async Task<CreateAuditRequest> RequestAsync(string operationKey)
        {
            var (version, token) = await ClaimAsync(operationKey);
            return new(CaseId, version, Actor, operationKey, token);
        }

        /// <summary>
        /// The seeded Case before its Inspection report was sent: With Engineer,
        /// no Sent evidence, and the Report preparation event an exact Sent item
        /// must follow.
        /// </summary>
        public async Task ResetToReportPreparationAsync(DateTimeOffset enteredAtUtc)
        {
            await ExecuteSqlAsync(
                $"UPDATE CaseWorkflows SET State = 'ReportPreparation', ReportSentEvidenceId = NULL WHERE CaseId = '{CaseId:D}'");
            await ExecuteSqlAsync(
                "INSERT INTO CaseWorkflowEvents (Id, CaseId, EventType, OperationKey, RequestHash, ActorKind, ActorSubjectId, ActorRolesJson, Reason, OccurredAtUtc, BeforeVersion, AfterVersion, ResultJson) VALUES ("
                + $"'{Guid.NewGuid():D}', '{CaseId:D}', N'state_ReportPreparation', N'seed-report-preparation', N'{new string('0', 64)}', "
                + $"N'Staff', N'{EngineerId:D}', N'[\"Engineer\"]', NULL, '{enteredAtUtc:O}', 4, 5, NULL)");
        }

        public async Task<LinkReportEvidenceRequest> LinkRequestAsync(string operationKey, Guid evidenceId)
        {
            var (version, token) = await ClaimAsync(operationKey);
            return new(CaseId, version, Actor, operationKey, "The Audit report was sent", token, evidenceId);
        }

        /// <summary>A fresh lease at the current version; a refused command leaves the last one held.</summary>
        public async Task<(long Version, string Token)> ClaimAsync(string operationKey)
        {
            var workflow = await Workflows.GetAsync(CaseId, default)
                ?? throw new InvalidOperationException("The seeded Case has no workflow.");
            var lease = await Leases.ClaimAsync(
                new ClaimCaseEditLeaseRequest(CaseId, workflow.Version, Actor, $"claim-{operationKey}") { TakeOver = true },
                default);
            return (workflow.Version, lease.Token);
        }

        /// <summary>The workflow version and its edit lease, read as one value to compare.</summary>
        public async Task<(long Version, string? LeaseTokenHash, string? LeaseHolder, DateTimeOffset? LeaseExpiresAtUtc)> ReadEditAsync()
        {
            await using var context = await ContextAsync();
            var workflow = await context.CaseWorkflows.AsNoTracking().SingleAsync(item => item.CaseId == CaseId);
            return (workflow.Version, workflow.EditLeaseTokenHash, workflow.EditLeaseHolder, workflow.EditLeaseExpiresAtUtc);
        }

        public async Task<Guid> AuditWorkIdAsync()
        {
            await using var context = await database.CreateContextAsync();
            return await context.CaseWorks.AsNoTracking()
                .Where(item => item.CaseId == CaseId && item.Kind == CaseWorkKinds.Audit)
                .Select(item => item.Id)
                .SingleAsync();
        }

        public async Task<Guid> AuditCustodyWorkIdAsync()
        {
            await using var context = await ContextAsync();
            return await context.ExternalWorkItems.AsNoTracking()
                .Where(item => item.CaseId == CaseId && item.Kind == ExternalWorkKinds.CreateAuditReferenceCustody)
                .Select(item => item.Id)
                .SingleAsync();
        }

        /// <summary>The real custody processor over this database, behind the given adapter.</summary>
        public EfQueuedCustodyProcessor CustodyProcessor(ICaseCustody custody) => new(
            Services.GetRequiredService<IDbContextFactory<PegasusDbContext>>(),
            Services.GetRequiredService<IExternalWorkStore>(),
            custody,
            Services.GetRequiredService<TimeProvider>());

        public async Task AssertNoAuditAsync()
        {
            await using var context = await ContextAsync();
            Assert.Equal(1, await context.CaseWorks.CountAsync(item => item.CaseId == CaseId));
            Assert.False(await context.ExternalWorkItems.AnyAsync(item => item.CaseId == CaseId
                && item.Kind == ExternalWorkKinds.CreateAuditReferenceCustody));
            Assert.Null(await context.Cases.Where(item => item.Id == CaseId)
                .Select(item => item.AuditReference)
                .SingleAsync());
        }

        private string? ArtifactRoot { get; init; }

        public async ValueTask DisposeAsync()
        {
            await scope.DisposeAsync();
            await database.DisposeAsync();
            if (ArtifactRoot is not null && Directory.Exists(ArtifactRoot))
            {
                Directory.Delete(ArtifactRoot, recursive: true);
            }
        }

        /// <summary>
        /// <paramref name="withDocumentStorage"/> composes the document custody
        /// surface (Mark as original report) over a local artifact root that
        /// the harness removes when it is disposed.
        /// </summary>
        public static async Task<Harness> CreateAsync(bool withDocumentStorage = false)
        {
            var artifactRoot = withDocumentStorage
                ? Path.Combine(Path.GetTempPath(), "Pegasus.IntegrationTests", Guid.NewGuid().ToString("N"))
                : null;
            var database = await LocalDbTestDatabase.CreateAsync(
                localArtifactRootFactory: artifactRoot is null ? null : _ => artifactRoot,
                configureServices: services =>
                {
                    services.AddScoped<IGenerateCaseReport, RefusingReportGenerator>();
                    services.AddScoped<CaseReportActs>();
                    services.AddScoped<ICreateAudit, Pegasus.Core.Lifecycle.CreateAudit>();
                    services.AddScoped<UndoAudit>();
                });
            try
            {
                var seed = await SeedAsync(database);
                return new(database, database.CreateAsyncScope(), seed) { ArtifactRoot = artifactRoot };
            }
            catch
            {
                await database.DisposeAsync();
                throw;
            }
        }

        private static async Task<Seed> SeedAsync(LocalDbTestDatabase database)
        {
            var now = DateTimeOffset.UtcNow;
            var caseId = Guid.NewGuid();
            var engineerId = Guid.NewGuid();
            var engineerUserName = $"create-audit-{engineerId:N}";
            var approvalId = Guid.NewGuid();
            var evidenceId = Guid.NewGuid();
            var guideValuationId = Guid.NewGuid();
            var appliedValuationId = Guid.NewGuid();
            var guideStampUtc = new DateTimeOffset(2031, 5, 1, 9, 0, 0, TimeSpan.Zero);
            var aiJobId = Guid.NewGuid();

            await using (var context = await database.CreateContextAsync())
            {
                var principal = await SeededPrincipals.QdosAsync(context);
                var engineerRoleId = await context.Roles
                    .Where(role => role.NormalizedName == "ENGINEER")
                    .Select(role => role.Id)
                    .SingleAsync();
                context.Users.Add(new PegasusIdentityUser
                {
                    Id = engineerId,
                    UserName = engineerUserName,
                    NormalizedUserName = engineerUserName.ToUpperInvariant(),
                    IsEnabled = true,
                    MustChangePassword = false,
                    SecurityStamp = Guid.NewGuid().ToString("N"),
                    ConcurrencyStamp = Guid.NewGuid().ToString("N")
                });
                context.UserRoles.Add(new IdentityUserRole<Guid> { UserId = engineerId, RoleId = engineerRoleId });
                var mailbox = (await context.ApprovedMailboxes.FindAsync(
                    await TestMailboxId.EnsureApprovedAsync(
                        context, ApprovedMailboxIdentity, ApprovedMailboxAddress, now.AddDays(-30))))!;
                mailbox.AllowOutgoing = true;
                mailbox.SentFolderIdentity = "sent-items";
                mailbox.Version = 2;

                var caseEntity = new CaseEntity
                {
                    Id = caseId,
                    PrincipalId = principal.Id,
                    SequenceLineageId = principal.SequenceLineageId,
                    Year = 2031,
                    Sequence = 7,
                    Reference = Reference,
                    Type = "inspection_and_audit",
                    InitialState = "review",
                    CustodyState = "confirmed",
                    CustodyRootRemoteId = "case-root",
                    CustodyConfirmedAtUtc = now.AddDays(-9),
                    InstructionComplete = true,
                    ImagesComplete = true,
                    CreatedAtUtc = now.AddDays(-10),
                    ConcurrencyToken = Guid.NewGuid()
                };
                context.Cases.Add(caseEntity);
                context.CaseReportApprovals.Add(new CaseReportApprovalEntity
                {
                    Id = approvalId,
                    CaseId = caseId,
                    ArtifactIdentity = $"artifact-{approvalId:N}",
                    ArtifactSha256 = new string('c', 64),
                    ApprovedByKind = nameof(ActorKind.Staff),
                    ApprovedBySubjectId = engineerId.ToString("D"),
                    ApprovedByRolesJson = JsonSerializer.Serialize(new[] { StaffRole.Engineer }),
                    ApprovedAtUtc = now.AddDays(-3)
                });
                context.CaseReportSentEvidence.Add(new CaseReportSentEvidenceEntity
                {
                    Id = evidenceId,
                    CaseId = caseId,
                    MailboxIdentity = ApprovedMailboxAddress,
                    SentFolderIdentity = "sent-items",
                    ImmutableItemIdentity = $"inspection-item-{evidenceId:N}",
                    InternetMessageIdentity = $"inspection-message-{evidenceId:N}",
                    ConversationIdentity = $"inspection-conversation-{evidenceId:N}",
                    ReplyChainIdentity = $"inspection-reply-chain-{evidenceId:N}",
                    SourceOccurrenceIdentity = $"inspection-occurrence-{evidenceId:N}",
                    SourceSha256 = new string('d', 64),
                    MimeSha256 = new string('e', 64),
                    SentAtUtc = now.AddDays(-2),
                    DiscoveredAtUtc = now.AddDays(-2),
                    DiscoveredByKind = nameof(ActorKind.SystemWorker),
                    DiscoveredBySubjectId = "approved-mailbox-evidence-ingestion",
                    RetentionOperationKey = $"retain-inspection-{evidenceId:N}",
                    RetentionRequestHash = new string('f', 64),
                    LinkedAtUtc = now.AddDays(-2),
                    LinkedByKind = nameof(ActorKind.SystemWorker),
                    LinkedBySubjectId = "approved-mailbox-sent-poll",
                    LinkedByRolesJson = "[]"
                });
                context.CaseWorkflows.Add(new CaseWorkflowEntity
                {
                    CaseId = caseId,
                    Case = caseEntity,
                    State = nameof(CaseLifecycleState.ReportSent),
                    StateEnteredAtUtc = now.AddDays(-2),
                    AssignedEngineerId = engineerId,
                    SignOffEngineerId = engineerId,
                    ReportApprovalId = approvalId,
                    ReportSentEvidenceId = evidenceId,
                    Version = 5,
                    ConcurrencyToken = Guid.NewGuid()
                });
                await context.SaveChangesAsync();
            }

            await using (var context = await database.CreateContextAsync())
            {
                SeedInspectionData(context, caseId, engineerId.ToString("D"), now);
                SeedSpecifications(context, caseId, aiJobId, now);
                context.CaseValuations.Add(new CaseValuationEntity
                {
                    Id = guideValuationId,
                    WorkId = caseId,
                    Source = nameof(ValuationSource.Glasses),
                    Date = new DateOnly(2031, 5, 1),
                    Time = new TimeOnly(9, 0),
                    GuideMonth = new DateOnly(2031, 5, 1),
                    Mileage = 42000,
                    RetailValue = 12500m,
                    TradeValue = 11000m,
                    RecordedBy = engineerId.ToString("D"),
                    RecordedAtUtc = guideStampUtc
                });
                // A frozen calculation adopted from the guide card; the copy
                // re-points it and rehashes it from its own proposal.
                var snapshotJson = JsonSerializer.Serialize(
                    new { caseVersion = 3L, guideValuationId, guideValuationStampUtc = guideStampUtc, calculation = SeededCalculation },
                    WebJson);
                context.Set<AppliedValuationSnapshotEntity>().Add(new AppliedValuationSnapshotEntity
                {
                    Id = appliedValuationId,
                    WorkId = caseId,
                    SnapshotJson = snapshotJson,
                    CalculationPolicyVersion = "valuation-calculation/v1",
                    GeneratedByKind = nameof(ActorKind.Staff),
                    GeneratedBySubjectId = engineerId.ToString("D"),
                    SnapshotHash = EfValuationStore.AppliedSnapshotHash(
                        caseId, 3L, guideValuationId, guideStampUtc, SeededCalculation, 12000m, "Adopted the guide figures"),
                    AcceptedEngineerValue = 12000m,
                    AcceptedBy = engineerId.ToString("D"),
                    AcceptedAtUtc = now.AddDays(-4),
                    Reason = "Adopted the guide figures",
                    PolicyVersion = "valuation/v1"
                });
                EfValuationStore.AddCalculationRows(
                    context,
                    appliedValuationId,
                    new(3L, guideValuationId, guideStampUtc, SeededCalculation));
                context.CaseReportWordings.Add(new CaseReportWordingEntity
                {
                    Id = Guid.NewGuid(),
                    WorkId = caseId,
                    BlockKey = "summary",
                    Title = "Summary",
                    Text = "The Engineer's own summary.",
                    Order = 1,
                    Included = true,
                    Manual = false,
                    UpdatedBy = engineerId.ToString("D"),
                    UpdatedAtUtc = now.AddDays(-4)
                });
                await context.SaveChangesAsync();
            }

            return new(
                caseId,
                engineerId,
                engineerUserName,
                approvalId,
                evidenceId,
                guideValuationId,
                appliedValuationId,
                guideStampUtc,
                aiJobId);
        }

        private static void SeedInspectionData(PegasusDbContext context, Guid caseId, string staff, DateTimeOffset now)
        {
            var snapshot = new CaseDataSnapshotEntity
            {
                WorkId = caseId,
                CompletenessPolicyKey = "case-completeness",
                CompletenessPolicyVersion = 1,
                CompletenessPolicySatisfied = true,
                AcceptedAtUtc = now.AddDays(-10),
                ClaimSourceOverrideContactName = "Audit contact",
                ClaimSourceOverrideContactTelephone = "0113 999 0014",
                ClaimSourceOverrideContactEmailAddress = "audit-contact@example.test"
            };
            snapshot.Fields.Add(Field(snapshot, caseId, CaseDataFieldNames.ClaimantName, "confirmed", "Jane Inspection", staff, now));
            snapshot.Fields.Add(Field(snapshot, caseId, CaseDataFieldNames.VehicleRegistration, "fact", "AB12CDE", null, now));
            context.CaseDataSnapshots.Add(snapshot);
            context.CaseAssessmentFields.Add(new CaseAssessmentFieldEntity
            {
                WorkId = caseId,
                FieldPath = "assessment.fee",
                Value = "150.00",
                RecordedByKind = "Staff",
                RecordedBy = staff,
                RecordedAtUtc = now.AddDays(-4)
            });
        }

        private static CaseDataFieldEntity Field(
            CaseDataSnapshotEntity snapshot,
            Guid caseId,
            string name,
            string valueKind,
            string value,
            string? confirmedBy,
            DateTimeOffset now) => new()
        {
            WorkId = caseId,
            Snapshot = snapshot,
            FieldName = name,
            ValueKind = valueKind,
            ValueType = "text",
            Value = value,
            SourceKind = "staff_correction",
            SourceIdentity = "create-audit-test",
            SourceLabel = "Staff",
            PolicyKey = "case-data",
            PolicyVersion = 1,
            ConfirmedByActor = confirmedBy,
            ConfirmedAtUtc = confirmedBy is null ? null : (DateTimeOffset?)now.AddDays(-5)
        };

        /// <summary>
        /// Three specifications: an earlier v1, the v2 in use and a draft v4
        /// supplementing v3, which was discarded and so deleted.
        /// </summary>
        private static void SeedSpecifications(PegasusDbContext context, Guid caseId, Guid aiJobId, DateTimeOffset now)
        {
            var earlier = Specification(caseId, 1, nameof(RepairSpecificationState.Draft), now);
            earlier.Lines.Add(Line(caseId, earlier.Id, now));
            var current = Specification(caseId, 2, nameof(RepairSpecificationState.Draft), now);
            current.IsCurrent = true;
            current.AiJobId = aiJobId;
            current.GlassVehicleId = "33584499";
            current.GlassEstimateId = "1954488";
            current.GlassNatCode = "10203040";
            current.GlassPlaceholder = false;
            current.GlassRegistration = "AB12CDE";
            current.GlassMileageMiles = 33000;
            current.Lines.Add(Line(caseId, current.Id, now));
            var discardedId = Guid.NewGuid();
            var draft = Specification(caseId, 4, nameof(RepairSpecificationState.Draft), now);
            draft.SupplementaryOfSnapshotId = discardedId;
            draft.SupplementaryReason = "additional";
            draft.SupplementaryStatement = "Further damage found.";
            context.CaseRepairSpecifications.AddRange(earlier, current, draft);
            context.CaseRepairSpecificationSnapshots.Add(new CaseRepairSpecificationSnapshotEntity
            {
                Id = Guid.NewGuid(),
                WorkId = caseId,
                SpecificationId = current.Id,
                Number = 1,
                Kind = nameof(RepairSpecificationSnapshotKind.Imported),
                Origin = "import",
                CreatedBy = "engineer",
                CreatedAtUtc = now.AddDays(-5),
                DetailsJson = "{}",
                LinesJson = "[]",
                SupplementaryJson = "{}",
                ContentHash = new string('9', 64),
                Gross = 480m,
                SentOnReport = false
            });
        }

        private static CaseRepairSpecificationEntity Specification(
            Guid caseId,
            int version,
            string state,
            DateTimeOffset now) => new()
        {
            Id = Guid.NewGuid(),
            WorkId = caseId,
            Version = version,
            State = state,
            SourceRoute = nameof(RepairSpecificationSourceRoute.Manual),
            CreatedBy = "engineer",
            CreationOperationKey = $"specification-{version}",
            CreatedAtUtc = now.AddDays(-7 + version),
            Name = $"Estimate {version}",
            VatPercent = 20m,
            LastOperationKey = $"specification-{version}"
        };

        private static CaseEstimateLineEntity Line(Guid caseId, Guid specificationId, DateTimeOffset now) => new()
        {
            Id = Guid.NewGuid(),
            WorkId = caseId,
            RepairSpecificationId = specificationId,
            Position = 1,
            LineType = "repair",
            Description = "Front bumper",
            WorkUnits = 10m,
            Quantity = 1,
            Price = 400m,
            RecordedByKind = "Staff",
            RecordedBy = "engineer",
            RecordedAtUtc = now.AddDays(-6),
            Materials = 80m,
            OriginalValuesJson = "{\"price\":380}",
            SourceDocumentIdentity = "estimate.pdf",
            SourceRowIdentity = "row-1",
            AmendedBy = "engineer",
            AmendedAtUtc = now.AddDays(-5)
        };

        private sealed record Seed(
            Guid CaseId,
            Guid EngineerId,
            string EngineerUserName,
            Guid ApprovalId,
            Guid EvidenceId,
            Guid GuideValuationId,
            Guid AppliedValuationId,
            DateTimeOffset GuideStampUtc,
            Guid AiJobId);
    }
}
