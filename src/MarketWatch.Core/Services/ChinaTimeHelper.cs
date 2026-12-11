using MarketWatch.Core.Interfaces;
using MarketWatch.Core.Models;

namespace MarketWatch.Core.Services;

public static class ChinaTimeHelper
{
    public static readonly TimeZoneInfo ChinaTimeZone = ResolveTimeZone(
        ["China Standard Time", "Asia/Shanghai"],
        TimeSpan.FromHours(8),
        "China Standard Time");

    public static readonly TimeZoneInfo UsEasternTimeZone = ResolveTimeZone(
        ["Eastern Standard Time", "America/New_York"],
        TimeSpan.FromHours(-5),
        "Eastern Standard Time");

    private static TimeZoneInfo ResolveTimeZone(string[] candidateIds, TimeSpan fallbackOffset, string fallbackName)
    {
        foreach (var id in candidateIds)
        {
            try
            {
                return TimeZoneInfo.FindSystemTimeZoneById(id);
            }
            catch (TimeZoneNotFoundException) { }
            catch (InvalidTimeZoneException) { }
        }
        return TimeZoneInfo.CreateCustomTimeZone(fallbackName, fallbackOffset, fallbackName, fallbackName);
    }

    public static DateTimeOffset ToChinaTime(DateTimeOffset instant) =>
        TimeZoneInfo.ConvertTime(instant, ChinaTimeZone);

    public static DateTimeOffset ToUsEasternTime(DateTimeOffset instant) =>
        TimeZoneInfo.ConvertTime(instant, UsEasternTimeZone);

    public static DateOnly GetChinaDate(DateTimeOffset instant) =>
        DateOnly.FromDateTime(ToChinaTime(instant).DateTime);

    public static TimeOnly GetChinaTimeOfDay(DateTimeOffset instant) =>
        TimeOnly.FromDateTime(ToChinaTime(instant).DateTime);

    public static DateTimeOffset CreateChinaDateTimeOffset(DateOnly date, TimeOnly time)
    {
        var dt = date.ToDateTime(time, DateTimeKind.Unspecified);
        return new DateTimeOffset(dt, ChinaTimeZone.GetUtcOffset(dt));
    }

    public static DateTimeOffset CreateUsEasternDateTimeOffset(DateOnly date, TimeOnly time)
    {
        var dt = date.ToDateTime(time, DateTimeKind.Unspecified);
        return new DateTimeOffset(dt, UsEasternTimeZone.GetUtcOffset(dt));
    }

    public static DateOnly GetMarketLocalDate(Market market, DateTimeOffset utcNow) =>
        market switch
        {
            Market.US => DateOnly.FromDateTime(ToUsEasternTime(utcNow).DateTime),
            _ => GetChinaDate(utcNow)
        };

    /// <summary>
    /// Computes accurate exchange session status for a specific instrument, splitting futures/spot venues
    /// (SGE Au99.99, SHFE/INE gold/silver/oil/metals, DCE/CZCE, CFFEX, GFEX, and CME/London global 24h sessions).
    /// </summary>
    public static MarketStatus ComputeInstrumentMarketStatus(
        Instrument instrument,
        DateTimeOffset utcNow,
        ITradingCalendar calendar)
    {
        if (instrument.Id.Market == Market.Futures)
        {
            return ComputeFuturesMarketStatus(instrument, utcNow, calendar);
        }

        var localDate = GetMarketLocalDate(instrument.Id.Market, utcNow);
        var isTradingDay = calendar.IsMarketTradingDay(instrument.Id.Market, localDate);
        var earlyClose = calendar.GetEarlyCloseTime(instrument.Id.Market, localDate);
        return ComputeMarketStatus(instrument.Id.Market, utcNow, isTradingDay, earlyClose);
    }

