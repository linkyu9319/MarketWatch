using System.Collections.ObjectModel;
using System.Windows.Data;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MarketWatch.App.Services;
using MarketWatch.Core.Interfaces;
using MarketWatch.Core.Models;
using MarketWatch.Core.Services;

namespace MarketWatch.App.ViewModels;

public enum WatchlistGroupTab
{
    All,
    HK,
    CN,
    US,
    Futures,
    MiniWindow,
    ActiveFunds
}

public sealed partial class MainViewModel : ObservableObject
{
    private readonly AppStateCoordinator _coordinator;
    private readonly IClock _clock;
    private readonly ThemeManager _themeManager;
    private readonly List<WatchlistItemViewModel> _allWatchlistItems = new();
    private bool _calendarNoticeDismissed;
    private DateOnly _calendarNoticeDismissedDate;

    public ObservableCollection<WatchlistItemViewModel> WatchlistItems { get; } = new();
    public ObservableCollection<ActiveFundEstimateViewModel> ActiveFundItems { get; } = new();
    public IntradayChartViewModel IntradayChart { get; }

    [ObservableProperty] private WatchlistGroupTab _selectedGroupTab = WatchlistGroupTab.All;
    [ObservableProperty] private bool _isAllTabSelected = true;
    [ObservableProperty] private bool _isHkTabSelected;
    [ObservableProperty] private bool _isCnTabSelected;
    [ObservableProperty] private bool _isUsTabSelected;
    [ObservableProperty] private bool _isFuturesTabSelected;
    [ObservableProperty] private bool _isMiniTabSelected;
    [ObservableProperty] private bool _isActiveFundsTabSelected;
    [ObservableProperty] private string _allTabLabel = "全部 (0)";
    [ObservableProperty] private string _hkTabLabel = "港股 (0)";
    [ObservableProperty] private string _cnTabLabel = "沪深 (0)";
    [ObservableProperty] private string _usTabLabel = "美股 (0)";
    [ObservableProperty] private string _futuresTabLabel = "期货 (0)";
    [ObservableProperty] private string _miniTabLabel = "小窗 (0)";
    [ObservableProperty] private string _fundsTabLabel = "基金估值 (0)";
    [ObservableProperty] private bool _hasActiveFunds;
    [ObservableProperty] private bool _isCurrentGroupEmpty;
    [ObservableProperty] private string _emptyGroupHint = "";

    [ObservableProperty] private WatchlistItemViewModel? _selectedItem;
    [ObservableProperty] private bool _isIntradayDrawerOpen;
    [ObservableProperty] private bool _isTopMost;
    [ObservableProperty] private bool _isDarkTheme = true;
    [ObservableProperty] private bool _isRefreshing;
    [ObservableProperty] private string _connectionStatusText = "正在连接行情源...";
    [ObservableProperty] private bool _isConnectionHealthy = true;
    [ObservableProperty] private string? _bannerMessage;
    [ObservableProperty] private string _beijingTimeText = "--:--:--";
    [ObservableProperty] private string _cutoffCountdownText = "计算中...";
    [ObservableProperty] private bool _isCutoffUrgent;
    [ObservableProperty] private string _nextReminderText = "下一次提醒：--";
    [ObservableProperty] private string _versionBadgeText = "v1.0.0";
    [ObservableProperty] private string _quickFundCodeText = "";
    [ObservableProperty] private bool _isFundSyncing;
    [ObservableProperty] private string _fundActionStatusText = "";

    public event Action? OpenSearchRequested;
    public event Action? OpenSettingsRequested;
    public event Action? OpenHistoryRequested;
    public event Action? OpenUpdatesRequested;
    public event Action? ToggleMiniWindowRequested;
    public event Action<ReminderStrength>? TestReminderRequested;
    public event Action? TestSwingReminderRequested;
    public event Action<Instrument>? AddPriceAlertForInstrumentRequested;
    public event Action<Instrument>? ConfigureSwingForInstrumentRequested;
    public event Action<ActiveFundConfig>? ConfigureSwingForActiveFundRequested;
    public event Action? ColumnSortClearRequested;

    public Task LastPendingMiniToggleTask { get; private set; } = Task.CompletedTask;

