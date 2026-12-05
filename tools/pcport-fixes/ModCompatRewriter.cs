using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Mono.Cecil;
using Mono.Cecil.Cil;
using Mono.Cecil.Rocks;
using MethodBody = Mono.Cecil.Cil.MethodBody;

namespace StS2Mono.GameFixes;

public sealed class CompatRewriteResult
{
    public string LoadedPath { get; set; } = "";
    public bool WasRewritten { get; set; }
    public bool FromCache { get; set; }
    public int RewriteCount { get; set; }
    public List<string> Actions { get; set; } = new();
    public List<string> Warnings { get; set; } = new();
    public List<string> Errors { get; set; } = new();
}

/// <summary>
/// On-device Mono.Cecil pre-load mod compatibility &amp; old-version adaptation engine.
/// Automatically rewrites mod DLLs into Documents/mods/.sts2compat_cache/ so:
///   1) Mono's interpreter still sees them under /Documents/mods/ (keeping Android spoof + C drift adapter);
///   2) Old-version mods (v0.103 / v0.111 / v0.113) adapt virtual overrides, newly added abstract members,
///      and drifted method calls to v0.114.0;
///   3) Known frameworks (RitsuLib PatchInliningGuard, 0Harmony version pins) work out of the box;
///   4) Windows paths / case-sensitive IO / harmless desktop P/Invokes / Process.Start don't crash on iOS.
/// </summary>
public static class ModCompatRewriter
{
    public const int EngineVersion = 11;

    private static readonly object GameModuleSync = new();
    private static ModuleDefinition? cachedGameModule;
    private static string? cachedGameHash;
    private static string? cachedGamePath;

    private static readonly HashSet<string> SafeDesktopPInvokeModules = new(StringComparer.OrdinalIgnoreCase)
    {
        // Windows desktop shell / UI / multimedia / COM helpers
        "user32", "winmm", "shell32", "dwmapi", "gdi32", "uxtheme", "shlwapi",
        "advapi32", "comdlg32", "ole32", "oleaut32", "psapi", "dbghelp",
        // Linux desktop GLib / GIO / GTK / D-Bus / X11 / Wayland helpers (e.g. RitsuLib file thumbnails)
        "libgio-2.0", "libglib-2.0", "libgobject-2.0",
        "libgtk-3", "libgtk-4", "libgdk-3", "libgdk_pixbuf-2.0", "libdbus-1",
        "libX11", "libXext", "libXrandr", "libXfixes", "libXi", "libwayland-client",
        // macOS desktop frameworks
        "AppKit", "Carbon", "ApplicationServices",
    };

    private static readonly HashSet<string> SafeKernel32Stubs = new(StringComparer.OrdinalIgnoreCase)
    {
        "GetConsoleWindow", "AllocConsole", "FreeConsole", "AttachConsole",
        "SetConsoleTitleA", "SetConsoleTitleW", "SetConsoleOutputCP", "SetConsoleCP",
        "GetStdHandle", "SetConsoleMode", "GetConsoleMode",
        "OutputDebugStringA", "OutputDebugStringW", "SetProcessDpiAwareness",
        "SetProcessDpiAwarenessContext", "GetTickCount", "GetTickCount64",
    };

    private static readonly HashSet<string> IgnoredNativeModules = new(StringComparer.OrdinalIgnoreCase)
    {
        "__Internal", "libcoreclr", "sts2", "c", "libc", "objc", "libobjc", "System", "libSystem",
        "libdl", "libdl.so.2", "libdl.so.1", "dl",
        "libSystem.Native", "libSystem.IO.Compression.Native", "libSystem.Security.Cryptography.Native.Apple",
        "libmonosgen-2.0", "fmod", "fmodstudio",
    };

    public static CompatRewriteResult PrepareAssembly(
        string modId,
        string sourceDllPath,
        string? gameDllPath = null,
        string? fixesDllPath = null,
        string? cacheRootOverride = null)
    {
        var result = new CompatRewriteResult { LoadedPath = sourceDllPath };
        if (string.IsNullOrWhiteSpace(sourceDllPath) || !File.Exists(sourceDllPath))
            return result;

        if (!ModControlStore.IsAutoCompatEnabled && cacheRootOverride == null)
            return result;

        try
        {
            string resolvedGamePath = ResolveGameDllPath(gameDllPath);
            string resolvedFixesPath = ResolveFixesDllPath(fixesDllPath);
            if (!File.Exists(resolvedGamePath) || !File.Exists(resolvedFixesPath))
                return result;

            EnsureGameModuleLoaded(resolvedGamePath);
            string modHash = ComputeFileHash16(sourceDllPath);
            string cacheKey = $"{modHash}_{cachedGameHash}_e{EngineVersion}";
            string safeMod = SanitizePathSegment(string.IsNullOrWhiteSpace(modId) ? Path.GetFileNameWithoutExtension(sourceDllPath) : modId);
            string cacheRoot = cacheRootOverride ?? ModControlStore.CompatCacheDir;
            string cacheDir = Path.Combine(cacheRoot, safeMod, cacheKey);
            string cachedDll = Path.Combine(cacheDir, Path.GetFileName(sourceDllPath));
            string cachedMeta = cachedDll + ".compat.json";

            if (File.Exists(cachedMeta))
            {
                try
                {
                    CompatRewriteResult? saved = JsonSerializer.Deserialize<CompatRewriteResult>(File.ReadAllText(cachedMeta));
                    if (saved != null)
                    {
                        if (saved.WasRewritten && File.Exists(cachedDll))
                        {
                            saved.LoadedPath = cachedDll;
                            saved.FromCache = true;
                            CompatAssemblyBridge.RegisterAdaptedPath(sourceDllPath, cachedDll);
                            return saved;
                        }
                        if (!saved.WasRewritten)
                        {
                            saved.LoadedPath = sourceDllPath;
                            saved.FromCache = true;
                            return saved;
                        }
                    }
                }
                catch
                {
                    // Rebuild cache entry on metadata corruption.
                }
            }

            Directory.CreateDirectory(cacheDir);
            string tempOut = cachedDll + ".tmp";

            using var resolver = new TolerantAssemblyResolver();
            AddSearchDirIfExists(resolver, Path.GetDirectoryName(sourceDllPath));
            string? modParent = Path.GetDirectoryName(Path.GetDirectoryName(sourceDllPath) ?? "");
            AddSearchDirIfExists(resolver, modParent);
            AddSearchDirIfExists(resolver, Path.GetDirectoryName(resolvedGamePath));
            AddSearchDirIfExists(resolver, Path.GetDirectoryName(resolvedFixesPath));
            AddSearchDirIfExists(resolver, Path.GetDirectoryName(typeof(object).Assembly.Location));
            AddSearchDirIfExists(resolver, AppContext.BaseDirectory);
            AddModSiblingSearchDirs(resolver);

            using var modModule = ModuleDefinition.ReadModule(sourceDllPath, new ReaderParameters
            {
                AssemblyResolver = resolver,
                InMemory = true,
                ReadingMode = ReadingMode.Deferred,
            });
            using var fixesModule = ModuleDefinition.ReadModule(resolvedFixesPath, new ReaderParameters
            {
                AssemblyResolver = resolver,
                InMemory = true,
                ReadingMode = ReadingMode.Deferred,
            });

            ModuleDefinition gameModule;
            lock (GameModuleSync)
            {
                gameModule = cachedGameModule!;
            }

            int edits = 0;
            edits += RewritePInvokes(modModule, result);
            edits += AdaptOldModelInheritance(modModule, gameModule, result);
            edits += RewriteDriftedCalls(modModule, gameModule, fixesModule, result);
            edits += RewriteKnownFrameworks(modModule, gameModule, fixesModule, result);
            edits += RewriteCrossPlatformIoAndDesktop(modModule, fixesModule, result);
            AuditMissingGameTypes(modModule, gameModule, result);

            result.RewriteCount = edits;
            if (edits > 0)
            {
                // Since this DLL is being emitted into .sts2compat_cache, redirect Assembly.Location /
                // CodeBase / Module.FullyQualifiedName so multi-version loaders still see their original mod folder.
                RewriteAssemblyLocationCalls(modModule, fixesModule);
                try
                {
                    modModule.Write(tempOut);
                }
                catch (AssemblyResolutionException)
                {
                    // Synthesize lightweight in-memory enum/type metadata stubs for optional missing mod dependencies
                    // so Cecil's MetadataBuilder.GetConstantType can still serialize rewritten DLLs cleanly.
                    resolver.SynthesizeMissingStubsForWrite(modModule);
                    modModule.Write(tempOut);
                }
                File.Move(tempOut, cachedDll, overwrite: true);
                CompatAssemblyBridge.RegisterAdaptedPath(sourceDllPath, cachedDll);
                result.LoadedPath = cachedDll;
                result.WasRewritten = true;
            }
            else
            {
                result.LoadedPath = sourceDllPath;
                result.WasRewritten = false;
            }

            try
            {
                File.WriteAllText(cachedMeta, JsonSerializer.Serialize(result));
            }
            catch
            {
                // Non-fatal cache metadata write failure.
            }

            return result;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[StS2Mono] AutoCompat error on '{sourceDllPath}': {ex.GetType().Name}: {ex.Message}");
            result.Warnings.Add($"自动兼容扫描异常（已回退原文件加载）: {ex.Message}");
            result.LoadedPath = sourceDllPath;
            return result;
        }
    }

