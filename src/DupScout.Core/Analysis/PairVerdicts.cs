namespace DupScout.Core.Analysis;

/// <summary>Identity of one file as the caches see it: if size, modified time or the quick (head/middle/tail) hash differ, a stored result about it is stale.</summary>
public readonly record struct FileStamp(long Size, long MtimeTicks, string? Quick);

/// <summary>One stored verification verdict for an unordered file pair (A &lt; B by file id). The payload is opaque to the store and belongs to the analyzer that wrote it.</summary>
public sealed record PairVerdictRow(long A, long B, FileStamp StampA, FileStamp StampB, byte[] Payload);

/// <summary>
/// Persistent cache of pair verification verdicts, so a rescan re-verifies only pairs that involve a new or changed file.
/// A row is only reusable when it was written by the same <c>engine</c> number (a change of verification logic invalidates all of them)
/// and both stamps still match the files. Rows disappear with their files (foreign keys); <see cref="Maintain"/> bounds the rest.
/// </summary>
public interface IPairVerdictStore
{
    /// <summary>
    /// Payloads of the stored rows of <paramref name="kind"/> and <paramref name="engine"/> for the wanted pairs whose two stored stamps equal the
    /// current ones (the value of <paramref name="wanted"/>). Rows that are stale are not returned and their payload is never read.
    /// </summary>
    Dictionary<(long A, long B), byte[]> Load(string kind, long engine, IReadOnlyDictionary<(long A, long B), (FileStamp A, FileStamp B)> wanted);
    /// <summary>Inserts or replaces rows in one transaction. Rows whose files are unknown to the index are ignored.</summary>
    void Put(string kind, long engine, IReadOnlyList<PairVerdictRow> rows);
    /// <summary>
    /// After a *completed* verification stage: refreshes the use time of <paramref name="used"/> rows that have not been refreshed for a day (in chunks),
    /// then removes rows of other engine numbers, rows whose file changed, and the least recently used rows beyond <paramref name="maxRows"/> (for the kind).
    /// </summary>
    void Maintain(string kind, long engine, IReadOnlyCollection<(long A, long B)> used, int maxRows);
}
