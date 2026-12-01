using System.Net;
using System.Text.Json;
using static Bloom.E2E.Tests.OrderFlow;

namespace Bloom.E2E.Tests.Api;

/// <summary>
/// Warehouse routes of inventory through the gateway (LLD 02 §5, §6.3, §6.8, §8, §11; LLD 07 §5.1; INV rules). Every test makes its own products, SKUs and serials with unique
/// values, so the suite can run twice on one stack. Goods receipts and adjustments are made by a warehouse member (and an admin where a test is about roles);
/// the calls are synchronous, so nothing here polls.
///
/// Not reachable black-box, so not tested here:
/// - The reasons of the order and fulfillment methods (<c>ReserveStock</c>, <c>CommitForReship</c>, packing serial operations: internal gRPC, no HTTP route) and their messages: <c>SOLD_OUT</c>,
///   <c>RESERVATION_CONFLICT</c>, <c>SERIAL_COUNT_EXCEEDED</c>, <c>NOT_COMMITTED</c>, <c>ORDER_RELEASED</c>, I-01 to I-06, I-08 (first-receipt catalog lock is proved by every first receipt here),
///   I-09 to I-14, I-16, I-17 and the strict-FIFO allocator: the order and fulfillment flow tests. The <c>reserved</c>, <c>committed</c> and <c>backordered</c> columns of the stock list are
///   therefore only checked at zero here.
/// - <c>SERIAL_ASSIGNED</c> (a serial assigned to an order needs the packing flow) and <c>SERIAL_NOT_AVAILABLE</c> for an <c>assigned</c> or <c>shipped</c> serial, same reason.
/// - <c>CATALOG_UNAVAILABLE</c> (needs catalog down) and <c>IDEMPOTENCY_IN_PROGRESS</c> (needs two racing requests with one key).
/// - I-18 (ledger rows cannot be updated: database permissions), the audit message <c>identity.staff-action-recorded.v1</c> and the metrics of LLD 02 §10.
/// </summary>
public sealed class InventoryApiTests
{
    private const string Inv = "/api/admin/inventory";

    // ---- (b) no token, (c) wrong kind of caller and the role narrowing of LLD 02 §5.1, per route ----

    /// <summary>Every warehouse route and the roles LLD 02 §5.1 lets call it (the gateway lets all four staff roles in: LLD 07 §5.1).</summary>
    private static readonly (string Method, string Path, string[] Roles)[] Routes =
    [
        ("POST", "/receipts", ["warehouse", "admin"]),
        ("POST", "/adjustments", ["warehouse", "admin"]),
        ("GET", "/stock", ["warehouse", "catalog_manager", "support", "admin"]),
        ("GET", "/ledger/{id}", ["warehouse", "admin"]),
        ("GET", "/serials/E2E{id}", ["warehouse", "support", "admin"]),
    ];

    public static IEnumerable<object[]> RouteRows => Routes.Select(r => new object[] { r.Method, Inv + r.Path });

    [Theory]
    [MemberData(nameof(RouteRows))]
    public async Task RoutesWithoutTokenAre401(string method, string path) // LLD 07 §5.1, §5.3
    {
        Stack.Require();
        using var response = await Users.Anonymous().SendAsync(new HttpMethod(method), Fill(path), BodyFor(method));
        await response.ExpectGatewayErrorAsync(401, "TOKEN_MISSING");
    }

    [Theory]
    [MemberData(nameof(RouteRows))]
    public async Task CustomerCannotUseWarehouseRoutes(string method, string path) // LLD 07 §5.1: staff only
    {
        Stack.Require();
        var customer = await Users.GoogleCustomerAsync();
        using var response = await customer.Http.SendAsync(new HttpMethod(method), Fill(path), BodyFor(method));
        await response.ExpectGatewayErrorAsync(403, "ROLE_NOT_ALLOWED");
    }

    [Theory]
    [InlineData("warehouse")]
    [InlineData("catalog_manager")]
    [InlineData("support")]
    public async Task EachRoleReachesOnlyItsMethods(string role) // LLD 02 §5.1 (per-method roles), §5.4 ROLE_NOT_ALLOWED
    {
        Stack.Require();
        var staff = await Users.StaffAsync(role);
        foreach (var (method, path, roles) in Routes)
        {
            using var response = await staff.Http.SendAsync(new HttpMethod(method), Fill(Inv + path), BodyFor(method));
            if (!roles.Contains(role)) await response.ExpectErrorAsync(403, "ROLE_NOT_ALLOWED");
            else Assert.NotEqual(HttpStatusCode.Forbidden, response.StatusCode); // past the role check: a bad body, an unknown serial or an empty page
        }
    }

    // ---- goods receipt (LLD 02 §6.3, INV-R02, INV-R07, IR-07) ----

