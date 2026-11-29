using System.Globalization;
using SubFusion.Core.Media;
using SubFusion.Core.Services;

namespace SubFusion.Core.Merge;

/// <summary>扫描时被跳过的子文件夹及原因。</summary>
public enum BatchSkipReason
{
    /// <summary>文件夹内没有视频文件。</summary>
    NoVideo = 0,

    /// <summary>文件夹内只有一个视频，无需合并。</summary>
    SingleVideo,

    /// <summary>本层没有视频，只有更深的子文件夹里有。</summary>
    DeeperOnly,
}

/// <summary>被跳过的子文件夹。</summary>
public sealed record BatchFolderSkipped(
    string FolderName,
    string FolderPath,
    BatchSkipReason Reason,
    int VideoCount)
{
    /// <summary>跳过的书面说明，直接显示给用户。</summary>
    public string ReasonText => Reason switch
    {
        BatchSkipReason.SingleVideo =>
            string.Format(CultureInfo.InvariantCulture, "该文件夹仅有 {0} 个视频，无需合并，已跳过", VideoCount),
        BatchSkipReason.DeeperOnly =>
            "该文件夹本层没有视频，视频位于更深的子文件夹中；当前仅处理第一层子文件夹，已跳过",
        _ => "该文件夹内没有视频文件，已跳过",
    };

    /// <summary>界面配色用的标签（与 StateTagToBrush 一致）。</summary>
    public string StatusTag => "skipped";

    public string StatusText => "已跳过";
}

/// <summary>
/// 待合并的一个子文件夹：里面有若干个视频，合并成一个以文件夹名命名的成品。
/// </summary>
public sealed class BatchFolderItem
{
    /// <summary>源文件夹的完整路径。</summary>
    public string FolderPath { get; init; } = "";

    /// <summary>文件夹名（成品名就取自它）。</summary>
    public string FolderName { get; init; } = "";

    /// <summary>按自然顺序排好的视频列表，顺序即合并顺序。</summary>
    public List<string> Videos { get; init; } = new();

    /// <summary>成品文件名（含扩展名）。</summary>
    public string OutputFileName { get; init; } = "";

    /// <summary>成品完整路径（父文件夹下）。</summary>
    public string OutputPath { get; init; } = "";

    public int VideoCount => Videos.Count;

    public string VideoCountText =>
        string.Format(CultureInfo.InvariantCulture, "{0} 个视频", VideoCount);

    /// <summary>按合并顺序列出的文件名，用于界面提示。</summary>
    public string FileListText => string.Join("、", Videos.Select(SafeFileName));

    private static string SafeFileName(string path)
    {
        try { return Path.GetFileName(path); }
        catch { return path; }
    }
}

/// <summary>
/// 一次批量合并的扫描结果：父文件夹下每一个「本层至少有两个视频」的子文件夹各算一项任务。
///
/// 为什么先扫描再执行：一次会在用户目录里连续产出十几个成品、并按设置删除原视频。
/// 把「哪些文件夹会被处理、成品叫什么名字、哪些会被跳过及原因」先摆出来，
/// 用户能在动手之前发现选错了父文件夹，而不是等删完了才发现。
/// </summary>
public sealed class BatchFolderPlan
{
    /// <summary>父文件夹（所有成品都写在这里）。</summary>
    public string ParentRoot { get; init; } = "";

    /// <summary>待合并的文件夹，按名称自然排序。</summary>
    public List<BatchFolderItem> Folders { get; init; } = new();

    /// <summary>被跳过的文件夹。</summary>
    public List<BatchFolderSkipped> Skipped { get; init; } = new();

    /// <summary>父文件夹根目录下的视频数量：它们不属于任何子文件夹，不参与本批次。</summary>
    public int RootVideoCount { get; init; }

    /// <summary>需要告知用户、但不构成失败的事项。</summary>
    public List<string> Notices { get; init; } = new();

    public int FolderCount => Folders.Count;
    public int TotalVideos => Folders.Sum(f => f.VideoCount);

    public string SummaryText =>
        string.Format(CultureInfo.InvariantCulture,
            "共 {0} 个文件夹可以合并（合计 {1} 个视频），另有 {2} 个已跳过。",
            FolderCount, TotalVideos, Skipped.Count);
}

