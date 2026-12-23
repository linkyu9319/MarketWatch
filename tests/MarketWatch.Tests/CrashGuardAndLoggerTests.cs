using System.Xml.Linq;
using MarketWatch.Core.Services;
using MarketWatch.Infrastructure.Logging;
using Xunit;

namespace MarketWatch.Tests;

public sealed class CrashGuardAndLoggerTests : IDisposable
{
    private readonly DirectoryInfo _tempDir = Directory.CreateTempSubdirectory("mw-log-guard-");

    private sealed class SyntheticStackException(string message, string stackTrace) : Exception(message)
    {
        public override string StackTrace => stackTrace;
    }

    [Fact]
    public void UiExceptionStormGuard_AllowsSpacedTransientErrors_AndTripsFastOnRenderLoop()
    {
        var guard = new UiExceptionStormGuard(
            window: TimeSpan.FromSeconds(5),
            maxExceptionsInWindow: 8,
            maxRenderLoopExceptionsInWindow: 3);

        var t0 = new DateTimeOffset(2026, 12, 23, 6, 21, 41, TimeSpan.Zero);

        // Isolated transient UI errors spaced > 5s apart must never abort the app
        for (var i = 0; i < 12; i++)
        {
            var disp = guard.Record(new InvalidOperationException("transient"), t0.AddSeconds(i * 6), out _);
            Assert.Equal(UiExceptionDisposition.HandleAndLog, disp);
        }
        Assert.False(guard.IsTripped);

        // Repeated DirectWrite / WPF layout exception must trip on the 3rd frame within 5s
        var fontLoopEx = new SyntheticStackException(
            "Unable to find the specified file.",
            """
               at MS.Internal.Text.TextInterface.Font.AddFontFaceToCache()
               at System.Windows.Controls.TextBlock.MeasureOverride(Size constraint)
               at System.Windows.ContextLayoutManager.UpdateLayout()
               at System.Windows.Media.MediaContext.RenderMessageHandler(Object resizedCompositionTarget)
            """);

        Assert.True(UiExceptionStormGuard.IsWpfRenderOrLayoutPipelineException(fontLoopEx));

        var burstStart = t0.AddMinutes(5);
        Assert.Equal(UiExceptionDisposition.HandleAndLog, guard.Record(fontLoopEx, burstStart, out var c1));
        Assert.Equal(1, c1);
        Assert.Equal(UiExceptionDisposition.HandleAndLog, guard.Record(fontLoopEx, burstStart.AddMilliseconds(16), out var c2));
        Assert.Equal(2, c2);
        Assert.Equal(UiExceptionDisposition.AbortProcessAsFatalStorm, guard.Record(fontLoopEx, burstStart.AddMilliseconds(32), out var c3));
        Assert.Equal(3, c3);
        Assert.True(guard.IsTripped);

        // Subsequent re-entrant frames while tearing down must not log again
        Assert.Equal(UiExceptionDisposition.AlreadyAborting, guard.Record(fontLoopEx, burstStart.AddMilliseconds(48), out _));
    }

    [Fact]
    public void UiExceptionStormGuard_TripsOnGeneralExceptionStormWithinWindow()
    {
        var guard = new UiExceptionStormGuard(
            window: TimeSpan.FromSeconds(5),
            maxExceptionsInWindow: 5,
            maxRenderLoopExceptionsInWindow: 3);

        var t0 = new DateTimeOffset(2026, 12, 23, 6, 30, 0, TimeSpan.Zero);
        for (var i = 0; i < 4; i++)
        {
            Assert.Equal(UiExceptionDisposition.HandleAndLog, guard.Record(new InvalidOperationException($"err-{i}"), t0.AddMilliseconds(i * 100), out _));
        }

        Assert.Equal(UiExceptionDisposition.AbortProcessAsFatalStorm, guard.Record(new InvalidOperationException("err-4"), t0.AddMilliseconds(400), out var count));
        Assert.Equal(5, count);
        Assert.Equal(UiExceptionDisposition.AlreadyAborting, guard.Record(new InvalidOperationException("err-5"), t0.AddMilliseconds(500), out _));
    }

