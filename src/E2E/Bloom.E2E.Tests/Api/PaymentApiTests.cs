using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using static Bloom.E2E.Tests.OrderFlow;

namespace Bloom.E2E.Tests.Api;

/// <summary>
/// The staff payment view and the Stripe webhook through the gateway (LLD 04 §5, §6.2, §11; LLD 07 §5.1). Payments are made by the checkout of the order service and paid by the
/// fake Stripe (<see cref="Fakes.PayAsync"/>), which delivers a signed <c>checkout.session.completed</c> to the gateway; the other events are signed here with
/// <c>LT_STRIPE_WEBHOOK_SECRET</c> (header <c>t=unix,v1=hex HMAC-SHA256 of "t.body"</c>). A refused webhook is proved through <c>GET /api/admin/payments/{order_id}</c>: a paying
/// event for a real open payment leaves it open. One effect for a duplicate (BI-03) is proved by the payment and order versions and the single <c>paid</c> history row. The database is never read.
///
/// Not reachable black-box, so not tested here:
/// - <c>CreatePayment</c> and its errors (<c>PAYMENT_EXISTS_DIFFERENT_AMOUNT</c>, <c>PAYMENT_CREATE_IN_PROGRESS</c>, <c>PROVIDER_UNAVAILABLE</c>, <c>VALIDATION_FAILED</c> of its input; P-02): internal gRPC with no HTTP route.
///   P-01 (the same session for the same order) is proved through the checkout replay.
/// - The refund and cancel-payment commands as messages (P-06, P-07 over-refund to the DLQ), the failed refund (P-08), the reconciler and the nightly comparison (P-09, P-11): there is no way to make Stripe or the broker misbehave from outside.
///   The refund of a cancelled order (PR-04) is checked end to end.
/// - <c>payment_intent.payment_failed</c> (its only effect is a message) and the alerts and metrics of LLD 04 §10.
/// - P-10, the cancel command after the customer paid: it needs the expiry sweep (15 minutes), the flow tests.
/// </summary>
public sealed class PaymentApiTests
{
    private const string Webhook = "/webhooks/stripe";

    private static readonly HttpClient Raw = new(new SocketsHttpHandler { AllowAutoRedirect = false }) { Timeout = TimeSpan.FromSeconds(60) };

    // ---- GET /api/admin/payments/{order_id}: (b), (c), (d), (e) ----

    [Fact]
    public async Task PaymentRouteWithoutTokenIs401() // LLD 07 §5.1, §5.3
    {
        Stack.Require();
        await (await Users.Anonymous().SendAsync(HttpMethod.Get, $"/api/admin/payments/{Guid.NewGuid()}")).ExpectGatewayErrorAsync(401, "TOKEN_MISSING");
    }

    [Fact]
    public async Task CustomerCannotReadPayments() // LLD 07 §5.1: staff only
    {
        Stack.Require();
        var customer = await Users.GoogleCustomerAsync();
        await (await customer.Http.SendAsync(HttpMethod.Get, $"/api/admin/payments/{Guid.NewGuid()}")).ExpectGatewayErrorAsync(403, "ROLE_NOT_ALLOWED");
    }

    [Theory]
    [InlineData("warehouse", 403)]
    [InlineData("catalog_manager", 403)]
    [InlineData("support", 404)] // past the role check: this order has no payment
    public async Task OnlySupportAndAdminReadPayments(string role, int status) // LLD 07 §5.1, LLD 04 §5.1 GetPayment
    {
        Stack.Require();
        var staff = await Users.StaffAsync(role);
        using var response = await staff.Http.SendAsync(HttpMethod.Get, $"/api/admin/payments/{Guid.NewGuid()}");
        await response.ExpectErrorAsync(status, status == 403 ? "ROLE_NOT_ALLOWED" : "NOT_FOUND");
    }

    [Fact]
    public async Task GetPaymentErrors() // LLD 04 §5.3 NOT_FOUND, VALIDATION_FAILED
    {
        Stack.Require();
        var admin = await Users.AdminAsync();
        await (await admin.Http.SendAsync(HttpMethod.Get, $"/api/admin/payments/{Guid.NewGuid()}")).ExpectErrorAsync(404, "NOT_FOUND");
        await (await admin.Http.SendAsync(HttpMethod.Get, "/api/admin/payments/not-a-uuid")).ExpectValidationAsync("order_id");
    }

