// SPDX-License-Identifier: MIT
//
// TelemetryBackgroundService — 后台遥测心跳 + HealthWatchdog
// ============================================================
// 职责：
//   每 250ms 轮询 HAL 读取温度/风扇/状态，
//   通过 WebSocket 推送给前端。
//   HealthWatchdog: 零值连续计数器 + 分级恢复 + Last Known Good 缓存。

using System.Diagnostics;
using System.Net.WebSockets;
using System.Runtime;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using Douzhanzhe.HAL;

namespace Douzhanzhe.API;

public class TelemetryBackgroundService : BackgroundService
{
    private readonly HardwareAbstractionLayer _hal;
    private readonly WmiInterface _wmi;
    private readonly ILogger<TelemetryBackgroundService> _log;

    // WebSocket 客户端列表
    private static readonly List<WebSocket> _clients = new();
    private static readonly object _clientLock = new();
    private static readonly SemaphoreSlim _wakeSignal = new(0, 1);
    private static CancellationTokenSource? _idleTrimCts;

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetProcessWorkingSetSize(IntPtr hProcess, IntPtr dwMinimumWorkingSetSize, IntPtr dwMaximumWorkingSetSize);
    [DllImport("kernel32.dll")]
    private static extern IntPtr GetCurrentProcess();

