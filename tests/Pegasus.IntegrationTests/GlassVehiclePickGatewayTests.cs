using System.Net;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Pegasus.Core.Assessment;
using Pegasus.Core.Identity;
using Pegasus.Infrastructure.Glass;
using Pegasus.Infrastructure.Persistence;
using static Pegasus.IntegrationTests.GlassProviderFixture;

namespace Pegasus.IntegrationTests;

/// <summary>
/// The vehicle picker for an unknown plate or a sole candidate with a
/// different type number. The launch waits, Active and holding the
/// account, with nothing made at Glass's; the Engineer's pick is read again
/// from Glass's tree and claimed once; the chosen row's vehicle is made at the
/// Case's mileage and proved as a placeholder is. Glass's tree answers here
/// are synthetic, of the shape the fourth read recorded.
/// </summary>
public sealed partial class GlassRepairEstimateGatewayTests
{
    private static readonly DateOnly FirstUsedOn = new(2009, 6, 15);

    private const string PlateSearch = "GET /index/search-vrm/";

    /// <summary>What a Case records about a car Glass's plate search does not know.</summary>
    private static GlassVehicleFacts CaseVehicle(GlassVehicleChoice? kept = null, DateOnly? firstUsed = null, string? year = "2009") =>
        new(Registration, "car", year, "PEUGEOT", "207 CC GT", "PETROL", "Convertible", "manual", firstUsed, kept);

    private static GlassVehicleFacts VanVehicle(GlassVehicleChoice? kept = null) =>
        new(Registration, "van", "2017", "ARBOUR", "Parcel Long", null, null, null, new DateOnly(2018, 3, 14), kept);

    private static readonly GlassTreeQuery Listed =
        new(GlassVehiclePick.CarVehicleType, 2009, 6, TreeMakeKey, TreeModelKey, null, null, null, null, null);

    private static readonly GlassTreeOption[] MotorcycleEngineSizes =
        [new("125", "125"), new("155", "155"), new("300", "300")];

    private static Harness PickerHarness(CapturingLogger? logger = null, DateOnly? firstUsed = null)
    {
        var harness = Harness.Create(logger: logger);
        ScriptUnknownPlate(harness.Mva);
        ScriptTreeVehicle(harness.Mva);
        harness.CaseAuthority.VehicleFacts = CaseVehicle(firstUsed: firstUsed ?? FirstUsedOn);
        return harness;
    }

    /// <summary>
    /// A member of staff's new estimate on a plate Glass's does not know
    /// waits for its vehicle: Active, holding the account, with no vehicle
    /// and no estimate, and nothing inserted or created.
    /// </summary>
    [Fact]
    public async Task AStaffLaunchOnAPlateGlassDoesNotKnowWaitsForItsVehicle()
    {
        var logger = new CapturingLogger();
        var harness = PickerHarness(logger);

        var session = await harness.LaunchAsync(answerPickerBlank: false);

        Assert.Equal(GlassRepairEstimateSessionState.Active, session.State);
        Assert.True(GlassVehiclePick.AwaitsVehiclePick(session));
        Assert.Null(session.ProviderVehicleId);
        Assert.Null(session.ProviderEstimateId);
        Assert.Null(session.FailureCode);
        Assert.Equal(0, harness.Mva.Count(PlaceholderInsert));
        Assert.Equal(0, harness.Mva.Count("GET /index/create-new-vehicle"));
        Assert.Equal(0, harness.Mva.Count("POST /ere/start-ere"));
        Assert.True(harness.Mva.Count(TreeFill) > 0);
        Assert.Null(await harness.Gateway.GetEstimatorUrlAsync(harness.Engineer, session.Id, CancellationToken.None));
        // The account stays held: a second launch is refused.
        await Assert.ThrowsAsync<GlassRepairEstimateSessionConflictException>(() =>
            harness.LaunchAsync(operationKey: "glass-launch-2", answerPickerBlank: false));
        Assert.Contains(logger.Messages, message =>
            message.Contains("waits for its vehicle to be chosen after lookup", StringComparison.Ordinal));
        var state = await harness.ProviderStateAsync(session.Id);
        Assert.True(state.GetProperty("awaitingPick").GetBoolean());
        Assert.False(state.GetProperty("placeholder").GetBoolean());
    }

    [Theory]
    [InlineData("van", "20")]
    [InlineData("motorcycle", null)]
    [InlineData("scooter", null)]
    [InlineData("trailer", null)]
    [InlineData("other", null)]
    [InlineData("car", "10")]
    [InlineData(null, "10")]
    public async Task TheCaseTypeSelectsTheTreeOrStartsBlank(string? vehicleType, string? tree)
    {
        var harness = Harness.Create();
        ScriptUnknownPlate(harness.Mva);
        if (vehicleType == "van")
        {
            ScriptVanTree(harness.Mva);
            harness.CaseAuthority.VehicleFacts = VanVehicle() with { BodyType = "Long panel" };
        }
        else
        {
            harness.CaseAuthority.VehicleFacts = CaseVehicle(firstUsed: FirstUsedOn) with { VehicleType = vehicleType };
        }

        var session = await harness.LaunchAsync(answerPickerBlank: false);

        Assert.Equal(tree is not null, GlassVehiclePick.AwaitsVehiclePick(session));
        if (tree is null)
        {
            Assert.Equal(0, harness.Mva.Count(TreeFill));
            Assert.Equal(1, harness.Mva.Count(PlaceholderInsert));
            Assert.Equal(PlaceholderVehicleId, session.ProviderVehicleId);
            Assert.Equal(EreId, session.ProviderEstimateId);
            return;
        }

        Assert.Equal(0, harness.Mva.Count(PlaceholderInsert));
        Assert.Equal(7, harness.Mva.Count(TreeFill));
        Assert.Equal(tree == "20" ? 0 : 1, harness.Mva.Count(TreeRowsRoute));
        var count = Assert.Single(harness.Mva.Requests, request => request.Path == "/etg/search-tree");
        Assert.Equal(tree, QueryText(count.Query, "vehicle_type_id"));
        Assert.Equal(tree == "20" ? VanBodyKey : "00010003", QueryText(count.Query, "bodytype_id"));
    }

    [Theory]
    [InlineData("")]
    [InlineData("<div class=\"three_phase_car_info car1\">No type</div>")]
    [InlineData("<div class=\"three_phase_car_info car1\">N/C: 1234X</div>")]
    [InlineData("<div class=\"three_phase_car_info car1\"><!-- N/C: 456 --></div>")]
    [InlineData("<div class=\"three_phase_car_info car1\"><div>N/C: 456</div><div>N/C: 789</div></div>")]
    [InlineData("<div class=\"three_phase_car_info car1\">N/C: 456</div><div class=\"three_phase_car_info car2\">N/C: 789</div>")]
    public async Task AnEmptyUnreadableOrMultipleCandidateAnswerDoesNotOfferAPick(string html)
    {
        var harness = Harness.Create();
        harness.Mva.Set("GET /three-phase-vehicle/get-vehicles", new(HttpStatusCode.OK,
            System.Text.Json.JsonSerializer.Serialize(new { success = true, html })));

        var failed = await harness.LaunchAsync(answerPickerBlank: false);

        Assert.Equal(GlassRepairEstimateSessionState.Failed, failed.State);
        Assert.Equal(GlassFailure.CandidatesNone, failed.FailureCode);
        Assert.Equal(0, harness.Mva.Count(TreeFill));
        Assert.Equal(0, harness.Mva.Count(PlaceholderInsert));
        Assert.Equal(0, harness.Mva.Count("GET /index/create-new-vehicle"));
    }

    [Theory]
    [InlineData("N/C: {code}<br>N/C: {code}")]
    [InlineData("N/C: &nbsp;{code}")]
    [InlineData("N/C: {code} additional text")]
    public async Task AnExistingCandidateMatchStillLaunchesWhenTheStrictMismatchReadWouldNot(string content)
    {
        var harness = Harness.Create();
        var html = "<div class=\"three_phase_car_info car1\">"
            + content.Replace("{code}", NatCode, StringComparison.Ordinal) + "</div>";
        harness.Mva.Set("GET /three-phase-vehicle/get-vehicles", new(HttpStatusCode.OK,
            System.Text.Json.JsonSerializer.Serialize(new { success = true, html })));
        var launched = await harness.LaunchAsync(answerPickerBlank: false);
        Assert.Equal(VehicleId, launched.ProviderVehicleId);
        Assert.Equal(1, harness.Mva.Count("GET /three-phase-vehicle/get-values/vehicle/1/source/vrm/"));
        Assert.Equal(0, harness.Mva.Count(TreeFill));
    }

