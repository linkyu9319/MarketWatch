#if WINDOWS
using MarketWatch.App.Services;
using MarketWatch.Core.Interfaces;
using MarketWatch.Core.Models;
using MarketWatch.Core.Services;
using MarketWatch.Infrastructure.Calendar;
using MarketWatch.Infrastructure.Providers;
using MarketWatch.Infrastructure.Storage;
using Xunit;

namespace MarketWatch.Tests;

public sealed class AppStateCoordinatorTests
{
    [Fact]
    public async Task NewReminder_PersistsKeysImmediatelyDuringIdleRetryBackoff()
    {
        var directory = Directory.CreateTempSubdirectory("MarketWatch_Test_");
        try
        {
            var clock = new FakeClock(new DateTimeOffset(2026, 11, 27, 14, 30, 0, TimeSpan.FromHours(8)));
            var logger = new NullLogger();
            var calendar = new TradingCalendarService();
            var history = new JsonHistoryStore(logger, directory.FullName);
            var settings = new JsonSettingsStore(logger, directory.FullName);
            var rules = DefaultPresets.CreateDefaultReminderRules();
            var legacy = Assert.Single(new ReminderScheduler(clock, calendar).EvaluateTick(rules).RecordsToPersist);
            await history.AppendReminderRecordAsync(legacy);
            await File.WriteAllTextAsync(history.DedupStateFilePath, """{"entries":[]}""");

            var desktop = new TestDesktop();
            var quotes = new QuoteAggregatorService([], clock, logger);
            using var app = new AppStateCoordinator(clock, quotes, calendar, settings, history, desktop, desktop, logger);
            await using (var locked = new FileStream(history.DedupStateFilePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            {
                await app.InitializeAsync();
            }

            await app.TriggerImmediateSchedulerCheckAsync();
            Assert.Empty(await history.LoadDedupKeysAsync());

            clock.Advance(TimeSpan.FromMinutes(15));
            await app.TriggerImmediateSchedulerCheckAsync();

            var keys = await history.LoadDedupKeysAsync();
            Assert.Contains(legacy.TriggerKey, keys);
            Assert.Contains(ReminderScheduler.BuildTriggerKey(rules[1].Id, legacy.BusinessDate, rules[1].TriggerTime), keys);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task UnreadableLegacyHistory_DoesNotStopStartupAndIsMigratedBeforeClearing()
    {
        var directory = Directory.CreateTempSubdirectory("MarketWatch_Test_");
        try
        {
            var clock = new FakeClock(new DateTimeOffset(2026, 11, 27, 14, 30, 0, TimeSpan.FromHours(8)));
            var logger = new NullLogger();
            var calendar = new TradingCalendarService();
            var history = new JsonHistoryStore(logger, directory.FullName);
            var settings = new JsonSettingsStore(logger, directory.FullName);
            var rules = DefaultPresets.CreateDefaultReminderRules();
            var legacy = Assert.Single(new ReminderScheduler(clock, calendar).EvaluateTick(rules).RecordsToPersist);
            await history.AppendReminderRecordAsync(legacy);

            var desktop = new TestDesktop();
            var quotes = new QuoteAggregatorService([], clock, logger);
            using var app = new AppStateCoordinator(clock, quotes, calendar, settings, history, desktop, desktop, logger);
            await using (var locked = new FileStream(history.HistoryFilePath, FileMode.Open, FileAccess.Read, FileShare.Delete))
            {
                await Assert.ThrowsAsync<IOException>(() => history.LoadAsync());
                await app.InitializeAsync();
                Assert.False(await app.ClearHistoryAsync());
            }

            Assert.Equal(legacy, Assert.Single((await history.LoadAsync()).ReminderRecords));
            Assert.True(await app.ClearHistoryAsync());
            Assert.Empty((await history.LoadAsync()).ReminderRecords);
            Assert.Contains(legacy.TriggerKey, await history.LoadDedupKeysAsync());
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task LockedDedupFile_KeepsHistoryUntilKeysAreSavedAndLeavesNoTempFiles()
    {
        var directory = Directory.CreateTempSubdirectory("MarketWatch_Test_");
        try
        {
            var clock = new FakeClock(new DateTimeOffset(2026, 11, 27, 14, 30, 0, TimeSpan.FromHours(8)));
            var logger = new NullLogger();
            var calendar = new TradingCalendarService();
            var history = new JsonHistoryStore(logger, directory.FullName);
            var settings = new JsonSettingsStore(logger, directory.FullName);
            var rules = DefaultPresets.CreateDefaultReminderRules();
            var legacy = Assert.Single(new ReminderScheduler(clock, calendar).EvaluateTick(rules).RecordsToPersist);
            await history.AppendReminderRecordAsync(legacy);
            await File.WriteAllTextAsync(history.DedupStateFilePath, """{"entries":[]}""");

            var desktop = new TestDesktop();
            var quotes = new QuoteAggregatorService([], clock, logger);
            using (var app = new AppStateCoordinator(clock, quotes, calendar, settings, history, desktop, desktop, logger))
            {
                await using (var locked = new FileStream(history.DedupStateFilePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                {
                    // Reading still works. Windows rejects File.Replace without FileShare.Delete.
                    await app.InitializeAsync();
                    await app.TriggerImmediateSchedulerCheckAsync();
                    Assert.False(await app.ClearHistoryAsync());
                    Assert.Equal(legacy, Assert.Single((await history.LoadAsync()).ReminderRecords));
                    Assert.Empty(directory.GetFiles("*.tmp"));
                }

                Assert.True(await app.ClearHistoryAsync());
            }

            using var restarted = new AppStateCoordinator(clock, quotes, calendar, settings, history, desktop, desktop, logger);
            await restarted.InitializeAsync();
            await restarted.TriggerImmediateSchedulerCheckAsync();
            Assert.Empty((await history.LoadAsync()).ReminderRecords);
            Assert.Contains(legacy.TriggerKey, await history.LoadDedupKeysAsync());
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task ImportSettings_CorruptNullWatchlist_LeavesLiveAndDiskUnchanged_AndNextStartupSucceeds()
    {
        var directory = Directory.CreateTempSubdirectory("MarketWatch_CorruptImport_");
        try
        {
            var clock = new FakeClock(new DateTimeOffset(2026, 12, 17, 10, 0, 0, TimeSpan.FromHours(8)));
            var logger = new NullLogger();
            var calendar = new TradingCalendarService();
            var history = new JsonHistoryStore(logger, directory.FullName);
            var settingsStore = new JsonSettingsStore(logger, directory.FullName);
            var desktop = new TestDesktop();
            var quotes = new QuoteAggregatorService([], clock, logger);

            using (var app = new AppStateCoordinator(clock, quotes, calendar, settingsStore, history, desktop, desktop, logger))
            {
                await app.InitializeAsync();
                await app.UpdateSettingsAsync(s => s.RefreshIntervalSeconds = 12);

                var badImportPath = Path.Combine(directory.FullName, "corrupt-import.json");
                await File.WriteAllTextAsync(badImportPath, """{"watchlist":[null]}""");

                await Assert.ThrowsAsync<InvalidDataException>(() => app.ImportSettingsAsync(badImportPath));

                // Live coordinator settings remain valid and unchanged
                Assert.Equal(12, app.Settings.RefreshIntervalSeconds);
                Assert.NotEmpty(app.Settings.Watchlist);
                Assert.All(app.Settings.Watchlist, inst => Assert.NotNull(inst));
            }

            // Next startup must load cleanly with WasCorrupted == false and no NullReferenceException
            var diskLoad = await settingsStore.LoadAsync();
            Assert.False(diskLoad.WasCorrupted);
            Assert.Equal(12, diskLoad.Settings.RefreshIntervalSeconds);

            using var restarted = new AppStateCoordinator(clock, quotes, calendar, settingsStore, history, desktop, desktop, logger);
            await restarted.InitializeAsync();
            Assert.NotNull(restarted.InitialLoadResult);
            Assert.False(restarted.InitialLoadResult!.WasCorrupted);
            Assert.Equal(12, restarted.Settings.RefreshIntervalSeconds);
            Assert.NotEmpty(restarted.Settings.Watchlist);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task PriceAlert_DisabledOrDeletedWhileQuoteRefreshInFlight_NeverTriggersAndDoesNotReuseStaleBaseline()
    {
        var directory = Directory.CreateTempSubdirectory("MarketWatch_AlertRace_");
        try
        {
            var clock = new FakeClock(new DateTimeOffset(2026, 12, 17, 10, 0, 0, TimeSpan.FromHours(8)));
            var logger = new NullLogger();
            var calendar = new TradingCalendarService();
            var history = new JsonHistoryStore(logger, directory.FullName);
            var settingsStore = new JsonSettingsStore(logger, directory.FullName);
            var desktop = new TestDesktop();

            var provider = new GatedSinglePriceProvider(clock);
            var quotes = new QuoteAggregatorService([provider], clock, logger);

            using var app = new AppStateCoordinator(clock, quotes, calendar, settingsStore, history, desktop, desktop, logger);
            await app.InitializeAsync();

            var targetInst = app.Settings.Watchlist[0];
            await app.UpdateSettingsAsync(s =>
            {
                s.PriceAlerts =
                [
                    new PriceAlertRule
                    {
                        Id = "disable-in-flight",
                        InstrumentId = targetInst.Id,
                        InstrumentName = targetInst.Name,
                        Metric = AlertMetric.Price,
                        Direction = AlertDirection.CrossAbove,
                        Threshold = 100m,
                        CooldownMinutes = 5,
                        IsEnabled = true
                    },
                    new PriceAlertRule
                    {
                        Id = "delete-in-flight",
                        InstrumentId = targetInst.Id,
                        InstrumentName = targetInst.Name,
                        Metric = AlertMetric.Price,
                        Direction = AlertDirection.CrossAbove,
                        Threshold = 100m,
                        CooldownMinutes = 5,
                        IsEnabled = true
                    }
                ];
            });

            var popups = new List<PriceAlertRecord>();
            app.PriceAlertTriggered += rec => popups.Add(rec);

            // Refresh 1: establish baseline 94
            provider.NextPrice = 94m;
            await app.RefreshQuotesAsync();
            Assert.Empty(popups);

            // Refresh 2: suspend mid-request while price rises to 106
            clock.Advance(TimeSpan.FromSeconds(15));
            provider.ArmGate(106m);
            var inFlightRefresh = app.RefreshQuotesAsync();
            await provider.CallStarted!.Task;

            // User disables rule 1 and deletes rule 2 before the quote response returns
            await app.UpdateSettingsAsync(s =>
            {
                s.PriceAlerts[0].IsEnabled = false;
                s.PriceAlerts.RemoveAt(1);
            });

            provider.ReleaseGate();
            await inFlightRefresh;

            Assert.Empty(popups);
            var hist = await history.LoadAsync();
            Assert.Empty(hist.PriceAlertRecords);

            // Re-enable rule 1 while price is already 106 -> MUST NOT falsely trigger using old baseline 94!
            await app.UpdateSettingsAsync(s => s.PriceAlerts[0].IsEnabled = true);
            clock.Advance(TimeSpan.FromSeconds(15));
            provider.NextPrice = 106m;
            await app.RefreshQuotesAsync();

            Assert.Empty(popups);
            Assert.Empty((await history.LoadAsync()).PriceAlertRecords);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    private sealed class GatedSinglePriceProvider(FakeClock clock) : IQuoteProvider
    {
        private TaskCompletionSource<bool>? _gate;
        public TaskCompletionSource<bool>? CallStarted { get; private set; }
        public decimal NextPrice { get; set; } = 94m;

        public string Name => "Tencent";
        public ProviderCapabilities Capabilities => ProviderCapabilities.BatchQuotes;

        public void ArmGate(decimal nextPrice)
        {
            NextPrice = nextPrice;
            CallStarted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            _gate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        public void ReleaseGate() => _gate?.TrySetResult(true);

        public async Task<IReadOnlyDictionary<InstrumentId, Quote>> GetQuotesAsync(IReadOnlyList<Instrument> instruments, CancellationToken ct = default)
        {
            var gate = _gate;
            if (gate is not null)
            {
                CallStarted?.TrySetResult(true);
                await gate.Task.WaitAsync(ct);
                _gate = null;
            }

            var now = clock.UtcNow;
            var dict = new Dictionary<InstrumentId, Quote>();
            foreach (var inst in instruments)
            {
                dict[inst.Id] = new Quote
                {
                    InstrumentId = inst.Id,
                    Name = inst.Name,
                    LastPrice = NextPrice,
                    ChangePercent = 0m,
                    QuoteTime = now.AddSeconds(-2),
                    ReceivedAt = now,
                    Source = Name,
                    MarketStatus = MarketStatus.Trading,
                    DelayStatus = DelayStatus.NearRealtime
                };
            }
            return dict;
        }

        public Task<IReadOnlyList<SearchResultItem>> SearchAsync(string query, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<SearchResultItem>>([]);
        public Task<IntradaySeries> GetIntradayAsync(Instrument instrument, CancellationToken ct = default) =>
            Task.FromResult(new IntradaySeries { InstrumentId = instrument.Id, Source = Name, IsSupported = false });
    }

    private sealed class TestDesktop : IAutoStartService, ISessionStateProvider
    {
        public bool IsSessionLocked => false;
        public bool IsEnabled() => false;
        public void SetEnabled(bool enabled) { }
        public event Action? SessionUnlocked { add { } remove { } }
    }
}
#endif
