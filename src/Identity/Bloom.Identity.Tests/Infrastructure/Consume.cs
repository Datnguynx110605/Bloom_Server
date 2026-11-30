using System.Text.Json;
using Bloom.Identity.Data;
using Bloom.Shared.Messaging;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Bloom.Identity.Tests;

public static class Consume
{
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    /// <summary>Runs a handler the way <c>ConsumerHost</c> does: own scope, one transaction, SaveChanges, commit (so the cache interceptor runs). The inbox is bypassed.</summary>
    public static async Task Async<THandler>(TestIdentity t, string messageType, object payload, Guid? messageId = null) where THandler : IMessageHandler
    {
        var ct = TestContext.Current.CancellationToken;
        await using var scope = t.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<IdentityDbContext>();
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var occurredAt = DateTime.UtcNow;
        var envelope = new Envelope(messageId ?? Guid.NewGuid(), messageType, MessageKinds.Event, "test", new DateTime(occurredAt.Ticks - occurredAt.Ticks % 10, DateTimeKind.Utc), Guid.NewGuid(),
            JsonSerializer.SerializeToElement(payload, Web)); // PostgreSQL keeps microseconds
        await scope.ServiceProvider.GetRequiredService<THandler>().HandleAsync(envelope, ct);
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        await t.CacheSettledAsync();
    }
}