    public static (byte[] Bytes, CompatRewriteResult Result) PrepareAssemblyBytes(
        string modId,
        byte[] rawAssemblyBytes,
        string? gameDllPath = null,
        string? fixesDllPath = null,
        string? cacheRootOverride = null)
    {
        var result = new CompatRewriteResult();
        if (rawAssemblyBytes == null || rawAssemblyBytes.Length == 0)
            return (rawAssemblyBytes ?? Array.Empty<byte>(), result);

        if (!ModControlStore.IsAutoCompatEnabled && cacheRootOverride == null)
            return (rawAssemblyBytes, result);

        try
        {
            string resolvedGamePath = ResolveGameDllPath(gameDllPath);
            string resolvedFixesPath = ResolveFixesDllPath(fixesDllPath);
            if (!File.Exists(resolvedGamePath) || !File.Exists(resolvedFixesPath))
                return (rawAssemblyBytes, result);

            EnsureGameModuleLoaded(resolvedGamePath);
            string modHash = Convert.ToHexString(SHA256.HashData(rawAssemblyBytes)).Substring(0, 16).ToLowerInvariant();
            string cacheKey = $"{modHash}_{cachedGameHash}_e{EngineVersion}";
            string safeMod = SanitizePathSegment(string.IsNullOrWhiteSpace(modId) ? "mem" : modId);
            string cacheRoot = cacheRootOverride ?? ModControlStore.CompatCacheDir;
            string cacheDir = Path.Combine(cacheRoot, safeMod, cacheKey);
            string cachedDll = Path.Combine(cacheDir, $"mem_{modHash}.dll");
            string cachedMeta = cachedDll + ".compat.json";

            if (File.Exists(cachedMeta))
            {
                try
                {
                    CompatRewriteResult? saved = JsonSerializer.Deserialize<CompatRewriteResult>(File.ReadAllText(cachedMeta));
                    if (saved != null && File.Exists(cachedDll))
                    {
                        saved.FromCache = true;
                        saved.LoadedPath = cachedDll;
                        return (saved.WasRewritten ? File.ReadAllBytes(cachedDll) : rawAssemblyBytes, saved);
                    }
                }
                catch
                {
                    // Rebuild on metadata corruption.
                }
            }

            using var resolver = new TolerantAssemblyResolver();
            AddSearchDirIfExists(resolver, Path.GetDirectoryName(resolvedGamePath));
            AddSearchDirIfExists(resolver, Path.GetDirectoryName(resolvedFixesPath));
            AddSearchDirIfExists(resolver, Path.GetDirectoryName(typeof(object).Assembly.Location));
            AddSearchDirIfExists(resolver, AppContext.BaseDirectory);
            AddModSiblingSearchDirs(resolver);

            using var inputMs = new MemoryStream(rawAssemblyBytes, writable: false);
            using var modModule = ModuleDefinition.ReadModule(inputMs, new ReaderParameters
            {
                AssemblyResolver = resolver,
                InMemory = true,
                ReadingMode = ReadingMode.Deferred,
            });
            using var fixesModule = ModuleDefinition.ReadModule(resolvedFixesPath, new ReaderParameters
            {
                AssemblyResolver = resolver,
                InMemory = true,
                ReadingMode = ReadingMode.Deferred,
            });

            ModuleDefinition gameModule;
            lock (GameModuleSync)
            {
                gameModule = cachedGameModule!;
            }

            int edits = 0;
            edits += RewritePInvokes(modModule, result);
            edits += AdaptOldModelInheritance(modModule, gameModule, result);
            edits += RewriteDriftedCalls(modModule, gameModule, fixesModule, result);
            edits += RewriteKnownFrameworks(modModule, gameModule, fixesModule, result);
            edits += RewriteCrossPlatformIoAndDesktop(modModule, fixesModule, result);
            AuditMissingGameTypes(modModule, gameModule, result);

            result.RewriteCount = edits;
            byte[] finalBytes = rawAssemblyBytes;
            if (edits > 0)
            {
                RewriteAssemblyLocationCalls(modModule, fixesModule);
                using var outMs = new MemoryStream(rawAssemblyBytes.Length + 4096);
                try
                {
                    modModule.Write(outMs);
                }
                catch (AssemblyResolutionException)
                {
                    resolver.SynthesizeMissingStubsForWrite(modModule);
                    outMs.SetLength(0);
                    modModule.Write(outMs);
                }
                finalBytes = outMs.ToArray();
                result.WasRewritten = true;
            }

            // Always materialize streamed/in-memory mod assemblies into Documents/mods/.sts2compat_cache/
            // so CompatAssemblyBridge can load them via LoadFromAssemblyPath and Mono's sts2mono_is_mod_method()
            // recognizes their path inside /Documents/mods/ (keeping Android spoof + C drift adapter active).
            try
            {
                Directory.CreateDirectory(cacheDir);
                string tmp = cachedDll + ".tmp";
                File.WriteAllBytes(tmp, finalBytes);
                File.Move(tmp, cachedDll, overwrite: true);
                result.LoadedPath = cachedDll;
            }
            catch
            {
                // Non-fatal cache write failure; in-memory bytes still succeed.
            }

            try
            {
                Directory.CreateDirectory(cacheDir);
                File.WriteAllText(cachedMeta, JsonSerializer.Serialize(result));
            }
            catch
            {
                // Non-fatal metadata write failure.
            }

            return (finalBytes, result);
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[StS2Mono] AutoCompat stream error on '{modId}': {ex.GetType().Name}: {ex.Message}");
            result.Warnings.Add($"内存程序集自动兼容扫描异常（已回退原字节加载）: {ex.Message}");
            return (rawAssemblyBytes, result);
        }
    }

    // -------------------------------------------------------------------------
    // Pass 1: P/Invoke Audit & Safe Desktop Stubbing
    // -------------------------------------------------------------------------
    private static int RewritePInvokes(ModuleDefinition mod, CompatRewriteResult report)
    {
        int edits = 0;
        var reportedNative = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (TypeDefinition type in AllTypes(mod.Types))
        {
            foreach (MethodDefinition method in type.Methods)
            {
                if (!method.IsPInvokeImpl || method.PInvokeInfo == null)
                    continue;

                string rawModule = method.PInvokeInfo.Module?.Name ?? "";
                string normalizedModule = StripNativeLibExtension(rawModule);
                if (string.IsNullOrEmpty(normalizedModule) || IgnoredNativeModules.Contains(normalizedModule))
                    continue;

                bool canStub = SafeDesktopPInvokeModules.Contains(normalizedModule)
                    || (string.Equals(normalizedModule, "kernel32", StringComparison.OrdinalIgnoreCase)
                        && SafeKernel32Stubs.Contains(method.PInvokeInfo.EntryPoint ?? method.Name))
                    || normalizedModule.StartsWith("steam_api", StringComparison.OrdinalIgnoreCase);

                if (canStub)
                {
                    StubPInvokeMethod(mod, method);
                    edits++;
                    if (reportedNative.Add("stub:" + normalizedModule))
                    {
                        string platformLabel = rawModule.Contains(".so", StringComparison.OrdinalIgnoreCase)
                            ? "Linux 桌面"
                            : rawModule.EndsWith(".dylib", StringComparison.OrdinalIgnoreCase)
                                ? "macOS 桌面"
                                : "Windows ";
                        report.Actions.Add($"已将 {platformLabel}原生调用 {rawModule} 替换为 iOS 安全垫片");
                    }
                }
                else
                {
                    if (reportedNative.Add("err:" + normalizedModule))
                        report.Warnings.Add($"检测到外部原生动态库依赖 {rawModule}（若为 x86 原生二进制，在 iOS ARM64 上可能无法调用）");
                }
            }
        }

        return edits;
    }

    private static void StubPInvokeMethod(ModuleDefinition mod, MethodDefinition method)
    {
        method.PInvokeInfo = null;
        method.IsPInvokeImpl = false;
        method.IsPreserveSig = false;
        method.ImplAttributes = Mono.Cecil.MethodImplAttributes.IL | Mono.Cecil.MethodImplAttributes.Managed;
        method.Body = new MethodBody(method) { InitLocals = true };
        ILProcessor il = method.Body.GetILProcessor();

        foreach (ParameterDefinition param in method.Parameters)
        {
            if (param.IsOut && param.ParameterType is ByReferenceType byRef)
            {
                il.Emit(OpCodes.Ldarg, param);
                EmitDefaultForByRef(mod, method.Body, il, byRef.ElementType);
            }
        }

        EmitDefaultValue(mod, method.Body, il, method.ReturnType);
        il.Emit(OpCodes.Ret);
    }

    // -------------------------------------------------------------------------
    // Pass 2: Old-Version Virtual Override & Newly-Added Abstract Member Adapter
    // -------------------------------------------------------------------------
    private static int AdaptOldModelInheritance(ModuleDefinition mod, ModuleDefinition game, CompatRewriteResult report)
    {
        int edits = 0;

        foreach (TypeDefinition type in AllTypes(mod.Types).ToList())
        {
            if (type.IsInterface || type.BaseType == null)
                continue;

            List<TypeDefinition> gameBases = CollectGameBaseChain(type, mod, game);
            if (gameBases.Count == 0)
                continue;

            // 2A. Synthesize safe defaults for newly-added abstract members on concrete mod types.
            if (!type.IsAbstract)
            {
                List<MethodDefinition> allAbstracts = CollectUnimplementedGameAbstracts(type, mod, gameBases);
                foreach (MethodDefinition abs in allAbstracts)
                {
                    if (abs.HasGenericParameters)
                        continue;

                    if (TrySynthesizeAbstractOverride(mod, type, abs))
                    {
                        edits++;
                        report.Actions.Add($"自动补全 v0.114.0 新增抽象成员 {type.Name}.{abs.Name}");
                    }
                }
            }

            // 2B. Adapt virtual overrides whose signatures drifted between versions (e.g. AbstractModel.AfterDeath 4->5 args).
            List<TypeDefinition> modBases = CollectModBaseChain(type, mod);
            List<TypeDefinition> externalBases = CollectExternalBaseChain(gameBases, out bool fullChainResolved);
            var allBases = new List<TypeDefinition>(modBases.Count + gameBases.Count + externalBases.Count);
            allBases.AddRange(modBases);
            allBases.AddRange(gameBases);
            allBases.AddRange(externalBases);

            foreach (MethodDefinition method in type.Methods.ToList())
            {
                if (!method.IsVirtual || method.IsNewSlot || method.IsAbstract || !method.HasBody || method.HasGenericParameters)
                    continue;

                if (HasExactVirtualMatch(method, allBases))
                    continue;

                MethodDefinition? candidate = FindDriftedVirtualBase(method, gameBases);
                if (candidate != null && !HasExactMethod(type, candidate))
                {
                    string origName = method.Name;
                    if (TryAdaptVirtualOverride(mod, type, method, candidate))
                    {
                        edits++;
                        report.Actions.Add($"自动适配旧版重写方法 {type.Name}.{origName} ({method.Parameters.Count}参 -> {candidate.Parameters.Count}参)");
                        continue;
                    }
                }

                // 2C. Base virtual method was removed in v0.114.0 (e.g. AfterTransformedFrom, PronounSubject).
                // ONLY turn it into a NewSlot virtual if the ENTIRE base chain resolved up to System.Object,
                // so we never falsely break Godot.Node / Control / System.Object overrides!
                if (fullChainResolved && candidate == null && !HasAnyVirtualWithName(method.Name, allBases))
                {
                    method.IsNewSlot = true;
                    edits++;
                    report.Actions.Add($"自动保留已移除虚方法 {type.Name}.{method.Name}（转为 NewSlot 防崩溃）");
                }
            }
        }

        return edits;
    }

    private static bool TrySynthesizeAbstractOverride(ModuleDefinition mod, TypeDefinition targetType, MethodDefinition abs)
    {
        Mono.Cecil.MethodAttributes attrs = Mono.Cecil.MethodAttributes.Virtual
            | Mono.Cecil.MethodAttributes.HideBySig
            | Mono.Cecil.MethodAttributes.ReuseSlot;
        if (abs.IsPublic)
            attrs |= Mono.Cecil.MethodAttributes.Public;
        else if (abs.IsFamilyOrAssembly)
            attrs |= Mono.Cecil.MethodAttributes.FamORAssem;
        else
            attrs |= Mono.Cecil.MethodAttributes.Family;
        if (abs.IsSpecialName)
            attrs |= Mono.Cecil.MethodAttributes.SpecialName;

        TypeReference retType = mod.ImportReference(abs.ReturnType);
        var impl = new MethodDefinition(abs.Name, attrs, retType) { HasThis = true };
        foreach (ParameterDefinition p in abs.Parameters)
            impl.Parameters.Add(new ParameterDefinition(p.Name, p.Attributes, mod.ImportReference(p.ParameterType)));

        impl.Body = new MethodBody(impl) { InitLocals = true };
        ILProcessor il = impl.Body.GetILProcessor();
        EmitSafeReturnValue(mod, impl.Body, il, retType);
        il.Emit(OpCodes.Ret);
        targetType.Methods.Add(impl);

        // If this abstract method is a property accessor, also attach a matching PropertyDefinition so reflection & Harmony see it cleanly.
        if (abs.IsSpecialName && abs.Name.StartsWith("get_", StringComparison.Ordinal) && abs.Parameters.Count == 0)
        {
            string propName = abs.Name[4..];
            PropertyDefinition? prop = targetType.Properties.FirstOrDefault(p => p.Name == propName);
            if (prop == null)
            {
                prop = new PropertyDefinition(propName, Mono.Cecil.PropertyAttributes.None, retType);
                targetType.Properties.Add(prop);
            }
            prop.GetMethod = impl;
        }
        else if (abs.IsSpecialName && abs.Name.StartsWith("set_", StringComparison.Ordinal) && abs.Parameters.Count == 1)
        {
            string propName = abs.Name[4..];
            TypeReference propType = impl.Parameters[0].ParameterType;
            PropertyDefinition? prop = targetType.Properties.FirstOrDefault(p => p.Name == propName);
            if (prop == null)
            {
                prop = new PropertyDefinition(propName, Mono.Cecil.PropertyAttributes.None, propType);
                targetType.Properties.Add(prop);
            }
            prop.SetMethod = impl;
        }
        return true;
    }

