using System.ComponentModel;
using System.Diagnostics;
using System.Net.Sockets;
using System.Security.Principal;
using Microsoft.Win32;

namespace DesktopClone.Windows;

/// <param name="HostExecutable">DesktopClone.Host.exe 的完整路径。</param>
/// <param name="WorkerCommand">分身内进程的启动命令；参数里须包含 <see cref="CloneGuest.Arguments"/>。</param>
/// <param name="LogDirectory">宿主崩溃日志所在目录。</param>
/// <param name="AppName">出现在提示文字和任务计划名里的程序名。</param>
/// <param name="HostTitle">分身窗口标题。</param>
/// <param name="HostIcon">分身窗口图标（.ico）；为空时用默认图标。</param>
/// <param name="ExtraChecks">应用自己的环境检查，参数为当前持有的分身会话。</param>
public sealed record WindowsCloneOptions(
    string HostExecutable,
    Func<CloneWorkerStart, (string Executable, string Arguments, string WorkingDirectory)> WorkerCommand,
    string LogDirectory,
    string AppName = "本程序",
    string HostTitle = "桌面分身",
    string? HostIcon = null,
    Func<int?, IEnumerable<CloneCheckItem>>? ExtraChecks = null);

/// <summary><see cref="ICloneSystem"/> 的 Windows 实现。</summary>
public sealed class WindowsCloneSystem(WindowsCloneOptions options) : ICloneSystem
{
    private const int DefaultRdpPort = 3389;
    private const string TerminalServerKey = @"SYSTEM\CurrentControlSet\Control\Terminal Server";
    private const string TerminalServerPolicyKey = @"SOFTWARE\Policies\Microsoft\Windows NT\Terminal Services";
    private const string RdpKey = TerminalServerKey + @"\WinStations\RDP-Tcp";
    private const string SetupMarker = ".child-sessions-enabled-logon";

    /// <summary>
    /// 能接入或抢占活动桌面的交互式远程控制进程。Child Session 会成为新的活动桌面，
    /// 这些软件可能把远端画面切到分身。常驻后台服务通常无法彻底退出，不列入。
    /// </summary>
    public static IReadOnlyList<(string Process, string Label)> RemoteControlProcesses { get; } =
        [("ToDesk", "ToDesk"), ("GameViewer", "UU远程"), ("GameViewerServer", "UU远程"), ("MuMuRemoteBackend", "MuMu远程")];

    public string HostCrashLogPath => Path.Combine(options.LogDirectory, "host-startup-error.txt");

    public static bool IsElevated
    {
        get
        {
            using var identity = WindowsIdentity.GetCurrent();
            return new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
        }
    }

    public CloneCompatibility CheckCompatibility(int? ownedSessionId)
    {
        var items = new List<CloneCheckItem>();
        void Add(string name, CloneCheckStatus status, string detail, CloneCheckKind kind = CloneCheckKind.General) => items.Add(new(name, status, detail, kind));
        var elevated = IsElevated;

        var (edition, home) = WindowsEdition();
        Add("系统版本", home ? CloneCheckStatus.Failed : CloneCheckStatus.Passed, home ? $"{edition} 不支持 Child Session 远程连接" : edition);
        Add("管理员权限", elevated ? CloneCheckStatus.Passed : CloneCheckStatus.Failed,
            elevated ? "已以管理员身份运行" : $"需要以管理员身份运行{options.AppName}；普通权限连接会留下只能靠注销 Windows 清除的会话");

        var (rdpEnabled, policyManaged) = RemoteDesktopState();
        var port = RdpPort;
        if (!rdpEnabled) Add("远程桌面", CloneCheckStatus.Failed, policyManaged ? "Windows 远程桌面被组策略禁用" : "Windows 远程桌面未开启");
        else if (!IsListening(port)) Add("远程桌面", CloneCheckStatus.Failed, $"RDP 本机端口 {port} 未监听，请检查 Remote Desktop Services");
        else Add("远程桌面", CloneCheckStatus.Passed, $"已开启，端口 {port}");

        try
        {
            if (WasEnabledDuringCurrentLogon()) Add("Child Session", CloneCheckStatus.Failed, "本次登录后才启用，请注销 Windows 并重新登录；不要在凭据窗口中输入密码");
            else if (ChildSessionApi.IsEnabled()) Add("Child Session", CloneCheckStatus.Passed, "已启用");
            else Add("Child Session", CloneCheckStatus.Warning, "未启用，首次启动时启用，之后需要注销 Windows 并重新登录一次");
            var probe = ChildSessionApi.Probe();
            if (probe.Stale) Add("现有会话", CloneCheckStatus.Failed, $"Child Session {probe.Id} 已失效，系统无法清除，请注销 Windows 后重试");
            else if (probe.Id is { } session && session != ownedSessionId)
                Add("现有会话", CloneCheckStatus.Failed, $"检测到不属于本程序的 Child Session {session}，为避免注销其中的程序不会接管");
            else Add("现有会话", CloneCheckStatus.Passed, probe.Id is null ? "无" : $"Child Session {probe.Id}");
        }
        catch (Exception exception) when (exception is Win32Exception or DllNotFoundException or EntryPointNotFoundException)
        {
            Add("Child Session", CloneCheckStatus.Failed, $"Child Session API 不可用：{exception.Message}");
        }

        Add("RDP 宿主", File.Exists(options.HostExecutable) ? CloneCheckStatus.Passed : CloneCheckStatus.Failed,
            File.Exists(options.HostExecutable) ? Path.GetFileName(options.HostExecutable) : $"缺少 {options.HostExecutable}");

        if (options.ExtraChecks is { } extra) items.AddRange(extra(ownedSessionId));

        var remote = RemoteControlProcesses.Where(item => IsRunning(item.Process)).Select(item => item.Label).Distinct().ToArray();
        if (remote.Length > 0)
            Add("远程控制软件", CloneCheckStatus.Warning, $"{string.Join("、", remote)} 正在运行。请先退出，避免远端接入分身", CloneCheckKind.RemoteControl);
        return new(items, !elevated, elevated && !home && !rdpEnabled && !policyManaged);
    }

