# 桌面分身

桌面分身在 Windows Child Session 里运行游戏和任务，主桌面的鼠标不受影响。Steam 留在主桌面，分身内的游戏借用它完成账户验证。入口是侧栏“桌面分身”页；打开“任务在分身内运行”后，日常和镜牢的开始按钮都交给分身执行，进度和预览仍显示在“运行监控”页。邮件和截图工具只操作主桌面窗口。

## 进程

| 进程 | 会话与权限 | 责任 |
|---|---|---|
| `AAALC.exe` | 主会话，管理员 | 环境检查、生命周期、配置写入、界面 |
| `clone-host/DesktopClone.Host.exe` | 主会话，继承管理员 | RDP ActiveX、分身窗口、音频静音，net48 WinForms |
| `AAALC.exe --clone-worker` | Child Session，受限令牌 | 桥接 Steam、拉起游戏、运行任务，无窗口 |

生命周期、协议、Windows 实现和宿主都在可复用模块 [`modules/DesktopClone`](../modules/DesktopClone/README.md)，不含 AAALC 的业务。AAALC 的接入只有三处：`src/AALC.Platform.Windows/DesktopClone/LimbusClone.cs` 提供启动命令、《边狱公司》与 Steam 的检查和运行前钩子，`CloneGameLauncher.cs` 用模块的会话对象桥接拉起游戏，`src/AALC.Desktop/CloneWorker.cs` 把请求翻译成游戏任务，和主窗口共用 `GameTasks.cs` 的任务组装。

## 前置条件

检查结果显示在页面“环境”卡片，启动时再次执行，任一项失败都不会启动宿主。

- 非 Home 版 Windows，已开启远程桌面且本机 RDP 端口在监听。远程桌面未开启时页面提供开启入口，确认后通过 WMI 开启。分身只经本机回环连接，不添加防火墙例外。
- AAALC 以管理员身份运行。页面提供“以管理员身份重启”。普通权限连接会被断开（code=2，extended=12，系统日志 0x8007139F），并留下僵尸会话：`WTSGetChildSessionId` 一直返回已消失的 ID，`WTSLogoffSession` 报错误 2，只有注销 Windows 才能清除。
- 没有其他 Child Session。不属于本程序的会话不接管也不注销；`WTSQuerySessionInformation` 查不到的 ID 判定为僵尸会话，提示注销 Windows。
- Child Session 已启用，且不是在本次登录内启用的。首次启动时启用，然后要求注销 Windows 并重新登录一次，使免凭据登录生效。
- 主桌面没有游戏，分身内没有 Steam。Steam 的用法见下文“Steam 会话桥接”。

检测到 ToDesk、UU 远程或 MuMu 远程的交互进程时，请在启动分身前先退出这些软件，避免远端接入 Child Session。主动断开 RDP 展示连接会让 UU 远程的传输画面卡住，因此分身不会自动执行该操作。

## Steam 会话桥接

Steam 只运行在主桌面。分身内同时运行一份 Steam 会和主桌面的 Steam 互相顶替：主桌面再启动 Steam 后无法启动游戏，启动其他游戏会关闭分身内的游戏并让分身内的 Steam 退出登录；分身内的 Steam 一旦退出，流程内重启游戏也会失败。

游戏与 Steam 之间的 IPC 对象（`Steam3Master_SharedMemFile` 等）位于各自会话的 `\Sessions\<ID>\BaseNamedObjects`，所以分身内的游戏默认找不到主桌面的 Steam。模块的 `SessionObjectBridge` 配合 `SteamBridge.ForApp` 预设，在分身内进程里补上这段路径：

