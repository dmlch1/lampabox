using System.Diagnostics;
using LampaBox.Core.Models;
using Microsoft.Extensions.Logging;

namespace LampaBox.Core.Services;

public enum TorrServerStatus
{
    Stopped,
    MissingBinary,
    Starting,
    Running,
    ExternalRunning,
    Error
}

public sealed record TorrServerState(TorrServerStatus Status, string Message, int Port);

/// <summary>
/// Manages the background lifecycle of TorrServer MatriX on Windows.
/// </summary>
public sealed class TorrServerManager : IAsyncDisposable
{
    private readonly AppPaths _paths;
    private readonly ITorrServerClient _client;
    private readonly ILogger<TorrServerManager> _logger;
    private readonly Action<Process>? _onProcessStarted;
    private readonly SemaphoreSlim _lifecycleLock = new(1, 1);

    private Process? _process;
    private TorrServerState _state = new(TorrServerStatus.Stopped, "Остановлен", 8090);

    public TorrServerManager(
        AppPaths paths,
        ITorrServerClient client,
        ILogger<TorrServerManager> logger,
        Action<Process>? onProcessStarted = null)
    {
        _paths = paths;
        _client = client;
        _logger = logger;
        _onProcessStarted = onProcessStarted;
    }

    public TorrServerState CurrentState => _state;

    public event EventHandler<TorrServerState>? StateChanged;

    public string ResolveExecutablePath(AppSettings settings)
    {
        if (!string.IsNullOrWhiteSpace(settings.TorrServerExecutablePath))
        {
            return settings.TorrServerExecutablePath;
        }

        var localAdjacent = Path.Combine(AppContext.BaseDirectory, AppPaths.GetTorrServerBinaryName());
        if (File.Exists(localAdjacent))
        {
            return localAdjacent;
        }

        return _paths.DefaultTorrServerExecutablePath;
    }

    public static string BuildArguments(int port, string dataDirectory)
    {
        return $"--port {port} --path \"{dataDirectory}\"";
    }

