using Domain.Communications;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;

namespace Ledger;

/// <summary>The only code that knows the database (schema comms): who may call, and every communication.</summary>
public sealed class LedgerDb(DbContextOptions<LedgerDb> options) : DbContext(options)
{
    public const string Schema = "comms";
    public const string MigrationsTable = "__ef_migrations";

    public DbSet<CallerRow> Callers => Set<CallerRow>();
    public DbSet<CommunicationRow> Communications => Set<CommunicationRow>();
    public DbSet<ReferenceRow> References => Set<ReferenceRow>();
    public DbSet<SourceRow> Sources => Set<SourceRow>();
    public DbSet<TranscriptRow> Transcripts => Set<TranscriptRow>();
    public DbSet<DigestRow> Digests => Set<DigestRow>();
    public DbSet<SubscriptionRow> Subscriptions => Set<SubscriptionRow>();
    public DbSet<NoticeRow> Notices => Set<NoticeRow>();
    public DbSet<SuppressionRow> Suppressions => Set<SuppressionRow>();

    protected override void OnModelCreating(ModelBuilder model)
    {
        model.HasDefaultSchema(Schema);

        model.Entity<CallerRow>(e =>
        {
            e.ToTable("callers");
            e.HasKey(c => c.Id);
            e.Property(c => c.Id).HasColumnName("id");
            e.Property(c => c.Name).HasColumnName("name");
            e.Property(c => c.KeyHash).HasColumnName("key_hash");
            e.Property(c => c.CreatedAt).HasColumnName("created_at");
            e.Property(c => c.RevokedAt).HasColumnName("revoked_at");
            e.HasIndex(c => c.KeyHash).IsUnique();
            e.HasIndex(c => c.Name).IsUnique().HasFilter("revoked_at is null");
        });

        model.Entity<CommunicationRow>(e =>
        {
            e.ToTable("communications");
            e.HasKey(c => c.Id);
            e.Property(c => c.Id).HasColumnName("id").ValueGeneratedNever();
            // The order rows arrived in: the tie-break when two communications share a moment.
            e.Property(c => c.Seq).HasColumnName("seq").UseIdentityAlwaysColumn();
            e.Property(c => c.Channel).HasColumnName("channel").HasConversion<string>();
            e.Property(c => c.Direction).HasColumnName("direction").HasConversion<string>();
            e.Property(c => c.Purpose).HasColumnName("purpose").HasConversion<string>();
            e.Property(c => c.Status).HasColumnName("status").HasConversion<string>();
            e.Property(c => c.FromAddress).HasColumnName("from_address");
            e.Property(c => c.ToAddress).HasColumnName("to_address");
            e.Property(c => c.FromName).HasColumnName("from_name");
            e.Property(c => c.ReplyTo).HasColumnName("reply_to");
            e.Property(c => c.Subject).HasColumnName("subject");
            e.Property(c => c.BodyHtml).HasColumnName("body_html");
            e.Property(c => c.BodyText).HasColumnName("body_text");
            e.Property(c => c.Cc).HasColumnName("cc");
            e.Property(c => c.Bcc).HasColumnName("bcc");
            e.Property(c => c.MessageId).HasColumnName("message_id");
            e.Property(c => c.Answers).HasColumnName("answers");
            e.Property(c => c.ThreadId).HasColumnName("thread_id");
            e.Property(c => c.Provider).HasColumnName("provider");
            e.Property(c => c.ProviderId).HasColumnName("provider_id");
            e.Property(c => c.FailureCode).HasColumnName("failure_code");
            e.Property(c => c.ProviderDetail).HasColumnName("provider_detail");
            e.Property(c => c.Caller).HasColumnName("caller");
            e.Property(c => c.IdempotencyKey).HasColumnName("idempotency_key");
            e.Property(c => c.BodyHash).HasColumnName("body_hash");
            e.Property(c => c.Actor).HasColumnName("actor");
            e.Property(c => c.Reason).HasColumnName("reason");
            e.Property(c => c.DurationSeconds).HasColumnName("duration_seconds");
            e.Property(c => c.CallResult).HasColumnName("call_result");
            e.Property(c => c.RecordingId).HasColumnName("recording_id");
            e.Property(c => c.RingFirst).HasColumnName("ring_first");
            e.Property(c => c.CallProgress).HasColumnName("call_progress").HasConversion<string>();
            e.Property(c => c.OccurredAt).HasColumnName("occurred_at");
            e.Property(c => c.AttemptedAt).HasColumnName("attempted_at");
            e.Property(c => c.SentAt).HasColumnName("sent_at");
            e.Property(c => c.DeliveredAt).HasColumnName("delivered_at");
            e.HasIndex(c => c.Seq).IsUnique();
            // One key, one communication. Communications nobody asked us for (seen at a provider) carry no key.
            e.HasIndex(c => new { c.Caller, c.IdempotencyKey }).IsUnique();
            // The same fact from a provider is one communication, however many times it is seen.
            e.HasIndex(c => new { c.Provider, c.ProviderId }).IsUnique().HasFilter("provider_id is not null");
            e.HasIndex(c => new { c.ToAddress, c.OccurredAt });
            e.HasIndex(c => new { c.FromAddress, c.OccurredAt });
            e.HasIndex(c => new { c.ThreadId, c.OccurredAt }).HasFilter("thread_id is not null");
            // What finds the emails a new one belongs with.
            e.HasIndex(c => c.MessageId).HasFilter("message_id is not null");
            e.HasIndex(c => c.Answers).HasMethod("gin");
            e.HasMany(c => c.References).WithOne().HasForeignKey(r => r.CommunicationId).OnDelete(DeleteBehavior.Cascade);
        });

        model.Entity<TranscriptRow>(e =>
        {
            e.ToTable("transcripts");
            e.HasKey(x => x.CommunicationId);
            e.Property(x => x.CommunicationId).HasColumnName("communication_id").ValueGeneratedNever();
            e.Property(x => x.Text).HasColumnName("text");
            e.Property(x => x.Model).HasColumnName("model");
            e.Property(x => x.TranscribedAt).HasColumnName("transcribed_at");
            e.Property(x => x.Failure).HasColumnName("failure");
            e.Property(x => x.Attempts).HasColumnName("attempts");
            e.Property(x => x.Turns).HasColumnName("turns").HasColumnType("jsonb");
        });

        model.Entity<SubscriptionRow>(e =>
        {
            e.ToTable("subscriptions");
            e.HasKey(x => x.Id);
            e.Property(x => x.Id).HasColumnName("id").ValueGeneratedNever();
            e.Property(x => x.Caller).HasColumnName("caller");
            e.Property(x => x.Url).HasColumnName("url");
            e.Property(x => x.Events).HasColumnName("events");
            e.Property(x => x.Secret).HasColumnName("secret");
            e.Property(x => x.CreatedAt).HasColumnName("created_at");
            e.Property(x => x.RemovedAt).HasColumnName("removed_at");
            e.HasIndex(x => x.Caller);
        });

        model.Entity<NoticeRow>(e =>
        {
            e.ToTable("notices");
            e.HasKey(x => x.Id);
            e.Property(x => x.Id).HasColumnName("id").ValueGeneratedNever();
            e.Property(x => x.SubscriptionId).HasColumnName("subscription_id");
            e.Property(x => x.Type).HasColumnName("type");
            e.Property(x => x.CommunicationId).HasColumnName("communication_id");
            e.Property(x => x.CreatedAt).HasColumnName("created_at");
            e.Property(x => x.Attempts).HasColumnName("attempts");
            e.Property(x => x.NextAttemptAt).HasColumnName("next_attempt_at");
            e.Property(x => x.DeliveredAt).HasColumnName("delivered_at");
            e.Property(x => x.Failure).HasColumnName("failure");
            e.HasIndex(x => x.NextAttemptAt).HasFilter("next_attempt_at is not null");
        });

        model.Entity<DigestRow>(e =>
        {
            e.ToTable("digests");
            e.HasKey(x => x.CommunicationId);
            e.Property(x => x.CommunicationId).HasColumnName("communication_id").ValueGeneratedNever();
            e.Property(x => x.Digest).HasColumnName("digest").HasColumnType("jsonb");
            e.Property(x => x.Model).HasColumnName("model");
            e.Property(x => x.Version).HasColumnName("version");
            e.Property(x => x.DigestedAt).HasColumnName("digested_at");
            e.Property(x => x.Failure).HasColumnName("failure");
            e.Property(x => x.Attempts).HasColumnName("attempts");
        });

        model.Entity<SourceRow>(e =>
        {
            e.ToTable("sources");
            e.HasKey(x => x.Key);
            e.Property(x => x.Key).HasColumnName("key");
            e.Property(x => x.ReadThrough).HasColumnName("read_through");
            e.Property(x => x.LastRunAt).HasColumnName("last_run_at");
            e.Property(x => x.LastFailure).HasColumnName("last_failure");
        });

        model.Entity<SuppressionRow>(e =>
        {
            e.ToTable("suppressions");
            e.HasKey(x => x.Id);
            e.Property(x => x.Id).HasColumnName("id");
            e.Property(x => x.ContactPoint).HasColumnName("contact_point");
            e.Property(x => x.Scope).HasColumnName("scope").HasConversion<string>();
            e.Property(x => x.Cause).HasColumnName("cause");
            e.Property(x => x.CommunicationId).HasColumnName("communication_id");
            e.Property(x => x.Note).HasColumnName("note");
            e.Property(x => x.CreatedAt).HasColumnName("created_at");
            e.Property(x => x.LiftedAt).HasColumnName("lifted_at");
            // One in force per contact point and scope; lifted ones stay as history.
            e.HasIndex(x => new { x.ContactPoint, x.Scope }).IsUnique().HasFilter("lifted_at is null");
        });

        model.Entity<ReferenceRow>(e =>
        {
            e.ToTable("communication_references");
            e.HasKey(r => new { r.CommunicationId, r.Kind, r.RefId });
            e.Property(r => r.CommunicationId).HasColumnName("communication_id");
            e.Property(r => r.Kind).HasColumnName("kind");
            e.Property(r => r.RefId).HasColumnName("ref_id");
            e.HasIndex(r => new { r.Kind, r.RefId });
        });
    }
}

