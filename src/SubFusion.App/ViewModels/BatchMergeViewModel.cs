using System.Collections.ObjectModel;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using SubFusion.App.Services;
using SubFusion.Core;
using SubFusion.Core.Merge;
using SubFusion.Core.Services;

namespace SubFusion.App.ViewModels;

/// <summary>
/// 批量合并列表的一行：对应父文件夹下的一个子文件夹。
///
/// 行对象是原地刷新的（与合并页、任务中心的列表一致），因此界面上的绑定必须写
/// Mode=OneWay，否则行状态会永远停在扫描时的那一个值。
/// </summary>
public sealed partial class BatchFolderRowViewModel : ObservableObject
{
    public BatchFolderRowViewModel(BatchFolderItem item, int index)
    {
        Item = item;
        Index = index;
        OutputName = item.OutputFileName;
    }

    public BatchFolderItem Item { get; }

    /// <summary>在批次中的序号（从 0 开始）。</summary>
    public int Index { get; }

    public string FolderName => Item.FolderName;
    public string FolderPath => Item.FolderPath;

    /// <summary>
    /// 成品文件名。初值是扫描时算出的名字；实际写入后由 MarkDone 更新为引擎回报的最终名字——
    /// 目标已存在时引擎会自动避让成「名称 (1)」，行里若仍显示旧名字，用户会去错误的位置找文件。
    /// </summary>
    [ObservableProperty] private string outputName = "";
    public string VideoCountText => Item.VideoCountText;
    public string FileListText => Item.FileListText;

    /// <summary>pending / running / done / failed / skipped，与 StateTagToBrush 的取值一致。</summary>
    [ObservableProperty] private string statusTag = "pending";
    [ObservableProperty] private string statusText = "等待";
    [ObservableProperty] private string detail = "";
    [ObservableProperty] private double percent;

    /// <summary>是否属于「已跳过」的那一组。</summary>
    public bool IsSkipped { get; init; }

    public bool Running => StatusTag == "running";

    /// <summary>
    /// 与状态色配套的字形。颜色不能是唯一的区分信号：
    /// 色觉障碍或投影环境下，状态胶囊几乎是同一个颜色，必须再给一个形状线索。
    /// </summary>
    public string StatusGlyph => StatusTag switch
    {
        "done" => "\uE73E",      // 对勾
        "failed" => "\uE783",    // 错误
        "skipped" => "\uE738",   // 跳过
        "running" => "\uE895",   // 同步中
        _ => "\uE823",           // 等待（时钟）
    };

    partial void OnStatusTagChanged(string value)
    {
        OnPropertyChanged(nameof(Running));
        OnPropertyChanged(nameof(StatusGlyph));
    }

    public void MarkRunning()
    {
        StatusTag = "running";
        StatusText = "合并中";
        Detail = "";
        Percent = 0;
    }

    public void MarkProcessing(string stage, string message, double percent)
    {
        StatusTag = "running";
        StatusText = string.IsNullOrEmpty(stage) ? "合并中" : stage;
        Detail = message;
        Percent = Math.Clamp(percent, 0, 100);
    }

    public void MarkDone(BatchFolderResult result)
    {
        StatusTag = "done";
        StatusText = "已完成";
        Percent = 100;
        // 引擎可能因同名避让改了文件名；行里必须显示真正写出去的那个。
        if (result.OutputFileName.Length > 0) OutputName = result.OutputFileName;
        Detail = result.Notices.Count > 0
            ? result.SummaryText + "；" + string.Join("；", result.Notices)
            : result.SummaryText;
    }

    public void MarkFailed(BatchFolderResult result)
    {
        StatusTag = "failed";
        StatusText = "失败";
        Detail = result.Error;
    }

    public void MarkSkipped()
    {
        StatusTag = "skipped";
        StatusText = "已跳过";
        Detail = "";
    }

    /// <summary>重置为等待状态（重新开始时用）。</summary>
    public void Reset()
    {
        StatusTag = "pending";
        StatusText = "等待";
        Detail = "";
        Percent = 0;
    }
}

