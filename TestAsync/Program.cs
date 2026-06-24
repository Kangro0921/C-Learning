using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace TestAsync
{
    /// <summary>
    /// C# 异步常见错误写法演示集合(共 10 个坑)。
    /// 每个 Demo 都给出 ❌ 错误写法 与 ✅ 正确写法 的对比。
    ///
    /// 运行:在 TestAsync 目录下编译运行,F5 或 dotent/msbuild 后执行 TestAsync.exe。
    /// </summary>
    public class Program
    {
        // ============================================================
        // 危险演示开关
        // 这些 Demo 会触发【进程崩溃】或【死锁挂起】,默认关闭以保证程序能跑完。
        // 想亲自体验“坑”,把这里改成 true 再运行(注意:程序会崩/卡死)。
        // ============================================================
        private static bool RUN_DANGEROUS = false;

        public static void Main(string[] args)
        {
            Run("1. async void 的滥用(异常抓不到,崩进程)",        Demo1_AsyncVoid);
            Run("2. async 方法里根本没有 await",                   Demo2_AsyncWithoutAwait);
            Run("3. .Result / .Wait() 阻塞异步(async over sync 死锁)", Demo3_BlockingOnAsyncResult);
            Run("4. 多余的 await 包装",                            Demo4_UnnecessaryAwait);
            Run("5. 库代码里用 Task.Run 包裹 CPU 工作",            Demo5_TaskRunInLibrary);
            Run("6. Fire-and-forget:不 await,异常被吞",           Demo6_FireAndForget);
            Run("7. Thread.Sleep vs Task.Delay",                   Demo7_ThreadSleepVsDelay);
            Run("8. Task.Factory.StartNew 当 Task.Run",            Demo8_TaskFactoryStartNew);
            Run("9. 多个独立任务串行 await(应并行)",             Demo9_SequentialAwaitVsWhenAll);
            Run("10. ConfigureAwait 的用法",                       Demo10_ConfigureAwait);

            Console.WriteLine();
            Console.WriteLine("==================== 全部演示完成 ====================");
            Console.WriteLine("按任意键退出...");
            if (!Console.IsInputRedirected) Console.ReadKey();
        }

        // 统一运行一个 async Demo,捕获其异常,避免一个 Demo 出错影响后续。
        private static void Run(string title, Func<Task> demo)
        {
            PrintHeader(title);
            try
            {
                // 控制台顶层无 SynchronizationContext,用 GetAwaiter().GetResult() 阻塞是安全的。
                demo().GetAwaiter().GetResult();
            }
            catch (Exception ex)
            {
                Console.WriteLine($"  [Demo 抛出异常] {ex.GetType().Name}: {ex.Message}");
            }
        }

        private static void PrintHeader(string title)
        {
            Console.WriteLine();
            Console.WriteLine(new string('=', 64));
            Console.WriteLine($"  {title}");
            Console.WriteLine(new string('=', 64));
        }

        // ================================================================
        // Demo 1:async void 的滥用
        // ================================================================
        // ❌ 错误:async void,异常无法被调用方 await 捕获,
        //          异常会直接导致【进程崩溃】(进入 AppDomain.UnhandledException)。
        public static async void DoSomethingWrong()
        {
            await Task.Delay(50);
            throw new InvalidOperationException("async void 抛出的异常,谁也抓不到!→ 崩进程");
        }

        // ✅ 正确:返回 Task,调用方可以 try/catch。
        public static async Task DoSomethingRightAsync()
        {
            await Task.Delay(50);
            throw new InvalidOperationException("这个异常可以被调用方正常捕获");
        }

        private static async Task Demo1_AsyncVoid()
        {
            // 正确版本:异常能被捕获
            try
            {
                await DoSomethingRightAsync();
            }
            catch (InvalidOperationException ex)
            {
                Console.WriteLine($"  [正确版 Task] 成功捕获异常:{ex.Message}");
            }

            // 唯一允许 async void 的场景:事件处理程序(签名必须是 void)。
            Console.WriteLine("  规则:async void 基本只用于事件处理程序,且内部必须 try/catch 兜底。");

            if (RUN_DANGEROUS)
            {
                Console.WriteLine("  [危险] 接下来调用 async void 版本,异常将使进程崩溃...");
                AppDomain.CurrentDomain.UnhandledException += (s, e) =>
                {
                    var ex = e.ExceptionObject as Exception;
                    Console.WriteLine($"  [未处理异常] {ex?.Message}  → 进程即将终止 (IsTerminating={e.IsTerminating})");
                };
                DoSomethingWrong(); // 体验崩溃
                await Task.Delay(200); // 等异常抛出
            }
            else
            {
                Console.WriteLine("  [跳过危险演示] 把 RUN_DANGEROUS 改成 true 可体验 async void 崩溃进程。");
            }
        }

        // ================================================================
        // Demo 2:async 方法里根本没有 await
        // ================================================================
        // ❌ 错误:有 async 却没有 await → 编译器警告 CS1998,白白生成一个状态机。
#pragma warning disable CS1998
        public static async Task<string> GetValueWrongAsync()
        {
            return "hello";
        }
#pragma warning restore CS1998

        // ✅ 正确:去掉 async,直接返回已完成的 Task,零开销。
        public static Task<string> GetValueRightAsync() => Task.FromResult("hello");

        private static async Task Demo2_AsyncWithoutAwait()
        {
            string v1 = await GetValueWrongAsync();
            string v2 = await GetValueRightAsync();
            Console.WriteLine($"  [错误版] 结果 = \"{v1}\"   (编译器警告 CS1998,多一个状态机)");
            Console.WriteLine($"  [正确版] 结果 = \"{v2}\"   (Task.FromResult,零开销)");
        }

        // ================================================================
        // Demo 3:.Result / .Wait() 阻塞异步 → 经典死锁 (async over sync)
        // ================================================================
        private static async Task<int> FetchAsync()
        {
            await Task.Delay(100); // 模拟 IO
            return 42;
        }

        private static async Task Demo3_BlockingOnAsyncResult()
        {
            // ❌ 错误:在异步上下文里用 .Result / .Wait() 阻塞。
            //   在 WPF / WinForms / ASP.NET (classic) 中会【死锁】:
            //     UI 线程被 .Result 卡住 → FetchAsync 里 await 之后的代码
            //     想回到那个被卡住的 UI 线程 → 永远等不到 → 死锁。
            //   ⚠️ 注意:控制台程序默认【没有】SynchronizationContext,
            //      所以这里“侥幸”能拿到结果、不会死锁——但这绝不代表它是安全的,
            //      把同样代码搬到 UI / 旧版 ASP.NET 就会立刻卡死。
            int result = FetchAsync().Result; // ⚠️ 错误写法
            Console.WriteLine($"  [错误版] .Result = {result}  (控制台侥幸不死锁,UI/ASP.NET 里会死锁!)");

            // ✅ 正确做法:async 到底(强烈推荐)。
            int r1 = await FetchAsync();
            Console.WriteLine($"  [正确版] await = {r1}");

            Console.WriteLine("  当前 SynchronizationContext = "
                + (SynchronizationContext.Current?.GetType().Name ?? "null")
                + "  (控制台默认为 null,所以 .Result 侥幸能跑)");
            Console.WriteLine("  → 想亲眼看到死锁,请运行 WpfAsyncWrongDemo(WPF 有真实 UI 线程)。");
        }

        // ================================================================
        // Demo 4:多余的 await 包装
        // ================================================================
        private static Task<string> InnerAsync() => Task.FromResult("data");

        // ❌ 错误:return await 一个直接拿到的 Task,多一个无意义的状态机。
        private static async Task<string> WrapWrongAsync()
        {
            return await InnerAsync(); // 若不需要 try/catch,这个 await 是多余的
        }

        // ✅ 正确:直接透传 Task。
        private static Task<string> WrapRightAsync() => InnerAsync();

        private static async Task Demo4_UnnecessaryAwait()
        {
            Console.WriteLine($"  [错误版] {await WrapWrongAsync()}   (return await 多一个状态机)");
            Console.WriteLine($"  [正确版] {await WrapRightAsync()}   (直接透传 InnerAsync)");
            Console.WriteLine("  注:若方法内部需要 try/catch 处理 InnerAsync 的结果,则仍需 await。");
        }

        // ================================================================
        // Demo 5:库代码里用 Task.Run 包裹 CPU 工作
        // ================================================================
        private static int HeavyCompute()
        {
            long x = 0;
            for (int i = 0; i < 10_000_000; i++) x += i;
            return (int)(x % 1000);
        }

        // ❌ 错误:库内部用 Task.Run 包裹 CPU 工作——替调用方决定了线程使用方式,
        //          若调用方本来就是后台线程,这是白白浪费线程池。
        private static Task<int> ComputeWrongAsync() => Task.Run(() => HeavyCompute());

        // ✅ 正确:库暴露【同步】方法,由调用方决定是否切线程。
        private static int Compute() => HeavyCompute();
        // 调用方:UI 线程想不卡,自己包:
        //   int r = await Task.Run(() => Compute());

        private static async Task Demo5_TaskRunInLibrary()
        {
            int r = await ComputeWrongAsync();
            Console.WriteLine($"  [错误版] 库内 Task.Run(() => HeavyCompute()) = {r}  (库不该替调用方切线程)");
            Console.WriteLine($"  [正确版] 库只提供 Compute();调用方按需 var r = await Task.Run(() => Compute())");
        }

        // ================================================================
        // Demo 6:Fire-and-forget(不 await,异常被吞)
        // ================================================================
        private static async Task WriteLogAsync()
        {
            await Task.Delay(20);
            throw new InvalidOperationException("写日志失败(这个异常会被静默吞掉)");
        }

        private static async Task Demo6_FireAndForget()
        {
            // ❌ 错误:丢弃 Task,既不 await 也不处理异常。
            //   异常进入“未观察的 task 异常”,.NET 4.7 默认不崩进程,但【被静默吞掉】,极难排查。
            _ = WriteLogAsync(); // ⚠️ 丢弃

            // ✅ 正确:至少要【观察】它,记录异常;或返回 Task 让上层 await。
            _ = WriteLogAsync().ContinueWith(t =>
            {
                if (t.IsFaulted)
                    Console.WriteLine($"  [正确版] 捕获并记录:{t.Exception?.InnerException?.Message}");
            }, TaskContinuationOptions.OnlyOnFaulted);

            await Task.Delay(100); // 等一下让 ContinueWith 回调有机会执行
            Console.WriteLine("  原则:绝不要“丢掉”一个 Task;要么 await,要么显式处理它的异常。");
        }

        // ================================================================
        // Demo 7:Thread.Sleep vs Task.Delay
        // ================================================================
        private static async Task Demo7_ThreadSleepVsDelay()
        {
            var sw = Stopwatch.StartNew();
            Thread.Sleep(300); // ❌ 阻塞当前线程 300ms,线程干等
            sw.Stop();
            Console.WriteLine($"  [错误版] Thread.Sleep(300) 阻塞线程,耗时 {sw.ElapsedMilliseconds}ms");

            sw.Restart();
            await Task.Delay(300); // ✅ 不阻塞线程,线程被释放回线程池
            sw.Stop();
            Console.WriteLine($"  [正确版] await Task.Delay(300) 释放线程,耗时 {sw.ElapsedMilliseconds}ms");

            Console.WriteLine("  规则:异步方法里永远用 Task.Delay,不要 Thread.Sleep。");
        }

        // ================================================================
        // Demo 8:Task.Factory.StartNew 当 Task.Run
        // ================================================================
        private static async Task<string> DoWorkAsync()
        {
            await Task.Delay(20);
            return "done";
        }

        private static async Task Demo8_TaskFactoryStartNew()
        {
            // ❌ 错误:Task.Factory.StartNew 不自动 unwrap,
            //   StartNew(() => DoWorkAsync()) 的返回类型是 Task<Task<string>>,极易用错。
            // var wrong = Task.Factory.StartNew(() => DoWorkAsync()); // 类型是 Task<Task<string>>

            // ✅ 正确:简单后台任务一律用 Task.Run(它自动 unwrap)。
            string result = await Task.Run(() => DoWorkAsync());
            Console.WriteLine($"  [正确版] await Task.Run(() => DoWorkAsync()) = \"{result}\"");
            Console.WriteLine("  注:仅当需要 LongRunning / 取消 / 自定义调度时才用 Task.Factory.StartNew,且记得 .Unwrap()。");
        }

        // ================================================================
        // Demo 9:多个独立任务串行 await(应并行 WhenAll)
        // ================================================================
        private static async Task<int> StepAsync(int ms, int val)
        {
            await Task.Delay(ms);
            return val;
        }

        private static async Task Demo9_SequentialAwaitVsWhenAll()
        {
            // ❌ 错误:串行 await,三个各 100ms 的任务总耗时 ~300ms。
            var sw = Stopwatch.StartNew();
            int a = await StepAsync(100, 1);
            int b = await StepAsync(100, 2);
            int c = await StepAsync(100, 3);
            sw.Stop();
            Console.WriteLine($"  [错误版] 串行 await,耗时 {sw.ElapsedMilliseconds}ms,总和 = {a + b + c}");

            // ✅ 正确:并行 WhenAll,总耗时 ~100ms。
            sw.Restart();
            Task<int> ta = StepAsync(100, 1);
            Task<int> tb = StepAsync(100, 2);
            Task<int> tc = StepAsync(100, 3);
            int[] all = await Task.WhenAll(ta, tb, tc);
            sw.Stop();
            Console.WriteLine($"  [正确版] Task.WhenAll 并行,耗时 {sw.ElapsedMilliseconds}ms,总和 = {all.Sum()}");
        }

        // ================================================================
        // Demo 10:ConfigureAwait 的用法
        // ================================================================
        private static async Task Demo10_ConfigureAwait()
        {
            // 库代码:每处 await 都配 ConfigureAwait(false),
            //   避免 await 后回到调用方的同步上下文 → 减少死锁风险 + 性能更好。
            await Task.Delay(10).ConfigureAwait(false);
            Console.WriteLine("  [库代码] 每处 await 都配 .ConfigureAwait(false)");

            // 应用层 / ASP.NET Core:没有 SynchronizationContext,可省略 ConfigureAwait。
            Console.WriteLine("  [应用层 / ASP.NET Core] 无 SC,await 本就不回原线程,可省略");
            Console.WriteLine($"  当前是否在原线程池上下文?SC = "
                + (SynchronizationContext.Current?.GetType().Name ?? "null"));
        }
    }
}
