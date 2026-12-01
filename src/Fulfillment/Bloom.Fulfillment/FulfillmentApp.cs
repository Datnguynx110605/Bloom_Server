using Bloom.Fulfillment.Caching;
using Bloom.Fulfillment.Consumers;
using Bloom.Fulfillment.Data;
using Bloom.Fulfillment.Domain;
using Bloom.Fulfillment.Observability;
using Bloom.Fulfillment.Services;
using Bloom.Fulfillment.Shippo;
using Bloom.Fulfillment.Worker;
using Bloom.Inventory.Contracts;
using Bloom.Shared;
using Bloom.Shared.Caching;
using Bloom.Shared.Observability;
using Bloom.Shared.Persistence;
using Google.Protobuf.Reflection;
using Google.Rpc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection.Extensions;
using OpenTelemetry.Instrumentation.AspNetCore;

namespace Bloom.Fulfillment;

public static class FulfillmentApp
{
    /// <summary>Builds the fulfillment API (<c>Fulfillment:Mode = api</c>) or the fulfillment worker (<c>worker</c>); both are this one app (HLD-ADR-014).</summary>
    /// <param name="configure">Runs right after the default configuration, so tests can override any key.</param>
    public static WebApplication Build(string[] args, Action<WebApplicationBuilder>? configure = null)
    {
        // Content root = the app's own folder, so appsettings.json is found wherever the process starts.
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { Args = args, ContentRootPath = AppContext.BaseDirectory });
        configure?.Invoke(builder);

        var options = new FulfillmentOptions();
        builder.Configuration.GetSection("Fulfillment").Bind(options);
        options.Validate();
        var api = options.IsApi;

        builder.AddBloomTelemetry(api ? "fulfillment-api" : "fulfillment-worker");
        builder.Services.AddOpenTelemetry().WithMetrics(m => m.AddMeter(FulfillmentMetrics.MeterName));
        builder.Services.Configure<AspNetCoreTraceInstrumentationOptions>(o => // the webhook URL carries a secret
        {
            o.EnrichWithHttpRequest = ShippoWebhook.HideSecret;
            o.EnrichWithHttpResponse = (activity, response) => ShippoWebhook.HideSecret(activity, response.HttpContext.Request);
        });

        builder.Services.AddSingleton(options);
        builder.Services.TryAddSingleton(TimeProvider.System); // tests register a fake first (plan R3)
        builder.Services.AddSingleton<FulfillmentMetrics>();
        builder.Services.AddSingleton<AfterCommitInterceptor>();
        builder.Services.AddDbContext<FulfillmentDbContext>((sp, o) => o.UseNpgsql(options.Database).AddInterceptors(sp.GetRequiredService<AfterCommitInterceptor>()));
        builder.Services.AddSingleton(_ => BloomRedis.Connect(options.Redis)).AddBloomReadCache().AddSingleton<FulfillmentCache>(); // both modes: the consumers, webhook and workers drop the cached views
        var bloom = builder.Services.AddBloom<FulfillmentDbContext>(o =>
        {
            o.ServiceName = "fulfillment";
            o.RabbitMqUri = options.RabbitMq;
        });
        bloom.SendsCommandsTo("inventory", "payment");
        bloom.AddConsumer<ReadyToFulfillConsumer>("ready-to-fulfill", ReadyToFulfillConsumer.Bindings);
        bloom.AddConsumer<RefundCompletedConsumer>("refund-completed", RefundCompletedConsumer.Bindings);
        bloom.AddConsumer<RefundFailedConsumer>("refund-failed", RefundFailedConsumer.Bindings);
        bloom.AddConsumer<AccountDeletedConsumer>("account-deleted", AccountDeletedConsumer.Bindings);
        builder.Services.AddGrpcClient<InventoryPacking.InventoryPackingClient>(o => o.Address = new Uri(options.Inventory));
        builder.Services.AddScoped<Audit>();
        builder.Services.AddScoped<InventoryCalls>();
        builder.Services.AddScoped<Failures>();
        builder.Services.AddScoped<Handover>();
        builder.Services.AddScoped<RefundEngine>();
        builder.Services.AddGrpcClient<InventoryStock.InventoryStockClient>(o => o.Address = new Uri(options.Inventory));
        builder.Services.AddHttpClient<IShippo, ShippoClient>(c =>
        {
            c.BaseAddress = new Uri(options.Shippo.BaseUrl);
            c.Timeout = ShippoClient.Timeout;
            c.DefaultRequestHeaders.Authorization = new("ShippoToken", options.Shippo.ApiKey);
        });

        if (api)
        {
            builder.Services.AddGrpc().AddJsonTranscoding(o =>
            {
                o.TypeRegistry = TypeRegistry.FromMessages(ErrorInfo.Descriptor, BadRequest.Descriptor); // error details are Any(ErrorInfo) and Any(BadRequest)
                o.JsonSettings.WriteInt64sAsStrings = true; // proto3 JSON: int64 is a string
            });
        }
        else
        {
            bloom.AddWorker(); // worker only (plan R6)
            builder.Services.AddHostedService<LabelWorker>();
            builder.Services.AddHostedService<Sweeps>();
            builder.Services.AddHostedService<FulfillmentMonitor>();
        }

        var app = builder.Build();
        if (api)
        {
            app.MapGrpcService<InternalService>(); // internal, no HTTP route (spec §6)
            app.MapGrpcService<WarehouseService>();
            app.MapGrpcService<SupportService>();
            app.MapGrpcService<CustomerService>();
            app.MapShippoWebhook();
            app.MapBloomDeadLetterAdmin(); // 00-reliability §7.7
        }
        app.MapBloomHealth(api); // HLD-ADR-020
        return app;
    }
}
