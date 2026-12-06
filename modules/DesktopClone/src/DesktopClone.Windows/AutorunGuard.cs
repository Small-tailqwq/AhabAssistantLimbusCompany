using System.Text.Json;
using Microsoft.Win32;

namespace DesktopClone.Windows;

/// <summary>
/// Child Session 是完整交互登录，explorer 会重放用户全部 Run 自启动项；终端服务的初始程序在客户端系统上被忽略，
/// 所以在登录窗口期临时设置 Explorer 策略。主会话的 explorer 只在启动时读取这些策略，不受影响。
/// 实测 build 26300 只有 HKLM 下的策略生效，HKCU 部分保留以兼容旧记录。
/// HKLM 部分需要管理员权限，普通权限启动时恢复失败并保留记录，等下一次以管理员身份运行。
/// </summary>
public static class AutorunGuard
{
    private const string PolicyKey = @"Software\Microsoft\Windows\CurrentVersion\Policies\Explorer";
    private const string UserMarker = ".autorun-guard.json";
    private const string MachineMarker = ".autorun-guard-machine.json";
    private static readonly string[] PolicyValues =
        ["DisableLocalMachineRun", "DisableLocalMachineRunOnce", "DisableCurrentUserRun", "DisableCurrentUserRunOnce"];

    public static bool IsActive => CloneStateFiles.Candidates(UserMarker).Concat(CloneStateFiles.Candidates(MachineMarker)).Any(File.Exists)
        || LogonTaskGuard.IsActive;

    /// <summary>返回未能禁用的登录任务。</summary>
    public static IReadOnlyList<string> Suppress()
    {
        Suppress(Registry.CurrentUser, UserMarker);
        Suppress(Registry.LocalMachine, MachineMarker);
        return LogonTaskGuard.Suppress();
    }

    /// <summary>恢复到抑制前的原始值；没有记录时不做任何事。三部分各自恢复，一部分失败不挡住其他部分。</summary>
    public static void Restore()
    {
        var failures = new List<Exception>();
        void Attempt(Action action)
        {
            try { action(); }
            catch (Exception exception) { failures.Add(exception); }
        }
        foreach (var marker in CloneStateFiles.Candidates(UserMarker)) Attempt(() => Restore(Registry.CurrentUser, marker));
        foreach (var marker in CloneStateFiles.Candidates(MachineMarker)) Attempt(() => Restore(Registry.LocalMachine, marker));
        Attempt(LogonTaskGuard.Restore);
        if (failures.Count == 1) throw failures[0];
        if (failures.Count > 1) throw new AggregateException("恢复登录自启动失败", failures);
    }

    /// <summary>已处于抑制状态时保留最初的快照；旧目录里的记录同样算作已抑制。</summary>
    private static void Suppress(RegistryKey hive, string markerName)
    {
        if (CloneStateFiles.Candidates(markerName).Any(File.Exists)) return;
        var marker = Path.Combine(CloneStateFiles.Directory, markerName);
        using var key = hive.CreateSubKey(PolicyKey, writable: true);
        var previous = new Dictionary<string, int?>();
        foreach (var name in PolicyValues)
        {
            var value = key.GetValue(name, null, RegistryValueOptions.DoNotExpandEnvironmentNames);
            if (value is not (null or int)) throw new InvalidDataException($"Explorer Run 策略值 {name} 不是 DWORD，跳过自启动抑制");
            previous[name] = value as int?;
        }
        CloneStateFiles.WriteAtomically(marker, JsonSerializer.Serialize(previous));
        foreach (var name in PolicyValues) key.SetValue(name, 1, RegistryValueKind.DWord);
    }

    private static void Restore(RegistryKey hive, string marker)
    {
        if (!File.Exists(marker)) return;
        Dictionary<string, int?> previous;
        try
        {
            previous = JsonSerializer.Deserialize<Dictionary<string, int?>>(File.ReadAllText(marker))
                ?? throw new InvalidDataException("自启动抑制记录为空");
        }
        catch (Exception exception) when (exception is JsonException or InvalidDataException)
        {
            CloneStateFiles.Quarantine(marker);
            throw new InvalidDataException($"自启动抑制记录损坏，已改名保留：{marker}", exception);
        }
        using var key = hive.CreateSubKey(PolicyKey, writable: true);
        foreach (var name in PolicyValues)
        {
            if (previous.GetValueOrDefault(name) is { } prior) key.SetValue(name, prior, RegistryValueKind.DWord);
            else key.DeleteValue(name, throwOnMissingValue: false);
        }
        File.Delete(marker);
    }
}
