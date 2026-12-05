using System.Collections.Concurrent;
using System.Diagnostics;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.Loader;
using Godot;
using MegaCrit.Sts2.Core.Bindings.MegaSpine;
using MegaCrit.Sts2.Core.Entities.Creatures;
using MegaCrit.Sts2.Core.ValueProps;

namespace StS2Mono.GameFixes;

/// <summary>
/// Preserves original mod file locations for assemblies rewritten into Documents/mods/.sts2compat_cache/
/// and routes dynamic multi-version loader calls (RitsuLib, MpLib, LustTravel2, Aemeath, Denia, etc.)
/// through ModCompatRewriter automatically.
/// </summary>
public static class CompatAssemblyBridge
{
    private static readonly ConcurrentDictionary<string, string> CachedDllToOriginal = new(StringComparer.OrdinalIgnoreCase);
    private static readonly ConcurrentDictionary<string, string> CachedDirToOriginalDir = new(StringComparer.OrdinalIgnoreCase);
    private static readonly ConditionalWeakTable<Assembly, string> AssemblyToOriginalPath = new();

    public static void RegisterAdaptedPath(string originalDllPath, string cachedDllPath)
    {
        if (string.IsNullOrWhiteSpace(originalDllPath) || string.IsNullOrWhiteSpace(cachedDllPath))
            return;

        string normOrig = NormalizeSeparators(originalDllPath);
        string normCached = NormalizeSeparators(cachedDllPath);
        if (string.Equals(normOrig, normCached, StringComparison.OrdinalIgnoreCase))
            return;

        CachedDllToOriginal[normCached] = normOrig;

        string? origDir = Path.GetDirectoryName(normOrig);
        string? cachedDir = Path.GetDirectoryName(normCached);
        if (!string.IsNullOrWhiteSpace(origDir) && !string.IsNullOrWhiteSpace(cachedDir))
        {
            CachedDirToOriginalDir[TrimTrailingSlash(NormalizeSeparators(cachedDir))] =
                TrimTrailingSlash(NormalizeSeparators(origDir));
        }
    }

    public static void RegisterLoadedAssembly(Assembly? assembly, string originalDllPath)
    {
        if (assembly == null || string.IsNullOrWhiteSpace(originalDllPath))
            return;

        string normOrig = NormalizeSeparators(originalDllPath);
        AssemblyToOriginalPath.Remove(assembly);
        AssemblyToOriginalPath.Add(assembly, normOrig);

        if (!string.IsNullOrEmpty(assembly.Location))
            RegisterAdaptedPath(normOrig, assembly.Location);
    }

    public static string GetLocation(Assembly? assembly)
    {
        if (assembly == null)
            return "";
        if (AssemblyToOriginalPath.TryGetValue(assembly, out string? mapped) && !string.IsNullOrEmpty(mapped))
            return mapped;

        string loc = assembly.Location;
        if (string.IsNullOrEmpty(loc))
            return loc;

        string norm = NormalizeSeparators(loc);
        if (CachedDllToOriginal.TryGetValue(norm, out string? orig))
            return orig;

        return loc;
    }

    public static string? GetCodeBase(Assembly? assembly)
    {
        string loc = GetLocation(assembly);
        if (!string.IsNullOrEmpty(loc))
        {
            try
            {
                return new Uri(loc).AbsoluteUri;
            }
            catch
            {
                // Fall back to runtime CodeBase.
            }
        }
#pragma warning disable SYSLIB0012
        return assembly?.CodeBase;
#pragma warning restore SYSLIB0012
    }

    public static string GetModuleFullyQualifiedName(Module? module)
    {
        if (module == null)
            return "";
        string loc = GetLocation(module.Assembly);
        if (!string.IsNullOrEmpty(loc))
            return loc;
        return module.FullyQualifiedName;
    }

    public static string? GetOriginalDirectory(Assembly? assembly)
    {
        string loc = GetLocation(assembly);
        return string.IsNullOrEmpty(loc) ? null : Path.GetDirectoryName(loc);
    }