    [Fact]
    public async Task ReceiptAddsStockAndWritesTheLedger() // LLD 02 §6.3, §5.1 RecordGoodsReceipt, ListStockLevels, GetLedger, INV-R02
    {
        Stack.Require();
        var admin = await Users.AdminAsync();
        var warehouse = await Users.StaffAsync("warehouse");
        var (productId, skuA) = await Shop.ProductAsync(admin, stock: 0, publish: false);
        var (_, skuB) = await Shop.ProductAsync(admin, stock: 0, publish: false);

        // Never received: no stock row, so the list does not show it.
        Assert.Empty(Items(await warehouse.Http.GetJsonAsync($"{Inv}/stock?skuIds={skuA}")));

        var first = await Client.JsonAsync(await warehouse.Http.SendAsync(
            HttpMethod.Post, $"{Inv}/receipts", new { note = "first", lines = new[] { new { skuId = skuA, quantity = 5 }, new { skuId = skuB, quantity = 2 } } }, Guid.NewGuid()));
        var receiptId = Text(first, "receiptId");
        Assert.True(Guid.TryParse(receiptId, out _));

        var level = await StockOfAsync(warehouse, skuA);
        Assert.Equal(skuA.ToString(), Text(level, "skuId"));
        Assert.Equal(productId.ToString(), Text(level, "productId"));
        Assert.False(level.TryGetProperty("serialized", out var serialized) && serialized.GetBoolean());
        Assert.Equal(5, N(level, "onHand"));
        Assert.Equal(5, N(level, "available"));
        foreach (var zero in new[] { "reserved", "committed", "returned", "damaged", "lost", "backordered" }) Assert.Equal(0, N(level, zero));
        Assert.NotEqual(default, DateTimeOffset.Parse(Text(level, "updatedAt")));
        Assert.Equal(2, N(await StockOfAsync(warehouse, skuB), "onHand")); // both lines of the receipt

        await ReceiptAsync(warehouse, skuA, 3).Ok();
        Assert.Equal(8, N(await StockOfAsync(warehouse, skuA), "onHand"));

        // Newest first; the first entry of the SKU carries the receipt that made it.
        var ledger = Items(await warehouse.Http.GetJsonAsync($"{Inv}/ledger/{skuA}"), "entries");
        Assert.Equal(2, ledger.Length);
        Assert.All(ledger, e => Assert.Equal("received", Text(e, "entryType")));
        Assert.Equal(3, N(ledger[0], "dOnHand"));
        Assert.Equal(5, N(ledger[1], "dOnHand"));
        Assert.Equal(receiptId, Text(ledger[1], "refId"));
        Assert.Equal("receipt", Text(ledger[1], "refType"));
        Assert.Equal(warehouse.Id.ToString(), Text(ledger[1], "actor"));
        Assert.Equal(skuA.ToString(), Text(ledger[1], "skuId"));
        Assert.True(DateTimeOffset.Parse(Text(ledger[0], "createdAt")) >= DateTimeOffset.Parse(Text(ledger[1], "createdAt")));
        Assert.False(string.IsNullOrEmpty(Id(ledger[0])));
    }

    [Fact]
    public async Task ReceiptReplaysWithTheSameKeyAndRefusesAnotherBody() // LLD 02 §5.1, §5.4 IDEMPOTENCY_KEY_*, 00-reliability §7.4, §8
    {
        Stack.Require();
        var admin = await Users.AdminAsync();
        var warehouse = await Users.StaffAsync("warehouse");
        var (_, sku) = await Shop.ProductAsync(admin, stock: 0, publish: false);
        var key = Guid.NewGuid();

        var first = await ReceiptAsync(warehouse, sku, 4, key: key).Ok();
        var replay = await ReceiptAsync(warehouse, sku, 4, key: key).Ok();
        Assert.Equal(Text(first, "receiptId"), Text(replay, "receiptId"));
        Assert.Equal(4, N(await StockOfAsync(warehouse, sku), "onHand")); // one effect
        Assert.Single(Items(await warehouse.Http.GetJsonAsync($"{Inv}/ledger/{sku}"), "entries"));

        await (await ReceiptAsync(warehouse, sku, 5, key: key)).ExpectErrorAsync(400, "IDEMPOTENCY_KEY_REUSED");
        Assert.Equal(4, N(await StockOfAsync(warehouse, sku), "onHand"));

        var body = new { note = "e2e", lines = new[] { new { skuId = sku, quantity = 1 } } };
        await (await warehouse.Http.SendAsync(HttpMethod.Post, $"{Inv}/receipts", body)).ExpectErrorAsync(400, "IDEMPOTENCY_KEY_REQUIRED");
        await (await warehouse.Http.SendAsync(HttpMethod.Post, $"{Inv}/receipts", body, headers: new Dictionary<string, string> { ["Idempotency-Key"] = "not-a-uuid" })).ExpectErrorAsync(400, "IDEMPOTENCY_KEY_INVALID");
        Assert.Equal(4, N(await StockOfAsync(warehouse, sku), "onHand"));
    }

