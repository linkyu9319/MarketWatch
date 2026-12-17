#if WINDOWS
using MarketWatch.App.Services;
using MarketWatch.App.ViewModels;
using MarketWatch.Core.Interfaces;
using MarketWatch.Core.Models;
using MarketWatch.Core.Services;
using MarketWatch.Infrastructure.Calendar;
using MarketWatch.Infrastructure.Providers;
using MarketWatch.Infrastructure.Storage;
using Xunit;

namespace MarketWatch.Tests;

[Collection("WpfUi")]
public sealed partial class FundSwingAndEstimateTests(WpfApplicationFixture wpf)
{
    [Fact]
    public void EvaluatePriceSwing_ComputesCumulativeReturnAndBuySellHighlights()
    {
        var buyHit = FundSwingCalculator.EvaluatePriceSwing(3460m, 3600m, -3.5m, 6.0m);
        Assert.Equal(-3.89m, buyHit.CumulativePercent);
        Assert.Equal(SwingSignalState.BuyZone, buyHit.Signal);
        Assert.Equal("买 -3.89%", buyHit.BadgeText);

        var sellHit = FundSwingCalculator.EvaluatePriceSwing(3830m, 3600m, -3.5m, 6.0m);
        Assert.Equal(6.39m, sellHit.CumulativePercent);
        Assert.Equal(SwingSignalState.SellZone, sellHit.Signal);
        Assert.Equal("卖 +6.39%", sellHit.BadgeText);

        var neutral = FundSwingCalculator.EvaluatePriceSwing(3650m, 3600m, -3.5m, 6.0m);
        Assert.Equal(1.39m, neutral.CumulativePercent);
        Assert.Equal(SwingSignalState.None, neutral.Signal);
        Assert.Equal("锚 +1.39%", neutral.BadgeText);

        var missingQuote = FundSwingCalculator.EvaluatePriceSwing(null, 3600m, -3.5m, 6.0m);
        Assert.Null(missingQuote.CumulativePercent);
        Assert.Equal(SwingSignalState.None, missingQuote.Signal);
    }

    [Fact]
    public void ActiveFundEstimate_ComputesPenghuaWeightedFormulaAndExcludesMissingHoldings()
    {
        var preset = FundSwingCalculator.CreatePenghuaCarbonNeutralityPreset();
        Assert.Equal(10, preset.Holdings.Count);
        Assert.Equal(0.9491m, preset.PositionFactor);

        // Verify classic 5-holding weighted formula with 0.92 factor + partial coverage exclusion
        var fund = preset.Clone();
        fund.PositionFactor = 0.92m;
        fund.Holdings = fund.Holdings.Take(5).ToList();
        fund.AnchorNav = 1.0000m;
        fund.LastConfirmedNav = 1.0550m;
        fund.LastConfirmedNavDate = new DateOnly(2026, 11, 30);
        fund.SellThresholdPercent = 6.0m;
        fund.LastAddPositionDate = new DateOnly(2026, 11, 27);

        var now = new DateTimeOffset(2026, 12, 1, 14, 35, 0, TimeSpan.FromHours(8));
        var quotes = new Dictionary<InstrumentId, Quote>
        {
            [fund.Holdings[0].InstrumentId] = MakeQuote(fund.Holdings[0].InstrumentId, "斯菱智驱", 127.95m, -1.73m, now),
            [fund.Holdings[1].InstrumentId] = MakeQuote(fund.Holdings[1].InstrumentId, "五洲新春", 53.87m, 0.32m, now),
            [fund.Holdings[2].InstrumentId] = MakeQuote(fund.Holdings[2].InstrumentId, "北特科技", 54.65m, 10.00m, now),
            [fund.Holdings[3].InstrumentId] = MakeQuote(fund.Holdings[3].InstrumentId, "绿的谐波", 290.64m, -6.25m, now),
            [fund.Holdings[4].InstrumentId] = MakeQuote(fund.Holdings[4].InstrumentId, "浙江荣泰", 59.90m, 2.76m, now)
        };

        var today = new DateOnly(2026, 12, 1);
        var est = FundSwingCalculator.CalculateActiveFundEstimate(fund, quotes, today);

        // Weighted sum = 7.49*(-1.73) + 6.94*0.32 + 6.93*10.00 + 6.78*(-6.25) + 5.96*2.76 = 32.6377
        // Covered weight = 34.10; 32.6377 / 34.10 * 0.92 = 0.88055... -> 0.88%
        Assert.False(est.IsOfficialNavConfirmedForLatestQuoteDay);
        Assert.Equal(0.88m, est.EstimatedChangePercent);
        Assert.Equal(0.88m, est.EffectiveDisplayChangePercent);
        Assert.Equal(34.10m, est.CoveredWeightPercent);
        Assert.Equal(5, est.PricedHoldingsCount);
        Assert.Equal(1.0643m, est.EstimatedNav); // 1.0550 * 1.0088 = 1.064284 -> 1.0643
        Assert.Equal(SwingSignalState.SellZone, est.Swing.Signal);
        Assert.Equal(6.43m, est.Swing.CumulativePercent);
        Assert.NotNull(est.FeeStatus);
        Assert.False(est.FeeStatus!.IsFeeFree);
        Assert.Equal(3, est.FeeStatus.RemainingCalendarDays);
        Assert.Equal(new DateOnly(2026, 12, 4), est.FeeStatus.UnlockDate);

        // Remove 1 stale holding -> must compute average strictly over remaining 4 holdings' weight (never treating missing as 0%)
        quotes[fund.Holdings[3].InstrumentId] = quotes[fund.Holdings[3].InstrumentId] with { DelayStatus = DelayStatus.Stale };
        var partial = FundSwingCalculator.CalculateActiveFundEstimate(fund, quotes, today);
        Assert.Equal(4, partial.PricedHoldingsCount);
        Assert.Equal(27.32m, partial.CoveredWeightPercent);
        // (7.49*-1.73 + 6.94*0.32 + 6.93*10 + 5.96*2.76) / 27.32 * 0.92 = 75.0127 / 27.32 * 0.92 = 2.5260... -> 2.53%
        Assert.Equal(2.53m, partial.EstimatedChangePercent);
    }

    [Fact]
    public void ActiveFundEstimate_PostCloseOfficialNavConfirmed_DoesNotDoubleCountAndTransitionsNextDay()
    {
        var fund = FundSwingCalculator.CreatePenghuaCarbonNeutralityPreset();
        fund.AnchorNav = 1.7000m;
        fund.SellThresholdPercent = 6.0m;
        fund.LastConfirmedNav = 1.8350m;
        fund.LastConfirmedNavDate = new DateOnly(2026, 12, 1);
        fund.LastConfirmedChangePercent = 2.06m;

        var closeDec1 = new DateTimeOffset(2026, 12, 1, 15, 0, 0, TimeSpan.FromHours(8));
        var quotesDec1 = fund.Holdings.ToDictionary(
            h => h.InstrumentId,
            h => MakeQuote(h.InstrumentId, h.Name, 100m, 3.00m, closeDec1));

        // Same trading day after evening official NAV arrives -> must NOT multiply 1.8350 * (1 + est%)!
        var confirmed = FundSwingCalculator.CalculateActiveFundEstimate(fund, quotesDec1, new DateOnly(2026, 12, 1));
        Assert.True(confirmed.IsOfficialNavConfirmedForLatestQuoteDay);
        Assert.Equal(1.8350m, confirmed.EffectiveNav);
        Assert.Equal(1.8350m, confirmed.EstimatedNav);
        Assert.Equal(2.06m, confirmed.EffectiveDisplayChangePercent);
        Assert.Equal(2.85m, confirmed.EstimatedChangePercent); // 3.00 * 0.9491 = 2.8473 -> 2.85% preserved for comparison
        Assert.Equal(7.94m, confirmed.Swing.CumulativePercent); // (1.8350 - 1.7000) / 1.7000 * 100 = 7.941... -> 7.94%
        Assert.Equal(SwingSignalState.SellZone, confirmed.Swing.Signal);

        // Next morning (Dec 2 market opens) -> automatically switches back to intraday projection from 1.8350
        var openDec2 = new DateTimeOffset(2026, 12, 2, 9, 35, 0, TimeSpan.FromHours(8));
        var quotesDec2 = fund.Holdings.ToDictionary(
            h => h.InstrumentId,
            h => MakeQuote(h.InstrumentId, h.Name, 100m, -2.00m, openDec2));

        var nextDay = FundSwingCalculator.CalculateActiveFundEstimate(fund, quotesDec2, new DateOnly(2026, 12, 2));
        Assert.False(nextDay.IsOfficialNavConfirmedForLatestQuoteDay);
        Assert.Equal(-1.90m, nextDay.EstimatedChangePercent); // -2.00 * 0.9491 = -1.8982 -> -1.90%
        Assert.Equal(-1.90m, nextDay.EffectiveDisplayChangePercent);
        Assert.Equal(1.8001m, nextDay.EstimatedNav); // 1.8350 * (1 - 0.0190) = 1.800135 -> 1.8001
    }

    [Fact]
    public void EastmoneyFundDataService_ParsesOfficialTop10HoldingsStockRatioAndConfirmedNav()
    {
        const string holdingsJson = """
        {"Datas":{"fundStocks":[
            {"GPDM":"600519","GPJC":"贵州茅台","JZBL":"6.37","NEWTEXCH":"1"},
            {"GPDM":"00700","GPJC":"腾讯控股","JZBL":"6.06","NEWTEXCH":"116"},
            {"GPDM":"000568","GPJC":"泸州老窖","JZBL":"4.58","NEWTEXCH":"0"},
            {"GPDM":"832982","GPJC":"锦波生物","JZBL":"3.10","NEWTEXCH":"0"}
        ]},"Expansion":"2026-09-30"}
        """;

        var (holdings, reportDate) = EastmoneyFundDataService.ParseHoldings(holdingsJson);
        Assert.Equal("2026-09-30", reportDate);
        Assert.Equal(4, holdings.Count);
        Assert.Equal(new InstrumentId(Market.CN, AssetType.Stock, "SH600519"), holdings[0].InstrumentId);
        Assert.Equal("1.600519", holdings[0].EastmoneySecIdHint);
        Assert.Equal(new InstrumentId(Market.HK, AssetType.Stock, "00700"), holdings[1].InstrumentId);
        Assert.Equal("116.00700", holdings[1].EastmoneySecIdHint);
        Assert.Equal("hk00700", holdings[1].TencentCodeHint);
        Assert.Equal(new InstrumentId(Market.CN, AssetType.Stock, "SZ000568"), holdings[2].InstrumentId);
        Assert.Equal(new InstrumentId(Market.CN, AssetType.Stock, "BJ832982"), holdings[3].InstrumentId);
        Assert.Equal("bj832982", holdings[3].TencentCodeHint);

        const string allocJson = """{"Datas":[{"FSRQ":"2026-09-30","GP":"94.91","ZQ":"--"}]}""";
        Assert.Equal(0.9491m, EastmoneyFundDataService.ParseStockRatio(allocJson));

        const string baseJson = """{"Datas":{"FCODE":"016530","SHORTNAME":"鹏华碳中和主题混合A","DWJZ":"1.798","FSRQ":"2026-11-30","RZDF":"11.88"}}""";
        var baseInfo = EastmoneyFundDataService.ParseBaseInfo("016530", baseJson);
        Assert.NotNull(baseInfo);
        Assert.Equal("鹏华碳中和主题混合A", baseInfo!.ShortName);
        Assert.Equal(1.798m, baseInfo.LatestNav);
        Assert.Equal(new DateOnly(2026, 11, 30), baseInfo.LatestNavDate);
        Assert.Equal(11.88m, baseInfo.LatestChangePercent);

        const string lsjzJson = """{"Data":{"LSJZList":[{"FSRQ":"2026-12-01","DWJZ":"1.8350","JZZZL":"2.06"}]}}""";
        var lsjz = EastmoneyFundDataService.ParseLsjzNav("016530", lsjzJson);
        Assert.NotNull(lsjz);
        Assert.Equal(1.8350m, lsjz!.LatestNav);
        Assert.Equal(new DateOnly(2026, 12, 1), lsjz.LatestNavDate);
        Assert.Equal(2.06m, lsjz.LatestChangePercent);
    }

    [Fact]
    public void EastmoneyFundDataService_ParsesGoldEtfFeeder000217_AndEstimatesFromTargetEtf518880()
    {
        const string goldHoldingsJson = """
        {"Datas":{"fundStocks":[],"fundboods":[],"fundfofs":[],"ETFCODE":"518880","ETFSHORTNAME":"黄金ETF华安"},"Expansion":"2026-09-30"}
        """;
        var (holdings, reportDate, isEtfFeeder) = EastmoneyFundDataService.ParseHoldingsWithMode(goldHoldingsJson);
        Assert.True(isEtfFeeder);
        Assert.Equal("2026-09-30", reportDate);
        var targetEtf = Assert.Single(holdings);
        Assert.Equal(new InstrumentId(Market.CN, AssetType.Etf, "SH518880"), targetEtf.InstrumentId);
        Assert.Equal("黄金ETF华安", targetEtf.Name);
        Assert.Equal("sh518880", targetEtf.TencentCodeHint);
        Assert.Equal("1.518880", targetEtf.EastmoneySecIdHint);

        const string goldAllocJson = """{"Datas":[{"FSRQ":"2026-09-30","GP":"--","ZQ":"--","HB":"6.53","JJ":"92.53"}]}""";
        Assert.Equal(0.9253m, EastmoneyFundDataService.ParseAssetPositionRatio(goldAllocJson, isEtfFeeder: true));

        var preset = FundSwingCalculator.CreateHuaAnGoldEtfFeederCPreset();
        Assert.Equal("000217", preset.FundCode);
        Assert.Equal(0.9253m, preset.PositionFactor);
        preset.LastConfirmedNav = 2.6336m;
        preset.LastConfirmedNavDate = new DateOnly(2026, 11, 30);

        var quoteTime = new DateTimeOffset(2026, 12, 1, 14, 45, 0, TimeSpan.FromHours(8));
        var quotes = new Dictionary<InstrumentId, Quote>
        {
            [preset.Holdings[0].InstrumentId] = MakeQuote(preset.Holdings[0].InstrumentId, "黄金ETF华安", 7.411m, -0.42m, quoteTime)
        };
        var est = FundSwingCalculator.CalculateActiveFundEstimate(preset, quotes, new DateOnly(2026, 12, 1));
        Assert.False(est.IsOfficialNavConfirmedForLatestQuoteDay);
        Assert.Equal(-0.39m, est.EstimatedChangePercent); // -0.42 * 0.9253 = -0.388626 -> -0.39%
        Assert.Equal(2.6233m, est.EstimatedNav); // 2.6336 * (1 - 0.0039) = 2.62332896 -> 2.6233
    }

    [Fact]
    public void FundNavHistory_ParsesPingzhongTrend_AndBuildsDailyWeeklyMonthlyNavKlines()
    {
        // Real timestamps (UTC+8 midnight): 2026-11-23(Mon), 24(Tue), 27(Fri), 30(Mon), 2026-12-01(Tue)
        var t1 = new DateTimeOffset(2026, 11, 23, 0, 0, 0, TimeSpan.FromHours(8)).ToUnixTimeMilliseconds();
        var t2 = new DateTimeOffset(2026, 11, 24, 0, 0, 0, TimeSpan.FromHours(8)).ToUnixTimeMilliseconds();
        var t3 = new DateTimeOffset(2026, 11, 27, 0, 0, 0, TimeSpan.FromHours(8)).ToUnixTimeMilliseconds();
        var t4 = new DateTimeOffset(2026, 11, 30, 0, 0, 0, TimeSpan.FromHours(8)).ToUnixTimeMilliseconds();
        var t5 = new DateTimeOffset(2026, 12, 1, 0, 0, 0, TimeSpan.FromHours(8)).ToUnixTimeMilliseconds();
        var js = $$"""
        var fS_name = "鹏华碳中和主题混合A";
        var Data_netWorthTrend = [{"x":{{t1}},"y":1.5000,"equityReturn":1.2},{"x":{{t2}},"y":1.5849,"equityReturn":5.66},{"x":{{t3}},"y":1.6071,"equityReturn":12.0},{"x":{{t4}},"y":1.7980,"equityReturn":11.88},{"x":{{t5}},"y":1.7832,"equityReturn":-0.82}];
        var Data_ACWorthTrend = [];
        """;

        var pts = EastmoneyFundDataService.ParsePingzhongNetWorthTrend(js);
        Assert.Equal(5, pts.Count);
        Assert.Equal(new DateOnly(2026, 11, 23), pts[0].Date);
        Assert.Equal(1.7832m, pts[^1].Nav);

        var fund = FundSwingCalculator.CreatePenghuaCarbonNeutralityPreset();
        var daily = FundSwingCalculator.BuildFundNavKlineSeries(fund, pts, ChartPeriod.Daily);
        Assert.True(daily.IsSupported);
        Assert.Equal(5, daily.Bars.Count);
        Assert.Equal(1.7980m, daily.Bars[^1].Open);  // prev day NAV
        Assert.Equal(1.7832m, daily.Bars[^1].Close); // today NAV

        var weekly = FundSwingCalculator.BuildFundNavKlineSeries(fund, pts, ChartPeriod.Weekly);
        Assert.Equal(2, weekly.Bars.Count); // Week of Nov 23-27 and Week of Nov 30-Dec 1
        Assert.Equal(1.6071m, weekly.Bars[1].Open);
        Assert.Equal(1.7980m, weekly.Bars[1].High);
        Assert.Equal(1.6071m, weekly.Bars[1].Low);
        Assert.Equal(1.7832m, weekly.Bars[1].Close);

        var monthly = FundSwingCalculator.BuildFundNavKlineSeries(fund, pts, ChartPeriod.Monthly);
        Assert.Equal(2, monthly.Bars.Count); // Nov 2026 and Dec 2026
        Assert.Equal(1.7980m, monthly.Bars[1].Open);
        Assert.Equal(1.7832m, monthly.Bars[1].Close);

        // Multi-year NAV history -> Yearly NAV K-line bars
        var multiYearPts = new List<FundNavHistoryPoint>
        {
            new(new DateOnly(2025, 1, 2), 1.1000m),
            new(new DateOnly(2025, 8, 15), 1.4200m),
            new(new DateOnly(2025, 12, 31), 1.3500m)
        };
        multiYearPts.AddRange(pts);
        var yearly = FundSwingCalculator.BuildFundNavKlineSeries(fund, multiYearPts, ChartPeriod.Yearly);
        Assert.True(yearly.IsSupported);
        Assert.Equal(ChartPeriod.Yearly, yearly.Period);
        Assert.Equal(2, yearly.Bars.Count);
        Assert.Equal(new DateOnly(2025, 12, 31), yearly.Bars[0].Date);
        Assert.Equal(1.1000m, yearly.Bars[0].Open);
        Assert.Equal(1.3500m, yearly.Bars[0].Close);
        Assert.Equal(1.4200m, yearly.Bars[0].High);
        Assert.Equal(1.1000m, yearly.Bars[0].Low);
        Assert.Equal(new DateOnly(2026, 12, 1), yearly.Bars[1].Date);
        Assert.Equal(1.3500m, yearly.Bars[1].Open);  // Previous year's closing NAV
        Assert.Equal(1.7980m, yearly.Bars[1].High);
        Assert.Equal(1.3500m, yearly.Bars[1].Low);
        Assert.Equal(1.7832m, yearly.Bars[1].Close);
    }

    [Fact]
    public async Task Coordinator_ImportsFundByCode_PreservesSwingOnResync_AndAutoSyncsEveningOfficialNav()
    {
        var dir = Directory.CreateTempSubdirectory("MarketWatch_FundSync_");
        try
        {
            var clock = new FakeClock(new DateTimeOffset(2026, 12, 1, 14, 30, 0, TimeSpan.FromHours(8)));
            var logger = new NullLogger();
            var calendar = new TradingCalendarService();
            var settingsStore = new JsonSettingsStore(logger, dir.FullName);
            var historyStore = new JsonHistoryStore(logger, dir.FullName);
            var desktop = new ControllableDesktop();
            var provider = new RecordingQuoteProvider(id => MakeQuote(id, id.Code, 100m, 2.0m, clock.UtcNow));
            var agg = new QuoteAggregatorService([provider], clock, logger);

            var preset = FundSwingCalculator.CreatePenghuaCarbonNeutralityPreset();
            var fundService = new FakeFundDataService
            {
                ProfileFactory = code => new FundOfficialProfile(
                    code,
                    "鹏华碳中和主题混合A",
                    1.7980m,
                    new DateOnly(2026, 11, 30),
                    11.88m,
                    0.9491m,
                    "2026-09-30",
                    preset.Holdings),
                NavFactory = code => new FundOfficialNavInfo(
                    code,
                    "鹏华碳中和主题混合A",
                    1.8350m,
                    new DateOnly(2026, 12, 1),
                    2.06m)
            };

            using var coordinator = new AppStateCoordinator(clock, agg, calendar, settingsStore, historyStore, desktop, desktop, logger, fundService);
            await coordinator.InitializeAsync();

            var imported = await coordinator.ImportActiveFundByCodeAsync("016530");
            Assert.Equal("016530", imported.FundCode);
            Assert.Equal(10, imported.Holdings.Count);
            Assert.Equal(0.9491m, imported.PositionFactor);
            Assert.Equal(1.7980m, imported.LastConfirmedNav);
            Assert.Equal(new DateOnly(2026, 11, 30), imported.LastConfirmedNavDate);

            // Configure user swing anchor & 7-day add date
            await coordinator.UpdateSettingsAsync(s =>
            {
                var f = s.ActiveFunds[0];
                f.AnchorNav = 1.7500m;
                f.BuyThresholdPercent = -3.5m;
                f.SellThresholdPercent = 6.0m;
                f.LastAddPositionDate = new DateOnly(2026, 11, 25);
            });

            // Re-sync full profile -> must preserve user's anchor, thresholds & add date!
            await coordinator.SyncActiveFundFullAsync(imported.Id);
            var afterResync = Assert.Single(coordinator.Settings.ActiveFunds);
            Assert.Equal(1.7500m, afterResync.AnchorNav);
            Assert.Equal(-3.5m, afterResync.BuyThresholdPercent);
            Assert.Equal(6.0m, afterResync.SellThresholdPercent);
            Assert.Equal(new DateOnly(2026, 11, 25), afterResync.LastAddPositionDate);

            // At 19:30 Beijing time on trading day -> auto evening NAV sync picks up Dec 1 official NAV 1.8350 (+2.06%)
            clock.UtcNow = new DateTimeOffset(2026, 12, 1, 19, 30, 0, TimeSpan.FromHours(8));
            var updated = await coordinator.SyncActiveFundsOfficialNavAsync(force: false);
            Assert.Equal(1, updated);
            var afterEvening = Assert.Single(coordinator.Settings.ActiveFunds);
            Assert.Equal(1.8350m, afterEvening.LastConfirmedNav);
            Assert.Equal(new DateOnly(2026, 12, 1), afterEvening.LastConfirmedNavDate);
            Assert.Equal(2.06m, afterEvening.LastConfirmedChangePercent);

            // Calling auto sync again after Dec 1 is already confirmed -> skipped (0 network calls / 0 updates)
            var prevNavCalls = fundService.NavCallCount;
            var secondPass = await coordinator.SyncActiveFundsOfficialNavAsync(force: false);
            Assert.Equal(0, secondPass);
            Assert.Equal(prevNavCalls, fundService.NavCallCount);
        }
        finally
        {
            dir.Delete(recursive: true);
        }
    }

