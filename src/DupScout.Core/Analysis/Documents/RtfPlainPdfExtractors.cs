using System.Runtime.ExceptionServices;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Text;
using UglyToad.PdfPig;
using UglyToad.PdfPig.Exceptions;
using UglyToad.PdfPig.Filters;
using UglyToad.PdfPig.Tokens;

namespace DupScout.Core.Analysis.Documents;

internal static class Codepages
{
    static Codepages() { Encoding.RegisterProvider(CodePagesEncodingProvider.Instance); }
    public static Encoding Get(int cp)
    {
        try { return Encoding.GetEncoding(cp); } catch (Exception) { return Encoding.Latin1; }
    }
    public static Encoding SystemAnsi() => Get(System.Globalization.CultureInfo.CurrentCulture.TextInfo.ANSICodePage);

    /// <summary>Reads at most <see cref="DocLimits.MaxTextBytes"/> bytes; sets sink.InputCut when the file is longer.</summary>
    public static byte[] ReadCapped(Stream file, TextSink sink)
    {
        var buf = new byte[(int)Math.Min(file.Length, DocLimits.MaxTextBytes)];
        file.ReadExactly(buf);
        if (file.Length > buf.Length) sink.InputCut = true;
        return buf;
    }
}

/// <summary>TXT / CSV / MD: BOM, strict UTF-8, UTF-16 heuristic, else system ANSI code page.</summary>
internal sealed class PlainTextExtractor : ITextExtractor
{
    public PlainTextExtractor(string format) { FormatName = format; }
    public string FormatName { get; }
    public bool Extract(Stream file, TextSink sink)
    {
        var buf = Codepages.ReadCapped(file, sink);
        int n = buf.Length;
        if (sink.InputCut) { while (n > 0 && (buf[n - 1] & 0xC0) == 0x80) n--; if (n > 0) n--; }   // do not end inside a UTF-8 sequence
        var enc = Detect(buf.AsSpan(0, n), out int skip);
        sink.Append(enc.GetString(buf, skip, n - skip));
        return true;
    }

    private static Encoding Detect(ReadOnlySpan<byte> b, out int skip)
    {
        skip = 0;
        if (b.Length >= 4 && b[0] == 0xFF && b[1] == 0xFE && b[2] == 0 && b[3] == 0) { skip = 4; return new UTF32Encoding(false, false); }
        if (b.Length >= 4 && b[0] == 0 && b[1] == 0 && b[2] == 0xFE && b[3] == 0xFF) { skip = 4; return new UTF32Encoding(true, false); }
        if (b.Length >= 3 && b[0] == 0xEF && b[1] == 0xBB && b[2] == 0xBF) { skip = 3; return new UTF8Encoding(false); }
        if (b.Length >= 2 && b[0] == 0xFF && b[1] == 0xFE) { skip = 2; return new UnicodeEncoding(false, false); }
        if (b.Length >= 2 && b[0] == 0xFE && b[1] == 0xFF) { skip = 2; return new UnicodeEncoding(true, false); }
        try { new UTF8Encoding(false, true).GetCharCount(b); return new UTF8Encoding(false); } catch (ArgumentException) { }
        int probe = Math.Min(b.Length, 4096), even = 0, odd = 0;
        for (int i = 0; i + 1 < probe; i += 2) { if (b[i] == 0) even++; if (b[i + 1] == 0) odd++; }
        if (probe >= 8 && odd > probe / 4 && even == 0) return new UnicodeEncoding(false, false);
        if (probe >= 8 && even > probe / 4 && odd == 0) return new UnicodeEncoding(true, false);
        return Codepages.SystemAnsi();
    }
}

/// <summary>Own RTF reader: groups, destinations to ignore, control words, \uN with \ucN fallback skipping, \'hh in the document code page.</summary>
internal sealed class RtfExtractor : ITextExtractor
{
    public string FormatName => "RTF";
    private static readonly HashSet<string> IgnoredDest = new(StringComparer.Ordinal)
    { "fonttbl","colortbl","stylesheet","info","pict","object","listtable","listoverridetable","themedata","colorschememapping","datastore",
      "latentstyles","rsidtbl","generator","xmlnstbl","fldinst","header","footer","headerl","headerr","headerf","footerl","footerr","footerf",
      "private","revtbl","filetbl","template","mmathPr","pgptbl","falt","panose","bkmkstart","bkmkend","shpinst" };

