using System;
using System.Buffers;
using System.Collections.Generic;
using System.Text.Unicode;
using Deflux.Core.Exceptions;

namespace Deflux.Core.Xml;

// ── Parse state enum ──

internal enum ParseState
{
    Initial,
    BeforeMarkup,
    InElement,          // kept for compat — unused in new code
    InEndTag,           // kept for compat — unused in new code
    InAttributeName,    // kept for compat — unused in new code
    InAttributeValue,   // kept for compat — unused in new code
    InText,
    InCData,
    InComment,
    InProcessingInstruction,
    InXmlDeclaration,
    Done,

    // ── New granular states for cross-chunk persistence ──
    AfterLessThan,          // consumed '<', need to determine what follows
    InStartTagName,         // reading element name after '<'
    InStartTagBody,         // inside start tag, reading attrs / waiting for '>' or '/>'
    InEndTagName,           // reading end tag name after '</'
    InBangMarkup,           // consumed '<!', determining comment/cdata/doctype
    InCommentDash1,         // consumed '<!-', need second '-'
    InCommentBody,          // inside comment, scanning for '-->'
    InCDataHeader,          // reading '[CDATA[' header
    InCDataBody,            // inside CDATA, scanning for ']]>'
    InPIName,               // reading PI target name after '<?'
    InPIBody,               // inside PI, scanning for '?>'
    InAttrName,             // reading attribute name
    InAttrEquals,           // between attr name and '='
    InAttrValueStart,       // consumed '=', optional whitespace, need quote
    InAttrValue,            // reading attribute value inside quotes
    InAttrEntityRef,        // inside '&...;' within attribute value
    InTextEntityRef,        // inside '&...;' within text content
    InEndTagTrailing,       // consumed end tag name, reading trailing ws / '>'
    InStartTagSlash,        // consumed '/' inside start tag, expecting '>'
}

// ── Supporting types ──

internal struct ElementFrame
{
    public string LocalName;
    public string? Prefix;
    public string? NamespaceUri;
    public int Depth;
}

internal struct NamespaceBinding
{
    public string Prefix; // "" for default namespace
    public string Uri;
    public int ScopeDepth;
}

internal struct AttributeEntry
{
    public string LocalName;
    public string? Prefix;
    public string? NamespaceUri;
    public string Value;
}

/// <summary>
/// Minimal feed-model XML parser. Caller feeds raw bytes via Feed(),
/// retrieves events via Read(). Supports elements, attributes, namespaces,
/// text, CDATA, character entities, XML declaration (skip), comments (skip), PI (skip).
/// DOCTYPE is forbidden -> XmlParseException.
/// UTF-8 only.
///
/// CRITICAL: every parse sub-routine that might run out of chars sets State
/// to the correct granular ParseState BEFORE returning false, so that the
/// next Read() after Feed() resumes exactly where we left off.
/// </summary>
internal class MinimalXmlParser
{
    // Stop sets for bulk scanning: everything between stops is consumed as one span.
    private static readonly SearchValues<char> TextStops = SearchValues.Create("<&");
    private static readonly SearchValues<char> TagNameStops = SearchValues.Create(" \t\r\n/>");
    private static readonly SearchValues<char> AttrNameStops = SearchValues.Create("= \t\r\n>/");
    private static readonly SearchValues<char> EndTagNameStops = SearchValues.Create(" \t\r\n>");

    private readonly CharBuffer _buffer = new(256);
    private readonly CharBuffer _nameBuffer = new();
    private readonly CharBuffer _valueBuffer = new(128);
    private readonly NameTable _names = new();
    private readonly List<ElementFrame> _elementStack = new();
    private readonly List<NamespaceBinding> _namespaceBindings = new();
    private readonly List<AttributeEntry> _attributes = new();

    // Staging buffer, used only when a multi-byte char straddles two feeds
    private byte[] _feedBuffer = new byte[16384];

    // Incomplete UTF-8 sequence
    private readonly byte[] _incompleteUtf8 = new byte[4];
    private int _incompleteUtf8Len;

    // Decoded char buffer (growable)
    private char[] _charBuffer = new char[16384];
    private int _charStart;
    private int _charEnd;

    // Parser state
    internal ParseState State = ParseState.Initial;
    private int _depth;
    private bool _bomSkipped;
    private bool _xmlDeclParsed;
    private int _lineNumber = 1;
    private int _columnNumber = 1;

    // Current node output
    private XmlNodeKind _nodeKind = XmlNodeKind.None;
    private string? _localName;
    private string? _prefix;
    private string? _namespaceUri;
    private string? _value;
    private int _nodeDepth;
    private bool _isEmptyElement;
    private bool _emitEndForEmpty;

    // Persistent intermediate state for cross-chunk parsing
    private string? _pendingTagPrefix;
    private string? _pendingTagLocalName;
    private char _attrQuoteChar;
    private int _commentDashCount;
    private int _cdataBracketCount;
    private int _cdataHeaderIndex; // how many chars of "[CDATA[" consumed
    private readonly CharBuffer _entityBuffer = new(16);
    private bool _discardAttrValue; // current attribute value is not materialized (skip mode)
    private bool _piSawQuestion;    // last PI body char was '?'
    // Current attribute's name, resolved as soon as the name ends (null local = not resolved, skip mode)
    private string? _attrPrefix;
    private string? _attrLocal;
    private bool _attrIsXmlns;

