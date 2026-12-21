using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Pegasus.Core.Assessment;

namespace Pegasus.Infrastructure.Glass;

/// <summary>
/// Glass's search tree, the portal's own "Search tree" for a vehicle its plate
/// search does not know (round v65): the options of each filter, how many
/// vehicles the filters leave, the rows themselves, and a stock vehicle made
/// from one row. The request sequence is the portal's own <c>userarea.js</c>,
/// read live on 10 December 2026.
/// </summary>
internal sealed partial class GlassMvaClient
{
    /// <summary>
    /// The tree's filter fields as <c>filter-fill-selectbox</c> names them.
    /// </summary>
    internal static class TreeField
    {
        public const string Make = "make";
        public const string Model = "model";
        public const string BodyType = "bodytype";
        public const string Doors = "doors";
        public const string Fuel = "fuel";
        public const string Transmission = "transmission";
        public const string EngineSize = "engine_size";
    }

    /// <summary>
    /// The parameter each narrowing filter is sent as. Glass's ignores
    /// <c>doors</c>, <c>fuel</c> and <c>transmission</c> without <c>_id</c>
    /// and lists everything (fourth read, 10 December 2026), so these names
    /// are pinned by a contract test.
    /// </summary>
    internal static class TreeParameter
    {
        public const string BodyType = "bodytype_id";
        public const string Doors = "doors_id";
        public const string Fuel = "fuel_id";
        public const string Transmission = "transmission_id";
        public const string EngineSize = "engine_size";
    }

    /// <summary>
    /// The options Glass's offers for one filter under the others as they
    /// stand, in Glass's order: its key and its words. A read; it changes
    /// nothing at Glass's.
    /// </summary>
    public async Task<IReadOnlyList<GlassTreeOption>> TreeOptionsAsync(
        string field, GlassTreeQuery query, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(field);
        ArgumentNullException.ThrowIfNull(query);
        var parameters = FillParameters(query);
        parameters.Add(("field", field));
        var answer = await JsonAsync(
            new HttpRequestMessage(HttpMethod.Get, options.MarketValueAssessor(
                "etg/filter-fill-selectbox?" + Encode(parameters))),
            GlassFailure.TreeRequest,
            cancellationToken);
        return TreeOptionsOf(answer);
    }

    /// <summary>How many vehicles the filters leave, or null when Glass's gives no count. A read.</summary>
    public async Task<long?> TreeCountAsync(GlassTreeQuery query, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(query);
        var body = await TextAsync(
            new HttpRequestMessage(HttpMethod.Get, options.MarketValueAssessor(
                "etg/search-tree?" + Encode(TreeParameters(query)) + "&mode=count")),
            ajax: true,
            GlassFailure.TreeRequest,
            cancellationToken);
        return TreeCountOf(body);
    }

    /// <summary>
    /// The vehicles the filters leave, as Glass's lists them, valued at the
    /// Case's mileage as the portal values them. Read only when the picker
    /// has decided to list the result of <see cref="TreeCountAsync"/>.
    /// </summary>
    public async Task<IReadOnlyList<GlassTreeRow>> TreeRowsAsync(
        GlassTreeQuery query, long mileageMiles, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(query);
        var answer = await JsonAsync(
            new HttpRequestMessage(HttpMethod.Get, options.MarketValueAssessor(
                $"etg/search-tree/tree_search_mileage/{mileageMiles.ToString(CultureInfo.InvariantCulture)}?"
                + Encode(TreeParameters(query)) + "&mode=fillTable")),
            GlassFailure.TreeRequest,
            cancellationToken);
        return TreeRowsOf(answer);
    }

