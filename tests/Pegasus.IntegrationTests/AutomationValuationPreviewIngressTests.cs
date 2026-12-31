using System.Globalization;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Pegasus.Core.Assessment;
using Pegasus.Infrastructure.Persistence;
using Pegasus.Core.Identity;
using Pegasus.Web.Mcp;
using static Pegasus.IntegrationTests.AutomationMcpTestSupport;
using static Pegasus.IntegrationTests.DesktopSignInTestSupport;

namespace Pegasus.IntegrationTests;

[Trait("Category", "SqlServer")]
public sealed class AutomationValuationPreviewIngressTests
{
    [Fact]
    public async Task ValuationSaveReplaysWithoutAClaimAndRejectsChangedCards()
    {
        using var factory = new IntakeWebApplicationFactory(TimeProvider.System);
        using var mcp = WithAutomationMcp(factory);
        var caseId = await SeedAcceptedCaseAsync(mcp);
        using var client = mcp.CreateClient();
        var token = await RequestTokenAsync(client, AllScopes);
        var version = await GetWorkflowVersionAsync(mcp, caseId);
        var request = new
        {
            caseId, expectedVersion = version, operationKey = "mcp:valuation-replay",
            guideCards = new[] { new { source = "Glasses", retailValue = 12_500m, tradeValue = 10_250m, guideMonth = "2026-04" } }
        };
        using var first = await PostMcpAsync(client, token, ToolCallPayload(1, "pegasus_valuation_save", request));
        var saved = await ReadStructuredContentAsync(first);
        Assert.False(saved.GetProperty("isReplay").GetBoolean());
        using var repeat = await PostMcpAsync(client, token, ToolCallPayload(2, "pegasus_valuation_save", request));
        var replay = await ReadStructuredContentAsync(repeat);
        Assert.True(replay.GetProperty("isReplay").GetBoolean());
        Assert.Equal(saved.GetProperty("caseVersion").GetInt64(), replay.GetProperty("caseVersion").GetInt64());
        using var changed = await PostMcpAsync(client, token, ToolCallPayload(3, "pegasus_valuation_save", new
        {
            caseId, expectedVersion = version, operationKey = "mcp:valuation-replay",
            guideCards = new[] { new { source = "Glasses", retailValue = 12_501m, tradeValue = 10_250m, guideMonth = "2026-04" } }
        }));
        Assert.NotEmpty(await ReadErrorTextAsync(changed));
        Assert.Equal(saved.GetProperty("caseVersion").GetInt64(), await GetWorkflowVersionAsync(mcp, caseId));
    }

    /// <summary>
    /// The repeat of an adoption reads the record: it works out no figure, records no second
    /// calculation and leaves the Engineer's Value an Engineer has typed since. The key with one
    /// deduction changed is refused.
    /// </summary>
    [Fact]
    public async Task ARepeatedAdoptionWorksOutNothingAndLeavesTheEngineersValueAsItStands()
    {
        var previews = new PreviewCounter();
        using var factory = new IntakeWebApplicationFactory(TimeProvider.System);
        using var automation = WithAutomationMcp(factory);
        using var mcp = automation.WithWebHostBuilder(builder => builder.ConfigureServices(services =>
        {
            services.RemoveAll<IPreviewValuationCalculation>();
            services.AddScoped<IPreviewValuationCalculation>(provider => new CountedPreview(
                new PreviewValuationCalculation(provider.GetRequiredService<IAppliedValuationStore>()), previews));
        }));
        var caseId = await SeedAcceptedCaseAsync(mcp);
        using var client = mcp.CreateClient();
        var token = await RequestTokenAsync(client, AllScopes);
        var version = await GetWorkflowVersionAsync(mcp, caseId);
        object Adoption(decimal conditionDeduction) => new
        {
            caseId, expectedVersion = version, operationKey = "mcp:adoption-replay",
            guideCards = new[] { new { source = "Glasses", retailValue = 12_500m, tradeValue = 10_250m, guideMonth = "2026-04" } },
            adoption = new
            {
                guideValuationId = (Guid?)null, guideSource = "Glasses", commercialVat = false,
                priorTotalLossPercentage = (decimal?)null, conditionDeduction, additions = Array.Empty<object>()
            }
        };

        using var first = await PostMcpAsync(client, token, ToolCallPayload(1, "pegasus_valuation_save", Adoption(0m)));
        var saved = await ReadStructuredContentAsync(first);
        Assert.False(saved.GetProperty("isReplay").GetBoolean());
        var applied = Assert.Single(saved.GetProperty("appliedValuations").EnumerateArray());
        Assert.Equal(1, previews.Count);
        await using var scope = mcp.Services.CreateAsyncScope();
        await using var context = await scope.ServiceProvider
            .GetRequiredService<IDbContextFactory<PegasusDbContext>>()
            .CreateDbContextAsync();
        var engineerValue = context.CaseAssessmentFields.AsNoTracking()
            .Where(item => item.WorkId == caseId && item.FieldPath == AssessmentVocabulary.ValueEngineer);
        Assert.Equal(12_500m, decimal.Parse((await engineerValue.SingleAsync()).Value!, CultureInfo.InvariantCulture));
        await engineerValue.ExecuteUpdateAsync(setters => setters.SetProperty(item => item.Value, "11000.00"));

        using var repeat = await PostMcpAsync(client, token, ToolCallPayload(2, "pegasus_valuation_save", Adoption(0m)));
        var replay = await ReadStructuredContentAsync(repeat);
        Assert.True(replay.GetProperty("isReplay").GetBoolean());
        Assert.Equal(saved.GetProperty("caseVersion").GetInt64(), replay.GetProperty("caseVersion").GetInt64());
        Assert.Equal(
            applied.GetProperty("guideValuationId").GetGuid(),
            Assert.Single(replay.GetProperty("appliedValuations").EnumerateArray()).GetProperty("guideValuationId").GetGuid());

        using var changed = await PostMcpAsync(client, token, ToolCallPayload(3, "pegasus_valuation_save", Adoption(250m)));
        Assert.Contains("with different inputs", await ReadErrorTextAsync(changed), StringComparison.Ordinal);

        Assert.Equal(1, previews.Count);
        Assert.Equal("11000.00", (await engineerValue.SingleAsync()).Value);
        Assert.Equal(saved.GetProperty("caseVersion").GetInt64(), await GetWorkflowVersionAsync(mcp, caseId));
    }