    // ── Public API ──

    /// <summary>
    /// Skip mode: the caller is discarding the current subtree (SkipChildren and friends).
    /// Structure is tracked exactly as usual — depth, element stack, namespace scopes,
    /// line/column and the char position all advance identically, so checkpoints taken after
    /// the skip are byte-identical — but text and attribute values are not materialized:
    /// Text nodes carry an empty value and only xmlns declarations are kept as attributes.
    /// Toggle only on a node boundary.
    /// </summary>
    public bool SkipContent { get; set; }

    public XmlNodeKind NodeKind => _nodeKind;
    public string LocalName => _localName ?? "";
    public string? Prefix => _prefix;
    public string? NamespaceUri => _namespaceUri;
    public string? Value => _value;
    public int Depth => _nodeDepth;
    public int AttributeCount => _attributes.Count;
    public int LineNumber => _lineNumber;
    public int ColumnNumber => _columnNumber;
    public bool IsEof => State == ParseState.Done;

    public string? GetAttribute(string localName)
    {
        for (int i = 0; i < _attributes.Count; i++)
            if (_attributes[i].LocalName == localName)
                return _attributes[i].Value;
        return null;
    }

    public string? GetAttribute(string localName, string ns)
    {
        for (int i = 0; i < _attributes.Count; i++)
            if (_attributes[i].LocalName == localName && _attributes[i].NamespaceUri == ns)
                return _attributes[i].Value;
        return null;
    }

    /// <summary>
    /// Feed raw bytes (UTF-8) to the parser.
    /// </summary>
    public void Feed(ReadOnlySpan<byte> data)
    {
        if (data.IsEmpty)
            return;

        if (_incompleteUtf8Len == 0)
        {
            // Common case: decode straight from the caller's buffer, no staging copy.
            DecodeUtf8(data);
            return;
        }

        // A multi-byte char straddles the previous feed boundary: prepend its carried bytes.
        int total = _incompleteUtf8Len + data.Length;
        if (_feedBuffer.Length < total)
            _feedBuffer = new byte[Math.Max(_feedBuffer.Length * 2, total)];
        _incompleteUtf8.AsSpan(0, _incompleteUtf8Len).CopyTo(_feedBuffer);
        data.CopyTo(_feedBuffer.AsSpan(_incompleteUtf8Len));
        _incompleteUtf8Len = 0;
        DecodeUtf8(_feedBuffer.AsSpan(0, total));
    }

    /// <summary>
    /// Signal that no more data will be fed.
    /// </summary>
    public void FeedEof()
    {
        if (_incompleteUtf8Len > 0)
            throw new XmlParseException("Incomplete UTF-8 sequence at end of input");

        // Allow InText at EOF — flush remaining text as a Text node
        // (in skip mode text is not accumulated, so the buffer is empty by design).
        if (State == ParseState.InText && (_buffer.Length > 0 || SkipContent))
        {
            // There's pending text — it will be flushed on the next Read()
            // Mark as Done after that flush
        }
        else if (State != ParseState.Done && State != ParseState.BeforeMarkup && State != ParseState.Initial)
        {
            throw new XmlParseException($"Unexpected end of input in state {State}");
        }

        if (State != ParseState.InText)
            State = ParseState.Done;
    }

    /// <summary>
    /// Attempt to read the next XML node. Returns true if a node was read.
    /// Returns false if more data is needed (call Feed()) or if EOF.
    /// </summary>
    public bool Read()
    {
        // Emit synthetic EndElement for empty elements (e.g. <foo/>)
        if (_emitEndForEmpty)
        {
            _emitEndForEmpty = false;
            _depth--;
            var frame = _elementStack[_elementStack.Count - 1];
            _nodeKind = XmlNodeKind.EndElement;
            _nodeDepth = _depth;
            _localName = frame.LocalName;
            _prefix = frame.Prefix;
            _namespaceUri = frame.NamespaceUri;
            _value = null;
            _attributes.Clear();
            PopNamespaceScope(_depth);
            _elementStack.RemoveAt(_elementStack.Count - 1);
            return true;
        }

        _nodeKind = XmlNodeKind.None;
        _localName = null;
        _prefix = null;
        _namespaceUri = null;
        _value = null;
        // Note: do NOT clear _attributes here — they may be partially
        // built from a previous Read() that returned false mid-tag.
        // _attributes is cleared at the start of each new tag in ParseAfterLessThan.

        while (true)
        {
            if (State == ParseState.Done)
                return false;

            if (State == ParseState.Initial)
            {
                SkipBom();
                if (!_bomSkipped)
                    return false; // need more data before we can skip BOM
                State = ParseState.BeforeMarkup;
            }

            if (!TryParseNext())
                return false;

            if (_nodeKind != XmlNodeKind.None)
                return true;
        }
    }

