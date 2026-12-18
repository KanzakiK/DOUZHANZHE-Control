using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Principal;
using Microsoft.Win32.TaskScheduler;

namespace Douzhanzhe.Shell;

static class Program
{
    private const string MutexName = @"Global\DouzhanzheShell_SingleInstance";
    private const string ElevateTaskName = "DouzhanzheConsole_Elevate";

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr FindWindow(string? lpClassName, string? lpWindowName);

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool BringWindowToTop(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

    [DllImport("user32.dll")]
    private static extern bool AttachThreadInput(uint idAttach, uint idAttachTo, bool fAttach);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr SendMessage(IntPtr hWnd, uint Msg, IntPtr wParam, IntPtr lParam);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool PostMessage(IntPtr hWnd, uint Msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint RegisterWindowMessage(string lpString);

    internal static readonly uint WM_SHOW_MAIN_WINDOW = RegisterWindowMessage("Douzhanzhe.Shell.ShowMainWindow");

    private const int SW_SHOW = 5;
    private const int SW_RESTORE = 9;
    private const int SW_SHOWNOACTIVATE = 4;
    private const uint WM_SYSCOMMAND = 0x0112;
    private const int SC_RESTORE = 0xF120;

    [STAThread]
    static void Main(string[] args)
    {
        // --monitor-off: 独立进程关闭显示器（无 UI、无 WebView2、无消息泵）
        // Shell 快捷键通过启动自身带此参数来关屏，避免在 Shell UI 线程调用 SendMessage
        if (args.Any(a => a == "--monitor-off"))
        {
            // 延迟 300ms：等待用户松开快捷键，避免 key-up 事件唤醒显示器并触发锁屏
            Thread.Sleep(300);
            // PostMessage（异步广播，立即返回）：
            // - 不阻塞子进程 → 子进程立即退出，不产生僵尸
            // - 不取消广播 → 所有窗口按自身节奏处理，不会因超时导致系统状态不一致
            // - 不用 SendMessageTimeout（2s 超时取消广播 → 显示器亮灭反复循环）
            // - 不用 SendMessage（同步阻塞 → 子进程变僵尸）
            var hwnd = new IntPtr(0xFFFF);
            PostMessage(hwnd, WM_SYSCOMMAND, new IntPtr(0xF170), new IntPtr(2));
            Thread.Sleep(500); // 等待窗口处理第一条消息
            PostMessage(hwnd, WM_SYSCOMMAND, new IntPtr(0xF170), new IntPtr(2)); // 二次发送，确保生效
            return;
        }

        ApplicationConfiguration.Initialize();

        // ── 0. 清理同目录中早于当前构建的残留 Shell ──
        // 安装包静默覆盖后，旧 Shell 可能还活着（Mutex 被老实例持有），
        // 导致新 Shell 启动时 Mutex 检测通过不了、直接 return，
        // 老 Shell 持续用旧 FileShare.Read 锁 app.log、新 Shell/API 全部无法写入。
        // 正常重复启动的实例启动时间不早于当前 exe，不会被误杀。
        KillStaleShellInstances();

        // ── 1. 单实例检测 ──
        if (Mutex.TryOpenExisting(MutexName, out var existingMutex))
        {
            // 已有实例运行，激活它的窗口
            ActivateExistingWindow();
            existingMutex.Dispose();
            return;
        }

        // ── 2. 管理员权限检测与自动提权 ──
        bool isElevated = args.Any(a => a == "--elevated");
        if (!isElevated)
        {
            using var identity = WindowsIdentity.GetCurrent();
            var principal = new WindowsPrincipal(identity);
            if (!principal.IsInRole(WindowsBuiltInRole.Administrator))
            {
                if (TryElevate(args))
                    return; // 提权成功，当前进程退出
                // 提权全部失败，以当前权限继续运行
            }
        }

        // ── 3. 全局异常处理 ──
        Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
        Application.ThreadException += (s, e) =>
        {
            LogCrash("UI Thread", e.Exception);
        };
        AppDomain.CurrentDomain.UnhandledException += (s, e) =>
        {
            if (e.ExceptionObject is Exception ex)
                LogCrash("AppDomain", ex);
        };

        // ── 4. 创建全局单实例互斥锁 ──
        using var mutex = new Mutex(true, MutexName);

        // ── 5. 子进程回收兜底 ──
        // 把自身与后续拉起的 API / WebView2 放进 KILL_ON_JOB_CLOSE 的 Job：
        // 无论正常退出、被 taskkill 强杀还是崩溃，系统都会连带结束这些子进程，
        // 不再产生孤儿（WebView2 渲染进程堆积曾泄漏约 1GB 内存）。
        ProcessJob.EnableKillOnClose();

        Application.Run(new Form1());
    }

    /// <summary>
    /// 杀掉同目录下早于当前 exe 构建时间的残留 Douzhanzhe.Shell 实例。
    /// 安装包静默覆盖后，旧 Shell 可能还活着并持有 Mutex / 独占锁 app.log，
    /// 导致新 Shell 无法写入日志、也无法正常守护 API。
    /// 判定标准：可执行文件目录相同 + PID 不同 + 进程启动时间早于当前 exe 的安装时间。
    /// </summary>
    private static void KillStaleShellInstances()
    {
        try
        {
            var myPath = Application.ExecutablePath;
            var myDir = Path.GetDirectoryName(myPath)?.TrimEnd(Path.DirectorySeparatorChar);
            if (string.IsNullOrEmpty(myDir)) return;

            var myPid = Environment.ProcessId;
            var myBuildTime = File.GetLastWriteTimeUtc(myPath);

            foreach (var p in Process.GetProcessesByName("Douzhanzhe.Shell"))
            {
                try
                {
                    if (p.Id == myPid) continue;

                    // 无法确认路径时绝不杀：开发版 Shell 可能也在运行。
                    string? otherPath;
                    try { otherPath = p.MainModule?.FileName; }
                    catch { continue; }
                    if (string.IsNullOrEmpty(otherPath)) continue;

                    var otherDir = Path.GetDirectoryName(otherPath)?.TrimEnd(Path.DirectorySeparatorChar);
                    if (!string.Equals(otherDir, myDir, StringComparison.OrdinalIgnoreCase)) continue;

                    // 正常重复启动的实例在本次安装之后启动，必须走单实例激活，不能杀。
                    if (p.StartTime.ToUniversalTime() >= myBuildTime) continue;

                    p.Kill();
                    p.WaitForExit(2000);
                    Form1.AppLog("Maintenance", $"已清理安装前残留的 Shell (PID {p.Id})");
                }
                catch { }
                finally { p.Dispose(); }
            }
        }
        catch { }
    }

    /// <summary>
    /// 激活已有实例的主窗口（处理最小化到托盘的情况）
    /// 使用 AttachThreadInput 绕过 Windows 前台窗口限制
    /// </summary>
    private static void ActivateExistingWindow()
    {
        var hWnd = FindWindow(null, "斗战者控制台");
        if (hWnd == IntPtr.Zero)
        {
            MessageBox.Show("斗战者控制台已在后台运行。", "提示",
                MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }

        // 获取当前前台窗口和目标窗口的线程 ID
        var foreWnd = GetForegroundWindow();
        GetWindowThreadProcessId(hWnd, out uint targetPid);
        uint foreThread = GetWindowThreadProcessId(foreWnd, out _);
        uint curThread = (uint)Environment.CurrentManagedThreadId;

        // 将当前线程附加到前台线程的输入队列，绕过 SetForegroundWindow 限制
        if (curThread != foreThread)
            AttachThreadInput(curThread, foreThread, true);

        try
        {
            // 先通知已有实例走 ShowWindow() 路径（支持跨 UIPI，并触发按需重建 WebView2）
            if (WM_SHOW_MAIN_WINDOW != 0)
                PostMessage(hWnd, WM_SHOW_MAIN_WINDOW, IntPtr.Zero, IntPtr.Zero);

            // 如果窗口不可见（隐藏到托盘），先显示
            if (!IsWindowVisible(hWnd))
                ShowWindow(hWnd, SW_SHOW);

            // 用 WM_SYSCOMMAND SC_RESTORE 恢复窗口（比 ShowWindow 更可靠）
            SendMessage(hWnd, WM_SYSCOMMAND, (IntPtr)SC_RESTORE, IntPtr.Zero);
            ShowWindow(hWnd, SW_RESTORE);

            BringWindowToTop(hWnd);
            SetForegroundWindow(hWnd);
        }
        finally
        {
            if (curThread != foreThread)
                AttachThreadInput(curThread, foreThread, false);
        }
    }

    /// <summary>
    /// 尝试以管理员权限重新启动自身。
    /// 首选 ShellExecute("runas")，失败则回退到计划任务方式。
    /// </summary>
    private static bool TryElevate(string[] args)
    {
        var exePath = Application.ExecutablePath;
        var baseArgs = string.Join(" ", args.Select(a => $"\"{a}\""));
        var elevatedArgs = string.IsNullOrWhiteSpace(baseArgs)
            ? "--elevated" : baseArgs + " --elevated";

        // 方式 1: ShellExecute("runas") — UAC 开启时正常工作
        try
        {
            var psi = new ProcessStartInfo(exePath)
            {
                Verb = "runas",
                UseShellExecute = true,
                Arguments = elevatedArgs
            };
            Process.Start(psi);
            return true;
        }
        catch { }

        // 方式 2: 计划任务提权 — UAC 关闭时的后备方案
        try
        {
            using var ts = new TaskService();
            var td = ts.NewTask();
            td.Principal.RunLevel = TaskRunLevel.Highest;
            td.Actions.Add(new ExecAction(exePath, elevatedArgs, Path.GetDirectoryName(exePath)));
            td.Settings.AllowHardTerminate = true;
            td.Settings.StartWhenAvailable = true;

            // 清理可能存在的同名任务
            try { ts.RootFolder.DeleteTask(ElevateTaskName, false); } catch { }

            var task = ts.RootFolder.RegisterTaskDefinition(ElevateTaskName, td);
            task.Run();

            // 任务已排队，给调度器一点时间启动
            Thread.Sleep(1000);

            try { ts.RootFolder.DeleteTask(ElevateTaskName, false); } catch { }
            return true;
        }
        catch
        {
            LogCrash("Elevation", new Exception("Both ShellExecute and TaskScheduler elevation failed"));
            return false;
        }
    }

    /// <summary>
    /// 写崩溃日志：并入统一日志 app.log（与后端/Shell 日志同文件、同轮转），便于一处排查。
    /// </summary>
    internal static void LogCrash(string source, Exception ex)
    {
        Form1.AppLog("Crash", $"{source}: {ex.GetType().FullName}: {ex.Message}\n{ex.StackTrace}");
    }
}
