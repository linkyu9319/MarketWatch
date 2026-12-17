namespace MarketWatch.Core.Models;

public enum SwingSignalState
{
    None,
    BuyZone,
    SellZone
}

public sealed class FundHolding
{
    public const decimal MaxWeightPercent = 1000m;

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
    /// Optional latest confirmed NAV used together with intraday estimate to project live NAV,
    /// or displayed directly when already confirmed for the latest trading day.
    /// </summary>
    public decimal? LastConfirmedNav { get; set; }

    /// <summary>
    /// Official trading date (FSRQ) of <see cref="LastConfirmedNav"/> when synced from official fund API.
    /// </summary>
    public DateOnly? LastConfirmedNavDate { get; set; }

    /// <summary>
    /// Official daily change percent (RZDF/JZZZL) on <see cref="LastConfirmedNavDate"/>.
    /// </summary>
    public decimal? LastConfirmedChangePercent { get; set; }

    /// <summary>
    /// Explicit flag indicating whether this fund is an ETF feeder fund (ETF联接基金, from official ETFCODE).
    /// Null for legacy configs (falls back to single-ETF heuristic).
    /// </summary>
    public bool? IsEtfFeeder { get; set; }

    /// <summary>
    /// Quarterly report date of the synced top holdings (e.g., "2026-09-30").
    /// </summary>
    public string? HoldingsReportDate { get; set; }

    /// <summary>
    /// Timestamp of the last successful official fund API sync.
    /// </summary>
    public DateTimeOffset? LastSyncedAt { get; set; }

    /// <summary>
    /// Timestamp of the last official confirmed NAV update (independent of holdings-only syncs).
    /// </summary>
    public DateTimeOffset? LastNavUpdatedAt { get; set; }

    /// <summary>
    /// In-memory order of the most recent accepted NAV observation, including unchanged values,
    /// used to order same-day official NAV corrections independently of holdings syncs.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public long NavUpdateSequence { get; set; }

    /// <summary>
    /// In-memory revision for official profile requests and manual name, position or holding edits.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public long ProfileUpdateSequence { get; set; }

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
        LastConfirmedNavDate = LastConfirmedNavDate,
        LastConfirmedChangePercent = LastConfirmedChangePercent,
        IsEtfFeeder = IsEtfFeeder,
        HoldingsReportDate = HoldingsReportDate,
        LastSyncedAt = LastSyncedAt,
        LastNavUpdatedAt = LastNavUpdatedAt,
        NavUpdateSequence = NavUpdateSequence,
        ProfileUpdateSequence = ProfileUpdateSequence,
        BuyThresholdPercent = BuyThresholdPercent,
        SellThresholdPercent = SellThresholdPercent,
        LastAddPositionDate = LastAddPositionDate,
        Holdings = Holdings.Select(h => h.Clone()).ToList()
    };
}

public sealed record FundOfficialNavInfo(
    string FundCode,
    string? ShortName,
    decimal? LatestNav,
    DateOnly? LatestNavDate,
    decimal? LatestChangePercent);

public sealed record FundOfficialProfile(
    string FundCode,
    string Name,
    decimal? LatestNav,
    DateOnly? LatestNavDate,
    decimal? LatestChangePercent,
    decimal? StockPositionRatio,
    string? HoldingsReportDate,
    IReadOnlyList<FundHolding> TopHoldings,
    bool IsEtfFeeder = false);

public sealed record FundNavHistoryPoint(
    DateOnly Date,
    decimal Nav,
    decimal? DailyReturnPercent = null);

public sealed record FundNavHistoryResult(
    IReadOnlyList<FundNavHistoryPoint> Points,
    bool IsTruncatedFallback = false,
    string? FallbackNotice = null);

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
    string? Source,
    bool IsMarketClosedReference = false);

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
    SevenDayFeeStatus? FeeStatus,
    bool IsOfficialNavConfirmedForLatestQuoteDay = false,
    decimal? OfficialConfirmedNav = null,
    DateOnly? OfficialConfirmedNavDate = null,
    decimal? OfficialConfirmedChangePercent = null)
{
    public decimal? EffectiveDisplayChangePercent =>
        IsOfficialNavConfirmedForLatestQuoteDay && OfficialConfirmedChangePercent.HasValue
            ? OfficialConfirmedChangePercent
            : EstimatedChangePercent;

    public decimal? EffectiveNav =>
        IsOfficialNavConfirmedForLatestQuoteDay && OfficialConfirmedNav.HasValue
            ? OfficialConfirmedNav
            : EstimatedNav ?? OfficialConfirmedNav;
}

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
