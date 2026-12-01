using System.Diagnostics;
using System.Reflection;
using Godot;
using MegaCrit.Sts2.Core.Entities.Creatures;
using MegaCrit.Sts2.Core.ValueProps;

namespace StS2Mono.GameFixes;

/// <summary>
/// Cross-platform IO helpers targeted by ModCompatRewriter so mods compiled for Windows
/// tolerate backslashes, case-sensitive APFS lookups, and read-only iOS app bundle paths.
/// </summary>
public static class CompatFileIo
{
    public static string NormalizeReadPath(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return path;

        string normalized = path.Replace('\\', '/');
        if (File.Exists(normalized) || Directory.Exists(normalized))
            return normalized;

        if (!OperatingSystem.IsWindows())
        {
            string? resolved = TryResolveCaseInsensitive(normalized);
            if (resolved != null)
                return resolved;
        }

        return normalized;
    }

    public static string NormalizeWritePath(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return path;

        string normalized = path.Replace('\\', '/');
        if (OperatingSystem.IsIOS() && normalized.Contains(".app/", StringComparison.OrdinalIgnoreCase))
        {
            string fileName = Path.GetFileName(normalized);
            string redirectDir = Path.Combine(ModControlStore.DocumentsDir, "mod-data");
            Directory.CreateDirectory(redirectDir);
            string redirected = Path.Combine(redirectDir, string.IsNullOrEmpty(fileName) ? "data.bin" : fileName);
            Console.WriteLine($"[StS2Mono] Redirected bundle write '{normalized}' -> '{redirected}'");
            return redirected;
        }

        string? dir = Path.GetDirectoryName(normalized);
        if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
        {
            string? resolvedDir = TryResolveCaseInsensitive(dir);
            if (resolvedDir != null)
                return Path.Combine(resolvedDir, Path.GetFileName(normalized));
        }

        return normalized;
    }

    public static bool FileExists(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return false;
        return File.Exists(NormalizeReadPath(path));
    }

    public static string ReadAllText(string path) => File.ReadAllText(NormalizeReadPath(path));
    public static string ReadAllText(string path, System.Text.Encoding encoding) => File.ReadAllText(NormalizeReadPath(path), encoding);
    public static byte[] ReadAllBytes(string path) => File.ReadAllBytes(NormalizeReadPath(path));
    public static FileStream OpenRead(string path) => File.OpenRead(NormalizeReadPath(path));

    public static void WriteAllText(string path, string? contents)
    {
        string target = NormalizeWritePath(path);
        EnsureParentDirectory(target);
        File.WriteAllText(target, contents);
    }

    public static void WriteAllText(string path, string? contents, System.Text.Encoding encoding)
    {
        string target = NormalizeWritePath(path);
        EnsureParentDirectory(target);
        File.WriteAllText(target, contents, encoding);
    }

    public static void WriteAllBytes(string path, byte[] bytes)
    {
        string target = NormalizeWritePath(path);
        EnsureParentDirectory(target);
        File.WriteAllBytes(target, bytes);
    }

    public static bool DirectoryExists(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return false;
        return Directory.Exists(NormalizeReadPath(path));
    }

    public static string[] GetFiles(string path) => Directory.GetFiles(NormalizeReadPath(path));
    public static string[] GetFiles(string path, string searchPattern) => Directory.GetFiles(NormalizeReadPath(path), searchPattern);
    public static string[] GetFiles(string path, string searchPattern, SearchOption searchOption) =>
        Directory.GetFiles(NormalizeReadPath(path), searchPattern, searchOption);

    public static string[] GetDirectories(string path) => Directory.GetDirectories(NormalizeReadPath(path));
    public static string[] GetDirectories(string path, string searchPattern) => Directory.GetDirectories(NormalizeReadPath(path), searchPattern);

    private static void EnsureParentDirectory(string filePath)
    {
        string? dir = Path.GetDirectoryName(filePath);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);
    }

    private static string? TryResolveCaseInsensitive(string path)
    {
        try
        {
            bool rooted = path.StartsWith('/');
            string[] parts = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length == 0)
                return null;

            string current = rooted ? "/" : ".";
            for (int i = 0; i < parts.Length; i++)
            {
                string part = parts[i];
                if (part == ".")
                    continue;
                if (part == "..")
                {
                    current = Path.Combine(current, "..");
                    continue;
                }

                string exact = Path.Combine(current, part);
                if (File.Exists(exact) || Directory.Exists(exact))
                {
                    current = exact;
                    continue;
                }

                if (!Directory.Exists(current))
                    return null;

                string? match = null;
                foreach (string entry in Directory.EnumerateFileSystemEntries(current))
                {
                    if (string.Equals(Path.GetFileName(entry), part, StringComparison.OrdinalIgnoreCase))
                    {
                        match = entry;
                        break;
                    }
                }

                if (match == null)
                    return null;
                current = match;
            }

            return current;
        }
        catch
        {
            return null;
        }
    }
}

public static class CompatDesktopShims
{
    public static Process? ProcessStart(string fileName)
    {
        HandleTarget(fileName);
        return null;
    }

    public static Process? ProcessStart(string fileName, string arguments)
    {
        HandleTarget(fileName);
        return null;
    }

    public static Process? ProcessStart(ProcessStartInfo? startInfo)
    {
        if (startInfo != null)
            HandleTarget(startInfo.FileName);
        return null;
    }

    private static void HandleTarget(string? target)
    {
        if (string.IsNullOrWhiteSpace(target))
            return;

        if (target.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
            || target.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            if (target.Contains("steamcommunity.com/app/2868840/workshop", StringComparison.OrdinalIgnoreCase)
                && WorkshopBridge.TryOpenWorkshopUI())
            {
                return;
            }
            try
            {
                OS.ShellOpen(target);
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[StS2Mono] Compat Process.Start URL fallback failed: {ex.Message}");
            }
            return;
        }

        Console.WriteLine($"[StS2Mono] Suppressed desktop Process.Start('{target}') on iOS");
    }
}

public static class CompatGameShims
{
    /// <summary>
    /// Adapts v0.111/v0.113 Creature.LoseHpInternal(decimal, ValueProp) -> DamageResult
    /// onto v0.114.0 Creature.LoseHpInternal(decimal, bool) -> HpLossResult.
    /// </summary>
    public static DamageResult LoseHpInternalCompat(Creature creature, decimal amount, ValueProp props)
    {
        HpLossResult result = creature.LoseHpInternal(amount, false);
        return new DamageResult(creature, props)
        {
            IntendedHpLoss = (int)Math.Clamp(amount, 0m, 999999999m),
            UnblockedDamage = result.hpLost,
            OverkillDamage = result.overkillAmount,
            WasTargetKilled = result.killed,
        };
    }

    /// <summary>
    /// Signals to RitsuLib's PatchInliningGuard that StS2Mono globally disables interpreter inlining.
    /// </summary>
    public static bool IsStS2MonoInterpreterReady()
    {
        return string.Equals(System.Environment.GetEnvironmentVariable("STS2MONO_LOADED"), "1", StringComparison.Ordinal)
            && string.Equals(System.Environment.GetEnvironmentVariable("MONO_INTERPRETER_OPTIONS"), "-inline", StringComparison.Ordinal);
    }

    public static bool InterpreterInliningAlreadyDisabled(MethodBase? _) => true;
}