    [Fact]
    public async Task MissingBasisIsRefusedWithoutWriting()
    {
        using var factory = new IntakeWebApplicationFactory(TimeProvider.System);
        using var mcp = WithAutomationMcp(factory);
        var caseId = await SeedAcceptedCaseAsync(mcp);
        using var client = mcp.CreateClient();
        var token = await RequestTokenAsync(client, AllScopes);
        using var response = await PostMcpAsync(client, token, ToolCallPayload(1, "pegasus_valuation_preview", new
        {
            caseId,
            selection = new { guideValuationId = Guid.NewGuid(), guideSource = (string?)null, commercialVat = false,
                priorTotalLossPercentage = (decimal?)null, conditionDeduction = 0m, additions = Array.Empty<object>() }
        }));
        using var json = await ReadJsonRpcAsync(response);
        Assert.Contains("The selected guide valuation was not found on this case.",
            json.RootElement.ToString(), StringComparison.Ordinal);
        Assert.Equal(0, await GetWorkflowVersionAsync(mcp, caseId));
    }

    [Fact]
    public async Task AnEmptyGuideCardIsNotRecorded()
    {
        using var factory = new IntakeWebApplicationFactory(TimeProvider.System);
        using var mcp = WithAutomationMcp(factory);
        var caseId = await SeedAcceptedCaseAsync(mcp);
        using var client = mcp.CreateClient();
        var token = await RequestTokenAsync(client, AllScopes);
        var (version, lease) = await BeginEditAsync(client, token, caseId, 0, 1);

        using (var response = await PostMcpAsync(client, token, ToolCallPayload(2, "pegasus_valuation_save", new
        {
            caseId, expectedVersion = version, editLeaseToken = lease, operationKey = "mcp:empty-card",
            guideCards = new[] { new { source = "Glasses" } }
        })))
        using (var json = await ReadJsonRpcAsync(response))
            Assert.Contains("Name at least one guide card or a calculation to record.",
                json.RootElement.ToString(), StringComparison.Ordinal);
        Assert.Equal(version, await GetWorkflowVersionAsync(mcp, caseId));
        using (var response = await PostMcpAsync(client, token, ToolCallPayload(3, "pegasus_valuation_list", new { caseId })))
            Assert.Empty((await ReadStructuredContentAsync(response)).GetProperty("valuations").EnumerateArray());
    }

