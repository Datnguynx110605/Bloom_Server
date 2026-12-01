using System.Buffers.Binary;
using System.Buffers.Text;
using System.Text;

namespace Bloom.Shared.Paging;

/// <summary>A client sent a page token this API did not issue (or one for another list). Callers map it to VALIDATION_FAILED on <c>page_token</c>.</summary>
public sealed class InvalidPageTokenException() : Exception(PageToken.InvalidMessage);

/// <summary>
/// Opaque cursor for keyset paging: base64url of <c>[tag length][tag UTF-8]</c> then, per key, a type byte and a
/// fixed-width big-endian payload (0 null, 1 DateTimeOffset ticks, 2 Guid, 3 long, 4 int, 5 float bits).
/// The tag names the list, so a token is refused by any other list.
/// </summary>
public static class PageToken
{
    public const string InvalidMessage = "The page token is not valid.";

    private const byte Null = 0, Timestamp = 1, UuidKey = 2, Long = 3, Int = 4, Float = 5;

    public static string Encode(string tag, params object?[] keys)
    {
        var tagBytes = Encoding.UTF8.GetBytes(tag);
        if (tagBytes.Length > byte.MaxValue) throw new ArgumentException("Tag is longer than 255 bytes.", nameof(tag));

        var buf = new byte[1 + tagBytes.Length + keys.Length * 17];
        buf[0] = (byte)tagBytes.Length;
        tagBytes.CopyTo(buf, 1);
        var pos = 1 + tagBytes.Length;
        foreach (var key in keys)
        {
            var at = buf.AsSpan(pos + 1);
            switch (key)
            {
                case null: buf[pos++] = Null; continue;
                case DateTimeOffset d: buf[pos] = Timestamp; BinaryPrimitives.WriteInt64BigEndian(at, d.UtcTicks); pos += 9; break;
                case Guid g: buf[pos] = UuidKey; g.TryWriteBytes(at, bigEndian: true, out _); pos += 17; break;
                case long l: buf[pos] = Long; BinaryPrimitives.WriteInt64BigEndian(at, l); pos += 9; break;
                case int i: buf[pos] = Int; BinaryPrimitives.WriteInt32BigEndian(at, i); pos += 5; break;
                case float f: buf[pos] = Float; BinaryPrimitives.WriteInt32BigEndian(at, BitConverter.SingleToInt32Bits(f)); pos += 5; break;
                default: throw new ArgumentException($"Unsupported page key type {key.GetType().Name}.", nameof(keys));
            }
        }
        return Base64Url.EncodeToString(buf.AsSpan(0, pos));
    }

    public static T1 Decode<T1>(string token, string tag)
    {
        var v = Decode(token, tag, typeof(T1));
        return (T1)v[0]!;
    }

    public static (T1, T2) Decode<T1, T2>(string token, string tag)
    {
        var v = Decode(token, tag, typeof(T1), typeof(T2));
        return ((T1)v[0]!, (T2)v[1]!);
    }

    public static (T1, T2, T3) Decode<T1, T2, T3>(string token, string tag)
    {
        var v = Decode(token, tag, typeof(T1), typeof(T2), typeof(T3));
        return ((T1)v[0]!, (T2)v[1]!, (T3)v[2]!);
    }

    /// <summary>The untyped form of <c>Decode&lt;…&gt;</c>, for a list whose key types depend on the request; <c>Nullable&lt;&gt;</c> types accept a null key.</summary>
    public static object?[] Decode(string token, string tag, params Type[] types)
    {
        try
        {
            var data = Base64Url.DecodeFromChars(token);
            var tagBytes = Encoding.UTF8.GetBytes(tag);
            if (data[0] != tagBytes.Length || !data.AsSpan(1, tagBytes.Length).SequenceEqual(tagBytes)) throw new InvalidPageTokenException();

            var pos = 1 + tagBytes.Length;
            var values = new object?[types.Length];
            for (var n = 0; n < types.Length; n++)
            {
                var underlying = Nullable.GetUnderlyingType(types[n]);
                var type = underlying ?? types[n];
                var kind = data[pos++];
                if (kind == Null)
                {
                    if (underlying is null) throw new InvalidPageTokenException();
                    continue;
                }

                var at = data.AsSpan(pos);
                if (type == typeof(DateTimeOffset) && kind == Timestamp)
                {
                    var ticks = BinaryPrimitives.ReadInt64BigEndian(at);
                    values[n] = new DateTimeOffset(ticks, TimeSpan.Zero);
                    pos += 8;
                }
                else if (type == typeof(Guid) && kind == UuidKey) { values[n] = new Guid(at[..16], bigEndian: true); pos += 16; }
                else if (type == typeof(long) && kind == Long) { values[n] = BinaryPrimitives.ReadInt64BigEndian(at); pos += 8; }
                else if (type == typeof(int) && kind == Int) { values[n] = BinaryPrimitives.ReadInt32BigEndian(at); pos += 4; }
                else if (type == typeof(float) && kind == Float) { values[n] = BitConverter.Int32BitsToSingle(BinaryPrimitives.ReadInt32BigEndian(at)); pos += 4; }
                else throw new InvalidPageTokenException();
            }
            if (pos != data.Length) throw new InvalidPageTokenException();
            return values;
        }
        catch (Exception e) when (e is FormatException or ArgumentException or IndexOutOfRangeException)
        {
            throw new InvalidPageTokenException();
        }
    }
}
