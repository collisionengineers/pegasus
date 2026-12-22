using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Pegasus.Core.Assessment;
using Pegasus.Core.Cases;
using Pegasus.Core.Documents;
using Pegasus.Core.Identity;
using Pegasus.Core.Vehicle;
using Pegasus.Core.Workflow;
using Pegasus.Infrastructure.Persistence;
using Pegasus.Web.Authentication;
using static Pegasus.IntegrationTests.AutomationMcpTestSupport;

namespace Pegasus.IntegrationTests;

/// <summary>
/// Caller evidence that the Automation tools follow what the Case page gained
/// between 10 and 12 November 2026: a Principal's linked contacts first,
/// the Repairer link the Case holds kept as held, the
/// Sign-off Engineer pick removed, the one unroadworthy wordings bank, and
/// the values a marked original report keeps. Real HTTP against /mcp and real persistence.
/// </summary>
[Trait("Category", "SqlServer")]
public sealed class AutomationCaseDetailsParityIngressTests
{
    [Fact]
    public async Task CaseGetIncludesUrgencyActsInItsOrdinaryHistory()
    {
        using var factory = new IntakeWebApplicationFactory(TimeProvider.System);
        using var mcpFactory = WithAutomationMcp(factory);
        var caseId = await SeedAcceptedCaseAsync(mcpFactory);
        await using (var scope = mcpFactory.Services.CreateAsyncScope())
        {
            var actor = ActionActor.Staff(DevelopmentOfflineIdentity.AdministratorId, [StaffRole.Administrator]);
            var set = scope.ServiceProvider.GetRequiredService<SetCaseUrgency>();
            await set.ExecuteAsync(new(caseId, actor, "mcp-history-mark", true, await GetWorkflowVersionAsync(mcpFactory, caseId)), CancellationToken.None);
            await set.ExecuteAsync(new(caseId, actor, "mcp-history-clear", false, await GetWorkflowVersionAsync(mcpFactory, caseId)), CancellationToken.None);
        }

        using var client = mcpFactory.CreateClient();
        var token = await RequestTokenAsync(client, AllScopes);
        using var response = await PostMcpAsync(client, token, ToolCallPayload(1,
            "pegasus_case_get", new { caseId, limit = 20 }));
        var structured = await ReadStructuredContentAsync(response);
        var history = structured.GetProperty("recentHistory").EnumerateArray().ToArray();
        Assert.Contains(history, item => item.GetProperty("eventType").GetString() == SetCaseUrgency.MarkedEventType);
        Assert.Contains(history, item => item.GetProperty("eventType").GetString() == SetCaseUrgency.ClearedEventType);
        Assert.False(structured.GetProperty("summary").TryGetProperty("isUrgent", out _));
    }

    [Fact]
    public async Task ClaimantVatCanBeSetKeptClearedAndReadThroughTheCaseTools()
    {
        using var factory = new IntakeWebApplicationFactory(TimeProvider.System);
        using var mcpFactory = WithAutomationMcp(factory);
        var caseId = await SeedAcceptedCaseAsync(mcpFactory);
        using var client = mcpFactory.CreateClient();
        var token = await RequestTokenAsync(client, AllScopes);
        var lease = await BeginEditAsync(client, token, caseId, await GetWorkflowVersionAsync(mcpFactory, caseId), rpcId: 20);
        var version = lease.CaseVersion;

        async Task UpdateAsync(int id, object fields)
        {
            using var response = await PostMcpAsync(client, token, ToolCallPayload(id, "pegasus_case_update_details", fields));
            version = (await ReadStructuredContentAsync(response)).GetProperty("caseVersion").GetInt64();
        }
        async Task<JsonElement> ReadVatAsync(int id)
        {
            using var response = await PostMcpAsync(client, token, ToolCallPayload(id, "pegasus_case_get", new { caseId }));
            return (await ReadStructuredContentAsync(response)).GetProperty("details").GetProperty("vatStatus");
        }

        await UpdateAsync(21, new { caseId, expectedVersion = version, editLeaseToken = lease.LeaseToken,
            operationKey = "mcp:vat-yes", vatStatus = "Yes" });
        Assert.True((await ReadVatAsync(22)).GetBoolean());
        await UpdateAsync(23, new { caseId, expectedVersion = version, editLeaseToken = lease.LeaseToken,
            operationKey = "mcp:vat-omit", claimantName = "VAT fixture" });
        Assert.True((await ReadVatAsync(24)).GetBoolean());
        await UpdateAsync(25, new { caseId, expectedVersion = version, editLeaseToken = lease.LeaseToken,
            operationKey = "mcp:vat-no", vatStatus = "false" });
        Assert.False((await ReadVatAsync(26)).GetBoolean());
        await UpdateAsync(27, new { caseId, expectedVersion = version, editLeaseToken = lease.LeaseToken,
            operationKey = "mcp:vat-clear", vatStatus = "" });
        Assert.Equal(JsonValueKind.Null, (await ReadVatAsync(28)).ValueKind);
        using var refused = await PostMcpAsync(client, token, ToolCallPayload(29, "pegasus_case_update_details",
            new { caseId, expectedVersion = version, editLeaseToken = lease.LeaseToken,
                operationKey = "mcp:vat-invalid", vatStatus = "unknown" }));
        Assert.Contains("The value is invalid.", await ReadErrorTextAsync(refused), StringComparison.Ordinal);
    }

