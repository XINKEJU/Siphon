/*
 * QR Code generator library (C# port)
 *
 * Copyright (c) Project Nayuki. (MIT License)
 * https://www.nayuki.io/page/qr-code-generator-library
 *
 * 行为级移植自 Nayuki QR-Code-generator 的 Java 实现（QrCode.java / QrSegment.java /
 * BitBuffer.java，MIT License），按 MIT 要求保留原版权声明；本仓库整体仍为 MIT。
 * 仅做 Java → C# 的机械翻译与 API 包装，编码算法、查找表与自动选 mask 逻辑保持一致。
 */

using System.Text;

namespace Siphon.Core;

/// <summary>QR 纠错等级（按纠错能力升序排列，ordinal 语义与原实现一致）。</summary>
public enum QrEcc
{
    Low = 0,
    Medium = 1,
    Quartile = 2,
    High = 3
}

/// <summary>
/// 一个已生成的 QR Code 符号（Model 2）：不可变的明暗模块方阵。
/// 通过 <see cref="QrEncoder.Encode"/> 创建。
/// </summary>
public sealed class QrCodeMatrix
{
    internal QrCodeMatrix(int version, QrEcc ecc, int mask, bool[][] modules)
    {
        Version = version;
        Ecc = ecc;
        Mask = mask;
        Size = version * 4 + 17;
        _modules = modules;
    }

    /// <summary>QR 版本号（1–40），决定符号尺寸。</summary>
    public int Version { get; }

    /// <summary>模块边长（= version × 4 + 17，21–177）。</summary>
    public int Size { get; }

    /// <summary>使用的纠错等级。</summary>
    public QrEcc Ecc { get; }

    /// <summary>最终使用的掩模编号（0–7）。</summary>
    public int Mask { get; }

    private readonly bool[][] _modules;

    /// <summary>返回 (x, y) 处模块颜色；越界返回 false（浅色）。左上角为 (0, 0)。</summary>
    public bool GetModule(int x, int y)
        => 0 <= x && x < Size && 0 <= y && y < Size && _modules[y][x];

    /// <summary>渲染为 SVG（含 quiet zone），可直接嵌入远程控制台页面。</summary>
    public string ToSvg(int border = 4, string dark = "#000000", string light = "#ffffff")
    {
        var sb = new StringBuilder();
        var total = Size + border * 2;
        sb.Append($"<svg xmlns=\"http://www.w3.org/2000/svg\" viewBox=\"0 0 {total} {total}\" ")
          .Append("shape-rendering=\"crispEdges\" role=\"img\" aria-label=\"QR code\">")
          .Append($"<rect width=\"{total}\" height=\"{total}\" fill=\"{light}\"/>");
        for (var y = 0; y < Size; y++)
        {
            var runStart = -1;
            for (var x = 0; x <= Size; x++)
            {
                var darkModule = x < Size && GetModule(x, y);
                if (darkModule && runStart < 0)
                {
                    runStart = x;
                }
                else if (!darkModule && runStart >= 0)
                {
                    sb.Append($"<rect x=\"{runStart + border}\" y=\"{y + border}\" width=\"{x - runStart}\" height=\"1\" fill=\"{dark}\"/>");
                    runStart = -1;
                }
            }
        }

        sb.Append("</svg>");
        return sb.ToString();
    }

    /// <summary>
    /// 渲染为控制台字符画（Unicode 半块字符 + quiet zone），用于 serve/headless 模式
    /// 直接打印配对二维码。
    /// </summary>
    public string ToConsoleText(int border = 2)
    {
        var sb = new StringBuilder();
        var padded = Size + border * 2;
        bool Cell(int x, int y) => GetModule(x - border, y - border);
        for (var y = -border; y < Size + border; y += 2)
        {
            for (var x = -border; x < Size + border; x++)
            {
                var top = Cell(x, y);
                var bottom = y + 1 < Size + border ? Cell(x, y + 1) : false;
                sb.Append(top && bottom ? '█' : top ? '▀' : bottom ? '▄' : ' ');
            }

            sb.Append('\n');
        }

        return sb.ToString();
    }
}

