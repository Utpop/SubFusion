using System.Text.RegularExpressions;
using SubFusion.Core.Services;

namespace SubFusion.Core.Matching;

/// <summary>一次匹配的完整结果，包含「为什么」。</summary>
public sealed class SubtitleMatchOutcome
{
    public required Dictionary<string, List<string>> Mapping { get; init; }
    public required List<string> Unmatched { get; init; }
    public required IReadOnlyList<SubtitleAssignment> Suggested { get; init; }
    public required IReadOnlyList<SubtitleAssignment> Assigned { get; init; }
    public int ConflictCount { get; init; }

    /// <summary>按 (字幕, 视频) 索引的证据，供界面查询单条解释。</summary>
    public required IReadOnlyDictionary<(string Subtitle, string Video), MatchEvidence> Evidence { get; init; }

    /// <summary>查询某个字幕对某个视频的证据；没有候选时返回 null。</summary>
    public MatchEvidence? Explain(string subtitle, string video)
        => Evidence.TryGetValue((subtitle, video), out MatchEvidence? e) ? e : null;
}

/// <summary>
/// 字幕自动匹配引擎（v2）。
///
/// 与旧的 <see cref="SubtitleMatcher"/> 的差别是结构性的：旧版把文件名压成一个字符串再算相似度，
/// 这里先把文件名解析成属性（<see cref="MediaName"/>），再用「证据点」逐项累加。
///
/// 流水线：
/// <list type="number">
/// <item><b>硬门</b>：季号/集号/类型/年份冲突直接否决，理由可展示；</item>
/// <item><b>证据</b>：身份层（同名、词集、相似度、季集）、片源层（组、分辨率、来源、编码）、
///       软惩罚（分辨率/来源/组冲突、同语系标题不像）；</item>
/// <item><b>间隔</b>：每条字幕的最优分与次优分（不同视频）之差，决定「自动 / 建议 / 拒绝」；</item>
/// <item><b>分配</b>：按分数降序贪心占槽，槽 = (视频, 季, 集, 语言)，
///       天然实现「一集一份同语言字幕」，同时允许多语言共存。</item>
/// </list>
///
/// 核心设计约束：<b>自动挂载的精确率优先于召回率</b>。错挂会被合并进成品，代价远高于漏挂。
/// 所以「分数够但间隔不够」时降级为建议，而不是自动挂。
/// </summary>
public static class SubtitleMatchEngine
{
    #region 权重

    // 身份层
    private const int ExactNamePoints = 400;
    private const int SameTokensPoints = 250;
    private const int HighSimilarityPoints = 200;
    private const int MediumSimilarityPoints = 100;
    private const int SeasonEpisodePoints = 400;
    private const int EpisodeOnlyPoints = 150;
    private const int YearPoints = 50;
    private const int SameLanguagePoints = 10;

    // 片源层
    private const int ReleaseGroupPoints = 40;
    private const int ResolutionPoints = 20;
    private const int SourcePoints = 20;
    private const int VideoCodecPoints = 10;
    private const int AudioCodecPoints = 10;

    // 内容层（时长，独立于文件名）
    private const int DurationExactPoints = 500;
    private const int DurationClosePoints = 300;
    private const int DurationLoosePoints = 120;

    // 软惩罚
    private const int ResolutionConflictPenalty = -150;
    private const int SourceConflictPenalty = -60;
    private const int ReleaseGroupConflictPenalty = -40;
    private const int TitleMismatchPenalty = -400;

    /// <summary>
    /// 标题相似度低于「近似」档（0.75）且两边同语系 → 视为「不是同一个作品」。
    ///
    /// 阈值必须与 <see cref="MediumSimilarityThreshold"/> 对齐：低于它就意味着两边连
    /// 「近似」都算不上，此时再靠季集号硬配就是把字幕挂到别的剧上。
    /// 定得比它低（例如 0.5）会漏判——Sample Show 与 Another Show 的字符相似度能到
    /// 0.57，共享的 "show" 把两个完全不同的标题拉高到了安全线以上。
    /// </summary>
    private const double TitleMismatchThreshold = 0.75;

