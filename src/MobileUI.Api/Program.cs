using System.Security.Cryptography.X509Certificates;
using System.Linq;
using System.Text.Json;
using MobileUI.Api.Endpoints;
using MobileUI.Api.Middleware;
using MobileUI.Api.Services;
using static MobileUI.Api.Middleware.AuditLoggingMiddleware;

static void ConfigureHttps(Microsoft.AspNetCore.Server.Kestrel.Core.ListenOptions listenOptions, string thumbprint)
{
    foreach (var location in new[] { StoreLocation.CurrentUser, StoreLocation.LocalMachine })
    {
        var store = new X509Store(StoreName.My, location);
        store.Open(OpenFlags.ReadOnly);
        var certs = store.Certificates.Find(X509FindType.FindByThumbprint, thumbprint, false);
        if (certs.Count > 0)
        {
            listenOptions.UseHttps(certs[0]);
            store.Close();
            return;
        }
        store.Close();
    }

    Console.WriteLine("Warning: Certificate not found in CurrentUser or LocalMachine store. HTTPS disabled.");
}

static bool IsLocalInterfaceAddress(string ip)
{
    var target = System.Net.IPAddress.Parse(ip);
    return System.Net.NetworkInformation.NetworkInterface.GetAllNetworkInterfaces()
        .SelectMany(nic => nic.GetIPProperties().UnicastAddresses)
        .Any(addr => addr.Address.Equals(target));
}

// NetworkInterface.GetAllNetworkInterfaces() can hang indefinitely when a
// virtual adapter (e.g. Tailscale's WinTun driver) is queried from a
// non-interactive service context — seen in production as the scheduled
// task's instance never binding to any port. Bound it so startup can never
// stall forever regardless of the caller's account/session.
static bool IsLocalInterfaceAddressWithTimeout(string ip, TimeSpan timeout, out bool timedOut)
{
    var task = Task.Run(() => IsLocalInterfaceAddress(ip));
    if (task.Wait(timeout))
    {
        timedOut = false;
        return task.Result;
    }

    timedOut = true;
    return false;
}

// Resolved by reading the same persisted-profile file ActiveProfileService reads,
// rather than resolving the DI-registered service itself — the DI container
// doesn't exist yet this early, and startup/bind logging needs a path before
// builder.Build() runs.
static string ResolveActiveProfileForLogging(IConfiguration configuration)
{
    try
    {
        var stateFilePath = configuration["ActiveProfileStateFilePath"]
            ?? Path.Combine(AppContext.BaseDirectory, "state", "active_profile.json");

        if (File.Exists(stateFilePath))
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(stateFilePath));
            var name = doc.RootElement.GetProperty("profile").GetString();
            if (!string.IsNullOrEmpty(name))
                return name;
        }
    }
    catch
    {
        // Fall through to the configured default — profile resolution must
        // never itself prevent startup.
    }

    return configuration["DefaultProfile"] ?? "default";
}

static string ResolveStartupLogPath(IConfiguration configuration, string activeProfile)
{
    var auditLogPath = configuration["Audit:LogFilePath"];
    var logsDir = !string.IsNullOrEmpty(auditLogPath)
        ? Path.GetDirectoryName(auditLogPath)!
        : Path.Combine(AppContext.BaseDirectory, "logs");

    Directory.CreateDirectory(logsDir);
    return Path.Combine(logsDir, $"startup-{activeProfile.ToLowerInvariant()}.log");
}

static void LogStartup(string logPath, string message)
{
    try
    {
        LogFileRotator.RotateOnFirstUse(logPath);
        File.AppendAllText(logPath, $"{DateTimeOffset.UtcNow:O} {message}{Environment.NewLine}");
    }
    catch
    {
        // Startup logging must never itself prevent startup.
    }
}

