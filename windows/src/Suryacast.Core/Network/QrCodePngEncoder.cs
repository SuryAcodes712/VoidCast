using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Text;

namespace Suryacast.Core.Network
{
    /// <summary>
    /// Self-contained ISO/IEC 18004 QR Code (Byte mode, ECC Level M, Versions 1-12)
    /// and PNG encoder with zero external package dependencies.
    /// </summary>
    internal static class QrCodePngEncoder
    {
        private readonly record struct VersionSpec(
            int Version,
            int EcCodewordsPerBlock,
            int Group1Blocks,
            int Group1DataCodewords,
            int Group2Blocks,
            int Group2DataCodewords,
            int[] AlignmentCoords)
        {
            public int TotalDataCodewords => Group1Blocks * Group1DataCodewords + Group2Blocks * Group2DataCodewords;
            public int TotalBlocks => Group1Blocks + Group2Blocks;
        }

        // ISO/IEC 18004 Table 9 (ECC Level M) & Table E.1 (alignment pattern coordinates) for Versions 1..12
        private static readonly VersionSpec[] VersionsM =
        {
            new(1,  10, 1, 16, 0, 0,  Array.Empty<int>()),
            new(2,  16, 1, 28, 0, 0,  new[] { 6, 18 }),
            new(3,  26, 1, 44, 0, 0,  new[] { 6, 22 }),
            new(4,  18, 2, 32, 0, 0,  new[] { 6, 26 }),
            new(5,  24, 2, 43, 0, 0,  new[] { 6, 30 }),
            new(6,  16, 4, 27, 0, 0,  new[] { 6, 34 }),
            new(7,  18, 4, 31, 0, 0,  new[] { 6, 22, 38 }),
            new(8,  22, 2, 38, 2, 39, new[] { 6, 24, 42 }),
            new(9,  22, 3, 36, 2, 37, new[] { 6, 26, 46 }),
            new(10, 26, 4, 43, 1, 44, new[] { 6, 28, 50 }),
            new(11, 30, 1, 50, 4, 51, new[] { 6, 30, 54 }),
            new(12, 22, 6, 36, 2, 37, new[] { 6, 32, 58 }),
        };

        private static readonly byte[] GfExp = new byte[512];
        private static readonly byte[] GfLog = new byte[256];

        static QrCodePngEncoder()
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
            {
                GfExp[i] = GfExp[i - 255];
            }
        }

        public static byte[] EncodeTextToPng(string text, int pixelsPerModule = 8, int quietZoneModules = 4)
        {
            if (string.IsNullOrEmpty(text))
                throw new ArgumentException("QR text payload cannot be null or empty.", nameof(text));
            if (pixelsPerModule <= 0)
                throw new ArgumentOutOfRangeException(nameof(pixelsPerModule));
            if (quietZoneModules < 0)
                throw new ArgumentOutOfRangeException(nameof(quietZoneModules));

            bool[,] matrix = EncodeMatrix(text);
            return RenderPng(matrix, pixelsPerModule, quietZoneModules);
        }

        internal static bool[,] EncodeMatrix(string text)
        {
            byte[] utf8 = Encoding.UTF8.GetBytes(text);
            VersionSpec spec = SelectVersion(utf8.Length);

            byte[] dataCodewords = BuildDataCodewords(utf8, spec);
            byte[] allCodewords = AddErrorCorrectionAndInterleave(dataCodewords, spec);

            int size = spec.Version * 4 + 17;
            bool[,] modules = new bool[size, size];
            bool[,] isFunction = new bool[size, size];

            DrawFunctionPatterns(modules, isFunction, spec);
            DrawCodewords(modules, isFunction, allCodewords);

            int bestMask = 0;
            int bestPenalty = int.MaxValue;
            for (int mask = 0; mask < 8; mask++)
            {
                ApplyMask(modules, isFunction, mask);
                DrawFormatBits(modules, isFunction, mask);
                int penalty = ComputePenaltyScore(modules);
                if (penalty < bestPenalty)
                {
                    bestPenalty = penalty;
                    bestMask = mask;
                }
                ApplyMask(modules, isFunction, mask);
            }

            ApplyMask(modules, isFunction, bestMask);
            DrawFormatBits(modules, isFunction, bestMask);
            return modules;
        }

