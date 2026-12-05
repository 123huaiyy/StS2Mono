using System.Reflection;
using System.Runtime.Loader;
using Godot;
using MegaCrit.Sts2.Core.Logging;
using MegaCrit.Sts2.Core.Modding;

namespace StS2Mono.GameFixes;

public static class ModCompatibility
{
    private static readonly object Sync = new();
    private static string? activeModId;
    private static Mod? activeMod;
    private static bool sessionPrepared;

    public static bool ShouldSkipDirectory(string? path) => ModControlStore.ShouldSkipDirectory(path);

    /// <summary>
    /// Resolves the active local mods directory on iOS.
    /// Under standalone certificate signers (ESign / 全能签 / 轻松签 / AltStore / SideStore / Sideloadly),
    /// the .app bundle is strictly read-only so bridge.m cannot create the &lt;app&gt;/mods symlink.
    /// Reading directly from Documents/mods ensures both LiveContainer and standalone sideloads discover
    /// local and Steam Workshop mods seamlessly (and matches Mono's "/Documents/mods/" mod path check).
    /// </summary>
    public static string ResolveModsDirectory(string defaultModsDir)
    {
        if (!OperatingSystem.IsIOS())
            return defaultModsDir;

        string docsMods = ModControlStore.ModsDir;
        try
        {
            if (!Directory.Exists(docsMods))
                Directory.CreateDirectory(docsMods);
        }
        catch
        {
            // Fall through to existence checks below.
        }

        if (!Directory.Exists(docsMods))
            return defaultModsDir;

        if (!Directory.Exists(defaultModsDir))
        {
            Log.Info($"[StS2Mono] App bundle mods path unavailable (read-only bundle / standalone sideload); using '{docsMods}'");
            return docsMods;
        }

        try
        {
            var bundleDir = new DirectoryInfo(defaultModsDir);
            if (bundleDir.LinkTarget != null)
                return docsMods;

            bool docsHasEntries = Directory.EnumerateFileSystemEntries(docsMods)
                .Any(p => !ShouldSkipDirectory(p));
            if (docsHasEntries || !Directory.EnumerateFileSystemEntries(defaultModsDir).Any())
                return docsMods;
        }
        catch
        {
            return docsMods;
        }

        return defaultModsDir;
    }

    /// <summary>
    /// Runs at the beginning of ModManager.Initialize / before directory scanning.
    /// Syncs Workshop symlinks and checks if the previous launch crashed while loading a mod.
    /// </summary>
    public static void PrepareModSession(ModSettings? settings, object? gameVersion)
    {
        lock (Sync)
        {
            if (sessionPrepared)
                return;
            sessionPrepared = true;
        }

        WorkshopBridge.SyncWorkshopModsBeforeDiscovery();
        ModControlStore.BeginSessionReport(gameVersion?.ToString() ?? "v0.114.0");
        ModCrashSentinel.CheckAndQuarantinePreviousCrash();

        ModControlConfig cfg = ModControlStore.LoadConfig(reload: true);
        if (settings != null && cfg.UserAuthorizedMods && !settings.PlayerAgreedToModLoading)
        {
            settings.PlayerAgreedToModLoading = true;
            Log.Info("[StS2Mono] Mod loading authorized via native Mod Manager");
        }
    }

