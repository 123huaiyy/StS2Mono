using System.Buffers.Binary;

namespace StS2Mono.GameFixes;

/// <summary>
/// Full software decoders for PC-only BPTC textures (BC7 RGBA8 and BC6H signed/unsigned HDR -> RGBAH)
/// based on the Khronos Data Format Specification so PC-exported Godot 4 .ctex assets render cleanly
/// on Apple iOS Metal GPUs (which do not support BC1-BC7 hardware decompression).
/// </summary>
internal static class BptcDecoder
{
    private static readonly byte[] Weights2 = [0, 21, 43, 64];
    private static readonly byte[] Weights3 = [0, 9, 18, 27, 37, 46, 55, 64];
    private static readonly byte[] Weights4 = [0, 4, 9, 13, 17, 21, 26, 30, 34, 38, 43, 47, 51, 55, 60, 64];

    // Official Khronos BC7/BC6H 2-subset partition table (64 partitions, 16 texels each; 1 bit per texel)
    private static readonly ushort[] Partition2 =
    [
        0xCCCC, 0x8888, 0xEEEE, 0xECC8, 0xC880, 0xFEEC, 0xFEC8, 0xEC80,
        0xC800, 0xFFEC, 0xFE80, 0xE800, 0xFFE8, 0xFF00, 0xFFF0, 0xF000,
        0xF710, 0x008E, 0x7100, 0x08CE, 0x008C, 0x7310, 0x3100, 0x8CCE,
        0x088C, 0x3110, 0x6666, 0x366C, 0x17E8, 0x0FF0, 0x718E, 0x399C,
        0xAAAA, 0xF0F0, 0x5A5A, 0x33CC, 0x3C3C, 0x55AA, 0x9696, 0xA55A,
        0x73CE, 0x13C8, 0x324C, 0x3BDC, 0x6996, 0xC33C, 0x9966, 0x0660,
        0x0272, 0x04E4, 0x4E40, 0x2720, 0xC936, 0x936C, 0x39C6, 0x639C,
        0x9336, 0x9CC6, 0x817E, 0xE718, 0xCCF0, 0x0FCC, 0x7744, 0xEE22,
    ];

    // Anchor index for subset 1 in 2-subset partitions (64 entries)
    private static readonly byte[] Anchor2 =
    [
        15, 15, 15, 15, 15, 15, 15, 15,
        15, 15, 15, 15, 15, 15, 15, 15,
        15,  2,  8,  2,  2,  8,  8, 15,
         2,  8,  2,  2,  8,  8,  2,  2,
        15, 15,  6,  8,  2,  8, 15, 15,
         2,  8,  2,  2,  2, 15, 15,  6,
         6,  2,  6,  8, 15, 15,  2,  2,
        15, 15, 15, 15, 15,  2,  2, 15,
    ];

    // Official Khronos BC7 3-subset partition table (64 partitions, 2 bits per texel packed into uint32)
    private static readonly uint[] Partition3 =
    [
        0xAA685050u, 0x6A5A5040u, 0x5A5A4200u, 0x5450A0A8u, 0xA5A50000u, 0xA0A05050u, 0x5555A0A0u, 0x5A5A5050u,
        0xAA550000u, 0xAA555500u, 0xAAAA5500u, 0x90909090u, 0x94949494u, 0xA4A4A4A4u, 0xA9A59450u, 0x2A0A4250u,
        0xA5945040u, 0x0A425054u, 0xA5A5A500u, 0x55A0A0A0u, 0xA8A85454u, 0x6A6A4040u, 0xA4A45000u, 0x1A1A0500u,
        0x0050A4A4u, 0xAAA59090u, 0x14696914u, 0x69691400u, 0xA08585A0u, 0xAA821414u, 0x50A4A450u, 0x6A5A0200u,
        0xA9A58000u, 0x5090A0A8u, 0xA8A09050u, 0x24242424u, 0x00AA5500u, 0x24924924u, 0x24499224u, 0x50A50A50u,
        0x500AA550u, 0xAAAA4444u, 0x66660000u, 0xA5A0A5A0u, 0x50A050A0u, 0x69286928u, 0x44AAAA44u, 0x66666600u,
        0xAA444444u, 0x54A854A8u, 0x95809580u, 0x96969600u, 0xA85454A8u, 0x80959580u, 0xAA141414u, 0x96960000u,
        0xAAAA1414u, 0xA05050A0u, 0xA0A5A5A0u, 0x96000000u, 0x40804080u, 0xA9A8A9A8u, 0xAAAAAA44u, 0x2A4A5254u,
    ];

    // Anchor indices for subsets 1 and 2 in 3-subset partitions (64 entries each)
    private static readonly byte[] Anchor3A =
    [
         3,  3, 15, 15,  8,  3, 15, 15,
         8,  8,  6,  6,  6,  5,  3,  3,
         3,  3,  8, 15,  3,  3,  6, 10,
         5,  8,  8,  6,  8,  5, 15, 15,
         8, 15,  3,  5,  6, 10,  8, 15,
        15,  3, 15,  5, 15, 15, 15, 15,
         3, 15,  5,  5,  5,  8,  5, 10,
         5, 10,  8, 13, 15, 12,  3,  3,
    ];

