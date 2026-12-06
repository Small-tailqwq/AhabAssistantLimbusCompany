using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Text.Json;
using AALC.Core.Features.Mirror;
using AALC.Platform.Windows.DesktopClone;
using AALC.Runtime;
using AALC.Runtime.Configuration;
using AALC.Runtime.DesktopClone;
using AALC.Runtime.Mail;
using AALC.Vision;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DesktopClone;
using DesktopClone.Windows;

namespace AALC.Desktop;

public sealed record CloneCheckRow(string Name, string Detail, bool Passed, bool Warning, bool Failed);

public partial class MainViewModel
{
    private static readonly TimeSpan CloneLogoffTimeout = TimeSpan.FromSeconds(30);
    // 宿主没有回显时，开关在这段时间后退回实际状态。
    private static readonly TimeSpan CloneEchoTimeout = TimeSpan.FromSeconds(2);
    private CloneController? cloneController;
    private WindowsCloneSystem? cloneSystem;
    private Action? confirmedCloneAction;
    private bool cloneRiskAccepted;
    private bool cloneCheckedOnce;
    private bool cloneStopping;
    private bool cloneSoundOn = true;
    private bool cloneInputOn;
    private bool cloneWindowVisible;
    private CloneSnapshot? lastConnectedSnapshot;
    private CancellationTokenSource? cloneStartCancellation;

