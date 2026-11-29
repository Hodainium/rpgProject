using System.Text;
using RabbitMQ.Client;
using Rpg.Contracts.Battle;
using Rpg.GameServerApi.Infrastructure;
using Rpg.Verification;

namespace Rpg.GameServerApi.Outbox;

/// <summary>A failure that retrying cannot fix: a row that cannot be serialised, an unknown topic, a message too large.</summary>
public sealed class OutboxPermanentException(string reason) : Exception(reason);

/// <summary>Where the relay sends rows of one destination. Throws on any failure; a transient one is simply retried.</summary>
public interface IOutboxSink
{
    string Destination { get; }

    Task PublishAsync(OutboxRow row, CancellationToken ct);
}

/// <summary>
/// RabbitMQ: verify jobs onto <c>verify.battle</c> with a publisher confirm (spec battle-verify 2.1, settlement-outbox 2.1).
/// One shared confirm channel; a channel that failed a publish is never trusted again.
/// </summary>
public sealed class RabbitOutboxSink(RabbitMqConnection rabbit) : IOutboxSink
{
    private static readonly TimeSpan PublishTimeout = TimeSpan.FromSeconds(5);

    private readonly SemaphoreSlim _gate = new(1, 1);
    private IChannel? _channel;

    public string Destination => OutboxDestination.Rabbit;

    public async Task PublishAsync(OutboxRow row, CancellationToken ct)
    {
        if (row.Topic is not (VerifyTopology.RoutingKey or VerifyTopology.SegmentRoutingKey))
        {
            throw new OutboxPermanentException($"unknown routing key '{row.Topic}'");
        }

        // Spec run-verify 3.4: a step job goes to verify.segment; anything else on this destination is a battle job.
        var segment = row.Topic == VerifyTopology.SegmentRoutingKey;
        var bytes = Encoding.UTF8.GetBytes(row.PayloadJson);
        var job = segment ? null : VerifyMessaging.ParseJob(bytes)
                  ?? throw new OutboxPermanentException("the payload is not a verify job");
        var stepJob = segment ? VerifyMessaging.ParseStepJob(bytes)
                  ?? throw new OutboxPermanentException("the payload is not a step job") : null;

        await _gate.WaitAsync(ct);
        try
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
            limit.CancelAfter(PublishTimeout);
            var channel = await ChannelAsync(limit.Token) ?? throw new InvalidOperationException("RabbitMQ is not connected");
            try
            {
                if (stepJob is not null)
                {
                    await VerifyMessaging.PublishAsync(channel, VerifyTopology.Exchange, VerifyTopology.SegmentRoutingKey,
                        stepJob, 0, null, limit.Token, row.Id.ToString("D"));
                }
                else
                {
                    await VerifyMessaging.PublishAsync(channel, VerifyTopology.Exchange, VerifyTopology.RoutingKey, job!, 0,
                        null, limit.Token, row.Id.ToString("D"));
                }
            }
            catch
            {
                _channel = null;
                await channel.DisposeAsync();
                throw;
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<IChannel?> ChannelAsync(CancellationToken ct)
    {
        if (_channel is { IsOpen: true } open)
        {
            return open;
        }

        if (rabbit.OpenConnection is not { } connection)
        {
            return null;
        }

        var channel = await connection.CreateChannelAsync(VerifyMessaging.ConfirmedChannel, ct);
        try
        {
            await VerifyMessaging.DeclareAsync(channel, ct);
        }
        catch
        {
            await channel.DisposeAsync();
            throw;
        }

        _channel = channel;
        return channel;
    }
}
