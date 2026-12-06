using System.Diagnostics;
using System.Text.Json;
using AALC.Platform.Windows.Tools;
using AALC.Runtime.DesktopClone;
using AALC.Runtime.Mail;
using DesktopClone;
using DesktopClone.Windows;

namespace AALC.Platform.Windows.DesktopClone;

/// <summary>AAALC 对通用桌面分身模块的配置：宿主与分身内进程的启动命令、《边狱公司》与 Steam 的检查。</summary>
public static class LimbusClone
{
    public const string MirrorQueueMessage = "mirror-queue";
    private const int MaxForwardedDetail = 8 * 1024;

    public static string LogDirectory(string dataRoot) => Path.Combine(dataRoot, "clone", "logs");

    /// <param name="executable">AAALC.exe；分身内进程由它以 <see cref="CloneTaskRequest.WorkerFlag"/> 启动。</param>
    public static WindowsCloneOptions SystemOptions(string executable, string dataRoot)
    {
        var directory = Path.GetDirectoryName(executable)!;
        var icon = Path.Combine(directory, "clone-host", "AAALC.ico");
        return new(Path.Combine(directory, "clone-host", "DesktopClone.Host.exe"),
            start => (executable, $"{CloneTaskRequest.WorkerFlag} --data-root \"{dataRoot}\" {CloneGuest.Arguments(start)}", directory),
            LogDirectory(dataRoot), "AAALC", "AAALC 桌面分身", File.Exists(icon) ? icon : null, Checks);
    }

    public static CloneControllerOptions ControllerOptions() => new() { BeforeRun = BeforeRunAsync };

    private static IEnumerable<CloneCheckItem> Checks(int? ownedSessionId)
    {
        var steam = SteamLocator.FindExecutable();
        yield return new("Steam", steam is null ? CloneCheckStatus.Failed : CloneCheckStatus.Passed,
            steam ?? "未找到 steam.exe；分身内的游戏通过主桌面的 Steam 完成账户验证", CloneCheckKind.Application);
        var conflict = FindConflict(ownedSessionId);
        yield return new("主桌面", conflict is null ? CloneCheckStatus.Passed : CloneCheckStatus.Failed, conflict ?? "游戏未在运行", CloneCheckKind.Application);
    }

    /// <summary>游戏只在分身内运行，Steam 只在分身以外运行。</summary>
    public static string? FindConflict(int? childSessionId)
    {
        using var self = Process.GetCurrentProcess();
        var current = self.SessionId;
        string? Conflict(string name, string label, Func<int, bool> conflicts)
        {
            var processes = Process.GetProcessesByName(name);
            try
            {
                var found = processes.Where(process => conflicts(process.SessionId)).Select(process => $"PID {process.Id}/Session {process.SessionId}").ToArray();
                return found.Length == 0 ? null : $"{label}（{string.Join("，", found)}）";
            }
            finally { foreach (var process in processes) process.Dispose(); }
        }
        var conflicts = new[]
        {
            Conflict("LimbusCompany", "《边狱公司》在主桌面运行", session => session == current),
            Conflict("steam", "Steam 在分身内运行", session => session == childSessionId)
        }.OfType<string>().ToArray();
        return conflicts.Length == 0 ? null : $"{string.Join("；", conflicts)}，请完全退出后重试";
    }

    private static async Task BeforeRunAsync(int childSessionId, CancellationToken cancellationToken)
    {
        if (FindConflict(childSessionId) is { } conflict) throw new CloneException(conflict);
        await Task.Run(() => StartSteam(childSessionId, cancellationToken), cancellationToken);
    }

    /// <summary>分身内的游戏借用分身以外的 Steam 完成账户验证；没有时在主桌面以普通权限后台启动。</summary>
    private static void StartSteam(int childSessionId, CancellationToken cancellationToken)
    {
        var processes = Process.GetProcessesByName("steam");
        try { if (processes.Any(process => process.SessionId != childSessionId)) return; }
        finally { foreach (var process in processes) process.Dispose(); }
        var steam = SteamLocator.FindExecutable() ?? throw new CloneException("未找到 steam.exe");
        using var self = Process.GetCurrentProcess();
        // 主程序以管理员运行；经任务计划投递，Steam 保持普通权限，分身内的游戏才能打开它的对象。
        try { SessionLauncher.Launch(steam, "-silent", Path.GetDirectoryName(steam)!, self.SessionId, cancellationToken, "AAALC-DesktopClone"); }
        catch (Exception exception) when (exception is not (OperationCanceledException or CloneException))
        {
            throw new CloneException($"在主桌面启动 Steam 失败：{exception.Message}", exception);
        }
    }

    public static string EncodeEvent(RunEvent item)
    {
        if (item.Detail is { Length: > MaxForwardedDetail } detail) item = item with { Detail = detail[..MaxForwardedDetail] + "…" };
        return JsonSerializer.Serialize(item);
    }

    public static CloneRunResult ToClone(RunResult result) => new(result.Outcome switch
    {
        RunOutcome.Completed => CloneRunOutcome.Completed,
        RunOutcome.Cancelled => CloneRunOutcome.Cancelled,
        _ => CloneRunOutcome.Failed
    }, result.Reason, JsonSerializer.Serialize(result));

    /// <summary>分身内任务的结果带完整载荷；分身被注销或出错时控制器只给出结论。</summary>
    public static RunResult FromClone(CloneRunResult result)
    {
        if (result.Payload.Length > 0)
        {
            try { if (JsonSerializer.Deserialize<RunResult>(result.Payload) is { } full) return full; }
            catch (JsonException) { }
        }
        return new(result.Outcome switch
        {
            CloneRunOutcome.Completed => RunOutcome.Completed,
            CloneRunOutcome.Cancelled => RunOutcome.Cancelled,
            _ => RunOutcome.Failed
        }, result.Reason, 0, 0);
    }
}

/// <summary>把模块的通用回调翻译成 AAALC 的运行事件、预览帧与镜牢队伍轮换。</summary>
public sealed class LimbusCloneObserver(Action<RunEvent> onEvent, Action<long, byte[]> onFrame, Action<string> onMirrorQueue, Action<string> log)
    : ICloneRunObserver
{
    public void OnEvent(string payload)
    {
        RunEvent? item;
        try { item = JsonSerializer.Deserialize<RunEvent>(payload); }
        catch (JsonException exception)
        {
            log($"分身事件无法解析：{exception.Message}");
            return;
        }
        if (item is not null) onEvent(item);
    }

    public void OnFrame(long id, byte[] jpeg) => onFrame(id, jpeg);

    public void OnMessage(string kind, string payload)
    {
        if (kind == LimbusClone.MirrorQueueMessage) onMirrorQueue(payload);
        else log($"忽略分身消息 {kind}");
    }
}