    public bool Extract(Stream file, TextSink sink)
    {
        var d = Codepages.ReadCapped(file, sink);
        if (d.Length < 6 || d[0] != '{' || d[1] != '\\' || d[2] != 'r' || d[3] != 't' || d[4] != 'f') return false;
        Encoding enc = Codepages.Get(1252);
        var pending = new List<byte>();
        var stack = new Stack<(bool ign, int uc)>();
        bool ign = false; int uc = 1, skip = 0, i = 0;
        void Flush() { if (pending.Count > 0) { if (!ign) sink.Append(enc.GetString(pending.ToArray())); pending.Clear(); } }
        while (i < d.Length && !sink.Full)
        {
            if ((i & 0xFFFF) == 0) sink.Check();
            byte b = d[i++];
            switch (b)
            {
                case (byte)'{': Flush(); stack.Push((ign, uc)); if (stack.Count > 1000) return false; break;
                case (byte)'}': Flush(); if (stack.Count > 0) (ign, uc) = stack.Pop(); break;
                case (byte)'\r': case (byte)'\n': break;
                case (byte)'\\':
                    {
                        if (i >= d.Length) break;
                        byte c = d[i++];
                        if (c is >= (byte)'a' and <= (byte)'z' or >= (byte)'A' and <= (byte)'Z')
                        {
                            int st = i - 1;
                            while (i < d.Length && d[i] is >= (byte)'a' and <= (byte)'z' or >= (byte)'A' and <= (byte)'Z') i++;
                            var word = Encoding.ASCII.GetString(d, st, Math.Min(i - st, 32));
                            int sign = 1, val = 0; bool hasVal = false;
                            if (i < d.Length && d[i] == '-') { sign = -1; i++; }
                            while (i < d.Length && d[i] is >= (byte)'0' and <= (byte)'9') { hasVal = true; if (val < 100000000) val = val * 10 + (d[i] - '0'); i++; }
                            if (i < d.Length && d[i] == ' ') i++;                   // single space delimiter belongs to the control word
                            int p = sign * val;
                            Flush();
                            switch (word)
                            {
                                case "par": case "line": case "sect": case "page": case "row": case "column":
                                    if (!ign) sink.Break(); break;
                                case "cell": case "tab": case "emspace": case "enspace":
                                    if (!ign) sink.Space(); break;
                                case "u":
                                    if (!ign && hasVal) sink.Append((char)(ushort)(short)p);
                                    skip = uc; break;
                                case "uc": if (hasVal) uc = Math.Clamp(p, 0, 16); break;
                                case "ansicpg": if (hasVal) enc = Codepages.Get(p); break;
                                case "bin": if (hasVal) i = (int)Math.Min((long)d.Length, (long)i + Math.Max(0, p)); break;
                                default: if (IgnoredDest.Contains(word)) ign = true; break;
                            }
                        }
                        else if (c == '\'')
                        {
                            if (i + 1 >= d.Length) { i = d.Length; break; }
                            int hv = (Hex(d[i]) << 4) | Hex(d[i + 1]); i += 2;
                            if (skip > 0) skip--; else if (!ign) pending.Add((byte)hv);
                        }
                        else
                        {
                            Flush();
                            if (c == '*') ign = true;
                            else if (c is (byte)'\\' or (byte)'{' or (byte)'}') { if (skip > 0) skip--; else if (!ign) sink.Append((char)c); }
                            else if (c is (byte)'~' or (byte)'\r' or (byte)'\n') { if (!ign) sink.Space(); }
                        }
                        break;
                    }
                default:
                    if (skip > 0) { skip--; break; }
                    if (!ign) { if (b >= 0x80) pending.Add(b); else { Flush(); sink.Append((char)b); } }
                    break;
            }
        }
        Flush();
        return true;
    }

