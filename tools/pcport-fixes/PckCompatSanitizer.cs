using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace StS2Mono.GameFixes;

public sealed class PckSanitizeResult
{
    public string LoadedPath { get; set; } = "";
    public string? OverlayPath { get; set; }
    public bool WasRewritten { get; set; }
    public bool FromCache { get; set; }
    public int TranscodedTextures { get; set; }
    public int PatchedScripts { get; set; }
    public List<string> Actions { get; set; } = new();
    public List<string> Warnings { get; set; } = new();
}

/// <summary>
/// Inspects Godot 4.x .pck resource packs before ProjectSettings.LoadResourcePack.
/// - Detects PC-only S3TC/RGTC/BPTC (DXT1/DXT3/DXT5/BC4/BC5/BC7/BC6H/DXT5_RA_AS_RG) .ctex textures
///   and transcodes them into iOS Metal-universal RGBA8 / RGBAH .ctex.
/// - Synchronizes GDScript OS.get_name() / OS.has_feature("android") checks with StS2Mono's C# Android
///   platform spoof so mixed C#/GDScript mods (such as Valencina's native particle runtime) do not reject iOS.
/// - Emits a tiny zero-copy overlay .pck containing only modified entries (mounted with replace_files=true)
///   so 300MB+ mod packs adapt in milliseconds without duplicating hundreds of megabytes on device storage.
/// </summary>
public static class PckCompatSanitizer
{
    public const int SanitizerVersion = 2;

    // Godot 4 Image::Format enum values (core/io/image.h)
    private const uint FormatRgba8 = 5;
    private const uint FormatRgbah = 15;
    private const uint FormatDxt1 = 17;
    private const uint FormatDxt3 = 18;
    private const uint FormatDxt5 = 19;
    private const uint FormatRgtcR = 20;
    private const uint FormatRgtcRg = 21;
    private const uint FormatBptcRgba = 22;
    private const uint FormatBptcRgbf = 23;
    private const uint FormatBptcRgbfu = 24;
    private const uint FormatDxt5RaAsRg = 34;

    private const uint DataFormatImage = 0;

    private const ulong MaxCtexEntryBytes = 64UL * 1024UL * 1024UL;
    private const ulong MaxScriptEntryBytes = 2UL * 1024UL * 1024UL;

    private sealed class PackEntry
    {
        public required string Name { get; init; }
        public ulong Offset { get; set; }
        public ulong Size { get; set; }
        public byte[] Md5 { get; set; } = Array.Empty<byte>();
        public uint Flags { get; init; }
    }

