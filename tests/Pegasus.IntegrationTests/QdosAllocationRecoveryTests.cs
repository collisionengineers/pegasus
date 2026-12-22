using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Pegasus.Core.Cases;
using Pegasus.Core.Identity;
using Pegasus.Core.ImageIntake;
using Pegasus.Core.Intake;
using Pegasus.Core.Operations;
using Pegasus.Core.Triage;
using Pegasus.Core.Workflow;
using Pegasus.Infrastructure.Persistence;
using Pegasus.Web.Authentication;
using Pegasus.Web.Mcp;

namespace Pegasus.IntegrationTests;

[Trait("Category", "SqlServer")]
public sealed class QdosAllocationRecoveryTests
{
    [ReferencePackTheory]
    [InlineData("ALS")]
    [InlineData("YML")]
    [InlineData("FW")]
    [InlineData("SBL")]
    [Trait("Category", "Corpus")]
    public async Task GenuinePrincipalEmailsAllocateOnceAndAssociateRepeatedInstructions(string principalCode)
    {
        using var factory = new IntakeWebApplicationFactory("Development", true,
            useIntegrationTestAuthentication: true, initializeDevelopmentOffline: false);
        var fairway = Top15InstructionCorpusTests.Expectations.First(sample => sample.Profile == "FW");
        (string Principal, string Path, string Hash, int Images)[] originals =
        [
            ("ALS", Path.Combine(QdosCorpus.Root, "New Inspection Instruction.eml"), "46de51472636f9220cd77e2a96d9d9ff72ec95cac8b762fa0006138f4a452c30", 4),
            ("YML", Path.Combine(QdosCorpus.Root, "FW LETTER OF INSTRUCTION - HD4021.eml"), "0fc086bb3480a614f93b68efb555074d2fdc94b95ea8c5c77f629d05801759d3", 18),
            ("FW", Path.Combine(Top15InstructionCorpusTests.PackRoot(), fairway.PackRelativePath), fairway.Sha256, 0),
            ("SBL", Path.Combine(Top15InstructionCorpusTests.PackRoot(), "principal-docs/commercial/C.SBL26174/Engineer Instruction - SBL-B0711442.msg"), "853ad87368bfc718b7cf3aea7ecb6c35baedd83eb5d28bce05a606a9960778a9", 0)
        ];
        var original = originals.Single(item => item.Principal == principalCode);
        Top15InstructionCorpusTests.ExpectedIdentity? expectedIdentity = principalCode switch
        {
            "ALS" => new("Mr Martin Neilly", "160754", "K40NLY", new(2026, 7, 6)),
            "FW" => fairway.Identity,
            "SBL" => new("Mr Farzod Fazliddnov", "SBL-B0711442", "EY70LPO", new(2026, 7, 2)),
            _ => null
        };
        var expectedMake = principalCode switch { "ALS" => "Vauxhall", "FW" => "Toyota PRIUS", "SBL" => "MAN tgx 3", _ => null };
        var bytes = await File.ReadAllBytesAsync(original.Path);
        Assert.Equal(original.Hash, Convert.ToHexStringLower(SHA256.HashData(bytes)));
        await using var scope = factory.Services.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var clock = services.GetRequiredService<TimeProvider>();
        var workStore = new RetainingWorkStore(services.GetRequiredService<IIntakeWorkStore>(), factory.Services);
        var artifacts = services.GetRequiredService<IIntakeArtifactStore>();
        var receiver = new ReceiveIntake(artifacts, workStore, clock, new DiscardingCommittedWorkPublisher());
        var processor = CreateMailAssociationProcessor(services, workStore, artifacts,
            services.GetRequiredService<ProcessIntake>(),
            services.GetRequiredService<IAutomaticCaseAssociationStore>(),
            services.GetRequiredService<IAllocateIntake>(), clock,
            services.GetRequiredService<AssociateRetainedMailWithCase>());
        Guid? firstCase = null;
        for (var delivery = 0; delivery < 2; delivery++)
        {
            var source = new IntakeSource(Path.GetFileName(original.Path), Top15InstructionCorpusTests.MediaType(original.Path),
                bytes, clock.GetUtcNow(), "system-worker:approved-inbox-poller",
                new(IntakeSourceChannel.Mailbox, Guid.NewGuid().ToString("N")));
            var received = await receiver.ExecuteAsync(source, $"principal-original:{Guid.NewGuid():N}");
            var dispatch = Assert.IsType<IntakeWorkItem>(await workStore.ClaimDispatchAsync(
                received.StagedReceiptId, clock.GetUtcNow(), TimeSpan.FromMinutes(1), CancellationToken.None));
            await workStore.MarkDispatchedAsync(dispatch.Id, dispatch.LeaseToken!, clock.GetUtcNow(), CancellationToken.None);
            await processor.ExecuteAsync(received.StagedReceiptId);
            var evaluation = Assert.IsType<IntakeEvaluationRevision>(await workStore.GetCompletedEvaluationAsync(received.StagedReceiptId, CancellationToken.None));
            var receipt = Assert.IsType<IntakeReceipt>(await services.GetRequiredService<IIntakeReceiptQueries>().GetAsync(evaluation.ProcessedReceiptId, CancellationToken.None));
            var allocation = await services.GetRequiredService<IIntakeAllocationStore>()
                .GetCurrentAsync(receipt.Id, CancellationToken.None);
            Assert.True(receipt.MailRouteDecision?.SelectedRoute?.PrincipalCode == original.Principal,
                $"{original.Principal}, delivery {delivery + 1}: {receipt.MailRouteDecision?.Reason}");
            Assert.Equal(MailRouteDisposition.Accepted, receipt.MailRouteDecision!.Disposition);
            Assert.Equal(MailRouteKind.DirectPrincipal, receipt.MailRouteDecision.SelectedRoute!.Kind);
            Assert.Equal(original.Images, InstructionEvidenceImages.Select(receipt.AssetRecords).Count);
            if (expectedIdentity is null)
            {
                // HD4021 is current report correspondence, not the initial
                // instruction quoted two messages deep in its history.
                Assert.Equal("YML", original.Principal);
                Assert.Null(receipt.InstructionDraft);
                Assert.Equal(MailClassificationOutcome.Unclassified, receipt.MailClassificationDecision?.Outcome);
                Assert.Null(receipt.MailClassificationDecision?.CaseType);
                Assert.Equal(IntakeDecision.NeedsSorting, receipt.Decision);
                Assert.Null(receipt.CurrentCaseId);
                Assert.Null(allocation);
                await processor.ExecuteAsync(received.StagedReceiptId);
                Assert.Equal(0, await AllocationTestData.CountAsync(factory.Services, "Cases"));
                continue;
            }
            Assert.Equal(original.Principal, receipt.InstructionDraft?.SuggestedPrincipalCode);
            var draft = Assert.IsType<InstructionDraft>(receipt.InstructionDraft);
            Assert.Equal(expectedIdentity, new Top15InstructionCorpusTests.ExpectedIdentity(
                draft.ClaimantName, draft.ClaimNumber, draft.VehicleRegistration,
                draft.DateOfIncident));
            Assert.Equal(expectedMake, draft.VehicleMake);
            if (original.Principal == "ALS")
            {
                Assert.Equal("Mokka X Elite Nav Ecotec S/S", draft.VehicleModel);
                Assert.Equal("Kathleen Neilly", Assert.Single(receipt.Fields, field => field.Name == "Vehicle owner").SuggestedValue);
                Assert.DoesNotContain(receipt.Fields.Where(field => field.ToCaseDataFieldName() == CaseDataFieldNames.VehicleRegistration)
                    .SelectMany(field => field.Candidates), candidate => candidate.Value == "PX11OJA");
            }
            Assert.Equal(CaseType.Inspection, receipt.MailClassificationDecision?.CaseType);
            Assert.Equal(IntakeDecision.CaseCreated, receipt.Decision);

            Assert.True(receipt.CurrentCaseId.HasValue,
                $"{original.Principal}, {Path.GetFileName(original.Path)}, delivery {delivery + 1}: "
                + $"no Case; allocation {allocation?.Status}, {allocation?.FailureKind}, {allocation?.SafeReason}");
            var caseId = receipt.CurrentCaseId.Value;
            if (firstCase is null)
            {
                firstCase = caseId;
            }
            else
            {
                Assert.Equal(firstCase, caseId);
                Assert.Equal(CaseMatchOutcome.UniqueMatch, receipt.CaseMatchDecision?.Outcome);
            }
            await processor.ExecuteAsync(received.StagedReceiptId);
            Assert.Equal(1, await AllocationTestData.CountAsync(factory.Services, "Cases"));
            await using var context = await services.GetRequiredService<IDbContextFactory<PegasusDbContext>>().CreateDbContextAsync();
            var allocated = await context.Cases.Include(item => item.Principal).SingleAsync(item => item.Id == caseId);
            Assert.Equal(original.Principal, allocated.Principal.Code);
            Assert.Equal("inspection", allocated.Type);
            var hasImages = original.Images > 0;
            var accepted = await EfCaseDataStore.SnapshotQuery(context, tracking: false)
                .SingleAsync(item => item.WorkId == caseId);
            var complete = CaseInstructionCompleteness.Missing(accepted).Count == 0;
            Assert.Equal(complete, allocated.InstructionComplete);
            Assert.Equal(hasImages && complete ? "review" : "not_ready", allocated.InitialState);
            var workflow = await context.CaseWorkflows.SingleAsync(item => item.CaseId == caseId);
            Assert.Equal(hasImages && complete ? "Review" : "NotReady", workflow.State);
            Assert.Equal(hasImages, allocated.ImagesComplete);
            if (delivery == 0)
            {
                var snapshot = await context.CaseDataSnapshots.Include(item => item.Fields)
                    .SingleAsync(item => item.WorkId == caseId);
                var originSourceHash = snapshot.OriginSourceHash
                    ?? throw new InvalidOperationException("The receipt-backed Case has no source hash.");
                Assert.Equal(receipt.Id, snapshot.OriginIntakeReceiptId);
                Assert.Equal(Convert.FromHexString(original.Hash), Convert.FromHexString(originSourceHash));
                Assert.Equal(receipt.SourceHash, originSourceHash);
                Assert.Equal(receipt.ExtractionPolicyKey, snapshot.ExtractionPolicyKey);
                Assert.Equal(receipt.ExtractionPolicyVersion, snapshot.ExtractionPolicyVersion);
                AssertExtractedFact(CaseDataFieldNames.ClaimantName, expectedIdentity.ClaimantName);
                AssertExtractedFact(CaseDataFieldNames.ClaimNumber, expectedIdentity.ClaimNumber);
                AssertExtractedFact(CaseDataFieldNames.VehicleRegistration, expectedIdentity.VehicleRegistration);
                AssertExtractedFact(CaseDataFieldNames.VehicleMake, expectedMake);
                if (original.Principal == "ALS")
                    AssertExtractedFact(CaseDataFieldNames.VehicleModel, "Mokka X Elite Nav Ecotec S/S");
                AssertExtractedFact(CaseDataFieldNames.IncidentDate,
                    expectedIdentity.DateOfIncident?.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture));

                void AssertExtractedFact(string fieldName, string? expectedValue)
                {
                    if (string.IsNullOrWhiteSpace(expectedValue))
                    {
                        Assert.DoesNotContain(snapshot.Fields, field => field.FieldName == fieldName);
                        return;
                    }
                    var fact = Assert.Single(snapshot.Fields,
                        field => field.FieldName == fieldName && field.ValueKind == CaseDataCodes.Fact);
                    Assert.Equal(expectedValue, fact.Value);
                    Assert.Equal(CaseDataCodes.IntakeEvidence, fact.SourceKind);
                    Assert.Equal(receipt.Id.ToString("D"), fact.SourceIdentity);
                    Assert.Equal(receipt.ExtractionPolicyKey, fact.PolicyKey);
                    Assert.Equal(receipt.ExtractionPolicyVersion, fact.PolicyVersion);
                    var field = Assert.Single(receipt.Fields, field => field.ToCaseDataFieldName() == fieldName);
                    Assert.False(field.HasConflict);
                    Assert.Contains(field.Candidates,
                        candidate => fact.SourceLabel == $"{candidate.Source}:{candidate.SourceLabel}");
                    if (original.Principal == "ALS" && fieldName is CaseDataFieldNames.VehicleRegistration
                        or CaseDataFieldNames.VehicleMake or CaseDataFieldNames.VehicleModel)
                    {
                        var candidate = Assert.Single(field.Candidates);
                        Assert.Equal(IntakeLocatorKind.TableCell, candidate.Locator!.Kind);
                        Assert.Equal(2, candidate.Locator.Column);
                    }
                }
            }
        }

