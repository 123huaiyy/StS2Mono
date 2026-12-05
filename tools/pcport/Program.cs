// pcport: makes the PC build's sts2.dll start on iOS under StS2Mono.
//
// The PC build initializes Steam at startup and quits with an error popup when that
// fails, which it always does on iOS, and it starts Sentry crash reporting, whose
// native half isn't in the iOS app. Both are skipped the way the game skips them
// when run from the Godot editor, which is how its developers run it every day:
//   NGame.InitializePlatform()   -> return Task.FromResult(true);
//   SentryService.Initialize()   -> return;
//
// ModelDb also needs Mono's eager static constructors handled, the game version
// file has to be found, and v0.114.0 adds Mod Auto-Compat + Crash Sentinel +
// Native Steam Workshop hooks (see tools/pcport-fixes, built into StS2Mono.GameFixes.dll).
//
// Usage: pcport <in sts2.dll> <out sts2.dll> <StS2Mono.GameFixes.dll | --dxgi-only>

using Mono.Cecil;
using Mono.Cecil.Cil;
using Mono.Cecil.Rocks;

if (args.Length != 3)
{
    Console.Error.WriteLine("usage: pcport <in sts2.dll> <out sts2.dll> <StS2Mono.GameFixes.dll | --dxgi-only>");
    return 2;
}
string input = Path.GetFullPath(args[0]);
string output = Path.GetFullPath(args[1]);
if (string.Equals(input, output, StringComparison.OrdinalIgnoreCase))
{
    Console.Error.WriteLine("input and output must differ");
    return 2;
}

var resolver = new DefaultAssemblyResolver();
resolver.AddSearchDirectory(Path.GetDirectoryName(input)!);
bool hasPdb = File.Exists(Path.ChangeExtension(input, ".pdb"));
using var module = ModuleDefinition.ReadModule(input, new ReaderParameters
{
    AssemblyResolver = resolver,
    ReadSymbols = hasPdb,
    ReadingMode = ReadingMode.Immediate,
});

DllCompatibility.GuardDxgiProbe(module);
if (args[2] == "--dxgi-only")
{
    WriteResult();
    return 0;
}

using var fixes = ModuleDefinition.ReadModule(Path.GetFullPath(args[2]));

MethodDefinition Find(string type, string name)
{
    TypeDefinition t = module.GetType(type) ?? throw new InvalidOperationException($"{type} not found");
    return t.Methods.SingleOrDefault(m => m.Name == name && m.Parameters.Count == 0)
        ?? throw new InvalidOperationException($"{type}.{name}() not found");
}

void Replace(MethodDefinition method, Action<ILProcessor> emit)
{
    // An async method's body only starts its state machine; the new body doesn't.
    foreach (var attribute in method.CustomAttributes.Where(a => a.AttributeType.Name is "AsyncStateMachineAttribute" or "DebuggerStepThroughAttribute").ToList())
        method.CustomAttributes.Remove(attribute);
    MethodBody body = method.Body;
    body.ExceptionHandlers.Clear();
    body.Variables.Clear();
    body.Instructions.Clear();
    emit(body.GetILProcessor());
    method.DebugInformation.SequencePoints.Clear();
    Console.WriteLine($"  {method.FullName}: replaced");
}

MethodDefinition platform = Find("MegaCrit.Sts2.Core.Nodes.NGame", "InitializePlatform");
if (platform.ReturnType.FullName != "System.Threading.Tasks.Task`1<System.Boolean>")
    throw new InvalidOperationException($"unexpected return type {platform.ReturnType.FullName}");
MethodReference fromResult = FromResultOfBool(module);
Replace(platform, il =>
{
    il.Emit(OpCodes.Ldc_I4_1);
    il.Emit(OpCodes.Call, fromResult);
    il.Emit(OpCodes.Ret);
});