    [Fact]
    public void SevenDayFeeFree_CalculatesCalendarDaysAndUnlockBoundaryAccurately()
    {
        var addDate = new DateOnly(2026, 11, 24);

        var day6 = FundSwingCalculator.EvaluateSevenDayFeeFree(addDate, new DateOnly(2026, 11, 30));
        Assert.NotNull(day6);
        Assert.False(day6!.IsFeeFree);
        Assert.Equal(6, day6.ElapsedCalendarDays);
        Assert.Equal(1, day6.RemainingCalendarDays);
        Assert.Equal(new DateOnly(2026, 12, 1), day6.UnlockDate);
        Assert.Equal("锁1天", day6.ShortBadgeText);

        var day7 = FundSwingCalculator.EvaluateSevenDayFeeFree(addDate, new DateOnly(2026, 12, 1));
        Assert.NotNull(day7);
        Assert.True(day7!.IsFeeFree);
        Assert.Equal(7, day7.ElapsedCalendarDays);
        Assert.Equal(0, day7.RemainingCalendarDays);
        Assert.Equal("免7天", day7.ShortBadgeText);
    }

    [Fact]
    public async Task TailMarket1440SwingReminder_PollsFundHoldings_TriggersOnceBeforeCutoff_AndRespectsLockAndRestart()
    {
        var dir = Directory.CreateTempSubdirectory("MarketWatch_Swing1440_");
        try
        {
            var clock = new FakeClock(new DateTimeOffset(2026, 12, 1, 14, 39, 50, TimeSpan.FromHours(8)));
            var logger = new NullLogger();
            var calendar = new TradingCalendarService();
            var settingsStore = new JsonSettingsStore(logger, dir.FullName);
            var historyStore = new JsonHistoryStore(logger, dir.FullName);
            var desktop = new ControllableDesktop { IsSessionLocked = false };

            var preset = DefaultPresets.CreateDefaultSettings();
            preset.ReminderRules.Clear(); // Isolate 14:40 swing closing alert
            preset.Watchlist[0].AnchorPrice = 3600m;
            preset.Watchlist[0].BuyThresholdPercent = -3.5m;
            preset.Watchlist[0].LastAddPositionDate = new DateOnly(2026, 11, 20);
            var fund = FundSwingCalculator.CreatePenghuaCarbonNeutralityPreset();
            fund.BuyThresholdPercent = -3.5m;
            fund.SellThresholdPercent = 6.0m;
            preset.ActiveFunds.Add(fund);
            await settingsStore.SaveAsync(preset);

            var quoteProvider = new RecordingQuoteProvider(id =>
            {
                if (id == DefaultPresets.HstechId)
                    return MakeQuote(id, "恒生科技指数", 3450m, -4.17m, clock.UtcNow); // -4.17% vs 3600 -> BuyZone
                if (fund.Holdings.Any(h => h.InstrumentId == id))
                    return MakeQuote(id, id.Code, 100m, 7.20m, clock.UtcNow); // 7.20 * 0.92 = +6.62% -> SellZone
                return MakeQuote(id, id.Code, 100m, 0.50m, clock.UtcNow);
            });
            var aggregator = new QuoteAggregatorService([quoteProvider], clock, logger);

            using var coordinator = new AppStateCoordinator(clock, aggregator, calendar, settingsStore, historyStore, desktop, desktop, logger);
            await coordinator.InitializeAsync();

            var fired = new List<SwingClosingAlertEvent>();
            coordinator.SwingClosingAlertTriggered += ev => fired.Add(ev);

            // Refresh quotes -> must automatically include all 5 active-fund holdings even though not in Watchlist
            await coordinator.RefreshQuotesAsync();
            foreach (var h in fund.Holdings)
            {
                Assert.Contains(h.InstrumentId, quoteProvider.RequestedIds);
            }

            // At 14:39:50 -> too early, must NOT fire
            await coordinator.TriggerImmediateSchedulerCheckAsync();
            Assert.Empty(fired);

            // At 14:40:00 while locked -> must defer
            clock.UtcNow = new DateTimeOffset(2026, 12, 1, 14, 40, 0, TimeSpan.FromHours(8));
            desktop.IsSessionLocked = true;
            await coordinator.TriggerImmediateSchedulerCheckAsync();
            Assert.Empty(fired);

            // Unlock at 14:41:00 -> must fire once with BOTH HSTECH (BuyZone) and 鹏华碳中和 (SellZone)
            clock.UtcNow = new DateTimeOffset(2026, 12, 1, 14, 41, 0, TimeSpan.FromHours(8));
            desktop.IsSessionLocked = false;
            await coordinator.TriggerImmediateSchedulerCheckAsync();

            var ev = Assert.Single(fired);
            Assert.Equal(2, ev.HitItems.Count);
            Assert.Contains(ev.HitItems, x => x.Name == "恒生科技指数" && x.Signal == SwingSignalState.BuyZone && x.FeeStatus?.IsFeeFree == true);
            Assert.Contains(ev.HitItems, x => x.Name == "鹏华碳中和主题混合A" && x.Signal == SwingSignalState.SellZone && x.IsActiveFund);

            // Subsequent tick at 14:45 -> deduped, must NOT fire again
            clock.UtcNow = new DateTimeOffset(2026, 12, 1, 14, 45, 0, TimeSpan.FromHours(8));
            await coordinator.TriggerImmediateSchedulerCheckAsync();
            Assert.Single(fired);

            // Simulate app restart at 14:46 -> loaded dedup keys prevent duplicate popup
            using var restarted = new AppStateCoordinator(clock, aggregator, calendar, settingsStore, historyStore, desktop, desktop, logger);
            await restarted.InitializeAsync();
            await restarted.RefreshQuotesAsync();
            var restartedFired = new List<SwingClosingAlertEvent>();
            restarted.SwingClosingAlertTriggered += e => restartedFired.Add(e);
            clock.UtcNow = new DateTimeOffset(2026, 12, 1, 14, 46, 0, TimeSpan.FromHours(8));
            await restarted.TriggerImmediateSchedulerCheckAsync();
            Assert.Empty(restartedFired);
        }
        finally
        {
            dir.Delete(recursive: true);
        }
    }

    [Fact]
    public Task MiniWindowViewModel_DisplaysSwingBadgesActiveFundsAndAlertFlash() =>
        wpf.RunOnUiAsync(async () =>
        {
            var dir = Directory.CreateTempSubdirectory("MarketWatch_MiniFund_");
            try
            {
                var clock = new FakeClock(new DateTimeOffset(2026, 12, 1, 14, 40, 0, TimeSpan.FromHours(8)));
                var logger = new NullLogger();
                var calendar = new TradingCalendarService();
                var settingsStore = new JsonSettingsStore(logger, dir.FullName);
                var historyStore = new JsonHistoryStore(logger, dir.FullName);
                var desktop = new ControllableDesktop();

                var s = DefaultPresets.CreateDefaultSettings();
                s.Watchlist[0].AnchorPrice = 3600m;
                s.Watchlist[0].BuyThresholdPercent = -3.5m;
                s.Watchlist[0].LastAddPositionDate = new DateOnly(2026, 11, 28);
                var fund = FundSwingCalculator.CreatePenghuaCarbonNeutralityPreset();
                s.ActiveFunds.Add(fund);
                await settingsStore.SaveAsync(s);

                var provider = new RecordingQuoteProvider(id =>
                    id == DefaultPresets.HstechId
                        ? MakeQuote(id, "恒生科技指数", 3450m, -2.0m, clock.UtcNow)
                        : MakeQuote(id, id.Code, 100m, 4.0m, clock.UtcNow));
                var agg = new QuoteAggregatorService([provider], clock, logger);
                var fundSvc = new FakeFundDataService
                {
                    ProfileFactory = _ => throw new NotImplementedException(),
                    NavFactory = _ => null,
                    HistoryFactory = _ => Enumerable.Range(0, 30)
                        .Select(i => new FundNavHistoryPoint(new DateOnly(2026, 10, 20).AddDays(i), 1.5000m + i * 0.01m))
                        .ToList()
                };
                using var coordinator = new AppStateCoordinator(clock, agg, calendar, settingsStore, historyStore, desktop, desktop, logger, fundSvc);
                await coordinator.InitializeAsync();
                await coordinator.RefreshQuotesAsync();

                var miniVm = new MiniWindowViewModel(coordinator, clock, new ThemeManager());
                await wpf.DrainUiQueueAsync();

                Assert.True(miniVm.HasCompactItems);
                Assert.True(miniVm.HasActiveFunds);
                Assert.True(miniVm.HasAnyMiniContent);
                Assert.Equal("买 -4.17%", miniVm.CompactItems[0].AnchorBadgeText);
                Assert.True(miniVm.CompactItems[0].IsSwingBuyHit);
                Assert.Equal("锁4天", miniVm.CompactItems[0].FeeBadgeText);

                var fundItem = Assert.Single(miniVm.ActiveFundItems);
                Assert.Equal("鹏华碳中和主题混合A", fundItem.Name);
                Assert.Equal("+3.80%", fundItem.EstimatedChangeText); // 4.0% * 0.9491 = 3.7964% -> +3.80%

                // Verify active fund right-click swing config & today-add commands on MiniWindowViewModel & MainViewModel
                ActiveFundConfig? requestedFund = null;
                miniVm.ConfigureSwingForActiveFundRequested += f => requestedFund = f;
                miniVm.ConfigureSwingForActiveFundCommand.Execute(fundItem);
                Assert.NotNull(requestedFund);
                Assert.Equal("016530", requestedFund!.FundCode);

                // Verify SwingConfigDialog instantiates cleanly for ActiveFundConfig
                var dlg = new MarketWatch.App.Views.SwingConfigDialog(fundItem.Config, fundItem.LatestResult);
                Assert.Equal("主动基金波段锚点与 7 天持有期", dlg.Title);
                dlg.Close();

                // Verify MainWindow Active Fund card right-click ContextMenu resolves all commands cleanly
                var mainVm = new MainViewModel(coordinator, clock, new ThemeManager(), new StubUpdateService());
                mainVm.SelectGroupTabCommand.Execute("ActiveFunds");
                var mainWin = new MarketWatch.App.Views.MainWindow(mainVm, coordinator, new ThemeManager())
                {
                    AllowTrueClose = true,
                    ShowActivated = false,
                    Left = -20000,
                    Top = -20000
                };
                try
                {
                    mainWin.Show();
                    mainWin.UpdateLayout();
                    await wpf.DrainUiQueueAsync();

                    var fundBorder = FindDescendant<System.Windows.Controls.Border>(
                        mainWin,
                        b => b.DataContext is ActiveFundEstimateViewModel && b.ContextMenu is not null);
                    Assert.NotNull(fundBorder);
                    Assert.Same(mainVm, fundBorder!.Tag);

                    var ctx = fundBorder.ContextMenu!;
                    ctx.PlacementTarget = fundBorder;
                    var menuItems = ctx.Items.OfType<System.Windows.Controls.MenuItem>().ToList();
                    Assert.True(menuItems.Count >= 7);
                    Assert.All(menuItems, mi =>
                    {
                        Assert.NotNull(mi.Command);
                        Assert.Same(fundBorder.DataContext, mi.CommandParameter);
                    });

                    ActiveFundConfig? mainRequested = null;
                    mainVm.ConfigureSwingForActiveFundRequested += f => mainRequested = f;
                    var swingMenuItem = menuItems.First(m => m.Header?.ToString()?.Contains("波段锚点") == true);
                    swingMenuItem.Command!.Execute(swingMenuItem.CommandParameter);
                    Assert.NotNull(mainRequested);
                    Assert.Equal("016530", mainRequested!.FundCode);

                    // Verify post-close drift indicator on ActiveFundEstimateViewModel (e.g. official -0.82% vs est +2.17% -> 疑调仓)
                    var driftFund = FundSwingCalculator.CreatePenghuaCarbonNeutralityPreset();
                    driftFund.LastConfirmedNav = 1.7832m;
                    driftFund.LastConfirmedNavDate = new DateOnly(2026, 12, 1);
                    driftFund.LastConfirmedChangePercent = -0.82m;
                    var driftQuotes = driftFund.Holdings.ToDictionary(
                        h => h.InstrumentId,
                        h => MakeQuote(h.InstrumentId, h.Name, 100m, 2.29m, new DateTimeOffset(2026, 12, 1, 15, 0, 0, TimeSpan.FromHours(8))));
                    var driftVm = new ActiveFundEstimateViewModel(driftFund, new ThemeManager());
                    driftVm.ApplyEstimate(FundSwingCalculator.CalculateActiveFundEstimate(driftFund, driftQuotes, new DateOnly(2026, 12, 1)));
                    Assert.True(driftVm.IsOfficialConfirmed);
                    Assert.Contains("疑调仓", driftVm.EstimatedNavText);

                    // REGRESSION TEST: Render Intraday (DateTimeXAxis) FIRST, then switch to Daily/Weekly/Monthly K-line
                    // (must replace DateTimeXAxis with NumericTicksBottom without throwing ArgumentException!)
                    mainVm.SelectGroupTabCommand.Execute("All");
                    mainVm.InspectIntradayCommand.Execute(mainVm.WatchlistItems[0]);
                    await wpf.DrainUiQueueAsync();
                    Assert.Equal(ChartPeriod.Intraday, mainVm.IntradayChart.SelectedPeriod);
                    Assert.True(mainVm.IntradayChart.HasChartData);
                    Assert.IsType<ScottPlot.AxisPanels.DateTimeXAxis>(mainWin.IntradayPlot.Plot.Axes.Bottom);

                    await mainVm.IntradayChart.SelectPeriodCommand.ExecuteAsync("Daily");
                    await wpf.DrainUiQueueAsync();
                    Assert.Equal(ChartPeriod.Daily, mainVm.IntradayChart.SelectedPeriod);
                    Assert.True(mainVm.IntradayChart.HasChartData);
                    Assert.Contains(mainWin.IntradayPlot.Plot.GetPlottables(), p => p is ScottPlot.Plottables.CandlestickPlot);

                    await mainVm.IntradayChart.SelectPeriodCommand.ExecuteAsync("Weekly");
                    await wpf.DrainUiQueueAsync();
                    Assert.Equal(ChartPeriod.Weekly, mainVm.IntradayChart.SelectedPeriod);
                    Assert.Contains(mainWin.IntradayPlot.Plot.GetPlottables(), p => p is ScottPlot.Plottables.CandlestickPlot);

                    await mainVm.IntradayChart.SelectPeriodCommand.ExecuteAsync("Monthly");
                    await wpf.DrainUiQueueAsync();
                    Assert.Equal(ChartPeriod.Monthly, mainVm.IntradayChart.SelectedPeriod);

                    await mainVm.IntradayChart.SelectPeriodCommand.ExecuteAsync("Yearly");
                    await wpf.DrainUiQueueAsync();
                    Assert.Equal(ChartPeriod.Yearly, mainVm.IntradayChart.SelectedPeriod);
                    Assert.True(mainVm.IntradayChart.IsYearlyKlineSelected);
                    Assert.Contains("年K线", mainVm.IntradayChart.Title);
                    Assert.Contains(mainWin.IntradayPlot.Plot.GetPlottables(), p => p is ScottPlot.Plottables.CandlestickPlot);

                    await mainVm.IntradayChart.SelectPeriodCommand.ExecuteAsync("Intraday");
                    await wpf.DrainUiQueueAsync();
                    Assert.Equal(ChartPeriod.Intraday, mainVm.IntradayChart.SelectedPeriod);
                    Assert.IsType<ScottPlot.AxisPanels.DateTimeXAxis>(mainWin.IntradayPlot.Plot.Axes.Bottom);

                    // Verify clicking an active fund opens Fund NAV K-line (hiding Intraday tab, rendering Daily/Weekly/Yearly NAV candlesticks)
                    mainVm.SelectGroupTabCommand.Execute("ActiveFunds");
                    mainVm.InspectActiveFundChartCommand.Execute(mainVm.ActiveFundItems[0]);
                    await wpf.DrainUiQueueAsync();
                    Assert.True(mainVm.IsIntradayDrawerOpen);
                    Assert.False(mainVm.IntradayChart.IsWatchlistMode);
                    Assert.Equal(ChartPeriod.Daily, mainVm.IntradayChart.SelectedPeriod);
                    Assert.True(mainVm.IntradayChart.HasChartData);
                    Assert.Contains(mainWin.IntradayPlot.Plot.GetPlottables(), p => p is ScottPlot.Plottables.CandlestickPlot);

                    await mainVm.IntradayChart.SelectPeriodCommand.ExecuteAsync("Yearly");
                    await wpf.DrainUiQueueAsync();
                    Assert.Equal(ChartPeriod.Yearly, mainVm.IntradayChart.SelectedPeriod);
                    Assert.Contains("净值年K", mainVm.IntradayChart.Title);
                    Assert.True(mainVm.IntradayChart.HasChartData);
                    Assert.Contains(mainWin.IntradayPlot.Plot.GetPlottables(), p => p is ScottPlot.Plottables.CandlestickPlot);
                }
                finally
                {
                    mainWin.Close();
                    await mainWin.LastClosingSaveTask;
                }

                // Verify top-icon alert flash & acknowledgment
                var clicked = false;
                miniVm.AlertIndicatorClicked += () => clicked = true;
                miniVm.TriggerAlertFlash("尾盘触线(2)");
                await wpf.DrainUiQueueAsync();
                Assert.True(miniVm.IsAlertFlashing);
                Assert.Equal("尾盘触线(2)", miniVm.AlertFlashText);

                miniVm.AcknowledgeAlertFlashCommand.Execute(null);
                Assert.False(miniVm.IsAlertFlashing);
                Assert.True(clicked);
            }
            finally
            {
                dir.Delete(recursive: true);
            }
        });

    [Fact]
    public Task SettingsSave_PreservesBackgroundSyncedOfficialNav_AndHonorsManualNavEdit() =>
        wpf.RunOnUiAsync(async () =>
        {
            var dir = Directory.CreateTempSubdirectory("mw-settings-merge-");
            try
            {
                var clock = new FakeClock(new DateTimeOffset(2026, 12, 1, 20, 15, 0, TimeSpan.FromHours(8)));
                var logger = new NullLogger();
                var calendar = new TradingCalendarService();
                var settingsStore = new JsonSettingsStore(logger, dir.FullName);
                var historyStore = new JsonHistoryStore(logger, dir.FullName);
                var desktop = new ControllableDesktop();
                var theme = new ThemeManager();

                var initialSettings = DefaultPresets.CreateDefaultSettings();
                initialSettings.Watchlist[0].LastAddPositionDate = new DateOnly(2026, 11, 28);
                var fund = FundSwingCalculator.CreatePenghuaCarbonNeutralityPreset();
                fund.LastConfirmedNav = 1.7979m;
                fund.LastConfirmedNavDate = new DateOnly(2026, 11, 30);
                fund.LastConfirmedChangePercent = 0.50m;
                fund.LastAddPositionDate = new DateOnly(2026, 11, 28);
                fund.LastSyncedAt = new DateTimeOffset(2026, 11, 30, 21, 0, 0, TimeSpan.FromHours(8));
                initialSettings.ActiveFunds.Add(fund);
                await settingsStore.SaveAsync(initialSettings);

                var provider = new RecordingQuoteProvider(id => MakeQuote(id, id.Code, 100m, 1.0m, clock.UtcNow));
                var agg = new QuoteAggregatorService([provider], clock, logger);
                var fundSvc = new FakeFundDataService
                {
                    ProfileFactory = _ => throw new NotImplementedException(),
                    NavFactory = code => new FundOfficialNavInfo(code, "鹏华碳中和主题混合A", 1.7832m, new DateOnly(2026, 12, 1), -0.82m)
                };

                using var coordinator = new AppStateCoordinator(clock, agg, calendar, settingsStore, historyStore, desktop, desktop, logger, fundSvc);
                await coordinator.InitializeAsync();

                // Open Settings BEFORE background evening NAV sync completes
                var settingsVm = new SettingsViewModel(coordinator, theme, desktop);
                // Fee previews must use injected FakeClock date (2026-12-01), NOT system wall clock
                Assert.Contains("还剩4天", settingsVm.WatchlistSwings[0].FeePreviewText);
                Assert.Contains("还剩4天", settingsVm.ActiveFunds[0].FeePreviewText);

                // Background post-close NAV sync runs while Settings window is open
                var updated = await coordinator.SyncActiveFundsOfficialNavAsync(force: true);
                Assert.Equal(1, updated);
                Assert.Equal(1.7832m, coordinator.Settings.ActiveFunds[0].LastConfirmedNav);

                // User edits an unrelated field and saves Settings -> must NOT clobber fresher background NAV
                settingsVm.RefreshIntervalSeconds = 20;
                await settingsVm.SaveCommand.ExecuteAsync(null);

                Assert.Equal(20, coordinator.Settings.RefreshIntervalSeconds);
                Assert.Equal(1.7832m, coordinator.Settings.ActiveFunds[0].LastConfirmedNav);
                Assert.Equal(new DateOnly(2026, 12, 1), coordinator.Settings.ActiveFunds[0].LastConfirmedNavDate);
                Assert.Equal(-0.82m, coordinator.Settings.ActiveFunds[0].LastConfirmedChangePercent);

                // Now user opens Settings and explicitly edits LastConfirmedNavText -> manual override must be honored
                var settingsVm2 = new SettingsViewModel(coordinator, theme, desktop);
                settingsVm2.ActiveFunds[0].LastConfirmedNavText = "1.8123";
                await settingsVm2.SaveCommand.ExecuteAsync(null);

                Assert.Equal(1.8123m, coordinator.Settings.ActiveFunds[0].LastConfirmedNav);
                Assert.Null(coordinator.Settings.ActiveFunds[0].LastConfirmedNavDate);
            }
            finally
            {
                dir.Delete(recursive: true);
            }
        });

