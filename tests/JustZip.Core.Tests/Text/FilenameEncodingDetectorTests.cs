// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Text;
using JustZip.Core;
using JustZip.Core.Text;
using Xunit;

namespace JustZip.Core.Tests.Text;

/// <summary>
/// 文件名编码检测测试。
/// 测试数据在内存里用真实代码页编码出来，不落盘。
/// </summary>
public class FilenameEncodingDetectorTests
{
    static FilenameEncodingDetectorTests()
    {
        // 旧代码页（936/950/932/949/437/1252）需要 CodePagesEncodingProvider。
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
    }

    private const int Utf8 = 65001;
    private const int Gbk = 936;
    private const int Big5 = 950;
    private const int ShiftJis = 932;
    private const int EucKr = 949;

    // ------------------------------------------------------------------
    // 数据
    // ------------------------------------------------------------------

    private static readonly string[] JapaneseNames =
    {
        "新しいフォルダ/写真集_第1巻.jpg",
        "動画/アニメ 第01話.mp4",
        "サンプルデータ/読み物.txt",
        "写真_2024_夏.jpg",
        "ドキュメント/設定ファイル.ini",
        "アニメ 第02話_字幕.srt",
    };

    private static readonly string[] SimplifiedChineseNames =
    {
        "新建文件夹/学习资料/第一章 说明.txt",
        "高清视频合集/01.mp4",
        "我的照片/2024年 旅行.jpg",
        "安装包/软件 v1.2.3.exe",
        "资料/说明文档.docx",
        "第一集.mp4",
    };

    private static readonly string[] TraditionalChineseNames =
    {
        "新增資料夾/說明檔案.txt",
        "影片/第一集.mp4",
        "我的照片/2024年 旅行.jpg",
        "安裝程式/軟體 v1.0.exe",
        "資料/說明文件.docx",
        "資料夾/測試.txt",
    };

    private static readonly string[] KoreanNames =
    {
        "새 폴더/사진 모음.jpg",
        "동영상/1화.mp4",
        "자료/설명 파일.txt",
        "다운로드/백업 자료.zip",
        "사진 모음/바다 여행.jpg",
        "새 폴더.txt",
    };

    private static readonly string[] Utf8Names =
    {
        "新建文件夹/学习资料/第一章 说明.txt",
        "高清视频合集/01.mp4",
        "新しいフォルダ/写真集_第1巻.jpg",
        "새 폴더/사진 모음.jpg",
    };

    // ------------------------------------------------------------------
    // 辅助
    // ------------------------------------------------------------------

    private static byte[] Encode(string text, int codePage) => Encoding.GetEncoding(codePage).GetBytes(text);

    private static List<byte[]> EncodeAll(IEnumerable<string> texts, int codePage)
    {
        var list = new List<byte[]>();
        foreach (string t in texts) list.Add(Encode(t, codePage));
        return list;
    }

    private static string Dump(EncodingGuess guess)
    {
        return guess.CodePage + " " + guess.DisplayName + " conf=" + guess.Confidence.ToString("F3")
            + " [" + string.Join(", ", guess.Ranking.Select(r => r.CodePage + ":" + r.Score.ToString("F3"))) + "]";
    }

    // ------------------------------------------------------------------
    // Detect：整组文件名
    // ------------------------------------------------------------------

    [Fact]
    public void Detect_JapaneseNames_ReturnsShiftJis()
    {
        var guess = FilenameEncodingDetector.Detect(EncodeAll(JapaneseNames, ShiftJis));

        Assert.True(guess.CodePage == ShiftJis, "期望 932，实际 " + Dump(guess));
        Assert.Equal("日文 (Shift-JIS)", guess.DisplayName);
        Assert.True(guess.Confidence > 0.5, Dump(guess));
    }

    [Fact]
    public void Detect_SimplifiedChineseNames_ReturnsGbk()
    {
        var guess = FilenameEncodingDetector.Detect(EncodeAll(SimplifiedChineseNames, Gbk));

        Assert.True(guess.CodePage == Gbk, "期望 936，实际 " + Dump(guess));
        Assert.Equal("简体中文 (GBK)", guess.DisplayName);
        Assert.True(guess.Confidence > 0.5, Dump(guess));
    }

    [Fact]
    public void Detect_TraditionalChineseNames_ReturnsBig5()
    {
        var guess = FilenameEncodingDetector.Detect(EncodeAll(TraditionalChineseNames, Big5));

        Assert.True(guess.CodePage == Big5, "期望 950，实际 " + Dump(guess));
        Assert.Equal("繁体中文 (Big5)", guess.DisplayName);
        Assert.True(guess.Confidence > 0.5, Dump(guess));
    }

    [Fact]
    public void Detect_KoreanNames_ReturnsEucKr()
    {
        var guess = FilenameEncodingDetector.Detect(EncodeAll(KoreanNames, EucKr));

        Assert.True(guess.CodePage == EucKr, "期望 949，实际 " + Dump(guess));
        Assert.Equal("韩文 (EUC-KR)", guess.DisplayName);
        Assert.True(guess.Confidence > 0.5, Dump(guess));
    }

