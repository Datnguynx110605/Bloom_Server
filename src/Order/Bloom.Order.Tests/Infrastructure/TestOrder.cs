using Bloom.Order.Api;
using Bloom.Order.Contracts;
using Bloom.Order.Data;
using Bloom.Order.Observability;
using Bloom.Order.Worker;
using Bloom.Shared.Persistence;
using Grpc.Net.Client;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using StackExchange.Redis;

namespace Bloom.Order.Tests;

public sealed class TestOrderOptions
{
    public string Mode { get; set; } = "api";

    /// <summary>Reuses this database (for example an API host and a worker host on one database) instead of creating one.</summary>
    public string? ConnectionString { get; set; }

    /// <summary>Config keys (for example <c>Order:TaxRateBasisPoints</c>) that replace the defaults of <see cref="TestOrder.DefaultConfig"/>.</summary>
    public Dictionary<string, string?> Config { get; } = [];
}

/// <summary>The order app built through <see cref="OrderApp.Build"/> on <c>TestServer</c> (plan R1), on its own database (plan R16).</summary>
public sealed class TestOrder : IAsyncDisposable
{
    private readonly WebApplication _app;

    private readonly GrpcChannel _channel;

    private TestOrder(WebApplication app, GrpcChannel channel)
    {
        _app = app;
        _channel = channel;
        Rpc = new RpcClients(channel);
    }

    /// <summary>A gRPC client per service of the app, called in-process (plan R1). Adding a service is one more property here.</summary>
    public sealed class RpcClients(GrpcChannel channel)
    {
        public OrderInternal.OrderInternalClient Internal { get; } = new(channel);

        public OrderCart.OrderCartClient Cart { get; } = new(channel);

        public OrderStaff.OrderStaffClient Staff { get; } = new(channel);

        public OrderCheckout.OrderCheckoutClient Checkout { get; } = new(channel);

        public OrderCustomer.OrderCustomerClient Customer { get; } = new(channel);
    }

    public RpcClients Rpc { get; }

    public required HttpClient Http { get; init; }

    /// <summary>The app's <see cref="TimeProvider"/>. Starts at the real time.</summary>
    public required FakeTimeProvider Clock { get; init; }

    public required LogCapture Logs { get; init; }

    /// <summary>The doubles of catalog, inventory, launch, payment and fulfillment; one per host.</summary>
    public required FakeUpstreams Upstreams { get; init; }

    /// <summary>The connection string of the database (the app connects as its owner, plan R2).</summary>
    public required string ConnectionString { get; init; }

    /// <summary>The host's own logical Redis database.</summary>
    public required IDatabase Redis { get; init; }

    public IServiceProvider Services => _app.Services;

    public static async Task<TestOrder> StartAsync(Containers containers, Action<TestOrderOptions>? configure = null)
    {
        var options = new TestOrderOptions();
        configure?.Invoke(options);
        var fresh = options.ConnectionString is null;
        var connectionString = options.ConnectionString ?? await containers.CreateDatabaseAsync();
        // PostgreSQL keeps microseconds; Linux clocks have 100 ns ticks
        var clock = new FakeTimeProvider(new DateTimeOffset(DateTime.UtcNow.Ticks / 10 * 10, TimeSpan.Zero));
        var logs = new LogCapture();
        var upstreams = await FakeUpstreams.StartAsync(clock);
        var redisDatabase = containers.NextRedisDatabase();

        var config = DefaultConfig(connectionString, containers.RabbitMqUri, upstreams.Address.ToString(), containers.RedisConnectionString(redisDatabase));
        config["Order:Mode"] = options.Mode;
        foreach (var (key, value) in options.Config) config[key] = value;

        var app = OrderApp.Build([], b =>
        {
            b.WebHost.UseTestServer();
            b.Configuration.AddInMemoryCollection(config);
            b.Services.AddSingleton<TimeProvider>(clock); // registered first, so the app's TryAdd keeps it
            b.Services.AddSingleton<ILoggerProvider>(logs);
        });
        if (fresh)
        {
            await using var db = NewDb(connectionString);
            await db.Database.MigrateAsync(); // the app never migrates (plan R2)
        }
        await app.StartAsync();
        var server = app.GetTestServer();
        return new TestOrder(app, GrpcChannel.ForAddress(server.BaseAddress, new() { HttpHandler = server.CreateHandler() }))
        {
            Http = app.GetTestClient(),
            Clock = clock,
            Logs = logs,
            Upstreams = upstreams,
            ConnectionString = connectionString,
            Redis = containers.Redis.GetDatabase(redisDatabase),
        };
    }

    /// <summary>
    /// Cache deletes are fire-and-forget on the host's connection. A PING on that connection returns only after every command sent before it
    /// ran, so a test that reads Redis through its own connection afterwards sees the deletes.
    /// </summary>
    public async Task CacheSettledAsync()
    {
        try { await Services.GetRequiredService<IConnectionMultiplexer>().GetDatabase().PingAsync(); }
        catch (Exception e) when (e is RedisException or TimeoutException) { } // Redis is down: no delete is pending
    }

    /// <summary>Every key of plan R4 except <c>Mode</c>, with valid values; all five upstreams answer at <paramref name="upstreams"/>.</summary>
    internal static Dictionary<string, string?> DefaultConfig(string database, string rabbitMq, string upstreams, string redis) => new()
    {
        ["Order:Database"] = database,
        ["Order:RabbitMq"] = rabbitMq,
        ["Order:Redis"] = redis,
        ["Order:Catalog"] = upstreams,
        ["Order:Inventory"] = upstreams,
        ["Order:Launch"] = upstreams,
        ["Order:Payment"] = upstreams,
        ["Order:Fulfillment"] = upstreams,
        ["Order:TaxRateBasisPoints"] = "825",
    };

    /// <summary>A test-side context on the same database.</summary>
    public OrderDbContext NewDb() => NewDb(ConnectionString);

    /// <summary>The sweeps on the host's scopes, clock and metrics; tests drive them through <c>Run…Async</c> (plan R16), the api host does not run them.</summary>
    public Sweeps Sweeps() => new(Services.GetRequiredService<IServiceScopeFactory>(), Clock, Services.GetRequiredService<OrderMetrics>(), Services.GetRequiredService<ILogger<Sweeps>>());

    /// <summary>The database's <c>now()</c>: the clock stored timestamps and time checks use, which the fake clock does not drive.</summary>
    public async Task<DateTimeOffset> DbNowAsync()
    {
        await using var db = NewDb();
        return await db.Database.NowAsync(TestContext.Current.CancellationToken);
    }

    private static OrderDbContext NewDb(string connectionString) =>
        new(new DbContextOptionsBuilder<OrderDbContext>().UseNpgsql(connectionString).Options);

    public async ValueTask DisposeAsync()
    {
        Http.Dispose();
        _channel.Dispose();
        await _app.DisposeAsync();
        await Upstreams.DisposeAsync();
    }
}