    [Fact]
    public Task IntradayChartViewModel_GenerationGuard_PreventsStaleLoadFromClearingIsLoadingOrOverwritingNewerLoad() =>
        wpf.RunOnUiAsync(async () =>
        {
            var dir = Directory.CreateTempSubdirectory("mw-chart-race-");
            try
            {
                var clock = new FakeClock(new DateTimeOffset(2026, 12, 1, 14, 30, 0, TimeSpan.FromHours(8)));
                var logger = new NullLogger();
                var calendar = new TradingCalendarService();
                var settingsStore = new JsonSettingsStore(logger, dir.FullName);
                var historyStore = new JsonHistoryStore(logger, dir.FullName);
                var desktop = new ControllableDesktop();

                var p1 = new ControlledKlineProvider(
                    new TaskCompletionSource<KlineSeries>(TaskCreationOptions.RunContinuationsAsynchronously),
                    new TaskCompletionSource<KlineSeries>(TaskCreationOptions.RunContinuationsAsynchronously));
                var agg = new QuoteAggregatorService([p1], clock, logger);
                using var coordinator = new AppStateCoordinator(clock, agg, calendar, settingsStore, historyStore, desktop, desktop, logger);
                await coordinator.InitializeAsync();

                var inst = coordinator.Settings.Watchlist[0];
                var raceVm = new IntradayChartViewModel(coordinator);
                raceVm.SelectedPeriod = ChartPeriod.Daily;
                var load1 = raceVm.LoadForInstrumentAsync(inst);
                await p1.FirstCallStarted.Task;
                Assert.True(raceVm.IsLoading);

                // Start Load 2 (Weekly) while Load 1 is still in flight
                raceVm.SelectedPeriod = ChartPeriod.Weekly;
                var load2 = raceVm.LoadForInstrumentAsync(inst);
                await p1.SecondCallStarted.Task;
                Assert.True(raceVm.IsLoading);

                // Fail Load 1 with a non-cancellation exception -> stale catch & finally MUST be ignored!
                p1.Gate1.SetException(new InvalidOperationException("Stale HTTP error"));
                await load1;
                Assert.True(raceVm.IsLoading);
                Assert.NotEqual("加载失败", raceVm.Subtitle);

                // Now complete Load 2 cleanly
                var weeklySeries = new KlineSeries
                {
                    InstrumentId = inst.Id,
                    Period = ChartPeriod.Weekly,
                    Bars = [new KlineBar(new DateOnly(2026, 12, 1), 3500m, 3580m, 3600m, 3490m)],
                    Source = "Controlled",
                    IsSupported = true
                };
                p1.Gate2.SetResult(weeklySeries);
                await load2;

                Assert.False(raceVm.IsLoading);
                Assert.True(raceVm.HasChartData);
                Assert.Equal(ChartPeriod.Weekly, raceVm.CurrentKlineSeries?.Period);
            }
            finally
            {
                dir.Delete(recursive: true);
            }
        });

    [Fact]
    public Task ActiveFundViewModel_RespectsExplicitIsEtfFeederFlag_AndWatchlistItemUsesInjectedClock() =>
        wpf.RunOnUiAsync(() =>
        {
            var theme = new ThemeManager();
            var singleEtfHolding = FundSwingCalculator.CreateHoldingFromCode("518880", "黄金ETF华安", 92.53m);

            var explicitActiveFund = new ActiveFundConfig
            {
                Name = "手工单ETF配置主动基",
                FundCode = "016530",
                IsEtfFeeder = false,
                PositionFactor = 0.9253m,
                LastConfirmedNav = 2.0000m,
                LastConfirmedNavDate = new DateOnly(2026, 11, 30),
                LastConfirmedChangePercent = 0.10m,
                Holdings = [singleEtfHolding]
            };
            var quotes = new Dictionary<InstrumentId, Quote>
            {
                [singleEtfHolding.InstrumentId] = MakeQuote(singleEtfHolding.InstrumentId, "黄金ETF华安", 7.40m, 1.50m, new DateTimeOffset(2026, 12, 1, 14, 30, 0, TimeSpan.FromHours(8)))
            };

            // Intraday: explicit IsEtfFeeder = false MUST display "主动估值", even with 1 ETF holding
            var activeVm = new ActiveFundEstimateViewModel(explicitActiveFund, theme);
            activeVm.ApplyEstimate(FundSwingCalculator.CalculateActiveFundEstimate(explicitActiveFund, quotes, new DateOnly(2026, 12, 1)));
            Assert.False(activeVm.IsOfficialConfirmed);
            Assert.Equal("主动估值", activeVm.ModeBadgeText);

            // Post-close official NAV with big drift -> explicit IsEtfFeeder = false shows "疑调仓"
            explicitActiveFund.LastConfirmedNavDate = new DateOnly(2026, 12, 1);
            explicitActiveFund.LastConfirmedChangePercent = -1.50m;
            activeVm.ApplyEstimate(FundSwingCalculator.CalculateActiveFundEstimate(explicitActiveFund, quotes, new DateOnly(2026, 12, 1)));
            Assert.True(activeVm.IsOfficialConfirmed);
            Assert.Contains("疑调仓", activeVm.EstimatedNavText);

            // Contrast with explicit IsEtfFeeder = true: intraday badge is "ETF联接", post-close omits "疑调仓"
            var explicitFeeder = explicitActiveFund.Clone();
            explicitFeeder.IsEtfFeeder = true;
            explicitFeeder.LastConfirmedNavDate = new DateOnly(2026, 11, 30);
            var feederVm = new ActiveFundEstimateViewModel(explicitFeeder, theme);
            feederVm.ApplyEstimate(FundSwingCalculator.CalculateActiveFundEstimate(explicitFeeder, quotes, new DateOnly(2026, 12, 1)));
            Assert.Equal("ETF联接", feederVm.ModeBadgeText);

            explicitFeeder.LastConfirmedNavDate = new DateOnly(2026, 12, 1);
            feederVm.ApplyEstimate(FundSwingCalculator.CalculateActiveFundEstimate(explicitFeeder, quotes, new DateOnly(2026, 12, 1)));
            Assert.DoesNotContain("疑调仓", feederVm.EstimatedNavText);

            // WatchlistItemViewModel constructor honors injected China date instead of wall clock
            var inst = DefaultPresets.CreateDefaultWatchlist()[0];
            inst.LastAddPositionDate = new DateOnly(2026, 11, 28);
            var itemVm = new WatchlistItemViewModel(inst, theme, initialTodayChinaDate: new DateOnly(2026, 12, 1));
            Assert.Equal("锁4天", itemVm.FeeBadgeText);
            Assert.False(itemVm.IsFeeFree);
            return Task.CompletedTask;
        });

    [Fact]
    public void EvaluateSwingClosingHits_DoesNotFireActiveFundAlertWithoutTodaysQuotesOrOfficialNav()
    {
        var today = new DateOnly(2026, 12, 2);
        var settings = DefaultPresets.CreateDefaultSettings();
        settings.Watchlist.Clear();

        var fund = FundSwingCalculator.CreatePenghuaCarbonNeutralityPreset();
        fund.AnchorNav = 1.6000m;
        fund.SellThresholdPercent = 6.0m;
        fund.LastConfirmedNav = 1.7500m; // +9.38% vs anchor -> already above +6% yesterday
        fund.LastConfirmedNavDate = new DateOnly(2026, 12, 1);
        fund.LastConfirmedChangePercent = 1.20m;
        settings.ActiveFunds.Add(fund);

        // Case A: Empty quotes today -> must NOT fire closing sell alert from yesterday's LastConfirmedNav
        var emptyHits = FundSwingCalculator.EvaluateSwingClosingHits(settings, new Dictionary<InstrumentId, Quote>(), today);
        Assert.Empty(emptyHits);

        // Case B: All holding quotes are stale -> must NOT fire
        var staleTime = new DateTimeOffset(2026, 12, 2, 14, 40, 0, TimeSpan.FromHours(8));
        var staleQuotes = fund.Holdings.ToDictionary(
            h => h.InstrumentId,
            h => MakeQuote(h.InstrumentId, h.Name, 100m, 1.0m, staleTime) with { DelayStatus = DelayStatus.Stale });
        Assert.Empty(FundSwingCalculator.EvaluateSwingClosingHits(settings, staleQuotes, today));

        // Case C: Quotes exist but are from yesterday (2026-12-01) -> must NOT fire on 2026-12-02
        var yesterdayTime = new DateTimeOffset(2026, 12, 1, 15, 0, 0, TimeSpan.FromHours(8));
        var yesterdayQuotes = fund.Holdings.ToDictionary(
            h => h.InstrumentId,
            h => MakeQuote(h.InstrumentId, h.Name, 100m, 1.5m, yesterdayTime));
        Assert.Empty(FundSwingCalculator.EvaluateSwingClosingHits(settings, yesterdayQuotes, today));

        // Case D: Fresh today quotes (2026-12-02 14:40) -> MUST fire SellZone
        var todayTime = new DateTimeOffset(2026, 12, 2, 14, 40, 0, TimeSpan.FromHours(8));
        var todayQuotes = fund.Holdings.ToDictionary(
            h => h.InstrumentId,
            h => MakeQuote(h.InstrumentId, h.Name, 100m, 0.5m, todayTime));
        var todayHit = Assert.Single(FundSwingCalculator.EvaluateSwingClosingHits(settings, todayQuotes, today));
        Assert.Equal(SwingSignalState.SellZone, todayHit.Signal);

        // Case E: Empty quotes, but today's official NAV (2026-12-02) is already confirmed -> MUST fire SellZone
        fund.LastConfirmedNavDate = today;
        var officialHit = Assert.Single(FundSwingCalculator.EvaluateSwingClosingHits(settings, new Dictionary<InstrumentId, Quote>(), today));
        Assert.Equal(SwingSignalState.SellZone, officialHit.Signal);
    }

