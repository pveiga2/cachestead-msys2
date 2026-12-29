// From redis-windows (https://github.com/redis-windows/redis-windows, Apache License 2.0); changed since, see NOTICE.
using System.Diagnostics;
using System.Net.NetworkInformation;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Logging;
using RedisService.Logging;

namespace RedisService.Service;

/// <summary>
/// Redis process manager
/// </summary>
public class RedisProcessManager : IDisposable
{
    private Process? _redisProcess;
    private readonly RedisConfiguration _config;
    private readonly ILogger<RedisProcessManager>? _logger;
    private readonly SemaphoreSlim _startLock = new(1, 1);
    private bool _disposed;
    private volatile bool _stopping;
    private Task<string>? _cliStdout;
    private Task<string>? _cliStderr;
    private Mutex? _claim;
    private RollingLogFile? _stdoutLog;
    private RollingLogFile? _stderrLog;

    /// <summary>
    /// Process exit event
    /// </summary>
    public event EventHandler<ProcessExitedEventArgs>? ProcessExited;

    public RedisProcessManager(RedisConfiguration config, ILogger<RedisProcessManager>? logger = null)
    {
        _config = config;
        _logger = logger;
    }

    /// <summary>
    /// Whether the process is running
    /// </summary>
    public bool IsRunning => _redisProcess != null && !_redisProcess.HasExited;

    /// <summary>
    /// Process ID
    /// </summary>
    public int? ProcessId => _redisProcess?.Id;

    /// <summary>
    /// Start the Redis process
    /// </summary>
    public async Task<bool> StartAsync(CancellationToken cancellationToken = default)
    {
        await _startLock.WaitAsync(cancellationToken);
        try
        {
            if (_redisProcess != null && !_redisProcess.HasExited)
            {
                _logger?.LogWarning("Redis process is already running");
                return true;
            }

            _stopping = false;

            var basePath = AppContext.BaseDirectory;
            var redisServerPath = Path.Combine(basePath, "redis-server.exe");

            if (!File.Exists(redisServerPath))
            {
                _logger?.LogError("redis-server.exe not found: {Path}", redisServerPath);
                return false;
            }

            await StopLeftoverRedisAsync();

            var arguments = _config.BuildArguments();
            _logger?.LogInformation("Starting Redis: {Path} {Args}", redisServerPath, arguments);

            OpenOutputLogs();

            var startInfo = new ProcessStartInfo(redisServerPath, arguments)
            {
                WorkingDirectory = basePath,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };

            _redisProcess = Process.Start(startInfo);

            if (_redisProcess == null)
            {
                _logger?.LogError("Cannot start the Redis process");
                return false;
            }

            // Enable event handling
            _redisProcess.EnableRaisingEvents = true;
            _redisProcess.Exited += OnProcessExited;
            _redisProcess.OutputDataReceived += OnOutputDataReceived;
            _redisProcess.ErrorDataReceived += OnErrorDataReceived;

            // Start reading output asynchronously
            _redisProcess.BeginOutputReadLine();
            _redisProcess.BeginErrorReadLine();

            // Keep a local reference: if Redis exits immediately, the Exited
            // handler clears _redisProcess while we are still waiting here.
            var process = _redisProcess;
            var pid = process.Id;

            // Wait briefly to confirm the process has started
            await Task.Delay(100, cancellationToken);

            if (_redisProcess == null || process.HasExited)
            {
                _logger?.LogError("Redis exited immediately after start (see the [Redis] log lines above for its error)");
                return false;
            }

            _logger?.LogInformation("Redis process started, PID: {ProcessId}", pid);
            return true;
        }
        finally
        {
            _startLock.Release();
        }
    }

