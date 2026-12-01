using System.Buffers.Binary;
using System.Buffers.Text;
using System.Text;
using System.Text.RegularExpressions;
using Bloom.Shared.Paging;

namespace Bloom.Shared.Tests;

public class PageTokenTests
{
    private static readonly Guid Id = Guid.Parse("0195a1b2-c3d4-7e5f-8a9b-0c1d2e3f4a5b");

    private static void RoundTrip<T>(T value) => Assert.Equal(value, PageToken.Decode<T>(PageToken.Encode("t", value), "t"));

    // Hand-built token: tag, then the raw value bytes (type byte + payload each).
    private static string Raw(string tag, params byte[][] values)
    {
        var tagBytes = Encoding.UTF8.GetBytes(tag);
        byte[] bytes = [(byte)tagBytes.Length, .. tagBytes, .. values.SelectMany(v => v)];
        return Base64Url.EncodeToString(bytes);
    }

    private static byte[] TicksValue(long ticks)
    {
        var b = new byte[9];
        b[0] = 1;
        BinaryPrimitives.WriteInt64BigEndian(b.AsSpan(1), ticks);
        return b;
    }

    [Fact]
    public void Round_trips_every_key_type()
    {
        RoundTrip(new DateTimeOffset(2026, 12, 1, 10, 0, 0, TimeSpan.Zero).AddTicks(7));
        RoundTrip(Id);
        RoundTrip(long.MinValue);
        RoundTrip(42);
        RoundTrip(0.1f);
        RoundTrip(float.Epsilon);
        RoundTrip<long?>(5);
        RoundTrip<long?>(null);
    }

    [Fact]
    public void Round_trips_three_keys_with_null()
    {
        Assert.Equal((null, Id), PageToken.Decode<long?, Guid>(PageToken.Encode("search:price_asc", null, Id), "search:price_asc"));

        var (rank, at, id) = PageToken.Decode<float, DateTimeOffset?, Guid>(PageToken.Encode("t", 7f, (DateTimeOffset?)null, Id), "t");
        Assert.Equal((7f, null, Id), (rank, at, id));
    }

    [Fact]
    public void Decoded_timestamp_is_utc_with_same_ticks()
    {
        var at = new DateTimeOffset(2026, 12, 1, 10, 0, 0, TimeSpan.FromHours(7)).AddTicks(10);

        var decoded = PageToken.Decode<DateTimeOffset>(PageToken.Encode("t", at), "t");

        Assert.Equal(TimeSpan.Zero, decoded.Offset);
        Assert.Equal(at.UtcTicks, decoded.UtcTicks);
    }

    [Fact]
    public void Token_is_url_safe() =>
        Assert.Matches(new Regex("^[A-Za-z0-9_-]+$"), PageToken.Encode("t", DateTimeOffset.UtcNow, Id, -1L));

    [Fact]
    public void Refuses_bad_tokens()
    {
        var valid = PageToken.Encode("t", 1L, Id);
        var appended = Base64Url.EncodeToString([.. Base64Url.DecodeFromChars(valid), 0]);
        var cases = new (string Name, Action Decode)[]
        {
            ("not base64url", () => PageToken.Decode<long>("!!!", "t")),
            ("empty", () => PageToken.Decode<long>("", "t")),
            ("junk", () => PageToken.Decode<long>("AAAA", "t")),
            ("other tag", () => PageToken.Decode<long>(PageToken.Encode("a", 1L), "b")),
            ("too few values", () => PageToken.Decode<long, Guid, int>(valid, "t")),
            ("too many values", () => PageToken.Decode<long>(valid, "t")),
            ("wrong type", () => PageToken.Decode<long, Guid>(PageToken.Encode("t", DateTimeOffset.UtcNow, Id), "t")),
            ("null into non-nullable", () => PageToken.Decode<long>(PageToken.Encode("t", (object?)null), "t")),
            ("trailing byte", () => PageToken.Decode<long, Guid>(appended, "t")),
            ("ticks below range", () => PageToken.Decode<DateTimeOffset>(Raw("t", TicksValue(-1)), "t")),
            ("ticks above range", () => PageToken.Decode<DateTimeOffset>(Raw("t", TicksValue(DateTime.MaxValue.Ticks + 1)), "t")),
        };

        foreach (var (name, decode) in cases)
        {
            var ex = Assert.ThrowsAny<Exception>(decode);
            Assert.True(ex is InvalidPageTokenException { Message: "The page token is not valid." }, $"{name}: {ex}");
        }
    }

    [Fact]
    public void Encode_rejects_unsupported_type() =>
        Assert.Throws<ArgumentException>(() => PageToken.Encode("t", "text"));

    [Fact]
    public void Untyped_decode_round_trips_and_refuses_a_wrong_type()
    {
        var token = PageToken.Encode("t", null, Id);
        Assert.Equal([null, Id], PageToken.Decode(token, "t", typeof(long?), typeof(Guid)));
        Assert.Throws<InvalidPageTokenException>(() => PageToken.Decode(token, "t", typeof(long), typeof(Guid)));
        Assert.Throws<InvalidPageTokenException>(() => PageToken.Decode(PageToken.Encode("t", 5L, Id), "t", typeof(int), typeof(Guid)));
    }
}