    public ObservableCollection<CloneCheckRow> CloneChecks { get; } = [];
    [ObservableProperty] private bool cloneChecked;
    [ObservableProperty] private bool runTasksInClone;
    [ObservableProperty] private bool showCloneOnStart = true;
    [ObservableProperty] private bool ignoreCloneRemoteWarning;
    [ObservableProperty] private bool muteCloneOnStart;
    [ObservableProperty] private bool blockCloneInputOnStart = true;
    [ObservableProperty] private string cloneStatus = "未启动";
    [ObservableProperty] private string cloneError = "";
    [ObservableProperty] private bool cloneNeedsElevation;
    [ObservableProperty] private bool cloneCanEnableRemoteDesktop;
    [ObservableProperty] private string cloneConfirmation = "";
    [ObservableProperty] private string cloneConfirmLabel = "";
    [ObservableProperty] private bool cloneConfirmationDanger;
    [ObservableProperty] private bool cloneConfirming;
    [ObservableProperty] private bool cloneConnecting;
    [ObservableProperty] private bool cloneFailed;
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(ToggleCloneCommand))]
    [NotifyPropertyChangedFor(nameof(CloneIdle), nameof(CloneActionLabel))]
    private bool cloneActive;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(CloneIdle))]
    [NotifyCanExecuteChangedFor(nameof(ToggleCloneCommand))]
    private bool cloneBusy;
    [ObservableProperty] private bool cloneConnected;
    public bool CloneIdle => !CloneActive && !CloneBusy;
    public string CloneActionLabel => CloneActive ? "停止并注销" : "启动分身";

    public bool CloneWindowVisible
    {
        get => cloneWindowVisible;
        set { if (SetProperty(ref cloneWindowVisible, value)) SendCloneToggle(controller => controller.ShowWindow(value)); }
    }

    /// <summary>开关显示宿主回报的实际状态；失败时回到实际值。</summary>
    public bool CloneSoundOn
    {
        get => cloneSoundOn;
        set
        {
            if (!SetProperty(ref cloneSoundOn, value)) return;
            MuteCloneOnStart = !value;
            SendCloneToggle(controller => controller.SetMuted(!value));
        }
    }

    public bool CloneInputOn
    {
        get => cloneInputOn;
        set
        {
            if (!SetProperty(ref cloneInputOn, value)) return;
            BlockCloneInputOnStart = !value;
            SendCloneToggle(controller => controller.SetInputBlocked(!value));
        }
    }

    private void SendCloneToggle(Action<CloneController> send)
    {
        if (cloneController is not { } controller) return;
        send(controller);
        DispatcherTimer.RunOnce(ApplyCloneSnapshot, CloneEchoTimeout);
    }

    private WindowsCloneSystem CloneSystem => cloneSystem ??= new(LimbusClone.SystemOptions(
        Environment.ProcessPath ?? throw new CloneException("无法确定 AAALC 程序路径"), EvidencePaths.ResolveRoot()));

    /// <summary>首次使用时创建，不计入主界面启动。</summary>
    private CloneController Clone
    {
        get
        {
            if (cloneController is not null) return cloneController;
            var server = new ClonePipeServer(log: LogClone);
            cloneController = new(CloneSystem, server, LogClone, LimbusClone.ControllerOptions());
            cloneController.Changed += () => Dispatcher.UIThread.Post(ApplyCloneSnapshot);
            return cloneController;
        }
    }

    private static void LogClone(string message)
    {
        try
        {
            var path = EvidencePaths.RequireExternalPath(Path.Combine(EvidencePaths.ResolveRoot(), "clone", "logs", $"root-{DateTime.Now:yyyyMMdd}.log"));
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            lock (CloneLogLock) File.AppendAllText(path, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} {message}\n");
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidDataException) { }
    }
    private static readonly object CloneLogLock = new();

    private void LoadCloneSettings(CloneSettings settings)
    {
        RunTasksInClone = settings.RunTasksInClone;
        ShowCloneOnStart = settings.ShowWindowOnStart;
        IgnoreCloneRemoteWarning = settings.IgnoreRemoteControlWarning;
        MuteCloneOnStart = settings.MuteOnStart;
        BlockCloneInputOnStart = settings.BlockInputOnStart;
    }

    private CloneSettings GetCloneSettings() =>
        new(RunTasksInClone, ShowCloneOnStart, IgnoreCloneRemoteWarning, MuteCloneOnStart, BlockCloneInputOnStart);

    private void SaveCloneSettings()
    {
        if (applyingAgentSettings) return;
        try { settingsStore.Save(settingsStore.Load() with { DesktopClone = GetCloneSettings() }); }
        catch (Exception exception) { CloneError = exception.Message; }
    }

    partial void OnRunTasksInCloneChanged(bool value) => SaveCloneSettings();
    partial void OnShowCloneOnStartChanged(bool value) => SaveCloneSettings();
    partial void OnIgnoreCloneRemoteWarningChanged(bool value) => SaveCloneSettings();

    // 未连接时开关显示下次启动的偏好。
    partial void OnMuteCloneOnStartChanged(bool value)
    {
        SaveCloneSettings();
        if (!CloneConnected) SetProperty(ref cloneSoundOn, !value, nameof(CloneSoundOn));
    }

    partial void OnBlockCloneInputOnStartChanged(bool value)
    {
        SaveCloneSettings();
        if (!CloneConnected) SetProperty(ref cloneInputOn, !value, nameof(CloneInputOn));
    }

    private CloneStartOptions CloneStartOptions() => new(ShowCloneOnStart, Muted: MuteCloneOnStart, BlockInput: BlockCloneInputOnStart);

    private void ApplyCloneSnapshot()
    {
        if (cloneController is null) return;
        var snapshot = cloneController.Snapshot;
        CloneActive = snapshot.IsActive || snapshot.State is CloneState.Connecting or CloneState.LaunchingWorker or CloneState.Ready or CloneState.Running or CloneState.Stopping;
        CloneConnected = snapshot.State is CloneState.Ready or CloneState.Running;
        CloneConnecting = snapshot.State is CloneState.Connecting or CloneState.LaunchingWorker or CloneState.Stopping;
        CloneFailed = snapshot.State == CloneState.Error;
        if (CloneFailed)
        {
            CloneError = snapshot.Status;
            CloneStatus = "出错";
        }
        else
        {
            CloneStatus = snapshot.SessionId is { } session && CloneConnected ? $"{snapshot.Status} · Session {session}" : snapshot.Status;
            if (snapshot.State != CloneState.Idle) CloneError = "";
        }
        // 会话中在宿主工具栏上的切换同样记为下次启动的偏好；只跟随会话内的变化，
        // 不让启动初期尚未回显的默认值覆盖偏好。
        if (CloneConnected && lastConnectedSnapshot is { } previous)
        {
            if (snapshot.MuteRequested != previous.MuteRequested) MuteCloneOnStart = snapshot.MuteRequested;
            if (snapshot.InputBlocked != previous.InputBlocked) BlockCloneInputOnStart = snapshot.InputBlocked;
        }
        lastConnectedSnapshot = CloneConnected ? snapshot : null;
        SetProperty(ref cloneWindowVisible, snapshot.WindowVisible, nameof(CloneWindowVisible));
        SetProperty(ref cloneSoundOn, CloneConnected ? !snapshot.Muted : !MuteCloneOnStart, nameof(CloneSoundOn));
        SetProperty(ref cloneInputOn, CloneConnected ? !snapshot.InputBlocked : !BlockCloneInputOnStart, nameof(CloneInputOn));
    }

    /// <summary>进入页面时读取一次环境，之后由兼容性检查按钮刷新。</summary>
    public void EnterClonePage()
    {
        if (cloneCheckedOnce) return;
        cloneCheckedOnce = true;
        SetProperty(ref cloneSoundOn, !MuteCloneOnStart, nameof(CloneSoundOn));
        SetProperty(ref cloneInputOn, !BlockCloneInputOnStart, nameof(CloneInputOn));
        CheckCloneCommand.Execute(null);
    }

    public void RestoreCloneAutoruns()
    {
        if (!AutorunGuard.IsActive) return;
        try { AutorunGuard.Restore(); }
        catch (Exception exception) { LogClone($"恢复登录自启动策略失败：{exception.Message}"); }
    }

    [RelayCommand]
    private async Task CheckCloneAsync()
    {
        var owned = cloneController?.Snapshot.SessionId;
        try
        {
            var system = CloneSystem;
            var result = await Task.Run(() => system.CheckCompatibility(owned));
            CloneChecks.Clear();
            foreach (var item in result.Items)
                CloneChecks.Add(new(item.Name, item.Detail, item.Status == CloneCheckStatus.Passed, item.Status == CloneCheckStatus.Warning, item.Status == CloneCheckStatus.Failed));
            CloneNeedsElevation = result.NeedsElevation;
            CloneCanEnableRemoteDesktop = result.CanEnableRemoteDesktop;
            CloneChecked = true;
        }
        catch (Exception exception) { CloneError = exception.Message; }
    }

    private static string? RemoteControlRisk(CloneCompatibility compatibility) =>
        compatibility.Items.FirstOrDefault(item => item.Kind == CloneCheckKind.RemoteControl && item.Status != CloneCheckStatus.Passed)?.Detail;

    private bool CanToggleClone() => CloneActive ? !cloneStopping : !CloneBusy;

    // 允许并发执行：连接期间再次点击即取消启动，控制器随之注销本次会话。
    [RelayCommand(CanExecute = nameof(CanToggleClone), AllowConcurrentExecutions = true)]
    private Task ToggleCloneAsync()
    {
        if (!CloneActive) return StartCloneAsync();
        if (cloneStartCancellation is { } starting)
        {
            starting.Cancel();
            return Task.CompletedTask;
        }
        AskClone("这会停止分身任务并关闭分身桌面中的所有程序。", "停止并注销", true, () => _ = LogoffCloneAsync());
        return Task.CompletedTask;
    }

    private async Task StartCloneAsync()
    {
        CancelCloneConfirmation();
        CloneBusy = true;
        try
        {
            var compatibility = await Task.Run(() => CloneSystem.CheckCompatibility(null));
            if (compatibility.Supported && RemoteControlRisk(compatibility) is { } risk && !IgnoreCloneRemoteWarning && !cloneRiskAccepted)
            {
                AskClone(risk, "继续启动", false, () =>
                {
                    cloneRiskAccepted = true;
                    ToggleCloneCommand.Execute(null);
                });
                return;
            }
            using var cancellation = cloneStartCancellation = new();
            await Clone.StartAsync(CloneStartOptions(), cancellation.Token);
        }
        catch (OperationCanceledException) when (cloneStartCancellation?.IsCancellationRequested == true) { }
        catch (Exception exception) { CloneError = exception.Message; }
        finally
        {
            cloneStartCancellation = null;
            CloneBusy = false;
            ApplyCloneSnapshot();
            await CheckCloneAsync();
        }
    }

    private async Task LogoffCloneAsync()
    {
        Stop();
        CloneBusy = true;
        cloneStopping = true;
        ToggleCloneCommand.NotifyCanExecuteChanged();
        try
        {
            if (!await Clone.ShutdownAsync(CloneLogoffTimeout) && CloneError.Length == 0) CloneError = "Windows 尚未确认 Child Session 已注销，请重试";
        }
        catch (Exception exception) { CloneError = exception.Message; }
        finally
        {
            cloneStopping = false;
            CloneBusy = false;
            ApplyCloneSnapshot();
            ToggleCloneCommand.NotifyCanExecuteChanged();
            await CheckCloneAsync();
        }
    }

    [RelayCommand]
    private void EnableCloneRemoteDesktop() => AskClone(
        "这会开启 Windows 远程桌面，允许符合 Windows 权限规则的设备通过网络请求远程连接。", "开启远程桌面", false, () => _ = EnableRemoteDesktopAsync());

    private async Task EnableRemoteDesktopAsync()
    {
        CloneBusy = true;
        try { await Task.Run(() => CloneSystem.EnableRemoteDesktop(CancellationToken.None)); }
        catch (Exception exception) { CloneError = exception.Message; }
        finally
        {
            CloneBusy = false;
            await CheckCloneAsync();
        }
    }

    [RelayCommand]
    private void RestartElevated()
    {
        try
        {
            var information = new ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute = true, Verb = "runas" };
            foreach (var argument in Environment.GetCommandLineArgs().Skip(1)) information.ArgumentList.Add(argument);
            Process.Start(information)?.Dispose();
            (Avalonia.Application.Current?.ApplicationLifetime as IClassicDesktopStyleApplicationLifetime)?.Shutdown();
        }
        // 用户在 UAC 提示上选择“否”。
        catch (Win32Exception exception) when (exception.NativeErrorCode == 1223) { }
        catch (Exception exception) { CloneError = exception.Message; }
    }

    private void AskClone(string text, string label, bool danger, Action action)
    {
        CloneConfirmation = text;
        CloneConfirmLabel = label;
        CloneConfirmationDanger = danger;
        confirmedCloneAction = action;
        CloneConfirming = true;
    }

    [RelayCommand]
    private void ConfirmClone()
    {
        var action = confirmedCloneAction;
        CancelCloneConfirmation();
        action?.Invoke();
    }

    [RelayCommand]
    private void CancelCloneConfirmation()
    {
        confirmedCloneAction = null;
        CloneConfirming = false;
    }

    private async Task RunInCloneAsync(CloneTaskRequest request)
    {
        var clone = Clone;
        var start = CloneStartOptions();
        if (!clone.Snapshot.IsActive && !IgnoreCloneRemoteWarning && !cloneRiskAccepted)
        {
            var compatibility = await Task.Run(() => CloneSystem.CheckCompatibility(null));
            if (RemoteControlRisk(compatibility) is { } risk)
            {
                Error = $"{risk}。请先在桌面分身页确认后启动";
                return;
            }
        }
        RequestMonitor();
        var observer = new LimbusCloneObserver(Publish, OnCloneFrame, OnCloneMirrorQueue, LogClone);
        await RunAsync(async token =>
        {
            try
            {
                await clone.StartAsync(start, token);
                return LimbusClone.FromClone(await clone.RunAsync((request with { GameExecutable = GameExecutable() }).Save(), observer, token));
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { return new(RunOutcome.Cancelled, "已停止", 0, 0); }
        }, request.Kind);
    }

    private void OnCloneFrame(long id, byte[] jpeg)
    {
        try { UpdatePreview(FramePreview.Decode(id, jpeg)); }
        catch (InvalidDataException exception) { LogClone(exception.Message); }
    }

    private void OnCloneMirrorQueue(string path)
    {
        try
        {
            var teams = JsonSerializer.Deserialize<MirrorTeamOptions[]>(File.ReadAllText(path)) ?? throw new InvalidDataException("分身队伍队列为空");
            File.Delete(path);
            Dispatcher.UIThread.Post(() => { ReplaceMirrorTeams(teams); SaveDesktopSettings(); });
        }
        catch (Exception exception) when (exception is IOException or JsonException or InvalidDataException or UnauthorizedAccessException)
        {
            LogClone($"读取分身队伍队列失败：{exception.Message}");
        }
    }

    /// <summary>关闭窗口时调用，<paramref name="timeout"/> 是 5 秒关闭预算的剩余部分。</summary>
    public Task ShutdownCloneAsync(TimeSpan timeout) =>
        cloneController is null || timeout <= TimeSpan.Zero ? Task.CompletedTask : cloneController.ShutdownAsync(timeout);

    public void DisposeClone() => cloneController?.Dispose();
}
