# StS2Mono

让杀戮尖塔2 iOS 移植版改用 Mono 解释器运行游戏的 C# 代码，而不是打包时的 NativeAOT 版本，这样游戏自带的 mod 加载器就能加载 dll 模组，包括用 Harmony 打补丁的模组。

## 原理

移植版用的是官方 Godot 4.5.1 模板。它启动 .NET 时会先在 `Library/Caches/data_sts2_ios_arm64/` 里依次找 `libhostfxr.so`、`libcoreclr.so`、`libmonosgen-2.0.so`，都找不到才用 NativeAOT。`StS2Mono.dylib` 作为 LiveContainer 模块加载时，会把 `libmonosgen-2.0.so` 链接到自己，Godot 就会调用它导出的 `coreclr_initialize` / `coreclr_create_delegate`，由 Mono 解释执行 `Documents/dotnet/` 里的 IL 程序集。

### Harmony

Harmony 平时靠改写方法的机器码来打补丁（MonoMod.Core），iOS 上的解释器没有可改写的机器码。所以：

- `mono/patch-mono.ps1` 给 Mono 加了 `mono_interp_redirect_method`：让对一个解释执行的方法的调用改去执行另一个方法（Harmony 生成的替换方法）。同一个补丁还修了 arm64 上解释器把 bool 等窄整数返回给原生代码时没有扩展到 32 位的问题。
- `harmony/StS2Mono.Harmony` 是适配层；`harmony/harmonypatch` 用 Cecil 改写 Lib.Harmony 2.4.2 的 `0Harmony.dll`（游戏自带的就是这个版本），让 `PatchTools.DetourMethod` 和 `AccessTools.Identifiable` 改走适配层。
- 同一个补丁还关掉了解释器的成员访问检查。很多模组是对公开化（publicizer）过的游戏程序集编译的，靠 `[IgnoresAccessChecksTo]` 访问私有成员，CoreCLR 认这个，Mono 不认；Harmony 生成的替换方法也会调用 protected 的基类构造函数。
- 给新版游戏做的模组会调用在新版里变成 `init` 的属性 setter，签名只比这个版本的普通 setter 多一个 `modreq(IsExternalInit)`，Mono 因此找不到方法。现在完全匹配找不到时，忽略这类修饰符再匹配一次。
- 它还修了 Mono 读取参数信息时的一个中止：Harmony 的替换方法复制了“参数有默认值”的标记，却没有复制默认值本身，Mono 读不到值就直接中止进程。调用栈要读每一帧的参数，所以这种替换方法在栈上时，游戏只要打印错误或异常就会闪退。现在没有值的当作没有默认值。
- 为了兼容给新版游戏做的模组，改写后的 Harmony 遇到失败不会中断：
  - `Harmony.PatchAll` 跳过失败的补丁类，继续打其它的（`console.log` 里记 `[StS2Mono] skipped patch class ...`）；
  - `Harmony.Patch` / `PatchProcessor.Patch` 失败时返回 null，比如转译器在这个版本里找不到要改的代码（记 `[StS2Mono] skipped a patch of ...`）；
  - `AccessTools.GetTypesFromAssembly` 在 Mono 抛普通 `TypeLoadException` 时逐个读取类型，跳过加载不了的。
  原版 Harmony 在这些地方会抛异常，模组剩下的补丁和初始化就都没了。
- 很多模组一看到 iOS（或者 `RuntimeFeature.IsDynamicCodeCompiled` 为 false，解释器里就是这样）就认定不能打补丁，关掉自己的 Harmony 补丁。所以从 mods 文件夹加载的代码会被告知运行在安卓上：解释器编译这些代码时，把对 `Godot.OS.GetName` / `HasFeature`、`OperatingSystem.IsIOS` / `IsAndroid` 的调用换成 GodotSharp 里 `Godot.OS.StS2Mono_*` 的同名方法（需要往 GodotSharp.dll 里加上这几个方法，没有就不替换），`IsDynamicCodeCompiled` 对它们为 true。游戏本体看到的仍然是 iOS。
- 模组是按作者手上的游戏版本编的，而游戏在版本之间会改方法签名：返回值去掉了（`MegaAnimationState.AddEmptyAnimation` 以前返回 `MegaTrackEntry`，现在不返回）、加了带默认值的参数、参数或返回类型换成了同一继承链上的类或接口、int 参数改成了枚举。以前这样的调用会抛 MissingMethodException，调用它的整个方法都跑不了。现在 mods 文件夹里的代码调用（call、callvirt、newobj）找不到的方法时，解释器会在目标类和它的基类里找一个同名、能顶替的方法，补上默认参数，丢掉多出来的返回值，或者把缺的返回值给成 null 或 0。适配在编译这段代码时完成，运行时没有额外开销；每个被适配的调用点会在日志里记一行（`StS2Mono: ... bound to ...`）。整个类型都不存在的情况补不了。
- 解释器的内联必须关掉（桥接代码设置了 `MONO_INTERPRETER_OPTIONS=-inline`），否则被内联的方法不会经过重定向。
- 预编译（AOT）的 System.Private.CoreLib 里的方法不能打补丁，其它程序集（游戏、GodotSharp、其它基础类库）都可以。

