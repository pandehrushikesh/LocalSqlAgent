using System.Collections.Concurrent;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using SqlAgent.Core.Configuration;
using SqlAgent.Core.Models;
using SqlAgent.Execution;
using SqlAgent.Templates;

namespace SqlAgent.Web.Security;

public sealed record AuthenticatedV3Client(
    string ClientId,
    int RateLimitPerMinute,
    IReadOnlyList<string> AllowedTemplates,
    bool IsLoopbackLocal)
{
    public bool CanAccessTemplate(RegisteredTemplate template)
    {
        if (IsLoopbackLocal)
        {
            return true;
        }

        var clientAllows = AllowedTemplates.Any(t =>
            t == "*" || string.Equals(t, template.Definition.Id, StringComparison.OrdinalIgnoreCase));
        if (!clientAllows)
        {
            return false;
        }

        var templateAllows = template.Definition.EffectiveAllowedClients;
        return templateAllows.Count == 0
               || templateAllows.Any(c => c == "*" || string.Equals(c, ClientId, StringComparison.OrdinalIgnoreCase));
    }
}

public static class V3ApiKeyAuthenticator
{
    public const string HeaderName = "X-Api-Key";

    public static string ComputeKeySha256(string plaintextKey)
    {
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(plaintextKey));
        return Convert.ToHexStringLower(bytes);
    }

    public static bool IsValidSha256Hex(string? hex)
    {
        if (string.IsNullOrWhiteSpace(hex) || hex.Trim().Length != 64)
        {
            return false;
        }

        return hex.Trim().All(c => Uri.IsHexDigit(c));
    }

    public static AuthenticatedV3Client? Authenticate(string? plaintextKey, V3Options options)
    {
        if (string.IsNullOrWhiteSpace(plaintextKey))
        {
            return null;
        }

        var incomingHash = SHA256.HashData(Encoding.UTF8.GetBytes(plaintextKey.Trim()));

        foreach (var client in options.Clients)
        {
            if (!client.Enabled || !IsValidSha256Hex(client.ApiKeySha256))
            {
                continue;
            }

            var expectedHash = Convert.FromHexString(client.ApiKeySha256.Trim());
            if (CryptographicOperations.FixedTimeEquals(incomingHash, expectedHash))
            {
                return new AuthenticatedV3Client(
                    ClientId: client.ClientId,
                    RateLimitPerMinute: Math.Max(1, client.RateLimitPerMinute ?? options.DefaultRateLimitPerMinute),
                    AllowedTemplates: client.AllowedTemplates,
                    IsLoopbackLocal: false);
            }
        }

        return null;
    }

    public static bool IsLoopbackIp(IPAddress? address)
    {
        if (address is null)
        {
            return true;
        }

        if (IPAddress.IsLoopback(address))
        {
            return true;
        }

        if (address.IsIPv4MappedToIPv6 && IPAddress.IsLoopback(address.MapToIPv4()))
        {
            return true;
        }

        return false;
    }
}

public sealed class V3RateLimiter
{
    private readonly ConcurrentDictionary<string, ClientWindow> _windows = new(StringComparer.OrdinalIgnoreCase);

    public (bool Allowed, int Limit, int Remaining, int RetryAfterSeconds) TryAcquire(string clientId, int limitPerMinute)
    {
        var limit = Math.Max(1, limitPerMinute);
        var now = DateTimeOffset.UtcNow;
        var window = _windows.GetOrAdd(clientId, _ => new ClientWindow(now));

        lock (window)
        {
            var elapsed = now - window.WindowStartUtc;
            if (elapsed >= TimeSpan.FromMinutes(1))
            {
                window.WindowStartUtc = now;
                window.Count = 0;
            }

            if (window.Count >= limit)
            {
                var retryAfter = Math.Max(1, (int)Math.Ceiling((TimeSpan.FromMinutes(1) - elapsed).TotalSeconds));
                return (false, limit, 0, retryAfter);
            }

            window.Count++;
            return (true, limit, Math.Max(0, limit - window.Count), 0);
        }
    }

    private sealed class ClientWindow
    {
        public DateTimeOffset WindowStartUtc;
        public int Count;

        public ClientWindow(DateTimeOffset start)
        {
            WindowStartUtc = start;
        }
    }
}

/// <summary>
/// Enforces strict network isolation, constant-time SHA-256 API key authentication, and per-client rate limiting
/// for V3 template endpoints. Non-loopback callers can NEVER access LLM, DML, schema, audit, or promote endpoints.
/// </summary>
public sealed class V3AccessMiddleware
{
    public const string ClientItemKey = "V3Client";

    private readonly RequestDelegate _next;
    private readonly V3Options _v3Options;
    private readonly V3RateLimiter _rateLimiter;
    private readonly IAuditLogger _audit;
    private readonly GovernanceOptions _governance;

    public V3AccessMiddleware(
        RequestDelegate next,
        V3Options v3Options,
        V3RateLimiter rateLimiter,
        IAuditLogger audit,
        GovernanceOptions governance)
    {
        _next = next;
        _v3Options = v3Options;
        _rateLimiter = rateLimiter;
        _audit = audit;
        _governance = governance;
    }

