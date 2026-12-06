using System.Collections.Concurrent;
using System.IO.Pipes;
using System.Text;
using DesktopClone.Windows;
using Xunit;

namespace DesktopClone.Tests;

public sealed class CloneProtocolTests
{
    [Fact]
    public void MessagesRoundTrip()
    {
        var payload = CloneProtocol.Serialize("event", CloneProtocol.Encode("镜牢\t第一层\n"));
        var parsed = CloneProtocol.Parse(payload);
        Assert.Equal("event", parsed[0]);
        Assert.Equal("镜牢\t第一层\n", CloneProtocol.Decode(parsed[1]));
    }

    [Theory]
    [InlineData("a\tb")]
    [InlineData("a\nb")]
    [InlineData("a\rb")]
    public void FieldsCannotContainSeparators(string field) =>
        Assert.Throws<ArgumentException>(() => CloneProtocol.Serialize("event", field));

    [Fact]
    public void OversizedMessagesAreRejected() =>
        Assert.Throws<ArgumentException>(() => CloneProtocol.Serialize("event", new string('x', CloneProtocol.MaxMessageBytes)));

    [Fact]
    public void UndecodableTextDoesNotThrow() => Assert.Equal("无法解码远端消息", CloneProtocol.Decode("不是Base64"));
}

public sealed class CloneLineReaderTests
{
    [Theory]
    [InlineData(0)]
    [InlineData(1347)]
    [InlineData(4095)]
    public void MessageNearTheLimitFollowedByAnotherIsNotRejected(int offset)
    {
        // 预览帧接近上限，后面紧跟一条短消息；按 4096 字节分块喂入，起点不对齐。
        var frame = CloneProtocol.Serialize("frame", "1", new string('A', CloneProtocol.MaxMessageBytes - 16));
        var data = new byte[offset].Select(_ => (byte)'\n').Concat(frame).Concat(CloneProtocol.Serialize("event", "x")).ToArray();
        var reader = new CloneLineReader();
        var lines = new List<string[]>();
        for (var index = 0; index < data.Length; index += 4096)
            reader.Append(data.AsSpan(index, Math.Min(4096, data.Length - index)), lines.Add);
        Assert.Equal(["frame", "event"], lines.Select(line => line[0]));
    }

    [Fact]
    public void UnterminatedLineOverTheLimitIsRejected()
    {
        var reader = new CloneLineReader();
        reader.Append(new byte[CloneProtocol.MaxMessageBytes], _ => { });
        Assert.Throws<InvalidDataException>(() => reader.Append([(byte)'x'], _ => { }));
    }
}

public sealed class ClonePipeServerTests
{
    [Fact]
    public async Task ClientsExchangeLinesAndReportTheirIdentity()
    {
        var received = new ConcurrentQueue<string[]>();
        var connected = new TaskCompletionSource<ICloneConnection>(TaskCreationOptions.RunContinuationsAsynchronously);
        var disconnected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var server = new ClonePipeServer($"DesktopClone.test.{Guid.NewGuid():N}");
        server.Start((connection, message) => { received.Enqueue(message); connected.TrySetResult(connection); }, _ => disconnected.TrySetResult());

        using (var client = new NamedPipeClientStream(".", server.PipeName, PipeDirection.InOut, PipeOptions.Asynchronous))
        {
            await client.ConnectAsync(5000);
            // 一次写入两条消息，第二条跨越读缓冲。
            var large = CloneProtocol.Encode(new string('x', 6000));
            await client.WriteAsync(Encoding.UTF8.GetBytes($"hello\trdp-host\t1\nlog\t{large}\n"));
            var connection = await connected.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(Environment.ProcessId, connection.PeerProcessId);
            Assert.Equal(server.CurrentSessionId, connection.PeerSessionId);
            await connection.SendAsync(TimeSpan.FromSeconds(1), "show");
            var buffer = new byte[16];
            var count = await client.ReadAsync(buffer);
            Assert.Equal("show\n", Encoding.UTF8.GetString(buffer, 0, count));
            while (received.Count < 2) await Task.Delay(10);
        }
        await disconnected.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(["hello", "rdp-host", "1"], received.First());
        Assert.Equal(6000, CloneProtocol.Decode(received.Last()[1]).Length);
    }
}