    private static bool TryAdaptVirtualOverride(
        ModuleDefinition mod,
        TypeDefinition targetType,
        MethodDefinition oldOverride,
        MethodDefinition newBase)
    {
        int oldCount = oldOverride.Parameters.Count;
        int newCount = newBase.Parameters.Count;

        // Try subsequence mapping: old params -> indices in newBase (handles middle/trailing inserted params!)
        int[]? oldToNew = MatchSubsequence(oldOverride.Parameters, newBase.Parameters);
        int[]? newToOld = oldToNew == null ? MatchSubsequence(newBase.Parameters, oldOverride.Parameters) : null;
        if (oldToNew == null && newToOld == null)
            return false;

        if (!TypesEquivalentForOverride(oldOverride.ReturnType, newBase.ReturnType))
            return false;

        string origName = oldOverride.Name;
        string helperName = "__sts2compat_orig_" + origName;
        int suffix = 1;
        while (targetType.Methods.Any(m => m.Name == helperName))
            helperName = $"__sts2compat_orig_{origName}_{suffix++}";

        // Demote old override into a non-virtual helper method.
        oldOverride.Name = helperName;
        oldOverride.IsVirtual = false;
        oldOverride.IsNewSlot = false;
        oldOverride.IsFinal = false;
        oldOverride.IsHideBySig = true;

        // Create the new v0.114.0 override method forwarding to the old implementation.
        Mono.Cecil.MethodAttributes attrs = Mono.Cecil.MethodAttributes.Virtual
            | Mono.Cecil.MethodAttributes.HideBySig
            | Mono.Cecil.MethodAttributes.ReuseSlot;
        if (newBase.IsPublic)
            attrs |= Mono.Cecil.MethodAttributes.Public;
        else if (newBase.IsFamilyOrAssembly)
            attrs |= Mono.Cecil.MethodAttributes.FamORAssem;
        else
            attrs |= Mono.Cecil.MethodAttributes.Family;
        if (newBase.IsSpecialName)
            attrs |= Mono.Cecil.MethodAttributes.SpecialName;

        var wrapper = new MethodDefinition(origName, attrs, mod.ImportReference(newBase.ReturnType)) { HasThis = true };
        foreach (ParameterDefinition p in newBase.Parameters)
            wrapper.Parameters.Add(new ParameterDefinition(p.Name, p.Attributes, mod.ImportReference(p.ParameterType)));

        wrapper.Body = new MethodBody(wrapper) { InitLocals = true };
        ILProcessor il = wrapper.Body.GetILProcessor();
        il.Emit(OpCodes.Ldarg_0);

        if (oldToNew != null)
        {
            for (int i = 0; i < oldCount; i++)
                il.Emit(OpCodes.Ldarg, wrapper.Parameters[oldToNew[i]]);
        }
        else
        {
            // newCount < oldCount: map each new param to its position in oldOverride, push default for dropped old params.
            var reverse = new Dictionary<int, int>();
            for (int i = 0; i < newCount; i++)
                reverse[newToOld![i]] = i;

            for (int i = 0; i < oldCount; i++)
            {
                if (reverse.TryGetValue(i, out int newIndex))
                    il.Emit(OpCodes.Ldarg, wrapper.Parameters[newIndex]);
                else
                    EmitDefaultValue(mod, wrapper.Body, il, oldOverride.Parameters[i].ParameterType);
            }
        }

        il.Emit(OpCodes.Call, oldOverride);
        il.Emit(OpCodes.Ret);
        targetType.Methods.Add(wrapper);
        return true;
    }

    // -------------------------------------------------------------------------
    // Pass 3: General Method Call Drift Rewriter (call / callvirt / newobj)
    // -------------------------------------------------------------------------
    private static int RewriteDriftedCalls(
        ModuleDefinition mod,
        ModuleDefinition game,
        ModuleDefinition fixes,
        CompatRewriteResult report)
    {
        int edits = 0;
        var logged = new HashSet<string>(StringComparer.Ordinal);
        MethodReference? loseHpShim = null;

        foreach (TypeDefinition type in AllTypes(mod.Types))
        {
            foreach (MethodDefinition method in type.Methods)
            {
                if (!method.HasBody)
                    continue;

                bool simplified = false;
                var instructions = method.Body.Instructions;
                for (int i = 0; i < instructions.Count; i++)
                {
                    Instruction ins = instructions[i];
                    if (ins.OpCode.Code is not (Code.Call or Code.Callvirt or Code.Newobj))
                        continue;
                    if (ins.Operand is not MethodReference callRef)
                        continue;

                    if (!TargetsAssembly(callRef.DeclaringType, "sts2"))
                        continue;

                    TypeDefinition? targetType = FindGameType(game, callRef.DeclaringType);
                    if (targetType == null)
                        continue;

                    if (HasExactMatchingMethodInHierarchy(targetType, callRef))
                        continue;

                    // Curated rule 1: Creature.LoseHpInternal(decimal, ValueProp) -> CompatGameShims.LoseHpInternalCompat
                    if (callRef.DeclaringType.FullName == "MegaCrit.Sts2.Core.Entities.Creatures.Creature"
                        && callRef.Name == "LoseHpInternal"
                        && callRef.Parameters.Count == 2
                        && callRef.Parameters[0].ParameterType.FullName == "System.Decimal"
                        && callRef.Parameters[1].ParameterType.FullName == "MegaCrit.Sts2.Core.ValueProps.ValueProp")
                    {
                        loseHpShim ??= ImportFixMethod(mod, fixes, "StS2Mono.GameFixes.CompatGameShims", "LoseHpInternalCompat");
                        ins.OpCode = OpCodes.Call;
                        ins.Operand = loseHpShim;
                        edits++;
                        if (logged.Add("LoseHpInternal"))
                            report.Actions.Add("已自动适配旧版接口 Creature.LoseHpInternal -> HpLossResult 兼容垫片");
                        continue;
                    }

                    // Curated rule 2: CreatureCmd.LoseMaxHp(ctx, creature, decimal, bool) -> LoseMaxHp(ctx, creature, decimal, CardModel=null)
                    if (callRef.DeclaringType.FullName == "MegaCrit.Sts2.Core.Commands.CreatureCmd"
                        && callRef.Name == "LoseMaxHp"
                        && callRef.Parameters.Count == 4
                        && callRef.Parameters[3].ParameterType.FullName == "System.Boolean")
                    {
                        MethodDefinition? newLoseMaxHp = targetType.Methods.FirstOrDefault(m =>
                            m.Name == "LoseMaxHp" && m.Parameters.Count == 4
                            && m.Parameters[3].ParameterType.FullName == "MegaCrit.Sts2.Core.Models.CardModel");
                        if (newLoseMaxHp != null)
                        {
                            if (!simplified) { method.Body.SimplifyMacros(); simplified = true; }
                            ILProcessor il = method.Body.GetILProcessor();
                            Instruction pop = il.Create(OpCodes.Pop);
                            Instruction ldnull = il.Create(OpCodes.Ldnull);
                            InsertBeforePreservingBranches(method.Body, ins, pop);
                            il.InsertAfter(pop, ldnull);
                            ins.Operand = mod.ImportReference(newLoseMaxHp);
                            i += 2;
                            edits++;
                            if (logged.Add("CreatureCmd.LoseMaxHp"))
                                report.Actions.Add("已自动适配旧版接口 CreatureCmd.LoseMaxHp(bool -> CardModel?)");
                            continue;
                        }
                    }

                    // Curated rule 3: CardModel.DowngradeInternal() -> DowngradeInternal(1)
                    // (Avoids injecting a colliding overload into sts2.dll while preserving default levels=1 semantics.)
                    if (callRef.DeclaringType.FullName == "MegaCrit.Sts2.Core.Models.CardModel"
                        && callRef.Name == "DowngradeInternal"
                        && callRef.Parameters.Count == 0)
                    {
                        MethodDefinition? newDowngrade = targetType.Methods.FirstOrDefault(m =>
                            m.Name == "DowngradeInternal" && m.Parameters.Count == 1
                            && m.Parameters[0].ParameterType.FullName == "System.Int32");
                        if (newDowngrade != null)
                        {
                            if (!simplified) { method.Body.SimplifyMacros(); simplified = true; }
                            ILProcessor il = method.Body.GetILProcessor();
                            InsertBeforePreservingBranches(method.Body, ins, il.Create(OpCodes.Ldc_I4_1));
                            ins.Operand = mod.ImportReference(newDowngrade);
                            i += 1;
                            edits++;
                            if (logged.Add("CardModel.DowngradeInternal"))
                                report.Actions.Add("已自动适配旧版接口 CardModel.DowngradeInternal(0->1)");
                            continue;
                        }
                    }

                    // Generic Universal Matcher (supports trailing defaults, middle-inserted defaults/nullables,
                    // dropped trailing params, return value pop/default, and generic methods!).
                    CallAdaptation? plan = FindBestCallAdaptation(targetType, callRef, ins.OpCode.Code == Code.Newobj);
                    if (plan != null)
                    {
                        if (!simplified) { method.Body.SimplifyMacros(); simplified = true; }
                        int delta = ApplyCallAdaptation(mod, method.Body, ins, callRef, plan);
                        i += delta;
                        edits++;
                        string key = $"{targetType.Name}.{callRef.Name}({callRef.Parameters.Count}->{plan.Target.Parameters.Count})";
                        if (logged.Add(key))
                            report.Actions.Add($"已自动适配签名变化 {key}");
                    }
                }

                if (simplified)
                    method.Body.OptimizeMacros();
            }
        }

        return edits;
    }

    private sealed class CallAdaptation
    {
        public required MethodDefinition Target { get; init; }
        public required int Score { get; init; }
        public int[]? OldToNewMap { get; init; }
        public int TrailingDropCount { get; init; }
        public ReturnFixKind ReturnFix { get; init; }
    }

    private enum ReturnFixKind
    {
        None,
        PopResult,
        PushDefault,
    }

    private static CallAdaptation? FindBestCallAdaptation(TypeDefinition startType, MethodReference callRef, bool isNewObj)
    {
        int reqGenerics = callRef is GenericInstanceMethod gim ? gim.GenericArguments.Count : callRef.GenericParameters.Count;
        CallAdaptation? best = null;
        bool tie = false;

        for (TypeDefinition? cur = startType; cur != null; cur = ResolveBaseType(cur))
        {
            foreach (MethodDefinition cand in cur.Methods)
            {
                if (cand.Name != callRef.Name)
                    continue;
                if (isNewObj && !cand.IsConstructor)
                    continue;
                if (cand.HasThis != callRef.HasThis)
                    continue;
                if (cand.GenericParameters.Count != reqGenerics)
                    continue;

                CallAdaptation? adaptation = ScoreCallCandidate(callRef, cand, isNewObj);
                if (adaptation == null)
                    continue;

                if (best == null || adaptation.Score < best.Score)
                {
                    best = adaptation;
                    tie = false;
                }
                else if (adaptation.Score == best.Score)
                {
                    tie = true;
                }
            }

            if (best != null || isNewObj)
                break;
        }

        return tie ? null : best;
    }

