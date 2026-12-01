using Godot;

namespace StS2Mono.GameFixes;

public partial class TouchShortcuts : CanvasLayer
{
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
    private static readonly (string Id, string Text)[] MenuItems =
    [
        ("select", "切换按键"), ("default", "恢复默认"),
        ("sizeDown", "缩小"), ("sizeUp", "放大"),
        ("alphaDown", "提高透明度"), ("alphaUp", "降低透明度"),
        ("auto", ""), ("warm", ""),
        ("hotkeys", ""), ("workshop", "工坊与模组"),
        ("close", "完成"),
    ];

    private sealed class Layout(Vector2 position)
    {
        public Vector2 Position = position;
        public float Size = 1f;
        public float Alpha = 0.8f;
    }

    private readonly Dictionary<string, Layout> keys = new();
    private readonly Dictionary<string, Button> buttons = new();
    private readonly HashSet<int> captured = new();
    private Panel panel = null!;
    private Label title = null!;
    private Rect2 area;
    private Vector2 lastViewportSize;
    private Vector2 dragOffset;
    private bool editing;
    private bool autoHide = true;
    private bool showModHotkeys;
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
        AddButton("confirm", "确认");
        AddButton("cancel", "取消");
        AddButton("gear", "⚙");
        foreach ((string id, string label, _) in ModHotkeys)
            AddButton(id, label);
        panel = new Panel { MouseFilter = Control.MouseFilterEnum.Ignore };
        panel.AddThemeStyleboxOverride("panel", Box("152230f5"));
        AddChild(panel);
        title = new Label { MouseFilter = Control.MouseFilterEnum.Ignore, HorizontalAlignment = HorizontalAlignment.Center };
        AddChild(title);
        foreach ((string id, string text) in MenuItems)
            AddButton(id, text);
        Reveal();
        Relayout();
        if (GetViewport() is Window window)
            window.FocusExited += ResetPointers;
    }

    public override void _ExitTree()
    {
        if (GetViewport() is Window window)
            window.FocusExited -= ResetPointers;
    }

    private static StyleBoxFlat Box(string color)
    {
        var box = new StyleBoxFlat { BgColor = new Color(color), BorderColor = new Color("547992") };
        box.SetCornerRadiusAll(10);
        box.SetBorderWidthAll(2);
        return box;
    }

    private void AddButton(string id, string text)
    {
        var button = new Button { Text = text, MouseFilter = Control.MouseFilterEnum.Ignore, FocusMode = Control.FocusModeEnum.None };
        button.AddThemeStyleboxOverride("normal", Box(id == "workshop" ? "2b4d3ced" : "284154ed"));
        buttons.Add(id, button);
        AddChild(button);
    }

    private void Defaults()
    {
        keys["confirm"] = new Layout(new Vector2(0.94f, 0.64f));
        keys["cancel"] = new Layout(new Vector2(0.94f, 0.49f));
        autoHide = true;
        showModHotkeys = false;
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
        showModHotkeys = file.GetValue("options", "mod_hotkeys", false).AsBool();
        CombatAssetWarmup.Enabled = file.GetValue("options", "combat_warmup", true).AsBool();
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
        file.SetValue("options", "mod_hotkeys", showModHotkeys);
        file.SetValue("options", "combat_warmup", CombatAssetWarmup.Enabled);
        if (file.Save(SettingsPath) != Error.Ok)
            GD.PushWarning("[StS2Mono] Touch settings could not be saved");
    }

    private void Reveal() => gearDeadline = Time.GetTicksMsec() + 3000;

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
        if (lastViewportSize != GetViewport().GetVisibleRect().Size)
            Relayout();
        UpdateGearVisibility();
    }

    private void UpdateGearVisibility() =>
        buttons["gear"].Visible = !usingController && !editing && (!autoHide || Time.GetTicksMsec() < gearDeadline);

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
            Place(button, area.Position + area.Size * key.Position, new Vector2(1.5f, 1f) * unit * key.Size, unit * 0.37f);
            button.Visible = !usingController;
            Color tint = editing && id == selected ? new Color("addaff") : Colors.White;
            button.Modulate = new Color(tint, editing ? Mathf.Max(0.7f, key.Alpha) : key.Alpha);
        }
        Place(buttons["gear"], area.Position + area.Size * new Vector2(0.94f, 0.33f), Vector2.One * unit, unit * 0.5f);
        UpdateGearVisibility();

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
            hk.Visible = !usingController && !editing && showModHotkeys;
            hk.Modulate = new Color(Colors.White, 0.78f);
        }

        int rows = (MenuItems.Length + 1) / 2;
        float panelHeight = Mathf.Min(unit * (0.95f + rows * 0.88f), area.Size.Y * 0.92f);
        float rowHeight = (panelHeight - unit * 0.90f) / rows;
        panel.Size = new Vector2(Mathf.Min(unit * 6.2f, area.Size.X * 0.58f), panelHeight);
        panel.Position = area.Position + new Vector2(unit * 0.36f, (area.Size.Y - panel.Size.Y) / 2);
        panel.Visible = editing;
        title.Position = panel.Position + new Vector2(0, unit * 0.10f);
        title.Size = new Vector2(panel.Size.X, unit * 0.58f);
        title.Text = $"拖动按键 · 正在编辑{buttons[selected].Text}";
        title.AddThemeFontSizeOverride("font_size", Mathf.RoundToInt(unit * 0.32f));
        title.Visible = editing;
        buttons["auto"].Text = autoHide ? "齿轮自动隐藏 ✓" : "齿轮自动隐藏 ×";
        buttons["warm"].Text = CombatAssetWarmup.Enabled ? "战斗预载 ✓" : "战斗预载 ×";
        buttons["hotkeys"].Text = showModHotkeys ? "模组快捷键栏 ✓" : "模组快捷键栏 ×";
        for (int i = 0; i < MenuItems.Length; i++)
        {
            Button button = buttons[MenuItems[i].Id];
            int row = i / 2;
            bool isLastAlone = i == MenuItems.Length - 1 && MenuItems.Length % 2 == 1;
            float cx = isLastAlone ? panel.Size.X * 0.5f : panel.Size.X * (i % 2 == 0 ? 0.26f : 0.74f);
            float bw = isLastAlone ? panel.Size.X * 0.92f : panel.Size.X * 0.45f;
            Vector2 center = panel.Position + new Vector2(cx, unit * 0.80f + (row + 0.5f) * rowHeight);
            Place(button, center, new Vector2(bw, Mathf.Min(unit * 0.74f, rowHeight * 0.86f)), unit * 0.23f);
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
            case "select": selected = selected == "confirm" ? "cancel" : "confirm"; break;
            case "sizeDown": key.Size = Mathf.Max(0.75f, key.Size - 0.1f); break;
            case "sizeUp": key.Size = Mathf.Min(1.5f, key.Size + 0.1f); break;
            case "alphaDown": key.Alpha = Mathf.Max(0.3f, key.Alpha - 0.1f); break;
            case "alphaUp": key.Alpha = Mathf.Min(1f, key.Alpha + 0.1f); break;
            case "auto": autoHide = !autoHide; break;
            case "warm": CombatAssetWarmup.Enabled = !CombatAssetWarmup.Enabled; break;
            case "hotkeys": showModHotkeys = !showModHotkeys; break;
            case "workshop":
                editing = false;
                Reveal();
                SaveSettings();
                Relayout();
                Callable.From(() => WorkshopBridge.TryOpenWorkshopUI(WorkshopBridge.TabMods)).CallDeferred();
                return;
            case "default": Defaults(); break;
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
