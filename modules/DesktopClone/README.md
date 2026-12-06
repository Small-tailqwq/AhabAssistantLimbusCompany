# DesktopClone

在 Windows Child Session（桌面分身）里运行必须处于前台的程序，主桌面的鼠标和键盘不受影响。分身是同一用户的第二个交互会话，有自己的桌面和前台窗口；分身内的程序可以被截图、点击和输入，而用户继续使用主桌面。

模块不含任何业务：应用提供分身内要执行的任务、额外的环境检查和运行前的准备，模块负责会话的创建、连接、进程投递、通信、窗口与音频、清理。

## 组成

| 项目 | 目标框架 | 内容 |
|---|---|---|
| `src/DesktopClone` | net10.0 | 生命周期控制器 `CloneController`、契约、行协议 |
| `src/DesktopClone.Windows` | net10.0-windows | `WindowsCloneSystem`、命名管道 `ClonePipeServer`、分身内客户端 `CloneGuest`、跨会话启动 `SessionLauncher`、自启动抑制、会话对象桥接 |
| `src/DesktopClone.Host` | net48 | `DesktopClone.Host.exe`：RDP ActiveX 宿主、分身窗口、工具栏、音频静音 |
| `tests/DesktopClone.Tests` | net10.0-windows | 状态机、协议和真实命名管道的测试 |

## 系统要求

- Windows 专业版、企业版或教育版。Home 版没有 RDP 服务端，无法创建 Child Session。
- 已开启远程桌面，本机 RDP 端口在监听。宿主只经本机回环连接。
- 主程序以管理员身份运行。普通权限的连接会被断开，并留下只能靠注销 Windows 清除的僵尸会话。
- Child Session 首次启用后需要注销 Windows 并重新登录一次。`CheckCompatibility` 会逐项报告这些条件。
- 同一用户同时只能有一个程序持有分身（`%LOCALAPPDATA%\DesktopClone\.lifecycle.lock`）。

## 进程模型

```
主程序（管理员，主会话）
 ├─ CloneController + ClonePipeServer ── 命名管道（仅当前用户 SID，拒绝网络登录）
 ├─ DesktopClone.Host.exe（主会话）──── RDP ActiveX ──▶ Child Session
 └─ 经任务计划 RunEx 投递 ─────────────▶ 分身内进程（受限令牌，Child Session）
                                          └─ CloneGuest.RunAsync(handler)
```

分身内进程通常就是主程序自身，带一个专用参数启动。任务以字符串交给它（一般是请求文件的路径），它回传事件、预览帧、自定义消息和结果。

## 接入

### 1. 引用与部署宿主

```xml
<ItemGroup>
  <ProjectReference Include="path/to/DesktopClone.Windows/DesktopClone.Windows.csproj" />
  <!-- 宿主是 net48 独立进程，只取构建产物。 -->
  <ProjectReference Include="path/to/DesktopClone.Host/DesktopClone.Host.csproj" ReferenceOutputAssembly="false" Private="false"
    SetTargetFramework="TargetFramework=net48" SkipGetTargetFrameworkProperties="true"
    GlobalPropertiesToRemove="RuntimeIdentifier;SelfContained;PublishTrimmed;TrimMode" />
  <None Include="path/to/DesktopClone.Host/bin/$(Configuration)/net48/DesktopClone.Host.exe" Link="clone-host/DesktopClone.Host.exe"
    CopyToOutputDirectory="PreserveNewest" CopyToPublishDirectory="PreserveNewest" />
  <None Include="path/to/DesktopClone.Host/bin/$(Configuration)/net48/DesktopClone.Host.exe.config" Link="clone-host/DesktopClone.Host.exe.config"
    CopyToOutputDirectory="PreserveNewest" CopyToPublishDirectory="PreserveNewest" />
</ItemGroup>
```

`WindowsCloneSystem` 用 `dynamic` 调用任务计划和 WMI；裁剪发布时加 `<TrimmerRootAssembly Include="Microsoft.CSharp" />`。

### 2. 主程序

```csharp
using DesktopClone;
using DesktopClone.Windows;

var exe = Environment.ProcessPath!;
var system = new WindowsCloneSystem(new(
    HostExecutable: Path.Combine(AppContext.BaseDirectory, "clone-host", "DesktopClone.Host.exe"),
    WorkerCommand: start => (exe, $"--clone-worker {CloneGuest.Arguments(start)}", AppContext.BaseDirectory),
    LogDirectory: logs,
    AppName: "MyBot",
    HostTitle: "MyBot 桌面分身",
    HostIcon: iconPath,
    ExtraChecks: owned => [new("游戏", CloneCheckStatus.Passed, "未在主桌面运行", CloneCheckKind.Application)]));

using var clone = new CloneController(system, new ClonePipeServer(log: Log), Log, new()
{
    // 每次发送任务前执行，参数为分身会话；抛出 CloneException 即拒绝本次任务。
    BeforeRun = async (session, ct) => await EnsureLauncherRunningAsync(ct),
});
clone.Changed += () => Render(clone.Snapshot);

var compatibility = system.CheckCompatibility(null);
if (!compatibility.Supported) return;

await clone.StartAsync(new(ShowWindow: false, BlockInput: true), ct);
var result = await clone.RunAsync(requestPath, observer, ct);
await clone.ShutdownAsync(TimeSpan.FromSeconds(30));
```

