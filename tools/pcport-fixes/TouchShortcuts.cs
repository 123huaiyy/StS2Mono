using System.Runtime.InteropServices;
using Godot;

namespace StS2Mono.GameFixes;

public partial class TouchShortcuts : CanvasLayer
{
    [DllImport("libcoreclr", EntryPoint = "sts2mono_set_preferred_fps")]
    private static extern int NativeSetPreferredFps(int fps);

    private const string SettingsPath = "user://mobile_touch.cfg";
    private const int EmulatedMouse = -1;
    private static readonly StringName Confirm = "ui_confirm";
    private static readonly StringName Cancel = "ui_cancel";
    private static readonly string[] KeyIds = ["confirm", "cancel"];
    private static readonly (string Id, string Label, Key KeyCode)[] ModHotkeys =
    [
        ("hk_f1", "F1", Key.F1),
        ("hk_tab", "Tab", Key.Tab),
        ("hk_esc", "Esc", Key.Escape),
        ("hk_rmb", "右键", Key.None),
    ];
    private static readonly string[] SilentAvatarPaths =
    [
        "res://images/ui/top_panel/character_icon_silent.png",
        "res://images/packed/character_select/char_select_silent.png",
        "res://images/atlases/ui_atlas.sprites/map/icons/map_marker_silent.tres",
    ];
    private const string SilentEnergyIconPath = "res://images/packed/sprite_fonts/silent_energy_icon.png";
    private static readonly (string Id, string Text)[] MenuItems =
    [
        ("select", "切换按键"), ("default", "恢复默认"),
        ("sizeDown", "缩小"), ("sizeUp", "放大"),
        ("alphaDown", "提高透明度"), ("alphaUp", "降低透明度"),
        ("hideKeys", ""), ("auto", ""),
        ("warm", ""), ("hotkeys", ""),
        ("lowRes", ""), ("fpsMode", ""),
        ("workshop", "模组与云存档"), ("close", "完成"),
    ];

    private sealed class Layout(Vector2 position)
    {
        public Vector2 Position = position;
        public float Size = 1f;
        public float Alpha = 0.8f;
    }

    private static bool activeLowResViewport;
    private static bool activeHighRefresh;
    private static bool graphicsOptionsLoaded;
    private static int lastAppliedNativeFps = -1;

    private readonly Dictionary<string, Layout> keys = new();
    private readonly Dictionary<string, Button> buttons = new();
    private readonly HashSet<int> captured = new();
    private Button? gearButton;
    private bool lastGearVisible = true;
    private Panel panel = null!;
    private Label title = null!;
    private TextureRect? gearAvatar;
    private TextureRect? panelAvatar;
    private Texture2D? silentAvatarTexture;
    private Texture2D? silentEnergyTexture;
    private Rect2 area;
    private Vector2 lastViewportSize;
    private Vector2 dragOffset;
    private bool editing;
    private bool autoHide = true;
    private bool shortcutsHidden;
    private bool showModHotkeys;
    private bool lowResViewport;
    private bool highRefresh;
    private bool usingController;
    private bool suppressMouse;
    private ulong gearDeadline;
    private string selected = "confirm";
    private int activeFinger = -1;
    private string? pressed;