    /// <summary>
    /// If a mod (directly or via reflection on Assembly.Location) constructs a path inside
    /// .sts2compat_cache/&lt;mod&gt;/&lt;hash&gt;/..., transparently remaps it to the original mod folder
    /// so sibling manifests (ritsulib-variants.manifest, variants.manifest, lib/, variants/) resolve cleanly.
    /// </summary>
    public static string? TryRemapCachePath(string normalizedPath)
    {
        if (string.IsNullOrWhiteSpace(normalizedPath) || CachedDirToOriginalDir.IsEmpty)
            return null;
        if (!normalizedPath.Contains(ModControlStore.CacheFolderName, StringComparison.OrdinalIgnoreCase))
            return null;
        if (normalizedPath.EndsWith(".compat.json", StringComparison.OrdinalIgnoreCase))
            return null;

        string trimmed = TrimTrailingSlash(normalizedPath);
        foreach (KeyValuePair<string, string> pair in CachedDirToOriginalDir)
        {
            string cachePrefix = pair.Key;
            if (string.Equals(trimmed, cachePrefix, StringComparison.OrdinalIgnoreCase))
                return pair.Value;

            if (normalizedPath.StartsWith(cachePrefix + "/", StringComparison.OrdinalIgnoreCase))
            {
                // Do not remap the cached rewritten DLL itself when our own loader opens it.
                if (CachedDllToOriginal.ContainsKey(normalizedPath))
                    return null;

                string relative = normalizedPath[(cachePrefix.Length + 1)..];
                return pair.Value + "/" + relative;
            }
        }
        return null;
    }

    public static Assembly LoadFromAssemblyPath(AssemblyLoadContext context, string assemblyPath)
    {
        string realPath = CompatFileIo.NormalizeReadPath(assemblyPath);
        string modId = ModCompatibility.GetActiveModIdOrFallback(Path.GetFileNameWithoutExtension(realPath));
        CompatRewriteResult rewrite = ModCompatRewriter.PrepareAssembly(modId, realPath);
        ModCompatibility.MergeRewriteIntoReport(modId, rewrite);
        if (rewrite.WasRewritten)
        {
            RegisterAdaptedPath(realPath, rewrite.LoadedPath);
            Console.WriteLine($"[StS2Mono] AutoCompat adapted dynamic variant DLL for '{modId}' ({rewrite.RewriteCount} edits, cache={rewrite.FromCache}): {Path.GetFileName(realPath)}");
        }
        Assembly loaded = context.LoadFromAssemblyPath(rewrite.LoadedPath);
        RegisterLoadedAssembly(loaded, realPath);
        CompatGodotScriptRegistrar.TryRegisterAssemblyScripts(loaded);
        return loaded;
    }

    public static Assembly LoadFrom(string assemblyFile)
    {
        string realPath = CompatFileIo.NormalizeReadPath(assemblyFile);
        string modId = ModCompatibility.GetActiveModIdOrFallback(Path.GetFileNameWithoutExtension(realPath));
        CompatRewriteResult rewrite = ModCompatRewriter.PrepareAssembly(modId, realPath);
        ModCompatibility.MergeRewriteIntoReport(modId, rewrite);
        if (rewrite.WasRewritten)
        {
            RegisterAdaptedPath(realPath, rewrite.LoadedPath);
            Console.WriteLine($"[StS2Mono] AutoCompat adapted dynamic LoadFrom DLL for '{modId}' ({rewrite.RewriteCount} edits, cache={rewrite.FromCache}): {Path.GetFileName(realPath)}");
        }
        Assembly loaded = Assembly.LoadFrom(rewrite.LoadedPath);
        RegisterLoadedAssembly(loaded, realPath);
        CompatGodotScriptRegistrar.TryRegisterAssemblyScripts(loaded);
        return loaded;
    }

    public static Assembly LoadFile(string path)
    {
        string realPath = CompatFileIo.NormalizeReadPath(path);
        string modId = ModCompatibility.GetActiveModIdOrFallback(Path.GetFileNameWithoutExtension(realPath));
        CompatRewriteResult rewrite = ModCompatRewriter.PrepareAssembly(modId, realPath);
        ModCompatibility.MergeRewriteIntoReport(modId, rewrite);
        if (rewrite.WasRewritten)
        {
            RegisterAdaptedPath(realPath, rewrite.LoadedPath);
            Console.WriteLine($"[StS2Mono] AutoCompat adapted dynamic LoadFile DLL for '{modId}' ({rewrite.RewriteCount} edits, cache={rewrite.FromCache}): {Path.GetFileName(realPath)}");
        }
        Assembly loaded = Assembly.LoadFile(rewrite.LoadedPath);
        RegisterLoadedAssembly(loaded, realPath);
        CompatGodotScriptRegistrar.TryRegisterAssemblyScripts(loaded);
        return loaded;
    }

