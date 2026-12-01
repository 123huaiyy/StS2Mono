using System.Text.Json;
using System.Text.Json.Serialization;
using Godot;

namespace StS2Mono.GameFixes;

public sealed class QuarantinedModInfo
{
    [JsonPropertyName("reason")]
    public string Reason { get; set; } = "";

    [JsonPropertyName("phase")]
    public string Phase { get; set; } = "";

    [JsonPropertyName("timestamp")]
    public long Timestamp { get; set; }
}

public sealed class ModControlConfig
{
    [JsonPropertyName("autoCompatEnabled")]
    public bool AutoCompatEnabled { get; set; } = true;

    [JsonPropertyName("workshopEnabled")]
    public bool WorkshopEnabled { get; set; } = true;

    [JsonPropertyName("userAuthorizedMods")]
    public bool UserAuthorizedMods { get; set; } = false;

    [JsonPropertyName("disabledModIds")]
    public List<string> DisabledModIds { get; set; } = new();

    [JsonPropertyName("quarantined")]
    public Dictionary<string, QuarantinedModInfo> Quarantined { get; set; } = new(StringComparer.OrdinalIgnoreCase);
}

public sealed class ModCompatEntry
{
    [JsonPropertyName("id")]
    public string Id { get; set; } = "";

    [JsonPropertyName("name")]
    public string Name { get; set; } = "";

    [JsonPropertyName("version")]
    public string Version { get; set; } = "";

    [JsonPropertyName("minGameVersion")]
    public string MinGameVersion { get; set; } = "";

    [JsonPropertyName("source")]
    public string Source { get; set; } = "local";

    [JsonPropertyName("path")]
    public string Path { get; set; } = "";

    [JsonPropertyName("status")]
    public string Status { get; set; } = "pending";

    [JsonPropertyName("summary")]
    public string Summary { get; set; } = "";

    [JsonPropertyName("rewrites")]
    public int Rewrites { get; set; }

    [JsonPropertyName("actions")]
    public List<string> Actions { get; set; } = new();

    [JsonPropertyName("warnings")]
    public List<string> Warnings { get; set; } = new();

    [JsonPropertyName("errors")]
    public List<string> Errors { get; set; } = new();
}

public sealed class ModCompatReport
{
    [JsonPropertyName("gameVersion")]
    public string GameVersion { get; set; } = "v0.114.0";

    [JsonPropertyName("engineVersion")]
    public int EngineVersion { get; set; } = ModCompatRewriter.EngineVersion;

    [JsonPropertyName("updatedAt")]
    public long UpdatedAt { get; set; }

    [JsonPropertyName("mods")]
    public Dictionary<string, ModCompatEntry> Mods { get; set; } = new(StringComparer.OrdinalIgnoreCase);
}

public static class ModControlStore
{
    public const string CacheFolderName = ".sts2compat_cache";

