using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MarketWatch.App.Services;
using MarketWatch.Core.Interfaces;
using MarketWatch.Core.Models;
using MarketWatch.Core.Services;

namespace MarketWatch.App.ViewModels;

public sealed partial class HistoryViewModel : ObservableObject
{
    private readonly AppStateCoordinator _coordinator;

    public ObservableCollection<ReminderTriggerRecord> ReminderRecords { get; } = new();
    public ObservableCollection<PriceAlertRecord> PriceAlertRecords { get; } = new();

    [ObservableProperty] private string _summaryText = "加载中...";

    public HistoryViewModel(AppStateCoordinator coordinator)
    {
        _coordinator = coordinator;
        _ = LoadAsync();
    }

    [RelayCommand]
    public async Task LoadAsync()
    {
        AlertHistoryData data;
        try
        {
            data = await _coordinator.LoadHistoryAsync();
        }
        catch (Exception ex) when (ex is System.IO.IOException or UnauthorizedAccessException)
        {
            SummaryText = $"读取历史失败：{ex.Message}";
            return;
        }
        ReminderRecords.Clear();
        foreach (var r in data.ReminderRecords)
            ReminderRecords.Add(r);

        PriceAlertRecords.Clear();
        foreach (var p in data.PriceAlertRecords)
            PriceAlertRecords.Add(p);

        SummaryText = $"定时提醒记录 {ReminderRecords.Count} 条 · 价格预警记录 {PriceAlertRecords.Count} 条";
    }

    [RelayCommand]
    private async Task ClearHistoryAsync()
    {
        try
        {
            if (!await _coordinator.ClearHistoryAsync())
            {
                SummaryText = "暂时无法读取或保存提醒触发记录，已保留历史，请稍后重试。";
                return;
            }
        }
        catch (Exception ex) when (ex is System.IO.IOException or UnauthorizedAccessException)
        {
            SummaryText = $"清空历史失败：{ex.Message}";
            return;
        }
        await LoadAsync();
    }
}

public sealed partial class MiniWindowViewModel : ObservableObject
{
    private readonly AppStateCoordinator _coordinator;
    private readonly IClock _clock;
    private readonly ThemeManager _themeManager;

    public ObservableCollection<WatchlistItemViewModel> CompactItems { get; } = new();
    public ObservableCollection<ActiveFundEstimateViewModel> ActiveFundItems { get; } = new();

    [ObservableProperty] private string _beijingTimeText = "--:--:--";
    [ObservableProperty] private string _cutoffShortText = "距15:00 --:--";
    [ObservableProperty] private bool _isUrgent;
    [ObservableProperty] private double _windowOpacity = 0.94;
    [ObservableProperty] private bool _hasCompactItems;
    [ObservableProperty] private bool _hasActiveFunds;
    [ObservableProperty] private bool _hasAnyMiniContent;
    [ObservableProperty] private bool _isAlertFlashing;
    [ObservableProperty] private string _alertFlashText = "";

    public event Action? AlertIndicatorClicked;
    public event Action<Instrument>? ConfigureSwingForInstrumentRequested;
    public event Action<ActiveFundConfig>? ConfigureSwingForActiveFundRequested;

    public MiniWindowViewModel(AppStateCoordinator coordinator, IClock clock, ThemeManager themeManager)
    {
        _coordinator = coordinator;
        _clock = clock;
        _themeManager = themeManager;

        _coordinator.QuotesUpdated += OnQuotesUpdated;
        _coordinator.SettingsUpdated += OnSettingsUpdated;
        _coordinator.ClockTicked += OnClockTicked;
        _themeManager.ThemeOrColorsChanged += OnThemeChanged;

        Sync(_coordinator.Settings);
        UpdateClock(_clock.UtcNow);
    }

    public void TriggerAlertFlash(string label)
    {
        RunOnUi(() =>
        {
            AlertFlashText = string.IsNullOrWhiteSpace(label) ? "尾盘提醒" : label;
            IsAlertFlashing = true;
        });
    }

    [RelayCommand]
    private void AcknowledgeAlertFlash()
    {
        IsAlertFlashing = false;
        AlertFlashText = "";
        AlertIndicatorClicked?.Invoke();
    }