    public static PckSanitizeResult PreparePck(
        string modId,
        string sourcePckPath,
        string? cacheRootOverride = null,
        bool preferOverlay = true)
    {
        var result = new PckSanitizeResult { LoadedPath = sourcePckPath };
        if (string.IsNullOrWhiteSpace(sourcePckPath) || !File.Exists(sourcePckPath))
            return result;
        if (!ModControlStore.IsAutoCompatEnabled && cacheRootOverride == null)
            return result;

        try
        {
            using var fs = File.OpenRead(sourcePckPath);
            if (!TryReadPackHeader(fs, out uint fmtVersion, out uint flags, out ulong fileBase, out ulong indexOffset, out byte[] rawHeader, out List<PackEntry> entries, out byte[] indexFingerprintBytes))
                return result;

            // Encrypted directory or encrypted entries cannot be safely rewritten.
            if ((flags & 1u) != 0)
                return result;

            string hash = ComputePackFingerprint16(fs.Length, rawHeader, indexFingerprintBytes);
            string cacheRoot = cacheRootOverride ?? ModControlStore.CompatCacheDir;
            string safeMod = string.IsNullOrWhiteSpace(modId) ? Path.GetFileNameWithoutExtension(sourcePckPath) : modId;
            string modeTag = preferOverlay ? "ov" : "full";
            string cacheDir = Path.Combine(cacheRoot, Sanitize(safeMod), $"{hash}_pck_v{SanitizerVersion}_{modeTag}");
            string baseName = Path.GetFileName(sourcePckPath);
            string cachedFullPck = Path.Combine(cacheDir, baseName);
            string cachedOverlayPck = Path.Combine(cacheDir, Path.GetFileNameWithoutExtension(baseName) + ".compat_overlay.pck");
            string cachedMeta = Path.Combine(cacheDir, baseName + ".compat.json");

            if (File.Exists(cachedMeta))
            {
                try
                {
                    PckSanitizeResult? saved = JsonSerializer.Deserialize<PckSanitizeResult>(File.ReadAllText(cachedMeta));
                    if (saved != null)
                    {
                        if (!saved.WasRewritten)
                        {
                            saved.LoadedPath = sourcePckPath;
                            saved.OverlayPath = null;
                            saved.FromCache = true;
                            return saved;
                        }
                        if (preferOverlay && !string.IsNullOrEmpty(saved.OverlayPath) && File.Exists(saved.OverlayPath))
                        {
                            saved.LoadedPath = sourcePckPath;
                            saved.FromCache = true;
                            return saved;
                        }
                        if (!preferOverlay && File.Exists(cachedFullPck))
                        {
                            saved.LoadedPath = cachedFullPck;
                            saved.OverlayPath = null;
                            saved.FromCache = true;
                            return saved;
                        }
                    }
                }
                catch
                {
                    // Re-scan if cache metadata is unreadable.
                }
            }

            var replacements = new Dictionary<string, byte[]>(StringComparer.Ordinal);
            var patchedScriptNames = new List<string>();
            int s3tcCount = 0;
            int bptcCount = 0;
            int unsupportedBcCount = 0;
            int shaderWarnings = 0;
            Span<byte> ctexPeek = stackalloc byte[52];

            foreach (PackEntry entry in entries)
            {
                if ((entry.Flags & 1u) != 0 || entry.Size == 0)
                    continue;

                if (entry.Name.EndsWith(".ctex", StringComparison.OrdinalIgnoreCase) && entry.Size <= MaxCtexEntryBytes)
                {
                    // Fast 52-byte header peek avoids reading WebP/Lossless textures into RAM at all!
                    if (entry.Size < 52)
                        continue;
                    fs.Position = (long)(fileBase + entry.Offset);
                    fs.ReadExactly(ctexPeek);
                    if (!TryInspectCtexHeader(ctexPeek, out uint dataFormat, out uint imgFormat, out int width, out int height))
                        continue;

                    if (dataFormat == DataFormatImage && IsPcOnlyBlockCompressedFormat(imgFormat))
                    {
                        byte[] payload = ReadEntryBytes(fs, fileBase, entry);
                        byte[]? transcoded = TryTranscodeBcCtex(payload, imgFormat, width, height);
                        if (transcoded != null)
                        {
                            replacements[entry.Name] = transcoded;
                            result.TranscodedTextures++;
                            if (imgFormat is FormatBptcRgba or FormatBptcRgbf or FormatBptcRgbfu)
                                bptcCount++;
                            else
                                s3tcCount++;
                        }
                        else
                        {
                            unsupportedBcCount++;
                        }
                    }
                }
                else if (entry.Name.EndsWith(".gd", StringComparison.OrdinalIgnoreCase) && entry.Size <= MaxScriptEntryBytes)
                {
                    byte[] rawScript = ReadEntryBytes(fs, fileBase, entry);
                    if (TrySanitizeGdScriptPlatformChecks(rawScript, out byte[] patchedScript))
                    {
                        replacements[entry.Name] = patchedScript;
                        result.PatchedScripts++;
                        patchedScriptNames.Add(entry.Name);
                        Console.WriteLine($"[StS2Mono] PckCompatSanitizer patched GDScript platform check in '{safeMod}': {entry.Name}");
                    }
                }
                else if (entry.Name.EndsWith(".gdshader", StringComparison.OrdinalIgnoreCase) && entry.Size <= 256 * 1024)
                {
                    string shader = Encoding.UTF8.GetString(ReadEntryBytes(fs, fileBase, entry));
                    if (shader.Contains("hint_depth_texture", StringComparison.Ordinal))
                    {
                        shaderWarnings++;
                    }
                }
            }

            if (unsupportedBcCount > 0)
                result.Warnings.Add($"资源包内含 {unsupportedBcCount} 张非常规 PC 压缩贴图未能自动转码，若出现黑块请在导出时改用无损或 WebP");
            if (shaderWarnings > 0)
                result.Warnings.Add($"资源包内含 {shaderWarnings} 个深度采样着色器，若渲染异常可在日志核对编译信息");

            Directory.CreateDirectory(cacheDir);
            if (replacements.Count > 0)
            {
                if (preferOverlay)
                {
                    string tempOverlay = cachedOverlayPck + ".tmp";
                    WriteOverlayPack(fmtVersion, flags, rawHeader, entries, replacements, tempOverlay);
                    File.Move(tempOverlay, cachedOverlayPck, overwrite: true);
                    result.LoadedPath = sourcePckPath;
                    result.OverlayPath = cachedOverlayPck;
                }
                else
                {
                    string tempPck = cachedFullPck + ".tmp";
                    WritePatchedPack(fs, fmtVersion, flags, fileBase, rawHeader, entries, replacements, tempPck);
                    File.Move(tempPck, cachedFullPck, overwrite: true);
                    result.LoadedPath = cachedFullPck;
                    result.OverlayPath = null;
                }

                result.WasRewritten = true;
                if (s3tcCount > 0 && bptcCount > 0)
                    result.Actions.Add($"已自动将资源包内 {s3tcCount} 张 S3TC/RGTC 与 {bptcCount} 张 BPTC(BC7/BC6H) 贴图转码为 iOS Metal 通用格式");
                else if (bptcCount > 0)
                    result.Actions.Add($"已自动将资源包内 {bptcCount} 张 PC 端 BPTC(BC7/BC6H) 压缩贴图转码为 iOS Metal 通用格式");
                else if (s3tcCount > 0)
                    result.Actions.Add($"已自动将资源包内 {s3tcCount} 张 PC 端 S3TC/RGTC 压缩贴图转码为 iOS 通用 RGBA8");

                if (result.PatchedScripts > 0)
                {
                    string scriptList = patchedScriptNames.Count > 0
                        ? $" ({string.Join(", ", patchedScriptNames.Take(4))})"
                        : "";
                    result.Actions.Add($"已自动同步 {result.PatchedScripts} 个 GDScript 脚本的移动端平台判定以兼容 iOS{scriptList}");
                }
            }
            else
            {
                result.LoadedPath = sourcePckPath;
                result.OverlayPath = null;
                result.WasRewritten = false;
            }

            try
            {
                File.WriteAllText(cachedMeta, JsonSerializer.Serialize(result));
            }
            catch
            {
                // Non-fatal metadata write failure.
            }

            return result;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[StS2Mono] PckCompatSanitizer error on '{sourcePckPath}': {ex.Message}");
            result.LoadedPath = sourcePckPath;
            result.OverlayPath = null;
            return result;
        }
    }

