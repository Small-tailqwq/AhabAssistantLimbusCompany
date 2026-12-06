using System.Diagnostics;
using DesktopClone.Windows.SessionBridge;

namespace AALC.Platform.Windows.DesktopClone;

/// <summary>
/// 分身内拉起游戏：游戏借用主桌面 Steam 的登录，见 <see cref="SessionObjectBridge"/>。
/// 链接活到本对象释放，任务之间和流程内重启游戏都复用同一份。
/// </summary>
public sealed class CloneGameLauncher(string executable, Action<string> log) : IGameLauncher, IDisposable
{
    public const string AppId = "1973530";
    private static readonly TimeSpan SteamWait = TimeSpan.FromMinutes(2);
    private readonly SessionObjectBridge bridge = new(SteamBridge.ForApp(AppId), log);

    public string Executable => executable;

    public async Task LaunchAsync(Action<string> report, CancellationToken cancellationToken)
    {
        if (!File.Exists(executable)) throw new FileNotFoundException("未找到游戏程序，请在设置中选择游戏目录", executable);
        int provider;
        try { provider = await bridge.WaitForProviderAsync(SteamWait, () => report("等待 Steam 就绪"), cancellationToken); }
        catch (TimeoutException) { throw new TimeoutException("两分钟内没有检测到可用的 Steam，请在主桌面启动并登录 Steam"); }
        bridge.Launch(executable, provider);
        using var self = Process.GetCurrentProcess();
        report(provider == self.SessionId ? "直接启动游戏" : $"经会话 {provider} 的 Steam 启动游戏");
    }

    public void Dispose() => bridge.Dispose();
}