    [RelayCommand]
    private void ConfigureSwingForWatchlistItem(WatchlistItemViewModel? item)
    {
        if (item is not null)
        {
            ConfigureSwingForInstrumentRequested?.Invoke(item.Instrument.Clone());
        }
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
    private async Task SyncActiveFundFromMiniAsync(ActiveFundEstimateViewModel? fund)
    {
        if (fund is null || !FundSwingCalculator.IsValidSixDigitFundCode(fund.Config.FundCode))
            return;
        try
        {
            await _coordinator.SyncActiveFundFullAsync(fund.FundId);
        }
        catch { }
    }

    private void Sync(AppSettings settings)
    {
        RunOnUi(() =>
        {
            WindowOpacity = settings.MiniWindowOpacity;
            var latest = _coordinator.GetAllLatestQuotes();
            var today = ChinaTimeHelper.GetChinaDate(_clock.UtcNow);

            CompactItems.Clear();
            foreach (var inst in settings.Watchlist.Where(w => w.ShowInMiniWindow))
            {
                var vm = new WatchlistItemViewModel(inst.Clone(), _themeManager, initialTodayChinaDate: today);
                if (latest.TryGetValue(inst.Id, out var q))
                    vm.ApplyQuote(q, today);
                CompactItems.Add(vm);
            }
            HasCompactItems = CompactItems.Count > 0;

            ActiveFundItems.Clear();
            var utcNow = _clock.UtcNow;
            foreach (var fund in settings.ActiveFunds.Where(f => f.IsEnabled && f.ShowInMiniWindow))
            {
                var fvm = new ActiveFundEstimateViewModel(fund.Clone(), _themeManager);
                fvm.ApplyEstimate(FundSwingCalculator.CalculateActiveFundEstimate(fund, latest, today, utcNow, _coordinator.TradingCalendar));
                ActiveFundItems.Add(fvm);
            }
            HasActiveFunds = ActiveFundItems.Count > 0;
            HasAnyMiniContent = HasCompactItems || HasActiveFunds;
        });
    }

    private void OnQuotesUpdated(BatchQuoteResponse resp)
    {
        RunOnUi(() =>
        {
            var today = ChinaTimeHelper.GetChinaDate(_clock.UtcNow);
            foreach (var item in CompactItems)
            {
                if (resp.Quotes.TryGetValue(item.Id, out var q))
                    item.ApplyQuote(q, today);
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
        });
    }

    private void OnSettingsUpdated(AppSettings s) => Sync(s);
    private void OnClockTicked(DateTimeOffset utcNow) => RunOnUi(() => UpdateClock(utcNow));
    private void OnThemeChanged() => RunOnUi(() =>
    {
        foreach (var i in CompactItems) i.RefreshColors();
        foreach (var f in ActiveFundItems) f.RefreshColors();
    });

    private void UpdateClock(DateTimeOffset utcNow)
    {
        var cst = ChinaTimeHelper.ToChinaTime(utcNow);
        BeijingTimeText = cst.ToString("HH:mm:ss");
        var today = DateOnly.FromDateTime(cst.DateTime);
        var cutoff = _coordinator.Settings.ReminderRules
            .Where(r => r.IsEnabled)
            .Select(r => r.CutoffTime)
            .DefaultIfEmpty(new TimeOnly(15, 0))
            .Min();

        var cal = _coordinator.EvaluateTodayCalendar();
        if (!cal.IsTradingDay)
        {
            IsUrgent = false;
            CutoffShortText = "今日休市";
            return;
        }

        var rem = ChinaTimeHelper.CreateChinaDateTimeOffset(today, cutoff) - cst;
        if (rem <= TimeSpan.Zero)
        {
            IsUrgent = false;
            CutoffShortText = $"{cutoff:HH:mm} 已截止";
        }
        else
        {
            IsUrgent = rem <= TimeSpan.FromMinutes(30);
            CutoffShortText = $"距{cutoff:HH:mm} {(int)rem.TotalHours:00}:{rem.Minutes:00}:{rem.Seconds:00}";
        }
    }

    private static void RunOnUi(Action action)
    {
        var d = System.Windows.Application.Current?.Dispatcher;
        if (d is null || d.CheckAccess() || d.HasShutdownStarted || d.HasShutdownFinished || !d.Thread.IsAlive) action();
        else d.BeginInvoke(action);
    }
}
