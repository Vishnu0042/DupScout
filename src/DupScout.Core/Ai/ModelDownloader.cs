using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;

namespace DupScout.Core.Ai;

public enum DownloadFailure { Offline, NotFound, Server, Checksum, Size, LowDiskSpace, DiskError, Blocked, Interrupted, Unknown }

/// <summary>A download that failed, with a category and a message that is meant to be shown to the user as it is.</summary>
public sealed class ModelDownloadException(DownloadFailure kind, string message, Exception? inner = null) : IOException(message, inner)
{
    public DownloadFailure Kind { get; } = kind;
}

/// <summary>What the download is doing now. <see cref="Fraction"/> counts bytes of the whole model (including bytes saved by an earlier attempt), so it never moves backwards.</summary>
public sealed record DownloadProgress(string File, long DoneBytes, long TotalBytes, double BytesPerSecond, string Phase, int Attempt, string? Note = null)
{
    public double Fraction => TotalBytes <= 0 ? 0 : Math.Min(1.0, (double)DoneBytes / TotalBytes);
    public TimeSpan? Remaining => BytesPerSecond > 1 && TotalBytes > DoneBytes ? TimeSpan.FromSeconds((TotalBytes - DoneBytes) / BytesPerSecond) : null;
}

/// <summary>Which addresses a download may use. The production policy accepts only https and the catalogue's hosts (and the content-delivery hosts of those services for redirects).</summary>
public sealed record DownloadPolicy(Func<Uri, bool> AllowStart, Func<Uri, bool> AllowRedirect, int MaxRedirects = 5)
{
    static readonly string[] StartHosts = { "huggingface.co", "github.com" };
    // redirect targets seen in practice: *.hf.co (xet/cdn bridges), cdn-lfs*.huggingface.co, release-assets / objects.githubusercontent.com. Everything is SHA-256 checked anyway.
    static readonly string[] RedirectSuffixes = { "huggingface.co", "hf.co", "github.com", "githubusercontent.com" };
    static bool Https(Uri u) => u.Scheme == Uri.UriSchemeHttps && string.IsNullOrEmpty(u.UserInfo);
    public static bool HostOk(string host, IEnumerable<string> suffixes) => suffixes.Any(s => host.Equals(s, StringComparison.OrdinalIgnoreCase) || host.EndsWith("." + s, StringComparison.OrdinalIgnoreCase));
    public static readonly DownloadPolicy Production = new(
        u => Https(u) && StartHosts.Contains(u.Host, StringComparer.OrdinalIgnoreCase),
        u => Https(u) && HostOk(u.Host, RedirectSuffixes));
    /// <summary>Hosts a catalogue URL may name (also pinned by a test).</summary>
    public static IReadOnlyList<string> CatalogueHosts => StartHosts;
}

/// <summary>Automatic retry with exponential backoff. A stalled connection (no bytes for <see cref="StallTimeout"/>) counts as a failed attempt.</summary>
public sealed record RetryPolicy(int MaxAttempts = 5, TimeSpan? BaseDelay = null, TimeSpan? MaxDelay = null, TimeSpan? StallTimeout = null)
{
    public TimeSpan Base => BaseDelay ?? TimeSpan.FromSeconds(2);
    public TimeSpan Max => MaxDelay ?? TimeSpan.FromSeconds(30);
    public TimeSpan Stall => StallTimeout ?? TimeSpan.FromSeconds(60);
    public TimeSpan DelayBefore(int nextAttempt) => TimeSpan.FromMilliseconds(Math.Min(Max.TotalMilliseconds, Base.TotalMilliseconds * Math.Pow(2, Math.Max(0, nextAttempt - 2))));
}