    [Fact]
    public async Task ChangingTheRegistrationThroughTheConnectorNeedsClearVehicleData()
    {
        using var factory = new IntakeWebApplicationFactory(TimeProvider.System);
        using var mcpFactory = WithAutomationMcp(factory);
        var caseId = await SeedAcceptedCaseAsync(mcpFactory);
        using var client = mcpFactory.CreateClient();
        var token = await RequestTokenAsync(client, AllScopes);
        var lease = await BeginEditAsync(client, token, caseId, await GetWorkflowVersionAsync(mcpFactory, caseId), rpcId: 60);

        using var refused = await PostMcpAsync(client, token, ToolCallPayload(61, "pegasus_case_update_details",
            new { caseId, expectedVersion = lease.CaseVersion, editLeaseToken = lease.LeaseToken,
                operationKey = "mcp:plate-unconfirmed", vehicleRegistration = "BB22 BBB" }));
        Assert.Contains("send clearVehicleData true", await ReadErrorTextAsync(refused), StringComparison.Ordinal);

        using var accepted = await PostMcpAsync(client, token, ToolCallPayload(62, "pegasus_case_update_details",
            new { caseId, expectedVersion = lease.CaseVersion, editLeaseToken = lease.LeaseToken,
                operationKey = "mcp:plate-confirmed", vehicleRegistration = "BB22 BBB", clearVehicleData = true }));
        _ = await ReadStructuredContentAsync(accepted);
        // The same call again is the same request, though the change emptied
        // the values the first one filled in from the Case.
        using var repeated = await PostMcpAsync(client, token, ToolCallPayload(64, "pegasus_case_update_details",
            new { caseId, expectedVersion = lease.CaseVersion, editLeaseToken = lease.LeaseToken,
                operationKey = "mcp:plate-confirmed", vehicleRegistration = "BB22 BBB", clearVehicleData = true }));
        _ = await ReadStructuredContentAsync(repeated);
        using var altered = await PostMcpAsync(client, token, ToolCallPayload(65, "pegasus_case_update_details",
            new { caseId, expectedVersion = lease.CaseVersion, editLeaseToken = lease.LeaseToken,
                operationKey = "mcp:plate-confirmed", vehicleRegistration = "BB22 BBB", clearVehicleData = true,
                vehicleMake = "Vauxhall" }));
        Assert.NotEmpty(await ReadErrorTextAsync(altered));
        using var read = await PostMcpAsync(client, token, ToolCallPayload(63, "pegasus_case_get", new { caseId }));
        var details = (await ReadStructuredContentAsync(read)).GetProperty("details");
        Assert.Equal("BB22BBB", details.GetProperty("vehicleRegistration").GetString());
        Assert.Equal(JsonValueKind.Null, details.GetProperty("vehicleMake").ValueKind);
        Assert.Equal(JsonValueKind.Null, details.GetProperty("vehicleModel").ValueKind);
    }

    /// <summary>
    /// What a connector call sends with an accepted registration change is the
    /// new vehicle's and is recorded; what the Case held and the call did not
    /// send goes with the old vehicle.
    /// </summary>
    [Fact]
    public async Task ValuesSentWithAnAcceptedRegistrationChangeAreTheNewVehiclesAndTheRestAreCleared()
    {
        using var factory = new IntakeWebApplicationFactory(TimeProvider.System);
        using var mcpFactory = WithAutomationMcp(factory);
        var caseId = await SeedAcceptedCaseAsync(mcpFactory);
        using var client = mcpFactory.CreateClient();
        var token = await RequestTokenAsync(client, AllScopes);
        // The tool says in tools/list what the flag clears and what a call may send with it.
        using (var listed = await PostMcpAsync(client, token, ToolsListPayload(69)))
        {
            using var tools = await ReadJsonRpcAsync(listed);
            var flag = tools.RootElement.GetProperty("result").GetProperty("tools").EnumerateArray()
                .Single(tool => tool.GetProperty("name").GetString() == "pegasus_case_update_details")
                .GetProperty("inputSchema").GetProperty("properties").GetProperty("clearVehicleData")
                .GetProperty("description").GetString()!;
            Assert.Contains("sent in the same call is recorded as the new registration's", flag, StringComparison.Ordinal);
            Assert.DoesNotContain("not recorded", flag, StringComparison.Ordinal);
        }
        var lease = await BeginEditAsync(client, token, caseId, await GetWorkflowVersionAsync(mcpFactory, caseId), rpcId: 70);

        using var first = await PostMcpAsync(client, token, ToolCallPayload(71, "pegasus_case_update_details",
            new { caseId, expectedVersion = lease.CaseVersion, editLeaseToken = lease.LeaseToken,
                operationKey = "mcp:vehicle-first", vehicleMake = "Ford", vehicleModel = "Focus", vehicleYear = "2015" }));
        var saved = await ReadStructuredContentAsync(first);
        var version = saved.GetProperty("caseVersion").GetInt64();

        using var changed = await PostMcpAsync(client, token, ToolCallPayload(72, "pegasus_case_update_details",
            new { caseId, expectedVersion = version, editLeaseToken = lease.LeaseToken,
                operationKey = "mcp:vehicle-changed", vehicleRegistration = "BB22 BBB", clearVehicleData = true,
                vehicleMake = "Vauxhall" }));
        _ = await ReadStructuredContentAsync(changed);

        using var read = await PostMcpAsync(client, token, ToolCallPayload(73, "pegasus_case_get", new { caseId }));
        var details = (await ReadStructuredContentAsync(read)).GetProperty("details");
        Assert.Equal("BB22BBB", details.GetProperty("vehicleRegistration").GetString());
        Assert.Equal("Vauxhall", details.GetProperty("vehicleMake").GetString());
        Assert.Equal(JsonValueKind.Null, details.GetProperty("vehicleModel").ValueKind);
        Assert.Equal(JsonValueKind.Null, details.GetProperty("vehicleYear").ValueKind);
    }

