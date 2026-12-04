using System.Text;
using System.Text.RegularExpressions;
using SubFusion.Core;

namespace SubFusion.Core.Matching;

/// <summary>
/// 文件名 → <see cref="MediaName"/> 的结构化解析器。
///
/// 与旧 <see cref="Services.NameNormalizer.Analyze"/> 的关系：并存，不替代。
/// 旧的只切出「标题 / 语言 / 集号 / 尾巴」四样东西，够用于加权相似度；
/// 新的把发布组、片源、分辨率、编码、年份、多集、目录先验全部抽成独立字段，
/// 供证据打分与硬门使用。
///
/// 解析顺序（借鉴 anitomy 的「先按括号切组、再切词、再匹配模式」）：
/// <list type="number">
/// <item>剥离末尾的点分语言段与内层容器（<c>Show.mkv.zh.srt</c> → 语言 chi、容器 mkv、主干 Show）；</item>
/// <item>在主干上切分「中文字符紧贴 SxxExx」这类粘连写法；</item>
/// <item>按正则抽取季集号（含多集范围），并把命中的字符位置抹掉，避免被当成标题词；</item>
/// <item>剩余文本按括号切成组，再按分隔符切成词，逐词归类；</item>
/// <item>从父目录补充季号与年份（文件名优先）。</item>
/// </list>
/// </summary>
public static class MediaNameParser
{
    #region 词表

    private static readonly char[] SepChars =
    {
        ' ', '\u3000', '\t', '.', '_', '-', '+', '&', '·', '—', '–', ',', '\'', '!', '?', '~', '@', '#',
    };

    private static readonly HashSet<string> SourceWords = new(StringComparer.Ordinal)
    {
        "bluray", "blu", "bdrip", "brrip", "bdremux", "remux", "webrip", "webdl", "web", "hdtv", "hdtvrip",
        "hdrip", "dvdrip", "dvdscr", "dvd", "hdvd", "hddvd", "tvrip", "vhs", "cam", "ts", "tc", "ppv",
        "amzn", "nf", "dsnp", "hmax", "atvp", "pcok", "itunes", "uhd",
    };

    private static readonly HashSet<string> VideoCodecWords = new(StringComparer.Ordinal)
    {
        "x264", "x265", "h264", "h265", "hevc", "avc", "av1", "xvid", "divx", "mpeg2", "vc1", "vp9",
    };

    private static readonly HashSet<string> AudioCodecWords = new(StringComparer.Ordinal)
    {
        "aac", "ac3", "eac3", "dts", "dtshd", "truehd", "flac", "opus", "mp3", "atmos", "dd", "ddp", "lpcm",
    };

    private static readonly HashSet<string> ProfileWords = new(StringComparer.Ordinal)
    {
        "8bit", "10bit", "12bit", "hdr", "hdr10", "hdr10plus", "sdr", "dv", "dolbyvision", "hlg",
    };

    private static readonly HashSet<string> EditionWords = new(StringComparer.Ordinal)
    {
        "proper", "repack", "internal", "extended", "unrated", "remastered", "uncut", "limited",
        "directors", "director", "cut", "imax", "criterion", "special", "edition", "complete",
    };

    /// <summary>数字后带这些单位时它不是集号（10bit / 2000k / 24fps / 6ch）。</summary>
    private static readonly HashSet<string> NonEpisodeUnits = new(StringComparer.Ordinal)
    {
        "bit", "kbps", "k", "mbps", "fps", "hz", "khz", "ch", "channel", "sec", "s", "min", "ms", "p", "i",
    };