    private static MarketStatus ComputeFuturesMarketStatus(
        Instrument instrument,
        DateTimeOffset utcNow,
        ITradingCalendar calendar)
    {
        var secId = instrument.EastmoneySecIdHint?.Trim() ?? "";
        var mktPrefix = secId.Contains('.') ? secId[..secId.IndexOf('.')] : "";
        var code = instrument.Id.Code.Trim().ToUpperInvariant();

        // 1. Shanghai Gold Exchange (SGE: 118.* — Au99.99, Au(T+D), SHAU, Ag999)
        if (mktPrefix == "118" || code is "AU9999" or "AUTD" or "MAUTD" or "SHAU" or "AG999" or "AGTD")
        {
            var hasNightSession = code != "SHAU"; // SHAU is daytime benchmark fixing only
            return ComputeChinaSessionWithOptionalOvernight(
                utcNow,
                calendar,
                dayStart: new TimeOnly(9, 0),
                morningEnd: new TimeOnly(11, 30),
                afternoonStart: new TimeOnly(13, 30),
                dayEnd: new TimeOnly(15, 30),
                nightStart: hasNightSession ? new TimeOnly(20, 0) : null,
                sameDayNightEnd: null,
                nextDayOvernightEnd: hasNightSession ? new TimeOnly(2, 30) : null);
        }

        // 2. SHFE (113.*) & INE (142.*) — Gold/Silver/Crude Oil trade night until 02:30; base metals until 01:00; others until 23:00
        if (mktPrefix is "113" or "142" || code is "AUM" or "AU0" or "AGM" or "AG0" or "CUM" or "CU0" or "SCM" or "SC0")
        {
            var isUntil0230 = mktPrefix == "142" ||
                              code.StartsWith("AU", StringComparison.Ordinal) ||
                              code.StartsWith("AG", StringComparison.Ordinal) ||
                              code.StartsWith("SC", StringComparison.Ordinal);
            var isUntil0100 = !isUntil0230 && (
                code.StartsWith("CU", StringComparison.Ordinal) ||
                code.StartsWith("AL", StringComparison.Ordinal) ||
                code.StartsWith("ZN", StringComparison.Ordinal) ||
                code.StartsWith("PB", StringComparison.Ordinal) ||
                code.StartsWith("NI", StringComparison.Ordinal) ||
                code.StartsWith("SN", StringComparison.Ordinal) ||
                code.StartsWith("SS", StringComparison.Ordinal) ||
                code.StartsWith("AO", StringComparison.Ordinal) ||
                code.StartsWith("BC", StringComparison.Ordinal));

            return ComputeChinaSessionWithOptionalOvernight(
                utcNow,
                calendar,
                dayStart: new TimeOnly(9, 0),
                morningEnd: new TimeOnly(11, 30),
                afternoonStart: new TimeOnly(13, 30),
                dayEnd: new TimeOnly(15, 0),
                nightStart: new TimeOnly(21, 0),
                sameDayNightEnd: (!isUntil0230 && !isUntil0100) ? new TimeOnly(23, 0) : null,
                nextDayOvernightEnd: isUntil0230
                    ? new TimeOnly(2, 30)
                    : isUntil0100 ? new TimeOnly(1, 0) : null);
        }

        // 3. DCE (114.*) & CZCE (115.*) — day 09:00-11:30 / 13:30-15:00, night 21:00-23:00
        if (mktPrefix is "114" or "115")
        {
            return ComputeChinaSessionWithOptionalOvernight(
                utcNow,
                calendar,
                dayStart: new TimeOnly(9, 0),
                morningEnd: new TimeOnly(11, 30),
                afternoonStart: new TimeOnly(13, 30),
                dayEnd: new TimeOnly(15, 0),
                nightStart: new TimeOnly(21, 0),
                sameDayNightEnd: new TimeOnly(23, 0),
                nextDayOvernightEnd: null);
        }

        // 4. CFFEX (220.* — equity index & treasury futures, daytime only)
        if (mktPrefix == "220")
        {
            return ComputeChinaSessionWithOptionalOvernight(
                utcNow,
                calendar,
                dayStart: new TimeOnly(9, 30),
                morningEnd: new TimeOnly(11, 30),
                afternoonStart: new TimeOnly(13, 0),
                dayEnd: new TimeOnly(15, 15),
                nightStart: null,
                sameDayNightEnd: null,
                nextDayOvernightEnd: null);
        }

        // 5. GFEX (225.* — Guangzhou Futures Exchange, daytime only)
        if (mktPrefix == "225")
        {
            return ComputeChinaSessionWithOptionalOvernight(
                utcNow,
                calendar,
                dayStart: new TimeOnly(9, 0),
                morningEnd: new TimeOnly(11, 30),
                afternoonStart: new TimeOnly(13, 30),
                dayEnd: new TimeOnly(15, 0),
                nightStart: null,
                sameDayNightEnd: null,
                nextDayOvernightEnd: null);
        }

        // 6. CME (COMEX 101 / NYMEX 102 / CBOT 103), ICE (112), Global Spot Metals (122 XAU/XAG), etc.
        // Uses US Eastern Time (DST-aware): Sun 18:00 ET ~ Fri 17:00 ET, daily maintenance break 17:00-18:00 ET Mon-Thu.
        return ComputeGlobalFuturesMarketStatus(utcNow);
    }

    private static MarketStatus ComputeChinaSessionWithOptionalOvernight(
        DateTimeOffset utcNow,
        ITradingCalendar calendar,
        TimeOnly dayStart,
        TimeOnly morningEnd,
        TimeOnly afternoonStart,
        TimeOnly dayEnd,
        TimeOnly? nightStart,
        TimeOnly? sameDayNightEnd,
        TimeOnly? nextDayOvernightEnd)
    {
        var cst = ToChinaTime(utcNow);
        var date = DateOnly.FromDateTime(cst.DateTime);
        var t = TimeOnly.FromDateTime(cst.DateTime);

        // Post-midnight continuation belongs to the previous calendar day's night session (e.g. Fri night -> Sat 00:00-02:30)
        if (nextDayOvernightEnd.HasValue && t <= nextDayOvernightEnd.Value)
        {
            return HasChinaNightSession(date.AddDays(-1), calendar)
                ? MarketStatus.Trading
                : MarketStatus.Closed;
        }

        if (!calendar.IsMarketTradingDay(Market.CN, date))
            return MarketStatus.Closed;

        if (t >= dayStart && t <= morningEnd)
            return MarketStatus.Trading;
        if (t > morningEnd && t < afternoonStart)
            return MarketStatus.LunchBreak;
        if (t >= afternoonStart && t <= dayEnd)
            return MarketStatus.Trading;

        if (nightStart.HasValue && t >= nightStart.Value && HasChinaNightSession(date, calendar))
        {
            if (nextDayOvernightEnd.HasValue)
                return MarketStatus.Trading;
            if (sameDayNightEnd.HasValue && t <= sameDayNightEnd.Value)
                return MarketStatus.Trading;
        }

        return MarketStatus.Closed;
    }