MethodDefinition sentry = Find("MegaCrit.Sts2.Core.Debug.SentryService", "Initialize");
if (sentry.ReturnType.MetadataType != MetadataType.Void)
    throw new InvalidOperationException($"unexpected return type {sentry.ReturnType.FullName}");
Replace(sentry, il => il.Emit(OpCodes.Ret));

TypeDefinition fixesType = fixes.GetType("StS2Mono.GameFixes.ModelDbFixes") ?? throw new InvalidOperationException("ModelDbFixes not found");
MethodReference ensureLoadedByType = module.ImportReference(fixesType.Methods.Single(m => m.Name == "EnsureLoaded" && !m.HasGenericParameters && m.Parameters.Count == 1));
MethodReference ensureLoadedGenericDef = module.ImportReference(fixesType.Methods.Single(m => m.Name == "EnsureLoaded" && m.HasGenericParameters && m.Parameters.Count == 0));
MethodReference fixedInit = module.ImportReference(fixesType.Methods.Single(m => m.Name == "Init"));
TypeDefinition modelDb = module.GetType("MegaCrit.Sts2.Core.Models.ModelDb") ?? throw new InvalidOperationException("ModelDb not found");

MethodDefinition init = modelDb.Methods.Single(m => m.Name == "Init" && m.Parameters.Count == 1 && m.Parameters[0].ParameterType.FullName == "System.Type[]");
Replace(init, il =>
{
    il.Emit(OpCodes.Ldarg_0);
    il.Emit(OpCodes.Call, fixedInit);
    il.Emit(OpCodes.Ret);
});

MethodDefinition getOfT = modelDb.Methods.Single(m => m.Name == "Get" && m.HasGenericParameters && m.Parameters.Count == 0);
var ensureLoadedOfT = new GenericInstanceMethod(ensureLoadedGenericDef);
ensureLoadedOfT.GenericArguments.Add(getOfT.GenericParameters[0]);
Prepend(getOfT, il => new[]
{
    il.Create(OpCodes.Call, ensureLoadedOfT),
});
MethodDefinition getByType = modelDb.Methods.Single(m => m.Name == "Get" && !m.HasGenericParameters && m.Parameters.Count == 1 && m.Parameters[0].ParameterType.FullName == "System.Type");
Prepend(getByType, il => new[]
{
    il.Create(OpCodes.Ldarg_0),
    il.Create(OpCodes.Call, ensureLoadedByType),
    il.Create(OpCodes.Pop),
});

TypeDefinition releaseFixes = fixes.GetType("StS2Mono.GameFixes.ReleaseInfoFixes") ?? throw new InvalidOperationException("ReleaseInfoFixes not found");
MethodReference releasePaths = module.ImportReference(releaseFixes.Methods.Single(m => m.Name == "GetPossibleReleaseInfoPaths"));
MethodDefinition gamePaths = Find("MegaCrit.Sts2.Core.Debug.ReleaseInfoManager", "GetPossibleReleaseInfoPaths");
if (gamePaths.ReturnType.FullName != "System.String[]")
    throw new InvalidOperationException($"unexpected return type {gamePaths.ReturnType.FullName}");
Replace(gamePaths, il =>
{
    il.Emit(OpCodes.Call, releasePaths);
    il.Emit(OpCodes.Ret);
});

MethodReference GameFix(string type, string method) =>
    module.ImportReference(fixes.GetType($"StS2Mono.GameFixes.{type}").Methods.Single(m => m.Name == method));

// ---- ModManager hooks: Auto-Compat, Old-Mod Adapter, Crash Sentinel, User Toggle, Workshop Sync ----
TypeDefinition mods = module.GetType("MegaCrit.Sts2.Core.Modding.ModManager")
    ?? throw new InvalidOperationException("ModManager not found");