    private static CallAdaptation? ScoreCallCandidate(MethodReference callRef, MethodDefinition cand, bool isNewObj)
    {
        int oldCount = callRef.Parameters.Count;
        int newCount = cand.Parameters.Count;

        // Check return type compatibility
        ReturnFixKind retFix = ReturnFixKind.None;
        int score = 0;
        if (!isNewObj)
        {
            bool oldVoid = callRef.ReturnType.MetadataType == MetadataType.Void;
            bool newVoid = cand.ReturnType.MetadataType == MetadataType.Void;
            if (oldVoid && !newVoid)
            {
                retFix = ReturnFixKind.PopResult;
                score += 3;
            }
            else if (!oldVoid && newVoid)
            {
                if (callRef.ReturnType.IsByReference)
                    return null;
                retFix = ReturnFixKind.PushDefault;
                score += 4;
            }
            else if (!oldVoid && !newVoid)
            {
                int rc = TypeCompatScore(callRef.ReturnType, cand.ReturnType, isParam: false);
                if (rc < 0)
                    return null;
                score += rc;
            }
        }

        if (newCount >= oldCount)
        {
            if (newCount - oldCount > 6)
                return null;

            int[]? map = MatchSubsequence(callRef.Parameters, cand.Parameters);
            if (map == null)
                return null;

            bool isPurePrefix = true;
            for (int i = 0; i < oldCount; i++)
            {
                if (map[i] != i)
                    isPurePrefix = false;
                int pc = TypeCompatScore(callRef.Parameters[i].ParameterType, cand.Parameters[map[i]].ParameterType, isParam: true);
                if (pc < 0)
                    return null;
                score += pc;
            }

            var mappedNew = new HashSet<int>(map);
            int insertedCount = 0;
            for (int j = 0; j < newCount; j++)
            {
                if (mappedNew.Contains(j))
                    continue;
                ParameterDefinition extraParam = cand.Parameters[j];
                if (!CanSupplyDefaultForParameter(extraParam))
                    return null;
                insertedCount++;
                score += extraParam.HasDefault ? 4 : 8;
            }

            if (!isPurePrefix)
                score += 3;

            // Don't trigger if nothing actually differs
            if (insertedCount == 0 && retFix == ReturnFixKind.None && score == 0)
                return null;

            return new CallAdaptation
            {
                Target = cand,
                Score = score,
                OldToNewMap = map,
                ReturnFix = retFix,
            };
        }
        else
        {
            // New method has FEWER parameters: allow dropping up to 3 trailing args when prefix matches cleanly.
            int dropped = oldCount - newCount;
            if (dropped > 3)
                return null;

            for (int i = 0; i < newCount; i++)
            {
                int pc = TypeCompatScore(callRef.Parameters[i].ParameterType, cand.Parameters[i].ParameterType, isParam: true);
                if (pc < 0)
                    return null;
                score += pc;
            }
            score += dropped * 7;

            return new CallAdaptation
            {
                Target = cand,
                Score = score,
                TrailingDropCount = dropped,
                ReturnFix = retFix,
            };
        }
    }

    private static int ApplyCallAdaptation(
        ModuleDefinition mod,
        MethodBody body,
        Instruction callIns,
        MethodReference oldCallRef,
        CallAdaptation plan)
    {
        ILProcessor il = body.GetILProcessor();
        int insertedBefore = 0;
        int insertedAfter = 0;

        MethodReference importedTarget = ImportTargetCall(mod, oldCallRef, plan.Target);
        int oldCount = oldCallRef.Parameters.Count;
        int newCount = plan.Target.Parameters.Count;

        if (plan.TrailingDropCount > 0)
        {
            for (int k = 0; k < plan.TrailingDropCount; k++)
            {
                InsertBeforePreservingBranches(body, callIns, il.Create(OpCodes.Pop));
                insertedBefore++;
            }
        }
        else if (plan.OldToNewMap != null && newCount > oldCount)
        {
            // Find the earliest inserted slot in [0..newCount-1]
            var mappedNew = new HashSet<int>(plan.OldToNewMap);
            int firstInserted = 0;
            while (firstInserted < newCount && mappedNew.Contains(firstInserted))
                firstInserted++;

            if (firstInserted == oldCount)
            {
                // Pure trailing defaults — just push them right before the call!
                for (int j = oldCount; j < newCount; j++)
                {
                    foreach (Instruction push in CreateDefaultPushInstructions(mod, body, il, plan.Target.Parameters[j]))
                    {
                        InsertBeforePreservingBranches(body, callIns, push);
                        insertedBefore++;
                    }
                }
            }
            else
            {
                // Middle insertion! Spill old arguments from index `firstInserted`..`oldCount-1` into locals,
                // then reload old args + push inserted defaults in the new parameter order.
                var spilledLocals = new VariableDefinition[oldCount - firstInserted];
                for (int k = oldCount - 1; k >= firstInserted; k--)
                {
                    var local = new VariableDefinition(mod.ImportReference(oldCallRef.Parameters[k].ParameterType));
                    body.Variables.Add(local);
                    spilledLocals[k - firstInserted] = local;
                    InsertBeforePreservingBranches(body, callIns, il.Create(OpCodes.Stloc, local));
                    insertedBefore++;
                }

                var newSlotToOld = new Dictionary<int, int>();
                for (int k = 0; k < oldCount; k++)
                    newSlotToOld[plan.OldToNewMap[k]] = k;

                for (int j = firstInserted; j < newCount; j++)
                {
                    if (newSlotToOld.TryGetValue(j, out int oldIdx))
                    {
                        InsertBeforePreservingBranches(body, callIns, il.Create(OpCodes.Ldloc, spilledLocals[oldIdx - firstInserted]));
                        insertedBefore++;
                    }
                    else
                    {
                        foreach (Instruction push in CreateDefaultPushInstructions(mod, body, il, plan.Target.Parameters[j]))
                        {
                            InsertBeforePreservingBranches(body, callIns, push);
                            insertedBefore++;
                        }
                    }
                }
            }
        }

        callIns.Operand = importedTarget;

        if (plan.ReturnFix == ReturnFixKind.PopResult)
        {
            il.InsertAfter(callIns, il.Create(OpCodes.Pop));
            insertedAfter = 1;
        }
        else if (plan.ReturnFix == ReturnFixKind.PushDefault)
        {
            Instruction cursor = callIns;
            foreach (Instruction push in CreateDefaultTypeInstructions(mod, body, il, mod.ImportReference(oldCallRef.ReturnType)))
            {
                il.InsertAfter(cursor, push);
                cursor = push;
                insertedAfter++;
            }
        }

        return insertedBefore + insertedAfter;
    }

    // -------------------------------------------------------------------------
    // Pass 4: Known Framework Auto-Fixes (RitsuLib, 0Harmony, Legacy Damage Hook)
    // -------------------------------------------------------------------------
    private static int RewriteKnownFrameworks(ModuleDefinition mod, ModuleDefinition game, ModuleDefinition fixes, CompatRewriteResult report)
    {
        int edits = 0;

        // 4A. Normalize 0Harmony assembly references to match StS2Mono's patched 0Harmony.dll (2.4.2.0).
        foreach (AssemblyNameReference reference in mod.AssemblyReferences)
        {
            if (string.Equals(reference.Name, "0Harmony", StringComparison.OrdinalIgnoreCase)
                && reference.Version != new Version(2, 4, 2, 0))
            {
                reference.Version = new Version(2, 4, 2, 0);
                edits++;
                report.Actions.Add("已将 0Harmony 引用版本统一对齐到 StS2Mono 2.4.2 适配版");
            }
        }

        // 4B. Auto-patch RitsuLib PatchInliningGuard.CreateInliningDisabler on ANY version of RitsuLib.
        TypeDefinition? ritsuGuard = mod.GetType("STS2RitsuLib.Patching.Core.PatchInliningGuard");
        MethodDefinition? factory = ritsuGuard?.Methods.FirstOrDefault(m => m.Name == "CreateInliningDisabler" && m.IsStatic && m.HasBody);
        if (factory != null)
        {
            bool alreadyPatched = factory.Body.Instructions.Any(i =>
                i.Operand is MethodReference mr && mr.Name is "IsStS2MonoInterpreterReady" or "UsesStS2MonoInterpreterDetours");
            if (!alreadyPatched)
            {
                MethodReference isReady = ImportFixMethod(mod, fixes, "StS2Mono.GameFixes.CompatGameShims", "IsStS2MonoInterpreterReady");
                MethodReference safeFn = ImportFixMethod(mod, fixes, "StS2Mono.GameFixes.CompatGameShims", "InterpreterInliningAlreadyDisabled");

                TypeReference targetDelegate = factory.ReturnType;
                var newDelegate = new MethodReference(".ctor", mod.TypeSystem.Void, targetDelegate) { HasThis = true };
                newDelegate.Parameters.Add(new ParameterDefinition(mod.TypeSystem.Object));
                newDelegate.Parameters.Add(new ParameterDefinition(mod.TypeSystem.IntPtr));

                factory.Body.SimplifyMacros();
                ILProcessor il = factory.Body.GetILProcessor();
                Instruction origFirst = factory.Body.Instructions[0];
                il.InsertBefore(origFirst, il.Create(OpCodes.Call, isReady));
                il.InsertBefore(origFirst, il.Create(OpCodes.Brfalse, origFirst));
                il.InsertBefore(origFirst, il.Create(OpCodes.Ldnull));
                il.InsertBefore(origFirst, il.Create(OpCodes.Ldftn, safeFn));
                il.InsertBefore(origFirst, il.Create(OpCodes.Newobj, newDelegate));
                il.InsertBefore(origFirst, il.Create(OpCodes.Ret));
                factory.Body.OptimizeMacros();

                edits++;
                report.Actions.Add("已自动为 RitsuLib 注入 StS2Mono 解释器内联守卫适配");
            }
        }

        // 4C. Adapt legacy CreatureCmd.Damage(..., IEnumerable<Creature>, ...) Harmony patches to v0.113+/v0.114's
        // CreatureCmd.Damage(..., IEnumerable<DamageTargetData>, ...) core overload (which AttackCommand now calls directly).
        // Skip mods that already reference DamageTargetData directly.
        bool gameHasDamageTargetData = game.GetType("MegaCrit.Sts2.Core.Entities.Creatures.DamageTargetData") != null;
        bool modKnowsDamageTargetData = mod.GetTypeReferences().Any(tr =>
            string.Equals(tr.Name, "DamageTargetData", StringComparison.Ordinal));
        if (gameHasDamageTargetData && !modKnowsDamageTargetData)
        {
            MethodReference? patchDamageCompatRef = null;
            int damageHookEdits = 0;
            foreach (TypeDefinition type in AllTypes(mod.Types))
            {
                if (!TypeTargetsLegacyCreatureCmdDamage(type))
                    continue;

                foreach (MethodDefinition method in type.Methods)
                {
                    if (!method.HasBody)
                        continue;

                    foreach (Instruction ins in method.Body.Instructions)
                    {
                        if (ins.OpCode != OpCodes.Callvirt && ins.OpCode != OpCodes.Call)
                            continue;
                        if (ins.Operand is not MethodReference mr)
                            continue;
                        if (!string.Equals(mr.DeclaringType?.FullName, "HarmonyLib.Harmony", StringComparison.Ordinal)
                            || !string.Equals(mr.Name, "Patch", StringComparison.Ordinal)
                            || !mr.HasThis
                            || mr.Parameters.Count != 5)
                        {
                            continue;
                        }

                        patchDamageCompatRef ??= ImportFixMethod(mod, fixes, "StS2Mono.GameFixes.CompatHarmonyBridge", "PatchDamageCompat");
                        ins.OpCode = OpCodes.Call;
                        ins.Operand = patchDamageCompatRef;
                        damageHookEdits++;
                    }
                }
            }

            if (damageHookEdits > 0)
            {
                edits += damageHookEdits;
                report.Actions.Add("已自动适配旧版 CreatureCmd.Damage(IEnumerable<Creature>) Harmony 补丁至 v0.114 DamageTargetData 核心重载");
            }
        }

        return edits;
    }

