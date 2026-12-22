using System.Data.Common;
using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Pegasus.Core.Assessment;
using Pegasus.Core.Cases;
using Pegasus.Core.Documents;
using Pegasus.Core.Identity;
using Pegasus.Core.Intake;
using Pegasus.Core.Reports;
using Pegasus.Core.Vehicle;
using Pegasus.Core.Workflow;
using Pegasus.Web.Authentication;
using Pegasus.Web.Presentation;
using Pegasus.Infrastructure.Persistence;
using Xunit.Abstractions;
using static Pegasus.IntegrationTests.CaseWebTestSupport;

namespace Pegasus.IntegrationTests;

/// <summary>
/// Reproduces the pre-v1 incident through the composed Web host. The accepted
/// registration stays a Fact while the Case workspace records a corrected Make.
/// Details, the Cases queue and Search must all remain readable afterwards.
/// </summary>
[Trait("Category", "SqlServer")]
public sealed class CaseVehicleSaveWebTests(ITestOutputHelper output)
{
    [Fact]
    public async Task SavingThenClearingMakeKeepsAcceptedRegistrationAndCaseSurfacesReadable()
    {
        using var factory = new IntakeWebApplicationFactory(
            useIntegrationTestAuthentication: true);
        await AllocationTestData.SeedPrincipalAsync(factory.Services, QdosPrincipal.Code);
        var receipt = await AllocationTestData.StoreDefinitiveReceiptAsync(
            factory.Services,
            CaseType.Inspection,
            QdosPrincipal.Code);
        await SeedAcceptedWorkspaceValuesAsync(factory.Services, receipt.Id);
        var actor = ActionActor.Staff(
            DevelopmentOfflineIdentity.AdministratorId,
            [StaffRole.Administrator]);
        await using var scope = factory.Services.CreateAsyncScope();
        var accepted = await scope.ServiceProvider.GetRequiredService<IAcceptIntake>()
            .ExecuteAsync(
                new(
                    receipt.Id,
                    0,
                    actor,
                    "accept-case-vehicle-save-web",
                    CaseType.Inspection,
                    QdosPrincipal.Code,
                    new(true, true),
                    AcceptedInspectionDeadline: new DateOnly(2031, 5, 20)),
                CancellationToken.None);
        var caseId = accepted.Identity.CaseId;

        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            AllowAutoRedirect = false,
            BaseAddress = new Uri("https://localhost:7139")
        });

        var available = await GetHtmlAsync(client, $"/Cases/{caseId:D}");
        using (var claim = await client.PostAsync(
                   $"/Cases/{caseId:D}?handler=ClaimLease",
                   Form(
                       AntiforgeryValue(available),
                       ("id", caseId.ToString("D")),
                       ("expectedVersion", InputValue(available, "expectedVersion")),
                       ("operationKey", InputValue(available, "operationKey")))))
        {
            Assert.Equal(HttpStatusCode.Redirect, claim.StatusCode);
        }

        var editing = await GetHtmlAsync(client, $"/Cases/{caseId:D}");
        Assert.Equal("AB12CDE", InputValue(editing, "vehicleRegistration"));
        Assert.Equal(string.Empty, InputValue(editing, "vehicleMake"));
        var before = await scope.ServiceProvider.GetRequiredService<ICaseDataQueries>()
            .GetAsync(caseId, CaseWorkSelector.Current, CancellationToken.None);
        Assert.NotNull(before);
        Assert.Equal("Jane Example", before!.Claimant.Name.Fact?.Value);
        Assert.Equal("QDOS-123", before.Claim.Number.Fact?.Value);
        Assert.Equal(CaseDataSourceKind.IntakeEvidence, before.Claimant.Name.Fact?.Source.Kind);
        Assert.Equal(CaseDataSourceKind.IntakeEvidence, before.Claim.Number.Fact?.Source.Kind);
        using (var save = await client.PostAsync(
                   $"/Cases/{caseId:D}?handler=Save",
                   Form(
                       AntiforgeryValue(editing),
                       CurrentCaseSaveValues(editing, caseId))))
        {
            Assert.Equal(HttpStatusCode.Redirect, save.StatusCode);
        }

        var clearing = await GetHtmlAsync(client, $"/Cases/{caseId:D}");
        Assert.Contains("data-case-editing=\"true\"", clearing, StringComparison.Ordinal);
        Assert.Equal("Ford", InputValue(clearing, "vehicleMake"));
        using (var clear = await client.PostAsync(
                   $"/Cases/{caseId:D}?handler=Save",
                   Form(
                       AntiforgeryValue(clearing),
                       CurrentCaseSaveValues(
                           clearing,
                           caseId,
                           vehicleMake: string.Empty,
                           reason: "Cleared an incorrectly recorded vehicle make."))))
        {
            Assert.Equal(HttpStatusCode.Redirect, clear.StatusCode);
        }

        var unchanged = await GetHtmlAsync(client, $"/Cases/{caseId:D}");
        Assert.Contains("data-case-editing=\"true\"", unchanged, StringComparison.Ordinal);
        Assert.Equal(string.Empty, InputValue(unchanged, "vehicleMake"));
        using (var save = await client.PostAsync(
                   $"/Cases/{caseId:D}?handler=Save",
                   Form(
                       AntiforgeryValue(unchanged),
                       CurrentCaseSaveValues(
                           unchanged,
                           caseId,
                           vehicleMake: string.Empty,
                           reason: "Recorded vehicle facts remain unchanged."))))
        {
            Assert.Equal(HttpStatusCode.Redirect, save.StatusCode);
        }

        var details = await GetHtmlAsync(client, $"/Cases/{caseId:D}");
        Assert.Contains("AB12CDE", details, StringComparison.Ordinal);
        var vehicle = await GetHtmlAsync(client, $"/Cases/{caseId:D}?section=vehicle");
        Assert.Contains("AB12CDE", vehicle, StringComparison.Ordinal);

        var cases = await GetHtmlAsync(client, $"/Cases?tab=review&selected={caseId:D}");
        Assert.Contains(caseId.ToString("D"), cases, StringComparison.Ordinal);

        var search = await GetHtmlAsync(client, "/Search?registration=AB12CDE");
        Assert.Contains(caseId.ToString("D"), search, StringComparison.Ordinal);

        var data = await scope.ServiceProvider.GetRequiredService<ICaseDataQueries>()
            .GetAsync(caseId, CaseWorkSelector.Current, CancellationToken.None);
        var evidence = await scope.ServiceProvider.GetRequiredService<IVehicleEvidenceQueries>()
            .GetAsync(caseId, CancellationToken.None);
        Assert.NotNull(data);
        Assert.Equal(before.Claimant, data!.Claimant);
        Assert.Equal(before.Claim, data.Claim);
        Assert.Equal(before.Accident, data.Accident);
        Assert.Equal(before.Instruction, data.Instruction);
        Assert.Equal(before.Inspection, data.Inspection);
        Assert.Equal("AB12CDE", data!.Vehicle.Registration.Fact?.Value);
        Assert.Null(data.Vehicle.Registration.Confirmed);
        Assert.Equal(before.Vehicle.Model, data.Vehicle.Model);
        Assert.Equal(before.Vehicle.Mileage, data.Vehicle.Mileage);
        Assert.Equal(before.Vehicle.MileageUnit, data.Vehicle.MileageUnit);
        Assert.Null(data.Vehicle.Make.Confirmed);
        Assert.NotNull(evidence);
        Assert.Null(evidence!.Confirmed);
    }

    /// <summary>
    /// What the Case page costs in SQL commands in an edit session, and what one
    /// accepted single-field save costs, against the real stores (Roadmap Lane
    /// D, parts D2 and D5). Every save-as-you-go commit is that save followed by
    /// the page, so both are the price of one field. Both counts are ceilings,
    /// so growth in either is seen, and a failure lists every command sent.
    /// </summary>
    [Fact]
    public async Task TheCasePageInAnEditSessionAndOneAcceptedSaveSendTheirPinnedStatements()
    {
        var counter = new SqlStatementCounter();
        using var factory = new IntakeWebApplicationFactory(
            "Development", true, useIntegrationTestAuthentication: true, commandInterceptor: counter);
        var caseId = await AcceptCaseAsync(
            factory, "accept-case-statement-count", withMileage: false);
        using var client = IntakeWebDriver.CreateClient(factory);
        await ClaimLeaseAsync(client, caseId, await GetHtmlAsync(client, $"/Cases/{caseId:D}"));
        // The first render of each shape pays one-off work; the counts are later ones.
        _ = await GetHtmlAsync(client, $"/Cases/{caseId:D}");

        counter.Reset();
        var editing = await GetHtmlAsync(client, $"/Cases/{caseId:D}");
        var pageCommands = counter.Count;
        var pageDescription = counter.Describe();
        output.WriteLine($"Case page in edit session: {pageCommands} SQL statements.");
        var aiJobReads = counter.CountMentioning("[AiJobs]");
        var vehicleObservationReads = counter.CountMentioning("[VehicleLookupObservations]");
        Assert.Contains("data-case-editing=\"true\"", editing, StringComparison.Ordinal);

        counter.Reset();
        using (var save = await client.PostAsync(
                   $"/Cases/{caseId:D}?handler=Save",
                   Form(
                       AntiforgeryValue(editing),
                       CurrentCaseSaveValues(
                           editing,
                           caseId,
                           vehicleMake: "Vauxhall",
                           reason: "Statement count fixture."))))
        {
            Assert.Equal(HttpStatusCode.Redirect, save.StatusCode);
        }
        var saveCommands = counter.Count;
        var saveDescription = counter.Describe();
        // The save keeps the session's lease and issues its next token in its own
        // transaction: no claim follows it, so no lease operation is written
        // and the Case's workflow row is locked once, by the save.
        var leaseOperationWrites = counter.CountContaining("INSERT", "[CaseEditLeaseOperations]");
        var workflowLocks = counter.CountContaining("[CaseWorkflows] WITH (UPDLOCK");

        Assert.True(
            pageCommands <= CasePageCommands,
            $"The Case page in an edit session sent {pageCommands} SQL commands; at most {CasePageCommands} are allowed."
            + Environment.NewLine + pageDescription);
        // One read of the research jobs, and the two valuation reads that carry the
        // current-vehicle test inside their own statement: no statement was added
        // (the count above holds), three mention the table.
        Assert.Equal(3, aiJobReads);
        Assert.Equal(1, vehicleObservationReads);
        Assert.True(
            saveCommands <= CaseSaveCommands,
            $"One accepted save sent {saveCommands} SQL commands; at most {CaseSaveCommands} are allowed."
            + Environment.NewLine + saveDescription);
        Assert.True(
            leaseOperationWrites == 0,
            $"A session save wrote {leaseOperationWrites} lease operations; it claims nothing after it."
            + Environment.NewLine + saveDescription);
        Assert.True(
            workflowLocks <= 1,
            $"A session save locked the Case's workflow {workflowLocks} times; the save's own lock is the only one."
            + Environment.NewLine + saveDescription);
    }

    /// <summary>
    /// 37 before #1950. The measured GET is the second under a lease, so the
    /// reference data the page reads is already kept: the labour-rate cards,
    /// the unroadworthy bank, the sign-off list, the Claim Source list, the
    /// Repairer list and the Send to AI switch (six statements) are no longer
    /// sent, so 37 - 6 = 31. The Valuation section, drawn in an edit session,
    /// reads the Case's market research submissions in one statement when it
    /// has none (issue 2166, 27 November 2026): 31 + 1 = 32. The frame also
    /// reads the open task that takes over the Next action, one statement,
    /// which fitted within that ceiling. The Case's alerts and pinned notes
    /// are one more statement: 32 + 1 = 33. The Vehicle section's Mileage
    /// source list, drawn in an edit session, is one statement for a work with
    /// no mileage ledger rows (this fixture's), which fits within that
    /// ceiling (32 measured). Matching unassigned Vehicle images on the Case's
    /// registration adds one indexed read on [ImageIntakes]: 33 + 1 = 34. The
    /// Settlement section, drawn in an edit session, reads the Case's
    /// Principal's salvage matrix in one statement so the page can show the
    /// matrix's figure before Save (15 December 2026): 34 + 1 = 35. It
    /// is a ceiling;
    /// if a reference read still runs, the failure's
    /// <see cref="SqlStatementCounter.Describe"/> output in CI names it and
    /// corrects this figure.
    /// </summary>
    private const int CasePageCommands = 35;

    /// <summary>
    /// #1950: a read-only open of a Case sends no reference read once the first
    /// open has kept them. The fixture's default sign-off Engineer makes the
    /// page resolve a signatory (the Case names none, so the resolver takes the
    /// default), so the cold open reads the sign-off list and that Engineer's
    /// signature; the warm open reads neither, nor anything else that names the
    /// signature column.
    /// </summary>
    [Fact]
    public async Task TheReadOnlyCasePageReadsNoReferenceDataOnceWarm()
    {
        var counter = new SqlStatementCounter();
        using var factory = new IntakeWebApplicationFactory(
            "Development", true, useIntegrationTestAuthentication: true, commandInterceptor: counter);
        var caseId = await AcceptCaseAsync(
            factory, "accept-case-read-only-warm", withMileage: false);
        await SeedDefaultSignOffEngineerAsync(factory.Services);
        using var client = IntakeWebDriver.CreateClient(factory);

        counter.Reset();
        _ = await GetHtmlAsync(client, $"/Cases/{caseId:D}");
        var coldSignatureMentions = counter.CountMentioning("[SignOffSignature]");
        var coldDescription = counter.Describe();

        counter.Reset();
        var readOnly = await GetHtmlAsync(client, $"/Cases/{caseId:D}");
        var warmCommands = counter.Count;
        var warmDescription = counter.Describe();
        output.WriteLine($"Warm read-only Case page: {warmCommands} SQL statements.");
        var warmSignatureMentions = counter.CountMentioning("[SignOffSignature]");

        Assert.True(
            coldSignatureMentions >= 1,
            "The cold Case page read neither the sign-off list nor the signature." + Environment.NewLine + coldDescription);
        Assert.DoesNotContain("data-case-editing=\"true\"", readOnly, StringComparison.Ordinal);
        Assert.True(
            warmCommands <= ReadOnlyCasePageCommands,
            $"The warm read-only Case page sent {warmCommands} SQL commands; at most {ReadOnlyCasePageCommands} are allowed."
            + Environment.NewLine + warmDescription);
        Assert.Equal(0, warmSignatureMentions);
    }

    /// <summary>
    /// A ceiling set by arithmetic, not measured: the edit-session figure
    /// (<see cref="CasePageCommands"/>, 35), less the salvage matrix and the
    /// Claim Source and Repairer lists the read-only page does not read (32), less the market research
    /// submissions of the Valuation section it does not draw until it is
    /// reached (31), plus one for the signature read the fixture's sign-off
    /// Engineer adds to a cold page (32). The frame's read of the open task that
    /// takes over the Next action is one statement within it. The first CI run's
    /// <see cref="SqlStatementCounter.Describe"/> output corrects it.
    /// </summary>
    private const int ReadOnlyCasePageCommands = 32;

    /// <summary>
    /// #1950: the Repairer list the edit-session page reads is one statement
    /// whatever its length. Each seed goes through the contact writer, which
    /// evicts the kept list, so both measured opens read it cold and growth
    /// with the rows would show; the open after them reads it kept. The second
    /// three are linked to the Case's Principal, read in that same statement,
    /// and are drawn first under its code with the others under their own
    /// heading.
    /// </summary>
    [Fact]
    public async Task TheCasePageInAnEditSessionReadsTheSameForThreeRepairersAndSix()
    {
        var counter = new SqlStatementCounter();
        using var factory = new IntakeWebApplicationFactory(
            "Development", true, useIntegrationTestAuthentication: true, commandInterceptor: counter);
        var caseId = await AcceptCaseAsync(
            factory, "accept-case-repairer-rows", withMileage: false);
        using var client = IntakeWebDriver.CreateClient(factory);
        await ClaimLeaseAsync(client, caseId, await GetHtmlAsync(client, $"/Cases/{caseId:D}"));
        // The first render of each shape pays one-off work; the counts are later ones.
        _ = await GetHtmlAsync(client, $"/Cases/{caseId:D}");
        Guid[] repairerIds = [.. Enumerable.Range(0, 6).Select(_ => Guid.NewGuid())];

        await SeedRepairersAsync(factory.Services, repairerIds[..3]);
        counter.Reset();
        _ = await GetHtmlAsync(client, $"/Cases/{caseId:D}");
        var withThree = counter.Count;
        var withThreeDescription = counter.Describe();

        var (principalId, principalCode) = await CasePrincipalAsync(factory.Services, caseId);
        await SeedRepairersAsync(factory.Services, repairerIds[3..], principalId);
        counter.Reset();
        var withSixHtml = await GetHtmlAsync(client, $"/Cases/{caseId:D}");
        var withSix = counter.Count;
        var withSixDescription = counter.Describe();

        counter.Reset();
        _ = await GetHtmlAsync(client, $"/Cases/{caseId:D}");
        var warm = counter.Count;
        var warmDescription = counter.Describe();

        Assert.True(
            withThree == withSix,
            $"The Case page grew with the Repairer rows: {withThree} commands for three and {withSix} for six."
            + Environment.NewLine + withThreeDescription
            + Environment.NewLine + "---" + Environment.NewLine + withSixDescription);
        var repairerSelect = Regex.Match(
            withSixHtml,
            "<select id=\"repairer-directory\"[^>]*>.*?</select>",
            RegexOptions.Singleline | RegexOptions.CultureInvariant);
        Assert.True(repairerSelect.Success, "The Case page in an edit session must render the Repairer select.");
        foreach (var repairerId in repairerIds)
        {
            Assert.Contains($"value=\"{repairerId:D}\"", repairerSelect.Value, StringComparison.Ordinal);
        }
        var linkedHeading = repairerSelect.Value.IndexOf(
            $"<optgroup label=\"{principalCode}\">", StringComparison.Ordinal);
        var othersHeading = repairerSelect.Value.IndexOf(
            $"<optgroup label=\"{OperatorLabels.CaseWorkspace.OtherRepairers}\">", StringComparison.Ordinal);
        Assert.True(
            linkedHeading >= 0 && othersHeading > linkedHeading,
            "The Repairers linked to the Case's Principal come first under its code, then the others.");
        foreach (var linkedId in repairerIds[3..])
        {
            Assert.InRange(
                repairerSelect.Value.IndexOf($"value=\"{linkedId:D}\"", StringComparison.Ordinal),
                linkedHeading,
                othersHeading);
        }
        foreach (var otherId in repairerIds[..3])
        {
            Assert.True(
                repairerSelect.Value.IndexOf($"value=\"{otherId:D}\"", StringComparison.Ordinal) > othersHeading,
                "A Repairer not linked to the Case's Principal is drawn under the others' heading.");
        }
        Assert.True(
            warm < withSix,
            $"The Case page sent {warm} SQL commands with the directory lists kept, no fewer than the {withSix} it sent reading them."
            + Environment.NewLine + warmDescription);
    }

    /// <summary>
    /// The page's alert and pin acts post without a lease, and each alert beyond
    /// the first costs the Case page nothing: six read in the statements three do.
    /// </summary>
    [Fact]
    public async Task AlertActsPostWithoutALeaseAndThePageReadsSixInTheStatementsOfThree()
    {
        var counter = new SqlStatementCounter();
        using var factory = new IntakeWebApplicationFactory(
            "Development", true, useIntegrationTestAuthentication: true, commandInterceptor: counter);
        var caseId = await AcceptCaseAsync(factory, "accept-case-alerts", withMileage: false);
        using var client = IntakeWebDriver.CreateClient(factory);
        var page = await GetHtmlAsync(client, $"/Cases/{caseId:D}");
        var token = AntiforgeryValue(page);

        async Task PostAsync(string path, params (string Name, string Value)[] values)
        {
            using var response = await client.PostAsync(path, Form(token, values));
            Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        }

        async Task RaiseThreeAsync(int first)
        {
            foreach (var index in Enumerable.Range(first, 3))
            {
                await PostAsync(
                    $"/Cases/{caseId:D}?handler=RaiseCaseAlert",
                    ("operationKey", Guid.NewGuid().ToString("N")),
                    ("text", $"Alert fixture {index.ToString(CultureInfo.InvariantCulture)}"));
            }
            _ = await GetHtmlAsync(client, $"/Cases/{caseId:D}");
            counter.Reset();
            _ = await GetHtmlAsync(client, $"/Cases/{caseId:D}");
        }

        await RaiseThreeAsync(1);
        var withThree = counter.Count;
        await RaiseThreeAsync(4);
        var withSix = counter.Count;
        Assert.True(withThree == withSix, $"{withThree} commands for three alerts and {withSix} for six."
            + Environment.NewLine + counter.Describe());

        var dialog = await GetHtmlAsync(client, $"/Cases/{caseId:D}/Section?section=alerts");
        Assert.Contains("Alert fixture 1", dialog, StringComparison.Ordinal);
        Assert.Contains("handler=CancelCaseAlert", dialog, StringComparison.Ordinal);
        // The raiser has not acknowledged their own by raising it.
        Assert.Contains("handler=AcknowledgeCaseAlert", dialog, StringComparison.Ordinal);

        var alertId = Regex.Match(dialog, "data-cancel-alert=\"([^\"]+)\"").Groups[1].Value;
        await PostAsync(
            $"/Cases/{caseId:D}?handler=CancelCaseAlert",
            ("operationKey", Guid.NewGuid().ToString("N")),
            ("alertId", alertId),
            ("fromDialog", "true"));
        dialog = await GetHtmlAsync(client, $"/Cases/{caseId:D}/Section?section=alerts");
        Assert.Contains($"data-past-alert=\"{alertId}\"", dialog, StringComparison.Ordinal);

        await PostAsync(
            $"/Cases/{caseId:D}/Tasks?handler=AddNote",
            ("operationKey", Guid.NewGuid().ToString("N")),
            ("note", "Pinned fixture note."),
            ("pin", "true"));
        await using var scope = factory.Services.CreateAsyncScope();
        await using var context = await scope.ServiceProvider
            .GetRequiredService<IDbContextFactory<PegasusDbContext>>().CreateDbContextAsync();
        var noteId = (await context.CaseNotePins.AsNoTracking().SingleAsync(pin => pin.CaseId == caseId)).NoteId;
        await PostAsync(
            $"/Cases/{caseId:D}?handler=PinCaseNote",
            ("operationKey", Guid.NewGuid().ToString("N")),
            ("noteId", noteId.ToString("D")),
            ("pinned", "false"));
        Assert.Empty(await context.CaseNotePins.AsNoTracking().Where(pin => pin.CaseId == caseId).ToArrayAsync());
    }

    private static async Task<(Guid Id, string Code)> CasePrincipalAsync(IServiceProvider services, Guid caseId)
    {
        await using var scope = services.CreateAsyncScope();
        var contextFactory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>();
        await using var context = await contextFactory.CreateDbContextAsync();
        var principal = await context.Cases.AsNoTracking()
            .Where(item => item.Id == caseId)
            .Select(item => new { item.Principal.Id, item.Principal.Code })
            .SingleAsync();
        return (principal.Id, principal.Code);
    }

    private static async Task SeedRepairersAsync(
        IServiceProvider services,
        IEnumerable<Guid> repairerIds,
        Guid? linkedPrincipalId = null)
    {
        await using var scope = services.CreateAsyncScope();
        var administration = scope.ServiceProvider.GetRequiredService<IContactDirectoryAdministration>();
        var actor = ActionActor.Staff(
            DevelopmentOfflineIdentity.AdministratorId,
            [StaffRole.Administrator]);
        foreach (var repairerId in repairerIds)
        {
            var name = $"Repairer Rows Fixture {repairerId:N}";
            await administration.SaveAsync(
                new(
                    actor, repairerId, 0, name, null, null, null, null, true, ContactRole.Repairer, null,
                    CaseInspectionMode.PhysicalAddress,
                    linkedPrincipalId is { } principalId ? [principalId] : [],
                    $"case-repairer-rows:{repairerId:N}"),
                CancellationToken.None);
        }
    }

    /// <summary>
    /// One enabled default sign-off Engineer with a signature (the PNG
    /// signature bytes), written straight to the database so no account
    /// writer evicts anything.
    /// </summary>
    private static async Task SeedDefaultSignOffEngineerAsync(IServiceProvider services)
    {
        await using var scope = services.CreateAsyncScope();
        var contextFactory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>();
        await using var context = await contextFactory.CreateDbContextAsync();
        var engineerRole = await context.Roles.SingleAsync(role => role.NormalizedName == "ENGINEER");
        var staffId = Guid.NewGuid();
        var signature = new byte[] { 0x89, 0x50, 0x4e, 0x47, 0x0d, 0x0a, 0x1a, 0x0a };
        context.Users.Add(new PegasusIdentityUser
        {
            Id = staffId,
            UserName = $"read-only-signatory-{staffId:N}",
            NormalizedUserName = $"READ-ONLY-SIGNATORY-{staffId:N}",
            SecurityStamp = Guid.NewGuid().ToString("N"),
            ConcurrencyStamp = Guid.NewGuid().ToString("N"),
            IsEnabled = true,
            IsSignOffEngineer = true,
            IsDefaultSignOffEngineer = true,
            SignOffPrintedName = "Read Only Signatory",
            SignOffSignature = signature,
            SignOffSignatureDigest = Convert.ToHexStringLower(SHA256.HashData(signature))
        });
        context.UserRoles.Add(new IdentityUserRole<Guid> { UserId = staffId, RoleId = engineerRole.Id });
        await context.SaveChangesAsync();
    }

    /// <summary>
    /// 27 before #1951 (B3-04 brought it from 30 to 26, and the note's
    /// session read made it 27). The measured POST has no script header, so
    /// it is the save and what used to follow it. Now the committed save
    /// projects its answer from the rows it tracks, so its three post-commit
    /// re-reads (the snapshot, the workflow and the assessment fields; this
    /// fixture posts no estimate, so there is no estimate re-read) are gone:
    /// -3. Core passes the sign-off Engineers in, a kept list (#1950), so the
    /// store no longer reads them under its lock: -1. The save keeps the
    /// session's lease and issues its next token itself, so the reclaim
    /// that followed (the page's workflow read, the claim transaction's lock,
    /// its workflow read, two lease-operation replay probes and its write) is
    /// gone: -6. 27 - 3 - 1 - 6 = 17. What the Case is missing is decided by its
    /// Principal's workflow profile, read in one statement: 17 + 1 = 18. It is
    /// a ceiling; the failure's
    /// <see cref="SqlStatementCounter.Describe"/> output in CI names every
    /// command and corrects this figure.
    /// </summary>
    private const int CaseSaveCommands = 18;

    /// <summary>
    /// What a spec tab, New repair spec or Compare switch costs in SQL commands
    /// in an edit session. The script fetches the Repair Spec fragment alone
    /// on the narrow section frame, so the count is a ceiling well under
    /// the Case page's (13 against 38 for the same request through the full
    /// page), and that request is measured beside it. A failure lists every
    /// command sent.
    /// </summary>
    [Fact]
    public async Task TheEstimateFragmentInAnEditSessionSendsFewerStatementsThanTheCasePage()
    {
        var counter = new SqlStatementCounter();
        using var factory = new IntakeWebApplicationFactory(
            "Development", true, useIntegrationTestAuthentication: true, commandInterceptor: counter);
        var caseId = await AcceptCaseAsync(
            factory, "accept-case-estimate-fragment", withMileage: false);
        using var client = IntakeWebDriver.CreateClient(factory);
        await ClaimLeaseAsync(client, caseId, await GetHtmlAsync(client, $"/Cases/{caseId:D}"));
        var editing = await GetHtmlAsync(client, $"/Cases/{caseId:D}");
        Assert.Contains("data-case-editing=\"true\"", editing, StringComparison.Ordinal);
        var lease = InputValue(editing, "editLeaseToken");
        var query = "section=estimate&estimate=new";

        async Task<string> FragmentAsync()
        {
            using var request = new HttpRequestMessage(
                HttpMethod.Get, $"/Cases/{caseId:D}/Section?{query}");
            request.Headers.Add("X-Pegasus-Edit-Lease", lease);
            using var response = await client.SendAsync(request);
            var body = await response.Content.ReadAsStringAsync();
            Assert.True(response.StatusCode == HttpStatusCode.OK, body);
            return body;
        }

        // The first render of each shape pays one-off work; the counts are later ones.
        _ = await GetHtmlAsync(client, $"/Cases/{caseId:D}?{query}");
        _ = await FragmentAsync();

        counter.Reset();
        _ = await GetHtmlAsync(client, $"/Cases/{caseId:D}?{query}");
        var pageCommands = counter.Count;

        counter.Reset();
        var fragment = await FragmentAsync();
        var fragmentCommands = counter.Count;
        var fragmentDescription = counter.Describe();
        output.WriteLine($"Estimate fragment: {fragmentCommands} commands; the Case page: {pageCommands}.");

        Assert.Contains("id=\"section-estimate\"", fragment, StringComparison.Ordinal);
        Assert.True(
            fragmentCommands <= EstimateFragmentCommands,
            $"The Repair Spec fragment in an edit session sent {fragmentCommands} SQL commands; at most {EstimateFragmentCommands} are allowed."
            + Environment.NewLine + fragmentDescription);
        Assert.True(
            fragmentCommands < pageCommands,
            $"The Repair Spec fragment sent {fragmentCommands} SQL commands, no fewer than the Case page's {pageCommands}.");
    }

    private const int EstimateFragmentCommands = 13;

    /// <summary>
    /// Roadmap Lane H: a commit the page script posts is answered with
    /// the parts it swaps, not with a redirect to the whole page. Three commits
    /// walk the real stores the way the script does: each carries the version,
    /// lease and operation key the answer before it returned, so an answer that
    /// carried the wrong authority fails the next save. The first two are
    /// answered in place; the third has no script header and keeps its redirect,
    /// which prices what the script used to follow. The answered commit's count
    /// is a ceiling, so growth is seen, and a failure lists every command sent.
    /// The byte figures are printed.
    /// </summary>
    [Fact]
    public async Task ACommitAnsweredInPlaceCarriesTheNextAuthorityAndCostsLessThanTheRedirectAndPage()
    {
        var counter = new SqlStatementCounter();
        using var factory = new IntakeWebApplicationFactory(
            "Development", true, useIntegrationTestAuthentication: true, commandInterceptor: counter);
        var caseId = await AcceptCaseAsync(
            factory, "accept-case-commit-answer", withMileage: false);
        using var client = IntakeWebDriver.CreateClient(factory);
        await ClaimLeaseAsync(client, caseId, await GetHtmlAsync(client, $"/Cases/{caseId:D}"));
        // The first render of each shape pays one-off work; the counts are later ones.
        _ = await GetHtmlAsync(client, $"/Cases/{caseId:D}");
        var editing = await GetHtmlAsync(client, $"/Cases/{caseId:D}");
        var startVersion = long.Parse(InputValue(editing, "expectedVersion"), CultureInfo.InvariantCulture);

        // The script keeps every section as it is and takes only the authority from an answer.
        counter.Reset();
        var first = await CommitAsync(
            client, editing, caseId, CurrentCaseSaveValues(editing, caseId, vehicleMake: "Vauxhall"), script: true);
        var firstCommands = counter.Count;
        var firstDescription = counter.Describe();
        var firstSnapshotReads = counter.CountContaining("FROM [CaseDataSnapshots]");
        Assert.Equal(HttpStatusCode.OK, first.Status);
        // The save kept the lease and issued its next token; the answer carries that one.
        Assert.NotEqual(InputValue(editing, "editLeaseToken"), SaveFormValue(first.Body, "editLeaseToken"));
        Assert.True(
            firstSnapshotReads <= 3,
            $"An answered commit read the Case data snapshot {firstSnapshotReads} times; the edit basis, the save's"
            + " tracked read and the answer's workspace are the most allowed."
            + Environment.NewLine + firstDescription);
        var firstCommit = EditorCommit(first.Body);
        Assert.Equal(startVersion, firstCommit.ExpectedVersion);
        Assert.Equal(startVersion + 1, firstCommit.Version);
        Assert.Contains("data-case-editing=\"true\"", first.Body, StringComparison.Ordinal);
        Assert.Contains($"data-case-version=\"{startVersion + 1}\"", first.Body, StringComparison.Ordinal);
        Assert.DoesNotContain("id=\"case-main\"", first.Body, StringComparison.Ordinal);

        counter.Reset();
        var second = await CommitAsync(
            client,
            editing,
            caseId,
            WithAuthority(CurrentCaseSaveValues(editing, caseId, vehicleMake: "Renault"), first.Body),
            script: true);
        Assert.Equal(HttpStatusCode.OK, second.Status);
        var secondCommit = EditorCommit(second.Body);
        Assert.Equal(startVersion + 1, secondCommit.ExpectedVersion);
        Assert.Equal(startVersion + 2, secondCommit.Version);

        counter.Reset();
        var third = await CommitAsync(
            client,
            editing,
            caseId,
            WithAuthority(CurrentCaseSaveValues(editing, caseId, vehicleMake: "Skoda"), second.Body),
            script: false);
        var plainPostCommands = counter.Count;
        Assert.Equal(HttpStatusCode.Redirect, third.Status);
        counter.Reset();
        var page = await GetHtmlAsync(client, third.Location!);
        var pageCommands = counter.Count;
        Assert.Contains("Case saved.", page, StringComparison.Ordinal);
        Assert.Equal((startVersion + 3).ToString(CultureInfo.InvariantCulture), SaveFormValue(page, "expectedVersion"));

        await using var scope = factory.Services.CreateAsyncScope();
        var data = await scope.ServiceProvider.GetRequiredService<ICaseDataQueries>()
            .GetAsync(caseId, CaseWorkSelector.Current, CancellationToken.None);
        Assert.Equal("Skoda", data!.Vehicle.Make.Confirmed?.Value);

        var answerBytes = Encoding.UTF8.GetByteCount(first.Body);
        var pageBytes = Encoding.UTF8.GetByteCount(page);
        var redirectedCommands = plainPostCommands + pageCommands;
        output.WriteLine(
            $"Lane H: an answered commit sent {firstCommands} SQL commands and {answerBytes} bytes; "
            + $"the same commit with its redirect sent {redirectedCommands} ({plainPostCommands} + {pageCommands}) "
            + $"and {pageBytes} bytes.");
        Assert.True(
            firstCommands < redirectedCommands,
            $"An answered commit sent {firstCommands} SQL commands; the save and its redirected page send {redirectedCommands}.");
        Assert.True(
            firstCommands <= CaseSaveCommands + CommitAnswerCommands,
            $"An answered commit sent {firstCommands} SQL commands; at most {CaseSaveCommands + CommitAnswerCommands} are allowed"
            + $" (the save {CaseSaveCommands} and the answer {CommitAnswerCommands})."
            + Environment.NewLine + firstDescription);
        Assert.True(
            answerBytes < pageBytes * 6 / 10,
            $"The answer is {answerBytes} bytes; the page it replaces is {pageBytes}.");
    }

    /// <summary>
    /// Correcting the first original report's date moves the Audit's Inspection
    /// date, and the answer gives the date the Case now holds, which the script
    /// puts in the Inspection date's box where staff left it alone. The next
    /// save posts it, so the date stays the report's and follows the next
    /// correction; one staff type is theirs and follows none.
    /// </summary>
    [Fact]
    public async Task TheSaveAfterAReportsDateIsCorrectedKeepsTheInspectionDateTheReports()
    {
        using var factory = new IntakeWebApplicationFactory(useIntegrationTestAuthentication: true);
        var caseId = await AcceptCaseAsync(
            factory, "accept-case-report-date", withMileage: true, CaseType.Audit);
        var report = await MarkReportDatedAsync(factory, caseId, "2026-03-09");
        using var client = IntakeWebDriver.CreateClient(factory);
        await ClaimLeaseAsync(client, caseId, await GetHtmlAsync(client, $"/Cases/{caseId:D}"));
        var editing = await GetHtmlAsync(client, $"/Cases/{caseId:D}");
        Assert.Equal("2026-03-09", InputValue(editing, "inspectionDate"));
        Assert.Equal("2026-03-09", SaveFormValue(editing, "inspectionDateHeld"));

        var answer = await SaveAsync(editing, "2026-03-09", opened: "2026-03-09", typed: "2026-03-11");
        Assert.Equal("2026-03-11", SaveFormValue(answer, "inspectionDateHeld"));
        await AssertTheReportsAsync(new(2026, 3, 11));

        answer = await SaveAsync(
            answer, SaveFormValue(answer, "inspectionDateHeld"), opened: "2026-03-11", typed: "2026-03-11");
        await AssertTheReportsAsync(new(2026, 3, 11));

        answer = await SaveAsync(
            answer, SaveFormValue(answer, "inspectionDateHeld"), opened: "2026-03-11", typed: "2026-03-12");
        await AssertTheReportsAsync(new(2026, 3, 12));

        answer = await SaveAsync(answer, "2026-02-01", opened: "2026-03-12", typed: "2026-03-13");
        Assert.Equal("2026-02-01", SaveFormValue(answer, "inspectionDateHeld"));
        Assert.Equal(new DateOnly(2026, 2, 1), (await InspectionDateAsync()).Confirmed?.Value);

        async Task<string> SaveAsync(string authority, string inspectionDate, string opened, string typed)
        {
            var saved = await CommitAsync(
                client,
                editing,
                caseId,
                WithAuthority(
                    [
                        .. CurrentCaseSaveValues(editing, caseId)
                            .Select(field => field.Name == "inspectionDate" ? (field.Name, inspectionDate) : field),
                        ("originalReportId", report.ToString("D")),
                        (CaseWorkspaceLabels.OriginalReportBox.OpenedName(AssessmentVocabulary.OriginalReportDate), opened),
                        (CaseWorkspaceLabels.OriginalReportBox.FormName(AssessmentVocabulary.OriginalReportDate), typed)
                    ],
                    authority),
                script: true);
            Assert.Equal(HttpStatusCode.OK, saved.Status);
            Assert.Contains("data-case-editing=\"true\"", saved.Body, StringComparison.Ordinal);
            return saved.Body;
        }

        async Task<CaseField<DateOnly>> InspectionDateAsync()
        {
            await using var scope = factory.Services.CreateAsyncScope();
            var data = await scope.ServiceProvider.GetRequiredService<ICaseDataQueries>()
                .GetAsync(caseId, CaseWorkSelector.Primary, CancellationToken.None);
            return data!.Inspection.InspectionDate;
        }

        async Task AssertTheReportsAsync(DateOnly expected)
        {
            var date = await InspectionDateAsync();
            Assert.Null(date.Confirmed);
            Assert.Equal(expected, date.Fact?.Value);
            Assert.Equal(OriginalReportPrefillPolicy.InspectionDatePolicyKey, date.Fact?.Source.PolicyKey);
        }
    }

    /// <summary>Files a report on the Case and marks it as its original report, printing this date.</summary>
    private static async Task<Guid> MarkReportDatedAsync(
        WebApplicationFactory<Program> factory, Guid caseId, string reportDate)
    {
        var occurrenceId = Guid.NewGuid();
        var versionId = Guid.NewGuid();
        var hash = new string('a', 64);
        await using var scope = factory.Services.CreateAsyncScope();
        var services = scope.ServiceProvider;
        await using (var context = await services.GetRequiredService<IDbContextFactory<PegasusDbContext>>()
                         .CreateDbContextAsync())
        {
            var documentId = Guid.NewGuid();
            context.AddRange(
                new CaseDocumentEntity
                {
                    Id = documentId,
                    CaseId = caseId,
                    Ordinal = 90,
                    SourceOccurrenceIdentity = $"dated-report:{occurrenceId:N}"
                },
                new DocumentVersionEntity
                {
                    Id = versionId,
                    DocumentId = documentId,
                    Version = 1,
                    FileName = "dated-report.pdf",
                    MediaType = "application/pdf",
                    ContentLength = 1,
                    Sha256 = hash,
                    CustodyStatus = DocumentCustodyStatus.Confirmed,
                    CreatedAtUtc = DateTimeOffset.UtcNow,
                    CreatedBy = "Staff:test",
                    IsCurrent = true
                },
                new DocumentOccurrenceEntity
                {
                    Id = occurrenceId,
                    CaseId = caseId,
                    DocumentId = documentId,
                    VersionId = versionId,
                    Ordinal = 90,
                    SemanticRole = DocumentSemanticRole.Correspondence,
                    Source = DocumentSource.StaffUpload,
                    SourceOccurrenceIdentity = $"dated-report:{occurrenceId:N}",
                    RecordedAtUtc = DateTimeOffset.UtcNow,
                    OperationKey = $"seed-dated-report:{occurrenceId:N}"
                });
            await context.SaveChangesAsync();
        }

        var actor = ActionActor.Staff(DevelopmentOfflineIdentity.AdministratorId, [StaffRole.Administrator]);
        var workflow = await services.GetRequiredService<ICaseWorkflowStore>().GetAsync(caseId, CancellationToken.None);
        var lease = await services.GetRequiredService<ILeaseCaseForEdit>().ClaimAsync(
            new(caseId, workflow!.Version, actor, $"claim-dated-report:{occurrenceId:N}"), CancellationToken.None);
        await services.GetRequiredService<IMarkAsOriginalReportStore>().MarkAsOriginalReportAsync(
            new(caseId, lease.Version, actor, $"mark-dated-report:{occurrenceId:N}", lease.Token, occurrenceId, versionId),
            new(
                OriginalReportReadState.Read,
                new(hash, "Connexus Vehicle Assessors", reportDate, null, null, OutcomeUnreadable: false)),
            CancellationToken.None);
        return occurrenceId;
    }

    /// <summary>
    /// The answer's own reads for this Case, after the save's <see cref="CaseSaveCommands"/>:
    /// the frame and the workspace, the report's readiness and current generation, the Case's
    /// AI jobs and the workflow configuration, the valuation opening, and the workspace extras.
    /// The report snapshot takes the Case's works from the frame, as the page's does. The
    /// frame includes the Next action's linked-cancellation read, the Linked cases card's
    /// linked-Triage read and the read of the open task that takes over the Next action, one
    /// statement each; the last is within the same ceiling. 28 before #1951: the answer hands the frame the
    /// Case data the save projected, so the frame no longer reads the data row (-1), and the
    /// report snapshot's sign-off list is a kept one since #1950 (-1; this fixture resolves no
    /// sign-off Engineer, so no signature is read): 28 - 2 = 26. The frame's alerts and pinned notes
    /// are one statement: 26 + 1 = 27. Matching unassigned Vehicle images on
    /// the Case's registration adds one indexed read on [ImageIntakes]: 27 + 1 = 28.
    /// It is a ceiling; CI's
    /// <see cref="SqlStatementCounter.Describe"/> output corrects it.
    /// </summary>
    private const int CommitAnswerCommands = 28;

    /// <summary>
    /// A save that landed while the Case moved on (#2644): system work (a
    /// Glass's VIN filling the empty VIN) lands while the answer reads its report
    /// readiness, between that read's first look at the Case's version and its
    /// check of it at the end, so that read refuses. The save is
    /// still acknowledged as its own commit, not a failure, and is not made
    /// again. The answer leaves the aside out and draws every form at the
    /// save's own version and lease, behind the Case, so the page's heartbeat
    /// keeps asking for a catch up and every form moves on with the next
    /// commit; it carries a fresh operation key. The next commit, carrying that
    /// authority and the empty VIN the page still shows, lands on the moved
    /// Case and keeps the VIN system work filled.
    /// </summary>
    [Fact]
    public async Task ACommittedSaveIsAcknowledgedWhenTheCaseMovesDuringItsAnswer()
    {
        var reads = new ReportReadiness();
        using var baseFactory = new IntakeWebApplicationFactory(
            "Development", true, useIntegrationTestAuthentication: true, commandInterceptor: new VersionCheckMove());
        using var factory = WithReportReadiness(baseFactory, reads);
        var caseId = await AcceptCaseAsync(factory, "accept-commit-case-moves", withMileage: false);
        using var client = IntakeWebDriver.CreateClient(factory);
        await ClaimLeaseAsync(client, caseId, await GetHtmlAsync(client, $"/Cases/{caseId:D}"));
        var editing = await GetHtmlAsync(client, $"/Cases/{caseId:D}");
        var startVersion = long.Parse(InputValue(editing, "expectedVersion"), CultureInfo.InvariantCulture);
        reads.FillVin = true;
        reads.Calls = 0;

        var answer = await CommitAsync(
            client, editing, caseId, CurrentCaseSaveValues(editing, caseId, vehicleMake: "Example"), script: true);

        Assert.Equal(HttpStatusCode.OK, answer.Status);
        Assert.Equal(1, reads.Calls);
        var commit = EditorCommit(answer.Body);
        Assert.Equal((startVersion, startVersion + 1), (commit.ExpectedVersion, commit.Version));
        Assert.Equal(InputValue(editing, "operationKey"), commit.OperationKey);
        Assert.Contains($"data-case-version=\"{startVersion + 1}\"", answer.Body, StringComparison.Ordinal);
        Assert.Contains("data-case-editing=\"true\"", answer.Body, StringComparison.Ordinal);
        Assert.DoesNotContain("data-case-aside", answer.Body, StringComparison.Ordinal);
        Assert.Equal((startVersion + 1).ToString(CultureInfo.InvariantCulture), SaveFormValue(answer.Body, "expectedVersion"));
        Assert.NotEqual(InputValue(editing, "editLeaseToken"), SaveFormValue(answer.Body, "editLeaseToken"));
        // Every form the answer draws stands on the save's version and lease,
        // so the next commit's answer moves each of them on together.
        var answeredVersion = (startVersion + 1).ToString(CultureInfo.InvariantCulture);
        Assert.All(InputValues(answer.Body, "expectedVersion").Concat(InputValues(answer.Body, "expectedCaseVersion")),
            version => Assert.Equal(answeredVersion, version));
        Assert.All(InputValues(answer.Body, "editLeaseToken"),
            token => Assert.Equal(SaveFormValue(answer.Body, "editLeaseToken"), token));
        Assert.True(InputValues(answer.Body, "expectedVersion").Length > 1,
            "The answer must draw forms beside the Save form.");
        Assert.NotEqual(InputValue(editing, "operationKey"), SaveFormValue(answer.Body, "operationKey"));
        // The save was made once: the Case stands at the save's version and the one fill.
        Assert.Equal(startVersion + 2, await CaseVersionAsync(factory, caseId));
        Assert.Equal(FilledVin, await VinAsync(factory, caseId));

        var next = await CommitAsync(client, editing, caseId,
            [
                .. WithAuthority(CurrentCaseSaveValues(editing, caseId, vehicleMake: "Another"), answer.Body),
                ($"assessmentFields[{AssessmentVocabulary.VehicleVin}]", string.Empty)
            ],
            script: true);

        Assert.Equal(HttpStatusCode.OK, next.Status);
        Assert.Equal((startVersion + 1, startVersion + 3),
            (EditorCommit(next.Body).ExpectedVersion, EditorCommit(next.Body).Version));
        await using var scope = factory.Services.CreateAsyncScope();
        var data = await scope.ServiceProvider.GetRequiredService<ICaseDataQueries>()
            .GetAsync(caseId, CaseWorkSelector.Current, CancellationToken.None);
        Assert.Equal("Another", data!.Vehicle.Make.Confirmed?.Value);
        // The empty VIN the page still showed did not overwrite the fill.
        Assert.Equal(FilledVin, await VinAsync(factory, caseId));
    }

    /// <summary>
    /// Only a version conflict is answered without the aside: any other fault in
    /// a landed save's answer keeps its failure answer.
    /// </summary>
    [Fact]
    public async Task AnUnrelatedFaultInACommittedSavesAnswerKeepsItsFailure()
    {
        var reads = new ReportReadiness();
        using var baseFactory = new IntakeWebApplicationFactory(useIntegrationTestAuthentication: true);
        using var factory = WithReportReadiness(baseFactory, reads);
        var caseId = await AcceptCaseAsync(factory, "accept-commit-answer-fault", withMileage: false);
        using var client = IntakeWebDriver.CreateClient(factory);
        await ClaimLeaseAsync(client, caseId, await GetHtmlAsync(client, $"/Cases/{caseId:D}"));
        var editing = await GetHtmlAsync(client, $"/Cases/{caseId:D}");
        var startVersion = long.Parse(InputValue(editing, "expectedVersion"), CultureInfo.InvariantCulture);
        reads.Fault = new InvalidOperationException("The report readiness read failed.");

        var answer = await CommitAsync(
            client, editing, caseId, CurrentCaseSaveValues(editing, caseId, vehicleMake: "Example"), script: true);

        Assert.Equal(HttpStatusCode.ServiceUnavailable, answer.Status);
        Assert.Equal(startVersion + 1, await CaseVersionAsync(factory, caseId));
    }

    [Fact]
    public async Task JsonSaveAcknowledgementAndReceiptDoNotReadThePage()
    {
        var reads = new ReportReadiness();
        using var baseFactory = new IntakeWebApplicationFactory(useIntegrationTestAuthentication: true);
        using var factory = WithReportReadiness(baseFactory, reads);
        var caseId = await AcceptCaseAsync(factory, "accept-save-receipt", withMileage: false);
        using var client = IntakeWebDriver.CreateClient(factory);
        await ClaimLeaseAsync(client, caseId, await GetHtmlAsync(client, $"/Cases/{caseId:D}"));
        var editing = await GetHtmlAsync(client, $"/Cases/{caseId:D}");
        var key = InputValue(editing, "operationKey");
        var start = long.Parse(InputValue(editing, "expectedVersion"), CultureInfo.InvariantCulture);
        reads.Fault = new InvalidOperationException("readiness unavailable");
        using var request = new HttpRequestMessage(HttpMethod.Post, $"/Cases/{caseId:D}?handler=Save")
        {
            Content = Form(AntiforgeryValue(editing), CurrentCaseSaveValues(editing, caseId, vehicleMake: "Example"))
        };
        request.Headers.Add("X-Requested-With", "fetch");
        request.Headers.Add("Accept", "application/json");
        using var response = await client.SendAsync(request);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var answer = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal(key, answer.RootElement.GetProperty("operationKey").GetString());
        Assert.Equal(start + 1, answer.RootElement.GetProperty("version").GetInt64());
        Assert.False(string.IsNullOrWhiteSpace(answer.RootElement.GetProperty("leaseToken").GetString()));
        Assert.NotEqual(key, answer.RootElement.GetProperty("nextOperationKey").GetString());
        using var receipt = await client.PostAsync($"/Cases/{caseId:D}?handler=SaveReceipt",
            Form(AntiforgeryValue(editing), [("operationKey", key)]));
        Assert.Equal(HttpStatusCode.OK, receipt.StatusCode);
        using var status = JsonDocument.Parse(await receipt.Content.ReadAsStringAsync());
        Assert.Equal(start + 1, status.RootElement.GetProperty("version").GetInt64());
        Assert.False(status.RootElement.TryGetProperty("leaseToken", out _));
        using var scope = factory.Services.CreateScope();
        var probe = scope.ServiceProvider.GetRequiredService<FindCaseWorkspaceSave>();
        var other = ActionActor.Staff(Guid.NewGuid(), [StaffRole.User]);
        Assert.Null(await probe.ExecuteAsync(caseId, key, other, CancellationToken.None));
        Assert.Null(await probe.ExecuteAsync(Guid.NewGuid(), key, other, CancellationToken.None));
        var owner = ActionActor.Staff(DevelopmentOfflineIdentity.AdministratorId, [StaffRole.Administrator]);
        Assert.Null(await probe.ExecuteAsync(Guid.NewGuid(), key, owner, CancellationToken.None));
        using var noAntiforgery = await client.PostAsync($"/Cases/{caseId:D}?handler=SaveReceipt",
            new FormUrlEncodedContent(new Dictionary<string, string> { ["operationKey"] = key }));
        Assert.Equal(HttpStatusCode.BadRequest, noAntiforgery.StatusCode);
        using var missing = await client.PostAsync($"/Cases/{caseId:D}?handler=SaveReceipt",
            Form(AntiforgeryValue(editing), [("operationKey", "not-a-save")]));
        using var unknown = JsonDocument.Parse(await missing.Content.ReadAsStringAsync());
        Assert.Equal(JsonValueKind.Null, unknown.RootElement.GetProperty("version").ValueKind);
        reads.Fault = null;
        var caughtUp = await GetHtmlAsync(client, $"/Cases/{caseId:D}");
        Assert.NotEqual(InputValue(editing, "editLeaseToken"), InputValue(caughtUp, "editLeaseToken"));
        Assert.Equal(start + 1, await CaseVersionAsync(factory, caseId));
    }

    [Fact]
    public async Task CauseBSecondSaveUsesTheAcknowledgedRotatedLeaseAndFreshKey()
    {
        var reads = new ReportReadiness();
        using var baseFactory = new IntakeWebApplicationFactory(useIntegrationTestAuthentication: true);
        using var factory = WithReportReadiness(baseFactory, reads);
        var caseId = await AcceptCaseAsync(factory, "case-save-ack-second", withMileage: false);
        using var client = IntakeWebDriver.CreateClient(factory);
        await ClaimLeaseAsync(client, caseId, await GetHtmlAsync(client, $"/Cases/{caseId:D}"));
        var editing = await GetHtmlAsync(client, $"/Cases/{caseId:D}");
        var before = long.Parse(InputValue(editing, "expectedVersion"), CultureInfo.InvariantCulture);
        var posted = CurrentCaseSaveValues(editing, caseId, vehicleMake: "First");
        reads.Fault = new InvalidOperationException("answer read failed");
        using var request = new HttpRequestMessage(HttpMethod.Post, $"/Cases/{caseId:D}?handler=Save")
        { Content = Form(AntiforgeryValue(editing), posted) };
        request.Headers.Add("X-Requested-With", "fetch");
        request.Headers.Add("Accept", "application/json");
        using var response = await client.SendAsync(request);
        using var ack = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal(before + 1, ack.RootElement.GetProperty("version").GetInt64());
        reads.Fault = null;
        var second = posted.Select(field => field.Name switch
        {
            "operationKey" => (field.Name, ack.RootElement.GetProperty("nextOperationKey").GetString()!),
            "editLeaseToken" => (field.Name, ack.RootElement.GetProperty("leaseToken").GetString()!),
            "expectedVersion" => (field.Name, (before + 1).ToString(CultureInfo.InvariantCulture)),
            "vehicleMake" => (field.Name, "Second"),
            _ => field
        }).ToArray();
        var answer = await CommitAsync(client, editing, caseId, second, script: true);
        Assert.Equal(HttpStatusCode.OK, answer.Status);
        Assert.Equal(before + 2, await CaseVersionAsync(factory, caseId));
    }

    [Fact]
    public async Task CauseEReusedKeyWithChangedDataIsExplicitlyRefused()
    {
        var reads = new ReportReadiness();
        using var baseFactory = new IntakeWebApplicationFactory(useIntegrationTestAuthentication: true);
        using var factory = WithReportReadiness(baseFactory, reads);
        var caseId = await AcceptCaseAsync(factory, "case-save-conflict", withMileage: false);
        using var client = IntakeWebDriver.CreateClient(factory);
        await ClaimLeaseAsync(client, caseId, await GetHtmlAsync(client, $"/Cases/{caseId:D}"));
        var editing = await GetHtmlAsync(client, $"/Cases/{caseId:D}");
        var before = long.Parse(InputValue(editing, "expectedVersion"), CultureInfo.InvariantCulture);
        reads.Fault = new InvalidOperationException("answer read failed");
        using (var first = new HttpRequestMessage(HttpMethod.Post, $"/Cases/{caseId:D}?handler=Save")
        { Content = Form(AntiforgeryValue(editing), CurrentCaseSaveValues(editing, caseId, vehicleMake: "First")) })
        {
            first.Headers.Add("X-Requested-With", "fetch");
            first.Headers.Add("Accept", "application/json");
            using var response = await client.SendAsync(first);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        }
        reads.Fault = null;
        using var conflict = new HttpRequestMessage(HttpMethod.Post, $"/Cases/{caseId:D}?handler=Save")
        { Content = Form(AntiforgeryValue(editing), CurrentCaseSaveValues(editing, caseId, vehicleMake: "Different")) };
        conflict.Headers.Add("X-Requested-With", "fetch");
        conflict.Headers.Add("Accept", "application/json");
        using var refused = await client.SendAsync(conflict);
        Assert.Equal("true", Assert.Single(refused.Headers.GetValues("X-Pegasus-Save-Conflict")));
        Assert.Equal(before + 1, await CaseVersionAsync(factory, caseId));
    }

    [Fact]
    public async Task CauseBAcknowledgementCarriesTheWrittenEstimateAndLineIdentity()
    {
        var reads = new ReportReadiness();
        using var baseFactory = new IntakeWebApplicationFactory(useIntegrationTestAuthentication: true);
        using var factory = WithReportReadiness(baseFactory, reads);
        var caseId = await AcceptCaseAsync(factory, "case-save-estimate-ack", withMileage: false);
        using var client = IntakeWebDriver.CreateClient(factory);
        await ClaimLeaseAsync(client, caseId, await GetHtmlAsync(client, $"/Cases/{caseId:D}"));
        var editing = await GetHtmlAsync(client, $"/Cases/{caseId:D}?section=estimate");
        var posted = CurrentCaseSaveValues(editing, caseId).Concat(new (string Name, string Value)[]
        {
            ("estimateName", "Engineer"), ("estimateLabourRate", "80"),
            ("estimateVatPercent", "20"), ("estimateVatStatus", "Registered"),
            ("lineId", ""), ("lineOperation", "Replace"), ("lineDescription", "Front bumper"),
            ("linePartNumber", ""), ("lineQuantity", "1"), ("linePartPounds", "100"),
            ("lineLabourHours", ""), ("linePaintHours", ""), ("lineMaterials", "")
        }).ToArray();
        reads.Fault = new InvalidOperationException("answer read failed");
        using var request = new HttpRequestMessage(HttpMethod.Post, $"/Cases/{caseId:D}?handler=Save&section=estimate")
        { Content = Form(AntiforgeryValue(editing), posted) };
        request.Headers.Add("X-Requested-With", "fetch");
        request.Headers.Add("Accept", "application/json");
        using var response = await client.SendAsync(request);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var answer = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.True(Guid.TryParse(answer.RootElement.GetProperty("writtenEstimateId").GetString(), out _));
        var identity = Assert.IsType<string>(answer.RootElement.GetProperty("estimateLineIdentities").GetString());
        Assert.StartsWith("0:", identity, StringComparison.Ordinal);
        Assert.True(Guid.TryParse(identity[2..], out _));
    }

    [Fact]
    public async Task CauseCForeignTakeoverDuringRecoveryShowsReadModeWithoutItsToken()
    {
        var reads = new ReportReadiness();
        using var baseFactory = new IntakeWebApplicationFactory(useIntegrationTestAuthentication: true);
        using var factory = WithReportReadiness(baseFactory, reads);
        var caseId = await AcceptCaseAsync(factory, "case-save-foreign-holder", withMileage: false);
        using var client = IntakeWebDriver.CreateClient(factory);
        await ClaimLeaseAsync(client, caseId, await GetHtmlAsync(client, $"/Cases/{caseId:D}"));
        var editing = await GetHtmlAsync(client, $"/Cases/{caseId:D}");
        var key = InputValue(editing, "operationKey");
        reads.Fault = new InvalidOperationException("answer read failed");
        using (var request = new HttpRequestMessage(HttpMethod.Post, $"/Cases/{caseId:D}?handler=Save")
        { Content = Form(AntiforgeryValue(editing), CurrentCaseSaveValues(editing, caseId)) })
        {
            request.Headers.Add("X-Requested-With", "fetch");
            request.Headers.Add("Accept", "application/json");
            using var response = await client.SendAsync(request);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        }
        var foreignToken = new string('f', 64);
        await using (var db = await factory.Services.GetRequiredService<IDbContextFactory<PegasusDbContext>>().CreateDbContextAsync())
        {
            var workflow = await db.CaseWorkflows.SingleAsync(item => item.CaseId == caseId);
            workflow.EditLeaseHolder = Guid.NewGuid().ToString("D");
            workflow.EditLeaseHolderKind = nameof(ActorKind.Staff);
            workflow.EditLeaseToken = foreignToken;
            workflow.EditLeaseTokenHash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(foreignToken)));
            workflow.EditLeaseExpiresAtUtc = factory.Services.GetRequiredService<TimeProvider>().GetUtcNow().AddMinutes(5);
            await db.SaveChangesAsync();
        }
        using var receipt = await client.PostAsync($"/Cases/{caseId:D}?handler=SaveReceipt",
            Form(AntiforgeryValue(editing), [("operationKey", key)]));
        var body = await receipt.Content.ReadAsStringAsync();
        Assert.DoesNotContain(foreignToken, body, StringComparison.Ordinal);
        reads.Fault = null;
        var read = await GetHtmlAsync(client, $"/Cases/{caseId:D}");
        Assert.Contains("data-case-editing=\"false\"", read, StringComparison.Ordinal);
        Assert.DoesNotContain(foreignToken, read, StringComparison.Ordinal);
    }

    private static WebApplicationFactory<Program> WithReportReadiness(
        IntakeWebApplicationFactory factory, ReportReadiness reads) =>
        factory.WithWebHostBuilder(builder => builder.ConfigureServices(services =>
        {
            services.RemoveAll<ICaseReportSnapshotSource>();
            services.AddScoped<ICaseReportSnapshotSource>(provider => new MovingReportSource(
                provider.GetRequiredService<EfAssessmentReportProjectionSource>(),
                provider.GetRequiredService<IFillGlassVin>(),
                reads));
        }));

    /// <summary>A synthetic VIN that system work fills while the Case is being edited.</summary>
    private const string FilledVin = "TESTVEH0A1B2C3D45";

    private static string[] InputValues(string html, string name) =>
    [
        .. Regex.Matches(
                html,
                $"<input[^>]*name=\"{Regex.Escape(name)}\"[^>]*>",
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)
            .Select(input => Regex.Match(input.Value, "value=\"(?<value>[^\"]*)\"", RegexOptions.CultureInvariant))
            .Select(value => WebUtility.HtmlDecode(value.Groups["value"].Value))
    ];

    private static async Task<string?> VinAsync(WebApplicationFactory<Program> factory, Guid caseId)
    {
        await using var db = await factory.Services.GetRequiredService<IDbContextFactory<PegasusDbContext>>()
            .CreateDbContextAsync();
        return await db.CaseAssessmentFields.AsNoTracking()
            .Where(item => item.Work.CaseId == caseId && item.FieldPath == AssessmentVocabulary.VehicleVin)
            .Select(item => item.Value)
            .SingleOrDefaultAsync();
    }

    private static async Task<long> CaseVersionAsync(WebApplicationFactory<Program> factory, Guid caseId)
    {
        await using var db = await factory.Services.GetRequiredService<IDbContextFactory<PegasusDbContext>>()
            .CreateDbContextAsync();
        return await db.CaseWorkflows.AsNoTracking()
            .Where(item => item.CaseId == caseId)
            .Select(item => item.Version)
            .SingleAsync();
    }

    /// <summary>What the report readiness read does: fill the VIN first, or fail.</summary>
    private sealed class ReportReadiness
    {
        public bool FillVin { get; set; }

        public Exception? Fault { get; set; }

        public int Calls { get; set; }
    }

    /// <summary>
    /// The real report snapshot source. With <see cref="ReportReadiness.FillVin"/>,
    /// system work (the real Glass's VIN fill) lands just before the source checks
    /// the Case's version at the end of its read (<see cref="VersionCheckMove"/>),
    /// as it did between a save and its answer, so the source's own check meets
    /// the move. The VIN fills only an empty VIN, so only the first read moves the Case.
    /// </summary>
    private sealed class MovingReportSource(
        EfAssessmentReportProjectionSource inner,
        IFillGlassVin fillVin,
        ReportReadiness reads) : ICaseReportSnapshotSource
    {
        public async Task<CaseReportFreezeInputs?> GetAsync(
            Guid caseId, ActionActor actor, CaseWorkSelector work, ReportProjectionReuse? reuse,
            CancellationToken cancellationToken)
        {
            reads.Calls++;
            if (reads.Fault is { } fault)
            {
                throw fault;
            }
            if (reads.FillVin)
            {
                // Only this read's own commands see it: the answer's other reads
                // run beside it in flows of their own.
                VersionCheckMove.BeforeVersionCheck.Value =
                    () => fillVin.FillAsync(actor, caseId, work, FilledVin, "AB12CDE", CancellationToken.None);
            }
            return await ((ICaseReportSnapshotSource)inner).GetAsync(caseId, actor, work, reuse, cancellationToken);
        }
    }

    /// <summary>
    /// Runs the move the current read set just before that read's single-column
    /// read of the Case's version, the report source's check at the end of its read.
    /// </summary>
    private sealed class VersionCheckMove : DbCommandInterceptor
    {
        public static readonly AsyncLocal<Func<Task>?> BeforeVersionCheck = new();

        public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default)
        {
            if (BeforeVersionCheck.Value is { } move
                && Regex.IsMatch(
                    command.CommandText,
                    @"^\s*SELECT TOP\(\d+\) \[\w+\]\.\[Version\]\s+FROM \[CaseWorkflows\]",
                    RegexOptions.CultureInvariant))
            {
                // The move's own commands run in this flow too; it is not run again.
                BeforeVersionCheck.Value = null;
                await move();
            }
            return result;
        }
    }

    /// <summary>
    /// A save keeps the session's lease and issues its next token, so the token
    /// it was made under is spent. A commit that still sends that token, at the
    /// version the save answered, is refused as a lost lease is: the refused shape
    /// with the shared refusal as its notice, and nothing is written to the Case.
    /// </summary>
    [Fact]
    public async Task ACommitThatStillSendsTheTokenTheSaveReplacedIsRefused()
    {
        var counter = new SqlStatementCounter();
        using var factory = new IntakeWebApplicationFactory(
            "Development", true, useIntegrationTestAuthentication: true, commandInterceptor: counter);
        var caseId = await AcceptCaseAsync(
            factory, "accept-case-replaced-session-token", withMileage: false);
        using var client = IntakeWebDriver.CreateClient(factory);
        await ClaimLeaseAsync(client, caseId, await GetHtmlAsync(client, $"/Cases/{caseId:D}"));
        var editing = await GetHtmlAsync(client, $"/Cases/{caseId:D}");
        var spentToken = InputValue(editing, "editLeaseToken");
        var startVersion = long.Parse(InputValue(editing, "expectedVersion"), CultureInfo.InvariantCulture);

        var first = await CommitAsync(
            client, editing, caseId, CurrentCaseSaveValues(editing, caseId, vehicleMake: "Vauxhall"), script: true);
        Assert.Equal(HttpStatusCode.OK, first.Status);
        Assert.Equal(startVersion + 1, EditorCommit(first.Body).Version);
        Assert.NotEqual(spentToken, SaveFormValue(first.Body, "editLeaseToken"));

        // The answer's version and operation key, with the token the first page carried.
        (string Name, string Value)[] stale =
        [
            .. WithAuthority(CurrentCaseSaveValues(editing, caseId, vehicleMake: "Renault"), first.Body)
                .Select(field => field.Name == "editLeaseToken" ? (field.Name, spentToken) : field)
        ];
        counter.Reset();
        var refused = await CommitAsync(client, editing, caseId, stale, script: true);
        var workflowEventWrites = counter.CountContaining("INSERT", "[CaseWorkflowEvents]");
        var refusedDescription = counter.Describe();

        Assert.Equal(HttpStatusCode.OK, refused.Status);
        Assert.DoesNotMatch("data-editor-commit=\"[^\"]+\"", refused.Body);
        Assert.Contains("role=\"alert\"", refused.Body, StringComparison.Ordinal);
        Assert.Contains(
            "The case action was not applied because the case changed, edit mode was lost, or the action is not permitted.",
            refused.Body,
            StringComparison.Ordinal);
        Assert.Contains($"data-case-version=\"{startVersion + 1}\"", refused.Body, StringComparison.Ordinal);
        Assert.True(
            workflowEventWrites == 0,
            $"A commit under a spent token wrote {workflowEventWrites} workflow events."
            + Environment.NewLine + refusedDescription);

        await using var scope = factory.Services.CreateAsyncScope();
        var data = await scope.ServiceProvider.GetRequiredService<ICaseDataQueries>()
            .GetAsync(caseId, CaseWorkSelector.Current, CancellationToken.None);
        Assert.Equal("Vauxhall", data!.Vehicle.Make.Confirmed?.Value);
    }

    /// <summary>
    /// A save refused for one field's value says which (#2111): Core's own sentence for a registration it will
    /// not take, and "Mileage is invalid." for a number the server cannot
    /// read. Neither points at the lease, and nothing lands.
    /// </summary>
    [Theory]
    [InlineData("vehicleRegistration", "AB-12.CDE", "The vehicle registration can contain only letters, digits and spaces.")]
    [InlineData("vehicleMileage", "1e5", "Mileage is invalid.")]
    public async Task ASaveRefusedForOneFieldsValueNamesTheField(string field, string value, string notice)
    {
        using var factory = new IntakeWebApplicationFactory(
            useIntegrationTestAuthentication: true);
        var caseId = await AcceptCaseAsync(
            factory, $"accept-case-refusal-{field}", withMileage: false);
        using var client = IntakeWebDriver.CreateClient(factory);
        await ClaimLeaseAsync(client, caseId, await GetHtmlAsync(client, $"/Cases/{caseId:D}"));
        var editing = await GetHtmlAsync(client, $"/Cases/{caseId:D}");
        (string Name, string Value)[] posted =
        [
            .. CurrentCaseSaveValues(editing, caseId)
                .Select(item => item.Name == field ? (item.Name, value) : item)
        ];

        var refused = await CommitAsync(client, editing, caseId, posted, script: true);

        Assert.Equal(HttpStatusCode.OK, refused.Status);
        Assert.DoesNotMatch("data-editor-commit=\"[^\"]+\"", refused.Body);
        Assert.Contains(notice, refused.Body, StringComparison.Ordinal);
        Assert.DoesNotContain("The case action was not applied", refused.Body, StringComparison.Ordinal);
    }

    private static async Task<(HttpStatusCode Status, string Body, string? Location)> CommitAsync(
        HttpClient client,
        string antiforgeryHtml,
        Guid caseId,
        (string Name, string Value)[] fields,
        bool script)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, $"/Cases/{caseId:D}?handler=Save")
        {
            Content = Form(AntiforgeryValue(antiforgeryHtml), fields)
        };
        if (script)
        {
            request.Headers.Add("X-Requested-With", "fetch");
        }
        using var response = await client.SendAsync(request);
        return (
            response.StatusCode,
            await response.Content.ReadAsStringAsync(),
            response.Headers.Location?.OriginalString);
    }

    /// <summary>The Save form's own inputs, taken from an answer as the script's carry-forward takes them.</summary>
    private static (string Name, string Value)[] WithAuthority(
        (string Name, string Value)[] fields,
        string answer) =>
    [
        .. fields.Select(field => field.Name is "expectedVersion" or "operationKey" or "editLeaseToken"
            ? (field.Name, SaveFormValue(answer, field.Name))
            : field)
    ];

    private static string SaveFormValue(string html, string name)
    {
        var start = html.IndexOf("id=\"case-edit-form\"", StringComparison.Ordinal);
        Assert.True(start >= 0, "The answer must draw the Save form.");
        var end = html.IndexOf("</form>", start, StringComparison.Ordinal);
        return InputValue(html[start..end], name);
    }

    private static (string OperationKey, long ExpectedVersion, long Version) EditorCommit(string html)
    {
        var attribute = Regex.Match(html, "data-editor-commit=\"(?<value>[^\"]+)\"");
        Assert.True(attribute.Success, "The answer must confirm the commit.");
        using var json = JsonDocument.Parse(WebUtility.HtmlDecode(attribute.Groups["value"].Value));
        var commit = json.RootElement;
        return (
            commit.GetProperty("operationKey").GetString()!,
            commit.GetProperty("expectedVersion").GetInt64(),
            commit.GetProperty("version").GetInt64());
    }

    /// <summary>
    /// A mileage with no stated unit is in miles: the page shows Miles and
    /// the save records no unit of staff's, since nobody chose one (#2109).
    /// </summary>
    [Fact]
    public async Task ATypedMileageIsInMilesAndRecordsNoUnitOfStaffs()
    {
        using var factory = new IntakeWebApplicationFactory(
            useIntegrationTestAuthentication: true);
        var caseId = await AcceptCaseAsync(
            factory, "accept-case-vehicle-mileage-typed", withMileage: false);
        using var client = IntakeWebDriver.CreateClient(factory);
        await ClaimLeaseAsync(client, caseId, await GetHtmlAsync(client, $"/Cases/{caseId:D}"));

        await SaveMileageAsync(client, caseId, "51234", "Recorded the mileage read at inspection.");

        await using var scope = factory.Services.CreateAsyncScope();
        var data = await scope.ServiceProvider.GetRequiredService<ICaseDataQueries>()
            .GetAsync(caseId, CaseWorkSelector.Current, CancellationToken.None);
        Assert.NotNull(data);
        Assert.Equal(51234L, data!.Vehicle.Mileage.Confirmed?.Value);
        Assert.Null(data.Vehicle.MileageUnit.Confirmed);
        Assert.Null(data.Vehicle.MileageUnit.Fact);

        var saved = await GetHtmlAsync(client, $"/Cases/{caseId:D}");
        Assert.Equal("miles", SelectValue(saved, "vehicleMileageUnit"));
        // The read cell says Miles too, where it said Not recorded.
        Assert.Contains(">Miles</div>", saved, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ChangingMileageUnitToKilometresDoesNotConvertTheMileageValue()
    {
        using var factory = new IntakeWebApplicationFactory(
            useIntegrationTestAuthentication: true);
        var caseId = await AcceptCaseAsync(
            factory, "accept-case-vehicle-mileage-kilometres", withMileage: false);
        using var client = IntakeWebDriver.CreateClient(factory);
        await ClaimLeaseAsync(client, caseId, await GetHtmlAsync(client, $"/Cases/{caseId:D}"));

        await SaveMileageAsync(client, caseId, "42000", "Recorded the mileage read at inspection.");
        var editing = await GetHtmlAsync(client, $"/Cases/{caseId:D}");
        Assert.Equal("miles", SelectValue(editing, "vehicleMileageUnit"));
        await SaveMileageAsync(
            client,
            caseId,
            "42000",
            "Changed the odometer unit to kilometres.",
            "kilometres");

        await using var scope = factory.Services.CreateAsyncScope();
        var data = await scope.ServiceProvider.GetRequiredService<ICaseDataQueries>()
            .GetAsync(caseId, CaseWorkSelector.Current, CancellationToken.None);
        Assert.NotNull(data);
        Assert.Equal(42000L, data!.Vehicle.Mileage.Confirmed?.Value);
        Assert.Equal("kilometres", data.Vehicle.MileageUnit.Confirmed?.Value);

        // Back to Miles is back to the default: staff's unit goes.
        await SaveMileageAsync(client, caseId, "42000", "Changed the odometer unit back to miles.", "miles");

        await using var after = factory.Services.CreateAsyncScope();
        var restored = await after.ServiceProvider.GetRequiredService<ICaseDataQueries>()
            .GetAsync(caseId, CaseWorkSelector.Current, CancellationToken.None);
        Assert.Equal(42000L, restored!.Vehicle.Mileage.Confirmed?.Value);
        Assert.Null(restored.Vehicle.MileageUnit.Confirmed);
    }

    /// <summary>
    /// Emptying the box clears the unit with it. A unit standing behind a
    /// mileage that is gone is half an odometer reading, and the case record
    /// refuses one.
    /// </summary>
    [Fact]
    public async Task ClearingAMileageRemovesItsUnitToo()
    {
        using var factory = new IntakeWebApplicationFactory(
            useIntegrationTestAuthentication: true);
        var caseId = await AcceptCaseAsync(
            factory, "accept-case-vehicle-mileage-cleared", withMileage: false);
        using var client = IntakeWebDriver.CreateClient(factory);
        await ClaimLeaseAsync(client, caseId, await GetHtmlAsync(client, $"/Cases/{caseId:D}"));
        await SaveMileageAsync(client, caseId, "51234", "Recorded the mileage read at inspection.");

        await SaveMileageAsync(
            client, caseId, string.Empty, "Removed a mileage recorded against the wrong vehicle.");

        await using var scope = factory.Services.CreateAsyncScope();
        var data = await scope.ServiceProvider.GetRequiredService<ICaseDataQueries>()
            .GetAsync(caseId, CaseWorkSelector.Current, CancellationToken.None);
        Assert.NotNull(data);
        Assert.Null(data!.Vehicle.Mileage.Confirmed);
        Assert.Null(data.Vehicle.Mileage.Fact);
        Assert.Null(data.Vehicle.MileageUnit.Confirmed);
        Assert.Null(data.Vehicle.MileageUnit.Fact);
    }

    /// <summary>
    /// A registration staff record on a Case that came from an instruction
    /// reads on the ribbon and is what Search finds the Case by: the confirmed
    /// value reads before the instruction draft's (MP26001-p, 12 November 2026).
    /// </summary>
    [Fact]
    public async Task ARegistrationStaffRecordReadsOnTheRibbonAndInSearch()
    {
        using var factory = new IntakeWebApplicationFactory(
            useIntegrationTestAuthentication: true);
        var caseId = await AcceptCaseAsync(
            factory, "accept-case-vehicle-registration-recorded", withMileage: true);
        using var client = IntakeWebDriver.CreateClient(factory);
        await ClaimLeaseAsync(client, caseId, await GetHtmlAsync(client, $"/Cases/{caseId:D}"));
        var editing = await GetHtmlAsync(client, $"/Cases/{caseId:D}");
        Assert.Contains(">AB12CDE</span>", RibbonRegistrationCell(editing), StringComparison.Ordinal);

        // Changing a registration asks first (operator, 21 December 2026): the
        // save without script is refused and the page asks, holding what was
        // proposed in the box.
        string question;
        using (var refused = await client.PostAsync(
                   $"/Cases/{caseId:D}?handler=Save",
                   Form(
                       AntiforgeryValue(editing),
                       CurrentCaseSaveValues(
                           editing,
                           caseId,
                           vehicleMake: InputValue(editing, "vehicleMake"),
                           reason: "Corrected the registration from the vehicle's plate.",
                           vehicleRegistration: "CD34EFG"))))
        {
            Assert.Equal(HttpStatusCode.Redirect, refused.StatusCode);
            question = refused.Headers.Location!.OriginalString;
        }
        Assert.Contains("dialog=registration-change", question, StringComparison.Ordinal);
        // What was proposed is in the address, so a reload asks the same.
        Assert.Equal("CD34EFG", InputValue(await GetHtmlAsync(client, question), "vehicleRegistration"));
        var asking = await GetHtmlAsync(client, question);
        Assert.Contains(
            CaseWorkspaceLabels.Vehicle.RegistrationChangeWarning, asking, StringComparison.Ordinal);
        Assert.Contains(">AB12CDE</span>", RibbonRegistrationCell(asking), StringComparison.Ordinal);
        Assert.Equal("CD34EFG", InputValue(asking, "vehicleRegistration"));

        // Its button is the Case form's own submit, saying yes.
        using (var save = await client.PostAsync(
                   $"/Cases/{caseId:D}?handler=Save",
                   Form(
                       AntiforgeryValue(asking),
                       [
                           .. CurrentCaseSaveValues(
                               asking,
                               caseId,
                               vehicleMake: InputValue(asking, "vehicleMake"),
                               reason: "Corrected the registration from the vehicle's plate."),
                           ("confirmRegistrationChange", "true")
                       ])))
        {
            Assert.Equal(HttpStatusCode.Redirect, save.StatusCode);
        }

        var saved = await GetHtmlAsync(client, $"/Cases/{caseId:D}");
        Assert.Contains(">CD34EFG</span>", RibbonRegistrationCell(saved), StringComparison.Ordinal);
        var search = await GetHtmlAsync(client, "/Search?registration=CD34EFG");
        Assert.Contains(caseId.ToString("D"), search, StringComparison.Ordinal);
    }

    /// <summary>
    /// The registration question is never offered without what was proposed, and
    /// a form too large to retain still asks about the registration typed.
    /// </summary>
    [Fact]
    public async Task TheRegistrationQuestionKeepsItsProposalWhateverTheFormHolds()
    {
        using var factory = new IntakeWebApplicationFactory(
            useIntegrationTestAuthentication: true);
        var caseId = await AcceptCaseAsync(
            factory, "accept-case-vehicle-registration-proposal", withMileage: true);
        using var client = IntakeWebDriver.CreateClient(factory);
        await ClaimLeaseAsync(client, caseId, await GetHtmlAsync(client, $"/Cases/{caseId:D}"));
        var editing = await GetHtmlAsync(client, $"/Cases/{caseId:D}");

        // An address that names no proposal asks nothing.
        var bare = await GetHtmlAsync(client, $"/Cases/{caseId:D}?section=vehicle&dialog=registration-change");
        Assert.DoesNotContain(
            "id=\"case-registration-change-dialog\" class=\"dialog-backdrop\" data-dialog=\"case-registration-change-dialog\" data-dialog-open-on-load",
            bare, StringComparison.Ordinal);

        // A form over the retained size, proposing nothing at all: the question names the empty proposal.
        // Five retained-only fields at the retained cap are over the 8,000 characters kept.
        var big = new string('x', 2100);
        string[] large = ["note", "description", "content", "channel", "recipient"];
        string question;
        using (var refused = await client.PostAsync(
                   $"/Cases/{caseId:D}?handler=Save",
                   Form(
                       AntiforgeryValue(editing),
                       [
                           .. CurrentCaseSaveValues(editing, caseId, vehicleRegistration: ""),
                           .. large.Select(name => (name, big))
                       ])))
        {
            Assert.Equal(HttpStatusCode.Redirect, refused.StatusCode);
            question = refused.Headers.Location!.OriginalString;
        }
        Assert.Contains("emptied=true", question, StringComparison.Ordinal);
        foreach (var _ in new[] { 1, 2 })
        {
            var asking = await GetHtmlAsync(client, question);
            Assert.Contains("data-dialog-open-on-load", asking, StringComparison.Ordinal);
            Assert.Contains(
                "data-registration-new>" + Pegasus.Web.Presentation.OperatorLabels.CaseWorkspace.AbsentValue + "</span>",
                asking, StringComparison.Ordinal);
        }
    }

    /// <summary>
    /// The lookup button answers in a dialog and changes nothing; only what is
    /// ticked is written, and the edit session carries on (operator, 21
    /// December 2026).
    /// </summary>
    [Fact]
    public async Task TheLookupDialogChangesOnlyTheTickedValues()
    {
        using var baseFactory = new IntakeWebApplicationFactory(
            useIntegrationTestAuthentication: true);
        var adapter = new DialogLookup();
        using var factory = WithLookup(baseFactory, adapter);
        var caseId = await AcceptCaseAsync(
            factory, "accept-case-vehicle-lookup-dialog", withMileage: true);
        using var client = IntakeWebDriver.CreateClient(factory);
        await ClaimLeaseAsync(client, caseId, await GetHtmlAsync(client, $"/Cases/{caseId:D}"));

        var (page, dialog) = await PressLookupAsync(client, caseId, "dialog-press");

        Assert.Contains(CaseWorkspaceLabels.Vehicle.LookupDialogTitle, dialog, StringComparison.Ordinal);
        Assert.Contains("name=\"picks\" value=\"Make\"", dialog, StringComparison.Ordinal);
        Assert.Contains("name=\"picks\" value=\"Mileage\"", dialog, StringComparison.Ordinal);
        Assert.Contains(CaseWorkspaceLabels.Vehicle.LookupUseSelected, dialog, StringComparison.Ordinal);
        Assert.DoesNotContain(CaseWorkspaceLabels.Vehicle.LookupAllMatch, dialog, StringComparison.Ordinal);
        Assert.Equal(string.Empty, InputValue(page, "vehicleMake"));
        // The Case already holds its own model, which DVLA's differs from and which
        // is offered but not ticked.
        var modelBefore = InputValue(page, "vehicleModel");
        Assert.NotEqual("CAPTUR", modelBefore);

        await UseLookupAsync(client, caseId, dialog, "dialog-use", VehicleLookupPick.Make);

        var after = await GetHtmlAsync(client, $"/Cases/{caseId:D}?section=vehicle");
        Assert.Contains("data-case-editing=\"true\"", after, StringComparison.Ordinal);
        Assert.Equal("RENAULT", InputValue(after, "vehicleMake"));
        Assert.Equal(modelBefore, InputValue(after, "vehicleModel"));
    }

    /// <summary>
    /// With every value DVLA and DVSA gave already on the Case the dialog says
    /// so and offers nothing; the mileage row of a vehicle with no MOT history
    /// says why and does not stop the line.
    /// </summary>
    [Fact]
    public async Task TheLookupDialogSaysWhenEveryValueGivenMatches()
    {
        using var baseFactory = new IntakeWebApplicationFactory(
            useIntegrationTestAuthentication: true);
        var adapter = new DialogLookup { WithMot = false };
        using var factory = WithLookup(baseFactory, adapter);
        var caseId = await AcceptCaseAsync(
            factory, "accept-case-vehicle-lookup-match", withMileage: false);
        using var client = IntakeWebDriver.CreateClient(factory);
        await ClaimLeaseAsync(client, caseId, await GetHtmlAsync(client, $"/Cases/{caseId:D}"));

        var (_, offered) = await PressLookupAsync(client, caseId, "match-press");
        await UseLookupAsync(client, caseId, offered, "match-use", Enum.GetValues<VehicleLookupPick>());
        var (_, matched) = await PressLookupAsync(client, caseId, "match-press-again");

        Assert.Contains(CaseWorkspaceLabels.Vehicle.LookupAllMatch, matched, StringComparison.Ordinal);
        Assert.Contains(
            WebUtility.HtmlEncode(CaseWorkspaceLabels.Vehicle.NoMotHistory), matched, StringComparison.Ordinal);
        Assert.DoesNotContain("name=\"picks\"", matched, StringComparison.Ordinal);
        Assert.DoesNotContain(CaseWorkspaceLabels.Vehicle.LookupUseSelected, matched, StringComparison.Ordinal);
    }

    /// <summary>
    /// A registration the instruction gave with a space ("AB12 CDE") is the
    /// same registration the person typed without one: the dialog is drawn.
    /// </summary>
    [Fact]
    public async Task TheLookupDialogIsDrawnForARegistrationHeldWithASpace()
    {
        using var baseFactory = new IntakeWebApplicationFactory(
            useIntegrationTestAuthentication: true);
        using var factory = WithLookup(baseFactory, new DialogLookup());
        var caseId = await AcceptCaseAsync(
            factory, "accept-case-vehicle-lookup-spaced", withMileage: true);
        await using (var db = await factory.Services.GetRequiredService<IDbContextFactory<PegasusDbContext>>()
            .CreateDbContextAsync())
        {
            var registration = await db.CaseDataFields.SingleAsync(item =>
                item.WorkId == caseId && item.FieldName == CaseDataFieldNames.VehicleRegistration);
            registration.Value = "AB12 CDE";
            await db.SaveChangesAsync();
        }
        using var client = IntakeWebDriver.CreateClient(factory);
        await ClaimLeaseAsync(client, caseId, await GetHtmlAsync(client, $"/Cases/{caseId:D}"));

        var (_, dialog) = await PressLookupAsync(client, caseId, "spaced-press");

        Assert.Contains("name=\"picks\" value=\"Make\"", dialog, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TheLookupDialogForAVehicleNotFoundOffersOnlyCancel()
    {
        using var baseFactory = new IntakeWebApplicationFactory(
            useIntegrationTestAuthentication: true);
        var adapter = new DialogLookup { Outcome = VehicleLookupOutcome.NotFound };
        using var factory = WithLookup(baseFactory, adapter);
        var caseId = await AcceptCaseAsync(
            factory, "accept-case-vehicle-lookup-missing", withMileage: true);
        using var client = IntakeWebDriver.CreateClient(factory);
        await ClaimLeaseAsync(client, caseId, await GetHtmlAsync(client, $"/Cases/{caseId:D}"));

        var (_, dialog) = await PressLookupAsync(client, caseId, "missing-press");

        Assert.Contains("notice--danger", dialog, StringComparison.Ordinal);
        Assert.DoesNotContain("name=\"picks\"", dialog, StringComparison.Ordinal);
        Assert.DoesNotContain(CaseWorkspaceLabels.Vehicle.LookupUseSelected, dialog, StringComparison.Ordinal);
        Assert.Contains(">Cancel</a>", dialog, StringComparison.Ordinal);
    }

    private static WebApplicationFactory<Program> WithLookup(
        IntakeWebApplicationFactory factory,
        IVehicleLookupAdapter adapter) =>
        factory.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
        {
            services.RemoveAll<IVehicleLookupAdapter>();
            services.AddSingleton(adapter);
        }));

    /// <summary>Presses the button and follows it to the dialog it opens.</summary>
    private static async Task<(string Page, string Dialog)> PressLookupAsync(
        HttpClient client,
        Guid caseId,
        string operationKey)
    {
        var editing = await GetHtmlAsync(client, $"/Cases/{caseId:D}");
        using var pressed = await client.PostAsync(
            $"/Cases/{caseId:D}/Vehicle?handler=RequestVehicleLookup",
            Form(
                AntiforgeryValue(editing),
                ("id", caseId.ToString("D")),
                ("expectedVersion", InputValue(editing, "expectedVersion")),
                ("operationKey", operationKey),
                ("editLeaseToken", InputValue(editing, "editLeaseToken")),
                ("registration", "AB12CDE")));
        Assert.Equal(HttpStatusCode.Redirect, pressed.StatusCode);
        var address = pressed.Headers.Location!.OriginalString;
        Assert.Contains("dialog=vehicle-lookup", address, StringComparison.Ordinal);

        var page = await GetHtmlAsync(client, address);
        var start = page.IndexOf("id=\"case-vehicle-lookup-dialog\"", StringComparison.Ordinal);
        Assert.True(start >= 0, "The lookup dialog is drawn.");
        return (page, page[start..(page.IndexOf("</section>", start, StringComparison.Ordinal))]);
    }

    private static async Task UseLookupAsync(
        HttpClient client,
        Guid caseId,
        string dialog,
        string operationKey,
        params VehicleLookupPick[] picks)
    {
        var editing = await GetHtmlAsync(client, $"/Cases/{caseId:D}");
        using var used = await client.PostAsync(
            $"/Cases/{caseId:D}/Vehicle?handler=UseVehicleLookup",
            Form(
                AntiforgeryValue(editing),
                [
                    ("id", caseId.ToString("D")),
                    ("expectedVersion", InputValue(editing, "expectedVersion")),
                    ("operationKey", operationKey),
                    ("editLeaseToken", InputValue(editing, "editLeaseToken")),
                    ("observationId", InputValue(dialog, "observationId")),
                    .. picks.Select(pick => ("picks", pick.ToString()))
                ]));
        Assert.Equal(HttpStatusCode.Redirect, used.StatusCode);
    }

    /// <summary>DVLA and DVSA's answer for the dialog's tests.</summary>
    private sealed class DialogLookup : IVehicleLookupAdapter
    {
        public VehicleLookupOutcome Outcome { get; init; } = VehicleLookupOutcome.Current;

        public bool WithMot { get; init; } = true;

        public Task<VehicleLookupResult> LookupAsync(
            VehicleLookupRequest request, CancellationToken cancellationToken)
        {
            var at = IntakeWebApplicationFactory.FixedUtcNow;
            var found = Outcome == VehicleLookupOutcome.Current;
            MotTestObservation[] tests = found && WithMot
                ?
                [
                    new(new(2029, 3, 20), "PASSED", new(2030, 3, 19), 22_000, VehicleMileageUnit.Miles),
                    new(new(2030, 3, 20), "PASSED", new(2031, 3, 19), 30_000, VehicleMileageUnit.Miles),
                    new(new(2031, 3, 18), "PASSED", new(2032, 3, 17), 38_000, VehicleMileageUnit.Miles),
                ]
                : [];
            return Task.FromResult(new VehicleLookupResult(
                request.Registration,
                Outcome,
                "offline-replay",
                "fixture-v1",
                "dialog-response",
                at,
                at,
                at,
                found
                    ? new("RENAULT", "CAPTUR", 2016, 1_461, "DIESEL", "M1", "2 AXLE RIGID BODY", 1_800, Colour: "BLUE")
                    : null,
                tests,
                null,
                null));
        }
    }

    /// <summary>
    /// Blank means blank: emptying a looked-up make on the Case page
    /// leaves the box empty after the save and on every later read, and
    /// saving the page again keeps it empty.
    /// </summary>
    [Fact]
    public async Task EmptyingALookedUpMakeKeepsTheBoxEmptyAfterTheSaveAndOnReload()
    {
        using var factory = new IntakeWebApplicationFactory(
            useIntegrationTestAuthentication: true);
        var caseId = await AcceptCaseAsync(
            factory, "accept-case-vehicle-make-emptied", withMileage: true);
        await using (var seed = factory.Services.CreateAsyncScope())
        {
            await using var context = await seed.ServiceProvider
                .GetRequiredService<IDbContextFactory<PegasusDbContext>>()
                .CreateDbContextAsync();
            context.CaseDataFields.Add(new CaseDataFieldEntity
            {
                WorkId = caseId,
                FieldName = CaseDataFieldNames.VehicleMake,
                ValueKind = CaseDataCodes.Fact,
                ValueType = CaseDataCodes.Text,
                Value = "FORD",
                SourceKind = CaseDataCodes.VehicleLookup,
                SourceIdentity = Guid.NewGuid().ToString("D"),
                SourceLabel = "offline-replay/fixture-v1",
                PolicyKey = VehicleLookupFillPolicy.PolicyKey,
                PolicyVersion = VehicleLookupFillPolicy.PolicyVersion
            });
            await context.SaveChangesAsync();
        }

        using var client = IntakeWebDriver.CreateClient(factory);
        await ClaimLeaseAsync(client, caseId, await GetHtmlAsync(client, $"/Cases/{caseId:D}"));
        var editing = await GetHtmlAsync(client, $"/Cases/{caseId:D}");
        Assert.Equal("FORD", InputValue(editing, "vehicleMake"));

        using (var save = await client.PostAsync(
                   $"/Cases/{caseId:D}?handler=Save",
                   Form(
                       AntiforgeryValue(editing),
                       CurrentCaseSaveValues(
                           editing,
                           caseId,
                           vehicleMake: string.Empty,
                           reason: "The looked-up make is not this vehicle's."))))
        {
            Assert.Equal(HttpStatusCode.Redirect, save.StatusCode);
        }

        var saved = await GetHtmlAsync(client, $"/Cases/{caseId:D}");
        Assert.Equal(string.Empty, InputValue(saved, "vehicleMake"));
        using (var again = await client.PostAsync(
                   $"/Cases/{caseId:D}?handler=Save",
                   Form(
                       AntiforgeryValue(saved),
                       CurrentCaseSaveValues(
                           saved,
                           caseId,
                           vehicleMake: InputValue(saved, "vehicleMake"),
                           reason: "Saved the page as it stands."))))
        {
            Assert.Equal(HttpStatusCode.Redirect, again.StatusCode);
        }

        var reloaded = await GetHtmlAsync(client, $"/Cases/{caseId:D}");
        Assert.Equal(string.Empty, InputValue(reloaded, "vehicleMake"));
        Assert.DoesNotContain("FORD", reloaded, StringComparison.Ordinal);
        await using var scope = factory.Services.CreateAsyncScope();
        var data = await scope.ServiceProvider.GetRequiredService<ICaseDataQueries>()
            .GetAsync(caseId, CaseWorkSelector.Current, CancellationToken.None);
        Assert.NotNull(data);
        Assert.True(data.Vehicle.Make.Cleared);
        Assert.Null(data.Vehicle.Make.Current);
        Assert.Equal("Focus", data.Vehicle.Model.Current?.Value);
    }

    private static string RibbonRegistrationCell(string html)
    {
        var start = html.IndexOf("<div class=\"ribbon-item ribbon-registration\">", StringComparison.Ordinal);
        Assert.True(start >= 0, "The ribbon has a Registration cell.");
        return html[start..html.IndexOf("<div class=\"ribbon-item\">", start, StringComparison.Ordinal)];
    }

    private static async Task<Guid> AcceptCaseAsync(
        WebApplicationFactory<Program> factory,
        string operationKey,
        bool withMileage,
        CaseType caseType = CaseType.Inspection)
    {
        await AllocationTestData.SeedPrincipalAsync(factory.Services, QdosPrincipal.Code);
        var receipt = await AllocationTestData.StoreDefinitiveReceiptAsync(
            factory.Services,
            caseType,
            QdosPrincipal.Code);
        await SeedAcceptedWorkspaceValuesAsync(factory.Services, receipt.Id, withMileage);
        await using var scope = factory.Services.CreateAsyncScope();
        var accepted = await scope.ServiceProvider.GetRequiredService<IAcceptIntake>()
            .ExecuteAsync(
                new(
                    receipt.Id,
                    0,
                    ActionActor.Staff(
                        DevelopmentOfflineIdentity.AdministratorId,
                        [StaffRole.Administrator]),
                    operationKey,
                    caseType,
                    QdosPrincipal.Code,
                    new(true, true),
                    AcceptedInspectionDeadline: new DateOnly(2031, 5, 20)),
                CancellationToken.None);
        return accepted.Identity.CaseId;
    }

    private static async Task SaveMileageAsync(
        HttpClient client,
        Guid caseId,
        string mileage,
        string reason,
        string? mileageUnit = null)
    {
        var editing = await GetHtmlAsync(client, $"/Cases/{caseId:D}");
        Assert.Contains("data-case-editing=\"true\"", editing, StringComparison.Ordinal);
        using var save = await client.PostAsync(
            $"/Cases/{caseId:D}?handler=Save",
            Form(
                AntiforgeryValue(editing),
                CurrentCaseSaveValues(
                    editing,
                    caseId,
                    vehicleMake: InputValue(editing, "vehicleMake"),
                    reason: reason,
                    vehicleMileage: mileage,
                    vehicleMileageUnit: mileageUnit)));
        Assert.Equal(HttpStatusCode.Redirect, save.StatusCode);
    }

    [Fact]
    public async Task ASecondStaffClientCannotClaimOrSaveOverAnActiveVehicleEditor()
    {
        using var baseFactory = new IntakeWebApplicationFactory();
        using var factory = baseFactory.WithWebHostBuilder(builder =>
            builder.ConfigureServices(services =>
                services.PostConfigure<PolicySchemeOptions>(
                    "Pegasus",
                    options => options.ForwardDefaultSelector = static _ =>
                        IdentityConstants.ApplicationScheme)));
        await AllocationTestData.SeedPrincipalAsync(factory.Services, QdosPrincipal.Code);
        var receipt = await AllocationTestData.StoreDefinitiveReceiptAsync(
            factory.Services,
            CaseType.Inspection,
            QdosPrincipal.Code);
        await SeedAcceptedWorkspaceValuesAsync(factory.Services, receipt.Id);
        var actor = ActionActor.Staff(
            DevelopmentOfflineIdentity.AdministratorId,
            [StaffRole.Administrator]);
        await using var scope = factory.Services.CreateAsyncScope();
        var accepted = await scope.ServiceProvider.GetRequiredService<IAcceptIntake>()
            .ExecuteAsync(
                new(
                    receipt.Id,
                    0,
                    actor,
                    "accept-case-vehicle-two-editors",
                    CaseType.Inspection,
                    QdosPrincipal.Code,
                    new(true, true),
                    AcceptedInspectionDeadline: new DateOnly(2031, 5, 20)),
                CancellationToken.None);
        var caseId = accepted.Identity.CaseId;

        await CreateEngineerAsync(factory.Services, "vehicle-editor-one", "Password-1");
        await CreateEngineerAsync(factory.Services, "vehicle-editor-two", "Password-1");
        using var firstClient = await SignInAsync(factory, "vehicle-editor-one", "Password-1");
        using var secondClient = await SignInAsync(factory, "vehicle-editor-two", "Password-1");

        var firstAvailable = await GetHtmlAsync(firstClient, $"/Cases/{caseId:D}");
        var secondAvailable = await GetHtmlAsync(secondClient, $"/Cases/{caseId:D}");
        Assert.Contains("<strong>vehicle-editor-one</strong>", firstAvailable, StringComparison.Ordinal);
        Assert.Contains("<strong>vehicle-editor-two</strong>", secondAvailable, StringComparison.Ordinal);
        await ClaimLeaseAsync(firstClient, caseId, firstAvailable);
        var firstEditing = await GetHtmlAsync(firstClient, $"/Cases/{caseId:D}");

        using (var claim = await secondClient.PostAsync(
                   $"/Cases/{caseId:D}?handler=ClaimLease",
                   Form(
                       AntiforgeryValue(secondAvailable),
                       ("id", caseId.ToString("D")),
                       ("expectedVersion", InputValue(secondAvailable, "expectedVersion")),
                       ("operationKey", InputValue(secondAvailable, "operationKey")))))
        {
            Assert.Equal(HttpStatusCode.Redirect, claim.StatusCode);
        }

        using (var overwrite = await secondClient.PostAsync(
                   $"/Cases/{caseId:D}?handler=Save",
                   Form(
                       AntiforgeryValue(secondAvailable),
                       CurrentCaseSaveValues(
                           firstEditing,
                           caseId,
                           vehicleMake: "Renault",
                           reason: "Attempted competing vehicle correction."))))
        {
            Assert.Equal(HttpStatusCode.Redirect, overwrite.StatusCode);
        }

        var beforeFirstSave = await scope.ServiceProvider.GetRequiredService<ICaseDataQueries>()
            .GetAsync(caseId, CaseWorkSelector.Current, CancellationToken.None);
        Assert.NotNull(beforeFirstSave);
        Assert.Null(beforeFirstSave!.Vehicle.Make.Confirmed);

        using (var firstSave = await firstClient.PostAsync(
                   $"/Cases/{caseId:D}?handler=Save",
                   Form(
                       AntiforgeryValue(firstEditing),
                       CurrentCaseSaveValues(
                           firstEditing,
                           caseId,
                           vehicleMake: "Ford"))))
        {
            Assert.Equal(HttpStatusCode.Redirect, firstSave.StatusCode);
        }

        var saved = await scope.ServiceProvider.GetRequiredService<ICaseDataQueries>()
            .GetAsync(caseId, CaseWorkSelector.Current, CancellationToken.None);
        Assert.NotNull(saved);
        Assert.Equal("Ford", saved!.Vehicle.Make.Confirmed?.Value);
        Assert.Equal("AB12CDE", saved.Vehicle.Registration.Fact?.Value);
    }

    private static async Task SeedAcceptedWorkspaceValuesAsync(
        IServiceProvider services,
        Guid receiptId,
        bool withMileage = true)
    {
        var fields = new[]
        {
            Field("Claimant name", "Jane Example"),
            Field("Claim number", "QDOS-123"),
            Field("Vehicle registration", "AB12CDE"),
            Field("Vehicle model", "Focus"),
            Field("Vehicle mileage", "42000"),
            Field("Vehicle mileage unit", "miles"),
            Field("Accident circumstances", "Rear-end impact at a roundabout."),
            Field("Incident date", "2031-04-01"),
            Field("Inspection date", "2031-05-20"),
            Field("Inspection address", "1 Test Street, London"),
            Field("Claimant contact number", "07700 900123"),
            Field("Claimant address", "12 Example Street, Leeds, LS1 1AA"),
            Field("VAT status", "VAT registered")
        };
        if (!withMileage)
        {
            fields = [.. fields.Where(field =>
                !field.Name.StartsWith("Vehicle mileage", StringComparison.Ordinal))];
        }

        await using var scope = services.CreateAsyncScope();
        var contextFactory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>();
        await using var context = await contextFactory.CreateDbContextAsync();
        var draft = await context.InstructionDrafts.SingleAsync(item => item.IntakeReceiptId == receiptId);
        draft.ClaimantName = "Jane Example";
        draft.ClaimNumber = "QDOS-123";
        draft.VehicleModel = "Focus";
        draft.VehicleMileage = withMileage ? 42000 : null;
        draft.VehicleMileageUnit = withMileage ? "miles" : null;
        draft.AccidentCircumstances = "Rear-end impact at a roundabout.";
        draft.DateOfIncident = new DateOnly(2031, 4, 1);
        draft.InspectionDate = new DateOnly(2031, 5, 20);
        draft.InspectionAddress = "1 Test Street, London";
        draft.ClaimantContactNumber = "07700 900123";
        draft.ClaimantAddress = "12 Example Street, Leeds, LS1 1AA";
        draft.VatStatus = "VAT registered";
        var receipt = await context.IntakeReceipts.SingleAsync(item => item.Id == receiptId);
        receipt.FieldsJson = EfIntakeReceiptStore.SerializeFields(fields);
        await context.SaveChangesAsync();
    }

    private static InstructionReviewField Field(string name, string value) => new(
        name,
        value,
        [new(value, IntakeEvidenceSource.DocumentContent, "retained vehicle-save test instruction")],
        IsDefaulted: false,
        HasConflict: false);

    private static (string Name, string Value)[] CurrentCaseSaveValues(
        string html,
        Guid caseId,
        string vehicleMake = "Ford",
        string reason = "Corrected vehicle make from retained instruction.",
        string? vehicleMileage = null,
        string? vehicleMileageUnit = null,
        string? vehicleRegistration = null) =>
    [
        ("id", caseId.ToString("D")),
        ("expectedVersion", InputValue(html, "expectedVersion")),
        ("operationKey", InputValue(html, "operationKey")),
        ("editLeaseToken", InputValue(html, "editLeaseToken")),
        ("reason", reason),
        ("claimantName", InputValue(html, "claimantName")),
        ("claimantContactNumber", InputValue(html, "claimantContactNumber")),
        ("claimantAddress", InputValue(html, "claimantAddress")),
        ("claimNumber", InputValue(html, "claimNumber")),
        ("vehicleRegistration", vehicleRegistration ?? InputValue(html, "vehicleRegistration")),
        ("vehicleMake", vehicleMake),
        ("vehicleModel", InputValue(html, "vehicleModel")),
        ("vehicleMileage", vehicleMileage ?? InputValue(html, "vehicleMileage")),
        ("vehicleMileageUnit", vehicleMileageUnit ?? SelectValue(html, "vehicleMileageUnit")),
        ("accidentCircumstances", TextareaValue(html, "accidentCircumstances")),
        ("incidentDate", InputValue(html, "incidentDate")),
        ("dueBy", InputValue(html, "dueBy")),
        ("claimSourceContactName", InputValue(html, "claimSourceContactName")),
        ("claimSourceContactTelephone", InputValue(html, "claimSourceContactTelephone")),
        ("claimSourceContactEmail", InputValue(html, "claimSourceContactEmail")),
        ("vatStatus", SelectValue(html, "vatStatus")),
        ("inspectionDate", InputValue(html, "inspectionDate")),
        ("inspectionDeadline", InputValue(html, "inspectionDeadline")),
        ("inspectionAddress", InputValue(html, "inspectionAddress")),
        ("storageLocation", InputValue(html, "storageLocation"))
    ];

    internal static async Task ClaimLeaseAsync(HttpClient client, Guid caseId, string html)
    {
        using var claim = await client.PostAsync(
            $"/Cases/{caseId:D}?handler=ClaimLease",
            Form(
                AntiforgeryValue(html),
                ("id", caseId.ToString("D")),
                ("expectedVersion", InputValue(html, "expectedVersion")),
                ("operationKey", InputValue(html, "operationKey"))));
        Assert.Equal(HttpStatusCode.Redirect, claim.StatusCode);
    }

    private static async Task<HttpClient> SignInAsync(
        WebApplicationFactory<Program> factory,
        string userName,
        string password)
    {
        var client = factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            AllowAutoRedirect = false,
            BaseAddress = new Uri("https://localhost:7139")
        });
        var signIn = await GetHtmlAsync(client, "/Account/SignIn");
        using var response = await client.PostAsync(
            "/Account/SignIn",
            Form(
                AntiforgeryValue(signIn),
                ("UserName", userName),
                ("Password", password)));
        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        Assert.Contains(
            response.Headers.GetValues("Set-Cookie"),
            value => value.StartsWith("__Host-Pegasus=", StringComparison.Ordinal));
        return client;
    }

    private static async Task CreateEngineerAsync(
        IServiceProvider services,
        string userName,
        string password)
    {
        await using var scope = services.CreateAsyncScope();
        var users = scope.ServiceProvider.GetRequiredService<UserManager<PegasusIdentityUser>>();
        var user = new PegasusIdentityUser
        {
            Id = Guid.NewGuid(),
            UserName = userName,
            IsEnabled = true,
            MustChangePassword = false
        };
        Assert.True((await users.CreateAsync(user, password)).Succeeded);
        Assert.True((await users.AddToRoleAsync(user, StaffRole.Engineer.ToString())).Succeeded);
    }

    private static FormUrlEncodedContent Form(
        string antiforgeryToken,
        params (string Name, string Value)[] values) =>
        new(values
            .Select(value => KeyValuePair.Create(value.Name, value.Value))
            .Append(KeyValuePair.Create("__RequestVerificationToken", antiforgeryToken)));

    private static string InputValue(string html, string name)
    {
        var input = Regex.Match(
            html,
            $"<input[^>]*name=\\\"{Regex.Escape(name)}\\\"[^>]*>",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        Assert.True(input.Success, $"The Case form must render '{name}'.");
        var value = Regex.Match(
            input.Value,
            "value=\\\"(?<value>[^\\\"]*)\\\"",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        return value.Success
            ? WebUtility.HtmlDecode(value.Groups["value"].Value)
            : string.Empty;
    }

    private static string SelectValue(string html, string name)
    {
        var select = Regex.Match(
            html,
            $"<select[^>]*name=\\\"{Regex.Escape(name)}\\\"[^>]*>.*?</select>",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Singleline);
        Assert.True(select.Success, $"The Case form must render '{name}' as a select.");
        var selectedOption = Regex.Match(
            select.Value,
            "<option[^>]*\\sselected(?:=\\\"[^\\\"]*\\\")?[^>]*>",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        Assert.True(selectedOption.Success, $"The Case form select '{name}' must have a selected option.");
        var value = Regex.Match(
            selectedOption.Value,
            "value=\\\"(?<value>[^\\\"]*)\\\"",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        Assert.True(value.Success, $"The selected option for '{name}' must have a value.");
        return WebUtility.HtmlDecode(value.Groups["value"].Value);
    }

    private static string TextareaValue(string html, string name)
    {
        var textarea = Regex.Match(
            html,
            $"<textarea[^>]*name=\\\"{Regex.Escape(name)}\\\"[^>]*>(?<value>.*?)</textarea>",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Singleline);
        Assert.True(textarea.Success, $"The Case form must render '{name}'.");
        return WebUtility.HtmlDecode(textarea.Groups["value"].Value);
    }

    private static string AntiforgeryValue(string html)
    {
        var value = InputValue(html, "__RequestVerificationToken");
        Assert.False(string.IsNullOrEmpty(value), "The Case antiforgery token must have a value.");
        return value;
    }
}