    [Fact]
    public async Task MismatchLogNamesOnlyTheTwoTypeNumbers()
    {
        var logger = new CapturingLogger();
        var harness = Harness.Create(logger: logger);
        ScriptCandidateMismatch(harness.Mva);
        ScriptTree(harness.Mva);
        harness.CaseAuthority.VehicleFacts = CaseVehicle(firstUsed: FirstUsedOn);
        var waiting = await harness.LaunchAsync(answerPickerBlank: false);
        Assert.True(GlassVehiclePick.AwaitsVehiclePick(waiting));
        Assert.Contains(logger.Messages, message => message.Contains(GlassFailure.CandidatesNone, StringComparison.Ordinal)
            && message.Contains("lookup-type=" + NatCode, StringComparison.Ordinal)
            && message.Contains("candidate-type=" + MotorcycleNatCode, StringComparison.Ordinal));
        Assert.DoesNotContain(logger.Messages, message => message.Contains(Registration, StringComparison.Ordinal));
    }

    [Fact]
    public async Task OneMatchingTypeNumberAmongSeveralStillUsesItsOrdinal()
    {
        var harness = Harness.Create();
        harness.Mva.Set("GET /three-phase-vehicle/get-vehicles", new(HttpStatusCode.OK, $$"""
            {"success":true,"html":"<div class=\"three_phase_car_info car1\">N/C: 777</div><div class=\"three_phase_car_info car2\">N/C: {{NatCode}}</div>"}
            """));

        var launched = await harness.LaunchAsync(answerPickerBlank: false);

        Assert.Equal(VehicleId, launched.ProviderVehicleId);
        Assert.Equal(1, harness.Mva.Count("GET /three-phase-vehicle/get-values/vehicle/2/source/vrm/"));
        Assert.Equal(0, harness.Mva.Count(TreeFill));
    }

    [Theory]
    [InlineData(true, "car")]
    [InlineData(false, "trailer")]
    public async Task AMismatchWithoutAStaffPickerKeepsTheRefusal(bool connector, string type)
    {
        var harness = Harness.Create();
        ScriptCandidateMismatch(harness.Mva);
        harness.CaseAuthority.VehicleFacts = CaseVehicle() with { VehicleType = type };

        var failed = connector
            ? await AutomationStartAsync(harness)
            : await harness.LaunchAsync(answerPickerBlank: false);

        Assert.Equal(GlassRepairEstimateSessionState.Failed, failed.State);
        Assert.Equal(GlassFailure.CandidatesNone, failed.FailureCode);
        Assert.Equal(0, harness.Mva.Count(TreeFill));
        Assert.Equal(0, harness.Mva.Count(PlaceholderInsert));
        Assert.Equal(0, harness.Mva.Count("GET /index/create-new-vehicle"));
    }

    [Theory]
    [InlineData("car", "10")]
    [InlineData(null, "10")]
    [InlineData("van", "20")]
    public async Task ASoleMismatchOffersTheCasesTreeAndBlankWithoutValuingTheCandidate(string? type, string tree)
    {
        var harness = Harness.Create();
        ScriptUnknownPlate(harness.Mva);
        ScriptCandidateMismatch(harness.Mva);
        if (type == "van")
        {
            ScriptVanTree(harness.Mva);
        }
        harness.CaseAuthority.VehicleFacts = type == "van"
            ? VanVehicle()
            : CaseVehicle(firstUsed: FirstUsedOn) with { VehicleType = type };

        var waiting = await harness.LaunchAsync(answerPickerBlank: false);

        Assert.True(GlassVehiclePick.AwaitsVehiclePick(waiting));
        Assert.Null(waiting.ProviderVehicleId);
        Assert.Null(waiting.FailureCode);
        Assert.Equal(7, harness.Mva.Count(TreeFill));
        var count = Assert.Single(harness.Mva.Requests, request => request.Path == "/etg/search-tree");
        Assert.Equal(tree, QueryText(count.Query, "vehicle_type_id"));
        Assert.Equal(0, harness.Mva.Count("GET /three-phase-vehicle/get-values"));
        Assert.Equal(0, harness.Mva.Count(PlaceholderInsert));
        Assert.Equal(0, harness.Mva.Count("GET /index/create-new-vehicle"));

        var blank = await harness.PickAsync(waiting, natCode: null);

        Assert.Equal(PlaceholderVehicleId, blank.ProviderVehicleId);
        Assert.Equal(1, harness.Mva.Count(PlateSearch));
        Assert.Equal(1, harness.Mva.Count(PlaceholderInsert));
        Assert.Empty(harness.Store.Choices);
    }

    [Theory]
    [InlineData("motorcycle")]
    [InlineData("scooter")]
    public async Task TheMotorcyclePickerLeavesTheCandidateUncheckedAndRechecksTheChosenRow(string type)
    {
        var harness = Harness.Create();
        ScriptCandidateMismatch(harness.Mva);
        ScriptMotorcycleTree(harness.Mva);
        ScriptTreeVehicle(harness.Mva, MotorcycleNatCode);
        // No condition was checked on the captured motorcycle valuation.
        harness.Mva.Set(TreeValuation, new(HttpStatusCode.OK, "{\"success\":true,\"html\":\"<div></div>\"}"));
        harness.CaseAuthority.VehicleFacts = new(Registration, type, "2024", "WILLOW", "Fern 125",
            "Petrol", "Scooter", "Automatic stepless", new DateOnly(2024, 3, 11), null);

        var waiting = await harness.LaunchAsync(answerPickerBlank: false);
        Assert.True(GlassVehiclePick.AwaitsVehiclePick(waiting));
        Assert.Equal(5, harness.Mva.Count(TreeFill));
        Assert.Equal(0, harness.Mva.Count("GET /index/create-new-vehicle"));
        var picker = await harness.Gateway.ReadVehiclePickerAsync(harness.Engineer, waiting.Id, null, CancellationToken.None);
        Assert.NotNull(picker);
        Assert.True(picker.CandidateMismatch);
        Assert.Equal(new GlassTreeQuery("30", 2024, 3, MotorcycleMakeKey, MotorcycleModelKey, null, null,
            "00901012", "00901015", null), picker.Query);
        Assert.Equal(5, picker.Rows.Count);
        Assert.Contains(picker.Rows, row => row.NatCode == MotorcycleNatCode);
        Assert.Null(picker.ChosenNatCode);

        var posted = picker.Query with { VehicleType = "10", Doors = "0", BodyType = "00881122", EngineSize = "125" };
        var session = await harness.PickAsync(waiting, MotorcycleNatCode, posted);

        Assert.Equal(TreeVehicleId, session.ProviderVehicleId);
        Assert.Equal(EreId, session.ProviderEstimateId);
        Assert.Equal(1, harness.Mva.Count(PlateSearch));
        Assert.Equal(1, harness.Mva.Count("GET /three-phase-vehicle/get-vehicles/source/vrm/"));
        Assert.Equal(0, harness.Mva.Count(PlaceholderInsert));
        Assert.Equal(1, harness.Mva.Count(TreeCreate + "false"));
        Assert.Equal(1, harness.Mva.Count($"{TreeValuation}{MotorcycleTypeId}/force/1/valdate/0/mileage/{MileageMiles}/"));
        Assert.Equal(new GlassVehicleChoice(Registration, MotorcycleNatCode, MotorcycleTypeId,
            picker.Query with { EngineSize = "125" }), harness.Store.Choices[harness.CaseId].Choice);
        Assert.Equal(3 * 5, harness.Mva.Count(TreeFill));
        Assert.Equal(3, harness.Mva.Count(TreeRowsRoute));
        Assert.All(harness.Mva.Requests.Where(request => request.Path.StartsWith("/etg/", StringComparison.Ordinal)),
            request =>
            {
                Assert.Equal("30", QueryText(request.Query, "vehicle_type_id"));
                Assert.NotEqual("doors", QueryText(request.Query, "field"));
                Assert.NotEqual("bodytype", QueryText(request.Query, "field"));
                Assert.DoesNotContain("doors_id=", request.Query, StringComparison.Ordinal);
                Assert.DoesNotContain("bodytype_id=", request.Query, StringComparison.Ordinal);
            });
    }

