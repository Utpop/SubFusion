namespace SubFusion.Core.Matching;

/// <summary>媒体文件的「身份类型」。只用于证据层，不单独构成否决。</summary>
public enum MediaKind
{
    /// <summary>无法判定（既没有年份也没有季集号）。</summary>
    Unknown = 0,
    /// <summary>电影：有年份、没有季集号。</summary>
    Movie = 1,
    /// <summary>剧集：识别出季号或集号。</summary>
    Episode = 2,
}

/// <summary>
/// 一个视频/字幕文件名的结构化解析结果（对应 guessit 的属性表、anitomy 的元素表）。
///
/// 设计要点：
/// <list type="bullet">
/// <item>解析对象是「相对路径 + 文件名」而不是纯文件名——目录里的 <c>Season 2</c> /
/// <c>第二季</c> / <c>Subs</c> 都是可用的先验；</item>
/// <item>语言是<em>集合</em>，不是单值：<c>.chs&amp;eng.srt</c>、<c>[简繁]</c>、<c>.chs.eng.srt</c>
/// 都要能同时记下两种语言；</item>
/// <item>集号是<em>列表</em>，支持 <c>S01E01E02</c>、<c>S01E01-E03</c>、<c>第01-02集</c>；</item>
/// <item>所有字段都是「解析到的证据」，解析失败留空——空值表示「这条证据不存在」，
/// 不表示「证据为否」。否决规则只在双方都有值时才生效。</item>
/// </list>
/// </summary>
public sealed record MediaName
{
    /// <summary>完整路径（用于回填匹配结果）。</summary>
    public required string FullPath { get; init; }

    /// <summary>文件名（含扩展名）。</summary>
    public string FileName { get; init; } = "";

    /// <summary>所在目录（已规范化）。</summary>
    public string Directory { get; init; } = "";

    public MediaKind Kind { get; init; } = MediaKind.Unknown;

    /// <summary>主标题（原始大小写，比较时用 <see cref="TitleKey"/>）。</summary>
    public string Title { get; init; } = "";

    /// <summary>标题词（已剔除发布组、编码、语言、季集号等技术词）。</summary>
    public IReadOnlyList<string> TitleTokens { get; init; } = Array.Empty<string>();

    /// <summary>别名：圆括号里不是年份的内容（<c>Shameless (US)</c> 的 US）。</summary>
    public IReadOnlyList<string> AltTitles { get; init; } = Array.Empty<string>();

    /// <summary>年份。只有在 1900–2099 之间才记录。</summary>
    public int? Year { get; init; }

    /// <summary>文件名里写明的季号。</summary>
    public int? Season { get; init; }

    /// <summary>从父目录名推断的季号（<c>Season 2</c> / <c>S02</c> / <c>第二季</c>）。</summary>
    public int? SeasonFromDir { get; init; }

    /// <summary>集号列表；<c>S01E01E02</c> 得到 [1, 2]。</summary>
    public IReadOnlyList<int> Episodes { get; init; } = Array.Empty<int>();

    /// <summary>
    /// 集号是否来自显式标记（SxxExx / EPxx / 第xx集）。
    /// 裸数字兜底得到的集号可信度低，不参与「集号冲突」这类硬否决。
    /// </summary>
    public bool EpisodeIsExplicit { get; init; }

    /// <summary>发布组。</summary>
    public string ReleaseGroup { get; init; } = "";

    /// <summary>片源：BluRay / WEB-DL / HDTV / DVD …</summary>
    public string Source { get; init; } = "";

    /// <summary>分辨率：1080p / 2160p / 4k …</summary>
    public string Resolution { get; init; } = "";

    public string VideoCodec { get; init; } = "";
    public string AudioCodec { get; init; } = "";

    /// <summary>识别到的语言码集合（ISO 639-2/B，如 chi / eng）。空集合表示没有语言标记。</summary>
    public IReadOnlySet<string> Languages { get; init; } = new HashSet<string>(StringComparer.Ordinal);

    /// <summary>
    /// 语言标记的原始写法（chs / cht / eng / 简 …）。
    /// 与 <see cref="Languages"/> 的区别：简体与繁体都归到 chi，但「同一集的两份字幕」要靠原始标记
    /// 区分，否则 简/繁 会被当成重复而丢掉一份。
    /// </summary>
    public IReadOnlyList<string> LanguageTags { get; init; } = Array.Empty<string>();

    /// <summary>
    /// 去掉语言段与容器扩展名后的主干（小写、只留字母数字）。
    /// 「主干完全相同」是「同一份文件只差语言/格式」的判据，比标题相似度更强。
    /// </summary>
    public string StemKey { get; init; } = "";

    /// <summary>技术尾巴（版本标记的原始顺序串），用于「尾巴互相矛盾」判定。</summary>
    public string Tail { get; init; } = "";

    /// <summary>容器扩展名（不含点）。字幕若是 <c>Show.mkv.zh.srt</c> 这种写法，取的是 mkv。</summary>
    public string Container { get; init; } = "";

    /// <summary>CRC32 校验串（8 位十六进制），命中说明是同一份压制。</summary>
    public string? Crc32 { get; init; }

    public bool IsSubtitle { get; init; }

    /// <summary>图形字幕（sup/sub）：无法解析文本时间码，时长证据不适用。</summary>
    public bool IsBitmapSubtitle { get; init; }

    /// <summary>有效季号：文件名优先，其次目录推断。</summary>
    public int? EffectiveSeason => Season ?? SeasonFromDir;

    /// <summary>标题比较键：去掉空白与标点后小写。</summary>
    public string TitleKey => BuildTitleKey(Title);

    /// <summary>语言比较键：优先用原始标记（区分简繁），无标记时用语言码，都没有则 <c>und</c>。</summary>
    public string LanguageKey
    {
        get
        {
            if (LanguageTags.Count > 0)
                return string.Join("+", LanguageTags.OrderBy(x => x, StringComparer.Ordinal));
            if (Languages.Count == 0) return "und";
            return string.Join("+", Languages.OrderBy(x => x, StringComparer.Ordinal));
        }
    }

    /// <summary>是否解析出了足以参与身份判定的内容。</summary>
    public bool HasIdentity => TitleKey.Length > 0 || Episodes.Count > 0 || Year.HasValue;

    /// <summary>标题是否为空（空标题不参与「标题不像」的惩罚）。</summary>
    public bool HasTitle => TitleKey.Length > 0;

    internal static string BuildTitleKey(string? title)
    {
        if (string.IsNullOrEmpty(title)) return "";
        var sb = new System.Text.StringBuilder(title.Length);
        foreach (char c in title)
            if (char.IsLetterOrDigit(c)) sb.Append(char.ToLowerInvariant(c));
        return sb.ToString();
    }
}
