using Godot;
using MegaCrit.Sts2.Core.Nodes;
using MegaCrit.Sts2.Core.Nodes.Combat;

namespace StS2Mono.GameFixes;

public static class TouchInputFixes
{
    private static readonly HashSet<int> ActiveTouches = new();

    public static void Initialize(NGame game)
    {
        if (!OperatingSystem.IsIOS())
            return;

        // Keep Godot's viewport coordinates and regular mouse/controller handling.
        // Coalesce high-frequency 120Hz+ drag/motion events per frame to avoid UI input storms.
        Input.EmulateMouseFromTouch = true;
        Input.UseAccumulatedInput = true;
        var window = game.GetTree().Root;
        window.FocusExited += ActiveTouches.Clear;
        RenderingServer.ViewportSetMsaa2D(window.GetViewportRid(), RenderingServer.ViewportMsaa.Disabled);
        var shortcuts = new TouchShortcuts();
        game.TreeExiting += shortcuts.QueueFree;
        Callable.From(() => window.AddChild(shortcuts)).CallDeferred();
    }

    public static void ApplyGraphicsPreferences(NGame game)
    {
        if (!OperatingSystem.IsIOS())
            return;

        Window window = game.GetTree().Root;
        RenderingServer.ViewportSetMsaa2D(window.GetViewportRid(), RenderingServer.ViewportMsaa.Disabled);
        TouchShortcuts.ApplySavedGraphicsPreferences(window);
    }

    public static void ObserveTouch(NGame game, InputEvent input)
    {
        if (!OperatingSystem.IsIOS() || input is not InputEventScreenTouch touch)
            return;

        if (!touch.Pressed || touch.Canceled)
        {
            ActiveTouches.Remove(touch.Index);
            return;
        }

        if (ActiveTouches.Add(touch.Index) && ActiveTouches.Count == 2 && CancelCardPlay())
            game.GetViewport().SetInputAsHandled();
    }

    internal static bool CancelCardPlay()
    {
        if (NPlayerHand.Instance is not { } hand || !GodotObject.IsInstanceValid(hand) || !hand.InCardPlay)
            return false;

        hand.CancelAllCardPlay();
        return true;
    }
}
