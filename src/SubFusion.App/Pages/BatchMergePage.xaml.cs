using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using SubFusion.App.Services;
using SubFusion.App.ViewModels;

namespace SubFusion.App.Pages;

/// <summary>
/// 批量合并页。Code-behind 只做生命周期收尾与拖放路由；
/// 扫描规则、逐文件夹执行、进度折算全部在 ViewModel 与 Core 中，页面只展示。
/// </summary>
public sealed partial class BatchMergePage : Page
{
    public BatchMergeViewModel ViewModel { get; }

    public BatchMergePage()
    {
        ViewModel = App.Shell?.BatchMerge ?? throw new InvalidOperationException("外壳尚未初始化");
        InitializeComponent();
        Unloaded += OnUnloaded;
    }

    /// <summary>页面离开时取消在飞的扫描：扫描是只读的，取消不留任何痕迹。</summary>
    private void OnUnloaded(object sender, RoutedEventArgs e) => ViewModel.ShutdownScan();
}