/// <summary>
/// The ONLY place in DupScout that talks to the network, and only when the user presses Install or Update on a model. It fetches exactly the
/// files listed in <see cref="ModelCatalog"/> over HTTPS (TLS 1.2/1.3, normal certificate checks, redirects followed by hand: https only and only to the allowed hosts),
/// sends nothing about the user, the machine or their photos (no cookies, no identifiers, generic User-Agent), and installs atomically.
/// Robust against bad connections: the free space is checked first (needs the remaining size plus 20 %), a dropped connection is retried with backoff and
/// resumed with an HTTP range request into a <c>.part</c> file inside <c>&lt;models&gt;\&lt;id&gt;.download</c> (never visible as an installed model), every file is
/// size- and SHA-256-checked (a resumed file that fails the check is downloaded once more from the start), and nothing is installed unless all files pass.
/// A test pins this file as the single allowed user of the network APIs.
/// </summary>
public sealed class ModelDownloader
{
    private static readonly HttpClient SharedHttp = Create();
    private static HttpClient Create()
    {
        var handler = new SocketsHttpHandler
        {
            UseCookies = false, AllowAutoRedirect = false, ConnectTimeout = TimeSpan.FromSeconds(20),
            SslOptions = new System.Net.Security.SslClientAuthenticationOptions { EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13 },
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
        };
        var h = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };      // stalls are detected per read, so a slow but moving download is never cut off
        h.DefaultRequestHeaders.UserAgent.ParseAdd("DupScout-model-download");
        return h;
    }

    private readonly ModelStore _store; private readonly DownloadPolicy _policy; private readonly RetryPolicy _retry; private readonly Func<string, long?> _freeSpace; private readonly HttpClient _http;

    public ModelDownloader(ModelStore store) : this(store, null, null, null) { }

    /// <param name="policy">Allowed addresses (default: <see cref="DownloadPolicy.Production"/>).</param>
    /// <param name="retry">Retry settings (default: 5 attempts, 2 s doubling to 30 s, 60 s stall timeout).</param>
    /// <param name="freeSpace">Free bytes on the drive of the given folder, or null when unknown (default: the real drive).</param>
    public ModelDownloader(ModelStore store, DownloadPolicy? policy, RetryPolicy? retry, Func<string, long?>? freeSpace, HttpClient? http = null)
    { _store = store; _policy = policy ?? DownloadPolicy.Production; _retry = retry ?? new RetryPolicy(); _freeSpace = freeSpace ?? DefaultFreeSpace; _http = http ?? SharedHttp; }

    public static long? DefaultFreeSpace(string folder)
    {
        try { var root = Path.GetPathRoot(Path.GetFullPath(folder)); return string.IsNullOrEmpty(root) ? null : new DriveInfo(root).AvailableFreeSpace; }
        catch { return null; }      // network share or unknown drive: skip the check rather than block
    }

    /// <summary>Space that must be free: the bytes still to download plus 20 % headroom.</summary>
    public static long RequiredFreeBytes(long remaining) => (long)Math.Ceiling(remaining * 1.2);

    /// <summary>Simple form kept for callers that only need a fraction.</summary>
    public Task InstallAsync(string id, IProgress<(string File, double Fraction)>? progress, CancellationToken ct)
    {
        var m = ModelCatalog.Find(id) ?? throw new ArgumentException("Unknown model.");
        return InstallAsync(m, progress == null ? null : new Progress<DownloadProgress>(p => progress.Report((p.File, p.Fraction))), ct);
    }

    public async Task InstallAsync(ModelInfo m, IProgress<DownloadProgress>? progress, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        foreach (var f in m.Files)
            if (!Uri.TryCreate(f.Url, UriKind.Absolute, out var u) || !_policy.AllowStart(u))
                throw new ModelDownloadException(DownloadFailure.Blocked, $"{f.Name}: the address is not an allowed download address, so nothing was downloaded.");

        var staging = _store.StagingOf(m.Id);
        // the staging names are predictable: a link planted at one would make the download overwrite what it points to
        if (new DirectoryInfo(staging).LinkTarget != null) _store.DeleteDir(staging);
        foreach (var f in m.Files) { _store.UnlinkFile(Path.Combine(staging, f.Name)); _store.UnlinkFile(PartPath(staging, f)); }
        long total = m.TotalBytes;
        long have = 0;
        foreach (var f in m.Files) have += Math.Min(f.Bytes, SavedBytes(staging, f));
        long remaining = total - have;
        if (remaining > 0 && _freeSpace(_store.Root) is long free && free < RequiredFreeBytes(remaining))
            throw new ModelDownloadException(DownloadFailure.LowDiskSpace,
                $"Not enough free disk space: {Mb(RequiredFreeBytes(remaining))} MB are needed (the {Mb(remaining)} MB to download plus 20 % headroom) but only {Mb(free)} MB are free on that drive. Free some space or move DupScout's data folder, then try again.");

        Directory.CreateDirectory(staging);
        var rep = new Reporter(progress, total, have);
        long doneBefore = 0;
        foreach (var f in m.Files)
        {
            await GetFileAsync(f, staging, doneBefore, rep, ct);
            doneBefore += f.Bytes;
        }
        rep.Phase("Installing", "", true);
        _store.Commit(m, staging);
    }

    private static string PartPath(string staging, ModelFile f) => Path.Combine(staging, f.Name + "." + f.Sha256[..8].ToLowerInvariant() + ".part");
    private static long SavedBytes(string staging, ModelFile f)
    {
        try
        {
            var done = new FileInfo(Path.Combine(staging, f.Name)); if (done.Exists) return done.Length;
            var part = new FileInfo(PartPath(staging, f)); return part.Exists ? part.Length : 0;
        }
        catch { return 0; }
    }
    private static long Mb(long b) => (b + 1048575) / 1048576;

    /// <summary>Throttled, monotonic progress with a smoothed speed.</summary>
    private sealed class Reporter(IProgress<DownloadProgress>? sink, long total, long startBytes)
    {
        private long _done = startBytes, _sessionStart = startBytes; private readonly System.Diagnostics.Stopwatch _sw = System.Diagnostics.Stopwatch.StartNew();
        private long _lastTick = -1000; private double _speed; private long _speedBytes = startBytes; private long _speedTick;
        private string _file = ""; private int _attempt = 1;
        public void File(string f, int attempt) { _file = f; _attempt = attempt; }
        public void SetDone(long done, bool force = false)
        {
            _done = Math.Max(_done, done);      // never backwards: a restarted file re-downloads bytes already counted
            long now = _sw.ElapsedMilliseconds;
            if (now - _speedTick >= 500) { double inst = (_done - _speedBytes) * 1000.0 / Math.Max(1, now - _speedTick); _speed = _speed <= 0 ? inst : _speed * 0.7 + inst * 0.3; _speedBytes = _done; _speedTick = now; }
            if (!force && now - _lastTick < 100) return;
            _lastTick = now; sink?.Report(new DownloadProgress(_file, _done, total, _speed, "Downloading", _attempt));
        }
        public void Phase(string phase, string? note, bool force = false) { _lastTick = _sw.ElapsedMilliseconds; sink?.Report(new DownloadProgress(_file, _done, total, 0, phase, _attempt, note)); }
        public long Done => _done;
    }

    private async Task GetFileAsync(ModelFile f, string staging, long doneBefore, Reporter rep, CancellationToken ct)
    {
        var final = Path.Combine(staging, f.Name); var part = PartPath(staging, f);
        rep.File(f.Name, 1);
        bool freshOnce = false;
        for (int round = 0; round < 2; round++)
        {
            if (File.Exists(final))
            {
                rep.Phase("Verifying", "Checking the part already downloaded...");
                if (await HashMatchesAsync(final, f, ct)) { rep.SetDone(doneBefore + f.Bytes, true); return; }
                Truncate(final);      // damaged leftover: start this file again
            }
            bool resumed = await DownloadWithRetriesAsync(f, part, doneBefore, rep, ct);
            rep.Phase("Verifying", $"Checking {f.Name}...");
            if (new FileInfo(part).Length == f.Bytes && await HashMatchesAsync(part, f, ct))
            {
                File.Move(part, final, overwrite: true);       // inside the staging folder; the model becomes visible only when the whole folder is installed
                rep.SetDone(doneBefore + f.Bytes, true);
                return;
            }
            Truncate(part);
            if (!resumed || freshOnce) throw new ModelDownloadException(DownloadFailure.Checksum, $"{f.Name}: the downloaded file does not match the published checksum, so it was discarded. Try again later or import the files from a folder.");
            freshOnce = true;      // the resumed bytes may have been bad: once more from the start, no resume
            rep.Phase("Downloading", "The saved part did not check out; downloading the file again from the start.");
        }
    }

    private static void Truncate(string path) { using (new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None)) { } }   // truncation, not deletion: the staging folder is removed as a whole by ModelStore

    private static Task<bool> HashMatchesAsync(string path, ModelFile f, CancellationToken ct) => Task.Run(() =>
    {
        if (new FileInfo(path).Length != f.Bytes) return false;
        using var s = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20, FileOptions.SequentialScan);
        using var h = IncrementalHash.CreateHash(HashAlgorithmName.SHA256); var buf = new byte[1 << 20]; int n;
        while ((n = s.Read(buf, 0, buf.Length)) > 0) { ct.ThrowIfCancellationRequested(); h.AppendData(buf, 0, n); }
        return string.Equals(Convert.ToHexString(h.GetHashAndReset()), f.Sha256, StringComparison.OrdinalIgnoreCase);
    }, ct);

    /// <summary>Downloads (or resumes) the file into <paramref name="part"/> until it has all its bytes. Returns true when any bytes came from an earlier attempt or session.</summary>
    private async Task<bool> DownloadWithRetriesAsync(ModelFile f, string part, long doneBefore, Reporter rep, CancellationToken ct)
    {
        bool resumedAny = false; ModelDownloadException? last = null;
        for (int attempt = 1; attempt <= _retry.MaxAttempts; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            if (attempt > 1)
            {
                var delay = _retry.DelayBefore(attempt);
                rep.Phase("Waiting to retry", $"{last?.Message} Trying again in {Math.Max(1, (int)Math.Round(delay.TotalSeconds))} s (attempt {attempt} of {_retry.MaxAttempts}); what was saved so far is kept.");
                await Task.Delay(delay, ct);
            }
            rep.File(f.Name, attempt);
            try
            {
                long existing = File.Exists(part) ? new FileInfo(part).Length : 0;
                if (existing > f.Bytes) { Truncate(part); existing = 0; }
                if (existing > 0) resumedAny = true;
                if (existing == f.Bytes) return resumedAny;
                resumedAny |= await AttemptAsync(f, part, existing, doneBefore, rep, ct);
                if (new FileInfo(part).Length == f.Bytes) return resumedAny;
                last = new ModelDownloadException(DownloadFailure.Interrupted, "The connection closed before the file was complete.");
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (ModelDownloadException e) when (!Retryable(e.Kind)) { throw; }
            catch (ModelDownloadException e) { last = e; }
            catch (Exception e) { last = Classify(e, f); if (!Retryable(last.Kind)) throw last; }
        }
        throw last ?? new ModelDownloadException(DownloadFailure.Unknown, "The download failed.");
    }

    private static bool Retryable(DownloadFailure k) => k is DownloadFailure.Offline or DownloadFailure.Server or DownloadFailure.Interrupted;

    private static ModelDownloadException Classify(Exception e, ModelFile f)
    {
        var host = Uri.TryCreate(f.Url, UriKind.Absolute, out var u) ? u.Host : "the server";
        switch (e)
        {
            case HttpRequestException h when h.HttpRequestError == HttpRequestError.SecureConnectionError || h.InnerException is AuthenticationException:
                return new ModelDownloadException(DownloadFailure.Blocked, $"A secure connection to {host} could not be established or its certificate was not accepted, so nothing was downloaded.", e);
            case HttpRequestException h when h.InnerException is SocketException || h.HttpRequestError is HttpRequestError.NameResolutionError or HttpRequestError.ConnectionError:
                return new ModelDownloadException(DownloadFailure.Offline, $"Cannot reach {host}. Check your internet connection (or firewall) and try again, or import the files from a folder instead.", e);
            case HttpRequestException:
                return new ModelDownloadException(DownloadFailure.Interrupted, $"The connection to {host} failed ({e.Message}).", e);
            case IOException io when IsDiskFull(io):
                return new ModelDownloadException(DownloadFailure.DiskError, "The disk is full: the file could not be written. Free some space and try again.", e);
            case UnauthorizedAccessException:
                return new ModelDownloadException(DownloadFailure.DiskError, "DupScout cannot write to its models folder (access denied).", e);
            case IOException:
                return new ModelDownloadException(DownloadFailure.Interrupted, "The connection was interrupted: " + e.Message, e);
            case OperationCanceledException:
                return new ModelDownloadException(DownloadFailure.Interrupted, $"No data arrived from {host} for a while.", e);
            default:
                return new ModelDownloadException(DownloadFailure.Unknown, e.Message, e);
        }
    }

    private static bool IsDiskFull(IOException e) { int c = e.HResult & 0xFFFF; return c == 0x70 || c == 0x27; }      // ERROR_DISK_FULL, ERROR_HANDLE_DISK_FULL

    /// <summary>One request. Returns whether the response continued an earlier partial file.</summary>
    private async Task<bool> AttemptAsync(ModelFile f, string part, long existing, long doneBefore, Reporter rep, CancellationToken ct)
    {
        using var stall = CancellationTokenSource.CreateLinkedTokenSource(ct);
        stall.CancelAfter(_retry.Stall);
        using var resp = await SendFollowingAsync(new Uri(f.Url), existing > 0 ? existing : null, stall.Token);
        var code = (int)resp.StatusCode;
        if (code == 416)       // our range is not satisfiable: the saved part is not usable
        {
            Truncate(part);
            throw new ModelDownloadException(DownloadFailure.Interrupted, "The server did not accept the resume request; starting the file again.");
        }
        if (code is 404 or 410) throw new ModelDownloadException(DownloadFailure.NotFound, $"{f.Name} was not found on the server (HTTP {code}). The model may have moved; update DupScout or import the files from a folder.");
        if (code is 401 or 403) throw new ModelDownloadException(DownloadFailure.Blocked, $"The server refused the download of {f.Name} (HTTP {code}).");
        if (code is 408 or 429 or >= 500) throw new ModelDownloadException(DownloadFailure.Server, $"The server is busy or unavailable (HTTP {code}).");
        if (!resp.IsSuccessStatusCode) throw new ModelDownloadException(DownloadFailure.Unknown, $"Unexpected answer from the server (HTTP {code}).");

        bool resumed = false;
        if (code == 206)
        {
            var cr = resp.Content.Headers.ContentRange;
            if (cr?.From != existing || (cr.Length is long len && len != f.Bytes))
            {
                Truncate(part);
                throw new ModelDownloadException(DownloadFailure.Interrupted, "The server answered the resume request with a different range; starting the file again.");
            }
            resumed = true;
        }
        else
        {
            if (resp.Content.Headers.ContentLength is long cl && cl != f.Bytes)
                throw new ModelDownloadException(DownloadFailure.Size, $"{f.Name}: the server offers {cl:N0} bytes but the catalogue expects {f.Bytes:N0}. The model may have changed; update DupScout or import the files from a folder.");
            existing = 0;      // the server ignored the range: the whole file comes again
        }

        await using var src = await resp.Content.ReadAsStreamAsync(stall.Token);
        await using var o = new FileStream(part, existing > 0 ? FileMode.Open : FileMode.Create, FileAccess.Write, FileShare.None, 1 << 16, FileOptions.Asynchronous);
        o.SetLength(existing); o.Seek(existing, SeekOrigin.Begin);
        var buf = new byte[1 << 16]; long written = existing; int n;
        rep.SetDone(doneBefore + written, true);
        while (true)
        {
            n = await src.ReadAsync(buf.AsMemory(), stall.Token);
            if (n <= 0) break;
            stall.CancelAfter(_retry.Stall);      // data is flowing: restart the stall timer
            if (written + n > f.Bytes) { await o.FlushAsync(ct); throw new ModelDownloadException(DownloadFailure.Size, $"{f.Name}: the server sent more data than the catalogue expects; the download was stopped."); }
            await o.WriteAsync(buf.AsMemory(0, n), ct); written += n;
            rep.SetDone(doneBefore + written);
        }
        await o.FlushAsync(ct);
        rep.SetDone(doneBefore + written, true);
        return resumed;
    }

    /// <summary>GET with an optional range, following redirects by hand: at most <see cref="DownloadPolicy.MaxRedirects"/>, https only, only to allowed hosts (anything else is refused).</summary>
    private async Task<HttpResponseMessage> SendFollowingAsync(Uri start, long? rangeFrom, CancellationToken ct)
    {
        var uri = start;
        for (int hop = 0; ; hop++)
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, uri);
            if (rangeFrom is long r) req.Headers.Range = new System.Net.Http.Headers.RangeHeaderValue(r, null);
            var resp = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
            if ((int)resp.StatusCode is 301 or 302 or 303 or 307 or 308)
            {
                var loc = resp.Headers.Location; resp.Dispose();
                if (loc == null) throw new ModelDownloadException(DownloadFailure.Blocked, "The server sent a redirect without a target.");
                var next = loc.IsAbsoluteUri ? loc : new Uri(uri, loc);
                if (hop >= _policy.MaxRedirects) throw new ModelDownloadException(DownloadFailure.Blocked, "Too many redirects; the download was stopped.");
                if (!_policy.AllowRedirect(next)) throw new ModelDownloadException(DownloadFailure.Blocked, $"The download was redirected to {next.Host}, which is not an allowed download host, so it was refused.");
                uri = next; continue;
            }
            return resp;
        }
    }
}
