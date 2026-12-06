using System.Diagnostics;
using System.Globalization;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Threading.Channels;

namespace DesktopClone.Windows;

/// <summary>分身内进程执行一次任务时可用的回传通道。</summary>
public interface ICloneGuestChannel
{
    /// <summary>运行事件，由主程序的 <see cref="ICloneRunObserver.OnEvent"/> 接收。</summary>
    void PublishEvent(string payload);
    /// <summary>预览帧。管道积压时丢弃，任务流程不等待。</summary>
    void PublishFrame(long id, byte[] jpeg);
    /// <summary>应用自定义消息，由 <see cref="ICloneRunObserver.OnMessage"/> 接收。</summary>
    void Send(string kind, string payload);
}

/// <summary>分身内进程的任务入口。</summary>
public delegate Task<CloneRunResult> CloneGuestHandler(string request, ICloneGuestChannel channel, CancellationToken cancellationToken);

/// <summary>
/// 分身内进程一侧的协议实现：连接主程序的管道、上报就绪、执行任务并回传结果。
/// 管道断开说明主程序已退出，此时取消任务并在短时限内返回。
/// </summary>
public sealed class CloneGuest : ICloneGuestChannel
{
    private const string PipeFlag = "--clone-pipe";
    private const string SessionFlag = "--expected-session-id";
    private const int MaxFramesInFlight = 2;
    private static readonly TimeSpan StopWait = TimeSpan.FromSeconds(3);
    private readonly Channel<(byte[] Payload, bool Frame)> outgoing = Channel.CreateUnbounded<(byte[], bool)>(new() { SingleReader = true });
    private readonly CloneGuestHandler handler;
    private readonly Action<string> log;
    private CancellationTokenSource? cancellation;
    private Task running = Task.CompletedTask;
    private int framesInFlight;

    private CloneGuest(CloneGuestHandler handler, Action<string> log)
    {
        this.handler = handler;
        this.log = log;
    }

    /// <summary>主程序启动分身内进程时附加的参数。</summary>
    public static string Arguments(CloneWorkerStart start) =>
        $"{PipeFlag} \"{start.PipeName}\" {SessionFlag} {start.SessionId.ToString(CultureInfo.InvariantCulture)}";

    public static bool TryParseArguments(IReadOnlyList<string> args, out string pipeName, out int sessionId)
    {
        string? Value(string key)
        {
            for (var index = 0; index + 1 < args.Count; index++)
                if (args[index] == key) return args[index + 1];
            return null;
        }
        pipeName = Value(PipeFlag) ?? "";
        sessionId = int.TryParse(Value(SessionFlag), NumberStyles.None, CultureInfo.InvariantCulture, out var id) ? id : -1;
        return pipeName.Length > 0 && sessionId >= 0;
    }

    /// <summary>运行到主程序发出 shutdown 或管道断开。</summary>
    /// <param name="primeAudio">先用短静音打开 RDP 的重定向音频端点；游戏通常只在启动时探测一次音频设备。</param>
    public static async Task RunAsync(string pipeName, int expectedSessionId, CloneGuestHandler handler, Action<string> log, bool primeAudio = true)
    {
        using (var process = Process.GetCurrentProcess())
            if (process.SessionId != expectedSessionId)
                throw new InvalidOperationException($"分身内进程运行在错误的会话：expected={expectedSessionId}，actual={process.SessionId}");
        await new CloneGuest(handler, log).RunAsync(pipeName, expectedSessionId, primeAudio);
    }

    private async Task RunAsync(string pipeName, int session, bool primeAudio)
    {
        using var pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
        await pipe.ConnectAsync(10_000);
        var writer = Task.Run(() => WriteAsync(pipe));
        Enqueue("hello", CloneProtocol.WorkerRole, CloneProtocol.Version);
        if (primeAudio)
        {
            var (primed, detail) = GuestAudio.Prime();
            Enqueue("audio-prime", primed ? "ready" : "failed", CloneProtocol.Encode(detail));
        }
        Enqueue("ready", session.ToString(CultureInfo.InvariantCulture));
        log($"已连接主程序，会话 {session}");
        try { await ReadCommandsAsync(pipe); }
        catch (Exception exception) when (exception is IOException or ObjectDisposedException) { log($"管道读取结束：{exception.Message}"); }
        catch (Exception exception) { log($"处理主程序命令失败：{exception}"); }
        cancellation?.Cancel();
        try { await running.WaitAsync(StopWait); }
        catch (TimeoutException) { log("任务未在收尾时限内结束"); }
        outgoing.Writer.TryComplete();
        try { await writer.WaitAsync(TimeSpan.FromSeconds(1)); }
        catch (Exception exception) when (exception is TimeoutException or IOException or ObjectDisposedException) { }
    }