    private static readonly byte[] Anchor3B =
    [
        15,  8,  8,  3, 15, 15,  3,  8,
        15, 15, 15, 15, 15, 15, 15,  8,
        15,  8, 15,  3, 15,  8, 15,  8,
         3, 15,  6, 10, 15, 15, 10,  8,
        15,  3, 15, 10, 10,  8,  9, 10,
         6, 15,  8, 15,  3,  6,  6,  8,
        15,  3, 15, 15, 15, 15, 15, 15,
        15, 15, 15, 15,  3, 15, 15,  8,
    ];

    // BC7 mode descriptors
    private readonly record struct Bc7ModeInfo(
        int Subsets,
        int PartitionBits,
        int RotationBits,
        int IndexSelectionBits,
        int ColorBits,
        int AlphaBits,
        int EndpointPBits,
        int SharedPBits,
        int IndexBits,
        int Index2Bits);

    private static readonly Bc7ModeInfo[] Bc7Modes =
    [
        new(3, 4, 0, 0, 4, 0, 1, 0, 3, 0), // Mode 0
        new(2, 6, 0, 0, 6, 0, 0, 1, 3, 0), // Mode 1
        new(3, 6, 0, 0, 5, 0, 0, 0, 2, 0), // Mode 2
        new(2, 6, 0, 0, 7, 0, 1, 0, 2, 0), // Mode 3
        new(1, 0, 2, 1, 5, 6, 0, 0, 2, 3), // Mode 4
        new(1, 0, 2, 0, 7, 8, 0, 0, 2, 2), // Mode 5
        new(1, 0, 0, 0, 7, 7, 1, 0, 4, 0), // Mode 6
        new(2, 6, 0, 0, 5, 5, 1, 0, 2, 0), // Mode 7
    ];

    private ref struct BitReader
    {
        private readonly ulong lo;
        private readonly ulong hi;
        public int Pos;

        public BitReader(ReadOnlySpan<byte> block)
        {
            lo = BinaryPrimitives.ReadUInt64LittleEndian(block[0..8]);
            hi = BinaryPrimitives.ReadUInt64LittleEndian(block[8..16]);
            Pos = 0;
        }

        public int Read(int count)
        {
            if (count <= 0)
                return 0;
            int val = ReadAt(Pos, count);
            Pos += count;
            return val;
        }

        public int ReadAt(int bitOffset, int count)
        {
            if (count <= 0)
                return 0;
            ulong mask = (1UL << count) - 1UL;
            if (bitOffset + count <= 64)
                return (int)((lo >> bitOffset) & mask);
            if (bitOffset >= 64)
                return (int)((hi >> (bitOffset - 64)) & mask);
            int loBits = 64 - bitOffset;
            ulong combined = (lo >> bitOffset) | (hi << loBits);
            return (int)(combined & mask);
        }

        public int ReadReversedAt(int bitOffset, int count)
        {
            int v = ReadAt(bitOffset, count);
            int r = 0;
            for (int i = 0; i < count; i++)
                r = (r << 1) | ((v >> i) & 1);
            return r;
        }
    }