    [Fact]
    public async Task PaymentOfAnOrderIsOneOpenSessionThenSucceeds() // PR-01, P-01, CHK-R10, CHK-R11, LLD 04 §5.1 GetPayment, §6.1
    {
        Stack.Require();
        var admin = await Users.AdminAsync();
        var support = await Users.StaffAsync("support");
        var customer = await Users.GoogleCustomerAsync();
        var (_, sku) = await Shop.ProductAsync(admin, priceCents: 25_000);
        await SetLineAsync(customer, sku, 1);
        var key = Guid.NewGuid();
        var checkout = await CheckoutAsync(customer, key);
        var orderId = Text(checkout, "orderId");

        var view = await support.Http.GetJsonAsync($"/api/admin/payments/{orderId}");
        var payment = view.GetProperty("payment");
        Assert.Equal(orderId, Text(payment, "orderId"));
        Assert.Equal(Text(checkout, "number"), Text(payment, "orderNumber"));
        Assert.Equal(customer.Id.ToString(), Text(payment, "accountId"));
        Assert.Equal(Cents(checkout, "totalCents"), Cents(payment, "amountCents")); // the full order total is charged (CHK-R11)
        Assert.Equal("usd", Text(payment, "currency").ToLowerInvariant());
        Assert.Equal("open", Text(payment, "status"));
        Assert.Equal(Text(checkout, "paymentUrl"), Text(payment, "checkoutUrl"));
        Assert.Equal(SessionId(checkout), Text(payment, "stripeSessionId"));
        Assert.False(string.IsNullOrEmpty(Text(payment, "sessionExpiresAt")));
        Assert.False(string.IsNullOrEmpty(Text(payment, "createdAt")));
        Assert.False(payment.TryGetProperty("cancelRequested", out var cancelRequested) && cancelRequested.GetBoolean());
        Assert.Equal(0, Cents(payment, "refundedCents"));
        Assert.Empty(Items(view, "refunds"));
        Assert.Empty(Items(view, "disputes"));

        // P-01: the same key again is the same Stripe session, and the order still has one payment.
        Assert.Equal(Text(checkout, "paymentUrl"), Text(await CheckoutAsync(customer, key), "paymentUrl"));
        Assert.Equal(Text(payment, "id"), Text((await admin.Http.GetJsonAsync($"/api/admin/payments/{orderId}")).GetProperty("payment"), "id"));

        await PayAsync(customer, checkout);
        var paid = (await admin.Http.GetJsonAsync($"/api/admin/payments/{orderId}")).GetProperty("payment");
        Assert.Equal("succeeded", Text(paid, "status"));
        Assert.False(string.IsNullOrEmpty(Text(paid, "succeededAt")));
        Assert.False(string.IsNullOrEmpty(Text(paid, "stripePaymentIntentId")));
        Assert.True(Cents(paid, "version") > Cents(payment, "version"));
    }

    [Fact]
    public async Task PaymentShowsTheFullRefundOfACancelledOrder() // PR-04, ORD-R06, CHK-R16, LLD 04 §5.1 GetPayment (refunds), §6.3
    {
        Stack.Require();
        var admin = await Users.AdminAsync();
        var customer = await Users.GoogleCustomerAsync();
        var (_, sku) = await Shop.ProductAsync(admin);
        var paid = await PaidOrderAsync(customer, sku, 1);
        var orderId = Text(paid, "id");
        await WaitForPackTaskAsync(orderId); // owner item: Fulfillment CancelPackTask can answer PACKING_STARTED for a task created between its UPDATE and status read (LLD 05 §6.1, F-02); waiting here keeps this test deterministic
        await customer.Http.PostJsonAsync($"/api/orders/{orderId}/cancel", new { version = (await GetOrderAsync(customer, orderId)).GetProperty("version") });

        var view = await Poll.UntilAsync(
            () => admin.Http.GetJsonAsync($"/api/admin/payments/{orderId}"),
            v => Items(v, "refunds").Any(r => Text(r, "status") == "succeeded"),
            "the refund of the cancelled order to succeed");
        var payment = view.GetProperty("payment");
        var refund = Assert.Single(Items(view, "refunds"));
        Assert.Equal(Cents(paid, "totalCents"), Cents(refund, "amountCents")); // a cancellation refunds the full total
        Assert.Equal(Cents(paid, "totalCents"), Cents(payment, "refundedCents"));
        Assert.Equal(Text(payment, "id"), Text(refund, "paymentId"));
        Assert.Equal(orderId, Text(refund, "orderId"));
        Assert.False(string.IsNullOrEmpty(Text(refund, "stripeRefundId")));
        Assert.False(string.IsNullOrEmpty(Text(refund, "reason")));
    }

