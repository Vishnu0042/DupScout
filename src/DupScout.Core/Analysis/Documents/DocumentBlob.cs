using System.Buffers.Binary;
using System.Globalization;
using System.IO.Hashing;
using System.Runtime.InteropServices;
using System.Text;

namespace DupScout.Core.Analysis.Documents;

/// <summary>
/// Document feature blob v1 (little endian): [0]=version(1) [1]=flags(1=has MinHash, 2=truncated) [2..6)=normalised chars [6..10)=words
/// [10..26)=XxHash128 of the normalised word stream [26..538)=128 x uint32 MinHash over word 5-shingles (only if flag 1).
/// </summary>
public sealed record DocumentFeatures(UInt128 TextHash, int Chars, int Words, bool Truncated, uint[]? Signature);

public static class DocumentBlob
{
    public const byte Version = 1;
    private const int HeaderLen = 26;

    public static byte[] Write(DocumentFeatures f)
    {
        var b = new byte[HeaderLen + (f.Signature != null ? SimilarityKit.SigLen * 4 : 0)];
        b[0] = Version; b[1] = (byte)((f.Signature != null ? 1 : 0) | (f.Truncated ? 2 : 0));
        BinaryPrimitives.WriteInt32LittleEndian(b.AsSpan(2), f.Chars);
        BinaryPrimitives.WriteInt32LittleEndian(b.AsSpan(6), f.Words);
        BinaryPrimitives.WriteUInt128LittleEndian(b.AsSpan(10), f.TextHash);
        if (f.Signature != null) SimilarityKit.ToBytes(f.Signature).CopyTo(b, HeaderLen);
        return b;
    }

    public static DocumentFeatures? TryRead(byte[]? b)
    {
        if (b == null || b.Length < HeaderLen || b[0] != Version) return null;
        bool sig = (b[1] & 1) != 0;
        if (sig && b.Length < HeaderLen + SimilarityKit.SigLen * 4) return null;
        return new DocumentFeatures(BinaryPrimitives.ReadUInt128LittleEndian(b.AsSpan(10)), BinaryPrimitives.ReadInt32LittleEndian(b.AsSpan(2)),
            BinaryPrimitives.ReadInt32LittleEndian(b.AsSpan(6)), (b[1] & 2) != 0, sig ? SimilarityKit.FromBytes(b.AsSpan(HeaderLen)) : null);
    }
}

/// <summary>Normalisation (NFKC, lower case, letters/digits only, single spaces) and feature computation.</summary>
internal static class TextFeatures
{
    public const int MinChars = 20;          // below: no features at all
    public const int MinWordsForSimilarity = 20;
    private const int Shingle = 5;

    public static DocumentFeatures? Compute(string raw, bool truncated)
    {
        string s = Normalize(raw);
        var hasher = new XxHash128();
        var words = new List<ulong>(Math.Min(s.Length / 5 + 16, 1 << 20));
        int chars = 0, i = 0, n = s.Length;
        ReadOnlySpan<byte> spaceBytes = new byte[] { 32, 0 };   // UTF-16LE space
        while (i < n)
        {
            int j;
            if (IsCjk(s[i])) j = i + 1;
            else if (IsWordChar(s, i))
            {
                j = i + (char.IsHighSurrogate(s[i]) ? 2 : 1);
                while (j < n && !IsCjk(s[j]) && IsWordChar(s, j)) j += char.IsHighSurrogate(s[j]) ? 2 : 1;
            }
            else { i++; continue; }
            var tok = MemoryMarshal.AsBytes(s.AsSpan(i, j - i));
            hasher.Append(tok); hasher.Append(spaceBytes);
            words.Add(XxHash3.HashToUInt64(tok));
            chars += j - i + 1;
            i = j;
        }
        if (chars < MinChars) return null;
        var hash = hasher.GetCurrentHashAsUInt128();
        uint[]? sig = null;
        if (words.Count >= MinWordsForSimilarity)
        {
            var sh = new ulong[words.Count - Shingle + 1];
            for (int k = 0; k < sh.Length; k++)
            {
                ulong h = 0;
                for (int q = 0; q < Shingle; q++) h = (((h << 5) | (h >> 59)) ^ words[k + q]) * 0x9E3779B97F4A7C15UL;
                sh[k] = h ^ (h >> 32);
            }
            sig = SimilarityKit.MinHash(sh);
        }
        return new DocumentFeatures(hash, chars, words.Count, truncated, sig);
    }

    private const int MaxMarks = 30;      // Unicode's "stream-safe" limit on combining marks in a row; real text has a handful

    /// <summary>
    /// Normalising sorts each run of combining marks, and the sort is quadratic: one crafted run of a few million marks took hours, with no way
    /// to cancel. A combining grapheme joiner after every 30 marks ends the run without dropping any text.
    /// </summary>
    private static string BreakMarkRuns(string s)
    {
        StringBuilder? sb = null; int run = 0, copied = 0;
        for (int i = 0; i < s.Length; i++)
        {
            char c = s[i]; int start = i; UnicodeCategory cat;
            if (char.IsSurrogate(c))
            {
                if (!char.IsHighSurrogate(c) || i + 1 >= s.Length || !char.IsLowSurrogate(s[i + 1])) continue;   // a lone one is dropped later: it does not end a run
                cat = CharUnicodeInfo.GetUnicodeCategory(char.ConvertToUtf32(c, s[++i]));
            }
            else cat = CharUnicodeInfo.GetUnicodeCategory(c);
            bool mark = cat is UnicodeCategory.NonSpacingMark or UnicodeCategory.SpacingCombiningMark or UnicodeCategory.EnclosingMark
                || c is '\uFF9E' or '\uFF9F';          // half-width voicing marks turn into combining marks
            if (!mark) { run = 0; continue; }
            if (++run <= MaxMarks) continue;
            (sb ??= new StringBuilder(s.Length + 16)).Append(s, copied, start - copied).Append('\u034F');
            copied = start; run = 1;
        }
        return sb == null ? s : sb.Append(s, copied, s.Length - copied).ToString();
    }

    private static string Normalize(string raw)
    {
        raw = BreakMarkRuns(raw);
        try { return raw.Normalize(NormalizationForm.FormKC).ToLowerInvariant(); }
        catch (ArgumentException)
        {
            // lone surrogates / invalid code points: drop them and retry
            var sb = new StringBuilder(raw.Length);
            for (int i = 0; i < raw.Length; i++)
            {
                if (char.IsHighSurrogate(raw[i]) && i + 1 < raw.Length && char.IsLowSurrogate(raw[i + 1])) { sb.Append(raw[i]).Append(raw[i + 1]); i++; }
                else if (!char.IsSurrogate(raw[i])) sb.Append(raw[i]);
            }
            return sb.ToString().Normalize(NormalizationForm.FormKC).ToLowerInvariant();
        }
    }

    private static bool IsWordChar(string s, int i)
    {
        char c = s[i];
        if (char.IsHighSurrogate(c)) return i + 1 < s.Length && char.IsLowSurrogate(s[i + 1]) && char.IsLetterOrDigit(s, i);
        if (char.IsLowSurrogate(c)) return false;
        if (char.IsLetterOrDigit(c)) return true;
        var cat = char.GetUnicodeCategory(c);
        return cat is UnicodeCategory.NonSpacingMark or UnicodeCategory.SpacingCombiningMark;
    }

    // Han / kana have no word spacing: every character is its own token so shingles still carry signal.
    private static bool IsCjk(char c) => c is (>= '぀' and <= 'ヿ') or (>= '㐀' and <= '䶿') or (>= '一' and <= '鿿');
}
