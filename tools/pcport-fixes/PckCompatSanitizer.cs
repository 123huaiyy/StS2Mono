using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace StS2Mono.GameFixes;

public sealed class PckSanitizeResult
{
    public string LoadedPath { get; set; } = "";
    public bool WasRewritten { get; set; }
    public bool FromCache { get; set; }
    public int TranscodedTextures { get; set; }
    public List<string> Actions { get; set; } = new();
    public List<string> Warnings { get; set; } = new();
}

/// <summary>
/// Inspects Godot 4.x .pck resource packs before ProjectSettings.LoadResourcePack.
/// - Detects PC-only S3TC/RGTC (DXT1/DXT3/DXT5/BC4/BC5) .ctex textures inside the pack and transcodes
///   them into iOS-universal RGBA8 .ctex inside Documents/mods/.sts2compat_cache/.
/// - Audits .gdshader entries for desktop-only features and logs diagnostics.
/// </summary>
public static class PckCompatSanitizer
{
    public const int SanitizerVersion = 1;

    // Godot 4 Image::Format enum values (core/io/image.h)
    private const uint FormatRgba8 = 5;
    private const uint FormatDxt1 = 17;
    private const uint FormatDxt3 = 18;
    private const uint FormatDxt5 = 19;
    private const uint FormatRgtcR = 20;
    private const uint FormatRgtcRg = 21;
    private const uint FormatBptcRgba = 22;

    private const uint DataFormatImage = 0;

    private sealed class PackEntry
    {
        public required string Name { get; init; }
        public ulong Offset { get; set; }
        public ulong Size { get; set; }
        public byte[] Md5 { get; set; } = Array.Empty<byte>();
        public uint Flags { get; init; }
    }

