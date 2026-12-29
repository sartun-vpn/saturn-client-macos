using Saturn.Core.Platform;

namespace Saturn.Platform.Mac;

/// <summary>Standard macOS application storage paths (~/Library/Application Support/Saturn).</summary>
public static class MacAppPaths
{
    public const string DefaultFolderName = "Saturn";

    public static AppPaths CreateDefault(string? bundledEngineDirectory = null)
    {
        var overrideRoot = Environment.GetEnvironmentVariable("SATURN_HOME");
        var userHome = MacUserContext.ResolveUserHome(MacUserContext.IsElevated)
                       ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var root = !string.IsNullOrWhiteSpace(overrideRoot)
            ? overrideRoot
            : Path.Combine(
                userHome,
                "Library",
                "Application Support",
                DefaultFolderName);

        var engineDir = bundledEngineDirectory
                        ?? Path.Combine(AppContext.BaseDirectory, "engine");

        return new AppPaths(root, engineDir);
    }
}
