using System.Text.RegularExpressions;

namespace SubFusion.Core.Services;

/// <summary>
/// 落在「模糊区间」的推测对应（同名视频明显更合适却没能挂上，例如视频已挂满或只允许一条字幕）。
/// 1.1 起这类结果不自动挂载，只交给界面提示，避免多集连续剧里把字幕错挂到别人身上。
/// </summary>
public sealed record FuzzyMatch(string Subtitle, string Video, double Score);

public sealed record MatchResult(
    Dictionary<string, List<string>> Mapping,
    List<string> Unmatched,
    IReadOnlyList<FuzzyMatch>? Fuzzy = null,
    int ConflictCount = 0,
    IReadOnlyList<Matching.SubtitleAssignment>? Suggested = null,
    IReadOnlyDictionary<(string Subtitle, string Video), Matching.MatchEvidence>? Evidence = null)
{
    /// <summary>有推测对应但没自动挂载的字幕（界面用来提示，不计入「未匹配」）。</summary>
    public IReadOnlyList<FuzzyMatch> FuzzyMatches => Fuzzy ?? (IReadOnlyList<FuzzyMatch>)Array.Empty<FuzzyMatch>();

    /// <summary>
    /// v2 引擎给出的「疑似匹配」：证据够但不足以自动挂载，交给用户一键确认。
    /// 旧引擎走不到这条路径，恒为空。
    /// </summary>
    public IReadOnlyList<Matching.SubtitleAssignment> SuggestedMatches =>
        Suggested ?? (IReadOnlyList<Matching.SubtitleAssignment>)Array.Empty<Matching.SubtitleAssignment>();

    /// <summary>查询某个字幕对某个视频的证据明细；旧引擎没有，返回 null。</summary>
    public Matching.MatchEvidence? Explain(string subtitle, string video)
        => Evidence is not null && Evidence.TryGetValue((subtitle, video), out Matching.MatchEvidence? e) ? e : null;
}

/// <summary>
/// 原 core.match_subtitles：字幕按文件名自动匹配到最佳视频。
/// 1.1 起打分改为可解释的加权模型，并加入目录、集数与竞争约束，专门修好
/// 「同目录、只有扩展名不同」的字幕匹配不上的问题：
///
/// <list type="number">
/// <item>字符：标题相似度（difflib 比率）·0.85；</item>
/// <item>词级：其它 token 的重合度（Jaccard）·0.15，用来区分 01/02 这种标题相近的集数；</item>
/// <item>集数：两边都识别出集数但不一致 → 直接判定不匹配；</item>
/// <item>目录：字幕与视频目录不同 → 文本字幕判定不匹配，图形字幕（sup/sub）权重减半；</item>
/// <item>同目录、标题与集数都一致（只是扩展名/语言不同）→ 分数记为 1.0，优先分配；</item>
/// <item>一对一：一份字幕只挂一个视频；同一集在一个视频下只留分数最高的一份字幕。</item>
/// </list>
/// </summary>
public static class SubtitleMatcher
{
    private const double TitleWeight = 0.85;
    private const double TokenWeight = 0.15;
    private const double BitmapScopeFactor = 0.5;

    /// <summary>
    /// 同目录、同季集号、但两边标题分属不同语言体系时的配对分。
    ///
    /// 中文压制组习惯写「双峰S02E01.srt」，英文源写 Twin.Peaks.S02E01.Coma.…mkv。
    /// 两者标题词的字符集完全不重叠，标题相似度恒为 0，任何权重组合都到不了阈值，
    /// 于是整季字幕一份都挂不上（实测 22/22 未匹配）。这类文件名里唯一可靠的线索
    /// 就是季 + 集，所以用它兜底。
    ///
    /// 定为 0.93：低于「同名（0.98 / 1.0）」，保证真正同名的字幕永远优先；
    /// 高于默认阈值 0.72，让跨语言配对能自动挂上。
    /// </summary>
    private const double CrossLanguageScoreValue = 0.93;

    private sealed class Candidate
    {
        public required string Sub { get; init; }
        public string SubEpisode { get; init; } = "";
        public required string Video { get; init; }
        public double Score { get; init; }
        public bool InScope { get; init; }
        public bool Exact { get; init; }
    }

