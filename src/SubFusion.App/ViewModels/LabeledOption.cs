namespace SubFusion.App.ViewModels;

/// <summary>
/// 下拉框的「值 + 中文标签」二元组。
///
/// 存在的理由：ComboBox 直接绑 <c>string[]</c> 时，界面显示的就是那个原始值。
/// 编码 token（speed / balanced / quality）和裸数字（2160 / 60）就是这样漏到界面上的，
/// 在中文界面里既看不懂也没有单位。用 Value 保住回写类型，用 Label 负责显示。
///</summary>
public sealed class LabeledOption
{
    public LabeledOption(string value, string label)
    {
        Value = value;
        Label = label;
    }

    /// <summary>落盘/回写用的原始值。</summary>
    public string Value { get; }

    /// <summary>界面显示文本。</summary>
    public string Label { get; }

    public override string ToString() => Label;
}