    private const double HighSimilarityThreshold = 0.90;
    private const double MediumSimilarityThreshold = 0.75;

    /// <summary>时长差容差（秒）。</summary>
    private const double DurationExactTolerance = 1.0;
    private const double DurationCloseTolerance = 5.0;
    private const double DurationLooseTolerance = 30.0;
    private const double DurationConflictTolerance = 120.0;

    /// <summary>等价发布组：同一批人换皮发布，视为同一组。</summary>
    private static readonly string[][] EquivalentReleaseGroups =
    {
        new[] { "lol", "dimension" },
        new[] { "asap", "immerse", "fleet" },
        new[] { "avs", "sva" },
        new[] { "psa", "psarips" },
    };

    #endregion

    #region 对外入口

    public static SubtitleMatchOutcome Match(
        IReadOnlyList<string> videos,
        IReadOnlyList<string> subtitles,
        MatchPolicy? policy = null,
        bool oneSubPerVideo = false,
        IReadOnlyDictionary<string, double>? videoDurations = null,
        IReadOnlyDictionary<string, double>? subtitleDurations = null)
    {
        policy ??= MatchPolicy.Standard;

        var mapping = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        var videoNames = new List<MediaName>(videos.Count);
        foreach (string v in videos)
        {
            mapping[v] = new List<string>();
            videoNames.Add(MediaNameParser.Parse(v));
        }
        var subNames = new List<MediaName>(subtitles.Count);
        foreach (string s in subtitles) subNames.Add(MediaNameParser.Parse(s));

        var evidence = new Dictionary<(string, string), MatchEvidence>();

        // 1) 打分：字幕 × 视频
        var candidatesBySub = new Dictionary<string, List<Candidate>>(StringComparer.Ordinal);
        foreach (MediaName sub in subNames)
        {
            var list = new List<Candidate>(videoNames.Count);
            foreach (MediaName video in videoNames)
            {
                MatchEvidence ev = Score(sub, video, videoDurations, subtitleDurations);
                evidence[(sub.FullPath, video.FullPath)] = ev;
                if (ev.IsVetoed || ev.Score <= 0) continue;
                list.Add(new Candidate
                {
                    Subtitle = sub.FullPath,
                    Video = video.FullPath,
                    Score = ev.Score,
                    Evidence = ev,
                    EpisodeKey = EpisodeKey(sub),
                    LanguageKey = sub.LanguageKey,
                    DirDepth = DirDepth(sub.FullPath, video.FullPath),
                });
            }
            list.Sort((a, b) =>
            {
                int c = b.Score.CompareTo(a.Score);
                if (c != 0) return c;
                c = a.DirDepth.CompareTo(b.DirDepth);
                return c != 0 ? c : string.CompareOrdinal(a.Video, b.Video);
            });
            candidatesBySub[sub.FullPath] = list;
        }

        // 2) 间隔与置信档
        var autoCandidates = new List<Candidate>();
        var suggested = new List<SubtitleAssignment>();
        var unmatched = new List<string>();

        foreach (MediaName sub in subNames)
        {
            List<Candidate> list = candidatesBySub[sub.FullPath];
            if (list.Count == 0) { unmatched.Add(sub.FullPath); continue; }

            Candidate best = list[0];
            int secondBest = 0;
            foreach (Candidate other in list)
                if (!string.Equals(other.Video, best.Video, StringComparison.Ordinal))
                {
                    secondBest = other.Score;
                    break;
                }
            int margin = best.Score - secondBest;

            MatchConfidence confidence =
                best.Score >= policy.AutoScore && margin >= policy.AutoMargin ? MatchConfidence.Auto
              : best.Score >= policy.SuggestScore ? MatchConfidence.Suggest
              : MatchConfidence.Reject;

            if (confidence == MatchConfidence.Auto)
            {
                best.Margin = margin;
                autoCandidates.Add(best);
            }
            else if (confidence == MatchConfidence.Suggest)
            {
                suggested.Add(new SubtitleAssignment(sub.FullPath, best.Video, best.Score, margin,
                                                     MatchConfidence.Suggest, best.Evidence));
            }
            else
            {
                unmatched.Add(sub.FullPath);
            }
        }

        // 3) 分配：分数降序占槽
        autoCandidates.Sort((a, b) =>
        {
            int c = b.Score.CompareTo(a.Score);
            if (c != 0) return c;
            c = a.DirDepth.CompareTo(b.DirDepth);
            return c != 0 ? c : string.CompareOrdinal(a.Subtitle, b.Subtitle);
        });

        var usedSlots = new HashSet<string>(StringComparer.Ordinal);
        var assigned = new List<SubtitleAssignment>();
        var assignedSubs = new HashSet<string>(StringComparer.Ordinal);
        int conflicts = 0;

        foreach (Candidate c in autoCandidates)
        {
            if (assignedSubs.Contains(c.Subtitle)) continue;      // 一份字幕只挂一个视频

            string slot = oneSubPerVideo
                ? "V|" + c.Video
                : "S|" + c.Video + "|" + c.EpisodeKey + "|" + c.LanguageKey;
            if (!usedSlots.Add(slot))
            {
                conflicts++;
                // 槽已被更高分的字幕占用：降级为建议，交给用户判断
                suggested.Add(new SubtitleAssignment(c.Subtitle, c.Video, c.Score, c.Margin,
                                                     MatchConfidence.Suggest, c.Evidence));
                continue;
            }

            mapping[c.Video].Add(c.Subtitle);
            assignedSubs.Add(c.Subtitle);
            assigned.Add(new SubtitleAssignment(c.Subtitle, c.Video, c.Score, c.Margin,
                                                MatchConfidence.Auto, c.Evidence));
        }

        // 4) 收尾：排序、去重、剔除已自动挂载的建议
        foreach (string video in mapping.Keys.ToList())
            mapping[video] = mapping[video].OrderBy(p => p, StringComparer.OrdinalIgnoreCase).ToList();

        List<SubtitleAssignment> finalSuggested = suggested
            .Where(s => !assignedSubs.Contains(s.Subtitle))
            .GroupBy(s => s.Subtitle, StringComparer.Ordinal)
            .Select(g => g.OrderByDescending(x => x.Score).First())
            .OrderBy(s => s.Subtitle, StringComparer.Ordinal)
            .ToList();
        unmatched.RemoveAll(p => assignedSubs.Contains(p) ||
                                 finalSuggested.Any(s => string.Equals(s.Subtitle, p, StringComparison.Ordinal)));

        return new SubtitleMatchOutcome
        {
            Mapping = mapping,
            Unmatched = unmatched,
            Suggested = finalSuggested,
            Assigned = assigned,
            ConflictCount = conflicts,
            Evidence = evidence,
        };
    }

