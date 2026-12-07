using System.Diagnostics;
using System.Text;
using NodaTime;
using Terminus.Core.Logic;
using Terminus.Core.Models;

namespace Terminus.Core.Services;

/// <summary>
/// Behavior orchestrator (T6) - manages the state machine for sleep cycle warnings and shutdowns.
/// Thread-safe, single entry point for all behavior logic.
/// </summary>
public class BehaviorOrchestrator
{
    // ── 延遲時長常數（避免散落的 magic number） ──
    /// <summary>延遲選項：30 分鐘</summary>
    public static readonly TimeSpan DelayOptionShort = TimeSpan.FromMinutes(30);
    /// <summary>延遲選項：60 分鐘</summary>
    public static readonly TimeSpan DelayOptionMedium = TimeSpan.FromMinutes(60);
    /// <summary>延遲選項：90 分鐘</summary>
    public static readonly TimeSpan DelayOptionLong = TimeSpan.FromMinutes(90);

    /// <summary>預設警告無回應寬限期：5 分鐘。可由 <see cref="WarningGracePeriod"/> 覆寫。</summary>
    public static readonly Duration DefaultWarningGracePeriod = Duration.FromMinutes(5);

    /// <summary>預設硬關機強制提醒寬限期：5 分鐘。可由 <see cref="ForceShutdownGracePeriod"/> 覆寫。</summary>
    public static readonly Duration DefaultForceShutdownGracePeriod = Duration.FromMinutes(5);

    /// <summary>警告無回應寬限期。超過後自動延遲一次或直接關機。由 App.ApplyOrchestratorSettings 設定。</summary>
    public Duration WarningGracePeriod { get; set; } = DefaultWarningGracePeriod;

    /// <summary>硬關機強制提醒寬限期。到達硬關機時間後先給用戶多久儲存資料再關機。由 App.ApplyOrchestratorSettings 設定。</summary>
    public Duration ForceShutdownGracePeriod { get; set; } = DefaultForceShutdownGracePeriod;

    private readonly CalendarDataService _calendarService;
    private readonly ShutdownService _shutdownService;
    private readonly INotificationService _notificationService;
    private readonly ICycleStateService _cycleStateService;
    private readonly ILocalizationService _localization;
    private readonly IClock _clock;
    private readonly PowerManagementService _powerManagement;
    private readonly object _lock = new();

    private BehaviorContext? _context;
    private Timer? _timer;
    private CancellationTokenSource? _cts;
    /// <summary>最近一次啟動時使用的日曆 URL，跨週期重新初始化時重複使用。</summary>
    private string? _lastCalendarUrl;

    /// <summary>
    /// Hour (0-23) that separates early-class vs non-early-class days.
    /// Any class starting before this hour is considered "early".
    /// Default is 12 (noon).
    /// </summary>
    public int EarlyClassCutoffHour { get; set; } = 12;

    /// <summary>
    /// Delay quota for early-class days.
    /// Default is 90 minutes.
    /// </summary>
    public TimeSpan EarlyClassDelayQuota { get; set; } = DelayOptionLong;

    /// <summary>睡眠時長。預設 6 小時。由 App.ApplyOrchestratorSettings 從設定載入。</summary>
    public TimeSpan SleepTime { get; set; } = TimingCalculator.DefaultSleepTime;

    /// <summary>前置緩衝。預設 15 分鐘。</summary>
    public TimeSpan PreSleepBuffer { get; set; } = TimingCalculator.DefaultPreSleepBuffer;

    /// <summary>洗漱時間。預設 30 分鐘。</summary>
    public TimeSpan WashTime { get; set; } = TimingCalculator.DefaultWashTime;

    /// <summary>早餐時間。預設 45 分鐘。</summary>
    public TimeSpan BreakfastTime { get; set; } = TimingCalculator.DefaultBreakfastTime;

    /// <summary>通勤時間。預設 1 小時 45 分鐘。</summary>
    public TimeSpan CommuteTime { get; set; } = TimingCalculator.DefaultCommuteTime;

    /// <summary>
    /// AI 通宵模式監控的進程名稱清單（逗號分隔，不含副檔名）。
    /// 由 App.ApplyOrchestratorSettings 從設定載入。
    /// </summary>
    public string AIMonitoredProcesses { get; set; } = "claude,trae,dsh,code,ollama,llama-server";

    public event EventHandler<BehaviorStateChangedEventArgs>? StateChanged;

    public BehaviorOrchestrator(
        CalendarDataService calendarService,
        ShutdownService shutdownService,
        INotificationService notificationService,
        ICycleStateService cycleStateService,
        ILocalizationService localization,
        PowerManagementService powerManagement,
        IClock? clock = null)
    {
        _calendarService = calendarService;
        _shutdownService = shutdownService;
        _notificationService = notificationService;
        _cycleStateService = cycleStateService;
        _localization = localization;
        _powerManagement = powerManagement;
        _clock = clock ?? SystemClock.Instance;
    }

    /// <summary>
    /// Starts the behavior orchestrator.
    /// </summary>
    public async Task StartAsync(string calendarUrl)
    {
        lock (_lock)
        {
            if (_cts != null)
                return; // Already started

            _cts = new CancellationTokenSource();
        }

        _lastCalendarUrl = calendarUrl;
        await InitializeContextAsync(calendarUrl);
        StartTimer();
    }

    /// <summary>
    /// Restarts the behavior orchestrator with a new calendar URL.
    /// Stops the current instance and starts fresh.
    /// </summary>
    public async Task RestartAsync(string calendarUrl)
    {
        var oldState = _context?.State ?? BehaviorState.Idle;
        await StopAsync();
        lock (_lock)
        {
            _context = null;
            _cts = new CancellationTokenSource();
        }
        _lastCalendarUrl = calendarUrl;
        await InitializeContextAsync(calendarUrl);
        StartTimer();

        BehaviorContext? ctx;
        lock (_lock)
        {
            ctx = _context;
        }

        if (ctx != null)
        {
            StateChanged?.Invoke(this, new BehaviorStateChangedEventArgs
            {
                OldState = oldState,
                NewState = ctx.State,
                CurrentCycle = ctx.CurrentCycle,
                Timing = ctx.Timing
            });
        }
    }