    [Fact]
    public async Task TheVanTreeNarrowsBeforeListingAndUseMakesTheSelectedCommercialVehicle()
    {
        var harness = Harness.Create();
        ScriptUnknownPlate(harness.Mva);
        ScriptVanTree(harness.Mva);
        ScriptTreeVehicle(harness.Mva, VanNatCode);
        // Same plate, but the car's kept filters do not belong to the van.
        var car = new GlassVehicleChoice(Registration, TreeNatCode, TreeTypeId, Listed);
        harness.CaseAuthority.VehicleFacts = VanVehicle(car);
        var waiting = await harness.LaunchAsync(answerPickerBlank: false);
        var token = CancellationToken.None;
        Assert.True(GlassVehiclePick.AwaitsVehiclePick(waiting));
        Assert.Equal(1, harness.Mva.Count(PlateSearch));
        Assert.Equal(7, harness.Mva.Count(TreeFill));
        Assert.Equal(0, harness.Mva.Count(TreeRowsRoute));

        var wide = await harness.Gateway.ReadVehiclePickerAsync(harness.Engineer, waiting.Id, null, token);
        Assert.NotNull(wide);
        Assert.Equal(GlassTreeAnswer.TooMany, wide.Answer);
        Assert.Equal(1128L, wide.Count);
        Assert.Empty(wide.Rows);
        Assert.Equal(new GlassTreeQuery("20", 2018, 3, VanMakeKey, VanModelKey, null, null, null, null, null), wide.Query);
        Assert.Equal(GlassPresetSource.Case, wide.VehicleType.Source);
        Assert.Equal("20", Assert.Single(wide.VehicleType.Options).Key);
        Assert.Equal("0.0", wide.EngineSize.Options[0].Key);
        var body = await harness.Gateway.ReadVehiclePickerAsync(harness.Engineer, waiting.Id,
            wide.Query with { BodyType = VanBodyKey }, token);
        Assert.NotNull(body);
        Assert.Equal(399L, body.Count);
        Assert.Equal(GlassTreeAnswer.TooMany, body.Answer);
        Assert.Equal(0, harness.Mva.Count(TreeRowsRoute));

        var doors = await harness.Gateway.ReadVehiclePickerAsync(harness.Engineer, waiting.Id,
            body.Query with { Doors = "5" }, token);
        Assert.NotNull(doors);
        Assert.Equal(293L, doors.Count);
        Assert.Equal(GlassTreeAnswer.TooMany, doors.Answer);
        var manual = await harness.Gateway.ReadVehiclePickerAsync(harness.Engineer, waiting.Id,
            doors.Query with { Fuel = "00900012", Transmission = "00900015" }, token);
        Assert.NotNull(manual);
        Assert.Equal(251L, manual.Count);
        Assert.Equal(GlassTreeAnswer.TooMany, manual.Answer);
        Assert.Equal(0, harness.Mva.Count(TreeRowsRoute));

        var asked = manual.Query with { VehicleType = "10", EngineSize = "2.0" };
        var narrow = await harness.Gateway.ReadVehiclePickerAsync(harness.Engineer, waiting.Id, asked, token);
        Assert.NotNull(narrow);
        Assert.Equal(GlassTreeAnswer.List, narrow.Answer);
        Assert.Equal(249L, narrow.Count);
        Assert.Equal(249, narrow.Rows.Count);
        Assert.Equal(VanNatCode, narrow.Rows[^1].NatCode);
        Assert.Null(narrow.ChosenNatCode);
        var session = await harness.PickAsync(waiting, VanNatCode, asked);

        Assert.Equal(TreeVehicleId, session.ProviderVehicleId);
        Assert.Equal(EreId, session.ProviderEstimateId);
        Assert.Equal(1, harness.Mva.Count(PlateSearch));
        Assert.Equal(0, harness.Mva.Count(PlaceholderInsert));
        Assert.Equal(1, harness.Mva.Count(TreeCreate + TreeCondition));
        Assert.Equal(1, harness.Mva.Count($"{TreeValuation}{VanTypeId}/force/1/valdate/0/mileage/{MileageMiles}/"));
        Assert.Equal(new GlassVehicleChoice(Registration, VanNatCode, VanTypeId, asked with { VehicleType = "20" }),
            harness.Store.Choices[harness.CaseId].Choice);
        // Launch, open, four changes and Use each refresh the seven
        // options and count. Only the final change and Use may read rows.
        Assert.Equal(7 * 7, harness.Mva.Count(TreeFill));
        Assert.Equal(7, harness.Mva.Requests.Count(request => request.Path == "/etg/search-tree"));
        Assert.Equal(2, harness.Mva.Count(TreeRowsRoute));
        Assert.All(harness.Mva.Requests.Where(request => request.Path.StartsWith("/etg/", StringComparison.Ordinal)),
            request =>
            {
                Assert.Equal("20", QueryText(request.Query, "vehicle_type_id"));
                if (request.Path.StartsWith("/etg/search-tree/tree_search_mileage/", StringComparison.Ordinal))
                {
                    Assert.Equal(VanBodyKey, QueryText(request.Query, "bodytype_id"));
                    Assert.Equal("5", QueryText(request.Query, "doors_id"));
                    Assert.Equal("00900012", QueryText(request.Query, "fuel_id"));
                    Assert.Equal("00900015", QueryText(request.Query, "transmission_id"));
                    Assert.Equal("2.0", QueryText(request.Query, "engine_size"));
                }
            });
    }

    [Fact]
    public async Task APickForAnUndoneAuditsSessionIsRefusedBeforeAVehicleIsMade()
    {
        var harness = PickerHarness();
        var waiting = await harness.LaunchAsync(answerPickerBlank: false);
        Assert.True(GlassVehiclePick.AwaitsVehiclePick(waiting));
        harness.CaseAuthority.WorkUndone =
            new GlassRepairEstimateRefusalException(GlassRepairEstimateSessionPolicy.ResumeRefused);

        var refused = await Assert.ThrowsAsync<GlassRepairEstimateRefusalException>(
            () => harness.PickAsync(waiting, natCode: null));

        Assert.Equal(GlassRepairEstimateSessionPolicy.ResumeRefused, refused.Message);
        Assert.Equal(0, harness.Mva.Count("GET /index/create-new-vehicle"));
        Assert.Empty(harness.Store.Choices);
    }

    [Fact]
    public async Task MismatchPickerRereadsTheCaseTypeAndRefusesAnOldScooterRow()
    {
        var harness = Harness.Create();
        ScriptCandidateMismatch(harness.Mva);
        ScriptMotorcycleTree(harness.Mva);
        harness.CaseAuthority.VehicleFacts = new(Registration, "scooter", "2024", "WILLOW", "Fern 125",
            "Petrol", "Scooter", "Automatic stepless", new DateOnly(2024, 3, 11), null);
        var waiting = await harness.LaunchAsync(answerPickerBlank: false);
        Assert.True(GlassVehiclePick.AwaitsVehiclePick(waiting));
        Assert.Equal("30", QueryText(Assert.Single(harness.Mva.Requests,
            request => request.Path == "/etg/search-tree").Query, "vehicle_type_id"));

        harness.CaseAuthority.VehicleFacts = CaseVehicle(firstUsed: FirstUsedOn);
        ScriptTree(harness.Mva);
        var picker = await harness.Gateway.ReadVehiclePickerAsync(harness.Engineer, waiting.Id, Listed, CancellationToken.None);
        Assert.NotNull(picker);
        Assert.Equal("10", picker.Query.VehicleType);
        Assert.DoesNotContain(picker.Rows, row => row.NatCode == MotorcycleNatCode);
        var step = await harness.Gateway.PrepareVehiclePickAsync(
            new GlassVehiclePickRequest(harness.Engineer, waiting.Id, waiting.Version,
                Listed with { VehicleType = "30" }, MotorcycleNatCode), CancellationToken.None);
        Assert.Equal(GlassRepairEstimateContinuation.None, step.Continuation);
        Assert.Equal(0, harness.Mva.Count("GET /index/create-new-vehicle"));
        Assert.Empty(harness.Store.Choices);
    }

    [Fact]
    public async Task AMotorcycleMismatchWithModelAtAnyOpensThePickerWithoutBlankEngineOption()
    {
        var harness = Harness.Create();
        ScriptCandidateMismatch(harness.Mva);
        ScriptMotorcycleTree(harness.Mva);
        harness.Mva.Respond(TreeFill, request => new(HttpStatusCode.OK, QueryText(request.Query, "field") switch
        {
            "make" => "{\"8123\":\"Willow\"}",
            "model" => "{\"8754\":\"Fern\"}",
            "fuel" => "{\"00901012\":\"Petrol\"}",
            "transmission" => "{\"00901015\":\"Automatic stepless\"}",
            "engine_size" => string.IsNullOrEmpty(QueryText(request.Query, "model_id"))
                ? "{\"\":\"\",\"125\":\"125\",\"155\":\"155\",\"300\":\"300\"}"
                : "{\"125\":\"125\",\"155\":\"155\",\"300\":\"300\"}",
            _ => "[]"
        }));
        harness.Mva.Respond(TreeCount, request => new(HttpStatusCode.OK,
            string.IsNullOrEmpty(QueryText(request.Query, "model_id")) ? TreeNoCount : "5"));
        harness.CaseAuthority.VehicleFacts = new(Registration, "motorcycle", "2024", "WILLOW", "Unlisted 125",
            "Petrol", "Scooter", "Automatic stepless", new DateOnly(2024, 3, 11), null);

        var waiting = await harness.LaunchAsync(answerPickerBlank: false);

        Assert.True(GlassVehiclePick.AwaitsVehiclePick(waiting));
        Assert.Null(waiting.FailureCode);
        var picker = await harness.Gateway.ReadVehiclePickerAsync(harness.Engineer, waiting.Id, null, CancellationToken.None);
        Assert.NotNull(picker);
        Assert.True(picker.CandidateMismatch);
        Assert.Equal("30", picker.Query.VehicleType);
        Assert.Equal(MotorcycleMakeKey, picker.Query.Make);
        Assert.Null(picker.Query.Model);
        Assert.Equal(MotorcycleEngineSizes, picker.EngineSize.Options);
        Assert.DoesNotContain(picker.EngineSize.Options, option =>
            string.IsNullOrWhiteSpace(option.Key) || string.IsNullOrWhiteSpace(option.Label));
    }

