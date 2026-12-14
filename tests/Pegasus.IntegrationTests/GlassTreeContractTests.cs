using System.Text.Json;
using Pegasus.Core.Assessment;
using Pegasus.Infrastructure.Glass;

namespace Pegasus.IntegrationTests;

/// <summary>
/// What Glass's search tree is sent and how its answers are read (round v65,
/// fourth read, 10 December 2026). Glass's ignores <c>doors</c>, <c>fuel</c>
/// and <c>transmission</c> without <c>_id</c> and lists everything, so the
/// names are pinned here. The answers are synthetic, of the recorded shape.
/// </summary>
public sealed class GlassTreeContractTests
{
    private static readonly GlassTreeQuery Everything = new(
        GlassVehiclePick.CarVehicleType, 2009, 6, "6001", "7002", "00010007", "3", "00100001", "00180001", "1.4");

    private static readonly string[] IgnoredNames = ["doors", "fuel", "transmission", "bodytype"];

    private static readonly GlassTreeOption[] MotorcycleEngineOptions = [new("125", "125"), new("155", "155")];

    [Fact]
    public void EveryNarrowingFilterIsSentByTheNameGlassNarrowsBy()
    {
        var sent = GlassMvaClient.TreeParameters(Everything).ToDictionary(pair => pair.Name, pair => pair.Value);

        Assert.Equal("10", sent["vehicle_type_id"]);
        Assert.Equal("2009", sent["tree_search_plate_year"]);
        Assert.Equal("6", sent["tree_search_plate_month"]);
        Assert.Equal("2009", sent["plate_year"]);
        Assert.Equal("6", sent["plate_month"]);
        Assert.Equal("6001", sent["make_id"]);
        Assert.Equal("7002", sent["model_id"]);
        Assert.Equal("00010007", sent["bodytype_id"]);
        Assert.Equal("3", sent["doors_id"]);
        Assert.Equal("00100001", sent["fuel_id"]);
        Assert.Equal("00180001", sent["transmission_id"]);
        Assert.Equal("1.4", sent["engine_size"]);
        Assert.Equal("1", sent["nohtml"]);
        foreach (var ignored in IgnoredNames)
        {
            Assert.False(sent.ContainsKey(ignored), $"Glass's ignores '{ignored}' without _id.");
        }
    }

    [Fact]
    public void ACommercialTreeListsItsOwnStockTypeAndTheSameEightColumns()
    {
        using var answer = JsonDocument.Parse(GlassProviderFixture.VanRows());
        var rows = GlassMvaClient.TreeRowsOf(answer.RootElement);

        Assert.Equal(249, rows.Count);
        Assert.Equal(rows.Count, rows.Select(row => row.NatCode).Distinct(StringComparer.Ordinal).Count());
        Assert.Equal(new GlassTreeRow(
            GlassProviderFixture.VanNatCode, GlassProviderFixture.VanTypeId, "Parcel Long 2.0 2018MY",
            "201702", "202007", "Long panel", "5", "1997", "110bhp / 82kw", "Manual gearbox", "Diesel"), rows[^1]);
    }

    [Fact]
    public void MotorcycleRowsCarryTheEngineInCcAndAnOpaqueTypeId()
    {
        using var answer = JsonDocument.Parse(GlassProviderFixture.MotorcycleRows());
        var rows = GlassMvaClient.TreeRowsOf(answer.RootElement);

        Assert.Equal(5, rows.Count);
        Assert.Equal(new GlassTreeRow(
            GlassProviderFixture.MotorcycleNatCode, GlassProviderFixture.MotorcycleTypeId, "Fern 125cc Series 4",
            "202303", "202511", "Scooter", "0", "125", "12bhp / 9kw", "Automatic stepless", "Petrol"), rows[3]);
    }

    [Fact]
    public void AFilterLeftAtAnyIsNotSent()
    {
        var sent = GlassMvaClient.TreeParameters(Everything with { BodyType = null, Doors = null, EngineSize = null })
            .Select(pair => pair.Name)
            .ToList();

        Assert.DoesNotContain("bodytype_id", sent);
        Assert.DoesNotContain("doors_id", sent);
        Assert.DoesNotContain("engine_size", sent);
        Assert.Contains("fuel_id", sent);
        Assert.Equal(sent.Count, sent.Distinct(StringComparer.Ordinal).Count());
    }

    [Fact]
    public void AFiltersOptionsAreGlassesKeysAndWordsInGlassesOrder()
    {
        using var answer = JsonDocument.Parse("{\"00180001\":\"Manual gearbox\",\"00180002\":\" Automatic transmission \"}");

        var options = GlassMvaClient.TreeOptionsOf(answer.RootElement);

        Assert.Equal(
            new GlassTreeOption[] { new("00180001", "Manual gearbox"), new("00180002", "Automatic transmission") },
            options);
    }

    /// <summary>
    /// Glass's lists an electric car's engine size with no key; asked for by
    /// its words it narrows to those cars (sixth read, 10 December 2026).
    /// </summary>
    [Fact]
    public void AnOptionWithNoKeyIsAskedForByItsWords()
    {
        using var answer = JsonDocument.Parse("{\"\":\"0.0\",\"1.2\":\"1.2\",\"1.25\":\"1.2\",\"1.5\":\"1.5\"}");

        var options = GlassMvaClient.TreeOptionsOf(answer.RootElement);

        Assert.Equal(
            new GlassTreeOption[] { new("0.0", "0.0"), new("1.2", "1.2"), new("1.25", "1.2"), new("1.5", "1.5") },
            options);
    }

