using System.Collections;
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

namespace DesktopClone.Windows.SessionBridge;

/// <summary>描述一个在别的会话里运行、分身内程序需要通过命名对象连接的服务进程。</summary>
/// <param name="ProcessName">服务进程名（不含 .exe）。</param>
/// <param name="ReadyObject">服务就绪后一定存在的对象名，用来判断就绪和选择会话。</param>
/// <param name="Mirrors">需要映射到分身会话的对象名。</param>
/// <param name="ProcessObjects">由被启动的程序按自身 PID 创建、再由服务打开的对象名；必须在程序运行前建好链接。</param>
/// <param name="Environment">启动程序时附加的环境变量。</param>
public sealed record SessionBridgeProfile(
    string ProcessName,
    string ReadyObject,
    Func<string, bool> Mirrors,
    Func<int, IEnumerable<string>> ProcessObjects,
    IReadOnlyDictionary<string, string> Environment);

/// <summary>Steam 预设：分身内的游戏借用主桌面 Steam 的登录。</summary>
public static class SteamBridge
{
    public static SessionBridgeProfile ForApp(string appId) => new(
        "steam",
        "Steam3Master_SharedMemFile",
        name => name.Contains("steam", StringComparison.OrdinalIgnoreCase),
        processId => [$"SteamGameStream_{processId}_mutex-IPCWrapper", $"SteamGameStream_{processId}_mem-IPCWrapper", $"SteamOverlayRunning_{appId}-IPCWrapper"],
        // 与 Steam 启动游戏时相同；游戏据此跳过 RestartAppIfNecessary 并直接连接 Steam。
        new Dictionary<string, string> { ["SteamAppId"] = appId, ["SteamGameId"] = appId });
}

/// <summary>
/// 让分身内的程序使用另一个会话里的服务。命名对象位于各自会话的 BaseNamedObjects，跨会话时程序找不到服务；
/// 这里在本会话目录下建立指向服务会话同名对象的临时符号链接。程序在链接里创建的对象落在服务的会话，
/// 所以程序以挂起状态创建，先为它的 PID 建好链接再恢复。链接随本对象释放或进程退出而消失，受限令牌即可创建。
/// </summary>
public sealed class SessionObjectBridge(SessionBridgeProfile profile, Action<string> log) : IDisposable
{
    private const uint CreateSuspended = 0x4;
    private const uint CreateUnicodeEnvironment = 0x400;
    private static readonly TimeSpan MirrorInterval = TimeSpan.FromSeconds(1);
    private readonly int session = CurrentSession();
    private readonly Lock gate = new();
    private readonly Dictionary<string, nint> links = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<int, string[]> processLinks = [];
    private Timer? timer;
    private int? providerSession;
    private string? lastError;
    private bool disposed;

    /// <summary>等待服务就绪，返回服务所在会话。本会话有服务时优先使用。</summary>
    public async Task<int> WaitForProviderAsync(TimeSpan timeout, Action? waiting, CancellationToken cancellationToken)
    {
        var started = Stopwatch.GetTimestamp();
        var reported = false;
        while (true)
        {
            if (FindProviderSession() is { } found) return found;
            if (Stopwatch.GetElapsedTime(started) > timeout)
                throw new TimeoutException($"{timeout.TotalSeconds:0} 秒内没有检测到可用的 {profile.ProcessName}");
            if (!reported) waiting?.Invoke();
            reported = true;
            await Task.Delay(TimeSpan.FromSeconds(1), cancellationToken);
        }
    }

    private int? FindProviderSession()
    {
        var processes = Process.GetProcessesByName(profile.ProcessName);
        int[] sessions;
        try { sessions = processes.Select(process => process.SessionId).Distinct().OrderBy(id => id == session ? 0 : 1).ToArray(); }
        finally { foreach (var process in processes) process.Dispose(); }
        foreach (var id in sessions)
            if (ObjectNamespace.List(ObjectNamespace.SessionDirectory(id)).Contains(profile.ReadyObject, StringComparer.OrdinalIgnoreCase)) return id;
        return null;
    }