    #endregion

    #region 打分

    private sealed class Candidate
    {
        public required string Subtitle { get; init; }
        public required string Video { get; init; }
        public required int Score { get; init; }
        public required MatchEvidence Evidence { get; init; }
        public required string EpisodeKey { get; init; }
        public required string LanguageKey { get; init; }
        public int DirDepth { get; init; }
        public int Margin { get; set; }
    }

    /// <summary>对一对「字幕 / 视频」打分。公开以便自检与界面单条诊断。</summary>
    public static MatchEvidence Score(MediaName sub, MediaName video,
                                      IReadOnlyDictionary<string, double>? videoDurations = null,
                                      IReadOnlyDictionary<string, double>? subtitleDurations = null)
    {
        // ---- 硬门 ----
        int? subSeason = sub.EffectiveSeason;
        int? vidSeason = video.EffectiveSeason;
        if (subSeason.HasValue && vidSeason.HasValue && subSeason.Value != vidSeason.Value)
            return MatchEvidence.Vetoed(sub.FullPath, video.FullPath, VetoReason.SeasonConflict);

        bool subHasEps = sub.Episodes.Count > 0;
        bool vidHasEps = video.Episodes.Count > 0;
        if (subHasEps && vidHasEps && !sub.Episodes.Intersect(video.Episodes).Any())
            return MatchEvidence.Vetoed(sub.FullPath, video.FullPath, VetoReason.EpisodeConflict);

        if (sub.Kind != MediaKind.Unknown && video.Kind != MediaKind.Unknown && sub.Kind != video.Kind)
            return MatchEvidence.Vetoed(sub.FullPath, video.FullPath, VetoReason.KindConflict);

        if (sub.Year.HasValue && video.Year.HasValue && Math.Abs(sub.Year.Value - video.Year.Value) >= 2)
            return MatchEvidence.Vetoed(sub.FullPath, video.FullPath, VetoReason.YearConflict);

        double? subDuration = Lookup(subtitleDurations, sub.FullPath);
        double? vidDuration = Lookup(videoDurations, video.FullPath);
        if (subDuration.HasValue && vidDuration.HasValue &&
            Math.Abs(subDuration.Value - vidDuration.Value) > DurationConflictTolerance)
            return MatchEvidence.Vetoed(sub.FullPath, video.FullPath, VetoReason.DurationConflict);

        if (!sub.HasIdentity || !video.HasIdentity)
            return new MatchEvidence { Subtitle = sub.FullPath, Video = video.FullPath, Score = 0 };

        // ---- 证据 ----
        var items = new List<MatchEvidenceItem>();

        // 身份层：标题完全相同。
        //
        // 判据用 TitleKey（去掉技术尾巴后的标题）而不是整段主干：用户说的「同名」是
        // Movie.2021.mkv 与 Movie.2021.1080p.srt 这种——技术标记的差异不影响它们是同一部。
        // 用整段主干比较会让「字幕名多写了一个 1080p」直接掉到拒绝档。
        if (sub.HasTitle && string.Equals(sub.TitleKey, video.TitleKey, StringComparison.Ordinal))
            items.Add(new(MatchEvidenceKind.ExactName, ExactNamePoints, "同名"));

        // 身份层：标题词集完全相同
        if (sub.HasTitle && video.HasTitle && SameTokens(sub.TitleTokens, video.TitleTokens))
            items.Add(new(MatchEvidenceKind.SameTokens, SameTokensPoints, "标题相同"));

        // 身份层：标题相似度
        double similarity = sub.HasTitle && video.HasTitle
            ? SequenceMatcher.Ratio(sub.TitleKey, video.TitleKey)
            : 0.0;
        if (similarity >= HighSimilarityThreshold && !SameTokens(sub.TitleTokens, video.TitleTokens))
            items.Add(new(MatchEvidenceKind.HighSimilarity, HighSimilarityPoints, $"标题相似 {similarity:0.00}"));
        else if (similarity >= MediumSimilarityThreshold && similarity < HighSimilarityThreshold)
            items.Add(new(MatchEvidenceKind.MediumSimilarity, MediumSimilarityPoints, $"标题近似 {similarity:0.00}"));

        // 身份层：季集
        if (subHasEps && vidHasEps && sub.Episodes.Intersect(video.Episodes).Any())
        {
            bool bothSeasons = subSeason.HasValue && vidSeason.HasValue;
            items.Add(bothSeasons
                ? new(MatchEvidenceKind.SeasonEpisode, SeasonEpisodePoints, "季集一致")
                : new(MatchEvidenceKind.EpisodeOnly, EpisodeOnlyPoints, "集号一致"));
        }

        // 身份层：年份
        if (sub.Year.HasValue && video.Year.HasValue && sub.Year == video.Year)
            items.Add(new(MatchEvidenceKind.Year, YearPoints, $"年份 {sub.Year}"));

        // 身份层：语言一致（字幕写了语言、视频也写了，且交集非空）
        if (sub.Languages.Count > 0 && video.Languages.Count > 0 &&
            sub.Languages.Overlaps(video.Languages))
            items.Add(new(MatchEvidenceKind.SameLanguage, SameLanguagePoints, "语言一致"));

        // 片源层
        if (sub.ReleaseGroup.Length > 0 && video.ReleaseGroup.Length > 0 &&
            SameReleaseGroup(sub.ReleaseGroup, video.ReleaseGroup))
            items.Add(new(MatchEvidenceKind.ReleaseGroup, ReleaseGroupPoints, "同发布组"));

        if (sub.Resolution.Length > 0 && video.Resolution.Length > 0)
        {
            if (string.Equals(sub.Resolution, video.Resolution, StringComparison.Ordinal))
                items.Add(new(MatchEvidenceKind.Resolution, ResolutionPoints, $"同为 {sub.Resolution}"));
            else
                items.Add(new(MatchEvidenceKind.ResolutionConflict, ResolutionConflictPenalty,
                               $"分辨率冲突（字幕 {sub.Resolution} / 视频 {video.Resolution}）"));
        }

        if (sub.Source.Length > 0 && video.Source.Length > 0)
        {
            if (string.Equals(sub.Source, video.Source, StringComparison.Ordinal))
                items.Add(new(MatchEvidenceKind.Source, SourcePoints, $"同片源 {sub.Source}"));
            else
                items.Add(new(MatchEvidenceKind.SourceConflict, SourceConflictPenalty, "片源不同"));
        }

        if (sub.ReleaseGroup.Length > 0 && video.ReleaseGroup.Length > 0 &&
            !SameReleaseGroup(sub.ReleaseGroup, video.ReleaseGroup))
            items.Add(new(MatchEvidenceKind.ReleaseGroupConflict, ReleaseGroupConflictPenalty, "发布组不同"));

        if (sub.VideoCodec.Length > 0 && video.VideoCodec.Length > 0 &&
            string.Equals(sub.VideoCodec, video.VideoCodec, StringComparison.Ordinal))
            items.Add(new(MatchEvidenceKind.VideoCodec, VideoCodecPoints, "同视频编码"));

        if (sub.AudioCodec.Length > 0 && video.AudioCodec.Length > 0 &&
            string.Equals(sub.AudioCodec, video.AudioCodec, StringComparison.Ordinal))
            items.Add(new(MatchEvidenceKind.AudioCodec, AudioCodecPoints, "同音频编码"));

        // 同语系、标题相似度低 → 不是同一个作品。
        //
        // 这一条是「同目录两部剧都有 S02E01」时错挂的主要防线：季集一致给 400，
        // 这里扣 400，两者抵消后总分归零，不进入候选，宁可让用户手动指定。
        //
        // 判据用字符相似度而不是「词集是否有重合」：Sample Show 与 Another Show 共享
        // 一个 show，但显然是两部剧；而 The Office 与 The Office US 共享大半标题，
        // 字符相似度本来就高。共享一两个常见词不能作为「同一部」的证据。
        //
        // 跨语言（中文标题对英文标题）不适用：那边相似度恒为 0，但那是字符体系不同，
        // 不是作品不同，由季集证据负责配对。
        if (sub.HasTitle && video.HasTitle && similarity < TitleMismatchThreshold &&
            !IsCrossScript(sub.Title, video.Title))
            items.Add(new(MatchEvidenceKind.TitleMismatch, TitleMismatchPenalty, "标题不同"));

        // 内容层：时长
        if (subDuration.HasValue && vidDuration.HasValue)
        {
            double diff = Math.Abs(subDuration.Value - vidDuration.Value);
            if (diff <= DurationExactTolerance)
                items.Add(new(MatchEvidenceKind.DurationExact, DurationExactPoints,
                              $"时长一致 {FormatDuration(subDuration.Value)}"));
            else if (diff <= DurationCloseTolerance)
                items.Add(new(MatchEvidenceKind.DurationClose, DurationClosePoints,
                              $"时长接近 {FormatDuration(subDuration.Value)}"));
            else if (diff <= DurationLooseTolerance)
                items.Add(new(MatchEvidenceKind.DurationLoose, DurationLoosePoints,
                              $"时长差 {diff:0.#}s"));
        }

        int total = items.Sum(x => x.Points);
        items.Sort((a, b) => Math.Abs(b.Points).CompareTo(Math.Abs(a.Points)));

        return new MatchEvidence
        {
            Subtitle = sub.FullPath,
            Video = video.FullPath,
            Items = items,
            Score = total,
        };
    }