    /// <summary>
    /// Stops the behavior orchestrator.
    /// </summary>
    public async Task StopAsync()
    {
        Timer? timer;
        CancellationTokenSource? cts;

        lock (_lock)
        {
            timer = _timer;
            cts = _cts;
            _timer = null;
            _cts = null;
        }

        timer?.Dispose();

        if (cts != null)
        {
            cts.Cancel();
            cts.Dispose();
        }

        await _notificationService.ClearAllNotificationsAsync();
    }

    /// <summary>
    /// User pressed delay button. Accepts custom duration (default 30 min).
    /// Idle/PreWarning: 延後 Timing（PreWarningTime/WarningTime 都延後），還在原狀態。
    /// Warning: 進入 Delayed 狀態。
    /// </summary>
    public async Task<bool> OnDelayRequestedAsync(TimeSpan? duration = null)
    {
        BehaviorContext? ctx;
        lock (_lock)
        {
            ctx = _context;
        }

        if (ctx == null)
            return false;

        // 只有 Idle/PreWarning/Warning 狀態可以延後，其他狀態直接拒絕（不扣額度、不計次數）
        if (ctx.State != BehaviorState.Idle && ctx.State != BehaviorState.PreWarning && ctx.State != BehaviorState.Warning)
            return false;

        var delayAmount = duration ?? ctx.DelayIncrement;
        var now = _clock.GetCurrentInstant().InZone(DateTimeZoneProviders.Tzdb["Asia/Hong_Kong"]);

        // Check quota for early-class days
        if (!ctx.Timing.IsUnlimitedManualDelay)
        {
            if (ctx.CurrentCycle.QuotaRemaining < delayAmount)
            {
                await _notificationService.ShowWarningAsync(new WarningNotificationArgs
                {
                    Title = _localization.Get("Warning_QuotaExceededTitle"),
                    Message = _localization.Get("Warning_QuotaExceededBody",
                        ctx.CurrentCycle.QuotaRemaining.TotalMinutes, delayAmount.TotalMinutes),
                    QuotaRemaining = ctx.CurrentCycle.QuotaRemaining,
                    IsUnlimitedDelay = false,
                    ShowDelayButton = true,
                    ShowShutdownButton = true,
                    ShowAIModeButton = true
                });
                return false;
            }

            ctx.CurrentCycle.QuotaRemaining -= delayAmount;
        }

        ctx.CurrentCycle.DelayCount++;

        // Idle/PreWarning: 延後 Timing，還在原狀態
        if (ctx.State == BehaviorState.Idle || ctx.State == BehaviorState.PreWarning)
        {
            ctx.PreWarningDelayMinutes += (int)delayAmount.TotalMinutes;

            // 延後 Timing：PreWarningTime 和 WarningTime 都延後
            ctx.Timing = ShiftTiming(ctx.Timing, (int)delayAmount.TotalMinutes);

            // 存起來（重啟還原）
            _cycleStateService.SaveCycleState(ctx, "prewarning_delay", (int)delayAmount.TotalMinutes,
                $"延後 PreWarning/Warning {delayAmount.TotalMinutes} 分鐘");

            LoggerService.Info($"Orchestrator: Idle/PreWarning 延後 {delayAmount.TotalMinutes} 分鐘，PreWarningTime → {ctx.Timing.PreWarningTime}, WarningTime → {ctx.Timing.WarningTime}");

            // 觸發 StateChanged 通知 UI 更新（Timing 變了）
            StateChanged?.Invoke(this, new BehaviorStateChangedEventArgs
            {
                OldState = ctx.State,
                NewState = ctx.State,
                CurrentCycle = ctx.CurrentCycle,
                Timing = ctx.Timing
            });

            await _notificationService.ShowDelayConfirmationAsync(
                delayAmount,
                ctx.CurrentCycle.QuotaRemaining,
                ctx.Timing.IsUnlimitedManualDelay);
            return true;
        }

        // Warning: 進入 Delayed 狀態
        if (ctx.State != BehaviorState.Warning)
            return false;

        ctx.NextActionTime = now.Plus(Duration.FromTimeSpan(delayAmount));

        lock (_lock)
        {
            ChangeState(ctx, BehaviorState.Delayed);
        }

        var delayedTo = ctx.NextActionTime?.ToDateTimeUnspecified().ToString("yyyy-MM-dd HH:mm");
        _cycleStateService.SaveCycleState(ctx, "manual", (int)delayAmount.TotalMinutes, delayedTo);

        await _notificationService.ShowDelayConfirmationAsync(
            delayAmount,
            ctx.CurrentCycle.QuotaRemaining,
            ctx.Timing.IsUnlimitedManualDelay);
        return true;
    }

    /// <summary>
    /// 複製 ScheduleTiming 並將 PreWarningTime/WarningTime 延後指定分鐘數。
    /// （ScheduleTiming 是 class 且屬性為 init-only，無法用 with 語法）
    /// </summary>
    private static ScheduleTiming ShiftTiming(ScheduleTiming t, int delayMinutes)
    {
        var period = Period.FromMinutes(delayMinutes);
        return new ScheduleTiming
        {
            Classification = t.Classification,
            PreWarningTime = t.PreWarningTime.Plus(period),
            WarningTime = t.WarningTime.Plus(period),
            HardShutdownTime = t.HardShutdownTime,
            FirstClassTime = t.FirstClassTime,
            TotalQuota = t.TotalQuota,
            IsUnlimitedManualDelay = t.IsUnlimitedManualDelay,
            MinimumWarningInsuranceApplied = t.MinimumWarningInsuranceApplied,
            OriginalWarningTime = t.OriginalWarningTime,
            IsHoliday = t.IsHoliday
        };
    }

    /// <summary>
    /// User pressed shutdown now button.
    /// </summary>
    public async Task OnShutdownNowRequestedAsync()
    {
        BehaviorContext? ctx;
        lock (_lock)
        {
            ctx = _context;
        }

        if (ctx == null)
            return;

        // 先執行關機，成功後才切換狀態，避免被安全檢查阻止時狀態卡在「關機中」
        var result = await _shutdownService.InitiateShutdownAsync(
            "User requested shutdown", _cts?.Token ?? default, userInitiated: true);

        if (result.Success)
        {
            lock (_lock)
            {
                ChangeState(ctx, BehaviorState.ShuttingDown);
            }
        }
        else
        {
            LoggerService.Warn($"Orchestrator: 使用者要求關機被阻止: {result.Message}");
        }
    }

