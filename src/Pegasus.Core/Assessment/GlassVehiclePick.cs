using System.Globalization;
using Pegasus.Core.Identity;

namespace Pegasus.Core.Assessment;

/// <summary>Where a preset filter value came from, shown beside the filter.</summary>
public enum GlassPresetSource
{
    None,
    Case,
    Lookup,
}

/// <summary>What the picker shows for the filters as they stand.</summary>
public enum GlassTreeAnswer
{
    /// <summary>The rows Glass's listed.</summary>
    List,

    /// <summary>No row fits the filters.</summary>
    None,

    /// <summary>More rows fit than Glass's will list.</summary>
    TooMany,

    /// <summary>No plate month is chosen, and Glass's tree needs one.</summary>
    MonthNeeded,

    /// <summary>No plate year is chosen, and Glass's tree needs one; asked before the month.</summary>
    YearNeeded,
}

/// <summary>One option of a Glass's tree filter: the key Glass's takes and the words it shows.</summary>
public sealed record GlassTreeOption(string Key, string Label);

/// <summary>
/// The filters of Glass's search tree, each as the key Glass's itself gave the
/// option (make <c>6850</c>, body type <c>00010007</c>, engine band <c>1.4</c>),
/// or null for "Any". Glass's narrows by every one of them.
/// </summary>
public sealed record GlassTreeQuery(
    string? VehicleType,
    int? PlateYear,
    int? PlateMonth,
    string? Make,
    string? Model,
    string? BodyType,
    string? Doors,
    string? Fuel,
    string? Transmission,
    string? EngineSize);

/// <summary>One vehicle Glass's tree lists, as Glass's describes it.</summary>
public sealed record GlassTreeRow(
    string NatCode,
    string TypeId,
    string Derivative,
    string? SaleStart,
    string? SaleEnd,
    string? BodyType,
    string? Doors,
    string? EngineSize,
    string? Power,
    string? Transmission,
    string? Fuel);

/// <summary>
/// The vehicle last chosen for a Case, kept for its next new estimate: the
/// Case registration it was chosen for, the row and the filters it was listed
/// under.
/// </summary>
public sealed record GlassVehicleChoice(
    string Registration, string NatCode, string TypeId, GlassTreeQuery Query);

/// <summary>
/// What the Case knows that can start the picker: its vehicle type code, its
/// Year, make, model, fuel, body type and transmission as recorded, the first-use
/// date the vehicle lookup returned, and the vehicle last chosen for it.
/// </summary>
public sealed record GlassVehicleFacts(
    string Registration,
    string? VehicleType,
    string? Year,
    string? Make,
    string? Model,
    string? Fuel,
    string? BodyType,
    string? Transmission,
    DateOnly? FirstUsedOn,
    GlassVehicleChoice? Kept);

/// <summary>One filter of the picker: its options, its value, and where a preset value came from.</summary>
public sealed record GlassTreeFilterView(
    IReadOnlyList<GlassTreeOption> Options, string? Value, GlassPresetSource Source);

/// <summary>
/// The picker as the window shows it: the registration Glass's does not know,
/// the filters as Glass's was asked with them (a value Glass's no longer
/// offers is dropped), each filter's options, the answer, the rows when it is
/// a list, and the row already chosen.
/// </summary>
public sealed record GlassVehiclePicker(
    Guid SessionId,
    long SessionVersion,
    string Registration,
    GlassTreeQuery Query,
    GlassTreeFilterView VehicleType,
    GlassTreeFilterView PlateYear,
    GlassTreeFilterView PlateMonth,
    GlassTreeFilterView Make,
    GlassTreeFilterView Model,
    GlassTreeFilterView BodyType,
    GlassTreeFilterView Doors,
    GlassTreeFilterView Fuel,
    GlassTreeFilterView Transmission,
    GlassTreeFilterView EngineSize,
    GlassTreeAnswer Answer,
    long? Count,
    IReadOnlyList<GlassTreeRow> Rows,
    string? ChosenNatCode);

/// <summary>
/// The Engineer's answer to the picker: the row they chose, by its type number,
/// under the filters it was listed by, or the blank vehicle.
/// </summary>
public sealed record GlassVehiclePickRequest(
    ActionActor Actor, Guid SessionId, long ExpectedVersion, GlassTreeQuery Query, string? NatCode)
{
    /// <summary>The Engineer chose Open on a blank vehicle.</summary>
    public bool Blank => NatCode is null;
}

/// <summary>
/// The rules of the vehicle picker a plate Glass's does not know opens on
/// (round v65, operator, 10 December 2026): when it shows, what it starts
/// from, which row it has already chosen, and what it says when the tree lists
/// nothing or too much.
/// </summary>
public static class GlassVehiclePick
{
    /// <summary>The most rows the picker lists. Pegasus's own limit: Glass's lists every row it has (fifth read).</summary>
    public const int TreeListLimit = 200;

