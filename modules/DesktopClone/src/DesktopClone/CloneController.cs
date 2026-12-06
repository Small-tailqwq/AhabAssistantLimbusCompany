using System.Diagnostics;
using System.Globalization;

namespace DesktopClone;

/// <summary>
/// 主程序一侧的分身生命周期：启动 RDP 宿主、确认 Child Session 归属、把任务交给分身内进程，
/// 停止时依次停任务、退进程、注销会话。状态只在 <c>gate</c> 内改变，事件在锁外发出。
/// </summary>
public sealed class CloneController : IDisposable
{
    private readonly Lock gate = new();
    private readonly ICloneSystem system;
    private readonly ICloneTransport transport;
    private readonly CloneControllerOptions options;
    private readonly CloneTimings timings;
    private readonly Action<string> log;
    private readonly SemaphoreSlim shutdownLock = new(1, 1);
    private CloneState state;
    private string status = "";
    private int? sessionId;
    // 宿主上报、尚未确认归属的会话；连接超时清理时按本程序所有处理。
    private int? candidateSessionId;
    private ICloneConnection? host;
    private ICloneConnection? worker;
    private ICloneHostProcess? hostProcess;
    private IDisposable? lifecycle;
    private CloneStartOptions startOptions = new();
    private TaskCompletionSource? ready;
    private TaskCompletionSource loggedOff = NewSignal();
    private TaskCompletionSource workerGone = NewSignal();
    private CancellationTokenSource startup = new();
    private Task launchingHost = Task.CompletedTask;
    private Task launchingWorker = Task.CompletedTask;
    private ActiveRun? run;
    private bool expectedShutdown;
    // 会话已释放、只差宿主退出；宿主退出后回到空闲并释放生命周期锁。
    private bool awaitingHost;
    // 失败清理期间保存原因，清理结束后作为错误状态显示；不为空时拒绝新的启动。
    private string? failure;
    private bool windowVisible;
    private bool muted;
    private bool muteRequested;
    private bool inputBlocked;
    private Timer? connectionTimer;
    private Timer? autorunTimer;
    private bool transportStarted;
    private bool disposed;

    private sealed class ActiveRun(ICloneRunObserver observer)
    {
        public ICloneRunObserver Observer { get; } = observer;
        public TaskCompletionSource<CloneRunResult> Result { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    public CloneController(ICloneSystem system, ICloneTransport transport, Action<string> log, CloneControllerOptions? options = null)
    {
        this.system = system;
        this.transport = transport;
        this.log = log;
        this.options = options ?? new();
        timings = this.options.Timings;
        RecoverAutoruns();
    }

    public event Action? Changed;

    public CloneSnapshot Snapshot
    {
        get
        {
            lock (gate)
            {
                var active = IsActive;
                return new(state, status, sessionId, active, windowVisible && active, muted && active, inputBlocked && active, muteRequested && active);
            }
        }
    }

    private bool IsActive => sessionId is not null || host is not null || worker is not null || hostProcess is not null
        || !launchingHost.IsCompleted || !launchingWorker.IsCompleted;

    private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private void SetState(CloneState value, string text)
    {
        state = value;
        status = text;
        log($"state={value} {text}");
    }

    private void Notify() => Changed?.Invoke();

    /// <summary>崩溃遗留的自启动抑制由下一次启动恢复；另一个程序正持有分身时不动它的抑制。</summary>
    private void RecoverAutoruns()
    {
        IDisposable? held;
        try { held = system.TryAcquireLifecycle(); }
        catch (Exception exception)
        {
            log($"检查分身生命周期锁失败：{exception.Message}");
            return;
        }
        if (held is null) return;
        using (held) RestoreAutorunsQuietly();
    }

    /// <summary>启动分身并等到分身内进程就绪。发起者取消时注销本次创建的会话；加入已有启动的调用方取消只放弃等待。</summary>
    public async Task StartAsync(CloneStartOptions start, CancellationToken cancellationToken)
    {
        Task waiting;
        var creator = false;
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            switch (state)
            {
                case CloneState.Ready or CloneState.Running: return;
                case CloneState.Stopping: throw new CloneException("桌面分身正在停止，请等待注销完成后重试");
                case CloneState.Connecting or CloneState.LaunchingWorker: waiting = ready!.Task; break;
                default:
                    if (failure is not null) throw new CloneException("桌面分身正在清理上一次失败，请稍候重试");
                    if (IsActive) throw new CloneException("桌面分身仍有残留会话，请先停止并注销");
                    lifecycle ??= system.TryAcquireLifecycle() ?? throw new CloneException("另一个程序正在使用桌面分身");
                    creator = true;
                    startup.Dispose();
                    startup = new();
                    ready = NewSignal();
                    loggedOff = NewSignal();
                    workerGone = NewSignal();
                    expectedShutdown = false;
                    candidateSessionId = null;
                    muted = muteRequested = inputBlocked = false;
                    startOptions = start;
                    windowVisible = start.ShowWindow;
                    SetState(CloneState.Connecting, "正在创建 Windows Child Session");
                    connectionTimer = new(_ => OnConnectionTimeout(), null, timings.Connection, Timeout.InfiniteTimeSpan);
                    var token = startup.Token;
                    launchingHost = Task.Run(() => LaunchHost(start, token), CancellationToken.None);
                    _ = launchingHost.ContinueWith(_ => Notify(), TaskScheduler.Default);
                    waiting = ready.Task;
                    break;
            }
        }
        Notify();
        try { await waiting.WaitAsync(cancellationToken); }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            if (creator) await ShutdownAsync(timings.Cleanup);
            throw;
        }
    }

