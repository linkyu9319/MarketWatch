using System.Collections.Concurrent;
using MarketWatch.Core.Interfaces;
using MarketWatch.Core.Models;
using MarketWatch.Core.Services;
using MarketWatch.Infrastructure.Providers;

namespace MarketWatch.App.Services;

/// <summary>
/// Central background orchestrator decoupled from WPF views:
/// 1. Runs an independent 1-second alarm/clock loop so local reminders NEVER depend on market quotes.
/// 2. Runs a non-overlapping async quote polling loop with timeout/cancellation and price-alert evaluation.
/// </summary>
public sealed class AppStateCoordinator : IDisposable
{
    private readonly IClock _clock;
    private readonly IQuoteAggregator _aggregator;
    private readonly ITradingCalendar _calendar;
    private readonly ISettingsStore _settingsStore;
    private readonly IAlertHistoryStore _historyStore;
    private readonly IAutoStartService _autoStartService;
    private readonly ISessionStateProvider _sessionState;
    private readonly IAppLogger _logger;
    private readonly ReminderScheduler _scheduler;
    private readonly PriceAlertEvaluator _priceAlertEvaluator;

    private readonly ConcurrentDictionary<InstrumentId, Quote> _latestQuotes = new();
    private readonly SemaphoreSlim _refreshGate = new(1, 1);
    private readonly SemaphoreSlim _schedulerGate = new(1, 1);
    private readonly object _settingsLock = new();
    private readonly SemaphoreSlim _settingsSaveGate = new(1, 1);
    // After startup, scheduler ticks and history clearing share _schedulerGate.
    private readonly List<ReminderTriggerRecord> _pendingDedupRecords = new();
    private bool _legacyHistoryReadPending;
    private long _nextDedupRetryMs;
    private const int DedupRetryDelayMs = 30_000;

    private AppSettings _settings = DefaultPresets.CreateDefaultSettings();
    private CancellationTokenSource? _loopCts;
    private DateTimeOffset _nextQuotePollUtc = DateTimeOffset.MinValue;
    private bool _started;

    public AppSettings Settings
    {
        get { lock (_settingsLock) return _settings; }
    }

    public SettingsLoadResult? InitialLoadResult { get; private set; }
    public string ActiveSourceSummary { get; private set; } = "初始化中...";
    public string? ConnectionWarning { get; private set; }
    public bool IsRefreshing { get; private set; }
    public DateTimeOffset? LastRefreshAt { get; private set; }

    public event Action<BatchQuoteResponse>? QuotesUpdated;
    public event Action<ScheduledReminderEvent>? ReminderDue;
    public event Action<PriceAlertRecord>? PriceAlertTriggered;
    public event Action<SwingClosingAlertEvent>? SwingClosingAlertTriggered;
    public event Action<AppSettings>? SettingsUpdated;
    public event Action? HistoryUpdated;
    public event Action<DateTimeOffset>? ClockTicked;

    public AppStateCoordinator(
        IClock clock,
        IQuoteAggregator aggregator,
        ITradingCalendar calendar,
        ISettingsStore settingsStore,
        IAlertHistoryStore historyStore,
        IAutoStartService autoStartService,
        ISessionStateProvider sessionState,
        IAppLogger logger)
    {
        _clock = clock;
        _aggregator = aggregator;
        _calendar = calendar;
        _settingsStore = settingsStore;
        _historyStore = historyStore;
        _autoStartService = autoStartService;
        _sessionState = sessionState;
        _logger = logger;
        _scheduler = new ReminderScheduler(clock, calendar);
        _priceAlertEvaluator = new PriceAlertEvaluator();
    }

    private void OnSessionUnlocked()
    {
        _ = Task.Run(async () =>
        {
            await TriggerImmediateSchedulerCheckAsync().ConfigureAwait(false);
            await RefreshQuotesAsync(forceResetBackoff: false).ConfigureAwait(false);
        });
    }

    public async Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        var loadResult = await _settingsStore.LoadAsync(cancellationToken).ConfigureAwait(false);
        InitialLoadResult = loadResult;

        lock (_settingsLock)
        {
            _settings = loadResult.Settings;
            // Sync auto-start display with actual registry if needed
            _settings.AutoStartEnabled = _autoStartService.IsEnabled();
            EnrichRuleHintsLocked();
        }

        ApplySettingsSideEffects(Settings);

