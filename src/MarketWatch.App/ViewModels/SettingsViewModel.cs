using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MarketWatch.App.Services;
using MarketWatch.Core.Interfaces;
using MarketWatch.Core.Models;
using MarketWatch.Core.Services;

namespace MarketWatch.App.ViewModels;

public sealed record TargetInstrumentOption(string Key, string Label);

public sealed partial class EditableReminderRuleViewModel : ObservableObject
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N")[..8];
    [ObservableProperty] private string _name = "";
    [ObservableProperty] private string _targetInstrumentKey = "";
    public string? TargetDisplayCode { get; set; }
    public string? TargetTencentCodeHint { get; set; }
    public string? TargetEastmoneySecIdHint { get; set; }

    partial void OnTargetInstrumentKeyChanged(string value)
    {
        TargetDisplayCode = null;
        TargetTencentCodeHint = null;
        TargetEastmoneySecIdHint = null;
    }
    [ObservableProperty] private string _triggerHour = "14";
    [ObservableProperty] private string _triggerMinute = "30";
    [ObservableProperty] private string _cutoffHour = "15";
    [ObservableProperty] private string _cutoffMinute = "00";
    [ObservableProperty] private RepeatMode _repeatMode = RepeatMode.FundTradingDays;
    [ObservableProperty] private ReminderStrength _strength = ReminderStrength.Normal;
    [ObservableProperty] private bool _isEnabled = true;

    public static EditableReminderRuleViewModel FromModel(ReminderRule m) => new()
    {
        Id = m.Id,
        Name = m.Name,
        TargetInstrumentKey = m.TargetInstrumentId?.CanonicalKey ?? "",
        TargetDisplayCode = m.TargetDisplayCode,
        TargetTencentCodeHint = m.TargetTencentCodeHint,
        TargetEastmoneySecIdHint = m.TargetEastmoneySecIdHint,
        TriggerHour = m.TriggerTime.Hour.ToString("00"),
        TriggerMinute = m.TriggerTime.Minute.ToString("00"),
        CutoffHour = m.CutoffTime.Hour.ToString("00"),
        CutoffMinute = m.CutoffTime.Minute.ToString("00"),
        RepeatMode = m.RepeatMode,
        Strength = m.Strength,
        IsEnabled = m.IsEnabled
    };

    public ReminderRule ToModel(bool allowFullScreen, bool allowSound)
    {
        var th = int.TryParse(TriggerHour, out var h1) ? Math.Clamp(h1, 0, 23) : 14;
        var tm = int.TryParse(TriggerMinute, out var m1) ? Math.Clamp(m1, 0, 59) : 30;
        var ch = int.TryParse(CutoffHour, out var h2) ? Math.Clamp(h2, 0, 23) : 15;
        var cm = int.TryParse(CutoffMinute, out var m2) ? Math.Clamp(m2, 0, 59) : 0;
        InstrumentId? targetId = InstrumentId.TryParse(TargetInstrumentKey, out var parsedId) ? parsedId : null;

        return new ReminderRule
        {
            Id = Id,
            Name = string.IsNullOrWhiteSpace(Name) ? "定时交易提醒" : Name.Trim(),
            TargetInstrumentId = targetId,
            TargetDisplayCode = TargetDisplayCode,
            TargetTencentCodeHint = TargetTencentCodeHint,
            TargetEastmoneySecIdHint = TargetEastmoneySecIdHint,
            TriggerTime = new TimeOnly(th, tm),
            CutoffTime = new TimeOnly(ch, cm),
            RepeatMode = RepeatMode,
            Strength = Strength,
            IsEnabled = IsEnabled,
            AllowFullScreenOverlay = allowFullScreen && Strength == ReminderStrength.Strong,
            AllowSound = allowSound
        };
    }
}

public sealed partial class EditablePriceAlertViewModel : ObservableObject
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N")[..8];
    [ObservableProperty] private InstrumentId _instrumentId = DefaultPresets.HstechId;
    [ObservableProperty] private string _instrumentName = "恒生科技指数";
    public string? DisplayCode { get; set; }
    public string? TencentCodeHint { get; set; }
    public string? EastmoneySecIdHint { get; set; }
    [ObservableProperty] private AlertMetric _metric = AlertMetric.ChangePercent;
    [ObservableProperty] private AlertDirection _direction = AlertDirection.CrossBelow;
    [ObservableProperty] private decimal _threshold = -2.0m;
    [ObservableProperty] private int _cooldownMinutes = 10;
    [ObservableProperty] private bool _isEnabled = true;

    public string MetricDisplay => Metric == AlertMetric.Price ? "最新价" : "涨跌幅(%)";
    public string DirectionDisplay => Direction == AlertDirection.CrossAbove ? "上穿 ≥" : "下穿 ≤";

    public static EditablePriceAlertViewModel FromModel(PriceAlertRule m) => new()
    {
        Id = m.Id,
        InstrumentId = m.InstrumentId,
        InstrumentName = m.InstrumentName,
        DisplayCode = m.DisplayCode,
        TencentCodeHint = m.TencentCodeHint,
        EastmoneySecIdHint = m.EastmoneySecIdHint,
        Metric = m.Metric,
        Direction = m.Direction,
        Threshold = m.Threshold,
        CooldownMinutes = m.CooldownMinutes,
        IsEnabled = m.IsEnabled
    };

    public PriceAlertRule ToModel() => new()
    {
        Id = Id,
        InstrumentId = InstrumentId,
        InstrumentName = InstrumentName,
        DisplayCode = DisplayCode,
        TencentCodeHint = TencentCodeHint,
        EastmoneySecIdHint = EastmoneySecIdHint,
        Metric = Metric,
        Direction = Direction,
        Threshold = Threshold,
        CooldownMinutes = Math.Clamp(CooldownMinutes, 1, 1440),
        IsEnabled = IsEnabled
    };
}

public sealed partial class EditableWatchlistSwingViewModel : ObservableObject
{
    private readonly Func<DateOnly> _todayProvider;

    public EditableWatchlistSwingViewModel(Func<DateOnly>? todayProvider = null)
    {
        _todayProvider = todayProvider ?? (() => ChinaTimeHelper.GetChinaDate(DateTimeOffset.UtcNow));
    }

