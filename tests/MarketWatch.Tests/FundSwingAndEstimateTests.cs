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
public sealed class FundSwingAndEstimateTests(WpfApplicationFixture wpf)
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
