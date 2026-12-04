using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace SubFusion.Core.Matching;

/// <summary>
/// 从文本字幕里读出「最后一条字幕的结束时间」，作为内容指纹。
///
/// 为什么值得做：文件名是弱身份，时长是强身份。一条 52:14 的字幕和一条 42:10 的视频
/// 无论文件名多像都不该配对。这里不依赖 ffmpeg，只解析文本，成本接近于零。
///
/// 支持 .srt / .ass / .ssa / .vtt；图形字幕（.sup / .sub）直接返回 null。
/// </summary>
public static class SubtitleDuration
{
    /// <summary>SRT / VTT 时间行：00:00:01,000 --> 00:00:03,500</summary>
    private static readonly Regex ClockLineRegex = new(
        @"(?<h>\d{1,3}):(?<m>\d{1,2}):(?<s>\d{1,2})(?:[.,](?<ms>\d{1,3}))?\s*-->\s*" +
        @"(?<h2>\d{1,3}):(?<m2>\d{1,2}):(?<s2>\d{1,2})(?:[.,](?<ms2>\d{1,3}))?",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    /// <summary>ASS / SSA 的 Dialogue 行：Dialogue: 0,0:00:01.00,0:00:03.50,...</summary>
    private static readonly Regex AssDialogueRegex = new(
        @"^\s*Dialogue\s*:\s*(?:[^,]*,){1,2}\s*(?<h>\d{1,2}):(?<m>\d{1,2}):(?<s>\d{1,2})[.,](?<ms>\d{1,3})\s*,\s*" +
        @"(?<h2>\d{1,2}):(?<m2>\d{1,2}):(?<s2>\d{1,2})[.,](?<ms2>\d{1,3})",
        RegexOptions.Compiled | RegexOptions.CultureInvariant | RegexOptions.IgnoreCase | RegexOptions.Multiline);

    /// <summary>
    /// 读字幕时长（秒）。读不到或格式不支持时返回 null——null 表示「没有这条证据」，
    /// 不表示「时长为 0」，调用方不能据此否决配对。
    /// </summary>
    public static double? Read(string path)
    {
        try
        {
            string ext = Path.GetExtension(path).ToLowerInvariant();
            if (ext is ".sup" or ".sub") return null;
            if (!File.Exists(path)) return null;

            // 字幕文件通常不大；超大文件只读前 4MB，避免一条坏数据卡住整个匹配。
            const long MaxBytes = 4L * 1024 * 1024;
            var info = new FileInfo(path);
            string text;
            if (info.Length <= MaxBytes)
            {
                text = File.ReadAllText(path, DetectEncoding(path));
            }
            else
            {
                using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                var buffer = new byte[MaxBytes];
                int read = stream.Read(buffer, 0, buffer.Length);
                text = DetectEncodingFromBytes(buffer, read).GetString(buffer, 0, read);
            }

            if (text.Length == 0) return null;

            double last = -1;
            foreach (Match m in ClockLineRegex.Matches(text))
            {
                double end = ToSeconds(m.Groups["h2"].Value, m.Groups["m2"].Value,
                                       m.Groups["s2"].Value, m.Groups["ms2"].Value);
                if (end > last) last = end;
            }
            if (last < 0)
            {
                foreach (Match m in AssDialogueRegex.Matches(text))
                {
                    double end = ToSeconds(m.Groups["h2"].Value, m.Groups["m2"].Value,
                                           m.Groups["s2"].Value, m.Groups["ms2"].Value);
                    if (end > last) last = end;
                }
            }

            return last > 0 ? last : null;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>批量读取，只返回读成功的项。</summary>
    public static IReadOnlyDictionary<string, double> ReadMany(IEnumerable<string> paths)
    {
        var map = new Dictionary<string, double>(StringComparer.Ordinal);
        foreach (string p in paths)
        {
            double? d = Read(p);
            if (d.HasValue) map[p] = d.Value;
        }
        return map;
    }

    private static double ToSeconds(string h, string m, string s, string ms)
    {
        double total = 0;
        if (int.TryParse(h, out int hh)) total += hh * 3600;
        if (int.TryParse(m, out int mm)) total += mm * 60;
        if (int.TryParse(s, out int ss)) total += ss;
        if (ms.Length > 0)
        {
            // 「,5」= 500ms，「,05」= 50ms，「,005」= 5ms
            double frac = double.Parse(ms, CultureInfo.InvariantCulture) / Math.Pow(10, ms.Length);
            total += frac;
        }
        return total;
    }

    private static Encoding DetectEncoding(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        var head = new byte[4];
        int read = stream.Read(head, 0, head.Length);
        return DetectEncodingFromBytes(head, read);
    }

    private static Encoding DetectEncodingFromBytes(byte[] head, int length)
    {
        if (length >= 3 && head[0] == 0xEF && head[1] == 0xBB && head[2] == 0xBF) return Encoding.UTF8;
        if (length >= 2 && head[0] == 0xFF && head[1] == 0xFE) return Encoding.Unicode;
        if (length >= 2 && head[0] == 0xFE && head[1] == 0xFF) return Encoding.BigEndianUnicode;
        return Encoding.UTF8;
    }
}
