using Godot;
using MegaCrit.Sts2.Core.Nodes.Rooms;

namespace StS2Mono.GameFixes;

public static class CombatAssetWarmup
{
    private const long MaxTextureBytes = 4 * 1024 * 1024;
    private const long MaxTotalBytes = 16 * 1024 * 1024;
    private const int MaxTextures = 12;
    private static readonly Dictionary<string, (long Bytes, long LastSeen)> Recent = new(StringComparer.Ordinal);
    private static long stamp;

    public static bool Enabled { get; set; } = true;

    public static void Reset() => Recent.Clear();

    public static void RememberMiss(string path, Resource? resource)
    {
        if (!OperatingSystem.IsIOS() || !Enabled || !path.StartsWith("res://", StringComparison.Ordinal)
            || resource is not Texture2D texture || resource is AtlasTexture
            || OS.GetThreadCallerId() != OS.GetMainThreadId()
            || NCombatRoom.Instance is not { } room || !GodotObject.IsInstanceValid(room) || !room.IsVisibleInTree())
            return;

        RememberTexture(path, texture.GetWidth(), texture.GetHeight());
    }

    private static void RememberTexture(string path, int width, int height)
    {
        long bytes = (long)width * height * 4;
        if (bytes <= 0 || bytes > MaxTextureBytes)
            return;

        Recent[path] = (bytes, ++stamp);
        while (Recent.Count > MaxTextures || Recent.Values.Sum(entry => entry.Bytes) > MaxTotalBytes)
            Recent.Remove(Recent.MinBy(entry => entry.Value.LastSeen).Key);
    }

    public static IEnumerable<string> ExtendCombatPaths(IEnumerable<string> paths)
    {
        if (!OperatingSystem.IsIOS() || !Enabled || Recent.Count == 0)
            return paths;

        string[] candidates = Recent.Keys.Where(path => ResourceLoader.Exists(path, "Texture2D")).ToArray();
        if (candidates.Length > 0)
            GD.Print($"[StS2Mono] Combat texture warmup: {candidates.Length} candidates from earlier rooms");
        return paths.Concat(candidates);
    }
}
