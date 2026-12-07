// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Collections.Concurrent;
using System.Globalization;
using System.Text;

namespace JustZip.Core.Text;

/// <summary>
/// 非 UTF-8 文件名编码检测（ZIP 专用）。
/// 候选：65001(UTF-8)、936(GBK)、950(Big5)、932(Shift-JIS)、949(EUC-KR/UHC)、437、1252。
/// 方法：所有文件名合并统计 → 严格解码淘汰（DecoderExceptionFallback）→ 按常用字/假名/谚文命中率打分 → 系统 ANSI 代码页小幅先验加权。
/// 使用前需 System.Text.Encoding.RegisterProvider(CodePagesEncodingProvider.Instance)（.NET 10 内置该 Provider，无需 NuGet）。
/// </summary>
public static class FilenameEncodingDetector
{
    // ---------- 代码页 ----------
    private const int CpUtf8 = 65001;
    private const int CpGbk = 936;
    private const int CpBig5 = 950;
    private const int CpShiftJis = 932;
    private const int CpEucKr = 949;
    private const int CpDos437 = 437;
    private const int CpWin1252 = 1252;

    // ---------- 打分权重 ----------
    // 传统编码的权重按"完美匹配 ≈ 1.0"标定，这样可以直接和 UTF-8 的分数比较。
    private const double Utf8ValidScore = 1.02;         // 严格解码全部成功
    private const double Utf8DowngradeScore = 0.75;      // 解出来只有拉丁补充字符、无 CJK（多半是别的编码碰巧合法）
    private const double GbkLevel1Weight = 0.5;          // GB2312 一级汉字（最常用）
    private const double GbkLevel2Weight = 0.2;          // GB2312 二级汉字
    private const double GbkSymbolWeight = 0.15;         // GB2312 符号区
    private const double GbkExtensionWeight = -0.25;     // GBK 扩展区（首字节 0x81–0xA0 或尾字节 < 0xA1）
    private const double GbkCommonCharWeight = 0.5;      // 命中常用汉字表
    private const double Big5CommonWeight = 0.4;         // 常用字区（首字节 0xA4–0xC6）
    private const double Big5SecondaryWeight = 0.15;     // 次常用字区（首字节 0xC9–0xF9）
    private const double Big5SymbolWeight = 0.1;         // 符号区（首字节 0xA1–0xA3）
    private const double Big5CommonCharWeight = 0.5;     // 命中常用繁体字表
    private const double SjisKanaWeight = 0.75;          // 平假名/片假名（日文强特征）
    private const double SjisHalfWidthKanaWeight = -0.5; // 半角片假名（GBK 文本被当成 SJIS 时会大量出现）
    private const double SjisKanjiLeadWeight = 0.25;     // JIS 第一水准汉字（首字节 0x88–0x9F）
    private const double SjisCommonKanjiWeight = 0.25;   // 命中常用汉字表
    private const double EucKrCommonSyllableWeight = 0.5;  // KS X 1001 常用谚文
    private const double EucKrRareSyllableWeight = -0.15;  // UHC 扩展区谚文（罕用）
    private const double EucKrCommonCharWeight = 0.5;      // 命中常用谚文表
    private const double EucKrHanjaWeight = 0.1;           // 汉字区（首字节 0xCA–0xFD）
    private const double SingleByteScore = 0.05;           // 437 / 1252 固定低分

    // ---------- 加成 ----------
    private const double AnsiPriorBonus = 0.05;  // 系统 ANSI 代码页先验
    private const double WordBonusLong = 0.12;   // 命中多字常见词
    private const double WordBonusShort = 0.04;  // 命中单字常见词
    private const double WordBonusCap = 0.3;
    private const double Utf8WordBonusCap = 0.1;

    /// <summary>传统编码候选（含严格解码器）。</summary>
    private static readonly Candidate[] LegacyCandidates;

    static FilenameEncodingDetector()
    {
        // .NET 10 内置 CodePagesEncodingProvider，无需额外 NuGet 包。
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);

