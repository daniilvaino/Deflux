using System;

namespace Deflux.Core.Xml;

/// <summary>
/// Atomizes qualified names: the same "prefix:local" char sequence always yields the same
/// (prefix, localName) string instances, so a tag or attribute name costs a hash lookup
/// instead of three string allocations. Documents use a few hundred distinct names at most;
/// the table is capped so a pathological document with unique names cannot grow it unbounded
/// (past the cap names are still returned, just not remembered).
/// </summary>
internal sealed class NameTable
{
    private const int MaxEntries = 16_384;

    private sealed class Entry
    {
        public required string Full;
        public required string? Prefix;
        public required string Local;
        public required int Hash;
        public Entry? Next;
    }

    private Entry?[] _buckets = new Entry?[256];
    private int _count;

    /// <summary>Splits <paramref name="name"/> at the first ':' (no colon → no prefix).</summary>
    public void Get(ReadOnlySpan<char> name, out string? prefix, out string localName)
    {
        var e = Find(name, string.GetHashCode(name));
        if (e != null)
        {
            prefix = e.Prefix;
            localName = e.Local;
            return;
        }

        e = Add(name);
        prefix = e.Prefix;
        localName = e.Local;
    }

    /// <summary>Atomized string for <paramref name="chars"/> (the whole sequence, no splitting).</summary>
    private string Atomize(ReadOnlySpan<char> chars)
    {
        var e = Find(chars, string.GetHashCode(chars));
        return e?.Full ?? Add(chars).Full;
    }

    private Entry? Find(ReadOnlySpan<char> name, int hash)
    {
        for (var e = _buckets[hash & (_buckets.Length - 1)]; e != null; e = e.Next)
        {
            if (e.Hash == hash && name.SequenceEqual(e.Full))
                return e;
        }
        return null;
    }

    private Entry Add(ReadOnlySpan<char> name)
    {
        string full = new string(name);
        string? prefix;
        string local;
        int colon = name.IndexOf(':');
        if (colon >= 0)
        {
            // Prefix and local part are themselves atomized, so "table" from "table:name" and
            // "table:table-row" is one instance and namespace lookups hit reference equality.
            prefix = Atomize(name.Slice(0, colon));
            local = Atomize(name.Slice(colon + 1));
        }
        else
        {
            prefix = null;
            local = full;
        }

        int hash = string.GetHashCode(name);
        var entry = new Entry { Full = full, Prefix = prefix, Local = local, Hash = hash };
        if (_count >= MaxEntries)
            return entry;

        if (_count >= _buckets.Length)
            Rehash();
        ref var head = ref _buckets[hash & (_buckets.Length - 1)];
        entry.Next = head;
        head = entry;
        _count++;
        return entry;
    }

    private void Rehash()
    {
        var old = _buckets;
        _buckets = new Entry?[old.Length * 2];
        foreach (var chain in old)
        {
            for (var e = chain; e != null;)
            {
                var next = e.Next;
                ref var head = ref _buckets[e.Hash & (_buckets.Length - 1)];
                e.Next = head;
                head = e;
                e = next;
            }
        }
    }
}