    // ── UTF-8 decoding ──

    /// <summary>
    /// Decodes <paramref name="src"/> into the char buffer (vectorized). Invalid sequences become
    /// U+FFFD; an incomplete sequence at the very end is carried over to the next Feed().
    /// </summary>
    private void DecodeUtf8(ReadOnlySpan<byte> src)
    {
        // Every UTF-8 byte yields at most one UTF-16 char, so src.Length chars always suffice.
        int maxChars = src.Length;
        int existing = _charEnd - _charStart;
        if (_charEnd + maxChars > _charBuffer.Length)
        {
            // Try compact first
            if (_charStart > 0)
            {
                Array.Copy(_charBuffer, _charStart, _charBuffer, 0, existing);
                _charStart = 0;
                _charEnd = existing;
            }

            // If still not enough, grow
            if (_charEnd + maxChars > _charBuffer.Length)
            {
                int newSize = Math.Max(_charBuffer.Length * 2, existing + maxChars);
                char[] newBuf = new char[newSize];
                Array.Copy(_charBuffer, _charStart, newBuf, 0, existing);
                _charBuffer = newBuf;
                _charStart = 0;
                _charEnd = existing;
            }
        }

        Utf8.ToUtf16(src, _charBuffer.AsSpan(_charEnd), out int bytesRead, out int charsWritten,
            replaceInvalidSequences: true, isFinalBlock: false);
        _charEnd += charsWritten;

        int rest = src.Length - bytesRead; // only an incomplete trailing sequence (1..3 bytes)
        if (rest > 0)
        {
            src.Slice(bytesRead).CopyTo(_incompleteUtf8);
            _incompleteUtf8Len = rest;
        }
    }

    // ── BOM ──

    private void SkipBom()
    {
        if (_bomSkipped) return;
        if (_charEnd - _charStart < 1) return; // no chars yet — defer
        _bomSkipped = true;
        if (_charBuffer[_charStart] == '\uFEFF')
            _charStart++;
    }

    // ── Char helpers ──

    private int CharsAvailable => _charEnd - _charStart;

    private char PeekChar() => _charBuffer[_charStart];

    private char ReadChar()
    {
        char c = _charBuffer[_charStart++];
        if (c == '\n') { _lineNumber++; _columnNumber = 1; }
        else _columnNumber++;
        return c;
    }

    private ReadOnlySpan<char> AvailableChars => new(_charBuffer, _charStart, _charEnd - _charStart);

    /// <summary>
    /// Consumes <paramref name="count"/> chars at once. Line/column end up exactly as if
    /// ReadChar() had been called for each of them (both are part of the checkpoint).
    /// </summary>
    private void Consume(int count)
    {
        var span = new ReadOnlySpan<char>(_charBuffer, _charStart, count);
        int lastNewline = span.LastIndexOf('\n');
        if (lastNewline < 0)
        {
            _columnNumber += count;
        }
        else
        {
            _lineNumber += span.Count('\n');
            _columnNumber = count - lastNewline;
        }
        _charStart += count;
    }

    /// <summary>Consume for spans known to contain no '\n' (names: their stop sets include it).</summary>
    private void ConsumeNoNewline(int count)
    {
        _columnNumber += count;
        _charStart += count;
    }

    private bool TryPeekChar(out char c)
    {
        if (_charStart < _charEnd) { c = _charBuffer[_charStart]; return true; }
        c = default;
        return false;
    }

    private static bool IsNameChar(char c)
    {
        return c != ' ' && c != '\t' && c != '\r' && c != '\n' &&
               c != '/' && c != '>' && c != '=' && c != '<';
    }

    private static bool IsWhitespace(char c)
    {
        return c == ' ' || c == '\t' || c == '\r' || c == '\n';
    }

    // ── Main parse dispatch ──

    private bool TryParseNext()
    {
        if (CharsAvailable == 0) return false;

        switch (State)
        {
            case ParseState.BeforeMarkup:
                return ParseBeforeMarkup();
            case ParseState.InText:
                return ParseText();
            case ParseState.InTextEntityRef:
                return ParseTextEntityRef();
            case ParseState.AfterLessThan:
                return ParseAfterLessThan();
            case ParseState.InStartTagName:
                return ParseStartTagName();
            case ParseState.InStartTagBody:
                return ParseStartTagBody();
            case ParseState.InStartTagSlash:
                return ParseStartTagSlash();
            case ParseState.InEndTagName:
                return ParseEndTagName();
            case ParseState.InEndTagTrailing:
                return ParseEndTagTrailing();
            case ParseState.InAttrName:
                return ParseAttrName();
            case ParseState.InAttrEquals:
                return ParseAttrEquals();
            case ParseState.InAttrValueStart:
                return ParseAttrValueStart();
            case ParseState.InAttrValue:
                return ParseAttrValue();
            case ParseState.InAttrEntityRef:
                return ParseAttrEntityRef();
            case ParseState.InBangMarkup:
                return ParseBangMarkup();
            case ParseState.InCommentDash1:
                return ParseCommentDash1();
            case ParseState.InCommentBody:
                return ParseCommentBody();
            case ParseState.InCDataHeader:
                return ParseCDataHeader();
            case ParseState.InCDataBody:
                return ParseCDataBody();
            case ParseState.InPIName:
                return ParsePIName();
            case ParseState.InPIBody:
                return ParsePIBody();
            default:
                return false;
        }
    }

