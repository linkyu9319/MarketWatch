using MarketWatch.Core.Interfaces;
using MarketWatch.Core.Models;

namespace MarketWatch.Core.Services;

/// <summary>
/// Pure calculation engine for:
/// 1. Swing anchor cumulative return & buy/sell threshold signals.
/// 2. Active fund intraday estimation from core stock holdings:
///    (Sum(weight_i * changePct_i) / Sum(weight_i)) * positionFactor (default 0.92).
/// 3. Class-C 7-calendar-day redemption fee-free countdown & unlock date.
/// 4. 14:40 tail-market swing alert hit evaluation.
/// </summary>
public static class FundSwingCalculator
{
    public const decimal DefaultPositionFactor = 0.92m;
    public const int ClassCFeeFreeCalendarDays = 7;
    public const decimal MinValidPriceOrNav = 0.0001m;
    public const decimal MaxValidPriceOrNav = 10_000_000m;
    public const decimal MinValidThresholdPercent = -1000m;
    public const decimal MaxValidThresholdPercent = 10000m;
    public static readonly DateOnly MinSupportedAddPositionDate = new(1990, 1, 1);
    public static readonly DateOnly MaxSupportedAddPositionDate = new(2100, 12, 31);
    private static long _navUpdateSequence;
    private static long _profileUpdateSequence;

    public static bool IsValidAddPositionDate(DateOnly date) =>
        date >= MinSupportedAddPositionDate && date <= MaxSupportedAddPositionDate;

    public static bool IsValidPriceOrNav(decimal value) =>
        value >= MinValidPriceOrNav && value <= MaxValidPriceOrNav;

    public static bool IsValidThresholdPercent(decimal value) =>
        value >= MinValidThresholdPercent && value <= MaxValidThresholdPercent;

    public static long NextNavUpdateSequence() => Interlocked.Increment(ref _navUpdateSequence);
    public static long NextProfileUpdateSequence() => Interlocked.Increment(ref _profileUpdateSequence);