    public MainViewModel(
        AppStateCoordinator coordinator,
        IClock clock,
        ThemeManager themeManager,
        IAppUpdateService updateService)
    {
        _coordinator = coordinator;
        _clock = clock;
        _themeManager = themeManager;
        _versionBadgeText = $"v{updateService.CurrentVersion}";
        IntradayChart = new IntradayChartViewModel(coordinator);

        _coordinator.QuotesUpdated += OnQuotesUpdated;
        _coordinator.SettingsUpdated += OnSettingsUpdated;
        _coordinator.ClockTicked += OnClockTicked;
        _themeManager.ThemeOrColorsChanged += OnThemeOrColorsChanged;

        SyncFromSettings(_coordinator.Settings);
        if (_coordinator.InitialLoadResult?.WasCorrupted == true)
        {
            BannerMessage = _coordinator.InitialLoadResult.Notice;
        }

        UpdateClockDisplays(_clock.UtcNow);
    }

    partial void OnSelectedItemChanged(WatchlistItemViewModel? value)
    {
        if (!IsIntradayDrawerOpen)
            return;

        if (value is null)
        {
            IsIntradayDrawerOpen = false;
            IntradayChart.Clear();
            return;
        }

        if (IntradayChart.CurrentInstrument?.Id == value.Id &&
            (IntradayChart.HasLoadedCurrentPeriod || IntradayChart.IsLoading))
        {
            return;
        }

        _ = IntradayChart.LoadForInstrumentAsync(value.Instrument);
    }

    private void SyncFromSettings(AppSettings settings)
    {
        RunOnUi(() =>
        {
            IsTopMost = settings.TopMostMainWindow;
            IsDarkTheme = settings.ThemeMode == ThemeMode.Dark;

            var existingQuotes = _coordinator.GetAllLatestQuotes();
            var prevSelectedId = SelectedItem?.Id;
            var today = ChinaTimeHelper.GetChinaDate(_clock.UtcNow);

            _allWatchlistItems.Clear();
            foreach (var inst in settings.Watchlist)
            {
                var vm = new WatchlistItemViewModel(inst.Clone(), _themeManager, HandleMiniWindowToggled, today);
                if (existingQuotes.TryGetValue(inst.Id, out var q))
                {
                    vm.ApplyQuote(q, today);
                }
                _allWatchlistItems.Add(vm);
            }

            ActiveFundItems.Clear();
            var utcNow = _clock.UtcNow;
            foreach (var fund in settings.ActiveFunds.Where(f => f.IsEnabled))
            {
                var fvm = new ActiveFundEstimateViewModel(fund.Clone(), _themeManager, HandleActiveFundMiniToggled);
                fvm.ApplyEstimate(FundSwingCalculator.CalculateActiveFundEstimate(fund, existingQuotes, today, utcNow, _coordinator.TradingCalendar));
                ActiveFundItems.Add(fvm);
            }
            HasActiveFunds = ActiveFundItems.Count > 0;

            RefreshGroupTabLabels();
            ApplyGroupFilter(prevSelectedId);

            UpdateCalendarNotice();
            UpdateClockDisplays(_clock.UtcNow);
        });
    }

    private void RefreshGroupTabLabels()
    {
        var total = _allWatchlistItems.Count;
        var hk = _allWatchlistItems.Count(x => x.Id.Market == Market.HK);
        var cn = _allWatchlistItems.Count(x => x.Id.Market == Market.CN);
        var us = _allWatchlistItems.Count(x => x.Id.Market == Market.US);
        var futures = _allWatchlistItems.Count(x => x.Id.Market == Market.Futures);
        var mini = _allWatchlistItems.Count(x => x.ShowInMiniWindow);
        var funds = ActiveFundItems.Count;

        AllTabLabel = $"全部 ({total})";
        HkTabLabel = $"港股 ({hk})";
        CnTabLabel = $"沪深 ({cn})";
        UsTabLabel = $"美股 ({us})";
        FuturesTabLabel = $"期货 ({futures})";
        MiniTabLabel = $"小窗 ({mini})";
        FundsTabLabel = $"基金估值 ({funds})";
    }