    // ── Before Markup ──

    private bool ParseBeforeMarkup()
    {
        if (CharsAvailable == 0) return false;
        char c = PeekChar();

        if (c == '<')
        {
            ReadChar();
            State = ParseState.AfterLessThan;
            return ParseAfterLessThan();
        }
        else
        {
            // Text content
            State = ParseState.InText;
            _buffer.Clear();
            return ParseText();
        }
    }

    // ── Text ──

    private bool ParseText()
    {
        while (true)
        {
            var span = AvailableChars;
            int idx = span.IndexOfAny(TextStops);
            if (idx < 0)
            {
                if (!SkipContent)
                    _buffer.Append(span);
                Consume(span.Length);
                // If we're at EOF with pending text, flush it
                // (FeedEof sets State to InText if there's pending text)
                return false;
            }

            if (span[idx] == '<')
            {
                // End of text. Usual case — the whole text is in the char buffer — makes the
                // string straight from it, without going through _buffer.
                if (SkipContent)
                    _value = string.Empty;
                else if (_buffer.Length == 0)
                    _value = idx == 0 ? string.Empty : new string(span.Slice(0, idx));
                else
                {
                    _buffer.Append(span.Slice(0, idx));
                    _value = _buffer.ToString();
                }
                _buffer.Clear();
                Consume(idx);
                State = ParseState.BeforeMarkup;
                _nodeKind = XmlNodeKind.Text;
                _nodeDepth = _depth;
                return true;
            }

            // '&': entity reference. Handled in the loop (not by mutual recursion) so a text
            // with thousands of entities does not grow the stack.
            if (!SkipContent)
                _buffer.Append(span.Slice(0, idx));
            Consume(idx + 1); // text + '&'
            _entityBuffer.Clear();
            State = ParseState.InTextEntityRef;
            if (!ReadEntity(SkipContent ? null : _buffer))
                return false; // need more data, State stays InTextEntityRef
            State = ParseState.InText;
        }
    }

    private bool ParseTextEntityRef()
    {
        if (!ReadEntity(SkipContent ? null : _buffer))
            return false; // need more data, State stays InTextEntityRef
        State = ParseState.InText;
        return ParseText();
    }

    /// <summary>
    /// Reads the rest of an entity reference (after '&amp;') up to and including ';' and appends
    /// its expansion to <paramref name="sink"/>. Unknown entities throw even when the
    /// expansion is dropped (skip mode), so validation does not depend on the mode.
    /// </summary>
    private bool ReadEntity(CharBuffer? sink)
    {
        while (CharsAvailable > 0)
        {
            char c = ReadChar();
            if (c == ';')
            {
                string expansion = ResolveEntity(_entityBuffer.Span);
                sink?.Append(expansion);
                return true;
            }
            _entityBuffer.Append(c);
            if (_entityBuffer.Length > 10)
                throw new XmlParseException($"Entity reference too long: &{_entityBuffer}");
        }
        return false;
    }

    private static string ResolveEntity(ReadOnlySpan<char> name)
    {
        if (name.SequenceEqual("amp")) return "&";
        if (name.SequenceEqual("lt")) return "<";
        if (name.SequenceEqual("gt")) return ">";
        if (name.SequenceEqual("quot")) return "\"";
        if (name.SequenceEqual("apos")) return "'";
        if (name.Length > 1 && name[0] == '#')
        {
            int cp;
            if (name[1] == 'x')
                cp = Convert.ToInt32(name.Slice(2).ToString(), 16);
            else
                cp = int.Parse(name.Slice(1).ToString());
            return char.ConvertFromUtf32(cp);
        }
        throw new XmlParseException($"Unknown entity: &{name.ToString()};");
    }

    // ── After '<' ──

    private bool ParseAfterLessThan()
    {
        if (CharsAvailable == 0) return false; // State already AfterLessThan
        char c = PeekChar();

        if (c == '/')
        {
            ReadChar();
            _nameBuffer.Clear();
            State = ParseState.InEndTagName;
            return ParseEndTagName();
        }
        else if (c == '?')
        {
            ReadChar();
            _nameBuffer.Clear();
            State = ParseState.InPIName;
            return ParsePIName();
        }
        else if (c == '!')
        {
            ReadChar();
            State = ParseState.InBangMarkup;
            return ParseBangMarkup();
        }
        else
        {
            // Start tag
            _nameBuffer.Clear();
            _attributes.Clear();
            State = ParseState.InStartTagName;
            return ParseStartTagName();
        }
    }

    // ── Start tag name ──