    [Fact]
    public async Task AnEmptyCardNamedAsTheBasisIsNotCalculatedFromAnEarlierCard()
    {
        using var factory = new IntakeWebApplicationFactory(TimeProvider.System);
        using var mcp = WithAutomationMcp(factory);
        var caseId = await SeedAcceptedCaseAsync(mcp);
        using var client = mcp.CreateClient();
        var token = await RequestTokenAsync(client, AllScopes);
        var (version, lease) = await BeginEditAsync(client, token, caseId, 0, 1);
        using (var response = await PostMcpAsync(client, token, ToolCallPayload(2, "pegasus_valuation_save", new
        {
            caseId, expectedVersion = version, editLeaseToken = lease, operationKey = "mcp:basis-card",
            guideCards = new[] { new { source = "Glasses", retailValue = 12_500m, tradeValue = 10_250m, guideMonth = "2026-04" } }
        })))
            version = (await ReadStructuredContentAsync(response)).GetProperty("caseVersion").GetInt64();

        using (var response = await PostMcpAsync(client, token, ToolCallPayload(3, "pegasus_valuation_save", new
        {
            caseId, expectedVersion = version, editLeaseToken = lease, operationKey = "mcp:basis-empty",
            guideCards = new[] { new { source = "Glasses" } },
            adoption = new
            {
                guideValuationId = (Guid?)null, guideSource = "Glasses", commercialVat = false,
                priorTotalLossPercentage = (decimal?)null, conditionDeduction = 0m, additions = Array.Empty<object>()
            }
        })))
        using (var json = await ReadJsonRpcAsync(response))
            Assert.Contains("Enter the retail value on the card you chose to use.",
                json.RootElement.ToString(), StringComparison.Ordinal);
        Assert.Equal(version, await GetWorkflowVersionAsync(mcp, caseId));
    }

    /// <summary>
    /// The chosen card is the one the save posts, even when it changes nothing
    /// and a later month is recorded: without a retail value it is refused,
    /// never calculated from the later card.
    /// </summary>
    [Fact]
    public async Task AnUnchangedCardWithoutRetailIsNotCalculatedFromALaterCard()
    {
        using var factory = new IntakeWebApplicationFactory(TimeProvider.System);
        using var mcp = WithAutomationMcp(factory);
        var caseId = await SeedAcceptedCaseAsync(mcp);
        using var client = mcp.CreateClient();
        var token = await RequestTokenAsync(client, AllScopes);
        var (version, lease) = await BeginEditAsync(client, token, caseId, 0, 1);
        using (var response = await PostMcpAsync(client, token, ToolCallPayload(2, "pegasus_valuation_save", new
        {
            caseId, expectedVersion = version, editLeaseToken = lease, operationKey = "mcp:april-month",
            guideCards = new[] { new { source = "Glasses", guideMonth = "2026-04" } }
        })))
            version = (await ReadStructuredContentAsync(response)).GetProperty("caseVersion").GetInt64();
        using (var response = await PostMcpAsync(client, token, ToolCallPayload(3, "pegasus_valuation_save", new
        {
            caseId, expectedVersion = version, editLeaseToken = lease, operationKey = "mcp:may-retail",
            guideCards = new[] { new { source = "Glasses", retailValue = 12_000m, guideMonth = "2026-05" } }
        })))
            version = (await ReadStructuredContentAsync(response)).GetProperty("caseVersion").GetInt64();

        using (var response = await PostMcpAsync(client, token, ToolCallPayload(4, "pegasus_valuation_save", new
        {
            caseId, expectedVersion = version, editLeaseToken = lease, operationKey = "mcp:april-adopt",
            guideCards = new[] { new { source = "Glasses", guideMonth = "2026-04" } },
            adoption = new
            {
                guideValuationId = (Guid?)null, guideSource = "Glasses", commercialVat = false,
                priorTotalLossPercentage = (decimal?)null, conditionDeduction = 0m, additions = Array.Empty<object>()
            }
        })))
        using (var json = await ReadJsonRpcAsync(response))
            Assert.Contains("Enter the retail value on the card you chose to use.",
                json.RootElement.ToString(), StringComparison.Ordinal);
        Assert.Equal(version, await GetWorkflowVersionAsync(mcp, caseId));
        using (var response = await PostMcpAsync(client, token, ToolCallPayload(5, "pegasus_valuation_list", new { caseId })))
            Assert.Empty((await ReadStructuredContentAsync(response)).GetProperty("appliedValuations").EnumerateArray());
    }