    private static (string Name, bool Home) WindowsEdition()
    {
        using var key = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion");
        var edition = key?.GetValue("EditionID") as string ?? "";
        var build = key?.GetValue("CurrentBuildNumber") as string ?? "";
        // ProductName 在 Windows 11 上仍写着 Windows 10，以版本号为准。
        var product = (key?.GetValue("ProductName") as string ?? "Windows").Replace("Windows 10", int.TryParse(build, out var number) && number >= 22000 ? "Windows 11" : "Windows 10");
        return ($"{product}（{build}）", edition.StartsWith("Core", StringComparison.OrdinalIgnoreCase));
    }

    private static bool IsRunning(string process)
    {
        var running = Process.GetProcessesByName(process);
        foreach (var item in running) item.Dispose();
        return running.Length > 0;
    }

    public ChildSessionProbe ProbeChildSession() => ChildSessionApi.Probe();
    public bool ChildSessionsEnabled => ChildSessionApi.IsEnabled();
    public IDisposable? TryAcquireLifecycle() => CloneLifecycleLock.TryAcquire();

    /// <summary>先写入本次登录标记再启用：误判只会多要求一次重新登录，反之会对启用前的登录发起连接。</summary>
    public void EnableChildSessions()
    {
        var marker = Path.Combine(CloneStateFiles.Directory, SetupMarker);
        CloneStateFiles.WriteAtomically(marker, ChildSessionApi.CurrentLogonId());
        try { ChildSessionApi.Enable(); }
        catch
        {
            File.Delete(marker);
            throw;
        }
    }

    private static bool WasEnabledDuringCurrentLogon()
    {
        var current = ChildSessionApi.CurrentLogonId();
        foreach (var marker in CloneStateFiles.Candidates(SetupMarker))
        {
            try { if (File.ReadAllText(marker).Trim() == current) return true; }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
        }
        return false;
    }

    public int RdpPort
    {
        get
        {
            using var key = Registry.LocalMachine.OpenSubKey(RdpKey);
            return key?.GetValue("PortNumber") is int port and > 0 and <= 65535 ? port : DefaultRdpPort;
        }
    }

    /// <summary>组策略的 fDenyTSConnections 优先于本地设置。</summary>
    private static (bool Enabled, bool PolicyManaged) RemoteDesktopState()
    {
        using (var policy = Registry.LocalMachine.OpenSubKey(TerminalServerPolicyKey))
            if (policy?.GetValue("fDenyTSConnections") is int denied) return (denied == 0, true);
        using var key = Registry.LocalMachine.OpenSubKey(TerminalServerKey);
        return (key?.GetValue("fDenyTSConnections") is 0, false);
    }

    private static bool IsListening(int port) =>
        System.Net.NetworkInformation.IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpListeners().Any(endpoint => endpoint.Port == port);

