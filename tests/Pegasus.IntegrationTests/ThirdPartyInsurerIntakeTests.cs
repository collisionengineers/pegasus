using System.Text.Json;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Pegasus.Core.Cases;
using Pegasus.Core.Identity;
using Pegasus.Core.Intake;
using Pegasus.Core.Lifecycle;
using Pegasus.Core.Workflow;
using Pegasus.Infrastructure.Persistence;
using static Pegasus.IntegrationTests.AutomationMcpTestSupport;

namespace Pegasus.IntegrationTests;

/// <summary>
/// The third party insurer from an e-mailed QDOS instruction to the stored Case
/// and the Automation read (operator, 4 December 2026): real intake, allocation,
/// persistence and HTTP against /mcp. The letter's details are invented.
/// </summary>
[Trait("Category", "SqlServer")]
public sealed class ThirdPartyInsurerIntakeTests
{
    [Theory]
    [InlineData("row", ", TP Representative Name row")]
    [InlineData("note", ", Hastings note")]
    public async Task AnInsurerReadFromTheLetterIsStoredOnTheCaseAndReadByAutomation(string anchor, string place)
    {
        // The note wraps, as it does in the letters.
        var printed = anchor == "row"
            ? "TP Representative Name: Hastings Direct"
            : "Please note this is a Hastings\nInsurance case. DO NOT produce an audit\nreport.";
        using var factory = new IntakeWebApplicationFactory(TimeProvider.System);
        using var mcpFactory = WithAutomationMcp(factory);
        string[] thirdPartyRows = ["TP Vehicle: EXAMPLE HATCHBACK", "TP Registration: CD34 EFG", printed];
        var letter = IntakeTestEvidence.CreateDefinitiveQdosInstructionDocument(
            claimantName: "Synthetic Person",
            claimNumber: "SYN-TPI-001",
            registration: "AB12 CDE",
            additionalLines: thirdPartyRows);
        var receiptId = await MailboxIntakeTestData.SubmitAndProcessAsync(
            mcpFactory.Services,
            IntakeTestEvidence.CreateEmail(
                "instruction.eml",
                "Please see the attached instruction.",
                attachments: [("100_1_LtrtoEngineerIn.pdf", "application/pdf", letter)]));

        Guid caseId;
        await using (var scope = mcpFactory.Services.CreateAsyncScope())
        {
            var receipt = Assert.IsType<IntakeReceipt>(await scope.ServiceProvider
                .GetRequiredService<IIntakeReceiptQueries>()
                .GetAsync(receiptId, CancellationToken.None));
            var read = Assert.Single(receipt.Fields, field => field.Name == "Third party insurer");
            Assert.Equal(ThirdPartyInsurers.Hastings, read.SuggestedValue);
            caseId = Assert.IsType<Guid>(receipt.CurrentCaseId);

            var data = Assert.IsType<CaseDataProjection>(await scope.ServiceProvider
                .GetRequiredService<ICaseDataQueries>()
                .GetAsync(caseId, CaseWorkSelector.Current, CancellationToken.None));
            var fact = Assert.IsType<CaseDataValue<string>>(data.Claim.ThirdPartyInsurer.Fact);
            Assert.Equal(ThirdPartyInsurers.Hastings, fact.Value);
            Assert.Equal(CaseDataSourceKind.IntakeEvidence, fact.Source.Kind);
            Assert.Equal(receipt.Id.ToString("D"), fact.Source.Identity);
            Assert.StartsWith("PdfContent:", fact.Source.Label, StringComparison.Ordinal);
            Assert.EndsWith(place, fact.Source.Label, StringComparison.Ordinal);
        }

        using var client = mcpFactory.CreateClient();
        var token = await RequestTokenAsync(client, AllScopes);
        using var get = await PostMcpAsync(client, token, ToolCallPayload(1, "pegasus_case_get", new { caseId, limit = 1 }));
        var structured = await ReadStructuredContentAsync(get);
        var insurer = structured.GetProperty("thirdPartyInsurer");
        Assert.Equal(JsonValueKind.String, insurer.ValueKind);
        Assert.Equal(ThirdPartyInsurers.Hastings, insurer.GetString());
    }