    #endregion

    #region 辅助

    private static double? Lookup(IReadOnlyDictionary<string, double>? map, string path)
    {
        if (map is null) return null;
        if (map.TryGetValue(path, out double v) && v > 0) return v;
        return null;
    }

    private static string EpisodeKey(MediaName name)
    {
        if (name.Episodes.Count == 0) return "film";
        return string.Join("-", name.Episodes.OrderBy(x => x));
    }

    private static bool HasTokenOverlap(IReadOnlyList<string> a, IReadOnlyList<string> b)
    {
        if (a.Count == 0 || b.Count == 0) return false;
        var sa = new HashSet<string>(a, StringComparer.OrdinalIgnoreCase);
        foreach (string token in b)
            if (sa.Contains(token)) return true;
        return false;
    }

    private static bool SameTokens(IReadOnlyList<string> a, IReadOnlyList<string> b)
    {
        if (a.Count == 0 || b.Count == 0) return false;
        var sa = new HashSet<string>(a, StringComparer.OrdinalIgnoreCase);
        var sb = new HashSet<string>(b, StringComparer.OrdinalIgnoreCase);
        return sa.SetEquals(sb);
    }

    private static bool SameReleaseGroup(string a, string b)
    {
        string la = a.ToLowerInvariant();
        string lb = b.ToLowerInvariant();
        if (la == lb) return true;
        foreach (string[] group in EquivalentReleaseGroups)
        {
            bool ha = group.Contains(la);
            bool hb = group.Contains(lb);
            if (ha && hb) return true;
        }
        return false;
    }

