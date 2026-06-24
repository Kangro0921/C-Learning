# WpfAsyncWrongDemo

演示在 WPF（有 `SynchronizationContext` 的环境）里**同步调用异步方法的错误用法**。
核心问题：在 UI 线程上用 `.Result` / `.Wait()` / `.GetAwaiter().GetResult()` 去等一个内部含 `await` 的异步方法 → **死锁**。

## 运行

```bash
cd WpfAsyncWrongDemo
dotnet run
```

点前三个按钮界面会卡死（死锁），点"正确写法"按钮能正常输出。

## 死锁原理

关键在 `GetDataAsync` 里的 `await Task.Delay(1000)`：

```csharp
private async Task<string> GetDataAsync()
{
    await Task.Delay(1000); // ← 在 UI 线程上 await，会捕获 UI 线程的 SynchronizationContext
    return "Data from server";
}
```

当 UI 线程执行 `GetDataAsync().Result` 时：

1. `GetDataAsync` 跑到 `await Task.Delay`，`await` 默认**捕获当前 UI 线程的 SynchronizationContext**，
   意思是"Delay 完成后，要回到 UI 线程继续执行 `return`"。
2. 控制权回到调用处，紧接着 `.Result` **阻塞 UI 线程**死等任务完成。
3. 1 秒后 Delay 完成，`return` 这行想回到 UI 线程执行 —— 但 UI 线程正被 `.Result` 占着，腾不出来。
4. 任务永远完不成 → `.Result` 永远等不到 → **互相等待，死锁，界面永久卡死**。

`.Wait()` 和 `.GetAwaiter().GetResult()` 的死锁原因完全一样。
`.GetAwaiter().GetResult()` 只是把 `AggregateException` 解包成原始异常，对死锁毫无帮助。

## 错误写法清单

```csharp
// ❌ 死锁（UI 线程被 .Result 阻塞，await 回不来）
string data = GetDataAsync().Result;

// ❌ 同样死锁
GetDataAsync().Wait();

// ❌ 同样死锁
string data = GetDataAsync().GetAwaiter().GetResult();
```

## 正确写法

一路 `async/await` 传到底，UI 线程在 `await` 时是"让出"而不是"阻塞"：

```csharp
private async void OnCorrectAwait(object sender, RoutedEventArgs e) // 事件处理器允许 async void
{
    string data = await GetDataAsync(); // ✅ 等待期间 UI 线程不被阻塞，await 之后能正常回来
}
```

## 什么时候可以同步等？

只有当被等待的代码**不会捕获当前 SynchronizationContext**时才安全，例如：

- **库代码**里已经用 `ConfigureAwait(false)` 贯穿整个调用链（自己写的 UI 代码通常做不到）。
- 在**没有 SynchronizationContext 的线程**上（如 `Task.Run` 起的线程池线程、控制台 Main），同步等不会死锁——但仍然不推荐，应优先 `await`。

> 所以结论很简单：**在 UI / ASP.NET 经典（非 Core）等有上下文的环境里，永远不要用 `.Result` / `.Wait()` 去同步等异步方法，全部 `await`。**

## 环境备注

本机的 NuGet 机器级配置引用了一个不存在的回退包文件夹
`e:\Program Files (x86)\Microsoft Visual Studio\Shared\NuGetPackages`，
会导致 `RestorePackageAssets` 失败。本目录下的 `NuGet.Config` 用 `<clear/>` 清掉了它。
如果以后换机器/重装，可以删掉这个文件。
