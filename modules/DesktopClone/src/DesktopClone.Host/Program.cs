using System;
using System.IO;
using System.IO.Pipes;
using System.Threading;
using System.Windows.Forms;

namespace DesktopClone.Host
{
    /// <summary>
    /// 承载 mstscax ActiveX 的独立宿主。COM、STA 消息循环与音频控制都留在这个进程，
    /// 控制端只通过命名管道收发文本行。
    /// </summary>
    internal static class Program
    {
        private const string DefaultTitle = "桌面分身";
        private static readonly object CrashLogLock = new object();
        private static string s_crashLog = "";
        private static HostForm s_form;

        private static string Argument(string[] args, string name, string fallback)
        {
            for (int index = 0; index + 1 < args.Length; index++)
            {
                if (string.Equals(args[index], name, StringComparison.Ordinal))
                {
                    return args[index + 1];
                }
            }
            return fallback;
        }

        [STAThread]
        private static int Main(string[] args)
        {
            string pipeName = Argument(args, "--pipe-name", "");
            s_crashLog = Argument(args, "--crash-log", "");
            string title = Argument(args, "--title", DefaultTitle);
            if (title.Length == 0)
            {
                title = DefaultTitle;
            }
            string iconPath = Argument(args, "--icon", "");
            int desktopWidth;
            int desktopHeight;
            int rdpPort;
            bool showOnStart;
            if (pipeName.Length == 0
                || !int.TryParse(Argument(args, "--width", "1920"), out desktopWidth)
                || !int.TryParse(Argument(args, "--height", "1080"), out desktopHeight)
                || !int.TryParse(Argument(args, "--rdp-port", "3389"), out rdpPort)
                || !bool.TryParse(Argument(args, "--show", "true"), out showOnStart))
            {
                return 2;
            }

            // 默认模式下 UI 线程的未处理异常会在主桌面弹出 WinForms 崩溃对话框；
            // 改为统一记录、上报并注销退出。必须在创建任何窗口之前设置。
            Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
            Application.ThreadException += delegate(object sender, ThreadExceptionEventArgs eventArgs)
            {
                HandleUnhandledException(eventArgs.Exception);
            };
            AppDomain.CurrentDomain.UnhandledException += delegate(object sender, UnhandledExceptionEventArgs eventArgs)
            {
                Exception exception = eventArgs.ExceptionObject as Exception
                    ?? new Exception(Convert.ToString(eventArgs.ExceptionObject));
                HandleUnhandledException(exception);
            };

            try
            {
                using (NamedPipeClientStream pipe = new NamedPipeClientStream(
                    ".",
                    pipeName,
                    PipeDirection.InOut,
                    PipeOptions.Asynchronous))
                {
                    pipe.Connect(10000);
                    Application.EnableVisualStyles();
                    Application.SetCompatibleTextRenderingDefault(false);
                    HostForm form = new HostForm(
                        pipe,
                        title,
                        iconPath,
                        desktopWidth,
                        desktopHeight,
                        rdpPort,
                        showOnStart);
                    s_form = form;
                    Application.Run(form);
                }
                return 0;
            }
            catch (Exception exception)
            {
                // 构造期失败（管道超时、mstscax 未注册、ActiveX 创建失败等）在控制端
                // 只表现为宿主退出，这里落盘才能诊断。
                WriteCrashLog(exception);
                return 1;
            }
        }

        private static void HandleUnhandledException(Exception exception)
        {
            WriteCrashLog(exception);
            // 窗体建好之前没有会话需要注销：UI 线程上的异常落到 Main 的 catch，
            // 其他线程上的异常由 CLR 结束进程。
            HostForm form = s_form;
            if (form != null)
            {
                form.ExitAfterUnhandledException(exception);
            }
        }

        private static void WriteCrashLog(Exception exception)
        {
            if (s_crashLog.Length == 0)
            {
                return;
            }
            try
            {
                lock (CrashLogLock)
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(s_crashLog));
                    File.AppendAllText(
                        s_crashLog,
                        "\n===== " + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss")
                        + " =====\n"
                        + "commandline: " + Environment.CommandLine + "\n"
                        + exception + "\n");
                }
            }
            catch
            {
            }
        }
    }
}
