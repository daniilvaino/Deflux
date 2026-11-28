using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using Deflux.Core;
using Deflux.Core.Xml;
using Deflux.Ods;
using Deflux.Tests.Fixtures;
using Xunit;

namespace Deflux.Tests;

/// <summary>
/// Skip mode (SkipChildren / SkipToEndElement) must not change anything observable after the
/// skip: same nodes, same parser state (that state goes into checkpoints). And cancellation
/// must stop long passes without leaving half-built results behind.
/// </summary>
public class SkipAndCancellationTests
{
    // Everything that could trip a fast path: entities in text and attributes, both quote kinds,
    // newlines inside text and attribute values (line/column are checkpointed), namespace
    // declarations inside the skipped subtree, CDATA, comments, empty elements, multi-byte UTF-8.
    private const string Xml =
        "<?xml version=\"1.0\" encoding=\"UTF-8\"?>\n" +
        "<root xmlns=\"urn:default\" xmlns:a=\"urn:a\">\n" +
        "  <skip a:x=\"1&amp;2\" y='q\"&#x41;&#1046;' z=\"multi\nline\">text &lt; more\nline" +
        "<a:inner xmlns:b=\"urn:b\" b:z=\"v\r\nw\"><![CDATA[cdata <not a tag>]]>Привет, мир &gt; 😀</a:inner>" +
        "<!-- comment --><e/><b:deep xmlns:b=\"urn:b2\"><b:x b:attr=\"Ж\">ж</b:x></b:deep></skip>\n" +
        "  <after a:k=\"v&quot;\" plain=\"p\">tail Ω</after>\n" +
        "  <a:second><e2 attr='x'/></a:second>\n" +
        "</root>";

    private sealed record Node(XmlNodeKind Kind, string Name, string? Ns, int Depth, string? Value, string? Attrs);

    /// <summary>Feeds <see cref="Xml"/> in chunks of a fixed size, on demand.</summary>
    private sealed class Driver
    {
        private readonly byte[] _data = Encoding.UTF8.GetBytes(Xml);
        private readonly int _chunk;
        private int _pos;
        public readonly MinimalXmlParser Parser = new();

        public Driver(int chunk) => _chunk = chunk;

        public bool Read()
        {
            while (!Parser.Read())
            {
                if (Parser.IsEof) return false;
                if (_pos >= _data.Length) { Parser.FeedEof(); continue; }
                int n = Math.Min(_chunk, _data.Length - _pos);
                Parser.Feed(_data.AsSpan(_pos, n));
                _pos += n;
            }
            return true;
        }

        public Node Current(bool withContent) => new(
            Parser.NodeKind,
            Parser.LocalName,
            Parser.NamespaceUri,
            Parser.Depth,
            withContent ? Parser.Value : null,
            withContent && Parser.NodeKind == XmlNodeKind.Element
                ? string.Join("|", new[] { "x", "y", "z", "k", "plain", "attr" }.Select(a => a + "=" + Parser.GetAttribute(a)))
                : null);

        public string StateFingerprint()
        {
            var s = Parser.SaveState();
            return string.Join(";",
                s.CurrentState, s.Depth, s.LineNumber, s.ColumnNumber, s.PendingText ?? "<null>",
                string.Join(",", s.ElementStack.Select(f => $"{f.Prefix}:{f.LocalName}@{f.NamespaceUri}/{f.Depth}")),
                string.Join(",", s.NamespaceBindings.Select(b => $"{b.Prefix}={b.Uri}/{b.ScopeDepth}")));
        }
    }