// 1. Sibling dependency resolution (with Auto-Compat rewriting)
MethodDefinition resolverMethod = mods.Methods.Single(m => m.Name == "HandleAssemblyResolveFailure" && m.Parameters.Count == 2);
Instruction unresolved = resolverMethod.Body.Instructions.Single(i => i.OpCode == OpCodes.Ldnull && i.Next?.OpCode == OpCodes.Ret);
unresolved.OpCode = OpCodes.Ldarg_1;
var resolverIl = resolverMethod.Body.GetILProcessor();
resolverIl.InsertAfter(unresolved, resolverIl.Create(OpCodes.Call, GameFix("ModCompatibility", "ResolveSibling")));

// 2. Skip .sts2compat_cache / __MACOSX during recursive mod directory scanning
MethodDefinition readModsDir = mods.Methods.Single(m => m.Name == "ReadModsInDirRecursive" && m.Parameters.Count == 3);
readModsDir.Body.SimplifyMacros();
{
    ILProcessor il = readModsDir.Body.GetILProcessor();
    Instruction origFirst = readModsDir.Body.Instructions[0];
    il.InsertBefore(origFirst, il.Create(OpCodes.Ldarg_0));
    il.InsertBefore(origFirst, il.Create(OpCodes.Call, GameFix("ModCompatibility", "ShouldSkipDirectory")));
    il.InsertBefore(origFirst, il.Create(OpCodes.Brfalse, origFirst));
    il.InsertBefore(origFirst, il.Create(OpCodes.Ret));
}
readModsDir.Body.OptimizeMacros();

// 3. ModManager.Initialize entry: sync Workshop symlinks + Crash Sentinel previous-crash check + user authorization
MethodDefinition modInit = mods.Methods.Single(m => m.Name == "Initialize" && m.Parameters.Count == 3);
Prepend(modInit, il => new[]
{
    il.Create(OpCodes.Ldarg_1), // ModSettings? settings
    il.Create(OpCodes.Ldarg_2), // SemanticVersion? gameVersion
    il.Create(OpCodes.Call, GameFix("ModCompatibility", "PrepareModSession")),
});

// 3b. ModManager.<Initialize>d__*.MoveNext: resolve local mods directory to Documents/mods on iOS
//     so standalone certificate signers (ESign / AltStore / SideStore / Sideloadly) with read-only .app bundles load mods.
TypeDefinition modInitStateMachine = mods.NestedTypes.Single(nt =>
    nt.Name.Contains("<Initialize>", StringComparison.Ordinal)
    && nt.Methods.Any(m => m.Name == "MoveNext" && m.HasBody));
MethodDefinition modInitMoveNext = modInitStateMachine.Methods.Single(m => m.Name == "MoveNext" && m.HasBody);
modInitMoveNext.Body.SimplifyMacros();
{
    ILProcessor smIl = modInitMoveNext.Body.GetILProcessor();
    Instruction combineMods = modInitMoveNext.Body.Instructions.Single(i =>
        i.OpCode == OpCodes.Ldstr && i.Operand is string s && s == "mods"
        && i.Next is { OpCode.Code: Code.Call, Operand: MethodReference { Name: "Combine" } mr }
        && mr.DeclaringType.FullName == "System.IO.Path")
        .Next!;
    smIl.InsertAfter(combineMods, smIl.Create(OpCodes.Call, GameFix("ModCompatibility", "ResolveModsDirectory")));
}
modInitMoveNext.Body.OptimizeMacros();
Console.WriteLine("  ModManager.Initialize: redirected iOS local mods path to Documents/mods (LiveContainer + ESign/standalone)");

// 4. ModManager.RemoveDisabledMods entry: enforce user toggles + Crash Sentinel quarantine + populate report
FieldDefinition modsListField = mods.Fields.Single(f => f.Name == "_mods");
FieldDefinition modSettingsField = mods.Fields.Single(f => f.Name == "_settings");
MethodDefinition removeDisabled = mods.Methods.Single(m => m.Name == "RemoveDisabledMods" && m.Parameters.Count == 0);
Prepend(removeDisabled, il => new[]
{
    il.Create(OpCodes.Ldsfld, modsListField),
    il.Create(OpCodes.Ldsfld, modSettingsField),
    il.Create(OpCodes.Call, GameFix("ModCompatibility", "BeforeFilterMods")),
});