    /// <summary>
    /// work-centre.md: "A Case without a value for the sorted column comes last
    /// either way." Draining Case search one Case at a time through the real
    /// protector and SQL, in each registration and claimant order, reads every
    /// Case once, in the order the unpaged answer gives, the Cases without the
    /// value last (two of them, and two with equal values, so the tie-break and
    /// the missing group's own continuation are both walked). The reference and
    /// Principal orders are drained too, so every text predicate runs in SQL.
    /// </summary>
    [Theory]
    [InlineData("RegistrationAsc")]
    [InlineData("RegistrationDesc")]
    [InlineData("ClaimantAsc")]
    [InlineData("ClaimantDesc")]
    [InlineData("ReferenceAsc")]
    [InlineData("ReferenceDesc")]
    [InlineData("PrincipalAsc")]
    [InlineData("PrincipalDesc")]
    public async Task CaseSearchDrainedOneAtATimeReadsEveryCaseOnceWithTheOnesLackingTheValueLast(string sort)
    {
        using var factory = new IntakeWebApplicationFactory(TimeProvider.System);
        using var mcpFactory = WithAutomationMcp(factory);
        using var client = mcpFactory.CreateClient();
        var token = await RequestTokenAsync(client, AllScopes);
        var rpc = 100;

        async Task<Guid> SeedWithAsync(string registration, string claimant)
        {
            var caseId = await SeedAcceptedCaseAsync(mcpFactory);
            var lease = await BeginEditAsync(client, token, caseId, await GetWorkflowVersionAsync(mcpFactory, caseId), rpc++);
            using var response = await PostMcpAsync(client, token, ToolCallPayload(rpc++, "pegasus_case_update_details",
                new { caseId, expectedVersion = lease.CaseVersion, editLeaseToken = lease.LeaseToken,
                    operationKey = "mcp:drain-" + caseId, vehicleRegistration = registration, claimantName = claimant,
                    clearVehicleData = true }));
            _ = await ReadStructuredContentAsync(response);
            return caseId;
        }

        var equalOne = await SeedWithAsync("AA11 AAA", "Alpha");
        var equalTwo = await SeedWithAsync("AA11 AAA", "Alpha");
        var other = await SeedWithAsync("ZZ99 ZZZ", "Zulu");
        var noneOne = await SeedWithAsync("", "");
        var noneTwo = await SeedWithAsync("", "");
        var seeded = new[] { equalOne, equalTwo, other, noneOne, noneTwo };

        async Task<JsonElement> SearchAsync(object arguments)
        {
            using var response = await PostMcpAsync(client, token, ToolCallPayload(rpc++, "pegasus_case_search", arguments));
            return (await ReadStructuredContentAsync(response)).Clone();
        }

        var unpaged = (await SearchAsync(new { sort, limit = 100 })).GetProperty("items").EnumerateArray()
            .Select(item => item.GetProperty("caseId").GetGuid()).Where(seeded.Contains).ToArray();
        Assert.Equal(seeded.Length, unpaged.Length);

        var drained = new List<Guid>();
        string? cursor = null;
        do
        {
            var page = await SearchAsync(cursor is null ? new { sort, limit = 1 } : (object)new { sort, limit = 1, cursor });
            drained.AddRange(page.GetProperty("items").EnumerateArray().Select(item => item.GetProperty("caseId").GetGuid()));
            cursor = page.GetProperty("nextCursor").ValueKind == JsonValueKind.Null ? null : page.GetProperty("nextCursor").GetString();
        }
        while (cursor is not null && drained.Count < 50);

        Assert.Equal(drained.Distinct().Count(), drained.Count);
        Assert.Equal(unpaged, drained.Where(seeded.Contains).ToArray());
        // Every Case has a reference and a Principal, so only the other two orders have Cases to put last.
        if (!sort.StartsWith("Registration", StringComparison.Ordinal) && !sort.StartsWith("Claimant", StringComparison.Ordinal))
        {
            return;
        }

        var seededInOrder = drained.Where(seeded.Contains).ToArray();
        Assert.Equal(new[] { noneOne, noneTwo }.Order(), seededInOrder[^2..].Order());
        // The two equal Cases come together, and the other value is after them going up and before them going down.
        Assert.Equal(other, sort.EndsWith("Asc", StringComparison.Ordinal) ? seededInOrder[2] : seededInOrder[0]);
    }

    [Fact]
    public async Task ReceivedDateInHireAndAClearedMileageRoundTripThroughTheCaseTools()
    {
        using var factory = new IntakeWebApplicationFactory(TimeProvider.System);
        using var mcpFactory = WithAutomationMcp(factory);
        var caseId = await SeedAcceptedCaseAsync(mcpFactory);
        using var client = mcpFactory.CreateClient();
        var token = await RequestTokenAsync(client, AllScopes);
        var lease = await BeginEditAsync(client, token, caseId, await GetWorkflowVersionAsync(mcpFactory, caseId), rpcId: 40);
        var version = lease.CaseVersion;
        var rpc = 41;

        async Task UpdateAsync(string key, Dictionary<string, object?> fields)
        {
            fields["caseId"] = caseId;
            fields["expectedVersion"] = version;
            fields["editLeaseToken"] = lease.LeaseToken;
            fields["operationKey"] = "mcp:" + key;
            using var response = await PostMcpAsync(client, token, ToolCallPayload(rpc++, "pegasus_case_update_details", fields));
            version = (await ReadStructuredContentAsync(response)).GetProperty("caseVersion").GetInt64();
        }
        async Task<JsonElement> ReadAsync()
        {
            using var response = await PostMcpAsync(client, token, ToolCallPayload(rpc++, "pegasus_case_get", new { caseId }));
            return (await ReadStructuredContentAsync(response)).Clone();
        }

        await UpdateAsync("f1-set", new() { ["receivedDate"] = "2026-11-03", ["inHire"] = "Yes", ["vehicleMileage"] = 12000L });
        var read = await ReadAsync();
        var details = read.GetProperty("details");
        Assert.Equal("2026-11-03", details.GetProperty("receivedDate").GetString());
        Assert.Equal("Yes", details.GetProperty("inHire").GetString());
        Assert.Equal(12000, details.GetProperty("vehicleMileage").GetInt64());
        // The caller holds the lease, so the page's Mileage source list is read with it.
        Assert.Equal(JsonValueKind.Array, read.GetProperty("mileageSources").ValueKind);

        await UpdateAsync("f1-keep", new() { ["claimantName"] = "F1 fixture" });
        details = (await ReadAsync()).GetProperty("details");
        Assert.Equal("Yes", details.GetProperty("inHire").GetString());
        Assert.Equal("2026-11-03", details.GetProperty("receivedDate").GetString());

        await UpdateAsync("f1-empty", new() { ["receivedDate"] = "", ["inHire"] = "" });
        details = (await ReadAsync()).GetProperty("details");
        Assert.Equal("NotTold", details.GetProperty("inHire").GetString());
        Assert.Equal("2026-11-03", details.GetProperty("receivedDate").GetString());

        await UpdateAsync("f1-clear", new() { ["clearMileage"] = true });
        details = (await ReadAsync()).GetProperty("details");
        Assert.Equal(JsonValueKind.Null, details.GetProperty("vehicleMileage").ValueKind);
        Assert.Equal(JsonValueKind.Null, details.GetProperty("vehicleMileageUnit").ValueKind);

        using var both = await PostMcpAsync(client, token, ToolCallPayload(rpc++, "pegasus_case_update_details",
            new { caseId, expectedVersion = version, editLeaseToken = lease.LeaseToken,
                operationKey = "mcp:f1-both", vehicleMileage = 5L, clearMileage = true }));
        Assert.Contains("Name a vehicleMileage or clearMileage, not both.", await ReadErrorTextAsync(both), StringComparison.Ordinal);
        using var unknownHire = await PostMcpAsync(client, token, ToolCallPayload(rpc++, "pegasus_case_update_details",
            new { caseId, expectedVersion = version, editLeaseToken = lease.LeaseToken,
                operationKey = "mcp:f1-hire-invalid", inHire = "maybe" }));
        Assert.Contains("The value is invalid.", await ReadErrorTextAsync(unknownHire), StringComparison.Ordinal);
        using var emptySource = await PostMcpAsync(client, token, ToolCallPayload(rpc++, "pegasus_case_update_details",
            new { caseId, expectedVersion = version, editLeaseToken = lease.LeaseToken,
                operationKey = "mcp:f1-source-empty", mileageSourceId = Guid.Empty }));
        Assert.Contains("A non-empty mileage source identifier is required.", await ReadErrorTextAsync(emptySource), StringComparison.Ordinal);
    }

