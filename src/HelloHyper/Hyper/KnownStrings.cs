using System.Collections.Concurrent;
using System.Reflection;
using System.Text;
using Microsoft.Net.Http.Headers;

namespace HelloHyper.Hyper;

/// <summary>Turns request bytes into strings without allocating for values seen before.</summary>
internal static class KnownStrings
{
    private static readonly StringCache s_headerNames = new(StringComparer.OrdinalIgnoreCase, maxEntries: 512, maxLength: 64);
    private static readonly StringCache s_headerValues = new(StringComparer.Ordinal, maxEntries: 4096, maxLength: 256);

    static KnownStrings()
    {
        // Canonical casing ("Content-Type") for all well-known header names.
        foreach (var f in typeof(HeaderNames).GetFields(BindingFlags.Public | BindingFlags.Static))
            if (f.GetValue(null) is string name)
                s_headerNames.Add(name);
    }

    public static string Method(ReadOnlySpan<byte> m) =>
        m.SequenceEqual("GET"u8) ? HttpMethods.Get :
        m.SequenceEqual("POST"u8) ? HttpMethods.Post :
        m.SequenceEqual("PUT"u8) ? HttpMethods.Put :
        m.SequenceEqual("DELETE"u8) ? HttpMethods.Delete :
        m.SequenceEqual("HEAD"u8) ? HttpMethods.Head :
        m.SequenceEqual("PATCH"u8) ? HttpMethods.Patch :
        m.SequenceEqual("OPTIONS"u8) ? HttpMethods.Options :
        Encoding.ASCII.GetString(m);

    public static string Protocol(ReadOnlySpan<byte> p) =>
        p.SequenceEqual("HTTP/1.1"u8) ? HttpProtocol.Http11 :
        p.SequenceEqual("HTTP/1.0"u8) ? HttpProtocol.Http10 :
        p.SequenceEqual("HTTP/2"u8) ? HttpProtocol.Http2 :
        Encoding.ASCII.GetString(p);

    public static string HeaderName(ReadOnlySpan<byte> name) => s_headerNames.Get(name);
    public static string HeaderValue(ReadOnlySpan<byte> value) => s_headerValues.Get(value);

    /// <summary>
    /// Bounded string intern cache with span lookups. Once full it stops growing
    /// (attacker-controlled values can only lower the hit rate, not grow memory).
    /// </summary>
    private sealed class StringCache
    {
        private readonly ConcurrentDictionary<string, string> _map;
        private readonly ConcurrentDictionary<string, string>.AlternateLookup<ReadOnlySpan<char>> _lookup;
        private readonly int _maxEntries, _maxLength;
        private int _count;

        public StringCache(StringComparer comparer, int maxEntries, int maxLength)
        {
            _map = new ConcurrentDictionary<string, string>(comparer);
            _lookup = _map.GetAlternateLookup<ReadOnlySpan<char>>();
            (_maxEntries, _maxLength) = (maxEntries, maxLength);
        }

        public void Add(string s)
        {
            if (_map.TryAdd(s, s)) Interlocked.Increment(ref _count);
        }

        public string Get(ReadOnlySpan<byte> latin1)
        {
            if (latin1.IsEmpty) return string.Empty;
            if (latin1.Length > _maxLength) return Encoding.Latin1.GetString(latin1);

            Span<char> chars = stackalloc char[latin1.Length];
            Encoding.Latin1.GetChars(latin1, chars); // Latin1: exactly one char per byte
            if (_lookup.TryGetValue(chars, out var cached)) return cached;

            var s = new string(chars);
            if (Volatile.Read(ref _count) < _maxEntries) Add(s);
            return s;
        }
    }
}