/// <summary>
/// 零依赖 QR 生成入口：把文本（UTF-8）编码为 QR Code Model 2 符号，
/// 自动选最小版本与最优掩模；超出容量抛 <see cref="InvalidOperationException"/>。
/// </summary>
public static class QrEncoder
{
    public const int MinVersion = 1;
    public const int MaxVersion = 40;

    /// <summary>把文本编码为 QR 矩阵（自动选版本 1–40 与掩模）。</summary>
    public static QrCodeMatrix Encode(string text, QrEcc ecc = QrEcc.Medium)
        => EncodeSegments(MakeSegments(text), ecc);

    // ---- 高层编码：段构造 ----

    internal static List<QrSegment> MakeSegments(string text)
    {
        var result = new List<QrSegment>();
        if (text.Length == 0)
        {
            return result;
        }

        if (IsNumeric(text))
        {
            result.Add(MakeNumeric(text));
        }
        else if (IsAlphanumeric(text))
        {
            result.Add(MakeAlphanumeric(text));
        }
        else
        {
            result.Add(MakeBytes(Encoding.UTF8.GetBytes(text)));
        }

        return result;
    }

    private static QrSegment MakeNumeric(string digits)
    {
        var bb = new QrBitBuffer();
        for (var i = 0; i < digits.Length; )
        {
            var n = Math.Min(digits.Length - i, 3);
            bb.AppendBits(int.Parse(digits.Substring(i, n)), n * 3 + 1);
            i += n;
        }

        return new QrSegment(QrSegmentMode.Numeric, digits.Length, bb);
    }

    private static QrSegment MakeAlphanumeric(string text)
    {
        var bb = new QrBitBuffer();
        int i;
        for (i = 0; i <= text.Length - 2; i += 2)
        {
            var temp = AlphanumericCharset.IndexOf(text[i]) * 45
                       + AlphanumericCharset.IndexOf(text[i + 1]);
            bb.AppendBits(temp, 11);
        }

        if (i < text.Length)
        {
            bb.AppendBits(AlphanumericCharset.IndexOf(text[i]), 6);
        }

        return new QrSegment(QrSegmentMode.Alphanumeric, text.Length, bb);
    }

    private static QrSegment MakeBytes(byte[] data)
    {
        var bb = new QrBitBuffer();
        foreach (var b in data)
        {
            bb.AppendBits(b & 0xFF, 8);
        }

        return new QrSegment(QrSegmentMode.Byte, data.Length, bb);
    }

    private static bool IsNumeric(string text)
        => text.All(c => c is >= '0' and <= '9');

    private static bool IsAlphanumeric(string text)
        => text.All(AlphanumericCharset.Contains);

    private const string AlphanumericCharset = "0123456789ABCDEFGHIJKLMNOPQRSTUVWXYZ $%*+-./:";

