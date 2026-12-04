namespace SubFusion.Core.Matching;

/// <summary>一条证据的类型。界面用它生成「季集一致 · 跨语言标题」这样的说明。</summary>
public enum MatchEvidenceKind
{
    ExactName = 0,
    SameTokens = 1,
    HighSimilarity = 2,
    MediumSimilarity = 3,
    SeasonEpisode = 4,
    EpisodeOnly = 5,
    Year = 6,
    AbsoluteEpisode = 7,
    ReleaseGroup = 8,
    Resolution = 9,
    Source = 10,
    VideoCodec = 11,
    AudioCodec = 12,
    SameLanguage = 13,
    DurationExact = 14,
    DurationClose = 15,
    DurationLoose = 16,

    ResolutionConflict = 20,
    SourceConflict = 21,
    ReleaseGroupConflict = 22,
    TitleMismatch = 23,
}

/// <summary>
/// 一条命中/惩罚证据。分值可正可负，单位是「证据点」，不是概率。
/// </summary>
public sealed record MatchEvidenceItem(MatchEvidenceKind Kind, int Points, string Detail)
{
    public bool IsPenalty => Points < 0;
}

/// <summary>否决理由。命中即不可配，且理由要能展示给用户。</summary>
public enum VetoReason
{
    None = 0,
    SeasonConflict = 1,
    EpisodeConflict = 2,
    KindConflict = 3,
    YearConflict = 4,
    DurationConflict = 5,
}

/// <summary>
/// 一对「字幕 ↔ 视频」的完整打分结果。
/// 这是可解释性的载体：分数由 <see cref="Evidence"/> 逐项相加得出，界面与日志直接展示它。
/// </summary>
public sealed class MatchEvidence
{
    public required string Subtitle { get; init; }
    public required string Video { get; init; }

    /// <summary>所有正负证据，按分值绝对值从大到小排列。</summary>
    public IReadOnlyList<MatchEvidenceItem> Items { get; init; } = Array.Empty<MatchEvidenceItem>();

    /// <summary>总分（<see cref="Items"/> 求和）。否决时为 0。</summary>
    public int Score { get; init; }

    public VetoReason Veto { get; init; }

    /// <summary>否决时的可读原因；未否决时为空串。</summary>
    public string VetoText => Veto switch
    {
        VetoReason.SeasonConflict => "季号不同",
        VetoReason.EpisodeConflict => "集号不同",
        VetoReason.KindConflict => "一个是电影一个是剧集",
        VetoReason.YearConflict => "年份相差过大",
        VetoReason.DurationConflict => "时长相差过大",
        _ => "",
    };

    public bool IsVetoed => Veto != VetoReason.None;

    /// <summary>界面用的一行摘要，例如「季集一致 · 跨语言标题 · 时长 52:14 ✓」。</summary>
    public string Summary
    {
        get
        {
            if (IsVetoed) return "不可配：" + VetoText;
            if (Items.Count == 0) return "无共同特征";
            return string.Join(" · ", Items.OrderByDescending(x => Math.Abs(x.Points)).Take(4).Select(x => x.Detail));
        }
    }

    public static MatchEvidence Vetoed(string subtitle, string video, VetoReason reason) => new()
    {
        Subtitle = subtitle,
        Video = video,
        Veto = reason,
        Score = 0,
    };
}

/// <summary>
/// 置信档位。决定「自动挂载 / 建议 / 拒绝」。
/// </summary>
public enum MatchConfidence
{
    /// <summary>分数或间隔不足，归入未匹配。</summary>
    Reject = 0,
    /// <summary>有明确证据但不够确定：不自动挂，列入「疑似匹配」让用户确认。</summary>
    Suggest = 1,
    /// <summary>证据充分且与次优有足够间隔：自动挂载。</summary>
    Auto = 2,
}

/// <summary>
/// 一条分配结果：字幕挂到某个视频，附完整证据。
/// </summary>
public sealed record SubtitleAssignment(
    string Subtitle,
    string Video,
    int Score,
    int Margin,
    MatchConfidence Confidence,
    MatchEvidence Evidence);

/// <summary>
/// 打分与分档的参数。三档「严格 / 标准 / 宽松」就是这几组数值的整体缩放，
/// 界面不再暴露裸浮点阈值。
/// </summary>
public sealed record MatchPolicy(
    int AutoScore,
    int AutoMargin,
    int SuggestScore)
{
    /// <summary>标准档：兼顾精确率与召回率，默认使用。</summary>
    public static MatchPolicy Standard { get; } = new(AutoScore: 400, AutoMargin: 150, SuggestScore: 250);

    /// <summary>严格档：只挂证据非常充分的，误挂风险最低，漏挂最多。</summary>
    public static MatchPolicy Strict { get; } = new(AutoScore: 600, AutoMargin: 250, SuggestScore: 400);

    /// <summary>宽松档：尽量多挂，接受少量需要人工复核的结果。</summary>
    public static MatchPolicy Loose { get; } = new(AutoScore: 300, AutoMargin: 80, SuggestScore: 180);

    /// <summary>按名称取档位；未知名称回落到标准档。</summary>
    public static MatchPolicy FromName(string? name) => (name ?? "").Trim().ToLowerInvariant() switch
    {
        "strict" or "严格" => Strict,
        "loose" or "宽松" => Loose,
        _ => Standard,
    };

    /// <summary>从旧版的 0.4–1.0 浮点阈值映射到档位，用于兼容已存在的配置文件。</summary>
    public static MatchPolicy FromLegacyThreshold(double threshold)
    {
        if (double.IsNaN(threshold)) return Standard;
        if (threshold >= 0.85) return Strict;
        if (threshold <= 0.60) return Loose;
        return Standard;
    }

    public string Name => ReferenceEquals(this, Strict) ? "strict"
                        : ReferenceEquals(this, Loose) ? "loose"
                        : "standard";
}
