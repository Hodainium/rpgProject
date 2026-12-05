using System.Reflection;
using System.Runtime.ExceptionServices;
using Confluent.Kafka;

namespace Rpg.GameServerApi.Tests.Infrastructure;

/// <summary>
/// The real producer, except that a <c>ProduceAsync</c> whose topic <c>fails</c> picks returns a delivery timeout (a transient
/// error) without sending. Everything else goes to the real producer. Spec game-analytics F12.
/// </summary>
public class FailingProducer : DispatchProxy
{
    private IProducer<string, byte[]> _inner = null!;
    private Func<string, bool> _fails = null!;

    public static IProducer<string, byte[]> Wrap(IProducer<string, byte[]> inner, Func<string, bool> fails)
    {
        var proxy = Create<IProducer<string, byte[]>, FailingProducer>();
        var failing = (FailingProducer)(object)proxy;
        failing._inner = inner;
        failing._fails = fails;
        return proxy;
    }

    protected override object? Invoke(MethodInfo? method, object?[]? args)
    {
        if (method!.Name == nameof(IProducer<string, byte[]>.ProduceAsync) && args![0] is string topic && _fails(topic))
        {
            var message = (Message<string, byte[]>)args[1]!;
            return Task.FromException<DeliveryResult<string, byte[]>>(new ProduceException<string, byte[]>(
                new Error(ErrorCode.Local_MsgTimedOut, "test: the delivery timed out"),
                new DeliveryResult<string, byte[]> { Topic = topic, Message = message, Status = PersistenceStatus.NotPersisted }));
        }

        try
        {
            return method.Invoke(_inner, args);
        }
        catch (TargetInvocationException ex) when (ex.InnerException is not null)
        {
            ExceptionDispatchInfo.Throw(ex.InnerException);
            throw;
        }
    }
}