        if (original.Principal == "ALS")
        {
            var reader = services.GetRequiredService<IIntakeSourceReader>();
            var source = new IntakeSource(Path.GetFileName(original.Path), Top15InstructionCorpusTests.MediaType(original.Path),
                bytes, clock.GetUtcNow(), "system-worker:approved-inbox-poller",
                new(IntakeSourceChannel.Mailbox, "genuine-original-column-probe"));
            var read = await reader.ReadAsync(source, CancellationToken.None);
            var selected = services.GetRequiredService<InstructionExtractionPolicySelector>()
                .Select(read, InstructionDocumentSignature.InstructionRole);
            var withoutClient = read with
            {
                Content = selected.InstructionContent.Select(fragment => fragment with
                {
                    Text = fragment.Text.Replace("Mr Martin Neilly", "", StringComparison.Ordinal)
                        .Replace("K40NLY", "", StringComparison.Ordinal)
                        .Replace("Vauxhall", "", StringComparison.Ordinal)
                        .Replace("Mokka X Elite Nav Ecotec S/S", "", StringComparison.Ordinal)
                }).ToArray()
            };
            var extracted = new AlsInstructionExtractionPolicy().Extract(withoutClient, clock.GetUtcNow(),
                new("ALS", PrincipalMailRoutePolicy.Key, PrincipalMailRoutePolicy.Version));
            var unfilled = Assert.IsType<InstructionDraft>(extracted.InstructionDraft);
            Assert.Null(unfilled.ClaimantName);
            Assert.Null(unfilled.VehicleRegistration);
            Assert.Null(unfilled.VehicleMake);
            Assert.Null(unfilled.VehicleModel);
            Assert.Equal("Kathleen Neilly", Assert.Single(extracted.Fields, field => field.Name == "Vehicle owner").SuggestedValue);
            Assert.Contains(withoutClient.Content, fragment => fragment.Text.Contains("PX11OJA", StringComparison.Ordinal));
            Assert.Contains(withoutClient.Content, fragment => fragment.Text.Contains("Skoda", StringComparison.Ordinal));

            var clientCell = Assert.Single(selected.InstructionContent,
                fragment => fragment.Locator is { Table: 1, Row: 4, Column: 2 });
            var duplicateCell = new AlsInstructionExtractionPolicy().Extract(read with
            {
                Content = [.. selected.InstructionContent, clientCell]
            }, clock.GetUtcNow(), new("ALS", PrincipalMailRoutePolicy.Key, PrincipalMailRoutePolicy.Version));
            Assert.Null(duplicateCell.InstructionDraft!.VehicleRegistration);
            var missingHeader = new AlsInstructionExtractionPolicy().Extract(read with
            {
                Content = selected.InstructionContent.Where(fragment =>
                    fragment.Locator is not { Table: 1, Row: 3, Column: 1 }).ToArray()
            }, clock.GetUtcNow(), new("ALS", PrincipalMailRoutePolicy.Key, PrincipalMailRoutePolicy.Version));
            Assert.Null(missingHeader.InstructionDraft!.VehicleRegistration);
            Assert.Null(missingHeader.InstructionDraft.VehicleMake);

            // A structural second-document probe, not another genuine email:
            // reuse the supplied third-party VRM as a conflicting client value.
            // Both physical documents deliberately retain table1/row4/column2.
            var secondDocument = selected.InstructionContent.Select(fragment => fragment with
            {
                SourceLabel = $"second physical instruction, {fragment.SourceLabel}",
                Text = fragment.Text.Replace("K40NLY", "PX11OJA", StringComparison.Ordinal)
            }).ToArray();
            var conflictingDocuments = new AlsInstructionExtractionPolicy().Extract(read with
            {
                Content = [.. selected.InstructionContent, .. secondDocument]
            }, clock.GetUtcNow(), new("ALS", PrincipalMailRoutePolicy.Key, PrincipalMailRoutePolicy.Version));
            var conflictingRegistration = Assert.Single(conflictingDocuments.Fields,
                field => field.ToCaseDataFieldName() == CaseDataFieldNames.VehicleRegistration);
            Assert.True(conflictingRegistration.HasConflict);
            Assert.Null(conflictingRegistration.SuggestedValue);
            Assert.Null(conflictingDocuments.InstructionDraft!.VehicleRegistration);
            Assert.Equal(["K40NLY", "PX11OJA"],
                conflictingRegistration.Candidates.Select(candidate => candidate.Value).Order(StringComparer.Ordinal));
            Assert.Equal(2, conflictingRegistration.Candidates.Select(candidate =>
                InstructionExtractionPolicySelector.DocumentIdentity(candidate.SourceLabel)).Distinct(StringComparer.Ordinal).Count());
            Assert.All(conflictingRegistration.Candidates, candidate =>
            {
                Assert.NotNull(candidate.Locator);
                Assert.Equal(IntakeLocatorKind.TableCell, candidate.Locator.Kind);
                Assert.Equal(1, candidate.Locator.Table);
                Assert.Equal(4, candidate.Locator.Row);
                Assert.Equal(2, candidate.Locator.Column);
            });

            // A structural reader-result probe over the same immutable ALS
            // original, not a second genuine envelope. Its unique typed keys
            // survive, but removing a required signal makes it no profile.
            var noProfile = read with
            {
                ReaderKey = "structural-profile-signal-probe",
                Content = read.Content.Select(fragment => fragment with
                {
                    Text = fragment.Text.Replace("Vehicle Model:", "", StringComparison.OrdinalIgnoreCase)
                }).ToArray()
            };
            Assert.Equal(InstructionPolicySelectionOutcome.NotApplicable,
                services.GetRequiredService<InstructionExtractionPolicySelector>()
                    .Select(noProfile, InstructionDocumentSignature.InstructionRole).Outcome);
            var route = services.GetRequiredService<IMailRoutePolicy>().Evaluate(noProfile);
            var otherwiseUnique = Assert.IsType<CaseMatchEvaluationResult>(await services
                .GetRequiredService<EvaluateIntakeCaseMatch>().ExecuteAsync(noProfile, route, CancellationToken.None));
            Assert.Equal(CaseMatchOutcome.UniqueMatch, otherwiseUnique.Outcome);
            Assert.Equal(firstCase, otherwiseUnique.MatchedCaseId);
            Assert.Equal("160754", otherwiseUnique.Keys.DurableClaimToken);
            Assert.Equal("K40NLY", otherwiseUnique.Keys.NormalizedVrm);

            var guardedProcess = ActivatorUtilities.CreateInstance<ProcessIntake>(
                services, new FixedSourceReader(noProfile));
            var guardedQueue = CreateMailAssociationProcessor(services, workStore, artifacts,
                guardedProcess, services.GetRequiredService<IAutomaticCaseAssociationStore>(),
                services.GetRequiredService<IAllocateIntake>(), clock,
                services.GetRequiredService<AssociateRetainedMailWithCase>());
            var staged = await receiver.ExecuteAsync(source with
            {
                SourceIdentity = new(IntakeSourceChannel.Mailbox, $"structural-profile-probe:{Guid.NewGuid():N}")
            }, $"structural-profile-probe:{Guid.NewGuid():N}");
            var pending = Assert.IsType<IntakeWorkItem>(await workStore.ClaimDispatchAsync(
                staged.StagedReceiptId, clock.GetUtcNow(), TimeSpan.FromMinutes(1), CancellationToken.None));
            await workStore.MarkDispatchedAsync(pending.Id, pending.LeaseToken!, clock.GetUtcNow(), CancellationToken.None);
            await guardedQueue.ExecuteAsync(staged.StagedReceiptId);
            await guardedQueue.ExecuteAsync(staged.StagedReceiptId);
            var guardedEvaluation = Assert.IsType<IntakeEvaluationRevision>(await workStore.GetCompletedEvaluationAsync(
                staged.StagedReceiptId, CancellationToken.None));
            var guardedReceipt = Assert.IsType<IntakeReceipt>(await services.GetRequiredService<IIntakeReceiptQueries>()
                .GetAsync(guardedEvaluation.ProcessedReceiptId, CancellationToken.None));
            Assert.Equal("structural-profile-signal-probe", guardedReceipt.SourceReaderKey);
            Assert.Equal(MailRouteDisposition.Accepted, guardedReceipt.MailRouteDecision?.Disposition);
            Assert.Equal("ALS", guardedReceipt.MailRouteDecision?.SelectedRoute?.PrincipalCode);
            Assert.Equal(IntakeDecision.NeedsSorting, guardedReceipt.Decision);
            Assert.Null(guardedReceipt.CaseMatchDecision);
            Assert.Null(guardedReceipt.InstructionDraft);
            Assert.Null(guardedReceipt.CurrentCaseId);
            Assert.Null(await services.GetRequiredService<IIntakeAllocationStore>()
                .GetCurrentAsync(guardedReceipt.Id, CancellationToken.None));
            Assert.Equal(1, await AllocationTestData.CountAsync(factory.Services, "Cases"));
            await using var guardedContext = await services.GetRequiredService<IDbContextFactory<PegasusDbContext>>()
                .CreateDbContextAsync();
            Assert.False(await guardedContext.IntakeManualAssociations
                .AnyAsync(item => item.IntakeReceiptId == guardedReceipt.Id));
            Assert.False(await guardedContext.CaseIntakeLinks
                .AnyAsync(item => item.IntakeReceiptId == guardedReceipt.Id));
        }
    }

    private sealed class FixedSourceReader(IntakeSourceReadResult result) : IIntakeSourceReader
    {
        public Task<IntakeSourceReadResult> ReadAsync(IntakeSource source, CancellationToken cancellationToken) =>
            Task.FromResult(result);
    }

    [Fact]
    public async Task ClassificationNegativeAndAmbiguityFixturesPersistWithoutInventedCaseTypes()
    {
        using var factory = new IntakeWebApplicationFactory();
        var policy = new PrincipalMailClassificationPolicy("QDOS");
        var fixtures = new[]
        {
            (
                Name: "marker-only",
                Content: (IReadOnlyList<IntakeContentFragment>)
                [new(IntakeEvidenceSource.DocumentContent, "instruction", "REPORT + AUDIT REPORT")],
                Expected: (CaseType?)null),
            (
                Name: "different-attachment",
                Content: (IReadOnlyList<IntakeContentFragment>)
                [
                    new(IntakeEvidenceSource.DocumentContent, "instruction", "ENGINEER NOTIFICATION"),
                    new(IntakeEvidenceSource.DocumentContent, "other attachment", "REPORT + AUDIT REPORT")
                ],
                Expected: (CaseType?)CaseType.InspectionAndAudit),
            (
                Name: "nested-combined",
                Content: (IReadOnlyList<IntakeContentFragment>)
                [
                    new(IntakeEvidenceSource.DocumentContent, "instruction", "ENGINEER NOTIFICATION"),
                    new(IntakeEvidenceSource.DocumentContent, "message body, attached email 1, attached letter", "ENGINEER NOTIFICATION (REPORT + AUDIT REPORT)")
                ],
                Expected: (CaseType?)CaseType.InspectionAndAudit),
            (
                Name: "simultaneous-titles",
                Content: (IReadOnlyList<IntakeContentFragment>)
                [
                    new(IntakeEvidenceSource.DocumentContent, "audit instruction", "AUDIT REPORT NOTIFICATION"),
                    new(IntakeEvidenceSource.DocumentContent, "engineer instruction", "ENGINEER NOTIFICATION")
                ],
                Expected: (CaseType?)null)
        };

        foreach (var fixture in fixtures)
        {
            var classification = policy.Classify(new(
                IntakeSourceReadStatus.Readable,
                fixture.Content,
                [],
                [],
                false));
            var receipt = await AllocationTestData.StoreDefinitiveReceiptAsync(
                factory.Services,
                classification.CaseType,
                $"NEG{Guid.NewGuid():N}"[..12].ToUpperInvariant(),
                classificationDecision: classification);
            await using var scope = factory.Services.CreateAsyncScope();
            var persisted = Assert.IsType<IntakeReceipt>(
                await scope.ServiceProvider.GetRequiredService<IIntakeReceiptQueries>()
                    .GetAsync(receipt.Id, CancellationToken.None));
            Assert.Equal(fixture.Expected, persisted.MailClassificationDecision?.CaseType);
        }

        Assert.Equal(0, await AllocationTestData.CountAsync(factory.Services, "Cases"));
    }

    [Fact]
    public async Task PersistedStaffForwardRetainsOuterTransportAndOriginalQdosIdentity()
    {
        using var factory = new IntakeWebApplicationFactory();
        var route = new PrincipalMailRoutePolicy().Evaluate(new(
            IntakeSourceReadStatus.Readable,
            [],
            [
                new(
                    IntakeEvidenceSource.Sender,
                    "staff@collisionengineers.co.uk",
                    IntakeSenderIdentityKind.Transport,
                    "outer message"),
                new(
                    IntakeEvidenceSource.Sender,
                    "instructions@qdosassist.co.uk",
                    IntakeSenderIdentityKind.AttachedOriginal,
                    "attached original")
            ],
            [],
            false));
        var receipt = await AllocationTestData.StoreDefinitiveReceiptAsync(
            factory.Services,
            CaseType.Inspection,
            "QDOS",
            route);

        await using var scope = factory.Services.CreateAsyncScope();
        var persisted = Assert.IsType<IntakeReceipt>(
            await scope.ServiceProvider.GetRequiredService<IIntakeReceiptQueries>()
                .GetAsync(receipt.Id, CancellationToken.None));
        Assert.Equal("staff@collisionengineers.co.uk", Assert.Single(persisted.MailRouteDecision!.TransportIdentities).Address);
        Assert.Equal("instructions@qdosassist.co.uk", Assert.Single(persisted.MailRouteDecision.OriginalIdentities).Address);
        Assert.Equal("instructions@qdosassist.co.uk", persisted.MailRouteDecision.EffectiveSender?.Address);
        Assert.Equal(PrincipalMailRoutePolicy.Version, persisted.MailRouteDecision.PolicyVersion);
    }

    [Fact]
    public async Task AtomicSuccessSurvivesAnExceptionAfterAcceptanceWithoutAFalseFailure()
    {
        using var factory = new IntakeWebApplicationFactory();
        await AllocationTestData.SeedPrincipalAsync(factory.Services, "POSTCOMMIT");
        var receipt = await AllocationTestData.StoreDefinitiveReceiptAsync(
            factory.Services,
            CaseType.Inspection,
            "POSTCOMMIT");
        var logs = new CapturingLogger<EfIntakeAllocationStore>();

        IntakeAllocationResult? result;
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var store = new EfIntakeAllocationStore(
                scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>(),
                logs);
            var allocate = new AllocateIntake(
                scope.ServiceProvider.GetRequiredService<IIntakeReceiptQueries>(),
                store,
                new AfterCommitAcceptIntake(
                    scope.ServiceProvider.GetRequiredService<IAcceptIntake>(),
                    cancel: false),
                scope.ServiceProvider.GetRequiredService<TimeProvider>());
            result = await allocate.AttemptAutomaticAsync(scope.ServiceProvider, receipt.Id, Guid.NewGuid());
        }

        Assert.Equal(IntakeAllocationProjectionStatus.Succeeded, result?.State.Status);
        Assert.Equal(1, await AllocationTestData.CountAsync(factory.Services, "Cases"));
        Assert.Equal(1, await AllocationTestData.AllocationEventCountAsync(factory.Services));
        Assert.Equal(0, await AllocationTestData.FailedAllocationEventCountAsync(factory.Services));
        Assert.DoesNotContain(logs.Entries, entry => entry.EventId.Id == 4721);
    }

    [Fact]
    public async Task CancellationAfterAtomicSuccessRethrowsWithoutDeletingOrFailingTheOutcome()
    {
        using var factory = new IntakeWebApplicationFactory();
        await AllocationTestData.SeedPrincipalAsync(factory.Services, "POSTCANCEL");
        var receipt = await AllocationTestData.StoreDefinitiveReceiptAsync(
            factory.Services,
            CaseType.Inspection,
            "POSTCANCEL");
        var logs = new CapturingLogger<EfIntakeAllocationStore>();

        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var store = new EfIntakeAllocationStore(
                scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>(),
                logs);
            var allocate = new AllocateIntake(
                scope.ServiceProvider.GetRequiredService<IIntakeReceiptQueries>(),
                store,
                new AfterCommitAcceptIntake(
                    scope.ServiceProvider.GetRequiredService<IAcceptIntake>(),
                    cancel: true),
                scope.ServiceProvider.GetRequiredService<TimeProvider>());
            await Assert.ThrowsAsync<OperationCanceledException>(() =>
                allocate.AttemptAutomaticAsync(scope.ServiceProvider, receipt.Id, Guid.NewGuid()));

            var current = await store.GetCurrentAsync(receipt.Id, CancellationToken.None);
            Assert.Equal(IntakeAllocationAttemptStatus.Succeeded, current?.Status);
        }

        Assert.Equal(1, await AllocationTestData.CountAsync(factory.Services, "Cases"));
        Assert.Equal(1, await AllocationTestData.AllocationEventCountAsync(factory.Services));
        Assert.Equal(0, await AllocationTestData.FailedAllocationEventCountAsync(factory.Services));
        Assert.DoesNotContain(logs.Entries, entry => entry.EventId.Id == 4721);
    }

    [Fact]
    public async Task InterruptedPendingOperationResumesThroughIdempotentAtomicAcceptance()
    {
        using var factory = new IntakeWebApplicationFactory();
        await AllocationTestData.SeedPrincipalAsync(factory.Services, "PENDING");
        var receipt = await AllocationTestData.StoreDefinitiveReceiptAsync(
            factory.Services,
            CaseType.Inspection,
            "PENDING");
        var evaluationId = Guid.NewGuid();
        var operationKey = $"intake-allocation:{evaluationId:N}";
        const string reason = "Created automatically from a definitive authorised instruction.";
        var command = new IntakeAllocationCommand(
            receipt.Id,
            receipt.Version,
            CaseType.Inspection,
            "PENDING",
            // A pending automatic attempt already stored the definitive
            // instruction flag. Its draft has no make, model or mileage.
            new(true, false),
            null,
            receipt.InstructionDraft?.InspectionDate);
        var actor = ActionActor.SystemWorker("system-worker:intake-processing");

        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var store = scope.ServiceProvider.GetRequiredService<IIntakeAllocationStore>();
            await store.BeginAsync(
                new(
                    IntakeAllocationAttemptKind.Automatic,
                    command,
                    actor,
                    operationKey,
                    AllocationTestData.CommandHash(
                        IntakeAllocationAttemptKind.Automatic,
                        command,
                        actor,
                        operationKey,
                        reason),
                    reason,
                    null,
                    scope.ServiceProvider.GetRequiredService<TimeProvider>().GetUtcNow()),
                CancellationToken.None);

            var result = await scope.ServiceProvider.GetRequiredService<IAllocateIntake>()
                .AttemptAutomaticAsync(scope.ServiceProvider, receipt.Id, evaluationId);
            Assert.Equal(IntakeAllocationProjectionStatus.Succeeded, result?.State.Status);
            Assert.True(result?.IsReplay);
            var caseId = Assert.IsType<Guid>(result?.State.CaseId);
            var context = scope.ServiceProvider.GetRequiredService<PegasusDbContext>();
            var snapshot = await EfCaseDataStore.SnapshotQuery(context, tracking: false)
                .SingleAsync(item => item.WorkId == caseId);
            Assert.False(snapshot.Work.Case.InstructionComplete);
            Assert.Contains("Vehicle make", CaseInstructionCompleteness.Missing(snapshot));
            Assert.Equal(nameof(CaseLifecycleState.NotReady),
                (await context.CaseWorkflows.SingleAsync(item => item.CaseId == caseId)).State);
        }

        Assert.Equal(1, await AllocationTestData.CountAsync(factory.Services, "IntakeAllocationAttempts"));
        Assert.Equal(1, await AllocationTestData.CountAsync(factory.Services, "Cases"));
        Assert.Equal(1, await AllocationTestData.CountAsync(factory.Services, "CaseIntakeLinks"));
        Assert.Equal(1, await AllocationTestData.AllocationEventCountAsync(factory.Services));
    }

    [Fact]
    public async Task AutomaticMailAllocationCountsTheExtractedInspectionAddressWithoutStaffSettlement()
    {
        using var factory = new IntakeWebApplicationFactory();
        var principal = $"T{Guid.NewGuid():N}"[..12].ToUpperInvariant();
        await AllocationTestData.SeedPrincipalAsync(factory.Services, principal);
        const string address = "1 Test Street, London";
        var receipt = await AllocationTestData.StoreDefinitiveReceiptAsync(
            factory.Services, CaseType.Inspection, principal, suggestedAddress: address);
        await using var scope = factory.Services.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<PegasusDbContext>();
        await context.Database.ExecuteSqlInterpolatedAsync(
            $"UPDATE Principals SET InspectionMode = {PrincipalInspectionModePolicy.PhysicalAddressCode} WHERE Code = {principal}");

        var result = await scope.ServiceProvider.GetRequiredService<IAllocateIntake>()
            .AttemptAutomaticAsync(scope.ServiceProvider, receipt.Id, Guid.NewGuid());

        Assert.Equal(IntakeAllocationProjectionStatus.Succeeded, result?.State.Status);
        var caseId = Assert.IsType<Guid>(result?.State.CaseId);
        var snapshot = await EfCaseDataStore.SnapshotQuery(context, tracking: false)
            .SingleAsync(item => item.WorkId == caseId);
        Assert.Equal(address, CaseDataFieldValues.Accepted(snapshot.Fields, CaseDataFieldNames.InspectionAddress));
        Assert.DoesNotContain("Inspection address", CaseInstructionCompleteness.Missing(snapshot));
    }

    [Theory]
    [InlineData(CaseType.Inspection, "inspection")]
    [InlineData(CaseType.InspectionAndAudit, "inspection_and_audit")]
    public async Task DefinitiveTypedInstructionAllocatesOneExistingCaseAggregate(
        CaseType caseType,
        string persistedType)
    {
        using var factory = new IntakeWebApplicationFactory();
        var principal = $"T{Guid.NewGuid():N}"[..12].ToUpperInvariant();
        await AllocationTestData.SeedPrincipalAsync(factory.Services, principal);
        var receipt = await AllocationTestData.StoreDefinitiveReceiptAsync(
            factory.Services,
            caseType,
            principal);

        IntakeAllocationResult? result;
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            result = await scope.ServiceProvider.GetRequiredService<IAllocateIntake>()
                .AttemptAutomaticAsync(scope.ServiceProvider, receipt.Id, Guid.NewGuid());
        }

        Assert.Equal(IntakeAllocationProjectionStatus.Succeeded, result?.State.Status);
        Assert.Equal(persistedType, await AllocationTestData.CaseTypeAsync(factory.Services));
        Assert.Equal(1, await AllocationTestData.CountAsync(factory.Services, "Cases"));
        Assert.Equal(1, await AllocationTestData.CountAsync(factory.Services, "CaseIntakeLinks"));
        Assert.Equal(1, await AllocationTestData.CountAsync(factory.Services, "CaseSequences"));
        Assert.Equal(1, await AllocationTestData.CountAsync(factory.Services, "CaseWorkflows"));
        // Acceptance publishes the custody work item and, because the Case has a
        // registration, the automatic DVLA/DVSA lookup work item, and records the
        // Case's one automatic Glass's valuation request.
        Assert.Equal(3, await AllocationTestData.CountAsync(factory.Services, "ExternalWorkItems"));
        Assert.Equal(0, await AllocationTestData.CountAsync(factory.Services, "Triage"));
        Assert.Equal(1, await AllocationTestData.AllocationEventCountAsync(factory.Services));
    }

    /// <summary>
    /// Operator, 7 December 2026: "Automated routes only". A stored PCH e-mail
    /// classified Inspection is created as Inspection + Audit, and its attempt
    /// records the type the Case was created with.
    /// </summary>
    [Theory]
    [InlineData("PCH")]
    [InlineData("QDOS")]
    public async Task PrincipalInspectionFromEmailIsCreatedAsInspectionAndAudit(string principalCode)
    {
        using var factory = new IntakeWebApplicationFactory();
        var receipt = await AllocationTestData.StoreDefinitiveReceiptAsync(
            factory.Services,
            CaseType.Inspection,
            principalCode);

        IntakeAllocationResult? result;
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            result = await scope.ServiceProvider.GetRequiredService<IAllocateIntake>()
                .AttemptAutomaticAsync(scope.ServiceProvider, receipt.Id, Guid.NewGuid());
        }

        Assert.Equal(IntakeAllocationProjectionStatus.Succeeded, result?.State.Status);
        Assert.Equal(CaseType.InspectionAndAudit, result?.State.AttemptedCaseType);
        Assert.Equal("inspection_and_audit", await AllocationTestData.CaseTypeAsync(factory.Services));
    }

    [Theory]
    [InlineData("plain")]
    [InlineData("combined")]
    public async Task QdosEngineerLetterClassificationCreatesInspectionAndAudit(string letter)
    {
        using var factory = new IntakeWebApplicationFactory();
        var title = letter == "plain"
            ? "ENGINEER NOTIFICATION"
            : "ENGINEER NOTIFICATION (REPORT + AUDIT REPORT)";
        var classification = new PrincipalMailClassificationPolicy("QDOS").Classify(new(
            IntakeSourceReadStatus.Readable,
            [new(IntakeEvidenceSource.DocumentContent, "synthetic instruction", title)],
            [],
            [],
            false));
        var receipt = await AllocationTestData.StoreDefinitiveReceiptAsync(
            factory.Services, classification.CaseType, "QDOS", classificationDecision: classification);

        await using var scope = factory.Services.CreateAsyncScope();
        var result = await scope.ServiceProvider.GetRequiredService<IAllocateIntake>()
            .AttemptAutomaticAsync(scope.ServiceProvider, receipt.Id, Guid.NewGuid());

        Assert.Equal(IntakeAllocationProjectionStatus.Succeeded, result?.State.Status);
        Assert.Equal(CaseType.InspectionAndAudit, result?.State.AttemptedCaseType);
        Assert.Equal("inspection_and_audit", await AllocationTestData.CaseTypeAsync(factory.Services));
    }

    /// <summary>
    /// An attempt made before the PCH rule recorded a plain Inspection under its
    /// evaluation's key. Redelivery replays it, and a retry after another failed
    /// retry still creates Inspection + Audit: an automated route chose.
    /// </summary>
    [Fact]
    public async Task APchAttemptFromBeforeTheRuleReplaysAndRetriesAsInspectionAndAudit()
    {
        using var factory = new IntakeWebApplicationFactory();
        var receipt = await AllocationTestData.StoreDefinitiveReceiptAsync(
            factory.Services,
            CaseType.Inspection,
            "PCH");
        var evaluationId = Guid.NewGuid();
        var staff = ActionActor.Staff(DevelopmentOfflineIdentity.AdministratorId, [StaffRole.Administrator]);
        var first = await BeginPchAttemptAsync(factory.Services, receipt, evaluationId, CaseType.Inspection);
        await FailAttemptAsync(factory.Services, first);

        await using var scope = factory.Services.CreateAsyncScope();
        var allocate = scope.ServiceProvider.GetRequiredService<IAllocateIntake>();
        var redelivered = await allocate.AttemptAutomaticAsync(scope.ServiceProvider, receipt.Id, evaluationId);

        Assert.True(redelivered?.IsReplay);
        Assert.Equal(first, redelivered?.State.AttemptId);
        Assert.Equal(CaseType.Inspection, redelivered?.State.AttemptedCaseType);
        Assert.Equal(0, await AllocationTestData.CountAsync(factory.Services, "Cases"));

        var store = scope.ServiceProvider.GetRequiredService<IIntakeAllocationStore>();
        var recorded = Assert.IsType<IntakeAllocationAttempt>(
            await store.GetCurrentAsync(receipt.Id, CancellationToken.None));
        const string retryKey = "allocation-retry:before-the-rule";
        var failedRetry = await store.BeginAsync(
            new(
                IntakeAllocationAttemptKind.StaffRetry,
                recorded.Command,
                staff,
                retryKey,
                AllocationTestData.CommandHash(
                    IntakeAllocationAttemptKind.StaffRetry, recorded.Command, staff, retryKey, "Retry."),
                "Retry.",
                first,
                scope.ServiceProvider.GetRequiredService<TimeProvider>().GetUtcNow()),
            CancellationToken.None);
        await FailAttemptAsync(factory.Services, failedRetry.Attempt.Id);

        var retried = await allocate.RetryAsync(new(
            receipt.Id, receipt.Version, failedRetry.Attempt.Id, staff, "allocation-retry:after-the-rule", "Retry."));

        Assert.Equal(IntakeAllocationProjectionStatus.Succeeded, retried.State.Status);
        Assert.Equal("inspection_and_audit", await AllocationTestData.CaseTypeAsync(factory.Services));
    }

    [Fact]
    public async Task ADifferentCommandUnderTheEvaluationsKeyStillConflicts()
    {
        using var factory = new IntakeWebApplicationFactory();
        var receipt = await AllocationTestData.StoreDefinitiveReceiptAsync(
            factory.Services,
            CaseType.Inspection,
            "PCH");
        var evaluationId = Guid.NewGuid();
        await FailAttemptAsync(
            factory.Services,
            await BeginPchAttemptAsync(factory.Services, receipt, evaluationId, CaseType.InspectionAndAudit));

        await using var scope = factory.Services.CreateAsyncScope();
        await Assert.ThrowsAsync<IntakeAllocationOperationConflictException>(() =>
            scope.ServiceProvider.GetRequiredService<IAllocateIntake>()
                .AttemptAutomaticAsync(scope.ServiceProvider, receipt.Id, evaluationId));
    }

    /// <summary>
    /// The key stands for what was asked, not for the Inspection + Audit the
    /// attempt records, so a redelivery after a failure replays.
    /// </summary>
    [Fact]
    public async Task AFailedPchAllocationReplaysOnRedelivery()
    {
        using var factory = new IntakeWebApplicationFactory();
        var receipt = await AllocationTestData.StoreDefinitiveReceiptAsync(
            factory.Services,
            CaseType.Inspection,
            "PCH");
        var evaluationId = Guid.NewGuid();
        await using var scope = factory.Services.CreateAsyncScope();
        await using (var context = await scope.ServiceProvider
            .GetRequiredService<IDbContextFactory<PegasusDbContext>>()
            .CreateDbContextAsync())
        {
            await context.Database.ExecuteSqlRawAsync("UPDATE Principals SET IsActive = 0 WHERE Code = N'PCH'");
        }
        var allocate = scope.ServiceProvider.GetRequiredService<IAllocateIntake>();

        var failed = await allocate.AttemptAutomaticAsync(scope.ServiceProvider, receipt.Id, evaluationId);
        var redelivered = await allocate.AttemptAutomaticAsync(scope.ServiceProvider, receipt.Id, evaluationId);

        Assert.Equal(CaseType.InspectionAndAudit, failed?.State.AttemptedCaseType);
        Assert.True(redelivered?.IsReplay);
        Assert.Equal(failed?.State.AttemptId, redelivered?.State.AttemptId);
        Assert.Equal(1, await AllocationTestData.CountAsync(factory.Services, "IntakeAllocationAttempts"));
    }

    /// <summary>
    /// An attempt a stopped process left pending before the rule is not finished
    /// as a plain Inspection: it fails, and its retry is Inspection + Audit.
    /// </summary>
    [Fact]
    public async Task APendingPchAttemptFromBeforeTheRuleCreatesNoPlainInspection()
    {
        using var factory = new IntakeWebApplicationFactory();
        var receipt = await AllocationTestData.StoreDefinitiveReceiptAsync(
            factory.Services,
            CaseType.Inspection,
            "PCH");
        var evaluationId = Guid.NewGuid();
        var pending = await BeginPchAttemptAsync(factory.Services, receipt, evaluationId, CaseType.Inspection);

        await using var scope = factory.Services.CreateAsyncScope();
        var allocate = scope.ServiceProvider.GetRequiredService<IAllocateIntake>();
        var resumed = await allocate.AttemptAutomaticAsync(scope.ServiceProvider, receipt.Id, evaluationId);

        Assert.Equal(IntakeAllocationProjectionStatus.FailedRecoverable, resumed?.State.Status);
        Assert.Equal(0, await AllocationTestData.CountAsync(factory.Services, "Cases"));

        var retried = await allocate.RetryAsync(new(
            receipt.Id,
            receipt.Version,
            pending,
            ActionActor.Staff(DevelopmentOfflineIdentity.AdministratorId, [StaffRole.Administrator]),
            "allocation-retry:pending",
            "Retry."));

        Assert.Equal(IntakeAllocationProjectionStatus.Succeeded, retried.State.Status);
        Assert.Equal("inspection_and_audit", await AllocationTestData.CaseTypeAsync(factory.Services));
    }

    /// <summary>The automatic route's own attempt for a stored PCH e-mail, left pending.</summary>
    private static async Task<Guid> BeginPchAttemptAsync(
        IServiceProvider services,
        IntakeReceipt receipt,
        Guid evaluationId,
        CaseType caseType)
    {
        var operationKey = $"intake-allocation:{evaluationId:N}";
        const string reason = "Created automatically from a definitive authorised instruction.";
        var command = new IntakeAllocationCommand(
            receipt.Id,
            receipt.Version,
            caseType,
            "PCH",
            new(true, false),
            null,
            receipt.InstructionDraft?.InspectionDate);
        var actor = ActionActor.SystemWorker("system-worker:intake-processing");
        await using var scope = services.CreateAsyncScope();
        var begun = await scope.ServiceProvider.GetRequiredService<IIntakeAllocationStore>().BeginAsync(
            new(
                IntakeAllocationAttemptKind.Automatic,
                command,
                actor,
                operationKey,
                AllocationTestData.CommandHash(
                    IntakeAllocationAttemptKind.Automatic, command, actor, operationKey, reason),
                reason,
                null,
                scope.ServiceProvider.GetRequiredService<TimeProvider>().GetUtcNow()),
            CancellationToken.None);
        return begun.Attempt.Id;
    }

    private static async Task FailAttemptAsync(IServiceProvider services, Guid attemptId)
    {
        await using var scope = services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<IIntakeAllocationStore>().CompleteFailureAsync(
            attemptId,
            IntakeAllocationFailureKind.Unexpected,
            IntakeAllocationRecoveryDisposition.ReloadThenRetry,
            "The case could not be created. No reference was allocated.",
            scope.ServiceProvider.GetRequiredService<TimeProvider>().GetUtcNow(),
            new InvalidOperationException("Recorded by the test."),
            CancellationToken.None);
    }

    [Fact]
    public async Task UniqueExistingCaseAssociationBypassesNewAllocationExactlyOnce()
    {
        using var factory = new IntakeWebApplicationFactory();
        var principal = $"E{Guid.NewGuid():N}"[..12].ToUpperInvariant();
        await AllocationTestData.SeedPrincipalAsync(factory.Services, principal);
        var original = await AllocationTestData.StoreDefinitiveReceiptAsync(
            factory.Services,
            CaseType.Inspection,
            principal);
        Guid existingCaseId;
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var allocated = await scope.ServiceProvider.GetRequiredService<IAllocateIntake>()
                .AttemptAutomaticAsync(scope.ServiceProvider, original.Id, Guid.NewGuid());
            existingCaseId = Assert.IsType<Guid>(allocated?.State.CaseId);
        }

        var match = new CaseMatchEvaluationResult(
            CaseMatchOutcome.UniqueMatch,
            existingCaseId,
            null,
            new("EXISTING/1", "AB12CDE", "EXAMPLE", "J", new DateOnly(2031, 8, 10)),
            [new(existingCaseId, ["claim-reference", "vehicle-registration"], [])],
            "Exactly one existing case matched.",
            "qdos_case_match",
            1);
        var followOn = await AllocationTestData.StoreDefinitiveReceiptAsync(
            factory.Services,
            CaseType.Inspection,
            principal,
            caseMatchDecision: match);
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var association = scope.ServiceProvider.GetRequiredService<IAutomaticCaseAssociationStore>();
            // A recorded unique match is never a new-case invitation, even
            // before its association write has landed (or after that write fails).
            Assert.Null(await scope.ServiceProvider.GetRequiredService<IAllocateIntake>()
                .AttemptAutomaticAsync(scope.ServiceProvider, followOn.Id, Guid.NewGuid()));
            Assert.Equal(1, await AllocationTestData.CountAsync(factory.Services, "Cases"));
            Assert.Equal(1, await AllocationTestData.CountAsync(factory.Services, "IntakeAllocationAttempts"));
            var workStore = scope.ServiceProvider.GetRequiredService<IIntakeWorkStore>();
            var now = scope.ServiceProvider.GetRequiredService<TimeProvider>().GetUtcNow();
            var stagedId = Guid.NewGuid();
            await workStore.ReceiveAsync(new(stagedId, followOn.SourceFileName,
                followOn.MediaType, followOn.SourceLength, followOn.SourceHash,
                followOn.SourceIdentity, followOn.ReceivedAtUtc, "system-worker:intake-processing",
                "staged/already-evaluated-source", now), $"association-recovery:{stagedId:N}", CancellationToken.None);
            await DispatchAsync(now);
            var claim = (await workStore.ClaimProcessingAsync(stagedId, now,
                TimeSpan.FromMinutes(1), CancellationToken.None))!.Value;
            var evaluation = await workStore.RecordEvaluationAsync(claim.WorkItem.Id,
                claim.WorkItem.LeaseToken!, followOn.Id, now, false, CancellationToken.None);
            await workStore.RetryProcessingAsync(claim.WorkItem.Id, claim.WorkItem.LeaseToken!,
                now, "interrupted_after_evaluation", false, CancellationToken.None);
            await DispatchAsync(now);

            var failure = new FirstAssociationLost(new AssociationCommittedBeforeResponse(association));
            var imageReceipt = new RecordingImageReceipt();
            var processor = ActivatorUtilities.CreateInstance<ProcessQueuedIntake>(
                scope.ServiceProvider, (IAutomaticCaseAssociationStore)failure, (IImageIntakeAutomation)imageReceipt);
            Assert.Equal(QueuedIntakeProcessingOutcome.RetryScheduled, await processor.ExecuteAsync(stagedId));
            Assert.Equal(1, await AllocationTestData.CountAsync(factory.Services, "Cases"));
            Assert.Equal(1, await AllocationTestData.CountAsync(factory.Services, "IntakeAllocationAttempts"));
            var retry = Assert.IsType<IntakeWorkItem>(await IntakeWorkItemReads.FindAsync(scope.ServiceProvider, stagedId));
            Assert.True(retry.HasPendingEvaluation);
            await DispatchAsync(retry.DueAtUtc);
            Assert.Equal(QueuedIntakeProcessingOutcome.Completed, await processor.ExecuteAsync(stagedId));
            Assert.Equal(evaluation.Id, (await workStore.GetCompletedEvaluationAsync(stagedId, CancellationToken.None))!.Id);
            Assert.Equal(QueuedIntakeProcessingOutcome.NoOp, await processor.ExecuteAsync(stagedId));
            Assert.Equal(2, failure.Calls);
            Assert.Equal([existingCaseId, existingCaseId], imageReceipt.CurrentCaseIds);
            Assert.Null(await scope.ServiceProvider.GetRequiredService<IAllocateIntake>()
                .AttemptAutomaticAsync(scope.ServiceProvider, followOn.Id, Guid.NewGuid()));

            async Task DispatchAsync(DateTimeOffset at)
            {
                var dispatch = Assert.IsType<IntakeWorkItem>(await workStore.ClaimDispatchAsync(stagedId,
                    at, TimeSpan.FromMinutes(1), CancellationToken.None));
                await workStore.MarkDispatchedAsync(dispatch.Id, dispatch.LeaseToken!, at, CancellationToken.None);
            }
        }

        Assert.Equal(1, await AllocationTestData.CountAsync(factory.Services, "Cases"));
        Assert.Equal(1, await AllocationTestData.CountAsync(factory.Services, "CaseIntakeLinks"));
        Assert.Equal(2, await AllocationTestData.CountAsync(factory.Services, "IntakeManualAssociations"));
        Assert.Equal(1, await AllocationTestData.CountAsync(factory.Services, "CaseSequences"));
        Assert.Equal(1, await AllocationTestData.CountAsync(factory.Services, "CaseWorkflows"));
        // Acceptance publishes the custody work item and, because the Case has a
        // registration, the automatic DVLA/DVSA lookup work item, and records the
        // Case's one automatic Glass's valuation request.
        Assert.Equal(3, await AllocationTestData.CountAsync(factory.Services, "ExternalWorkItems"));
    }

    /// <summary>
    /// A received item is never allocated to the standing Private customer
    /// record: the attempt fails recoverably
    /// with the one-off message, so the Principal is corrected and the item
    /// retried, or the one-off is created from New case; no reference or
    /// Case is left behind.
    /// </summary>
    [Fact]
    public async Task ReceiptAcceptanceUnderThePrivateCustomerCodeIsRefusedWithoutACase()
    {
        using var factory = new IntakeWebApplicationFactory();
        var receipt = await AllocationTestData.StoreDefinitiveReceiptAsync(
            factory.Services,
            CaseType.Inspection,
            "PRIVATE");

        IntakeAllocationResult? first;
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var allocate = scope.ServiceProvider.GetRequiredService<IAllocateIntake>();
            first = await allocate.AttemptAutomaticAsync(scope.ServiceProvider, receipt.Id, Guid.NewGuid());
        }

        Assert.Equal(IntakeAllocationProjectionStatus.FailedRecoverable, first?.State.Status);
        Assert.Equal(IntakeAllocationFailureKind.PrincipalUnavailable, first?.State.FailureKind);
        Assert.Equal("A one-off case is created from New case.", first?.State.SafeReason);
        Assert.Equal(0, await AllocationTestData.CountAsync(factory.Services, "Cases"));
        Assert.Equal(0, await AllocationTestData.CountAsync(factory.Services, "CaseSequences"));
    }

    private static ActionActor GuardStaff() => ActionActor.Staff(
        DevelopmentOfflineIdentity.AdministratorId,
        [StaffRole.Administrator]);

    /// <summary>
    /// A receipt whose first allocation failed for a missing Principal, then
    /// the Principal corrected and another receipt allocated its own Case.
    /// </summary>
    internal static async Task<(IntakeReceipt Failed, Guid FailedAttemptId, Guid OtherCaseId)> FailedBesideACaseAsync(
        IServiceProvider services,
        string principalCode)
    {
        var failedReceipt = await AllocationTestData.StoreDefinitiveReceiptAsync(
            services, CaseType.Inspection, principalCode);
        IntakeAllocationResult first;
        await using (var scope = services.CreateAsyncScope())
        {
            first = (await scope.ServiceProvider.GetRequiredService<IAllocateIntake>()
                .AttemptAutomaticAsync(scope.ServiceProvider, failedReceipt.Id, Guid.NewGuid()))!;
        }
        Assert.Equal(IntakeAllocationProjectionStatus.FailedRecoverable, first.State.Status);

        await AllocationTestData.SeedPrincipalAsync(services, principalCode);
        var otherReceipt = await AllocationTestData.StoreDefinitiveReceiptAsync(
            services, CaseType.Inspection, principalCode);
        IntakeAllocationResult other;
        await using (var scope = services.CreateAsyncScope())
        {
            other = (await scope.ServiceProvider.GetRequiredService<IAllocateIntake>()
                .AttemptAutomaticAsync(scope.ServiceProvider, otherReceipt.Id, Guid.NewGuid()))!;
        }
        Assert.Equal(IntakeAllocationProjectionStatus.Succeeded, other.State.Status);
        return (failedReceipt, first.State.AttemptId, Assert.IsType<Guid>(other.State.CaseId));
    }

    /// <summary>
    /// A manual association written as a row, with no change to the receipt's
    /// version: the retry guard must not lean on the version check.
    /// </summary>
    internal static async Task AssociateAsync(
        IServiceProvider services,
        Guid receiptId,
        Guid caseId,
        bool isActive,
        ActorKind actorKind = ActorKind.Staff)
    {
        await using var scope = services.CreateAsyncScope();
        await using var context = await scope.ServiceProvider
            .GetRequiredService<IDbContextFactory<PegasusDbContext>>()
            .CreateDbContextAsync();
        var at = scope.ServiceProvider.GetRequiredService<TimeProvider>().GetUtcNow();
        context.IntakeManualAssociations.Add(new IntakeManualAssociationEntity
        {
            IntakeReceiptId = receiptId,
            CaseId = caseId,
            IsActive = isActive,
            Version = isActive ? 0 : 1,
            LinkedAtUtc = at,
            UnlinkedAtUtc = isActive ? null : at,
            ActorKind = actorKind.ToString(),
            ActorSubjectId = "guard-staff",
            ActorRolesJson = "[]",
            Reason = "Linked by hand.",
            LastOperationKey = $"guard-link:{Guid.NewGuid():N}"
        });
        await context.SaveChangesAsync();
    }

    /// <summary>The Intake log drawer's retry action, which the server must agree with.</summary>
    private static async Task<bool> CanRetryAllocationAsync(IServiceProvider services, Guid receiptId)
    {
        await using var scope = services.CreateAsyncScope();
        var detail = await scope.ServiceProvider.GetRequiredService<IIntakeLogQueries>()
            .GetAsync(receiptId, CancellationToken.None);
        return Assert.IsType<IntakeLogDetail>(detail).Actions.CanRetryAllocation;
    }

    /// <summary>
    /// The staff link goes through the real command: its lease, its locks and
    /// its receipt version bump.
    /// </summary>
    private static async Task LinkAsync(IServiceProvider services, Guid receiptId, Guid caseId)
    {
        await using var scope = services.CreateAsyncScope();
        var actor = GuardStaff();
        var receipt = await scope.ServiceProvider.GetRequiredService<IIntakeReceiptQueries>()
            .GetAsync(receiptId, CancellationToken.None)
            ?? throw new KeyNotFoundException("The intake receipt was not found.");
        await using var context = await scope.ServiceProvider
            .GetRequiredService<IDbContextFactory<PegasusDbContext>>()
            .CreateDbContextAsync();
        var caseVersion = await context.Cases.AsNoTracking()
            .Where(item => item.Id == caseId)
            .Select(item => item.Version)
            .SingleAsync();
        var lease = await scope.ServiceProvider.GetRequiredService<CaseEditLeases>().ClaimAsync(
            new(caseId, caseVersion, actor, $"guard-lease:{Guid.NewGuid():N}"),
            CancellationToken.None);
        await scope.ServiceProvider.GetRequiredService<ILinkIntake>().ExecuteAsync(
            new LinkIntakeRequest(
                receipt.Id,
                caseId,
                receipt.Version,
                lease.Version,
                lease.Token,
                actor,
                $"guard-link:{Guid.NewGuid():N}",
                "Link the received item."),
            CancellationToken.None);
    }

    private static async Task<long> ReceiptVersionAsync(IServiceProvider services, Guid receiptId)
    {
        await using var scope = services.CreateAsyncScope();
        return (await scope.ServiceProvider.GetRequiredService<IIntakeReceiptQueries>()
            .GetAsync(receiptId, CancellationToken.None))!.Version;
    }

    [Fact]
    public async Task ARetryAfterARealStaffLinkIsRefusedAsLinkedNotAsAStaleRead()
    {
        using var factory = new IntakeWebApplicationFactory();
        var (failed, failedAttemptId, otherCaseId) = await FailedBesideACaseAsync(factory.Services, "GUARDA");
        Assert.True(await CanRetryAllocationAsync(factory.Services, failed.Id));

        await LinkAsync(factory.Services, failed.Id, otherCaseId);
        var linkedVersion = await ReceiptVersionAsync(factory.Services, failed.Id);
        Assert.True(linkedVersion > failed.Version);
        Assert.False(await CanRetryAllocationAsync(factory.Services, failed.Id));

        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var allocate = scope.ServiceProvider.GetRequiredService<IAllocateIntake>();
            // Up to date with the link: refused for what it is.
            var linked = await Assert.ThrowsAsync<IntakeAssociationConflictException>(() =>
                allocate.RetryAsync(new(
                    failed.Id,
                    linkedVersion,
                    failedAttemptId,
                    GuardStaff(),
                    $"guard-retry:{Guid.NewGuid():N}",
                    "Retry after the link.")));
            Assert.Equal(IntakeAssociationMessages.AlreadyHasCase, linked.Message);
            // A read from before the link is a genuine stale read.
            await Assert.ThrowsAsync<IntakeAllocationConcurrencyException>(() =>
                allocate.RetryAsync(new(
                    failed.Id,
                    failed.Version,
                    failedAttemptId,
                    GuardStaff(),
                    $"guard-retry:{Guid.NewGuid():N}",
                    "Retry on a stale version.")));
        }

        Assert.Equal(1, await AllocationTestData.CountAsync(factory.Services, "Cases"));
        Assert.Equal(2, await AllocationTestData.CountAsync(factory.Services, "IntakeAllocationAttempts"));
    }

    [Fact]
    public async Task TheAutomationToolsAgreeWithTheServerOnALinkedFailedReceipt()
    {
        using var factory = new IntakeWebApplicationFactory(TimeProvider.System);
        using var mcpFactory = AutomationMcpTestSupport.WithAutomationMcp(factory);
        var (failed, failedAttemptId, otherCaseId) = await FailedBesideACaseAsync(mcpFactory.Services, "GUARDM");
        using var client = mcpFactory.CreateClient();
        var token = await AutomationMcpTestSupport.RequestTokenAsync(client, "automation.intake");

        using (var response = await AutomationMcpTestSupport.PostMcpAsync(client, token,
            AutomationMcpTestSupport.ToolCallPayload(1, "pegasus_intake_get", new { receiptId = failed.Id })))
        {
            var detail = await AutomationMcpTestSupport.ReadStructuredContentAsync(response);
            Assert.True(detail.GetProperty("allocation").GetProperty("canRetry").GetBoolean());
        }

        await LinkAsync(mcpFactory.Services, failed.Id, otherCaseId);

        long linkedVersion;
        using (var response = await AutomationMcpTestSupport.PostMcpAsync(client, token,
            AutomationMcpTestSupport.ToolCallPayload(2, "pegasus_intake_get", new { receiptId = failed.Id })))
        {
            var detail = await AutomationMcpTestSupport.ReadStructuredContentAsync(response);
            Assert.False(detail.GetProperty("allocation").GetProperty("canRetry").GetBoolean());
            linkedVersion = detail.GetProperty("version").GetInt64();
        }

        using (var refused = await AutomationMcpTestSupport.PostMcpAsync(client, token,
            AutomationMcpTestSupport.ToolCallPayload(3, "pegasus_intake_action", new
            {
                receiptId = failed.Id,
                action = "allocate",
                expectedReceiptVersion = linkedVersion,
                expectedAttemptId = failedAttemptId,
                reason = "Retry after the link.",
                operationKey = $"mcp:guard-retry-{Guid.NewGuid():N}"
            })))
        {
            var text = await AutomationMcpTestSupport.ReadErrorTextAsync(refused);
            Assert.Contains(IntakeAssociationMessages.AlreadyHasCase, text, StringComparison.Ordinal);
            Assert.DoesNotContain("reload", text, StringComparison.OrdinalIgnoreCase);
        }

        Assert.Equal(1, await AllocationTestData.CountAsync(mcpFactory.Services, "Cases"));
    }

    [Fact]
    public async Task AReversedLinkDoesNotRefuseARetry()
    {
        using var factory = new IntakeWebApplicationFactory();
        var (failed, failedAttemptId, otherCaseId) = await FailedBesideACaseAsync(factory.Services, "GUARDB");
        await AssociateAsync(factory.Services, failed.Id, otherCaseId, isActive: false);

        IntakeAllocationResult retried;
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            retried = await scope.ServiceProvider.GetRequiredService<IAllocateIntake>().RetryAsync(new(
                failed.Id,
                failed.Version,
                failedAttemptId,
                GuardStaff(),
                $"guard-retry:{Guid.NewGuid():N}",
                "Retry after the link was reversed."));
        }

        Assert.Equal(IntakeAllocationProjectionStatus.Succeeded, retried.State.Status);
        Assert.NotEqual(otherCaseId, retried.State.CaseId);
        Assert.Equal(2, await AllocationTestData.CountAsync(factory.Services, "Cases"));
        await using var verifyScope = factory.Services.CreateAsyncScope();
        await using var verify = await verifyScope.ServiceProvider
            .GetRequiredService<IDbContextFactory<PegasusDbContext>>().CreateDbContextAsync();
        var association = await verify.IntakeManualAssociations.AsNoTracking()
            .SingleAsync(item => item.IntakeReceiptId == failed.Id);
        Assert.True(association.IsActive);
        Assert.Equal(retried.State.CaseId, association.CaseId);
        Assert.Equal(2, association.Version);
        Assert.Null(association.UnlinkedAtUtc);
    }

    /// <summary>
    /// Link wins: a retry begun before a real staff link reaches acceptance
    /// after it. The acceptance transaction re-reads the ties under the
    /// receipt lock, before it allocates a sequence, so it creates nothing, and
    /// the refusal is the linked one, never a stale read.
    /// </summary>
    [Fact]
    public async Task AcceptanceOfAPendingRetryRefusesAReceiptLinkedAfterItBegan()
    {
        using var factory = new IntakeWebApplicationFactory();
        var (failed, failedAttemptId, otherCaseId) = await FailedBesideACaseAsync(factory.Services, "GUARDC");
        var command = new IntakeAllocationCommand(
            failed.Id, failed.Version, CaseType.Inspection, "GUARDC", new(true, false), null, null);
        var actor = GuardStaff();
        var retryKey = $"guard-retry:{Guid.NewGuid():N}";
        const string reason = "Retry before the link.";
        Guid pendingId;
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var begun = await scope.ServiceProvider.GetRequiredService<IIntakeAllocationStore>().BeginAsync(
                new(
                    IntakeAllocationAttemptKind.StaffRetry,
                    command,
                    actor,
                    retryKey,
                    AllocationTestData.CommandHash(
                        IntakeAllocationAttemptKind.StaffRetry, command, actor, retryKey, reason),
                    reason,
                    failedAttemptId,
                    scope.ServiceProvider.GetRequiredService<TimeProvider>().GetUtcNow()),
                CancellationToken.None);
            pendingId = begun.Attempt.Id;
        }

        await LinkAsync(factory.Services, failed.Id, otherCaseId);

        await using (var scope = factory.Services.CreateAsyncScope())
        {
            await Assert.ThrowsAsync<IntakeAssociationConflictException>(() =>
                scope.ServiceProvider.GetRequiredService<IAcceptIntake>().ExecuteAsync(new(
                    failed.Id,
                    failed.Version,
                    actor,
                    retryKey,
                    CaseType.Inspection,
                    "GUARDC",
                    new(true, false),
                    null,
                    null,
                    pendingId,
                    scope.ServiceProvider.GetRequiredService<TimeProvider>().GetUtcNow()),
                    CancellationToken.None));
        }
        Assert.Equal(1, await AllocationTestData.CountAsync(factory.Services, "Cases"));
        Assert.Equal(1, await AllocationTestData.CountAsync(factory.Services, "CaseIntakeLinks"));

        // A new retry cannot begin either, once that attempt has failed.
        await FailAttemptAsync(factory.Services, pendingId);
        var nextKey = $"guard-retry:{Guid.NewGuid():N}";
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            await Assert.ThrowsAsync<IntakeAssociationConflictException>(() =>
                scope.ServiceProvider.GetRequiredService<IIntakeAllocationStore>().BeginAsync(
                    new(
                        IntakeAllocationAttemptKind.StaffRetry,
                        command,
                        actor,
                        nextKey,
                        AllocationTestData.CommandHash(
                            IntakeAllocationAttemptKind.StaffRetry, command, actor, nextKey, reason),
                        reason,
                        pendingId,
                        scope.ServiceProvider.GetRequiredService<TimeProvider>().GetUtcNow()),
                    CancellationToken.None));
        }
        Assert.Equal(3, await AllocationTestData.CountAsync(factory.Services, "IntakeAllocationAttempts"));
    }

    /// <summary>
    /// Retry wins: the retry commits its Case first, and a staff link made
    /// afterwards through the real path is refused, so no second Case or
    /// reference is added; a further retry returns the successful attempt
    /// without allocating another Case.
    /// </summary>
    [Fact]
    public async Task ARetryThatWonIsNotFollowedByASecondCaseWhenStaffThenLink()
    {
        using var factory = new IntakeWebApplicationFactory();
        var (failed, failedAttemptId, otherCaseId) = await FailedBesideACaseAsync(factory.Services, "GUARDE");
        IntakeAllocationResult retried;
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            retried = await scope.ServiceProvider.GetRequiredService<IAllocateIntake>().RetryAsync(new(
                failed.Id,
                failed.Version,
                failedAttemptId,
                GuardStaff(),
                $"guard-retry:{Guid.NewGuid():N}",
                "Retry first."));
        }
        Assert.Equal(IntakeAllocationProjectionStatus.Succeeded, retried.State.Status);
        Assert.NotNull(retried.State.CaseId);
        var references = await AllocationTestData.CaseReferencesAsync(factory.Services);

        var refusal = await Assert.ThrowsAsync<IntakeAssociationConflictException>(() =>
            LinkAsync(factory.Services, failed.Id, otherCaseId));
        Assert.Contains("not currently available", refusal.Message, StringComparison.Ordinal);

        Assert.Equal(2, await AllocationTestData.CountAsync(factory.Services, "Cases"));
        Assert.Equal(references, await AllocationTestData.CaseReferencesAsync(factory.Services));
        Assert.Equal(2, await AllocationTestData.CountAsync(factory.Services, "CaseIntakeLinks"));
        Assert.False(await CanRetryAllocationAsync(factory.Services, failed.Id));
        var currentVersion = await ReceiptVersionAsync(factory.Services, failed.Id);
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var replay = await scope.ServiceProvider.GetRequiredService<IAllocateIntake>().RetryAsync(new(
                failed.Id,
                currentVersion,
                retried.State.AttemptId,
                GuardStaff(),
                $"guard-retry:{Guid.NewGuid():N}",
                "Retry again."));
            Assert.Equal(IntakeAllocationProjectionStatus.Succeeded, replay.State.Status);
            Assert.Equal(retried.State.AttemptId, replay.State.AttemptId);
            Assert.Equal(retried.State.CaseId, replay.State.CaseId);
            Assert.True(replay.IsReplay);
            Assert.True(replay.IsSuppressed);
        }
        Assert.Equal(2, await AllocationTestData.CountAsync(factory.Services, "Cases"));
        Assert.Equal(references, await AllocationTestData.CaseReferencesAsync(factory.Services));
        Assert.Equal(2, await AllocationTestData.CountAsync(factory.Services, "CaseIntakeLinks"));
    }

    [Fact]
    public async Task TwoConcurrentRetriesOfOneFailedAttemptAllocateOneCase()
    {
        using var factory = new IntakeWebApplicationFactory();
        var receipt = await AllocationTestData.StoreDefinitiveReceiptAsync(
            factory.Services, CaseType.Inspection, "GUARDD");
        IntakeAllocationResult first;
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            first = (await scope.ServiceProvider.GetRequiredService<IAllocateIntake>()
                .AttemptAutomaticAsync(scope.ServiceProvider, receipt.Id, Guid.NewGuid()))!;
        }
        await AllocationTestData.SeedPrincipalAsync(factory.Services, "GUARDD");

        async Task<(IntakeAllocationResult? Result, Exception? Refused)> RetryAsync(string key)
        {
            await using var scope = factory.Services.CreateAsyncScope();
            try
            {
                return (await scope.ServiceProvider.GetRequiredService<IAllocateIntake>().RetryAsync(new(
                    receipt.Id, receipt.Version, first.State.AttemptId, GuardStaff(), key, "Concurrent retry.")),
                    null);
            }
            catch (IntakeAllocationConcurrencyException refused)
            {
                return (null, refused);
            }
        }

        var outcomes = await Task.WhenAll(
            RetryAsync($"guard-retry:{Guid.NewGuid():N}"),
            RetryAsync($"guard-retry:{Guid.NewGuid():N}"));

        Assert.Equal(1, await AllocationTestData.CountAsync(factory.Services, "Cases"));
        Assert.Equal(1, await AllocationTestData.CountAsync(factory.Services, "CaseIntakeLinks"));
        Assert.Single(outcomes, outcome => outcome.Result is
            { IsSuppressed: false, State.Status: IntakeAllocationProjectionStatus.Succeeded });
        Assert.All(
            outcomes.Where(outcome => outcome.Result is { IsSuppressed: true }),
            outcome => Assert.Equal(IntakeAllocationProjectionStatus.Succeeded, outcome.Result!.State.Status));
    }

    [Fact]
    public async Task MissingPrincipalFailurePersistsAndReasonedStaffRetryAllocatesExactlyOnce()
    {
        using var factory = new IntakeWebApplicationFactory();
        var receipt = await AllocationTestData.StoreDefinitiveReceiptAsync(
            factory.Services,
            CaseType.Inspection,
            "RECOVER");

        IntakeAllocationResult? first;
        IntakeAllocationResult? suppressed;
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var allocate = scope.ServiceProvider.GetRequiredService<IAllocateIntake>();
            first = await allocate.AttemptAutomaticAsync(scope.ServiceProvider, receipt.Id, Guid.NewGuid());
            suppressed = await allocate.AttemptAutomaticAsync(scope.ServiceProvider, receipt.Id, Guid.NewGuid());
        }

        Assert.Equal(IntakeAllocationProjectionStatus.FailedRecoverable, first?.State.Status);
        Assert.Equal(IntakeAllocationFailureKind.PrincipalUnavailable, first?.State.FailureKind);
        Assert.True(suppressed?.IsSuppressed);
        Assert.Equal(1, await AllocationTestData.CountAsync(
            factory.Services,
            "IntakeAllocationAttempts"));
        Assert.Equal(0, await AllocationTestData.CountAsync(factory.Services, "Cases"));

        var sequenceLineageId = await AllocationTestData.SeedPrincipalAsync(
            factory.Services,
            "RECOVER");
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            await using var context = await scope.ServiceProvider
                .GetRequiredService<IDbContextFactory<PegasusDbContext>>()
                .CreateDbContextAsync();
            context.CaseSequences.Add(new CaseSequenceEntity
            {
                SequenceLineageId = sequenceLineageId,
                Year = 2031,
                LastAllocatedSequence = 9999
            });
            await context.SaveChangesAsync();
        }
        await AllocationTestData.ChangePersistedClassificationCaseTypeAsync(
            factory.Services,
            receipt.Id,
            "inspection_and_audit");
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var completedReplay = await scope.ServiceProvider.GetRequiredService<IAllocateIntake>()
                .AttemptAutomaticAsync(scope.ServiceProvider, receipt.Id, Guid.NewGuid());
            Assert.True(completedReplay?.IsSuppressed);
            Assert.Equal(IntakeAllocationProjectionStatus.FailedRecoverable, completedReplay?.State.Status);
        }
        Assert.Equal(0, await AllocationTestData.CountAsync(factory.Services, "Cases"));

        var actor = ActionActor.Staff(
            DevelopmentOfflineIdentity.AdministratorId,
            [StaffRole.Administrator]);
        var retry = new RetryIntakeAllocationRequest(
            receipt.Id,
            receipt.Version,
            Assert.IsType<Guid>(first?.State.AttemptId),
            actor,
            $"allocation-retry:{Guid.NewGuid():N}",
            "Principal was corrected and the case allocation was reviewed.");

        IntakeAllocationResult succeeded;
        IntakeAllocationResult replay;
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var allocate = scope.ServiceProvider.GetRequiredService<IAllocateIntake>();
            succeeded = await allocate.RetryAsync(retry);
            replay = await allocate.RetryAsync(retry);
        }

        Assert.Equal(IntakeAllocationProjectionStatus.Succeeded, succeeded.State.Status);
        Assert.Equal("RECOVER3110000", succeeded.State.CaseReference);
        Assert.Equal(succeeded.State.CaseId, replay.State.CaseId);
        Assert.True(replay.IsReplay);
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            await using var context = await scope.ServiceProvider
                .GetRequiredService<IDbContextFactory<PegasusDbContext>>()
                .CreateDbContextAsync();
            var recoveredCase = await context.Cases.SingleAsync();
            Assert.Equal(10000, recoveredCase.Sequence);
            Assert.Equal("RECOVER3110000", recoveredCase.Reference);
        }
        Assert.Equal(1, await AllocationTestData.CountAsync(factory.Services, "Cases"));
        Assert.Equal("inspection", await AllocationTestData.CaseTypeAsync(factory.Services));
        Assert.Equal(1, await AllocationTestData.CountAsync(factory.Services, "CaseIntakeLinks"));
        Assert.Equal(2, await AllocationTestData.CountAsync(
            factory.Services,
            "IntakeAllocationAttempts"));
        Assert.Equal(2, await AllocationTestData.AllocationEventCountAsync(factory.Services));
    }

    [Fact]
    public async Task PrincipalCorrectionAndCompletedSourceRedeliveryCannotAllocateBeforeStaffRetry()
    {
        using var factory = new IntakeWebApplicationFactory(
            "Development",
            true,
            useIntegrationTestAuthentication: true,
            initializeDevelopmentOffline: false,
            mailClassificationPolicy: new ConsumerTypedClassificationPolicy());
        await AllocationTestData.DisableQdosAsync(factory.Services);
        var email = IntakeTestEvidence.CreateEmail(
            "qdos-allocation-redelivery.eml",
            "QDOS instruction\r\nClaimant Name: Redelivery Claimant\r\nClaim Number: RED-1\r\nVehicle Registration: AB12 CDE");
        var token = Guid.NewGuid().ToString("N");

        Guid first;
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            first = await AllocationTestData.SubmitAndProcessAsync(scope.ServiceProvider,
                new(
                    email.FileName,
                    email.MediaType,
                    email.Content,
                    scope.ServiceProvider.GetRequiredService<TimeProvider>().GetUtcNow(),
                    "system-worker:approved-inbox-poller",
                    new(IntakeSourceChannel.Mailbox, token)),
                $"mailbox-submit:{Guid.NewGuid():N}");
        }
        var receiptId = first;
        await AllocationTestData.SeedPrincipalAsync(factory.Services, "QDOS");
        Guid replay;
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            replay = await AllocationTestData.SubmitAndProcessAsync(scope.ServiceProvider,
                new(
                    email.FileName,
                    email.MediaType,
                    email.Content,
                    scope.ServiceProvider.GetRequiredService<TimeProvider>().GetUtcNow(),
                    "system-worker:approved-inbox-poller",
                    new(IntakeSourceChannel.Mailbox, token)),
                $"mailbox-submit:{Guid.NewGuid():N}");
        }

        Assert.Equal(receiptId, replay);
        Assert.Equal(0, await AllocationTestData.CountAsync(factory.Services, "Cases"));
        await using (var diagnosticScope = factory.Services.CreateAsyncScope())
        {
            var diagnostic = Assert.IsType<IntakeReceipt>(
                await diagnosticScope.ServiceProvider.GetRequiredService<IIntakeReceiptQueries>()
                    .GetAsync(receiptId, CancellationToken.None));
            Assert.True(
                await AllocationTestData.CountAsync(factory.Services, "IntakeAllocationAttempts") == 1,
                $"decision={diagnostic.Decision}; route={diagnostic.MailRouteDecision?.Disposition}/{diagnostic.MailRouteDecision?.SelectedRoute?.PrincipalCode}; classification={diagnostic.MailClassificationDecision?.Outcome}/{diagnostic.MailClassificationDecision?.CaseType}");
        }

        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var receipt = Assert.IsType<IntakeReceipt>(
                await scope.ServiceProvider.GetRequiredService<IIntakeReceiptQueries>()
                    .GetAsync(receiptId, CancellationToken.None));
            var failed = Assert.IsType<IntakeAllocationState>(receipt.AllocationState);
            Assert.True(
                failed.Status == IntakeAllocationProjectionStatus.FailedRecoverable,
                $"Allocation={failed.Status}/{failed.FailureKind}; classification={receipt.MailClassificationDecision?.Outcome}/{receipt.MailClassificationDecision?.CaseType}; reason={failed.SafeReason}");
            var result = await scope.ServiceProvider.GetRequiredService<IAllocateIntake>().RetryAsync(new(
                receipt.Id,
                receipt.Version,
                failed.AttemptId,
                ActionActor.Staff(
                    DevelopmentOfflineIdentity.AdministratorId,
                    [StaffRole.Administrator]),
                $"allocation-retry:{Guid.NewGuid():N}",
                "Principal corrected after completed-source redelivery was suppressed."));
            Assert.Equal(IntakeAllocationProjectionStatus.Succeeded, result.State.Status);
        }

        Assert.Equal(1, await AllocationTestData.CountAsync(factory.Services, "Cases"));
        Assert.Equal(1, await AllocationTestData.CountAsync(factory.Services, "CaseIntakeLinks"));
        Assert.Equal(2, await AllocationTestData.CountAsync(factory.Services, "IntakeAllocationAttempts"));
        Assert.Equal(2, await AllocationTestData.AllocationEventCountAsync(factory.Services));
    }

    [Fact]
    public async Task SameFailedOperationReplaysButChangedReasonConflictsAndNewRetryRecordsOnce()
    {
        using var factory = new IntakeWebApplicationFactory();
        var receipt = await AllocationTestData.StoreDefinitiveReceiptAsync(
            factory.Services,
            CaseType.Inspection,
            "MISSING");
        var evaluationId = Guid.NewGuid();
        IntakeAllocationResult? first;
        IntakeAllocationResult? replay;
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var allocate = scope.ServiceProvider.GetRequiredService<IAllocateIntake>();
            first = await allocate.AttemptAutomaticAsync(scope.ServiceProvider, receipt.Id, evaluationId);
            replay = await allocate.AttemptAutomaticAsync(scope.ServiceProvider, receipt.Id, evaluationId);
        }

        Assert.True(replay?.IsReplay);
        Assert.False(replay?.IsSuppressed);
        Assert.Equal(first?.State.AttemptId, replay?.State.AttemptId);
        Assert.Equal(1, await AllocationTestData.AllocationEventCountAsync(factory.Services));

        var otherReceipt = await AllocationTestData.StoreDefinitiveReceiptAsync(
            factory.Services,
            CaseType.Inspection,
            "MISSING");
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            await Assert.ThrowsAsync<IntakeAllocationOperationConflictException>(() =>
                scope.ServiceProvider.GetRequiredService<IAllocateIntake>()
                    .AttemptAutomaticAsync(scope.ServiceProvider, otherReceipt.Id, evaluationId));
        }

        var actor = ActionActor.Staff(
            DevelopmentOfflineIdentity.AdministratorId,
            [StaffRole.Administrator]);
        var retryKey = $"retry:{Guid.NewGuid():N}";
        var retry = new RetryIntakeAllocationRequest(
            receipt.Id,
            receipt.Version,
            first!.State.AttemptId,
            actor,
            retryKey,
            "Retry before correction.");
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var allocate = scope.ServiceProvider.GetRequiredService<IAllocateIntake>();
            var failedRetry = await allocate.RetryAsync(retry);
            Assert.Equal(IntakeAllocationFailureKind.PrincipalUnavailable, failedRetry.State.FailureKind);
            await Assert.ThrowsAsync<IntakeAllocationOperationConflictException>(() =>
                allocate.RetryAsync(retry with { Reason = "A different reason." }));
        }

        Assert.Equal(2, await AllocationTestData.AllocationEventCountAsync(factory.Services));
        Assert.Equal(2, await AllocationTestData.CountAsync(factory.Services, "IntakeAllocationAttempts"));
        Assert.Equal(0, await AllocationTestData.CountAsync(factory.Services, "Cases"));
    }

    [Fact]
    public async Task AnAutomaticallyAllocatedInstructionIsFiledOnItsCaseAndNeverHeld()
    {
        using var factory = new IntakeWebApplicationFactory(
            "Development",
            true,
            useIntegrationTestAuthentication: true,
            initializeDevelopmentOffline: false,
            mailClassificationPolicy: new ConsumerTypedClassificationPolicy());
        await AllocationTestData.SeedPrincipalAsync(factory.Services, "QDOS");
        var email = IntakeTestEvidence.CreateEmail(
            "qdos-direct-filing.eml",
            "QDOS instruction\r\nClaimant Name: Direct Claimant\r\nClaim Number: DIR-1\r\nVehicle Registration: AB12 CDE");
        var receiptId = await AllocationTestData.SubmitAndProcessAsync(
            factory.Services,
            new(
                email.FileName,
                email.MediaType,
                email.Content,
                factory.Services.GetRequiredService<TimeProvider>().GetUtcNow(),
                "system-worker:approved-inbox-poller",
                new(IntakeSourceChannel.Mailbox, Guid.NewGuid().ToString("N"))),
            $"qdos-direct-filing:{Guid.NewGuid():N}");
        await using var scope = factory.Services.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var receipt = Assert.IsType<IntakeReceipt>(await services.GetRequiredService<IIntakeReceiptQueries>()
            .GetAsync(receiptId, CancellationToken.None));
        var caseId = Assert.IsType<Guid>(receipt.AcceptedCaseId);

        // The new Case files the instruction through its own custody, so the
        // receipt is never copied to the holding folder.
        Guid workId;
        await using (var db = await (await factory.DatabaseAsync).CreateContextAsync())
        {
            Assert.All(
                await db.IntakeAssets.AsNoTracking()
                    .Where(asset => asset.IntakeReceiptId == receiptId).ToListAsync(),
                asset =>
                {
                    Assert.Null(asset.CustodyStatus);
                    Assert.Null(asset.BoxParentFolderId);
                });
            workId = await db.ExternalWorkItems.AsNoTracking()
                .Where(item => item.CaseId == caseId
                    && item.Kind == Pegasus.Core.Custody.ExternalWorkKinds.CreateCaseCustody)
                .Select(item => item.Id)
                .SingleAsync();
        }

        await services.GetRequiredService<Pegasus.Core.Custody.IProcessQueuedCustody>()
            .ExecuteAsync(workId, CancellationToken.None);

        await using var verify = await (await factory.DatabaseAsync).CreateContextAsync();
        var caseRoot = await verify.Cases.Where(value => value.Id == caseId)
            .Select(value => value.CustodyRootRemoteId).SingleAsync();
        Assert.False(string.IsNullOrWhiteSpace(caseRoot));
        var source = await verify.IntakeAssets.AsNoTracking()
            .SingleAsync(asset => asset.IntakeReceiptId == receiptId && asset.Kind == "source");
        Assert.Equal("confirmed", source.CustodyStatus);
        Assert.Equal(caseRoot, source.BoxParentFolderId);
    }

    [Fact]
    public async Task DestinationFailureStaysDurableAndRetriesTheSameEvaluation()
    {
        // Allocation-start failure must leave a retryable work item, not a
        // completed source whose only possible recovery is an accidental replay.
        using var factory = new IntakeWebApplicationFactory(
            "Development",
            true,
            useIntegrationTestAuthentication: true,
            initializeDevelopmentOffline: false,
            mailClassificationPolicy: new ConsumerTypedClassificationPolicy());
        await AllocationTestData.SeedPrincipalAsync(factory.Services, "QDOS");
        var email = IntakeTestEvidence.CreateEmail(
            "qdos-replay-recovery.eml",
            "QDOS instruction\r\nClaimant Name: Replay Claimant\r\nClaim Number: REP-1\r\nVehicle Registration: AB12 CDE");
        await using var scope = factory.Services.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var clock = services.GetRequiredService<TimeProvider>();
        var store = services.GetRequiredService<IIntakeWorkStore>();
        var artifactStore = services.GetRequiredService<IIntakeArtifactStore>();

        var received = await new ReceiveIntake(artifactStore, store, clock, new DiscardingCommittedWorkPublisher()).ExecuteAsync(
            new(
                email.FileName,
                email.MediaType,
                email.Content,
                clock.GetUtcNow(),
                "system-worker:approved-inbox-poller",
                new(IntakeSourceChannel.Mailbox, Guid.NewGuid().ToString("N"))),
            $"qdos-alpha:replay-recovery:{Guid.NewGuid():N}");
        var dispatch = await store.ClaimDispatchAsync(
            clock.GetUtcNow(), TimeSpan.FromMinutes(1), CancellationToken.None);
        Assert.NotNull(dispatch);
        await store.MarkDispatchedAsync(
            dispatch!.Id, dispatch.LeaseToken!, clock.GetUtcNow(), CancellationToken.None);

        var spy = new FirstAutomaticAllocationLost(
            services.GetRequiredService<IAllocateIntake>());
        var processor = new ProcessQueuedIntake(
            store,
            artifactStore,
            services.GetRequiredService<ProcessIntake>(),
            services.GetRequiredService<IIntakeReceiptQueries>(),
            services.GetRequiredService<ICreateTriageFromIntake>(),
            services.GetRequiredService<ITriagePrincipalGate>(),
            services.GetRequiredService<IAutomaticCaseAssociationStore>(),
            spy,
            clock,
            services.GetRequiredService<IIntakeOcrOperationStore>(),
            services.GetService<IImageIntakeAutomation>());

        // First pass: processes to a definitive receipt, but the automatic
        // allocation is lost before it persists — no case, no attempt.
        Assert.Equal(QueuedIntakeProcessingOutcome.RetryScheduled,
            await processor.ExecuteAsync(received.StagedReceiptId));
        Assert.Equal(0, await AllocationTestData.CountAsync(factory.Services, "Cases"));
        Assert.Equal(0, await AllocationTestData.CountAsync(factory.Services, "IntakeAllocationAttempts"));
        var pending = Assert.IsType<IntakeWorkItem>(await IntakeWorkItemReads.FindAsync(services, received.StagedReceiptId));
        Assert.Equal(IntakeWorkState.RetryScheduled, pending.State);
        Assert.True(pending.HasPendingEvaluation);
        Assert.Null(await store.GetCompletedEvaluationAsync(received.StagedReceiptId, CancellationToken.None));
        Assert.Equal(1, await AllocationTestData.CountAsync(factory.Services, "IntakeEvaluations"));
        var retry = Assert.IsType<IntakeWorkItem>(await store.ClaimDispatchAsync(
            pending.DueAtUtc, TimeSpan.FromMinutes(1), CancellationToken.None));
        await store.MarkDispatchedAsync(retry.Id, retry.LeaseToken!, pending.DueAtUtc, CancellationToken.None);

        // Redispatch resumes destination work with the recorded evaluation.
        await processor.ExecuteAsync(received.StagedReceiptId);
        Assert.Equal(1, await AllocationTestData.CountAsync(factory.Services, "Cases"));
        Assert.Equal(1, await AllocationTestData.CountAsync(factory.Services, "IntakeAllocationAttempts"));
        Assert.Equal(1, await AllocationTestData.CountAsync(factory.Services, "IntakeEvaluations"));

        // A further replay does not double-allocate.
        await processor.ExecuteAsync(received.StagedReceiptId);
        Assert.Equal(1, await AllocationTestData.CountAsync(factory.Services, "Cases"));
        Assert.Equal(1, await AllocationTestData.CountAsync(factory.Services, "IntakeAllocationAttempts"));
        Assert.True(spy.AutomaticCalls >= 2);
    }

    [Fact]
    public Task LiveQueuedProcessingRunsMailAssociationBeforeAllocation() =>
        ProveQueuedMailAssociationCallerAsync(completedReplay: false);

    [Fact]
    public Task CompletedQueuedReplayRunsMailAssociationBeforeAllocation() =>
        ProveQueuedMailAssociationCallerAsync(completedReplay: true);

    /// <summary>
    /// #1470: a second instruction shares the first Case's registration and
    /// claimant, but its claim reference eliminates that Case, so mail
    /// association leaves it to allocation, live and on a completed replay.
    /// </summary>
    [Theory]
    [InlineData("live")]
    [InlineData("replay")]
    public async Task ADifferingClaimReferenceAllocatesItsOwnCase(string pass)
    {
        using var factory = new IntakeWebApplicationFactory(
            "Development",
            true,
            useIntegrationTestAuthentication: true,
            initializeDevelopmentOffline: false,
            mailClassificationPolicy: new ConsumerTypedClassificationPolicy());
        await AllocationTestData.SeedPrincipalAsync(factory.Services, "QDOS");
        await using var scope = factory.Services.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var clock = services.GetRequiredService<TimeProvider>();
        var workStore = new RetainingWorkStore(
            services.GetRequiredService<IIntakeWorkStore>(),
            factory.Services);
        var artifactStore = services.GetRequiredService<IIntakeArtifactStore>();
        var processor = CreateMailAssociationProcessor(
            services,
            workStore,
            artifactStore,
            services.GetRequiredService<ProcessIntake>(),
            services.GetRequiredService<IAutomaticCaseAssociationStore>(),
            services.GetRequiredService<IAllocateIntake>(),
            clock,
            services.GetRequiredService<AssociateRetainedMailWithCase>());

        async Task<Guid> ReceiveAsync(string claimNumber)
        {
            var email = IntakeTestEvidence.CreateEmail(
                $"claim-{claimNumber.Replace('/', '-')}.eml",
                $"QDOS instruction\r\nClaimant Name: Mr Shared Claimant\r\nClaim Number: {claimNumber}\r\nVehicle Registration: AB12 CDE");
            var received = await new ReceiveIntake(artifactStore, workStore, clock, new DiscardingCommittedWorkPublisher()).ExecuteAsync(
                new(
                    email.FileName,
                    email.MediaType,
                    email.Content,
                    clock.GetUtcNow(),
                    "system-worker:approved-inbox-poller",
                    new(IntakeSourceChannel.Mailbox, Guid.NewGuid().ToString("N"))),
                $"mailbox-submit:{Guid.NewGuid():N}");
            var dispatch = Assert.IsType<IntakeWorkItem>(await workStore.ClaimDispatchAsync(
                received.StagedReceiptId,
                clock.GetUtcNow(),
                TimeSpan.FromMinutes(1),
                CancellationToken.None));
            await workStore.MarkDispatchedAsync(
                dispatch.Id,
                Assert.IsType<string>(dispatch.LeaseToken),
                clock.GetUtcNow(),
                CancellationToken.None);
            return received.StagedReceiptId;
        }

        async Task<IntakeReceipt> ProcessedAsync(Guid stagedReceiptId)
        {
            var evaluation = Assert.IsType<IntakeEvaluationRevision>(
                await workStore.GetCompletedEvaluationAsync(stagedReceiptId, CancellationToken.None));
            return Assert.IsType<IntakeReceipt>(await services.GetRequiredService<IIntakeReceiptQueries>()
                .GetAsync(evaluation.ProcessedReceiptId, CancellationToken.None));
        }

        var first = await ReceiveAsync("39569/1");
        await processor.ExecuteAsync(first);
        var firstCaseId = Assert.IsType<Guid>((await ProcessedAsync(first)).CurrentCaseId);

        var second = await ReceiveAsync("49569/1");
        if (pass == "replay")
        {
            // This pass records the evaluation and stops, so the completed
            // redelivery below is the pass that associates or allocates.
            await CreateMailAssociationProcessor(
                services,
                workStore,
                artifactStore,
                services.GetRequiredService<ProcessIntake>(),
                services.GetRequiredService<IAutomaticCaseAssociationStore>(),
                new NoOpAllocateIntake(),
                clock,
                automaticMailCaseAssociation: null).ExecuteAsync(second);
        }
        await processor.ExecuteAsync(second);

        var receipt = await ProcessedAsync(second);
        var decision = Assert.IsType<CaseMatchEvaluationResult>(receipt.CaseMatchDecision);
        Assert.Equal(CaseMatchOutcome.NoMatch, decision.Outcome);
        var eliminated = Assert.Single(decision.Candidates);
        Assert.Equal(firstCaseId, eliminated.CaseId);
        Assert.NotEmpty(eliminated.Eliminations);
        var secondCaseId = Assert.IsType<Guid>(receipt.AcceptedCaseId);
        Assert.NotEqual(firstCaseId, secondCaseId);
        Assert.Equal(secondCaseId, receipt.CurrentCaseId);
        Assert.Equal(2, await AllocationTestData.CountAsync(factory.Services, "Cases"));

        await processor.ExecuteAsync(second);
        Assert.Equal(2, await AllocationTestData.CountAsync(factory.Services, "Cases"));
    }

    /// <summary>
    /// #2666: an e-mail that is itself a new instruction with its own claim
    /// reference and registration creates its own Case, even when it replies
    /// to an e-mail on another Case. The second instruction, for another
    /// claimant on the same incident date, answers the first's Message-ID from
    /// a conversation of its own and the case match finds no Case for its
    /// keys, so the reply headers alone never link it, live or on a completed
    /// redelivery; it is allocated and filed on its own Case.
    /// </summary>
    [Theory]
    [InlineData("live")]
    [InlineData("replay")]
    public async Task NewInstructionReplyAllocatesItsOwnCase(string pass)
    {
        using var factory = NewInstructionReplyFactory();
        await AllocationTestData.SeedPrincipalAsync(factory.Services, "QDOS");
        await using var scope = factory.Services.CreateAsyncScope();
        var mail = new QueuedMail(scope.ServiceProvider, factory.Services);
        var first = await mail.ProcessAsync(await mail.ReceiveAsync(InstructionEmail("first-instruction.eml", FirstInstructionBody)));
        var firstCaseId = Assert.IsType<Guid>(first.CurrentCaseId);
        var firstRoot = await mail.FileCaseAsync(firstCaseId);
        var firstMaterial = await CaseMaterialAsync(factory.Services, firstCaseId);

        mail.WorkStore.ReplyIdentities = [AllocationTestData.ReplyHeaderIdentity(first.Id)];
        var staged = await mail.ReceiveAsync(InstructionEmail("second-instruction.eml", SecondInstructionBody));
        var second = await mail.ProcessAsync(staged, completedReplay: pass == "replay");

        Assert.Equal(IntakeDecision.CaseCreated, second.Decision);
        Assert.Equal(IncidentDate, first.InstructionDraft?.DateOfIncident);
        Assert.Equal(IncidentDate, second.InstructionDraft?.DateOfIncident);
        var decision = Assert.IsType<CaseMatchEvaluationResult>(second.CaseMatchDecision);
        Assert.Equal(CaseMatchOutcome.NoMatch, decision.Outcome);
        Assert.Empty(decision.Candidates);
        Assert.Equal(new CaseMatchKeys("71204/1", "XY21ABC", "SAMPLE", "R", IncidentDate), decision.Keys);
        Assert.Equal(
            new CaseMatchKeys("39569/1", "AB12CDE", "EXAMPLE", "A", IncidentDate),
            Assert.IsType<CaseMatchEvaluationResult>(first.CaseMatchDecision).Keys);

        // What mail association read, as allocation was attempted: only the
        // reply headers name a Case.
        var seen = mail.Allocation.Seen[second.Id];
        Assert.Null(seen.CurrentCaseId);
        var evidence = Assert.IsType<AutomaticMailCaseAssociationEvidence>(seen.Evidence);
        Assert.Equal([firstCaseId], evidence.ReplyCaseIds);
        Assert.Empty(evidence.ThreadCaseIds);
        Assert.Empty(evidence.ClaimReferenceCaseIds);
        Assert.Empty(evidence.RegistrationCandidates);

        var secondCaseId = Assert.IsType<Guid>(second.AcceptedCaseId);
        Assert.NotEqual(firstCaseId, secondCaseId);
        Assert.Equal(secondCaseId, second.CurrentCaseId);
        await AssertOwnCaseAsync(mail, first.Id, firstCaseId, firstRoot, firstMaterial, second.Id, secondCaseId);

        await mail.Processor.ExecuteAsync(staged);
        Assert.Equal(2, await AllocationTestData.CountAsync(factory.Services, "Cases"));
        Assert.Equal(secondCaseId, (await mail.ReceiptAsync(second.Id)).CurrentCaseId);
        Assert.Equal(firstMaterial, await CaseMaterialAsync(factory.Services, firstCaseId));
    }

    /// <summary>
    /// A reply to the second instruction, which is not itself an instruction,
    /// joins the second instruction's Case by its thread and reply headers,
    /// also when its References still name the first instruction, and is
    /// filed there.
    /// </summary>
    [Theory]
    [InlineData("in-reply-to-second")]
    [InlineData("references-both")]
    public async Task ReplyToTheSecondInstructionJoinsItsCase(string headers)
    {
        using var factory = NewInstructionReplyFactory();
        await AllocationTestData.SeedPrincipalAsync(factory.Services, "QDOS");
        await using var scope = factory.Services.CreateAsyncScope();
        var mail = new QueuedMail(scope.ServiceProvider, factory.Services);
        var first = await mail.ProcessAsync(await mail.ReceiveAsync(InstructionEmail("first-instruction.eml", FirstInstructionBody)));
        var firstCaseId = Assert.IsType<Guid>(first.CurrentCaseId);
        await mail.FileCaseAsync(firstCaseId);
        mail.WorkStore.ReplyIdentities = [AllocationTestData.ReplyHeaderIdentity(first.Id)];
        var second = await mail.ProcessAsync(await mail.ReceiveAsync(InstructionEmail("second-instruction.eml", SecondInstructionBody)));
        var secondCaseId = Assert.IsType<Guid>(second.CurrentCaseId);
        Assert.NotEqual(firstCaseId, secondCaseId);
        await mail.FileCaseAsync(secondCaseId);
        var firstMaterial = await CaseMaterialAsync(factory.Services, firstCaseId);

        mail.WorkStore.ConversationIdentity = AllocationTestData.RetainedConversationIdentity(second.Id);
        if (headers == "references-both")
        {
            mail.WorkStore.ReplyIdentities =
            [
                AllocationTestData.ReplyHeaderIdentity(first.Id),
                AllocationTestData.ReplyHeaderIdentity(second.Id)
            ];
        }
        else
        {
            mail.WorkStore.ReplyIdentities = [AllocationTestData.ReplyHeaderIdentity(second.Id)];
        }

        var reply = await mail.ProcessAsync(await mail.ReceiveAsync(IntakeTestEvidence.CreateEmail(
            "second-instruction-reply.eml",
            "Thank you. The photographs of the vehicle are attached.",
            subject: "RE: QDOS test instruction")));

        Assert.Equal(IntakeDecision.NeedsSorting, reply.Decision);
        Assert.Equal(secondCaseId, reply.CurrentCaseId);
        Assert.Equal(2, await AllocationTestData.CountAsync(factory.Services, "Cases"));
        Assert.Equal(firstCaseId, (await mail.ReceiptAsync(first.Id)).CurrentCaseId);
        await using var context = await scope.ServiceProvider
            .GetRequiredService<IDbContextFactory<PegasusDbContext>>()
            .CreateDbContextAsync();
        var linked = await context.IntakeMutationHistory
            .AsNoTracking()
            .SingleAsync(item => item.IntakeReceiptId == reply.Id
                && item.EventType == "intake_case_linked_automatic");
        Assert.Equal<Guid?>(secondCaseId, linked.CaseId);
        Assert.Equal("Automatic association from conversation thread and reply headers.", linked.Reason);
        await AssertFiledOnAsync(factory.Services, reply.Id, secondCaseId, firstCaseId);
        Assert.Equal(firstMaterial, await CaseMaterialAsync(factory.Services, firstCaseId));
    }

    /// <summary>
    /// A copy of the second instruction replies into the first instruction's
    /// thread too: sent again, forwarded by the Principal, or forwarded by a
    /// member of staff to instructions@. Once the second instruction's Case
    /// exists its keys match it, so the recorded case match joins the copy to
    /// that Case, files it there, and nothing is allocated; a staff forward
    /// that arrives first creates the second instruction's own Case.
    /// </summary>
    [Theory]
    [InlineData("re-sent-after")]
    [InlineData("ordinary-forward-after")]
    [InlineData("staff-forward-after")]
    [InlineData("staff-forward-before")]
    public async Task RepeatedOrStaffForwardedInstructionUsesRecordedCaseMatch(string copy)
    {
        using var factory = NewInstructionReplyFactory();
        await AllocationTestData.SeedPrincipalAsync(factory.Services, "QDOS");
        await using var scope = factory.Services.CreateAsyncScope();
        var mail = new QueuedMail(scope.ServiceProvider, factory.Services);
        var first = await mail.ProcessAsync(await mail.ReceiveAsync(InstructionEmail("first-instruction.eml", FirstInstructionBody)));
        var firstCaseId = Assert.IsType<Guid>(first.CurrentCaseId);
        var firstRoot = await mail.FileCaseAsync(firstCaseId);
        mail.WorkStore.ReplyIdentities = [AllocationTestData.ReplyHeaderIdentity(first.Id)];
        Guid? secondCaseId = null;
        if (copy != "staff-forward-before")
        {
            var second = await mail.ProcessAsync(await mail.ReceiveAsync(InstructionEmail("second-instruction.eml", SecondInstructionBody)));
            secondCaseId = Assert.IsType<Guid>(second.CurrentCaseId);
            await mail.FileCaseAsync(secondCaseId.Value);
        }

        var firstMaterial = await CaseMaterialAsync(factory.Services, firstCaseId);
        var copyEmail = copy switch
        {
            "re-sent-after" => InstructionEmail("second-instruction-again.eml", SecondInstructionBody),
            "ordinary-forward-after" => ForwardEmail(
                "second-instruction-forward.eml",
                "instructions@qdosassist.co.uk",
                "instructions@collisionengineers.co.uk"),
            _ => ForwardEmail(
                "second-instruction-staff-forward.eml",
                "desk@collisionengineers.co.uk",
                "instructions@collisionengineers.co.uk")
        };
        var received = await mail.ProcessAsync(await mail.ReceiveAsync(copyEmail));

        Assert.Equal(IntakeDecision.CaseCreated, received.Decision);
        Assert.Equal(MailRouteDisposition.Accepted, received.MailRouteDecision?.Disposition);
        Assert.Equal("QDOS", received.MailRouteDecision?.SelectedRoute?.PrincipalCode);
        var decision = Assert.IsType<CaseMatchEvaluationResult>(received.CaseMatchDecision);
        Assert.Equal(new CaseMatchKeys("71204/1", "XY21ABC", "SAMPLE", "R", IncidentDate), decision.Keys);
        if (secondCaseId is { } existingCaseId)
        {
            Assert.Equal(CaseMatchOutcome.UniqueMatch, decision.Outcome);
            Assert.Equal(existingCaseId, decision.MatchedCaseId);
            Assert.Equal(existingCaseId, received.CurrentCaseId);
            Assert.Null(received.AcceptedCaseId);
            // Allocation saw the copy already on that Case, so it allocated nothing.
            Assert.Equal(existingCaseId, mail.Allocation.Seen[received.Id].CurrentCaseId);
            Assert.Equal(2, await AllocationTestData.CountAsync(factory.Services, "Cases"));
            await AssertFiledOnAsync(factory.Services, received.Id, existingCaseId, firstCaseId);
            Assert.Equal(firstMaterial, await CaseMaterialAsync(factory.Services, firstCaseId));
            return;
        }

        Assert.Equal(CaseMatchOutcome.NoMatch, decision.Outcome);
        Assert.Empty(decision.Candidates);
        var ownCaseId = Assert.IsType<Guid>(received.AcceptedCaseId);
        Assert.Equal(ownCaseId, received.CurrentCaseId);
        await AssertOwnCaseAsync(mail, first.Id, firstCaseId, firstRoot, firstMaterial, received.Id, ownCaseId);
    }

    /// <summary>
    /// When the new instruction's allocation fails, it waits for staff without
    /// a Case. It shares the first instruction's conversation here, so the
    /// sibling sweep visits it: neither the sweep nor its redelivery falls back
    /// to the Case its thread and reply headers name, and its failed attempt
    /// stands. The reasoned retry after the Principal is corrected creates its
    /// own Case once.
    /// </summary>
    [Fact]
    public async Task FailedNewInstructionAllocationNeverFallsBackToReplyCase()
    {
        using var factory = NewInstructionReplyFactory();
        await AllocationTestData.SeedPrincipalAsync(factory.Services, "QDOS");
        await using var scope = factory.Services.CreateAsyncScope();
        var mail = new QueuedMail(scope.ServiceProvider, factory.Services);
        var first = await mail.ProcessAsync(await mail.ReceiveAsync(InstructionEmail("first-instruction.eml", FirstInstructionBody)));
        var firstCaseId = Assert.IsType<Guid>(first.CurrentCaseId);
        var firstRoot = await mail.FileCaseAsync(firstCaseId);
        var firstMaterial = await CaseMaterialAsync(factory.Services, firstCaseId);

        await AllocationTestData.DisableQdosAsync(factory.Services);
        mail.WorkStore.ConversationIdentity = AllocationTestData.RetainedConversationIdentity(first.Id);
        mail.WorkStore.ReplyIdentities = [AllocationTestData.ReplyHeaderIdentity(first.Id)];
        var staged = await mail.ReceiveAsync(InstructionEmail("second-instruction.eml", SecondInstructionBody));
        var second = await mail.ProcessAsync(staged);

        Assert.Equal(IntakeDecision.CaseCreated, second.Decision);
        Assert.Equal(CaseMatchOutcome.NoMatch, second.CaseMatchDecision?.Outcome);
        Assert.Null(second.CurrentCaseId);
        var failed = Assert.IsType<IntakeAllocationState>(second.AllocationState);
        Assert.Equal(IntakeAllocationProjectionStatus.FailedRecoverable, failed.Status);
        Assert.Equal(IntakeAllocationFailureKind.PrincipalUnavailable, failed.FailureKind);
        var seen = Assert.IsType<AutomaticMailCaseAssociationEvidence>(mail.Allocation.Seen[second.Id].Evidence);
        Assert.Equal([firstCaseId], seen.ThreadCaseIds);
        Assert.Equal([firstCaseId], seen.ReplyCaseIds);
        Assert.Equal(1, await AttemptCountAsync(factory.Services, second.Id));

        await mail.Processor.ExecuteAsync(staged);
        var sweep = new AssociateThreadSiblings(
            scope.ServiceProvider.GetRequiredService<IThreadSiblingAssociationCandidates>(),
            scope.ServiceProvider.GetRequiredService<IIntakeReceiptQueries>(),
            scope.ServiceProvider.GetRequiredService<AssociateRetainedMailWithCase>(),
            scope.ServiceProvider.GetRequiredService<IIntakeStoreClock>());
        Assert.Equal(new AssociateThreadSiblingsResult(1, 0, 0), await sweep.ExecuteAsync(50));

        var held = await mail.ReceiptAsync(second.Id);
        Assert.Null(held.CurrentCaseId);
        Assert.Null(held.ManualAssociationVersion);
        var stillFailed = Assert.IsType<IntakeAllocationState>(held.AllocationState);
        Assert.Equal(failed.AttemptId, stillFailed.AttemptId);
        Assert.Equal(IntakeAllocationProjectionStatus.FailedRecoverable, stillFailed.Status);
        Assert.Equal(1, await AttemptCountAsync(factory.Services, second.Id));
        Assert.Equal(1, await AllocationTestData.CountAsync(factory.Services, "Cases"));
        await using (var context = await scope.ServiceProvider
            .GetRequiredService<IDbContextFactory<PegasusDbContext>>()
            .CreateDbContextAsync())
        {
            Assert.False(await context.IntakeManualAssociations.AnyAsync(item => item.IntakeReceiptId == second.Id));
            Assert.False(await context.IntakeMutationHistory.AnyAsync(item => item.IntakeReceiptId == second.Id
                && item.EventType == "intake_case_linked_automatic"));
        }

        await AllocationTestData.SeedPrincipalAsync(factory.Services, "QDOS");
        var retry = new RetryIntakeAllocationRequest(
            held.Id,
            held.Version,
            failed.AttemptId,
            ActionActor.Staff(
                DevelopmentOfflineIdentity.AdministratorId,
                [StaffRole.Administrator]),
            $"allocation-retry:{Guid.NewGuid():N}",
            "Principal corrected after the new instruction's allocation failed.");
        var allocate = scope.ServiceProvider.GetRequiredService<IAllocateIntake>();
        var succeeded = await allocate.RetryAsync(retry);
        var replayed = await allocate.RetryAsync(retry);

        Assert.Equal(IntakeAllocationProjectionStatus.Succeeded, succeeded.State.Status);
        var secondCaseId = Assert.IsType<Guid>(succeeded.State.CaseId);
        Assert.True(replayed.IsReplay);
        Assert.Equal(secondCaseId, replayed.State.CaseId);
        Assert.NotEqual(firstCaseId, secondCaseId);
        Assert.Equal(2, await AttemptCountAsync(factory.Services, second.Id));
        await AssertOwnCaseAsync(mail, first.Id, firstCaseId, firstRoot, firstMaterial, second.Id, secondCaseId);
    }

    private static readonly DateOnly IncidentDate = new(2031, 5, 1);

    private const string FirstInstructionBody =
        "QDOS instruction\r\nClaimant Name: Mr Alder Example\r\nClaim Number: 39569/1\r\nVehicle Registration: AB12 CDE\r\nDate of Incident: 01/05/2031";

    private const string SecondInstructionBody =
        "QDOS instruction\r\nClaimant Name: Mrs Rowan Sample\r\nClaim Number: 71204/1\r\nVehicle Registration: XY21 ABC\r\nDate of Incident: 01/05/2031";

    /// <summary>
    /// Two copies of one instruction processed together: the second is past its
    /// reads when the first commits its Case, so the sequence lock refuses it.
    /// Thirty seconds later the retry links it to that Case and no allocation
    /// of its own stands. The two message rows share no Message-ID here: the
    /// copy is found from the one in the receipt token, which is there before
    /// either row is kept.
    /// </summary>
    [Fact]
    public async Task TheCopyRefusedUnderTheLockIsRetriedAndLinked()
    {
        var clock = new MovableClock(IntakeWebApplicationFactory.FixedUtcNow);
        using var factory = NewInstructionReplyFactory(clock);
        await AllocationTestData.SeedPrincipalAsync(factory.Services, "QDOS");
        Guid firstMailbox;
        Guid secondMailbox;
        await using (var setup = factory.Services.CreateAsyncScope())
        {
            await using var context = await setup.ServiceProvider
                .GetRequiredService<IDbContextFactory<PegasusDbContext>>()
                .CreateDbContextAsync();
            firstMailbox = await TestMailboxId.EnsureApprovedAsync(
                context, "first-copy", "first-copy@example.test", clock.GetUtcNow().AddDays(-1));
            secondMailbox = await TestMailboxId.EnsureApprovedAsync(
                context, "second-copy", "second-copy@example.test", clock.GetUtcNow().AddDays(-1));
            await context.SaveChangesAsync();
        }

        await using var firstScope = factory.Services.CreateAsyncScope();
        await using var secondScope = factory.Services.CreateAsyncScope();
        var firstMail = new QueuedMail(firstScope.ServiceProvider, factory.Services);
        var firstStaged = Guid.Empty;
        var firstProcessed = false;
        var secondMail = new QueuedMail(secondScope.ServiceProvider, factory.Services, async () =>
        {
            if (!firstProcessed)
            {
                firstProcessed = true;
                await firstMail.Processor.ExecuteAsync(firstStaged);
            }
        });
        var email = InstructionEmail("first-instruction.eml", FirstInstructionBody);
        var messageIdentity = $"rfc:{new string('C', 64)}";
        firstStaged = await firstMail.ReceiveAsync(email, $"36:{firstMailbox:D}{messageIdentity}");
        var secondStaged = await secondMail.ReceiveAsync(email, $"36:{secondMailbox:D}{messageIdentity}");

        Assert.Equal(
            QueuedIntakeProcessingOutcome.RetryScheduled,
            await secondMail.Processor.ExecuteAsync(secondStaged));
        Assert.True(firstProcessed);
        Assert.Equal(1, await AllocationTestData.CountAsync(factory.Services, "Cases"));

        clock.Advance(TimeSpan.FromSeconds(30));
        await secondMail.DispatchAsync(secondStaged);
        var second = await secondMail.ProcessAsync(secondStaged);

        var evaluation = Assert.IsType<IntakeEvaluationRevision>(
            await firstMail.WorkStore.GetCompletedEvaluationAsync(firstStaged, CancellationToken.None));
        var first = await firstMail.ReceiptAsync(evaluation.ProcessedReceiptId);
        var caseId = Assert.IsType<Guid>(first.CurrentCaseId);
        Assert.Equal(caseId, second.CurrentCaseId);
        Assert.Null(second.AllocationState);
        Assert.Equal(0, await AttemptCountAsync(factory.Services, second.Id));
        Assert.Equal(1, await AllocationTestData.CountAsync(factory.Services, "Cases"));
        await using var verify = await secondScope.ServiceProvider
            .GetRequiredService<IDbContextFactory<PegasusDbContext>>()
            .CreateDbContextAsync();
        var linked = await verify.IntakeManualAssociations
            .AsNoTracking()
            .SingleAsync(item => item.IntakeReceiptId == second.Id);
        Assert.Equal(AssociateRetainedMailWithCase.SameMessagePolicyKey, linked.MatchPolicyKey);
    }

    private static IntakeWebApplicationFactory NewInstructionReplyFactory(TimeProvider? clock = null) => new(
        "Development",
        true,
        clock,
        useIntegrationTestAuthentication: true,
        initializeDevelopmentOffline: false,
        mailClassificationPolicy: new InstructionOrFollowUpClassificationPolicy());

    private static TestEmail InstructionEmail(string fileName, string body) =>
        IntakeTestEvidence.CreateEmail(fileName, body);

    /// <summary>
    /// The second instruction forwarded inline, as Outlook writes it, to
    /// instructions@: by the Principal, or by a member of staff, whose
    /// transport is staff and whose original sender is the Principal in the
    /// forwarded-message header.
    /// </summary>
    private static TestEmail ForwardEmail(string fileName, string senderAddress, string recipientAddress) =>
        IntakeTestEvidence.CreateEmail(
            fileName,
            "From: QDOS Instructions <instructions@qdosassist.co.uk>\r\n"
            + "Sent: 01 May 2031 09:00\r\n"
            + "To: Instructions <instructions@collisionengineers.co.uk>\r\n"
            + "Subject: QDOS test instruction\r\n\r\n"
            + SecondInstructionBody,
            senderAddress: senderAddress,
            subject: "FW: QDOS test instruction",
            recipientAddress: recipientAddress);

    private static async Task<int> AttemptCountAsync(IServiceProvider services, Guid receiptId)
    {
        await using var scope = services.CreateAsyncScope();
        await using var context = await scope.ServiceProvider
            .GetRequiredService<IDbContextFactory<PegasusDbContext>>()
            .CreateDbContextAsync();
        return await context.IntakeAllocationAttempts.CountAsync(item => item.IntakeReceiptId == receiptId);
    }

    /// <summary>
    /// A Case's own material: its case-data rows and the files filed on it,
    /// each in a stable order, so a later read shows anything added to it.
    /// </summary>
    private sealed record CaseMaterial(string Fields, string Files);

    private static async Task<CaseMaterial> CaseMaterialAsync(IServiceProvider services, Guid caseId)
    {
        await using var scope = services.CreateAsyncScope();
        await using var context = await scope.ServiceProvider
            .GetRequiredService<IDbContextFactory<PegasusDbContext>>()
            .CreateDbContextAsync();
        var fields = await context.CaseDataFields
            .AsNoTracking()
            .Where(item => item.WorkId == caseId)
            .Select(item => item.FieldName + "|" + item.ValueKind + "|" + item.Value + "|" + item.SourceIdentity)
            .ToListAsync();
        var files = await context.Set<DocumentOccurrenceEntity>()
            .AsNoTracking()
            .Where(item => item.CaseId == caseId)
            .Select(item => item.SourceOccurrenceIdentity)
            .ToListAsync();
        Assert.NotEmpty(fields);
        return new(
            string.Join("\n", fields.Order(StringComparer.Ordinal)),
            string.Join("\n", files.Order(StringComparer.Ordinal)));
    }

    /// <summary>
    /// The receipt's files are filed on <paramref name="caseId"/> and none of
    /// them on <paramref name="otherCaseId"/>.
    /// </summary>
    private static async Task AssertFiledOnAsync(
        IServiceProvider services,
        Guid receiptId,
        Guid caseId,
        Guid otherCaseId)
    {
        await using var scope = services.CreateAsyncScope();
        await using var context = await scope.ServiceProvider
            .GetRequiredService<IDbContextFactory<PegasusDbContext>>()
            .CreateDbContextAsync();
        var source = await context.IntakeAssets
            .AsNoTracking()
            .SingleAsync(asset => asset.IntakeReceiptId == receiptId && asset.Kind == "source");
        var assetIds = (await context.IntakeAssets
                .AsNoTracking()
                .Where(asset => asset.IntakeReceiptId == receiptId)
                .Select(asset => asset.Id)
                .ToListAsync())
            .Select(id => id.ToString("N"))
            .ToHashSet(StringComparer.Ordinal);
        var occurrences = await context.Set<DocumentOccurrenceEntity>()
            .AsNoTracking()
            .Where(item => item.CaseId == caseId || item.CaseId == otherCaseId)
            .Select(item => new { item.CaseId, item.SourceOccurrenceIdentity })
            .ToListAsync();
        Assert.Contains(occurrences, item => item.CaseId == caseId
            && item.SourceOccurrenceIdentity == source.Id.ToString("N"));
        Assert.DoesNotContain(occurrences, item => item.CaseId == otherCaseId
            && assetIds.Contains(item.SourceOccurrenceIdentity));
    }

    /// <summary>
    /// The second instruction stands on its own Case with its own claim,
    /// claimant, registration and incident date, its instruction filed in that
    /// Case's own folder, and the first instruction's Case gained nothing.
    /// </summary>
    private static async Task AssertOwnCaseAsync(
        QueuedMail mail,
        Guid firstReceiptId,
        Guid firstCaseId,
        string firstRoot,
        CaseMaterial firstMaterial,
        Guid secondReceiptId,
        Guid secondCaseId)
    {
        Assert.Equal(2, await AllocationTestData.CountAsync(mail.RootServices, "Cases"));
        Assert.Equal(firstCaseId, (await mail.ReceiptAsync(firstReceiptId)).CurrentCaseId);
        var secondRoot = await mail.FileCaseAsync(secondCaseId);
        Assert.NotEqual(firstRoot, secondRoot);

        await using var scope = mail.RootServices.CreateAsyncScope();
        await using var context = await scope.ServiceProvider
            .GetRequiredService<IDbContextFactory<PegasusDbContext>>()
            .CreateDbContextAsync();
        // The receipt's one association row is its own allocation's, written
        // as its Case was accepted, never a mail association to the first.
        var association = await context.IntakeManualAssociations
            .AsNoTracking()
            .SingleAsync(item => item.IntakeReceiptId == secondReceiptId);
        Assert.Equal(secondCaseId, association.CaseId);
        Assert.True(association.IsActive);
        Assert.Equal(0L, association.Version);
        Assert.Equal("Case created from received item.", association.Reason);
        Assert.Null(association.MatchPolicyKey);
        Assert.DoesNotContain("mail-case-association:", association.LastOperationKey, StringComparison.Ordinal);
        Assert.False(await context.IntakeMutationHistory.AnyAsync(item => item.IntakeReceiptId == secondReceiptId
            && item.EventType == "intake_case_linked_automatic"));
        Assert.False(await context.CaseIntakeLinks.AnyAsync(item => item.CaseId == firstCaseId
            && item.IntakeReceiptId == secondReceiptId));
        Assert.True(await context.CaseIntakeLinks.AnyAsync(item => item.CaseId == secondCaseId
            && item.IntakeReceiptId == secondReceiptId));

        var keys = await context.CaseMatchIndex
            .AsNoTracking()
            .Where(item => item.CaseId == firstCaseId || item.CaseId == secondCaseId)
            .ToDictionaryAsync(item => item.CaseId, item => new CaseMatchKeys(
                item.DurableClaimToken,
                item.NormalizedVrm,
                item.NormalizedSurname,
                item.NormalizedFirstInitial,
                item.IncidentDate));
        Assert.Equal(new CaseMatchKeys("39569/1", "AB12CDE", "EXAMPLE", "A", IncidentDate), keys[firstCaseId]);
        Assert.Equal(new CaseMatchKeys("71204/1", "XY21ABC", "SAMPLE", "R", IncidentDate), keys[secondCaseId]);

        var source = await context.IntakeAssets
            .AsNoTracking()
            .SingleAsync(asset => asset.IntakeReceiptId == secondReceiptId && asset.Kind == "source");
        Assert.Equal("confirmed", source.CustodyStatus);
        Assert.Equal(secondRoot, source.BoxParentFolderId);
        Assert.False(await context.IntakeAssets.AnyAsync(asset => asset.IntakeReceiptId == secondReceiptId
            && asset.BoxParentFolderId == firstRoot));
        Assert.Equal(firstMaterial, await CaseMaterialAsync(mail.RootServices, firstCaseId));
    }

    /// <summary>
    /// The queued Worker path for one mailbox, with automatic filing on an
    /// associated Case: the processor every #2666 test drives, the evidence
    /// read as each allocation is attempted, and the retained message each
    /// receipt gets, whose reply headers and conversation the test sets
    /// before the receipt is processed.
    /// </summary>
    private sealed class QueuedMail
    {
        private readonly IServiceProvider services;
        private readonly IIntakeArtifactStore artifactStore;
        private readonly TimeProvider clock;
        private readonly PromoteAssociatedIntakeCaseEvidence promotion;

        public QueuedMail(
            IServiceProvider services,
            IServiceProvider rootServices,
            Func<Task>? beforeAllocation = null)
        {
            this.services = services;
            RootServices = rootServices;
            clock = services.GetRequiredService<TimeProvider>();
            artifactStore = services.GetRequiredService<IIntakeArtifactStore>();
            promotion = services.GetRequiredService<PromoteAssociatedIntakeCaseEvidence>();
            WorkStore = new RetainingWorkStore(services.GetRequiredService<IIntakeWorkStore>(), rootServices);
            var allocate = services.GetRequiredService<IAllocateIntake>();
            Allocation = new EvidenceObservingAllocateIntake(
                beforeAllocation is null ? allocate : new AllocatesAfter(allocate, beforeAllocation),
                services.GetRequiredService<EfIntakeMutationStore>());
            Processor = CreateMailAssociationProcessor(
                services,
                WorkStore,
                artifactStore,
                services.GetRequiredService<ProcessIntake>(),
                services.GetRequiredService<IAutomaticCaseAssociationStore>(),
                Allocation,
                clock,
                services.GetRequiredService<AssociateRetainedMailWithCase>(),
                promoteAssociatedCaseEvidence: promotion);
        }

        public IServiceProvider RootServices { get; }

        public RetainingWorkStore WorkStore { get; }

        public EvidenceObservingAllocateIntake Allocation { get; }

        public ProcessQueuedIntake Processor { get; }

        public async Task<Guid> ReceiveAsync(TestEmail email, string? receiptToken = null)
        {
            var received = await new ReceiveIntake(artifactStore, WorkStore, clock, new DiscardingCommittedWorkPublisher()).ExecuteAsync(
                new(
                    email.FileName,
                    email.MediaType,
                    email.Content,
                    clock.GetUtcNow(),
                    "system-worker:approved-inbox-poller",
                    new(IntakeSourceChannel.Mailbox, receiptToken ?? Guid.NewGuid().ToString("N"))),
                $"mailbox-submit:{Guid.NewGuid():N}");
            await DispatchAsync(received.StagedReceiptId);
            return received.StagedReceiptId;
        }

        public async Task DispatchAsync(Guid stagedReceiptId)
        {
            var dispatch = Assert.IsType<IntakeWorkItem>(await WorkStore.ClaimDispatchAsync(
                stagedReceiptId,
                clock.GetUtcNow(),
                TimeSpan.FromMinutes(1),
                CancellationToken.None));
            await WorkStore.MarkDispatchedAsync(
                dispatch.Id,
                Assert.IsType<string>(dispatch.LeaseToken),
                clock.GetUtcNow(),
                CancellationToken.None);
        }

        /// <summary>
        /// Processes a received message. For a completed replay a first pass
        /// records the evaluation without mail association or allocation, so
        /// the completed redelivery is the pass that decides.
        /// </summary>
        public async Task<IntakeReceipt> ProcessAsync(Guid stagedReceiptId, bool completedReplay = false)
        {
            if (completedReplay)
            {
                await CreateMailAssociationProcessor(
                    services,
                    WorkStore,
                    artifactStore,
                    services.GetRequiredService<ProcessIntake>(),
                    services.GetRequiredService<IAutomaticCaseAssociationStore>(),
                    new NoOpAllocateIntake(),
                    clock,
                    automaticMailCaseAssociation: null,
                    promoteAssociatedCaseEvidence: promotion).ExecuteAsync(stagedReceiptId);
            }

            await Processor.ExecuteAsync(stagedReceiptId);
            var evaluation = Assert.IsType<IntakeEvaluationRevision>(
                await WorkStore.GetCompletedEvaluationAsync(stagedReceiptId, CancellationToken.None));
            return await ReceiptAsync(evaluation.ProcessedReceiptId);
        }

        public async Task<IntakeReceipt> ReceiptAsync(Guid receiptId) =>
            Assert.IsType<IntakeReceipt>(await services.GetRequiredService<IIntakeReceiptQueries>()
                .GetAsync(receiptId, CancellationToken.None));

        /// <summary>
        /// Runs the Case's custody work, which files its instruction in the
        /// Case's own folder, and returns that folder.
        /// </summary>
        public async Task<string> FileCaseAsync(Guid caseId)
        {
            var contextFactory = services.GetRequiredService<IDbContextFactory<PegasusDbContext>>();
            Guid workId;
            await using (var context = await contextFactory.CreateDbContextAsync())
            {
                workId = await context.ExternalWorkItems
                    .AsNoTracking()
                    .Where(item => item.CaseId == caseId
                        && item.Kind == Pegasus.Core.Custody.ExternalWorkKinds.CreateCaseCustody)
                    .Select(item => item.Id)
                    .SingleAsync();
            }

            await services.GetRequiredService<Pegasus.Core.Custody.IProcessQueuedCustody>()
                .ExecuteAsync(workId, CancellationToken.None);
            await using var verify = await contextFactory.CreateDbContextAsync();
            var root = await verify.Cases
                .Where(item => item.Id == caseId)
                .Select(item => item.CustodyRootRemoteId)
                .SingleAsync();
            return Assert.IsType<string>(root);
        }
    }

    /// <summary>
    /// Reads each receipt's mail association evidence as its allocation is
    /// attempted: after mail association has run and before any Case is
    /// allocated for it.
    /// </summary>
    private sealed class EvidenceObservingAllocateIntake(
        IAllocateIntake inner,
        IAutomaticMailCaseAssociationEvidenceQueries evidenceQueries) : IAllocateIntake
    {
        public Dictionary<Guid, (Guid? CurrentCaseId, AutomaticMailCaseAssociationEvidence? Evidence)> Seen { get; } = new();

        public async Task<IntakeAllocationResult?> AttemptAutomaticAsync(
            IntakeReceipt receipt,
            Guid evaluationId,
            CancellationToken cancellationToken = default)
        {
            Seen[receipt.Id] = (
                receipt.CurrentCaseId,
                await evidenceQueries.GetAsync(receipt.Id, null, cancellationToken));
            return await inner.AttemptAutomaticAsync(receipt, evaluationId, cancellationToken);
        }

        public Task<IntakeAllocationResult> AttemptStaffCreateAsync(
            AcceptIntakeRequest request,
            CancellationToken cancellationToken = default) =>
            inner.AttemptStaffCreateAsync(request, cancellationToken);

        public Task<IntakeAllocationResult> RetryAsync(
            RetryIntakeAllocationRequest request,
            CancellationToken cancellationToken = default) =>
            inner.RetryAsync(request, cancellationToken);
    }

    private static async Task ProveQueuedMailAssociationCallerAsync(bool completedReplay)
    {
        using var factory = new IntakeWebApplicationFactory(
            "Development",
            true,
            useIntegrationTestAuthentication: true,
            initializeDevelopmentOffline: false,
            mailClassificationPolicy: new ConsumerTypedClassificationPolicy());
        await AllocationTestData.SeedPrincipalAsync(factory.Services, "QDOS");
        // The existing Case is the same claim the follow-up e-mail names.
        var original = await AllocationTestData.StoreDefinitiveReceiptAsync(
            factory.Services,
            CaseType.Inspection,
            "QDOS",
            claimantName: "Mail Association",
            claimNumber: "MAIL-09");
        Guid existingCaseId;
        await using (var allocationScope = factory.Services.CreateAsyncScope())
        {
            var result = await allocationScope.ServiceProvider
                .GetRequiredService<IAllocateIntake>()
                .AttemptAutomaticAsync(allocationScope.ServiceProvider, original.Id, Guid.NewGuid());
            existingCaseId = Assert.IsType<Guid>(result?.State.CaseId);
        }

        var email = IntakeTestEvidence.CreateEmail(
            completedReplay ? "mail-09-replay.eml" : "mail-09-live.eml",
            "QDOS instruction\r\nClaimant Name: Mail Association\r\nClaim Number: MAIL-09\r\nVehicle Registration: AB12 CDE");
        await using var scope = factory.Services.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var clock = services.GetRequiredService<TimeProvider>();
        var workStore = new RetainingWorkStore(
            services.GetRequiredService<IIntakeWorkStore>(),
            factory.Services);
        var artifactStore = services.GetRequiredService<IIntakeArtifactStore>();
        var received = await new ReceiveIntake(artifactStore, workStore, clock, new DiscardingCommittedWorkPublisher()).ExecuteAsync(
            new(
                email.FileName,
                email.MediaType,
                email.Content,
                clock.GetUtcNow(),
                "system-worker:approved-inbox-poller",
                new(IntakeSourceChannel.Mailbox, Guid.NewGuid().ToString("N"))),
            $"mailbox-submit:{Guid.NewGuid():N}");
        var dispatch = Assert.IsType<IntakeWorkItem>(await workStore.ClaimDispatchAsync(
            clock.GetUtcNow(),
            TimeSpan.FromMinutes(1),
            CancellationToken.None));
        await workStore.MarkDispatchedAsync(
            dispatch.Id,
            Assert.IsType<string>(dispatch.LeaseToken),
            clock.GetUtcNow(),
            CancellationToken.None);

        var events = new List<string>();
        if (completedReplay)
        {
            var setupProcessor = CreateMailAssociationProcessor(
                services,
                workStore,
                artifactStore,
                services.GetRequiredService<ProcessIntake>(),
                new RecordingPrincipalAssociationStore(events),
                new NoOpAllocateIntake(),
                clock,
                automaticMailCaseAssociation: null);
            await setupProcessor.ExecuteAsync(received.StagedReceiptId);
            events.Clear();
        }

        var efStore = services.GetRequiredService<EfIntakeMutationStore>();
        var evidence = new RecordingMailEvidenceQueries(efStore, events);
        var automaticMailAssociation = new AssociateRetainedMailWithCase(
            evidence,
            new AssociationCommittedBeforeResponse(efStore),
            clock);
        var allocation = new ObservingAllocateIntake(
            services.GetRequiredService<IAllocateIntake>(),
            events);
        var imageReceipt = new RecordingImageReceipt();
        var processor = CreateMailAssociationProcessor(
            services,
            workStore,
            artifactStore,
            services.GetRequiredService<ProcessIntake>(),
            new RecordingPrincipalAssociationStore(events),
            allocation,
            clock,
            automaticMailAssociation,
            imageReceipt);

        await processor.ExecuteAsync(received.StagedReceiptId);

        Assert.Equal(["provider", "mail", "allocation"], events);
        Assert.Equal(existingCaseId, allocation.CurrentCaseIdSeen);
        Assert.Equal(existingCaseId, Assert.Single(imageReceipt.CurrentCaseIds));
        Assert.Equal(1, await AllocationTestData.CountAsync(factory.Services, "Cases"));
        var completed = Assert.IsType<IntakeEvaluationRevision>(
            await workStore.GetCompletedEvaluationAsync(received.StagedReceiptId, CancellationToken.None));
        await using var verificationContext = await services
            .GetRequiredService<IDbContextFactory<PegasusDbContext>>()
            .CreateDbContextAsync();
        var association = Assert.Single(await verificationContext.IntakeManualAssociations
            .AsNoTracking()
            .Where(item => item.IntakeReceiptId == completed.ProcessedReceiptId)
            .ToListAsync());
        Assert.Equal(existingCaseId, association.CaseId);

        events.Clear();
        await processor.ExecuteAsync(received.StagedReceiptId);
        Assert.Equal(["allocation"], events);
        Assert.Equal(existingCaseId, allocation.CurrentCaseIdSeen);
    }

    private static ProcessQueuedIntake CreateMailAssociationProcessor(
        IServiceProvider services,
        IIntakeWorkStore workStore,
        IIntakeArtifactStore artifactStore,
        ProcessIntake processIntake,
        IAutomaticCaseAssociationStore principalAssociationStore,
        IAllocateIntake allocateIntake,
        TimeProvider clock,
        AssociateRetainedMailWithCase? automaticMailCaseAssociation,
        IImageIntakeAutomation? imageIntakeAutomation = null,
        PromoteAssociatedIntakeCaseEvidence? promoteAssociatedCaseEvidence = null) => new(
            workStore,
            artifactStore,
            processIntake,
            services.GetRequiredService<IIntakeReceiptQueries>(),
            services.GetRequiredService<ICreateTriageFromIntake>(),
            services.GetRequiredService<ITriagePrincipalGate>(),
            principalAssociationStore,
            allocateIntake,
            clock,
            services.GetRequiredService<IIntakeOcrOperationStore>(),
            imageIntakeAutomation: imageIntakeAutomation,
            automaticMailCaseAssociation: automaticMailCaseAssociation,
            promoteAssociatedCaseEvidence: promoteAssociatedCaseEvidence);

    private sealed class RecordingPrincipalAssociationStore(List<string> events)
        : IAutomaticCaseAssociationStore
    {
        public Task<AutomaticCaseAssociationOutcome> AssociateFromMatchAsync(
            AutomaticCaseAssociationRequest request,
            DateTimeOffset occurredAtUtc,
            CancellationToken cancellationToken)
        {
            // The provider attempt is deliberately recorded but does not write,
            // leaving this fixture unassociated so MAIL-09 gets its exact turn.
            events.Add("provider");
            return Task.FromResult(AutomaticCaseAssociationOutcome.AlreadyAssociated);
        }
    }

    private sealed class RecordingMailEvidenceQueries(
        IAutomaticMailCaseAssociationEvidenceQueries inner,
        List<string> events) : IAutomaticMailCaseAssociationEvidenceQueries
    {
        public Task<SameMailCopies> GetCopiesAsync(Guid intakeReceiptId, CancellationToken cancellationToken) =>
            inner.GetCopiesAsync(intakeReceiptId, cancellationToken);

        public Task<AutomaticMailCaseAssociationEvidence?> GetAsync(
            Guid intakeReceiptId,
            string? photographRegistration,
            CancellationToken cancellationToken)
        {
            events.Add("mail");
            return inner.GetAsync(intakeReceiptId, photographRegistration, cancellationToken);
        }
    }

    private sealed class ObservingAllocateIntake(
        IAllocateIntake inner,
        List<string> events) : IAllocateIntake
    {
        public Guid? CurrentCaseIdSeen { get; private set; }

        public Task<IntakeAllocationResult?> AttemptAutomaticAsync(
            IntakeReceipt receipt,
            Guid evaluationId,
            CancellationToken cancellationToken = default)
        {
            events.Add("allocation");
            CurrentCaseIdSeen = receipt.CurrentCaseId;
            return inner.AttemptAutomaticAsync(receipt, evaluationId, cancellationToken);
        }

        public Task<IntakeAllocationResult> AttemptStaffCreateAsync(
            AcceptIntakeRequest request,
            CancellationToken cancellationToken = default) =>
            inner.AttemptStaffCreateAsync(request, cancellationToken);

        public Task<IntakeAllocationResult> RetryAsync(
            RetryIntakeAllocationRequest request,
            CancellationToken cancellationToken = default) =>
            inner.RetryAsync(request, cancellationToken);
    }

    private sealed class MovableClock(DateTimeOffset startUtc) : TimeProvider
    {
        private DateTimeOffset now = startUtc;

        public override DateTimeOffset GetUtcNow() => now;

        public void Advance(TimeSpan duration) => now = now.Add(duration);
    }

    /// <summary>Runs <paramref name="before"/> between the processor's reads and its allocation.</summary>
    private sealed class AllocatesAfter(IAllocateIntake inner, Func<Task> before) : IAllocateIntake
    {
        public async Task<IntakeAllocationResult?> AttemptAutomaticAsync(
            IntakeReceipt receipt,
            Guid evaluationId,
            CancellationToken cancellationToken = default)
        {
            await before();
            return await inner.AttemptAutomaticAsync(receipt, evaluationId, cancellationToken);
        }

        public Task<IntakeAllocationResult> AttemptStaffCreateAsync(
            AcceptIntakeRequest request,
            CancellationToken cancellationToken = default) =>
            inner.AttemptStaffCreateAsync(request, cancellationToken);

        public Task<IntakeAllocationResult> RetryAsync(
            RetryIntakeAllocationRequest request,
            CancellationToken cancellationToken = default) =>
            inner.RetryAsync(request, cancellationToken);
    }

    private sealed class NoOpAllocateIntake : IAllocateIntake
    {
        public Task<IntakeAllocationResult?> AttemptAutomaticAsync(
            IntakeReceipt receipt,
            Guid evaluationId,
            CancellationToken cancellationToken = default) =>
            Task.FromResult<IntakeAllocationResult?>(null);

        public Task<IntakeAllocationResult> AttemptStaffCreateAsync(
            AcceptIntakeRequest request,
            CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<IntakeAllocationResult> RetryAsync(
            RetryIntakeAllocationRequest request,
            CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
    }

    private sealed class RetainingWorkStore(
        IIntakeWorkStore inner,
        IServiceProvider services) : IIntakeWorkStore
    {
        /// <summary>
        /// The In-Reply-To and References identities the next retained
        /// message carries, as the reader keeps them.
        /// </summary>
        public IReadOnlyList<string> ReplyIdentities { get; set; } = [];

        /// <summary>The conversation the next retained message joins; null gives it its own.</summary>
        public string? ConversationIdentity { get; set; }

        public Task<IntakeStagedReceipt?> FindBySourceIdentityAsync(IntakeSourceIdentity sourceIdentity, CancellationToken cancellationToken) => inner.FindBySourceIdentityAsync(sourceIdentity, cancellationToken);
        public Task<ReceivedIntake> ReceiveAsync(IntakeStagedReceipt receipt, string operationKey, CancellationToken cancellationToken) => inner.ReceiveAsync(receipt, operationKey, cancellationToken);
        public Task<IntakeWorkItem?> ClaimDispatchAsync(DateTimeOffset nowUtc, TimeSpan leaseDuration, CancellationToken cancellationToken) => inner.ClaimDispatchAsync(nowUtc, leaseDuration, cancellationToken);
        public Task<IntakeWorkItem?> ClaimDispatchAsync(Guid stagedReceiptId, DateTimeOffset nowUtc, TimeSpan leaseDuration, CancellationToken cancellationToken) => inner.ClaimDispatchAsync(stagedReceiptId, nowUtc, leaseDuration, cancellationToken);
        public Task MarkDispatchedAsync(Guid workItemId, string leaseToken, DateTimeOffset nowUtc, CancellationToken cancellationToken) => inner.MarkDispatchedAsync(workItemId, leaseToken, nowUtc, cancellationToken);
        public Task ReleaseDispatchAsync(Guid workItemId, string leaseToken, DateTimeOffset dueAtUtc, CancellationToken cancellationToken) => inner.ReleaseDispatchAsync(workItemId, leaseToken, dueAtUtc, cancellationToken);
        public Task<(IntakeWorkItem WorkItem, IntakeStagedReceipt Receipt)?> ClaimProcessingAsync(Guid stagedReceiptId, DateTimeOffset nowUtc, TimeSpan leaseDuration, CancellationToken cancellationToken) => inner.ClaimProcessingAsync(stagedReceiptId, nowUtc, leaseDuration, cancellationToken);

        public Task CompleteProcessingAsync(Guid workItemId, string leaseToken, DateTimeOffset completedAtUtc, CancellationToken cancellationToken) => inner.CompleteProcessingAsync(workItemId, leaseToken, completedAtUtc, cancellationToken);

        public async Task<IntakeEvaluationRevision> RecordEvaluationAsync(
            Guid workItemId,
            string leaseToken,
            Guid processedReceiptId,
            DateTimeOffset completedAtUtc,
            bool isReevaluation,
            CancellationToken cancellationToken)
        {
            var result = await inner.RecordEvaluationAsync(workItemId, leaseToken, processedReceiptId, completedAtUtc, isReevaluation, cancellationToken);
            await using var scope = services.CreateAsyncScope();
            var receipt = Assert.IsType<IntakeReceipt>(await scope.ServiceProvider
                .GetRequiredService<IIntakeReceiptQueries>()
                .GetAsync(processedReceiptId, cancellationToken));
            await AllocationTestData.SeedRetainedMessageForReceiptAsync(
                services,
                receipt,
                ReplyIdentities,
                ConversationIdentity);
            return result;
        }

        public Task<IntakeEvaluationRevision?> GetCompletedEvaluationAsync(Guid stagedReceiptId, CancellationToken cancellationToken) => inner.GetCompletedEvaluationAsync(stagedReceiptId, cancellationToken);
        public Task RetryProcessingAsync(Guid workItemId, string leaseToken, DateTimeOffset dueAtUtc, string failureCode, bool terminal, CancellationToken cancellationToken) => inner.RetryProcessingAsync(workItemId, leaseToken, dueAtUtc, failureCode, terminal, cancellationToken);
        public Task RetryProcessingAsync(Guid workItemId, string leaseToken, DateTimeOffset dueAtUtc, string failureCode, bool terminal, long observedLinkStamp, DateTimeOffset nowUtc, CancellationToken cancellationToken) => inner.RetryProcessingAsync(workItemId, leaseToken, dueAtUtc, failureCode, terminal, observedLinkStamp, nowUtc, cancellationToken);
        public Task MarkPoisonedAsync(Guid stagedReceiptId, DateTimeOffset failedAtUtc, CancellationToken cancellationToken) => inner.MarkPoisonedAsync(stagedReceiptId, failedAtUtc, cancellationToken);
        public Task<int> RecoverInterruptedWorkAsync(DateTimeOffset nowUtc, DateTimeOffset staleDispatchedBeforeUtc, int maximumItems, CancellationToken cancellationToken) => inner.RecoverInterruptedWorkAsync(nowUtc, staleDispatchedBeforeUtc, maximumItems, cancellationToken);
        public Task<Guid?> FindStagedReceiptIdForReceiptAsync(Guid intakeReceiptId, CancellationToken cancellationToken) => inner.FindStagedReceiptIdForReceiptAsync(intakeReceiptId, cancellationToken);
        public Task<Guid?> FindStagedReceiptIdForLinkAsync(Guid intakeReceiptId, CancellationToken cancellationToken) => inner.FindStagedReceiptIdForLinkAsync(intakeReceiptId, cancellationToken);
    }

    private sealed class RecordingImageReceipt : IImageIntakeAutomation
    {
        public List<Guid?> CurrentCaseIds { get; } = [];
        public Task<ImageIntakeAutomationOutcome> ApplyAsync(IntakeReceipt receipt, CancellationToken cancellationToken)
        {
            CurrentCaseIds.Add(receipt.CurrentCaseId);
            return Task.FromResult(new ImageIntakeAutomationOutcome(receipt));
        }

        public Task<string?> ReadMailedPhotographsAsync(IntakeReceipt receipt, CancellationToken cancellationToken) =>
            Task.FromResult<string?>(null);
    }

    private sealed class AssociationCommittedBeforeResponse(IAutomaticCaseAssociationStore inner) : IAutomaticCaseAssociationStore
    {
        public async Task<AutomaticCaseAssociationOutcome> AssociateFromMatchAsync(
            AutomaticCaseAssociationRequest request, DateTimeOffset occurredAtUtc, CancellationToken cancellationToken)
        {
            await inner.AssociateFromMatchAsync(request, occurredAtUtc, cancellationToken);
            return AutomaticCaseAssociationOutcome.AlreadyAssociated;
        }
    }

    private sealed class FirstAssociationLost(IAutomaticCaseAssociationStore inner) : IAutomaticCaseAssociationStore
    {
        public int Calls { get; private set; }
        public Task<AutomaticCaseAssociationOutcome> AssociateFromMatchAsync(
            AutomaticCaseAssociationRequest request, DateTimeOffset occurredAtUtc, CancellationToken cancellationToken)
        {
            if (++Calls == 1)
            {
                throw new TimeoutException("Injected transient association write failure.");
            }
            return inner.AssociateFromMatchAsync(request, occurredAtUtc, cancellationToken);
        }
    }

    private sealed class FirstAutomaticAllocationLost(IAllocateIntake inner) : IAllocateIntake
    {
        private int automaticCalls;

        public int AutomaticCalls => automaticCalls;

        public Task<IntakeAllocationResult?> AttemptAutomaticAsync(
            IntakeReceipt receipt,
            Guid evaluationId,
            CancellationToken cancellationToken = default)
        {
            // The first automatic attempt is lost before it persists anything,
            // mirroring a transient allocation-begin failure after evaluation.
            if (Interlocked.Increment(ref automaticCalls) == 1)
            {
                throw new TimeoutException("Injected transient allocation-begin failure.");
            }

            return inner.AttemptAutomaticAsync(receipt, evaluationId, cancellationToken);
        }

        public Task<IntakeAllocationResult> AttemptStaffCreateAsync(
            AcceptIntakeRequest request,
            CancellationToken cancellationToken = default) =>
            inner.AttemptStaffCreateAsync(request, cancellationToken);

        public Task<IntakeAllocationResult> RetryAsync(
            RetryIntakeAllocationRequest request,
            CancellationToken cancellationToken = default) =>
            inner.RetryAsync(request, cancellationToken);
    }

    [Fact]
    public async Task MissingTypeAndDisabledPrincipalUseExactTaxonomy()
    {
        using var factory = new IntakeWebApplicationFactory();
        var missingType = await AllocationTestData.StoreDefinitiveReceiptAsync(
            factory.Services,
            null,
            "ANY");
        var disabledCode = "DISABLED";
        await AllocationTestData.SeedPrincipalAsync(factory.Services, disabledCode, isActive: false);
        var disabled = await AllocationTestData.StoreDefinitiveReceiptAsync(
            factory.Services,
            CaseType.Inspection,
            disabledCode);
        await using var scope = factory.Services.CreateAsyncScope();
        var allocate = scope.ServiceProvider.GetRequiredService<IAllocateIntake>();
        var missingTypeResult = await allocate.AttemptAutomaticAsync(scope.ServiceProvider, missingType.Id, Guid.NewGuid());
        var disabledResult = await allocate.AttemptAutomaticAsync(scope.ServiceProvider, disabled.Id, Guid.NewGuid());

        Assert.Equal(IntakeAllocationFailureKind.CaseTypeUnavailable, missingTypeResult?.State.FailureKind);
        Assert.Equal(IntakeAllocationRecoveryDisposition.ManualReview, missingTypeResult?.State.RecoveryDisposition);
        Assert.Equal(IntakeAllocationFailureKind.PrincipalUnavailable, disabledResult?.State.FailureKind);
        Assert.Equal(IntakeAllocationRecoveryDisposition.RetryAfterCorrection, disabledResult?.State.RecoveryDisposition);
        Assert.Equal(0, await AllocationTestData.CountAsync(factory.Services, "Cases"));
    }

    [Fact]
    public async Task ConcurrencyAndUnexpectedFailuresUseExactTaxonomyAndOneStructuredLogEach()
    {
        using var factory = new IntakeWebApplicationFactory();
        await AllocationTestData.SeedPrincipalAsync(factory.Services, "FAULTS");
        var concurrencyReceipt = await AllocationTestData.StoreDefinitiveReceiptAsync(
            factory.Services,
            CaseType.Inspection,
            "FAULTS");
        var unexpectedReceipt = await AllocationTestData.StoreDefinitiveReceiptAsync(
            factory.Services,
            CaseType.Inspection,
            "FAULTS");
        var logs = new CapturingLogger<EfIntakeAllocationStore>();

        async Task<IntakeAllocationResult?> ExecuteAsync(Guid receiptId, Exception exception)
        {
            await using var scope = factory.Services.CreateAsyncScope();
            var store = new EfIntakeAllocationStore(
                scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>(),
                logs);
            return await new AllocateIntake(
                    scope.ServiceProvider.GetRequiredService<IIntakeReceiptQueries>(),
                    store,
                    new ThrowingAcceptIntake(exception),
                    scope.ServiceProvider.GetRequiredService<TimeProvider>())
                .AttemptAutomaticAsync(scope.ServiceProvider, receiptId, Guid.NewGuid());
        }

        var concurrency = await ExecuteAsync(
            concurrencyReceipt.Id,
            new IntakeVersionConflictException());
        var unexpected = await ExecuteAsync(
            unexpectedReceipt.Id,
            new InvalidOperationException("test-only acceptance fault"));

        Assert.Equal(IntakeAllocationFailureKind.ConcurrencyConflict, concurrency?.State.FailureKind);
        Assert.Equal(IntakeAllocationRecoveryDisposition.ReloadThenRetry, concurrency?.State.RecoveryDisposition);
        Assert.Equal(IntakeAllocationFailureKind.Unexpected, unexpected?.State.FailureKind);
        Assert.Equal(IntakeAllocationRecoveryDisposition.ReloadThenRetry, unexpected?.State.RecoveryDisposition);
        Assert.Equal(2, logs.Entries.Count(entry => entry.EventId.Id == 4721));
        Assert.All(
            logs.Entries.Where(entry => entry.EventId.Id == 4721),
            entry =>
            {
                Assert.Contains("ReceiptId", entry.Properties.Keys);
                Assert.Contains("CaseType", entry.Properties.Keys);
                Assert.Contains("FailureKind", entry.Properties.Keys);
                Assert.NotNull(entry.Exception);
            });
        Assert.Equal(2, await AllocationTestData.FailedAllocationEventCountAsync(factory.Services));
        Assert.Equal(0, await AllocationTestData.CountAsync(factory.Services, "Cases"));
    }

    [Fact]
    public async Task ConcurrentAutomaticAuditAndInspectionAllocationsForOnePrincipalBothSucceed()
    {
        // The live shape of 2026-08-27 — two automatic acceptances
        // for one principal overlapping under Serializable, one of them a
        // standalone Audit — must converge on two cases. Any allocation
        // failure is reported with the exception the store logged, which is
        // exactly what production could not keep.
        using var factory = new IntakeWebApplicationFactory();
        await AllocationTestData.SeedPrincipalAsync(factory.Services, "PAIRED");
        var logs = new CapturingLogger<EfIntakeAllocationStore>();
        const int rounds = 6;

        async Task<IntakeAllocationResult?> AllocateAsync(Guid receiptId)
        {
            await using var scope = factory.Services.CreateAsyncScope();
            var services = scope.ServiceProvider;
            return await new AllocateIntake(
                    services.GetRequiredService<IIntakeReceiptQueries>(),
                    new EfIntakeAllocationStore(
                        services.GetRequiredService<IDbContextFactory<PegasusDbContext>>(),
                        logs),
                    services.GetRequiredService<IAcceptIntake>(),
                    services.GetRequiredService<TimeProvider>(),
                    services.GetRequiredService<IStandaloneAuditEvidenceQueries>())
                .AttemptAutomaticAsync(services, receiptId, Guid.NewGuid());
        }

        for (var round = 0; round < rounds; round++)
        {
            var inspection = await AllocationTestData.StoreDefinitiveReceiptAsync(
                factory.Services,
                CaseType.InspectionAndAudit,
                "PAIRED");
            var audit = await AllocationTestData.StoreDefinitiveReceiptAsync(
                factory.Services,
                CaseType.Audit,
                "PAIRED");
            await AllocationTestData.SeedAutomaticAuditEvidenceAsync(factory.Services, audit.Id);

            var inspectionAllocation = AllocateAsync(inspection.Id);
            var auditAllocation = AllocateAsync(audit.Id);
            var results = await Task.WhenAll(inspectionAllocation, auditAllocation);

            if (results.Any(result => result?.State.Status != IntakeAllocationProjectionStatus.Succeeded))
            {
                Assert.Fail(
                    $"Round {round}: "
                    + string.Join(", ", results.Select(result =>
                        $"{result?.State.Status}/{result?.State.FailureKind}/{result?.State.RecoveryDisposition}"))
                    + Environment.NewLine
                    + string.Join(
                        Environment.NewLine,
                        logs.Entries
                            .Where(entry => entry.EventId.Id == 4721)
                            .Select(entry => entry.Exception?.ToString())));
            }
            Assert.StartsWith("a.", (await auditAllocation)!.State.CaseReference, StringComparison.Ordinal);
        }

        Assert.Equal(rounds * 2, await AllocationTestData.CountAsync(factory.Services, "Cases"));
    }

    /// <summary>
    /// The store refuses the second copy of an e-mail once the first has
    /// committed its Case, whatever its caller read before: the automatic
    /// route and the Automation Actor are refused, and a member of staff is
    /// not.
    /// </summary>
    [Fact]
    public async Task ACopyIsRefusedACaseOnceTheOtherHoldsOne()
    {
        using var factory = new IntakeWebApplicationFactory();
        await AllocationTestData.SeedPrincipalAsync(factory.Services, "COPIED");
        var first = await AllocationTestData.StoreDefinitiveReceiptAsync(
            factory.Services, CaseType.Inspection, "COPIED");
        var second = await AllocationTestData.StoreDefinitiveReceiptAsync(
            factory.Services, CaseType.Inspection, "COPIED");
        await AllocationTestData.RetainCopyAsync(
            factory.Services, first.SourceIdentity.ExternalReceiptToken, "first", "<COPIED@EXAMPLE.TEST>");
        await AllocationTestData.RetainCopyAsync(
            factory.Services, second.SourceIdentity.ExternalReceiptToken, "second", "<COPIED@EXAMPLE.TEST>");
        await using var scope = factory.Services.CreateAsyncScope();
        var accept = scope.ServiceProvider.GetRequiredService<IAcceptIntake>();
        var worker = ActionActor.SystemWorker("system-worker:intake-processing");

        Task<CaseAcceptanceOutcome> AcceptAsync(IntakeReceipt receipt, ActionActor actor) => accept.ExecuteAsync(
            new(
                receipt.Id,
                receipt.Version,
                actor,
                $"copy-accept:{receipt.Id:N}:{actor.Kind}",
                CaseType.Inspection,
                "COPIED",
                new CaseCompleteness(InstructionComplete: true, ImagesComplete: false)),
            CancellationToken.None);

        await AcceptAsync(first, worker);
        var refused = await Assert.ThrowsAsync<IntakeAssociationConflictException>(
            () => AcceptAsync(second, worker));
        Assert.Equal(IntakeAssociationMessages.AlreadyHasCase, refused.Message);
        await Assert.ThrowsAsync<IntakeAssociationConflictException>(
            () => AcceptAsync(second, ActionActor.Automation("automation-copy-test")));
        Assert.Equal(1, await AllocationTestData.CountAsync(factory.Services, "Cases"));

        await AcceptAsync(
            second,
            ActionActor.Staff(DevelopmentOfflineIdentity.AdministratorId, [StaffRole.Administrator]));
        Assert.Equal(2, await AllocationTestData.CountAsync(factory.Services, "Cases"));
    }

    /// <summary>
    /// Two copies of one instruction allocated at the same time make one Case:
    /// both find no match, and the check under the sequence lock sees the
    /// other's commit.
    /// </summary>
    [Fact]
    public async Task TwoCopiesOfOneInstructionAllocatedTogetherMakeOneCase()
    {
        using var factory = new IntakeWebApplicationFactory();
        await AllocationTestData.SeedPrincipalAsync(factory.Services, "TOGETHER");
        const int rounds = 6;

        async Task<bool> AllocatesAsync(Guid receiptId)
        {
            await using var scope = factory.Services.CreateAsyncScope();
            try
            {
                var result = await scope.ServiceProvider.GetRequiredService<IAllocateIntake>()
                    .AttemptAutomaticAsync(scope.ServiceProvider, receiptId, Guid.NewGuid());
                return result?.State.Status == IntakeAllocationProjectionStatus.Succeeded;
            }
            catch (IntakeAssociationConflictException)
            {
                return false;
            }
        }

        for (var round = 0; round < rounds; round++)
        {
            var identity = $"<TOGETHER-{round}@EXAMPLE.TEST>";
            var first = await AllocationTestData.StoreDefinitiveReceiptAsync(
                factory.Services, CaseType.Inspection, "TOGETHER");
            var second = await AllocationTestData.StoreDefinitiveReceiptAsync(
                factory.Services, CaseType.Inspection, "TOGETHER");
            await AllocationTestData.RetainCopyAsync(
                factory.Services, first.SourceIdentity.ExternalReceiptToken, "first", identity);
            await AllocationTestData.RetainCopyAsync(
                factory.Services, second.SourceIdentity.ExternalReceiptToken, "second", identity);

            var allocated = await Task.WhenAll(AllocatesAsync(first.Id), AllocatesAsync(second.Id));

            Assert.Single(allocated, made => made);
            Assert.Equal(round + 1, await AllocationTestData.CountAsync(factory.Services, "Cases"));
        }
    }

    [Fact]
    public async Task DistinctParallelRetriesResolveToOneCaseAggregate()
    {
        // Convergence under contention, repeatedly — not merely no-throw once
        // in isolation. The per-receipt allocation lock makes the previously
        // deadlocking interleaving queue instead, so no round may fail or
        // fork a second aggregate.
        using var factory = new IntakeWebApplicationFactory();
        var actor = ActionActor.Staff(
            DevelopmentOfflineIdentity.AdministratorId,
            [StaffRole.Administrator]);
        string[] principals = ["PARA", "PARB", "PARC", "PARD", "PARE"];

        for (var round = 0; round < principals.Length; round++)
        {
            var receipt = await AllocationTestData.StoreDefinitiveReceiptAsync(
                factory.Services,
                CaseType.Inspection,
                principals[round]);
            IntakeAllocationResult? failed;
            await using (var scope = factory.Services.CreateAsyncScope())
            {
                failed = await scope.ServiceProvider.GetRequiredService<IAllocateIntake>()
                    .AttemptAutomaticAsync(scope.ServiceProvider, receipt.Id, Guid.NewGuid());
            }
            await AllocationTestData.SeedPrincipalAsync(factory.Services, principals[round]);

            async Task<IntakeAllocationResult> RetryAsync(string key)
            {
                await using var scope = factory.Services.CreateAsyncScope();
                return await scope.ServiceProvider.GetRequiredService<IAllocateIntake>().RetryAsync(new(
                    receipt.Id,
                    receipt.Version,
                    failed!.State.AttemptId,
                    actor,
                    key,
                    "Parallel reasoned retry."));
            }

            var operationKeys = new[]
            {
                $"parallel-a:{Guid.NewGuid():N}",
                $"parallel-b:{Guid.NewGuid():N}"
            };
            var results = await Task.WhenAll(operationKeys.Select(RetryAsync));

            // A suppressed retry can return Pending when its bounded wait ends
            // before the owner records the outcome. Once both calls have
            // finished, replay that same operation to observe the final result.
            for (var index = 0; index < results.Length; index++)
            {
                if (results[index].State.Status == IntakeAllocationProjectionStatus.Pending)
                {
                    results[index] = await RetryAsync(operationKeys[index]);
                }
            }

            Assert.All(results, result =>
                Assert.Equal(IntakeAllocationProjectionStatus.Succeeded, result.State.Status));
            Assert.Single(results.Select(result => result.State.CaseId).Distinct());
            Assert.Equal(round + 1, await AllocationTestData.CountAsync(factory.Services, "Cases"));
            Assert.Equal(round + 1, await AllocationTestData.CountAsync(factory.Services, "CaseIntakeLinks"));
            Assert.Equal(round + 1, await AllocationTestData.CountAsync(factory.Services, "CaseSequences"));
            // Each accepted Case carries its custody work item, its automatic
            // DVLA/DVSA lookup work item and its one automatic Glass's valuation
            // request; a forked aggregate would add more.
            Assert.Equal(3 * (round + 1), await AllocationTestData.CountAsync(factory.Services, "ExternalWorkItems"));
        }
    }

    private sealed class AfterCommitAcceptIntake(IAcceptIntake inner, bool cancel) : IAcceptIntake
    {
        public async Task<CaseAcceptanceOutcome> ExecuteAsync(
            AcceptIntakeRequest request,
            CancellationToken cancellationToken)
        {
            _ = await inner.ExecuteAsync(request, cancellationToken);
            if (cancel)
            {
                throw new OperationCanceledException("test-only post-commit cancellation");
            }

            throw new InvalidOperationException("test-only post-commit observer failure");
        }
    }
}

internal sealed class ThrowingAcceptIntake(Exception exception) : IAcceptIntake
{
    public Task<CaseAcceptanceOutcome> ExecuteAsync(
        AcceptIntakeRequest request,
        CancellationToken cancellationToken) => Task.FromException<CaseAcceptanceOutcome>(exception);
}

[Trait("Category", "SqlServer")]
public sealed class IntakeAllocationConsumerTests
{
    [Fact]
    public async Task SuccessfulFormalAllocationReplayDoesNotAlterAnExistingTriage()
    {
        using var factory = new IntakeWebApplicationFactory(
            "Development",
            true,
            useIntegrationTestAuthentication: true,
            initializeDevelopmentOffline: false);
        await AllocationTestData.SeedPrincipalAsync(factory.Services, "QDOS");
        var triageEmail = IntakeTestEvidence.CreateEmail(
            "engineer-triage.eml",
            "Good morning\r\n\r\nPlease see the attached images to determine if the vehicle is repairable or a total loss. We have noted the vehicle as roadworthy.",
            subject: "Engineer Triage - Our Claim Reference : 46246/1 - Vehicle Registration : AB12CDE");

        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var source = new IntakeSource(
                triageEmail.FileName,
                triageEmail.MediaType,
                triageEmail.Content,
                scope.ServiceProvider.GetRequiredService<TimeProvider>().GetUtcNow(),
                "system-worker:approved-inbox-poller",
                new(IntakeSourceChannel.Mailbox, Guid.NewGuid().ToString("N")));
            _ = await AllocationTestData.SubmitAndProcessAsync(
                scope.ServiceProvider,
                source,
                $"mailbox-submit:{Guid.NewGuid():N}");
        }
        // The Triage Case is a Case row of its own.
        Assert.Equal(1, await AllocationTestData.CountAsync(factory.Services, "Cases"));
        Assert.Equal(1, await AllocationTestData.CountAsync(factory.Services, "Triage"));

        var formalReceipt = await AllocationTestData.StoreDefinitiveReceiptAsync(
            factory.Services,
            CaseType.Inspection,
            "QDOS");
        var evaluationId = Guid.NewGuid();
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var allocate = scope.ServiceProvider.GetRequiredService<IAllocateIntake>();
            var first = Assert.IsType<IntakeAllocationResult>(
                await allocate.AttemptAutomaticAsync(scope.ServiceProvider, formalReceipt.Id, evaluationId));
            Assert.Equal(IntakeAllocationProjectionStatus.Succeeded, first.State.Status);
            Assert.Null(await allocate.AttemptAutomaticAsync(scope.ServiceProvider, formalReceipt.Id, evaluationId));

            var receipt = Assert.IsType<IntakeReceipt>(
                await scope.ServiceProvider.GetRequiredService<IIntakeReceiptQueries>()
                    .GetAsync(formalReceipt.Id, CancellationToken.None));
            var retry = await allocate.RetryAsync(new(
                receipt.Id,
                receipt.Version,
                first.State.AttemptId,
                ActionActor.Staff(
                    DevelopmentOfflineIdentity.AdministratorId,
                    [StaffRole.Administrator]),
                $"allocation-retry:{Guid.NewGuid():N}",
                "Successful allocation replay must not alter the existing Triage."));
            Assert.Equal(IntakeAllocationProjectionStatus.Succeeded, retry.State.Status);
            Assert.True(retry.IsSuppressed);
            Assert.Single(await scope.ServiceProvider.GetRequiredService<ITriageQueries>()
                .ListAsync(null, CancellationToken.None));
        }

        // The formal Case beside the Triage Case.
        Assert.Equal(2, await AllocationTestData.CountAsync(factory.Services, "Cases"));
        Assert.Equal(1, await AllocationTestData.CountAsync(factory.Services, "Triage"));
    }
    [Fact]
    public async Task ReceivedProjectionSeparatesProcessingDecisionFromFailedAllocation()
    {
        using var factory = new IntakeWebApplicationFactory();
        var receipt = await AllocationTestData.StoreDefinitiveReceiptAsync(
            factory.Services,
            CaseType.InspectionAndAudit,
            "ABSENT");
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<IAllocateIntake>()
                .AttemptAutomaticAsync(scope.ServiceProvider, receipt.Id, Guid.NewGuid());
        }

        KeysetPage<IntakeReceiptSummary> page;
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            page = await scope.ServiceProvider.GetRequiredService<IIntakeReceiptQueries>()
                .ListByCursorAsync(null, null, 25, CancellationToken.None);
        }

        var row = Assert.Single(page.Items, item => item.Id == receipt.Id);
        Assert.Equal(IntakeDecision.CaseCreated, row.Decision);
        Assert.Null(row.CaseId);
        Assert.Equal(
            IntakeAllocationProjectionStatus.FailedRecoverable,
            row.AllocationState?.Status);
        Assert.Equal(CaseType.InspectionAndAudit, row.AllocationState?.AttemptedCaseType);
        Assert.Equal("failed_recoverable", IntakeMcpTools.AllocationCode(row));

        await AllocationTestData.SeedRetainedMessageForReceiptAsync(factory.Services, receipt);
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var retained = Assert.Single((await scope.ServiceProvider
                .GetRequiredService<IRetainedMailQueries>()
                .ListAsync(new(null, MailFolderScope.Inbox), 1, 25, CancellationToken.None)).Items);
            Assert.Equal(IntakeDecision.CaseCreated, retained.ProcessingOutcome);
            Assert.Null(retained.CaseId);
            Assert.Null(retained.CaseReference);
            Assert.Equal(IntakeAllocationProjectionStatus.FailedRecoverable, retained.AllocationState?.Status);

            var dashboard = scope.ServiceProvider.GetRequiredService<IDashboardQueries>();
            var stages = await dashboard.GetCaseStageCountsAsync(CancellationToken.None);
            Assert.Equal(new(0, 0, 0, 0), stages);
        }

        using var mcpFactory = AutomationMcpTestSupport.WithAutomationMcp(factory);
        using var client = mcpFactory.CreateClient();
        var accessToken = await AutomationMcpTestSupport.RequestTokenAsync(client, AutomationMcp.IntakeScope);

        using (var response = await AutomationMcpTestSupport.PostMcpAsync(
            client,
            accessToken,
            AutomationMcpTestSupport.ToolCallPayload(
                1,
                "pegasus_intake_queue_list",
                new { page = 1, pageSize = 25 })))
        {
            using var document = await AutomationMcpTestSupport.ReadJsonRpcAsync(response);
            var item = Assert.Single(
                document.RootElement.GetProperty("result").GetProperty("structuredContent")
                    .GetProperty("items").EnumerateArray());
            Assert.Equal(receipt.Id, item.GetProperty("receiptId").GetGuid());
            Assert.Equal("case_created", item.GetProperty("processingDecision").GetString());
            Assert.Equal("failed_recoverable", item.GetProperty("allocationStatus").GetString());
            Assert.False(item.TryGetProperty("caseId", out var failedCaseId) && failedCaseId.ValueKind != JsonValueKind.Null);
            Assert.False(item.TryGetProperty("caseReference", out var failedCaseReference) && failedCaseReference.ValueKind != JsonValueKind.Null);
        }

        await AllocationTestData.SeedPrincipalAsync(factory.Services, "ABSENT");
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var current = Assert.IsType<IntakeReceipt>(
                await scope.ServiceProvider.GetRequiredService<IIntakeReceiptQueries>()
                    .GetAsync(receipt.Id, CancellationToken.None));
            var failed = Assert.IsType<IntakeAllocationState>(current.AllocationState);
            var retry = await scope.ServiceProvider.GetRequiredService<IAllocateIntake>().RetryAsync(new(
                current.Id,
                current.Version,
                failed.AttemptId,
                ActionActor.Staff(
                    DevelopmentOfflineIdentity.AdministratorId,
                    [StaffRole.Administrator]),
                $"allocation-retry:{Guid.NewGuid():N}",
                "Principal was corrected for the MCP queue projection proof."));
            Assert.Equal(IntakeAllocationProjectionStatus.Succeeded, retry.State.Status);
        }

        using (var response = await AutomationMcpTestSupport.PostMcpAsync(
            client,
            accessToken,
            AutomationMcpTestSupport.ToolCallPayload(
                2,
                "pegasus_intake_queue_list",
                new { page = 1, pageSize = 25 })))
        {
            using var document = await AutomationMcpTestSupport.ReadJsonRpcAsync(response);
            var item = Assert.Single(
                document.RootElement.GetProperty("result").GetProperty("structuredContent")
                    .GetProperty("items").EnumerateArray());
            Assert.Equal(receipt.Id, item.GetProperty("receiptId").GetGuid());
            Assert.Equal("case_created", item.GetProperty("processingDecision").GetString());
            Assert.Equal("case_created", item.GetProperty("allocationStatus").GetString());
            Assert.NotEqual(Guid.Empty, item.GetProperty("caseId").GetGuid());
            Assert.False(string.IsNullOrWhiteSpace(item.GetProperty("caseReference").GetString()));
        }
    }

    [Fact]
    public async Task FailedFormalAllocationAndRetryDoNotAlterAnExistingTriage()
    {
        using var factory = new IntakeWebApplicationFactory(
            "Development",
            true,
            useIntegrationTestAuthentication: true,
            initializeDevelopmentOffline: false);
        await AllocationTestData.SeedPrincipalAsync(factory.Services, "QDOS");
        var triageEmail = IntakeTestEvidence.CreateEmail(
            "engineer-triage.eml",
            "Good morning\r\n\r\nPlease see the attached images to determine if the vehicle is repairable or a total loss. We have noted the vehicle as roadworthy.",
            subject: "Engineer Triage - Our Claim Reference : 46246/1 - Vehicle Registration : AB12CDE");
        var triageToken = Guid.NewGuid().ToString("N");

        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var source = new IntakeSource(
                triageEmail.FileName,
                triageEmail.MediaType,
                triageEmail.Content,
                scope.ServiceProvider.GetRequiredService<TimeProvider>().GetUtcNow(),
                "system-worker:approved-inbox-poller",
                new(IntakeSourceChannel.Mailbox, triageToken));
            var firstTriageReceipt = await AllocationTestData.SubmitAndProcessAsync(
                scope.ServiceProvider, source, $"mailbox-submit:{Guid.NewGuid():N}");
            var replayedTriageReceipt = await AllocationTestData.SubmitAndProcessAsync(
                scope.ServiceProvider, source, $"mailbox-submit:{Guid.NewGuid():N}");
            Assert.Equal(firstTriageReceipt, replayedTriageReceipt);
        }
        Assert.Equal(1, await AllocationTestData.CountAsync(factory.Services, "Triage"));

        await AllocationTestData.DisableQdosAsync(factory.Services);
        var formalReceipt = await AllocationTestData.StoreDefinitiveReceiptAsync(
            factory.Services, CaseType.Inspection, "QDOS");
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var failed = Assert.IsType<IntakeAllocationResult>(
                await scope.ServiceProvider.GetRequiredService<IAllocateIntake>()
                    .AttemptAutomaticAsync(scope.ServiceProvider, formalReceipt.Id, Guid.NewGuid()));
            Assert.Equal(IntakeAllocationFailureKind.PrincipalUnavailable, failed.State.FailureKind);
            Assert.Equal(IntakeAllocationProjectionStatus.FailedRecoverable, failed.State.Status);
            Assert.Single(await scope.ServiceProvider.GetRequiredService<ITriageQueries>()
                .ListAsync(null, CancellationToken.None));
        }
        // Only the Triage Case: the failed allocation created no Case.
        Assert.Equal(1, await AllocationTestData.CountAsync(factory.Services, "Cases"));

        await AllocationTestData.SeedPrincipalAsync(factory.Services, "QDOS");
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var receipt = Assert.IsType<IntakeReceipt>(
                await scope.ServiceProvider.GetRequiredService<IIntakeReceiptQueries>()
                    .GetAsync(formalReceipt.Id, CancellationToken.None));
            var failed = Assert.IsType<IntakeAllocationState>(receipt.AllocationState);
            var retry = await scope.ServiceProvider.GetRequiredService<IAllocateIntake>().RetryAsync(new(
                receipt.Id,
                receipt.Version,
                failed.AttemptId,
                ActionActor.Staff(
                    DevelopmentOfflineIdentity.AdministratorId,
                    [StaffRole.Administrator]),
                $"allocation-retry:{Guid.NewGuid():N}",
                "Principal corrected after formal allocation failure."));
            Assert.Equal(IntakeAllocationProjectionStatus.Succeeded, retry.State.Status);
            Assert.Single(await scope.ServiceProvider.GetRequiredService<ITriageQueries>()
                .ListAsync(null, CancellationToken.None));
        }

        // The formal Case beside the Triage Case.
        Assert.Equal(2, await AllocationTestData.CountAsync(factory.Services, "Cases"));
        Assert.Equal(1, await AllocationTestData.CountAsync(factory.Services, "Triage"));
        Assert.Equal(1, await (await factory.DatabaseAsync).ScalarAsync<int>(
            "SELECT COUNT(*) FROM TriageHistory WHERE EventType = N'triage_created'"));
    }
}

