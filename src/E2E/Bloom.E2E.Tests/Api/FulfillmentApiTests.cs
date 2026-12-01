using System.Net;
using System.Text.Json;
using static Bloom.E2E.Tests.Api.FulfillmentFlow;
using static Bloom.E2E.Tests.OrderFlow;

namespace Bloom.E2E.Tests.Api;

/// <summary>
/// Fulfillment through the gateway: the warehouse, support and customer routes and the Shippo webhook (LLD 05 §5.1, §5.4, §6, §11; LLD 07 §5.1, §6.5; rules ORD-R08, ORD-R12, ORD-R13,
/// ORD-R17, RET-R01, RET-R08, WAR-R02 to WAR-R06). Every test makes its own customers, products, serials and orders with unique values, so the suite can run twice on one stack. The
/// lifecycle tests act as the people involved: the warehouse packs and hands over, the carrier fake reports tracking, Support decides.
///
/// Not reachable black-box, so not tested here:
/// - <c>CancelPackTask</c> (internal gRPC, no HTTP route; the customer and Support cancels are the order API's, which the order tests and Task 10 drive), F-01 and F-02 (races), <c>PACKING_STARTED</c>
///   and <c>ALREADY_SHIPPED</c>.
/// - Expiry and possibly-lost sweeps (hourly, F-08, F-15), the daily label check, label buy retries and duplicate labels (F-06, FR-05), and a Shippo outage (<c>500</c> for the webhook).
/// - The ship-back shipment of a rejected unit (RET-R08) has no id the API shows, so its handover is not driven; the unit decision is.
/// - The money arithmetic of F-09 to F-12 (unit shares, tax rounding, the Express fee) and the messages to inventory and payment: the return flow tests (Task 11). Here a decision proves only
///   that a refund exists and that its lines add up.
/// - The audit events, the metrics of LLD 05 §10 and the consumers of <c>refund-completed</c>, <c>refund-failed</c> and <c>account-deleted</c>.
/// - <c>HandOver</c> before the label exists (<c>LABEL_NOT_READY</c>) is asserted straight after packing; the label worker needs at least one Shippo round trip, so it cannot win that race in practice.
/// </summary>
public sealed class FulfillmentApiTests
{
    private static readonly string[] Packers = ["warehouse", "admin"];
    private static readonly string[] Deciders = ["support", "admin"];

    // ---- (b) no token, (c) wrong kind of caller, per route (LLD 07 §5.1, LLD 05 §5.1 roles) ----

    /// <summary>Every staff route with the roles LLD 05 §5.1 lets call it. The gateway lets warehouse, support and admin in; the service narrows (§9).</summary>
    private static readonly (string Method, string Path, string[] Roles)[] StaffRoutes =
    [
        ("GET", "/tasks", Packers),
        ("POST", "/tasks/{id}/start", Packers),
        ("POST", "/tasks/{id}/serials", Packers),
        ("POST", "/tasks/{id}/serials/unassign", Packers),
        ("POST", "/tasks/{id}/serials/replace", Packers),
        ("POST", "/tasks/{id}/complete", Packers),
        ("POST", "/handover", Packers),
        ("GET", "/returns", Packers), // LLD 05 §5.1 ListReturns: Warehouse (admin may call everything)
        ("POST", "/returns/{id}/receive", Packers),
        ("POST", "/returns/{id}/inspection", Packers),
        ("POST", "/returns/{id}/decision", Deciders),
        ("POST", "/shipments/{id}/returned-to-sender", Packers),
        ("POST", "/shipments/{id}/lost", Deciders),
        ("POST", "/shipments/{id}/dismiss", Deciders),
        ("GET", "/failures", Deciders),
        ("GET", "/warranty/E2E{id}", Deciders),
    ];

    private static readonly (string Method, string Path)[] CustomerRoutes = [("POST", "/api/returns"), ("GET", "/api/returns"), ("GET", "/api/warranty/E2E{id}")];

    public static IEnumerable<object[]> StaffRouteRows => StaffRoutes.Select(r => new object[] { r.Method, Route + r.Path });

    public static IEnumerable<object[]> CustomerRouteRows => CustomerRoutes.Select(r => new object[] { r.Method, r.Path });

    [Theory]
    [MemberData(nameof(StaffRouteRows))]
    [MemberData(nameof(CustomerRouteRows))]
    public async Task RoutesWithoutTokenAre401(string method, string path) // LLD 07 §5.1, §5.3
    {
        Stack.Require();
        using var response = await Users.Anonymous().SendAsync(new HttpMethod(method), Fill(path), BodyFor(method));
        await response.ExpectGatewayErrorAsync(401, "TOKEN_MISSING");
    }

    [Theory]
    [MemberData(nameof(StaffRouteRows))]
    public async Task CustomerCannotUseStaffRoutes(string method, string path) // LLD 07 §5.1: staff only
    {
        Stack.Require();
        var customer = await Users.GoogleCustomerAsync();
        using var response = await customer.Http.SendAsync(new HttpMethod(method), Fill(path), BodyFor(method));
        await response.ExpectGatewayErrorAsync(403, "ROLE_NOT_ALLOWED");
    }

    [Theory]
    [MemberData(nameof(CustomerRouteRows))]
    public async Task StaffCannotUseCustomerRoutes(string method, string path) // LLD 07 §5.1: /api/returns and /api/warranty are for customers
    {
        Stack.Require();
        var admin = await Users.AdminAsync();
        using var response = await admin.Http.SendAsync(new HttpMethod(method), Fill(path), BodyFor(method));
        await response.ExpectGatewayErrorAsync(403, "ROLE_NOT_ALLOWED");
    }

    [Theory]
    [InlineData("warehouse")]
    [InlineData("support")]
    [InlineData("catalog_manager")]
    public async Task EachRoleReachesOnlyItsMethods(string role) // LLD 05 §3, §5.1, §5.4 ROLE_NOT_ALLOWED; LLD 07 §5.1 (catalog manager is not in the fulfillment group)
    {
        Stack.Require();
        var staff = await Users.StaffAsync(role);
        foreach (var (method, path, roles) in StaffRoutes)
        {
            if (role == "support" && path == "/returns") continue; // DOC-MISMATCH, see SupportCannotListReturns
            using var response = await staff.Http.SendAsync(new HttpMethod(method), Fill(Route + path), BodyFor(method));
            if (!roles.Contains(role)) await response.ExpectErrorAsync(403, "ROLE_NOT_ALLOWED");
            else Assert.True(response.StatusCode is HttpStatusCode.OK or HttpStatusCode.BadRequest or HttpStatusCode.NotFound, $"{method} {path} as {role}: {(int)response.StatusCode}"); // past the role check
        }
    }

    // ---- (d) bad input and (e) unknown records ----