// 5. ModManager.TryLoadMod: lifecycle sentinel + Auto-Compat DLL loader + PCK sanitizer + resilient GetTypes
MethodDefinition loadMod = mods.Methods.Single(m => m.Name == "TryLoadMod" && m.Parameters.Count == 1);
loadMod.Body.SimplifyMacros();
{
    Instruction loadAsm = loadMod.Body.Instructions.Single(i =>
        i.Operand is MethodReference { Name: "LoadFromAssemblyPath" } m
        && m.DeclaringType.FullName == "System.Runtime.Loader.AssemblyLoadContext");
    loadAsm.OpCode = OpCodes.Call;
    loadAsm.Operand = GameFix("ModCompatibility", "LoadModAssembly");

    Instruction loadPck = loadMod.Body.Instructions.Single(i =>
        i.Operand is MethodReference { Name: "LoadResourcePack" } m
        && m.DeclaringType.FullName == "Godot.ProjectSettings");
    loadPck.OpCode = OpCodes.Call;
    loadPck.Operand = GameFix("ModCompatibility", "LoadModPck");

    Instruction getTypes = loadMod.Body.Instructions.Single(i =>
        i.Operand is MethodReference { Name: "GetTypes" } m
        && m.DeclaringType.FullName == "System.Reflection.Assembly");
    getTypes.OpCode = OpCodes.Call;
    getTypes.Operand = GameFix("ModCompatibility", "GetInitializerTypes");

    ILProcessor loadIl = loadMod.Body.GetILProcessor();
    Instruction first = loadMod.Body.Instructions[0];
    loadIl.InsertBefore(first, loadIl.Create(OpCodes.Ldarg_0));
    loadIl.InsertBefore(first, loadIl.Create(OpCodes.Call, GameFix("ModCompatibility", "BeginModLifecycle")));

    MethodReference endLifecycle = GameFix("ModCompatibility", "EndModLifecycle");
    foreach (Instruction exit in loadMod.Body.Instructions.Where(i => i.OpCode == OpCodes.Ret).ToArray())
    {
        exit.OpCode = OpCodes.Ldarg_0;
        Instruction callEnd = loadIl.Create(OpCodes.Call, endLifecycle);
        Instruction newRet = loadIl.Create(OpCodes.Ret);
        loadIl.InsertAfter(exit, callEnd);
        loadIl.InsertAfter(callEnd, newRet);
    }
}
loadMod.Body.OptimizeMacros();
Console.WriteLine("  ModManager: Auto-Compat DLL/PCK pipeline, Crash Sentinel, Workshop sync & toggle hooks");

// 6. NModdingScreen.OnGetModsPressed -> open native iOS SwiftUI Steam Workshop & Mod Manager
TypeDefinition? moddingScreen = module.GetType("MegaCrit.Sts2.Core.Nodes.Screens.ModdingScreen.NModdingScreen");
MethodDefinition? onGetMods = moddingScreen?.Methods.SingleOrDefault(m => m.Name == "OnGetModsPressed" && m.Parameters.Count == 1);
if (onGetMods != null)
{
    Replace(onGetMods, il =>
    {
        il.Emit(OpCodes.Call, GameFix("WorkshopBridge", "HandleGetModsPressed"));
        il.Emit(OpCodes.Ret);
    });
}

// ---- Backward-compat forwarding overloads for old-version mods on v0.114.0 ----
LegacyCompatShims.Inject(module, fixes);

