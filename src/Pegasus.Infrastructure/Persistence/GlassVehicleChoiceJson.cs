using System.Text.Json;
using Pegasus.Core.Assessment;

namespace Pegasus.Infrastructure.Persistence;

/// <summary>
/// The stored form of a Case's kept Glass's vehicle: the row and the filters it
/// was listed under. The registration is its own column.
/// </summary>
internal static class GlassVehicleChoiceJson
{
    private static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web);

    public static string Write(GlassVehicleChoice choice)
    {
        ArgumentNullException.ThrowIfNull(choice);
        return JsonSerializer.Serialize(new Stored(choice.NatCode, choice.TypeId, choice.Query), Options);
    }

    /// <summary>The kept vehicle, or null when the stored form cannot be read.</summary>
    public static GlassVehicleChoice? Read(string registration, string json)
    {
        try
        {
            return JsonSerializer.Deserialize<Stored>(json, Options) is { NatCode: { Length: > 0 } natCode, TypeId: { Length: > 0 } typeId, Query: { } query }
                ? new GlassVehicleChoice(registration, natCode, typeId, query)
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private sealed record Stored(string? NatCode, string? TypeId, GlassTreeQuery? Query);
}