    internal static QrCodeMatrix EncodeSegments(IReadOnlyList<QrSegment> segments, QrEcc ecc,
        int minVersion = MinVersion, int maxVersion = MaxVersion, int mask = -1, bool boostEcl = true)
    {
        if (!(MinVersion <= minVersion && minVersion <= maxVersion && maxVersion <= MaxVersion) ||
            mask < -1 || mask > 7)
        {
            throw new ArgumentException("Invalid value");
        }

        // 找到能容纳全部段的最小版本号
        int version;
        int dataUsedBits;
        for (version = minVersion; ; version++)
        {
            var dataCapacityBits = QrCodeBuilder.GetNumDataCodewords(version, ecc) * 8;
            dataUsedBits = GetTotalBits(segments, version);
            if (dataUsedBits != -1 && dataUsedBits <= dataCapacityBits)
            {
                break;
            }

            if (version >= maxVersion)
            {
                throw new InvalidOperationException(dataUsedBits == -1
                    ? "Segment too long"
                    : $"Data length = {dataUsedBits} bits, Max capacity = {dataCapacityBits} bits");
            }
        }

        // 在不增加版本号的前提下尽量提高纠错等级
        foreach (QrEcc newEcl in Enum.GetValues(typeof(QrEcc)))
        {
            if (boostEcl && dataUsedBits <= QrCodeBuilder.GetNumDataCodewords(version, newEcl) * 8)
            {
                ecc = newEcl;
            }
        }

        // 拼接全部段
        var bb = new QrBitBuffer();
        foreach (var segment in segments)
        {
            bb.AppendBits(segment.Mode.ModeBits(), 4);
            bb.AppendBits(segment.NumChars, segment.Mode.NumCharCountBits(version));
            bb.AppendData(segment.Data);
        }

        // 终止符 + 补齐到字节
        var capacityBits = QrCodeBuilder.GetNumDataCodewords(version, ecc) * 8;
        bb.AppendBits(0, Math.Min(4, capacityBits - bb.BitLength));
        bb.AppendBits(0, (8 - bb.BitLength % 8) % 8);

        // 交替填充字节
        for (var padByte = 0xEC; bb.BitLength < capacityBits; padByte ^= 0xEC ^ 0x11)
        {
            bb.AppendBits(padByte, 8);
        }

        var dataCodewords = new byte[bb.BitLength / 8];
        for (var i = 0; i < bb.BitLength; i++)
        {
            dataCodewords[i >> 3] |= (byte)(bb.GetBit(i) ? 1 << (7 - (i & 7)) : 0);
        }

        return QrCodeBuilder.Build(version, ecc, dataCodewords, mask);
    }

    private static int GetTotalBits(IReadOnlyList<QrSegment> segments, int version)
    {
        long result = 0;
        foreach (var segment in segments)
        {
            var ccbits = segment.Mode.NumCharCountBits(version);
            if (segment.NumChars >= (1 << ccbits))
            {
                return -1;
            }

            result += 4L + ccbits + segment.Data.BitLength;
            if (result > int.MaxValue)
            {
                return -1;
            }
        }

        return (int)result;
    }
}

/// <summary>段编码模式（modeBits 与字符计数位宽来自 ISO/IEC 18004）。</summary>
internal enum QrSegmentMode
{
    Numeric = 0x1,
    Alphanumeric = 0x2,
    Byte = 0x4,
    Kanji = 0x8,
    Eci = 0x7
}

internal static class QrSegmentModeExtensions
{
    public static int ModeBits(this QrSegmentMode mode) => mode switch
    {
        QrSegmentMode.Numeric => 0x1,
        QrSegmentMode.Alphanumeric => 0x2,
        QrSegmentMode.Byte => 0x4,
        QrSegmentMode.Kanji => 0x8,
        QrSegmentMode.Eci => 0x7,
        _ => throw new ArgumentOutOfRangeException(nameof(mode))
    };

    public static int NumCharCountBits(this QrSegmentMode mode, int version)
    {
        var index = (version + 7) / 17;
        return mode switch
        {
            QrSegmentMode.Numeric => new[] { 10, 12, 14 }[index],
            QrSegmentMode.Alphanumeric => new[] { 9, 11, 13 }[index],
            QrSegmentMode.Byte => new[] { 8, 16, 16 }[index],
            QrSegmentMode.Kanji => new[] { 8, 10, 12 }[index],
            QrSegmentMode.Eci => 0,
            _ => throw new ArgumentOutOfRangeException(nameof(mode))
        };
    }
}

/// <summary>一个 QR 数据段：模式 + 字符数 + 已编码的比特流。</summary>
internal sealed class QrSegment
{
    public QrSegment(QrSegmentMode mode, int numChars, QrBitBuffer data)
    {
        Mode = mode;
        NumChars = numChars;
        Data = data.Clone();
    }