    private static bool IsPcOnlyBlockCompressedFormat(uint imgFormat) => imgFormat is
        FormatDxt1 or FormatDxt3 or FormatDxt5 or
        FormatRgtcR or FormatRgtcRg or
        FormatBptcRgba or FormatBptcRgbf or FormatBptcRgbfu or
        FormatDxt5RaAsRg;

    /// <summary>
    /// Synchronizes GDScript OS.get_name() / OS.has_feature("android") checks with StS2Mono's C# Android
    /// spoof when the script does not explicitly handle "iOS". Avoids touching comments or string literals.
    /// </summary>
    internal static bool TrySanitizeGdScriptPlatformChecks(byte[] rawBytes, out byte[] patchedBytes)
    {
        patchedBytes = rawBytes;
        string text = Encoding.UTF8.GetString(rawBytes);

        // Quick reject without allocations for the 99.9% of scripts that never query OS platform.
        bool hasGetName = text.Contains("OS.get_name()", StringComparison.Ordinal);
        bool hasAndroidFeature = text.Contains("OS.has_feature(\"android\")", StringComparison.Ordinal)
            || text.Contains("OS.has_feature('android')", StringComparison.Ordinal);
        if (!hasGetName && !hasAndroidFeature)
            return false;

        // If the script already explicitly mentions iOS, assume the author handled iOS intentionally.
        if (text.Contains("\"iOS\"", StringComparison.OrdinalIgnoreCase)
            || text.Contains("'iOS'", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        // Only rewrite OS.get_name() if the script actually compares or checks against desktop/Android names
        // (avoids touching pure diagnostic/telemetry logs that only print OS.get_name()).
        bool relevantGetName = hasGetName && (
            text.Contains("\"Android\"", StringComparison.Ordinal)
            || text.Contains("'Android'", StringComparison.Ordinal)
            || text.Contains("\"Windows\"", StringComparison.Ordinal)
            || text.Contains("'Windows'", StringComparison.Ordinal)
            || text.Contains("\"macOS\"", StringComparison.Ordinal)
            || text.Contains("'macOS'", StringComparison.Ordinal));

        if (!relevantGetName && !hasAndroidFeature)
            return false;

        var sb = new StringBuilder(text.Length + 128);
        int i = 0;
        int edits = 0;
        int len = text.Length;

        while (i < len)
        {
            char c = text[i];

            // Skip line comments (# ... \n)
            if (c == '#')
            {
                int nl = text.IndexOf('\n', i);
                if (nl < 0)
                {
                    sb.Append(text, i, len - i);
                    break;
                }
                sb.Append(text, i, nl - i + 1);
                i = nl + 1;
                continue;
            }

            // Skip string literals ("...", '...', """...""", '''...''')
            if (c == '"' || c == '\'')
            {
                bool triple = i + 2 < len && text[i + 1] == c && text[i + 2] == c;
                int start = i;
                i += triple ? 3 : 1;
                while (i < len)
                {
                    if (triple)
                    {
                        if (i + 2 < len && text[i] == c && text[i + 1] == c && text[i + 2] == c)
                        {
                            i += 3;
                            break;
                        }
                        i++;
                    }
                    else
                    {
                        if (text[i] == '\\' && i + 1 < len)
                        {
                            i += 2;
                            continue;
                        }
                        if (text[i] == c || text[i] == '\n')
                        {
                            i++;
                            break;
                        }
                        i++;
                    }
                }
                sb.Append(text, start, i - start);
                continue;
            }

            // Match token boundary before "OS."
            bool atBoundary = i == 0 || !(char.IsLetterOrDigit(text[i - 1]) || text[i - 1] == '_' || text[i - 1] == '.');
            if (atBoundary && c == 'O')
            {
                if (relevantGetName && MatchesAt(text, i, "OS.get_name()"))
                {
                    sb.Append("(\"Android\" if OS.get_name() == \"iOS\" else OS.get_name())");
                    i += "OS.get_name()".Length;
                    edits++;
                    continue;
                }
                if (hasAndroidFeature && (MatchesAt(text, i, "OS.has_feature(\"android\")") || MatchesAt(text, i, "OS.has_feature('android')")))
                {
                    sb.Append("(OS.has_feature(\"android\") or OS.has_feature(\"ios\"))");
                    i += "OS.has_feature(\"android\")".Length;
                    edits++;
                    continue;
                }
            }

            sb.Append(c);
            i++;
        }

        if (edits == 0)
            return false;

        patchedBytes = Encoding.UTF8.GetBytes(sb.ToString());
        return true;
    }

    private static bool MatchesAt(string text, int index, string pattern)
    {
        if (index + pattern.Length > text.Length)
            return false;
        return text.AsSpan(index, pattern.Length).SequenceEqual(pattern.AsSpan());
    }

    private static bool TryReadPackHeader(
        FileStream fs,
        out uint fmtVersion,
        out uint flags,
        out ulong fileBase,
        out ulong indexOffset,
        out byte[] rawHeader,
        out List<PackEntry> entries,
        out byte[] indexFingerprintBytes)
    {
        fmtVersion = 0;
        flags = 0;
        fileBase = 0;
        indexOffset = 0;
        rawHeader = Array.Empty<byte>();
        entries = new List<PackEntry>();
        indexFingerprintBytes = Array.Empty<byte>();

        if (fs.Length < 40)
            return false;

        Span<byte> peek = stackalloc byte[40];
        fs.Position = 0;
        fs.ReadExactly(peek);
        if (peek[0] != (byte)'G' || peek[1] != (byte)'D' || peek[2] != (byte)'P' || peek[3] != (byte)'C')
            return false;

        fmtVersion = BinaryPrimitives.ReadUInt32LittleEndian(peek[4..8]);
        flags = BinaryPrimitives.ReadUInt32LittleEndian(peek[20..24]);

        if (fmtVersion == 3)
        {
            rawHeader = peek.ToArray();
            fileBase = BinaryPrimitives.ReadUInt64LittleEndian(peek[24..32]);
            indexOffset = BinaryPrimitives.ReadUInt64LittleEndian(peek[32..40]);
            if ((flags & 2u) == 0)
                return false; // Only relative-base v3 packs.
            fs.Position = (long)indexOffset;
        }
        else if (fmtVersion == 2)
        {
            // Godot 4 v2 header: 4+4+12+4+8 = 32 bytes + 16*4 = 64 reserved bytes = 96 bytes total.
            if (fs.Length < 96)
                return false;
            rawHeader = new byte[96];
            fs.Position = 0;
            fs.ReadExactly(rawHeader);
            fileBase = BinaryPrimitives.ReadUInt64LittleEndian(rawHeader.AsSpan(24, 8));
            indexOffset = 96;
            fs.Position = 96;
        }
        else
        {
            return false;
        }

        long indexStart = fs.Position;
        using var br = new BinaryReader(fs, Encoding.UTF8, leaveOpen: true);
        uint count = br.ReadUInt32();
        if (count > 200_000)
            return false;

        for (uint i = 0; i < count; i++)
        {
            uint nameLen = br.ReadUInt32();
            if (nameLen == 0 || nameLen > 4096)
                return false;
            string name = Encoding.UTF8.GetString(br.ReadBytes((int)nameLen)).TrimEnd('\0');
            ulong off = br.ReadUInt64();
            ulong size = br.ReadUInt64();
            byte[] md5 = br.ReadBytes(16);
            uint eflags = br.ReadUInt32();
            entries.Add(new PackEntry
            {
                Name = name,
                Offset = off,
                Size = size,
                Md5 = md5,
                Flags = eflags,
            });
        }

        long indexEnd = fs.Position;
        long indexLen = indexEnd - indexStart;
        if (indexLen > 0 && indexLen <= 32 * 1024 * 1024)
        {
            indexFingerprintBytes = new byte[indexLen];
            fs.Position = indexStart;
            fs.ReadExactly(indexFingerprintBytes);
        }

        return true;
    }

    private static string ComputePackFingerprint16(long fileLength, byte[] rawHeader, byte[] indexBytes)
    {
        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        Span<byte> lenBytes = stackalloc byte[8];
        BinaryPrimitives.WriteInt64LittleEndian(lenBytes, fileLength);
        sha.AppendData(lenBytes);
        sha.AppendData(rawHeader);
        sha.AppendData(indexBytes);
        return Convert.ToHexString(sha.GetHashAndReset()).Substring(0, 16).ToLowerInvariant();
    }

    private static byte[] ReadEntryBytes(FileStream fs, ulong fileBase, PackEntry entry)
    {
        byte[] data = new byte[entry.Size];
        fs.Position = (long)(fileBase + entry.Offset);
        fs.ReadExactly(data);
        return data;
    }

    private static void WriteOverlayPack(
        uint fmtVersion,
        uint flags,
        byte[] rawHeader,
        List<PackEntry> allEntries,
        Dictionary<string, byte[]> replacements,
        string dstPath)
    {
        using var dst = File.Create(dstPath);
        WriteV3HeaderPlaceholder(dst, fmtVersion, flags, rawHeader, out ulong newFileBase);

        var overlayEntries = new List<PackEntry>(replacements.Count);
        foreach (PackEntry entry in allEntries)
        {
            if (!replacements.TryGetValue(entry.Name, out byte[]? data))
                continue;

            Align16(dst, newFileBase);
            ulong offset = (ulong)(dst.Position - (long)newFileBase);
            dst.Write(data);

            overlayEntries.Add(new PackEntry
            {
                Name = entry.Name,
                Offset = offset,
                Size = (ulong)data.Length,
                Md5 = MD5.HashData(data),
                Flags = entry.Flags,
            });
        }

        WriteV3DirectoryAndFinalize(dst, overlayEntries);
    }

    private static void WritePatchedPack(
        FileStream src,
        uint fmtVersion,
        uint flags,
        ulong srcFileBase,
        byte[] rawHeader,
        List<PackEntry> entries,
        Dictionary<string, byte[]> replacements,
        string dstPath)
    {
        using var dst = File.Create(dstPath);
        WriteV3HeaderPlaceholder(dst, fmtVersion, flags, rawHeader, out ulong newFileBase);

        byte[] copyBuf = new byte[64 * 1024];
        var updated = new List<PackEntry>(entries.Count);
        foreach (PackEntry entry in entries)
        {
            Align16(dst, newFileBase);
            ulong offset = (ulong)(dst.Position - (long)newFileBase);

            if (replacements.TryGetValue(entry.Name, out byte[]? replaced))
            {
                dst.Write(replaced);
                updated.Add(new PackEntry
                {
                    Name = entry.Name,
                    Offset = offset,
                    Size = (ulong)replaced.Length,
                    Md5 = MD5.HashData(replaced),
                    Flags = entry.Flags,
                });
            }
            else
            {
                // Stream untouched entries in 64KB chunks without large RAM allocations.
                src.Position = (long)(srcFileBase + entry.Offset);
                ulong remaining = entry.Size;
                while (remaining > 0)
                {
                    int toRead = (int)Math.Min((ulong)copyBuf.Length, remaining);
                    int read = src.Read(copyBuf, 0, toRead);
                    if (read <= 0)
                        throw new EndOfStreamException($"Unexpected EOF copying '{entry.Name}'");
                    dst.Write(copyBuf, 0, read);
                    remaining -= (ulong)read;
                }
                updated.Add(new PackEntry
                {
                    Name = entry.Name,
                    Offset = offset,
                    Size = entry.Size,
                    Md5 = entry.Md5,
                    Flags = entry.Flags,
                });
            }
        }

        WriteV3DirectoryAndFinalize(dst, updated);
    }

    private static void WriteV3HeaderPlaceholder(FileStream dst, uint fmtVersion, uint flags, byte[] rawHeader, out ulong newFileBase)
    {
        byte[] header = new byte[40];
        if (fmtVersion == 3)
        {
            Buffer.BlockCopy(rawHeader, 0, header, 0, 40);
        }
        else
        {
            header[0] = (byte)'G'; header[1] = (byte)'D'; header[2] = (byte)'P'; header[3] = (byte)'C';
            BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(4, 4), 3u);
            Buffer.BlockCopy(rawHeader, 8, header, 8, 12); // Godot major/minor/patch
            BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(20, 4), flags | 2u);
        }

        newFileBase = 48; // 16-byte aligned after 40-byte header
        BinaryPrimitives.WriteUInt64LittleEndian(header.AsSpan(24, 8), newFileBase);
        dst.Write(header);
        dst.Write(new byte[newFileBase - 40]);
    }

