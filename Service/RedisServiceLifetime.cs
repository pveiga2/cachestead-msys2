using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.ServiceProcess;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Hosting.WindowsServices;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace RedisService.Service;

/// <summary>
/// .NET's Windows service, with two differences.
///
/// It stops when Windows is about to shut down, not when Windows is already
/// doing so. For that late moment Windows allows all services together only a
/// few seconds (WaitToKillServiceTimeout, 5 s on Server 2019), whatever
/// --shutdown-timeout says, and it tells Redis itself first, as it tells every
/// program with a console: a redis-server.exe that listens to that saves and
/// ends on its own, which looks like a crash from here. Before all that,
/// Windows asks the services that want to know (SERVICE_CONTROL_PRESHUTDOWN)
/// and waits for each as long as "install" has set.
///
/// And Windows refuses a stop while the service is still starting. .NET tells
/// Windows that it accepts one then, but ignores it; Windows waits for that
/// stop forever and refuses every later one (error 1061), so the service could
/// only be ended with the computer. A refused stop does no harm: it can simply
/// be sent again.
/// </summary>
[SupportedOSPlatform("windows")]
internal sealed class RedisServiceLifetime : WindowsServiceLifetime
{
    private readonly ILogger _logger;

    public RedisServiceLifetime(IHostEnvironment environment, IHostApplicationLifetime applicationLifetime,
        ILoggerFactory loggerFactory, IOptions<HostOptions> hostOptions, IOptions<WindowsServiceLifetimeOptions> serviceOptions)
        : base(environment, applicationLifetime, loggerFactory, hostOptions, serviceOptions)
    {
        _logger = loggerFactory.CreateLogger<RedisServiceLifetime>();
        AcceptedCommands(this) |= SERVICE_ACCEPT_PRESHUTDOWN; // .NET passes it to Windows before OnStart
    }

    /// <summary>Messages from Windows that .NET has no method for.</summary>
    protected override void OnCustomCommand(int command)
    {
        if (command == SERVICE_CONTROL_PRESHUTDOWN)
        {
            _logger.LogInformation("Windows is about to shut down; stopping Redis first");
            Stop(); // as "sc stop": reports the service as stopping, then as stopped
        }
        else
        {
            base.OnCustomCommand(command);
        }
    }

    // Where .NET keeps the messages the service accepts; it has no property for
    // this one. If a later .NET renames the field, the service doesn't start at
    // all, which the service tests notice.
    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_acceptedCommands")]
    private static extern ref int AcceptedCommands(ServiceBase service);

    /// <summary>
    /// Called while the service is starting. Once this returns, .NET reports it
    /// as running, and as accepting a stop again.
    /// </summary>
    protected override void OnStart(string[] args)
    {
        var status = new SERVICE_STATUS
        {
            dwServiceType = SERVICE_WIN32_OWN_PROCESS,
            dwCurrentState = SERVICE_START_PENDING,
            dwControlsAccepted = 0
        };
        SetServiceStatus(ServiceHandle, ref status); // if it fails, it is as without this class
        base.OnStart(args);
    }

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool SetServiceStatus(IntPtr hServiceStatus, ref SERVICE_STATUS lpServiceStatus);

    private const uint SERVICE_WIN32_OWN_PROCESS = 0x10;
    private const uint SERVICE_START_PENDING = 0x2;
    private const int SERVICE_ACCEPT_PRESHUTDOWN = 0x100;
    private const int SERVICE_CONTROL_PRESHUTDOWN = 0xF;

    [StructLayout(LayoutKind.Sequential)]
    private struct SERVICE_STATUS
    {
        public uint dwServiceType;
        public uint dwCurrentState;
        public uint dwControlsAccepted;
        public uint dwWin32ExitCode;
        public uint dwServiceSpecificExitCode;
        public uint dwCheckPoint;
        public uint dwWaitHint;
    }
}
