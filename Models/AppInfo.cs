namespace FSRestore.Models;

public sealed record OpenAppInfo(string ProcessName, string? ProcessPath, string FriendlyName)
{
    public string DisplayName => FriendlyName;
}

public enum RecoveryMethod
{
    // The original, proven mode: restore to the current monitor work area.
    Stable,

    // Restore the exact rectangle remembered before the game took focus.
    Snapshot,

    // Stable geometry, but triggered by Windows events and bounded retries
    // instead of a permanent polling timer.
    EventDriven,
}

public sealed class AppSettings
{
    public bool Enabled { get; set; } = true;
    public bool RunAtStartup { get; set; }
    public RecoveryMethod RecoveryMethod { get; set; } = RecoveryMethod.Stable;

    // Games: when one of these loses foreground / minimizes, restore targets.
    public List<string> GameProcesses { get; set; } = [];

    // Targets: these apps get restored to fullscreen after a game minimizes.
    public List<string> TargetProcesses { get; set; } = [];

    // Process name → exe path, captured when the app was running. Lets us
    // show icons/names for added processes even after they close.
    public Dictionary<string, string> KnownProcessPaths { get; set; } = new(StringComparer.OrdinalIgnoreCase);
}