    public QrSegmentMode Mode { get; }

    public int NumChars { get; }

    public QrBitBuffer Data { get; }
}

/// <summary>可增长比特缓冲（原 BitBuffer 的 C# 版）。</summary>
internal sealed class QrBitBuffer
{
    private readonly List<bool> _bits = new();

    public int BitLength => _bits.Count;

    public bool GetBit(int index) => _bits[index];

    public QrBitBuffer Clone()
    {
        var copy = new QrBitBuffer();
        copy._bits.AddRange(_bits);
        return copy;
    }

    public void AppendBits(int value, int length)
    {
        for (var i = length - 1; i >= 0; i--)
        {
            _bits.Add(((value >> i) & 1) != 0);
        }
    }

    public void AppendData(QrBitBuffer other) => _bits.AddRange(other._bits);
}

/// <summary>QR 矩阵构造核心（原 QrCode 类实例逻辑）。</summary>
internal static class QrCodeBuilder
{
    private const int PenaltyN1 = 3;
    private const int PenaltyN2 = 3;
    private const int PenaltyN3 = 40;
    private const int PenaltyN4 = 10;

    public static QrCodeMatrix Build(int version, QrEcc ecc, byte[] dataCodewords, int mask)
    {
        if (version < QrEncoder.MinVersion || version > QrEncoder.MaxVersion)
        {
            throw new ArgumentOutOfRangeException(nameof(version), "Version value out of range");
        }

        if (mask < -1 || mask > 7)
        {
            throw new ArgumentOutOfRangeException(nameof(mask), "Mask value out of range");
        }

        var size = version * 4 + 17;
        var modules = new bool[size][];
        var isFunction = new bool[size][];
        for (var i = 0; i < size; i++)
        {
            modules[i] = new bool[size];
            isFunction[i] = new bool[size];
        }

        void SetFunctionModule(int x, int y, bool isDark)
        {
            modules[y][x] = isDark;
            isFunction[y][x] = true;
        }

        void DrawFunctionPatterns()
        {
            for (var i = 0; i < size; i++)
            {
                SetFunctionModule(6, i, i % 2 == 0);
                SetFunctionModule(i, 6, i % 2 == 0);
            }

            DrawFinderPattern(3, 3);
            DrawFinderPattern(size - 4, 3);
            DrawFinderPattern(3, size - 4);

            var alignPatPos = GetAlignmentPatternPositions(version, size);
            var numAlign = alignPatPos.Length;
            for (var i = 0; i < numAlign; i++)
            {
                for (var j = 0; j < numAlign; j++)
                {
                    if (!(i == 0 && j == 0 || i == 0 && j == numAlign - 1 || i == numAlign - 1 && j == 0))
                    {
                        DrawAlignmentPattern(alignPatPos[i], alignPatPos[j]);
                    }
                }
            }

            DrawFormatBits(ecc, size, modules, isFunction, 0);
            DrawVersion(version, size, modules, isFunction);
        }

        void DrawFinderPattern(int x, int y)
        {
            for (var dy = -4; dy <= 4; dy++)
            {
                for (var dx = -4; dx <= 4; dx++)
                {
                    var dist = Math.Max(Math.Abs(dx), Math.Abs(dy));
                    var xx = x + dx;
                    var yy = y + dy;
                    if (0 <= xx && xx < size && 0 <= yy && yy < size)
                    {
                        SetFunctionModule(xx, yy, dist != 2 && dist != 4);
                    }
                }
            }
        }

        void DrawAlignmentPattern(int x, int y)
        {
            for (var dy = -2; dy <= 2; dy++)
            {
                for (var dx = -2; dx <= 2; dx++)
                {
                    SetFunctionModule(x + dx, y + dy, Math.Max(Math.Abs(dx), Math.Abs(dy)) != 1);
                }
            }
        }

        DrawFunctionPatterns();
        var allCodewords = AddEccAndInterleave(version, ecc, dataCodewords);
        DrawCodewords(modules, isFunction, version, allCodewords);

        if (mask == -1)
        {
            var minPenalty = int.MaxValue;
            for (var i = 0; i < 8; i++)
            {
                ApplyMask(modules, isFunction, i);
                DrawFormatBits(ecc, size, modules, isFunction, i);
                var penalty = GetPenaltyScore(modules, size);
                if (penalty < minPenalty)
                {
                    mask = i;
                    minPenalty = penalty;
                }

                ApplyMask(modules, isFunction, i);
            }
        }

        ApplyMask(modules, isFunction, mask);
        DrawFormatBits(ecc, size, modules, isFunction, mask);
        return new QrCodeMatrix(version, ecc, mask, modules);
    }

