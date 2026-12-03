#if WINDOWS
using MarketWatch.App.Services;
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
}
#endif