    public InstrumentId Id { get; init; }
    public string Name { get; init; } = "";
    public string DisplayCode { get; init; } = "";

    [ObservableProperty] private string _anchorPriceText = "";
    [ObservableProperty] private string _buyThresholdText = "";
    [ObservableProperty] private string _sellThresholdText = "";
    [ObservableProperty] private string _lastAddDateText = "";
    [ObservableProperty] private string _feePreviewText = "--";

    partial void OnLastAddDateTextChanged(string value) => RefreshFeePreview();

    public void RefreshFeePreview()
    {
        if (DateOnly.TryParseExact(LastAddDateText.Trim(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d))
        {
            var status = FundSwingCalculator.EvaluateSevenDayFeeFree(d, _todayProvider());
            FeePreviewText = status is null
                ? "--"
                : status.IsFeeFree ? $"已满7天 ({status.UnlockDate:MM-dd}起免)" : $"还剩{status.RemainingCalendarDays}天 ({status.UnlockDate:MM-dd}解锁)";
        }
        else
        {
            FeePreviewText = string.IsNullOrWhiteSpace(LastAddDateText) ? "未设" : "格式 yyyy-MM-dd";
        }
    }

    public static EditableWatchlistSwingViewModel FromInstrument(Instrument inst, Func<DateOnly>? todayProvider = null)
    {
        var vm = new EditableWatchlistSwingViewModel(todayProvider)
        {
            Id = inst.Id,
            Name = inst.Name,
            DisplayCode = inst.DisplayCode,
            AnchorPriceText = inst.AnchorPrice?.ToString("0.####", CultureInfo.InvariantCulture) ?? "",
            BuyThresholdText = inst.BuyThresholdPercent?.ToString("0.##", CultureInfo.InvariantCulture) ?? "",
            SellThresholdText = inst.SellThresholdPercent?.ToString("0.##", CultureInfo.InvariantCulture) ?? "",
            LastAddDateText = inst.LastAddPositionDate?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) ?? ""
        };
        vm.RefreshFeePreview();
        return vm;
    }
}

public sealed partial class EditableFundHoldingViewModel : ObservableObject
{
    [ObservableProperty] private string _code = "";
    [ObservableProperty] private string _name = "";
    [ObservableProperty] private string _weightText = "";

    public string? OriginalCode { get; set; }
    public InstrumentId? PreservedInstrumentId { get; set; }
    public string? PreservedTencentCodeHint { get; set; }
    public string? PreservedEastmoneySecIdHint { get; set; }

    public static EditableFundHoldingViewModel FromModel(FundHolding h) => new()
    {
        Code = h.Code,
        OriginalCode = h.Code,
        Name = h.Name,
        WeightText = h.WeightPercent.ToString("0.##", CultureInfo.InvariantCulture),
        PreservedInstrumentId = h.InstrumentId,
        PreservedTencentCodeHint = h.TencentCodeHint,
        PreservedEastmoneySecIdHint = h.EastmoneySecIdHint
    };

    public FundHolding ToModel(decimal weight)
    {
        var trimmedCode = Code.Trim().ToUpperInvariant();
        if (PreservedInstrumentId.HasValue &&
            string.Equals(trimmedCode, OriginalCode?.Trim(), StringComparison.OrdinalIgnoreCase))
        {
            return new FundHolding
            {
                InstrumentId = PreservedInstrumentId.Value,
                Code = trimmedCode,
                Name = string.IsNullOrWhiteSpace(Name) ? trimmedCode : Name.Trim(),
                WeightPercent = weight,
                TencentCodeHint = PreservedTencentCodeHint,
                EastmoneySecIdHint = PreservedEastmoneySecIdHint
            };
        }
        return FundSwingCalculator.CreateHoldingFromCode(trimmedCode, Name, weight);
    }
}

public sealed partial class EditableActiveFundViewModel : ObservableObject
{
    private readonly Func<DateOnly> _todayProvider;

    public EditableActiveFundViewModel(Func<DateOnly>? todayProvider = null)
    {
        _todayProvider = todayProvider ?? (() => ChinaTimeHelper.GetChinaDate(DateTimeOffset.UtcNow));
    }

    public string Id { get; set; } = Guid.NewGuid().ToString("N")[..8];
    [ObservableProperty] private string _name = "";
    [ObservableProperty] private string _fundCode = "";
    [ObservableProperty] private string _positionFactorText = "0.92";
    [ObservableProperty] private bool _isEnabled = true;
    [ObservableProperty] private bool _showInMiniWindow = true;
    [ObservableProperty] private string _anchorNavText = "";
    [ObservableProperty] private string _lastConfirmedNavText = "";
    [ObservableProperty] private string _buyThresholdText = "";
    [ObservableProperty] private string _sellThresholdText = "";
    [ObservableProperty] private string _lastAddDateText = "";
    [ObservableProperty] private string _feePreviewText = "未设";
    [ObservableProperty] private string _officialSyncInfoText = "";
    [ObservableProperty] private string _newHoldingCode = "";
    [ObservableProperty] private string _newHoldingName = "";
    [ObservableProperty] private string _newHoldingWeight = "";

    public decimal? OriginalConfirmedNav { get; set; }
    public DateOnly? LastConfirmedNavDate { get; set; }
    public decimal? LastConfirmedChangePercent { get; set; }
    public bool? IsEtfFeeder { get; set; }
    public bool WasSyncedInSettings { get; set; }
    public string? HoldingsReportDate { get; set; }
    public DateTimeOffset? LastSyncedAt { get; set; }

    public ObservableCollection<EditableFundHoldingViewModel> Holdings { get; } = new();

    partial void OnLastAddDateTextChanged(string value) => RefreshFeePreview();