## 编译

推送到 `main` 或手动运行 Actions 里的 “Build StS2Mono”：

1. `mono/build-mono.sh` 从 dotnet/runtime v9.0.22 源码编译打过补丁的 Mono（iOS 版和用于测试的 macOS 版），结果会缓存。
2. `harmony/build.sh` 生成 `StS2Mono.Harmony.dll` 和改写后的 `0Harmony.dll`。
3. `harmony/test-desktop.sh` 在 macOS 上用全解释模式的 Mono 跑 `harmony/HarmonyTest`，检查各种补丁（前缀、后缀、转译器、构造函数、虚方法、结构体、委托、泛型、反向补丁、取消补丁等），以及从 mods 文件夹加载的旧版模组（`harmony/HarmonyTest.DriftMod`）调用改了签名的方法时的适配。
4. `build.sh` 编译桥接代码。产物 `StS2Mono` 里有：
   - `StS2Mono.dylib`：Mono 运行时 + 预编译的 System.Private.CoreLib + 桥接代码
   - `dotnet/`：配套的 .NET 基础类库，以及 `0Harmony.dll`（改写版）和 `StS2Mono.Harmony.dll`

本仓库不包含任何游戏文件，编译只用到微软的源码和公开的 NuGet 包（Lib.Harmony 以 MIT 许可证发布）。

## 使用

1. 在 LiveContainer 的模块里导入 `StS2Mono.dylib`，替换原来的 `StS2Mod.dylib`（它的 mods 软链接功能已经包含在内）。
2. 把 `dotnet/` 里的文件，连同游戏的 IL 版程序集（`sts2.dll`、`GodotSharp.dll` 等），一起放进游戏数据目录的 `Documents/dotnet/`。`0Harmony.dll` 要用这里的改写版。
3. 启动游戏。日志在 `Documents/dotnet/bridge.log` 和 `Documents/dotnet/console.log`（每个 Harmony 补丁会记一行 `[StS2Mono] patched ...`）。
4. 在 `Documents/dotnet/` 里放一个名为 `verbose` 的空文件，可以输出更详细的 Mono 日志。
5. 想退回原来的 NativeAOT：在 `Documents/dotnet/` 里放一个名为 `DISABLE` 的空文件。

## 0.113.1 iOS 测试包

沿用 0.111.0 的 Godot 4.5.1 宿主、StS2Mono 和 Harmony。新包使用 `cv.o.sts2.v0113`，可与 0.111.0 并存。游戏文件由本地构建提供，GitHub Actions 仍只构建桥接模块。

- `tools/pcport/Program.cs` 将旧版兼容补丁应用到新版程序集，并接入依赖诊断和触控处理。
- `tools/pcport-fixes/ModCompatibility.cs` 在游戏原有解析逻辑之后查找请求方同目录的托管依赖。它核对程序集身份，并将类型加载失败的内部异常写入日志。模组仍按游戏清单里的依赖版本和用户授权加载。
- `tools/pcport-fixes/TouchInputFixes.cs` 使用 Godot 的触点坐标处理点按和拖动，让触控事件即时分发。出牌过程中双指触屏可取消当前出牌。物理鼠标和手柄仍走游戏原有处理。
- `tools/pcport-fixes/TouchShortcuts.cs` 增加「确认」「取消」触控快捷键。齿轮提供拖动摆位、大小、透明度和恢复默认，设置会写入存档目录。手柄操作会收起快捷键，触屏会恢复。
- `tools/pcport-fixes/CombatAssetWarmup.cs` 将战斗中漏缓存的小纹理交给下一房间的原版预载队列。限当前一局，最多 12 张、合计约 16 MiB 的 RGBA 像素估算。齿轮内可关闭「战斗预载」。
- `tools/pcport-fixes/FontFallbackFixes.cs` 在 iOS 上给游戏本地化控件和模组的普通标签、富文本及按钮补上缺字回退。现有字体和回退优先，随后使用游戏自带的简中字体及可用的 iOS 字体。
- `tools/pcport/package_ios.py` 沿用旧 IPA 的框架和图标，将新版资源、版本信息和空的 iOS .NET 发布清单装入测试 IPA。清单须与桥接模块建立的缓存清单一致，Godot 才会检查外部 Mono。配套的 .NET 压缩包保留经过适配的 GodotSharp 和 Mono 类库。

用 .NET 9 编译 `tools/pcport-fixes/StS2Mono.GameFixes.csproj`，传入 `-p:GameDir=<含新版 sts2.dll 和 GodotSharp.dll 的目录>`。编译 `tools/pcport/pcport.csproj` 后，以原版 `sts2.dll`、输出路径和编译产出的 `StS2Mono.GameFixes.dll` 为参数运行。用 `python tools/pcport/package_ios.py --help` 查看打包输入。

