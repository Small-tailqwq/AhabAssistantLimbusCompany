using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows.Forms;

namespace DesktopClone.Host
{
    internal sealed class HostForm : Form
    {
        private const string ProtocolVersion = "2";
        private const int InitialConnectionRetryCount = 3;
        private const int LogicalInitialWidth = 1280;
        private const int LogicalInitialHeight = 780;
        private const int LogicalMinimumWidth = 640;
        private const int LogicalMinimumHeight = 420;
        private const int LogicalViewerFrame = 2;

        // 主程序给宿主注销留 4 秒；这里各步上限之和控制在 2 秒内，留出进程退出与管道收尾的余量。
        private static readonly TimeSpan ActiveXStopWait = TimeSpan.FromMilliseconds(500);
        private static readonly TimeSpan DisconnectEventWait = TimeSpan.FromMilliseconds(1000);
        private static readonly TimeSpan AudioRestoreWait = TimeSpan.FromMilliseconds(400);

        // 静音成功后低频补一次，覆盖期间新接入的音频端点；失败时按 AudioRetryInterval 重试。
        private static readonly TimeSpan MuteRefreshInterval = TimeSpan.FromSeconds(3);
        private static readonly TimeSpan AudioRetryInterval = TimeSpan.FromSeconds(2);

        private readonly RdpHost _rdpHost;
        private readonly Panel _viewerFrame;
        private readonly Panel _viewerPanel;
        private readonly HostToolbar _toolbar;
        private readonly AudioSessionController _audioSessionController;
        private readonly StreamReader _reader;
        private readonly StreamWriter _writer;
        private readonly object _writeLock = new object();
        private readonly object _sessionLock = new object();
        private readonly object _logoffLock = new object();
        private readonly object _uiCommandLock = new object();
        private readonly Queue<string> _pendingUiCommands =
            new Queue<string>();
        private readonly ManualResetEventSlim _rdpDisconnected =
            new ManualResetEventSlim(false);
        private readonly int _uiThreadId;
        private readonly int _desktopWidth;
        private readonly int _desktopHeight;
        private readonly int _rdpPort;
        private volatile bool _showRequested;
        private readonly string _connectingText;
        private readonly string _disconnectedText;
        private readonly System.Windows.Forms.Timer _statusTimer;
        private bool _ownershipFailed;
        private bool _reportedConnected;
        private volatile bool _logoffStarted;
        private volatile bool _connectionStarted;
        private int _fatalReported;
        private bool _shown;
        private bool _loginCompleted;
        private int _connectionRetryCount;
        private int _connectionGeneration;
        private DateTime? _retryAtUtc;
        private uint? _candidateSessionId;
        private uint? _ownedSessionId;
        private bool _userMuted;
        private bool _inputBlocked;
        private string _lastMuteReport;
        private string _lastInputReport;
        private bool _audioFailureReported;
        private bool _audioReady;
        private string _lastAudioFailureReport;
        private DateTime _nextAudioRetryUtc;
        private FormWindowState _windowStateBeforeHide =
            FormWindowState.Normal;
        private bool _initialDisplaySuppressed;