// Builds a fresh, fully-wired WebApplication from scratch. Kestrel marks itself
// "already started" the instant StartAsync is called, even if the bind failed —
// a second StartAsync on the same instance throws InvalidOperationException
// regardless of whether the port has since freed up. Retrying therefore needs a
// brand new WebApplicationBuilder/WebApplication per attempt, not a reused one.
static WebApplication CreateApplication(string[] args, string startupLogPath)
{
    var builder = WebApplication.CreateBuilder(args);

    builder.Services.Configure<AuditOptions>(builder.Configuration.GetSection("Audit"));
    builder.Services.AddHttpClient();
    builder.Services.AddSingleton<IActiveProfileService, ActiveProfileService>();
    builder.Services.AddSingleton<IApiKeyValidator, ApiKeyValidator>();
    builder.Services.AddSingleton<IStatusReader, StatusReader>();
    builder.Services.AddSingleton<IJournalReader, JournalReader>();
    builder.Services.AddSingleton<ICommandManager, CommandManager>();
    builder.Services.AddSingleton<IPriceFetcher>(sp =>
    {
        var httpClientFactory = sp.GetRequiredService<IHttpClientFactory>();
        var logger = sp.GetRequiredService<ILogger<PriceFetcher>>();
        var httpClient = httpClientFactory.CreateClient();
        return new PriceFetcher(httpClient, logger);
    });

    builder.WebHost.ConfigureKestrel(serverOptions =>
    {
        var isDevelopment = builder.Environment.IsDevelopment();
        var certificateThumbprint = builder.Configuration["Security:CertificateThumbprint"]
            ?? Environment.GetEnvironmentVariable("CERTIFICATE_THUMBPRINT")
            ?? throw new InvalidOperationException("Certificate thumbprint not configured");

        var tailscaleIp = builder.Configuration["Security:TailscaleInterfaceIp"]
            ?? Environment.GetEnvironmentVariable("TAILSCALE_INTERFACE_IP");

        if (isDevelopment)
        {
            serverOptions.ListenAnyIP(5000);
            serverOptions.ListenAnyIP(5001, listenOptions => ConfigureHttps(listenOptions, certificateThumbprint));
        }
        else
        {
            // Kestrel's Listen() only registers configuration here; the actual socket bind happens later
            // inside app.Run(), so a try/catch around Listen() can never observe a bad-address failure.
            // Check the address is actually assigned to a local interface before registering it.
            var timedOut = false;
            var matched = !string.IsNullOrEmpty(tailscaleIp)
                && IsLocalInterfaceAddressWithTimeout(tailscaleIp, TimeSpan.FromSeconds(5), out timedOut);

            if (!string.IsNullOrEmpty(tailscaleIp) && timedOut)
            {
                LogStartup(startupLogPath, $"WARNING: interface enumeration for {tailscaleIp} timed out after 5s; falling back to 0.0.0.0");
                Console.WriteLine($"Warning: checking Tailscale interface {tailscaleIp} timed out. Binding to 0.0.0.0 instead.");
            }

            if (matched)
            {
                LogStartup(startupLogPath, $"Binding to Tailscale interface: {tailscaleIp}");
                Console.WriteLine($"Binding to Tailscale interface: {tailscaleIp}");
                serverOptions.Listen(System.Net.IPAddress.Parse(tailscaleIp!), 5001,
                    listenOptions => ConfigureHttps(listenOptions, certificateThumbprint));
            }
            else
            {
                if (!string.IsNullOrEmpty(tailscaleIp) && !timedOut)
                {
                    LogStartup(startupLogPath, $"Configured Tailscale IP {tailscaleIp} is not assigned to any local interface. Binding to 0.0.0.0 instead.");
                    Console.WriteLine($"Configured Tailscale IP {tailscaleIp} is not assigned to any local interface. Binding to 0.0.0.0 instead.");
                }
                else if (string.IsNullOrEmpty(tailscaleIp))
                {
                    LogStartup(startupLogPath, "No Tailscale IP configured. Binding to 0.0.0.0");
                    Console.WriteLine("No Tailscale IP configured. Binding to 0.0.0.0");
                }

                serverOptions.ListenAnyIP(5001, listenOptions => ConfigureHttps(listenOptions, certificateThumbprint));
            }
        }
    });

    var app = builder.Build();

    app.UseDefaultFiles();
    app.UseStaticFiles();

    app.UseMiddleware<AuditLoggingMiddleware>();
    app.UseMiddleware<ApiKeyAuthenticationMiddleware>();

    app.MapPositionsEndpoints();
    app.MapProfileEndpoints();

    var tradeCommandsEnabled = app.Configuration.GetValue<bool>("Features:TradeCommands");
    if (tradeCommandsEnabled)
    {
        app.MapTradeEndpoints();
    }

    return app;
}