    private static bool TypeTargetsLegacyCreatureCmdDamage(TypeDefinition type)
    {
        bool hasCreatureCmd = false;
        bool hasDamageLiteral = false;
        bool hasCreatureEnumerable = false;

        foreach (MethodDefinition method in type.Methods)
        {
            if (!method.HasBody)
                continue;
            foreach (Instruction ins in method.Body.Instructions)
            {
                if (ins.OpCode == OpCodes.Ldstr && ins.Operand is string s)
                {
                    if (string.Equals(s, "Damage", StringComparison.Ordinal))
                        hasDamageLiteral = true;
                }
                else if (ins.OpCode == OpCodes.Ldtoken && ins.Operand is TypeReference tr)
                {
                    string full = tr.FullName;
                    if (string.Equals(full, "MegaCrit.Sts2.Core.Commands.CreatureCmd", StringComparison.Ordinal))
                        hasCreatureCmd = true;
                    else if (string.Equals(full, "System.Collections.Generic.IEnumerable`1<MegaCrit.Sts2.Core.Entities.Creatures.Creature>", StringComparison.Ordinal))
                        hasCreatureEnumerable = true;
                }
            }
        }

        return hasCreatureCmd && hasDamageLiteral && hasCreatureEnumerable;
    }

    // -------------------------------------------------------------------------
    // Pass 5: Cross-Platform IO, Dynamic Loader Bridge & Desktop API Rewrite
    // -------------------------------------------------------------------------
    private static int RewriteCrossPlatformIoAndDesktop(ModuleDefinition mod, ModuleDefinition fixes, CompatRewriteResult report)
    {
        int ioEdits = 0;
        int processEdits = 0;
        int loaderEdits = 0;
        int rdEdits = 0;
        int cursorEdits = 0;
        var cache = new Dictionary<string, MethodReference>(StringComparer.Ordinal);

        MethodReference? GetCompat(string typeName, string methodName, string[] paramTypes)
        {
            string key = $"{typeName}::{methodName}({string.Join(",", paramTypes)})";
            if (cache.TryGetValue(key, out MethodReference? found))
                return found;

            TypeDefinition? t = fixes.GetType(typeName);
            MethodDefinition? m = t?.Methods.FirstOrDefault(x =>
                x.Name == methodName && x.Parameters.Count == paramTypes.Length
                && x.Parameters.Select(p => p.ParameterType.FullName).SequenceEqual(paramTypes));
            if (m == null)
                return null;

            found = mod.ImportReference(m);
            cache[key] = found;
            return found;
        }

        foreach (TypeDefinition type in AllTypes(mod.Types))
        {
            foreach (MethodDefinition method in type.Methods)
            {
                if (!method.HasBody)
                    continue;

                foreach (Instruction ins in method.Body.Instructions)
                {
                    if (ins.OpCode.Code is not (Code.Call or Code.Callvirt) || ins.Operand is not MethodReference mr)
                        continue;

                    string decl = mr.DeclaringType.FullName;
                    if (ins.OpCode.Code == Code.Call && decl == "System.IO.File")
                    {
                        string? mapped = mr.Name switch
                        {
                            "Exists" => "FileExists",
                            "ReadAllText" => "ReadAllText",
                            "ReadAllTextAsync" => "ReadAllTextAsync",
                            "ReadAllLines" => "ReadAllLines",
                            "ReadAllBytes" => "ReadAllBytes",
                            "ReadAllBytesAsync" => "ReadAllBytesAsync",
                            "OpenRead" => "OpenRead",
                            "OpenText" => "OpenText",
                            "Open" => "Open",
                            "WriteAllText" => "WriteAllText",
                            "WriteAllBytes" => "WriteAllBytes",
                            "AppendAllText" => "AppendAllText",
                            _ => null,
                        };
                        if (mapped != null)
                        {
                            string[] pTypes = mr.Parameters.Select(p => p.ParameterType.FullName).ToArray();
                            MethodReference? replacement = GetCompat("StS2Mono.GameFixes.CompatFileIo", mapped, pTypes);
                            if (replacement != null)
                            {
                                ins.Operand = replacement;
                                ioEdits++;
                            }
                        }
                    }
                    else if (ins.OpCode.Code == Code.Call && decl == "System.IO.Directory")
                    {
                        string? mapped = mr.Name switch
                        {
                            "Exists" => "DirectoryExists",
                            "GetFiles" => "GetFiles",
                            "GetDirectories" => "GetDirectories",
                            "EnumerateFiles" => "EnumerateFiles",
                            "EnumerateDirectories" => "EnumerateDirectories",
                            _ => null,
                        };
                        if (mapped != null)
                        {
                            string[] pTypes = mr.Parameters.Select(p => p.ParameterType.FullName).ToArray();
                            MethodReference? replacement = GetCompat("StS2Mono.GameFixes.CompatFileIo", mapped, pTypes);
                            if (replacement != null)
                            {
                                ins.Operand = replacement;
                                ioEdits++;
                            }
                        }
                    }
                    else if (ins.OpCode.Code == Code.Call && decl == "System.Diagnostics.Process" && mr.Name == "Start")
                    {
                        string[] pTypes = mr.Parameters.Select(p => p.ParameterType.FullName).ToArray();
                        MethodReference? replacement = GetCompat("StS2Mono.GameFixes.CompatDesktopShims", "ProcessStart", pTypes);
                        if (replacement != null)
                        {
                            ins.Operand = replacement;
                            processEdits++;
                        }
                    }
                    else if (decl == "System.Runtime.Loader.AssemblyLoadContext")
                    {
                        string? mapped = mr.Name switch
                        {
                            "LoadFromAssemblyPath" => "LoadFromAssemblyPath",
                            "LoadFromStream" => "LoadFromStream",
                            _ => null,
                        };
                        if (mapped != null)
                        {
                            string[] pTypes = new[] { "System.Runtime.Loader.AssemblyLoadContext" }
                                .Concat(mr.Parameters.Select(p => p.ParameterType.FullName))
                                .ToArray();
                            MethodReference? replacement = GetCompat("StS2Mono.GameFixes.CompatAssemblyBridge", mapped, pTypes);
                            if (replacement != null)
                            {
                                ins.OpCode = OpCodes.Call;
                                ins.Operand = replacement;
                                loaderEdits++;
                            }
                        }
                    }
                    else if (ins.OpCode.Code == Code.Call && decl == "System.Reflection.Assembly")
                    {
                        string? mapped = mr.Name switch
                        {
                            "LoadFrom" => "LoadFrom",
                            "LoadFile" => "LoadFile",
                            "Load" => "LoadBytes",
                            _ => null,
                        };
                        if (mapped != null)
                        {
                            string[] pTypes = mr.Parameters.Select(p => p.ParameterType.FullName).ToArray();
                            MethodReference? replacement = GetCompat("StS2Mono.GameFixes.CompatAssemblyBridge", mapped, pTypes);
                            if (replacement != null)
                            {
                                ins.Operand = replacement;
                                loaderEdits++;
                            }
                        }
                    }
                    else if (decl == "Godot.RenderingDevice")
                    {
                        string? mapped = mr.Name switch
                        {
                            "ShaderCompileSpirVFromSource" => "ShaderCompileSpirVFromSource",
                            "TextureIsFormatSupportedForUsage" => "TextureIsFormatSupportedForUsage",
                            "TextureCreate" => "TextureCreate",
                            _ => null,
                        };
                        if (mapped != null)
                        {
                            string[] pTypes = new[] { "Godot.RenderingDevice" }
                                .Concat(mr.Parameters.Select(p => p.ParameterType.FullName))
                                .ToArray();
                            MethodReference? replacement = GetCompat("StS2Mono.GameFixes.CompatRenderingShims", mapped, pTypes);
                            if (replacement != null)
                            {
                                ins.OpCode = OpCodes.Call;
                                ins.Operand = replacement;
                                rdEdits++;
                            }
                        }
                    }
                    else if ((decl == "Godot.Input" && mr.Name is "SetCustomMouseCursor" or "set_MouseMode" or "WarpMouse")
                        || (decl == "Godot.DisplayServer" && mr.Name is "CursorSetCustomImage" or "MouseSetMode"))
                    {
                        string mapped = mr.Name switch
                        {
                            "SetCustomMouseCursor" => "SetCustomMouseCursorSafe",
                            "CursorSetCustomImage" => "CursorSetCustomImageSafe",
                            "set_MouseMode" => "SetMouseModeSafe",
                            "MouseSetMode" => "MouseSetModeSafe",
                            "WarpMouse" => "WarpMouseSafe",
                            _ => "",
                        };
                        string[] pTypes = mr.Parameters.Select(p => p.ParameterType.FullName).ToArray();
                        MethodReference? replacement = GetCompat("StS2Mono.GameFixes.CompatGameShims", mapped, pTypes);
                        if (replacement != null)
                        {
                            ins.OpCode = OpCodes.Call;
                            ins.Operand = replacement;
                            cursorEdits++;
                        }
                    }
                }
            }
        }

        if (ioEdits > 0)
            report.Actions.Add($"已将 {ioEdits} 处文件/目录 IO 重写为 iOS 大小写与沙盒兼容路径");
        if (loaderEdits > 0)
            report.Actions.Add($"已接管 {loaderEdits} 处多版本模组动态程序集加载（自动保留原始路径并适配子 DLL）");
        if (processEdits > 0)
            report.Actions.Add($"已将 {processEdits} 处桌面 Process.Start 调用重定向为 iOS 安全实现");
        if (rdEdits > 0)
            report.Actions.Add($"已为 {rdEdits} 处 RenderingDevice 渲染管线调用注入 iOS Metal 格式兼容适配");
        if (cursorEdits > 0)
            report.Actions.Add($"已为 {cursorEdits} 处自定义鼠标指针调用注入 iOS 静默兼容垫片（消除无指针警告刷屏）");

        return ioEdits + processEdits + loaderEdits + rdEdits + cursorEdits;
    }