    [Fact]
    public async Task ReceiptRefusesBadRequests() // LLD 02 §5.4 VALIDATION_FAILED, RECEIPT_INVALID, §6.3 steps (a) to (c), I-07, INV-R07
    {
        Stack.Require();
        var admin = await Users.AdminAsync();
        var warehouse = await Users.StaffAsync("warehouse");
        var (_, plain) = await Shop.ProductAsync(admin, stock: 0, publish: false);
        var (_, serializedSku) = await SerializedSkuAsync(admin);
        var serial = Serial();
        var known = Serial();
        await ReceiptAsync(warehouse, serializedSku, 1, [known], [Imei()]).Ok(); // makes the SKU's serialized flag known and a serial to repeat

        await (await warehouse.Http.SendAsync(HttpMethod.Post, $"{Inv}/receipts", new { note = "e2e", lines = Array.Empty<object>() }, Guid.NewGuid())).ExpectValidationAsync("lines");
        await (await ReceiptAsync(warehouse, plain, 1, note: new string('n', 501))).ExpectValidationAsync("note");

        Assert.Contains("lines[0].quantity", await InvalidFieldsAsync(await ReceiptAsync(warehouse, plain, 0)));
        Assert.Contains("lines[0].quantity", await InvalidFieldsAsync(await ReceiptAsync(warehouse, plain, -3)));
        Assert.Contains("lines[0].sku_id", await InvalidFieldsAsync(await warehouse.Http.SendAsync(HttpMethod.Post, $"{Inv}/receipts", new { note = "e2e", lines = new[] { new { skuId = "nope", quantity = 1 } } }, Guid.NewGuid())));
        Assert.Contains("lines[0].sku_id", await InvalidFieldsAsync(await ReceiptAsync(warehouse, Guid.NewGuid(), 1))); // catalog does not know it
        Assert.Contains("lines[1].sku_id", await InvalidFieldsAsync(await warehouse.Http.SendAsync(
            HttpMethod.Post, $"{Inv}/receipts", new { note = "e2e", lines = new[] { new { skuId = plain, quantity = 1 }, new { skuId = plain, quantity = 2 } } }, Guid.NewGuid()))); // two lines, one SKU
        Assert.Contains("lines[0].serials", await InvalidFieldsAsync(await ReceiptAsync(warehouse, plain, 1, [Serial()]))); // not a serialized SKU
        Assert.Contains("lines[0].imeis", await InvalidFieldsAsync(await ReceiptAsync(warehouse, plain, 1, imeis: [Imei()]))); // IMEIs on a non-serialized line
        Assert.Contains("lines[0].serials", await InvalidFieldsAsync(await ReceiptAsync(warehouse, serializedSku, 2, [serial]))); // serialized: one serial per unit
        Assert.Contains("lines[0].serials[0]", await InvalidFieldsAsync(await ReceiptAsync(warehouse, serializedSku, 1, ["bad serial!"])));
        Assert.Contains("lines[0].serials[1]", await InvalidFieldsAsync(await ReceiptAsync(warehouse, serializedSku, 2, [serial, serial]))); // repeated in the request
        Assert.Contains("lines[0].serials[0]", await InvalidFieldsAsync(await ReceiptAsync(warehouse, serializedSku, 1, [known]))); // already received
        Assert.Contains("lines[0].imeis[0]", await InvalidFieldsAsync(await ReceiptAsync(warehouse, serializedSku, 1, [serial], ["123456789012345"]))); // bad check digit
        Assert.Contains("lines[0].imeis", await InvalidFieldsAsync(await ReceiptAsync(warehouse, serializedSku, 2, [serial, Serial()], [Imei()]))); // one per serial, or none

        // I-07: one bad line rejects the whole receipt, and nothing was written.
        var rejected = await InvalidFieldsAsync(await warehouse.Http.SendAsync(
            HttpMethod.Post, $"{Inv}/receipts", new { note = "e2e", lines = new[] { new { skuId = plain, quantity = 4 }, new { skuId = serializedSku, quantity = 1 } } }, Guid.NewGuid()));
        Assert.Contains("lines[1].serials", rejected);
        Assert.Empty(Items(await warehouse.Http.GetJsonAsync($"{Inv}/stock?skuIds={plain}")));
        Assert.Empty(Items(await warehouse.Http.GetJsonAsync($"{Inv}/ledger/{plain}"), "entries"));
    }