public sealed class CloneControllerTests
{
    private const int MainSession = 1;
    private const int ChildSession = 7;
    private static readonly CloneTimings Fast = new()
    {
        Connection = TimeSpan.FromMinutes(1), AutorunRestore = TimeSpan.FromMinutes(1), RunStop = TimeSpan.FromSeconds(.2),
        SessionStop = TimeSpan.FromSeconds(.1), WorkerExit = TimeSpan.FromSeconds(.1), HostLogoff = TimeSpan.FromSeconds(.1),
        Cleanup = TimeSpan.FromSeconds(1), HostTerminate = TimeSpan.FromSeconds(.1), Poll = TimeSpan.FromMilliseconds(5)
    };

    private sealed class FakeConnection(int session) : ICloneConnection
    {
        public string? Role { get; set; }
        public int PeerProcessId => 100 + session;
        public int PeerSessionId => session;
        private readonly List<string[]> sent = [];
        public bool Closed { get; private set; }
        public Action<string[]>? OnSend { get; set; }
        public ValueTask SendAsync(TimeSpan timeout, params string[] parts)
        {
            lock (sent) sent.Add(parts);
            OnSend?.Invoke(parts);
            return ValueTask.CompletedTask;
        }
        public void Close() => Closed = true;
        public bool Received(string command)
        {
            lock (sent) return sent.Any(parts => parts[0] == command);
        }
        public string[] Commands()
        {
            lock (sent) return sent.Select(parts => parts[0]).ToArray();
        }
        public string[] Find(string command)
        {
            lock (sent) return sent.Single(parts => parts[0] == command);
        }
    }

    private sealed class FakeProcess : ICloneHostProcess
    {
        private readonly TaskCompletionSource exit = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int Id => 100 + MainSession;
        public bool ExitOnTerminate { get; set; } = true;
        public bool HasExited => exit.Task.IsCompleted;
        public int ExitCode { get; private set; }
        public bool Terminated { get; private set; }
        public Task WaitForExitAsync(CancellationToken cancellationToken) => exit.Task.WaitAsync(cancellationToken);
        public void Terminate()
        {
            Terminated = true;
            if (ExitOnTerminate) Exit(-1);
        }
        public void Exit(int code) { ExitCode = code; exit.TrySetResult(); }
        public void Dispose() { }
    }

    private sealed class FakeSystem : ICloneSystem
    {
        private readonly List<string> calls = [];
        // 清理在后台线程继续写入，断言读取副本。
        public string[] Calls { get { lock (calls) return calls.ToArray(); } }
        public void ClearCalls() { lock (calls) calls.Clear(); }
        private void Record(string call) { lock (calls) calls.Add(call); }
        public FakeProcess? Host { get; private set; }
        public CloneCompatibility Compatibility { get; set; } = new([]);
        public ChildSessionProbe Probe { get; set; } = new(null);
        public bool LifecycleAvailable { get; set; } = true;
        public Exception? ProbeFailure { get; set; }
        public Action<FakeProcess>? OnHostStarted { get; set; }
        public bool Enabled { get; set; } = true;
        public bool LogoffClears { get; set; } = true;
        public TaskCompletionSource WorkerLaunched { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public string HostCrashLogPath => "crash.txt";
        public CloneCompatibility CheckCompatibility(int? ownedSessionId) => Compatibility;
        public ChildSessionProbe ProbeChildSession() => ProbeFailure is { } failure ? throw failure : Probe;
        public bool ChildSessionsEnabled => Enabled;
        public void EnableChildSessions() => Record("enable-child-sessions");
        public void EnableRemoteDesktop(CancellationToken cancellationToken) => Record("enable-rdp");
        public int RdpPort => 3389;
        public IReadOnlyList<string> SuppressAutoruns()
        {
            Record("suppress");
            return [];
        }
        public void RestoreAutoruns() => Record("restore");
        public void LogoffChildSession(int sessionId)
        {
            Record($"logoff {sessionId}");
            if (LogoffClears) Probe = new(null);
        }
        public ICloneHostProcess StartHost(CloneHostStart start)
        {
            Record("start-host");
            Host = new();
            OnHostStarted?.Invoke(Host);
            return Host;
        }
        public void LaunchWorker(CloneWorkerStart start, CancellationToken cancellationToken)
        {
            Record($"launch-worker {start.SessionId}");
            WorkerLaunched.TrySetResult();
        }
        public IDisposable? TryAcquireLifecycle()
        {
            if (!LifecycleAvailable) return null;
            Record("lifecycle-acquire");
            return new Release(() => Record("lifecycle-release"));
        }
        private sealed class Release(Action action) : IDisposable { public void Dispose() => action(); }
    }