    [Fact]
    public async Task AnUnchangedCardPostedAsTheBasisGivesTheReportAndTheCalculationItsFigures()
    {
        using var factory = new IntakeWebApplicationFactory(TimeProvider.System);
        using var mcp = WithAutomationMcp(factory);
        var caseId = await SeedAcceptedCaseAsync(mcp);
        using var client = mcp.CreateClient();
        var token = await RequestTokenAsync(client, AllScopes);
        var (version, lease) = await BeginEditAsync(client, token, caseId, 0, 1);
        var april = new { source = "Glasses", retailValue = 10_000m, tradeValue = 8_000m, guideMonth = "2026-04" };
        Guid aprilId;
        using (var response = await PostMcpAsync(client, token, ToolCallPayload(2, "pegasus_valuation_save", new
        {
            caseId, expectedVersion = version, editLeaseToken = lease, operationKey = "mcp:april",
            guideCards = new[] { april }
        })))
        {
            var saved = await ReadStructuredContentAsync(response);
            version = saved.GetProperty("caseVersion").GetInt64();
            aprilId = Assert.Single(saved.GetProperty("valuations").EnumerateArray())
                .GetProperty("valuationId").GetGuid();
        }
        using (var response = await PostMcpAsync(client, token, ToolCallPayload(3, "pegasus_valuation_save", new
        {
            caseId, expectedVersion = version, editLeaseToken = lease, operationKey = "mcp:may",
            guideCards = new[] { new { source = "Glasses", retailValue = 12_000m, tradeValue = 9_000m, guideMonth = "2026-05" } }
        })))
            version = (await ReadStructuredContentAsync(response)).GetProperty("caseVersion").GetInt64();

        using (var response = await PostMcpAsync(client, token, ToolCallPayload(4, "pegasus_valuation_save", new
        {
            caseId, expectedVersion = version, editLeaseToken = lease, operationKey = "mcp:april-again",
            guideCards = new[] { april },
            adoption = new
            {
                guideValuationId = (Guid?)null, guideSource = "Glasses", commercialVat = false,
                priorTotalLossPercentage = (decimal?)null, conditionDeduction = 0m, additions = Array.Empty<object>()
            }
        })))
        {
            var applied = Assert.Single((await ReadStructuredContentAsync(response)).GetProperty("appliedValuations").EnumerateArray());
            Assert.Equal(aprilId, applied.GetProperty("guideValuationId").GetGuid());
            Assert.Equal(10_000m, applied.GetProperty("calculation").GetProperty("proposal").GetDecimal());
        }
        await using var scope = mcp.Services.CreateAsyncScope();
        await using var context = await scope.ServiceProvider
            .GetRequiredService<IDbContextFactory<PegasusDbContext>>()
            .CreateDbContextAsync();
        var values = await context.CaseAssessmentFields.AsNoTracking()
            .Where(item => item.WorkId == caseId
                && (item.FieldPath == AssessmentVocabulary.ValueRetail || item.FieldPath == AssessmentVocabulary.ValueTrade))
            .ToDictionaryAsync(item => item.FieldPath, item => item.Value);
        Assert.Equal(10_000m, decimal.Parse(values[AssessmentVocabulary.ValueRetail]!, CultureInfo.InvariantCulture));
        Assert.Equal(8_000m, decimal.Parse(values[AssessmentVocabulary.ValueTrade]!, CultureInfo.InvariantCulture));
    }