    private static void Align16(FileStream dst, ulong fileBase)
    {
        long rel = dst.Position - (long)fileBase;
        int pad = (int)((16 - (rel % 16)) % 16);
        if (pad > 0)
            dst.Write(new byte[pad]);
    }

    private static void WriteV3DirectoryAndFinalize(FileStream dst, List<PackEntry> entries)
    {
        ulong newIndexOffset = (ulong)dst.Position;
        using (var bw = new BinaryWriter(dst, Encoding.UTF8, leaveOpen: true))
        {
            bw.Write((uint)entries.Count);
            foreach (PackEntry entry in entries)
            {
                byte[] nameBytes = Encoding.UTF8.GetBytes(entry.Name);
                int pad = (4 - (nameBytes.Length % 4)) % 4;
                bw.Write((uint)(nameBytes.Length + pad));
                bw.Write(nameBytes);
                if (pad > 0) bw.Write(new byte[pad]);
                bw.Write(entry.Offset);
                bw.Write(entry.Size);
                bw.Write(entry.Md5);
                bw.Write(entry.Flags);
            }
        }

        dst.Position = 32;
        Span<byte> idxBytes = stackalloc byte[8];
        BinaryPrimitives.WriteUInt64LittleEndian(idxBytes, newIndexOffset);
        dst.Write(idxBytes);
    }