    /// <summary>
    /// If CachesteadService.exe itself was killed, its Redis goes on alone: it keeps
    /// the port, so the new one can't start, and it holds the newest data, so it
    /// must not be killed. Ask it to SHUTDOWN (it saves first) and wait for it.
    /// Only a Redis that says it uses our configuration file is stopped, and
    /// only if no other CachesteadService.exe looks after it. Anything else on the
    /// port is left alone; Redis then reports the port as taken.
    /// </summary>
    private async Task StopLeftoverRedisAsync()
    {
        var configFile = Path.GetFullPath(_config.ConfigFilePath);
        if (!ClaimConfigFile(configFile))
        {
            _logger?.LogWarning("Another CachesteadService.exe already runs Redis with {ConfigFile}", configFile);
            return;
        }

        var port = _config.Port ?? RedisConnectionSettings.FromConfigFile(configFile).Port;
        if (!IsListening(port))
            return;

        using (var info = StartCli("INFO server"))
        {
            var output = await WaitForCliAsync(info, 10_000);
            var otherConfig = output?.Split('\n').FirstOrDefault(l => l.StartsWith("config_file:"))?["config_file:".Length..].Trim();
            if (string.IsNullOrEmpty(otherConfig)
                || !string.Equals(RedisConfiguration.FromRedisPath(otherConfig, AppContext.BaseDirectory), configFile, StringComparison.OrdinalIgnoreCase))
            {
                _logger?.LogWarning("Port {Port} is in use, and not by a Redis with {ConfigFile}, so it is left alone. Answer to INFO: {Answer}",
                    port, configFile, otherConfig ?? output ?? "none");
                return;
            }
        }

        _logger?.LogWarning("A Redis with {ConfigFile} is still running on port {Port}, left over from a CachesteadService.exe that was ended (or started by hand). Asking it to save and exit before starting a new one.", configFile, port);
        var waited = Stopwatch.StartNew();
        using (var shutdown = StartCli("SHUTDOWN"))
        {
            // redis-cli ends when Redis has ended, or at once if Redis refuses
            // (for example because it can't save) and then says why.
            var output = await WaitForCliAsync(shutdown, _config.GracefulShutdownTimeoutMs);
            if (!string.IsNullOrEmpty(output))
                _logger?.LogWarning("redis-cli SHUTDOWN output: {Output}", output);
            for (int i = 0; i < 25 && IsListening(port); i++)
                await Task.Delay(200);
        }

        if (IsListening(port))
            _logger?.LogError("The left-over Redis on port {Port} did not exit. It keeps running with its data; stop it by hand (redis-cli SHUTDOWN).", port);
        else
            _logger?.LogInformation("The left-over Redis saved and exited after {Milliseconds} ms", waited.ElapsedMilliseconds);
    }