    public void RefreshFeePreview()
    {
        if (DateOnly.TryParseExact(LastAddDateText.Trim(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d))
        {
            var status = FundSwingCalculator.EvaluateSevenDayFeeFree(d, _todayProvider());
            FeePreviewText = status is null
                ? "未设"
                : status.IsFeeFree ? $"已满7天 ({status.UnlockDate:MM-dd}起免)" : $"还剩{status.RemainingCalendarDays}天 ({status.UnlockDate:MM-dd}解锁)";
        }
        else
        {
            FeePreviewText = string.IsNullOrWhiteSpace(LastAddDateText) ? "未设" : "格式 yyyy-MM-dd";
        }
    }

    public void RefreshOfficialSyncInfo()
    {
        var parts = new List<string>();
        if (!string.IsNullOrWhiteSpace(HoldingsReportDate))
            parts.Add($"持仓季报：{HoldingsReportDate}");
        if (OriginalConfirmedNav.HasValue && LastConfirmedNavDate.HasValue)
        {
            var pctPart = LastConfirmedChangePercent.HasValue
                ? $" ({(LastConfirmedChangePercent.Value > 0m ? "+" : "")}{LastConfirmedChangePercent.Value:0.00}%)"
                : "";
            parts.Add($"官方净值：{OriginalConfirmedNav.Value:0.0000} [{LastConfirmedNavDate.Value:yyyy-MM-dd}]{pctPart}");
        }
        OfficialSyncInfoText = string.Join(" · ", parts);
    }

    public void ApplyOfficialProfile(FundOfficialProfile profile, DateTimeOffset syncedAt)
    {
        if (!string.IsNullOrWhiteSpace(profile.Name))
            Name = profile.Name;
        FundCode = profile.FundCode;
        if (profile.StockPositionRatio.HasValue)
            PositionFactorText = profile.StockPositionRatio.Value.ToString("0.####", CultureInfo.InvariantCulture);
        if (profile.LatestNav.HasValue)
        {
            LastConfirmedNavText = profile.LatestNav.Value.ToString("0.####", CultureInfo.InvariantCulture);
            OriginalConfirmedNav = profile.LatestNav.Value;
        }
        if (profile.LatestNavDate.HasValue)
            LastConfirmedNavDate = profile.LatestNavDate.Value;
        LastConfirmedChangePercent = profile.LatestChangePercent;
        IsEtfFeeder = profile.IsEtfFeeder;
        WasSyncedInSettings = true;
        if (!string.IsNullOrWhiteSpace(profile.HoldingsReportDate))
            HoldingsReportDate = profile.HoldingsReportDate;
        LastSyncedAt = syncedAt;

        Holdings.Clear();
        foreach (var h in profile.TopHoldings)
            Holdings.Add(EditableFundHoldingViewModel.FromModel(h));

        RefreshOfficialSyncInfo();
    }

    public static EditableActiveFundViewModel FromModel(ActiveFundConfig m, Func<DateOnly>? todayProvider = null)
    {
        var vm = new EditableActiveFundViewModel(todayProvider)
        {
            Id = m.Id,
            Name = m.Name,
            FundCode = m.FundCode,
            PositionFactorText = m.PositionFactor.ToString("0.####", CultureInfo.InvariantCulture),
            IsEnabled = m.IsEnabled,
            ShowInMiniWindow = m.ShowInMiniWindow,
            AnchorNavText = m.AnchorNav?.ToString("0.####", CultureInfo.InvariantCulture) ?? "",
            LastConfirmedNavText = m.LastConfirmedNav?.ToString("0.####", CultureInfo.InvariantCulture) ?? "",
            OriginalConfirmedNav = m.LastConfirmedNav,
            LastConfirmedNavDate = m.LastConfirmedNavDate,
            LastConfirmedChangePercent = m.LastConfirmedChangePercent,
            IsEtfFeeder = m.IsEtfFeeder,
            HoldingsReportDate = m.HoldingsReportDate,
            LastSyncedAt = m.LastSyncedAt,
            BuyThresholdText = m.BuyThresholdPercent?.ToString("0.##", CultureInfo.InvariantCulture) ?? "",
            SellThresholdText = m.SellThresholdPercent?.ToString("0.##", CultureInfo.InvariantCulture) ?? "",
            LastAddDateText = m.LastAddPositionDate?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) ?? ""
        };
        foreach (var h in m.Holdings)
        {
            vm.Holdings.Add(EditableFundHoldingViewModel.FromModel(h));
        }
        vm.RefreshFeePreview();
        vm.RefreshOfficialSyncInfo();
        return vm;
    }

    [RelayCommand]
    private void AddHolding()
    {
        if (string.IsNullOrWhiteSpace(NewHoldingCode))
            return;
        if (!decimal.TryParse(NewHoldingWeight.Trim().TrimEnd('%'), NumberStyles.Float, CultureInfo.InvariantCulture, out var w) || w <= 0m)
            return;

        Holdings.Add(new EditableFundHoldingViewModel
        {
            Code = NewHoldingCode.Trim().ToUpperInvariant(),
            Name = string.IsNullOrWhiteSpace(NewHoldingName) ? NewHoldingCode.Trim().ToUpperInvariant() : NewHoldingName.Trim(),
            WeightText = w.ToString("0.##", CultureInfo.InvariantCulture)
        });
        NewHoldingCode = "";
        NewHoldingName = "";
        NewHoldingWeight = "";
    }

    [RelayCommand]
    private void RemoveHolding(EditableFundHoldingViewModel? holding)
    {
        if (holding is not null)
            Holdings.Remove(holding);
    }

    [RelayCommand]
    private void SetAddDateToday()
    {
        LastAddDateText = _todayProvider().ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
    }
}

public sealed partial class SettingsViewModel : ObservableObject
{
    private readonly AppStateCoordinator _coordinator;
    private readonly ThemeManager _themeManager;
    private readonly IAutoStartService _autoStartService;

    // General
    [ObservableProperty] private int _refreshIntervalSeconds = 10;
    [ObservableProperty] private ThemeMode _themeMode = ThemeMode.Dark;
    [ObservableProperty] private ColorScheme _colorScheme = ColorScheme.ChinaRedUpGreenDown;
    [ObservableProperty] private string _primaryProvider = "Eastmoney";
    [ObservableProperty] private bool _minimizeToTray = true;
    [ObservableProperty] private bool _closeToTray = true;
    [ObservableProperty] private bool _showQuoteInTrayTooltip = false;
    [ObservableProperty] private bool _enableAnimations = true;
    [ObservableProperty] private bool _enableReminderSound = false;
    [ObservableProperty] private bool _enableFullScreenOverlayForStrong = false;
    [ObservableProperty] private bool _autoStartEnabled = false;
    [ObservableProperty] private RepeatMode _defaultCalendarMode = RepeatMode.FundTradingDays;
    [ObservableProperty] private double _miniWindowOpacity = 0.94;
    [ObservableProperty] private bool _enableSwingClosingReminder = true;
    [ObservableProperty] private string _swingClosingHour = "14";
    [ObservableProperty] private string _swingClosingMinute = "40";

