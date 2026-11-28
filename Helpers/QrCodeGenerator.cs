using System.Text;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace ShowCuePlayer.Helpers;

/// <summary>
/// Self-contained ISO/IEC 18004 QR Code generator (Byte mode, ECC Level M, Versions 1..10)
/// for offline LAN/remote sharing without external dependencies.
/// </summary>
public static class QrCodeGenerator
{
    private readonly record struct VersionSpec(
        int Version,
        int TotalDataCodewords,
        int EccPerBlock,
        int Group1Blocks,
        int Group1DataCodewords,
        int Group2Blocks,
        int Group2DataCodewords,
        int[] AlignmentCenters);

    private static readonly VersionSpec[] LevelMSpecs =
    {
        new(1,  16,  10, 1, 16, 0, 0, Array.Empty<int>()),
        new(2,  28,  16, 1, 28, 0, 0, new[] { 6, 18 }),
        new(3,  44,  26, 1, 44, 0, 0, new[] { 6, 22 }),
        new(4,  64,  18, 2, 32, 0, 0, new[] { 6, 26 }),
        new(5,  86,  24, 2, 43, 0, 0, new[] { 6, 30 }),
        new(6,  108, 16, 4, 27, 0, 0, new[] { 6, 34 }),
        new(7,  124, 18, 4, 31, 0, 0, new[] { 6, 22, 38 }),
        new(8,  154, 22, 2, 38, 2, 39, new[] { 6, 24, 42 }),
        new(9,  182, 22, 3, 36, 2, 37, new[] { 6, 26, 46 }),
        new(10, 216, 26, 4, 43, 1, 44, new[] { 6, 28, 50 }),
    };

    private static readonly byte[] GfExp = new byte[512];
    private static readonly byte[] GfLog = new byte[256];

    static QrCodeGenerator()
    {
        int x = 1;
        for (int i = 0; i < 255; i++)
        {
            GfExp[i] = (byte)x;
            GfLog[x] = (byte)i;
            x <<= 1;
            if ((x & 0x100) != 0)
                x ^= 0x11D;
        }
        for (int i = 255; i < 512; i++)
            GfExp[i] = GfExp[i - 255];
    }

    /// <summary>Encodes UTF-8 text into a square boolean QR module matrix (true = dark module).</summary>
    public static bool[,] Encode(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        var payload = Encoding.UTF8.GetBytes(text);

        var spec = SelectVersion(payload.Length);
        var dataCodewords = BuildDataCodewords(payload, spec);
        var allCodewords = BuildInterleavedCodewords(dataCodewords, spec);

        int size = 21 + 4 * (spec.Version - 1);
        var baseModules = new bool[size, size];
        var isFunction = new bool[size, size];

        DrawFunctionPatterns(baseModules, isFunction, spec);
        PlaceDataBits(baseModules, isFunction, allCodewords);

        bool[,]? bestMatrix = null;
        int bestPenalty = int.MaxValue;
        for (int mask = 0; mask < 8; mask++)
        {
            var candidate = (bool[,])baseModules.Clone();
            ApplyMask(candidate, isFunction, mask);
            DrawFormatBits(candidate, mask);
            int penalty = ComputePenalty(candidate);
            if (penalty < bestPenalty)
            {
                bestPenalty = penalty;
                bestMatrix = candidate;
            }
        }

        return bestMatrix!;
    }

    /// <summary>Renders a crisp monochrome QR BitmapSource with quiet zone ready for WPF Image binding.</summary>
    public static BitmapSource RenderBitmap(string text, int pixelsPerModule = 8, int quietZoneModules = 4)
    {
        var matrix = Encode(text);
        int modules = matrix.GetLength(0);
        int ppm = Math.Clamp(pixelsPerModule, 2, 24);
        int qz = Math.Clamp(quietZoneModules, 2, 8);
        int imgSize = (modules + qz * 2) * ppm;
        int stride = imgSize * 4;
        var pixels = new byte[stride * imgSize];

        // Fill white background (BGRA = 255)
        Array.Fill(pixels, (byte)255);

        for (int r = 0; r < modules; r++)
        {
            for (int c = 0; c < modules; c++)
            {
                if (!matrix[r, c]) continue;
                int y0 = (r + qz) * ppm;
                int x0 = (c + qz) * ppm;
                for (int dy = 0; dy < ppm; dy++)
                {
                    int rowOffset = (y0 + dy) * stride + x0 * 4;
                    for (int dx = 0; dx < ppm; dx++)
                    {
                        int p = rowOffset + dx * 4;
                        pixels[p] = 16;     // B
                        pixels[p + 1] = 18; // G
                        pixels[p + 2] = 22; // R
                        pixels[p + 3] = 255;
                    }
                }
            }
        }

        var bmp = BitmapSource.Create(imgSize, imgSize, 96, 96, PixelFormats.Bgra32, null, pixels, stride);
        bmp.Freeze();
        return bmp;
    }