/// <summary>
/// 批量合并工作区：一个父文件夹下的每个子文件夹各合并成一个以文件夹名命名的成品。
///
/// 与 Core 的边界：扫描用 <see cref="BatchFolderPlanner"/>，执行用
/// <see cref="BatchMergeRunner"/>，两者都在 Core 内；本类只负责收集路径、
/// 构造选项模板、把进度翻译成界面文字，并在结束时同步列表状态。
///
/// 与「视频合并」页的关系：两边走的是同一套引擎与同一套校验，区别只在
/// 输入与输出的组织方式——合并页一次处理一条列表，这里一次处理一批文件夹。
/// 因此本页不复制任何合并逻辑，只调用引擎。
/// </summary>
public sealed partial class BatchMergeViewModel : ObservableObject
{
    private readonly IUiServices _ui;
    private readonly AppSettings _settings;
    private readonly TaskCenter _tasks;

    private VideoMergeTask? _task;
    private TaskRecord? _record;
    private CancellationTokenSource? _runSource;
    private CancellationTokenSource? _runLinked;
    private CancellationTokenSource? _scanSource;

    private BatchFolderPlan? _plan;
    private bool _loading;
    private bool _progressClosed;

    private DateTime _lastProgressFlush = DateTime.MinValue;

    public BatchMergeViewModel(IUiServices ui, AppSettings settings, TaskCenter tasks)
    {
        _ui = ui;
        _settings = settings;
        _tasks = tasks;
        Rows.CollectionChanged += (_, _) =>
        {
            OnPropertyChanged(nameof(HasRows));
            OnPropertyChanged(nameof(ShowEmptyState));
            OnPropertyChanged(nameof(FolderCountText));
            StartCommand.NotifyCanExecuteChanged();
            ScanCommand.NotifyCanExecuteChanged();
        };
    }

    #region 选项

    public IReadOnlyList<string> Containers { get; } = new[] { "mkv", "mp4" };
    public IReadOnlyList<string> Codecs { get; } = new[] { "", "libx264", "libx265" };
    public IReadOnlyList<string> Presets { get; } =
        new[] { "ultrafast", "veryfast", "fast", "medium", "slow", "veryslow" };

    [ObservableProperty] private string container = "mkv";
    [ObservableProperty] private string codec = "";
    [ObservableProperty] private double crf = 20;
    [ObservableProperty] private string preset = "medium";
    [ObservableProperty] private bool allowReencode = true;
    [ObservableProperty] private bool verifyOutput = true;
    [ObservableProperty] private bool deleteSource = true;

