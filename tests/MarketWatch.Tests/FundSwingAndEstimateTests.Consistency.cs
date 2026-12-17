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

public sealed partial class FundSwingAndEstimateTests
{
    private sealed class SwingScope : IDisposable
    {
        private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory("mw-swing-");
        private readonly NullLogger _log = new();
        public FakeClock Clock { get; } = new(new DateTimeOffset(2026, 12, 17, 14, 40, 0, TimeSpan.FromHours(8)));
        public DateOnly Today => ChinaTimeHelper.GetChinaDate(Clock.UtcNow);
        public ControllableDesktop Desktop { get; } = new();
        public JsonSettingsStore Store { get; }
        public JsonHistoryStore History { get; }

        public SwingScope()
        {
            Store = new JsonSettingsStore(_log, _directory.FullName);
            History = new JsonHistoryStore(_log, _directory.FullName);
        }

        public AppStateCoordinator Open(IFundDataService? service = null, IQuoteProvider? provider = null) =>
            new(Clock, new QuoteAggregatorService(provider is null ? [] : [provider], Clock, _log),
                new TradingCalendarService(), Store, History, Desktop, Desktop, _log, service);

        public void Dispose() => _directory.Delete(recursive: true);
    }

    [Fact]
    public Task Popup_SameNameAndEmptyCode_TracksDistinctTargetsAcrossMerges() =>
        wpf.RunOnUiAsync(async () =>
        {
            using var scope = new SwingScope();
            var a = FundSwingCalculator.CreateHoldingFromCode("600519", "茅台", 9m);
            var b = FundSwingCalculator.CreateHoldingFromCode("600000", "浦发", 9m);
            static ActiveFundConfig Manual(FundHolding h) => new()
            {
                Name = "组合", BuyThresholdPercent = -5m, SellThresholdPercent = 5m, Holdings = [h]
            };
            await scope.Store.SaveAsync(new AppSettings { ActiveFunds = [Manual(a), Manual(b)] });
            var quotes = new RecordingQuoteProvider(id => id == a.InstrumentId
                ? MakeQuote(id, "茅台", 92m, -8m, scope.Clock.UtcNow)
                : MakeQuote(id, "浦发", 108m, 8m, scope.Clock.UtcNow));
            using var app = scope.Open(provider: quotes);
            await app.InitializeAsync();
            var events = new List<SwingClosingAlertEvent>();
            app.SwingClosingAlertTriggered += events.Add;
            await app.RefreshQuotesAsync();
            await app.TriggerImmediateSchedulerCheckAsync();

            var ev = Assert.Single(events);
            Assert.Equal(2, ev.HitItems.Count);
            var popup = new ReminderPopupViewModel(ev, scope.Clock, app, new ThemeManager());
            popup.MergeSwingClosingHits(ev.HitItems);
            Assert.Equal(2, popup.SwingHitRows.Count);
            Assert.Contains("600519", Assert.Single(popup.SwingHitRows, row => row.IsBuySignal).CodeOrTag);
            Assert.Contains("600000", Assert.Single(popup.SwingHitRows, row => !row.IsBuySignal).CodeOrTag);
        });

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Restart_VisibleHistoryRestoresAllSentTargets_WhenDedupFileIsLocked(bool partialBatch)
    {
        using var scope = new SwingScope();
        ActiveFundConfig Confirmed(string name) => new()
        {
            Name = name, LastConfirmedNav = 1.1m, LastConfirmedNavDate = scope.Today,
            LastConfirmedChangePercent = 10m, SellThresholdPercent = 5m
        };
        var settings = new AppSettings { ActiveFunds = [Confirmed("基金一"), Confirmed("基金二")] };
        if (partialBatch)
        {
            var index = DefaultPresets.CreateDefaultSettings().Watchlist.Single(i => i.Id == DefaultPresets.ShCompositeId);
            index.AnchorPrice = 100m;
            index.BuyThresholdPercent = -5m;
            settings.Watchlist.Add(index);
        }
        await scope.Store.SaveAsync(settings);
        using (var app = scope.Open())
        {
            await app.InitializeAsync();
            await app.TriggerImmediateSchedulerCheckAsync();
        }

        var record = Assert.Single((await scope.History.LoadAsync()).ReminderRecords);
        Assert.Equal(partialBatch ? 2 : 3, record.ExpandForDeduplication().Count());
        var quotes = new RecordingQuoteProvider(id => MakeQuote(id, "指数", 94m, -6m, scope.Clock.UtcNow));
        using var restarted = scope.Open(provider: quotes);
        var events = new List<SwingClosingAlertEvent>();
        restarted.SwingClosingAlertTriggered += events.Add;
        using (new FileStream(scope.History.DedupStateFilePath, FileMode.Open, FileAccess.Read, FileShare.None))
            await restarted.InitializeAsync();

        await restarted.RefreshQuotesAsync();
        await restarted.TriggerImmediateSchedulerCheckAsync();
        if (partialBatch)
            Assert.False(Assert.Single(Assert.Single(events).HitItems).IsActiveFund);
        else
            Assert.Empty(events);
    }

