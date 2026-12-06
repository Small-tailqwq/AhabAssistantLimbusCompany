using System.ComponentModel;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;

namespace DesktopClone.Windows;

/// <summary>
/// 仅当前用户可连的命名管道。分身内进程以受限令牌连接，服务端以管理员运行，所以按用户 SID 授权。
/// 管道名带进程 ID 并以 FirstPipeInstance 创建，同一用户的其他实例无法抢占或冒充。
/// </summary>
public sealed class ClonePipeServer : ICloneTransport
{
    private readonly CancellationTokenSource stopping = new();
    private readonly List<PipeConnection> connections = [];
    private readonly Action<string> log;
    private readonly SecurityIdentifier user;
    private Action<ICloneConnection, string[]>? onMessage;
    private Action<ICloneConnection>? onDisconnect;
    private bool started;

    public ClonePipeServer(string? pipeName = null, Action<string>? log = null)
    {
        using (var identity = WindowsIdentity.GetCurrent()) user = identity.User!;
        PipeName = pipeName ?? $"DesktopClone.v{CloneProtocol.Version}.{user}.{Environment.ProcessId}";
        this.log = log ?? (_ => { });
    }

    public string PipeName { get; }
    public int CurrentSessionId => Native.ProcessIdToSessionId((uint)Environment.ProcessId, out var session) ? (int)session : -1;

    public void Start(Action<ICloneConnection, string[]> message, Action<ICloneConnection> disconnect)
    {
        if (started) return;
        started = true;
        onMessage = message;
        onDisconnect = disconnect;
        _ = Task.Run(AcceptAsync);
    }

    private PipeSecurity Security()
    {
        var security = new PipeSecurity();
        security.SetAccessRuleProtection(true, false);
        security.AddAccessRule(new(new SecurityIdentifier(WellKnownSidType.NetworkSid, null), PipeAccessRights.FullControl, AccessControlType.Deny));
        security.AddAccessRule(new(user, PipeAccessRights.FullControl, AccessControlType.Allow));
        return security;
    }

    private async Task AcceptAsync()
    {
        var token = stopping.Token;
        var first = true;
        while (!token.IsCancellationRequested)
        {
            NamedPipeServerStream? pipe = null;
            try
            {
                var options = PipeOptions.Asynchronous | (first ? PipeOptions.FirstPipeInstance : PipeOptions.None);
                pipe = NamedPipeServerStreamAcl.Create(PipeName, PipeDirection.InOut, NamedPipeServerStream.MaxAllowedServerInstances,
                    PipeTransmissionMode.Byte, options, CloneProtocol.MaxMessageBytes, CloneProtocol.MaxMessageBytes, Security());
                first = false;
                await pipe.WaitForConnectionAsync(token).ConfigureAwait(false);
                var connection = new PipeConnection(pipe, log);
                pipe = null;
                lock (connections) connections.Add(connection);
                _ = Task.Run(() => ReadAsync(connection, token), CancellationToken.None);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { pipe?.Dispose(); return; }
            catch (Exception exception)
            {
                pipe?.Dispose();
                log($"命名管道监听失败：{exception.Message}");
                // 持续失败（同名管道被占用）时退避，避免忙循环。
                try { await Task.Delay(1000, token).ConfigureAwait(false); }
                catch (OperationCanceledException) { return; }
            }
        }
    }

    private async Task ReadAsync(PipeConnection connection, CancellationToken token)
    {
        var buffer = new byte[4096];
        var reader = new CloneLineReader();
        try
        {
            while (true)
            {
                var count = await connection.ReadAsync(buffer, token).ConfigureAwait(false);
                if (count == 0) break;
                reader.Append(buffer.AsSpan(0, count), message => onMessage!(connection, message));
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception exception) when (exception is IOException or ObjectDisposedException) { log($"读取管道结束：pid={connection.PeerProcessId} {exception.Message}"); }
        catch (Exception exception) { log($"管道数据无效，断开：pid={connection.PeerProcessId} {exception.Message}"); }
        finally
        {
            connection.Close();
            lock (connections) connections.Remove(connection);
            onDisconnect!(connection);
        }
    }

    public void Dispose()
    {
        stopping.Cancel();
        PipeConnection[] open;
        lock (connections) open = connections.ToArray();
        foreach (var connection in open) connection.Close();
    }

    private sealed class PipeConnection : ICloneConnection
    {
        private readonly NamedPipeServerStream pipe;
        private readonly Action<string> log;
        private readonly SemaphoreSlim writing = new(1, 1);

        public PipeConnection(NamedPipeServerStream pipe, Action<string> log)
        {
            this.pipe = pipe;
            this.log = log;
            if (!Native.GetNamedPipeClientProcessId(pipe.SafePipeHandle, out var processId)) throw new Win32Exception();
            PeerProcessId = (int)processId;
            PeerSessionId = Native.ProcessIdToSessionId(processId, out var session) ? (int)session : -1;
        }

        public string? Role { get; set; }
        public int PeerProcessId { get; }
        public int PeerSessionId { get; }

        public ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken token) => pipe.ReadAsync(buffer, token);

        /// <summary>写到一半超时的连接已经无法分帧，直接关闭。</summary>
        public async ValueTask SendAsync(TimeSpan timeout, params string[] parts)
        {
            var payload = CloneProtocol.Serialize(parts);
            using var limit = new CancellationTokenSource(timeout);
            await writing.WaitAsync(limit.Token).ConfigureAwait(false);
            try
            {
                await pipe.WriteAsync(payload, limit.Token).ConfigureAwait(false);
                await pipe.FlushAsync(limit.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                log($"向 pid={PeerProcessId} 写入 {parts[0]} 超时，关闭连接");
                Close();
                throw;
            }
            finally { writing.Release(); }
        }

        public void Close() => pipe.Dispose();
    }

    private static class Native
    {
        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool GetNamedPipeClientProcessId(Microsoft.Win32.SafeHandles.SafePipeHandle pipe, out uint clientProcessId);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool ProcessIdToSessionId(uint processId, out uint sessionId);
    }
}
