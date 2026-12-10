using Domain.Communications;

namespace Providers;

/// <summary>The stand-in for every provider when <see cref="ProviderOptions.Outbox"/> is set: the message becomes a
/// file named by its communication id, and that name is the provider id.</summary>
internal static class Outbox
{
    internal static async Task<ProviderAnswer> Write(string folder, Communication communication, string extension,
        string contents, CancellationToken ct)
    {
        Directory.CreateDirectory(folder);
        var name = $"{communication.Id}.{extension}";
        await File.WriteAllTextAsync(Path.Combine(folder, name), contents, ct);
        return new ProviderAnswer(ProviderOutcome.Accepted, $"outbox:{name}");
    }
}
