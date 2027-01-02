using System.IO.Compression;
using System.Text;
using System.Xml;

namespace DupScout.Core.Analysis.Documents;

/// <summary>Hard resource caps shared by every document text extractor.</summary>
internal static class DocLimits
{
    public const int MaxChars = 5_000_000;              // extracted text; the rest is dropped (blob is flagged truncated)
    public const long MaxPartBytes = 64L << 20;         // uncompressed bytes of one zip part (xml / xhtml)
    public const long MaxTotalBytes = 256L << 20;       // uncompressed bytes of all zip parts read for one document
    public const int MaxZipEntries = 20_000;
    public const long MaxZipFileBytes = 2L << 30;
    public const long MaxPdfBytes = 256L << 20;
    public const int MaxPdfPages = 5_000;
    public const long MaxTextBytes = 32L << 20;         // txt/csv/md/rtf bytes read
    public const int MaxRatio = 500;                    // declared uncompressed/compressed ratio guard (deflate cannot exceed ~1030)
    public static readonly TimeSpan Deadline = TimeSpan.FromSeconds(60);
}

/// <summary>Bounded text accumulator. Extractors stop as soon as <see cref="Full"/> is set.</summary>
internal sealed class TextSink
{
    private readonly StringBuilder _sb = new();
    private readonly System.Diagnostics.Stopwatch _clock = System.Diagnostics.Stopwatch.StartNew();
    private readonly CancellationToken _ct;
    private readonly int _max; private readonly bool _breaks;
    public TextSink(CancellationToken ct, int maxChars = DocLimits.MaxChars, bool keepBreaks = false) { _ct = ct; _max = Math.Min(maxChars, DocLimits.MaxChars); _breaks = keepBreaks; }
    /// <summary>How long the extraction may take from when this sink was made.</summary>
    public TimeSpan Limit { get; set; } = DocLimits.Deadline;
    public bool Full { get; private set; }
    public bool InputCut { get; set; }                  // extractor dropped input (byte/page cap)
    public bool Truncated => Full || InputCut;
    public int Pages { get; set; }
    public int Length => _sb.Length;
    public CancellationToken Token => _ct;
    public TimeSpan TimeLeft => Limit - _clock.Elapsed;

    /// <summary>A sink of its own with the same limits, for a parse that runs on another thread and may be given up on.</summary>
    public TextSink Detached() => new(_ct, _max, _breaks) { Limit = Limit };     // its clock starts now: waiting for a parser thread is not the file's fault

    /// <summary>Takes over what a detached sink that has finished collected.</summary>
    public void Take(TextSink finished)
    {
        Append(finished.ToString());
        InputCut |= finished.InputCut;
        Full |= finished.Full;
        Pages = finished.Pages;
    }

    public void Append(ReadOnlySpan<char> s)
    {
        int room = _max - _sb.Length;
        if (s.Length >= room) { _sb.Append(s[..room]); Full = true; return; }
        _sb.Append(s);
    }
    public void Append(char c) { if (_sb.Length >= _max) Full = true; else _sb.Append(c); }
    public void Space() => Append(' ');
    /// <summary>Paragraph / line break: a newline when raw text is wanted (UI preview), otherwise a plain separator.</summary>
    public void Break() { if (!_breaks) Append(' '); else if (_sb.Length > 0 && _sb[^1] != '\n') Append('\n'); }

    /// <summary>Cheap cancellation + deadline check; call between pages / every few thousand nodes.</summary>
    public void Check()
    {
        _ct.ThrowIfCancellationRequested();
        if (_clock.Elapsed > Limit) throw new TimeoutException("document extraction deadline exceeded");
    }
    public override string ToString() => _sb.ToString();
}

/// <summary>Not a fault of this file: other files occupy the parser threads, so it was not read and must be tried again later.</summary>
internal sealed class ParserBusyException() : TimeoutException("earlier documents are still being parsed");

internal interface ITextExtractor
{
    string FormatName { get; }
    /// <summary>Reads the (seekable, read-only) file into the sink. False = not parseable. May throw on corrupt input (caller catches).</summary>
    bool Extract(Stream file, TextSink sink);
}

