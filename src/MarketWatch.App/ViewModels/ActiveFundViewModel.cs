using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using MarketWatch.App.Services;
using MarketWatch.Core.Models;
using MarketWatch.Core.Services;

namespace MarketWatch.App.ViewModels;

public sealed class ActiveFundHoldingDisplayRow
{
    public string Code { get; init; } = "";
    public string Name { get; init; } = "";
    public string WeightText { get; init; } = "";
    public string PriceText { get; init; } = "";
    public string ChangePercentText { get; init; } = "";
    public System.Windows.Media.Brush DirectionBrush { get; init; } = System.Windows.Media.Brushes.Gray;
    public string StatusText { get; init; } = "";
}

public sealed partial class ActiveFundEstimateViewModel : ObservableObject
{
    private readonly ThemeManager _themeManager;
    private readonly Action<ActiveFundEstimateViewModel, bool>? _onMiniWindowToggled;
    private bool _suppressMiniCallback;

    public ActiveFundConfig Config { get; }
    public string FundId => Config.Id;
    public bool HasValidSixDigitCode => FundSwingCalculator.IsValidSixDigitFundCode(Config.FundCode);
    public ObservableCollection<ActiveFundHoldingDisplayRow> Holdings { get; } = new();

    [ObservableProperty] private string _name;
    [ObservableProperty] private string _fundCode;
    [ObservableProperty] private bool _showInMiniWindow;
    [ObservableProperty] private string _modeBadgeText = "主动估值";
    [ObservableProperty] private string _miniModeTag = "估";
    [ObservableProperty] private bool _isOfficialConfirmed;
    [ObservableProperty] private string _estimatedChangeText = "--";
    [ObservableProperty] private string _estimatedNavText = "";
    [ObservableProperty] private string _coverageSummaryText = "待刷新重仓股";
    [ObservableProperty] private string _anchorBadgeText = "";
    [ObservableProperty] private bool _hasAnchorBadge;
    [ObservableProperty] private bool _isSwingBuyHit;
    [ObservableProperty] private bool _isSwingSellHit;
    [ObservableProperty] private string _feeBadgeText = "";
    [ObservableProperty] private bool _hasFeeBadge;
    [ObservableProperty] private bool _isFeeFree;
    [ObservableProperty] private bool _hasSwingOrFeeBadges;
    [ObservableProperty] private string _tooltipText = "";
    [ObservableProperty] private System.Windows.Media.Brush _directionBrush;

    public ActiveFundEstimateResult? LatestResult { get; private set; }

    public ActiveFundEstimateViewModel(
        ActiveFundConfig config,
        ThemeManager themeManager,
        Action<ActiveFundEstimateViewModel, bool>? onMiniWindowToggled = null)
    {
        Config = config;
        _themeManager = themeManager;
        _onMiniWindowToggled = onMiniWindowToggled;
        _name = config.Name;
        _fundCode = string.IsNullOrWhiteSpace(config.FundCode) ? "主动估值" : config.FundCode;
        _showInMiniWindow = config.ShowInMiniWindow;
        _directionBrush = themeManager.GetDirectionBrush(null);
    }

    partial void OnShowInMiniWindowChanged(bool value)
    {
        if (_suppressMiniCallback)
            return;
        Config.ShowInMiniWindow = value;
        _onMiniWindowToggled?.Invoke(this, value);
    }

    public void SyncShowInMiniWindow(bool value)
    {
        _suppressMiniCallback = true;
        try
        {
            Config.ShowInMiniWindow = value;
            ShowInMiniWindow = value;
        }
        finally
        {
            _suppressMiniCallback = false;
        }
    }