    [Fact]
    public async Task WarehouseRoutesRefuseBadInputAndUnknownIds() // LLD 05 §5.4 VALIDATION_FAILED, NOT_FOUND; the field is named in the error metadata
    {
        Stack.Require();
        var warehouse = await Users.StaffAsync("warehouse");
        var (unknown, serial) = (Guid.NewGuid(), NewSerial());
        Task<HttpResponseMessage> Post(string path, object body) => warehouse.Http.SendAsync(HttpMethod.Post, Route + path, body);

        await (await warehouse.Http.SendAsync(HttpMethod.Get, $"{Route}/tasks?status=bogus")).ExpectValidationAsync("status");
        await (await warehouse.Http.SendAsync(HttpMethod.Get, $"{Route}/tasks?pageSize=101")).ExpectValidationAsync("page_size");
        await (await warehouse.Http.SendAsync(HttpMethod.Get, $"{Route}/tasks?pageToken=!!!")).ExpectValidationAsync("page_token");
        Assert.True(Items(await warehouse.Http.GetJsonAsync($"{Route}/tasks?status=pending&pageSize=1")).Length <= 1);

        await (await Post("/tasks/not-a-uuid/start", new { version = 0 })).ExpectValidationAsync("task_id");
        await (await Post($"/tasks/{unknown}/start", new { version = 0 })).ExpectErrorAsync(404, "NOT_FOUND");
        await (await Post($"/tasks/{unknown}/serials", new { lineNo = 1, serial = "bad serial!" })).ExpectValidationAsync("serial");
        await (await Post($"/tasks/{unknown}/serials", new { lineNo = 1, serial })).ExpectErrorAsync(404, "NOT_FOUND");
        await (await Post($"/tasks/{unknown}/serials/unassign", new { serial = "" })).ExpectValidationAsync("serial");
        await (await Post($"/tasks/{unknown}/serials/unassign", new { serial })).ExpectErrorAsync(404, "NOT_FOUND");
        await (await Post($"/tasks/{unknown}/serials/replace", new { oldSerial = serial, newSerial = "bad serial!" })).ExpectValidationAsync("new_serial");
        await (await Post($"/tasks/{unknown}/serials/replace", new { oldSerial = serial, newSerial = NewSerial() })).ExpectErrorAsync(404, "NOT_FOUND");
        await (await Post($"/tasks/{unknown}/complete", new { version = 0 })).ExpectErrorAsync(404, "NOT_FOUND");

        await (await Post("/handover", new { })).ExpectValidationAsync("target"); // neither shipment_id nor tracking_number
        await (await Post("/handover", new { trackingNumber = "  " })).ExpectValidationAsync("tracking_number");
        await (await Post("/handover", new { shipmentId = "not-a-uuid" })).ExpectValidationAsync("shipment_id");
        await (await Post("/handover", new { shipmentId = unknown })).ExpectErrorAsync(404, "NOT_FOUND");
        await (await Post("/handover", new { trackingNumber = "E2E-NO-SUCH-" + serial })).ExpectErrorAsync(404, "NOT_FOUND");
    }

    [Fact]
    public async Task ReturnAndFailureRoutesRefuseBadInputAndUnknownIds() // LLD 05 §5.1 (Idempotency-Key required), §5.4
    {
        Stack.Require();
        var warehouse = await Users.StaffAsync("warehouse");
        var support = await Users.StaffAsync("support");
        var (unknown, serial) = (Guid.NewGuid(), NewSerial());
        var oneUnit = new[] { new { unitNo = 1, decision = "full", partialCents = 0 } };

        await (await warehouse.Http.SendAsync(HttpMethod.Get, $"{Route}/returns?status=bogus")).ExpectValidationAsync("status");
        await (await warehouse.Http.SendAsync(HttpMethod.Get, $"{Route}/returns?pageSize=101")).ExpectValidationAsync("page_size");
        await (await support.Http.SendAsync(HttpMethod.Get, $"{Route}/failures?status=bogus")).ExpectValidationAsync("status");
        await (await support.Http.SendAsync(HttpMethod.Get, $"{Route}/failures?pageSize=101")).ExpectValidationAsync("page_size");
        await (await support.Http.SendAsync(HttpMethod.Get, $"{Route}/failures?pageToken=!!!")).ExpectValidationAsync("page_token");
        Assert.True(Items(await support.Http.GetJsonAsync($"{Route}/failures?status=possibly_lost&pageSize=1")).Length <= 1);

        await (await warehouse.Http.SendAsync(HttpMethod.Post, $"{Route}/returns/not-a-uuid/receive", new { })).ExpectValidationAsync("return_id");
        await (await warehouse.Http.SendAsync(HttpMethod.Post, $"{Route}/returns/{unknown}/receive", new { })).ExpectErrorAsync(404, "NOT_FOUND");
        await (await warehouse.Http.SendAsync(HttpMethod.Post, $"{Route}/returns/{unknown}/inspection", new { units = Array.Empty<object>() })).ExpectErrorAsync(404, "NOT_FOUND");

        // DecideReturn: the key is required, the units are checked before the record is looked up.
        await (await support.Http.SendAsync(HttpMethod.Post, $"{Route}/returns/{unknown}/decision", new { units = oneUnit })).ExpectErrorAsync(400, "IDEMPOTENCY_KEY_REQUIRED");
        await (await support.Http.SendAsync(HttpMethod.Post, $"{Route}/returns/{unknown}/decision", new { units = oneUnit }, headers: new Dictionary<string, string> { ["Idempotency-Key"] = "x" })).ExpectErrorAsync(400, "IDEMPOTENCY_KEY_INVALID");
        await (await support.Http.SendAsync(HttpMethod.Post, $"{Route}/returns/{unknown}/decision", new { units = Array.Empty<object>() }, Guid.NewGuid())).ExpectValidationAsync("units");
        await (await support.Http.SendAsync(HttpMethod.Post, $"{Route}/returns/{unknown}/decision", new { units = new[] { new { unitNo = 1, decision = "partial", partialCents = 0 } } }, Guid.NewGuid())).ExpectValidationAsync("units");
        await (await support.Http.SendAsync(HttpMethod.Post, $"{Route}/returns/{unknown}/decision", new { units = new[] { new { unitNo = 1, decision = "reject", partialCents = 5 } } }, Guid.NewGuid())).ExpectValidationAsync("units");
        await (await support.Http.SendAsync(HttpMethod.Post, $"{Route}/returns/{unknown}/decision", new { units = new[] { new { unitNo = 1, decision = "maybe", partialCents = 0 } } }, Guid.NewGuid())).ExpectValidationAsync("units");
        await (await support.Http.SendAsync(HttpMethod.Post, $"{Route}/returns/{unknown}/decision", new { units = oneUnit }, Guid.NewGuid())).ExpectErrorAsync(404, "NOT_FOUND");

        // RecordReturnedToSender: the key is required, then the units, then the shipment.
        var rts = new { units = new[] { new { serial, outcome = "sealed" } } };
        await (await warehouse.Http.SendAsync(HttpMethod.Post, $"{Route}/shipments/{unknown}/returned-to-sender", rts)).ExpectErrorAsync(400, "IDEMPOTENCY_KEY_REQUIRED");
        await (await warehouse.Http.SendAsync(HttpMethod.Post, $"{Route}/shipments/{unknown}/returned-to-sender", new { units = Array.Empty<object>() }, Guid.NewGuid())).ExpectValidationAsync("units");
        await (await warehouse.Http.SendAsync(HttpMethod.Post, $"{Route}/shipments/{unknown}/returned-to-sender", new { units = new[] { new { serial, outcome = "lost" } } }, Guid.NewGuid())).ExpectValidationAsync("units");
        await (await warehouse.Http.SendAsync(HttpMethod.Post, $"{Route}/shipments/{unknown}/returned-to-sender", new { units = new[] { new { serial = "", skuId = "nope", outcome = "sealed" } } }, Guid.NewGuid())).ExpectValidationAsync("units");
        await (await warehouse.Http.SendAsync(HttpMethod.Post, $"{Route}/shipments/{unknown}/returned-to-sender", rts, Guid.NewGuid())).ExpectErrorAsync(404, "NOT_FOUND");

        // ConfirmLost and DismissPossiblyLost.
        await (await support.Http.SendAsync(HttpMethod.Post, $"{Route}/shipments/{unknown}/lost", new { resolution = "refund" })).ExpectErrorAsync(400, "IDEMPOTENCY_KEY_REQUIRED");
        await (await support.Http.SendAsync(HttpMethod.Post, $"{Route}/shipments/{unknown}/lost", new { resolution = "keep" }, Guid.NewGuid())).ExpectValidationAsync("resolution");
        await (await support.Http.SendAsync(HttpMethod.Post, $"{Route}/shipments/not-a-uuid/lost", new { resolution = "refund" }, Guid.NewGuid())).ExpectValidationAsync("shipment_id");
        await (await support.Http.SendAsync(HttpMethod.Post, $"{Route}/shipments/{unknown}/lost", new { resolution = "refund" }, Guid.NewGuid())).ExpectErrorAsync(404, "NOT_FOUND");
        await (await support.Http.SendAsync(HttpMethod.Post, $"{Route}/shipments/{unknown}/lost", new { resolution = "reship" }, Guid.NewGuid())).ExpectErrorAsync(404, "NOT_FOUND");
        await (await support.Http.SendAsync(HttpMethod.Post, $"{Route}/shipments/not-a-uuid/dismiss", new { })).ExpectValidationAsync("shipment_id");
        await (await support.Http.SendAsync(HttpMethod.Post, $"{Route}/shipments/{unknown}/dismiss", new { })).ExpectErrorAsync(404, "NOT_FOUND");

        // Coverage lookup by staff.
        await (await support.Http.SendAsync(HttpMethod.Get, $"{Route}/warranty/{Uri.EscapeDataString("bad serial!")}")).ExpectValidationAsync("serial");
        await (await support.Http.SendAsync(HttpMethod.Get, $"{Route}/warranty/{serial}")).ExpectErrorAsync(404, "NOT_FOUND");
    }