    /// <summary>
    /// Picking a listed figure that is not the Case's own, then repeating the
    /// identical call after a lost answer, is answered again and writes
    /// nothing; the same key with another line is refused.
    /// </summary>
    [Fact]
    public async Task APickedMileageSentAgainIsTheSameRequest()
    {
        using var factory = new IntakeWebApplicationFactory(TimeProvider.System);
        using var mcpFactory = WithAutomationMcp(factory);
        var caseId = await SeedAcceptedCaseAsync(mcpFactory);
        using var client = mcpFactory.CreateClient();
        var token = await RequestTokenAsync(client, AllScopes);
        // While someone else holds the Case, the caller is given no figures.
        var holderId = Guid.NewGuid();
        await using (var scope = mcpFactory.Services.CreateAsyncScope())
        {
            await using (var context = await scope.ServiceProvider
                .GetRequiredService<IDbContextFactory<PegasusDbContext>>()
                .CreateDbContextAsync())
            {
                context.Users.Add(new PegasusIdentityUser
                {
                    Id = holderId,
                    UserName = $"mileage-holder-{holderId:N}",
                    NormalizedUserName = $"MILEAGE-HOLDER-{holderId:N}".ToUpperInvariant(),
                    IsEnabled = true,
                    MustChangePassword = false,
                    SecurityStamp = Guid.NewGuid().ToString("N"),
                    ConcurrencyStamp = Guid.NewGuid().ToString("N"),
                });
                await context.SaveChangesAsync();
            }
            var holder = ActionActor.Staff(holderId, [StaffRole.Engineer]);
            var leases = scope.ServiceProvider.GetRequiredService<ILeaseCaseForEdit>();
            var held = await leases.ClaimAsync(
                new(caseId, await GetWorkflowVersionAsync(mcpFactory, caseId), holder, "test:hold-mileage"),
                CancellationToken.None);
            using (var response = await PostMcpAsync(client, token, ToolCallPayload(58, "pegasus_case_get", new { caseId })))
            {
                var read = await ReadStructuredContentAsync(response);
                Assert.False(read.TryGetProperty("mileageSources", out var lines) && lines.ValueKind != JsonValueKind.Null);
            }
            await leases.ReleaseAsync(new(caseId, holder, "test:release-mileage", held.Token), CancellationToken.None);
        }

        var lease = await BeginEditAsync(client, token, caseId, await GetWorkflowVersionAsync(mcpFactory, caseId), rpcId: 60);
        var rpc = 61;

        async Task<JsonElement> CallAsync(string tool, object arguments)
        {
            using var response = await PostMcpAsync(client, token, ToolCallPayload(rpc++, tool, arguments));
            return (await ReadStructuredContentAsync(response)).Clone();
        }

        var typed = await CallAsync("pegasus_case_update_details", new
        {
            caseId, expectedVersion = lease.CaseVersion, editLeaseToken = lease.LeaseToken,
            operationKey = "mcp:pick-typed", vehicleMileage = 12000L
        });
        var version = typed.GetProperty("caseVersion").GetInt64();
        var seeded = (await CallAsync("pegasus_case_get", new { caseId })).GetProperty("details");
        var registration = seeded.GetProperty("vehicleRegistration").GetString()!;
        // A reading saved with no stated unit reads as miles.
        Assert.True(CaseOdometer.TryParseUnit(seeded.GetProperty("vehicleMileageUnit").GetString(), out var typedUnit));
        Assert.Equal(CaseOdometerUnit.Miles, typedUnit);
        var listed = Guid.NewGuid();
        var other = Guid.NewGuid();
        await using (var scope = mcpFactory.Services.CreateAsyncScope())
        {
            await using var context = await scope.ServiceProvider
                .GetRequiredService<IDbContextFactory<PegasusDbContext>>()
                .CreateDbContextAsync();
            var plate = registration.Replace(" ", string.Empty, StringComparison.Ordinal).ToUpperInvariant();
            foreach (var (id, value) in new[] { (listed, 45000L), (other, 52000L) })
            {
                CaseWorkspacePersistenceTests.AddHeldMileage(context, caseId, id, MileageCandidateSource.ExactMot,
                    Guid.NewGuid().ToString("D"), "mot-test", CaseDataCodes.VehicleLookup, "dvsa", value,
                    DateTimeOffset.UtcNow, plate);
            }
            await context.SaveChangesAsync();
        }

        async Task<JsonElement> LineAsync(long value)
        {
            var read = await CallAsync("pegasus_case_get", new { caseId });
            return read.GetProperty("mileageSources").EnumerateArray()
                .Single(line => line.GetProperty("value").GetInt64() == value);
        }
        async Task<(long Mileage, CaseOdometerUnit Unit)> FigureAsync()
        {
            var read = (await CallAsync("pegasus_case_get", new { caseId })).GetProperty("details");
            Assert.True(CaseOdometer.TryParseUnit(read.GetProperty("vehicleMileageUnit").GetString(), out var unit));
            return (read.GetProperty("vehicleMileage").GetInt64(), unit);
        }

        var offered = await LineAsync(45000);
        Assert.Equal("Lookup", offered.GetProperty("source").GetString());
        Assert.Equal("miles", offered.GetProperty("unit").GetString());
        var sourceId = offered.GetProperty("sourceId").GetGuid();
        var pick = new
        {
            caseId, expectedVersion = version, editLeaseToken = lease.LeaseToken,
            operationKey = "mcp:pick-listed", mileageSourceId = sourceId
        };
        var first = await CallAsync("pegasus_case_update_details", pick);
        Assert.Equal((45000L, CaseOdometerUnit.Miles), await FigureAsync());
        Assert.True((await LineAsync(45000)).GetProperty("current").GetBoolean());
        var again = await CallAsync("pegasus_case_update_details", pick);
        version = first.GetProperty("caseVersion").GetInt64();
        Assert.Equal(version, again.GetProperty("caseVersion").GetInt64());

        using (var changed = await PostMcpAsync(client, token, ToolCallPayload(rpc++, "pegasus_case_update_details", new
        {
            caseId, expectedVersion = pick.expectedVersion, editLeaseToken = lease.LeaseToken,
            operationKey = "mcp:pick-listed", mileageSourceId = other
        })))
        {
            _ = await ReadErrorTextAsync(changed);
        }
        using (var badUnit = await PostMcpAsync(client, token, ToolCallPayload(rpc++, "pegasus_case_update_details", new
        {
            caseId, expectedVersion = version, editLeaseToken = lease.LeaseToken,
            operationKey = "mcp:pick-bad-unit", mileageSourceId = sourceId, vehicleMileageUnit = "bananas"
        })))
        {
            Assert.Contains("The mileage unit must be miles or km.", await ReadErrorTextAsync(badUnit), StringComparison.Ordinal);
        }

        // The line the figure stands on picks nothing, so its unit changes.
        var relabelled = await CallAsync("pegasus_case_update_details", new
        {
            caseId, expectedVersion = version, editLeaseToken = lease.LeaseToken,
            operationKey = "mcp:pick-current-unit", mileageSourceId = sourceId, vehicleMileageUnit = "km"
        });
        version = relabelled.GetProperty("caseVersion").GetInt64();
        Assert.Equal((45000L, CaseOdometerUnit.Kilometres), await FigureAsync());

        // Another line takes its own unit, and the same call repeated is the same request.
        var repick = new
        {
            caseId, expectedVersion = version, editLeaseToken = lease.LeaseToken,
            operationKey = "mcp:pick-other", mileageSourceId = other, vehicleMileageUnit = "km"
        };
        var picked = await CallAsync("pegasus_case_update_details", repick);
        Assert.Equal((52000L, CaseOdometerUnit.Miles), await FigureAsync());
        var repeated = await CallAsync("pegasus_case_update_details", repick);
        Assert.Equal(picked.GetProperty("caseVersion").GetInt64(), repeated.GetProperty("caseVersion").GetInt64());
    }

