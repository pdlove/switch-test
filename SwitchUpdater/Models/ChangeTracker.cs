namespace SwitchUpdater.Models;

/// <summary>Global change counter so the web UI only gets a new snapshot when something changed.</summary>
public static class ChangeTracker
{
    private static long _version;
    public static long Version => Interlocked.Read(ref _version);
    public static void Bump() => Interlocked.Increment(ref _version);
}
