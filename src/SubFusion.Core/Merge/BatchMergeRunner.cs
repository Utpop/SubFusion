using System.Globalization;
using SubFusion.Core.Services;

namespace SubFusion.Core.Merge;

/// <summary>批量合并进度：外层是整个批次的进度，内层是当前文件夹这一次合并的进度。</summary>
public sealed record BatchMergeProgress(
    int FolderIndex,
    int FolderCount,
    string FolderName,
    double OverallPercent,
    MergeProgress? Inner);

/// <summary>一个文件夹的合并结果。</summary>
public sealed class BatchFolderResult
{
    public string FolderName { get; init; } = "";
    public string FolderPath { get; init; } = "";
    public bool Ok { get; init; }

    /// <summary>成品路径（成功时存在）。</summary>
    public string OutputPath { get; init; } = "";

    /// <summary>本次是否重新编码（false 表示无损拼接 / 无损重封装）。</summary>
    public bool UsedReencode { get; init; }

    public int InputCount { get; init; }

    /// <summary>成功且校验通过后被删除的源文件数。</summary>
    public int DeletedCount { get; init; }

    public List<string> Notices { get; init; } = new();
    public string Error { get; init; } = "";
    public double ElapsedSeconds { get; init; }

    public string OutputFileName
    {
        get
        {
            try { return OutputPath.Length == 0 ? "" : Path.GetFileName(OutputPath); }
            catch { return OutputPath; }
        }
    }

    /// <summary>界面上的一句话结果。</summary>
    public string SummaryText => Ok
        ? string.Format(CultureInfo.InvariantCulture, "已完成：{0}（{1}，{2} 个视频）",
            OutputFileName, UsedReencode ? "重新编码" : "无损拼接", InputCount)
        : "失败：" + Error;

    public string StatusTag => Ok ? "done" : "failed";
    public string StatusText => Ok ? "已完成" : "失败";
}

/// <summary>整批合并的结果。</summary>
public sealed class BatchMergeResult
{
    public string ParentRoot { get; init; } = "";
    public List<BatchFolderResult> Folders { get; init; } = new();
    public bool Cancelled { get; init; }

    /// <summary>批次级错误（例如没有可处理的文件夹、外部工具缺失）；空表示批次正常结束。</summary>
    public string Error { get; init; } = "";

    public int OkCount => Folders.Count(f => f.Ok);
    public int FailCount => Folders.Count(f => !f.Ok);
    public int TotalDeleted => Folders.Sum(f => f.DeletedCount);

    public bool Ok => Error.Length == 0 && FailCount == 0;

    public string SummaryText
    {
        get
        {
            if (Error.Length > 0) return Error;
            var parts = new List<string>
            {
                string.Format(CultureInfo.InvariantCulture, "成功 {0} 个", OkCount),
            };
            if (FailCount > 0) parts.Add(string.Format(CultureInfo.InvariantCulture, "失败 {0} 个", FailCount));
            if (Cancelled) parts.Add("已取消，其余未处理");
            string text = "批量合并结束：" + string.Join(" · ", parts) + "。";
            if (TotalDeleted > 0)
                text += string.Format(CultureInfo.InvariantCulture, "已删除 {0} 个源文件。", TotalDeleted);
            return text;
        }
    }
}