        private static VersionSpec SelectVersion(int byteLength)
        {
            foreach (VersionSpec spec in VersionsM)
            {
                int charCountBits = spec.Version <= 9 ? 8 : 16;
                int requiredBits = 4 + charCountBits + byteLength * 8;
                if (requiredBits <= spec.TotalDataCodewords * 8)
                    return spec;
            }

            throw new ArgumentException($"QR payload too long ({byteLength} bytes); maximum supported is 287 UTF-8 bytes.");
        }

        private static byte[] BuildDataCodewords(byte[] payload, VersionSpec spec)
        {
            var bits = new List<int>(spec.TotalDataCodewords * 8);
            void AppendBits(int value, int bitCount)
            {
                for (int i = bitCount - 1; i >= 0; i--)
                    bits.Add((value >> i) & 1);
            }

            // Mode 0100 (Byte)
            AppendBits(0b0100, 4);

            // Character count indicator
            int countBits = spec.Version <= 9 ? 8 : 16;
            AppendBits(payload.Length, countBits);

            foreach (byte b in payload)
                AppendBits(b, 8);

            int totalDataBits = spec.TotalDataCodewords * 8;
            int terminatorBits = Math.Min(4, totalDataBits - bits.Count);
            AppendBits(0, terminatorBits);

            while (bits.Count % 8 != 0)
                bits.Add(0);

            byte[] codewords = new byte[spec.TotalDataCodewords];
            int byteIdx = 0;
            for (int i = 0; i < bits.Count; i += 8)
            {
                int val = 0;
                for (int j = 0; j < 8; j++)
                    val = (val << 1) | bits[i + j];
                codewords[byteIdx++] = (byte)val;
            }

            bool toggle = true;
            while (byteIdx < codewords.Length)
            {
                codewords[byteIdx++] = toggle ? (byte)0xEC : (byte)0x11;
                toggle = !toggle;
            }

            return codewords;
        }

        private static byte[] AddErrorCorrectionAndInterleave(byte[] dataCodewords, VersionSpec spec)
        {
            byte[] divisor = ComputeReedSolomonDivisor(spec.EcCodewordsPerBlock);
            var blocks = new List<byte[]>(spec.TotalBlocks);
            var eccBlocks = new List<byte[]>(spec.TotalBlocks);

            int offset = 0;
            int maxDataLen = 0;
            for (int b = 0; b < spec.TotalBlocks; b++)
            {
                int dataLen = b < spec.Group1Blocks ? spec.Group1DataCodewords : spec.Group2DataCodewords;
                maxDataLen = Math.Max(maxDataLen, dataLen);

                byte[] block = new byte[dataLen];
                Array.Copy(dataCodewords, offset, block, 0, dataLen);
                offset += dataLen;

                blocks.Add(block);
                eccBlocks.Add(ComputeReedSolomonRemainder(block, divisor));
            }

            var result = new List<byte>(dataCodewords.Length + spec.TotalBlocks * spec.EcCodewordsPerBlock);
            for (int i = 0; i < maxDataLen; i++)
            {
                for (int b = 0; b < blocks.Count; b++)
                {
                    if (i < blocks[b].Length)
                        result.Add(blocks[b][i]);
                }
            }

            for (int i = 0; i < spec.EcCodewordsPerBlock; i++)
            {
                for (int b = 0; b < eccBlocks.Count; b++)
                {
                    result.Add(eccBlocks[b][i]);
                }
            }

            return result.ToArray();
        }

        private static byte[] ComputeReedSolomonDivisor(int degree)
        {
            byte[] poly = new byte[degree];
            poly[degree - 1] = 1;
            int root = 1;
            for (int i = 0; i < degree; i++)
            {
                for (int j = 0; j < degree; j++)
                {
                    poly[j] = GfMul(poly[j], root);
                    if (j + 1 < degree)
                        poly[j] ^= poly[j + 1];
                }
                root = GfMul(root, 0x02);
            }
            return poly;
        }

        private static byte[] ComputeReedSolomonRemainder(byte[] data, byte[] divisor)
        {
            byte[] result = new byte[divisor.Length];
            foreach (byte b in data)
            {
                byte factor = (byte)(b ^ result[0]);
                Array.Copy(result, 1, result, 0, result.Length - 1);
                result[result.Length - 1] = 0;
                for (int i = 0; i < divisor.Length; i++)
                    result[i] ^= GfMul(divisor[i], factor);
            }
            return result;
        }

        private static byte GfMul(int x, int y)
        {
            if (x == 0 || y == 0)
                return 0;
            return GfExp[GfLog[x] + GfLog[y]];
        }