    [Theory]
    [InlineData("yellow-note")]
    [InlineData("representative-row")]
    [InlineData("advantage")]
    public async Task CreateAuditUsesTheThirdPartyInsurerReadFromTheCurrentQdosLetter(string scenario)
    {
        using var factory = new IntakeWebApplicationFactory(TimeProvider.System);
        await SetHastingsClaimSourceAllowAsync(factory);
        string[] additionalLines = scenario switch
        {
            "yellow-note" =>
            [
                "TP Vehicle: EXAMPLE HATCHBACK",
                "TP Registration: CD34 EFG",
                "Please note this is a Hastings\nInsurance case. DO NOT produce an audit\nreport."
            ],
            "representative-row" =>
            [
                "TP Vehicle: EXAMPLE HATCHBACK",
                "TP Registration: CD34 EFG",
                "TP Representative Name: Hastings Direct"
            ],
            "advantage" =>
            [
                "TP Vehicle: EXAMPLE HATCHBACK",
                "TP Registration: CD34 EFG",
                "TP Representative Name: Advantage Insurance Company LTD"
            ],
            _ => throw new ArgumentOutOfRangeException(nameof(scenario))
        };
        var letter = IntakeTestEvidence.CreateDefinitiveQdosInstructionDocument(
            claimantName: "Synthetic Person",
            claimNumber: $"SYN-TPI-{scenario}",
            registration: "AB12 CDE",
            additionalLines: additionalLines);
        var receiptId = await MailboxIntakeTestData.SubmitAndProcessAsync(
            factory.Services,
            IntakeTestEvidence.CreateEmail(
                "instruction.eml",
                "Please see the attached instruction.",
                subject: "QDOS engineer notification",
                attachments: [("100_1_LtrtoEngineerIn.pdf", "application/pdf", letter)]));

        Guid caseId;
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var services = scope.ServiceProvider;
            var receipt = Assert.IsType<IntakeReceipt>(await services
                .GetRequiredService<IIntakeReceiptQueries>()
                .GetAsync(receiptId, CancellationToken.None));
            caseId = Assert.IsType<Guid>(receipt.CurrentCaseId);

            await using var context = await services.GetRequiredService<IDbContextFactory<PegasusDbContext>>()
                .CreateDbContextAsync();
            Assert.Equal(CaseTypeCodes.InspectionAndAudit,
                await context.Cases.Where(item => item.Id == caseId).Select(item => item.Type).SingleAsync());
            var insurerValues = await context.CaseDataFields.AsNoTracking()
                .Where(field => field.WorkId == caseId && field.FieldName == CaseDataFieldNames.ThirdPartyInsurer)
                .Select(field => field.Value)
                .ToListAsync();
            if (scenario == "advantage")
            {
                Assert.Empty(insurerValues);
            }
            else
            {
                Assert.Equal(ThirdPartyInsurers.Hastings, Assert.Single(insurerValues));
            }

            var claimSourceCount = await context.CaseDataFields.AsNoTracking()
                .CountAsync(field => field.WorkId == caseId && field.FieldName == CaseDataFieldNames.ClaimSourceId);
            if (scenario == "advantage")
            {
                Assert.Equal(0, claimSourceCount);
                var sourceId = await context.Organizations.AsNoTracking()
                    .Where(item => item.Role == "claim_source" && item.Name == "Hastings Insurance")
                    .Select(item => item.Id)
                    .SingleAsync();
                var snapshot = await context.CaseDataSnapshots.Include(item => item.Fields)
                    .SingleAsync(item => item.WorkId == caseId);
                snapshot.Fields.Add(new CaseDataFieldEntity
                {
                    WorkId = caseId,
                    Snapshot = snapshot,
                    FieldName = CaseDataFieldNames.ClaimSourceId,
                    ValueKind = CaseDataCodes.Fact,
                    ValueType = CaseDataCodes.Text,
                    Value = sourceId.ToString("D"),
                    SourceKind = CaseDataCodes.IntakeEvidence,
                    SourceIdentity = "test-hastings-claim-source",
                    SourceLabel = "instruction.pdf",
                    PolicyKey = "qdos-instruction",
                    PolicyVersion = 1
                });
                await context.SaveChangesAsync();
                Assert.Equal(1, await context.CaseDataFields.AsNoTracking()
                    .CountAsync(field => field.WorkId == caseId && field.FieldName == CaseDataFieldNames.ClaimSourceId));
            }
            else
            {
                var expectedClaimSources = scenario == "yellow-note" ? 1 : 0;
                Assert.Equal(expectedClaimSources, claimSourceCount);
                if (scenario == "yellow-note")
                {
                    var sourceValue = Assert.Single(await context.CaseDataFields.AsNoTracking()
                        .Where(field => field.WorkId == caseId && field.FieldName == CaseDataFieldNames.ClaimSourceId)
                        .Select(field => field.Value)
                        .ToListAsync());
                    var sourceName = await context.Organizations.AsNoTracking()
                        .Where(item => item.Id == Guid.Parse(sourceValue))
                        .Select(item => item.Name)
                        .SingleAsync();
                    Assert.Equal("Hastings Insurance", sourceName);
                }
            }
        }