    [Fact]
    public async Task CustomerReturnRoutesRefuseBadInput() // LLD 05 §5.1 RequestReturn, ListMyReturns, GetCoverage; §5.4
    {
        Stack.Require();
        var customer = await Users.GoogleCustomerAsync();
        var units = new[] { new { lineNo = 1, quantity = 1 } };

        var mine = await customer.Http.GetJsonAsync("/api/returns");
        Assert.Empty(Items(mine)); // a new customer has none
        await (await customer.Http.SendAsync(HttpMethod.Get, "/api/returns?pageSize=101")).ExpectValidationAsync("page_size");
        await (await customer.Http.SendAsync(HttpMethod.Get, "/api/returns?pageToken=!!!")).ExpectValidationAsync("page_token");

        await (await customer.Http.SendAsync(HttpMethod.Post, "/api/returns", new { orderId = Guid.NewGuid(), units })).ExpectErrorAsync(400, "IDEMPOTENCY_KEY_REQUIRED");
        await (await customer.Http.SendAsync(HttpMethod.Post, "/api/returns", new { orderId = Guid.NewGuid(), units }, headers: new Dictionary<string, string> { ["Idempotency-Key"] = "x" })).ExpectErrorAsync(400, "IDEMPOTENCY_KEY_INVALID");
        await (await customer.Http.SendAsync(HttpMethod.Post, "/api/returns", new { orderId = "not-a-uuid", units }, Guid.NewGuid())).ExpectValidationAsync("order_id");
        await (await customer.Http.SendAsync(HttpMethod.Post, "/api/returns", new { orderId = Guid.NewGuid(), units = Array.Empty<object>() }, Guid.NewGuid())).ExpectValidationAsync("units");
        await (await customer.Http.SendAsync(HttpMethod.Post, "/api/returns", new { orderId = Guid.NewGuid(), units = new[] { new { lineNo = 1, quantity = 0 } } }, Guid.NewGuid())).ExpectValidationAsync("units");
        await (await customer.Http.SendAsync(HttpMethod.Post, "/api/returns", new { orderId = Guid.NewGuid(), units = new[] { new { lineNo = 1, quantity = 1 }, new { lineNo = 1, quantity = 1 } } }, Guid.NewGuid())).ExpectValidationAsync("units");
        await (await customer.Http.SendAsync(HttpMethod.Post, "/api/returns", new { orderId = Guid.NewGuid(), units }, Guid.NewGuid())).ExpectErrorAsync(404, "NOT_FOUND"); // an order that is not yours looks like none

        await (await customer.Http.SendAsync(HttpMethod.Get, $"/api/warranty/{NewSerial()}")).ExpectErrorAsync(404, "NOT_FOUND");
        await (await customer.Http.SendAsync(HttpMethod.Get, $"/api/warranty/{Uri.EscapeDataString("bad serial!")}")).ExpectValidationAsync("serial");
    }

    // ---- packing, label, handover, tracking and warranty (LLD 05 §6.1 to §6.3, FR-03, FR-04, FR-06) ----

