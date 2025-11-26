using System.Text;

namespace Liblmdbdns;

/// <summary>
/// Handles the specific key encoding and decoding logic as per the PowerDNS LMDB backend spec.
/// This implementation is optimized for performance and includes defensive argument validation.
/// </summary>
internal static class KeyEncoder
{
    /// <summary>
    /// Reverses a string character by character. This is a convenience overload.
    /// </summary>
    /// <param name="s">The input string.</param>
    /// <returns>The reversed string.</returns>
    internal static string Reverse(string s)
    {
        // Defensive check
        if (string.IsNullOrEmpty(s))
            return string.Empty;

        return string.Create(s.Length, s, (chars, state) =>
        {
            for (int i = 0; i < state.Length; i++)
            {
                chars[i] = state[state.Length - 1 - i];
            }
        });
    }

    /// <summary>
    /// Reverses a string character by character without intermediate allocations.
    /// </summary>
    /// <param name="s">The input string span.</param>
    /// <param name="destination">The destination span to write the reversed string to.</param>
    private static void Reverse(ReadOnlySpan<char> s, Span<char> destination)
    {
        // Defensive check, though internal usage should be safe.
        if (s.Length > destination.Length)
            throw new ArgumentException("Destination span is too short.", nameof(destination));

        for (int i = 0; i < s.Length; i++)
        {
            destination[i] = s[s.Length - 1 - i];
        }
    }

    /// <summary>
    /// Creates the primary lookup key for the 'data' database.
    /// Format: "reversed-lower-qname\tTYPE"
    /// </summary>
    public static byte[] GetDataDbKey(string qname, RecordType qtype)
    {
        if (string.IsNullOrEmpty(qname))
            throw new ArgumentException("QName cannot be null or empty.", nameof(qname));
        if (!Enum.IsDefined(qtype))
            throw new ArgumentOutOfRangeException(nameof(qtype), "Not a defined RecordType.");

        var qtypeStr = qtype.ToString();
        int requiredBufferSize = Encoding.UTF8.GetByteCount(qname) + 1 + Encoding.UTF8.GetByteCount(qtypeStr);
        byte[] keyBuffer = new byte[requiredBufferSize];
        Span<byte> keySpan = keyBuffer;

        Span<char> charBuffer = qname.Length <= 256 ? stackalloc char[qname.Length] : new char[qname.Length];

        // 1. Convert to lowercase using the correct Span-based extension method.
        qname.AsSpan().ToLowerInvariant(charBuffer);

        // 2. Reverse the lowercase string.
        Reverse(charBuffer, charBuffer);

        // 3. Encode the reversed, lowercase name directly into the final key buffer.
        int bytesWritten = Encoding.UTF8.GetBytes(charBuffer, keySpan);

        // 4. Add the tab separator.
        keySpan[bytesWritten++] = (byte)'\t';

        // 5. Encode the record type string into the rest of the buffer.
        Encoding.UTF8.GetBytes(qtypeStr, keySpan.Slice(bytesWritten));

        return keyBuffer;
    }

    /// <summary>
    /// Creates the prefix key for range scans (ANY, AXFR).
    /// Format: "reversed-lower-qname\t"
    /// </summary>
    public static byte[] GetDataDbPrefixKey(string qname)
    {
        if (string.IsNullOrEmpty(qname))
            throw new ArgumentException("QName cannot be null or empty.", nameof(qname));

        int requiredBufferSize = Encoding.UTF8.GetByteCount(qname) + 1;
        byte[] keyBuffer = new byte[requiredBufferSize];
        Span<byte> keySpan = keyBuffer;

        Span<char> charBuffer = qname.Length <= 256 ? stackalloc char[qname.Length] : new char[qname.Length];

        qname.AsSpan().ToLowerInvariant(charBuffer);
        Reverse(charBuffer, charBuffer);

        int bytesWritten = Encoding.UTF8.GetBytes(charBuffer, keySpan);
        keySpan[bytesWritten] = (byte)'\t';

        return keyBuffer;
    }

    /// <summary>
    /// Creates the key for zone metadata lookups in the 'zone' database.
    /// Format: bitFlip(reversed(lower(zone))) + "\xff"
    /// </summary>
    public static byte[] GetZoneDbKey(string zoneName)
    {
        if (string.IsNullOrEmpty(zoneName))
            throw new ArgumentException("Zone name cannot be null or empty.", nameof(zoneName));

        int requiredBufferSize = Encoding.UTF8.GetByteCount(zoneName) + 1;
        byte[] keyBuffer = new byte[requiredBufferSize];
        Span<byte> keySpan = keyBuffer;

        Span<char> charBuffer = zoneName.Length <= 256 ? stackalloc char[zoneName.Length] : new char[zoneName.Length];

        zoneName.AsSpan().ToLowerInvariant(charBuffer);
        Reverse(charBuffer, charBuffer);

        int bytesWritten = Encoding.UTF8.GetBytes(charBuffer, keySpan);

        BitFlip(keySpan.Slice(0, bytesWritten));

        keySpan[bytesWritten] = 0xFF;

        return keyBuffer;
    }

    /// <summary>
    /// Performs a byte-wise bit complement on the input data in-place.
    /// </summary>
    private static void BitFlip(Span<byte> data)
    {
        for (int i = 0; i < data.Length; i++)
        {
            data[i] = (byte)~data[i];
        }
    }
}