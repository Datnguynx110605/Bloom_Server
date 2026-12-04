using System.Collections.Concurrent;
using Google.Protobuf;

namespace Bloom.Shared.Caching;

/// <summary>
/// Merges concurrent cache misses of one identity into one load per pod (spec Layer 2, HLD-ADR-025). It is not a cache: it keeps an entry only
/// while a load is in flight and stores nothing after the load ends (HLD-ADR-023: no in-process cache). Follows launch <c>StateCache</c>: the entry
/// is removed in <c>finally</c>, so a failed or cancelled load never leaves a stale entry.
/// </summary>
public sealed class MissMerger
{
    private readonly ConcurrentDictionary<string, TaskCompletionSource<byte[]?>> _loads = [];

    /// <param name="store">Run by the leader only, for a non-null value, before its entry is removed; null skips the store.</param>
    /// <returns>The leader gets its loaded instance; each waiter gets its own copy parsed from the leader's bytes. Null passes through.</returns>
    public async Task<T?> LoadAsync<T>(string identity, MessageParser<T> parser, Func<Task<T?>> load, Func<T, Task>? store, CancellationToken ct)
        where T : class, IMessage<T>
    {
        while (true)
        {
            var mine = new TaskCompletionSource<byte[]?>(TaskCreationOptions.RunContinuationsAsynchronously);
            if (_loads.TryAdd(identity, mine))
            {
                // The leader awaits its own load, so its request scope (DbContext) stays alive for the whole load.
                try
                {
                    var value = await load();
                    mine.SetResult(value?.ToByteArray());
                    if (value is not null && store is not null) await store(value);
                    return value;
                }
                catch (Exception e)
                {
                    // A cancelled leader lands here too: the task faults with its OCE, which each waiter rethrows (and tells apart from its own cancellation below).
                    mine.TrySetException(e);
                    _ = mine.Task.Exception; // marks it observed when no waiter joined
                    throw;
                }
                finally
                {
                    _loads.TryRemove(new KeyValuePair<string, TaskCompletionSource<byte[]?>>(identity, mine));
                }
            }

            if (!_loads.TryGetValue(identity, out var running)) continue; // removed in between
            try
            {
                var bytes = await running.Task.WaitAsync(ct);
                return bytes is null ? null : parser.ParseFrom(bytes);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                // The leader was cancelled (its OCE faulted the task): retry (maybe as the new leader). Remove that exact entry first so the retry does not spin on it
                // before the leader's finally runs; the pair overload can never remove a newer entry.
                _loads.TryRemove(new KeyValuePair<string, TaskCompletionSource<byte[]?>>(identity, running));
            }
        }
    }
}