    public static void DecodeBc7Block(ReadOnlySpan<byte> block, byte[] rgba, int width, int height, int ox, int oy)
    {
        byte b0 = block[0];
        if (b0 == 0)
        {
            // Reserved/invalid BC7 mode -> transparent black per spec.
            FillBlockRgba(rgba, width, height, ox, oy, 0, 0, 0, 0);
            return;
        }

        int mode = 0;
        while (((b0 >> mode) & 1) == 0)
            mode++;

        Bc7ModeInfo info = Bc7Modes[mode];
        var reader = new BitReader(block) { Pos = mode + 1 };

        int partition = reader.Read(info.PartitionBits);
        int rotation = reader.Read(info.RotationBits);
        int indexSel = reader.Read(info.IndexSelectionBits);

        int numEndpoints = info.Subsets * 2;
        Span<int> r = stackalloc int[6];
        Span<int> g = stackalloc int[6];
        Span<int> b = stackalloc int[6];
        Span<int> a = stackalloc int[6];

        for (int i = 0; i < numEndpoints; i++) r[i] = reader.Read(info.ColorBits);
        for (int i = 0; i < numEndpoints; i++) g[i] = reader.Read(info.ColorBits);
        for (int i = 0; i < numEndpoints; i++) b[i] = reader.Read(info.ColorBits);
        if (info.AlphaBits > 0)
        {
            for (int i = 0; i < numEndpoints; i++) a[i] = reader.Read(info.AlphaBits);
        }
        else
        {
            for (int i = 0; i < numEndpoints; i++) a[i] = 255;
        }

        int colorPrec = info.ColorBits;
        int alphaPrec = info.AlphaBits;
        if (info.EndpointPBits > 0)
        {
            colorPrec++;
            if (info.AlphaBits > 0) alphaPrec++;
            for (int i = 0; i < numEndpoints; i++)
            {
                int p = reader.Read(1);
                r[i] = (r[i] << 1) | p;
                g[i] = (g[i] << 1) | p;
                b[i] = (b[i] << 1) | p;
                if (info.AlphaBits > 0)
                    a[i] = (a[i] << 1) | p;
            }
        }
        else if (info.SharedPBits > 0)
        {
            colorPrec++;
            if (info.AlphaBits > 0) alphaPrec++;
            for (int s = 0; s < info.Subsets; s++)
            {
                int p = reader.Read(1);
                int e0 = s * 2;
                int e1 = e0 + 1;
                r[e0] = (r[e0] << 1) | p; r[e1] = (r[e1] << 1) | p;
                g[e0] = (g[e0] << 1) | p; g[e1] = (g[e1] << 1) | p;
                b[e0] = (b[e0] << 1) | p; b[e1] = (b[e1] << 1) | p;
                if (info.AlphaBits > 0)
                {
                    a[e0] = (a[e0] << 1) | p; a[e1] = (a[e1] << 1) | p;
                }
            }
        }

        // Unquantize endpoints to 8-bit by bit-replication
        for (int i = 0; i < numEndpoints; i++)
        {
            r[i] = UnquantizeBc7(r[i], colorPrec);
            g[i] = UnquantizeBc7(g[i], colorPrec);
            b[i] = UnquantizeBc7(b[i], colorPrec);
            if (info.AlphaBits > 0)
                a[i] = UnquantizeBc7(a[i], alphaPrec);
        }

        Span<int> idx1 = stackalloc int[16];
        Span<int> idx2 = stackalloc int[16];

        for (int i = 0; i < 16; i++)
        {
            bool isAnchor = i == 0
                || (info.Subsets == 2 && i == Anchor2[partition])
                || (info.Subsets == 3 && (i == Anchor3A[partition] || i == Anchor3B[partition]));
            idx1[i] = reader.Read(isAnchor ? info.IndexBits - 1 : info.IndexBits);
        }

        if (info.Index2Bits > 0)
        {
            for (int i = 0; i < 16; i++)
            {
                idx2[i] = reader.Read(i == 0 ? info.Index2Bits - 1 : info.Index2Bits);
            }
        }

        ReadOnlySpan<byte> w1 = GetWeightTable(info.IndexBits);
        ReadOnlySpan<byte> w2 = info.Index2Bits > 0 ? GetWeightTable(info.Index2Bits) : w1;

        for (int py = 0; py < 4; py++)
        {
            int y = oy + py;
            if (y >= height) continue;
            for (int px = 0; px < 4; px++)
            {
                int x = ox + px;
                if (x >= width) continue;

                int i = py * 4 + px;
                int subset = info.Subsets switch
                {
                    1 => 0,
                    2 => (Partition2[partition] >> i) & 1,
                    _ => (int)((Partition3[partition] >> (2 * i)) & 3u),
                };

                int e0 = subset * 2;
                int e1 = e0 + 1;

                int cw, aw;
                if (info.Index2Bits == 0)
                {
                    cw = w1[idx1[i]];
                    aw = cw;
                }
                else if (indexSel == 0)
                {
                    cw = w1[idx1[i]];
                    aw = w2[idx2[i]];
                }
                else
                {
                    cw = w2[idx2[i]];
                    aw = w1[idx1[i]];
                }

                byte cr = (byte)(((64 - cw) * r[e0] + cw * r[e1] + 32) >> 6);
                byte cg = (byte)(((64 - cw) * g[e0] + cw * g[e1] + 32) >> 6);
                byte cb = (byte)(((64 - cw) * b[e0] + cw * b[e1] + 32) >> 6);
                byte ca = (byte)(((64 - aw) * a[e0] + aw * a[e1] + 32) >> 6);

                switch (rotation)
                {
                    case 1: (ca, cr) = (cr, ca); break;
                    case 2: (ca, cg) = (cg, ca); break;
                    case 3: (ca, cb) = (cb, ca); break;
                }

                int dst = (y * width + x) * 4;
                rgba[dst] = cr;
                rgba[dst + 1] = cg;
                rgba[dst + 2] = cb;
                rgba[dst + 3] = ca;
            }
        }
    }

    private static int UnquantizeBc7(int v, int prec) =>
        prec >= 8 ? v : (v << (8 - prec)) | (v >> (2 * prec - 8));

    private static ReadOnlySpan<byte> GetWeightTable(int bits) => bits switch
    {
        2 => Weights2,
        3 => Weights3,
        _ => Weights4,
    };

    private static void FillBlockRgba(byte[] rgba, int width, int height, int ox, int oy, byte r, byte g, byte b, byte a)
    {
        for (int py = 0; py < 4; py++)
        {
            int y = oy + py;
            if (y >= height) continue;
            for (int px = 0; px < 4; px++)
            {
                int x = ox + px;
                if (x >= width) continue;
                int dst = (y * width + x) * 4;
                rgba[dst] = r; rgba[dst + 1] = g; rgba[dst + 2] = b; rgba[dst + 3] = a;
            }
        }
    }