    /// <summary>
    /// v2 引擎入口：结构化解析 + 证据打分 + 间隔分档。
    ///
    /// 与 <see cref="Match"/> 的关系是「并存」而不是「替换」：调用方按设置选择走哪条路，
    /// 这样重构期间旧行为随时可回退，两套结果也能对同一批输入做对比。
    /// </summary>
    public static MatchResult MatchV2(IReadOnlyList<string> videos,
                                      IReadOnlyList<string> subtitles,
                                      Matching.MatchPolicy? policy = null,
                                      bool oneSubPerVideo = false,
                                      IReadOnlyDictionary<string, double>? videoDurations = null,
                                      IReadOnlyDictionary<string, double>? subtitleDurations = null)
    {
        Matching.SubtitleMatchOutcome outcome = Matching.SubtitleMatchEngine.Match(
            videos, subtitles, policy, oneSubPerVideo, videoDurations, subtitleDurations);

        // 旧接口的「模糊提示」在 v2 里被「疑似匹配」取代，这里把疑似项投影成 FuzzyMatch，
        // 保证任何仍在读 FuzzyMatches 的旧调用点都不会因为引擎切换而突然变空。
        var fuzzy = outcome.Suggested
            .Select(s => new FuzzyMatch(s.Subtitle, s.Video, s.Score))
            .ToList();

        return new MatchResult(outcome.Mapping, outcome.Unmatched, fuzzy, outcome.ConflictCount,
                               outcome.Suggested, outcome.Evidence);
    }

    /// <summary>
    /// 按设置分派：<paramref name="useV2"/> 为真走 v2 引擎，否则走 1.x 的加权相似度。
    /// 旧浮点阈值在 v2 下映射成档位（严格 / 标准 / 宽松），不再直接参与打分。
    /// </summary>
    public static MatchResult MatchAuto(IReadOnlyList<string> videos,
                                        IReadOnlyList<string> subtitles,
                                        bool useV2,
                                        double threshold = Constants.DefaultThreshold,
                                        bool oneSubPerVideo = false,
                                        IReadOnlyDictionary<string, double>? videoDurations = null,
                                        IReadOnlyDictionary<string, double>? subtitleDurations = null)
        => useV2
            ? MatchV2(videos, subtitles, Matching.MatchPolicy.FromLegacyThreshold(threshold),
                      oneSubPerVideo, videoDurations, subtitleDurations)
            : Match(videos, subtitles, threshold, oneSubPerVideo);