    // Calendar inputs
    [ObservableProperty] private string _newHolidayDateText = "";
    [ObservableProperty] private string _newOpenDateText = "";
    [ObservableProperty] private string _calendarCoverageText = "";
    [ObservableProperty] private string _todayCalendarStatusText = "";

    // New Price Alert inputs
    [ObservableProperty] private Instrument? _newAlertInstrument;
    [ObservableProperty] private AlertMetric _newAlertMetric = AlertMetric.ChangePercent;
    [ObservableProperty] private AlertDirection _newAlertDirection = AlertDirection.CrossBelow;
    [ObservableProperty] private string _newAlertThresholdText = "-2.0";
    [ObservableProperty] private int _newAlertCooldown = 10;

    // Status
    [ObservableProperty] private string _statusMessage = "";
    [ObservableProperty] private string _configPathText = "";
    [ObservableProperty] private string _quickImportFundCode = "";
    [ObservableProperty] private bool _isSyncingFund;

    public ObservableCollection<EditableReminderRuleViewModel> ReminderRules { get; } = new();
    public ObservableCollection<EditablePriceAlertViewModel> PriceAlerts { get; } = new();
    public ObservableCollection<EditableWatchlistSwingViewModel> WatchlistSwings { get; } = new();
    public ObservableCollection<EditableActiveFundViewModel> ActiveFunds { get; } = new();
    public ObservableCollection<Instrument> AvailableInstruments { get; } = new();
    public ObservableCollection<TargetInstrumentOption> TargetInstrumentOptions { get; } = new();
    public ObservableCollection<string> CustomHolidayDates { get; } = new();
    public ObservableCollection<string> CustomOpenDates { get; } = new();
    public ObservableCollection<ProviderHealthSnapshot> ProviderHealthList { get; } = new();

    public IReadOnlyList<string> Hours { get; } = Enumerable.Range(0, 24).Select(h => h.ToString("00")).ToList();
    public IReadOnlyList<string> Minutes { get; } = Enumerable.Range(0, 60).Select(m => m.ToString("00")).ToList();
    public IReadOnlyList<ThemeMode> ThemeModes { get; } = [ThemeMode.Dark, ThemeMode.Light];
    public IReadOnlyList<ColorScheme> ColorSchemes { get; } = [ColorScheme.ChinaRedUpGreenDown, ColorScheme.InternationalGreenUpRedDown];
    public IReadOnlyList<string> Providers { get; } = ["Eastmoney", "Tencent"];
    public IReadOnlyList<RepeatMode> RepeatModes { get; } = [RepeatMode.FundTradingDays, RepeatMode.Weekdays, RepeatMode.EveryDay];
    public IReadOnlyList<ReminderStrength> Strengths { get; } = [ReminderStrength.Normal, ReminderStrength.Strong];
    public IReadOnlyList<AlertMetric> AlertMetrics { get; } = [AlertMetric.Price, AlertMetric.ChangePercent];
    public IReadOnlyList<AlertDirection> AlertDirections { get; } = [AlertDirection.CrossAbove, AlertDirection.CrossBelow];

    public event Action? CloseRequested;
    public event Action<ReminderStrength>? TestReminderRequested;
    public event Action? TestSwingReminderRequested;
    public event Action? OpenUpdatesRequested;

    public SettingsViewModel(
        AppStateCoordinator coordinator,
        ThemeManager themeManager,
        IAutoStartService autoStartService)
    {
        _coordinator = coordinator;
        _themeManager = themeManager;
        _autoStartService = autoStartService;
        LoadFromCurrentSettings();
    }

    public void LoadFromCurrentSettings()
    {
        var s = _coordinator.Settings;
        RefreshIntervalSeconds = s.RefreshIntervalSeconds;
        ThemeMode = s.ThemeMode;
        ColorScheme = s.ColorScheme;
        PrimaryProvider = s.PrimaryProvider;
        MinimizeToTray = s.MinimizeToTray;
        CloseToTray = s.CloseToTray;
        ShowQuoteInTrayTooltip = s.ShowQuoteInTrayTooltip;
        EnableAnimations = s.EnableAnimations;
        EnableReminderSound = s.EnableReminderSound;
        EnableFullScreenOverlayForStrong = s.EnableFullScreenOverlayForStrong;
        AutoStartEnabled = _autoStartService.IsEnabled();
        DefaultCalendarMode = s.DefaultCalendarMode;
        MiniWindowOpacity = s.MiniWindowOpacity;
        EnableSwingClosingReminder = s.EnableSwingClosingReminder;
        SwingClosingHour = s.SwingClosingReminderTime.Hour.ToString("00");
        SwingClosingMinute = s.SwingClosingReminderTime.Minute.ToString("00");

        ConfigPathText = _coordinator.SettingsFilePath;

        AvailableInstruments.Clear();
        WatchlistSwings.Clear();
        TargetInstrumentOptions.Clear();
        TargetInstrumentOptions.Add(new TargetInstrumentOption("", "不关联特定标的"));
        var seenOptionKeys = new HashSet<string>(StringComparer.Ordinal) { "" };
        foreach (var w in s.Watchlist)
        {
            AvailableInstruments.Add(w);
            WatchlistSwings.Add(EditableWatchlistSwingViewModel.FromInstrument(w, _coordinator.GetTodayChinaDate));
            if (seenOptionKeys.Add(w.Id.CanonicalKey))
                TargetInstrumentOptions.Add(new TargetInstrumentOption(w.Id.CanonicalKey, $"{w.Name} ({w.DisplayCode})"));
        }

        ActiveFunds.Clear();
        foreach (var f in s.ActiveFunds)
            ActiveFunds.Add(EditableActiveFundViewModel.FromModel(f, _coordinator.GetTodayChinaDate));
        // Preserve target options for existing reminder rules even if the instrument was removed from Watchlist
        var catalog = DefaultPresets.CreateFullCatalog();
        foreach (var r in s.ReminderRules.Where(x => x.TargetInstrumentId.HasValue))
        {
            var id = r.TargetInstrumentId!.Value;
            if (seenOptionKeys.Add(id.CanonicalKey))
            {
                var known = catalog.FirstOrDefault(c => c.Id == id);
                var label = known is not null ? $"{known.Name} ({known.DisplayCode}) [未在自选]" : $"{id.Code} [未在自选]";
                TargetInstrumentOptions.Add(new TargetInstrumentOption(id.CanonicalKey, label));
            }
        }
        NewAlertInstrument = AvailableInstruments.FirstOrDefault();

        ReminderRules.Clear();
        foreach (var r in s.ReminderRules)
            ReminderRules.Add(EditableReminderRuleViewModel.FromModel(r));

        PriceAlerts.Clear();
        foreach (var a in s.PriceAlerts)
            PriceAlerts.Add(EditablePriceAlertViewModel.FromModel(a));

        CustomHolidayDates.Clear();
        foreach (var d in s.CustomHolidayDates.OrderBy(x => x))
            CustomHolidayDates.Add(d.ToString("yyyy-MM-dd"));

        CustomOpenDates.Clear();
        foreach (var d in s.CustomOpenDates.OrderBy(x => x))
            CustomOpenDates.Add(d.ToString("yyyy-MM-dd"));

        var cov = _coordinator.CalendarCoverage;
        CalendarCoverageText = $"验证覆盖区间：{cov.VerifiedFrom:yyyy-MM-dd} 至 {cov.VerifiedTo:yyyy-MM-dd}\n{cov.SourceNote}";
        var todayEval = _coordinator.EvaluateTodayCalendar();
        TodayCalendarStatusText = $"今日（{todayEval.Date:yyyy-MM-dd}）：{(todayEval.IsTradingDay ? "开放/执行提醒" : "休市/跳过提醒")} — {todayEval.Description}";

        RefreshProviderHealth();
    }