    private static readonly object Sync = new();
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
    };

    private static string? overrideDocumentsDir;
    private static ModControlConfig? cachedConfig;
    private static ModCompatReport? currentReport;

    public static void SetDocumentsDirectoryForTesting(string? directory)
    {
        lock (Sync)
        {
            overrideDocumentsDir = directory;
            cachedConfig = null;
            currentReport = null;
        }
    }

    public static string DocumentsDir
    {
        get
        {
            if (!string.IsNullOrEmpty(overrideDocumentsDir))
                return overrideDocumentsDir!;

            string? env = System.Environment.GetEnvironmentVariable("STS2MONO_DOCUMENTS_DIR");
            if (!string.IsNullOrEmpty(env))
                return env;

            // On iOS under StS2Mono, Documents/dotnet is the AppContext base directory.
            string baseDir = AppContext.BaseDirectory.TrimEnd(System.IO.Path.DirectorySeparatorChar, System.IO.Path.AltDirectorySeparatorChar);
            if (string.Equals(System.IO.Path.GetFileName(baseDir), "dotnet", StringComparison.OrdinalIgnoreCase))
            {
                string? parent = System.IO.Path.GetDirectoryName(baseDir);
                if (!string.IsNullOrEmpty(parent))
                    return parent;
            }

            try
            {
                string userDir = ProjectSettings.GlobalizePath("user://");
                if (!string.IsNullOrEmpty(userDir))
                    return userDir;
            }
            catch
            {
                // Non-Godot unit tests fall through.
            }

            return System.Environment.GetFolderPath(System.Environment.SpecialFolder.MyDocuments);
        }
    }

    public static string ControlFilePath => System.IO.Path.Combine(DocumentsDir, "mods_control.json");
    public static string ReportFilePath => System.IO.Path.Combine(DocumentsDir, "mods_compat_report.json");
    public static string ModsDir => System.IO.Path.Combine(DocumentsDir, "mods");
    public static string CompatCacheDir => System.IO.Path.Combine(ModsDir, CacheFolderName);
    public static string DotnetDir => System.IO.Path.Combine(DocumentsDir, "dotnet");

    public static ModControlConfig LoadConfig(bool reload = false)
    {
        lock (Sync)
        {
            if (cachedConfig != null && !reload)
                return cachedConfig;

            try
            {
                if (File.Exists(ControlFilePath))
                {
                    string json = File.ReadAllText(ControlFilePath);
                    cachedConfig = JsonSerializer.Deserialize<ModControlConfig>(json, JsonOptions) ?? new ModControlConfig();
                    cachedConfig.DisabledModIds ??= new List<string>();
                    cachedConfig.Quarantined ??= new Dictionary<string, QuarantinedModInfo>(StringComparer.OrdinalIgnoreCase);
                    return cachedConfig;
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[StS2Mono] Failed to read {ControlFilePath}: {ex.Message}");
            }

            cachedConfig = new ModControlConfig();
            return cachedConfig;
        }
    }

    public static void SaveConfig(ModControlConfig config)
    {
        lock (Sync)
        {
            cachedConfig = config;
            try
            {
                Directory.CreateDirectory(DocumentsDir);
                string tmp = ControlFilePath + ".tmp";
                File.WriteAllText(tmp, JsonSerializer.Serialize(config, JsonOptions));
                File.Move(tmp, ControlFilePath, overwrite: true);
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[StS2Mono] Failed to save {ControlFilePath}: {ex.Message}");
            }
        }
    }

    public static bool IsAutoCompatEnabled => LoadConfig().AutoCompatEnabled;

    public static bool IsDisabledByUser(string modId)
    {
        if (string.IsNullOrWhiteSpace(modId))
            return false;
        ModControlConfig cfg = LoadConfig();
        return cfg.DisabledModIds.Any(id => string.Equals(id, modId, StringComparison.OrdinalIgnoreCase));
    }

    public static bool TryGetQuarantine(string modId, out QuarantinedModInfo? info)
    {
        info = null;
        if (string.IsNullOrWhiteSpace(modId))
            return false;
        ModControlConfig cfg = LoadConfig();
        return cfg.Quarantined.TryGetValue(modId, out info);
    }

    public static void QuarantineMod(string modId, string phase, string reason)
    {
        if (string.IsNullOrWhiteSpace(modId))
            return;

        ModControlConfig cfg = LoadConfig(reload: true);
        cfg.Quarantined[modId] = new QuarantinedModInfo
        {
            Phase = phase,
            Reason = reason,
            Timestamp = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
        };
        SaveConfig(cfg);
    }

    public static ModCompatReport BeginSessionReport(string? gameVersion)
    {
        lock (Sync)
        {
            currentReport = new ModCompatReport
            {
                GameVersion = string.IsNullOrWhiteSpace(gameVersion) ? "v0.114.0" : gameVersion!,
                EngineVersion = ModCompatRewriter.EngineVersion,
                UpdatedAt = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
            };
            return currentReport;
        }
    }

    public static ModCompatEntry GetOrCreateReportEntry(string modId)
    {
        lock (Sync)
        {
            currentReport ??= BeginSessionReport(null);
            if (!currentReport.Mods.TryGetValue(modId, out ModCompatEntry? entry))
            {
                entry = new ModCompatEntry { Id = modId };
                currentReport.Mods[modId] = entry;
            }
            return entry;
        }
    }

    public static void FlushReport()
    {
        lock (Sync)
        {
            if (currentReport == null)
                return;
            currentReport.UpdatedAt = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            try
            {
                Directory.CreateDirectory(DocumentsDir);
                string tmp = ReportFilePath + ".tmp";
                File.WriteAllText(tmp, JsonSerializer.Serialize(currentReport, JsonOptions));
                File.Move(tmp, ReportFilePath, overwrite: true);
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[StS2Mono] Failed to flush {ReportFilePath}: {ex.Message}");
            }
        }
    }

    public static bool ShouldSkipDirectory(string? directoryPath)
    {
        if (string.IsNullOrWhiteSpace(directoryPath))
            return false;

        string normalized = directoryPath.TrimEnd(System.IO.Path.DirectorySeparatorChar, System.IO.Path.AltDirectorySeparatorChar);
        string name = System.IO.Path.GetFileName(normalized);
        if (string.Equals(name, CacheFolderName, StringComparison.OrdinalIgnoreCase)
            || string.Equals(name, "__MACOSX", StringComparison.OrdinalIgnoreCase)
            || string.Equals(name, ".git", StringComparison.OrdinalIgnoreCase))
            return true;

        return normalized.Contains(CacheFolderName, StringComparison.OrdinalIgnoreCase);
    }
}