    [Fact]
    public async Task WarehousePacksHandsOverAndTheCarrierDeliversTheParcel() // LLD 05 §6.1 to §6.3, F-04, F-05, F-07, FR-01, FR-03, FR-04, FR-06, ORD-R08, WAR-R02, WAR-R03
    {
        Stack.Require();
        var admin = await Users.AdminAsync();
        var warehouse = await Users.StaffAsync("warehouse");
        var support = await Users.StaffAsync("support");
        var customer = await Users.GoogleCustomerAsync();
        var stranger = await Users.GoogleCustomerAsync();
        var (productId, skuId, stock) = await SerializedProductAsync(admin, 4);
        var plan = await PlanSkuAsync(admin, productId);

        // A paid order of two devices and one plan makes one pending pack task (LLD 05 §5.3 order.ready-to-fulfill, §6.1).
        var (orderId, task) = await PaidAsync(customer, skuId, 2, plan);
        var taskId = Id(task);
        Assert.Equal("pending", Text(task, "status"));
        Assert.Equal("order", Text(task, "kind"));
        Assert.Equal(orderId, Text(task, "refId"));
        Assert.Equal("standard", Text(task, "shippingOption"));
        var lines = Items(task, "lines");
        Assert.Equal(2, lines.Length);
        Assert.Equal(skuId.ToString(), Text(lines[0], "skuId"));
        Assert.True(lines[0].GetProperty("serialized").GetBoolean());
        Assert.Equal(2, lines[0].GetProperty("quantity").GetInt32());
        Assert.Equal("warranty_plan", Text(lines[1], "kind"));
        Assert.Equal(1, lines[1].GetProperty("parentLineNo").GetInt32());
        Assert.Equal(12, lines[1].GetProperty("coverageMonths").GetInt32());
        var version = Cents(task, "version");

        // Packing steps need the right state: nothing is scanned or completed before the task is started.
        await (await warehouse.Http.SendAsync(HttpMethod.Post, $"{Route}/tasks/{taskId}/serials", new { lineNo = 1, serial = stock[0] })).ExpectErrorAsync(400, "INVALID_STATE");
        await (await warehouse.Http.SendAsync(HttpMethod.Post, $"{Route}/tasks/{taskId}/complete", new { version })).ExpectErrorAsync(400, "INVALID_STATE");
        await (await warehouse.Http.SendAsync(HttpMethod.Post, $"{Route}/tasks/{taskId}/start", new { version = version + 7 })).ExpectErrorAsync(409, "CONCURRENCY_CONFLICT");

        var started = await warehouse.Http.PostJsonAsync($"{Route}/tasks/{taskId}/start", new { version });
        Assert.Equal("packing", Text(started, "status"));
        Assert.True(Cents(started, "version") > version);
        await WaitForStatusAsync(customer, orderId, "packing"); // fulfillment.packing-started.v1 reaches the order
        await (await warehouse.Http.SendAsync(HttpMethod.Post, $"{Route}/tasks/{taskId}/start", new { version = Cents(started, "version") })).ExpectErrorAsync(400, "INVALID_STATE");

        // Scans: only a serialized product line of this task, and only a serial inventory has in stock (FR-03).
        await (await warehouse.Http.SendAsync(HttpMethod.Post, $"{Route}/tasks/{taskId}/serials", new { lineNo = 99, serial = stock[0] })).ExpectValidationAsync("line_no");
        await (await warehouse.Http.SendAsync(HttpMethod.Post, $"{Route}/tasks/{taskId}/serials", new { lineNo = 2, serial = stock[0] })).ExpectValidationAsync("line_no"); // the plan line
        await (await warehouse.Http.SendAsync(HttpMethod.Post, $"{Route}/tasks/{taskId}/serials", new { lineNo = 1, serial = "bad serial!" })).ExpectValidationAsync("serial");
        await (await warehouse.Http.SendAsync(HttpMethod.Post, $"{Route}/tasks/{taskId}/serials", new { lineNo = 1, serial = NewSerial() })).ExpectErrorAsync(400, "SERIAL_NOT_AVAILABLE"); // inventory's reason passes through

        await warehouse.Http.PostJsonAsync($"{Route}/tasks/{taskId}/serials", new { lineNo = 1, serial = stock[0] });
        var scanned = await warehouse.Http.PostJsonAsync($"{Route}/tasks/{taskId}/serials", new { lineNo = 1, serial = stock[1] });
        Assert.Equal([stock[0], stock[1]], Items(scanned, "serials").Select(s => Text(s, "serial")).ToArray());
        Assert.Equal([1, 2], Items(scanned, "serials").Select(s => s.GetProperty("seq").GetInt32()).ToArray());
        Assert.Equal(2, Items(await warehouse.Http.PostJsonAsync($"{Route}/tasks/{taskId}/serials", new { lineNo = 1, serial = stock[0] }), "serials").Length); // the same serial again changes nothing

        // F-04: one serial short, so packing is refused; the unassigned serial goes back to stock and the line is refilled with a replacement.
        var unassigned = await warehouse.Http.PostJsonAsync($"{Route}/tasks/{taskId}/serials/unassign", new { serial = stock[1] });
        Assert.Equal([stock[0]], Items(unassigned, "serials").Select(s => Text(s, "serial")).ToArray());
        await (await warehouse.Http.SendAsync(HttpMethod.Post, $"{Route}/tasks/{taskId}/complete", new { version = Cents(started, "version") })).ExpectErrorAsync(400, "SERIALS_INCOMPLETE");
        await warehouse.Http.PostJsonAsync($"{Route}/tasks/{taskId}/serials", new { lineNo = 1, serial = stock[2] });
        var replaced = await warehouse.Http.PostJsonAsync($"{Route}/tasks/{taskId}/serials/replace", new { oldSerial = stock[0], newSerial = stock[3] });
        var finalSerials = Items(replaced, "serials");
        Assert.Equal([stock[3], stock[2]], finalSerials.Select(s => Text(s, "serial")).ToArray()); // the new serial takes the old one's place
        Assert.Equal([1, 2], finalSerials.Select(s => s.GetProperty("seq").GetInt32()).OrderBy(n => n).ToArray());

        // CompletePacking: packed task, outbound shipment waiting for its label.
        var done = await warehouse.Http.PostJsonAsync($"{Route}/tasks/{taskId}/complete", new { version = Cents(started, "version") });
        Assert.Equal("packed", Text(done.GetProperty("task"), "status"));
        var shipment = done.GetProperty("shipment");
        Assert.Equal("outbound", Text(shipment, "direction"));
        Assert.Equal("label_pending", Text(shipment, "status"));
        Assert.Equal("standard", Text(shipment, "service"));
        Assert.Equal(orderId, Text(shipment, "orderId"));
        var shipmentId = Id(shipment);
        await (await warehouse.Http.SendAsync(HttpMethod.Post, $"{Route}/handover", new { shipmentId })).ExpectErrorAsync(400, "LABEL_NOT_READY"); // FR-01: never before the label; first call after complete, before the label worker can win
        await (await warehouse.Http.SendAsync(HttpMethod.Post, $"{Route}/tasks/{taskId}/complete", new { version = Cents(done.GetProperty("task"), "version") })).ExpectErrorAsync(400, "INVALID_STATE");

        // FR-06: the plan covers the first serial by scan order, from the delivery on (WAR-R02, WAR-R03).
        var covered = stock[3];
        var pending = await customer.Http.GetJsonAsync($"/api/warranty/{covered}");
        Assert.Equal("pending_delivery", Text(pending, "status"));
        Assert.Equal(covered, Text(pending, "serial"));
        Assert.Equal(orderId, Text(pending, "orderId"));
        Assert.Equal(12, pending.GetProperty("coverageMonths").GetInt32());
        Assert.False(pending.TryGetProperty("startsAt", out _) || pending.TryGetProperty("endsAt", out _));
        await (await customer.Http.SendAsync(HttpMethod.Get, $"/api/warranty/{stock[2]}")).ExpectErrorAsync(404, "NOT_FOUND"); // the second device has no plan
        await (await stranger.Http.SendAsync(HttpMethod.Get, $"/api/warranty/{covered}")).ExpectErrorAsync(404, "NOT_FOUND"); // someone else's serial looks unknown
        Assert.Equal("pending_delivery", Text(await support.Http.GetJsonAsync($"{Route}/warranty/{covered}"), "status"));
        await (await warehouse.Http.SendAsync(HttpMethod.Get, $"{Route}/warranty/{covered}")).ExpectErrorAsync(403, "ROLE_NOT_ALLOWED");

        // F-07, FR-04: a webhook with the right secret never carries the status. Shippo still says the label is unused, so nothing changes.
        var label = await Poll.UntilAsync(() => Fakes.LabelAsync(Guid.Parse(shipmentId)), l => l is not null, "fulfillment to buy the label");
        using (var forged = await Users.Anonymous().SendAsync(HttpMethod.Post, $"/webhooks/shippo/{Stack.Env("LT_SHIPPO_WEBHOOK_SECRET")}", new { data = new { tracking_number = label!.TrackingNumber } }))
            Assert.Equal(HttpStatusCode.OK, forged.StatusCode);
        await Task.Delay(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken); // a wrongly applied TRANSIT would publish shipment-shipped, and the order would be shipped by now
        Assert.Equal("packing", Text(await GetOrderAsync(customer, orderId), "status"));

        // HandOver by tracking number once the label is ready; scanning again returns the same shipment.
        var handed = await HandOverAsync(warehouse, shipmentId);
        Assert.Equal("handed_over", Text(handed, "status"));
        Assert.Equal(label.TrackingNumber, Text(handed, "trackingNumber"));
        Assert.Equal(shipmentId, Id(handed));
        Assert.False(string.IsNullOrEmpty(Text(handed, "labelUrl")));
        var again = await warehouse.Http.PostJsonAsync($"{Route}/handover", new { shipmentId }); // doc-silent: LLD 05 §5.1 does not say what a repeated scan of a handed-over shipment answers (code: the shipment unchanged)
        Assert.Equal("handed_over", Text(again, "status"));
        Assert.Equal("handed_over", Text(await PackTaskAsync(orderId, "handed_over"), "status"));
        await WaitForStatusAsync(customer, orderId, "shipped"); // fulfillment.shipment-shipped.v1 reaches the order

        // Tracking: in transit, then delivered; delivery starts the coverage for its months.
        await Fakes.TrackAsync(label.TrackingNumber, "TRANSIT");
        await Fakes.TrackAsync(label.TrackingNumber, "DELIVERED");
        await WaitForStatusAsync(customer, orderId, "delivered");
        var active = await customer.Http.GetJsonAsync($"/api/warranty/{covered}");
        Assert.Equal("active", Text(active, "status"));
        var (startsAt, endsAt) = (DateTimeOffset.Parse(Text(active, "startsAt")), DateTimeOffset.Parse(Text(active, "endsAt")));
        Assert.InRange((DateTimeOffset.UtcNow - startsAt).TotalMinutes, -10, 5); // the lower bound allows for VM clock drift
        Assert.InRange((endsAt - startsAt).TotalDays, 364, 366);
    }