    private static void DrawFormatBits(QrEcc ecc, int size, bool[][] modules, bool[][] isFunction, int msk)
    {
        var data = (int)ecc.FormatBits() << 3 | msk;
        var rem = data;
        for (var i = 0; i < 10; i++)
        {
            rem = (rem << 1) ^ ((rem >> 9) * 0x537);
        }

        var bits = (data << 10 | rem) ^ 0x5412;

        void Set(int x, int y, bool isDark)
        {
            modules[y][x] = isDark;
            isFunction[y][x] = true;
        }

        for (var i = 0; i <= 5; i++)
        {
            Set(8, i, GetBit(bits, i));
        }

        Set(8, 7, GetBit(bits, 6));
        Set(8, 8, GetBit(bits, 7));
        Set(7, 8, GetBit(bits, 8));
        for (var i = 9; i < 15; i++)
        {
            Set(14 - i, 8, GetBit(bits, i));
        }

        for (var i = 0; i < 8; i++)
        {
            Set(size - 1 - i, 8, GetBit(bits, i));
        }

        for (var i = 8; i < 15; i++)
        {
            Set(8, size - 15 + i, GetBit(bits, i));
        }

        Set(8, size - 8, true);
    }

    private static void DrawVersion(int version, int size, bool[][] modules, bool[][] isFunction)
    {
        if (version < 7)
        {
            return;
        }

        var rem = version;
        for (var i = 0; i < 12; i++)
        {
            rem = (rem << 1) ^ ((rem >> 11) * 0x1F25);
        }

        var bits = version << 12 | rem;
        for (var i = 0; i < 18; i++)
        {
            var bit = GetBit(bits, i);
            var a = size - 11 + i % 3;
            var b = i / 3;
            modules[b][a] = bit;
            isFunction[b][a] = true;
            modules[a][b] = bit;
            isFunction[a][b] = true;
        }
    }

    private static int[] GetAlignmentPatternPositions(int version, int size)
    {
        if (version == 1)
        {
            return Array.Empty<int>();
        }

        var numAlign = version / 7 + 2;
        var step = (version * 8 + numAlign * 3 + 5) / (numAlign * 4 - 4) * 2;
        var result = new int[numAlign];
        result[0] = 6;
        for (int i = result.Length - 1, pos = size - 7; i >= 1; i--, pos -= step)
        {
            result[i] = pos;
        }

        return result;
    }