    [RelayCommand]
    private void RefreshProviderHealth()
    {
        ProviderHealthList.Clear();
        foreach (var h in _coordinator.GetProviderHealth())
            ProviderHealthList.Add(h);
    }

    [RelayCommand]
    private void AddReminderRule()
    {
        ReminderRules.Add(new EditableReminderRuleViewModel
        {
            Name = "",
            TargetInstrumentKey = "",
            TriggerHour = "14",
            TriggerMinute = "50",
            CutoffHour = "15",
            CutoffMinute = "00",
            RepeatMode = DefaultCalendarMode,
            Strength = ReminderStrength.Normal,
            IsEnabled = true
        });
    }

    [RelayCommand]
    private void RemoveReminderRule(EditableReminderRuleViewModel? rule)
    {
        if (rule is not null)
            ReminderRules.Remove(rule);
    }

    [RelayCommand]
    private void AddPriceAlert()
    {
        if (NewAlertInstrument is null)
        {
            StatusMessage = "请先选择一个自选标的。";
            return;
        }
        if (!decimal.TryParse(NewAlertThresholdText.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var threshold))
        {
            StatusMessage = "阈值格式无效，请输入有效数字（如 3500 或 -2.5）。";
            return;
        }

        PriceAlerts.Add(new EditablePriceAlertViewModel
        {
            InstrumentId = NewAlertInstrument.Id,
            InstrumentName = NewAlertInstrument.Name,
            DisplayCode = NewAlertInstrument.DisplayCode,
            TencentCodeHint = NewAlertInstrument.TencentCodeHint,
            EastmoneySecIdHint = NewAlertInstrument.EastmoneySecIdHint,
            Metric = NewAlertMetric,
            Direction = NewAlertDirection,
            Threshold = threshold,
            CooldownMinutes = Math.Clamp(NewAlertCooldown, 1, 1440),
            IsEnabled = true
        });
        StatusMessage = $"已添加预警：{NewAlertInstrument.Name}（点击保存后生效）";
    }

    [RelayCommand]
    private void RemovePriceAlert(EditablePriceAlertViewModel? rule)
    {
        if (rule is not null)
        {
            PriceAlerts.Remove(rule);
            _coordinator.ResetPriceAlertState(rule.Id);
        }
    }