    private async Task WriteAsync(PipeStream pipe)
    {
        try
        {
            await foreach (var (payload, frame) in outgoing.Reader.ReadAllAsync())
            {
                if (frame) Interlocked.Decrement(ref framesInFlight);
                await pipe.WriteAsync(payload);
                await pipe.FlushAsync();
            }
        }
        catch (Exception exception) when (exception is IOException or ObjectDisposedException)
        {
            log($"管道写入结束：{exception.Message}");
            outgoing.Writer.TryComplete();
        }
    }

    /// <summary>序列化在入队时完成，非法消息在这里丢弃并记录，不会让写协程停掉。</summary>
    private bool Enqueue(params string[] message) => Enqueue(false, message);

    private bool Enqueue(bool frame, params string[] message)
    {
        try { return outgoing.Writer.TryWrite((CloneProtocol.Serialize(message), frame)); }
        catch (ArgumentException exception)
        {
            log($"丢弃无法发送的消息 {message[0]}：{exception.Message}");
            return false;
        }
    }

    private async Task ReadCommandsAsync(PipeStream pipe)
    {
        var buffer = new byte[4096];
        var reader = new CloneLineReader();
        var shutdown = false;
        while (!shutdown)
        {
            var count = await pipe.ReadAsync(buffer);
            if (count == 0) return;
            reader.Append(buffer.AsSpan(0, count), message =>
            {
                switch (message)
                {
                    case ["run", var request]: Start(CloneProtocol.Decode(request)); break;
                    case ["stop"]: cancellation?.Cancel(); break;
                    case ["shutdown"]: shutdown = true; break;
                    default: log($"忽略未知命令：{message[0]}"); break;
                }
            });
        }
    }

    private void Start(string request)
    {
        if (!running.IsCompleted)
        {
            Enqueue("error", CloneProtocol.Encode("分身任务已经在运行"));
            return;
        }
        cancellation?.Dispose();
        cancellation = new();
        var token = cancellation.Token;
        running = Task.Run(() => ExecuteAsync(request, token), CancellationToken.None);
    }

    private async Task ExecuteAsync(string request, CancellationToken token)
    {
        CloneRunResult result;
        try { result = await handler(request, this, token); }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { result = new(CloneRunOutcome.Cancelled, "已停止"); }
        catch (Exception exception)
        {
            log(exception.ToString());
            result = new(CloneRunOutcome.Failed, exception.Message);
        }
        log($"任务结束：{result.Outcome} {result.Reason}");
        Enqueue("result", result.Outcome.ToString(), CloneProtocol.Encode(result.Reason), CloneProtocol.Encode(result.Payload));
    }

    public void PublishEvent(string payload) => Enqueue("event", CloneProtocol.Encode(payload));

    public void PublishFrame(long id, byte[] jpeg)
    {
        if (Interlocked.Increment(ref framesInFlight) > MaxFramesInFlight)
        {
            Interlocked.Decrement(ref framesInFlight);
            return;
        }
        if (!Enqueue(true, "frame", id.ToString(CultureInfo.InvariantCulture), Convert.ToBase64String(jpeg)))
            Interlocked.Decrement(ref framesInFlight);
    }

    public void Send(string kind, string payload) => Enqueue("message", kind, CloneProtocol.Encode(payload));
}

/// <summary>RDP 的重定向音频端点是懒创建的；用短静音把端点打开。</summary>
internal static class GuestAudio
{
    private const int SampleRate = 48_000;
    private const short Channels = 2;
    private const short SampleBytes = 2;
    private const int DurationMilliseconds = 200;
    private const uint SndMemory = 0x4;
    private const uint SndNoDefault = 0x2;

    public static (bool Primed, string Detail) Prime()
    {
        var wave = SilentWave();
        for (var attempt = 1; attempt <= 3; attempt++)
        {
            if (PlaySound(wave, 0, SndMemory | SndNoDefault)) return (true, $"attempt={attempt}");
            Thread.Sleep(200);
        }
        return (false, "attempts=3");
    }

    private static byte[] SilentWave()
    {
        var dataSize = SampleRate * DurationMilliseconds / 1000 * Channels * SampleBytes;
        using var stream = new MemoryStream(44 + dataSize);
        using var writer = new BinaryWriter(stream);
        writer.Write("RIFF"u8);
        writer.Write(36 + dataSize);
        writer.Write("WAVEfmt "u8);
        writer.Write(16);
        writer.Write((short)1);
        writer.Write(Channels);
        writer.Write(SampleRate);
        writer.Write(SampleRate * Channels * SampleBytes);
        writer.Write((short)(Channels * SampleBytes));
        writer.Write((short)(SampleBytes * 8));
        writer.Write("data"u8);
        writer.Write(dataSize);
        writer.Write(new byte[dataSize]);
        writer.Flush();
        return stream.ToArray();
    }

    [DllImport("winmm.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PlaySound(byte[] sound, nint module, uint flags);
}