    [Fact]
    public void RollingFileLogger_ThrottlesIdenticalErrorStorm_AndFlushesSummary()
    {
        var now = new DateTimeOffset(2026, 12, 23, 14, 21, 41, TimeSpan.FromHours(8));
        var logger = new RollingFileLogger(
            logDirectory: _tempDir.FullName,
            maxFileBytes: 64 * 1024,
            retentionDays: 7,
            maxFiles: 5,
            maxTotalBytes: 256 * 1024,
            duplicateSuppressWindow: TimeSpan.FromSeconds(5),
            nowProvider: () => now);

        var ex = new FileNotFoundException("Unable to find the specified file.");
        for (var i = 0; i < 500; i++)
        {
            now = now.AddMilliseconds(5);
            logger.Error("UnhandledUI", "Unhandled UI exception", ex);
        }

        var logPath = Path.Combine(_tempDir.FullName, "marketwatch-20261223.log");
        Assert.True(File.Exists(logPath));
        var contentDuringStorm = File.ReadAllText(logPath);
        Assert.Single(contentDuringStorm.Split("[ERROR] [UnhandledUI]", StringSplitOptions.None).Skip(1));

        // After the 5s window expires (or a distinct error arrives), logger emits suppressed count summary
        now = now.AddSeconds(6);
        logger.Error("UnhandledUI", "Fatal storm shutdown", ex);

        var contentAfter = File.ReadAllText(logPath);
        Assert.Contains("[WARN] [LogThrottle] Suppressed 499 repeated [ERROR] [UnhandledUI] log(s): Unhandled UI exception", contentAfter);
        Assert.Contains("Fatal storm shutdown", contentAfter);
    }

    [Fact]
    public void RollingFileLogger_EnforcesMaxFilesAndTotalBytesQuotaUnderHeavyRotation()
    {
        var now = new DateTimeOffset(2026, 12, 23, 14, 25, 0, TimeSpan.FromHours(8));
        const int maxFiles = 4;
        const long maxFileBytes = 512;
        const long maxTotalBytes = 2500;

        var logger = new RollingFileLogger(
            logDirectory: _tempDir.FullName,
            maxFileBytes: maxFileBytes,
            retentionDays: 7,
            maxFiles: maxFiles,
            maxTotalBytes: maxTotalBytes,
            duplicateSuppressWindow: TimeSpan.Zero,
            nowProvider: () => now);

        var payload = new string('X', 320);
        for (var i = 0; i < 40; i++)
        {
            now = now.AddMilliseconds(10);
            logger.Info("Stress", $"entry-{i:D3}-{payload}");
        }

        var files = _tempDir.GetFiles("marketwatch-*.log");
        Assert.InRange(files.Length, 1, maxFiles);
        Assert.True(files.Sum(f => f.Length) <= maxTotalBytes, $"Expected total bytes <= {maxTotalBytes}, actual = {files.Sum(f => f.Length)}");
        Assert.Contains(files, f => f.Name == "marketwatch-20261223.log");
    }

    [Fact]
    public void SharedStyles_UsesNativeSystemFontsOnly_WithoutStoreManagedCascadia()
    {
        // Locate repository SharedStyles.xaml relative to test bin directory
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        string? stylesPath = null;
        while (dir is not null)
        {
            var candidate = Path.Combine(dir.FullName, "src", "MarketWatch.App", "Themes", "SharedStyles.xaml");
            if (File.Exists(candidate))
            {
                stylesPath = candidate;
                break;
            }
            dir = dir.Parent;
        }

        Assert.NotNull(stylesPath);
        var doc = XDocument.Load(stylesPath!);
        var fontValues = doc.Descendants()
            .Where(e => e.Name.LocalName == "FontFamily")
            .Select(e => e.Value)
            .ToList();

        Assert.NotEmpty(fontValues);
        Assert.All(fontValues, v => Assert.DoesNotContain("Cascadia", v, StringComparison.OrdinalIgnoreCase));
        Assert.Contains(fontValues, v => v.Contains("Consolas", StringComparison.OrdinalIgnoreCase));
    }

    public void Dispose()
    {
        try
        {
            if (_tempDir.Exists)
                _tempDir.Delete(recursive: true);
        }
        catch { }
    }
}