    private void ApplyGroupFilter(InstrumentId? preserveSelectionId = null)
    {
        var targetId = preserveSelectionId ?? SelectedItem?.Id;
        var filtered = _allWatchlistItems.Where(MatchesSelectedGroup).ToList();

        WatchlistItems.Clear();
        foreach (var item in filtered)
        {
            WatchlistItems.Add(item);
        }

        IsCurrentGroupEmpty = WatchlistItems.Count == 0;
        EmptyGroupHint = SelectedGroupTab switch
        {
            WatchlistGroupTab.MiniWindow => "暂未勾选小窗标的，请在「全部」或对应市场中勾选右侧「小窗」复选框。",
            WatchlistGroupTab.HK => "当前港股分组暂无自选标的，可点击右上角「+ 添加」搜索添加。",
            WatchlistGroupTab.CN => "当前沪深分组暂无自选标的，可点击右上角「+ 添加」搜索添加。",
            WatchlistGroupTab.US => "当前美股分组暂无自选标的，可点击右上角「+ 添加」搜索添加。",
            WatchlistGroupTab.Futures => "当前期货/贵金属分组暂无自选，可点击右上角「+ 添加」→「期货/黄金」添加伦敦金、纽约金、沪金或上海金。",
            _ => "自选列表为空，可点击右上角「+ 添加」添加港股、沪深、美股或期货/黄金标的。"
        };

        if (targetId.HasValue)
        {
            SelectedItem = WatchlistItems.FirstOrDefault(x => x.Id == targetId.Value);
        }
        else if (SelectedItem is not null && !WatchlistItems.Contains(SelectedItem))
        {
            SelectedItem = null;
        }

        // If the active chart belongs to a watchlist item no longer visible in the current group, close & clear it
        if (IsIntradayDrawerOpen)
        {
            if (IsActiveFundsTabSelected && IntradayChart.CurrentActiveFund is null)
            {
                IsIntradayDrawerOpen = false;
                IntradayChart.Clear();
            }
            else if (!IsActiveFundsTabSelected &&
                     (IntradayChart.CurrentActiveFund is not null ||
                      IntradayChart.CurrentInstrument is null ||
                      !WatchlistItems.Any(x => x.Id == IntradayChart.CurrentInstrument.Id)))
            {
                IsIntradayDrawerOpen = false;
                IntradayChart.Clear();
            }
        }
    }

    private bool MatchesSelectedGroup(WatchlistItemViewModel item) => SelectedGroupTab switch
    {
        WatchlistGroupTab.HK => item.Id.Market == Market.HK,
        WatchlistGroupTab.CN => item.Id.Market == Market.CN,
        WatchlistGroupTab.US => item.Id.Market == Market.US,
        WatchlistGroupTab.Futures => item.Id.Market == Market.Futures,
        WatchlistGroupTab.MiniWindow => item.ShowInMiniWindow,
        _ => true
    };

    private void HandleMiniWindowToggled(WatchlistItemViewModel item, bool showInMini)
    {
        LastPendingMiniToggleTask = PersistMiniWindowToggleAsync(item.Id, showInMini);
    }

    private void HandleActiveFundMiniToggled(ActiveFundEstimateViewModel fundVm, bool showInMini)
    {
        _ = PersistActiveFundMiniToggleAsync(fundVm.FundId, showInMini);
    }

    private async Task PersistActiveFundMiniToggleAsync(string fundId, bool showInMini)
    {
        try
        {
            await _coordinator.UpdateSettingsAsync(s =>
            {
                var existing = s.ActiveFunds.FirstOrDefault(f => f.Id == fundId);
                if (existing is not null)
                {
                    existing.ShowInMiniWindow = showInMini;
                }
            });
        }
        catch (Exception ex)
        {
            RunOnUi(() =>
            {
                SyncFromSettings(_coordinator.Settings);
                BannerMessage = $"保存基金小窗设置失败，已恢复原状态：{ex.Message}";
            });
        }
    }

    private async Task PersistMiniWindowToggleAsync(InstrumentId id, bool showInMini)
    {
        try
        {
            await _coordinator.UpdateSettingsAsync(s =>
            {
                var existing = s.Watchlist.FirstOrDefault(w => w.Id == id);
                if (existing is not null)
                {
                    existing.ShowInMiniWindow = showInMini;
                }
            });
        }
        catch (Exception ex)
        {
            RunOnUi(() =>
            {
                SyncFromSettings(_coordinator.Settings);
                BannerMessage = $"保存悬浮小窗设置失败，已恢复原状态：{ex.Message}";
            });
        }
    }