    [Fact]
    public async Task ALinkedRepairerIsListedFirstAndTheLinkTheCaseHoldsIsKeptAsHeld()
    {
        using var factory = new IntakeWebApplicationFactory(TimeProvider.System);
        using var mcpFactory = WithAutomationMcp(factory);
        var caseId = await SeedAcceptedCaseAsync(mcpFactory);
        var linkedId = Guid.NewGuid();
        var otherId = Guid.NewGuid();
        await SeedRepairersAsync(mcpFactory, linkedId, otherId);
        using var client = mcpFactory.CreateClient();
        var token = await RequestTokenAsync(client, AllScopes);

        // Name order alone would put the unlinked "Alpha" first.
        using (var search = await PostMcpAsync(client, token, ToolCallPayload(1,
            "pegasus_directory_search", new
            {
                role = "Repairer",
                name = "Parity Fixture",
                principalCode = QdosPrincipal.Code
            })))
        {
            Assert.Equal(HttpStatusCode.OK, search.StatusCode);
            var items = (await ReadStructuredContentAsync(search)).GetProperty("items");
            Assert.Equal(2, items.GetArrayLength());
            Assert.Equal(linkedId, items[0].GetProperty("organizationId").GetGuid());
            Assert.Contains(
                items[0].GetProperty("linkedPrincipalCodes").EnumerateArray(),
                code => string.Equals(code.GetString(), QdosPrincipal.Code, StringComparison.OrdinalIgnoreCase));
            Assert.Equal(otherId, items[1].GetProperty("organizationId").GetGuid());
            Assert.Equal(0, items[1].GetProperty("linkedPrincipalCodes").GetArrayLength());
        }

        var lease = await BeginEditAsync(
            client, token, caseId, await GetWorkflowVersionAsync(mcpFactory, caseId), rpcId: 2);
        long version;
        using (var link = await PostMcpAsync(client, token, ToolCallPayload(3,
            "pegasus_case_update_details", new
            {
                caseId,
                expectedVersion = lease.CaseVersion,
                editLeaseToken = lease.LeaseToken,
                operationKey = "mcp:parity-repairer-link",
                reason = "Automation linked the repairer.",
                repairerDirectoryId = linkedId
            })))
        {
            version = (await ReadStructuredContentAsync(link)).GetProperty("caseVersion").GetInt64();
        }

        // The directory record goes inactive after the Case copied it.
        await using (var scope = mcpFactory.Services.CreateAsyncScope())
        {
            await using var context = await scope.ServiceProvider
                .GetRequiredService<IDbContextFactory<PegasusDbContext>>()
                .CreateDbContextAsync();
            await context.Database.ExecuteSqlInterpolatedAsync(
                $"UPDATE Organizations SET Active = 0 WHERE Id = {linkedId}");
        }

        // Naming the link the Case already holds is no new link: the name
        // typed beside it is saved, and the inactive record refuses nothing.
        using (var kept = await PostMcpAsync(client, token, ToolCallPayload(4,
            "pegasus_case_update_details", new
            {
                caseId,
                expectedVersion = version,
                editLeaseToken = lease.LeaseToken,
                operationKey = "mcp:parity-repairer-kept",
                reason = "Automation corrected the repairer's name.",
                repairerDirectoryId = linkedId,
                repairerName = "Typed Parity Repairer"
            })))
        {
            _ = await ReadStructuredContentAsync(kept);
        }

        using var get = await PostMcpAsync(client, token, ToolCallPayload(5,
            "pegasus_case_get", new { caseId, limit = 1 }));
        var structured = await ReadStructuredContentAsync(get);
        var repairer = structured.GetProperty("repairer");
        Assert.Equal(linkedId, repairer.GetProperty("directoryOrganizationId").GetGuid());
        Assert.Equal("Typed Parity Repairer", repairer.GetProperty("name").GetString());
        // Read where the Case is read; no instruction named one here, and no tool writes it.
        Assert.Equal(JsonValueKind.Null, structured.GetProperty("thirdPartyInsurer").ValueKind);
        var holds = structured.GetProperty("holds");
        Assert.False(holds.GetProperty("documentStorageFailed").GetBoolean());
        Assert.False(holds.GetProperty("originalReportMissing").GetBoolean());
    }

