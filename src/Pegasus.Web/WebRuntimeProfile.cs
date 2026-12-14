namespace Pegasus.Web;

/// <summary>
/// The single owner of the Web's runtime-profile configuration key and its
/// <c>DevelopmentOffline</c> check, shared by <c>Program.cs</c>,
/// <c>DevelopmentOfflineInitialization</c> and the shell banner.
/// </summary>
public static class WebRuntimeProfile
{
    public const string ConfigurationKey = "Runtime:Profile";

    public const string DevelopmentOffline = "DevelopmentOffline";

    public const string Production = "Production";

    /// <summary>
    /// Whether this host is running the <c>DevelopmentOffline</c> profile in
    /// the Development environment. Returns <see langword="false"/> when the
    /// configuration key is absent.
    /// </summary>
    public static bool IsDevelopmentOffline(IHostEnvironment environment, IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(environment);
        ArgumentNullException.ThrowIfNull(configuration);
        return environment.IsDevelopment()
            && IsDevelopmentOfflineValue(configuration[ConfigurationKey]);
    }

    public static bool IsDevelopmentOfflineValue(string? profile) =>
        string.Equals(profile, DevelopmentOffline, StringComparison.Ordinal);
}