    private void LaunchHost(CloneStartOptions start, CancellationToken token)
    {
        var process = default(ICloneHostProcess);
        try
        {
            token.ThrowIfCancellationRequested();
            if (start.EnableRemoteDesktop) system.EnableRemoteDesktop(token);
            var compatibility = system.CheckCompatibility(null);
            if (!compatibility.Supported)
                throw new CloneException(string.Join("；", compatibility.Items.Where(item => item.Status == CloneCheckStatus.Failed).Select(item => item.Detail)));
            foreach (var warning in compatibility.Warnings) log($"warning {warning}");
            lock (gate)
            {
                if (!transportStarted)
                {
                    transport.Start(OnMessage, OnDisconnect);
                    transportStarted = true;
                }
            }
            if (!system.ChildSessionsEnabled)
            {
                system.EnableChildSessions();
                throw new CloneException("Windows Child Session 已成功启用。请注销 Windows 并重新登录一次，使免凭据登录生效；重新登录后无需再次设置。");
            }
            if (start.SuppressAutoruns)
            {
                try { foreach (var task in system.SuppressAutoruns()) log($"未能禁用登录任务：{task}"); }
                catch (Exception exception)
                {
                    RestoreAutorunsQuietly();
                    log($"抑制登录自启动失败，分身将带自启动运行：{exception.Message}");
                }
            }
            token.ThrowIfCancellationRequested();
            process = system.StartHost(new(transport.PipeName, options.DesktopWidth, options.DesktopHeight, system.RdpPort, start.ShowWindow));
            bool orphaned;
            lock (gate)
            {
                // 停止流程已经结束时没有人会再回收这个宿主。
                orphaned = token.IsCancellationRequested && state is CloneState.Idle or CloneState.Error;
                if (!orphaned) hostProcess = process;
            }
            if (orphaned)
            {
                process.Terminate();
                process.Dispose();
                RestoreAutorunsQuietly();
                return;
            }
            _ = MonitorHostAsync(process);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            if (process is null) RestoreAutorunsQuietly();
        }
        catch (Exception exception)
        {
            RestoreAutorunsQuietly();
            if (!token.IsCancellationRequested) Fail(exception is CloneException ? exception.Message : $"启动桌面分身失败：{exception.Message}");
        }
    }