/// <summary>
/// 「一个父文件夹里每个子文件夹各合并一次」的扫描器。
///
/// 三条约束：
/// <list type="number">
/// <item><b>只看第一层子文件夹，且只取该层自己的视频</b>。成品名取自文件夹名，
///   这个对应关系只在第一层成立；再往下递归就会出现「两个不同文件夹合并成同一个名字」。</item>
/// <item><b>不足两个视频的文件夹一律跳过并说明原因</b>。一个视频「合并」只是换个名字换封装，
///   在用户不知情时替他改名，比不动更糟。</item>
/// <item><b>只读磁盘，不写任何东西</b>。扫描可以在任意时刻重做，不会留下痕迹。</item>
/// </list>
/// </summary>
public static class BatchFolderPlanner
{
    /// <summary>扫描父文件夹，生成批量合并计划。</summary>
    public static BatchFolderPlan Scan(string parentRoot, string container)
    {
        if (string.IsNullOrWhiteSpace(parentRoot))
            throw new ArgumentException("未指定父文件夹", nameof(parentRoot));

        string root = Path.GetFullPath(parentRoot);
        if (!Directory.Exists(root))
            throw new DirectoryNotFoundException("父文件夹不存在：" + root);

        string extension = NormalizeExtension(container);
        var folders = new List<BatchFolderItem>();
        var skipped = new List<BatchFolderSkipped>();
        var notices = new List<string>();

        foreach (string dir in EnumerateChildFolders(root))
        {
            string name = Path.GetFileName(dir);
            List<string> videos = CollectVideos(dir);
            if (videos.Count >= 2)
            {
                string fileName = BuildOutputFileName(name, extension);
                folders.Add(new BatchFolderItem
                {
                    FolderPath = dir,
                    FolderName = name,
                    Videos = videos,
                    OutputFileName = fileName,
                    OutputPath = Path.Combine(root, fileName),
                });
                continue;
            }

            BatchSkipReason reason = videos.Count == 1
                ? BatchSkipReason.SingleVideo
                : (HasVideosBelow(dir) ? BatchSkipReason.DeeperOnly : BatchSkipReason.NoVideo);
            skipped.Add(new BatchFolderSkipped(name, dir, reason, videos.Count));
        }

        // 按文件夹名自然排序（「第2集」在「第10集」之前），与合并页的排序口径一致。
        folders.Sort((a, b) => NaturalComparer.Instance.Compare(a.FolderName, b.FolderName));
        skipped.Sort((a, b) => NaturalComparer.Instance.Compare(a.FolderName, b.FolderName));

        int rootVideos = CollectVideos(root).Count;
        if (rootVideos > 0)
            notices.Add(string.Format(CultureInfo.InvariantCulture,
                "父文件夹根目录下另有 {0} 个视频文件，它们不属于任何子文件夹，本次不处理。", rootVideos));
        if (folders.Count > 0)
            notices.Add("成品统一写入父文件夹，文件名取自各自子文件夹的名称；源视频按设置处理。");

        return new BatchFolderPlan
        {
            ParentRoot = root,
            Folders = folders,
            Skipped = skipped,
            RootVideoCount = rootVideos,
            Notices = notices,
        };
    }

    /// <summary>规整输出扩展名：非 mp4 一律按 mkv 处理。</summary>
    public static string NormalizeExtension(string? container)
        => string.Equals((container ?? "").Trim().TrimStart('.'), "mp4",
                         StringComparison.OrdinalIgnoreCase) ? ".mp4" : ".mkv";

    /// <summary>
    /// 由文件夹名生成成品文件名。
    ///
    /// 文件夹名本身若已带视频扩展名（例如「第 1 集.mkv」），先去掉再拼，
    /// 否则会得到「第 1 集.mkv.mkv」。
    /// </summary>
    public static string BuildOutputFileName(string folderName, string extension)
    {
        string name = (folderName ?? "").Trim();
        if (name.Length == 0) name = "未命名";
        if (SubFusion.Core.Constants.VideoExts.Contains(Path.GetExtension(name)))
            name = Path.GetFileNameWithoutExtension(name);
        return GroupFolderPlanner.Sanitize(name) + extension;
    }

    /// <summary>父文件夹的直接子文件夹（跳过隐藏目录与 junction/符号链接）。</summary>
    private static IEnumerable<string> EnumerateChildFolders(string root)
    {
        List<string> dirs;
        try { dirs = Directory.GetDirectories(root).ToList(); }
        catch { return Array.Empty<string>(); }

        var result = new List<string>(dirs.Count);
        foreach (string dir in dirs)
        {
            string leaf;
            try { leaf = Path.GetFileName(dir); }
            catch { continue; }
            if (leaf.StartsWith('.')) continue;          // 约定俗成：点开头的是工具目录
            try
            {
                FileAttributes attributes = File.GetAttributes(dir);
                if ((attributes & FileAttributes.Hidden) != 0) continue;
                // junction / 目录符号链接可能指向别处，甚至成环，不参与扫描。
                if ((attributes & FileAttributes.ReparsePoint) != 0) continue;
            }
            catch { continue; }
            result.Add(dir);
        }
        return result;
    }

    /// <summary>只取该层自己的视频（不递归），按文件名自然排序。</summary>
    private static List<string> CollectVideos(string dir)
    {
        List<string> videos = FileCollector.Collect(new[] { dir }, recursive: false).Videos;
        videos.Sort((a, b) => NaturalComparer.Instance.Compare(Path.GetFileName(a), Path.GetFileName(b)));
        return videos;
    }

    /// <summary>该文件夹下面（不含本层）是否还有视频——用于区分「没有视频」与「视频在更深层」。</summary>
    private static bool HasVideosBelow(string dir)
    {
        try
        {
            foreach (string sub in Directory.GetDirectories(dir))
            {
                string leaf = Path.GetFileName(sub);
                if (leaf.StartsWith('.')) continue;
                try
                {
                    if ((File.GetAttributes(sub) & FileAttributes.ReparsePoint) != 0) continue;
                }
                catch { continue; }
                if (CollectVideos(sub).Count > 0) return true;
                if (HasVideosBelow(sub)) return true;
            }
        }
        catch
        {
            // 没有权限的目录等同于「下面没有视频」：扫描是只读的，不应因个别目录失败而中断。
        }
        return false;
    }
}