真机测试依次验证无模组启动和战斗、点牌与点目标、拖牌与双指取消、手柄切换，再加入已知成功的模组和一个失败样本。出现错误时对照 `Documents/logs/` 的 Godot 日志和 `Documents/dotnet/` 的 `bridge.log`、`console.log`。依赖缺失、Windows 原生 DLL 和游戏 API 变更会在不同阶段出现，修复需要与具体异常对应。

## 0.114.0 iOS 工坊与自动兼容版

升级游戏本体至 `v0.114.0`（Bundle ID `cv.o.sts2.v0114`，保留全部 iPhone/iPad 多设备适配、触控与战斗预载、字体回退），新增三大能力：

- **内置模组自动兼容与旧版模组适配引擎**：
  - `tools/pcport/LegacyCompatShims.cs` 在打包阶段直接向 `v0.114.0` `sts2.dll` 注入 14 个面向旧版模组（`v0.103`/`v0.111`/`v0.113`）的向后兼容重载（覆盖 `CardModel.UpgradeInternal`/`DowngradeInternal`、`Creature.DamageBlockInternal`、`CreatureCmd.LoseMaxHp`、`VfxCmd.PlayOnCreature*`、`CardSelectCmd.FromChooseABundleScreen`、`CharacterModel.AddDetailsTo` 与旧人称属性、`Player.PopulateCombatState` 等）。
  - `tools/pcport-fixes/ModCompatRewriter.cs` 在设备上加载模组 DLL 之前使用 `Mono.Cecil` 执行 6 阶段 IL 兼容改写，结果按 SHA-256 缓存至 `Documents/mods/.sts2compat_cache/`（仍位于 `Documents/mods/` 内，完整保留 StS2Mono 解释器的 Android 伪装与 C 层签名漂移适配）：
    1. P/Invoke 审计与安全垫片（自动将 `user32`/`winmm`/`shell32`/`dwmapi`/`steam_api*` 及无害 `kernel32` 控制台调用替换为安全空实现）；
    2. 旧版虚方法重写与新增抽象成员适配（自动桥接 `AbstractModel.AfterDeath` 4参→5参等虚方法漂移、自动补全 `NFtue.SeenOnShowId` 等 `v0.114.0` 新增抽象成员、自动将基类已移除或降级为非虚的重写转为 `NewSlot`）；
    3. 通用签名漂移改写（支持末尾/中间插入默认参数、裁剪多余参数、返回值调整及 `Creature.LoseHpInternal` → `HpLossResult` 垫片）；
    4. 框架自动修复（统一 `0Harmony` 版本、自动为任意版本 `RitsuLib` 注入 `PatchInliningGuard` 解释器适配）；
    5. 跨平台 IO 与桌面 API 重写（反斜杠路径归一、iOS 大小写不敏感路径回退、`Process.Start` 拦截）；
    6. 已移除游戏类型诊断。
  - `tools/pcport-fixes/PckCompatSanitizer.cs` 在加载模组 `.pck` 前检测 `GST2` `.ctex` 中的桌面 BC1–BC5 / S3TC 压缩纹理并自动在设备端软件转码为 iOS Metal 兼容的 `FORMAT_RGBA8`，同时审计 `.gdshader`。
  - `tools/pcport-fixes/ModCrashSentinel.cs` 提供写入即刷盘的崩溃哨兵：若某模组在加载或初始化期间导致闪退，下次启动自动隔离并记录原因，保证游戏不陷入闪退循环。
- **内置原生 SwiftUI Steam 创意工坊与模组开关管理器**（`src/workshop/`，集成于 `StS2Mono.dylib`，最低 iOS 16.0）：
  - 基于 SwiftSteam 协议栈与 Steam 许可验证（`awaitPersonalLicenseList` + `includesApp(2868840)`），严格限定仅拥有《杀戮尖塔 2》（AppID `2868840`）正版许可的 Steam 账号可浏览、搜索、订阅、下载并更新创意工坊模组；
  - 统管所有来源模组（Steam 创意工坊 + 手动导入 `Documents/mods/`），支持单个模组一键开关、隔离恢复、一键查看自动兼容改写明细及关闭自动兼容开关；状态通过 `Documents/mods_control.json` 与 `Documents/mods_compat_report.json` 与游戏端 `ModManager` 双向同步；
  - 可通过悬浮齿轮菜单「工坊与模组」或游戏内模组界面「获取模组」按钮直接唤起。
- **可选 PC 模组虚拟快捷键栏**（`TouchShortcuts.cs`）：齿轮菜单中可按需开启底部 `F1` / `Tab` / `Esc` / `右键` 悬浮条，方便唤起桌面模组的配置菜单，并与手柄自动隐藏逻辑联动。