    /// <summary>
    /// 取得目前正在執行的 AI 監控進程名稱清單（去重）。
    /// 名稱比對會忽略空白/連字號/底線並支援前綴（例如設定 trae 可命中 Trae CN）；
    /// 若名稱掃描沒結果，再以命令列掃描找出以 node/python 執行的 AI CLI。
    /// </summary>
    public IReadOnlyList<string> GetRunningAIProcessNames()
    {
        var monitored = ParseMonitoredProcessNames();

        if (monitored.Count == 0)
            return Array.Empty<string>();

        var running = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            foreach (var proc in Process.GetProcesses())
            {
                try
                {
                    var name = proc.ProcessName;
                    if (MatchesMonitoredProcessName(name, monitored))
                        running.Add(name);
                }
                catch { /* 忽略無法存取的進程 */ }
                finally
                {
                    try { proc.Dispose(); } catch { }
                }
            }
        }
        catch (Exception ex)
        {
            LoggerService.Warn($"Orchestrator: 列舉 AI 進程失敗: {ex.Message}");
        }

        if (running.Count == 0)
        {
            foreach (var name in GetAiCliProcessNamesFromCommandLine())
                running.Add(name);
        }

        return running.ToList();
    }

    /// <summary>解析設定中的監控進程清單（正規化、去重）。</summary>
    private HashSet<string> ParseMonitoredProcessNames() =>
        AIMonitoredProcesses
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(NormalizeProcessName)
            .Where(n => n.Length > 0)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// 進程名稱是否符合監控清單：正規化後完全相符，或以監控名稱為前綴。
    /// 前綴比對是為了命中地區/版本後綴（Trae → Trae CN、Code → Code - Insiders）。
    /// </summary>
    internal static bool MatchesMonitoredProcessName(string processName, IReadOnlyCollection<string> monitoredNames)
    {
        var normalized = NormalizeProcessName(processName);
        if (normalized.Length == 0)
            return false;

        foreach (var monitored in monitoredNames)
        {
            if (monitored.Length == 0)
                continue;
            if (normalized.Equals(monitored, StringComparison.OrdinalIgnoreCase))
                return true;
            if (normalized.StartsWith(monitored, StringComparison.OrdinalIgnoreCase))
                return true;
        }

        return false;
    }

    /// <summary>移除空白、連字號、底線、點，並轉小寫（Trae CN → traecn）。</summary>
    private static string NormalizeProcessName(string name)
    {
        if (string.IsNullOrEmpty(name))
            return string.Empty;

        var sb = new StringBuilder(name.Length);
        foreach (var ch in name)
        {
            if (char.IsLetterOrDigit(ch))
                sb.Append(char.ToLowerInvariant(ch));
        }
        return sb.ToString();
    }

    // ── 命令列掃描（AI CLI：Claude Code / Codex / Aider 等常以 node 執行）──
    private static readonly string[] AiCliCommandLineMarkers =
    {
        "anthropic", "claude", "codex", "aider", "gemini-cli", "ollama run",
        "llama-server", "lmstudio", "gpt4all", "qwen", "deepseek"
    };

    /// <summary>僅檢查這些直譯器進程的命令列，避免對全部進程做 WMI 查詢。</summary>
    private static readonly string[] ScriptHostProcessNames = { "node", "python", "python3", "pythonw", "bun", "deno", "pwsh", "powershell" };

    private static readonly TimeSpan CliScanCacheTtl = TimeSpan.FromSeconds(20);
    private List<string> _cliScanCache = new();
    private DateTime _cliScanAt = DateTime.MinValue;
    private readonly object _cliScanLock = new();

    /// <summary>
    /// 以 WMI 讀取腳本宿主進程的命令列，找出 AI CLI（結果快取 20 秒）。
    /// </summary>
    private IReadOnlyList<string> GetAiCliProcessNamesFromCommandLine()
    {
        lock (_cliScanLock)
        {
            if (DateTime.UtcNow - _cliScanAt < CliScanCacheTtl)
                return _cliScanCache;
        }

        var found = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            using var searcher = new System.Management.ManagementObjectSearcher(
                "SELECT Name, CommandLine FROM Win32_Process");
            foreach (System.Management.ManagementObject mo in searcher.Get())
            {
                using (mo)
                {
                    var exeName = (mo["Name"] as string) ?? string.Empty;
                    var baseName = exeName.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
                        ? exeName[..^4]
                        : exeName;

                    if (!ScriptHostProcessNames.Contains(baseName, StringComparer.OrdinalIgnoreCase))
                        continue;

                    var cmd = mo["CommandLine"] as string;
                    if (string.IsNullOrEmpty(cmd))
                        continue;

                    var lower = cmd.ToLowerInvariant();
                    foreach (var marker in AiCliCommandLineMarkers)
                    {
                        if (lower.Contains(marker, StringComparison.Ordinal))
                        {
                            found.Add($"{baseName} ({marker})");
                            break;
                        }
                    }
                }
            }
        }
        catch (Exception ex)
        {
            LoggerService.Warn($"Orchestrator: 命令列掃描 AI CLI 失敗: {ex.Message}");
        }

        var result = found.ToList();
        lock (_cliScanLock)
        {
            _cliScanCache = result;
            _cliScanAt = DateTime.UtcNow;
        }

        if (result.Count > 0)
            LoggerService.Info($"Orchestrator: 命令列掃描偵測到 AI CLI: {string.Join(", ", result)}");

        return result;
    }

    /// <summary>是否有任何受監控的 AI 進程正在執行。</summary>
    public bool HasRunningAIProcesses() => GetRunningAIProcessNames().Count > 0;

    /// <summary>
    /// 進入 AI 通宵模式（以「偵測到正在執行的 AI 進程」為由）。
    /// 防止系統睡眠、顯示通知、狀態切換為 AIMode，由計時器輪詢進程退出。
    /// </summary>
    public async Task EnterAIModeForRunningProcessesAsync()
    {
        BehaviorContext? ctx;
        lock (_lock)
        {
            ctx = _context;
        }
        if (ctx == null || ctx.IsAIModeActive)
            return;

        var running = GetRunningAIProcessNames();
        if (running.Count == 0)
            return;

        var desc = $"AI 進程執行中：{string.Join(", ", running)}";
        LoggerService.Info($"Orchestrator: 偵測到 AI 進程，進入 AI 通宵模式: {desc}");

        ctx.IsAIModeActive = true;
        ctx.IsAIModeProcessDetection = true;
        ctx.AITaskDescription = desc;
        _powerManagement.PreventSleep();

        lock (_lock)
        {
            ChangeState(ctx, BehaviorState.AIMode);
        }

        await _notificationService.ShowAIModeStartedAsync(desc);
    }

    /// <summary>
    /// User pressed AI overnight mode button. Starts the external process and
    /// transitions to AIMode state. When the process exits, OnAIModeCompletedAsync
    /// is invoked automatically (success = exit code 0).
    /// </summary>
    public async Task OnAIModeRequestedAsync(string commandLine, string workingDirectory, string description)
    {
        BehaviorContext? ctx;
        lock (_lock)
        {
            ctx = _context;
        }

        if (ctx == null)
            return;

        ctx.IsAIModeActive = true;
        ctx.IsAIModeProcessDetection = false;
        ctx.AITaskDescription = description;
        _powerManagement.PreventSleep();

        lock (_lock)
        {
            ChangeState(ctx, BehaviorState.AIMode);
        }

        await _notificationService.ShowAIModeStartedAsync(description);

        // Fire-and-forget process monitoring; completion callback handles state transition
        _ = MonitorAIProcessAsync(commandLine, workingDirectory, description);
    }

    /// <summary>
    /// Monitor the external process. On exit, invokes OnAIModeCompletedAsync.
    /// On failure to start, immediately completes with success=false (no shutdown).
    /// </summary>
    private async Task MonitorAIProcessAsync(string commandLine, string workingDirectory, string description)
    {
        try
        {
            var (fileName, args) = ParseCommandLine(commandLine);
            var psi = new ProcessStartInfo
            {
                FileName = fileName,
                UseShellExecute = false,
                RedirectStandardError = true,
                CreateNoWindow = false
            };
            if (!string.IsNullOrWhiteSpace(workingDirectory) && Directory.Exists(workingDirectory))
                psi.WorkingDirectory = workingDirectory;
            foreach (var arg in SplitArguments(args))
                psi.ArgumentList.Add(arg);

            using var proc = Process.Start(psi);
            if (proc == null)
            {
                LoggerService.Error($"AIMode: 無法啟動進程: {commandLine}");
                await OnAIModeCompletedAsync(false);
                return;
            }

            // Read stderr for diagnostic on failure
            var stderrBuilder = new StringBuilder();
            proc.ErrorDataReceived += (s, e) =>
            {
                if (e.Data != null)
                    stderrBuilder.AppendLine(e.Data);
            };
            proc.BeginErrorReadLine();

            await proc.WaitForExitAsync();

            var success = proc.ExitCode == 0;
            if (!success)
                LoggerService.Warn($"AIMode: 進程退出碼 {proc.ExitCode} ({description})\nStderr:\n{stderrBuilder}");

            await OnAIModeCompletedAsync(success);
        }
        catch (Exception ex)
        {
            LoggerService.Error($"AIMode: 啟動進程失敗 ({commandLine})", ex);
            await OnAIModeCompletedAsync(false);
        }
    }

    /// <summary>
    /// Split a command line into (fileName, arguments). Handles quoted first token.
    /// </summary>
    private static (string fileName, string args) ParseCommandLine(string commandLine)
    {
        var trimmed = commandLine.Trim();
        if (trimmed.Length == 0)
            return (string.Empty, string.Empty);

        if (trimmed[0] == '"' || trimmed[0] == '\'')
        {
            var quote = trimmed[0];
            var end = trimmed.IndexOf(quote, 1);
            if (end > 0)
                return (trimmed.Substring(1, end - 1), trimmed.Substring(end + 1).TrimStart());
        }

        var spaceIdx = trimmed.IndexOf(' ');
        if (spaceIdx < 0)
            return (trimmed, string.Empty);
        return (trimmed.Substring(0, spaceIdx), trimmed.Substring(spaceIdx + 1).TrimStart());
    }

    /// <summary>
    /// Split arguments string respecting double-quotes (Windows-style).
    /// Returns only the arguments portion (fileName already excluded).
    /// </summary>
    private static IEnumerable<string> SplitArguments(string args)
    {
        if (string.IsNullOrWhiteSpace(args))
            yield break;

        var sb = new StringBuilder();
        var inQuote = false;
        foreach (var ch in args)
        {
            if (ch == '"')
            {
                inQuote = !inQuote;
                continue;
            }
            if (char.IsWhiteSpace(ch) && !inQuote)
            {
                if (sb.Length > 0)
                {
                    yield return sb.ToString();
                    sb.Clear();
                }
                continue;
            }
            sb.Append(ch);
        }
        if (sb.Length > 0)
            yield return sb.ToString();
    }

    /// <summary>
    /// AI mode completed callback. success=true → proceed to shutdown.
    /// success=false → return to Idle (let user inspect error).
    /// </summary>
    public async Task OnAIModeCompletedAsync(bool success)
    {
        BehaviorContext? ctx;
        lock (_lock)
        {
            ctx = _context;
        }

        if (ctx == null || !ctx.IsAIModeActive)
            return;

        await _notificationService.ShowAIModeCompletedAsync(
            ctx.AITaskDescription ?? "Unknown task",
            success);

        ctx.IsAIModeActive = false;
        ctx.IsAIModeProcessDetection = false;
        ctx.AITaskDescription = null;
        _powerManagement.AllowSleep();

        if (success)
        {
            // Proceed to shutdown
            lock (_lock)
            {
                ChangeState(ctx, BehaviorState.ShuttingDown);
            }

            await _shutdownService.InitiateShutdownAsync("AI mode completed", _cts?.Token ?? default);
        }
        else
        {
            // Failed: return to Idle so user can inspect the error
            lock (_lock)
            {
                ChangeState(ctx, BehaviorState.Idle);
            }
        }
    }

    private async Task InitializeContextAsync(string calendarUrl)
    {
        var now = _clock.GetCurrentInstant();
        var cycle = SleepCycleCalculator.GetCurrentCycle(now);
        _cycleStateService.TryRestoreCycleState(cycle);

        var safeUrl = calendarUrl ?? string.Empty;
        LoggerService.Info($"Orchestrator: InitializeContextAsync 開始, URL={safeUrl.Substring(0, Math.Min(50, safeUrl.Length))}...");

        // Fetch schedule data — fast path: only today+tomorrow for timing calculation
        var (events, status, cacheAge) = await _calendarService.GetScheduleAsync(safeUrl, daysAhead: 1);
        var hasData = status != CacheStatus.Default;

        LoggerService.Info($"Orchestrator: 日曆數據(快速), 事件數={events.Count}, hasData={hasData}, status={status}");

        // Fetch Hong Kong public holidays (cached, low overhead)
        List<PublicHoliday>? holidays = null;
        try
        {
            var (holidayList, holidayStatus, _) = await _calendarService.GetHolidaysAsync("tc");
            if (holidayStatus != CacheStatus.Default && holidayList.Count > 0)
            {
                holidays = holidayList;
                LoggerService.Info($"Orchestrator: 假期數據抓取成功, 假期數={holidays.Count}, status={holidayStatus}");
            }
            else
            {
                LoggerService.Info($"Orchestrator: 假期數據為空或抓取失敗, status={holidayStatus}");
            }
        }
        catch (Exception ex)
        {
            LoggerService.Warn($"Orchestrator: 假期數據抓取失敗: {ex.Message}");
        }

        // Classify day (using configurable cutoff hour, with holidays)
        var cutoffHour = EarlyClassCutoffHour;
        var isHoliday = ScheduleClassifier.IsHoliday(cycle.TargetDate, holidays);
        var classification = ScheduleClassifier.ClassifyDay(cycle.TargetDate, events, hasData, cutoffHour, holidays);
        var firstClassTime = ScheduleClassifier.GetFirstClassTime(cycle.TargetDate, events, cutoffHour);

        LoggerService.Info($"Orchestrator: 日期分類={classification}, 首節課時間={(firstClassTime.HasValue ? firstClassTime.Value.ToString("HH:mm", null) : "無")}, 早課截止={cutoffHour}:00, 是否假期={isHoliday}");

        // Calculate timing (using configurable delay quota and buffer times, with holiday flag)
        var timing = TimingCalculator.CalculateTiming(
            classification, firstClassTime,
            sleepTime: SleepTime,
            preSleepBuffer: PreSleepBuffer,
            washTime: WashTime,
            breakfastTime: BreakfastTime,
            commuteTime: CommuteTime,
            earlyClassQuota: EarlyClassDelayQuota,
            isHoliday: isHoliday);

        LoggerService.Info($"Orchestrator: 預警={timing.PreWarningTime}, 警告={timing.WarningTime}, 硬關機={timing.HardShutdownTime}, 假期={timing.IsHoliday}");

        var context = new BehaviorContext
        {
            CurrentCycle = cycle,
            Timing = timing,
            State = BehaviorState.Idle,
            NextActionTime = null,
            Events = events,
            Holidays = holidays
        };

        // Safety check: if we're already past the hard shutdown time for this cycle,
        // mark as Disabled to prevent accidental shutdown when starting the app
        // during daytime or late morning
        var hkNow = now.InZone(DateTimeZoneProviders.Tzdb["Asia/Hong_Kong"]);
        if (IsTimeReached(hkNow.TimeOfDay, timing.HardShutdownTime))
        {
            context.State = BehaviorState.Disabled;
            LoggerService.Info("Orchestrator: 當前時間已過硬關機時間, 狀態=Disabled");
        }

        lock (_lock)
        {
            _context = context;
        }

        // 還原上次存檔的狀態和下次動作時間（重啟不丟失延遲狀態）
        if (context.State != BehaviorState.Disabled)
        {
            _cycleStateService.RestoreContextState(context, hkNow);

            // 如果還原了 PreWarningDelayMinutes，需要重新延後 Timing
            if (context.PreWarningDelayMinutes > 0)
            {
                context.Timing = ShiftTiming(context.Timing, context.PreWarningDelayMinutes);
                LoggerService.Info($"Orchestrator: 還原 PreWarning 延後 {context.PreWarningDelayMinutes} 分鐘，PreWarningTime → {context.Timing.PreWarningTime}, WarningTime → {context.Timing.WarningTime}");
            }
        }

        // 若還原後仍為 Idle，但目前時間已過預警或警告時間，直接跳到對應狀態，
        // 避免儀表板顯示「下次預警 --」且狀態卡在 Idle
        if (context.State == BehaviorState.Idle)
        {
            if (IsTimeReached(hkNow.TimeOfDay, timing.WarningTime))
            {
                context.State = BehaviorState.Warning;
                context.NextActionTime = hkNow;

                // 啟動時已過警告時間：按已過去的時間扣除配額
                // （早課日才有配額限制，非早課日無限延遲不扣除）
                if (!timing.IsUnlimitedManualDelay)
                {
                    var warningInstant = hkNow.Date.At(timing.WarningTime).InZoneLeniently(DateTimeZoneProviders.Tzdb["Asia/Hong_Kong"]).ToInstant();
                    var elapsed = hkNow.ToInstant() - warningInstant;
                    if (elapsed > Duration.Zero)
                    {
                        var delayIncrement = context.DelayIncrement;
                        var usedIncrements = (int)Math.Floor(elapsed.TotalMinutes / delayIncrement.TotalMinutes);
                        if (usedIncrements > 0)
                        {
                            var deducted = TimeSpan.FromMinutes(usedIncrements * delayIncrement.TotalMinutes);
                            context.CurrentCycle.QuotaRemaining = TimeSpan.FromMinutes(
                                Math.Max(0, context.CurrentCycle.QuotaRemaining.TotalMinutes - deducted.TotalMinutes));
                            LoggerService.Info($"Orchestrator: 啟動時已過警告 {elapsed.TotalMinutes:F0} 分鐘, " +
                                $"扣除 {usedIncrements} 個延遲增量 ({deducted.TotalMinutes:F0} 分鐘), " +
                                $"剩餘配額={context.CurrentCycle.QuotaRemaining.TotalMinutes:F0} 分鐘");
                        }
                    }
                }

                LoggerService.Info($"Orchestrator: 啟動時已過警告時間, 狀態=Warning, NextActionTime={hkNow:HH:mm}");
            }
            else if (IsTimeReached(hkNow.TimeOfDay, timing.PreWarningTime))
            {
                context.State = BehaviorState.PreWarning;
                context.NextActionTime = hkNow;
                LoggerService.Info($"Orchestrator: 啟動時已過預警時間, 狀態=PreWarning, NextActionTime={hkNow:HH:mm}");
            }
        }

        LoggerService.Info($"Orchestrator: 初始化完成, 狀態={context.State}");

        // 通知 UI 狀態已就緒（讓儀表板立即更新，不必等 10 秒定時器）
        StateChanged?.Invoke(this, new BehaviorStateChangedEventArgs
        {
            OldState = BehaviorState.Idle,
            NewState = context.State,
            CurrentCycle = context.CurrentCycle,
            Timing = context.Timing
        });

        // 背景抓取完整日曆（供月曆頁與7天預覽使用），不阻塞啟動
        _ = Task.Run(async () =>
        {
            try
            {
                var (fullEvents, fullStatus, _) = await _calendarService.GetScheduleAsync(safeUrl);
                if (fullEvents.Count > 0)
                {
                    BehaviorContext? ctxToNotify = null;
                    lock (_lock)
                    {
                        if (_context != null)
                        {
                            _context.Events = fullEvents;
                            ctxToNotify = _context;
                        }
                    }
                    LoggerService.Info($"Orchestrator: 背景完整日曆抓取完成, 事件數={fullEvents.Count}");

                    // 觸發 UI 更新（7 天預覽需使用完整事件列表）
                    if (ctxToNotify != null)
                    {
                        StateChanged?.Invoke(this, new BehaviorStateChangedEventArgs
                        {
                            OldState = ctxToNotify.State,
                            NewState = ctxToNotify.State,
                            CurrentCycle = ctxToNotify.CurrentCycle,
                            Timing = ctxToNotify.Timing
                        });
                    }
                }
            }
            catch (Exception ex)
            {
                LoggerService.Warn($"Orchestrator: 背景完整日曆抓取失敗: {ex.Message}");
            }
        });
    }

    private void StartTimer()
    {
        lock (_lock)
        {
            _timer = new Timer(async _ => await OnTimerTickAsync(), null, TimeSpan.Zero, TimeSpan.FromSeconds(3));
        }
    }

    private async Task OnTimerTickAsync()
    {
        BehaviorContext? ctx;
        lock (_lock)
        {
            ctx = _context;
        }

        if (ctx == null)
            return;

        try
        {
            var now = _clock.GetCurrentInstant().InZone(DateTimeZoneProviders.Tzdb["Asia/Hong_Kong"]);
            var currentTime = now.TimeOfDay;

            // Check for cycle transition (12:00 boundary)
            var currentCycle = SleepCycleCalculator.GetCurrentCycle(now);
            if (!SleepCycleCalculator.IsSameCycle(ctx.CurrentCycle.CycleId, currentCycle.CycleId))
            {
                // New cycle started - reinitialize
                // But don't interrupt if shutdown is in progress
                if (ctx.State != BehaviorState.ShuttingDown && ctx.State != BehaviorState.AIMode)
                {
                    await InitializeContextAsync(_lastCalendarUrl ?? string.Empty);
                    return;
                }
            }

            // State machine
            switch (ctx.State)
            {
                case BehaviorState.Idle:
                    await HandleIdleStateAsync(ctx, currentTime);
                    break;

                case BehaviorState.PreWarning:
                    await HandlePreWarningStateAsync(ctx, currentTime);
                    break;

                case BehaviorState.Warning:
                    await HandleWarningStateAsync(ctx, currentTime, now);
                    break;

                case BehaviorState.Delayed:
                    await HandleDelayedStateAsync(ctx, now);
                    break;

                case BehaviorState.AutoDelaying:
                    await HandleAutoDelayingStateAsync(ctx, now);
                    break;

                case BehaviorState.AIMode:
                    // 偵測模式：輪詢受監控 AI 進程是否全部退出
                    if (ctx.IsAIModeProcessDetection && !HasRunningAIProcesses())
                    {
                        LoggerService.Info("Orchestrator: AI 進程已全部退出，準備關機");
                        await OnAIModeCompletedAsync(true);
                    }
                    break;

                case BehaviorState.ForceShutdown:
                    await HandleForceShutdownStateAsync(ctx, now);
                    break;

                case BehaviorState.ShuttingDown:
                    // Waiting for shutdown
                    break;

                case BehaviorState.Disabled:
                    // Do nothing
                    break;
            }
        }
        catch (Exception ex)
        {
            LoggerService.Error($"Orchestrator: OnTimerTickAsync 例外, State={ctx.State}", ex);
        }
    }

    private async Task HandleIdleStateAsync(BehaviorContext ctx, LocalTime currentTime)
    {
        // Check if we've reached pre-warning time
        if (IsTimeReached(currentTime, ctx.Timing.PreWarningTime))
        {
            lock (_lock)
            {
                ChangeState(ctx, BehaviorState.PreWarning);
            }

            var timeUntil = CalculateTimeUntil(currentTime, ctx.Timing.WarningTime);
            var firstClassInfo = ctx.Timing.FirstClassTime.HasValue
                ? _localization.Get("Warning_TomorrowEarlyClassFormat", ctx.Timing.FirstClassTime.Value.ToString("HH:mm", null))
                : _localization.Get("Warning_NoEarlyClass");

            await _notificationService.ShowPreWarningAsync(timeUntil, firstClassInfo);
        }
    }

    private async Task HandlePreWarningStateAsync(BehaviorContext ctx, LocalTime currentTime)
    {
        // Check if we've reached main warning time
        if (IsTimeReached(currentTime, ctx.Timing.WarningTime))
        {
            lock (_lock)
            {
                ChangeState(ctx, BehaviorState.Warning);
            }

            // 設定 NextActionTime 為目前時間，啟動 5 分鐘無回應自動延遲倒數
            // 新一輪警告開始，重置自動延遲使用記錄
            var now = _clock.GetCurrentInstant().InZone(DateTimeZoneProviders.Tzdb["Asia/Hong_Kong"]);
            ctx.NextActionTime = now;
            ctx.AutoDelayUsed = false;

            await _notificationService.ShowWarningAsync(new WarningNotificationArgs
            {
                Title = _localization.Get("Notification_WarningTitle"),
                Message = GetWarningMessage(ctx),
                QuotaRemaining = ctx.CurrentCycle.QuotaRemaining,
                IsUnlimitedDelay = ctx.Timing.IsUnlimitedManualDelay,
                ShowDelayButton = true,
                ShowShutdownButton = true,
                ShowAIModeButton = true
            });
        }
    }

    /// <summary>
    /// 自動關機前檢查：若有受監控的 AI 進程正在執行，改為進入 AI 通宵模式。
    /// 回傳 true 表示已進入 AI 模式，呼叫端不應繼續關機。
    /// </summary>
    private async Task<bool> TryEnterAIModeIfProcessesRunningAsync()
    {
        if (!HasRunningAIProcesses())
            return false;

        await EnterAIModeForRunningProcessesAsync();
        return true;
    }

    private async Task HandleWarningStateAsync(BehaviorContext ctx, LocalTime currentTime, ZonedDateTime now)
    {
        // 無回應寬限期（5 分鐘）
        var warningDuration = now - (ctx.NextActionTime ?? now);

        if (warningDuration > WarningGracePeriod)
        {
            // 已用過一次自動延遲，仍無回應 → 直接關機
            if (ctx.AutoDelayUsed)
            {
                // 若有 AI 進程在跑，改為進入 AI 通宵模式
                if (await TryEnterAIModeIfProcessesRunningAsync()) return;

                lock (_lock)
                {
                    ChangeState(ctx, BehaviorState.ShuttingDown);
                }

                await _shutdownService.InitiateShutdownAsync("No response after auto-delay", _cts?.Token ?? default);
                return;
            }

            // 首次無回應：自動延遲一次
            // 早課日配額不足時直接關機，不延遲
            if (!ctx.Timing.IsUnlimitedManualDelay && ctx.CurrentCycle.QuotaRemaining < ctx.DelayIncrement)
            {
                // 若有 AI 進程在跑，改為進入 AI 通宵模式
                if (await TryEnterAIModeIfProcessesRunningAsync()) return;

                lock (_lock)
                {
                    ChangeState(ctx, BehaviorState.ShuttingDown);
                }

                await _shutdownService.InitiateShutdownAsync("Quota exhausted, no response", _cts?.Token ?? default);
                return;
            }

            ctx.AutoDelayUsed = true;
            ctx.CurrentCycle.AutoDelayCount++;
            ctx.NextActionTime = now.Plus(Duration.FromTimeSpan(ctx.DelayIncrement));

            if (!ctx.Timing.IsUnlimitedManualDelay)
            {
                ctx.CurrentCycle.QuotaRemaining -= ctx.DelayIncrement;
            }

            lock (_lock)
            {
                ChangeState(ctx, BehaviorState.AutoDelaying);
            }
            var autoDelayedTo = ctx.NextActionTime?.ToDateTimeUnspecified().ToString("yyyy-MM-dd HH:mm");
            _cycleStateService.SaveCycleState(ctx, "auto", (int)ctx.DelayIncrement.TotalMinutes, autoDelayedTo);

            // 顯示延遲確認通知，同時關閉舊的警告對話框（ShowSingleton 機制）
            await _notificationService.ShowDelayConfirmationAsync(
                ctx.DelayIncrement,
                ctx.CurrentCycle.QuotaRemaining,
                ctx.Timing.IsUnlimitedManualDelay);
            return;
        }

        // Check if hard shutdown time reached → 進入強制關機提醒（給 5 分鐘儲存資料）
        if (IsTimeReached(currentTime, ctx.Timing.HardShutdownTime))
        {
            await EnterForceShutdownAsync(ctx, now);
        }
    }

    /// <summary>
    /// 進入強制關機提醒狀態：彈出不可關閉的提醒，5 分鐘後真正關機。
    /// </summary>
    private async Task EnterForceShutdownAsync(BehaviorContext ctx, ZonedDateTime now)
    {
        lock (_lock)
        {
            // 冪等：已處於 ForceShutdown 狀態時不再重複彈窗（警告/延後兩條路徑可能競爭進入）
            if (ctx.State == BehaviorState.ForceShutdown) return;
            ChangeState(ctx, BehaviorState.ForceShutdown);
        }

        ctx.NextActionTime = now.Plus(ForceShutdownGracePeriod);

        await _notificationService.ShowShutdownImminentAsync(ForceShutdownGracePeriod.ToTimeSpan());
    }

    /// <summary>
    /// 強制關機提醒狀態：5 分鐘倒數結束後真正關機。
    /// </summary>
    private async Task HandleForceShutdownStateAsync(BehaviorContext ctx, ZonedDateTime now)
    {
        if (ctx.NextActionTime.HasValue && now.ToInstant() >= ctx.NextActionTime.Value.ToInstant())
        {
            // 若有 AI 進程在跑，改為進入 AI 通宵模式（不強制關機）
            if (await TryEnterAIModeIfProcessesRunningAsync()) return;

            lock (_lock)
            {
                ChangeState(ctx, BehaviorState.ShuttingDown);
            }

            await _shutdownService.InitiateShutdownAsync("Force shutdown after grace period", _cts?.Token ?? default);
        }
    }

    private async Task HandleDelayedStateAsync(BehaviorContext ctx, ZonedDateTime now)
    {
        // Check if delay period expired
        if (ctx.NextActionTime.HasValue && now.ToInstant() >= ctx.NextActionTime.Value.ToInstant())
        {
            lock (_lock)
            {
                ChangeState(ctx, BehaviorState.Warning);
            }

            // 手動延遲到期回到 Warning：用戶曾主動操作，重置自動延遲機會
            ctx.NextActionTime = now;
            ctx.AutoDelayUsed = false;

            await _notificationService.ShowWarningAsync(new WarningNotificationArgs
            {
                Title = _localization.Get("Notification_WarningTitle"),
                Message = GetWarningMessage(ctx),
                QuotaRemaining = ctx.CurrentCycle.QuotaRemaining,
                IsUnlimitedDelay = ctx.Timing.IsUnlimitedManualDelay,
                ShowDelayButton = ctx.Timing.IsUnlimitedManualDelay || ctx.CurrentCycle.QuotaRemaining >= ctx.DelayIncrement,
                ShowShutdownButton = true,
                ShowAIModeButton = true
            });
        }
    }

    private async Task HandleAutoDelayingStateAsync(BehaviorContext ctx, ZonedDateTime now)
    {
        // Check if auto-delay period expired
        if (ctx.NextActionTime.HasValue && now.ToInstant() >= ctx.NextActionTime.Value.ToInstant())
        {
            // Check if we've reached hard shutdown time → 進入強制關機提醒
            if (IsTimeReached(now.TimeOfDay, ctx.Timing.HardShutdownTime))
            {
                await EnterForceShutdownAsync(ctx, now);
                return;
            }

            // Otherwise return to warning state
            lock (_lock)
            {
                ChangeState(ctx, BehaviorState.Warning);
            }

            // 自動延遲到期回到 Warning：AutoDelayUsed 保持 true，
            // 若再無回應（5 分鐘）就直接關機，不再給第二次自動延遲
            ctx.NextActionTime = now;

            await _notificationService.ShowWarningAsync(new WarningNotificationArgs
            {
                Title = _localization.Get("Notification_WarningTitle"),
                Message = GetWarningMessage(ctx),
                QuotaRemaining = ctx.CurrentCycle.QuotaRemaining,
                IsUnlimitedDelay = ctx.Timing.IsUnlimitedManualDelay,
                ShowDelayButton = ctx.Timing.IsUnlimitedManualDelay || ctx.CurrentCycle.QuotaRemaining >= ctx.DelayIncrement,
                ShowShutdownButton = true,
                ShowAIModeButton = true
            });
        }
    }

    private void ChangeState(BehaviorContext ctx, BehaviorState newState)
    {
        var oldState = ctx.State;
        if (oldState == newState)
            return;

        ctx.State = newState;
        LoggerService.Info($"Orchestrator: 狀態轉換 {oldState} → {newState}");

        StateChanged?.Invoke(this, new BehaviorStateChangedEventArgs
        {
            OldState = oldState,
            NewState = newState,
            CurrentCycle = ctx.CurrentCycle,
            Timing = ctx.Timing
        });
    }

    /// <summary>
    /// Checks if current time has reached the target time.
    /// IMPORTANT: Only returns true during the sleep window (21:30 ~ next day 12:00).
    /// This prevents false positives during daytime hours.
    /// </summary>
    private bool IsTimeReached(LocalTime current, LocalTime target)
    {
        var currentMinutes = current.Hour * 60 + current.Minute;
        var targetMinutes = target.Hour * 60 + target.Minute;

        // Sleep window boundaries
        const int sleepStartMinutes = 21 * 60 + 30; // 21:30
        const int sleepEndMinutes = 12 * 60;        // 12:00 (noon)

        // First, check if we're inside the sleep window
        bool isInSleepWindow = currentMinutes >= sleepStartMinutes || currentMinutes < sleepEndMinutes;

        if (!isInSleepWindow)
        {
            // Daytime (12:00 ~ 21:30) - no shutdown/warning should ever trigger
            return false;
        }

        // We're in the sleep window. Now check if we've reached the target time.
        // Target times are always within [21:30, 03:00] range.

        if (targetMinutes >= sleepStartMinutes)
        {
            // Target is in evening (21:30 ~ 23:59)
            // We've reached it if current is also in evening and >= target
            return currentMinutes >= targetMinutes && currentMinutes >= sleepStartMinutes;
        }
        else
        {
            // Target is after midnight (00:00 ~ 03:00)
            // We've reached it if current is after midnight and >= target
            return currentMinutes >= targetMinutes && currentMinutes < sleepEndMinutes;
        }
    }

    private TimeSpan CalculateTimeUntil(LocalTime from, LocalTime to)
    {
        var fromMinutes = from.Hour * 60 + from.Minute;
        var toMinutes = to.Hour * 60 + to.Minute;

        if (toMinutes > fromMinutes)
        {
            return TimeSpan.FromMinutes(toMinutes - fromMinutes);
        }
        else
        {
            return TimeSpan.FromMinutes((24 * 60 - fromMinutes) + toMinutes);
        }
    }

    private string GetWarningMessage(BehaviorContext ctx)
    {
        if (ctx.Timing.Classification == DayClassification.EarlyClass)
        {
            return _localization.Get("Warning_MessageEarlyClass",
                ctx.Timing.FirstClassTime?.ToString("HH:mm", null) ?? "?",
                ctx.CurrentCycle.QuotaRemaining.TotalMinutes);
        }
        else
        {
            return _localization.Get("Warning_MessageNoEarlyClass");
        }
    }

    public BehaviorContext? GetCurrentContext()
    {
        lock (_lock)
        {
            return _context;
        }
    }

    /// <summary>取得目前 HK 時區的 ZonedDateTime（測試與顯示層共用）。</summary>
    public ZonedDateTime GetCurrentHkNow()
    {
        return _clock.GetCurrentInstant().InZone(DateTimeZoneProviders.Tzdb["Asia/Hong_Kong"]);
    }

    /// <summary>
    /// 測試專用：直接注入 BehaviorContext，繞過 InitializeContextAsync 與日曆抓取。
    /// 不會啟動計時器。生產環境請改用 StartAsync。
    /// </summary>
    [System.ComponentModel.EditorBrowsable(System.ComponentModel.EditorBrowsableState.Never)]
    internal void SetContextForTesting(BehaviorContext ctx)
    {
        lock (_lock)
        {
            _context = ctx;
        }
    }
}