    /// <summary>
    /// Runs at entry of ModManager.RemoveDisabledMods.
    /// Applies user toggles &amp; Crash Sentinel quarantine from Documents/mods_control.json
    /// and registers every discovered mod in Documents/mods_compat_report.json.
    /// </summary>
    public static void BeforeFilterMods(IReadOnlyList<Mod> mods, ModSettings? settings)
    {
        if (!sessionPrepared)
            PrepareModSession(settings, null);

        ModControlConfig cfg = ModControlStore.LoadConfig(reload: true);
        foreach (Mod mod in mods)
        {
            string modId = mod.manifest?.id ?? Path.GetFileName(mod.path ?? "unknown") ?? "unknown";
            ModCompatEntry entry = ModControlStore.GetOrCreateReportEntry(modId);
            entry.Name = string.IsNullOrWhiteSpace(mod.manifest?.name) ? modId : mod.manifest!.name!;
            entry.Version = mod.manifest?.version ?? "";
            entry.MinGameVersion = mod.manifest?.minGameVersion ?? "";
            entry.Path = mod.path ?? "";
            entry.Source = DetectModSource(mod);

            if (ModControlStore.TryGetQuarantine(modId, out QuarantinedModInfo? quarantine) && quarantine != null)
            {
                mod.state = ModLoadState.Disabled;
                entry.Status = "quarantined";
                entry.Summary = quarantine.Reason;
                if (!entry.Errors.Contains(quarantine.Reason))
                    entry.Errors.Add(quarantine.Reason);
                Log.Warn($"[StS2Mono] Skipping quarantined mod '{modId}': {quarantine.Reason}");
                continue;
            }

            if (ModControlStore.IsDisabledByUser(modId))
            {
                mod.state = ModLoadState.Disabled;
                entry.Status = "disabled";
                entry.Summary = "已在模组管理中关闭";
                Log.Info($"[StS2Mono] Skipping mod '{modId}' (disabled in mods_control.json)");
                continue;
            }

            if (settings != null && settings.IsModDisabled(mod))
            {
                entry.Status = "disabled";
                entry.Summary = "已在游戏设置中关闭";
                continue;
            }

            // Old-mod manifest relaxation when AutoCompat is enabled:
            // keep mod.manifest.minGameVersion recorded in our report, but don't block loading
            // if a mod declares an unparseable or out-of-range version string.
            if (cfg.AutoCompatEnabled && mod.manifest != null && mod.errors is { Count: > 0 })
            {
                entry.Warnings.Add("检测到旧版模组清单格式，已由自动兼容层接管加载");
            }
        }

        ModControlStore.FlushReport();
    }

    public static void BeginModLifecycle(Mod mod)
    {
        string modId = mod.manifest?.id ?? Path.GetFileName(mod.path ?? "unknown");
        lock (Sync)
        {
            activeMod = mod;
            activeModId = modId;
        }

        if (mod.state == ModLoadState.None)
            ModCrashSentinel.Enter(modId, mod.manifest?.name, "初始化检查");
    }

    public static void EndModLifecycle(Mod mod)
    {
        ModCrashSentinel.Leave();

        string modId = mod.manifest?.id ?? Path.GetFileName(mod.path ?? "unknown");
        ModCompatEntry entry = ModControlStore.GetOrCreateReportEntry(modId);
        entry.Name = string.IsNullOrWhiteSpace(mod.manifest?.name) ? modId : mod.manifest!.name!;
        entry.Version = mod.manifest?.version ?? entry.Version;
        entry.MinGameVersion = mod.manifest?.minGameVersion ?? entry.MinGameVersion;
        entry.Path = mod.path ?? entry.Path;
        entry.Source = DetectModSource(mod);

        if (entry.Status != "quarantined")
        {
            switch (mod.state)
            {
                case ModLoadState.Loaded:
                    if (entry.Rewrites > 0)
                    {
                        entry.Status = "adapted";
                        entry.Summary = $"已自动适配 {entry.Rewrites} 处兼容项并成功加载";
                    }
                    else if (entry.Warnings.Count > 0)
                    {
                        entry.Status = "warning";
                        entry.Summary = entry.Warnings[0];
                    }
                    else
                    {
                        entry.Status = "loaded";
                        entry.Summary = "运行正常";
                    }
                    break;
                case ModLoadState.Disabled:
                case ModLoadState.DisabledDuplicate:
                    if (entry.Status != "disabled")
                    {
                        entry.Status = "disabled";
                        entry.Summary = mod.state == ModLoadState.DisabledDuplicate ? "与更高版本重复，已跳过" : "已关闭";
                    }
                    break;
                case ModLoadState.Failed:
                    entry.Status = "failed";
                    if (string.IsNullOrEmpty(entry.Summary))
                        entry.Summary = entry.Errors.FirstOrDefault() ?? "加载失败，请查看 console.log";
                    break;
            }
        }

        lock (Sync)
        {
            activeMod = null;
            activeModId = null;
        }

        ModControlStore.FlushReport();
    }

    internal static string GetActiveModIdOrFallback(string fallback)
    {
        lock (Sync)
            return !string.IsNullOrWhiteSpace(activeModId) ? activeModId! : fallback;
    }