// ---- Safe iOS & skin-mod runtime fallbacks ----
// 1. NSpineAutoPlayer: allow skin mods with 2+ Spine animations (e.g. ClaudeFool, KaguyaSilentRavenSkin)
//    to loop their idle/first animation instead of throwing InvalidOperationException.
TypeDefinition? spineAutoPlayer = module.GetType("MegaCrit.Sts2.Core.Nodes.Animation.NSpineAutoPlayer");
TypeDefinition? spineClosure = spineAutoPlayer?.NestedTypes.SingleOrDefault(nt =>
    nt.Fields.Any(f => f.FieldType.FullName == "MegaCrit.Sts2.Core.Bindings.MegaSpine.MegaSprite")
    && nt.Methods.Any(m => m.Parameters.Count == 1
        && m.Parameters[0].ParameterType.FullName == "MegaCrit.Sts2.Core.Bindings.MegaSpine.MegaAnimationState"));
if (spineClosure != null)
{
    FieldDefinition spriteField = spineClosure.Fields.Single(f => f.FieldType.FullName == "MegaCrit.Sts2.Core.Bindings.MegaSpine.MegaSprite");
    MethodDefinition spineCb = spineClosure.Methods.Single(m => m.Parameters.Count == 1
        && m.Parameters[0].ParameterType.FullName == "MegaCrit.Sts2.Core.Bindings.MegaSpine.MegaAnimationState");
    MethodReference playAutoSpine = GameFix("CompatGameShims", "PlayAutoSpineAnimation");
    Replace(spineCb, il =>
    {
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, spriteField);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Call, playAutoSpine);
        il.Emit(OpCodes.Ret);
    });
}

// 2. Guard unsupported desktop mouse cursor / mouse mode / warp calls on iOS across sts2.dll
//    (eliminates thousands of "Custom cursor shape" & "Mouse is not supported" log warnings during combat).
{
    MethodReference safeSetCursor = GameFix("CompatGameShims", "SetCustomMouseCursorSafe");
    MethodReference safeSetMouseMode = GameFix("CompatGameShims", "SetMouseModeSafe");
    MethodReference safeWarpMouse = GameFix("CompatGameShims", "WarpMouseSafe");
    int replacedMouseCalls = 0;
    foreach (TypeDefinition t in module.GetTypes())
    {
        foreach (MethodDefinition m in t.Methods)
        {
            if (!m.HasBody)
                continue;
            foreach (Instruction ins in m.Body.Instructions)
            {
                if (ins.Operand is not MethodReference mr || mr.DeclaringType.FullName != "Godot.Input")
                    continue;
                MethodReference? replacement = mr.Name switch
                {
                    "SetCustomMouseCursor" => safeSetCursor,
                    "set_MouseMode" => safeSetMouseMode,
                    "WarpMouse" => safeWarpMouse,
                    _ => null,
                };
                if (replacement != null)
                {
                    ins.OpCode = OpCodes.Call;
                    ins.Operand = replacement;
                    replacedMouseCalls++;
                }
            }
        }
    }
    Console.WriteLine($"  iOS Mouse/Cursor guard: replaced {replacedMouseCalls} Godot.Input mouse/cursor call(s) in sts2.dll");
}

// 3. OsDebugInfo.FormatBytes: avoid IndexOutOfRangeException when iOS denies vm.pagesize/swapusage (-1 -> ulong.MaxValue).
TypeDefinition? osDebugInfo = module.GetType("MegaCrit.Sts2.Core.Debug.OsDebugInfo");
MethodDefinition? formatBytes = osDebugInfo?.Methods.SingleOrDefault(m => m.Name == "FormatBytes" && m.Parameters.Count == 1);
if (formatBytes != null)
{
    MethodReference safeFormatBytes = GameFix("CompatGameShims", "FormatBytesSafe");
    Replace(formatBytes, il =>
    {
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Call, safeFormatBytes);
        il.Emit(OpCodes.Ret);
    });
}