internal static class AllocationTestData
{
    /// <summary>
    /// The automatic route for a receipt as it is persisted now. The port takes
    /// the receipt its caller holds; these tests change the stored receipt
    /// between calls, so each call loads it first.
    /// </summary>
    public static async Task<IntakeAllocationResult?> AttemptAutomaticAsync(
        this IAllocateIntake allocate,
        IServiceProvider services,
        Guid receiptId,
        Guid evaluationId)
    {
        var receipt = await services.GetRequiredService<IIntakeReceiptQueries>()
            .GetAsync(receiptId, CancellationToken.None)
            ?? throw new KeyNotFoundException("The intake receipt was not found.");
        return await allocate.AttemptAutomaticAsync(receipt, evaluationId);
    }

    /// <summary>
    /// Stages one source and drains it through the Worker path; the processed
    /// receipt id is what every caller reads next.
    /// </summary>
    public static async Task<Guid> SubmitAndProcessAsync(
        IServiceProvider services,
        IntakeSource source,
        string operationKey)
    {
        // Callers pass either the root provider or a scope; the submission and
        // drain services are scoped, so resolve both inside one scope here.
        await using var scope = services.CreateAsyncScope();
        var received = await scope.ServiceProvider.GetRequiredService<IIntakeSubmission>()
            .ExecuteAsync(source, operationKey);
        var evaluation = await IntakeWebDriver.DrainStagedAsync(
            scope.ServiceProvider,
            received.StagedReceiptId);
        return evaluation.ProcessedReceiptId;
    }