    // ---- POST /webhooks/stripe (LLD 04 §6.2, PR-03, BI-03, P-03, P-04, P-05) ----

    [Theory]
    [InlineData("missing")]
    [InlineData("wrong-secret")]
    [InlineData("stale")]
    [InlineData("tampered")]
    [InlineData("garbage")]
    [InlineData("no-signature-part")]
    public async Task WebhookWithABadSignatureIs400AndChangesNothing(string what) // P-04, PR-03, LLD 04 §6.2 step 1: a paying event for a real open payment must not pay it
    {
        Stack.Require();
        var (customer, orderId, paymentId) = await OpenPaymentAsync();
        var paying = CompletedJson(paymentId);
        var harmless = EventJson("evt_e2e_" + Users.UniqueSuffix(), "e2e.test", new { });
        var secret = Stack.Env("LT_STRIPE_WEBHOOK_SECRET");
        (string Sent, string? Signature) request = what switch
        {
            "missing" => (paying, null),
            "wrong-secret" => (paying, Sign(paying, "whsec_not_the_secret", DateTimeOffset.UtcNow)),
            "stale" => (paying, Sign(paying, secret, DateTimeOffset.UtcNow.AddMinutes(-10))), // outside the 5-minute tolerance
            "tampered" => (paying, Sign(harmless, secret, DateTimeOffset.UtcNow)), // signed for another body
            "garbage" => (paying, "not-a-signature"),
            "no-signature-part" => (paying, "t=" + DateTimeOffset.UtcNow.ToUnixTimeSeconds()),
            _ => throw new ArgumentOutOfRangeException(nameof(what)),
        };

        using var response = await PostWebhookAsync(request.Sent, request.Signature);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        await AssertStillOpenAsync(customer, orderId);
    }

    [Theory]
    [InlineData("not-json")]
    [InlineData("array")]
    [InlineData("no-created")]
    [InlineData("numeric-id")]
    [InlineData("string-created")]
    public async Task ValidlySignedBodyThatIsNotAStripeEventIs400AndChangesNothing(string what) // LLD 04 §6.2 step 1
    {
        Stack.Require();
        var (customer, orderId, paymentId) = await OpenPaymentAsync();
        object session = new { id = "cs_e2e_" + Users.UniqueSuffix(), payment_status = "paid", payment_intent = "pi_e2e", metadata = new { payment_id = paymentId } };
        var type = "checkout.session.completed";
        var body = what switch
        {
            "not-json" => "not json at all",
            "array" => "[]",
            "no-created" => JsonSerializer.Serialize(new { id = "evt_e2e_" + Users.UniqueSuffix(), type, data = new { @object = session } }),
            "numeric-id" => JsonSerializer.Serialize(new { id = 42, type, created = DateTimeOffset.UtcNow.ToUnixTimeSeconds(), data = new { @object = session } }),
            "string-created" => JsonSerializer.Serialize(new { id = "evt_e2e_" + Users.UniqueSuffix(), type, created = "1", data = new { @object = session } }),
            _ => throw new ArgumentOutOfRangeException(nameof(what)),
        };

        using var response = await PostWebhookAsync(body, Sign(body, Stack.Env("LT_STRIPE_WEBHOOK_SECRET"), DateTimeOffset.UtcNow));
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        await AssertStillOpenAsync(customer, orderId);
    }

