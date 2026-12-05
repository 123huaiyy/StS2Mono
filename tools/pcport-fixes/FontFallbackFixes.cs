using Godot;
using Godot.Collections;

namespace StS2Mono.GameFixes;

public static class FontFallbackFixes
{
    private const string ChineseFontPath = "res://fonts/zhs/SourceHanSerifSC-Medium.otf";
    private static readonly StringName DefaultFontName = "font";
    private static readonly StringName[] RichTextFontNames =
        ["normal_font", "bold_font", "italics_font", "bold_italics_font", "mono_font"];
    private static readonly HashSet<ulong> ProcessedFontIds = new();
    private static readonly Queue<Control> PendingControls = new();
    private static Callable? flushCallable;
    private static bool flushScheduled;
    private static Font? chineseFont;
    private static SystemFont? systemFont;
    private static bool initialized;

    public static void Initialize(Node game)
    {
        if (!OperatingSystem.IsIOS())
            return;

        SceneTree tree = game.GetTree();
        tree.NodeAdded += OnNodeAdded;
        game.TreeExiting += () =>
        {
            tree.NodeAdded -= OnNodeAdded;
            PendingControls.Clear();
            flushScheduled = false;
        };
    }

    public static void ApplyToThemeFont(Control control, StringName fontName)
    {
        if (OperatingSystem.IsIOS())
            AddFallbacks(control.GetThemeFont(fontName));
    }

    private static void OnNodeAdded(Node node)
    {
        if (node is not (Label or RichTextLabel or Button))
            return;

        // Batch newly added controls into a single deferred flush per frame (zero per-node closures).
        PendingControls.Enqueue((Control)node);
        if (!flushScheduled)
        {
            flushScheduled = true;
            flushCallable ??= Callable.From(FlushPendingControls);
            flushCallable.Value.CallDeferred();
        }
    }

    private static void FlushPendingControls()
    {
        flushScheduled = false;
        while (PendingControls.Count > 0)
        {
            Control control = PendingControls.Dequeue();
            if (!GodotObject.IsInstanceValid(control) || !control.IsInsideTree())
                continue;

            if (control is RichTextLabel)
            {
                foreach (StringName fontName in RichTextFontNames)
                    AddFallbacks(control.GetThemeFont(fontName));
            }
            else
            {
                AddFallbacks(control.GetThemeFont(DefaultFontName));
            }
        }
    }

    private static void AddFallbacks(Font? font)
    {
        if (font is null)
            return;

        ulong fontId = font.GetInstanceId();
        if (initialized && ProcessedFontIds.Contains(fontId))
            return;

        if (!initialized)
        {
            chineseFont = ResourceLoader.Load<FontFile>(ChineseFontPath);
            // Only probe iOS system PingFang SC if the bundled SourceHanSerifSC font is unavailable.
            // On iOS sandbox, OS.GetSystemFontPath("PingFang SC") returns a .ttc path that FreeType
            // cannot open across all 32 faces, spamming 130+ startup errors while returning HasChar=false.
            if (chineseFont is null)
            {
                string pingFangPath = OS.GetSystemFontPath("PingFang SC");
                if (!string.IsNullOrEmpty(pingFangPath) && System.IO.File.Exists(pingFangPath))
                {
                    var pingFang = new SystemFont { FontNames = ["PingFang SC"] };
                    if (pingFang.HasChar('中'))
                        systemFont = pingFang;
                }
            }

            initialized = true;
            GD.Print($"[StS2Mono] CJK font fallback: bundled={chineseFont is not null}, iOS={systemFont is not null}");
        }

        // These fonts terminate the fallback chain. A font variation of either
        // one already has its base font's glyphs.
        if (font == chineseFont || font == systemFont)
        {
            MarkProcessed(fontId);
            return;
        }

        Font baseFont = font;
        Array<Font> existing = font.Fallbacks;
        while (baseFont is FontVariation { BaseFont: { } parent })
        {
            baseFont = parent;
            if (existing.Count == 0)
                existing = baseFont.Fallbacks;
        }

        bool addChinese = chineseFont is { } && baseFont != chineseFont && !existing.Contains(chineseFont);
        bool addSystem = systemFont is { } && baseFont != systemFont && !existing.Contains(systemFont);
        if (!addChinese && !addSystem)
        {
            MarkProcessed(fontId);
            return;
        }

        var updated = new Array<Font>(existing);
        if (addChinese)
            updated.Add(chineseFont!);
        if (addSystem)
            updated.Add(systemFont!);
        font.Fallbacks = updated;
        MarkProcessed(fontId);
    }

    private static void MarkProcessed(ulong fontId)
    {
        if (ProcessedFontIds.Count >= 4096)
            ProcessedFontIds.Clear();
        ProcessedFontIds.Add(fontId);
    }
}