        internal HostForm(
            NamedPipeClientStream pipe,
            string title,
            string iconPath,
            int desktopWidth,
            int desktopHeight,
            int rdpPort,
            bool showOnStart)
        {
            _uiThreadId = Thread.CurrentThread.ManagedThreadId;
            _desktopWidth = desktopWidth;
            _desktopHeight = desktopHeight;
            _rdpPort = rdpPort;
            _showRequested = showOnStart;
            _connectingText = "正在创建桌面分身…";
            _disconnectedText = "桌面分身已断开";
            _reader = new StreamReader(pipe, new UTF8Encoding(false), false, 4096, true);
            _writer = new StreamWriter(pipe, new UTF8Encoding(false), 4096, true);
            _writer.AutoFlush = true;
            Send("hello\trdp-host\t" + ProtocolVersion);

            Text = title;
            // AutoScaleDimensions 保持为空：窗体不做自动缩放，尺寸直接按当前 DPI 换算成像素。
            AutoScaleMode = AutoScaleMode.Dpi;
            Size = new Size(
                LogicalToDeviceUnits(LogicalInitialWidth),
                LogicalToDeviceUnits(LogicalInitialHeight));
            MinimumSize = new Size(
                LogicalToDeviceUnits(LogicalMinimumWidth),
                LogicalToDeviceUnits(LogicalMinimumHeight));
            StartPosition = FormStartPosition.CenterScreen;
            BackColor = HostPalette.SurfaceWindow;
            ForeColor = HostPalette.TextPrimary;
            Font = HostPalette.BodyFont;
            _initialDisplaySuppressed = !showOnStart;
            if (_initialDisplaySuppressed)
            {
                Opacity = 0;
                ShowInTaskbar = false;
            }
            ApplyIcon(iconPath);

            _rdpHost = new RdpHost();
            _rdpHost.ConnectionFailed += OnRdpConnectionFailed;
            _rdpHost.LoginCompleted += OnRdpLoginCompleted;
            _rdpHost.Disconnected += delegate { _rdpDisconnected.Set(); };
            _viewerPanel = new Panel();
            _viewerPanel.BackColor = HostPalette.SurfaceInset;
            _viewerPanel.Dock = DockStyle.Fill;
            _viewerPanel.Controls.Add(_rdpHost);
            _viewerPanel.ClientSizeChanged += delegate { LayoutRdpHost(); };
            // 外框的留白固定存在，阻止输入时只换颜色，不改变 RDP 控件的尺寸。
            _viewerFrame = new Panel();
            _viewerFrame.BackColor = HostPalette.SurfaceInset;
            _viewerFrame.Dock = DockStyle.Fill;
            _viewerFrame.Padding = new Padding(LogicalToDeviceUnits(LogicalViewerFrame));
            _viewerFrame.Controls.Add(_viewerPanel);

            _toolbar = new HostToolbar();
            _toolbar.MuteClicked += delegate { SetUserMuted(!_userMuted); };
            _toolbar.InputClicked += delegate { SetInputBlocked(!_inputBlocked); };

            Controls.Add(_viewerFrame);
            Controls.Add(_toolbar);
            LayoutRdpHost();

            _audioSessionController = new AudioSessionController();
            // 这里不要碰 WASAPI。清理遗留静音推迟到 RDP 登录完成之后
            // （OnRdpLoginCompleted）：在 mstscax 建立自己的音频渲染流之前
            // 就创建本进程的音频会话，可能干扰它打开输出设备。
            ApplyInputBlocked();
            ApplyEffectiveMute();

            _statusTimer = new System.Windows.Forms.Timer();
            _statusTimer.Interval = 500;
            _statusTimer.Tick += PollConnectionState;

            Shown += OnShown;
            FormClosing += OnFormClosing;

            // 命令线程必须最后启动。它的 finally 会走 LogoffAndExitFromWorker，
            // 其中用到的字段都在上面赋值；构造期间断线也不会解引用 null。写端已
            // 就绪，握手消息先发无妨，控制端此时发来的命令由管道缓冲区暂存。
            Thread readerThread = new Thread(ReadCommands);
            readerThread.IsBackground = true;
            readerThread.Name = "DesktopClone Host Commands";
            readerThread.Start();
        }

        // 隐藏启动时窗口仍要走一次显示流程，不能抢走主桌面的焦点。
        protected override bool ShowWithoutActivation
        {
            get { return _initialDisplaySuppressed; }
        }

        // 隐藏时无法设置焦点，窗口被激活时 WinForms 会把焦点交给第一个开关；
        // 阻止输入期间每次激活都把焦点放回承载控件，避免一次空格切换开关。
        protected override void OnActivated(EventArgs eventArgs)
        {
            base.OnActivated(eventArgs);
            if (_inputBlocked)
            {
                _toolbar.TakeFocus();
            }
        }

        protected override void OnHandleCreated(EventArgs eventArgs)
        {
            base.OnHandleCreated(eventArgs);
            ApplyTitleBarTheme();
            // 首次显示前的命令由 OnShown 统一执行。之后句柄被重建（例如切换
            // ShowInTaskbar）期间到达的命令会进队列，在新句柄就绪后补发。
            if (_shown)
            {
                BeginInvoke(new Action(FlushPendingUiCommands));
            }
        }

        /// <remarks>
        /// 正常退出由 LogoffAndExitFromWorker 恢复音频后直接 Environment.Exit，不会走到
        /// 这里；这里只覆盖 Windows 关机或注销时窗体被真正关闭的路径。
        /// </remarks>
        protected override void Dispose(bool disposing)
        {
            if (disposing && _audioSessionController != null)
            {
                _audioSessionController.Dispose();
            }
            base.Dispose(disposing);
        }

        /// <summary>
        /// 未处理异常的出口：上报错误后走注销退出。UI 线程上调用时转到后台线程执行，
        /// 其他线程上调用时阻塞到进程退出，避免 CLR 先结束进程。
        /// </summary>
        internal void ExitAfterUnhandledException(Exception exception)
        {
            if (Interlocked.Exchange(ref _fatalReported, 1) != 0)
            {
                return;
            }
            SendError("RDP 宿主发生未处理的异常", exception);
            if (Thread.CurrentThread.ManagedThreadId != _uiThreadId)
            {
                LogoffAndExitFromWorker();
                return;
            }
            Thread logoffThread = new Thread(LogoffAndExitFromWorker);
            logoffThread.IsBackground = true;
            logoffThread.Name = "DesktopClone Host Fatal Logoff";
            logoffThread.Start();
        }