// ---- Existing iOS font, warmup, and touch hooks ----
TypeDefinition game = module.GetType("MegaCrit.Sts2.Core.Nodes.NGame")!;
MethodDefinition ready = game.Methods.Single(m => m.Name == "_Ready" && m.Parameters.Count == 0);
MethodDefinition enterTree = Find(game.FullName, "_EnterTree");
MethodDefinition inputEvent = game.Methods.Single(m => m.Name == "_Input" && m.Parameters.Count == 1
    && m.Parameters[0].ParameterType.FullName == "Godot.InputEvent");
Prepend(enterTree, il => new[]
{
    il.Create(OpCodes.Ldarg_0),
    il.Create(OpCodes.Call, GameFix("FontFallbackFixes", "Initialize")),
});

TypeDefinition fontControls = module.GetType("MegaCrit.Sts2.Core.Localization.Fonts.FontControlUtils")!;
MethodDefinition substituteFont = fontControls.Methods.Single(m => m.Name == "ApplyLocaleFontSubstitution"
    && m.IsStatic && m.Parameters.Count == 3 && m.Parameters[0].ParameterType.FullName == "Godot.Control"
    && m.Parameters[2].ParameterType.FullName == "Godot.StringName");
ILProcessor fontIl = substituteFont.Body.GetILProcessor();
MethodReference applyFont = GameFix("FontFallbackFixes", "ApplyToThemeFont");
foreach (Instruction exit in substituteFont.Body.Instructions.Where(i => i.OpCode == OpCodes.Ret).ToArray())
{
    // Keep existing branch targets so early returns get the fallback too.
    exit.OpCode = OpCodes.Ldarg_0;
    Instruction fontName = fontIl.Create(OpCodes.Ldarg_2);
    Instruction apply = fontIl.Create(OpCodes.Call, applyFont);
    fontIl.InsertAfter(exit, fontName);
    fontIl.InsertAfter(fontName, apply);
    fontIl.InsertAfter(apply, fontIl.Create(OpCodes.Ret));
}
Console.WriteLine("  FontControlUtils: iOS fallback after locale font substitution");

TypeDefinition preload = module.GetType("MegaCrit.Sts2.Core.Assets.PreloadManager")!;
MethodDefinition loadRunAssets = preload.Methods.Single(m => m.Name == "LoadRunAssets" && m.Parameters.Count == 1);
Prepend(loadRunAssets, il => new[] { il.Create(OpCodes.Call, GameFix("CombatAssetWarmup", "Reset")) });
MethodDefinition combatPaths = preload.Methods.Single(m => m.Name == "GetCombatAssetPaths" && m.Parameters.Count == 2);
ILProcessor pathsIl = combatPaths.Body.GetILProcessor();
foreach (Instruction exit in combatPaths.Body.Instructions.Where(i => i.OpCode == OpCodes.Ret).ToArray())
{
    exit.OpCode = OpCodes.Call;
    exit.Operand = GameFix("CombatAssetWarmup", "ExtendCombatPaths");
    pathsIl.InsertAfter(exit, pathsIl.Create(OpCodes.Ret));
}
TypeDefinition assetCache = module.GetType("MegaCrit.Sts2.Core.Assets.AssetCache")!;
MethodDefinition loadAsset = assetCache.Methods.Single(m => m.Name == "LoadAsset" && m.Parameters.Count == 1);
ILProcessor assetIl = loadAsset.Body.GetILProcessor();
var observedAsset = new VariableDefinition(loadAsset.ReturnType);
loadAsset.Body.Variables.Add(observedAsset);
foreach (Instruction exit in loadAsset.Body.Instructions.Where(i => i.OpCode == OpCodes.Ret).ToArray())
{
    exit.OpCode = OpCodes.Stloc;
    exit.Operand = observedAsset;
    Instruction path = assetIl.Create(OpCodes.Ldarg_1);
    Instruction resource = assetIl.Create(OpCodes.Ldloc, observedAsset);
    Instruction observe = assetIl.Create(OpCodes.Call, GameFix("CombatAssetWarmup", "RememberMiss"));
    Instruction result = assetIl.Create(OpCodes.Ldloc, observedAsset);
    assetIl.InsertAfter(exit, path);
    assetIl.InsertAfter(path, resource);
    assetIl.InsertAfter(resource, observe);
    assetIl.InsertAfter(observe, result);
    assetIl.InsertAfter(result, assetIl.Create(OpCodes.Ret));
}
Console.WriteLine("  AssetCache: record bounded combat texture misses for the next room's native preload");

