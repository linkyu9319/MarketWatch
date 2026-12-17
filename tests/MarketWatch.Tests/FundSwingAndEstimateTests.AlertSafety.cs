#if WINDOWS
using System.Windows;
using System.Windows.Controls;
using MarketWatch.App.Services;
using MarketWatch.App.ViewModels;
using MarketWatch.App.Views;
using MarketWatch.Core.Models;
using MarketWatch.Core.Services;
using MarketWatch.Infrastructure.Calendar;
using Xunit;

namespace MarketWatch.Tests;

public sealed partial class FundSwingAndEstimateTests
{
    [Fact]
    public Task PriceAlertEditors_RejectInvalidThresholdsAndRoundTripBoundaries() =>
        wpf.RunOnUiAsync(async () =>
        {
            using var scope = new SwingScope();
            using var app = scope.Open();
            await app.InitializeAsync();
            var vm = new SettingsViewModel(app, new ThemeManager(), scope.Desktop);
            var dialog = new PriceAlertDialog(vm.NewAlertInstrument!, null);
            try
            {
                var metricBox = (ComboBox)dialog.FindName("MetricBox");
                var input = (TextBox)dialog.FindName("ThresholdBox");
                var error = (TextBlock)dialog.FindName("ErrorText");
                var confirm = FindDescendant<Button>((DependencyObject)dialog.Content, b => Equals(b.Content, "添加预警"));
                Assert.NotNull(confirm);
                foreach (var (metric, text) in new[]
                {
                    (AlertMetric.Price, "-2.0"), (AlertMetric.Price, "0"), (AlertMetric.Price, "0.00009"),
                    (AlertMetric.Price, "10000001"), (AlertMetric.Price, "1e2"), (AlertMetric.Price, "1,000"),
                    (AlertMetric.ChangePercent, "-1000.1"), (AlertMetric.ChangePercent, "10001"),
                    (AlertMetric.ChangePercent, "1e-27")
                })
                {
                    metricBox.SelectedItem = vm.NewAlertMetric = metric;
                    input.Text = vm.NewAlertThresholdText = text;
                    vm.AddPriceAlertCommand.Execute(null);
                    Assert.Empty(vm.PriceAlerts);
                    error.Visibility = Visibility.Collapsed;
                    confirm.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    Assert.Null(dialog.CreatedRule);
                    Assert.Equal(Visibility.Visible, error.Visibility);
                }
            }
            finally
            {
                dialog.Close();
            }

            foreach (var (metric, text) in new[]
            {
                (AlertMetric.Price, "0.0001"), (AlertMetric.Price, "10000000"),
                (AlertMetric.ChangePercent, "-1000"), (AlertMetric.ChangePercent, "10000")
            })
            {
                vm.NewAlertMetric = metric;
                vm.NewAlertThresholdText = text;
                vm.AddPriceAlertCommand.Execute(null);
            }
            Assert.Equal(4, vm.PriceAlerts.Count);
            vm.PriceAlerts[0].Threshold = -2m;
            await vm.SaveCommand.ExecuteAsync(null);
            Assert.Contains("阈值", vm.StatusMessage);
            Assert.Empty(app.Settings.PriceAlerts);
            vm.PriceAlerts[0].Threshold = .0001m;
            await vm.SaveCommand.ExecuteAsync(null);
            var reloaded = await scope.Store.LoadAsync();
            Assert.False(reloaded.WasCorrupted);
            Assert.Equal(new[] { .0001m, 10000000m, -1000m, 10000m }, reloaded.Settings.PriceAlerts.Select(a => a.Threshold));
        });