    [Fact]
    public async Task AnOpenPickerCannotUseTheOldTreeAfterTheCaseChangesToAnUnsupportedType()
    {
        var harness = PickerHarness();
        var waiting = await harness.LaunchAsync(answerPickerBlank: false);
        var requests = harness.Mva.Requests.Count;
        harness.CaseAuthority.VehicleFacts = CaseVehicle() with { VehicleType = "trailer" };

        var picker = await harness.Gateway.ReadVehiclePickerAsync(harness.Engineer, waiting.Id, null, CancellationToken.None);

        Assert.Null(picker);
        Assert.Equal(requests, harness.Mva.Requests.Count);
        var stored = (await harness.Store.GetAsync(waiting.Id, CancellationToken.None))!.Session;
        Assert.Equal(GlassRepairEstimateSessionState.Failed, stored.State);
        Assert.Equal(GlassFailure.TreeRequest, stored.FailureCode);
    }

    /// <summary>Operator, 10 December 2026 (K): a tree Glass's will not answer fails the launch and frees the account.</summary>
    [Fact]
    public async Task ATreeGlassWillNotAnswerFailsTheLaunchAndFreesTheAccount()
    {
        var harness = PickerHarness();
        harness.Mva.Respond(TreeFill, _ => new(HttpStatusCode.InternalServerError, string.Empty));

        var session = await harness.LaunchAsync(answerPickerBlank: false);

        Assert.Equal(GlassRepairEstimateSessionState.Failed, session.State);
        Assert.Equal(GlassFailure.TreeRequest, session.FailureCode);
        Assert.Equal(0, harness.Mva.Count(PlaceholderInsert));
        Assert.Null(await harness.Store.FindLiveForAccountAsync(session.NormalizedExternalAccountKey, CancellationToken.None));
    }

    /// <summary>
    /// The picker starts from the Case: plate year and month from the lookup's
    /// first-use date, make ignoring case, the longest Glass's model that
    /// starts the Case's at a word break, and fuel and body type in Glass's
    /// own words. Transmission is left at Any when the Case's word is not
    /// Glass's, and engine is never preset. Every filter is sent by the name
    /// Glass's narrows by.
    /// </summary>
    [Fact]
    public async Task ThePickerStartsFromTheCaseAndAsksGlassWithEveryFilter()
    {
        var harness = PickerHarness();
        var session = await harness.LaunchAsync(answerPickerBlank: false);
        var requestsBefore = harness.Mva.Requests.Count;

        var picker = await harness.Gateway.ReadVehiclePickerAsync(harness.Engineer, session.Id, null, CancellationToken.None);

        Assert.NotNull(picker);
        Assert.Equal(new GlassTreeQuery(
            GlassVehiclePick.CarVehicleType, 2009, 6, TreeMakeKey, TreeModelKey, "00010003", null, "00100001", null, null),
            picker.Query);
        Assert.Equal(GlassPresetSource.Case, picker.VehicleType.Source);
        Assert.Equal(GlassPresetSource.Lookup, picker.PlateYear.Source);
        Assert.Equal(GlassPresetSource.Lookup, picker.PlateMonth.Source);
        Assert.Equal(GlassPresetSource.Case, picker.Make.Source);
        Assert.Equal(GlassPresetSource.Case, picker.Model.Source);
        Assert.Equal(GlassPresetSource.Case, picker.BodyType.Source);
        Assert.Equal(GlassPresetSource.Case, picker.Fuel.Source);
        Assert.Equal(GlassPresetSource.None, picker.Transmission.Source);
        Assert.Null(picker.EngineSize.Value);
        Assert.Equal(GlassTreeAnswer.List, picker.Answer);
        Assert.Equal(2, picker.Rows.Count);
        Assert.Null(picker.ChosenNatCode);
        Assert.Equal(session.Version, picker.SessionVersion);

        var count = harness.Mva.Requests.Skip(requestsBefore).Last(request => request.Path == "/etg/search-tree");
        Assert.Equal("count", QueryText(count.Query, "mode"));
        Assert.Equal("00010003", QueryText(count.Query, GlassMvaClient.TreeParameter.BodyType));
        Assert.Equal("00100001", QueryText(count.Query, GlassMvaClient.TreeParameter.Fuel));
        Assert.Equal(TreeModelKey, QueryText(count.Query, "model_id"));
        Assert.Equal("6", QueryText(count.Query, "tree_search_plate_month"));
        Assert.DoesNotContain("&fuel=", count.Query, StringComparison.Ordinal);
        // A read writes nothing.
        Assert.Equal(session.Version, harness.Store.Material(session.Id).Session.Version);
    }

    /// <summary>
    /// Without a first-use date the year is the Case's Year and the month is
    /// the Engineer's: the picker asks for it and counts nothing.
    /// </summary>
    [Fact]
    public async Task WithoutAFirstUseDateThePickerAsksForThePlateMonth()
    {
        var harness = Harness.Create();
        ScriptUnknownPlate(harness.Mva);
        harness.CaseAuthority.VehicleFacts = CaseVehicle(firstUsed: null);
        var session = await harness.LaunchAsync(answerPickerBlank: false);
        var counted = harness.Mva.Requests.Count(request => request.Path == "/etg/search-tree");

        var picker = await harness.Gateway.ReadVehiclePickerAsync(harness.Engineer, session.Id, null, CancellationToken.None);

        Assert.NotNull(picker);
        Assert.Equal(GlassTreeAnswer.MonthNeeded, picker.Answer);
        Assert.Equal(2009, picker.Query.PlateYear);
        Assert.Equal(GlassPresetSource.Case, picker.PlateYear.Source);
        Assert.Null(picker.Query.PlateMonth);
        Assert.Empty(picker.Rows);
        Assert.Equal(counted, harness.Mva.Requests.Count(request => request.Path == "/etg/search-tree"));
    }

    /// <summary>
    /// Plate years run from 1999, where Glass's tree starts answering, to the
    /// current year by the gateway's clock (lead's ruling, 10 December 2026);
    /// a first-use year outside them leaves the year, and so the list, unset.
    /// </summary>
    [Theory]
    [InlineData(1998, false)]
    [InlineData(1999, true)]
    [InlineData(2032, false)]
    public async Task PlateYearsRunFrom1999ToTheCurrentYear(int firstUsedYear, bool kept)
    {
        var harness = PickerHarness(firstUsed: new DateOnly(firstUsedYear, 6, 15));
        var session = await harness.LaunchAsync(answerPickerBlank: false);

        var picker = await harness.Gateway.ReadVehiclePickerAsync(harness.Engineer, session.Id, null, CancellationToken.None);

        Assert.NotNull(picker);
        var current = harness.Clock.GetUtcNow().Year;
        Assert.Equal(
            Enumerable.Range(1999, current - 1999 + 1).Select(year => year.ToString(System.Globalization.CultureInfo.InvariantCulture)).OrderDescending(),
            picker.PlateYear.Options.Select(option => option.Key));
        Assert.Equal(kept ? firstUsedYear : (int?)null, picker.Query.PlateYear);
        Assert.Equal(kept ? GlassTreeAnswer.List : GlassTreeAnswer.YearNeeded, picker.Answer);
    }

    public static TheoryData<long, GlassTreeAnswer> TreeCounts() => new()
    {
        { 0, GlassTreeAnswer.None },
        { 200, GlassTreeAnswer.List },
        { 201, GlassTreeAnswer.TooMany },
    };

    /// <summary>
    /// No count when nothing matches (Glass's answers its page-context object),
    /// a list up to 200, and "narrow" above it while filters have choices left.
    /// </summary>
    [Theory]
    [MemberData(nameof(TreeCounts))]
    public async Task TheCountDecidesWhetherRowsAreListed(long count, GlassTreeAnswer expected)
    {
        var harness = PickerHarness();
        var session = await harness.LaunchAsync(answerPickerBlank: false);
        ScriptTree(harness.Mva, count);
        var rowsBefore = harness.Mva.Count(TreeRowsRoute);

        var picker = await harness.Gateway.ReadVehiclePickerAsync(harness.Engineer, session.Id, Listed, CancellationToken.None);

        Assert.NotNull(picker);
        Assert.Equal(expected, picker.Answer);
        Assert.Equal(count == 0 ? (long?)null : count, picker.Count);
        Assert.Equal(expected == GlassTreeAnswer.List ? rowsBefore + 1 : rowsBefore, harness.Mva.Count(TreeRowsRoute));
    }