    public static PckSanitizeResult PreparePck(string modId, string sourcePckPath, string? cacheRootOverride = null)
    {
        var result = new PckSanitizeResult { LoadedPath = sourcePckPath };
        if (string.IsNullOrWhiteSpace(sourcePckPath) || !File.Exists(sourcePckPath))
            return result;
        if (!ModControlStore.IsAutoCompatEnabled && cacheRootOverride == null)
            return result;

        try
        {
            string hash = ComputeFileHash16(sourcePckPath);
            string cacheRoot = cacheRootOverride ?? ModControlStore.CompatCacheDir;
            string safeMod = string.IsNullOrWhiteSpace(modId) ? Path.GetFileNameWithoutExtension(sourcePckPath) : modId;
            string cacheDir = Path.Combine(cacheRoot, Sanitize(safeMod), $"{hash}_pck_v{SanitizerVersion}");
            string cachedPck = Path.Combine(cacheDir, Path.GetFileName(sourcePckPath));
            string cachedMeta = cachedPck + ".compat.json";

            if (File.Exists(cachedMeta))
            {
                try
                {
                    PckSanitizeResult? saved = JsonSerializer.Deserialize<PckSanitizeResult>(File.ReadAllText(cachedMeta));
                    if (saved != null)
                    {
                        saved.LoadedPath = saved.WasRewritten && File.Exists(cachedPck) ? cachedPck : sourcePckPath;
                        saved.FromCache = true;
                        return saved;
                    }
                }
                catch
                {
                    // Re-scan if cache metadata is unreadable.
                }
            }

            using var fs = File.OpenRead(sourcePckPath);
            if (!TryReadPackHeader(fs, out uint fmtVersion, out uint flags, out ulong fileBase, out ulong indexOffset, out byte[] rawHeader, out List<PackEntry> entries))
                return result;

            // Encrypted directory or encrypted entries cannot be safely rewritten.
            if ((flags & 1u) != 0)
                return result;

            var replacements = new Dictionary<string, byte[]>(StringComparer.Ordinal);
            int bptcCount = 0;
            int shaderWarnings = 0;

            foreach (PackEntry entry in entries)
            {
                if ((entry.Flags & 1u) != 0 || entry.Size == 0 || entry.Size > 32 * 1024 * 1024)
                    continue;

                if (entry.Name.EndsWith(".ctex", StringComparison.OrdinalIgnoreCase))
                {
                    byte[] payload = ReadEntryBytes(fs, fileBase, entry);
                    if (TryInspectCtex(payload, out uint dataFormat, out uint imgFormat, out int width, out int height))
                    {
                        if (dataFormat == DataFormatImage && imgFormat is FormatDxt1 or FormatDxt3 or FormatDxt5 or FormatRgtcR or FormatRgtcRg)
                        {
                            byte[]? rgbaCtex = TryTranscodeBcCtexToRgba8(payload, imgFormat, width, height);
                            if (rgbaCtex != null)
                            {
                                replacements[entry.Name] = rgbaCtex;
                                result.TranscodedTextures++;
                            }
                        }
                        else if (dataFormat == DataFormatImage && imgFormat == FormatBptcRgba)
                        {
                            bptcCount++;
                        }
                    }
                }
                else if (entry.Name.EndsWith(".gdshader", StringComparison.OrdinalIgnoreCase) && entry.Size <= 256 * 1024)
                {
                    string shader = Encoding.UTF8.GetString(ReadEntryBytes(fs, fileBase, entry));
                    if (shader.Contains("hint_depth_texture", StringComparison.Ordinal)
                        || shader.Contains("compute", StringComparison.OrdinalIgnoreCase))
                    {
                        shaderWarnings++;
                    }
                }
            }

            if (bptcCount > 0)
                result.Warnings.Add($"资源包内含 {bptcCount} 张 PC 端 BPTC 贴图，若出现黑块请在导出时改用无损或 WebP");
            if (shaderWarnings > 0)
                result.Warnings.Add($"资源包内含 {shaderWarnings} 个桌面特化着色器，若渲染异常可在日志核对编译信息");

            Directory.CreateDirectory(cacheDir);
            if (replacements.Count > 0)
            {
                string tempPck = cachedPck + ".tmp";
                WritePatchedPack(fs, fmtVersion, flags, fileBase, rawHeader, entries, replacements, tempPck);
                File.Move(tempPck, cachedPck, overwrite: true);
                result.LoadedPath = cachedPck;
                result.WasRewritten = true;
                result.Actions.Add($"已自动将资源包内 {replacements.Count} 张 PC 端 S3TC/RGTC 压缩贴图转码为 iOS 通用 RGBA8");
            }
            else
            {
                result.LoadedPath = sourcePckPath;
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
            return result;
        }
    }

    private static bool TryReadPackHeader(
        FileStream fs,
        out uint fmtVersion,
        out uint flags,
        out ulong fileBase,
        out ulong indexOffset,
        out byte[] rawHeader,
        out List<PackEntry> entries)
    {
        fmtVersion = 0;
        flags = 0;
        fileBase = 0;
        indexOffset = 0;
        rawHeader = Array.Empty<byte>();
        entries = new List<PackEntry>();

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

        return true;
    }

    private static byte[] ReadEntryBytes(FileStream fs, ulong fileBase, PackEntry entry)
    {
        byte[] data = new byte[entry.Size];
        fs.Position = (long)(fileBase + entry.Offset);
        fs.ReadExactly(data);
        return data;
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
        // Always emit clean Godot v3 relative-base pack (supported natively by Godot 4.5.1).
        using var dst = File.Create(dstPath);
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

        const ulong newFileBase = 48; // 16-byte aligned after 40-byte header
        BinaryPrimitives.WriteUInt64LittleEndian(header.AsSpan(24, 8), newFileBase);
        dst.Write(header);
        dst.Write(new byte[newFileBase - 40]);

        var updated = new List<PackEntry>(entries.Count);
        foreach (PackEntry entry in entries)
        {
            // Align each file to 16 bytes relative to fileBase
            long rel = dst.Position - (long)newFileBase;
            int pad = (int)((16 - (rel % 16)) % 16);
            if (pad > 0)
                dst.Write(new byte[pad]);

            ulong offset = (ulong)(dst.Position - (long)newFileBase);
            byte[] data = replacements.TryGetValue(entry.Name, out byte[]? replaced)
                ? replaced
                : ReadEntryBytes(src, srcFileBase, entry);
            dst.Write(data);

            updated.Add(new PackEntry
            {
                Name = entry.Name,
                Offset = offset,
                Size = (ulong)data.Length,
                Md5 = MD5.HashData(data),
                Flags = entry.Flags,
            });
        }

        ulong newIndexOffset = (ulong)dst.Position;
        using (var bw = new BinaryWriter(dst, Encoding.UTF8, leaveOpen: true))
        {
            bw.Write((uint)updated.Count);
            foreach (PackEntry entry in updated)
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

    private static bool TryInspectCtex(byte[] data, out uint dataFormat, out uint imageFormat, out int width, out int height)
    {
        dataFormat = 0;
        imageFormat = 0;
        width = 0;
        height = 0;
        if (data.Length < 52)
            return false;
        if (data[0] != (byte)'G' || data[1] != (byte)'S' || data[2] != (byte)'T' || data[3] != (byte)'2')
            return false;

        width = (int)BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(8, 4));
        height = (int)BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(12, 4));
        dataFormat = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(36, 4));
        imageFormat = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(48, 4));
        return width > 0 && height > 0 && width <= 8192 && height <= 8192;
    }

    private static byte[]? TryTranscodeBcCtexToRgba8(byte[] original, uint imgFormat, int width, int height)
    {
        int bw = (width + 3) / 4;
        int bh = (height + 3) / 4;
        int blockSize = imgFormat is FormatDxt1 or FormatRgtcR ? 8 : 16;
        int needed = bw * bh * blockSize;
        if (original.Length < 52 + needed)
            return null;

        byte[] rgba = new byte[width * height * 4];
        ReadOnlySpan<byte> src = original.AsSpan(52, needed);
        for (int by = 0; by < bh; by++)
        {
            for (int bx = 0; bx < bw; bx++)
            {
                ReadOnlySpan<byte> block = src.Slice((by * bw + bx) * blockSize, blockSize);
                switch (imgFormat)
                {
                    case FormatDxt1: DecodeBc1Block(block, rgba, width, height, bx * 4, by * 4); break;
                    case FormatDxt3: DecodeBc2Block(block, rgba, width, height, bx * 4, by * 4); break;
                    case FormatDxt5: DecodeBc3Block(block, rgba, width, height, bx * 4, by * 4); break;
                    case FormatRgtcR: DecodeBc4Block(block, rgba, width, height, bx * 4, by * 4); break;
                    case FormatRgtcRg: DecodeBc5Block(block, rgba, width, height, bx * 4, by * 4); break;
                    default: return null;
                }
            }
        }

        // Emit valid GST2 v1 DATA_FORMAT_IMAGE with FORMAT_RGBA8 and 0 mipmaps (base level only).
        byte[] output = new byte[52 + rgba.Length];
        Buffer.BlockCopy(original, 0, output, 0, 52);
        // Clear mipmap flag bit (0x01000000) in flags if set, keep other metadata bits.
        uint flags = BinaryPrimitives.ReadUInt32LittleEndian(output.AsSpan(16, 4));
        flags &= ~0x01000000u;
        BinaryPrimitives.WriteUInt32LittleEndian(output.AsSpan(16, 4), flags);
        BinaryPrimitives.WriteUInt32LittleEndian(output.AsSpan(36, 4), DataFormatImage);
        BinaryPrimitives.WriteUInt16LittleEndian(output.AsSpan(40, 2), (ushort)width);
        BinaryPrimitives.WriteUInt16LittleEndian(output.AsSpan(42, 2), (ushort)height);
        BinaryPrimitives.WriteUInt32LittleEndian(output.AsSpan(44, 4), 0u); // mipmaps = 0
        BinaryPrimitives.WriteUInt32LittleEndian(output.AsSpan(48, 4), FormatRgba8);
        Buffer.BlockCopy(rgba, 0, output, 52, rgba.Length);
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

    private static string ComputeFileHash16(string path)
    {
        using FileStream fs = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(fs)).Substring(0, 16).ToLowerInvariant();
    }

    private static string Sanitize(string input)
    {
        var sb = new StringBuilder(input.Length);
        foreach (char c in input)
            sb.Append(char.IsLetterOrDigit(c) || c is '-' or '_' or '.' ? c : '_');
        return sb.Length == 0 ? "mod" : sb.ToString();
    }
}