        private void ApplyIcon(string iconPath)
        {
            if (string.IsNullOrEmpty(iconPath) || !File.Exists(iconPath))
            {
                return;
            }
            try
            {
                Icon = new Icon(iconPath);
            }
            catch (Exception)
            {
                // 图标只影响外观，文件无效时保留默认图标。
            }
        }

        private void LayoutRdpHost()
        {
            if (_viewerPanel == null || _rdpHost == null)
            {
                return;
            }
            int availableWidth = _viewerPanel.ClientSize.Width;
            int availableHeight = _viewerPanel.ClientSize.Height;
            if (availableWidth <= 0
                || availableHeight <= 0
                || _desktopWidth <= 0
                || _desktopHeight <= 0)
            {
                return;
            }

            double scale = Math.Min(
                (double)availableWidth / _desktopWidth,
                (double)availableHeight / _desktopHeight);
            // 永远不把控件放大到超过会话分辨率。控件比远端画面大时，多出来的
            // 部分由 OCX 自己绘制成浅灰/白底，而 AxHost.BackColor 到不了被宿主
            // 的控件，我们无法改它。控件恰好等于（或小于）会话尺寸时 OCX 内部
            // 没有富余区域，所有留白都落在深色的 _viewerPanel 上。
            // SmartSizing 负责在窗口比会话小时等比缩小填满控件。
            scale = Math.Min(scale, 1.0);
            int width = Math.Max(
                1,
                Math.Min(
                    availableWidth,
                    (int)Math.Round(_desktopWidth * scale)));
            int height = Math.Max(
                1,
                Math.Min(
                    availableHeight,
                    (int)Math.Round(_desktopHeight * scale)));
            _rdpHost.SetBounds(
                (availableWidth - width) / 2,
                (availableHeight - height) / 2,
                width,
                height);
        }

        private void ApplyTitleBarTheme()
        {
            if (!IsHandleCreated)
            {
                return;
            }
            // 深色标题栏全系统可用；标题栏底色只有 Windows 11 支持，旧系统保留深色默认值。
            int enabled = 1;
            try
            {
                int result = NativeMethods.DwmSetWindowAttribute(
                    Handle,
                    NativeMethods.DwmUseImmersiveDarkMode,
                    ref enabled,
                    sizeof(int));
                if (result != 0)
                {
                    NativeMethods.DwmSetWindowAttribute(
                        Handle,
                        NativeMethods.DwmUseImmersiveDarkModeBefore20H1,
                        ref enabled,
                        sizeof(int));
                }
                SetTitleBarColor(NativeMethods.DwmCaptionColor, HostPalette.SurfaceWindow);
                SetTitleBarColor(NativeMethods.DwmBorderColor, HostPalette.BorderSubtle);
                SetTitleBarColor(NativeMethods.DwmTextColor, HostPalette.TextPrimary);
            }
            catch (DllNotFoundException)
            {
            }
            catch (EntryPointNotFoundException)
            {
            }
        }

        private void SetTitleBarColor(int attribute, Color color)
        {
            int colorRef = ColorTranslator.ToWin32(color);
            NativeMethods.DwmSetWindowAttribute(Handle, attribute, ref colorRef, sizeof(int));
        }

        private void SetUserMuted(bool muted)
        {
            _userMuted = muted;
            // 清空上次上报，保证这次命令一定有回显。
            _lastMuteReport = null;
            ApplyEffectiveMute();
        }

        /// <summary>按“用户静音或窗口隐藏”应用静音，并上报实际生效的结果。</summary>
        private void ApplyEffectiveMute()
        {
            bool desired = _userMuted || !_showRequested;
            if (!_audioReady)
            {
                // 登录完成前还没有远端音频流，无声可出；登录完成后按同一期望值真正应用。
                UpdateEffectiveMute(desired);
                return;
            }
            if (_audioSessionController.SetMuted(desired))
            {
                _audioFailureReported = false;
                _lastAudioFailureReport = null;
                _nextAudioRetryUtc = desired
                    ? DateTime.UtcNow + MuteRefreshInterval
                    : DateTime.MinValue;
                UpdateEffectiveMute(desired);
                return;
            }

            _nextAudioRetryUtc = DateTime.UtcNow + AudioRetryInterval;
            _audioFailureReported = true;
            // 静音失败时不能声称已静音；取消静音失败时仍有端点保持静音。
            UpdateEffectiveMute(
                !desired && _audioSessionController.TrackedEndpointCount > 0);
            string detail = _audioSessionController.LastError;
            string report = "failed"
                + " want=" + (desired ? "mute" : "unmute")
                + " tracked=" + _audioSessionController.TrackedEndpointCount
                + " detail=" + (string.IsNullOrEmpty(detail) ? "none" : detail);
            // 按内容去重而不是只报一次：静音失败和取消静音失败是两种故障，
            // 只报首次会把后者隐藏。
            if (report != _lastAudioFailureReport)
            {
                _lastAudioFailureReport = report;
                Send("rdp-diagnostic\taudio-mute\t" + report);
            }
        }

