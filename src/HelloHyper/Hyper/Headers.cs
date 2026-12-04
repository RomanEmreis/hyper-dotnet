using System.Buffers;
using System.Collections;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Text;
using Microsoft.Extensions.Primitives;

namespace HelloHyper.Hyper;

/// <summary>
/// Response headers with dedicated fields for the headers the hot path sets on every response
/// (like Kestrel's generated header collections): no hashing for Content-Type, and Content-Length
/// stays a number instead of a string. Everything else goes to a pooled <see cref="HeaderDictionary"/>.
/// </summary>
internal sealed class ResponseHeaderDictionary : IHeaderDictionary
{
    private const int NotKnown = 0, ContentTypeKey = 1, ContentLengthKey = 2;

    private readonly HeaderDictionary _other = new();
    private StringValues _contentType;
    private long? _contentLength;

    public StringValues ContentTypeValue => _contentType;
    public long? ContentLengthValue => _contentLength;
    public HeaderDictionary Other => _other;

    public void Reset()
    {
        _contentType = default;
        _contentLength = null;
        _other.Clear();
    }

    private static int Known(string key) => key.Length switch
    {
        12 when string.Equals(key, "Content-Type", StringComparison.OrdinalIgnoreCase) => ContentTypeKey,
        14 when string.Equals(key, "Content-Length", StringComparison.OrdinalIgnoreCase) => ContentLengthKey,
        _ => NotKnown,
    };

    public long? ContentLength
    {
        get => _contentLength;
        set
        {
            if (value < 0) throw new ArgumentOutOfRangeException(nameof(value), "Content-Length cannot be negative.");
            _contentLength = value;
        }
    }

    StringValues IHeaderDictionary.ContentType { get => _contentType; set => _contentType = value; }

    public StringValues this[string key]
    {
        get => Known(key) switch
        {
            ContentTypeKey => _contentType,
            ContentLengthKey => _contentLength is { } length ? length.ToString(CultureInfo.InvariantCulture) : default,
            _ => _other[key],
        };
        set
        {
            switch (Known(key))
            {
                case ContentTypeKey:
                    _contentType = value;
                    break;
                case ContentLengthKey:
                    _contentLength = StringValues.IsNullOrEmpty(value) ? null : ParseContentLength(value);
                    break;
                default:
                    _other[key] = value;
                    break;
            }
        }
    }

    private static long ParseContentLength(StringValues value) =>
        value.Count == 1 && long.TryParse(value[0], NumberStyles.None, CultureInfo.InvariantCulture, out var length)
            ? length
            : throw new InvalidOperationException($"Invalid Content-Length: \"{value}\".");

    StringValues IDictionary<string, StringValues>.this[string key]
    {
        get => TryGetValue(key, out var value) ? value : throw new KeyNotFoundException(key);
        set => this[key] = value;
    }

    public int Count => _other.Count + (StringValues.IsNullOrEmpty(_contentType) ? 0 : 1) + (_contentLength.HasValue ? 1 : 0);
    public bool IsReadOnly => false;
    public ICollection<string> Keys => this.Select(kv => kv.Key).ToList();
    public ICollection<StringValues> Values => this.Select(kv => kv.Value).ToList();

    public bool TryGetValue(string key, [MaybeNullWhen(false)] out StringValues value)
    {
        value = this[key];
        return !StringValues.IsNullOrEmpty(value);
    }

    public bool ContainsKey(string key) => TryGetValue(key, out _);

    public void Add(string key, StringValues value)
    {
        if (ContainsKey(key)) throw new ArgumentException($"The header '{key}' already exists.", nameof(key));
        this[key] = value;
    }

    public void Add(KeyValuePair<string, StringValues> item) => Add(item.Key, item.Value);

    public bool Remove(string key)
    {
        switch (Known(key))
        {
            case ContentTypeKey:
                var hadType = !StringValues.IsNullOrEmpty(_contentType);
                _contentType = default;
                return hadType;
            case ContentLengthKey:
                var hadLength = _contentLength.HasValue;
                _contentLength = null;
                return hadLength;
            default:
                return _other.Remove(key);
        }
    }

    public bool Remove(KeyValuePair<string, StringValues> item) => Contains(item) && Remove(item.Key);
    public bool Contains(KeyValuePair<string, StringValues> item) => TryGetValue(item.Key, out var v) && v.Equals(item.Value);
    public void Clear() => Reset();

    public void CopyTo(KeyValuePair<string, StringValues>[] array, int arrayIndex)
    {
        foreach (var kv in this) array[arrayIndex++] = kv;
    }

    public IEnumerator<KeyValuePair<string, StringValues>> GetEnumerator()
    {
        if (!StringValues.IsNullOrEmpty(_contentType)) yield return new("Content-Type", _contentType);
        if (_contentLength is { } length) yield return new("Content-Length", length.ToString(CultureInfo.InvariantCulture));
        foreach (var kv in _other) yield return kv;
    }

    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
}

/// <summary>
/// Request headers kept as raw bytes copied from hyper in one block. Strings are created only on
/// access: single lookups (Host, indexer, TryGetValue) scan the raw headers; the full dictionary
/// is materialized only when the collection is enumerated or modified.
/// </summary>
internal sealed class RequestHeaderDictionary : IHeaderDictionary
{
    private readonly HeaderDictionary _dict = new();
    private byte[] _raw = [];
    private (int NameOffset, int NameLength, int ValueOffset, int ValueLength)[] _entries = [];
    private int _count;
    private bool _materialized;