    public static async Task PointCompletedWorkAtReceiptAsync(
        IServiceProvider services,
        Guid stagedReceiptId,
        Guid processedReceiptId)
    {
        await using var scope = services.CreateAsyncScope();
        await using var context = await scope.ServiceProvider
            .GetRequiredService<IDbContextFactory<PegasusDbContext>>()
            .CreateDbContextAsync();
        var work = await context.IntakeWorkItems.SingleAsync(
            item => item.StagedReceiptId == stagedReceiptId);
        Assert.Equal("completed", work.State);
        work.ProcessedReceiptId = processedReceiptId;
        await context.SaveChangesAsync();
    }

    private static readonly DateTimeOffset RecordedAtUtc =
        new(2031, 8, 11, 9, 15, 0, TimeSpan.Zero);

    public static async Task<IntakeReceipt> StoreDefinitiveReceiptAsync(
        IServiceProvider services,
        CaseType? caseType,
        string principalCode,
        MailRouteEvaluationResult? routeDecision = null,
        MailClassificationResult? classificationDecision = null,
        CaseMatchEvaluationResult? caseMatchDecision = null,
        string claimantName = "Allocation Claimant",
        string claimNumber = "ALLOC-1",
        DateOnly? defaultedInspectionDate = null,
        bool includeVehicleAndIncident = false,
        string? suggestedAddress = null,
        long? vehicleMileage = null)
    {
        var mileageText = vehicleMileage?.ToString(CultureInfo.InvariantCulture);
        InstructionReviewField[] mileage = mileageText is null
            ? []
            : [new("Vehicle mileage", mileageText, [new(mileageText, IntakeEvidenceSource.DocumentContent, "instruction")], false, false)];
        InstructionReviewField[] address = suggestedAddress is null
            ? []
            : [new("Inspection address", suggestedAddress, [new(suggestedAddress, IntakeEvidenceSource.DocumentContent, "instruction")], false, false)];
        InstructionReviewField[] details = includeVehicleAndIncident
            ?
            [
                new("Vehicle make", "Renault", [new("Renault", IntakeEvidenceSource.DocumentContent, "instruction")], false, false),
                new("Vehicle model", "Captur", [new("Captur", IntakeEvidenceSource.DocumentContent, "instruction")], false, false),
                new("Date of incident", "2026-02-01", [new("2026-02-01", IntakeEvidenceSource.DocumentContent, "instruction")], false, false)
            ]
            : [];
        InstructionReviewField[] defaulted = defaultedInspectionDate is { } day
            ?
            [
                new(
                    "Inspection date",
                    day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                    [new(day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), IntakeEvidenceSource.SystemDefault, "Receipt date")],
                    true,
                    false)
            ]
            : [];
        var token = Guid.NewGuid().ToString("N");
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(token)));
        await using var scope = services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<IIntakeReceiptStore>().StoreAsync(
            new(
                "retained-qdos-instruction.pdf",
                "application/pdf",
                100,
                hash,
                new(IntakeSourceChannel.Mailbox, token),
                RecordedAtUtc,
                RecordedAtUtc,
                "QDOS allocation recovery integration test",
                IntakeDecision.CaseCreated,
                "Eligible for case allocation.",
                [],
                // A definitive instruction names its claim: without its
                // claimant and claim number the Case would start with its
                // instruction incomplete.
                [
                    new(
                        "Claimant name",
                        claimantName,
                        [new(claimantName, IntakeEvidenceSource.DocumentContent, "retained instruction")],
                        false,
                        false),
                    new(
                        "Claim number",
                        claimNumber,
                        [new(claimNumber, IntakeEvidenceSource.DocumentContent, "retained instruction")],
                        false,
                        false),
                    new(
                        "Vehicle registration",
                        "AB12CDE",
                        [new("AB12CDE", IntakeEvidenceSource.DocumentContent, "retained instruction")],
                        false,
                        false),
                    .. details,
                    .. mileage,
                    .. address,
                    .. defaulted
                ],
                new(principalCode, claimantName, claimNumber, "AB12CDE",
                    includeVehicleAndIncident ? "Renault" : null, includeVehicleAndIncident ? "Captur" : null,
                    vehicleMileage, null, includeVehicleAndIncident ? new DateOnly(2026, 2, 1) : null, suggestedAddress, defaultedInspectionDate),
                [],
                null,
                null,
                "qdos-test-reader",
                "1",
                "qdos-test-policy",
                1,
                MailRouteDecision: routeDecision ?? new(
                    MailRouteDisposition.Accepted,
                    new(principalCode, MailRouteKind.DirectPrincipal, principalCode),
                    [],
                    "Accepted allocation test route.",
                    "allocation-test-route",
                    1,
                    [new($"instructions@{principalCode.ToLowerInvariant()}.example", "outer message")],
                    [],
                    new($"instructions@{principalCode.ToLowerInvariant()}.example", "outer message")),
                MailClassificationDecision: classificationDecision ?? MailClassificationResult.Classified(
                    MailCategory.NewInstruction,
                    [],
                    "Definitive QDOS instruction.",
                    "qdos_mail_classification",
                    PrincipalMailClassificationPolicy.Version,
                    caseType),
                CaseMatchDecision: caseMatchDecision),
            CancellationToken.None);
    }

    /// <summary>
    /// The kept message of one copy of an e-mail, retained under its receipt's
    /// token in a mailbox of its own, as the poll retains it.
    /// </summary>
    public static async Task RetainCopyAsync(
        IServiceProvider services,
        string token,
        string mailbox,
        string messageIdentity)
    {
        await using var scope = services.CreateAsyncScope();
        await using var context = await scope.ServiceProvider
            .GetRequiredService<IDbContextFactory<PegasusDbContext>>().CreateDbContextAsync();
        var now = DateTimeOffset.UtcNow;
        var address = $"{mailbox}@example.test";
        var mailboxId = await TestMailboxId.EnsureApprovedAsync(
            context, $"{mailbox}-mailbox", address, now.AddDays(-1));
        context.RetainedMailboxMessages.Add(new RetainedMailboxMessageEntity
        {
            Id = Guid.NewGuid(),
            MailboxId = mailboxId,
            MailboxAddress = address,
            FolderScope = "inbox",
            FolderIdentity = "inbox",
            ImmutableMessageId = $"{mailbox}-{token}",
            CanonicalInternetMessageIdentity = messageIdentity,
            ExternalReceiptToken = token,
            ToAddressesJson = "[]",
            CcAddressesJson = "[]",
            SourceLength = 1,
            SourceSha256 = new string('A', 64),
            ReceivedAtUtc = now,
            RetainedAtUtc = now
        });
        await context.SaveChangesAsync();
    }

    public static async Task<Guid> SeedPrincipalAsync(
        IServiceProvider services,
        string code,
        bool isActive = true)
    {
        await using var scope = services.CreateAsyncScope();
        var factory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>();
        await using var context = await factory.CreateDbContextAsync();
        if (code == QdosPrincipal.Code && isActive)
        {
            var principal = await context.Principals.SingleAsync(item => item.Code == QdosPrincipal.Code);
            if (!principal.IsActive)
            {
                principal.IsActive = true;
                await context.SaveChangesAsync();
            }

            return (await SeededPrincipals.QdosAsync(context)).SequenceLineageId;
        }

        var organizationId = Guid.NewGuid();
        var lineageId = Guid.NewGuid();
        var principalId = Guid.NewGuid();
        await context.Database.ExecuteSqlInterpolatedAsync(
            $"INSERT INTO Organizations (Role, Id, Name, Version) VALUES (N'principal', {organizationId}, {$"Recovery provider {code}"}, {0L})");
        await context.Database.ExecuteSqlInterpolatedAsync(
            $"INSERT INTO PrincipalSequenceLineages (Id, CreatedAtUtc) VALUES ({lineageId}, {RecordedAtUtc})");
        await context.Database.ExecuteSqlInterpolatedAsync(
            $"""
            INSERT INTO Principals
                (Id, OrganizationId, Code, SequenceLineageId, PredecessorId, SuccessorId, IsActive, Version)
            VALUES
                ({principalId}, {organizationId}, {code}, {lineageId}, NULL, NULL, {isActive}, {0L})
            """);
        return lineageId;
    }

    public static async Task DisableQdosAsync(IServiceProvider services)
    {
        await using var scope = services.CreateAsyncScope();
        var factory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>();
        await using var context = await factory.CreateDbContextAsync();
        var principal = await context.Principals.SingleAsync(item => item.Code == QdosPrincipal.Code);
        principal.IsActive = false;
        await context.SaveChangesAsync();
    }

    /// <summary>
    /// Records automatic standalone-Audit evidence for a receipt in the exact
    /// shape the automatic route persists — system-worker literal record and
    /// a 64-character hexadecimal request hash — or acceptance refuses the
    /// audit. The original report is the receipt's first retained attachment
    /// when one arrived (custody then reads its real bytes); a receipt stored
    /// without assets gets one synthetic PDF attachment row instead.
    /// </summary>
    public static async Task<Guid> SeedAutomaticAuditEvidenceAsync(
        IServiceProvider services,
        Guid receiptId)
    {
        await using var scope = services.CreateAsyncScope();
        var contextFactory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>();
        await using var context = await contextFactory.CreateDbContextAsync();
        var assetId = await context.Set<IntakeAssetEntity>()
            .Where(asset => asset.IntakeReceiptId == receiptId && asset.Kind == "attachment")
            .Select(asset => (Guid?)asset.Id)
            .FirstOrDefaultAsync();
        if (assetId is null)
        {
            assetId = Guid.NewGuid();
            await context.Database.ExecuteSqlInterpolatedAsync(
                $"""
                INSERT INTO IntakeAssets
                    (Id, IntakeReceiptId, SourceLabel, FileName, MediaType, Kind, Disposition, ContentLength, ContentHash, StorageKey)
                VALUES
                    ({assetId}, {receiptId}, {"outer message, attachment Bodyshopreport-V1.pdf"}, {"Bodyshopreport-V1.pdf"}, {"application/pdf"}, {"attachment"}, {"attachment"}, {100L}, {new string('c', 64)}, {$"test-audit-report/{receiptId:N}"})
                """);
        }

        var evidenceId = Guid.NewGuid();
        await context.Database.ExecuteSqlInterpolatedAsync(
            $"""
            INSERT INTO StandaloneAuditEvidence
                (Id, IntakeReceiptId, OriginalReportAssetId, Assessment, ConfirmedByKind, ConfirmedBySubjectId, ConfirmedByRolesJson, ConfirmedAtUtc, OperationKey, Reason, RequestHash, ResultingReceiptVersion)
            VALUES
                ({evidenceId}, {receiptId}, {assetId}, {"repairable"}, {"SystemWorker"}, {"system-worker:automatic-standalone-audit"}, {"[]"}, {RecordedAtUtc}, {$"standalone-audit-{evidenceId:N}"}, {"Retained original report evidence"}, {new string('b', 64)}, {0L})
            """);
        return evidenceId;
    }

    public static string CommandHash(
        IntakeAllocationAttemptKind kind,
        IntakeAllocationCommand command,
        ActionActor actor,
        string operationKey,
        string reason)
    {
        var material = JsonSerializer.Serialize(new
        {
            SchemaVersion = 1,
            Kind = kind.ToString(),
            Command = command,
            ActorKind = actor.Kind.ToString(),
            actor.SubjectId,
            Roles = actor.Roles.OrderBy(role => role).Select(role => role.ToString()),
            OperationKey = operationKey,
            Reason = reason
        });
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(material)))
            .ToLowerInvariant();
    }

    public static async Task ChangePersistedClassificationCaseTypeAsync(
        IServiceProvider services,
        Guid receiptId,
        string caseType)
    {
        await using var scope = services.CreateAsyncScope();
        var factory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>();
        await using var context = await factory.CreateDbContextAsync();
        await context.Database.ExecuteSqlInterpolatedAsync(
            $"UPDATE IntakeMailClassificationDecisions SET CaseType = {caseType} WHERE IntakeReceiptId = {receiptId}");
    }

    /// <summary>
    /// The Message-ID of the message retained for a receipt, as the transport
    /// gives it, with its angle brackets.
    /// </summary>
    public static string RetainedMessageIdentity(Guid receiptId) => $"<{receiptId:N}@example.invalid>";

    /// <summary>
    /// An In-Reply-To or References value naming the message retained for a
    /// receipt, as the reader keeps it: without the angle brackets, canonical.
    /// </summary>
    public static string ReplyHeaderIdentity(Guid receiptId) =>
        MailboxMessageIdentity.CanonicalizeInternetMessageIdentity($"{receiptId:N}@example.invalid");

    public static string RetainedConversationIdentity(Guid receiptId) => $"conversation-{receiptId:N}";

    public static async Task SeedRetainedMessageForReceiptAsync(
        IServiceProvider services,
        IntakeReceipt receipt,
        IReadOnlyList<string>? replyIdentities = null,
        string? conversationIdentity = null)
    {
        var mailboxId = TestMailboxId.From("allocation-recovery");
        const string mailboxAddress = "allocation-recovery@example.invalid";
        await using (var scope = services.CreateAsyncScope())
        {
            var factory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>();
            await using var context = await factory.CreateDbContextAsync();
            await TestMailboxId.EnsureApprovedAsync(
                context, "allocation-recovery", mailboxAddress, receipt.ReceivedAtUtc.AddDays(-1));
            if (!await context.ApprovedInboxPollStates.AnyAsync(item => item.ApprovedMailboxId == mailboxId))
            {
                context.ApprovedInboxPollStates.Add(new()
                {
                    ApprovedMailboxId = mailboxId,
                    MailboxAddress = mailboxAddress,
                    ScopeFingerprint = new string('A', 64),
                    ActivatedAtUtc = receipt.ReceivedAtUtc.AddDays(-1),
                    DueAtUtc = receipt.ReceivedAtUtc,
                    LastCompletedAtUtc = receipt.ReceivedAtUtc
                });
            }
            await context.SaveChangesAsync();
        }

        await using (var scope = services.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<EfRetainedMailboxMessageStore>()
                .RetainAsync(new(
                    mailboxId,
                    mailboxAddress,
                    $"message-{receipt.Id:N}",
                    receipt.SourceIdentity.ExternalReceiptToken,
                    receipt.ReceivedAtUtc,
                    receipt.SourceLength,
                    receipt.SourceHash,
                    new(
                        "inbox",
                        conversationIdentity ?? RetainedConversationIdentity(receipt.Id),
                        RetainedMessageIdentity(receipt.Id),
                        replyIdentities ?? [],
                        "sender@example.invalid",
                        "Retained sender",
                        ["intake@example.invalid"],
                        [],
                        [],
                        "Retained allocation recovery",
                        "Retained allocation recovery fixture.",
                        [],
                        IsRead: false),
                    receipt.ReceivedAtUtc),
                    CancellationToken.None);
        }
    }

    public static async Task<int> CountAsync(IServiceProvider services, string table)
    {
        await using var scope = services.CreateAsyncScope();
        var factory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>();
        await using var context = await factory.CreateDbContextAsync();
        return table switch
        {
            "IntakeAllocationAttempts" => await context.IntakeAllocationAttempts.CountAsync(),
            "IntakeEvaluations" => await context.IntakeEvaluations.CountAsync(),
            "ImageIntakes" => await context.ImageIntakes.CountAsync(),
            "Cases" => await context.Cases.CountAsync(),
            "CaseIntakeLinks" => await context.CaseIntakeLinks.CountAsync(),
            "CaseSequences" => await context.CaseSequences.CountAsync(),
            "CaseWorkflows" => await context.CaseWorkflows.CountAsync(),
            "ExternalWorkItems" => await context.ExternalWorkItems.CountAsync(),
            "IntakeManualAssociations" => await context.IntakeManualAssociations.CountAsync(),
            "Triage" => await context.Triage.CountAsync(),
            _ => throw new ArgumentOutOfRangeException(nameof(table))
        };
    }

    public static async Task<string[]> CaseReferencesAsync(IServiceProvider services)
    {
        await using var scope = services.CreateAsyncScope();
        await using var context = await scope.ServiceProvider
            .GetRequiredService<IDbContextFactory<PegasusDbContext>>()
            .CreateDbContextAsync();
        return await context.Cases.AsNoTracking().OrderBy(item => item.Reference)
            .Select(item => item.Reference).ToArrayAsync();
    }

    public static async Task<int> AllocationEventCountAsync(IServiceProvider services)
    {
        await using var scope = services.CreateAsyncScope();
        var factory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>();
        await using var context = await factory.CreateDbContextAsync();
        return await context.IntakeReceiptEvents.CountAsync(
            item => item.EventType == "intake_allocation_succeeded"
                || item.EventType == "intake_allocation_failed");
    }

    public static async Task<int> FailedAllocationEventCountAsync(IServiceProvider services)
    {
        await using var scope = services.CreateAsyncScope();
        var factory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>();
        await using var context = await factory.CreateDbContextAsync();
        return await context.IntakeReceiptEvents.CountAsync(
            item => item.EventType == "intake_allocation_failed");
    }

    public static async Task<string> CaseTypeAsync(IServiceProvider services)
    {
        await using var scope = services.CreateAsyncScope();
        var factory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>();
        await using var context = await factory.CreateDbContextAsync();
        return await context.Cases.Select(item => item.Type).SingleAsync();
    }
}


