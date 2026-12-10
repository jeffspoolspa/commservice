using Domain.Communications;
using Domain.Contacts;
using Domain.Senders;

namespace Domain.Tests;

internal static class Make
{
    internal static readonly DateTimeOffset Noon = new(2026, 12, 10, 12, 0, 0, TimeSpan.Zero);

    internal static readonly SenderBook Senders = new(
        new EmailSender("billing@example.com", "The Family", "billing@example.com", ["billing@example.com"]),
        new EmailSender("news@news.example.com", "The Family", "billing@example.com", []),
        "+19125550100");

    internal static Origin Origin(string hash = "h") => new("billing-app", "key-1", hash, "billing-app", "visit_reminder");

    internal static Communication Text(string? to = "912-555-0142", SenderBook? senders = null) =>
        Outbound.Text(Guid.CreateVersion7(Noon), Origin(), Purpose.Transactional, senders ?? Senders, to, "See you Tuesday.", [], Noon);

    internal static Communication Email(string? to = "pat@example.com", Purpose purpose = Purpose.Transactional,
        SenderBook? senders = null, params string[] cc) =>
        Outbound.Email(Guid.CreateVersion7(Noon), Origin(), purpose, senders ?? Senders, to, "Your invoice", "<p>Hi</p>",
            "Hi", [.. cc.Select(c => EmailAddress.Parse(c).Value)], [], Noon);
}