    [Fact]
    public async Task TheEmptyIdentifierRemovesTheRecordedSignOffEngineerPick()
    {
        using var factory = new IntakeWebApplicationFactory(TimeProvider.System);
        using var mcpFactory = WithAutomationMcp(factory);
        var caseId = await SeedAcceptedCaseAsync(mcpFactory);
        _ = await SeedSignOffEngineerAsync(mcpFactory, isDefault: true);
        var chosenId = await SeedSignOffEngineerAsync(mcpFactory, isDefault: false);
        using var client = mcpFactory.CreateClient();
        var token = await RequestTokenAsync(client, AllScopes);
        var lease = await BeginEditAsync(
            client, token, caseId, await GetWorkflowVersionAsync(mcpFactory, caseId), rpcId: 1);

        long version;
        using (var picked = await PostMcpAsync(client, token, ToolCallPayload(2,
            "pegasus_case_update_details", new
            {
                caseId,
                expectedVersion = lease.CaseVersion,
                editLeaseToken = lease.LeaseToken,
                operationKey = "mcp:parity-sign-off-pick",
                reason = "Automation chose the Sign-off Engineer.",
                signOffEngineerId = chosenId
            })))
        {
            version = (await ReadStructuredContentAsync(picked)).GetProperty("caseVersion").GetInt64();
        }
        Assert.Equal(chosenId, await RecordedSignOffEngineerAsync(mcpFactory, caseId));

        using (var cleared = await PostMcpAsync(client, token, ToolCallPayload(3,
            "pegasus_case_update_details", new
            {
                caseId,
                expectedVersion = version,
                editLeaseToken = lease.LeaseToken,
                operationKey = "mcp:parity-sign-off-clear",
                reason = "Automation removed the Sign-off Engineer pick.",
                signOffEngineerId = Guid.Empty
            })))
        {
            _ = await ReadStructuredContentAsync(cleared);
        }
        Assert.Null(await RecordedSignOffEngineerAsync(mcpFactory, caseId));
    }

    [Fact]
    public async Task AnUnroadworthyReasonSavedToTheBankIsListedByTheVocabularyOnce()
    {
        using var factory = new IntakeWebApplicationFactory(TimeProvider.System);
        using var mcpFactory = WithAutomationMcp(factory);
        var caseId = await SeedAcceptedCaseAsync(mcpFactory);
        using var client = mcpFactory.CreateClient();
        var token = await RequestTokenAsync(client, AllScopes);
        var lease = await BeginEditAsync(
            client, token, caseId, await GetWorkflowVersionAsync(mcpFactory, caseId), rpcId: 1);
        var fields = new Dictionary<string, string?>
        {
            [AssessmentVocabulary.LegalStatus] = "unroadworthy",
            [AssessmentVocabulary.UnroadworthyReason] = "The parity fixture offside front tyre is below the legal limit."
        };

        long version;
        using (var saved = await PostMcpAsync(client, token, ToolCallPayload(2,
            "pegasus_assessment_update", new
            {
                caseId,
                expectedVersion = lease.CaseVersion,
                editLeaseToken = lease.LeaseToken,
                operationKey = "mcp:parity-bank-1",
                reason = "Automation recorded the roadworthiness.",
                fields,
                saveUnroadworthyReasonToBank = true
            })))
        {
            var structured = await ReadStructuredContentAsync(saved);
            Assert.Equal("Saved", structured.GetProperty("unroadworthyReasonBank").GetString());
            version = structured.GetProperty("caseVersion").GetInt64();
        }

        // The bank holds the wording in its one shape: no trailing stop, lower-case start.
        using (var vocabulary = await PostMcpAsync(client, token, ToolCallPayload(3,
            "pegasus_vocabulary_get", new { })))
        {
            var wordings = (await ReadStructuredContentAsync(vocabulary)).GetProperty("unroadworthyReasons");
            Assert.Contains(
                wordings.EnumerateArray(),
                wording => wording.GetString() == "the parity fixture offside front tyre is below the legal limit");
        }

        using (var again = await PostMcpAsync(client, token, ToolCallPayload(4,
            "pegasus_assessment_update", new
            {
                caseId,
                expectedVersion = version,
                editLeaseToken = lease.LeaseToken,
                operationKey = "mcp:parity-bank-2",
                reason = "Automation recorded the roadworthiness again.",
                fields,
                saveUnroadworthyReasonToBank = true
            })))
        {
            Assert.Equal(
                "AlreadyOffered",
                (await ReadStructuredContentAsync(again)).GetProperty("unroadworthyReasonBank").GetString());
        }

        // Asking for the bank without naming the reason refuses the whole call.
        using var refused = await PostMcpAsync(client, token, ToolCallPayload(5,
            "pegasus_assessment_update", new
            {
                caseId,
                expectedVersion = version,
                editLeaseToken = lease.LeaseToken,
                operationKey = "mcp:parity-bank-3",
                reason = "Automation asked for the bank with no wording.",
                fields = new Dictionary<string, string?> { [AssessmentVocabulary.LegalStatus] = "unroadworthy" },
                saveUnroadworthyReasonToBank = true
            }));
        Assert.Contains(
            "A bank wording is required.",
            await ReadErrorTextAsync(refused),
            StringComparison.Ordinal);
    }

