using System.Windows.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using MarketWatch.App.Services;
using MarketWatch.Core.Models;
using MarketWatch.Core.Services;

namespace MarketWatch.App.ViewModels;

public sealed partial class WatchlistItemViewModel : ObservableObject
{
    private readonly ThemeManager _themeManager;
    private readonly Action<WatchlistItemViewModel, bool>? _onMiniWindowToggled;
    private bool _suppressMiniToggleCallback;

    public Instrument Instrument { get; }
    public InstrumentId Id => Instrument.Id;

    [ObservableProperty] private string _name;
    [ObservableProperty] private string _displayCode;
    [ObservableProperty] private string _marketBadge;
    [ObservableProperty] private bool _showInMiniWindow;
    [ObservableProperty] private string _priceText = "--";
    [ObservableProperty] private string _changeText = "--";
    [ObservableProperty] private string _changePercentText = "--";
    [ObservableProperty] private string _quoteTimeText = "--";
    [ObservableProperty] private string _marketStatusText = "待刷新";
    [ObservableProperty] private string _sourceAndDelayText = "--";
    [ObservableProperty] private string? _errorTooltip;
    [ObservableProperty] private bool _isStaleOrError;
    [ObservableProperty] private System.Windows.Media.Brush _directionBrush;

    // Swing anchor cumulative badge & Class-C 7-day fee-free badge
    [ObservableProperty] private string _anchorBadgeText = "";
    [ObservableProperty] private bool _hasAnchorBadge;
    [ObservableProperty] private SwingSignalState _swingSignal = SwingSignalState.None;
    [ObservableProperty] private bool _isSwingBuyHit;
    [ObservableProperty] private bool _isSwingSellHit;
    [ObservableProperty] private string _feeBadgeText = "";
    [ObservableProperty] private bool _hasFeeBadge;
    [ObservableProperty] private bool _isFeeFree;
    [ObservableProperty] private bool _hasSwingOrFeeBadges;
    [ObservableProperty] private string? _swingTooltip;

    public decimal? SortPrice => LatestQuote?.LastPrice;
    public decimal? SortChangePercent => LatestQuote?.ChangePercent;
    public Quote? LatestQuote { get; private set; }

    public WatchlistItemViewModel(
        Instrument instrument,
        ThemeManager themeManager,
        Action<WatchlistItemViewModel, bool>? onMiniWindowToggled = null,
        DateOnly? initialTodayChinaDate = null)
    {
        Instrument = instrument;
        _themeManager = themeManager;
        _onMiniWindowToggled = onMiniWindowToggled;
        _name = instrument.Name;
        _displayCode = instrument.DisplayCode;
        _showInMiniWindow = instrument.ShowInMiniWindow;
        _marketBadge = instrument.Id.Market switch
        {
            Market.HK => "港",
            Market.CN => "沪深",
            Market.US => "美",
            Market.Futures => instrument.Id.AssetType == AssetType.Spot ? "现货" : "期货",
            _ => ""
        };
        _directionBrush = themeManager.GetDirectionBrush(null);
        RefreshSwingAndFeeBadges(initialTodayChinaDate);
    }

    partial void OnShowInMiniWindowChanged(bool value)
    {
        if (_suppressMiniToggleCallback)
            return;

        Instrument.ShowInMiniWindow = value;
        _onMiniWindowToggled?.Invoke(this, value);
    }

    public void SyncShowInMiniWindow(bool value)
    {
        _suppressMiniToggleCallback = true;
        try
        {
            Instrument.ShowInMiniWindow = value;
            ShowInMiniWindow = value;
        }
        finally
        {
            _suppressMiniToggleCallback = false;
        }
    }