    private sealed class FakeTransport : ICloneTransport
    {
        private Action<ICloneConnection, string[]>? message;
        private Action<ICloneConnection>? disconnect;
        private readonly TaskCompletionSource started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public string PipeName => "pipe";
        public int CurrentSessionId => MainSession;
        public void Start(Action<ICloneConnection, string[]> onMessage, Action<ICloneConnection> onDisconnect)
        {
            message = onMessage;
            disconnect = onDisconnect;
            started.TrySetResult();
        }
        public async Task Deliver(ICloneConnection connection, params string[] parts)
        {
            await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            message!(connection, parts);
        }
        public void Disconnect(ICloneConnection connection) => disconnect!(connection);
        public void Dispose() { }
    }

    private sealed class Observer : ICloneRunObserver
    {
        public List<string> Events { get; } = [];
        public List<long> Frames { get; } = [];
        public List<(string Kind, string Payload)> Messages { get; } = [];
        public bool Throws { get; set; }
        public void OnEvent(string payload)
        {
            if (Throws) throw new InvalidOperationException("观察者故障");
            Events.Add(payload);
        }
        public void OnFrame(long id, byte[] jpeg) => Frames.Add(id);
        public void OnMessage(string kind, string payload) => Messages.Add((kind, payload));
    }

    private sealed class Harness : IDisposable
    {
        public FakeSystem System { get; } = new();
        public FakeTransport Transport { get; } = new();
        public FakeConnection Host { get; } = new(MainSession);
        public FakeConnection Worker { get; } = new(ChildSession);
        public CloneController Controller { get; }
        public List<string> Log { get; } = [];
        public List<int> BeforeRuns { get; } = [];
        public string? Reject { get; set; }

        public Harness(CloneTimings? timings = null) =>
            Controller = new(System, Transport, message => { lock (Log) Log.Add(message); }, new()
            {
                Timings = timings ?? Fast,
                BeforeRun = (session, _) =>
                {
                    BeforeRuns.Add(session);
                    return Reject is { } reason ? throw new CloneException(reason) : Task.CompletedTask;
                }
            });

        public async Task WaitForStartedHost()
        {
            for (var i = 0; i < 500 && System.Host is null; i++) await Task.Delay(2);
            Assert.NotNull(System.Host);
        }

        public async Task ConnectHost()
        {
            await WaitForStartedHost();
            await Transport.Deliver(Host, "hello", CloneProtocol.HostRole, CloneProtocol.Version);
            System.Probe = new(ChildSession);
            await Transport.Deliver(Host, "rdp-connected", ChildSession.ToString());
            await System.WorkerLaunched.Task.WaitAsync(TimeSpan.FromSeconds(5));
        }

        public async Task StartReady(CloneStartOptions? options = null)
        {
            var start = Controller.StartAsync(options ?? new(), CancellationToken.None);
            await ConnectHost();
            await Transport.Deliver(Worker, "hello", CloneProtocol.WorkerRole, CloneProtocol.Version);
            await Transport.Deliver(Worker, "ready", ChildSession.ToString());
            await start.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(CloneState.Ready, Controller.Snapshot.State);
            Assert.Equal(ChildSession, Controller.Snapshot.SessionId);
        }

        public void Dispose() => Controller.Dispose();
    }

    private static Task WaitUntil(Func<bool> condition) => Task.Run(async () =>
    {
        for (var i = 0; i < 1000; i++)
        {
            if (condition()) return;
            await Task.Delay(5);
        }
        Assert.Fail("条件未在时限内满足");
    });

    [Fact]
    public async Task HealsLeftoverAutorunSuppressionOnCreation()
    {
        using var harness = new Harness();
        Assert.Contains("restore", harness.System.Calls);
    }

    [Fact]
    public async Task StartSuppressesAutorunsBeforeTheHostAndBecomesReady()
    {
        using var harness = new Harness();
        harness.System.ClearCalls();
        await harness.StartReady();
        Assert.Equal(["lifecycle-acquire", "suppress", "start-host", $"launch-worker {ChildSession}"], harness.System.Calls);
        Assert.True(harness.Controller.Snapshot.IsActive);
    }

    [Fact]
    public async Task AutorunsAreRestoredAfterTheLogonWindow()
    {
        using var harness = new Harness(Fast with { AutorunRestore = TimeSpan.FromMilliseconds(20) });
        harness.System.ClearCalls();
        await harness.StartReady();
        await WaitUntil(() => harness.System.Calls.Contains("restore"));
    }

