using Bloom.LoadTest.Fakes;

FakesApp.Build(args).Run();

public static class FakesApp
{
    private record IdTokenRequest(string? Email, string? Name);

    private record BuyRequest(string? Rate, string? Metadata);

    private record RefundRequest(string? Transaction);

    private record TrackRequest(string? Status, string? Substatus);

    private static readonly string[] TrackStatuses = ["TRANSIT", "DELIVERED", "RETURNED", "FAILURE", "UNKNOWN"];

    public static WebApplication Build(string[] args, Action<WebApplicationBuilder>? configure = null)
    {
        var builder = WebApplication.CreateBuilder(args);
        configure?.Invoke(builder);
        builder.Services.AddHttpClient(Webhooks.ClientName);
        builder.Services.AddSingleton<StripeFake>();
        builder.Services.AddSingleton<ShippoFake>();
        builder.Services.AddSingleton<GoogleFake>();
        builder.Services.AddSingleton<Webhooks>();
        builder.Services.AddHostedService(sp => sp.GetRequiredService<Webhooks>());
        var app = builder.Build();

        app.MapMethods("/v1/{**rest}", ["GET", "POST"], async (HttpContext ctx, StripeFake stripe, Webhooks webhooks) =>
        {
            var form = ctx.Request.Method == "GET"
                ? ctx.Request.Query.SelectMany(q => q.Value.Select(v => KeyValuePair.Create(q.Key, v ?? ""))).ToList()
                : (await ctx.Request.ReadFormAsync()).SelectMany(q => q.Value.Select(v => KeyValuePair.Create(q.Key, v ?? ""))).ToList();
            var (status, body) = stripe.Handle(ctx.Request.Method, ctx.Request.Path, form, ctx.Request.Headers["Idempotency-Key"].FirstOrDefault(), out var created);
            if (created is not null) webhooks.Offer(created);
            return Results.Json(body, statusCode: status);
        });

        app.MapGet("/google/certs", (GoogleFake google) => Results.Json(google.Jwks()));
        app.MapPost("/google/id-token", (IdTokenRequest request, GoogleFake google) =>
            string.IsNullOrWhiteSpace(request.Email) ? Results.BadRequest() : Results.Json(new { idToken = google.Mint(request.Email, request.Name) }));

        // Shippo: Fulfillment:Shippo:BaseUrl is http://fakes:8080/shippo/ (e2e overlay), so the client's relative paths land here.
        app.MapPost("/shippo/shipments/", (ShippoFake shippo) => Results.Json(shippo.NewShipment()));
        app.MapPost("/shippo/transactions/", (BuyRequest r, ShippoFake shippo) =>
            string.IsNullOrWhiteSpace(r.Rate) || string.IsNullOrWhiteSpace(r.Metadata) ? Results.BadRequest() : Results.Json(shippo.Buy(r.Metadata)));
        app.MapGet("/shippo/transactions/", (int? page, HttpRequest req, ShippoFake shippo) =>
            Results.Json(shippo.List(Math.Max(page ?? 1, 1), p => $"{req.Scheme}://{req.Host}{req.PathBase}/shippo/transactions/?results={ShippoFake.PageSize}&page={p}")));
        app.MapPost("/shippo/refunds/", (RefundRequest r, ShippoFake shippo) =>
            r.Transaction is not null && shippo.Refund(r.Transaction) ? Results.Json(new { status = "SUCCESS" }) : Results.NotFound());
        app.MapGet("/shippo/tracks/{carrier}/{number}", (string number, ShippoFake shippo) => Results.Json(shippo.Track(number)));

        // E2E controls (deploy/e2e): the tests decide when a payment completes and when a parcel moves. Run with Fakes:Stripe:PayFraction=0.
        app.MapPost("/_e2e/shippo/tracks/{number}", async (string number, TrackRequest r, ShippoFake shippo, Webhooks webhooks, HttpContext ctx) =>
        {
            if (r.Status is null || !TrackStatuses.Contains(r.Status)) return Results.BadRequest();
            shippo.SetTrack(number, r.Status, r.Substatus);
            return Results.StatusCode(await webhooks.PostShippoTrackAsync(number, ctx.RequestAborted));
        });
        app.MapGet("/_e2e/shippo/labels", (string metadata, ShippoFake shippo) =>
            shippo.Find(metadata) is { } l ? Results.Json(new { trackingNumber = l.TrackingNumber, transactionId = l.TransactionId, voided = l.Voided }) : Results.NotFound());
        app.MapPost("/_e2e/stripe/sessions/{id}/pay", async (string id, StripeFake stripe, Webhooks webhooks, HttpContext ctx) =>
        {
            if (stripe.Find(id) is null) return Results.NotFound();
            return stripe.Pay(id) is { } s ? Results.Json(new { delivered = await webhooks.SendCompletedAsync(s, ctx.RequestAborted) }) : Results.Conflict();
        });
        app.MapPost("/_e2e/stripe/sessions/{id}/webhook", async (string id, StripeFake stripe, Webhooks webhooks, HttpContext ctx) =>
        {
            // BI-03: Stripe delivers at least once, so a test can replay the event of a paid session.
            if (stripe.Find(id) is not { } s) return Results.NotFound();
            return s.PaymentStatus == "paid" ? Results.Json(new { delivered = await webhooks.SendCompletedAsync(s, ctx.RequestAborted) }) : Results.Conflict();
        });

        app.MapGet("/_stats", (StripeFake stripe, Webhooks webhooks) => new { sessionsCreated = stripe.SessionsCreated, webhooksDelivered = webhooks.Delivered, webhooksFailed = webhooks.Failed });

        return app;
    }
}