    private static bool TryInspectCtexHeader(ReadOnlySpan<byte> data, out uint dataFormat, out uint imageFormat, out int width, out int height)
    {
        dataFormat = 0;
        imageFormat = 0;
        width = 0;
        height = 0;
        if (data.Length < 52)
            return false;
        if (data[0] != (byte)'G' || data[1] != (byte)'S' || data[2] != (byte)'T' || data[3] != (byte)'2')
            return false;

        width = (int)BinaryPrimitives.ReadUInt32LittleEndian(data[8..12]);
        height = (int)BinaryPrimitives.ReadUInt32LittleEndian(data[12..16]);
        dataFormat = BinaryPrimitives.ReadUInt32LittleEndian(data[36..40]);
        imageFormat = BinaryPrimitives.ReadUInt32LittleEndian(data[48..52]);
        return width > 0 && height > 0 && width <= 8192 && height <= 8192;
    }

    internal static byte[]? TryTranscodeBcCtex(byte[] original, uint imgFormat, int width, int height)
    {
        int bw = (width + 3) / 4;
        int bh = (height + 3) / 4;
        int blockSize = imgFormat is FormatDxt1 or FormatRgtcR ? 8 : 16;
        int needed = bw * bh * blockSize;
        if (original.Length < 52 + needed)
            return null;

        bool isHdr = imgFormat is FormatBptcRgbf or FormatBptcRgbfu;
        uint targetFormat = isHdr ? FormatRgbah : FormatRgba8;
        int bytesPerPixel = isHdr ? 8 : 4;

        byte[] decoded = new byte[width * height * bytesPerPixel];
        ReadOnlySpan<byte> src = original.AsSpan(52, needed);
        for (int by = 0; by < bh; by++)
        {
            for (int bx = 0; bx < bw; bx++)
            {
                ReadOnlySpan<byte> block = src.Slice((by * bw + bx) * blockSize, blockSize);
                switch (imgFormat)
                {
                    case FormatDxt1: DecodeBc1Block(block, decoded, width, height, bx * 4, by * 4); break;
                    case FormatDxt3: DecodeBc2Block(block, decoded, width, height, bx * 4, by * 4); break;
                    case FormatDxt5: DecodeBc3Block(block, decoded, width, height, bx * 4, by * 4); break;
                    case FormatRgtcR: DecodeBc4Block(block, decoded, width, height, bx * 4, by * 4); break;
                    case FormatRgtcRg: DecodeBc5Block(block, decoded, width, height, bx * 4, by * 4); break;
                    case FormatDxt5RaAsRg: DecodeDxt5RaAsRgBlock(block, decoded, width, height, bx * 4, by * 4); break;
                    case FormatBptcRgba: BptcDecoder.DecodeBc7Block(block, decoded, width, height, bx * 4, by * 4); break;
                    case FormatBptcRgbf: BptcDecoder.DecodeBc6hBlock(block, isSigned: true, decoded, width, height, bx * 4, by * 4); break;
                    case FormatBptcRgbfu: BptcDecoder.DecodeBc6hBlock(block, isSigned: false, decoded, width, height, bx * 4, by * 4); break;
                    default: return null;
                }
            }
        }

        // Emit valid GST2 v1 DATA_FORMAT_IMAGE with targetFormat (RGBA8 or RGBAH) and 0 mipmaps (base level only).
        byte[] output = new byte[52 + decoded.Length];
        Buffer.BlockCopy(original, 0, output, 0, 52);
        // Clear mipmap flag bit (0x01000000) in flags if set, keep other metadata bits.
        uint ctexFlags = BinaryPrimitives.ReadUInt32LittleEndian(output.AsSpan(16, 4));
        ctexFlags &= ~0x01000000u;
        BinaryPrimitives.WriteUInt32LittleEndian(output.AsSpan(16, 4), ctexFlags);
        BinaryPrimitives.WriteUInt32LittleEndian(output.AsSpan(36, 4), DataFormatImage);
        BinaryPrimitives.WriteUInt16LittleEndian(output.AsSpan(40, 2), (ushort)width);
        BinaryPrimitives.WriteUInt16LittleEndian(output.AsSpan(42, 2), (ushort)height);
        BinaryPrimitives.WriteUInt32LittleEndian(output.AsSpan(44, 4), 0u); // mipmaps = 0
        BinaryPrimitives.WriteUInt32LittleEndian(output.AsSpan(48, 4), targetFormat);
        Buffer.BlockCopy(decoded, 0, output, 52, decoded.Length);
        return output;
    }