    [Fact]
    public async Task UnsupportedEnvironmentFailsBeforeAnyHostStarts()
    {
        using var harness = new Harness();
        harness.System.Compatibility = new([new("管理员权限", CloneCheckStatus.Failed, "需要管理员权限")], NeedsElevation: true);
        var error = await Assert.ThrowsAsync<CloneException>(() => harness.Controller.StartAsync(new(), CancellationToken.None));
        Assert.Contains("需要管理员权限", error.Message);
        Assert.Null(harness.System.Host);
        Assert.DoesNotContain("suppress", harness.System.Calls);
        Assert.Equal(CloneState.Error, harness.Controller.Snapshot.State);
    }

    [Fact]
    public async Task FirstEnableAsksForRelogonInsteadOfConnecting()
    {
        using var harness = new Harness();
        harness.System.Enabled = false;
        var error = await Assert.ThrowsAsync<CloneException>(() => harness.Controller.StartAsync(new(), CancellationToken.None));
        Assert.Contains("重新登录", error.Message);
        Assert.Contains("enable-child-sessions", harness.System.Calls);
        Assert.Null(harness.System.Host);
    }

    [Fact]
    public async Task EnablesRemoteDesktopOnlyWhenAsked()
    {
        using var harness = new Harness();
        var start = harness.Controller.StartAsync(new(EnableRemoteDesktop: true), CancellationToken.None);
        await harness.WaitForStartedHost();
        Assert.Contains("enable-rdp", harness.System.Calls);
        await harness.Controller.ShutdownAsync(TimeSpan.FromSeconds(1));
        await Assert.ThrowsAsync<CloneException>(() => start.WaitAsync(TimeSpan.Zero));
    }

    [Theory]
    [InlineData("rdp-host", 2)]
    [InlineData("child-session", MainSession)]
    [InlineData("unknown", MainSession)]
    public async Task HelloFromTheWrongSessionIsRejected(string role, int session)
    {
        using var harness = new Harness();
        var start = harness.Controller.StartAsync(new(), CancellationToken.None);
        await harness.ConnectHost();
        var intruder = new FakeConnection(session);
        await harness.Transport.Deliver(intruder, "hello", role, CloneProtocol.Version);
        Assert.True(intruder.Closed);
        Assert.Null(intruder.Role);
        await harness.Controller.ShutdownAsync(TimeSpan.FromSeconds(1));
        await WaitUntil(() => start.IsCompleted || harness.Controller.Snapshot.State == CloneState.Idle);
    }

    [Fact]
    public async Task HelloWithWrongVersionIsRejected()
    {
        using var harness = new Harness();
        var start = harness.Controller.StartAsync(new(), CancellationToken.None);
        await harness.WaitForStartedHost();
        var stale = new FakeConnection(MainSession);
        await harness.Transport.Deliver(stale, "hello", CloneProtocol.HostRole, "0");
        Assert.True(stale.Closed);
        await harness.Controller.ShutdownAsync(TimeSpan.FromSeconds(1));
    }

