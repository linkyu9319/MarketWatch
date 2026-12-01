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
        var fund = FundSwingCalculator.CreatePenghuaCarbonNeutralityPreset();
        fund.AnchorNav = 1.0000m;
        fund.LastConfirmedNav = 1.0550m;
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
        Assert.Equal(0.88m, est.EstimatedChangePercent);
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
            Assert.Contains(ev.HitItems, x => x.Name == "鹏华碳中和" && x.Signal == SwingSignalState.SellZone && x.IsActiveFund);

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
                using var coordinator = new AppStateCoordinator(clock, agg, calendar, settingsStore, historyStore, desktop, desktop, logger);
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
                Assert.Equal("鹏华碳中和", fundItem.Name);
                Assert.Equal("+3.68%", fundItem.EstimatedChangeText); // 4.0% * 0.92 = +3.68%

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

    private sealed class RecordingQuoteProvider(Func<InstrumentId, Quote> quoteFactory) : IQuoteProvider
    {
        public HashSet<InstrumentId> RequestedIds { get; } = new();
        public string Name => "Tencent";
        public ProviderCapabilities Capabilities => ProviderCapabilities.BatchQuotes;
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
        public Task<IntradaySeries> GetIntradayAsync(Instrument instrument, CancellationToken ct = default) =>
            Task.FromResult(new IntradaySeries { InstrumentId = instrument.Id, Source = Name, IsSupported = false });
    }
}
#endif