    /// <summary>
    /// Makes a stock vehicle from one tree row, as the portal's "Use" does:
    /// the row's valuation is read, its checked condition taken, and the
    /// vehicle created at the Case's mileage. The vehicle has Glass's type
    /// number and no registration; it is proved by
    /// <see cref="RequirePlaceholderAsync"/>. The create changes the account,
    /// so it is never retried: a lost answer, or one with no usable id, is
    /// reported as unknown.
    /// </summary>
    public async Task<string> CreateTreeVehicleAsync(
        string typeId, long mileageMiles, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(typeId);
        var mileage = mileageMiles.ToString(CultureInfo.InvariantCulture);
        var vehicles = await JsonAsync(
            new HttpRequestMessage(HttpMethod.Get, options.MarketValueAssessor(
                $"three-phase-vehicle/get-vehicles/source//value/{Uri.EscapeDataString(typeId)}"
                + $"/force/1/valdate/0/mileage/{mileage}/postcode/")),
            GlassFailure.TreeRequest,
            cancellationToken);
        var html = Text(vehicles, "html") ?? string.Empty;
        var checkedCondition = Matched(() => TreeCondition().Match(html), GlassFailure.TreeRequest);
        var condition = checkedCondition.Success ? checkedCondition.Groups["value"].Value : "false";
        await TextAsync(
            new HttpRequestMessage(HttpMethod.Get, options.MarketValueAssessor(
                "three-phase-vehicle/get-values/vehicle/1/source/searchtree"
                + (condition == "false" ? string.Empty : $"/condition/{Uri.EscapeDataString(condition)}"))),
            ajax: true,
            GlassFailure.TreeRequest,
            cancellationToken);

        var created = await JsonAsync(
            new HttpRequestMessage(HttpMethod.Get, options.MarketValueAssessor(
                $"index/create-new-vehicle/value/0/valuate/1/mileage/{mileage}/condition/{Uri.EscapeDataString(condition)}")),
            GlassFailure.VehicleRequest,
            cancellationToken,
            // A lost answer here may still have created the vehicle.
            outcomeUnknown: true);
        // The answer's vrm is the words "Vehicle details", not a plate: the
        // vehicle has none, so only the id is proved here.
        var id = Text(created, "id");
        if (!long.TryParse(id, NumberStyles.None, CultureInfo.InvariantCulture, out var numeric) || numeric <= 0)
        {
            throw new GlassMvaStageException(GlassFailure.TreeIdentity, outcomeUnknown: true);
        }

        return id!;
    }

    /// <summary>
    /// The parameters every tree request carries: the vehicle type, the plate
    /// date (twice, as the portal sends it), the make and model, and each
    /// narrowing filter that is set, by its <see cref="TreeParameter"/> name.
    /// </summary>
    internal static List<(string Name, string Value)> TreeParameters(GlassTreeQuery query)
    {
        var parameters = new List<(string Name, string Value)>
        {
            ("vehicle_type_id", query.VehicleType ?? string.Empty),
            ("tree_search_plate_year", Number(query.PlateYear)),
            ("tree_search_plate_month", Number(query.PlateMonth)),
        };
        parameters.AddRange(FillParameters(query).Skip(1));
        parameters.Add(("nohtml", "1"));
        return parameters;
    }

    /// <summary>The fill reads' parameters, the vehicle type first; the tree reads put their own first.</summary>
    private static List<(string Name, string Value)> FillParameters(GlassTreeQuery query)
    {
        var parameters = new List<(string Name, string Value)>
        {
            ("vehicle_type_id", query.VehicleType ?? string.Empty),
            ("plate_type", string.Empty),
            ("plate_year", Number(query.PlateYear)),
            ("plate_month", Number(query.PlateMonth)),
        };
        Add(parameters, "make_id", query.Make);
        Add(parameters, "model_id", query.Model);
        Add(parameters, TreeParameter.BodyType, query.BodyType);
        Add(parameters, TreeParameter.Doors, query.Doors);
        Add(parameters, TreeParameter.Fuel, query.Fuel);
        Add(parameters, TreeParameter.Transmission, query.Transmission);
        Add(parameters, TreeParameter.EngineSize, query.EngineSize);
        return parameters;
    }

    private static void Add(List<(string Name, string Value)> parameters, string name, string? value)
    {
        if (!string.IsNullOrEmpty(value))
        {
            parameters.Add((name, value));
        }
    }

    private static string Number(int? value) =>
        value?.ToString(CultureInfo.InvariantCulture) ?? string.Empty;

    private static string Encode(IEnumerable<(string Name, string Value)> parameters) =>
        string.Join('&', parameters.Select(parameter =>
            $"{Uri.EscapeDataString(parameter.Name)}={Uri.EscapeDataString(parameter.Value)}"));