1. 发送任务前，主程序确认分身以外有 Steam；没有时经临时任务计划以普通权限运行 `steam.exe -silent`。主程序是管理员进程，直接启动会让 Steam 提权，分身内的受限进程就打不开它的对象。
2. 分身内进程等待 Steam 会话里出现 `Steam3Master_SharedMemFile`（时限 2 分钟），然后在本会话目录下为 Steam 会话中名称含 `steam` 的对象逐个建立同名符号链接。之后每秒补建新出现的对象。
3. 以挂起状态直接创建 `LimbusCompany.exe`，环境变量带 `SteamAppId`、`SteamGameId`。游戏会按自己的 PID 创建 `SteamGameStream_<PID>_mutex-IPCWrapper` 等对象，再由 Steam 打开，所以先为该 PID 建好链接，经链接创建的对象落在 Steam 的会话，然后恢复进程。
4. 链接是临时对象，句柄由分身内进程持有，进程退出或分身注销时随之消失。流程内重启游戏重复第 3 步，不需要分身内有 Steam。

受限令牌可以在本会话目录下建立链接，不需要管理员权限。分身内检测到 Steam 时停止发送任务，提示退出。

## 启动

1. 启动命名管道，管道只授权当前用户 SID 并拒绝网络登录。
2. 在 HKLM 和 HKCU 设置 Explorer 的 `DisableLocalMachineRun`、`DisableCurrentUserRun` 及其 RunOnce 策略，抑制分身登录时重放自启动项。build 26300 上只有 HKLM 的值生效，它同时拦住 Run 项和打包应用的启动任务；HKCU 的值与既有抑制标记保持一致。主会话的 explorer 只在启动时读取这些策略。登录触发的计划任务不走 explorer，例如 PowerToys，所以同时临时禁用 `\Microsoft` 以外、对当前用户或所有用户生效的登录任务（`LogonTaskGuard.cs`）。服务账户任务运行在会话 0，不进入分身，不处理。禁用只阻止新实例，主桌面已在运行的实例不受影响；窗口期内这些任务的其他触发器也不会触发。服务拉起的进程不受抑制。
3. 启动宿主。宿主 `rdp-connected` 上报会话 ID 后，主程序核对 `WTSGetChildSessionId` 的返回值，不一致时清理并报错。
4. 180 秒后恢复策略：explorer 在登录后约 10 秒才处理启动项，最后一项在约 45 秒时启动，不能在分身就绪时恢复。恢复动作幂等。HKCU 的标记文件为 `.autorun-guard.json`，HKLM 的标记文件是 `.autorun-guard-machine.json`，被禁用的任务记录在 `.autorun-guard-tasks.json`。崩溃遗留的抑制由下一次启动恢复；HKLM 和任务部分要等下一次以管理员身份运行，在此之前重新登录 Windows 时主桌面的自启动项和登录任务不会运行。
5. 通过临时任务计划的 `RunEx`（`TASK_RUN_USE_SESSION_ID`）把分身内进程投递到目标会话，等运行实例离开排队后删除任务定义。
6. 分身内进程用短静音打开 RDP 的重定向音频端点，然后上报 `ready`。

连接时限 120 秒。首次连接失败时宿主自动重试三次。

## 任务

任务配置写入 `<数据根>/clone/requests/`，管道只传路径。分身内进程读取后删除；任务计划启动的进程不继承环境变量，数据根通过 `--data-root` 显式传入，证据路径规则与主桌面相同。

分身内进程回报四类消息：筛选后的运行事件、约每秒一帧的缩小 JPEG 预览（宽 800，放不进消息上限时丢弃）、队伍轮换（应用消息 `mirror-queue`）、任务结果。任务流程不等待管道；管道积压时只丢预览帧，事件和结果不丢。完整事件和帧保存在分身内进程写入的 `recordings/`。队伍轮换由主程序写回配置，配置只有一个写入者。

## 停止与退出

停止按钮和 Esc 向分身内进程发送 `stop`，任务按主桌面的协作式规则结束并回报结果。30 秒内没有结果时界面解除运行状态并报错，控制器保持运行中，不接受新任务，可以“停止并注销”。启动阶段取消时直接注销本次创建的会话；注销会取消所有尚在等待该次启动就绪的调用。