        var engineerId = await SeedEngineerAsync(factory, $"hastings-audit-{scenario}");
        await SetAssignedEngineerAsync(factory, caseId, engineerId);
        await using var auditScope = factory.Services.CreateAsyncScope();
        var servicesForAudit = auditScope.ServiceProvider;
        var workflow = await servicesForAudit.GetRequiredService<ICaseWorkflowQueries>()
            .GetAsync(caseId, CancellationToken.None)
            ?? throw new InvalidOperationException("The accepted Case has no workflow.");
        var actor = ActionActor.Staff(engineerId, [StaffRole.Engineer]);
        var lease = await servicesForAudit.GetRequiredService<ILeaseCaseForEdit>().ClaimAsync(
            new(caseId, workflow.Version, actor, $"claim-hastings-audit-{scenario}"),
            CancellationToken.None);
        var request = new CreateAuditRequest(
            caseId,
            workflow.Version,
            actor,
            $"create-hastings-audit-{scenario}",
            lease.Token);

        if (scenario == "advantage")
        {
            var created = await servicesForAudit.GetRequiredService<ICreateAudit>()
                .ExecuteAsync(request, CancellationToken.None);
            Assert.False(created.IsReplay);
            Assert.Equal(caseId, created.Case.CaseId);
            return;
        }

        var refusal = await Assert.ThrowsAsync<AuditCreationException>(
            () => servicesForAudit.GetRequiredService<ICreateAudit>().ExecuteAsync(request, CancellationToken.None));
        Assert.Equal(AuditRefusal.ClaimSourceLimit, refusal.Refusal);
        Assert.Equal("Audit not produced — Hastings rule (no audit on any Case).", refusal.Message);
    }

    private static async Task SetHastingsClaimSourceAllowAsync(IntakeWebApplicationFactory factory)
    {
        await using var context = await (await factory.DatabaseAsync).CreateContextAsync();
        var updated = await context.Organizations
            .Where(item => item.Role == "claim_source" && item.Name == "Hastings Insurance")
            .ExecuteUpdateAsync(update => update.SetProperty(item => item.AuditReports, "allow"));
        Assert.Equal(1, updated);
    }

    private static async Task SetAssignedEngineerAsync(
        IntakeWebApplicationFactory factory, Guid caseId, Guid engineerId)
    {
        await using var context = await (await factory.DatabaseAsync).CreateContextAsync();
        var updated = await context.CaseWorkflows.Where(item => item.CaseId == caseId)
            .ExecuteUpdateAsync(update => update
                .SetProperty(item => item.State, nameof(CaseLifecycleState.ReportPreparation))
                .SetProperty(item => item.AssignedEngineerId, (Guid?)engineerId)
                .SetProperty(item => item.SignOffEngineerId, (Guid?)engineerId));
        Assert.Equal(1, updated);
    }

    private static async Task<Guid> SeedEngineerAsync(IntakeWebApplicationFactory factory, string userName)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        await using var context = await scope.ServiceProvider
            .GetRequiredService<IDbContextFactory<PegasusDbContext>>()
            .CreateDbContextAsync();
        var role = await context.Roles.SingleAsync(item => item.NormalizedName == "ENGINEER");
        var engineerId = Guid.NewGuid();
        var unique = $"{userName}-{engineerId:N}";
        context.Users.Add(new PegasusIdentityUser
        {
            Id = engineerId,
            UserName = unique,
            NormalizedUserName = unique.ToUpperInvariant(),
            IsEnabled = true,
            MustChangePassword = false,
            SecurityStamp = Guid.NewGuid().ToString("N"),
            ConcurrencyStamp = Guid.NewGuid().ToString("N")
        });
        context.UserRoles.Add(new IdentityUserRole<Guid> { UserId = engineerId, RoleId = role.Id });
        await context.SaveChangesAsync();
        return engineerId;
    }
}