    /// <summary>
    /// A sign-in page where the count should be is not "no vehicle": Glass's
    /// own session ended, so the picker signs in again, in memory, and reads
    /// once more; a second unreadable count fails the session as any tree read
    /// Glass's will not answer does.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ASignInPageAtTheCountSignsInAgainAndNeverReadsAsNoVehicle(bool twice)
    {
        var harness = PickerHarness();
        var waiting = await harness.LaunchAsync(answerPickerBlank: false);
        const string SignInPage = "<html><body><form action=\"/login/index\"></form></body></html>";
        harness.Mva.Enqueue(TreeCount, new Reply(HttpStatusCode.OK, SignInPage));
        if (twice)
        {
            harness.Mva.Enqueue(TreeCount, new Reply(HttpStatusCode.OK, SignInPage));
        }
        var signedIn = harness.Mva.Count("POST /login/index");

        var picker = await harness.Gateway.ReadVehiclePickerAsync(harness.Engineer, waiting.Id, Listed, CancellationToken.None);

        Assert.Equal(signedIn + 1, harness.Mva.Count("POST /login/index"));
        var stored = harness.Store.Material(waiting.Id).Session;
        if (twice)
        {
            Assert.Null(picker);
            Assert.Equal(GlassRepairEstimateSessionState.Failed, stored.State);
            Assert.Equal(GlassFailure.TreeRequest, stored.FailureCode);
        }
        else
        {
            Assert.NotNull(picker);
            Assert.Equal(GlassTreeAnswer.List, picker.Answer);
            Assert.Equal(2, picker.Rows.Count);
            // A read that succeeds writes nothing, not even the new sign-in.
            Assert.Equal(waiting.Version, stored.Version);
        }
    }

    /// <summary>
    /// Glass's counts and lists only with a make and a model, so with either
    /// at Any the picker asks for neither and says to narrow the choices, as
    /// the approved mockup draws Model at Any.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task WithMakeOrModelAtAnyThePickerAsksNoCount(bool makeToo)
    {
        var harness = PickerHarness();
        var session = await harness.LaunchAsync(answerPickerBlank: false);
        var counted = harness.Mva.Requests.Count(request => request.Path == "/etg/search-tree");
        var listed = harness.Mva.Count(TreeRowsRoute);
        var asked = makeToo ? Listed with { Make = null, Model = null } : Listed with { Model = null };

        var picker = await harness.Gateway.ReadVehiclePickerAsync(harness.Engineer, session.Id, asked, CancellationToken.None);

        Assert.NotNull(picker);
        Assert.Equal(GlassTreeAnswer.TooMany, picker.Answer);
        Assert.Null(picker.Count);
        Assert.Empty(picker.Rows);
        Assert.Equal(counted, harness.Mva.Requests.Count(request => request.Path == "/etg/search-tree"));
        Assert.Equal(listed, harness.Mva.Count(TreeRowsRoute));
    }

    /// <summary>A make Glass's does not know answers its models as an empty array: no models, Model at Any.</summary>
    [Fact]
    public async Task AMakeWithNoModelsLeavesModelAtAny()
    {
        var harness = PickerHarness();
        var session = await harness.LaunchAsync(answerPickerBlank: false);
        harness.Mva.Respond(TreeFill, request => new(
            HttpStatusCode.OK,
            QueryText(request.Query, "field") == "model" ? "[]" : TreeOptions(QueryText(request.Query, "field"))));

        var picker = await harness.Gateway.ReadVehiclePickerAsync(harness.Engineer, session.Id, null, CancellationToken.None);

        Assert.NotNull(picker);
        Assert.Empty(picker.Model.Options);
        Assert.Null(picker.Query.Model);
        Assert.Equal(TreeMakeKey, picker.Query.Make);
        Assert.Equal(GlassTreeAnswer.TooMany, picker.Answer);
    }

    /// <summary>
    /// The kept vehicle is chosen when the list holds it and the Case still
    /// records the plate it was chosen for; after a plate change the picker
    /// starts from the Case's facts with nothing chosen.
    /// </summary>
    [Theory]
    [InlineData(Registration, true)]
    [InlineData("ab12 cde", true)]
    [InlineData("XY99ZZZ", false)]
    public async Task TheKeptVehicleIsChosenOnlyForTheSamePlate(string keptFor, bool chosen)
    {
        var harness = PickerHarness();
        var kept = new GlassVehicleChoice(keptFor, TreeOtherNatCode, TreeOtherTypeId, Listed);
        harness.CaseAuthority.VehicleFacts = CaseVehicle(kept, FirstUsedOn);
        var session = await harness.LaunchAsync(answerPickerBlank: false);

        var picker = await harness.Gateway.ReadVehiclePickerAsync(harness.Engineer, session.Id, null, CancellationToken.None);

        Assert.NotNull(picker);
        Assert.Equal(chosen ? TreeOtherNatCode : null, picker.ChosenNatCode);
        Assert.Equal(chosen ? null : "00010003", picker.Query.BodyType);
    }

    /// <summary>
    /// Use this vehicle: the row is read again from Glass's, the vehicle is
    /// made from its type id at the Case's mileage with the condition Glass's
    /// marked, proved by the placeholder rule under the row's type number,
    /// selected and started. The Case keeps the choice.
    /// </summary>
    [Fact]
    public async Task UseMakesTheChosenVehicleAtTheCaseMileageAndOpensTheEstimator()
    {
        var logger = new CapturingLogger();
        var harness = PickerHarness(logger);
        var waiting = await harness.LaunchAsync(answerPickerBlank: false);
        var searched = harness.Mva.Count(PlateSearch);

        var session = await harness.PickAsync(waiting, TreeNatCode, Listed);

        Assert.Equal(GlassRepairEstimateSessionState.Active, session.State);
        Assert.False(GlassVehiclePick.AwaitsVehiclePick(session));
        Assert.Equal(TreeVehicleId, session.ProviderVehicleId);
        Assert.Equal(EreId, session.ProviderEstimateId);
        var valuation = Assert.Single(harness.Mva.Requests, request => request.Path.StartsWith("/three-phase-vehicle/get-vehicles/source//value/", StringComparison.Ordinal));
        Assert.Equal(
            $"/three-phase-vehicle/get-vehicles/source//value/{TreeTypeId}/force/1/valdate/0/mileage/{MileageMiles}/postcode/",
            valuation.Path);
        Assert.Equal(1, harness.Mva.Count(TreeValues + "/condition/" + TreeCondition));
        Assert.Equal(1, harness.Mva.Count(TreeCreate + TreeCondition));
        Assert.Equal(0, harness.Mva.Count(PlaceholderInsert));
        Assert.Equal(1, harness.Mva.Count("GET /index/update-vehicle-select/grid/stocklistGrid/id/" + TreeVehicleId + "/select/true"));
        Assert.Equal(1, harness.Mva.Count("POST /ere/start-ere"));
        // The plate is never searched again.
        Assert.Equal(searched, harness.Mva.Count(PlateSearch));

        var state = await harness.ProviderStateAsync(session.Id);
        Assert.True(state.GetProperty("placeholder").GetBoolean());
        Assert.Equal(TreeNatCode, state.GetProperty("natCode").GetString());
        Assert.False(state.GetProperty("awaitingPick").GetBoolean());
        var (choice, chosenBy) = harness.Store.Choices[harness.CaseId];
        Assert.Equal(new GlassVehicleChoice(Registration, TreeNatCode, TreeTypeId, Listed), choice);
        Assert.Equal(harness.EngineerId, chosenBy);
        Assert.Contains(logger.Messages, message =>
            message.Contains("continues on the chosen vehicle " + TreeNatCode, StringComparison.Ordinal));
    }

    /// <summary>Open on a blank vehicle inserts a placeholder as before the picker, and keeps no choice.</summary>
    [Fact]
    public async Task BlankInsertsAPlaceholderAndKeepsNoChoice()
    {
        var harness = Harness.Create();
        ScriptUnknownPlate(harness.Mva);
        var waiting = await harness.LaunchAsync(answerPickerBlank: false);

        var session = await harness.PickAsync(waiting, natCode: null);

        Assert.Equal(GlassRepairEstimateSessionState.Active, session.State);
        Assert.Equal(PlaceholderVehicleId, session.ProviderVehicleId);
        Assert.Equal(1, harness.Mva.Count(PlaceholderInsert));
        Assert.Equal(0, harness.Mva.Count("GET /index/create-new-vehicle"));
        Assert.Empty(harness.Store.Choices);
    }

    public static TheoryData<string, long> PicksGlassDoesNotList() => new()
    {
        { "a-type-number-not-listed", 2 },
        { "more-than-pegasus-lists", 201 },
        { "no-vehicle-matches", 0 },
    };

