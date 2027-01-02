using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Win32.SafeHandles;

namespace DupScout.Core.Ai;

/// <summary>
/// State of one model folder. <see cref="Outdated"/>: installed from an older catalogue entry (a newer version is available). <see cref="Unverified"/>: installed but never
/// hash-checked by this version, or a file's time stamp changed since it was (the models page / indexing verify it once and remember it). <see cref="LastVerifiedUtc"/>: when the hashes last matched.
/// </summary>
public sealed record InstallState(bool Installed, long BytesOnDisk, string? Problem, bool Outdated = false, bool Unverified = false, DateTime? LastVerifiedUtc = null);

public sealed record FileCheck(string Name, bool Exists, bool SizeOk, bool HashOk, string? Problem);
/// <summary>Result of a full hash check of one installed model (what the "Verify files" button shows).</summary>
public sealed record VerifyResult(string ModelId, bool Installed, bool Ok, IReadOnlyList<FileCheck> Files, long BytesChecked, TimeSpan Elapsed)
{
    public string Summary => !Installed ? "Not installed."
        : Ok ? $"All {Files.Count} file{(Files.Count == 1 ? "" : "s")} are intact: size and SHA-256 match the published values ({BytesChecked / 1048576.0:N0} MB checked in {Elapsed.TotalSeconds:0.0} s)."
        : "Problem: " + string.Join("; ", Files.Where(f => f.Problem != null).Select(f => $"{f.Name}: {f.Problem}")) + ". Remove it and install again.";
}

/// <summary>
/// Optional-model folder: <c>&lt;data&gt;\models\&lt;id&gt;\&lt;file&gt;</c>. Install = download with an explicit user click (<see cref="ModelDownloader"/>) or import
/// the files from a folder; either way every file is size- and SHA-256-checked against <see cref="ModelCatalog"/> before it is used, and a
/// failed or interrupted install never leaves a half-written model behind: partial downloads live in <c>&lt;id&gt;.download</c> (never listed as installed, resumable),
/// the model folder only ever appears by one rename of a fully verified folder. Each installed folder carries a small receipt (catalogue fingerprint, sizes, hashes, time stamps)
/// so damage and outdated versions are noticed without re-hashing gigabytes at every start. Remove deletes the folder. Nothing here runs unless the user asks.
/// </summary>
public sealed class ModelStore(string modelsDir)
{
    public string Root => modelsDir;
    public const string ReceiptName = ".dupscout-model.json";

    /// <summary>The only deletion in the AI code: a folder that lies inside the models folder (staging, an installed model). Anything else is refused.</summary>
    public void DeleteDir(string path)
    {
        var full = Inside(path);
        if (!Directory.Exists(full)) return;
        UnlinkInside(full);
        Directory.Delete(full, true);
    }

    private string Inside(string path)
    {
        var root = Path.GetFullPath(modelsDir).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar; var full = Path.GetFullPath(path);
        if (!full.StartsWith(root, StringComparison.OrdinalIgnoreCase) || full.Length <= root.Length) throw new InvalidOperationException("Refusing to delete outside the models folder.");
        return full;
    }

    /// <summary>
    /// Called before a file inside the models folder is written: removes a symbolic link, junction or hard link planted at that name, so the write cannot land on another file.
    /// Only the name is removed, never what it points to; an ordinary file stays (an interrupted download is resumed as before).
    /// </summary>
    internal void UnlinkFile(string path)
    {
        var full = Inside(path);
        if (new FileInfo(full).LinkTarget == null && !HasOtherNames(full)) return;
        if (Directory.Exists(full)) Directory.Delete(full, false); else File.Delete(full);
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetFileInformationByHandle(SafeFileHandle handle, [Out] uint[] information);

    private static bool HasOtherNames(string path)
    {
        if (!File.Exists(path)) return false;
        using var h = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        var info = new uint[13];                                  // BY_HANDLE_FILE_INFORMATION is 13 DWORDs; the 11th is the number of hard links
        return GetFileInformationByHandle(h, info) && info[10] > 1;
    }

    /// <summary>
    /// Removes the LINKS (junctions, symbolic links) found inside a folder that is about to be deleted, as links only: <c>Directory.Delete(recursive)</c> failed with "access denied" on a junction inside the tree, and a delete
    /// must never be able to reach what a link points at. The folder itself being a link is fine (Directory.Delete removes just the link).
    /// </summary>
    private static void UnlinkInside(string dir)
    {
        if ((File.GetAttributes(dir) & FileAttributes.ReparsePoint) != 0) return;
        foreach (var sub in Directory.EnumerateDirectories(dir))
        {
            if ((File.GetAttributes(sub) & FileAttributes.ReparsePoint) != 0) Directory.Delete(sub, false);       // the link only: non-recursive delete of a link never touches its target
            else UnlinkInside(sub);
        }
    }
    public string DirOf(string id) => Path.Combine(modelsDir, id);
    public string PathOf(string id, string file) => Path.Combine(DirOf(id), file);
    /// <summary>Where an interrupted download of a model waits (never counted as installed).</summary>
    public string StagingOf(string id) => DirOf(id) + ".download";

    // ---------------- receipts ----------------
    private sealed record ReceiptFile(string Name, long Bytes, string Sha256, long MTimeTicks);
    private sealed record Receipt(string Id, string Fingerprint, DateTime InstalledUtc, DateTime VerifiedUtc, List<ReceiptFile> Files);
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = false };