internal sealed class ConsumerTypedClassificationPolicy : IMailClassificationPolicy
{
    public string PrincipalCode => "QDOS";

    public string PolicyKey => "qdos-allocation-recovery-test-classification";

    public int PolicyVersion => 1;

    public MailClassificationResult Classify(
        IntakeSourceReadResult readResult,
        IReadOnlyList<IntakeContentFragment>? instructionContent = null) =>
        MailClassificationResult.Classified(
            MailCategory.NewInstruction,
            [],
            "Deterministic typed classification for the SQL allocation caller fixture.",
            PolicyKey,
            PolicyVersion,
            CaseType.Inspection);
}

/// <summary>
/// Classifies a message that carries an instruction's claim number as a new
/// Inspection instruction and any other message, such as a reply sending
/// photographs, as unclassified, which leaves it at Needs sorting.
/// </summary>
internal sealed class InstructionOrFollowUpClassificationPolicy : IMailClassificationPolicy
{
    public string PrincipalCode => "QDOS";

    public string PolicyKey => "qdos-instruction-or-follow-up-test-classification";

    public int PolicyVersion => 1;

    public MailClassificationResult Classify(
        IntakeSourceReadResult readResult,
        IReadOnlyList<IntakeContentFragment>? instructionContent = null) =>
        readResult.Content.Any(fragment => fragment.Text.Contains("Claim Number:", StringComparison.Ordinal))
            ? MailClassificationResult.Classified(
                MailCategory.NewInstruction,
                [],
                "The message carries an instruction's claim number.",
                PolicyKey,
                PolicyVersion,
                CaseType.Inspection)
            : MailClassificationResult.Unclassified(
                [],
                "The message carries no instruction.",
                PolicyKey,
                PolicyVersion);
}

internal sealed class CapturingLogger<T> : ILogger<T>
{
    public List<CapturedLog> Entries { get; } = [];

    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

    public bool IsEnabled(LogLevel logLevel) => true;

    public void Log<TState>(
        LogLevel logLevel,
        EventId eventId,
        TState state,
        Exception? exception,
        Func<TState, Exception?, string> formatter)
    {
        var properties = state is IEnumerable<KeyValuePair<string, object?>> pairs
            ? pairs.ToDictionary(item => item.Key, item => item.Value, StringComparer.Ordinal)
            : new Dictionary<string, object?>(StringComparer.Ordinal);
        Entries.Add(new(logLevel, eventId, formatter(state, exception), properties, exception));
    }
}

internal sealed record CapturedLog(
    LogLevel Level,
    EventId EventId,
    string Message,
    IReadOnlyDictionary<string, object?> Properties,
    Exception? Exception);