    [Fact]
    public async Task Coordinator_IgnoresStaleOfficialNavAndFullSyncResult_WhenFundCodeChangesMidFlight()
    {
        var dir = Directory.CreateTempSubdirectory("mw-fundcode-race-");
        try
        {
            var clock = new FakeClock(new DateTimeOffset(2026, 12, 2, 20, 0, 0, TimeSpan.FromHours(8)));
            var logger = new NullLogger();
            var calendar = new TradingCalendarService();
            var settingsStore = new JsonSettingsStore(logger, dir.FullName);
            var historyStore = new JsonHistoryStore(logger, dir.FullName);
            var desktop = new ControllableDesktop();
            var provider = new RecordingQuoteProvider(id => MakeQuote(id, id.Code, 100m, 0.5m, clock.UtcNow));
            var agg = new QuoteAggregatorService([provider], clock, logger);

            var initial = DefaultPresets.CreateDefaultSettings();
            var fund = FundSwingCalculator.CreatePenghuaCarbonNeutralityPreset();
            fund.Id = "fund-slot-1";
            fund.FundCode = "016530";
            fund.LastConfirmedNav = 1.7800m;
            fund.LastConfirmedNavDate = new DateOnly(2026, 12, 1);
            initial.ActiveFunds.Add(fund);
            await settingsStore.SaveAsync(initial);

            var gatedFundSvc = new GatedFundDataService();
            using var coordinator = new AppStateCoordinator(clock, agg, calendar, settingsStore, historyStore, desktop, desktop, logger, gatedFundSvc);
            await coordinator.InitializeAsync();

            // 1. Start official NAV sync for 016530 and pause mid-request
            var navSyncTask = coordinator.SyncActiveFundsOfficialNavAsync(force: true);
            await gatedFundSvc.NavCallStarted.Task;

            // User changes the same fund slot (fund-slot-1) to 000217 while 016530's NAV request is in flight
            await coordinator.UpdateSettingsAsync(s =>
            {
                var f = s.ActiveFunds[0];
                f.FundCode = "000217";
                f.Name = "华安黄金ETF联接C";
                f.LastConfirmedNav = 2.6159m;
                f.LastConfirmedNavDate = new DateOnly(2026, 12, 1);
                f.LastConfirmedChangePercent = -0.67m;
            });

            // Release old 016530 official NAV response -> MUST be ignored, never written onto 000217!
            gatedFundSvc.NavGate.SetResult(new FundOfficialNavInfo("016530", "鹏华碳中和主题混合A", 1.8888m, new DateOnly(2026, 12, 2), 3.21m));
            var updatedCount = await navSyncTask;

            Assert.Equal(0, updatedCount);
            Assert.Equal("000217", coordinator.Settings.ActiveFunds[0].FundCode);
            Assert.Equal(2.6159m, coordinator.Settings.ActiveFunds[0].LastConfirmedNav);
            Assert.Equal(new DateOnly(2026, 12, 1), coordinator.Settings.ActiveFunds[0].LastConfirmedNavDate);

            // 2. Start full sync for 000217 and pause mid-request; user switches code back to 016530
            var fullSyncTask = coordinator.SyncActiveFundFullAsync("fund-slot-1");
            await gatedFundSvc.ProfileCallStarted.Task;

            await coordinator.UpdateSettingsAsync(s =>
            {
                var f = s.ActiveFunds[0];
                f.FundCode = "016530";
                f.Name = "鹏华碳中和主题混合A";
                f.LastConfirmedNav = 1.7900m;
            });

            gatedFundSvc.ProfileGate.SetResult(new FundOfficialProfile(
                "000217",
                "华安黄金ETF联接C",
                2.7000m,
                new DateOnly(2026, 12, 2),
                1.50m,
                0.9253m,
                "2026-09-30",
                [FundSwingCalculator.CreateHoldingFromCode("518880", "黄金ETF华安", 92.53m)],
                IsEtfFeeder: true));
            await fullSyncTask;

            Assert.Equal("016530", coordinator.Settings.ActiveFunds[0].FundCode);
            Assert.Equal("鹏华碳中和主题混合A", coordinator.Settings.ActiveFunds[0].Name);
            Assert.Equal(1.7900m, coordinator.Settings.ActiveFunds[0].LastConfirmedNav);
        }
        finally
        {
            dir.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task FundNavKline_TruncatedLsjzFallback_AllowsDailyButRejectsYearlyMonthlyWeekly_AndDoesNotCacheTruncated()
    {
        var dir = Directory.CreateTempSubdirectory("mw-lsjz-fallback-");
        try
        {
            var clock = new FakeClock(new DateTimeOffset(2026, 12, 2, 14, 30, 0, TimeSpan.FromHours(8)));
            var logger = new NullLogger();
            var calendar = new TradingCalendarService();
            var settingsStore = new JsonSettingsStore(logger, dir.FullName);
            var historyStore = new JsonHistoryStore(logger, dir.FullName);
            var desktop = new ControllableDesktop();
            var provider = new RecordingQuoteProvider(id => MakeQuote(id, id.Code, 100m, 0.5m, clock.UtcNow));
            var agg = new QuoteAggregatorService([provider], clock, logger);

            var lsjzRows = string.Join(",", Enumerable.Range(0, 20).Select(i =>
            {
                var d = new DateOnly(2026, 11, 5).AddDays(i);
                var nav = (1.6000m + i * 0.01m).ToString("0.0000", System.Globalization.CultureInfo.InvariantCulture);
                return $"{{\"FSRQ\":\"{d:yyyy-MM-dd}\",\"DWJZ\":\"{nav}\",\"JZZZL\":\"0.50\"}}";
            }));
            var lsjzJson = $"{{\"Data\":{{\"LSJZList\":[{lsjzRows}]}}}}";

            var t2025a = new DateTimeOffset(2025, 1, 2, 0, 0, 0, TimeSpan.FromHours(8)).ToUnixTimeMilliseconds();
            var t2025b = new DateTimeOffset(2025, 12, 31, 0, 0, 0, TimeSpan.FromHours(8)).ToUnixTimeMilliseconds();
            var t2026a = new DateTimeOffset(2026, 1, 5, 0, 0, 0, TimeSpan.FromHours(8)).ToUnixTimeMilliseconds();
            var t2026b = new DateTimeOffset(2026, 12, 1, 0, 0, 0, TimeSpan.FromHours(8)).ToUnixTimeMilliseconds();
            var fullPingzhongJs = $$"""
            var Data_netWorthTrend = [{"x":{{t2025a}},"y":1.2000},{"x":{{t2025b}},"y":1.5000},{"x":{{t2026a}},"y":1.5200},{"x":{{t2026b}},"y":1.7832}];
            """;

            var failPingzhong = true;
            using var httpClient = new HttpClient(new StubHttpMessageHandler(req =>
            {
                var uri = req.RequestUri!.ToString();
                if (uri.Contains("pingzhongdata"))
                {
                    return failPingzhong
                        ? new HttpResponseMessage(System.Net.HttpStatusCode.InternalServerError)
                        : new HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = new StringContent(fullPingzhongJs) };
                }
                if (uri.Contains("lsjz"))
                {
                    return new HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = new StringContent(lsjzJson) };
                }
                return new HttpResponseMessage(System.Net.HttpStatusCode.NotFound);
            }));

            var fundSvc = new EastmoneyFundDataService(httpClient, logger);
            using var coordinator = new AppStateCoordinator(clock, agg, calendar, settingsStore, historyStore, desktop, desktop, logger, fundSvc);
            await coordinator.InitializeAsync();

            var fund = FundSwingCalculator.CreatePenghuaCarbonNeutralityPreset();

            // When pingzhongdata fails and falls back to 20-day lsjz:
            // Yearly / Monthly / Weekly MUST NOT draw 20 days as a full year/month/week candle!
            var yearlyDegraded = await coordinator.GetActiveFundNavKlineAsync(fund, ChartPeriod.Yearly);
            Assert.False(yearlyDegraded.IsSupported);
            Assert.Contains("近20日", yearlyDegraded.StatusMessage);

            var monthlyDegraded = await coordinator.GetActiveFundNavKlineAsync(fund, ChartPeriod.Monthly);
            Assert.False(monthlyDegraded.IsSupported);

            var weeklyDegraded = await coordinator.GetActiveFundNavKlineAsync(fund, ChartPeriod.Weekly);
            Assert.False(weeklyDegraded.IsSupported);

            // Daily K-line CAN still legitimately display the recent 20 trading days
            var dailyDegraded = await coordinator.GetActiveFundNavKlineAsync(fund, ChartPeriod.Daily);
            Assert.True(dailyDegraded.IsSupported);
            Assert.Equal(20, dailyDegraded.Bars.Count);

            // Once pingzhongdata recovers, switching to Yearly (even without forceRefresh) must immediately fetch full history (truncated fallback was NOT cached!)
            failPingzhong = false;
            var yearlyRecovered = await coordinator.GetActiveFundNavKlineAsync(fund, ChartPeriod.Yearly, forceRefresh: false);
            Assert.True(yearlyRecovered.IsSupported);
            Assert.Equal(2, yearlyRecovered.Bars.Count);
            Assert.Equal(new DateOnly(2025, 12, 31), yearlyRecovered.Bars[0].Date);
            Assert.Equal(new DateOnly(2026, 12, 1), yearlyRecovered.Bars[1].Date);
        }
        finally
        {
            dir.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task SwingClosingReminder_IgnoresPreSleepStaleQuote_RetriesAfterFreshQuote_AndOfflineAlarmStillFires()
    {
        var dir = Directory.CreateTempSubdirectory("mw-sleep-stale-");
        try
        {
            var clock = new FakeClock(new DateTimeOffset(2026, 12, 17, 10, 0, 0, TimeSpan.FromHours(8)));
            var logger = new NullLogger();
            var calendar = new TradingCalendarService();
            var settingsStore = new JsonSettingsStore(logger, dir.FullName);
            var historyStore = new JsonHistoryStore(logger, dir.FullName);
            var desktop = new ControllableDesktop();

            var nextPrice = 106m;
            var provider = new RecordingQuoteProvider(id => MakeQuote(id, id.Code, nextPrice, nextPrice - 100m, clock.UtcNow));
            var agg = new QuoteAggregatorService([provider], clock, logger);

            var initial = DefaultPresets.CreateDefaultSettings();
            var sh = initial.Watchlist.First(i => i.Id == DefaultPresets.ShCompositeId);
            sh.AnchorPrice = 100m;
            sh.BuyThresholdPercent = -5m;
            sh.SellThresholdPercent = 5m;
            initial.EnableSwingClosingReminder = true;
            initial.SwingClosingReminderTime = new TimeOnly(14, 40);
            initial.ReminderRules =
            [
                new ReminderRule
                {
                    Id = "offline-1440",
                    Name = "离线定时提醒",
                    TriggerTime = new TimeOnly(14, 40),
                    CutoffTime = new TimeOnly(15, 0),
                    RepeatMode = RepeatMode.FundTradingDays,
                    Strength = ReminderStrength.Normal,
                    IsEnabled = true
                }
            ];
            await settingsStore.SaveAsync(initial);

            var regularAlerts = new List<ScheduledReminderEvent>();
            var swingAlerts = new List<SwingClosingAlertEvent>();
            using (var coordinator = new AppStateCoordinator(clock, agg, calendar, settingsStore, historyStore, desktop, desktop, logger))
            {
                coordinator.ReminderDue += ev => regularAlerts.Add(ev);
                coordinator.SwingClosingAlertTriggered += ev => swingAlerts.Add(ev);
                await coordinator.InitializeAsync();

                // 10:00 refresh caches price 106 (+6%, above +5% sell line) with NearRealtime status
                await coordinator.RefreshQuotesAsync();

                // Simulate system sleep until 14:40 on the same day, checking scheduler BEFORE quote refresh
                clock.UtcNow = new DateTimeOffset(2026, 12, 17, 14, 40, 0, TimeSpan.FromHours(8));
                await coordinator.TriggerImmediateSchedulerCheckAsync();

                // Offline regular alarm MUST fire immediately without waiting for network!
                Assert.Single(regularAlerts);
                Assert.Equal("offline-1440", regularAlerts[0].Rule.Id);

                // Stale 10:00 quote MUST NOT fire swing sell alert or occupy today's SWING_CLOSE dedup key!
                Assert.Empty(swingAlerts);
                var dedupBeforeRefresh = await historyStore.LoadDedupKeysAsync();
                Assert.DoesNotContain(dedupBeforeRefresh, k => k.StartsWith("SWING_CLOSE|", StringComparison.Ordinal));

                // Now refresh returns fresh 14:40 price 94 (-6%, crossing -5% buy line)
                nextPrice = 94m;
                await coordinator.HandleSystemResumeAsync(forceResetBackoff: true);

                var hitBatch = Assert.Single(swingAlerts);
                var hit = Assert.Single(hitBatch.HitItems);
                Assert.Equal(SwingSignalState.BuyZone, hit.Signal);
                Assert.Equal(-6.00m, hit.CumulativePercent);
                Assert.Contains(await historyStore.LoadDedupKeysAsync(), k => k == "SWING_CLOSE|2026-12-17|14:40");

                // Subsequent scheduler checks on same day must NOT fire again
                await coordinator.TriggerImmediateSchedulerCheckAsync();
                Assert.Single(swingAlerts);
            }

            // Restart coordinator at 14:42 -> dedup persists across restart
            clock.UtcNow = new DateTimeOffset(2026, 12, 17, 14, 42, 0, TimeSpan.FromHours(8));
            using var restarted = new AppStateCoordinator(clock, agg, calendar, settingsStore, historyStore, desktop, desktop, logger);
            var afterRestartSwing = new List<SwingClosingAlertEvent>();
            restarted.SwingClosingAlertTriggered += ev => afterRestartSwing.Add(ev);
            await restarted.InitializeAsync();
            await restarted.RefreshQuotesAsync();
            await restarted.TriggerImmediateSchedulerCheckAsync();
            Assert.Empty(afterRestartSwing);
        }
        finally
        {
            dir.Delete(recursive: true);
        }
    }

    [Fact]
    public void SwingClosingAndActiveFundEstimate_RejectsPreviousDayQuotes_AndPreservesValidHkUsAndOfficialNavPaths()
    {
        var today = new DateOnly(2026, 12, 17);
        var now1440 = new DateTimeOffset(2026, 12, 17, 14, 40, 0, TimeSpan.FromHours(8));
        var yesterday1500 = new DateTimeOffset(2026, 12, 16, 15, 0, 0, TimeSpan.FromHours(8));

        // 1. A-share quote received today with yesterday's QuoteTime and Delayed status MUST NOT trigger closing alert
        var settings = DefaultPresets.CreateDefaultSettings();
        var sh = settings.Watchlist.First(i => i.Id == DefaultPresets.ShCompositeId);
        sh.AnchorPrice = 100m;
        sh.SellThresholdPercent = 5m;

        var quotes = new Dictionary<InstrumentId, Quote>
        {
            [sh.Id] = new Quote
            {
                InstrumentId = sh.Id,
                Name = sh.Name,
                LastPrice = 106m,
                ChangePercent = 6m,
                QuoteTime = yesterday1500,
                ReceivedAt = now1440,
                Source = "Tencent",
                MarketStatus = MarketStatus.Trading,
                DelayStatus = DelayStatus.Delayed
            }
        };
        Assert.Empty(FundSwingCalculator.EvaluateSwingClosingHits(settings, quotes, today, now1440));

        // 2. Active fund with PositionFactor = 1.0, holding A (weight 9, yesterday +8%) + holding B (weight 1, today 0%):
        //    yesterday's +8% MUST be excluded -> estimate is 0.00% (NOT +7.20%) and MUST NOT trigger +5% sell line!
        var holdA = FundSwingCalculator.CreateHoldingFromCode("600519", "贵州茅台", 9m);
        var holdB = FundSwingCalculator.CreateHoldingFromCode("000858", "五粮液", 1m);
        var mixedFund = new ActiveFundConfig
        {
            Id = "mixed-day-fund",
            Name = "跨日持仓测试基",
            FundCode = "016530",
            PositionFactor = 1.0m,
            AnchorNav = 1.0000m,
            LastConfirmedNav = 1.0000m,
            LastConfirmedNavDate = new DateOnly(2026, 12, 16),
            SellThresholdPercent = 5m,
            IsEnabled = true,
            Holdings = [holdA, holdB]
        };

        var mixedQuotes = new Dictionary<InstrumentId, Quote>
        {
            [holdA.InstrumentId] = MakeQuote(holdA.InstrumentId, holdA.Name, 108m, 8m, yesterday1500) with { ReceivedAt = now1440 },
            [holdB.InstrumentId] = MakeQuote(holdB.InstrumentId, holdB.Name, 100m, 0m, now1440)
        };

        var estWithClock = FundSwingCalculator.CalculateActiveFundEstimate(mixedFund, mixedQuotes, today, now1440);
        Assert.Equal(1, estWithClock.PricedHoldingsCount);
        Assert.Equal(0.00m, estWithClock.EstimatedChangePercent);

        var estNoClock = FundSwingCalculator.CalculateActiveFundEstimate(mixedFund, mixedQuotes, today);
        Assert.Equal(1, estNoClock.PricedHoldingsCount);
        Assert.Equal(0.00m, estNoClock.EstimatedChangePercent);

        var fundSettings = new AppSettings { Watchlist = [], ActiveFunds = [mixedFund] };
        Assert.Empty(FundSwingCalculator.EvaluateSwingClosingHits(fundSettings, mixedQuotes, today, now1440));

        // 3. Valid paths MUST still work:
        //    (a) HK 15-min delayed quote today
        var hk = settings.Watchlist.First(i => i.Id == DefaultPresets.HstechId);
        hk.AnchorPrice = 100m;
        hk.SellThresholdPercent = 5m;
        //    (b) US overnight closed quote (2026-12-16 16:00 EST == 2026-12-17 05:00 CST)
        var us = settings.Watchlist.First(i => i.Id == DefaultPresets.NdxId);
        us.AnchorPrice = 100m;
        us.BuyThresholdPercent = -5m;
        //    (c) Today confirmed official NAV even with no holding quotes
        var confirmedFund = new ActiveFundConfig
        {
            Id = "today-nav-fund",
            Name = "当日官方净值基",
            FundCode = "000217",
            AnchorNav = 1.0000m,
            LastConfirmedNav = 1.0700m,
            LastConfirmedNavDate = today,
            LastConfirmedChangePercent = 7.00m,
            SellThresholdPercent = 5m,
            IsEnabled = true
        };
        var validSettings = new AppSettings { Watchlist = [hk, us], ActiveFunds = [confirmedFund] };
        var validQuotes = new Dictionary<InstrumentId, Quote>
        {
            [hk.Id] = new Quote
            {
                InstrumentId = hk.Id,
                Name = hk.Name,
                LastPrice = 106m,
                ChangePercent = 6m,
                QuoteTime = now1440.AddMinutes(-15),
                ReceivedAt = now1440,
                Source = "Tencent",
                MarketStatus = MarketStatus.Trading,
                DelayStatus = DelayStatus.Delayed
            },
            [us.Id] = new Quote
            {
                InstrumentId = us.Id,
                Name = us.Name,
                LastPrice = 93m,
                ChangePercent = -7m,
                QuoteTime = new DateTimeOffset(2026, 12, 17, 5, 0, 0, TimeSpan.FromHours(8)),
                ReceivedAt = now1440,
                Source = "Eastmoney",
                MarketStatus = MarketStatus.Closed,
                DelayStatus = DelayStatus.EndOfDay
            }
        };

        var validHits = FundSwingCalculator.EvaluateSwingClosingHits(validSettings, validQuotes, today, now1440);
        Assert.Equal(3, validHits.Count);
        Assert.Contains(validHits, h => h.Name == hk.Name && h.Signal == SwingSignalState.SellZone);
        Assert.Contains(validHits, h => h.Name == us.Name && h.Signal == SwingSignalState.BuyZone);
        Assert.Contains(validHits, h => h.Name == confirmedFund.Name && h.Signal == SwingSignalState.SellZone);
    }

    [Fact]
    public Task SettingsViewModel_FundCodeChangedMidSync_DiscardsStaleResponse_AndBlocksMixedSaveUntilResynced() =>
        wpf.RunOnUiAsync(async () =>
        {
            var dir = Directory.CreateTempSubdirectory("mw-settings-fundcode-");
            try
            {
                var clock = new FakeClock(new DateTimeOffset(2026, 12, 17, 14, 0, 0, TimeSpan.FromHours(8)));
                var logger = new NullLogger();
                var calendar = new TradingCalendarService();
                var settingsStore = new JsonSettingsStore(logger, dir.FullName);
                var historyStore = new JsonHistoryStore(logger, dir.FullName);
                var desktop = new ControllableDesktop();
                var provider = new RecordingQuoteProvider(id => MakeQuote(id, id.Code, 100m, 0m, clock.UtcNow));
                var agg = new QuoteAggregatorService([provider], clock, logger);

                var initial = DefaultPresets.CreateDefaultSettings();
                var gold = FundSwingCalculator.CreateHuaAnGoldEtfFeederCPreset();
                gold.Id = "gold-row";
                gold.LastConfirmedNav = 2.6000m;
                gold.LastConfirmedNavDate = new DateOnly(2026, 12, 16);
                gold.AnchorNav = 2.5000m;
                gold.BuyThresholdPercent = -3.0m;
                gold.SellThresholdPercent = 5.0m;
                gold.LastAddPositionDate = new DateOnly(2026, 12, 1);
                initial.ActiveFunds.Add(gold);
                await settingsStore.SaveAsync(initial);

                var sync1Started = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                var sync1Gate = new TaskCompletionSource<FundOfficialProfile>(TaskCreationOptions.RunContinuationsAsynchronously);
                var callCount = 0;
                var fundSvc = new ScriptedFundDataService(code =>
                {
                    var idx = Interlocked.Increment(ref callCount);
                    if (idx == 1)
                    {
                        sync1Started.TrySetResult(true);
                        return sync1Gate.Task;
                    }
                    return Task.FromResult(new FundOfficialProfile(
                        "016530",
                        "鹏华碳中和主题混合A",
                        1.7800m,
                        new DateOnly(2026, 12, 16),
                        0.45m,
                        0.91m,
                        "2026-09-30",
                        [FundSwingCalculator.CreateHoldingFromCode("301550", "斯菱股份", 7.49m)],
                        IsEtfFeeder: false));
                });

                using var coordinator = new AppStateCoordinator(clock, agg, calendar, settingsStore, historyStore, desktop, desktop, logger, fundSvc);
                await coordinator.InitializeAsync();

                var themeManager = new ThemeManager();
                var vm = new SettingsViewModel(coordinator, themeManager, desktop);
                var closeCount = 0;
                vm.CloseRequested += () => closeCount++;

                var row = Assert.Single(vm.ActiveFunds);
                Assert.Equal("000217", row.FundCode);
                Assert.False(row.HasStaleOfficialDataForCurrentCode);

                // 1. Click sync 000217; while in flight, user changes FundCode to 016530
                var staleSyncTask = vm.SyncActiveFundOfficialCommand.ExecuteAsync(row);
                await sync1Started.Task;
                row.FundCode = "016530";
                Assert.True(row.HasStaleOfficialDataForCurrentCode);

                // Old 000217 response returns -> MUST be discarded, input stays 016530, status does NOT say synced
                sync1Gate.SetResult(new FundOfficialProfile(
                    "000217",
                    "华安黄金ETF联接C",
                    2.6800m,
                    new DateOnly(2026, 12, 17),
                    3.08m,
                    0.9253m,
                    "2026-09-30",
                    [FundSwingCalculator.CreateHoldingFromCode("518880", "黄金ETF华安", 92.53m)],
                    IsEtfFeeder: true));
                await staleSyncTask;

                Assert.Equal("016530", row.FundCode);
                Assert.DoesNotContain("已同步", vm.StatusMessage);
                Assert.Equal(2.6000m, decimal.Parse(row.LastConfirmedNavText, System.Globalization.CultureInfo.InvariantCulture));

                // 2. Trying to Save directly without re-syncing 016530 MUST be blocked so mixed data is never persisted!
                await vm.SaveCommand.ExecuteAsync(null);
                Assert.Equal(0, closeCount);
                Assert.Contains("016530", vm.StatusMessage);
                var diskAfterBlocked = (await settingsStore.LoadAsync()).Settings;
                Assert.Equal("000217", diskAfterBlocked.ActiveFunds[0].FundCode);
                Assert.Equal(2.6000m, diskAfterBlocked.ActiveFunds[0].LastConfirmedNav);

                // 3. Re-syncing 016530 replaces official data cleanly while preserving user's swing anchor/thresholds/add date
                await vm.SyncActiveFundOfficialCommand.ExecuteAsync(row);
                Assert.False(row.HasStaleOfficialDataForCurrentCode);
                Assert.Equal("016530", row.FundCode);
                Assert.Equal("鹏华碳中和主题混合A", row.Name);
                Assert.False(row.IsEtfFeeder);
                Assert.Equal(1.7800m, decimal.Parse(row.LastConfirmedNavText, System.Globalization.CultureInfo.InvariantCulture));
                Assert.Equal(2.5000m, decimal.Parse(row.AnchorNavText, System.Globalization.CultureInfo.InvariantCulture));
                Assert.Equal("-3", row.BuyThresholdText);
                Assert.Equal("5", row.SellThresholdText);
                Assert.Equal("2026-12-01", row.LastAddDateText);

                // 4. Add a brand-new manual fund (no official sync) -> Save MUST succeed for both!
                vm.AddActiveFundCommand.Execute(null);
                var manualRow = vm.ActiveFunds[1];
                manualRow.Name = "我的手工配置基金";
                manualRow.FundCode = "999001";
                manualRow.Holdings.Add(EditableFundHoldingViewModel.FromModel(FundSwingCalculator.CreateHoldingFromCode("600519", "贵州茅台", 10m)));
                Assert.False(manualRow.HasStaleOfficialDataForCurrentCode);

                await vm.SaveCommand.ExecuteAsync(null);
                Assert.Equal(1, closeCount);

                var diskAfterSave = (await settingsStore.LoadAsync()).Settings;
                Assert.Equal(2, diskAfterSave.ActiveFunds.Count);
                Assert.Equal("016530", diskAfterSave.ActiveFunds[0].FundCode);
                Assert.Equal(1.7800m, diskAfterSave.ActiveFunds[0].LastConfirmedNav);
                Assert.False(diskAfterSave.ActiveFunds[0].IsEtfFeeder);
                Assert.Equal(2.5000m, diskAfterSave.ActiveFunds[0].AnchorNav);
                Assert.Equal("我的手工配置基金", diskAfterSave.ActiveFunds[1].Name);
            }
            finally
            {
                dir.Delete(recursive: true);
            }
        });

    [Fact]
    public async Task OfficialNavSync_RejectsOlderAndDatelessResponses_AcceptsSameDayCorrection_AndFullSyncUpdatesHoldingsIndependently()
    {
        var dir = Directory.CreateTempSubdirectory("mw-nav-monotonic-");
        try
        {
            var clock = new FakeClock(new DateTimeOffset(2026, 12, 17, 20, 30, 0, TimeSpan.FromHours(8)));
            var logger = new NullLogger();
            var calendar = new TradingCalendarService();
            var settingsStore = new JsonSettingsStore(logger, dir.FullName);
            var historyStore = new JsonHistoryStore(logger, dir.FullName);
            var desktop = new ControllableDesktop();
            var provider = new RecordingQuoteProvider(id => MakeQuote(id, id.Code, 100m, 0m, clock.UtcNow));
            var agg = new QuoteAggregatorService([provider], clock, logger);

            var initial = DefaultPresets.CreateDefaultSettings();
            var fund = FundSwingCalculator.CreateHuaAnGoldEtfFeederCPreset();
            fund.Id = "gold-mono";
            fund.LastConfirmedNav = 2.5500m;
            fund.LastConfirmedNavDate = new DateOnly(2026, 12, 15);
            fund.LastConfirmedChangePercent = -0.20m;
            initial.ActiveFunds.Add(fund);
            await settingsStore.SaveAsync(initial);

            var gated = new GatedFundDataService();
            using var coordinator = new AppStateCoordinator(clock, agg, calendar, settingsStore, historyStore, desktop, desktop, logger, gated);
            await coordinator.InitializeAsync();

            // 1. Start official NAV sync and suspend mid-request; concurrently write 2026-12-17 NAV 2.8000
            var staleSyncTask = coordinator.SyncActiveFundsOfficialNavAsync(force: true);
            await gated.NavCallStarted.Task;

            await coordinator.UpdateSettingsAsync(s =>
            {
                var f = s.ActiveFunds[0];
                f.LastConfirmedNav = 2.8000m;
                f.LastConfirmedNavDate = new DateOnly(2026, 12, 17);
                f.LastConfirmedChangePercent = 1.25m;
            });

            // Release stale 2026-12-16 response (2.6000) -> MUST NOT overwrite newer 2026-12-17 / 2.8000!
            gated.NavGate.SetResult(new FundOfficialNavInfo("000217", "华安黄金ETF联接C", 2.6000m, new DateOnly(2026, 12, 16), -0.50m));
            var updatedCount = await staleSyncTask;

            Assert.Equal(0, updatedCount);
            Assert.Equal(2.8000m, coordinator.Settings.ActiveFunds[0].LastConfirmedNav);
            Assert.Equal(new DateOnly(2026, 12, 17), coordinator.Settings.ActiveFunds[0].LastConfirmedNavDate);
            Assert.Equal(1.25m, coordinator.Settings.ActiveFunds[0].LastConfirmedChangePercent);
            var disk1 = (await settingsStore.LoadAsync()).Settings.ActiveFunds[0];
            Assert.Equal(2.8000m, disk1.LastConfirmedNav);
            Assert.Equal(new DateOnly(2026, 12, 17), disk1.LastConfirmedNavDate);

            // 2. Dateless NAV response MUST NOT overwrite a dated NAV; same-day official correction MUST succeed;
            //    full sync with older NAV MUST still update holdings & position ratio independently!
            var fakeSvc = new FakeFundDataService
            {
                NavFactory = _ => new FundOfficialNavInfo("000217", "华安黄金ETF联接C", 2.5000m, null, -2.0m),
                ProfileFactory = _ => new FundOfficialProfile(
                    "000217",
                    "华安黄金ETF联接C",
                    2.6000m,
                    new DateOnly(2026, 12, 16),
                    -0.50m,
                    0.95m,
                    "2026-12-31",
                    [FundSwingCalculator.CreateHoldingFromCode("518880", "黄金ETF华安", 95.00m)],
                    IsEtfFeeder: true)
            };
            using var coordinator2 = new AppStateCoordinator(clock, agg, calendar, settingsStore, historyStore, desktop, desktop, logger, fakeSvc);
            await coordinator2.InitializeAsync();
            Assert.Equal(0, await coordinator2.SyncActiveFundsOfficialNavAsync(force: true));
            Assert.Equal(2.8000m, coordinator2.Settings.ActiveFunds[0].LastConfirmedNav);

            // Full sync has stale NAV (12-16) but newer holdings/ratio (0.95) -> holdings update, NAV stays 12-17!
            await coordinator2.SyncActiveFundFullAsync("gold-mono");
            Assert.Equal(0.95m, coordinator2.Settings.ActiveFunds[0].PositionFactor);
            Assert.Equal(95.00m, coordinator2.Settings.ActiveFunds[0].Holdings[0].WeightPercent);
            Assert.Equal(2.8000m, coordinator2.Settings.ActiveFunds[0].LastConfirmedNav);
            Assert.Equal(new DateOnly(2026, 12, 17), coordinator2.Settings.ActiveFunds[0].LastConfirmedNavDate);

            // Same-day official NAV correction (2026-12-17 / 2.8050 / +1.43%) MUST apply cleanly
            var correctionSvc = new FakeFundDataService
            {
                NavFactory = _ => new FundOfficialNavInfo("000217", "华安黄金ETF联接C", 2.8050m, new DateOnly(2026, 12, 17), 1.43m),
                ProfileFactory = _ => throw new NotSupportedException()
            };
            using var coordinator3 = new AppStateCoordinator(clock, agg, calendar, settingsStore, historyStore, desktop, desktop, logger, correctionSvc);
            await coordinator3.InitializeAsync();
            Assert.Equal(1, await coordinator3.SyncActiveFundsOfficialNavAsync(force: true));
            Assert.Equal(2.8050m, coordinator3.Settings.ActiveFunds[0].LastConfirmedNav);
            Assert.Equal(1.43m, coordinator3.Settings.ActiveFunds[0].LastConfirmedChangePercent);
        }
        finally
        {
            dir.Delete(recursive: true);
        }
    }

    [Fact]
    public Task IntradayChartViewModel_CrossDaySubtitle_AndWatchlistSessionBreakLabel_DisplayAccurately() =>
        wpf.RunOnUiAsync(async () =>
        {
            var dir = Directory.CreateTempSubdirectory("mw-crossday-subtitle-");
            try
            {
                var clock = new FakeClock(new DateTimeOffset(2026, 12, 17, 10, 20, 0, TimeSpan.FromHours(8)));
                var logger = new NullLogger();
                var calendar = new TradingCalendarService();
                var settingsStore = new JsonSettingsStore(logger, dir.FullName);
                var historyStore = new JsonHistoryStore(logger, dir.FullName);
                var desktop = new ControllableDesktop();

                var crossSeries = EastmoneyQuoteProvider.ParseIntradayPayload(DefaultPresets.ShfeGoldId, """
                {
                  "data": {
                    "preClose": 796.96,
                    "trends": [
                      "2026-12-16 21:00,792.50,792.50,792.50,792.50,0,0.00,792.500",
                      "2026-12-17 10:00,795.30,795.40,795.50,795.22,317,252129000.00,794.120"
                    ]
                  }
                }
                """);
                var sameDaySeries = EastmoneyQuoteProvider.ParseIntradayPayload(DefaultPresets.ShCompositeId, """
                {
                  "data": {
                    "preClose": 3400.00,
                    "trends": [
                      "2026-12-17 09:30,3405.00,3405.00,3405.00,3405.00,10,1000.00,3405.00",
                      "2026-12-17 15:00,3420.00,3420.00,3420.00,3420.00,20,2000.00,3412.00"
                    ]
                  }
                }
                """);

                var intradayProvider = new MapIntradayProvider(new Dictionary<InstrumentId, IntradaySeries>
                {
                    [DefaultPresets.ShfeGoldId] = crossSeries,
                    [DefaultPresets.ShCompositeId] = sameDaySeries
                });
                var agg = new QuoteAggregatorService([intradayProvider], clock, logger);
                using var coordinator = new AppStateCoordinator(clock, agg, calendar, settingsStore, historyStore, desktop, desktop, logger);
                await coordinator.InitializeAsync();

                var chartVm = new IntradayChartViewModel(coordinator);

                var shfeInst = new Instrument
                {
                    Id = DefaultPresets.ShfeGoldId,
                    Name = "沪金主连",
                    DisplayCode = "AUM",
                    EastmoneySecIdHint = "113.aum"
                };
                await chartVm.LoadForInstrumentAsync(shfeInst);
                Assert.True(chartVm.HasChartData);
                Assert.StartsWith("12-16 21:00 ~ 12-17 10:00 (2点)", chartVm.Subtitle);

                var shInst = coordinator.Settings.Watchlist.First(i => i.Id == DefaultPresets.ShCompositeId);
                await chartVm.LoadForInstrumentAsync(shInst);
                Assert.True(chartVm.HasChartData);
                Assert.StartsWith("2026-12-17 · 09:30~15:00 (2点)", chartVm.Subtitle);

                // Verify WatchlistItemViewModel maps MarketStatus.SessionBreak -> "盘间休息"
                var itemVm = new WatchlistItemViewModel(shfeInst, new ThemeManager());
                itemVm.ApplyQuote(new Quote
                {
                    InstrumentId = shfeInst.Id,
                    Name = shfeInst.Name,
                    LastPrice = 795.40m,
                    ChangePercent = -0.20m,
                    QuoteTime = clock.UtcNow.AddMinutes(-5),
                    ReceivedAt = clock.UtcNow,
                    Source = "Eastmoney",
                    MarketStatus = MarketStatus.SessionBreak,
                    DelayStatus = DelayStatus.Unknown
                }, new DateOnly(2026, 12, 17));
                Assert.Equal("盘间休息", itemVm.MarketStatusText);
            }
            finally
            {
                dir.Delete(recursive: true);
            }
        });

    [Fact]
    public Task ActiveFund_MainMiniAndSwingAlert_StayConsistentWithRealEastmoneyParser_AndHandleInsufficientAndPostCloseData() =>
        wpf.RunOnUiAsync(async () =>
        {
            // Scenario A (14:41 CST): Holding 1 (weight 9, +8%, 4h stale at 10:41) + Holding 2 (weight 1, -8%, fresh at 14:41)
            // MainWindow, MiniWindow, and SwingClosingAlert MUST ALL agree on BuyZone (-8.00%, covered weight 1.00%).
            var dir1 = Directory.CreateTempSubdirectory("mw-recheck-a1-");
            try
            {
                var now1441 = new DateTimeOffset(2026, 12, 17, 14, 41, 0, TimeSpan.FromHours(8));
                var stale1041Unix = new DateTimeOffset(2026, 12, 17, 10, 41, 0, TimeSpan.FromHours(8)).ToUnixTimeSeconds();
                var fresh1441Unix = now1441.ToUnixTimeSeconds();
                var close1500Unix = new DateTimeOffset(2026, 12, 17, 15, 0, 0, TimeSpan.FromHours(8)).ToUnixTimeSeconds();

                var clock = new FakeClock(now1441);
                var logger = new NullLogger();
                var calendar = new TradingCalendarService();
                var settingsStore = new JsonSettingsStore(logger, dir1.FullName);
                var historyStore = new JsonHistoryStore(logger, dir1.FullName);
                var desktop = new ControllableDesktop();

                var mode = "mixed";
                using var httpClient = new HttpClient(new StubHttpMessageHandler(_ =>
                {
                    var payload = mode switch
                    {
                        "mixed" => $$$"""
                        {"data":{"diff":[
                          {"f12":"600519","f13":1,"f14":"贵州茅台","f2":108.00,"f3":8.00,"f4":8.00,"f18":100.00,"f124":{{{stale1041Unix}}}},
                          {"f12":"000858","f13":0,"f14":"五粮液","f2":92.00,"f3":-8.00,"f4":-8.00,"f18":100.00,"f124":{{{fresh1441Unix}}}}
                        ]}}
                        """,
                        "all-stale" => $$$"""
                        {"data":{"diff":[
                          {"f12":"600519","f13":1,"f14":"贵州茅台","f2":108.00,"f3":8.00,"f4":8.00,"f18":100.00,"f124":{{{stale1041Unix}}}},
                          {"f12":"000858","f13":0,"f14":"五粮液","f2":108.00,"f3":8.00,"f4":8.00,"f18":100.00,"f124":{{{stale1041Unix}}}}
                        ]}}
                        """,
                        _ => $$$"""
                        {"data":{"diff":[
                          {"f12":"600519","f13":1,"f14":"贵州茅台","f2":102.00,"f3":2.00,"f4":2.00,"f18":100.00,"f124":{{{close1500Unix}}}},
                          {"f12":"000858","f13":0,"f14":"五粮液","f2":102.00,"f3":2.00,"f4":2.00,"f18":100.00,"f124":{{{close1500Unix}}}}
                        ]}}
                        """
                    };
                    return new HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = new StringContent(payload) };
                }));

                var emProvider = new EastmoneyQuoteProvider(httpClient, clock, calendar);
                var agg = new QuoteAggregatorService([emProvider], clock, logger);

                var initial = DefaultPresets.CreateDefaultSettings();
                initial.Watchlist.Clear();
                initial.EnableSwingClosingReminder = true;
                initial.SwingClosingReminderTime = new TimeOnly(14, 40);
                initial.ActiveFunds =
                [
                    new ActiveFundConfig
                    {
                        Id = "consistency-fund",
                        Name = "一致性校验基",
                        FundCode = "016530",
                        PositionFactor = 1.0m,
                        BuyThresholdPercent = -5m,
                        SellThresholdPercent = 5m,
                        IsEnabled = true,
                        ShowInMiniWindow = true,
                        Holdings =
                        [
                            FundSwingCalculator.CreateHoldingFromCode("600519", "贵州茅台", 9m),
                            FundSwingCalculator.CreateHoldingFromCode("000858", "五粮液", 1m)
                        ]
                    }
                ];
                await settingsStore.SaveAsync(initial);

                var swingEvents = new List<SwingClosingAlertEvent>();
                using var coordinator = new AppStateCoordinator(clock, agg, calendar, settingsStore, historyStore, desktop, desktop, logger);
                coordinator.SwingClosingAlertTriggered += ev => swingEvents.Add(ev);
                await coordinator.InitializeAsync();

                var themeManager = new ThemeManager();
                var mainVm = new MainViewModel(coordinator, clock, themeManager, new StubUpdateService());
                var miniVm = new MiniWindowViewModel(coordinator, clock, themeManager);

                // 1. Mixed batch: stale +8% holding excluded consistently across MainWindow, MiniWindow, and SwingClosingAlert
                await coordinator.RefreshQuotesAsync();
                await wpf.DrainUiQueueAsync();
                await coordinator.TriggerImmediateSchedulerCheckAsync();

                var mainFund = Assert.Single(mainVm.ActiveFundItems);
                Assert.Equal("-8.00%", mainFund.EstimatedChangeText);
                Assert.Equal("买 -8.00%", mainFund.AnchorBadgeText);
                Assert.True(mainFund.IsSwingBuyHit);
                Assert.False(mainFund.IsSwingSellHit);
                Assert.Equal(1.00m, mainFund.LatestResult!.CoveredWeightPercent);
                Assert.Equal(1, mainFund.LatestResult.PricedHoldingsCount);
                Assert.Equal("行情过期", mainFund.Holdings[0].StatusText);
                Assert.Equal("计入", mainFund.Holdings[1].StatusText);

                var miniFund = Assert.Single(miniVm.ActiveFundItems);
                Assert.Equal("-8.00%", miniFund.EstimatedChangeText);
                Assert.True(miniFund.IsSwingBuyHit);
                Assert.False(miniFund.IsSwingSellHit);

                var ev = Assert.Single(swingEvents);
                var hit = Assert.Single(ev.HitItems);
                Assert.Equal(SwingSignalState.BuyZone, hit.Signal);
                Assert.Equal(-8.00m, hit.CumulativePercent);

                // 2. Post-close review at 16:30 CST: 15:00 closing quotes remain valid in UI review (not stripped by 20m intraday cap)
                mode = "post-close";
                clock.UtcNow = new DateTimeOffset(2026, 12, 17, 16, 30, 0, TimeSpan.FromHours(8));
                await coordinator.RefreshQuotesAsync();
                await wpf.DrainUiQueueAsync();
                Assert.Equal("+2.00%", mainFund.EstimatedChangeText);
                Assert.Equal(2, mainFund.LatestResult!.PricedHoldingsCount);
                Assert.Equal(10.00m, mainFund.LatestResult.CoveredWeightPercent);
            }
            finally
            {
                dir1.Delete(recursive: true);
            }

            // 3. Isolated insufficient-data check: when ALL holdings are stale at 14:41, UI shows insufficient & waits, 0 alerts fire
            var dir2 = Directory.CreateTempSubdirectory("mw-recheck-a2-");
            try
            {
                var now1441 = new DateTimeOffset(2026, 12, 17, 14, 41, 0, TimeSpan.FromHours(8));
                var stale1041Unix = new DateTimeOffset(2026, 12, 17, 10, 41, 0, TimeSpan.FromHours(8)).ToUnixTimeSeconds();
                var clock = new FakeClock(now1441);
                var logger = new NullLogger();
                var calendar = new TradingCalendarService();
                var settingsStore = new JsonSettingsStore(logger, dir2.FullName);
                var historyStore = new JsonHistoryStore(logger, dir2.FullName);
                var desktop = new ControllableDesktop();

                using var httpClient = new HttpClient(new StubHttpMessageHandler(_ =>
                    new HttpResponseMessage(System.Net.HttpStatusCode.OK)
                    {
                        Content = new StringContent($$$"""
                        {"data":{"diff":[
                          {"f12":"600519","f13":1,"f14":"贵州茅台","f2":108.00,"f3":8.00,"f4":8.00,"f18":100.00,"f124":{{{stale1041Unix}}}},
                          {"f12":"000858","f13":0,"f14":"五粮液","f2":108.00,"f3":8.00,"f4":8.00,"f18":100.00,"f124":{{{stale1041Unix}}}}
                        ]}}
                        """)
                    }));

                var emProvider = new EastmoneyQuoteProvider(httpClient, clock, calendar);
                var agg = new QuoteAggregatorService([emProvider], clock, logger);
                var initial = DefaultPresets.CreateDefaultSettings();
                initial.Watchlist.Clear();
                initial.EnableSwingClosingReminder = true;
                initial.SwingClosingReminderTime = new TimeOnly(14, 40);
                initial.ActiveFunds =
                [
                    new ActiveFundConfig
                    {
                        Id = "insufficient-fund",
                        Name = "数据不足校验基",
                        FundCode = "016530",
                        PositionFactor = 1.0m,
                        BuyThresholdPercent = -5m,
                        SellThresholdPercent = 5m,
                        IsEnabled = true,
                        Holdings =
                        [
                            FundSwingCalculator.CreateHoldingFromCode("600519", "贵州茅台", 9m),
                            FundSwingCalculator.CreateHoldingFromCode("000858", "五粮液", 1m)
                        ]
                    }
                ];
                await settingsStore.SaveAsync(initial);

                var swingEvents = new List<SwingClosingAlertEvent>();
                using var coordinator = new AppStateCoordinator(clock, agg, calendar, settingsStore, historyStore, desktop, desktop, logger);
                coordinator.SwingClosingAlertTriggered += ev => swingEvents.Add(ev);
                await coordinator.InitializeAsync();

                var mainVm = new MainViewModel(coordinator, clock, new ThemeManager(), new StubUpdateService());
                await coordinator.RefreshQuotesAsync();
                await wpf.DrainUiQueueAsync();
                await coordinator.TriggerImmediateSchedulerCheckAsync();

                var mainFund = Assert.Single(mainVm.ActiveFundItems);
                Assert.Equal("--", mainFund.EstimatedChangeText);
                Assert.Equal("", mainFund.AnchorBadgeText);
                Assert.False(mainFund.IsSwingBuyHit);
                Assert.False(mainFund.IsSwingSellHit);
                Assert.Contains("有效实时行情不足", mainFund.CoverageSummaryText);
                Assert.Equal(0m, mainFund.LatestResult!.CoveredWeightPercent);
                Assert.Empty(swingEvents);
            }
            finally
            {
                dir2.Delete(recursive: true);
            }
        });

    [Fact]
    public async Task ShortSleepResume_Guards2MinCacheAndPreResumeInFlightRequest_WhileOfflineAlarmOfficialNavAndCutoffWork()
    {
        // Case B1: Short 2-minute sleep (14:38 quote 106 -> 14:40 resume -> fresh 94).
        // Even though 14:38 is < 3 min old, resume MUST NOT consume the day's swing alert with pre-sleep 106.
        var dir1 = Directory.CreateTempSubdirectory("mw-recheck-b1-");
        try
        {
            var clock = new FakeClock(new DateTimeOffset(2026, 12, 17, 14, 38, 0, TimeSpan.FromHours(8)));
            var logger = new NullLogger();
            var calendar = new TradingCalendarService();
            var settingsStore = new JsonSettingsStore(logger, dir1.FullName);
            var historyStore = new JsonHistoryStore(logger, dir1.FullName);
            var desktop = new ControllableDesktop();
            var provider = new ControllableSwingQuoteProvider(clock);
            var agg = new QuoteAggregatorService([provider], clock, logger);

            var initial = DefaultPresets.CreateDefaultSettings();
            var sh = initial.Watchlist.First(i => i.Id == DefaultPresets.ShCompositeId);
            sh.AnchorPrice = 100m;
            sh.BuyThresholdPercent = -5m;
            sh.SellThresholdPercent = 5m;
            initial.EnableSwingClosingReminder = true;
            initial.SwingClosingReminderTime = new TimeOnly(14, 40);
            initial.ReminderRules =
            [
                new ReminderRule
                {
                    Id = "offline-1440",
                    Name = "离线定时闹钟",
                    TriggerTime = new TimeOnly(14, 40),
                    CutoffTime = new TimeOnly(15, 0),
                    RepeatMode = RepeatMode.FundTradingDays,
                    Strength = ReminderStrength.Normal,
                    IsEnabled = true
                }
            ];
            await settingsStore.SaveAsync(initial);

            var regularAlerts = new List<ScheduledReminderEvent>();
            var swingAlerts = new List<SwingClosingAlertEvent>();
            using var coordinator = new AppStateCoordinator(clock, agg, calendar, settingsStore, historyStore, desktop, desktop, logger);
            coordinator.ReminderDue += ev => regularAlerts.Add(ev);
            coordinator.SwingClosingAlertTriggered += ev => swingAlerts.Add(ev);
            await coordinator.InitializeAsync();

            // 14:38 cached quote 106 (+6%, Sell)
            provider.NextPrice = 106m;
            await coordinator.RefreshQuotesAsync();

            // Wake up at 14:40; suspend the post-resume refresh to inspect state BEFORE fresh 94 arrives
            clock.UtcNow = new DateTimeOffset(2026, 12, 17, 14, 40, 0, TimeSpan.FromHours(8));
            provider.ArmGate(94m);
            var resumeTask = coordinator.HandleSystemResumeAsync(forceResetBackoff: true);
            await provider.CallStarted!.Task;

            // Before post-resume refresh completes: offline alarm fired immediately, NO swing alert, NO SWING_CLOSE key!
            Assert.Single(regularAlerts);
            Assert.Empty(swingAlerts);
            Assert.DoesNotContain(await historyStore.LoadDedupKeysAsync(), k => k.StartsWith("SWING_CLOSE|", StringComparison.Ordinal));

            // Even if the 1-second background scheduler ticks while refresh is still in flight -> STILL 0 swing alerts!
            await coordinator.TriggerImmediateSchedulerCheckAsync();
            Assert.Empty(swingAlerts);

            // Release fresh post-resume quote 94 -> triggers exactly ONE Buy alert!
            provider.ReleaseGate();
            await resumeTask;

            var hitBatch = Assert.Single(swingAlerts);
            var hit = Assert.Single(hitBatch.HitItems);
            Assert.Equal(SwingSignalState.BuyZone, hit.Signal);
            Assert.Equal(-6.00m, hit.CumulativePercent);
        }
        finally
        {
            dir1.Delete(recursive: true);
        }

        // Case B2: Pre-resume in-flight quote request started at 14:38 returns 106 AFTER 14:40 resume.
        // Resume refresh MUST NOT be skipped, pre-resume response MUST NOT trigger Sell, post-resume 94 triggers Buy!
        var dir2 = Directory.CreateTempSubdirectory("mw-recheck-b2-");
        try
        {
            var clock = new FakeClock(new DateTimeOffset(2026, 12, 17, 14, 38, 0, TimeSpan.FromHours(8)));
            var logger = new NullLogger();
            var calendar = new TradingCalendarService();
            var settingsStore = new JsonSettingsStore(logger, dir2.FullName);
            var historyStore = new JsonHistoryStore(logger, dir2.FullName);
            var desktop = new ControllableDesktop();
            var provider = new ControllableSwingQuoteProvider(clock);
            var agg = new QuoteAggregatorService([provider], clock, logger);

            var initial = DefaultPresets.CreateDefaultSettings();
            var sh = initial.Watchlist.First(i => i.Id == DefaultPresets.ShCompositeId);
            sh.AnchorPrice = 100m;
            sh.BuyThresholdPercent = -5m;
            sh.SellThresholdPercent = 5m;
            initial.EnableSwingClosingReminder = true;
            initial.SwingClosingReminderTime = new TimeOnly(14, 40);
            initial.ReminderRules = [];
            await settingsStore.SaveAsync(initial);

            var swingAlerts = new List<SwingClosingAlertEvent>();
            using var coordinator = new AppStateCoordinator(clock, agg, calendar, settingsStore, historyStore, desktop, desktop, logger);
            coordinator.SwingClosingAlertTriggered += ev => swingAlerts.Add(ev);
            await coordinator.InitializeAsync();

            // Pre-resume request #1 starts at 14:38 and stalls across sleep
            provider.ArmGate(106m);
            var preResumeRefresh = coordinator.RefreshQuotesAsync();
            await provider.CallStarted!.Task;

            // Wake up at 14:40 while request #1 is STILL holding _refreshGate!
            clock.UtcNow = new DateTimeOffset(2026, 12, 17, 14, 40, 0, TimeSpan.FromHours(8));
            var resumeTask = coordinator.HandleSystemResumeAsync(forceResetBackoff: true);

            // Prepare gate for post-resume request #2 before releasing pre-resume request #1
            var postResumeStarted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var postResumeGate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            provider.QueueNextGate(94m, postResumeStarted, postResumeGate);

            // Release pre-resume request #1 (returns 106 at 14:40!)
            provider.ReleaseGate();
            await preResumeRefresh;
            await postResumeStarted.Task;

            // Scheduler check after stale in-flight #1 returned 106 MUST still emit 0 swing alerts!
            await coordinator.TriggerImmediateSchedulerCheckAsync();
            Assert.Empty(swingAlerts);

            // Release post-resume request #2 (returns 94) -> triggers exactly ONE Buy alert!
            postResumeGate.SetResult(true);
            await resumeTask;

            var hitBatch = Assert.Single(swingAlerts);
            var hit = Assert.Single(hitBatch.HitItems);
            Assert.Equal(SwingSignalState.BuyZone, hit.Signal);
            Assert.Equal(-6.00m, hit.CumulativePercent);
        }
        finally
        {
            dir2.Delete(recursive: true);
        }

        // Case B3: Offline after resume -> regular alarm fires immediately, today's confirmed official NAV is NOT blocked,
        // and quote-dependent swing alert never back-fires after 15:00 cutoff!
        var dir3 = Directory.CreateTempSubdirectory("mw-recheck-b3-");
        try
        {
            var clock = new FakeClock(new DateTimeOffset(2026, 12, 17, 14, 38, 0, TimeSpan.FromHours(8)));
            var logger = new NullLogger();
            var calendar = new TradingCalendarService();
            var settingsStore = new JsonSettingsStore(logger, dir3.FullName);
            var historyStore = new JsonHistoryStore(logger, dir3.FullName);
            var desktop = new ControllableDesktop();
            var provider = new ControllableSwingQuoteProvider(clock) { ShouldFail = true };
            var agg = new QuoteAggregatorService([provider], clock, logger);

            var initial = DefaultPresets.CreateDefaultSettings();
            var sh = initial.Watchlist.First(i => i.Id == DefaultPresets.ShCompositeId);
            sh.AnchorPrice = 100m;
            sh.BuyThresholdPercent = -5m;
            initial.EnableSwingClosingReminder = true;
            initial.SwingClosingReminderTime = new TimeOnly(14, 40);
            initial.ReminderRules =
            [
                new ReminderRule
                {
                    Id = "offline-alarm-b3",
                    Name = "断网常规闹钟",
                    TriggerTime = new TimeOnly(14, 40),
                    CutoffTime = new TimeOnly(15, 0),
                    RepeatMode = RepeatMode.FundTradingDays,
                    Strength = ReminderStrength.Normal,
                    IsEnabled = true
                }
            ];
            await settingsStore.SaveAsync(initial);

            var regularAlerts = new List<ScheduledReminderEvent>();
            var swingAlerts = new List<SwingClosingAlertEvent>();
            using (var coordinator = new AppStateCoordinator(clock, agg, calendar, settingsStore, historyStore, desktop, desktop, logger))
            {
                coordinator.ReminderDue += ev => regularAlerts.Add(ev);
                coordinator.SwingClosingAlertTriggered += ev => swingAlerts.Add(ev);
                await coordinator.InitializeAsync();

                clock.UtcNow = new DateTimeOffset(2026, 12, 17, 14, 40, 0, TimeSpan.FromHours(8));
                await coordinator.HandleSystemResumeAsync(forceResetBackoff: true);

                // Offline regular alarm fired immediately; no swing alert without fresh quotes
                Assert.Single(regularAlerts);
                Assert.Empty(swingAlerts);

                // Network recovers AFTER 15:00 cutoff -> MUST NOT back-fire swing alert!
                clock.UtcNow = new DateTimeOffset(2026, 12, 17, 15, 1, 0, TimeSpan.FromHours(8));
                provider.ShouldFail = false;
                provider.NextPrice = 94m;
                await coordinator.RefreshQuotesAsync(forceResetBackoff: true);
                await coordinator.TriggerImmediateSchedulerCheckAsync();
                Assert.Empty(swingAlerts);
            }

            // Independent check: a fund with today's ALREADY confirmed official NAV still triggers offline on resume!
            var dir4 = Directory.CreateTempSubdirectory("mw-recheck-b4-");
            try
            {
                var clock4 = new FakeClock(new DateTimeOffset(2026, 12, 17, 14, 40, 0, TimeSpan.FromHours(8)));
                var settings4 = new JsonSettingsStore(logger, dir4.FullName);
                var history4 = new JsonHistoryStore(logger, dir4.FullName);
                var s4 = DefaultPresets.CreateDefaultSettings();
                s4.Watchlist.Clear();
                s4.ReminderRules.Clear();
                s4.EnableSwingClosingReminder = true;
                s4.SwingClosingReminderTime = new TimeOnly(14, 40);
                s4.ActiveFunds =
                [
                    new ActiveFundConfig
                    {
                        Id = "official-nav-today",
                        Name = "当日官方净值基",
                        FundCode = "000217",
                        LastConfirmedNav = 1.0800m,
                        LastConfirmedNavDate = new DateOnly(2026, 12, 17),
                        LastConfirmedChangePercent = 8.00m,
                        SellThresholdPercent = 5m,
                        IsEnabled = true
                    }
                ];
                await settings4.SaveAsync(s4);
                var offlineProv = new ControllableSwingQuoteProvider(clock4) { ShouldFail = true };
                var agg4 = new QuoteAggregatorService([offlineProv], clock4, logger);
                var hits4 = new List<SwingClosingAlertEvent>();
                using var coord4 = new AppStateCoordinator(clock4, agg4, calendar, settings4, history4, desktop, desktop, logger);
                coord4.SwingClosingAlertTriggered += ev => hits4.Add(ev);
                await coord4.InitializeAsync();
                await coord4.HandleSystemResumeAsync(forceResetBackoff: true);
                var hit = Assert.Single(Assert.Single(hits4).HitItems);
                Assert.Equal(SwingSignalState.SellZone, hit.Signal);
            }
            finally
            {
                dir4.Delete(recursive: true);
            }
        }
        finally
        {
            dir3.Delete(recursive: true);
        }
    }

    [Fact]
    public void QuoteFreshness_UsesUsMarketCalendarForLatestSession_AndRejectsFutureExchangeTimestamps()
    {
        var calendar = new TradingCalendarService();
        var aapl = FundSwingCalculator.CreateHoldingFromCode("AAPL", "Apple", 10m);
        var usFund = new ActiveFundConfig
        {
            Id = "us-fund",
            Name = "美股持仓基",
            PositionFactor = 1.0m,
            SellThresholdPercent = 5m,
            IsEnabled = true,
            Holdings = [aapl]
        };
        var usSettings = new AppSettings { ActiveFunds = [usFund] };

        // 1. Codex C: 2026-12-17 14:41 CST, AAPL quote from 2026-12-15 05:00 CST (Mon 12-14 close; Tue 12-15 & Wed 12-16 intervened!) -> MUST return 0 hits!
        var thu1441 = new DateTimeOffset(2026, 12, 17, 14, 41, 0, TimeSpan.FromHours(8));
        var staleUsQuotes = new Dictionary<InstrumentId, Quote>
        {
            [aapl.InstrumentId] = new Quote
            {
                InstrumentId = aapl.InstrumentId,
                Name = "Apple",
                LastPrice = 108m,
                ChangePercent = 8m,
                MarketStatus = MarketStatus.Closed,
                DelayStatus = DelayStatus.EndOfDay,
                QuoteTime = new DateTimeOffset(2026, 12, 15, 5, 0, 0, TimeSpan.FromHours(8)),
                ReceivedAt = thu1441
            }
        };
        Assert.Empty(FundSwingCalculator.EvaluateSwingClosingHits(usSettings, staleUsQuotes, new DateOnly(2026, 12, 17), thu1441, calendar));

        // 2. Latest completed US session close (2026-12-16 16:00 EST == 2026-12-17 05:00 CST) -> VALID!
        var freshUsQuotes = new Dictionary<InstrumentId, Quote>
        {
            [aapl.InstrumentId] = staleUsQuotes[aapl.InstrumentId] with
            {
                QuoteTime = new DateTimeOffset(2026, 12, 17, 5, 0, 0, TimeSpan.FromHours(8))
            }
        };
        Assert.Single(FundSwingCalculator.EvaluateSwingClosingHits(usSettings, freshUsQuotes, new DateOnly(2026, 12, 17), thu1441, calendar));

        // 3. Monday 2026-12-14 14:41 CST: Friday close (2026-12-12 05:00 CST == Fri 12-11 EST) is VALID; Thursday close (12-11 05:00 CST) is REJECTED!
        var mon1441 = new DateTimeOffset(2026, 12, 14, 14, 41, 0, TimeSpan.FromHours(8));
        var friCloseQuotes = new Dictionary<InstrumentId, Quote>
        {
            [aapl.InstrumentId] = staleUsQuotes[aapl.InstrumentId] with
            {
                QuoteTime = new DateTimeOffset(2026, 12, 12, 5, 0, 0, TimeSpan.FromHours(8)),
                ReceivedAt = mon1441
            }
        };
        Assert.Single(FundSwingCalculator.EvaluateSwingClosingHits(usSettings, friCloseQuotes, new DateOnly(2026, 12, 14), mon1441, calendar));

        var thuCloseOnMon = new Dictionary<InstrumentId, Quote>
        {
            [aapl.InstrumentId] = friCloseQuotes[aapl.InstrumentId] with
            {
                QuoteTime = new DateTimeOffset(2026, 12, 11, 5, 0, 0, TimeSpan.FromHours(8))
            }
        };
        Assert.Empty(FundSwingCalculator.EvaluateSwingClosingHits(usSettings, thuCloseOnMon, new DateOnly(2026, 12, 14), mon1441, calendar));

        // 4. Day after US Thanksgiving (2026-11-26 closed): Friday 2026-11-27 14:41 CST accepts Wed 11-25 close (11-26 05:00 CST)!
        var friAfterThanksgiving = new DateTimeOffset(2026, 11, 27, 14, 41, 0, TimeSpan.FromHours(8));
        var wedCloseQuotes = new Dictionary<InstrumentId, Quote>
        {
            [aapl.InstrumentId] = staleUsQuotes[aapl.InstrumentId] with
            {
                QuoteTime = new DateTimeOffset(2026, 11, 26, 5, 0, 0, TimeSpan.FromHours(8)),
                ReceivedAt = friAfterThanksgiving
            }
        };
        Assert.Single(FundSwingCalculator.EvaluateSwingClosingHits(usSettings, wedCloseQuotes, new DateOnly(2026, 11, 27), friAfterThanksgiving, calendar));

        // 5. Future A-share timestamp (tomorrow / +10 min) MUST be rejected; minor +1 min clock skew stays allowed
        var shQuoteTomorrow = MakeQuote(DefaultPresets.ShCompositeId, "上证指数", 106m, 6m, thu1441.AddDays(1)) with { ReceivedAt = thu1441 };
        var shQuotePlus10Min = MakeQuote(DefaultPresets.ShCompositeId, "上证指数", 106m, 6m, thu1441.AddMinutes(10)) with { ReceivedAt = thu1441 };
        var shQuotePlus1Min = MakeQuote(DefaultPresets.ShCompositeId, "上证指数", 106m, 6m, thu1441.AddMinutes(1)) with { ReceivedAt = thu1441 };

        Assert.False(FundSwingCalculator.IsQuoteFreshForSwingClosing(DefaultPresets.ShCompositeId, shQuoteTomorrow, thu1441, new DateOnly(2026, 12, 17), calendar));
        Assert.False(FundSwingCalculator.IsQuoteFreshForSwingClosing(DefaultPresets.ShCompositeId, shQuotePlus10Min, thu1441, new DateOnly(2026, 12, 17), calendar));
        Assert.True(FundSwingCalculator.IsQuoteFreshForSwingClosing(DefaultPresets.ShCompositeId, shQuotePlus1Min, thu1441, new DateOnly(2026, 12, 17), calendar));
    }

    [Fact]
    public Task SettingsViewModel_QuickImportAndRowSyncRace_BothOrdersProtectHoldings_AndDifferentFundsSyncIndependently() =>
        wpf.RunOnUiAsync(async () =>
        {
            var dir = Directory.CreateTempSubdirectory("mw-recheck-e-");
            try
            {
                var clock = new FakeClock(new DateTimeOffset(2026, 12, 17, 20, 0, 0, TimeSpan.FromHours(8)));
                var logger = new NullLogger();
                var calendar = new TradingCalendarService();
                var settingsStore = new JsonSettingsStore(logger, dir.FullName);
                var historyStore = new JsonHistoryStore(logger, dir.FullName);
                var desktop = new ControllableDesktop();
                var provider = new RecordingQuoteProvider(id => MakeQuote(id, id.Code, 100m, 0m, clock.UtcNow));
                var agg = new QuoteAggregatorService([provider], clock, logger);

                var initial = DefaultPresets.CreateDefaultSettings();
                var existing = FundSwingCalculator.CreatePenghuaCarbonNeutralityPreset();
                existing.HoldingsReportDate = "2026-03-31";
                initial.ActiveFunds.Add(existing);
                await settingsStore.SaveAsync(initial);

                var junProfile = new FundOfficialProfile(
                    "016530", "鹏华碳中和主题混合A", 2.6000m, new DateOnly(2026, 12, 16), -0.50m, 0.75m, "2026-06-30",
                    [FundSwingCalculator.CreateHoldingFromCode("600519", "旧六月重仓", 50m)], IsEtfFeeder: false);
                var sepProfile = new FundOfficialProfile(
                    "016530", "鹏华碳中和主题混合A", 2.8000m, new DateOnly(2026, 12, 17), 1.25m, 0.95m, "2026-09-30",
                    [FundSwingCalculator.CreateHoldingFromCode("301550", "新九月重仓", 60m)], IsEtfFeeder: false);
                var goldProfile = new FundOfficialProfile(
                    "000217", "华安黄金ETF联接C", 2.6159m, new DateOnly(2026, 12, 17), 0.35m, 0.9253m, "2026-09-30",
                    [FundSwingCalculator.CreateHoldingFromCode("518880", "黄金ETF华安", 92.53m)], IsEtfFeeder: true);

                var callIndex = 0;
                var gate1Started = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                var gate1 = new TaskCompletionSource<FundOfficialProfile>(TaskCreationOptions.RunContinuationsAsynchronously);
                var gate3Started = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                var gate3 = new TaskCompletionSource<FundOfficialProfile>(TaskCreationOptions.RunContinuationsAsynchronously);

                var fundSvc = new ScriptedFundDataService(code =>
                {
                    if (code == "000217")
                        return Task.FromResult(goldProfile);

                    var idx = Interlocked.Increment(ref callIndex);
                    return idx switch
                    {
                        1 => SignalAndWait(gate1Started, gate1),
                        2 => Task.FromResult(sepProfile),
                        3 => SignalAndWait(gate3Started, gate3),
                        _ => Task.FromResult(sepProfile)
                    };
                });

                static Task<FundOfficialProfile> SignalAndWait(TaskCompletionSource<bool> started, TaskCompletionSource<FundOfficialProfile> gate)
                {
                    started.TrySetResult(true);
                    return gate.Task;
                }

                using var coordinator = new AppStateCoordinator(clock, agg, calendar, settingsStore, historyStore, desktop, desktop, logger, fundSvc);
                await coordinator.InitializeAsync();

                var vm = new SettingsViewModel(coordinator, new ThemeManager(), desktop);
                var row = Assert.Single(vm.ActiveFunds);

                // Order 1: Quick import starts first (suspended with old June data); Row Sync starts second and finishes first with Sep data
                vm.QuickImportFundCode = "016530";
                var importTask1 = vm.ImportFundByCodeCommand.ExecuteAsync(null);
                await gate1Started.Task;

                await vm.SyncActiveFundOfficialCommand.ExecuteAsync(row);
                Assert.Equal("2026-09-30", row.HoldingsReportDate);
                Assert.Equal("0.95", row.PositionFactorText);
                Assert.Equal("301550", Assert.Single(row.Holdings).Code);

                // Late old import returns -> MUST be discarded! Holdings, quarter, ratio & NAV stay Sep / 0.95 / 2.8000!
                gate1.SetResult(junProfile);
                await importTask1;
                Assert.Equal("2026-09-30", row.HoldingsReportDate);
                Assert.Equal("0.95", row.PositionFactorText);
                Assert.Equal("301550", Assert.Single(row.Holdings).Code);
                Assert.Equal(2.8000m, decimal.Parse(row.LastConfirmedNavText, System.Globalization.CultureInfo.InvariantCulture));

                // Order 2 (Reverse): Row Sync starts first (suspended with old June data); Quick Import starts second & returns first;
                // AND a different fund 000217 imports independently in parallel!
                row.HoldingsReportDate = "2026-03-31";
                var rowSyncTask = vm.SyncActiveFundOfficialCommand.ExecuteAsync(row);
                await gate3Started.Task;

                vm.QuickImportFundCode = "016530";
                await vm.ImportFundByCodeCommand.ExecuteAsync(null);
                vm.QuickImportFundCode = "000217";
                await vm.ImportFundByCodeCommand.ExecuteAsync(null);

                gate3.SetResult(junProfile);
                await rowSyncTask;

                Assert.Equal(2, vm.ActiveFunds.Count);
                Assert.Equal("2026-09-30", row.HoldingsReportDate);
                Assert.Equal("0.95", row.PositionFactorText);
                Assert.Equal("301550", Assert.Single(row.Holdings).Code);
                Assert.Contains(vm.ActiveFunds, f => f.FundCode == "000217" && f.Holdings.Any(h => h.Code == "518880"));
            }
            finally
            {
                dir.Delete(recursive: true);
            }
        });

    [Fact]
    public Task PresetFunds_UseUniqueRowIds_HealLegacyDuplicateIds_AndRejectExtremeDatesInSettingsUi() =>
        wpf.RunOnUiAsync(async () =>
        {
            // 1. Preset factory produces distinct IDs every time (covering both MainViewModel and SettingsViewModel)
            var p1 = FundSwingCalculator.CreateHuaAnGoldEtfFeederCPreset();
            var p2 = FundSwingCalculator.CreateHuaAnGoldEtfFeederCPreset();
            var c1 = FundSwingCalculator.CreatePenghuaCarbonNeutralityPreset();
            var c2 = FundSwingCalculator.CreatePenghuaCarbonNeutralityPreset();
            Assert.NotEqual(p1.Id, p2.Id);
            Assert.NotEqual(c1.Id, c2.Id);

            var dir = Directory.CreateTempSubdirectory("mw-recheck-f-");
            try
            {
                var clock = new FakeClock(new DateTimeOffset(2026, 12, 17, 14, 0, 0, TimeSpan.FromHours(8)));
                var logger = new NullLogger();
                var calendar = new TradingCalendarService();
                var settingsStore = new JsonSettingsStore(logger, dir.FullName);
                var historyStore = new JsonHistoryStore(logger, dir.FullName);
                var desktop = new ControllableDesktop();
                var provider = new RecordingQuoteProvider(id => MakeQuote(id, id.Code, 100m, 0m, clock.UtcNow));
                var agg = new QuoteAggregatorService([provider], clock, logger);

                // Write legacy config with colliding duplicate IDs ("huaan-gold-c") for two different funds!
                var legacy = DefaultPresets.CreateDefaultSettings();
                var dup1 = FundSwingCalculator.CreatePenghuaCarbonNeutralityPreset();
                dup1.Id = "huaan-gold-c";
                var dup2 = FundSwingCalculator.CreateHuaAnGoldEtfFeederCPreset();
                dup2.Id = "huaan-gold-c";
                legacy.ActiveFunds = [dup1, dup2];
                var legacyOpts = new System.Text.Json.JsonSerializerOptions
                {
                    PropertyNamingPolicy = System.Text.Json.JsonNamingPolicy.CamelCase,
                    Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter() }
                };
                await File.WriteAllTextAsync(settingsStore.SettingsFilePath,
                    System.Text.Json.JsonSerializer.Serialize(legacy, legacyOpts));

                var fundSvc = new ScriptedFundDataService(code => Task.FromResult(new FundOfficialProfile(
                    code, code == "016530" ? "鹏华碳中和主题混合A" : "华安黄金ETF联接C",
                    2.1000m, new DateOnly(2026, 12, 17), 0.50m, 0.92m, "2026-09-30",
                    [FundSwingCalculator.CreateHoldingFromCode("518880", "黄金ETF华安", 92m)],
                    IsEtfFeeder: code == "000217")));

                using var coordinator = new AppStateCoordinator(clock, agg, calendar, settingsStore, historyStore, desktop, desktop, logger, fundSvc);
                await coordinator.InitializeAsync();

                // Duplicate IDs MUST have been healed on load so both rows have distinct IDs
                Assert.Equal(2, coordinator.Settings.ActiveFunds.Count);
                Assert.NotEqual(coordinator.Settings.ActiveFunds[0].Id, coordinator.Settings.ActiveFunds[1].Id);

                // Verify sync-by-ID targets ONLY the specified row
                var targetId = coordinator.Settings.ActiveFunds[1].Id;
                var untouchedId = coordinator.Settings.ActiveFunds[0].Id;
                await coordinator.SyncActiveFundFullAsync(targetId);
                Assert.Equal(2.1000m, coordinator.Settings.ActiveFunds.Single(f => f.Id == targetId).LastConfirmedNav);
                Assert.Null(coordinator.Settings.ActiveFunds.Single(f => f.Id == untouchedId).LastConfirmedNav);

                // Settings UI: edit code of 000217 row -> 016530, re-add 000217 preset, save, reopen, save again -> NO duplicate-key crash!
                var vm1 = new SettingsViewModel(coordinator, new ThemeManager(), desktop);
                var closes1 = 0;
                vm1.CloseRequested += () => closes1++;
                vm1.ActiveFunds.RemoveAt(0); // leave 000217
                vm1.ActiveFunds[0].FundCode = "016530";
                await vm1.SyncActiveFundOfficialCommand.ExecuteAsync(vm1.ActiveFunds[0]);
                vm1.AddHuaAnGoldSampleFundCommand.Execute(null);
                Assert.Equal(2, vm1.ActiveFunds.Count);
                Assert.NotEqual(vm1.ActiveFunds[0].Id, vm1.ActiveFunds[1].Id);

                // Also verify Settings UI rejects extreme date 9999-12-31 without crashing (item D UI validation)
                vm1.ActiveFunds[0].LastAddDateText = "9999-12-31";
                Assert.Contains("1990~2100", vm1.ActiveFunds[0].FeePreviewText);
                await vm1.SaveCommand.ExecuteAsync(null);
                Assert.Equal(0, closes1);
                Assert.Contains("1990-01-01", vm1.StatusMessage);

                vm1.ActiveFunds[0].LastAddDateText = "2026-12-01";
                await vm1.SaveCommand.ExecuteAsync(null);
                Assert.Equal(1, closes1);

                // Reopen Settings and save a second time -> must NOT throw duplicate-key ToDictionary exception!
                var vm2 = new SettingsViewModel(coordinator, new ThemeManager(), desktop);
                var closes2 = 0;
                vm2.CloseRequested += () => closes2++;
                await vm2.SaveCommand.ExecuteAsync(null);
                Assert.Equal(1, closes2);
            }
            finally
            {
                dir.Delete(recursive: true);
            }
        });