public sealed class CallerRow
{
    public long Id { get; set; }
    public required string Name { get; set; }
    public required string KeyHash { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset? RevokedAt { get; set; }
}

public sealed class CommunicationRow
{
    public Guid Id { get; set; }
    public long Seq { get; set; }
    public Channel Channel { get; set; }
    public Direction Direction { get; set; }
    public Purpose? Purpose { get; set; }
    public Status Status { get; set; }
    public required string FromAddress { get; set; }
    public required string ToAddress { get; set; }
    public string? FromName { get; set; }
    public string? ReplyTo { get; set; }
    public string? Subject { get; set; }
    public string? BodyHtml { get; set; }
    public string? BodyText { get; set; }
    public string[] Cc { get; set; } = [];
    public string[] Bcc { get; set; } = [];
    /// <summary>An email's own id among mail programs, and the ids of the emails before it in its thread. Null when
    /// it answers none we know of.</summary>
    public string? MessageId { get; set; }
    public string[]? Answers { get; set; }
    public Guid? ThreadId { get; set; }
    public required string Provider { get; set; }
    public string? ProviderId { get; set; }
    public string? FailureCode { get; set; }
    public string? ProviderDetail { get; set; }
    public string? Caller { get; set; }
    public string? IdempotencyKey { get; set; }
    public string? BodyHash { get; set; }
    public string? Actor { get; set; }
    public string? Reason { get; set; }
    public int? DurationSeconds { get; set; }
    public string? CallResult { get; set; }
    public string? RecordingId { get; set; }
    public string? RingFirst { get; set; }
    public CallProgress? CallProgress { get; set; }
    public DateTimeOffset OccurredAt { get; set; }
    public DateTimeOffset AttemptedAt { get; set; }
    public DateTimeOffset? SentAt { get; set; }
    public DateTimeOffset? DeliveredAt { get; set; }
    public List<ReferenceRow> References { get; set; } = [];
}

public sealed class SourceRow
{
    public required string Key { get; set; }
    public DateTimeOffset? ReadThrough { get; set; }
    public DateTimeOffset? LastRunAt { get; set; }
    public string? LastFailure { get; set; }
}

public sealed class ReferenceRow
{
    public Guid CommunicationId { get; set; }
    public required string Kind { get; set; }
    public required string RefId { get; set; }
}

/// <summary>For <c>dotnet ef</c> only: it builds the model and never connects.</summary>
internal sealed class LedgerDbFactory : IDesignTimeDbContextFactory<LedgerDb>
{
    public LedgerDb CreateDbContext(string[] args) =>
        new(new DbContextOptionsBuilder<LedgerDb>()
            .UseNpgsql("Host=localhost", npgsql => npgsql.MigrationsHistoryTable(LedgerDb.MigrationsTable, LedgerDb.Schema))
            .Options);
}

public sealed class SuppressionRow
{
    public long Id { get; set; }
    public required string ContactPoint { get; set; }
    public Domain.Suppressions.Scope Scope { get; set; }
    public required string Cause { get; set; }
    public Guid? CommunicationId { get; set; }
    public string? Note { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset? LiftedAt { get; set; }
}

/// <summary>The transcript of one call's recording, or why there is none yet.</summary>
public sealed class TranscriptRow
{
    public Guid CommunicationId { get; set; }
    public string? Text { get; set; }
    public string? Model { get; set; }
    public DateTimeOffset? TranscribedAt { get; set; }
    public string? Failure { get; set; }
    public int Attempts { get; set; }
    /// <summary>The turns with their times, as JSON. Null for a transcript made before turns were kept.</summary>
    public string? Turns { get; set; }
}

/// <summary>What a reader made of one call's transcript, as JSON, or why there is none yet.</summary>
public sealed class DigestRow
{
    public Guid CommunicationId { get; set; }
    public string? Digest { get; set; }
    public string? Model { get; set; }
    public int Version { get; set; }
    public DateTimeOffset? DigestedAt { get; set; }
    public string? Failure { get; set; }
    public int Attempts { get; set; }
}

/// <summary>A caller's standing ask to be told of events at an address.</summary>
public sealed class SubscriptionRow
{
    public Guid Id { get; set; }
    public required string Caller { get; set; }
    public required string Url { get; set; }
    public string[] Events { get; set; } = [];
    public required string Secret { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset? RemovedAt { get; set; }
}

/// <summary>One notice owed to one subscription. <see cref="NextAttemptAt"/> is null once it is delivered or given up.</summary>
public sealed class NoticeRow
{
    public Guid Id { get; set; }
    public Guid SubscriptionId { get; set; }
    public required string Type { get; set; }
    public Guid CommunicationId { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public int Attempts { get; set; }
    public DateTimeOffset? NextAttemptAt { get; set; }
    public DateTimeOffset? DeliveredAt { get; set; }
    public string? Failure { get; set; }
}
