using System.Windows;

namespace WpfAsyncWrongDemo;

public partial class MainWindow : Window
{
    public MainWindow()
    {
        InitializeComponent();
    }

    // 一个典型的异步方法：内部有 await，默认会捕获当前的 SynchronizationContext（UI 线程的上下文）。
    // 这正是后面几个错误写法会死锁的根源。
    private async Task<string> GetDataAsync()
    {
        // await 默认捕获 UI 线程的 SynchronizationContext，
        // Delay 完成后，await 之后的代码需要"回到 UI 线程"才能继续执行。
        await Task.Delay(1000);
        return "Data from server";
    }

    // ============================================================
    // 错误用法 1：在 UI 线程上用 .Result
    // ============================================================
    // 死锁过程：
    //   1) UI 线程调用 GetDataAsync()，方法执行到 await Task.Delay，记录下"要回到 UI 线程继续"。
    //   2) 控制权返回到本方法，紧接着 .Result 把 UI 线程阻塞，死等任务完成。
    //   3) 1 秒后 Delay 完成，await 之后的 return 想回到 UI 线程执行——但 UI 线程正被 .Result 阻塞。
    //   4) 互相等待 → 死锁，界面永久卡死。
    private void OnWrongResult(object sender, RoutedEventArgs e)
    {
        AppendLine("[错误1] 调用 GetDataAsync().Result ...（界面即将卡死）");
        string data = GetDataAsync().Result; // ❌ 死锁
        AppendLine(data); // 永远执行不到
    }

    // ============================================================
    // 错误用法 2：在 UI 线程上用 .Wait()
    // ============================================================
    // 与 .Result 完全一样的死锁原因，只是换了个写法。
    private void OnWrongWait(object sender, RoutedEventArgs e)
    {
        AppendLine("[错误2] 调用 GetDataAsync().Wait() ...（界面即将卡死）");
        GetDataAsync().Wait(); // ❌ 死锁
        AppendLine("完成"); // 永远执行不到
    }

    // ============================================================
    // 错误用法 3：在 UI 线程上用 .GetAwaiter().GetResult()
    // ============================================================
    // 同样死锁。它只是把 AggregateException 解包成原始异常，对死锁问题没有任何帮助。
    // （线程池线程上用这个会死锁；它只是把 AggregateException 解包成原始异常而已。）
    private void OnWrongGetAwaiter(object sender, RoutedEventArgs e)
    {
        AppendLine("[错误3] 调用 GetDataAsync().GetAwaiter().GetResult() ...（界面即将卡死）");
        string data = GetDataAsync().GetAwaiter().GetResult(); // ❌ 死锁
        AppendLine(data); // 永远执行不到
    }

    // ============================================================
    // 正确写法：一路 async/await，让方法"链式"地异步下去
    // ============================================================
    private async void OnCorrectAwait(object sender, RoutedEventArgs e)
    {
        // 事件处理器允许 async void，这是 async void 唯一推荐的用法。
        AppendLine("[正确] 等待 GetDataAsync() ...");
        string data = await GetDataAsync(); // ✅ UI 线程在等待期间不会被阻塞
        AppendLine(data);
        AppendLine("完成");
    }

    private void AppendLine(string text)
    {
        Output.AppendText(text + Environment.NewLine);
        Output.ScrollToEnd();
    }
}