        private static void DrawFunctionPatterns(bool[,] modules, bool[,] isFunction, VersionSpec spec)
        {
            int size = modules.GetLength(0);

            // Timing patterns
            for (int i = 0; i < size; i++)
            {
                bool dark = i % 2 == 0;
                SetFunctionModule(modules, isFunction, 6, i, dark);
                SetFunctionModule(modules, isFunction, i, 6, dark);
            }

            // Three finder patterns + separators
            DrawFinderPattern(modules, isFunction, 3, 3);
            DrawFinderPattern(modules, isFunction, size - 4, 3);
            DrawFinderPattern(modules, isFunction, 3, size - 4);

            // Alignment patterns
            int[] coords = spec.AlignmentCoords;
            for (int i = 0; i < coords.Length; i++)
            {
                for (int j = 0; j < coords.Length; j++)
                {
                    bool isFinderCorner =
                        (i == 0 && j == 0) ||
                        (i == 0 && j == coords.Length - 1) ||
                        (i == coords.Length - 1 && j == 0);
                    if (!isFinderCorner)
                        DrawAlignmentPattern(modules, isFunction, coords[i], coords[j]);
                }
            }

            // Reserve format info modules (drawn after mask selection)
            DrawFormatBits(modules, isFunction, 0);

            // Version info (versions >= 7)
            if (spec.Version >= 7)
                DrawVersionBits(modules, isFunction, spec.Version);
        }

        private static void DrawFinderPattern(bool[,] modules, bool[,] isFunction, int cx, int cy)
        {
            int size = modules.GetLength(0);
            for (int dy = -4; dy <= 4; dy++)
            {
                for (int dx = -4; dx <= 4; dx++)
                {
                    int x = cx + dx;
                    int y = cy + dy;
                    if (x < 0 || x >= size || y < 0 || y >= size)
                        continue;

                    int dist = Math.Max(Math.Abs(dx), Math.Abs(dy));
                    bool dark = dist != 2 && dist != 4;
                    SetFunctionModule(modules, isFunction, x, y, dark);
                }
            }
        }

        private static void DrawAlignmentPattern(bool[,] modules, bool[,] isFunction, int cx, int cy)
        {
            for (int dy = -2; dy <= 2; dy++)
            {
                for (int dx = -2; dx <= 2; dx++)
                {
                    int dist = Math.Max(Math.Abs(dx), Math.Abs(dy));
                    SetFunctionModule(modules, isFunction, cx + dx, cy + dy, dist != 1);
                }
            }
        }

        private static void DrawFormatBits(bool[,] modules, bool[,] isFunction, int mask)
        {
            int size = modules.GetLength(0);
            // ECC Level M indicator bits = 00
            int data = (0b00 << 3) | mask;
            int rem = data;
            for (int i = 0; i < 10; i++)
                rem = (rem << 1) ^ (((rem >> 9) & 1) * 0x537);
            int bits = ((data << 10) | rem) ^ 0x5412;

            for (int i = 0; i <= 5; i++)
                SetFunctionModule(modules, isFunction, 8, i, ((bits >> i) & 1) != 0);
            SetFunctionModule(modules, isFunction, 8, 7, ((bits >> 6) & 1) != 0);
            SetFunctionModule(modules, isFunction, 8, 8, ((bits >> 7) & 1) != 0);
            SetFunctionModule(modules, isFunction, 7, 8, ((bits >> 8) & 1) != 0);
            for (int i = 9; i < 15; i++)
                SetFunctionModule(modules, isFunction, 14 - i, 8, ((bits >> i) & 1) != 0);

            for (int i = 0; i < 8; i++)
                SetFunctionModule(modules, isFunction, size - 1 - i, 8, ((bits >> i) & 1) != 0);
            for (int i = 8; i < 15; i++)
                SetFunctionModule(modules, isFunction, 8, size - 15 + i, ((bits >> i) & 1) != 0);
            SetFunctionModule(modules, isFunction, 8, size - 8, true); // Fixed dark module
        }

        private static void DrawVersionBits(bool[,] modules, bool[,] isFunction, int version)
        {
            int size = modules.GetLength(0);
            int rem = version;
            for (int i = 0; i < 12; i++)
                rem = (rem << 1) ^ (((rem >> 11) & 1) * 0x1F25);
            int bits = (version << 12) | rem;

            for (int i = 0; i < 18; i++)
            {
                bool dark = ((bits >> i) & 1) != 0;
                int a = size - 11 + i % 3;
                int b = i / 3;
                SetFunctionModule(modules, isFunction, a, b, dark);
                SetFunctionModule(modules, isFunction, b, a, dark);
            }
        }