    public void ApplyQuote(Quote quote, DateOnly? todayChinaOverride = null)
    {
        LatestQuote = quote;
        var todayCst = todayChinaOverride
                       ?? ChinaTimeHelper.GetChinaDate(quote.ReceivedAt != default ? quote.ReceivedAt : DateTimeOffset.UtcNow);
        if (!string.IsNullOrWhiteSpace(quote.Name))
        {
            Name = quote.Name;
        }

        if (quote.LastPrice.HasValue)
        {
            var p = quote.LastPrice.Value;
            PriceText = p < 10m ? p.ToString("0.000") : p.ToString("N2");
        }
        else
        {
            PriceText = "--";
        }

        if (quote.Change.HasValue)
        {
            var c = quote.Change.Value;
            var sign = c > 0 ? "+" : "";
            ChangeText = Math.Abs(c) < 1m && quote.LastPrice is < 10m
                ? $"{sign}{c:0.000}"
                : $"{sign}{c:0.00}";
        }
        else
        {
            ChangeText = "--";
        }

        if (quote.ChangePercent.HasValue)
        {
            var pct = quote.ChangePercent.Value;
            var sign = pct > 0 ? "+" : "";
            ChangePercentText = $"{sign}{pct:0.00}%";
        }
        else
        {
            ChangePercentText = "--";
        }

        if (quote.QuoteTime.HasValue)
        {
            var qtCst = ChinaTimeHelper.ToChinaTime(quote.QuoteTime.Value);
            QuoteTimeText = DateOnly.FromDateTime(qtCst.DateTime) == todayCst
                ? qtCst.ToString("HH:mm:ss")
                : qtCst.ToString("MM-dd HH:mm");
        }
        else
        {
            QuoteTimeText = "--";
        }

        MarketStatusText = quote.MarketStatus switch
        {
            MarketStatus.Trading => "交易中",
            MarketStatus.PreMarket => "盘前",
            MarketStatus.SessionBreak => "盘间休息",
            MarketStatus.LunchBreak => "午休",
            MarketStatus.AfterHours => "盘后",
            MarketStatus.Closed => "已休市",
            MarketStatus.Suspended => "停牌",
            _ => "未知"
        };

        var sourceName = quote.Source switch
        {
            "Tencent" => "腾讯",
            "Eastmoney" => "东财",
            _ => string.IsNullOrWhiteSpace(quote.Source) ? "--" : quote.Source
        };

        var delayLabel = quote.DelayStatus switch
        {
            DelayStatus.NearRealtime => "近实时",
            DelayStatus.Delayed => "延迟",
            DelayStatus.EndOfDay => "收盘",
            DelayStatus.Stale => "已过期",
            _ => "延迟未知"
        };

        SourceAndDelayText = $"{sourceName}·{delayLabel}";
        IsStaleOrError = quote.DelayStatus == DelayStatus.Stale || !string.IsNullOrWhiteSpace(quote.Error);
        RefreshSwingAndFeeBadges(todayCst);

        var baseTip = !string.IsNullOrWhiteSpace(quote.Error)
            ? $"{quote.Error}（接收时间：{ChinaTimeHelper.ToChinaTime(quote.ReceivedAt):HH:mm:ss}）"
            : $"来源：{sourceName} | 状态：{delayLabel} | 昨收：{quote.PreviousClose?.ToString("N2") ?? "--"} | 开盘：{quote.Open?.ToString("N2") ?? "--"} | 高/低：{quote.High?.ToString("N2") ?? "--"}/{quote.Low?.ToString("N2") ?? "--"}";
        ErrorTooltip = string.IsNullOrWhiteSpace(SwingTooltip) ? baseTip : $"{baseTip}\n{SwingTooltip}";

        RefreshColors();
    }

    public void RefreshSwingAndFeeBadges(DateOnly? todayChinaOverride = null)
    {
        var today = todayChinaOverride ?? ChinaTimeHelper.GetChinaDate(DateTimeOffset.UtcNow);
        var price = LatestQuote is not null && LatestQuote.HasPrice && LatestQuote.DelayStatus != DelayStatus.Stale
            ? LatestQuote.LastPrice
            : null;

        var eval = FundSwingCalculator.EvaluatePriceSwing(
            price,
            Instrument.AnchorPrice,
            Instrument.BuyThresholdPercent,
            Instrument.SellThresholdPercent);

        AnchorBadgeText = eval.BadgeText;
        HasAnchorBadge = !string.IsNullOrWhiteSpace(eval.BadgeText);
        SwingSignal = eval.Signal;
        IsSwingBuyHit = eval.Signal == SwingSignalState.BuyZone;
        IsSwingSellHit = eval.Signal == SwingSignalState.SellZone;

        var fee = FundSwingCalculator.EvaluateSevenDayFeeFree(Instrument.LastAddPositionDate, today);
        if (fee is not null)
        {
            FeeBadgeText = fee.ShortBadgeText;
            HasFeeBadge = true;
            IsFeeFree = fee.IsFeeFree;
        }
        else
        {
            FeeBadgeText = "";
            HasFeeBadge = false;
            IsFeeFree = false;
        }

        HasSwingOrFeeBadges = HasAnchorBadge || HasFeeBadge;

        var tipParts = new List<string>();
        if (!string.IsNullOrWhiteSpace(eval.TooltipDetail))
            tipParts.Add(eval.TooltipDetail);
        if (fee is not null)
            tipParts.Add(fee.DetailText);
        SwingTooltip = tipParts.Count > 0 ? string.Join("\n", tipParts) : null;
        if (LatestQuote is null && !string.IsNullOrWhiteSpace(SwingTooltip))
        {
            ErrorTooltip = SwingTooltip;
        }
    }

    public void RefreshColors()
    {
        DirectionBrush = _themeManager.GetDirectionBrush(LatestQuote?.ChangePercent ?? LatestQuote?.Change);
    }
}