    [Fact]
    public void Detect_Utf8BytesWithoutFlag_ReturnsUtf8()
    {
        // 无标志的 UTF-8 文件名：必须识别成 UTF-8
        var guess = FilenameEncodingDetector.Detect(EncodeAll(Utf8Names, Utf8));

        Assert.True(guess.CodePage == Utf8, "期望 65001，实际 " + Dump(guess));
        Assert.Equal("UTF-8", guess.DisplayName);
    }

    [Fact]
    public void Detect_AsciiOnly_ReturnsUtf8WithFullConfidence()
    {
        var raw = new List<byte[]>
        {
            Encoding.ASCII.GetBytes("readme.txt"),
            Encoding.ASCII.GetBytes("docs/install.log"),
        };

        var guess = FilenameEncodingDetector.Detect(raw);

        Assert.Equal(Utf8, guess.CodePage);
        Assert.Equal("UTF-8", guess.DisplayName);
        Assert.Equal(1.0, guess.Confidence);
        Assert.Single(guess.Ranking);
    }

    [Fact]
    public void Detect_AsciiMixedWithCjk_StillDetectsCjk()
    {
        // 纯 ASCII 的名字会被过滤掉，不影响其余名字的判断
        var raw = new List<byte[]>
        {
            Encoding.ASCII.GetBytes("readme.txt"),
            Encode("新建文件夹/说明.txt", Gbk),
            Encode("第一集.mp4", Gbk),
        };

        var guess = FilenameEncodingDetector.Detect(raw);
        Assert.True(guess.CodePage == Gbk, "期望 936，实际 " + Dump(guess));
    }

    [Fact]
    public void Detect_RankingIsSortedDescending()
    {
        var guess = FilenameEncodingDetector.Detect(EncodeAll(SimplifiedChineseNames, Gbk));

        Assert.NotEmpty(guess.Ranking);
        for (int i = 1; i < guess.Ranking.Count; i++)
        {
            Assert.True(guess.Ranking[i - 1].Score >= guess.Ranking[i].Score,
                "Ranking 必须按分数降序：" + Dump(guess));
        }
        Assert.Equal(guess.Ranking[0].CodePage, guess.CodePage);
    }

    // ------------------------------------------------------------------
    // Detect：只有一个很短的文件名（允许判错，但不能抛异常，正确答案应排前 2）
    // ------------------------------------------------------------------

    [Theory]
    [InlineData(ShiftJis, "資料.txt")]
    [InlineData(Gbk, "资料.txt")]
    [InlineData(Big5, "資料.txt")]
    [InlineData(EucKr, "자료.txt")]
    public void Detect_SingleShortName_DoesNotThrow_AndExpectedIsTop2(int codePage, string name)
    {
        var raw = new List<byte[]> { Encode(name, codePage) };

        EncodingGuess? guess = null;
        Exception error = Record.Exception(() => guess = FilenameEncodingDetector.Detect(raw));

        Assert.Null(error);
        Assert.NotNull(guess);
        Assert.NotEmpty(guess.Ranking);

        var top2 = guess.Ranking.Take(2).Select(r => r.CodePage).ToList();
        Assert.True(top2.Contains(codePage),
            "期望 " + codePage + " 排在前 2，实际 " + Dump(guess));
    }

    [Theory]
    [InlineData(ShiftJis, "資料.txt")]
    [InlineData(Gbk, "资料.txt")]
    [InlineData(Big5, "資料.txt")]
    [InlineData(EucKr, "자료.txt")]
    public void Detect_SingleShortName_ExplicitSystemAnsi_IsStable(int codePage, string name)
    {
        // 显式指定系统 ANSI 代码页，结果不应随机器语言环境变化
        var raw = new List<byte[]> { Encode(name, codePage) };

        foreach (int ansi in new[] { 1252, 936, 932, 949, 437 })
        {
            var guess = FilenameEncodingDetector.Detect(raw, ansi);
            var top2 = guess.Ranking.Take(2).Select(r => r.CodePage).ToList();
            Assert.True(top2.Contains(codePage),
                "ANSI=" + ansi + " 时期望 " + codePage + " 排在前 2，实际 " + Dump(guess));
        }
    }

    // ------------------------------------------------------------------
    // DetectForZip
    // ------------------------------------------------------------------

    [Fact]
    public void DetectForZip_AllNamesHaveUtf8Flag_ReturnsNull()
    {
        var names = new[]
        {
            new ZipRawName(Encode("新建文件夹/第一章 说明.txt", Utf8), Utf8Flag: true, HasUnicodePathExtra: false, HostOs: 0),
            new ZipRawName(Encode("写真集/第1巻.jpg", Utf8), Utf8Flag: true, HasUnicodePathExtra: false, HostOs: 0),
            new ZipRawName(Encode("새 폴더.txt", Utf8), Utf8Flag: true, HasUnicodePathExtra: false, HostOs: 0),
        };

        Assert.Null(FilenameEncodingDetector.DetectForZip(names));
    }

