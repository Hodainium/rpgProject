using Npgsql;
using Rpg.Hosting.Facts;
using Rpg.Verification;

namespace Rpg.GameServerApi.Runs.Steps;

/// <summary>
/// Runs' handler on <c>verify.verdicts</c> (spec economy-split E5), hosted by the shared <see cref="FactConsumerHost{THandler}"/>
/// in the group <c>rpg-runs-verdicts</c>: batching, the down pause, parking into <c>parked_verdicts</c> and
/// <c>verify.verdicts.dlq</c>, and the redrive. Unlike a projection, each result is applied <b>in a transaction of its own</b>
/// (the run row lock of one run at a time, as the uploads take it): a batch that fails part-way is retried message by message
/// by the host, and the results already committed are found decided (<c>duplicate</c>). An unreadable result is poison and
/// parks at once (a <see cref="System.Text.Json.JsonException"/>).
/// </summary>
public sealed class VerdictConsumer(VerdictApplier applier, VerdictCache cache) : IFactHandler
{
    public async Task<IReadOnlyList<string>> HandleBatchAsync(IReadOnlyList<FactMessage> batch, CancellationToken ct)
    {
        cache.BeginBatch();   // the per-batch Redis breaker closes again (VerdictCache)
        var results = new List<string>(batch.Count);
        foreach (var message in batch)
        {
            var result = VerifyKafka.ParseResult(message.Value);
            var applied = await applier.ApplyAsync(result, ct);
            results.Add(applied == "duplicate" ? FactResults.Duplicate : FactResults.Processed);
        }

        return results;
    }

    public async Task<FactHandled> HandleAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, FactMessage message,
        CancellationToken ct)
    {
        cache.BeginBatch();   // one message is its own batch here (the host's retry after a failed batch, and the redrive)
        var result = VerifyKafka.ParseResult(message.Value);
        var applied = await applier.ApplyInAsync(connection, transaction, result, ct);
        return new FactHandled(applied.Result == "duplicate" ? FactResults.Duplicate : FactResults.Processed,
            (_, innerCt) => applier.AfterCommitAsync(applied, result, innerCt));
    }
}