        private void UpdateEffectiveMute(bool effective)
        {
            _toolbar.Muted = effective;
            ReportToolState("mute", _userMuted, effective, ref _lastMuteReport);
        }

        private void SetInputBlocked(bool blocked)
        {
            _inputBlocked = blocked;
            _lastInputReport = null;
            ApplyInputBlocked();
        }

        private void ApplyInputBlocked()
        {
            if (_inputBlocked)
            {
                // 先移走焦点再禁用 RDP 控件，否则焦点会落在被禁用的窗口上。
                _toolbar.TakeFocus();
            }
            bool effective = _rdpHost.SetInputBlocked(_inputBlocked);
            _toolbar.InputBlocked = effective;
            _viewerFrame.BackColor = effective
                ? HostPalette.DangerBorder
                : HostPalette.SurfaceInset;
            ReportToolState("input", _inputBlocked, effective, ref _lastInputReport);
        }

        /// <summary>上报 tool-state；与上次上报相同则不重复发送。</summary>
        private void ReportToolState(
            string toolId,
            bool requested,
            bool effective,
            ref string lastReport)
        {
            string report = (requested ? "1" : "0") + "\t" + (effective ? "1" : "0");
            if (report == lastReport)
            {
                return;
            }
            lastReport = report;
            Send("tool-state\t" + toolId + "\t" + report);
        }

        private void RestoreInitialDisplaySettings()
        {
            if (!_initialDisplaySuppressed)
            {
                return;
            }
            _initialDisplaySuppressed = false;
            Opacity = 1;
            ShowInTaskbar = true;
        }

        private void SetDesktopVisible(bool visible)
        {
            if (visible)
            {
                RestoreInitialDisplaySettings();
                _showRequested = true;
                ApplyEffectiveMute();
                Show();
                FormWindowState restoreState = _windowStateBeforeHide;
                if (restoreState == FormWindowState.Minimized)
                {
                    restoreState = FormWindowState.Normal;
                }
                WindowState = restoreState;
                BringToFront();
                Activate();
                ApplyInputBlocked();
                Send("shown");
                return;
            }

            if (WindowState != FormWindowState.Minimized)
            {
                _windowStateBeforeHide = WindowState;
            }
            _showRequested = false;
            ApplyEffectiveMute();
            Hide();
            RestoreInitialDisplaySettings();
            Send("hidden");
        }

        private void OnShown(object sender, EventArgs eventArgs)
        {
            _shown = true;
            try
            {
                FlushPendingUiCommands();
                if (!_showRequested && Visible)
                {
                    SetDesktopVisible(false);
                }
                uint existingSessionId;
                bool childSessionRead = NativeMethods.WTSGetChildSessionId(
                    out existingSessionId);
                if (childSessionRead
                    && existingSessionId != NativeMethods.NoChildSessionId)
                {
                    throw new InvalidOperationException(
                        "检测到已有 Child Session，拒绝接管。");
                }
                if (!childSessionRead
                    && Marshal.GetLastWin32Error() != NativeMethods.ErrorNotFound)
                {
                    throw new InvalidOperationException(
                        "启动前无法确认 Child Session 为空。");
                }
                bool childSessionsEnabled;
                if (!NativeMethods.WTSIsChildSessionsEnabled(
                    out childSessionsEnabled))
                {
                    throw new InvalidOperationException(
                        "无法读取 Windows Child Session 启用状态。");
                }
                if (!childSessionsEnabled)
                {
                    throw new InvalidOperationException(
                        "Windows Child Session 尚未启用。");
                }
                // 从这里起出现的 Child Session 都由本进程的连接产生（启动前已确认为空），
                // 注销时据此认领尚未确认所有权的会话。
                _connectionStarted = true;
                StartRdpConnection();
                _statusTimer.Start();
            }
            catch (Exception exception)
            {
                SendError("启动 RDP Child Session 失败", exception);
            }
        }

