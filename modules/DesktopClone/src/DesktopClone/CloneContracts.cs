namespace DesktopClone;

public enum CloneState { Idle, Connecting, LaunchingWorker, Ready, Running, Stopping, Error }
public enum CloneCheckStatus { Passed, Warning, Failed }
/// <summary>检查项的类别，界面按类别筛选，不依赖显示名。</summary>
public enum CloneCheckKind { General, RemoteControl, Application }

/// <param name="Muted">实际生效的静音状态，由宿主回报；窗口隐藏时自动静音也计入。</param>
/// <param name="MuteRequested">用户要求的静音状态。</param>
/// <param name="InputBlocked">实际生效的输入阻止状态。</param>
public sealed record CloneSnapshot(CloneState State, string Status, int? SessionId, bool IsActive,
    bool WindowVisible, bool Muted, bool InputBlocked, bool MuteRequested = false);

public sealed record CloneCheckItem(string Name, CloneCheckStatus Status, string Detail, CloneCheckKind Kind = CloneCheckKind.General);

public sealed record CloneCompatibility(IReadOnlyList<CloneCheckItem> Items, bool NeedsElevation = false, bool CanEnableRemoteDesktop = false)
{
    public bool Supported => Items.All(item => item.Status != CloneCheckStatus.Failed);
    public IEnumerable<string> Warnings => Items.Where(item => item.Status == CloneCheckStatus.Warning).Select(item => item.Detail);
}

/// <param name="Id">WTSGetChildSessionId 返回的会话。</param>
/// <param name="Stale">系统仍返回该 ID，但会话已不存在，只有注销 Windows 才能清除。</param>
public sealed record ChildSessionProbe(int? Id, bool Stale = false);

public sealed record CloneHostStart(string PipeName, int Width, int Height, int RdpPort, bool Show);
public sealed record CloneWorkerStart(int SessionId, string PipeName);
/// <param name="BlockInput">就绪后立即阻止用户输入，避免误触打断自动化。</param>
public sealed record CloneStartOptions(bool ShowWindow = true, bool EnableRemoteDesktop = false, bool SuppressAutoruns = true,
    bool Muted = false, bool BlockInput = false);

public sealed class CloneException(string message, Exception? inner = null) : Exception(message, inner);

public enum CloneRunOutcome { Completed, Failed, Cancelled }

/// <param name="Payload">分身内进程回传的应用数据，模块不解释。</param>
public sealed record CloneRunResult(CloneRunOutcome Outcome, string Reason, string Payload = "");

public interface ICloneHostProcess : IDisposable
{
    int Id { get; }
    bool HasExited { get; }
    int ExitCode { get; }
    Task WaitForExitAsync(CancellationToken cancellationToken);
    void Terminate();
}

/// <summary>分身生命周期用到的全部系统效果。</summary>
public interface ICloneSystem
{
    string HostCrashLogPath { get; }
    CloneCompatibility CheckCompatibility(int? ownedSessionId);
    ChildSessionProbe ProbeChildSession();
    bool ChildSessionsEnabled { get; }
    void EnableChildSessions();
    void EnableRemoteDesktop(CancellationToken cancellationToken);
    int RdpPort { get; }
    IReadOnlyList<string> SuppressAutoruns();
    void RestoreAutoruns();
    void LogoffChildSession(int sessionId);
    ICloneHostProcess StartHost(CloneHostStart start);
    void LaunchWorker(CloneWorkerStart start, CancellationToken cancellationToken);
    /// <summary>取得同一用户下的分身生命周期锁；同一时间只能有一个分身。拿不到时返回 null。</summary>
    IDisposable? TryAcquireLifecycle();
}

public interface ICloneConnection
{
    string? Role { get; set; }
    int PeerProcessId { get; }
    int PeerSessionId { get; }
    ValueTask SendAsync(TimeSpan timeout, params string[] parts);
    void Close();
}

public interface ICloneTransport : IDisposable
{
    string PipeName { get; }
    int CurrentSessionId { get; }
    void Start(Action<ICloneConnection, string[]> onMessage, Action<ICloneConnection> onDisconnect);
}

/// <summary>接收分身内进程在任务期间回传的数据。回调在管道线程上执行，抛出的异常只记日志。</summary>
public interface ICloneRunObserver
{
    void OnEvent(string payload);
    void OnFrame(long id, byte[] jpeg);
    void OnMessage(string kind, string payload);
}

public sealed record CloneTimings
{
    public TimeSpan Connection { get; init; } = TimeSpan.FromSeconds(120);
    /// <summary>explorer 在登录后约 10 秒才处理启动项，恢复不能挂在分身就绪上。</summary>
    public TimeSpan AutorunRestore { get; init; } = TimeSpan.FromSeconds(180);
    public TimeSpan RunStop { get; init; } = TimeSpan.FromSeconds(30);
    public TimeSpan SessionStop { get; init; } = TimeSpan.FromSeconds(3);
    public TimeSpan WorkerExit { get; init; } = TimeSpan.FromSeconds(.75);
    public TimeSpan HostLogoff { get; init; } = TimeSpan.FromSeconds(4);
    /// <summary>失败清理和启动取消时的注销时限。</summary>
    public TimeSpan Cleanup { get; init; } = TimeSpan.FromSeconds(8);
    /// <summary>终止宿主后等待它退出的时限，不受注销总时限约束。</summary>
    public TimeSpan HostTerminate { get; init; } = TimeSpan.FromSeconds(1.5);
    public TimeSpan Send { get; init; } = TimeSpan.FromSeconds(1);
    public TimeSpan Poll { get; init; } = TimeSpan.FromSeconds(.1);
}

/// <param name="BeforeRun">每次发送任务前调用，参数为分身会话 ID；抛出 <see cref="CloneException"/> 可拒绝本次任务。</param>
public sealed record CloneControllerOptions
{
    public CloneTimings Timings { get; init; } = new();
    public int DesktopWidth { get; init; } = 1920;
    public int DesktopHeight { get; init; } = 1080;
    public Func<int, CancellationToken, Task>? BeforeRun { get; init; }
}