    private void OnQuotesUpdated(BatchQuoteResponse response)
    {
        RunOnUi(() =>
        {
            IsRefreshing = false;
            var today = ChinaTimeHelper.GetChinaDate(_clock.UtcNow);
            foreach (var item in _allWatchlistItems)
            {
                if (response.Quotes.TryGetValue(item.Id, out var quote))
                {
                    item.ApplyQuote(quote, today);
                }
            }

            if (ActiveFundItems.Count > 0)
            {
                var allLatest = _coordinator.GetAllLatestQuotes();
                var utcNow = _clock.UtcNow;
                foreach (var fvm in ActiveFundItems)
                {
                    fvm.ApplyEstimate(FundSwingCalculator.CalculateActiveFundEstimate(fvm.Config, allLatest, today, utcNow, _coordinator.TradingCalendar));
                }
            }

            var srcDisplay = response.ActiveSourceSummary
                .Replace("Tencent", "腾讯财经")
                .Replace("Eastmoney", "东方财富");

            IsConnectionHealthy = response.AnyFreshData;
            ConnectionStatusText = response.AnyFreshData
                ? $"{srcDisplay} · {ChinaTimeHelper.ToChinaTime(_clock.UtcNow):HH:mm:ss}"
                : "离线 · 保留上次报价";

            if (!string.IsNullOrWhiteSpace(response.OverallWarning))
            {
                BannerMessage = response.OverallWarning;
            }
            else if (_coordinator.InitialLoadResult?.WasCorrupted != true)
            {
                UpdateCalendarNotice();
            }
        });
    }

    private void OnSettingsUpdated(AppSettings settings) => SyncFromSettings(settings);

    private void OnClockTicked(DateTimeOffset utcNow)
    {
        RunOnUi(() => UpdateClockDisplays(utcNow));
    }

    private void OnThemeOrColorsChanged()
    {
        RunOnUi(() =>
        {
            IsDarkTheme = _themeManager.CurrentTheme == ThemeMode.Dark;
            foreach (var item in _allWatchlistItems)
            {
                item.RefreshColors();
            }
            foreach (var fvm in ActiveFundItems)
            {
                fvm.RefreshColors();
            }
        });
    }

    private void UpdateCalendarNotice()
    {
        var calEval = _coordinator.EvaluateTodayCalendar();
        if (calEval.CoverageStatus == CalendarCoverageStatus.UnknownFallbackToWeekdays)
        {
            if (!_calendarNoticeDismissed || _calendarNoticeDismissedDate != calEval.Date)
            {
                BannerMessage = calEval.Description;
            }
        }
        else if (BannerMessage is not null && (BannerMessage.Contains("交易日历") || BannerMessage.Contains("申赎")))
        {
            BannerMessage = null;
        }
    }

    private void UpdateClockDisplays(DateTimeOffset utcNow)
    {
        var chinaNow = ChinaTimeHelper.ToChinaTime(utcNow);
        BeijingTimeText = $"北京时间 {chinaNow:yyyy-MM-dd HH:mm:ss}";

        var today = DateOnly.FromDateTime(chinaNow.DateTime);
        var activeCutoff = _coordinator.Settings.ReminderRules
            .Where(r => r.IsEnabled)
            .Select(r => r.CutoffTime)
            .DefaultIfEmpty(new TimeOnly(15, 0))
            .Min();

        var calEval = _coordinator.EvaluateTodayCalendar();
        if (!calEval.IsTradingDay)
        {
            IsCutoffUrgent = false;
            CutoffCountdownText = $"今日非开放日（{calEval.Description}）";
        }
        else
        {
            var cutoffDt = ChinaTimeHelper.CreateChinaDateTimeOffset(today, activeCutoff);
            var rem = cutoffDt - chinaNow;
            if (rem <= TimeSpan.Zero)
            {
                IsCutoffUrgent = false;
                CutoffCountdownText = $"今日 {activeCutoff:HH:mm} 基金申赎已截止";
            }
            else
            {
                IsCutoffUrgent = rem <= TimeSpan.FromMinutes(30);
                CutoffCountdownText = $"距 {activeCutoff:HH:mm} 截止 {(int)rem.TotalHours:00}:{rem.Minutes:00}:{rem.Seconds:00}";
            }
        }

        var next = _coordinator.GetNextUpcomingReminder();
        if (next is null)
        {
            NextReminderText = "下一次提醒：无已启用规则";
        }
        else
        {
            var nextDate = DateOnly.FromDateTime(next.NextChinaTime.DateTime);
            var dayLabel = nextDate == today
                ? "今天"
                : nextDate == today.AddDays(1) ? "明天" : next.NextChinaTime.ToString("MM-dd");
            var strengthTag = next.Rule.Strength == ReminderStrength.Strong ? "[强]" : "";
            NextReminderText = $"下次提醒：{dayLabel} {next.NextChinaTime:HH:mm}{strengthTag}";
        }
    }

    [RelayCommand]
    private async Task ManualRefreshAsync()
    {
        IsRefreshing = true;
        ConnectionStatusText = "正在刷新...";
        await _coordinator.RefreshQuotesAsync(forceResetBackoff: true);
        _ = _coordinator.SyncActiveFundsOfficialNavAsync(force: true);
        if (IsIntradayDrawerOpen && SelectedItem is not null)
        {
            await IntradayChart.LoadForInstrumentAsync(SelectedItem.Instrument);
        }
    }