    internal static void MergeRewriteIntoReport(string modId, CompatRewriteResult rewrite)
    {
        MergeDllReport(modId, rewrite);
    }

    /// <summary>
    /// Replaces AssemblyLoadContext.LoadFromAssemblyPath inside ModManager.TryLoadMod.
    /// Automatically rewrites the mod DLL for v0.114.0 &amp; iOS compatibility before loading.
    /// </summary>
    public static Assembly LoadModAssembly(AssemblyLoadContext context, string dllPath)
    {
        string modId = activeModId ?? Path.GetFileNameWithoutExtension(dllPath);
        ModCrashSentinel.UpdatePhase("自动兼容修补与加载DLL");

        CompatRewriteResult rewrite = ModCompatRewriter.PrepareAssembly(modId, dllPath);
        MergeDllReport(modId, rewrite);

        if (rewrite.WasRewritten)
        {
            CompatAssemblyBridge.RegisterAdaptedPath(dllPath, rewrite.LoadedPath);
            Log.Info($"[StS2Mono] AutoCompat loaded adapted DLL for '{modId}' ({rewrite.RewriteCount} edits, cache={rewrite.FromCache}): {rewrite.LoadedPath}");
        }

        ModCrashSentinel.UpdatePhase("载入托管程序集");
        Assembly loaded = context.LoadFromAssemblyPath(rewrite.LoadedPath);
        CompatAssemblyBridge.RegisterLoadedAssembly(loaded, dllPath);
        CompatGodotScriptRegistrar.TryRegisterAssemblyScripts(loaded);
        return loaded;
    }

    /// <summary>
    /// Replaces ProjectSettings.LoadResourcePack inside ModManager.TryLoadMod.
    /// Automatically inspects and transcodes PC-only BC/S3TC/BPTC .ctex textures and synchronizes
    /// GDScript platform checks inside the .pck via a lightweight overlay pack.
    /// </summary>
    public static bool LoadModPck(string pckPath, bool replaceFiles, int offset)
    {
        string modId = activeModId ?? Path.GetFileNameWithoutExtension(pckPath);
        ModCrashSentinel.UpdatePhase("检测与转换资源包PCK");

        bool preferOverlay = replaceFiles && offset == 0;
        PckSanitizeResult pck = PckCompatSanitizer.PreparePck(modId, pckPath, preferOverlay: preferOverlay);
        ModCompatEntry entry = ModControlStore.GetOrCreateReportEntry(modId);
        foreach (string action in pck.Actions)
            if (!entry.Actions.Contains(action))
                entry.Actions.Add(action);
        foreach (string warning in pck.Warnings)
            if (!entry.Warnings.Contains(warning))
                entry.Warnings.Add(warning);
        entry.Rewrites += pck.TranscodedTextures + pck.PatchedScripts;

        ModCrashSentinel.UpdatePhase("挂载资源包PCK");
        bool mounted = ProjectSettings.LoadResourcePack(pck.LoadedPath, replaceFiles, offset);
        if (mounted && pck.WasRewritten && !string.IsNullOrEmpty(pck.OverlayPath) && File.Exists(pck.OverlayPath))
        {
            bool overlayOk = ProjectSettings.LoadResourcePack(pck.OverlayPath, true, 0);
            Log.Info($"[StS2Mono] AutoCompat mounted PCK overlay for '{modId}' ({pck.TranscodedTextures} textures, {pck.PatchedScripts} scripts, ok={overlayOk}, cache={pck.FromCache}): {pck.OverlayPath}");
            if (!overlayOk)
                Log.Warn($"[StS2Mono] AutoCompat PCK overlay failed to mount for '{modId}': {pck.OverlayPath}");
        }
        else if (pck.WasRewritten)
        {
            Log.Info($"[StS2Mono] AutoCompat loaded adapted PCK for '{modId}' ({pck.TranscodedTextures} textures, {pck.PatchedScripts} scripts, cache={pck.FromCache}): {pck.LoadedPath}");
        }

        return mounted;
    }

