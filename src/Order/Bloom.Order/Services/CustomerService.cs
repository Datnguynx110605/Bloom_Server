using Bloom.Order.Api;
using Bloom.Order.Caching;
using Bloom.Order.Context;
using Bloom.Order.Data;
using Bloom.Order.Domain;
using Bloom.Order.Errors;
using Bloom.Shared.Caching;
using Grpc.Core;

namespace Bloom.Order.Services;

/// <summary>03-order §5.1 <c>Order API</c>. The account comes from the gateway headers; another customer's order, and a <c>creating</c> one, is <c>NOT_FOUND</c> like an unknown id.</summary>
public sealed class CustomerService(OrderDbContext db, Cancellations cancellations, ReadCache reads) : OrderCustomer.OrderCustomerBase
{
    public override async Task<ListOrdersResponse> ListMyOrders(ListMyOrdersRequest request, ServerCallContext context)
    {
        var caller = Caller.From(context).RequireCustomer();
        var size = Inputs.PageSize(request.PageSize);
        var after = Inputs.After(request.PageToken, Views.MyOrdersTag); // a bad token fails before the cache
        var ct = context.CancellationToken;
        return await reads.GetOrLoadFieldAsync("list_my_orders", CacheKeys.Orders(caller.UserId), $"{size}:{request.PageToken}", ListOrdersResponse.Parser, ReadCache.PerUser,
            () => Views.OrderPageAsync(Views.OwnOrders(db, caller.UserId), after, size, Views.MyOrdersTag, ct));
    }

    public override async Task<Api.Order> GetOrder(GetOrderRequest request, ServerCallContext context)
    {
        var caller = Caller.From(context).RequireCustomer();
        var id = Inputs.Id(request.OrderId, "order_id");
        var ct = context.CancellationToken;
        var order = await reads.GetOrLoadAsync("get_order", CacheKeys.CustomerOrder(id), Api.Order.Parser, ReadCache.PerUser,
            () => Views.OrderAsync(db, Views.CustomerOrders(db), id, ct, customerView: true));
        // The key and the load are the order's, not the caller's (HLD-ADR-025 S3): the caller is checked here, and anyone else gets the same NOT_FOUND as for an unknown order.
        return order.AccountId == caller.UserId.ToString("D") ? order : throw Views.OrderNotFound();
    }

    public override async Task<Api.Order> CancelOrder(CancelOrderRequest request, ServerCallContext context)
    {
        var caller = Caller.From(context).RequireCustomer();
        var id = Inputs.Id(request.OrderId, "order_id");
        await cancellations.CancelAsync(id, request.Version, caller, null, context.CancellationToken);
        return await Views.OrderAsync(db, Views.OwnOrders(db, caller.UserId), id, context.CancellationToken, customerView: true);
    }
}
