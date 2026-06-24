using System.Windows;

namespace WpfAsyncWrongDemo;

/// <summary>
/// 演示"单实例窗口"的子窗口。通过静态计数直观看出是不是同一个实例。
/// </summary>
public partial class ChildWindow : Window
{
    // 全局实例计数:直观看出"是不是同一个实例"。
    //   错误写法(每次 new)→ 计数递增:#1 #2 #3 …
    //   正确写法(单例)   → 始终同一个实例,计数不再变
    private static int s_instanceCount = 0;

    // 本实例被打开/激活的次数
    private int _activateCount = 0;

    public ChildWindow()
    {
        InitializeComponent();
        s_instanceCount++;
        InstanceText.Text = $"实例 #{s_instanceCount}";
        MarkOpened();
    }

    /// <summary>每次被 Show / Activate 时调用,刷新"本实例被打开/激活的次数"。</summary>
    public void MarkOpened()
    {
        _activateCount++;
        StatusText.Text = $"本实例被打开/激活 {_activateCount} 次";
    }

    // 隐藏而非关闭:不触发 Closed,可被再次 Show()。
    // (对照:若是单例字段写法,关闭会触发 Closed → 字段被置 null → 下次重新 new。)
    private void OnHide(object sender, RoutedEventArgs e) => Hide();
}