    public async Task<TorrServerState> StartAsync(AppSettings settings, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(settings);

        await _lifecycleLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var port = settings.TorrServerPort;

            if (settings.TorrServerMode == TorrServerMode.RemoteUrl)
            {
                if (_process is { HasExited: false })
                {
                    try { _process.Kill(entireProcessTree: true); } catch { /* ignore */ }
                    _process.Dispose();
                    _process = null;
                }

                var remoteHost = Uri.TryCreate(settings.RemoteTorrServerUrl, UriKind.Absolute, out var rUri)
                    ? rUri.Authority
                    : settings.RemoteTorrServerUrl;

                var ok = await _client.CheckHealthAsync(settings.RemoteTorrServerUrl, cancellationToken).ConfigureAwait(false);
                return ok
                    ? UpdateState(TorrServerStatus.ExternalRunning, $"Удалённый ({remoteHost})", port)
                    : UpdateState(TorrServerStatus.Error, $"Недоступен ({remoteHost})", port);
            }

            if (_process is { HasExited: false } && await _client.CheckHealthAsync(port, cancellationToken).ConfigureAwait(false))
            {
                return UpdateState(TorrServerStatus.Running, $"Работает (:{port})", port);
            }

            if (await _client.CheckHealthAsync(port, cancellationToken).ConfigureAwait(false))
            {
                _logger.LogInformation("TorrServer is already responding externally on port {Port}.", port);
                return UpdateState(TorrServerStatus.ExternalRunning, $"Внешний TorrServer (:{port})", port);
            }

            var exePath = ResolveExecutablePath(settings);
            if (!File.Exists(exePath))
            {
                _logger.LogWarning("TorrServer binary not found at {Path}.", exePath);
                return UpdateState(TorrServerStatus.MissingBinary, "Не найден TorrServer", port);
            }

            _paths.EnsureDirectoriesExist();
            UpdateState(TorrServerStatus.Starting, $"Запуск (:{port})...", port);

            var startInfo = new ProcessStartInfo
            {
                FileName = exePath,
                Arguments = BuildArguments(port, _paths.TorrServerDataDirectory),
                WorkingDirectory = Path.GetDirectoryName(exePath) ?? _paths.BinDirectory,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };

            var process = new Process
            {
                StartInfo = startInfo,
                EnableRaisingEvents = true
            };

            process.OutputDataReceived += (_, e) =>
            {
                if (!string.IsNullOrWhiteSpace(e.Data))
                {
                    _logger.LogDebug("[TorrServer] {Line}", e.Data);
                }
            };
            process.ErrorDataReceived += (_, e) =>
            {
                if (!string.IsNullOrWhiteSpace(e.Data))
                {
                    _logger.LogWarning("[TorrServer:err] {Line}", e.Data);
                }
            };
            process.Exited += (_, _) =>
            {
                _logger.LogInformation("TorrServer process exited.");
                if (_state.Status is TorrServerStatus.Running or TorrServerStatus.Starting)
                {
                    UpdateState(TorrServerStatus.Stopped, "Остановлен", port);
                }
            };

            if (!process.Start())
            {
                process.Dispose();
                return UpdateState(TorrServerStatus.Error, "Не удалось запустить процесс", port);
            }

            process.BeginOutputReadLine();
            process.BeginErrorReadLine();
            _onProcessStarted?.Invoke(process);
            _process = process;

            using var waitCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            waitCts.CancelAfter(TimeSpan.FromSeconds(15));

            while (!waitCts.IsCancellationRequested)
            {
                if (process.HasExited)
                {
                    return UpdateState(TorrServerStatus.Error, $"Завершился с кодом {process.ExitCode}", port);
                }

                if (await _client.CheckHealthAsync(port, waitCts.Token).ConfigureAwait(false))
                {
                    await _client
                        .ApplyCacheSettingsAsync(port, settings.UseRamCache, settings.RamCacheMb, waitCts.Token)
                        .ConfigureAwait(false);

                    return UpdateState(TorrServerStatus.Running, $"Работает (:{port})", port);
                }

                await Task.Delay(250, waitCts.Token).ConfigureAwait(false);
            }

            return CleanupTimedOutProcess(process, "Таймаут запуска TorrServer", port);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return CleanupTimedOutProcess(_process, "Таймаут запуска TorrServer", settings.TorrServerPort);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to start TorrServer.");
            return UpdateState(TorrServerStatus.Error, "Ошибка запуска TorrServer", settings.TorrServerPort);
        }
        finally
        {
            _lifecycleLock.Release();
        }
    }

    public async Task StopAsync()
    {
        await _lifecycleLock.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_process is null)
            {
                UpdateState(TorrServerStatus.Stopped, "Остановлен", _state.Port);
                return;
            }

            try
            {
                if (!_process.HasExited)
                {
                    _process.Kill(entireProcessTree: true);
                    using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(3));
                    await _process.WaitForExitAsync(cts.Token).ConfigureAwait(false);
                }
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Error while stopping TorrServer process.");
            }
            finally
            {
                _process.Dispose();
                _process = null;
                UpdateState(TorrServerStatus.Stopped, "Остановлен", _state.Port);
            }
        }
        finally
        {
            _lifecycleLock.Release();
        }
    }

    private TorrServerState CleanupTimedOutProcess(Process? process, string message, int port)
    {
        if (process is not null)
        {
            try
            {
                if (!process.HasExited)
                {
                    process.Kill(entireProcessTree: true);
                }
            }
            catch
            {
                // Ignore cleanup errors on timed-out startup
            }
            finally
            {
                if (ReferenceEquals(_process, process))
                {
                    _process = null;
                }
                process.Dispose();
            }
        }

        return UpdateState(TorrServerStatus.Error, message, port);
    }

    private TorrServerState UpdateState(TorrServerStatus status, string message, int port)
    {
        _state = new TorrServerState(status, message, port);
        StateChanged?.Invoke(this, _state);
        return _state;
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync().ConfigureAwait(false);
        _lifecycleLock.Dispose();
    }
}