    private static void DecodeRgb565(ushort c, out byte r, out byte g, out byte b)
    {
        r = (byte)(((c >> 11) & 31) * 255 / 31);
        g = (byte)(((c >> 5) & 63) * 255 / 63);
        b = (byte)((c & 31) * 255 / 31);
    }

    private static void DecodeBc1Block(ReadOnlySpan<byte> block, byte[] rgba, int width, int height, int ox, int oy)
    {
        ushort c0 = BinaryPrimitives.ReadUInt16LittleEndian(block[0..2]);
        ushort c1 = BinaryPrimitives.ReadUInt16LittleEndian(block[2..4]);
        uint bits = BinaryPrimitives.ReadUInt32LittleEndian(block[4..8]);
        Span<byte> pal = stackalloc byte[16];
        DecodeRgb565(c0, out pal[0], out pal[1], out pal[2]); pal[3] = 255;
        DecodeRgb565(c1, out pal[4], out pal[5], out pal[6]); pal[7] = 255;
        if (c0 > c1)
        {
            pal[8] = (byte)((2 * pal[0] + pal[4]) / 3);
            pal[9] = (byte)((2 * pal[1] + pal[5]) / 3);
            pal[10] = (byte)((2 * pal[2] + pal[6]) / 3);
            pal[11] = 255;
            pal[12] = (byte)((pal[0] + 2 * pal[4]) / 3);
            pal[13] = (byte)((pal[1] + 2 * pal[5]) / 3);
            pal[14] = (byte)((pal[2] + 2 * pal[6]) / 3);
            pal[15] = 255;
        }
        else
        {
            pal[8] = (byte)((pal[0] + pal[4]) / 2);
            pal[9] = (byte)((pal[1] + pal[5]) / 2);
            pal[10] = (byte)((pal[2] + pal[6]) / 2);
            pal[11] = 255;
            pal[12] = pal[13] = pal[14] = pal[15] = 0;
        }

        for (int py = 0; py < 4; py++)
        {
            int y = oy + py;
            if (y >= height) continue;
            for (int px = 0; px < 4; px++)
            {
                int x = ox + px;
                int code = (int)((bits >> (2 * (py * 4 + px))) & 3);
                if (x >= width) continue;
                int dst = (y * width + x) * 4;
                rgba[dst] = pal[code * 4];
                rgba[dst + 1] = pal[code * 4 + 1];
                rgba[dst + 2] = pal[code * 4 + 2];
                rgba[dst + 3] = pal[code * 4 + 3];
            }
        }
    }