    [RelayCommand]
    private void AddCustomHoliday()
    {
        if (DateOnly.TryParseExact(NewHolidayDateText.Trim(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d))
        {
            var s = d.ToString("yyyy-MM-dd");
            if (!CustomHolidayDates.Contains(s))
                CustomHolidayDates.Add(s);
            NewHolidayDateText = "";
            StatusMessage = $"已添加自定义休市日 {s}";
        }
        else
        {
            StatusMessage = "日期格式请使用 yyyy-MM-dd（例如 2026-12-25）。";
        }
    }

    [RelayCommand]
    private void RemoveCustomHoliday(string? dateStr)
    {
        if (!string.IsNullOrWhiteSpace(dateStr))
            CustomHolidayDates.Remove(dateStr);
    }

    [RelayCommand]
    private void AddCustomOpenDay()
    {
        if (DateOnly.TryParseExact(NewOpenDateText.Trim(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d))
        {
            var s = d.ToString("yyyy-MM-dd");
            if (!CustomOpenDates.Contains(s))
                CustomOpenDates.Add(s);
            NewOpenDateText = "";
            StatusMessage = $"已添加自定义开放日 {s}";
        }
        else
        {
            StatusMessage = "日期格式请使用 yyyy-MM-dd。";
        }
    }

    [RelayCommand]
    private void RemoveCustomOpenDay(string? dateStr)
    {
        if (!string.IsNullOrWhiteSpace(dateStr))
            CustomOpenDates.Remove(dateStr);
    }

    [RelayCommand]
    private void TestNormalReminder() => TestReminderRequested?.Invoke(ReminderStrength.Normal);

    [RelayCommand]
    private void TestStrongReminder() => TestReminderRequested?.Invoke(ReminderStrength.Strong);

    [RelayCommand]
    private void OpenUpdates() => OpenUpdatesRequested?.Invoke();

    [RelayCommand]
    private void OpenConfigFolder()
    {
        var dir = Path.GetDirectoryName(_coordinator.SettingsFilePath);
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
            Process.Start(new ProcessStartInfo("explorer.exe", dir) { UseShellExecute = true });
        }
    }

    [RelayCommand]
    private async Task ExportConfigAsync()
    {
        var dlg = new Microsoft.Win32.SaveFileDialog
        {
            Title = "导出青菜盯盘配置",
            Filter = "JSON 配置文件 (*.json)|*.json",
            FileName = $"MarketWatch-config-{DateTime.Now:yyyyMMdd}.json"
        };
        if (dlg.ShowDialog() == true)
        {
            await _coordinator.ExportSettingsAsync(dlg.FileName);
            StatusMessage = $"已导出配置至：{dlg.FileName}";
        }
    }

    [RelayCommand]
    private async Task ImportConfigAsync()
    {
        var dlg = new Microsoft.Win32.OpenFileDialog
        {
            Title = "导入青菜盯盘配置",
            Filter = "JSON 配置文件 (*.json)|*.json"
        };
        if (dlg.ShowDialog() == true)
        {
            try
            {
                await _coordinator.ImportSettingsAsync(dlg.FileName);
                LoadFromCurrentSettings();
                _themeManager.Apply(ThemeMode, ColorScheme);
                StatusMessage = "配置导入成功并已立即生效。";
            }
            catch (Exception ex)
            {
                StatusMessage = $"导入失败：{ex.Message}";
            }
        }
    }

    [RelayCommand]
    private void TestSwingReminder() => TestSwingReminderRequested?.Invoke();

    [RelayCommand]
    private void AddActiveFund()
    {
        ActiveFunds.Add(new EditableActiveFundViewModel(_coordinator.GetTodayChinaDate)
        {
            Name = "",
            FundCode = "",
            PositionFactorText = "0.92",
            BuyThresholdText = "-3.5",
            SellThresholdText = "6.0",
            IsEnabled = true,
            ShowInMiniWindow = true
        });
        StatusMessage = "已新增空白主动基金，请录入基金名称与前几大重仓股代码及权重，然后保存。";
    }

    [RelayCommand]
    private void AddHuaAnGoldSampleFund()
    {
        if (ActiveFunds.Any(f => string.Equals(f.FundCode.Trim(), "000217", StringComparison.OrdinalIgnoreCase)))
        {
            StatusMessage = "列表中已存在“华安黄金ETF联接C (000217)”。";
            return;
        }
        ActiveFunds.Add(EditableActiveFundViewModel.FromModel(FundSwingCalculator.CreateHuaAnGoldEtfFeederCPreset(), _coordinator.GetTodayChinaDate));
        StatusMessage = "已导入“华安黄金ETF联接C (000217)”（穿透跟踪 518880 黄金ETF华安），点击“保存并生效”即可开始实时推算。";
    }

    [RelayCommand]
    private void AddPenghuaSampleFund()
    {
        if (ActiveFunds.Any(f => string.Equals(f.FundCode.Trim(), "016530", StringComparison.OrdinalIgnoreCase)
                                 || string.Equals(f.Name.Trim(), "鹏华碳中和", StringComparison.OrdinalIgnoreCase)))
        {
            StatusMessage = "列表中已存在“鹏华碳中和 (016530)”。";
            return;
        }
        ActiveFunds.Add(EditableActiveFundViewModel.FromModel(FundSwingCalculator.CreatePenghuaCarbonNeutralityPreset(), _coordinator.GetTodayChinaDate));
        StatusMessage = "已导入“鹏华碳中和”前 10 重仓股示例（58.62%），点击“保存并生效”即可开始实时推算。";
    }

    [RelayCommand]
    private async Task ImportFundByCodeAsync()
    {
        if (IsSyncingFund)
            return;

        var code = QuickImportFundCode.Trim();
        if (!FundSwingCalculator.IsValidSixDigitFundCode(code))
        {
            StatusMessage = "请输入 6 位数字基金代码（例如 016530 或 016531）。";
            return;
        }

        IsSyncingFund = true;
        StatusMessage = $"正在拉取基金 {code} 的前10重仓、股票仓位与官方确认净值...";
        try
        {
            var profile = await _coordinator.FetchFundProfileAsync(code);
            var existing = ActiveFunds.FirstOrDefault(f =>
                string.Equals(f.FundCode.Trim(), profile.FundCode, StringComparison.OrdinalIgnoreCase));

            if (existing is not null)
            {
                existing.ApplyOfficialProfile(profile, _coordinator.UtcNow);
                StatusMessage = $"已更新「{profile.Name} ({profile.FundCode})」前{profile.TopHoldings.Count}重仓与官方净值，请点击“保存并生效”。";
            }
            else
            {
                var created = new EditableActiveFundViewModel(_coordinator.GetTodayChinaDate)
                {
                    IsEnabled = true,
                    ShowInMiniWindow = true
                };
                created.ApplyOfficialProfile(profile, _coordinator.UtcNow);
                ActiveFunds.Add(created);
                StatusMessage = $"已拉取「{profile.Name} ({profile.FundCode})」前{profile.TopHoldings.Count}重仓（仓位 {(profile.StockPositionRatio ?? 0.92m) * 100m:0.##}%），请点击“保存并生效”。";
            }
            QuickImportFundCode = "";
        }
        catch (Exception ex)
        {
            StatusMessage = $"拉取失败：{ex.Message}";
        }
        finally
        {
            IsSyncingFund = false;
        }
    }

    [RelayCommand]
    private async Task SyncActiveFundOfficialAsync(EditableActiveFundViewModel? fund)
    {
        if (fund is null || IsSyncingFund)
            return;

        var code = fund.FundCode.Trim();
        if (!FundSwingCalculator.IsValidSixDigitFundCode(code))
        {
            StatusMessage = "请先填写 6 位数字基金代码（如 016530），再点击同步。";
            return;
        }

        IsSyncingFund = true;
        StatusMessage = $"正在同步 {code} 的官方前10重仓、股票仓位与最新净值...";
        try
        {
            var profile = await _coordinator.FetchFundProfileAsync(code);
            fund.ApplyOfficialProfile(profile, _coordinator.UtcNow);
            StatusMessage = $"已同步「{profile.Name} ({profile.FundCode})」前{profile.TopHoldings.Count}重仓与官方净值，点击“保存并生效”即可应用。";
        }
        catch (Exception ex)
        {
            StatusMessage = $"同步失败：{ex.Message}";
        }
        finally
        {
            IsSyncingFund = false;
        }
    }

    [RelayCommand]
    private void RemoveActiveFund(EditableActiveFundViewModel? fund)
    {
        if (fund is not null)
        {
            ActiveFunds.Remove(fund);
        }
    }

    [RelayCommand]
    private void SetWatchlistAddDateToday(EditableWatchlistSwingViewModel? row)
    {
        if (row is not null)
        {
            row.LastAddDateText = _coordinator.GetTodayChinaDate().ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        }
    }

    [RelayCommand]
    private async Task SaveAsync()
    {
        try
        {
            var builtRules = ReminderRules.Select(r => r.ToModel(EnableFullScreenOverlayForStrong, EnableReminderSound)).ToList();
            if (!ReminderRuleValidator.ValidateRules(builtRules, out var ruleError))
            {
                StatusMessage = ruleError ?? "提醒规则时间设置无效，请检查。";
                return;
            }

            var swH = int.TryParse(SwingClosingHour, out var sh) ? Math.Clamp(sh, 0, 23) : 14;
            var swM = int.TryParse(SwingClosingMinute, out var sm) ? Math.Clamp(sm, 0, 59) : 40;
            var swingTime = new TimeOnly(swH, swM);
            if (swingTime >= new TimeOnly(15, 0))
            {
                StatusMessage = "尾盘波段提醒时间必须早于 15:00 截止时间（建议 14:40）。";
                return;
            }

            // Validate watchlist swing edits
            var swingById = new Dictionary<InstrumentId, (decimal? Anchor, decimal? Buy, decimal? Sell, DateOnly? AddDate)>();
            foreach (var row in WatchlistSwings)
            {
                if (!TryParseOptionalDecimal(row.AnchorPriceText, out var anchor) || (anchor.HasValue && anchor.Value <= 0m))
                {
                    StatusMessage = $"「{row.Name}」基准点位格式无效，需大于 0 或留空。";
                    return;
                }
                if (!TryParseOptionalDecimal(row.BuyThresholdText, out var buyTh) ||
                    !TryParseOptionalDecimal(row.SellThresholdText, out var sellTh))
                {
                    StatusMessage = $"「{row.Name}」买卖阈值格式无效（例如买入 -3.5、卖出 6.0）。";
                    return;
                }
                if (buyTh.HasValue && sellTh.HasValue && buyTh.Value >= sellTh.Value)
                {
                    StatusMessage = $"「{row.Name}」买入阈值必须小于卖出阈值。";
                    return;
                }
                if (!TryParseOptionalDate(row.LastAddDateText, out var addDate))
                {
                    StatusMessage = $"「{row.Name}」最近加仓日期需为 yyyy-MM-dd 格式或留空。";
                    return;
                }
                swingById[row.Id] = (anchor, buyTh, sellTh, addDate);
            }

            // Validate & build Active Funds
            var builtFundsWithMeta = new List<(ActiveFundConfig Config, bool NavUnchanged, bool WasSyncedInSettings)>();
            foreach (var f in ActiveFunds)
            {
                var fname = f.Name.Trim();
                if (string.IsNullOrWhiteSpace(fname))
                {
                    StatusMessage = "请为每只主动基金填写名称（或删除空白基金）。";
                    return;
                }
                if (!decimal.TryParse(f.PositionFactorText.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var factor) || factor < 0.10m || factor > 1.50m)
                {
                    StatusMessage = $"基金「{fname}」仓位系数需在 0.10 ~ 1.50 之间（默认 0.92）。";
                    return;
                }
                if (!TryParseOptionalDecimal(f.AnchorNavText, out var anchorNav) || (anchorNav.HasValue && anchorNav.Value <= 0m) ||
                    !TryParseOptionalDecimal(f.LastConfirmedNavText, out var confirmedNav) || (confirmedNav.HasValue && confirmedNav.Value <= 0m))
                {
                    StatusMessage = $"基金「{fname}」基准净值或昨确认净值格式无效。";
                    return;
                }
                if (!TryParseOptionalDecimal(f.BuyThresholdText, out var buyTh) ||
                    !TryParseOptionalDecimal(f.SellThresholdText, out var sellTh))
                {
                    StatusMessage = $"基金「{fname}」买卖阈值格式无效。";
                    return;
                }
                if (buyTh.HasValue && sellTh.HasValue && buyTh.Value >= sellTh.Value)
                {
                    StatusMessage = $"基金「{fname}」买入阈值必须小于卖出阈值。";
                    return;
                }
                if (!TryParseOptionalDate(f.LastAddDateText, out var addDate))
                {
                    StatusMessage = $"基金「{fname}」最近加仓日期需为 yyyy-MM-dd 格式或留空。";
                    return;
                }

                var holdings = new List<FundHolding>();
                foreach (var h in f.Holdings)
                {
                    if (string.IsNullOrWhiteSpace(h.Code))
                        continue;
                    if (!decimal.TryParse(h.WeightText.Trim().TrimEnd('%'), NumberStyles.Float, CultureInfo.InvariantCulture, out var w) || w <= 0m)
                    {
                        StatusMessage = $"基金「{fname}」重仓股 {h.Code} 的权重必须大于 0。";
                        return;
                    }
                    holdings.Add(h.ToModel(w));
                }

                if (holdings.Count == 0)
                {
                    StatusMessage = $"基金「{fname}」请至少添加 1 只核心重仓股及权重。";
                    return;
                }

                var navUnchanged = confirmedNav == f.OriginalConfirmedNav;
                builtFundsWithMeta.Add((new ActiveFundConfig
                {
                    Id = f.Id,
                    Name = fname,
                    FundCode = f.FundCode.Trim(),
                    PositionFactor = factor,
                    IsEnabled = f.IsEnabled,
                    ShowInMiniWindow = f.ShowInMiniWindow,
                    AnchorNav = anchorNav,
                    LastConfirmedNav = confirmedNav,
                    LastConfirmedNavDate = navUnchanged ? f.LastConfirmedNavDate : null,
                    LastConfirmedChangePercent = navUnchanged ? f.LastConfirmedChangePercent : null,
                    IsEtfFeeder = f.IsEtfFeeder,
                    HoldingsReportDate = f.HoldingsReportDate,
                    LastSyncedAt = f.LastSyncedAt,
                    BuyThresholdPercent = buyTh,
                    SellThresholdPercent = sellTh,
                    LastAddPositionDate = addDate,
                    Holdings = holdings
                }, navUnchanged, f.WasSyncedInSettings));
            }

            var holidays = CustomHolidayDates
                .Select(x => DateOnly.ParseExact(x, "yyyy-MM-dd", CultureInfo.InvariantCulture))
                .ToList();
            var openDays = CustomOpenDates
                .Select(x => DateOnly.ParseExact(x, "yyyy-MM-dd", CultureInfo.InvariantCulture))
                .ToList();

            var prevProvider = _coordinator.Settings.PrimaryProvider;
            var prevHoldingKeys = _coordinator.Settings.ActiveFunds
                .SelectMany(x => x.Holdings.Select(h => h.InstrumentId.CanonicalKey))
                .OrderBy(k => k, StringComparer.Ordinal)
                .ToList();
            var newHoldingKeys = builtFundsWithMeta
                .SelectMany(x => x.Config.Holdings.Select(h => h.InstrumentId.CanonicalKey))
                .OrderBy(k => k, StringComparer.Ordinal)
                .ToList();
            var needRefresh = !string.Equals(prevProvider, PrimaryProvider, StringComparison.OrdinalIgnoreCase)
                              || builtFundsWithMeta.Count != _coordinator.Settings.ActiveFunds.Count
                              || !prevHoldingKeys.SequenceEqual(newHoldingKeys, StringComparer.Ordinal);

            await _coordinator.UpdateSettingsAsync(s =>
            {
                s.RefreshIntervalSeconds = Math.Clamp(RefreshIntervalSeconds, 5, 60);
                s.ThemeMode = ThemeMode;
                s.ColorScheme = ColorScheme;
                s.PrimaryProvider = PrimaryProvider;
                s.MinimizeToTray = MinimizeToTray;
                s.CloseToTray = CloseToTray;
                s.ShowQuoteInTrayTooltip = ShowQuoteInTrayTooltip;
                s.EnableAnimations = EnableAnimations;
                s.EnableReminderSound = EnableReminderSound;
                s.EnableFullScreenOverlayForStrong = EnableFullScreenOverlayForStrong;
                s.AutoStartEnabled = AutoStartEnabled;
                s.DefaultCalendarMode = DefaultCalendarMode;
                s.MiniWindowOpacity = Math.Clamp(MiniWindowOpacity, 0.55, 1.0);
                s.EnableSwingClosingReminder = EnableSwingClosingReminder;
                s.SwingClosingReminderTime = swingTime;
                foreach (var w in s.Watchlist)
                {
                    if (swingById.TryGetValue(w.Id, out var sw))
                    {
                        w.AnchorPrice = sw.Anchor;
                        w.BuyThresholdPercent = sw.Buy;
                        w.SellThresholdPercent = sw.Sell;
                        w.LastAddPositionDate = sw.AddDate;
                    }
                }

                // Merge against latest live ActiveFunds so background post-close NAV syncs while Settings was open are never overwritten
                var liveFundsById = s.ActiveFunds.ToDictionary(x => x.Id, StringComparer.Ordinal);
                var mergedFunds = new List<ActiveFundConfig>(builtFundsWithMeta.Count);
                foreach (var (built, navUnchanged, wasSyncedInSettings) in builtFundsWithMeta)
                {
                    var candidate = built.Clone();
                    if (!wasSyncedInSettings &&
                        navUnchanged &&
                        liveFundsById.TryGetValue(candidate.Id, out var live) &&
                        string.Equals(live.FundCode.Trim(), candidate.FundCode.Trim(), StringComparison.OrdinalIgnoreCase))
                    {
                        var liveIsNewerBySync = live.LastSyncedAt.HasValue &&
                                                (!candidate.LastSyncedAt.HasValue || live.LastSyncedAt.Value > candidate.LastSyncedAt.Value);
                        var liveIsNewerByDate = live.LastConfirmedNavDate.HasValue &&
                                                (!candidate.LastConfirmedNavDate.HasValue || live.LastConfirmedNavDate.Value > candidate.LastConfirmedNavDate.Value);
                        if (liveIsNewerBySync || liveIsNewerByDate)
                        {
                            candidate.LastConfirmedNav = live.LastConfirmedNav;
                            candidate.LastConfirmedNavDate = live.LastConfirmedNavDate;
                            candidate.LastConfirmedChangePercent = live.LastConfirmedChangePercent;
                            candidate.LastSyncedAt = live.LastSyncedAt;
                        }
                        if (!candidate.IsEtfFeeder.HasValue && live.IsEtfFeeder.HasValue)
                        {
                            candidate.IsEtfFeeder = live.IsEtfFeeder;
                        }
                    }
                    mergedFunds.Add(candidate);
                }

                s.ActiveFunds = mergedFunds;
                s.ReminderRules = builtRules;
                s.PriceAlerts = PriceAlerts.Select(a => a.ToModel()).ToList();
                s.CustomHolidayDates = holidays;
                s.CustomOpenDates = openDays;
            }, triggerImmediateRefresh: needRefresh);

            _autoStartService.SetEnabled(AutoStartEnabled);
            _themeManager.Apply(ThemeMode, ColorScheme);

            StatusMessage = "设置已保存。";
            CloseRequested?.Invoke();
        }
        catch (Exception ex)
        {
            StatusMessage = $"保存失败：{ex.Message}";
        }
    }

    private static bool TryParseOptionalDecimal(string? text, out decimal? value)
    {
        value = null;
        if (string.IsNullOrWhiteSpace(text))
            return true;
        if (decimal.TryParse(text.Trim().TrimEnd('%'), NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed))
        {
            value = parsed;
            return true;
        }
        return false;
    }

    private static bool TryParseOptionalDate(string? text, out DateOnly? value)
    {
        value = null;
        if (string.IsNullOrWhiteSpace(text))
            return true;
        if (DateOnly.TryParseExact(text.Trim(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed))
        {
            value = parsed;
            return true;
        }
        return false;
    }

    [RelayCommand]
    private void Cancel() => CloseRequested?.Invoke();
}