        LegacyCandidates = new[]
        {
            new Candidate(CpGbk, EncKind.Gbk,
                Encoding.GetEncoding(CpGbk, EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback),
                CommonChars.ChineseWords),
            new Candidate(CpBig5, EncKind.Big5,
                Encoding.GetEncoding(CpBig5, EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback),
                CommonChars.ChineseWords),
            new Candidate(CpShiftJis, EncKind.ShiftJis,
                Encoding.GetEncoding(CpShiftJis, EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback),
                CommonChars.JapaneseWords),
            new Candidate(CpEucKr, EncKind.EucKr,
                Encoding.GetEncoding(CpEucKr, EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback),
                CommonChars.KoreanWords),
            new Candidate(CpDos437, EncKind.SingleByte,
                Encoding.GetEncoding(CpDos437, EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback),
                Array.Empty<string>()),
            new Candidate(CpWin1252, EncKind.SingleByte,
                Encoding.GetEncoding(CpWin1252, EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback),
                Array.Empty<string>()),
        };
    }

    /// <summary>对一组原始文件名字节检测编码。全部为 ASCII 时返回 CodePage=65001、Confidence=1。</summary>
    /// <param name="systemAnsiCodePage">null = 取当前系统 ANSI 代码页（CultureInfo.CurrentCulture.TextInfo.ANSICodePage）</param>
    public static EncodingGuess Detect(IReadOnlyList<byte[]> rawNames, int? systemAnsiCodePage = null)
    {
        // 1. 过滤纯 ASCII 的名字
        var pending = new List<byte[]>();
        if (rawNames is not null)
        {
            foreach (var raw in rawNames)
            {
                if (raw is null || raw.Length == 0) continue;
                if (!IsAsciiOnly(raw)) pending.Add(raw);
            }
        }

        if (pending.Count == 0)
        {
            // 全是 ASCII → UTF-8，置信度 1
            return new EncodingGuess(CpUtf8, DisplayName(CpUtf8), 1.0, new (int, double)[] { (CpUtf8, 1.0) });
        }

        int ansi = systemAnsiCodePage ?? GetSystemAnsiCodePage();
        var ranking = new List<(int CodePage, double Score)>();

        // 2. UTF-8 候选（严格解码失败即淘汰）
        var utf8Texts = TryDecodeUtf8(pending);
        if (utf8Texts is not null)
        {
            ranking.Add((CpUtf8, ScoreUtf8(utf8Texts)));
        }

        // 3. 传统编码候选：任一名字严格解码失败即淘汰（437 全字节有定义，永不淘汰）
        foreach (var cand in LegacyCandidates)
        {
            var decoded = TryDecodeAll(cand.Encoding, pending);
            if (decoded is null) continue;

            if (cand.Kind == EncKind.SingleByte)
            {
                // 437 / 1252 固定低分（1252 仍需通过严格解码，部分字节无定义）
                ranking.Add((cand.CodePage, SingleByteScore + (cand.CodePage == ansi ? AnsiPriorBonus : 0)));
                continue;
            }

            ranking.Add((cand.CodePage, ScoreLegacy(cand, decoded.Texts, decoded.Units, ansi)));
        }

        if (ranking.Count == 0)
        {
            // 理论上不会发生（437 永远可用），保底给一个 DOS 437
            ranking.Add((CpDos437, SingleByteScore));
        }

        // 4. 排名（分数降序；同分保持候选表顺序：UTF-8 → GBK → Big5 → SJIS → EUC-KR → 437 → 1252）
        var ordered = ranking.OrderByDescending(x => x.Score).ToList();

        var top = ordered[0];
        double s1 = top.Score;
        double s2 = ordered.Count > 1 ? ordered[1].Score : 0.0;

        // 5. 置信度：第一名与第二名的分差映射到 0..1，再与第一名分数取小
        double confidence = Math.Min(1.0, (s1 - s2) / Math.Max(s1, 0.01) * 2.0);
        confidence = Math.Min(confidence, s1);
        confidence = Math.Clamp(confidence, 0.0, 1.0);

        return new EncodingGuess(top.CodePage, DisplayName(top.CodePage), confidence, ordered);
    }

    /// <summary>
    /// ZIP 场景入口：过滤掉带 UTF-8 标志、带 0x7075 Unicode Path 扩展字段、纯 ASCII 的名字后检测。
    /// 无需检测时返回 null（交给 7z.dll 默认处理）。
    /// 注意：带 UTF-8 标志但实际不是合法 UTF-8 的名字要当作"未标记"参与检测。
    /// </summary>
    public static EncodingGuess? DetectForZip(IReadOnlyList<ZipRawName> names, int? systemAnsiCodePage = null)
    {
        if (names is null) return null;

        var pending = new List<byte[]>();
        foreach (var n in names)
        {
            if (n.NameBytes is null || n.NameBytes.Length == 0) continue;
            if (n.HasUnicodePathExtra) continue;                    // 0x7075 Unicode Path：名字本来就是 Unicode
            if (n.Utf8Flag && IsValidUtf8(n.NameBytes)) continue;    // 合法 UTF-8：7z.dll 自己能解对
            if (IsAsciiOnly(n.NameBytes)) continue;                 // 纯 ASCII：无歧义
            pending.Add(n.NameBytes);
        }

        if (pending.Count == 0) return null;
        return Detect(pending, systemAnsiCodePage);
    }

    /// <summary>按指定代码页解码（供 UI 实时预览手动切换的编码），非法字节用 U+FFFD 替代。</summary>
    public static string Decode(byte[] raw, int codePage)
    {
        if (raw is null) return string.Empty;
        // 注意：.NET 传统代码页默认的替换字符是 '?'，这里显式换成 U+FFFD，与接口约定一致。
        Encoding enc = DecodeCache.GetOrAdd(codePage, static cp => Encoding.GetEncoding(
            cp,
            EncoderFallback.ReplacementFallback,
            new DecoderReplacementFallback("\uFFFD")));
        return enc.GetString(raw);
    }

    /// <summary>Decode 用的编码缓存。</summary>
    private static readonly ConcurrentDictionary<int, Encoding> DecodeCache = new();

    // ------------------------------------------------------------------
    // 内部实现
    // ------------------------------------------------------------------

    /// <summary>候选编码的种类。</summary>
    private enum EncKind { Utf8, Gbk, Big5, ShiftJis, EucKr, SingleByte }

    /// <summary>候选编码及其严格解码器。</summary>
    private sealed class Candidate
    {
        public Candidate(int codePage, EncKind kind, Encoding encoding, string[] words)
        {
            CodePage = codePage;
            Kind = kind;
            Encoding = encoding;
            Words = words;
        }

        public int CodePage { get; }
        public EncKind Kind { get; }
        public Encoding Encoding { get; }
        public string[] Words { get; }
    }

    /// <summary>一个解码单元：Lead 为首字节，Trail 为尾字节（-1 表示单字节）。</summary>
    private readonly record struct Unit(int Lead, int Trail);

    /// <summary>一组解码结果：文本与逐字符的字节单元。</summary>
    private sealed class DecodedSet
    {
        public List<string> Texts { get; } = new();
        public List<List<Unit>> Units { get; } = new();
    }

    /// <summary>UTF-8 严格解码器（非法字节抛异常）。</summary>
    private static readonly UTF8Encoding Utf8Strict = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    private static bool IsAsciiOnly(byte[] data)
    {
        foreach (byte b in data)
        {
            if (b >= 0x80) return false;
        }
        return true;
    }

    private static bool IsValidUtf8(byte[] data)
    {
        try
        {
            _ = Utf8Strict.GetString(data);
            return true;
        }
        catch (DecoderFallbackException)
        {
            return false;
        }
    }

    private static int GetSystemAnsiCodePage()
    {
        try
        {
            int cp = CultureInfo.CurrentCulture.TextInfo.ANSICodePage;
            return cp > 0 ? cp : CpWin1252;
        }
        catch (Exception)
        {
            return CpWin1252;
        }
    }

    private static string DisplayName(int codePage) => codePage switch
    {
        CpUtf8 => "UTF-8",
        CpGbk => "简体中文 (GBK)",
        CpBig5 => "繁体中文 (Big5)",
        CpShiftJis => "日文 (Shift-JIS)",
        CpEucKr => "韩文 (EUC-KR)",
        CpDos437 => "西欧 (DOS 437)",
        CpWin1252 => "西欧 (Windows-1252)",
        _ => "代码页 " + codePage.ToString(CultureInfo.InvariantCulture),
    };

    /// <summary>UTF-8 严格解码全部名字（任一失败则整个候选淘汰）。</summary>
    private static List<string>? TryDecodeUtf8(List<byte[]> names)
    {
        var texts = new List<string>(names.Count);
        try
        {
            foreach (var raw in names)
            {
                texts.Add(Utf8Strict.GetString(raw));
            }
            return texts;
        }
        catch (DecoderFallbackException)
        {
            return null;
        }
    }

    /// <summary>用指定编码严格解码全部名字，同时给出每个字符对应的字节单元（用于字节级打分）。</summary>
    private static DecodedSet? TryDecodeAll(Encoding enc, List<byte[]> names)
    {
        var set = new DecodedSet();
        foreach (var raw in names)
        {
            if (!TryDecodeAndSegment(enc, raw, out var text, out var u)) return null;
            set.Texts.Add(text);
            set.Units.Add(u);
        }
        return set;
    }

    /// <summary>
    /// 严格解码单个名字，并记录每个字符消耗的字节（1 或 2 字节）。
    /// 解码器直接给出边界，避免手写字节区间规则与实际解码行为不一致。
    /// </summary>
    private static bool TryDecodeAndSegment(Encoding enc, byte[] raw, out string text, out List<Unit> units)
    {
        text = string.Empty;
        units = new List<Unit>();

        Decoder decoder = enc.GetDecoder();
        var sb = new StringBuilder(raw.Length);
        var buf = new char[1];
        int pos = 0;

        try
        {
            while (pos < raw.Length)
            {
                decoder.Convert(raw, pos, raw.Length - pos, buf, 0, 1, flush: false,
                    out int bytesUsed, out int charsUsed, out _);

                // 没有产出字符：尾部残留了不完整的多字节序列 → 非法
                if (charsUsed == 0 || bytesUsed <= 0) return false;

                sb.Append(buf[0]);
                units.Add(new Unit(raw[pos], bytesUsed >= 2 ? raw[pos + 1] : -1));
                pos += bytesUsed;
            }
        }
        catch (DecoderFallbackException)
        {
            return false;
        }
        catch (ArgumentException)
        {
            return false;
        }

        if (sb.Length != units.Count) return false;
        text = sb.ToString();
        return true;
    }

    /// <summary>UTF-8 打分：严格解码全部成功 → 高分；解出来只有拉丁补充字符且无 CJK → 降分。</summary>
    private static double ScoreUtf8(List<string> texts)
    {
        int total = 0, latin = 0, cjk = 0;
        foreach (var t in texts)
        {
            foreach (char c in t)
            {
                if (c <= 0x7F) continue;
                total++;
                if (c <= 0x00FF) latin++;      // U+0080–U+00FF 拉丁补充字符
                if (IsCjk(c)) cjk++;
            }
        }

        double score = Utf8ValidScore;
        if (total > 0 && latin >= 2 && cjk == 0 && latin * 2 >= total)
        {
            // 解出来是一串拉丁补充字符、没有 CJK → 多半是别的编码碰巧构成合法 UTF-8。
            // 降到"中等偏上"：这样真正的传统编码（分数通常 1.0 以上）仍然能赢，
            // 而合法的 UTF-8 西欧文件名（例如 café.txt）也不会被误判。
            score = Utf8DowngradeScore;
        }

        score += WordBonus(texts, AllWords, Utf8WordBonusCap);
        return score;
    }

    /// <summary>传统编码打分：加权命中数 / 非 ASCII 字符总数，再加常用词与 ANSI 先验。</summary>
    private static double ScoreLegacy(Candidate cand, List<string> texts, List<List<Unit>> units, int ansi)
    {
        int total = 0;
        foreach (var t in texts)
        {
            foreach (char c in t)
            {
                if (c > 0x7F) total++;
            }
        }
        if (total == 0) return 0;

        double hits = 0;
        for (int i = 0; i < texts.Count; i++)
        {
            string text = texts[i];
            List<Unit> us = units[i];
            int n = Math.Min(text.Length, us.Count);
            for (int j = 0; j < n; j++)
            {
                char c = text[j];
                Unit u = us[j];
                hits += cand.Kind switch
                {
                    EncKind.Gbk => GbkWeight(u, c),
                    EncKind.Big5 => Big5Weight(u, c),
                    EncKind.ShiftJis => SjisWeight(u, c),
                    EncKind.EucKr => EucKrWeight(u, c),
                    _ => 0.0,
                };
            }
        }

        double score = hits / total;
        score += WordBonus(texts, cand.Words, WordBonusCap);
        if (cand.CodePage == ansi) score += AnsiPriorBonus;
        return score;
    }

    /// <summary>GBK 单元权重。</summary>
    private static double GbkWeight(Unit u, char c)
    {
        if (u.Trail < 0) return 0;   // 单字节（ASCII）

        int lead = u.Lead, trail = u.Trail;
        double w = 0;
        bool primary = false;

        if (lead >= 0xB0 && lead <= 0xD7 && trail >= 0xA1 && trail <= 0xFE)
        {
            w += GbkLevel1Weight;     // GB2312 一级汉字（最常用）
            primary = true;
        }
        else if (lead >= 0xD8 && lead <= 0xF7 && trail >= 0xA1 && trail <= 0xFE)
        {
            w += GbkLevel2Weight;     // GB2312 二级汉字
            primary = true;
        }
        else if (lead >= 0xA1 && lead <= 0xA9)
        {
            w += GbkSymbolWeight;     // 符号区
        }

        if ((lead >= 0x81 && lead <= 0xA0) || trail < 0xA1)
        {
            w += GbkExtensionWeight;  // GBK 扩展区
            primary = false;
        }

        if (primary && CommonChars.Hanzi.Contains(c)) w += GbkCommonCharWeight;
        return w;
    }

    /// <summary>Big5 单元权重。</summary>
    private static double Big5Weight(Unit u, char c)
    {
        if (u.Trail < 0) return 0;

        int lead = u.Lead;
        double w = 0;
        bool commonRange = false;

        if (lead >= 0xA4 && lead <= 0xC6)
        {
            w += Big5CommonWeight;        // 常用字
            commonRange = true;
        }
        else if (lead >= 0xC9 && lead <= 0xF9)
        {
            w += Big5SecondaryWeight;     // 次常用字
        }
        else if (lead >= 0xA1 && lead <= 0xA3)
        {
            w += Big5SymbolWeight;        // 符号区
        }

        if (commonRange && CommonChars.Traditional.Contains(c)) w += Big5CommonCharWeight;
        return w;
    }

    /// <summary>Shift-JIS 单元权重。</summary>
    private static double SjisWeight(Unit u, char c)
    {
        double w = 0;

        if (u.Trail >= 0 && u.Lead >= 0x88 && u.Lead <= 0x9F)
        {
            w += SjisKanjiLeadWeight;     // JIS 第一水准汉字
        }

        if (c >= 0x3041 && c <= 0x3096)
        {
            w += SjisKanaWeight;          // 平假名
        }
        else if (c >= 0x30A1 && c <= 0x30FA)
        {
            w += SjisKanaWeight;          // 片假名
        }
        else if (c >= 0xFF61 && c <= 0xFF9F)
        {
            w += SjisHalfWidthKanaWeight; // 半角片假名（GBK 文本被当成 SJIS 时的典型特征）
        }
        else if (u.Trail >= 0 && CommonChars.Hanzi.Contains(c))
        {
            w += SjisCommonKanjiWeight;  // 命中常用汉字表
        }

        return w;
    }

    /// <summary>EUC-KR 单元权重。</summary>
    private static double EucKrWeight(Unit u, char c)
    {
        if (u.Trail < 0) return 0;

        double w = 0;
        if (c >= 0xAC00 && c <= 0xD7A3)
        {
            bool common = u.Lead >= 0xB0 && u.Lead <= 0xC8 && u.Trail >= 0xA1 && u.Trail <= 0xFE;
            w += common ? EucKrCommonSyllableWeight : EucKrRareSyllableWeight;
            if (CommonChars.Hangul.Contains(c)) w += EucKrCommonCharWeight;
        }
        else if (u.Lead >= 0xCA && u.Lead <= 0xFD)
        {
            w += EucKrHanjaWeight;        // 汉字区
        }

        return w;
    }

    /// <summary>常见词整体命中加分（防误判）。</summary>
    private static double WordBonus(List<string> texts, string[] words, double cap)
    {
        if (words.Length == 0) return 0;

        var sb = new StringBuilder();
        foreach (var t in texts) sb.Append(t);
        string all = sb.ToString();
        if (all.Length == 0) return 0;

        double bonus = 0;
        foreach (string w in words)
        {
            if (w.Length == 0) continue;
            if (all.Contains(w, StringComparison.Ordinal))
            {
                bonus += w.Length >= 2 ? WordBonusLong : WordBonusShort;
            }
        }

        return Math.Min(bonus, cap);
    }

    /// <summary>全部语言常见词（UTF-8 候选使用）。</summary>
    private static readonly string[] AllWords =
        CommonChars.ChineseWords.Concat(CommonChars.JapaneseWords).Concat(CommonChars.KoreanWords).ToArray();

    /// <summary>是否 CJK 字符（含中日韩统一表意文字、假名、谚文、兼容汉字）。</summary>
    private static bool IsCjk(char c) =>
        (c >= 0x4E00 && c <= 0x9FFF) ||      // CJK 统一表意文字
        (c >= 0x3400 && c <= 0x4DBF) ||      // CJK 扩展 A
        (c >= 0x3040 && c <= 0x30FF) ||      // 平假名/片假名
        (c >= 0xAC00 && c <= 0xD7A3) ||      // 谚文音节
        (c >= 0xF900 && c <= 0xFAFF);        // CJK 兼容表意文字
}