    /// <summary>
    /// Adopting another card on a work whose Engineer's Value holds an earlier
    /// calculation's figure (#3148): the save records the calculation against
    /// the card it names, and the Engineer's Value follows it with Retail and
    /// Trade (operator, 31 December 2026: "set the engineer's value on
    /// adoption"). Before, Retail and Trade changed and nothing else did.
    /// </summary>
    [Fact]
    public async Task AdoptingAnotherCardRecordsItsCalculationAndSetsTheEngineersValue()
    {
        using var factory = new IntakeWebApplicationFactory(TimeProvider.System);
        using var mcp = WithAutomationMcp(factory);
        var caseId = await SeedAcceptedCaseAsync(mcp);
        using var client = mcp.CreateClient();
        var token = await RequestTokenAsync(client, AllScopes);
        var (version, lease) = await BeginEditAsync(client, token, caseId, 0, 1);

        async Task<Dictionary<string, decimal>> ReportValuesAsync()
        {
            await using var scope = mcp.Services.CreateAsyncScope();
            await using var context = await scope.ServiceProvider
                .GetRequiredService<IDbContextFactory<PegasusDbContext>>()
                .CreateDbContextAsync();
            return await context.CaseAssessmentFields.AsNoTracking()
                .Where(item => item.WorkId == caseId
                    && (item.FieldPath == AssessmentVocabulary.ValueRetail
                        || item.FieldPath == AssessmentVocabulary.ValueTrade
                        || item.FieldPath == AssessmentVocabulary.ValueEngineer))
                .ToDictionaryAsync(
                    item => item.FieldPath,
                    item => decimal.Parse(item.Value, CultureInfo.InvariantCulture));
        }

        using (var response = await PostMcpAsync(client, token, ToolCallPayload(2, "pegasus_valuation_save", new
        {
            caseId, expectedVersion = version, editLeaseToken = lease, operationKey = "mcp:adopt-brego",
            guideCards = new[] { new { source = "Brego", retailValue = 20_502m, tradeValue = 17_426m, guideMonth = "2026-04" } },
            adoption = new
            {
                guideValuationId = (Guid?)null, guideSource = "Brego", commercialVat = false,
                priorTotalLossPercentage = (decimal?)null, conditionDeduction = 0m, additions = Array.Empty<object>()
            }
        })))
        {
            var saved = await ReadStructuredContentAsync(response);
            version = saved.GetProperty("caseVersion").GetInt64();
            Assert.Single(saved.GetProperty("appliedValuations").EnumerateArray());
        }
        // The first adoption fills the Engineer's Value too.
        var afterBrego = await ReportValuesAsync();
        Assert.Equal(20_502m, afterBrego[AssessmentVocabulary.ValueEngineer]);
        Assert.Equal(20_502m, afterBrego[AssessmentVocabulary.ValueRetail]);

        Guid glassesId;
        using (var response = await PostMcpAsync(client, token, ToolCallPayload(3, "pegasus_valuation_save", new
        {
            caseId, expectedVersion = version, editLeaseToken = lease, operationKey = "mcp:glasses-card",
            guideCards = new[] { new { source = "Glasses", retailValue = 19_268m, tradeValue = 15_605m, guideMonth = "2026-04" } }
        })))
        {
            var saved = await ReadStructuredContentAsync(response);
            version = saved.GetProperty("caseVersion").GetInt64();
            glassesId = Assert.Single(saved.GetProperty("valuations").EnumerateArray(),
                card => card.GetProperty("source").GetString() == "Glasses").GetProperty("valuationId").GetGuid();
        }

        using (var response = await PostMcpAsync(client, token, ToolCallPayload(4, "pegasus_valuation_save", new
        {
            caseId, expectedVersion = version, editLeaseToken = lease, operationKey = "mcp:adopt-glasses",
            adoption = new
            {
                guideValuationId = glassesId, guideSource = (string?)null, commercialVat = false,
                priorTotalLossPercentage = (decimal?)null, conditionDeduction = 0m, additions = Array.Empty<object>()
            }
        })))
        {
            var applied = (await ReadStructuredContentAsync(response))
                .GetProperty("appliedValuations").EnumerateArray().ToArray();
            Assert.Equal(2, applied.Length);
            // Newest first: the calculation the Case page shows is the Glass's one.
            Assert.Equal(glassesId, applied[0].GetProperty("guideValuationId").GetGuid());
            Assert.Equal(19_268m, applied[0].GetProperty("calculation").GetProperty("proposal").GetDecimal());
        }
        var afterGlasses = await ReportValuesAsync();
        Assert.Equal(19_268m, afterGlasses[AssessmentVocabulary.ValueEngineer]);
        Assert.Equal(19_268m, afterGlasses[AssessmentVocabulary.ValueRetail]);
        Assert.Equal(15_605m, afterGlasses[AssessmentVocabulary.ValueTrade]);
    }

    [Theory]
    [InlineData("Glasses, Brego")]
    [InlineData("99")]
    [InlineData("EngineersValue")]
    public async Task PreviewRejectsSourcesThatAreNotOneTypedCard(string source)
    {
        using var factory = new IntakeWebApplicationFactory(TimeProvider.System);
        using var mcp = WithAutomationMcp(factory);
        var caseId = await SeedAcceptedCaseAsync(mcp);
        using var client = mcp.CreateClient();
        var token = await RequestTokenAsync(client, AllScopes);
        using var response = await PostMcpAsync(client, token, ToolCallPayload(1, "pegasus_valuation_preview", new
        {
            caseId, guideRetailValue = 10_000m,
            selection = new { guideValuationId = (Guid?)null, guideSource = source, commercialVat = false,
                priorTotalLossPercentage = (decimal?)null, conditionDeduction = 0m, additions = Array.Empty<object>() }
        }));
        using var json = await ReadJsonRpcAsync(response);
        Assert.Contains("The valuation source must be one of:", json.RootElement.ToString(), StringComparison.Ordinal);
        Assert.Equal(0, await GetWorkflowVersionAsync(mcp, caseId));
    }

