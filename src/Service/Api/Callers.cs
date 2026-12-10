using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Ledger;

namespace Service.Api;

/// <summary>Who holds which key. Keys are random 32-byte tokens; only their SHA-256 is stored.</summary>
public sealed class Callers(IDbContextFactory<LedgerDb> dbs, TimeProvider? clock = null)
{
    // ponytail: positive lookups cached for a minute, so a revoke takes up to a minute to bite
    private readonly ConcurrentDictionary<string, (string Name, DateTimeOffset Until)> _known = new();
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;

    public static string Hash(string key) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(key)));

    public async Task<string?> Identify(string key, CancellationToken ct)
    {
        var hash = Hash(key);
        var now = _clock.GetUtcNow();
        if (_known.TryGetValue(hash, out var hit) && hit.Until > now) return hit.Name;

        await using var db = await dbs.CreateDbContextAsync(ct);
        var name = await db.Callers
            .Where(c => c.KeyHash == hash && c.RevokedAt == null)
            .Select(c => c.Name)
            .SingleOrDefaultAsync(ct);
        if (name is null) { _known.TryRemove(hash, out _); return null; }

        _known[hash] = (name, now.AddMinutes(1));
        return name;
    }

    public async Task<string> Issue(string name, CancellationToken ct)
    {
        var key = "comms_" + Convert.ToBase64String(RandomNumberGenerator.GetBytes(32))
            .TrimEnd('=').Replace('+', '-').Replace('/', '_');
        await using var db = await dbs.CreateDbContextAsync(ct);
        db.Callers.Add(new CallerRow { Name = name, KeyHash = Hash(key), CreatedAt = _clock.GetUtcNow() });
        await db.SaveChangesAsync(ct);
        return key;
    }

    public async Task<bool> Revoke(string name, CancellationToken ct)
    {
        await using var db = await dbs.CreateDbContextAsync(ct);
        var caller = await db.Callers.SingleOrDefaultAsync(c => c.Name == name && c.RevokedAt == null, ct);
        if (caller is null) return false;
        caller.RevokedAt = _clock.GetUtcNow();
        await db.SaveChangesAsync(ct);
        _known.Clear();
        return true;
    }
}

/// <summary>Every /v1 request names its caller with `Authorization: Bearer &lt;key&gt;`, or it is refused.</summary>
public sealed class RequireCaller(Callers callers, ILogger<RequireCaller> log) : IEndpointFilter
{
    private const string Item = "caller";

    public static string Of(HttpContext http) => (string)http.Items[Item]!;

    public async ValueTask<object?> InvokeAsync(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
    {
        var http = context.HttpContext;
        var header = http.Request.Headers.Authorization.ToString();
        var key = header.StartsWith("Bearer ", StringComparison.Ordinal) ? header[7..].Trim() : "";
        var caller = key.Length == 0 ? null : await callers.Identify(key, http.RequestAborted);
        if (caller is null) return Results.Problem("unknown or missing caller key", statusCode: 401);

        http.Items[Item] = caller;
        // One line per request, by caller.
        log.LogInformation("request {Caller} {Method} {Path}", caller, http.Request.Method, http.Request.Path);
        // Everything logged while this request runs names its caller.
        using (log.BeginScope(new Dictionary<string, object> { ["caller"] = caller }))
            return await next(context);
    }
}

/// <summary>`callers add &lt;name&gt;` prints a new key once; `callers revoke &lt;name&gt;` cuts that caller off.</summary>
public static class CallerCommands
{
    public static async Task<int> Run(IServiceProvider services, string[] args)
    {
        var callers = services.GetRequiredService<Callers>();
        switch (args)
        {
            case ["add", var name]:
                Console.WriteLine(await callers.Issue(name, CancellationToken.None));
                return 0;
            case ["revoke", var name]:
                var revoked = await callers.Revoke(name, CancellationToken.None);
                Console.WriteLine(revoked ? $"revoked {name}" : $"no active caller {name}");
                return revoked ? 0 : 1;
            default:
                Console.Error.WriteLine("usage: callers add <name> | callers revoke <name>");
                return 2;
        }
    }
}