    private static VersionSpec SelectVersion(int byteLength)
    {
        foreach (var spec in LevelMSpecs)
        {
            int countBits = spec.Version <= 9 ? 8 : 16;
            int headerBits = 4 + countBits;
            int capacityBits = spec.TotalDataCodewords * 8;
            if (headerBits + byteLength * 8 <= capacityBits)
                return spec;
        }
        throw new ArgumentException($"QR payload too long ({byteLength} bytes, max supported is 213 bytes).");
    }

    private static byte[] BuildDataCodewords(byte[] payload, VersionSpec spec)
    {
        var bits = new List<bool>(spec.TotalDataCodewords * 8);
        AppendBits(bits, 0b0100, 4); // Byte mode indicator
        AppendBits(bits, payload.Length, spec.Version <= 9 ? 8 : 16);
        foreach (var b in payload)
            AppendBits(bits, b, 8);

        int capacityBits = spec.TotalDataCodewords * 8;
        int terminator = Math.Min(4, capacityBits - bits.Count);
        AppendBits(bits, 0, terminator);
        while (bits.Count % 8 != 0)
            bits.Add(false);

        var bytes = new byte[spec.TotalDataCodewords];
        int byteIndex = 0;
        for (int i = 0; i < bits.Count; i += 8)
        {
            int val = 0;
            for (int b = 0; b < 8; b++)
                val = (val << 1) | (bits[i + b] ? 1 : 0);
            bytes[byteIndex++] = (byte)val;
        }

        byte pad = 0xEC;
        while (byteIndex < bytes.Length)
        {
            bytes[byteIndex++] = pad;
            pad = pad == 0xEC ? (byte)0x11 : (byte)0xEC;
        }
        return bytes;
    }

    private static byte[] BuildInterleavedCodewords(byte[] data, VersionSpec spec)
    {
        var dataBlocks = new List<byte[]>(spec.Group1Blocks + spec.Group2Blocks);
        var eccBlocks = new List<byte[]>(spec.Group1Blocks + spec.Group2Blocks);
        var generator = BuildReedSolomonGenerator(spec.EccPerBlock);

        int offset = 0;
        for (int i = 0; i < spec.Group1Blocks; i++)
        {
            var block = new byte[spec.Group1DataCodewords];
            Array.Copy(data, offset, block, 0, block.Length);
            offset += block.Length;
            dataBlocks.Add(block);
            eccBlocks.Add(ComputeReedSolomon(block, generator));
        }
        for (int i = 0; i < spec.Group2Blocks; i++)
        {
            var block = new byte[spec.Group2DataCodewords];
            Array.Copy(data, offset, block, 0, block.Length);
            offset += block.Length;
            dataBlocks.Add(block);
            eccBlocks.Add(ComputeReedSolomon(block, generator));
        }

        int maxDataLen = Math.Max(spec.Group1DataCodewords, spec.Group2DataCodewords);
        var output = new List<byte>(spec.TotalDataCodewords + (spec.Group1Blocks + spec.Group2Blocks) * spec.EccPerBlock);

        for (int i = 0; i < maxDataLen; i++)
        {
            foreach (var block in dataBlocks)
            {
                if (i < block.Length) output.Add(block[i]);
            }
        }
        for (int i = 0; i < spec.EccPerBlock; i++)
        {
            foreach (var ecc in eccBlocks)
                output.Add(ecc[i]);
        }

        return output.ToArray();
    }

    private static byte[] BuildReedSolomonGenerator(int degree)
    {
        var poly = new byte[degree + 1];
        poly[0] = 1;
        for (int i = 0; i < degree; i++)
        {
            byte root = GfExp[i];
            for (int j = i + 1; j >= 1; j--)
                poly[j] = (byte)(poly[j] ^ GfMul(poly[j - 1], root));
        }
        return poly;
    }