    [Fact]
    public async Task SerializedReceiptStoresEachUnitAndGetSerialFindsIt() // LLD 02 §5.1 GetSerial, §6.3, §9 (serial 1-32 of A-Z0-9, trimmed and upper-cased), INV-R07
    {
        Stack.Require();
        var admin = await Users.AdminAsync();
        var warehouse = await Users.StaffAsync("warehouse");
        var (_, sku) = await SerializedSkuAsync(admin);
        var (first, second) = (Serial(), Serial());
        var imei = Imei();

        var receipt = await ReceiptAsync(warehouse, sku, 2, [first.ToLowerInvariant(), " " + second + " "], [imei, Imei()]).Ok();
        var level = await StockOfAsync(warehouse, sku);
        Assert.True(level.GetProperty("serialized").GetBoolean());
        Assert.Equal(2, N(level, "onHand"));

        var unit = await warehouse.Http.GetJsonAsync($"{Inv}/serials/{first.ToLowerInvariant()}"); // the lookup is normalized too
        Assert.Equal(first, Text(unit, "serial"));
        Assert.Equal(imei, Text(unit, "imei"));
        Assert.Equal(sku.ToString(), Text(unit, "skuId"));
        Assert.Equal("in_stock", Text(unit, "status"));
        Assert.Equal(Text(receipt, "receiptId"), Text(unit, "receiptId"));
        Assert.Equal("", Text(unit, "refId")); // an unassigned unit has no ref
        Assert.NotEqual(default, DateTimeOffset.Parse(Text(unit, "updatedAt")));
        Assert.Equal(second, Text(await warehouse.Http.GetJsonAsync($"{Inv}/serials/{second}"), "serial"));

        await (await warehouse.Http.SendAsync(HttpMethod.Get, $"{Inv}/serials/{Serial()}")).ExpectErrorAsync(404, "NOT_FOUND");
        await (await warehouse.Http.SendAsync(HttpMethod.Get, $"{Inv}/serials/{Uri.EscapeDataString("bad serial!")}")).ExpectValidationAsync("serial");
        await (await warehouse.Http.SendAsync(HttpMethod.Get, $"{Inv}/serials/{new string('A', 33)}")).ExpectValidationAsync("serial");
    }

    // ---- adjustments (LLD 02 §6.8, INV-R12, IR-06) ----

    [Fact]
    public async Task AdjustmentMovesStockAndWritesTheLedger() // LLD 02 §6.8, §5.1 AdjustStock, INV-R12
    {
        Stack.Require();
        var admin = await Users.AdminAsync();
        var warehouse = await Users.StaffAsync("warehouse");
        var (_, sku) = await Shop.ProductAsync(admin, stock: 10, publish: false);

        var damaged = await AdjustAsync(warehouse, sku, -3, "damaged_in_warehouse").Ok();
        var level = await StockOfAsync(warehouse, sku);
        Assert.Equal(7, N(level, "onHand"));
        Assert.Equal(3, N(level, "damaged"));
        Assert.Equal(7, N(level, "available"));

        var lost = await AdjustAsync(admin, sku, -2, "lost_in_warehouse").Ok(); // admin may adjust too
        Assert.Equal(5, N(await StockOfAsync(warehouse, sku), "onHand"));
        Assert.Equal(2, N(await StockOfAsync(warehouse, sku), "lost"));

        await AdjustAsync(warehouse, sku, -1, "count_correction").Ok();
        await AdjustAsync(warehouse, sku, -1, "other").Ok();
        await AdjustAsync(warehouse, sku, 4, "found").Ok();
        await AdjustAsync(warehouse, sku, 1, "count_correction").Ok();
        await AdjustAsync(warehouse, sku, 1, "other").Ok();
        level = await StockOfAsync(warehouse, sku);
        Assert.Equal(9, N(level, "onHand")); // 10 - 3 - 2 - 1 - 1 + 4 + 1 + 1
        Assert.Equal(3, N(level, "damaged")); // found and corrections do not touch the damaged and lost counters
        Assert.Equal(2, N(level, "lost"));

        var entries = Items(await warehouse.Http.GetJsonAsync($"{Inv}/ledger/{sku}?pageSize=100"), "entries");
        var asAdjusted = entries.Where(e => Text(e, "entryType") == "adjusted").ToArray();
        Assert.Equal(7, asAdjusted.Length);
        var damagedEntry = asAdjusted.Single(e => Text(e, "refId") == Text(damaged, "adjustmentId"));
        Assert.Equal(-3, N(damagedEntry, "dOnHand"));
        Assert.Equal(3, N(damagedEntry, "dDamaged"));
        Assert.Equal("adjustment", Text(damagedEntry, "refType"));
        Assert.Equal(warehouse.Id.ToString(), Text(damagedEntry, "actor"));
        var lostEntry = asAdjusted.Single(e => Text(e, "refId") == Text(lost, "adjustmentId"));
        Assert.Equal(2, N(lostEntry, "dLost"));
        Assert.Equal(admin.Id.ToString(), Text(lostEntry, "actor"));
    }

