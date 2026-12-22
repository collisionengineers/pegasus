using System.Data.Common;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Pegasus.Core.AiWork;
using Pegasus.Core.Assessment;
using Pegasus.Core.Cases;
using Pegasus.Core.Documents;
using Pegasus.Core.Identity;
using Pegasus.Core.ImageIntake;
using Pegasus.Core.Intake;
using Pegasus.Core.Triage;
using Pegasus.Core.Lifecycle;
using Pegasus.Core.Reports;
using Pegasus.Core.Workflow;
using Pegasus.Infrastructure.Persistence;

namespace Pegasus.IntegrationTests;

/// <summary>
/// The class shares one database (<see cref="AssessmentDatabase"/>) and every
/// test makes a Case of its own in it; the tests that change something every
/// Case reads (the sign-off Engineer, the labour rate cards, a database user,
/// the count of active AI jobs) make a database of their own.
/// </summary>
[Trait("Category", "SqlServer")]
public sealed partial class AssessmentPersistenceIntegrationTests(AssessmentDatabase shared)
    : IClassFixture<AssessmentDatabase>
{
    private static readonly DateTimeOffset StartUtc =
        new(2031, 5, 6, 10, 30, 0, TimeSpan.Zero);

    [Fact]
    public async Task ImpactsAndMarkersPersistAsEnteredAndNothingIsDerived()
    {
        await using var harness = await Harness.CreateAsync(shared);
        var outcome = await harness.AcceptAsync("assessment-impacts-by-hand");
        var caseId = outcome.Identity.CaseId;
        var lease = await harness.AcquireLeaseAsync(caseId, 0, harness.AutomationActor, "damage-lease-1");
        var saved = await harness.SaveAssessment.ExecuteAsync(new(
            caseId, lease.Version, harness.AutomationActor, "damage-save-1", "Record damage.", lease.Token,
            new Dictionary<string, string?>(StringComparer.Ordinal)
            {
                [AssessmentVocabulary.Impacts] = "[{\"severity\":\"light\",\"location\":\"front\",\"note\":\"Bonnet\"},{\"severity\":\"heavy\",\"location\":\"right_rear\",\"note\":\"Quarter\"}]",
                [AssessmentVocabulary.DamageMarkers] = "[{\"x\":0.5,\"y\":0.1,\"r\":0.12},{\"x\":0.82,\"y\":0.84,\"r\":0.12}]"
            }), CancellationToken.None);

        Assert.Equal(
            "[{\"severity\":\"light\",\"location\":\"front\",\"note\":\"Bonnet\"},{\"severity\":\"heavy\",\"location\":\"right_rear\",\"note\":\"Quarter\"}]",
            saved.Field(AssessmentVocabulary.Impacts)?.Value);
        Assert.Equal("[{\"x\":0.5,\"y\":0.1,\"r\":0.12},{\"x\":0.82,\"y\":0.84,\"r\":0.12}]", saved.Field(AssessmentVocabulary.DamageMarkers)?.Value);
        Assert.DoesNotContain(saved.Fields, field => field.Path.StartsWith("assessment.impact_", StringComparison.Ordinal));
        Assert.All(saved.Fields.Where(field => field.Path is AssessmentVocabulary.Impacts or AssessmentVocabulary.DamageMarkers),
            field => Assert.Equal(ActorKind.Automation, field.RecordedByKind));

        // The Automation lease stands after its save, so the same token clears them.
        var cleared = await harness.SaveAssessment.ExecuteAsync(new(
            caseId, saved.CaseVersion, harness.AutomationActor, "damage-save-2", "Clear damage.", lease.Token,
            new Dictionary<string, string?>(StringComparer.Ordinal)
            {
                [AssessmentVocabulary.Impacts] = null,
                [AssessmentVocabulary.DamageMarkers] = null
            }), CancellationToken.None);

        Assert.Null(cleared.Field(AssessmentVocabulary.Impacts));
        Assert.Null(cleared.Field(AssessmentVocabulary.DamageMarkers));
    }

    /// <summary>
    /// The Case Save posts every control, so a first save used to post an
    /// empty list for the damage markers and the impacts and false for the
    /// skip, and each became a row nobody chose (#2109). Over no row they
    /// record nothing; over a row, an emptied list is a change.
    /// </summary>
    [Fact]
    public async Task WhatAnUntouchedDamageControlPostsOverNoRowRecordsNothing()
    {
        await using var harness = await Harness.CreateAsync(shared);
        var outcome = await harness.AcceptAsync("assessment-unchosen-damage");
        var caseId = outcome.Identity.CaseId;
        var lease = await harness.AcquireLeaseAsync(caseId, 0, harness.AutomationActor, "unchosen-lease-1");
        var untouched = await harness.SaveAssessment.ExecuteAsync(new(
            caseId, lease.Version, harness.AutomationActor, "unchosen-save-1", "Save with nothing chosen.", lease.Token,
            new Dictionary<string, string?>(StringComparer.Ordinal)
            {
                [AssessmentVocabulary.Impacts] = "[]",
                [AssessmentVocabulary.DamageMarkers] = "[]",
                [AssessmentVocabulary.ImpactsSkipped] = "false"
            }), CancellationToken.None);

        Assert.Null(untouched.Field(AssessmentVocabulary.Impacts));
        Assert.Null(untouched.Field(AssessmentVocabulary.DamageMarkers));
        Assert.Null(untouched.Field(AssessmentVocabulary.ImpactsSkipped));

        const string marker = "[{\"x\":0.5,\"y\":0.1,\"r\":0.12}]";
        var marked = await harness.SaveAssessment.ExecuteAsync(new(
            caseId, untouched.CaseVersion, harness.AutomationActor, "unchosen-save-2", "Mark the damage.", lease.Token,
            new Dictionary<string, string?>(StringComparer.Ordinal)
            {
                [AssessmentVocabulary.DamageMarkers] = marker
            }), CancellationToken.None);
        var emptied = await harness.SaveAssessment.ExecuteAsync(new(
            caseId, marked.CaseVersion, harness.AutomationActor, "unchosen-save-3", "Remove the marker.", lease.Token,
            new Dictionary<string, string?>(StringComparer.Ordinal)
            {
                [AssessmentVocabulary.DamageMarkers] = "[]"
            }), CancellationToken.None);

        Assert.Equal("[]", emptied.Field(AssessmentVocabulary.DamageMarkers)?.Value);
    }

    /// <summary>
    /// Skip impacts is recorded only while no impact row exists (v47 items B
    /// and D): a save that would leave it ticked beside a row, complete
    /// or not, is refused and writes nothing; unticking it with the row saves.
    /// </summary>
    [Fact]
    public async Task SkipImpactsIsRecordedOnlyWhileNoImpactRowExists()
    {
        await using var harness = await Harness.CreateAsync(shared);
        var outcome = await harness.AcceptAsync("assessment-impacts-skipped");
        var caseId = outcome.Identity.CaseId;
        var lease = await harness.AcquireLeaseAsync(caseId, 0, harness.AutomationActor, "skip-lease-1");
        var skipped = await harness.SaveAssessment.ExecuteAsync(new(
            caseId, lease.Version, harness.AutomationActor, "skip-save-1", "Skip impacts.", lease.Token,
            new Dictionary<string, string?>(StringComparer.Ordinal)
            {
                [AssessmentVocabulary.ImpactsSkipped] = "true"
            }), CancellationToken.None);
        Assert.Equal("true", skipped.Field(AssessmentVocabulary.ImpactsSkipped)?.Value);

        const string partial = "[{\"severity\":\"moderate\",\"location\":\"\",\"note\":\"\"}]";
        var refused = await Assert.ThrowsAsync<InvalidOperationException>(() => harness.SaveAssessment.ExecuteAsync(new(
            caseId, skipped.CaseVersion, harness.AutomationActor, "skip-save-2", "Add a row beside the skip.", lease.Token,
            new Dictionary<string, string?>(StringComparer.Ordinal)
            {
                [AssessmentVocabulary.Impacts] = partial
            }), CancellationToken.None));
        Assert.Equal("Skip impacts can be ticked only while no impact is entered.", refused.Message);

        var entered = await harness.SaveAssessment.ExecuteAsync(new(
            caseId, skipped.CaseVersion, harness.AutomationActor, "skip-save-3", "Enter an impact.", lease.Token,
            new Dictionary<string, string?>(StringComparer.Ordinal)
            {
                [AssessmentVocabulary.Impacts] = partial,
                [AssessmentVocabulary.ImpactsSkipped] = "false"
            }), CancellationToken.None);
        Assert.Equal(partial, entered.Field(AssessmentVocabulary.Impacts)?.Value);
        Assert.Equal("false", entered.Field(AssessmentVocabulary.ImpactsSkipped)?.Value);
    }

    [Fact]
    public async Task AssessmentWorkspaceLoadsInAtMostFiveReaderCommands()
    {
        var counter = new SqlStatementCounter();
        await using var harness = await Harness.CreateAsync(shared, counter);
        var outcome = await harness.AcceptAsync("assessment-workspace-query-count");
        await SetReportPreparationAsync(harness.Factory, outcome.Identity.CaseId);
        counter.Reset();

        var workspace = await new EfAssessmentWorkspaceSource(harness.Factory)
            .GetAsync(outcome.Identity.CaseId, CaseWorkSelector.Current);

        Assert.NotNull(workspace);
        Assert.True(
            counter.ReaderCount <= 5,
            $"The assessment workspace load sent {counter.ReaderCount} reader commands; at most 5 are allowed.");
    }

    /// <summary>
    /// B3-04: the Case page holds the Current spec with its lines from the
    /// workspace, so its listing carries that version as held and reads the
    /// lines of the others only. Three lines held and two elsewhere: the plain
    /// listing reads 3 + 2 = 5 rows, the held listing 1 + 2 = 3; the estimates
    /// returned are the same, and a held version that has since moved on is
    /// read in full.
    /// </summary>
    [Fact]
    public async Task AListingThatHoldsTheCurrentVersionDoesNotReadItsLinesAgain()
    {
        var statements = new SqlStatementCounter();
        await using var harness = await Harness.CreateAsync(statements);
        var caseId = (await harness.AcceptAsync("estimate-held-listing")).Identity.CaseId;
        var actor = harness.EngineerActor;
        var save = new SaveEstimate(harness.RepairSpecifications, new EfAiJobStore(harness.Factory, harness.Clock));
        SaveEstimateRequest Request(long version, string key, string leaseToken, string name, int lines) =>
            new(caseId, version, actor, key, "Recorded an estimate.", leaseToken, null,
                new(name, 40m, null, 20m),
                [.. Enumerable.Range(1, lines).Select(index => new EstimateLineInput(
                    "repair", null, $"Repair {index}", 1m, null, false, null, null, "judgement", null))],
                new(RepairSpecificationSourceRoute.Manual, null, null, null));
        var firstLease = await harness.AcquireLeaseAsync(caseId, 0, actor, "held-listing-lease-1");
        await save.ExecuteAsync(Request(0, "held-listing-1", firstLease.Token, "Other", 2), default);
        var secondLease = await harness.AcquireLeaseAsync(caseId, 1, actor, "held-listing-lease-2");
        // A staff member's new estimate is the Case's Current at once, so the second is the one held.
        var current = await save.ExecuteAsync(Request(1, "held-listing-2", secondLease.Token, "Current", 3), default);
        var plain = await harness.RepairSpecifications.ListEstimatesAsync(caseId, CaseWorkSelector.Current, default);
        var held = Assert.Single(plain, estimate => estimate.IsCurrent);
        Assert.Equal(current.SpecificationId, held.SpecificationId);

        statements.Reset();
        _ = await harness.RepairSpecifications.ListEstimatesAsync(caseId, CaseWorkSelector.Current, default);
        var plainRows = statements.Reads.Single().Rows;
        statements.Reset();
        var withHeld = await harness.RepairSpecifications.ListEstimatesAsync(
            caseId, CaseWorkSelector.Current, held, default);
        var heldRows = statements.Reads.Single().Rows;

        Assert.Equal(5, plainRows);
        Assert.Equal(3, heldRows);
        Assert.Equal(plain.Select(item => item.SpecificationId), withHeld.Select(item => item.SpecificationId));
        Assert.Equal(
            plain.Select(item => item.Lines.Select(line => line.Id).ToArray()),
            withHeld.Select(item => item.Lines.Select(line => line.Id).ToArray()));
        Assert.Same(held.Lines, withHeld.Single(item => item.IsCurrent).Lines);

        var stale = await harness.RepairSpecifications.ListEstimatesAsync(
            caseId, CaseWorkSelector.Current, held with { Version = held.Version + 1, Lines = [] }, default);
        Assert.Equal(3, stale.Single(item => item.IsCurrent).Lines.Count);
    }

    /// <summary>
    /// B3-04: a save that keeps three recorded values it did not post reads
    /// those values in one command, and they are the values the whole
    /// workspace holds for the same paths; a path with no record is absent.
    /// </summary>
    [Fact]
    public async Task TheRecordedFieldValuesComeFromOneCommandAndMatchTheWorkspace()
    {
        var counter = new SqlStatementCounter();
        await using var harness = await Harness.CreateAsync(counter);
        var outcome = await harness.AcceptAsync("assessment-field-values-query-count");
        var caseId = outcome.Identity.CaseId;
        var lease = await harness.AcquireLeaseAsync(caseId, 0, harness.AutomationActor, "field-values-lease");
        await harness.SaveAssessment.ExecuteAsync(new(
            caseId, lease.Version, harness.AutomationActor, "field-values-save", "Record damage.", lease.Token,
            new Dictionary<string, string?>(StringComparer.Ordinal)
            {
                [AssessmentVocabulary.Impacts] = "[{\"severity\":\"light\",\"location\":\"front\",\"note\":\"Bonnet\"}]",
                [AssessmentVocabulary.DamageMarkers] = "[{\"x\":0.5,\"y\":0.1,\"r\":0.12}]"
            }), CancellationToken.None);
        string[] paths = [AssessmentVocabulary.Impacts, AssessmentVocabulary.DamageMarkers, AssessmentVocabulary.ReportDate];
        var source = new EfAssessmentWorkspaceSource(harness.Factory);
        var workspace = await source.GetAsync(caseId, CaseWorkSelector.Current);
        counter.Reset();

        var values = await source.GetFieldValuesAsync(caseId, CaseWorkSelector.Current, paths);

        Assert.Equal(1, counter.ReaderCount);
        Assert.NotNull(workspace);
        var held = workspace.Assessment.Fields.Where(field => paths.Contains(field.Path)).ToArray();
        Assert.Equal(held.Length, values.Count);
        Assert.All(held, field => Assert.Equal(field.Value, values[field.Path]));
        Assert.False(values.ContainsKey(AssessmentVocabulary.ReportDate));
        Assert.Equal(2, values.Count);
    }

    /// <summary>
    /// The assessment store reads the current specification's lines in one
    /// statement, with no read of the specification row of its own, and the
    /// same one statement answers empty for a Case with no estimate.
    /// </summary>
    [Fact]
    public async Task TheAssessmentStoreReadsTheCurrentSpecificationsLinesInOneStatement()
    {
        var counter = new SqlStatementCounter();
        await using var harness = await Harness.CreateAsync(counter);
        var withEstimate = (await harness.AcceptAsync("assessment-store-lines-with")).Identity.CaseId;
        await using var emptyHarness = await Harness.CreateAsync(counter);
        var without = (await emptyHarness.AcceptAsync("assessment-store-lines-without")).Identity.CaseId;
        var engineer = harness.EngineerActor;
        var lease = await harness.AcquireLeaseAsync(withEstimate, 0, engineer, "assessment-store-lines-lease");
        await new EfCaseWorkspaceStore(harness.Factory, harness.Clock).SaveAsync(
            new SaveCaseWorkspaceRequest(
                withEstimate, lease.Version, engineer, "assessment-store-lines-save", null, lease.Token)
            {
                Estimate = new(null, new("Repairer", 40m, 0m, 20m),
                    [
                        new("repair", null, "Repair door", 2m, null, false, null, null, "judgement", null),
                        new("new_part", null, "Door skin", null, 500m, false, "P-1", null, "official", null, Quantity: 1),
                    ]),
            },
            CancellationToken.None);
        var store = new EfCaseAssessmentStore(harness.Factory, harness.Clock);

        counter.Reset();
        var read = await store.GetAsync(withEstimate, CaseWorkSelector.Current, CancellationToken.None);

        Assert.NotNull(read);
        Assert.Equal(2, read.EstimateLines.Count);
        Assert.Equal(
            read.EstimateLines.OrderBy(line => line.Position).Select(line => line.Id),
            read.EstimateLines.Select(line => line.Id));
        Assert.Single(counter.ReaderStatements, text => text.Contains("CaseEstimateLines", StringComparison.Ordinal));
        Assert.DoesNotContain(
            counter.ReaderStatements,
            text => text.Contains("CaseRepairSpecifications", StringComparison.Ordinal)
                && !text.Contains("CaseEstimateLines", StringComparison.Ordinal));

        counter.Reset();
        var empty = await new EfCaseAssessmentStore(emptyHarness.Factory, emptyHarness.Clock)
            .GetAsync(without,CaseWorkSelector.Current, CancellationToken.None);

        Assert.NotNull(empty);
        Assert.Empty(empty.EstimateLines);
        Assert.Single(counter.ReaderStatements, text => text.Contains("CaseEstimateLines", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ReportDraftGenerationThroughProductionProjectionResolvesSignOffAndFailsClosedWithoutIt()
    {
        // A database of its own: the sign-off Engineer and the Principal's address reach every Case.
        await using var harness = await Harness.CreateAsync();
        var outcome = await harness.AcceptAsync("assessment-report-photo-batch");
        await SetReportPreparationAsync(harness.Factory, outcome.Identity.CaseId);
        await SeedPhotosAsync(harness.Factory, outcome.Identity.CaseId, 2);
        var contentStore = new RecordingDocumentContentStore();
        var accountReads = new StaffAccountReads(new MemoryCache(new MemoryCacheOptions()));
        var source = new EfAssessmentReportProjectionSource(
            harness.Factory,
            new GetAssessmentWorkspace(new EfAssessmentWorkspaceSource(harness.Factory)),
            contentStore,
            new EfStaffAccountQueries(harness.Factory, accountReads),
            new EfCaseAssetPreparationStore(harness.Factory),
            new ListAppliedValuations(new EfValuationStore(harness.Factory)));

        var input = await source.GetAsync(
            outcome.Identity.CaseId,
            ActionActor.Staff(Guid.NewGuid(), [StaffRole.Engineer]), CaseWorkSelector.Current);

        Assert.NotNull(input);
        Assert.Null(input.Signatory);
        Assert.Equal(2, input.Photos.Count);
        // Nothing is read while the projection loads. Each image is read
        // alone, when the renderer opens it (issue 850).
        Assert.Empty(contentStore.Reads);
        foreach (var photo in input.Photos)
        {
            Assert.NotEmpty(await photo.OpenAsync());
        }
        Assert.Equal(2, contentStore.Reads.Count);
        Assert.All(contentStore.Reads, read => Assert.Equal("case-root-id", read.Address.CaseRootRemoteId));
        // Box reads an exact file and version, so the preview's read names
        // both: without them no image in the report can be read from Box.
        Assert.All(contentStore.Reads, read =>
        {
            Assert.StartsWith("box-file-", read.Address.BoxFileId, StringComparison.Ordinal);
            Assert.StartsWith("box-version-", read.Address.BoxVersionId, StringComparison.Ordinal);
        });
        var projected = AssessmentReportProjection.Project(
            input with { ReportDate = new DateOnly(2026, 8, 19) });
        Assert.False(projected.IsReady);
        Assert.Contains(projected.Reasons, reason => reason.Requirement == "Sign-off Engineer");

        var signOffEngineerId = await SeedSignOffEngineerAsync(
            harness.Factory,
            outcome.Identity.CaseId);
        // The seed writes the account straight to SQL, so no account writer evicts the kept empty sign-off list.
        accountReads.Evict(signOffEngineerId);
        await SeedReportReadyAssessmentAsync(harness.Factory, outcome.Identity.CaseId);
        var principalName = await SeedPrincipalAddressAsync(harness.Factory, outcome.Identity.CaseId);
        input = await source.GetAsync(
            outcome.Identity.CaseId,
            ActionActor.Staff(Guid.NewGuid(), [StaffRole.Engineer]), CaseWorkSelector.Current);
        Assert.NotNull(input);
        // Report For is the Principal's organisation, not its code: the name,
        // each line of the address, then the postcode.
        Assert.Equal(
            [principalName, "3rd Floor, Crown House", "Manchester Road", "Wilmslow", "SK9 1BH"],
            input.ReportFor);
        await using (var verificationContext = await harness.Factory.CreateDbContextAsync())
        {
            Assert.Equal(
                signOffEngineerId,
                (await verificationContext.CaseWorkflows.AsNoTracking().SingleAsync(
                    item => item.CaseId == outcome.Identity.CaseId)).SignOffEngineerId);
        }
        Assert.Equal("A Engineer", input.Signatory?.PrintedName);

        var ready = AssessmentReportProjection.Project(
            input with { ReportDate = new DateOnly(2026, 8, 19) });
        Assert.True(ready.IsReady, string.Join("; ", ready.Reasons.Select(reason => reason.Requirement)));
        // The printed Case facts are read through the production projection:
        // the Assessed date is the Case's confirmed Inspection date (not the
        // intake's 2031-05-20), the claimant and Your Ref are the Case's own,
        // and instructions were received on the Case's received date (its
        // receipt's received date).
        var printed = Assert.IsType<AssessmentReportSnapshot>(ready.Snapshot);
        Assert.Equal(new DateOnly(2031, 5, 6), input.Assessment.CaseOwned.InspectionDate);
        Assert.Equal(new DateOnly(2031, 5, 6), printed.Assessed);
        Assert.Equal("Mrs Jane Example", input.Assessment.CaseOwned.ClaimantName);
        Assert.Equal("Mrs Jane Example", printed.ClaimantName);
        Assert.Equal("ABC/DEF/12345/1", input.Assessment.CaseOwned.ClaimNumber);
        Assert.Equal("ABC/DEF/12345/1", printed.YourReference);
        Assert.Equal(Pegasus.Core.LondonCalendar.DateAt(StartUtc), printed.InstructionsReceived);
        var pdf = "%PDF-1.4 report-ready"u8.ToArray();
        var draft = await new GenerateAssessmentReportDraft(new TestReportRenderer(pdf))
            .ExecuteAsync(ready.Snapshot!, CaseReportArtifactKind.AssessmentReport);
        Assert.Equal(pdf, draft.Pdf);
    }

    private static async Task<Guid> SeedSignOffEngineerAsync(
        IDbContextFactory<PegasusDbContext> factory,
        Guid caseId)
    {
        await using var context = await factory.CreateDbContextAsync();
        var staffId = Guid.NewGuid();
        var engineerRole = await context.Roles.SingleOrDefaultAsync(
            role => role.NormalizedName == "ENGINEER");
        if (engineerRole is null)
        {
            engineerRole = new IdentityRole<Guid>(StaffRoleNames.Engineer)
            {
                Id = Guid.NewGuid(),
                NormalizedName = StaffRoleNames.Engineer.ToUpperInvariant()
            };
            context.Roles.Add(engineerRole);
        }

        var signature = new byte[] { 0x89, 0x50, 0x4e, 0x47, 0x0d, 0x0a, 0x1a, 0x0a };
        context.Users.Add(new PegasusIdentityUser
        {
            Id = staffId,
            UserName = "a.engineer",
            NormalizedUserName = "A.ENGINEER",
            IsEnabled = true,
            IsSignOffEngineer = true,
            SignOffPrintedName = "A Engineer",
            SignOffQualifications = "ATA VDA",
            SignOffSignature = signature,
            SignOffSignatureDigest = Convert.ToHexStringLower(SHA256.HashData(signature)),
            IsDefaultSignOffEngineer = true,
            SecurityStamp = Guid.NewGuid().ToString("N"),
            ConcurrencyStamp = Guid.NewGuid().ToString("N")
        });
        context.UserRoles.Add(new IdentityUserRole<Guid>
        {
            UserId = staffId,
            RoleId = engineerRole.Id
        });
        var workflow = await context.CaseWorkflows.SingleAsync(item => item.CaseId == caseId);
        workflow.SignOffEngineerId = staffId;
        await context.SaveChangesAsync();
        return staffId;
    }

    /// <summary>
    /// Records an address, with a blank line in it, and a postcode on the
    /// organisation of the Case's Principal, and returns the organisation's name.
    /// </summary>
    private static async Task<string> SeedPrincipalAddressAsync(
        IDbContextFactory<PegasusDbContext> factory,
        Guid caseId)
    {
        await using var context = await factory.CreateDbContextAsync();
        var organization = await context.Cases
            .Where(item => item.Id == caseId)
            .Select(item => item.Principal.Organization)
            .SingleAsync();
        organization.Address = "3rd Floor, Crown House\r\nManchester Road\r\n\r\nWilmslow";
        organization.Postcode = "SK9 1BH";
        await context.SaveChangesAsync();
        return organization.Name;
    }

    private static async Task SeedReportReadyAssessmentAsync(
        IDbContextFactory<PegasusDbContext> factory,
        Guid caseId)
    {
        await using var context = await factory.CreateDbContextAsync();
        var recordedAt = StartUtc;
        const string engineer = "report-ready-engineer";
        var caseData = new (string Name, string Type, string Value)[]
        {
            (CaseDataFieldNames.ClaimantName, CaseDataCodes.Text, "Mrs Jane Example"),
            (CaseDataFieldNames.ClaimNumber, CaseDataCodes.Text, "ABC/DEF/12345/1"),
            (CaseDataFieldNames.VehicleRegistration, CaseDataCodes.Text, "AB12CDE"),
            (CaseDataFieldNames.VehicleMake, CaseDataCodes.Text, "Ford"),
            (CaseDataFieldNames.VehicleModel, CaseDataCodes.Text, "Focus"),
            (CaseDataFieldNames.VehicleYear, CaseDataCodes.Text, "2012"),
            (CaseDataFieldNames.VehicleMileage, CaseDataCodes.Integer, "80000"),
            (CaseDataFieldNames.VehicleMileageUnit, CaseDataCodes.Text, "miles"),
            (CaseDataFieldNames.IncidentDate, CaseDataCodes.Date, "2031-04-01"),
            (CaseDataFieldNames.InspectionMode, CaseDataCodes.InspectionMode,
                PrincipalInspectionModePolicy.ImageBasedAssessmentCode),
            (CaseDataFieldNames.InspectionAddress, CaseDataCodes.Text, "1 Test Street, London"),
            (CaseDataFieldNames.InspectionDate, CaseDataCodes.Date, "2031-05-06")
        };
        var existingConfirmed = await context.Set<CaseDataFieldEntity>()
            .Where(field => field.WorkId == caseId
                && field.ValueKind == CaseDataCodes.Confirmed
                && caseData.Select(value => value.Name).Contains(field.FieldName))
            .ToArrayAsync();
        context.RemoveRange(existingConfirmed);
        context.Set<CaseDataFieldEntity>().AddRange(caseData.Select(field =>
            new CaseDataFieldEntity
            {
                WorkId = caseId,
                FieldName = field.Name,
                ValueKind = CaseDataCodes.Confirmed,
                ValueType = field.Type,
                Value = field.Value,
                SourceKind = CaseDataCodes.StaffCorrection,
                SourceIdentity = engineer,
                SourceLabel = "Report-ready fixture",
                PolicyKey = CaseDataPolicy.EditPolicyKey,
                PolicyVersion = CaseDataPolicy.EditPolicyVersion,
                ConfirmedByActor = engineer,
                ConfirmedAtUtc = recordedAt
            }));
        var values = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [AssessmentVocabulary.VehicleType] = "car",
            [AssessmentVocabulary.VehicleCondition] = "good",
            [AssessmentVocabulary.Impacts] = "[{\"severity\":\"moderate\",\"location\":\"right_rear\",\"note\":\"\"}]",
            [AssessmentVocabulary.DamageMarkers] = "[{\"x\":0.5,\"y\":0.92,\"r\":0.12}]",
            [AssessmentVocabulary.ValueRetail] = "5000.00",
            [AssessmentVocabulary.ValueTrade] = "4000.00",
            [AssessmentVocabulary.ValueEngineer] = "5000.00",
            [AssessmentVocabulary.Outcome] = "repairable",
            [AssessmentVocabulary.LegalStatus] = "roadworthy",
            [AssessmentVocabulary.HistoryCheck] = "History clear",
            [AssessmentVocabulary.EngineerName] = "A Engineer",
            [AssessmentVocabulary.EngineerQualifications] = "ATA VDA",
            [AssessmentVocabulary.EngineerSignature] = "a_engineer",
            [AssessmentVocabulary.AgreedFee] = "120.00"
        };
        // The accepted Case already holds its Principal's default fee.
        var paths = values.Keys.ToArray();
        context.CaseAssessmentFields.RemoveRange(await context.CaseAssessmentFields
            .Where(field => field.WorkId == caseId && paths.Contains(field.FieldPath))
            .ToArrayAsync());
        context.CaseAssessmentFields.AddRange(values.Select(value =>
            new CaseAssessmentFieldEntity
            {
                WorkId = caseId,
                FieldPath = value.Key,
                Value = value.Value,
                RecordedByKind = ActorKind.Staff.ToString(),
                RecordedBy = engineer,
                RecordedAtUtc = recordedAt
            }));
        // The Current repair spec: a 200 part carrying 50 materials and 2.5
        // panel hours at 40, costed live by the one totals owner.
        var specification = new CaseRepairSpecificationEntity
        {
            Id = Guid.NewGuid(),
            WorkId = caseId,
            Version = 1,
            State = RepairSpecificationState.Draft.ToString(),
            SourceRoute = RepairSpecificationSourceRoute.Manual.ToString(),
            CreatedBy = engineer,
            CreationOperationKey = "report-ready-estimate",
            CreatedAtUtc = recordedAt,
            Name = "Engineer's",
            LabourRate = 40m,
            OtherCosts = 0m,
            VatPercent = 20m,
            RepairerVatStatus = nameof(RepairerVatStatus.Registered),
            IsCurrent = true
        };
        specification.Lines.Add(new CaseEstimateLineEntity
        {
            Id = Guid.NewGuid(),
            WorkId = caseId,
            RepairSpecification = specification,
            Position = 1,
            LineType = "new_part",
            Description = "Rear bumper",
            Price = 200m,
            Materials = 50m,
            Quantity = 1,
            Operation = nameof(EstimateOperation.Replace),
            RecordedByKind = ActorKind.Staff.ToString(),
            RecordedBy = engineer,
            RecordedAtUtc = recordedAt
        });
        specification.Lines.Add(new CaseEstimateLineEntity
        {
            Id = Guid.NewGuid(),
            WorkId = caseId,
            RepairSpecification = specification,
            Position = 2,
            LineType = "repair",
            Description = "Repair quarter panel",
            WorkUnits = 2.5m,
            Operation = nameof(EstimateOperation.Repair),
            RecordedByKind = ActorKind.Staff.ToString(),
            RecordedBy = engineer,
            RecordedAtUtc = recordedAt
        });
        context.Set<CaseRepairSpecificationEntity>().Add(specification);
        await context.SaveChangesAsync();
    }

    private sealed class TestReportRenderer(byte[] pdf) : IAssessmentReportRenderer
    {
        public string EngineVersion => "report-ready-test";

        public Task<RenderedReportArtifact> RenderAsync(
            AssessmentReportSnapshot snapshot,
            CaseReportArtifactKind kind,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(new RenderedReportArtifact(
                $"{kind}.pdf",
                pdf,
                1,
                Convert.ToHexStringLower(SHA256.HashData(pdf)),
                AssessmentReportContract.TemplateVersion,
                EngineVersion));
    }

    [Theory]
    [InlineData(CaseLifecycleState.NotReady, true, false)]
    [InlineData(CaseLifecycleState.Review, true, false)]
    [InlineData(CaseLifecycleState.Held, false, true)]
    [InlineData(CaseLifecycleState.ReportPreparation, true, false)]
    [InlineData(CaseLifecycleState.ReportSent, true, false)]
    [InlineData(CaseLifecycleState.CreatedInError, false, true)]
    public async Task AssessmentAccessUsesNativeStateAndRetainsWorkspaceWithoutAnExport(
        CaseLifecycleState state,
        bool canOpen,
        bool isReadOnly)
    {
        await using var harness = await Harness.CreateAsync(shared);
        // An operation key is unique in the database, so each row of this theory has its own.
        var outcome = await harness.AcceptAsync($"assessment-access-review-cycle-{state}");
        var lease = await harness.AcquireLeaseAsync(
            outcome.Identity.CaseId, 0, harness.AutomationActor, $"retained-assessment-lease-{state}");
        await harness.SaveAssessment.ExecuteAsync(new(
            outcome.Identity.CaseId, lease.Version, harness.AutomationActor,
            $"retained-assessment-value-{state}", "Record vehicle condition.", lease.Token,
            new Dictionary<string, string?>(StringComparer.Ordinal)
            {
                ["vehicle.condition"] = "good"
            }), CancellationToken.None);
        await using (var context = await harness.Factory.CreateDbContextAsync())
        {
            var workflow = await context.CaseWorkflows.SingleAsync(
                item => item.CaseId == outcome.Identity.CaseId);
            workflow.State = state.ToString();
            await context.SaveChangesAsync();
        }

        var access = Assert.IsType<AssessmentAccessState>(
            await new EfAssessmentAccessSource(harness.Factory).GetAsync(outcome.Identity.CaseId));
        Assert.Equal(canOpen, access.CanOpen);
        Assert.Equal(isReadOnly, access.IsReadOnly);
        var workspace = Assert.IsType<AssessmentWorkspace>(
            await new EfAssessmentWorkspaceSource(harness.Factory).GetAsync(outcome.Identity.CaseId, CaseWorkSelector.Current));
        Assert.Equal(state, workspace.Header.State);
        Assert.Equal(outcome.Identity.CaseId, workspace.Data.Identity.CaseId);
        Assert.Equal(outcome.Identity.CaseId, workspace.Assessment.CaseId);
        Assert.Equal("good", workspace.Assessment.Field("vehicle.condition")?.Value);
    }

    [Fact]
    public async Task AutomationSaveIsAttributedAndParityLoggedWithAStaffSave()
    {
        await using var harness = await Harness.CreateAsync(shared);
        var outcome = await harness.AcceptAsync("assessment-accept-1");
        var caseId = outcome.Identity.CaseId;

        // The Automation actor writes under the same lease and version
        // guards as a staff save; its values are the Case's values, attributed
        // to it (operator, 25 September 2026). It never records a finding.
        var automationLease = await harness.AcquireLeaseAsync(
            caseId,
            0,
            harness.AutomationActor,
            "assessment-lease-automation");
        var saved = await harness.SaveAssessment.ExecuteAsync(
            new(
                caseId,
                automationLease.Version,
                harness.AutomationActor,
                "mcp:assessment-save-1",
                "Automation recorded the assessment draft.",
                automationLease.Token,
                new Dictionary<string, string?>(StringComparer.Ordinal)
                {
                    // Not Good, which the Case already starts with.
                    ["vehicle.condition"] = "excellent",
                    ["damage.unrelated"] = "Kerbed nearside wheel",
                    // The findings and the valuation values are deliberately
                    // absent: a finding is recorded only by staff, and the
                    // Engineer's Value and its retail and trade are staff
                    // findings too.
                }),
            CancellationToken.None);

        Assert.Equal(1, saved.CaseVersion);
        // The two this save wrote, beside the agreed fee the Case took from
        // its Principal at creation.
        Assert.Equal(2, saved.Fields.Count(field => field.Path != AssessmentVocabulary.AgreedFee));
        Assert.All(saved.Fields, field => Assert.Equal(ActorKind.Automation, field.RecordedByKind));
        // An assessment save writes fields only; the lines are the Current
        // repair spec's, and none is in use yet.
        Assert.Empty(saved.EstimateLines);
        // No value waits for a review: nothing names a recorded field because
        // of who recorded it.
        Assert.DoesNotContain(saved.Readiness, item => item.Requirement.Contains("review", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(saved.Readiness, item => saved.Fields.Any(field => field.Path == item.Field));

        // A staff Engineer changes one value and re-posts another unchanged:
        // the changed value takes staff provenance, the unchanged one keeps
        // the automation's, and both saves left exactly the same shape of
        // permanent evidence (logging parity, side by side). The clock
        // advances so the two history rows order deterministically.
        harness.Advance(TimeSpan.FromMinutes(1));
        await harness.ReleaseLeaseAsync(caseId, harness.AutomationActor, "assessment-lease-automation-end", automationLease.Token);
        var staffLease = await harness.AcquireLeaseAsync(
            caseId,
            saved.CaseVersion,
            harness.EngineerActor,
            "assessment-lease-staff");
        var resaved = await harness.SaveAssessment.ExecuteAsync(
            new(
                caseId,
                staffLease.Version,
                harness.EngineerActor,
                "staff-assessment-save-1",
                "Engineer corrected the condition.",
                staffLease.Token,
                new Dictionary<string, string?>(StringComparer.Ordinal)
                {
                    ["vehicle.condition"] = "average",
                    ["damage.unrelated"] = "Kerbed nearside wheel"
                }),
            CancellationToken.None);
        var condition = resaved.Field("vehicle.condition");
        Assert.NotNull(condition);
        Assert.Equal("average", condition!.Value);
        Assert.Equal(ActorKind.Staff, condition.RecordedByKind);
        var unrelated = resaved.Field("damage.unrelated");
        Assert.NotNull(unrelated);
        Assert.Equal(ActorKind.Automation, unrelated!.RecordedByKind);

        await using var context = await harness.Factory.CreateDbContextAsync();
        var history = await context.ActionHistory.AsNoTracking()
            .Where(item => item.AggregateId == caseId.ToString("D") && item.EventKind == "case_assessment_saved")
            .OrderBy(item => item.OccurredAtUtc)
            .ToArrayAsync();
        Assert.Equal(2, history.Length);
        Assert.Equal(nameof(ActorKind.Automation), history[0].ActorKind);
        Assert.Equal("pegasus-automation", history[0].ActorSubjectId);
        Assert.Equal(nameof(ActorKind.Staff), history[1].ActorKind);
        Assert.All(history, entry =>
        {
            Assert.Equal("case", entry.AggregateType);
            Assert.Equal(caseId.ToString("D"), entry.AggregateId);
            Assert.Equal("Succeeded", entry.Outcome);
            Assert.False(string.IsNullOrWhiteSpace(entry.BeforeJson));
            Assert.False(string.IsNullOrWhiteSpace(entry.AfterJson));
            Assert.False(string.IsNullOrWhiteSpace(entry.Reason));
            Assert.Equal("case-assessment-edit/v1", entry.PolicyVersion);
        });
        Assert.Equal(2, await context.CaseWorkflowEvents.AsNoTracking()
            .CountAsync(item => item.CaseId == caseId
                && item.EventType == "case_assessment_saved"));
        Assert.Equal(2, await context.CaseHistory.AsNoTracking()
            .CountAsync(item => item.CaseId == caseId
                && item.EventType == "case_assessment_saved"));
    }

    [Fact]
    public async Task OperationKeyReplayReturnsTheOriginalResultAndConflictsOnDifferentMaterial()
    {
        await using var harness = await Harness.CreateAsync(shared);
        var outcome = await harness.AcceptAsync("assessment-accept-2");
        var caseId = outcome.Identity.CaseId;
        var lease = await harness.AcquireLeaseAsync(
            caseId,
            0,
            harness.AutomationActor,
            "assessment-lease-replay");
        SaveAssessmentRequest Request(string value) => new(
            caseId,
            lease.Version,
            harness.AutomationActor,
            "mcp:assessment-replay",
            "Automation recorded the assessment draft.",
            lease.Token,
            new Dictionary<string, string?>(StringComparer.Ordinal)
            {
                ["vehicle.condition"] = value
            });

        var first = await harness.SaveAssessment.ExecuteAsync(
            Request("excellent"),
            CancellationToken.None);
        Assert.Equal(1, first.CaseVersion);

        var replay = await harness.SaveAssessment.ExecuteAsync(
            Request("excellent"),
            CancellationToken.None);
        Assert.Equal(1, replay.CaseVersion);
        await using (var context = await harness.Factory.CreateDbContextAsync())
        {
            Assert.Equal(1, await context.CaseWorkflowEvents.AsNoTracking()
                .CountAsync(item => item.CaseId == caseId
                    && item.EventType == "case_assessment_saved"));
        }

        await Assert.ThrowsAsync<CaseOperationConflictException>(() =>
            harness.SaveAssessment.ExecuteAsync(Request("poor"), CancellationToken.None));
    }

    [Fact]
    public async Task StaleVersionsAndMissingLeasesFailClosed()
    {
        await using var harness = await Harness.CreateAsync(shared);
        var outcome = await harness.AcceptAsync("assessment-accept-3");
        var caseId = outcome.Identity.CaseId;

        await Assert.ThrowsAsync<CaseEditLeaseExpiredException>(() =>
            harness.SaveAssessment.ExecuteAsync(
                new(
                    caseId,
                    0,
                    harness.AutomationActor,
                    "mcp:assessment-noleased",
                    "Automation recorded the assessment draft.",
                    "not-a-lease",
                    new Dictionary<string, string?>(StringComparer.Ordinal)
                    {
                        ["vehicle.condition"] = "good"
                    }),
                CancellationToken.None));

        var lease = await harness.AcquireLeaseAsync(
            caseId,
            0,
            harness.AutomationActor,
            "assessment-lease-stale");
        await Assert.ThrowsAsync<CaseVersionConflictException>(() =>
            harness.SaveAssessment.ExecuteAsync(
                new(
                    caseId,
                    lease.Version + 5,
                    harness.AutomationActor,
                    "mcp:assessment-stale",
                    "Automation recorded the assessment draft.",
                    lease.Token,
                    new Dictionary<string, string?>(StringComparer.Ordinal)
                    {
                        ["vehicle.condition"] = "good"
                    }),
                CancellationToken.None));
    }

    [Fact]
    public async Task EarlierEstimateUpdateReplaysItsRecordedIdentityWithoutRevertingLaterEdits()
    {
        // A database of its own: it adds a database user.
        await using var harness = await Harness.CreateAsync();
        var caseId = (await harness.AcceptAsync("estimate-replay-case")).Identity.CaseId;
        var actor = harness.EngineerActor;
        var jobs = new EfAiJobStore(harness.Factory, harness.Clock);
        var save = new SaveEstimate(harness.RepairSpecifications, jobs);
        var lease1 = await harness.AcquireLeaseAsync(caseId, 0, actor, "replay-lease-1");
        var create = new SaveEstimateRequest(caseId, 0, actor, "replay-K1", "Recorded an estimate.",
            lease1.Token, null, new("Repairer", 40m, null, 20m),
            [new("repair", null, "Repair door", 2m, null, false, null, null, "judgement", null)],
            new(RepairSpecificationSourceRoute.Manual, null, null, null));
        var first = await save.ExecuteAsync(create, default);
        var lease2 = await harness.AcquireLeaseAsync(caseId, 1, actor, "replay-lease-2");
        var update = create with
        {
            EstimateId = first.SpecificationId, ExpectedVersion = 1, EditLeaseToken = lease2.Token,
            OperationKey = "replay-K2", Details = first.Details with { Name = "Engineer revision" },
            ExistingLineIds = first.Lines.Select(line => (Guid?)line.Id).ToArray(),
            Lines = [create.Lines[0] with { WorkUnits = 3m }],
        };
        var second = await save.ExecuteAsync(update, default);
        var lease3 = await harness.AcquireLeaseAsync(caseId, 2, actor, "replay-lease-3");
        var third = await save.ExecuteAsync(update with
        {
            ExpectedVersion = 2, EditLeaseToken = lease3.Token, OperationKey = "replay-K3",
            Details = second.Details with { Name = "Final revision" },
            ExistingLineIds = second.Lines.Select(line => (Guid?)line.Id).ToArray(),
            Lines = [create.Lines[0] with { WorkUnits = 4m }],
        }, default);

        // Reconstruct the store under the real Web runtime role. The replay
        // must read its permanent action result after LastOperationKey moved.
        await using var context = await harness.Factory.CreateDbContextAsync();
        await context.Database.ExecuteSqlRawAsync(
            "CREATE USER [estimate_replay_web] WITHOUT LOGIN; ALTER ROLE [pegasus_web_runtime_role] ADD MEMBER [estimate_replay_web];");
        await harness.Database.AsDatabaseUserAsync("estimate_replay_web", async connection =>
        {
            var resumed = new SaveEstimate(
                new EfRepairSpecificationStore(new ConnectedContextFactory(connection), harness.Clock), jobs);
            var replay = await resumed.ExecuteAsync(update, default);
            Assert.Equal(first.SpecificationId, replay.SpecificationId);
            Assert.Equal(third.Details.Name, replay.Details.Name);
            Assert.Equal(third.Lines[0].Id, replay.Lines[0].Id);
            Assert.Equal(4m, replay.Lines[0].WorkUnits);
            Assert.Equal(third.Lines[0].AmendedAtUtc, replay.Lines[0].AmendedAtUtc);
            await Assert.ThrowsAsync<CaseOperationConflictException>(() =>
                resumed.ExecuteAsync(update with { Details = update.Details with { Name = "Changed intent" } }, default));
            // Each save ended the lease it was made under, so a new operation
            // on the old page is refused for its lease before its version.
            await Assert.ThrowsAsync<CaseEditLeaseExpiredException>(() =>
                resumed.ExecuteAsync(update with { OperationKey = "new-stale-operation" }, default));
        });
        Assert.Equal(3, await context.CaseWorkflowEvents.CountAsync(item => item.CaseId == caseId && item.EventType.StartsWith("estimate_")));
        Assert.Equal(3, await context.ActionHistory.CountAsync(item => item.AggregateId == caseId.ToString("D") && item.EventKind.StartsWith("estimate_")));
        Assert.Equal(3, (await context.CaseWorkflows.SingleAsync(item => item.CaseId == caseId)).Version);
    }

    /// <summary>
    /// An estimate act from the Inspection view once the Audit exists writes
    /// the Inspection's own specification (operator, 2 October 2026); the
    /// Audit's is left exactly as it was.
    /// </summary>
    [Fact]
    public async Task APrimaryEstimateActOnAnAuditedCaseChangesTheInspectionSpecificationOnly()
    {
        await using var harness = await Harness.CreateAsync(shared);
        var caseId = (await harness.AcceptAsync("primary-estimate-case")).Identity.CaseId;
        var engineer = harness.EngineerActor;
        var save = new SaveEstimate(
            harness.RepairSpecifications, new EfAiJobStore(harness.Factory, harness.Clock));
        EstimateLineInput[] lines = [new("repair", null, "Repair door", 4m, null, false, null, null, "judgement", null)];
        SaveEstimateRequest Created(CaseEditLease lease, string operationKey) => new(
            caseId, lease.Version, engineer, operationKey, "Recorded the repairer's estimate.", lease.Token, null,
            new("Repairer", 80m, null, 20m, Vat: EstimateVatPolicy.For(RepairerVatStatus.Registered)),
            lines, new(RepairSpecificationSourceRoute.Manual, null, null, null));

        var inspectionLease = await harness.AcquireLeaseAsync(caseId, 0, engineer, "primary-estimate-lease-1");
        var inspection = await save.ExecuteAsync(
            Created(inspectionLease, "primary-estimate-inspection"), CancellationToken.None);
        var auditWorkId = await Reports.CaseReportGenerationPersistenceTests.GiveAuditAsync(
            harness.Factory, caseId, harness.Clock.GetUtcNow());
        var auditLease = await harness.AcquireLeaseAsync(caseId, 1, engineer, "primary-estimate-lease-2");
        var audit = await save.ExecuteAsync(Created(auditLease, "primary-estimate-audit"), CancellationToken.None);

        var editLease = await harness.AcquireLeaseAsync(caseId, 2, engineer, "primary-estimate-lease-3");
        await save.ExecuteAsync(
            new SaveEstimateRequest(
                caseId, editLease.Version, engineer, "primary-estimate-edit", "Repriced at the agreed rate.",
                editLease.Token, inspection.SpecificationId, inspection.Details with { LabourRate = 55m },
                lines, inspection.Source)
            {
                Work = CaseWorkSelector.Primary,
            },
            CancellationToken.None);

        await using var context = await harness.Factory.CreateDbContextAsync();
        var rows = await context.CaseRepairSpecifications.AsNoTracking()
            .Where(item => item.Work.CaseId == caseId)
            .ToDictionaryAsync(item => item.Id);
        Assert.Equal(2, rows.Count);
        Assert.Equal(caseId, rows[inspection.SpecificationId].WorkId);
        Assert.Equal(55m, rows[inspection.SpecificationId].LabourRate);
        Assert.True(rows[inspection.SpecificationId].IsCurrent);
        Assert.Equal(auditWorkId, rows[audit.SpecificationId].WorkId);
        Assert.Equal(80m, rows[audit.SpecificationId].LabourRate);
        Assert.True(rows[audit.SpecificationId].IsCurrent);
    }

    [Fact]
    public async Task NamedEstimatesUseReportsFreshnessWhenReselectingOrChangingCurrent()
    {
        await using var harness = await Harness.CreateAsync(shared);
        var outcome = await harness.AcceptAsync("estimate-accept-case");
        var caseId = outcome.Identity.CaseId;
        var engineer = harness.UserActor;
        var jobs = new EfAiJobStore(harness.Factory, harness.Clock);
        var save = new SaveEstimate(harness.RepairSpecifications, jobs);
        var duplicate = new DuplicateEstimate(harness.RepairSpecifications);
        var discard = new DiscardEstimate(harness.RepairSpecifications);
        var setCurrent = new SetCurrentEstimate(
            harness.RepairSpecifications, jobs, new ConfirmAiJob(jobs), harness.Clock);
        var list = new ListCaseEstimates(harness.RepairSpecifications);
        long version = 0;

        async Task<CaseEditLease> LeaseAsync(ActionActor actor, string key) =>
            await harness.AcquireLeaseAsync(caseId, version, actor, key);

        // A staff member's first estimate is the one the Case uses at once
        // (operator, 25 September 2026): there is no separate acceptance.
        var leaseA = await LeaseAsync(engineer, "estimate-lease-a");
        var repairer = await save.ExecuteAsync(
            new(caseId, leaseA.Version, engineer, "estimate-save-a", "Recorded the repairer's estimate.",
                leaseA.Token, null,
                new("Repairer", 40m, 0m, 20m,
                    Vat: EstimateVatPolicy.For(RepairerVatStatus.Registered)),
                [
                    new("new_part", null, "Door skin", null, 220.40m, false, "P-1234", null,
                        "official", null, Quantity: 1, Materials: 25m),
                    new("repair", null, "Repair nearside door", 2.5m, null, false, null, null,
                        "judgement", null),
                    new("paint_repair", null, "Paint door", null, null, false, null, null,
                        "judgement", null, PaintWorkUnits: 1.5m),
                ],
                new(RepairSpecificationSourceRoute.Manual, null, null, null)),
            CancellationToken.None);
        version++;
        Assert.Equal(RepairSpecificationState.Draft, repairer.State);
        Assert.Equal("Repairer", repairer.Details.Name);
        Assert.Equal(3, repairer.Lines.Count);
        Assert.All(repairer.Lines, line => Assert.Equal(ActorKind.Staff, line.RecordedByKind));
        Assert.True(repairer.IsCurrent);
        // The canonical B04 arithmetic: the one 40.00 hourly rate prices
        // panel (2.5h = 100.00) and paint (1.5h = 60.00) alike, and the
        // line materials (25.00) join Materials.
        Assert.Equal(220.40m + 100m + 60m + 25m, EstimateTotals.Compute(repairer).Printed.Net);
        Assert.Equal(repairer.SpecificationId,
            (await harness.RepairSpecifications.GetCurrentAsync(caseId, CancellationToken.None))!.SpecificationId);

        // Duplicate is a working copy: "<name> copy", Draft, Manual, lines
        // cloned, and not in use.
        var leaseCopy = await LeaseAsync(engineer, "estimate-lease-copy");
        var copy = await duplicate.ExecuteAsync(
            new(caseId, leaseCopy.Version, engineer, "estimate-duplicate", "Working copy.",
                leaseCopy.Token, repairer.SpecificationId),
            CancellationToken.None);
        version++;
        Assert.Equal("Repairer copy", copy.Details.Name);
        Assert.Equal(RepairSpecificationState.Draft, copy.State);
        Assert.Equal(RepairSpecificationSourceRoute.Manual, copy.Source.Route);
        Assert.Equal(3, copy.Lines.Count);
        Assert.Equal(repairer.Details.LabourRate, copy.Details.LabourRate);
        Assert.False(copy.IsCurrent);

        // Use repair spec on the estimate already in use changes nothing a
        // generated report pinned; its replay returns the same estimate.
        var (currentGenerationId, supersededGenerationId) = await SeedGenerationsAsync(harness, caseId);
        var leaseReselectA = await LeaseAsync(engineer, "estimate-lease-reselect-a");
        var reselectA = new SetCurrentEstimateRequest(
            caseId, leaseReselectA.Version, engineer, "estimate-reselect-a", "Keep using the repairer's estimate.",
            leaseReselectA.Token, repairer.SpecificationId);
        var reselectedA = await setCurrent.ExecuteAsync(reselectA, CancellationToken.None);
        version++;
        Assert.Equal(repairer.SpecificationId, reselectedA.SpecificationId);
        Assert.Equal(repairer.SpecificationId,
            (await setCurrent.ExecuteAsync(reselectA, CancellationToken.None)).SpecificationId);
        Assert.Equal("Confirmed", await harness.Database.ScalarAsync<string>(
            $"SELECT State FROM CaseReportGenerations WHERE Id = '{currentGenerationId:D}'"));
        Assert.Equal("Confirmed", await harness.Database.ScalarAsync<string>(
            $"SELECT State FROM CaseReportGenerations WHERE Id = '{supersededGenerationId:D}'"));
        Assert.Equal(0, await StaleRowCountAsync(harness, caseId));

        // A second staff estimate replaces the first as Current in the same
        // save, and the generation that costed the first goes stale.
        var leaseB = await LeaseAsync(engineer, "estimate-lease-b");
        var engineers = await save.ExecuteAsync(
            new(caseId, leaseB.Version, engineer, "estimate-save-b", "Recorded the Engineer's own estimate.",
                leaseB.Token, null,
                new("Engineer's", 45m, 0m, 0m,
                    Vat: EstimateVatPolicy.For(RepairerVatStatus.NotRegistered)),
                [new("repair", null, "Repair nearside door", 2m, null, false, null, null, "judgement", null)],
                new(RepairSpecificationSourceRoute.Manual, null, null, null)),
            CancellationToken.None);
        version++;
        Assert.Equal(3, engineers.Version);
        Assert.True(engineers.IsCurrent);
        Assert.Equal("Stale", await harness.Database.ScalarAsync<string>(
            $"SELECT State FROM CaseReportGenerations WHERE Id = '{currentGenerationId:D}'"));
        Assert.Equal("Confirmed", await harness.Database.ScalarAsync<string>(
            $"SELECT State FROM CaseReportGenerations WHERE Id = '{supersededGenerationId:D}'"));
        Assert.Equal(1, await StaleRowCountAsync(harness, caseId));
        Assert.Equal("current_estimate_saved", await LatestStaleReasonAsync(harness, caseId));
        var listed = await list.ExecuteAsync(caseId, CaseWorkSelector.Current, CancellationToken.None);
        Assert.Equal(3, listed.Count);
        Assert.Equal(engineers.SpecificationId, Assert.Single(listed, item => item.IsCurrent).SpecificationId);
        Assert.All(listed, item => Assert.Equal(RepairSpecificationState.Draft, item.State));
        Assert.Equal(engineers.SpecificationId,
            (await harness.RepairSpecifications.GetCurrentAsync(caseId, CancellationToken.None))!.SpecificationId);

        // Use repair spec switches back, clearing the previous Current in the
        // same transaction.
        var leaseUseA = await LeaseAsync(engineer, "estimate-lease-use-a");
        var currentA = await setCurrent.ExecuteAsync(
            new(caseId, leaseUseA.Version, engineer, "estimate-use-a", "Use the repairer's estimate.",
                leaseUseA.Token, repairer.SpecificationId),
            CancellationToken.None);
        version++;
        Assert.True(currentA.IsCurrent);
        listed = await list.ExecuteAsync(caseId, CaseWorkSelector.Current, CancellationToken.None);
        Assert.Equal(repairer.SpecificationId, Assert.Single(listed, item => item.IsCurrent).SpecificationId);

        // The estimate in use is edited in place, never discarded; the copy
        // is discarded, which deletes it.
        var leaseRefused = await LeaseAsync(engineer, "estimate-lease-refused");
        await Assert.ThrowsAsync<InvalidOperationException>(() => discard.ExecuteAsync(
            new(caseId, leaseRefused.Version, engineer, "estimate-discard-current", "Not wanted.",
                leaseRefused.Token, repairer.SpecificationId),
            CancellationToken.None));
        var edited = await save.ExecuteAsync(
            new(caseId, leaseRefused.Version, engineer, "estimate-edit-current", "Renamed the estimate in use.",
                leaseRefused.Token, repairer.SpecificationId, currentA.Details with { Name = "Repairer agreed" },
                [.. currentA.Lines.Select(RepairSpecificationScaling.ToInput)],
                currentA.Source,
                ExistingLineIds: [.. currentA.Lines.Select(line => (Guid?)line.Id)]),
            CancellationToken.None);
        version++;
        Assert.Equal(repairer.SpecificationId, edited.SpecificationId);
        Assert.Equal("Repairer agreed", edited.Details.Name);
        Assert.True(edited.IsCurrent);
        var leaseDiscard = await LeaseAsync(engineer, "estimate-lease-discard");
        await discard.ExecuteAsync(
            new(caseId, leaseDiscard.Version, engineer, "estimate-discard-copy", "Superfluous copy.",
                leaseDiscard.Token, copy.SpecificationId),
            CancellationToken.None);
        version++;
        listed = await list.ExecuteAsync(caseId, CaseWorkSelector.Current, CancellationToken.None);
        Assert.DoesNotContain(listed, item => item.SpecificationId == copy.SpecificationId);

        // AI draft: the Automation actor cites the Estimate job it holds; the
        // draft only proposes, so it is not in use until a staff member's
        // Use repair spec, which also completes the Draft-ready job.
        var job = await jobs.CreateAsync(
            new(AiJobKind.Estimate, AiJobSubjectKind.Case, caseId, outcome.Identity.Reference,
                "Draft an estimate at 60 % of the Engineer's Value.", 60, 12000m, engineer,
                "estimate-job-create", AiJobPolicy.DefaultExpiry),
            CancellationToken.None);
        var taken = await jobs.TransitionAsync(
            new(job.JobId, job.Version, AiJobState.Taken, harness.AutomationActor, "estimate-job-take",
                LeaseExpiresAtUtc: harness.Clock.GetUtcNow() + AiJobPolicy.LeaseDuration),
            CancellationToken.None);
        var leaseAi = await LeaseAsync(harness.AutomationActor, "estimate-lease-ai");
        var aiDraft = await save.ExecuteAsync(
            new(caseId, leaseAi.Version, harness.AutomationActor, "mcp:estimate-save-ai", "AI drafted an estimate.",
                leaseAi.Token, null,
                new("Claude draft", 40m, 0m, 20m,
                    Vat: EstimateVatPolicy.For(RepairerVatStatus.Registered)),
                [new("repair", null, "Repair nearside door", 3m, null, false, null, null, "judgement", "Visible damage")],
                new(RepairSpecificationSourceRoute.AiDraft, null, null, null),
                job.JobId),
            CancellationToken.None);
        version++;
        Assert.Equal(RepairSpecificationSourceRoute.AiDraft, aiDraft.Source.Route);
        Assert.Equal(job.JobId, aiDraft.AiJobId);
        Assert.False(aiDraft.IsCurrent);
        Assert.All(aiDraft.Lines, line => Assert.Equal(ActorKind.Automation, line.RecordedByKind));
        Assert.Equal(repairer.SpecificationId,
            (await harness.RepairSpecifications.GetCurrentAsync(caseId, CancellationToken.None))!.SpecificationId);
        await jobs.TransitionAsync(
            new(job.JobId, taken.Version, AiJobState.DraftReady, harness.AutomationActor, "estimate-job-ready",
                Result: new(AiJobResultKind.Estimate, aiDraft.SpecificationId.ToString("D"), null)),
            CancellationToken.None);

        await harness.ReleaseLeaseAsync(caseId, harness.AutomationActor, "estimate-lease-ai-end", leaseAi.Token);
        var leaseUseAi = await LeaseAsync(engineer, "estimate-lease-use-ai");
        var currentAi = await setCurrent.ExecuteAsync(
            new(caseId, leaseUseAi.Version, engineer, "estimate-use-ai", "Use the AI draft.",
                leaseUseAi.Token, aiDraft.SpecificationId),
            CancellationToken.None);
        version++;
        Assert.True(currentAi.IsCurrent);
        Assert.All(currentAi.Lines, line => Assert.Equal(ActorKind.Automation, line.RecordedByKind));
        Assert.Equal(AiJobState.Completed, (await jobs.GetAsync(job.JobId, CancellationToken.None))!.State);

        // The engineer's, the repairer's and the AI draft; the copy is gone.
        Assert.Equal(3, (await list.ExecuteAsync(caseId, CaseWorkSelector.Current, CancellationToken.None)).Count);
        Assert.Equal(version, (await harness.AcquireLeaseAsync(caseId, version, engineer, "estimate-lease-final")).Version);
    }

    // Report sent is writable (operator, 11 October 2026); Held is the one
    // open state whose assessment is read-only. A closed Case refuses earlier,
    // as closed.
    [Fact]
    public async Task AHeldCaseRejectsGuideValuationsAndOrdinaryEstimates()
    {
        await using var harness = await Harness.CreateAsync(shared);
        var caseId = (await harness.AcceptAsync("assessment-read-only-case")).Identity.CaseId;
        var engineer = harness.EngineerActor;
        await using (var setup = await harness.Factory.CreateDbContextAsync())
        {
            var workflow = await setup.CaseWorkflows.SingleAsync(item => item.CaseId == caseId);
            workflow.State = nameof(CaseLifecycleState.Held);
            await setup.SaveChangesAsync();
        }

        var lease = await harness.AcquireLeaseAsync(
            caseId, 0, engineer, "assessment-read-only-return-lease");
        var valuationRefusal = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            new EfCaseWorkspaceStore(harness.Factory, harness.Clock).SaveAsync(
                new SaveCaseWorkspaceRequest(
                    caseId,
                    lease.Version,
                    engineer,
                    "assessment-read-only-guide-valuation",
                    null,
                    lease.Token)
                {
                    Valuation = new(
                    [
                        new(
                            ValuationSource.Glasses,
                            new DateOnly(2031, 5, 6),
                            new TimeOnly(9, 30),
                            42_000,
                            12_500m,
                            10_250m,
                            new DateOnly(2031, 5, 1))
                    ])
                },
                CancellationToken.None));
        Assert.Equal("The Case cannot be saved in its current state.", valuationRefusal.Message);

        var estimateRefusal = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            harness.RepairSpecifications.SaveEstimateAsync(
                new(
                    caseId,
                    lease.Version,
                    engineer,
                    "assessment-read-only-ordinary-estimate",
                    "Attempted ordinary estimate on a read-only Case.",
                    lease.Token,
                    null,
                    new("Read-only estimate", 40m, null, 20m),
                    [new("repair", null, "Repair door", 2m, null, false, null, null, "judgement", null)],
                    new(RepairSpecificationSourceRoute.Manual, null, null, null)),
                CancellationToken.None));
        Assert.Contains("read-only", estimateRefusal.Message, StringComparison.Ordinal);

        Assert.Empty(await harness.Valuations.ListForCaseAsync(caseId, CaseWorkSelector.Current, CancellationToken.None));
        Assert.Empty(await harness.RepairSpecifications.ListEstimatesAsync(caseId, CaseWorkSelector.Current, CancellationToken.None));
    }

    [Fact]
    public async Task ImportedDocumentStorePreservesAuthorityOnReplayAndPutsAStaffImportInUse()
    {
        // A database of its own: it adds a database user.
        await using var harness = await Harness.CreateAsync();
        var caseId = (await harness.AcceptAsync("import-store-case")).Identity.CaseId;
        var engineer = harness.EngineerActor;
        var lease = await harness.AcquireLeaseAsync(caseId, 0, engineer, "import-store-lease");
        var parsed = new Pegasus.Infrastructure.Glass.GlassEstimateXmlParser()
            .Parse(System.Text.Encoding.UTF8.GetBytes(GlassEstimateXmlParserTests.GlassExport.BuildXml()));
        var hash = Convert.ToHexStringLower(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(GlassEstimateXmlParserTests.GlassExport.BuildXml())));
        var source = new RepairSpecificationSource(RepairSpecificationSourceRoute.Glasses,
            "estimate-import:store-contract", parsed.SourceVersion, hash);
        // Chosen VAT/rate are existing Engineer header inputs, not inferred
        // from source VAT. The canonical caller separately proves Unknown VAT.
        var request = new SaveEstimateRequest(caseId, 0, engineer, "import-store-save", ImportRawEstimate.ImportReason,
            lease.Token, null, new("Glass's 1", 40m, null, 20m,
                Vat: EstimateVatPolicy.For(RepairerVatStatus.Registered)), parsed.Lines, source);
        var authority = new ImportRawEstimateRequest(engineer, caseId, 0, lease.Token,
            Guid.NewGuid(), Guid.NewGuid(), hash, request.OperationKey, request.Details.Name);
        // Not ready and Review are assessment-writable since the 17 September
        // ruling; the import is refused only where the assessment is read-only.
        foreach (var state in new[] { CaseLifecycleState.Held })
        {
            await using var setup = await harness.Factory.CreateDbContextAsync();
            var workflow = await setup.CaseWorkflows.SingleAsync(row => row.CaseId == caseId);
            workflow.State = state.ToString();
            await setup.SaveChangesAsync();
            var authorityRefusal = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                harness.RepairSpecifications.RequireImportAuthorityAsync(authority, default));
            Assert.Contains("read-only", authorityRefusal.Message, StringComparison.Ordinal);
            var saveRefusal = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                harness.RepairSpecifications.SaveImportedEstimateAsync(request, default));
            Assert.Contains("read-only", saveRefusal.Message, StringComparison.Ordinal);
            Assert.Empty(await harness.RepairSpecifications.ListEstimatesAsync(caseId, CaseWorkSelector.Current, default));
            Assert.Equal(0, (await setup.CaseWorkflows.AsNoTracking().SingleAsync(row => row.CaseId == caseId)).Version);
            Assert.False(await setup.ActionHistory.AnyAsync(row => row.CorrelationId == request.OperationKey));
        }
        await SetReportPreparationAsync(harness.Factory, caseId);
        await using var context = await harness.Factory.CreateDbContextAsync();
        await context.Database.ExecuteSqlRawAsync(
            "CREATE USER [estimate_import_web] WITHOUT LOGIN; ALTER ROLE [pegasus_web_runtime_role] ADD MEMBER [estimate_import_web];");
        var imported = await harness.Database.AsDatabaseUserAsync("estimate_import_web", async connection =>
        {
            var store = new EfRepairSpecificationStore(new ConnectedContextFactory(connection), harness.Clock);
            await store.RequireImportAuthorityAsync(authority, default);
            await store.RequireImportAuthorityAsync(authority, default);
            var saved = await store.SaveImportedEstimateAsync(request, default);
            // A staff member's import is the repair spec the Case uses at once.
            Assert.Equal(RepairSpecificationState.Draft, saved.State);
            Assert.True(saved.IsCurrent);
            Assert.Equal(saved.SpecificationId, (await store.GetCurrentAsync(caseId, default))!.SpecificationId);
            // The import ended the lease it was made under.
            await Assert.ThrowsAsync<CaseEditLeaseExpiredException>(() => store.RequireImportAuthorityAsync(authority, default));
            await Assert.ThrowsAsync<CaseEditLeaseExpiredException>(() => store.SaveImportedEstimateAsync(request, default));
            return saved;
        });

        var visibleHistoryBeforeBinding = await new EfCaseQueryStore(harness.Factory, harness.Clock)
            .ListHistoryAsync(caseId, default);
        await Assert.ThrowsAsync<CaseOperationConflictException>(() =>
            harness.RepairSpecifications.BindSourceHashReplayAsync(
                caseId, CaseWorkSelector.Current, "wrong-work-return", hash, imported.SpecificationId, Guid.NewGuid(), engineer, default));
        var bound = await harness.RepairSpecifications.BindSourceHashReplayAsync(
            caseId,
            CaseWorkSelector.Current,
            "import-store-source-replay",
            hash,
            imported.SpecificationId,
            caseId,
            engineer,
            default);
        Assert.Equal(imported.SpecificationId, bound.EstimateId);
        var exactReplay = await harness.RepairSpecifications.ProbeSourceHashReplayAsync(
            caseId, CaseWorkSelector.Current, "import-store-source-replay", hash.ToUpperInvariant(), default);
        Assert.Equal(imported.SpecificationId, exactReplay!.EstimateId);
        await Assert.ThrowsAsync<CaseOperationConflictException>(() =>
            harness.RepairSpecifications.ProbeSourceHashReplayAsync(
                caseId, CaseWorkSelector.Current, "import-store-source-replay", new string('a', 64), default));
        var visibleHistoryAfterBinding = await new EfCaseQueryStore(harness.Factory, harness.Clock)
            .ListHistoryAsync(caseId, default);
        Assert.Equal(visibleHistoryBeforeBinding.Count, visibleHistoryAfterBinding.Count);
        await using (var verifyContext = await harness.Factory.CreateDbContextAsync())
        {
            Assert.Equal(
                1,
                await verifyContext.CaseWorkflows.AsNoTracking()
                    .Where(row => row.CaseId == caseId)
                    .Select(row => row.Version)
                    .SingleAsync());
            var bindingAfter = await verifyContext.ActionHistory.AsNoTracking()
                .Where(row => row.AggregateType == "case"
                    && row.AggregateId == caseId.ToString("D")
                    && row.CorrelationId == "import-store-source-replay"
                    && row.EventKind == "estimate_source_replay_bound")
                .Select(row => row.AfterJson)
                .SingleAsync();
            Assert.Contains(imported.SpecificationId.ToString("D"), bindingAfter, StringComparison.OrdinalIgnoreCase);
        }

        var live = await harness.AcquireLeaseAsync(caseId, 1, engineer, "import-store-replay-lease");
        var replay = await harness.RepairSpecifications.SaveImportedEstimateAsync(request with
        {
            ExpectedVersion = 1, EditLeaseToken = live.Token, OperationKey = "import-store-second-completion"
        }, default);
        Assert.Equal(imported.SpecificationId, replay.SpecificationId);
        await harness.RepairSpecifications.RequireImportAuthorityAsync(authority with
        {
            ExpectedVersion = 1, EditLeaseToken = live.Token
        }, default);
        var jobs = new EfAiJobStore(harness.Factory, harness.Clock);
        var use = new SetCurrentEstimate(harness.RepairSpecifications, jobs, new ConfirmAiJob(jobs), harness.Clock);
        var useRequest = new SetCurrentEstimateRequest(caseId, 1, engineer, "import-store-use", "Use repair spec.", live.Token, imported.SpecificationId);
        await Assert.ThrowsAsync<InvalidOperationException>(() => use.ExecuteAsync(useRequest with { Actor = harness.AutomationActor }, default));
        var inUse = await use.ExecuteAsync(useRequest, default);
        Assert.True(inUse.IsCurrent);
        Assert.Single(await harness.RepairSpecifications.ListEstimatesAsync(caseId, CaseWorkSelector.Current, default));
        Assert.Equal(2, (await context.CaseWorkflows.AsNoTracking().SingleAsync(row => row.CaseId == caseId)).Version);

        // Once the Case has another work, the earlier binding still names
        // the original spec and cannot be used on the created Audit.
        context.CaseWorks.Add(new CaseWorkEntity
        {
            Id = Guid.NewGuid(), CaseId = caseId, Kind = CaseWorkKinds.Audit, CreatedAtUtc = harness.Clock.GetUtcNow()
        });
        await context.SaveChangesAsync();
        var original = await harness.RepairSpecifications.ProbeSourceHashReplayAsync(
            caseId, CaseWorkSelector.Primary, "import-store-source-replay", hash, default);
        Assert.Equal(imported.SpecificationId, original!.EstimateId);
        await Assert.ThrowsAsync<CaseOperationConflictException>(() =>
            harness.RepairSpecifications.ProbeSourceHashReplayAsync(
                caseId, CaseWorkSelector.Current, "import-store-source-replay", hash, default));
    }

    [Fact]
    public async Task SourceHashReplayRejectsOperationKeyUsedToSetCurrentEstimate()
    {
        await using var harness = await Harness.CreateAsync(shared);
        var caseId = (await harness.AcceptAsync("import-store-collision-case")).Identity.CaseId;
        var engineer = harness.EngineerActor;
        var lease = await harness.AcquireLeaseAsync(caseId, 0, engineer, "import-store-collision-lease");
        var xml = System.Text.Encoding.UTF8.GetBytes(GlassEstimateXmlParserTests.GlassExport.BuildXml());
        var parsed = new Pegasus.Infrastructure.Glass.GlassEstimateXmlParser().Parse(xml);
        var hash = Convert.ToHexStringLower(SHA256.HashData(xml));
        var request = new SaveEstimateRequest(
            caseId, 0, engineer, "import-store-collision-import", ImportRawEstimate.ImportReason,
            lease.Token, null,
            new("Glass's 1", 40m, null, 20m,
                Vat: EstimateVatPolicy.For(RepairerVatStatus.Registered)),
            parsed.Lines,
            new(RepairSpecificationSourceRoute.Glasses, "estimate-import:collision", parsed.SourceVersion, hash));
        var imported = await harness.RepairSpecifications.SaveImportedEstimateAsync(request, default);

        const string collisionKey = "import-store-collision-set-current";
        var live = await harness.AcquireLeaseAsync(caseId, 1, engineer, "import-store-collision-use-lease");
        var jobs = new EfAiJobStore(harness.Factory, harness.Clock);
        var use = new SetCurrentEstimate(
            harness.RepairSpecifications,
            jobs,
            new ConfirmAiJob(jobs),
            harness.Clock);
        await use.ExecuteAsync(
            new(caseId, live.Version, engineer, collisionKey, "Use the imported estimate.", live.Token, imported.SpecificationId),
            default);

        var creationReplay = await harness.RepairSpecifications.BindSourceHashReplayAsync(
            caseId, CaseWorkSelector.Current, request.OperationKey, hash, imported.SpecificationId, caseId, engineer, default);
        Assert.Equal(imported.SpecificationId, creationReplay.EstimateId);
        await Assert.ThrowsAsync<CaseOperationConflictException>(() =>
            harness.RepairSpecifications.BindSourceHashReplayAsync(
                caseId, CaseWorkSelector.Current, collisionKey, hash, imported.SpecificationId, caseId, engineer, default));

        await using var verify = await harness.Factory.CreateDbContextAsync();
        Assert.False(await verify.ActionHistory.AnyAsync(item =>
            item.AggregateType == "case"
            && item.AggregateId == caseId.ToString("D")
            && item.CorrelationId == collisionKey
            && item.EventKind == "estimate_source_replay_bound"));
    }

    /// <summary>
    /// B04: the whole canonical estimate model survives the round trip. The
    /// header keeps its four discounts, the repairer's VAT position and the
    /// categories that position charges, and the rate card the one rate came
    /// from; every line keeps the facts the editor never shows - its
    /// materials, the values the source document stated, the document and
    /// row it came from, and its amendment attribution. The money is the one
    /// totals owner's live calculation over what was recorded.
    /// </summary>
    [Fact]
    public async Task AnEstimatesCanonicalHeaderAndLinesRoundTrip()
    {
        // A database of its own: it changes the labour rate cards every Case prices from.
        await using var harness = await Harness.CreateAsync();
        var outcome = await harness.AcceptAsync("estimate-canonical-accept");
        var caseId = outcome.Identity.CaseId;
        var engineer = harness.EngineerActor;
        var save = new SaveEstimate(
            harness.RepairSpecifications,
            new EfAiJobStore(harness.Factory, harness.Clock));

        var rateCardAdministrator = ActionActor.Staff(Guid.NewGuid(), [StaffRole.Administrator]);
        var rateCards = new EfLabourRateCardStore(harness.Factory, harness.Clock, new MemoryCache(new MemoryCacheOptions()));
        var standard = LabourRateCardAdministration.ForNewSpecification(await rateCards.ListAsync(CancellationToken.None))!;
        var rateCard = await rateCards.SaveAsync(
            new(standard.Id, 52.50m, standard.Version, rateCardAdministrator,
                "Set rate", "estimate-canonical-rate-set"),
            CancellationToken.None);
        var documentVersionId = Guid.NewGuid();
        var documentSha = new string('c', 64);
        var amendedAtUtc = StartUtc.AddHours(2);
        var origin = new EstimateLineOrigin(
            "new_part", "Door skin", "P-1234", 1, null, null, 240.00m, 12.50m);
        var details = new EstimateDetails(
            "Repairer", 40m, 110m, 20m,
            new EstimateDiscounts(0.125m, 0.05m, 0.1m, 0.025m),
            new EstimateVatPolicy(
                RepairerVatStatus.NotRegistered,
                EstimateVatCategories.Parts | EstimateVatCategories.Materials,
                false));
        var lines = new[]
        {
            new EstimateLineInput("new_part", null, "Door skin", null, 220.40m, false, "P-1234", null,
                "official", null, Quantity: 1, Materials: 12.50m,
                Origin: origin,
                SourceDocumentIdentity: "estimate-import:estimate-canonical-save",
                SourceDocumentVersionId: documentVersionId,
                SourceDocumentSha256: documentSha,
                SourceRowIdentity: "parts:1",
                AmendedBy: engineer.SubjectId,
                AmendedAtUtc: amendedAtUtc),
            new EstimateLineInput("repair", null, "Repair nearside door", 2.5m, null, false, null, null,
                "judgement", null, Materials: 25m),
        };
        var source = new RepairSpecificationSource(RepairSpecificationSourceRoute.Manual, null, null, null);

        var lease = await harness.AcquireLeaseAsync(caseId, 0, engineer, "estimate-canonical-lease");
        var saved = await save.ExecuteAsync(
            new(caseId, lease.Version, engineer, "estimate-canonical-save",
                "Recorded the repairer's estimate.", lease.Token, null, details,
                lines, source)
            {
                SelectedRateCardId = rateCard.Id,
                SelectedRateCardVersion = rateCard.Version,
            },
            CancellationToken.None);

        var read = (await harness.RepairSpecifications.GetVersionAsync(
            caseId, saved.SpecificationId, CancellationToken.None))!;
        var initialRateSnapshot = new EstimateRateSnapshot(
            rateCard.Id, rateCard.Version, rateCard.HourlyRate);
        Assert.Equal(details.Discounts, read.Details.Discounts);
        Assert.Equal(details.Vat, read.Details.Vat);
        Assert.Equal(initialRateSnapshot, read.Details.Rate);
        // One rate column: the snapshot's rate is the estimate's labour rate,
        // never a second stored figure that could disagree with it.
        Assert.Equal(52.50m, read.Details.LabourRate);
        Assert.Equal(52.50m, read.Details.HourlyRate);

        var editLease = await harness.AcquireLeaseAsync(
            caseId, 1, engineer, "estimate-canonical-edit-lease");
        await Assert.ThrowsAsync<ArgumentException>(() => save.ExecuteAsync(
            new(caseId, editLease.Version, engineer, "estimate-canonical-forged-rate",
                "Attempt a forged rate snapshot.", editLease.Token, saved.SpecificationId,
                read.Details with
                {
                    Rate = new EstimateRateSnapshot(Guid.NewGuid(), 1, read.Details.LabourRate ?? 0m)
                },
                lines, source,
                ExistingLineIds: read.Lines.Select(line => (Guid?)line.Id).ToArray()),
            CancellationToken.None));

        var revisedRateCard = await rateCards.SaveAsync(
            new(rateCard.Id, 80m, rateCard.Version, rateCardAdministrator,
                "Revise rate", "estimate-canonical-rate-revise"),
            CancellationToken.None);
        Assert.Equal(80m, revisedRateCard.HourlyRate);

        var resaved = await save.ExecuteAsync(
            new(caseId, editLease.Version, engineer, "estimate-canonical-edit",
                "Retain the estimate's recorded rate.", editLease.Token, saved.SpecificationId,
                read.Details, lines, source,
                ExistingLineIds: read.Lines.Select(line => (Guid?)line.Id).ToArray()),
            CancellationToken.None);
        Assert.Equal(initialRateSnapshot, resaved.Details.Rate);
        Assert.Equal(52.50m, resaved.Details.LabourRate);
        Assert.Equal(52.50m, resaved.Details.HourlyRate);

        Assert.Equal(
            "NotRegistered",
            await harness.Database.ScalarAsync<string>(
                "SELECT RepairerVatStatus FROM CaseRepairSpecifications "
                + $"WHERE Id = '{saved.SpecificationId:D}'"));

        var part = read.Lines[0];
        Assert.Equal(12.50m, part.Materials);
        Assert.Equal(origin, part.Origin);
        Assert.Equal("estimate-import:estimate-canonical-save", part.SourceDocumentIdentity);
        Assert.Equal(documentVersionId, part.SourceDocumentVersionId);
        Assert.Equal(documentSha, part.SourceDocumentSha256);
        Assert.Equal("parts:1", part.SourceRowIdentity);
        Assert.Equal(engineer.SubjectId, part.AmendedBy);
        Assert.Equal(amendedAtUtc, part.AmendedAtUtc);
        var labour = read.Lines[1];
        Assert.Null(labour.Origin);
        Assert.Null(labour.SourceRowIdentity);
        Assert.Null(labour.AmendedBy);

        var totals = EstimateTotals.Compute(read);
        Assert.Equal(RepairSpecificationPolicy.PolicyVersion, totals.CalculationPolicyVersion);
        Assert.Equal(20m, totals.VatPercent);
        // A repairer who is not VAT registered charges parts and materials
        // and never labour, so the printed VAT stands on that base alone.
        Assert.Equal(
            decimal.Round(
                (totals.Raw.Parts + totals.Raw.Materials) * 20m / 100m,
                2,
                MidpointRounding.AwayFromZero),
            totals.Printed.Vat);
    }

    /// <summary>
    /// A staff import is the Case's Current repair spec at once, priced on
    /// the labour-rate card the import selected; the store resolves the
    /// card's rate inside its own transaction (operator, 25 September 2026).
    /// </summary>
    [Fact]
    public async Task AStaffImportIsInUseAtOnceOnTheSelectedRateCard()
    {
        // A database of its own: it changes the labour rate cards every Case prices from.
        await using var harness = await Harness.CreateAsync();
        var caseId = (await harness.AcceptAsync("import-in-use-case")).Identity.CaseId;
        var engineer = harness.EngineerActor;
        var rateCards = new EfLabourRateCardStore(harness.Factory, harness.Clock, new MemoryCache(new MemoryCacheOptions()));
        var standard = LabourRateCardAdministration.ForNewSpecification(await rateCards.ListAsync(CancellationToken.None))!;
        var rateCard = await rateCards.SaveAsync(
            new(standard.Id, 80m, standard.Version,
                ActionActor.Staff(Guid.NewGuid(), [StaffRole.Administrator]),
                "Set rate", "import-in-use-rate-set"),
            CancellationToken.None);
        var xml = System.Text.Encoding.UTF8.GetBytes(GlassEstimateXmlParserTests.GlassExport.BuildXml());
        var parsed = new Pegasus.Infrastructure.Glass.GlassEstimateXmlParser().Parse(xml);
        var hash = Convert.ToHexStringLower(SHA256.HashData(xml));
        var lease = await harness.AcquireLeaseAsync(caseId, 0, engineer, "import-in-use-lease");

        var imported = await harness.RepairSpecifications.SaveImportedEstimateAsync(
            new(caseId, 0, engineer, "import-in-use-save", ImportRawEstimate.ImportReason,
                lease.Token, null, new("Glass's 1", null, null, 20m), parsed.Lines,
                new(RepairSpecificationSourceRoute.Glasses, "estimate-import:in-use", parsed.SourceVersion, hash))
            {
                SelectedRateCardId = rateCard.Id,
                SelectedRateCardVersion = rateCard.Version,
            },
            CancellationToken.None);

        Assert.True(imported.IsCurrent);
        Assert.Equal(RepairSpecificationState.Draft, imported.State);
        Assert.Equal(80m, imported.Details.LabourRate);
        Assert.Equal(new EstimateRateSnapshot(rateCard.Id, rateCard.Version, 80m), imported.Details.Rate);
        Assert.Equal(RepairerVatStatus.Registered, imported.Details.VatPolicy.RepairerStatus);
        var current = (await harness.RepairSpecifications.GetCurrentAsync(caseId, CancellationToken.None))!;
        Assert.Equal(imported.SpecificationId, current.SpecificationId);
        Assert.Equal(80m, current.Details.HourlyRate);
    }

    /// <summary>
    /// An imported Glass's document's VIN fills the work's empty VIN as system
    /// work after the import, recorded as Glass's (operator, 7 October 2026).
    /// </summary>
    [Fact]
    public async Task AnImportFillsTheWorksEmptyVinAfterTheImport()
    {
        await using var harness = await Harness.CreateAsync(shared);
        var caseId = (await harness.AcceptAsync("import-vin-case")).Identity.CaseId;
        var engineer = harness.EngineerActor;
        var xml = System.Text.Encoding.UTF8.GetBytes(
            GlassEstimateXmlParserTests.GlassExport.BuildXml(vin: "TESTVEH0A1B2C3D45"));
        var parsed = new Pegasus.Infrastructure.Glass.GlassEstimateXmlParser().Parse(xml);
        var hash = Convert.ToHexStringLower(SHA256.HashData(xml));
        var lease = await harness.AcquireLeaseAsync(caseId, 0, engineer, "import-vin-lease");

        await harness.RepairSpecifications.SaveImportedEstimateAsync(
            new(caseId, 0, engineer, "import-vin-save", ImportRawEstimate.ImportReason,
                lease.Token, null, new("Glass's 1", null, null, 20m), parsed.Lines,
                new(RepairSpecificationSourceRoute.Glasses, "estimate-import:vin", parsed.SourceVersion, hash))
            {
                Vin = parsed.Vin,
            },
            CancellationToken.None);

        await using var context = await harness.Factory.CreateDbContextAsync();
        var vin = await context.CaseAssessmentFields.AsNoTracking()
            .SingleAsync(row => row.WorkId == caseId && row.FieldPath == AssessmentVocabulary.VehicleVin);
        Assert.Equal("TESTVEH0A1B2C3D45", vin.Value);
        Assert.Equal(ActorKind.Automation.ToString(), vin.RecordedByKind);
        Assert.Equal(GlassVinFillPolicy.RecorderId, vin.RecordedBy);
        Assert.Equal(2, (await context.CaseWorkflows.AsNoTracking().SingleAsync(row => row.CaseId == caseId)).Version);
        Assert.Equal(GlassVinFillWriter.EventType, (await context.CaseWorkflowEvents.AsNoTracking()
            .SingleAsync(row => row.CaseId == caseId && row.AfterVersion == 2)).EventType);
    }

    /// <summary>
    /// The Case Save of a new typed spec replaces the Current one in the same
    /// transaction. The filtered unique index allows one Current row per work,
    /// so the previous Current is cleared before the new row lands.
    /// </summary>
    [Fact]
    public async Task ANewTypedSpecReplacesTheCurrentOneInOneCaseSave()
    {
        await using var harness = await Harness.CreateAsync(shared);
        var caseId = (await harness.AcceptAsync("typed-replaces-current-case")).Identity.CaseId;
        var engineer = harness.EngineerActor;
        var workspace = new EfCaseWorkspaceStore(harness.Factory, harness.Clock);

        var firstLease = await harness.AcquireLeaseAsync(caseId, 0, engineer, "typed-current-lease-1");
        var first = await workspace.SaveAsync(
            new SaveCaseWorkspaceRequest(caseId, firstLease.Version, engineer, "typed-current-save-1",
                "Recorded the repairer's spec.", firstLease.Token)
            {
                Estimate = new(null, new("Repairer", 40m, 0m, 20m),
                    [new("repair", null, "Repair door", 2m, null, false, null, null, "judgement", null)]),
            },
            CancellationToken.None);
        var firstSpec = Assert.IsType<RepairSpecificationVersion>(first.Estimate);
        Assert.True(firstSpec.IsCurrent);

        var (currentGenerationId, _) = await SeedGenerationsAsync(harness, caseId);
        var secondLease = await harness.AcquireLeaseAsync(caseId, first.Version, engineer, "typed-current-lease-2");
        var second = await workspace.SaveAsync(
            new SaveCaseWorkspaceRequest(caseId, secondLease.Version, engineer, "typed-current-save-2",
                "Recorded the Engineer's own spec.", secondLease.Token)
            {
                Estimate = new(null, new("Engineer's", 45m, 0m, 20m),
                    [new("new_part", null, "Door skin", null, 220.40m, false, "P-1", null, "official", null, Quantity: 1)]),
            },
            CancellationToken.None);

        var secondSpec = Assert.IsType<RepairSpecificationVersion>(second.Estimate);
        Assert.True(secondSpec.IsCurrent);
        Assert.Equal(first.Version + 1, second.Version);
        var listed = await harness.RepairSpecifications.ListEstimatesAsync(
            caseId, CaseWorkSelector.Current, CancellationToken.None);
        Assert.Equal(2, listed.Count);
        Assert.Equal(secondSpec.SpecificationId, Assert.Single(listed, item => item.IsCurrent).SpecificationId);
        Assert.False(listed.Single(item => item.SpecificationId == firstSpec.SpecificationId).IsCurrent);
        // The report that costed the first spec is out of date.
        Assert.Equal("Stale", await harness.Database.ScalarAsync<string>(
            $"SELECT State FROM CaseReportGenerations WHERE Id = '{currentGenerationId:D}'"));
        await using var context = await harness.Factory.CreateDbContextAsync();
        var history = await context.ActionHistory.AsNoTracking()
            .Where(item => item.AggregateId == caseId.ToString("D") && item.CorrelationId == "typed-current-save-2")
            .Select(item => item.EventKind)
            .ToArrayAsync();
        Assert.Equal(["case_workspace_saved"], history);
    }

    /// <summary>
    /// The spec in use is edited in place: the edit keeps it Current and
    /// stales the report that costed it. An edit of another spec does not.
    /// </summary>
    [Fact]
    public async Task EditingTheSpecInUseKeepsItCurrentAndStalesTheReport()
    {
        await using var harness = await Harness.CreateAsync(shared);
        var caseId = (await harness.AcceptAsync("edit-in-use-case")).Identity.CaseId;
        var engineer = harness.EngineerActor;
        var jobs = new EfAiJobStore(harness.Factory, harness.Clock);
        var save = new SaveEstimate(harness.RepairSpecifications, jobs);
        var duplicate = new DuplicateEstimate(harness.RepairSpecifications);

        var createLease = await harness.AcquireLeaseAsync(caseId, 0, engineer, "edit-in-use-lease-create");
        var inUse = await save.ExecuteAsync(
            new(caseId, createLease.Version, engineer, "edit-in-use-create", "Recorded the spec.",
                createLease.Token, null, new("Repairer", 40m, 0m, 20m),
                [new("repair", null, "Repair door", 2m, null, false, null, null, "judgement", null)],
                new(RepairSpecificationSourceRoute.Manual, null, null, null)),
            CancellationToken.None);
        Assert.True(inUse.IsCurrent);
        var copyLease = await harness.AcquireLeaseAsync(caseId, 1, engineer, "edit-in-use-lease-copy");
        var copy = await duplicate.ExecuteAsync(
            new(caseId, copyLease.Version, engineer, "edit-in-use-copy", "Working copy.",
                copyLease.Token, inUse.SpecificationId),
            CancellationToken.None);
        Assert.False(copy.IsCurrent);

        var (currentGenerationId, _) = await SeedGenerationsAsync(harness, caseId);
        var copyEditLease = await harness.AcquireLeaseAsync(caseId, 2, engineer, "edit-in-use-lease-copy-edit");
        await save.ExecuteAsync(
            new(caseId, copyEditLease.Version, engineer, "edit-in-use-copy-edit", "Repriced the copy.",
                copyEditLease.Token, copy.SpecificationId, copy.Details with { LabourRate = 55m },
                [.. copy.Lines.Select(RepairSpecificationScaling.ToInput)], copy.Source,
                ExistingLineIds: [.. copy.Lines.Select(line => (Guid?)line.Id)]),
            CancellationToken.None);
        Assert.Equal(0, await StaleRowCountAsync(harness, caseId));

        var editLease = await harness.AcquireLeaseAsync(caseId, 3, engineer, "edit-in-use-lease-edit");
        var edited = await save.ExecuteAsync(
            new(caseId, editLease.Version, engineer, "edit-in-use-edit", "Repriced the spec in use.",
                editLease.Token, inUse.SpecificationId, inUse.Details with { LabourRate = 60m },
                [.. inUse.Lines.Select(RepairSpecificationScaling.ToInput)], inUse.Source,
                ExistingLineIds: [.. inUse.Lines.Select(line => (Guid?)line.Id)]),
            CancellationToken.None);

        Assert.Equal(inUse.SpecificationId, edited.SpecificationId);
        Assert.True(edited.IsCurrent);
        Assert.Equal(60m, edited.Details.LabourRate);
        Assert.Equal("Stale", await harness.Database.ScalarAsync<string>(
            $"SELECT State FROM CaseReportGenerations WHERE Id = '{currentGenerationId:D}'"));
        Assert.Equal(1, await StaleRowCountAsync(harness, caseId));
    }

    /// <summary>
    /// Discard deletes the spec with its lines and numbered versions, and the
    /// Case history keeps the reason (operator, 11 October 2026). Importing
    /// the same document again lands a fresh estimate, in use at once.
    /// </summary>
    [Fact]
    public async Task ReimportingADiscardedSourceMakesAFreshCurrentSpec()
    {
        await using var harness = await Harness.CreateAsync(shared);
        var caseId = (await harness.AcceptAsync("reimport-discarded-case")).Identity.CaseId;
        var engineer = harness.EngineerActor;
        var xml = System.Text.Encoding.UTF8.GetBytes(GlassEstimateXmlParserTests.GlassExport.BuildXml());
        var parsed = new Pegasus.Infrastructure.Glass.GlassEstimateXmlParser().Parse(xml);
        var hash = Convert.ToHexStringLower(SHA256.HashData(xml));
        SaveEstimateRequest Import(long version, string token, string key) => new(
            caseId, version, engineer, key, ImportRawEstimate.ImportReason, token, null,
            new("Glass's 1", 40m, null, 20m), parsed.Lines,
            new(RepairSpecificationSourceRoute.Glasses, "estimate-import:reimport", parsed.SourceVersion, hash));

        var firstLease = await harness.AcquireLeaseAsync(caseId, 0, engineer, "reimport-lease-1");
        var first = await harness.RepairSpecifications.SaveImportedEstimateAsync(
            Import(0, firstLease.Token, "reimport-first"), CancellationToken.None);
        // The spec in use cannot be discarded, so a typed spec takes its place first.
        var typedLease = await harness.AcquireLeaseAsync(caseId, 1, engineer, "reimport-lease-typed");
        var typed = await new SaveEstimate(harness.RepairSpecifications,
            new EfAiJobStore(harness.Factory, harness.Clock)).ExecuteAsync(
            new(caseId, typedLease.Version, engineer, "reimport-typed", "Recorded a typed spec.",
                typedLease.Token, null, new("Typed", 40m, 0m, 20m),
                [new("repair", null, "Repair door", 2m, null, false, null, null, "judgement", null)],
                new(RepairSpecificationSourceRoute.Manual, null, null, null)),
            CancellationToken.None);
        Assert.True(typed.IsCurrent);
        await using (var context = await harness.Factory.CreateDbContextAsync())
        {
            Assert.True(await context.CaseRepairSpecificationSnapshots.AsNoTracking()
                .AnyAsync(item => item.SpecificationId == first.SpecificationId));
        }
        var discardLease = await harness.AcquireLeaseAsync(caseId, 2, engineer, "reimport-lease-discard");
        var discardRequest = new DiscardEstimateRequest(
            caseId, discardLease.Version, engineer, "reimport-discard", "Wrong document.",
            discardLease.Token, first.SpecificationId);
        await new DiscardEstimate(harness.RepairSpecifications).ExecuteAsync(discardRequest, CancellationToken.None);
        // The same operation again replays: the spec is already gone.
        await new DiscardEstimate(harness.RepairSpecifications).ExecuteAsync(discardRequest, CancellationToken.None);

        await using (var context = await harness.Factory.CreateDbContextAsync())
        {
            Assert.False(await context.CaseRepairSpecifications.AsNoTracking()
                .AnyAsync(item => item.Id == first.SpecificationId));
            Assert.False(await context.CaseEstimateLines.AsNoTracking()
                .AnyAsync(item => item.RepairSpecificationId == first.SpecificationId));
            Assert.False(await context.CaseRepairSpecificationSnapshots.AsNoTracking()
                .AnyAsync(item => item.SpecificationId == first.SpecificationId));
            var history = await context.ActionHistory.AsNoTracking()
                .SingleAsync(item => item.AggregateId == caseId.ToString("D")
                    && item.EventKind == "estimate_discarded");
            Assert.Equal("Wrong document.", history.Reason);
            Assert.Contains(first.SpecificationId.ToString("D"), history.AfterJson, StringComparison.Ordinal);
        }

        var againLease = await harness.AcquireLeaseAsync(caseId, 3, engineer, "reimport-lease-again");
        var again = await harness.RepairSpecifications.SaveImportedEstimateAsync(
            Import(3, againLease.Token, "reimport-again"), CancellationToken.None);

        Assert.NotEqual(first.SpecificationId, again.SpecificationId);
        Assert.Equal(RepairSpecificationState.Draft, again.State);
        Assert.True(again.IsCurrent);
        var listed = await harness.RepairSpecifications.ListEstimatesAsync(
            caseId, CaseWorkSelector.Current, CancellationToken.None);
        Assert.DoesNotContain(listed, item => item.SpecificationId == first.SpecificationId);
        Assert.Equal(again.SpecificationId, Assert.Single(listed, item => item.IsCurrent).SpecificationId);
    }

    /// <summary>
    /// Discard runs in the Web process, so <c>pegasus_web_runtime_role</c>
    /// can delete a non-Current repair spec together with its lines and its
    /// numbered versions and record <c>estimate_discarded</c> in Case history.
    /// </summary>
    [Fact]
    public async Task TheWebRuntimeRoleCanDiscardANonCurrentRepairSpec()
    {
        // A database of its own: it adds a database user.
        await using var harness = await Harness.CreateAsync();
        var caseId = (await harness.AcceptAsync("web-role-discard-case")).Identity.CaseId;
        var engineer = harness.EngineerActor;
        var xml = System.Text.Encoding.UTF8.GetBytes(GlassEstimateXmlParserTests.GlassExport.BuildXml());
        var parsed = new Pegasus.Infrastructure.Glass.GlassEstimateXmlParser().Parse(xml);
        var hash = Convert.ToHexStringLower(SHA256.HashData(xml));

        var firstLease = await harness.AcquireLeaseAsync(caseId, 0, engineer, "web-discard-lease-1");
        var first = await harness.RepairSpecifications.SaveImportedEstimateAsync(
            new(caseId, 0, engineer, "web-discard-import", ImportRawEstimate.ImportReason, firstLease.Token, null,
                new("Glass's 1", 40m, null, 20m), parsed.Lines,
                new(RepairSpecificationSourceRoute.Glasses, "estimate-import:web-discard", parsed.SourceVersion, hash)),
            CancellationToken.None);
        var typedLease = await harness.AcquireLeaseAsync(caseId, 1, engineer, "web-discard-lease-typed");
        var typed = await new SaveEstimate(harness.RepairSpecifications,
            new EfAiJobStore(harness.Factory, harness.Clock)).ExecuteAsync(
            new(caseId, typedLease.Version, engineer, "web-discard-typed", "Recorded a typed spec.",
                typedLease.Token, null, new("Typed", 40m, 0m, 20m),
                [new("repair", null, "Repair door", 2m, null, false, null, null, "judgement", null)],
                new(RepairSpecificationSourceRoute.Manual, null, null, null)),
            CancellationToken.None);
        Assert.True(typed.IsCurrent);
        var discardLease = await harness.AcquireLeaseAsync(caseId, 2, engineer, "web-discard-lease-discard");
        var discardRequest = new DiscardEstimateRequest(
            caseId, discardLease.Version, engineer, "web-discard-act", "Wrong document.",
            discardLease.Token, first.SpecificationId);

        await using var context = await harness.Factory.CreateDbContextAsync();
        await context.Database.ExecuteSqlRawAsync(
            "CREATE USER [estimate_discard_web] WITHOUT LOGIN; ALTER ROLE [pegasus_web_runtime_role] ADD MEMBER [estimate_discard_web];");
        await harness.Database.AsDatabaseUserAsync("estimate_discard_web", async connection =>
        {
            var discard = new DiscardEstimate(
                new EfRepairSpecificationStore(new ConnectedContextFactory(connection), harness.Clock));
            await discard.ExecuteAsync(discardRequest, CancellationToken.None);
            await discard.ExecuteAsync(discardRequest, CancellationToken.None);
        });

        Assert.False(await context.CaseRepairSpecifications.AsNoTracking()
            .AnyAsync(item => item.Id == first.SpecificationId));
        Assert.False(await context.CaseEstimateLines.AsNoTracking()
            .AnyAsync(item => item.RepairSpecificationId == first.SpecificationId));
        Assert.False(await context.CaseRepairSpecificationSnapshots.AsNoTracking()
            .AnyAsync(item => item.SpecificationId == first.SpecificationId));
        var history = await context.ActionHistory.AsNoTracking()
            .SingleAsync(item => item.AggregateId == caseId.ToString("D")
                && item.EventKind == "estimate_discarded");
        Assert.Equal("Wrong document.", history.Reason);
        Assert.Contains(first.SpecificationId.ToString("D"), history.AfterJson, StringComparison.Ordinal);
    }

    /// <summary>
    /// A Glass's estimate belongs to its repair spec (operator, 6 October
    /// 2026). The return that makes the spec records the stock vehicle on it;
    /// a later return for that vehicle replaces the same spec's lines and
    /// source, keeps its name, and puts it back in use.
    /// </summary>
    [Fact]
    public async Task AGlassReturnForItsSpecUpdatesItInPlaceAndPutsItBackInUse()
    {
        await using var harness = await Harness.CreateAsync(shared);
        var caseId = (await harness.AcceptAsync("glass-update-case")).Identity.CaseId;
        var engineer = harness.EngineerActor;
        var xml = System.Text.Encoding.UTF8.GetBytes(GlassEstimateXmlParserTests.GlassExport.BuildXml());
        var parsed = new Pegasus.Infrastructure.Glass.GlassEstimateXmlParser().Parse(xml);
        var hash = Convert.ToHexStringLower(SHA256.HashData(xml));
        var link = new GlassEstimateLink("33584499", "1954488", "10203040", Placeholder: false, "AB12CDE", 33000);
        var authority = new Pegasus.Infrastructure.Glass.EfGlassRepairEstimateCaseAuthority(harness.Factory, harness.Clock);
        // The Case has no Audit work, so its current work is the primary work, whose id is the Case id.
        var workId = caseId;

        var firstLease = await harness.AcquireLeaseAsync(caseId, 0, engineer, "glass-update-lease-1");
        var first = await harness.RepairSpecifications.SaveImportedEstimateAsync(
            new(caseId, 0, engineer, "glass-update-first", ImportRawEstimate.ImportReason, firstLease.Token, null,
                new("Glass's 1", 40m, null, 20m), parsed.Lines,
                new(RepairSpecificationSourceRoute.Glasses, "estimate-import:glass-first", parsed.SourceVersion, hash))
            {
                GlassEstimate = link,
            },
            CancellationToken.None);
        Assert.Equal(link, await authority.FindEstimateAsync(workId, first.SpecificationId, CancellationToken.None));
        Assert.Equal(
            first.SpecificationId,
            await authority.FindSpecificationAsync(caseId, link.VehicleId, CancellationToken.None));

        // A typed spec takes its place in use, and belongs to no estimate.
        var typedLease = await harness.AcquireLeaseAsync(caseId, 1, engineer, "glass-update-lease-typed");
        var typed = await new SaveEstimate(harness.RepairSpecifications,
            new EfAiJobStore(harness.Factory, harness.Clock)).ExecuteAsync(
            new(caseId, typedLease.Version, engineer, "glass-update-typed", "Recorded a typed spec.",
                typedLease.Token, null, new("Typed", 40m, 0m, 20m),
                [new("repair", null, "Repair door", 2m, null, false, null, null, "judgement", null)],
                new(RepairSpecificationSourceRoute.Manual, null, null, null)),
            CancellationToken.None);
        Assert.True(typed.IsCurrent);
        Assert.Null(await authority.FindEstimateAsync(workId, typed.SpecificationId, CancellationToken.None));

        var secondHash = new string('c', 64);
        var updateLease = await harness.AcquireLeaseAsync(caseId, 2, engineer, "glass-update-lease-2");
        var updated = await harness.RepairSpecifications.SaveImportedEstimateAsync(
            new(caseId, updateLease.Version, engineer, "glass-update-second", ImportRawEstimate.ImportReason,
                updateLease.Token, first.SpecificationId, first.Details, [parsed.Lines[0]],
                new(RepairSpecificationSourceRoute.Glasses, "estimate-import:glass-second", parsed.SourceVersion, secondHash))
            {
                GlassEstimate = link with { EstimateId = "1954489" },
            },
            CancellationToken.None);

        Assert.Equal(first.SpecificationId, updated.SpecificationId);
        Assert.Equal("Glass's 1", updated.Details.Name);
        Assert.True(updated.IsCurrent);
        Assert.Single(updated.Lines);
        Assert.Equal(secondHash, updated.Source.Sha256);
        var listed = await harness.RepairSpecifications.ListEstimatesAsync(
            caseId, CaseWorkSelector.Current, CancellationToken.None);
        Assert.Equal(2, listed.Count);
        Assert.Equal(first.SpecificationId, Assert.Single(listed, item => item.IsCurrent).SpecificationId);
        Assert.Equal(
            "1954489",
            (await authority.FindEstimateAsync(workId, first.SpecificationId, CancellationToken.None))!.EstimateId);
    }

    /// <summary>
    /// Stream A review (comments 5560764306/5560667174, one staleness root
    /// cause): recording a valuation calculation through the Case save changes
    /// a frozen report input — the applied valuation — so it stales the
    /// Case's current generation inside
    /// the save's own transaction, a replay returns before staling, and a
    /// superseded generation never moves.
    /// </summary>
    [Fact]
    public async Task AdoptingAValuationThroughTheCaseSaveStalesOnlyTheCurrentGeneration()
    {
        await using var harness = await Harness.CreateAsync(shared);
        var outcome = await harness.AcceptAsync("valuation-stale-accept");
        var caseId = outcome.Identity.CaseId;
        var engineer = harness.EngineerActor;
        var workspace = new EfCaseWorkspaceStore(harness.Factory, harness.Clock);

        // The guide card, recorded with the Case's own mileage an adopted
        // Engineer's Value carries (operator, 24 September 2026).
        var guideLease = await harness.AcquireLeaseAsync(caseId, 0, engineer, "valuation-stale-guide-lease");
        var guideSaved = await workspace.SaveAsync(
            new SaveCaseWorkspaceRequest(
                caseId,
                guideLease.Version,
                engineer,
                "valuation-stale-guide",
                null,
                guideLease.Token)
            {
                Vehicle = new(
                    // The extracted registration as the page shows it: an
                    // emptied box would record a clear.
                    "AB12 CDE",
                    null,
                    null,
                    new(42_000, CaseOdometerUnit.Miles, null),
                    new Dictionary<string, string?>(StringComparer.Ordinal)),
                Valuation = new(
                [
                    new(
                        ValuationSource.Glasses,
                        new DateOnly(2031, 5, 8),
                        new TimeOnly(9, 0),
                        42000,
                        12000m,
                        10000m,
                        new DateOnly(2031, 5, 1))
                ])
            },
            CancellationToken.None);
        var guideId = Assert.Single(await harness.Valuations.ListForCaseAsync(
            caseId,
            CaseWorkSelector.Current,
            CancellationToken.None)).ValuationId;

        var (currentId, supersededId) = await SeedGenerationsAsync(harness, caseId);

        var adoptLease = await harness.AcquireLeaseAsync(
            caseId, guideSaved.Version, engineer, "valuation-stale-adopt-lease");
        var adoptRequest = AdoptRequest(
            adoptLease,
            new ValuationCalculationSelection(guideId, false, null, [], 0m),
            "valuation-stale-adopt");
        var adopted = await workspace.SaveAsync(adoptRequest, CancellationToken.None);

        Assert.Equal("Stale", await harness.Database.ScalarAsync<string>(
            $"SELECT State FROM CaseReportGenerations WHERE Id = '{currentId:D}'"));
        Assert.Equal("Confirmed", await harness.Database.ScalarAsync<string>(
            $"SELECT State FROM CaseReportGenerations WHERE Id = '{supersededId:D}'"));
        Assert.Equal(1, await StaleRowCountAsync(harness, caseId));
        // The adoption writes the report's Retail and Trade from the basis
        // card (operator, 8 October 2026), so the printed assessment facts
        // change first and name the stale row.
        Assert.Equal(CaseReportStaleReasons.AssessmentFactsChanged, await LatestStaleReasonAsync(harness, caseId));

        // Replay of the same operation returns before any mutation, so the
        // stale row count does not move.
        var replayed = await workspace.SaveAsync(adoptRequest, CancellationToken.None);
        Assert.True(replayed.WasReplay);
        Assert.Equal(1, await StaleRowCountAsync(harness, caseId));

        // A fresh current generation goes stale on a different adoption the
        // same way.
        await harness.Database.ExecuteAsync(
            $"UPDATE CaseReportGenerations SET State = 'Confirmed' WHERE Id = '{currentId:D}'");
        harness.Advance(TimeSpan.FromMinutes(1));
        var readoptLease = await harness.AcquireLeaseAsync(
            caseId, adopted.Version, engineer, "valuation-stale-readopt-lease");
        await workspace.SaveAsync(
            AdoptRequest(
                readoptLease,
                new ValuationCalculationSelection(guideId, false, null, [], ConditionDeduction: 100m),
                "valuation-stale-readopt"),
            CancellationToken.None);

        Assert.Equal("Stale", await harness.Database.ScalarAsync<string>(
            $"SELECT State FROM CaseReportGenerations WHERE Id = '{currentId:D}'"));
        Assert.Equal("Confirmed", await harness.Database.ScalarAsync<string>(
            $"SELECT State FROM CaseReportGenerations WHERE Id = '{supersededId:D}'"));
        Assert.Equal(2, await StaleRowCountAsync(harness, caseId));
        Assert.Equal(CaseReportStaleReasons.ValuationChanged, await LatestStaleReasonAsync(harness, caseId));

        SaveCaseWorkspaceRequest AdoptRequest(
            CaseEditLease lease,
            ValuationCalculationSelection selection,
            string operationKey) => new(
            caseId,
            lease.Version,
            engineer,
            operationKey,
            null,
            lease.Token)
        {
            Valuation = new([], selection)
        };
    }

    private static async Task<(Guid CurrentId, Guid SupersededId)> SeedGenerationsAsync(
        Harness harness,
        Guid caseId)
    {
        await using var context = await harness.Factory.CreateDbContextAsync();
        var currentId = Guid.NewGuid();
        var supersededId = Guid.NewGuid();
        context.AddRange(
            new CaseReportGenerationEntity
            {
                Id = supersededId,
                CaseId = caseId,
                WorkId = caseId,
                CaseVersion = 0,
                SnapshotHash = new string('1', 64),
                SnapshotJson = ReportGenerationSnapshotFixture.Json(caseId, "seed-generation-superseded"),
                TemplateVersion = "assessment-report/v1",
                RendererVersion = "renderer/v1",
                State = nameof(CaseReportGenerationState.Confirmed),
                GeneratedAtUtc = new DateTimeOffset(2031, 5, 6, 9, 0, 0, TimeSpan.Zero),
                Version = 1
            },
            new CaseReportGenerationEntity
            {
                Id = currentId,
                CaseId = caseId,
                WorkId = caseId,
                CaseVersion = 0,
                SnapshotHash = new string('2', 64),
                SnapshotJson = ReportGenerationSnapshotFixture.Json(caseId, "seed-generation-current"),
                TemplateVersion = "assessment-report/v1",
                RendererVersion = "renderer/v1",
                State = nameof(CaseReportGenerationState.Confirmed),
                GeneratedAtUtc = new DateTimeOffset(2031, 5, 6, 10, 0, 0, TimeSpan.Zero),
                Version = 1
            });
        await context.SaveChangesAsync();
        await harness.Database.ExecuteAsync(
            $"UPDATE CaseReportGenerations SET SupersededById = '{Guid.NewGuid():D}' WHERE Id = '{supersededId:D}'");
        return (currentId, supersededId);
    }

    private static Task<int> StaleRowCountAsync(Harness harness, Guid caseId) =>
        harness.Database.ScalarAsync<int>(
            $"SELECT COUNT(*) FROM ActionHistory WHERE AggregateType = 'case' AND AggregateId = '{caseId:D}' AND EventKind = 'case_report_generation_stale'");

    private static Task<string> LatestStaleReasonAsync(Harness harness, Guid caseId) =>
        harness.Database.ScalarAsync<string>(
            $"SELECT TOP (1) Reason FROM ActionHistory WHERE AggregateType = 'case' AND AggregateId = '{caseId:D}' AND EventKind = 'case_report_generation_stale' ORDER BY OccurredAtUtc DESC, Id DESC");

    [Fact]
    public async Task ValuationPortsResolveFromProductionComposition()
    {
        var artifactRoot = Path.Combine(
            Path.GetTempPath(),
            $"pegasus-market-research-composition-{Guid.NewGuid():N}");
        await using var database = await LocalDbTestDatabase.CreateAsync(
            localArtifactRootFactory: _ => artifactRoot);
        await using var scope = database.CreateAsyncScope();

        Assert.IsType<EfValuationStore>(
            scope.ServiceProvider.GetRequiredService<IValuationStore>());
        Assert.IsType<ListCaseValuations>(
            scope.ServiceProvider.GetRequiredService<IListCaseValuations>());
        Assert.IsType<EfMarketResearchAiJobCompletionStore>(
            scope.ServiceProvider.GetRequiredService<IMarketResearchAiJobCompletionStore>());
        Assert.IsType<CompleteMarketResearchAiJob>(
            scope.ServiceProvider.GetRequiredService<ICompleteMarketResearchAiJob>());
        Assert.IsType<EfGuideValuationFetchLedger>(
            scope.ServiceProvider.GetRequiredService<IGuideValuationFetchLedger>());
    }

    /// <summary>
    /// A guide source is asked once per Case, month,
    /// registration and mileage. Two claims at once take one; a claim that
    /// answered no figures is released for the next press; an answered key
    /// stays taken; a claim whose host stopped mid-ask lapses at its expiry;
    /// another mileage is a key of its own.
    /// </summary>
    [Fact]
    public async Task AGuideValuationAskIsClaimedOncePerKey()
    {
        await using var harness = await Harness.CreateAsync();
        var outcome = await harness.AcceptAsync("guide-valuation-ask-accept-case");
        var caseId = outcome.Identity.CaseId;
        var ledger = new EfGuideValuationFetchLedger(harness.Factory);
        var now = harness.Clock.GetUtcNow();
        var expires = now.AddMinutes(10);
        var actor = harness.EngineerActor;
        var key = new GuideValuationFetchKey(
            caseId, ValuationSource.Cazana, new DateOnly(2031, 5, 1), "AB12CDE", 42_000, "miles");

        var claims = await Task.WhenAll(
            ledger.TryClaimAsync(key, actor, now, expires, CancellationToken.None),
            ledger.TryClaimAsync(key, actor, now, expires, CancellationToken.None));
        var claim = Assert.Single(claims, token => token is not null);
        Assert.Single(claims, token => token is null);

        await ledger.ReleaseAsync(key, claim!, CancellationToken.None);
        var second = await ledger.TryClaimAsync(key, actor, now, expires, CancellationToken.None);
        Assert.NotNull(second);
        await ledger.MarkAnsweredAsync(key, second, actor, 17717m, 15600m, key.GuideMonth, now, CancellationToken.None);
        await ledger.ReleaseAsync(key, second, CancellationToken.None);
        Assert.Null(await ledger.TryClaimAsync(key, actor, now.AddHours(1), now.AddHours(2), CancellationToken.None));

        var other = key with { Mileage = 43_000 };
        Assert.NotNull(await ledger.TryClaimAsync(other, actor, now, expires, CancellationToken.None));
        Assert.Null(await ledger.TryClaimAsync(other, actor, now.AddMinutes(5), expires, CancellationToken.None));
        Assert.NotNull(await ledger.TryClaimAsync(other, actor, expires, expires.AddMinutes(10), CancellationToken.None));

        Assert.Equal(1, await harness.Database.ScalarAsync<int>(
            $"SELECT COUNT(*) FROM GuideValuationFetches WHERE CaseId = '{caseId:D}' AND Mileage = 42000 AND State = N'Answered' AND AnsweredAtUtc IS NOT NULL"));
        Assert.Equal(1, await harness.Database.ScalarAsync<int>(
            $"SELECT COUNT(*) FROM GuideValuationFetches WHERE CaseId = '{caseId:D}' AND Mileage = 43000 AND State = N'Asking'"));
    }

    /// <summary>
    /// A mileage that goes from A to B and back to A is asked again at A once
    /// the Case's card holds B's answer, and every answer stays with the mileage
    /// and unit it was asked at and the figures it gave. A card is tied to the
    /// answer it is recorded with; the answer the card holds, and an answer
    /// asked after the card, are not asked again.
    /// </summary>
    [Fact]
    public async Task AGuideValuationAskAtAnEarlierMileageIsAskedAgainOnceTheCardMovedOn()
    {
        await using var harness = await Harness.CreateAsync();
        var outcome = await harness.AcceptAsync("guide-valuation-reask-accept-case");
        var caseId = outcome.Identity.CaseId;
        var ledger = new EfGuideValuationFetchLedger(harness.Factory);
        var store = new EfAutomaticRequestStore(harness.Factory);
        var now = harness.Clock.GetUtcNow();
        var actor = harness.EngineerActor;
        var month = new DateOnly(2031, 5, 1);
        var a = new GuideValuationFetchKey(caseId, ValuationSource.Glasses, month, "AB12CDE", 42_000, "miles");
        var b = a with { Mileage = 43_000 };
        var c = a with { Mileage = 44_000 };

        async Task<string?> AnswerAsync(GuideValuationFetchKey key, decimal retail, int minute)
        {
            var at = now.AddMinutes(minute);
            var claim = await ledger.TryClaimAsync(key, actor, at, at.AddMinutes(10), CancellationToken.None);
            if (claim is not null)
            {
                Assert.NotNull(
                    await ledger.MarkAnsweredAsync(key, claim, actor, retail, retail - 1000m, key.GuideMonth, at, CancellationToken.None));
            }

            return claim;
        }

        async Task<IReadOnlyList<GuideValuationAnswer>> AnswersAsync() =>
            await ledger.AnswersAsync(caseId, CancellationToken.None);

        // Nobody has saved A: asking it again is refused, as it always was.
        Assert.NotNull(await AnswerAsync(a, 17_000m, 0));
        Assert.Null(await AnswerAsync(a, 17_000m, 1));

        // The Case save records A's figures as the card, with the ask that gave
        // them: the card is A's answer.
        var card = new ValuationDetails(
            ValuationSource.Glasses,
            new DateOnly(2031, 5, 6),
            new TimeOnly(11, 30),
            null,
            17_000m,
            16_000m,
            month,
            Assert.Single(await AnswersAsync()).Id);
        Assert.True(await store.RecordAutomaticAsync(
            caseId,
            caseId,
            AutomaticRequestPolicy.Actor(AutomaticRequestKind.GlassesValuation),
            "guide-valuation-reask-card",
            card,
            now,
            null,
            CancellationToken.None));
        var first = Assert.Single(await AnswersAsync());
        var cardId = Assert.Single(first.CardIds);
        Assert.Null(await AnswerAsync(a, 17_000m, 2));

        // B is asked at another mileage, and not asked again while nobody saves it,
        // nor is A asked for while the card still holds A.
        Assert.NotNull(await AnswerAsync(b, 16_500m, 3));
        Assert.Null(await AnswerAsync(b, 16_500m, 4));
        Assert.Null(await AnswerAsync(a, 17_000m, 5));

        // The card is saved with B's figures, so it is B's answer and has moved on from A.
        var second = (await AnswersAsync()).Single(answer => answer.Mileage == 43_000);
        await harness.Database.ExecuteAsync(
            $"UPDATE CaseValuations SET RetailValue = 16500, TradeValue = 15500, PricedAtFetchId = '{second.Id:D}' WHERE Id = '{cardId:D}'");
        // A live claim holds back an ask of the same key, and an ask that
        // answered no figures leaves the answer it was taken over from.
        var reasked = await ledger.TryClaimAsync(a, actor, now.AddMinutes(6), now.AddMinutes(16), CancellationToken.None);
        Assert.NotNull(reasked);
        Assert.Null(await ledger.TryClaimAsync(a, actor, now.AddMinutes(7), now.AddMinutes(17), CancellationToken.None));
        await ledger.ReleaseAsync(a, reasked, CancellationToken.None);
        Assert.Contains(await AnswersAsync(), answer => answer.Mileage == 42_000 && answer.RetailValue == 17_000m);
        Assert.NotNull(await AnswerAsync(a, 17_100m, 8));
        Assert.Null(await AnswerAsync(a, 17_100m, 9));

        // Another ask giving the card's own figures does not tie the card: only a save does.
        Assert.NotNull(await AnswerAsync(c, 16_500m, 10));
        var answers = await AnswersAsync();
        long[] mileages = [43_000, 42_000, 44_000];
        Assert.Equal(mileages, answers.Select(answer => answer.Mileage));
        decimal[] retails = [16_500m, 17_100m, 16_500m];
        Assert.Equal(retails, answers.Select(answer => answer.RetailValue!.Value));
        Assert.All(answers, answer => Assert.Equal("miles", answer.MileageUnit));
        Assert.Equal([cardId], answers.Single(answer => answer.Mileage == 43_000).CardIds);
        Assert.Empty(answers.Single(answer => answer.Mileage == 44_000).CardIds);
    }

    /// <summary>
    /// The same whole miles is one paid ask however its unit was written: one
    /// answer, stored before keys were in miles with an empty unit, is not paid
    /// for again at "Miles", "miles " or its kilometres, and a new answer is
    /// stored in miles so the other spellings find it.
    /// </summary>
    [Fact]
    public async Task TheSameWholeMilesIsAskedOnceWhateverItsUnitText()
    {
        await using var harness = await Harness.CreateAsync();
        var outcome = await harness.AcceptAsync("guide-valuation-unit-text-accept-case");
        var caseId = outcome.Identity.CaseId;
        var ledger = new EfGuideValuationFetchLedger(harness.Factory);
        var now = harness.Clock.GetUtcNow();
        var actor = harness.EngineerActor;
        var month = new DateOnly(2031, 5, 1);
        GuideValuationFetchKey KeyOf(long mileage, string unit) =>
            new(caseId, ValuationSource.Glasses, month, "AB12CDE", mileage, unit);

        async Task<string?> ClaimAsync(GuideValuationFetchKey key, int minute)
        {
            var at = now.AddMinutes(minute);
            return await ledger.TryClaimAsync(key, actor, at, at.AddMinutes(10), CancellationToken.None);
        }

        // One answer written before keys were in miles: an empty unit.
        await harness.Database.ExecuteAsync(
            $"INSERT INTO GuideValuationFetches (Id, CaseId, Source, GuideMonth, Registration, Mileage, MileageUnit, State, ClaimToken, ClaimExpiresAtUtc, ActorSubjectId, AnsweredAtUtc, RetailValue, TradeValue) VALUES (NEWID(), '{caseId:D}', N'Glasses', '2031-05-01', N'AB12CDE', 50000, N'', N'Answered', REPLICATE('a', 32), '{now:O}', N'test', '{now:O}', 17000, 16000)");

        Assert.Null(await ClaimAsync(KeyOf(50_000, string.Empty), 20));
        Assert.Null(await ClaimAsync(KeyOf(50_000, "Miles"), 21));
        Assert.Null(await ClaimAsync(KeyOf(50_000, "miles "), 22));
        Assert.Null(await ClaimAsync(KeyOf(80_467, "km"), 23));
        Assert.Equal(1, await harness.Database.ScalarAsync<int>(
            $"SELECT COUNT(*) FROM GuideValuationFetches WHERE CaseId = '{caseId:D}'"));

        // Another mileage is another ask, stored in whole miles; the other
        // spellings of it then find that row.
        var other = await ClaimAsync(KeyOf(80_467, "km"), 24);
        Assert.Null(other);
        var claimed = await ClaimAsync(KeyOf(51_000, "Miles"), 25);
        Assert.NotNull(claimed);
        Assert.Null(await ClaimAsync(KeyOf(51_000, string.Empty), 26));
        Assert.Equal(1, await harness.Database.ScalarAsync<int>(
            $"SELECT COUNT(*) FROM GuideValuationFetches WHERE CaseId = '{caseId:D}' AND Mileage = 51000 AND MileageUnit = N'miles'"));
    }

    /// <summary>
    /// An answer fetched on the last day of a London month and saved on the first
    /// of the next keeps its card's link: the save compares nothing that drifts
    /// with the clock (the ask's month is as it was keyed at the fetch), so the
    /// card is tied to its own answer for Glass's, whose later month is the
    /// current month's ask, and for CAP, which is always the current month's.
    /// </summary>
    [Theory]
    [InlineData(AutomaticRequestKind.GlassesValuation, "2031-04-01")]
    [InlineData(AutomaticRequestKind.CapValuation, "2031-01-01")]
    public async Task ACardFetchedAtTheEndOfAMonthAndSavedInTheNextKeepsItsLink(
        AutomaticRequestKind kind, string cardMonth)
    {
        await using var harness = await Harness.CreateAsync();
        var outcome = await harness.AcceptAsync($"guide-valuation-month-end-accept-{kind}");
        var caseId = outcome.Identity.CaseId;
        var ledger = new EfGuideValuationFetchLedger(harness.Factory);
        var store = new EfAutomaticRequestStore(harness.Factory);
        var source = AutomaticRequestPolicy.Source(kind)!.Value;
        var fetchedAt = new DateTimeOffset(2031, 1, 31, 23, 30, 0, TimeSpan.Zero);
        var savedAt = fetchedAt.AddHours(1);
        // The ask is keyed in January, as it was made.
        var key = new GuideValuationFetchKey(caseId, source, new DateOnly(2031, 1, 1), "AB12CDE", 42_000, "miles");
        var claim = await ledger.TryClaimAsync(
            key, harness.EngineerActor, fetchedAt, fetchedAt.AddMinutes(10), CancellationToken.None);
        // The guide quoted a later month for Glass's; CAP quotes the month it was asked in.
        var quotedMonth = DateOnly.Parse(cardMonth, System.Globalization.CultureInfo.InvariantCulture);
        var answer = await ledger.MarkAnsweredAsync(
            key, claim!, harness.EngineerActor, 17_000m, 16_000m, quotedMonth, fetchedAt, CancellationToken.None);
        Assert.NotNull(answer);

        // The card the save writes names the answer it was priced from, in the
        // month the guide answered (a later month for Glass's; CAP's is today's).
        Assert.True(await store.RecordAutomaticAsync(
            caseId,
            caseId,
            AutomaticRequestPolicy.Actor(kind),
            $"guide-valuation-month-end-card-{kind}",
            new ValuationDetails(
                source,
                new DateOnly(2031, 2, 1),
                new TimeOnly(0, 30),
                null,
                17_000m,
                16_000m,
                DateOnly.Parse(cardMonth, System.Globalization.CultureInfo.InvariantCulture),
                answer),
            savedAt,
            null,
            CancellationToken.None));

        Assert.Equal(1, await harness.Database.ScalarAsync<int>(
            $"SELECT COUNT(*) FROM CaseValuations WHERE PricedAtFetchId = '{answer:D}'"));
    }

    /// <summary>
    /// An answer fetched for one month is never tied to another month's card,
    /// whatever its figures: a save that posts the answer id of April's ask with
    /// May's card of the same figures leaves May's card unlinked.
    /// </summary>
    [Fact]
    public async Task AnAnswerForOneMonthIsNotTiedToAnotherMonthsCard()
    {
        await using var harness = await Harness.CreateAsync();
        var outcome = await harness.AcceptAsync("guide-valuation-other-month-accept-case");
        var caseId = outcome.Identity.CaseId;
        var ledger = new EfGuideValuationFetchLedger(harness.Factory);
        var store = new EfAutomaticRequestStore(harness.Factory);
        var now = harness.Clock.GetUtcNow();
        var key = new GuideValuationFetchKey(
            caseId, ValuationSource.Glasses, new DateOnly(2031, 1, 1), "AB12CDE", 42_000, "miles");
        var claim = await ledger.TryClaimAsync(
            key, harness.EngineerActor, now, now.AddMinutes(10), CancellationToken.None);
        var april = await ledger.MarkAnsweredAsync(
            key, claim!, harness.EngineerActor, 17_000m, 16_000m, new DateOnly(2031, 4, 1), now, CancellationToken.None);

        Assert.True(await store.RecordAutomaticAsync(
            caseId,
            caseId,
            AutomaticRequestPolicy.Actor(AutomaticRequestKind.GlassesValuation),
            "guide-valuation-other-month-card",
            new ValuationDetails(
                ValuationSource.Glasses,
                new DateOnly(2031, 5, 6),
                new TimeOnly(11, 30),
                null,
                17_000m,
                16_000m,
                new DateOnly(2031, 5, 1),
                april),
            now,
            null,
            CancellationToken.None));

        Assert.Equal(0, await harness.Database.ScalarAsync<int>(
            $"SELECT COUNT(*) FROM CaseValuations WHERE PricedAtFetchId = '{april:D}'"));
    }

    /// <summary>
    /// An answer a card of either work still holds is never asked again: an
    /// Inspection's card at A stays when its copy on the Audit moves on to B, so
    /// pressing A does not pay for A again until no card holds it.
    /// </summary>
    [Fact]
    public async Task AnAnswerAnyWorksCardStillHoldsIsNotAskedAgain()
    {
        await using var harness = await Harness.CreateAsync();
        var outcome = await harness.AcceptAsync("guide-valuation-two-works-accept-case");
        var caseId = outcome.Identity.CaseId;
        var ledger = new EfGuideValuationFetchLedger(harness.Factory);
        var store = new EfAutomaticRequestStore(harness.Factory);
        var now = harness.Clock.GetUtcNow();
        var actor = harness.EngineerActor;
        var month = new DateOnly(2031, 5, 1);
        var a = new GuideValuationFetchKey(caseId, ValuationSource.Glasses, month, "AB12CDE", 42_000, "miles");
        var b = a with { Mileage = 43_000 };

        async Task<Guid?> AskAsync(GuideValuationFetchKey key, decimal retail, int minute)
        {
            var at = now.AddMinutes(minute);
            var claim = await ledger.TryClaimAsync(key, actor, at, at.AddMinutes(10), CancellationToken.None);
            return claim is null
                ? null
                : await ledger.MarkAnsweredAsync(key, claim, actor, retail, retail - 1000m, key.GuideMonth, at, CancellationToken.None);
        }

        var answerA = await AskAsync(a, 17_000m, 0);
        Assert.NotNull(answerA);
        Assert.True(await store.RecordAutomaticAsync(
            caseId,
            caseId,
            AutomaticRequestPolicy.Actor(AutomaticRequestKind.GlassesValuation),
            "guide-valuation-two-works-card",
            new ValuationDetails(
                ValuationSource.Glasses, new DateOnly(2031, 5, 6), new TimeOnly(11, 30), null, 17_000m, 16_000m, month, answerA),
            now,
            null,
            CancellationToken.None));

        // Create audit copies the card with its reference.
        var auditId = Guid.NewGuid();
        await using (var context = await harness.Factory.CreateDbContextAsync())
        {
            context.CaseWorks.Add(new CaseWorkEntity
            {
                Id = auditId,
                CaseId = caseId,
                Kind = CaseWorkKinds.Audit,
                CreatedAtUtc = now
            });
            context.CaseValuations.Add(new CaseValuationEntity
            {
                Id = Guid.NewGuid(),
                WorkId = auditId,
                Source = nameof(ValuationSource.Glasses),
                Date = new DateOnly(2031, 5, 6),
                Time = new TimeOnly(11, 30),
                GuideMonth = month,
                RetailValue = 17_000m,
                TradeValue = 16_000m,
                PricedAtFetchId = answerA,
                RecordedBy = "test",
                RecordedAtUtc = now
            });
            await context.SaveChangesAsync();
        }

        // The Audit is valued at B and saved; the Inspection's card still holds A.
        var answerB = await AskAsync(b, 16_500m, 1);
        Assert.NotNull(answerB);
        await harness.Database.ExecuteAsync(
            $"UPDATE CaseValuations SET RetailValue = 16500, TradeValue = 15500, PricedAtFetchId = '{answerB:D}' WHERE WorkId = '{auditId:D}'");
        Assert.Null(await AskAsync(a, 17_000m, 2));

        // Once the Inspection's card has moved on too, A is asked again.
        await harness.Database.ExecuteAsync(
            $"UPDATE CaseValuations SET RetailValue = 16500, TradeValue = 15500, PricedAtFetchId = '{answerB:D}' WHERE WorkId = '{caseId:D}'");
        Assert.NotNull(await AskAsync(a, 17_100m, 3));
    }

    /// <summary>
    /// An automatic request keeps the work it began on: the Audit becoming
    /// current after it began changes neither the work its card is recorded on
    /// nor the work its outcome is stored with.
    /// </summary>
    [Fact]
    public async Task AnAutomaticRequestKeepsTheWorkItBeganOnWhenAnAuditBecomesCurrent()
    {
        await using var harness = await Harness.CreateAsync();
        var accepted = await harness.AcceptAsync("automatic-valuation-work-pin-accept-case");
        var caseId = accepted.Identity.CaseId;
        var store = new EfAutomaticRequestStore(harness.Factory);
        var now = harness.Clock.GetUtcNow();
        var request = Assert.Single(await store.ListDueAutomaticAsync(now, 10, CancellationToken.None));

        var begunOn = await store.BeginAutomaticAsync(request, now, CancellationToken.None);
        Assert.Equal(caseId, begunOn?.WorkId);

        var auditId = Guid.NewGuid();
        await using (var context = await harness.Factory.CreateDbContextAsync())
        {
            context.CaseWorks.Add(new CaseWorkEntity
            {
                Id = auditId,
                CaseId = caseId,
                Kind = CaseWorkKinds.Audit,
                CreatedAtUtc = now
            });
            await context.SaveChangesAsync();
        }

        Assert.True(await store.RecordAutomaticAsync(
            caseId,
            begunOn!.WorkId,
            AutomaticRequestPolicy.Actor(AutomaticRequestKind.GlassesValuation),
            "automatic-valuation-work-pin-card",
            new ValuationDetails(
                ValuationSource.Glasses, new DateOnly(2031, 5, 6), new TimeOnly(11, 30), null, 17_000m, 16_000m, new DateOnly(2031, 5, 1)),
            now,
            begunOn,
            CancellationToken.None));
        await store.CompleteAutomaticAsync(
            request, AutomaticRequestPhase.Processing, begunOn,
            AutomaticRequestOutcome.Recorded, null, now, CancellationToken.None);

        await using var read = await harness.Factory.CreateDbContextAsync();
        Assert.Equal(caseId, Assert.Single(read.CaseValuations.AsNoTracking()).WorkId);
        Assert.Equal(
            caseId,
            (await read.ExternalWorkItems.AsNoTracking().SingleAsync(item => item.Id == request.WorkItemId)).WorkId);
    }

    [Fact]
    public async Task AStalePendingSettlementCannotCompleteAnotherPassOrMoveItsPinnedWork()
    {
        await using var harness = await Harness.CreateAsync();
        var accepted = await harness.AcceptAsync("automatic-valuation-phase-guard-accept-case");
        var caseId = accepted.Identity.CaseId;
        var store = new EfAutomaticRequestStore(harness.Factory);
        var now = harness.Clock.GetUtcNow();
        var request = Assert.Single(await store.ListDueAutomaticAsync(now, 10, CancellationToken.None));
        var begunWork = await store.BeginAutomaticAsync(request, now, CancellationToken.None);
        Assert.Equal(caseId, begunWork?.WorkId);

        var auditId = Guid.NewGuid();
        await using (var context = await harness.Factory.CreateDbContextAsync())
        {
            context.CaseWorks.Add(new CaseWorkEntity
            {
                Id = auditId,
                CaseId = caseId,
                Kind = CaseWorkKinds.Audit,
                CreatedAtUtc = now
            });
            await context.SaveChangesAsync();
        }

        Assert.False(await store.CompleteAutomaticAsync(
            request,
            AutomaticRequestPhase.Pending,
            null,
            AutomaticRequestOutcome.SwitchedOff,
            null,
            now,
            CancellationToken.None));
        Assert.False(await store.CompleteAutomaticAsync(
            request,
            AutomaticRequestPhase.Processing,
            begunWork! with { WorkId = auditId },
            AutomaticRequestOutcome.Recorded,
            null,
            now,
            CancellationToken.None));

        await using (var context = await harness.Factory.CreateDbContextAsync())
        {
            var inFlight = await context.ExternalWorkItems.AsNoTracking().SingleAsync(item => item.Id == request.WorkItemId);
            Assert.Equal("processing", inFlight.State);
            Assert.Null(inFlight.FailureCode);
            Assert.Equal(caseId, inFlight.WorkId);
        }

        Assert.True(await store.CompleteAutomaticAsync(
            request,
            AutomaticRequestPhase.Processing,
            begunWork,
            AutomaticRequestOutcome.Recorded,
            null,
            now,
            CancellationToken.None));
        await using var completed = await harness.Factory.CreateDbContextAsync();
        var item = await completed.ExternalWorkItems.AsNoTracking().SingleAsync(row => row.Id == request.WorkItemId);
        Assert.Equal("completed", item.State);
        Assert.Equal(caseId, item.WorkId);
        Assert.Null(item.FailureCode);
        Assert.False(await store.CompleteAutomaticAsync(
            request,
            AutomaticRequestPhase.Processing,
            begunWork,
            AutomaticRequestOutcome.Unavailable,
            null,
            now,
            CancellationToken.None));
        Assert.Null((await completed.ExternalWorkItems.AsNoTracking()
            .SingleAsync(row => row.Id == request.WorkItemId)).FailureCode);
    }

    [Fact]
    public async Task AFailedCompletionWriteCanRetryOnlyTheSameBegunPhase()
    {
        await using var harness = await Harness.CreateAsync();
        var accepted = await harness.AcceptAsync("automatic-valuation-completion-retry-accept-case");
        var caseId = accepted.Identity.CaseId;
        var store = new EfAutomaticRequestStore(harness.Factory);
        var now = harness.Clock.GetUtcNow();
        var request = Assert.Single(await store.ListDueAutomaticAsync(now, 10, CancellationToken.None));
        var begunWork = await store.BeginAutomaticAsync(request, now, CancellationToken.None);
        Assert.NotNull(begunWork);
        var triggerName = $"FailAutomaticCompletion{Guid.NewGuid():N}";
        await harness.Database.ExecuteAsync(
            $"CREATE TRIGGER [dbo].[{triggerName}] ON [dbo].[ExternalWorkItems] AFTER UPDATE AS "
            + "BEGIN IF EXISTS (SELECT 1 FROM inserted AS i INNER JOIN deleted AS d ON i.Id = d.Id "
            + $"WHERE i.Id = '{request.WorkItemId:D}' AND d.State = 'processing' AND i.State = 'completed') "
            + "THROW 51000, 'Deliberate automatic completion failure.', 1; END");

        try
        {
            await Assert.ThrowsAnyAsync<DbException>(() => store.CompleteAutomaticAsync(
                request,
                AutomaticRequestPhase.Processing,
                begunWork,
                AutomaticRequestOutcome.Recorded,
                null,
                now,
                CancellationToken.None));
        }
        finally
        {
            await harness.Database.ExecuteAsync($"DROP TRIGGER [dbo].[{triggerName}]");
        }

        await using (var context = await harness.Factory.CreateDbContextAsync())
        {
            var stillProcessing = await context.ExternalWorkItems.AsNoTracking().SingleAsync(item => item.Id == request.WorkItemId);
            Assert.Equal("processing", stillProcessing.State);
            Assert.Null(stillProcessing.FailureCode);
            Assert.Equal(caseId, stillProcessing.WorkId);
        }
        Assert.Empty(await store.ListDueAutomaticAsync(now, 10, CancellationToken.None));

        Assert.True(await store.CompleteAutomaticAsync(
            request,
            AutomaticRequestPhase.Processing,
            begunWork,
            AutomaticRequestOutcome.Recorded,
            null,
            now,
            CancellationToken.None));
    }

    /// <summary>
    /// A card is stored with the ask it carries only while its figures are the
    /// figures that ask gave: a card edited after its fetch, or posted with an
    /// ask that gave other figures, is stored untied and so unknown.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ACardIsTiedToTheAskItCarriesOnlyWhileItsFiguresAreThatAsks(bool figuresAgree)
    {
        await using var harness = await Harness.CreateAsync();
        var outcome = await harness.AcceptAsync("guide-valuation-tie-accept-case");
        var caseId = outcome.Identity.CaseId;
        var ledger = new EfGuideValuationFetchLedger(harness.Factory);
        var store = new EfAutomaticRequestStore(harness.Factory);
        var now = harness.Clock.GetUtcNow();
        var month = new DateOnly(2031, 5, 1);
        var key = new GuideValuationFetchKey(caseId, ValuationSource.Glasses, month, "AB12CDE", 42_000, "miles");
        var claim = await ledger.TryClaimAsync(key, harness.EngineerActor, now, now.AddMinutes(10), CancellationToken.None);
        var answerId = await ledger.MarkAnsweredAsync(key, claim!, harness.EngineerActor, 17_000m, 16_000m, key.GuideMonth, now, CancellationToken.None);

        Assert.True(await store.RecordAutomaticAsync(
            caseId,
            caseId,
            AutomaticRequestPolicy.Actor(AutomaticRequestKind.GlassesValuation),
            "guide-valuation-tie-card",
            new ValuationDetails(
                ValuationSource.Glasses,
                new DateOnly(2031, 5, 6),
                new TimeOnly(11, 30),
                null,
                figuresAgree ? 17_000m : 17_717m,
                16_000m,
                month,
                answerId),
            now,
            null,
            CancellationToken.None));

        var answer = Assert.Single(await ledger.AnswersAsync(caseId, CancellationToken.None));
        Assert.Equal(figuresAgree ? 1 : 0, answer.CardIds.Count);
    }

    /// <summary>
    /// With the dashboard reader on, the first automatic valuation ask also
    /// waits while a dashboard photograph of the origin receipt has not been read
    /// (its work item is neither completed nor failed); a photograph of a later
    /// receipt on the same Case does not hold it.
    /// </summary>
    [Fact]
    public async Task AValuationRequestWaitsForTheDashboardReadingOfTheOriginReceiptsPhotographs()
    {
        await using var harness = await Harness.CreateAsync();
        var accepted = await harness.AcceptAsync("automatic-valuation-dashboard-accept-case");
        var caseId = accepted.Identity.CaseId;
        var store = new EfAutomaticRequestStore(harness.Factory, new DashboardReaderGate(true));
        var readerOff = new EfAutomaticRequestStore(harness.Factory, new DashboardReaderGate(false));
        var now = harness.Clock.GetUtcNow();
        await harness.Database.ExecuteAsync(
            $"UPDATE ExternalWorkItems SET State = 'completed' WHERE Id = (SELECT CustodyWorkId FROM CaseIntakeLinks WHERE CaseId = '{caseId:D}')");

        async Task<bool> UnreadAsync(EfAutomaticRequestStore? asked = null) =>
            (await (asked ?? store).ReadAutomaticTargetAsync(
                caseId, AutomaticRequestKind.GlassesValuation, CancellationToken.None))!
                .DocumentsUnread;

        var laterReceiptId = Guid.NewGuid();
        var originPhoto = Guid.NewGuid();
        var laterPhoto = Guid.NewGuid();
        var originItem = Guid.NewGuid();
        var laterItem = Guid.NewGuid();
        await using (var context = await harness.Factory.CreateDbContextAsync())
        {
            context.Add(new IntakeReceiptEntity
            {
                Id = laterReceiptId,
                SourceFileName = "later.eml",
                MediaType = "message/rfc822",
                SourceLength = 1,
                SourceHash = new string('1', 64),
                SourceChannel = "manual_upload",
                ExternalReceiptToken = $"dashboard-later:{laterReceiptId:N}",
                ReceivedAtUtc = now,
                ProcessedAtUtc = now,
                SourceReaderKey = "dashboard-test",
                SourceReaderVersion = "1",
                Version = 0,
                Decision = "case_created",
                DecisionReason = "Dashboard wait test fixture.",
                EvidenceJson = "[]",
                FieldsJson = "[]",
                OcrCandidatesJson = "[]"
            });
            await context.SaveChangesAsync();
            foreach (var (assetId, receiptId, label, hashDigit) in new[]
            {
                (originPhoto, harness.ReceiptId, "origin", 'c'),
                (laterPhoto, laterReceiptId, "later", 'd')
            })
            {
                context.Add(new IntakeAssetEntity
                {
                    Id = assetId,
                    IntakeReceiptId = receiptId,
                    SourceLabel = $"{label}.jpg",
                    FileName = $"{label}.jpg",
                    MediaType = "image/jpeg",
                    Kind = "attachment",
                    Disposition = "attached",
                    ContentLength = 10,
                    ContentHash = new string(hashDigit, 64),
                    StorageKey = $"test/dashboard-{label}"
                });
            }

            await context.SaveChangesAsync();
            context.Add(new ExternalWorkItemEntity
            {
                Id = originItem,
                CaseId = caseId,
                Kind = Pegasus.Core.Custody.ExternalWorkKinds.DashboardPhoto,
                OperationKey = $"dashboard:{caseId:N}:{originPhoto:N}:0123456789abcdef",
                State = "pending",
                DueAtUtc = now
            });
            context.Add(new ExternalWorkItemEntity
            {
                Id = laterItem,
                CaseId = caseId,
                Kind = Pegasus.Core.Custody.ExternalWorkKinds.DashboardPhoto,
                OperationKey = $"dashboard:{caseId:N}:{laterPhoto:N}:0123456789abcdef",
                State = "pending",
                DueAtUtc = now
            });
            await context.SaveChangesAsync();
        }

        Assert.True(await UnreadAsync());
        // Switched off before the Worker took the item, the reader's item is not
        // waited for.
        Assert.False(await UnreadAsync(readerOff));
        Assert.False(await UnreadAsync(new EfAutomaticRequestStore(harness.Factory)));
        await harness.Database.ExecuteAsync($"UPDATE ExternalWorkItems SET State = 'processing' WHERE Id = '{originItem:D}'");
        Assert.True(await UnreadAsync());
        // Once the origin receipt's photograph is read, the later receipt's
        // unfinished one does not hold the first ask.
        await harness.Database.ExecuteAsync($"UPDATE ExternalWorkItems SET State = 'completed' WHERE Id = '{originItem:D}'");
        Assert.False(await UnreadAsync());
        // A photograph that failed is not waited for either.
        await harness.Database.ExecuteAsync($"UPDATE ExternalWorkItems SET State = 'pending' WHERE Id = '{originItem:D}'");
        Assert.True(await UnreadAsync());
        await harness.Database.ExecuteAsync($"UPDATE ExternalWorkItems SET State = 'failed' WHERE Id = '{originItem:D}'");
        Assert.False(await UnreadAsync());
    }

    /// <summary>
    /// A valuation request is held, a counted minute at a time, while a current
    /// version of a file of the receipt that created the Case, still filing or
    /// filed, has no reading outcome (D13); a picture, a file that failed to file,
    /// a file of another receipt, or one already read, does not hold it, and a
    /// wait for another reason is not counted.
    /// </summary>
    [Fact]
    public async Task AValuationRequestWaitsForTheFilesOfTheReceiptThatCreatedTheCase()
    {
        await using var harness = await Harness.CreateAsync();
        var accepted = await harness.AcceptAsync("automatic-valuation-reading-accept-case");
        var caseId = accepted.Identity.CaseId;
        var store = new EfAutomaticRequestStore(harness.Factory);
        var now = harness.Clock.GetUtcNow();
        var request = Assert.Single(await store.ListDueAutomaticAsync(now, 10, CancellationToken.None));

        async Task<AutomaticRequestTarget> TargetAsync() =>
            (await store.ReadAutomaticTargetAsync(caseId, AutomaticRequestKind.GlassesValuation, CancellationToken.None))!;

        // The receipt's files are filed when its custody work completes, so until
        // that work has finished the files that arrived with the Case are unread.
        Assert.True((await TargetAsync()).DocumentsUnread);
        await harness.Database.ExecuteAsync(
            $"UPDATE ExternalWorkItems SET State = 'processing' WHERE Id = (SELECT CustodyWorkId FROM CaseIntakeLinks WHERE CaseId = '{caseId:D}')");
        Assert.True((await TargetAsync()).DocumentsUnread);
        await harness.Database.ExecuteAsync(
            $"UPDATE ExternalWorkItems SET State = 'completed' WHERE Id = (SELECT CustodyWorkId FROM CaseIntakeLinks WHERE CaseId = '{caseId:D}')");
        Assert.False((await TargetAsync()).DocumentsUnread);

        var hash = new string('a', 64);
        var documentId = Guid.NewGuid();
        var versionId = Guid.NewGuid();
        await using (var context = await harness.Factory.CreateDbContextAsync())
        {
            context.Add(new IntakeAssetEntity
            {
                Id = Guid.NewGuid(),
                IntakeReceiptId = harness.ReceiptId,
                SourceLabel = "estimate.pdf",
                FileName = "estimate.pdf",
                MediaType = "application/pdf",
                Kind = "attachment",
                Disposition = "attached",
                ContentLength = 10,
                // Mail intake records a hash in capitals; custody in lower case.
                ContentHash = hash.ToUpperInvariant(),
                StorageKey = "test/estimate"
            });
            context.Add(new CaseDocumentEntity { Id = documentId, CaseId = caseId, Ordinal = 1, SourceOccurrenceIdentity = "test-estimate-document" });
            context.Add(new DocumentVersionEntity
            {
                Id = versionId,
                DocumentId = documentId,
                Version = 1,
                FileName = "estimate.pdf",
                MediaType = "application/pdf",
                ContentLength = 10,
                Sha256 = hash,
                BoxFileId = "box-file-1",
                BoxVersionId = "box-version-1",
                CustodyStatus = DocumentCustodyStatus.Confirmed,
                CreatedAtUtc = now,
                CreatedBy = "test",
                IsCurrent = true
            });
            context.Add(new DocumentOccurrenceEntity
            {
                Id = Guid.NewGuid(),
                CaseId = caseId,
                DocumentId = documentId,
                VersionId = versionId,
                Ordinal = 1,
                SourceOccurrenceIdentity = "test-estimate",
                RecordedAtUtc = now,
                OperationKey = "test-estimate-occurrence"
            });
            await context.SaveChangesAsync();
        }

        // A picture counts as read while the dashboard reader is off.
        var pictureId = Guid.NewGuid();
        var pictureVersionId = Guid.NewGuid();
        var pictureHash = new string('b', 64);
        await using (var context = await harness.Factory.CreateDbContextAsync())
        {
            context.Add(new IntakeAssetEntity
            {
                Id = Guid.NewGuid(),
                IntakeReceiptId = harness.ReceiptId,
                SourceLabel = "photo.jpg",
                FileName = "photo.jpg",
                MediaType = "image/jpeg",
                Kind = "attachment",
                Disposition = "attached",
                ContentLength = 10,
                ContentHash = pictureHash,
                StorageKey = "test/photo"
            });
            context.Add(new CaseDocumentEntity { Id = pictureId, CaseId = caseId, Ordinal = 2, SourceOccurrenceIdentity = "test-photo-document" });
            context.Add(new DocumentVersionEntity
            {
                Id = pictureVersionId,
                DocumentId = pictureId,
                Version = 1,
                FileName = "photo.jpg",
                MediaType = "image/jpeg",
                ContentLength = 10,
                Sha256 = pictureHash,
                BoxFileId = "box-file-2",
                BoxVersionId = "box-version-2",
                CustodyStatus = DocumentCustodyStatus.Pending,
                CreatedAtUtc = now,
                CreatedBy = "test",
                IsCurrent = true
            });
            context.Add(new DocumentOccurrenceEntity
            {
                Id = Guid.NewGuid(),
                CaseId = caseId,
                DocumentId = pictureId,
                VersionId = pictureVersionId,
                Ordinal = 2,
                SemanticRole = DocumentSemanticRole.Image,
                SourceOccurrenceIdentity = "test-photo",
                RecordedAtUtc = now,
                OperationKey = "test-photo-occurrence"
            });
            await context.SaveChangesAsync();
        }

        // The estimate holds the request while it is unread; the picture, with
        // no outcome of its own, does not hold it once the estimate is read.
        Assert.True((await TargetAsync()).DocumentsUnread);
        await using (var context = await harness.Factory.CreateDbContextAsync())
        {
            await context.Set<DocumentVersionEntity>()
                .Where(item => item.Id == versionId)
                .ExecuteUpdateAsync(
                    set => set.SetProperty(item => item.IsRecognisedEstimate, true), CancellationToken.None);
        }

        Assert.False((await TargetAsync()).DocumentsUnread);
        await using (var context = await harness.Factory.CreateDbContextAsync())
        {
            await context.Set<DocumentVersionEntity>()
                .Where(item => item.Id == versionId)
                .ExecuteUpdateAsync(
                    set => set.SetProperty(item => item.IsRecognisedEstimate, (bool?)null), CancellationToken.None);
        }

        // A file still being filed is not yet read; one that failed to file never will be.
        await using (var context = await harness.Factory.CreateDbContextAsync())
        {
            await context.Set<DocumentVersionEntity>()
                .Where(item => item.Id == versionId)
                .ExecuteUpdateAsync(
                    set => set.SetProperty(item => item.CustodyStatus, DocumentCustodyStatus.Failed),
                    CancellationToken.None);
        }

        Assert.False((await TargetAsync()).DocumentsUnread);
        await using (var context = await harness.Factory.CreateDbContextAsync())
        {
            await context.Set<DocumentVersionEntity>()
                .Where(item => item.Id == versionId)
                .ExecuteUpdateAsync(
                    set => set.SetProperty(item => item.CustodyStatus, DocumentCustodyStatus.Pending),
                    CancellationToken.None);
        }

        var unread = await TargetAsync();
        Assert.True(unread.DocumentsUnread);
        Assert.Equal(0, unread.ReadingWaits);
        Assert.True(AutomaticRequestPolicy.WaitsForReading(AutomaticRequestKind.GlassesValuation, unread));

        // Only a wait for the files is counted.
        Assert.True(await store.DeferAutomaticAsync(request, now.AddMinutes(1), true, CancellationToken.None));
        request = request with { DueAtUtc = now.AddMinutes(1), AttemptCount = 1 };
        Assert.True(await store.DeferAutomaticAsync(request, now.AddMinutes(2), true, CancellationToken.None));
        request = request with { DueAtUtc = now.AddMinutes(2), AttemptCount = 2 };
        Assert.True(await store.DeferAutomaticAsync(request, now.AddMinutes(3), false, CancellationToken.None));
        request = request with { DueAtUtc = now.AddMinutes(3) };
        Assert.Equal(2, (await TargetAsync()).ReadingWaits);

        Assert.True(await store.DeferAutomaticAsync(request, now.AddMinutes(4), true, CancellationToken.None));
        request = request with { DueAtUtc = now.AddMinutes(4), AttemptCount = 3 };
        await using (var context = await harness.Factory.CreateDbContextAsync())
        {
            await context.ExternalWorkItems
                .Where(item => item.Id == request.WorkItemId)
                .ExecuteUpdateAsync(
                    set => set.SetProperty(item => item.AttemptCount, AutomaticRequestPolicy.ReadingWaitLimit),
                    CancellationToken.None);
        }

        Assert.False(AutomaticRequestPolicy.WaitsForReading(AutomaticRequestKind.GlassesValuation, await TargetAsync()));

        // A read file, whatever the answer, no longer holds the request.
        await using (var context = await harness.Factory.CreateDbContextAsync())
        {
            await context.Set<DocumentVersionEntity>()
                .Where(item => item.Id == versionId)
                .ExecuteUpdateAsync(
                    set => set.SetProperty(item => item.IsRecognisedEstimate, false), CancellationToken.None);
        }

        Assert.False((await TargetAsync()).DocumentsUnread);
    }

    /// <summary>
    /// A request settled as not valued keeps the provider's typed reason and the
    /// work it was made for, on its own row; any other outcome keeps none.
    /// </summary>
    [Theory]
    [InlineData(AutomaticRequestOutcome.NotValued, GuideValuationNotValuedReason.NoVehicleData, "NoVehicleData")]
    [InlineData(AutomaticRequestOutcome.Unavailable, null, null)]
    [InlineData(AutomaticRequestOutcome.NotValued, null, null)]
    public async Task ASettledAutomaticRequestKeepsTheTypedReasonAndTheWork(
        AutomaticRequestOutcome outcome, GuideValuationNotValuedReason? reason, string? stored)
    {
        await using var harness = await Harness.CreateAsync();
        var accepted = await harness.AcceptAsync("automatic-valuation-reason-accept-case");
        var store = new EfAutomaticRequestStore(harness.Factory);
        var now = harness.Clock.GetUtcNow();
        var request = Assert.Single(await store.ListDueAutomaticAsync(now, 10, CancellationToken.None));
        var begunWork = await store.BeginAutomaticAsync(request, now, CancellationToken.None);
        Assert.NotNull(begunWork);

        Assert.True(await store.CompleteAutomaticAsync(
            request, AutomaticRequestPhase.Processing, begunWork,
            outcome, reason, now, CancellationToken.None));

        await using var context = await harness.Factory.CreateDbContextAsync();
        var work = await context.ExternalWorkItems.AsNoTracking().SingleAsync(item => item.Id == request.WorkItemId);
        Assert.Equal(outcome.ToString(), work.FailureCode);
        Assert.Equal(stored, work.FailureReason);
        Assert.Equal(accepted.Identity.CaseId, work.WorkId);
    }

    /// <summary>
    /// A request Glass's could not answer waits again for its one ask again:
    /// due two minutes later, marked so the target read says it was asked
    /// before, and with the ask given back from the count of waits for the
    /// files. The pass picks it up once due, and its second ask settles it.
    /// </summary>
    [Fact]
    public async Task ARequestAskedAgainWaitsUntilDueAndItsSecondAskSettlesIt()
    {
        await using var harness = await Harness.CreateAsync();
        var accepted = await harness.AcceptAsync("automatic-valuation-ask-again-case");
        var caseId = accepted.Identity.CaseId;
        var store = new EfAutomaticRequestStore(harness.Factory);
        var now = harness.Clock.GetUtcNow();
        var due = now + AutomaticRequestPolicy.AskAgainAfter;
        var request = Assert.Single(await store.ListDueAutomaticAsync(now, 10, CancellationToken.None));
        Assert.False((await store.ReadAutomaticTargetAsync(
            caseId, AutomaticRequestKind.GlassesValuation, CancellationToken.None))!.AskedBefore);
        var begunWork = await store.BeginAutomaticAsync(request, now, CancellationToken.None);
        Assert.NotNull(begunWork);
        Assert.False(await store.AskAgainAutomaticAsync(
            begunWork! with { WorkId = Guid.NewGuid() }, due, CancellationToken.None));
        await using (var context = await harness.Factory.CreateDbContextAsync())
        {
            var inFlight = await context.ExternalWorkItems.AsNoTracking().SingleAsync(item => item.Id == request.WorkItemId);
            Assert.Equal("processing", inFlight.State);
            Assert.Null(inFlight.FailureCode);
            Assert.Equal(1, inFlight.AttemptCount);
        }

        Assert.True(await store.AskAgainAutomaticAsync(begunWork!, due, CancellationToken.None));

        Assert.Empty(await store.ListDueAutomaticAsync(now, 10, CancellationToken.None));
        Assert.Null(await store.ReadSettledAutomaticAsync(
            caseId, AutomaticRequestKind.GlassesValuation, CaseWorkSelector.Current, CancellationToken.None));
        var waiting = (await store.ReadAutomaticTargetAsync(
            caseId, AutomaticRequestKind.GlassesValuation, CancellationToken.None))!;
        Assert.True(waiting.AskedBefore);
        Assert.Equal(0, waiting.ReadingWaits);
        await using (var context = await harness.Factory.CreateDbContextAsync())
        {
            var work = await context.ExternalWorkItems.AsNoTracking().SingleAsync(item => item.Id == request.WorkItemId);
            Assert.Equal("pending", work.State);
            Assert.Equal(due, work.DueAtUtc);
            Assert.Equal(0, work.AttemptCount);
            Assert.Equal(nameof(AutomaticRequestOutcome.Unavailable), work.FailureCode);
        }

        Assert.Equal(
            request.WorkItemId,
            Assert.Single(await store.ListDueAutomaticAsync(due, 10, CancellationToken.None)).WorkItemId);
        var retryRequest = Assert.Single(await store.ListDueAutomaticAsync(due, 10, CancellationToken.None));
        var retryWork = await store.BeginAutomaticAsync(retryRequest, due, CancellationToken.None);
        Assert.NotNull(retryWork);
        Assert.True(await store.CompleteAutomaticAsync(
            retryRequest, AutomaticRequestPhase.Processing, retryWork,
            AutomaticRequestOutcome.Unavailable, null, due, CancellationToken.None));

        Assert.Empty(await store.ListDueAutomaticAsync(due, 10, CancellationToken.None));
        Assert.Equal(
            new AutomaticRequestSettlement(AutomaticRequestOutcome.Unavailable, null),
            await store.ReadSettledAutomaticAsync(
                caseId, AutomaticRequestKind.GlassesValuation, CaseWorkSelector.Current, CancellationToken.None));
        await using (var context = await harness.Factory.CreateDbContextAsync())
        {
            var work = await context.ExternalWorkItems.AsNoTracking().SingleAsync(item => item.Id == request.WorkItemId);
            Assert.Equal("completed", work.State);
            Assert.Equal(1, work.AttemptCount);
        }
    }

    [Fact]
    public async Task AProcessingAutomaticValuationRecoversOnceAfterItsLeaseThenEnds()
    {
        await using var harness = await Harness.CreateAsync();
        var accepted = await harness.AcceptAsync("automatic-valuation-stale-recovery-case");
        var caseId = accepted.Identity.CaseId;
        var store = new EfAutomaticRequestStore(harness.Factory);
        var now = harness.Clock.GetUtcNow();
        var request = Assert.Single(await store.ListDueAutomaticAsync(now, 10, CancellationToken.None));

        var firstClaim = await store.BeginAutomaticAsync(request, now, CancellationToken.None);
        Assert.NotNull(firstClaim);
        Assert.False(string.IsNullOrWhiteSpace(firstClaim.LeaseToken));
        await using (var context = await harness.Factory.CreateDbContextAsync())
        {
            var inFlight = await context.ExternalWorkItems.AsNoTracking().SingleAsync(item => item.Id == request.WorkItemId);
            Assert.Equal("processing", inFlight.State);
            Assert.Equal(firstClaim.LeaseToken, inFlight.LeaseToken);
            Assert.Equal(now + AutomaticRequestPolicy.ProcessingLeaseDuration, inFlight.LeaseExpiresAtUtc);
        }

        // Before the 10-minute lease expires, recovery leaves the active row alone.
        var beforeExpiry = now + AutomaticRequestPolicy.ProcessingLeaseDuration - TimeSpan.FromMinutes(1);
        Assert.Equal(
            0,
            await store.RecoverStaleProcessingAsync(
                beforeExpiry,
                beforeExpiry - AutomaticRequestPolicy.ProcessingLeaseDuration,
                beforeExpiry + AutomaticRequestPolicy.AskAgainAfter,
                CancellationToken.None));

        // Once the lease expires, recovery moves the first ask back to Pending once and fences the stale claim.
        var afterExpiry = now + AutomaticRequestPolicy.ProcessingLeaseDuration;
        var retryDue = afterExpiry + AutomaticRequestPolicy.AskAgainAfter;
        Assert.Equal(
            1,
            await store.RecoverStaleProcessingAsync(
                afterExpiry,
                afterExpiry - AutomaticRequestPolicy.ProcessingLeaseDuration,
                retryDue,
                CancellationToken.None));
        Assert.Equal(
            0,
            await store.RecoverStaleProcessingAsync(
                afterExpiry,
                afterExpiry - AutomaticRequestPolicy.ProcessingLeaseDuration,
                retryDue,
                CancellationToken.None));
        Assert.False(await store.CompleteAutomaticAsync(
            request, AutomaticRequestPhase.Processing, firstClaim,
            AutomaticRequestOutcome.Recorded, null, afterExpiry, CancellationToken.None));
        Assert.False(await store.AskAgainAutomaticAsync(firstClaim, retryDue, CancellationToken.None));

        await using (var context = await harness.Factory.CreateDbContextAsync())
        {
            var recovered = await context.ExternalWorkItems.AsNoTracking().SingleAsync(item => item.Id == request.WorkItemId);
            Assert.Equal("pending", recovered.State);
            Assert.Equal(nameof(AutomaticRequestOutcome.Unavailable), recovered.FailureCode);
            Assert.Equal(caseId, recovered.WorkId);
            Assert.Equal(retryDue, recovered.DueAtUtc);
            Assert.Equal(0, recovered.AttemptCount);
            Assert.Null(recovered.LeaseToken);
            Assert.Null(recovered.LeaseExpiresAtUtc);
        }

        // Simulate a second crash during the retry: after its lease expires, recovery ends it as Unavailable (no 3rd ask).
        var retryRequest = Assert.Single(await store.ListDueAutomaticAsync(retryDue, 10, CancellationToken.None));
        var secondClaim = await store.BeginAutomaticAsync(retryRequest, retryDue, CancellationToken.None);
        Assert.NotNull(secondClaim);
        Assert.True(secondClaim.AskedBefore);

        var afterSecondExpiry = retryDue + AutomaticRequestPolicy.ProcessingLeaseDuration;
        Assert.Equal(
            1,
            await store.RecoverStaleProcessingAsync(
                afterSecondExpiry,
                afterSecondExpiry - AutomaticRequestPolicy.ProcessingLeaseDuration,
                afterSecondExpiry + AutomaticRequestPolicy.AskAgainAfter,
                CancellationToken.None));
        Assert.Equal(
            0,
            await store.RecoverStaleProcessingAsync(
                afterSecondExpiry,
                afterSecondExpiry - AutomaticRequestPolicy.ProcessingLeaseDuration,
                afterSecondExpiry + AutomaticRequestPolicy.AskAgainAfter,
                CancellationToken.None));

        Assert.Equal(
            new AutomaticRequestSettlement(AutomaticRequestOutcome.Unavailable, null),
            await store.ReadSettledAutomaticAsync(
                caseId, AutomaticRequestKind.GlassesValuation, CaseWorkSelector.Current, CancellationToken.None));
        Assert.Empty(await store.ListDueAutomaticAsync(afterSecondExpiry.AddHours(1), 10, CancellationToken.None));
        await using (var context = await harness.Factory.CreateDbContextAsync())
        {
            var settled = await context.ExternalWorkItems.AsNoTracking().SingleAsync(item => item.Id == request.WorkItemId);
            Assert.Equal("completed", settled.State);
            Assert.Equal(nameof(AutomaticRequestOutcome.Unavailable), settled.FailureCode);
            Assert.Null(settled.LeaseToken);
            Assert.Null(settled.LeaseExpiresAtUtc);
            Assert.Equal(afterSecondExpiry, settled.CompletedAtUtc);
        }
    }

    [Fact]
    public async Task TwoWebInstancesRacingRecoveryRecoverEachStaleRowExactlyOnce()
    {
        await using var harness = await Harness.CreateAsync();
        var accepted = await harness.AcceptAsync("automatic-valuation-race-recovery-case");
        var storeA = new EfAutomaticRequestStore(harness.Factory);
        var storeB = new EfAutomaticRequestStore(harness.Factory);
        var now = harness.Clock.GetUtcNow();
        var request = Assert.Single(await storeA.ListDueAutomaticAsync(now, 10, CancellationToken.None));
        Assert.NotNull(await storeA.BeginAutomaticAsync(request, now, CancellationToken.None));

        var afterExpiry = now + AutomaticRequestPolicy.ProcessingLeaseDuration;
        var retryDue = afterExpiry + AutomaticRequestPolicy.AskAgainAfter;
        var firstRaceA = storeA.RecoverStaleProcessingAsync(
            afterExpiry, afterExpiry - AutomaticRequestPolicy.ProcessingLeaseDuration, retryDue, CancellationToken.None);
        var firstRaceB = storeB.RecoverStaleProcessingAsync(
            afterExpiry, afterExpiry - AutomaticRequestPolicy.ProcessingLeaseDuration, retryDue, CancellationToken.None);
        var firstCounts = await Task.WhenAll(firstRaceA, firstRaceB);

        Assert.Equal(1, firstCounts[0] + firstCounts[1]);
        await using (var context = await harness.Factory.CreateDbContextAsync())
        {
            var row = await context.ExternalWorkItems.AsNoTracking().SingleAsync(item => item.Id == request.WorkItemId);
            Assert.Equal("pending", row.State);
            Assert.Equal(nameof(AutomaticRequestOutcome.Unavailable), row.FailureCode);
            Assert.Equal(0, row.AttemptCount);
            Assert.Null(row.LeaseToken);
            Assert.Null(row.LeaseExpiresAtUtc);
        }

        // Second race on the retry's expired lease: exactly one instance settles it Completed.
        var retryRequest = Assert.Single(await storeA.ListDueAutomaticAsync(retryDue, 10, CancellationToken.None));
        Assert.NotNull(await storeB.BeginAutomaticAsync(retryRequest, retryDue, CancellationToken.None));
        var afterSecondExpiry = retryDue + AutomaticRequestPolicy.ProcessingLeaseDuration;
        var secondRaceA = storeA.RecoverStaleProcessingAsync(
            afterSecondExpiry,
            afterSecondExpiry - AutomaticRequestPolicy.ProcessingLeaseDuration,
            afterSecondExpiry + AutomaticRequestPolicy.AskAgainAfter,
            CancellationToken.None);
        var secondRaceB = storeB.RecoverStaleProcessingAsync(
            afterSecondExpiry,
            afterSecondExpiry - AutomaticRequestPolicy.ProcessingLeaseDuration,
            afterSecondExpiry + AutomaticRequestPolicy.AskAgainAfter,
            CancellationToken.None);
        var secondCounts = await Task.WhenAll(secondRaceA, secondRaceB);

        Assert.Equal(1, secondCounts[0] + secondCounts[1]);
        await using (var context = await harness.Factory.CreateDbContextAsync())
        {
            var settled = await context.ExternalWorkItems.AsNoTracking().SingleAsync(item => item.Id == request.WorkItemId);
            Assert.Equal("completed", settled.State);
            Assert.Equal(nameof(AutomaticRequestOutcome.Unavailable), settled.FailureCode);
        }
    }

    [Fact]
    public async Task AStaleProcessingHistoryCheckSettlesAsUnavailableAndIsNeverAskedTwice()
    {
        await using var harness = await Harness.CreateAsync();
        using var cache = new MemoryCache(new MemoryCacheOptions());
        IAutomaticRequestControl control = new EfSendToAiControlStore(harness.Factory, harness.Clock, cache);
        var administrator = ActionActor.Staff(Guid.NewGuid(), [StaffRole.Administrator]);
        await control.SetEnabledAsync(
            AutomaticRequestKind.VehicleHistoryCheck, true, administrator, reason: null, "enable-history-check-recovery", CancellationToken.None);

        var accepted = await harness.AcceptAsync("automatic-history-stale-recovery-case");
        var store = new EfAutomaticRequestStore(harness.Factory);
        var now = harness.Clock.GetUtcNow();
        var due = await store.ListDueAutomaticAsync(now, 10, CancellationToken.None);
        var historyRequest = Assert.Single(due, item => item.Kind == AutomaticRequestKind.VehicleHistoryCheck);
        Assert.NotNull(await store.BeginAutomaticAsync(historyRequest, now, CancellationToken.None));

        var afterExpiry = now + AutomaticRequestPolicy.ProcessingLeaseDuration;
        Assert.Equal(
            1,
            await store.RecoverStaleProcessingAsync(
                afterExpiry,
                afterExpiry - AutomaticRequestPolicy.ProcessingLeaseDuration,
                afterExpiry + AutomaticRequestPolicy.AskAgainAfter,
                CancellationToken.None));

        var remainingDue = await store.ListDueAutomaticAsync(afterExpiry.AddHours(1), 10, CancellationToken.None);
        Assert.DoesNotContain(remainingDue, item => item.Kind == AutomaticRequestKind.VehicleHistoryCheck);
        await using var context = await harness.Factory.CreateDbContextAsync();
        var row = await context.ExternalWorkItems.AsNoTracking().SingleAsync(item => item.Id == historyRequest.WorkItemId);
        Assert.Equal("completed", row.State);
        Assert.Equal(nameof(AutomaticRequestOutcome.Unavailable), row.FailureCode);
        Assert.Null(row.LeaseToken);
        Assert.Null(row.LeaseExpiresAtUtc);
        Assert.Equal(afterExpiry, row.CompletedAtUtc);
    }

    [Fact]
    public async Task ALegacyProcessingRowWithoutALeaseSettlesUnavailableAndIsNeverAskedAgain()
    {
        await using var harness = await Harness.CreateAsync();
        var accepted = await harness.AcceptAsync("automatic-valuation-legacy-null-lease-case");
        var caseId = accepted.Identity.CaseId;
        var store = new EfAutomaticRequestStore(harness.Factory);
        var now = harness.Clock.GetUtcNow();
        var request = Assert.Single(await store.ListDueAutomaticAsync(now, 10, CancellationToken.None));

        // Simulate a pre-deploy Processing row with null LeaseToken / LeaseExpiresAtUtc.
        await using (var seed = await harness.Factory.CreateDbContextAsync())
        {
            await seed.ExternalWorkItems
                .Where(item => item.Id == request.WorkItemId)
                .ExecuteUpdateAsync(
                    setters => setters
                        .SetProperty(item => item.State, "processing")
                        .SetProperty(item => item.WorkId, caseId)
                        .SetProperty(item => item.DueAtUtc, now)
                        .SetProperty(item => item.AttemptCount, 1)
                        .SetProperty(item => item.FailureCode, (string?)null)
                        .SetProperty(item => item.LeaseToken, (string?)null)
                        .SetProperty(item => item.LeaseExpiresAtUtc, (DateTimeOffset?)null));
        }

        var afterStale = now + AutomaticRequestPolicy.ProcessingLeaseDuration;
        Assert.Equal(
            1,
            await store.RecoverStaleProcessingAsync(
                afterStale,
                afterStale - AutomaticRequestPolicy.ProcessingLeaseDuration,
                afterStale + AutomaticRequestPolicy.AskAgainAfter,
                CancellationToken.None));

        Assert.Empty(await store.ListDueAutomaticAsync(afterStale.AddHours(1), 10, CancellationToken.None));
        Assert.Equal(
            new AutomaticRequestSettlement(AutomaticRequestOutcome.Unavailable, null),
            await store.ReadSettledAutomaticAsync(
                caseId, AutomaticRequestKind.GlassesValuation, CaseWorkSelector.Current, CancellationToken.None));
        await using var verify = await harness.Factory.CreateDbContextAsync();
        var settled = await verify.ExternalWorkItems.AsNoTracking().SingleAsync(item => item.Id == request.WorkItemId);
        Assert.Equal("completed", settled.State);
        Assert.Equal(nameof(AutomaticRequestOutcome.Unavailable), settled.FailureCode);
        Assert.Equal(afterStale, settled.CompletedAtUtc);
    }

    [Fact]
    public async Task ALateOriginalPassCannotMarkAnsweredOrRecordCardAfterRecoveryTakeover()
    {
        await using var harness = await Harness.CreateAsync();
        var accepted = await harness.AcceptAsync("automatic-valuation-late-original-case");
        var caseId = accepted.Identity.CaseId;
        var store = new EfAutomaticRequestStore(harness.Factory);
        var ledger = new EfGuideValuationFetchLedger(harness.Factory);
        var actor = AutomaticRequestPolicy.Actor(AutomaticRequestKind.GlassesValuation);
        var now = harness.Clock.GetUtcNow();
        var month = new DateOnly(2031, 5, 1);
        var key = new GuideValuationFetchKey(caseId, ValuationSource.Glasses, month, "AB12CDE", 42_000, "miles");

        var firstRequest = Assert.Single(await store.ListDueAutomaticAsync(now, 10, CancellationToken.None));
        var firstClaim = await store.BeginAutomaticAsync(firstRequest, now, CancellationToken.None);
        Assert.NotNull(firstClaim);
        var firstFetchToken = await ledger.TryClaimAsync(
            key, actor, now, now + GuideValuationFetchPolicy.ClaimDuration, CancellationToken.None);
        Assert.NotNull(firstFetchToken);

        // Lease expires, recovery runs, and Attempt 2 takes over both ExternalWorkItems and GuideValuationFetches.
        var afterExpiry = now + AutomaticRequestPolicy.ProcessingLeaseDuration;
        var retryDue = afterExpiry + AutomaticRequestPolicy.AskAgainAfter;
        Assert.Equal(
            1,
            await store.RecoverStaleProcessingAsync(
                afterExpiry,
                afterExpiry - AutomaticRequestPolicy.ProcessingLeaseDuration,
                retryDue,
                CancellationToken.None));
        var secondRequest = Assert.Single(await store.ListDueAutomaticAsync(retryDue, 10, CancellationToken.None));
        var secondClaim = await store.BeginAutomaticAsync(secondRequest, retryDue, CancellationToken.None);
        Assert.NotNull(secondClaim);
        var secondFetchToken = await ledger.TryClaimAsync(
            key, actor, retryDue, retryDue + GuideValuationFetchPolicy.ClaimDuration, CancellationToken.None);
        Assert.NotNull(secondFetchToken);

        // Late Attempt 1 cannot mark the ledger answered, cannot record a card, and cannot transition the row.
        Assert.Null(await ledger.MarkAnsweredAsync(
            key, firstFetchToken!, actor, 16_000m, 14_000m, month, retryDue, CancellationToken.None));
        var staleCard = new ValuationDetails(
            ValuationSource.Glasses, new DateOnly(2031, 5, 6), new TimeOnly(11, 30), null, 16_000m, 14_000m, month);
        Assert.False(await store.RecordAutomaticAsync(
            caseId, firstClaim!.WorkId, actor, "late-original-card", staleCard, retryDue, firstClaim, CancellationToken.None));
        Assert.False(await store.CompleteAutomaticAsync(
            firstRequest, AutomaticRequestPhase.Processing, firstClaim,
            AutomaticRequestOutcome.Recorded, null, retryDue, CancellationToken.None));
        Assert.False(await store.AskAgainAutomaticAsync(firstClaim, retryDue.AddMinutes(2), CancellationToken.None));

        // Attempt 2 commits its answer, records the one card, and settles cleanly.
        var secondAnswerId = await ledger.MarkAnsweredAsync(
            key, secondFetchToken!, actor, 17_500m, 15_500m, month, retryDue, CancellationToken.None);
        Assert.NotNull(secondAnswerId);
        var freshCard = new ValuationDetails(
            ValuationSource.Glasses, new DateOnly(2031, 5, 6), new TimeOnly(11, 45), null, 17_500m, 15_500m, month, secondAnswerId);
        Assert.True(await store.RecordAutomaticAsync(
            caseId, secondClaim!.WorkId, actor, "retry-card", freshCard, retryDue, secondClaim, CancellationToken.None));
        Assert.True(await store.CompleteAutomaticAsync(
            secondRequest, AutomaticRequestPhase.Processing, secondClaim,
            AutomaticRequestOutcome.Recorded, null, retryDue, CancellationToken.None));

        await using var verify = await harness.Factory.CreateDbContextAsync();
        var recorded = Assert.Single(await verify.CaseValuations.AsNoTracking().Where(item => item.WorkId == caseId).ToListAsync());
        Assert.Equal(17_500m, recorded.RetailValue);
        Assert.Equal(secondAnswerId, recorded.PricedAtFetchId);
    }

    [Fact]
    public async Task FindLatestAnswerByActorReturnsTheAutomaticAsksStoredAnswerAndIgnoresStaffPresses()
    {
        await using var harness = await Harness.CreateAsync();
        var accepted = await harness.AcceptAsync("automatic-valuation-find-by-actor-case");
        var caseId = accepted.Identity.CaseId;
        var ledger = new EfGuideValuationFetchLedger(harness.Factory);
        var autoActor = AutomaticRequestPolicy.Actor(AutomaticRequestKind.GlassesValuation);
        var now = harness.Clock.GetUtcNow();
        var may = new DateOnly(2031, 5, 1);
        var june = new DateOnly(2031, 6, 1);

        var autoKey = new GuideValuationFetchKey(caseId, ValuationSource.Glasses, may, "AB12CDE", 42_000, "miles");
        var autoToken = await ledger.TryClaimAsync(autoKey, autoActor, now, now.AddMinutes(10), CancellationToken.None);
        var autoAnswerId = await ledger.MarkAnsweredAsync(autoKey, autoToken!, autoActor, 17_000m, 15_000m, may, now, CancellationToken.None);

        var staffKey = new GuideValuationFetchKey(caseId, ValuationSource.Glasses, june, "ZZ99YYY", 50_000, "miles");
        var staffToken = await ledger.TryClaimAsync(staffKey, harness.EngineerActor, now.AddMinutes(1), now.AddMinutes(11), CancellationToken.None);
        Assert.NotNull(await ledger.MarkAnsweredAsync(staffKey, staffToken!, harness.EngineerActor, 19_000m, 17_000m, june, now.AddMinutes(1), CancellationToken.None));

        var found = await ledger.FindLatestAnswerByActorAsync(caseId, ValuationSource.Glasses, autoActor, CancellationToken.None);
        Assert.NotNull(found);
        Assert.Equal(autoAnswerId, found!.Id);
        Assert.Equal(may, found.GuideMonth);
        Assert.Equal(17_000m, found.RetailValue);
        Assert.Equal(15_000m, found.TradeValue);
        Assert.Null(await ledger.FindLatestAnswerByActorAsync(
            caseId, ValuationSource.Brego, AutomaticRequestPolicy.Actor(AutomaticRequestKind.BregoValuation), CancellationToken.None));

        // Once a CaseValuations card records that fetch answer, FindLatestAnswerByActorAsync skips it.
        var store = new EfAutomaticRequestStore(harness.Factory);
        var card = new ValuationDetails(
            ValuationSource.Glasses, new DateOnly(2031, 5, 6), new TimeOnly(11, 30), null, 17_000m, 15_000m, may, autoAnswerId);
        Assert.True(await store.RecordAutomaticAsync(
            caseId, caseId, autoActor, "find-by-actor-recorded-card", card, now.AddMinutes(2), null, CancellationToken.None));
        Assert.Null(await ledger.FindLatestAnswerByActorAsync(caseId, ValuationSource.Glasses, autoActor, CancellationToken.None));
    }

    [Fact]
    public async Task TakeoverAndReleaseOfAnAnsweredRowDoesNotAttributeItsFiguresToTheAutomaticActor()
    {
        await using var harness = await Harness.CreateAsync();
        var accepted = await harness.AcceptAsync("automatic-valuation-takeover-release-case");
        var caseId = accepted.Identity.CaseId;
        var ledger = new EfGuideValuationFetchLedger(harness.Factory);
        var store = new EfAutomaticRequestStore(harness.Factory);
        var autoActor = AutomaticRequestPolicy.Actor(AutomaticRequestKind.GlassesValuation);
        var now = harness.Clock.GetUtcNow();
        var may = new DateOnly(2031, 5, 1);

        // Staff asks at mileage A, then asks at mileage B and saves card B so row A can be taken over.
        var keyA = new GuideValuationFetchKey(caseId, ValuationSource.Glasses, may, "AB12CDE", 42_000, "miles");
        var tokenA = await ledger.TryClaimAsync(keyA, harness.EngineerActor, now, now.AddMinutes(10), CancellationToken.None);
        Assert.NotNull(await ledger.MarkAnsweredAsync(keyA, tokenA!, harness.EngineerActor, 17_000m, 15_000m, may, now, CancellationToken.None));

        var keyB = keyA with { Mileage = 43_000 };
        var tokenB = await ledger.TryClaimAsync(keyB, harness.EngineerActor, now.AddMinutes(1), now.AddMinutes(11), CancellationToken.None);
        var answerB = await ledger.MarkAnsweredAsync(keyB, tokenB!, harness.EngineerActor, 16_500m, 14_500m, may, now.AddMinutes(1), CancellationToken.None);
        Assert.NotNull(answerB);
        var cardB = new ValuationDetails(
            ValuationSource.Glasses, new DateOnly(2031, 5, 6), new TimeOnly(11, 31), null, 16_500m, 14_500m, may, answerB);
        Assert.True(await store.RecordAutomaticAsync(
            caseId, caseId, harness.EngineerActor, "takeover-release-card-b", cardB, now.AddMinutes(1), null, CancellationToken.None));

        // Automatic actor takes over the old answered row A, then releases when the provider is down.
        var takeoverAt = now.AddMinutes(2);
        var takeoverToken = await ledger.TryClaimAsync(keyA, autoActor, takeoverAt, takeoverAt.AddMinutes(10), CancellationToken.None);
        Assert.NotNull(takeoverToken);
        await ledger.ReleaseAsync(keyA, takeoverToken!, CancellationToken.None);

        // Row A's old staff figures must never be attributed to the automatic actor.
        Assert.Null(await ledger.FindLatestAnswerByActorAsync(caseId, ValuationSource.Glasses, autoActor, CancellationToken.None));

        // Once the automatic actor takes over and commits new figures, MarkAnsweredAsync attributes the row to it.
        var answeredAt = now.AddMinutes(3);
        var secondTakeover = await ledger.TryClaimAsync(keyA, autoActor, answeredAt, answeredAt.AddMinutes(10), CancellationToken.None);
        Assert.NotNull(secondTakeover);
        var autoAnswerId = await ledger.MarkAnsweredAsync(keyA, secondTakeover!, autoActor, 17_250m, 15_250m, may, answeredAt, CancellationToken.None);
        Assert.NotNull(autoAnswerId);
        var attributed = await ledger.FindLatestAnswerByActorAsync(caseId, ValuationSource.Glasses, autoActor, CancellationToken.None);
        Assert.NotNull(attributed);
        Assert.Equal(autoAnswerId, attributed!.Id);
        Assert.Equal(17_250m, attributed.RetailValue);
    }

    [Fact]
    public async Task AStaleFirstPassCannotClaimOrRescheduleTheSingleGlassRetry()
    {
        await using var harness = await Harness.CreateAsync();
        var accepted = await harness.AcceptAsync("automatic-valuation-stale-retry-case");
        var caseId = accepted.Identity.CaseId;
        var store = new EfAutomaticRequestStore(harness.Factory);
        var now = harness.Clock.GetUtcNow();
        var firstPass = Assert.Single(await store.ListDueAutomaticAsync(now, 10, CancellationToken.None));
        var firstClaim = await store.BeginAutomaticAsync(firstPass, now, CancellationToken.None);
        Assert.NotNull(firstClaim);

        var due = now + AutomaticRequestPolicy.AskAgainAfter;
        Assert.True(await store.AskAgainAutomaticAsync(firstClaim!, due, CancellationToken.None));

        // A second reader retained the same first-pass snapshot while the
        // first worker was in the provider. Its claim and pending-only actions
        // must not act on the newly scheduled retry.
        Assert.Null(await store.BeginAutomaticAsync(firstPass, now, CancellationToken.None));
        Assert.Null(await store.BeginAutomaticAsync(
            firstPass with
            {
                DueAtUtc = due,
                FailureCode = nameof(AutomaticRequestOutcome.Unavailable)
            },
            now,
            CancellationToken.None));
        Assert.False(await store.DeferAutomaticAsync(firstPass, now.AddMinutes(1), false, CancellationToken.None));
        Assert.False(await store.CompleteAutomaticAsync(
            firstPass,
            AutomaticRequestPhase.Pending,
            null,
            AutomaticRequestOutcome.SwitchedOff,
            null,
            now,
            CancellationToken.None));
        Assert.False(await store.CompleteAutomaticAsync(
            firstPass,
            AutomaticRequestPhase.Processing,
            firstClaim,
            AutomaticRequestOutcome.Unavailable,
            null,
            now,
            CancellationToken.None));

        await using (var context = await harness.Factory.CreateDbContextAsync())
        {
            var waiting = await context.ExternalWorkItems.AsNoTracking().SingleAsync(item => item.Id == firstPass.WorkItemId);
            Assert.Equal("pending", waiting.State);
            Assert.Equal(due, waiting.DueAtUtc);
            Assert.Equal(nameof(AutomaticRequestOutcome.Unavailable), waiting.FailureCode);
            Assert.Equal(0, waiting.AttemptCount);
        }

        var retry = Assert.Single(await store.ListDueAutomaticAsync(due, 10, CancellationToken.None));
        Assert.Equal(nameof(AutomaticRequestOutcome.Unavailable), retry.FailureCode);
        var retryClaim = await store.BeginAutomaticAsync(retry, due, CancellationToken.None);
        Assert.NotNull(retryClaim);
        Assert.True(retryClaim!.AskedBefore);
        Assert.False(await store.CompleteAutomaticAsync(
            firstPass,
            AutomaticRequestPhase.Processing,
            firstClaim,
            AutomaticRequestOutcome.Unavailable,
            null,
            due,
            CancellationToken.None));
        Assert.False(await store.AskAgainAutomaticAsync(retryClaim!, due + AutomaticRequestPolicy.AskAgainAfter, CancellationToken.None));
        Assert.True(await store.CompleteAutomaticAsync(
            retry,
            AutomaticRequestPhase.Processing,
            retryClaim!,
            AutomaticRequestOutcome.Unavailable,
            null,
            due,
            CancellationToken.None));
        Assert.Empty(await store.ListDueAutomaticAsync(due + AutomaticRequestPolicy.AskAgainAfter, 10, CancellationToken.None));
        Assert.Equal(
            new AutomaticRequestSettlement(AutomaticRequestOutcome.Unavailable, null),
            await store.ReadSettledAutomaticAsync(
                caseId, AutomaticRequestKind.GlassesValuation, CaseWorkSelector.Current, CancellationToken.None));
    }

    [Fact]
    public async Task AnAutomaticRequestClaimCannotCompleteAnotherKindsRow()
    {
        await using var harness = await Harness.CreateAsync();
        var accepted = await harness.AcceptAsync("automatic-valuation-crossed-claim-case");
        var caseId = accepted.Identity.CaseId;
        var store = new EfAutomaticRequestStore(harness.Factory);
        var now = harness.Clock.GetUtcNow();
        var bregoId = Guid.NewGuid();
        await using (var context = await harness.Factory.CreateDbContextAsync())
        {
            context.ExternalWorkItems.Add(new ExternalWorkItemEntity
            {
                Id = bregoId,
                CaseId = caseId,
                Kind = EfAutomaticRequestStore.WorkKind(AutomaticRequestKind.BregoValuation),
                OperationKey = EfAutomaticRequestStore.OperationKey(AutomaticRequestKind.BregoValuation, caseId),
                State = "pending",
                DueAtUtc = now
            });
            await context.SaveChangesAsync();
        }

        var requests = await store.ListDueAutomaticAsync(now, 10, CancellationToken.None);
        var glassesRequest = Assert.Single(requests, item => item.Kind == AutomaticRequestKind.GlassesValuation);
        var bregoRequest = Assert.Single(requests, item => item.Kind == AutomaticRequestKind.BregoValuation);
        var glassesClaim = await store.BeginAutomaticAsync(glassesRequest, now, CancellationToken.None);
        var bregoClaim = await store.BeginAutomaticAsync(bregoRequest, now, CancellationToken.None);
        Assert.NotNull(glassesClaim);
        Assert.NotNull(bregoClaim);
        Assert.Equal(glassesClaim!.WorkId, bregoClaim!.WorkId);
        Assert.Equal(glassesClaim.DueAtUtc, bregoClaim.DueAtUtc);
        Assert.Equal(glassesClaim.AttemptCount, bregoClaim.AttemptCount);
        Assert.Equal(glassesClaim.FailureCode, bregoClaim.FailureCode);

        Assert.False(await store.CompleteAutomaticAsync(
            glassesRequest,
            AutomaticRequestPhase.Processing,
            bregoClaim,
            AutomaticRequestOutcome.Recorded,
            null,
            now,
            CancellationToken.None));
        Assert.True(await store.CompleteAutomaticAsync(
            glassesRequest,
            AutomaticRequestPhase.Processing,
            glassesClaim,
            AutomaticRequestOutcome.Recorded,
            null,
            now,
            CancellationToken.None));
        Assert.True(await store.CompleteAutomaticAsync(
            bregoRequest,
            AutomaticRequestPhase.Processing,
            bregoClaim,
            AutomaticRequestOutcome.Recorded,
            null,
            now,
            CancellationToken.None));
    }

    /// <summary>
    /// An ask again is for the work its first ask began on: an Audit made
    /// current between the first failure and the ask again, even one already
    /// holding a Glass's card, does not move it. Its target, its begin, its
    /// card and its settlement stay on the Inspection's work, and the settled
    /// read answers it on the Inspection view only.
    /// </summary>
    [Fact]
    public async Task AnAskAgainKeepsTheInspectionWhenAnAuditBecomesCurrent()
    {
        await using var harness = await Harness.CreateAsync();
        var accepted = await harness.AcceptAsync("automatic-valuation-ask-again-audit-case");
        var caseId = accepted.Identity.CaseId;
        var store = new EfAutomaticRequestStore(harness.Factory);
        var now = harness.Clock.GetUtcNow();
        var due = now + AutomaticRequestPolicy.AskAgainAfter;
        var actor = AutomaticRequestPolicy.Actor(AutomaticRequestKind.GlassesValuation);
        var card = new ValuationDetails(
            ValuationSource.Glasses, new DateOnly(2031, 5, 6), new TimeOnly(11, 30), null, 17_000m, 16_000m, new DateOnly(2031, 5, 1));
        var request = Assert.Single(await store.ListDueAutomaticAsync(now, 10, CancellationToken.None));
        var firstWork = await store.BeginAutomaticAsync(request, now, CancellationToken.None);
        Assert.Equal(caseId, firstWork?.WorkId);
        Assert.True(await store.AskAgainAutomaticAsync(firstWork!, due, CancellationToken.None));

        var auditId = Guid.NewGuid();
        await using (var context = await harness.Factory.CreateDbContextAsync())
        {
            context.CaseWorks.Add(new CaseWorkEntity
            {
                Id = auditId,
                CaseId = caseId,
                Kind = CaseWorkKinds.Audit,
                CreatedAtUtc = now
            });
            await context.SaveChangesAsync();
        }

        Assert.True(await store.RecordAutomaticAsync(
            caseId, auditId, actor, "automatic-valuation-ask-again-audit-card", card, now, null, CancellationToken.None));

        var target = (await store.ReadAutomaticTargetAsync(
            caseId, AutomaticRequestKind.GlassesValuation, CancellationToken.None))!;
        Assert.Equal(caseId, target.AskedBeforeOn);
        Assert.True(AutomaticRequestPolicy.IsNeeded(target));
        var retryRequest = Assert.Single(await store.ListDueAutomaticAsync(due, 10, CancellationToken.None));
        var retryWork = await store.BeginAutomaticAsync(retryRequest, due, CancellationToken.None);
        Assert.Equal(caseId, retryWork?.WorkId);
        Assert.True(await store.RecordAutomaticAsync(
            caseId, caseId, actor, "automatic-valuation-ask-again-inspection-card", card, due, retryWork, CancellationToken.None));
        await store.CompleteAutomaticAsync(
            retryRequest, AutomaticRequestPhase.Processing, retryWork,
            AutomaticRequestOutcome.Recorded, null, due, CancellationToken.None);

        await using (var read = await harness.Factory.CreateDbContextAsync())
        {
            Assert.Equal(
                caseId,
                (await read.ExternalWorkItems.AsNoTracking().SingleAsync(item => item.Id == request.WorkItemId)).WorkId);
            var cardWorks = await read.CaseValuations.AsNoTracking().Select(item => item.WorkId).ToListAsync();
            Assert.Equal(2, cardWorks.Count);
            Assert.Contains(caseId, cardWorks);
            Assert.Contains(auditId, cardWorks);
        }

        Assert.Equal(
            new AutomaticRequestSettlement(AutomaticRequestOutcome.Recorded, null),
            await store.ReadSettledAutomaticAsync(
                caseId, AutomaticRequestKind.GlassesValuation, CaseWorkSelector.Primary, CancellationToken.None));
        Assert.Null(await store.ReadSettledAutomaticAsync(
            caseId, AutomaticRequestKind.GlassesValuation, CaseWorkSelector.Current, CancellationToken.None));
    }

    /// <summary>
    /// The Case page reads how the automatic Glass's request settled: its
    /// outcome and typed reason, for the work it was made for only, and
    /// nothing while it still waits.
    /// </summary>
    [Fact]
    public async Task TheSettledAutomaticRequestIsReadForTheWorkItWasMadeFor()
    {
        await using var harness = await Harness.CreateAsync();
        var accepted = await harness.AcceptAsync("automatic-valuation-settled-read-case");
        var caseId = accepted.Identity.CaseId;
        var store = new EfAutomaticRequestStore(harness.Factory);
        var now = harness.Clock.GetUtcNow();
        var request = Assert.Single(await store.ListDueAutomaticAsync(now, 10, CancellationToken.None));
        Task<AutomaticRequestSettlement?> ReadAsync(CaseWorkSelector work) => store.ReadSettledAutomaticAsync(
            caseId, AutomaticRequestKind.GlassesValuation, work, CancellationToken.None);

        Assert.Null(await ReadAsync(CaseWorkSelector.Current));
        var begunWork = await store.BeginAutomaticAsync(request, now, CancellationToken.None);
        Assert.NotNull(begunWork);
        Assert.Null(await ReadAsync(CaseWorkSelector.Current));
        await store.CompleteAutomaticAsync(
            request,
            AutomaticRequestPhase.Processing,
            begunWork,
            AutomaticRequestOutcome.NotValued,
            GuideValuationNotValuedReason.NoVehicleData,
            now,
            CancellationToken.None);

        var settled = new AutomaticRequestSettlement(
            AutomaticRequestOutcome.NotValued, GuideValuationNotValuedReason.NoVehicleData);
        Assert.Equal(settled, await ReadAsync(CaseWorkSelector.Current));
        Assert.Equal(settled, await ReadAsync(CaseWorkSelector.Primary));
        Assert.Null(await store.ReadSettledAutomaticAsync(
            caseId, AutomaticRequestKind.BregoValuation, CaseWorkSelector.Current, CancellationToken.None));

        // Once an Audit is the current work, the request made for the
        // Inspection is not the Audit's.
        await using (var context = await harness.Factory.CreateDbContextAsync())
        {
            context.CaseWorks.Add(new CaseWorkEntity
            {
                Id = Guid.NewGuid(),
                CaseId = caseId,
                Kind = CaseWorkKinds.Audit,
                CreatedAtUtc = now
            });
            await context.SaveChangesAsync();
        }

        Assert.Null(await ReadAsync(CaseWorkSelector.Current));
        Assert.Equal(settled, await ReadAsync(CaseWorkSelector.Primary));
    }

    /// <summary>
    /// Case acceptance records the Case's one
    /// automatic Glass's valuation request beside its vehicle lookup while the
    /// Administrator's switch is on, which it is until turned off; the four
    /// switches added on 26 November 2026 are off until turned on, so a
    /// fresh database records Glass's request alone. The card is
    /// system work: it advances the version and leaves the editor's
    /// lease standing, and a work that holds a Glass's card takes no second
    /// one. The request is asked once and then settled; with the switch off,
    /// creation records no request.
    /// </summary>
    [Fact]
    public async Task CaseCreationRecordsOneAutomaticValuationRequestAndItsCardIsSystemWork()
    {
        // A database of its own: it turns the estate's switch off.
        await using var harness = await Harness.CreateAsync();
        var outcome = await harness.AcceptAsync("automatic-valuation-accept-case");
        var caseId = outcome.Identity.CaseId;
        var store = new EfAutomaticRequestStore(harness.Factory);
        var now = harness.Clock.GetUtcNow();

        var request = Assert.Single(await store.ListDueAutomaticAsync(now, 10, CancellationToken.None));
        Assert.Equal(caseId, request.CaseId);
        Assert.Equal(AutomaticRequestKind.GlassesValuation, request.Kind);
        await using (var context = await harness.Factory.CreateDbContextAsync())
        {
            var work = await context.ExternalWorkItems.AsNoTracking().SingleAsync(item => item.Id == request.WorkItemId);
            Assert.Equal(Pegasus.Core.Custody.ExternalWorkKinds.GuideValuation, work.Kind);
            Assert.Equal($"guide-valuation:auto:{caseId:N}", work.OperationKey);
            Assert.Equal("pending", work.State);
        }

        // An Engineer editing the Case holds the request back.
        var lease = await harness.AcquireLeaseAsync(caseId, 0, harness.EngineerActor, "automatic-valuation-lease");
        var target = await store.ReadAutomaticTargetAsync(
            caseId, AutomaticRequestKind.GlassesValuation, CancellationToken.None);
        Assert.True(AutomaticRequestPolicy.IsNeeded(target!));
        Assert.True(AutomaticRequestPolicy.Waits(
            AutomaticRequestKind.GlassesValuation, target!, hasVehicleFacts: true, now));
        // A newly accepted Case's state accepts an assessment save.
        Assert.True(target!.AcceptsAssessment);

        var card = new ValuationDetails(
            ValuationSource.Glasses,
            new DateOnly(2031, 5, 6),
            new TimeOnly(11, 30),
            null,
            17717m,
            15600m,
            new DateOnly(2031, 5, 1));
        var actor = AutomaticRequestPolicy.Actor(AutomaticRequestKind.GlassesValuation);
        var begunWork = await store.BeginAutomaticAsync(request, now, CancellationToken.None);
        Assert.NotNull(begunWork);
        Assert.Null(await store.BeginAutomaticAsync(request, now, CancellationToken.None));
        Assert.True(await store.RecordAutomaticAsync(
            caseId, caseId, actor, "automatic-valuation:first", card, now, begunWork, CancellationToken.None));
        Assert.False(await store.RecordAutomaticAsync(
            caseId, caseId, actor, "automatic-valuation:again", card, now, begunWork, CancellationToken.None));
        await store.CompleteAutomaticAsync(
            request, AutomaticRequestPhase.Processing, begunWork,
            AutomaticRequestOutcome.Recorded, null, now, CancellationToken.None);
        Assert.Empty(await store.ListDueAutomaticAsync(now, 10, CancellationToken.None));

        await using (var context = await harness.Factory.CreateDbContextAsync())
        {
            var recorded = await context.CaseValuations.AsNoTracking().SingleAsync(item => item.WorkId == caseId);
            Assert.Equal(nameof(ValuationSource.Glasses), recorded.Source);
            Assert.Equal(17717m, recorded.RetailValue);
            Assert.Equal(15600m, recorded.TradeValue);
            Assert.Null(recorded.Mileage);
            Assert.Equal(AutomaticRequestPolicy.GlassesActorId, recorded.RecordedBy);
            var workflow = await context.CaseWorkflows.AsNoTracking().SingleAsync(item => item.CaseId == caseId);
            Assert.Equal(lease.Version + 1, workflow.Version);
            Assert.Equal(harness.EngineerActor.SubjectId, workflow.EditLeaseHolder);
            Assert.False(string.IsNullOrWhiteSpace(workflow.EditLeaseTokenHash));
            var history = await context.CaseWorkflowEvents.AsNoTracking()
                .SingleAsync(item => item.CaseId == caseId && item.OperationKey == "automatic-valuation:first");
            Assert.Equal(lease.Version, history.BeforeVersion);
            Assert.Equal(workflow.Version, history.AfterVersion);
            Assert.Equal(ActorKind.Automation.ToString(), history.ActorKind);
            var work = await context.ExternalWorkItems.AsNoTracking().SingleAsync(item => item.Id == request.WorkItemId);
            Assert.Equal("completed", work.State);
            Assert.Equal(1, work.AttemptCount);
        }

        IAutomaticRequestControl control = new EfSendToAiControlStore(harness.Factory, harness.Clock, new MemoryCache(new MemoryCacheOptions()));
        Assert.True(await control.IsEnabledAsync(AutomaticRequestKind.GlassesValuation, CancellationToken.None));
        await control.SetEnabledAsync(
            AutomaticRequestKind.GlassesValuation,
            false,
            ActionActor.Staff(Guid.NewGuid(), [StaffRole.Administrator]),
            reason: null,
            "automatic-valuation-switch-off",
            CancellationToken.None);
        await using (var context = await harness.Factory.CreateDbContextAsync())
        {
            await EfAutomaticRequestStore.EnqueueForCaseAsync(
                context, Guid.NewGuid(), caseEntity: null, now, CancellationToken.None);
            Assert.Empty(context.ChangeTracker.Entries<ExternalWorkItemEntity>());
        }
    }

    /// <summary>
    /// Brego, Cazana, CAP and the Experian
    /// vehicle history check each have a switch, off until turned on. With all
    /// five on, creation records one request of each kind under its own
    /// operation key, reading every switch in one statement, and the Worker's
    /// dispatch takes none of them.
    /// </summary>
    [Fact]
    public async Task EverySwitchOnRecordsOneRequestOfEachKindAtCreation()
    {
        // A database of its own: it turns every automatic switch on.
        var counter = new SqlStatementCounter();
        await using var harness = await Harness.CreateAsync(counter);
        IAutomaticRequestControl control = new EfSendToAiControlStore(
            harness.Factory, harness.Clock, new MemoryCache(new MemoryCacheOptions()));
        var initial = await control.ReadAsync(CancellationToken.None);
        foreach (var kind in Enum.GetValues<AutomaticRequestKind>())
        {
            Assert.Equal(kind == AutomaticRequestKind.GlassesValuation, initial[kind]);
        }

        var administrator = ActionActor.Staff(Guid.NewGuid(), [StaffRole.Administrator]);
        var switchKeys = Enum.GetValues<AutomaticRequestKind>()
            .Select(kind => $"automatic-switch-on-{kind}")
            .ToList();
        foreach (var kind in Enum.GetValues<AutomaticRequestKind>())
        {
            await control.SetEnabledAsync(
                kind, true, administrator, reason: null, $"automatic-switch-on-{kind}", CancellationToken.None);
        }

        Assert.All(await control.ReadAsync(CancellationToken.None), item => Assert.True(item.Value));
        await using (var context = await harness.Factory.CreateDbContextAsync())
        {
            var history = await context.ActionHistory.AsNoTracking()
                .Where(item => switchKeys.Contains(item.CorrelationId))
                .Select(item => new { item.CorrelationId, item.EventKind, item.Outcome })
                .ToListAsync();
            Assert.Equal(5, history.Count);
            var glass = Assert.Single(history, item => item.CorrelationId == "automatic-switch-on-GlassesValuation");
            Assert.Equal("automatic_guide_valuation_enabled", glass.EventKind);
            Assert.Equal("Unchanged", glass.Outcome);
            var check = Assert.Single(history, item => item.CorrelationId == "automatic-switch-on-VehicleHistoryCheck");
            Assert.Equal("automatic_vehicle_history_check_enabled", check.EventKind);
            Assert.Equal("Succeeded", check.Outcome);
        }

        var outcome = await harness.AcceptAsync("automatic-requests-accept-case");
        var caseId = outcome.Identity.CaseId;
        var expected = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [Pegasus.Core.Custody.ExternalWorkKinds.GuideValuation] = $"guide-valuation:auto:{caseId:N}",
            [Pegasus.Core.Custody.ExternalWorkKinds.BregoGuideValuation] = $"guide-valuation:auto:brego:{caseId:N}",
            [Pegasus.Core.Custody.ExternalWorkKinds.CazanaGuideValuation] = $"guide-valuation:auto:cazana:{caseId:N}",
            [Pegasus.Core.Custody.ExternalWorkKinds.CapGuideValuation] = $"guide-valuation:auto:cap:{caseId:N}",
            [Pegasus.Core.Custody.ExternalWorkKinds.VehicleHistoryCheck] = $"vehicle-history-check:auto:{caseId:N}",
        };
        await using (var context = await harness.Factory.CreateDbContextAsync())
        {
            var items = await context.ExternalWorkItems.AsNoTracking()
                .Where(item => item.CaseId == caseId && EfAutomaticRequestStore.WorkKinds.Contains(item.Kind))
                .Select(item => new { item.Kind, item.OperationKey, item.State })
                .ToListAsync();
            Assert.Equal(
                expected.Keys.Order(StringComparer.Ordinal),
                items.Select(item => item.Kind).Order(StringComparer.Ordinal));
            Assert.All(items, item =>
            {
                Assert.Equal(expected[item.Kind], item.OperationKey);
                Assert.Equal("pending", item.State);
            });
        }

        var now = harness.Clock.GetUtcNow();
        var due = await new EfAutomaticRequestStore(harness.Factory)
            .ListDueAutomaticAsync(now, 10, CancellationToken.None);
        Assert.Equal(
            Enum.GetValues<AutomaticRequestKind>().Order(),
            due.Select(request => request.Kind).Order());
        Assert.All(due, request => Assert.Equal(caseId, request.CaseId));

        // Every switch is read in one statement, as one switch was before.
        await using (var context = await harness.Factory.CreateDbContextAsync())
        {
            counter.Reset();
            await EfAutomaticRequestStore.EnqueueForCaseAsync(
                context, Guid.NewGuid(), caseEntity: null, now, CancellationToken.None);
            Assert.True(
                counter.Count <= 1,
                $"Recording the automatic requests sent {counter.Count} statements; at most 1 is allowed.");
            Assert.Equal(5, context.ChangeTracker.Entries<ExternalWorkItemEntity>().Count());
        }

        // The Worker's dispatch takes no automatic request: with every other
        // item settled, it finds nothing, however late it looks.
        await using (var context = await harness.Factory.CreateDbContextAsync())
        {
            await context.ExternalWorkItems
                .Where(item => !EfAutomaticRequestStore.WorkKinds.Contains(item.Kind))
                .ExecuteUpdateAsync(setters => setters
                    .SetProperty(item => item.State, ExternalWorkStatePersistence.Completed)
                    .SetProperty(item => item.CompletedAtUtc, now));
        }

        Assert.Null(await new EfExternalWorkStore(harness.Factory, harness.Clock).ClaimDispatchAsync(
            now.AddDays(1), TimeSpan.FromMinutes(5), CancellationToken.None));
    }

    [Fact]
    public async Task MarketResearchCompletionAtomicallyRetainsEvidenceValuationAndCompletedJob()
    {
        // A database of its own: it counts the active AI jobs of every Case.
        await using var harness = await Harness.CreateAsync();
        var outcome = await harness.AcceptAsync("market-research-accept-case");
        var caseId = outcome.Identity.CaseId;
        await SetReportPreparationAsync(harness.Factory, caseId);
        var automation = harness.AutomationActor;
        var aiJobs = new EfAiJobStore(harness.Factory, harness.Clock);
        var created = await aiJobs.CreateAsync(
            new(
                AiJobKind.MarketResearch,
                AiJobSubjectKind.Case,
                caseId,
                outcome.Identity.Reference,
                "Research comparable vehicles.",
                null,
                null,
                harness.EngineerActor,
                "market-research-create",
                AiJobPolicy.DefaultExpiry),
            CancellationToken.None);
        var taken = await aiJobs.TransitionAsync(
            new(
                created.JobId,
                created.Version,
                AiJobState.Taken,
                automation,
                "market-research-take",
                LeaseExpiresAtUtc: harness.Clock.GetUtcNow() + AiJobPolicy.LeaseDuration),
            CancellationToken.None);
        // The Engineer who asked for the research is still editing the Case.
        // The result is filed without their edit lease and without moving the
        // Case, so it neither waits for them nor ends their session.
        var engineerLease = await harness.AcquireLeaseAsync(
            caseId,
            0,
            harness.EngineerActor,
            "market-research-engineer-lease");
        var content = new MarketResearchDocumentContentStore();
        var complete = new CompleteMarketResearchAiJob(
            new EfMarketResearchAiJobCompletionStore(harness.Factory, content, harness.Clock));
        var command = new CompleteMarketResearchAiJobCommand(
            taken.JobId,
            taken.Version,
            caseId,
            automation,
            "market-research-complete",
            "market-research.pdf",
            "application/pdf",
            new byte[] { 1, 2, 3 },
            new DateOnly(2031, 5, 6),
            new TimeOnly(10, 30),
            42000,
            12000m);

        var completed = await complete.ExecuteAsync(command, CancellationToken.None);
        var replay = await complete.ExecuteAsync(command, CancellationToken.None);

        Assert.Equal(AiJobState.Completed, completed.Job.State);
        Assert.NotNull(completed.Job.ClosedAtUtc);
        Assert.Null(completed.Job.DraftReadyAtUtc);
        Assert.Equal(AiJobResultKind.MarketResearch, completed.Job.ResultKind);
        Assert.Equal(ValuationSource.AiMarketResearch, completed.Valuation.Details.Source);
        Assert.Equal(completed.Document.Occurrence.Id, replay.Document.Occurrence.Id);
        Assert.Equal(completed.Document.Version.Id, replay.Document.Version.Id);
        Assert.Equal(completed.Valuation.ValuationId, replay.Valuation.ValuationId);
        Assert.Equal(AiJobState.Completed, replay.Job.State);
        Assert.True(replay.IsReplay);
        var completedAgain = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            complete.ExecuteAsync(
                command with { OperationKey = "market-research-complete-again" },
                CancellationToken.None));
        Assert.Equal("An AI job cannot move from Completed to Completed.", completedAgain.Message);
        Assert.Equal(1, content.StoreCount);
        var reused = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            complete.ExecuteAsync(command with { RetailValue = 12001m }, CancellationToken.None));
        Assert.Equal("The market research operation key was reused with different inputs.", reused.Message);
        Assert.DoesNotContain(
            await aiJobs.ListOpenAsync(CancellationToken.None),
            job => job.JobId == taken.JobId);
        Assert.Equal(0, (await aiJobs.GetCountsAsync(CancellationToken.None)).Active);

        await using var context = await harness.Factory.CreateDbContextAsync();
        Assert.Equal(1, await context.CaseValuations.CountAsync(item => item.WorkId == caseId));
        var findings = await context.Set<DocumentOccurrenceEntity>().AsNoTracking().SingleAsync(item => item.CaseId == caseId);
        // Market research findings are Valuation Evidence, a document type, not an image tag.
        Assert.Equal(DocumentSemanticRole.ValuationEvidence, findings.SemanticRole);
        Assert.False(await context.Set<DocumentOccurrenceTagEntity>().AnyAsync(item => item.OccurrenceId == findings.Id));
        var workflow = await context.CaseWorkflows.AsNoTracking().SingleAsync(item => item.CaseId == caseId);
        Assert.Equal(engineerLease.Version, workflow.Version);
        Assert.Equal(harness.EngineerActor.SubjectId, workflow.EditLeaseHolder);
        Assert.False(string.IsNullOrWhiteSpace(workflow.EditLeaseTokenHash));
        var attached = await context.CaseWorkflowEvents.AsNoTracking()
            .SingleAsync(item => item.CaseId == caseId && item.EventType == MarketResearchPolicy.AttachedEventType);
        Assert.Equal(workflow.Version, attached.BeforeVersion);
        Assert.Equal(workflow.Version, attached.AfterVersion);
        Assert.Equal(ActorKind.Automation.ToString(), attached.ActorKind);
        // The card holds only its retail value: no trade is recorded for it.
        var card = await context.CaseValuations.AsNoTracking().SingleAsync(item => item.WorkId == caseId);
        Assert.Equal(12000m, card.RetailValue);
        Assert.Null(card.TradeValue);
        await Assert.ThrowsAnyAsync<DbException>(async () =>
            await context.Database.ExecuteSqlInterpolatedAsync(
                $"UPDATE AiJobs SET MarketResearchCompletionHash = NULL WHERE JobId = {taken.JobId}"));
        Assert.Null(await ReadEngineersValueAsync(harness, caseId));
        var jobHistory = await context.ActionHistory.AsNoTracking()
            .Where(item => item.AggregateType == "ai_job"
                && item.AggregateId == taken.JobId.ToString("D"))
            .OrderBy(item => item.EventKind)
            .Select(item => item.EventKind)
            .ToArrayAsync();
        Assert.Equal(["ai_job_completed", "ai_job_created", "ai_job_taken"], jobHistory);
        Assert.Equal(ActorKind.Automation.ToString(), await context.ActionHistory
            .Where(item => item.AggregateType == "ai_job"
                && item.AggregateId == taken.JobId.ToString("D")
                && item.EventKind == "ai_job_completed")
            .Select(item => item.ActorKind)
            .SingleAsync());
    }

    /// <summary>
    /// A request still waiting at a registration change is taken afterwards,
    /// so it researches the new vehicle and stays the Case's pending one.
    /// </summary>
    [Fact]
    public async Task AResearchRequestWaitingAtARegistrationChangeStaysPending()
    {
        await using var harness = await Harness.CreateAsync(shared);
        var outcome = await harness.AcceptAsync("research-waiting-accept-case");
        var caseId = outcome.Identity.CaseId;
        await SetReportPreparationAsync(harness.Factory, caseId);
        var jobs = new EfAiJobStore(harness.Factory, harness.Clock);
        var waiting = await jobs.CreateAsync(
            new(
                AiJobKind.MarketResearch,
                AiJobSubjectKind.Case,
                caseId,
                outcome.Identity.Reference,
                "Research comparable vehicles.",
                null,
                null,
                harness.EngineerActor,
                "research-waiting-create",
                AiJobPolicy.DefaultExpiry),
            CancellationToken.None);
        harness.Advance(TimeSpan.FromMinutes(1));
        await using (var context = await harness.Factory.CreateDbContextAsync())
        {
            VehicleRegistrationChanges.Record(
                context, caseId, caseId, harness.EngineerActor,
                "research-waiting-change", "AB12CDE", "BB22BBB", harness.Clock.GetUtcNow());
            await context.SaveChangesAsync();
        }

        Assert.Equal(
            waiting.JobId,
            (await jobs.GetPendingMarketResearchAsync(caseId, CancellationToken.None))?.JobId);
    }

    /// <summary>
    /// A request taken before a registration change stops being the Case's
    /// pending one, so asking again is a request of its own; the old answer,
    /// landing after the new one, is filed beside it and never over it.
    /// </summary>
    [Fact]
    public async Task AResearchRequestForThePreviousVehicleGivesWayToANewOne()
    {
        await using var harness = await Harness.CreateAsync(shared);
        var outcome = await harness.AcceptAsync("research-change-accept-case");
        var caseId = outcome.Identity.CaseId;
        await SetReportPreparationAsync(harness.Factory, caseId);
        var jobs = new EfAiJobStore(harness.Factory, harness.Clock);
        var complete = new CompleteMarketResearchAiJob(new EfMarketResearchAiJobCompletionStore(
            harness.Factory, new MarketResearchDocumentContentStore(), harness.Clock));
        async Task<AiJobRecord> AskAndTakeAsync(string key)
        {
            var created = await jobs.CreateAsync(
                new(
                    AiJobKind.MarketResearch,
                    AiJobSubjectKind.Case,
                    caseId,
                    outcome.Identity.Reference,
                    "Research comparable vehicles.",
                    null,
                    null,
                    harness.EngineerActor,
                    $"{key}-create",
                    AiJobPolicy.DefaultExpiry),
                CancellationToken.None);
            return await jobs.TransitionAsync(
                new(
                    created.JobId,
                    created.Version,
                    AiJobState.Taken,
                    harness.AutomationActor,
                    $"{key}-take",
                    LeaseExpiresAtUtc: harness.Clock.GetUtcNow() + AiJobPolicy.LeaseDuration),
                CancellationToken.None);
        }
        Task<MarketResearchAiJobCompletion> AnswerAsync(AiJobRecord job, string key, byte content, decimal retail) =>
            complete.ExecuteAsync(
                new(
                    job.JobId,
                    job.Version,
                    caseId,
                    harness.AutomationActor,
                    $"{key}-complete",
                    $"{key}.pdf",
                    "application/pdf",
                    new[] { content },
                    new DateOnly(2031, 5, 6),
                    new TimeOnly(10, 30),
                    42000,
                    retail),
                CancellationToken.None);

        var previous = await AskAndTakeAsync("research-previous");
        harness.Advance(TimeSpan.FromMinutes(1));
        await using (var context = await harness.Factory.CreateDbContextAsync())
        {
            VehicleRegistrationChanges.Record(
                context, caseId, caseId, harness.EngineerActor,
                "research-change", "AB12CDE", "BB22BBB", harness.Clock.GetUtcNow());
            await context.SaveChangesAsync();
        }
        harness.Advance(TimeSpan.FromMinutes(1));

        Assert.Null(await jobs.GetPendingMarketResearchAsync(caseId, CancellationToken.None));
        var current = await AskAndTakeAsync("research-current");
        Assert.Equal(
            current.JobId,
            (await jobs.GetPendingMarketResearchAsync(caseId, CancellationToken.None))?.JobId);
        var answered = await AnswerAsync(current, "research-current", 1, 9000m);
        var late = await AnswerAsync(previous, "research-previous", 2, 12000m);

        Assert.NotEqual(answered.Valuation.ValuationId, late.Valuation.ValuationId);
        var listed = Assert.Single(await harness.Valuations.ListForCaseAsync(
            caseId, CaseWorkSelector.Current, CancellationToken.None));
        Assert.Equal(answered.Valuation.ValuationId, listed.ValuationId);
        Assert.Equal(9000m, listed.Details.RetailValue);
    }

    /// <summary>
    /// A submission as Pegasus Desktop sends it: the registration it names is
    /// judged once, as it arrives, whatever spacing or punctuation it has.
    /// </summary>
    [Fact]
    public async Task ADesktopSubmissionIsReadByTheVehicleItWasFiledFor()
    {
        await using var harness = await Harness.CreateAsync(shared);
        var outcome = await harness.AcceptAsync("research-submitted-accept-case");
        var caseId = outcome.Identity.CaseId;
        await SetReportPreparationAsync(harness.Factory, caseId);
        await using (var context = await harness.Factory.CreateDbContextAsync())
        {
            VehicleRegistrationChanges.Record(
                context, caseId, caseId, harness.EngineerActor,
                "research-submitted-change", "ZZ99ZZZ", "AB12CDE", harness.Clock.GetUtcNow());
            await context.SaveChangesAsync();
        }
        var store = new EfMarketResearchSubmissionStore(
            harness.Factory, new MarketResearchDocumentContentStore(), harness.Clock);
        async Task<Guid> SubmitAsync(string key, string registration, decimal proposed)
        {
            harness.Advance(TimeSpan.FromMinutes(1));
            var record = new MarketResearchRecord(
                MarketResearchSubmissionPolicy.SchemaVersion, null, null, registration, null, 42000,
                null, null, null, [],
                new MarketResearchRecordValue(1, null, null, null, null, null, proposed, "average", null),
                null);
            var command = new SubmitMarketResearchCommand(
                caseId, harness.EngineerActor, key, MarketResearchReview.Accepted,
                new DateOnly(2031, 5, 1), record, [], "staff:research");
            MarketResearchSubmissionPolicy.Validate(command);
            var recordJson = MarketResearchSubmissionPolicy.RecordJson(record);
            var submission = await store.SubmitAsync(
                new(command, MarketResearchSubmissionPolicy.InputHash(command, recordJson), recordJson, []),
                CancellationToken.None);
            return submission.ValuationId;
        }
        async Task<Guid> ListedAsync() => Assert.Single(await harness.Valuations.ListForCaseAsync(
            caseId, CaseWorkSelector.Current, CancellationToken.None)).ValuationId;

        var works = await SubmitAsync("research-works", "ab12.\tcde", 9000m);
        Assert.Equal(works, await ListedAsync());

        // Research for another vehicle leaves the work's request waiting.
        var jobs = new EfAiJobStore(harness.Factory, harness.Clock);
        var waiting = await jobs.CreateAsync(
            new(
                AiJobKind.MarketResearch,
                AiJobSubjectKind.Case,
                caseId,
                outcome.Identity.Reference,
                "Research comparable vehicles.",
                null,
                null,
                harness.EngineerActor,
                "research-submitted-waiting",
                AiJobPolicy.DefaultExpiry),
            CancellationToken.None);
        var another = await SubmitAsync("research-another", "BB22 BBB", 12000m);
        Assert.NotEqual(works, another);
        Assert.Equal(works, await ListedAsync());
        Assert.Equal(
            waiting.JobId,
            (await jobs.GetPendingMarketResearchAsync(caseId, CancellationToken.None))?.JobId);

        // Only blank space names no vehicle, to the writer and the reader alike.
        Assert.Equal(works, await SubmitAsync("research-unnamed", "\t", 9500m));
        Assert.Equal(works, await ListedAsync());
        Assert.Null(await jobs.GetPendingMarketResearchAsync(caseId, CancellationToken.None));
    }

    [Fact]
    public async Task MarketResearchCompletionTreatsALapsedLeaseAsQueuedAndWritesNothing()
    {
        await using var harness = await Harness.CreateAsync(shared);
        var outcome = await harness.AcceptAsync("market-research-lapsed-lease-accept");
        var caseId = outcome.Identity.CaseId;
        await SetReportPreparationAsync(harness.Factory, caseId);
        var automation = harness.AutomationActor;
        var aiJobs = new EfAiJobStore(harness.Factory, harness.Clock);
        var created = await aiJobs.CreateAsync(
            new(
                AiJobKind.MarketResearch,
                AiJobSubjectKind.Case,
                caseId,
                outcome.Identity.Reference,
                "Research comparable vehicles.",
                null,
                null,
                harness.EngineerActor,
                "market-research-lapsed-lease-create",
                AiJobPolicy.DefaultExpiry),
            CancellationToken.None);
        var taken = await aiJobs.TransitionAsync(
            new(
                created.JobId,
                created.Version,
                AiJobState.Taken,
                automation,
                "market-research-lapsed-lease-take",
                LeaseExpiresAtUtc: harness.Clock.GetUtcNow() + AiJobPolicy.LeaseDuration),
            CancellationToken.None);
        harness.Advance(AiJobPolicy.LeaseDuration + TimeSpan.FromSeconds(1));

        var content = new MarketResearchDocumentContentStore();
        var complete = new CompleteMarketResearchAiJob(
            new EfMarketResearchAiJobCompletionStore(harness.Factory, content, harness.Clock));
        var command = new CompleteMarketResearchAiJobCommand(
            taken.JobId,
            taken.Version,
            caseId,
            automation,
            "market-research-lapsed-lease-complete",
            "market-research.pdf",
            "application/pdf",
            new byte[] { 1, 2, 3 },
            new DateOnly(2031, 5, 6),
            new TimeOnly(10, 30),
            42000,
            12000m);

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            complete.ExecuteAsync(command, CancellationToken.None));
        Assert.Equal("An AI job cannot move from Queued to Completed.", exception.Message);

        await using var context = await harness.Factory.CreateDbContextAsync();
        var unchanged = await context.AiJobs.AsNoTracking()
            .SingleAsync(item => item.JobId == taken.JobId);
        Assert.Equal(AiJobState.Taken.ToString(), unchanged.State);
        Assert.Equal(taken.Version, unchanged.Version);
        Assert.Equal(taken.TakenBy, unchanged.TakenBy);
        Assert.Equal(taken.LeaseExpiresAtUtc, unchanged.LeaseExpiresAtUtc);
        Assert.Equal(0, content.StoreCount);
        Assert.Equal(0, await context.CaseValuations.CountAsync(item => item.WorkId == caseId));
        Assert.Equal(0, await context.Set<DocumentOccurrenceEntity>().CountAsync(item => item.CaseId == caseId));
    }

    [Fact]
    public async Task MarketResearchCompletionWithAStaleJobVersionWritesNothing()
    {
        await using var harness = await Harness.CreateAsync(shared);
        var outcome = await harness.AcceptAsync("market-research-stale-job-accept");
        var caseId = outcome.Identity.CaseId;
        await SetReportPreparationAsync(harness.Factory, caseId);
        var automation = harness.AutomationActor;
        var aiJobs = new EfAiJobStore(harness.Factory, harness.Clock);
        var created = await aiJobs.CreateAsync(
            new(
                AiJobKind.MarketResearch,
                AiJobSubjectKind.Case,
                caseId,
                outcome.Identity.Reference,
                "Research comparable vehicles.",
                null,
                null,
                harness.EngineerActor,
                "market-research-stale-job-create",
                AiJobPolicy.DefaultExpiry),
            CancellationToken.None);
        var taken = await aiJobs.TransitionAsync(
            new(
                created.JobId,
                created.Version,
                AiJobState.Taken,
                automation,
                "market-research-stale-job-take",
                LeaseExpiresAtUtc: harness.Clock.GetUtcNow() + AiJobPolicy.LeaseDuration),
            CancellationToken.None);
        var content = new MarketResearchDocumentContentStore();
        var complete = new CompleteMarketResearchAiJob(
            new EfMarketResearchAiJobCompletionStore(harness.Factory, content, harness.Clock));
        var command = new CompleteMarketResearchAiJobCommand(
            taken.JobId,
            taken.Version + 1,
            caseId,
            automation,
            "market-research-stale-job-complete",
            "market-research.pdf",
            "application/pdf",
            new byte[] { 1, 2, 3 },
            new DateOnly(2031, 5, 6),
            new TimeOnly(10, 30),
            42000,
            12000m);

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            complete.ExecuteAsync(command, CancellationToken.None));
        Assert.Equal("The AI job changed concurrently; reload and retry.", exception.Message);

        await using var context = await harness.Factory.CreateDbContextAsync();
        Assert.Equal(0, content.StoreCount);
        Assert.Equal(0, await context.CaseValuations.CountAsync(item => item.WorkId == caseId));
        Assert.Equal(0, await context.Set<DocumentOccurrenceEntity>().CountAsync(item => item.CaseId == caseId));
        var unchanged = await context.AiJobs.AsNoTracking()
            .SingleAsync(item => item.JobId == taken.JobId);
        Assert.Equal(AiJobState.Taken.ToString(), unchanged.State);
        Assert.Equal(taken.Version, unchanged.Version);
    }

    [Fact]
    public async Task MarketResearchCompletionCompensatesAFailedContentWriteByRemovingTheOrphan()
    {
        var interceptor = new ThrowingCommandInterceptor("[CaseValuations]");
        await using var harness = await Harness.CreateAsync(shared, interceptor);
        var outcome = await harness.AcceptAsync("market-research-content-compensation-accept");
        var caseId = outcome.Identity.CaseId;
        await SetReportPreparationAsync(harness.Factory, caseId);
        var automation = harness.AutomationActor;
        var aiJobs = new EfAiJobStore(harness.Factory, harness.Clock);
        var created = await aiJobs.CreateAsync(
            new(
                AiJobKind.MarketResearch,
                AiJobSubjectKind.Case,
                caseId,
                outcome.Identity.Reference,
                "Research comparable vehicles.",
                null,
                null,
                harness.EngineerActor,
                "market-research-content-compensation-create",
                AiJobPolicy.DefaultExpiry),
            CancellationToken.None);
        var taken = await aiJobs.TransitionAsync(
            new(
                created.JobId,
                created.Version,
                AiJobState.Taken,
                automation,
                "market-research-content-compensation-take",
                LeaseExpiresAtUtc: harness.Clock.GetUtcNow() + AiJobPolicy.LeaseDuration),
            CancellationToken.None);
        var content = new MarketResearchDocumentContentStore();
        var complete = new CompleteMarketResearchAiJob(
            new EfMarketResearchAiJobCompletionStore(harness.Factory, content, harness.Clock));
        var command = new CompleteMarketResearchAiJobCommand(
            taken.JobId,
            taken.Version,
            caseId,
            automation,
            "market-research-content-compensation-complete",
            "market-research.pdf",
            "application/pdf",
            new byte[] { 1, 2, 3 },
            new DateOnly(2031, 5, 6),
            new TimeOnly(10, 30),
            42000,
            12000m);

        // EF Core wraps a provider/interceptor failure raised while
        // SaveChangesAsync executes its command batch in a DbUpdateException;
        // the injected InvalidOperationException survives as its inner
        // exception, so asserting on both proves the failure that triggered
        // compensation was the one this test injected.
        var thrown = await Assert.ThrowsAsync<DbUpdateException>(() =>
            complete.ExecuteAsync(command, CancellationToken.None));
        var injected = Assert.IsType<InvalidOperationException>(thrown.InnerException);
        Assert.Equal(
            "Simulated database failure for the market research content-write compensation test.",
            injected.Message);

        Assert.True(interceptor.InterceptedCount >= 1);
        Assert.Equal(1, content.StoreCount);
        Assert.Equal(1, content.DeleteCount);

        await using var context = await harness.Factory.CreateDbContextAsync();
        Assert.Equal(0, await context.CaseValuations.CountAsync(item => item.WorkId == caseId));
        Assert.Equal(0, await context.Set<DocumentOccurrenceEntity>().CountAsync(item => item.CaseId == caseId));
        var unchanged = await context.AiJobs.AsNoTracking()
            .SingleAsync(item => item.JobId == taken.JobId);
        Assert.Equal(AiJobState.Taken.ToString(), unchanged.State);
        Assert.Equal(taken.Version, unchanged.Version);
    }

    private static async Task<AssessmentFieldValue?> ReadEngineersValueAsync(
        Harness harness,
        Guid caseId)
    {
        var assessment = Assert.IsType<CaseAssessmentProjection>(
            await new GetCaseAssessment(
                    new EfCaseAssessmentStore(
                        harness.Factory,
                        harness.Clock))
                .ExecuteAsync(caseId, CaseWorkSelector.Current, CancellationToken.None));
        return assessment.Field(AssessmentVocabulary.ValueEngineer);
    }

    private sealed class Harness : IAsyncDisposable
    {
        private readonly LocalDbTestDatabase database;
        private readonly bool ownsDatabase;
        private readonly CaseEditLeases leases;
        private readonly AcceptIntake acceptIntake;
        private readonly CaseDataCompletenessPersistenceTests.MutableTimeProvider timeProvider;

        private Harness(
            LocalDbTestDatabase database,
            bool ownsDatabase,
            PooledDbContextFactory<PegasusDbContext> factory,
            Guid receiptId,
            AcceptIntake acceptIntake,
            CaseEditLeases leases,
            SaveAssessment saveAssessment,
            EfRepairSpecificationStore repairSpecifications,
            EfValuationStore valuations,
            CaseDataCompletenessPersistenceTests.MutableTimeProvider timeProvider)
        {
            this.database = database;
            this.ownsDatabase = ownsDatabase;
            Factory = factory;
            ReceiptId = receiptId;
            this.acceptIntake = acceptIntake;
            this.leases = leases;
            SaveAssessment = saveAssessment;
            RepairSpecifications = repairSpecifications;
            Valuations = valuations;
            this.timeProvider = timeProvider;
        }

        public PooledDbContextFactory<PegasusDbContext> Factory { get; }
        public LocalDbTestDatabase Database => database;
        public Guid ReceiptId { get; }
        public SaveAssessment SaveAssessment { get; }
        public EfRepairSpecificationStore RepairSpecifications { get; }
        public EfValuationStore Valuations { get; }
        public ActionActor AutomationActor { get; } = ActionActor.Automation("pegasus-automation");
        public ActionActor EngineerActor { get; } =
            ActionActor.Staff(Guid.NewGuid(), [StaffRole.Engineer]);

        public ActionActor UserActor { get; } =
            ActionActor.Staff(Guid.NewGuid(), [StaffRole.User]);

        /// <summary>A Case of its own in the class's shared database.</summary>
        public static Task<Harness> CreateAsync(
            AssessmentDatabase shared,
            DbCommandInterceptor? interceptor = null) =>
            CreateAsync(shared.Database, ownsDatabase: false, interceptor);

        /// <summary>A Case of its own in a database of its own, dropped with the harness.</summary>
        public static async Task<Harness> CreateAsync(DbCommandInterceptor? interceptor = null) =>
            await CreateAsync(await LocalDbTestDatabase.CreateAsync(), ownsDatabase: true, interceptor);

        private static async Task<Harness> CreateAsync(
            LocalDbTestDatabase database,
            bool ownsDatabase,
            DbCommandInterceptor? interceptor)
        {
            try
            {
                var optionsBuilder = new DbContextOptionsBuilder<PegasusDbContext>()
                    .UseSqlServer(database.ConnectionString);
                if (interceptor is not null)
                {
                    optionsBuilder.AddInterceptors(interceptor);
                }
                var options = optionsBuilder.Options;
                var factory = new PooledDbContextFactory<PegasusDbContext>(options);
                var timeProvider = new CaseDataCompletenessPersistenceTests.MutableTimeProvider(
                    StartUtc);
                var receiptId = Guid.NewGuid();
                await SeedAsync(factory, receiptId);
                var acceptanceStore = new EfCaseAcceptanceStore(factory, timeProvider, []);
                var workflowStore = new EfCaseWorkflowStore(factory, timeProvider);
                var repairSpecifications = new EfRepairSpecificationStore(factory, timeProvider);
                var valuations = new EfValuationStore(factory);
                return new(
                    database,
                    ownsDatabase,
                    factory,
                    receiptId,
                    new AcceptIntake(
                        acceptanceStore,
                        new FixedConfiguration(),
                        new EfPrincipalInspectionModeStore(factory),
                        new DiscardingCommittedWorkPublisher(),
                        new TriageCasePairing(new EfTriageStore(factory,
                            [new PrincipalCaseMatchPolicy(new QdosInstructionExtractionPolicy())], timeProvider))),
                    new CaseEditLeases(workflowStore, new InProcessCaseEditSignal()),
                    new SaveAssessment(
                        new EfCaseAssessmentStore(factory, timeProvider)),
                    repairSpecifications,
                    valuations,
                    timeProvider);
            }
            catch
            {
                if (ownsDatabase)
                {
                    await database.DisposeAsync();
                }

                throw;
            }
        }

        public void Advance(TimeSpan interval) => timeProvider.Advance(interval);

        public TimeProvider Clock => timeProvider;

        public Task<CaseAcceptanceOutcome> AcceptAsync(string operationKey) =>
            acceptIntake.ExecuteAsync(
                new(
                    ReceiptId,
                    0,
                    ActionActor.Staff(Guid.NewGuid(), [StaffRole.User]),
                    operationKey,
                    CaseType.Inspection,
                    "QDOS",
                    new(true, true),
                    AcceptedInspectionDeadline: new DateOnly(2031, 5, 20)),
                CancellationToken.None);

        public Task<CaseEditLease> AcquireLeaseAsync(
            Guid caseId,
            long version,
            ActionActor actor,
            string operationKey) => leases.ClaimAsync(
            new(caseId, version, actor, operationKey),
            CancellationToken.None);

        /// <summary>Ends a lease that stands after its write, as the Automation actor's does.</summary>
        public Task ReleaseLeaseAsync(
            Guid caseId,
            ActionActor actor,
            string operationKey,
            string leaseToken) => new EfCaseWorkflowStore(Factory, timeProvider).ReleaseAsync(
            new(caseId, actor, operationKey, leaseToken),
            CancellationToken.None);

        public async ValueTask DisposeAsync()
        {
            if (ownsDatabase)
            {
                await database.DisposeAsync();
            }
        }

        private static async Task SeedAsync(
            IDbContextFactory<PegasusDbContext> factory,
            Guid receiptId)
        {
            await using var context = await factory.CreateDbContextAsync();
            var principal = await SeededPrincipals.QdosAsync(context);
            var organizationId = principal.OrganizationId;
            var lineageId = principal.SequenceLineageId;
            var principalId = principal.Id;
            var sourceHash = new string('d', 64);
            // One receipt token to a Case, so Cases made in one database never share it.
            var receiptToken = $"assessment-item-{receiptId:N}";
            var fieldsJson =
                """{"version":1,"data":[{"name":"Claimant name","suggestedValue":"Mrs Jane Example","candidates":[{"value":"Mrs Jane Example","source":"pdf_content","sourceLabel":"instructions.pdf"}],"isDefaulted":false,"hasConflict":false},{"name":"Claim number","suggestedValue":"ABC/DEF/12345/1","candidates":[{"value":"ABC/DEF/12345/1","source":"pdf_content","sourceLabel":"instructions.pdf"}],"isDefaulted":false,"hasConflict":false},{"name":"Vehicle registration","suggestedValue":"AB12 CDE","candidates":[{"value":"AB12 CDE","source":"pdf_content","sourceLabel":"instructions.pdf"}],"isDefaulted":false,"hasConflict":false},{"name":"Date of incident","suggestedValue":"2031-04-01","candidates":[{"value":"2031-04-01","source":"pdf_content","sourceLabel":"instructions.pdf"}],"isDefaulted":false,"hasConflict":false},{"name":"Inspection address","suggestedValue":"1 Test Street, London","candidates":[{"value":"1 Test Street, London","source":"pdf_content","sourceLabel":"instructions.pdf"}],"isDefaulted":false,"hasConflict":false},{"name":"Inspection date","suggestedValue":"2031-05-20","candidates":[{"value":"2031-05-20","source":"pdf_content","sourceLabel":"instructions.pdf"}],"isDefaulted":false,"hasConflict":false}]}""";
            var emptyEnvelope = """{"version":1,"data":[]}""";

            await context.Database.ExecuteSqlInterpolatedAsync(
                $"INSERT INTO IntakeReceipts (Id, SourceFileName, MediaType, SourceLength, SourceHash, SourceChannel, ExternalReceiptToken, ReceivedAtUtc, ProcessedAtUtc, SourceReaderKey, SourceReaderVersion, ExtractionPolicyKey, ExtractionPolicyVersion, Version, Decision, DecisionReason, EvidenceJson, FieldsJson, OcrCandidatesJson) VALUES ({receiptId}, {"assessment.eml"}, {"message/rfc822"}, {100L}, {sourceHash}, {"mailbox"}, {receiptToken}, {StartUtc}, {StartUtc}, {"fixture-reader"}, {"1"}, {"qdos_instruction"}, {1}, {0L}, {"case_created"}, {"Ready fixture"}, {emptyEnvelope}, {fieldsJson}, {emptyEnvelope})");
            await context.Database.ExecuteSqlInterpolatedAsync(
                $"INSERT INTO InstructionDrafts (IntakeReceiptId, SuggestedPrincipalCode, ClaimantName, ClaimNumber, VehicleRegistration, DateOfIncident, InspectionAddress, InspectionDate) VALUES ({receiptId}, {"QDOS"}, {"Mrs Jane Example"}, {"ABC/DEF/12345/1"}, {"AB12CDE"}, {new DateOnly(2031, 4, 1)}, {"1 Test Street, London"}, {new DateOnly(2031, 5, 20)})");
            await context.Database.ExecuteSqlInterpolatedAsync(
                $"INSERT INTO IntakeMailRouteDecisions (IntakeReceiptId, Disposition, RouteOwnerCode, RouteKind, PrincipalCode, PredicatesJson, Reason, PolicyKey, PolicyVersion, TransportIdentitiesJson, OriginalIdentitiesJson) VALUES ({receiptId}, {"accepted"}, {"QDOS"}, {"direct_principal"}, {"QDOS"}, {emptyEnvelope}, {"Accepted QDOS route"}, {"qdos_mail_route"}, {3}, {emptyEnvelope}, {emptyEnvelope})");
        }
    }

    private sealed class FixedConfiguration : ICaseWorkflowConfiguration
    {
        private static readonly CaseWorkflowConfiguration Configuration = new(
            "case-workflow",
            1);

        public Task<CaseWorkflowConfiguration> GetCurrentAsync(
            CancellationToken cancellationToken) => Task.FromResult(Configuration);
    }

    /// <summary>
    /// The assessment's own opening state under D11:
    /// Report preparation ("With Engineer") or later. Review no longer
    /// opens the workspace, so these cases start where it does; the
    /// export-cycle assertions the tests make are unchanged by that.
    /// </summary>
    private static async Task SetReportPreparationAsync(
        IDbContextFactory<PegasusDbContext> factory,
        Guid caseId)
    {
        await using var context = await factory.CreateDbContextAsync();
        var workflow = await context.CaseWorkflows.SingleAsync(item => item.CaseId == caseId);
        workflow.State = CaseLifecycleState.ReportPreparation.ToString();
        await context.SaveChangesAsync();
    }

    private static async Task SeedPhotosAsync(
        IDbContextFactory<PegasusDbContext> factory,
        Guid caseId,
        int count)
    {
        await using var context = await factory.CreateDbContextAsync();
        var caseEntity = await context.Cases.SingleAsync(item => item.Id == caseId);
        caseEntity.CustodyRootRemoteId = "case-root-id";
        for (var ordinal = 1; ordinal <= count; ordinal++)
        {
            var documentId = Guid.NewGuid();
            var versionId = Guid.NewGuid();
            var occurrenceId = Guid.NewGuid();
            context.AddRange(
                new CaseDocumentEntity
                {
                    Id = documentId,
                    CaseId = caseId,
                    Ordinal = ordinal,
                    SourceOccurrenceIdentity = $"photo:{ordinal}"
                },
                new DocumentVersionEntity
                {
                    Id = versionId,
                    DocumentId = documentId,
                    Version = 1,
                    FileName = $"photo-{ordinal}.jpg",
                    MediaType = "image/jpeg",
                    ContentLength = 1,
                    Sha256 = Convert.ToHexStringLower(
                        SHA256.HashData([(byte)ordinal])),
                    CustodyStatus = DocumentCustodyStatus.Confirmed,
                    BoxFileId = $"box-file-{ordinal}",
                    BoxVersionId = $"box-version-{ordinal}",
                    CreatedAtUtc = StartUtc,
                    CreatedBy = "Staff:test",
                    IsCurrent = true
                },
                new DocumentOccurrenceEntity
                {
                    Id = occurrenceId,
                    CaseId = caseId,
                    DocumentId = documentId,
                    VersionId = versionId,
                    Ordinal = ordinal,
                    SemanticRole = DocumentSemanticRole.Image,
                    Source = DocumentSource.StaffUpload,
                    SourceOccurrenceIdentity = $"photo:{ordinal}",
                    RecordedAtUtc = StartUtc,
                    OperationKey = $"seed-photo:{ordinal}",
                    InReport = true,
                    SupportingOrder = ordinal,
                    PreparationVersion = 1,
                    PreparedBy = "Staff:test",
                    PreparedAtUtc = StartUtc
                });
            // The tag decides how an image prints: the first is the Close-up,
            // the second the Overview, the rest Supporting.
            if (ordinal <= 2)
            {
                context.Add(new DocumentOccurrenceTagEntity
                {
                    OccurrenceId = occurrenceId,
                    TagId = ordinal == 1 ? ImageTagVocabulary.CloseUpId : ImageTagVocabulary.OverviewId,
                    AppliedByKind = nameof(ActorKind.Staff),
                    AppliedBySubjectId = "test",
                    AppliedAtUtc = StartUtc,
                    OperationKey = $"seed-photo-tag:{ordinal}"
                });
            }
        }
        await context.SaveChangesAsync();
    }

    private sealed class RecordingDocumentContentStore : IDocumentContentStore
    {
        public List<ManagedDocumentContentRead> Reads { get; } = [];

        public Task<Stream> OpenReadVersionAsync(
            ManagedDocumentContentAddress address,
            string expectedSha256,
            long expectedLength,
            CancellationToken cancellationToken)
        {
            Reads.Add(new(address, expectedSha256, expectedLength));
            // The seeded version of each ordinal is the one byte of its own number.
            return Task.FromResult<Stream>(
                new MemoryStream([checked((byte)address.OccurrenceOrdinal)], writable: false));
        }

        public Task<Stream> OpenReadAsync(
            Guid caseId, string caseReference, Guid versionId, string expectedSha256,
            long expectedLength, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("The projection must read a managed version by its address.");

        public Task StoreAsync(
            Guid caseId, string caseReference, Guid versionId, ReadOnlyMemory<byte> content,
            string expectedSha256, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<DocumentContentWriteResult> StoreVersionAsync(
            ManagedDocumentContentAddress address,
            Stream content,
            long contentLength,
            string expectedSha256,
            CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task DeleteAsync(
            Guid caseId, string caseReference, Guid versionId, CancellationToken cancellationToken) =>
            throw new NotSupportedException();
    }

    private sealed class MarketResearchDocumentContentStore : IDocumentContentStore
    {
        public int StoreCount { get; private set; }

        public int DeleteCount { get; private set; }

        public Task StoreAsync(
            Guid caseId,
            string caseReference,
            Guid versionId,
            ReadOnlyMemory<byte> content,
            string expectedSha256,
            CancellationToken cancellationToken)
        {
            StoreCount++;
            return Task.CompletedTask;
        }

        public Task<DocumentContentWriteResult> StoreVersionAsync(
            ManagedDocumentContentAddress address,
            Stream content,
            long contentLength,
            string expectedSha256,
            CancellationToken cancellationToken)
        {
            StoreCount++;
            return Task.FromResult(new DocumentContentWriteResult(
                DocumentContentWriteDisposition.Created,
                null));
        }

        public Task<Stream> OpenReadAsync(
            Guid caseId,
            string caseReference,
            Guid versionId,
            string expectedSha256,
            long expectedLength,
            CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task DeleteAsync(
            Guid caseId,
            string caseReference,
            Guid versionId,
            CancellationToken cancellationToken)
        {
            DeleteCount++;
            return Task.CompletedTask;
        }
    }

    // EF Core's SQL Server provider executes a batched SaveChanges via
    // ExecuteReaderAsync (it reads back an affected-row count / OUTPUT per
    // statement for concurrency checking), not ExecuteNonQueryAsync — even
    // for plain inserts with no store-generated values. The command text for
    // this fixture's SaveChanges call is a single batch containing every
    // statement (ActionHistory, AiJobs, CaseDocuments, CaseHistory,
    // CaseValuations, CaseWorkflowEvents, CaseWorkflows, DocumentVersions,
    // DocumentOccurrences), so intercepting the reader path here fails the
    // whole SaveChanges round trip before any of it reaches the server. The
    // CommandSource.SaveChanges check restricts the fault to that write —
    // without it, the interceptor stays registered on the shared factory and
    // also trips the test's own post-failure LINQ verification queries
    // against CaseValuations (CommandSource.LinqQuery), which read the same
    // table name.
    private sealed class ThrowingCommandInterceptor(string commandTextContains) : DbCommandInterceptor
    {
        public int InterceptedCount { get; private set; }

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default)
        {
            if (eventData.CommandSource == CommandSource.SaveChanges
                && command.CommandText.Contains(commandTextContains, StringComparison.Ordinal))
            {
                InterceptedCount++;
                throw new InvalidOperationException(
                    "Simulated database failure for the market research content-write compensation test.");
            }

            return ValueTask.FromResult(result);
        }
    }

}

/// <summary>
/// The one database a class of assessment tests shares: restored and migrated
/// once. A test makes a Case of its own in it, through its own receipt and its
/// own operation keys (an operation key is unique in the database), and reads
/// only that Case. A test that changes what every Case reads, or counts across
/// Cases, makes a database of its own with <c>Harness.CreateAsync()</c>.
/// </summary>
public sealed class AssessmentDatabase : IAsyncLifetime
{
    private LocalDbTestDatabase? database;

    internal LocalDbTestDatabase Database =>
        database ?? throw new InvalidOperationException("The database has not been created.");

    public async Task InitializeAsync() => database = await LocalDbTestDatabase.CreateAsync();

    public async Task DisposeAsync()
    {
        if (database is not null)
        {
            await database.DisposeAsync();
        }
    }
}