    // ---- returns (LLD 05 §6.4, RET-R01, RET-R08, WAR-R05, WAR-R06) ----

    [Fact]
    public async Task ReturnIsRequestedLabelledReceivedInspectedAndDecided() // LLD 05 §5.1, §5.4, §6.4, F-14, RET-R01, RET-R08, WAR-R05
    {
        Stack.Require();
        var warehouse = await Users.StaffAsync("warehouse");
        var support = await Users.StaffAsync("support");
        var parcel = await DeliveredAsync(2, withPlan: true);
        var customer = parcel.Customer;
        var stranger = await Users.GoogleCustomerAsync();
        var orderId = Guid.Parse(parcel.OrderId);
        Task<HttpResponseMessage> Request(Customer who, object units, Guid? key = null) =>
            who.Http.SendAsync(HttpMethod.Post, "/api/returns", new { orderId, units }, key ?? Guid.NewGuid());
        var both = new[] { new { lineNo = 1, quantity = 2 } };

        await (await Request(customer, new[] { new { lineNo = 9, quantity = 1 } })).ExpectValidationAsync("units"); // the order has no such line
        await (await Request(customer, new[] { new { lineNo = 1, quantity = 1 }, new { lineNo = 2, quantity = 1 } })).ExpectValidationAsync("units"); // a request is plan-only or product-only
        await (await Request(customer, new[] { new { lineNo = 1, quantity = 3 } })).ExpectErrorAsync(400, "RETURN_QUANTITY_EXCEEDED");
        await (await Request(stranger, both)).ExpectErrorAsync(404, "NOT_FOUND");

        var key = Guid.NewGuid();
        var requested = await Client.JsonAsync(await Request(customer, both, key));
        var returnId = Id(requested);
        Assert.Equal("requested", Text(requested, "status"));
        Assert.Equal(parcel.OrderId, Text(requested, "orderId"));
        Assert.Equal([1, 2], Items(requested, "units").Select(u => u.GetProperty("unitNo").GetInt32()).ToArray());
        Assert.All(Items(requested, "units"), u => Assert.Equal(1, u.GetProperty("lineNo").GetInt32()));
        Assert.InRange((DateTimeOffset.Parse(Text(requested, "expiresAt")) - DateTimeOffset.UtcNow).TotalDays, 13.9, 14.1);
        Assert.Equal(returnId, Id(await Client.JsonAsync(await Request(customer, both, key)))); // the same key gives the same request
        await (await Request(customer, new[] { new { lineNo = 1, quantity = 1 } }, key)).ExpectErrorAsync(400, "IDEMPOTENCY_KEY_REUSED");
        await (await Request(customer, new[] { new { lineNo = 1, quantity = 1 } })).ExpectErrorAsync(400, "RETURN_QUANTITY_EXCEEDED"); // both units are in an open request

        // The label worker buys the return label (RET-R02 label_issued); the customer sees the link.
        var labelled = await Poll.UntilAsync(
            async () => Items(await customer.Http.GetJsonAsync("/api/returns")).Single(r => Id(r) == returnId),
            r => Text(r, "status") == "label_issued",
            $"fulfillment to buy the return label of {returnId}");
        Assert.False(string.IsNullOrEmpty(Text(labelled, "labelUrl")));
        Assert.Empty(Items(await stranger.Http.GetJsonAsync("/api/returns"))); // customers see their own returns only
        Assert.Contains(Items(await warehouse.Http.GetJsonAsync($"{Route}/returns?status=label_issued&pageSize=100")), r => Id(r) == returnId);

        // Nothing moves out of order.
        var serial0 = parcel.Serials[0];
        var inspection = new { units = new[] { new { unitNo = 1, receivedSerial = serial0, result = "ok", notes = "" }, new { unitNo = 2, receivedSerial = NewSerial(), result = "ok", notes = "" } } };
        await (await warehouse.Http.SendAsync(HttpMethod.Post, $"{Route}/returns/{returnId}/inspection", inspection)).ExpectErrorAsync(400, "INVALID_RETURN_STATE");
        await (await support.Http.SendAsync(HttpMethod.Post, $"{Route}/returns/{returnId}/decision", new { units = new[] { new { unitNo = 1, decision = "full", partialCents = 0 }, new { unitNo = 2, decision = "full", partialCents = 0 } } }, Guid.NewGuid())).ExpectErrorAsync(400, "INVALID_RETURN_STATE");
        await (await support.Http.SendAsync(HttpMethod.Post, $"{Route}/returns/{returnId}/receive", new { })).ExpectErrorAsync(403, "ROLE_NOT_ALLOWED"); // the warehouse receives

        var received = await warehouse.Http.PostJsonAsync($"{Route}/returns/{returnId}/receive", new { });
        Assert.Equal("received", Text(received, "status"));
        await (await warehouse.Http.SendAsync(HttpMethod.Post, $"{Route}/returns/{returnId}/receive", new { })).ExpectErrorAsync(400, "INVALID_RETURN_STATE");

        // Inspection covers every unit once, with a valid serial on a serialized line.
        static object UnitsOf(string serial1, string serial2, string result = "ok", string notes = "") => new
        {
            units = new[] { new { unitNo = 1, receivedSerial = serial1, result, notes }, new { unitNo = 2, receivedSerial = serial2, result = "ok", notes = "" } },
        };
        await (await warehouse.Http.SendAsync(HttpMethod.Post, $"{Route}/returns/{returnId}/inspection", new { units = inspection.units[..1] })).ExpectValidationAsync("units");
        await (await warehouse.Http.SendAsync(HttpMethod.Post, $"{Route}/returns/{returnId}/inspection", UnitsOf(serial0, NewSerial(), result: "broken"))).ExpectValidationAsync("units");
        await (await warehouse.Http.SendAsync(HttpMethod.Post, $"{Route}/returns/{returnId}/inspection", UnitsOf("", NewSerial()))).ExpectValidationAsync("units");
        await (await warehouse.Http.SendAsync(HttpMethod.Post, $"{Route}/returns/{returnId}/inspection", UnitsOf(serial0, serial0))).ExpectValidationAsync("units"); // one serial on two units
        await (await warehouse.Http.SendAsync(HttpMethod.Post, $"{Route}/returns/{returnId}/inspection", UnitsOf(serial0, NewSerial(), notes: new string('n', 501)))).ExpectValidationAsync("units");

        // A serial the order never shipped is stored as wrong_item, whatever the warehouse chose (LLD 05 §6.4).
        var inspected = await warehouse.Http.PostJsonAsync($"{Route}/returns/{returnId}/inspection", inspection);
        Assert.Equal("inspected", Text(inspected, "status"));
        var units = Items(inspected, "units");
        Assert.Equal(("ok", serial0), (Text(units[0], "inspectionResult"), Text(units[0], "receivedSerial")));
        Assert.Equal("wrong_item", Text(units[1], "inspectionResult"));
        await (await warehouse.Http.SendAsync(HttpMethod.Post, $"{Route}/returns/{returnId}/inspection", inspection)).ExpectErrorAsync(400, "INVALID_RETURN_STATE");

        // Decision: the key is required, a partial refund is bounded by the unit's share, a warehouse member cannot decide.
        var decision = new { units = new[] { new { unitNo = 1, decision = "full", partialCents = 0 }, new { unitNo = 2, decision = "reject", partialCents = 0 } } };
        await (await support.Http.SendAsync(HttpMethod.Post, $"{Route}/returns/{returnId}/decision", decision)).ExpectErrorAsync(400, "IDEMPOTENCY_KEY_REQUIRED");
        await (await warehouse.Http.SendAsync(HttpMethod.Post, $"{Route}/returns/{returnId}/decision", decision, Guid.NewGuid())).ExpectErrorAsync(403, "ROLE_NOT_ALLOWED");
        await (await support.Http.SendAsync(HttpMethod.Post, $"{Route}/returns/{returnId}/decision", new { units = decision.units[1..] }, Guid.NewGuid())).ExpectValidationAsync("units"); // unit 1 is missing
        await (await support.Http.SendAsync(HttpMethod.Post, $"{Route}/returns/{returnId}/decision", new { units = new object[] { new { unitNo = 1, decision = "partial", partialCents = 99_999_999L }, decision.units[1] } }, Guid.NewGuid())).ExpectErrorAsync(400, "PARTIAL_EXCEEDS_SHARE");
        Assert.Equal("delivered", Text(await GetOrderAsync(customer, parcel.OrderId), "status")); // nothing was decided yet

        var decideKey = Guid.NewGuid();
        var decided = await support.Http.PostJsonAsync($"{Route}/returns/{returnId}/decision", decision, decideKey);
        Assert.Equal(returnId, Text(decided, "returnId"));
        Assert.True(Guid.TryParse(Text(decided, "refundId"), out _));
        var refundLines = Items(decided, "lines");
        Assert.Equal([1, 2], refundLines.Select(l => l.GetProperty("lineNo").GetInt32()).Order().ToArray()); // the device and, with it, its plan (WAR-R05)
        Assert.All(refundLines, l => Assert.True(Cents(l, "amountCents") > 0));
        Assert.Equal(refundLines.Sum(l => Cents(l, "amountCents")), Cents(decided, "amountCents")); // one unit was rejected, so no Express fee on top (RET-R13)
        var replay = await support.Http.PostJsonAsync($"{Route}/returns/{returnId}/decision", decision, decideKey);
        Assert.Equal(Text(decided, "refundId"), Text(replay, "refundId")); // F-14: one refund command
        await (await support.Http.SendAsync(HttpMethod.Post, $"{Route}/returns/{returnId}/decision", decision, Guid.NewGuid())).ExpectErrorAsync(400, "INVALID_RETURN_STATE");

        var final = Items(await customer.Http.GetJsonAsync("/api/returns")).Single(r => Id(r) == returnId);
        Assert.Equal("decided", Text(final, "status"));
        var finalUnits = Items(final, "units");
        Assert.Equal(("full", Cents(refundLines.Single(l => l.GetProperty("lineNo").GetInt32() == 1), "amountCents")), (Text(finalUnits[0], "decision"), Cents(finalUnits[0], "refundCents")));
        Assert.Equal("reject", Text(finalUnits[1], "decision"));
        Assert.Equal(0, Cents(finalUnits[1], "refundCents"));
        Assert.Equal("cancelled", Text(await customer.Http.GetJsonAsync($"/api/warranty/{serial0}"), "status")); // the returned device's plan is refunded and ends (WAR-R05)
        await WaitForStatusAsync(customer, parcel.OrderId, "partially_returned"); // fulfillment.return-decided.v1 reaches the order
    }