/// <summary>Read-limited stream: throws once more than the allowed bytes were produced (zip-bomb guard).</summary>
internal sealed class LimitedStream : Stream
{
    private readonly Stream _inner; private long _left; private readonly Action<int>? _onRead;
    public LimitedStream(Stream inner, long limit, Action<int>? onRead = null) { _inner = inner; _left = limit; _onRead = onRead; }
    public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));
    public override int Read(Span<byte> buffer)
    {
        int n = _inner.Read(buffer);
        if (n > 0)
        {
            _left -= n; _onRead?.Invoke(n);
            if (_left < 0) throw new InvalidDataException("entry exceeds uncompressed size cap");
        }
        return n;
    }
    public override bool CanRead => true; public override bool CanSeek => false; public override bool CanWrite => false;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override void Flush() { }
    public override long Seek(long o, SeekOrigin s) => throw new NotSupportedException();
    public override void SetLength(long v) => throw new NotSupportedException();
    public override void Write(byte[] b, int o, int c) => throw new NotSupportedException();
    protected override void Dispose(bool disposing) { if (disposing) _inner.Dispose(); base.Dispose(disposing); }
}

/// <summary>A zip container opened for reading with caps; entries are only ever addressed as dictionary keys, never as paths.</summary>
internal sealed class SafeZip : IDisposable
{
    private readonly ZipArchive _zip;
    private long _total;
    private SafeZip(ZipArchive z) { _zip = z; }

    public static SafeZip? Open(Stream s)
    {
        if (s.Length > DocLimits.MaxZipFileBytes || s.Length < 22) return null;
        try
        {
            var z = new ZipArchive(s, ZipArchiveMode.Read, leaveOpen: true);
            if (z.Entries.Count > DocLimits.MaxZipEntries) { z.Dispose(); return null; }
            return new SafeZip(z);
        }
        catch (InvalidDataException) { return null; }
    }

    public IEnumerable<string> Names => _zip.Entries.Select(e => e.FullName);
    public bool Has(string name) => _zip.GetEntry(name) != null;

    /// <summary>Opens a part for streaming read, or null if missing. Throws InvalidDataException on bomb-like entries.</summary>
    public Stream? Open(string name)
    {
        var e = _zip.GetEntry(name);
        if (e == null) return null;
        if (e.Length > DocLimits.MaxPartBytes) throw new InvalidDataException("part too large");
        if (e.Length > (8L << 20) && e.CompressedLength > 0 && e.Length / e.CompressedLength > DocLimits.MaxRatio)
            throw new InvalidDataException("suspicious compression ratio");
        long budget = DocLimits.MaxTotalBytes - _total;
        if (budget <= 0) throw new InvalidDataException("total uncompressed budget exhausted");
        return new LimitedStream(e.Open(), Math.Min(DocLimits.MaxPartBytes, budget), n => _total += n);
    }

    public void Dispose() => _zip.Dispose();
}

/// <summary>
/// The one XML reader for document parts (scan extraction and preview). It refuses XML that costs far more to read than its size suggests:
/// deep nesting (the reader keeps state for every open element, and building a tree from it takes quadratic time), text cut into very many
/// neighbouring pieces by comments or processing instructions (a tree joins them one at a time: quadratic), and, on request, one item with
/// too many nodes. Real Office, OpenDocument and EPUB files stay far below every limit.
/// </summary>
internal sealed class GuardedXmlReader(XmlReader inner, int maxDepth) : XmlReader
{
    private const long MaxJoinedChars = 64_000_000;     // characters copied while joining neighbouring text pieces, per part
    private long _run, _joined; private int _nodes, _left = int.MaxValue;
    public CancellationToken Cancel { get; set; }

    /// <summary>At most this many further nodes (for one row or one shared string that is about to be loaded into memory).</summary>
    public void AllowNodes(int count) => _left = count;

    public override bool Read()
    {
        if (!inner.Read()) return false;
        if (inner.Depth > maxDepth) throw new InvalidDataException("XML nested too deeply");
        if ((++_nodes & 0xFFF) == 0) Cancel.ThrowIfCancellationRequested();
        if (--_left < 0) throw new InvalidDataException("XML item too large");
        if (inner.NodeType is XmlNodeType.Text or XmlNodeType.Whitespace or XmlNodeType.SignificantWhitespace)
        {
            if (_run > 0 && (_joined += _run) > MaxJoinedChars) throw new InvalidDataException("XML text split into too many pieces");
            _run += inner.Value.Length;
        }
        else _run = 0;
        return true;
    }