    private bool ParseStartTagName()
    {
        var span = AvailableChars;
        int idx = span.IndexOfAny(TagNameStops);
        if (idx < 0)
        {
            _nameBuffer.Append(span);
            ConsumeNoNewline(span.Length);
            return false; // need more data, State stays InStartTagName
        }

        // Name entirely in the char buffer (usual) → look it up in place, no copy.
        ReadOnlySpan<char> name;
        if (_nameBuffer.Length == 0)
            name = span.Slice(0, idx);
        else
        {
            _nameBuffer.Append(span.Slice(0, idx));
            name = _nameBuffer.Span;
        }

        if (name.IsEmpty)
            throw new XmlParseException("Empty element name");
        // Tag name complete, move to body
        _names.Get(name, out _pendingTagPrefix, out string localName);
        _pendingTagLocalName = localName;
        ConsumeNoNewline(idx);
        State = ParseState.InStartTagBody;
        return ParseStartTagBody();
    }

    // ── Start tag body (attributes, '>', '/>') ──

    private bool ParseStartTagBody()
    {
        while (CharsAvailable > 0)
        {
            // Skip whitespace
            while (CharsAvailable > 0 && IsWhitespace(PeekChar()))
                ReadChar();
            if (CharsAvailable == 0) return false; // State stays InStartTagBody

            char c = PeekChar();
            if (c == '>')
            {
                ReadChar();
                _isEmptyElement = false;
                return EmitStartTag(_pendingTagPrefix, _pendingTagLocalName!);
            }
            else if (c == '/')
            {
                ReadChar();
                State = ParseState.InStartTagSlash;
                return ParseStartTagSlash();
            }
            else
            {
                // Start of an attribute name
                _nameBuffer.Clear();
                State = ParseState.InAttrName;
                return ParseAttrName();
            }
        }
        return false;
    }

    private bool ParseStartTagSlash()
    {
        if (CharsAvailable == 0) return false; // State stays InStartTagSlash
        if (PeekChar() != '>') throw new XmlParseException("Expected '>' after '/'");
        ReadChar();
        _isEmptyElement = true;
        return EmitStartTag(_pendingTagPrefix, _pendingTagLocalName!);
    }

    // ── Attribute parsing ──

    private bool ParseAttrName()
    {
        var span = AvailableChars;
        int idx = span.IndexOfAny(AttrNameStops);
        if (idx < 0)
        {
            _nameBuffer.Append(span);
            ConsumeNoNewline(span.Length);
            return false; // State stays InAttrName
        }

        char c = span[idx];
        if (c == '>' || c == '/')
        {
            // Safety: we hit tag close while parsing attr name.
            // This means no '=' follows — treat accumulated text as if
            // we're back in the tag body (attribute-less tag end).
            // Had partial attr name but hit '>' — malformed, but handle gracefully.
            ConsumeNoNewline(idx);
            State = ParseState.InStartTagBody;
            return ParseStartTagBody();
        }

        // '=' or whitespace: name complete
        ReadOnlySpan<char> name;
        if (_nameBuffer.Length == 0)
            name = span.Slice(0, idx);
        else
        {
            _nameBuffer.Append(span.Slice(0, idx));
            name = _nameBuffer.Span;
        }
        if (name.IsEmpty)
            throw new XmlParseException("Empty attribute name");

        _attrIsXmlns = IsXmlnsName(name);
        if (!SkipContent || _attrIsXmlns)
        {
            _names.Get(name, out _attrPrefix, out string attrLocal);
            _attrLocal = attrLocal;
        }
        else
        {
            // Skip mode: the attribute will be dropped, its name is never needed.
            _attrPrefix = null;
            _attrLocal = null;
        }
        ConsumeNoNewline(idx);
        State = ParseState.InAttrEquals;
        return ParseAttrEquals();
    }

    private string AttrDisplayName =>
        _attrLocal == null ? "" : _attrPrefix != null ? _attrPrefix + ":" + _attrLocal : _attrLocal;

    private bool ParseAttrEquals()
    {
        // skip whitespace before '='
        while (CharsAvailable > 0 && IsWhitespace(PeekChar()))
            ReadChar();
        if (CharsAvailable == 0) return false; // State stays InAttrEquals

        if (PeekChar() != '=')
            throw new XmlParseException($"Expected '=' in attribute, got '{PeekChar()}' (U+{(int)PeekChar():X4}) after attr name '{AttrDisplayName}' in tag '{_pendingTagLocalName}' at line {_lineNumber}:{_columnNumber}");
        ReadChar();
        State = ParseState.InAttrValueStart;
        return ParseAttrValueStart();
    }

    private bool ParseAttrValueStart()
    {
        // skip whitespace after '='
        while (CharsAvailable > 0 && IsWhitespace(PeekChar()))
            ReadChar();
        if (CharsAvailable == 0) return false; // State stays InAttrValueStart

        char quote = PeekChar();
        if (quote != '"' && quote != '\'')
            throw new XmlParseException($"Expected quote in attribute value, got '{quote}'");
        ReadChar();
        _attrQuoteChar = quote;
        _valueBuffer.Clear();
        // In skip mode only namespace declarations matter: they change prefix resolution
        // for the rest of the subtree and must stay exact.
        _discardAttrValue = SkipContent && !_attrIsXmlns;
        State = ParseState.InAttrValue;
        return ParseAttrValue();
    }