    // -------------------------------------------------------------------------
    // BC6H (FORMAT_BPTC_RGBF signed / FORMAT_BPTC_RGBFU unsigned) -> RGBAH (8 bytes/pixel)
    // Exact Khronos / D3D11 BC6H specification (all 14 modes).
    // -------------------------------------------------------------------------
    public static void DecodeBc6hBlock(ReadOnlySpan<byte> block, bool isSigned, byte[] rgbah, int width, int height, int ox, int oy)
    {
        var r = new BitReader(block);
        int mode2 = r.ReadAt(0, 2);
        int mode5 = r.ReadAt(0, 5);

        int subsets;
        int epBits;
        bool transformed;
        int dR = 0, dG = 0, dB = 0;
        int partition = 0;
        Span<int> er = stackalloc int[4];
        Span<int> eg = stackalloc int[4];
        Span<int> eb = stackalloc int[4];
        int dataStart;

        // Decode endpoints per official Khronos BC6H mode bit layout table
        if (mode2 == 0)
        {
            // Mode 1 (2-bit mode 00): 2 subsets, 10-bit base, 5/5/5 deltas, transformed
            subsets = 2; epBits = 10; transformed = true; dR = dG = dB = 5;
            eg[2] = r.ReadAt(2, 1) << 4;
            eb[2] = r.ReadAt(3, 1) << 4;
            eb[3] = r.ReadAt(4, 1) << 4;
            er[0] = r.ReadAt(5, 10);
            eg[0] = r.ReadAt(15, 10);
            eb[0] = r.ReadAt(25, 10);
            er[1] = r.ReadAt(35, 5);
            eg[3] |= r.ReadAt(40, 1) << 4;
            eg[2] |= r.ReadAt(41, 4);
            eg[1] = r.ReadAt(45, 5);
            eb[3] |= r.ReadAt(50, 1);
            eg[3] |= r.ReadAt(51, 4);
            eb[1] = r.ReadAt(55, 5);
            eb[3] |= r.ReadAt(60, 1) << 1;
            eb[2] |= r.ReadAt(61, 4);
            er[2] = r.ReadAt(65, 5);
            eb[3] |= r.ReadAt(70, 1) << 2;
            er[3] = r.ReadAt(71, 5);
            eb[3] |= r.ReadAt(76, 1) << 3;
            partition = r.ReadAt(77, 5);
            dataStart = 82;
        }
        else if (mode2 == 1)
        {
            // Mode 2 (2-bit mode 01): 2 subsets, 7-bit base, 6/6/6 deltas, transformed
            subsets = 2; epBits = 7; transformed = true; dR = dG = dB = 6;
            eg[2] = r.ReadAt(2, 1) << 5;
            eg[3] = (r.ReadAt(3, 1) << 4) | (r.ReadAt(4, 1) << 5);
            er[0] = r.ReadAt(5, 7);
            eb[3] = r.ReadAt(12, 1) | (r.ReadAt(13, 1) << 1);
            eb[2] = r.ReadAt(14, 1) << 4;
            eg[0] = r.ReadAt(15, 7);
            eb[2] |= r.ReadAt(22, 1) << 5;
            eb[3] |= r.ReadAt(23, 1) << 2;
            eg[2] |= r.ReadAt(24, 1) << 4;
            eb[0] = r.ReadAt(25, 7);
            eb[3] |= (r.ReadAt(32, 1) << 3) | (r.ReadAt(33, 1) << 5) | (r.ReadAt(34, 1) << 4);
            er[1] = r.ReadAt(35, 6);
            eg[2] |= r.ReadAt(41, 4);
            eg[1] = r.ReadAt(45, 6);
            eg[3] |= r.ReadAt(51, 4);
            eb[1] = r.ReadAt(55, 6);
            eb[2] |= r.ReadAt(61, 4);
            er[2] = r.ReadAt(65, 6);
            er[3] = r.ReadAt(71, 6);
            partition = r.ReadAt(77, 5);
            dataStart = 82;
        }
        else
        {
            switch (mode5)
            {
                case 2: // Mode 3 (00010): 2 subsets, 11-bit base, 5/4/4 deltas
                    subsets = 2; epBits = 11; transformed = true; dR = 5; dG = 4; dB = 4;
                    er[0] = r.ReadAt(5, 10);
                    eg[0] = r.ReadAt(15, 10);
                    eb[0] = r.ReadAt(25, 10);
                    er[1] = r.ReadAt(35, 5);
                    er[0] |= r.ReadAt(40, 1) << 10;
                    eg[2] = r.ReadAt(41, 4);
                    eg[1] = r.ReadAt(45, 4);
                    eg[0] |= r.ReadAt(49, 1) << 10;
                    eb[3] = r.ReadAt(50, 1);
                    eg[3] = r.ReadAt(51, 4);
                    eb[1] = r.ReadAt(55, 4);
                    eb[0] |= r.ReadAt(59, 1) << 10;
                    eb[3] |= r.ReadAt(60, 1) << 1;
                    eb[2] = r.ReadAt(61, 4);
                    er[2] = r.ReadAt(65, 5);
                    eb[3] |= r.ReadAt(70, 1) << 2;
                    er[3] = r.ReadAt(71, 5);
                    eb[3] |= r.ReadAt(76, 1) << 3;
                    partition = r.ReadAt(77, 5);
                    dataStart = 82;
                    break;
                case 6: // Mode 4 (00110): 2 subsets, 11-bit base, 4/5/4 deltas
                    subsets = 2; epBits = 11; transformed = true; dR = 4; dG = 5; dB = 4;
                    er[0] = r.ReadAt(5, 10);
                    eg[0] = r.ReadAt(15, 10);
                    eb[0] = r.ReadAt(25, 10);
                    er[1] = r.ReadAt(35, 4);
                    er[0] |= r.ReadAt(39, 1) << 10;
                    eg[3] = r.ReadAt(40, 1) << 4;
                    eg[2] = r.ReadAt(41, 4);
                    eg[1] = r.ReadAt(45, 5);
                    eg[0] |= r.ReadAt(50, 1) << 10;
                    eg[3] |= r.ReadAt(51, 4);
                    eb[1] = r.ReadAt(55, 4);
                    eb[0] |= r.ReadAt(59, 1) << 10;
                    eb[3] = r.ReadAt(60, 1) << 1;
                    eb[2] = r.ReadAt(61, 4);
                    er[2] = r.ReadAt(65, 4);
                    eb[3] |= r.ReadAt(69, 1);
                    eb[3] |= r.ReadAt(70, 1) << 2;
                    er[3] = r.ReadAt(71, 4);
                    eg[2] |= r.ReadAt(75, 1) << 4;
                    eb[3] |= r.ReadAt(76, 1) << 3;
                    partition = r.ReadAt(77, 5);
                    dataStart = 82;
                    break;
                case 10: // Mode 5 (01010): 2 subsets, 11-bit base, 4/4/5 deltas
                    subsets = 2; epBits = 11; transformed = true; dR = 4; dG = 4; dB = 5;
                    er[0] = r.ReadAt(5, 10);
                    eg[0] = r.ReadAt(15, 10);
                    eb[0] = r.ReadAt(25, 10);
                    er[1] = r.ReadAt(35, 4);
                    er[0] |= r.ReadAt(39, 1) << 10;
                    eb[2] = r.ReadAt(40, 1) << 4;
                    eg[2] = r.ReadAt(41, 4);
                    eg[1] = r.ReadAt(45, 4);
                    eg[0] |= r.ReadAt(49, 1) << 10;
                    eb[3] = r.ReadAt(50, 1);
                    eg[3] = r.ReadAt(51, 4);
                    eb[1] = r.ReadAt(55, 5);
                    eb[0] |= r.ReadAt(60, 1) << 10;
                    eb[2] |= r.ReadAt(61, 4);
                    er[2] = r.ReadAt(65, 4);
                    eb[3] |= r.ReadAt(69, 1) << 1;
                    eb[3] |= r.ReadAt(70, 1) << 2;
                    er[3] = r.ReadAt(71, 4);
                    eb[3] |= r.ReadAt(75, 1) << 4;
                    eb[3] |= r.ReadAt(76, 1) << 3;
                    partition = r.ReadAt(77, 5);
                    dataStart = 82;
                    break;
                case 14: // Mode 6 (01110): 2 subsets, 9-bit base, 5/5/5 deltas
                    subsets = 2; epBits = 9; transformed = true; dR = dG = dB = 5;
                    er[0] = r.ReadAt(5, 9);
                    eb[2] = r.ReadAt(14, 1) << 4;
                    eg[0] = r.ReadAt(15, 9);
                    eg[2] = r.ReadAt(24, 1) << 4;
                    eb[0] = r.ReadAt(25, 9);
                    eb[3] = r.ReadAt(34, 1) << 4;
                    er[1] = r.ReadAt(35, 5);
                    eg[3] = r.ReadAt(40, 1) << 4;
                    eg[2] |= r.ReadAt(41, 4);
                    eg[1] = r.ReadAt(45, 5);
                    eb[3] |= r.ReadAt(50, 1);
                    eg[3] |= r.ReadAt(51, 4);
                    eb[1] = r.ReadAt(55, 5);
                    eb[3] |= r.ReadAt(60, 1) << 1;
                    eb[2] |= r.ReadAt(61, 4);
                    er[2] = r.ReadAt(65, 5);
                    eb[3] |= r.ReadAt(70, 1) << 2;
                    er[3] = r.ReadAt(71, 5);
                    eb[3] |= r.ReadAt(76, 1) << 3;
                    partition = r.ReadAt(77, 5);
                    dataStart = 82;
                    break;
                case 18: // Mode 7 (10010): 2 subsets, 8-bit base, 6/5/5 deltas
                    subsets = 2; epBits = 8; transformed = true; dR = 6; dG = 5; dB = 5;
                    er[0] = r.ReadAt(5, 8);
                    eg[3] = r.ReadAt(13, 1) << 4;
                    eb[2] = r.ReadAt(14, 1) << 4;
                    eg[0] = r.ReadAt(15, 8);
                    eb[3] = r.ReadAt(23, 1) << 2;
                    eg[2] = r.ReadAt(24, 1) << 4;
                    eb[0] = r.ReadAt(25, 8);
                    eb[3] |= r.ReadAt(33, 1) << 3;
                    eb[3] |= r.ReadAt(34, 1) << 4;
                    er[1] = r.ReadAt(35, 6);
                    eg[2] |= r.ReadAt(41, 4);
                    eg[1] = r.ReadAt(45, 5);
                    eb[3] |= r.ReadAt(50, 1);
                    eg[3] |= r.ReadAt(51, 4);
                    eb[1] = r.ReadAt(55, 5);
                    eb[3] |= r.ReadAt(60, 1) << 1;
                    eb[2] |= r.ReadAt(61, 4);
                    er[2] = r.ReadAt(65, 6);
                    er[3] = r.ReadAt(71, 6);
                    partition = r.ReadAt(77, 5);
                    dataStart = 82;
                    break;
                case 22: // Mode 8 (10110): 2 subsets, 8-bit base, 5/6/5 deltas
                    subsets = 2; epBits = 8; transformed = true; dR = 5; dG = 6; dB = 5;
                    er[0] = r.ReadAt(5, 8);
                    eb[3] = r.ReadAt(13, 1);
                    eb[2] = r.ReadAt(14, 1) << 4;
                    eg[0] = r.ReadAt(15, 8);
                    eg[2] = (r.ReadAt(23, 1) << 5) | (r.ReadAt(24, 1) << 4);
                    eb[0] = r.ReadAt(25, 8);
                    eg[3] = r.ReadAt(33, 1) << 5;
                    eb[3] |= r.ReadAt(34, 1) << 4;
                    er[1] = r.ReadAt(35, 5);
                    eg[3] |= r.ReadAt(40, 1) << 4;
                    eg[2] |= r.ReadAt(41, 4);
                    eg[1] = r.ReadAt(45, 6);
                    eg[3] |= r.ReadAt(51, 4);
                    eb[1] = r.ReadAt(55, 5);
                    eb[3] |= r.ReadAt(60, 1) << 1;
                    eb[2] |= r.ReadAt(61, 4);
                    er[2] = r.ReadAt(65, 5);
                    eb[3] |= r.ReadAt(70, 1) << 2;
                    er[3] = r.ReadAt(71, 5);
                    eb[3] |= r.ReadAt(76, 1) << 3;
                    partition = r.ReadAt(77, 5);
                    dataStart = 82;
                    break;
                case 26: // Mode 9 (11010): 2 subsets, 8-bit base, 5/5/6 deltas
                    subsets = 2; epBits = 8; transformed = true; dR = 5; dG = 5; dB = 6;
                    er[0] = r.ReadAt(5, 8);
                    eb[3] = r.ReadAt(13, 1) << 1;
                    eb[2] = r.ReadAt(14, 1) << 4;
                    eg[0] = r.ReadAt(15, 8);
                    eb[2] |= r.ReadAt(23, 1) << 5;
                    eg[2] = r.ReadAt(24, 1) << 4;
                    eb[0] = r.ReadAt(25, 8);
                    eb[3] |= (r.ReadAt(33, 1) << 5) | (r.ReadAt(34, 1) << 4);
                    er[1] = r.ReadAt(35, 5);
                    eg[3] = r.ReadAt(40, 1) << 4;
                    eg[2] |= r.ReadAt(41, 4);
                    eg[1] = r.ReadAt(45, 5);
                    eb[3] |= r.ReadAt(50, 1);
                    eg[3] |= r.ReadAt(51, 4);
                    eb[1] = r.ReadAt(55, 6);
                    eb[2] |= r.ReadAt(61, 4);
                    er[2] = r.ReadAt(65, 5);
                    eb[3] |= r.ReadAt(70, 1) << 2;
                    er[3] = r.ReadAt(71, 5);
                    eb[3] |= r.ReadAt(76, 1) << 3;
                    partition = r.ReadAt(77, 5);
                    dataStart = 82;
                    break;
                case 30: // Mode 10 (11110): 2 subsets, 6-bit direct (untransformed)
                    subsets = 2; epBits = 6; transformed = false;
                    er[0] = r.ReadAt(5, 6);
                    eg[3] = r.ReadAt(11, 1) << 4;
                    eb[3] = (r.ReadAt(12, 1)) | (r.ReadAt(13, 1) << 1);
                    eb[2] = r.ReadAt(14, 1) << 4;
                    eg[0] = r.ReadAt(15, 6);
                    eg[2] = (r.ReadAt(21, 1) << 5) | (r.ReadAt(24, 1) << 4);
                    eb[2] |= r.ReadAt(22, 1) << 5;
                    eb[3] |= r.ReadAt(23, 1) << 2;
                    eb[0] = r.ReadAt(25, 6);
                    eg[3] |= r.ReadAt(31, 1) << 5;
                    eb[3] |= (r.ReadAt(32, 1) << 3) | (r.ReadAt(33, 1) << 5) | (r.ReadAt(34, 1) << 4);
                    er[1] = r.ReadAt(35, 6);
                    eg[2] |= r.ReadAt(41, 4);
                    eg[1] = r.ReadAt(45, 6);
                    eg[3] |= r.ReadAt(51, 4);
                    eb[1] = r.ReadAt(55, 6);
                    eb[2] |= r.ReadAt(61, 4);
                    er[2] = r.ReadAt(65, 6);
                    er[3] = r.ReadAt(71, 6);
                    partition = r.ReadAt(77, 5);
                    dataStart = 82;
                    break;
                case 3: // Mode 11 (00011): 1 subset, 10-bit direct (untransformed)
                    subsets = 1; epBits = 10; transformed = false;
                    er[0] = r.ReadAt(5, 10);
                    eg[0] = r.ReadAt(15, 10);
                    eb[0] = r.ReadAt(25, 10);
                    er[1] = r.ReadAt(35, 10);
                    eg[1] = r.ReadAt(45, 10);
                    eb[1] = r.ReadAt(55, 10);
                    dataStart = 65;
                    break;
                case 7: // Mode 12 (00111): 1 subset, 11-bit base, 9/9/9 deltas
                    subsets = 1; epBits = 11; transformed = true; dR = dG = dB = 9;
                    er[0] = r.ReadAt(5, 10);
                    eg[0] = r.ReadAt(15, 10);
                    eb[0] = r.ReadAt(25, 10);
                    er[1] = r.ReadAt(35, 9);
                    er[0] |= r.ReadAt(44, 1) << 10;
                    eg[1] = r.ReadAt(45, 9);
                    eg[0] |= r.ReadAt(54, 1) << 10;
                    eb[1] = r.ReadAt(55, 9);
                    eb[0] |= r.ReadAt(64, 1) << 10;
                    dataStart = 65;
                    break;
                case 11: // Mode 13 (01011): 1 subset, 12-bit base, 8/8/8 deltas
                    subsets = 1; epBits = 12; transformed = true; dR = dG = dB = 8;
                    er[0] = r.ReadAt(5, 10);
                    eg[0] = r.ReadAt(15, 10);
                    eb[0] = r.ReadAt(25, 10);
                    er[1] = r.ReadAt(35, 8);
                    er[0] |= r.ReadReversedAt(43, 2) << 10;
                    eg[1] = r.ReadAt(45, 8);
                    eg[0] |= r.ReadReversedAt(53, 2) << 10;
                    eb[1] = r.ReadAt(55, 8);
                    eb[0] |= r.ReadReversedAt(63, 2) << 10;
                    dataStart = 65;
                    break;
                case 15: // Mode 14 (01111): 1 subset, 16-bit base, 4/4/4 deltas
                    subsets = 1; epBits = 16; transformed = true; dR = dG = dB = 4;
                    er[0] = r.ReadAt(5, 10);
                    eg[0] = r.ReadAt(15, 10);
                    eb[0] = r.ReadAt(25, 10);
                    er[1] = r.ReadAt(35, 4);
                    er[0] |= r.ReadReversedAt(39, 6) << 10;
                    eg[1] = r.ReadAt(45, 4);
                    eg[0] |= r.ReadReversedAt(49, 6) << 10;
                    eb[1] = r.ReadAt(55, 4);
                    eb[0] |= r.ReadReversedAt(59, 6) << 10;
                    dataStart = 65;
                    break;
                default:
                    // Reserved BC6H mode -> opaque black HDR (0, 0, 0, 1.0h)
                    FillBlockRgbah(rgbah, width, height, ox, oy, 0, 0, 0, 0x3C00);
                    return;
            }
        }

        int epCount = subsets * 2;
        if (isSigned)
        {
            er[0] = SignExtend(er[0], epBits);
            eg[0] = SignExtend(eg[0], epBits);
            eb[0] = SignExtend(eb[0], epBits);
            if (!transformed)
            {
                for (int i = 1; i < epCount; i++)
                {
                    er[i] = SignExtend(er[i], epBits);
                    eg[i] = SignExtend(eg[i], epBits);
                    eb[i] = SignExtend(eb[i], epBits);
                }
            }
        }

        if (transformed)
        {
            int epMask = (1 << epBits) - 1;
            for (int i = 1; i < epCount; i++)
            {
                int dr = SignExtend(er[i], dR);
                int dg = SignExtend(eg[i], dG);
                int db = SignExtend(eb[i], dB);
                er[i] = (er[0] + dr) & epMask;
                eg[i] = (eg[0] + dg) & epMask;
                eb[i] = (eb[0] + db) & epMask;
                if (isSigned)
                {
                    er[i] = SignExtend(er[i], epBits);
                    eg[i] = SignExtend(eg[i], epBits);
                    eb[i] = SignExtend(eb[i], epBits);
                }
            }
        }

        for (int i = 0; i < epCount; i++)
        {
            er[i] = UnquantizeBc6h(er[i], epBits, isSigned);
            eg[i] = UnquantizeBc6h(eg[i], epBits, isSigned);
            eb[i] = UnquantizeBc6h(eb[i], epBits, isSigned);
        }

        int idxBits = subsets == 1 ? 4 : 3;
        ReadOnlySpan<byte> weights = subsets == 1 ? Weights4 : Weights3;
        r.Pos = dataStart;

        for (int py = 0; py < 4; py++)
        {
            int y = oy + py;
            for (int px = 0; px < 4; px++)
            {
                int i = py * 4 + px;
                bool isAnchor = i == 0 || (subsets == 2 && i == Anchor2[partition]);
                int idx = r.Read(isAnchor ? idxBits - 1 : idxBits);

                int x = ox + px;
                if (y >= height || x >= width)
                    continue;

                int subset = subsets == 1 ? 0 : ((Partition2[partition] >> i) & 1);
                int e0 = subset * 2;
                int e1 = e0 + 1;
                int w = weights[idx];

                ushort hr = FinishUnquantizeBc6h(((64 - w) * er[e0] + w * er[e1] + 32) >> 6, isSigned);
                ushort hg = FinishUnquantizeBc6h(((64 - w) * eg[e0] + w * eg[e1] + 32) >> 6, isSigned);
                ushort hb = FinishUnquantizeBc6h(((64 - w) * eb[e0] + w * eb[e1] + 32) >> 6, isSigned);

                int dst = (y * width + x) * 8;
                BinaryPrimitives.WriteUInt16LittleEndian(rgbah.AsSpan(dst, 2), hr);
                BinaryPrimitives.WriteUInt16LittleEndian(rgbah.AsSpan(dst + 2, 2), hg);
                BinaryPrimitives.WriteUInt16LittleEndian(rgbah.AsSpan(dst + 4, 2), hb);
                BinaryPrimitives.WriteUInt16LittleEndian(rgbah.AsSpan(dst + 6, 2), 0x3C00); // 1.0h
            }
        }
    }

