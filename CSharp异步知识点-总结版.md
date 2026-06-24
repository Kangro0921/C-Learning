# C# async / await 速查（总结版）

> 完整版见 `CSharp异步知识点-完整版.md`。本页是浓缩的速查表 + 规则。

## 🔑 核心一句话

- **`Task`** = 一个对象，代表"一件正在进行的事"（操作，**不等于线程**）。
- **`async`** = 授权编译器把方法重写成**状态机**（**不开线程**）。
- **`await`** = 检查任务是否完成；没完成就**记位置、注册回调（回调 = `MoveNext`）、立即返回**，**绝不阻塞线程**。
- **`async/await` 本质是"美化版的回调"**，用状态机把回调地狱拍平成顺序代码。

## ⚠️ 第一铁律：别同步阻塞异步

| 做法 | 阻塞？ | UI/有上下文时 |
|---|---|---|
| `await t` | ❌ | ✅ 安全 |
| `t.Result` / `t.Wait()` / `t.GetAwaiter().GetResult()` | ✅ | ❌ **死锁** |

死锁原因：`await` 想回 UI 线程，但 UI 线程被 `.Result` 阻塞着回不来 → 互等。
→ **有上下文（WPF/WinForms/ASP.NET 经典）环境里，全部用 `await`。**

## 🧩 await 流程速记

```
调 async 方法 → MoveNext() → 遇到 await:
   ├─ IsCompleted==true  → 直接 GetResult() 继续走（零成本）
   └─ IsCompleted==false → state=N，注册回调(MoveNext)，return 走人
                            （线程被释放，期间没人阻塞）
        ... 任务在 IOCP/线程池/计时器上完成 ...
        → 回调触发 MoveNext() → switch(state) 跳到 await 之后 → 继续执行
```

## 📦 三个同步等待 API 区别

| | `.Result` | `.Wait()` | `.GetAwaiter().GetResult()` |
|---|---|---|---|
| 类型 | `Task<T>` 属性 | `Task` 方法 | awaiter 方法 |
| 阻塞 | ✅ | ✅ | ✅ |
| 取结果 | ✅ | ❌ | ✅ |
| 异常 | `AggregateException`（包一层） | `AggregateException` | **原始异常**（单个时） |
| 限时 | ❌ | ✅ | ❌ |

记：要取结果用 `.Result`；要限时等待用 `.Wait()`；想要 `await` 一样的异常体验用 `GetResult()`。
但**能不用就别用**——优先 `await`。

## 🗂️ Task 关键入口

| 怎么拿到 Task | 场景 | 占线程？ |
|---|---|---|
| `async` 方法返回 | 最常见 | 视内容而定 |
| `Task.Run(work)` | **CPU 密集**（计算/排序/压缩） | ✅ 线程池 |
| `Task.Delay(ms)` | 计时/延时 | ❌ 系统定时器 |
| `Task.FromResult(x)` | 异步接口里返回同步结果 | ❌ 零成本 |
| `Task.CompletedTask` / `FromException` / `FromCanceled` | 构造已完成状态 | ❌ 零成本 |

**组合**：
- `await Task.WhenAll(a, b, c)` — 等全部完成（**并发**，总耗时≈最慢的）。
- `await Task.WhenAny(a, b)` — 等任意一个完成（**竞速**）。

## 🧠 状态机如何拍平嵌套

- 回调地狱：第 N+1 步**物理嵌套**在第 N 步回调里 → 越往右越深。
- 状态机：**用整数 `state` 当书签**，一个扁平 `MoveNext` + `switch(state)` 跳转，缩进永远 1 层。
- 嵌套深度（纵向）→ 状态整数 + 跳转（横向）。

## 🔒 变量怎么跨 await 存活

局部变量在 `return`（= `await` 的本质）时随栈帧销毁。两种保活机制：

| | 回调地狱 | 状态机 |
|---|---|---|
| 机制 | **闭包** | **字段提升** |
| 触发 | 内层 lambda 引用外层变量（**依赖嵌套**） | 方法挂起/恢复需要保活（**不需要嵌套**） |
| 结果 | 变量变堆对象的字段 | 变量变状态机对象的字段 |

共同点：都"把变量搬到堆对象字段上让它在执行空档不死"。
区别：闭包需要嵌套；状态机字段不需要，所以能把嵌套干掉。

## ✅ Do / ❌ Don't

| ✅ 该做 | ❌ 别做 |
|---|---|
| `await` 一路传到底 | UI 线程上 `.Result` / `.Wait()` |
| CPU 密集 → `Task.Run` | IO 密集 → `Task.Run(() => http.GetAsync())`（多此一举） |
| 并发多个 IO → `Task.WhenAll` | fire-and-forget `async void`（除事件处理器） |
| 取消 → `CancellationToken` | 忽略返回的 Task（异常被吞） |
| 库代码热路径 → `ValueTask` | 业务代码乱用 `ValueTask`（语义更严，容易踩坑） |
| `async` 方法名以 `Async` 结尾 | —— |

## 🧭 线程 vs 任务 vs 异常 三连

- **`async` 不开线程**；`await` 不阻塞线程。
- **异常存在 Task 里**，`await` 时抛**原始类型**，`.Result` 抛 `AggregateException`。
- **`SynchronizationContext`** 决定恢复后在哪个线程：WPF 回 UI 线程，控制台/ASP.NET Core 在线程池。
  - `ConfigureAwait(false)` = 不回原上下文，库代码用它避免死锁/省切换。

## 🗺️ Task 在体系里的位置

```
async 方法 / Task.Run / Task.Delay / WhenAll…
        │ 都返回 Task / Task<T>
        ├──► await          非阻塞（推荐）
        ├──► .Result 等      阻塞（易死锁）
        └──► ContinueWith    老式回调
                │
   Task 内部 = 状态 + 结果/异常 + 续接列表
                │
   await 状态机靠这套续接机制挂上 MoveNext
```
