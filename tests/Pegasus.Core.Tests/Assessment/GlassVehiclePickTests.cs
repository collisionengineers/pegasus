using Pegasus.Core.Assessment;
using Pegasus.Core.Identity;

namespace Pegasus.Core.Tests.Assessment;

/// <summary>
/// The vehicle picker's rules (round v65, operator, 10 December 2026): who it
/// shows for, what it starts from, which row it has already chosen, and what
/// it says for a count Glass's gives.
/// </summary>
public sealed class GlassVehiclePickTests
{
    private static readonly GlassTreeOption[] Models =
    [
        new("7001", "207"),
        new("7002", "207 CC"),
        new("7003", "308"),
    ];

    private static readonly GlassTreeQuery Listed =
        new(GlassVehiclePick.CarVehicleType, 2009, 6, "6001", "7002", null, null, null, null, null);

    private static GlassTreeRow Row(string natCode) =>
        new(natCode, "typeId_" + natCode, "207 CC 1.6", "200703", "201006", "Convertible", "2", "1598", "118bhp / 88kw",
            "Manual gearbox", "Petrol");

    private static GlassVehicleFacts Facts(string registration = "AB12CDE", GlassVehicleChoice? kept = null) =>
        new(registration, "car", "2009", "Peugeot", "207 CC GT", "PETROL", null, null, null, kept);

    [Fact]
    public void OnlyAStaffNewEstimateMayPick()
    {
        var staff = ActionActor.Staff(Guid.NewGuid(), [StaffRole.User]);
        var connector = ActionActor.StaffViaConnector(Guid.NewGuid(), [StaffRole.User], "grant:1");

        Assert.True(GlassVehiclePick.MayPick(staff, reopensEstimate: false));
        Assert.False(GlassVehiclePick.MayPick(staff, reopensEstimate: true));
        Assert.False(GlassVehiclePick.MayPick(connector, reopensEstimate: false));
    }

    [Theory]
    [InlineData(GlassRepairEstimateSessionState.Active, null, ActorKind.Staff, true)]
    [InlineData(GlassRepairEstimateSessionState.Active, "1000001", ActorKind.Staff, false)]
    [InlineData(GlassRepairEstimateSessionState.Prepared, null, ActorKind.Staff, false)]
    [InlineData(GlassRepairEstimateSessionState.Active, null, ActorKind.Automation, false)]
    public void ASessionAwaitsItsVehicleWhileOpenWithNoEstimate(
        GlassRepairEstimateSessionState state, string? estimateId, ActorKind owner, bool awaits)
    {
        var session = new GlassRepairEstimateSession(
            Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), 1, "account", state, 3, "key",
            DateTimeOffset.UnixEpoch, null, estimateId, null)
        {
            OwnerKind = owner,
        };