    [Fact]
    public async Task ClosingBatch_WaitsForFundChangePercent_WithoutRepeatingWatchlistHit()
    {
        using var scope = new SwingScope();
        var index = DefaultPresets.CreateDefaultSettings().Watchlist.Single(i => i.Id == DefaultPresets.ShCompositeId);
        index.AnchorPrice = 100m;
        index.BuyThresholdPercent = -5m;
        var gold = FundSwingCalculator.CreateHuaAnGoldEtfFeederCPreset();
        await scope.Store.SaveAsync(new AppSettings { Watchlist = [index], ActiveFunds = [gold] });
        decimal? change = null;
        var quotes = new RecordingQuoteProvider(id => id == index.Id
            ? MakeQuote(id, "指数", 94m, -6m, scope.Clock.UtcNow)
            : MakeQuote(id, "ETF", 108m, 8m, scope.Clock.UtcNow) with { ChangePercent = change });
        using var app = scope.Open(provider: quotes);
        await app.InitializeAsync();
        var events = new List<SwingClosingAlertEvent>();
        app.SwingClosingAlertTriggered += events.Add;
        await app.RefreshQuotesAsync();
        await app.TriggerImmediateSchedulerCheckAsync();
        Assert.False(Assert.Single(Assert.Single(events).HitItems).IsActiveFund);

        change = 8m;
        scope.Clock.Advance(TimeSpan.FromSeconds(10));
        await app.RefreshQuotesAsync();
        await app.TriggerImmediateSchedulerCheckAsync();
        await app.TriggerImmediateSchedulerCheckAsync();
        Assert.Equal(2, events.Count);
        var hit = Assert.Single(events[1].HitItems);
        Assert.True(hit.IsActiveFund);
        Assert.Equal(SwingSignalState.SellZone, hit.Signal);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task MainImport_RemovingOriginalRowInvalidatesResponse(bool replaceRow) =>
        wpf.RunOnUiAsync(async () =>
        {
            using var scope = new SwingScope();
            var gold = FundSwingCalculator.CreateHuaAnGoldEtfFeederCPreset();
            await scope.Store.SaveAsync(new AppSettings { ActiveFunds = [gold] });
            var service = new GatedFundDataService();
            using var app = scope.Open(service);
            await app.InitializeAsync();
            var vm = new MainViewModel(app, scope.Clock, new ThemeManager(), new StubUpdateService())
            {
                QuickFundCodeText = gold.FundCode
            };
            var pending = vm.ImportFundByCodeCommand.ExecuteAsync(null);
            await service.ProfileCallStarted.Task.WaitAsync(TimeSpan.FromSeconds(3));
            await vm.RemoveActiveFundCommand.ExecuteAsync(Assert.Single(vm.ActiveFundItems));
            var replacement = FundSwingCalculator.CreateHuaAnGoldEtfFeederCPreset();
            if (replaceRow)
                await app.UpdateSettingsAsync(s => s.ActiveFunds.Add(replacement));

            service.ProfileGate.SetResult(new FundOfficialProfile(gold.FundCode, "迟到响应", 2.6m, scope.Today,
                0.5m, .75m, "2026-09-30", gold.Holdings, true));
            await pending;
            var rows = (await scope.Store.LoadAsync()).Settings.ActiveFunds;
            if (replaceRow)
            {
                Assert.Equal(replacement.Id, Assert.Single(rows).Id);
                Assert.Equal(replacement.Name, rows[0].Name);
                Assert.Null(rows[0].LastConfirmedNav);
            }
            else
                Assert.Empty(rows);
        });

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public Task SameQuarter_LateMainRequestCannotReplaceNewerSettingsProfile(bool import) =>
        wpf.RunOnUiAsync(async () =>
        {
            using var scope = new SwingScope();
            var gold = FundSwingCalculator.CreateHuaAnGoldEtfFeederCPreset();
            await scope.Store.SaveAsync(new AppSettings { ActiveFunds = [gold] });
            var first = new GatedFundDataService();
            var newer = new FundOfficialProfile(gold.FundCode, "新名称", 2.805m, scope.Today, .68m, .98m,
                "2026-09-30", [FundSwingCalculator.CreateHoldingFromCode("518880", "黄金", 98m)], true);
            var service = new ScriptedFundDataService(code => first.ProfileCallStarted.Task.IsCompleted
                ? Task.FromResult(newer) : first.FetchFundProfileAsync(code));
            using var app = scope.Open(service);
            await app.InitializeAsync();
            Task pending = import ? app.ImportActiveFundByCodeAsync(gold.FundCode) : app.SyncActiveFundFullAsync(gold.Id);
            await first.ProfileCallStarted.Task.WaitAsync(TimeSpan.FromSeconds(3));
            var vm = new SettingsViewModel(app, new ThemeManager(), scope.Desktop);
            await vm.SyncActiveFundOfficialCommand.ExecuteAsync(Assert.Single(vm.ActiveFunds));
            await vm.SaveCommand.ExecuteAsync(null);
            first.ProfileGate.SetResult(newer with
            {
                Name = "旧名称", LatestNav = 2.8m, StockPositionRatio = .90m, IsEtfFeeder = false,
                TopHoldings = [FundSwingCalculator.CreateHoldingFromCode("518880", "黄金", 90m)]
            });
            await pending;
            var saved = Assert.Single((await scope.Store.LoadAsync()).Settings.ActiveFunds);
            Assert.Equal(2.805m, saved.LastConfirmedNav);
            Assert.Equal(.98m, saved.PositionFactor);
            Assert.Equal(98m, Assert.Single(saved.Holdings).WeightPercent);
            Assert.True(saved.IsEtfFeeder);
            Assert.Equal("新名称", saved.Name);
        });

    [Fact]
    public Task HoldingInput_RoundTripsPrecisionAndRejectsAmbiguousSeparators() =>
        wpf.RunOnUiAsync(async () =>
        {
            using var scope = new SwingScope();
            using var app = scope.Open();
            await app.InitializeAsync();
            var vm = new SettingsViewModel(app, new ThemeManager(), scope.Desktop);
            vm.AddActiveFundCommand.Execute(null);
            var fund = vm.ActiveFunds.Last();
            fund.Name = "自定义";
            fund.NewHoldingCode = "600519";
            fund.NewHoldingWeight = "9,125";
            fund.AddHoldingCommand.Execute(null);
            Assert.Empty(fund.Holdings);
            fund.NewHoldingWeight = "9.125%";
            fund.AddHoldingCommand.Execute(null);
            Assert.Equal("9.125", Assert.Single(fund.Holdings).WeightText);

            fund.SellThresholdText = "5,5";
            await vm.SaveCommand.ExecuteAsync(null);
            Assert.Contains("阈值格式无效", vm.StatusMessage);
            fund.SellThresholdText = "5.555";
            await vm.SaveCommand.ExecuteAsync(null);
            var saved = (await scope.Store.LoadAsync()).Settings.ActiveFunds.Single(x => x.Id == fund.Id);
            Assert.Equal(9.125m, Assert.Single(saved.Holdings).WeightPercent);
            Assert.Equal(5.555m, saved.SellThresholdPercent);
            var reopened = new SettingsViewModel(app, new ThemeManager(), scope.Desktop);
            Assert.Equal("5.555", reopened.ActiveFunds.Single(x => x.Id == fund.Id).SellThresholdText);
        });

    [Fact]
    public async Task UnchangedAutomaticNav_AdvancesOrderWithoutWritingOrCountingAnUpdate()
    {
        using var scope = new SwingScope();
        var gold = FundSwingCalculator.CreateHuaAnGoldEtfFeederCPreset();
        gold.LastConfirmedNav = 2.805m;
        gold.LastConfirmedNavDate = scope.Today;
        gold.LastConfirmedChangePercent = .68m;
        await scope.Store.SaveAsync(new AppSettings { ActiveFunds = [gold] });
        var service = new GatedFundDataService();
        using var app = scope.Open(service);
        await app.InitializeAsync();
        var earlier = app.SyncActiveFundFullAsync(gold.Id);
        await service.ProfileCallStarted.Task.WaitAsync(TimeSpan.FromSeconds(3));
        service.NavGate.SetResult(new FundOfficialNavInfo(gold.FundCode, gold.Name, 2.805m, scope.Today, .68m));
        using (new FileStream(scope.Store.SettingsFilePath, FileMode.Open, FileAccess.Read, FileShare.None))
            Assert.Equal(0, await app.SyncActiveFundsOfficialNavAsync(force: true));
        Assert.True(app.Settings.ActiveFunds[0].NavUpdateSequence > 0);
        service.ProfileGate.SetResult(new FundOfficialProfile(gold.FundCode, gold.Name, 2.80m, scope.Today,
            .5m, .95m, gold.HoldingsReportDate, gold.Holdings, true));
        await earlier;
        var saved = Assert.Single((await scope.Store.LoadAsync()).Settings.ActiveFunds);
        Assert.Equal(2.805m, saved.LastConfirmedNav);
        Assert.Equal(.68m, saved.LastConfirmedChangePercent);
    }

    [Fact]
    public Task ManualNav_RejectsOnlyRequestsStartedBeforeTheEdit() =>
        wpf.RunOnUiAsync(async () =>
        {
            using var scope = new SwingScope();
            var gold = FundSwingCalculator.CreateHuaAnGoldEtfFeederCPreset();
            await scope.Store.SaveAsync(new AppSettings { ActiveFunds = [gold] });
            var service = new GatedFundDataService();
            using var app = scope.Open(service);
            await app.InitializeAsync();
            var pending = app.SyncActiveFundsOfficialNavAsync(force: true);
            await service.NavCallStarted.Task.WaitAsync(TimeSpan.FromSeconds(3));
            var vm = new SettingsViewModel(app, new ThemeManager(), scope.Desktop);
            vm.ActiveFunds[0].LastConfirmedNavText = "2.81";
            await vm.SaveCommand.ExecuteAsync(null);
            service.NavGate.SetResult(new FundOfficialNavInfo(gold.FundCode, null, 2.8m, scope.Today, .5m));
            Assert.Equal(0, await pending);
            Assert.Equal(2.81m, app.Settings.ActiveFunds[0].LastConfirmedNav);
            Assert.Null(app.Settings.ActiveFunds[0].LastConfirmedNavDate);
            Assert.Equal(1, await app.SyncActiveFundsOfficialNavAsync(force: true));
            Assert.Equal(scope.Today, app.Settings.ActiveFunds[0].LastConfirmedNavDate);
        });

    [Theory]
    [InlineData("name", false)]
    [InlineData("factor", true)]
    [InlineData("holding", false)]
    public Task ManualProfile_RejectsOnlyEarlierSameQuarterRequestsAndStillAcceptsNav(string field, bool import) =>
        wpf.RunOnUiAsync(async () =>
        {
            using var scope = new SwingScope();
            var gold = FundSwingCalculator.CreateHuaAnGoldEtfFeederCPreset();
            await scope.Store.SaveAsync(new AppSettings { ActiveFunds = [gold] });
            var service = new GatedFundDataService();
            using var app = scope.Open(service);
            await app.InitializeAsync();
            Task pending = import ? app.ImportActiveFundByCodeAsync(gold.FundCode) : app.SyncActiveFundFullAsync(gold.Id);
            await service.ProfileCallStarted.Task.WaitAsync(TimeSpan.FromSeconds(3));
            var vm = new SettingsViewModel(app, new ThemeManager(), scope.Desktop);
            var row = Assert.Single(vm.ActiveFunds);
            if (field == "name") row.Name = "自定义";
            if (field == "factor") row.PositionFactorText = "0.75";
            if (field == "holding") row.Holdings[0].WeightText = "78";
            await vm.SaveCommand.ExecuteAsync(null);
            service.ProfileGate.SetResult(new FundOfficialProfile(gold.FundCode, "官方", 2.8m, scope.Today,
                1m, .88m, gold.HoldingsReportDate, [FundSwingCalculator.CreateHoldingFromCode("518880", null, 88m)], true));
            await pending;
            var saved = Assert.Single((await scope.Store.LoadAsync()).Settings.ActiveFunds);
            Assert.Equal(2.8m, saved.LastConfirmedNav);
            if (field == "name") Assert.Equal("自定义", saved.Name);
            if (field == "factor") Assert.Equal(.75m, saved.PositionFactor);
            if (field == "holding") Assert.Equal(78m, saved.Holdings[0].WeightPercent);

            await app.SyncActiveFundFullAsync(gold.Id);
            var newer = Assert.Single(app.Settings.ActiveFunds);
            Assert.Equal("官方", newer.Name);
            Assert.Equal(.88m, newer.PositionFactor);
            Assert.Equal(88m, newer.Holdings[0].WeightPercent);
        });

    [Fact]
    public Task ManualProfile_MergesUntouchedFieldsBeforeAdvancingRevision() =>
        wpf.RunOnUiAsync(async () =>
        {
            using var scope = new SwingScope();
            var gold = FundSwingCalculator.CreateHuaAnGoldEtfFeederCPreset();
            await scope.Store.SaveAsync(new AppSettings { ActiveFunds = [gold] });
            var service = new GatedFundDataService();
            using var app = scope.Open(service);
            await app.InitializeAsync();
            var vm = new SettingsViewModel(app, new ThemeManager(), scope.Desktop);
            vm.ActiveFunds[0].Name = "自定义";
            service.ProfileGate.SetResult(new FundOfficialProfile(gold.FundCode, "官方", 2.8m, scope.Today,
                1m, .88m, gold.HoldingsReportDate, [FundSwingCalculator.CreateHoldingFromCode("518880", null, 88m)], true));
            await app.SyncActiveFundFullAsync(gold.Id);
            var sequence = app.Settings.ActiveFunds[0].ProfileUpdateSequence;
            await vm.SaveCommand.ExecuteAsync(null);
            var saved = Assert.Single(app.Settings.ActiveFunds);
            Assert.Equal("自定义", saved.Name);
            Assert.Equal(.88m, saved.PositionFactor);
            Assert.Equal(88m, saved.Holdings[0].WeightPercent);
            Assert.True(saved.ProfileUpdateSequence > sequence);
        });

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public Task ReloadSettings_InvalidatesOutstandingImportsIncludingTheirStatus(bool fail) =>
        wpf.RunOnUiAsync(async () =>
        {
            using var scope = new SwingScope();
            var gold = FundSwingCalculator.CreateHuaAnGoldEtfFeederCPreset();
            var service = new GatedFundDataService();
            using var app = scope.Open(service);
            await app.InitializeAsync();
            var vm = new SettingsViewModel(app, new ThemeManager(), scope.Desktop) { QuickImportFundCode = gold.FundCode };
            var pending = vm.ImportFundByCodeCommand.ExecuteAsync(null);
            await service.ProfileCallStarted.Task.WaitAsync(TimeSpan.FromSeconds(3));
            var replacement = FundSwingCalculator.CreatePenghuaCarbonNeutralityPreset();
            await app.ReplaceSettingsAsync(new AppSettings { ActiveFunds = [replacement] });
            vm.LoadFromCurrentSettings();
            vm.StatusMessage = "配置导入成功";
            var busyAfterReload = vm.IsSyncingFund;
            if (fail)
                service.ProfileGate.SetException(new IOException("过期错误"));
            else
                service.ProfileGate.SetResult(new FundOfficialProfile(gold.FundCode, gold.Name, null, null, null,
                    gold.PositionFactor, gold.HoldingsReportDate, gold.Holdings, true));
            await pending;
            Assert.Equal(replacement.Id, Assert.Single(vm.ActiveFunds).Id);
            Assert.Equal("配置导入成功", vm.StatusMessage);
            Assert.False(busyAfterReload);
            Assert.False(vm.IsSyncingFund);
        });

    [Fact]
    public Task ReloadSettings_OldRowSyncCannotInterruptSameCodeImportInNewList() =>
        wpf.RunOnUiAsync(async () =>
        {
            using var scope = new SwingScope();
            var gold = FundSwingCalculator.CreateHuaAnGoldEtfFeederCPreset();
            await scope.Store.SaveAsync(new AppSettings { ActiveFunds = [gold] });
            var first = new GatedFundDataService();
            var second = new GatedFundDataService();
            var service = new ScriptedFundDataService(code =>
                (first.ProfileCallStarted.Task.IsCompleted ? second : first).FetchFundProfileAsync(code));
            using var app = scope.Open(service);
            await app.InitializeAsync();
            var vm = new SettingsViewModel(app, new ThemeManager(), scope.Desktop);
            var pending = vm.SyncActiveFundOfficialCommand.ExecuteAsync(Assert.Single(vm.ActiveFunds));
            await first.ProfileCallStarted.Task.WaitAsync(TimeSpan.FromSeconds(3));
            vm.LoadFromCurrentSettings();
            vm.QuickImportFundCode = gold.FundCode;
            var current = vm.ImportFundByCodeCommand.ExecuteAsync(null);
            await second.ProfileCallStarted.Task.WaitAsync(TimeSpan.FromSeconds(3));
            var status = vm.StatusMessage;
            var profile = new FundOfficialProfile(gold.FundCode, "旧名称", null, null, null,
                gold.PositionFactor, gold.HoldingsReportDate, gold.Holdings, true);
            first.ProfileGate.SetResult(profile);
            await pending;
            Assert.True(vm.IsSyncingFund);
            Assert.Equal(status, vm.StatusMessage);
            Assert.Equal(gold.Name, Assert.Single(vm.ActiveFunds).Name);
            second.ProfileGate.SetResult(profile with { Name = "新名称" });
            await current;
            Assert.False(vm.IsSyncingFund);
            Assert.Equal("新名称", Assert.Single(vm.ActiveFunds).Name);
        });

    [Fact]
    public async Task AutomaticNavSync_RepairsFutureNav_WithoutWaitingForTheInvalidDate()
    {
        using var scope = new SwingScope();
        var gold = FundSwingCalculator.CreateHuaAnGoldEtfFeederCPreset();
        gold.LastConfirmedNav = 1.08m;
        gold.LastConfirmedNavDate = scope.Today.AddDays(1);
        gold.LastConfirmedChangePercent = 8m;
        await scope.Store.SaveAsync(new AppSettings { ActiveFunds = [gold] });
        var today = scope.Today;
        var service = new FakeFundDataService
        {
            ProfileFactory = _ => throw new NotSupportedException(),
            NavFactory = code => new FundOfficialNavInfo(code, null, 1.01m, today, 1m)
        };
        using var app = scope.Open(service);
        await app.InitializeAsync();
        Assert.Null(Assert.Single(app.GetActiveFundEstimates()).EffectiveNav);
        Assert.Null((await scope.Store.LoadAsync()).Settings.ActiveFunds[0].LastConfirmedNavDate);
        Assert.Equal(1, await app.SyncActiveFundsOfficialNavAsync());
        Assert.Equal(today, app.Settings.ActiveFunds[0].LastConfirmedNavDate);
        scope.Clock.Advance(TimeSpan.FromDays(1));
        var events = new List<SwingClosingAlertEvent>();
        app.SwingClosingAlertTriggered += events.Add;
        await app.TriggerImmediateSchedulerCheckAsync();
        Assert.Empty(events);
    }
}
#endif