    [Fact]
    public async Task AdjustmentReplaysWithTheSameKeyAndRefusesAnotherBody() // LLD 02 §5.1, §5.4 IDEMPOTENCY_KEY_*, 00-reliability §7.4
    {
        Stack.Require();
        var admin = await Users.AdminAsync();
        var warehouse = await Users.StaffAsync("warehouse");
        var (_, sku) = await Shop.ProductAsync(admin, stock: 10, publish: false);
        var key = Guid.NewGuid();

        var first = await AdjustAsync(warehouse, sku, -2, "lost_in_warehouse", key: key).Ok();
        var replay = await AdjustAsync(warehouse, sku, -2, "lost_in_warehouse", key: key).Ok();
        Assert.Equal(Text(first, "adjustmentId"), Text(replay, "adjustmentId"));
        var level = await StockOfAsync(warehouse, sku);
        Assert.Equal(8, N(level, "onHand")); // one effect
        Assert.Equal(2, N(level, "lost"));
        Assert.Single(Items(await warehouse.Http.GetJsonAsync($"{Inv}/ledger/{sku}"), "entries"), e => Text(e, "entryType") == "adjusted");

        await (await AdjustAsync(warehouse, sku, -3, "lost_in_warehouse", key: key)).ExpectErrorAsync(400, "IDEMPOTENCY_KEY_REUSED");
        Assert.Equal(8, N(await StockOfAsync(warehouse, sku), "onHand"));

        var body = new { skuId = sku, delta = -1, reasonCode = "other", note = "e2e" };
        await (await warehouse.Http.SendAsync(HttpMethod.Post, $"{Inv}/adjustments", body)).ExpectErrorAsync(400, "IDEMPOTENCY_KEY_REQUIRED");
        await (await warehouse.Http.SendAsync(HttpMethod.Post, $"{Inv}/adjustments", body, headers: new Dictionary<string, string> { ["Idempotency-Key"] = "not-a-uuid" })).ExpectErrorAsync(400, "IDEMPOTENCY_KEY_INVALID");
        Assert.Equal(8, N(await StockOfAsync(warehouse, sku), "onHand"));
    }

    [Fact]
    public async Task AdjustmentRefusesBadRequests() // LLD 02 §5.4 VALIDATION_FAILED, ADJUSTMENT_EXCEEDS_AVAILABLE, SKU_NOT_STOCKED, §9 (note 1-500), I-15, IR-06
    {
        Stack.Require();
        var admin = await Users.AdminAsync();
        var warehouse = await Users.StaffAsync("warehouse");
        var (_, sku) = await Shop.ProductAsync(admin, stock: 3, publish: false);
        var (_, neverReceived) = await Shop.ProductAsync(admin, stock: 0, publish: false);

        await (await AdjustAsync(warehouse, Guid.Empty, -1, "other", skuText: "nope")).ExpectValidationAsync("sku_id");
        await (await AdjustAsync(warehouse, sku, 0, "other")).ExpectValidationAsync("delta");
        await (await AdjustAsync(warehouse, sku, int.MinValue, "other")).ExpectValidationAsync("delta");
        await (await AdjustAsync(warehouse, sku, -1, "found")).ExpectValidationAsync("reason_code"); // an increase code on a decrease
        await (await AdjustAsync(warehouse, sku, 1, "damaged_in_warehouse")).ExpectValidationAsync("reason_code");
        await (await AdjustAsync(warehouse, sku, 1, "bogus")).ExpectValidationAsync("reason_code");
        await (await AdjustAsync(warehouse, sku, -1, "other", note: "  ")).ExpectValidationAsync("note");
        await (await AdjustAsync(warehouse, sku, -1, "other", note: new string('n', 501))).ExpectValidationAsync("note");
        await (await AdjustAsync(warehouse, sku, -1, "other", serial: "BADSERIAL!")).ExpectValidationAsync("serial");
        await (await AdjustAsync(warehouse, sku, -1, "other", serial: Serial())).ExpectValidationAsync("serial"); // the SKU is not serialized
        await (await AdjustAsync(warehouse, sku, 1, "found", newSerials: [Serial()])).ExpectValidationAsync("new_serials");
        await (await AdjustAsync(warehouse, sku, 1, "found", newSerials: [Serial(), Serial()])).ExpectValidationAsync("new_serials");

        await (await AdjustAsync(warehouse, sku, -4, "other")).ExpectErrorAsync(400, "ADJUSTMENT_EXCEEDS_AVAILABLE"); // I-15: 3 available
        await (await AdjustAsync(warehouse, neverReceived, -1, "other")).ExpectErrorAsync(400, "SKU_NOT_STOCKED");
        await (await AdjustAsync(warehouse, neverReceived, 1, "found")).ExpectErrorAsync(400, "SKU_NOT_STOCKED");
        await (await AdjustAsync(warehouse, Guid.NewGuid(), 1, "found")).ExpectErrorAsync(400, "SKU_NOT_STOCKED");
        var level = await StockOfAsync(warehouse, sku);
        Assert.Equal(3, N(level, "onHand"));
        Assert.Single(Items(await warehouse.Http.GetJsonAsync($"{Inv}/ledger/{sku}"), "entries")); // the refusals wrote nothing
    }