    private static byte[] ComputeReedSolomon(byte[] data, byte[] generator)
    {
        int eccLen = generator.Length - 1;
        var rem = new byte[eccLen];
        foreach (var b in data)
        {
            byte factor = (byte)(b ^ rem[0]);
            Array.Copy(rem, 1, rem, 0, eccLen - 1);
            rem[eccLen - 1] = 0;
            if (factor == 0) continue;
            for (int j = 0; j < eccLen; j++)
                rem[j] ^= GfMul(generator[j + 1], factor);
        }
        return rem;
    }

    private static byte GfMul(byte a, byte b)
        => (a == 0 || b == 0) ? (byte)0 : GfExp[GfLog[a] + GfLog[b]];

    private static void DrawFunctionPatterns(bool[,] modules, bool[,] isFunction, VersionSpec spec)
    {
        int size = modules.GetLength(0);

        // Timing patterns
        for (int i = 0; i < size; i++)
        {
            SetFunctionModule(modules, isFunction, 6, i, (i & 1) == 0);
            SetFunctionModule(modules, isFunction, i, 6, (i & 1) == 0);
        }

        // 3 Finder patterns + separators
        DrawFinder(modules, isFunction, 3, 3);
        DrawFinder(modules, isFunction, 3, size - 4);
        DrawFinder(modules, isFunction, size - 4, 3);

        // Alignment patterns
        var centers = spec.AlignmentCenters;
        for (int i = 0; i < centers.Length; i++)
        {
            for (int j = 0; j < centers.Length; j++)
            {
                if ((i == 0 && j == 0) ||
                    (i == 0 && j == centers.Length - 1) ||
                    (i == centers.Length - 1 && j == 0))
                    continue;
                DrawAlignment(modules, isFunction, centers[i], centers[j]);
            }
        }

        // Reserve format info areas & dark module
        for (int i = 0; i <= 8; i++)
        {
            if (i != 6)
            {
                SetFunctionModule(modules, isFunction, 8, i, false);
                SetFunctionModule(modules, isFunction, i, 8, false);
            }
        }
        for (int i = 0; i < 8; i++)
        {
            SetFunctionModule(modules, isFunction, 8, size - 1 - i, false);
            SetFunctionModule(modules, isFunction, size - 1 - i, 8, false);
        }
        SetFunctionModule(modules, isFunction, size - 8, 8, true); // Dark module

        // Version information (V >= 7)
        if (spec.Version >= 7)
        {
            int rem = spec.Version;
            for (int i = 0; i < 12; i++)
                rem = (rem << 1) ^ ((rem >> 11) * 0x1F25);
            int bits = (spec.Version << 12) | rem;
            for (int i = 0; i < 18; i++)
            {
                bool bit = ((bits >> i) & 1) != 0;
                int a = size - 11 + (i % 3);
                int b = i / 3;
                SetFunctionModule(modules, isFunction, a, b, bit);
                SetFunctionModule(modules, isFunction, b, a, bit);
            }
        }
    }

    private static void DrawFinder(bool[,] modules, bool[,] isFunction, int centerRow, int centerCol)
    {
        int size = modules.GetLength(0);
        for (int dr = -4; dr <= 4; dr++)
        {
            for (int dc = -4; dc <= 4; dc++)
            {
                int r = centerRow + dr;
                int c = centerCol + dc;
                if (r < 0 || r >= size || c < 0 || c >= size) continue;
                int dist = Math.Max(Math.Abs(dr), Math.Abs(dc));
                bool dark = dist != 2 && dist != 4;
                SetFunctionModule(modules, isFunction, r, c, dark);
            }
        }
    }

    private static void DrawAlignment(bool[,] modules, bool[,] isFunction, int centerRow, int centerCol)
    {
        for (int dr = -2; dr <= 2; dr++)
        {
            for (int dc = -2; dc <= 2; dc++)
            {
                int dist = Math.Max(Math.Abs(dr), Math.Abs(dc));
                SetFunctionModule(modules, isFunction, centerRow + dr, centerCol + dc, dist != 1);
            }
        }
    }

    private static void SetFunctionModule(bool[,] modules, bool[,] isFunction, int row, int col, bool isDark)
    {
        modules[row, col] = isDark;
        isFunction[row, col] = true;
    }