    private static int SignExtend(int val, int bits)
    {
        int shift = 32 - bits;
        return (val << shift) >> shift;
    }

    private static int UnquantizeBc6h(int comp, int bitsPerComp, bool isSigned)
    {
        if (!isSigned)
        {
            if (bitsPerComp >= 15) return comp;
            if (comp == 0) return 0;
            if (comp == ((1 << bitsPerComp) - 1)) return 0xFFFF;
            return ((comp << 16) + 0x8000) >> bitsPerComp;
        }
        else
        {
            if (bitsPerComp >= 16) return comp;
            bool neg = false;
            if (comp < 0)
            {
                neg = true;
                comp = -comp;
            }
            int unq;
            if (comp == 0) unq = 0;
            else if (comp >= ((1 << (bitsPerComp - 1)) - 1)) unq = 0x7FFF;
            else unq = ((comp << 15) + 0x4000) >> (bitsPerComp - 1);
            return neg ? -unq : unq;
        }
    }

    private static ushort FinishUnquantizeBc6h(int comp, bool isSigned)
    {
        if (!isSigned)
        {
            int v = (comp * 31) >> 6;
            return (ushort)Math.Clamp(v, 0, 0x7BFF); // clamp below Inf
        }
        else
        {
            int v = comp < 0 ? -((-comp * 31) >> 5) : (comp * 31) >> 5;
            if (v < 0)
            {
                int mag = Math.Min(-v, 0x7BFF);
                return (ushort)(0x8000 | mag);
            }
            return (ushort)Math.Min(v, 0x7BFF);
        }
    }

    private static void FillBlockRgbah(byte[] rgbah, int width, int height, int ox, int oy, ushort r, ushort g, ushort b, ushort a)
    {
        for (int py = 0; py < 4; py++)
        {
            int y = oy + py;
            if (y >= height) continue;
            for (int px = 0; px < 4; px++)
            {
                int x = ox + px;
                if (x >= width) continue;
                int dst = (y * width + x) * 8;
                BinaryPrimitives.WriteUInt16LittleEndian(rgbah.AsSpan(dst, 2), r);
                BinaryPrimitives.WriteUInt16LittleEndian(rgbah.AsSpan(dst + 2, 2), g);
                BinaryPrimitives.WriteUInt16LittleEndian(rgbah.AsSpan(dst + 4, 2), b);
                BinaryPrimitives.WriteUInt16LittleEndian(rgbah.AsSpan(dst + 6, 2), a);
            }
        }
    }
}