        private static void DrawCodewords(bool[,] modules, bool[,] isFunction, byte[] allCodewords)
        {
            int size = modules.GetLength(0);
            int bitIndex = 0;
            int totalBits = allCodewords.Length * 8;

            for (int right = size - 1; right >= 1; right -= 2)
            {
                if (right == 6)
                    right = 5;

                for (int vert = 0; vert < size; vert++)
                {
                    for (int j = 0; j < 2; j++)
                    {
                        int x = right - j;
                        bool upward = ((right + 1) & 2) == 0;
                        int y = upward ? size - 1 - vert : vert;

                        if (!isFunction[y, x] && bitIndex < totalBits)
                        {
                            bool dark = ((allCodewords[bitIndex >> 3] >> (7 - (bitIndex & 7))) & 1) != 0;
                            modules[y, x] = dark;
                            bitIndex++;
                        }
                    }
                }
            }
        }

        private static void ApplyMask(bool[,] modules, bool[,] isFunction, int mask)
        {
            int size = modules.GetLength(0);
            for (int y = 0; y < size; y++)
            {
                for (int x = 0; x < size; x++)
                {
                    if (isFunction[y, x])
                        continue;

                    bool invert = mask switch
                    {
                        0 => (x + y) % 2 == 0,
                        1 => y % 2 == 0,
                        2 => x % 3 == 0,
                        3 => (x + y) % 3 == 0,
                        4 => (x / 3 + y / 2) % 2 == 0,
                        5 => x * y % 2 + x * y % 3 == 0,
                        6 => (x * y % 2 + x * y % 3) % 2 == 0,
                        7 => ((x + y) % 2 + x * y % 3) % 2 == 0,
                        _ => false
                    };

                    if (invert)
                        modules[y, x] = !modules[y, x];
                }
            }
        }

        private static int ComputePenaltyScore(bool[,] modules)
        {
            int size = modules.GetLength(0);
            int penalty = 0;

            // Rule 1: 5+ consecutive same-color modules in row/col
            for (int y = 0; y < size; y++)
            {
                bool runColor = false;
                int runLen = 0;
                for (int x = 0; x < size; x++)
                {
                    if (modules[y, x] == runColor)
                    {
                        runLen++;
                        if (runLen == 5) penalty += 3;
                        else if (runLen > 5) penalty++;
                    }
                    else
                    {
                        runColor = modules[y, x];
                        runLen = 1;
                    }
                }
            }

            for (int x = 0; x < size; x++)
            {
                bool runColor = false;
                int runLen = 0;
                for (int y = 0; y < size; y++)
                {
                    if (modules[y, x] == runColor)
                    {
                        runLen++;
                        if (runLen == 5) penalty += 3;
                        else if (runLen > 5) penalty++;
                    }
                    else
                    {
                        runColor = modules[y, x];
                        runLen = 1;
                    }
                }
            }

            // Rule 2: 2x2 blocks of same color
            for (int y = 0; y < size - 1; y++)
            {
                for (int x = 0; x < size - 1; x++)
                {
                    bool c = modules[y, x];
                    if (c == modules[y, x + 1] && c == modules[y + 1, x] && c == modules[y + 1, x + 1])
                        penalty += 3;
                }
            }

            // Rule 3: Finder-like 1:1:3:1:1 patterns (approximated cleanly)
            for (int y = 0; y < size; y++)
            {
                for (int x = 0; x <= size - 7; x++)
                {
                    if (modules[y, x] && !modules[y, x + 1] && modules[y, x + 2] && modules[y, x + 3] &&
                        modules[y, x + 4] && !modules[y, x + 5] && modules[y, x + 6])
                    {
                        penalty += 40;
                    }
                }
            }

            for (int x = 0; x < size; x++)
            {
                for (int y = 0; y <= size - 7; y++)
                {
                    if (modules[y, x] && !modules[y + 1, x] && modules[y + 2, x] && modules[y + 3, x] &&
                        modules[y + 4, x] && !modules[y + 5, x] && modules[y + 6, x])
                    {
                        penalty += 40;
                    }
                }
            }

            // Rule 4: Dark/light balance
            int darkCount = 0;
            for (int y = 0; y < size; y++)
                for (int x = 0; x < size; x++)
                    if (modules[y, x]) darkCount++;

            int total = size * size;
            int k = Math.Abs(darkCount * 20 - total * 10) / total;
            penalty += k * 10;

            return penalty;
        }

