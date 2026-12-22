using System.IO;
using System.Net.Http;
using System.Threading;
using System.Windows;
using LampaBox.App.Native;
using LampaBox.Core.Bridge;
using LampaBox.Core.Models;
using LampaBox.Core.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Serilog;

namespace LampaBox.App;

public partial class App : System.Windows.Application
{
    private ServiceProvider? _serviceProvider;
    private JobObject? _jobObject;
    private Mutex? _singleInstanceMutex;

    internal string? PendingUpdatePath { get; set; }
    internal bool PendingUpdateRelaunch { get; set; }

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        _singleInstanceMutex = new Mutex(true, @"Local\LampaBox.SingleInstance", out var createdNew);
        if (!createdNew)
        {
            System.Windows.MessageBox.Show(
                "LampaBox уже запущен. Проверьте открытое окно или значок в трее.",
                "LampaBox",
                MessageBoxButton.OK,
                MessageBoxImage.Information);
            Shutdown();
            return;
        }

        var paths = new AppPaths();
        paths.EnsureDirectoriesExist();

        Log.Logger = new LoggerConfiguration()
            .MinimumLevel.Information()
            .WriteTo.File(
                Path.Combine(paths.LogsDirectory, "lampabox-.log"),
                rollingInterval: RollingInterval.Day,
                retainedFileCountLimit: 7)
            .CreateLogger();

        _jobObject = new JobObject();

        var services = new ServiceCollection();
        services.AddSingleton(paths);
        services.AddSingleton(_jobObject);
        services.AddLogging(builder =>
        {
            builder.ClearProviders();
            builder.AddSerilog(dispose: true);
        });

        var socketsHandler = new SocketsHttpHandler
        {
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            PooledConnectionIdleTimeout = TimeSpan.FromMinutes(2),
            ConnectTimeout = TimeSpan.FromSeconds(8),
            MaxConnectionsPerServer = 16
        };
        services.AddSingleton(new HttpClient(socketsHandler, disposeHandler: true)
        {
            Timeout = TimeSpan.FromMinutes(10)
        });
        services.AddSingleton<ISettingsStore, JsonSettingsStore>();
        services.AddSingleton<ITorrServerClient, TorrServerClient>();
        services.AddSingleton<EndpointHealthChecker>();
        services.AddSingleton<GitHubReleaseInstaller>();
        services.AddSingleton<AppUpdateService>();
        services.AddSingleton<LocalWebBridgeProxy>();
        services.AddSingleton<PlayerLauncher>();
        services.AddSingleton(sp => new TorrServerManager(
            sp.GetRequiredService<AppPaths>(),
            sp.GetRequiredService<ITorrServerClient>(),
            sp.GetRequiredService<ILogger<TorrServerManager>>(),
            proc => sp.GetRequiredService<JobObject>().AddProcess(proc)));

        services.AddTransient<MainWindow>();
        _serviceProvider = services.BuildServiceProvider();

        DispatcherUnhandledException += (_, args) =>
        {
            Log.Error(args.Exception, "Unhandled UI exception");
            System.Windows.MessageBox.Show(
                $"Произошла непредвиденная ошибка:\n{args.Exception.Message}",
                "LampaBox — Ошибка",
                MessageBoxButton.OK,
                MessageBoxImage.Error);
            args.Handled = true;
        };

        _serviceProvider.GetRequiredService<AppUpdateService>().CleanupAppliedUpdates();

        var mainWindow = _serviceProvider.GetRequiredService<MainWindow>();
        MainWindow = mainWindow;
        mainWindow.Show();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        AppUpdateService? updateService = null;
        try
        {
            if (_serviceProvider is not null)
            {
                updateService = _serviceProvider.GetService<AppUpdateService>();
                var manager = _serviceProvider.GetService<TorrServerManager>();
                if (manager is not null)
                {
                    Task.Run(() => manager.StopAsync()).Wait(TimeSpan.FromSeconds(3));
                }

                Task.Run(() => _serviceProvider.DisposeAsync().AsTask()).Wait(TimeSpan.FromSeconds(2));
            }
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Error during application exit");
        }
        finally
        {
            _jobObject?.Dispose();
            _singleInstanceMutex?.Dispose();
            PowerManager.SetKeepAwake(false);
            if (updateService is not null && !string.IsNullOrWhiteSpace(PendingUpdatePath))
            {
                updateService.TryScheduleSelfUpdate(PendingUpdatePath, PendingUpdateRelaunch);
            }
            Log.CloseAndFlush();
            base.OnExit(e);
        }
    }
}
