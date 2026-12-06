using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Principal;

namespace DesktopClone.Windows;

/// <summary>
/// 以当前用户的普通权限把进程投递到指定会话。没有 SeTcb 时无法 CreateProcessAsUser，
/// 临时任务计划的 RunEx（TASK_RUN_USE_SESSION_ID）是唯一的跨会话启动入口。
/// 主程序以管理员运行时，也用它在主会话启动需要保持普通权限的程序。
/// </summary>
public static class SessionLauncher
{
    private const int ActionExecute = 0;
    private const int CreateTask = 2;
    private const int LogonInteractiveToken = 3;
    private const int RunLevelLimited = 0;
    private const int RunUseSessionId = 0x4;
    private const int StateQueued = 2;
    private static readonly TimeSpan StartTimeout = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan StatePoll = TimeSpan.FromSeconds(.2);

    /// <param name="taskPrefix">临时任务名前缀，便于在任务计划程序里识别来源。</param>
    public static void Launch(string executable, string arguments, string workingDirectory, int sessionId,
        CancellationToken cancellationToken, string taskPrefix = "DesktopClone")
    {
        if (!File.Exists(executable)) throw new FileNotFoundException("要启动的程序不存在", executable);
        string account;
        using (var identity = WindowsIdentity.GetCurrent()) account = identity.Name;
        var taskName = $"{taskPrefix}-Launch-{Guid.NewGuid():N}";
        dynamic scheduler = Activator.CreateInstance(Type.GetTypeFromProgID("Schedule.Service", true)!)!;
        scheduler.Connect();
        cancellationToken.ThrowIfCancellationRequested();
        dynamic root = scheduler.GetFolder("\\");
        dynamic definition = scheduler.NewTask(0);
        definition.RegistrationInfo.Author = taskPrefix;
        definition.RegistrationInfo.Description = $"临时启动 {Path.GetFileName(executable)} 到会话 {sessionId}";
        definition.Settings.Enabled = true;
        definition.Settings.Hidden = true;
        definition.Settings.AllowDemandStart = true;
        definition.Settings.DisallowStartIfOnBatteries = false;
        definition.Settings.StopIfGoingOnBatteries = false;
        definition.Settings.ExecutionTimeLimit = "PT0S";
        definition.Principal.UserId = account;
        definition.Principal.LogonType = LogonInteractiveToken;
        definition.Principal.RunLevel = RunLevelLimited;
        dynamic action = definition.Actions.Create(ActionExecute);
        action.Path = executable;
        action.Arguments = arguments;
        action.WorkingDirectory = workingDirectory;
        cancellationToken.ThrowIfCancellationRequested();
        dynamic registered = root.RegisterTaskDefinition(taskName, definition, CreateTask, account, null, LogonInteractiveToken);
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            // user 必须传空串：任务以已登录目标会话的当前用户身份交互式启动。
            dynamic? running = registered.RunEx(null, RunUseSessionId, sessionId, "");
            if (running is null) throw new InvalidOperationException("任务计划程序没有返回运行实例");
            if (WaitUntilLeavesQueue(running, cancellationToken) == StateQueued)
                throw new TimeoutException($"启动任务在 {StartTimeout.TotalSeconds:0} 秒内仍在排队，任务计划程序未创建进程");
        }
        finally
        {
            // 删除失败不能覆盖启动本身的异常；残留任务没有触发器，不会再次运行。
            try { root.DeleteTask(taskName, 0); }
            catch (Exception exception) when (exception is COMException or UnauthorizedAccessException or FileNotFoundException) { }
        }
    }

    /// <summary>RunEx 只是入队；运行实例离开排队前删除任务定义，进程可能不会被创建，且不留任何记录。</summary>
    private static int? WaitUntilLeavesQueue(dynamic running, CancellationToken cancellationToken)
    {
        var started = Stopwatch.GetTimestamp();
        int? state = null;
        while (Stopwatch.GetElapsedTime(started) < StartTimeout)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try { state = (int)running.State; }
            // 任务引擎在动作启动后释放运行对象，读取失败就是离开队列的信号。
            catch (COMException) { return state; }
            if (state != StateQueued) return state;
            Thread.Sleep(StatePoll);
        }
        return state;
    }
}