    [Fact]
    public async Task SerializedAdjustmentsMoveOneNamedUnit() // LLD 02 §6.8 (serialized: one unit per call), §5.4 SERIAL_NOT_AVAILABLE, VALIDATION_FAILED
    {
        Stack.Require();
        var admin = await Users.AdminAsync();
        var warehouse = await Users.StaffAsync("warehouse");
        var (_, sku) = await SerializedSkuAsync(admin);
        var (damaged, lost, spare) = (Serial(), Serial(), Serial());
        await ReceiptAsync(warehouse, sku, 3, [damaged, lost, spare]).Ok();

        // Shapes that are refused.
        await (await AdjustAsync(warehouse, sku, -1, "damaged_in_warehouse")).ExpectValidationAsync("serial"); // name the serial
        await (await AdjustAsync(warehouse, sku, -2, "damaged_in_warehouse", serial: damaged)).ExpectValidationAsync("delta"); // one unit per call
        await (await AdjustAsync(warehouse, sku, -1, "count_correction", serial: damaged)).ExpectValidationAsync("reason_code"); // only damaged or lost for a unit
        await (await AdjustAsync(warehouse, sku, -1, "other", serial: damaged)).ExpectValidationAsync("reason_code");
        await (await AdjustAsync(warehouse, sku, 1, "found")).ExpectValidationAsync("serial"); // a lost serial or a new serial
        await (await AdjustAsync(warehouse, sku, 1, "found", serial: lost, newSerials: [Serial()])).ExpectValidationAsync("new_serials"); // not both
        await (await AdjustAsync(warehouse, sku, 1, "found", newSerials: [Serial()], newImeis: ["123456789012345"])).ExpectValidationAsync("new_imeis");
        await (await AdjustAsync(warehouse, sku, 1, "found", newSerials: [damaged])).ExpectValidationAsync("new_serials"); // it exists
        await (await AdjustAsync(warehouse, sku, -1, "damaged_in_warehouse", serial: Serial())).ExpectErrorAsync(400, "SERIAL_NOT_AVAILABLE"); // unknown serial
        await (await AdjustAsync(warehouse, sku, 1, "found", serial: spare)).ExpectErrorAsync(400, "SERIAL_NOT_AVAILABLE"); // in stock, not lost
        Assert.Equal(3, N(await StockOfAsync(warehouse, sku), "onHand"));

        // A damaged unit and a lost unit leave the sellable stock.
        await AdjustAsync(warehouse, sku, -1, "damaged_in_warehouse", serial: damaged).Ok();
        await AdjustAsync(warehouse, sku, -1, "lost_in_warehouse", serial: lost).Ok();
        var level = await StockOfAsync(warehouse, sku);
        Assert.Equal(1, N(level, "onHand"));
        Assert.Equal(1, N(level, "damaged"));
        Assert.Equal(1, N(level, "lost"));
        Assert.Equal("damaged", Text(await warehouse.Http.GetJsonAsync($"{Inv}/serials/{damaged}"), "status"));
        Assert.Equal("lost", Text(await warehouse.Http.GetJsonAsync($"{Inv}/serials/{lost}"), "status"));
        await (await AdjustAsync(warehouse, sku, -1, "damaged_in_warehouse", serial: damaged)).ExpectErrorAsync(400, "SERIAL_NOT_AVAILABLE"); // no longer in stock

        // A found unit comes back: the lost serial returns to stock.
        await AdjustAsync(warehouse, sku, 1, "found", serial: lost).Ok();
        Assert.Equal("in_stock", Text(await warehouse.Http.GetJsonAsync($"{Inv}/serials/{lost}"), "status"));
        level = await StockOfAsync(warehouse, sku);
        Assert.Equal(2, N(level, "onHand"));
        Assert.Equal(0, N(level, "lost"));

        // A found unit that was never received comes in with its serial and IMEI; the adjustment is its receipt.
        var (fresh, imei) = (Serial(), Imei());
        var adjustment = await AdjustAsync(warehouse, sku, 1, "found", newSerials: [fresh], newImeis: [imei]).Ok();
        var unit = await warehouse.Http.GetJsonAsync($"{Inv}/serials/{fresh}");
        Assert.Equal("in_stock", Text(unit, "status"));
        Assert.Equal(imei, Text(unit, "imei"));
        Assert.Equal(Text(adjustment, "adjustmentId"), Text(unit, "receiptId"));
        Assert.Equal(3, N(await StockOfAsync(warehouse, sku), "onHand"));
    }

    // ---- stock list and ledger reads (LLD 02 §5.1) ----

