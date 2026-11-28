using System;

namespace Deflux.Core.Xml;

/// <summary>
/// Growable char buffer used by the parser instead of StringBuilder: it exposes its content
/// as a contiguous span, so names can be looked up / compared without materializing a string.
/// </summary>
internal sealed class CharBuffer
{
    private char[] _data;

    /// <summary>Number of chars in the buffer. Can be shrunk directly (e.g. to drop a trailing "]]").</summary>
    public int Length;

    public CharBuffer(int capacity = 64)
    {
        _data = new char[capacity];
    }

    public ReadOnlySpan<char> Span => new(_data, 0, Length);

    public void Clear() => Length = 0;

    public void Append(char c)
    {
        if (Length == _data.Length)
            Grow(1);
        _data[Length++] = c;
    }

    public void Append(ReadOnlySpan<char> chars)
    {
        if (chars.Length > _data.Length - Length)
            Grow(chars.Length);
        chars.CopyTo(_data.AsSpan(Length));
        Length += chars.Length;
    }

    public void Append(string s) => Append(s.AsSpan());

    public override string ToString() => Length == 0 ? string.Empty : new string(_data, 0, Length);

    private void Grow(int extra)
    {
        Array.Resize(ref _data, Math.Max(_data.Length * 2, Length + extra));
    }
}