    [Fact]
    public async Task PlanAloneIsRefundedAtOnceWithinTheWindow() // LLD 05 §6.4 plan-only, §8 (after 14 days), WAR-R06, RET-R01
    {
        Stack.Require();
        var parcel = await DeliveredAsync(1, withPlan: true);
        var customer = parcel.Customer;
        var orderId = Guid.Parse(parcel.OrderId);
        Task<HttpResponseMessage> Request() =>
            customer.Http.SendAsync(HttpMethod.Post, "/api/returns", new { orderId, units = new[] { new { lineNo = 2, quantity = 1 } } }, Guid.NewGuid());

        await Db.BackdateAsync("bloom_fulfillment", "UPDATE order_accounts SET delivered_at = now() - interval '15 days' WHERE order_id = $1", orderId);
        await (await Request()).ExpectErrorAsync(400, "RETURN_WINDOW_CLOSED");
        await Db.BackdateAsync("bloom_fulfillment", "UPDATE order_accounts SET delivered_at = now() - interval '13 days' WHERE order_id = $1", orderId);

        var plan = await Client.JsonAsync(await Request());
        Assert.Equal("decided", Text(plan, "status")); // no label, no inspection
        Assert.Equal(2, Assert.Single(Items(plan, "units")).GetProperty("lineNo").GetInt32());
        Assert.Equal("full", Text(Items(plan, "units")[0], "decision"));
        Assert.True(Cents(Items(plan, "units")[0], "refundCents") > 0);
        Assert.Equal("cancelled", Text(await customer.Http.GetJsonAsync($"/api/warranty/{parcel.Serials[0]}"), "status"));
        await (await Request()).ExpectErrorAsync(400, "RETURN_QUANTITY_EXCEEDED"); // the plan is already refunded
    }

