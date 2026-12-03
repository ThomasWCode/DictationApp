using System.Windows;
using System.Windows.Threading;
using DictationApp.Cli;
using DictationApp.Core.Settings;
using DictationApp.Dictionary;
using DictationApp.FirstRun;
using DictationApp.History;
using DictationApp.Overlay;
using DictationApp.Services;
using DictationApp.Settings;
using DictationApp.Tray;
using DictationApp.Windows.Hotkey;
using DictationApp.Windows.Startup;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Serilog;

namespace DictationApp;

public partial class App : Application
{
    private readonly CommandLineOptions _options;
    private IHost? _host;
    private ILogger<App>? _logger;

    /// <summary>Used only by WPF's generated entry point, which <see cref="Program"/> supersedes.</summary>
    public App()
        : this(CommandLineOptions.Parse([]))
    {
    }

    public App(CommandLineOptions options)
    {
        _options = options;
    }

    public IServiceProvider Services => _host?.Services ?? throw new InvalidOperationException("Host not started");

    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        DispatcherUnhandledException += OnDispatcherUnhandledException;
        TaskScheduler.UnobservedTaskException += (_, args) =>
        {
            _logger?.LogError(args.Exception, "Unobserved task exception");
            args.SetObserved();
        };

        try
        {
            _host = HostFactory.Build(_options, ui: true);
            _logger = _host.Services.GetRequiredService<ILogger<App>>();
            _logger.LogInformation("DictationApp {Version} starting", typeof(App).Assembly.GetName().Version);
            try
            {
                if (ProcessResponsiveness.Ensure() is { } changed)
                {
                    _logger.LogInformation("Process responsiveness: {Changes}", changed);
                }
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Could not leave Efficiency mode");
            }

            await _host.StartAsync();

            var settings = _host.Services.GetRequiredService<ISettingsStore>();
            var hotkeys = _host.Services.GetRequiredService<HotkeyService>();
            HotkeyDebug.Apply(hotkeys, settings, _options);
            settings.Changed += _ => HotkeyDebug.Apply(hotkeys, settings, _options);
            hotkeys.Start();

            _host.Services.GetRequiredService<TrayIcon>().Show();
            _host.Services.GetRequiredService<FlowBarWindow>().Attach();
            EnsureAutostart(settings);

            if (_options.Smoke)
            {
                RunSmokeTest();
                return;
            }

            var shell = _host.Services.GetRequiredService<Shell>();
            var needsSetup = !settings.Current.FirstRunCompleted || (!settings.Current.HasApiKey && string.IsNullOrEmpty(Environment.GetEnvironmentVariable(SettingsApiKeyProvider.EnvironmentVariable)));
            if (needsSetup && !_options.Minimized)
            {
                shell.ShowFirstRun();
            }
            else if (_options.ShowSettings)
            {
                shell.ShowSettings();
            }
        }
        catch (Exception ex)
        {
            Log.Fatal(ex, "Startup failed");
            MessageBox.Show("DictationApp could not start:\n\n" + ex.Message, "DictationApp", MessageBoxButton.OK, MessageBoxImage.Error);
            Shutdown(1);
        }
    }

    /// <summary>
    /// Waits for the host to stop before the process ends. An async OnExit returned to WPF at its first await, and the
    /// process could exit before the hosted services had stopped, so a dictation running at Quit or sign-out was lost
    /// instead of being kept for Retry. The wait runs on the thread pool (no UI-thread continuations) and is bounded.
    /// </summary>
    protected override void OnExit(ExitEventArgs e)
    {
        try
        {
            if (_host is not null)
            {
                _host.Services.GetService<TrayIcon>()?.Dispose();
                _host.Services.GetService<UpdateCheckService>()?.ApplyPendingOnExit();
                var host = _host;
                Task.Run(async () =>
                {
                    using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(4));
                    await host.StopAsync(cts.Token).ConfigureAwait(false);
                }).Wait(TimeSpan.FromSeconds(5));
                _host.Dispose();
            }
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Shutdown error");
        }
        finally
        {
            Log.CloseAndFlush();
            base.OnExit(e);
        }
    }

    /// <summary>
    /// Installed builds keep the logon task (or, if Task Scheduler refuses, the per-user Run key) pointing at
    /// themselves whenever Autostart is on, so a fresh install (or an update that moved the executable) starts with
    /// Windows without any user action, and an older version's Run key entry moves to the task. Off the UI thread:
    /// it calls schtasks. Development builds leave it alone; the Settings checkbox still works for them.
    /// </summary>
    private void EnsureAutostart(ISettingsStore settings)
    {
        try
        {
            if (!settings.Current.Autostart || Environment.ProcessPath is not { } exe)
            {
                return;
            }

            var updates = _host!.Services.GetRequiredService<UpdateCheckService>();
            if (updates.IsInstalled)
            {
                _ = Task.Run(() =>
                {
                    try
                    {
                        var how = Autostart.Ensure(exe);
                        _logger?.LogInformation("Autostart registered for {Path} ({How})", exe, how);
                    }
                    catch (Exception ex)
                    {
                        _logger?.LogWarning(ex, "Could not register autostart");
                    }
                });
            }
        }
        catch (Exception ex)
        {
            _logger?.LogWarning(ex, "Could not register autostart");
        }
    }

    /// <summary>
    /// <c>--smoke</c>: construct, show and close every window so XAML parsing, bindings and DI wiring are
    /// exercised without a user. Exit code 0 on success, 1 on any exception.
    /// </summary>
    private void RunSmokeTest()
    {
        var failures = 0;
        foreach (var type in new[] { typeof(SettingsWindow), typeof(HistoryWindow), typeof(FirstRunWindow), typeof(CorrectionWindow) })
        {
            try
            {
                var window = (Window)_host!.Services.GetRequiredService(type);
                window.Show();
                window.Close();
                _logger!.LogInformation("Smoke: {Window} OK", type.Name);
            }
            catch (Exception ex)
            {
                failures++;
                _logger!.LogError(ex, "Smoke: {Window} FAILED", type.Name);
            }
        }

        try
        {
            var bar = _host!.Services.GetRequiredService<FlowBarWindow>();
            bar.Show();
            bar.Hide();
            _logger!.LogInformation("Smoke: FlowBarWindow OK");
        }
        catch (Exception ex)
        {
            failures++;
            _logger!.LogError(ex, "Smoke: FlowBarWindow FAILED");
        }

        _logger!.LogInformation("Smoke test finished with {Failures} failure(s)", failures);
        Shutdown(failures == 0 ? 0 : 1);
    }

    private void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        _logger?.LogError(e.Exception, "Unhandled UI exception");
        e.Handled = true;
    }
}
