using System.Text;
using System.Text.Json;

namespace DupScout.Core.Ai;

/// <summary>
/// SigLIP 2 text tokenizer (Gemma SentencePiece-style BPE, read from the model's own tokenizer.json): lower-case, spaces become U+2581, greedy
/// merge by rank, bytes of unknown characters become &lt;0xNN&gt; tokens, one end-of-sequence token, padded with 0 to 64 ids (the length the model was trained with).
/// Verified against the reference <c>tokenizers</c> library output in the tests.
/// </summary>
public sealed class SigLipTokenizer
{
    public const int MaxLen = 64, Pad = 0, Eos = 1;
    private readonly Dictionary<string, int> _vocab;
    private readonly Dictionary<string, int> _ranks;      // "left\u0001right" -> merge rank
    private readonly int[] _byteIds = new int[256];
    private readonly Dictionary<string, int[]> _cache = new();

    public SigLipTokenizer(string tokenizerJson)
    {
        using var doc = JsonDocument.Parse(File.ReadAllBytes(tokenizerJson));
        var model = doc.RootElement.GetProperty("model");
        if (model.GetProperty("type").GetString() != "BPE") throw new InvalidDataException("Unexpected tokenizer type.");
        var vocab = model.GetProperty("vocab");
        _vocab = new Dictionary<string, int>(256_000);
        foreach (var p in vocab.EnumerateObject()) _vocab[p.Name] = p.Value.GetInt32();
        var merges = model.GetProperty("merges");
        _ranks = new Dictionary<string, int>(merges.GetArrayLength());
        int r = 0;
        foreach (var m in merges.EnumerateArray()) _ranks[m[0].GetString() + "\u0001" + m[1].GetString()] = r++;
        for (int b = 0; b < 256; b++) _byteIds[b] = _vocab.TryGetValue($"<0x{b:X2}>", out var id) ? id : 3;
    }

    /// <summary>Exactly <see cref="MaxLen"/> ids: tokens, end marker, zero padding.</summary>
    public long[] Encode(string text)
    {
        var ids = new List<int>();
        var norm = text.Trim().ToLowerInvariant().Replace(' ', '▁');
        if (norm.Length > 0)
        {
            if (!_cache.TryGetValue(norm, out var t)) { t = Bpe(norm); if (_cache.Count < 4096) _cache[norm] = t; }
            ids.AddRange(t);
        }
        if (ids.Count > MaxLen - 1) ids.RemoveRange(MaxLen - 1, ids.Count - (MaxLen - 1));
        ids.Add(Eos);
        var o = new long[MaxLen];
        for (int i = 0; i < ids.Count; i++) o[i] = ids[i];
        return o;
    }

    private int[] Bpe(string s)
    {
        var parts = new List<string>();
        foreach (var rune in s.EnumerateRunes()) parts.Add(rune.ToString());
        while (parts.Count > 1)
        {
            int best = int.MaxValue, at = -1;
            for (int i = 0; i + 1 < parts.Count; i++)
                if (_ranks.TryGetValue(parts[i] + "\u0001" + parts[i + 1], out var rk) && rk < best) { best = rk; at = i; }
            if (at < 0) break;
            parts[at] += parts[at + 1]; parts.RemoveAt(at + 1);
        }
        var ids = new List<int>();
        foreach (var p in parts)
        {
            if (_vocab.TryGetValue(p, out var id)) ids.Add(id);
            else foreach (var b in Encoding.UTF8.GetBytes(p)) ids.Add(_byteIds[b]);   // byte fallback
        }
        return ids.ToArray();
    }
}