    [RelayCommand]
    private async Task ToggleThemeAsync()
    {
        var next = IsDarkTheme ? ThemeMode.Light : ThemeMode.Dark;
        await _coordinator.UpdateSettingsAsync(s => s.ThemeMode = next);
        _themeManager.Apply(next, _coordinator.Settings.ColorScheme);
    }

    [RelayCommand]
    private async Task ToggleTopMostAsync()
    {
        var next = !IsTopMost;
        IsTopMost = next;
        await _coordinator.UpdateSettingsAsync(s => s.TopMostMainWindow = next);
    }

    [RelayCommand]
    private void OpenSearch() => OpenSearchRequested?.Invoke();

    [RelayCommand]
    private void OpenSettings() => OpenSettingsRequested?.Invoke();

    [RelayCommand]
    private void OpenHistory() => OpenHistoryRequested?.Invoke();

    [RelayCommand]
    private void OpenUpdates() => OpenUpdatesRequested?.Invoke();

    [RelayCommand]
    private void ToggleMiniWindow() => ToggleMiniWindowRequested?.Invoke();

    [RelayCommand]
    private void TestNormalReminder() => TestReminderRequested?.Invoke(ReminderStrength.Normal);

    [RelayCommand]
    private void TestStrongReminder() => TestReminderRequested?.Invoke(ReminderStrength.Strong);

    [RelayCommand]
    private void TestSwingReminder() => TestSwingReminderRequested?.Invoke();

    [RelayCommand]
    private async Task AddHuaAnGoldSampleFundAsync()
    {
        try
        {
            await _coordinator.UpdateSettingsAsync(s =>
            {
                if (s.ActiveFunds.All(f => !string.Equals(f.FundCode.Trim(), "000217", StringComparison.OrdinalIgnoreCase)))
                {
                    s.ActiveFunds.Add(FundSwingCalculator.CreateHuaAnGoldEtfFeederCPreset());
                }
            }, triggerImmediateRefresh: true);
            FundActionStatusText = "已添加「华安黄金ETF联接C (000217)」（穿透跟踪 518880 黄金ETF华安），正在同步最新官方净值...";
            await _coordinator.SyncActiveFundsOfficialNavAsync(force: true);
            FundActionStatusText = "已就绪：可右键「华安黄金ETF联接C」直接设置波段锚点、买卖阈值与 7 天免赎回费日期。";
        }
        catch (Exception ex)
        {
            RunOnUi(() => BannerMessage = $"添加华安黄金ETF联接C失败：{ex.Message}");
        }
    }

    [RelayCommand]
    private async Task AddPenghuaSampleFundAsync()
    {
        try
        {
            await _coordinator.UpdateSettingsAsync(s =>
            {
                if (s.ActiveFunds.All(f => !string.Equals(f.FundCode.Trim(), "016530", StringComparison.OrdinalIgnoreCase)
                                           && !string.Equals(f.Name, "鹏华碳中和", StringComparison.OrdinalIgnoreCase)))
                {
                    s.ActiveFunds.Add(FundSwingCalculator.CreatePenghuaCarbonNeutralityPreset());
                }
            }, triggerImmediateRefresh: true);
            FundActionStatusText = "已加载鹏华碳中和前10重仓示例，正在同步最新官方净值...";
            await _coordinator.SyncActiveFundsOfficialNavAsync(force: true);
            FundActionStatusText = "已就绪：可右键基金卡片直接设置波段锚点、买卖阈值与 7 天持有期。";
        }
        catch (Exception ex)
        {
            RunOnUi(() => BannerMessage = $"添加示例基金失败：{ex.Message}");
        }
    }

    [RelayCommand]
    private async Task ImportFundByCodeAsync()
    {
        if (IsFundSyncing)
            return;

        var code = QuickFundCodeText.Trim();
        if (!FundSwingCalculator.IsValidSixDigitFundCode(code))
        {
            FundActionStatusText = "请输入 6 位数字基金代码（例如 016530 或 016531）。";
            return;
        }

        IsFundSyncing = true;
        FundActionStatusText = $"正在拉取 {code} 的前10重仓、股票仓位与官方净值...";
        try
        {
            var imported = await _coordinator.ImportActiveFundByCodeAsync(code);
            QuickFundCodeText = "";
            var navPart = imported.LastConfirmedNav.HasValue
                ? $"，官方净值 {imported.LastConfirmedNav.Value:0.0000}" + (imported.LastConfirmedNavDate.HasValue ? $" ({imported.LastConfirmedNavDate.Value:MM-dd})" : "")
                : "";
            FundActionStatusText = $"已导入「{imported.Name} ({imported.FundCode})」：{imported.Holdings.Count} 只重仓、仓位 {imported.PositionFactor * 100m:0.##}%{navPart}。";
        }
        catch (Exception ex)
        {
            FundActionStatusText = $"导入失败：{ex.Message}";
        }
        finally
        {
            IsFundSyncing = false;
        }
    }