        private void PollConnectionState(object sender, EventArgs eventArgs)
        {
            if (_logoffStarted)
            {
                return;
            }
            try
            {
                if ((_audioFailureReported
                        || _userMuted
                        || !_showRequested)
                    && DateTime.UtcNow >= _nextAudioRetryUtc)
                {
                    ApplyEffectiveMute();
                }
                if (_retryAtUtc.HasValue)
                {
                    PollConnectionRetry();
                    return;
                }

                int connected = _rdpHost.ConnectedState;
                if (connected == 1 && _loginCompleted && !HasReportedConnected())
                {
                    TryConfirmAndReportOwnedChildSession();
                }
                else if (connected == 0 && HasReportedConnected())
                {
                    lock (_sessionLock)
                    {
                        _reportedConnected = false;
                    }
                    Send("rdp-disconnected\t" + _rdpHost.ExtendedDisconnectReason);
                }
            }
            catch (Exception exception)
            {
                // 致命错误只报一次：主程序收到后会发 logoff。
                _statusTimer.Stop();
                SendError("读取 RDP Child Session 状态失败", exception);
            }
        }

        private void PollConnectionRetry()
        {
            if (DateTime.UtcNow < _retryAtUtc.Value)
            {
                return;
            }
            try
            {
                if (_rdpHost.ConnectedState != 0)
                {
                    _rdpHost.DisconnectSession();
                    _retryAtUtc = DateTime.UtcNow.AddMilliseconds(250);
                    return;
                }
                _retryAtUtc = null;
                StartRdpConnection();
            }
            catch (Exception exception)
            {
                _retryAtUtc = null;
                _statusTimer.Stop();
                Send(
                    "rdp-failed\tretry\t0\t0\t"
                    + Encode("重试 RDP 连接失败："
                        + exception.GetBaseException().Message));
            }
        }

        private void StartRdpConnection()
        {
            if (_logoffStarted)
            {
                return;
            }
            int generation = Interlocked.Increment(ref _connectionGeneration);
            _loginCompleted = false;
            lock (_sessionLock)
            {
                if (!_ownedSessionId.HasValue)
                {
                    _candidateSessionId = null;
                    _ownershipFailed = false;
                }
            }
            Thread discoveryThread = new Thread(new ThreadStart(
                delegate { DiscoverCandidateChildSession(generation); }));
            discoveryThread.IsBackground = true;
            discoveryThread.Name = "DesktopClone Child Session Discovery";
            discoveryThread.Start();
            _rdpHost.ConnectToChildSession(
                _desktopWidth,
                _desktopHeight,
                _rdpPort,
                _connectingText,
                _disconnectedText);
            ApplyInputBlocked();
            ApplyEffectiveMute();
        }

        private void OnRdpLoginCompleted(object sender, EventArgs eventArgs)
        {
            _loginCompleted = true;
            _retryAtUtc = null;
            _rdpHost.ApplySmartSizing();
            // 音频通道此时已建立，客户端渲染流也已就绪，这时清理上次遗留的
            // 静音才不会和 mstscax 抢音频设备的初始化。
            _audioSessionController.ClearStaleMutes();
            _audioReady = true;
            LayoutRdpHost();
            ApplyInputBlocked();
            ApplyEffectiveMute();
            if (!TryConfirmAndReportOwnedChildSession())
            {
                Send(
                    "rdp-diagnostic\tlogin-complete-session-id\tunavailable-"
                    + Marshal.GetLastWin32Error());
                int generation = Interlocked.CompareExchange(
                    ref _connectionGeneration,
                    0,
                    0);
                Thread confirmationThread = new Thread(new ThreadStart(
                    delegate { ConfirmOwnedChildSession(generation); }));
                confirmationThread.IsBackground = true;
                confirmationThread.Name = "DesktopClone Child Session Confirmation";
                confirmationThread.Start();
            }
            Send("rdp-login-complete");
        }

        private void DiscoverCandidateChildSession(int generation)
        {
            DateTime deadline = DateTime.UtcNow.AddSeconds(90);
            while (DateTime.UtcNow < deadline)
            {
                if (_logoffStarted)
                {
                    return;
                }
                if (generation != Interlocked.CompareExchange(
                    ref _connectionGeneration,
                    0,
                    0))
                {
                    return;
                }
                if (TryObserveCandidateChildSession())
                {
                    return;
                }
                Thread.Sleep(100);
            }
            if (!_logoffStarted)
            {
                Send("rdp-diagnostic\tsession-discovery\ttimeout");
            }
        }

