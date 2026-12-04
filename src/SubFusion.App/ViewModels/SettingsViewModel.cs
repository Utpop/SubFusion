using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using SubFusion.App.Services;

namespace SubFusion.App.ViewModels;

/// <summary>
/// 设置页。只负责「真正的全局项」：主题、外部工具路径、配置文件位置与恢复出厂值。
///
/// 这里刻意<不>再暴露各功能页的参数（编码、CRF、输出目录、字幕开关等）。
/// 那些值由各自页面的 ViewModel 持有并在退出时经 ApplyToSettings 落盘；
/// 设置页再放一份 UI 就会出现「同一个值两个入口」，改一边另一边不同步，
/// 用户看到的效果和自己改的地方对不上。功能相关的参数只在其所在页面调整。
/// </summary>
public sealed partial class SettingsViewModel : ObservableObject
{
    private readonly AppSettings _settings;
    private readonly IUiServices _ui;

    public SettingsViewModel(AppSettings settings, IUiServices ui)
    {
        _settings = settings;
        _ui = ui;
    }

    /// <summary>主题变化后触发；外壳据此应用主题。</summary>
    public event EventHandler? Changed;

    /// <summary>媒体工具路径变化时触发；外壳据此重新定位 ffmpeg/ffprobe。</summary>
    public event EventHandler? ToolsChanged;

    /// <summary>
    /// 用户点了「恢复出厂默认值」后触发。与 <see cref="Changed"/> 分开：
    /// 普通的全局改动（例如切主题）不应该把各页面上的临时调整回滚成默认值。
    /// </summary>
    public event EventHandler? DefaultsReset;

    public string ConfigPath => _settings.ConfigPath;

    #region 外观

    public string Theme
    {
        get => _settings.Theme;
        set
        {
            if (_settings.Theme == value) return;
            _settings.Theme = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(IsSystemTheme));
            OnPropertyChanged(nameof(IsLightTheme));
            OnPropertyChanged(nameof(IsDarkTheme));
            SaveAndNotify();
        }
    }

    /// <summary>三选一主题的单选按钮绑定（互斥逻辑集中在这里，XAML 里不做判断）。</summary>
    public bool IsSystemTheme
    {
        get => _settings.Theme == "system";
        set { if (value) Theme = "system"; }
    }

    public bool IsLightTheme
    {
        get => _settings.Theme == "light";
        set { if (value) Theme = "light"; }
    }

    public bool IsDarkTheme
    {
        get => _settings.Theme == "dark";
        set { if (value) Theme = "dark"; }
    }

    #endregion

    #region 外部工具

    public string FfmpegPath
    {
        get => _settings.FfmpegPath;
        set
        {
            if (_settings.FfmpegPath == value) return;
            _settings.FfmpegPath = value;
            OnPropertyChanged();
            SaveAndNotify();
            ToolsChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    public string FfprobePath
    {
        get => _settings.FfprobePath;
        set
        {
            if (_settings.FfprobePath == value) return;
            _settings.FfprobePath = value;
            OnPropertyChanged();
            SaveAndNotify();
            ToolsChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    [ObservableProperty] private string toolStatusText = "尚未检测";
    [ObservableProperty] private bool toolReady;
    [ObservableProperty] private string capabilityText = "";
    [ObservableProperty] private bool detecting;

    public void ApplyToolStatus(string text, bool ready, string capabilities)
    {
        ToolStatusText = text;
        ToolReady = ready;
        CapabilityText = capabilities;
    }

    #endregion

    private void SaveAndNotify()
    {
        _settings.Save();
        Changed?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>主题等值被外部改动后刷新绑定。</summary>
    public void Reload() => OnPropertyChanged(string.Empty);

    [RelayCommand]
    private async Task PickFfmpegAsync()
    {
        string? path = await _ui.PickExecutableAsync("选择 ffmpeg.exe",
            FfmpegPath.Length > 0 ? (Path.GetDirectoryName(FfmpegPath) ?? "C:/") : "C:/");
        if (string.IsNullOrEmpty(path)) return;
        FfmpegPath = path;
        string dir = Path.GetDirectoryName(path) ?? "";
        string guess = Path.Combine(dir, "ffprobe.exe");
        if (File.Exists(guess)) FfprobePath = guess;
    }

    [RelayCommand]
    private async Task PickFfprobeAsync()
    {
        string? path = await _ui.PickExecutableAsync("选择 ffprobe.exe",
            FfprobePath.Length > 0 ? (Path.GetDirectoryName(FfprobePath) ?? "C:/") : "C:/");
        if (!string.IsNullOrEmpty(path)) FfprobePath = path;
    }

    [RelayCommand]
    private void Recheck()
    {
        // 实际检测由外壳执行；这里只标记"检测中"，外壳完成后回写状态。
        Detecting = true;
        ToolsChanged?.Invoke(this, EventArgs.Empty);
    }

    [RelayCommand]
    private void OpenConfigFolder()
    {
        string? folder = Path.GetDirectoryName(ConfigPath);
        if (!string.IsNullOrEmpty(folder) && Directory.Exists(folder)) _ui.OpenFolder(folder);
        else _ui.ShowInfoAsync("配置目录还不存在。");
    }

    /// <summary>
    /// 恢复出厂默认值。参数本身属于各功能页，这里只把配置对象重置回默认，
    /// 再让外壳通知各页面重新读一遍——设置页不再持有这些字段。
    /// </summary>
    [RelayCommand]
    private async Task ResetDefaultsAsync()
    {
        bool yes = await _ui.AskYesNoAsync(
            "把所有页面的参数恢复为出厂默认值？\n\n" +
            "媒体工具路径与主题设置会保留。配置文件中的其它字段不会被删除。");
        if (!yes) return;

        _settings.ResetToDefaults();
        _settings.Save();
        Reload();
        DefaultsReset?.Invoke(this, EventArgs.Empty);
    }
}
