using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using static Bloom.E2E.Tests.Flows.PurchaseFlow;
using static Bloom.E2E.Tests.OrderFlow;

namespace Bloom.E2E.Tests.Flows;

/// <summary>
/// Payment confirmation, expiry and late payment (HLD §8.2; LLD 03 §6.4, §6.9; LLD 04 §6.2, §6.4; product rules CHK-R05, R11 to R14). The 15-minute checkout deadline is moved into the past in the
/// order database (<see cref="PurchaseFlow.BackdateDeadlineAsync"/>), so the real expiry sweep (every 10 s) cancels the order. Every test makes its own customers, products and coupons.
///
/// A late payment cannot be made with the Stripe fake: the cancel-payment command expires the fake's session, which then refuses to be paid (as Stripe would). The paying event Stripe sends when a
/// customer pays in the same second the cancel runs (LLD 04 §8) is therefore posted to the gateway signed with the webhook secret, as the payment API tests do.
/// </summary>
public sealed class PaymentFlowTests
{
    private static readonly HttpClient Raw = new(new SocketsHttpHandler { AllowAutoRedirect = false }) { Timeout = TimeSpan.FromSeconds(60) };

    [Fact]
    public async Task OrderNeverPaidIsCancelledWhenTheDeadlinePassesAndStockAndCouponComeBack() // HLD §8.2 (expiry sweep), CHK-R14, PRM-R10, O-08, LLD 03 §6.9, LLD 09 §5.3 (order.cancelled, checkout expired)
    {
        Stack.Require();
        var admin = await Users.AdminAsync();
        var (ann, bea) = (await LaunchFlow.BuyerAsync(), await LaunchFlow.BuyerAsync());
        var (_, sku) = await Shop.ProductAsync(admin, stock: 3);
        var code = Text(await CouponAsync(admin, totalLimit: 1), "code");

        // Ann starts a checkout and never pays: two units are reserved for her and the only coupon use is held.
        await SetLineAsync(ann, sku, 2);
        var checkout = await CheckoutAsync(ann, coupon: code);
        var (orderId, number) = (Text(checkout, "orderId"), Text(checkout, "number"));
        await AvailableAsync(sku, 1);
        await SetLineAsync(bea, sku, 1);
        await (await CheckoutRawAsync(bea, coupon: code)).ExpectErrorAsync(400, "COUPON_LIMIT_REACHED");

        // The deadline passes: the sweep cancels the order, with the reason the checkout expired.
        await BackdateDeadlineAsync(orderId);
        var cancelled = await Poll.UntilAsync(() => GetOrderAsync(ann, orderId), o => Text(o, "status") == "cancelled", $"the sweep to cancel order {orderId}", TimeSpan.FromSeconds(60));
        Assert.Equal("checkout_expired", Text(cancelled, "cancelReason"));
        var last = Items(cancelled, "history")[^1];
        Assert.Equal(["pending_payment", "cancelled", "system"], new[] { Text(last, "fromStatus"), Text(last, "toStatus"), Text(last, "actorType") });

        // The stock is released, the payment is cancelled with nothing to refund, and the coupon use is free for the next customer.
        await AvailableAsync(sku, 3);
        var view = await Poll.UntilAsync(() => PaymentViewAsync(admin, orderId), v => Text(v.GetProperty("payment"), "status") == "canceled", "the payment of the expired order to be canceled");
        Assert.Empty(Items(view, "refunds"));
        Assert.True(Cents(await CheckoutAsync(bea, coupon: code), "discountCents") > 0);

        // Ann is told, by email and in the app, that the payment was not completed in time.
        await MailAsync(ann, $"Order {number} was cancelled", "not completed in time");
        await NotificationAsync(ann, "order.cancelled", "not completed in time");
    }