    public static bool IsHoldingsReportOlder(string? currentReportDate, string? incomingReportDate)
    {
        if (string.IsNullOrWhiteSpace(currentReportDate) || string.IsNullOrWhiteSpace(incomingReportDate))
            return false;
        if (DateOnly.TryParseExact(currentReportDate.Trim(), "yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out var currentDate) &&
            DateOnly.TryParseExact(incomingReportDate.Trim(), "yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out var incomingDate))
        {
            return incomingDate < currentDate;
        }
        return false;
    }

    /// <summary>Prefer the newer report period, then the later request for revisions of the same report.</summary>
    public static bool IsNewerProfile(string? currentDate, long currentSequence, string? incomingDate, long incomingSequence) =>
        !IsHoldingsReportOlder(currentDate, incomingDate) &&
        (incomingSequence > currentSequence || IsHoldingsReportOlder(incomingDate, currentDate));

    public static SwingEvaluation EvaluatePriceSwing(
        decimal? currentPrice,
        decimal? anchorPrice,
        decimal? buyThresholdPercent,
        decimal? sellThresholdPercent)
    {
        if (!anchorPrice.HasValue || !IsValidPriceOrNav(anchorPrice.Value))
        {
            return new SwingEvaluation(null, SwingSignalState.None, false, "", "");
        }

        if (!currentPrice.HasValue || !IsValidPriceOrNav(currentPrice.Value))
        {
            return new SwingEvaluation(
                null,
                SwingSignalState.None,
                false,
                "",
                $"基准点位：{FormatNumber(anchorPrice.Value)}（当前暂无有效报价）");
        }

        decimal cumPct;
        try
        {
            var ratio = (double)(currentPrice.Value - anchorPrice.Value) / (double)anchorPrice.Value * 100.0;
            if (double.IsNaN(ratio) || double.IsInfinity(ratio) || Math.Abs(ratio) > 1e12)
            {
                return new SwingEvaluation(null, SwingSignalState.None, false, "", $"基准点位：{FormatNumber(anchorPrice.Value)}（涨跌幅超出可计算范围）");
            }

            cumPct = Math.Round(
                (currentPrice.Value - anchorPrice.Value) / anchorPrice.Value * 100m,
                2,
                MidpointRounding.AwayFromZero);
        }
        catch (OverflowException)
        {
            return new SwingEvaluation(null, SwingSignalState.None, false, "", $"基准点位：{FormatNumber(anchorPrice.Value)}（涨跌幅超出可计算范围）");
        }

        var signal = EvaluateSignal(cumPct, buyThresholdPercent, sellThresholdPercent);
        var sign = cumPct > 0m ? "+" : "";
        var badge = signal switch
        {
            SwingSignalState.BuyZone => $"买 {sign}{cumPct:0.00}%",
            SwingSignalState.SellZone => $"卖 {sign}{cumPct:0.00}%",
            _ => $"锚 {sign}{cumPct:0.00}%"
        };

        var detailParts = new List<string>
        {
            $"基准点位：{FormatNumber(anchorPrice.Value)}",
            $"距锚点累计：{sign}{cumPct:0.00}%"
        };
        if (buyThresholdPercent.HasValue)
            detailParts.Add($"买入线：{buyThresholdPercent.Value:+0.##;-0.##;0}%");
        if (sellThresholdPercent.HasValue)
            detailParts.Add($"卖出线：{sellThresholdPercent.Value:+0.##;-0.##;0}%");
        if (signal == SwingSignalState.BuyZone)
            detailParts.Add("已触及买入阈值");
        else if (signal == SwingSignalState.SellZone)
            detailParts.Add("已触及卖出阈值");

        return new SwingEvaluation(cumPct, signal, false, badge, string.Join(" | ", detailParts));
    }

    public static SevenDayFeeStatus? EvaluateSevenDayFeeFree(DateOnly? lastAddDate, DateOnly todayChinaDate)
    {
        if (!lastAddDate.HasValue)
            return null;

        var addDate = lastAddDate.Value;
        // Defensive guard: never throw ArgumentOutOfRangeException on extreme/unrepresentable dates (e.g. 9999-12-31)
        if (addDate > DateOnly.MaxValue.AddDays(-ClassCFeeFreeCalendarDays) || !IsValidAddPositionDate(addDate))
            return null;

        var unlockDate = addDate.AddDays(ClassCFeeFreeCalendarDays);
        var elapsed = todayChinaDate.DayNumber - addDate.DayNumber;
        var remaining = Math.Max(0, unlockDate.DayNumber - todayChinaDate.DayNumber);
        var isFeeFree = remaining == 0;

        var shortBadge = isFeeFree
            ? "免7天"
            : $"锁{remaining}天";

        var detail = isFeeFree
            ? $"最近加仓 {addDate:yyyy-MM-dd}，已满 {Math.Max(ClassCFeeFreeCalendarDays, elapsed)} 个自然日（{unlockDate:yyyy-MM-dd} 起免 1.5% 短期赎回费；请以销售平台确认份额为准）。"
            : $"最近加仓 {addDate:yyyy-MM-dd}，将于 {unlockDate:yyyy-MM-dd} 满 7 个自然日（还剩 {remaining} 天，提前赎回可能产生 1.5% 短期赎回费）。";

        return new SevenDayFeeStatus(addDate, unlockDate, elapsed, remaining, isFeeFree, shortBadge, detail);
    }

    private static readonly TimeSpan SwingClosingMaxReceiveAge = TimeSpan.FromMinutes(3);
    private static readonly TimeSpan SwingClosingMaxCnQuoteAge = TimeSpan.FromMinutes(20);
    private static readonly TimeSpan SwingClosingMaxDelayedMarketQuoteAge = TimeSpan.FromMinutes(30);
    private static readonly TimeSpan MaxFutureClockSkew = TimeSpan.FromMinutes(2);

    public static bool IsQuoteFreshForSwingClosing(
        InstrumentId id,
        Quote quote,
        DateTimeOffset utcNow,
        DateOnly todayChinaDate,
        ITradingCalendar? calendar = null) =>
        IsQuoteFreshForEvaluation(id, quote, utcNow, todayChinaDate, calendar, forClosingAlert: true);

    public static bool IsQuoteFreshForEvaluation(
        InstrumentId id,
        Quote quote,
        DateTimeOffset utcNow,
        DateOnly todayChinaDate,
        ITradingCalendar? calendar = null,
        bool forClosingAlert = false,
        bool allowPreviousDayReview = true)
    {
        if (!quote.HasPrice || !quote.QuoteTime.HasValue)
            return false;
        if (!string.IsNullOrWhiteSpace(quote.Error) || quote.DelayStatus == DelayStatus.Stale)
            return false;

        var quoteTime = quote.QuoteTime.Value;
        // Reject future exchange timestamps (allowing minor clock skew)
        if (quoteTime > utcNow + MaxFutureClockSkew)
            return false;

        var receiveAge = utcNow - quote.ReceivedAt;
        if (receiveAge < -MaxFutureClockSkew)
            return false;
        if (forClosingAlert && receiveAge > SwingClosingMaxReceiveAge)
            return false;

        var cstNow = ChinaTimeHelper.ToChinaTime(utcNow);
        var nowChinaDate = DateOnly.FromDateTime(cstNow.DateTime);
        var nowChinaTime = TimeOnly.FromDateTime(cstNow.DateTime);
        var quoteCst = ChinaTimeHelper.ToChinaTime(quoteTime);
        var quoteChinaDate = DateOnly.FromDateTime(quoteCst.DateTime);
        var quoteChinaTime = TimeOnly.FromDateTime(quoteCst.DateTime);
        var quoteAge = utcNow - quoteTime;
        var canUsePrevDayReview = !forClosingAlert && allowPreviousDayReview;

        switch (id.Market)
        {
            case Market.CN:
                return IsCnQuoteFresh(nowChinaDate, nowChinaTime, quoteChinaDate, quoteChinaTime, quoteAge, calendar, forClosingAlert, canUsePrevDayReview);

            case Market.HK:
                return IsHkQuoteFresh(nowChinaDate, nowChinaTime, quoteChinaDate, quoteChinaTime, quoteAge, calendar, forClosingAlert, canUsePrevDayReview);

            case Market.US:
                return IsUsQuoteFresh(utcNow, quoteTime, quoteAge, calendar);

            case Market.Futures:
                return quote.MarketStatus == MarketStatus.Trading
                    ? quoteAge <= SwingClosingMaxDelayedMarketQuoteAge
                    : quoteChinaDate >= todayChinaDate.AddDays(-1) &&
                      quoteAge <= (forClosingAlert ? TimeSpan.FromHours(12) : TimeSpan.FromHours(72));

            default:
                return quoteChinaDate == todayChinaDate && quoteAge <= SwingClosingMaxDelayedMarketQuoteAge;
        }
    }

    private static bool IsCnQuoteFresh(
        DateOnly nowDate,
        TimeOnly nowTime,
        DateOnly quoteDate,
        TimeOnly quoteTime,
        TimeSpan quoteAge,
        ITradingCalendar? calendar,
        bool forClosingAlert,
        bool allowPrevDayReview)
    {
        if (IsMarketTradingDaySafe(Market.CN, nowDate, calendar))
        {
            if (nowTime < new TimeOnly(9, 30))
            {
                if (forClosingAlert)
                    return false;
                if (quoteDate == nowDate && quoteAge <= SwingClosingMaxCnQuoteAge)
                    return true;
                if (!allowPrevDayReview)
                    return false;
                var prevCn = GetPreviousTradingDay(Market.CN, nowDate, calendar);
                return quoteDate == prevCn && quoteTime >= new TimeOnly(14, 40);
            }

            if (nowTime <= new TimeOnly(11, 30))
                return quoteDate == nowDate && quoteAge <= SwingClosingMaxCnQuoteAge;

            if (nowTime < new TimeOnly(13, 0))
                return quoteDate == nowDate && quoteTime >= new TimeOnly(11, 10);

            if (nowTime <= new TimeOnly(15, 0))
                return quoteDate == nowDate && quoteAge <= SwingClosingMaxCnQuoteAge;

            // Post-close same day review
            return quoteDate == nowDate && quoteTime >= new TimeOnly(14, 40);
        }

        if (!allowPrevDayReview)
            return false;

        var prevTrading = GetPreviousTradingDay(Market.CN, nowDate, calendar);
        return quoteDate == prevTrading && quoteTime >= new TimeOnly(14, 40);
    }

    private static bool IsHkQuoteFresh(
        DateOnly nowDate,
        TimeOnly nowTime,
        DateOnly quoteDate,
        TimeOnly quoteTime,
        TimeSpan quoteAge,
        ITradingCalendar? calendar,
        bool forClosingAlert,
        bool allowPrevDayReview)
    {
        if (IsMarketTradingDaySafe(Market.HK, nowDate, calendar))
        {
            var earlyClose = calendar?.GetEarlyCloseTime(Market.HK, nowDate);
            if (nowTime < new TimeOnly(9, 30))
            {
                if (forClosingAlert)
                    return false;
                if (quoteDate == nowDate && quoteAge <= SwingClosingMaxDelayedMarketQuoteAge)
                    return true;
                if (!allowPrevDayReview)
                    return false;
                var prevHk = GetPreviousTradingDay(Market.HK, nowDate, calendar);
                var prevClose = calendar?.GetEarlyCloseTime(Market.HK, prevHk) ?? new TimeOnly(16, 0);
                return quoteDate == prevHk && quoteTime >= prevClose.AddMinutes(-30);
            }

            if (earlyClose.HasValue)
            {
                return nowTime <= earlyClose.Value
                    ? quoteDate == nowDate && quoteAge <= SwingClosingMaxDelayedMarketQuoteAge
                    : quoteDate == nowDate && quoteTime >= earlyClose.Value.AddMinutes(-30);
            }

            if (nowTime < new TimeOnly(12, 0))
                return quoteDate == nowDate && quoteAge <= SwingClosingMaxDelayedMarketQuoteAge;

            if (nowTime < new TimeOnly(13, 0))
                return quoteDate == nowDate && quoteTime >= new TimeOnly(11, 30);

            if (nowTime <= new TimeOnly(16, 10))
                return quoteDate == nowDate && quoteAge <= SwingClosingMaxDelayedMarketQuoteAge;

            return quoteDate == nowDate && quoteTime >= new TimeOnly(15, 30);
        }

        if (!allowPrevDayReview)
            return false;

        var prevHkTrading = GetPreviousTradingDay(Market.HK, nowDate, calendar);
        var prevHkClose = calendar?.GetEarlyCloseTime(Market.HK, prevHkTrading) ?? new TimeOnly(16, 0);
        return quoteDate == prevHkTrading && quoteTime >= prevHkClose.AddMinutes(-30);
    }

    private static bool IsUsQuoteFresh(
        DateTimeOffset utcNow,
        DateTimeOffset quoteTime,
        TimeSpan quoteAge,
        ITradingCalendar? calendar)
    {
        var nowEt = ChinaTimeHelper.ToUsEasternTime(utcNow);
        var nowEtDate = DateOnly.FromDateTime(nowEt.DateTime);
        var nowEtTime = TimeOnly.FromDateTime(nowEt.DateTime);

        var quoteEt = ChinaTimeHelper.ToUsEasternTime(quoteTime);
        var quoteEtDate = DateOnly.FromDateTime(quoteEt.DateTime);
        var quoteEtTime = TimeOnly.FromDateTime(quoteEt.DateTime);

        var isTodayUsTrading = IsMarketTradingDaySafe(Market.US, nowEtDate, calendar);
        if (isTodayUsTrading && nowEtTime >= new TimeOnly(9, 30))
        {
            var todayClose = calendar?.GetEarlyCloseTime(Market.US, nowEtDate) ?? new TimeOnly(16, 0);
            if (nowEtTime <= todayClose)
                return quoteEtDate == nowEtDate && quoteAge <= SwingClosingMaxDelayedMarketQuoteAge;

            return quoteEtDate == nowEtDate && quoteEtTime >= todayClose.AddMinutes(-30);
        }

        // Fresh pre-market quote on a US trading day
        if (isTodayUsTrading &&
            nowEtTime >= new TimeOnly(4, 0) &&
            quoteEtDate == nowEtDate &&
            quoteAge <= SwingClosingMaxDelayedMarketQuoteAge)
        {
            return true;
        }

        // Before regular open (e.g. Beijing 14:40 CST) or on US holiday/weekend:
        // must match the most recent completed US trading session's closing quote.
        var expectedUsDate = GetPreviousTradingDay(Market.US, nowEtDate, calendar);
        var expectedClose = calendar?.GetEarlyCloseTime(Market.US, expectedUsDate) ?? new TimeOnly(16, 0);
        return quoteEtDate == expectedUsDate && quoteEtTime >= expectedClose.AddMinutes(-30);
    }

    private static bool IsMarketTradingDaySafe(Market market, DateOnly localDate, ITradingCalendar? calendar) =>
        calendar is not null
            ? calendar.IsMarketTradingDay(market, localDate)
            : localDate.DayOfWeek is not (DayOfWeek.Saturday or DayOfWeek.Sunday);

    private static DateOnly GetPreviousTradingDay(Market market, DateOnly beforeDate, ITradingCalendar? calendar)
    {
        var cursor = beforeDate.AddDays(-1);
        for (var i = 0; i < 15; i++)
        {
            if (IsMarketTradingDaySafe(market, cursor, calendar))
                return cursor;
            cursor = cursor.AddDays(-1);
        }
        return beforeDate.AddDays(-1);
    }

    public static ActiveFundEstimateResult CalculateActiveFundEstimate(
        ActiveFundConfig fund,
        IReadOnlyDictionary<InstrumentId, Quote> quotes,
        DateOnly todayChinaDate,
        DateTimeOffset? utcNow = null,
        ITradingCalendar? calendar = null,
        bool forClosingAlert = false)
    {
        var factor = fund.PositionFactor > 0m ? fund.PositionFactor : DefaultPositionFactor;
        var breakdown = new List<HoldingQuoteContribution>(fund.Holdings.Count);
        decimal weightedChangeSum = 0m;
        decimal coveredWeight = 0m;
        decimal totalConfiguredWeight = 0m;
        int pricedCount = 0;
        DateTimeOffset? latestQuoteTime = null;

        var hasValidConfirmedNav = fund.LastConfirmedNav.HasValue &&
                                   IsValidPriceOrNav(fund.LastConfirmedNav.Value) &&
                                   (!fund.LastConfirmedNavDate.HasValue || fund.LastConfirmedNavDate.Value <= todayChinaDate);
        var confirmedDate = hasValidConfirmedNav ? fund.LastConfirmedNavDate : null;
        var cnOpen = IsMarketTradingDaySafe(Market.CN, todayChinaDate, calendar);
        var hkOpen = IsMarketTradingDaySafe(Market.HK, todayChinaDate, calendar);
        var allowHolidayReview = !cnOpen && !(hkOpen && fund.Holdings.Any(h => h.InstrumentId.Market == Market.HK));

        // Classify each quote once. A US close after midnight in China still belongs to the prior Eastern session.
        var observations = new List<(FundHolding Holding, Quote? Quote, DateOnly? TradingDate, bool Usable, bool ClosedReference)>(fund.Holdings.Count);
        DateOnly? latestQuoteDate = null;
        var hasTodayDomesticQuote = false;
        foreach (var h in fund.Holdings)
        {
            var market = h.InstrumentId.Market;
            var closedToday = (market == Market.CN && !cnOpen) || (market == Market.HK && !hkOpen);
            quotes.TryGetValue(h.InstrumentId, out var q);
            var usable = h.WeightPercent > 0m && q is { HasPrice: true, ChangePercent: not null } &&
                         q.DelayStatus != DelayStatus.Stale && string.IsNullOrWhiteSpace(q.Error);
            var closedReference = false;
            if (usable && utcNow.HasValue)
            {
                usable = IsQuoteFreshForEvaluation(h.InstrumentId, q!, utcNow.Value, todayChinaDate, calendar,
                    forClosingAlert, allowPreviousDayReview: !closedToday || allowHolidayReview);
                closedReference = !usable && closedToday;
            }

            DateOnly? tradingDate = null;
            if (usable && q?.QuoteTime is { } timestamp)
            {
                tradingDate = ChinaTimeHelper.GetMarketLocalDate(market, timestamp);
                if (!latestQuoteDate.HasValue || tradingDate > latestQuoteDate)
                    latestQuoteDate = tradingDate;
                if (market is Market.CN or Market.HK && tradingDate == todayChinaDate)
                    hasTodayDomesticQuote = true;
            }
            observations.Add((h, q, tradingDate, usable, closedReference));
        }

        // Decide inclusion only after seeing every valid session, independently of the configured holding order.
        var hasUnconfirmedSession = latestQuoteDate > confirmedDate;
        foreach (var (h, q, tradingDate, available, isClosedHolidayRef) in observations)
        {
            var weight = Math.Max(0m, h.WeightPercent);
            totalConfiguredWeight += weight;
            var previousDomesticClose = hasTodayDomesticQuote && h.InstrumentId.Market is Market.CN or Market.HK &&
                                        tradingDate < todayChinaDate;
            var alreadyInNav = hasUnconfirmedSession && tradingDate <= confirmedDate;
            var usable = available && !previousDomesticClose && !alreadyInNav;

            if (usable && q is not null)
            {
                weightedChangeSum += weight * q.ChangePercent!.Value;
                coveredWeight += weight;
                pricedCount++;
                if (q.QuoteTime.HasValue && (!latestQuoteTime.HasValue || q.QuoteTime.Value > latestQuoteTime.Value))
                {
                    latestQuoteTime = q.QuoteTime.Value;
                }
            }

            breakdown.Add(new HoldingQuoteContribution(
                string.IsNullOrWhiteSpace(h.Code) ? h.InstrumentId.Code : h.Code,
                string.IsNullOrWhiteSpace(h.Name) ? (q?.Name ?? h.Code) : h.Name,
                weight,
                q?.LastPrice,
                q?.ChangePercent,
                usable,
                q?.Source,
                isClosedHolidayRef));
        }

        decimal? estChangePct = coveredWeight > 0m
            ? Math.Round((weightedChangeSum / coveredWeight) * factor, 2, MidpointRounding.AwayFromZero)
            : null;

        var isOfficialConfirmed = confirmedDate.HasValue &&
                                  (latestQuoteDate.HasValue ? confirmedDate >= latestQuoteDate : confirmedDate == todayChinaDate);

        decimal? estNav = null;
        if (isOfficialConfirmed)
        {
            estNav = fund.LastConfirmedNav;
        }
        else if (hasValidConfirmedNav && estChangePct.HasValue)
        {
            try
            {
                estNav = Math.Round(fund.LastConfirmedNav!.Value * (1m + estChangePct.Value / 100m), 4, MidpointRounding.AwayFromZero);
            }
            catch (OverflowException)
            {
                estNav = null;
            }
        }

        var effectiveDailyPct = isOfficialConfirmed && fund.LastConfirmedChangePercent.HasValue
            ? fund.LastConfirmedChangePercent
            : estChangePct;

        SwingEvaluation swing;
        if (fund.AnchorNav.HasValue && IsValidPriceOrNav(fund.AnchorNav.Value))
        {
            if (isOfficialConfirmed || estNav.HasValue)
            {
                swing = EvaluatePriceSwing(estNav, fund.AnchorNav, fund.BuyThresholdPercent, fund.SellThresholdPercent);
            }
            else
            {
                // No valid intraday holding quotes and no today official NAV confirmation:
                // keep historical NAV visible in summary/tooltip, but never light up active Buy/Sell highlight.
                var detail = hasValidConfirmedNav
                    ? $"基准净值：{FormatNumber(fund.AnchorNav.Value)} | 上次确认净值：{FormatNumber(fund.LastConfirmedNav!.Value)}（当前暂无有效实时行情，等待刷新）"
                    : $"基准净值：{FormatNumber(fund.AnchorNav.Value)}（当前暂无有效实时行情）";
                swing = new SwingEvaluation(null, SwingSignalState.None, false, "", detail);
            }
        }
        else if ((fund.BuyThresholdPercent.HasValue || fund.SellThresholdPercent.HasValue) && effectiveDailyPct.HasValue)
        {
            var signal = EvaluateSignal(effectiveDailyPct.Value, fund.BuyThresholdPercent, fund.SellThresholdPercent);
            var sign = effectiveDailyPct.Value > 0m ? "+" : "";
            var badge = signal switch
            {
                SwingSignalState.BuyZone => $"买 {sign}{effectiveDailyPct.Value:0.00}%",
                SwingSignalState.SellZone => $"卖 {sign}{effectiveDailyPct.Value:0.00}%",
                _ => ""
            };
            var basisLabel = isOfficialConfirmed && fund.LastConfirmedChangePercent.HasValue ? "官方日涨跌" : "盘中推算";
            var detail = signal == SwingSignalState.None
                ? $"{basisLabel} {sign}{effectiveDailyPct.Value:0.00}%（未设置锚点净值，按当日涨跌幅比对阈值）"
                : $"{basisLabel} {sign}{effectiveDailyPct.Value:0.00}%，已触及{(signal == SwingSignalState.BuyZone ? "买入" : "卖出")}阈值";
            swing = new SwingEvaluation(effectiveDailyPct.Value, signal, !isOfficialConfirmed, badge, detail);
        }
        else
        {
            swing = new SwingEvaluation(null, SwingSignalState.None, false, "", "");
        }

        var feeStatus = EvaluateSevenDayFeeFree(fund.LastAddPositionDate, todayChinaDate);

        return new ActiveFundEstimateResult(
            fund,
            estChangePct,
            estNav,
            Math.Round(coveredWeight, 2, MidpointRounding.AwayFromZero),
            Math.Round(totalConfiguredWeight, 2, MidpointRounding.AwayFromZero),
            pricedCount,
            fund.Holdings.Count,
            latestQuoteTime,
            breakdown,
            swing,
            feeStatus,
            isOfficialConfirmed,
            hasValidConfirmedNav ? fund.LastConfirmedNav : null,
            hasValidConfirmedNav ? fund.LastConfirmedNavDate : null,
            hasValidConfirmedNav ? fund.LastConfirmedChangePercent : null);
    }

    public static IReadOnlyList<SwingClosingAlertItem> EvaluateSwingClosingHits(
        AppSettings settings,
        IReadOnlyDictionary<InstrumentId, Quote> quotes,
        DateOnly todayChinaDate,
        DateTimeOffset? utcNow = null,
        ITradingCalendar? calendar = null) =>
        EvaluateSwingClosingBatch(settings, quotes, todayChinaDate, utcNow, calendar).Hits;

    /// <summary>
    /// Uses the same evaluation for alerts and batch completion. A quote with a price but
    /// no change percentage can price a watchlist item while its fund still needs data.
    /// </summary>
    public static (IReadOnlyList<SwingClosingAlertItem> Hits, bool HasPendingTargets) EvaluateSwingClosingBatch(
        AppSettings settings,
        IReadOnlyDictionary<InstrumentId, Quote> quotes,
        DateOnly todayChinaDate,
        DateTimeOffset? utcNow,
        ITradingCalendar? calendar)
    {
        var hits = new List<SwingClosingAlertItem>();
        var pending = false;

        foreach (var inst in settings.Watchlist)
        {
            if (!inst.AnchorPrice.HasValue || inst.AnchorPrice.Value <= 0m)
                continue;
            if (!inst.BuyThresholdPercent.HasValue && !inst.SellThresholdPercent.HasValue)
                continue;

            if (!quotes.TryGetValue(inst.Id, out var q) || !q.HasPrice ||
                q.DelayStatus == DelayStatus.Stale || !string.IsNullOrWhiteSpace(q.Error) ||
                (utcNow.HasValue && !IsQuoteFreshForSwingClosing(inst.Id, q, utcNow.Value, todayChinaDate, calendar)) ||
                (!utcNow.HasValue && inst.Id.Market is Market.CN or Market.HK &&
                 (!q.QuoteTime.HasValue || ChinaTimeHelper.GetChinaDate(q.QuoteTime.Value) < todayChinaDate)))
            {
                pending = true;
                continue;
            }

            var eval = EvaluatePriceSwing(q.LastPrice, inst.AnchorPrice, inst.BuyThresholdPercent, inst.SellThresholdPercent);
            if (eval.Signal == SwingSignalState.None)
                continue;

            var fee = EvaluateSevenDayFeeFree(inst.LastAddPositionDate, todayChinaDate);
            var threshold = eval.Signal == SwingSignalState.BuyZone
                ? inst.BuyThresholdPercent
                : inst.SellThresholdPercent;
            var priceText = q.LastPrice!.Value < 10m ? q.LastPrice.Value.ToString("0.000") : q.LastPrice.Value.ToString("N2");

            hits.Add(new SwingClosingAlertItem(
                inst.Id.CanonicalKey,
                inst.Name,
                inst.DisplayCode,
                eval.Signal,
                q.ChangePercent,
                eval.CumulativePercent,
                threshold,
                priceText,
                fee,
                IsActiveFund: false));
        }

        foreach (var fund in settings.ActiveFunds.Where(f => f.IsEnabled))
        {
            if (!fund.BuyThresholdPercent.HasValue && !fund.SellThresholdPercent.HasValue)
                continue;

            var est = CalculateActiveFundEstimate(fund, quotes, todayChinaDate, utcNow, calendar, forClosingAlert: true);
            var hasTodayOfficialNav = est.IsOfficialNavConfirmedForLatestQuoteDay
                                      && est.OfficialConfirmedNavDate.HasValue
                                      && est.OfficialConfirmedNavDate.Value == todayChinaDate;
            var hasFreshHoldingQuote = utcNow.HasValue
                ? est.PricedHoldingsCount > 0
                : (est.PricedHoldingsCount > 0 &&
                   est.LatestQuoteTime.HasValue &&
                   ChinaTimeHelper.GetChinaDate(est.LatestQuoteTime.Value) == todayChinaDate);
            if ((!hasTodayOfficialNav && !hasFreshHoldingQuote) || !est.Swing.CumulativePercent.HasValue)
            {
                pending = true;
                continue;
            }

            if (est.Swing.Signal == SwingSignalState.None)
                continue;

            var threshold = est.Swing.Signal == SwingSignalState.BuyZone
                ? fund.BuyThresholdPercent
                : fund.SellThresholdPercent;
            var displayPct = est.EffectiveDisplayChangePercent;
            var estText = displayPct.HasValue
                ? $"{(est.IsOfficialNavConfirmedForLatestQuoteDay ? "官方" : "估值")} {(displayPct.Value > 0m ? "+" : "")}{displayPct.Value:0.00}%"
                : "估值 --";

            hits.Add(new SwingClosingAlertItem(
                $"FUND:{fund.Id}",
                fund.Name,
                string.IsNullOrWhiteSpace(fund.FundCode) ? "主动估值" : fund.FundCode,
                est.Swing.Signal,
                displayPct,
                est.Swing.CumulativePercent,
                threshold,
                estText,
                est.FeeStatus,
                IsActiveFund: true));
        }

        return (hits, pending);
    }

    public static bool IsValidSixDigitFundCode(string? code)
    {
        if (string.IsNullOrWhiteSpace(code))
            return false;
        var trimmed = code.Trim();
        return trimmed.Length == 6 && trimmed.All(char.IsDigit);
    }

    public static bool CanApplyOfficialNav(
        ActiveFundConfig target,
        decimal? incomingNav,
        DateOnly? incomingDate,
        decimal? incomingChangePercent,
        DateOnly? maxValidNavDate = null,
        long? incomingSequence = null) =>
        IsEligibleNav(target, incomingNav, incomingDate, maxValidNavDate, incomingSequence) &&
        (target.LastConfirmedNav != incomingNav || target.LastConfirmedNavDate != incomingDate ||
         target.LastConfirmedChangePercent != incomingChangePercent);

    private static bool IsEligibleNav(
        ActiveFundConfig target,
        decimal? incomingNav,
        DateOnly? incomingDate,
        DateOnly? maxValidNavDate,
        long? incomingSequence)
    {
        if (!incomingNav.HasValue || !IsValidPriceOrNav(incomingNav.Value))
            return false;

        // Reject future-dated official NAV responses
        if (maxValidNavDate.HasValue && incomingDate.HasValue && incomingDate.Value > maxValidNavDate.Value)
            return false;

        var targetDateIsInvalidFuture = maxValidNavDate.HasValue &&
                                        target.LastConfirmedNavDate.HasValue &&
                                        target.LastConfirmedNavDate.Value > maxValidNavDate.Value;

        if (target.LastConfirmedNavDate.HasValue && !targetDateIsInvalidFuture &&
            (!incomingDate.HasValue || incomingDate.Value < target.LastConfirmedNavDate.Value))
            return false;

        // A manual override clears the date. An older in-flight response must not undo it.
        if (!targetDateIsInvalidFuture && incomingSequence < target.NavUpdateSequence &&
            (!target.LastConfirmedNavDate.HasValue || incomingDate == target.LastConfirmedNavDate))
            return false;

        return true;
    }

    /// <summary>Returns true only for changed values. An identical valid observation still orders concurrent requests.</summary>
    public static bool TryApplyOfficialNav(
        ActiveFundConfig target,
        decimal? incomingNav,
        DateOnly? incomingDate,
        decimal? incomingChangePercent,
        DateTimeOffset? updatedAtUtc = null,
        DateOnly? maxValidNavDate = null,
        long? incomingSequence = null)
    {
        if (!IsEligibleNav(target, incomingNav, incomingDate, maxValidNavDate, incomingSequence))
            return false;

        if (target.LastConfirmedNav == incomingNav && target.LastConfirmedNavDate == incomingDate &&
            target.LastConfirmedChangePercent == incomingChangePercent)
        {
            if (incomingSequence > target.NavUpdateSequence)
                target.NavUpdateSequence = incomingSequence.Value;
            return false;
        }

        target.LastConfirmedNav = incomingNav;
        target.LastConfirmedNavDate = incomingDate;
        target.LastConfirmedChangePercent = incomingChangePercent;
        if (updatedAtUtc.HasValue)
            target.LastNavUpdatedAt = updatedAtUtc;
        target.NavUpdateSequence = incomingSequence ?? NextNavUpdateSequence();
        return true;
    }

    /// <summary>
    /// Synthesizes Daily / Weekly / Monthly / Yearly Net-Worth K-line bars from official daily mutual fund NAV history
    /// (the same approach used by Alipay / Tiantian Fund since OTC funds publish only one official closing NAV per trading day).
    /// </summary>
    public static KlineSeries BuildFundNavKlineSeries(
        ActiveFundConfig fund,
        IReadOnlyList<FundNavHistoryPoint> navHistory,
        ChartPeriod period,
        int maxBars = 80,
        bool isTruncatedFallback = false)
    {
        var code = string.IsNullOrWhiteSpace(fund.FundCode) ? fund.Id : fund.FundCode.Trim();
        var syntheticId = new InstrumentId(Market.CN, AssetType.Etf, "FUND" + code);
        var effectivePeriod = period == ChartPeriod.Intraday ? ChartPeriod.Daily : period;

        if (isTruncatedFallback && effectivePeriod != ChartPeriod.Daily)
        {
            var periodLabel = effectivePeriod switch
            {
                ChartPeriod.Weekly => "净值周K",
                ChartPeriod.Monthly => "净值月K",
                ChartPeriod.Yearly => "净值年K",
                _ => "净值K线"
            };
            return new KlineSeries
            {
                InstrumentId = syntheticId,
                Period = effectivePeriod,
                Source = "Eastmoney",
                IsSupported = false,
                StatusMessage = $"完整历史净值接口暂不可用（当前仅获取到近20日净值），暂不生成{periodLabel}以免失真；请点击刷新重试或切换至日K查看"
            };
        }

        if (navHistory.Count == 0)
        {
            return new KlineSeries
            {
                InstrumentId = syntheticId,
                Period = effectivePeriod,
                Source = "Eastmoney",
                IsSupported = false,
                StatusMessage = "暂未获取到该基金的官方历史净值数据"
            };
        }

        var ordered = navHistory
            .Where(p => p.Nav > 0m)
            .OrderBy(p => p.Date)
            .ToList();

        if (ordered.Count == 0)
        {
            return new KlineSeries
            {
                InstrumentId = syntheticId,
                Period = effectivePeriod,
                Source = "Eastmoney",
                IsSupported = false,
                StatusMessage = "该基金暂无有效历史净值"
            };
        }

        var bars = new List<KlineBar>();
        if (effectivePeriod == ChartPeriod.Daily)
        {
            for (var i = 0; i < ordered.Count; i++)
            {
                var close = ordered[i].Nav;
                var open = i > 0 ? ordered[i - 1].Nav : close;
                bars.Add(new KlineBar(
                    ordered[i].Date,
                    open,
                    close,
                    Math.Max(open, close),
                    Math.Min(open, close)));
            }
        }
        else if (effectivePeriod == ChartPeriod.Weekly)
        {
            decimal? prevWeekClose = null;
            foreach (var grp in ordered.GroupBy(p =>
                     {
                         var dt = p.Date.ToDateTime(TimeOnly.MinValue);
                         return (System.Globalization.ISOWeek.GetYear(dt), System.Globalization.ISOWeek.GetWeekOfYear(dt));
                     }))
            {
                var pts = grp.ToList();
                var open = prevWeekClose ?? pts[0].Nav;
                var close = pts[^1].Nav;
                var high = Math.Max(open, pts.Max(x => x.Nav));
                var low = Math.Min(open, pts.Min(x => x.Nav));
                bars.Add(new KlineBar(pts[^1].Date, open, close, high, low));
                prevWeekClose = close;
            }
        }
        else if (effectivePeriod == ChartPeriod.Monthly)
        {
            decimal? prevMonthClose = null;
            foreach (var grp in ordered.GroupBy(p => (p.Date.Year, p.Date.Month)))
            {
                var pts = grp.ToList();
                var open = prevMonthClose ?? pts[0].Nav;
                var close = pts[^1].Nav;
                var high = Math.Max(open, pts.Max(x => x.Nav));
                var low = Math.Min(open, pts.Min(x => x.Nav));
                bars.Add(new KlineBar(pts[^1].Date, open, close, high, low));
                prevMonthClose = close;
            }
        }
        else // Yearly
        {
            decimal? prevYearClose = null;
            foreach (var grp in ordered.GroupBy(p => p.Date.Year))
            {
                var pts = grp.ToList();
                var open = prevYearClose ?? pts[0].Nav;
                var close = pts[^1].Nav;
                var high = Math.Max(open, pts.Max(x => x.Nav));
                var low = Math.Min(open, pts.Min(x => x.Nav));
                bars.Add(new KlineBar(pts[^1].Date, open, close, high, low));
                prevYearClose = close;
            }
        }

        var limit = Math.Clamp(maxBars, 20, 240);
        if (bars.Count > limit)
        {
            bars = bars.Skip(bars.Count - limit).ToList();
        }

        return new KlineSeries
        {
            InstrumentId = syntheticId,
            Period = effectivePeriod,
            Bars = bars,
            Source = "Eastmoney",
            IsSupported = bars.Count > 0,
            StatusMessage = bars.Count == 0 ? "暂无足够的历史净值合成 K 线" : null
        };
    }

    public static FundHolding CreateHoldingFromEastmoneyExchange(
        string rawCode,
        string? name,
        decimal weightPercent,
        string? newTexch)
    {
        var code = (rawCode ?? string.Empty).Trim().ToUpperInvariant();
        if (string.IsNullOrWhiteSpace(code))
            throw new ArgumentException("股票代码不能为空", nameof(rawCode));

        var ex = (newTexch ?? string.Empty).Trim();
        var cleanName = string.IsNullOrWhiteSpace(name) ? code : name.Trim();

        if (ex == "1" && code.Length == 6 && code.All(char.IsDigit))
        {
            var asset = code.StartsWith('5') ? AssetType.Etf : AssetType.Stock;
            return new FundHolding
            {
                InstrumentId = new InstrumentId(Market.CN, asset, "SH" + code),
                Code = code,
                Name = cleanName,
                WeightPercent = weightPercent,
                TencentCodeHint = "sh" + code,
                EastmoneySecIdHint = "1." + code
            };
        }

        if (ex == "0" && code.Length == 6 && code.All(char.IsDigit))
        {
            var isBj = code.StartsWith('8') || code.StartsWith('4') || code.StartsWith("92");
            var prefix = isBj ? "BJ" : "SZ";
            var asset = !isBj && (code.StartsWith("15") || code.StartsWith("16")) ? AssetType.Etf : AssetType.Stock;
            return new FundHolding
            {
                InstrumentId = new InstrumentId(Market.CN, asset, prefix + code),
                Code = code,
                Name = cleanName,
                WeightPercent = weightPercent,
                TencentCodeHint = prefix.ToLowerInvariant() + code,
                EastmoneySecIdHint = "0." + code
            };
        }

        if (ex == "116" && code.All(char.IsDigit))
        {
            var hkCode = code.PadLeft(5, '0');
            return new FundHolding
            {
                InstrumentId = new InstrumentId(Market.HK, AssetType.Stock, hkCode),
                Code = hkCode,
                Name = cleanName,
                WeightPercent = weightPercent,
                TencentCodeHint = "hk" + hkCode,
                EastmoneySecIdHint = "116." + hkCode
            };
        }

        if (ex is "105" or "106" or "107")
        {
            return new FundHolding
            {
                InstrumentId = new InstrumentId(Market.US, AssetType.Stock, code),
                Code = code,
                Name = cleanName,
                WeightPercent = weightPercent,
                TencentCodeHint = "us" + code,
                EastmoneySecIdHint = $"{ex}.{code}"
            };
        }

        return CreateHoldingFromCode(code, cleanName, weightPercent);
    }

    public static FundHolding CreateHoldingFromCode(string rawCode, string? name, decimal weightPercent)
    {
        var trimmed = (rawCode ?? string.Empty).Trim().ToUpperInvariant();
        if (string.IsNullOrWhiteSpace(trimmed))
            throw new ArgumentException("股票代码不能为空", nameof(rawCode));

        // Strip common prefixes like SH/SZ/BJ/HK/US
        if (trimmed.StartsWith("SH") && trimmed.Length == 8 && trimmed[2..].All(char.IsDigit))
        {
            var digits = trimmed[2..];
            var asset = digits.StartsWith('5') ? AssetType.Etf : AssetType.Stock;
            return new FundHolding
            {
                InstrumentId = new InstrumentId(Market.CN, asset, "SH" + digits),
                Code = digits,
                Name = string.IsNullOrWhiteSpace(name) ? digits : name.Trim(),
                WeightPercent = weightPercent,
                TencentCodeHint = "sh" + digits,
                EastmoneySecIdHint = "1." + digits
            };
        }

        if (trimmed.StartsWith("SZ") && trimmed.Length == 8 && trimmed[2..].All(char.IsDigit))
        {
            var digits = trimmed[2..];
            var asset = digits.StartsWith("15") || digits.StartsWith("16") ? AssetType.Etf : AssetType.Stock;
            return new FundHolding
            {
                InstrumentId = new InstrumentId(Market.CN, asset, "SZ" + digits),
                Code = digits,
                Name = string.IsNullOrWhiteSpace(name) ? digits : name.Trim(),
                WeightPercent = weightPercent,
                TencentCodeHint = "sz" + digits,
                EastmoneySecIdHint = "0." + digits
            };
        }

        if (trimmed.StartsWith("BJ") && trimmed.Length == 8 && trimmed[2..].All(char.IsDigit))
        {
            var digits = trimmed[2..];
            return new FundHolding
            {
                InstrumentId = new InstrumentId(Market.CN, AssetType.Stock, "BJ" + digits),
                Code = digits,
                Name = string.IsNullOrWhiteSpace(name) ? digits : name.Trim(),
                WeightPercent = weightPercent,
                TencentCodeHint = "bj" + digits,
                EastmoneySecIdHint = "0." + digits
            };
        }

        // Standard 6-digit A/B-share / ETF / BSE code (6xx/5xx/900xxx -> SH, 8xx/4xx/92x -> BJ, 0xx/2xx/3xx/15x/16x -> SZ)
        if (trimmed.Length == 6 && trimmed.All(char.IsDigit))
        {
            var isSh = trimmed.StartsWith('6') || trimmed.StartsWith('5') || trimmed.StartsWith("900");
            var isBj = !isSh && (trimmed.StartsWith('8') || trimmed.StartsWith('4') || trimmed.StartsWith("92"));
            var prefix = isSh ? "SH" : (isBj ? "BJ" : "SZ");
            var emPrefix = isSh ? "1" : "0";
            var asset = (isSh && trimmed.StartsWith('5')) || (!isSh && !isBj && (trimmed.StartsWith("15") || trimmed.StartsWith("16")))
                ? AssetType.Etf
                : AssetType.Stock;
            return new FundHolding
            {
                InstrumentId = new InstrumentId(Market.CN, asset, prefix + trimmed),
                Code = trimmed,
                Name = string.IsNullOrWhiteSpace(name) ? trimmed : name.Trim(),
                WeightPercent = weightPercent,
                TencentCodeHint = prefix.ToLowerInvariant() + trimmed,
                EastmoneySecIdHint = $"{emPrefix}.{trimmed}"
            };
        }

        // 5-digit HK stock code (or HK prefix)
        if ((trimmed.StartsWith("HK") && trimmed[2..].All(char.IsDigit)) ||
            (trimmed.Length == 5 && trimmed.All(char.IsDigit)))
        {
            var hkCode = trimmed.StartsWith("HK") ? trimmed[2..].PadLeft(5, '0') : trimmed;
            return new FundHolding
            {
                InstrumentId = new InstrumentId(Market.HK, AssetType.Stock, hkCode),
                Code = hkCode,
                Name = string.IsNullOrWhiteSpace(name) ? hkCode : name.Trim(),
                WeightPercent = weightPercent,
                TencentCodeHint = "hk" + hkCode,
                EastmoneySecIdHint = "116." + hkCode
            };
        }

        // US stock ticker fallback
        var usCode = trimmed.StartsWith("US.") ? trimmed[3..] : trimmed.StartsWith("US") && trimmed.Length > 2 && trimmed[2..].All(char.IsLetter) ? trimmed[2..] : trimmed;
        return new FundHolding
        {
            InstrumentId = new InstrumentId(Market.US, AssetType.Stock, usCode),
            Code = usCode,
            Name = string.IsNullOrWhiteSpace(name) ? usCode : name.Trim(),
            WeightPercent = weightPercent,
            TencentCodeHint = "us" + usCode,
            EastmoneySecIdHint = "105." + usCode
        };
    }

    public static ActiveFundConfig CreatePenghuaCarbonNeutralityPreset() => new()
    {
        Id = Guid.NewGuid().ToString("N")[..8],
        Name = "鹏华碳中和主题混合A",
        FundCode = "016530",
        PositionFactor = 0.9491m,
        IsEtfFeeder = false,
        HoldingsReportDate = "2026-09-30",
        IsEnabled = true,
        ShowInMiniWindow = true,
        BuyThresholdPercent = -3.5m,
        SellThresholdPercent = 6.0m,
        Holdings =
        [
            CreateHoldingFromCode("301550", "斯菱智驱", 7.49m),
            CreateHoldingFromCode("603667", "五洲新春", 6.94m),
            CreateHoldingFromCode("603009", "北特科技", 6.93m),
            CreateHoldingFromCode("688017", "绿的谐波", 6.78m),
            CreateHoldingFromCode("603119", "浙江荣泰", 5.96m),
            CreateHoldingFromCode("002779", "中坚科技", 5.82m),
            CreateHoldingFromCode("300969", "恒帅股份", 5.17m),
            CreateHoldingFromCode("301529", "福赛科技", 5.12m),
            CreateHoldingFromCode("300984", "金沃股份", 4.56m),
            CreateHoldingFromCode("603626", "科森科技", 3.85m)
        ]
    };

    public static ActiveFundConfig CreateHuaAnGoldEtfFeederCPreset() => new()
    {
        Id = Guid.NewGuid().ToString("N")[..8],
        Name = "华安黄金ETF联接C",
        FundCode = "000217",
        PositionFactor = 0.9253m,
        IsEtfFeeder = true,
        HoldingsReportDate = "2026-09-30",
        IsEnabled = true,
        ShowInMiniWindow = true,
        BuyThresholdPercent = -2.0m,
        SellThresholdPercent = 4.0m,
        Holdings =
        [
            CreateHoldingFromCode("518880", "黄金ETF华安", 92.53m)
        ]
    };

    private static SwingSignalState EvaluateSignal(decimal cumPct, decimal? buyThreshold, decimal? sellThreshold)
    {
        if (buyThreshold.HasValue && cumPct <= buyThreshold.Value)
            return SwingSignalState.BuyZone;
        if (sellThreshold.HasValue && cumPct >= sellThreshold.Value)
            return SwingSignalState.SellZone;
        return SwingSignalState.None;
    }

    private static string FormatNumber(decimal value) =>
        value < 10m ? value.ToString("0.0000").TrimEnd('0').TrimEnd('.') : value.ToString("N2");
}