    /// <summary>
    /// Glass's lists an electric motorcycle's engine size with neither a key
    /// nor words when Model is Any (14 December 2026 probe); leaving it out
    /// keeps the rest of the filter usable and those vehicles still appear
    /// when Engine is Any.
    /// </summary>
    [Theory]
    [InlineData("{\"125\":\"125\",\"155\":\"155\",\"\":\"\"}")]
    [InlineData("{\"\":\"\",\"125\":\"125\",\"155\":\"155\"}")]
    public void AnOptionWithNoKeyAndNoWordsIsLeftOut(string body)
    {
        using var answer = JsonDocument.Parse(body);

        var options = GlassMvaClient.TreeOptionsOf(answer.RootElement);

        Assert.Equal(MotorcycleEngineOptions, options);
    }

    [Theory]
    [InlineData("[\"Petrol\"]")]
    [InlineData("[{\"__className\":\"stdClass\",\"value\":\"112007001\",\"desc\":\"207\"}]")]
    [InlineData("{\"1\":\"\"}")]
    [InlineData("{\"1\":{\"name\":\"Petrol\"}}")]
    public void AnOptionsAnswerOfAnotherShapeIsRefused(string body)
    {
        using var answer = JsonDocument.Parse(body);

        var refused = Assert.Throws<GlassMvaStageException>(() => GlassMvaClient.TreeOptionsOf(answer.RootElement));
        Assert.Equal(GlassFailure.TreeRequest, refused.FailureCode);
    }

    [Theory]
    [InlineData("170", 170)]
    [InlineData("171\uFEFF", 171)]
    public void TheCountIsAWholeNumber(string body, long expected) =>
        Assert.Equal((long?)expected, GlassMvaClient.TreeCountOf(body));

    /// <summary>With no match, no make or no model Glass's answers its page-context object: no count.</summary>
    [Fact]
    public void ThePageContextObjectIsNoCount()
    {
        Assert.Null(GlassMvaClient.TreeCountOf(GlassProviderFixture.TreeNoCount));
        Assert.Null(GlassMvaClient.TreeCountOf(GlassProviderFixture.TreeNoCount + "\uFEFF"));
    }

    /// <summary>A sign-in page, an error text or a broken answer is not a count and fails the read.</summary>
    [Theory]
    [InlineData("")]
    [InlineData("<html><form id=\"login\"></form></html>")]
    [InlineData("-1")]
    [InlineData("{\"currentController\":")]
    [InlineData("{\"error\":\"session\"}")]
    [InlineData("[]")]
    public void AnUnreadableCountFailsTheRead(string body)
    {
        var refused = Assert.Throws<GlassMvaStageException>(() => GlassMvaClient.TreeCountOf(body));
        Assert.Equal(GlassFailure.TreeRequest, refused.FailureCode);
    }

    [Fact]
    public void AnEmptyArrayIsNoOptions()
    {
        using var answer = JsonDocument.Parse("[]");

        Assert.Empty(GlassMvaClient.TreeOptionsOf(answer.RootElement));
    }

    [Fact]
    public void TheListsRefusalIsNoRows()
    {
        using var answer = JsonDocument.Parse(GlassProviderFixture.TreeNoRows);

        Assert.Empty(GlassMvaClient.TreeRowsOf(answer.RootElement));
    }

    [Fact]
    public void ARowCarriesItsTypeNumberTypeIdAndFacts()
    {
        using var answer = JsonDocument.Parse("[" + GlassProviderFixture.TreeRow(
            GlassProviderFixture.TreeNatCode, GlassProviderFixture.TreeTypeId, "207 CC 1.6 Sport") + "]");

        var row = Assert.Single(GlassMvaClient.TreeRowsOf(answer.RootElement));

        Assert.Equal(
            new GlassTreeRow(
                GlassProviderFixture.TreeNatCode, GlassProviderFixture.TreeTypeId, "207 CC 1.6 Sport", "200703", "201006",
                "Convertible", "2", "1598", "118bhp / 88kw", "Manual gearbox", "Petrol"),
            row);
    }

    [Theory]
    [InlineData("{\"rows\":[]}")]
    [InlineData("{\"success\":true,\"rows\":0}")]
    [InlineData("{\"success\":false}")]
    [InlineData("{\"success\":false,\"rows\":3}")]
    [InlineData("{\"success\":false,\"rows\":\"0\",\"message\":\"x\"}")]
    [InlineData("[{\"natcode\":false,\"typeId\":\"typeId_1\"}]")]
    [InlineData("[{\"natcode\":\"112007001\"}]")]
    public void ARowWithoutItsTypeNumberOrTypeIdIsRefused(string body)
    {
        using var answer = JsonDocument.Parse(body);

        var refused = Assert.Throws<GlassMvaStageException>(() => GlassMvaClient.TreeRowsOf(answer.RootElement));
        Assert.Equal(GlassFailure.TreeRequest, refused.FailureCode);
    }
}