    /// <summary>Glass's vehicle type for cars, the one type the tree has been read for.</summary>
    public const string CarVehicleType = "10";

    /// <summary>The Case's vehicle type code for a car.</summary>
    public const string CaseCarCode = "car";

    /// <summary>
    /// Whether a launch that met "not found" shows the picker: only a member of
    /// staff's launch of a new estimate. A connector's launch starts on a blank
    /// vehicle, and a reopen or a continued session never searches the plate.
    /// </summary>
    public static bool MayPick(ActionActor actor, bool reopensEstimate)
    {
        ArgumentNullException.ThrowIfNull(actor);
        return actor.Kind == ActorKind.Staff && !actor.ViaConnector && !reopensEstimate;
    }

    /// <summary>
    /// A member of staff's session that waits for the vehicle to be chosen: it
    /// holds the account, and no vehicle and no estimate have been made.
    /// </summary>
    public static bool AwaitsVehiclePick(GlassRepairEstimateSession session)
    {
        ArgumentNullException.ThrowIfNull(session);
        return session.OwnerKind == ActorKind.Staff
            && session.State == GlassRepairEstimateSessionState.Active
            && session.ProviderEstimateId is null;
    }

    /// <summary>
    /// The vehicle last chosen for the Case, while the Case still records the
    /// registration it was chosen for; after a change the picker starts from the
    /// Case's facts again (operator, 10 December 2026).
    /// </summary>
    public static GlassVehicleChoice? KeptFor(GlassVehicleFacts facts)
    {
        ArgumentNullException.ThrowIfNull(facts);
        return facts.Kept is { } kept
            && GlassRepairEstimateSessionPolicy.SameRegistration(kept.Registration, facts.Registration)
                ? kept
                : null;
    }

    /// <summary>
    /// Whether the picker is offered for the Case's vehicle type: a car, or a
    /// Case with no type recorded yet. Any other type opens on a blank vehicle
    /// as before the picker ("Blank vehicle as today", operator, 10 December
    /// 2026); vans can follow as their own work.
    /// </summary>
    public static bool PicksFor(string? caseVehicleType) =>
        string.IsNullOrWhiteSpace(caseVehicleType) || VehicleTypeFor(caseVehicleType) is not null;

    /// <summary>
    /// Glass's vehicle type for the Case's: a car is Glass's car type; any other
    /// type has not been read from the tree and starts unset.
    /// </summary>
    public static string? VehicleTypeFor(string? caseVehicleType) =>
        string.Equals(caseVehicleType?.Trim(), CaseCarCode, StringComparison.OrdinalIgnoreCase)
            ? CarVehicleType
            : null;

    /// <summary>
    /// The plate's year and month. With a first-use date both come from it,
    /// from the lookup; without one the year is the Case's Year and the month
    /// is left for the Engineer (operator, 10 December 2026).
    /// </summary>
    public static (int? Year, GlassPresetSource YearSource, int? Month, GlassPresetSource MonthSource) PlateDate(
        string? caseYear, DateOnly? firstUsedOn)
    {
        if (firstUsedOn is { } firstUsed)
        {
            return (firstUsed.Year, GlassPresetSource.Lookup, firstUsed.Month, GlassPresetSource.Lookup);
        }

        return int.TryParse(caseYear?.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var year)
            && year is >= 1900 and <= 9999
                ? (year, GlassPresetSource.Case, null, GlassPresetSource.None)
                : (null, GlassPresetSource.None, null, GlassPresetSource.None);
    }

    /// <summary>The make whose words are the Case's, ignoring case; none otherwise.</summary>
    public static GlassTreeOption? MatchMake(IReadOnlyList<GlassTreeOption> options, string? make) =>
        MatchWords(options, make);

    /// <summary>
    /// The model whose name starts the Case's model and ends at a word break:
    /// Glass's "207" for the Case's "207 S". Where more than one does, the
    /// longest is taken ("207 CC" for "207 CC GT", not "207"); where none does,
    /// or two of the same length do, the model is left unset. Never the first match.
    /// </summary>
    public static GlassTreeOption? MatchModel(IReadOnlyList<GlassTreeOption> options, string? model)
    {
        ArgumentNullException.ThrowIfNull(options);
        var caseModel = Words(model);
        if (caseModel.Length == 0)
        {
            return null;
        }

        GlassTreeOption? best = null;
        var bestLength = 0;
        var tied = false;
        foreach (var option in options)
        {
            var name = Words(option.Label);
            if (name.Length == 0
                || !caseModel.StartsWith(name, StringComparison.OrdinalIgnoreCase)
                || (caseModel.Length > name.Length && caseModel[name.Length] != ' '))
            {
                continue;
            }
            if (name.Length > bestLength)
            {
                best = option;
                bestLength = name.Length;
                tied = false;
            }
            else if (name.Length == bestLength)
            {
                tied = true;
            }
        }

        return tied ? null : best;
    }