        Assert.Equal(awaits, GlassVehiclePick.AwaitsVehiclePick(session));
        Assert.Equal(awaits ? GlassSessionHelpPolicy.NotActiveCode : null,
            state == GlassRepairEstimateSessionState.Active ? GlassSessionHelpPolicy.RefusalOf(session) : null);
    }

    [Fact]
    public void ThePlateDateComesFromTheFirstUseDateOrTheCasesYearWithTheMonthLeft()
    {
        Assert.Equal(((int?)2009, GlassPresetSource.Lookup, (int?)6, GlassPresetSource.Lookup),
            GlassVehiclePick.PlateDate("2011", new DateOnly(2009, 6, 15)));
        Assert.Equal(((int?)2011, GlassPresetSource.Case, (int?)null, GlassPresetSource.None),
            GlassVehiclePick.PlateDate(" 2011 ", null));
        Assert.Equal(((int?)null, GlassPresetSource.None, (int?)null, GlassPresetSource.None),
            GlassVehiclePick.PlateDate("about 2011", null));
    }

    [Theory]
    [InlineData("207 CC GT", "7002")]
    [InlineData("207 S", "7001")]
    [InlineData("207", "7001")]
    [InlineData("207CC", null)]
    [InlineData("2071", null)]
    [InlineData("Partner", null)]
    [InlineData(null, null)]
    public void TheModelIsTheLongestGlassNameThatStartsTheCasesAtAWordBreak(string? caseModel, string? expected) =>
        Assert.Equal(expected, GlassVehiclePick.MatchModel(Models, caseModel)?.Key);

    [Fact]
    public void TwoModelsOfTheSameLengthLeaveTheModelUnset()
    {
        GlassTreeOption[] tied = [new("1", "207 CC"), new("2", "207 cc")];

        Assert.Null(GlassVehiclePick.MatchModel(tied, "207 CC GT"));
    }

    [Theory]
    [InlineData("PETROL", "00100001")]
    [InlineData("semi_automatic", "00180003")]
    [InlineData("manual", null)]
    [InlineData("HEAVY OIL", null)]
    public void AWordIsMatchedOnlyWhenItIsGlassesOwn(string recorded, string? expected)
    {
        GlassTreeOption[] options =
        [
            new("00100001", "Petrol"),
            new("00180001", "Manual gearbox"),
            new("00180003", "Semi-Automatic"),
        ];

        Assert.Equal(expected, GlassVehiclePick.MatchWords(options, recorded)?.Key);
    }

    [Theory]
    [InlineData("car", "10")]
    [InlineData(" CAR ", "10")]
    [InlineData(null, "10")]
    [InlineData(" ", "10")]
    [InlineData("van", "20")]
    [InlineData(" Van ", "20")]
    [InlineData("motorcycle", null)]
    [InlineData("scooter", null)]
    [InlineData("bicycle", null)]
    [InlineData("caravan", null)]
    [InlineData("trailer", null)]
    [InlineData("other", null)]
    public void TheCaseTypeSelectsTheTreeOrLeavesTheVehicleBlank(string? recorded, string? expected) =>
        Assert.Equal(expected, GlassVehiclePick.VehicleTypeFor(recorded));

    [Theory]
    [InlineData(null, "10")]
    [InlineData("car", "10")]
    [InlineData("van", "20")]
    [InlineData(" Motorcycle ", "30")]
    [InlineData("scooter", "30")]
    [InlineData("trailer", null)]
    public void ADisagreementWithTheSoleCandidateAlsoAllowsTheMotorcycleTree(string? recorded, string? expected) =>
        Assert.Equal(expected, GlassVehiclePick.VehicleTypeFor(recorded, candidateMismatch: true));

    [Fact]
    public void AChoiceFromTheMotorcycleTreeIsKeptOnlyWhenThatTreeIsAvailable()
    {
        var choice = new GlassVehicleChoice("AB12CDE", "941110004", "typeId_30_8123_8234_941110004__2024_03",
            Listed with { VehicleType = "30" });
        var facts = Facts(kept: choice) with { VehicleType = "motorcycle" };

        Assert.Null(GlassVehiclePick.KeptFor(facts));
        Assert.Same(choice, GlassVehiclePick.KeptFor(facts, candidateMismatch: true));
        Assert.Null(GlassVehiclePick.KeptFor(facts with { VehicleType = "van" }, candidateMismatch: true));
    }

    [Fact]
    public void AKeptChoiceOnTheSamePlateBelongsToItsOwnTree()
    {
        var choice = new GlassVehicleChoice("AB12CDE", "912345671", "typeId_20_9314_9472_912345671__2018_03",
            new GlassTreeQuery(GlassVehiclePick.VanVehicleType, 2018, 3, "9314", "9472", null, null, null, null, null));
        var facts = Facts(kept: choice);

        Assert.Null(GlassVehiclePick.KeptFor(facts));
        Assert.Same(choice, GlassVehiclePick.KeptFor(facts with { VehicleType = "van" }));
    }

    [Theory]
    [InlineData(0, GlassTreeAnswer.None)]
    [InlineData(1, GlassTreeAnswer.List)]
    [InlineData(200, GlassTreeAnswer.List)]
    [InlineData(201, GlassTreeAnswer.TooMany)]
    public void TheCountSaysWhatThePickerShowsWhileTheEngineerCanNarrow(long count, GlassTreeAnswer expected)
    {
        var doors = new GlassTreeFilterView([new("2", "2"), new("5", "5")], null, GlassPresetSource.None);
        Assert.Equal(expected, GlassVehiclePick.Answer(Listed, count, [doors]));
    }

    [Fact]
    public void ASetFilterAndAnUnsetFilterWithOneOptionCannotNarrowALargeList()
    {
        var doors = new GlassTreeFilterView([new("2", "2"), new("5", "5")], "5", GlassPresetSource.None);
        var fuel = new GlassTreeFilterView([new("12", "Diesel")], null, GlassPresetSource.None);

        Assert.Equal(GlassTreeAnswer.List, GlassVehiclePick.Answer(Listed with { Doors = "5" }, 249, [doors, fuel]));
        Assert.Equal(GlassTreeAnswer.TooMany, GlassVehiclePick.Answer(Listed, 249, [fuel, doors with { Value = null }]));
    }

    [Fact]
    public void NoCountFromGlassIsNoVehicle() =>
        Assert.Equal(GlassTreeAnswer.None, GlassVehiclePick.Answer(Listed, null, []));

    [Fact]
    public void WithMakeOrModelAtAnyGlassCountsNothingAndThePickerSaysNarrow()
    {
        Assert.True(GlassVehiclePick.Countable(Listed));
        Assert.False(GlassVehiclePick.Countable(Listed with { Model = null }));
        Assert.False(GlassVehiclePick.Countable(Listed with { Make = null }));
        Assert.False(GlassVehiclePick.Countable(Listed with { PlateMonth = null }));
        Assert.Equal(GlassTreeAnswer.TooMany, GlassVehiclePick.Answer(Listed with { Model = null }, null, []));
        Assert.Equal(GlassTreeAnswer.TooMany, GlassVehiclePick.Answer(Listed with { Make = null, Model = null }, null, []));
        Assert.Equal(GlassTreeAnswer.MonthNeeded, GlassVehiclePick.Answer(Listed with { Model = null, PlateMonth = null }, null, []));
    }

    [Fact]
    public void NoPlateYearAsksForTheYearAndNoMonthForTheMonth()
    {
        Assert.Equal(GlassTreeAnswer.MonthNeeded, GlassVehiclePick.Answer(Listed with { PlateMonth = null }, 20, []));
        Assert.Equal(GlassTreeAnswer.YearNeeded, GlassVehiclePick.Answer(Listed with { PlateYear = null }, 20, []));
        // The year is asked for first when both are missing (operator, 10 December 2026).
        Assert.Equal(GlassTreeAnswer.YearNeeded, GlassVehiclePick.Answer(Listed with { PlateYear = null, PlateMonth = null }, null, []));
    }

    [Theory]
    [InlineData("AB12CDE", true)]
    [InlineData("ab12 cde", true)]
    [InlineData("XY99ZZZ", false)]
    public void TheKeptVehicleHoldsOnlyForTheSamePlate(string chosenFor, bool kept)
    {
        var choice = new GlassVehicleChoice(chosenFor, "312007002", "typeId_312007002", Listed);

        Assert.Equal(kept ? choice : null, GlassVehiclePick.KeptFor(Facts(kept: choice)));
    }

    [Fact]
    public void TheKeptVehicleIsChosenOnlyWhenListedAndOneRowIsNeverChosen()
    {
        var kept = new GlassVehicleChoice("AB12CDE", "312007002", "typeId_312007002", Listed);

        Assert.Equal("312007002", GlassVehiclePick.Chosen([Row("312007001"), Row("312007002")], kept));
        Assert.Null(GlassVehiclePick.Chosen([Row("312007001")], kept));
        Assert.Null(GlassVehiclePick.Chosen([Row("312007001")], null));
    }

    [Fact]
    public void APickNamesExactlyOneListedRow()
    {
        Assert.Equal("312007001", GlassVehiclePick.PickedRow([Row("312007001"), Row("312007002")], "312007001")?.NatCode);
        Assert.Null(GlassVehiclePick.PickedRow([Row("312007001")], "999"));
        Assert.Null(GlassVehiclePick.PickedRow([Row("312007001"), Row("312007001")], "312007001"));
    }

    [Fact]
    public void AValueGlassNoLongerOffersFallsBackToAny()
    {
        Assert.Equal("7002", GlassVehiclePick.Offered(Models, "7002"));
        Assert.Null(GlassVehiclePick.Offered(Models, "9999"));
        Assert.Null(GlassVehiclePick.Offered(Models, null));
    }

    [Fact]
    public void ABlankPickNamesNoRow() =>
        Assert.True(new GlassVehiclePickRequest(
            ActionActor.Staff(Guid.NewGuid(), [StaffRole.User]), Guid.NewGuid(), 1, Listed, null).Blank);
}
