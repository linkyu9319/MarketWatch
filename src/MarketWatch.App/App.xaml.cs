using System.Net.Http;
using System.Windows;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Win32;
using MarketWatch.App.Services;
using MarketWatch.App.ViewModels;
using MarketWatch.App.Views;
using MarketWatch.Core.Interfaces;
using MarketWatch.Core.Models;
using MarketWatch.Core.Services;
using MarketWatch.Infrastructure.Calendar;
using MarketWatch.Infrastructure.Logging;
using MarketWatch.Infrastructure.Providers;
using MarketWatch.Infrastructure.Storage;
using MarketWatch.Infrastructure.Time;
using MarketWatch.Infrastructure.Updates;

namespace MarketWatch.App;

public partial class App : System.Windows.Application
{
    private ServiceProvider? _services;
    private SingleInstanceService? _singleInstance;
    private TrayIconService? _trayService;
    private MainWindow? _mainWindow;
    private MiniFloatingWindow? _miniWindow;
    private AppStateCoordinator? _coordinator;
    private ReminderPresentationService? _reminderPresenter;
    private IAppLogger? _logger;
    private readonly UiExceptionStormGuard _uiExceptionGuard = new();

    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        _logger = new RollingFileLogger();
        RegisterGlobalExceptionHandlers();

        // Single-instance lock: prevent duplicate background alarms
        _singleInstance = new SingleInstanceService(_logger);
        if (!_singleInstance.TryAcquirePrimary())
        {
            SingleInstanceService.SignalExistingInstance();
            Shutdown(0);
            return;
        }