    public bool ChaptersAvailable => string.Equals(Container, "mkv", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// 是否允许修改参数。运行期间锁住：批次在开始时就已经确定了每个文件夹的输入与输出，
    /// 中途改参数只会让界面显示与正在跑的东西对不上。
    /// </summary>
    public bool InputsEnabled => !IsRunning;

    partial void OnContainerChanged(string value)
    {
        OnPropertyChanged(nameof(ChaptersAvailable));
        if (_loading || IsRunning) return;
        // 输出扩展名跟着容器走：已扫描的计划按旧扩展名算过成品名，必须重扫。
        if (_plan is not null) _ = ScanCoreAsync(showDialogs: false);
    }

    partial void OnVerifyOutputChanged(bool value)
    {
        if (!value && DeleteSource) DeleteSource = false;
    }

    #endregion

    #region 输入与扫描结果

    [ObservableProperty] private string parentFolder = "";
    [ObservableProperty] private bool scanning;
    [ObservableProperty] private string scanSummary = "";
    [ObservableProperty] private string scanError = "";

    /// <summary>扫描失败时补一句下一步动作，只报原因用户不知道该重扫还是换目录。</summary>
    public string ScanErrorText => ScanError.Length == 0
        ? ""
        : ScanError + "\n确认目录存在且有访问权限后，点「重新扫描」再试一次。";

    /// <summary>待合并的文件夹行（顺序即执行顺序）。</summary>
    public ObservableCollection<BatchFolderRowViewModel> Rows { get; } = new();

    /// <summary>被跳过的文件夹行（只用于说明原因，不参与执行）。</summary>
    public ObservableCollection<BatchFolderRowViewModel> SkippedRows { get; } = new();

    public bool HasRows => Rows.Count > 0;
    public bool HasSkipped => SkippedRows.Count > 0;
    public bool ShowEmptyState => Rows.Count == 0 && SkippedRows.Count == 0;

    public string FolderCountText
    {
        get
        {
            if (Rows.Count == 0 && SkippedRows.Count == 0) return "尚未扫描";
            return string.Format(CultureInfo.InvariantCulture, "{0} 个待合并 · {1} 个已跳过",
                Rows.Count, SkippedRows.Count);
        }
    }

    partial void OnParentFolderChanged(string value)
    {
        if (_loading) return;
        StartCommand.NotifyCanExecuteChanged();
        // 运行期间绝不作废旧计划：执行中的批次正是按这份计划在跑，
        // 清掉行集合会让逐行结果无处落脚，也会让「还剩几个」失去依据。
        if (IsRunning) return;
        // 换了父文件夹，旧的扫描结果立即作废：留着会让用户以为新目录也是这些文件。
        ClearPlan();
    }

    [RelayCommand]
    private async Task ChooseParentFolderAsync()
    {
        if (IsRunning) return;
        string? folder = await _ui.PickFolderAsync("选择父文件夹（其中每个子文件夹将各自合并为一个视频）");
        if (string.IsNullOrEmpty(folder)) return;
        ParentFolder = folder;
        await ScanCoreAsync(showDialogs: true);
    }

    /// <summary>扫描按钮：按钮本身不允许带参数（带参数会生成 AsyncRelayCommand&lt;bool&gt;，
    /// 界面传 null 时 CanExecute 恒为 false，按钮表现为「永远点不动」）。</summary>
    [RelayCommand(CanExecute = nameof(CanScan))]
    private Task ScanAsync() => ScanCoreAsync(showDialogs: true);

    private async Task ScanCoreAsync(bool showDialogs)
    {
        if (IsRunning) return;
        if (ParentFolder.Trim().Length == 0)
        {
            if (showDialogs) await _ui.ShowInfoAsync("请先选择父文件夹。");
            return;
        }

        CancelScan();
        var cts = new CancellationTokenSource();
        _scanSource = cts;
        Scanning = true;
        ScanError = "";
        try
        {
            BatchFolderPlan plan = await Task.Run(
                () => BatchFolderPlanner.Scan(ParentFolder, Container), cts.Token);
            if (cts.IsCancellationRequested) return;
            _ui.RunOnUiThread(() => ApplyPlan(plan, showDialogs));
        }
        catch (OperationCanceledException) { /* 连续切换父文件夹时的正常取消 */ }
        catch (DirectoryNotFoundException ex)
        {
            _ui.RunOnUiThread(() => { ScanError = ex.Message; ScanSummary = ""; });
        }
        catch (Exception ex)
        {
            _ui.RunOnUiThread(() =>
            {
                ScanError = "扫描失败：" + ex.Message;
                ScanSummary = "";
            });
        }
        finally
        {
            if (ReferenceEquals(_scanSource, cts))
            {
                _scanSource = null;
                cts.Dispose();
            }
            _ui.RunOnUiThread(() => Scanning = false);
        }
    }

    private bool CanScan() => !IsRunning && !Scanning;

    private void CancelScan()
    {
        CancellationTokenSource? previous = _scanSource;
        _scanSource = null;
        if (previous is null) return;
        try { previous.Cancel(); } catch (ObjectDisposedException) { /* 已释放 */ }
    }

    private void ApplyPlan(BatchFolderPlan plan, bool showDialogs)
    {
        _plan = plan;
        Rows.Clear();
        SkippedRows.Clear();

        for (int i = 0; i < plan.Folders.Count; i++)
            Rows.Add(new BatchFolderRowViewModel(plan.Folders[i], i));
        foreach (BatchFolderSkipped skipped in plan.Skipped)
        {
            string folderName = skipped.FolderName;
            var row = new BatchFolderRowViewModel(new BatchFolderItem
            {
                FolderPath = skipped.FolderPath,
                FolderName = folderName,
                OutputFileName = "",
            }, -1)
            { IsSkipped = true };
            row.StatusText = skipped.ReasonText;
            row.StatusTag = "skipped";
            SkippedRows.Add(row);
        }

        OnPropertyChanged(nameof(HasSkipped));
        OnPropertyChanged(nameof(ShowEmptyState));
        OnPropertyChanged(nameof(FolderCountText));

        // 父文件夹根目录下的散装视频不属于任何子文件夹，必须明说，否则用户会以为漏处理了。
        var notices = new List<string>();
        if (plan.RootVideoCount > 0)
            notices.Add(string.Format(CultureInfo.InvariantCulture,
                "父文件夹根目录下另有 {0} 个视频，它们不属于任何子文件夹，本次不处理。", plan.RootVideoCount));
        ScanSummary = plan.FolderCount > 0 ? plan.SummaryText : "没有找到可合并的子文件夹（每个子文件夹至少需要 2 个视频）。";
        if (notices.Count > 0) ScanSummary += " " + string.Join(" ", notices);

        ScanError = "";
        if (showDialogs && plan.FolderCount == 0)
            _ = _ui.ShowInfoAsync(ScanSummary + "\n\n当前仅处理所选文件夹的第一层子文件夹；更深层的视频不会被递归查找。");
    }

    private void ClearPlan()
    {
        _plan = null;
        Rows.Clear();
        SkippedRows.Clear();
        ScanSummary = "";
        ScanError = "";
        OnPropertyChanged(nameof(HasSkipped));
        OnPropertyChanged(nameof(ShowEmptyState));
        OnPropertyChanged(nameof(FolderCountText));
    }

    #endregion

    #region 执行

    [ObservableProperty] private bool isRunning;
    [ObservableProperty] private bool canCancel;
    [ObservableProperty] private double overallProgress;
    [ObservableProperty] private string stageText = "空闲";
    [ObservableProperty] private string progressDetail = "";
    [ObservableProperty] private int currentIndex;
    [ObservableProperty] private string resultText = "";
    [ObservableProperty] private bool hasResult;
    [ObservableProperty] private bool resultOk;

    /// <summary>结果标题：成功与失败用不同措辞，横幅本身才读得出结论。</summary>
    public string ResultTitle => ResultOk ? "批量合并完成" : "批量合并未完成";

    partial void OnIsRunningChanged(bool value)
    {
        OnPropertyChanged(nameof(InputsEnabled));
        StartCommand.NotifyCanExecuteChanged();
        ScanCommand.NotifyCanExecuteChanged();
        CancelCommand.NotifyCanExecuteChanged();
    }

    private bool CanStart()
        => !IsRunning && Rows.Count > 0 && !string.IsNullOrWhiteSpace(ParentFolder);

    [RelayCommand(CanExecute = nameof(CanStart))]
    private async Task StartAsync()
    {
        if (IsRunning) return;
        if (_plan is null || _plan.Folders.Count == 0)
        {
            await ScanCoreAsync(showDialogs: false);
            if (_plan is null || _plan.Folders.Count == 0)
            {
                await _ui.ShowInfoAsync("没有可合并的文件夹，请先选择父文件夹并扫描。");
                return;
            }
        }

        // 用第一个待处理的文件夹做一次真实参数校验：模板本身没有输入与输出路径，
        // 直接校验它只会得到「至少需要一个输入文件」这类与用户无关的假错误。
        VideoMergeOptions template = BuildOptionsTemplate();
        List<string> errors = BatchMergeRunner.BuildOptions(template, _plan.Folders[0]).Validate();
        if (errors.Count > 0)
        {
            await _ui.ShowErrorAsync("参数不完整：\n\n" + string.Join("\n", errors.Select(e => "· " + e)));
            return;
        }

        VideoMergeTask? task = await EnsureTaskAsync(CancellationToken.None);
        if (task is null)
        {
            await _ui.ShowErrorAsync("未找到 ffmpeg / ffprobe，请在「设置 → 媒体工具」中指定路径。");
            return;
        }

        int folderCount = _plan.Folders.Count;
        int videoCount = _plan.TotalVideos;
        string confirm = string.Format(CultureInfo.InvariantCulture,
            "将对 {0} 个文件夹逐一合并，共 {1} 个视频。\n\n" +
            "成品位置：{2}\n文件名：取自各子文件夹的名称（扩展名 {3}）\n\n",
            folderCount, videoCount, _plan.ParentRoot, BatchFolderPlanner.NormalizeExtension(Container));
        confirm += DeleteSource
            ? "合并并通过校验后，将删除该文件夹内的原始视频。此操作不可撤销。\n\n继续吗？"
            : "原始视频将全部保留。\n\n继续吗？";
        if (!await _ui.AskYesNoAsync(confirm)) return;

        foreach (BatchFolderRowViewModel row in Rows) row.Reset();

        IsRunning = true;
        _progressClosed = false;
        CanCancel = true;
        HasResult = false;
        ResultText = "";
        OverallProgress = 0;
        StageText = "准备中…";
        ProgressDetail = "";
        CurrentIndex = 0;

        _record = _tasks.Add(TaskKind.VideoMerge,
            string.Format(CultureInfo.InvariantCulture, "批量合并 · {0} 个文件夹", folderCount),
            string.Format(CultureInfo.InvariantCulture, "{0} 个文件夹 · {1} 个视频", folderCount, videoCount),
            _plan.ParentRoot);

        _runSource = new CancellationTokenSource();
        _runLinked = CancellationTokenSource.CreateLinkedTokenSource(
            _runSource.Token, _record.Cancellation.Token);

        try
        {
            _tasks.Update(_record, r =>
            {
                r.State = TaskState.Running;
                r.Stage = "准备中";
                r.Message = "批量合并";
            });

            var progress = new Progress<BatchMergeProgress>(OnProgress);
            BatchMergeResult result = await BatchMergeRunner.RunAsync(
                _plan, BuildOptionsTemplate(), task, progress, OnFolderCompleted, _runLinked.Token);

            ShowResult(result);
        }
        catch (OperationCanceledException)
        {
            StageText = "已取消";
            ResultText = "任务已取消，已完成的部分成品保留在原地。";
            HasResult = true;
            ResultOk = false;
            FinishRecord(TaskState.Cancelled, "已取消");
        }
        catch (Exception ex)
        {
            StageText = "失败";
            ResultText = "批量合并失败：" + ex.Message;
            HasResult = true;
            ResultOk = false;
            FinishRecord(TaskState.Failed, ResultText);
        }
        finally
        {
            IsRunning = false;
            CanCancel = false;
            _runLinked?.Dispose();
            _runLinked = null;
            _runSource?.Dispose();
            _runSource = null;
            _record = null;
        }
    }

    /// <summary>
    /// 拖放入口（父文件夹或若干视频所在目录）。
    ///
    /// 拖进来的若是一个文件夹，就把它当作父文件夹扫描；拖进来的若是文件，
    /// 取第一个文件所在的目录——用户的意图通常是「处理这一批素材」。
    /// </summary>
    public async Task AcceptDroppedAsync(IReadOnlyList<string> paths)
    {
        if (IsRunning) return;
        string? folder = paths.FirstOrDefault(Directory.Exists);
        if (folder is null)
        {
            string? first = paths.FirstOrDefault(File.Exists);
            if (first is not null)
            {
                try { folder = Path.GetDirectoryName(first); }
                catch { folder = null; }
            }
        }
        if (string.IsNullOrEmpty(folder))
        {
            await _ui.ShowInfoAsync("请拖入一个文件夹，或在「选择父文件夹」中指定位置。");
            return;
        }
        ParentFolder = folder;
        await ScanCoreAsync(showDialogs: true);
    }

    /// <summary>构造选项模板：所有文件夹共用同一套编码参数，只有输入与输出逐文件夹替换。</summary>
    private VideoMergeOptions BuildOptionsTemplate() => new()
    {
        Inputs = new List<string>(),
        OutputPath = "",
        Container = Container,
        AllowReencode = AllowReencode,
        VideoCodec = Codec,
        Crf = (int)Crf,
        Preset = Preset,
        // 同一批素材通常同源同分辨率；Contain 保证任何尺寸差异都不会被裁掉画面。
        Fit = FitMode.Contain,
        Audio = SubFusion.Core.Merge.AudioStrategy.Auto,
        AutoChapters = ChaptersAvailable,
        VerifyOutput = VerifyOutput,
        PartialReencode = true,
        AutoFallbackOnFailure = false,
        SalvageTruncatedInputs = true,
        // 删源必须先证明输出完好，因此强制与校验联动。
        DeleteSourceAfterVerify = DeleteSource && VerifyOutput,
    };

    private async Task<VideoMergeTask?> EnsureTaskAsync(CancellationToken cancellationToken)
    {
        if (_task is not null) return _task;
        try
        {
            _task = await VideoMergeTask.CreateAsync(_settings.FfmpegPath, _settings.FfprobePath,
                                                     cancellationToken);
            return _task;
        }
        catch (OperationCanceledException) { throw; }
        catch { return null; }
    }

    /// <summary>设置里的工具路径变化后需要重建任务（否则仍指向旧路径）。</summary>
    public void InvalidateTools()
    {
        _task = null;
    }

    private void OnFolderCompleted(BatchFolderResult result)
        => _ui.RunOnUiThread(() =>
        {
            BatchFolderRowViewModel? row = Rows.FirstOrDefault(
                r => string.Equals(r.FolderName, result.FolderName, StringComparison.Ordinal));
            if (row is null) return;
            if (result.Ok) row.MarkDone(result); else row.MarkFailed(result);
        });

    private void OnProgress(BatchMergeProgress progress)
    {
        if (_progressClosed) return;

        // 进度回调来自任意线程：统一投递到 UI 线程，并做一次简单节流。
        DateTime now = DateTime.UtcNow;
        if ((now - _lastProgressFlush).TotalMilliseconds < 80 && progress.Inner is not null &&
            progress.Inner.Stage is not (MergeStage.Completed or MergeStage.Failed))
            return;
        _lastProgressFlush = now;

        _ui.RunOnUiThread(() =>
        {
            if (_progressClosed) return;
            OverallProgress = Math.Clamp(progress.OverallPercent, 0, 100);
            CurrentIndex = progress.FolderIndex;
            StageText = string.Format(CultureInfo.InvariantCulture,
                "第 {0}/{1} 个文件夹", Math.Min(progress.FolderIndex + 1, progress.FolderCount),
                progress.FolderCount);

            MergeProgress? inner = progress.Inner;
            if (inner is null)
            {
                ProgressDetail = progress.FolderName;
            }
            else
            {
                ProgressDetail = string.IsNullOrEmpty(inner.Message)
                    ? progress.FolderName
                    : progress.FolderName + " · " + inner.Message;
                BatchFolderRowViewModel? row = Rows.Count > progress.FolderIndex
                    ? Rows[progress.FolderIndex]
                    : null;
                row?.MarkProcessing(DescribeStage(inner.Stage), inner.Message, inner.Percent);
            }
        });
    }

    private static string DescribeStage(MergeStage stage) => stage switch
    {
        MergeStage.Validating => "校验参数",
        MergeStage.Probing => "读取媒体信息",
        MergeStage.Planning => "生成合并方案",
        MergeStage.Merging => "合并中",
        MergeStage.WritingChapters => "写入章节",
        MergeStage.Verifying => "校验输出",
        MergeStage.Completed => "收尾",
        _ => "合并中",
    };

    private void ShowResult(BatchMergeResult result)
    {
        _progressClosed = true;
        HasResult = true;
        ResultOk = result.Error.Length == 0 && result.FailCount == 0;
        ResultText = result.SummaryText;
        if (result.FailCount > 0)
        {
            var failures = result.Folders.Where(f => !f.Ok).Take(10)
                .Select(f => "· " + f.FolderName + "：" + f.Error);
            ResultText += "\n" + string.Join("\n", failures);
        }
        StageText = result.Cancelled ? "已取消" : (ResultOk ? "已完成" : "完成（有失败）");
        ProgressDetail = "";
        if (!result.Cancelled) OverallProgress = 100;

        FinishRecord(
            result.Cancelled ? TaskState.Cancelled : (ResultOk ? TaskState.Completed : TaskState.Failed),
            result.SummaryText);
    }

    private void FinishRecord(TaskState state, string message)
    {
        if (_record is null) return;
        if (_record.State is TaskState.Completed or TaskState.Failed or TaskState.Cancelled) return;
        TaskRecord record = _record;
        _tasks.Finish(record, state, message);
    }

    [RelayCommand(CanExecute = nameof(CanCancelRun))]
    private void Cancel()
    {
        if (!IsRunning) return;
        if (_record is not null)
        {
            try { _record.Cancellation.Cancel(); } catch (ObjectDisposedException) { /* 刚好收尾 */ }
            _tasks.Finish(_record, TaskState.Cancelled, "已取消");
        }
        try { _runSource?.Cancel(); } catch (ObjectDisposedException) { /* 刚好收尾 */ }
        _progressClosed = true;
        StageText = "正在取消…";
        ProgressDetail = "正在等待当前文件夹安全退出…";
        CanCancel = false;
    }

    private bool CanCancelRun() => IsRunning;

    [RelayCommand]
    private void OpenOutputFolder()
    {
        string dir = _plan?.ParentRoot ?? ParentFolder;
        if (dir.Length > 0 && Directory.Exists(dir)) _ui.OpenFolder(dir);
        else _ = _ui.ShowInfoAsync("输出位置尚不存在。");
    }

    [RelayCommand]
    private void ClearAll()
    {
        if (IsRunning) return;
        foreach (BatchFolderRowViewModel row in Rows) row.Reset();
    }

    #endregion

    #region 初始化与设置同步

    public void Initialize()
    {
        _loading = true;
        Container = _settings.BatchContainer;
        Codec = _settings.BatchCodec;
        Crf = _settings.BatchCrf;
        Preset = _settings.BatchPreset;
        AllowReencode = _settings.BatchAllowReencode;
        VerifyOutput = _settings.BatchVerify;
        DeleteSource = _settings.BatchDeleteSource && VerifyOutput;
        _loading = false;
        OnPropertyChanged(nameof(ChaptersAvailable));
    }

    public void ApplyToSettings()
    {
        _settings.BatchContainer = Container;
        _settings.BatchCodec = Codec;
        _settings.BatchCrf = Crf;
        _settings.BatchPreset = Preset;
        _settings.BatchAllowReencode = AllowReencode;
        _settings.BatchVerify = VerifyOutput;
        _settings.BatchDeleteSource = DeleteSource;
    }

    /// <summary>页面离开时取消在飞的扫描。扫描是只读的，取消不会留下任何痕迹。</summary>
    public void ShutdownScan() => CancelScan();

    /// <summary>页面离开或窗口关闭时调用：取消扫描与运行。</summary>
    public void Shutdown()
    {
        CancelScan();
        if (_record is not null)
            try { _record.Cancellation.Cancel(); } catch (ObjectDisposedException) { /* 忽略 */ }
        try { _runSource?.Cancel(); } catch (ObjectDisposedException) { /* 忽略 */ }
        _task = null;
    }

    #endregion
}
