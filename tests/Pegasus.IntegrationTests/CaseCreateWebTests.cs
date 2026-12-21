using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Data.SqlClient;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Pegasus.Core.Address;
using Pegasus.Core.Cases;
using Pegasus.Core.Custody;
using Pegasus.Core.Identity;
using Pegasus.Core.Intake;
using Pegasus.Core.PrincipalApi;
using Pegasus.Core.Vehicle;
using Pegasus.Core.Workflow;
using Pegasus.Infrastructure.Persistence;
using Pegasus.Web.Authentication;

namespace Pegasus.IntegrationTests;

/// <summary>
/// The create screen: the one caller of <c>IAcceptIntake</c>, and the only
/// route by which a hand-keyed item becomes a case.
/// </summary>
/// <remarks>
/// The hand-keyed path did not exist before. Extraction derives the
/// inspection-address suggestion from the receipt's own extracted candidates,
/// and the resolution store refused outright when there was no suggestion, so
/// an upload with no readable address had no route to a resolved address and
/// could not be accepted at all. Opening allocation to any registered
/// principal is meaningless without it.
/// </remarks>
[Trait("Category", "SqlServer")]
public sealed partial class CaseCreateWebTests
{
    private const string PrincipalCode = "HANDKEY";
    private static readonly DateTimeOffset RecordedAtUtc =
        new(2031, 5, 6, 10, 30, 0, TimeSpan.Zero);
    private static readonly ActionActor StaffActor = ActionActor.Staff(
        DevelopmentOfflineIdentity.AdministratorId,
        [StaffRole.Administrator]);

    /// <summary>
    /// New case and Ctrl+N start a direct staff entry without creating
    /// a fictional received item.
    /// </summary>
    [Fact]
    public async Task CreateWithNoReceiptIdShowsTheManualCaseForm()
    {
        using var factory = new IntakeWebApplicationFactory();
        using var client = IntakeWebDriver.CreateClient(factory);

        using var response = await client.GetAsync("/Cases/Create");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var html = await response.Content.ReadAsStringAsync();
        Assert.Contains("Create case", html, StringComparison.Ordinal);
        Assert.Contains("name=\"IsManual\"", html, StringComparison.Ordinal);
        Assert.DoesNotContain("name=\"ReceiptId\"", html, StringComparison.Ordinal);
        Assert.DoesNotContain("name=\"ExpectedReceiptVersion\"", html, StringComparison.Ordinal);
        Assert.DoesNotContain("name=\"AddressSuggestionFingerprint\"", html, StringComparison.Ordinal);
        Assert.DoesNotContain("Open the received item", html, StringComparison.Ordinal);
    }