    private static int Hex(int c) => c is >= '0' and <= '9' ? c - '0' : c is >= 'a' and <= 'f' ? c - 'a' + 10 : c is >= 'A' and <= 'F' ? c - 'A' + 10 : 0;
}

/// <summary>
/// Bounds what PdfPig decompresses (it has no limit of its own): the size of each decoded stream and of all of them together.
/// It cannot bound the time spent on a page: PdfPig asks for filters once per compressed stream and then reuses the decoded bytes, so forms
/// that draw forms give no opportunity to stop in between.
/// </summary>
internal sealed class BoundedPdfFilters(TextSink sink) : IFilterProvider
{
    private const long MaxStreamDecoded = 128L << 20;    // one stream after one filter (parsed, it takes many times that)
    private const long MaxAllDecoded = 1L << 30;         // all decoded streams of a document together
    private readonly IFilterProvider _inner = DefaultFilterProvider.Instance;
    private long _all;
    private TextSink Sink => sink;

    public IReadOnlyList<IFilter> GetFilters(DictionaryToken dictionary) => Wrap(_inner.GetFilters(dictionary));
    public IReadOnlyList<IFilter> GetNamedFilters(IReadOnlyList<NameToken> names) => Wrap(_inner.GetNamedFilters(names));
    public IReadOnlyList<IFilter> GetAllFilters() => _inner.GetAllFilters();

    private IReadOnlyList<IFilter> Wrap(IReadOnlyList<IFilter> filters)
    {
        sink.Check();
        return filters.Select(f => (IFilter)new Bounded(f, this)).ToList();
    }

    private void Count(long bytes)
    {
        if (bytes > MaxStreamDecoded || (_all += bytes) > MaxAllDecoded) Refuse("PDF streams decode to too much data");
    }

    private void Refuse(string why)
    {
        sink.InputCut = true;       // in case the library swallows the exception and goes on: the text must not count as complete
        throw new InvalidDataException(why);
    }

    private sealed class Bounded(IFilter inner, BoundedPdfFilters owner) : IFilter
    {
        public bool IsSupported => inner.IsSupported;

        public Memory<byte> Decode(Memory<byte> input, DictionaryToken dictionary, IFilterProvider provider, int index)
        {
            owner.Sink.Check();
            // measure first where the output can be many times the input, so a bomb is never built
            long expected = inner.GetType().Name switch { "FlateFilter" => Inflated(input), "RunLengthFilter" => RunLength(input.Span), "LzwFilter" => LzwLength(input.Span), _ => 0 };
            if (expected > MaxStreamDecoded) owner.Refuse("PDF streams decode to too much data");
            var output = inner.Decode(input, dictionary, provider, index);
            owner.Count(output.Length);
            return output;
        }
    }

    private static long Inflated(Memory<byte> input)
    {
        if (input.Length <= 2 || !MemoryMarshal.TryGetArray<byte>(input, out var a)) return 0;
        long total = 0; var buffer = new byte[65536];
        try
        {
            using var inflate = new DeflateStream(new MemoryStream(a.Array!, a.Offset + 2, a.Count - 2, false), CompressionMode.Decompress);   // after the zlib header
            int r;
            while (total <= MaxStreamDecoded && (r = inflate.Read(buffer)) > 0) total += r;
        }
        catch (InvalidDataException) { }       // damaged: PdfPig gets no further than this either
        return total;
    }

    private static long RunLength(ReadOnlySpan<byte> b)
    {
        long total = 0;
        for (int i = 0; i < b.Length && b[i] != 128;)
            if (b[i] < 128) { total += b[i] + 1; i += b[i] + 2; } else { total += 257 - b[i]; i += 2; }
        return total;
    }