    [RelayCommand]
    private async Task SyncAllFundsOfficialNavAsync()
    {
        if (IsFundSyncing)
            return;

        IsFundSyncing = true;
        FundActionStatusText = "正在同步主动基金最新官方确认净值...";
        try
        {
            var updated = await _coordinator.SyncActiveFundsOfficialNavAsync(force: true);
            FundActionStatusText = updated > 0
                ? $"已同步 {updated} 只基金的最新官方确认净值。"
                : "官方确认净值已是最新（每日官方净值通常在收盘后 19:00–22:00 公布）。";
        }
        catch (Exception ex)
        {
            FundActionStatusText = $"同步官方净值失败：{ex.Message}";
        }
        finally
        {
            IsFundSyncing = false;
        }
    }

    [RelayCommand]
    private void InspectActiveFundChart(ActiveFundEstimateViewModel? fund)
    {
        if (fund is null)
            return;
        IsIntradayDrawerOpen = true;
        _ = IntradayChart.LoadForActiveFundAsync(fund.Config);
    }

    [RelayCommand]
    private void ConfigureSwingForActiveFund(ActiveFundEstimateViewModel? fund)
    {
        if (fund is not null)
        {
            ConfigureSwingForActiveFundRequested?.Invoke(fund.Config.Clone());
        }
    }

    [RelayCommand]
    private async Task SetActiveFundAddDateTodayAsync(ActiveFundEstimateViewModel? fund)
    {
        if (fund is null)
            return;
        var today = ChinaTimeHelper.GetChinaDate(_clock.UtcNow);
        try
        {
            await _coordinator.UpdateSettingsAsync(s =>
            {
                var target = s.ActiveFunds.FirstOrDefault(f => f.Id == fund.FundId);
                if (target is not null)
                {
                    target.LastAddPositionDate = today;
                }
            });
            FundActionStatusText = $"已将「{fund.Name}」最近加仓日期设为今天（{today:yyyy-MM-dd}），满 7 天解锁日：{today.AddDays(7):yyyy-MM-dd}。";
        }
        catch (Exception ex)
        {
            FundActionStatusText = $"保存加仓日期失败：{ex.Message}";
        }
    }

    [RelayCommand]
    private async Task SyncSingleActiveFundAsync(ActiveFundEstimateViewModel? fund)
    {
        if (fund is null || IsFundSyncing)
            return;

        if (!FundSwingCalculator.IsValidSixDigitFundCode(fund.Config.FundCode))
        {
            FundActionStatusText = $"「{fund.Name}」未配置 6 位数字基金代码，无法自动同步官方数据。";
            return;
        }

        IsFundSyncing = true;
        FundActionStatusText = $"正在同步「{fund.Name} ({fund.Config.FundCode})」官方前10重仓与最新净值...";
        try
        {
            await _coordinator.SyncActiveFundFullAsync(fund.FundId);
            // An older response can be discarded or only partially applied. Report the committed values.
            var saved = _coordinator.Settings.ActiveFunds.FirstOrDefault(f =>
                f.Id == fund.FundId && string.Equals(f.FundCode, fund.Config.FundCode, StringComparison.OrdinalIgnoreCase));
            if (saved is null)
            {
                FundActionStatusText = "基金已删除或变更，已忽略本次同步。";
                return;
            }
            var navPart = saved.LastConfirmedNav.HasValue
                ? $"，确认净值 {saved.LastConfirmedNav.Value:0.0000}" + (saved.LastConfirmedNavDate.HasValue ? $" ({saved.LastConfirmedNavDate.Value:MM-dd})" : "")
                : "";
            FundActionStatusText = $"同步完成：{saved.Name} 前{saved.Holdings.Count}重仓（{saved.HoldingsReportDate ?? "最新季报"}）{navPart}。";
        }
        catch (Exception ex)
        {
            FundActionStatusText = $"同步失败：{ex.Message}";
        }
        finally
        {
            IsFundSyncing = false;
        }
    }