    private static byte[] AddEccAndInterleave(int version, QrEcc ecc, byte[] data)
    {
        var numBlocks = NumErrorCorrectionBlocks[(int)ecc][version];
        var blockEccLen = EccCodewordsPerBlock[(int)ecc][version];
        var rawCodewords = GetNumRawDataModules(version) / 8;
        var numShortBlocks = numBlocks - rawCodewords % numBlocks;
        var shortBlockLen = rawCodewords / numBlocks;

        var blocks = new byte[numBlocks][];
        var rsDiv = ReedSolomonComputeDivisor(blockEccLen);
        for (int i = 0, k = 0; i < numBlocks; i++)
        {
            var datLen = shortBlockLen - blockEccLen + (i < numShortBlocks ? 0 : 1);
            var dat = new byte[datLen];
            Array.Copy(data, k, dat, 0, datLen);
            k += datLen;
            var block = new byte[shortBlockLen + 1];
            Array.Copy(dat, block, datLen);
            var eccBytes = ReedSolomonComputeRemainder(dat, rsDiv);
            Array.Copy(eccBytes, 0, block, block.Length - blockEccLen, eccBytes.Length);
            blocks[i] = block;
        }

        var result = new byte[rawCodewords];
        for (int i = 0, k = 0; i < blocks[0].Length; i++)
        {
            for (var j = 0; j < blocks.Length; j++)
            {
                if (i != shortBlockLen - blockEccLen || j >= numShortBlocks)
                {
                    result[k] = blocks[j][i];
                    k++;
                }
            }
        }

        return result;
    }

    private static void DrawCodewords(bool[][] modules, bool[][] isFunction, int version, byte[] data)
    {
        var size = modules.Length;
        var i = 0;
        for (var right = size - 1; right >= 1; right -= 2)
        {
            if (right == 6)
            {
                right = 5;
            }

            for (var vert = 0; vert < size; vert++)
            {
                for (var j = 0; j < 2; j++)
                {
                    var x = right - j;
                    var upward = ((right + 1) & 2) == 0;
                    var y = upward ? size - 1 - vert : vert;
                    if (!isFunction[y][x] && i < data.Length * 8)
                    {
                        modules[y][x] = GetBit(data[i >> 3], 7 - (i & 7));
                        i++;
                    }
                }
            }
        }
    }

    private static void ApplyMask(bool[][] modules, bool[][] isFunction, int msk)
    {
        var size = modules.Length;
        for (var y = 0; y < size; y++)
        {
            for (var x = 0; x < size; x++)
            {
                bool invert = msk switch
                {
                    0 => (x + y) % 2 == 0,
                    1 => y % 2 == 0,
                    2 => x % 3 == 0,
                    3 => (x + y) % 3 == 0,
                    4 => (x / 3 + y / 2) % 2 == 0,
                    5 => x * y % 2 + x * y % 3 == 0,
                    6 => (x * y % 2 + x * y % 3) % 2 == 0,
                    7 => ((x + y) % 2 + x * y % 3) % 2 == 0,
                    _ => throw new ArgumentOutOfRangeException(nameof(msk))
                };
                modules[y][x] ^= invert && !isFunction[y][x];
            }
        }
    }

    private static int GetPenaltyScore(bool[][] modules, int size)
    {
        var result = 0;

        for (var y = 0; y < size; y++)
        {
            var runColor = false;
            var runX = 0;
            var runHistory = new int[7];
            for (var x = 0; x < size; x++)
            {
                if (modules[y][x] == runColor)
                {
                    runX++;
                    if (runX == 5)
                    {
                        result += PenaltyN1;
                    }
                    else if (runX > 5)
                    {
                        result++;
                    }
                }
                else
                {
                    FinderPenaltyAddHistory(runX, runHistory, size);
                    if (!runColor)
                    {
                        result += FinderPenaltyCountPatterns(runHistory, size) * PenaltyN3;
                    }

                    runColor = modules[y][x];
                    runX = 1;
                }
            }

            result += FinderPenaltyTerminateAndCount(runColor, runX, runHistory, size) * PenaltyN3;
        }

        for (var x = 0; x < size; x++)
        {
            var runColor = false;
            var runY = 0;
            var runHistory = new int[7];
            for (var y = 0; y < size; y++)
            {
                if (modules[y][x] == runColor)
                {
                    runY++;
                    if (runY == 5)
                    {
                        result += PenaltyN1;
                    }
                    else if (runY > 5)
                    {
                        result++;
                    }
                }
                else
                {
                    FinderPenaltyAddHistory(runY, runHistory, size);
                    if (!runColor)
                    {
                        result += FinderPenaltyCountPatterns(runHistory, size) * PenaltyN3;
                    }

                    runColor = modules[y][x];
                    runY = 1;
                }
            }

            result += FinderPenaltyTerminateAndCount(runColor, runY, runHistory, size) * PenaltyN3;
        }

        for (var y = 0; y < size - 1; y++)
        {
            for (var x = 0; x < size - 1; x++)
            {
                var color = modules[y][x];
                if (color == modules[y][x + 1] && color == modules[y + 1][x] && color == modules[y + 1][x + 1])
                {
                    result += PenaltyN2;
                }
            }
        }

        var dark = 0;
        foreach (var row in modules)
        {
            foreach (var color in row)
            {
                if (color)
                {
                    dark++;
                }
            }
        }

        var total = size * size;
        var k = (Math.Abs(dark * 20 - total * 10) + total - 1) / total - 1;
        result += k * PenaltyN4;
        return result;
    }

