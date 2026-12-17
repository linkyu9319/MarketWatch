using MarketWatch.Core.Services;

namespace MarketWatch.Core.Models;

public sealed class AppSettings
{
    public int SchemaVersion { get; set; } = 1;
    public int RefreshIntervalSeconds { get; set; } = 10;
    public ThemeMode ThemeMode { get; set; } = ThemeMode.Dark;
    public ColorScheme ColorScheme { get; set; } = ColorScheme.ChinaRedUpGreenDown;
    public bool MinimizeToTray { get; set; } = true;
    public bool CloseToTray { get; set; } = true;
    public bool ShowQuoteInTrayTooltip { get; set; } = false;
    public bool TopMostMainWindow { get; set; } = false;
    public bool EnableAnimations { get; set; } = true;
    public bool EnableReminderSound { get; set; } = false;
    public bool EnableFullScreenOverlayForStrong { get; set; } = false;
    public bool AutoStartEnabled { get; set; } = false;
    public RepeatMode DefaultCalendarMode { get; set; } = RepeatMode.FundTradingDays;
    public string PrimaryProvider { get; set; } = "Eastmoney";

    public double WindowWidth { get; set; } = 820;
    public double WindowHeight { get; set; } = 540;
    public bool MiniWindowVisible { get; set; } = false;
    public double? MiniWindowLeft { get; set; }
    public double? MiniWindowTop { get; set; }
    public double MiniWindowOpacity { get; set; } = 0.94;
    public bool EnableSwingClosingReminder { get; set; } = true;
    public TimeOnly SwingClosingReminderTime { get; set; } = new(14, 40);

    public List<Instrument> Watchlist { get; set; } = new();
    public List<ActiveFundConfig> ActiveFunds { get; set; } = new();
    public List<ReminderRule> ReminderRules { get; set; } = new();
    public List<PriceAlertRule> PriceAlerts { get; set; } = new();
    public List<DateOnly> CustomHolidayDates { get; set; } = new();
    public List<DateOnly> CustomOpenDates { get; set; } = new();