    /// <summary>
    /// Redirects Assembly.Location / CodeBase / Module.FullyQualifiedName inside rewritten DLLs
    /// back to the original mod path so multi-version loaders locate variants.manifest &amp; lib/ cleanly.
    /// </summary>
    private static int RewriteAssemblyLocationCalls(ModuleDefinition mod, ModuleDefinition fixes)
    {
        TypeDefinition? bridgeType = fixes.GetType("StS2Mono.GameFixes.CompatAssemblyBridge");
        if (bridgeType == null)
            return 0;

        MethodReference? getLoc = null;
        MethodReference? getCodeBase = null;
        MethodReference? getModPath = null;
        int count = 0;

        foreach (TypeDefinition type in AllTypes(mod.Types))
        {
            foreach (MethodDefinition method in type.Methods)
            {
                if (!method.HasBody)
                    continue;

                foreach (Instruction ins in method.Body.Instructions)
                {
                    if (ins.OpCode.Code is not (Code.Call or Code.Callvirt) || ins.Operand is not MethodReference mr)
                        continue;

                    if (mr.Parameters.Count != 0)
                        continue;

                    string decl = mr.DeclaringType.FullName;
                    if (decl == "System.Reflection.Assembly" && mr.Name == "get_Location")
                    {
                        getLoc ??= mod.ImportReference(bridgeType.Methods.First(m => m.Name == "GetLocation"));
                        ins.OpCode = OpCodes.Call;
                        ins.Operand = getLoc;
                        count++;
                    }
                    else if (decl == "System.Reflection.Assembly" && mr.Name == "get_CodeBase")
                    {
                        getCodeBase ??= mod.ImportReference(bridgeType.Methods.First(m => m.Name == "GetCodeBase"));
                        ins.OpCode = OpCodes.Call;
                        ins.Operand = getCodeBase;
                        count++;
                    }
                    else if (decl == "System.Reflection.Module" && mr.Name == "get_FullyQualifiedName")
                    {
                        getModPath ??= mod.ImportReference(bridgeType.Methods.First(m => m.Name == "GetModuleFullyQualifiedName"));
                        ins.OpCode = OpCodes.Call;
                        ins.Operand = getModPath;
                        count++;
                    }
                }
            }
        }
        return count;
    }

    // -------------------------------------------------------------------------
    // Pass 6: Missing Game Type Diagnostics
    // -------------------------------------------------------------------------
    private static void AuditMissingGameTypes(ModuleDefinition mod, ModuleDefinition game, CompatRewriteResult report)
    {
        var missing = new HashSet<string>(StringComparer.Ordinal);
        foreach (TypeReference tr in mod.GetTypeReferences())
        {
            if (!TargetsAssembly(tr, "sts2"))
                continue;
            if (tr.FullName.Contains('<'))
                continue;
            if (FindGameType(game, tr) == null)
                missing.Add(tr.FullName);
        }

        if (missing.Count > 0)
        {
            string preview = string.Join(", ", missing.Take(4).Select(s => s.Split('.').Last()));
            if (missing.Count > 4)
                preview += $" 等共 {missing.Count} 个";
            report.Warnings.Add($"该模组引用了 v0.114.0 已删除的游戏类型（{preview}），相关补丁类将自动跳过");
        }
    }

    // -------------------------------------------------------------------------
    // Helpers
    // -------------------------------------------------------------------------
    private static void EnsureGameModuleLoaded(string gameDllPath)
    {
        lock (GameModuleSync)
        {
            if (cachedGameModule != null && string.Equals(cachedGamePath, gameDllPath, StringComparison.OrdinalIgnoreCase))
                return;

            cachedGameModule?.Dispose();
            var resolver = new DefaultAssemblyResolver();
            AddSearchDirIfExists(resolver, Path.GetDirectoryName(gameDllPath));
            AddSearchDirIfExists(resolver, Path.GetDirectoryName(typeof(Godot.Node).Assembly.Location));
            AddSearchDirIfExists(resolver, Path.GetDirectoryName(typeof(object).Assembly.Location));
            AddSearchDirIfExists(resolver, AppContext.BaseDirectory);
            AddSearchDirIfExists(resolver, ModControlStore.DotnetDir);
            cachedGameModule = ModuleDefinition.ReadModule(gameDllPath, new ReaderParameters
            {
                AssemblyResolver = resolver,
                InMemory = true,
                ReadingMode = ReadingMode.Deferred,
            });
            cachedGamePath = gameDllPath;
            cachedGameHash = ComputeFileHash16(gameDllPath);
        }
    }

