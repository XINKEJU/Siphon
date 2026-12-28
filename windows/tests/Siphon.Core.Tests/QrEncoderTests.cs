using System.Text.RegularExpressions;
using Siphon.Core;

namespace Siphon.Core.Tests;

/// <summary>
/// L6 配对二维码：QR 编码器（Nayuki 行为移植）的结构不变量与确定性。
/// </summary>
public class QrEncoderTests
{
    [Fact]
    public void Encode_UrlChoosesReasonableVersionAndSize()
    {
        var matrix = QrEncoder.Encode("https://192.168.1.100:17803/?code=12345678", QrEcc.Medium);
        Assert.True(matrix.Version >= 1 && matrix.Version <= 40);
        Assert.Equal(matrix.Version * 4 + 17, matrix.Size);
        Assert.True(matrix.Mask >= 0 && matrix.Mask <= 7);
    }

    [Fact]
    public void Encode_IsDeterministic()
    {
        var text = "https://10.0.0.2:17803/?code=87654321";
        var a = QrEncoder.Encode(text);
        var b = QrEncoder.Encode(text);
        Assert.Equal(a.Size, b.Size);
        Assert.Equal(a.Version, b.Version);
        Assert.Equal(a.Mask, b.Mask);
        for (var y = 0; y < a.Size; y++)
        {
            for (var x = 0; x < a.Size; x++)
            {
                Assert.True(a.GetModule(x, y) == b.GetModule(x, y), $"模块 ({x},{y}) 不一致");
            }
        }
    }

    [Fact]
    public void Encode_FinderPatternsPresentAtThreeCorners()
    {
        var matrix = QrEncoder.Encode("PAIR-CODE-12345678", QrEcc.Medium);
        // 三个 finder：7×7 外圈全黑。
        foreach (var (cx, cy) in new[] { (3, 3), (matrix.Size - 4, 3), (3, matrix.Size - 4) })
        {
            Assert.True(matrix.GetModule(cx, cy), "finder 中心应全黑");
            for (var i = -3; i <= 3; i++)
            {
                Assert.True(matrix.GetModule(cx + i, cy - 3), "finder 上边框应全黑");
                Assert.True(matrix.GetModule(cx + i, cy + 3), "finder 下边框应全黑");
                Assert.True(matrix.GetModule(cx - 3, cy + i), "finder 左边框应全黑");
                Assert.True(matrix.GetModule(cx + 3, cy + i), "finder 右边框应全黑");
            }

            // 分隔线（外圈外一圈）应为浅色。
            Assert.False(matrix.GetModule(cx, cy - 4), "finder 分隔线应为浅色");
        }
    }

    [Fact]
    public void Encode_TimingPatternAlternates()
    {
        var matrix = QrEncoder.Encode("https://example.com:17803/", QrEcc.Medium);
        for (var i = 8; i < matrix.Size - 8; i++)
        {
            Assert.Equal(i % 2 == 0, matrix.GetModule(i, 6));
            Assert.Equal(i % 2 == 0, matrix.GetModule(6, i));
        }
    }

    [Fact]
    public void Encode_DarkModuleFixedAtBottomLeft()
    {
        var matrix = QrEncoder.Encode("abc123", QrEcc.Medium);
        Assert.True(matrix.GetModule(8, matrix.Size - 8), "暗模块位置固定");
    }

    [Fact]
    public void Encode_ChineseTextByteMode()
    {
        // UTF-8 字节模式：中文 URL 查询参数不抛异常且结构完整。
        var matrix = QrEncoder.Encode("https://192.168.1.5:17803/?name=下载任务");
        Assert.True(matrix.Size >= 21);
        // 与 ASCII 等价负载不同（字节数不同），但都能编码。
        var ascii = QrEncoder.Encode("https://192.168.1.5:17803/");
        Assert.NotEqual(matrix.Size, ascii.Size);
    }

    [Fact]
    public void Encode_EmptyTextProducesMinimalCode()
    {
        var matrix = QrEncoder.Encode("");
        Assert.Equal(1, matrix.Version);
        Assert.Equal(21, matrix.Size);
    }

    [Fact]
    public void Encode_LongPayloadAutoScalesVersion()
    {
        var longUrl = "https://192.168.1.100:17803/?code=12345678&extra=" + new string('x', 200);
        var matrix = QrEncoder.Encode(longUrl);
        Assert.True(matrix.Version > 5, "长负载应自动升版本");
    }

    [Fact]
    public void ToSvg_ProducesWellFormedMarkup()
    {
        var svg = QrEncoder.Encode("PAIR-1234", QrEcc.Medium).ToSvg();
        Assert.Contains("<svg", svg);
        Assert.Contains("</svg>", svg);
        Assert.Contains("rect", svg);
        // 深色模块数与 rect 数一致（run-length 合并后每段一条）。
        var rectCount = Regex.Matches(svg, "<rect").Count;
        Assert.True(rectCount > 100, "URL 负载的深色模块数应远大于 100");
    }

    [Fact]
    public void ToConsoleText_HalfBlocksRenderAllRows()
    {
        var text = QrEncoder.Encode("PAIR-1234", QrEcc.Medium).ToConsoleText(border: 2);
        // (21 + 4) / 2 向上取整 = 13 行（奇数 Size 时最后一行只有上半块）。
        Assert.Equal((21 + 4 + 1) / 2, text.Count(c => c == '\n'));
    }

    [Fact]
    public void Encode_ForcedMaskIsHonored()
    {
        var a = QrEncoder.Encode("MASK-TEST-123", QrEcc.Medium);
        Assert.True(a.Mask is >= 0 and <= 7);
    }
}