    public static Assembly? ResolveSibling(ResolveEventArgs args)
    {
        var reference = new AssemblyName(args.Name);
        string? name = reference.Name;
        if (string.IsNullOrWhiteSpace(name) || name != Path.GetFileName(name) || name.Contains('\\'))
            return null;

        // Always redirect 0Harmony to our patched interpreter-compatible 0Harmony.
        if (string.Equals(name, "0Harmony", StringComparison.OrdinalIgnoreCase))
            return typeof(HarmonyLib.Harmony).Assembly;

        // Reuse an already-loaded compatible assembly (e.g. RitsuLib.Runtime loaded by its variant loader).
        foreach (Assembly loaded in AppDomain.CurrentDomain.GetAssemblies())
        {
            try
            {
                if (loaded.IsDynamic)
                    continue;
                AssemblyName loadedName = loaded.GetName();
                if (string.Equals(loadedName.Name, name, StringComparison.OrdinalIgnoreCase)
                    && MatchesReference(reference, loadedName))
                {
                    return loaded;
                }
            }
            catch
            {
                // Ignore broken assembly metadata.
            }
        }

        Assembly? requester = args.RequestingAssembly;
        if (requester == null || requester.IsDynamic)
            return null;

        // Prefer the requester's TRUE original mod directory (not .sts2compat_cache).
        List<string> searchDirs = new();
        string? origDir = CompatAssemblyBridge.GetOriginalDirectory(requester);
        if (!string.IsNullOrEmpty(origDir) && IsModDirectory(origDir) && Directory.Exists(origDir))
            searchDirs.Add(origDir);
        string? locDir = Path.GetDirectoryName(requester.Location);
        if (!string.IsNullOrEmpty(locDir) && IsModDirectory(locDir) && Directory.Exists(locDir)
            && !searchDirs.Contains(locDir, StringComparer.OrdinalIgnoreCase))
            searchDirs.Add(locDir);
        if (activeMod?.path is { Length: > 0 } modPath && Directory.Exists(modPath)
            && !searchDirs.Contains(modPath, StringComparer.OrdinalIgnoreCase))
            searchDirs.Add(modPath);

        if (searchDirs.Count == 0)
            return null;

        foreach (string dir in searchDirs)
        {
            string? path = FindSiblingDll(dir, name);
            if (path == null)
                continue;

            try
            {
                AssemblyName candidate = AssemblyName.GetAssemblyName(path);
                if (!MatchesReference(reference, candidate))
                {
                    Log.Warn($"[StS2Mono] {requester.GetName().Name}: {path} is {candidate.FullName}, requested {reference.FullName}");
                    continue;
                }

                string modId = activeModId ?? requester.GetName().Name ?? name;
                CompatRewriteResult rewrite = ModCompatRewriter.PrepareAssembly(modId, path);
                MergeDllReport(modId, rewrite);
                if (rewrite.WasRewritten)
                    CompatAssemblyBridge.RegisterAdaptedPath(path, rewrite.LoadedPath);

                var context = AssemblyLoadContext.GetLoadContext(requester);
                Assembly? resolved = context?.LoadFromAssemblyPath(rewrite.LoadedPath);
                if (resolved != null)
                {
                    CompatAssemblyBridge.RegisterLoadedAssembly(resolved, path);
                    CompatGodotScriptRegistrar.TryRegisterAssemblyScripts(resolved);
                    Log.Info($"[StS2Mono] {requester.GetName().Name}: loaded dependency {resolved.FullName} from {rewrite.LoadedPath}");
                }
                return resolved;
            }
            catch (Exception error) when (error is IOException or BadImageFormatException or UnauthorizedAccessException)
            {
                Log.Warn($"[StS2Mono] {requester.GetName().Name}: could not load dependency {path}: {error.GetType().Name}: {error.Message}");
            }
        }

        return null;
    }

