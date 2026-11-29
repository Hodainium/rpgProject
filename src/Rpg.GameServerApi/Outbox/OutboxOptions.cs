namespace Rpg.GameServerApi.Outbox;

/// <summary>Configuration section <c>Outbox</c> (spec settlement-outbox 3.7). A transient failure is never a dead letter
/// (spec drop-kafka: <c>MaxAttempts</c> and <c>KafkaMessageTimeout</c> went with the event log); a permanent one is, at once.</summary>
public sealed class OutboxOptions
{
    public const string Section = "Outbox";

    /// <summary>False pauses the relay (tests that need rows to stay unpublished); rows still accumulate.</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>How long the relay sleeps when a poll found nothing.</summary>
    public TimeSpan PollInterval { get; set; } = TimeSpan.FromMilliseconds(250);

    public int BatchSize { get; set; } = 50;

    /// <summary>A leased row is invisible to other relays for this long (a crashed relay's rows come back after it).</summary>
    public TimeSpan Lease { get; set; } = TimeSpan.FromSeconds(30);

    public TimeSpan BackoffBase { get; set; } = TimeSpan.FromSeconds(1);

    public TimeSpan BackoffCap { get; set; } = TimeSpan.FromSeconds(60);

    public TimeSpan Backoff(int attempts)
    {
        var exponent = Math.Clamp(attempts - 1, 0, 20);
        var seconds = BackoffBase.TotalSeconds * Math.Pow(2, exponent);
        return TimeSpan.FromSeconds(Math.Min(seconds, BackoffCap.TotalSeconds));
    }
}
