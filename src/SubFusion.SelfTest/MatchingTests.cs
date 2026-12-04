using System.Text;
using SubFusion.Core.Matching;
using SubFusion.Core.Services;

namespace SubFusion.SelfTest;

/// <summary>
/// V. 字幕匹配 v2 的语料回归。
///
/// 语料全部是合成文件名（不含任何真实机器上的路径），覆盖六类真实场景：
/// 同名、跨语言同集、同目录双剧同集、双语字幕、多集范围、分辨率冲突。
///
/// 核心断言是「自动挂载的精确率」而不是召回率：错挂会被合并进成品，
/// 代价远高于漏挂，所以宁可在建议档停下。
/// </summary>
internal static partial class Program
{
    private static void CheckSubtitleMatchV2()
    {
        const string Dir = @"X:\Fixtures\Show\";
        const string DirB = @"X:\Fixtures\Other\";

        // ---- 解析层 ----
        MediaName sig = MediaNameParser.Parse(Dir + "Sample.Show.S02E01.1080p.BluRay.x264-GRP.mkv");
        Equal("V01 解析：季号", 2, sig.Season);
        Equal("V02 解析：集号", "1", string.Join("-", sig.Episodes));
        Equal("V03 解析：分辨率", "1080p", sig.Resolution);
        Equal("V04 解析：片源", "bluray", sig.Source);
        Equal("V05 解析：视频编码", "x264", sig.VideoCodec);
        Equal("V06 解析：发布组", "GRP", sig.ReleaseGroup);
        Equal("V07 解析：类型为剧集", MediaKind.Episode, sig.Kind);
        Check("V08 解析：标题不含技术词与季集号",
              sig.TitleTokens.All(t => t.ToLowerInvariant() is not ("1080p" or "bluray" or "x264" or "grp")),
              "实际标题词：" + string.Join("|", sig.TitleTokens));

        MediaName glued = MediaNameParser.Parse(Dir + "示例剧S02E01.srt");
        Equal("V09 中文紧贴季集号：季", 2, glued.Season);
        Equal("V10 中文紧贴季集号：集", "1", string.Join("-", glued.Episodes));
        Equal("V11 中文紧贴季集号：标题不含集号", "示例剧", glued.Title);

        MediaName multi = MediaNameParser.Parse(Dir + "Sample.Show.S01E01E02.mkv");
        Sequence("V12 多集连写 E01E02", new[] { "1", "2" }, multi.Episodes.Select(x => x.ToString()));

        MediaName range = MediaNameParser.Parse(Dir + "Sample.Show.S01E03-E05.mkv");
        Sequence("V13 多集范围 E03-E05", new[] { "3", "4", "5" }, range.Episodes.Select(x => x.ToString()));

        MediaName cjkRange = MediaNameParser.Parse(Dir + "示例剧 第03-04集.srt");
        Sequence("V14 中文集号范围", new[] { "3", "4" }, cjkRange.Episodes.Select(x => x.ToString()));

        MediaName bilingual = MediaNameParser.Parse(Dir + "Sample.Show.S02E01.chs&eng.srt");
        Equal("V15 双语字幕：语言标记保留两种", "chs+eng", bilingual.LanguageKey);
        Check("V16 双语字幕：都归到 chi 语言码", bilingual.Languages.Contains("chi"));

        MediaName seasonDir = MediaNameParser.Parse(@"X:\Fixtures\Show\Season 2\Sample.Show.E05.mkv");
        Equal("V17 目录先验：从 Season 2 推出季号", 2, seasonDir.SeasonFromDir);
        Equal("V18 目录先验：文件名没写季号", null, seasonDir.Season);
        Equal("V19 目录先验：有效季号取目录", 2, seasonDir.EffectiveSeason);

        MediaName inner = MediaNameParser.Parse(Dir + "Sample.Show.S02E01.mkv.chs.srt");
        Equal("V20 内层容器：识别 mkv", "mkv", inner.Container);
        Equal("V21 内层容器：语言为 chs", "chs", inner.LanguageKey);
        Equal("V22 内层容器：季集仍可解析", "2-1", $"{inner.Season}-{string.Join("-", inner.Episodes)}");

        MediaName movie = MediaNameParser.Parse(Dir + "Sample.Movie.2021.2160p.WEB-DL.mkv");
        Equal("V23 电影：年份", 2021, movie.Year);
        Equal("V24 电影：类型", MediaKind.Movie, movie.Kind);
        Equal("V25 电影：片源归一为 web", "web", movie.Source);

        MediaName crc = MediaNameParser.Parse(Dir + "[Grp] Sample Show - 03 [1080p][1A2B3C4D].mkv");
        Equal("V26 方括号发布组", "Grp", crc.ReleaseGroup);
        Equal("V27 CRC32", "1A2B3C4D", crc.Crc32 ?? "");
        Equal("V28 方括号写法：集号", "3", string.Join("-", crc.Episodes));

        // ---- 打分与分档 ----
        MatchPolicy std = MatchPolicy.Standard;

        // 1) 同名（只差语言后缀）→ 自动
        var v1 = new List<string> { Dir + "Sample.Movie.2021.mkv" };
        var s1 = new List<string> { Dir + "Sample.Movie.2021.chs.srt" };
        SubtitleMatchOutcome o1 = SubtitleMatchEngine.Match(v1, s1, std);
        Equal("V29 同名：自动挂载", 1, o1.Mapping[v1[0]].Count);
        Equal("V30 同名：无建议项", 0, o1.Suggested.Count);

        // 2) 同集、跨语言（中文标题 vs 英文标题）→ 靠季集证据自动
        var v2 = new List<string> { Dir + "Sample.Show.S02E01.1080p.mkv" };
        var s2 = new List<string> { Dir + "示例剧S02E01.srt" };
        SubtitleMatchOutcome o2 = SubtitleMatchEngine.Match(v2, s2, std);
        Equal("V31 跨语言同集：自动挂载", 1, o2.Mapping[v2[0]].Count);
        Check("V32 跨语言同集：证据里有季集一致",
              o2.Explain(s2[0], v2[0])?.Items.Any(i => i.Kind == MatchEvidenceKind.SeasonEpisode) == true);

        // 3) 同目录两部剧各有 S02E01 → 各自的字幕必须挂到各自目录的视频
        var v3 = new List<string>
        {
            Dir + "Sample.Show.S02E01.mkv",
            DirB + "Other.Show.S02E01.mkv",
        };
        var s3 = new List<string> { DirB + "Other.Show.S02E01.chs.srt" };
        SubtitleMatchOutcome o3 = SubtitleMatchEngine.Match(v3, s3, std);
        Equal("V33 双剧同集：正确挂到同目录那个", 1, o3.Mapping[v3[1]].Count);
        Equal("V34 双剧同集：不会挂到另一部", 0, o3.Mapping[v3[0]].Count);

        // 4) 集号不同 → 硬否决
        var v4 = new List<string> { Dir + "Sample.Show.S02E01.mkv" };
        var s4 = new List<string> { Dir + "Sample.Show.S02E02.chs.srt" };
        SubtitleMatchOutcome o4 = SubtitleMatchEngine.Match(v4, s4, std);
        Equal("V35 集号不同：不挂载", 0, o4.Mapping[v4[0]].Count);
        Equal("V36 集号不同：进未匹配", 1, o4.Unmatched.Count);
        Equal("V37 集号不同：否决理由是集号",
              VetoReason.EpisodeConflict, o4.Explain(s4[0], v4[0])?.Veto ?? VetoReason.None);

        // 5) 季号不同 → 硬否决
        var v5 = new List<string> { Dir + "Sample.Show.S03E01.mkv" };
        var s5 = new List<string> { Dir + "示例剧S02E01.srt" };
        SubtitleMatchOutcome o5 = SubtitleMatchEngine.Match(v5, s5, std);
        Equal("V38 季号不同：否决理由是季号",
              VetoReason.SeasonConflict, o5.Explain(s5[0], v5[0])?.Veto ?? VetoReason.None);

        // 6) 同语言不同剧、集号相同 → 标题扣分后不得自动挂
        var v6 = new List<string> { Dir + "Sample.Show.S02E01.mkv" };
        var s6 = new List<string> { Dir + "Another.Show.S02E01.chs.srt" };
        SubtitleMatchOutcome o6 = SubtitleMatchEngine.Match(v6, s6, std);
        Equal("V39 同语言不同剧：不自动挂", 0, o6.Mapping[v6[0]].Count);

        // 7) 双语字幕：同集两份不同语言都要能挂
        var v7 = new List<string> { Dir + "Sample.Show.S02E01.mkv" };
        var s7 = new List<string>
        {
            Dir + "Sample.Show.S02E01.chs.srt",
            Dir + "Sample.Show.S02E01.eng.srt",
        };
        SubtitleMatchOutcome o7 = SubtitleMatchEngine.Match(v7, s7, std);
        Equal("V40 同集双语言：两份都挂上", 2, o7.Mapping[v7[0]].Count);

        // 8) 分辨率冲突是软惩罚：仍然挂，但证据里必须有冲突项
        var v8 = new List<string> { Dir + "Sample.Movie.2021.2160p.mkv" };
        var s8 = new List<string> { Dir + "Sample.Movie.2021.1080p.chs.srt" };
        SubtitleMatchOutcome o8 = SubtitleMatchEngine.Match(v8, s8, std);
        Equal("V41 分辨率冲突：仍然挂上", 1, o8.Mapping[v8[0]].Count);
        Check("V42 分辨率冲突：证据里有冲突项",
              o8.Explain(s8[0], v8[0])?.Items.Any(i => i.Kind == MatchEvidenceKind.ResolutionConflict) == true);

        // 9) 时长证据：一致则大幅加分，冲突则否决
        var v9 = new List<string> { Dir + "Sample.Movie.2021.mkv" };
        var s9 = new List<string> { Dir + "Sample.Movie.2021.chs.srt" };
        var durVideo = new Dictionary<string, double>(StringComparer.Ordinal) { [v9[0]] = 5400 };
        var durSubOk = new Dictionary<string, double>(StringComparer.Ordinal) { [s9[0]] = 5400.4 };
        SubtitleMatchOutcome o9 = SubtitleMatchEngine.Match(v9, s9, std, videoDurations: durVideo, subtitleDurations: durSubOk);
        Check("V43 时长一致：证据里有时长命中",
              o9.Explain(s9[0], v9[0])?.Items.Any(i => i.Kind == MatchEvidenceKind.DurationExact) == true);

        var durSubBad = new Dictionary<string, double>(StringComparer.Ordinal) { [s9[0]] = 4200 };
        SubtitleMatchOutcome o9b = SubtitleMatchEngine.Match(v9, s9, std, videoDurations: durVideo, subtitleDurations: durSubBad);
        Equal("V44 时长相差过大：否决",
              VetoReason.DurationConflict, o9b.Explain(s9[0], v9[0])?.Veto ?? VetoReason.None);
        Equal("V45 时长相差过大：不挂载", 0, o9b.Mapping[v9[0]].Count);

        // 10) 档位：严格档对证据的要求更高
        var v10 = new List<string> { Dir + "Sample.Show.S02E01.mkv" };
        var s10 = new List<string> { Dir + "示例剧S02E01.srt" };
        SubtitleMatchOutcome o10 = SubtitleMatchEngine.Match(v10, s10, MatchPolicy.Strict);
        Check("V46 严格档：跨语言同集至少落在挂载或建议里",
              o10.Mapping[v10[0]].Count + o10.Suggested.Count >= 1);

        // 11) 旧浮点阈值映射到档位
        Equal("V47 阈值映射：0.9 → 严格", "strict", MatchPolicy.FromLegacyThreshold(0.9).Name);
        Equal("V48 阈值映射：0.72 → 标准", "standard", MatchPolicy.FromLegacyThreshold(0.72).Name);
        Equal("V49 阈值映射：0.5 → 宽松", "loose", MatchPolicy.FromLegacyThreshold(0.5).Name);

        // 12) 旧接口桥接
        MatchResult legacyShape = SubtitleMatcher.MatchV2(v2, s2, std);
        Equal("V50 桥接：MatchV2 挂载数与引擎一致", 1, legacyShape.Mapping[v2[0]].Count);
        Check("V51 桥接：MatchV2 暴露证据查询", legacyShape.Explain(s2[0], v2[0]) is not null);

        MatchResult autoOff = SubtitleMatcher.MatchAuto(v2, s2, useV2: false, threshold: 0.72);
        Check("V52 桥接：关闭 v2 时走旧引擎（返回可用的 Mapping）",
              autoOff.Mapping.ContainsKey(v2[0]));

        // 13) 一份字幕只挂一个视频（同一路径重复出现时也只挂一次）
        var v13 = new List<string>
        {
            Dir + "Sample.Show.S02E01.mkv",
            Dir + "Sample.Show.S02E01.mkv",
        };
        var s13 = new List<string> { Dir + "Sample.Show.S02E01.chs.srt" };
        SubtitleMatchOutcome o13 = SubtitleMatchEngine.Match(v13, s13, std);
        Equal("V53 同一份字幕只挂一个视频", 1, o13.Assigned.Count);

        // 14) 空输入不抛
        SubtitleMatchOutcome empty = SubtitleMatchEngine.Match(Array.Empty<string>(), Array.Empty<string>(), std);
        Equal("V54 空输入：无挂载", 0, empty.Assigned.Count);

        // 15) 字幕时长解析
        string tmpDir = Path.Combine(Path.GetTempPath(), "subfusion-v2-" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(tmpDir);
            string srt = Path.Combine(tmpDir, "a.srt");
            File.WriteAllText(srt,
                "1\r\n00:00:01,000 --> 00:00:03,500\r\nline\r\n\r\n2\r\n00:52:10,000 --> 00:52:14,250\r\nline\r\n",
                new UTF8Encoding(false));
            double? d = SubtitleDuration.Read(srt);
            Near("V55 字幕时长：取最后一条结束时间", 3134.25, d ?? -1, 0.01);

            string ass = Path.Combine(tmpDir, "b.ass");
            File.WriteAllText(ass,
                "[Events]\r\nFormat: Layer, Start, End, Style, Text\r\n" +
                "Dialogue: 0,0:00:01.00,0:00:03.50,Default,hi\r\n" +
                "Dialogue: 0,0:10:00.00,0:10:05.00,Default,bye\r\n",
                new UTF8Encoding(false));
            double? da = SubtitleDuration.Read(ass);
            Near("V56 ASS 时长：取最后一条结束时间", 605.0, da ?? -1, 0.01);

            string sup = Path.Combine(tmpDir, "c.sup");
            File.WriteAllBytes(sup, new byte[16]);
            Equal("V57 图形字幕：不返回时长", null, SubtitleDuration.Read(sup));
        }
        finally
        {
            try { Directory.Delete(tmpDir, true); } catch { /* 清理失败不影响断言 */ }
        }
    }