    public override void _Ready()
    {
        Layer = 100;
        Defaults();
        LoadSettings();
        SyncActiveGraphicsOptions();
        LoadThemeTextures();

        AddStyledButton("confirm", "✓ 确认", bg: "123225f0", border: "56d38acc", fontColor: "e9fff2", radius: 16, shadow: 6, icon: silentEnergyTexture);
        AddStyledButton("cancel", "✕ 取消", bg: "33161cf0", border: "d86c74cc", fontColor: "ffecee", radius: 16, shadow: 6);
        AddStyledButton("gear", silentAvatarTexture == null ? "⚙" : "", bg: "10211cf2", border: "c8a964e0", fontColor: "f3e5c0", radius: 999, shadow: 8);
        gearButton = buttons["gear"];
        lastGearVisible = gearButton.Visible;
        if (silentAvatarTexture != null)
        {
            gearAvatar = new TextureRect
            {
                Texture = silentAvatarTexture,
                ExpandMode = TextureRect.ExpandModeEnum.IgnoreSize,
                StretchMode = TextureRect.StretchModeEnum.KeepAspectCentered,
                MouseFilter = Control.MouseFilterEnum.Ignore,
            };
            gearButton.AddChild(gearAvatar);
        }
        AddStyledButton("toggleHide", "隐藏", bg: "14201de6", border: "7aa88fcc", fontColor: "d8efe2", radius: 14, shadow: 4);

        foreach ((string id, string label, _) in ModHotkeys)
            AddStyledButton(id, label, bg: "152320e6", border: "65917ccc", fontColor: "def5e8", radius: 12, shadow: 4);

        panel = new Panel { MouseFilter = Control.MouseFilterEnum.Ignore };
        panel.AddThemeStyleboxOverride("panel", StyledBox("0d1815f5", "c8a964cc", radius: 18, borderWidth: 2, shadow: 12));
        AddChild(panel);
        if (silentAvatarTexture != null)
        {
            panelAvatar = new TextureRect
            {
                Texture = silentAvatarTexture,
                ExpandMode = TextureRect.ExpandModeEnum.IgnoreSize,
                StretchMode = TextureRect.StretchModeEnum.KeepAspectCentered,
                MouseFilter = Control.MouseFilterEnum.Ignore,
            };
            AddChild(panelAvatar);
        }
        title = new Label { MouseFilter = Control.MouseFilterEnum.Ignore, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
        title.AddThemeColorOverride("font_color", new Color("f3e5c0"));
        AddChild(title);
        foreach ((string id, string text) in MenuItems)
        {
            bool isWorkshop = id == "workshop";
            bool isClose = id == "close";
            AddStyledButton(
                id,
                text,
                bg: isWorkshop ? "1e4a36f2" : (isClose ? "2c3b34f0" : "182a24ed"),
                border: isWorkshop ? "6de0a3dd" : (isClose ? "c8a964cc" : "5a8872bb"),
                fontColor: isWorkshop ? "e9fff2" : "e5f2ea",
                radius: 12,
                shadow: 3);
        }
        Viewport viewport = GetViewport();
        ApplyGraphicsPreferences(viewport as Window, lowResViewport, highRefresh);
        Reveal();
        Relayout();
        viewport.SizeChanged += OnViewportSizeChanged;
        if (viewport is Window window)
            window.FocusExited += ResetPointers;
    }

    public override void _ExitTree()
    {
        Viewport? viewport = GetViewport();
        if (viewport != null)
        {
            viewport.SizeChanged -= OnViewportSizeChanged;
            if (viewport is Window window)
                window.FocusExited -= ResetPointers;
        }
    }

    private void OnViewportSizeChanged()
    {
        if (lastViewportSize != GetViewport().GetVisibleRect().Size)
            Relayout();
    }

    private void LoadThemeTextures()
    {
        foreach (string path in SilentAvatarPaths)
        {
            try
            {
                if (ResourceLoader.Exists(path) && ResourceLoader.Load<Texture2D>(path) is { } tex)
                {
                    silentAvatarTexture = tex;
                    break;
                }
            }
            catch
            {
                // Ignore missing texture in standalone headless tests.
            }
        }
        try
        {
            if (ResourceLoader.Exists(SilentEnergyIconPath))
                silentEnergyTexture = ResourceLoader.Load<Texture2D>(SilentEnergyIconPath);
        }
        catch
        {
            // Optional accent icon.
        }
    }

    private static StyleBoxFlat StyledBox(string bgColor, string borderColor, int radius = 12, int borderWidth = 2, int shadow = 4)
    {
        var box = new StyleBoxFlat
        {
            BgColor = new Color(bgColor),
            BorderColor = new Color(borderColor),
            ShadowColor = new Color("00000088"),
            ShadowSize = shadow,
            ShadowOffset = new Vector2(0, 2),
        };
        box.SetCornerRadiusAll(radius);
        box.SetBorderWidthAll(borderWidth);
        return box;
    }

    private void AddStyledButton(
        string id,
        string text,
        string bg,
        string border,
        string fontColor,
        int radius = 12,
        int shadow = 4,
        Texture2D? icon = null)
    {
        var button = new Button
        {
            Text = text,
            MouseFilter = Control.MouseFilterEnum.Ignore,
            FocusMode = Control.FocusModeEnum.None,
            ClipText = false,
        };
        if (icon != null)
        {
            button.Icon = icon;
            button.ExpandIcon = true;
        }
        button.AddThemeStyleboxOverride("normal", StyledBox(bg, border, radius, 2, shadow));
        button.AddThemeColorOverride("font_color", new Color(fontColor));
        button.AddThemeColorOverride("font_outline_color", new Color("060d0acc"));
        button.AddThemeConstantOverride("outline_size", 2);
        buttons.Add(id, button);
        AddChild(button);
    }

    private void Defaults()
    {
        keys["confirm"] = new Layout(new Vector2(0.94f, 0.64f));
        keys["cancel"] = new Layout(new Vector2(0.94f, 0.49f));
        autoHide = true;
        shortcutsHidden = false;
        showModHotkeys = false;
        lowResViewport = false;
        highRefresh = false;
    }

    private void SyncActiveGraphicsOptions()
    {
        activeLowResViewport = lowResViewport;
        activeHighRefresh = highRefresh;
        graphicsOptionsLoaded = true;
    }

    internal static void ApplySavedGraphicsPreferences(Window? window)
    {
        if (!graphicsOptionsLoaded)
        {
            activeLowResViewport = false;
            activeHighRefresh = false;
            using var file = new ConfigFile();
            if (file.Load(SettingsPath) == Error.Ok)
            {
                activeLowResViewport = file.GetValue("options", "low_res_viewport", false).AsBool();
                activeHighRefresh = file.GetValue("options", "fps_mode", 60).AsInt32() >= 120;
            }
            graphicsOptionsLoaded = true;
        }
        ApplyGraphicsPreferences(window, activeLowResViewport, activeHighRefresh);
    }

    private static void ApplyGraphicsPreferences(Window? window, bool useLowResViewport, bool useHighRefresh)
    {
        if (window != null && GodotObject.IsInstanceValid(window))
        {
            // Default to native CanvasItems so Retina mod textures stay sharp and screen-space /
            // SubViewport / BackBufferCopy mod VFX never suffer coordinate or resolution mismatch.
            Window.ContentScaleModeEnum desiredMode = useLowResViewport
                ? Window.ContentScaleModeEnum.Viewport
                : Window.ContentScaleModeEnum.CanvasItems;
            if (window.ContentScaleMode != desiredMode)
                window.ContentScaleMode = desiredMode;
        }

        int targetFps = useHighRefresh ? 120 : 60;
        Engine.MaxFps = targetFps;
        if (OperatingSystem.IsIOS())
        {
            DisplayServer.WindowSetVsyncMode(DisplayServer.VSyncMode.Enabled);
            if (lastAppliedNativeFps != targetFps)
            {
                lastAppliedNativeFps = targetFps;
                TrySetNativePreferredFps(targetFps);
            }
        }
    }

    private static void TrySetNativePreferredFps(int fps)
    {
        try
        {
            NativeSetPreferredFps(fps);
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            // Older bridge dylib without dynamic CADisplayLink FPS sync.
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[StS2Mono] sts2mono_set_preferred_fps({fps}) failed: {ex.Message}");
        }
    }

    private void LoadSettings()
    {
        using var file = new ConfigFile();
        if (file.Load(SettingsPath) != Error.Ok)
            return;
        foreach ((string id, Layout key) in keys)
        {
            Vector2 point = file.GetValue(id, "position", key.Position).AsVector2();
            if (point.IsFinite())
                key.Position = point.Clamp(Vector2.Zero, Vector2.One);
            key.Size = ReadRange(file, id, "size", 1f, 0.75f, 1.5f);
            key.Alpha = ReadRange(file, id, "alpha", 0.8f, 0.3f, 1f);
        }
        autoHide = file.GetValue("options", "auto_hide", true).AsBool();
        shortcutsHidden = file.GetValue("options", "shortcuts_hidden", false).AsBool();
        showModHotkeys = file.GetValue("options", "mod_hotkeys", false).AsBool();
        CombatAssetWarmup.Enabled = file.GetValue("options", "combat_warmup", true).AsBool();
        // Intentionally ignore legacy "perf_render" so existing devices auto-migrate back to crisp CanvasItems.
        lowResViewport = file.GetValue("options", "low_res_viewport", false).AsBool();
        highRefresh = file.GetValue("options", "fps_mode", 60).AsInt32() >= 120;
    }

    private static float ReadRange(ConfigFile file, string id, string field, float fallback, float min, float max)
    {
        float value = (float)file.GetValue(id, field, fallback).AsDouble();
        return float.IsFinite(value) ? Mathf.Clamp(value, min, max) : fallback;
    }

    private void SaveSettings()
    {
        using var file = new ConfigFile();
        foreach ((string id, Layout key) in keys)
        {
            file.SetValue(id, "position", key.Position);
            file.SetValue(id, "size", key.Size);
            file.SetValue(id, "alpha", key.Alpha);
        }
        file.SetValue("options", "auto_hide", autoHide);
        file.SetValue("options", "shortcuts_hidden", shortcutsHidden);
        file.SetValue("options", "mod_hotkeys", showModHotkeys);
        file.SetValue("options", "combat_warmup", CombatAssetWarmup.Enabled);
        file.SetValue("options", "low_res_viewport", lowResViewport);
        file.SetValue("options", "fps_mode", highRefresh ? 120 : 60);
        if (file.Save(SettingsPath) != Error.Ok)
            GD.PushWarning("[StS2Mono] Touch settings could not be saved");
    }

    private void Reveal()
    {
        gearDeadline = Time.GetTicksMsec() + 3000;
        if (gearButton != null)
            UpdateGearVisibility();
    }

    private void ResetPointers()
    {
        captured.Clear();
        activeFinger = -1;
        pressed = null;
        suppressMouse = false;
        if (editing)
            SaveSettings();
    }

    public override void _Process(double delta)
    {
        UpdateGearVisibility();
    }

    private void UpdateGearVisibility()
    {
        bool gearShown = !usingController && !editing && (!autoHide || Time.GetTicksMsec() < gearDeadline);
        if (gearButton != null && lastGearVisible != gearShown)
        {
            lastGearVisible = gearShown;
            gearButton.Visible = gearShown;
        }
        // Only tick _Process while the auto-hide countdown is actively counting down.
        bool needCountdown = autoHide && !usingController && !editing && gearShown;
        if (IsProcessing() != needCountdown)
            SetProcess(needCountdown);
    }

    private void Relayout()
    {
        Viewport viewport = GetViewport();
        area = viewport.GetVisibleRect();
        lastViewportSize = area.Size;
        if (OperatingSystem.IsIOS())
        {
            Rect2 display = DisplayServer.GetDisplaySafeArea();
            Transform2D inverse = viewport.GetScreenTransform().AffineInverse();
            Rect2 safe = area.Intersection(new Rect2(inverse * display.Position, inverse.BasisXform(display.Size)));
            if (safe.Size.X > area.Size.X / 2 && safe.Size.Y > area.Size.Y / 2)
                area = safe;
        }
        float unit = Mathf.Max(28f, Mathf.Min(area.Size.X, area.Size.Y) * 0.072f);
        foreach ((string id, Layout key) in keys)
        {
            Button button = buttons[id];
            Place(button, area.Position + area.Size * key.Position, new Vector2(1.75f, 1.05f) * unit * key.Size, unit * 0.34f);
            button.Visible = !usingController && (editing || !shortcutsHidden);
            Color tint = editing && id == selected ? new Color("aefad0") : Colors.White;
            button.Modulate = new Color(tint, editing ? Mathf.Max(0.75f, key.Alpha) : key.Alpha);
        }

        // Stylized Silent Avatar Medallion button (opens settings & Steam Workshop)
        Button gearBtn = buttons["gear"];
        Place(gearBtn, area.Position + area.Size * new Vector2(0.94f, 0.34f), Vector2.One * (unit * 1.15f), unit * 0.48f);
        if (gearAvatar != null)
        {
            float pad = Mathf.Max(4f, gearBtn.Size.X * 0.10f);
            gearAvatar.Position = new Vector2(pad, pad);
            gearAvatar.Size = gearBtn.Size - new Vector2(pad * 2f, pad * 2f);
        }
        UpdateGearVisibility();

        // Dedicated Hide / Show floating pill above the Silent Avatar medallion
        Button hideBtn = buttons["toggleHide"];
        hideBtn.Text = shortcutsHidden ? "◀ 展开" : "隐藏";
        Vector2 hideSize = shortcutsHidden ? new Vector2(unit * 1.45f, unit * 0.72f) : new Vector2(unit * 1.15f, unit * 0.68f);
        Vector2 hideAnchor = shortcutsHidden ? new Vector2(0.955f, 0.21f) : new Vector2(0.94f, 0.21f);
        Place(hideBtn, area.Position + area.Size * hideAnchor, hideSize, unit * 0.25f);
        hideBtn.Visible = !usingController && !editing;
        hideBtn.Modulate = new Color(Colors.White, shortcutsHidden ? 0.48f : 0.80f);

        // Optional PC-mod virtual hotkey bar along bottom-left safe area (adaptive for iPhone & iPad).
        float hkWidth = unit * 1.18f;
        float hkHeight = unit * 0.78f;
        float hkGap = unit * 0.16f;
        for (int i = 0; i < ModHotkeys.Length; i++)
        {
            Button hk = buttons[ModHotkeys[i].Id];
            Vector2 center = new(
                area.Position.X + unit * 0.3f + hkWidth / 2f + i * (hkWidth + hkGap),
                area.End.Y - unit * 0.28f - hkHeight / 2f);
            Place(hk, center, new Vector2(hkWidth, hkHeight), unit * 0.27f);
            hk.Visible = !usingController && !editing && !shortcutsHidden && showModHotkeys;
            hk.Modulate = new Color(Colors.White, 0.78f);
        }

        int rows = (MenuItems.Length + 1) / 2;
        float panelHeight = Mathf.Min(unit * (1.05f + rows * 0.86f), area.Size.Y * 0.92f);
        float rowHeight = (panelHeight - unit * 0.98f) / rows;
        panel.Size = new Vector2(Mathf.Min(unit * 6.4f, area.Size.X * 0.58f), panelHeight);
        panel.Position = area.Position + new Vector2(unit * 0.36f, (area.Size.Y - panel.Size.Y) / 2);
        panel.Visible = editing;

        float avatarSize = unit * 0.64f;
        if (panelAvatar != null)
        {
            panelAvatar.Position = panel.Position + new Vector2(unit * 0.22f, unit * 0.14f);
            panelAvatar.Size = new Vector2(avatarSize, avatarSize);
            panelAvatar.Visible = editing;
        }
        float titleLeft = panelAvatar != null ? avatarSize + unit * 0.32f : unit * 0.16f;
        title.Position = panel.Position + new Vector2(titleLeft, unit * 0.12f);
        title.Size = new Vector2(panel.Size.X - titleLeft - unit * 0.16f, unit * 0.64f);
        title.Text = $"拖动按键 · 正在编辑{buttons[selected].Text}";
        title.AddThemeFontSizeOverride("font_size", Mathf.RoundToInt(unit * 0.30f));
        title.Visible = editing;

        buttons["hideKeys"].Text = shortcutsHidden ? "隐藏悬浮键 ✓" : "隐藏悬浮键 ×";
        buttons["auto"].Text = autoHide ? "头像自动隐藏 ✓" : "头像自动隐藏 ×";
        buttons["warm"].Text = CombatAssetWarmup.Enabled ? "战斗预载 ✓" : "战斗预载 ×";
        buttons["hotkeys"].Text = showModHotkeys ? "模组快捷键栏 ✓" : "模组快捷键栏 ×";
        buttons["lowRes"].Text = lowResViewport ? "低分省电 ✓" : "低分省电 ×";
        buttons["fpsMode"].Text = highRefresh ? "帧率: 120" : "帧率: 60";
        for (int i = 0; i < MenuItems.Length; i++)
        {
            Button button = buttons[MenuItems[i].Id];
            int row = i / 2;
            bool isLastAlone = i == MenuItems.Length - 1 && MenuItems.Length % 2 == 1;
            float cx = isLastAlone ? panel.Size.X * 0.5f : panel.Size.X * (i % 2 == 0 ? 0.26f : 0.74f);
            float bw = isLastAlone ? panel.Size.X * 0.92f : panel.Size.X * 0.45f;
            Vector2 center = panel.Position + new Vector2(cx, unit * 0.86f + (row + 0.5f) * rowHeight);
            Place(button, center, new Vector2(bw, Mathf.Min(unit * 0.72f, rowHeight * 0.86f)), unit * 0.23f);
            button.Visible = editing;
        }
    }

    private void Place(Control control, Vector2 center, Vector2 size, float fontSize)
    {
        control.AddThemeFontSizeOverride("font_size", Mathf.RoundToInt(fontSize));
        control.Size = size;
        control.Position = (center - control.Size / 2).Clamp(area.Position, (area.End - control.Size).Max(area.Position));
    }

    private string? Hit(Vector2 point)
    {
        bool Over(string id) => buttons[id].Visible && buttons[id].GetGlobalRect().HasPoint(point);
        if (editing)
        {
            foreach (var item in MenuItems)
                if (Over(item.Id))
                    return item.Id;
            if (Over(selected))
                return selected;
        }
        foreach (string id in KeyIds)
            if (Over(id))
                return id;
        foreach (var hk in ModHotkeys)
            if (Over(hk.Id))
                return hk.Id;
        if (Over("toggleHide"))
            return "toggleHide";
        if (Over("gear"))
            return "gear";
        return editing ? "panel" : null;
    }

    public override void _Input(InputEvent input)
    {
        if (buttons.Count == 0)
            return;
        if (input is InputEventJoypadButton { Pressed: true }
            || input is InputEventJoypadMotion motion && Mathf.Abs(motion.AxisValue) > 0.45f)
        {
            if (!usingController && activeFinger < 0)
            {
                usingController = true;
                editing = false;
                Relayout();
            }
            return;
        }

        if (input is InputEventMouse mouse && mouse.Device == EmulatedMouse)
        {
            // Godot sends the emulated mouse event before the original touch.
            // Consume the entire mouse sequence only when it starts on the overlay.
            if (mouse is InputEventMouseButton { ButtonIndex: MouseButton.Left, Pressed: true })
                suppressMouse = Hit(mouse.Position) is not null;
            if (suppressMouse)
                GetViewport().SetInputAsHandled();
            if (mouse is InputEventMouseButton { ButtonIndex: MouseButton.Left, Pressed: false })
                suppressMouse = false;
            return;
        }
        if (input is InputEventScreenDrag drag && captured.Contains(drag.Index))
        {
            if (editing && drag.Index == activeFinger && pressed is { } id && keys.TryGetValue(id, out Layout? key))
            {
                key.Position = ((drag.Position - dragOffset - area.Position) / area.Size).Clamp(Vector2.Zero, Vector2.One);
                Relayout();
            }
            GetViewport().SetInputAsHandled();
        }
        if (input is InputEventScreenTouch touch)
            HandleTouch(touch);
    }

    private void HandleTouch(InputEventScreenTouch touch)
    {
        if (touch.Pressed && !touch.Canceled)
        {
            string? hit = Hit(touch.Position);
            if (!editing)
                Reveal();
            if (usingController)
            {
                usingController = false;
                Relayout();
            }
            if (hit is null)
                return;
            captured.Add(touch.Index);
            if (activeFinger < 0)
            {
                activeFinger = touch.Index;
                pressed = hit;
                if (editing && keys.ContainsKey(hit))
                {
                    selected = hit;
                    dragOffset = touch.Position - buttons[hit].GetGlobalRect().GetCenter();
                    Relayout();
                }
            }
            GetViewport().SetInputAsHandled();
            return;
        }

        if (!captured.Remove(touch.Index))
            return;
        GetViewport().SetInputAsHandled();
        if (touch.Index != activeFinger)
            return;
        activeFinger = -1;
        string? key = pressed;
        pressed = null;
        if (editing && key is not null && keys.ContainsKey(key))
            SaveSettings();
        else if (!touch.Canceled && key is not null && key == Hit(touch.Position))
            Activate(key);
    }

    private void Activate(string id)
    {
        if (keys.ContainsKey(id))
        {
            if (!editing)
                Callable.From(() => SendShortcut(id)).CallDeferred();
            return;
        }

        foreach ((string hkId, _, Key keyCode) in ModHotkeys)
        {
            if (hkId == id)
            {
                Callable.From(() => SendModHotkey(hkId, keyCode)).CallDeferred();
                return;
            }
        }

        Layout key = keys[selected];
        switch (id)
        {
            case "gear": editing = true; break;
            case "close": editing = false; Reveal(); break;
            case "toggleHide":
            case "hideKeys":
                shortcutsHidden = !shortcutsHidden;
                if (!shortcutsHidden)
                    Reveal();
                break;
            case "select": selected = selected == "confirm" ? "cancel" : "confirm"; break;
            case "sizeDown": key.Size = Mathf.Max(0.75f, key.Size - 0.1f); break;
            case "sizeUp": key.Size = Mathf.Min(1.5f, key.Size + 0.1f); break;
            case "alphaDown": key.Alpha = Mathf.Max(0.3f, key.Alpha - 0.1f); break;
            case "alphaUp": key.Alpha = Mathf.Min(1f, key.Alpha + 0.1f); break;
            case "auto": autoHide = !autoHide; break;
            case "warm": CombatAssetWarmup.Enabled = !CombatAssetWarmup.Enabled; break;
            case "hotkeys": showModHotkeys = !showModHotkeys; break;
            case "lowRes":
                lowResViewport = !lowResViewport;
                SyncActiveGraphicsOptions();
                ApplyGraphicsPreferences(GetViewport() as Window, lowResViewport, highRefresh);
                break;
            case "fpsMode":
                highRefresh = !highRefresh;
                SyncActiveGraphicsOptions();
                ApplyGraphicsPreferences(GetViewport() as Window, lowResViewport, highRefresh);
                break;
            case "workshop":
                editing = false;
                Reveal();
                SaveSettings();
                Relayout();
                Callable.From(() => WorkshopBridge.TryOpenWorkshopUI(WorkshopBridge.TabMods)).CallDeferred();
                return;
            case "default":
                Defaults();
                SyncActiveGraphicsOptions();
                ApplyGraphicsPreferences(GetViewport() as Window, lowResViewport, highRefresh);
                break;
            default: return;
        }
        SaveSettings();
        Relayout();
    }

    private static void SendShortcut(string id)
    {
        if (id == "cancel" && TouchInputFixes.CancelCardPlay())
            return;

        StringName action = id == "confirm" ? Confirm : Cancel;
        if (!InputMap.HasAction(action))
            return;
        using var press = new InputEventAction { Action = action, Pressed = true };
        using var release = new InputEventAction { Action = action, Pressed = false };
        Input.ParseInputEvent(press);
        Input.ParseInputEvent(release);
    }

    private void SendModHotkey(string id, Key keyCode)
    {
        if (id == "hk_rmb")
        {
            Vector2 pos = GetViewport().GetMousePosition();
            using var press = new InputEventMouseButton { ButtonIndex = MouseButton.Right, Pressed = true, Position = pos, GlobalPosition = pos };
            using var release = new InputEventMouseButton { ButtonIndex = MouseButton.Right, Pressed = false, Position = pos, GlobalPosition = pos };
            Input.ParseInputEvent(press);
            Input.ParseInputEvent(release);
            return;
        }
        if (keyCode == Key.None)
            return;
        using var keyDown = new InputEventKey { Keycode = keyCode, PhysicalKeycode = keyCode, Pressed = true };
        using var keyUp = new InputEventKey { Keycode = keyCode, PhysicalKeycode = keyCode, Pressed = false };
        Input.ParseInputEvent(keyDown);
        Input.ParseInputEvent(keyUp);
    }
}