    private static bool IsXmlnsName(ReadOnlySpan<char> name) =>
        name.StartsWith("xmlns") && (name.Length == 5 || name[5] == ':');

    private bool ParseAttrValue()
    {
        while (true)
        {
            var span = AvailableChars;
            int idx = span.IndexOfAny(_attrQuoteChar, '&');
            if (idx < 0)
            {
                if (!_discardAttrValue)
                    _valueBuffer.Append(span);
                Consume(span.Length);
                return false; // State stays InAttrValue
            }

            if (span[idx] == _attrQuoteChar)
            {
                // Attribute complete
                if (!_discardAttrValue)
                {
                    string value;
                    if (_valueBuffer.Length == 0)
                        value = idx == 0 ? string.Empty : new string(span.Slice(0, idx));
                    else
                    {
                        _valueBuffer.Append(span.Slice(0, idx));
                        value = _valueBuffer.ToString();
                    }
                    _attributes.Add(new AttributeEntry
                    {
                        LocalName = _attrLocal!,
                        Prefix = _attrPrefix,
                        Value = value
                    });
                }
                Consume(idx + 1); // value + closing quote
                // Back to tag body for more attrs or close
                State = ParseState.InStartTagBody;
                return ParseStartTagBody();
            }

            // '&': entity reference, handled in the loop (no mutual recursion).
            if (!_discardAttrValue)
                _valueBuffer.Append(span.Slice(0, idx));
            Consume(idx + 1); // value + '&'
            _entityBuffer.Clear();
            State = ParseState.InAttrEntityRef;
            if (!ReadEntity(_discardAttrValue ? null : _valueBuffer))
                return false; // State stays InAttrEntityRef
            State = ParseState.InAttrValue;
        }
    }

    private bool ParseAttrEntityRef()
    {
        if (!ReadEntity(_discardAttrValue ? null : _valueBuffer))
            return false; // State stays InAttrEntityRef
        State = ParseState.InAttrValue;
        return ParseAttrValue();
    }

    // ── Emit start tag ──

    private bool EmitStartTag(string? prefix, string localName)
    {
        // Process namespace declarations first
        for (int i = 0; i < _attributes.Count; i++)
        {
            var attr = _attributes[i];
            if (attr.Prefix == "xmlns")
            {
                _namespaceBindings.Add(new NamespaceBinding
                {
                    Prefix = attr.LocalName,
                    Uri = attr.Value,
                    ScopeDepth = _depth
                });
            }
            else if (attr.Prefix == null && attr.LocalName == "xmlns")
            {
                _namespaceBindings.Add(new NamespaceBinding
                {
                    Prefix = "",
                    Uri = attr.Value,
                    ScopeDepth = _depth
                });
            }
        }

        // Resolve element namespace
        string? nsUri = ResolveNamespace(prefix ?? "");

        // Resolve attribute namespaces
        for (int i = 0; i < _attributes.Count; i++)
        {
            var attr = _attributes[i];
            if (attr.Prefix != null && attr.Prefix != "xmlns")
            {
                attr.NamespaceUri = ResolveNamespace(attr.Prefix);
                _attributes[i] = attr;
            }
        }

        _elementStack.Add(new ElementFrame
        {
            LocalName = localName,
            Prefix = prefix,
            NamespaceUri = nsUri,
            Depth = _depth
        });

        _nodeKind = XmlNodeKind.Element;
        _nodeDepth = _depth;
        _localName = localName;
        _prefix = prefix;
        _namespaceUri = nsUri;
        _value = null;
        _depth++;
        State = ParseState.BeforeMarkup;

        if (_isEmptyElement)
            _emitEndForEmpty = true;

        return true;
    }

    // ── End tag ──

    private bool ParseEndTagName()
    {
        var span = AvailableChars;
        int idx = span.IndexOfAny(EndTagNameStops);
        if (idx < 0)
        {
            _nameBuffer.Append(span);
            ConsumeNoNewline(span.Length);
            return false; // State stays InEndTagName
        }

        bool close = span[idx] == '>';
        if (close && _nameBuffer.Length == 0)
        {
            // Usual case: compare the name in place, no copy.
            ConsumeNoNewline(idx);
            return FinishEndTag(span.Slice(0, idx));
        }

        _nameBuffer.Append(span.Slice(0, idx));
        ConsumeNoNewline(idx);
        if (close)
            return FinishEndTag(_nameBuffer.Span);

        // Whitespace after tag name — skip trailing
        State = ParseState.InEndTagTrailing;
        return ParseEndTagTrailing();
    }

    private bool ParseEndTagTrailing()
    {
        while (CharsAvailable > 0)
        {
            char c = PeekChar();
            if (IsWhitespace(c))
            {
                ReadChar();
                continue;
            }
            if (c == '>')
            {
                return FinishEndTag(_nameBuffer.Span);
            }
            throw new XmlParseException($"Unexpected character in end tag: '{c}'");
        }
        return false; // State stays InEndTagTrailing
    }

