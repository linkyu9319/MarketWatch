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

public sealed class AutoStartServiceTests
{
    [Fact]
    public void TryExtractExecutablePath_HandlesQuotedSpacesAndUnquotedCommands()
    {
        Assert.Equal(
            @"C:\github\MarketWatch\publish\v1.3.5\MarketWatch.exe",
            WindowsAutoStartService.TryExtractExecutablePath("\"C:\\github\\MarketWatch\\publish\\v1.3.5\\MarketWatch.exe\" --minimized"));

        Assert.Equal(
            @"C:\Program Files\Market Watch\MarketWatch.exe",
            WindowsAutoStartService.TryExtractExecutablePath("\"C:\\Program Files\\Market Watch\\MarketWatch.exe\" --minimized"));

        Assert.Equal(
            @"C:\Tools\MarketWatch.exe",
            WindowsAutoStartService.TryExtractExecutablePath(@"C:\Tools\MarketWatch.exe --minimized"));

        Assert.Null(WindowsAutoStartService.TryExtractExecutablePath(""));
        Assert.Null(WindowsAutoStartService.TryExtractExecutablePath("   "));
    }

    [Fact]
    public void IsEnabled_ReturnsFalse_WhenRegisteredExeIsDeleted_OrDisabledByTaskManager()
    {
        var runValue = "\"C:\\github\\MarketWatch\\publish\\v1.0.8\\MarketWatch.exe\" --minimized";
        byte[]? approved = null;
        var existingFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            @"C:\github\MarketWatch\publish\v1.3.5\MarketWatch.exe"
        };

        var svc = new WindowsAutoStartService(
            new NullLogger(),
            () => @"C:\github\MarketWatch\publish\v1.3.5\MarketWatch.exe",
            p => existingFiles.Contains(p),
            () => runValue,
            v => runValue = v ?? "",
            () => approved,
            v => approved = v);

        // Deleted v1.0.8 path MUST NOT report as enabled
        Assert.False(svc.IsEnabled());

        // Point to an existing EXE -> enabled
        runValue = "\"C:\\github\\MarketWatch\\publish\\v1.3.5\\MarketWatch.exe\" --minimized";
        Assert.True(svc.IsEnabled());

        // Disabled in Windows 10/11 Task Manager (StartupApproved first byte 0x03) -> MUST report false
        approved = [0x03, 0x00, 0x00, 0x00, 0x1D, 0x21, 0x17, 0x0A, 0x98, 0xDA, 0xDB, 0x01];
        Assert.False(svc.IsEnabled());