        private bool TryObserveCandidateChildSession()
        {
            uint sessionId;
            if (!NativeMethods.WTSGetChildSessionId(out sessionId)
                || sessionId == NativeMethods.NoChildSessionId)
            {
                return false;
            }

            bool observed = false;
            lock (_sessionLock)
            {
                if (!_candidateSessionId.HasValue)
                {
                    _candidateSessionId = sessionId;
                    observed = true;
                }
                else if (_candidateSessionId.Value != sessionId)
                {
                    return false;
                }
            }
            if (observed)
            {
                Send("rdp-diagnostic\tcandidate-session-id\t" + sessionId);
                Send("rdp-transport-connected");
            }
            return true;
        }

        private void ConfirmOwnedChildSession(int generation)
        {
            DateTime deadline = DateTime.UtcNow.AddSeconds(10);
            while (DateTime.UtcNow < deadline)
            {
                if (generation != Interlocked.CompareExchange(
                    ref _connectionGeneration,
                    0,
                    0))
                {
                    return;
                }
                if (TryConfirmAndReportOwnedChildSession())
                {
                    return;
                }
                Thread.Sleep(100);
            }
            if (!_logoffStarted)
            {
                Send("rdp-diagnostic\tsession-confirmation\ttimeout");
            }
        }

        private bool TryConfirmAndReportOwnedChildSession()
        {
            uint? sessionToReport = null;
            string ownershipError = null;
            uint sessionId;
            if (!NativeMethods.WTSGetChildSessionId(out sessionId)
                || sessionId == NativeMethods.NoChildSessionId)
            {
                return false;
            }

            lock (_sessionLock)
            {
                if (_ownershipFailed)
                {
                    return true;
                }
                if (_ownedSessionId.HasValue)
                {
                    if (!_reportedConnected && !_logoffStarted)
                    {
                        _reportedConnected = true;
                        sessionToReport = _ownedSessionId.Value;
                    }
                }
                else
                {
                    if (_candidateSessionId.HasValue
                        && _candidateSessionId.Value != sessionId)
                    {
                        _ownershipFailed = true;
                        ownershipError =
                            "RDP 登录完成后的 Child Session 与连接期间观察值不一致。";
                    }
                    else
                    {
                        _candidateSessionId = sessionId;
                        _ownedSessionId = sessionId;
                        if (!_logoffStarted)
                        {
                            _reportedConnected = true;
                            sessionToReport = sessionId;
                        }
                    }
                }
            }

            if (ownershipError != null)
            {
                Send(
                    "rdp-failed\townership\t0\t0\t"
                    + Encode(ownershipError));
                return false;
            }
            if (sessionToReport.HasValue)
            {
                Send("rdp-connected\t" + sessionToReport.Value);
                if (!_showRequested && Visible)
                {
                    try
                    {
                        BeginInvoke(new Action(delegate
                        {
                            if (!_showRequested && !_logoffStarted)
                            {
                                SetDesktopVisible(false);
                            }
                        }));
                    }
                    catch (InvalidOperationException)
                    {
                    }
                }
            }
            return true;
        }

        private bool HasReportedConnected()
        {
            lock (_sessionLock)
            {
                return _reportedConnected;
            }
        }

        private void OnRdpConnectionFailed(
            object sender,
            RdpFailureEventArgs eventArgs)
        {
            if (_logoffStarted)
            {
                return;
            }
            _loginCompleted = false;
            Interlocked.Increment(ref _connectionGeneration);
            if (!HasReportedConnected()
                && eventArgs.Stage == "connect"
                && _connectionRetryCount < InitialConnectionRetryCount)
            {
                _connectionRetryCount++;
                int delaySeconds = 1 << (_connectionRetryCount - 1);
                _retryAtUtc = DateTime.UtcNow.AddSeconds(delaySeconds);
                Send(
                    "rdp-retrying\t"
                    + _connectionRetryCount
                    + "\t"
                    + delaySeconds
                    + "\t"
                    + eventArgs.Stage
                    + "\t"
                    + eventArgs.ErrorCode
                    + "\t"
                    + eventArgs.ExtendedErrorCode
                    + "\t"
                    + Encode(eventArgs.Description));
                return;
            }

            lock (_sessionLock)
            {
                _reportedConnected = false;
            }
            Send(
                "rdp-failed\t"
                + eventArgs.Stage
                + "\t"
                + eventArgs.ErrorCode
                + "\t"
                + eventArgs.ExtendedErrorCode
                + "\t"
                + Encode(eventArgs.Description));
        }