        EventWaitHandle? updateReady = null;
        try
        {
            updateReady = UpdateStartupSignal.OpenForLaunch(e.Args);
            _services = BuildServiceProvider(_logger);

            _coordinator = _services.GetRequiredService<AppStateCoordinator>();
            var themeManager = _services.GetRequiredService<ThemeManager>();
            _reminderPresenter = _services.GetRequiredService<ReminderPresentationService>();

            await _coordinator.InitializeAsync();
            themeManager.Apply(_coordinator.Settings.ThemeMode, _coordinator.Settings.ColorScheme);

            var mainVm = _services.GetRequiredService<MainViewModel>();
            WireUiEvents(mainVm);
            SetupTrayIcon();

            _singleInstance.ActivationRequested += () =>
            {
                Dispatcher.BeginInvoke(ShowOrRecreateMainWindow);
            };

            _coordinator.ReminderDue += ev => _reminderPresenter.ShowScheduledReminder(ev);
            _coordinator.PriceAlertTriggered += alert => _reminderPresenter.ShowPriceAlert(alert);
            _coordinator.SwingClosingAlertTriggered += ev => _reminderPresenter.ShowSwingClosingAlert(ev);
            _coordinator.QuotesUpdated += resp => UpdateTraySummary(resp);
            _coordinator.SettingsUpdated += _ => UpdateTraySummary(null);

            var miniVm = _services.GetRequiredService<MiniWindowViewModel>();
            _reminderPresenter.AlertPresented += label => miniVm.TriggerAlertFlash(label);
            miniVm.AlertIndicatorClicked += () => _reminderPresenter.BringActivePopupsToFront();
            miniVm.ConfigureSwingForInstrumentRequested += OpenSwingConfigDialog;
            miniVm.ConfigureSwingForActiveFundRequested += OpenActiveFundSwingConfigDialog;

            var startMinimized = e.Args.Any(a => a.Equals("--minimized", StringComparison.OrdinalIgnoreCase));
            if (!startMinimized)
            {
                ShowOrRecreateMainWindow();
            }

            if (_coordinator.Settings.MiniWindowVisible)
            {
                EnsureMiniWindowShown();
            }

            _coordinator.StartBackgroundLoops();
            SystemEvents.PowerModeChanged += OnPowerModeChanged;
            SystemEvents.TimeChanged += OnSystemTimeChanged;
            _logger.Info("App", $"MarketWatch started (startMinimized={startMinimized}).");
            updateReady?.Set();
        }
        catch (Exception ex)
        {
            _logger.Error("App", "Fatal startup failure", ex);
            if (updateReady is null)
            {
                System.Windows.MessageBox.Show(
                    $"青菜盯盘启动失败：{ex.Message}",
                    "青菜盯盘",
                    MessageBoxButton.OK,
                    MessageBoxImage.Error);
            }
            Shutdown(1);
        }
        finally
        {
            updateReady?.Dispose();
        }
    }

    private static ServiceProvider BuildServiceProvider(IAppLogger logger)
    {
        var sc = new ServiceCollection();

        sc.AddSingleton(logger);
        sc.AddSingleton<IClock, SystemClock>();
        sc.AddSingleton<ITradingCalendar, TradingCalendarService>();
        sc.AddSingleton<ISettingsStore, JsonSettingsStore>();
        sc.AddSingleton<IAlertHistoryStore, JsonHistoryStore>();
        sc.AddSingleton<IAutoStartService, WindowsAutoStartService>();
        sc.AddSingleton<ISessionStateProvider, WindowsSessionStateProvider>();
        sc.AddSingleton<IGitHubTokenStore, DpapiGitHubTokenStore>();
        sc.AddSingleton<IAppUpdateService, GitHubUpdateService>();

        sc.AddSingleton(_ =>
        {
            var handler = new SocketsHttpHandler
            {
                PooledConnectionLifetime = TimeSpan.FromMinutes(5),
                AutomaticDecompression = System.Net.DecompressionMethods.GZip | System.Net.DecompressionMethods.Deflate
            };
            var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(10) };
            client.DefaultRequestHeaders.UserAgent.ParseAdd("Mozilla/5.0 (Windows NT 10.0; Win64; x64) MarketWatch/1.0");
            return client;
        });

        sc.AddSingleton<IQuoteProvider, TencentQuoteProvider>();
        sc.AddSingleton<IQuoteProvider, EastmoneyQuoteProvider>();
        sc.AddSingleton<IQuoteAggregator, QuoteAggregatorService>();
        sc.AddSingleton<IFundDataService, EastmoneyFundDataService>();

        sc.AddSingleton<ThemeManager>();
        sc.AddSingleton<AppStateCoordinator>();
        sc.AddSingleton<ReminderPresentationService>();
        sc.AddSingleton<MainViewModel>();
        sc.AddSingleton<MiniWindowViewModel>();

        return sc.BuildServiceProvider();
    }

    private void WireUiEvents(MainViewModel mainVm)
    {
        mainVm.OpenSearchRequested += OpenSearchDialog;
        mainVm.OpenSettingsRequested += OpenSettingsDialog;
        mainVm.OpenHistoryRequested += OpenHistoryDialog;
        mainVm.OpenUpdatesRequested += OpenUpdatesDialog;
        mainVm.ToggleMiniWindowRequested += ToggleMiniWindow;
        mainVm.TestReminderRequested += TriggerTestReminder;
        mainVm.TestSwingReminderRequested += TriggerTestSwingReminder;
        mainVm.AddPriceAlertForInstrumentRequested += OpenQuickPriceAlertDialog;
        mainVm.ConfigureSwingForInstrumentRequested += OpenSwingConfigDialog;
        mainVm.ConfigureSwingForActiveFundRequested += OpenActiveFundSwingConfigDialog;
    }

    private void SetupTrayIcon()
    {
        _trayService = new TrayIconService();
        _trayService.OpenMainRequested += () => Dispatcher.BeginInvoke(ShowOrRecreateMainWindow);
        _trayService.ToggleMiniWindowRequested += () => Dispatcher.BeginInvoke(ToggleMiniWindow);
        _trayService.TestNormalReminderRequested += () => Dispatcher.BeginInvoke(() => TriggerTestReminder(ReminderStrength.Normal));
        _trayService.TestStrongReminderRequested += () => Dispatcher.BeginInvoke(() => TriggerTestReminder(ReminderStrength.Strong));
        _trayService.TestSwingReminderRequested += () => Dispatcher.BeginInvoke(TriggerTestSwingReminder);
        _trayService.OpenUpdatesRequested += () => Dispatcher.BeginInvoke(OpenUpdatesDialog);
        _trayService.OpenSettingsRequested += () => Dispatcher.BeginInvoke(OpenSettingsDialog);
        _trayService.ExitRequested += () => Dispatcher.BeginInvoke(ExitApplication);
    }

    private void ShowOrRecreateMainWindow()
    {
        if (_services is null || _coordinator is null)
            return;

        if (_mainWindow is null)
        {
            var mainVm = _services.GetRequiredService<MainViewModel>();
            var themeManager = _services.GetRequiredService<ThemeManager>();
            _mainWindow = new MainWindow(mainVm, _coordinator, themeManager);
            _mainWindow.Closed += (_, _) => _mainWindow = null;
            MainWindow = _mainWindow;
        }

        _mainWindow.RestoreAndFocus();
    }

    private void UpdateTraySummary(BatchQuoteResponse? resp)
    {
        if (_trayService is null || _coordinator is null)
            return;

        if (!_coordinator.Settings.ShowQuoteInTrayTooltip)
        {
            _trayService.UpdateTooltip("青菜盯盘");
            return;
        }

        var first = _coordinator.Settings.Watchlist.FirstOrDefault();
        Quote? quote = null;
        if (first is not null)
        {
            if (resp is null || !resp.Quotes.TryGetValue(first.Id, out quote))
                quote = _coordinator.GetLatestQuote(first.Id);
        }

        if (quote is not null && quote.HasPrice)
        {
            var pct = quote.ChangePercent.HasValue ? $"{(quote.ChangePercent > 0 ? "+" : "")}{quote.ChangePercent:0.00}%" : "--";
            var price = quote.LastPrice!.Value < 10m ? quote.LastPrice.Value.ToString("0.000") : quote.LastPrice.Value.ToString("N2");
            _trayService.UpdateTooltip($"青菜盯盘 | {quote.Name} {price} ({pct})");
        }
        else
        {
            _trayService.UpdateTooltip("青菜盯盘");
        }
    }

    private void TriggerTestReminder(ReminderStrength strength)
    {
        if (_coordinator is null || _reminderPresenter is null)
            return;
        var ev = _coordinator.CreateTestReminderEvent(strength);
        _reminderPresenter.ShowScheduledReminder(ev);
    }

    private void TriggerTestSwingReminder()
    {
        if (_coordinator is null || _reminderPresenter is null)
            return;
        var ev = _coordinator.CreateTestSwingClosingAlertEvent();
        _reminderPresenter.ShowSwingClosingAlert(ev);
    }

    private void OpenSearchDialog()
    {
        if (_services is null || _coordinator is null) return;
        var vm = new SearchDialogViewModel(_coordinator);
        var dlg = new SearchWindow(vm) { Owner = _mainWindow?.IsVisible == true ? _mainWindow : null };
        _services.GetRequiredService<ThemeManager>().ApplyToWindow(dlg);
        dlg.ShowDialog();
    }

    private void OpenSettingsDialog()
    {
        if (_services is null || _coordinator is null) return;
        var themeManager = _services.GetRequiredService<ThemeManager>();
        var vm = new SettingsViewModel(
            _coordinator,
            themeManager,
            _services.GetRequiredService<IAutoStartService>());
        vm.TestReminderRequested += TriggerTestReminder;
        vm.TestSwingReminderRequested += TriggerTestSwingReminder;
        vm.OpenUpdatesRequested += OpenUpdatesDialog;

        var dlg = new SettingsWindow(vm) { Owner = _mainWindow?.IsVisible == true ? _mainWindow : null };
        themeManager.ApplyToWindow(dlg);
        dlg.ShowDialog();
    }

    private void OpenUpdatesDialog()
    {
        if (_services is null) return;
        var updateSvc = _services.GetRequiredService<IAppUpdateService>();
        var tokenStore = _services.GetRequiredService<IGitHubTokenStore>();
        var vm = new UpdateDialogViewModel(updateSvc, tokenStore);
        var dlg = new UpdateWindow(vm) { Owner = _mainWindow?.IsVisible == true ? _mainWindow : null };
        _services.GetRequiredService<ThemeManager>().ApplyToWindow(dlg);

        vm.ApplyUpdateAndRestartRequested += stagedPath =>
        {
            try
            {
                updateSvc.LaunchSelfUpdateScript(stagedPath);
                dlg.Close();
                ExitApplication();
            }
            catch (Exception ex)
            {
                System.Windows.MessageBox.Show(
                    $"启动更新替换脚本失败：{ex.Message}",
                    "青菜盯盘 · 软件更新",
                    MessageBoxButton.OK,
                    MessageBoxImage.Warning);
            }
        };

        dlg.ShowDialog();
    }

    private void OpenHistoryDialog()
    {
        if (_services is null || _coordinator is null) return;
        var vm = new HistoryViewModel(_coordinator);
        var dlg = new HistoryWindow(vm) { Owner = _mainWindow?.IsVisible == true ? _mainWindow : null };
        _services.GetRequiredService<ThemeManager>().ApplyToWindow(dlg);
        dlg.ShowDialog();
    }

    private async void OpenQuickPriceAlertDialog(Instrument instrument)
    {
        if (_services is null || _coordinator is null) return;
        var quote = _coordinator.GetLatestQuote(instrument.Id);
        var dlg = new PriceAlertDialog(instrument, quote) { Owner = _mainWindow?.IsVisible == true ? _mainWindow : null };
        _services.GetRequiredService<ThemeManager>().ApplyToWindow(dlg);
        if (dlg.ShowDialog() == true && dlg.CreatedRule is not null)
        {
            var rule = dlg.CreatedRule;
            try
            {
                await _coordinator.UpdateSettingsAsync(s => s.PriceAlerts.Add(rule));
            }
            catch (Exception ex)
            {
                _logger?.Error("PriceAlert", "Failed to save price alert", ex);
                System.Windows.MessageBox.Show($"价格预警未保存：{ex.Message}", "保存失败", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }
    }

    private void OpenSwingConfigDialog(Instrument instrument)
    {
        if (_services is null || _coordinator is null) return;
        var quote = _coordinator.GetLatestQuote(instrument.Id);
        var dlg = new SwingConfigDialog(instrument, quote, _coordinator.GetTodayChinaDate) { Owner = _mainWindow?.IsVisible == true ? _mainWindow : null };
        _services.GetRequiredService<ThemeManager>().ApplyToWindow(dlg);
        if (dlg.ShowDialog() == true)
        {
            var anchor = dlg.ResultAnchorPrice;
            var buyTh = dlg.ResultBuyThresholdPercent;
            var sellTh = dlg.ResultSellThresholdPercent;
            var addDate = dlg.ResultLastAddPositionDate;
            _ = _coordinator.UpdateSettingsAsync(s =>
            {
                var target = s.Watchlist.FirstOrDefault(w => w.Id == instrument.Id);
                if (target is not null)
                {
                    target.AnchorPrice = anchor;
                    target.BuyThresholdPercent = buyTh;
                    target.SellThresholdPercent = sellTh;
                    target.LastAddPositionDate = addDate;
                }
            });
        }
    }

    private void OpenActiveFundSwingConfigDialog(ActiveFundConfig fund)
    {
        if (_services is null || _coordinator is null) return;
        var latestEstimate = _coordinator.GetActiveFundEstimates().FirstOrDefault(e => e.Fund.Id == fund.Id);
        var dlg = new SwingConfigDialog(fund, latestEstimate, _coordinator.GetTodayChinaDate) { Owner = _mainWindow?.IsVisible == true ? _mainWindow : null };
        _services.GetRequiredService<ThemeManager>().ApplyToWindow(dlg);
        if (dlg.ShowDialog() == true)
        {
            var anchor = dlg.ResultAnchorPrice;
            var buyTh = dlg.ResultBuyThresholdPercent;
            var sellTh = dlg.ResultSellThresholdPercent;
            var addDate = dlg.ResultLastAddPositionDate;
            var confirmedNav = dlg.ResultLastConfirmedNav;
            var posFactor = dlg.ResultPositionFactor;
            var navChanged = dlg.DidLastConfirmedNavChange;

            _ = _coordinator.UpdateSettingsAsync(s =>
            {
                var target = s.ActiveFunds.FirstOrDefault(f => f.Id == fund.Id);
                if (target is not null && string.Equals(target.FundCode, fund.FundCode, StringComparison.OrdinalIgnoreCase))
                {
                    target.AnchorNav = anchor;
                    target.BuyThresholdPercent = buyTh;
                    target.SellThresholdPercent = sellTh;
                    target.LastAddPositionDate = addDate;
                    // While the dialog was open the background sync may have corrected either value.
                    if (navChanged)
                    {
                        target.LastConfirmedNav = confirmedNav;
                        target.LastConfirmedNavDate = null;
                        target.LastConfirmedChangePercent = null;
                        target.LastNavUpdatedAt = null;
                        target.NavUpdateSequence = FundSwingCalculator.NextNavUpdateSequence();
                    }
                    if (posFactor is >= 0.10m and <= 1.50m && posFactor != fund.PositionFactor)
                    {
                        target.PositionFactor = posFactor.Value;
                        target.ProfileUpdateSequence = FundSwingCalculator.NextProfileUpdateSequence();
                    }
                }
            });
        }
    }

    private void ToggleMiniWindow()
    {
        if (_coordinator is null) return;
        if (_miniWindow is not null && _miniWindow.IsVisible)
        {
            _miniWindow.Hide();
            _ = _coordinator.UpdateSettingsAsync(s => s.MiniWindowVisible = false);
        }
        else
        {
            EnsureMiniWindowShown();
            _ = _coordinator.UpdateSettingsAsync(s => s.MiniWindowVisible = true);
        }
    }

    private void EnsureMiniWindowShown()
    {
        if (_services is null || _coordinator is null) return;
        if (_miniWindow is null)
        {
            var miniVm = _services.GetRequiredService<MiniWindowViewModel>();
            _miniWindow = new MiniFloatingWindow(miniVm, _coordinator);
            _miniWindow.OpenMainRequested += ShowOrRecreateMainWindow;
            _miniWindow.HideRequested += () =>
            {
                _miniWindow.Hide();
                _ = _coordinator.UpdateSettingsAsync(s => s.MiniWindowVisible = false);
            };
        }
        _miniWindow.Show();
    }

    private void ExitApplication()
    {
        _logger?.Info("App", "User initiated application exit.");
        _reminderPresenter?.CloseAll();

        if (_miniWindow is not null)
        {
            try { _miniWindow.Close(); } catch { }
        }

        if (_mainWindow is not null)
        {
            _mainWindow.AllowTrueClose = true;
            try { _mainWindow.Close(); } catch { }
        }

        Shutdown(0);
    }

    private void OnPowerModeChanged(object sender, PowerModeChangedEventArgs e)
    {
        if (e.Mode == PowerModes.Resume)
        {
            _logger?.Info("Power", "System resumed from sleep; triggering offline scheduler check, quote refresh, and post-refresh re-evaluation.");
            _ = _coordinator?.HandleSystemResumeAsync(forceResetBackoff: true);
        }
    }

    private void OnSystemTimeChanged(object? sender, EventArgs e)
    {
        _logger?.Info("Clock", "System time change detected; triggering immediate scheduler evaluation.");
        _ = _coordinator?.TriggerImmediateSchedulerCheckAsync();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        SystemEvents.PowerModeChanged -= OnPowerModeChanged;
        SystemEvents.TimeChanged -= OnSystemTimeChanged;
        _coordinator?.Dispose();
        _trayService?.Dispose();
        _singleInstance?.Dispose();
        _services?.Dispose();
        base.OnExit(e);
    }

    private void RegisterGlobalExceptionHandlers()
    {
        DispatcherUnhandledException += (_, args) =>
        {
            var disposition = _uiExceptionGuard.Record(args.Exception, DateTimeOffset.UtcNow, out var recentCount);
            switch (disposition)
            {
                case UiExceptionDisposition.HandleAndLog:
                    _logger?.Error("UnhandledUI", "Unhandled UI exception", args.Exception);
                    args.Handled = true;
                    break;

                case UiExceptionDisposition.AbortProcessAsFatalStorm:
                    _logger?.Error(
                        "UnhandledUI",
                        $"Repeated UI exception storm detected ({recentCount} failures within 5s); terminating instead of spinning in a render/layout loop.",
                        args.Exception);
                    try { _coordinator?.Dispose(); } catch { }
                    try { _trayService?.Dispose(); } catch { }
                    try { _singleInstance?.Dispose(); } catch { }
                    args.Handled = false;
                    break;

                case UiExceptionDisposition.AlreadyAborting:
                    args.Handled = false;
                    break;
            }
        };

        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
        {
            if (args.ExceptionObject is Exception ex)
                _logger?.Error("UnhandledDomain", "Unhandled domain exception", ex);
        };

        TaskScheduler.UnobservedTaskException += (_, args) =>
        {
            _logger?.Error("UnobservedTask", "Unobserved task exception", args.Exception);
            args.SetObserved();
        };
    }
}