    [Fact]
    public Task SettingsViewModel_SavePreservesLaterSameDayOfficialNavCorrection_RespectsManualEdit_AndIgnoresHoldingsOnlySync() =>
        wpf.RunOnUiAsync(async () =>
        {
            var dir = Directory.CreateTempSubdirectory("mw-recheck-g-");
            try
            {
                var clock = new FakeClock(new DateTimeOffset(2026, 12, 17, 20, 0, 0, TimeSpan.FromHours(8)));
                var logger = new NullLogger();
                var calendar = new TradingCalendarService();
                var settingsStore = new JsonSettingsStore(logger, dir.FullName);
                var historyStore = new JsonHistoryStore(logger, dir.FullName);
                var desktop = new ControllableDesktop();
                var provider = new RecordingQuoteProvider(id => MakeQuote(id, id.Code, 100m, 0m, clock.UtcNow));
                var agg = new QuoteAggregatorService([provider], clock, logger);

                var initial = DefaultPresets.CreateDefaultSettings();
                var gold = FundSwingCalculator.CreateHuaAnGoldEtfFeederCPreset();
                gold.LastConfirmedNav = 2.6000m;
                gold.LastConfirmedNavDate = new DateOnly(2026, 12, 16);
                gold.LastConfirmedChangePercent = -0.30m;
                initial.ActiveFunds.Add(gold);
                await settingsStore.SaveAsync(initial);

                var nextNav = 2.8000m;
                var nextPct = 0.50m;
                var nextNavDate = new DateOnly(2026, 12, 17);
                var fundSvc = new FakeFundDataService
                {
                    ProfileFactory = _ => new FundOfficialProfile(
                        "000217", "华安黄金ETF联接C", nextNav, nextNavDate, nextPct, 0.9253m, "2026-09-30",
                        [FundSwingCalculator.CreateHoldingFromCode("518880", "黄金ETF华安", 92.53m)], IsEtfFeeder: true),
                    NavFactory = _ => new FundOfficialNavInfo("000217", "华安黄金ETF联接C", nextNav, nextNavDate, nextPct)
                };

                using var coordinator = new AppStateCoordinator(clock, agg, calendar, settingsStore, historyStore, desktop, desktop, logger, fundSvc);
                await coordinator.InitializeAsync();

                // 1. Open Settings and sync today's NAV 2.8000 (+0.50%) at 20:00
                var vm = new SettingsViewModel(coordinator, new ThemeManager(), desktop);
                var row = Assert.Single(vm.ActiveFunds);
                await vm.SyncActiveFundOfficialCommand.ExecuteAsync(row);
                Assert.Equal(2.8000m, decimal.Parse(row.LastConfirmedNavText, System.Globalization.CultureInfo.InvariantCulture));

                // 2. One minute later (20:01), background official sync writes same-day correction 2.8050 (+0.68%)
                clock.Advance(TimeSpan.FromMinutes(1));
                nextNav = 2.8050m;
                nextPct = 0.68m;
                Assert.Equal(1, await coordinator.SyncActiveFundsOfficialNavAsync(force: true));
                Assert.Equal(2.8050m, coordinator.Settings.ActiveFunds[0].LastConfirmedNav);

                // 3. User saves Settings without manually editing NAV -> MUST preserve 2.8050 (+0.68%), NOT revert to 2.8000!
                await vm.SaveCommand.ExecuteAsync(null);
                var savedAfterCorrection = (await settingsStore.LoadAsync()).Settings.ActiveFunds[0];
                Assert.Equal(2.8050m, savedAfterCorrection.LastConfirmedNav);
                Assert.Equal(0.68m, savedAfterCorrection.LastConfirmedChangePercent);
                Assert.Equal(new DateOnly(2026, 12, 17), savedAfterCorrection.LastConfirmedNavDate);

                // 4. Holdings-only background full sync (same/older NAV -> NavUpdateSequence unchanged) MUST NOT override newer Settings sync!
                var vm2 = new SettingsViewModel(coordinator, new ThemeManager(), desktop);
                clock.Advance(TimeSpan.FromMinutes(1));
                nextNav = 2.8100m;
                nextPct = 0.86m;
                await vm2.SyncActiveFundOfficialCommand.ExecuteAsync(vm2.ActiveFunds[0]); // Settings gets 2.8100

                clock.Advance(TimeSpan.FromMinutes(1));
                nextNavDate = new DateOnly(2026, 12, 16); // stale NAV in background full sync, only updates holdings/LastSyncedAt
                nextNav = 2.6000m;
                await coordinator.SyncActiveFundFullAsync(coordinator.Settings.ActiveFunds[0].Id);
                await vm2.SaveCommand.ExecuteAsync(null);
                Assert.Equal(2.8100m, coordinator.Settings.ActiveFunds[0].LastConfirmedNav);
                Assert.Equal(new DateOnly(2026, 12, 17), coordinator.Settings.ActiveFunds[0].LastConfirmedNavDate);

                // 5. Explicit user manual NAV edit in Settings MUST be respected even if background later updated same-day NAV
                var vm3 = new SettingsViewModel(coordinator, new ThemeManager(), desktop);
                clock.Advance(TimeSpan.FromMinutes(1));
                nextNavDate = new DateOnly(2026, 12, 17);
                nextNav = 2.8200m;
                nextPct = 1.22m;
                await coordinator.SyncActiveFundsOfficialNavAsync(force: true);

                vm3.ActiveFunds[0].LastConfirmedNavText = "2.9123";
                await vm3.SaveCommand.ExecuteAsync(null);
                Assert.Equal(2.9123m, coordinator.Settings.ActiveFunds[0].LastConfirmedNav);
            }
            finally
            {
                dir.Delete(recursive: true);
            }
        });