    private Receipt? ReadReceipt(string id)
    {
        try
        {
            var p = PathOf(id, ReceiptName); var fi = new FileInfo(p);
            if (!fi.Exists || fi.Length > 1 << 20) return null;      // a receipt is a few hundred bytes
            return Plausible(JsonSerializer.Deserialize<Receipt>(File.ReadAllText(p), Json));
        }
        catch { return null; }
    }

    /// <summary>
    /// A receipt is a convenience (it saves re-hashing), never an authority: a hand-edited, truncated-but-valid or foreign file must not crash the models page or point the checks at other files.
    /// Missing fields, or a file name that is not a plain name (a path, "..", a drive), make the whole receipt count as absent, so the model is simply "not verified yet".
    /// </summary>
    private static Receipt? Plausible(Receipt? r)
    {
        if (r?.Fingerprint == null || r.Files == null) return null;
        foreach (var f in r.Files)
            if (f?.Name is not { Length: > 0 } n || n != Path.GetFileName(n) || n.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || n is "." or "..") return null;
        return r;
    }

    private void WriteReceipt(string dir, ModelInfo m, DateTime installedUtc)
    {
        var files = new List<ReceiptFile>();
        foreach (var f in m.Files) files.Add(new ReceiptFile(f.Name, f.Bytes, f.Sha256.ToLowerInvariant(), File.GetLastWriteTimeUtc(Path.Combine(dir, f.Name)).Ticks));
        UnlinkFile(Path.Combine(dir, ReceiptName));
        File.WriteAllText(Path.Combine(dir, ReceiptName), JsonSerializer.Serialize(new Receipt(m.Id, m.Fingerprint, installedUtc, DateTime.UtcNow, files), Json));
    }

    /// <summary>
    /// The catalogue fingerprint of the files that are actually installed (from the receipt written when they were verified), or, for a model installed by DupScout 5.0 (no receipt yet),
    /// the current catalogue entry, which is what 5.0 verified it against. Null when the model is not installed.
    /// </summary>
    public string? InstalledFingerprint(string id) => ModelCatalog.Find(id) is { } cm ? InstalledFingerprint(cm) : null;

    public string? InstalledFingerprint(ModelInfo m)
    {
        if (!State(m).Installed) return null;
        return ReadReceipt(m.Id)?.Fingerprint ?? m.Fingerprint;
    }

    // ---------------- state ----------------
    public InstallState State(string id, bool verifyHash = false)
    {
        var m = ModelCatalog.Find(id); if (m == null) return new InstallState(false, 0, "unknown model");
        return State(m, verifyHash);
    }

    public InstallState State(ModelInfo m, bool verifyHash = false)
    {
        var rc = ReadReceipt(m.Id);
        bool outdated = rc != null && !string.Equals(rc.Fingerprint, m.Fingerprint, StringComparison.Ordinal);
        long total = 0;
        foreach (var f in m.Files)
        {
            var p = PathOf(m.Id, f.Name);
            var fi = new FileInfo(p);
            // the folder holds an older catalogue version whose files differ from what this version expects: not a damaged model, an update is due
            if (!fi.Exists) return new InstallState(false, total, outdated ? "an older version is installed; install the update" : total > 0 ? $"{f.Name} is missing (incomplete)" : null, outdated);
            if (fi.Length != f.Bytes) return new InstallState(false, total, outdated ? "an older version is installed; install the update" : $"{f.Name} has the wrong size (damaged or incomplete)", outdated);
            if (verifyHash && !HashOk(p, f.Sha256)) return new InstallState(false, total, outdated ? "an older version is installed; install the update" : $"{f.Name} does not match the expected checksum", outdated);
            total += fi.Length;
        }
        bool unverified = rc == null || rc.Files.Any(rf => !File.Exists(PathOf(m.Id, rf.Name)) || File.GetLastWriteTimeUtc(PathOf(m.Id, rf.Name)).Ticks != rf.MTimeTicks);
        return new InstallState(true, total, null, outdated, unverified, rc?.VerifiedUtc);
    }