    /// <summary>
    /// A marked original report's values are read with its Case, listed by the
    /// vocabulary and saved by naming the report, on any type of Case. The
    /// assessment tool refuses them with the reason the vocabulary gives.
    /// </summary>
    [Fact]
    public async Task AMarkedOriginalReportsValuesAreReadListedAndSavedWithTheirReport()
    {
        const string reason = "belongs to a marked original report; save it with that report.";
        using var factory = new IntakeWebApplicationFactory(TimeProvider.System);
        using var mcpFactory = WithAutomationMcp(factory);
        var caseId = await SeedAcceptedCaseAsync(mcpFactory);
        var occurrenceId = await SeedOriginalReportAsync(mcpFactory, caseId);
        using var client = mcpFactory.CreateClient();
        var token = await RequestTokenAsync(client, AllScopes);

        using (var vocabulary = await PostMcpAsync(client, token, ToolCallPayload(1, "pegasus_vocabulary_get", new { })))
        {
            var content = await ReadStructuredContentAsync(vocabulary);
            var fields = content.GetProperty("originalReportFields").EnumerateArray().ToArray();
            Assert.Equal(
                OriginalReportFields.Definitions.Keys,
                fields.Select(item => item.GetProperty("path").GetString()));
            Assert.Equal(
                OriginalReportFields.Definitions.Values.Where(field => field.IsEditable).Select(field => field.Path),
                fields.Where(item => item.GetProperty("writable").GetBoolean())
                    .Select(item => item.GetProperty("path").GetString()));
            var generic = content.GetProperty("assessmentFields").EnumerateArray()
                .Single(item => item.GetProperty("path").GetString() == AssessmentVocabulary.OriginalReportAssessor);
            Assert.False(generic.GetProperty("writable").GetBoolean());
            Assert.Contains(reason, generic.ToString(), StringComparison.Ordinal);
        }

        // Values that name no report are refused before a call with no lease claims one.
        async Task<long> ClaimsAsync()
        {
            await using var scope = mcpFactory.Services.CreateAsyncScope();
            await using var context = await scope.ServiceProvider
                .GetRequiredService<IDbContextFactory<PegasusDbContext>>()
                .CreateDbContextAsync();
            return await context.CaseWorkflows.Where(item => item.CaseId == caseId)
                .Select(item => item.EditLeaseGeneration).SingleAsync();
        }
        var claims = await ClaimsAsync();
        using (var unclaimed = await PostMcpAsync(client, token, ToolCallPayload(6,
            "pegasus_case_update_details", new
            {
                caseId,
                expectedVersion = await GetWorkflowVersionAsync(mcpFactory, caseId),
                operationKey = "mcp:original-report-unclaimed",
                reason = "Automation corrected the original report.",
                originalReportValues = new Dictionary<string, string?> { [OriginalReportFields.RepairCostIncVat] = "2200" }
            })))
        {
            Assert.Contains("originalReportOccurrenceId", await ReadErrorTextAsync(unclaimed), StringComparison.Ordinal);
        }
        Assert.Equal(claims, await ClaimsAsync());

        var lease = await BeginEditAsync(
            client, token, caseId, await GetWorkflowVersionAsync(mcpFactory, caseId), rpcId: 2);
        using (var refused = await PostMcpAsync(client, token, ToolCallPayload(3,
            "pegasus_assessment_update", new
            {
                caseId,
                expectedVersion = lease.CaseVersion,
                editLeaseToken = lease.LeaseToken,
                operationKey = "mcp:original-report-generic",
                reason = "Automation recorded the original assessor.",
                fields = new Dictionary<string, string?> { [AssessmentVocabulary.OriginalReportAssessor] = "Other Assessors" }
            })))
        {
            Assert.Contains(reason, await ReadErrorTextAsync(refused), StringComparison.Ordinal);
        }

        using (var unnamed = await PostMcpAsync(client, token, ToolCallPayload(4,
            "pegasus_case_update_details", new
            {
                caseId,
                expectedVersion = lease.CaseVersion,
                editLeaseToken = lease.LeaseToken,
                operationKey = "mcp:original-report-unnamed",
                reason = "Automation corrected the original report.",
                originalReportValues = new Dictionary<string, string?> { [OriginalReportFields.RepairCostIncVat] = "2200" }
            })))
        {
            Assert.Contains("originalReportOccurrenceId", await ReadErrorTextAsync(unnamed), StringComparison.Ordinal);
        }

        using (var saved = await PostMcpAsync(client, token, ToolCallPayload(5,
            "pegasus_case_update_details", new
            {
                caseId,
                expectedVersion = lease.CaseVersion,
                editLeaseToken = lease.LeaseToken,
                operationKey = "mcp:original-report-save",
                reason = "Automation corrected the original report.",
                originalReportOccurrenceId = occurrenceId,
                originalReportValues = new Dictionary<string, string?>
                {
                    [AssessmentVocabulary.OriginalReportAssessor] = "Laird Assessors",
                    [OriginalReportFields.RepairCostIncVat] = "2200"
                }
            })))
        {
            _ = await ReadStructuredContentAsync(saved);
        }

        using var get = await PostMcpAsync(client, token, ToolCallPayload(6,
            "pegasus_case_get", new { caseId, limit = 1 }));
        var report = Assert.Single(
            (await ReadStructuredContentAsync(get)).GetProperty("originalReports").EnumerateArray());
        Assert.Equal(occurrenceId, report.GetProperty("occurrenceId").GetGuid());
        Assert.Equal("their-report.pdf", report.GetProperty("fileName").GetString());
        Assert.Equal("Read", report.GetProperty("readState").GetString());
        var values = report.GetProperty("values");
        Assert.Equal("Laird Assessors", values.GetProperty(AssessmentVocabulary.OriginalReportAssessor).GetString());
        Assert.Equal("2200.00", values.GetProperty(OriginalReportFields.RepairCostIncVat).GetString());
        var adjustment = Assert.Single(report.GetProperty("adjustments").EnumerateArray());
        Assert.Equal("Condition", adjustment.GetProperty("label").GetString());
        Assert.Equal("-100.00", adjustment.GetProperty("amount").GetString());
    }

    /// <summary>
    /// A value corrected while the Case is being read comes back with the
    /// version the Case had before it, so a write at that version is refused
    /// and the correction stands.
    /// </summary>
    [Fact]
    public async Task ACorrectionLandingDuringTheReadIsNeverPairedWithItsOwnVersion()
    {
        using var factory = new IntakeWebApplicationFactory(TimeProvider.System);
        var between = new BetweenReads();
        using var mcpFactory = WithAutomationMcp(factory).WithWebHostBuilder(builder =>
            builder.ConfigureServices(services =>
            {
                services.RemoveAll<IGetCaseEditBasis>();
                services.AddScoped<IGetCaseEditBasis>(provider => new BasisThenAct(
                    ActivatorUtilities.CreateInstance<GetCaseEditBasis>(provider), between));
            }));
        var caseId = await SeedAcceptedCaseAsync(mcpFactory);
        var occurrenceId = await SeedOriginalReportAsync(mcpFactory, caseId);
        using var client = mcpFactory.CreateClient();
        var token = await RequestTokenAsync(client, AllScopes);
        var before = await GetWorkflowVersionAsync(mcpFactory, caseId);
        between.Next = async () =>
        {
            using var corrected = await SaveAsync(1, before, "2200");
            _ = await ReadStructuredContentAsync(corrected);
        };

        var read = await ReadAsync(2);

        Assert.Null(between.Next);
        Assert.True(await GetWorkflowVersionAsync(mcpFactory, caseId) > before);
        Assert.Equal(before, read.GetProperty("caseVersion").GetInt64());
        Assert.Equal("2200.00", RepairCost(read));
        using (var refused = await SaveAsync(3, before, "1900"))
        {
            Assert.Contains("changed since it was read", await ReadErrorTextAsync(refused), StringComparison.Ordinal);
        }
        Assert.Equal("2200.00", RepairCost(await ReadAsync(4)));

        Task<HttpResponseMessage> SaveAsync(int id, long expectedVersion, string repairCost) =>
            PostMcpAsync(client, token, ToolCallPayload(id, "pegasus_case_update_details", new
            {
                caseId,
                expectedVersion,
                operationKey = $"mcp:correction-{id}",
                reason = "Automation corrected the original report.",
                originalReportOccurrenceId = occurrenceId,
                originalReportValues = new Dictionary<string, string?> { [OriginalReportFields.RepairCostIncVat] = repairCost }
            }));

        async Task<JsonElement> ReadAsync(int id)
        {
            using var response = await PostMcpAsync(
                client, token, ToolCallPayload(id, "pegasus_case_get", new { caseId, limit = 1 }));
            return await ReadStructuredContentAsync(response);
        }

        static string? RepairCost(JsonElement read) =>
            Assert.Single(read.GetProperty("originalReports").EnumerateArray())
                .GetProperty("values").GetProperty(OriginalReportFields.RepairCostIncVat).GetString();
    }

