using Confluent.Kafka;

namespace Rpg.GameServerApi.Infrastructure;

/// <summary>
/// Wraps the API's Kafka producer when <see cref="KafkaConnection"/> builds it. Only tests register one (spec game-analytics F12:
/// a delivery that fails partway through a fact row, which a real broker cannot be made to do on cue); a deployment registers
/// none and gets the producer as built.
/// </summary>
public sealed class KafkaProducerHook(Func<IProducer<string, byte[]>, IProducer<string, byte[]>> wrap)
{
    public IProducer<string, byte[]> Wrap(IProducer<string, byte[]> producer) => wrap(producer);
}