    public static Assembly LoadFromStream(AssemblyLoadContext context, Stream assembly) =>
        LoadFromStream(context, assembly, null);

    public static Assembly LoadFromStream(AssemblyLoadContext context, Stream assembly, Stream? assemblySymbols)
    {
        byte[] raw = ReadStreamToBytes(assembly);
        string modId = ModCompatibility.GetActiveModIdOrFallback("stream-mod");
        (byte[] finalBytes, CompatRewriteResult rewrite) = ModCompatRewriter.PrepareAssemblyBytes(modId, raw);
        ModCompatibility.MergeRewriteIntoReport(modId, rewrite);
        Assembly loaded;
        if (rewrite.WasRewritten)
        {
            Console.WriteLine($"[StS2Mono] AutoCompat adapted streamed DLL for '{modId}' ({rewrite.RewriteCount} edits, cache={rewrite.FromCache})");
            using var ms = new MemoryStream(finalBytes, writable: false);
            loaded = context.LoadFromStream(ms);
        }
        else
        {
            using var origMs = new MemoryStream(raw, writable: false);
            loaded = assemblySymbols != null
                ? context.LoadFromStream(origMs, assemblySymbols)
                : context.LoadFromStream(origMs);
        }
        CompatGodotScriptRegistrar.TryRegisterAssemblyScripts(loaded);
        return loaded;
    }

    public static Assembly LoadBytes(byte[] rawAssembly) => LoadBytes(rawAssembly, null);

    public static Assembly LoadBytes(byte[] rawAssembly, byte[]? rawSymbolStore)
    {
        string modId = ModCompatibility.GetActiveModIdOrFallback("mem-mod");
        (byte[] finalBytes, CompatRewriteResult rewrite) = ModCompatRewriter.PrepareAssemblyBytes(modId, rawAssembly);
        ModCompatibility.MergeRewriteIntoReport(modId, rewrite);
        Assembly loaded;
        if (rewrite.WasRewritten)
        {
            Console.WriteLine($"[StS2Mono] AutoCompat adapted in-memory DLL for '{modId}' ({rewrite.RewriteCount} edits, cache={rewrite.FromCache})");
            loaded = Assembly.Load(finalBytes);
        }
        else
        {
            loaded = rawSymbolStore != null ? Assembly.Load(rawAssembly, rawSymbolStore) : Assembly.Load(rawAssembly);
        }
        CompatGodotScriptRegistrar.TryRegisterAssemblyScripts(loaded);
        return loaded;
    }

    private static byte[] ReadStreamToBytes(Stream stream)
    {
        if (stream is MemoryStream ms && ms.Position == 0)
            return ms.ToArray();
        using var copy = new MemoryStream();
        stream.CopyTo(copy);
        return copy.ToArray();
    }

    private static string NormalizeSeparators(string path) => path.Replace('\\', '/');

    private static string TrimTrailingSlash(string path) =>
        path.Length > 1 ? path.TrimEnd('/') : path;
}

