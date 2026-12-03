using Bloom.Shared.Caching;
using Bloom.Shared.Tests.Protos;
using Grpc.Core;

namespace Bloom.Shared.Tests;

// Spec Layer 2 (cache-stampede protection), HLD-ADR-023: a gated loader holds the leader while the waiters join.
// Calls start synchronously one after another, so every waiter has joined before the gate is released.
public class MissMergerTests
{
    private readonly MissMerger _merger = new();
    private TaskCompletionSource<ChargeResponse?> _gate = NewGate();
    private int _loads;
    private int _stores;

    private static TaskCompletionSource<ChargeResponse?> NewGate() => new(TaskCreationOptions.RunContinuationsAsynchronously);
    private static ChargeResponse Charge(string id) => new() { ChargeId = id };

    private Task<ChargeResponse?> GatedLoad()
    {
        Interlocked.Increment(ref _loads);
        return _gate.Task;
    }

    private Task Store(ChargeResponse _)
    {
        Interlocked.Increment(ref _stores);
        return Task.CompletedTask;
    }

    private Task<ChargeResponse?> Call(string identity = "k", CancellationToken? ct = null, Func<Task<ChargeResponse?>>? load = null) =>
        _merger.LoadAsync(identity, ChargeResponse.Parser, load ?? GatedLoad, Store, ct ?? TestContext.Current.CancellationToken);

    private List<Task<ChargeResponse?>> Calls(int n) => [.. Enumerable.Range(0, n).Select(_ => Call())];

    [Fact]
    public async Task Concurrent_misses_run_one_load_and_get_distinct_equal_copies()
    {
        var calls = Calls(8);
        _gate.SetResult(Charge("c"));
        var results = await Task.WhenAll(calls);

        Assert.Equal(1, _loads);
        Assert.All(results, r => Assert.Equal(Charge("c"), r));
        Assert.Equal(8, results.Distinct(ReferenceEqualityComparer.Instance).Count());
    }

    [Fact]
    public async Task Each_caller_owns_its_copy()
    {
        var calls = Calls(3);
        _gate.SetResult(Charge("c"));
        var results = await Task.WhenAll(calls);

        results[0]!.ChargeId = "x";

        Assert.Equal("c", results[1]!.ChargeId);
        Assert.Equal("c", results[2]!.ChargeId);
    }

    [Fact]
    public async Task Store_runs_once_for_the_leader_and_not_for_null()
    {
        var calls = Calls(4);
        _gate.SetResult(Charge("c"));
        await Task.WhenAll(calls);
        Assert.Equal(1, _stores);

        _gate = NewGate();
        calls = Calls(4);
        _gate.SetResult(null);
        Assert.All(await Task.WhenAll(calls), Assert.Null);
        Assert.Equal(1, _stores);
    }

    [Fact]
    public async Task Null_result_is_shared_and_not_stored()
    {
        var calls = Calls(4);
        _gate.SetResult(null);
        Assert.All(await Task.WhenAll(calls), Assert.Null);
        Assert.Equal(1, _loads);
        Assert.Equal(0, _stores);

        _gate = NewGate();
        var later = Call();
        _gate.SetResult(null);
        Assert.Null(await later);
        Assert.Equal(2, _loads);
    }

    [Fact]
    public async Task Load_error_reaches_every_caller_and_next_call_loads_again()
    {
        var calls = Calls(4);
        _gate.SetException(new RpcException(new Status(StatusCode.NotFound, "x")));
        foreach (var call in calls)
            Assert.Equal(StatusCode.NotFound, (await Assert.ThrowsAsync<RpcException>(() => call)).StatusCode);
        Assert.Equal(0, _stores);

        _gate = NewGate();
        var next = Call();
        _gate.SetResult(Charge("c"));
        Assert.Equal(Charge("c"), await next);
        Assert.Equal(2, _loads);
    }

    [Fact]
    public async Task Different_identities_load_separately()
    {
        var a = Call("a");
        var b = Call("b");
        _gate.SetResult(Charge("c"));
        await Task.WhenAll(a, b);

        Assert.Equal(2, _loads);
    }

    [Fact]
    public async Task Cancelled_waiter_stops_alone()
    {
        using var cts = new CancellationTokenSource();
        var leader = Call();
        var cancelled = Call(ct: cts.Token);
        var other = Call();

        await cts.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelled);
        _gate.SetResult(Charge("c"));

        Assert.Equal(Charge("c"), await leader);
        Assert.Equal(Charge("c"), await other);
        Assert.Equal(1, _loads);
    }

    [Fact]
    public async Task Cancelled_leader_hands_over_to_a_live_waiter()
    {
        using var leaderCts = new CancellationTokenSource();
        var leader = Call(load: () => _gate.Task.WaitAsync(leaderCts.Token));
        var waiter = Call(load: () => Task.FromResult<ChargeResponse?>(Charge("w")));

        await leaderCts.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => leader);
        Assert.Equal(Charge("w"), await waiter);
    }

    [Fact]
    public async Task Entry_is_removed_after_every_outcome()
    {
        async Task AssertNewCallLoads(string identity)
        {
            var ran = false;
            Assert.Equal(Charge("n"), await Call(identity, load: () => { ran = true; return Task.FromResult<ChargeResponse?>(Charge("n")); }));
            Assert.True(ran);
        }

        var ok = Call("ok");
        _gate.SetResult(Charge("c"));
        await ok;
        await AssertNewCallLoads("ok");

        var failing = Call("err", load: () => Task.FromException<ChargeResponse?>(new RpcException(new Status(StatusCode.Internal, "x"))));
        await Assert.ThrowsAsync<RpcException>(() => failing);
        await AssertNewCallLoads("err");

        using var cts = new CancellationTokenSource();
        var cancelled = Call("cancel", load: () => new TaskCompletionSource<ChargeResponse?>().Task.WaitAsync(cts.Token));
        await cts.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelled);
        await AssertNewCallLoads("cancel");
    }
}
