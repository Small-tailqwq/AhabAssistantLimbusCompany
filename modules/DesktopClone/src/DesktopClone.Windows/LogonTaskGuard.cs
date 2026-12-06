using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text.Json;

namespace DesktopClone.Windows;

/// <summary>
/// 登录触发的计划任务不经过 explorer，Run 策略拦不住，Child Session 登录时同样会触发，所以在登录窗口期临时禁用。
/// 禁用只阻止新实例，主桌面已在运行的实例不受影响。\Microsoft 下是系统任务，服务账户任务运行在会话 0，都不处理。
/// 先写完整记录再禁用以防崩溃，禁用结束后只保留真正被禁用的任务；恢复失败的任务留在记录里下次重试。
/// </summary>
internal static class LogonTaskGuard
{
    private const int EnumHidden = 1;
    private const int LogonServiceAccount = 5;
    private const int TriggerLogon = 9;
    private const string SystemFolder = @"\Microsoft";
    private const string MarkerName = ".autorun-guard-tasks.json";

    private static string MarkerPath => Path.Combine(CloneStateFiles.Directory, MarkerName);
    public static bool IsActive => CloneStateFiles.Candidates(MarkerName).Any(File.Exists);

    /// <summary>已处于抑制状态时保留最初的记录。返回未能禁用的任务。</summary>
    public static IReadOnlyList<string> Suppress()
    {
        if (IsActive) return [];
        dynamic root = OpenRoot();
        var tasks = new List<string>();
        using (var identity = WindowsIdentity.GetCurrent()) Collect(root, identity.Name, tasks);
        CloneStateFiles.WriteAtomically(MarkerPath, JsonSerializer.Serialize(tasks));
        var disabled = new List<string>();
        var skipped = new List<string>();
        foreach (var path in tasks)
        {
            try
            {
                root.GetTask(path).Enabled = false;
                disabled.Add(path);
            }
            catch (Exception exception) when (exception is COMException or UnauthorizedAccessException) { skipped.Add(path); }
        }
        if (disabled.Count == 0) File.Delete(MarkerPath);
        else if (skipped.Count > 0) CloneStateFiles.WriteAtomically(MarkerPath, JsonSerializer.Serialize(disabled));
        return skipped;
    }

    /// <summary>重新启用记录里的任务；已启用或已卸载的跳过，失败的写回记录。</summary>
    public static void Restore()
    {
        foreach (var marker in CloneStateFiles.Candidates(MarkerName).Where(File.Exists).ToArray()) Restore(marker);
    }

    private static void Restore(string marker)
    {
        string[] tasks;
        try { tasks = JsonSerializer.Deserialize<string[]>(File.ReadAllText(marker)) ?? throw new InvalidDataException("登录任务抑制记录为空"); }
        catch (Exception exception) when (exception is JsonException or InvalidDataException)
        {
            CloneStateFiles.Quarantine(marker);
            throw new InvalidDataException($"登录任务抑制记录损坏，已改名保留：{marker}", exception);
        }
        dynamic root = OpenRoot();
        var failed = new List<string>();
        Exception? last = null;
        foreach (var path in tasks)
        {
            try
            {
                dynamic task = root.GetTask(path);
                if (!(bool)task.Enabled) task.Enabled = true;
            }
            // 任务在窗口期内被卸载时不需要恢复。
            catch (FileNotFoundException) { }
            catch (Exception exception) when (exception is COMException or UnauthorizedAccessException)
            {
                failed.Add(path);
                last = exception;
            }
        }
        if (failed.Count == 0)
        {
            File.Delete(marker);
            return;
        }
        CloneStateFiles.WriteAtomically(marker, JsonSerializer.Serialize(failed));
        throw new InvalidOperationException($"{failed.Count} 个登录任务未能恢复，下次启动重试：{string.Join("，", failed)}", last);
    }

    private static dynamic OpenRoot()
    {
        dynamic scheduler = Activator.CreateInstance(Type.GetTypeFromProgID("Schedule.Service", true)!)!;
        scheduler.Connect();
        return scheduler.GetFolder("\\");
    }

    private static void Collect(dynamic folder, string account, List<string> tasks)
    {
        dynamic registered = folder.GetTasks(EnumHidden);
        for (var index = 1; index <= (int)registered.Count; index++)
        {
            try
            {
                dynamic task = registered[index];
                dynamic definition = task.Definition;
                if ((bool)task.Enabled && (int)definition.Principal.LogonType != LogonServiceAccount && FiresOnLogonOf(definition.Triggers, account))
                    tasks.Add((string)task.Path);
            }
            catch (Exception exception) when (exception is COMException or UnauthorizedAccessException) { }
        }
        dynamic children = folder.GetFolders(0);
        for (var index = 1; index <= (int)children.Count; index++)
        {
            dynamic child = children[index];
            if (!string.Equals((string)child.Path, SystemFolder, StringComparison.OrdinalIgnoreCase)) Collect(child, account, tasks);
        }
    }

    private static bool FiresOnLogonOf(dynamic triggers, string account)
    {
        for (var index = 1; index <= (int)triggers.Count; index++)
        {
            dynamic trigger = triggers[index];
            if ((int)trigger.Type != TriggerLogon) continue;
            var user = (string?)trigger.UserId;
            if (string.IsNullOrEmpty(user) || string.Equals(user, account, StringComparison.OrdinalIgnoreCase)) return true;
        }
        return false;
    }
}