        // Enabled in Task Manager (0x02) -> reports true
        approved = [0x02, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00];
        Assert.True(svc.IsEnabled());
    }

    [Fact]
    public void EnsureSyncedWithCurrentExecutable_RepairsDeletedOrMovedPath_AndRespectsTaskManagerDisable()
    {
        var currentExe = @"C:\github\MarketWatch\publish\v1.3.5\MarketWatch.exe";
        var oldExistingExe = @"C:\github\MarketWatch\publish\v1.3.1\MarketWatch.exe";
        string? runValue = "\"C:\\github\\MarketWatch\\publish\\v1.0.8\\MarketWatch.exe\" --minimized";
        byte[]? approved = null;
        var existingFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { currentExe, oldExistingExe };

        var svc = new WindowsAutoStartService(
            new NullLogger(),
            () => currentExe,
            p => existingFiles.Contains(p),
            () => runValue,
            v => runValue = v,
            () => approved,
            v => approved = v);

        // 1. User settings preferred auto-start, registry pointed to deleted v1.0.8 -> self-heals to v1.3.5!
        Assert.True(svc.EnsureSyncedWithCurrentExecutable(preferredEnabled: true));
        Assert.Equal($"\"{currentExe}\" --minimized", runValue);
        Assert.True(svc.IsEnabled());

        // 2. Registry points to an older still-existing v1.3.1 while running v1.3.5 -> refreshes to v1.3.5!
        runValue = $"\"{oldExistingExe}\" --minimized";
        Assert.True(svc.EnsureSyncedWithCurrentExecutable(preferredEnabled: false));
        Assert.Equal($"\"{currentExe}\" --minimized", runValue);

        // 3. Task Manager explicitly disabled auto-start -> startup sync MUST respect OS setting
        approved = [0x03, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00];
        Assert.False(svc.EnsureSyncedWithCurrentExecutable(preferredEnabled: true));
        Assert.False(svc.IsEnabled());

        // 4. Explicit user re-enable in Settings -> writes Run AND re-enables StartupApproved (0x02)
        svc.SetEnabled(true);
        Assert.NotNull(approved);
        Assert.Equal(0x02, approved![0]);
        Assert.True(svc.IsEnabled());

        // 5. Explicit user disable -> deletes Run value
        svc.SetEnabled(false);
        Assert.Null(runValue);
        Assert.False(svc.IsEnabled());
    }

    [Fact]
    public void AutoStartService_NeverRegistersDotnetOrTesthostProcesses()
    {
        string? runValue = null;
        var dotnetPath = @"C:\Users\yunko\.dotnet\dotnet.exe";
        var svc = new WindowsAutoStartService(
            new NullLogger(),
            () => dotnetPath,
            _ => true,
            () => runValue,
            v => runValue = v,
            () => null,
            _ => { });

        Assert.False(svc.EnsureSyncedWithCurrentExecutable(preferredEnabled: true));
        Assert.Null(runValue);
        Assert.Throws<InvalidOperationException>(() => svc.SetEnabled(true));
    }

    [Fact]
    public async Task ImportSettings_PreservesLocalAutoStartPreference_AcrossOffOnTaskManagerAndMovedExeRestart()
    {
        var dir = Directory.CreateTempSubdirectory("mw-autostart-import-");
        try
        {
            var currentExe = @"C:\github\MarketWatch\publish\v1.4.1\MarketWatch.exe";
            var oldDeletedExe = @"C:\github\MarketWatch\publish\v1.3.0\MarketWatch.exe";
            var existingFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { currentExe };
            string? runValue = null;
            byte[]? approved = null;

            WindowsAutoStartService CreateMockAutoStart() => new(
                new NullLogger(),
                () => currentExe,
                p => existingFiles.Contains(p),
                () => runValue,
                v => runValue = v,
                () => approved,
                v => approved = v);

            var clock = new FakeClock(new DateTimeOffset(2026, 12, 17, 10, 0, 0, TimeSpan.FromHours(8)));
            var logger = new NullLogger();
            var calendar = new TradingCalendarService();
            var settingsStore = new JsonSettingsStore(logger, dir.FullName);
            var historyStore = new JsonHistoryStore(logger, dir.FullName);
            var quotes = new QuoteAggregatorService([], clock, logger);
            var session = new StubSessionState();

            // 1. Machine has auto-start OFF; import a config with AutoStartEnabled = true
            var trueExport = Path.Combine(dir.FullName, "export-autostart-true.json");
            var exportedTrue = DefaultPresets.CreateDefaultSettings();
            exportedTrue.AutoStartEnabled = true;
            exportedTrue.ThemeMode = ThemeMode.Light;
            await settingsStore.ExportAsync(exportedTrue, trueExport);

            var mockAutoStartOff = CreateMockAutoStart();
            using (var app = new AppStateCoordinator(clock, quotes, calendar, settingsStore, historyStore, mockAutoStartOff, session, logger))
            {
                await app.InitializeAsync();
                Assert.False(app.Settings.AutoStartEnabled);
                Assert.Null(runValue);

                var applied = await app.ImportSettingsAsync(trueExport);
                Assert.Equal(ThemeMode.Light, applied.ThemeMode);
                Assert.False(applied.AutoStartEnabled);
                Assert.False(app.Settings.AutoStartEnabled);
                Assert.False(mockAutoStartOff.IsEnabled());
                Assert.Null(runValue);
            }

            // Disk persisted AutoStartEnabled = false; restarting must NOT create Run entry!
            Assert.False((await settingsStore.LoadAsync()).Settings.AutoStartEnabled);
            using (var restartedOff = new AppStateCoordinator(clock, quotes, calendar, settingsStore, historyStore, CreateMockAutoStart(), session, logger))
            {
                await restartedOff.InitializeAsync();
                Assert.False(restartedOff.Settings.AutoStartEnabled);
                Assert.Null(runValue);
            }

            // 2. Reverse: Machine has auto-start ON; import a config with AutoStartEnabled = false -> stays ON!
            var falseExport = Path.Combine(dir.FullName, "export-autostart-false.json");
            var exportedFalse = DefaultPresets.CreateDefaultSettings();
            exportedFalse.AutoStartEnabled = false;
            exportedFalse.ThemeMode = ThemeMode.Dark;
            await settingsStore.ExportAsync(exportedFalse, falseExport);

            runValue = $"\"{currentExe}\" --minimized";
            var mockAutoStartOn = CreateMockAutoStart();
            using (var appOn = new AppStateCoordinator(clock, quotes, calendar, settingsStore, historyStore, mockAutoStartOn, session, logger))
            {
                await appOn.InitializeAsync();
                Assert.True(appOn.Settings.AutoStartEnabled);

                var applied = await appOn.ImportSettingsAsync(falseExport);
                Assert.Equal(ThemeMode.Dark, applied.ThemeMode);
                Assert.True(applied.AutoStartEnabled);
                Assert.True(mockAutoStartOn.IsEnabled());
            }

            Assert.True((await settingsStore.LoadAsync()).Settings.AutoStartEnabled);
            using (var restartedOn = new AppStateCoordinator(clock, quotes, calendar, settingsStore, historyStore, CreateMockAutoStart(), session, logger))
            {
                await restartedOn.InitializeAsync();
                Assert.True(restartedOn.Settings.AutoStartEnabled);
                Assert.Equal($"\"{currentExe}\" --minimized", runValue);
            }

            // 3. Task Manager disabled (StartupApproved 0x03); import AutoStartEnabled = true -> stays disabled and never re-enables!
            approved = [0x03, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00];
            using (var appTmDisabled = new AppStateCoordinator(clock, quotes, calendar, settingsStore, historyStore, CreateMockAutoStart(), session, logger))
            {
                await appTmDisabled.InitializeAsync();
                Assert.False(appTmDisabled.Settings.AutoStartEnabled);

                var applied = await appTmDisabled.ImportSettingsAsync(trueExport);
                Assert.False(applied.AutoStartEnabled);
            }

            using (var restartedTm = new AppStateCoordinator(clock, quotes, calendar, settingsStore, historyStore, CreateMockAutoStart(), session, logger))
            {
                await restartedTm.InitializeAsync();
                Assert.False(restartedTm.Settings.AutoStartEnabled);
                Assert.Equal(0x03, approved[0]);
            }

            // 4. Preserved behavior: when user actually enabled auto-start and EXE moved/deleted, restart self-heals Run path!
            approved = null;
            runValue = $"\"{oldDeletedExe}\" --minimized";
            var enabledOnDisk = (await settingsStore.LoadAsync()).Settings;
            enabledOnDisk.AutoStartEnabled = true;
            await settingsStore.SaveAsync(enabledOnDisk);

            using (var restartedHeal = new AppStateCoordinator(clock, quotes, calendar, settingsStore, historyStore, CreateMockAutoStart(), session, logger))
            {
                await restartedHeal.InitializeAsync();
                Assert.True(restartedHeal.Settings.AutoStartEnabled);
                Assert.Equal($"\"{currentExe}\" --minimized", runValue);
            }
        }
        finally
        {
            dir.Delete(recursive: true);
        }
    }

    private sealed class StubSessionState : ISessionStateProvider
    {
        public bool IsSessionLocked => false;
        public event Action? SessionUnlocked { add { } remove { } }
    }
}
#endif
