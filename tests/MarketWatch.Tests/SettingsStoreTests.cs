using MarketWatch.Core.Models;
using MarketWatch.Core.Services;
using MarketWatch.Infrastructure.Storage;
using Xunit;

namespace MarketWatch.Tests;

public sealed class SettingsStoreTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), "MarketWatch_Test_" + Guid.NewGuid().ToString("N"));

    [Fact]
    public async Task SaveAndReload_PersistsWatchlistAndReminderRulesAtomically()
    {
        var store = new JsonSettingsStore(new NullLogger(), _tempDir);
        var loaded = await store.LoadAsync();
        Assert.False(loaded.WasCorrupted);
        Assert.Equal(5, loaded.Settings.Watchlist.Count);
        Assert.Equal(3, loaded.Settings.ReminderRules.Count);

        loaded.Settings.ThemeMode = ThemeMode.Light;
        loaded.Settings.RefreshIntervalSeconds = 15;
        loaded.Settings.ReminderRules[0].TriggerTime = new TimeOnly(14, 25);
        await store.SaveAsync(loaded.Settings);

        var reloaded = await store.LoadAsync();
        Assert.Equal(ThemeMode.Light, reloaded.Settings.ThemeMode);
        Assert.Equal(15, reloaded.Settings.RefreshIntervalSeconds);
        Assert.Equal(new TimeOnly(14, 25), reloaded.Settings.ReminderRules[0].TriggerTime);
    }

    [Fact]
    public async Task CorruptConfigFile_BacksUpAndFallsBackToDefaults()
    {
        Directory.CreateDirectory(_tempDir);
        var store = new JsonSettingsStore(new NullLogger(), _tempDir);
        await File.WriteAllTextAsync(store.SettingsFilePath, "{ CORRUPTED JSON :::");

        var result = await store.LoadAsync();
        Assert.True(result.WasCorrupted);
        Assert.NotNull(result.BackupFilePath);
        Assert.True(File.Exists(result.BackupFilePath));
        Assert.Equal(5, result.Settings.Watchlist.Count);
        Assert.Equal(3, result.Settings.ReminderRules.Count);
    }

    [Fact]
    public async Task ExportAndImport_RoundTripsCleanly()
    {
        var store = new JsonSettingsStore(new NullLogger(), _tempDir);
        var settings = DefaultPresets.CreateDefaultSettings();
        settings.ColorScheme = ColorScheme.InternationalGreenUpRedDown;
        settings.CustomHolidayDates.Add(new DateOnly(2026, 12, 25));

        var exportFile = Path.Combine(_tempDir, "exported.json");
        await store.ExportAsync(settings, exportFile);

        var imported = await store.ImportAsync(exportFile);
        Assert.Equal(ColorScheme.InternationalGreenUpRedDown, imported.ColorScheme);
        Assert.Contains(new DateOnly(2026, 12, 25), imported.CustomHolidayDates);
    }

    [Fact]
    public async Task HistoryClear_PreservesRestartDeduplicationState()
    {
        var historyStore = new JsonHistoryStore(new NullLogger(), _tempDir);
        var rec = new ReminderTriggerRecord
        {
            TriggerKey = "hstech-1430|2026-11-27|14:30",
            RuleId = "hstech-1430",
            RuleName = "恒生科技基金交易提醒",
            BusinessDate = new DateOnly(2026, 11, 27),
            ScheduledTime = new TimeOnly(14, 30),
            TriggeredAt = DateTimeOffset.UtcNow,
            Status = ReminderTriggerStatus.Triggered
        };

        await historyStore.RecordDedupKeysAsync([rec]);
        await historyStore.AppendReminderRecordAsync(rec);

        // User clears visible history
        await historyStore.ClearAsync();
        var visible = await historyStore.LoadAsync();
        Assert.Empty(visible.ReminderRecords);

        // Independent dedup keys MUST survive restart!
        var dedupKeys = await historyStore.LoadDedupKeysAsync();
        Assert.Contains(rec.TriggerKey, dedupKeys);
    }

    [Fact]
    public async Task ImportConfig_RejectsInvalidReminderRuleWhereTriggerNotBeforeCutoff()
    {
        var store = new JsonSettingsStore(new NullLogger(), _tempDir);
        var settings = DefaultPresets.CreateDefaultSettings();
        settings.ReminderRules[0].TriggerTime = new TimeOnly(15, 5);
        settings.ReminderRules[0].CutoffTime = new TimeOnly(15, 0);

        var badFile = Path.Combine(_tempDir, "invalid-rule.json");
        await store.ExportAsync(settings, badFile);

        await Assert.ThrowsAsync<InvalidDataException>(() => store.ImportAsync(badFile));
    }

    [Fact]
    public async Task LegacyHistoryOnlyUpgrade_MigratesKeysToDedupStoreBeforeClear()
    {
        var historyStore = new JsonHistoryStore(new NullLogger(), _tempDir);
        var rec = new ReminderTriggerRecord
        {
            TriggerKey = "hstech-1430|2026-11-27|14:30",
            RuleId = "hstech-1430",
            RuleName = "恒生科技基金交易提醒",
            BusinessDate = new DateOnly(2026, 11, 27),
            ScheduledTime = new TimeOnly(14, 30),
            TriggeredAt = DateTimeOffset.UtcNow,
            Status = ReminderTriggerStatus.Triggered
        };

        // Simulate legacy v1.0.0/v1.0.1 state: ONLY history.json exists (trigger-state.json does not)
        await historyStore.AppendReminderRecordAsync(rec);
        Assert.Empty(await historyStore.LoadDedupKeysAsync());

        // Simulate startup migration
        var legacy = await historyStore.LoadAsync();
        await historyStore.RecordDedupKeysAsync(legacy.ReminderRecords);

        // User clears history -> migrated dedup key MUST survive!
        await historyStore.ClearAsync();
        Assert.Contains(rec.TriggerKey, await historyStore.LoadDedupKeysAsync());
    }

    [Fact]
    public async Task ImportConfig_WithNullCollectionElements_RejectsWithoutTouchingExistingSettingsFile()
    {
        var store = new JsonSettingsStore(new NullLogger(), _tempDir);
        var valid = DefaultPresets.CreateDefaultSettings();
        valid.ThemeMode = ThemeMode.Light;
        valid.RefreshIntervalSeconds = 18;
        await store.SaveAsync(valid);
        var originalJson = await File.ReadAllTextAsync(store.SettingsFilePath);

        string[] malformedPayloads =
        [
            """{"watchlist":[null]}""",
            """{"activeFunds":[null]}""",
            """{"activeFunds":[{"name":"测试基","holdings":[null]}]}""",
            """{"reminderRules":[null]}""",
            """{"priceAlerts":[null]}"""
        ];

        for (var i = 0; i < malformedPayloads.Length; i++)
        {
            var badFile = Path.Combine(_tempDir, $"bad-{i}.json");
            await File.WriteAllTextAsync(badFile, malformedPayloads[i]);
            await Assert.ThrowsAsync<InvalidDataException>(() => store.ImportAsync(badFile));
        }

        // Original settings.json must remain byte-for-byte untouched
        Assert.Equal(originalJson, await File.ReadAllTextAsync(store.SettingsFilePath));
        var reloaded = await store.LoadAsync();
        Assert.False(reloaded.WasCorrupted);
        Assert.Equal(ThemeMode.Light, reloaded.Settings.ThemeMode);
        Assert.Equal(18, reloaded.Settings.RefreshIntervalSeconds);
    }

    [Fact]
    public async Task LoadAsync_NullWatchlistElementOnDisk_TriggersBackupAndRecovery_WhileTransientIoErrorPropagates()
    {
        Directory.CreateDirectory(_tempDir);
        var store = new JsonSettingsStore(new NullLogger(), _tempDir);
        await File.WriteAllTextAsync(store.SettingsFilePath, """{"watchlist":[null]}""");

        var recovered = await store.LoadAsync();
        Assert.True(recovered.WasCorrupted);
        Assert.NotNull(recovered.BackupFilePath);
        Assert.True(File.Exists(recovered.BackupFilePath));
        Assert.NotEmpty(recovered.Settings.Watchlist);
        Assert.All(recovered.Settings.Watchlist, inst => Assert.NotNull(inst));
        _ = recovered.Settings.Clone();

        // Transient file lock IOException must NOT be misclassified as corruption or overwrite settings.json
        var backupsBefore = Directory.GetFiles(_tempDir, "settings.corrupt.*.json").Length;
        await using (new FileStream(store.SettingsFilePath, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            await Assert.ThrowsAsync<IOException>(() => store.LoadAsync());
        }
        var backupsAfter = Directory.GetFiles(_tempDir, "settings.corrupt.*.json").Length;
        Assert.Equal(backupsBefore, backupsAfter);
    }

    [Fact]
    public async Task ImportConfig_LegacyMinimalJsonMissingNewFields_NormalizesCleanly()
    {
        Directory.CreateDirectory(_tempDir);
        var store = new JsonSettingsStore(new NullLogger(), _tempDir);
        var legacyFile = Path.Combine(_tempDir, "legacy.json");
        await File.WriteAllTextAsync(legacyFile, """
        {
          "refreshIntervalSeconds": 15,
          "primaryProvider": "",
          "watchlist": [
            { "id": "CN:Index:000001", "name": "上证指数" }
          ]
        }
        """);

        var imported = await store.ImportAsync(legacyFile);
        Assert.Equal(15, imported.RefreshIntervalSeconds);
        Assert.Equal("Eastmoney", imported.PrimaryProvider);
        Assert.Equal(new TimeOnly(14, 40), imported.SwingClosingReminderTime);
        var inst = Assert.Single(imported.Watchlist);
        Assert.Equal("000001", inst.DisplayCode);
        Assert.NotNull(imported.ReminderRules);
        Assert.NotNull(imported.ActiveFunds);
        Assert.NotNull(imported.PriceAlerts);
        _ = imported.Clone();
    }

    [Fact]
    public async Task ExtremeLastAddPositionDate_RejectedOnImport_RecoveredOnDiskLoad_AndNeverCrashesCalculator()
    {
        // Calculation layer must never throw ArgumentOutOfRangeException on extreme/unrepresentable dates
        Assert.Null(FundSwingCalculator.EvaluateSevenDayFeeFree(new DateOnly(9999, 12, 31), new DateOnly(2026, 12, 17)));
        Assert.Null(FundSwingCalculator.EvaluateSevenDayFeeFree(new DateOnly(9999, 12, 25), new DateOnly(2026, 12, 17)));
        Assert.Null(FundSwingCalculator.EvaluateSevenDayFeeFree(new DateOnly(1800, 1, 1), new DateOnly(2026, 12, 17)));

        var store = new JsonSettingsStore(new NullLogger(), _tempDir);
        var valid = DefaultPresets.CreateDefaultSettings();
        valid.RefreshIntervalSeconds = 22;
        await store.SaveAsync(valid);
        var originalJson = await File.ReadAllTextAsync(store.SettingsFilePath);

        string[] extremePayloads =
        [
            """{"watchlist":[{"id":"CN:INDEX:000001","lastAddPositionDate":"9999-12-31"}]}""",
            """{"activeFunds":[{"name":"极端日期基","lastAddPositionDate":"9999-12-31","holdings":[]}]}"""
        ];

        for (var i = 0; i < extremePayloads.Length; i++)
        {
            var badFile = Path.Combine(_tempDir, $"extreme-date-{i}.json");
            await File.WriteAllTextAsync(badFile, extremePayloads[i]);
            await Assert.ThrowsAsync<InvalidDataException>(() => store.ImportAsync(badFile));
        }

        // Original settings.json remains byte-for-byte intact
        Assert.Equal(originalJson, await File.ReadAllTextAsync(store.SettingsFilePath));

        // Pre-existing corrupt disk file with 9999-12-31 triggers backup + fallback recovery
        await File.WriteAllTextAsync(store.SettingsFilePath, extremePayloads[0]);
        var recovered = await store.LoadAsync();
        Assert.True(recovered.WasCorrupted);
        Assert.NotNull(recovered.BackupFilePath);
        Assert.True(File.Exists(recovered.BackupFilePath));
        Assert.All(recovered.Settings.Watchlist, inst =>
            Assert.True(!inst.LastAddPositionDate.HasValue || FundSwingCalculator.IsValidAddPositionDate(inst.LastAddPositionDate.Value)));
    }

    [Fact]
    public async Task ExtremeNumericAnchorOrNav_RejectedOnImport_RecoveredOnDiskLoad_AndNeverOverflowsCalculator()
    {
        // Calculation layer must never throw OverflowException on extreme tiny/huge anchor values
        var tinyEval = FundSwingCalculator.EvaluatePriceSwing(2.6m, 1e-27m, -5m, 5m);
        Assert.Equal(SwingSignalState.None, tinyEval.Signal);
        var hugeEval = FundSwingCalculator.EvaluatePriceSwing(decimal.MaxValue, 1m, -5m, 5m);
        Assert.Equal(SwingSignalState.None, hugeEval.Signal);

        var store = new JsonSettingsStore(new NullLogger(), _tempDir);
        var valid = DefaultPresets.CreateDefaultSettings();
        valid.RefreshIntervalSeconds = 16;
        await store.SaveAsync(valid);
        var originalJson = await File.ReadAllTextAsync(store.SettingsFilePath);

        string[] invalidPayloads =
        [
            """{"activeFunds":[{"name":"极小锚点基","anchorNav":1e-27,"lastConfirmedNav":2.6,"holdings":[]}]}""",
            """{"watchlist":[{"id":"CN:INDEX:000001","anchorPrice":1e-27}]}""",
            """{"activeFunds":[{"name":"越界阈值基","buyThresholdPercent":-99999,"holdings":[]}]}"""
        ];

        for (var i = 0; i < invalidPayloads.Length; i++)
        {
            var badFile = Path.Combine(_tempDir, $"extreme-num-{i}.json");
            await File.WriteAllTextAsync(badFile, invalidPayloads[i]);
            await Assert.ThrowsAsync<InvalidDataException>(() => store.ImportAsync(badFile));
        }

        Assert.Equal(originalJson, await File.ReadAllTextAsync(store.SettingsFilePath));

        // Corrupt settings.json on disk with 1e-27 anchor triggers backup + recovery (WasCorrupted == true)
        await File.WriteAllTextAsync(store.SettingsFilePath, invalidPayloads[0]);
        var recovered = await store.LoadAsync();
        Assert.True(recovered.WasCorrupted);
        Assert.NotNull(recovered.BackupFilePath);
        Assert.True(File.Exists(recovered.BackupFilePath));
        Assert.All(recovered.Settings.ActiveFunds, f =>
            Assert.True(!f.AnchorNav.HasValue || FundSwingCalculator.IsValidPriceOrNav(f.AnchorNav.Value)));
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempDir))
                Directory.Delete(_tempDir, recursive: true);
        }
        catch { }
    }
}