    private static void PlaceDataBits(bool[,] modules, bool[,] isFunction, byte[] codewords)
    {
        int size = modules.GetLength(0);
        int bitIdx = 0;
        int totalBits = codewords.Length * 8;
        bool upward = true;

        for (int right = size - 1; right >= 1; right -= 2)
        {
            if (right == 6) right = 5;
            for (int vert = 0; vert < size; vert++)
            {
                int row = upward ? (size - 1 - vert) : vert;
                for (int j = 0; j < 2; j++)
                {
                    int col = right - j;
                    if (isFunction[row, col]) continue;
                    bool dark = false;
                    if (bitIdx < totalBits)
                    {
                        dark = ((codewords[bitIdx >> 3] >> (7 - (bitIdx & 7))) & 1) != 0;
                        bitIdx++;
                    }
                    modules[row, col] = dark;
                }
            }
            upward = !upward;
        }
    }

    private static void ApplyMask(bool[,] modules, bool[,] isFunction, int mask)
    {
        int size = modules.GetLength(0);
        for (int r = 0; r < size; r++)
        {
            for (int c = 0; c < size; c++)
            {
                if (isFunction[r, c]) continue;
                bool invert = mask switch
                {
                    0 => (r + c) % 2 == 0,
                    1 => r % 2 == 0,
                    2 => c % 3 == 0,
                    3 => (r + c) % 3 == 0,
                    4 => (r / 2 + c / 3) % 2 == 0,
                    5 => (r * c) % 2 + (r * c) % 3 == 0,
                    6 => ((r * c) % 2 + (r * c) % 3) % 2 == 0,
                    7 => ((r + c) % 2 + (r * c) % 3) % 2 == 0,
                    _ => false
                };
                if (invert) modules[r, c] = !modules[r, c];
            }
        }
    }

    private static void DrawFormatBits(bool[,] modules, int mask)
    {
        // Error correction Level M = 0b00
        int data = (0b00 << 3) | (mask & 0x7);
        int rem = data;
        for (int i = 0; i < 10; i++)
            rem = (rem << 1) ^ ((rem >> 9) * 0x537);
        int bits = ((data << 10) | rem) ^ 0x5412;

        int size = modules.GetLength(0);
        // Copy 1: around top-left finder
        for (int i = 0; i <= 5; i++)
            modules[8, i] = ((bits >> (14 - i)) & 1) != 0;
        modules[8, 7] = ((bits >> 8) & 1) != 0;
        modules[8, 8] = ((bits >> 7) & 1) != 0;
        modules[7, 8] = ((bits >> 6) & 1) != 0;
        for (int i = 9; i < 15; i++)
            modules[14 - i, 8] = ((bits >> (14 - i)) & 1) != 0;

        // Copy 2: bottom-left & top-right
        for (int i = 0; i < 7; i++)
            modules[size - 1 - i, 8] = ((bits >> (14 - i)) & 1) != 0;
        for (int i = 0; i < 8; i++)
            modules[8, size - 8 + i] = ((bits >> (7 - i)) & 1) != 0;
    }

    private static int ComputePenalty(bool[,] m)
    {
        int size = m.GetLength(0);
        int penalty = 0;

        // Rule 1: adjacent runs >= 5
        for (int r = 0; r < size; r++)
        {
            int runRow = 1, runCol = 1;
            for (int c = 1; c < size; c++)
            {
                if (m[r, c] == m[r, c - 1]) runRow++;
                else { if (runRow >= 5) penalty += 3 + (runRow - 5); runRow = 1; }

                if (m[c, r] == m[c - 1, r]) runCol++;
                else { if (runCol >= 5) penalty += 3 + (runCol - 5); runCol = 1; }
            }
            if (runRow >= 5) penalty += 3 + (runRow - 5);
            if (runCol >= 5) penalty += 3 + (runCol - 5);
        }

        // Rule 2: 2x2 uniform blocks
        for (int r = 0; r < size - 1; r++)
        {
            for (int c = 0; c < size - 1; c++)
            {
                bool v = m[r, c];
                if (v == m[r, c + 1] && v == m[r + 1, c] && v == m[r + 1, c + 1])
                    penalty += 3;
            }
        }

        // Rule 3: dark ratio balance
        int dark = 0;
        for (int r = 0; r < size; r++)
            for (int c = 0; c < size; c++)
                if (m[r, c]) dark++;
        int total = size * size;
        int k = Math.Abs(dark * 20 - total * 10) / total;
        penalty += k * 10;

        return penalty;
    }

    private static void AppendBits(List<bool> bits, int value, int length)
    {
        for (int i = length - 1; i >= 0; i--)
            bits.Add(((value >> i) & 1) != 0);
    }
}