    private static int FinderPenaltyCountPatterns(int[] runHistory, int size)
    {
        var n = runHistory[1];
        var core = n > 0 && runHistory[2] == n && runHistory[3] == n * 3 && runHistory[4] == n && runHistory[5] == n;
        return (core && runHistory[0] >= n * 4 && runHistory[6] >= n ? 1 : 0)
             + (core && runHistory[6] >= n * 4 && runHistory[0] >= n ? 1 : 0);
    }

    private static int FinderPenaltyTerminateAndCount(bool currentRunColor, int currentRunLength,
        int[] runHistory, int size)
    {
        if (currentRunColor)
        {
            FinderPenaltyAddHistory(currentRunLength, runHistory, size);
            currentRunLength = 0;
        }

        currentRunLength += size;
        FinderPenaltyAddHistory(currentRunLength, runHistory, size);
        return FinderPenaltyCountPatterns(runHistory, size);
    }

    private static void FinderPenaltyAddHistory(int currentRunLength, int[] runHistory, int size)
    {
        if (runHistory[0] == 0)
        {
            currentRunLength += size;
        }

        Array.Copy(runHistory, 0, runHistory, 1, runHistory.Length - 1);
        runHistory[0] = currentRunLength;
    }

    private static int GetNumRawDataModules(int ver)
    {
        var size = ver * 4 + 17;
        var result = size * size;
        result -= 8 * 8 * 3;
        result -= 15 * 2 + 1;
        result -= (size - 16) * 2;
        if (ver >= 2)
        {
            var numAlign = ver / 7 + 2;
            result -= (numAlign - 1) * (numAlign - 1) * 25;
            result -= (numAlign - 2) * 2 * 20;
            if (ver >= 7)
            {
                result -= 6 * 3 * 2;
            }
        }

        return result;
    }

    private static byte[] ReedSolomonComputeDivisor(int degree)
    {
        var result = new byte[degree];
        result[degree - 1] = 1;
        var root = 1;
        for (var i = 0; i < degree; i++)
        {
            for (var j = 0; j < result.Length; j++)
            {
                result[j] = (byte)ReedSolomonMultiply(result[j] & 0xFF, root);
                if (j + 1 < result.Length)
                {
                    result[j] ^= result[j + 1];
                }
            }

            root = ReedSolomonMultiply(root, 0x02);
        }

        return result;
    }

    private static byte[] ReedSolomonComputeRemainder(byte[] data, byte[] divisor)
    {
        var result = new byte[divisor.Length];
        foreach (var b in data)
        {
            var factor = (b ^ result[0]) & 0xFF;
            Array.Copy(result, 1, result, 0, result.Length - 1);
            result[result.Length - 1] = 0;
            for (var i = 0; i < result.Length; i++)
            {
                result[i] ^= (byte)ReedSolomonMultiply(divisor[i] & 0xFF, factor);
            }
        }

        return result;
    }