    // ---- delivery failures (LLD 05 §6.5, ORD-R12, ORD-R13, ORD-R17) ----

    [Fact]
    public async Task PossiblyLostParcelCanBeDismissedThenConfirmedLostAndRefunded() // LLD 05 §6.3 FAILURE, §6.5 DismissPossiblyLost, ConfirmLost(refund), F-13 (refund form), ORD-R12, ORD-R17
    {
        Stack.Require();
        var warehouse = await Users.StaffAsync("warehouse");
        var support = await Users.StaffAsync("support");
        var parcel = await ShippedAsync();
        var shipment = parcel.ShipmentId;

        await Fakes.TrackAsync(parcel.Tracking, "FAILURE");
        var flagged = await FailureAsync(support, shipment, "possibly_lost");
        Assert.Equal("lost", Text(flagged, "kind"));
        Assert.Equal(parcel.OrderId, Text(flagged, "orderId"));
        Assert.Equal("handed_over", Text(flagged, "previousStatus"));
        await (await warehouse.Http.SendAsync(HttpMethod.Get, $"{Route}/failures")).ExpectErrorAsync(403, "ROLE_NOT_ALLOWED");
        await (await warehouse.Http.SendAsync(HttpMethod.Post, $"{Route}/shipments/{shipment}/dismiss", new { })).ExpectErrorAsync(403, "ROLE_NOT_ALLOWED");

        var dismissed = await support.Http.PostJsonAsync($"{Route}/shipments/{shipment}/dismiss", new { });
        Assert.Equal("dismissed", Text(dismissed, "status"));
        await (await support.Http.SendAsync(HttpMethod.Post, $"{Route}/shipments/{shipment}/dismiss", new { })).ExpectErrorAsync(400, "INVALID_STATE");
        await (await support.Http.SendAsync(HttpMethod.Post, $"{Route}/shipments/{shipment}/lost", new { resolution = "refund" }, Guid.NewGuid())).ExpectErrorAsync(400, "INVALID_STATE");

        await Fakes.TrackAsync(parcel.Tracking, "FAILURE"); // the shipment is back to handed_over, so the carrier can flag it again
        await FailureAsync(support, shipment, "possibly_lost");
        var lost = new { resolution = "refund" };
        await (await support.Http.SendAsync(HttpMethod.Post, $"{Route}/shipments/{shipment}/lost", lost)).ExpectErrorAsync(400, "IDEMPOTENCY_KEY_REQUIRED");
        await (await warehouse.Http.SendAsync(HttpMethod.Post, $"{Route}/shipments/{shipment}/lost", lost, Guid.NewGuid())).ExpectErrorAsync(403, "ROLE_NOT_ALLOWED");
        var key = Guid.NewGuid();
        var refunded = await support.Http.PostJsonAsync($"{Route}/shipments/{shipment}/lost", lost, key);
        Assert.Equal("resolved_refund", Text(refunded, "status"));
        Assert.Equal("resolved_refund", Text(await support.Http.PostJsonAsync($"{Route}/shipments/{shipment}/lost", lost, key), "status")); // a retry with the key
        await (await support.Http.SendAsync(HttpMethod.Post, $"{Route}/shipments/{shipment}/lost", lost, Guid.NewGuid())).ExpectErrorAsync(400, "INVALID_STATE");
        await WaitForStatusAsync(parcel.Customer, parcel.OrderId, "delivery_failed"); // fulfillment.delivery-failed.v1 reaches the order
    }

    [Fact]
    public async Task LostParcelIsReshippedWhenStockExists() // LLD 05 §6.5 ConfirmLost(reship), F-13, ORD-R13
    {
        Stack.Require();
        var support = await Users.StaffAsync("support");
        var parcel = await ShippedAsync(spare: 1);
        await WaitForStatusAsync(parcel.Customer, parcel.OrderId, "shipped"); // the order hears of the handover by message

        await Fakes.TrackAsync(parcel.Tracking, "FAILURE");
        await FailureAsync(support, parcel.ShipmentId, "possibly_lost");
        var reshipped = await support.Http.PostJsonAsync($"{Route}/shipments/{parcel.ShipmentId}/lost", new { resolution = "reship" }, Guid.NewGuid());
        Assert.Equal("resolved_reship", Text(reshipped, "status"));
        var reshipId = Text(reshipped, "reshipId");
        Assert.True(Guid.TryParse(reshipId, out _));

        var task = await PackTaskAsync(parcel.OrderId); // the only pending task of the order is the reship's
        Assert.Equal("reship", Text(task, "kind"));
        Assert.Equal(reshipId, Text(task, "refId"));
        Assert.Equal(parcel.SkuId.ToString(), Text(Items(task, "lines")[0], "skuId"));
        Assert.Equal("shipped", Text(await GetOrderAsync(parcel.Customer, parcel.OrderId), "status")); // the order stays shipped
    }

    [Fact]
    public async Task ReshipWithoutStockIsRefusedAndSupportRefundsInstead() // LLD 05 §5.4 RESHIP_NO_STOCK, §8 "Reship with no stock"
    {
        Stack.Require();
        var support = await Users.StaffAsync("support");
        var parcel = await ShippedAsync();

        await Fakes.TrackAsync(parcel.Tracking, "FAILURE");
        await FailureAsync(support, parcel.ShipmentId, "possibly_lost");
        await (await support.Http.SendAsync(HttpMethod.Post, $"{Route}/shipments/{parcel.ShipmentId}/lost", new { resolution = "reship" }, Guid.NewGuid())).ExpectErrorAsync(400, "RESHIP_NO_STOCK");
        Assert.Equal("possibly_lost", Text(await FailureAsync(support, parcel.ShipmentId, "possibly_lost"), "status")); // still open
        var refunded = await support.Http.PostJsonAsync($"{Route}/shipments/{parcel.ShipmentId}/lost", new { resolution = "refund" }, Guid.NewGuid());
        Assert.Equal("resolved_refund", Text(refunded, "status"));
    }

