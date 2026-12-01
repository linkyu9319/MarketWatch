namespace MarketWatch.Core.Models;

public enum SwingSignalState
{
    None,
    BuyZone,
    SellZone
}

public sealed class FundHolding
{
    public InstrumentId InstrumentId { get; set; }
    public string Code { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public decimal WeightPercent { get; set; }
    public string? TencentCodeHint { get; set; }
    public string? EastmoneySecIdHint { get; set; }

    public FundHolding Clone() => new()
    {
        InstrumentId = InstrumentId,
        Code = Code,
        Name = Name,
        WeightPercent = WeightPercent,
        TencentCodeHint = TencentCodeHint,
        EastmoneySecIdHint = EastmoneySecIdHint
    };

    public Instrument ToInstrument() => new()
    {
        Id = InstrumentId,
        Name = string.IsNullOrWhiteSpace(Name) ? Code : Name,
        DisplayCode = string.IsNullOrWhiteSpace(Code) ? InstrumentId.Code : Code,
        Currency = MarketWatch.Core.Services.ChinaTimeHelper.GetDefaultCurrency(InstrumentId.Market),
        TencentCodeHint = TencentCodeHint,
        EastmoneySecIdHint = EastmoneySecIdHint,
        ShowInMiniWindow = false
    };
}

public sealed class ActiveFundConfig
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N")[..8];
    public string Name { get; set; } = string.Empty;
    public string FundCode { get; set; } = string.Empty;
    public decimal PositionFactor { get; set; } = 0.92m;
    public bool IsEnabled { get; set; } = true;
    public bool ShowInMiniWindow { get; set; } = true;

    /// <summary>
    /// Optional reference NAV of last buy/sell trade for cumulative swing tracking.
    /// </summary>
    public decimal? AnchorNav { get; set; }

    /// <summary>
    /// Optional latest confirmed NAV (yesterday's NAV) used together with intraday estimate to project live NAV.
    /// </summary>
    public decimal? LastConfirmedNav { get; set; }

    /// <summary>
    /// Target buy threshold in percent (e.g., -3.5 means trigger BuyZone when <= -3.5%).
    /// </summary>
    public decimal? BuyThresholdPercent { get; set; }

    /// <summary>
    /// Target sell threshold in percent (e.g., 6.0 means trigger SellZone when >= +6.0%).
    /// </summary>
    public decimal? SellThresholdPercent { get; set; }

    /// <summary>
    /// Most recent add-position / confirmation date for Class-C 7-calendar-day fee-free tracking.
    /// </summary>
    public DateOnly? LastAddPositionDate { get; set; }

    public List<FundHolding> Holdings { get; set; } = new();

    public ActiveFundConfig Clone() => new()
    {
        Id = Id,
        Name = Name,
        FundCode = FundCode,
        PositionFactor = PositionFactor,
        IsEnabled = IsEnabled,
        ShowInMiniWindow = ShowInMiniWindow,
        AnchorNav = AnchorNav,
        LastConfirmedNav = LastConfirmedNav,
        BuyThresholdPercent = BuyThresholdPercent,
        SellThresholdPercent = SellThresholdPercent,
        LastAddPositionDate = LastAddPositionDate,
        Holdings = Holdings.Select(h => h.Clone()).ToList()
    };
}

public sealed record SwingEvaluation(
    decimal? CumulativePercent,
    SwingSignalState Signal,
    bool IsIntradayBasis,
    string BadgeText,
    string TooltipDetail);

public sealed record SevenDayFeeStatus(
    DateOnly LastAddDate,
    DateOnly UnlockDate,
    int ElapsedCalendarDays,
    int RemainingCalendarDays,
    bool IsFeeFree,
    string ShortBadgeText,
    string DetailText);

public sealed record HoldingQuoteContribution(
    string Code,
    string Name,
    decimal WeightPercent,
    decimal? LastPrice,
    decimal? ChangePercent,
    bool IsIncluded,
    string? Source);

public sealed record ActiveFundEstimateResult(
    ActiveFundConfig Fund,
    decimal? EstimatedChangePercent,
    decimal? EstimatedNav,
    decimal CoveredWeightPercent,
    decimal TotalConfiguredWeightPercent,
    int PricedHoldingsCount,
    int TotalHoldingsCount,
    DateTimeOffset? LatestQuoteTime,
    IReadOnlyList<HoldingQuoteContribution> HoldingBreakdown,
    SwingEvaluation Swing,
    SevenDayFeeStatus? FeeStatus);

public sealed record SwingClosingAlertItem(
    string TargetKey,
    string Name,
    string CodeOrTag,
    SwingSignalState Signal,
    decimal? DailyChangePercent,
    decimal? CumulativePercent,
    decimal? TriggeredThresholdPercent,
    string PriceOrEstimateText,
    SevenDayFeeStatus? FeeStatus,
    bool IsActiveFund);

public sealed record SwingClosingAlertEvent(
    string TriggerKey,
    DateOnly BusinessDate,
    TimeOnly TriggerTime,
    TimeOnly CutoffTime,
    bool IsTest,
    bool IsAfterCutoff,
    IReadOnlyList<SwingClosingAlertItem> HitItems,
    string? CalendarWarning);