/// <summary>
/// Cross-platform IO helpers targeted by ModCompatRewriter so mods compiled for Windows
/// tolerate backslashes, case-sensitive APFS lookups, cache-directory remapping, and read-only iOS app bundle paths.
/// </summary>
public static class CompatFileIo
{
    public static string NormalizeReadPath(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return path;

        string normalized = path.Replace('\\', '/');
        string? remapped = CompatAssemblyBridge.TryRemapCachePath(normalized);
        if (remapped != null)
            normalized = remapped;

        if (File.Exists(normalized) || Directory.Exists(normalized))
            return normalized;

        // Under standalone iOS sideloading (ESign / AltStore / Sideloadly), <bundle>.app is read-only
        // so <bundle>.app/mods cannot be symlinked. Remap any missing .app/mods/... lookup to Documents/mods/...
        if (OperatingSystem.IsIOS())
        {
            const string marker = ".app/mods";
            int markerIdx = normalized.IndexOf(marker, StringComparison.OrdinalIgnoreCase);
            if (markerIdx >= 0)
            {
                int after = markerIdx + marker.Length;
                if (after == normalized.Length)
                {
                    normalized = ModControlStore.ModsDir.Replace('\\', '/');
                    if (Directory.Exists(normalized))
                        return normalized;
                }
                else if (normalized[after] == '/')
                {
                    string rel = normalized[(after + 1)..];
                    string candidate = Path.Combine(ModControlStore.ModsDir, rel).Replace('\\', '/');
                    if (File.Exists(candidate) || Directory.Exists(candidate))
                        return candidate;
                    normalized = candidate;
                }
            }
        }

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
        string? remapped = CompatAssemblyBridge.TryRemapCachePath(normalized);
        if (remapped != null)
            normalized = remapped;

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
    public static string[] ReadAllLines(string path) => File.ReadAllLines(NormalizeReadPath(path));
    public static string[] ReadAllLines(string path, System.Text.Encoding encoding) => File.ReadAllLines(NormalizeReadPath(path), encoding);
    public static byte[] ReadAllBytes(string path) => File.ReadAllBytes(NormalizeReadPath(path));
    public static FileStream OpenRead(string path) => File.OpenRead(NormalizeReadPath(path));
    public static StreamReader OpenText(string path) => File.OpenText(NormalizeReadPath(path));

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
    public static string[] GetDirectories(string path, string searchPattern, SearchOption searchOption) =>
        Directory.GetDirectories(NormalizeReadPath(path), searchPattern, searchOption);

    public static IEnumerable<string> EnumerateFiles(string path) => Directory.EnumerateFiles(NormalizeReadPath(path));
    public static IEnumerable<string> EnumerateFiles(string path, string searchPattern) => Directory.EnumerateFiles(NormalizeReadPath(path), searchPattern);
    public static IEnumerable<string> EnumerateFiles(string path, string searchPattern, SearchOption searchOption) =>
        Directory.EnumerateFiles(NormalizeReadPath(path), searchPattern, searchOption);

    public static IEnumerable<string> EnumerateDirectories(string path) => Directory.EnumerateDirectories(NormalizeReadPath(path));
    public static IEnumerable<string> EnumerateDirectories(string path, string searchPattern) => Directory.EnumerateDirectories(NormalizeReadPath(path), searchPattern);
    public static IEnumerable<string> EnumerateDirectories(string path, string searchPattern, SearchOption searchOption) =>
        Directory.EnumerateDirectories(NormalizeReadPath(path), searchPattern, searchOption);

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
    /// Signals to RitsuLib's PatchInliningGuard that StS2Mono protects game/mod methods from interpreter inlining.
    /// </summary>
    public static bool IsStS2MonoInterpreterReady()
    {
        if (!string.Equals(System.Environment.GetEnvironmentVariable("STS2MONO_LOADED"), "1", StringComparison.Ordinal))
            return false;
        return string.Equals(System.Environment.GetEnvironmentVariable("STS2MONO_SELECTIVE_INLINE"), "1", StringComparison.Ordinal)
            || string.Equals(System.Environment.GetEnvironmentVariable("MONO_INTERPRETER_OPTIONS"), "-inline", StringComparison.Ordinal);
    }

    public static bool InterpreterInliningAlreadyDisabled(MethodBase? _) => true;

    /// <summary>
    /// Allows skin mods whose Spine character-select backgrounds bundle multiple animations
    /// (e.g. ClaudeFool with 2, KaguyaSilentRavenSkin with 6) to play cleanly instead of
    /// crashing NSpineAutoPlayer._Ready() with InvalidOperationException.
    /// </summary>
    public static void PlayAutoSpineAnimation(MegaSprite? sprite, MegaAnimationState? animState)
    {
        if (sprite == null || animState == null)
            return;
        IReadOnlyList<string>? anims = sprite.GetSkeleton()?.GetData()?.GetAnimationNames();
        if (anims == null || anims.Count == 0)
            return;

        string chosen = SelectAutoSpineAnimation(anims);
        animState.SetAnimation(chosen, true, 0);
    }

    internal static string SelectAutoSpineAnimation(IReadOnlyList<string> anims)
    {
        if (anims.Count == 1)
            return anims[0];

        string[] exactOrder = ["idle", "idle_loop", "loop", "animation", "default"];
        foreach (string candidate in exactOrder)
        {
            for (int i = 0; i < anims.Count; i++)
            {
                if (string.Equals(anims[i], candidate, StringComparison.OrdinalIgnoreCase))
                    return anims[i];
            }
        }
        for (int i = 0; i < anims.Count; i++)
        {
            if (anims[i].Contains("idle", StringComparison.OrdinalIgnoreCase)
                || anims[i].Contains("loop", StringComparison.OrdinalIgnoreCase))
                return anims[i];
        }
        return anims[0];
    }

    /// <summary>
    /// No-op on iOS where DisplayServer does not support custom mouse cursors, eliminating
    /// thousands of per-frame "Custom cursor shape not supported" log warnings from cursor mods (e.g. Denia).
    /// </summary>
    public static void SetCustomMouseCursorSafe(Resource? image, Input.CursorShape shape, Vector2? hotspot)
    {
        if (OperatingSystem.IsIOS())
            return;
        Input.SetCustomMouseCursor(image, shape, hotspot);
    }

    public static void CursorSetCustomImageSafe(Resource? cursor, DisplayServer.CursorShape shape, Vector2? hotspot)
    {
        if (OperatingSystem.IsIOS())
            return;
        DisplayServer.CursorSetCustomImage(cursor, shape, hotspot);
    }

    /// <summary>
    /// Bounds-safe replacement for OsDebugInfo.FormatBytes when iOS sandbox denies vm.pagesize/swapusage
    /// and Godot returns -1 cast to ulong.MaxValue.
    /// </summary>
    public static string FormatBytesSafe(ulong bytes)
    {
        if (bytes == ulong.MaxValue)
            return "N/A";
        string[] suffixes = ["B", "KB", "MB", "GB", "TB", "PB", "EB"];
        int idx = 0;
        decimal value = bytes;
        while (idx < suffixes.Length - 1 && Math.Round(value / 1024m) >= 1m)
        {
            value /= 1024m;
            idx++;
        }
        return $"{value:n1}{suffixes[idx]}";
    }
}

/// <summary>
/// Automatically registers Godot C# scripts ([AssemblyHasScriptsAttribute] / [ScriptPathAttribute])
/// from mod assemblies and dynamically loaded multi-version sub-assemblies into Godot's
/// ScriptManagerBridge so .tscn/.tres/.gd preload("res://...cs") VFX &amp; custom nodes work even
/// without RitsuLib. Safe and idempotent (PathScriptTypeBiMap uses TryAdd).
/// </summary>
public static class CompatGodotScriptRegistrar
{
    private static readonly ConditionalWeakTable<Assembly, object> RegisteredAssemblies = new();
    private static readonly FieldInfo? NativeFuncsInitializedField =
        typeof(Godot.NativeInterop.NativeFuncs).GetField("initialized", BindingFlags.Static | BindingFlags.NonPublic);
    private static readonly MethodInfo? LookupScriptsMethod =
        typeof(Godot.Bridge.ScriptManagerBridge).GetMethod(
            "LookupScriptsInAssembly",
            BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic,
            null,
            new[] { typeof(Assembly) },
            null);