    private static int ReedSolomonMultiply(int x, int y)
    {
        var z = 0;
        for (var i = 7; i >= 0; i--)
        {
            z = (z << 1) ^ ((z >> 7) * 0x11D);
            z ^= ((y >> i) & 1) * x;
        }

        return z;
    }

    internal static int GetNumDataCodewords(int ver, QrEcc ecl)
        => GetNumRawDataModules(ver) / 8
           - EccCodewordsPerBlock[(int)ecl][ver]
           * NumErrorCorrectionBlocks[(int)ecl][ver];

    private static bool GetBit(int x, int i) => ((x >> i) & 1) != 0;

    private static int FormatBits(this QrEcc ecc) => ecc switch
    {
        QrEcc.Low => 1,
        QrEcc.Medium => 0,
        QrEcc.Quartile => 3,
        QrEcc.High => 2,
        _ => throw new ArgumentOutOfRangeException(nameof(ecc))
    };

    // ISO/IEC 18004 标准表（与 Nayuki 原实现一致；索引 0 为占位）
    private static readonly sbyte[][] EccCodewordsPerBlock =
    [
        [-1, 7, 10, 15, 20, 26, 18, 20, 24, 30, 18, 20, 24, 26, 30, 22, 24, 28, 30, 28, 28, 28, 28, 30, 30, 26, 28, 30, 30, 30, 30, 30, 30, 30, 30, 30, 30, 30, 30, 30, 30],
        [-1, 10, 16, 26, 18, 24, 16, 18, 22, 22, 26, 30, 22, 22, 24, 24, 28, 28, 26, 26, 26, 26, 28, 28, 28, 28, 28, 28, 28, 28, 28, 28, 28, 28, 28, 28, 28, 28, 28, 28, 28],
        [-1, 13, 22, 18, 26, 18, 24, 18, 22, 20, 24, 28, 26, 24, 20, 30, 24, 28, 28, 26, 30, 28, 30, 30, 30, 30, 28, 30, 30, 30, 30, 30, 30, 30, 30, 30, 30, 30, 30, 30, 30],
        [-1, 17, 28, 22, 16, 22, 28, 26, 26, 24, 28, 24, 28, 22, 24, 24, 30, 28, 28, 26, 28, 30, 24, 30, 30, 30, 30, 30, 30, 30, 30, 30, 30, 30, 30, 30, 30, 30, 30, 30, 30]
    ];

    private static readonly sbyte[][] NumErrorCorrectionBlocks =
    [
        [-1, 1, 1, 1, 1, 1, 2, 2, 2, 2, 4, 4, 4, 4, 4, 6, 6, 6, 6, 7, 8, 8, 9, 9, 10, 12, 12, 12, 13, 14, 15, 16, 17, 18, 19, 19, 20, 21, 22, 24, 25],
        [-1, 1, 1, 1, 2, 2, 4, 4, 4, 5, 5, 5, 8, 9, 9, 10, 10, 11, 13, 14, 16, 17, 17, 18, 20, 21, 23, 25, 26, 28, 29, 31, 33, 35, 37, 38, 40, 43, 45, 47, 49],
        [-1, 1, 1, 2, 2, 4, 4, 6, 6, 8, 8, 8, 10, 12, 16, 12, 17, 16, 18, 21, 20, 23, 23, 25, 27, 29, 34, 34, 35, 38, 40, 43, 45, 48, 51, 53, 56, 59, 62, 65, 68],
        [-1, 1, 1, 2, 4, 4, 4, 5, 6, 8, 8, 11, 11, 16, 16, 18, 16, 19, 21, 25, 25, 25, 34, 30, 32, 35, 37, 40, 42, 45, 48, 51, 54, 57, 60, 63, 66, 70, 74, 77, 81]
    ];
}