    public override int AttributeCount => inner.AttributeCount;
    public override string BaseURI => inner.BaseURI;
    public override int Depth => inner.Depth;
    public override bool EOF => inner.EOF;
    public override bool IsEmptyElement => inner.IsEmptyElement;
    public override string LocalName => inner.LocalName;
    public override string NamespaceURI => inner.NamespaceURI;
    public override XmlNameTable NameTable => inner.NameTable;
    public override XmlNodeType NodeType => inner.NodeType;
    public override string Prefix => inner.Prefix;
    public override ReadState ReadState => inner.ReadState;
    public override string Value => inner.Value;
    public override string GetAttribute(int i) => inner.GetAttribute(i);
    public override string? GetAttribute(string name) => inner.GetAttribute(name);
    public override string? GetAttribute(string name, string? ns) => inner.GetAttribute(name, ns);
    public override string? LookupNamespace(string prefix) => inner.LookupNamespace(prefix);
    public override bool MoveToAttribute(string name) => inner.MoveToAttribute(name);
    public override bool MoveToAttribute(string name, string? ns) => inner.MoveToAttribute(name, ns);
    public override bool MoveToElement() => inner.MoveToElement();
    public override bool MoveToFirstAttribute() => inner.MoveToFirstAttribute();
    public override bool MoveToNextAttribute() => inner.MoveToNextAttribute();
    public override bool ReadAttributeValue() => inner.ReadAttributeValue();
    public override void ResolveEntity() => inner.ResolveEntity();
    protected override void Dispose(bool disposing) { if (disposing) inner.Dispose(); }
}

internal static class Xml
{
    public const int MaxDepth = 256;

    /// <summary>DTDs are prohibited outright (XXE / entity bombs => XmlException => document skipped); no resolver.</summary>
    public static GuardedXmlReader Create(Stream s, int maxDepth = MaxDepth) => new(XmlReader.Create(s, new XmlReaderSettings
    {
        DtdProcessing = DtdProcessing.Prohibit,
        XmlResolver = null,
        MaxCharactersFromEntities = 0,
        MaxCharactersInDocument = DocLimits.MaxPartBytes,
        CheckCharacters = false,
        IgnoreComments = true,
        IgnoreProcessingInstructions = true,
        CloseInput = false,
    }), maxDepth);

    /// <summary>
    /// Generic text walker. Text nodes inside <paramref name="textElements"/> (or everywhere when null) are appended;
    /// separators are inserted at <paramref name="breakEnd"/> end-tags and <paramref name="breakStart"/> start-tags.
    /// </summary>
    public static void Walk(Stream s, TextSink sink, ISet<string>? textElements, ISet<string> breakEnd, ISet<string> breakStart, ISet<string>? skip = null)
    {
        using var r = Create(s);
        int inText = 0, skipDepth = -1, n = 0;
        while (!sink.Full && r.Read())
        {
            if ((++n & 0xFFF) == 0) sink.Check();
            switch (r.NodeType)
            {
                case XmlNodeType.Element:
                    if (skipDepth >= 0) { if (!r.IsEmptyElement) skipDepth++; break; }
                    var ln = r.LocalName;
                    if (skip != null && skip.Contains(ln)) { if (!r.IsEmptyElement) skipDepth = 1; break; }
                    if (breakStart.Contains(ln)) { if (ln is "br" or "cr" or "line-break") sink.Break(); else sink.Space(); }
                    if (textElements != null && textElements.Contains(ln) && !r.IsEmptyElement) inText++;
                    break;
                case XmlNodeType.EndElement:
                    if (skipDepth >= 0) { if (--skipDepth == 0) skipDepth = -1; break; }
                    var le = r.LocalName;
                    if (textElements != null && textElements.Contains(le) && inText > 0) inText--;
                    if (breakEnd.Contains(le)) sink.Break();
                    break;
                case XmlNodeType.Text: case XmlNodeType.CDATA: case XmlNodeType.SignificantWhitespace: case XmlNodeType.Whitespace:
                    if (skipDepth < 0 && (textElements == null || inText > 0)) sink.Append(r.Value);
                    break;
            }
        }
    }
}