    [Fact]
    public async Task WebhookBodyAbove256KbIs413() // LLD 04 §5.1, §9, LLD 07 §4.3 (256 KB for /webhooks/stripe)
    {
        Stack.Require();
        var body = EventJson("evt_e2e_" + Users.UniqueSuffix(), "e2e.test", new { padding = new string('x', 300 * 1024) });
        using var response = await PostWebhookAsync(body, Sign(body, Stack.Env("LT_STRIPE_WEBHOOK_SECRET"), DateTimeOffset.UtcNow));
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, response.StatusCode);
    }

    [Fact]
    public async Task SignedEventWithNoRecordAndItsDuplicateAreBothAnswered200() // P-03, PR-03, LLD 04 §6.2 steps 2-4: an event with no record is stored only, a duplicate is 200
    {
        Stack.Require();
        // A completed session of a payment that does not exist: nothing to apply, so it is answered 200.
        var body = CompletedJson(Guid.NewGuid().ToString());
        var signature = Sign(body, Stack.Env("LT_STRIPE_WEBHOOK_SECRET"), DateTimeOffset.UtcNow);

        using var first = await PostWebhookAsync(body, signature);
        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        using var again = await PostWebhookAsync(body, signature);
        Assert.Equal(HttpStatusCode.OK, again.StatusCode);
    }

    [Fact]
    public async Task ADuplicateCompletedEventHasOneEffect() // BI-03, PR-01, PR-03, P-03, CHK-R12: Stripe delivers at least once
    {
        Stack.Require();
        var admin = await Users.AdminAsync();
        var customer = await Users.GoogleCustomerAsync();
        var (_, sku) = await Shop.ProductAsync(admin);
        var checkout = await PendingOrderAsync(customer, sku, 1);
        var orderId = Text(checkout, "orderId");
        var sessionId = SessionId(checkout);
        var paidOrder = await PayAsync(customer, checkout);
        var before = (await admin.Http.GetJsonAsync($"/api/admin/payments/{orderId}")).GetProperty("payment");

        await Fakes.ReplayWebhookAsync(sessionId); // the same event id (evt_test_{session}) again, twice
        await Fakes.ReplayWebhookAsync(sessionId);

        var after = (await admin.Http.GetJsonAsync($"/api/admin/payments/{orderId}")).GetProperty("payment");
        Assert.Equal("succeeded", Text(after, "status"));
        Assert.Equal(Cents(before, "version"), Cents(after, "version")); // the payment changed once
        var order = await GetOrderAsync(customer, orderId);
        Assert.Equal("paid", Text(order, "status"));
        Assert.Equal(Cents(paidOrder, "version"), Cents(order, "version"));
        Assert.Single(Items(order, "history"), h => Text(h, "toStatus") == "paid"); // one transition to paid
    }

    [Fact]
    public async Task ExpiredSessionEventExpiresTheOpenPaymentAndALaterPaymentStillSucceeds() // LLD 04 §6.2 (expired, completed), P-05: money was taken, so it is recorded
    {
        Stack.Require();
        var admin = await Users.AdminAsync();
        var customer = await Users.GoogleCustomerAsync();
        var (_, sku) = await Shop.ProductAsync(admin);
        var checkout = await PendingOrderAsync(customer, sku, 1);
        var orderId = Text(checkout, "orderId");
        var paymentId = Text((await admin.Http.GetJsonAsync($"/api/admin/payments/{orderId}")).GetProperty("payment"), "id");

        var expired = EventJson("evt_e2e_" + Users.UniqueSuffix(), "checkout.session.expired", new { id = SessionId(checkout), metadata = new { payment_id = paymentId } });
        using (var response = await PostWebhookAsync(expired, Sign(expired, Stack.Env("LT_STRIPE_WEBHOOK_SECRET"), DateTimeOffset.UtcNow)))
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        await Poll.UntilAsync(
            async () => Text((await admin.Http.GetJsonAsync($"/api/admin/payments/{orderId}")).GetProperty("payment"), "status"), status => status == "expired", "the payment to expire");

        await Fakes.PayAsync(SessionId(checkout)); // the customer pays on the page after all
        await Poll.UntilAsync(
            async () => Text((await admin.Http.GetJsonAsync($"/api/admin/payments/{orderId}")).GetProperty("payment"), "status"), status => status == "succeeded", "the payment to succeed after it expired");
    }

    [Fact]
    public async Task DisputeEventsAreRecordedAndTheNewestEventWins() // LLD 04 §6.2 disputes, §8 "Dispute events arrive out of order"
    {
        Stack.Require();
        var admin = await Users.AdminAsync();
        var customer = await Users.GoogleCustomerAsync();
        var (_, sku) = await Shop.ProductAsync(admin);
        var paid = await PaidOrderAsync(customer, sku, 1);
        var orderId = Text(paid, "id");
        var intent = Text((await admin.Http.GetJsonAsync($"/api/admin/payments/{orderId}")).GetProperty("payment"), "stripePaymentIntentId");
        var disputeId = "dp_e2e_" + Users.UniqueSuffix();
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();

        async Task SendAsync(string type, string status, long created)
        {
            var body = EventJson($"evt_e2e_{Users.UniqueSuffix()}", type, new { id = disputeId, payment_intent = intent, status, amount = Cents(paid, "totalCents"), reason = "fraudulent", created = now }, created);
            using var response = await PostWebhookAsync(body, Sign(body, Stack.Env("LT_STRIPE_WEBHOOK_SECRET"), DateTimeOffset.UtcNow));
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        }

        async Task<JsonElement> DisputeAsync() => Assert.Single(Items(await admin.Http.GetJsonAsync($"/api/admin/payments/{orderId}"), "disputes"));

        await SendAsync("charge.dispute.created", "needs_response", now + 10);
        var created = await DisputeAsync();
        Assert.Equal(disputeId, Text(created, "stripeDisputeId"));
        Assert.Equal("needs_response", Text(created, "status"));
        Assert.Equal("fraudulent", Text(created, "reason"));
        Assert.Equal(Cents(paid, "totalCents"), Cents(created, "amountCents"));

        await SendAsync("charge.dispute.closed", "won", now + 30);
        Assert.Equal("won", Text(await DisputeAsync(), "status"));
        await SendAsync("charge.dispute.updated", "under_review", now + 20); // older than the closing event: it must not win
        Assert.Equal("won", Text(await DisputeAsync(), "status"));
    }

    // ---- helpers ----

    private static string EventJson(string id, string type, object obj, long? created = null) =>
        JsonSerializer.Serialize(new { id, @object = "event", type, created = created ?? DateTimeOffset.UtcNow.ToUnixTimeSeconds(), data = new { @object = obj } });

    /// <summary>The <c>Stripe-Signature</c> header: <c>t=unix,v1=hex HMAC-SHA256 of "t.body"</c> (deploy/loadtest/fakes Webhooks.cs).</summary>
    private static string Sign(string body, string secret, DateTimeOffset at)
    {
        var t = at.ToUnixTimeSeconds();
        return $"t={t},v1={Convert.ToHexStringLower(HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), Encoding.UTF8.GetBytes($"{t}.{body}")))}";
    }

    /// <summary>The raw body is sent as is, so the signature covers exactly these bytes. Its own anonymous IP keeps the webhook rate limit (per IP) out of the way.</summary>
    private static async Task<HttpResponseMessage> PostWebhookAsync(string body, string? signature)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(Stack.Gateway, Webhook)) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        request.Headers.Add("X-Forwarded-For", Users.AnonymousIp());
        request.Headers.ConnectionClose = true; // a refusal (the 413 above all) can make the gateway close the connection, and a pooled one would then fail the next request
        if (signature is not null) request.Headers.TryAddWithoutValidation("Stripe-Signature", signature);
        return await Raw.SendAsync(request, TestContext.Current.CancellationToken);
    }

    /// <summary>A paid <c>checkout.session.completed</c> of the payment, as Stripe would send it.</summary>
    private static string CompletedJson(string paymentId) =>
        EventJson("evt_e2e_" + Users.UniqueSuffix(), "checkout.session.completed", new { id = "cs_e2e_" + Users.UniqueSuffix(), payment_status = "paid", payment_intent = "pi_e2e", metadata = new { payment_id = paymentId } });

    /// <summary>A checkout whose payment is open and whose order is pending; a refused webhook must leave both so.</summary>
    private static async Task<(Customer Customer, string OrderId, string PaymentId)> OpenPaymentAsync()
    {
        var admin = await Users.AdminAsync();
        var customer = await Users.GoogleCustomerAsync();
        var (_, sku) = await Shop.ProductAsync(admin);
        var orderId = Text(await PendingOrderAsync(customer, sku, 1), "orderId");
        var paymentId = Text((await admin.Http.GetJsonAsync($"/api/admin/payments/{orderId}")).GetProperty("payment"), "id");
        return (customer, orderId, paymentId);
    }

    /// <summary>The payment is still <c>open</c> and the order <c>pending_payment</c> (a paid order is only asynchronous, so the payment is the strict check).</summary>
    private static async Task AssertStillOpenAsync(Customer customer, string orderId)
    {
        var admin = await Users.AdminAsync();
        Assert.Equal("open", Text((await admin.Http.GetJsonAsync($"/api/admin/payments/{orderId}")).GetProperty("payment"), "status"));
        Assert.Equal("pending_payment", Text(await GetOrderAsync(customer, orderId), "status"));
    }
}