    /// <summary>
    /// The row is Glass's, not the page's: a type number the tree does not
    /// list for the pick's filters claims nothing and the session still waits.
    /// </summary>
    [Theory]
    [MemberData(nameof(PicksGlassDoesNotList))]
    public async Task APickGlassDoesNotListClaimsNothingAndTheSessionStillWaits(string name, long count)
    {
        Assert.NotEmpty(name);
        var harness = PickerHarness();
        var waiting = await harness.LaunchAsync(answerPickerBlank: false);
        ScriptTree(harness.Mva, count);

        var step = await harness.Gateway.PrepareVehiclePickAsync(
            new GlassVehiclePickRequest(harness.Engineer, waiting.Id, waiting.Version, Listed, count == 2 ? "999999999" : TreeNatCode),
            CancellationToken.None);

        Assert.Equal(GlassRepairEstimateContinuation.None, step.Continuation);
        var stored = harness.Store.Material(waiting.Id).Session;
        Assert.Equal(waiting.Version, stored.Version);
        Assert.True(GlassVehiclePick.AwaitsVehiclePick(stored));
        Assert.Empty(harness.Store.Choices);
        Assert.Equal(0, harness.Mva.Count("GET /index/create-new-vehicle"));
    }

    public static TheoryData<string, bool> LostAuthority() => new()
    {
        { "case-moved-on-use", false },
        { "case-moved-on-blank", true },
        { "lease-taken-over-use", false },
        { "lease-lapsed-blank", true },
    };

    /// <summary>
    /// A pick proves the Case version and lease the session recorded before
    /// Glass's is asked or anything is claimed (design, round v65): a picker
    /// left open after the Case moved on, or after its lease lapsed or was taken
    /// over, keeps nothing, claims nothing and makes nothing, and the session
    /// still waits for the next press.
    /// </summary>
    [Theory]
    [MemberData(nameof(LostAuthority))]
    public async Task APickWithoutTheRecordedAuthorityMakesNothing(string name, bool blank)
    {
        var harness = PickerHarness();
        var waiting = await harness.LaunchAsync(answerPickerBlank: false);
        var treeReads = harness.Mva.Requests.Count;
        harness.CaseAuthority.Proofs.Clear();
        Exception refusal = name switch
        {
            "case-moved-on-use" or "case-moved-on-blank" =>
                new Pegasus.Core.Workflow.CaseVersionConflictException(harness.CaseId, Harness.CaseVersion, Harness.CaseVersion + 1),
            "lease-taken-over-use" => new Pegasus.Core.Workflow.CaseEditLeaseConflictException(harness.CaseId, Harness.CaseVersion),
            _ => new Pegasus.Core.Workflow.CaseEditLeaseExpiredException(harness.CaseId, Harness.CaseVersion),
        };
        harness.CaseAuthority.Refusal = refusal;

        var thrown = await Assert.ThrowsAnyAsync<Exception>(() => harness.Gateway.PrepareVehiclePickAsync(
            new GlassVehiclePickRequest(harness.Engineer, waiting.Id, waiting.Version, Listed, blank ? null : TreeNatCode),
            CancellationToken.None));

        Assert.Same(refusal, thrown);
        Assert.Equal((Harness.CaseVersion, Harness.LeaseToken), Assert.Single(harness.CaseAuthority.Proofs));
        Assert.Equal(treeReads, harness.Mva.Requests.Count);
        var stored = harness.Store.Material(waiting.Id).Session;
        Assert.Equal(waiting.Version, stored.Version);
        Assert.True(GlassVehiclePick.AwaitsVehiclePick(stored));
        Assert.Empty(harness.Store.Choices);
        Assert.Equal(0, harness.Mva.Count("GET /index/create-new-vehicle"));
        Assert.Equal(0, harness.Mva.Count(PlaceholderInsert));
    }

    /// <summary>A second answer to the same picker (a double submit, or Blank racing Use) makes nothing.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ASecondAnswerToThePickerMakesNothing(bool candidateMismatch)
    {
        var harness = PickerHarness();
        if (candidateMismatch)
        {
            ScriptCandidateMismatch(harness.Mva);
        }
        var waiting = await harness.LaunchAsync(answerPickerBlank: false);
        var picked = await harness.PickAsync(waiting, TreeNatCode, Listed);
        Assert.Equal(TreeVehicleId, picked.ProviderVehicleId);
        Assert.Equal(TreeNatCode, harness.Store.Choices[harness.CaseId].Choice.NatCode);

        await Assert.ThrowsAsync<GlassRepairEstimateSessionConflictException>(() =>
            harness.PickAsync(waiting, natCode: null));

        Assert.Equal(1, harness.Mva.Count(TreeCreate));
        Assert.Equal(0, harness.Mva.Count(PlaceholderInsert));
    }

    /// <summary>
    /// The create changes the account, so a lost answer is Unknown and a later
    /// press never sends a second create.
    /// </summary>
    [Fact]
    public async Task ALostCreateIsUnknownAndNeverSentAgain()
    {
        var harness = PickerHarness();
        harness.Mva.Set(TreeCreate, new(HttpStatusCode.InternalServerError, string.Empty));
        var waiting = await harness.LaunchAsync(answerPickerBlank: false);

        var session = await harness.PickAsync(waiting, TreeNatCode, Listed);

        Assert.Equal(GlassRepairEstimateSessionState.Unknown, session.State);
        Assert.Equal(GlassFailure.VehicleRequest, session.FailureCode);
        var resumed = await harness.ResumeAsync(
            new(harness.Engineer, session.Id, session.Version, Harness.CaseVersion, Harness.LeaseToken));
        Assert.Equal(GlassRepairEstimateSessionState.Unknown, resumed.State);
        Assert.Equal(1, harness.Mva.Count(TreeCreate));
    }

    /// <summary>
    /// A host that stopped after the pick but before the create leaves the
    /// session Prepared: the next press continues as a launch and makes the
    /// chosen vehicle once.
    /// </summary>
    [Fact]
    public async Task APickTheHostStoppedBeforeTheCreateContinuesOnTheNextPress()
    {
        var harness = PickerHarness();
        var waiting = await harness.LaunchAsync(answerPickerBlank: false);
        var picked = await harness.Gateway.PrepareVehiclePickAsync(
            new GlassVehiclePickRequest(harness.Engineer, waiting.Id, waiting.Version, Listed, TreeNatCode),
            CancellationToken.None);
        Assert.Equal(GlassRepairEstimateSessionState.Prepared, picked.Session.State);
        Assert.Equal(GlassRepairEstimateContinuation.Launch, picked.Continuation);

        var resumed = await harness.ResumeAsync(
            new(harness.Engineer, picked.Session.Id, picked.Session.Version, Harness.CaseVersion, Harness.LeaseToken));

        Assert.Equal(GlassRepairEstimateSessionState.Active, resumed.State);
        Assert.Equal(TreeVehicleId, resumed.ProviderVehicleId);
        Assert.Equal(1, harness.Mva.Count(TreeCreate));
    }

    /// <summary>
    /// A build's pick the host stopped before the create resumes as a launch,
    /// as any Prepared build does: the build is marked interrupted and not
    /// taken up again, the chosen vehicle is made once, and the Engineer gets
    /// the empty estimate a launch gives with nothing posted to it.
    /// </summary>
    [Fact]
    public async Task ABuildsPickTheHostStoppedBeforeTheCreateResumesAsALaunch()
    {
        var harness = PickerHarness();
        var waiting = await harness.BuildAsync(Outside(OutsideLine(1, "specialist_fixed", Charge, price: 176.96m)));
        var picked = await harness.Gateway.PrepareVehiclePickAsync(
            new GlassVehiclePickRequest(harness.Engineer, waiting.Id, waiting.Version, Listed, TreeNatCode),
            CancellationToken.None);
        Assert.Equal(GlassRepairEstimateContinuation.Build, picked.Continuation);

        var resumed = await harness.ResumeAsync(
            new(harness.Engineer, picked.Session.Id, picked.Session.Version, Harness.CaseVersion, Harness.LeaseToken));

        Assert.Equal(GlassRepairEstimateSessionState.Active, resumed.State);
        Assert.Equal(TreeVehicleId, resumed.ProviderVehicleId);
        Assert.Equal(1, harness.Mva.Count(TreeCreate));
        Assert.Equal(GlassEstimateBuildPolicy.InterruptedCode, resumed.Build!.StoppedAt);
        Assert.Equal(0, harness.Mva.Count("GET /ere/aco/part.php"));
    }