    /// <summary>Copies the native headers (valid only during this call).</summary>
    public unsafe void Load(HsHeader* headers, int count)
    {
        var total = 0;
        for (var i = 0; i < count; i++) total += (int)headers[i].Name.Len + (int)headers[i].Value.Len;
        if (_raw.Length < total) Grow(ref _raw, total);
        if (_entries.Length < count) _entries = new (int, int, int, int)[Math.Max(count, 16)];

        var pos = 0;
        for (var i = 0; i < count; i++)
        {
            var name = headers[i].Name.Span;
            var value = headers[i].Value.Span;
            name.CopyTo(_raw.AsSpan(pos));
            value.CopyTo(_raw.AsSpan(pos + name.Length));
            _entries[i] = (pos, name.Length, pos + name.Length, value.Length);
            pos += name.Length + value.Length;
        }
        _count = count;
        _materialized = false;
    }

    public void Reset()
    {
        _count = 0;
        _materialized = false;
        _dict.Clear();
        if (_raw.Length > 16 * 1024)
        {
            ArrayPool<byte>.Shared.Return(_raw);
            _raw = [];
        }
    }

    private static void Grow(ref byte[] buffer, int size)
    {
        if (buffer.Length > 0) ArrayPool<byte>.Shared.Return(buffer);
        buffer = ArrayPool<byte>.Shared.Rent(Math.Max(size, 1024));
    }

    /// <summary>True if a raw header named <paramref name="name"/> (ASCII, case-insensitive) exists.</summary>
    public bool HasRaw(ReadOnlySpan<byte> name)
    {
        for (var i = 0; i < _count; i++)
        {
            var e = _entries[i];
            if (Ascii.EqualsIgnoreCase(_raw.AsSpan(e.NameOffset, e.NameLength), name)) return true;
        }
        return false;
    }

    private StringValues Lookup(string key)
    {
        if (_materialized) return _dict[key];

        StringValues result = default;
        for (var i = 0; i < _count; i++)
        {
            var e = _entries[i];
            if (!Ascii.EqualsIgnoreCase(_raw.AsSpan(e.NameOffset, e.NameLength), key)) continue;
            var value = KnownStrings.HeaderValue(_raw.AsSpan(e.ValueOffset, e.ValueLength));
            result = result.Count == 0 ? value : StringValues.Concat(result, value);
        }
        return result;
    }

    private HeaderDictionary Materialize()
    {
        if (_materialized) return _dict;
        for (var i = 0; i < _count; i++)
        {
            var e = _entries[i];
            var name = KnownStrings.HeaderName(_raw.AsSpan(e.NameOffset, e.NameLength));
            var value = KnownStrings.HeaderValue(_raw.AsSpan(e.ValueOffset, e.ValueLength));
            _dict[name] = _dict.TryGetValue(name, out var existing) ? StringValues.Concat(existing, value) : value;
        }
        _materialized = true;
        return _dict;
    }

    public StringValues this[string key]
    {
        get => Lookup(key);
        set => Materialize()[key] = value;
    }

    StringValues IDictionary<string, StringValues>.this[string key]
    {
        get => TryGetValue(key, out var value) ? value : throw new KeyNotFoundException(key);
        set => this[key] = value;
    }

    StringValues IHeaderDictionary.Host { get => Lookup("Host"); set => this["Host"] = value; }

    public long? ContentLength
    {
        get
        {
            var value = Lookup("Content-Length");
            return value.Count == 1 && long.TryParse(value[0], NumberStyles.None, CultureInfo.InvariantCulture, out var length)
                ? length
                : null;
        }
        set => Materialize().ContentLength = value;
    }

    public int Count => _materialized ? _dict.Count : Materialize().Count;
    public bool IsReadOnly => false;
    public ICollection<string> Keys => Materialize().Keys;
    public ICollection<StringValues> Values => Materialize().Values;

    public bool TryGetValue(string key, [MaybeNullWhen(false)] out StringValues value)
    {
        value = Lookup(key);
        return !StringValues.IsNullOrEmpty(value);
    }

    public bool ContainsKey(string key) => TryGetValue(key, out _);
    public void Add(string key, StringValues value) => Materialize().Add(key, value);
    public void Add(KeyValuePair<string, StringValues> item) => Materialize().Add(item.Key, item.Value);
    public bool Remove(string key) => Materialize().Remove(key);
    public bool Remove(KeyValuePair<string, StringValues> item) => ((ICollection<KeyValuePair<string, StringValues>>)Materialize()).Remove(item);
    public bool Contains(KeyValuePair<string, StringValues> item) => TryGetValue(item.Key, out var v) && v.Equals(item.Value);
    public void CopyTo(KeyValuePair<string, StringValues>[] array, int arrayIndex) => ((ICollection<KeyValuePair<string, StringValues>>)Materialize()).CopyTo(array, arrayIndex);

    public void Clear()
    {
        _count = 0;
        _dict.Clear();
        _materialized = true;
    }

    public IEnumerator<KeyValuePair<string, StringValues>> GetEnumerator() => Materialize().GetEnumerator();
    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
}