    [Fact]
    public async Task PreviewSchemaDescribesRecordedAndUnsavedBases()
    {
        using var factory = new IntakeWebApplicationFactory(TimeProvider.System);
        using var mcp = WithAutomationMcp(factory);
        using var client = mcp.CreateClient();
        var token = await RequestTokenAsync(client, AllScopes);
        using var response = await PostMcpAsync(client, token, ToolsListPayload(1));
        using var json = await ReadJsonRpcAsync(response);
        var tool = Assert.Single(json.RootElement.GetProperty("result").GetProperty("tools").EnumerateArray(),
            item => item.GetProperty("name").GetString() == "pegasus_valuation_preview");
        Assert.Contains("pegasus_valuation_list", tool.GetProperty("description").GetString(), StringComparison.Ordinal);
        var schema = tool.GetProperty("inputSchema").ToString();
        Assert.Contains("guideRetailValue", schema, StringComparison.Ordinal);
        Assert.Contains("guideValuationId", schema, StringComparison.Ordinal);
        Assert.Contains("guideSource", schema, StringComparison.Ordinal);
        Assert.Contains("Glasses, Cazana, Brego, SuperCap, Cap or ManualMarketResearch", schema, StringComparison.Ordinal);
        Assert.Contains("0.10 or 0.20", schema, StringComparison.Ordinal);
        var save = Assert.Single(json.RootElement.GetProperty("result").GetProperty("tools").EnumerateArray(),
            item => item.GetProperty("name").GetString() == "pegasus_valuation_save");
        var saveSchema = save.GetProperty("inputSchema").ToString();
        Assert.Contains("Glasses, Cazana, Brego, SuperCap, Cap or ManualMarketResearch", saveSchema, StringComparison.Ordinal);
        Assert.Contains("0.10 or 0.20", saveSchema, StringComparison.Ordinal);
        var list = Assert.Single(json.RootElement.GetProperty("result").GetProperty("tools").EnumerateArray(),
            item => item.GetProperty("name").GetString() == "pegasus_valuation_list");
        Assert.Contains("applied calculations, claimant VAT and value increase presets with their identifiers and versions",
            list.GetProperty("description").GetString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task ACardFetchedFromAGuideCanBePreviewedAndAdoptedByItsRecordedId()
    {
        using var factory = new IntakeWebApplicationFactory(TimeProvider.System);
        using var mcp = WithAutomationMcp(factory).WithWebHostBuilder(builder => builder.ConfigureServices(services =>
            services.AddSingleton<IGuideValuationProvider>(new FixedGlassesProvider())));
        var caseId = await SeedAcceptedCaseAsync(mcp);
        using var client = mcp.CreateClient();
        var token = await RequestTokenAsync(client, AllScopes);
        var (version, lease) = await BeginEditAsync(client, token, caseId, 0, 1);
        using (var response = await PostMcpAsync(client, token, ToolCallPayload(2, "pegasus_case_update_details", new
        {
            caseId, expectedVersion = version, editLeaseToken = lease, operationKey = "mcp:preview-fetch-details",
            reason = "Vehicle details", vehicleRegistration = "AB12CDE", vehicleMileage = 52_000,
            vehicleMileageUnit = "miles", incidentDate = "2026-02-17"
        })))
            version = (await ReadStructuredContentAsync(response)).GetProperty("caseVersion").GetInt64();
        Guid cardId;
        using (var response = await PostMcpAsync(client, token, ToolCallPayload(3, "pegasus_valuation_get", new
        {
            caseId, expectedVersion = version, editLeaseToken = lease, operationKey = "mcp:preview-fetch",
            source = "Glasses", reason = "Fetch valuation"
        })))
        {
            var fetched = await ReadStructuredContentAsync(response);
            Assert.Equal("Recorded", fetched.GetProperty("outcome").GetString());
            version = fetched.GetProperty("caseVersion").GetInt64();
            cardId = Assert.Single(fetched.GetProperty("valuations").EnumerateArray(),
                card => card.GetProperty("source").GetString() == "Glasses").GetProperty("valuationId").GetGuid();
        }
        var selection = new
        {
            guideValuationId = cardId, guideSource = (string?)null, commercialVat = false,
            priorTotalLossPercentage = (decimal?)null, conditionDeduction = 0m, additions = Array.Empty<object>()
        };
        using (var response = await PostMcpAsync(client, token, ToolCallPayload(4, "pegasus_valuation_preview", new { caseId, selection })))
            Assert.Equal(12_500m, (await ReadStructuredContentAsync(response)).GetProperty("preview").GetProperty("calculation").GetProperty("proposal").GetDecimal());
        using (var response = await PostMcpAsync(client, token, ToolCallPayload(5, "pegasus_valuation_save", new
        {
            caseId, expectedVersion = version, editLeaseToken = lease, operationKey = "mcp:preview-fetch-adopt", adoption = selection
        })))
        {
            var applied = Assert.Single((await ReadStructuredContentAsync(response)).GetProperty("appliedValuations").EnumerateArray());
            Assert.Equal(cardId, applied.GetProperty("guideValuationId").GetGuid());
            Assert.Equal(12_500m, applied.GetProperty("calculation").GetProperty("proposal").GetDecimal());
        }
    }

    private sealed class PreviewCounter
    {
        private int count;

        public int Count => Volatile.Read(ref count);

        public void Add() => Interlocked.Increment(ref count);
    }

    /// <summary>The calculation's own preview, counted.</summary>
    private sealed class CountedPreview(PreviewValuationCalculation inner, PreviewCounter counter)
        : IPreviewValuationCalculation
    {
        public Task<ValuationPreview> ExecuteAsync(
            PreviewValuationRequest request, CancellationToken cancellationToken)
        {
            counter.Add();
            return inner.ExecuteAsync(request, cancellationToken);
        }
    }

    private sealed class FixedGlassesProvider : IGuideValuationProvider
    {
        public ValuationSource Source => ValuationSource.Glasses;

        public Task<GuideValuationQuote> GetAsync(GuideValuationRequest request, CancellationToken cancellationToken) =>
            Task.FromResult(new GuideValuationQuote(12_500m, 10_250m, request.GuideMonth, request.Mileage));
    }

    [Theory]
    [InlineData(StaffRole.Engineer)]
    [InlineData(StaffRole.User)]
    public async Task StaffConnectorAndDesktopCanPreviewTheSameUnsavedValue(StaffRole role)
    {
        using var factory = new IntakeWebApplicationFactory(TimeProvider.System);
        using var host = WithDesktopSignIn(factory);
        var caseId = await SeedAcceptedCaseAsync(host);
        using var connector = CreateConnector(host);
        var name = $"valuation-preview-{role}";
        await CreateStaffAsync(host, name, role);
        using var browser = CreateBrowser(host);
        await SignInAsync(browser, name);
        var (connectorToken, _) = await ConnectorTokensAsync(browser, connector, AutomationMcp.AssessmentScope);
        using var desktop = await SignInFromDesktopAsync(browser, connector);
        var desktopToken = desktop.RootElement.GetProperty("access_token").GetString()!;
        var args = new
        {
            caseId, guideRetailValue = 10_000m,
            selection = new
            {
                guideValuationId = (Guid?)null, guideSource = "Brego", commercialVat = false,
                priorTotalLossPercentage = (decimal?)null, conditionDeduction = 0m, additions = Array.Empty<object>()
            }
        };
        foreach (var token in new[] { connectorToken, desktopToken })
        {
            using var response = await PostMcpAsync(connector, token, ToolCallPayload(1, "pegasus_valuation_preview", args));
            Assert.Equal(10_000m, (await ReadStructuredContentAsync(response)).GetProperty("preview")
                .GetProperty("calculation").GetProperty("proposal").GetDecimal());
        }
        Assert.Equal(0, await GetWorkflowVersionAsync(host, caseId));
    }

    [Fact]
    public async Task PreviewUsesUnsavedInputsAndMatchesTheCalculationSaved()
    {
        using var factory = new IntakeWebApplicationFactory(TimeProvider.System);
        using var mcp = WithAutomationMcp(factory);
        var caseId = await SeedAcceptedCaseAsync(mcp);
        using var client = mcp.CreateClient();
        var token = await RequestTokenAsync(client, AllScopes);
        JsonElement preset;
        using (var response = await PostMcpAsync(client, token, ToolCallPayload(1, "pegasus_valuation_list", new { caseId })))
        {
            var content = await ReadStructuredContentAsync(response);
            preset = content.GetProperty("presets").EnumerateArray().First(row => row.GetProperty("active").GetBoolean()).Clone();
            Assert.Empty(content.GetProperty("appliedValuations").EnumerateArray());
            Assert.False(content.GetProperty("claimantVatRegistered").GetBoolean());
        }
        var addition = new
        {
            presetId = preset.GetProperty("id").GetGuid(),
            presetVersion = preset.GetProperty("version").GetInt64(),
            label = preset.GetProperty("label").GetString(),
            amount = preset.GetProperty("suggestedAmount").GetDecimal() + 25m
        };
        var selection = new
        {
            guideValuationId = (Guid?)null,
            guideSource = "Brego",
            commercialVat = true,
            priorTotalLossPercentage = 0.20m,
            additions = new[] { addition },
            conditionDeduction = 75m
        };
        decimal proposal;
        using (var response = await PostMcpAsync(client, token, ToolCallPayload(2, "pegasus_valuation_preview", new
        {
            caseId, selection, guideRetailValue = 10_000m, claimantVatRegistered = false
        })))
        {
            var calculation = (await ReadStructuredContentAsync(response)).GetProperty("preview").GetProperty("calculation");
            proposal = calculation.GetProperty("proposal").GetDecimal();
            Assert.Equal(addition.amount, Assert.Single(calculation.GetProperty("additions").EnumerateArray()).GetProperty("amount").GetDecimal());
        }
        Assert.Equal(0, await GetWorkflowVersionAsync(mcp, caseId));
        var (version, lease) = await BeginEditAsync(client, token, caseId, 0, 3);
        using (var response = await PostMcpAsync(client, token, ToolCallPayload(31, "pegasus_valuation_preview", new
        {
            caseId, selection, guideRetailValue = 10_000m, claimantVatRegistered = false
        })))
            Assert.Equal(proposal, (await ReadStructuredContentAsync(response)).GetProperty("preview").GetProperty("calculation").GetProperty("proposal").GetDecimal());
        var month = DateOnly.FromDateTime(DateTime.UtcNow).ToString("yyyy-MM", CultureInfo.InvariantCulture);
        Guid basisId;
        using (var response = await PostMcpAsync(client, token, ToolCallPayload(4, "pegasus_valuation_save", new
        {
            caseId, expectedVersion = version, editLeaseToken = lease, operationKey = "mcp:preview-save",
            guideCards = new[] { new { source = "Brego", retailValue = 10_000m, tradeValue = 8_000m, guideMonth = month } },
            adoption = selection
        })))
        {
            var content = await ReadStructuredContentAsync(response);
            var applied = Assert.Single(content.GetProperty("appliedValuations").EnumerateArray());
            Assert.Equal(proposal, applied.GetProperty("calculation").GetProperty("proposal").GetDecimal());
            basisId = applied.GetProperty("guideValuationId").GetGuid();
            Assert.Contains(content.GetProperty("valuations").EnumerateArray(), card => card.GetProperty("valuationId").GetGuid() == basisId);
        }
        using (var response = await PostMcpAsync(client, token, ToolCallPayload(5, "pegasus_valuation_preview", new
        {
            caseId,
            selection = new
            {
                guideValuationId = basisId, guideSource = (string?)null, commercialVat = true,
                priorTotalLossPercentage = 0.20m, additions = new[] { addition }, conditionDeduction = 75m
            }
        })))
            Assert.Equal(proposal, (await ReadStructuredContentAsync(response)).GetProperty("preview").GetProperty("calculation").GetProperty("proposal").GetDecimal());
    }

    [Fact]
    public async Task StalePresetIsRefusedAndAssessmentScopeControlsListingAndCalls()
    {
        using var factory = new IntakeWebApplicationFactory(TimeProvider.System);
        using var mcp = WithAutomationMcp(factory);
        var caseId = await SeedAcceptedCaseAsync(mcp);
        using var client = mcp.CreateClient();
        var token = await RequestTokenAsync(client, AllScopes);
        JsonElement preset;
        using (var response = await PostMcpAsync(client, token, ToolCallPayload(1, "pegasus_valuation_list", new { caseId })))
            preset = (await ReadStructuredContentAsync(response)).GetProperty("presets").EnumerateArray().First(row => row.GetProperty("active").GetBoolean()).Clone();
        var id = preset.GetProperty("id").GetGuid();
        var version = preset.GetProperty("version").GetInt64();
        await using (var scope = mcp.Services.CreateAsyncScope())
        await using (var context = await scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>().CreateDbContextAsync())
        {
            await context.Set<ValuationPresetEntity>().Where(row => row.Id == id)
                .ExecuteUpdateAsync(setters => setters.SetProperty(row => row.Version, version + 1));
        }
        var args = new
        {
            caseId, guideRetailValue = 10_000m,
            selection = new
            {
                guideValuationId = (Guid?)null, guideSource = "Brego", commercialVat = false,
                priorTotalLossPercentage = (decimal?)null, conditionDeduction = 0m,
                additions = new[] { new { presetId = id, presetVersion = version, label = "", amount = 100m } }
            }
        };
        using (var response = await PostMcpAsync(client, token, ToolCallPayload(2, "pegasus_valuation_preview", args)))
        using (var json = await ReadJsonRpcAsync(response))
            Assert.Contains(Pegasus.Web.Presentation.CaseWorkspaceLabels.Valuation.PresetChanged,
                json.RootElement.ToString(), StringComparison.Ordinal);
        Assert.Equal(0, await GetWorkflowVersionAsync(mcp, caseId));
        using (var response = await PostMcpAsync(client, token, ToolCallPayload(21, "pegasus_valuation_preview", new
        {
            caseId, work = "wrong", guideRetailValue = 10_000m,
            selection = new { guideValuationId = (Guid?)null, guideSource = "Brego", commercialVat = false,
                priorTotalLossPercentage = (decimal?)null, conditionDeduction = 0m, additions = Array.Empty<object>() }
        })))
        using (var json = await ReadJsonRpcAsync(response))
            Assert.Contains("The work must be current", json.RootElement.ToString(), StringComparison.Ordinal);
        var restricted = await RequestTokenAsync(client, "automation.cases");
        using (var response = await PostMcpAsync(client, restricted, ToolsListPayload(3)))
        using (var json = await ReadJsonRpcAsync(response))
            Assert.DoesNotContain(json.RootElement.GetProperty("result").GetProperty("tools").EnumerateArray(),
                tool => tool.GetProperty("name").GetString() == "pegasus_valuation_preview");
        using (var response = await PostMcpAsync(client, restricted, ToolCallPayload(4, "pegasus_valuation_preview", args)))
        using (var json = await ReadJsonRpcAsync(response))
            Assert.Contains("error", json.RootElement.ToString(), StringComparison.OrdinalIgnoreCase);
    }
}