    /// <summary>
    /// A press, or a continued launch, while the picker waits changes nothing
    /// at Glass's: the session is not uncertain and goes back to the picker.
    /// </summary>
    [Fact]
    public async Task APressWhileThePickerWaitsGoesBackToIt()
    {
        var harness = PickerHarness();
        var waiting = await harness.LaunchAsync(answerPickerBlank: false);
        var requests = harness.Mva.Requests.Count;

        var step = await harness.Gateway.PrepareResumeAsync(
            new(harness.Engineer, waiting.Id, waiting.Version, Harness.CaseVersion, Harness.LeaseToken),
            CancellationToken.None);
        var continued = await harness.Gateway.ContinueLaunchAsync(new(harness.Engineer, waiting.Id), CancellationToken.None);

        Assert.Equal(GlassRepairEstimateContinuation.None, step.Continuation);
        Assert.Equal(GlassRepairEstimateSessionState.Active, step.Session.State);
        Assert.True(GlassVehiclePick.AwaitsVehiclePick(step.Session));
        Assert.Equal(step.Session.Version, continued.Version);
        Assert.Equal(requests, harness.Mva.Requests.Count);
        Assert.True((await harness.ProviderStateAsync(waiting.Id)).GetProperty("awaitingPick").GetBoolean());
    }

    /// <summary>A return delivered to a session that has started no estimate is refused and changes nothing.</summary>
    [Fact]
    public async Task AReturnToASessionWaitingForItsVehicleIsRefused()
    {
        var harness = PickerHarness();
        var waiting = await harness.LaunchAsync(answerPickerBlank: false);
        var state = await harness.ProviderStateAsync(waiting.Id);
        var correlation = new Uri(state.GetProperty("pegasusCallback").GetString()!).Segments[^1];

        var refused = await Assert.ThrowsAsync<GlassRepairEstimateSessionConflictException>(() =>
            harness.Gateway.AcceptCallbackAsync(
                new GlassRepairEstimateCallback(harness.Engineer, waiting.Id, waiting.Version, correlation, SavedQuery),
                CancellationToken.None));

        Assert.Equal(GlassRepairEstimateSessionConflict.Callback, refused.Conflict);
        Assert.Equal(waiting.Version, harness.Store.Material(waiting.Id).Session.Version);
    }

    /// <summary>
    /// A filter change whose tree read fails settles the session Failed and
    /// frees the account, but only while it still waits at the version read: a
    /// read racing an accepted pick writes nothing.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AFailedFilterReadFailsTheSessionOnlyWhileItStillWaits(bool pickedMeanwhile)
    {
        Harness? harness = null;
        GlassRepairEstimateSession? waiting = null;
        var meanwhile = new MeanwhileProvider(TreeFill["GET ".Length..], async () =>
        {
            if (pickedMeanwhile)
            {
                // Another request's Blank lands while this read is at Glass's.
                await harness!.Gateway.PrepareVehiclePickAsync(
                    new GlassVehiclePickRequest(harness.Engineer, waiting!.Id, waiting.Version, Listed, null),
                    CancellationToken.None);
            }
        });
        harness = Harness.Create(transport: inner => meanwhile.Over(inner));
        ScriptUnknownPlate(harness.Mva);
        harness.CaseAuthority.VehicleFacts = CaseVehicle(firstUsed: FirstUsedOn);
        waiting = await harness.LaunchAsync(answerPickerBlank: false);
        harness.Mva.Respond(TreeFill, _ => new(HttpStatusCode.InternalServerError, string.Empty));
        meanwhile.Armed = true;

        var picker = await harness.Gateway.ReadVehiclePickerAsync(harness.Engineer, waiting.Id, Listed, CancellationToken.None);

        Assert.Null(picker);
        var stored = harness.Store.Material(waiting.Id).Session;
        if (pickedMeanwhile)
        {
            Assert.Equal(GlassRepairEstimateSessionState.Prepared, stored.State);
            Assert.Null(stored.FailureCode);
        }
        else
        {
            Assert.Equal(GlassRepairEstimateSessionState.Failed, stored.State);
            Assert.Equal(GlassFailure.TreeRequest, stored.FailureCode);
        }
    }

    /// <summary>Runs another request's work once, while the first armed request to the path is at Glass's.</summary>
    private sealed class MeanwhileProvider(string path, Func<Task> meanwhile)
    {
        private readonly string path = path;
        private readonly Func<Task> meanwhile = meanwhile;
        private bool ran;

        public bool Armed { get; set; }

        public HttpMessageHandler Over(HttpMessageHandler inner) => new Handler(inner, this);

        private sealed class Handler(HttpMessageHandler inner, MeanwhileProvider owner) : DelegatingHandler(inner)
        {
            protected override async Task<HttpResponseMessage> SendAsync(
                HttpRequestMessage request, CancellationToken cancellationToken)
            {
                if (owner.Armed && !owner.ran
                    && request.RequestUri!.AbsolutePath.StartsWith(owner.path, StringComparison.Ordinal))
                {
                    owner.ran = true;
                    await owner.meanwhile();
                }
                return await base.SendAsync(request, cancellationToken);
            }
        }
    }

    /// <summary>
    /// Import and open on either route to the picker: the build waits for
    /// the vehicle without being marked interrupted, posts nothing before the
    /// estimate starts, and the pick continues it as a build.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ABuildWaitsForItsVehicleAndThePickContinuesItAsABuild(bool candidateMismatch)
    {
        var harness = PickerHarness();
        if (candidateMismatch)
        {
            ScriptCandidateMismatch(harness.Mva);
        }
        var outside = Outside(
            OutsideLine(1, "specialist_fixed", "Valet", price: 40m),
            OutsideLine(2, "specialist_fixed", Charge, price: 176.96m));

        var waiting = await harness.BuildAsync(outside);

        Assert.True(GlassVehiclePick.AwaitsVehiclePick(waiting));
        Assert.True(waiting.Build is { Running: true, StoppedAt: null });
        Assert.Equal(0, harness.Mva.Count("POST /ere/start-ere"));
        var continued = await harness.Gateway.ContinueLaunchAsync(new(harness.Engineer, waiting.Id), CancellationToken.None);
        Assert.True(continued.Build is { Running: true, StoppedAt: null });

        var step = await harness.Gateway.PrepareVehiclePickAsync(
            new GlassVehiclePickRequest(harness.Engineer, waiting.Id, waiting.Version, Listed, TreeNatCode),
            CancellationToken.None);

        Assert.Equal(GlassRepairEstimateContinuation.Build, step.Continuation);
        Assert.Equal(GlassRepairEstimateSessionState.Prepared, step.Session.State);
        Assert.Equal(0, harness.Mva.Count("GET /ere/aco/part.php"));

        // The build's own work then makes the chosen vehicle, starts the
        // estimate on it and builds the lines there, as after any launch.
        var built = await harness.ContinueAsync(harness.Engineer, step, CancellationToken.None);

        Assert.Equal(1, harness.Mva.Count(TreeCreate));
        Assert.Equal(TreeVehicleId, built.ProviderVehicleId);
        var started = harness.Mva.Requests.FindIndex(request => request.Path == "/ere/start-ere");
        var firstAct = harness.Mva.Requests.FindIndex(request => request.Path == "/ere/aco/part.php");
        Assert.True(started >= 0 && firstAct > started, "Nothing is posted before the estimate starts.");
        Assert.Equal(GlassEstimateBuildOutcome.LeftOff, built.Build!.Acts[0].Outcome);
        Assert.Equal(GlassEstimateBuildPolicy.NoRowCode, built.Build.Acts[0].ReasonCode);
        Assert.Equal(GlassEstimateBuildOutcome.Added, built.Build.Acts[1].Outcome);
    }

    /// <summary>
    /// The return of a vehicle made from the picker is checked as a blank
    /// vehicle's (lead's ruling, 10 December 2026): no plate or the Case's,
    /// mileage 0 or the Case's, and the type number recorded, not compared,
    /// so a wrong trim is corrected inside the estimator.
    /// </summary>
    [Theory]
    [InlineData("", "0", "987654321")]
    [InlineData(Registration, "33000", TreeNatCode)]
    public async Task AChosenVehiclesReturnIsAcceptedAsABlankVehiclesIs(string plate, string mileage, string typeNumber)
    {
        var harness = PickerHarness();
        var waiting = await harness.LaunchAsync(answerPickerBlank: false);
        var session = await harness.PickAsync(waiting, TreeNatCode, Listed);
        harness.Mva.Set("GET /ndp_download/", new(
            HttpStatusCode.OK,
            GlassEstimateXmlParserTests.GlassExport.BuildXml(registration: plate, mileage: mileage, typeNumber: typeNumber),
            ContentType: "application/xml"));

        var completed = await harness.CompleteAsync(session);

        Assert.Equal(GlassRepairEstimateSessionState.Completed, completed.State);
        Assert.Equal(typeNumber, (await harness.ProviderStateAsync(session.Id)).GetProperty("returnedTypeNumber").GetString());
        Assert.True(Assert.Single(harness.Import.Requests).GlassEstimate!.Placeholder);
    }