    public void ValidateStructure()
    {
        if (!Enum.IsDefined(ThemeMode))
            throw new InvalidDataException($"配置项 ThemeMode 值无效：{ThemeMode}");
        if (!Enum.IsDefined(ColorScheme))
            throw new InvalidDataException($"配置项 ColorScheme 值无效：{ColorScheme}");
        if (!Enum.IsDefined(DefaultCalendarMode))
            throw new InvalidDataException($"配置项 DefaultCalendarMode 值无效：{DefaultCalendarMode}");

        if (Watchlist is not null)
        {
            for (var i = 0; i < Watchlist.Count; i++)
            {
                var item = Watchlist[i];
                if (item is null)
                    throw new InvalidDataException($"配置项 watchlist[{i}] 不能为空（null）。");
                if (!Enum.IsDefined(item.Id.Market) || !Enum.IsDefined(item.Id.AssetType) || string.IsNullOrWhiteSpace(item.Id.Code))
                    throw new InvalidDataException($"配置项 watchlist[{i}] 包含无效的标的标识。");
                if (item.AnchorPrice.HasValue && !FundSwingCalculator.IsValidPriceOrNav(item.AnchorPrice.Value))
                    throw new InvalidDataException($"配置项 watchlist[{i}].anchorPrice 数值超出有效范围（{FundSwingCalculator.MinValidPriceOrNav} ~ {FundSwingCalculator.MaxValidPriceOrNav}）：{item.AnchorPrice.Value}");
                if (item.BuyThresholdPercent.HasValue && !FundSwingCalculator.IsValidThresholdPercent(item.BuyThresholdPercent.Value))
                    throw new InvalidDataException($"配置项 watchlist[{i}].buyThresholdPercent 数值超出有效范围：{item.BuyThresholdPercent.Value}");
                if (item.SellThresholdPercent.HasValue && !FundSwingCalculator.IsValidThresholdPercent(item.SellThresholdPercent.Value))
                    throw new InvalidDataException($"配置项 watchlist[{i}].sellThresholdPercent 数值超出有效范围：{item.SellThresholdPercent.Value}");
                if (item.LastAddPositionDate.HasValue && !FundSwingCalculator.IsValidAddPositionDate(item.LastAddPositionDate.Value))
                    throw new InvalidDataException($"配置项 watchlist[{i}].lastAddPositionDate 日期超出有效范围（{FundSwingCalculator.MinSupportedAddPositionDate:yyyy-MM-dd} ~ {FundSwingCalculator.MaxSupportedAddPositionDate:yyyy-MM-dd}）：{item.LastAddPositionDate.Value:yyyy-MM-dd}");
            }
        }

        if (ActiveFunds is not null)
        {
            for (var i = 0; i < ActiveFunds.Count; i++)
            {
                var fund = ActiveFunds[i];
                if (fund is null)
                    throw new InvalidDataException($"配置项 activeFunds[{i}] 不能为空（null）。");
                if (fund.AnchorNav.HasValue && !FundSwingCalculator.IsValidPriceOrNav(fund.AnchorNav.Value))
                    throw new InvalidDataException($"配置项 activeFunds[{i}].anchorNav 数值超出有效范围（{FundSwingCalculator.MinValidPriceOrNav} ~ {FundSwingCalculator.MaxValidPriceOrNav}）：{fund.AnchorNav.Value}");
                if (fund.LastConfirmedNav.HasValue && !FundSwingCalculator.IsValidPriceOrNav(fund.LastConfirmedNav.Value))
                    throw new InvalidDataException($"配置项 activeFunds[{i}].lastConfirmedNav 数值超出有效范围（{FundSwingCalculator.MinValidPriceOrNav} ~ {FundSwingCalculator.MaxValidPriceOrNav}）：{fund.LastConfirmedNav.Value}");
                if (fund.BuyThresholdPercent.HasValue && !FundSwingCalculator.IsValidThresholdPercent(fund.BuyThresholdPercent.Value))
                    throw new InvalidDataException($"配置项 activeFunds[{i}].buyThresholdPercent 数值超出有效范围：{fund.BuyThresholdPercent.Value}");
                if (fund.SellThresholdPercent.HasValue && !FundSwingCalculator.IsValidThresholdPercent(fund.SellThresholdPercent.Value))
                    throw new InvalidDataException($"配置项 activeFunds[{i}].sellThresholdPercent 数值超出有效范围：{fund.SellThresholdPercent.Value}");
                if (fund.LastAddPositionDate.HasValue && !FundSwingCalculator.IsValidAddPositionDate(fund.LastAddPositionDate.Value))
                    throw new InvalidDataException($"配置项 activeFunds[{i}].lastAddPositionDate 日期超出有效范围（{FundSwingCalculator.MinSupportedAddPositionDate:yyyy-MM-dd} ~ {FundSwingCalculator.MaxSupportedAddPositionDate:yyyy-MM-dd}）：{fund.LastAddPositionDate.Value:yyyy-MM-dd}");
                if (fund.Holdings is not null)
                {
                    for (var j = 0; j < fund.Holdings.Count; j++)
                    {
                        var holding = fund.Holdings[j];
                        if (holding is null)
                            throw new InvalidDataException($"配置项 activeFunds[{i}].holdings[{j}] 不能为空（null）。");
                        if (!Enum.IsDefined(holding.InstrumentId.Market) || !Enum.IsDefined(holding.InstrumentId.AssetType))
                            throw new InvalidDataException($"配置项 activeFunds[{i}].holdings[{j}] 包含无效的持仓标识。");
                        if (holding.WeightPercent < 0m || holding.WeightPercent > FundHolding.MaxWeightPercent)
                            throw new InvalidDataException($"配置项 activeFunds[{i}].holdings[{j}].weightPercent 数值超出有效范围：{holding.WeightPercent}");
                    }
                }
            }
        }

        if (ReminderRules is not null)
        {
            for (var i = 0; i < ReminderRules.Count; i++)
            {
                var rule = ReminderRules[i];
                if (rule is null)
                    throw new InvalidDataException($"配置项 reminderRules[{i}] 不能为空（null）。");
                if (!Enum.IsDefined(rule.RepeatMode) || !Enum.IsDefined(rule.Strength))
                    throw new InvalidDataException($"配置项 reminderRules[{i}] 包含无效的提醒枚举值。");
            }
        }

        if (PriceAlerts is not null)
        {
            for (var i = 0; i < PriceAlerts.Count; i++)
            {
                var alert = PriceAlerts[i];
                if (alert is null)
                    throw new InvalidDataException($"配置项 priceAlerts[{i}] 不能为空（null）。");
                if (!Enum.IsDefined(alert.InstrumentId.Market) || !Enum.IsDefined(alert.InstrumentId.AssetType) || string.IsNullOrWhiteSpace(alert.InstrumentId.Code))
                    throw new InvalidDataException($"配置项 priceAlerts[{i}] 包含无效的预警标的标识。");
                if (!Enum.IsDefined(alert.Metric) || !Enum.IsDefined(alert.Direction))
                    throw new InvalidDataException($"配置项 priceAlerts[{i}] 包含无效的预警条件枚举值。");
                if (!PriceAlertRule.IsValidThreshold(alert.Metric, alert.Threshold))
                    throw new InvalidDataException($"配置项 priceAlerts[{i}].threshold 数值超出有效范围：{alert.Threshold}");
            }
        }
    }