        private void ReadCommands()
        {
            try
            {
                string line;
                while ((line = _reader.ReadLine()) != null)
                {
                    string command = line.Trim();
                    if (command.Length == 0)
                    {
                        continue;
                    }
                    if (command == "logoff")
                    {
                        LogoffAndExitFromWorker();
                        return;
                    }
                    DispatchUiCommand(command);
                }
            }
            catch (IOException)
            {
            }
            catch (ObjectDisposedException)
            {
            }
            finally
            {
                LogoffAndExitFromWorker();
            }
        }

        private void DispatchUiCommand(string command)
        {
            if (!IsSupportedUiCommand(command))
            {
                return;
            }
            lock (_uiCommandLock)
            {
                if (_logoffStarted)
                {
                    return;
                }
                if (command == "show" || command == "hide")
                {
                    _showRequested = command == "show";
                }
                if (!IsHandleCreated)
                {
                    _pendingUiCommands.Enqueue(command);
                    return;
                }
            }
            try
            {
                BeginInvoke(new Action(delegate
                {
                    if (!_logoffStarted)
                    {
                        ExecuteCommand(command);
                    }
                }));
            }
            catch (InvalidOperationException)
            {
                if (!IsDisposed && !_logoffStarted)
                {
                    lock (_uiCommandLock)
                    {
                        _pendingUiCommands.Enqueue(command);
                    }
                }
            }
        }

        private static bool IsSupportedUiCommand(string command)
        {
            if (command == "show" || command == "hide")
            {
                return true;
            }
            string[] parts = command.Split(new char[] { '\t' });
            if (parts.Length == 3 && parts[0] == "tool-set")
            {
                bool knownTool = parts[1] == "mute" || parts[1] == "input";
                bool knownState = parts[2] == "0" || parts[2] == "1";
                return knownTool && knownState;
            }
            return false;
        }

        private void FlushPendingUiCommands()
        {
            Queue<string> commands = new Queue<string>();
            lock (_uiCommandLock)
            {
                while (_pendingUiCommands.Count != 0)
                {
                    commands.Enqueue(_pendingUiCommands.Dequeue());
                }
            }
            while (commands.Count != 0 && !_logoffStarted)
            {
                ExecuteCommand(commands.Dequeue());
            }
        }

        /// <summary>
        /// 停止 ActiveX → 注销本进程的 Child Session → 恢复音频 → 退出。
        /// 只在 ActiveX 确认停止且会话已注销（或从未建立）时上报 logged-off。
        /// </summary>
        private void LogoffAndExitFromWorker()
        {
            lock (_logoffLock)
            {
                if (_logoffStarted)
                {
                    return;
                }
                _logoffStarted = true;
            }
            Interlocked.Increment(ref _connectionGeneration);

            bool activeXStopped = StopActiveX();
            if (!activeXStopped)
            {
                Send("error\t" + Encode(
                    "RDP ActiveX 未确认已停止，拒绝报告 Child Session 注销完成。"));
            }
            bool sessionReleased = LogoffOwnedChildSession();
            // 远端会话注销后音频源随之停止；即使 ActiveX 未确认停止也要恢复，
            // 否则 Windows 持久化的会话静音会带进下一次运行。
            if (!RestoreAudioBeforeExit())
            {
                Send("rdp-diagnostic\taudio-restore\tfailed");
            }

            bool loggedOff = activeXStopped && sessionReleased;
            if (loggedOff)
            {
                Send("logged-off");
            }
            Environment.Exit(loggedOff ? 0 : 2);
        }

        private bool StopActiveX()
        {
            if (!IsHandleCreated)
            {
                // 窗体句柄从未创建，ActiveX 也就从未连接。
                return true;
            }
            bool disconnectAccepted = false;
            bool completed = InvokeOnUiThread(
                delegate
                {
                    _retryAtUtc = null;
                    _statusTimer.Stop();
                    bool alreadyDisconnected = _rdpHost.ConnectedState == 0;
                    _rdpDisconnected.Reset();
                    disconnectAccepted = _rdpHost.DisconnectSession();
                    if (disconnectAccepted && alreadyDisconnected)
                    {
                        _rdpDisconnected.Set();
                    }
                },
                ActiveXStopWait,
                "停止 RDP ActiveX 失败");
            return completed
                && disconnectAccepted
                && _rdpDisconnected.Wait(DisconnectEventWait);
        }