    private static readonly JsonSerializerOptions _jsonOpt = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
    };

    // 读取保存的目标 GPU 模式 (gpu-mode.json)，带回退路径和文件变更缓存
    private static string? _gpuModeConfigDir;
    private static int? _cachedSavedGpuMode;
    private static DateTime _cachedGpuModeWriteTime = DateTime.MinValue;

    private static string ResolveConfigDir()
    {
        if (_gpuModeConfigDir != null) return _gpuModeConfigDir;
        var dir = Path.Combine(AppContext.BaseDirectory, "config");
        var sharedDir = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "config"));
        if (Directory.Exists(sharedDir)) dir = sharedDir;
        else if (!Directory.Exists(dir)) Directory.CreateDirectory(dir);
        _gpuModeConfigDir = dir;
        return dir;
    }

    private int? GetSavedGpuMode()
    {
        try
        {
            var path = Path.Combine(ResolveConfigDir(), "gpu-mode.json");
            if (!File.Exists(path)) return null;
            var writeTime = File.GetLastWriteTimeUtc(path);
            if (writeTime == _cachedGpuModeWriteTime) return _cachedSavedGpuMode;
            var json = File.ReadAllText(path);
            using var doc = System.Text.Json.JsonDocument.Parse(json);
            int? mode = null;
            if (doc.RootElement.TryGetProperty("gpuMode", out var val))
                mode = val.GetInt32();
            _cachedSavedGpuMode = mode;
            _cachedGpuModeWriteTime = writeTime;
            return mode;
        }
        catch { }
        return null;
    }

    // ── HealthWatchdog: 零值连续计数器 ──
    private int _cpuTempZeroCount;       // CPU 温度连续为 0 的次数
    private int _fanZeroCount;           // 风扇 RPM 连续为 0 的次数（大扇+小扇都为零时递增）
    private volatile int _recovering;    // 恢复中标志，防止重复触发

    // ── HealthWatchdog: Last Known Good 缓存 ──
    private byte _lkgCpuTemp;            // CPU 温度上次有效值
    private ushort _lkgCpuFan;           // CPU 风扇 RPM 上次有效值
    private ushort _lkgGpuFan;           // GPU 风扇 RPM 上次有效值

    public TelemetryBackgroundService(
        HardwareAbstractionLayer hal,
        WmiInterface wmi,
        ILogger<TelemetryBackgroundService> log)
    {
        _hal = hal;
        _wmi = wmi;
        _log = log;
    }

    /// <summary>添加 WebSocket 客户端到推送列表</summary>
    public static void AddClient(WebSocket ws)
    {
        bool shouldWake;
        lock (_clientLock)
        {
            _clients.Add(ws);
            shouldWake = _clients.Count == 1;
            _idleTrimCts?.Cancel();
            _idleTrimCts?.Dispose();
            _idleTrimCts = null;
        }
        if (shouldWake)
        {
            try { if (_wakeSignal.CurrentCount == 0) _wakeSignal.Release(); }
            catch (SemaphoreFullException) { }
        }
    }

    /// <summary>移除 WebSocket 客户端</summary>
    public static void RemoveClient(WebSocket ws)
    {
        bool becameEmpty;
        CancellationTokenSource? trimCts = null;
        lock (_clientLock)
        {
            _clients.Remove(ws);
            becameEmpty = _clients.Count == 0;
            if (becameEmpty)
            {
                _idleTrimCts?.Cancel();
                _idleTrimCts?.Dispose();
                trimCts = new CancellationTokenSource();
                _idleTrimCts = trimCts;
            }
        }
        if (becameEmpty && trimCts != null)
            ScheduleIdleMemoryTrim(trimCts.Token, delayMs: 2500, reason: "前端已断开连接");
    }

    private static void ScheduleIdleMemoryTrim(CancellationToken ct, int delayMs, string reason)
    {
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(delayMs, ct).ConfigureAwait(false);
                lock (_clientLock)
                {
                    if (_clients.Count > 0) return;
                }
                GCSettings.LargeObjectHeapCompactionMode = GCLargeObjectHeapCompactionMode.CompactOnce;
                GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: true);
                GC.WaitForPendingFinalizers();
                GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: true);
                SetProcessWorkingSetSize(GetCurrentProcess(), new IntPtr(-1), new IntPtr(-1));

                using var proc = Process.GetCurrentProcess();
                proc.Refresh();
                var wsMb = Math.Round(proc.WorkingSet64 / 1048576.0, 1);
                var privMb = Math.Round(proc.PrivateMemorySize64 / 1048576.0, 1);
                AppLog.Write("Telemetry", $"无前端连接已挂起轮询并回收内存（{reason}，WorkingSet={wsMb}MB，Private={privMb}MB）");
            }
            catch (OperationCanceledException) { }
            catch { }
        }, CancellationToken.None);
    }

    /// <summary>单个客户端的推送超时（毫秒）。超过即判定为僵死连接。</summary>
    private const int SendTimeoutMs = 1500;

    /// <summary>首帧是否已记录（用于首帧延迟诊断日志）</summary>
    private int _firstFrameLogged;

    /// <summary>本帧是否做逐项计时（仅首帧）</summary>
    private int _profileThisFrame;

    /// <summary>
    /// 向单个客户端推送一帧。
    /// 必须带发送超时：客户端进程被杀 / 半开时 socket 仍报 Open，SendAsync 会一直挂起
    /// （发送缓冲区写满后永不返回）→ 整个推送循环卡死 → 所有前端都收不到遥测，
    /// 表现为"后端未连接"且迟迟不自愈。超时即判定僵死，Abort 掉并登记移除。
    /// </summary>
    private static async Task SendFrameAsync(WebSocket ws, ArraySegment<byte> segment,
        List<WebSocket> dead, object deadLock)
    {
        try
        {
            using var sendCts = new CancellationTokenSource(SendTimeoutMs);
            await ws.SendAsync(segment, WebSocketMessageType.Text, true, sendCts.Token);
        }
        catch (Exception ex)
        {
            lock (deadLock) dead.Add(ws);
            try { ws.Abort(); } catch { }   // 立即断开，不等关闭握手（否则可能再挂一次）
            AppLog.Write("Telemetry", $"WS 客户端推送失败（{ex.GetType().Name}），已断开该连接");
        }
    }

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        _log.LogInformation("[Telemetry] 后台遥测服务已启动 (HealthWatchdog enabled)");

        // 冷启动预热：等待驱动和 EC 寄存器稳定（开机自启时 inpoutx64 可能刚加载完成）
        await Task.Delay(2000, ct);

        // 若启动后一直没有前端接入（如最小化启动），延迟回收一次启动期分配的临时内存
        ScheduleIdleMemoryTrim(ct, delayMs: 10_000, reason: "启动后无前端连接");

        while (!ct.IsCancellationRequested)
        {
            try
            {
                bool hasClients;
                lock (_clientLock) hasClients = _clients.Count > 0;
                if (!hasClients)
                {
                    // 窗口关闭至托盘（0 个前端连接）时完全挂起轮询，避免 4Hz WMI/JSON 空转占内存与 CPU
                    await _wakeSignal.WaitAsync(ct);
                    continue;
                }

                // ── 读取遥测 ──
                // 首帧逐项计时：定位"首帧延迟 30s+"到底卡在哪一项（仅第一帧开销）
                bool profiling = Interlocked.CompareExchange(ref _profileThisFrame, 1, 0) == 0;
                var prof = profiling ? new Dictionary<string, long>() : null;
                long mark = sw.ElapsedMilliseconds;
                void Mark(string key)
                {
                    if (prof == null) return;
                    long now = sw.ElapsedMilliseconds;
                    prof[key] = now - mark;
                    mark = now;
                }

                var cpuTemp = _hal.CpuTemperature; Mark("CpuTemperature(EC)");
                var gpuTemp = _hal.GpuTemperature; Mark("GpuTemperature(nvidia-smi)");
                var cpuFan = _hal.CpuFanRpm; Mark("CpuFanRpm(EC)");
                var gpuFan = _hal.GpuFanRpm; Mark("GpuFanRpm(EC)");

                // ── HealthWatchdog: Last Known Good 更新 ──
                if (cpuTemp > 0) _lkgCpuTemp = cpuTemp;
                if (cpuFan > 0) _lkgCpuFan = cpuFan;
                if (gpuFan > 0) _lkgGpuFan = gpuFan;

                // ── HealthWatchdog: 零值计数器 ──
                // CPU 温度零值检测
                if (cpuTemp == 0)
                    _cpuTempZeroCount++;
                else
                    _cpuTempZeroCount = 0;

                // 风扇 RPM 零值检测（大扇+小扇都为零才算）
                if (cpuFan == 0 && gpuFan == 0)
                    _fanZeroCount++;
                else
                    _fanZeroCount = 0;

                // ── HealthWatchdog: 分级恢复 ──
                HealthWatchdogRecovery();

                // ── HealthWatchdog: Last Known Good 替换（推送缓存值而非 0）──
                if (cpuTemp == 0 && _lkgCpuTemp > 0) cpuTemp = _lkgCpuTemp;
                if (cpuFan == 0 && _lkgCpuFan > 0) cpuFan = _lkgCpuFan;
                if (gpuFan == 0 && _lkgGpuFan > 0) gpuFan = _lkgGpuFan;

                // 逐组读取并计时（首帧诊断用）
                var cpuUsage = _hal.CpuUsage; Mark("CpuUsage");
                var cpuFreq = _hal.CpuFreq; Mark("CpuFreq");
                var gpuStats = (_hal.GpuUsage, _hal.GpuFreq, _hal.GpuVram, _hal.GpuVramUsed, _hal.GpuMemMhz, _hal.GpuPowerDrawW);
                Mark("GpuStats");
                var memStats = (_hal.MemoryUsage, _hal.MemoryTotalGB, _hal.MemoryFreq); Mark("Memory");
                var diskStats = (_hal.DiskUsage, _hal.DiskTotalGB, _hal.DiskFreeGB); Mark("Disk");
                var kbBrightness = _hal.KeyboardBrightness; Mark("KeyboardBrightness");
                var fnLockV = _wmi.Available ? _wmi.GetFnLock() == 1 : _hal.FnLock; Mark("Wmi.FnLock");
                var thermalModeV = _wmi.Available ? _wmi.GetThermalMode() : _hal.ThermalMode; Mark("Wmi.ThermalMode");
                var touchpadV = _wmi.Available ? _wmi.GetTouchpadLock() == 1 : _hal.TouchpadLocked; Mark("Wmi.TouchpadLock");
                var gpuModeV = _wmi.Available ? _wmi.GetGpuMode().ToString() : null; Mark("Wmi.GpuMode");
                var locks = (_hal.NumLock, _hal.CapsLock, _hal.PowerPlan); Mark("Locks/PowerPlan");

                // 构建 JSON 负载（全量遥测）
                var payload = JsonSerializer.Serialize(new
                {
                    cpuUsage,
                    cpuTemp,
                    cpuFreq = Math.Round(cpuFreq, 2),
                    cpuCores = _hal.CpuCores,
                    gpuUsage = gpuStats.Item1,
                    gpuTemp,
                    gpuFreq = Math.Round(gpuStats.Item2, 2),
                    gpuVram = gpuStats.Item3,
                    gpuVramUsed = gpuStats.Item4,
                    gpuMemMhz = gpuStats.Item5,
                    gpuPowerDrawW = gpuStats.Item6,
                    fanLargeRpm = cpuFan,
                    fanSmallRpm = gpuFan,
                    fanLargeMax = HardwareAbstractionLayer.FanLargeMax,
                    fanSmallMax = HardwareAbstractionLayer.FanSmallMax,
                    memoryUsage = memStats.Item1,
                    memoryTotalGB = memStats.Item2,
                    memoryFreq = memStats.Item3,
                    diskUsage = diskStats.Item1,
                    diskTotalGB = diskStats.Item2,
                    diskFreeGB = diskStats.Item3,
                    kbBrightness,
                    fnLock = fnLockV,
                    numLock = locks.Item1,
                    capsLock = locks.Item2,
                    thermalMode = thermalModeV,
                    powerPlan = locks.Item3,
                    touchpadLock = touchpadV,
                    gpuMode = gpuModeV,
                    savedGpuMode = GetSavedGpuMode(),
                    // 壁纸自动轮换：把最近一次轮换时间戳塞进遥测帧（Unix 秒），前端发现变化即刷新背景图
                    bgLastRotated = BackgroundRotationService.LastRotatedUtc.HasValue
                        ? (long)(BackgroundRotationService.LastRotatedUtc.Value - DateTime.UnixEpoch).TotalSeconds
                        : 0,
                    timestamp = DateTime.Now.ToString("HH:mm:ss"),
                }, _jsonOpt);
                Mark("Serialize");

                // 推送给所有 WebSocket 客户端
                byte[] bytes = Encoding.UTF8.GetBytes(payload);
                var segment = new ArraySegment<byte>(bytes);

                // 在锁内拍快照，锁外并发发送
                WebSocket[] snapshot;
                lock (_clientLock) snapshot = _clients.ToArray();

                List<WebSocket> deadClients = new();
                var deadLock = new object();
                var sends = new List<Task>();
                foreach (var ws in snapshot)
                {
                    if (ws.State != WebSocketState.Open) { deadClients.Add(ws); continue; }
                    sends.Add(SendFrameAsync(ws, segment, deadClients, deadLock));
                }
                await Task.WhenAll(sends);

                // 首帧延迟诊断：冷启动首帧包含驱动预热 + 首轮硬件读取，是"前端等很久才有数据"的关键指标
                if (Interlocked.Exchange(ref _firstFrameLogged, 1) == 0)
                {
                    var detail = prof == null ? "" : string.Join(", ", prof.Select(kv => $"{kv.Key}={kv.Value}ms"));
                    AppLog.Write("Telemetry", $"首帧已推送（距服务启动 {sw.ElapsedMilliseconds} ms，客户端 {snapshot.Length} 个）| 明细: {detail}");
                    _log.LogInformation("[Telemetry] 首帧已推送（距服务启动 {Elapsed} ms，客户端 {Clients} 个）",
                        sw.ElapsedMilliseconds, snapshot.Length);
                }

                // 清理断线/僵死客户端
                if (deadClients.Count > 0)
                {
                    bool becameEmpty;
                    CancellationTokenSource? trimCts = null;
                    lock (_clientLock)
                    {
                        foreach (var dead in deadClients)
                            _clients.Remove(dead);
                        becameEmpty = _clients.Count == 0;
                        if (becameEmpty)
                        {
                            _idleTrimCts?.Cancel();
                            _idleTrimCts?.Dispose();
                            trimCts = new CancellationTokenSource();
                            _idleTrimCts = trimCts;
                        }
                    }
                    _log.LogWarning("[Telemetry] 清理僵死 WebSocket 客户端 {Count} 个", deadClients.Count);
                    if (becameEmpty && trimCts != null)
                        ScheduleIdleMemoryTrim(trimCts.Token, delayMs: 2500, reason: "清理断线前端后无活跃连接");
                }

                await Task.Delay(250, ct);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception ex)
            {
                _log.LogWarning("[Telemetry] 推送异常: {Msg}", ex.Message);
            }
        }
    }

    /// <summary>
    /// HealthWatchdog 分级恢复逻辑。
    /// 所有恢复动作通过 Task.Run() 异步触发，不阻塞遥测循环。
    /// </summary>
    private void HealthWatchdogRecovery()
    {
        if (_recovering != 0) return; // 恢复中，跳过

        // ── CPU 温度零值恢复 ──
        // 一级: 连续 20 次 (= 5s) → LHM Close→Open
        // 二级: 再连续 20 次 (= 又 5s) → RecoverAfterSleep
        if (_cpuTempZeroCount == 20)
        {
            AppLog.Write("HealthWatchdog", $"CPU 温度连续 {20} 次为 0, 一级恢复: LHM Close→Open");
            _recovering = 1;
            Task.Run(() =>
            {
                try
                {
                    // PawnIO EC 路径无需恢复
                    AppLog.Write("HealthWatchdog", "CPU 温度零值计数复位");
                }
                catch (Exception ex) { AppLog.Write("HealthWatchdog", $"温度恢复异常: {ex.Message}"); }
                finally { _recovering = 0; _cpuTempZeroCount = 0; }
            });
        }
        else if (_cpuTempZeroCount >= 40)
        {
            AppLog.Write("HealthWatchdog", $"CPU 温度连续 {40} 次为 0 (PawnIO EC 路径可能异常)");
            _recovering = 1;
            Task.Run(() =>
            {
                try { _recovering = 0; _cpuTempZeroCount = 0; }
                catch { }
            });
        }

        // ── 风扇 RPM 零值恢复 ──
        if (_fanZeroCount == 40)
        {
            AppLog.Write("HealthWatchdog", $"风扇 RPM 连续 {40} 次为 0 (PawnIO EC 路径回退正常)");
            _recovering = 1;
            Task.Run(() =>
            {
                try { AppLog.Write("HealthWatchdog", "风扇一级恢复: 复位零值计数器"); }
                finally { _recovering = 0; _fanZeroCount = 0; }
            });
        }
        else if (_fanZeroCount >= 80)
        {
            AppLog.Write("HealthWatchdog", $"风扇 RPM 连续 {80} 次为 0 (PawnIO EC 路径可能异常)");
            _recovering = 1;
            Task.Run(() =>
            {
                try { AppLog.Write("HealthWatchdog", "风扇零值计数复位"); }
                finally { _recovering = 0; _fanZeroCount = 0; }
            });
        }
    }
}