    /// <param name="endTagFull">End tag name — a view into the char buffer or _nameBuffer.</param>
    private bool FinishEndTag(ReadOnlySpan<char> endTagFull)
    {
        ReadChar(); // consume '>'

        _depth--;
        if (_elementStack.Count == 0)
            throw new XmlParseException("End tag without matching start tag");

        var frame = _elementStack[_elementStack.Count - 1];
        _elementStack.RemoveAt(_elementStack.Count - 1);

        int colonPos = endTagFull.IndexOf(':');
        var endLocalName = colonPos >= 0 ? endTagFull.Slice(colonPos + 1) : endTagFull;
        if (!endLocalName.SequenceEqual(frame.LocalName))
            throw new XmlParseException($"End tag '</{endTagFull.ToString()}>' does not match start tag '<{(frame.Prefix != null ? frame.Prefix + ":" : "")}{frame.LocalName}>'");

        _nodeKind = XmlNodeKind.EndElement;
        _nodeDepth = _depth;
        _localName = frame.LocalName;
        _prefix = frame.Prefix;
        _namespaceUri = frame.NamespaceUri;
        _value = null;
        State = _elementStack.Count == 0 && _depth == 0 ? ParseState.Done : ParseState.BeforeMarkup;

        PopNamespaceScope(_depth);
        return true;
    }

    // ── ! markup: comment, CDATA, DOCTYPE ──

    private bool ParseBangMarkup()
    {
        if (CharsAvailable == 0) return false; // State stays InBangMarkup
        char c = PeekChar();

        if (c == '[')
        {
            ReadChar();
            _cdataHeaderIndex = 0;
            State = ParseState.InCDataHeader;
            return ParseCDataHeader();
        }
        else if (c == '-')
        {
            ReadChar();
            State = ParseState.InCommentDash1;
            return ParseCommentDash1();
        }
        else if (c == 'D')
        {
            throw new XmlParseException("DOCTYPE is not supported");
        }
        else
        {
            throw new XmlParseException($"Unexpected character after '<!' : '{c}'");
        }
    }

    // ── Comment: <!-- ... --> ──

    private bool ParseCommentDash1()
    {
        if (CharsAvailable == 0) return false; // State stays InCommentDash1
        char c = ReadChar();
        if (c != '-')
            throw new XmlParseException("Expected '--' after '<!'");
        _commentDashCount = 0;
        State = ParseState.InCommentBody;
        return ParseCommentBody();
    }

    private bool ParseCommentBody()
    {
        while (CharsAvailable > 0)
        {
            char c = ReadChar();
            if (c == '-')
            {
                _commentDashCount++;
            }
            else if (c == '>' && _commentDashCount >= 2)
            {
                _commentDashCount = 0;
                State = ParseState.BeforeMarkup;
                return TryParseNext();
            }
            else
            {
                _commentDashCount = 0;
            }
        }
        return false; // State stays InCommentBody
    }

    // ── CDATA: <![CDATA[ ... ]]> ──

    private static readonly string CDataTag = "CDATA[";

    private bool ParseCDataHeader()
    {
        // We've already consumed '[', now need to consume "CDATA["
        while (CharsAvailable > 0 && _cdataHeaderIndex < CDataTag.Length)
        {
            char c = ReadChar();
            if (c != CDataTag[_cdataHeaderIndex])
                throw new XmlParseException($"Expected '<![CDATA[', got unexpected char '{c}'");
            _cdataHeaderIndex++;
        }
        if (_cdataHeaderIndex < CDataTag.Length)
            return false; // need more data, State stays InCDataHeader

        // Header complete, start reading body
        _buffer.Clear();
        _cdataBracketCount = 0;
        State = ParseState.InCDataBody;
        return ParseCDataBody();
    }

    private bool ParseCDataBody()
    {
        while (CharsAvailable > 0)
        {
            char c = ReadChar();
            if (c == ']')
            {
                _cdataBracketCount++;
            }
            else if (c == '>' && _cdataBracketCount >= 2)
            {
                // Remove trailing "]]" from buffer
                if (_buffer.Length >= 2)
                    _buffer.Length -= 2;
                _nodeKind = XmlNodeKind.CData;
                _nodeDepth = _depth;
                _value = _buffer.ToString();
                State = ParseState.BeforeMarkup;
                return true;
            }
            else
            {
                _cdataBracketCount = 0;
            }
            _buffer.Append(c);
        }
        return false; // State stays InCDataBody
    }

    // ── PI: <?...?> ──

    private bool ParsePIName()
    {
        while (CharsAvailable > 0)
        {
            char c = PeekChar();
            if (c == ' ' || c == '\t' || c == '\r' || c == '\n' || c == '?')
            {
                _piSawQuestion = false;
                State = ParseState.InPIBody;
                return ParsePIBody();
            }
            _nameBuffer.Append(ReadChar());
        }
        return false; // State stays InPIName
    }

    private bool ParsePIBody()
    {
        while (CharsAvailable > 0)
        {
            char c = ReadChar();
            // The '?' is remembered across feeds: "?>" split between two chunks must still close the PI.
            bool closes = _piSawQuestion && c == '>';
            _piSawQuestion = c == '?';
            if (closes)
            {
                if (_nameBuffer.Span.SequenceEqual("xml"))
                    _xmlDeclParsed = true;
                State = ParseState.BeforeMarkup;
                return TryParseNext();
            }
        }
        return false; // State stays InPIBody
    }