    [Fact]
    public async Task StockListFiltersAndPages() // LLD 02 §5.1 ListStockLevels (filters ANDed, paged by sku_id, 1-100), INV-R04
    {
        Stack.Require();
        var admin = await Users.AdminAsync();
        var (productA, a) = await Shop.ProductAsync(admin, stock: 2, publish: false);
        var (_, b) = await Shop.ProductAsync(admin, stock: 5, publish: false);
        var (_, c) = await Shop.ProductAsync(admin, stock: 1, publish: false);
        await AdjustAsync(admin, a, -2, "other").Ok(); // a: available 0
        var ids = new[] { a, b, c };
        var all = string.Join("&", ids.Select(i => $"skuIds={i}"));

        var page = Items(await admin.Http.GetJsonAsync($"{Inv}/stock?{all}"));
        Assert.Equal(ids.Select(i => i.ToString()).Order(StringComparer.Ordinal), page.Select(i => Text(i, "skuId")));

        var firstPage = await admin.Http.GetJsonAsync($"{Inv}/stock?{all}&pageSize=2");
        var first = Items(firstPage);
        var token = Text(firstPage, "nextPageToken");
        var second = Items(await admin.Http.GetJsonAsync($"{Inv}/stock?{all}&pageSize=2&pageToken={Uri.EscapeDataString(token)}"));
        Assert.Equal(2, first.Length);
        Assert.Single(second);
        Assert.Equal(page.Select(i => Text(i, "skuId")), first.Concat(second).Select(i => Text(i, "skuId")));

        var soldOut = Items(await admin.Http.GetJsonAsync($"{Inv}/stock?{all}&availableAtMost=0")); // 0 = sold out
        Assert.Equal(a.ToString(), Text(Assert.Single(soldOut), "skuId"));
        Assert.Equal(2, Items(await admin.Http.GetJsonAsync($"{Inv}/stock?{all}&availableAtMost=1")).Length); // a and c
        Assert.Equal(a.ToString(), Text(Assert.Single(Items(await admin.Http.GetJsonAsync($"{Inv}/stock?productId={productA}"))), "skuId"));
        Assert.Empty(Items(await admin.Http.GetJsonAsync($"{Inv}/stock?productId={productA}&skuIds={b}"))); // ANDed
        Assert.Empty(Items(await admin.Http.GetJsonAsync($"{Inv}/stock?{all}&hasBackorders=true"))); // no pre-order here
        Assert.Equal(3, Items(await admin.Http.GetJsonAsync($"{Inv}/stock?{all}&hasBackorders=false")).Length);
    }

    [Fact]
    public async Task StockListRefusesBadInput() // LLD 02 §5.4 VALIDATION_FAILED (page_size out of range)
    {
        Stack.Require();
        var admin = await Users.AdminAsync();
        await (await admin.Http.SendAsync(HttpMethod.Get, $"{Inv}/stock?pageSize=101")).ExpectValidationAsync("page_size");
        await (await admin.Http.SendAsync(HttpMethod.Get, $"{Inv}/stock?pageSize=-1")).ExpectValidationAsync("page_size");
        await (await admin.Http.SendAsync(HttpMethod.Get, $"{Inv}/stock?pageToken=!!!")).ExpectValidationAsync("page_token");
        await (await admin.Http.SendAsync(HttpMethod.Get, $"{Inv}/stock?availableAtMost=-1")).ExpectValidationAsync("available_at_most");
        await (await admin.Http.SendAsync(HttpMethod.Get, $"{Inv}/stock?productId=nope")).ExpectValidationAsync("product_id");
        await (await admin.Http.SendAsync(HttpMethod.Get, $"{Inv}/stock?skuIds=nope")).ExpectValidationAsync("sku_ids");
    }