    private static bool IsGodotRuntimeInitialized()
    {
        try
        {
            return NativeFuncsInitializedField != null && NativeFuncsInitializedField.GetValue(null) is true;
        }
        catch
        {
            return false;
        }
    }

    public static bool TryRegisterAssemblyScripts(Assembly? assembly)
    {
        if (assembly == null || assembly.IsDynamic || LookupScriptsMethod == null)
            return false;
        if (!IsGodotRuntimeInitialized())
            return false;
        if (RegisteredAssemblies.TryGetValue(assembly, out _))
            return false;

        try
        {
            if (!assembly.IsDefined(typeof(Godot.AssemblyHasScriptsAttribute), inherit: false))
            {
                RegisteredAssemblies.AddOrUpdate(assembly, new object());
                return false;
            }

            RegisteredAssemblies.AddOrUpdate(assembly, new object());
            LookupScriptsMethod.Invoke(null, new object[] { assembly });
            Console.WriteLine($"[StS2Mono] Registered Godot C# scripts for mod assembly '{assembly.GetName().Name}'");
            return true;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[StS2Mono] Godot C# script registration skipped for '{assembly.GetName().Name}': {ex.GetType().Name}: {ex.Message}");
            return false;
        }
    }
}

/// <summary>
/// Transparent iOS Metal RenderingDevice compatibility shims targeted by ModCompatRewriter.
/// Apple Metal GPUs (Apple1-Apple9) do not support read_write access on MTLPixelFormatRG11B10Float
/// (B10G11R11UfloatPack32 / GLSL r11f_g11f_b10f) or MTLPixelFormatRGB10A2Unorm (rgb10_a2), which
/// causes custom CompositorEffect / compute bloom shaders (such as Valencina's NativeBloomEffect)
/// to fail pipeline compilation or validation on iOS. Promoting these storage formats consistently to
/// R16G16B16A16Sfloat (rgba16f, supported by Metal Read-Write Tier 2 on all modern Apple GPUs)
/// restores full HDR bloom and compute VFX fidelity on iOS Metal.
/// </summary>
public static class CompatRenderingShims
{
    private static int loggedShaderPromotion;
    private static int loggedTexturePromotion;