    private static void DecodeBc2Block(ReadOnlySpan<byte> block, byte[] rgba, int width, int height, int ox, int oy)
    {
        DecodeBc1ColorOnly(block[8..16], rgba, width, height, ox, oy);
        ulong alphaBits = BinaryPrimitives.ReadUInt64LittleEndian(block[0..8]);
        for (int py = 0; py < 4; py++)
        {
            int y = oy + py;
            if (y >= height) continue;
            for (int px = 0; px < 4; px++)
            {
                int x = ox + px;
                if (x >= width) continue;
                int a4 = (int)((alphaBits >> (4 * (py * 4 + px))) & 0xF);
                rgba[(y * width + x) * 4 + 3] = (byte)(a4 * 17);
            }
        }
    }

    private static void DecodeBc3Block(ReadOnlySpan<byte> block, byte[] rgba, int width, int height, int ox, int oy)
    {
        DecodeBc1ColorOnly(block[8..16], rgba, width, height, ox, oy);
        Span<byte> alphas = stackalloc byte[16];
        DecodeBc4Channel(block[0..8], alphas);
        for (int py = 0; py < 4; py++)
        {
            int y = oy + py;
            if (y >= height) continue;
            for (int px = 0; px < 4; px++)
            {
                int x = ox + px;
                if (x >= width) continue;
                rgba[(y * width + x) * 4 + 3] = alphas[py * 4 + px];
            }
        }
    }

    /// <summary>
    /// Godot FORMAT_DXT5_RA_AS_RG (34): DXT5nm normal-map swizzle storing X in Alpha and Y in Green.
    /// Decodes to RG (R=Alpha, G=Green, B=0, A=255) matching Godot's software unpack.
    /// </summary>
    private static void DecodeDxt5RaAsRgBlock(ReadOnlySpan<byte> block, byte[] rgba, int width, int height, int ox, int oy)
    {
        DecodeBc3Block(block, rgba, width, height, ox, oy);
        for (int py = 0; py < 4; py++)
        {
            int y = oy + py;
            if (y >= height) continue;
            for (int px = 0; px < 4; px++)
            {
                int x = ox + px;
                if (x >= width) continue;
                int dst = (y * width + x) * 4;
                byte a = rgba[dst + 3];
                byte g = rgba[dst + 1];
                rgba[dst] = a;
                rgba[dst + 1] = g;
                rgba[dst + 2] = 0;
                rgba[dst + 3] = 255;
            }
        }
    }

