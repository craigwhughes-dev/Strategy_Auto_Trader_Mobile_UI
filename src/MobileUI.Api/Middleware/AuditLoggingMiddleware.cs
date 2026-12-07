using Microsoft.Extensions.Options;
using MobileUI.Api.Services;

namespace MobileUI.Api.Middleware;

public class AuditOptions
{
    public string? LogFilePath { get; set; }
}

public class AuditLoggingMiddleware
{
    private readonly RequestDelegate _next;
    private readonly ILogger<AuditLoggingMiddleware> _logger;
    private readonly IActiveProfileService _activeProfileService;
    private readonly string? _auditLogDir;
    private readonly string? _auditLogStem;
    private readonly string? _auditLogExt;
    private readonly object _fileLock = new();

    public AuditLoggingMiddleware(
        RequestDelegate next,
        ILogger<AuditLoggingMiddleware> logger,
        IOptions<AuditOptions> options,
        IActiveProfileService activeProfileService)
    {
        _next = next;
        _logger = logger;
        _activeProfileService = activeProfileService;

        var configuredPath = options.Value.LogFilePath;
        if (!string.IsNullOrEmpty(configuredPath))
        {
            _auditLogDir = Path.GetDirectoryName(configuredPath);
            _auditLogStem = Path.GetFileNameWithoutExtension(configuredPath);
            _auditLogExt = Path.GetExtension(configuredPath);
        }
    }

    // Live and Paper share one running instance (switchable at runtime), so the
    // audit/error log path is resolved per-request against whichever profile is
    // active right now rather than fixed once at startup.
    private string? BuildProfileLogPath(string stem)
    {
        if (_auditLogDir is null || _auditLogStem is null)
            return null;

        var profile = _activeProfileService.CurrentProfile.ToLowerInvariant();
        return Path.Combine(_auditLogDir, $"{stem}-{profile}{_auditLogExt}");
    }

    public async Task InvokeAsync(HttpContext context)
    {
        var request = context.Request;
        var sourceIp = context.Connection.RemoteIpAddress?.ToString() ?? "unknown";
        var timestamp = DateTime.UtcNow.ToString("O");
        var method = request.Method;
        var path = request.Path.ToString();

        try
        {
            await _next(context);

            var statusCode = context.Response.StatusCode;
            var logMessage = $"{timestamp} | {sourceIp} | {method} {path} | Status: {statusCode}";

            _logger.LogInformation(logMessage);

            var auditLogPath = BuildProfileLogPath("audit");
            if (auditLogPath is not null)
            {
                LogToFile(auditLogPath, logMessage);
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error processing request from {SourceIp} {Method} {Path}", sourceIp, method, path);

            var errorLogPath = BuildProfileLogPath("errors");
            if (errorLogPath is not null)
            {
                LogToFile(errorLogPath, $"{timestamp} | {sourceIp} | {method} {path} | {ex}");
            }

            throw;
        }
    }

    private void LogToFile(string path, string message)
    {
        try
        {
            var directory = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(directory) && !Directory.Exists(directory))
                Directory.CreateDirectory(directory);

            lock (_fileLock)
            {
                LogFileRotator.RotateOnFirstUse(path);
                File.AppendAllText(path, message + Environment.NewLine);
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to write audit log to {Path}", path);
        }
    }
}
