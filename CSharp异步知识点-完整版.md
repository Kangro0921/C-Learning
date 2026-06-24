# C# async / await 知识点笔记（完整版）

> 从"同步调用异步方法的错误用法"出发，一路讲到底层状态机、回调、闭包、字段提升与 Task 类。

## 目录

- [一、同步调用异步方法的错误用法（WPF 死锁）](#一同步调用异步方法的错误用法wpf-死锁)
- [二、await / async 的底层原理](#二await--async-的底层原理)
- [三、回调（callback）是什么](#三回调callback是什么)
- [四、状态机如何把嵌套回调"拍平"成顺序代码](#四状态机如何把嵌套回调拍平成顺序代码)
- [五、闭包 vs 字段提升：变量如何跨 await 存活](#五闭包-vs-字段提升变量如何跨-await-存活)
- [六、Task 同步等待 API 详解：.Result / .Wait() / .GetAwaiter().GetResult()](#六task-同步等待-api-详解result--wait--getawaitergetresult)
- [七、Task 类详解](#七task-类详解)

---

## 一、同步调用异步方法的错误用法（WPF 死锁）

### 错误写法

在有 `SynchronizationContext` 的环境（WPF / WinForms / ASP.NET 经典）里，**在 UI 线程上用 `.Result` / `.Wait()` / `.GetAwaiter().GetResult()` 同步等待一个内部含 `await` 的异步方法 → 死锁**。

```csharp
// ❌ 1. .Result
string data = GetDataAsync().Result;

// ❌ 2. .Wait()
GetDataAsync().Wait();

// ❌ 3. .GetAwaiter().GetResult()
string data = GetDataAsync().GetAwaiter().GetResult();
```

### 死锁原理

```csharp
private async Task<string> GetDataAsync()
{
    await Task.Delay(1000);   // ← await 默认捕获 UI 线程的 SynchronizationContext
    return "Data from server";
}
```

当 UI 线程执行 `GetDataAsync().Result` 时：

1. `GetDataAsync` 跑到 `await Task.Delay`，`await` 默认**捕获当前 UI 线程的 SynchronizationContext**，意思是"Delay 完成后，要回到 UI 线程继续执行 `return`"。
2. 控制权回到调用处，紧接着 `.Result` **阻塞 UI 线程**死等任务完成。
3. 1 秒后 Delay 完成，`return` 想回到 UI 线程执行——但 UI 线程正被 `.Result` 占着，腾不出来。
4. 任务永远完不成 → `.Result` 永远等不到 → **互相等待，死锁，界面永久卡死**。

`.Wait()` 和 `.GetAwaiter().GetResult()` 的死锁原因完全一样。`.GetAwaiter().GetResult()` 只是把 `AggregateException` 解包成原始异常，对死锁毫无帮助。

### 正确写法

一路 `async/await` 传到底，UI 线程在 `await` 时是"让出"而不是"阻塞"：

```csharp
private async void OnCorrectAwait(object sender, RoutedEventArgs e) // 事件处理器允许 async void
{
    string data = await GetDataAsync(); // ✅ 等待期间 UI 线程不被阻塞，await 之后能正常回来
}
```

### 什么时候可以同步等？

只有当被等待的代码**不会捕获当前 SynchronizationContext**时才安全：

- **库代码**里已经用 `ConfigureAwait(false)` 贯穿整个调用链（自己写的 UI 代码通常做不到）。
- 在**没有 SynchronizationContext 的线程**上（如 `Task.Run` 起的线程池线程、控制台 Main），同步等不会死锁——但仍然不推荐，应优先 `await`。

> **结论**：在 UI / ASP.NET 经典等有上下文的环境里，永远不要用 `.Result` / `.Wait()` 去同步等异步方法，全部 `await`。

---

## 二、await / async 的底层原理

### 一句话本质

> `async` 方法不是"开一个线程"，而是"这个方法可以**挂起（suspend）和恢复（resume）**"。
> `await` 不是"阻塞等待"，而是"注册一个回调，然后**立即返回**，等结果到了再回来执行后面的代码"。

它和你手写 `task.ContinueWith(下一步)` 是一回事，只是编译器帮你把回调地狱藏进了一个状态机里。

### 编译前后：状态机是怎么生成的

源码：

```csharp
private async Task<string> GetDataAsync()
{
    await Task.Delay(1000);   // await 点 1
    return "Data from server";
}
```

编译器生成一个**状态机结构体**（`[CompilerGenerated]`），大致等价于：

```csharp
struct GetDataAsync_StateMachine : IAsyncStateMachine
{
    public int            state;      // "程序计数器"，记录执行到哪个 await
    public AsyncTaskMethodBuilder<string> builder;
    public TaskAwaiter    awaiter;    // 暂存 await 的 awaiter

    public void MoveNext()
    {
        string result;
        try
        {
            switch (state)
            {
                default: // —— 首次进入 ——
                    awaiter = Task.Delay(1000).GetAwaiter();
                    if (!awaiter.IsCompleted)
                    {
                        state = 0;                                   // 标记"卡在 await 点 1"
                        builder.AwaitUnsafeOnCompleted(ref awaiter, ref this);
                        return;     // ★ 关键：立刻返回，把控制权交还给调用方！
                    }
                    goto case 0;

                case 0:    // —— 从 await 恢复 ——
                    awaiter.GetResult();    // 拿结果（有异常会在这里抛出）
                    break;
            }
            result = "Data from server";   // await 之后的代码
        }
        catch (Exception e)
        {
            state = -2;                     // -2 = 已完成
            builder.SetException(e);        // 把异常写进返回的 Task
            return;
        }
        state = -2;
        builder.SetResult(result);          // 把结果写进返回的 Task
    }
}
```

| 元素 | 作用 |
|------|------|
| `state` 字段 | "程序计数器"，记录执行到哪个 `await`。每个 `await` 点对应一个编号。 |
| 原方法里的局部变量 | 全部变成结构体的**字段**，这样恢复时局部变量还在。 |
| `MoveNext()` | 方法体的真正归宿——里面用 `switch(state)` 跳转到对应 `await` 之后的位置。 |
| `builder`（`AsyncTaskMethodBuilder<T>`） | 负责把状态机的完成/异常"投影"到那个返回给调用方的 `Task<T>` 上。 |

整个 `GetDataAsync()` 方法被编译器改写成："new 一个状态机 → 初始化 → 调一次 `MoveNext()` → 返回 `builder.Task`"。

### await 一个 Task 时，运行时到底干了什么

**路径 A：任务已经完成（同步完成）** — `awaiter.IsCompleted == true`，直接调 `GetResult()` 拿结果，继续往下执行，不挂起、不分配、不开线程。

**路径 B：任务未完成（绝大多数情况）**：

1. `IsCompleted == false`。
2. 把 `state` 设成当前 `await` 的编号，**保存现场**。
3. 调 `builder.AwaitUnsafeOnCompleted(ref awaiter, ref this)`：即"**给这个 Task 注册一个回调，回调就是 `MoveNext`**"。
4. **`return`** —— 把一个**尚未完成的 Task** 交给调用方。调用线程被释放，可以干别的。
5. 将来任务完成时，运行时触发那个回调 → 再次调用 `MoveNext()`。
6. 这次 `state == 那个编号`，`switch` 跳到对应分支，恢复 `awaiter`，调 `GetResult()`，继续执行 `await` 之后的代码。
7. 如果后面还有 `await`，重复挂起/恢复；到方法末尾则 `builder.SetResult()` 把返回的 Task 标记为完成，触发下游回调。

> 这就是为什么 **async 方法在 await 时不会阻塞线程**：线程只是"走了"，回来执行靠的是回调（`MoveNext`），而不是线程在那干等。

### 回到 UI 线程：SynchronizationContext 的戏份

`await` 恢复时到底在**哪个线程**上跑 `MoveNext`？由 `await` 捕获的**同步上下文**决定：

- 注册回调时，`TaskAwaiter` 会读取 `SynchronizationContext.Current`（或当前 `TaskScheduler`）并记下来。
- 任务完成、要运行回调时：
  - **WPF / WinForms**：当前是 `DispatcherSynchronizationContext` / `WindowsFormsSynchronizationContext`，它把回调 `Post` 回 **UI 线程**的消息队列 → `MoveNext` 在 UI 线程执行。
  - **控制台 / ASP.NET Core**：没有同步上下文（`Current == null`），回调直接在线程池线程上跑。

`ConfigureAwait(false)` 做的就是：**告诉 awaiter 不要捕获/回到同步上下文**，任务在哪个线程完成就在哪个线程继续（通常是线程池）。

### 线程 vs 工作——最容易误解的一点

| 说法 | 对错 |
|------|------|
| `async` 会开新线程 | ❌ |
| `await` 会阻塞当前线程 | ❌ |
| `await` 把方法"暂停"了，让出线程 | ✅ |
| `async void` 的返回机制和 `async Task` 一样 | ⚠️ 不同：没有可被等待的 Task，异常会直接抛到 `SynchronizationContext`（通常崩进程），所以 `async void` 基本只用于事件处理器 |

`async` 修饰符本身**不创建线程**。`Task.Delay` 不开线程（用系统计时器）；网络 IO 的 `await` 在 Windows 上走 IOCP，**完成端口线程**回调——全程没有一个线程在那"等"。这就是异步比多线程省资源的根源：**用回调代替线程的阻塞**。

### 能 await 的不止 Task：可等待模式（awaitable pattern）

编译器不在乎你 `await` 的是不是 `Task`，它只要求表达式能：

1. 调 `GetAwaiter()` 得到一个 **awaiter**；
2. awaiter 有 `bool IsCompleted { get; }`；
3. awaiter 有 `GetResult()`（拿结果 / 重抛异常）；
4. awaiter 实现了 `INotifyCompletion`（`OnCompleted`）或 `ICriticalNotifyCompletion`（`UnsafeOnCompleted`）。

满足这几点就是"可等待"的。所以可以 `await ValueTask`（避免分配）、可以 `await` 自定义类型（如 `ConfiguredTaskAwaitable`）。编译器把 `await x;` 机械地翻译成上面那套 `GetAwaiter/IsCompleted/OnCompleted/GetResult` 调用。

### 完整流程（一个 await 的一生）

```
1. 调 async 方法      → 编译器 new 状态机，调一次 MoveNext
2. MoveNext           → 执行到 await，调 task.GetAwaiter()
3. IsCompleted=false  → state=0，AwaitUnsafeOnCompleted 注册回调(MoveNext)
4. MoveNext return    → 方法返回一个未完成的 Task 给调用方，线程被释放
   ──────────────（任务在线程池/IOCP 上进行，期间没人阻塞）──────────────
5. 任务完成           → 运行时触发回调；如有同步上下文，Post 回对应线程
6. MoveNext(再调)     → state==0，跳到 await 之后，GetResult() 取结果/抛异常
7. 继续执行           → 到方法末尾 builder.SetResult()，完成返回的 Task
                        该 Task 的下游 await 回调被触发……形成链
```

---

## 三、回调（callback）是什么

### 字面意思

**回调 = "回·调"**：你把自己的一个函数（联系方式）交给别人，让它在**某个时机到了之后，回头来调用**它。

生活类比——餐厅排队取餐：

| 方式 | 你在干什么 |
|------|-----------|
| **阻塞式**（同步） | 站在取餐口死等，端到餐才走。 |
| **回调式** | 留个电话/拿个叫号器，去坐下聊天。餐好了**餐厅回拨你**，你再去端。 |

那个"回拨你的电话"，就是**回调**。

### 在代码里

回调的本质是：**把函数当成参数传给别人**。

```csharp
void DoWork(Action onFinish)
{
    Console.WriteLine("开始干活...");
    onFinish();   // ★ 干完了，"回头调用"你给我的函数
}

DoWork(() => Console.WriteLine("收到，我接着处理"));
```

`DoWork` 内部决定**什么时候**调它；调用方决定调它时**干什么**。

### 为什么需要回调

解决核心问题 **"我不知道一件事什么时候会完成，又不想傻等"**。

**场景 A：控制反转（IoC）**——框架掌握执行流程，你提供"该你来处理时怎么办"：

```csharp
button.Click += (sender, e) => MessageBox.Show("点了！");  // 这就是回调
```

你**没有**写 `while (true) { if (clicked) ... }` 去轮询，而是把处理函数注册进去，框架在事件发生时调用。

**场景 B：异步完成通知（不阻塞线程）**：

```csharp
httpClient.GetAsync(url, callback: response =>
{
    Console.WriteLine("下载完了：" + response);
});
Console.WriteLine("请求已发出，我先去干别的");  // 立刻执行，线程没被卡住
```

### 回调的"原罪"：回调地狱（Callback Hell）

```csharp
GetAsync(urlA, responseA =>
{
    GetAsync(urlB + responseA, responseB =>
    {
        GetAsync(urlC + responseB, responseC =>
        {
            Console.WriteLine(responseC);   // 层层缩进，越来越深
        });
    });
});
```

而且错误处理极麻烦。这就是著名的**回调地狱**。

### async/await 就是"美化版的回调"

编译器把 `async` 方法翻成状态机，`await` 干的事是：

> **把 `await` 之后的代码打包成一个回调，注册给那个 Task，然后立即返回。**

```csharp
string a = await GetAsync(urlA);
string b = await GetAsync(urlB + a);
Console.WriteLine(b);
```

翻译出来的东西，**本质就是那坨嵌套回调**，只是用状态机把层层嵌套**拍平**成顺序代码，且 `try/catch` 照常能用。

**一句话**：`await` 之后那行代码，就是注册给 Task 的**回调**；所谓"恢复执行"，就是任务完成时**回头调用**这个回调。

---

## 四、状态机如何把嵌套回调"拍平"成顺序代码

### 拍平的核心招数：用整数 `state` 代替"嵌套深度"

> **不把"接下来干什么"塞进内层函数，而是记一个整数 `state` 当书签。每次回来，`switch(state)` 跳到对应的扁平代码块。**

```
嵌套版（深度递增）           拍平版（深度恒为 1，靠 state 跳）

Step1(                        switch(state) {
  Step2(                       case 0: Step1; state=1; return;
    Step3(                     case 1: Step2; state=2; return;
)))                            case 2: Step3;
                             }
```

### 编译器真正生成的 MoveNext（简化但忠实）

```csharp
struct WorkAsync_StateMachine : IAsyncStateMachine
{
    public int state = -1;                  // -1 = 还没跑过
    public AsyncTaskMethodBuilder builder;
    public string a, b;                     // ★ 局部变量变成字段，跨 await 保活
    public TaskAwaiter<string> awaiter;

    public void MoveNext()
    {
        try
        {
            switch (state)
            {
              case -1: // —— 第一次进来 ——
                  awaiter = GetAsync(urlA).GetAwaiter();
                  if (!awaiter.IsCompleted) {
                      state = 0;                          // 夹书签：'卡在第1个 await'
                      builder.AwaitUnsafeOnCompleted(ref awaiter, ref this);
                      return;                             // ★ 合书走人
                  }
                  goto resume1;

              case 0:  // —— 从第1个 await 恢复 ——
                resume1:
                  a = awaiter.GetResult();               // 拿到 a
                  awaiter = GetAsync(urlB + a).GetAwaiter();
                  if (!awaiter.IsCompleted) {
                      state = 1;                          // 夹书签：'卡在第2个 await'
                      builder.AwaitUnsafeOnCompleted(ref awaiter, ref this);
                      return;                             // ★ 合书走人
                  }
                  goto resume2;

              case 1:  // —— 从第2个 await 恢复 ——
                resume2:
                  b = awaiter.GetResult();               // 拿到 b
                  Console.WriteLine(b);                  // 第3步
                  break;
            }
            builder.SetResult();
        }
        catch (Exception e) { builder.SetException(e); }
    }
}
```

### 执行过程（这就是"拍平"在动）

`MoveNext` 会被**调用 3 次**：

| 第几次进 `MoveNext` | 进来时 `state` | 干了什么 | 出去前 |
|---|---|---|---|
| 第 1 次 | `-1` | 跑 `case -1`：发起 A | A 没好 → 写 `state=0`，**注册回调**，`return` |
| 第 2 次 | `0` | 跑 `case 0`：拿 `a`，发起 B | B 没好 → 写 `state=1`，**注册回调**，`return` |
| 第 3 次 | `1` | 跑 `case 1`：拿 `b`，打印 | 跑完 → `SetResult()`，结束 |

```
调用方 ──> MoveNext#1(case -1) ─发A─> return        [线程让出]
                                            ...
            (A 完成) ──回调──> MoveNext#2(case 0) ─发B─> return   [线程让出]
                                                          ...
            (B 完成) ──回调──> MoveNext#3(case 1) ─打印─> SetResult
```

三次都进的是**同一个扁平的 `MoveNext`**，靠 `state` 决定从哪段开始，没有"钻进内层函数"。

### 隐喻

- **嵌套回调 = 套娃**：做到一半要继续，就得打开里面那层娃娃，越往后越深。
- **状态机 = 一张扁平清单 + 书签**：做到第 N 步时插个写着 N 的书签（`state = N`），合上本子走人；下次回来翻开，直接翻到书签那一页接着做。

`switch(state)` 就是"翻到书签页"这个动作。它把"嵌套深度"这个**纵向**结构，换成了"一个整数 + 跳转"这个**横向**结构——这就是把层层嵌套**拍平**成顺序代码的全部秘密。

---

## 五、闭包 vs 字段提升：变量如何跨 await 存活

### 第 0 步：为什么变量会"消失"？

一个普通的**局部变量**住在**栈**上。方法 `return` 的时候，这一层栈帧被回收，里面的局部变量**全部销毁**。

而 `await` 的本质就是**让方法 `return` 走人**。所以：

```csharp
public void MoveNext()
{
    if (state == 0)
    {
        string a = awaiter.GetResult();   // a 是局部变量
        return;                            // ← MoveNext 在这里 return 了！
    }
    if (state == 1)
    {
        Console.WriteLine(a);             // ❌ a 早就没了——它住的那层栈帧已经回收
    }
}
```

> **难题**：`a` 必须在第 1 次 `MoveNext` 和第 2 次 `MoveNext` 之间"活下去"，而中间这段是方法已经 return 了的。

### 招法一：回调地狱靠"闭包"保住 `a`

```csharp
GetAsync(urlA, responseA =>            // 外层 lambda
{
    string a = responseA;
    GetAsync(urlB + a, responseB =>     // 内层 lambda，用到了 a
    {
        Console.WriteLine(a);
    });
});
```

内层 lambda 会**晚很多**才被回调执行，那时 `a` 怎么还活着？因为编译器看到"内层 lambda 用了外层的 `a`"，就**偷偷把 `a` 搬到一个堆上的隐藏对象**里，两个 lambda 共用同一个 `a`：

```csharp
// 编译器背着你生成的（简化）
class __Closure
{
    public string a;                                   // a 从"局部变量"变成了"堆对象的字段"
    public void OuterLambda(string responseA) {
        a = responseA;
        GetAsync(urlB + a, InnerLambda);
    }
    public void InnerLambda(string responseB) {
        Console.WriteLine(a);                          // 读的是堆上同一个 a
    }
}
```

这套把局部变量"搬到堆对象上让它在 lambda 回调前不死"的机制，就叫**闭包（closure）**。

**关键点**：闭包是**由"内层 lambda 引用了外层变量"这个嵌套关系触发**的。没有嵌套，就没有闭包这套机制被触发。

### 招法二：状态机里没有嵌套了，闭包这套用不上——所以直接上"字段"

状态机里的 `MoveNext` 是**一个扁平的方法**，根本没有"内层 lambda 引用外层变量"这种结构：

- **没有嵌套 → 没有内层 lambda → 编译器没有"闭包"可触发。**
- 而 `a` 又必须在两次 `MoveNext` 之间活下去。

编译器干脆**把 `a` 直接写成状态机对象的字段**：

```csharp
struct WorkAsync_StateMachine
{
    public string a;          // ★ a 不再是局部变量，是字段
    public string b;          // ★ b 同理

    public void MoveNext()
    {
        switch (state)
        {
            case 0:
                a = awaiter.GetResult();   // 写到对象字段里
                return;                     // return 了，但 a 是字段的……
            case 1:
                Console.WriteLine(a);       // ✅ 还能读到——因为承载 a 的对象还活着
                break;
        }
    }
}
```

为什么这次 `a` 不会跟着 `return` 没了？因为承载它的**状态机对象本身在堆上**（方法挂起时它被装箱/被回调引用着，对象没被回收），对象的字段自然也不会没。

### 两种招法对照表

| | 回调地狱 | 状态机 |
|---|---|---|
| `a` 活在哪儿 | 堆上隐藏闭包对象的字段 | 状态机对象的字段 |
| 触发条件 | "内层 lambda 引用外层变量"的**嵌套** | 方法**挂起/恢复**（return 再进）需要保活 |
| 靠什么机制 | **闭包**（编译器因嵌套而自动生成） | **字段提升**（编译器直接把局部变量搬成字段） |
| 为什么"依赖嵌套" | 没有嵌套，就没有内层 lambda 去引用 `a`，闭包根本不会被触发 | —— |

### 一句话总结

两种写法最终都是"**把变量放到堆对象的字段上，让它在执行空档里不死**"——这是**共同点**。

区别在于**谁来当这个堆对象、靠什么理由把变量搬上去**：

- **回调地狱**：堆对象是"闭包"，变量被搬上去是**因为里层 lambda 用到了它**——这件事**依赖嵌套作用域**。
- **状态机**：没有里层 lambda 了（没有嵌套），这套用不了；变量被搬上去是**因为它要跨过 `await`（也就是跨过 return）活下去**，所以编译器直接把它写成状态机的字段。

> **闭包和状态机字段，是"让变量熬过一段执行空档"的两套实现；前者需要嵌套，后者不需要，所以后者能把嵌套干掉。**

---

## 六、Task 同步等待 API 详解：.Result / .Wait() / .GetAwaiter().GetResult()

这三个都是 **`Task` / `Task<T>` 类型的成员**，作用只有一个：**让调用线程同步阻塞地等这个任务完成**。它们是"把异步变成同步"的手段，正好和 `await`（不阻塞）相反。

### 1. `.Result`（属性）

`Task<T>` 上的属性，**阻塞**直到任务完成，然后**取出结果**。

```csharp
Task<string> t = GetDataAsync();   // 异步方法，立刻返回一个 Task<string>
string data = t.Result;             // ★ 阻塞当前线程，等 t 完成，拿到结果
```

- 只存在于 **`Task<T>`**（有结果的）上；普通的 `Task`（无返回值）没有 `.Result`。
- 它是一个**属性**（读的时候才阻塞），不是方法。
- 任务里抛了异常 → 访问 `.Result` 时抛 **`AggregateException`**。

### 2. `.Wait()`（方法）

`Task` 上的方法，**阻塞**直到任务完成。**不关心结果**，只是"等一下"。

```csharp
Task t = DoWorkAsync();
t.Wait();                          // ★ 阻塞当前线程，等 t 完成
```

- `Task` 和 `Task<T>` 上都有。
- 有重载可以**限时**或**支持取消**：

```csharp
bool done = t.Wait(TimeSpan.FromSeconds(5));   // 最多等 5 秒，返回是否在超时前完成
t.Wait(cancellationToken);                     // 收到取消信号就提前返回
```

- 任务里抛了异常 → 抛 **`AggregateException`**。

### 3. `.GetAwaiter().GetResult()`

两步合起来写：

```csharp
Task<string> t = GetDataAsync();
string data = t.GetAwaiter().GetResult();   // ★ 阻塞等完成，拿结果
```

- `GetAwaiter()` 是**可等待模式**的一部分（`await` 内部也调它），返回一个 `TaskAwaiter<T>`。
- `GetResult()` 在 awaiter 上：**阻塞等完成**，返回结果（`Task<T>` 给结果，普通 `Task` 是 `void`）。
- 它和 `.Result` 干的活几乎一样，**唯一实质区别在异常处理**。

### 4. 三者对比表

| | `.Result` | `.Wait()` | `.GetAwaiter().GetResult()` |
|---|---|---|---|
| 所属 | `Task<T>` 的属性 | `Task` / `Task<T>` 的方法 | awaiter 上的方法 |
| 是否阻塞 | 是 | 是 | 是 |
| 是否返回结果 | 是（`T`） | 否（`void`/带超时版 `bool`） | 是（`T` 或 `void`） |
| 异常怎么抛 | `AggregateException`（包一层） | `AggregateException`（包一层） | **直接抛原始异常**（单个时） |
| 能否限时 | ❌ | ✅（重载） | ❌ |

### 5. 异常的区别——`.GetAwaiter().GetResult()` 存在的主要原因

Task 里存异常时，可能存了**多个**，所以 `.Result`/`.Wait()` 一律打包成 `AggregateException`：

```csharp
// 用 .Result：异常被包了一层，要先解包
try { string data = t.Result; }
catch (AggregateException ex) { var real = ex.InnerException; }
```

`GetResult()` 模仿 `await` 的行为：如果只有一个异常，**直接抛原始类型**：

```csharp
// 用 .GetAwaiter().GetResult()：异常是原样的
try { string data = t.GetAwaiter().GetResult(); }
catch (HttpRequestException ex) { ... }   // 直接按真实类型抓
```

> 所以库代码里偶尔需要"同步等一下"时，通常用 `.GetAwaiter().GetResult()`——它有和 `await` 一样的异常体验。

### 6. 它们和 `await` 的关系

| 做法 | 怎么等 | 阻塞线程吗 | 有上下文时（WPF） |
|---|---|---|---|
| `await t` | 注册回调，立即返回，完成时回来 | ❌ 不阻塞 | ✅ 安全，回到 UI 线程 |
| `t.Result` / `t.Wait()` / `GetResult()` | 让当前线程**原地死等** | ✅ **阻塞** | ❌ **死锁** |

> **`await` 是非阻塞地等（推荐）；这三个是阻塞地等（有上下文环境会死锁，尽量别用）。**

---

## 七、Task 类详解

### 1. Task 是什么——一句话

> `Task` 是一个对象，代表**"一件正在进行或将要进行的事"**。

它是对"一个操作"的抽象，但**故意不关心这件事是怎么跑的**——可能在线程池线程上跑，也可能是网络 IO（根本不占线程），也可能只是个定时器。`Task` 只回答：**这事完成了没？完成了的话结果是啥 / 报错了没？**

#### 关键认知：Task ≠ 线程

| | Thread | Task |
|---|---|---|
| 代表 | 一个执行流（一条 CPU 指令流水线） | 一个操作（可能根本不耗 CPU） |
| 一定占线程吗 | 是 | **不一定** |

```csharp
await Task.Delay(1000);        // Task，但背后是系统定时器，没占任何线程
await httpClient.GetAsync(url);// Task，背后是网卡 IO，完成前没占线程
await Task.Run(() => Sort(array)); // 这才是真正占线程池线程的 Task
```

### 2. 两种形态

```csharp
Task        t1 = DoWorkAsync();      // 没有返回值的操作
Task<int>   t2 = GetCountAsync();    // 有返回值（int）的操作
```

- `Task`：代表"做完了"。
- `Task<T>`：代表"做完了，附带一个 `T` 结果"。

### 3. Task 的生命周期与状态

```
                         ┌─► RanToCompletion  (正常完成) ─┐
Created → ... → Running ─┤                                ├─ 终态（三选一）
(冷任务)     (热任务)     ├─► Faulted           (抛异常) ─┤
                         └─► Canceled          (被取消) ─┘
```

常用判断属性：

```csharp
task.IsCompleted            // 进入任意终态都为 true
task.IsCompletedSuccessfully // 仅 RanToCompletion
task.IsFaulted              // Faulted
task.IsCanceled             // Canceled
task.Status                 // 完整枚举
```

> **"热任务"（hot task）**：绝大多数你接触到的 Task（`async` 返回的、`Task.Run`、`Task.Delay`）一拿到手就**已经在跑了**。用 `new Task(...)` 构造出来的是"冷任务"，得手动 `.Start()`——基本没人用。

### 4. 怎么得到一个 Task（常用入口）

**① async 方法返回**——最常见。

```csharp
Task<string> t = GetDataAsync();
```

**② Task.Run —— 把 CPU 工作丢到线程池**，适合 **CPU 密集型**。

```csharp
Task<int> t = Task.Run(() => ExpensiveSort(array));
int result = await t;
```

**③ 已完成任务的工厂方法（不占线程）**——在异步接口里"假装异步"地返回同步结果。

```csharp
Task.FromResult(42)         // 立刻完成、结果是 42
Task.CompletedTask          // 立刻完成、无结果
Task.FromException(ex)      // 立刻以异常完成
Task.FromCanceled(token)    // 立刻以取消完成
```

这些是"零成本"的——没有线程、没有 IO，就是现成的完成状态。

**④ Task.Delay —— 计时**，一段时间后完成的 Task，**不占线程**。

```csharp
await Task.Delay(1000);
await Task.Delay(1000, cancellationToken);
```

### 5. Task.Run vs async —— 别混了

| | 用途 | 怎么干 | 占线程吗 |
|---|---|---|---|
| `Task.Run(work)` | **CPU 密集** | 把 work 丢给线程池线程跑 | ✅ 占一个线程池线程 |
| `async/await` + IO | **IO 密集**（网络/磁盘/数据库） | 发出请求，注册回调，等响应 | ❌ 等待期间不占线程 |

经验法则：

```csharp
// CPU 密集 → Task.Run 包起来
await Task.Run(() => HeavyCompute());

// IO 密集 → 直接 async/await，别再 Task.Run 包一层（多此一举，还浪费线程）
await httpClient.GetAsync(url);   // ✅
// await Task.Run(() => httpClient.Get(url)); // ❌ 没意义
```

⚠️ **陷阱**：`async void` 或 fire-and-forget 的 `Task.Run(() => AsyncMethod())` 会吞掉异常、无法等待——谨慎。

### 6. 组合多个 Task

`Task` 比 `Thread` 强大得多的地方。

**Task.WhenAll —— 等全部完成（并发）**

```csharp
Task<string> a = GetAsync(urlA);
Task<string> b = GetAsync(urlB);
Task<string> c = GetAsync(urlC);
// 三个请求同时发，总耗时 ≈ 最慢的那个（而非三者相加）
string[] results = await Task.WhenAll(a, b, c);
```

`WhenAll` 自己也返回一个 `Task`，所以能 `await`。其中任何一个出错，整体就 Faulted。

**Task.WhenAny —— 等任意一个完成（竞速）**

```csharp
// 谁先回来用谁（比如多个镜像源抢答）
Task<string> fastest = await Task.WhenAny(
    GetAsync(primaryUrl),
    GetAsync(mirrorUrl));
string data = await fastest;
```

### 7. 延续——`ContinueWith`（async 之前的老写法）

```csharp
GetAsync(url).ContinueWith(t =>
{
    Console.WriteLine(t.Result);   // t 完成后执行这段
});
```

这本质就是回调。现在基本被 `await` 取代。**新代码几乎只用 `await`**。

### 8. 异常和取消

**异常**：Task 出错时，异常**被存在 Task 对象里**，直到你 `await` 或读 `.Result` 时才抛：

```csharp
try { string data = await GetAsync(url); }
catch (HttpRequestException ex) { ... }  // await 抛的是原始异常类型
```

**取消（CancellationToken）**——协作式取消：

```csharp
async Task WorkAsync(CancellationToken ct)
{
    for (int i = 0; i < 1000; i++)
    {
        ct.ThrowIfCancellationRequested();
        await Task.Delay(10, ct);   // 连等待也能被取消
    }
}

using var cts = new CancellationTokenSource();
Task t = WorkAsync(cts.Token);
cts.Cancel();   // 发取消信号，WorkAsync 抛异常终止 → Task 进入 Canceled 终态
```

### 9. ValueTask —— 省分配的版本

`Task` 是个**类（引用类型）**，每次创建都堆分配。在"高频、且经常同步完成"的场景（带缓存的异步方法），用 **`ValueTask`（结构体）** 可零分配：

```csharp
ValueTask<string> GetAsync(string key)
{
    if (cache.TryGetValue(key, out var v))
        return new ValueTask<string>(v);   // 不分配，立刻完成
    return FetchAndCacheAsync(key);        // 真异步
}
```

普通业务代码用 `Task` 就行；库/热路径才考虑 `ValueTask`。

### 10. 全景图：Task 在整个体系里的位置

```
   async 方法 ─┐
   Task.Run  ──┼──► 都返回 Task / Task<T> ──┬──► await      （非阻塞，推荐）
   Task.Delay ─┤                             ├──► .Result 等 （阻塞，易死锁）
   WhenAll等 ──┘                             └──► ContinueWith（老式回调）
                                                    │
                                  Task 内部记录：状态 + 结果/异常 + 续接列表
                                                    │
                          await 的状态机就是靠这套续接机制挂上 MoveNext 的
```

---

## 附：环境备注

本机 NuGet 机器级配置引用了一个不存在的回退包文件夹
`e:\Program Files (x86)\Microsoft Visual Studio\Shared\NuGetPackages`，
会导致 `RestorePackageAssets` 失败。`WpfAsyncWrongDemo\NuGet.Config` 用 `<clear/>` 清掉了它。
换机器或重装后可删掉该文件。