    // ── Namespace resolution ──

    private string? ResolveNamespace(string prefix)
    {
        // Search backwards for most recent binding
        for (int i = _namespaceBindings.Count - 1; i >= 0; i--)
        {
            if (_namespaceBindings[i].Prefix == prefix)
                return _namespaceBindings[i].Uri;
        }
        if (prefix == "xml") return "http://www.w3.org/XML/1998/namespace";
        if (prefix == "xmlns") return "http://www.w3.org/2000/xmlns/";
        return prefix.Length == 0 ? null : null; // Unknown prefix
    }

    private void PopNamespaceScope(int depth)
    {
        while (_namespaceBindings.Count > 0 &&
               _namespaceBindings[_namespaceBindings.Count - 1].ScopeDepth >= depth)
        {
            _namespaceBindings.RemoveAt(_namespaceBindings.Count - 1);
        }
    }

    // ── Checkpoint support ──

    /// <summary>
    /// Returns unconsumed chars from the char buffer, re-encoded as UTF-8.
    /// These bytes must be saved and re-fed after restore.
    /// </summary>
    internal byte[] GetUnconsumedBytes()
    {
        int unconsumedChars = _charEnd - _charStart;
        if (unconsumedChars <= 0 && _incompleteUtf8Len == 0)
            return Array.Empty<byte>();

        // Re-encode unconsumed chars back to UTF-8
        byte[] charBytes = unconsumedChars > 0
            ? System.Text.Encoding.UTF8.GetBytes(_charBuffer, _charStart, unconsumedChars)
            : Array.Empty<byte>();

        // The incomplete UTF-8 tail is the LAST thing consumed from the stream,
        // so it must follow the re-encoded unconsumed chars, not precede them.
        if (_incompleteUtf8Len > 0)
        {
            byte[] result = new byte[charBytes.Length + _incompleteUtf8Len];
            Array.Copy(charBytes, 0, result, 0, charBytes.Length);
            Array.Copy(_incompleteUtf8, 0, result, charBytes.Length, _incompleteUtf8Len);
            return result;
        }

        return charBytes;
    }

    internal XmlParserState SaveState()
    {
        var frames = new ElementFrame[_elementStack.Count];
        _elementStack.CopyTo(frames);

        var bindings = new NamespaceBinding[_namespaceBindings.Count];
        _namespaceBindings.CopyTo(bindings);

        byte[] incompleteCopy = new byte[_incompleteUtf8Len];
        if (_incompleteUtf8Len > 0)
            Array.Copy(_incompleteUtf8, 0, incompleteCopy, 0, _incompleteUtf8Len);

        return new XmlParserState
        {
            CurrentState = State,
            Depth = _depth,
            ElementStack = frames,
            NamespaceBindings = bindings,
            PendingText = _buffer.Length > 0 ? _buffer.ToString() : null,
            IncompleteUtf8 = incompleteCopy,
            LineNumber = _lineNumber,
            ColumnNumber = _columnNumber,
            BomSkipped = _bomSkipped,
            XmlDeclParsed = _xmlDeclParsed,
            EmitEndForEmpty = _emitEndForEmpty,
        };
    }

    internal void RestoreState(XmlParserState state)
    {
        State = state.CurrentState;
        _depth = state.Depth;

        _elementStack.Clear();
        _elementStack.AddRange(state.ElementStack);

        _namespaceBindings.Clear();
        _namespaceBindings.AddRange(state.NamespaceBindings);

        _buffer.Clear();
        if (state.PendingText != null)
            _buffer.Append(state.PendingText);

        // The incomplete tail is not restored here: those bytes are already part of
        // PendingDecompressedBytes and arrive via Feed(), which re-establishes
        // _incompleteUtf8 naturally. Restoring it would double-count them.
        _incompleteUtf8Len = 0;

        _lineNumber = state.LineNumber;
        _columnNumber = state.ColumnNumber;
        _bomSkipped = state.BomSkipped;
        _xmlDeclParsed = state.XmlDeclParsed;

        // Reset transient parse state
        _charStart = 0;
        _charEnd = 0;
        _entityBuffer.Clear();
        _emitEndForEmpty = state.EmitEndForEmpty;
        _nodeKind = XmlNodeKind.None;
        _attributes.Clear();
    }
}

/// <summary>
/// Complete serializable state of the XML parser.
/// </summary>
internal class XmlParserState
{
    public ParseState CurrentState;
    public int Depth;
    public ElementFrame[] ElementStack = Array.Empty<ElementFrame>();
    public NamespaceBinding[] NamespaceBindings = Array.Empty<NamespaceBinding>();
    public string? PendingText;
    public byte[] IncompleteUtf8 = Array.Empty<byte>();
    public int LineNumber;
    public int ColumnNumber;
    public bool BomSkipped;
    public bool XmlDeclParsed;
    public bool EmitEndForEmpty;
}