    /// <summary>
    /// 通过 WMI 开启远程桌面。分身只经环回地址连接，Windows 防火墙不过滤环回流量，所以不添加防火墙例外，
    /// 远程桌面端口不对网络开放。
    /// </summary>
    public void EnableRemoteDesktop(CancellationToken cancellationToken)
    {
        var (enabled, policyManaged) = RemoteDesktopState();
        if (enabled) return;
        if (policyManaged) throw new CloneException("Windows 远程桌面被组策略禁用，无法开启");
        if (!IsElevated) throw new CloneException("开启 Windows 远程桌面需要管理员权限");
        cancellationToken.ThrowIfCancellationRequested();
        dynamic locator = Activator.CreateInstance(Type.GetTypeFromProgID("WbemScripting.SWbemLocator", true)!)!;
        dynamic service = locator.ConnectServer(".", @"root\CIMV2\TerminalServices");
        dynamic? setting = null;
        var count = 0;
        foreach (var item in service.ExecQuery("SELECT * FROM Win32_TerminalServiceSetting")) { setting = item; count++; }
        if (count != 1) throw new CloneException("Windows 未返回唯一的远程桌面服务配置");
        cancellationToken.ThrowIfCancellationRequested();
        dynamic parameters = setting!.Methods_.Item("SetAllowTSConnections").InParameters.SpawnInstance_();
        parameters.AllowTSConnections = 1;
        parameters.ModifyFirewallException = 0;
        var result = (int)service.ExecMethod_(setting.Path_.Path, "SetAllowTSConnections", parameters).ReturnValue;
        if (result != 0) throw new CloneException($"无法开启 Windows 远程桌面（WMI 错误 {result}），该设置可能受组策略管理");
        if (!RemoteDesktopState().Enabled) throw new CloneException("Windows 未确认远程桌面已经开启，该设置可能受组策略管理");
        var started = Stopwatch.GetTimestamp();
        while (!IsListening(RdpPort))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (Stopwatch.GetElapsedTime(started) > TimeSpan.FromSeconds(5))
                throw new CloneException($"已开启 Windows 远程桌面，但 RDP 本机端口 {RdpPort} 未开始监听");
            Thread.Sleep(100);
        }
    }

    public IReadOnlyList<string> SuppressAutoruns() => AutorunGuard.Suppress();
    public void RestoreAutoruns() => AutorunGuard.Restore();
    public void LogoffChildSession(int sessionId) => ChildSessionApi.Logoff(sessionId);

    public ICloneHostProcess StartHost(CloneHostStart start)
    {
        var information = new ProcessStartInfo(options.HostExecutable)
        {
            UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = Path.GetDirectoryName(options.HostExecutable)!
        };
        var arguments = new List<string>
        {
            "--pipe-name", start.PipeName, "--width", start.Width.ToString(), "--height", start.Height.ToString(),
            "--rdp-port", start.RdpPort.ToString(), "--show", start.Show ? "true" : "false", "--crash-log", HostCrashLogPath,
            "--title", options.HostTitle
        };
        if (options.HostIcon is { Length: > 0 } icon) arguments.AddRange(["--icon", icon]);
        foreach (var argument in arguments) information.ArgumentList.Add(argument);
        Directory.CreateDirectory(options.LogDirectory);
        return new HostProcess(Process.Start(information) ?? throw new CloneException("无法启动 RDP 宿主"));
    }

    public void LaunchWorker(CloneWorkerStart start, CancellationToken cancellationToken)
    {
        var (executable, arguments, directory) = options.WorkerCommand(start);
        SessionLauncher.Launch(executable, arguments, directory, start.SessionId, cancellationToken, TaskPrefix);
    }

    private string TaskPrefix
    {
        get
        {
            var name = new string(options.AppName.Where(char.IsAsciiLetterOrDigit).ToArray());
            return $"{(name.Length > 0 ? name : "App")}-DesktopClone";
        }
    }

    /// <summary>退出码在进程退出时缓存；释放后的查询返回缓存值，不再访问进程对象。</summary>
    private sealed class HostProcess : ICloneHostProcess
    {
        private readonly Process process;
        private readonly Task exited;
        private int exitCode = -1;

        public HostProcess(Process process)
        {
            this.process = process;
            Id = process.Id;
            exited = WatchAsync();
        }

        private async Task WatchAsync()
        {
            try
            {
                await process.WaitForExitAsync().ConfigureAwait(false);
                exitCode = process.ExitCode;
            }
            catch (Exception exception) when (exception is InvalidOperationException or Win32Exception) { }
        }

        public int Id { get; }
        public bool HasExited => exited.IsCompleted;
        public int ExitCode => exitCode;
        public Task WaitForExitAsync(CancellationToken cancellationToken) => exited.WaitAsync(cancellationToken);

        public void Terminate()
        {
            try { process.Kill(); }
            catch (Exception exception) when (exception is InvalidOperationException or Win32Exception) { }
        }

        public void Dispose()
        {
            // 退出监视仍持有进程句柄时不释放，等它完成后再释放。
            if (exited.IsCompleted) process.Dispose();
            else _ = exited.ContinueWith(_ => process.Dispose(), TaskScheduler.Default);
        }
    }
}