/// <summary>
/// 按 <see cref="BatchFolderPlan"/> 逐个文件夹执行合并。
///
/// 这里只做编排：每个文件夹构造一份 <see cref="VideoMergeOptions"/> 交给
/// <see cref="VideoMergeTask"/>，与单次合并在视频合并页走的是同一条引擎路径——
/// 校验、避让命名、删源条件、章节写入全部沿用引擎的实现，不在这里另写一套。
///
/// 两条硬约束：
/// <list type="number">
/// <item><b>一个文件夹失败不影响其余</b>。逐个记下失败原因并继续，最后统一汇报；
///   否则第 3 个文件夹里有个坏文件，后面 10 个就都白等了。</item>
/// <item><b>取消是立即生效且可解释的</b>。取消后停止派发后续文件夹，
///   已完成的结果照常返回，界面因此能说清「做到哪一步停的」。</item>
/// </list>
/// </summary>
public static class BatchMergeRunner
{
    /// <summary>
    /// 执行整批合并。
    /// </summary>
    /// <param name="plan">扫描阶段确定的计划。</param>
    /// <param name="template">选项模板：每个文件夹克隆一份，只替换输入列表、输出路径与章节标题。</param>
    /// <param name="task">已定位好外部工具的合并任务。</param>
    /// <param name="onFolderCompleted">每完成一个文件夹立即回调一次，界面据此逐行点亮结果。</param>
    public static async Task<BatchMergeResult> RunAsync(
        BatchFolderPlan plan,
        VideoMergeOptions template,
        VideoMergeTask task,
        IProgress<BatchMergeProgress>? progress = null,
        Action<BatchFolderResult>? onFolderCompleted = null,
        CancellationToken cancellationToken = default)
    {
        if (plan is null) throw new ArgumentNullException(nameof(plan));
        if (task is null) throw new ArgumentNullException(nameof(task));

        var results = new List<BatchFolderResult>();
        if (plan.Folders.Count == 0)
            return new BatchMergeResult { ParentRoot = plan.ParentRoot, Error = "没有可合并的文件夹。" };

        int count = plan.Folders.Count;
        for (int index = 0; index < count; index++)
        {
            if (cancellationToken.IsCancellationRequested)
                return new BatchMergeResult
                {
                    ParentRoot = plan.ParentRoot,
                    Folders = results,
                    Cancelled = true,
                };

            BatchFolderItem item = plan.Folders[index];
            VideoMergeOptions options = BuildOptions(template, item);

            int folderNumber = index;
            var inner = new Progress<MergeProgress>(p =>
            {
                // 单个文件夹内部的百分比折算到整批：第 i 个文件夹占 [i/n, (i+1)/n)。
                // 不折算的话进度条会在每个文件夹开头跳回 0，看起来像重新开始。
                double overall = (folderNumber + Math.Clamp(p.Percent, 0, 100) / 100.0) / count * 100.0;
                progress?.Report(new BatchMergeProgress(folderNumber, count, item.FolderName, overall, p));
            });

            MergeResult result;
            try
            {
                result = await task.RunAsync(options, inner, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return new BatchMergeResult
                {
                    ParentRoot = plan.ParentRoot,
                    Folders = results,
                    Cancelled = true,
                };
            }
            catch (Exception ex)
            {
                var failure = new BatchFolderResult
                {
                    FolderName = item.FolderName,
                    FolderPath = item.FolderPath,
                    Ok = false,
                    InputCount = item.VideoCount,
                    Error = ex.Message,
                };
                results.Add(failure);
                onFolderCompleted?.Invoke(failure);
                continue;
            }

            if (result.Status == MergeStatus.Cancelled)
                return new BatchMergeResult
                {
                    ParentRoot = plan.ParentRoot,
                    Folders = results,
                    Cancelled = true,
                };

            var folderResult = new BatchFolderResult
            {
                FolderName = item.FolderName,
                FolderPath = item.FolderPath,
                Ok = result.Ok,
                OutputPath = result.OutputPath,
                UsedReencode = result.UsedReencode,
                InputCount = item.VideoCount,
                DeletedCount = result.DeletedSources.Count,
                Notices = result.Notices.ToList(),
                Error = result.Ok ? "" : result.Error,
                ElapsedSeconds = result.ElapsedSeconds,
            };
            results.Add(folderResult);
            onFolderCompleted?.Invoke(folderResult);
        }

        return new BatchMergeResult { ParentRoot = plan.ParentRoot, Folders = results };
    }

    /// <summary>为单个文件夹构造选项：只替换输入、输出与章节标题，其余设置沿用模板。</summary>
    public static VideoMergeOptions BuildOptions(VideoMergeOptions template, BatchFolderItem item)
    {
        VideoMergeOptions options = template.Clone();
        options.Inputs = item.Videos.ToList();
        options.OutputPath = item.OutputPath;
        // 章节标题默认取各自文件名；模板里已给出更长列表时也按本次输入重新取，
        // 否则会把上一个文件夹的标题套到这一个上。
        if (options.AutoChapters)
            options.ChapterTitles = item.Videos
                .Select(v => Path.GetFileNameWithoutExtension(v))
                .ToList();
        return options;
    }
}