    public static bool ForceMetalCompatForTesting { get; set; }

    private static bool ShouldApplyMetalCompat => OperatingSystem.IsIOS() || ForceMetalCompatForTesting;

    public static bool TrySanitizeComputeGlslForMetal(string source, out string sanitized)
    {
        sanitized = source;
        if (string.IsNullOrEmpty(source))
            return false;

        bool hasR11 = source.Contains("r11f_g11f_b10f", StringComparison.Ordinal);
        bool hasRgb10 = source.Contains("rgb10_a2", StringComparison.Ordinal);
        if (!hasR11 && !hasRgb10)
            return false;

        bool changed = false;
        string[] lines = source.Split('\n');
        for (int i = 0; i < lines.Length; i++)
        {
            string line = lines[i];
            if (!line.Contains("image", StringComparison.Ordinal) || !line.Contains("layout", StringComparison.Ordinal))
                continue;

            if (line.Contains("r11f_g11f_b10f", StringComparison.Ordinal))
            {
                lines[i] = line.Replace("r11f_g11f_b10f", "rgba16f", StringComparison.Ordinal);
                changed = true;
            }
            else if (line.Contains("rgb10_a2", StringComparison.Ordinal)
                && !line.Contains("writeonly", StringComparison.Ordinal))
            {
                lines[i] = line.Replace("rgb10_a2", "rgba16f", StringComparison.Ordinal);
                changed = true;
            }
        }

        if (!changed)
            return false;

        sanitized = string.Join('\n', lines);
        return true;
    }

    public static RDShaderSpirV ShaderCompileSpirVFromSource(
        RenderingDevice rd,
        RDShaderSource shaderSource,
        bool allowCache = true)
    {
        if (ShouldApplyMetalCompat && shaderSource != null)
        {
            string? origCompute = shaderSource.SourceCompute;
            if (!string.IsNullOrEmpty(origCompute) && TrySanitizeComputeGlslForMetal(origCompute, out string patchedCompute))
            {
                if (System.Threading.Interlocked.Exchange(ref loggedShaderPromotion, 1) == 0)
                    Console.WriteLine("[StS2Mono] Metal RD compat: promoted compute storage image format (r11f_g11f_b10f/rgb10_a2 -> rgba16f)");

                shaderSource.SourceCompute = patchedCompute;
                try
                {
                    return rd.ShaderCompileSpirVFromSource(shaderSource, allowCache);
                }
                finally
                {
                    shaderSource.SourceCompute = origCompute;
                }
            }
        }

        return rd.ShaderCompileSpirVFromSource(shaderSource, allowCache);
    }

    public static bool TextureIsFormatSupportedForUsage(
        RenderingDevice rd,
        RenderingDevice.DataFormat format,
        RenderingDevice.TextureUsageBits usageFlags)
    {
        if (ShouldApplyMetalCompat
            && format == RenderingDevice.DataFormat.B10G11R11UfloatPack32
            && (usageFlags & RenderingDevice.TextureUsageBits.StorageBit) != 0)
        {
            return rd.TextureIsFormatSupportedForUsage(RenderingDevice.DataFormat.R16G16B16A16Sfloat, usageFlags);
        }

        return rd.TextureIsFormatSupportedForUsage(format, usageFlags);
    }

    public static Rid TextureCreate(
        RenderingDevice rd,
        RDTextureFormat format,
        RDTextureView view,
        Godot.Collections.Array<byte[]>? data = null)
    {
        if (ShouldApplyMetalCompat
            && format != null
            && format.Format == RenderingDevice.DataFormat.B10G11R11UfloatPack32
            && (format.UsageBits & RenderingDevice.TextureUsageBits.StorageBit) != 0
            && (data == null || data.Count == 0))
        {
            if (System.Threading.Interlocked.Exchange(ref loggedTexturePromotion, 1) == 0)
                Console.WriteLine("[StS2Mono] Metal RD compat: promoted B10G11R11 storage texture to R16G16B16A16Sfloat");

            RenderingDevice.DataFormat orig = format.Format;
            format.Format = RenderingDevice.DataFormat.R16G16B16A16Sfloat;
            try
            {
                return rd.TextureCreate(format, view, data);
            }
            finally
            {
                format.Format = orig;
            }
        }

        return rd.TextureCreate(format, view, data);
    }
}
