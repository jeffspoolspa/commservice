using System.Security.Cryptography;
using System.Text;
using Microsoft.EntityFrameworkCore;

namespace Service.Api;

/// <summary>The one key that may issue and revoke caller keys: <c>Admin__Key</c>, set where the service runs and
/// never in the repo. Unset, or shorter than 32 characters, and the admin door does not exist (404).</summary>
public sealed class AdminSettings
{
    public const string Section = "Admin";
    public const int ShortestKey = 32;

    public string? Key { get; set; }

    public bool Opens(string presented) =>
        Key is { Length: >= ShortestKey } key && presented.Length > 0
        && CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(key), Encoding.UTF8.GetBytes(presented));
}

public sealed record IssueCaller(string? Name);

public static class AdminEndpoints
{
    public static void Map(WebApplication app, AdminSettings admin)
    {
        var door = app.MapGroup("/admin").AddEndpointFilter(async (context, next) =>
        {
            if (admin.Key is not { Length: >= AdminSettings.ShortestKey }) return Results.NotFound();
            var header = context.HttpContext.Request.Headers.Authorization.ToString();
            var key = header.StartsWith("Bearer ", StringComparison.Ordinal) ? header[7..].Trim() : "";
            return admin.Opens(key) ? await next(context) : Results.Problem("not the admin key", statusCode: 401);
        });

        // The key is in this answer once and nowhere else: only its hash is kept.
        door.MapPost("/callers", async (IssueCaller ask, Callers callers, CancellationToken ct) =>
        {
            var name = ask.Name?.Trim() ?? "";
            if (name.Length is 0 or > 100) return Results.Problem("name is required, at most 100 characters", statusCode: 400);
            try { return Results.Json(new { name, key = await callers.Issue(name, ct) }); }
            catch (DbUpdateException) { return Results.Problem($"a caller named {name} already holds a key; revoke it first", statusCode: 409); }
        });

        door.MapDelete("/callers/{name}", async (string name, Callers callers, CancellationToken ct) =>
            await callers.Revoke(name, ct) ? Results.NoContent() : Results.NotFound());
    }
}