    [Fact]
    public async Task ReportedSessionMustMatchWhatWindowsReturns()
    {
        using var harness = new Harness();
        var start = harness.Controller.StartAsync(new(), CancellationToken.None);
        await harness.WaitForStartedHost();
        await harness.Transport.Deliver(harness.Host, "hello", CloneProtocol.HostRole, CloneProtocol.Version);
        harness.System.Probe = new(99);
        await harness.Transport.Deliver(harness.Host, "rdp-connected", ChildSession.ToString());
        await Assert.ThrowsAsync<CloneException>(() => start.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.DoesNotContain(harness.System.Calls, call => call.StartsWith("launch-worker", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ConnectionTimeoutTerminatesTheHost()
    {
        using var harness = new Harness(Fast with { Connection = TimeSpan.FromMilliseconds(50) });
        var start = harness.Controller.StartAsync(new(), CancellationToken.None);
        var error = await Assert.ThrowsAsync<CloneException>(() => start.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Contains("未完成登录", error.Message);
        await WaitUntil(() => harness.System.Host is { Terminated: true });
        await WaitUntil(() => !harness.Controller.Snapshot.IsActive);
        Assert.Equal(CloneState.Error, harness.Controller.Snapshot.State);
    }

    [Fact]
    public async Task CancellingStartReleasesTheSession()
    {
        using var harness = new Harness();
        using var cancellation = new CancellationTokenSource();
        var start = harness.Controller.StartAsync(new(), cancellation.Token);
        await harness.WaitForStartedHost();
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => start.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.True(harness.System.Host!.Terminated);
        Assert.Equal(CloneState.Idle, harness.Controller.Snapshot.State);
    }

    [Fact]
    public async Task RdpFailureAfterRetriesIsReportedWithItsCodes()
    {
        using var harness = new Harness();
        var start = harness.Controller.StartAsync(new(), CancellationToken.None);
        await harness.WaitForStartedHost();
        await harness.Transport.Deliver(harness.Host, "hello", CloneProtocol.HostRole, CloneProtocol.Version);
        await harness.Transport.Deliver(harness.Host, "rdp-retrying", "1", "1", "connect", "2", "12", CloneProtocol.Encode("内部错误"));
        Assert.Contains("1/3", harness.Controller.Snapshot.Status);
        await harness.Transport.Deliver(harness.Host, "rdp-failed", "connect", "2", "12", CloneProtocol.Encode("内部错误"));
        var error = await Assert.ThrowsAsync<CloneException>(() => start.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Contains("code=2", error.Message);
        Assert.Contains("extended=12", error.Message);
    }

    [Fact]
    public async Task RunForwardsProgressAndReturnsToReady()
    {
        using var harness = new Harness();
        await harness.StartReady();
        var observer = new Observer();
        var run = harness.Controller.RunAsync(@"D:\request.json", observer, CancellationToken.None);
        await WaitUntil(() => harness.Worker.Received("run"));
        Assert.Equal(@"D:\request.json", CloneProtocol.Decode(harness.Worker.Find("run")[1]));
        Assert.Equal([ChildSession], harness.BeforeRuns);
        Assert.Equal(CloneState.Running, harness.Controller.Snapshot.State);
        var item = "{\"Rule\":\"mirror.floor\"}";
        await harness.Transport.Deliver(harness.Worker, "event", CloneProtocol.Encode(item));
        await harness.Transport.Deliver(harness.Worker, "frame", "12", Convert.ToBase64String([1, 2, 3]));
        await harness.Transport.Deliver(harness.Worker, "message", "mirror-queue", CloneProtocol.Encode(@"D:\queue.json"));
        await harness.Transport.Deliver(harness.Worker, "result", "Completed", CloneProtocol.Encode("完成"), CloneProtocol.Encode("{\"n\":40}"));
        var result = await run.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(new CloneRunResult(CloneRunOutcome.Completed, "完成", "{\"n\":40}"), result);
        Assert.Equal(item, observer.Events.Single());
        Assert.Equal(12, observer.Frames.Single());
        Assert.Equal(("mirror-queue", @"D:\queue.json"), observer.Messages.Single());
        Assert.Equal(CloneState.Ready, harness.Controller.Snapshot.State);
    }

    [Fact]
    public async Task BeforeRunCanRejectTheRun()
    {
        using var harness = new Harness();
        await harness.StartReady();
        harness.Reject = "《边狱公司》在主桌面运行";
        var error = await Assert.ThrowsAsync<CloneException>(() => harness.Controller.RunAsync("r", new Observer(), CancellationToken.None));
        Assert.Contains("主桌面", error.Message);
        Assert.False(harness.Worker.Received("run"));
        Assert.Equal(CloneState.Ready, harness.Controller.Snapshot.State);
    }

    [Fact]
    public async Task CancellingARunAsksTheWorkerToStopCooperatively()
    {
        using var harness = new Harness();
        await harness.StartReady();
        using var cancellation = new CancellationTokenSource();
        harness.Worker.OnSend = parts =>
        {
            if (parts[0] == "stop") _ = harness.Transport.Deliver(harness.Worker, "result", "Cancelled", CloneProtocol.Encode("已停止"), CloneProtocol.Encode(""));
        };
        var run = harness.Controller.RunAsync("r", new Observer(), cancellation.Token);
        await WaitUntil(() => harness.Worker.Received("run"));
        cancellation.Cancel();
        var result = await run.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(CloneRunOutcome.Cancelled, result.Outcome);
        Assert.Equal(CloneState.Ready, harness.Controller.Snapshot.State);
        Assert.Contains("分身任务已停止", harness.Controller.Snapshot.Status);
    }

    [Fact]
    public async Task UnresponsiveWorkerDoesNotHoldTheCallerButBlocksNewRuns()
    {
        using var harness = new Harness();
        await harness.StartReady();
        using var cancellation = new CancellationTokenSource();
        var run = harness.Controller.RunAsync("r", new Observer(), cancellation.Token);
        await WaitUntil(() => harness.Worker.Received("run"));
        cancellation.Cancel();
        var result = await run.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(CloneRunOutcome.Failed, result.Outcome);
        Assert.Equal(CloneState.Running, harness.Controller.Snapshot.State);
        await Assert.ThrowsAsync<CloneException>(() => harness.Controller.RunAsync("r", new Observer(), CancellationToken.None));
    }

    [Fact]
    public async Task LosingTheWorkerFailsTheRunAndCleansUp()
    {
        using var harness = new Harness();
        await harness.StartReady();
        var run = harness.Controller.RunAsync("r", new Observer(), CancellationToken.None);
        await WaitUntil(() => harness.Worker.Received("run"));
        harness.Transport.Disconnect(harness.Worker);
        var result = await run.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(CloneRunOutcome.Failed, result.Outcome);
        Assert.Contains("意外断开", result.Reason);
        await WaitUntil(() => harness.Controller.Snapshot is { State: CloneState.Error, IsActive: false });
        Assert.Contains("意外断开", harness.Controller.Snapshot.Status);
        Assert.Contains($"logoff {ChildSession}", harness.System.Calls);
    }

    [Fact]
    public async Task UnexpectedHostExitIsReportedWithItsCrashLog()
    {
        using var harness = new Harness();
        await harness.StartReady();
        harness.System.Host!.Exit(3);
        await WaitUntil(() => harness.Controller.Snapshot.Status.Contains("crash.txt", StringComparison.Ordinal));
        Assert.Contains("exit=3", harness.Controller.Snapshot.Status);
    }

    [Fact]
    public async Task ShutdownStopsTheRunThenTheWorkerThenLogsOff()
    {
        using var harness = new Harness();
        await harness.StartReady();
        harness.Worker.OnSend = parts =>
        {
            if (parts[0] == "stop") _ = harness.Transport.Deliver(harness.Worker, "result", "Cancelled", CloneProtocol.Encode("已停止"), CloneProtocol.Encode(""));
            if (parts[0] == "shutdown") harness.Transport.Disconnect(harness.Worker);
        };
        var run = harness.Controller.RunAsync("r", new Observer(), CancellationToken.None);
        await WaitUntil(() => harness.Worker.Received("run"));
        Assert.True(await harness.Controller.ShutdownAsync(TimeSpan.FromSeconds(2)));
        Assert.Equal(["run", "stop", "shutdown"], harness.Worker.Commands());
        Assert.True(harness.Host.Received("logoff"));
        Assert.Contains($"logoff {ChildSession}", harness.System.Calls);
        Assert.True(harness.System.Host!.Terminated);
        Assert.Equal(CloneState.Idle, harness.Controller.Snapshot.State);
        Assert.False(harness.Controller.Snapshot.IsActive);
        Assert.Equal(CloneRunOutcome.Cancelled, (await run).Outcome);
    }

    [Fact]
    public async Task UnconfirmedLogoffKeepsTheHostAndStaysInError()
    {
        using var harness = new Harness();
        await harness.StartReady();
        harness.System.LogoffClears = false;
        Assert.False(await harness.Controller.ShutdownAsync(TimeSpan.FromSeconds(.3)));
        Assert.False(harness.System.Host!.Terminated);
        Assert.Equal(CloneState.Error, harness.Controller.Snapshot.State);
        Assert.True(harness.Controller.Snapshot.IsActive);
        await Assert.ThrowsAsync<CloneException>(() => harness.Controller.StartAsync(new(), CancellationToken.None));
    }

    [Fact]
    public async Task StaleSessionIsReportedAsNeedingWindowsSignOut()
    {
        using var harness = new Harness();
        await harness.StartReady();
        harness.System.Probe = new(ChildSession, Stale: true);
        Assert.False(await harness.Controller.ShutdownAsync(TimeSpan.FromSeconds(1)));
        Assert.Contains("注销 Windows", harness.Controller.Snapshot.Status);
        Assert.False(harness.Controller.Snapshot.IsActive);
    }

    [Fact]
    public async Task ForeignSessionIsNeverLoggedOff()
    {
        using var harness = new Harness();
        harness.System.Compatibility = new([new("现有会话", CloneCheckStatus.Failed, "检测到不属于本程序的 Child Session")]);
        harness.System.Probe = new(42);
        await Assert.ThrowsAsync<CloneException>(() => harness.Controller.StartAsync(new(), CancellationToken.None));
        await WaitUntil(() => !harness.Controller.Snapshot.IsActive);
        Assert.True(await harness.Controller.ShutdownAsync(TimeSpan.FromSeconds(1)));
        Assert.DoesNotContain(harness.System.Calls, call => call.StartsWith("logoff", StringComparison.Ordinal));
    }

    [Fact]
    public async Task WindowCommandsReachTheHostAndItsEchoUpdatesTheSnapshot()
    {
        using var harness = new Harness();
        await harness.StartReady();
        harness.Controller.ShowWindow(false);
        harness.Controller.SetMuted(true);
        harness.Controller.SetInputBlocked(true);
        await WaitUntil(() => harness.Host.Commands().Count(command => command == "tool-set") == 2 && harness.Host.Received("hide"));
        await harness.Transport.Deliver(harness.Host, "hidden");
        await harness.Transport.Deliver(harness.Host, "tool-state", "mute", "1", "1");
        await harness.Transport.Deliver(harness.Host, "tool-state", "input", "1", "1");
        var snapshot = harness.Controller.Snapshot;
        Assert.False(snapshot.WindowVisible);
        Assert.True(snapshot.Muted);
        Assert.True(snapshot.InputBlocked);
    }

    [Fact]
    public async Task WorkerHelloAfterReadyIsRejected()
    {
        using var harness = new Harness();
        await harness.StartReady();
        var intruder = new FakeConnection(ChildSession);
        await harness.Transport.Deliver(intruder, "hello", CloneProtocol.WorkerRole, CloneProtocol.Version);
        Assert.True(intruder.Closed);
        Assert.False(harness.Worker.Closed);
        await harness.Transport.Deliver(intruder, "error", CloneProtocol.Encode("冒充"));
        Assert.Equal(CloneState.Ready, harness.Controller.Snapshot.State);
    }

    [Fact]
    public async Task ASecondStartJoinsTheOneInProgress()
    {
        using var harness = new Harness();
        var first = harness.Controller.StartAsync(new(), CancellationToken.None);
        var second = harness.Controller.StartAsync(new(), CancellationToken.None);
        await harness.ConnectHost();
        await harness.Transport.Deliver(harness.Worker, "hello", CloneProtocol.WorkerRole, CloneProtocol.Version);
        await harness.Transport.Deliver(harness.Worker, "ready", ChildSession.ToString());
        await Task.WhenAll(first, second).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Single(harness.System.Calls, call => call == "start-host");
    }

    [Fact]
    public async Task MalformedOrFailingWorkerMessagesDoNotTearDownTheClone()
    {
        using var harness = new Harness();
        await harness.StartReady();
        var observer = new Observer { Throws = true };
        var run = harness.Controller.RunAsync("r", observer, CancellationToken.None);
        await WaitUntil(() => harness.Worker.Received("run"));
        await harness.Transport.Deliver(harness.Worker, "frame", "x", "不是Base64");
        await harness.Transport.Deliver(harness.Worker, "event", CloneProtocol.Encode("{}"));
        await harness.Transport.Deliver(harness.Worker, "unknown");
        Assert.Equal(CloneState.Running, harness.Controller.Snapshot.State);
        await harness.Transport.Deliver(harness.Worker, "result", "Bogus", CloneProtocol.Encode("坏结果"), CloneProtocol.Encode(""));
        Assert.Equal(CloneRunOutcome.Failed, (await run.WaitAsync(TimeSpan.FromSeconds(5))).Outcome);
        Assert.Equal(CloneState.Ready, harness.Controller.Snapshot.State);
    }

    [Fact]
    public async Task SessionIsReleasedEvenWhenTheHostOutlivesTermination()
    {
        using var harness = new Harness();
        await harness.StartReady();
        harness.System.Host!.ExitOnTerminate = false;
        Assert.False(await harness.Controller.ShutdownAsync(TimeSpan.FromSeconds(.5)));
        var snapshot = harness.Controller.Snapshot;
        Assert.Null(snapshot.SessionId);
        Assert.True(harness.System.Host.Terminated);
        Assert.Contains("RDP 宿主未退出", snapshot.Status);
        harness.System.Host.Exit(-1);
        await WaitUntil(() => harness.Controller.Snapshot.State == CloneState.Idle);
        Assert.False(harness.Controller.Snapshot.IsActive);
        Assert.Contains("lifecycle-release", harness.System.Calls);
    }

    [Fact]
    public async Task ProbeFailureDuringShutdownEndsInErrorInsteadOfHanging()
    {
        using var harness = new Harness();
        await harness.StartReady();
        harness.System.ProbeFailure = new InvalidOperationException("WTS 故障");
        Assert.False(await harness.Controller.ShutdownAsync(TimeSpan.FromSeconds(.5)));
        Assert.Equal(CloneState.Error, harness.Controller.Snapshot.State);
        Assert.Contains("无法查询", harness.Controller.Snapshot.Status);
    }

    [Fact]
    public async Task CancellingAJoinedStartDoesNotStopTheOriginal()
    {
        using var harness = new Harness();
        var first = harness.Controller.StartAsync(new(), CancellationToken.None);
        using var cancellation = new CancellationTokenSource();
        var joined = harness.Controller.StartAsync(new(), cancellation.Token);
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => joined);
        await harness.ConnectHost();
        await harness.Transport.Deliver(harness.Worker, "hello", CloneProtocol.WorkerRole, CloneProtocol.Version);
        await harness.Transport.Deliver(harness.Worker, "ready", ChildSession.ToString());
        await first.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(CloneState.Ready, harness.Controller.Snapshot.State);
    }

    [Fact]
    public async Task AnotherProgramHoldingTheCloneBlocksStart()
    {
        using var harness = new Harness();
        harness.System.LifecycleAvailable = false;
        var error = await Assert.ThrowsAsync<CloneException>(() => harness.Controller.StartAsync(new(), CancellationToken.None));
        Assert.Contains("另一个程序", error.Message);
        Assert.DoesNotContain("start-host", harness.System.Calls);
    }

    [Fact]
    public async Task LifecycleIsReleasedOnlyAfterTheSessionIsGone()
    {
        using var harness = new Harness();
        await harness.StartReady();
        Assert.DoesNotContain("lifecycle-release", harness.System.Calls.SkipWhile(call => call != "start-host"));
        Assert.True(await harness.Controller.ShutdownAsync(TimeSpan.FromSeconds(1)));
        Assert.Equal("lifecycle-release", harness.System.Calls.Last(call => call.StartsWith("lifecycle")));
    }

    [Fact]
    public async Task ConnectionTimeoutLogsOffTheCandidateSession()
    {
        using var harness = new Harness(Fast with { Connection = TimeSpan.FromMilliseconds(80) });
        var start = harness.Controller.StartAsync(new(), CancellationToken.None);
        await harness.WaitForStartedHost();
        await harness.Transport.Deliver(harness.Host, "hello", CloneProtocol.HostRole, CloneProtocol.Version);
        await harness.Transport.Deliver(harness.Host, "rdp-diagnostic", "candidate-session-id", ChildSession.ToString());
        harness.System.Probe = new(ChildSession);
        await Assert.ThrowsAsync<CloneException>(() => start.WaitAsync(TimeSpan.FromSeconds(5)));
        await WaitUntil(() => harness.System.Calls.Contains($"logoff {ChildSession}"));
        await WaitUntil(() => harness.Controller.Snapshot.State == CloneState.Error && !harness.Controller.Snapshot.IsActive);
    }

    [Fact]
    public async Task SnapshotShowsEffectiveMuteSeparatelyFromTheRequest()
    {
        using var harness = new Harness();
        await harness.StartReady();
        // 窗口隐藏时宿主自动静音：用户没有要求，实际已静音。
        await harness.Transport.Deliver(harness.Host, "tool-state", "mute", "0", "1");
        var snapshot = harness.Controller.Snapshot;
        Assert.True(snapshot.Muted);
        Assert.False(snapshot.MuteRequested);
        Assert.True(await harness.Controller.ShutdownAsync(TimeSpan.FromSeconds(1)));
        Assert.False(harness.Controller.Snapshot.Muted);
    }

    [Fact]
    public async Task StartOptionsApplyMuteAndInputBlockOnceReady()
    {
        using var harness = new Harness();
        await harness.StartReady(new(Muted: true, BlockInput: true));
        await WaitUntil(() => harness.Host.Commands().Count(command => command == "tool-set") == 2);
    }

    [Fact]
    public async Task HostHelloFromAnotherProcessIsRejected()
    {
        using var harness = new Harness();
        var start = harness.Controller.StartAsync(new(), CancellationToken.None);
        await harness.WaitForStartedHost();
        var impostor = new FakeConnection(MainSession + 1000) { };
        await harness.Transport.Deliver(impostor, "hello", CloneProtocol.HostRole, CloneProtocol.Version);
        Assert.True(impostor.Closed);
        await harness.Controller.ShutdownAsync(TimeSpan.FromSeconds(1));
        await Assert.ThrowsAsync<CloneException>(() => start.WaitAsync(TimeSpan.FromSeconds(1)));
    }
}
