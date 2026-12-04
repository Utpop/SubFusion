using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using SubFusion.Core.Matching;

namespace SubFusion.App.ViewModels;

/// <summary>
/// 「疑似匹配」列表的一行：引擎认为这份字幕很可能属于某个视频，但证据还不足以自动挂载。
///
/// 为什么不自动挂：错挂会被合并进成品，代价远高于漏挂。这类结果交给用户点一下确认，
/// 既保住了自动挂载的精确率，也不会把「其实是对的」直接丢进未匹配。
///
/// 命令挂在行对象上而不是页面 ViewModel 上：WinUI 的 <c>x:Bind</c> 在 DataTemplate 里
/// 只认当前数据项，绑不到页面的命令，写在行上才能直接绑定。
/// </summary>
public sealed class SuggestionRowViewModel
{
    public SuggestionRowViewModel(SubtitleAssignment assignment,
                                  Action<SuggestionRowViewModel>? accept = null,
                                  Action<SuggestionRowViewModel>? ignore = null)
    {
        Assignment = assignment;
        SubtitlePath = assignment.Subtitle;
        VideoPath = assignment.Video;
        SubtitleName = Path.GetFileName(assignment.Subtitle);
        VideoName = Path.GetFileName(assignment.Video);
        Summary = assignment.Evidence.Summary;
        ScoreText = assignment.Score.ToString(System.Globalization.CultureInfo.InvariantCulture);

        AcceptCommand = new RelayCommand(() => accept?.Invoke(this));
        IgnoreCommand = new RelayCommand(() => ignore?.Invoke(this));
    }

    public SubtitleAssignment Assignment { get; }

    public string SubtitlePath { get; }
    public string VideoPath { get; }
    public string SubtitleName { get; }
    public string VideoName { get; }
    public string Summary { get; }
    public string ScoreText { get; }

    public IRelayCommand AcceptCommand { get; }
    public IRelayCommand IgnoreCommand { get; }

    public string Tooltip => $"{SubtitlePath}\n→ {VideoPath}\n{Summary}";
}