    [Fact]
    public void DetectForZip_UnicodePathExtra_IsSkipped()
    {
        // 0x7075 Unicode Path 扩展：名字本身就是 Unicode，不参与检测
        var names = new[]
        {
            new ZipRawName(Encode("新建文件夹.txt", Gbk), Utf8Flag: false, HasUnicodePathExtra: true, HostOs: 0),
            new ZipRawName(Encode("第一集.mp4", Gbk), Utf8Flag: false, HasUnicodePathExtra: true, HostOs: 0),
        };

        Assert.Null(FilenameEncodingDetector.DetectForZip(names));
    }

    [Fact]
    public void DetectForZip_Utf8FlagButInvalidUtf8_TreatedAsUnmarked()
    {
        // 带 UTF-8 标志但内容不是合法 UTF-8 → 当作未标记，参与检测
        var names = new[]
        {
            new ZipRawName(Encode("新建文件夹/第一章 说明.txt", Gbk), Utf8Flag: true, HasUnicodePathExtra: false, HostOs: 0),
            new ZipRawName(Encode("第一集.mp4", Gbk), Utf8Flag: true, HasUnicodePathExtra: false, HostOs: 0),
        };

        var guess = FilenameEncodingDetector.DetectForZip(names);

        Assert.NotNull(guess);
        Assert.True(guess!.CodePage == Gbk, "期望 936，实际 " + Dump(guess!));
    }

    [Fact]
    public void DetectForZip_AsciiOnly_ReturnsNull()
    {
        var names = new[]
        {
            new ZipRawName(Encoding.ASCII.GetBytes("readme.txt"), Utf8Flag: false, HasUnicodePathExtra: false, HostOs: 0),
        };

        Assert.Null(FilenameEncodingDetector.DetectForZip(names));
    }

    [Fact]
    public void DetectForZip_MixedFlaggedAndUnflagged_UsesOnlyUnflagged()
    {
        var names = new[]
        {
            // 带标志且是合法 UTF-8 → 跳过
            new ZipRawName(Encode("新建文件夹", Utf8), Utf8Flag: true, HasUnicodePathExtra: false, HostOs: 0),
            // 未标记的 GBK 字节 → 参与检测
            new ZipRawName(Encode("第一集.mp4", Gbk), Utf8Flag: false, HasUnicodePathExtra: false, HostOs: 0),
        };

        var guess = FilenameEncodingDetector.DetectForZip(names);

        Assert.NotNull(guess);
        Assert.True(guess!.CodePage == Gbk, "期望 936，实际 " + Dump(guess!));
    }

    // ------------------------------------------------------------------
    // Decode
    // ------------------------------------------------------------------

    [Fact]
    public void Decode_UsesGivenCodePage()
    {
        byte[] raw = Encode("新建文件夹/第一集.mp4", Gbk);
        Assert.Equal("新建文件夹/第一集.mp4", FilenameEncodingDetector.Decode(raw, Gbk));
    }

    [Fact]
    public void Decode_InvalidBytesBecomeReplacementChar()
    {
        // GBK 结尾处被截断的多字节序列（0x81 是首字节但没有尾字节）→ U+FFFD
        string s = FilenameEncodingDetector.Decode(new byte[] { 0x41, 0x81 }, 936);
        Assert.Equal("A\uFFFD", s);
    }

    // ------------------------------------------------------------------
    // 健壮性
    // ------------------------------------------------------------------

    [Fact]
    public void Detect_EmptyOrNullInput_DoesNotThrow()
    {
        Assert.Equal(Utf8, FilenameEncodingDetector.Detect(Array.Empty<byte[]>()).CodePage);
        Assert.Equal(Utf8, FilenameEncodingDetector.Detect(new List<byte[]> { Array.Empty<byte>() }).CodePage);
        Assert.Equal(Utf8, FilenameEncodingDetector.Detect(new List<byte[]> { null! }).CodePage);
    }

    [Fact]
    public void Detect_RandomBytes_DoesNotThrow()
    {
        var rnd = new Random(12345);
        var raw = new List<byte[]>();
        for (int i = 0; i < 8; i++)
        {
            var buf = new byte[16];
            rnd.NextBytes(buf);
            raw.Add(buf);
        }

        EncodingGuess? guess = null;
        Exception error = Record.Exception(() => guess = FilenameEncodingDetector.Detect(raw));

        Assert.Null(error);
        Assert.NotNull(guess);
        Assert.NotEmpty(guess.Ranking);
    }

    [Fact]
    public void Detect_RandomBytes_AlwaysHasFallbackCandidate()
    {
        // 437 全字节有定义，永远不会被淘汰
        var raw = new List<byte[]> { new byte[] { 0x80, 0xFF, 0x81, 0xFE } };
        var guess = FilenameEncodingDetector.Detect(raw);

        Assert.NotEmpty(guess.Ranking);
        Assert.Contains(guess.Ranking, r => r.CodePage == 437);
    }
}