    private static bool HasChinaNightSession(DateOnly eveningDate, ITradingCalendar calendar)
    {
        if (!calendar.IsMarketTradingDay(Market.CN, eveningDate))
            return false;

        // China futures/SGE suspend night trading on the evening immediately preceding a statutory holiday
        var nextWorkday = eveningDate.DayOfWeek == DayOfWeek.Friday
            ? eveningDate.AddDays(3)
            : eveningDate.AddDays(1);
        return calendar.IsMarketTradingDay(Market.CN, nextWorkday);
    }

    private static MarketStatus ComputeGlobalFuturesMarketStatus(DateTimeOffset utcNow)
    {
        var et = ToUsEasternTime(utcNow);
        var etTime = TimeOnly.FromDateTime(et.DateTime);

        if (et.DayOfWeek == DayOfWeek.Saturday)
            return MarketStatus.Closed;
        if (et.DayOfWeek == DayOfWeek.Sunday)
            return etTime >= new TimeOnly(18, 0) ? MarketStatus.Trading : MarketStatus.Closed;
        if (et.DayOfWeek == DayOfWeek.Friday && etTime >= new TimeOnly(17, 0))
            return MarketStatus.Closed;

        // Mon-Thu daily 1-hour settlement/maintenance break (17:00 - 18:00 ET)
        if (etTime >= new TimeOnly(17, 0) && etTime < new TimeOnly(18, 0))
            return MarketStatus.Closed;

        return MarketStatus.Trading;
    }

    /// <summary>
    /// Computes standard exchange session status using the market's local timezone (including US DST and official early closures).
    /// </summary>
    public static MarketStatus ComputeMarketStatus(
        Market market,
        DateTimeOffset utcNow,
        bool isMarketTradingDay,
        TimeOnly? earlyCloseTime = null)
    {
        if (market == Market.Futures)
        {
            return ComputeGlobalFuturesMarketStatus(utcNow);
        }

        if (!isMarketTradingDay)
            return MarketStatus.Closed;

        if (market == Market.US)
        {
            var et = ToUsEasternTime(utcNow);
            var t = TimeOnly.FromDateTime(et.DateTime);
            var regularClose = earlyCloseTime ?? new TimeOnly(16, 0);
            var afterHoursEnd = earlyCloseTime.HasValue ? regularClose.AddHours(4) : new TimeOnly(20, 0);

            if (t >= new TimeOnly(4, 0) && t < new TimeOnly(9, 30))
                return MarketStatus.PreMarket;
            if (t >= new TimeOnly(9, 30) && t <= regularClose)
                return MarketStatus.Trading;
            if (t > regularClose && t <= afterHoursEnd)
                return MarketStatus.AfterHours;
            return MarketStatus.Closed;
        }

        var cst = ToChinaTime(utcNow);
        var ct = TimeOnly.FromDateTime(cst.DateTime);

        if (market == Market.HK)
        {
            if (ct >= new TimeOnly(9, 0) && ct < new TimeOnly(9, 30))
                return MarketStatus.PreMarket;

            // Half-day eves (e.g. LNY/Christmas/NY Eve): morning session only, closed after 12:08
            if (earlyCloseTime.HasValue)
            {
                if (ct >= new TimeOnly(9, 30) && ct <= earlyCloseTime.Value)
                    return MarketStatus.Trading;
                return MarketStatus.Closed;
            }

            if (ct >= new TimeOnly(9, 30) && ct < new TimeOnly(12, 0))
                return MarketStatus.Trading;
            if (ct >= new TimeOnly(12, 0) && ct < new TimeOnly(13, 0))
                return MarketStatus.LunchBreak;
            if (ct >= new TimeOnly(13, 0) && ct <= new TimeOnly(16, 10))
                return MarketStatus.Trading;
            return MarketStatus.Closed;
        }

        // CN A-share
        if (ct >= new TimeOnly(9, 15) && ct < new TimeOnly(9, 30))
            return MarketStatus.PreMarket;
        if (ct >= new TimeOnly(9, 30) && ct <= new TimeOnly(11, 30))
            return MarketStatus.Trading;
        if (ct > new TimeOnly(11, 30) && ct < new TimeOnly(13, 0))
            return MarketStatus.LunchBreak;
        if (ct >= new TimeOnly(13, 0) && ct <= new TimeOnly(15, 0))
            return MarketStatus.Trading;
        return MarketStatus.Closed;
    }

    public static string GetDefaultCurrency(Market market) => market switch
    {
        Market.HK => "HKD",
        Market.CN => "CNY",
        Market.US => "USD",
        _ => ""
    };
}