Prepend(ready, il => new[]
{
    il.Create(OpCodes.Ldarg_0),
    il.Create(OpCodes.Call, GameFix("TouchInputFixes", "Initialize")),
});
MethodDefinition initGfx = game.Methods.Single(m => m.Name == "InitializeGraphicsPreferences" && m.Parameters.Count == 0);
ILProcessor gfxIl = initGfx.Body.GetILProcessor();
MethodReference applyGfx = GameFix("TouchInputFixes", "ApplyGraphicsPreferences");
foreach (Instruction exit in initGfx.Body.Instructions.Where(i => i.OpCode == OpCodes.Ret).ToArray())
{
    exit.OpCode = OpCodes.Ldarg_0;
    Instruction callApply = gfxIl.Create(OpCodes.Call, applyGfx);
    gfxIl.InsertAfter(exit, callApply);
    gfxIl.InsertAfter(callApply, gfxIl.Create(OpCodes.Ret));
}
Console.WriteLine("  NGame.InitializeGraphicsPreferences: apply iOS MSAA/render-scale/ProMotion FPS preferences");
Prepend(inputEvent, il => new[]
{
    il.Create(OpCodes.Ldarg_0),
    il.Create(OpCodes.Ldarg_1),
    il.Create(OpCodes.Call, GameFix("TouchInputFixes", "ObserveTouch")),
});

void Prepend(MethodDefinition method, Func<ILProcessor, Instruction[]> build)
{
    ILProcessor il = method.Body.GetILProcessor();
    Instruction first = method.Body.Instructions[0];
    foreach (Instruction instruction in build(il))
        il.InsertBefore(first, instruction);
    Console.WriteLine($"  {method.FullName}: added entry hook");
}

WriteResult();
return 0;

void WriteResult()
{
    module.Write(output, new WriterParameters { WriteSymbols = hasPdb });
    Console.WriteLine($"written to {output}");
}

// Task.FromResult<bool>, reusing the game's own reference to it when it has one.
static MethodReference FromResultOfBool(ModuleDefinition module)
{
    foreach (TypeDefinition type in module.GetTypes())
        foreach (MethodDefinition method in type.Methods.Where(m => m.HasBody))
            foreach (Instruction instruction in method.Body.Instructions)
                if (instruction.Operand is GenericInstanceMethod { Name: "FromResult" } generic
                    && generic.DeclaringType.FullName == "System.Threading.Tasks.Task"
                    && generic.GenericArguments.Count == 1
                    && generic.GenericArguments[0].MetadataType == MetadataType.Boolean)
                    return generic;

    TypeReference task = new TypeReference("System.Threading.Tasks", "Task", module, module.TypeSystem.CoreLibrary);
    TypeReference taskOfT = new TypeReference("System.Threading.Tasks", "Task`1", module, module.TypeSystem.CoreLibrary);
    taskOfT.GenericParameters.Add(new GenericParameter("TResult", taskOfT));
    var open = new MethodReference("FromResult", module.TypeSystem.Void, task);
    var result = new GenericParameter("TResult", open);
    open.GenericParameters.Add(result);
    var returns = new GenericInstanceType(taskOfT);
    returns.GenericArguments.Add(result);
    open.ReturnType = returns;
    open.Parameters.Add(new ParameterDefinition(result));
    var closed = new GenericInstanceMethod(open);
    closed.GenericArguments.Add(module.TypeSystem.Boolean);
    return closed;
}