    [Fact]
    public Task CrossMarketHoliday_A1_MainMiniAndAlertAgree_AndAllMarketsClosedWeekendReviewWorks() =>
        wpf.RunOnUiAsync(async () =>
        {
            var hk = FundSwingCalculator.CreateHoldingFromCode("00700", "腾讯控股", 9m);
            var cn = FundSwingCalculator.CreateHoldingFromCode("600000", "浦发银行", 1m);

            // 1. 2026-12-25 14:41 CST: HK Christmas holiday (12-24 12:10 +8%), CN open (12-25 14:41 -8%)
            //    MainWindow, MiniWindow, and SwingClosingAlert MUST all agree on BuyZone (-8.00%), marking HK as closed reference!
            var dir1 = Directory.CreateTempSubdirectory("mw-r3-a1-hkhol-");
            try
            {
                var dec25 = new DateTimeOffset(2026, 12, 25, 14, 41, 0, TimeSpan.FromHours(8));
                var dec24Close = new DateTimeOffset(2026, 12, 24, 12, 10, 0, TimeSpan.FromHours(8));
                var clock = new FakeClock(dec25);
                var logger = new NullLogger();
                var calendar = new TradingCalendarService();
                var store = new JsonSettingsStore(logger, dir1.FullName);
                var history = new JsonHistoryStore(logger, dir1.FullName);
                var desktop = new ControllableDesktop();

                var ahFund = new ActiveFundConfig { Name = "A+H", Holdings = [hk, cn], PositionFactor = 1m, SellThresholdPercent = 5m, BuyThresholdPercent = -5m };
                await store.SaveAsync(new AppSettings { ActiveFunds = [ahFund] });

                using var hc = new HttpClient(new StubHttpMessageHandler(_ =>
                    new HttpResponseMessage(System.Net.HttpStatusCode.OK)
                    {
                        Content = new StringContent(System.Text.Json.JsonSerializer.Serialize(new
                        {
                            data = new
                            {
                                diff = new object[]
                                {
                                    new { f13 = 116, f12 = "00700", f2 = 108m, f3 = 8m, f124 = dec24Close.ToUnixTimeSeconds() },
                                    new { f13 = 1, f12 = "600000", f2 = 92m, f3 = -8m, f124 = clock.UtcNow.ToUnixTimeSeconds() }
                                }
                            }
                        }))
                    }));
                var agg = new QuoteAggregatorService([new EastmoneyQuoteProvider(hc, clock, calendar)], clock, logger);
                using var app = new AppStateCoordinator(clock, agg, calendar, store, history, desktop, desktop, logger);
                await app.InitializeAsync();

                var events = new List<SwingClosingAlertEvent>();
                app.SwingClosingAlertTriggered += events.Add;
                var main = new MainViewModel(app, clock, new ThemeManager(), new StubUpdateService());
                var mini = new MiniWindowViewModel(app, clock, new ThemeManager());

                await app.HandleSystemResumeAsync();
                await wpf.DrainUiQueueAsync();

                var mainItem = Assert.Single(main.ActiveFundItems);
                var miniItem = Assert.Single(mini.ActiveFundItems);
                Assert.Equal(SwingSignalState.BuyZone, mainItem.LatestResult!.Swing.Signal);
                Assert.Equal(SwingSignalState.BuyZone, miniItem.LatestResult!.Swing.Signal);
                Assert.Equal("买 -8.00%", mainItem.AnchorBadgeText);
                Assert.Equal("买 -8.00%", miniItem.AnchorBadgeText);
                Assert.Equal(1.00m, mainItem.LatestResult.CoveredWeightPercent);
                Assert.Equal("休市参考", mainItem.Holdings[0].StatusText);
                Assert.Equal("计入", mainItem.Holdings[1].StatusText);

                var hit = Assert.Single(events.SelectMany(e => e.HitItems));
                Assert.Equal(SwingSignalState.BuyZone, hit.Signal);
                Assert.Equal(-8.00m, hit.CumulativePercent);
            }
            finally
            {
                dir1.Delete(recursive: true);
            }

            // 2. Contrast: Saturday 2026-12-26 14:41 CST (ALL markets closed) -> UI weekend review shows both prior closes, 0 closing alerts!
            var sat26 = new DateTimeOffset(2026, 12, 26, 14, 41, 0, TimeSpan.FromHours(8));
            var cal = new TradingCalendarService();
            var weekendFund = new ActiveFundConfig { Name = "A+H", Holdings = [hk, cn], PositionFactor = 1m, SellThresholdPercent = 5m, BuyThresholdPercent = -5m };
            var weekendQuotes = new Dictionary<InstrumentId, Quote>
            {
                [hk.InstrumentId] = MakeQuote(hk.InstrumentId, hk.Name, 108m, 8m, new DateTimeOffset(2026, 12, 24, 12, 10, 0, TimeSpan.FromHours(8))) with { ReceivedAt = sat26, MarketStatus = MarketStatus.Closed },
                [cn.InstrumentId] = MakeQuote(cn.InstrumentId, cn.Name, 92m, -8m, new DateTimeOffset(2026, 12, 25, 15, 0, 0, TimeSpan.FromHours(8))) with { ReceivedAt = sat26, MarketStatus = MarketStatus.Closed }
            };
            var weekendEst = FundSwingCalculator.CalculateActiveFundEstimate(weekendFund, weekendQuotes, new DateOnly(2026, 12, 26), sat26, cal, forClosingAlert: false);
            Assert.Equal(2, weekendEst.PricedHoldingsCount);
            Assert.Equal(6.40m, weekendEst.EstimatedChangePercent);
            Assert.Empty(FundSwingCalculator.EvaluateSwingClosingHits(new AppSettings { ActiveFunds = [weekendFund] }, weekendQuotes, new DateOnly(2026, 12, 26), sat26, cal));

            // 3. Contrast: CN Labor Day holiday 2026-05-04 14:41 CST (CN closed, HK open) -> CN 04-30 excluded, HK 05-04 used consistently!
            var may04 = new DateTimeOffset(2026, 5, 4, 14, 41, 0, TimeSpan.FromHours(8));
            var mayQuotes = new Dictionary<InstrumentId, Quote>
            {
                [hk.InstrumentId] = MakeQuote(hk.InstrumentId, hk.Name, 92m, -8m, may04),
                [cn.InstrumentId] = MakeQuote(cn.InstrumentId, cn.Name, 108m, 8m, new DateTimeOffset(2026, 4, 30, 15, 0, 0, TimeSpan.FromHours(8))) with { ReceivedAt = may04, MarketStatus = MarketStatus.Closed }
            };
            var mayUiEst = FundSwingCalculator.CalculateActiveFundEstimate(weekendFund, mayQuotes, new DateOnly(2026, 5, 4), may04, cal, forClosingAlert: false);
            var mayAlertHits = FundSwingCalculator.EvaluateSwingClosingHits(new AppSettings { ActiveFunds = [weekendFund] }, mayQuotes, new DateOnly(2026, 5, 4), may04, cal);
            Assert.Equal(1, mayUiEst.PricedHoldingsCount);
            Assert.Equal(-8.00m, mayUiEst.EstimatedChangePercent);
            Assert.Equal(SwingSignalState.BuyZone, mayUiEst.Swing.Signal);
            Assert.Equal(SwingSignalState.BuyZone, Assert.Single(mayAlertHits).Signal);
        });