    public async Task InvokeAsync(HttpContext context)
    {
        var path = context.Request.Path.Value ?? "/";
        var isLoopback = V3ApiKeyAuthenticator.IsLoopbackIp(context.Connection.RemoteIpAddress);
        var isV3Health = path.Equals("/api/v3/health", StringComparison.OrdinalIgnoreCase);
        var isV3TemplatePath = path.StartsWith("/api/v3/templates", StringComparison.OrdinalIgnoreCase);
        var isV3AdminPath = path.Equals("/api/v3/templates/promote", StringComparison.OrdinalIgnoreCase)
                            || path.Equals("/api/v3/templates/inspect-params", StringComparison.OrdinalIgnoreCase)
                            || path.Equals("/api/v3/templates/reload", StringComparison.OrdinalIgnoreCase)
                            || HttpMethods.IsDelete(context.Request.Method);
        var isV3ExecutePath = isV3TemplatePath
                              && HttpMethods.IsPost(context.Request.Method)
                              && path.EndsWith("/execute", StringComparison.OrdinalIgnoreCase);

        // 1. Strict non-loopback isolation
        if (!isLoopback)
        {
            if (_v3Options.ExposureMode != V3ExposureMode.LanAppOnly)
            {
                context.Response.StatusCode = StatusCodes.Status403Forbidden;
                await context.Response.WriteAsJsonAsync(new { error = "Remote access is disabled (V3 ExposureMode is LoopbackOnly)." });
                return;
            }

            if (!isV3Health && (!isV3TemplatePath || isV3AdminPath))
            {
                await _audit.WriteAsync(new AuditEntry(
                    DateTimeOffset.UtcNow, _governance.Mode.ToString(), "v3-gateway",
                    $"[blocked remote access: {context.Request.Method} {path}]", [], null,
                    false, ["Non-loopback access denied for operator/admin endpoint."], 0, false, null, null, 0,
                    "FORBIDDEN_REMOTE_PATH", Action: "V3_AUTH_DENIED", StatementKind: "Other"), context.RequestAborted);

                context.Response.StatusCode = StatusCodes.Status403Forbidden;
                await context.Response.WriteAsJsonAsync(new { error = "Only /api/v3/health and read-only /api/v3/templates/* endpoints are exposed to non-loopback clients." });
                return;
            }
        }

        // 2. API key authentication for V3 template endpoints (mandatory on non-loopback or when configured)
        if (isV3TemplatePath && !isV3AdminPath)
        {
            var requireKey = !isLoopback || _v3Options.RequireApiKeyOnTemplates;
            AuthenticatedV3Client? client;

            if (requireKey)
            {
                var apiKey = context.Request.Headers[V3ApiKeyAuthenticator.HeaderName].ToString();
                client = V3ApiKeyAuthenticator.Authenticate(apiKey, _v3Options);
                if (client is null)
                {
                    await _audit.WriteAsync(new AuditEntry(
                        DateTimeOffset.UtcNow, _governance.Mode.ToString(), "v3-gateway",
                        $"[invalid/missing API key: {context.Request.Method} {path}]", [], null,
                        false, ["Missing or invalid X-Api-Key header."], 0, false, null, null, 0,
                        "UNAUTHORIZED", Action: "V3_AUTH_DENIED", StatementKind: "Other"), context.RequestAborted);

                    context.Response.StatusCode = StatusCodes.Status401Unauthorized;
                    await context.Response.WriteAsJsonAsync(new { error = "Missing or invalid X-Api-Key header." });
                    return;
                }
            }
            else
            {
                client = new AuthenticatedV3Client(
                    ClientId: "local-loopback",
                    RateLimitPerMinute: Math.Max(1, _v3Options.DefaultRateLimitPerMinute),
                    AllowedTemplates: ["*"],
                    IsLoopbackLocal: true);
            }

            context.Items[ClientItemKey] = client;

            // 3. Per-client rate limiting on execute endpoints
            if (isV3ExecutePath)
            {
                var (allowed, limit, remaining, retryAfter) = _rateLimiter.TryAcquire(client.ClientId, client.RateLimitPerMinute);
                context.Response.Headers["X-RateLimit-Limit"] = limit.ToString();
                context.Response.Headers["X-RateLimit-Remaining"] = remaining.ToString();

                if (!allowed)
                {
                    context.Response.Headers["Retry-After"] = retryAfter.ToString();
                    await _audit.WriteAsync(new AuditEntry(
                        DateTimeOffset.UtcNow, _governance.Mode.ToString(), "v3-gateway",
                        $"[rate limited: {client.ClientId} -> {path}]", [], null,
                        false, [$"Rate limit exceeded ({limit}/min)."], 0, false, null, null, 0,
                        "RATE_LIMITED", Action: "V3_RATE_LIMITED", StatementKind: "Select"), context.RequestAborted);

                    context.Response.StatusCode = StatusCodes.Status429TooManyRequests;
                    await context.Response.WriteAsJsonAsync(new
                    {
                        error = $"Rate limit exceeded ({limit} requests/min).",
                        retryAfterSeconds = retryAfter
                    });
                    return;
                }
            }
        }

        await _next(context);
    }
}