        /// <summary>注销本进程连接产生的 Child Session；没有会话时视为已释放。</summary>
        private bool LogoffOwnedChildSession()
        {
            uint currentSessionId;
            if (!NativeMethods.WTSGetChildSessionId(out currentSessionId))
            {
                int readError = Marshal.GetLastWin32Error();
                if (readError == NativeMethods.ErrorNotFound)
                {
                    return true;
                }
                Send("error\t" + Encode(
                    "读取 Child Session 失败（Win32 错误 " + readError + "）"));
                return false;
            }
            if (currentSessionId == NativeMethods.NoChildSessionId)
            {
                return true;
            }

            uint? ownedSessionId;
            uint? candidateSessionId;
            lock (_sessionLock)
            {
                ownedSessionId = _ownedSessionId;
                candidateSessionId = _candidateSessionId;
            }
            bool owned;
            if (ownedSessionId.HasValue)
            {
                owned = currentSessionId == ownedSessionId.Value;
            }
            else
            {
                // 登录完成前停止：所有权尚未确认，但启动前已确认没有 Child Session，
                // 连接开始后出现、且与候选一致（或候选尚未观察到）的会话就是本进程的。
                owned = _connectionStarted
                    && (!candidateSessionId.HasValue
                        || candidateSessionId.Value == currentSessionId);
            }
            if (!owned)
            {
                Send("error\t" + Encode(ownedSessionId.HasValue
                    ? "当前 Child Session 已不属于本宿主，拒绝注销。"
                    : "RDP 宿主无法确认 Child Session 所有权，拒绝注销。"));
                return false;
            }
            if (!NativeMethods.WTSLogoffSession(
                IntPtr.Zero,
                currentSessionId,
                false))
            {
                int error = Marshal.GetLastWin32Error();
                Send("error\t" + Encode(
                    "注销 Child Session 失败（Win32 错误 " + error + "）"));
                return false;
            }
            return true;
        }

        private bool RestoreAudioBeforeExit()
        {
            if (_audioSessionController == null)
            {
                // 构造尚未走到音频初始化，没有任何静音是本进程设置的。
                return true;
            }
            if (!IsHandleCreated)
            {
                return _audioSessionController.SetMuted(false);
            }
            bool restored = false;
            return InvokeOnUiThread(
                    delegate { restored = _audioSessionController.SetMuted(false); },
                    AudioRestoreWait,
                    null)
                && restored;
        }

        /// <summary>
        /// 在 UI 线程执行并限时等待；已在 UI 线程时直接执行。异常时按
        /// <paramref name="failureOperation"/> 上报 error（为 null 则不报）。
        /// </summary>
        private bool InvokeOnUiThread(
            Action action,
            TimeSpan timeout,
            string failureOperation)
        {
            bool succeeded = false;
            Action guarded = delegate
            {
                try
                {
                    action();
                    succeeded = true;
                }
                catch (Exception exception)
                {
                    if (failureOperation != null)
                    {
                        SendError(failureOperation, exception);
                    }
                }
            };
            if (Thread.CurrentThread.ManagedThreadId == _uiThreadId)
            {
                guarded();
                return succeeded;
            }
            // 超时后委托仍可能晚到执行，事件对象不能提前释放。
            ManualResetEventSlim completed = new ManualResetEventSlim(false);
            try
            {
                BeginInvoke(new Action(delegate
                {
                    try
                    {
                        guarded();
                    }
                    finally
                    {
                        completed.Set();
                    }
                }));
            }
            catch (InvalidOperationException)
            {
                return false;
            }
            return completed.Wait(timeout) && succeeded;
        }

        private void ExecuteCommand(string command)
        {
            if (_logoffStarted)
            {
                return;
            }
            if (command == "show")
            {
                SetDesktopVisible(true);
                return;
            }
            if (command == "hide")
            {
                SetDesktopVisible(false);
                return;
            }

            string[] parts = command.Split(new char[] { '\t' });
            if (parts.Length == 3 && parts[0] == "tool-set")
            {
                bool enabled = parts[2] == "1";
                if (parts[1] == "mute")
                {
                    SetUserMuted(enabled);
                }
                else
                {
                    SetInputBlocked(enabled);
                }
            }
        }

        private void OnFormClosing(object sender, FormClosingEventArgs eventArgs)
        {
            if (eventArgs.CloseReason == CloseReason.WindowsShutDown)
            {
                return;
            }
            eventArgs.Cancel = true;
            SetDesktopVisible(false);
        }

        private void SendError(string operation, Exception exception)
        {
            Exception actual = exception.GetBaseException();
            Send("error\t" + Encode(operation + "：" + actual.Message));
        }

        private static string Encode(string value)
        {
            return Convert.ToBase64String(Encoding.UTF8.GetBytes(value ?? ""));
        }

        private void Send(string message)
        {
            lock (_writeLock)
            {
                try
                {
                    _writer.WriteLine(message);
                }
                catch (IOException)
                {
                }
                catch (ObjectDisposedException)
                {
                }
            }
        }
    }
}
