using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Pegasus.Core.Address;
using Pegasus.Core.Cases;
using Pegasus.Core.Identity;
using Pegasus.Core.Intake;
using Pegasus.Core.Reports;
using Pegasus.Core.Tests.Intake.Dfd;
using Pegasus.Core.Workflow;
using Pegasus.Infrastructure.Persistence;

namespace Pegasus.IntegrationTests;

/// <summary>
/// A definitive instruction linked to a Case that already exists fills the
/// details the Case has empty (#2847). The sequence is DFD26010-p's: the
/// Case was made from a forward with the claimant's name and the
/// registration only, then DFD's form arrived and was linked to it.
/// </summary>
public sealed class InstructionCaseFillTests
{
    private const string GarageAddress = "1 Example Road, AB1 2CD";

    [Fact]
    public async Task TheLaterFormFillsTheCasesEmptyDetailsAndKeepsTheRest()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var (caseId, receiptId) = await SeedAsync(database);

        await FillAsync(database, caseId, receiptId);

        await using var context = await database.CreateContextAsync();
        var fields = await context.CaseDataFields.AsNoTracking().Where(item => item.WorkId == caseId).ToListAsync();
        var claimNumber = Assert.Single(fields, item => item.FieldName == CaseDataFieldNames.ClaimNumber);
        Assert.Equal("RJP/00000", claimNumber.Value);
        Assert.Equal(CaseDataCodes.Fact, claimNumber.ValueKind);
        Assert.Equal(CaseDataCodes.IntakeEvidence, claimNumber.SourceKind);
        Assert.Equal(receiptId.ToString("D"), claimNumber.SourceIdentity);
        Assert.Equal(DfdInstructionExtractionPolicy.Key, claimNumber.PolicyKey);
        Assert.Equal("2026-12-13", Assert.Single(fields, item => item.FieldName == CaseDataFieldNames.IncidentDate).Value);
        Assert.Equal(
            "Example circumstances",
            Assert.Single(fields, item => item.FieldName == CaseDataFieldNames.AccidentCircumstances).Value);
        // The form's location names one contact: the address is that contact's, from the form.
        var address = Assert.Single(fields, item => item.FieldName == CaseDataFieldNames.InspectionAddress);
        Assert.Equal(GarageAddress, address.Value);
        Assert.Equal(CaseDataCodes.IntakeEvidence, address.SourceKind);
        Assert.Equal(receiptId.ToString("D"), address.SourceIdentity);
        Assert.Equal(DfdLocationContactAddress.PolicyKey, address.PolicyKey);
        Assert.Equal(
            "physical_address",
            Assert.Single(fields, item => item.FieldName == CaseDataFieldNames.InspectionMode).Value);
        // The Case's longer claimant name and its registration stay as they were.
        Assert.Equal("Alexander Example", Assert.Single(fields, item => item.FieldName == CaseDataFieldNames.ClaimantName).Value);
        Assert.Equal("seed", Assert.Single(fields, item => item.FieldName == CaseDataFieldNames.VehicleRegistration).SourceIdentity);