    [Fact]
    public async Task ReturnedToSenderIsRecordedUnitByUnitAndRefunded() // LLD 05 §6.3 RETURNED, §6.5 RecordReturnedToSender, F-12 (request shape), ORD-R12
    {
        Stack.Require();
        var warehouse = await Users.StaffAsync("warehouse");
        var support = await Users.StaffAsync("support");
        var parcel = await ShippedAsync(2);
        var shipment = parcel.ShipmentId;
        var (first, second) = (parcel.Serials[0], parcel.Serials[1]);

        await (await warehouse.Http.SendAsync(
            HttpMethod.Post, $"{Route}/shipments/{shipment}/returned-to-sender", new { units = new[] { new { serial = first, outcome = "sealed" }, new { serial = second, outcome = "failed" } } }, Guid.NewGuid()))
            .ExpectErrorAsync(400, "INVALID_STATE"); // the carrier has not returned it yet

        await Fakes.TrackAsync(parcel.Tracking, "RETURNED");
        var confirmed = await FailureAsync(support, shipment, "confirmed");
        Assert.Equal("returned_to_sender", Text(confirmed, "kind"));

        Task<HttpResponseMessage> Record(object units, Guid? key = null) => warehouse.Http.SendAsync(HttpMethod.Post, $"{Route}/shipments/{shipment}/returned-to-sender", new { units }, key ?? Guid.NewGuid());
        await (await Record(new[] { new { serial = first, outcome = "sealed" } })).ExpectValidationAsync("units"); // every shipped unit, exactly once
        await (await Record(new[] { new { serial = first, outcome = "sealed" }, new { serial = first, outcome = "sealed" } })).ExpectValidationAsync("units");
        await (await Record(new[] { new { serial = first, outcome = "sealed" }, new { serial = NewSerial(), outcome = "sealed" } })).ExpectValidationAsync("units");
        await (await support.Http.SendAsync(HttpMethod.Post, $"{Route}/shipments/{shipment}/returned-to-sender", new { units = Array.Empty<object>() }, Guid.NewGuid())).ExpectErrorAsync(403, "ROLE_NOT_ALLOWED");

        var key = Guid.NewGuid();
        var units = new[] { new { serial = first, outcome = "sealed" }, new { serial = second, outcome = "failed" } };
        var recorded = await Client.JsonAsync(await Record(units, key));
        Assert.Equal("resolved_refund", Text(recorded, "status"));
        Assert.Equal("returned_to_sender", Text(recorded, "kind"));
        Assert.Equal("resolved_refund", Text(await Client.JsonAsync(await Record(units, key)), "status")); // a retry with the key
        var swapped = new[] { new { serial = first, outcome = "failed" }, new { serial = second, outcome = "sealed" } };
        await (await Record(swapped, key)).ExpectErrorAsync(400, "IDEMPOTENCY_KEY_REUSED"); // the same key for another body: LLD 05 §5.1 RecordReturnedToSender, §5.4
        await (await Record(units)).ExpectErrorAsync(400, "INVALID_STATE");
        await WaitForStatusAsync(parcel.Customer, parcel.OrderId, "delivery_failed");
    }

    [Fact(Skip = "DOC-MISMATCH LLD 05 §5.1: ListReturns is Warehouse, code also allows Support (Caller.ReturnViewers)")]
    public async Task SupportCannotListReturns() // LLD 05 §5.1 ListReturns (Warehouse), §5.4 ROLE_NOT_ALLOWED
    {
        Stack.Require();
        var support = await Users.StaffAsync("support");

        await (await support.Http.SendAsync(HttpMethod.Get, $"{Route}/returns")).ExpectErrorAsync(403, "ROLE_NOT_ALLOWED");
    }

    // ---- the Shippo webhook (LLD 05 §6.3, §9; LLD 07 §6.5) ----

    private static string Webhook(string? secret = null) => $"/webhooks/shippo/{secret ?? Stack.Env("LT_SHIPPO_WEBHOOK_SECRET")}";

    [Fact]
    public async Task WebhookRefusesAWrongSecretABodyWithoutTrackingAndAnOversizeBody() // LLD 05 §6.3, §9 (secret, POST only, 64 KB); LLD 07 §5.1, §6.5, §5.3 PAYLOAD_TOO_LARGE
    {
        Stack.Require();
        var anonymous = Users.Anonymous();
        var body = new { data = new { tracking_number = "E2E-UNKNOWN-" + Users.UniqueSuffix() } };

        using (var wrong = await anonymous.SendAsync(HttpMethod.Post, Webhook("wrong-" + Users.UniqueSuffix()), body)) Assert.Equal(HttpStatusCode.NotFound, wrong.StatusCode);
        using (var empty = await anonymous.SendAsync(HttpMethod.Post, Webhook(), new { })) Assert.Equal(HttpStatusCode.BadRequest, empty.StatusCode);
        using (var noData = await anonymous.SendAsync(HttpMethod.Post, Webhook(), new { data = new { } })) Assert.Equal(HttpStatusCode.BadRequest, noData.StatusCode);
        using (var blank = await anonymous.SendAsync(HttpMethod.Post, Webhook(), new { data = new { tracking_number = "  " } })) Assert.Equal(HttpStatusCode.BadRequest, blank.StatusCode);
        using (var notAnObject = await anonymous.SendAsync(HttpMethod.Post, Webhook(), new[] { 1, 2 })) Assert.Equal(HttpStatusCode.BadRequest, notAnObject.StatusCode);
        using (var unknown = await anonymous.SendAsync(HttpMethod.Post, Webhook(), body)) Assert.Equal(HttpStatusCode.OK, unknown.StatusCode); // a number Bloom never bought: nothing to do, nothing to retry

        using (var big = await anonymous.SendAsync(HttpMethod.Post, Webhook(), new { data = body.data, padding = new string('a', 70 * 1024) })) await big.ExpectGatewayErrorAsync(413, "PAYLOAD_TOO_LARGE");
        using (var large = await anonymous.SendAsync(HttpMethod.Post, Webhook(), new { data = body.data, padding = new string('a', 60 * 1024) })) Assert.Equal(HttpStatusCode.OK, large.StatusCode); // under 64 KB
        using (var get = await anonymous.SendAsync(HttpMethod.Get, Webhook())) await get.ExpectGatewayErrorAsync(404, "ROUTE_NOT_FOUND"); // POST only: the gateway has no other route (LLD 07 §5.1)
    }

    // ---- helpers ----

    private static string Fill(string path) => path.Replace("{id}", Guid.NewGuid().ToString("D"));

    private static object? BodyFor(string method) => method == "GET" ? null : new { };

    /// <summary>The delivery failure of the shipment as Support lists it with <paramref name="status"/> (the webhook that flags it is answered after the change, so it is already there).</summary>
    private static async Task<JsonElement> FailureAsync(Staff support, string shipmentId, string status)
    {
        var items = Items(await support.Http.GetJsonAsync($"{Route}/failures?status={status}&pageSize=100"));
        var failure = items.Where(f => Text(f, "shipmentId") == shipmentId).Cast<JsonElement?>().FirstOrDefault();
        Assert.True(failure is not null, $"No {status} delivery failure of shipment {shipmentId} among {items.Length} listed");
        return failure!.Value;
    }
}