- `StartAsync` 可以并发调用，后来的调用加入进行中的启动。取消只影响自己的等待；创建者取消时注销本次会话。
- `RunAsync` 取消时先向分身内进程发 `stop`，协作式结束；`CloneTimings.RunStop` 内没有结果则返回失败，控制器不再接受新任务，需要 `ShutdownAsync`。
- `ShutdownAsync` 返回 `false` 表示 Windows 尚未确认注销或宿主未退出，状态为 `Error`，再次调用即可重试。
- `Snapshot` 的 `Muted`、`InputBlocked` 是宿主回报的实际状态，`MuteRequested` 是请求值。隐藏窗口时宿主始终静音。
- `ICloneRunObserver` 的回调在管道线程上执行，异常只记入日志。
- 启动时创建控制器会恢复上次崩溃遗留的自启动抑制；程序退出前调用 `ShutdownAsync`，再 `Dispose`。

### 3. 分身内进程

```csharp
static int Main(string[] args)
{
    if (args.Contains("--clone-worker") && CloneGuest.TryParseArguments(args, out var pipe, out var session))
    {
        CloneGuest.RunAsync(pipe, session, RunTaskAsync, Log).GetAwaiter().GetResult();
        return 0;
    }
    // ……正常启动界面
}

static async Task<CloneRunResult> RunTaskAsync(string request, ICloneGuestChannel channel, CancellationToken ct)
{
    channel.PublishEvent(JsonSerializer.Serialize(progress));   // → observer.OnEvent
    channel.PublishFrame(frameId, jpegBytes);                    // → observer.OnFrame；积压时丢弃
    channel.Send("my-kind", payload);                            // → observer.OnMessage
    return new(CloneRunOutcome.Completed, "完成", JsonSerializer.Serialize(details));
}
```

分身内进程由任务计划启动，不继承主程序的环境变量，需要的路径要放进参数或请求里。会话的 `TEMP` 与主会话不同，请求文件应放在两边都能访问的固定目录。`RunAsync` 默认先播放 200 ms 静音，打开 RDP 的重定向音频端点，因为多数游戏只在启动时探测一次音频设备。

### 4. 借用主桌面的服务

分身里的程序看不到主会话的命名对象。需要连接主桌面上的启动器或服务时（例如 Steam），用 `SessionObjectBridge` 在分身会话里建立指向服务会话同名对象的临时符号链接，并以挂起状态创建程序，先为它的 PID 建好链接再恢复：

```csharp
using DesktopClone.Windows.SessionBridge;

using var bridge = new SessionObjectBridge(SteamBridge.ForApp("480"), Log);
var provider = await bridge.WaitForProviderAsync(TimeSpan.FromMinutes(2), () => Report("等待 Steam"), ct);
bridge.Launch(gameExe, provider);
```

`SessionBridgeProfile` 描述服务进程名、就绪对象、要镜像的对象名、程序按 PID 创建的对象和启动环境变量，可以为其他服务自定义。链接随 `bridge` 释放或进程退出而消失，受限令牌即可创建。服务本身要以普通权限运行在主桌面：管理员主程序可以用 `SessionLauncher.Launch(exe, args, dir, 主会话 ID, ct)` 以受限令牌启动它。

## 协议

制表符分隔的 UTF-8 文本行，换行结束，自由文本用 Base64，单条上限 64 KB，版本 `2`。连接的第一条消息必须是 `hello <角色> 2`，控制器同时核对对端的会话和进程 ID。

| 方向 | 消息 |
|---|---|
| 宿主 → 主程序 | `hello rdp-host 2`、`rdp-diagnostic candidate-session-id <id>`、`rdp-connected <id>`、`shown`、`hidden`、`tool-state <mute\|input> <请求 0\|1> <实际 0\|1>`、`rdp-failed <stage> <code> <extended> <b64>`、`rdp-disconnected <reason>`、`logged-off`、`error <b64>` |
| 主程序 → 宿主 | `show`、`hide`、`tool-set <mute\|input> <0\|1>`、`logoff` |
| 分身内 → 主程序 | `hello child-session 2`、`audio-prime <ready\|failed> <b64>`、`ready <id>`、`event <b64>`、`frame <id> <b64 jpeg>`、`message <kind> <b64>`、`result <Completed\|Failed\|Cancelled> <b64 原因> <b64 载荷>`、`error <b64>` |
| 主程序 → 分身内 | `run <b64 请求>`、`stop`、`shutdown` |

## 状态文件

`%LOCALAPPDATA%\DesktopClone\` 保存 Child Session 启用标记、自启动抑制记录（`.autorun-guard*.json`）、生命周期锁和宿主的静音标记。启动分身时临时抑制 Explorer 的 Run/RunOnce 和登录触发的计划任务，避免分身登录时重放主桌面的自启动程序，180 秒后恢复；崩溃遗留的抑制由下一次创建控制器时恢复。

## 测试

```powershell
dotnet test modules/DesktopClone/tests/DesktopClone.Tests/DesktopClone.Tests.csproj
```

单元测试用假实现覆盖状态机、错误会话与错误进程、取消、断连、注销未确认、宿主滞留、僵尸会话和生命周期锁，并用真实命名管道验证分帧和对端身份。RDP 连接、会话归属、任务计划投递、音频和窗口只能实机验证；验证时在桌面分身里运行，避免抢占主桌面。