        var dedupKeys = await _historyStore.LoadDedupKeysAsync(cancellationToken).ConfigureAwait(false);
        _scheduler.SeedDedupKeys(dedupKeys);

        await TryReadLegacyHistoryAsync(dedupKeys, cancellationToken).ConfigureAwait(false);
        await TryPersistDedupRecordsAsync(cancellationToken).ConfigureAwait(false);

        _logger.Info("App", $"Initialized with {Settings.Watchlist.Count} watchlist items and {Settings.ReminderRules.Count} reminder rules.");
    }

    public void StartBackgroundLoops()
    {
        if (_started)
            return;
        _started = true;
        _loopCts = new CancellationTokenSource();
        var ct = _loopCts.Token;
        _sessionState.SessionUnlocked += OnSessionUnlocked;

        // Loop 1: Independent 1-second scheduler & Beijing clock ticker (NEVER awaits quotes!)
        _ = Task.Run(() => RunSchedulerLoopAsync(ct), ct);

        // Loop 2: Independent quote refresh loop
        _ = Task.Run(() => RunQuoteLoopAsync(ct), ct);
    }

    private async Task RunSchedulerLoopAsync(CancellationToken ct)
    {
        // Evaluate immediately on startup (handles restart/catch-up/post-cutoff misses)
        await EvaluateSchedulerSafeAsync(ct).ConfigureAwait(false);

        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1));
        while (!ct.IsCancellationRequested)
        {
            try
            {
                if (!await timer.WaitForNextTickAsync(ct).ConfigureAwait(false))
                    break;

                ClockTicked?.Invoke(_clock.UtcNow);
                await EvaluateSchedulerSafeAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.Error("Scheduler", "Unexpected error in scheduler loop", ex);
            }
        }
    }

    public Task TriggerImmediateSchedulerCheckAsync(CancellationToken ct = default) =>
        EvaluateSchedulerSafeAsync(ct);

    private async Task EvaluateSchedulerSafeAsync(CancellationToken ct)
    {
        await _schedulerGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            List<ReminderRule> rulesSnapshot;
            lock (_settingsLock)
            {
                rulesSnapshot = _settings.ReminderRules.Select(r => r.Clone()).ToList();
            }

            var tick = _scheduler.EvaluateTick(rulesSnapshot, _sessionState.IsSessionLocked);
            _pendingDedupRecords.AddRange(tick.RecordsToPersist);
            await TryPersistDedupRecordsAsync(ct, force: tick.RecordsToPersist.Count > 0).ConfigureAwait(false);

            if (tick.RecordsToPersist.Count > 0)
            {
                foreach (var rec in tick.RecordsToPersist)
                {
                    try
                    {
                        await _historyStore.AppendReminderRecordAsync(rec, ct).ConfigureAwait(false);
                    }
                    catch (Exception ex)
                    {
                        _logger.Warn("History", $"Failed persisting reminder record: {ex.Message}");
                    }
                }

                HistoryUpdated?.Invoke();
            }

            foreach (var ev in tick.PopupsToShow)
            {
                _logger.Info("Scheduler", $"Triggering reminder popup: {ev.Rule.Name} ({ev.ScheduledTime:HH:mm}, catchUp={ev.IsCatchUp}, snooze={ev.IsSnoozedFollowUp})");
                ReminderDue?.Invoke(ev);
            }

            // Evaluate trading-day 14:40 tail-market swing threshold reminder (before 15:00 cutoff)
            await EvaluateSwingClosingReminderLockedAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            _schedulerGate.Release();
        }
    }

    private async Task EvaluateSwingClosingReminderLockedAsync(CancellationToken ct)
    {
        if (_sessionState.IsSessionLocked)
            return;

        AppSettings snapshot;
        lock (_settingsLock)
        {
            if (!_settings.EnableSwingClosingReminder)
                return;
            snapshot = _settings.Clone();
        }

        var utcNow = _clock.UtcNow;
        var chinaNow = ChinaTimeHelper.ToChinaTime(utcNow);
        var today = DateOnly.FromDateTime(chinaNow.DateTime);
        var nowTime = TimeOnly.FromDateTime(chinaNow.DateTime);
        var triggerTime = snapshot.SwingClosingReminderTime;
        var cutoffTime = new TimeOnly(15, 0);

        if (nowTime < triggerTime || nowTime >= cutoffTime)
            return;

        var calEval = _calendar.EvaluateFundTradingDay(today, snapshot.DefaultCalendarMode);
        if (!calEval.IsTradingDay)
            return;

        var triggerKey = $"SWING_CLOSE|{today:yyyy-MM-dd}|{triggerTime:HH:mm}";
        if (_scheduler.HasProcessedKey(triggerKey))
            return;

        var hits = FundSwingCalculator.EvaluateSwingClosingHits(snapshot, _latestQuotes, today);
        if (hits.Count == 0)
            return;

        if (!_scheduler.TryMarkKeyProcessed(triggerKey))
            return;

        var hitSummary = string.Join("；", hits.Select(h =>
        {
            var tag = h.Signal == SwingSignalState.BuyZone ? "买入" : "卖出";
            var pct = h.CumulativePercent.HasValue ? $"{(h.CumulativePercent.Value > 0 ? "+" : "")}{h.CumulativePercent.Value:0.00}%" : "--";
            var feeNote = h.FeeStatus is not null && !h.FeeStatus.IsFeeFree && h.Signal == SwingSignalState.SellZone
                ? $"（未满7天，还剩{h.FeeStatus.RemainingCalendarDays}天）"
                : "";
            return $"{h.Name}[{tag} {pct}]{feeNote}";
        }));

        var rec = new ReminderTriggerRecord
        {
            TriggerKey = triggerKey,
            RuleId = "swing-closing",
            RuleName = $"尾盘波段触线提醒（{hits.Count}项）",
            BusinessDate = today,
            ScheduledTime = triggerTime,
            TriggeredAt = chinaNow,
            Status = ReminderTriggerStatus.Triggered,
            Note = hitSummary
        };

        _pendingDedupRecords.Add(rec);
        await TryPersistDedupRecordsAsync(ct, force: true).ConfigureAwait(false);
        try
        {
            await _historyStore.AppendReminderRecordAsync(rec, ct).ConfigureAwait(false);
            HistoryUpdated?.Invoke();
        }
        catch (Exception ex)
        {
            _logger.Warn("History", $"Failed persisting swing closing alert record: {ex.Message}");
        }

        var calendarWarning = calEval.CoverageStatus == CalendarCoverageStatus.UnknownFallbackToWeekdays
            ? calEval.Description
            : null;

        var swingEvt = new SwingClosingAlertEvent(
            triggerKey,
            today,
            triggerTime,
            cutoffTime,
            IsTest: false,
            IsAfterCutoff: false,
            hits,
            calendarWarning);

        _logger.Info("Scheduler", $"Triggering {triggerTime:HH:mm} swing closing alert: {hitSummary}");
        SwingClosingAlertTriggered?.Invoke(swingEvt);
    }

    private async Task RunQuoteLoopAsync(CancellationToken ct)
    {
        await RefreshQuotesAsync(forceResetBackoff: false, ct).ConfigureAwait(false);

        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1));
        while (!ct.IsCancellationRequested)
        {
            try
            {
                if (!await timer.WaitForNextTickAsync(ct).ConfigureAwait(false))
                    break;

                if (_clock.UtcNow >= _nextQuotePollUtc)
                {
                    await RefreshQuotesAsync(forceResetBackoff: false, ct).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.Error("Quotes", "Unexpected error in quote polling loop", ex);
            }
        }
    }

    public async Task RefreshQuotesAsync(bool forceResetBackoff = false, CancellationToken cancellationToken = default)
    {
        if (!await _refreshGate.WaitAsync(0, cancellationToken).ConfigureAwait(false))
        {
            // Non-overlapping protection: skip if a refresh is already running
            return;
        }

        try
        {
            IsRefreshing = true;

            if (forceResetBackoff && _aggregator is QuoteAggregatorService agg)
            {
                agg.ResetBackoff();
            }

            List<Instrument> fetchList;
            List<PriceAlertRule> alertRulesSnapshot;
            int intervalSec;
            lock (_settingsLock)
            {
                fetchList = BuildRequiredInstrumentsLocked();
                alertRulesSnapshot = _settings.PriceAlerts.Select(a => a.Clone()).ToList();
                intervalSec = _settings.RefreshIntervalSeconds;
            }

            _nextQuotePollUtc = _clock.UtcNow.AddSeconds(Math.Clamp(intervalSec, 5, 60));

            var response = await _aggregator.GetQuotesAsync(fetchList, cancellationToken).ConfigureAwait(false);

            foreach (var (id, quote) in response.Quotes)
            {
                _latestQuotes[id] = quote;
            }

            ActiveSourceSummary = response.ActiveSourceSummary;
            ConnectionWarning = response.OverallWarning;
            LastRefreshAt = _clock.UtcNow;

            QuotesUpdated?.Invoke(response);

            // Evaluate P1 price / change% alerts against freshly arrived quotes
            var firedAlerts = _priceAlertEvaluator.Evaluate(alertRulesSnapshot, response.Quotes, _clock.UtcNow);
            foreach (var alert in firedAlerts)
            {
                _logger.Info("PriceAlert", $"Triggered price alert for {alert.InstrumentName}: {alert.Metric} {alert.Direction} {alert.Threshold} (actual={alert.ActualValue})");
                try
                {
                    await _historyStore.AppendPriceAlertRecordAsync(alert, cancellationToken).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    _logger.Warn("History", $"Failed persisting price alert record: {ex.Message}");
                }
                PriceAlertTriggered?.Invoke(alert);
            }

            if (firedAlerts.Count > 0)
            {
                HistoryUpdated?.Invoke();
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Expected on shutdown
        }
        catch (Exception ex)
        {
            ConnectionWarning = $"刷新异常：{ex.Message}";
            _logger.Error("Quotes", "RefreshQuotesAsync failed", ex);
        }
        finally
        {
            IsRefreshing = false;
            _refreshGate.Release();
        }
    }

    public Quote? GetLatestQuote(InstrumentId id) =>
        _latestQuotes.TryGetValue(id, out var q) ? q : null;

    public IReadOnlyDictionary<InstrumentId, Quote> GetAllLatestQuotes() =>
        new Dictionary<InstrumentId, Quote>(_latestQuotes);

    public NextReminderInfo? GetNextUpcomingReminder()
    {
        List<ReminderRule> rulesSnapshot;
        lock (_settingsLock)
        {
            rulesSnapshot = _settings.ReminderRules.Select(r => r.Clone()).ToList();
        }
        return _scheduler.GetNextUpcomingReminder(rulesSnapshot);
    }

    public CalendarDayEvaluation EvaluateTodayCalendar()
    {
        var today = ChinaTimeHelper.GetChinaDate(_clock.UtcNow);
        RepeatMode mode;
        lock (_settingsLock)
        {
            mode = _settings.DefaultCalendarMode;
        }
        return _calendar.EvaluateFundTradingDay(today, mode);
    }

    public void ScheduleSnooze(ReminderRule rule, DateOnly businessDate, TimeSpan delay)
    {
        _scheduler.ScheduleSnooze(rule, businessDate, delay);
    }

    public IReadOnlyList<ActiveFundEstimateResult> GetActiveFundEstimates()
    {
        List<ActiveFundConfig> funds;
        lock (_settingsLock)
        {
            funds = _settings.ActiveFunds.Where(f => f.IsEnabled).Select(f => f.Clone()).ToList();
        }

        var today = ChinaTimeHelper.GetChinaDate(_clock.UtcNow);
        return funds
            .Select(f => FundSwingCalculator.CalculateActiveFundEstimate(f, _latestQuotes, today))
            .ToList();
    }

    public SwingClosingAlertEvent CreateTestSwingClosingAlertEvent()
    {
        var chinaNow = ChinaTimeHelper.ToChinaTime(_clock.UtcNow);
        var today = DateOnly.FromDateTime(chinaNow.DateTime);
        var snapshot = Settings.Clone();
        var hits = FundSwingCalculator.EvaluateSwingClosingHits(snapshot, _latestQuotes, today).ToList();

        if (hits.Count == 0)
        {
            var sampleWatch = snapshot.Watchlist.FirstOrDefault() ?? DefaultPresets.CreateDefaultWatchlist()[0];
            var q = GetLatestQuote(sampleWatch.Id);
            var priceText = q?.HasPrice == true
                ? (q.LastPrice!.Value < 10m ? q.LastPrice.Value.ToString("0.000") : q.LastPrice.Value.ToString("N2"))
                : "3,600.00";
            hits.Add(new SwingClosingAlertItem(
                sampleWatch.Id.CanonicalKey,
                sampleWatch.Name,
                sampleWatch.DisplayCode,
                SwingSignalState.BuyZone,
                q?.ChangePercent ?? -1.85m,
                -3.82m,
                sampleWatch.BuyThresholdPercent ?? -3.5m,
                priceText,
                FundSwingCalculator.EvaluateSevenDayFeeFree(sampleWatch.LastAddPositionDate ?? today.AddDays(-9), today),
                IsActiveFund: false));

            var sampleFund = snapshot.ActiveFunds.FirstOrDefault() ?? FundSwingCalculator.CreatePenghuaCarbonNeutralityPreset();
            hits.Add(new SwingClosingAlertItem(
                $"FUND:{sampleFund.Id}",
                sampleFund.Name,
                string.IsNullOrWhiteSpace(sampleFund.FundCode) ? "主动估值" : sampleFund.FundCode,
                SwingSignalState.SellZone,
                2.45m,
                6.35m,
                sampleFund.SellThresholdPercent ?? 6.0m,
                "估值 +2.45%",
                FundSwingCalculator.EvaluateSevenDayFeeFree(sampleFund.LastAddPositionDate ?? today.AddDays(-4), today),
                IsActiveFund: true));
        }

        return new SwingClosingAlertEvent(
            $"TEST_SWING|{chinaNow.ToUnixTimeSeconds()}",
            today,
            snapshot.SwingClosingReminderTime,
            new TimeOnly(15, 0),
            IsTest: true,
            IsAfterCutoff: TimeOnly.FromDateTime(chinaNow.DateTime) >= new TimeOnly(15, 0),
            hits,
            CalendarWarning: null);
    }

    public ScheduledReminderEvent CreateTestReminderEvent(ReminderStrength strength)
    {
        var chinaNow = ChinaTimeHelper.ToChinaTime(_clock.UtcNow);
        var today = DateOnly.FromDateTime(chinaNow.DateTime);
        var nowTime = TimeOnly.FromDateTime(chinaNow.DateTime);

        ReminderRule baseRule;
        lock (_settingsLock)
        {
            baseRule = _settings.ReminderRules.FirstOrDefault(r => r.Strength == strength)?.Clone()
                       ?? _settings.ReminderRules.FirstOrDefault()?.Clone()
                       ?? DefaultPresets.CreateDefaultReminderRules()[strength == ReminderStrength.Strong ? 2 : 0];
        }

        baseRule.Strength = strength;

        return new ScheduledReminderEvent
        {
            Rule = baseRule,
            TriggerKey = $"TEST|{strength}|{chinaNow.ToUnixTimeSeconds()}",
            BusinessDate = today,
            ScheduledTime = nowTime,
            IsCatchUp = false,
            IsSnoozedFollowUp = false,
            IsTest = true,
            IsAfterCutoff = nowTime >= baseRule.CutoffTime
        };
    }

    public async Task UpdateSettingsAsync(Action<AppSettings> mutator, bool triggerImmediateRefresh = false)
    {
        AppSettings candidate;
        await _settingsSaveGate.WaitAsync().ConfigureAwait(false);
        try
        {
            lock (_settingsLock)
            {
                // Work on a deep clone so a failed disk save never leaves in-memory state diverged
                candidate = _settings.Clone();
            }

            // Snapshot provider hints onto existing rules BEFORE mutator potentially deletes items from Watchlist
            EnrichRuleHints(candidate);
            mutator(candidate);
            candidate.Normalize();
            EnrichRuleHints(candidate);

            await _settingsStore.SaveAsync(candidate).ConfigureAwait(false);

            lock (_settingsLock)
            {
                _settings = candidate;
            }

            ApplySettingsSideEffects(candidate);
        }
        finally
        {
            _settingsSaveGate.Release();
        }

        SettingsUpdated?.Invoke(candidate);

        if (triggerImmediateRefresh)
        {
            _nextQuotePollUtc = DateTimeOffset.MinValue;
            _ = RefreshQuotesAsync(forceResetBackoff: false);
        }
    }

    public async Task ReplaceSettingsAsync(AppSettings imported)
    {
        var candidate = imported.Clone();
        await _settingsSaveGate.WaitAsync().ConfigureAwait(false);
        try
        {
            candidate.Normalize();
            EnrichRuleHints(candidate);
            await _settingsStore.SaveAsync(candidate).ConfigureAwait(false);
            lock (_settingsLock)
            {
                _settings = candidate;
            }
            ApplySettingsSideEffects(candidate);
        }
        finally
        {
            _settingsSaveGate.Release();
        }
        SettingsUpdated?.Invoke(candidate);
        _nextQuotePollUtc = DateTimeOffset.MinValue;
        _ = RefreshQuotesAsync(forceResetBackoff: true);
    }

    public void ResetPriceAlertState(string ruleId) => _priceAlertEvaluator.ResetRuleState(ruleId);

    public Task<IReadOnlyList<SearchResultItem>> SearchInstrumentsAsync(string query, CancellationToken ct = default) =>
        _aggregator.SearchAsync(query, ct);

    public Task<IntradaySeries> GetIntradayAsync(Instrument instrument, CancellationToken ct = default) =>
        _aggregator.GetIntradayAsync(instrument, ct);

    public IReadOnlyList<ProviderHealthSnapshot> GetProviderHealth() =>
        _aggregator.GetProviderHealthSnapshots();

    public Task<AlertHistoryData> LoadHistoryAsync(CancellationToken ct = default) =>
        _historyStore.LoadAsync(ct);

    public async Task<bool> ClearHistoryAsync(CancellationToken ct = default)
    {
        await _schedulerGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_legacyHistoryReadPending)
            {
                var dedupKeys = await _historyStore.LoadDedupKeysAsync(ct).ConfigureAwait(false);
                if (!await TryReadLegacyHistoryAsync(dedupKeys, ct).ConfigureAwait(false))
                    return false;
            }

            if (!await TryPersistDedupRecordsAsync(ct, force: true).ConfigureAwait(false))
                return false;

            await _historyStore.ClearAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            _schedulerGate.Release();
        }
        HistoryUpdated?.Invoke();
        return true;
    }

    private async Task<bool> TryReadLegacyHistoryAsync(IReadOnlySet<string> dedupKeys, CancellationToken ct)
    {
        try
        {
            var history = await _historyStore.LoadAsync(ct).ConfigureAwait(false);
            _scheduler.SeedFromHistory(history.ReminderRecords);

            // Preserve legacy trigger keys even if the visible history is cleared later.
            _pendingDedupRecords.AddRange(history.ReminderRecords
                .Where(r => !string.IsNullOrWhiteSpace(r.TriggerKey) && !dedupKeys.Contains(r.TriggerKey)));
            _legacyHistoryReadPending = false;
            return true;
        }
        catch (Exception ex) when (ex is System.IO.IOException or UnauthorizedAccessException)
        {
            _legacyHistoryReadPending = true;
            _logger.Warn("History", $"Deferred reading legacy reminder history: {ex.Message}");
            return false;
        }
    }

    private async Task<bool> TryPersistDedupRecordsAsync(CancellationToken ct, bool force = false)
    {
        if (_pendingDedupRecords.Count == 0)
            return true;
        if (!force && Environment.TickCount64 < _nextDedupRetryMs)
            return false;

        try
        {
            await _historyStore.RecordDedupKeysAsync(_pendingDedupRecords, ct).ConfigureAwait(false);
            _pendingDedupRecords.Clear();
            _nextDedupRetryMs = 0;
            return true;
        }
        catch (Exception ex) when (ex is System.IO.IOException or UnauthorizedAccessException)
        {
            _nextDedupRetryMs = Environment.TickCount64 + DedupRetryDelayMs;
            _logger.Warn("History", $"Deferred persisting reminder keys: {ex.Message}");
            return false;
        }
    }

    public Task ExportSettingsAsync(string targetPath, CancellationToken ct = default) =>
        _settingsStore.ExportAsync(Settings, targetPath, ct);

    public async Task<AppSettings> ImportSettingsAsync(string sourcePath, CancellationToken ct = default)
    {
        var imported = await _settingsStore.ImportAsync(sourcePath, ct).ConfigureAwait(false);
        await ReplaceSettingsAsync(imported).ConfigureAwait(false);
        return imported;
    }

    public string SettingsFilePath => _settingsStore.SettingsFilePath;
    public CalendarCoverageInfo CalendarCoverage => _calendar.CoverageInfo;

    private void ApplySettingsSideEffects(AppSettings s)
    {
        _aggregator.PrimaryProviderName = s.PrimaryProvider;
        _calendar.UpdateCustomOverrides(s.CustomHolidayDates, s.CustomOpenDates);
    }

    private void EnrichRuleHintsLocked() => EnrichRuleHints(_settings);

    private static void EnrichRuleHints(AppSettings settings)
    {
        var knownById = new Dictionary<InstrumentId, Instrument>();
        foreach (var c in DefaultPresets.CreateFullCatalog())
            knownById[c.Id] = c;
        foreach (var w in settings.Watchlist)
            knownById[w.Id] = w;

        foreach (var rule in settings.ReminderRules)
        {
            if (rule.TargetInstrumentId.HasValue && knownById.TryGetValue(rule.TargetInstrumentId.Value, out var inst))
            {
                rule.TargetDisplayCode ??= inst.DisplayCode;
                if (!string.IsNullOrWhiteSpace(inst.TencentCodeHint))
                    rule.TargetTencentCodeHint = inst.TencentCodeHint;
                if (!string.IsNullOrWhiteSpace(inst.EastmoneySecIdHint))
                    rule.TargetEastmoneySecIdHint = inst.EastmoneySecIdHint;
            }
        }

        foreach (var alert in settings.PriceAlerts)
        {
            if (knownById.TryGetValue(alert.InstrumentId, out var inst))
            {
                alert.DisplayCode ??= inst.DisplayCode;
                if (!string.IsNullOrWhiteSpace(inst.TencentCodeHint))
                    alert.TencentCodeHint = inst.TencentCodeHint;
                if (!string.IsNullOrWhiteSpace(inst.EastmoneySecIdHint))
                    alert.EastmoneySecIdHint = inst.EastmoneySecIdHint;
            }
        }
    }

    private List<Instrument> BuildRequiredInstrumentsLocked()
    {
        var byId = new Dictionary<InstrumentId, Instrument>();
        foreach (var w in _settings.Watchlist)
        {
            byId[w.Id] = w.Clone();
        }

        // Poll core constituent stocks for every enabled active fund intraday estimate in the same batch request
        foreach (var fund in _settings.ActiveFunds.Where(f => f.IsEnabled))
        {
            foreach (var holding in fund.Holdings)
            {
                if (!byId.ContainsKey(holding.InstrumentId))
                {
                    byId[holding.InstrumentId] = holding.ToInstrument();
                }
            }
        }

        var catalog = DefaultPresets.CreateFullCatalog();

        // Keep polling instruments referenced by enabled reminder rules even if removed from Watchlist,
        // preserving search-resolved exchange hints (e.g., Eastmoney "106.BABA").
        foreach (var rule in _settings.ReminderRules.Where(r => r.IsEnabled && r.TargetInstrumentId.HasValue))
        {
            var id = rule.TargetInstrumentId!.Value;
            if (!byId.ContainsKey(id))
            {
                var known = catalog.FirstOrDefault(c => c.Id == id);
                byId[id] = known?.Clone() ?? CreateFallbackInstrument(
                    id,
                    id.Code,
                    rule.TargetDisplayCode,
                    rule.TargetTencentCodeHint,
                    rule.TargetEastmoneySecIdHint);
            }
        }

        // Keep polling instruments referenced by enabled price alert rules even if removed from Watchlist,
        // preserving search-resolved exchange hints (e.g., Eastmoney "106.BABA").
        foreach (var alert in _settings.PriceAlerts.Where(a => a.IsEnabled))
        {
            if (!byId.ContainsKey(alert.InstrumentId))
            {
                var known = catalog.FirstOrDefault(c => c.Id == alert.InstrumentId);
                byId[alert.InstrumentId] = known?.Clone() ?? CreateFallbackInstrument(
                    alert.InstrumentId,
                    alert.InstrumentName,
                    alert.DisplayCode,
                    alert.TencentCodeHint,
                    alert.EastmoneySecIdHint);
            }
        }

        return byId.Values.ToList();
    }

    private static Instrument CreateFallbackInstrument(
        InstrumentId id,
        string? name,
        string? displayCode,
        string? tencentHint,
        string? eastmoneyHint) => new()
    {
        Id = id,
        Name = string.IsNullOrWhiteSpace(name) ? id.Code : name,
        DisplayCode = string.IsNullOrWhiteSpace(displayCode) ? id.Code : displayCode,
        Currency = ChinaTimeHelper.GetDefaultCurrency(id.Market),
        TencentCodeHint = tencentHint,
        EastmoneySecIdHint = eastmoneyHint
    };

    public void Dispose()
    {
        _sessionState.SessionUnlocked -= OnSessionUnlocked;
        try
        {
            _loopCts?.Cancel();
            _loopCts?.Dispose();
        }
        catch { }
        _refreshGate.Dispose();
        _schedulerGate.Dispose();
        _settingsSaveGate.Dispose();
    }
}