    [Fact]
    public async Task UpdateSettings_RejectsInvalidConfigurationBeforeChangingDiskOrLiveState()
    {
        using var scope = new SwingScope();
        using var app = scope.Open();
        await app.InitializeAsync();
        await app.UpdateSettingsAsync(s => s.RefreshIntervalSeconds = 42);
        var original = app.Settings;
        var saved = await File.ReadAllTextAsync(scope.Store.SettingsFilePath);
        await Assert.ThrowsAsync<InvalidDataException>(() => app.UpdateSettingsAsync(s =>
            s.PriceAlerts.Add(new PriceAlertRule { InstrumentId = DefaultPresets.ShCompositeId, Metric = AlertMetric.Price, Threshold = -2m })));
        await Assert.ThrowsAsync<InvalidDataException>(() => app.UpdateSettingsAsync(s =>
            s.ActiveFunds.Add(new ActiveFundConfig { Holdings = [FundSwingCalculator.CreateHoldingFromCode("600519", null, 1001m)] })));
        Assert.Same(original, app.Settings);
        Assert.Equal(saved, await File.ReadAllTextAsync(scope.Store.SettingsFilePath));
        Assert.Equal(42, (await scope.Store.LoadAsync()).Settings.RefreshIntervalSeconds);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void MondayClosing_UsFund_OnlyAppliesFridayReturnWhenNotYetConfirmed(bool confirmed)
    {
        var now = new DateTimeOffset(2026, 12, 14, 14, 40, 0, TimeSpan.FromHours(8));
        var today = ChinaTimeHelper.GetChinaDate(now);
        var friday = today.AddDays(-3);
        var us = FundSwingCalculator.CreateHoldingFromCode("AAPL", null, 10m);
        var fund = new ActiveFundConfig
        {
            AnchorNav = 1m, SellThresholdPercent = 6m, LastConfirmedNav = 1.05m,
            LastConfirmedNavDate = confirmed ? friday : friday.AddDays(-1), LastConfirmedChangePercent = 5m,
            Holdings = [us]
        };
        var close = ChinaTimeHelper.CreateUsEasternDateTimeOffset(friday, new TimeOnly(16, 0));
        var quotes = new Dictionary<InstrumentId, Quote>
        {
            [us.InstrumentId] = MakeQuote(us.InstrumentId, us.Name, 105m, 5m, close) with { ReceivedAt = now }
        };
        var calendar = new TradingCalendarService();
        var estimate = FundSwingCalculator.CalculateActiveFundEstimate(fund, quotes, today, now, calendar);
        Assert.Equal(confirmed, estimate.IsOfficialNavConfirmedForLatestQuoteDay);
        Assert.Equal(confirmed ? 1.05m : 1.0983m, estimate.EstimatedNav);
        Assert.Equal(confirmed ? 5m : 4.6m, estimate.EffectiveDisplayChangePercent);
        var hits = FundSwingCalculator.EvaluateSwingClosingHits(new AppSettings { ActiveFunds = [fund] }, quotes, today, now, calendar);
        if (confirmed)
            Assert.Empty(hits);
        else
            Assert.Equal(9.83m, Assert.Single(hits).CumulativePercent);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void MondayClosing_MixedFund_ExcludesConfirmedUsReturnInEitherOrder(bool usFirst)
    {
        var now = new DateTimeOffset(2026, 12, 14, 14, 40, 0, TimeSpan.FromHours(8));
        var today = ChinaTimeHelper.GetChinaDate(now);
        var friday = today.AddDays(-3);
        var us = FundSwingCalculator.CreateHoldingFromCode("AAPL", null, 9m);
        var cn = FundSwingCalculator.CreateHoldingFromCode("600519", null, 1m);
        var fund = new ActiveFundConfig
        {
            AnchorNav = 1m, LastConfirmedNav = 1.05m, LastConfirmedNavDate = friday,
            SellThresholdPercent = 6m, Holdings = usFirst ? [us, cn] : [cn, us]
        };
        var settings = new AppSettings { ActiveFunds = [fund] };
        var quotes = new Dictionary<InstrumentId, Quote>
        {
            [us.InstrumentId] = MakeQuote(us.InstrumentId, us.Name, 105m, 5m,
                ChinaTimeHelper.CreateUsEasternDateTimeOffset(friday, new TimeOnly(16, 0))) with { ReceivedAt = now },
            [cn.InstrumentId] = MakeQuote(cn.InstrumentId, cn.Name, 100m, 0m, now)
        };
        var estimate = FundSwingCalculator.CalculateActiveFundEstimate(fund, quotes, today, now);
        Assert.False(estimate.IsOfficialNavConfirmedForLatestQuoteDay);
        Assert.Equal(1.05m, estimate.EstimatedNav);
        Assert.Equal(1m, estimate.CoveredWeightPercent);
        Assert.Equal(cn.Code, Assert.Single(estimate.HoldingBreakdown, h => h.IsIncluded).Code);
        Assert.Empty(FundSwingCalculator.EvaluateSwingClosingHits(settings, quotes, today, now));
        quotes[cn.InstrumentId] = quotes[cn.InstrumentId] with { ChangePercent = 2m };
        Assert.Equal(1.84m, Assert.Single(FundSwingCalculator.EvaluateSwingClosingHits(settings, quotes, today, now)).DailyChangePercent);
        quotes[cn.InstrumentId] = quotes[cn.InstrumentId] with { QuoteTime = now.AddHours(-2) };
        Assert.True(FundSwingCalculator.CalculateActiveFundEstimate(fund, quotes, today, now).IsOfficialNavConfirmedForLatestQuoteDay);
    }

    [Theory]
    [InlineData("600519", 15)]
    [InlineData("00700", 16)]
    public void OpeningAuction_OnlyFallsBackToPreviousCloseUntilTodayHasAValidQuote(string code, int closeHour)
    {
        var now = new DateTimeOffset(2026, 12, 17, 9, 20, 0, TimeSpan.FromHours(8));
        var today = ChinaTimeHelper.GetChinaDate(now);
        var old = FundSwingCalculator.CreateHoldingFromCode(code, null, 9m);
        var fresh = FundSwingCalculator.CreateHoldingFromCode("600000", null, 1m);
        var fund = new ActiveFundConfig { Holdings = [old, fresh], PositionFactor = 1m };
        var quotes = new Dictionary<InstrumentId, Quote>
        {
            [old.InstrumentId] = MakeQuote(old.InstrumentId, old.Name, 108m, 8m,
                new DateTimeOffset(2026, 12, 16, closeHour, 0, 0, now.Offset))
        };
        ActiveFundEstimateResult Estimate() => FundSwingCalculator.CalculateActiveFundEstimate(fund, quotes, today, now);
        Assert.Equal(8m, Estimate().EstimatedChangePercent);
        quotes[fresh.InstrumentId] = MakeQuote(fresh.InstrumentId, fresh.Name, 99m, -1m, now);
        Assert.Equal(-1m, Estimate().EstimatedChangePercent);
        quotes[fresh.InstrumentId] = quotes[fresh.InstrumentId] with { QuoteTime = now.AddHours(2) };
        Assert.Equal(8m, Estimate().EstimatedChangePercent);
    }

    private static AppSettings PriceAndSwingSettings()
    {
        var index = DefaultPresets.CreateDefaultWatchlist().Single(i => i.Id == DefaultPresets.ShCompositeId);
        index.AnchorPrice = 100m;
        index.SellThresholdPercent = 5m;
        return new AppSettings
        {
            Watchlist = [index],
            PriceAlerts = [new PriceAlertRule
            {
                InstrumentId = index.Id, Metric = AlertMetric.Price, Direction = AlertDirection.CrossAbove,
                Threshold = 105m, CooldownMinutes = 10
            }]
        };
    }

    [Fact]
    public async Task PollDeadlines_AreIndependentAndUseUtcAcrossClockOffsets()
    {
        using var scope = new SwingScope();
        var settings = PriceAndSwingSettings();
        settings.RefreshIntervalSeconds = 17;
        settings.ActiveFunds.Add(FundSwingCalculator.CreateHuaAnGoldEtfFeederCPreset());
        await scope.Store.SaveAsync(settings);
        var service = new FakeFundDataService
        {
            ProfileFactory = _ => throw new NotSupportedException(),
            NavFactory = _ => null
        };
        using var app = scope.Open(service, new ControllableSwingQuoteProvider(scope.Clock));
        await app.InitializeAsync();
        Assert.True(app.IsQuotePollDue);
        Assert.True(app.IsAutoFundNavSyncDue);
        await Task.WhenAll(app.RefreshQuotesAsync(), app.SyncActiveFundsOfficialNavAsync(force: true));
        var start = scope.Clock.UtcNow.ToUniversalTime();
        scope.Clock.UtcNow = start.AddSeconds(17).AddTicks(-1);
        Assert.False(app.IsQuotePollDue);
        scope.Clock.Advance(TimeSpan.FromTicks(1));
        Assert.True(app.IsQuotePollDue);
        scope.Clock.UtcNow = start.AddMinutes(15).AddTicks(-1);
        Assert.False(app.IsAutoFundNavSyncDue);
        scope.Clock.Advance(TimeSpan.FromTicks(1));
        Assert.True(app.IsAutoFundNavSyncDue);
    }

    [Fact]
    public Task CancelDeletingPriceAlert_PreservesCooldownAndLaterRearm() =>
        wpf.RunOnUiAsync(async () =>
        {
            using var scope = new SwingScope();
            await scope.Store.SaveAsync(PriceAndSwingSettings());
            var provider = new ControllableSwingQuoteProvider(scope.Clock);
            using var app = scope.Open(provider: provider);
            await app.InitializeAsync();
            var fired = new List<PriceAlertRecord>();
            app.PriceAlertTriggered += fired.Add;
            async Task CrossAsync()
            {
                provider.NextPrice = 100m;
                await app.RefreshQuotesAsync();
                scope.Clock.Advance(TimeSpan.FromSeconds(5));
                provider.NextPrice = 106m;
                await app.RefreshQuotesAsync();
            }
            await CrossAsync();
            Assert.Single(fired);
            var vm = new SettingsViewModel(app, new ThemeManager(), scope.Desktop);
            vm.RemovePriceAlertCommand.Execute(Assert.Single(vm.PriceAlerts));
            vm.CancelCommand.Execute(null);
            Assert.Single(app.Settings.PriceAlerts);
            await CrossAsync();
            Assert.Single(fired);
            scope.Clock.Advance(TimeSpan.FromMinutes(10));
            await CrossAsync();
            Assert.Equal(2, fired.Count);
        });

    [Fact]
    public async Task PreResumeResponse_CannotConsumePriceCrossingOrEnterHistory()
    {
        using var scope = new SwingScope();
        await scope.Store.SaveAsync(PriceAndSwingSettings());
        var provider = new ControllableSwingQuoteProvider(scope.Clock);
        using var app = scope.Open(provider: provider);
        await app.InitializeAsync();
        var fired = new List<PriceAlertRecord>();
        app.PriceAlertTriggered += fired.Add;
        await app.RefreshQuotesAsync();
        provider.ArmGate(106m);
        var pending = app.RefreshQuotesAsync();
        await provider.CallStarted!.Task.WaitAsync(TimeSpan.FromSeconds(3));
        provider.NextPrice = 107m;
        var resume = app.HandleSystemResumeAsync();
        provider.ReleaseGate();
        await Task.WhenAll(pending, resume).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(107m, Assert.Single(fired).ActualValue);
        Assert.Equal(107m, Assert.Single((await scope.History.LoadAsync()).PriceAlertRecords).ActualValue);
    }

    [Fact]
    public Task MergedClosingAlert_ReportsTotalDistinctTargetsToMiniWindow() =>
        wpf.RunOnUiAsync(async () =>
        {
            using var scope = new SwingScope();
            using var app = scope.Open();
            await app.InitializeAsync();
            var theme = new ThemeManager();
            var presentation = new ReminderPresentationService(scope.Clock, app, theme, new NullLogger());
            var mini = new MiniWindowViewModel(app, scope.Clock, theme);
            presentation.AlertPresented += mini.TriggerAlertFlash;
            var sample = app.CreateTestSwingClosingAlertEvent();
            var first = sample with { HitItems = [sample.HitItems[0]] };
            var popup = new ReminderPopupViewModel(first, scope.Clock, app, theme);
            mini.TriggerAlertFlash("尾盘触线(1)");
            presentation.MergeSwingClosingAlert(popup, sample.HitItems);
            Assert.Equal("尾盘触线(2)", mini.AlertFlashText);
            Assert.Equal(2, popup.SwingHitRows.Count);
        });

    [Fact]
    public async Task ClosingPreview_UsesFreshPostResumeQuotesOnly()
    {
        using var scope = new SwingScope();
        await scope.Store.SaveAsync(PriceAndSwingSettings());
        var provider = new ControllableSwingQuoteProvider(scope.Clock) { NextPrice = 108m };
        using var app = scope.Open(provider: provider);
        await app.InitializeAsync();
        await app.RefreshQuotesAsync();
        Assert.Equal(8m, Assert.Single(app.CreateTestSwingClosingAlertEvent().HitItems).CumulativePercent);
        provider.ArmGate(109m);
        var resuming = app.HandleSystemResumeAsync();
        await provider.CallStarted!.Task.WaitAsync(TimeSpan.FromSeconds(3));
        var duringResume = app.CreateTestSwingClosingAlertEvent();
        provider.ReleaseGate();
        await resuming;
        Assert.DoesNotContain(duringResume.HitItems, h => h.CumulativePercent == 8m || h.DailyChangePercent == 8m);
        Assert.Equal(9m, Assert.Single(app.CreateTestSwingClosingAlertEvent().HitItems).CumulativePercent);
        scope.Clock.Advance(TimeSpan.FromMinutes(4));
        Assert.DoesNotContain(app.CreateTestSwingClosingAlertEvent().HitItems,
            h => h.CumulativePercent == 9m || h.DailyChangePercent == 9m);
    }
}
#endif
