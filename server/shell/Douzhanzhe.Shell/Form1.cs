using Microsoft.Web.WebView2.WinForms;
using Microsoft.Web.WebView2.Core;
using System.Diagnostics;
using System.Runtime;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using Windows.UI.Notifications;

namespace Douzhanzhe.Shell;

public partial class Form1 : Form
{
    private WebView2? _webView;
    private Label? _webViewErrorLabel;
    private NotifyIcon _trayIcon;
    private ContextMenuStrip _trayMenu;
    private bool _closeToTray = true;
    private bool _isStartupMinimized = false;
    private bool _isWindowHidden = false;
    private bool _isExiting = false;
    private bool _loadCompleted = false;
    private bool _restoreMaximizedOnShow = false;

    // ---- WebView2 生命周期管理（关闭窗口时释放进程，恢复窗口时重建） ----
    private static readonly string _userDataDir = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "Douzhanzhe Console", "WebView2");
    private int _webViewGeneration = 0;
    private uint _webViewBrowserPid = 0;
    private CoreWebView2Environment? _webViewEnv;
    private TaskCompletionSource<bool>? _webViewBrowserExitedTcs;
    private Task<bool>? _webViewInitTask;
    private Task? _webViewTeardownTask;
    private Task<bool>? _initialApiReadyTask;

    // ---- 全局热键（数据驱动架构） ----
    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);
    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool UnregisterHotKey(IntPtr hWnd, int id);
    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool ChangeWindowMessageFilterEx(IntPtr hWnd, uint msg, uint action, IntPtr pChangeFilterStruct);
    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetProcessWorkingSetSize(IntPtr hProcess, IntPtr dwMinimumWorkingSetSize, IntPtr dwMaximumWorkingSetSize);
    [DllImport("kernel32.dll")]
    private static extern IntPtr GetCurrentProcess();

    private static readonly HttpClient _healthHttp = new() { Timeout = TimeSpan.FromSeconds(3) };

    private const uint MSGFLT_ALLOW = 1;

    private const uint WM_HOTKEY = 0x0312;
    private const uint MOD_ALT = 0x0001;
    private const uint MOD_CONTROL = 0x0002;
    private const uint MOD_SHIFT = 0x0004;
    private const uint MOD_WIN = 0x0008;
    private const uint MOD_NOREPEAT = 0x4000;
    private const uint WM_SYSCOMMAND = 0x0112;

    // ---- DWMWA 标题栏样式 ----
    private const int DWMWA_USE_IMMERSIVE_DARK_MODE = 20;
    private const int DWMWA_WINDOW_CORNER_PREFERENCE = 33;
    private const int DWMWA_MICA_TABBED = 39;
    private const int DWM_WINDOW_CORNER_ROUND = 2; // DWMWCP_ROUND

    // 默认快捷键定义（数据驱动，新增功能只需加一行）
    private static readonly (string id, string label, string modifiers, string key, string action)[] DefaultHotkeys =
    [
        ("monitor-off", "关闭屏幕", "ctrl,shift", "Q",   "monitor-off"),
        ("mode-office", "均衡模式", "ctrl,shift", "1",   "mode:office"),
        ("mode-beast",  "野兽模式", "ctrl,shift", "2",   "mode:beast"),
        ("mode-silent", "安静模式", "ctrl,shift", "3",   "mode:silent"),
        ("mode-gaming", "斗战模式", "ctrl,shift", "4",   "mode:gaming"),
    ];

    // config id → 实际动作（mode:xxx 或 monitor-off），注册与 WndProc 共用
    private static readonly Dictionary<string, string> DefaultHotkeyActions =
        DefaultHotkeys.ToDictionary(d => d.id, d => d.action, StringComparer.OrdinalIgnoreCase);

    // event.code → Win32 VK 映射（前端录制不再受 Shift 输出字符影响）
    private static readonly Dictionary<string, uint> EventCodeVkMap = BuildEventCodeVkMap();

    private static Dictionary<string, uint> BuildEventCodeVkMap()
    {
        var map = new Dictionary<string, uint>(StringComparer.OrdinalIgnoreCase)
        {
            ["Space"] = (uint)Keys.Space,
            ["Enter"] = (uint)Keys.Enter,
            ["NumpadEnter"] = (uint)Keys.Enter,
            ["Tab"] = (uint)Keys.Tab,
            ["Backspace"] = (uint)Keys.Back,
            ["Delete"] = (uint)Keys.Delete,
            ["Insert"] = (uint)Keys.Insert,
            ["Home"] = (uint)Keys.Home,
            ["End"] = (uint)Keys.End,
            ["PageUp"] = (uint)Keys.PageUp,
            ["PageDown"] = (uint)Keys.PageDown,
            ["CapsLock"] = (uint)Keys.CapsLock,
            ["ArrowUp"] = (uint)Keys.Up,
            ["ArrowDown"] = (uint)Keys.Down,
            ["ArrowLeft"] = (uint)Keys.Left,
            ["ArrowRight"] = (uint)Keys.Right,
            ["Backquote"] = (uint)Keys.Oemtilde,
            ["Minus"] = (uint)Keys.OemMinus,
            ["Equal"] = (uint)Keys.Oemplus,
            ["BracketLeft"] = (uint)Keys.OemOpenBrackets,
            ["BracketRight"] = (uint)Keys.OemCloseBrackets,
            ["Backslash"] = (uint)Keys.OemPipe,
            ["Semicolon"] = (uint)Keys.OemSemicolon,
            ["Quote"] = (uint)Keys.OemQuotes,
            ["Comma"] = (uint)Keys.Oemcomma,
            ["Period"] = (uint)Keys.OemPeriod,
            ["Slash"] = (uint)Keys.OemQuestion,
            ["IntlBackslash"] = (uint)Keys.Oem102,
            ["NumpadMultiply"] = (uint)Keys.Multiply,
            ["NumpadAdd"] = (uint)Keys.Add,
            ["NumpadSubtract"] = (uint)Keys.Subtract,
            ["NumpadDecimal"] = (uint)Keys.Decimal,
            ["NumpadDivide"] = (uint)Keys.Divide,
        };
        for (char c = 'A'; c <= 'Z'; c++) map["Key" + c] = (uint)c;
        for (char c = '0'; c <= '9'; c++) map["Digit" + c] = (uint)c;
        for (int i = 0; i <= 9; i++) map["Numpad" + i] = (uint)(Keys.NumPad0 + i);
        for (int i = 1; i <= 24; i++) map["F" + i] = (uint)(Keys.F1 + i - 1);
        return map;
    }

    // 运行时热键映射: winHotkeyId → configId
    private readonly Dictionary<int, string> _hotkeyIdToAction = new();
    private readonly HashSet<int> _registeredWinIds = new();

    private FileSystemWatcher? _hotkeyWatcher;
    private System.Windows.Forms.Timer? _hotkeyPollTimer;
    private DateTime _lastHotkeyConfigWrite = DateTime.MinValue;
    private FileSystemWatcher? _configWatcher;
    private FileSystemWatcher? _notifyWatcher;
    private System.Threading.Timer? _notifyDebounceTimer;
    private string? _lastNotifyKey;
    private DateTime _lastNotifyWriteUtc = DateTime.MinValue;

    // ---- 后端进程守护 ----
    private System.Windows.Forms.Timer? _healthTimer;
    private bool _backendWasDown = false;
    private int _healthFailCount = 0;
    private bool _initialApiFailed = false;   // 初始就绪失败：HealthTimer 恢复时需导航到应用

    private const string AppUri = "http://127.0.0.1:3100/";

    private static readonly string _winStatePath = Path.Combine(AppContext.BaseDirectory, "config", "window-state.json");

    private static Icon LoadAppIcon()
    {
        try { return Icon.ExtractAssociatedIcon(Application.ExecutablePath) ?? SystemIcons.Application; }
        catch { return SystemIcons.Application; }
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        if (Program.WM_SHOW_MAIN_WINDOW != 0)
            ChangeWindowMessageFilterEx(Handle, Program.WM_SHOW_MAIN_WINDOW, MSGFLT_ALLOW, IntPtr.Zero);
        ApplyDwmAttributes();
        StartConfigWatcher();
        StartNotifyWatcher();
    }

    protected override void OnVisibleChanged(EventArgs e)
    {
        base.OnVisibleChanged(e);
        // 兜底：若窗口被外部 Win32 ShowWindow 唤醒，也确保挂载 WebView2
        if (Visible && _loadCompleted && !_isExiting)
        {
            _isStartupMinimized = false;
            _isWindowHidden = false;
            ShowInTaskbar = true;
            if (_webView == null && (_webViewInitTask == null || _webViewInitTask.IsCompleted))
                _ = EnsureWebViewMountedAsync(navigateAfterInit: true);
        }
    }

    public Form1()
    {
        // 最小化启动是持久化偏好，适用于所有启动入口；参数仅作为旧配置缺失时的兼容回退。
        var startupArgs = Environment.GetCommandLineArgs();
        var hasMinimizedArgument = startupArgs.Any(a => a.Equals("--minimized", StringComparison.OrdinalIgnoreCase));
        var configuredMinimized = TryReadConfiguredStartupMinimized();
        _isStartupMinimized = configuredMinimized ?? hasMinimizedArgument;
        ShellLog($"启动偏好：minimized={_isStartupMinimized} (配置={configuredMinimized?.ToString() ?? "缺失"}, 参数={hasMinimizedArgument})");

        Text = "斗战者控制台";
        Width = 1500;
        Height = 1200;
        MinimumSize = new Size(900, 600);
        StartPosition = FormStartPosition.CenterScreen;
        BackColor = Color.FromArgb(13, 17, 23); // 深色背景防白闪
        Icon = LoadAppIcon();

        // 最小化启动：在 RestoreWindowState 之前设置，防止恢复最大化状态覆盖
        _isWindowHidden = _isStartupMinimized;
        if (_isStartupMinimized)
        {
            WindowState = FormWindowState.Minimized;
            ShowInTaskbar = false;
        }

        // 恢复上次关闭时的窗口尺寸和位置
        RestoreWindowState();

        FormClosing += Form1_FormClosing;
        Resize += Form1_Resize;
        Shown += Form1_Shown;

        // 托盘图标
        _trayMenu = new ContextMenuStrip();
        _trayMenu.Items.Add("显示主窗口", null, (s, e) => ShowWindow());
        _trayMenu.Items.Add("退出", null, (s, e) => ExitApp());

        _trayIcon = new NotifyIcon
        {
            Icon = Icon,
            Text = "斗战者控制台",
            ContextMenuStrip = _trayMenu,
            Visible = true
        };
        _trayIcon.DoubleClick += (s, e) => ShowWindow();

        // WebView2 按需创建：正常启动在 Form1_Load 中初始化，关闭到托盘后销毁以释放内存
        Load += Form1_Load;
    }

    private async void Form1_Load(object? sender, EventArgs e)
    {
        var loadSw = System.Diagnostics.Stopwatch.StartNew();

        // 最小化启动：立即隐藏窗口（构造函数已预设状态）
        if (_isStartupMinimized)
        {
            _isWindowHidden = true;
            WindowState = FormWindowState.Minimized;
            Hide();
        }

        // 上报权限状态，API 端 /api/platform/info 优先读取该文件
        ReportElevationStatus();

        // 启动后端 API（如果尚未运行）—— 非阻塞，立即返回
        StartApiIfNotRunning();

        // 仅在版本变化时清理 WebView2 磁盘缓存（防前端更新后缓存旧版本），平时启动跳过
        EnsureWebView2CachePurged(_userDataDir);

        // 清理上次异常退出遗留的 WebView2 渲染进程。
        // 必须放到后台：WMI 的 Win32_Process 枚举很慢（实测可达 ~12s，且会与后端的
        // WMI 事件订阅初始化抢同一个 WMI 服务），放在关键路径上会把启动拖到十几秒。
        // 护栏用"启动前已存在的 PID 集合"：本次新起的 WebView2 不在集合里，绝不会被误杀。
        var preExistingWebView2 = OrphanCleanup.SnapshotExistingWebView2();
        _ = Task.Run(() =>
        {
            var orphanCount = OrphanCleanup.KillOrphanWebView2(preExistingWebView2);
            if (orphanCount > 0)
                ShellLog($"已清理遗留 WebView2 进程 {orphanCount} 个");
        });

        // ---- 全局热键初始化（无论窗口是否显示、后端是否就绪都尽早注册）----
        RegisterHotkeysFromConfig();
        StartHotkeyWatcher();

        // 后端就绪探测（共享 Task，按需挂载 WebView2 时直接复用）
        var apiReadyTask = WaitForApiReadyAsync(30);
        _initialApiReadyTask = apiReadyTask;

        bool webViewOk = false;
        if (_isStartupMinimized)
        {
            // 最小化启动到托盘时不拉起 WebView2 进程，待用户打开主窗口时再按需创建以节省内存
            ShellLog("最小化启动：延迟创建 WebView2，仅在后台守护后端与热键");
            await apiReadyTask;
        }
        else
        {
            // —— 并行：WebView2 初始化 与 后端就绪探测 ——
            // 后端启动与 WebView2 冷启动重叠，避免串行堆叠挤爆 30s 就绪窗口
            var webViewTask = EnsureWebViewMountedAsync(navigateAfterInit: false);
            await Task.WhenAll(webViewTask, apiReadyTask);
            webViewOk = webViewTask.Result;
        }

        bool apiReady = apiReadyTask.Result;
        _initialApiFailed = !apiReady;

        // 启动耗时分解：定位黑屏到底卡在 WebView2 还是后端
        ShellLog($"启动耗时：Form1_Load 合计 {loadSw.ElapsedMilliseconds}ms | minimized={_isStartupMinimized} | webViewOk={webViewOk} | apiReady={apiReady}");

        // 启动后端健康守护：每 8 秒检查一次，连续 2 次失败则重启后端。
        // 关键：无论初始是否就绪都启动，保证后端自愈（含从诊断页恢复）。
        _healthTimer = new System.Windows.Forms.Timer { Interval = 8000 };
        _healthTimer.Tick += HealthTimer_Tick;
        _healthTimer.Start();

        if (!_isWindowHidden && !_isExiting && webViewOk && _webView is { IsDisposed: false, CoreWebView2: not null })
        {
            if (apiReady)
            {
                _webView.Source = new Uri(AppUri);
            }
            else
            {
                // 后端未在 30s 内就绪：显示诊断页（含日志），但实例不冻结——
                // HealthTimer 会在后端恢复时导航到真实应用（见 _initialApiFailed）
                ShellLog("后端未在 30s 内就绪，显示诊断页；健康守护将持续尝试恢复");
                _webView.NavigateToString(BuildApiErrorHtml());
            }
        }

        // 异步初始化（WebView2、API 轮询）期间 WinForms 可能隐式重新显示了窗口
        // 在所有初始化完成后再次确保窗口隐藏到托盘
        if (_isStartupMinimized && _isWindowHidden)
        {
            WindowState = FormWindowState.Minimized;
            Hide();
            TrimShellMemory("最小化启动完成");
        }

        _loadCompleted = true;
    }

    /// <summary>
    /// 按需创建并挂载 WebView2（若已有正在进行的初始化或实例则复用）。
    /// </summary>
    private Task<bool> EnsureWebViewMountedAsync(bool navigateAfterInit = true)
    {
        if (_isExiting || _isWindowHidden || IsDisposed)
            return Task.FromResult(false);

        if (_webView is { IsDisposed: false, CoreWebView2: not null })
        {
            if (navigateAfterInit && (_webView.Source == null || string.Equals(_webView.Source.AbsoluteUri, "about:blank", StringComparison.OrdinalIgnoreCase)))
                _ = NavigateWebViewAccordingToApiAsync(_webView, _webViewGeneration);
            return Task.FromResult(true);
        }

        if (_webViewInitTask != null && !_webViewInitTask.IsCompleted)
            return _webViewInitTask;

        var task = MountWebViewCoreAsync(navigateAfterInit);
        _webViewInitTask = task;
        return task;
    }

    private async Task<bool> MountWebViewCoreAsync(bool navigateAfterInit)
    {
        int gen = ++_webViewGeneration;

        // 若上一次关闭正在等待旧 WebView2 浏览器进程退出，先等它退出完成再新建，
        // 避免相同 userDataDir 冲突触发 ERROR_INVALID_STATE (0x8007139F)。
        var pendingTeardown = _webViewTeardownTask;
        if (pendingTeardown != null && !pendingTeardown.IsCompleted)
        {
            ShellLog("等待上一次 WebView2 进程退出后再重新创建...");
            try { await pendingTeardown; } catch { }
        }

        if (gen != _webViewGeneration || _isWindowHidden || _isExiting || IsDisposed)
            return false;

        RemoveWebViewErrorLabel();

        if (_webView != null)
        {
            DisposeWebViewControlOnly(_webView);
            _webView = null;
        }

        var webView = new WebView2
        {
            Dock = DockStyle.Fill,
            BackColor = BackColor,
            DefaultBackgroundColor = BackColor
        };

        void OnProcessFailed(object? sender, CoreWebView2ProcessFailedEventArgs args)
        {
            if (webView.IsDisposed || _isWindowHidden || _isExiting) return;
            ShellLog($"WebView2 进程异常 ({args.ProcessFailedKind})，尝试恢复");
            if (args.ProcessFailedKind == CoreWebView2ProcessFailedKind.BrowserProcessExited)
            {
                BeginInvoke(() =>
                {
                    if (_isWindowHidden || _isExiting || IsDisposed) return;
                    ReleaseWebView2("浏览器进程异常退出重建", killIfStuck: false);
                    _ = EnsureWebViewMountedAsync(navigateAfterInit: true);
                });
            }
            else
            {
                try { webView.Reload(); } catch { }
            }
        }

        webView.CoreWebView2InitializationCompleted += (s, e) =>
        {
            if (!e.IsSuccess || webView.IsDisposed || webView.CoreWebView2 == null)
                return;

            webView.CoreWebView2.Settings.AreDevToolsEnabled = false;
            webView.CoreWebView2.ProcessFailed += OnProcessFailed;
        };

        _webView = webView;
        Controls.Add(webView);

        var (ok, env, browserPid, exitTcs) = await InitWebView2Async(webView, _userDataDir);

        // 异步初始化期间若窗口已关闭或被新代次取代，立即销毁刚建好的 WebView2，不残留进程
        if (gen != _webViewGeneration || _isWindowHidden || _isExiting || IsDisposed)
        {
            ShellLog($"WebView2 初始化完成时窗口已隐藏或代次过期 (gen={gen}, cur={_webViewGeneration})，立即释放");
            if (ReferenceEquals(_webView, webView))
                _webView = null;
            DisposeWebViewControlOnly(webView);
            if (browserPid != 0)
                _webViewTeardownTask = WaitForWebViewBrowserExitAsync(browserPid, exitTcs, env, "初始化竞态释放", killIfStuck: true);
            return false;
        }

        if (!ok)
        {
            if (ReferenceEquals(_webView, webView))
                _webView = null;
            DisposeWebViewControlOnly(webView);
            ShowWebViewErrorLabel();
            return false;
        }

        _webViewBrowserPid = browserPid;
        _webViewBrowserExitedTcs = exitTcs;
        _webViewEnv = env;

        if (navigateAfterInit)
            await NavigateWebViewAccordingToApiAsync(webView, gen);

        return true;
    }

    private async Task NavigateWebViewAccordingToApiAsync(WebView2 webView, int gen)
    {
        bool apiReady;
        var initialTask = _initialApiReadyTask;
        if (initialTask != null && !initialTask.IsCompleted)
        {
            apiReady = await initialTask;
        }
        else if (_backendWasDown || _initialApiFailed)
        {
            apiReady = await ProbeApiAliveAsync();
            if (apiReady)
            {
                _backendWasDown = false;
                _initialApiFailed = false;
            }
        }
        else
        {
            apiReady = true;
        }

        if (gen != _webViewGeneration || _isWindowHidden || _isExiting || webView.IsDisposed || webView.CoreWebView2 == null)
            return;

        if (apiReady)
        {
            webView.Source = new Uri(AppUri);
        }
        else
        {
            ShellLog("窗口打开时后端尚未就绪，显示诊断页；健康守护将持续尝试恢复");
            webView.NavigateToString(BuildApiErrorHtml());
        }
    }

    private async Task<bool> ProbeApiAliveAsync()
    {
        try
        {
            var resp = await _healthHttp.GetAsync("http://127.0.0.1:3100/api/health");
            return resp.IsSuccessStatusCode;
        }
        catch
        {
            return false;
        }
    }

    private void ShowWebViewErrorLabel()
    {
        RemoveWebViewErrorLabel();
        _webViewErrorLabel = new Label
        {
            Dock = DockStyle.Fill,
            BackColor = Color.FromArgb(13, 17, 23),
            ForeColor = Color.FromArgb(201, 209, 217),
            Font = new Font("Microsoft YaHei UI", 14f),
            Padding = new Padding(40),
            AutoSize = false,
            Text = "界面引擎初始化失败\n\n" +
                   "请确认已安装 Microsoft Edge WebView2 Runtime：\n" +
                   "https://developer.microsoft.com/zh-cn/microsoft-edge/webview2/\n\n" +
                   "可尝试删除缓存目录后重试：\n" +
                   $"{_userDataDir}"
        };
        Controls.Add(_webViewErrorLabel);
    }

    private void RemoveWebViewErrorLabel()
    {
        var lbl = _webViewErrorLabel;
        _webViewErrorLabel = null;
        if (lbl == null) return;
        try
        {
            if (Controls.Contains(lbl))
                Controls.Remove(lbl);
            if (!lbl.IsDisposed)
                lbl.Dispose();
        }
        catch { }
    }

    /// <summary>
    /// 销毁当前 WebView2 控件并等待其 msedgewebview2.exe 进程退出以释放内存。
    /// </summary>
    private void ReleaseWebView2(string reason, bool killIfStuck = true)
    {
        _webViewGeneration++;
        _webViewInitTask = null;

        var webView = _webView;
        _webView = null;

        var env = _webViewEnv;
        _webViewEnv = null;

        uint browserPid = _webViewBrowserPid;
        _webViewBrowserPid = 0;

        var exitTcs = _webViewBrowserExitedTcs;
        _webViewBrowserExitedTcs = null;

        if (webView == null)
            return;

        if (browserPid == 0)
        {
            try { browserPid = webView.CoreWebView2?.BrowserProcessId ?? 0; } catch { }
        }

        DisposeWebViewControlOnly(webView);
        ShellLog($"已销毁 WebView2 控件（原因：{reason}，BrowserPID={browserPid}）");

        if (browserPid != 0)
            _webViewTeardownTask = WaitForWebViewBrowserExitAsync(browserPid, exitTcs, env, reason, killIfStuck);
    }

    private void DisposeWebViewControlOnly(WebView2 webView)
    {
        try
        {
            if (Controls.Contains(webView))
                Controls.Remove(webView);
        }
        catch { }

        try
        {
            if (!webView.IsDisposed)
                webView.Dispose();
        }
        catch { }
    }

    private async Task WaitForWebViewBrowserExitAsync(
        uint browserPid,
        TaskCompletionSource<bool>? exitTcs,
        CoreWebView2Environment? env,
        string reason,
        bool killIfStuck)
    {
        var sw = Stopwatch.StartNew();
        try
        {
            bool exited = IsWebViewProcessExited((int)browserPid);
            if (!exited)
            {
                Task waitTask = exitTcs != null
                    ? exitTcs.Task
                    : WaitWebViewProcessExitAsync((int)browserPid, 5000);
                var timeoutTask = Task.Delay(5000);
                var finished = await Task.WhenAny(waitTask, timeoutTask).ConfigureAwait(false);
                exited = finished == waitTask || IsWebViewProcessExited((int)browserPid);
            }

            if (exited)
            {
                ShellLog($"WebView2 进程已完全退出（原因：{reason}，BrowserPID={browserPid}，耗时 {sw.ElapsedMilliseconds}ms）");
            }
            else if (killIfStuck)
            {
                ShellLog($"WebView2 进程在 5s 内未自行退出（BrowserPID={browserPid}），结束进程树以释放内存");
                TryKillWebViewProcessTree((int)browserPid);
                await WaitWebViewProcessExitAsync((int)browserPid, 2000).ConfigureAwait(false);
                ShellLog($"WebView2 进程树已回收（BrowserPID={browserPid}，总耗时 {sw.ElapsedMilliseconds}ms）");
            }
        }
        catch (Exception ex)
        {
            ShellLog($"等待 WebView2 进程退出异常 (BrowserPID={browserPid}): {ex.Message}");
        }
        finally
        {
            // 释放对 CoreWebView2Environment 的引用
            _ = env;
            if (_isWindowHidden && !_isExiting)
                TrimShellMemory(reason);
        }
    }

    private void TrimShellMemory(string reason)
    {
        _ = Task.Run(() =>
        {
            try
            {
                if (!_isWindowHidden || _isExiting) return;
                GCSettings.LargeObjectHeapCompactionMode = GCLargeObjectHeapCompactionMode.CompactOnce;
                GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: true);
                GC.WaitForPendingFinalizers();
                GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: true);
                SetProcessWorkingSetSize(GetCurrentProcess(), new IntPtr(-1), new IntPtr(-1));

                using var proc = Process.GetCurrentProcess();
                proc.Refresh();
                var wsMb = Math.Round(proc.WorkingSet64 / 1048576.0, 1);
                var privMb = Math.Round(proc.PrivateMemorySize64 / 1048576.0, 1);
                ShellLog($"已回收 Shell 内存（原因：{reason}，WorkingSet={wsMb}MB，Private={privMb}MB）");
            }
            catch { }
        });
    }

    private static bool IsWebViewProcessExited(int pid)
    {
        try
        {
            using var p = Process.GetProcessById(pid);
            if (p.HasExited) return true;
            return !string.Equals(p.ProcessName, "msedgewebview2", StringComparison.OrdinalIgnoreCase);
        }
        catch (ArgumentException)
        {
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static async Task WaitWebViewProcessExitAsync(int pid, int timeoutMs)
    {
        try
        {
            using var p = Process.GetProcessById(pid);
            if (p.HasExited) return;
            if (!string.Equals(p.ProcessName, "msedgewebview2", StringComparison.OrdinalIgnoreCase)) return;
            using var cts = new CancellationTokenSource(timeoutMs);
            await p.WaitForExitAsync(cts.Token).ConfigureAwait(false);
        }
        catch (ArgumentException) { }
        catch (OperationCanceledException) { }
        catch { }
    }

    private static void TryKillWebViewProcessTree(int pid)
    {
        try
        {
            using var p = Process.GetProcessById(pid);
            if (!p.HasExited && string.Equals(p.ProcessName, "msedgewebview2", StringComparison.OrdinalIgnoreCase))
                p.Kill(entireProcessTree: true);
        }
        catch { }
    }

    /// <summary>初始化 WebView2 环境（带 15s×2 超时保护）。</summary>
    private async Task<(bool Ok, CoreWebView2Environment? Env, uint BrowserPid, TaskCompletionSource<bool>? ExitTcs)> InitWebView2Async(
        WebView2 webView, string userDataDir)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        string webViewError = "";
        CoreWebView2Environment? env = null;
        TaskCompletionSource<bool>? exitTcs = null;

        try
        {
            var envTask = CoreWebView2Environment.CreateAsync(null, userDataDir);
            // 15 秒超时，防止初始化卡死
            if (await System.Threading.Tasks.Task.WhenAny(envTask, System.Threading.Tasks.Task.Delay(15000)) == envTask)
            {
                env = await envTask;
                exitTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                EventHandler<CoreWebView2BrowserProcessExitedEventArgs>? onExited = null;
                onExited = (s, args) =>
                {
                    try { env.BrowserProcessExited -= onExited; } catch { }
                    exitTcs.TrySetResult(true);
                };
                env.BrowserProcessExited += onExited;

                if (webView.IsDisposed)
                    return (false, env, 0, exitTcs);

                var initTask = webView.EnsureCoreWebView2Async(env);
                if (await System.Threading.Tasks.Task.WhenAny(initTask, System.Threading.Tasks.Task.Delay(15000)) == initTask)
                {
                    await initTask; // 传播可能的异常
                    uint pid = webView.CoreWebView2?.BrowserProcessId ?? 0;
                    ShellLog($"WebView2 初始化完成：{sw.ElapsedMilliseconds}ms (BrowserPID={pid})");
                    return (true, env, pid, exitTcs);
                }
                webViewError = "WebView2 EnsureCoreWebView2Async 超时 (15s)";
            }
            else
            {
                webViewError = "WebView2 CreateAsync 超时 (15s)";
            }
        }
        catch (Exception ex)
        {
            if (webView.IsDisposed || _isWindowHidden || _isExiting)
            {
                ShellLog($"WebView2 初始化因窗口关闭而取消 ({sw.ElapsedMilliseconds}ms)");
                return (false, env, 0, exitTcs);
            }
            webViewError = $"{ex.GetType().Name}: {ex.Message}";
        }

        AppLog("Shell", $"WebView2 init failed ({sw.ElapsedMilliseconds}ms): {webViewError}");
        return (false, env, 0, exitTcs);
    }

    /// <summary>轮询后端根路径，最多等待 seconds 秒，就绪返回 true。</summary>
    private async Task<bool> WaitForApiReadyAsync(int seconds)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(2) };
        for (int i = 0; i < seconds; i++)
        {
            try
            {
                var resp = await http.GetAsync("http://127.0.0.1:3100/");
                if (resp.IsSuccessStatusCode)
                {
                    ShellLog($"后端就绪：{sw.ElapsedMilliseconds}ms（第 {i + 1} 次探测）");
                    return true;
                }
            }
            catch { }
            await Task.Delay(1000);
        }
        ShellLog($"后端就绪超时：{sw.ElapsedMilliseconds}ms（{seconds}s 内未就绪）");
        return false;
    }

    /// <summary>构建后端未就绪的诊断页（含最近日志尾，便于截图反馈）。</summary>
    private string BuildApiErrorHtml()
    {
        var logContent = "";
        try
        {
            var logPath = _appLogPath;
            if (File.Exists(logPath))
            {
                // 只读最后 50 行，避免页面太长
                var lines = File.ReadAllLines(logPath);
                var tail = lines.Skip(Math.Max(0, lines.Length - 50));
                logContent = System.Net.WebUtility.HtmlEncode(string.Join("\n", tail));
            }
        }
        catch { }

        return $@"<!DOCTYPE html><html><head><meta charset='utf-8'><title>Error</title>
<style>body{{background:#0d1117;color:#c9d1d9;font:16px/1.6 system-ui;padding:40px;max-width:700px;margin:0 auto}}
h1{{color:#f85149;font-size:20px}}p{{color:#8b949e}}code{{background:#161b22;padding:2px 8px;border-radius:4px}}
a{{color:#58a6ff}}pre{{background:#161b22;border:1px solid #30363d;border-radius:8px;padding:16px;overflow:auto;color:#f0883e;font-size:13px;margin-top:16px}}</style></head><body>
<h1>后端服务未响应</h1>
<p>斗战者控制台后端 API 在 30 秒内未能启动，正在尝试自动恢复…</p>
<p>1. 安装目录下的 <code>Douzhanzhe.API.exe</code> 是否存在<br>
2. 端口 3100 是否被其他程序占用<br>
3. 是否已安装 <a href='https://dotnet.microsoft.com/download/dotnet/8.0'>.NET 8 Desktop Runtime</a></p>
{(string.IsNullOrEmpty(logContent) ? "" : $"<p style='color:#c9d1d9;margin-top:24px'>启动日志（请截图反馈）：</p><pre>{logContent}</pre>")}
</body></html>";
    }

    /// <summary>
    /// 仅在版本变化时清理 WebView2 磁盘缓存，避免每次启动都做无谓的目录删除。
    /// 版本戳取自安装目录下的 version.txt（构建时同步真实版本号）——
    /// 不能用 Application.ProductVersion：Shell 的 csproj 未设 Version 属性，
    /// 它恒为 1.0.0.0，版本戳永不变化会导致升级后磁盘缓存不再清理（前端更新后缓存旧版本）。
    /// </summary>
    private void EnsureWebView2CachePurged(string userDataDir)
    {
        string[] cacheDirs = { "EBWebView\\Default\\Cache", "EBWebView\\Default\\Code Cache", "EBWebView\\Default\\GPUCache",
                               "EBWebView\\Default\\Service Worker", "EBWebView\\GrShaderCache", "EBWebView\\ShaderCache" };
        try
        {
            string curVer = ResolveAppVersion();
            string stampFile = Path.Combine(userDataDir, "cachestamp.txt");
            bool needPurge = true;
            if (File.Exists(stampFile))
            {
                try { needPurge = File.ReadAllText(stampFile).Trim() != curVer; } catch { needPurge = true; }
            }
            if (!needPurge) return;

            foreach (var sub in cacheDirs)
            {
                try
                {
                    var path = Path.Combine(userDataDir, sub);
                    if (Directory.Exists(path))
                        Directory.Delete(path, true);
                }
                catch { /* 单个缓存目录清除失败不影响启动 */ }
            }
            try { Directory.CreateDirectory(userDataDir); File.WriteAllText(stampFile, curVer); } catch { }
        }
        catch { /* 整体失败不影响启动 */ }
    }

    /// <summary>取程序真实版本：优先读安装目录 version.txt，其次退回程序集版本。</summary>
    private static string ResolveAppVersion()
    {
        try
        {
            var v = Path.Combine(AppContext.BaseDirectory, "version.txt");
            if (File.Exists(v))
            {
                var text = File.ReadAllText(v).Trim();
                if (!string.IsNullOrEmpty(text)) return text;
            }
        }
        catch { }
        return Application.ProductVersion ?? "0";
    }

    private void Form1_FormClosing(object? sender, FormClosingEventArgs e)
    {
        if (_closeToTray && e.CloseReason == CloseReason.UserClosing)
        {
            e.Cancel = true;
            if (WindowState != FormWindowState.Minimized)
                SaveWindowState();
            _isWindowHidden = true;
            Hide();
            ReleaseWebView2("关闭窗口至托盘");
            _trayIcon.ShowBalloonTip(3000, "斗战者控制台", "程序仍在后台运行，已释放界面进程内存，双击托盘图标恢复窗口。", ToolTipIcon.Info);
        }
        else
        {
            _isExiting = true;
            if (WindowState != FormWindowState.Minimized)
                SaveWindowState();
            ReleaseWebView2("退出应用", killIfStuck: false);
        }
    }

    private void Form1_Resize(object? sender, EventArgs e)
    {
        if (WindowState == FormWindowState.Minimized)
        {
            Hide();
            if (!_isStartupMinimized)
                _trayIcon.ShowBalloonTip(2000, "斗战者控制台", "已最小化到系统托盘。", ToolTipIcon.Info);
        }
        else if (Visible)
        {
            _restoreMaximizedOnShow = WindowState == FormWindowState.Maximized;
        }
    }

    private void Form1_Shown(object? sender, EventArgs e)
    {
        if (!_isStartupMinimized) return;

        // Shown 是窗口首次进入可见状态的最后兜底，避免异步初始化期间露出主窗口。
        _isWindowHidden = true;
        WindowState = FormWindowState.Minimized;
        Hide();
        ShellLog("启动时已隐藏到托盘");
    }

    private void ShowWindow()
    {
        if (_isExiting || IsDisposed) return;

        _isStartupMinimized = false;  // 清除开机标志，后续手动最小化正常显示气球通知
        _isWindowHidden = false;
        ShowInTaskbar = true;
        Show();
        if (WindowState == FormWindowState.Minimized)
        {
            WindowState = _restoreMaximizedOnShow ? FormWindowState.Maximized : FormWindowState.Normal;
            _restoreMaximizedOnShow = false;
        }
        BringToFront();
        Activate();

        // 若 WebView2 在关闭窗口时已释放（或最小化启动尚未创建），按需重新创建
        _ = EnsureWebViewMountedAsync(navigateAfterInit: true);
    }

    private void ExitApp()
    {
        _isExiting = true;
        _closeToTray = false;
        _healthTimer?.Stop();
        _healthTimer?.Dispose();
        ReleaseWebView2("托盘退出", killIfStuck: false);
        _trayIcon.Visible = false;
        _trayIcon.Dispose();

        // 先通知后端优雅关闭（停止内核驱动 + 释放资源）
        try
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(5) };
            http.PostAsync("http://127.0.0.1:3100/api/shutdown", null).Wait(5000);
        }
        catch { }

        // 杀掉后端 API 进程（:3100），避免孤儿进程
        KillProcessOnPort(3100);

        // 旧版内核驱动 (inpoutx64/WinRing0) 已由 PawnIO 替代，安装包自动清理
        Application.Exit();
    }

    private static void StopDriverService(string svcName)
    {
        try
        {
            var psi = new ProcessStartInfo("sc.exe", $"stop {svcName}")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true
            };
            using var p = Process.Start(psi);
            p?.WaitForExit(3000);
        }
        catch { }
    }

    // ---- 统一日志: 与后端 AppLog 同目录、按实例隔离 ----
    // 正式安装版写 app.log；开发实例写 app-dev.log（不与正式版抢同一个文件）。
    private static readonly string _logDir = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "Douzhanzhe Console", "logs");
    private static readonly string _appLogPath =
        Douzhanzhe.Shared.InstanceIdentity.LogFilePath(_logDir);

    internal static void AppLog(string tag, string msg)
    {
        try
        {
            Directory.CreateDirectory(_logDir);
            // ★ FileShare.ReadWrite：避免多个 Shell/API 实例互相锁日志文件
            // File.AppendAllText 默认 FileShare.Read 会排斥其它写入者
            using var fs = new FileStream(_appLogPath, FileMode.Append, FileAccess.Write,
                                            FileShare.ReadWrite | FileShare.Delete);
            using var sw = new StreamWriter(fs, new System.Text.UTF8Encoding(false));
            sw.Write($"[{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff}] [{tag}] {msg}\n");
        }
        catch { }
    }

    private void ShellLog(string msg) => AppLog("Shell", msg);

    private async void HealthTimer_Tick(object? sender, EventArgs e)
    {
        // 防止重入：上一次检查还没完成时跳过
        _healthTimer?.Stop();

        bool alive = false;
        try
        {
            var resp = await _healthHttp.GetAsync("http://127.0.0.1:3100/api/health");
            alive = resp.IsSuccessStatusCode;
        }
        catch { }

        if (alive)
        {
            _healthFailCount = 0;
            // 后端恢复（宕机恢复 或 初始就绪失败后的恢复）：导航到真实应用界面
            if (_backendWasDown || _initialApiFailed)
            {
                _backendWasDown = false;
                _initialApiFailed = false;
                if (_webView is { IsDisposed: false, CoreWebView2: not null })
                {
                    ShellLog("后端已恢复，加载应用界面");
                    try { _webView.Source = new Uri(AppUri); } catch { }
                }
                else
                {
                    ShellLog("后端已恢复（主窗口已关闭，暂不加载界面）");
                }
            }
        }
        else
        {
            _healthFailCount++;
            if (_healthFailCount == 1)
                ShellLog("健康检查失败 (1/2)，等待下次确认");

            // 连续 2 次失败（约 16 秒）才触发重启，避免网络抖动误判
            if (_healthFailCount >= 2)
            {
                ShellLog("健康检查连续失败 2 次，重启后端");
                _backendWasDown = true;
                _healthFailCount = 0;
                StartApiIfNotRunning();

                // 等待后端恢复（最多 20 秒）
                using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(2) };
                bool recovered = false;
                for (int i = 0; i < 20; i++)
                {
                    try
                    {
                        var resp = await http.GetAsync("http://127.0.0.1:3100/");
                        if (resp.IsSuccessStatusCode)
                        {
                            if (_webView is { IsDisposed: false, CoreWebView2: not null })
                            {
                                ShellLog($"后端重启成功 ({i + 1}s)，加载应用界面");
                                try { _webView.Source = new Uri(AppUri); } catch { }
                            }
                            else
                            {
                                ShellLog($"后端重启成功 ({i + 1}s)（主窗口已关闭，暂不加载界面）");
                            }
                            _backendWasDown = false;
                            _initialApiFailed = false;
                            recovered = true;
                            break;
                        }
                    }
                    catch { }
                    await Task.Delay(1000);
                }
                if (!recovered)
                {
                    ShellLog("后端重启超时 (20s)，WebView2 保持当前状态");
                }
            }
        }

        _healthTimer?.Start();
    }

    private void KillProcessOnPort(int port)
    {
        try
        {
            var psi = new ProcessStartInfo("netstat", "-ano")
            {
                RedirectStandardOutput = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };
            using var p = Process.Start(psi);
            if (p == null) return;

            var output = p.StandardOutput.ReadToEnd();
            p.WaitForExit();

            foreach (var line in output.Split('\n'))
            {
                if (line.Contains($":{port}") && line.Contains("LISTENING"))
                {
                    var parts = line.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries);
                    if (parts.Length > 0 && int.TryParse(parts[^1], out var pid) && pid > 0)
                    {
                        try { Process.GetProcessById(pid).Kill(); } catch { }
                    }
                }
            }
        }
        catch { }
    }

    private bool IsPortListening(int port)
    {
        try
        {
            using var tcp = new System.Net.Sockets.TcpClient();
            var connectTask = tcp.ConnectAsync("127.0.0.1", port);
            // 500ms 超时：连得上即视为监听中；超时或被拒即未就绪（不 spawn 进程，比 netstat 更快更稳）
            if (System.Threading.Tasks.Task.WhenAny(connectTask, System.Threading.Tasks.Task.Delay(500)).GetAwaiter().GetResult() == connectTask)
            {
                try { connectTask.GetAwaiter().GetResult(); return true; }
                catch { return false; }
            }
            return false;
        }
        catch { return false; }
    }

    private static string SharedConfigDir()
    {
        var local = Path.Combine(AppContext.BaseDirectory, "config");
        // 开发环境：向上找到仓库根目录（存在 AGENTS.md + server/config）后使用共享 config
        for (var d = new DirectoryInfo(AppContext.BaseDirectory); d != null; d = d.Parent)
        {
            var candidate = Path.Combine(d.FullName, "server", "config");
            if (Directory.Exists(candidate) && File.Exists(Path.Combine(d.FullName, "AGENTS.md")))
                return Path.GetFullPath(candidate);
        }
        Directory.CreateDirectory(local);
        return local;
    }

    private static bool? TryReadConfiguredStartupMinimized()
    {
        try
        {
            var path = Path.Combine(SharedConfigDir(), "auto-start-opts.json");
            if (!File.Exists(path)) return null;

            using var doc = JsonDocument.Parse(File.ReadAllText(path));
            if (doc.RootElement.TryGetProperty("minimized", out var minimized) &&
                minimized.ValueKind is JsonValueKind.True or JsonValueKind.False)
            {
                return minimized.GetBoolean();
            }
        }
        catch { }

        return null;
    }

    private void ReportElevationStatus()
    {
        try
        {
            using var identity = WindowsIdentity.GetCurrent();
            var isElevated = new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
            var path = Path.Combine(SharedConfigDir(), "permission.json");
            var tmpPath = path + ".tmp";
            File.WriteAllText(tmpPath, JsonSerializer.Serialize(new
            {
                isElevated,
                source = "shell",
                pid = Environment.ProcessId,
                reportedAt = DateTime.Now.ToString("yyyy-MM-ddTHH:mm:ss")
            }));
            File.Move(tmpPath, path, overwrite: true);
            ShellLog($"[Permission] isElevated={isElevated}, reported to {path}");
        }
        catch
        {
            // 权限上报失败不影响启动
        }
    }

    private void StartApiIfNotRunning()
    {
        if (IsPortListening(3100))
        {
            // 3100 已被占用：只有"正式安装目录下的那个 API"才是我们自己的后端，可以复用；
            // 若是开发实例占了 3100，正式版直接复用会连到开发后端上（行为/配置都不对）→ 拒绝启动。
            var owner = Douzhanzhe.Shared.InstanceIdentity.GetPortOwnerExePath(3100);
            if (owner != null && !Douzhanzhe.Shared.InstanceIdentity.IsInstalledPath(owner))
            {
                AppLog("API-Startup", $"ERROR: 端口 3100 被非正式安装目录的 API 占用（{owner}）。" +
                                     "正式版不能复用开发实例的后端，请先关闭开发实例。");
            }
            return;
        }

        var baseDir = AppContext.BaseDirectory;
        var apiExe = Path.Combine(baseDir, "Douzhanzhe.API.exe");

        AppLog("API-Startup", $"begin, BaseDir={baseDir}");

        if (!File.Exists(apiExe))
        {
            AppLog("API-Startup", $"ERROR: Douzhanzhe.API.exe not found at {apiExe}");
            // 列出目录内容帮助排查
            try {
                var files = Directory.GetFiles(baseDir, "*.exe");
                AppLog("API-Startup", $"EXE files in {baseDir}: {string.Join(", ", files.Select(Path.GetFileName))}");
            } catch { }
            return;
        }

        AppLog("API-Startup", $"Starting: {apiExe}");
        try
        {
            var psi = new ProcessStartInfo(apiExe)
            {
                WorkingDirectory = baseDir,
                UseShellExecute = false,
                CreateNoWindow = true,
                WindowStyle = ProcessWindowStyle.Hidden,
                Arguments = "--urls=http://127.0.0.1:3100",
                RedirectStandardError = true,
                RedirectStandardOutput = true
            };
            var proc = Process.Start(psi);
            if (proc == null)
            {
                AppLog("API-Startup", "ERROR: Process.Start returned null");
                return;
            }
            AppLog("API-Startup", $"PID: {proc.Id}");

            // 立即检查进程是否已退出（无需 sleep：若已崩溃则立即记录，否则视为运行中）
            if (proc.HasExited)
            {
                AppLog("API-Startup", $"ERROR: Process exited immediately with code {proc.ExitCode}");
                try {
                    var stderr = proc.StandardError.ReadToEnd();
                    if (!string.IsNullOrEmpty(stderr))
                        AppLog("API-Startup", $"STDERR: {stderr[..Math.Min(stderr.Length, 2000)]}");
                    var stdout = proc.StandardOutput.ReadToEnd();
                    if (!string.IsNullOrEmpty(stdout))
                        AppLog("API-Startup", $"STDOUT: {stdout[..Math.Min(stdout.Length, 2000)]}");
                } catch { }
            }
            else
            {
                AppLog("API-Startup", "Process running, waiting for port...");
            }
        }
        catch (Exception ex)
        {
            AppLog("API-Startup", $"ERROR: {ex.GetType().Name}: {ex.Message}");
        }
    }

    /// <summary>
    /// 恢复上次关闭时的窗口尺寸、位置和最大化状态
    /// </summary>
    private void RestoreWindowState()
    {
        try
        {
            if (!File.Exists(_winStatePath)) return;
            var json = File.ReadAllText(_winStatePath);
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;

            int w = root.TryGetProperty("width", out var wv) ? wv.GetInt32() : 0;
            int h = root.TryGetProperty("height", out var hv) ? hv.GetInt32() : 0;
            int x = root.TryGetProperty("x", out var xv) ? xv.GetInt32() : int.MinValue;
            int y = root.TryGetProperty("y", out var yv) ? yv.GetInt32() : int.MinValue;
            bool max = root.TryGetProperty("maximized", out var mv) && mv.GetBoolean();

            if (w > 100 && h > 100)
            {
                Width = w;
                Height = h;
            }

            if (x != int.MinValue && y != int.MinValue)
            {
                // 验证保存的位置仍在某个屏幕可见范围内
                var pt = new Point(x, y);
                bool onScreen = false;
                foreach (var scr in Screen.AllScreens)
                {
                    var r = scr.WorkingArea;
                    if (r.Contains(pt) || r.IntersectsWith(new Rectangle(x, y, Math.Max(w, 200), Math.Max(h, 200))))
                    {
                        onScreen = true;
                        break;
                    }
                }
                if (onScreen)
                {
                    StartPosition = FormStartPosition.Manual;
                    Location = new Point(x, y);
                }
            }

            if (max)
            {
                if (_isStartupMinimized)
                    _restoreMaximizedOnShow = true;
                else
                    WindowState = FormWindowState.Maximized;
            }
        }
        catch { }
    }

    /// <summary>
    /// 保存当前窗口尺寸、位置和最大化状态到配置文件
    /// </summary>
    private void SaveWindowState()
    {
        try
        {
            var dir = Path.GetDirectoryName(_winStatePath)!;
            if (!Directory.Exists(dir)) Directory.CreateDirectory(dir);

            // 如果窗口最大化，保存 RestoreBounds（恢复前的尺寸）
            var bounds = WindowState == FormWindowState.Maximized ? RestoreBounds : new Rectangle(Location, Size);
            var data = new
            {
                width = bounds.Width,
                height = bounds.Height,
                x = bounds.X,
                y = bounds.Y,
                maximized = WindowState == FormWindowState.Maximized
            };
            File.WriteAllText(_winStatePath, JsonSerializer.Serialize(data));
        }
        catch { }
    }

    protected override void WndProc(ref Message m)
    {
        if (Program.WM_SHOW_MAIN_WINDOW != 0 && m.Msg == (int)Program.WM_SHOW_MAIN_WINDOW)
        {
            BeginInvoke(ShowWindow);
            return;
        }
        if (m.Msg == WM_HOTKEY)
        {
            int winId = m.WParam.ToInt32();
            if (_hotkeyIdToAction.TryGetValue(winId, out var action))
            {
                ShellLog($"[Hotkey] WndProc WM_HOTKEY: winId={winId}, action={action}");
                if (action == "monitor-off")
                {
                    try
                    {
                        Process.Start(new ProcessStartInfo
                        {
                            FileName = Application.ExecutablePath,
                            Arguments = "--monitor-off",
                            UseShellExecute = false,
                            CreateNoWindow = true
                        });
                    }
                    catch { }
                }
                else if (action.StartsWith("mode:"))
                {
                    var mode = action[5..];
                    Task.Run(async () =>
                    {
                        var ok = await PostApiAsync("/api/overrides/switch", $"{{\"mode\":\"{mode}\"}}");
                        if (!ok) ShellLog($"[Hotkey] 模式切换请求失败: {mode}");
                    });
                }
            }
        }
        const int WM_SETTINGCHANGE = 0x001A;
        if (m.Msg == WM_SETTINGCHANGE && m.LParam != IntPtr.Zero)
        {
            string area = Marshal.PtrToStringAuto(m.LParam);
            if (area == "ImmersiveColorSet")
                BeginInvoke(ApplyDwmAttributes);
        }
        base.WndProc(ref m);
    }

    // 依次尝试 3100（安装版）/ 3101（开发版），任一 API 响应成功即返回
    private static async Task<bool> PostApiAsync(string path, string json)
    {
        foreach (var baseUrl in new[] { "http://127.0.0.1:3100", "http://127.0.0.1:3101" })
        {
            try
            {
                using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(5) };
                var content = new StringContent(json, Encoding.UTF8, "application/json");
                var resp = await http.PostAsync(baseUrl + path, content);
                if (resp.IsSuccessStatusCode) return true;
            }
            catch { /* try next */ }
        }
        return false;
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            // 清理所有已注册热键
            foreach (var winId in _registeredWinIds)
                UnregisterHotKey(Handle, winId);
            _registeredWinIds.Clear();
            _hotkeyIdToAction.Clear();
            _healthTimer?.Stop();
            _healthTimer?.Dispose();
            _hotkeyPollTimer?.Dispose();
            _hotkeyWatcher?.Dispose();
            _notifyDebounceTimer?.Dispose();
            _notifyWatcher?.Dispose();
            _isExiting = true;
            _trayIcon?.Dispose();
            _trayMenu?.Dispose();
            ReleaseWebView2("窗体释放", killIfStuck: false);
            RemoveWebViewErrorLabel();
        }
        base.Dispose(disposing);
    }

    // ---- 热键管理 ----

    /// <summary>
    /// 解析 config 目录，与 API 端 Program.cs 使用相同逻辑：
    /// 优先 BaseDirectory/config/，若不存在则回退到项目根目录/config/
    /// </summary>
    private void StartConfigWatcher()
    {
        try
        {
            var sharedDir = SharedConfigDir();
            if (!Directory.Exists(sharedDir)) Directory.CreateDirectory(sharedDir);
            _configWatcher = new FileSystemWatcher(sharedDir, "ui-state.json")
            {
                EnableRaisingEvents = true,
                NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.FileName | NotifyFilters.CreationTime
            };
            void OnConfigChanged()
            {
                ShellLog("[DWM] Config file changed, calling ApplyDwmAttributes");
                try { _configWatcher.EnableRaisingEvents = false; BeginInvoke(ApplyDwmAttributes); }
                finally { _configWatcher.EnableRaisingEvents = true; }
            }
            _configWatcher.Changed += (s, e) => OnConfigChanged();
            _configWatcher.Created += (s, e) => OnConfigChanged();
            _configWatcher.Renamed += (s, e) => OnConfigChanged();
        }
        catch { }
    }

    private void StartNotifyWatcher()
    {
        try
        {
            var sharedDir = SharedConfigDir();
            if (!Directory.Exists(sharedDir)) Directory.CreateDirectory(sharedDir);
            _notifyWatcher = new FileSystemWatcher(sharedDir, "notify.json")
            {
                EnableRaisingEvents = true,
                NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.FileName | NotifyFilters.CreationTime
            };
            _notifyDebounceTimer = new System.Threading.Timer(_ =>
            {
                try { BeginInvoke(HandleNotifyFileChanged); }
                catch { }
            }, null, Timeout.Infinite, Timeout.Infinite);
            void OnNotifyChanged()
            {
                ShellLog("[Notify] file change event");
                _notifyDebounceTimer?.Change(300, Timeout.Infinite);
            }
            _notifyWatcher.Changed += (s, e) => OnNotifyChanged();
            _notifyWatcher.Created += (s, e) => OnNotifyChanged();
            _notifyWatcher.Renamed += (s, e) => OnNotifyChanged();
            ShellLog("[Notify] watcher started");
        }
        catch (Exception ex)
        {
            ShellLog($"[Notify] watcher start failed: {ex.Message}");
        }
    }

    private void HandleNotifyFileChanged()
    {
        try
        {
            ShellLog("[Notify] handle start");
            var path = Path.Combine(SharedConfigDir(), "notify.json");
            var fi = new FileInfo(path);
            if (!fi.Exists || fi.Length == 0) return;
            if (_lastNotifyWriteUtc != DateTime.MinValue && fi.LastWriteTimeUtc <= _lastNotifyWriteUtc)
                return;
            _lastNotifyWriteUtc = fi.LastWriteTimeUtc;

            using var doc = JsonDocument.Parse(File.ReadAllText(path));
            var root = doc.RootElement;
            var title = root.TryGetProperty("title", out var t) && t.ValueKind == JsonValueKind.String ? t.GetString() ?? "" : "";
            var message = root.TryGetProperty("message", out var m) && m.ValueKind == JsonValueKind.String ? m.GetString() ?? "" : "";
            var level = root.TryGetProperty("level", out var l) && l.ValueKind == JsonValueKind.String ? l.GetString() ?? "info" : "info";
            var createdAt = root.TryGetProperty("createdAt", out var c) && c.ValueKind == JsonValueKind.String ? c.GetString() ?? "" : "";

            var key = $"{createdAt}|{title}|{message}";
            if (key == _lastNotifyKey) return;
            _lastNotifyKey = key;

            if (string.IsNullOrWhiteSpace(title) && string.IsNullOrWhiteSpace(message)) return;

            if (!ShowWindowsToast(title, message, level))
                ShowTrayBalloon(title, message, level);
        }
        catch (Exception ex)
        {
            ShellLog($"[Notify] handle failed: {ex.Message}");
        }
    }

    private bool ShowWindowsToast(string title, string message, string level)
    {
        try
        {
            var xml = ToastNotificationManager.GetTemplateContent(ToastTemplateType.ToastText02);
            var texts = xml.GetElementsByTagName("text");
            texts[0].AppendChild(xml.CreateTextNode(title));
            texts[1].AppendChild(xml.CreateTextNode(message));

            var notifier = ToastNotificationManager.CreateToastNotifier("KanzakiK.DouzhanzheConsole");
            notifier.Show(new ToastNotification(xml));
            ShellLog($"[Notify] toast shown: {title}");
            return true;
        }
        catch (Exception ex)
        {
            ShellLog($"[Notify] toast failed, fallback balloon: {ex.GetType().Name}: {ex.Message}");
            return false;
        }
    }

    private void ShowTrayBalloon(string title, string message, string level)
    {
        try
        {
            var icon = level.ToLowerInvariant() switch
            {
                "warning" => ToolTipIcon.Warning,
                "error" => ToolTipIcon.Error,
                _ => ToolTipIcon.Info
            };
            _trayIcon?.ShowBalloonTip(4000, title, message, icon);
            ShellLog($"[Notify] balloon shown: {title}");
        }
        catch (Exception ex)
        {
            ShellLog($"[Notify] balloon failed: {ex.Message}");
        }
    }

    private string ResolveConfigDir()
    {
        var configDir = Path.Combine(AppContext.BaseDirectory, "config");
        if (!Directory.Exists(configDir))
        {
            var devConfig = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "config"));
            if (Directory.Exists(devConfig))
                configDir = devConfig;
        }
        Directory.CreateDirectory(configDir);
        return configDir;
    }

    private string HotkeyConfigPath => Path.Combine(ResolveConfigDir(), "hotkey-config.json");
    private string HotkeyStatusPath => Path.Combine(ResolveConfigDir(), "hotkey-status.json");

    private void RegisterHotkeysFromConfig()
    {
        // 注销所有已注册热键
        foreach (var winId in _registeredWinIds)
            UnregisterHotKey(Handle, winId);
        _registeredWinIds.Clear();
        _hotkeyIdToAction.Clear();

        // 读取配置（合并默认值 + 用户自定义）
        var hotkeys = new Dictionary<string, (string modifiers, string key, bool enabled)>();
        foreach (var def in DefaultHotkeys)
            hotkeys[def.id] = (def.modifiers, def.key, true);

        try
        {
            if (File.Exists(HotkeyConfigPath))
            {
                _lastHotkeyConfigWrite = File.GetLastWriteTime(HotkeyConfigPath);
                var json = File.ReadAllText(HotkeyConfigPath);
                using var doc = JsonDocument.Parse(json);
                if (doc.RootElement.TryGetProperty("hotkeys", out var hkObj))
                {
                    foreach (var prop in hkObj.EnumerateObject())
                    {
                        var mods = prop.Value.TryGetProperty("modifiers", out var m) ? m.GetString() ?? "ctrl,shift" : "ctrl,shift";
                        var k = prop.Value.TryGetProperty("key", out var kv) ? kv.GetString() ?? "Q" : "Q";
                        var en = prop.Value.TryGetProperty("enabled", out var ev) ? ev.GetBoolean() : true;
                        hotkeys[prop.Name] = (mods, k, en);
                    }
                }
                else
                {
                    // 兼容旧格式
                    if (doc.RootElement.TryGetProperty("monitorOff", out var mo))
                    {
                        var mods = mo.TryGetProperty("modifiers", out var m) ? m.GetString() ?? "ctrl,shift" : "ctrl,shift";
                        var k = mo.TryGetProperty("key", out var kv) ? kv.GetString() ?? "Q" : "Q";
                        var en = mo.TryGetProperty("enabled", out var ev) ? ev.GetBoolean() : true;
                        hotkeys["monitor-off"] = (mods, k, en);
                    }
                }
            }
        }
        catch { }

        // 全局互斥检测：检查内部重复
        var comboSet = new Dictionary<string, string>(); // "mods+key" → configId
        var conflicts = new List<string>();

        int nextWinId = 1;
        foreach (var kvp in hotkeys)
        {
            var id = kvp.Key;
            var (mods, key, enabled) = kvp.Value;
            if (!enabled) { ShellLog($"[Hotkey] 跳过 (disabled): {id}"); continue; }
            var combo = $"{mods}+{key}".ToLowerInvariant();
            if (comboSet.ContainsKey(combo))
            {
                ShellLog($"[Hotkey] 内部冲突: {id} 与 {comboSet[combo]} 都是 {combo}");
                conflicts.Add(id);
                conflicts.Add(comboSet[combo]);
                continue;
            }
            comboSet[combo] = id;

            int winId = nextWinId++;
            bool ok = TryRegisterHotkey(winId, mods, key);
            ShellLog($"[Hotkey] RegisterHotKey({id}, {mods}+{key}, winId={winId}) = {ok}");
            if (ok)
            {
                // 映射到实际动作：mode-office → mode:office；monitor-off 原样保留
                _hotkeyIdToAction[winId] = DefaultHotkeyActions.TryGetValue(id, out var action) ? action : id;
                _registeredWinIds.Add(winId);
            }
            else
            {
                ShellLog($"[Hotkey] 外部冲突: {id} ({mods}+{key}) 已被其他程序占用");
                conflicts.Add(id); // 外部程序占用
            }
        }
        ShellLog($"[Hotkey] 注册完成: 成功 {_registeredWinIds.Count} 个, 冲突 {conflicts.Count} 个");

        WriteHotkeyStatus(conflicts);
    }

    private bool TryRegisterHotkey(int id, string modifiersStr, string keyStr)
    {
        uint fsModifiers = MOD_NOREPEAT;
        var parts = modifiersStr.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        foreach (var m in parts)
        {
            switch (m.ToLowerInvariant())
            {
                case "ctrl": case "control": fsModifiers |= MOD_CONTROL; break;
                case "alt": fsModifiers |= MOD_ALT; break;
                case "shift": fsModifiers |= MOD_SHIFT; break;
                case "win": fsModifiers |= MOD_WIN; break;
            }
        }

        uint vk = 0;
        if (EventCodeVkMap.TryGetValue(keyStr, out var mappedVk))
            vk = mappedVk;
        else if (keyStr.Length == 1 && char.IsLetter(keyStr[0]))
            vk = (uint)char.ToUpperInvariant(keyStr[0]);
        else if (keyStr.Length == 1 && char.IsDigit(keyStr[0]))
            vk = (uint)keyStr[0];
        else if (Enum.TryParse<Keys>(keyStr, true, out var parsedKey))
            vk = (uint)parsedKey;
        else
        {
            ShellLog($"[Hotkey] 无法解析按键: {keyStr}，跳过注册（不再 fallback Q）");
            return false;
        }

        return RegisterHotKey(Handle, id, fsModifiers, vk);
    }

    private void WriteHotkeyStatus(List<string> conflicts)
    {
        try
        {
            var dir = Path.GetDirectoryName(HotkeyStatusPath)!;
            if (!Directory.Exists(dir)) Directory.CreateDirectory(dir);
            File.WriteAllText(HotkeyStatusPath,
                JsonSerializer.Serialize(new { conflicts }));
        }
        catch { }
    }

    private void StartHotkeyWatcher()
    {
        var dir = Path.GetDirectoryName(HotkeyConfigPath);
        var file = Path.GetFileName(HotkeyConfigPath);
        if (dir == null || !Directory.Exists(dir)) return;

        _hotkeyWatcher = new FileSystemWatcher(dir, file)
        {
            NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.CreationTime | NotifyFilters.Size,
            EnableRaisingEvents = true
        };
        // 防抖：短时间内多次变更只触发一次
        System.Timers.Timer? debounce = null;
        _hotkeyWatcher.Changed += (s, e) =>
        {
            debounce?.Stop();
            debounce?.Dispose();
            debounce = new System.Timers.Timer(300) { AutoReset = false };
            debounce.Elapsed += (_, _) =>
            {
                if (InvokeRequired) BeginInvoke(new Action(RegisterHotkeysFromConfig));
                else RegisterHotkeysFromConfig();
            };
            debounce.Start();
        };

        // 定时器轮询回退：每 2 秒检查配置文件写入时间，补偿 FileSystemWatcher 可能漏检
        _hotkeyPollTimer = new System.Windows.Forms.Timer { Interval = 2000 };
        _hotkeyPollTimer.Tick += (s, e) =>
        {
            try
            {
                if (File.Exists(HotkeyConfigPath))
                {
                    var writeTime = File.GetLastWriteTime(HotkeyConfigPath);
                    if (writeTime > _lastHotkeyConfigWrite)
                    {
                        _lastHotkeyConfigWrite = writeTime;
                        RegisterHotkeysFromConfig();
                    }
                }
            }
            catch { }
        };
        _hotkeyPollTimer.Start();
    }
    // ---- DWMWA 标题栏样式 ----
    private void ApplyDwmAttributes()
    {
        try
        {
            var theme = ReadThemeFromConfig(); ShellLog($"[DWM] ApplyDwmAttributes called, theme='{theme}'");
            bool isDark = theme switch
            {
                "dark" => true,
                "light" => false,
                _ => IsWindowsDarkMode()
            };
            int darkMode = isDark ? 1 : 0;
            DwmSetWindowAttribute(this.Handle, DWMWA_USE_IMMERSIVE_DARK_MODE, ref darkMode, sizeof(int));
            int cornerPref = DWM_WINDOW_CORNER_ROUND;
            DwmSetWindowAttribute(this.Handle, DWMWA_WINDOW_CORNER_PREFERENCE, ref cornerPref, sizeof(int));
            int mica = 1;
            DwmSetWindowAttribute(this.Handle, DWMWA_MICA_TABBED, ref mica, sizeof(int));
        }
        catch { }
    }

    private string? ReadThemeFromConfig()
    {
        try
        {
            var cfgDir = ResolveConfigDir();
            string[] paths = new[] {
                Path.Combine(cfgDir, "ui-state.json"),
                Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "..", "server", "config", "ui-state.json")),
            };
            foreach (var path in paths)
            {
                ShellLog($"[DWM] ReadThemeFromConfig: checking path={path}");
                if (!File.Exists(path)) { ShellLog($"[DWM] ReadThemeFromConfig: path NOT FOUND"); continue; }
                var json = File.ReadAllText(path);
                ShellLog($"[DWM] ReadThemeFromConfig: file content='{json}'");
                using var doc = JsonDocument.Parse(json);
                if (doc.RootElement.TryGetProperty("theme", out var theme))
                {
                    var val = theme.GetString();
                    ShellLog($"[DWM] ReadThemeFromConfig: found theme='{val}'");
                    return val;
                }
                else
                {
                    ShellLog($"[DWM] ReadThemeFromConfig: file has no 'theme' property");
                }
            }
        }
        catch (Exception ex) { ShellLog($"[DWM] ReadThemeFromConfig: EXCEPTION {ex.GetType().Name}: {ex.Message}"); }
        return null;
    }

    private static bool IsWindowsDarkMode()
    {
        try
        {
            using var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(
                @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
            if (key != null)
            {
                var v = key.GetValue("AppsUseLightTheme");
                return v is int i && i == 0;
            }
        }
        catch { }
        return true;
    }
}