    public static MatchResult Match(IReadOnlyList<string> videos,
                                    IReadOnlyList<string> subtitles,
                                    double threshold = Constants.DefaultThreshold,
                                    bool oneSubPerVideo = false)
    {
        var mapping = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        foreach (string v in videos) mapping[v] = new List<string>();

        var videoSigs = new Dictionary<string, (NameSignature Sig, string Dir)>(StringComparer.Ordinal);
        foreach (string v in videos)
            videoSigs[v] = (NameNormalizer.Analyze(v), NormalizeDir(Path.GetDirectoryName(v)));

        // 「同目录 + 同季 + 同集」出现不止一个视频时，季集号就不再是唯一线索
        // （两部剧各有 S02E01）。这种位置不参与跨语言兜底配对，
        // 宁可留给用户手动指定，也不要自动挂到错的剧上。
        var slotCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (string v in videos)
        {
            (NameSignature vs, string vd) = videoSigs[v];
            if (string.IsNullOrEmpty(vs.Episode)) continue;
            string key = vd + "|" + vs.Season + "|" + vs.Episode;
            slotCounts[key] = slotCounts.TryGetValue(key, out int c) ? c + 1 : 1;
        }

        // 1) 每份字幕 × 每个视频打分（只看目录内的视频：跨目录本来就判定不匹配）
        var unmatched = new List<string>();
        var bySub = new Dictionary<string, List<Candidate>>(StringComparer.Ordinal);
        foreach (string sub in subtitles)
        {
            NameSignature subSig = NameNormalizer.Analyze(sub);
            string subDir = NormalizeDir(Path.GetDirectoryName(sub));
            bool bitmap = Constants.BitmapSubExts.Contains(Path.GetExtension(sub).ToLowerInvariant());
            string titleKey = Key(subSig.Title);

            var list = new List<Candidate>();
            foreach (string video in videos)
            {
                (NameSignature vSig, string vDir) = videoSigs[video];
                bool sameDir = string.Equals(subDir, vDir, StringComparison.OrdinalIgnoreCase);

                bool slotUnique = !string.IsNullOrEmpty(vSig.Episode) &&
                                  slotCounts.TryGetValue(vDir + "|" + vSig.Season + "|" + vSig.Episode,
                                                         out int slotCount) && slotCount == 1;
                double score = Score(subSig, vSig, sameDir, bitmap, slotUnique);
                if (score <= 0.0 || score < threshold) continue;       // 0 表示「明确不匹配」，与阈值无关

                bool exact = sameDir && titleKey.Length > 0 && titleKey == Key(vSig.Title) &&
                             string.Equals(subSig.Episode ?? "", vSig.Episode ?? "", StringComparison.Ordinal);
                if (exact)
                {
                    // 只是扩展名/语言/集数标记不同：直接配对。视频名比字幕名多带的尾巴
                    // （Movie.2021.2160p.mkv 对 Movie.2021.zh.srt）只按 0.90 算，
                    // 免得它盖过真正同名的那份视频（Movie.2021.1080p.…）。
                    // 视频只是比字幕多了「技术尾巴」（Show.S01E01.zh.srt 对
                    // Show.S01E01.1080p.BluRay.mkv）→ 几乎确定是同一部；
                    // 尾巴里出现了字幕没提过的特征（Show.S01E01.zh.srt 对 Show.S01E01.2160p.mkv）
                    // → 只算近似（0.90），让真正带同名标记的那份视频以 1.0 胜出。
                    string subTail = subSig.Tail;
                    bool onlyExtra = vSig.Tail.Length > 0 && IsContained(subTail, vSig.Tail);
                    score = onlyExtra ? 0.98 : 0.90;

                    // 尾巴互相矛盾（Show.1080p.zh.srt 对 Show.2160p.mkv）→ 不是这一版
                    if (!IsContained(subTail, vSig.Tail) && !IsContained(vSig.Tail, subTail))
                    {
                        score = 0.0;
                        continue;
                    }
                }

                list.Add(new Candidate
                {
                    Sub = sub, SubEpisode = subSig.Episode ?? "", Video = video,
                    Score = score, InScope = sameDir, Exact = exact,
                });
            }
            bySub[sub] = list;
            if (list.Count == 0) unmatched.Add(sub);
        }

        // 2) 分配：同目录且精确匹配的优先；其余按分数从高到低，同一分数时同目录优先、
        //    目录层级更近优先（Frieren/ vs Frieren/S2/ 这种嵌套目录）。
        //    约束只有两条：一份字幕只挂一个视频；同一集在一个视频下只留分数最高的一份字幕
        //    （Anime.01.zh.srt + Anime.01.en.srt 这类同集多语言仍然都保留）。
        var chosen = new Dictionary<string, Candidate>(StringComparer.Ordinal);
        var episodesTaken = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
        int conflicts = 0;

        foreach (bool exactPass in new[] { true, false })
        {
            IEnumerable<Candidate> ordered = bySub.Values.SelectMany(x => x)
                .Where(c => c.Exact == exactPass)
                .OrderByDescending(c => c.Score)
                .ThenByDescending(c => c.InScope)
                .ThenBy(c => DirDepth(c.Sub, c.Video))
                .ThenBy(c => c.Sub, StringComparer.Ordinal)
                .ThenBy(c => c.Video, StringComparer.Ordinal);

            foreach (Candidate c in ordered)
            {
                if (chosen.ContainsKey(c.Sub)) continue;   // 同一份字幕只挂一个视频

                List<string> list = mapping[c.Video];
                if (oneSubPerVideo && list.Count > 0) { conflicts++; continue; }
                // 精确匹配（同目录、标题与集数都一致）是确定性的配对，可以多份同时挂；
                // 只有近似候选才需要「一个目录 + 一个集数只留一份最高分」来防止 01/02 错挂。
                // 同一个视频下的多语言字幕（同集 .chs.srt + .eng.srt）都允许。
                if (!c.Exact && c.SubEpisode.Length > 0)
                {
                    string slot = SlotKey(c.Video, c.SubEpisode);
                    if (!episodesTaken.TryGetValue(slot, out var owners)) episodesTaken[slot] = owners = new HashSet<string>(StringComparer.Ordinal);
                    if (owners.Count > 0 && !owners.Contains(c.Sub))
                    {
                        conflicts++;
                        continue;
                    }
                    owners!.Add(c.Sub);
                }
                list.Add(c.Sub);
                chosen[c.Sub] = c;
            }
        }

        // 3) 输出排序：同一视频下按文件名
        foreach (string video in mapping.Keys.ToList())
        {
            mapping[video] = mapping[video]
                .OrderBy(p => p.ToLowerInvariant(), StringComparer.Ordinal)
                .ToList();
        }

        // 3.5) 一次性剔除已匹配项：逐个 List.Remove 是 O(n) 的，几百份字幕就要搬移上万次，
        // 匹配阶段会明显卡顿。先收集到集合里再统一过滤。
        var matchedSubs = new HashSet<string>(StringComparer.Ordinal);
        foreach (List<string> selected in mapping.Values)
            foreach (string s in selected) matchedSubs.Add(s);
        if (matchedSubs.Count > 0) unmatched.RemoveAll(matchedSubs.Contains);

        // 4) 模糊提示：能对上某个同目录视频、但没分到（同集已有一份 / 已挂满 / 只允许一条）
        var fuzzy = new List<FuzzyMatch>();
        foreach (string sub in subtitles)
        {
            if (chosen.ContainsKey(sub)) continue;
            if (!bySub.TryGetValue(sub, out var list) || list.Count == 0) continue;

            Candidate? best = list.Where(c => c.Score >= threshold)
                                  .OrderByDescending(c => c.InScope)
                                  .ThenByDescending(c => c.Score)
                                  .ThenBy(c => c.Video, StringComparer.Ordinal)
                                  .FirstOrDefault();
            if (best is null) continue;

            fuzzy.Add(new FuzzyMatch(sub, best.Video, best.Score));
            unmatched.Remove(sub);
        }

        fuzzy.Sort((a, b) => string.CompareOrdinal(a.Subtitle, b.Subtitle));
        return new MatchResult(mapping, unmatched, fuzzy, conflicts);
    }