    /// <summary>
    /// Marks the configuration file as looked after by this process, until the
    /// process ends in whatever way. False if another process has marked it.
    /// </summary>
    private bool ClaimConfigFile(string configFile)
    {
        if (_claim != null)
            return true;

        var name = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(configFile.ToUpperInvariant())));
        try
        {
            var claim = new Mutex(false, $@"Global\RedisService-{name}", out var isNew);
            if (isNew)
                _claim = claim;
            else
                claim.Dispose();
            return isNew;
        }
        catch (UnauthorizedAccessException)
        {
            return false; // it exists and belongs to another account
        }
    }

    /// <summary>Asks Windows instead of connecting: a refused connection takes a second or two.</summary>
    private static bool IsListening(int port) =>
        IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpListeners().Any(e => e.Port == port);

    /// <summary>
    /// Stops Redis: asks it to SHUTDOWN (which saves according to redis.conf),
    /// waits up to GracefulShutdownTimeoutMs for it to exit, and only then
    /// force-kills it. A force-kill loses writes made since the last save.
    /// </summary>
    public async Task<StopResult> StopAsync(CancellationToken cancellationToken = default)
    {
        var process = _redisProcess;
        if (process == null || process.HasExited)
        {
            _logger?.LogDebug("Redis process is not running");
            return StopResult.NotRunning;
        }
        var result = StopResult.Graceful;

        _stopping = true;
        _logger?.LogInformation("Stopping Redis (graceful timeout {TimeoutMs} ms)...", _config.GracefulShutdownTimeoutMs);

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(_config.GracefulShutdownTimeoutMs);

        var exited = WaitForExitAsync(process, deadline.Token);
        using var cli = StartCli("SHUTDOWN");

        try
        {
            await exited;
            _logger?.LogInformation("Redis exited gracefully");
        }
        catch (OperationCanceledException)
        {
            _logger?.LogError("Redis did not exit within {TimeoutMs} ms; force-killing it. Unsaved writes are lost.", _config.GracefulShutdownTimeoutMs);
            result = StopResult.ForceKilled;
            try
            {
                process.Kill(entireProcessTree: true);
            }
            catch (Exception ex)
            {
                _logger?.LogError(ex, "Failed to kill the Redis process");
            }
        }
        finally
        {
            await LogCliResultAsync(cli);
        }

        // Let the stdout/stderr readers drain Redis's last lines (its
        // shutdown messages) into the log files before they are closed.
        try { process.WaitForExit(2000); } catch { }

        CleanupProcess();
        return result;
    }

    /// <summary>
    /// Starts "redis-cli -h host -p port command". The password from
    /// requirepass is passed through the REDISCLI_AUTH environment variable so
    /// it never appears on a command line.
    /// </summary>
    private Process? StartCli(string command)
    {
        var redisCliPath = Path.Combine(AppContext.BaseDirectory, "redis-cli.exe");
        if (!File.Exists(redisCliPath))
        {
            _logger?.LogWarning("redis-cli.exe not found; cannot send {Command}", command);
            return null;
        }

        try
        {
            var connection = RedisConnectionSettings.FromConfigFile(Path.GetFullPath(_config.ConfigFilePath));
            var args = _config.BuildCliArguments(connection, command);
            _logger?.LogInformation("Sending: redis-cli {Args}", args);

            var startInfo = new ProcessStartInfo(redisCliPath, args)
            {
                WorkingDirectory = AppContext.BaseDirectory,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            startInfo.Environment.Remove("REDISCLI_AUTH");
            if (!string.IsNullOrEmpty(connection.Password))
                startInfo.Environment["REDISCLI_AUTH"] = connection.Password;

            var cli = Process.Start(startInfo);
            if (cli != null)
            {
                _cliStdout = cli.StandardOutput.ReadToEndAsync();
                _cliStderr = cli.StandardError.ReadToEndAsync();
            }
            return cli;
        }
        catch (Exception ex)
        {
            _logger?.LogWarning(ex, "Failed to start redis-cli {Command}", command);
            return null;
        }
    }

    /// <summary>
    /// Waits for redis-cli and returns what it printed; null if it could not be
    /// started or did not finish in time (it is ended then).
    /// </summary>
    private async Task<string?> WaitForCliAsync(Process? cli, int timeoutMs)
    {
        if (cli == null)
            return null;

        try
        {
            using var wait = new CancellationTokenSource(timeoutMs);
            await cli.WaitForExitAsync(wait.Token);
        }
        catch (OperationCanceledException)
        {
            try { cli.Kill(); } catch { }
            _logger?.LogWarning("redis-cli did not finish within {TimeoutMs} ms", timeoutMs);
            return null;
        }

        var stdout = _cliStdout != null ? await _cliStdout : "";
        var stderr = _cliStderr != null ? await _cliStderr : "";
        return (stdout + stderr).Trim();
    }

    /// <summary>
    /// Logs what redis-cli SHUTDOWN printed (for example an auth error, or Redis
    /// refusing to shut down because the save failed).
    /// </summary>
    private async Task LogCliResultAsync(Process? cli)
    {
        var output = await WaitForCliAsync(cli, 2000);
        if (cli == null || output == null)
            return;

        if (output.Length > 0)
            _logger?.LogWarning("redis-cli SHUTDOWN output (exit code {ExitCode}): {Output}", cli.ExitCode, output);
        else
            _logger?.LogDebug("redis-cli SHUTDOWN exit code {ExitCode}", cli.ExitCode);
    }

    /// <summary>
    /// Wait asynchronously for the process to exit (does not block the thread pool)
    /// </summary>
    private static Task WaitForExitAsync(Process process, CancellationToken cancellationToken)
    {
        if (process.HasExited)
            return Task.CompletedTask;

        var tcs = new TaskCompletionSource<bool>();

        void OnExited(object? sender, EventArgs e)
        {
            process.Exited -= OnExited;
            tcs.TrySetResult(true);
        }

        process.Exited += OnExited;

        // Handle the case where it has already exited
        if (process.HasExited)
        {
            process.Exited -= OnExited;
            return Task.CompletedTask;
        }

        // Register for cancellation
        cancellationToken.Register(() =>
        {
            process.Exited -= OnExited;
            tcs.TrySetCanceled(cancellationToken);
        });

        return tcs.Task;
    }

    private void OnProcessExited(object? sender, EventArgs e)
    {
        var process = sender as Process;
        try
        {
            // Let the async stdout/stderr readers drain, so Redis's last
            // messages (e.g. a startup error) reach the log before cleanup.
            process?.WaitForExit();
        }
        catch { }
        var exitCode = process?.ExitCode ?? -1;
        if (_stopping)
            _logger?.LogInformation("Redis process exited, exit code: {ExitCode}", exitCode);
        else
            _logger?.LogWarning("Redis process exited unexpectedly, exit code: {ExitCode}", exitCode);

        ProcessExited?.Invoke(this, new ProcessExitedEventArgs(exitCode, process?.StartTime ?? DateTime.MinValue, DateTime.Now));

        CleanupProcess();
    }

    /// <summary>
    /// Opens &lt;name&gt;.out.log and &lt;name&gt;.err.log when file logging is
    /// on. Opening applies the log mode (e.g. "roll" moves the previous run's
    /// files to *.old), so this runs once per start, like WinSW.
    /// </summary>
    private void OpenOutputLogs()
    {
        CloseOutputLogs();

        var log = _config.Log;
        if (log == null || !log.WritesRedisOutput)
            return;

        try
        {
            _stdoutLog = log.OpenRedisStdout();
            _stderrLog = log.OpenRedisStderr();
            _logger?.LogInformation("Redis output goes to {Out} and {Err} (log mode {Mode})",
                _stdoutLog.Path, _stderrLog.Path, LogSettings.FormatMode(log.Mode));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger?.LogError(ex, "Cannot open the Redis output log files in {Directory}; Redis output goes to the wrapper log instead", log.Directory);
            CloseOutputLogs();
        }
    }

    private void CloseOutputLogs()
    {
        _stdoutLog?.Dispose();
        _stdoutLog = null;
        _stderrLog?.Dispose();
        _stderrLog = null;
    }

    private void OnOutputDataReceived(object sender, DataReceivedEventArgs e)
    {
        if (e.Data == null)
            return;

        if (TryWrite(_stdoutLog, e.Data))
            return;

        if (e.Data.Length > 0)
        {
            _logger?.LogInformation("[Redis] {Data}", e.Data);
        }
    }

    private void OnErrorDataReceived(object sender, DataReceivedEventArgs e)
    {
        if (e.Data == null)
            return;

        // stderr also goes to the logger, so errors reach the event log too.
        TryWrite(_stderrLog, e.Data);
        if (e.Data.Length > 0)
        {
            _logger?.LogError("[Redis] {Data}", e.Data);
        }
    }

    private static bool TryWrite(RollingLogFile? file, string line)
    {
        if (file == null)
            return false;

        try
        {
            file.WriteLine(line);
            return true;
        }
        catch (IOException)
        {
            return false;
        }
    }

    private void CleanupProcess()
    {
        if (_redisProcess != null)
        {
            try
            {
                _redisProcess.Exited -= OnProcessExited;
                _redisProcess.OutputDataReceived -= OnOutputDataReceived;
                _redisProcess.ErrorDataReceived -= OnErrorDataReceived;
                _redisProcess.Dispose();
            }
            catch { }
            _redisProcess = null;
        }

        CloseOutputLogs();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        CleanupProcess();
        _claim?.Dispose();
        _startLock.Dispose();
    }
}

/// <summary>
/// How StopAsync ended Redis.
/// </summary>
public enum StopResult
{
    /// <summary>Redis was not running.</summary>
    NotRunning,
    /// <summary>Redis shut down by itself after SHUTDOWN (it saved according to redis.conf).</summary>
    Graceful,
    /// <summary>Redis did not exit in time and was killed; unsaved writes are lost.</summary>
    ForceKilled
}

/// <summary>
/// Process exit event arguments
/// </summary>
public class ProcessExitedEventArgs(int exitCode, DateTime startTime, DateTime exitTime) : EventArgs
{
    public int ExitCode { get; } = exitCode;
    public DateTime StartTime { get; } = startTime;
    public DateTime ExitTime { get; } = exitTime;
    public TimeSpan Duration => ExitTime - StartTime;
}