    /// <summary>The decoded length of LZW data: only the length of each dictionary entry is tracked.</summary>
    private static long LzwLength(ReadOnlySpan<byte> b)
    {
        var length = new int[4096];
        for (int i = 0; i < 256; i++) length[i] = 1;
        long total = 0, bits = 0; int have = 0, size = 9, next = 258, previous = -1;
        foreach (var x in b)
        {
            bits = (bits << 8 | x) & 0xFFFFFF; have += 8;
            while (have >= size)
            {
                int code = (int)(bits >> (have - size)) & ((1 << size) - 1); have -= size;
                if (code == 256) { size = 9; next = 258; previous = -1; continue; }
                if (code == 257 || total > MaxStreamDecoded) return total;
                if (previous >= 0 && next < 4096) { length[next] = length[previous] + 1; next++; }
                total += length[code];
                previous = code;
                if (next + 1 >= 1 << size && size < 12) size++;
            }
        }
        return total;
    }
}

/// <summary>PDF text via PdfPig (pure managed). Encrypted / unreadable => false.</summary>
internal sealed class PdfExtractor : ITextExtractor
{
    public string FormatName => "PDF";

    // One page is read inside the library, which offers no way to stop it. So the parse runs on a thread of its own that is given up on at the deadline or when the
    // scan is stopped. It cannot be ended: it runs on, at low priority, until it finishes or the app closes, and only a few such threads are ever allowed.
    private const int MaxThreads = 4;
    private static readonly SemaphoreSlim _threads = new(MaxThreads);
    private static int _givenUp;

    public bool Extract(Stream file, TextSink sink)
    {
        if (file.Length > DocLimits.MaxPdfBytes) return false;
        while (!_threads.Wait(50, sink.Token))          // released by each thread when it ends, so no more than a few ever exist
            if (Volatile.Read(ref _givenUp) >= MaxThreads || sink.TimeLeft <= TimeSpan.Zero) throw new ParserBusyException();
        Thread thread; TextSink own; bool parsed = false; ExceptionDispatchInfo? error = null;
        int state = 0;                                  // 0 running, 1 finished, 2 given up
        try
        {
            var copy = new MemoryStream((int)file.Length);      // the caller closes its file when this returns; the thread may still be reading
            file.CopyTo(copy); copy.Position = 0;
            var mine = own = sink.Detached();
            thread = new Thread(() =>
            {
                try { parsed = Parse(copy, mine); }
                catch (Exception ex) { error = ExceptionDispatchInfo.Capture(ex); }
                if (Interlocked.Exchange(ref state, 1) == 2) Interlocked.Decrement(ref _givenUp);
                _threads.Release();
            }) { IsBackground = true, Priority = ThreadPriority.BelowNormal, Name = "DupScout PDF" };
            thread.Start();
        }
        catch { _threads.Release(); throw; }
        try
        {
            while (!thread.Join(50))
            {
                sink.Token.ThrowIfCancellationRequested();
                if (own.TimeLeft <= TimeSpan.Zero) throw new TimeoutException("document extraction deadline exceeded");
            }
        }
        catch
        {
            if (Interlocked.CompareExchange(ref state, 2, 0) == 0) Interlocked.Increment(ref _givenUp);
            throw;
        }
        error?.Throw();
        if (parsed) sink.Take(own);
        return parsed;
    }

    private static bool Parse(Stream file, TextSink sink)
    {
        try
        {
            using var doc = PdfDocument.Open(file, new ParsingOptions { UseLenientParsing = true, SkipMissingFonts = true, FilterProvider = new BoundedPdfFilters(sink) });
            int pages = Math.Min(doc.NumberOfPages, DocLimits.MaxPdfPages);
            if (doc.NumberOfPages > pages) sink.InputCut = true;
            for (int i = 1; i <= pages && !sink.Full; i++)
            {
                sink.Check();
                double lastBottom = double.NaN;
                foreach (var w in doc.GetPage(i).GetWords())
                {
                    var bb = w.BoundingBox;
                    if (!double.IsNaN(lastBottom) && Math.Abs(bb.Bottom - lastBottom) > bb.Height * 0.5) sink.Break(); else sink.Space();
                    lastBottom = bb.Bottom; sink.Append(w.Text);
                }
                sink.Break();
            }
            sink.Pages = doc.NumberOfPages;
            return true;
        }
        catch (PdfDocumentEncryptedException) { return false; }
    }
}