    /// <summary>单个视频与单份字幕的打分，供界面和自检直接查看。</summary>
    public static double Score(string video, string subtitle)
    {
        string subDir = NormalizeDir(Path.GetDirectoryName(subtitle));
        string vidDir = NormalizeDir(Path.GetDirectoryName(video));
        bool bitmap = Constants.BitmapSubExts.Contains(Path.GetExtension(subtitle).ToLowerInvariant());
        // 单对诊断接口没有全集，无从判断「季集号是否唯一」，按唯一处理。
        // 批量匹配走 Match()，那里会按真实目录统计后传入。
        return Score(NameNormalizer.Analyze(subtitle), NameNormalizer.Analyze(video),
                     string.Equals(subDir, vidDir, StringComparison.OrdinalIgnoreCase), bitmap);
    }

    /// <summary>有可比较的「身份」：有标题词，或者整体就是一个数字（20240212.ass 这种日期命名）。</summary>
    private static bool HasIdentity(NameSignature sig)
    {
        if (sig.Title.Length > 0) return true;
        string tokens = Key(string.Join("", sig.Tokens));
        return tokens.Length > 0 && tokens.All(char.IsAsciiDigit);
    }

    private static double Score(NameSignature sub, NameSignature video, bool sameDir, bool bitmap,
                               bool slotUnique = true)
    {
        bool subKnown = HasIdentity(sub);
        bool vidKnown = HasIdentity(video);
        if (!subKnown || !vidKnown) return 0.0;                         // 纯噪声名（如只有 [1080P]）不与任何视频配对

        // 大小写不应影响「同名」判定：视频/字幕分别分析时保留各自原始大小写，
        // 跨目录的字幕常因大小写不同（Show.S01E01 vs show.s01e01）被判死，改用
        // 不区分大小写的比较（与 Key() 归一化后的结果一致）。
        bool exactTitle = subKnown && vidKnown && string.Equals(sub.Title, video.Title, StringComparison.OrdinalIgnoreCase);
        // 跨目录的文本字幕原本被判死；1.1 改成仍然打分，但按半权，
        // 这样「Season/B/Show.S02E01.mkv ← Show.S02E01.zh.srt」这类排版也能配上，
        // 而同名的本地视频总能凭 1.0 压过它。
        if (!sameDir && !bitmap && !exactTitle) return 0.0;
        bool subHasEps = !string.IsNullOrEmpty(sub.Episode);
        bool vidHasEps = !string.IsNullOrEmpty(video.Episode);
        if (subHasEps && vidHasEps && !string.Equals(sub.Episode, video.Episode, StringComparison.Ordinal))
            return 0.0;                                                 // 01 与 02 是不同集

        // 季号同样不能串：S02E01 与 S03E01 的集号都是 01，只看集数会把两季混成一个。
        // 只有两边都写明了季号才比较，避免「Show.E01.srt」被「Show.S01E01.mkv」判死。
        if (sub.Season.Length > 0 && video.Season.Length > 0 &&
            !string.Equals(sub.Season, video.Season, StringComparison.Ordinal))
            return 0.0;

        double titleScore = exactTitle ? 1.0 : NameNormalizer.StringSimilarity(sub.Title, video.Title);

        // 跨语言兜底：同目录 + 季集号一致 + 位置唯一 + 标题分属不同字符体系
        // （中文「双峰」对英文「Twin Peaks」）。这种组合下标题相似度恒为 0，
        // 任何权重都到不了阈值，只有季集号能证明它们是同一集。
        if (!exactTitle && titleScore < 0.5 && sameDir && slotUnique &&
            subHasEps && vidHasEps && IsCrossScript(sub.Title, video.Title))
            return CrossLanguageScoreValue;
        double tokenScore = Jaccard(sub.Tokens, video.Tokens);
        double score = TitleWeight * titleScore + TokenWeight * tokenScore;
        if (!sameDir && (bitmap || !exactTitle)) score *= BitmapScopeFactor;
        return score;
    }