    [Fact]
    public async Task ResumeWithConfirmedFundAndWatchlist_B_ReportsBothOnce_MergesPopup_NoDupOnRestartOrAfterCutoff()
    {
        var dir = Directory.CreateTempSubdirectory("mw-r3-b-");
        try
        {
            var now = new DateTimeOffset(2026, 12, 17, 14, 40, 0, TimeSpan.FromHours(8));
            var today = new DateOnly(2026, 12, 17);
            var clock = new FakeClock(now);
            var logger = new NullLogger();
            var calendar = new TradingCalendarService();
            var store = new JsonSettingsStore(logger, dir.FullName);
            var history = new JsonHistoryStore(logger, dir.FullName);
            var desktop = new ControllableDesktop();

            var sh = DefaultPresets.CreateDefaultSettings().Watchlist.Single(x => x.Id == DefaultPresets.ShCompositeId);
            sh.AnchorPrice = 100m;
            sh.BuyThresholdPercent = -5m;
            sh.SellThresholdPercent = 5m;
            var official = new ActiveFundConfig
            {
                Name = "confirmed fund",
                LastConfirmedNavDate = today,
                LastConfirmedNav = 1.08m,
                LastConfirmedChangePercent = 8m,
                SellThresholdPercent = 5m
            };
            await store.SaveAsync(new AppSettings { Watchlist = [sh], ActiveFunds = [official] });

            using var hc = new HttpClient(new StubHttpMessageHandler(_ =>
                new HttpResponseMessage(System.Net.HttpStatusCode.OK)
                {
                    Content = new StringContent(System.Text.Json.JsonSerializer.Serialize(new
                    {
                        data = new { diff = new[] { new { f13 = 1, f12 = "000001", f2 = 94m, f3 = -6m, f124 = clock.UtcNow.ToUnixTimeSeconds() } } }
                    }))
                }));
            var agg = new QuoteAggregatorService([new EastmoneyQuoteProvider(hc, clock, calendar)], clock, logger);

            var events = new List<SwingClosingAlertEvent>();
            using (var app = new AppStateCoordinator(clock, agg, calendar, store, history, desktop, desktop, logger))
            {
                await app.InitializeAsync();
                app.SwingClosingAlertTriggered += events.Add;

                // Pre-resume at 14:38 caches sh = 94
                clock.UtcNow = now.AddMinutes(-2);
                await app.HandleSystemResumeAsync();
                Assert.Empty(events);

                // Resume at 14:40 -> confirmed fund fires offline first, then post-resume refresh delivers sh = 94!
                clock.UtcNow = now;
                await app.HandleSystemResumeAsync();
                await app.TriggerImmediateSchedulerCheckAsync();

                var hits = events.SelectMany(e => e.HitItems).ToList();
                Assert.Equal(2, hits.Count);
                Assert.Single(hits, h => h.IsActiveFund && h.Signal == SwingSignalState.SellZone);
                Assert.Single(hits, h => !h.IsActiveFund && h.Signal == SwingSignalState.BuyZone);

                // Verify ReminderPopupViewModel merges follow-up hits into the same popup cleanly without duplicating
                var popupVm = new ReminderPopupViewModel(events[0], clock, app, new ThemeManager());
                foreach (var ev in events.Skip(1))
                    popupVm.MergeSwingClosingHits(ev.HitItems);
                popupVm.MergeSwingClosingHits(events[0].HitItems); // duplicate merge ignored
                Assert.Equal(2, popupVm.SwingHitRows.Count);
                Assert.Equal("有 2 项标的触及波段阈值", popupVm.Title);
            }

            // Restart at 14:42 -> neither confirmed fund nor sh re-fires!
            clock.UtcNow = now.AddMinutes(2);
            using var restarted = new AppStateCoordinator(clock, agg, calendar, store, history, desktop, desktop, logger);
            var afterRestart = new List<SwingClosingAlertEvent>();
            restarted.SwingClosingAlertTriggered += afterRestart.Add;
            await restarted.InitializeAsync();
            await restarted.HandleSystemResumeAsync();
            Assert.Empty(afterRestart);
        }
        finally
        {
            dir.Delete(recursive: true);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task BatchNavSyncSlowSecondFund_G_DoesNotOverwriteNewerSettingsSyncOfFirstFund(bool confirmsExistingValue) =>
        wpf.RunOnUiAsync(async () =>
        {
            var dir = Directory.CreateTempSubdirectory("mw-r3-g-");
            try
            {
                var t0 = new DateTimeOffset(2026, 12, 17, 20, 0, 0, TimeSpan.FromHours(8));
                var today = new DateOnly(2026, 12, 17);
                var clock = new FakeClock(t0);
                var logger = new NullLogger();
                var calendar = new TradingCalendarService();
                var store = new JsonSettingsStore(logger, dir.FullName);
                var history = new JsonHistoryStore(logger, dir.FullName);
                var desktop = new ControllableDesktop();
                var emptyAgg = new QuoteAggregatorService([], clock, logger);

                var gold = FundSwingCalculator.CreateHuaAnGoldEtfFeederCPreset();
                gold.LastConfirmedNav = confirmsExistingValue ? 2.805m : 2.6m;
                gold.LastConfirmedNavDate = confirmsExistingValue ? today : today.AddDays(-1);
                gold.LastConfirmedChangePercent = confirmsExistingValue ? 0.68m : null;
                var second = FundSwingCalculator.CreatePenghuaCarbonNeutralityPreset();
                await store.SaveAsync(new AppSettings { ActiveFunds = [gold, second] });

                var secondStarted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                var secondGate = new TaskCompletionSource<FundOfficialNavInfo?>(TaskCreationOptions.RunContinuationsAsynchronously);
                var deferredSvc = new DeferredBatchNavService(secondStarted, secondGate);

                using var app = new AppStateCoordinator(clock, emptyAgg, calendar, store, history, desktop, desktop, logger, deferredSvc);
                await app.InitializeAsync();

                var vm = new SettingsViewModel(app, new ThemeManager(), desktop);
                // 20:00:00 batch fetches gold (2.8000 / +0.50%), then stalls on second fund
                var bgTask = app.SyncActiveFundsOfficialNavAsync(force: true);
                await secondStarted.Task.WaitAsync(TimeSpan.FromSeconds(3));

                // 20:00:03 Settings individually syncs gold -> gets newer same-day correction 2.8050 / +0.68%
                clock.UtcNow = t0.AddSeconds(3);
                await vm.SyncActiveFundOfficialCommand.ExecuteAsync(vm.ActiveFunds[0]);
                Assert.Equal(2.805m, decimal.Parse(vm.ActiveFunds[0].LastConfirmedNavText, System.Globalization.CultureInfo.InvariantCulture));

                // 20:00:08 second fund finishes -> batch commits gold's older t0 observation; Settings then saves -> MUST keep 2.8050 / +0.68%!
                clock.UtcNow = t0.AddSeconds(8);
                secondGate.SetResult(null);
                await bgTask;
                await vm.SaveCommand.ExecuteAsync(null);

                var saved = (await store.LoadAsync()).Settings.ActiveFunds.First();
                Assert.Equal(2.805m, saved.LastConfirmedNav);
                Assert.Equal(0.68m, saved.LastConfirmedChangePercent);
            }
            finally
            {
                dir.Delete(recursive: true);
            }
        });

    [Theory]
    [InlineData("1e-27")]
    [InlineData("1,08")]
    [InlineData("1,,234")]
    public Task InvalidAnchor_D2_RejectedBeforeSave_LeavesDiskClean_AndStartupNeverOverflows(string invalidAnchor) =>
        wpf.RunOnUiAsync(async () =>
        {
            var dir = Directory.CreateTempSubdirectory("mw-r3-d2-");
            try
            {
                var clock = new FakeClock(new DateTimeOffset(2026, 12, 17, 14, 40, 0, TimeSpan.FromHours(8)));
                var logger = new NullLogger();
                var calendar = new TradingCalendarService();
                var store = new JsonSettingsStore(logger, dir.FullName);
                var history = new JsonHistoryStore(logger, dir.FullName);
                var desktop = new ControllableDesktop();
                var emptyAgg = new QuoteAggregatorService([], clock, logger);

                var gold = FundSwingCalculator.CreateHuaAnGoldEtfFeederCPreset();
                gold.LastConfirmedNav = 2.6m;
                gold.LastConfirmedNavDate = new DateOnly(2026, 12, 16);
                await store.SaveAsync(new AppSettings { ActiveFunds = [gold] });

                using (var app = new AppStateCoordinator(clock, emptyAgg, calendar, store, history, desktop, desktop, logger))
                {
                    await app.InitializeAsync();
                    var main = new MainViewModel(app, clock, new ThemeManager(), new StubUpdateService());
                    var vm = new SettingsViewModel(app, new ThemeManager(), desktop);
                    var closes = 0;
                    vm.CloseRequested += () => closes++;

                    vm.ActiveFunds[0].AnchorNavText = invalidAnchor;
                    await vm.SaveCommand.ExecuteAsync(null);

                    Assert.Equal(0, closes);
                    Assert.Contains("格式无效", vm.StatusMessage);
                    Assert.Null(app.Settings.ActiveFunds[0].AnchorNav);
                }

                // Reload on restart: WasCorrupted == false, AnchorNav != 1e-27, MainViewModel constructs with zero OverflowException!
                using (var restarted = new AppStateCoordinator(clock, emptyAgg, calendar, store, history, desktop, desktop, logger))
                {
                    await restarted.InitializeAsync();
                    Assert.False(restarted.InitialLoadResult!.WasCorrupted);
                    Assert.Null(restarted.Settings.ActiveFunds[0].AnchorNav);
                    var main2 = new MainViewModel(restarted, clock, new ThemeManager(), new StubUpdateService());
                    Assert.Single(main2.ActiveFundItems);
                }
            }
            finally
            {
                dir.Delete(recursive: true);
            }
        });

    [Fact]
    public Task StaleHoldingsWithAnchor_A2_ShowsHistoricalNavWithoutLightingBuyOrSellHighlight() =>
        wpf.RunOnUiAsync(async () =>
        {
            var dir = Directory.CreateTempSubdirectory("mw-r3-a2-");
            try
            {
                var now = new DateTimeOffset(2026, 12, 17, 14, 40, 0, TimeSpan.FromHours(8));
                var today = new DateOnly(2026, 12, 17);
                var clock = new FakeClock(now);
                var logger = new NullLogger();
                var calendar = new TradingCalendarService();
                var store = new JsonSettingsStore(logger, dir.FullName);
                var history = new JsonHistoryStore(logger, dir.FullName);
                var desktop = new ControllableDesktop();

                var single = new ActiveFundConfig
                {
                    Name = "锚点",
                    AnchorNav = 1m,
                    LastConfirmedNav = 1.08m,
                    LastConfirmedNavDate = today.AddDays(-1),
                    SellThresholdPercent = 5m,
                    BuyThresholdPercent = -5m,
                    Holdings = [FundSwingCalculator.CreateHoldingFromCode("600519", "单持仓", 90m)],
                    PositionFactor = 1m
                };
                await store.SaveAsync(new AppSettings { ActiveFunds = [single] });

                using var hc = new HttpClient(new StubHttpMessageHandler(_ =>
                    new HttpResponseMessage(System.Net.HttpStatusCode.OK)
                    {
                        Content = new StringContent(System.Text.Json.JsonSerializer.Serialize(new
                        {
                            data = new { diff = new[] { new { f13 = 1, f12 = "600519", f2 = 92m, f3 = -8m, f124 = clock.UtcNow.AddHours(-4).ToUnixTimeSeconds() } } }
                        }))
                    }));
                var agg = new QuoteAggregatorService([new EastmoneyQuoteProvider(hc, clock, calendar)], clock, logger);
                using var app = new AppStateCoordinator(clock, agg, calendar, store, history, desktop, desktop, logger);
                await app.InitializeAsync();

                var events = new List<SwingClosingAlertEvent>();
                app.SwingClosingAlertTriggered += events.Add;
                var main = new MainViewModel(app, clock, new ThemeManager(), new StubUpdateService());

                await app.HandleSystemResumeAsync();
                await wpf.DrainUiQueueAsync();

                var row = Assert.Single(main.ActiveFundItems);
                Assert.Contains("有效实时行情不足", row.CoverageSummaryText);
                Assert.Contains("1.0800", row.EstimatedNavText); // historical NAV preserved for display
                Assert.Equal("", row.AnchorBadgeText);
                Assert.False(row.IsSwingSellHit);
                Assert.False(row.IsSwingBuyHit);
                Assert.Empty(events);
            }
            finally
            {
                dir.Delete(recursive: true);
            }
        });

    [Fact]
    public Task QuickImportDeletedOrReAddedRow_E1_StaleResponseDiscardedWithoutResurrectingOrOverwriting() =>
        wpf.RunOnUiAsync(async () =>
        {
            var dir = Directory.CreateTempSubdirectory("mw-r3-e1-");
            try
            {
                var now = new DateTimeOffset(2026, 12, 17, 20, 0, 0, TimeSpan.FromHours(8));
                var today = new DateOnly(2026, 12, 17);
                var clock = new FakeClock(now);
                var logger = new NullLogger();
                var calendar = new TradingCalendarService();
                var store = new JsonSettingsStore(logger, dir.FullName);
                var history = new JsonHistoryStore(logger, dir.FullName);
                var desktop = new ControllableDesktop();
                var emptyAgg = new QuoteAggregatorService([], clock, logger);

                var gold = FundSwingCalculator.CreateHuaAnGoldEtfFeederCPreset();
                await store.SaveAsync(new AppSettings { ActiveFunds = [gold] });

                var gated1 = new GatedFundDataService();
                using (var app = new AppStateCoordinator(clock, emptyAgg, calendar, store, history, desktop, desktop, logger, gated1))
                {
                    await app.InitializeAsync();
                    var vm = new SettingsViewModel(app, new ThemeManager(), desktop);
                    vm.QuickImportFundCode = gold.FundCode;
                    var importTask = vm.ImportFundByCodeCommand.ExecuteAsync(null);
                    await gated1.ProfileCallStarted.Task;

                    // Delete the row before stale import returns -> must NOT re-add it!
                    vm.RemoveActiveFundCommand.Execute(Assert.Single(vm.ActiveFunds));
                    Assert.Empty(vm.ActiveFunds);

                    gated1.ProfileGate.SetResult(new FundOfficialProfile(gold.FundCode, "old", 2.6m, today, 0.5m, 0.75m, "2026-06-30", gold.Holdings, true));
                    await importTask;
                    Assert.Empty(vm.ActiveFunds);

                    await vm.SaveCommand.ExecuteAsync(null);
                    Assert.Empty((await store.LoadAsync()).Settings.ActiveFunds);
                }

                // Contrast: Delete existing row then re-add same code -> late response from before delete MUST NOT overwrite the newly added row!
                await store.SaveAsync(new AppSettings { ActiveFunds = [FundSwingCalculator.CreateHuaAnGoldEtfFeederCPreset()] });
                var gated2 = new GatedFundDataService();
                using (var app2 = new AppStateCoordinator(clock, emptyAgg, calendar, store, history, desktop, desktop, logger, gated2))
                {
                    await app2.InitializeAsync();
                    var vm2 = new SettingsViewModel(app2, new ThemeManager(), desktop);
                    vm2.QuickImportFundCode = "000217";
                    var importTask2 = vm2.ImportFundByCodeCommand.ExecuteAsync(null);
                    await gated2.ProfileCallStarted.Task;

                    vm2.RemoveActiveFundCommand.Execute(Assert.Single(vm2.ActiveFunds));
                    vm2.AddHuaAnGoldSampleFundCommand.Execute(null);
                    var replacementRow = Assert.Single(vm2.ActiveFunds);
                    replacementRow.Name = "全新添加的黄金联接";

                    gated2.ProfileGate.SetResult(new FundOfficialProfile("000217", "过期旧名称", 2.6m, today, 0.5m, 0.75m, "2026-06-30", gold.Holdings, true));
                    await importTask2;

                    Assert.Equal("全新添加的黄金联接", replacementRow.Name);
                    Assert.Equal("0.9253", replacementRow.PositionFactorText);
                }
            }
            finally
            {
                dir.Delete(recursive: true);
            }
        });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task BackgroundFullSyncWhileSettingsOpen_E2_PreservesNewerHoldingsAndRespectsManualUserEdits(bool extraPrecision) =>
        wpf.RunOnUiAsync(async () =>
        {
            var dir = Directory.CreateTempSubdirectory("mw-r3-e2-");
            try
            {
                var now = new DateTimeOffset(2026, 12, 17, 20, 0, 0, TimeSpan.FromHours(8));
                var today = new DateOnly(2026, 12, 17);
                var clock = new FakeClock(now);
                var logger = new NullLogger();
                var calendar = new TradingCalendarService();
                var store = new JsonSettingsStore(logger, dir.FullName);
                var history = new JsonHistoryStore(logger, dir.FullName);
                var desktop = new ControllableDesktop();
                var emptyAgg = new QuoteAggregatorService([], clock, logger);

                var gold = FundSwingCalculator.CreateHuaAnGoldEtfFeederCPreset();
                gold.HoldingsReportDate = "2026-06-30";
                if (extraPrecision)
                    gold.Holdings[0].WeightPercent = 92.535m;
                await store.SaveAsync(new AppSettings { ActiveFunds = [gold] });

                var gated = new GatedFundDataService();
                using var app = new AppStateCoordinator(clock, emptyAgg, calendar, store, history, desktop, desktop, logger, gated);
                await app.InitializeAsync();

                // 1. Start background full sync from MainWindow, open Settings BEFORE it finishes
                var refreshTask = app.SyncActiveFundFullAsync(gold.Id);
                await gated.ProfileCallStarted.Task;
                var vm = new SettingsViewModel(app, new ThemeManager(), desktop);

                var newHoldings = new List<FundHolding> { FundSwingCalculator.CreateHoldingFromCode("518880", "黄金ETF华安", 98m) };
                gated.ProfileGate.SetResult(new FundOfficialProfile(gold.FundCode, "new", 2.805m, today, 0.68m, 0.98m, "2026-09-30", newHoldings, true));
                await refreshTask;

                // User did not edit the fund in Settings -> saving MUST preserve 2026-09-30 / 0.98 / 2.805 / updated holdings!
                await vm.SaveCommand.ExecuteAsync(null);
                var saved = (await store.LoadAsync()).Settings.ActiveFunds.Single();
                Assert.Equal("2026-09-30", saved.HoldingsReportDate);
                Assert.Equal(0.98m, saved.PositionFactor);
                Assert.Equal(2.805m, saved.LastConfirmedNav);
                Assert.Equal(98m, Assert.Single(saved.Holdings).WeightPercent);

                // 2. Contrast: User explicitly edits PositionFactor & Name in Settings while another background sync updates holdings ->
                //    user's explicit edits are preserved, while unmodified holdings/reportDate still adopt newer sync!
                var gated2 = new GatedFundDataService();
                using var app2 = new AppStateCoordinator(clock, emptyAgg, calendar, store, history, desktop, desktop, logger, gated2);
                await app2.InitializeAsync();
                var refresh2 = app2.SyncActiveFundFullAsync(gold.Id);
                await gated2.ProfileCallStarted.Task;

                var vm2 = new SettingsViewModel(app2, new ThemeManager(), desktop);
                vm2.ActiveFunds[0].Name = "用户手动名称";
                vm2.ActiveFunds[0].PositionFactorText = "0.85";

                var q4Holdings = new List<FundHolding> { FundSwingCalculator.CreateHoldingFromCode("518880", "黄金ETF华安", 99m) };
                gated2.ProfileGate.SetResult(new FundOfficialProfile(gold.FundCode, "远程名称", 2.810m, today, 0.80m, 0.99m, "2026-12-31", q4Holdings, true));
                await refresh2;

                await vm2.SaveCommand.ExecuteAsync(null);
                var saved2 = (await store.LoadAsync()).Settings.ActiveFunds.Single();
                Assert.Equal("用户手动名称", saved2.Name);
                Assert.Equal(0.85m, saved2.PositionFactor);
                Assert.Equal("2026-12-31", saved2.HoldingsReportDate);
                Assert.Equal(99m, Assert.Single(saved2.Holdings).WeightPercent);
                Assert.Equal(2.810m, saved2.LastConfirmedNav);
            }
            finally
            {
                dir.Delete(recursive: true);
            }
        });

    [Fact]
    public async Task FutureDatedOfficialNav_C2_NeverTriggersAlert_RejectedOnSync_AndCanBeRepairedByValidTodayNav()
    {
        var dir = Directory.CreateTempSubdirectory("mw-r3-c2-");
        try
        {
            var now = new DateTimeOffset(2026, 12, 17, 14, 40, 0, TimeSpan.FromHours(8));
            var today = new DateOnly(2026, 12, 17);
            var clock = new FakeClock(now);
            var logger = new NullLogger();
            var calendar = new TradingCalendarService();
            var store = new JsonSettingsStore(logger, dir.FullName);
            var history = new JsonHistoryStore(logger, dir.FullName);
            var desktop = new ControllableDesktop();
            var emptyAgg = new QuoteAggregatorService([], clock, logger);

            var cn = FundSwingCalculator.CreateHoldingFromCode("600000", "浦发银行", 10m);
            var futureFund = new ActiveFundConfig
            {
                Name = "future",
                FundCode = "000217",
                LastConfirmedNavDate = today.AddDays(1), // 2026-12-18 (future!)
                LastConfirmedNav = 1.08m,
                LastConfirmedChangePercent = 8m,
                SellThresholdPercent = 5m,
                Holdings = [cn]
            };
            await store.SaveAsync(new AppSettings { ActiveFunds = [futureFund] });

            var navResponseDate = today.AddDays(1);
            var navResponseVal = 1.09m;
            var fundSvc = new FakeFundDataService
            {
                NavFactory = code => new FundOfficialNavInfo(code, "future", navResponseVal, navResponseDate, 1.0m),
                ProfileFactory = _ => throw new NotSupportedException()
            };

            using var app = new AppStateCoordinator(clock, emptyAgg, calendar, store, history, desktop, desktop, logger, fundSvc);
            await app.InitializeAsync();
            var events = new List<SwingClosingAlertEvent>();
            app.SwingClosingAlertTriggered += events.Add;

            // 1. Future NAV (12-18) MUST NOT trigger today's (12-17) closing alert offline
            await app.HandleSystemResumeAsync();
            Assert.Empty(events);
            Assert.False(app.GetActiveFundEstimates().Single().IsOfficialNavConfirmedForLatestQuoteDay);

            // 2. Incoming future NAV (12-18) from remote API MUST be rejected (updatedCount == 0)
            Assert.Equal(0, await app.SyncActiveFundsOfficialNavAsync(force: true));

            // 3. Valid today NAV (12-17) MUST overwrite & repair the corrupt future 12-18 date!
            navResponseDate = today;
            navResponseVal = 1.02m;
            Assert.Equal(1, await app.SyncActiveFundsOfficialNavAsync(force: true));
            Assert.Equal(today, app.Settings.ActiveFunds[0].LastConfirmedNavDate);
            Assert.Equal(1.02m, app.Settings.ActiveFunds[0].LastConfirmedNav);
        }
        finally
        {
            dir.Delete(recursive: true);
        }
    }

    private sealed class DeferredBatchNavService(
        TaskCompletionSource<bool> secondStarted,
        TaskCompletionSource<FundOfficialNavInfo?> secondGate) : IFundDataService
    {
        public Task<FundOfficialProfile> FetchFundProfileAsync(string fundCode, CancellationToken cancellationToken = default) =>
            Task.FromResult(new FundOfficialProfile(
                fundCode,
                "华安黄金ETF联接C",
                2.805m,
                new DateOnly(2026, 12, 17),
                0.68m,
                0.95m,
                "2026-09-30",
                [FundSwingCalculator.CreateHoldingFromCode("518880", "黄金ETF华安", 95m)],
                IsEtfFeeder: true));

        public Task<FundOfficialNavInfo?> FetchLatestOfficialNavAsync(string fundCode, CancellationToken cancellationToken = default)
        {
            if (fundCode == "000217")
                return Task.FromResult<FundOfficialNavInfo?>(new FundOfficialNavInfo(fundCode, "gold", 2.8m, new DateOnly(2026, 12, 17), 0.50m));
            secondStarted.TrySetResult(true);
            return secondGate.Task;
        }
    }

    private sealed class ControllableSwingQuoteProvider(FakeClock clock) : IQuoteProvider
    {
        private readonly Queue<(decimal Price, TaskCompletionSource<bool> Started, TaskCompletionSource<bool> Gate)> _queuedGates = new();
        private TaskCompletionSource<bool>? _armedGate;
        private TaskCompletionSource<bool>? _activeGate;
        public TaskCompletionSource<bool>? CallStarted { get; private set; }
        public decimal NextPrice { get; set; } = 100m;
        public bool ShouldFail { get; set; }

        public string Name => "Tencent";
        public ProviderCapabilities Capabilities => ProviderCapabilities.BatchQuotes;

        public void ArmGate(decimal price)
        {
            NextPrice = price;
            CallStarted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            _armedGate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        public void ReleaseGate() => (_activeGate ?? _armedGate)?.TrySetResult(true);

        public void QueueNextGate(decimal price, TaskCompletionSource<bool> started, TaskCompletionSource<bool> gate) =>
            _queuedGates.Enqueue((price, started, gate));

        public async Task<IReadOnlyDictionary<InstrumentId, Quote>> GetQuotesAsync(IReadOnlyList<Instrument> instruments, CancellationToken ct = default)
        {
            decimal price;
            if (_armedGate is not null)
            {
                var gate = _armedGate;
                _armedGate = null;
                _activeGate = gate;
                price = NextPrice;
                CallStarted?.TrySetResult(true);
                try
                {
                    await gate.Task.WaitAsync(ct);
                }
                finally
                {
                    _activeGate = null;
                }
            }
            else if (_queuedGates.Count > 0)
            {
                var next = _queuedGates.Dequeue();
                price = next.Price;
                next.Started.TrySetResult(true);
                await next.Gate.Task.WaitAsync(ct);
            }
            else
            {
                price = NextPrice;
            }

            if (ShouldFail)
                throw new HttpRequestException("Simulated offline network");

            var now = clock.UtcNow;
            var dict = new Dictionary<InstrumentId, Quote>();
            foreach (var inst in instruments)
            {
                dict[inst.Id] = MakeQuote(inst.Id, inst.Name, price, price - 100m, now);
            }
            return dict;
        }

        public Task<IReadOnlyList<SearchResultItem>> SearchAsync(string query, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<SearchResultItem>>([]);
        public Task<IntradaySeries> GetIntradayAsync(Instrument instrument, CancellationToken ct = default) =>
            Task.FromResult(new IntradaySeries { InstrumentId = instrument.Id, Source = Name, IsSupported = false });
    }

    private sealed class ScriptedFundDataService(Func<string, Task<FundOfficialProfile>> profileHandler) : IFundDataService
    {
        public Task<FundOfficialProfile> FetchFundProfileAsync(string fundCode, CancellationToken cancellationToken = default) =>
            profileHandler(fundCode);

        public Task<FundOfficialNavInfo?> FetchLatestOfficialNavAsync(string fundCode, CancellationToken cancellationToken = default) =>
            Task.FromResult<FundOfficialNavInfo?>(null);
    }

    private sealed class MapIntradayProvider(IReadOnlyDictionary<InstrumentId, IntradaySeries> seriesMap) : IQuoteProvider
    {
        public string Name => "Eastmoney";
        public ProviderCapabilities Capabilities =>
            ProviderCapabilities.BatchQuotes | ProviderCapabilities.IntradayCn | ProviderCapabilities.IntradayHk | ProviderCapabilities.IntradayUs | ProviderCapabilities.IntradayFutures;
        public Task<IReadOnlyDictionary<InstrumentId, Quote>> GetQuotesAsync(IReadOnlyList<Instrument> instruments, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyDictionary<InstrumentId, Quote>>(new Dictionary<InstrumentId, Quote>());
        public Task<IReadOnlyList<SearchResultItem>> SearchAsync(string query, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<SearchResultItem>>([]);
        public Task<IntradaySeries> GetIntradayAsync(Instrument instrument, CancellationToken ct = default) =>
            Task.FromResult(seriesMap.TryGetValue(instrument.Id, out var s)
                ? s
                : new IntradaySeries { InstrumentId = instrument.Id, Source = Name, IsSupported = false });
    }

    private static Quote MakeQuote(InstrumentId id, string name, decimal price, decimal pct, DateTimeOffset ts) => new()
    {
        InstrumentId = id,
        Name = name,
        LastPrice = price,
        ChangePercent = pct,
        Change = Math.Round(price * pct / 100m, 2),
        QuoteTime = ts,
        ReceivedAt = ts,
        Source = "Tencent",
        MarketStatus = MarketStatus.Trading,
        DelayStatus = DelayStatus.NearRealtime
    };

    private sealed class ControllableDesktop : IAutoStartService, ISessionStateProvider
    {
        public bool IsEnabled() => false;
        public void SetEnabled(bool enabled) { }
        public bool IsSessionLocked { get; set; }
        public event Action? SessionUnlocked { add { } remove { } }
    }

    private static T? FindDescendant<T>(System.Windows.DependencyObject root, Func<T, bool> predicate)
        where T : System.Windows.DependencyObject
    {
        var count = System.Windows.Media.VisualTreeHelper.GetChildrenCount(root);
        for (var i = 0; i < count; i++)
        {
            var child = System.Windows.Media.VisualTreeHelper.GetChild(root, i);
            if (child is T match && predicate(match))
                return match;
            var nested = FindDescendant(child, predicate);
            if (nested is not null)
                return nested;
        }
        return null;
    }

    private sealed class StubUpdateService : IAppUpdateService
    {
        public string CurrentVersion => "1.2.0";
        public string ReleasesPageUrl => "https://github.com/linkyu9319/MarketWatch/releases";
        public Task<UpdateStatus> CheckForUpdatesAsync(CancellationToken ct = default) =>
            Task.FromResult(new UpdateStatus
            {
                State = UpdateCheckState.Current,
                CurrentVersion = CurrentVersion,
                Message = "当前已是最新版本"
            });
        public Task<UpdateInstallResult> DownloadAndStageUpdateAsync(IProgress<(long Received, long Total, string Stage)>? progress = null, CancellationToken ct = default) =>
            throw new NotSupportedException();
        public bool CanApplySelfUpdate(out string reason) { reason = ""; return false; }
        public void LaunchSelfUpdateScript(string stagedExePath) => throw new NotSupportedException();
    }

    private sealed class FakeFundDataService : IFundDataService
    {
        public int ProfileCallCount { get; private set; }
        public int NavCallCount { get; private set; }
        public required Func<string, FundOfficialProfile> ProfileFactory { get; init; }
        public required Func<string, FundOfficialNavInfo?> NavFactory { get; init; }
        public Func<string, IReadOnlyList<FundNavHistoryPoint>>? HistoryFactory { get; init; }

        public Task<FundOfficialProfile> FetchFundProfileAsync(string fundCode, CancellationToken cancellationToken = default)
        {
            ProfileCallCount++;
            return Task.FromResult(ProfileFactory(fundCode));
        }

        public Task<FundOfficialNavInfo?> FetchLatestOfficialNavAsync(string fundCode, CancellationToken cancellationToken = default)
        {
            NavCallCount++;
            return Task.FromResult(NavFactory(fundCode));
        }

        public Task<IReadOnlyList<FundNavHistoryPoint>> FetchHistoricalNavAsync(string fundCode, CancellationToken cancellationToken = default) =>
            Task.FromResult(HistoryFactory?.Invoke(fundCode) ?? Array.Empty<FundNavHistoryPoint>());
    }

    private sealed class RecordingQuoteProvider(Func<InstrumentId, Quote> quoteFactory) : IQuoteProvider
    {
        public HashSet<InstrumentId> RequestedIds { get; } = new();
        public string Name => "Tencent";
        public ProviderCapabilities Capabilities =>
            ProviderCapabilities.BatchQuotes | ProviderCapabilities.IntradayHk | ProviderCapabilities.IntradayCn | ProviderCapabilities.IntradayUs | ProviderCapabilities.Kline;
        public Task<IReadOnlyDictionary<InstrumentId, Quote>> GetQuotesAsync(IReadOnlyList<Instrument> instruments, CancellationToken ct = default)
        {
            var dict = new Dictionary<InstrumentId, Quote>();
            foreach (var inst in instruments)
            {
                RequestedIds.Add(inst.Id);
                dict[inst.Id] = quoteFactory(inst.Id);
            }
            return Task.FromResult<IReadOnlyDictionary<InstrumentId, Quote>>(dict);
        }
        public Task<IReadOnlyList<SearchResultItem>> SearchAsync(string query, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<SearchResultItem>>([]);
        public Task<IntradaySeries> GetIntradayAsync(Instrument instrument, CancellationToken ct = default)
        {
            var t0 = new DateTimeOffset(2026, 12, 1, 9, 30, 0, TimeSpan.FromHours(8));
            return Task.FromResult(new IntradaySeries
            {
                InstrumentId = instrument.Id,
                TradingDate = new DateOnly(2026, 12, 1),
                PreviousClose = 3500m,
                Points = [new IntradayPoint(t0, 3510m), new IntradayPoint(t0.AddMinutes(1), 3525m), new IntradayPoint(t0.AddMinutes(2), 3518m)],
                Source = Name,
                IsSupported = true
            });
        }
        public Task<KlineSeries> GetKlineAsync(Instrument instrument, ChartPeriod period, int count = 80, CancellationToken ct = default)
        {
            var bars = Enumerable.Range(0, 25).Select(i =>
            {
                var d = new DateOnly(2026, 11, 1).AddDays(i);
                var o = 3500m + i * 5m;
                var c = o + (i % 2 == 0 ? 12m : -8m);
                return new KlineBar(d, o, c, Math.Max(o, c) + 6m, Math.Min(o, c) - 6m, 1000m);
            }).ToList();
            return Task.FromResult(new KlineSeries
            {
                InstrumentId = instrument.Id,
                Period = period,
                Bars = bars,
                Source = Name,
                IsSupported = true
            });
        }
    }

    private sealed class ControlledKlineProvider(
        TaskCompletionSource<KlineSeries> gate1,
        TaskCompletionSource<KlineSeries> gate2) : IQuoteProvider
    {
        private int _callIndex;
        public TaskCompletionSource<KlineSeries> Gate1 { get; } = gate1;
        public TaskCompletionSource<KlineSeries> Gate2 { get; } = gate2;
        public TaskCompletionSource<bool> FirstCallStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource<bool> SecondCallStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public string Name => "Controlled";
        public ProviderCapabilities Capabilities => ProviderCapabilities.BatchQuotes | ProviderCapabilities.Kline;

        public Task<IReadOnlyDictionary<InstrumentId, Quote>> GetQuotesAsync(IReadOnlyList<Instrument> instruments, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyDictionary<InstrumentId, Quote>>(new Dictionary<InstrumentId, Quote>());
        public Task<IReadOnlyList<SearchResultItem>> SearchAsync(string query, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<SearchResultItem>>([]);
        public Task<IntradaySeries> GetIntradayAsync(Instrument instrument, CancellationToken ct = default) =>
            Task.FromResult(new IntradaySeries { InstrumentId = instrument.Id, Source = Name, IsSupported = false });

        public Task<KlineSeries> GetKlineAsync(Instrument instrument, ChartPeriod period, int count = 80, CancellationToken ct = default)
        {
            var idx = Interlocked.Increment(ref _callIndex);
            if (idx == 1)
            {
                FirstCallStarted.TrySetResult(true);
                return Gate1.Task;
            }

            SecondCallStarted.TrySetResult(true);
            return Gate2.Task;
        }
    }

    private sealed class GatedFundDataService : IFundDataService
    {
        public TaskCompletionSource<bool> NavCallStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource<FundOfficialNavInfo?> NavGate { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource<bool> ProfileCallStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource<FundOfficialProfile> ProfileGate { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<FundOfficialProfile> FetchFundProfileAsync(string fundCode, CancellationToken cancellationToken = default)
        {
            ProfileCallStarted.TrySetResult(true);
            return ProfileGate.Task;
        }

        public Task<FundOfficialNavInfo?> FetchLatestOfficialNavAsync(string fundCode, CancellationToken cancellationToken = default)
        {
            NavCallStarted.TrySetResult(true);
            return NavGate.Task;
        }
    }

    private sealed class StubHttpMessageHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(responder(request));
    }
}
#endif