    [Fact]
    public async Task PaymentAfterTheOrderExpiredIsRefundedInFullAndTheCustomerIsToldTheReservationExpired() // HLD §8.2 (order already Cancelled), LLD 03 §6.4 (late payment), LLD 04 §6.2, §6.4, §8, P-05, O-09, BI-05, CHK-R16
    {
        Stack.Require();
        var admin = await Users.AdminAsync();
        var ann = await LaunchFlow.BuyerAsync();
        var (_, sku) = await Shop.ProductAsync(admin, stock: 2);
        var checkout = await PendingOrderAsync(ann, sku, 1);
        var (orderId, number, total) = (Text(checkout, "orderId"), Text(checkout, "number"), Cents(checkout, "totalCents"));
        var paymentId = Text((await PaymentViewAsync(admin, orderId)).GetProperty("payment"), "id");

        await BackdateDeadlineAsync(orderId);
        await Poll.UntilAsync(() => GetOrderAsync(ann, orderId), o => Text(o, "status") == "cancelled", $"the sweep to cancel order {orderId}", TimeSpan.FromSeconds(60));
        await Poll.UntilAsync(() => PaymentViewAsync(admin, orderId), v => Text(v.GetProperty("payment"), "status") == "canceled", "the payment of the expired order to be canceled");
        await MailAsync(ann, $"Order {number} was cancelled", "not completed in time");

        // The customer's money reached Stripe as the cancel ran: Stripe's paid event arrives for the cancelled order.
        var intent = "pi_e2e_late_" + Users.UniqueSuffix();
        await PostWebhookAsync(CompletedEvent(paymentId, SessionId(checkout), intent));

        // Bloom records the money, does not make the order paid, and refunds the full total on its own (BI-05).
        var view = await RefundedAsync(admin, orderId);
        var payment = view.GetProperty("payment");
        Assert.Equal("succeeded", Text(payment, "status"));
        Assert.Equal(intent, Text(payment, "stripePaymentIntentId"));
        Assert.Equal(total, Cents(Assert.Single(Items(view, "refunds")), "amountCents"));
        Assert.Equal(total, Cents(payment, "refundedCents"));
        var order = await GetOrderAsync(ann, orderId);
        Assert.Equal("cancelled", Text(order, "status"));
        Assert.DoesNotContain(Items(order, "history"), h => Text(h, "toStatus") == "paid");
        await AvailableAsync(sku, 2); // nothing stays reserved

        // The customer is told the order expired before the payment came, then that the refund was made.
        await MailAsync(ann, $"Order {number} was cancelled", "arrived after the order expired");
        await NotificationAsync(ann, "order.cancelled", "arrived after the order expired");
        await MailAsync(ann, $"Your refund for order {number}");
        await NotificationAsync(ann, "refund.issued");
    }

    [Fact]
    public async Task ReplayedPaymentWebhookGivesOneChargeAndOnePaidTransition() // BI-03, BI-05, CHK-R11, CHK-R12, LLD 04 §6.2 step 2 (event dedupe), P-03, LLD 03 §6.4 (duplicate is a no-op)
    {
        Stack.Require();
        var admin = await Users.AdminAsync();
        var ann = await LaunchFlow.BuyerAsync();
        var (_, sku) = await Shop.ProductAsync(admin);
        var checkout = await PendingOrderAsync(ann, sku, 1);
        var (orderId, sessionId) = (Text(checkout, "orderId"), SessionId(checkout));
        var paid = await PayAsync(ann, checkout);
        var before = (await PaymentViewAsync(admin, orderId)).GetProperty("payment");
        await NotificationAsync(ann, "order.confirmed");

        // Stripe delivers the same event again, twice at once.
        await Task.WhenAll(Fakes.ReplayWebhookAsync(sessionId), Fakes.ReplayWebhookAsync(sessionId));
        await Task.Delay(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken); // no way to wait for something that must not happen: give a duplicate time to show

        var view = await PaymentViewAsync(admin, orderId);
        var after = view.GetProperty("payment");
        Assert.Equal("succeeded", Text(after, "status"));
        Assert.Equal(Cents(before, "version"), Cents(after, "version")); // the payment changed once
        Assert.Equal(Text(before, "stripePaymentIntentId"), Text(after, "stripePaymentIntentId"));
        Assert.Equal(Cents(checkout, "totalCents"), Cents(after, "amountCents")); // one charge, of the full total
        Assert.Equal(0, Cents(after, "refundedCents"));
        Assert.Empty(Items(view, "refunds"));
        var order = await GetOrderAsync(ann, orderId);
        Assert.Equal("paid", Text(order, "status"));
        Assert.Equal(Cents(paid, "version"), Cents(order, "version"));
        Assert.Single(Items(order, "history"), h => Text(h, "toStatus") == "paid");
        Assert.Single(Items(await ann.Http.GetJsonAsync("/api/notifications"), "notifications"), n => Text(n, "type") == "order.confirmed"); // one confirmation, not three
    }

    // ---- the signed Stripe event (deploy/loadtest/fakes Webhooks.cs: t=unix,v1=hex HMAC-SHA256 of "t.body") ----

    private static string CompletedEvent(string paymentId, string sessionId, string intent) =>
        JsonSerializer.Serialize(new
        {
            id = "evt_e2e_" + Users.UniqueSuffix(),
            @object = "event",
            type = "checkout.session.completed",
            created = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
            data = new { @object = new { id = sessionId, payment_status = "paid", payment_intent = intent, metadata = new { payment_id = paymentId } } },
        });

    /// <summary>The raw body is sent as is, so the signature covers exactly these bytes. Its own anonymous IP keeps the webhook rate limit (per IP) out of the way.</summary>
    private static async Task PostWebhookAsync(string body)
    {
        var t = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var signature = $"t={t},v1={Convert.ToHexStringLower(HMACSHA256.HashData(Encoding.UTF8.GetBytes(Stack.Env("LT_STRIPE_WEBHOOK_SECRET")), Encoding.UTF8.GetBytes($"{t}.{body}")))}";
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(Stack.Gateway, "/webhooks/stripe")) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        request.Headers.Add("X-Forwarded-For", Users.AnonymousIp());
        request.Headers.TryAddWithoutValidation("Stripe-Signature", signature);
        using var response = await Raw.SendAsync(request, TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }
}