var earlyConfiguration = WebApplication.CreateBuilder(args).Configuration;
var activeProfileForLogging = ResolveActiveProfileForLogging(earlyConfiguration);
var startupLogPath = ResolveStartupLogPath(earlyConfiguration, activeProfileForLogging);

var ownPid = Environment.ProcessId;
var parentPid = PortConflictHelper.TryGetParentProcessId(ownPid);
LogStartup(startupLogPath, $"Startup beginning (profile: {activeProfileForLogging}, pid: {ownPid}, ppid: {parentPid?.ToString() ?? "unknown"})");

// Makes a simultaneous dual launch (e.g. a double logon-trigger fire) structurally
// impossible rather than diagnosed after the fact: only one process can ever hold
// this mutex, so a second launch fails fast here instead of racing Kestrel for the port.
const string SingleInstanceMutexName = @"Global\MobileUI.Api.SingleInstance";
using var singleInstanceMutex = new Mutex(initiallyOwned: true, SingleInstanceMutexName, out var acquiredSingleInstanceLock);
if (!acquiredSingleInstanceLock)
{
    LogStartup(startupLogPath, "FATAL: another MobileUI.Api instance already holds the single-instance mutex; exiting");
    Console.Error.WriteLine("ERROR: another MobileUI.Api instance is already running (single-instance mutex held). Exiting.");
    Environment.Exit(1);
    return;
}

// Scheduled Task already retries the whole process at the task level (RestartCount 3 /
// RestartInterval 1min), so this only covers the short, transient stale-socket window —
// it does not stack a long retry on top of that.
var portRetryBackoffs = new[] { TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(4), TimeSpan.FromSeconds(8) };
var totalAttempts = portRetryBackoffs.Length + 1;
WebApplication? app = null;
var started = false;

for (var attempt = 1; attempt <= totalAttempts; attempt++)
{
    try
    {
        app = CreateApplication(args, startupLogPath);
        LogStartup(startupLogPath, $"Build() succeeded (attempt {attempt}/{totalAttempts})");
    }
    catch (Exception ex)
    {
        LogStartup(startupLogPath, $"FATAL during Build(): {ex.GetType().Name}: {ex.Message}\n{ex.StackTrace}");
        Console.Error.WriteLine($"FATAL during Build(): {ex.GetType().Name}: {ex.Message}");
        Environment.Exit(1);
        return;
    }

    try
    {
        LogStartup(startupLogPath, $"Calling StartAsync() (attempt {attempt}/{totalAttempts})");
        await app.StartAsync();
        started = true;
        break;
    }
    catch (IOException ex) when (ex.Message.Contains("already in use"))
    {
        await app.DisposeAsync();

        if (attempt == totalAttempts)
        {
            LogStartup(startupLogPath, $"FATAL: port already in use after {attempt} attempts: {ex.Message}");
            Console.Error.WriteLine("ERROR: Port 5000/5001 already in use — is another MobileUI.Api instance running?");
            Console.Error.WriteLine($"Details: {ex.Message}");
            Console.Error.WriteLine();
            var diagnosticMessage = PortConflictHelper.BuildDiagnosticMessage(new HashSet<int> { 5000, 5001 });
            Console.Error.WriteLine(diagnosticMessage);
            LogStartup(startupLogPath, diagnosticMessage);
            Environment.Exit(1);
            return;
        }

        var backoff = portRetryBackoffs[attempt - 1];
        LogStartup(startupLogPath, $"WARNING: port already in use (attempt {attempt}/{totalAttempts}): {ex.Message}; retrying in {backoff.TotalSeconds}s");
        LogStartup(startupLogPath, PortConflictHelper.BuildDiagnosticMessage(new HashSet<int> { 5000, 5001 }));
        await Task.Delay(backoff);
    }
    catch (Exception ex)
    {
        await app.DisposeAsync();
        LogStartup(startupLogPath, $"FATAL: {ex.GetType().Name}: {ex.Message}\n{ex.StackTrace}");
        Console.Error.WriteLine($"FATAL: {ex.GetType().Name}: {ex.Message}");
        Environment.Exit(1);
        return;
    }
}

if (started && app is not null)
{
    LogStartup(startupLogPath, "Kestrel started; waiting for shutdown");
    await app.WaitForShutdownAsync();
    await app.StopAsync();
    await app.DisposeAsync();
}