        var workflow = await context.CaseWorkflows.AsNoTracking().SingleAsync(item => item.CaseId == caseId);
        Assert.Equal(1, workflow.Version);
        var history = Assert.Single(
            await context.CaseWorkflowEvents.AsNoTracking()
                .Where(item => item.CaseId == caseId && item.EventType == InstructionCaseFill.EventType)
                .ToListAsync());
        Assert.Equal(
            "Details filled from the instruction: Claim reference, Incident date, Inspection address, Accident circumstances",
            history.Reason);
        // The match index now holds the incident date the form gave.
        Assert.Equal(
            new DateOnly(2026, 12, 13),
            (await context.CaseMatchIndex.AsNoTracking().SingleAsync(item => item.CaseId == caseId)).IncidentDate);
    }

    /// <summary>
    /// DFD26012-p had the same two e-mails in the other order: the form made
    /// the Case and the garage's e-mail followed four seconds later. Either
    /// order ends with the same details from the form.
    /// </summary>
    [Fact]
    public async Task TheFormFirstOrSecondLeavesTheCaseWithTheSameDetails()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var (caseId, receiptId) = await SeedAsync(database, claimantName: "A Example");

        await FillAsync(database, caseId, receiptId);

        await using var context = await database.CreateContextAsync();
        var receipt = await context.IntakeReceipts.AsNoTracking()
            .Include(item => item.InstructionDraft)
            .SingleAsync(item => item.Id == receiptId);
        var formFirst = CreateFromForm(receipt, await CaseDataSnapshotFactory.EstablishInspectionContactAddressAsync(
            context, receipt, CancellationToken.None));
        var formSecond = await context.CaseDataFields.AsNoTracking().Where(item => item.WorkId == caseId).ToListAsync();

        Assert.Equal(FormDetails(formFirst.Fields), FormDetails(formSecond));
        Assert.Contains($"{CaseDataFieldNames.InspectionAddress}|{GarageAddress}", FormDetails(formSecond));
    }

    [Fact]
    public async Task ASecondRunChangesNothing()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var (caseId, receiptId) = await SeedAsync(database);
        await FillAsync(database, caseId, receiptId);
        var before = await ReadAsync(database, caseId);

        await FillAsync(database, caseId, receiptId);

        var after = await ReadAsync(database, caseId);
        Assert.Equal(before.Version, after.Version);
        Assert.Equal(before.Fields, after.Fields);
        Assert.Equal(before.Events, after.Events);
    }

    [Fact]
    public async Task ADetailStaffEmptiedStaysEmpty()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var (caseId, receiptId) = await SeedAsync(database);
        await using (var seed = await database.CreateContextAsync())
        {
            var snapshot = await seed.CaseDataSnapshots.SingleAsync(item => item.WorkId == caseId);
            seed.CaseDataFields.Add(new()
            {
                WorkId = caseId,
                Snapshot = snapshot,
                FieldName = CaseDataFieldNames.ClaimNumber,
                ValueKind = CaseDataCodes.Confirmed,
                ValueType = CaseDataCodes.Text,
                Value = CaseDataFieldValues.ClearedValue,
                SourceKind = CaseDataCodes.StaffCorrection,
                SourceIdentity = "staff",
                SourceLabel = "staff",
                PolicyKey = "case-workflow",
                PolicyVersion = 1,
                ConfirmedByActor = "staff",
                ConfirmedAtUtc = new DateTimeOffset(2031, 5, 6, 10, 30, 0, TimeSpan.Zero)
            });
            await seed.SaveChangesAsync();
        }

        await FillAsync(database, caseId, receiptId);

        await using var context = await database.CreateContextAsync();
        var claimNumber = Assert.Single(
            await context.CaseDataFields.AsNoTracking()
                .Where(item => item.WorkId == caseId && item.FieldName == CaseDataFieldNames.ClaimNumber)
                .ToListAsync());
        Assert.Equal(CaseDataFieldValues.ClearedValue, claimNumber.Value);
    }

    [Theory]
    [InlineData("archived")]
    [InlineData("report-sent")]
    [InlineData("cancelled")]
    public async Task ACaseWhoseReportIsSentOrThatIsClosedOrArchivedIsLeftAlone(string scenario)
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var (caseId, receiptId) = await SeedAsync(database);
        await using (var seed = await database.CreateContextAsync())
        {
            var workflow = await seed.CaseWorkflows.SingleAsync(item => item.CaseId == caseId);
            switch (scenario)
            {
                case "archived":
                    // Archiving records who archived the Case and why with the time.
                    workflow.ArchivedAtUtc = new DateTimeOffset(2031, 5, 6, 11, 0, 0, TimeSpan.Zero);
                    workflow.ArchivedByKind = "Staff";
                    workflow.ArchivedBySubjectId = "33333333-3333-3333-3333-333333333333";
                    workflow.ArchivedByRolesJson = "[\"User\"]";
                    workflow.ArchiveReason = "Archived for the instruction fill test.";
                    break;
                case "report-sent":
                    workflow.State = nameof(CaseLifecycleState.ReportSent);
                    break;
                default:
                    workflow.State = nameof(CaseLifecycleState.PrincipalCancelled);
                    workflow.ClosureOutcome = nameof(CaseClosureOutcome.PrincipalCancelled);
                    break;
            }

            await seed.SaveChangesAsync();
        }
        var before = await ReadAsync(database, caseId);

        await FillAsync(database, caseId, receiptId);

        var after = await ReadAsync(database, caseId);
        Assert.Equal(before.Version, after.Version);
        Assert.Equal(before.Fields, after.Fields);
        Assert.Equal(before.Events, after.Events);
    }

    [Fact]
    public async Task AStaffLinksFilingFillsTheCase()
    {
        // The filer needs the document services, which a local artifact root composes.
        var root = Path.Combine(Path.GetTempPath(), "Pegasus.IntegrationTests", Guid.NewGuid().ToString("N"));
        try
        {
            await using var database = await LocalDbTestDatabase.CreateAsync(localArtifactRootFactory: _ => root);
            var (caseId, receiptId) = await SeedAsync(database);
            await using var scope = database.CreateAsyncScope();
            var receipt = await scope.ServiceProvider.GetRequiredService<IIntakeReceiptQueries>().GetAsync(receiptId, default);

            // Linked by staff, the receipt is filed on the Case through the filer.
            await scope.ServiceProvider.GetRequiredService<PromoteAssociatedIntakeCaseEvidence>().ExecuteAsync(
                Assert.IsType<IntakeReceipt>(receipt) with
                {
                    Assets = [], ManualAssociationVersion = 1, ManualLinkedCaseId = caseId
                });

            await using var context = await database.CreateContextAsync();
            Assert.Equal("RJP/00000", (await context.CaseDataFields.AsNoTracking()
                .SingleAsync(item => item.WorkId == caseId && item.FieldName == CaseDataFieldNames.ClaimNumber)).Value);
            Assert.Single(await context.CaseWorkflowEvents.AsNoTracking()
                .Where(item => item.CaseId == caseId && item.EventType == InstructionCaseFill.EventType).ToListAsync());
        }
        finally
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }

    /// <summary>
    /// An instruction for another vehicle or another Principal fills nothing
    /// on the Case it was linked to (operator, 17 December 2026: "yes, fill
    /// nothing if reg or principal is different"); the link stands.
    /// </summary>
    [Theory]
    [InlineData("ZZ99ZZZ", "DFD")]
    [InlineData("AB12CDE", "QDOS")]
    public async Task AnInstructionForAnotherVehicleOrPrincipalFillsNothing(string registration, string principalCode)
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var (caseId, receiptId) = await SeedAsync(
            database, formFields: [("Mileage", "50000")], registration: registration, principalCode: principalCode);
        var before = await ReadAsync(database, caseId);

        await FillAsync(database, caseId, receiptId);

        var after = await ReadAsync(database, caseId);
        Assert.Equal(before.Version, after.Version);
        Assert.Equal(before.Fields, after.Fields);
        Assert.Equal(before.Events, after.Events);
        await using var context = await database.CreateContextAsync();
        Assert.False(await context.WorkMileageCandidates.AsNoTracking().AnyAsync(item => item.WorkId == caseId));
        Assert.True((await context.Set<IntakeManualAssociationEntity>().AsNoTracking()
            .SingleAsync(item => item.IntakeReceiptId == receiptId)).IsActive);
    }

    /// <summary>
    /// A Case with no registration yet is no difference, and the same plate
    /// written with a space is the same plate: both fill.
    /// </summary>
    [Theory]
    [InlineData(null)]
    [InlineData("AB12 CDE")]
    public async Task ABlankOrSamePlateStillFills(string? registration)
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var (caseId, receiptId) = await SeedAsync(database, registration: registration);

        await FillAsync(database, caseId, receiptId);

        await using var context = await database.CreateContextAsync();
        Assert.Equal("RJP/00000", (await context.CaseDataFields.AsNoTracking()
            .SingleAsync(item => item.WorkId == caseId && item.FieldName == CaseDataFieldNames.ClaimNumber)).Value);
        Assert.Single(await context.CaseWorkflowEvents.AsNoTracking()
            .Where(item => item.CaseId == caseId && item.EventType == InstructionCaseFill.EventType).ToListAsync());
    }

    [Fact]
    public async Task AnInstructionNoLongerLinkedToTheCaseFillsNothing()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var (caseId, receiptId) = await SeedAsync(database);
        await using (var seed = await database.CreateContextAsync())
        {
            var link = await seed.Set<IntakeManualAssociationEntity>().SingleAsync(item => item.IntakeReceiptId == receiptId);
            link.IsActive = false;
            link.Version = 2;
            link.UnlinkedAtUtc = new DateTimeOffset(2031, 5, 6, 11, 0, 0, TimeSpan.Zero);
            await seed.SaveChangesAsync();
        }
        var before = await ReadAsync(database, caseId);

        await FillAsync(database, caseId, receiptId);

        var after = await ReadAsync(database, caseId);
        Assert.Equal(before.Version, after.Version);
        Assert.Equal(before.Fields, after.Fields);
        Assert.Equal(before.Events, after.Events);
    }

    [Fact]
    public async Task ACaseHoldingAnyDetailOfAGroupKeepsTheWholeGroup()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var (caseId, receiptId) = await SeedAsync(database);
        await using (var seed = await database.CreateContextAsync())
        {
            var snapshot = await seed.CaseDataSnapshots.SingleAsync(item => item.WorkId == caseId);
            seed.CaseDataFields.Add(new()
            {
                WorkId = caseId,
                Snapshot = snapshot,
                FieldName = CaseDataFieldNames.InspectionMode,
                ValueKind = CaseDataCodes.Fact,
                ValueType = CaseDataCodes.InspectionMode,
                Value = "image_based_assessment",
                SourceKind = CaseDataCodes.IntakeEvidence,
                SourceIdentity = "seed",
                SourceLabel = "forward.eml",
                PolicyKey = "classifier",
                PolicyVersion = 1
            });
            await seed.SaveChangesAsync();
        }

        await FillAsync(database, caseId, receiptId);

        await using var context = await database.CreateContextAsync();
        var fields = await context.CaseDataFields.AsNoTracking().Where(item => item.WorkId == caseId).ToListAsync();
        Assert.DoesNotContain(fields, item => item.FieldName == CaseDataFieldNames.InspectionAddress);
        Assert.Equal("image_based_assessment", Assert.Single(fields, item => item.FieldName == CaseDataFieldNames.InspectionMode).Value);
        Assert.Equal("RJP/00000", Assert.Single(fields, item => item.FieldName == CaseDataFieldNames.ClaimNumber).Value);
    }

    /// <summary>
    /// A Case holding a garage's address alone keeps its repairer as it is:
    /// a form naming another garage does not put that name beside it.
    /// </summary>
    [Fact]
    public async Task ARepairerAddressAloneKeepsTheRepairerGroup()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var (caseId, receiptId) = await SeedAsync(
            database,
            reviewFields: [ReviewField("Repairer name", "Named Garage")]);
        await using (var seed = await database.CreateContextAsync())
        {
            var snapshot = await seed.CaseDataSnapshots.SingleAsync(item => item.WorkId == caseId);
            seed.CaseDataFields.Add(new()
            {
                WorkId = caseId,
                Snapshot = snapshot,
                FieldName = CaseDataFieldNames.RepairerAddress,
                ValueKind = CaseDataCodes.Fact,
                ValueType = CaseDataCodes.Text,
                Value = "9 Other Garage Road",
                SourceKind = CaseDataCodes.IntakeEvidence,
                SourceIdentity = "seed",
                SourceLabel = "forward.eml",
                PolicyKey = "classifier",
                PolicyVersion = 1
            });
            await seed.SaveChangesAsync();
        }

        await FillAsync(database, caseId, receiptId);

        await using var context = await database.CreateContextAsync();
        var fields = await context.CaseDataFields.AsNoTracking().Where(item => item.WorkId == caseId).ToListAsync();
        Assert.DoesNotContain(fields, item => item.FieldName is CaseDataFieldNames.RepairerName or CaseDataFieldNames.RepairerId);
        Assert.Equal("RJP/00000", Assert.Single(fields, item => item.FieldName == CaseDataFieldNames.ClaimNumber).Value);
    }

    /// <summary>
    /// A later form whose mileage cannot agree with the first form's leaves the
    /// box empty, as the ladder decides; that is no detail filled, so the Case
    /// gains no History line for it. The ladder's clearing marks a prepared
    /// report out of date, as its mileage is now empty.
    /// </summary>
    [Fact]
    public async Task AMileageTheLadderLeavesEmptyIsNotNamedAsFilled()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var (caseId, firstId) = await SeedAsync(database, formFields: [("Mileage", "50000")]);
        await FillAsync(database, caseId, firstId);
        await using (var context = await database.CreateContextAsync())
        {
            var first = Assert.Single(await context.CaseWorkflowEvents.AsNoTracking()
                .Where(item => item.CaseId == caseId && item.EventType == InstructionCaseFill.EventType).ToListAsync());
            Assert.Contains("Mileage", first.Reason, StringComparison.Ordinal);
        }
        var reportId = Guid.NewGuid();
        await using (var seed = await database.CreateContextAsync())
        {
            seed.Add(new CaseReportGenerationEntity
            {
                Id = reportId,
                CaseId = caseId,
                WorkId = caseId,
                CaseVersion = 1,
                SnapshotHash = new string('2', 64),
                SnapshotJson = ReportGenerationSnapshotFixture.Json(caseId, "instruction-fill-prepared"),
                TemplateVersion = "assessment-report/v1",
                RendererVersion = "renderer/v1",
                State = nameof(CaseReportGenerationState.Confirmed),
                GeneratedAtUtc = new DateTimeOffset(2031, 5, 6, 12, 0, 0, TimeSpan.Zero),
                Version = 1
            });
            await seed.SaveChangesAsync();
        }
        var secondId = await AddFormAsync(
            database, caseId, new DateTimeOffset(2031, 5, 7, 9, 0, 0, TimeSpan.Zero), [("Mileage", "20000")], []);

        await FillAsync(database, caseId, secondId);

        await using var after = await database.CreateContextAsync();
        var fields = await after.CaseDataFields.AsNoTracking().Where(item => item.WorkId == caseId).ToListAsync();
        Assert.Null(CaseDataFieldValues.Accepted(fields, CaseDataFieldNames.VehicleMileage));
        Assert.Equal(
            nameof(CaseReportGenerationState.Stale),
            await after.Set<CaseReportGenerationEntity>().AsNoTracking()
                .Where(item => item.Id == reportId).Select(item => item.State).SingleAsync());
        Assert.Equal(nameof(CaseLifecycleState.NotReady), await after.CaseWorkflows.AsNoTracking()
            .Where(item => item.CaseId == caseId).Select(item => item.State).SingleAsync());
        Assert.Single(await after.CaseWorkflowEvents.AsNoTracking()
            .Where(item => item.CaseId == caseId && item.EventType == InstructionCaseFill.EventType).ToListAsync());
    }

    /// <summary>
    /// Staff open the Case for edit before the form arrives and save Case
    /// details from the page they read: the boxes it showed empty post empty,
    /// which is not staff clearing them, so the fill stands; the detail they
    /// did change lands.
    /// </summary>
    [Fact]
    public async Task ALeasedSavePreparedBeforeTheFillKeepsWhatItFilled()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var (caseId, receiptId) = await SeedAsync(database);
        await using var scope = database.CreateAsyncScope();
        var staff = ActionActor.Staff(Guid.Parse("33333333-3333-3333-3333-333333333333"), [StaffRole.User]);
        var lease = await scope.ServiceProvider.GetRequiredService<CaseEditLeases>().ClaimAsync(
            new(caseId, 0, staff, "instruction-fill-lease"),
            CancellationToken.None);

        await FillAsync(database, caseId, receiptId);

        await scope.ServiceProvider.GetRequiredService<ICaseWorkspaceStore>().SaveAsync(
            new SaveCaseWorkspaceRequest(
                caseId,
                0,
                staff,
                "instruction-fill-behind-save",
                "Saved the page read before the instruction",
                lease.Token)
            {
                Overview = new(
                    "Alexander Example",
                    "07700 900123",
                    null,
                    null,
                    null,
                    null,
                    null,
                    null,
                    null)
            },
            CancellationToken.None);

        await using var context = await database.CreateContextAsync();
        var snapshot = await EfCaseDataStore.SnapshotQuery(context, tracking: false).SingleAsync(item => item.WorkId == caseId);
        var data = CaseDataFieldWriter.ReadEditable(snapshot);
        Assert.Equal("RJP/00000", data.ClaimNumber);
        Assert.Equal(new DateOnly(2026, 12, 13), data.IncidentDate);
        Assert.Equal("Example circumstances", data.AccidentCircumstances);
        Assert.Equal(GarageAddress, data.InspectionAddress);
        Assert.NotNull(data.ClaimantContactNumber);
    }

    /// <summary>
    /// A Save prepared before the fill, its boxes still empty, keeps what the
    /// fill wrote (an Overview save posts the claim reference and the
    /// circumstances empty).
    /// </summary>
    [Fact]
    public async Task ASavePreparedBeforeTheFillKeepsWhatItFilled()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var (caseId, receiptId) = await SeedAsync(database);
        await FillAsync(database, caseId, receiptId);

        await using var context = await database.CreateContextAsync();
        var snapshot = await EfCaseDataStore.SnapshotQuery(context, tracking: false).SingleAsync(item => item.WorkId == caseId);
        var (filled, _, _) = await EfVehicleLookupWorkStore.FilledCaseDataSinceAsync(
            context, caseId, sinceVersion: 0, snapshot.Fields, CancellationToken.None);
        var persisted = CaseDataFieldWriter.ReadEditable(snapshot);
        var kept = CaseWorkspacePolicy.KeepSystemCaseDataFills(
            new CaseEditableData(ClaimantName: "Alexander Example", VehicleRegistration: "AB12CDE"),
            persisted,
            filled);

        Assert.Equal("RJP/00000", kept.ClaimNumber);
        Assert.Equal("Example circumstances", kept.AccidentCircumstances);
        Assert.Equal(new DateOnly(2026, 12, 13), kept.IncidentDate);
        Assert.Equal(GarageAddress, kept.InspectionAddress);
        Assert.Equal(persisted.InspectionMode, kept.InspectionMode);
    }

    /// <summary>
    /// Accepting the form's suggested location on Create case accepts the
    /// contact's address it names; the Case is not given the bare name.
    /// </summary>
    [Fact]
    public async Task AcceptingTheSuggestedLocationKeepsTheContactsAddress()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var (_, receiptId) = await SeedAsync(database);
        await using var scope = database.CreateAsyncScope();
        var addresses = new InspectionAddressResolutionStore(
            scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>(), TimeProvider.System);
        var current = Assert.IsType<InspectionAddressResolutionSnapshot>(await addresses.GetAsync(receiptId, CancellationToken.None));
        await addresses.ResolveAsync(
            new(
                receiptId,
                current.ReceiptVersion,
                current.Evaluation.Suggestion!.Fingerprint,
                InspectionAddressStaffDecision.AcceptSuggestion,
                null,
                ActionActor.Staff(Guid.NewGuid(), [StaffRole.User]),
                Guid.NewGuid(),
                "accept-location"),
            CancellationToken.None);

        await using var context = await database.CreateContextAsync();
        var receipt = await context.IntakeReceipts.AsNoTracking()
            .Include(item => item.InstructionDraft)
            .SingleAsync(item => item.Id == receiptId);
        var created = CreateFromForm(receipt, await CaseDataSnapshotFactory.EstablishInspectionContactAddressAsync(
            context, receipt, CancellationToken.None));

        var confirmed = Assert.Single(created.Fields, item =>
            item.FieldName == CaseDataFieldNames.InspectionAddress && item.ValueKind == CaseDataCodes.Confirmed);
        Assert.Equal(GarageAddress, confirmed.Value);
    }

    private static CaseDataSnapshotEntity CreateFromForm(IntakeReceiptEntity receipt, string? inspectionContactAddress) =>
        CaseDataSnapshotFactory.Create(
            new CaseEntity
            {
                Id = Guid.NewGuid(),
                OriginIntakeReceiptId = receipt.Id,
                Reference = "DFD001",
                Type = "inspection",
                InitialState = "not_ready",
                CustodyState = "pending"
            },
            receipt,
            new(
                receipt.Id,
                1,
                ActionActor.SystemWorker("system-worker:intake-processing"),
                "instruction-fill-order",
                CaseType.Inspection,
                "DFD",
                new(true, false),
                new(false, "instruction-fill-order", 1),
                new Pegasus.Core.Workflow.CaseWorkflowConfiguration("instruction-fill-order", 1),
                CaseInspectionMode.PhysicalAddress),
            receipt.ReceivedAtUtc,
            inspectionContactAddress: inspectionContactAddress);

    private static InstructionReviewField ReviewField(string name, string value) =>
        new(name, value, [new(value, IntakeEvidenceSource.PdfContent, "form.pdf")], IsDefaulted: false, HasConflict: false);

    private static string[] FormDetails(IEnumerable<CaseDataFieldEntity> fields) => fields
        .Where(item => item.ValueKind == CaseDataCodes.Fact && InstructionCaseFill.IsFilled(item.FieldName))
        .Select(item => $"{item.FieldName}|{item.Value}")
        .Order(StringComparer.Ordinal)
        .ToArray();

    private static async Task FillAsync(LocalDbTestDatabase database, Guid caseId, Guid receiptId)
    {
        await using var scope = database.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<IFillCaseFromInstruction>()
            .FillAsync(caseId, receiptId, CancellationToken.None);
    }

    private static async Task<(long Version, string[] Fields, int Events)> ReadAsync(LocalDbTestDatabase database, Guid caseId)
    {
        await using var context = await database.CreateContextAsync();
        var version = (await context.CaseWorkflows.AsNoTracking().SingleAsync(item => item.CaseId == caseId)).Version;
        var fields = (await context.CaseDataFields.AsNoTracking().Where(item => item.WorkId == caseId).ToListAsync())
            .Select(item => $"{item.FieldName}|{item.ValueKind}|{item.Value}")
            .Order(StringComparer.Ordinal)
            .ToArray();
        var events = await context.CaseWorkflowEvents.AsNoTracking().CountAsync(item => item.CaseId == caseId);
        return (version, fields, events);
    }

    /// <summary>
    /// A Not ready DFD Case holding the claimant's full name and the
    /// registration, a contact named as the form's Vehicle location, and DFD's
    /// form, read by its extraction policy, as a later receipt.
    /// </summary>
    private static async Task<(Guid CaseId, Guid ReceiptId)> SeedAsync(
        LocalDbTestDatabase database,
        string claimantName = "Alexander Example",
        (string Name, string Value)[]? formFields = null,
        InstructionReviewField[]? reviewFields = null,
        string? registration = "AB12CDE",
        string principalCode = "DFD")
    {
        await using var context = await database.CreateContextAsync();
        var seeded = await context.Principals.AsNoTracking()
            .Where(item => item.Code == principalCode && item.IsActive)
            .Select(item => new { item.Id, item.SequenceLineageId })
            .SingleAsync();
        var originId = Guid.NewGuid();
        var caseId = Guid.NewGuid();
        var at = new DateTimeOffset(2031, 5, 6, 10, 30, 0, TimeSpan.Zero);
        context.Add(new OrganizationEntity { Id = Guid.NewGuid(), Role = "repairer", Name = "A Garage", Address = "1 Example Road", Postcode = "AB1 2CD", Version = 0 });
        context.AddRange(
            Receipt(originId, at, "forward.eml"),
            new CaseEntity
            {
                Id = caseId,
                PrincipalId = seeded.Id,
                SequenceLineageId = seeded.SequenceLineageId,
                Year = 2031,
                Sequence = 1,
                Reference = $"{principalCode}001",
                Type = "inspection",
                InitialState = "NotReady",
                CustodyState = "confirmed",
                CustodyRootRemoteId = "case-root-id",
                OriginIntakeReceiptId = originId,
                CreatedAtUtc = at,
                Version = 0,
                ConcurrencyToken = Guid.NewGuid()
            },
            new CaseWorkflowEntity
            {
                CaseId = caseId,
                State = "NotReady",
                Version = 0,
                ConcurrencyToken = Guid.NewGuid()
            });
        var snapshot = new CaseDataSnapshotEntity
        {
            WorkId = caseId,
            CompletenessPolicyKey = "case-workflow",
            CompletenessPolicyVersion = 1,
            CompletenessPolicySatisfied = false,
            AcceptedAtUtc = at
        };
        Fact(CaseDataFieldNames.PrincipalCode, principalCode);
        Fact(CaseDataFieldNames.ClaimantName, claimantName);
        if (registration is not null)
        {
            Fact(CaseDataFieldNames.VehicleRegistration, registration);
        }
        context.CaseDataSnapshots.Add(snapshot);
        await context.SaveChangesAsync();
        var receiptId = await AddFormAsync(database, caseId, at.AddMinutes(18), formFields ?? [], reviewFields ?? []);
        return (caseId, receiptId);

        void Fact(string fieldName, string value) =>
            snapshot.Fields.Add(new()
            {
                WorkId = caseId,
                Snapshot = snapshot,
                FieldName = fieldName,
                ValueKind = CaseDataCodes.Fact,
                ValueType = CaseDataCodes.Text,
                Value = value,
                SourceKind = CaseDataCodes.IntakeEvidence,
                SourceIdentity = "seed",
                SourceLabel = "forward.eml",
                PolicyKey = "classifier",
                PolicyVersion = 1
            });
    }

    /// <summary>
    /// DFD's form, read by its extraction policy, as a receipt received at
    /// <paramref name="receivedAt"/> and linked to the Case.
    /// </summary>
    private static async Task<Guid> AddFormAsync(
        LocalDbTestDatabase database,
        Guid caseId,
        DateTimeOffset receivedAt,
        (string Name, string Value)[] formFields,
        InstructionReviewField[] reviewFields)
    {
        var read = new DfdInstructionExtractionPolicy().Extract(
            new(IntakeSourceReadStatus.Readable, DfdLiveFormFixture.Content([("Text16", "13/12/26"), .. formFields]), [], [], RequiresOcr: false),
            new(2026, 12, 14, 16, 33, 0, TimeSpan.Zero),
            new("DFD", DfdInstructionExtractionPolicy.DocumentProfileKeyValue, 1));
        var draft = Assert.IsType<InstructionDraft>(read.InstructionDraft);
        var receiptId = Guid.NewGuid();
        await using var context = await database.CreateContextAsync();
        var receipt = Receipt(receiptId, receivedAt, "FW New Instruction.eml");
        receipt.Decision = "case_created";
        receipt.ExtractionPolicyKey = read.PolicyKey;
        receipt.ExtractionPolicyVersion = read.PolicyVersion;
        receipt.FieldsJson = EfIntakeReceiptStore.SerializeFields([.. read.Fields, .. reviewFields]);
        receipt.InstructionDraft = new()
        {
            IntakeReceiptId = receiptId,
            SuggestedPrincipalCode = draft.SuggestedPrincipalCode,
            ClaimantName = draft.ClaimantName,
            ClaimNumber = draft.ClaimNumber,
            VehicleRegistration = draft.VehicleRegistration,
            VehicleMake = draft.VehicleMake,
            VehicleModel = draft.VehicleModel,
            VehicleMileage = draft.VehicleMileage,
            AccidentCircumstances = draft.AccidentCircumstances,
            DateOfIncident = draft.DateOfIncident,
            InspectionAddress = draft.InspectionAddress
        };
        context.Add(receipt);
        await context.SaveChangesAsync();
        context.Add(new IntakeManualAssociationEntity
        {
            IntakeReceiptId = receiptId,
            CaseId = caseId,
            IsActive = true,
            Version = 1,
            LinkedAtUtc = receivedAt,
            ActorKind = "Staff",
            ActorSubjectId = "staff",
            ActorRolesJson = "[]",
            LastOperationKey = $"link:{receiptId:N}"
        });
        await context.SaveChangesAsync();
        return receiptId;
    }

    private static IntakeReceiptEntity Receipt(Guid id, DateTimeOffset at, string fileName) => new()
    {
        Id = id,
        SourceFileName = fileName,
        MediaType = "message/rfc822",
        SourceLength = 1,
        SourceHash = new string('0', 64),
        SourceChannel = "mailbox",
        ExternalReceiptToken = $"instruction-fill:{id:N}",
        ReceivedAtUtc = at,
        ProcessedAtUtc = at,
        SourceReaderKey = "instruction-fill-test",
        SourceReaderVersion = "1",
        Version = 0,
        Decision = "needs_sorting",
        DecisionReason = "Instruction fill test fixture.",
        EvidenceJson = "{\"version\":1,\"data\":[]}",
        FieldsJson = "{\"version\":1,\"data\":[]}",
        OcrCandidatesJson = "{\"version\":1,\"data\":[]}"
    };
}