    public bool IsInstalled(string id) => State(id).Installed;

    /// <summary>
    /// Full hash check of an installed model, one result per file, with progress. A model that passes is receipted (so later start-ups can tell it was not touched). Never changes the model's files.
    /// </summary>
    public VerifyResult Verify(string id, IProgress<double>? progress = null, CancellationToken ct = default)
    {
        var m = ModelCatalog.Find(id) ?? throw new ArgumentException("Unknown model.");
        return Verify(m, progress, ct);
    }

    public VerifyResult Verify(ModelInfo m, IProgress<double>? progress = null, CancellationToken ct = default)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var checks = new List<FileCheck>(); long done = 0, all = m.TotalBytes, checkedBytes = 0;
        if (!Directory.Exists(DirOf(m.Id))) return new VerifyResult(m.Id, false, false, checks, 0, sw.Elapsed);
        foreach (var f in m.Files)
        {
            ct.ThrowIfCancellationRequested();
            var fi = new FileInfo(PathOf(m.Id, f.Name));
            if (!fi.Exists) { checks.Add(new FileCheck(f.Name, false, false, false, "missing")); continue; }
            if (fi.Length != f.Bytes) { checks.Add(new FileCheck(f.Name, true, false, false, $"wrong size ({fi.Length:N0} bytes instead of {f.Bytes:N0}): damaged or incomplete")); done += f.Bytes; continue; }
            var hash = Sha(fi.FullName, ct, n => progress?.Report(Math.Min(1.0, (double)(done + n) / all)));
            done += f.Bytes; checkedBytes += f.Bytes;
            bool ok = string.Equals(hash, f.Sha256, StringComparison.OrdinalIgnoreCase);
            checks.Add(new FileCheck(f.Name, true, true, ok, ok ? null : "checksum differs from the published value: the file is damaged or was replaced"));
        }
        bool installed = checks.All(c => c.Exists), allOk = checks.Count == m.Files.Count && checks.All(c => c.SizeOk && c.HashOk);
        if (allOk) { try { WriteReceipt(DirOf(m.Id), m, ReadReceipt(m.Id)?.InstalledUtc ?? DateTime.UtcNow); } catch { /* read-only folder: the result is still valid */ } }
        else if (installed) { try { File.Delete(PathOf(m.Id, ReceiptName)); } catch { } }      // a failed check must not leave the old receipt behind: the model stays "not verified" and is not trusted again by a later start-up
        progress?.Report(1.0);
        return new VerifyResult(m.Id, installed, allOk, checks, checkedBytes, sw.Elapsed);
    }

    /// <summary>Models that are installed but have no up-to-date hash check (DupScout 5.0 installs, or a file time stamp changed): the ones worth verifying before use.</summary>
    public IReadOnlyList<ModelInfo> NeedingVerification() => ModelCatalog.All.Where(m => { var s = State(m); return s.Installed && s.Unverified; }).ToList();

    /// <summary>Cheap check of every catalogued model (sizes, receipts): which installed models look damaged or incomplete. No hashing.</summary>
    public IReadOnlyList<(string Id, string Problem)> QuickCheckAll()
    {
        var l = new List<(string, string)>();
        foreach (var m in ModelCatalog.All) { var s = State(m); if (!s.Installed && s.Problem != null) l.Add((m.Id, s.Problem)); }
        return l;
    }

    /// <summary>Models of DupScout 3.x that 4.0 replaced (CLIP B/32 by SigLIP 2, YOLOX-S by YOLOX-M). Their folders are left alone; the models page may offer to remove them.</summary>
    public static readonly IReadOnlyList<string> LegacyIds = new[] { "clip-b32", "yolox-s" };
    public IReadOnlyList<(string Id, long Bytes)> LegacyInstalled() =>
        LegacyIds.Where(id => Directory.Exists(DirOf(id))).Select(id => (id, Directory.EnumerateFiles(DirOf(id), "*", SearchOption.AllDirectories).Sum(f => new FileInfo(f).Length))).ToList();
    public void RemoveLegacy() { foreach (var id in LegacyIds) { var d = DirOf(id); if (Directory.Exists(d)) DeleteDir(d); } }

    public static bool HashOk(string path, string sha256) => string.Equals(Sha(path), sha256, StringComparison.OrdinalIgnoreCase);
    static string Sha(string path, CancellationToken ct = default, Action<long>? onBytes = null)
    {
        using var s = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20, FileOptions.SequentialScan);
        using var h = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buf = new byte[1 << 20]; int n; long done = 0;
        while ((n = s.Read(buf, 0, buf.Length)) > 0) { ct.ThrowIfCancellationRequested(); h.AppendData(buf, 0, n); done += n; onBytes?.Invoke(done); }
        return Convert.ToHexString(h.GetHashAndReset()).ToLowerInvariant();
    }

    /// <summary>Copies the model's files from <paramref name="folder"/> (files named as in the catalog), verifying each. For offline machines.</summary>
    public void Import(string id, string folder, IProgress<double>? progress = null)
    {
        var m = ModelCatalog.Find(id) ?? throw new ArgumentException("Unknown model.");
        Import(m, folder, progress);
    }

    public void Import(ModelInfo m, string folder, IProgress<double>? progress = null)
    {
        var id = m.Id;
        var staging = DirOf(id) + ".import";
        // a link in the chosen folder can point at another computer (\\host\share): following it would go on the network, so nothing linked is read
        if (new DirectoryInfo(Path.TrimEndingDirectorySeparator(folder)).LinkTarget != null)
            throw new InvalidDataException("The chosen folder is a link to another place (a symbolic link or junction). Choose the real folder that holds the files.");
        DeleteDir(staging);
        Directory.CreateDirectory(staging);
        try
        {
            int i = 0;
            foreach (var f in m.Files)
            {
                var src = Path.Combine(folder, f.Name);
                var info = new FileInfo(src);
                if (info.LinkTarget != null) throw new InvalidDataException($"{f.Name} is a link to another place, not the file itself. Copy the real file into the folder and import again.");
                if (!info.Exists) throw new FileNotFoundException($"{f.Name} was not found in the chosen folder.");
                if (info.Length != f.Bytes) throw new InvalidDataException($"{f.Name} is not the expected file (size or checksum differs).");      // before copying: a huge file must not fill the disk
                var dst = Path.Combine(staging, f.Name);
                File.Copy(src, dst, true);
                if (new FileInfo(dst).Length != f.Bytes || !HashOk(dst, f.Sha256)) throw new InvalidDataException($"{f.Name} is not the expected file (size or checksum differs).");
                progress?.Report((double)++i / m.Files.Count);
            }
            Commit(m, staging);
        }
        catch { try { DeleteDir(staging); } catch { } throw; }
    }

    internal void Commit(string id, string stagingDir) => Commit(ModelCatalog.Find(id) ?? throw new ArgumentException("Unknown model."), stagingDir);

    /// <summary>
    /// Installs a staging folder whose files were all verified: writes the receipt, then swaps it in by renames (the previous version, if any, is kept until the new one is in place,
    /// and put back if the swap fails), so the model folder is never half-written.
    /// </summary>
    internal void Commit(ModelInfo m, string stagingDir)
    {
        WriteReceipt(stagingDir, m, DateTime.UtcNow);
        var final = DirOf(m.Id); var old = final + ".old";
        Directory.CreateDirectory(Path.GetDirectoryName(final)!);
        DeleteDir(old);
        bool hadOld = Directory.Exists(final);
        if (hadOld) Directory.Move(final, old);
        try { Directory.Move(stagingDir, final); }
        catch { if (hadOld && !Directory.Exists(final)) Directory.Move(old, final); throw; }
        if (hadOld) { try { DeleteDir(old); } catch { /* leftover is removed with the next install or Remove */ } }
    }

    public void Remove(string id)
    {
        var d = DirOf(id);
        DeleteDir(d); DeleteDir(d + ".download"); DeleteDir(d + ".import"); DeleteDir(d + ".old");
    }

    /// <summary>Bytes of an interrupted download that can still be resumed (0 when there is none).</summary>
    public long PartialBytes(string id)
    {
        var d = StagingOf(id); if (!Directory.Exists(d)) return 0;
        try { return Directory.EnumerateFiles(d).Sum(f => new FileInfo(f).Length); } catch { return 0; }
    }

    /// <summary>Throws away an interrupted download of this model.</summary>
    public void DiscardPartial(string id) => DeleteDir(StagingOf(id));

    /// <summary>Removes interrupted downloads and leftovers that have not been touched for <paramref name="maxAge"/> (a download the user abandoned must not hold gigabytes forever).</summary>
    public int CleanStale(TimeSpan maxAge)
    {
        int n = 0;
        if (!Directory.Exists(modelsDir)) return 0;
        foreach (var d in Directory.EnumerateDirectories(modelsDir))
        {
            var name = Path.GetFileName(d);
            if (!(name.EndsWith(".download") || name.EndsWith(".import") || name.EndsWith(".old"))) continue;
            try
            {
                var last = Directory.EnumerateFileSystemEntries(d, "*", SearchOption.AllDirectories).Select(File.GetLastWriteTimeUtc).Append(Directory.GetLastWriteTimeUtc(d)).Max();
                if (DateTime.UtcNow - last > maxAge) { DeleteDir(d); n++; }
            }
            catch { /* in use or vanished: next time */ }
        }
        return n;
    }
}