    private sealed class BetweenReads
    {
        public Func<Task>? Next { get; set; }
    }

    /// <summary>The Case's own basis read, and then once whatever the test does before the next read.</summary>
    private sealed class BasisThenAct(IGetCaseEditBasis inner, BetweenReads between) : IGetCaseEditBasis
    {
        public async Task<CaseEditBasis?> ExecuteAsync(GetCaseQuery query, CancellationToken cancellationToken)
        {
            var basis = await inner.ExecuteAsync(query, cancellationToken);
            if (between.Next is { } act)
            {
                between.Next = null;
                await act();
            }

            return basis;
        }
    }

    /// <summary>A filed report marked as an original report, with one printed adjustment.</summary>
    private static async Task<Guid> SeedOriginalReportAsync(WebApplicationFactory<Program> factory, Guid caseId)
    {
        var documentId = Guid.NewGuid();
        var versionId = Guid.NewGuid();
        var occurrenceId = Guid.NewGuid();
        var at = DateTimeOffset.UtcNow;
        await using var scope = factory.Services.CreateAsyncScope();
        await using var context = await scope.ServiceProvider
            .GetRequiredService<IDbContextFactory<PegasusDbContext>>()
            .CreateDbContextAsync();
        context.AddRange(
            new CaseDocumentEntity
            {
                Id = documentId,
                CaseId = caseId,
                Ordinal = 1,
                SourceOccurrenceIdentity = "automation:original-report-fixture"
            },
            new DocumentVersionEntity
            {
                Id = versionId,
                DocumentId = documentId,
                Version = 1,
                FileName = "their-report.pdf",
                MediaType = "application/pdf",
                ContentLength = 1,
                Sha256 = new string('d', 64),
                CustodyStatus = DocumentCustodyStatus.Confirmed,
                CreatedAtUtc = at,
                CreatedBy = ClientId,
                IsCurrent = true
            },
            new DocumentOccurrenceEntity
            {
                Id = occurrenceId,
                CaseId = caseId,
                DocumentId = documentId,
                VersionId = versionId,
                Ordinal = 1,
                SourceOccurrenceIdentity = "automation:original-report-fixture",
                OperationKey = "mcp-original-report-fixture",
                SemanticRole = DocumentSemanticRole.AuditReport,
                Source = DocumentSource.StaffUpload,
                RecordedAtUtc = at,
                OriginalReportMarkedAtUtc = at,
                OriginalReportReadState = OriginalReportReadState.Read
            },
            new OriginalReportValueEntity
            {
                OccurrenceId = occurrenceId,
                FieldPath = OriginalReportFields.ValuationAdjustment,
                Position = 0,
                Value = "-100.00",
                Label = "Condition",
                RecordedByKind = nameof(ActorKind.Automation),
                RecordedBy = OriginalReportPrefillPolicy.RecorderId,
                RecordedAtUtc = at
            });
        await context.SaveChangesAsync();
        return occurrenceId;
    }

    /// <summary>
    /// Two active Repairers whose names share "Parity Fixture": "Zulu" linked
    /// to the seeded Principal and "Alpha" linked to none.
    /// </summary>
    private static async Task SeedRepairersAsync(
        WebApplicationFactory<Program> factory,
        Guid linkedId,
        Guid otherId)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        await using var context = await scope.ServiceProvider
            .GetRequiredService<IDbContextFactory<PegasusDbContext>>()
            .CreateDbContextAsync();
        var principalId = await context.Principals
            .Where(principal => principal.Code == QdosPrincipal.Code && principal.IsActive)
            .Select(principal => principal.Id)
            .SingleAsync();
        var administration = scope.ServiceProvider.GetRequiredService<IContactDirectoryAdministration>();
        var actor = ActionActor.Staff(
            DevelopmentOfflineIdentity.AdministratorId,
            [StaffRole.Administrator]);
        await administration.SaveAsync(
            new(
                actor, linkedId, 0, "Zulu Parity Fixture Repairer", null, null, null, null, true,
                ContactRole.Repairer, null, CaseInspectionMode.PhysicalAddress, [principalId],
                $"parity-repairer:{linkedId:N}"),
            CancellationToken.None);
        await administration.SaveAsync(
            new(
                actor, otherId, 0, "Alpha Parity Fixture Repairer", null, null, null, null, true,
                ContactRole.Repairer, null, CaseInspectionMode.PhysicalAddress, [],
                $"parity-repairer:{otherId:N}"),
            CancellationToken.None);
    }

    /// <summary>One enabled, eligible Sign-off Engineer written straight to the database.</summary>
    private static async Task<Guid> SeedSignOffEngineerAsync(
        WebApplicationFactory<Program> factory,
        bool isDefault)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        await using var context = await scope.ServiceProvider
            .GetRequiredService<IDbContextFactory<PegasusDbContext>>()
            .CreateDbContextAsync();
        var engineerRole = await context.Roles.SingleAsync(role => role.NormalizedName == "ENGINEER");
        var staffId = Guid.NewGuid();
        var signature = new byte[] { 0x89, 0x50, 0x4e, 0x47, 0x0d, 0x0a, 0x1a, 0x0a };
        context.Users.Add(new PegasusIdentityUser
        {
            Id = staffId,
            UserName = $"parity-signatory-{staffId:N}",
            NormalizedUserName = $"PARITY-SIGNATORY-{staffId:N}",
            SecurityStamp = Guid.NewGuid().ToString("N"),
            ConcurrencyStamp = Guid.NewGuid().ToString("N"),
            IsEnabled = true,
            IsSignOffEngineer = true,
            IsDefaultSignOffEngineer = isDefault,
            SignOffPrintedName = isDefault ? "Parity Default Signatory" : "Parity Chosen Signatory",
            SignOffSignature = signature,
            SignOffSignatureDigest = Convert.ToHexStringLower(SHA256.HashData(signature))
        });
        context.UserRoles.Add(new IdentityUserRole<Guid> { UserId = staffId, RoleId = engineerRole.Id });
        await context.SaveChangesAsync();
        return staffId;
    }

    private static async Task<Guid?> RecordedSignOffEngineerAsync(
        WebApplicationFactory<Program> factory,
        Guid caseId)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var workflow = await scope.ServiceProvider
            .GetRequiredService<ICaseWorkflowQueries>()
            .GetAsync(caseId, CancellationToken.None);
        return workflow?.SignOffEngineerId;
    }
}