    public void ApplyEstimate(ActiveFundEstimateResult result)
    {
        LatestResult = result;
        IsOfficialConfirmed = result.IsOfficialNavConfirmedForLatestQuoteDay;
        var isEtfFeeder = Config.IsEtfFeeder
                          ?? (Config.Holdings.Count == 1 && Config.Holdings[0].InstrumentId.AssetType == AssetType.Etf);
        ModeBadgeText = IsOfficialConfirmed ? "官方已确认" : (isEtfFeeder ? "ETF联接" : "主动估值");
        MiniModeTag = IsOfficialConfirmed ? "净" : "估";

        var displayPct = result.EffectiveDisplayChangePercent;
        if (displayPct.HasValue)
        {
            var pct = displayPct.Value;
            var sign = pct > 0m ? "+" : "";
            EstimatedChangeText = $"{sign}{pct:0.00}%";
        }
        else
        {
            EstimatedChangeText = "--";
        }

        if (IsOfficialConfirmed && result.OfficialConfirmedNav.HasValue)
        {
            var dateTag = result.OfficialConfirmedNavDate.HasValue
                ? $" ({result.OfficialConfirmedNavDate.Value:MM-dd})"
                : "";
            var estDiffPart = "";
            if (result.EstimatedChangePercent.HasValue)
            {
                var estVal = result.EstimatedChangePercent.Value;
                estDiffPart = $" · 重仓估 {(estVal > 0m ? "+" : "")}{estVal:0.00}%";
                if (result.OfficialConfirmedChangePercent.HasValue)
                {
                    var diff = Math.Round(result.OfficialConfirmedChangePercent.Value - estVal, 2, MidpointRounding.AwayFromZero);
                    var diffSign = diff > 0m ? "+" : "";
                    var driftTag = !isEtfFeeder && Math.Abs(diff) >= 1.5m ? "·疑调仓" : "";
                    estDiffPart += $" (偏差{diffSign}{diff:0.00}%{driftTag})";
                }
            }
            EstimatedNavText = $"官方净值 {result.OfficialConfirmedNav.Value:0.0000}{dateTag}{estDiffPart}";
        }
        else if (result.EstimatedNav.HasValue)
        {
            var prevDateTag = result.OfficialConfirmedNavDate.HasValue
                ? $" ({result.OfficialConfirmedNavDate.Value:MM-dd})"
                : "";
            var prevPart = result.OfficialConfirmedNav.HasValue
                ? $" · 昨净 {result.OfficialConfirmedNav.Value:0.0000}{prevDateTag}"
                : "";
            EstimatedNavText = $"估净 {result.EstimatedNav.Value:0.0000}{prevPart}";
        }
        else if (result.OfficialConfirmedNav.HasValue)
        {
            var prevDateTag = result.OfficialConfirmedNavDate.HasValue
                ? $" ({result.OfficialConfirmedNavDate.Value:MM-dd})"
                : "";
            EstimatedNavText = $"确认净值 {result.OfficialConfirmedNav.Value:0.0000}{prevDateTag}";
        }
        else
        {
            EstimatedNavText = "";
        }

        var reportPart = !string.IsNullOrWhiteSpace(Config.HoldingsReportDate)
            ? $" · {Config.HoldingsReportDate}季报"
            : "";
        var qtPart = result.LatestQuoteTime.HasValue
            ? $" · {ChinaTimeHelper.ToChinaTime(result.LatestQuoteTime.Value):HH:mm:ss}"
            : "";
        CoverageSummaryText = !IsOfficialConfirmed && result.PricedHoldingsCount == 0 && result.TotalHoldingsCount > 0
            ? $"有效实时行情不足（0/{result.TotalHoldingsCount} 只）· 等待刷新 · 仓位 {Config.PositionFactor * 100m:0.##}%{reportPart}"
            : $"已统计 {result.PricedHoldingsCount}/{result.TotalHoldingsCount} 只 · 权重 {result.CoveredWeightPercent:0.00}% · 仓位 {Config.PositionFactor * 100m:0.##}%{reportPart}{qtPart}";

        AnchorBadgeText = result.Swing.BadgeText;
        HasAnchorBadge = !string.IsNullOrWhiteSpace(result.Swing.BadgeText);
        IsSwingBuyHit = result.Swing.Signal == SwingSignalState.BuyZone;
        IsSwingSellHit = result.Swing.Signal == SwingSignalState.SellZone;

        if (result.FeeStatus is not null)
        {
            FeeBadgeText = result.FeeStatus.ShortBadgeText;
            HasFeeBadge = true;
            IsFeeFree = result.FeeStatus.IsFeeFree;
        }
        else
        {
            FeeBadgeText = "";
            HasFeeBadge = false;
            IsFeeFree = false;
        }

        HasSwingOrFeeBadges = HasAnchorBadge || HasFeeBadge;

        Holdings.Clear();
        var headerLabel = IsOfficialConfirmed ? "官方确认日涨跌" : "盘中重仓推算";
        var tipLines = new List<string>
        {
            $"{Config.Name}（{FundCode}）{headerLabel}：{EstimatedChangeText}",
            CoverageSummaryText
        };
        if (!string.IsNullOrWhiteSpace(EstimatedNavText))
            tipLines.Add(EstimatedNavText);
        if (!string.IsNullOrWhiteSpace(result.Swing.TooltipDetail))
            tipLines.Add(result.Swing.TooltipDetail);
        if (result.FeeStatus is not null)
            tipLines.Add(result.FeeStatus.DetailText);

        foreach (var h in result.HoldingBreakdown)
        {
            var pctStr = h.ChangePercent.HasValue
                ? $"{(h.ChangePercent.Value > 0m ? "+" : "")}{h.ChangePercent.Value:0.00}%"
                : "--";
            var priceStr = h.LastPrice.HasValue ? h.LastPrice.Value.ToString("N2") : "--";

            Holdings.Add(new ActiveFundHoldingDisplayRow
            {
                Code = h.Code,
                Name = h.Name,
                WeightText = $"{h.WeightPercent:0.00}%",
                PriceText = priceStr,
                ChangePercentText = pctStr,
                DirectionBrush = _themeManager.GetDirectionBrush(h.ChangePercent),
                StatusText = h.IsIncluded ? "计入" : (h.IsMarketClosedReference ? "休市参考" : (h.LastPrice.HasValue ? "行情过期" : "待刷新"))
            });

            tipLines.Add($"  · {h.Code} {h.Name}（权重 {h.WeightPercent:0.00}%）：{pctStr}");
        }

        TooltipText = string.Join("\n", tipLines);
        RefreshColors();
    }

    public void RefreshColors()
    {
        DirectionBrush = _themeManager.GetDirectionBrush(LatestResult?.EffectiveDisplayChangePercent);
    }
}