    /// <summary>
    /// 两个标题是否分属不同字符体系（一边主要是中日韩文字，另一边主要是拉丁字母）。
    /// 只有这种情况才允许用季集号兜底配对：两个都是拉丁标题时，相似度低就说明
    /// 确实不是同一个作品，不能靠集数硬配。
    /// </summary>
    private static bool IsCrossScript(string a, string b)
    {
        bool aCjk = IsMostlyCjk(a), bCjk = IsMostlyCjk(b);
        return aCjk != bCjk;
    }

    /// <summary>标题里中日韩字符占比过半。</summary>
    private static bool IsMostlyCjk(string title)
    {
        int cjk = 0, letters = 0;
        foreach (char c in title)
        {
            if (char.IsWhiteSpace(c)) continue;
            letters++;
            if ((c >= '一' && c <= '鿿') || (c >= '぀' && c <= 'ヿ') ||
                (c >= '가' && c <= '힯'))
                cjk++;
        }
        return letters > 0 && cjk * 2 >= letters;
    }

    /// <summary>a 的每个 token 是否都出现在 b 里（空的 a 视为「什么都没提」，永远满足）。</summary>
    private static bool IsContained(string a, string b)
    {
        if (a.Length == 0) return true;
        var has = new HashSet<string>(b.Split(' ', StringSplitOptions.RemoveEmptyEntries), StringComparer.Ordinal);
        return a.Split(' ', StringSplitOptions.RemoveEmptyEntries).All(has.Contains);
    }

    /// <summary>「目录 + 集数」的互斥键。必须先把 '/' 统一成 '\'，否则 Path.GetDirectoryName
    /// 对两种写法给出不同结果，同一视频会被当成两个位置。</summary>
    private static string SlotKey(string video, string episode)
    {
        if (episode.Length == 0) return "";
        string dir = NormalizeDir(Path.GetDirectoryName(video.Replace('/', '\\')));
        return dir + "|" + episode;
    }

    /// <summary>字幕所在目录到视频所在目录的距离；跨目录时返回 0（由分数本身决定先后）。</summary>
    private static int DirDepth(string sub, string video)
    {
        string a = NormalizeDir(Path.GetDirectoryName(sub));
        string b = NormalizeDir(Path.GetDirectoryName(video));
        if (a.Length == 0 || b.Length == 0) return 0;
        int depth = 0;
        while (!string.Equals(a, b, StringComparison.OrdinalIgnoreCase))
        {
            string? up = Path.GetDirectoryName(a);
            if (string.IsNullOrEmpty(up) || up == a) return 0;
            a = up;
            depth++;
        }
        return depth;
    }

    private static string Key(string title)
        => string.Join("", title.Where(c => !char.IsWhiteSpace(c))).ToLowerInvariant();

    private static double Jaccard(IReadOnlyList<string> a, IReadOnlyList<string> b)
    {
        if (a.Count == 0 && b.Count == 0) return 1.0;
        var sa = new HashSet<string>(a, StringComparer.OrdinalIgnoreCase);
        var sb = new HashSet<string>(b, StringComparer.OrdinalIgnoreCase);
        int inter = sa.Count(sb.Contains);
        int union = sa.Count + sb.Count - inter;
        return union == 0 ? 1.0 : inter / (double)union;
    }

    private static string NormalizeDir(string? dir)
    {
        if (string.IsNullOrEmpty(dir)) return "";
        try { return Path.TrimEndingDirectorySeparator(Path.GetFullPath(dir.Replace('/', '\\'))); }
        catch { return dir; }
    }
}