    private static void DecodeBc4Block(ReadOnlySpan<byte> block, byte[] rgba, int width, int height, int ox, int oy)
    {
        Span<byte> r = stackalloc byte[16];
        DecodeBc4Channel(block, r);
        for (int py = 0; py < 4; py++)
        {
            int y = oy + py;
            if (y >= height) continue;
            for (int px = 0; px < 4; px++)
            {
                int x = ox + px;
                if (x >= width) continue;
                int dst = (y * width + x) * 4;
                byte v = r[py * 4 + px];
                rgba[dst] = v;
                rgba[dst + 1] = v;
                rgba[dst + 2] = v;
                rgba[dst + 3] = 255;
            }
        }
    }

    private static void DecodeBc5Block(ReadOnlySpan<byte> block, byte[] rgba, int width, int height, int ox, int oy)
    {
        Span<byte> r = stackalloc byte[16];
        Span<byte> g = stackalloc byte[16];
        DecodeBc4Channel(block[0..8], r);
        DecodeBc4Channel(block[8..16], g);
        for (int py = 0; py < 4; py++)
        {
            int y = oy + py;
            if (y >= height) continue;
            for (int px = 0; px < 4; px++)
            {
                int x = ox + px;
                if (x >= width) continue;
                int dst = (y * width + x) * 4;
                rgba[dst] = r[py * 4 + px];
                rgba[dst + 1] = g[py * 4 + px];
                rgba[dst + 2] = 0;
                rgba[dst + 3] = 255;
            }
        }
    }

    private static void DecodeBc1ColorOnly(ReadOnlySpan<byte> block, byte[] rgba, int width, int height, int ox, int oy)
    {
        ushort c0 = BinaryPrimitives.ReadUInt16LittleEndian(block[0..2]);
        ushort c1 = BinaryPrimitives.ReadUInt16LittleEndian(block[2..4]);
        uint bits = BinaryPrimitives.ReadUInt32LittleEndian(block[4..8]);
        Span<byte> pal = stackalloc byte[12];
        DecodeRgb565(c0, out pal[0], out pal[1], out pal[2]);
        DecodeRgb565(c1, out pal[3], out pal[4], out pal[5]);
        pal[6] = (byte)((2 * pal[0] + pal[3]) / 3);
        pal[7] = (byte)((2 * pal[1] + pal[4]) / 3);
        pal[8] = (byte)((2 * pal[2] + pal[5]) / 3);
        pal[9] = (byte)((pal[0] + 2 * pal[3]) / 3);
        pal[10] = (byte)((pal[1] + 2 * pal[4]) / 3);
        pal[11] = (byte)((pal[2] + 2 * pal[5]) / 3);

        for (int py = 0; py < 4; py++)
        {
            int y = oy + py;
            if (y >= height) continue;
            for (int px = 0; px < 4; px++)
            {
                int x = ox + px;
                if (x >= width) continue;
                int code = (int)((bits >> (2 * (py * 4 + px))) & 3);
                int dst = (y * width + x) * 4;
                rgba[dst] = pal[code * 3];
                rgba[dst + 1] = pal[code * 3 + 1];
                rgba[dst + 2] = pal[code * 3 + 2];
                rgba[dst + 3] = 255;
            }
        }
    }

    private static void DecodeBc4Channel(ReadOnlySpan<byte> block, Span<byte> output)
    {
        Span<byte> pal = stackalloc byte[8];
        byte a0 = block[0];
        byte a1 = block[1];
        pal[0] = a0;
        pal[1] = a1;
        if (a0 > a1)
        {
            for (int i = 1; i <= 6; i++)
                pal[i + 1] = (byte)(((7 - i) * a0 + i * a1) / 7);
        }
        else
        {
            for (int i = 1; i <= 4; i++)
                pal[i + 1] = (byte)(((5 - i) * a0 + i * a1) / 5);
            pal[6] = 0;
            pal[7] = 255;
        }

        ulong bits = (ulong)block[2]
            | ((ulong)block[3] << 8)
            | ((ulong)block[4] << 16)
            | ((ulong)block[5] << 24)
            | ((ulong)block[6] << 32)
            | ((ulong)block[7] << 40);
        for (int i = 0; i < 16; i++)
            output[i] = pal[(int)((bits >> (3 * i)) & 7)];
    }

    private static string Sanitize(string input)
    {
        var sb = new StringBuilder(input.Length);
        foreach (char c in input)
            sb.Append(char.IsLetterOrDigit(c) || c is '-' or '_' or '.' ? c : '_');
        return sb.Length == 0 ? "mod" : sb.ToString();
    }
}