    /// <summary>「这是字幕」的任务词，从标题里剔除。中文只在分隔符边界生效，避免删掉正常词。</summary>
    private static readonly Regex TaskMarkerRegex = new(
        @"(?<![A-Za-z])(?:subtitles?|subs?|captions?)(?![A-Za-z])" +
        @"|(?:^|(?<=[\s._\-\[(]))(?:字幕組|字幕组|字幕|中字|双语|雙語|简繁|簡繁|特效)(?=$|[\s._\-\])])",
        RegexOptions.Compiled | RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

    private static readonly Regex ResolutionRegex = new(
        @"^(?:\d{3,4}[pi]|[248]k|uhd|fhd|hd|sd)$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

    private static readonly Regex RipRegex = new(
        "^[a-z]{2,12}rip$", RegexOptions.Compiled | RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

    private static readonly Regex CrcRegex = new(
        @"^(?<crc>[0-9A-Fa-f]{8})$", RegexOptions.Compiled | RegexOptions.CultureInvariant);

    /// <summary>中/日/韩字符与紧贴的 SxxExx 之间插入分隔（双峰S02E01 / S02E01双峰）。</summary>
    private static readonly Regex GluedSeasonEpisodeRegex = new(
        @"(?<=[\u4e00-\u9fff\u3040-\u30ff\uac00-\ud7af])(?=s[0-9]{1,2}e[0-9]{1,4})" +
        @"|(?<=s[0-9]{1,2}e[0-9]{1,4})(?=[\u4e00-\u9fff\u3040-\u30ff\uac00-\ud7af])",
        RegexOptions.Compiled | RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

    // ---- 季集号 -------------------------------------------------------------

    /// <summary>S02E01 / S2E1 / S02E01E02 / S01E01-E03 / S01E01-02 / S02E01v2。</summary>
    private static readonly Regex SeasonEpisodeRegex = new(
        @"(?<![A-Za-z0-9])s(?<s>\d{1,2})[.\-_ ]?e(?<e>\d{1,4})" +
        // 连写多集只能用 . _ 空格 或无分隔符：S01E01E02 / S01E01.E02。
        // 用 - 或 ~ 连接的是「范围」（S01E03-E05 → 3,4,5），必须走下面那一组，
        // 否则 E05 会被当成「第二个集号」，中间的 04 直接丢失。
        @"(?:[._ ]?e(?<e2>\d{1,4}))?" +
        @"(?:[.\-_~](?:e(?<e4>\d{1,4})|(?<e3>\d{1,3}))(?![0-9A-Za-z]))?" +
        @"(?:v(?<v>\d+))?(?![0-9])",
        RegexOptions.Compiled | RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

    /// <summary>EP03 / E03 / Episode.3。</summary>
    private static readonly Regex EpisodePrefixRegex = new(
        @"(?<![A-Za-z0-9])(?:episode|ep|e)[.\-_ ]?(?<e>\d{1,4})(?:[.\-_~](?<e2>\d{1,4}))?(?![0-9])",
        RegexOptions.Compiled | RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

    /// <summary>第01集 / 第十二话 / 第01-02集。</summary>
    private static readonly Regex CjkEpisodeRegex = new(
        @"第\s*(?<e>\d{1,4})\s*(?:[-~到至]\s*(?<e2>\d{1,4})\s*)?[集话話期回]",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    /// <summary>只有季号：S02 / Season 2 / Season.02 / 2nd Season / 第二季 / 第2季。</summary>
    private static readonly Regex SeasonOnlyRegex = new(
        @"(?<![A-Za-z0-9])(?:s(?<s>\d{1,2})|season[.\-_ ]?(?<s2>\d{1,2})|(?<s3>\d{1,2})(?:st|nd|rd|th)[.\-_ ]?season)(?![0-9A-Za-z])" +
        @"|第\s*(?<s4>\d{1,2})\s*季",
        RegexOptions.Compiled | RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

    /// <summary>目录名里的季号（与文件名同一套写法，但更宽松）。</summary>
    private static readonly Regex DirSeasonRegex = new(
        @"(?<![A-Za-z0-9])(?:season[.\-_ ]?(?<a>\d{1,2})|s(?<b>\d{1,2})(?![0-9A-Za-z]))(?![0-9])" +
        @"|第\s*(?<c>\d{1,2})\s*季",
        RegexOptions.Compiled | RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

    private static readonly Regex YearRegex = new(
        @"(?<![0-9])(?<y>(?:19|20)\d{2})(?![0-9])",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    /// <summary>末尾的 <c>-GRP</c> 发布组标记。</summary>
    private static readonly Regex TrailingGroupRegex = new(
        @"-(?<g>[A-Za-z][A-Za-z0-9]{1,19})$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    /// <summary>字幕目录名（不参与标题、不阻断向上找季号）。</summary>
    private static readonly HashSet<string> SubtitleDirNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "subs", "sub", "subtitle", "subtitles", "字幕", "字幕组", "字幕組", "中字",
    };

    #endregion

    #region 对外入口

    /// <summary>解析单个路径。任何异常都降级为「只有文件名的最小结果」，不抛。</summary>
    public static MediaName Parse(string path)
    {
        try
        {
            return ParseCore(path);
        }
        catch
        {
            string name = SafeFileName(path);
            return new MediaName { FullPath = path, FileName = name };
        }
    }

    /// <summary>批量解析，保持输入顺序。</summary>
    public static IReadOnlyList<MediaName> ParseAll(IEnumerable<string> paths)
    {
        var list = new List<MediaName>();
        foreach (string p in paths) list.Add(Parse(p));
        return list;
    }

    #endregion

    #region 主流程

    private static MediaName ParseCore(string path)
    {
        string fileName = SafeFileName(path);
        string directory = NormalizeDir(SafeDirName(path));
        string realExt = Path.GetExtension(fileName).ToLowerInvariant();
        bool isSub = Constants.SubExts.Contains(realExt);
        bool isBitmap = Constants.BitmapSubExts.Contains(realExt);

        var langs = new HashSet<string>(StringComparer.Ordinal);
        var langTags = new List<string>();
        string container = realExt.TrimStart('.');

        // 1) 剥离末尾的点分语言段与内层容器
        string stem = Path.GetFileNameWithoutExtension(fileName) ?? "";
        for (int guard = 0; guard < 8; guard++)
        {
            int dot = stem.LastIndexOf('.');
            if (dot <= 0) break;
            string key = stem[(dot + 1)..].Trim();
            if (TryLanguages(key, langs, langTags)) { stem = stem[..dot]; continue; }
            if (IsContainerName(key)) { container = key.ToLowerInvariant(); stem = stem[..dot]; continue; }
            break;
        }
        string stemKey = MediaName.BuildTitleKey(stem);

        // 2) 中文字符与季集号粘连时插入分隔
        stem = GluedSeasonEpisodeRegex.Replace(stem, " ");

        // 3) 抽取季集号（并抹掉对应字符，避免它们混进标题词）
        var season = default(int?);
        var episodes = new List<int>();
        bool explicitEpisode = false;
        string work = stem;

        void Blank(int start, int len)
        {
            var sb = new StringBuilder(work);
            for (int i = start; i < start + len && i < sb.Length; i++) sb[i] = ' ';
            work = sb.ToString();
        }

        foreach (Match m in SeasonEpisodeRegex.Matches(work))
        {
            if (!int.TryParse(m.Groups["s"].Value, out int s)) continue;
            if (!int.TryParse(m.Groups["e"].Value, out int e)) continue;
            season ??= s;
            AddEpisode(episodes, e);
            if (m.Groups["e2"].Success && int.TryParse(m.Groups["e2"].Value, out int e2)) AddEpisode(episodes, e2);
            // S01E03-E05 / S01E03-05：范围要展开成 3,4,5，否则「第 4 集的字幕」挂不上。
            string? rangeEnd = m.Groups["e4"].Success ? m.Groups["e4"].Value
                             : m.Groups["e3"].Success ? m.Groups["e3"].Value
                             : null;
            if (rangeEnd is not null && int.TryParse(rangeEnd, out int e3))
                AddEpisodeRange(episodes, e, e3);
            explicitEpisode = true;
            Blank(m.Index, m.Length);
        }

        foreach (Match m in EpisodePrefixRegex.Matches(work))
        {
            if (!int.TryParse(m.Groups["e"].Value, out int e)) continue;
            AddEpisode(episodes, e);
            if (m.Groups["e2"].Success && int.TryParse(m.Groups["e2"].Value, out int e2)) AddEpisode(episodes, e2);
            explicitEpisode = true;
            Blank(m.Index, m.Length);
        }

        foreach (Match m in CjkEpisodeRegex.Matches(work))
        {
            if (!int.TryParse(m.Groups["e"].Value, out int e)) continue;
            AddEpisode(episodes, e);
            if (m.Groups["e2"].Success && int.TryParse(m.Groups["e2"].Value, out int e2))
                AddEpisodeRange(episodes, e, e2);
            explicitEpisode = true;
            Blank(m.Index, m.Length);
        }

        if (season is null)
        {
            foreach (Match m in SeasonOnlyRegex.Matches(work))
            {
                string raw = m.Groups["s"].Success ? m.Groups["s"].Value
                           : m.Groups["s2"].Success ? m.Groups["s2"].Value
                           : m.Groups["s3"].Success ? m.Groups["s3"].Value
                           : m.Groups["s4"].Value;
                if (!int.TryParse(raw, out int s)) continue;
                season = s;
                Blank(m.Index, m.Length);
                break;
            }
        }

        // 4) 按括号切组、按分隔符切词，逐词归类
        var title = new List<string>();
        var altTitles = new List<string>();
        var tailWords = new List<string>();
        var group = "";
        var source = "";
        var resolution = "";
        var vcodec = "";
        var acodec = "";
        int? year = null;
        string? crc = null;

        // 末尾 -GRP
        Match tg = TrailingGroupRegex.Match(work.TrimEnd());
        if (tg.Success)
        {
            string g = tg.Groups["g"].Value;
            if (!IsTechWord(g) && !IsAllDigits(g))
            {
                group = g;
                work = work[..(work.Length - tg.Length)];
            }
        }

        List<Segment> segments = SplitSegments(work);
        bool firstBracketSeen = false;
        int lastTechIndex = -1;
        var flat = new List<(string Word, bool Bracketed, bool FirstBracket)>();

        foreach (Segment seg in segments)
        {
            foreach (string word in SplitWords(seg.Text))
            {
                if (word.Length == 0) continue;
                flat.Add((word, seg.Open != '\0', seg.Open != '\0' && !firstBracketSeen));
            }
            if (seg.Open != '\0') firstBracketSeen = true;
        }

        // 第一遍：识别明确的技术词与语言，确定「技术尾巴」的起点
        for (int i = 0; i < flat.Count; i++)
        {
            if (IsTechWord(flat[i].Word) || IsLanguageWord(flat[i].Word)) lastTechIndex = i;
        }

        for (int i = 0; i < flat.Count; i++)
        {
            (string word, bool bracketed, bool firstBracket) = flat[i];
            string lower = word.ToLowerInvariant();

            if (TryLanguages(word, langs, langTags)) continue;

            if (TaskMarkerRegex.IsMatch(word)) continue;

            if (ResolutionRegex.IsMatch(lower)) { if (resolution.Length == 0) resolution = lower; continue; }

            if (SourceWords.Contains(lower)) { if (source.Length == 0) source = NormalizeSource(lower); continue; }

            if (VideoCodecWords.Contains(lower)) { if (vcodec.Length == 0) vcodec = lower; continue; }

            if (AudioCodecWords.Contains(lower)) { if (acodec.Length == 0) acodec = lower; continue; }

            if (ProfileWords.Contains(lower) || EditionWords.Contains(lower) || IsNoiseWord(lower))
            {
                if (i > lastTechIndex - 3) tailWords.Add(lower);
                continue;
            }

            // 年份：只在独立 4 位数字、且不是分辨率/编码的一部分时成立
            if (word.Length == 4 && IsAllDigits(word))
            {
                int y = int.Parse(word);
                if (y is >= 1900 and <= 2099)
                {
                    if (year is null && resolution.Length == 0) year = y;
                    else altTitles.Add(word);
                    continue;
                }
            }

            // CRC32：整段都是 8 位十六进制
            Match crcMatch = CrcRegex.Match(word);
            if (crcMatch.Success && word.Length == 8 && word.Any(char.IsAsciiLetter))
            {
                crc ??= word.ToUpperInvariant();
                continue;
            }

            // 发布组：首个方括号内容，且不是技术词/纯数字/纯标点
            if (firstBracket && group.Length == 0 && i == 0)
            {
                string bare = new(word.Where(char.IsLetterOrDigit).ToArray());
                if (bare.Length is >= 2 and <= 20 && !IsAllDigits(bare) && !IsTechWord(word))
                {
                    group = word;
                    continue;
                }
            }

            // 标题词：字母或 CJK 开头
            if (IsTitleWord(word))
            {
                title.Add(word);
                if (i > lastTechIndex - 3 && lastTechIndex >= 0) tailWords.Add(lower);
            }
        }

        // 5) 裸数字兜底为「弱集号」：只有显式季集号缺失时才考虑
        if (episodes.Count == 0 && season is null)
        {
            for (int i = 0; i < flat.Count; i++)
            {
                string word = flat[i].Word;
                if (!IsAllDigits(word) || word.Length > 3) continue;
                string prev = i > 0 ? flat[i - 1].Word.ToLowerInvariant() : "";
                string next = i + 1 < flat.Count ? flat[i + 1].Word.ToLowerInvariant() : "";
                if (NonEpisodeUnits.Contains(prev) || NonEpisodeUnits.Contains(next)) continue;
                if (prev.Length > 0 && prev[^1] is 'x' or 'X') continue;
                // 紧挨着年份的裸数字多半是片名里的序号（Movie.Title.2.2021），不是集号。
                if (IsYearToken(prev) || IsYearToken(next)) continue;
                AddEpisode(episodes, int.Parse(word));
                title.RemoveAll(t => string.Equals(t, word, StringComparison.Ordinal));
                break;
            }
        }

        // 6) 目录先验
        (int? dirSeason, int? dirYear) = ParseDirectoryPrior(directory);

        MediaKind kind = episodes.Count > 0 || season.HasValue ? MediaKind.Episode
                       : year.HasValue ? MediaKind.Movie
                       : MediaKind.Unknown;

        return new MediaName
        {
            FullPath = path,
            FileName = fileName,
            Directory = directory,
            Kind = kind,
            Title = string.Join(" ", title),
            TitleTokens = title,
            AltTitles = altTitles,
            Year = year ?? dirYear,
            Season = season,
            SeasonFromDir = dirSeason,
            Episodes = episodes,
            ReleaseGroup = group,
            Source = source,
            Resolution = resolution,
            VideoCodec = vcodec,
            AudioCodec = acodec,
            Languages = langs,
            LanguageTags = langTags,
            StemKey = stemKey,
            Tail = string.Join(" ", tailWords),
            Container = container,
            Crc32 = crc,
            IsSubtitle = isSub,
            IsBitmapSubtitle = isBitmap,
            EpisodeIsExplicit = explicitEpisode,
        };
    }

    #endregion

    #region 辅助

    private readonly record struct Segment(string Text, char Open);

    private static void AddEpisode(List<int> list, int value)
    {
        if (value < 0) return;
        if (!list.Contains(value)) list.Add(value);
    }

    /// <summary>
    /// 展开集号范围。上限 200 集是为了防止 <c>S01E01-9999</c> 这种坏名字把列表撑爆；
    /// 超出时只记两端，剩下的交给用户判断。
    /// </summary>
    private static void AddEpisodeRange(List<int> list, int from, int to)
    {
        if (from > to) (from, to) = (to, from);
        if (to - from > 200) { AddEpisode(list, from); AddEpisode(list, to); return; }
        for (int i = from; i <= to; i++) AddEpisode(list, i);
    }

    /// <summary>按括号切段：括号内容单独成段，括号外的文本各自成段。未闭合的括号按普通文字处理。</summary>
    private static List<Segment> SplitSegments(string text)
    {
        var segments = new List<Segment>();
        var buffer = new StringBuilder();
        int i = 0;
        while (i < text.Length)
        {
            char c = text[i];
            if (c is '[' or '(' or '{')
            {
                if (buffer.Length > 0) { segments.Add(new Segment(buffer.ToString(), '\0')); buffer.Clear(); }
                char close = c switch { '[' => ']', '(' => ')', _ => '}' };
                int end = text.IndexOf(close, i + 1);
                if (end < 0)
                {
                    buffer.Append(text, i + 1, text.Length - i - 1);
                    i = text.Length;
                    break;
                }
                segments.Add(new Segment(text[(i + 1)..end], c));
                i = end + 1;
                continue;
            }
            buffer.Append(c);
            i++;
        }
        if (buffer.Length > 0) segments.Add(new Segment(buffer.ToString(), '\0'));
        return segments;
    }

    private static IEnumerable<string> SplitWords(string text)
    {
        foreach (string raw in text.Split(SepChars, StringSplitOptions.RemoveEmptyEntries))
        {
            string word = raw.Trim('[', ']', '(', ')', '{', '}');
            if (word.Length == 0) continue;
            if (word.All(c => SepChars.Contains(c))) continue;
            yield return word;
        }
    }

    private static bool IsContainerName(string key)
    {
        string ext = "." + key.ToLowerInvariant();
        return Constants.VideoExts.Contains(ext) || Constants.SubExts.Contains(ext) ||
               key.ToLowerInvariant() is "mkv" or "mp4" or "avi" or "mov" or "ts" or "m2ts" or "webm";
    }

    private static bool IsAllDigits(string s) => s.Length > 0 && s.All(char.IsAsciiDigit);

    private static bool IsYearToken(string s)
        => s.Length == 4 && IsAllDigits(s) && int.TryParse(s, out int y) && y is >= 1900 and <= 2099;

    private static bool IsNoiseWord(string lower)
    {
        if (RipRegex.IsMatch(lower)) return true;
        if (lower is "dl" or "bd" or "hd" or "sd" or "rip" or "hdrip" or "dvd" or "tv" or "v2" or "rev") return true;
        if (lower.Length > 1 && lower.All(char.IsAsciiDigit)) return false;
        return false;
    }

    /// <summary>技术词：分辨率、片源、编码、配置、版本词、CRC、纯数字以外的短标记。</summary>
    private static bool IsTechWord(string word)
    {
        string lower = word.ToLowerInvariant();
        if (lower.Length == 0) return true;
        if (ResolutionRegex.IsMatch(lower)) return true;
        if (SourceWords.Contains(lower)) return true;
        if (VideoCodecWords.Contains(lower)) return true;
        if (AudioCodecWords.Contains(lower)) return true;
        if (ProfileWords.Contains(lower)) return true;
        if (EditionWords.Contains(lower)) return true;
        if (RipRegex.IsMatch(lower)) return true;
        if (IsNoiseWord(lower)) return true;
        if (Regex.IsMatch(lower, @"^\d{3,4}x\d{3,4}$")) return true;
        if (Regex.IsMatch(lower, @"^\d+(\.\d+)?(ch|bit|kbps|mbps|fps|k|s|ms)$")) return true;
        if (Regex.IsMatch(lower, @"^[0-9a-f]{8}$") && lower.Any(char.IsAsciiLetter)) return true;
        return false;
    }

    private static bool IsLanguageWord(string word) => TryLanguages(word, null, null);

    /// <summary>把 <c>chs&amp;eng</c> / <c>简英</c> / <c>zh-CN</c> 这类写法拆成语言码收集起来。</summary>
    private static bool TryLanguages(string raw, HashSet<string>? into, List<string>? tags)
    {
        string key = raw.Trim().Trim('.', '_', '-', '[', ']', '(', ')', '{', '}').ToLowerInvariant();
        if (key.Length == 0) return false;

        if (Constants.TypedLangHints.TryGetValue(key, out string? single))
        {
            into?.Add(single);
            AddTag(tags, key);
            return true;
        }

        foreach (char sep in new[] { '&', '+' })
        {
            if (!key.Contains(sep)) continue;
            string[] parts = key.Split(sep, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length < 2) continue;
            var hits = new List<string>();
            foreach (string part in parts)
                if (Constants.TypedLangHints.TryGetValue(part.Trim(), out string? hit)) hits.Add(hit);
            if (hits.Count == parts.Length)
            {
                if (into is not null) foreach (string h in hits) into.Add(h);
                AddTag(tags, key);
                return true;
            }
        }

        // .zh-CN / .pt-BR
        int dash = key.IndexOf('-');
        if (dash > 0 && Constants.TypedLangHints.TryGetValue(key[..dash], out string? region))
        {
            into?.Add(region);
            AddTag(tags, key);
            return true;
        }
        return false;
    }

    private static void AddTag(List<string>? tags, string tag)
    {
        if (tags is null) return;
        // 双语写法（chs&eng / 简英）要拆成两个标记，否则「同集的两份字幕」会因为
        // 标记串不同而被当成同一份，或者反过来无法区分简繁。
        foreach (string part in tag.Split(new[] { '&', '+' }, StringSplitOptions.RemoveEmptyEntries))
        {
            string key = part.Trim();
            if (key.Length == 0) continue;
            if (!tags.Contains(key, StringComparer.Ordinal)) tags.Add(key);
        }
    }

    private static string NormalizeSource(string lower) => lower switch
    {
        "blu" or "bdrip" or "brrip" or "bdremux" => "bluray",
        "webdl" or "web" => "web",
        "hdtvrip" => "hdtv",
        _ => lower,
    };

    private static bool IsTitleWord(string word)
    {
        string trimmed = word.TrimStart('-', '_', '.', '+', '&');
        if (trimmed.Length == 0) return false;
        char first = trimmed[0];
        if (IsCjk(first)) return true;
        if (!char.IsAsciiLetter(first)) return false;
        string lower = trimmed.ToLowerInvariant();
        if (ResolutionRegex.IsMatch(lower)) return false;
        if (IsTechWord(lower)) return false;
        // 全大写 2~12 位纯字母：发布组式缩写，标题里基本不出现
        if (trimmed.Length is >= 2 and <= 12 && trimmed.All(char.IsAsciiLetter) && trimmed.All(char.IsUpper))
            return false;
        return true;
    }

    private static bool IsCjk(char c) =>
        (c >= '\u4e00' && c <= '\u9fff') ||
        (c >= '\u3040' && c <= '\u30ff') ||
        (c >= '\uac00' && c <= '\ud7af');

    /// <summary>从目录链推断季号与年份：就近的季号优先，字幕目录不阻断向上查找。</summary>
    private static (int? Season, int? Year) ParseDirectoryPrior(string directory)
    {
        if (string.IsNullOrEmpty(directory)) return (null, null);
        int? season = null;
        int? year = null;
        string current = directory;
        for (int depth = 0; depth < 4; depth++)
        {
            string leaf = Path.GetFileName(current);
            if (string.IsNullOrEmpty(leaf)) break;

            if (season is null && !SubtitleDirNames.Contains(leaf))
            {
                Match m = DirSeasonRegex.Match(leaf);
                if (m.Success)
                {
                    string raw = m.Groups["a"].Success ? m.Groups["a"].Value
                               : m.Groups["b"].Success ? m.Groups["b"].Value
                               : m.Groups["c"].Value;
                    if (int.TryParse(raw, out int s) && s is >= 1 and <= 99) season = s;
                }
            }

            if (year is null)
            {
                Match y = YearRegex.Match(leaf);
                if (y.Success && int.TryParse(y.Groups["y"].Value, out int yy)) year = yy;
            }

            string? up = Path.GetDirectoryName(current);
            if (string.IsNullOrEmpty(up) || up == current) break;
            current = up;
        }
        return (season, year);
    }

    private static string SafeFileName(string path)
    {
        try { return Path.GetFileName(path) ?? path; }
        catch { return path; }
    }

    private static string SafeDirName(string path)
    {
        try { return Path.GetDirectoryName(path) ?? ""; }
        catch { return ""; }
    }

    private static string NormalizeDir(string? dir)
    {
        if (string.IsNullOrEmpty(dir)) return "";
        try { return Path.TrimEndingDirectorySeparator(Path.GetFullPath(dir.Replace('/', '\\'))); }
        catch { return dir; }
    }

    #endregion
}