        private static void SetFunctionModule(bool[,] modules, bool[,] isFunction, int x, int y, bool dark)
        {
            modules[y, x] = dark;
            isFunction[y, x] = true;
        }

        private static byte[] RenderPng(bool[,] matrix, int pixelsPerModule, int quietZoneModules)
        {
            int moduleSize = matrix.GetLength(0);
            int totalModules = moduleSize + quietZoneModules * 2;
            int imgSize = totalModules * pixelsPerModule;

            // Grayscale 8-bit PNG: 1 filter byte + imgSize pixel bytes per row
            byte[] rawScanlines = new byte[imgSize * (imgSize + 1)];
            for (int py = 0; py < imgSize; py++)
            {
                int rowOffset = py * (imgSize + 1);
                rawScanlines[rowOffset] = 0; // Filter type 0 (None)
                int my = py / pixelsPerModule - quietZoneModules;

                for (int px = 0; px < imgSize; px++)
                {
                    int mx = px / pixelsPerModule - quietZoneModules;
                    bool isDark = mx >= 0 && mx < moduleSize && my >= 0 && my < moduleSize && matrix[my, mx];
                    rawScanlines[rowOffset + 1 + px] = isDark ? (byte)0x00 : (byte)0xFF;
                }
            }

            byte[] compressedIdat;
            using (var compressedStream = new MemoryStream())
            {
                using (var zlib = new ZLibStream(compressedStream, CompressionLevel.Fastest, leaveOpen: true))
                {
                    zlib.Write(rawScanlines, 0, rawScanlines.Length);
                }
                compressedIdat = compressedStream.ToArray();
            }

            using var png = new MemoryStream();
            // PNG Signature
            png.Write(new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A });

            // IHDR
            byte[] ihdr = new byte[13];
            WriteBigEndianInt32(ihdr, 0, imgSize);
            WriteBigEndianInt32(ihdr, 4, imgSize);
            ihdr[8] = 8; // Bit depth: 8
            ihdr[9] = 0; // Color type: Grayscale
            ihdr[10] = 0; // Compression: deflate
            ihdr[11] = 0; // Filter: adaptive
            ihdr[12] = 0; // Interlace: none
            WriteChunk(png, "IHDR", ihdr);

            // IDAT
            WriteChunk(png, "IDAT", compressedIdat);

            // IEND
            WriteChunk(png, "IEND", Array.Empty<byte>());

            return png.ToArray();
        }

        private static void WriteChunk(Stream stream, string type, byte[] data)
        {
            byte[] lenBytes = new byte[4];
            WriteBigEndianInt32(lenBytes, 0, data.Length);
            stream.Write(lenBytes);

            byte[] typeBytes = Encoding.ASCII.GetBytes(type);
            stream.Write(typeBytes);
            if (data.Length > 0)
                stream.Write(data);

            uint crc = ComputeCrc32(typeBytes, data);
            byte[] crcBytes = new byte[4];
            WriteBigEndianInt32(crcBytes, 0, (int)crc);
            stream.Write(crcBytes);
        }

        private static void WriteBigEndianInt32(byte[] buffer, int offset, int value)
        {
            buffer[offset] = (byte)(value >> 24);
            buffer[offset + 1] = (byte)(value >> 16);
            buffer[offset + 2] = (byte)(value >> 8);
            buffer[offset + 3] = (byte)value;
        }

        private static uint ComputeCrc32(byte[] typeBytes, byte[] data)
        {
            uint crc = 0xFFFFFFFFu;
            crc = UpdateCrc32(crc, typeBytes);
            crc = UpdateCrc32(crc, data);
            return crc ^ 0xFFFFFFFFu;
        }

        private static uint UpdateCrc32(uint crc, byte[] bytes)
        {
            for (int i = 0; i < bytes.Length; i++)
            {
                crc ^= bytes[i];
                for (int bit = 0; bit < 8; bit++)
                {
                    crc = (crc & 1) != 0 ? (crc >> 1) ^ 0xEDB88320u : crc >> 1;
                }
            }
            return crc;
        }
    }
}