    [RelayCommand]
    private Task ToggleActiveFundMiniWindowAsync(ActiveFundEstimateViewModel? fund)
    {
        if (fund is null)
            return Task.CompletedTask;
        return PersistActiveFundMiniToggleAsync(fund.FundId, !fund.ShowInMiniWindow);
    }

    [RelayCommand]
    private Task MoveActiveFundUpAsync(ActiveFundEstimateViewModel? fund) => MoveActiveFundRelativeAsync(fund, -1);

    [RelayCommand]
    private Task MoveActiveFundDownAsync(ActiveFundEstimateViewModel? fund) => MoveActiveFundRelativeAsync(fund, +1);

    private async Task MoveActiveFundRelativeAsync(ActiveFundEstimateViewModel? fund, int delta)
    {
        if (fund is null)
            return;
        try
        {
            await _coordinator.UpdateSettingsAsync(s =>
            {
                var idx = s.ActiveFunds.FindIndex(f => f.Id == fund.FundId);
                var targetIdx = idx + delta;
                if (idx >= 0 && targetIdx >= 0 && targetIdx < s.ActiveFunds.Count)
                {
                    (s.ActiveFunds[targetIdx], s.ActiveFunds[idx]) = (s.ActiveFunds[idx], s.ActiveFunds[targetIdx]);
                }
            });
        }
        catch (Exception ex)
        {
            FundActionStatusText = $"调整排序失败：{ex.Message}";
        }
    }

    [RelayCommand]
    private void CopyActiveFundCode(ActiveFundEstimateViewModel? fund)
    {
        if (fund is null || string.IsNullOrWhiteSpace(fund.Config.FundCode))
            return;
        try
        {
            System.Windows.Clipboard.SetText(fund.Config.FundCode.Trim());
            FundActionStatusText = $"已复制基金代码：{fund.Config.FundCode.Trim()}";
        }
        catch { }
    }

    [RelayCommand]
    private async Task RemoveActiveFundAsync(ActiveFundEstimateViewModel? fund)
    {
        if (fund is null)
            return;
        try
        {
            await _coordinator.UpdateSettingsAsync(s =>
            {
                s.ActiveFunds.RemoveAll(f => f.Id == fund.FundId);
            });
            FundActionStatusText = $"已移除主动基金「{fund.Name}」。";
        }
        catch (Exception ex)
        {
            FundActionStatusText = $"移除基金失败：{ex.Message}";
        }
    }

    [RelayCommand]
    private void InspectIntraday(WatchlistItemViewModel? item)
    {
        var target = item ?? SelectedItem;
        if (target is null)
            return;
        SelectedItem = target;
        IsIntradayDrawerOpen = true;
        _ = IntradayChart.LoadForInstrumentAsync(target.Instrument);
    }

    [RelayCommand]
    private void CloseIntradayDrawer()
    {
        IsIntradayDrawerOpen = false;
        IntradayChart.Clear();
    }

    [RelayCommand]
    private async Task RemoveWatchlistItemAsync(WatchlistItemViewModel? item)
    {
        if (item is null)
            return;
        try
        {
            await _coordinator.UpdateSettingsAsync(s =>
            {
                s.Watchlist.RemoveAll(w => w.Id == item.Id);
            });
        }
        catch (Exception ex)
        {
            RunOnUi(() =>
            {
                SyncFromSettings(_coordinator.Settings);
                BannerMessage = $"移除自选失败：{ex.Message}";
            });
        }
    }

    [RelayCommand]
    private void SelectGroupTab(string? tabKey)
    {
        var next = tabKey?.Trim().ToUpperInvariant() switch
        {
            "HK" => WatchlistGroupTab.HK,
            "CN" => WatchlistGroupTab.CN,
            "US" => WatchlistGroupTab.US,
            "FUTURES" or "GOLD" => WatchlistGroupTab.Futures,
            "MINI" or "MINIWINDOW" => WatchlistGroupTab.MiniWindow,
            "FUNDS" or "ACTIVEFUNDS" => WatchlistGroupTab.ActiveFunds,
            _ => WatchlistGroupTab.All
        };

        SelectedGroupTab = next;
        IsAllTabSelected = next == WatchlistGroupTab.All;
        IsHkTabSelected = next == WatchlistGroupTab.HK;
        IsCnTabSelected = next == WatchlistGroupTab.CN;
        IsUsTabSelected = next == WatchlistGroupTab.US;
        IsFuturesTabSelected = next == WatchlistGroupTab.Futures;
        IsMiniTabSelected = next == WatchlistGroupTab.MiniWindow;
        IsActiveFundsTabSelected = next == WatchlistGroupTab.ActiveFunds;
        if (IsActiveFundsTabSelected && IsIntradayDrawerOpen && IntradayChart.CurrentActiveFund is null)
        {
            IsIntradayDrawerOpen = false;
            IntradayChart.Clear();
        }
        ApplyGroupFilter();
    }