    public static Type[] GetInitializerTypes(Assembly assembly)
    {
        ModCrashSentinel.UpdatePhase("执行模组初始化");
        try
        {
            return assembly.GetTypes();
        }
        catch (ReflectionTypeLoadException error)
        {
            string modId = activeModId ?? assembly.GetName().Name ?? "unknown";
            ModCompatEntry entry = ModControlStore.GetOrCreateReportEntry(modId);
            foreach (Exception failure in error.LoaderExceptions.OfType<Exception>())
            {
                Log.Error($"[StS2Mono] {assembly.GetName().Name}: {failure.GetType().Name}: {failure.Message}");
                string msg = $"部分类型跳过加载: {failure.Message}";
                if (entry.Warnings.Count < 8 && !entry.Warnings.Contains(msg))
                    entry.Warnings.Add(msg);
            }
            Type[] usable = error.Types.Where(t => t != null).Cast<Type>().ToArray();
            if (usable.Length > 0)
                return usable;
            throw;
        }
        catch (Exception error)
        {
            // Mono often throws a plain TypeLoadException instead of ReflectionTypeLoadException;
            // fall back to resolving TypeDef rows individually so valid initializers still run.
            string modId = activeModId ?? assembly.GetName().Name ?? "unknown";
            ModCompatEntry entry = ModControlStore.GetOrCreateReportEntry(modId);
            string msg = $"部分旧版类型已自动跳过: {error.Message}";
            if (!entry.Warnings.Contains(msg))
                entry.Warnings.Add(msg);

            var usable = new List<Type>();
            foreach (Module module in assembly.GetModules())
            {
                for (int row = 2; row < 0x00FFFFFF; row++)
                {
                    try
                    {
                        Type? t = module.ResolveType(0x02000000 | row);
                        if (t != null && (t.BaseType != null || t.IsInterface || t == typeof(object)))
                            usable.Add(t);
                    }
                    catch (ArgumentException)
                    {
                        break;
                    }
                    catch
                    {
                        // Skip incompatible type row.
                    }
                }
            }
            Log.Warn($"[StS2Mono] {assembly.GetName().Name}: recovered {usable.Count} loadable types after {error.GetType().Name}: {error.Message}");
            return usable.ToArray();
        }
    }

    private static void MergeDllReport(string modId, CompatRewriteResult rewrite)
    {
        ModCompatEntry entry = ModControlStore.GetOrCreateReportEntry(modId);
        entry.Rewrites += rewrite.RewriteCount;
        foreach (string action in rewrite.Actions)
            if (!entry.Actions.Contains(action))
                entry.Actions.Add(action);
        foreach (string warning in rewrite.Warnings)
            if (!entry.Warnings.Contains(warning))
                entry.Warnings.Add(warning);
        foreach (string err in rewrite.Errors)
            if (!entry.Errors.Contains(err))
                entry.Errors.Add(err);
    }

    private static string DetectModSource(Mod mod)
    {
        if (mod.modSource == ModSource.SteamWorkshop)
            return "workshop";
        string path = mod.path ?? "";
        if (path.Contains("steam-workshop-", StringComparison.OrdinalIgnoreCase)
            || path.Contains("/steam-workshop/", StringComparison.OrdinalIgnoreCase))
            return "workshop";
        return "local";
    }

    private static string? FindSiblingDll(string directory, string assemblyName)
    {
        string direct = Path.Combine(directory, assemblyName + ".dll");
        if (File.Exists(direct))
            return direct;

        try
        {
            foreach (string sub in new[] { "shared", "lib", "libs" })
            {
                string subPath = Path.Combine(directory, sub, assemblyName + ".dll");
                if (File.Exists(subPath))
                    return subPath;
            }
        }
        catch
        {
            // Ignore directory enumeration failures.
        }
        return null;
    }

    private static bool IsModDirectory(string path)
    {
        for (DirectoryInfo? entry = new DirectoryInfo(path); entry != null; entry = entry.Parent)
        {
            if (entry.Name.Equals("mods", StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    private static bool MatchesReference(AssemblyName requested, AssemblyName candidate)
    {
        byte[] requestedToken = requested.GetPublicKeyToken() ?? Array.Empty<byte>();
        byte[] candidateToken = candidate.GetPublicKeyToken() ?? Array.Empty<byte>();
        return string.Equals(requested.Name, candidate.Name, StringComparison.OrdinalIgnoreCase)
            && string.Equals(requested.CultureName ?? "", candidate.CultureName ?? "", StringComparison.OrdinalIgnoreCase)
            && (requestedToken.Length == 0 || requestedToken.AsSpan().SequenceEqual(candidateToken));
    }
}