    private async Task MonitorHostAsync(ICloneHostProcess process)
    {
        await process.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false);
        var exitCode = process.ExitCode;
        bool unexpected;
        IDisposable? released = null;
        lock (gate)
        {
            var current = hostProcess == process;
            if (current)
            {
                hostProcess = null;
                if (host?.PeerProcessId == process.Id) host = null;
            }
            unexpected = current && !expectedShutdown && state is not (CloneState.Idle or CloneState.Error);
            if (current && awaitingHost && !IsActive)
            {
                awaitingHost = false;
                SetState(CloneState.Idle, "桌面分身已停止");
                released = lifecycle;
                lifecycle = null;
            }
        }
        released?.Dispose();
        process.Dispose();
        if (unexpected) FailAndCleanup($"RDP 宿主意外退出（exit={exitCode}），详情见 {system.HostCrashLogPath}");
        Notify();
    }

    private void OnConnectionTimeout()
    {
        lock (gate)
        {
            if (state is not (CloneState.Connecting or CloneState.LaunchingWorker)) return;
        }
        FailAndCleanup($"桌面分身在 {timings.Connection.TotalSeconds:0} 秒内未完成登录。若出现凭据窗口，请注销 Windows 后重新登录再试");
    }

    private void Fail(string message)
    {
        ActiveRun? active;
        TaskCompletionSource? starting;
        lock (gate)
        {
            connectionTimer?.Dispose();
            connectionTimer = null;
            SetState(CloneState.Error, message);
            active = run;
            run = null;
            starting = ready;
            ready = null;
        }
        starting?.TrySetException(new CloneException(message));
        active?.Result.TrySetResult(new(CloneRunOutcome.Failed, message));
        Notify();
    }

    private void FailAndCleanup(string message)
    {
        lock (gate)
        {
            if (state is CloneState.Idle or CloneState.Stopping || failure is not null) return;
            if (state == CloneState.Error && startup.IsCancellationRequested) return;
            startup.Cancel();
            failure = message;
        }
        Fail(message);
        _ = Task.Run(() => ShutdownAsync(timings.Cleanup)).ContinueWith(task => log($"失败清理异常：{task.Exception}"),
            CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
    }

    /// <summary>把任务交给分身内进程。取消只发送停止请求，由分身内进程协作结束并回报结果。</summary>
    /// <param name="request">交给分身内进程的应用数据，模块不解释。</param>
    public async Task<CloneRunResult> RunAsync(string request, ICloneRunObserver observer, CancellationToken cancellationToken)
    {
        ActiveRun active;
        ICloneConnection connection;
        int child;
        lock (gate)
        {
            if (state != CloneState.Ready || worker is null || sessionId is null) throw new CloneException("桌面分身尚未就绪");
            child = sessionId.Value;
        }
        if (options.BeforeRun is { } before) await before(child, cancellationToken);
        lock (gate)
        {
            if (state != CloneState.Ready || worker is null) throw new CloneException("桌面分身尚未就绪");
            active = run = new(observer);
            connection = worker;
            SetState(CloneState.Running, "分身任务运行中");
        }
        Notify();
        try { await connection.SendAsync(timings.Send, "run", CloneProtocol.Encode(request)); }
        catch (Exception exception) when (exception is IOException or OperationCanceledException or ObjectDisposedException)
        {
            FailAndCleanup($"发送分身任务失败：{exception.Message}");
            return await WaitForResultAsync(active, timings.Cleanup + timings.RunStop);
        }
        await using var registration = cancellationToken.Register(() => _ = RequestStopAsync(connection));
        var cancelled = Task.Delay(Timeout.Infinite, cancellationToken);
        if (await Task.WhenAny(active.Result.Task, cancelled) == active.Result.Task) return await active.Result.Task;
        // 窗口关闭、用户再次操作都不能被一个不回应的分身卡住；状态保持运行中，确认前不接受新任务。
        var result = await WaitForResultAsync(active, timings.RunStop);
        if (result.Outcome == CloneRunOutcome.Failed && !active.Result.Task.IsCompleted)
        {
            lock (gate)
            {
                if (run == active && state == CloneState.Running) SetState(CloneState.Running, result.Reason);
            }
            Notify();
        }
        return result;
    }

    private static async Task<CloneRunResult> WaitForResultAsync(ActiveRun active, TimeSpan timeout)
    {
        try { return await active.Result.Task.WaitAsync(timeout); }
        catch (TimeoutException) { return new(CloneRunOutcome.Failed, "分身任务未确认停止，请停止并注销分身"); }
    }

    private async Task RequestStopAsync(ICloneConnection connection)
    {
        lock (gate)
        {
            if (state == CloneState.Running) SetState(CloneState.Running, "正在请求分身任务安全停止");
        }
        Notify();
        try { await connection.SendAsync(timings.Send, "stop"); }
        catch (Exception exception) when (exception is IOException or OperationCanceledException or ObjectDisposedException)
        {
            log($"请求分身任务停止失败：{exception.Message}");
        }
    }

    public void ShowWindow(bool visible) => SendHost(visible ? "show" : "hide");
    public void SetMuted(bool value) => SendHost("tool-set", "mute", value ? "1" : "0");
    public void SetInputBlocked(bool value) => SendHost("tool-set", "input", value ? "1" : "0");

    private void SendHost(params string[] parts)
    {
        ICloneConnection? connection;
        lock (gate) connection = host;
        if (connection is null)
        {
            // 开关已经乐观切换，通知界面按快照回滚。
            Notify();
            return;
        }
        _ = SendQuietlyAsync(connection, parts);
    }

    private async Task SendQuietlyAsync(ICloneConnection connection, string[] parts)
    {
        try { await connection.SendAsync(timings.Send, parts); }
        catch (Exception exception) when (exception is IOException or OperationCanceledException or ObjectDisposedException)
        {
            log($"发送 {parts[0]} 失败：{exception.Message}");
            Notify();
        }
    }

    /// <summary>停止任务、退出分身内进程并注销会话；只有确认 Child Session 消失才回到空闲。</summary>
    public async Task<bool> ShutdownAsync(TimeSpan timeout)
    {
        var started = Stopwatch.GetTimestamp();
        TimeSpan Remaining(TimeSpan? limit = null)
        {
            var left = timeout - Stopwatch.GetElapsedTime(started);
            if (left < TimeSpan.Zero) left = TimeSpan.Zero;
            return limit is { } value && value < left ? value : left;
        }
        if (!await shutdownLock.WaitAsync(timeout)) return false;
        try
        {
            ActiveRun? active;
            TaskCompletionSource? starting;
            lock (gate)
            {
                startup.Cancel();
                if (state == CloneState.Idle && !IsActive) return true;
                connectionTimer?.Dispose();
                connectionTimer = null;
                autorunTimer?.Dispose();
                autorunTimer = null;
                expectedShutdown = true;
                active = run;
                starting = ready;
                ready = null;
                SetState(CloneState.Stopping, failure ?? "正在停止分身任务并注销");
            }
            starting?.TrySetException(new CloneException("桌面分身已停止"));
            Notify();
            await WaitQuietlyAsync(launchingHost, Remaining(timings.WorkerExit));
            RestoreAutorunsQuietly();
            await WaitQuietlyAsync(launchingWorker, Remaining(timings.WorkerExit));
            ICloneConnection? workerConnection, hostConnection;
            lock (gate) { workerConnection = worker; hostConnection = host; }
            if (workerConnection is not null)
            {
                if (active is not null)
                {
                    await SendForShutdownAsync(workerConnection, Remaining, "stop");
                    await WaitQuietlyAsync(active.Result.Task, Remaining(timings.SessionStop));
                }
                await SendForShutdownAsync(workerConnection, Remaining, "shutdown");
                await WaitQuietlyAsync(workerGone.Task, Remaining(timings.WorkerExit));
            }
            if (hostConnection is not null)
            {
                await SendForShutdownAsync(hostConnection, Remaining, "logoff");
                await WaitQuietlyAsync(loggedOff.Task, Remaining(timings.HostLogoff));
            }
            await WaitForLogoffAsync(Remaining);
            return await FinishAsync(active, Remaining);
        }
        catch (Exception exception)
        {
            log($"停止分身失败：{exception}");
            lock (gate)
            {
                SetState(CloneState.Error, $"停止分身失败：{exception.Message}");
                expectedShutdown = false;
            }
            Notify();
            return false;
        }
        finally { shutdownLock.Release(); }
    }

    private ChildSessionProbe? TryProbe()
    {
        try { return system.ProbeChildSession(); }
        catch (Exception exception)
        {
            log($"查询 Child Session 失败：{exception.Message}");
            return null;
        }
    }

    private async Task WaitForLogoffAsync(Func<TimeSpan?, TimeSpan> remaining)
    {
        var failureLogged = false;
        while (true)
        {
            var probe = TryProbe();
            int? owned;
            bool hostAlive;
            lock (gate) { owned = sessionId ?? candidateSessionId; hostAlive = hostProcess is not null; }
            if (probe is { Id: null } or { Stale: true } || (probe is not null && owned is null && !hostAlive)) return;
            if (probe?.Id is { } id && id == owned)
            {
                try { system.LogoffChildSession(id); }
                catch (Exception exception)
                {
                    if (!failureLogged) log($"注销 Child Session {id} 失败：{exception.Message}");
                    failureLogged = true;
                }
            }
            var wait = remaining(timings.Poll);
            if (wait <= TimeSpan.Zero) return;
            await Task.Delay(wait);
        }
    }

    /// <summary>会话是否释放与宿主是否退出分开判定：前者清会话字段，后者清宿主字段，两者都完成才回到空闲。</summary>
    private async Task<bool> FinishAsync(ActiveRun? active, Func<TimeSpan?, TimeSpan> remaining)
    {
        var probe = TryProbe();
        ICloneHostProcess? process;
        int? owned;
        lock (gate) { process = hostProcess; owned = sessionId ?? candidateSessionId; }
        // 启动前已确认没有其他会话，这里仍有会话而本程序没有持有任何部分时，它不属于本程序。
        var foreign = owned is null && process is null;
        var stale = probe is { Stale: true } && !foreign;
        var sessionGone = probe is not null && (probe.Id is null || foreign || stale);
        var hostGone = process is null;
        if (process is not null && sessionGone)
        {
            await WaitQuietlyAsync(process.WaitForExitAsync(CancellationToken.None), remaining(timings.WorkerExit));
            if (!process.HasExited)
            {
                process.Terminate();
                await WaitQuietlyAsync(process.WaitForExitAsync(CancellationToken.None), timings.HostTerminate);
            }
            hostGone = process.HasExited;
        }
        var launching = !launchingHost.IsCompleted || !launchingWorker.IsCompleted;
        var stopped = sessionGone && hostGone && !stale && !launching;
        IDisposable? released = null;
        lock (gate)
        {
            if (sessionGone)
            {
                worker = null;
                sessionId = null;
                candidateSessionId = null;
                run = null;
                ready = null;
                windowVisible = false;
                muted = muteRequested = inputBlocked = false;
            }
            if (hostGone && hostProcess == process)
            {
                host = null;
                hostProcess = null;
            }
            string? problem = null;
            if (stale) problem = $"Child Session {probe!.Id} 已失效，系统无法清除，请注销 Windows 后重试";
            else if (probe is null) problem = "无法查询 Child Session 状态，请稍后再次停止";
            else if (!sessionGone) problem = "Windows 尚未确认 Child Session 已注销，请再次停止";
            else if (!hostGone) problem = "RDP 宿主未退出，请再次停止";
            else if (launching) problem = "启动步骤仍在进行，请稍后再次停止";
            if (stopped)
            {
                if (failure is not null) SetState(CloneState.Error, failure);
                else SetState(CloneState.Idle, "桌面分身已停止");
                released = lifecycle;
                lifecycle = null;
            }
            else SetState(CloneState.Error, failure is null ? problem! : $"{problem}。最初的错误：{failure}");
            awaitingHost = !stopped && failure is null && sessionGone && !hostGone && !stale && !launching;
            expectedShutdown = false;
            failure = null;
        }
        released?.Dispose();
        active?.Result.TrySetResult(sessionGone ? new(CloneRunOutcome.Cancelled, "桌面分身已注销") : new(CloneRunOutcome.Failed, "桌面分身未确认注销"));
        Notify();
        return stopped;
    }

    private async Task SendForShutdownAsync(ICloneConnection connection, Func<TimeSpan?, TimeSpan> remaining, string command)
    {
        var timeout = remaining(timings.HostLogoff);
        if (timeout <= TimeSpan.Zero) return;
        try { await connection.SendAsync(timeout, command); }
        catch (Exception exception) when (exception is IOException or OperationCanceledException or ObjectDisposedException)
        {
            log($"停止时发送 {command} 失败：{exception.Message}");
            connection.Close();
        }
    }

    private static async Task WaitQuietlyAsync(Task task, TimeSpan timeout)
    {
        try { await task.WaitAsync(timeout); }
        catch (TimeoutException) { }
        catch (Exception) when (task.IsCompleted) { }
    }

    private void RestoreAutorunsQuietly()
    {
        try { system.RestoreAutoruns(); }
        catch (Exception exception)
        {
            log($"恢复登录自启动策略失败：{exception.Message}");
        }
    }

    /// <summary>单条消息处理失败只记日志，不拆掉整个分身。</summary>
    private void OnMessage(ICloneConnection connection, string[] message)
    {
        try
        {
            if (connection.Role is null) HandleHello(connection, message);
            else if (connection.Role == CloneProtocol.HostRole)
            {
                lock (gate) { if (connection != host) return; }
                HandleHost(message);
            }
            else if (connection.Role == CloneProtocol.WorkerRole)
            {
                lock (gate) { if (connection != worker) return; }
                HandleWorker(message);
            }
        }
        catch (Exception exception)
        {
            log($"处理 {connection.Role ?? "未认证"} 消息 {message[0]} 失败：{exception}");
        }
    }

    private void HandleHello(ICloneConnection connection, string[] message)
    {
        if (message is not ["hello", var role, CloneProtocol.Version])
        {
            log($"拒绝管道 hello（协议不匹配）：pid={connection.PeerProcessId} message={string.Join(' ', message.Take(3))}");
            connection.Close();
            return;
        }
        ICloneConnection? previous = null;
        var accepted = false;
        lock (gate)
        {
            if (role == CloneProtocol.HostRole && state == CloneState.Connecting && connection.PeerSessionId == transport.CurrentSessionId
                && (hostProcess is null || hostProcess.Id == connection.PeerProcessId))
            {
                previous = host;
                host = connection;
                accepted = true;
            }
            else if (role == CloneProtocol.WorkerRole && state == CloneState.LaunchingWorker && sessionId is { } child && connection.PeerSessionId == child)
            {
                previous = worker;
                worker = connection;
                accepted = true;
            }
        }
        if (!accepted)
        {
            log($"拒绝管道 hello：role={role} pid={connection.PeerProcessId} session={connection.PeerSessionId}");
            connection.Close();
            return;
        }
        connection.Role = role;
        log($"管道已连接：role={role} pid={connection.PeerProcessId} session={connection.PeerSessionId}");
        if (previous is not null && previous != connection) previous.Close();
    }

    private bool IsStopping
    {
        get
        {
            lock (gate) return expectedShutdown || startup.IsCancellationRequested || state == CloneState.Stopping;
        }
    }

    private static int? ParseSession(string value) =>
        int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var id) ? id : null;

    private void HandleHost(string[] message)
    {
        switch (message)
        {
            case ["rdp-retrying" or "rdp-failed" or "rdp-disconnected" or "error", ..] when IsStopping:
                log($"停止期间忽略宿主消息：{message[0]}");
                break;
            case ["rdp-connected", var reported]: OnRdpConnected(reported); break;
            case ["shown"]: SetVisible(true); break;
            case ["hidden"]: SetVisible(false); break;
            case ["tool-state", var tool and ("mute" or "input"), var requested and ("0" or "1"), var effective and ("0" or "1")]:
                lock (gate)
                {
                    if (tool == "mute")
                    {
                        muteRequested = requested == "1";
                        muted = effective == "1";
                    }
                    else inputBlocked = effective == "1";
                }
                Notify();
                break;
            case ["logged-off"]: loggedOff.TrySetResult(); break;
            case ["rdp-diagnostic", "candidate-session-id", var value, ..]:
                lock (gate) candidateSessionId = ParseSession(value) ?? candidateSessionId;
                log($"host candidate-session-id={value}");
                break;
            case ["rdp-diagnostic", var key, var value, ..]: log($"host {key}={value}"); break;
            case ["rdp-transport-connected"]:
                lock (gate)
                {
                    if (state == CloneState.Connecting && !startup.IsCancellationRequested)
                        SetState(CloneState.Connecting, "RDP 已连接，正在等待 Windows 完成登录");
                }
                Notify();
                break;
            case ["rdp-login-complete"]: log("RDP 登录完成"); break;
            case ["rdp-retrying", var attempt, var delay, var stage, var code, var extended, var description, ..]:
                log($"RDP 首次连接失败，{delay} 秒后重试（{attempt}/3，stage={stage}，code={code}，extended={extended}）：{CloneProtocol.Decode(description)}");
                lock (gate) SetState(CloneState.Connecting, $"桌面分身首次初始化尚未完成，{delay} 秒后自动重试（{attempt}/3）");
                Notify();
                break;
            case ["rdp-failed", var stage, var code, var extended, var description, ..]:
                FailAndCleanup($"RDP 连接失败（stage={stage}，code={code}，extended={extended}）：{CloneProtocol.Decode(description)}");
                break;
            case ["rdp-disconnected", ..]:
                FailAndCleanup($"RDP 意外断开（reason={(message.Length > 1 ? message[1] : "unknown")}）");
                break;
            case ["error", var text]: FailAndCleanup(CloneProtocol.Decode(text)); break;
            default: log($"忽略未知宿主消息：{message[0]}"); break;
        }
    }

    private void SetVisible(bool visible)
    {
        lock (gate) windowVisible = visible;
        Notify();
    }

    private void OnRdpConnected(string reported)
    {
        if (ParseSession(reported) is not { } id)
        {
            FailAndCleanup($"RDP 宿主上报了无效的 Child Session ID：{reported}");
            return;
        }
        var actual = TryProbe();
        ICloneConnection? hostConnection;
        bool stopping;
        lock (gate)
        {
            hostConnection = host;
            stopping = IsStopping;
            if (stopping && actual?.Id == id) sessionId = id;
        }
        if (stopping)
        {
            if (hostConnection is not null) _ = SendQuietlyAsync(hostConnection, ["logoff"]);
            return;
        }
        if (actual?.Id != id)
        {
            FailAndCleanup($"RDP 宿主上报了错误的 Child Session：reported={id}，actual={actual?.Id.ToString() ?? "查询失败"}");
            return;
        }
        lock (gate)
        {
            sessionId = id;
            candidateSessionId = null;
            SetState(CloneState.LaunchingWorker, $"Child Session {id} 已连接，正在启动分身内进程");
            autorunTimer?.Dispose();
            autorunTimer = new(_ => RestoreAutorunsQuietly(), null, timings.AutorunRestore, Timeout.InfiniteTimeSpan);
            var token = startup.Token;
            launchingWorker = Task.Run(() => LaunchWorker(id, token), CancellationToken.None);
        }
        Notify();
    }

    private void LaunchWorker(int id, CancellationToken token)
    {
        try { system.LaunchWorker(new(id, transport.PipeName), token); }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { log("已取消在 Child Session 启动分身内进程"); }
        catch (Exception exception)
        {
            log(exception.ToString());
            FailAndCleanup($"在 Child Session 启动分身内进程失败：{exception.Message}");
        }
    }

    private void HandleWorker(string[] message)
    {
        ActiveRun? active;
        lock (gate) active = run;
        switch (message)
        {
            case ["ready", ..]: OnWorkerReady(); break;
            case ["audio-prime", var result, var detail]: log($"分身音频端点预热 {result}：{CloneProtocol.Decode(detail)}"); break;
            case ["event", var payload] when active is not null:
                if (CloneProtocol.TryDecode(payload, out var item)) Observe(() => active.Observer.OnEvent(item));
                else log("丢弃无法解码的分身事件");
                break;
            case ["frame", var id, var payload] when active is not null:
                if (long.TryParse(id, NumberStyles.None, CultureInfo.InvariantCulture, out var frameId) && TryBase64(payload) is { } jpeg)
                    Observe(() => active.Observer.OnFrame(frameId, jpeg));
                else log("丢弃格式错误的分身预览帧");
                break;
            case ["message", var kind, var payload] when active is not null:
                if (CloneProtocol.TryDecode(payload, out var body)) Observe(() => active.Observer.OnMessage(kind, body));
                else log($"丢弃无法解码的分身消息 {kind}");
                break;
            case ["result", var outcome, var reason, var payload]:
                var parsed = Enum.TryParse<CloneRunOutcome>(outcome, out var value) && Enum.IsDefined(value);
                if (!parsed) log($"分身任务结果格式错误：{outcome}");
                OnRunResult(active, new(parsed ? value : CloneRunOutcome.Failed, CloneProtocol.Decode(reason), CloneProtocol.Decode(payload)));
                break;
            case ["error", var text]:
                if (IsStopping) log($"停止期间忽略分身内错误：{CloneProtocol.Decode(text)}");
                else FailAndCleanup(CloneProtocol.Decode(text));
                break;
            case ["event" or "frame" or "message", ..]: break;
            default: log($"忽略未知分身内消息：{message[0]}"); break;
        }
    }

    private static byte[]? TryBase64(string value)
    {
        try { return Convert.FromBase64String(value); }
        catch (FormatException) { return null; }
    }

    private void Observe(Action callback)
    {
        try { callback(); }
        catch (Exception exception) { log($"分身观察者处理失败：{exception}"); }
    }

    private void OnWorkerReady()
    {
        TaskCompletionSource? starting;
        CloneStartOptions start;
        lock (gate)
        {
            connectionTimer?.Dispose();
            connectionTimer = null;
            if (IsStopping || state != CloneState.LaunchingWorker) { log("忽略迟到的分身就绪消息"); return; }
            SetState(CloneState.Ready, "分身已就绪");
            starting = ready;
            ready = null;
            start = startOptions;
        }
        if (start.Muted) SetMuted(true);
        if (start.BlockInput) SetInputBlocked(true);
        starting?.TrySetResult();
        Notify();
    }

    private void OnRunResult(ActiveRun? active, CloneRunResult result)
    {
        lock (gate)
        {
            if (run == active) run = null;
            if (state == CloneState.Running)
            {
                SetState(CloneState.Ready, result.Outcome switch
                {
                    CloneRunOutcome.Completed => "分身任务已完成",
                    CloneRunOutcome.Cancelled => "分身任务已停止",
                    _ => $"分身任务已结束：{result.Reason}"
                });
            }
        }
        active?.Result.TrySetResult(result);
        Notify();
    }

    private void OnDisconnect(ICloneConnection connection)
    {
        var workerLost = false;
        var hostLost = false;
        lock (gate)
        {
            if (connection == worker)
            {
                worker = null;
                workerGone.TrySetResult();
                workerLost = !expectedShutdown && state is not (CloneState.Idle or CloneState.Error);
            }
            else if (connection == host)
            {
                host = null;
                hostLost = !expectedShutdown && state is not (CloneState.Idle or CloneState.Error);
            }
        }
        if (workerLost) FailAndCleanup($"分身内进程意外断开（pid={connection.PeerProcessId}）");
        if (hostLost) FailAndCleanup("RDP 宿主连接已断开");
        Notify();
    }

    public void Dispose()
    {
        IDisposable? held;
        lock (gate)
        {
            if (disposed) return;
            disposed = true;
            connectionTimer?.Dispose();
            autorunTimer?.Dispose();
            held = lifecycle;
            lifecycle = null;
        }
        if (held is not null) RestoreAutorunsQuietly();
        held?.Dispose();
        transport.Dispose();
    }
}