    /// <summary>以挂起状态创建程序，服务在别的会话时先建好链接再恢复。返回进程 ID。</summary>
    public int Launch(string executable, int provider, string arguments = "", string? workingDirectory = null)
    {
        if (!File.Exists(executable)) throw new FileNotFoundException("要启动的程序不存在", executable);
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            var bridged = provider != session;
            if (bridged)
            {
                if (providerSession != provider) CloseLinks();
                providerSession = provider;
                Mirror();
                timer ??= new Timer(_ => MirrorQuietly(), null, MirrorInterval, MirrorInterval);
            }
            return Start(executable, arguments, workingDirectory ?? Path.GetDirectoryName(executable)!, bridged);
        }
    }

    /// <summary>为服务会话里尚未出现在本会话的对象建立链接；本会话已有同名对象的不动。</summary>
    private void Mirror()
    {
        var own = ObjectNamespace.List(ObjectNamespace.SessionDirectory(session)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var name in ObjectNamespace.List(ObjectNamespace.SessionDirectory(providerSession!.Value)))
            if (profile.Mirrors(name) && !own.Contains(name)) Link(name);
    }

    private void MirrorQuietly()
    {
        lock (gate)
        {
            if (disposed || providerSession is null) return;
            try
            {
                Mirror();
                lastError = null;
            }
            catch (Exception exception) when (exception is InvalidOperationException or Win32Exception)
            {
                if (exception.Message != lastError) log($"同步 {profile.ProcessName} 对象失败：{exception.Message}");
                lastError = exception.Message;
            }
        }
    }

    private int Link(string name)
    {
        var status = ObjectNamespace.Link($@"{ObjectNamespace.SessionDirectory(session)}\{name}",
            $@"{ObjectNamespace.SessionDirectory(providerSession!.Value)}\{name}", out var handle);
        if (status == 0) links[name] = handle;
        return status;
    }

    private int Start(string executable, string arguments, string workingDirectory, bool bridged)
    {
        var commandLine = Marshal.StringToHGlobalUni(arguments.Length == 0 ? $"\"{executable}\"" : $"\"{executable}\" {arguments}");
        var environment = Marshal.StringToHGlobalUni(EnvironmentBlock(profile.Environment));
        try
        {
            var startup = new StartupInfo { Size = Marshal.SizeOf<StartupInfo>() };
            if (!CreateProcessW(executable, commandLine, 0, 0, false, CreateSuspended | CreateUnicodeEnvironment, environment,
                    workingDirectory, startup, out var created))
                throw new Win32Exception(Marshal.GetLastWin32Error(), "创建进程失败");
            try
            {
                if (bridged) PrepareProcess(created.ProcessId);
                if (ResumeThread(created.Thread) == uint.MaxValue) throw new Win32Exception(Marshal.GetLastWin32Error(), "恢复进程失败");
                return created.ProcessId;
            }
            catch
            {
                TerminateProcess(created.Process, 1);
                throw;
            }
            finally
            {
                CloseHandle(created.Thread);
                CloseHandle(created.Process);
            }
        }
        finally
        {
            Marshal.FreeHGlobal(environment);
            Marshal.FreeHGlobal(commandLine);
        }
    }

    private void PrepareProcess(int processId)
    {
        PruneExitedProcesses();
        var names = new List<string>();
        foreach (var name in profile.ProcessObjects(processId))
        {
            if (links.ContainsKey(name)) continue;
            var status = Link(name);
            if (status == 0) names.Add(name);
            else if (status != ObjectNamespace.NameCollision)
                throw new InvalidOperationException($"为进程 {processId} 建立链接 {name} 失败：0x{status:X8}");
        }
        processLinks[processId] = [.. names];
        Mirror();
    }

    private void PruneExitedProcesses()
    {
        foreach (var (processId, names) in processLinks.ToArray())
        {
            if (IsAlive(processId)) continue;
            foreach (var name in names)
                if (links.Remove(name, out var handle)) ObjectNamespace.NtClose(handle);
            processLinks.Remove(processId);
        }
    }

    private static bool IsAlive(int processId)
    {
        try
        {
            using var process = Process.GetProcessById(processId);
            return !process.HasExited;
        }
        catch (Exception exception) when (exception is ArgumentException or InvalidOperationException or Win32Exception) { return false; }
    }

    private void CloseLinks()
    {
        foreach (var handle in links.Values) ObjectNamespace.NtClose(handle);
        links.Clear();
        processLinks.Clear();
    }

    internal static string EnvironmentBlock(IReadOnlyDictionary<string, string> extra)
    {
        var variables = System.Environment.GetEnvironmentVariables().Cast<DictionaryEntry>()
            .ToDictionary(entry => (string)entry.Key, entry => entry.Value as string ?? "", StringComparer.OrdinalIgnoreCase);
        foreach (var (key, value) in extra) variables[key] = value;
        var block = new StringBuilder();
        foreach (var (key, value) in variables.OrderBy(pair => pair.Key, StringComparer.OrdinalIgnoreCase))
            block.Append(key).Append('=').Append(value).Append('\0');
        return block.Append('\0').ToString();
    }

    private static int CurrentSession()
    {
        using var process = Process.GetCurrentProcess();
        return process.SessionId;
    }

    public void Dispose()
    {
        lock (gate)
        {
            if (disposed) return;
            disposed = true;
            timer?.Dispose();
            CloseLinks();
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct StartupInfo
    {
        public int Size;
        public nint Reserved, Desktop, Title;
        public int X, Y, Width, Height, CountCharsX, CountCharsY, FillAttribute, Flags;
        public short ShowWindow, Reserved2Size;
        public nint Reserved2, StandardInput, StandardOutput, StandardError;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessInformation { public nint Process, Thread; public int ProcessId, ThreadId; }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateProcessW(string application, nint commandLine, nint processAttributes, nint threadAttributes,
        [MarshalAs(UnmanagedType.Bool)] bool inheritHandles, uint flags, nint environment, string? directory, in StartupInfo startup,
        out ProcessInformation information);

    [DllImport("kernel32.dll", SetLastError = true)] private static extern uint ResumeThread(nint thread);
    [DllImport("kernel32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool TerminateProcess(nint process, uint exitCode);
    [DllImport("kernel32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool CloseHandle(nint handle);
}
