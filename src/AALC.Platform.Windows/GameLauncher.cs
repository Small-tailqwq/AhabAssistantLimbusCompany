using System.Diagnostics;

namespace AALC.Platform.Windows;

/// <summary>窗口不存在时拉起游戏；返回后由 <see cref="GameHost"/> 等待窗口出现。</summary>
public interface IGameLauncher
{
    Task LaunchAsync(Action<string> report, CancellationToken cancellationToken);
}

/// <summary>主桌面的启动方式，与旧版 AALC 一致：优先本地 exe，否则走 Steam 协议。</summary>
public sealed class LocalGameLauncher(string executable) : IGameLauncher
{
    private const string SteamUrl = "steam://rungameid/1973530";

    public Task LaunchAsync(Action<string> report, CancellationToken cancellationToken)
    {
        if (!string.IsNullOrWhiteSpace(executable) && File.Exists(executable))
        {
            Process.Start(new ProcessStartInfo(executable) { UseShellExecute = true, WorkingDirectory = Path.GetDirectoryName(executable)! })?.Dispose();
            report("使用本地路径启动游戏");
        }
        else
        {
            Process.Start(new ProcessStartInfo(SteamUrl) { UseShellExecute = true })?.Dispose();
            report("使用 Steam 启动游戏");
        }
        return Task.CompletedTask;
    }
}