    private static void AddSearchDirIfExists(BaseAssemblyResolver resolver, string? dir)
    {
        if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir))
            return;
        if (!resolver.GetSearchDirectories().Any(d => string.Equals(d, dir, StringComparison.OrdinalIgnoreCase)))
            resolver.AddSearchDirectory(dir);
    }

    private static void AddModSiblingSearchDirs(BaseAssemblyResolver resolver)
    {
        try
        {
            string modsDir = ModControlStore.ModsDir;
            if (!Directory.Exists(modsDir))
                return;
            AddSearchDirIfExists(resolver, modsDir);
            foreach (string sub in Directory.EnumerateDirectories(modsDir))
            {
                string name = Path.GetFileName(sub);
                if (name.StartsWith(".", StringComparison.Ordinal))
                    continue;
                AddSearchDirIfExists(resolver, sub);
            }
        }
        catch
        {
            // Ignore directory enumeration failures.
        }
    }

    private static TypeDefinition? SafeResolve(TypeReference? tr)
    {
        if (tr == null)
            return null;
        try
        {
            return tr.Resolve();
        }
        catch
        {
            return null;
        }
    }

    private static string ResolveGameDllPath(string? explicitPath)
    {
        if (!string.IsNullOrWhiteSpace(explicitPath))
            return explicitPath;
        return ResolveLoadedGameDllPath();
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private static string ResolveLoadedGameDllPath()
    {
        string? loc = typeof(MegaCrit.Sts2.Core.Modding.ModManager).Assembly.Location;
        if (!string.IsNullOrEmpty(loc) && File.Exists(loc))
            return loc;
        return Path.Combine(ModControlStore.DotnetDir, "sts2.dll");
    }

    private static string ResolveFixesDllPath(string? explicitPath)
    {
        if (!string.IsNullOrWhiteSpace(explicitPath))
            return explicitPath;
        string loc = typeof(ModCompatRewriter).Assembly.Location;
        if (!string.IsNullOrEmpty(loc) && File.Exists(loc))
            return loc;
        return Path.Combine(ModControlStore.DotnetDir, "StS2Mono.GameFixes.dll");
    }

    private static string ComputeFileHash16(string path)
    {
        using FileStream fs = File.OpenRead(path);
        byte[] hash = SHA256.HashData(fs);
        return Convert.ToHexString(hash).Substring(0, 16).ToLowerInvariant();
    }

    private static string SanitizePathSegment(string input)
    {
        var sb = new StringBuilder(input.Length);
        foreach (char c in input)
            sb.Append(char.IsLetterOrDigit(c) || c is '-' or '_' or '.' ? c : '_');
        return sb.Length == 0 ? "mod" : sb.ToString();
    }

    private static string StripNativeLibExtension(string moduleName)
    {
        string name = Path.GetFileName(moduleName.Trim());
        if (name.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
            return name[..^4];
        if (name.EndsWith(".dylib", StringComparison.OrdinalIgnoreCase))
            return name[..^6];
        if (name.EndsWith(".so", StringComparison.OrdinalIgnoreCase))
            return name[..^3];

        // Handle versioned Linux ELF SONAMEs such as libgio-2.0.so.0, libdl.so.2, libX11.so.6.4.0.
        int soIdx = name.IndexOf(".so.", StringComparison.OrdinalIgnoreCase);
        if (soIdx > 0)
        {
            ReadOnlySpan<char> suffix = name.AsSpan(soIdx + 4);
            if (!suffix.IsEmpty)
            {
                bool allVerChars = true;
                foreach (char c in suffix)
                {
                    if (!char.IsAsciiDigit(c) && c != '.')
                    {
                        allVerChars = false;
                        break;
                    }
                }
                if (allVerChars)
                    return name[..soIdx];
            }
        }
        return name;
    }

    private static IEnumerable<TypeDefinition> AllTypes(IEnumerable<TypeDefinition> types)
    {
        foreach (TypeDefinition t in types)
        {
            yield return t;
            foreach (TypeDefinition nested in AllTypes(t.NestedTypes))
                yield return nested;
        }
    }

    private static bool TargetsAssembly(TypeReference tr, string assemblyName)
    {
        TypeReference elem = tr.GetElementType();
        if (elem.Scope is AssemblyNameReference anr)
            return string.Equals(anr.Name, assemblyName, StringComparison.OrdinalIgnoreCase);
        if (elem.Scope is ModuleDefinition md)
            return string.Equals(md.Assembly?.Name?.Name, assemblyName, StringComparison.OrdinalIgnoreCase);
        return false;
    }

    private static TypeDefinition? FindGameType(ModuleDefinition game, TypeReference tr)
    {
        string fullName = tr.GetElementType().FullName;
        return game.GetType(fullName);
    }

    private static List<TypeDefinition> CollectGameBaseChain(TypeDefinition modType, ModuleDefinition mod, ModuleDefinition game)
    {
        var result = new List<TypeDefinition>();
        TypeReference? cur = modType.BaseType;
        int guard = 0;
        while (cur != null && guard++ < 24)
        {
            if (TargetsAssembly(cur, "sts2"))
            {
                TypeDefinition? gameType = FindGameType(game, cur);
                while (gameType != null && gameType.Module == game && guard++ < 32)
                {
                    result.Add(gameType);
                    gameType = gameType.BaseType?.Scope == game
                        ? game.GetType(gameType.BaseType.GetElementType().FullName)
                        : null;
                }
                break;
            }
            if (cur.Scope == mod)
            {
                TypeDefinition? local = mod.GetType(cur.GetElementType().FullName);
                cur = local?.BaseType;
            }
            else
            {
                break;
            }
        }
        return result;
    }

    private static List<TypeDefinition> CollectModBaseChain(TypeDefinition modType, ModuleDefinition mod)
    {
        var result = new List<TypeDefinition>();
        TypeReference? cur = modType.BaseType;
        int guard = 0;
        while (cur != null && cur.Scope == mod && guard++ < 16)
        {
            TypeDefinition? local = mod.GetType(cur.GetElementType().FullName);
            if (local == null)
                break;
            result.Add(local);
            cur = local.BaseType;
        }
        return result;
    }

    private static List<TypeDefinition> CollectExternalBaseChain(List<TypeDefinition> gameBases, out bool chainComplete)
    {
        var result = new List<TypeDefinition>();
        chainComplete = false;
        if (gameBases.Count == 0)
            return result;

        TypeReference? curRef = gameBases[^1].BaseType;
        int guard = 0;
        while (curRef != null && guard++ < 24)
        {
            TypeDefinition? resolved = SafeResolve(curRef);
            if (resolved == null)
            {
                chainComplete = false;
                return result;
            }
            result.Add(resolved);
            curRef = resolved.BaseType;
        }

        chainComplete = curRef == null;
        return result;
    }

    private static TypeDefinition? ResolveBaseType(TypeDefinition td)
    {
        if (td.BaseType == null)
            return null;
        if (td.BaseType.Scope == td.Module)
            return td.Module.GetType(td.BaseType.GetElementType().FullName);
        return SafeResolve(td.BaseType);
    }

    private static List<MethodDefinition> CollectUnimplementedGameAbstracts(
        TypeDefinition modType,
        ModuleDefinition mod,
        List<TypeDefinition> gameBases)
    {
        var implemented = new HashSet<string>(StringComparer.Ordinal);
        void RecordImplemented(TypeDefinition t)
        {
            foreach (MethodDefinition m in t.Methods)
                if (!m.IsAbstract && m.IsVirtual)
                    implemented.Add(MethodSignatureKey(m));
        }

        RecordImplemented(modType);
        foreach (TypeDefinition mb in CollectModBaseChain(modType, mod))
            RecordImplemented(mb);
        foreach (TypeDefinition gb in gameBases)
            RecordImplemented(gb);

        var missing = new List<MethodDefinition>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (TypeDefinition gb in gameBases)
        {
            foreach (MethodDefinition m in gb.Methods)
            {
                if (!m.IsAbstract)
                    continue;
                string key = MethodSignatureKey(m);
                if (!implemented.Contains(key) && seen.Add(key))
                    missing.Add(m);
            }
        }
        return missing;
    }

    private static string CanonicalTypeKey(TypeReference tr)
    {
        switch (tr)
        {
            case GenericParameter gp:
                return gp.Type == GenericParameterType.Method ? $"!!{gp.Position}" : $"!{gp.Position}";
            case GenericInstanceType git:
                return $"{CanonicalTypeKey(git.ElementType)}<{string.Join(",", git.GenericArguments.Select(CanonicalTypeKey))}>";
            case ArrayType at:
                return $"{CanonicalTypeKey(at.ElementType)}[{(at.Rank > 1 ? new string(',', at.Rank - 1) : "")}]";
            case ByReferenceType brt:
                return $"{CanonicalTypeKey(brt.ElementType)}&";
            case PointerType pt:
                return $"{CanonicalTypeKey(pt.ElementType)}*";
            case RequiredModifierType rmt:
                return CanonicalTypeKey(rmt.ElementType);
            case OptionalModifierType omt:
                return CanonicalTypeKey(omt.ElementType);
            case PinnedType pin:
                return CanonicalTypeKey(pin.ElementType);
            default:
                return StripModReq(tr.FullName);
        }
    }

    private static string MethodSignatureKey(MethodReference m)
    {
        var sb = new StringBuilder();
        sb.Append(m.Name).Append('(');
        for (int i = 0; i < m.Parameters.Count; i++)
        {
            if (i > 0) sb.Append(',');
            sb.Append(CanonicalTypeKey(m.Parameters[i].ParameterType));
        }
        sb.Append(')');
        return sb.ToString();
    }

    private static string StripModReq(string fullName)
    {
        int idx = fullName.IndexOf(" modreq(", StringComparison.Ordinal);
        if (idx >= 0) fullName = fullName[..idx];
        idx = fullName.IndexOf(" modopt(", StringComparison.Ordinal);
        if (idx >= 0) fullName = fullName[..idx];
        return fullName;
    }

    private static bool HasExactVirtualMatch(MethodDefinition m, List<TypeDefinition> allBases)
    {
        string key = MethodSignatureKey(m);
        foreach (TypeDefinition b in allBases)
            if (b.Methods.Any(x => x.IsVirtual && MethodSignatureKey(x) == key))
                return true;
        return false;
    }

    private static bool HasAnyVirtualWithName(string name, List<TypeDefinition> allBases) =>
        allBases.Any(b => b.Methods.Any(x => x.IsVirtual && x.Name == name));

    private static bool HasExactMethod(TypeDefinition t, MethodDefinition m)
    {
        string key = MethodSignatureKey(m);
        return t.Methods.Any(x => MethodSignatureKey(x) == key);
    }

    private static MethodDefinition? FindDriftedVirtualBase(MethodDefinition oldOverride, List<TypeDefinition> gameBases)
    {
        var candidates = new List<MethodDefinition>();
        foreach (TypeDefinition gb in gameBases)
        {
            foreach (MethodDefinition m in gb.Methods)
            {
                if (!m.IsVirtual || m.IsFinal || m.Name != oldOverride.Name || m.HasGenericParameters)
                    continue;
                if (MatchSubsequence(oldOverride.Parameters, m.Parameters) != null
                    || MatchSubsequence(m.Parameters, oldOverride.Parameters) != null)
                {
                    candidates.Add(m);
                }
            }
            if (candidates.Count > 0)
                break;
        }
        return candidates.Count == 1 ? candidates[0] : null;
    }

    private static bool HasExactMatchingMethodInHierarchy(TypeDefinition startType, MethodReference callRef)
    {
        string key = MethodSignatureKey(callRef);
        string retKey = CanonicalTypeKey(callRef.ReturnType);
        int reqGen = callRef is GenericInstanceMethod gim ? gim.GenericArguments.Count : callRef.GenericParameters.Count;

        var visited = new HashSet<string>(StringComparer.Ordinal);
        var queue = new Queue<TypeDefinition>();
        queue.Enqueue(startType);

        while (queue.Count > 0)
        {
            TypeDefinition cur = queue.Dequeue();
            if (!visited.Add(cur.FullName))
                continue;

            foreach (MethodDefinition m in cur.Methods)
            {
                if (m.HasThis == callRef.HasThis
                    && m.GenericParameters.Count == reqGen
                    && MethodSignatureKey(m) == key
                    && CanonicalTypeKey(m.ReturnType) == retKey)
                {
                    return true;
                }
            }

            TypeDefinition? baseDef = ResolveBaseType(cur);
            if (baseDef != null)
                queue.Enqueue(baseDef);
            if (cur.IsInterface)
            {
                foreach (InterfaceImplementation iface in cur.Interfaces)
                {
                    TypeDefinition? ifaceDef = SafeResolve(iface.InterfaceType);
                    if (ifaceDef != null)
                        queue.Enqueue(ifaceDef);
                }
            }
        }
        return false;
    }

    private static int[]? MatchSubsequence(
        Mono.Collections.Generic.Collection<ParameterDefinition> shorter,
        Mono.Collections.Generic.Collection<ParameterDefinition> longer)
    {
        if (shorter.Count > longer.Count)
            return null;
        var map = new int[shorter.Count];
        int j = 0;
        for (int i = 0; i < shorter.Count; i++)
        {
            bool found = false;
            while (j < longer.Count)
            {
                if (TypeCompatScore(shorter[i].ParameterType, longer[j].ParameterType, isParam: true) >= 0)
                {
                    map[i] = j;
                    j++;
                    found = true;
                    break;
                }
                j++;
            }
            if (!found)
                return null;
        }
        return map;
    }

    private static bool TypesEquivalentForOverride(TypeReference a, TypeReference b) =>
        CanonicalTypeKey(a) == CanonicalTypeKey(b);

    private static int TypeCompatScore(TypeReference requested, TypeReference actual, bool isParam)
    {
        string ra = CanonicalTypeKey(requested);
        string rb = CanonicalTypeKey(actual);
        if (ra == rb)
            return 0;

        if (requested.IsByReference || actual.IsByReference)
            return -1;

        if (requested is GenericParameter rgp && actual is GenericParameter agp)
            return (rgp.Type == agp.Type && rgp.Position == agp.Position) ? 0 : -1;

        if (requested is GenericInstanceType rgit && actual is GenericInstanceType agit)
        {
            if (CanonicalTypeKey(rgit.ElementType) == CanonicalTypeKey(agit.ElementType)
                && rgit.GenericArguments.Count == agit.GenericArguments.Count)
            {
                int total = 0;
                for (int i = 0; i < rgit.GenericArguments.Count; i++)
                {
                    int sub = TypeCompatScore(rgit.GenericArguments[i], agit.GenericArguments[i], isParam);
                    if (sub < 0)
                        return -1;
                    total += sub;
                }
                return total;
            }
        }

        // Interface / class hierarchy widening (e.g. CombatState -> ICombatState, RunState -> IRunState)
        if (!requested.IsValueType && !actual.IsValueType)
        {
            if (actual.FullName == "System.Object" && isParam)
                return 2;
            if (isParam && (rb.EndsWith(".I" + requested.Name, StringComparison.Ordinal) || ra == "System.Object"))
                return 1;
            TypeDefinition? rDef = SafeResolve(requested);
            TypeDefinition? aDef = SafeResolve(actual);
            if (rDef != null && aDef != null)
            {
                if (isParam ? IsAssignableTo(rDef, aDef) : IsAssignableTo(aDef, rDef))
                    return 1;
            }
        }

        // Enum <-> underlying int32/int64
        if (IsInt32OrEnum(requested) && IsInt32OrEnum(actual))
            return 1;

        return -1;
    }

    private static bool IsAssignableTo(TypeDefinition derived, TypeDefinition baseOrIface)
    {
        if (derived.FullName == baseOrIface.FullName)
            return true;
        if (baseOrIface.IsInterface)
        {
            for (TypeDefinition? cur = derived; cur != null; cur = SafeResolve(cur.BaseType))
                if (cur.Interfaces.Any(i => i.InterfaceType.FullName == baseOrIface.FullName))
                    return true;
            return false;
        }
        for (TypeDefinition? cur = SafeResolve(derived.BaseType); cur != null; cur = SafeResolve(cur.BaseType))
            if (cur.FullName == baseOrIface.FullName)
                return true;
        return false;
    }

    private static bool IsInt32OrEnum(TypeReference tr)
    {
        if (tr.MetadataType is MetadataType.Int32 or MetadataType.UInt32 or MetadataType.Int16 or MetadataType.UInt16 or MetadataType.Byte or MetadataType.SByte)
            return true;
        return SafeResolve(tr)?.IsEnum == true;
    }

    private static bool CanSupplyDefaultForParameter(ParameterDefinition p)
    {
        if (p.ParameterType.IsByReference)
            return false;
        if (p.HasDefault)
            return true;
        // Reference types (nullable objects/strings/CardModel?), primitives, enums, and value types can all safely take default.
        return !p.ParameterType.IsGenericParameter;
    }

    private static MethodReference ImportTargetCall(ModuleDefinition mod, MethodReference oldCall, MethodDefinition newTarget)
    {
        MethodReference imported;
        if (oldCall.DeclaringType is GenericInstanceType oldDeclGit)
        {
            MethodReference open = mod.ImportReference(newTarget);
            imported = new MethodReference(open.Name, open.ReturnType, oldDeclGit)
            {
                HasThis = open.HasThis,
                ExplicitThis = open.ExplicitThis,
                CallingConvention = open.CallingConvention,
            };
            foreach (ParameterDefinition p in open.Parameters)
                imported.Parameters.Add(new ParameterDefinition(p.Name, p.Attributes, p.ParameterType));
            foreach (GenericParameter gp in open.GenericParameters)
                imported.GenericParameters.Add(new GenericParameter(gp.Name, imported));
        }
        else
        {
            imported = mod.ImportReference(newTarget);
        }

        if (oldCall is GenericInstanceMethod oldGim && newTarget.HasGenericParameters)
        {
            var newGim = new GenericInstanceMethod(imported);
            foreach (TypeReference ga in oldGim.GenericArguments)
                newGim.GenericArguments.Add(ga);
            return newGim;
        }
        return imported;
    }

    private static MethodReference ImportFixMethod(ModuleDefinition mod, ModuleDefinition fixes, string typeName, string methodName)
    {
        TypeDefinition t = fixes.GetType(typeName) ?? throw new InvalidOperationException($"{typeName} not found in fixes");
        MethodDefinition m = t.Methods.First(x => x.Name == methodName);
        return mod.ImportReference(m);
    }

    private static void InsertBeforePreservingBranches(MethodBody body, Instruction target, Instruction inserted)
    {
        ILProcessor il = body.GetILProcessor();
        il.InsertBefore(target, inserted);
        foreach (Instruction ins in body.Instructions)
        {
            if (ReferenceEquals(ins.Operand, target))
                ins.Operand = inserted;
            else if (ins.Operand is Instruction[] targets)
            {
                for (int k = 0; k < targets.Length; k++)
                    if (ReferenceEquals(targets[k], target))
                        targets[k] = inserted;
            }
        }
        foreach (ExceptionHandler eh in body.ExceptionHandlers)
        {
            if (ReferenceEquals(eh.TryStart, target)) eh.TryStart = inserted;
            if (ReferenceEquals(eh.HandlerStart, target)) eh.HandlerStart = inserted;
            if (ReferenceEquals(eh.FilterStart, target)) eh.FilterStart = inserted;
        }
    }

    private static List<Instruction> CreateDefaultPushInstructions(ModuleDefinition mod, MethodBody body, ILProcessor il, ParameterDefinition p)
    {
        var list = new List<Instruction>();
        TypeReference pt = mod.ImportReference(p.ParameterType);
        if (p.HasDefault)
        {
            object? val = p.Constant;
            if (val == null)
            {
                if (!pt.IsValueType)
                {
                    list.Add(il.Create(OpCodes.Ldnull));
                    return list;
                }
            }
            else if (val is string s)
            {
                list.Add(il.Create(OpCodes.Ldstr, s));
                return list;
            }
            else if (val is bool b)
            {
                list.Add(il.Create(b ? OpCodes.Ldc_I4_1 : OpCodes.Ldc_I4_0));
                return list;
            }
            else if (val is int i32)
            {
                list.Add(il.Create(OpCodes.Ldc_I4, i32));
                return list;
            }
            else if (val is uint u32)
            {
                list.Add(il.Create(OpCodes.Ldc_I4, unchecked((int)u32)));
                return list;
            }
            else if (val is byte u8)
            {
                list.Add(il.Create(OpCodes.Ldc_I4, (int)u8));
                return list;
            }
            else if (val is sbyte i8)
            {
                list.Add(il.Create(OpCodes.Ldc_I4, (int)i8));
                return list;
            }
            else if (val is short i16)
            {
                list.Add(il.Create(OpCodes.Ldc_I4, (int)i16));
                return list;
            }
            else if (val is ushort u16)
            {
                list.Add(il.Create(OpCodes.Ldc_I4, (int)u16));
                return list;
            }
            else if (val is long i64)
            {
                list.Add(il.Create(OpCodes.Ldc_I8, i64));
                return list;
            }
            else if (val is ulong u64)
            {
                list.Add(il.Create(OpCodes.Ldc_I8, unchecked((long)u64)));
                return list;
            }
            else if (val is float f32)
            {
                list.Add(il.Create(OpCodes.Ldc_R4, f32));
                return list;
            }
            else if (val is double f64)
            {
                list.Add(il.Create(OpCodes.Ldc_R8, f64));
                return list;
            }
        }
        return CreateDefaultTypeInstructions(mod, body, il, pt);
    }

    private static List<Instruction> CreateDefaultTypeInstructions(ModuleDefinition mod, MethodBody body, ILProcessor il, TypeReference type)
    {
        var list = new List<Instruction>();
        switch (type.MetadataType)
        {
            case MetadataType.Void:
                return list;
            case MetadataType.Boolean:
            case MetadataType.Char:
            case MetadataType.SByte:
            case MetadataType.Byte:
            case MetadataType.Int16:
            case MetadataType.UInt16:
            case MetadataType.Int32:
            case MetadataType.UInt32:
                list.Add(il.Create(OpCodes.Ldc_I4_0));
                return list;
            case MetadataType.Int64:
            case MetadataType.UInt64:
                list.Add(il.Create(OpCodes.Ldc_I4_0));
                list.Add(il.Create(OpCodes.Conv_I8));
                return list;
            case MetadataType.Single:
                list.Add(il.Create(OpCodes.Ldc_R4, 0f));
                return list;
            case MetadataType.Double:
                list.Add(il.Create(OpCodes.Ldc_R8, 0d));
                return list;
            case MetadataType.IntPtr:
            case MetadataType.UIntPtr:
                list.Add(il.Create(OpCodes.Ldc_I4_0));
                list.Add(il.Create(OpCodes.Conv_I));
                return list;
            case MetadataType.Pointer:
                list.Add(il.Create(OpCodes.Ldc_I4_0));
                list.Add(il.Create(OpCodes.Conv_U));
                return list;
            default:
                if (!type.IsValueType)
                {
                    list.Add(il.Create(OpCodes.Ldnull));
                    return list;
                }
                var local = new VariableDefinition(type);
                body.Variables.Add(local);
                list.Add(il.Create(OpCodes.Ldloca, local));
                list.Add(il.Create(OpCodes.Initobj, type));
                list.Add(il.Create(OpCodes.Ldloc, local));
                return list;
        }
    }

    private static void EmitSafeReturnValue(ModuleDefinition mod, MethodBody body, ILProcessor il, TypeReference retType)
    {
        if (retType.FullName == "System.String")
        {
            il.Emit(OpCodes.Ldstr, "");
            return;
        }
        if (retType.FullName == "System.Threading.Tasks.Task")
        {
            MethodReference completed = mod.ImportReference(typeof(Task).GetProperty(nameof(Task.CompletedTask))!.GetMethod!);
            il.Emit(OpCodes.Call, completed);
            return;
        }
        if (retType is GenericInstanceType git && git.ElementType.FullName == "System.Threading.Tasks.Task`1")
        {
            TypeReference elem = git.GenericArguments[0];
            EmitDefaultValue(mod, body, il, elem);
            MethodInfo openFromResult = typeof(Task).GetMethods().Single(m => m.Name == "FromResult" && m.IsGenericMethodDefinition);
            var closed = new GenericInstanceMethod(mod.ImportReference(openFromResult));
            closed.GenericArguments.Add(elem);
            il.Emit(OpCodes.Call, closed);
            return;
        }
        EmitDefaultValue(mod, body, il, retType);
    }

    private static void EmitDefaultValue(ModuleDefinition mod, MethodBody body, ILProcessor il, TypeReference type)
    {
        foreach (Instruction ins in CreateDefaultTypeInstructions(mod, body, il, type))
            il.Append(ins);
    }

    private static void EmitDefaultForByRef(ModuleDefinition mod, MethodBody body, ILProcessor il, TypeReference elemType)
    {
        if (elemType is PointerType || elemType.MetadataType == MetadataType.Pointer)
        {
            il.Emit(OpCodes.Ldc_I4_0);
            il.Emit(OpCodes.Conv_U);
            il.Emit(OpCodes.Stind_I);
            return;
        }
        if (!elemType.IsValueType)
        {
            il.Emit(OpCodes.Ldnull);
            il.Emit(OpCodes.Stind_Ref);
            return;
        }
        il.Emit(OpCodes.Initobj, elemType);
    }

    private sealed class TolerantAssemblyResolver : DefaultAssemblyResolver
    {
        private readonly Dictionary<string, AssemblyDefinition> syntheticStubs = new(StringComparer.OrdinalIgnoreCase);

        public override AssemblyDefinition Resolve(AssemblyNameReference name, ReaderParameters parameters)
        {
            try
            {
                return base.Resolve(name, parameters);
            }
            catch (AssemblyResolutionException)
            {
                if (syntheticStubs.TryGetValue(name.Name, out AssemblyDefinition? stub))
                    return stub;
                throw;
            }
        }

        public void SynthesizeMissingStubsForWrite(ModuleDefinition mod)
        {
            // Map (assemblyName, fullTypeName) -> underlying primitive constant value (if used as an enum constant)
            var constantSamples = new Dictionary<(string Asm, string FullName), object?>();
            var missingRefs = new List<(string Asm, TypeReference Ref)>();

            void RecordConstant(TypeReference tr, object? constant)
            {
                TypeReference elem = tr.GetElementType();
                if (elem.Scope is AssemblyNameReference anr)
                {
                    var key = (anr.Name, elem.FullName);
                    if (!constantSamples.ContainsKey(key) || constant != null)
                        constantSamples[key] = constant;
                }
            }

            foreach (TypeDefinition t in AllTypes(mod.Types))
            {
                foreach (FieldDefinition f in t.Fields)
                    if (f.HasConstant) RecordConstant(f.FieldType, f.Constant);
                foreach (PropertyDefinition p in t.Properties)
                    if (p.HasConstant) RecordConstant(p.PropertyType, p.Constant);
                foreach (MethodDefinition m in t.Methods)
                    foreach (ParameterDefinition p in m.Parameters)
                        if (p.HasConstant) RecordConstant(p.ParameterType, p.Constant);
            }

            foreach (TypeReference tr in mod.GetTypeReferences())
            {
                if (tr.Scope is not AssemblyNameReference anr)
                    continue;
                if (syntheticStubs.ContainsKey(anr.Name))
                {
                    missingRefs.Add((anr.Name, tr));
                    continue;
                }
                try
                {
                    base.Resolve(anr, new ReaderParameters());
                }
                catch (AssemblyResolutionException)
                {
                    var stubAsm = AssemblyDefinition.CreateAssembly(
                        new AssemblyNameDefinition(anr.Name, anr.Version ?? new Version(1, 0, 0, 0)),
                        anr.Name,
                        ModuleKind.Dll);
                    syntheticStubs[anr.Name] = stubAsm;
                    missingRefs.Add((anr.Name, tr));
                }
            }

            foreach ((string asmName, TypeReference tr) in missingRefs)
            {
                AssemblyDefinition stubAsm = syntheticStubs[asmName];
                ModuleDefinition stubMod = stubAsm.MainModule;
                if (stubMod.GetType(tr.FullName) != null)
                    continue;

                bool isEnumConstant = constantSamples.TryGetValue((asmName, tr.FullName), out object? sample);
                EnsureStubType(stubMod, tr, isEnumConstant, sample);
            }
        }

        private static TypeDefinition EnsureStubType(ModuleDefinition stubMod, TypeReference tr, bool isEnum, object? constantSample)
        {
            TypeDefinition? existing = stubMod.GetType(tr.FullName);
            if (existing != null)
                return existing;

            TypeReference baseType = isEnum
                ? stubMod.ImportReference(typeof(Enum))
                : (tr.IsValueType ? stubMod.ImportReference(typeof(ValueType)) : stubMod.TypeSystem.Object);

            Mono.Cecil.TypeAttributes attrs = tr.IsNested
                ? Mono.Cecil.TypeAttributes.NestedPublic
                : Mono.Cecil.TypeAttributes.Public;
            if (isEnum || tr.IsValueType)
                attrs |= Mono.Cecil.TypeAttributes.Sealed;

            var td = new TypeDefinition(tr.IsNested ? "" : tr.Namespace, tr.Name, attrs, baseType);
            if (isEnum)
            {
                TypeReference underlying = MapConstantUnderlyingType(stubMod, constantSample);
                td.Fields.Add(new FieldDefinition(
                    "value__",
                    Mono.Cecil.FieldAttributes.Public | Mono.Cecil.FieldAttributes.SpecialName | Mono.Cecil.FieldAttributes.RTSpecialName,
                    underlying));
            }

            if (tr.IsNested && tr.DeclaringType != null)
            {
                TypeDefinition parent = EnsureStubType(stubMod, tr.DeclaringType, isEnum: false, constantSample: null);
                parent.NestedTypes.Add(td);
            }
            else
            {
                stubMod.Types.Add(td);
            }
            return td;
        }

        private static TypeReference MapConstantUnderlyingType(ModuleDefinition stubMod, object? sample) => sample switch
        {
            byte => stubMod.TypeSystem.Byte,
            sbyte => stubMod.TypeSystem.SByte,
            short => stubMod.TypeSystem.Int16,
            ushort => stubMod.TypeSystem.UInt16,
            uint => stubMod.TypeSystem.UInt32,
            long => stubMod.TypeSystem.Int64,
            ulong => stubMod.TypeSystem.UInt64,
            _ => stubMod.TypeSystem.Int32,
        };

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                foreach (AssemblyDefinition stub in syntheticStubs.Values)
                    stub.Dispose();
                syntheticStubs.Clear();
            }
            base.Dispose(disposing);
        }
    }
}
