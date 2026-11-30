namespace Bloom.LoadTest.Fakes;

/// <summary>
/// The five Shippo calls Bloom.Fulfillment makes (ported from Bloom.Fulfillment.Tests' FakeShippo), served from memory under <c>/shippo/</c>.
/// Offers the service levels of the load-test env (<c>usps_ground_advantage</c>, <c>usps_priority_express</c>). A new label tracks as <c>PRE_TRANSIT</c> until <see cref="SetTrack"/>.
/// </summary>
public sealed class ShippoFake
{
    public sealed record Label(string TransactionId, string TrackingNumber, string LabelUrl, string Metadata, DateTimeOffset Created, bool Voided);

    public const int PageSize = 100;
    private static readonly string[] ServiceLevels = ["usps_ground_advantage", "usps_priority_express"];

    private readonly object _gate = new();
    private readonly List<Label> _labels = [];
    private readonly Dictionary<string, (string Status, string? Substatus, DateTimeOffset Date)> _tracks = [];
    private int _shipments;

    public object NewShipment()
    {
        var n = Interlocked.Increment(ref _shipments);
        return new { object_id = $"shp-{n}", rates = ServiceLevels.Select(t => new { object_id = $"rate-{n}-{t}", servicelevel = new { token = t } }) };
    }

    public object Buy(string metadata)
    {
        lock (_gate)
        {
            var n = _labels.Count + 1;
            var label = new Label($"tx-{n}", $"TRK{n}", $"https://labels.test/{n}.pdf", metadata, DateTimeOffset.UtcNow, false);
            _labels.Add(label);
            return Transaction(label);
        }
    }

    /// <summary>One page of transactions, newest first. <paramref name="nextUrl"/> builds the absolute link of a page.</summary>
    public object List(int page, Func<int, string> nextUrl)
    {
        lock (_gate)
        {
            var newestFirst = Enumerable.Reverse(_labels).ToList();
            return new { next = newestFirst.Count > page * PageSize ? nextUrl(page + 1) : null, results = newestFirst.Skip((page - 1) * PageSize).Take(PageSize).Select(Transaction).ToList() };
        }
    }

    /// <summary>Voids the label (a refund of its transaction). False when the transaction is unknown.</summary>
    public bool Refund(string transactionId)
    {
        lock (_gate)
        {
            var i = _labels.FindIndex(l => l.TransactionId == transactionId);
            if (i < 0) return false;
            _labels[i] = _labels[i] with { Voided = true };
            return true;
        }
    }

    public object Track(string number)
    {
        lock (_gate)
        {
            var (status, substatus, date) = _tracks.GetValueOrDefault(number, ("PRE_TRANSIT", null, default));
            return new { tracking_status = new { status, substatus = substatus is null ? null : new { code = substatus, text = substatus }, status_date = date == default ? null : date.ToString("O") } };
        }
    }

    public void SetTrack(string number, string status, string? substatus)
    {
        lock (_gate) _tracks[number] = (status, substatus, DateTimeOffset.UtcNow);
    }

    /// <summary>The newest label bought with this metadata, or null.</summary>
    public Label? Find(string metadata)
    {
        lock (_gate) return _labels.LastOrDefault(l => l.Metadata == metadata);
    }

    private static object Transaction(Label l) => new
    {
        object_id = l.TransactionId,
        status = "SUCCESS",
        tracking_number = l.TrackingNumber,
        label_url = l.LabelUrl,
        metadata = l.Metadata,
        object_created = l.Created,
    };
}
