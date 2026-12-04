namespace SubFusion.App.ViewModels;

/// <summary>
/// 数值型下拉选项：Value 参与计算与落盘，Label 负责显示。
/// 裸数字掉到界面上的问题（2160 不知道是 4K、60 不知道是帧率）就靠它解决。
///</summary>
public sealed class LabeledNumberOption
{
    public LabeledNumberOption(double value, string label)
    {
        Value = value;
        Label = label;
    }

    public double Value { get; }
    public string Label { get; }

    public override string ToString() => Label;
}