    /// <summary>
    /// Another plate, another mileage and an estimate saved with nothing
    /// priced are refused for a chosen vehicle as for a blank one.
    /// </summary>
    [Theory]
    [MemberData(nameof(PlaceholderExportsOfAnotherVehicle))]
    public async Task AChosenVehiclesReturnOfAnotherVehicleOrNothingPricedIsRefused(string xml, string expectedFailure)
    {
        var harness = PickerHarness();
        var waiting = await harness.LaunchAsync(answerPickerBlank: false);
        var session = await harness.PickAsync(waiting, TreeNatCode, Listed);
        harness.Mva.Set("GET /ndp_download/", new(HttpStatusCode.OK, xml, ContentType: "application/xml"));

        var refused = await harness.CompleteAsync(session);

        Assert.Equal(GlassRepairEstimateSessionState.Failed, refused.State);
        Assert.Equal(expectedFailure, refused.FailureCode);
        Assert.Empty(harness.Import.Requests);
    }

    /// <summary>
    /// A chosen vehicle's return with no export in the grid falls to the
    /// estimator's calculation sheet, as a blank vehicle's does: the grid is
    /// asked once, the sheet is read, retained and imported as a blank
    /// vehicle's estimate, on the vehicle made from the row.
    /// </summary>
    [Fact]
    public async Task AChosenVehiclesReturnWithNoExportLandsTheCalculationSheet()
    {
        var harness = PickerHarness();
        var waiting = await harness.LaunchAsync(answerPickerBlank: false);
        var session = await harness.PickAsync(waiting, TreeNatCode, Listed);
        harness.Mva.Set(ExportGrid, new(HttpStatusCode.OK, string.Empty));
        var sheet = CalculationSheet();
        ScriptEstimator(harness.Mva, sheet);

        var completed = await harness.CompleteAsync(session);

        Assert.Equal(GlassRepairEstimateSessionState.Completed, completed.State);
        Assert.Equal(1, harness.Mva.Count(ExportGrid));
        Assert.Equal(1, harness.Mva.Count(TreeCreate));
        Assert.Equal(0, harness.Mva.Count(PlaceholderInsert));
        var retained = Assert.Single(harness.Custody.Retained);
        Assert.Equal("application/pdf", retained.MediaType);
        Assert.Equal(sheet, retained.Content);
        var imported = Assert.Single(harness.Import.Requests);
        Assert.Equal(retained.Sha256, imported.Sha256);
        Assert.True(imported.GlassEstimate!.Placeholder);
        Assert.Equal(TreeVehicleId, imported.GlassEstimate.VehicleId);
    }

    /// <summary>
    /// The real store keeps one chosen vehicle per Case, written in the same
    /// transaction as the pick's claim, and reads it back as the Case's kept
    /// vehicle. A write at a version the session has moved past is refused
    /// before anything is written, so it changes neither the session nor the
    /// kept vehicle (a write that loses at the save itself is the one
    /// transaction's to undo and is not raced here). A later pick replaces it.
    /// </summary>
    [Fact]
    [Trait("Category", "SqlServer")]
    public async Task TheRealStoreKeepsOneChosenVehiclePerCase()
    {
        await using var database = await GlassRepairEstimatePersistenceTests.Harness.CreateAsync();
        var store = new EfGlassRepairEstimateSessionStore(database.Factory, TimeProvider.System);
        var harness = Harness.Create(
            store: store,
            caseId: database.CaseId,
            engineerId: database.UserId,
            otherEngineerId: database.OtherUserId);
        ScriptUnknownPlate(harness.Mva);
        ScriptTreeVehicle(harness.Mva);
        harness.CaseAuthority.VehicleFacts = CaseVehicle(firstUsed: FirstUsedOn);

        var waiting = await harness.LaunchAsync(answerPickerBlank: false);
        var picked = await harness.PickAsync(waiting, TreeNatCode, Listed);

        var authority = new EfGlassRepairEstimateCaseAuthority(database.Factory, TimeProvider.System);
        var chosen = new GlassVehicleChoice(Registration, TreeNatCode, TreeTypeId, Listed);
        Assert.Equal(chosen, (await authority.ReadVehicleFactsAsync(database.CaseId, Registration, CancellationToken.None)).Kept);
        Assert.Equal(database.UserId, (await ChoiceRowAsync()).ChosenByUserId);

        // A claim that lost its version keeps nothing.
        var current = (await store.GetAsync(picked.Id, CancellationToken.None))!;
        var other = new GlassVehicleChoice(Registration, TreeOtherNatCode, TreeOtherTypeId, Listed);
        await Assert.ThrowsAsync<GlassRepairEstimateSessionConflictException>(() =>
            store.SavePickAsync(current, waiting.Version, other, database.OtherUserId, CancellationToken.None));
        Assert.Equal(current.Session.Version, (await store.GetAsync(picked.Id, CancellationToken.None))!.Session.Version);
        Assert.Equal(chosen, (await authority.ReadVehicleFactsAsync(database.CaseId, Registration, CancellationToken.None)).Kept);

        // A later pick replaces it.
        await store.SavePickAsync(current, current.Session.Version, other, database.OtherUserId, CancellationToken.None);
        Assert.Equal(other, (await authority.ReadVehicleFactsAsync(database.CaseId, Registration, CancellationToken.None)).Kept);
        Assert.Equal(database.OtherUserId, (await ChoiceRowAsync()).ChosenByUserId);

        await using var context = await database.Factory.CreateDbContextAsync();
        Assert.Equal(1, await context.Set<GlassVehicleChoiceEntity>().CountAsync(item => item.CaseId == database.CaseId));
        var references = await context.Database
            .SqlQueryRaw<string>(
                "SELECT OBJECT_NAME(referenced_object_id) AS [Value] FROM sys.foreign_keys WHERE parent_object_id = OBJECT_ID(N'GlassVehicleChoices')")
            .ToListAsync();
        Assert.Equal("Cases", Assert.Single(references));

        async Task<GlassVehicleChoiceEntity> ChoiceRowAsync()
        {
            await using var read = await database.Factory.CreateDbContextAsync();
            return await read.Set<GlassVehicleChoiceEntity>().AsNoTracking().SingleAsync(item => item.CaseId == database.CaseId);
        }
    }

    /// <summary>
    /// The Case's chosen vehicle is the Case's, not the account's: deleting
    /// the staff account that chose it, through the administration route that
    /// removes the account's Glass's sessions, leaves it kept and pre-chosen.
    /// </summary>
    [Fact]
    [Trait("Category", "SqlServer")]
    public async Task TheChosenVehicleOutlivesTheStaffAccountThatChoseIt()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync(
            configureServices: IdentityPersistenceTestServices.Configure);
        await using var scope = database.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var factory = services.GetRequiredService<IDbContextFactory<PegasusDbContext>>();
        var users = services.GetRequiredService<UserManager<PegasusIdentityUser>>();
        var administrator = await StaffAsync("picker-administrator", StaffRole.Administrator);
        var engineer = await StaffAsync("picker-engineer", StaffRole.Engineer);
        var caseId = await GlassRepairEstimatePersistenceTests.Harness.SeedCaseAsync(
            factory, "GLAS31009", 9, GlassRepairEstimatePersistenceTests.Harness.StartUtc);
        var harness = Harness.Create(
            store: new EfGlassRepairEstimateSessionStore(factory, TimeProvider.System),
            caseId: caseId,
            engineerId: engineer,
            otherEngineerId: administrator);
        ScriptUnknownPlate(harness.Mva);
        ScriptTreeVehicle(harness.Mva);
        harness.CaseAuthority.VehicleFacts = CaseVehicle(firstUsed: FirstUsedOn);
        var waiting = await harness.LaunchAsync(answerPickerBlank: false);
        await harness.PickAsync(waiting, TreeNatCode, Listed);

        var version = (await services.GetRequiredService<IStaffAccountQueries>().GetAsync(engineer, default))!.Version;
        await services.GetRequiredService<IDeleteStaffAccountStore>().DeleteAsync(
            new(ActionActor.Staff(administrator, [StaffRole.Administrator]), engineer, null, "picker-delete", version),
            default);

        await using var context = await factory.CreateDbContextAsync();
        Assert.False(await context.Set<GlassRepairEstimateSessionEntity>().AnyAsync(item => item.Id == waiting.Id));
        var kept = await context.Set<GlassVehicleChoiceEntity>().AsNoTracking().SingleAsync(item => item.CaseId == caseId);
        Assert.Equal(engineer, kept.ChosenByUserId);
        var facts = await new EfGlassRepairEstimateCaseAuthority(factory, TimeProvider.System)
            .ReadVehicleFactsAsync(caseId, Registration, CancellationToken.None);
        Assert.Equal(new GlassVehicleChoice(Registration, TreeNatCode, TreeTypeId, Listed), facts.Kept);

        async Task<Guid> StaffAsync(string userName, StaffRole role)
        {
            var user = new PegasusIdentityUser { Id = Guid.NewGuid(), UserName = userName };
            Assert.True((await users.CreateAsync(user, "Password-1")).Succeeded);
            Assert.True((await users.AddToRoleAsync(user, role.ToString())).Succeeded);
            return user.Id;
        }
    }
}