    [Fact]
    public async Task LedgerPagesFiltersByTimeAndRefusesBadInput() // LLD 02 §5.1 GetLedger (from inclusive, to exclusive, unknown SKU is an empty page), INV-R12
    {
        Stack.Require();
        var admin = await Users.AdminAsync();
        var (_, sku) = await Shop.ProductAsync(admin, stock: 6, publish: false);
        await AdjustAsync(admin, sku, -1, "other").Ok();
        await AdjustAsync(admin, sku, -1, "other").Ok();

        var all = Items(await admin.Http.GetJsonAsync($"{Inv}/ledger/{sku}"), "entries");
        Assert.Equal(3, all.Length);
        Assert.Equal(new[] { "adjusted", "adjusted", "received" }, all.Select(e => Text(e, "entryType")));
        var seen = new List<string>();
        var token = "";
        do // one entry per page, newest first, until the last page has no token
        {
            var body = await admin.Http.GetJsonAsync($"{Inv}/ledger/{sku}?pageSize=1&pageToken={Uri.EscapeDataString(token)}");
            seen.Add(Id(Assert.Single(Items(body, "entries"))));
            token = Text(body, "nextPageToken");
        } while (token != "" && seen.Count < 10);
        Assert.Equal(all.Select(Id), seen);

        var received = DateTimeOffset.Parse(Text(all[2], "createdAt"));
        var adjusted = DateTimeOffset.Parse(Text(all[1], "createdAt"));
        string At(DateTimeOffset t) => Uri.EscapeDataString(t.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.ffffff'Z'"));
        Assert.Equal(3, Items(await admin.Http.GetJsonAsync($"{Inv}/ledger/{sku}?from={At(received)}"), "entries").Length); // from is inclusive
        Assert.Single(Items(await admin.Http.GetJsonAsync($"{Inv}/ledger/{sku}?to={At(adjusted)}"), "entries")); // to is exclusive: only the receipt is before the first adjustment
        Assert.Empty(Items(await admin.Http.GetJsonAsync($"{Inv}/ledger/{sku}?to={At(received.AddDays(-1))}"), "entries"));
        Assert.Empty(Items(await admin.Http.GetJsonAsync($"{Inv}/ledger/{Guid.NewGuid()}"), "entries")); // unknown SKU

        await (await admin.Http.SendAsync(HttpMethod.Get, $"{Inv}/ledger/nope")).ExpectValidationAsync("sku_id");
        await (await admin.Http.SendAsync(HttpMethod.Get, $"{Inv}/ledger/{sku}?pageSize=101")).ExpectValidationAsync("page_size");
        await (await admin.Http.SendAsync(HttpMethod.Get, $"{Inv}/ledger/{sku}?pageToken=!!!")).ExpectValidationAsync("page_token");
    }

    // ---- helpers ----

    private static string Fill(string path)
    {
        var parts = path.Split("{id}");
        return parts[0] + string.Concat(parts.Skip(1).Select(p => Guid.NewGuid().ToString("N")[..8].ToUpperInvariant() + p));
    }

    private static object? BodyFor(string method) => method is "POST" or "PUT" ? new { } : null;

    /// <summary>A number the transcoder leaves out when it is zero.</summary>
    private static long N(JsonElement e, string name) => Cents(e, name);

    /// <summary>A serial no other run has used: 1 to 32 characters of A-Z and 0-9 (LLD 02 §9).</summary>
    private static string Serial() => "E2E" + Guid.NewGuid().ToString("N")[..16].ToUpperInvariant();

    /// <summary>A random 15-digit IMEI with a valid Luhn check digit (LLD 02 §9).</summary>
    private static string Imei()
    {
        var digits = Enumerable.Range(0, 14).Select(_ => Random.Shared.Next(10)).ToArray();
        var sum = digits.Reverse().Select((d, i) => i % 2 == 0 ? d * 2 : d).Sum(d => d / 10 + d % 10);
        return string.Concat(digits) + (10 - sum % 10) % 10;
    }

    private static async Task<JsonElement> StockOfAsync(Staff staff, Guid skuId) => Assert.Single(Items(await staff.Http.GetJsonAsync($"{Inv}/stock?skuIds={skuId}")));

    private static Task<HttpResponseMessage> ReceiptAsync(Staff staff, Guid skuId, int quantity, string[]? serials = null, string[]? imeis = null, Guid? key = null, string note = "e2e") =>
        staff.Http.SendAsync(HttpMethod.Post, $"{Inv}/receipts", new { note, lines = new[] { new { skuId, quantity, serials = serials ?? [], imeis = imeis ?? [] } } }, key ?? Guid.NewGuid());

    private static Task<HttpResponseMessage> AdjustAsync(
        Staff staff, Guid skuId, int delta, string reason, string note = "e2e", string? serial = null, string[]? newSerials = null, string[]? newImeis = null, Guid? key = null, string? skuText = null) =>
        staff.Http.SendAsync(
            HttpMethod.Post,
            $"{Inv}/adjustments",
            new { skuId = skuText ?? skuId.ToString(), delta, reasonCode = reason, note, serial = serial ?? "", newSerials = newSerials ?? [], newImeis = newImeis ?? [] },
            key ?? Guid.NewGuid());

    /// <summary>A physical product with a serialized SKU (CAT-R14): the flag is set before the first receipt locks it.</summary>
    private static async Task<(Guid ProductId, Guid SkuId)> SerializedSkuAsync(Staff admin)
    {
        var suffix = Users.UniqueSuffix();
        var category = await admin.Http.PostJsonAsync("/api/admin/catalog/categories", new { name = "e2e-inv-" + suffix, slug = "e2e-inv-" + suffix });
        var product = await admin.Http.PostJsonAsync(
            "/api/admin/catalog/products",
            new { categoryId = Id(category), kind = "physical", name = "e2e-" + suffix, slug = "e2e-" + suffix, descriptionMd = "E2E serialized product.", serialized = true });
        var sku = await admin.Http.PostJsonAsync($"/api/admin/catalog/products/{Id(product)}/skus", new { code = "E2E-" + suffix.ToUpperInvariant(), priceCents = 19900 });
        return (Guid.Parse(Id(product)), Guid.Parse(Id(sku)));
    }

    /// <summary>Asserts a 400 <c>RECEIPT_INVALID</c> and returns the fields of its <c>google.rpc.BadRequest</c> (LLD 02 §5.4: the details list every bad serial or line).</summary>
    private static async Task<string[]> InvalidFieldsAsync(HttpResponseMessage response)
    {
        using (response)
        {
            var text = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
            Assert.True(response.StatusCode == HttpStatusCode.BadRequest, $"Expected HTTP 400 but got {(int)response.StatusCode}: {text}");
            using var doc = JsonDocument.Parse(text);
            var details = doc.RootElement.GetProperty("details").EnumerateArray().ToArray();
            Assert.Equal("RECEIPT_INVALID", details.Single(d => d.GetProperty("@type").GetString()!.EndsWith("ErrorInfo", StringComparison.Ordinal)).GetProperty("reason").GetString());
            var bad = details.Single(d => d.GetProperty("@type").GetString()!.EndsWith("BadRequest", StringComparison.Ordinal));
            return bad.GetProperty("fieldViolations").EnumerateArray().Select(v => v.GetProperty("field").GetString()!).ToArray();
        }
    }
}

internal static class InventoryResponses
{
    /// <summary>The JSON of a 2xx answer (the response is consumed).</summary>
    public static async Task<JsonElement> Ok(this Task<HttpResponseMessage> response) => await Client.JsonAsync(await response);
}
