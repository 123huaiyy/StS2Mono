using System.Runtime.InteropServices;
using Godot;

namespace StS2Mono.GameFixes;

/// <summary>
/// Calls into StS2Mono.dylib's native SwiftUI Steam Workshop & Mod Manager sheet on iOS.
/// </summary>
public static class WorkshopBridge
{
    [DllImport("libcoreclr", EntryPoint = "sts2mono_open_workshop_ui")]
    private static extern int NativeOpenWorkshopUI(int initialTab);

    [DllImport("libcoreclr", EntryPoint = "sts2mono_sync_workshop_mods")]
    private static extern int NativeSyncWorkshopMods();

    public const int TabMods = 0;
    public const int TabWorkshop = 1;
    public const int TabCloud = 2;

    public static bool TryOpenWorkshopUI(int initialTab = TabWorkshop)
    {
        if (!OperatingSystem.IsIOS())
            return false;

        try
        {
            ModControlStore.FlushReport();
            int rc = NativeOpenWorkshopUI(initialTab);
            if (rc == 0)
                return true;
            Console.WriteLine($"[StS2Mono] sts2mono_open_workshop_ui returned {rc}");
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            Console.WriteLine($"[StS2Mono] Native Workshop UI not available in this bridge build: {ex.Message}");
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[StS2Mono] Failed to open Workshop UI: {ex.Message}");
        }

        return false;
    }

    public static void SyncWorkshopModsBeforeDiscovery()
    {
        if (!OperatingSystem.IsIOS())
            return;

        try
        {
            NativeSyncWorkshopMods();
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            // Older bridge dylib without native Workshop support.
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[StS2Mono] Native Workshop sync failed: {ex.Message}");
        }
    }

    /// <summary>
    /// Hook target for NModdingScreen.OnGetModsPressed.
    /// </summary>
    public static void HandleGetModsPressed()
    {
        if (TryOpenWorkshopUI(TabWorkshop))
            return;

        try
        {
            OS.ShellOpen("https://steamcommunity.com/app/2868840/workshop/");
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[StS2Mono] Fallback OpenUrl failed: {ex.Message}");
        }
    }
}