    /// <summary>
    /// The option whose words are the Case's, ignoring case and treating a
    /// hyphen or an underscore as a space (the Case's <c>semi_automatic</c> is
    /// Glass's "Semi-Automatic"); none otherwise, so a recorded value Glass's
    /// does not name leaves the filter at "Any".
    /// </summary>
    public static GlassTreeOption? MatchWords(IReadOnlyList<GlassTreeOption> options, string? value)
    {
        ArgumentNullException.ThrowIfNull(options);
        var words = Words(value);
        if (words.Length == 0)
        {
            return null;
        }

        GlassTreeOption? match = null;
        foreach (var option in options)
        {
            if (!string.Equals(Words(option.Label), words, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }
            if (match is not null)
            {
                return null;
            }
            match = option;
        }

        return match;
    }

    /// <summary>The months a plate month may be, as Glass's numbers them.</summary>
    public static IReadOnlyList<GlassTreeOption> PlateMonths { get; } =
        Enumerable.Range(1, 12)
            .Select(month => month.ToString(CultureInfo.InvariantCulture))
            .Select(month => new GlassTreeOption(month, month))
            .ToArray();

    /// <summary>
    /// The filters as Glass's can be asked with them: each value is kept only
    /// while its options still hold it, so a model of another make, or a body
    /// type the model was never made in, falls back to "Any".
    /// </summary>
    public static string? Offered(IReadOnlyList<GlassTreeOption> options, string? value)
    {
        ArgumentNullException.ThrowIfNull(options);
        return value is not null && options.Any(option => string.Equals(option.Key, value, StringComparison.Ordinal))
            ? value
            : null;
    }

    /// <summary>
    /// Whether Glass's tree can count and list for the filters: it answers
    /// neither without a whole plate date, a make and a model (fifth read,
    /// 10 December 2026).
    /// </summary>
    public static bool Countable(GlassTreeQuery query)
    {
        ArgumentNullException.ThrowIfNull(query);
        return query.PlateYear is not null && query.PlateMonth is not null
            && query.Make is not null && query.Model is not null;
    }

    /// <summary>
    /// What the picker shows for the count Glass's gave, or null when it gave
    /// none: no month asks for one; no make or model chosen says to narrow the
    /// choices ("Same line for both", operator, 10 December 2026), told apart
    /// from no match by the filters, not by the count; no count or none says no
    /// vehicle matches; and more than Pegasus lists (Glass's has no cap) says
    /// to narrow the choices.
    /// </summary>
    public static GlassTreeAnswer Answer(GlassTreeQuery query, long? count)
    {
        ArgumentNullException.ThrowIfNull(query);
        // A missing year is asked for first ("A year line beside it",
        // operator, 10 December 2026), then a missing month.
        if (query.PlateYear is null)
        {
            return GlassTreeAnswer.YearNeeded;
        }
        if (query.PlateMonth is null)
        {
            return GlassTreeAnswer.MonthNeeded;
        }
        if (query.Make is null || query.Model is null)
        {
            return GlassTreeAnswer.TooMany;
        }

        return count switch
        {
            null or <= 0 => GlassTreeAnswer.None,
            > TreeListLimit => GlassTreeAnswer.TooMany,
            _ => GlassTreeAnswer.List,
        };
    }

    /// <summary>
    /// The row already chosen: the kept vehicle's, when the list holds it. A
    /// single row is never chosen for the Engineer.
    /// </summary>
    public static string? Chosen(IReadOnlyList<GlassTreeRow> rows, GlassVehicleChoice? kept)
    {
        ArgumentNullException.ThrowIfNull(rows);
        return kept is not null && rows.Any(row => string.Equals(row.NatCode, kept.NatCode, StringComparison.Ordinal))
            ? kept.NatCode
            : null;
    }

    /// <summary>
    /// The row a pick names, from the list Glass's gave for the pick's own
    /// filters: exactly one row with that type number, or none.
    /// </summary>
    public static GlassTreeRow? PickedRow(IReadOnlyList<GlassTreeRow> rows, string natCode)
    {
        ArgumentNullException.ThrowIfNull(rows);
        var matches = rows.Where(row => string.Equals(row.NatCode, natCode, StringComparison.Ordinal)).Take(2).ToList();
        return matches.Count == 1 ? matches[0] : null;
    }

    private static string Words(string? value) =>
        string.Join(' ', (value ?? string.Empty)
            .Replace('_', ' ')
            .Replace('-', ' ')
            .Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
}