    /// <summary>
    /// The principal code box completes from the active Principals' codes.
    /// </summary>
    [Fact]
    public async Task ManualCaseFormOffersTheActivePrincipalCodesAsCompletions()
    {
        using var factory = new IntakeWebApplicationFactory();
        using var client = IntakeWebDriver.CreateClient(factory);
        await SeedPrincipalAsync(factory.Services, PrincipalCode);

        var form = await OpenManualCaseScreenAsync(client);

        Assert.Contains("list=\"principal-codes\"", form.Html, StringComparison.Ordinal);
        Assert.Contains("<datalist id=\"principal-codes\">", form.Html, StringComparison.Ordinal);
        Assert.Contains($"<option value=\"{PrincipalCode}\"></option>", form.Html, StringComparison.Ordinal);
        // The Private customer record is reached by its tick, not offered as a code.
        Assert.DoesNotContain("<option value=\"PRIVATE\"></option>", form.Html, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("miles", "50921 Miles", 50921L, 50921L, false, "Document", 2, "Miles", "intake_evidence")]
    [InlineData("comma", "12,345", 12345L, 12345L, false, "Document", 2, "Miles", "intake_evidence")]
    [InlineData("kilometres", "80467 km", 80467L, 80467L, false, "Document", 2, "Kilometres", "intake_evidence")]
    [InlineData("space-decimal", "50 921.0 Miles", 50921L, 50921L, false, "Document", 2, "Miles", "intake_evidence")]
    [InlineData("leading-zero", "00050921 km", 50921L, 50921L, false, "Document", 2, "Kilometres", "intake_evidence")]
    [InlineData("unparseable", "unknown", 50921L, 50921L, false, "Staff", 1, "Miles", "staff_correction")]
    [InlineData("unparseable-other", "unknown", 50921L, 50921L, false, "Document", 2, "Miles", "intake_evidence")]
    [InlineData("number-edit", "50921 Miles", 50921L, 50922L, false, "Staff", 1, "Miles", "staff_correction")]
    [InlineData("km-number-edit", "80467 km", 80467L, 80468L, false, "Staff", 1, "Kilometres", "staff_correction")]
    [InlineData("other-candidate", "50921 Miles", 50921L, 12345L, false, "Staff", 1, "Miles", "staff_correction")]
    [InlineData("principal", "50921", 50921L, 50921L, true, "Document", 2, "Miles", "principal_api")]
    [InlineData("principal-unit", "50921", 50921L, 50921L, true, "Document", 2, "Kilometres", "principal_api")]
    [InlineData("multiple", "50921 Miles", 50921L, 50921L, false, "Document", 2, "Miles", "intake_evidence")]
    public async Task ReviewedMileageKeepsItsSourceUnlessItsNumberChanges(
        string scenario, string printed, long extracted, long posted, bool principal,
        string expectedSource, int expectedRank, string expectedUnit, string expectedDataSource)
    {
        _ = scenario;
        using var factory = new IntakeWebApplicationFactory();
        using var client = IntakeWebDriver.CreateClient(factory);
        await SeedPrincipalAsync(factory.Services, PrincipalCode);
        var source = principal ? IntakeEvidenceSource.PrincipalDeclaration : IntakeEvidenceSource.PdfContent;
        var draft = new InstructionDraft(PrincipalCode, "Hand Keyed Claimant", "HK-2031-001", "AB12CDE",
            "Example Make", "Example Model", extracted, "Keyed circumstances from the retained document.",
            new DateOnly(2031, 3, 4), null,
            VehicleMileageUnit: scenario == "principal-unit" ? "kilometres" : null);
        IReadOnlyList<InstructionReviewField> fields = principal
            ? PrincipalInstructionPolicy.ReviewFields(draft, new PrincipalInstruction(CaseType.Inspection, null, draft))
                .Where(item => item.Name is "Vehicle mileage" or "Vehicle mileage unit").ToArray()
            : [new InstructionReviewField("Vehicle mileage", printed,
                scenario == "multiple"
                    ? [new("50,921 miles", source, "first.pdf"), new(printed, source, "selected.pdf")]
                    : scenario == "other-candidate"
                        ? [new(printed, source, "instruction.pdf"), new("12345", source, "other.pdf")]
                        : scenario == "unparseable-other"
                            ? [new(printed, source, "instruction.pdf"), new("50921", source, "other.pdf")]
                        : [new(printed, source, "instruction.pdf")], false, false)];
        var receipt = await StoreReceiptAsync(factory.Services, fields, draft);
        var form = await OpenCreateScreenAsync(client, receipt.Id);
        var postedFields = KeyedFields();
        postedFields["VehicleMileage"] = posted.ToString(CultureInfo.InvariantCulture);
        using var response = await PostCreateAsync(client, form, postedFields);
        var caseId = AssertCaseRedirect(response);
        await using var scope = factory.Services.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<PegasusDbContext>();
        var candidate = await context.WorkMileageCandidates.SingleAsync(item => item.WorkId == caseId && !item.PickOnly);
        Assert.Equal(expectedSource, candidate.SourceKind);
        Assert.Equal(expectedRank, candidate.Rank);
        Assert.Equal(expectedUnit, candidate.Unit);
        Assert.Equal(expectedDataSource, candidate.DataSourceKind);
        if (scenario == "multiple") Assert.Equal("PdfContent:selected.pdf", candidate.DataSourceLabel);
        Assert.Equal(posted, candidate.Value);
        var saved = await context.CaseDataFields.Where(item => item.WorkId == caseId).ToListAsync();
        Assert.Equal(posted.ToString(CultureInfo.InvariantCulture),
            CaseDataFieldValues.Accepted(saved, CaseDataFieldNames.VehicleMileage));
        if (printed.EndsWith("km", StringComparison.Ordinal) || scenario == "principal-unit")
            Assert.Equal("kilometres", CaseDataFieldValues.Accepted(saved, CaseDataFieldNames.VehicleMileageUnit));
        if (scenario == "principal-unit")
            Assert.Equal("principal_api", CaseDataFieldValues.AcceptedField(saved, CaseDataFieldNames.VehicleMileageUnit)?.SourceKind);
        if (scenario == "miles")
        {
            var pending = await context.WorkMileageDecisions.Where(item => item.CandidateId == candidate.Id)
                .OrderByDescending(item => item.Sequence).FirstAsync();
            Assert.Equal("NotCheckedYet", pending.CheckOutcome);
            var now = RecordedAtUtc.AddDays(1);
            var lookup = new VehicleLookupResult("AB12CDE", VehicleLookupOutcome.Current, "fixture", "1", "response",
                now, now, now, null,
                [new MotTestObservation(DateOnly.FromDateTime(now.UtcDateTime), "PASSED", null, 100000, VehicleMileageUnit.Miles)], null);
            await WorkMileageRejudge.ApplyAsync(context, caseId, caseId, saved, lookup, null, now, default);
            await context.SaveChangesAsync();
            var judged = await context.WorkMileageDecisions.Where(item => item.CandidateId == candidate.Id)
                .OrderByDescending(item => item.Sequence).FirstAsync();
            Assert.NotEqual("NotCheckedYet", judged.CheckOutcome);
            Assert.NotNull(judged.CheckVerdict);
        }
    }

    /// <summary>
    /// The Mileage source list's line reaches the server with every post; the
    /// server decides: the line the suggestion stands on keeps the document's
    /// figure, another line is a pick whose figure and unit are the reading's
    /// whatever the box holds untouched, and a typed box is staff's. Every
    /// offered reading the figure does not stand on is saved with the new
    /// Case as pick-only, and a pick names its reading.
    /// </summary>
    [Theory]
    [InlineData("kept", 0, null, "Document", 50921L, "Miles", "PdfContent:instruction.pdf")]
    [InlineData("picked", 1, null, "Staff", 80467L, "Kilometres", "PdfContent:report.pdf")]
    [InlineData("picked-box", 1, 80467L, "Staff", 80467L, "Kilometres", "PdfContent:report.pdf")]
    [InlineData("typed", 1, 12345L, "Staff", 12345L, "Miles", null)]
    public async Task TheServerDecidesWhetherTheMileageSourceIsAPick(
        string scenario, int reading, long? box, string expectedSource, long expectedValue, string expectedUnit,
        string? expectedLabel)
    {
        _ = scenario;
        using var factory = new IntakeWebApplicationFactory();
        using var client = IntakeWebDriver.CreateClient(factory);
        await SeedPrincipalAsync(factory.Services, PrincipalCode);
        var receipt = await StoreReceiptAsync(factory.Services, TwoReadings("80467 km"), TwoReadingsDraft());
        var form = await OpenCreateScreenAsync(client, receipt.Id);
        var posted = KeyedFields();
        posted["VehicleMileage"] = (box ?? 50921L).ToString(CultureInfo.InvariantCulture);
        posted["VehicleMileageReading"] = reading.ToString(CultureInfo.InvariantCulture);
        using var response = await PostCreateAsync(client, form, posted);
        var caseId = AssertCaseRedirect(response);
        await using var scope = factory.Services.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<PegasusDbContext>();
        var saved = await context.CaseDataFields.Where(item => item.WorkId == caseId).ToListAsync();
        Assert.Equal(expectedValue.ToString(CultureInfo.InvariantCulture),
            CaseDataFieldValues.Accepted(saved, CaseDataFieldNames.VehicleMileage));
        var candidate = await context.WorkMileageCandidates.SingleAsync(item => item.WorkId == caseId
            && item.SourceKind == expectedSource && !item.PickOnly);
        Assert.Equal(expectedValue, candidate.Value);
        var retained = await context.WorkMileageCandidates.Where(item => item.WorkId == caseId && item.PickOnly).ToListAsync();
        Assert.Equal(expectedSource == "Document" ? 1 : 2, retained.Count);
        Assert.Equal(retained.Count, retained.Select(item => item.Occurrence).Distinct(StringComparer.Ordinal).Count());
        if (expectedLabel is not null)
        {
            Assert.Equal(expectedLabel, candidate.DataSourceLabel);
            Assert.Equal(expectedUnit, candidate.Unit);
        }

        var pickOnly = await context.WorkMileageCandidates
            .Where(item => item.WorkId == caseId && item.PickOnly)
            .ToListAsync();
        Assert.Equal(
            reading == 0 ? "PdfContent:report.pdf" : "PdfContent:instruction.pdf;PdfContent:report.pdf",
            string.Join(';', pickOnly.Select(item => item.DataSourceLabel).Order(StringComparer.Ordinal)));
        Assert.Equal(
            expectedSource == "Staff" && expectedLabel is not null
                ? (Guid?)pickOnly.Single(item => item.DataSourceLabel == "PdfContent:report.pdf").Id
                : null,
            candidate.PickedCandidateId);

        // A pick is staff's choice over the reading's own provenance.
        var accepted = CaseDataFieldValues.AcceptedField(saved, CaseDataFieldNames.VehicleMileage);
        Assert.Equal(reading == 1 && box != 12345L, accepted?.ValueKind == CaseDataCodes.Confirmed
            && accepted.SourceKind == CaseDataCodes.IntakeEvidence);
    }

    /// <summary>
    /// A picked kilometre reading keeps its unit whatever word the document
    /// prints after it: the new Case's mileage, its unit, the staff row and
    /// the kept reading all say kilometres.
    /// </summary>
    [Theory]
    [InlineData("estimated", "47,000 km estimated")]
    [InlineData("extrapolated", "47,000 km Extrapolated")]
    [InlineData("researched", "47,000 km researched on the MOT website")]
    [InlineData("viewed", "47,000 km Viewed")]
    [InlineData("provided-by", "47,000 km Provided by the repairing garage")]
    public async Task APickedKilometreReadingKeepsItsUnitWhateverWordFollowsIt(string word, string printed)
    {
        _ = word;
        using var factory = new IntakeWebApplicationFactory();
        using var client = IntakeWebDriver.CreateClient(factory);
        await SeedPrincipalAsync(factory.Services, PrincipalCode);
        var receipt = await StoreReceiptAsync(factory.Services, TwoReadings(printed), TwoReadingsDraft());
        var form = await OpenCreateScreenAsync(client, receipt.Id);
        var posted = KeyedFields();
        posted["VehicleMileage"] = "50921";
        posted["VehicleMileageReading"] = "1";
        using var response = await PostCreateAsync(client, form, posted);
        var caseId = AssertCaseRedirect(response);
        await using var scope = factory.Services.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<PegasusDbContext>();
        var saved = await context.CaseDataFields.Where(item => item.WorkId == caseId).ToListAsync();

        Assert.Equal("47000", CaseDataFieldValues.Accepted(saved, CaseDataFieldNames.VehicleMileage));
        Assert.Equal("kilometres", CaseDataFieldValues.Accepted(saved, CaseDataFieldNames.VehicleMileageUnit));
        var staff = await context.WorkMileageCandidates.SingleAsync(item => item.WorkId == caseId
            && item.SourceKind == "Staff");
        Assert.Equal(nameof(VehicleMileageUnit.Kilometres), staff.Unit);
        var kept = await context.WorkMileageCandidates.SingleAsync(item => item.WorkId == caseId
            && item.PickOnly && item.DataSourceLabel == "PdfContent:report.pdf");
        Assert.Equal(nameof(VehicleMileageUnit.Kilometres), kept.Unit);
        Assert.Equal(kept.Id, staff.PickedCandidateId);
    }

    [Fact]
    public async Task AnAcceptanceWhosePickNoLongerNamesTheReadingIsRefused()
    {
        using var baseFactory = new IntakeWebApplicationFactory();
        using var factory = baseFactory.WithWebHostBuilder(builder =>
            builder.ConfigureServices(services =>
            {
                services.RemoveAll<IAllocateIntake>();
                services.AddScoped<IAllocateIntake>(provider => new StalePickAllocation(
                    provider.GetRequiredService<IDbContextFactory<PegasusDbContext>>(),
                    ActivatorUtilities.CreateInstance<AllocateIntake>(provider)));
            }));
        using var client = IntakeWebDriver.CreateClient(factory);
        await SeedPrincipalAsync(factory.Services, PrincipalCode);
        var receipt = await StoreReceiptAsync(factory.Services, TwoReadings("80467 km"), TwoReadingsDraft());
        var form = await OpenCreateScreenAsync(client, receipt.Id);
        var posted = KeyedFields();
        posted["VehicleMileage"] = "50921";
        posted["VehicleMileageReading"] = "1";
        using var response = await PostCreateAsync(client, form, posted);

        // The acceptance refuses the changed item: the allocation records a
        // conflict and returns to the Create screen, and no Case is made.
        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        Assert.Equal($"/Cases/Create?receiptId={receipt.Id:D}", response.Headers.Location?.OriginalString);
        Assert.Equal(0, await CountAsync(factory.Services, "Cases"));
        await using var scope = factory.Services.CreateAsyncScope();
        var updated = Assert.IsType<IntakeReceipt>(
            await scope.ServiceProvider.GetRequiredService<IIntakeReceiptQueries>()
                .GetAsync(receipt.Id, CancellationToken.None));
        Assert.Equal(IntakeAllocationFailureKind.ConcurrencyConflict, updated.AllocationState?.FailureKind);
    }

    /// <summary>
    /// Moves the picked place off the reading between the draft correction and
    /// the acceptance, as a writer that changed the readings would.
    /// </summary>
    private sealed class StalePickAllocation(
        IDbContextFactory<PegasusDbContext> contexts,
        IAllocateIntake inner) : IAllocateIntake
    {
        public Task<IntakeAllocationResult?> AttemptAutomaticAsync(
            IntakeReceipt receipt,
            Guid evaluationId,
            CancellationToken cancellationToken = default) =>
            inner.AttemptAutomaticAsync(receipt, evaluationId, cancellationToken);

        public async Task<IntakeAllocationResult> AttemptStaffCreateAsync(
            AcceptIntakeRequest request,
            CancellationToken cancellationToken = default)
        {
            await using (var context = await contexts.CreateDbContextAsync(cancellationToken))
            {
                var stored = await context.IntakeReceipts.SingleAsync(item => item.Id == request.ReceiptId, cancellationToken);
                var fields = EfIntakeReceiptStore.DeserializeFields(stored.FieldsJson);
                Assert.Contains(fields, field => field.PickedCandidate == 1);
                stored.FieldsJson = EfIntakeReceiptStore.SerializeFields(fields
                    .Select(field => field.PickedCandidate is null ? field : field with { PickedCandidate = 9 })
                    .ToArray());
                await context.SaveChangesAsync(cancellationToken);
            }

            return await inner.AttemptStaffCreateAsync(request, cancellationToken);
        }

        public Task<IntakeAllocationResult> RetryAsync(
            RetryIntakeAllocationRequest request,
            CancellationToken cancellationToken = default) =>
            inner.RetryAsync(request, cancellationToken);
    }

    [Fact]
    public async Task AMileageReadingTheListDoesNotOfferIsRefused()
    {
        using var factory = new IntakeWebApplicationFactory();
        using var client = IntakeWebDriver.CreateClient(factory);
        await SeedPrincipalAsync(factory.Services, PrincipalCode);
        var receipt = await StoreReceiptAsync(factory.Services, TwoReadings("0 miles"), TwoReadingsDraft());
        var form = await OpenCreateScreenAsync(client, receipt.Id);
        var posted = KeyedFields();
        posted["VehicleMileage"] = "50921";
        posted["VehicleMileageReading"] = "1";
        using var response = await PostCreateAsync(client, form, posted);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains("This item changed while you were working.", await response.Content.ReadAsStringAsync(),
            StringComparison.Ordinal);
    }

    private static InstructionReviewField[] TwoReadings(string second) =>
    [
        new("Vehicle mileage", "50921 Miles",
            [new("50921 Miles", IntakeEvidenceSource.PdfContent, "instruction.pdf"),
                new(second, IntakeEvidenceSource.PdfContent, "report.pdf")], false, false)
    ];

    private static InstructionDraft TwoReadingsDraft() =>
        new(PrincipalCode, "Hand Keyed Claimant", "HK-2031-001", "AB12CDE",
            "Example Make", "Example Model", 50921, "Keyed circumstances from the retained document.",
            new DateOnly(2031, 3, 4), null);

    [Theory]
    [InlineData("text-match", "50921", 50921L)]
    [InlineData("number-match", "50,921", 50921L)]
    [InlineData("different", "50921", 50922L)]
    public async Task EnteringMileageIntoAConflictingBlankIsAlwaysStaff(
        string scenario, string firstReading, long typed)
    {
        _ = scenario;
        using var factory = new IntakeWebApplicationFactory();
        using var client = IntakeWebDriver.CreateClient(factory);
        await SeedPrincipalAsync(factory.Services, PrincipalCode);
        var draft = new InstructionDraft(PrincipalCode, "Hand Keyed Claimant", "HK-2031-001", "AB12CDE",
            "Example Make", "Example Model", null, "Circumstances", new DateOnly(2031, 3, 4), null);
        var receipt = await StoreReceiptAsync(factory.Services,
            [new("Vehicle mileage", null,
                [new(firstReading, IntakeEvidenceSource.PdfContent, "instruction.pdf"),
                 new("60000", IntakeEvidenceSource.EmailBody, "email")], false, true)], draft);
        var form = await OpenCreateScreenAsync(client, receipt.Id);
        var posted = KeyedFields();
        posted["VehicleMileage"] = typed.ToString(CultureInfo.InvariantCulture);
        using var response = await PostCreateAsync(client, form, posted);
        var caseId = AssertCaseRedirect(response);
        await using var scope = factory.Services.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<PegasusDbContext>();
        var candidate = await context.WorkMileageCandidates.SingleAsync(item => item.WorkId == caseId && !item.PickOnly);
        Assert.Equal("Staff", candidate.SourceKind);
        Assert.Equal(1, candidate.Rank);
        Assert.Equal(typed, candidate.Value);
        Assert.Equal("Miles", candidate.Unit);
    }

    /// <summary>
    /// The create screen offers each mileage reading found in the e-mail and
    /// its attachments, Custom first (operator, 7 December 2026): one line per
    /// document and figure, named by the document's own file name. A reading
    /// with "Viewed" after it is a reading; a figure the document marks
    /// estimated carries that word; a figure staff typed, a zero and other
    /// words are not offered. The same figure in another unit, or in another
    /// document of the same name, is its own line.
    /// </summary>
    [Fact]
    public async Task TheCreateScreenListsTheMileageReadingsFound()
    {
        using var factory = new IntakeWebApplicationFactory();
        using var client = IntakeWebDriver.CreateClient(factory);
        await SeedPrincipalAsync(factory.Services, PrincipalCode);
        var (readings, assets) = MileageReadingsFound();
        var draft = new InstructionDraft(PrincipalCode, "Hand Keyed Claimant", "HK-2031-001", "AB12CDE",
            "Example Make", "Example Model", 50921, "Circumstances", new DateOnly(2031, 3, 4), null);

        var agreed = await StoreReceiptAsync(factory.Services,
            [new("Vehicle mileage", "50921 Miles", readings, false, false)], draft, assets);
        var text = WebUtility.HtmlDecode((await OpenCreateScreenAsync(client, agreed.Id)).Html);

        Assert.Contains("<label for=\"draft-vehicle-mileage-source\">Mileage source</label>", text, StringComparison.Ordinal);
        Assert.Matches(
            "<select id=\"draft-vehicle-mileage-source\" name=\"VehicleMileageReading\" data-mileage-reading-list data-mileage-box=\"draft-vehicle-mileage\">\\s*"
            + "<option value=\"\">Custom</option>\\s*"
            + "<option value=\"0\" data-value=\"50921\" selected=\"selected\">Extracted · Instruction.pdf · 50,921 miles</option>\\s*"
            + "<option value=\"1\" data-value=\"48000\">Extracted · Report.pdf · 48,000 kilometres</option>\\s*"
            + "<option value=\"5\" data-value=\"51000\">Extracted · 51,000 miles</option>\\s*"
            + "<option value=\"6\" data-value=\"47000\">Extracted · Survey.pdf · 47,000 miles · estimated</option>\\s*"
            + "<option value=\"7\" data-value=\"46000\">Extracted · Check.pdf · 46,000 miles</option>\\s*"
            + "<option value=\"9\" data-value=\"48000\">Extracted · Report.pdf · 48,000 miles</option>\\s*"
            + "<option value=\"10\" data-value=\"52000\">Extracted · Report, page 2.pdf · 52,000 miles</option>\\s*"
            + "<option value=\"11\" data-value=\"48000\">Extracted · Report.pdf · 48,000 kilometres</option>\\s*"
            + "</select>",
            text);
        Assert.DoesNotContain("name=\"VehicleMileageReadingOpened\"", text, StringComparison.Ordinal);

        // Each receipt stores assets of its own, named as the first's.
        var disagreed = await StoreReceiptAsync(factory.Services,
            [new("Vehicle mileage", null, readings, false, true)], draft with { VehicleMileage = null },
            MileageReadingsFound().Assets);
        var blank = WebUtility.HtmlDecode((await OpenCreateScreenAsync(client, disagreed.Id)).Html);

        Assert.Contains("<option value=\"\" selected=\"selected\">Custom</option>", blank, StringComparison.Ordinal);
        Assert.Contains("<option value=\"0\" data-value=\"50921\">Extracted · Instruction.pdf · 50,921 miles</option>", blank, StringComparison.Ordinal);

        // A draft whose mileage was cleared opens on Custom, though the
        // receipt's suggestion still names a reading.
        var cleared = await StoreReceiptAsync(factory.Services,
            [new("Vehicle mileage", "50921 Miles", readings, false, false)], draft with { VehicleMileage = null },
            MileageReadingsFound().Assets);
        var clearedHtml = WebUtility.HtmlDecode((await OpenCreateScreenAsync(client, cleared.Id)).Html);

        Assert.Contains("<option value=\"\" selected=\"selected\">Custom</option>", clearedHtml, StringComparison.Ordinal);
    }

    /// <summary>
    /// A post the screen refuses shows the list as it was posted: Custom stays
    /// Custom though the box opened on a document's reading, and a picked
    /// reading stays picked.
    /// </summary>
    [Theory]
    [InlineData("custom", "", "12345")]
    [InlineData("picked", "1", "48000")]
    public async Task ARefusedPostKeepsTheMileageSourceItSent(string scenario, string posted, string figure)
    {
        using var factory = new IntakeWebApplicationFactory();
        using var client = IntakeWebDriver.CreateClient(factory);
        await SeedPrincipalAsync(factory.Services, PrincipalCode);
        var (readings, assets) = MileageReadingsFound();
        var draft = new InstructionDraft(PrincipalCode, "Hand Keyed Claimant", "HK-2031-001", "AB12CDE",
            "Example Make", "Example Model", 50921, "Circumstances", new DateOnly(2031, 3, 4), null);
        var receipt = await StoreReceiptAsync(factory.Services,
            [new("Vehicle mileage", "50921 Miles", readings, false, false)], draft, assets);
        var form = await OpenCreateScreenAsync(client, receipt.Id);
        var fields = KeyedFields();
        fields["PrincipalCode"] = string.Empty;
        fields["VehicleMileage"] = figure;
        fields["VehicleMileageReading"] = posted;

        using var response = await PostCreateAsync(client, form, fields);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var text = WebUtility.HtmlDecode(await response.Content.ReadAsStringAsync());
        if (scenario == "custom")
        {
            Assert.Contains("<option value=\"\" selected=\"selected\">Custom</option>", text, StringComparison.Ordinal);
            Assert.Contains("<option value=\"0\" data-value=\"50921\">Extracted", text, StringComparison.Ordinal);
        }
        else
        {
            Assert.Contains("<option value=\"\">Custom</option>", text, StringComparison.Ordinal);
            Assert.Contains("<option value=\"1\" data-value=\"48000\" selected=\"selected\">Extracted", text, StringComparison.Ordinal);
        }
    }

    /// <summary>
    /// The mileage readings of one e-mail and its attachments, with the
    /// receipt's assets that name their documents: two attachments both named
    /// Report.pdf, and one whose name contains ", page ".
    /// </summary>
    private static (IReadOnlyList<InstructionFieldCandidate> Readings, IReadOnlyList<IntakeAssetRecord> Assets) MileageReadingsFound()
    {
        const string mail = "uploaded mail.eml";
        string[] files = ["Instruction.pdf", "Report.pdf", "Old.pdf", "Survey.pdf", "Check.pdf", "Quote.pdf", "Report, page 2.pdf", "Report.pdf"];
        IntakeAssetRecord[] assets = files.Select((file, index) => new IntakeAssetRecord(
            Guid.NewGuid(), $"{mail}, attachment {index + 1}: {file}", file, "application/pdf",
            IntakeAssetKind.Attachment, IntakeAssetDisposition.Attachment, 1024,
            Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"{index}:{file}"))),
            $"test-attachment-{index + 1}", null, null, null, null)).ToArray();
        string Page(int attachment, int page) => $"{assets[attachment - 1].SourceLabel}, page {page}";
        IReadOnlyList<InstructionFieldCandidate> readings =
        [
            new("50921 Miles", IntakeEvidenceSource.PdfContent, Page(1, 1)),
            new("48,000 km", IntakeEvidenceSource.PdfContent, Page(2, 3)),
            new("50,921 miles", IntakeEvidenceSource.PdfContent, Page(1, 2)),
            new("60000", IntakeEvidenceSource.StaffCorrection, "staff"),
            new("0", IntakeEvidenceSource.PdfContent, Page(3, 1)),
            new("51000", IntakeEvidenceSource.EmailBody, mail + ", message body"),
            new("47,000 miles estimated", IntakeEvidenceSource.PdfContent, Page(4, 1)),
            new("46,000 Viewed", IntakeEvidenceSource.PdfContent, Page(5, 1)),
            new("45,000 approx", IntakeEvidenceSource.PdfContent, Page(6, 1)),
            new("48,000 miles", IntakeEvidenceSource.PdfContent, Page(2, 4)),
            new("52,000", IntakeEvidenceSource.PdfContent, Page(7, 1)),
            new("48,000 km", IntakeEvidenceSource.PdfContent, Page(8, 1))
        ];
        return (readings, assets);
    }

    [Theory]
    [InlineData("cleared-text-match", "50921", 50921L, false)]
    [InlineData("cleared-number-match", "50,921", 50921L, false)]
    [InlineData("cleared-different", "50921", 50922L, false)]
    [InlineData("unreadable", "not recorded", 50921L, true)]
    public async Task NonconflictingBlankWithRetainedCandidateBecomesStaff(
        string scenario, string candidateText, long typed, bool suggested)
    {
        _ = scenario;
        using var factory = new IntakeWebApplicationFactory();
        using var client = IntakeWebDriver.CreateClient(factory);
        await SeedPrincipalAsync(factory.Services, PrincipalCode);
        var draft = new InstructionDraft(PrincipalCode, "Hand Keyed Claimant", "HK-2031-001", "AB12CDE",
            "Example Make", "Example Model", suggested ? null : 50921, "Circumstances", new DateOnly(2031, 3, 4), null);
        var receipt = await StoreReceiptAsync(factory.Services,
            [new("Vehicle mileage", candidateText,
                [new(candidateText, IntakeEvidenceSource.PdfContent, "instruction.pdf")], false, false)], draft);
        if (!suggested)
        {
            await using var correctionScope = factory.Services.CreateAsyncScope();
            await correctionScope.ServiceProvider.GetRequiredService<IIntakeMutationStore>().ResolveAsync(
                new(receipt.Id, receipt.Version, StaffActor, "clear-intake-draft", "Clear the extracted mileage",
                    IntakeResolutionKind.CorrectDraft, draft with { VehicleMileage = null }), RecordedAtUtc, default);
        }
        var form = await OpenCreateScreenAsync(client, receipt.Id);
        var posted = KeyedFields();
        posted["VehicleMileage"] = typed.ToString(CultureInfo.InvariantCulture);
        using var response = await PostCreateAsync(client, form, posted);
        var caseId = AssertCaseRedirect(response);
        await using var scope = factory.Services.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<PegasusDbContext>();
        var candidate = await context.WorkMileageCandidates.SingleAsync(item => item.WorkId == caseId && !item.PickOnly);
        Assert.Equal("Staff", candidate.SourceKind);
        Assert.Equal(1, candidate.Rank);
        Assert.Equal(typed, candidate.Value);
    }

    [Fact]
    public async Task ClearingIntakeMileageDoesNotCreateAStaffClear()
    {
        using var factory = new IntakeWebApplicationFactory();
        using var client = IntakeWebDriver.CreateClient(factory);
        await SeedPrincipalAsync(factory.Services, PrincipalCode);
        var draft = new InstructionDraft(PrincipalCode, "Hand Keyed Claimant", "HK-2031-001", "AB12CDE",
            "Example Make", "Example Model", 50921, "Circumstances", new DateOnly(2031, 3, 4), null);
        var receipt = await StoreReceiptAsync(factory.Services,
            [new("Vehicle mileage", "50921 Miles", [new("50921 Miles", IntakeEvidenceSource.PdfContent, "instruction.pdf")], false, false)], draft);
        var form = await OpenCreateScreenAsync(client, receipt.Id);
        var posted = KeyedFields();
        posted["VehicleMileage"] = string.Empty;
        using var response = await PostCreateAsync(client, form, posted);
        var caseId = AssertCaseRedirect(response);
        await using var scope = factory.Services.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<PegasusDbContext>();
        var fields = await context.CaseDataFields.Where(item => item.WorkId == caseId).ToListAsync();
        Assert.Null(CaseDataFieldValues.Accepted(fields, CaseDataFieldNames.VehicleMileage));
        // The reading the screen listed is kept to be picked later; nothing
        // else is recorded for the cleared box.
        Assert.Empty(await context.WorkMileageCandidates.Where(item => item.WorkId == caseId && !item.PickOnly).ToListAsync());
        var empty = await context.WorkMileageEmptyStates.SingleAsync(item => item.WorkId == caseId);
        Assert.Equal("NoCandidate", empty.Reason);
        Assert.True(await WorkMileageWriter.OfferAsync(context, caseId, caseId, fields,
            new WorkMileageOffer(MileageCandidateSource.Document, 60000, VehicleMileageUnit.Miles,
                CaseDataCodes.IntakeEvidence, "later-document", "later report", "reader", 1,
                RecordedAtUtc.AddDays(1), "AB12CDE"), default));
        await context.SaveChangesAsync();
        Assert.Equal("60000", CaseDataFieldValues.Accepted(fields, CaseDataFieldNames.VehicleMileage));
    }

    [Fact]
    public async Task AutomationIntakeAcceptKeepsUnchangedMileageAndItsPrintedUnit()
    {
        using var factory = new IntakeWebApplicationFactory(TimeProvider.System);
        using var mcpFactory = AutomationMcpTestSupport.WithAutomationMcp(factory);
        await SeedPrincipalAsync(mcpFactory.Services, PrincipalCode);
        var draft = new InstructionDraft(PrincipalCode, "Hand Keyed Claimant", "HK-2031-001", "AB12CDE",
            "Example Make", "Example Model", 80467, "Circumstances", new DateOnly(2031, 3, 4), null);
        var receipt = await StoreReceiptAsync(mcpFactory.Services,
            [new("Vehicle mileage", "80467 km", [new("80467 km", IntakeEvidenceSource.PdfContent, "instruction.pdf")], false, false)], draft);
        using var client = mcpFactory.CreateClient();
        var token = await AutomationMcpTestSupport.RequestTokenAsync(client, "automation.intake");
        using var get = await AutomationMcpTestSupport.PostMcpAsync(client, token,
            AutomationMcpTestSupport.ToolCallPayload(1, "pegasus_intake_get", new { receiptId = receipt.Id }));
        var detail = await AutomationMcpTestSupport.ReadStructuredContentAsync(get);
        var version = detail.GetProperty("version").GetInt64();
        using var response = await AutomationMcpTestSupport.PostMcpAsync(client, token,
            AutomationMcpTestSupport.ToolCallPayload(2, "pegasus_intake_action", new
            {
                receiptId = receipt.Id, action = "accept", expectedReceiptVersion = version,
                vehicleMileage = 80467L, operationKey = "mcp:intake-unchanged-mileage"
            }));
        var accepted = await AutomationMcpTestSupport.ReadStructuredContentAsync(response);
        Assert.Equal("Succeeded", accepted.GetProperty("allocationStatus").GetString());
        var caseId = accepted.GetProperty("caseId").GetGuid();
        await using var scope = mcpFactory.Services.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<PegasusDbContext>();
        var candidate = await context.WorkMileageCandidates.SingleAsync(item => item.WorkId == caseId && !item.PickOnly);
        Assert.Equal("Document", candidate.SourceKind);
        Assert.Equal(2, candidate.Rank);
        Assert.Equal("Kilometres", candidate.Unit);
    }

    [Fact]
    public async Task ManualCreationRefusesTheRetiredNameAndNumberEvenWithAnAcceptedKey()
    {
        using var factory = new IntakeWebApplicationFactory();
        using var client = IntakeWebDriver.CreateClient(factory);
        await SeedPrincipalAsync(factory.Services, PrincipalCode);

        var form = await OpenManualCaseScreenAsync(client);
        Assert.DoesNotContain("InspectionAndAudit", form.Html, StringComparison.Ordinal);
        var fields = KeyedFields();
        fields["VehicleMileageUnit"] = "miles";
        using var first = await PostCreateAsync(client, form, fields);
        var caseId = AssertCaseRedirect(first);

        foreach (var retired in new[] { "InspectionAndAudit", "2" })
        {
            fields["CaseType"] = retired;
            using var refused = await PostCreateAsync(client, form, fields);
            Assert.Equal(HttpStatusCode.OK, refused.StatusCode);
        }

        fields["CaseType"] = nameof(CaseType.Inspection);
        using var replay = await PostCreateAsync(client, form, fields);
        Assert.Equal(caseId, AssertCaseRedirect(replay));
        Assert.Equal(1, await CountAsync(factory.Services, "Cases"));
    }

    [Fact]
    public async Task ManualCreateMakesAReceiptlessCaseWithStaffConfirmedFacts()
    {
        using var factory = new IntakeWebApplicationFactory();
        using var client = IntakeWebDriver.CreateClient(factory);
        await SeedPrincipalAsync(factory.Services, PrincipalCode);

        var form = await OpenManualCaseScreenAsync(client);
        Assert.DoesNotContain("name=\"InstructionDate\"", form.Html, StringComparison.Ordinal);
        var fields = KeyedFields();
        fields["VehicleMileage"] = string.Empty;
        fields["VehicleMileageUnit"] = "miles";
        using var response = await PostCreateAsync(client, form, fields);
        var caseId = AssertCaseRedirect(response);

        await using var scope = factory.Services.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<PegasusDbContext>();
        var created = await context.Cases.SingleAsync(item => item.Id == caseId);
        var snapshot = await context.CaseDataSnapshots
            .Include(item => item.Fields)
            .SingleAsync(item => item.WorkId == caseId);

        Assert.Null(created.OriginIntakeReceiptId);
        Assert.Null(snapshot.OriginIntakeReceiptId);
        Assert.Null(snapshot.OriginSourceHash);
        Assert.Contains(snapshot.Fields, item => item.FieldName == CaseDataFieldNames.ClaimantName
            && item.ValueKind == CaseDataCodes.Confirmed
            && item.SourceKind == CaseDataCodes.StaffCorrection);
        Assert.DoesNotContain(snapshot.Fields, item => item.FieldName == "instruction_date");
        var caseData = await scope.ServiceProvider.GetRequiredService<ICaseDataQueries>()
            .GetAsync(caseId, CaseWorkSelector.Current, CancellationToken.None);
        Assert.Equal(CaseDataPolicy.ReceivedDate(null, created.CreatedAtUtc), caseData!.Instruction.ReceivedDate);
        Assert.Equal(new DateOnly(2031, 3, 20), caseData.Inspection.InspectionDate.Confirmed?.Value);
        Assert.Null(caseData.Inspection.InspectionDate.Fact);
        Assert.Equal(0, await CountAsync(factory.Services, "CaseIntakeLinks"));
    }

    [Fact]
    public async Task ManualCustodyHoldsTheCaseWhileItConfirms()
    {
        var collision = new CustodyConfirmationCollision();
        using var factory = new IntakeWebApplicationFactory("Development", true, saveChangesInterceptor: collision);
        using var client = IntakeWebDriver.CreateClient(factory);
        await SeedPrincipalAsync(factory.Services, PrincipalCode);
        var form = await OpenManualCaseScreenAsync(client);
        var fields = KeyedFields();
        fields["VehicleMileageUnit"] = "miles";
        using var response = await PostCreateAsync(client, form, fields);
        var caseId = AssertCaseRedirect(response);
        Guid workId;
        long version;
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<PegasusDbContext>();
            workId = await db.ExternalWorkItems.Where(item => item.CaseId == caseId
                && item.Kind == ExternalWorkKinds.CreateCaseCustody).Select(item => item.Id).SingleAsync();
            version = await db.CaseWorkflows.Where(item => item.CaseId == caseId)
                .Select(item => item.Version).SingleAsync();
        }
        collision.Armed = true;
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<IProcessQueuedCustody>()
                .ExecuteAsync(workId, CancellationToken.None);
        }
        Assert.True(collision.Refused);
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<PegasusDbContext>();
            var created = await db.Cases.AsNoTracking().SingleAsync(item => item.Id == caseId);
            var work = await db.ExternalWorkItems.AsNoTracking().SingleAsync(item => item.Id == workId);
            var workflow = await db.CaseWorkflows.AsNoTracking().SingleAsync(item => item.CaseId == caseId);
            Assert.Equal("confirmed", created.CustodyState);
            Assert.False(string.IsNullOrWhiteSpace(created.CustodyRootRemoteId));
            Assert.Equal("completed", work.State);
            Assert.Equal(version + 1, workflow.Version);
            Assert.Equal(1, await db.CaseHistory.CountAsync(item => item.CaseId == caseId
                && item.EventType == "manual_case_folder_created"));
            Assert.False(await db.CaseHistory.AnyAsync(item => item.CaseId == caseId
                && item.EventType == "custody_failed"));
        }
    }

    private sealed class CustodyConfirmationCollision : SaveChangesInterceptor
    {
        public bool Armed { get; set; }
        public bool Refused { get; private set; }

        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData, InterceptionResult<int> result,
            CancellationToken cancellationToken = default)
        {
            var context = eventData.Context;
            var history = context?.ChangeTracker.Entries<CaseHistoryEntity>()
                .FirstOrDefault(entry => entry.State == EntityState.Added
                    && entry.Entity.EventType == "manual_case_folder_created");
            if (Armed && context is not null && history is not null)
            {
                Armed = false;
                await using var connection = new SqlConnection(context.Database.GetConnectionString());
                await connection.OpenAsync(cancellationToken);
                await using var command = connection.CreateCommand();
                command.CommandText = "SET LOCK_TIMEOUT 0; UPDATE CaseWorkflows SET Version = Version + 1, ConcurrencyToken = NEWID() WHERE CaseId = @caseId";
                command.Parameters.AddWithValue("@caseId", history.Entity.CaseId);
                try
                {
                    await command.ExecuteNonQueryAsync(cancellationToken);
                }
                catch (SqlException exception) when (exception.Number == 1222)
                {
                    Refused = true;
                }
            }
            return result;
        }
    }

    /// <summary>
    /// With no date typed, a Case entered by hand takes the date it was
    /// received, which is the day it was created.
    /// </summary>
    [Fact]
    public async Task ManualCreateWithNoInspectionDateTakesTheDayItWasReceived()
    {
        using var factory = new IntakeWebApplicationFactory();
        using var client = IntakeWebDriver.CreateClient(factory);
        await SeedPrincipalAsync(factory.Services, PrincipalCode);

        var form = await OpenManualCaseScreenAsync(client);
        var fields = KeyedFields();
        fields["InspectionDate"] = string.Empty;
        fields["VehicleMileageUnit"] = "miles";
        using var response = await PostCreateAsync(client, form, fields);
        var caseId = AssertCaseRedirect(response);

        await using var scope = factory.Services.CreateAsyncScope();
        var caseData = await scope.ServiceProvider.GetRequiredService<ICaseDataQueries>()
            .GetAsync(caseId, CaseWorkSelector.Current, CancellationToken.None);
        var inspectionDate = caseData!.Inspection.InspectionDate.Fact;
        Assert.Equal(caseData.Instruction.ReceivedDate, inspectionDate?.Value);
        Assert.Equal(CaseDataSourceKind.CaseAcceptance, inspectionDate!.Source.Kind);
        Assert.Null(caseData.Inspection.InspectionDate.Confirmed);
        Assert.Null(caseData.Inspection.Deadline.Current);
    }

    /// <summary>
    /// The manual Case type list offers Triage: a Triage Case asks only for its
    /// Principal and the registration, takes the Case sequence, and opens on
    /// its own Case record.
    /// </summary>
    [Fact]
    public async Task ManualCreateOpensATriageCaseFromThePrincipalAndRegistrationAlone()
    {
        using var factory = new IntakeWebApplicationFactory();
        using var client = IntakeWebDriver.CreateClient(factory);
        await SeedPrincipalAsync(factory.Services, PrincipalCode);

        var form = await OpenManualCaseScreenAsync(client);
        Assert.Contains($"<option value=\"{CaseType.Triage}\">Triage</option>", form.Html, StringComparison.Ordinal);
        using var response = await PostCreateAsync(client, form, new()
        {
            ["PrincipalCode"] = PrincipalCode,
            ["CaseType"] = CaseType.Triage.ToString(),
            ["VehicleRegistration"] = "AB12 CDE"
        });
        var caseId = AssertCaseRedirect(response);

        await using var scope = factory.Services.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<PegasusDbContext>();
        var created = await context.Cases.AsNoTracking().SingleAsync(item => item.Id == caseId);
        Assert.Equal(CaseTypeCodes.Triage, created.Type);
        Assert.Equal($"t.{PrincipalCode}31001", created.Reference);
        Assert.Null(created.InitialState);
        Assert.False(await context.CaseWorkflows.AnyAsync(item => item.CaseId == caseId));
        Assert.False(await context.CaseDataSnapshots.AnyAsync(item => item.WorkId == caseId));
        var triage = await context.Triage.AsNoTracking().SingleAsync(item => item.CaseId == caseId);
        Assert.Equal("AB12CDE", triage.NormalizedVehicleRegistration);
        Assert.Null(triage.OriginReceiptId);

        using var record = await client.GetAsync($"/Cases/{caseId:D}");
        Assert.Equal(HttpStatusCode.OK, record.StatusCode);
        Assert.Contains($"t.{PrincipalCode}31001", await record.Content.ReadAsStringAsync(), StringComparison.Ordinal);
    }

    /// <summary>
    /// A one-off Case for a private customer: the form offers the
    /// Private customer tick and a Claimant address; ticked, no Principal code
    /// or claim number is needed, the Case belongs to the standing PRIVATE
    /// record, is complete without a claim number and is referenced by its
    /// registration; a later one-off for the same vehicle is <c>.2</c>.
    /// </summary>
    [Fact]
    public async Task ManualCreateMakesAOneOffForAPrivateCustomerReferencedByItsRegistration()
    {
        using var factory = new IntakeWebApplicationFactory();
        using var client = IntakeWebDriver.CreateClient(factory);

        var form = await OpenManualCaseScreenAsync(client);
        Assert.Contains("name=\"IsPrivateCustomer\"", form.Html, StringComparison.Ordinal);
        Assert.Contains("data-manual-private-customer", form.Html, StringComparison.Ordinal);
        Assert.Contains("name=\"ClaimantAddress\"", form.Html, StringComparison.Ordinal);
        Assert.Contains("<span>Private customer</span>", form.Html, StringComparison.Ordinal);

        var fields = KeyedFields();
        fields.Remove("PrincipalCode");
        fields.Remove("ClaimNumber");
        fields["IsPrivateCustomer"] = "true";
        fields["ClaimantName"] = "Pat Private";
        fields["ClaimantAddress"] = "1 Private Lane\r\nExampleton EX1 2AB";
        fields["VehicleRegistration"] = "pv12 ate";
        fields["VehicleMileageUnit"] = "miles";
        using var response = await PostCreateAsync(client, form, fields);
        var caseId = AssertCaseRedirect(response);

        await using var scope = factory.Services.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<PegasusDbContext>();
        var created = await context.Cases.AsNoTracking()
            .Include(item => item.Principal)
            .SingleAsync(item => item.Id == caseId);
        Assert.Equal("PV12ATE", created.Reference);
        Assert.Equal("PRIVATE", created.Principal.Code);
        Assert.Equal(CaseTypeCodes.ToCode(CaseType.Inspection), created.Type);
        Assert.True(created.InstructionComplete);
        var snapshot = await context.CaseDataSnapshots.AsNoTracking()
            .Include(item => item.Fields)
            .SingleAsync(item => item.WorkId == caseId);
        var address = Assert.Single(snapshot.Fields, item => item.FieldName == CaseDataFieldNames.ClaimantAddress);
        Assert.Equal(CaseDataCodes.Confirmed, address.ValueKind);
        Assert.StartsWith("1 Private Lane", address.Value, StringComparison.Ordinal);
        Assert.DoesNotContain(snapshot.Fields, item => item.FieldName == CaseDataFieldNames.ClaimNumber);

        using var record = await client.GetAsync($"/Cases/{caseId:D}");
        Assert.Equal(HttpStatusCode.OK, record.StatusCode);
        Assert.Contains("PV12ATE", await record.Content.ReadAsStringAsync(), StringComparison.Ordinal);

        // A later one-off for the same vehicle.
        var secondForm = await OpenManualCaseScreenAsync(client);
        using var secondResponse = await PostCreateAsync(client, secondForm, fields);
        var secondCaseId = AssertCaseRedirect(secondResponse);
        Assert.Equal(
            "PV12ATE.2",
            await context.Cases.AsNoTracking()
                .Where(item => item.Id == secondCaseId)
                .Select(item => item.Reference)
                .SingleAsync());
        Assert.Equal(2, await context.Cases.CountAsync(item => item.Principal.Code == "PRIVATE"));
    }

    [Fact]
    public async Task NextActionAdvancesOneFieldPerSaveThenAsksForImages()
    {
        using var factory = new IntakeWebApplicationFactory();
        using var client = IntakeWebDriver.CreateClient(factory);
        await SeedPrincipalAsync(factory.Services, PrincipalCode);
        var form = await OpenManualCaseScreenAsync(client);
        var fields = KeyedFields();
        fields.Remove("ClaimantName");
        fields.Remove("ClaimNumber");
        fields.Remove("DateOfIncident");
        fields["VehicleMileageUnit"] = "miles";
        using var response = await PostCreateAsync(client, form, fields);
        var caseId = AssertCaseRedirect(response);
        await using var scope = factory.Services.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<PegasusDbContext>();
        var steps = new (string Name, string Section, string? Field)[]
        {
            ("Claimant name", "claim", CaseDataFieldNames.ClaimantName),
            ("Claim reference", "overview", CaseDataFieldNames.ClaimNumber),
            ("Incident date", "overview", CaseDataFieldNames.IncidentDate),
            ("Images", "overview", null)
        };

        for (var index = 0; index < steps.Length; index++)
        {
            var html = await IntakeWebDriver.GetHtmlAsync(client, $"/Cases/{caseId:D}");
            var start = html.IndexOf("data-next-step data-case-requirement", StringComparison.Ordinal);
            var next = html[start..html.IndexOf("</div>", start, StringComparison.Ordinal)];
            var cardStart = html.IndexOf("data-report-not-ready", StringComparison.Ordinal);
            var card = html[cardStart..html.IndexOf("</section>", cardStart, StringComparison.Ordinal)];
            Assert.Contains($"<strong data-next-label>{steps[index].Name} missing</strong>", next, StringComparison.Ordinal);
            Assert.Contains($"data-section-jump=\"{steps[index].Section}\"", next, StringComparison.Ordinal);
            if (steps[index].Field is { } field)
            {
                Assert.Contains($"data-section-field=\"{field}\"", next, StringComparison.Ordinal);
            }
            foreach (var item in steps.Skip(index))
            {
                Assert.Contains($">{item.Name} missing</a>", card, StringComparison.Ordinal);
                if (item.Field is { } key)
                {
                    var marker = $"data-section-field=\"{key}\"";
                    Assert.Contains(marker, card, StringComparison.Ordinal);
                    Assert.Equal(card.IndexOf(marker, StringComparison.Ordinal), card.LastIndexOf(marker, StringComparison.Ordinal));
                }
            }
            foreach (var item in steps.Skip(index + 1))
            {
                Assert.DoesNotContain(item.Name + " missing", next, StringComparison.Ordinal);
            }
            if (index == steps.Length - 1) break;

            var version = await context.CaseWorkflows.AsNoTracking()
                .Where(item => item.CaseId == caseId).Select(item => item.Version).SingleAsync();
            var lease = await scope.ServiceProvider.GetRequiredService<CaseEditLeases>().ClaimAsync(
                new(caseId, version, StaffActor, Guid.NewGuid().ToString("N")) { TakeOver = true },
                CancellationToken.None);
            await scope.ServiceProvider.GetRequiredService<ICaseWorkspaceStore>().SaveAsync(
                new SaveCaseWorkspaceRequest(caseId, lease.Version, StaffActor, $"supply-field-{index}", null, lease.Token)
                {
                    Overview = new("Jane Example", null, null, index >= 1 ? "HK-2031-001" : null,
                        index >= 2 ? new DateOnly(2031, 3, 4) : null, fields["AccidentCircumstances"], null, null, null)
                }, CancellationToken.None);
        }
    }

    /// <summary>
    /// A Case created without every required instruction item names the ones
    /// missing, and saving the last one clears the blocker at once (docs/product/cases.md;
    /// operator, 2 November 2026). Clearing an item afterwards does not block
    /// the Case again. Before this, the instruction stayed incomplete for good.
    /// </summary>
    [Fact]
    public async Task ManualCaseInstructionClearsWhenItsLastRequiredItemIsSaved()
    {
        using var factory = new IntakeWebApplicationFactory();
        using var client = IntakeWebDriver.CreateClient(factory);

        var form = await OpenManualCaseScreenAsync(client);
        var fields = KeyedFields();
        fields.Remove("PrincipalCode");
        fields.Remove("ClaimNumber");
        fields.Remove("DateOfIncident");
        fields["IsPrivateCustomer"] = "true";
        fields["ClaimantName"] = "Pat Private";
        fields["VehicleRegistration"] = "PV12ATE";
        fields["VehicleMileageUnit"] = "miles";
        using var response = await PostCreateAsync(client, form, fields);
        var caseId = AssertCaseRedirect(response);

        await using var scope = factory.Services.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<PegasusDbContext>();
        Assert.False(await context.Cases.AsNoTracking()
            .Where(item => item.Id == caseId)
            .Select(item => item.InstructionComplete)
            .SingleAsync());
        using (var record = await client.GetAsync($"/Cases/{caseId:D}"))
        {
            var html = await record.Content.ReadAsStringAsync();
            Assert.Matches("data-section-field=\"incident_date\"[^>]*>Incident date missing</a>", html);
            Assert.DoesNotContain("Claim reference missing", html, StringComparison.Ordinal);
            Assert.DoesNotContain("Case completeness is not confirmed", html, StringComparison.Ordinal);
        }

        var lease = await scope.ServiceProvider.GetRequiredService<CaseEditLeases>().ClaimAsync(
            new(
                caseId,
                await context.CaseWorkflows.AsNoTracking()
                    .Where(item => item.CaseId == caseId)
                    .Select(item => item.Version)
                    .SingleAsync(),
                StaffActor,
                Guid.NewGuid().ToString("N")),
            CancellationToken.None);
        CaseWorkspaceOverview Overview(string? circumstances) => new(
            "Pat Private",
            null,
            null,
            null,
            new DateOnly(2031, 3, 4),
            circumstances,
            null,
            null,
            null);
        var store = scope.ServiceProvider.GetRequiredService<ICaseWorkspaceStore>();
        await store.SaveAsync(
            new SaveCaseWorkspaceRequest(caseId, lease.Version, StaffActor, "instruction-last-item", null, lease.Token)
            {
                Overview = Overview(fields["AccidentCircumstances"])
            },
            CancellationToken.None);

        Assert.True(await context.Cases.AsNoTracking()
            .Where(item => item.Id == caseId)
            .Select(item => item.InstructionComplete)
            .SingleAsync());
        var workflow = await context.CaseWorkflows.AsNoTracking().SingleAsync(item => item.CaseId == caseId);
        // Images are still missing, so the Case waits for them alone.
        Assert.Equal(nameof(CaseLifecycleState.NotReady), workflow.State);
        using (var record = await client.GetAsync($"/Cases/{caseId:D}"))
        {
            var html = await record.Content.ReadAsStringAsync();
            Assert.DoesNotContain("Incident date missing", html, StringComparison.Ordinal);
            Assert.Contains("Images missing", html, StringComparison.Ordinal);
        }

        // Opening the Case page in between leaves the earlier lease behind, so
        // the second edit claims its own.
        var secondLease = await scope.ServiceProvider.GetRequiredService<CaseEditLeases>().ClaimAsync(
            new(caseId, workflow.Version, StaffActor, Guid.NewGuid().ToString("N")) { TakeOver = true },
            CancellationToken.None);
        await store.SaveAsync(
            new SaveCaseWorkspaceRequest(caseId, secondLease.Version, StaffActor, "instruction-item-cleared", null, secondLease.Token)
            {
                Overview = Overview(null)
            },
            CancellationToken.None);
        Assert.True(await context.Cases.AsNoTracking()
            .Where(item => item.Id == caseId)
            .Select(item => item.InstructionComplete)
            .SingleAsync());
    }

    /// <summary>
    /// A Case created without accident circumstances has a complete instruction
    /// and enters Review as soon as its images are complete.
    /// </summary>
    [Fact]
    public async Task ManualCaseWithoutAccidentCircumstancesEntersReviewWithImages()
    {
        using var factory = new IntakeWebApplicationFactory();
        using var client = IntakeWebDriver.CreateClient(factory);
        await SeedPrincipalAsync(factory.Services, PrincipalCode);

        var form = await OpenManualCaseScreenAsync(client);
        var fields = KeyedFields();
        fields.Remove("AccidentCircumstances");
        fields["VehicleMileageUnit"] = "miles";
        using var response = await PostCreateAsync(client, form, fields);
        var caseId = AssertCaseRedirect(response);

        await using var scope = factory.Services.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<PegasusDbContext>();
        Assert.True(await context.Cases.AsNoTracking()
            .Where(item => item.Id == caseId)
            .Select(item => item.InstructionComplete)
            .SingleAsync());
        var snapshot = await EfCaseDataStore.SnapshotQuery(context, tracking: false)
            .SingleAsync(item => item.WorkId == caseId);
        Assert.Empty(CaseInstructionCompleteness.Missing(snapshot));
        using (var record = await client.GetAsync($"/Cases/{caseId:D}"))
        {
            var html = await record.Content.ReadAsStringAsync();
            Assert.Equal(1, Regex.Count(html, "<li class=\"blocker\" data-case-requirement"));
            Assert.Contains("Images missing", html, StringComparison.Ordinal);
        }

        // The photographs arrive, by any route.
        await context.Cases.Where(item => item.Id == caseId)
            .ExecuteUpdateAsync(set => set.SetProperty(item => item.ImagesComplete, true));
        var workflowVersion = await context.CaseWorkflows.AsNoTracking()
            .Where(item => item.CaseId == caseId)
            .Select(item => item.Version)
            .SingleAsync();
        var lease = await scope.ServiceProvider.GetRequiredService<CaseEditLeases>().ClaimAsync(
            new(caseId, workflowVersion, StaffActor, Guid.NewGuid().ToString("N")) { TakeOver = true },
            CancellationToken.None);
        var saved = await scope.ServiceProvider.GetRequiredService<ICaseWorkspaceStore>().SaveAsync(
            new SaveCaseWorkspaceRequest(caseId, lease.Version, StaffActor, "no-circumstances-images", null, lease.Token)
            {
                Overview = new(
                    fields["ClaimantName"],
                    null,
                    null,
                    fields["ClaimNumber"],
                    new DateOnly(2031, 3, 4),
                    null,
                    null,
                    null,
                    null)
            },
            CancellationToken.None);

        Assert.Equal(CaseLifecycleState.Review, saved.Data.State);
        Assert.Equal(
            nameof(CaseLifecycleState.Review),
            (await context.CaseWorkflows.AsNoTracking().SingleAsync(item => item.CaseId == caseId)).State);
    }

    /// <summary>
    /// A Case created without a claim number and without accident circumstances
    /// names only the claim number as missing and moves to Review once the
    /// claim number is saved (with images complete) while circumstances stay blank.
    /// </summary>
    [Fact]
    public async Task ManualCaseMissingClaimNumberAndCircumstancesEntersReviewWhenClaimNumberIsSaved()
    {
        using var factory = new IntakeWebApplicationFactory();
        using var client = IntakeWebDriver.CreateClient(factory);
        await SeedPrincipalAsync(factory.Services, PrincipalCode);

        var form = await OpenManualCaseScreenAsync(client);
        var fields = KeyedFields();
        fields.Remove("ClaimNumber");
        fields.Remove("AccidentCircumstances");
        fields["VehicleMileageUnit"] = "miles";
        using var response = await PostCreateAsync(client, form, fields);
        var caseId = AssertCaseRedirect(response);

        await using var scope = factory.Services.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<PegasusDbContext>();
        Assert.False(await context.Cases.AsNoTracking()
            .Where(item => item.Id == caseId)
            .Select(item => item.InstructionComplete)
            .SingleAsync());
        var snapshot = await EfCaseDataStore.SnapshotQuery(context, tracking: false)
            .SingleAsync(item => item.WorkId == caseId);
        Assert.Equal("Claim reference", Assert.Single(CaseInstructionCompleteness.Missing(snapshot)));
        using (var record = await client.GetAsync($"/Cases/{caseId:D}"))
        {
            var html = await record.Content.ReadAsStringAsync();
            Assert.Matches("data-section-field=\"claim_number\"[^>]*>Claim reference missing</a>", html);
        }

        // The photographs arrive, by any route.
        await context.Cases.Where(item => item.Id == caseId)
            .ExecuteUpdateAsync(set => set.SetProperty(item => item.ImagesComplete, true));
        var workflowVersion = await context.CaseWorkflows.AsNoTracking()
            .Where(item => item.CaseId == caseId)
            .Select(item => item.Version)
            .SingleAsync();
        var lease = await scope.ServiceProvider.GetRequiredService<CaseEditLeases>().ClaimAsync(
            new(caseId, workflowVersion, StaffActor, Guid.NewGuid().ToString("N")) { TakeOver = true },
            CancellationToken.None);
        var saved = await scope.ServiceProvider.GetRequiredService<ICaseWorkspaceStore>().SaveAsync(
            new SaveCaseWorkspaceRequest(caseId, lease.Version, StaffActor, "supply-claim-number-only", null, lease.Token)
            {
                Overview = new(
                    fields["ClaimantName"],
                    null,
                    null,
                    "HK-2031-001",
                    new DateOnly(2031, 3, 4),
                    null,
                    null,
                    null,
                    null)
            },
            CancellationToken.None);

        Assert.True(saved.Completeness.Values.InstructionComplete);
        Assert.Equal(CaseLifecycleState.Review, saved.Data.State);
        Assert.True(await context.Cases.AsNoTracking()
            .Where(item => item.Id == caseId)
            .Select(item => item.InstructionComplete)
            .SingleAsync());
        Assert.Equal(
            nameof(CaseLifecycleState.Review),
            (await context.CaseWorkflows.AsNoTracking().SingleAsync(item => item.CaseId == caseId)).State);
    }

    /// <summary>
    /// A one-off may be a standalone Audit, referenced <c>a.</c> and its
    /// registration on the repeat it shares with the vehicle's other one-offs.
    /// </summary>
    [Fact]
    public async Task ManualOneOffAuditSharesTheRegistrationsRepeat()
    {
        using var factory = new IntakeWebApplicationFactory();
        using var client = IntakeWebDriver.CreateClient(factory);

        var fields = KeyedFields();
        fields.Remove("PrincipalCode");
        fields.Remove("ClaimNumber");
        fields["IsPrivateCustomer"] = "true";
        fields["CaseType"] = CaseType.Audit.ToString();
        fields["ClaimantName"] = "Pat Private";
        fields["VehicleRegistration"] = "PV12AUD";
        fields["VehicleMileageUnit"] = "miles";
        using var auditResponse = await PostCreateAsync(client, await OpenManualCaseScreenAsync(client), fields);
        var auditId = AssertCaseRedirect(auditResponse);

        fields["CaseType"] = CaseType.Inspection.ToString();
        using var inspectionResponse = await PostCreateAsync(client, await OpenManualCaseScreenAsync(client), fields);
        var inspectionId = AssertCaseRedirect(inspectionResponse);

        await using var scope = factory.Services.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<PegasusDbContext>();
        var audit = await context.Cases.AsNoTracking().SingleAsync(item => item.Id == auditId);
        Assert.Equal("a.PV12AUD", audit.Reference);
        Assert.Equal(CaseTypeCodes.ToCode(CaseType.Audit), audit.Type);
        Assert.Equal(
            "PV12AUD.2",
            await context.Cases.AsNoTracking()
                .Where(item => item.Id == inspectionId)
                .Select(item => item.Reference)
                .SingleAsync());
    }

    /// <summary>A one-off is never a Triage.</summary>
    [Fact]
    public async Task ManualOneOffTriageIsRefusedWithoutCreatingACase()
    {
        using var factory = new IntakeWebApplicationFactory();
        using var client = IntakeWebDriver.CreateClient(factory);

        var form = await OpenManualCaseScreenAsync(client);
        using var response = await PostCreateAsync(client, form, new()
        {
            ["IsPrivateCustomer"] = "true",
            ["CaseType"] = CaseType.Triage.ToString(),
            ["VehicleRegistration"] = "PV12ATE"
        });
        var html = await response.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains("Choose a valid case type.", html, StringComparison.Ordinal);
        Assert.Equal(0, await CountAsync(factory.Services, "Cases"));
    }

    /// <summary>A one-off needs the claimant's name; nothing is created without it.</summary>
    [Fact]
    public async Task ManualOneOffWithoutAClaimantIsRefusedWithoutCreatingACase()
    {
        using var factory = new IntakeWebApplicationFactory();
        using var client = IntakeWebDriver.CreateClient(factory);

        var form = await OpenManualCaseScreenAsync(client);
        using var response = await PostCreateAsync(client, form, new()
        {
            ["IsPrivateCustomer"] = "true",
            ["CaseType"] = CaseType.Inspection.ToString(),
            ["VehicleRegistration"] = "PV12ATE"
        });
        var html = await response.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains("Claimant name is needed before a case can be created.", html, StringComparison.Ordinal);
        Assert.DoesNotContain("Claim number is needed", html, StringComparison.Ordinal);
        Assert.Equal(0, await CountAsync(factory.Services, "Cases"));
    }

    [Fact]
    public async Task ManualTriageCreateWithoutARegistrationIsRefusedWithoutCreatingACase()
    {
        using var factory = new IntakeWebApplicationFactory();
        using var client = IntakeWebDriver.CreateClient(factory);
        await SeedPrincipalAsync(factory.Services, PrincipalCode);

        var form = await OpenManualCaseScreenAsync(client);
        using var response = await PostCreateAsync(client, form, new()
        {
            ["PrincipalCode"] = PrincipalCode,
            ["CaseType"] = CaseType.Triage.ToString(),
            ["VehicleRegistration"] = string.Empty
        });
        var html = await response.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains("Vehicle registration is needed before a case can be created.", html, StringComparison.Ordinal);
        Assert.Equal(0, await CountAsync(factory.Services, "Cases"));
    }

    [Fact]
    public async Task ManualCreateSnapshotsTheSelectedClaimSource()
    {
        using var factory = new IntakeWebApplicationFactory();
        using var client = IntakeWebDriver.CreateClient(factory);
        await SeedPrincipalAsync(factory.Services, PrincipalCode);
        var claimSourceId = await SeedClaimSourceAsync(factory.Services);

        var form = await OpenManualCaseScreenAsync(client);
        Assert.Contains("Claim Source", form.Html, StringComparison.Ordinal);
        Assert.Contains("Manual guidance Claim Source", form.Html, StringComparison.Ordinal);
        var fields = KeyedFields();
        fields["ClaimSourceId"] = claimSourceId.ToString("D");
        fields["VehicleMileageUnit"] = "miles";

        using var response = await PostCreateAsync(client, form, fields);
        var caseId = AssertCaseRedirect(response);

        await using var scope = factory.Services.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<PegasusDbContext>();
        var snapshot = await context.CaseDataSnapshots
            .Include(item => item.Fields)
            .SingleAsync(item => item.WorkId == caseId);
        Assert.Contains(snapshot.Fields, item => item.FieldName == CaseDataFieldNames.ClaimSourceId
            && item.Value == claimSourceId.ToString("D"));
        Assert.Contains(snapshot.Fields, item => item.FieldName == CaseDataFieldNames.ClaimSourceVersion
            && item.Value == "1");
        Assert.Contains(snapshot.Fields, item => item.FieldName == CaseDataFieldNames.ClaimSourceName
            && item.Value == "Manual guidance Claim Source");

        // Guidance for new Cases is retired (13 October 2026): creation records none.
        Assert.False(await context.CaseWorkflowEvents.AnyAsync(item =>
            item.CaseId == caseId && item.EventType == "case_guidance_applied"));
    }

    [Fact]
    public async Task EngineerCanCreateAManualCaseWithTheSelectedClaimSource()
    {
        using var factory = new IntakeWebApplicationFactory(useIntegrationTestAuthentication: true);
        using var client = IntakeWebDriver.CreateClient(factory);
        client.DefaultRequestHeaders.Add("X-Test-Roles", "Engineer");
        await SeedPrincipalAsync(factory.Services, PrincipalCode);
        var claimSourceId = await SeedClaimSourceAsync(factory.Services);

        var form = await OpenManualCaseScreenAsync(client);
        Assert.Contains("Manual guidance Claim Source", form.Html, StringComparison.Ordinal);
        var fields = KeyedFields();
        fields["ClaimSourceId"] = claimSourceId.ToString("D");
        fields["VehicleMileageUnit"] = "miles";

        using var response = await PostCreateAsync(client, form, fields);
        var caseId = AssertCaseRedirect(response);

        await using var scope = factory.Services.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<PegasusDbContext>();
        var snapshot = await context.CaseDataSnapshots
            .Include(item => item.Fields)
            .SingleAsync(item => item.WorkId == caseId);
        Assert.Contains(snapshot.Fields, item => item.FieldName == CaseDataFieldNames.ClaimSourceId
            && item.Value == claimSourceId.ToString("D"));
    }

    [Fact]
    public async Task CreateScreenDoesNotOfferManualAuditCreation()
    {
        using var factory = new IntakeWebApplicationFactory();
        using var client = IntakeWebDriver.CreateClient(factory);
        var receipt = await CreateBareReceiptAsync(factory.Services);

        var form = await OpenCreateScreenAsync(client, receipt.Id);

        Assert.DoesNotContain("Standalone Audit", form.Html, StringComparison.Ordinal);
        Assert.DoesNotContain(">Audit</option>", form.Html, StringComparison.Ordinal);
        Assert.DoesNotContain("data-standalone-audit-fields", form.Html, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ManualAuditPostIsRejectedWithoutCreatingACase()
    {
        using var factory = new IntakeWebApplicationFactory();
        using var client = IntakeWebDriver.CreateClient(factory);
        var receipt = await CreateBareReceiptAsync(factory.Services);
        await SeedPrincipalAsync(factory.Services, PrincipalCode);

        var form = await OpenCreateScreenAsync(client, receipt.Id);
        var fields = KeyedFields();
        fields["CaseType"] = CaseType.Audit.ToString();

        using var response = await PostCreateAsync(client, form, fields);
        var html = await response.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains(
            "Choose a valid case type.",
            html,
            StringComparison.Ordinal);
        Assert.Equal(0, await CountAsync(factory.Services, "Cases"));
    }

    [Fact]
    public async Task AnInspectionOnAPchReceiptOffersAndAcceptsStaffsChoiceOfAudit()
    {
        using var factory = new IntakeWebApplicationFactory();
        using var client = IntakeWebDriver.CreateClient(factory);
        var receipt = await AllocationTestData.StoreDefinitiveReceiptAsync(factory.Services, CaseType.Inspection, "PCH");

        var form = await OpenCreateScreenAsync(client, receipt.Id);
        Assert.Contains(">Audit</option>", form.Html, StringComparison.Ordinal);
        Assert.Contains("value=\"Inspection\" selected=\"selected\"", form.Html, StringComparison.Ordinal);
        var fields = KeyedFields();
        fields["PrincipalCode"] = "PCH";
        fields["CaseType"] = CaseType.Audit.ToString();

        using var response = await PostCreateAsync(client, form, fields);
        var caseId = AssertCaseRedirect(response);
        await using var scope = factory.Services.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<PegasusDbContext>();
        var created = await context.Cases.AsNoTracking().SingleAsync(item => item.Id == caseId);
        Assert.Equal("audit", created.Type);
        Assert.Null(created.StandaloneAuditEvidenceId);
    }

    [Fact]
    public async Task ClassifiedAuditWithoutOriginalReportCanBeAcceptedManually()
    {
        using var factory = new IntakeWebApplicationFactory();
        using var client = IntakeWebDriver.CreateClient(factory);
        var receipt = await StoreReceiptAsync(
            factory.Services,
            [],
            draft: null,
            classification: MailClassificationResult.Classified(
                MailCategory.NewInstruction,
                [],
                "A standalone Audit instruction was identified.",
                "test-audit-classification",
                1,
                CaseType.Audit));
        await SeedPrincipalAsync(factory.Services, PrincipalCode);

        var form = await OpenCreateScreenAsync(client, receipt.Id);
        Assert.Contains(">Audit</option>", form.Html, StringComparison.Ordinal);
        var fields = KeyedFields();
        fields["CaseType"] = CaseType.Audit.ToString();
        using var response = await PostCreateAsync(client, form, fields);
        var caseId = AssertCaseRedirect(response);

        await using var scope = factory.Services.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<PegasusDbContext>();
        var created = await context.Cases
            .AsNoTracking()
            .SingleAsync(item => item.Id == caseId);
        Assert.StartsWith("a.", created.Reference, StringComparison.Ordinal);
        Assert.Null(created.StandaloneAuditAssessment);
        Assert.Null(created.StandaloneAuditEvidenceId);
    }

    /// <summary>
    /// A standalone Audit takes its Principal's Audit workflow when it is
    /// created and keeps it when the Principal's setting changes later.
    /// On the Garage authorisation and
    /// invoice workflow it waits for no original report, so none is missing.
    /// </summary>
    [Fact]
    public async Task AStandaloneAuditTakesItsPrincipalsAuditWorkflowAndKeepsIt()
    {
        using var factory = new IntakeWebApplicationFactory();
        using var client = IntakeWebDriver.CreateClient(factory);
        var receipt = await StoreReceiptAsync(
            factory.Services,
            [],
            draft: null,
            classification: MailClassificationResult.Classified(
                MailCategory.NewInstruction,
                [],
                "A standalone Audit instruction was identified.",
                "test-audit-classification",
                1,
                CaseType.Audit));
        await SeedPrincipalAsync(factory.Services, PrincipalCode);
        await SetAuditWorkflowAsync(factory.Services, PrincipalAuditWorkflowPolicy.GarageAuthorisationAndInvoiceCode);

        var form = await OpenCreateScreenAsync(client, receipt.Id);
        var fields = KeyedFields();
        fields["CaseType"] = CaseType.Audit.ToString();
        using var response = await PostCreateAsync(client, form, fields);
        var caseId = AssertCaseRedirect(response);

        await SetAuditWorkflowAsync(factory.Services, PrincipalAuditWorkflowPolicy.OriginalEngineerReportCode);
        await using var scope = factory.Services.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<PegasusDbContext>();
        Assert.Equal(
            PrincipalAuditWorkflowPolicy.GarageAuthorisationAndInvoiceCode,
            await context.Cases.AsNoTracking()
                .Where(item => item.Id == caseId)
                .Select(item => item.AuditWorkflow)
                .SingleAsync());

        var html = await IntakeWebDriver.GetHtmlAsync(client, $"/Cases/{caseId:D}");
        Assert.DoesNotContain(
            "Original report missing", html, StringComparison.Ordinal);
        Assert.DoesNotContain("data-section-link=\"original-report\"", html, StringComparison.Ordinal);
        Assert.DoesNotContain("id=\"section-original-report\"", html, StringComparison.Ordinal);
    }

    private static async Task SetAuditWorkflowAsync(IServiceProvider services, string code)
    {
        await using var scope = services.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<PegasusDbContext>();
        Assert.Equal(1, await context.Principals
            .Where(item => item.Code == PrincipalCode)
            .ExecuteUpdateAsync(setters => setters.SetProperty(item => item.AuditWorkflow, code)));
    }

    /// <summary>
    /// The direct form offers Audit: the
    /// Case takes its own a. reference and shows Original report missing
    /// until a filed document is recorded as the original report.
    /// </summary>
    [Fact]
    public async Task ManualCreateMakesAStandaloneAuditWithItsOriginalReportMissing()
    {
        using var factory = new IntakeWebApplicationFactory();
        using var client = IntakeWebDriver.CreateClient(factory);
        await SeedPrincipalAsync(factory.Services, PrincipalCode);

        var form = await OpenManualCaseScreenAsync(client);
        Assert.Contains($"<option value=\"{CaseType.Audit}\">Audit</option>", form.Html, StringComparison.Ordinal);
        var fields = KeyedFields();
        fields["CaseType"] = CaseType.Audit.ToString();
        fields["VehicleMileageUnit"] = "miles";
        fields["InspectionDate"] = string.Empty;
        using var response = await PostCreateAsync(client, form, fields);
        var caseId = AssertCaseRedirect(response);

        await using var scope = factory.Services.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<PegasusDbContext>();
        var created = await context.Cases.AsNoTracking().SingleAsync(item => item.Id == caseId);
        Assert.Equal(CaseTypeCodes.ToCode(CaseType.Audit), created.Type);
        Assert.Equal($"a.{PrincipalCode}31001", created.Reference);
        Assert.Null(created.StandaloneAuditEvidenceId);
        // A standalone Audit waits for its original report's date: never the Received date.
        Assert.False(await context.CaseDataFields.AnyAsync(item =>
            item.WorkId == caseId && item.FieldName == CaseDataFieldNames.InspectionDate));

        using var record = await client.GetAsync($"/Cases/{caseId:D}");
        Assert.Equal(HttpStatusCode.OK, record.StatusCode);
        Assert.Contains(
            "Original report missing",
            await record.Content.ReadAsStringAsync(),
            StringComparison.Ordinal);
    }

    /// <summary>
    /// A Case created directly records its Principal as the creator's
    /// confirmation, as a staff acceptance does, so it is a match
    /// target for later mail and images and its export names the Principal.
    /// Before, it recorded none and the match index projected no row.
    /// </summary>
    [Fact]
    public async Task ManualCreateRecordsItsPrincipalSoTheCaseIsAMatchTarget()
    {
        using var factory = new IntakeWebApplicationFactory();
        using var client = IntakeWebDriver.CreateClient(factory);
        await SeedPrincipalAsync(factory.Services, QdosPrincipal.Code);

        var form = await OpenManualCaseScreenAsync(client);
        var fields = KeyedFields();
        fields["PrincipalCode"] = QdosPrincipal.Code;
        fields["VehicleMileageUnit"] = "miles";
        using var response = await PostCreateAsync(client, form, fields);
        var caseId = AssertCaseRedirect(response);

        await using var scope = factory.Services.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<PegasusDbContext>();
        var snapshot = await context.CaseDataSnapshots
            .Include(item => item.Fields)
            .SingleAsync(item => item.WorkId == caseId);
        Assert.Contains(snapshot.Fields, item => item.FieldName == CaseDataFieldNames.PrincipalCode
            && item.ValueKind == CaseDataCodes.Confirmed
            && item.SourceKind == CaseDataCodes.CaseAcceptance
            && item.Value == QdosPrincipal.Code);
        Assert.True(await context.CaseMatchIndex.AnyAsync(item =>
            item.CaseId == caseId && item.PrincipalCode == QdosPrincipal.Code));
    }

    /// <summary>
    /// A Case created directly for a Principal that inspects by images takes
    /// Image Based Assessment from the Principal setting, as an accepted
    /// intake does, with the same history line.
    /// </summary>
    [Fact]
    public async Task ManualCreateForAnImageBasedPrincipalTakesImageBasedAssessment()
    {
        using var factory = new IntakeWebApplicationFactory();
        using var client = IntakeWebDriver.CreateClient(factory);
        await SeedPrincipalAsync(factory.Services, PrincipalCode);
        await using (var seed = factory.Services.CreateAsyncScope())
        {
            var seedContext = seed.ServiceProvider.GetRequiredService<PegasusDbContext>();
            await seedContext.Database.ExecuteSqlInterpolatedAsync(
                $"UPDATE Principals SET InspectionMode = {PrincipalInspectionModePolicy.ImageBasedAssessmentCode} WHERE Code = {PrincipalCode}");
        }

        var form = await OpenManualCaseScreenAsync(client);
        var fields = KeyedFields();
        fields["VehicleMileageUnit"] = "miles";
        using var response = await PostCreateAsync(client, form, fields);
        var caseId = AssertCaseRedirect(response);

        await using var scope = factory.Services.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<PegasusDbContext>();
        var snapshot = await context.CaseDataSnapshots
            .Include(item => item.Fields)
            .SingleAsync(item => item.WorkId == caseId);
        Assert.Contains(snapshot.Fields, item => item.FieldName == CaseDataFieldNames.InspectionAddress
            && item.ValueKind == CaseDataCodes.Confirmed
            && item.SourceKind == CaseDataCodes.PrincipalSetting
            && item.Value == Ext18InspectionAddressPolicy.ImageBasedAssessment);
        Assert.Contains(snapshot.Fields, item => item.FieldName == CaseDataFieldNames.InspectionMode
            && item.ValueKind == CaseDataCodes.Confirmed
            && item.Value == PrincipalInspectionModePolicy.ImageBasedAssessmentCode);
        Assert.True(await context.CaseHistory.AnyAsync(item =>
            item.CaseId == caseId && item.EventType == "principal_inspection_mode_applied"));
    }

    /// <summary>
    /// Files chosen on the direct form go through the declared-Case upload:
    /// one press creates the Case,
    /// then submits its files for it with the type chosen for each, and the
    /// operator lands on the Case's Files.
    /// </summary>
    [Fact]
    public async Task ManualCreateWithFilesFilesThemOnTheCase()
    {
        using var factory = new IntakeWebApplicationFactory();
        using var client = IntakeWebDriver.CreateClient(factory);
        await SeedPrincipalAsync(factory.Services, PrincipalCode);

        var form = await OpenManualCaseScreenAsync(client);
        Assert.Contains("data-upload-type-template", form.Html, StringComparison.Ordinal);
        Assert.Contains("enctype=\"multipart/form-data\"", form.Html, StringComparison.Ordinal);
        var fields = KeyedFields();
        fields["VehicleMileageUnit"] = "miles";
        fields["ExternalReceiptToken"] = InputValue(form.Html, "ExternalReceiptToken");
        fields["DocumentTypes[0]"] = Pegasus.Core.Documents.DocumentSemanticRole.Instruction.ToString();
        using var multipart = new MultipartFormDataContent();
        foreach (var (key, value) in form.Values.Concat(fields))
        {
            multipart.Add(new StringContent(value), key);
        }
        var pdf = new ByteArrayContent(IntakeTestEvidence.CreatePdf("A hand-keyed instruction."));
        pdf.Headers.ContentType = System.Net.Http.Headers.MediaTypeHeaderValue.Parse("application/pdf");
        multipart.Add(pdf, "Upload", "instruction.pdf");
        var photograph = new ByteArrayContent(MultiFormatFixture.Photograph(1));
        photograph.Headers.ContentType = System.Net.Http.Headers.MediaTypeHeaderValue.Parse("image/jpeg");
        multipart.Add(photograph, "Upload", "front.jpg");

        using var response = await client.PostAsync("/Cases/Create?handler=Create", multipart);

        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        var location = response.Headers.Location!.OriginalString;
        Assert.Contains("section=files", location, StringComparison.Ordinal);
        var caseId = Guid.Parse(location.Split('?')[0].Split('/', StringSplitOptions.RemoveEmptyEntries).Last());
        await using var scope = factory.Services.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<PegasusDbContext>();
        var staged = await context.IntakeStagedReceipts.AsNoTracking()
            .Where(item => item.DeclaredCaseId == caseId)
            .ToListAsync();
        Assert.Equal(2, staged.Count);
        Assert.Contains(staged, item => item.SourceFileName == "instruction.pdf"
            && item.DeclaredDocumentType == nameof(Pegasus.Core.Documents.DocumentSemanticRole.Instruction));
        Assert.Contains(staged, item => item.SourceFileName == "front.jpg" && item.DeclaredDocumentType is null);
        // The Case itself still has no receipt of its own.
        Assert.Null((await context.Cases.AsNoTracking().SingleAsync(item => item.Id == caseId)).OriginIntakeReceiptId);
    }

    /// <summary>
    /// v26 (received file D2): the seeded screen names its source in one line
    /// with Open file, and its way out is Cancel to Cases — never a link to a
    /// received-item page.
    /// </summary>
    [Fact]
    public async Task SeededScreenOffersOpenFileAndCancelWithoutAReceivedItemLink()
    {
        using var factory = new IntakeWebApplicationFactory();
        using var client = IntakeWebDriver.CreateClient(factory);
        var receipt = await CreateBareReceiptAsync(factory.Services);

        var form = await OpenCreateScreenAsync(client, receipt.Id);
        Assert.Contains("data-create-seeded", form.Html, StringComparison.Ordinal);
        Assert.Contains($"href=\"/Received/{receipt.Id:D}/Source\"", form.Html, StringComparison.OrdinalIgnoreCase);
        Assert.Contains(">Cancel</a>", form.Html, StringComparison.Ordinal);
        Assert.Equal(0, await CountAsync(factory.Services, "Cases"));
        Assert.Equal(0, await CountAsync(factory.Services, "CaseIntakeLinks"));
    }

    [Fact]
    public async Task HandKeyedCreateSuppliesTheAddressAndAllocatesTheCase()
    {
        using var factory = new IntakeWebApplicationFactory();
        using var client = IntakeWebDriver.CreateClient(factory);
        var receipt = await CreateBareReceiptAsync(factory.Services);
        await SeedPrincipalAsync(factory.Services, PrincipalCode);
        var startingVersion = await ReadReceiptVersionAsync(factory.Services, receipt.Id);

        var form = await OpenCreateScreenAsync(client, receipt.Id);
        // Nothing was extracted, so every box is empty and there is no address
        // suggestion to fingerprint.
        Assert.Equal(string.Empty, form.Values["AddressSuggestionFingerprint"]);
        Assert.DoesNotContain("name=\"InstructionComplete\"", form.Html, StringComparison.Ordinal);
        Assert.DoesNotContain("name=\"InstructionDate\"", form.Html, StringComparison.Ordinal);
        Assert.DoesNotContain("name=\"ImagesComplete\"", form.Html, StringComparison.Ordinal);
        Assert.DoesNotContain("InstructionConfirmedByStaff", form.Html, StringComparison.Ordinal);
        Assert.DoesNotContain("ImagesConfirmedByStaff", form.Html, StringComparison.Ordinal);
        Assert.Contains("Nothing in this file said where the vehicle is", form.Html, StringComparison.Ordinal);

        using var response = await PostCreateAsync(client, form, KeyedFields());

        var caseId = AssertCaseRedirect(response);
        Assert.Equal(1, await CountAsync(factory.Services, "Cases"));
        Assert.Equal(1, await CountAsync(factory.Services, "CaseSequences"));
        Assert.Equal(1, await CountAsync(factory.Services, "CaseIntakeLinks"));

        // The date the person typed stands as the Inspection date, in place
        // of the date the item was received.
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var caseData = await scope.ServiceProvider.GetRequiredService<ICaseDataQueries>()
                .GetAsync(caseId, CaseWorkSelector.Current, CancellationToken.None);
            var typed = caseData!.Inspection.InspectionDate.Fact;
            Assert.Equal(new DateOnly(2031, 3, 20), typed?.Value);
            Assert.Equal(CaseDataSourceKind.StaffCorrection, typed!.Source.Kind);
        }

        // Three writes bump the receipt: the corrected draft, the supplied
        // address, and the acceptance itself.
        Assert.Equal(
            startingVersion + 3,
            await ReadReceiptVersionAsync(factory.Services, receipt.Id));

        // The address is retained as a resolution a person made, readable back
        // through the same snapshot the case data is built from.
        var snapshot = await ReadAddressSnapshotAsync(factory.Services, receipt.Id);
        Assert.Equal(InspectionAddressResolutionState.Supplied, snapshot.State);
        Assert.Equal("1 Example Street, Exampleton EX1 1EX", snapshot.ResolvedValue);
        Assert.Equal(ActorKind.Staff, snapshot.ResolvedByKind);
        Assert.Equal(DevelopmentOfflineIdentity.AdministratorId.ToString("D"), snapshot.ResolvedBy);
        Assert.Contains(
            "ext18-address-resolution/v2/",
            await ReadEvidenceJsonAsync(factory.Services, receipt.Id),
            StringComparison.Ordinal);

        // And it says so permanently, under its own event kind and the staff
        // subject who supplied it.
        var history = await ReadAddressHistoryAsync(factory.Services, receipt.Id);
        Assert.Equal("inspection_address_supplied", history.EventKind);
        Assert.Equal(
            DevelopmentOfflineIdentity.AdministratorId.ToString("D"),
            history.ActorSubjectId);

        // The case's own record of the address carries staff provenance, not
        // acceptance provenance: nobody extracted this.
        Assert.Equal(
            "staff_correction",
            await ReadInspectionAddressSourceKindAsync(factory.Services, caseId));
    }

    [Fact]
    public async Task CreateRefusesWhenAnIdentityCriticalFieldIsBlankAndLeavesTheReceiptUnchanged()
    {
        using var factory = new IntakeWebApplicationFactory();
        using var client = IntakeWebDriver.CreateClient(factory);
        var receipt = await CreateBareReceiptAsync(factory.Services);
        await SeedPrincipalAsync(factory.Services, PrincipalCode);
        var startingVersion = await ReadReceiptVersionAsync(factory.Services, receipt.Id);

        var form = await OpenCreateScreenAsync(client, receipt.Id);
        var fields = KeyedFields();
        fields["VehicleRegistration"] = string.Empty;

        using var response = await PostCreateAsync(client, form, fields);
        var html = await response.Content.ReadAsStringAsync();

        // The check happens before anything is written. A correction that lands
        // and is then refused leaves the item blocked with no warning, which is
        // the trap this screen exists to close.
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains(
            "Vehicle registration is needed before this item can become a case.",
            html,
            StringComparison.Ordinal);
        Assert.Equal(
            startingVersion,
            await ReadReceiptVersionAsync(factory.Services, receipt.Id));
        Assert.Equal(0, await CountEventsAsync(factory.Services, "intake_resolved"));
        Assert.Equal(0, await CountAsync(factory.Services, "Cases"));
    }

    /// <summary>
    /// Thin ordinary detail must not stop a reference being allocated.
    /// docs/product/intake.md (pre-Case gates): once safe processing establishes
    /// Principal and Case type, allocate the Case/PO and retain incomplete
    /// ordinary detail as `Not ready`. Refusing here instead left a real
    /// instruction with no case.
    /// </summary>
    [Fact]
    public async Task CreateAllocatesWhenOrdinaryDetailIsThin()
    {
        using var factory = new IntakeWebApplicationFactory();
        using var client = IntakeWebDriver.CreateClient(factory);
        var receipt = await CreateBareReceiptAsync(factory.Services);
        await SeedPrincipalAsync(factory.Services, PrincipalCode);

        var form = await OpenCreateScreenAsync(client, receipt.Id);
        var fields = KeyedFields();
        fields["VehicleMake"] = string.Empty;
        fields["VehicleModel"] = string.Empty;
        fields["VehicleMileage"] = string.Empty;
        fields["AccidentCircumstances"] = string.Empty;

        using var response = await PostCreateAsync(client, form, fields);

        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        Assert.Equal(1, await CountAsync(factory.Services, "Cases"));
        Assert.DoesNotContain(
            "is needed before this item can become a case",
            await response.Content.ReadAsStringAsync(),
            StringComparison.Ordinal);
    }

    /// <summary>
    /// A missing claimant name or claim number does not refuse the Case: it is
    /// created with its instruction incomplete and the fields named as missing.
    /// </summary>
    [Fact]
    public async Task CreateAllocatesWithoutClaimFactsAndLeavesTheInstructionIncomplete()
    {
        using var factory = new IntakeWebApplicationFactory();
        using var client = IntakeWebDriver.CreateClient(factory);
        var receipt = await CreateBareReceiptAsync(factory.Services);
        await SeedPrincipalAsync(factory.Services, PrincipalCode);

        var form = await OpenCreateScreenAsync(client, receipt.Id);
        var fields = KeyedFields();
        fields["ClaimantName"] = string.Empty;
        fields["ClaimNumber"] = string.Empty;

        using var response = await PostCreateAsync(client, form, fields);
        var caseId = AssertCaseRedirect(response);

        await using var scope = factory.Services.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<PegasusDbContext>();
        Assert.False(await context.Cases.AsNoTracking()
            .Where(item => item.Id == caseId)
            .Select(item => item.InstructionComplete)
            .SingleAsync());
        using var record = await client.GetAsync($"/Cases/{caseId:D}");
        var html = await record.Content.ReadAsStringAsync();
        Assert.Contains("Claimant name missing", html, StringComparison.Ordinal);
        Assert.Contains("Claim reference missing", html, StringComparison.Ordinal);
    }

    [Fact]
    public async Task FinalCreateFailurePersistsAttemptAndOpensReasonedRecovery()
    {
        using var factory = new IntakeWebApplicationFactory();
        using var client = IntakeWebDriver.CreateClient(factory);
        var receipt = await CreateBareReceiptAsync(factory.Services);
        var form = await OpenCreateScreenAsync(client, receipt.Id);

        using var response = await PostCreateAsync(client, form, KeyedFields());

        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        // A refused allocation returns to the Create screen with its reason
        // (the received-item page is gone, received file D2).
        Assert.Equal($"/Cases/Create?receiptId={receipt.Id:D}", response.Headers.Location?.OriginalString);
        Assert.Equal(0, await CountAsync(factory.Services, "Cases"));
        Assert.Equal(0, await CountAsync(factory.Services, "CaseSequences"));
        Assert.Equal(0, await CountAsync(factory.Services, "CaseIntakeLinks"));
        Assert.Equal(1, await CountAsync(factory.Services, "IntakeAllocationAttempts"));
        await using var scope = factory.Services.CreateAsyncScope();
        var updated = Assert.IsType<IntakeReceipt>(
            await scope.ServiceProvider.GetRequiredService<IIntakeReceiptQueries>()
                .GetAsync(receipt.Id, CancellationToken.None));
        Assert.Equal(IntakeAllocationFailureKind.PrincipalUnavailable, updated.AllocationState?.FailureKind);
        Assert.True(updated.AllocationState?.CanRetry == true);
    }

    [Fact]
    public async Task RepeatedCreateSubmissionWithTheSameOperationIdAllocatesOneReference()
    {
        using var factory = new IntakeWebApplicationFactory();
        using var client = IntakeWebDriver.CreateClient(factory);
        var receipt = await CreateBareReceiptAsync(factory.Services);
        await SeedPrincipalAsync(factory.Services, PrincipalCode);

        var form = await OpenCreateScreenAsync(client, receipt.Id);
        using var first = await PostCreateAsync(client, form, KeyedFields());
        using var replay = await PostCreateAsync(client, form, KeyedFields());

        // The second post replays every operation with its original identity.
        // Core returns the committed acceptance only when the whole request is
        // unchanged, so one reference and one correction remain observable.
        Assert.Equal(HttpStatusCode.Redirect, first.StatusCode);
        Assert.Equal(HttpStatusCode.Redirect, replay.StatusCode);
        Assert.Equal(AssertCaseRedirect(first), AssertCaseRedirect(replay));
        Assert.Equal(1, await CountAsync(factory.Services, "Cases"));
        Assert.Equal(1, await CountAsync(factory.Services, "CaseSequences"));
        Assert.Equal(1, await CountAsync(factory.Services, "CaseIntakeLinks"));
        Assert.Equal(1, await CountEventsAsync(factory.Services, "intake_resolved"));
    }

    [Fact]
    public async Task RepeatedCreateWithTwoReadingsDoesNotDuplicateRetainedRows()
    {
        using var factory = new IntakeWebApplicationFactory();
        using var client = IntakeWebDriver.CreateClient(factory);
        await SeedPrincipalAsync(factory.Services, PrincipalCode);
        var receipt = await StoreReceiptAsync(factory.Services, TwoReadings("80467 km"), TwoReadingsDraft());
        var form = await OpenCreateScreenAsync(client, receipt.Id);
        var posted = KeyedFields();
        posted["VehicleMileage"] = "50921";
        posted["VehicleMileageReading"] = "1";
        using var first = await PostCreateAsync(client, form, posted);
        var caseId = AssertCaseRedirect(first);
        using var replay = await PostCreateAsync(client, form, posted);
        Assert.Equal(caseId, AssertCaseRedirect(replay));
        await using var scope = factory.Services.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<PegasusDbContext>();
        var rows = await context.WorkMileageCandidates.Where(item => item.WorkId == caseId).ToListAsync();
        Assert.Equal(2, rows.Count(item => item.PickOnly));
        var staff = Assert.Single(rows, item => item.SourceKind == nameof(MileageCandidateSource.Staff));
        Assert.Contains(rows, item => item.Id == staff.PickedCandidateId && item.PickOnly);
    }

    [Fact]
    public async Task QdosAcceptanceRetainsEachPrintedRegistrationThroughCorrection()
    {
        using var factory = new IntakeWebApplicationFactory();
        using var client = IntakeWebDriver.CreateClient(factory);
        await SeedPrincipalAsync(factory.Services, QdosPrincipal.Code);
        var draft = new InstructionDraft(QdosPrincipal.Code, "Hand Keyed Claimant", "HK-2031-001", "AB12CDE",
            "Example Make", "Example Model", 50000, "Circumstances", new DateOnly(2031, 3, 4), null);
        InstructionReviewField[] fields =
        [
            new("Vehicle registration", "AB12CDE",
            [
                new("AB12CDE", IntakeEvidenceSource.PdfContent, "instruction"),
                new("AB12CDE", IntakeEvidenceSource.PdfContent, "same-car"),
                new("ZZ99ZZZ", IntakeEvidenceSource.PdfContent, "other-car")
            ], false, false),
            new("Vehicle mileage", "50000",
            [
                new("50000", IntakeEvidenceSource.PdfContent, "instruction"),
                new("60000", IntakeEvidenceSource.PdfContent, "same-car"),
                new("70000", IntakeEvidenceSource.PdfContent, "other-car"),
                new("80000", IntakeEvidenceSource.PdfContent, "no-plate")
            ], false, false)
        ];
        var receipt = await StoreReceiptAsync(factory.Services, fields, draft, extractionPolicyKey: QdosInstructionExtractionPolicy.Key);
        var form = await OpenCreateScreenAsync(client, receipt.Id);
        var posted = KeyedFields();
        posted["PrincipalCode"] = QdosPrincipal.Code;
        posted["VehicleMileage"] = "50000";
        posted["VehicleMileageReading"] = "0";
        using var response = await PostCreateAsync(client, form, posted);
        var caseId = AssertCaseRedirect(response);
        await using var scope = factory.Services.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<PegasusDbContext>();
        var rows = await context.WorkMileageCandidates.Where(item => item.WorkId == caseId && item.PickOnly).ToListAsync();
        Assert.Equal(3, rows.Count);
        Assert.Equal("AB12CDE", Assert.Single(rows, item => item.DataSourceLabel == "PdfContent:same-car").Registration);
        Assert.Equal("ZZ99ZZZ", Assert.Single(rows, item => item.DataSourceLabel == "PdfContent:other-car").Registration);
        Assert.Null(Assert.Single(rows, item => item.DataSourceLabel == "PdfContent:no-plate").Registration);
        var snapshot = await EfCaseDataStore.SnapshotQuery(context, tracking: true).SingleAsync(item => item.WorkId == caseId);
        var registration = CaseDataFieldValues.AcceptedField(snapshot.Fields, CaseDataFieldNames.VehicleRegistration)!;
        registration.Value = "BB22BBB";
        var now = DateTimeOffset.UtcNow;
        await WorkMileageWriter.WithdrawOldRegistrationAsync(context, snapshot, "AB12CDE", now, default);
        await WorkMileageRejudge.AfterRegistrationCorrectionAsync(context, snapshot, "AB12CDE", now, default);
        await context.SaveChangesAsync();
        await using var verificationScope = factory.Services.CreateAsyncScope();
        var persisted = verificationScope.ServiceProvider.GetRequiredService<PegasusDbContext>();
        var sameCar = Assert.Single(rows, item => item.DataSourceLabel == "PdfContent:same-car");
        var latest = await persisted.WorkMileageDecisions.AsNoTracking().Where(item => item.CandidateId == sameCar.Id)
            .OrderByDescending(item => item.Sequence).FirstAsync();
        Assert.Equal("Withdrawn", latest.Decision);
        var otherCar = Assert.Single(rows, item => item.DataSourceLabel == "PdfContent:other-car");
        Assert.Equal("ZZ99ZZZ", (await persisted.WorkMileageCandidates.AsNoTracking().SingleAsync(item => item.Id == otherCar.Id)).Registration);
        var noPlate = Assert.Single(rows, item => item.DataSourceLabel == "PdfContent:no-plate");
        Assert.Null((await persisted.WorkMileageCandidates.AsNoTracking().SingleAsync(item => item.Id == noPlate.Id)).Registration);
    }

    [Fact]
    public async Task RepeatedCreateSubmissionWithChangedAcceptanceIntentIsRejected()
    {
        using var factory = new IntakeWebApplicationFactory();
        using var client = IntakeWebDriver.CreateClient(factory);
        var receipt = await CreateBareReceiptAsync(factory.Services);
        await SeedPrincipalAsync(factory.Services, PrincipalCode);

        var form = await OpenCreateScreenAsync(client, receipt.Id);
        using var first = await PostCreateAsync(client, form, KeyedFields());
        _ = AssertCaseRedirect(first);

        var changed = KeyedFields();
        changed["ClaimNumber"] = "HK-2031-002";
        using var replay = await PostCreateAsync(client, form, changed);
        var html = await replay.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.OK, replay.StatusCode);
        Assert.Contains(
            "This item changed while you were working. Reload and try again.",
            html,
            StringComparison.Ordinal);
        Assert.Equal(1, await CountAsync(factory.Services, "Cases"));
        Assert.Equal(1, await CountAsync(factory.Services, "CaseIntakeLinks"));
    }

    [Fact]
    public async Task RepeatedCreateSubmissionWithChangedAddressIsRejectedBeforeAcceptanceReplay()
    {
        using var factory = new IntakeWebApplicationFactory();
        using var client = IntakeWebDriver.CreateClient(factory);
        var receipt = await CreateBareReceiptAsync(factory.Services);
        await SeedPrincipalAsync(factory.Services, PrincipalCode);

        var form = await OpenCreateScreenAsync(client, receipt.Id);
        using var first = await PostCreateAsync(client, form, KeyedFields());
        _ = AssertCaseRedirect(first);

        var changed = KeyedFields();
        changed["InspectionAddress"] = "99 Changed Street, Exampleton EX1 9ZZ";
        using var replay = await PostCreateAsync(client, form, changed);
        var html = await replay.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.OK, replay.StatusCode);
        Assert.Contains("The case could not be confirmed. Reload the page before trying again.", html, StringComparison.Ordinal);
        Assert.Equal(1, await CountAsync(factory.Services, "Cases"));
        Assert.Equal(1, await CountAsync(factory.Services, "CaseIntakeLinks"));
    }

    [Fact]
    public async Task CreatePostUsesTheVersionRenderedInTheFormInsteadOfAReloadedVersion()
    {
        using var factory = new IntakeWebApplicationFactory();
        using var client = IntakeWebDriver.CreateClient(factory);
        var receipt = await CreateBareReceiptAsync(factory.Services);
        await SeedPrincipalAsync(factory.Services, PrincipalCode);

        var form = await OpenCreateScreenAsync(client, receipt.Id);
        var renderedVersion = long.Parse(
            form.Values["ExpectedReceiptVersion"],
            CultureInfo.InvariantCulture);
        Assert.Equal(
            await ReadReceiptVersionAsync(factory.Services, receipt.Id),
            renderedVersion);

        // The item moves underneath the operator between render and submit.
        await AdvanceReceiptVersionAsync(factory.Services, receipt.Id);
        using var response = await PostCreateAsync(client, form, KeyedFields());
        var html = await response.Content.ReadAsStringAsync();

        // Because the post claims the version it rendered rather than one it
        // reloads on the way in, the change is caught and nothing is allocated.
        // A reloaded version would have accepted silently against evidence the
        // operator never saw.
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains(
            "This item changed while you were working.",
            html,
            StringComparison.Ordinal);
        Assert.Equal(0, await CountAsync(factory.Services, "Cases"));
        Assert.Equal(0, await CountAsync(factory.Services, "CaseIntakeLinks"));
    }

    [Fact]
    public async Task CreateRejectsAFormThatSuppressesItsRequiredAddressDecision()
    {
        using var factory = new IntakeWebApplicationFactory();
        using var client = IntakeWebDriver.CreateClient(factory);
        var receipt = await CreateBareReceiptAsync(factory.Services);
        await SeedPrincipalAsync(factory.Services, PrincipalCode);
        var startingVersion = await ReadReceiptVersionAsync(factory.Services, receipt.Id);

        var form = await OpenCreateScreenAsync(client, receipt.Id);
        form.Values["RequiresAddressResolution"] = bool.FalseString;
        using var response = await PostCreateAsync(client, form, KeyedFields());
        var html = await response.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains("The inspection address still needs a staff decision.", html, StringComparison.Ordinal);
        Assert.Equal(startingVersion, await ReadReceiptVersionAsync(factory.Services, receipt.Id));
        Assert.Equal(0, await CountAsync(factory.Services, "Cases"));
    }

    [Fact]
    public async Task CreateResumesAfterAMidSequenceFailureWithoutASecondCorrection()
    {
        using var baseFactory = new IntakeWebApplicationFactory();
        var failing = new FailFirstAddressResolutionStore();
        using var factory = baseFactory.WithWebHostBuilder(builder =>
            builder.ConfigureServices(services =>
            {
                services.RemoveAll<IInspectionAddressResolutionStore>();
                services.AddSingleton<IInspectionAddressResolutionStore>(
                    provider => failing.Wrap(
                        ActivatorUtilities.CreateInstance<InspectionAddressResolutionStore>(provider)));
            }));
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            AllowAutoRedirect = false,
            BaseAddress = new Uri("https://localhost:7139")
        });
        var receipt = await CreateBareReceiptAsync(factory.Services);
        await SeedPrincipalAsync(factory.Services, PrincipalCode);

        var form = await OpenCreateScreenAsync(client, receipt.Id);
        using var failed = await PostCreateAsync(client, form, KeyedFields());
        Assert.Equal(HttpStatusCode.OK, failed.StatusCode);
        Assert.Equal(0, await CountAsync(factory.Services, "Cases"));

        // The same operation id and the same rendered version are re-submitted.
        // The correction replays rather than running again, so there is exactly
        // one correction in permanent history even though the operator pressed
        // the button twice.
        using var retried = await PostCreateAsync(client, form, KeyedFields());

        Assert.Equal(HttpStatusCode.Redirect, retried.StatusCode);
        _ = AssertCaseRedirect(retried);
        Assert.Equal(1, await CountAsync(factory.Services, "Cases"));
        Assert.Equal(1, await CountEventsAsync(factory.Services, "intake_resolved"));
    }

    [Fact]
    public async Task CreateReplaysTheCommittedAddressBeforeRetryingAcceptance()
    {
        using var baseFactory = new IntakeWebApplicationFactory();
        var failing = new FailFirstStaffCreateAllocation();
        using var factory = baseFactory.WithWebHostBuilder(builder =>
            builder.ConfigureServices(services =>
            {
                services.RemoveAll<IAllocateIntake>();
                services.AddScoped<IAllocateIntake>(
                    provider => failing.Wrap(
                        ActivatorUtilities.CreateInstance<AllocateIntake>(provider)));
            }));
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            AllowAutoRedirect = false,
            BaseAddress = new Uri("https://localhost:7139")
        });
        var receipt = await CreateBareReceiptAsync(factory.Services);
        await SeedPrincipalAsync(factory.Services, PrincipalCode);
        var startingVersion = await ReadReceiptVersionAsync(factory.Services, receipt.Id);

        var form = await OpenCreateScreenAsync(client, receipt.Id);
        using var failed = await PostCreateAsync(client, form, KeyedFields());
        Assert.Equal(HttpStatusCode.OK, failed.StatusCode);
        // The draft and address have both committed before acceptance faults.
        Assert.Equal(startingVersion + 2, await ReadReceiptVersionAsync(factory.Services, receipt.Id));

        using var retried = await PostCreateAsync(client, form, KeyedFields());

        _ = AssertCaseRedirect(retried);
        // Replaying the address uses its original operation/version and does
        // not write it twice; acceptance consumes the returned address version.
        Assert.Equal(startingVersion + 3, await ReadReceiptVersionAsync(factory.Services, receipt.Id));
        Assert.Equal(1, await CountAsync(factory.Services, "Cases"));
    }

    [Fact]
    public async Task SupplyingAnAddressIsRefusedWhenExtractionFoundOne()
    {
        using var factory = new IntakeWebApplicationFactory();
        var receipt = await CreateReceiptWithExtractedAddressAsync(factory.Services);
        await using var scope = factory.Services.CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<IInspectionAddressResolutionStore>();

        // Where the document did say where the vehicle is, a person has to look
        // at that and accept or correct it. Letting a typed value quietly
        // displace extracted evidence is how an unexamined address gets onto a
        // case.
        var refusal = await Assert.ThrowsAsync<InvalidOperationException>(
            () => store.ResolveAsync(
                new(
                    receipt.Id,
                    receipt.Version,
                    null,
                    InspectionAddressStaffDecision.SupplyAddress,
                    "9 Somewhere Else, Elsewhereton",
                    StaffActor,
                    Guid.NewGuid(),
                    "supply-over-suggestion"),
                CancellationToken.None));

        Assert.Equal(
            "An extracted inspection-address suggestion must be accepted or corrected, not replaced.",
            refusal.Message);
    }

    [Fact]
    public async Task ASuppliedAddressCannotBeTheImageBasedAssessmentMode()
    {
        using var factory = new IntakeWebApplicationFactory();
        var receipt = await CreateDraftedReceiptAsync(factory.Services);
        await using var scope = factory.Services.CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<IInspectionAddressResolutionStore>();

        // The assessment mode is something an instruction says, never something
        // an operator can type their way into.
        await Assert.ThrowsAsync<ArgumentException>(
            () => store.ResolveAsync(
                new(
                    receipt.Id,
                    receipt.Version,
                    null,
                    InspectionAddressStaffDecision.SupplyAddress,
                    "image based assessment",
                    StaffActor,
                    Guid.NewGuid(),
                    "supply-mode"),
                CancellationToken.None));
    }

    [Fact]
    public async Task ASuppliedAddressReplaysUnderItsOwnOperationIdentifier()
    {
        using var factory = new IntakeWebApplicationFactory();
        var receipt = await CreateDraftedReceiptAsync(factory.Services);
        await using var scope = factory.Services.CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<IInspectionAddressResolutionStore>();
        var operationId = Guid.NewGuid();
        InspectionAddressResolutionRequest Request(long version) => new(
            receipt.Id,
            version,
            null,
            InspectionAddressStaffDecision.SupplyAddress,
            "1 Example Street, Exampleton EX1 1EX",
            StaffActor,
            operationId,
            "supply-replay");

        var first = await store.ResolveAsync(Request(receipt.Version), CancellationToken.None);
        // A supplied resolution persists no fingerprint, so the replay check
        // must not compare one; if it did, every repeat would throw instead of
        // returning what it already wrote.
        var replay = await store.ResolveAsync(Request(receipt.Version), CancellationToken.None);

        Assert.Equal(InspectionAddressResolutionState.Supplied, first.State);
        Assert.Equal(InspectionAddressResolutionState.Supplied, replay.State);
        Assert.Equal(first.ResolvedValue, replay.ResolvedValue);
        Assert.Equal(first.ReceiptVersion, replay.ReceiptVersion);
    }

    [Fact]
    public async Task SuppliedAddressIsSupersededWhenAReevaluationProducesASuggestion()
    {
        using var factory = new IntakeWebApplicationFactory();
        var receipt = await CreateDraftedReceiptAsync(factory.Services);
        await using var scope = factory.Services.CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<IInspectionAddressResolutionStore>();
        await store.ResolveAsync(
            new(
                receipt.Id,
                receipt.Version,
                null,
                InspectionAddressStaffDecision.SupplyAddress,
                "1 Example Street, Exampleton EX1 1EX",
                StaffActor,
                Guid.NewGuid(),
                "supply-superseded"),
            CancellationToken.None);
        var supplied = await store.GetAsync(receipt.Id, CancellationToken.None);
        Assert.Equal(InspectionAddressResolutionState.Supplied, supplied!.State);

        // A supplied address answers the absence of evidence. When a later
        // re-evaluation finds some, that absence is no longer true, so the
        // supplied value is superseded and staff are made to look again rather
        // than a case being created against a hand-typed address the source now
        // contradicts.
        await AddExtractedAddressCandidateAsync(factory.Services, receipt.Id);
        var reread = await store.GetAsync(receipt.Id, CancellationToken.None);

        Assert.Equal(InspectionAddressResolutionState.Suggested, reread!.State);
        Assert.Null(reread.ResolvedValue);
    }

    [Fact]
    public async Task CreateScreenRefusesAnItemThatAlreadyHasACase()
    {
        using var factory = new IntakeWebApplicationFactory();
        using var client = IntakeWebDriver.CreateClient(factory);
        var receipt = await CreateBareReceiptAsync(factory.Services);
        await SeedPrincipalAsync(factory.Services, PrincipalCode);
        var form = await OpenCreateScreenAsync(client, receipt.Id);
        using var created = await PostCreateAsync(client, form, KeyedFields());
        var caseId = AssertCaseRedirect(created);

        // A reference is allocated once and never reused, so opening the screen
        // again shows the case rather than offering a second one.
        using var reopened = await client.GetAsync($"/Cases/Create?receiptId={receipt.Id}");

        Assert.Equal(HttpStatusCode.Redirect, reopened.StatusCode);
        Assert.Equal($"/Cases/{caseId:D}", reopened.Headers.Location!.OriginalString);
        Assert.Equal(1, await CountAsync(factory.Services, "Cases"));
    }

    [Fact]
    public async Task CreateScreenIsReachableWhereverUploadIs()
    {
        // Creating a case is a staff action in every runtime profile, so the
        // route inherits no local-intake gate.
        using var factory = new IntakeWebApplicationFactory(
            "Development",
            localIntakeEnabled: false);
        using var client = IntakeWebDriver.CreateClient(factory);
        var receipt = await CreateBareReceiptAsync(factory.Services);

        using var createScreen = await client.GetAsync($"/Cases/Create?receiptId={receipt.Id}");

        Assert.Equal(HttpStatusCode.OK, createScreen.StatusCode);
    }

    private static Dictionary<string, string> KeyedFields() => new()
    {
        ["PrincipalCode"] = PrincipalCode,
        ["CaseType"] = CaseType.Inspection.ToString(),
        ["ClaimantName"] = "Hand Keyed Claimant",
        ["ClaimNumber"] = "HK-2031-001",
        ["VehicleRegistration"] = "AB12CDE",
        ["VehicleMake"] = "Example Make",
        ["VehicleModel"] = "Example Model",
        ["VehicleMileage"] = "12345",
        ["AccidentCircumstances"] = "Keyed circumstances from the retained document.",
        ["DateOfIncident"] = "2031-03-04",
        ["InspectionDate"] = "2031-03-20",
        ["InspectionAddress"] = "1 Example Street, Exampleton EX1 1EX",
        ["AddressChoice"] = nameof(Pegasus.Web.Pages.Cases.CreateModel.AddressChoiceKind.UseEnteredAddress)
    };

    private static async Task<CreateForm> OpenCreateScreenAsync(HttpClient client, Guid receiptId)
    {
        using var response = await client.GetAsync($"/Cases/Create?receiptId={receiptId}");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var html = await response.Content.ReadAsStringAsync();
        return new(
            html,
            new()
            {
                ["__RequestVerificationToken"] = AntiforgeryToken(html),
                ["ReceiptId"] = InputValue(html, "ReceiptId"),
                ["OperationId"] = InputValue(html, "OperationId"),
                ["ExpectedReceiptVersion"] = InputValue(html, "ExpectedReceiptVersion"),
                ["AddressSuggestionFingerprint"] = InputValue(html, "AddressSuggestionFingerprint"),
                ["RequiresAddressResolution"] = InputValue(html, "RequiresAddressResolution")
            });
    }

    private static async Task<CreateForm> OpenManualCaseScreenAsync(HttpClient client)
    {
        using var response = await client.GetAsync("/Cases/Create");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var html = await response.Content.ReadAsStringAsync();
        return new(
            html,
            new()
            {
                ["__RequestVerificationToken"] = AntiforgeryToken(html),
                ["IsManual"] = InputValue(html, "IsManual"),
                ["OperationId"] = InputValue(html, "OperationId")
            });
    }

    private static Task<HttpResponseMessage> PostCreateAsync(
        HttpClient client,
        CreateForm form,
        Dictionary<string, string> fields)
    {
        var payload = new Dictionary<string, string>(form.Values);
        foreach (var (key, value) in fields)
        {
            payload[key] = value;
        }

        return client.PostAsync("/Cases/Create?handler=Create", new FormUrlEncodedContent(payload));
    }

    private static Guid AssertCaseRedirect(HttpResponseMessage response)
    {
        if (response.StatusCode != HttpStatusCode.Redirect)
        {
            var body = response.Content.ReadAsStringAsync().GetAwaiter().GetResult();
            var summary = ValidationSummaryRegex().Matches(body)
                .Cast<Match>()
                .Select(match => match.Groups["text"].Value.Trim())
                .Where(text => text.Length > 0)
                .ToArray();
            Assert.Fail(
                $"Creating the case answered {(int)response.StatusCode} instead of redirecting. "
                + $"Messages: {string.Join(" | ", summary)}");
        }

        var location = response.Headers.Location!.OriginalString;
        Assert.True(
            Guid.TryParse(location.Split('/', StringSplitOptions.RemoveEmptyEntries).Last(), out var caseId),
            $"Creating a case should land on the case; it landed on '{location}'.");
        Assert.StartsWith("/Cases/", location, StringComparison.Ordinal);
        return caseId;
    }

    private static Task<IntakeReceipt> CreateBareReceiptAsync(IServiceProvider services) =>
        StoreReceiptAsync(services, fields: [], draft: null);

    /// <summary>
    /// A receipt that already carries a draft, for the store-level tests.
    /// </summary>
    /// <remarks>
    /// The resolution store refuses to resolve an address for a receipt with no
    /// instruction draft at all. That refusal is what forces the create screen
    /// to record the corrected draft before it touches the address, and these
    /// tests exercise the address step on its own.
    /// </remarks>
    private static Task<IntakeReceipt> CreateDraftedReceiptAsync(IServiceProvider services) =>
        StoreReceiptAsync(
            services,
            fields: [],
            draft: new(
                PrincipalCode,
                "Hand Keyed Claimant",
                "HK-2031-001",
                "AB12CDE",
                "Example Make",
                "Example Model",
                12345L,
                "Keyed circumstances from the retained document.",
                new DateOnly(2031, 3, 4),
                null));

    private static Task<IntakeReceipt> CreateReceiptWithExtractedAddressAsync(
        IServiceProvider services) =>
        StoreReceiptAsync(
            services,
            [
                new(
                    "Inspection address",
                    "4 Extracted Road, Extracton",
                    [new(
                        "4 Extracted Road, Extracton",
                        IntakeEvidenceSource.PdfContent,
                        "retained create-screen test evidence")],
                    IsDefaulted: false,
                    HasConflict: false)
            ],
            draft: null);

    /// <summary>
    /// A receipt that needs sorting and, by default, carries no extracted
    /// address evidence at all: the hand-keyed case.
    /// </summary>
    private static async Task<IntakeReceipt> StoreReceiptAsync(
        IServiceProvider services,
        IReadOnlyList<InstructionReviewField> fields,
        InstructionDraft? draft,
        IReadOnlyList<IntakeAssetRecord>? assets = null,
        MailClassificationResult? classification = null,
        string extractionPolicyKey = "create_screen_test_policy")
    {
        var token = Guid.NewGuid().ToString("N");
        var sourceHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(token)));
        await using var scope = services.CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<IIntakeReceiptStore>();
        return await store.StoreAsync(
            new(
                "hand-keyed-instruction.pdf",
                "application/pdf",
                1,
                sourceHash,
                new(IntakeSourceChannel.ManualUpload, token),
                RecordedAtUtc,
                RecordedAtUtc,
                "Create screen test",
                IntakeDecision.NeedsSorting,
                "Needs staff sorting",
                [],
                fields,
                draft,
                [],
                null,
                null,
                "create_screen_test_reader",
                "1",
                extractionPolicyKey,
                1,
                assets,
                MailClassificationDecision: classification),
            CancellationToken.None);
    }

    private static async Task SeedPrincipalAsync(IServiceProvider services, string principalCode)
    {
        if (principalCode == QdosPrincipal.Code)
        {
            _ = await SeededPrincipals.QdosAsync(services);
            return;
        }

        var organizationId = Guid.NewGuid();
        var lineageId = Guid.NewGuid();
        var principalId = Guid.NewGuid();
        await using var scope = services.CreateAsyncScope();
        var contextFactory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>();
        await using var context = await contextFactory.CreateDbContextAsync();
        await context.Database.ExecuteSqlInterpolatedAsync(
            $"INSERT INTO Organizations (Role, Id, Name, Version) VALUES (N'principal', {organizationId}, {"Hand-keyed provider"}, {0L})");
        await context.Database.ExecuteSqlInterpolatedAsync(
            $"INSERT INTO PrincipalSequenceLineages (Id, CreatedAtUtc) VALUES ({lineageId}, {RecordedAtUtc})");
        await context.Database.ExecuteSqlInterpolatedAsync(
            $"""
            INSERT INTO Principals
                (Id, OrganizationId, Code, SequenceLineageId, PredecessorId, SuccessorId, IsActive, Version)
            VALUES
                ({principalId}, {organizationId}, {principalCode}, {lineageId}, NULL, NULL, {true}, {0L})
            """);
    }

    private static async Task<Guid> SeedClaimSourceAsync(IServiceProvider services)
    {
        var claimSourceId = Guid.NewGuid();
        await using var scope = services.CreateAsyncScope();
        var contacts = scope.ServiceProvider.GetRequiredService<IContactDirectoryAdministration>();
        _ = await contacts.SaveAsync(
            new(
                StaffActor,
                claimSourceId,
                0,
                "Manual guidance Claim Source",
                "source@example.test",
                "01234 567890",
                null,
                null,
                true,
                ContactRole.ClaimSource,
                null,
                CaseInspectionMode.PhysicalAddress,
                [],
                "seed-manual-claim-source"),
            CancellationToken.None);
        return claimSourceId;
    }

    /// <summary>
    /// Puts an extracted inspection-address candidate on a receipt that had
    /// none, standing in for a re-evaluation under a policy that now finds one.
    /// </summary>
    private static async Task AddExtractedAddressCandidateAsync(
        IServiceProvider services,
        Guid receiptId)
    {
        const string fieldsJson =
            """
            {"version":1,"data":[{"name":"Inspection address","suggestedValue":"7 Later Lane, Latertown",
            "candidates":[{"value":"7 Later Lane, Latertown","source":"pdf_content",
            "sourceLabel":"retained create-screen test evidence"}],"isDefaulted":false,"hasConflict":false}]}
            """;
        await using var scope = services.CreateAsyncScope();
        var contextFactory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>();
        await using var context = await contextFactory.CreateDbContextAsync();
        var updated = await context.Database.ExecuteSqlInterpolatedAsync(
            $"UPDATE IntakeReceipts SET FieldsJson = {fieldsJson.ReplaceLineEndings(string.Empty)} WHERE Id = {receiptId}");
        Assert.Equal(1, updated);
    }

    private static async Task<InspectionAddressResolutionSnapshot> ReadAddressSnapshotAsync(
        IServiceProvider services,
        Guid receiptId)
    {
        await using var scope = services.CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<IInspectionAddressResolutionStore>();
        var snapshot = await store.GetAsync(receiptId, CancellationToken.None);
        Assert.NotNull(snapshot);
        return snapshot!;
    }

    private static Task<string> ReadEvidenceJsonAsync(IServiceProvider services, Guid receiptId) =>
        ScalarAsync<string>(
            services,
            $"SELECT EvidenceJson FROM IntakeReceipts WHERE Id = '{receiptId:D}'");

    private static async Task<(string EventKind, string ActorSubjectId)> ReadAddressHistoryAsync(
        IServiceProvider services,
        Guid receiptId)
    {
        var kind = await ScalarAsync<string>(
            services,
            $"""
            SELECT TOP 1 EventKind FROM ActionHistory
            WHERE AggregateId = '{receiptId:D}' AND EventKind LIKE 'inspection_address_%'
            """);
        var subject = await ScalarAsync<string>(
            services,
            $"""
            SELECT TOP 1 ActorSubjectId FROM ActionHistory
            WHERE AggregateId = '{receiptId:D}' AND EventKind LIKE 'inspection_address_%'
            """);
        return (kind, subject);
    }

    private static Task<string> ReadInspectionAddressSourceKindAsync(
        IServiceProvider services,
        Guid caseId) =>
        ScalarAsync<string>(
            services,
            $"""
            SELECT TOP 1 SourceKind FROM CaseDataFields
            WHERE WorkId = '{caseId:D}'
                AND FieldName = 'inspection_address'
                AND ValueKind = 'confirmed'
            """);

    private static Task<T> ReadCaseColumnAsync<T>(
        IServiceProvider services,
        Guid caseId,
        string columnName)
    {
        var allowed = columnName switch
        {
            "Type" or "Reference" or "AuditReference" or "StandaloneAuditAssessment" => columnName,
            _ => throw new ArgumentOutOfRangeException(nameof(columnName))
        };
        return ScalarAsync<T>(services, $"SELECT [{allowed}] FROM Cases WHERE Id = '{caseId:D}'");
    }

    private static Task<long> ReadReceiptVersionAsync(IServiceProvider services, Guid receiptId) =>
        ScalarAsync<long>(
            services,
            $"SELECT Version FROM IntakeReceipts WHERE Id = '{receiptId:D}'");

    private static async Task AdvanceReceiptVersionAsync(IServiceProvider services, Guid receiptId)
    {
        await using var scope = services.CreateAsyncScope();
        var contextFactory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>();
        await using var context = await contextFactory.CreateDbContextAsync();
        var updated = await context.Database.ExecuteSqlInterpolatedAsync(
            $"UPDATE IntakeReceipts SET Version = Version + 1 WHERE Id = {receiptId}");
        Assert.Equal(1, updated);
    }

    /// <summary>
    /// How many permanent history rows of one kind the receipt carries.
    /// </summary>
    /// <remarks>
    /// Counting the whole table conflates the corrected draft with the
    /// acceptance, which is what a replay test most needs to tell apart.
    /// </remarks>
    private static Task<int> CountEventsAsync(IServiceProvider services, string eventType)
    {
        var allowed = eventType switch
        {
            "intake_resolved" or "intake_accepted" => eventType,
            _ => throw new ArgumentOutOfRangeException(nameof(eventType))
        };
        return ScalarAsync<int>(
            services,
            $"SELECT COUNT(*) FROM IntakeMutationHistory WHERE EventType = '{allowed}'");
    }

    private static Task<int> CountAsync(IServiceProvider services, string tableName)
    {
        var allowed = tableName switch
        {
            "Cases" or "CaseIntakeLinks" or "CaseSequences" or "IntakeMutationHistory"
                or "IntakeAllocationAttempts" => tableName,
            _ => throw new ArgumentOutOfRangeException(nameof(tableName))
        };
        return ScalarAsync<int>(services, $"SELECT COUNT(*) FROM [{allowed}]");
    }

    private static async Task<T> ScalarAsync<T>(IServiceProvider services, string sql)
    {
        await using var scope = services.CreateAsyncScope();
        var contextFactory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>();
        await using var context = await contextFactory.CreateDbContextAsync();
        await context.Database.OpenConnectionAsync();
        try
        {
            await using var command = context.Database.GetDbConnection().CreateCommand();
            command.CommandText = sql;
            var value = await command.ExecuteScalarAsync();
            Assert.NotNull(value);
            return (T)Convert.ChangeType(value!, typeof(T), CultureInfo.InvariantCulture);
        }
        finally
        {
            await context.Database.CloseConnectionAsync();
        }
    }

    private static string AntiforgeryToken(string html) =>
        InputValue(html, "__RequestVerificationToken");

    private static string InputValue(string html, string name)
    {
        var match = InputTagRegex().Matches(html)
            .Cast<Match>()
            .FirstOrDefault(candidate => string.Equals(
                WebUtility.HtmlDecode(candidate.Groups["name"].Value),
                name,
                StringComparison.Ordinal));
        Assert.True(match is not null, $"The create form must render input '{name}'.");
        return WebUtility.HtmlDecode(match!.Groups["value"].Value);
    }

    [GeneratedRegex(
        "<input\\b(?=[^>]*\\bname=\"(?<name>[^\"]+)\")(?=[^>]*\\bvalue=\"(?<value>[^\"]*)\")[^>]*>",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex InputTagRegex();

    [GeneratedRegex(
        "<li>(?<text>[^<]*)</li>",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ValidationSummaryRegex();

    private sealed record CreateForm(string Html, Dictionary<string, string> Values);

    /// <summary>
    /// Fails the first address resolution and then delegates, so a submit can
    /// be interrupted between the corrected draft and the address.
    /// </summary>
    private sealed class FailFirstAddressResolutionStore
    {
        private int attempts;

        public IInspectionAddressResolutionStore Wrap(IInspectionAddressResolutionStore inner) =>
            new Wrapper(this, inner);

        private sealed class Wrapper(
            FailFirstAddressResolutionStore owner,
            IInspectionAddressResolutionStore inner) : IInspectionAddressResolutionStore
        {
            public Task<InspectionAddressResolutionSnapshot?> GetAsync(
                Guid intakeReceiptId,
                CancellationToken cancellationToken) =>
                inner.GetAsync(intakeReceiptId, cancellationToken);

            public Task<InspectionAddressResolutionSnapshot> ResolveAsync(
                InspectionAddressResolutionRequest request,
                CancellationToken cancellationToken) =>
                Interlocked.Increment(ref owner.attempts) == 1
                    ? Task.FromException<InspectionAddressResolutionSnapshot>(
                        new InvalidOperationException("Injected mid-sequence failure."))
                    : inner.ResolveAsync(request, cancellationToken);
        }
    }

    private sealed class FailFirstStaffCreateAllocation
    {
        private int attempts;

        public IAllocateIntake Wrap(IAllocateIntake inner) => new Wrapper(this, inner);

        private sealed class Wrapper(
            FailFirstStaffCreateAllocation owner,
            IAllocateIntake inner) : IAllocateIntake
        {
            public Task<IntakeAllocationResult?> AttemptAutomaticAsync(
                IntakeReceipt receipt,
                Guid evaluationId,
                CancellationToken cancellationToken = default) =>
                inner.AttemptAutomaticAsync(receipt, evaluationId, cancellationToken);

            public Task<IntakeAllocationResult> AttemptStaffCreateAsync(
                AcceptIntakeRequest request,
                CancellationToken cancellationToken = default) =>
                Interlocked.Increment(ref owner.attempts) == 1
                    ? Task.FromException<IntakeAllocationResult>(
                        new InvalidOperationException("Injected post-address failure."))
                    : inner.AttemptStaffCreateAsync(request, cancellationToken);

            public Task<IntakeAllocationResult> RetryAsync(
                RetryIntakeAllocationRequest request,
                CancellationToken cancellationToken = default) =>
                inner.RetryAsync(request, cancellationToken);
        }
    }
}