    /// <summary>
    /// A filter's options: Glass's answers one flat object of option key to its
    /// words, or an empty array when there are none (a model list for a make
    /// it does not know; fifth read). An option with no key is asked for by its
    /// words: Glass's lists an electric car's engine size as <c>"":"0.0"</c>,
    /// and <c>engine_size=0.0</c> narrows to those cars where the empty key
    /// narrows nothing (sixth read, 10 December 2026). An option with neither a
    /// key nor words (<c>"":""</c>, as Glass's lists in the motorcycle engine
    /// filter when Model is Any) offers nothing to choose and is left out; any
    /// keyed option with blank words or any other shape is refused.
    /// </summary>
    internal static IReadOnlyList<GlassTreeOption> TreeOptionsOf(JsonElement answer)
    {
        if (answer.ValueKind == JsonValueKind.Array && answer.GetArrayLength() == 0)
        {
            return [];
        }
        if (answer.ValueKind != JsonValueKind.Object)
        {
            throw new GlassMvaStageException(GlassFailure.TreeRequest, detail: $"options={answer.ValueKind}");
        }

        var options = new List<GlassTreeOption>();
        foreach (var property in answer.EnumerateObject())
        {
            if (property.Name.Length == 0
                && property.Value.ValueKind == JsonValueKind.String
                && string.IsNullOrWhiteSpace(property.Value.GetString()))
            {
                continue;
            }
            var label = property.Value.ValueKind switch
            {
                JsonValueKind.String => property.Value.GetString(),
                JsonValueKind.Number => property.Value.ToString(),
                _ => null,
            };
            if (string.IsNullOrWhiteSpace(label))
            {
                throw new GlassMvaStageException(GlassFailure.TreeRequest, detail: "options=unreadable");
            }
            options.Add(new(property.Name.Length == 0 ? label.Trim() : property.Name, label.Trim()));
        }

        return options;
    }

    /// <summary>
    /// The tree's count: a whole number followed by a byte-order mark when
    /// any vehicle matches. With none, or without a make or model, Glass's
    /// answers its page-context object (keys <c>currentController</c>,
    /// <c>currentUser</c> and so on) and the portal shows no count (fifth
    /// read): that object is no count. Anything else, a sign-in page or a
    /// broken answer, is not an answer this adapter knows.
    /// </summary>
    internal static long? TreeCountOf(string body)
    {
        var text = (body ?? string.Empty).Trim('\ufeff', ' ', '\r', '\n', '\t');
        if (long.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var count))
        {
            return count;
        }
        if (text.StartsWith('{'))
        {
            try
            {
                using var answer = JsonDocument.Parse(text);
                if (answer.RootElement.ValueKind == JsonValueKind.Object
                    && answer.RootElement.TryGetProperty("currentController", out _))
                {
                    return null;
                }
            }
            catch (JsonException)
            {
                // Falls through to the refusal below.
            }
        }

        throw new GlassMvaStageException(GlassFailure.TreeRequest, detail: $"count=unreadable length={text.Length}");
    }

    /// <summary>
    /// The tree's rows. Every row must carry its type number and its type
    /// id; one without is not a row this adapter can make a vehicle from.
    /// </summary>
    internal static IReadOnlyList<GlassTreeRow> TreeRowsOf(JsonElement answer)
    {
        // No match answers exactly {"success":false,"rows":0} (fifth read).
        if (answer.ValueKind == JsonValueKind.Object
            && answer.TryGetProperty("success", out var success) && success.ValueKind == JsonValueKind.False
            && answer.TryGetProperty("rows", out var none) && none.ValueKind == JsonValueKind.Number
            && none.TryGetInt64(out var noRows) && noRows == 0)
        {
            return [];
        }
        if (answer.ValueKind != JsonValueKind.Array)
        {
            throw new GlassMvaStageException(GlassFailure.TreeRequest, detail: $"rows={answer.ValueKind}");
        }

        var rows = new List<GlassTreeRow>();
        foreach (var row in answer.EnumerateArray())
        {
            var natCode = Text(row, "natcode");
            var typeId = Text(row, "typeId");
            if (string.IsNullOrWhiteSpace(natCode) || !natCode.All(char.IsAsciiDigit)
                || string.IsNullOrWhiteSpace(typeId))
            {
                throw new GlassMvaStageException(GlassFailure.TreeRequest, detail: $"rows=unreadable row={rows.Count}");
            }
            rows.Add(new(
                natCode,
                typeId,
                Text(row, "derivative") ?? string.Empty,
                Text(row, "importbegin"),
                Text(row, "importend"),
                Text(row, "body_type"),
                Text(row, "doors"),
                Text(row, "engine_size"),
                Text(row, "engine_power"),
                Text(row, "transmission_type"),
                Text(row, "fuel_type")));
        }

        return rows;
    }

    /// <summary>The vehicle condition the valuation answer marks checked.</summary>
    [GeneratedRegex(
        "<input\\b(?=[^>]*\\bname=\"three_phase_vehicle_condition\")(?=[^>]*\\bchecked\\b)[^>]*\\bvalue=\"(?<value>[^\"]{1,64})\"",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, MatchTimeoutMilliseconds)]
    private static partial Regex TreeCondition();
}
