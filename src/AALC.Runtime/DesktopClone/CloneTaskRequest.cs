using System.Text.Json;
using AALC.Core.Features.Daily;
using AALC.Core.Features.Mirror;
using AALC.Runtime.Configuration;

namespace AALC.Runtime.DesktopClone;

/// <summary>交给分身内进程执行的任务。配置经文件传递，主程序仍是配置的唯一写入者。</summary>
public sealed record CloneTaskRequest(string Kind, string RepositoryRoot, string OcrModelsDirectory, string GameLanguage,
    string GameTheme, DailyOptions? Daily = null, MirrorOptions? Mirror = null, LaunchSettings? Launch = null, string GameExecutable = "")
{
    public const string DailyKind = "daily";
    public const string MirrorKind = "mirror";
    public const string LaunchKind = "launch";
    /// <summary>主程序以此参数启动自身作为分身内进程。</summary>
    public const string WorkerFlag = "--clone-worker";

    /// <summary>写入数据根而不是系统临时目录：两个会话的 TEMP 不同，证据也不能落到 C 盘。</summary>
    public string Save()
    {
        var directory = EvidencePaths.RequireExternalPath(Path.Combine(EvidencePaths.ResolveRoot(), "clone", "requests"));
        Directory.CreateDirectory(directory);
        var path = EvidencePaths.RequireExternalPath(Path.Combine(directory, $"{DateTime.Now:yyyyMMdd-HHmmss-fff}.json"));
        File.WriteAllText(path, JsonSerializer.Serialize(this));
        return path;
    }

    public static CloneTaskRequest Load(string path) =>
        JsonSerializer.Deserialize<CloneTaskRequest>(File.ReadAllText(path)) ?? throw new InvalidDataException("分身任务请求为空");
}