    /// <summary>
    /// W. 匹配设置的界面接线。
    ///
    /// 这些断言守的是「重构后界面没有留下死控件」：阈值输入框必须被严格度选择器取代，
    /// 疑似匹配区必须真的绑到了集合，设置项必须真的落盘。它们不做运行时验证，
    /// 只读 XAML / C# 源文件——GUI 启动验证在本项目里是不做的。
    /// </summary>
    private static void CheckMatchSettingsWiring()
    {
        string? page = FindAppFile(Path.Combine("Pages", "SubtitlePage.xaml"));
        Check("W01 字幕页 XAML 可读", page is not null);
        if (page is null) return;

        Check("W02 字幕页不再有裸浮点阈值输入框",
              !page.Contains("Minimum=\"0.4\"", StringComparison.Ordinal));
        // 严格度选择器现在绑的是带说明文案的选项集合，不再直接绑字符串属性。
        Check("W03 字幕页有严格度选择器",
              page.Contains("ViewModel.SelectedStrictness", StringComparison.Ordinal) &&
              page.Contains("ViewModel.StrictnessOptions", StringComparison.Ordinal));
        Check("W03b 严格度带三档说明（否则用户只能盲选）",
              page.Contains("ViewModel.StrictnessHint", StringComparison.Ordinal));
        Check("W04 字幕页有结构化匹配开关",
              page.Contains("ViewModel.MatchEngineV2", StringComparison.Ordinal));
        Check("W05 字幕页绑定疑似匹配集合",
              page.Contains("ViewModel.Suggestions", StringComparison.Ordinal));
        Check("W06 疑似匹配行绑定了确认与忽略命令",
              page.Contains("AcceptCommand", StringComparison.Ordinal) &&
              page.Contains("IgnoreCommand", StringComparison.Ordinal));
        Check("W07 疑似匹配区按有无内容显隐",
              page.Contains("ViewModel.HasSuggestions", StringComparison.Ordinal));

        // 设置页只保留全局项（主题 / 媒体工具 / 配置文件）。功能参数一律在各功能页调整，
        // 设置页再放一份就是同一个值两个入口。这两条守的是「重复设置不会被加回来」。
        string? settingsPage = FindAppFile(Path.Combine("Pages", "SettingsPage.xaml"));
        Check("W08 设置页不再重复字幕合并参数",
              settingsPage is not null &&
              !settingsPage.Contains("ViewModel.Container", StringComparison.Ordinal) &&
              !settingsPage.Contains("ViewModel.Crf", StringComparison.Ordinal) &&
              !settingsPage.Contains("ViewModel.MatchStrictness", StringComparison.Ordinal));
        Check("W09 设置页不再重复视频合并参数",
              settingsPage is not null &&
              !settingsPage.Contains("ViewModel.MergeContainer", StringComparison.Ordinal) &&
              !settingsPage.Contains("ViewModel.MergeCrf", StringComparison.Ordinal) &&
              !settingsPage.Contains("ViewModel.MergeOutputDir", StringComparison.Ordinal));
        Check("W09b 设置页保留全局项",
              settingsPage is not null &&
              settingsPage.Contains("ViewModel.IsSystemTheme", StringComparison.Ordinal) &&
              settingsPage.Contains("ViewModel.FfmpegPath", StringComparison.Ordinal) &&
              settingsPage.Contains("ViewModel.ConfigPath", StringComparison.Ordinal));
        Check("W09c 功能参数仍可在各自页面调整",
              page.Contains("ViewModel.Container", StringComparison.Ordinal) &&
              page.Contains("ViewModel.Crf", StringComparison.Ordinal));
        string? mergePage = FindAppFile(Path.Combine("Pages", "MergePage.xaml"));
        Check("W09d 视频合并参数仍可在视频合并页调整",
              mergePage is not null &&
              mergePage.Contains("ViewModel.Container", StringComparison.Ordinal) &&
              mergePage.Contains("ViewModel.Crf", StringComparison.Ordinal) &&
              mergePage.Contains("ViewModel.OutputDirectory", StringComparison.Ordinal));

        string? settings = FindAppFile(Path.Combine("Services", "AppSettings.cs"));
        Check("W10 设置项落盘：引擎开关", settings?.Contains("match_engine_v2", StringComparison.Ordinal) == true);
        Check("W11 设置项落盘：严格度", settings?.Contains("match_strictness", StringComparison.Ordinal) == true);

        string? vm = FindAppFile(Path.Combine("ViewModels", "SubtitleViewModel.cs"));
        Check("W12 匹配按开关分派引擎",
              vm?.Contains("MatchEngineV2", StringComparison.Ordinal) == true &&
              vm?.Contains("SubtitleMatcher.MatchV2", StringComparison.Ordinal) == true);
        Check("W13 严格度映射到分档参数",
              vm?.Contains("MatchPolicy.Strict", StringComparison.Ordinal) == true);
        Check("W14 时长复核会撤销明显错挂",
              vm?.Contains("RecheckDurationsAsync", StringComparison.Ordinal) == true);
        Check("W15 用户确认的挂载标记为已编辑（不被下次自动匹配冲掉）",
              vm?.Contains("job.UserEdited = true", StringComparison.Ordinal) == true);
    }
}
