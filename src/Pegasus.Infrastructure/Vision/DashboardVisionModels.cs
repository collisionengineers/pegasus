using System.Reflection;
using System.Text.Json;

namespace Pegasus.Infrastructure.Vision;

/// <summary>Hash-pinned local models for the dashboard reader; no runtime download.</summary>
internal sealed record DashboardVisionModels(byte[] Detection, byte[] Recognition)
{
    private const string Prefix = "Pegasus.Infrastructure.Vision.Models.";
    private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNameCaseInsensitive = true };

    public static DashboardVisionModels LoadVerified()
    {
        var assembly = typeof(DashboardVisionModels).Assembly;
        var manifest = JsonSerializer.Deserialize<Manifest>(Read(assembly, Prefix + "dashboard-models-manifest.json"), JsonOptions)
            ?? throw new VisionModelIntegrityException("The dashboard model manifest is empty.");
        byte[]? detection = null;
        byte[]? recognition = null;
        foreach (var model in manifest.Models)
        {
            var bytes = VisionModelSet.VerifyModel(model.Name, Read(assembly, Prefix + model.Name), model.Sha256);
            if (model.Role == "text-detection") detection = bytes;
            if (model.Role == "text-recognition") recognition = bytes;
        }

        return detection is null || recognition is null
            ? throw new VisionModelIntegrityException("The dashboard model manifest lacks a detector or recogniser.")
            : new(detection, recognition);
    }

    private static byte[] Read(Assembly assembly, string name)
    {
        using var stream = assembly.GetManifestResourceStream(name)
            ?? throw new VisionModelIntegrityException($"Embedded vision resource '{name}' is missing.");
        var bytes = new byte[stream.Length];
        stream.ReadExactly(bytes);
        return bytes;
    }

    private sealed record Manifest(IReadOnlyList<Model> Models);
    private sealed record Model(string Name, string Role, string Sha256);
}
