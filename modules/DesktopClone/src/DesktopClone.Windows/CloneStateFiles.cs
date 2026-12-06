namespace DesktopClone.Windows;

/// <summary>
/// 分身的机器级状态（自启动抑制记录、启用标记、生命周期锁）。同一用户下所有使用本模块的程序共用一个目录：
/// 抑制和恢复的是同一组系统设置，各自记录会互相覆盖原始值。
/// </summary>
internal static class CloneStateFiles
{
    private static string LocalAppData => Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);

    public static string Directory => Path.Combine(LocalAppData, "DesktopClone");

    /// <summary>AAALC 及其 Python 版使用过的目录，只用于恢复遗留的抑制记录。</summary>
    public static string LegacyDirectory => Path.Combine(LocalAppData, "AALC", "desktop-clone");

    /// <summary>当前目录与旧目录中的同名文件，当前目录在前。</summary>
    public static IEnumerable<string> Candidates(string fileName)
    {
        yield return Path.Combine(Directory, fileName);
        yield return Path.Combine(LegacyDirectory, fileName);
    }

    public static void WriteAtomically(string path, string content)
    {
        System.IO.Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temporary = $"{path}.{Environment.ProcessId}.{Guid.NewGuid():N}.tmp";
        using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write))
        using (var writer = new StreamWriter(stream))
        {
            writer.Write(content);
            writer.Flush();
            stream.Flush(flushToDisk: true);
        }
        File.Move(temporary, path, overwrite: true);
    }

    /// <summary>无法解析的记录改名保留，避免每次恢复都在同一处失败。</summary>
    public static void Quarantine(string path)
    {
        try { File.Move(path, $"{path}.{DateTime.Now:yyyyMMddHHmmss}.corrupt", overwrite: true); }
        catch (IOException) { }
    }
}

/// <summary>同一用户同一时间只能有一个分身。文件锁在进程退出时由系统释放，不会因崩溃残留。</summary>
internal sealed class CloneLifecycleLock : IDisposable
{
    private readonly FileStream stream;

    private CloneLifecycleLock(FileStream stream) => this.stream = stream;

    public static CloneLifecycleLock? TryAcquire()
    {
        System.IO.Directory.CreateDirectory(CloneStateFiles.Directory);
        try
        {
            return new(new FileStream(Path.Combine(CloneStateFiles.Directory, ".lifecycle.lock"), FileMode.OpenOrCreate,
                FileAccess.ReadWrite, FileShare.None));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { return null; }
    }

    public void Dispose() => stream.Dispose();
}