    private static bool IsCrossScript(string a, string b) => IsMostlyCjk(a) != IsMostlyCjk(b);

    private static bool IsMostlyCjk(string title)
    {
        int cjk = 0, letters = 0;
        foreach (char c in title)
        {
            if (char.IsWhiteSpace(c)) continue;
            letters++;
            if ((c >= '\u4e00' && c <= '\u9fff') || (c >= '\u3040' && c <= '\u30ff') ||
                (c >= '\uac00' && c <= '\ud7af'))
                cjk++;
        }
        return letters > 0 && cjk * 2 >= letters;
    }

    private static string FormatDuration(double seconds)
    {
        int total = (int)Math.Round(seconds);
        return $"{total / 60:00}:{total % 60:00}";
    }

    /// <summary>字幕所在目录到视频所在目录的层级距离；越近越优先。跨目录时返回较大值。</summary>
    private static int DirDepth(string sub, string video)
    {
        string a = NormalizeDir(Path.GetDirectoryName(sub));
        string b = NormalizeDir(Path.GetDirectoryName(video));
        if (a.Length == 0 || b.Length == 0) return 99;
        int depth = 0;
        while (!string.Equals(a, b, StringComparison.OrdinalIgnoreCase))
        {
            string? up = Path.GetDirectoryName(a);
            if (string.IsNullOrEmpty(up) || up == a) return 99;
            a = up;
            depth++;
            if (depth > 12) return 99;
        }
        return depth;
    }

    private static string NormalizeDir(string? dir)
    {
        if (string.IsNullOrEmpty(dir)) return "";
        try { return Path.TrimEndingDirectorySeparator(Path.GetFullPath(dir.Replace('/', '\\'))); }
        catch { return dir; }
    }

    #endregion
}
