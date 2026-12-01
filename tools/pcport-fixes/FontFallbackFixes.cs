using Godot;
using Godot.Collections;

namespace StS2Mono.GameFixes;

public static class FontFallbackFixes
{
    private const string ChineseFontPath = "res://fonts/zhs/SourceHanSerifSC-Medium.otf";
    private static readonly StringName DefaultFontName = "font";
    private static readonly StringName[] RichTextFontNames =
        ["normal_font", "bold_font", "italics_font", "bold_italics_font", "mono_font"];
    private static Font? chineseFont;
    private static SystemFont? systemFont;
    private static bool initialized;

    public static void Initialize(Node game)
    {
        if (!OperatingSystem.IsIOS())
            return;

        SceneTree tree = game.GetTree();
        tree.NodeAdded += OnNodeAdded;
        game.TreeExiting += () => tree.NodeAdded -= OnNodeAdded;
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

        var control = (Control)node;
        // A mod can set its font while the scene is becoming ready.
        Callable.From(() =>
        {
            if (!GodotObject.IsInstanceValid(control) || !control.IsInsideTree())
                return;

            if (control is RichTextLabel)
            {
                foreach (StringName fontName in RichTextFontNames)
                    AddFallbacks(control.GetThemeFont(fontName));
            }
            else
                AddFallbacks(control.GetThemeFont(DefaultFontName));
        }).CallDeferred();
    }

    private static void AddFallbacks(Font? font)
    {
        if (font is null)
            return;

        if (!initialized)
        {
            chineseFont = ResourceLoader.Load<FontFile>(ChineseFontPath);
            var pingFang = new SystemFont { FontNames = ["PingFang SC"] };
            if (pingFang.HasChar('中'))
                systemFont = pingFang;

            initialized = true;
            GD.Print($"[StS2Mono] CJK font fallback: bundled={chineseFont is not null}, iOS={systemFont is not null}");
        }

        // These fonts terminate the fallback chain. A font variation of either
        // one already has its base font's glyphs.
        Font baseFont = font;
        Array<Font> existing = font.Fallbacks;
        while (baseFont is FontVariation { BaseFont: { } parent })
        {
            baseFont = parent;
            if (existing.Count == 0)
                existing = baseFont.Fallbacks;
        }

        if (font == chineseFont || font == systemFont)
            return;

        bool addChinese = chineseFont is { } && baseFont != chineseFont && !existing.Contains(chineseFont);
        bool addSystem = systemFont is { } && baseFont != systemFont && !existing.Contains(systemFont);
        if (!addChinese && !addSystem)
            return;

        var updated = new Array<Font>(existing);
        if (addChinese)
            updated.Add(chineseFont!);
        if (addSystem)
            updated.Add(systemFont!);
        font.Fallbacks = updated;
    }
}
