using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.ApplicationModel.DataTransfer;
using SubFusion.App.Services;
using SubFusion.App.ViewModels;

namespace SubFusion.App.Pages;

/// <summary>
/// 视频裁剪页。Code-behind 只做三件事：
/// 拖放接入、把拖动结果同步给 ViewModel、把 ViewModel 的区间同步回拖动条。
/// 切点吸附、旋转策略、音画同步校验全部由 Core 决定，这里只展示。
/// </summary>
public sealed partial class TrimPage : Page
{
    public VideoTrimViewModel ViewModel { get; }

    /// <summary>
    /// 正在由代码回写输入框。
    /// 防止「拖动 → 写输入框 → TextChanged → 又写拖动条 → 又触发拖动」的回环。
    /// </summary>
    private bool _syncing;

    public TrimPage()
    {
        ViewModel = App.Shell?.Trim ?? throw new InvalidOperationException("外壳尚未初始化");
        InitializeComponent();
        Loaded += OnLoaded;

        Timeline.RangeChanged += OnRangeChanged;
        Timeline.RangeCommitted += OnRangeCommitted;
        // ViewModel 是单例而页面会被重建：订阅必须在 Loaded 里做、Unloaded 里退订。
        // 只在构造里订阅、只在 Unloaded 退订的话，第二次进入本页就再也不会同步区间，
        // 拖动条会永远停在旧位置。
        Loaded += OnSubscribe;
    }

    private void OnSubscribe(object sender, RoutedEventArgs e)
    {
        ViewModel.PropertyChanged -= OnViewModelPropertyChanged;
        ViewModel.PropertyChanged += OnViewModelPropertyChanged;
        SyncTimelineFromViewModel();
    }

    private void OnLoaded(object sender, RoutedEventArgs e) => SyncTimelineFromViewModel();

    private void OnUnloaded(object sender, RoutedEventArgs e)
        => ViewModel.PropertyChanged -= OnViewModelPropertyChanged;

    /// <summary>
    /// 输入框或文件变化后，把区间回写到拖动条。
    /// 输入框里可能是半截内容（例如正在输入 "00:00:1"），解析失败时不覆盖拖动条，
    /// 否则用户每敲一个字拖动条都会跳。
    /// </summary>
    private void OnViewModelPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(VideoTrimViewModel.StartInput) or nameof(VideoTrimViewModel.EndInput))
            SyncTimelineFromViewModel();
        else if (e.PropertyName is nameof(VideoTrimViewModel.KeyframeTimes) or
                                    nameof(VideoTrimViewModel.SourceDuration) or
                                    nameof(VideoTrimViewModel.SnapToKeyframes))
            SyncTimelineFromViewModel();
    }

    private void SyncTimelineFromViewModel()
    {
        if (_syncing) return;
        double duration = ViewModel.SourceDuration;
        if (duration <= 0)
        {
            Timeline.SetRange(0, 0);
            return;
        }

        Timeline.SnapEnabled = ViewModel.SnapToKeyframes;
        Timeline.Configure(duration, ViewModel.KeyframeTimes);

        if (ViewModel.TryGetRange(out double start, out double end) && end > start)
            Timeline.SetRange(start, end);
        else
            Timeline.SetRange(0, duration);
    }

    /// <summary>拖动中：连续回写输入框，预计结果与吸附说明因此实时更新。</summary>
    private void OnRangeChanged(object? sender, (double Start, double End) e)
    {
        if (_syncing) return;
        _syncing = true;
        try { ViewModel.ApplyRangeFromTimeline(e.Start, e.End); }
        finally { _syncing = false; }
    }

    /// <summary>松手：再同步一次，确保最终值（含吸附）与输入框完全一致。</summary>
    private void OnRangeCommitted(object? sender, (double Start, double End) e)
    {
        _syncing = true;
        try { ViewModel.ApplyRangeFromTimeline(e.Start, e.End); }
        finally { _syncing = false; }
    }

    /// <summary>手输时间后立刻把拖动条挪到对应位置（输入合法时）。</summary>
    private void TimeInput_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_syncing) return;
        double duration = ViewModel.SourceDuration;
        if (duration <= 0) return;
        if (!ViewModel.TryGetRange(out double start, out double end) || end <= start) return;

        _syncing = true;
        try { Timeline.SetRange(start, end); }
        finally { _syncing = false; }
    }

    private void SelectAll_Click(object sender, RoutedEventArgs e)
    {
        ViewModel.SelectAllRange();
        SyncTimelineFromViewModel();
    }

    /// <summary>
    /// 页面级拖放要排除输入控件。
    ///
    /// 根 Grid 上挂拖放会覆盖右栏所有 TextBox / ComboBox：用户想把一个文件路径拖进
    /// 「输出目录」输入框时，事件先被页面接走，结果是当前素材被替换、已选区间全部丢失。
    /// 指针落在文本输入控件上时直接放弃，把操作还给控件本身。
    /// </summary>
    private void Page_DragOver(object sender, DragEventArgs e)
    {
        if (IsPointOverTextInput(e.OriginalSource))
        {
            e.AcceptedOperation = DataPackageOperation.None;
            e.Handled = true;
            return;
        }
        e.AcceptedOperation = e.DataView.Contains(StandardDataFormats.StorageItems)
            ? DataPackageOperation.Copy
            : DataPackageOperation.None;
        e.Handled = true;
    }

    /// <summary>事件源（或其祖先）是不是一个接受文本的输入控件。</summary>
    internal static bool IsPointOverTextInput(object? source)
    {
        DependencyObject? node = source as DependencyObject;
        while (node is not null)
        {
            if (node is TextBox or RichEditBox or PasswordBox or NumberBox or ComboBox) return true;
            node = Microsoft.UI.Xaml.Media.VisualTreeHelper.GetParent(node);
        }
        return false;
    }

    private void Page_Drop(object sender, DragEventArgs e)
    {
        if (IsPointOverTextInput(e.OriginalSource)) return;
        CrashGuard.FireAndForget(() => DropAsync(e), "TrimPage_Drop");
    }

    private async Task DropAsync(DragEventArgs e)
    {
        if (!e.DataView.Contains(StandardDataFormats.StorageItems)) return;
        try
        {
            IReadOnlyList<Windows.Storage.IStorageItem> items = await e.DataView.GetStorageItemsAsync();
            List<string> paths = items.Select(i => i.Path ?? "").Where(p => p.Length > 0).ToList();
            if (paths.Count == 0) return;
            e.Handled = true;
            ViewModel.AcceptDroppedFile(paths);
        }
        catch { /* 拖放数据异常时静默忽略，按钮选择仍可用 */ }
    }
}