    public void ValidateAndNormalize()
    {
        ValidateStructure();

        Watchlist ??= new();
        foreach (var item in Watchlist)
        {
            item.DisplayCode = string.IsNullOrWhiteSpace(item.DisplayCode) ? item.Id.Code : item.DisplayCode.Trim();
            item.Name = string.IsNullOrWhiteSpace(item.Name) ? item.DisplayCode : item.Name.Trim();
        }

        ActiveFunds ??= new();
        foreach (var fund in ActiveFunds)
        {
            if (string.IsNullOrWhiteSpace(fund.Id))
                fund.Id = Guid.NewGuid().ToString("N")[..8];
            fund.Name ??= "";
            fund.FundCode ??= "";
            fund.Holdings ??= new();
            foreach (var holding in fund.Holdings)
            {
                holding.Code ??= holding.InstrumentId.Code ?? "";
                holding.Name ??= holding.Code;
            }
        }

        ReminderRules ??= new();
        foreach (var rule in ReminderRules)
        {
            if (string.IsNullOrWhiteSpace(rule.Id))
                rule.Id = Guid.NewGuid().ToString("N")[..8];
            rule.Name ??= "";
        }

        PriceAlerts ??= new();
        foreach (var alert in PriceAlerts)
        {
            if (string.IsNullOrWhiteSpace(alert.Id))
                alert.Id = Guid.NewGuid().ToString("N")[..8];
            alert.InstrumentName ??= "";
        }

        Normalize();
    }

    public void Normalize()
    {
        RefreshIntervalSeconds = Math.Clamp(RefreshIntervalSeconds, 5, 60);
        MiniWindowOpacity = Math.Clamp(MiniWindowOpacity, 0.55, 1.0);
        WindowWidth = Math.Clamp(WindowWidth, 620, 2200);
        WindowHeight = Math.Clamp(WindowHeight, 440, 1400);
        if (string.IsNullOrWhiteSpace(PrimaryProvider))
            PrimaryProvider = "Eastmoney";
        if (SwingClosingReminderTime >= new TimeOnly(15, 0))
            SwingClosingReminderTime = new TimeOnly(14, 40);
        Watchlist ??= new();
        Watchlist.RemoveAll(w => w is null);
        ActiveFunds ??= new();
        ActiveFunds.RemoveAll(f => f is null);
        var seenFundIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var fund in ActiveFunds)
        {
            fund.Id = (fund.Id ?? "").Trim();
            if (string.IsNullOrWhiteSpace(fund.Id) || !seenFundIds.Add(fund.Id))
            {
                string uniqueId;
                do
                {
                    uniqueId = Guid.NewGuid().ToString("N")[..8];
                } while (!seenFundIds.Add(uniqueId));
                fund.Id = uniqueId;
            }

            fund.PositionFactor = Math.Clamp(fund.PositionFactor <= 0m ? 0.92m : fund.PositionFactor, 0.10m, 1.50m);
            fund.Holdings ??= new();
            fund.Holdings.RemoveAll(h => h is null || h.WeightPercent <= 0m || string.IsNullOrWhiteSpace(h.InstrumentId.Code));
        }
        ReminderRules ??= new();
        ReminderRules.RemoveAll(r => r is null);
        PriceAlerts ??= new();
        PriceAlerts.RemoveAll(a => a is null);
        CustomHolidayDates ??= new();
        CustomOpenDates ??= new();
    }

    public AppSettings Clone() => new()
    {
        SchemaVersion = SchemaVersion,
        RefreshIntervalSeconds = RefreshIntervalSeconds,
        ThemeMode = ThemeMode,
        ColorScheme = ColorScheme,
        MinimizeToTray = MinimizeToTray,
        CloseToTray = CloseToTray,
        ShowQuoteInTrayTooltip = ShowQuoteInTrayTooltip,
        TopMostMainWindow = TopMostMainWindow,
        EnableAnimations = EnableAnimations,
        EnableReminderSound = EnableReminderSound,
        EnableFullScreenOverlayForStrong = EnableFullScreenOverlayForStrong,
        AutoStartEnabled = AutoStartEnabled,
        DefaultCalendarMode = DefaultCalendarMode,
        PrimaryProvider = PrimaryProvider,
        WindowWidth = WindowWidth,
        WindowHeight = WindowHeight,
        MiniWindowVisible = MiniWindowVisible,
        MiniWindowLeft = MiniWindowLeft,
        MiniWindowTop = MiniWindowTop,
        MiniWindowOpacity = MiniWindowOpacity,
        EnableSwingClosingReminder = EnableSwingClosingReminder,
        SwingClosingReminderTime = SwingClosingReminderTime,
        Watchlist = Watchlist.Select(w => w.Clone()).ToList(),
        ActiveFunds = ActiveFunds.Select(f => f.Clone()).ToList(),
        ReminderRules = ReminderRules.Select(r => r.Clone()).ToList(),
        PriceAlerts = PriceAlerts.Select(a => a.Clone()).ToList(),
        CustomHolidayDates = new List<DateOnly>(CustomHolidayDates),
        CustomOpenDates = new List<DateOnly>(CustomOpenDates)
    };
}

public sealed class AlertHistoryData
{
    public List<ReminderTriggerRecord> ReminderRecords { get; set; } = new();
    public List<PriceAlertRecord> PriceAlertRecords { get; set; } = new();
}