    [RelayCommand]
    private async Task ToggleMiniWindowMembershipAsync(WatchlistItemViewModel? item)
    {
        if (item is null)
            return;

        await PersistMiniWindowToggleAsync(item.Id, !item.ShowInMiniWindow);
    }

    [RelayCommand]
    private Task MoveItemUpAsync(WatchlistItemViewModel? item) => MoveItemRelativeAsync(item, -1);

    [RelayCommand]
    private Task MoveItemDownAsync(WatchlistItemViewModel? item) => MoveItemRelativeAsync(item, +1);

    private async Task MoveItemRelativeAsync(WatchlistItemViewModel? item, int delta)
    {
        if (item is null)
            return;

        // Read the visual order actually displayed to the user (respecting active DataGrid column sorting)
        var view = CollectionViewSource.GetDefaultView(WatchlistItems);
        var hasColumnSort = view is not null && view.SortDescriptions.Count > 0;
        var visualItems = view is not null
            ? view.Cast<WatchlistItemViewModel>().ToList()
            : WatchlistItems.ToList();

        var visualIdx = visualItems.FindIndex(x => x.Id == item.Id);
        var targetIdx = visualIdx + delta;
        if (visualIdx < 0 || targetIdx < 0 || targetIdx >= visualItems.Count)
            return;

        (visualItems[targetIdx], visualItems[visualIdx]) = (visualItems[visualIdx], visualItems[targetIdx]);
        var desiredVisibleOrder = visualItems.Select(x => x.Id).ToList();

        try
        {
            await _coordinator.UpdateSettingsAsync(s =>
            {
                var visibleSet = desiredVisibleOrder.ToHashSet();
                var slotIndices = new List<int>(desiredVisibleOrder.Count);
                var byId = new Dictionary<InstrumentId, Instrument>(desiredVisibleOrder.Count);

                for (var i = 0; i < s.Watchlist.Count; i++)
                {
                    var w = s.Watchlist[i];
                    if (visibleSet.Contains(w.Id))
                    {
                        slotIndices.Add(i);
                        byId[w.Id] = w;
                    }
                }

                if (slotIndices.Count == desiredVisibleOrder.Count)
                {
                    for (var k = 0; k < slotIndices.Count; k++)
                    {
                        s.Watchlist[slotIndices[k]] = byId[desiredVisibleOrder[k]];
                    }
                }
            });

            if (hasColumnSort && view is not null)
            {
                RunOnUi(() =>
                {
                    view.SortDescriptions.Clear();
                    view.Refresh();
                    ColumnSortClearRequested?.Invoke();
                });
            }
        }
        catch (Exception ex)
        {
            RunOnUi(() =>
            {
                SyncFromSettings(_coordinator.Settings);
                BannerMessage = $"保存排序失败：{ex.Message}";
            });
        }
    }

    [RelayCommand]
    private void AddPriceAlertForItem(WatchlistItemViewModel? item)
    {
        if (item is not null)
        {
            AddPriceAlertForInstrumentRequested?.Invoke(item.Instrument);
        }
    }

    [RelayCommand]
    private void ConfigureSwingForItem(WatchlistItemViewModel? item)
    {
        if (item is not null)
        {
            ConfigureSwingForInstrumentRequested?.Invoke(item.Instrument);
        }
    }

    [RelayCommand]
    private void CopyCode(WatchlistItemViewModel? item)
    {
        if (item is null)
            return;
        try
        {
            System.Windows.Clipboard.SetText(item.DisplayCode);
        }
        catch { }
    }

    [RelayCommand]
    private void DismissBanner()
    {
        _calendarNoticeDismissed = true;
        _calendarNoticeDismissedDate = ChinaTimeHelper.GetChinaDate(_clock.UtcNow);
        BannerMessage = null;
    }

    private static void RunOnUi(Action action)
    {
        var dispatcher = System.Windows.Application.Current?.Dispatcher;
        if (dispatcher is null || dispatcher.CheckAccess() || dispatcher.HasShutdownStarted || dispatcher.HasShutdownFinished || !dispatcher.Thread.IsAlive)
            action();
        else
            dispatcher.BeginInvoke(action);
    }
}
