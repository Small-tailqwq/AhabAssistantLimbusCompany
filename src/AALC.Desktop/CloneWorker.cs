using System.Diagnostics;
using System.IO;
using System.Text.Json;
using AALC.Core.Features.Mirror;
using AALC.Platform.Windows.DesktopClone;
using AALC.Platform.Windows.Tools;
using AALC.Runtime;
using AALC.Runtime.DesktopClone;
using AALC.Runtime.Mail;
using AALC.Runtime.Tools;
using AALC.Vision;
using DesktopClone;
using DesktopClone.Windows;

namespace AALC.Desktop;

/// <summary>
/// 分身内的无窗口进程：Program 在初始化 Avalonia 之前进入这里。任务配置由主程序经文件交付，
/// 协议与管道由 <see cref="CloneGuest"/> 处理，这里只把请求翻译成游戏任务。
/// </summary>
internal sealed class CloneWorker
{
    private const int MaxPreviewBytes = 47 * 1024;
    private static readonly TimeSpan FrameInterval = TimeSpan.FromSeconds(1);
    private readonly string logPath;
    private CloneGameLauncher? launcher;
    private long lastFrame;

    private CloneWorker(string logPath) => this.logPath = logPath;

    public static int Run(string[] args)
    {
        var index = Array.IndexOf(args, "--data-root");
        if (index < 0 || index + 1 >= args.Length || !CloneGuest.TryParseArguments(args, out var pipe, out var session)) return 2;
        // 任务计划启动的进程不继承主程序的环境变量，数据根必须显式传入。
        Environment.SetEnvironmentVariable("AALC_DATA_ROOT", args[index + 1]);
        var logPath = EvidencePaths.RequireExternalPath(Path.Combine(EvidencePaths.ResolveRoot(), "clone", "logs", $"worker-{DateTime.Now:yyyyMMdd}.log"));
        var worker = new CloneWorker(logPath);
        try
        {
            CloneGuest.RunAsync(pipe, session, worker.ExecuteAsync, worker.Log).GetAwaiter().GetResult();
            return 0;
        }
        catch (Exception exception)
        {
            worker.Log(exception.ToString());
            return 1;
        }
        finally { worker.launcher?.Dispose(); }
    }

    private void Log(string message)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(logPath)!);
            File.AppendAllText(logPath, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} [{Environment.ProcessId}] {message}\n");
        }
        catch (IOException) { }
    }

    private async Task<CloneRunResult> ExecuteAsync(string requestPath, ICloneGuestChannel channel, CancellationToken token)
    {
        RunResult result;
        try
        {
            var request = CloneTaskRequest.Load(requestPath);
            File.Delete(requestPath);
            var context = new GameTaskContext(request.RepositoryRoot, request.OcrModelsDirectory, new(request.GameLanguage, request.GameTheme),
                null, Launcher(request.GameExecutable), item => Publish(channel, item), frame => PublishFrame(channel, frame));
            Task SaveQueue(MirrorTeamOptions[] teams, CancellationToken _) => SaveQueueAsync(channel, teams);
            result = request.Kind switch
            {
                CloneTaskRequest.DailyKind => await GameTasks.RunDailyAsync(context, request.Daily ?? throw new InvalidDataException("请求缺少日常配置"), token),
                CloneTaskRequest.MirrorKind => await GameTasks.RunMirrorAsync(context, request.Mirror ?? throw new InvalidDataException("请求缺少镜牢配置"), SaveQueue, token),
                CloneTaskRequest.LaunchKind => await GameTasks.RunLaunchAsync(context,
                    request.Launch ?? throw new InvalidDataException("请求缺少启动计划"),
                    request.Daily ?? throw new InvalidDataException("请求缺少日常配置"),
                    request.Mirror ?? throw new InvalidDataException("请求缺少镜牢配置"), SaveQueue, token),
                _ => throw new InvalidDataException($"未知分身任务 {request.Kind}")
            };
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { result = new(RunOutcome.Cancelled, "已停止", 0, 0); }
        catch (Exception exception)
        {
            Log(exception.ToString());
            result = new(RunOutcome.Failed, exception.Message, 0, 0);
        }
        return LimbusClone.ToClone(result);
    }

    private CloneGameLauncher Launcher(string executable)
    {
        if (string.IsNullOrWhiteSpace(executable))
            executable = GameInstallationLocator.Find() is { } directory ? Path.Combine(directory, GameInstallation.ExecutableName)
                : throw new FileNotFoundException("未找到游戏安装目录，请在设置中选择");
        if (launcher is not null && string.Equals(launcher.Executable, executable, StringComparison.OrdinalIgnoreCase)) return launcher;
        launcher?.Dispose();
        return launcher = new(executable, Log);
    }

    private static void Publish(ICloneGuestChannel channel, RunEvent item)
    {
        if (RunEventDisplay.IsShown(item)) channel.PublishEvent(LimbusClone.EncodeEvent(item));
    }

    private void PublishFrame(ICloneGuestChannel channel, PixelFrame frame)
    {
        var now = Stopwatch.GetTimestamp();
        if (Stopwatch.GetElapsedTime(lastFrame, now) < FrameInterval) return;
        lastFrame = now;
        if (FramePreview.Encode(frame, MaxPreviewBytes) is { } encoded) channel.PublishFrame(frame.Identity.Id, encoded);
    }

    /// <summary>队伍轮换写回配置是主程序的职责，这里只把新顺序交给它。</summary>
    private static Task SaveQueueAsync(ICloneGuestChannel channel, MirrorTeamOptions[] teams)
    {
        var path = EvidencePaths.RequireExternalPath(Path.Combine(EvidencePaths.ResolveRoot(), "clone", "requests", $"queue-{DateTime.Now:yyyyMMdd-HHmmss-fff}.json"));
        File.WriteAllText(path, JsonSerializer.Serialize(teams));
        channel.Send(LimbusClone.MirrorQueueMessage, path);
        return Task.CompletedTask;
    }
}