    private static (List<Node> inside, string stateAfter, List<Node> after) Run(int chunk, bool skip)
    {
        var d = new Driver(chunk);
        while (d.Read())
        {
            if (d.Parser.NodeKind == XmlNodeKind.Element && d.Parser.LocalName == "skip")
                break;
        }

        int depth = d.Parser.Depth;
        var inside = new List<Node>();
        d.Parser.SkipContent = skip;
        while (d.Read())
        {
            // Structure (kind/name/ns/depth) must be identical in both modes; content is not compared.
            inside.Add(d.Current(withContent: false));
            if (d.Parser.NodeKind == XmlNodeKind.EndElement && d.Parser.Depth == depth)
                break;
        }
        d.Parser.SkipContent = false;

        string stateAfter = d.StateFingerprint();
        var after = new List<Node>();
        while (d.Read())
            after.Add(d.Current(withContent: true));
        return (inside, stateAfter, after);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(5)]
    [InlineData(7)]
    [InlineData(13)]
    [InlineData(64)]
    [InlineData(100_000)]
    public void SkipMode_LeavesStateAndFollowingNodesIdentical(int chunk)
    {
        var normal = Run(chunk, skip: false);
        var skipped = Run(chunk, skip: true);

        Assert.Equal(normal.inside, skipped.inside);
        Assert.Equal(normal.stateAfter, skipped.stateAfter);
        Assert.Equal(normal.after, skipped.after);
        Assert.Contains(normal.after, n => n.Kind == XmlNodeKind.Text && n.Value == "tail Ω");
        Assert.Contains(normal.after, n => n.Kind == XmlNodeKind.Element && n.Name == "after" && n.Attrs!.Contains("k=v\""));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(3)]
    [InlineData(100_000)]
    public void ChunkSize_DoesNotChangeContent(int chunk)
    {
        // Fast paths (in-place names/values) vs buffered paths (split across feeds) must agree.
        var reference = Run(100_000, skip: false);
        var run = Run(chunk, skip: false);
        Assert.Equal(reference.stateAfter, run.stateAfter);
        Assert.Equal(reference.after, run.after);

        var d = new Driver(chunk);
        var texts = new List<string>();
        while (d.Read())
            if (d.Parser.NodeKind is XmlNodeKind.Text or XmlNodeKind.CData)
                texts.Add(d.Parser.Value!);
        Assert.Contains("text < more\nline", texts);
        Assert.Contains("cdata <not a tag>", texts);
        Assert.Contains("Привет, мир > 😀", texts);
    }

    [Fact]
    public void ScanSheets_PreCancelledToken_Throws_AndNextScanIsComplete()
    {
        var path = TestFixtures.CreateOds(
            ("A", new[] { new[] { "1" } }),
            ("B", new[] { new[] { "2" } }),
            ("C", new[] { new[] { "3" } }));
        try
        {
            using var fs = File.OpenRead(path);
            using var reader = new OdsReader(fs);
            using var cts = new CancellationTokenSource();
            cts.Cancel();

            Assert.ThrowsAny<OperationCanceledException>(() => reader.ScanSheets(cts.Token));

            var sheets = reader.ScanSheets();
            Assert.Equal(new[] { "A", "B", "C" }, sheets.Select(s => s.Name));
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void ScanSheets_CancelledMidway_DoesNotCachePartialList()
    {
        // Sheets big enough to span many 8 KB feeds — cancellation is observed when the reader
        // asks for more input, so a tiny document parsed from a single feed would never see it.
        string[][] Rows(string tag) =>
            Enumerable.Range(0, 3000).Select(i => new[] { tag + i, i.ToString() }).ToArray();
        var path = TestFixtures.CreateOds(("A", Rows("a")), ("B", Rows("b")), ("C", Rows("c")));
        try
        {
            using var fs = File.OpenRead(path);
            using var reader = new OdsReader(fs);
            using var cts = new CancellationTokenSource();
            var progress = new List<double>();

            Assert.ThrowsAny<OperationCanceledException>(() =>
                reader.ScanSheets((i, _) => { if (i == 1) cts.Cancel(); }, progress.Add, cts.Token));

            var sheets = reader.ScanSheets();
            Assert.Equal(3, sheets.Count);
            Assert.All(progress, p => Assert.InRange(p, 0, 1));

            reader.OpenSheet(2);
            Assert.True(reader.ReadRow(out var row));
            Assert.Equal("c0", row.Cells.Span[0].Value);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void ReadRow_HonorsReaderCancellationToken()
    {
        var rows = Enumerable.Range(0, 20_000).Select(i => new[] { "row" + i, i.ToString() }).ToArray();
        var path = TestFixtures.CreateOds(("Big", rows));
        try
        {
            using var fs = File.OpenRead(path);
            using var reader = new OdsReader(fs);
            reader.OpenSheet(0);
            using var cts = new CancellationTokenSource();
            reader.CancellationToken = cts.Token;

            Assert.True(reader.ReadRow(out _));
            cts.Cancel();
            Assert.ThrowsAny<OperationCanceledException>(() => { while (reader.ReadRow(out _)) { } });

            // Reopening with a fresh token works from the start of the sheet.
            reader.CancellationToken = CancellationToken.None;
            reader.OpenSheet(0);
            int n = 0;
            while (reader.ReadRow(out _)) n++;
            Assert.Equal(20_000, n);
        }
        finally { File.Delete(path); }
    }
}