“停止并注销”依次停止任务（3 秒）、退出分身内进程、通知宿主注销，然后轮询直到 `WTSGetChildSessionId` 不再返回会话，时限 30 秒。Windows 未确认注销时保持错误状态并保留宿主；确认后结束宿主，宿主仍未退出时显示错误，等它退出后自动回到空闲。同一用户同时只能有一个程序持有分身，锁在会话确认释放后才放开。

关闭主窗口时走同一路径，总时长不超过 5 秒。超时后主程序直接退出；管道断开后，宿主自行注销，分身内进程取消任务并退出。

## 分身窗口

宿主的标题和图标由 AAALC 经 `--title`、`--icon` 传入（图标随构建复制为 `clone-host/AAALC.ico`），配色在模块的 `HostPalette.cs`。标题栏底色只有 Windows 11 支持，旧系统退回深色标题栏。工具栏的“声音”“输入”与页面开关双向同步，两边都显示实际生效的状态：静音失败时开关回到开启，隐藏窗口时声音显示为关闭。关闭输入时焦点移出 RDP 控件，视图外框改为警示色。关闭窗口只隐藏，不注销。

页面的“声音”“输入”在未连接时是下次启动的偏好，保存在设置里；默认关闭输入，避免误触打断自动化。连接后切换开关会同时更新偏好。RDP 客户端忽略子会话程序产生的鼠标位置更新；关闭时等待已缓冲音频停止，再恢复宿主音量。

协议消息见模块 README。宿主回报 `tool-state <mute|input> <请求> <实际>`，协议版本 2；版本不一致的进程会被拒绝。

## 文件

| 路径 | 内容 |
|---|---|
| `<数据根>/clone/logs/root-日期.log` | 主程序状态变化、宿主诊断 |
| `<数据根>/clone/logs/worker-日期.log` | 分身内进程的启动与异常 |
| `<数据根>/clone/logs/host-startup-error.txt` | 宿主构造期崩溃 |
| `%LOCALAPPDATA%/DesktopClone/` | 启用标记、自启动抑制记录、跨程序的生命周期锁；旧位置 `%LOCALAPPDATA%/AALC/desktop-clone/` 仍会读取以恢复遗留状态 |

设置保存在 `settings.json` 的 `DesktopClone` 字段。

## 验证范围

`modules/DesktopClone/tests` 用假实现覆盖状态机、拒绝错误会话与错误进程、取消、断连、注销未确认、宿主滞留与僵尸会话，并用真实命名管道验证分帧和对端身份；`tests/AALC.Core.Tests/DesktopCloneTests.cs` 覆盖 AAALC 的结果与事件转换。ActiveX 连接、真实会话归属、任务计划投递、WMI 开启远程桌面和音频只能实机验证。

实机验证用无窗口入口，在管理员终端运行：

```powershell
dotnet run --project src/AALC.Cli -- clone-verify <AAALC.exe 路径> --run
```

`clone-verify` 隐藏启动宿主，不激活窗口，核对静音和输入开关的回显。`--run` 再运行一次只返回主界面的日常，然后运行第二次并在首个事件后停止，最后注销并确认没有残留会话。结果写入 `<数据根>/clone/logs/verify-时间.log`。窗口外观与显示切换不在这个入口的覆盖范围内。

连续镜牢用同样无窗口的入口，同样需要管理员终端：

```powershell
dotnet run --project src/AALC.Cli -- clone-mirror <AAALC.exe 路径> <轮数>
```

`clone-mirror` 使用已保存的镜牢配置并强制领取结算奖励，不写回配置，队伍轮换只记入日志。进度写入 `<数据根>/clone/logs/mirror-时间.log`，最新一帧写入同目录的 `mirror-latest.jpg`。在该目录创建 `stop-mirror` 文件即协作式停止，之后注销。游戏停在上一次未领取的结算页时，领取这份奖励算作第 1 轮。
