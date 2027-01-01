using System.Text.Json;
using System.Text.Json.Serialization;

namespace DupScout.Accuracy;

public static class Support
{
    public const string Fully = "fully";
    public const string BestEffort = "best-effort";
    public const string ExpectedMiss = "unsupported-expected-miss";
}

public static class NegKind
{
    public const string Unrelated = "unrelated";
    public const string SameSubject = "same-subject-different-photo";   // also: same book author, same film, same artist ...
    public const string Lookalike = "visually-similar-different-subject";
    public const string SameSize = "same-size-decoy";
    public const string SameMetadata = "same-metadata-decoy";
    public const string SameHeadTail = "same-head-tail-decoy";
    public const string OneByte = "one-byte-changed";
    public const string CrossCategory = "other-category";
}

/// <summary>expectedMinClass: 1-5 = the WEAKEST acceptable class (observed class number must be &lt;= it); "any" = any class 1-5 is acceptable.</summary>
public sealed class ExpectedItem
{
    public string RelPath { get; set; } = "";
    public string Transform { get; set; } = "";
    [JsonConverter(typeof(FlexStringConverter))]
    public string ExpectedMinClass { get; set; } = "any";
    public string Support { get; set; } = Accuracy.Support.Fully;

    /// <summary>Weakest acceptable class as a number (5 for "any").</summary>
    [JsonIgnore] public int MaxClass => int.TryParse(ExpectedMinClass, out var n) ? Math.Clamp(n, 1, 5) : 5;
}

public sealed class NegativeItem
{
    public string RelPath { get; set; } = "";
    public string Kind { get; set; } = NegKind.Unrelated;
}

public sealed class ReferenceManifest
{
    public string ReferenceId { get; set; } = "";
    public string ReferencePath { get; set; } = "";
    public string Category { get; set; } = "";
    public string Haystack { get; set; } = "";
    public List<ExpectedItem> Expected { get; set; } = new();
    public List<NegativeItem> Negatives { get; set; } = new();

    public static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.Never,
    };

    public string ToJson() => JsonSerializer.Serialize(this, Json);
    public static ReferenceManifest Parse(string json) => JsonSerializer.Deserialize<ReferenceManifest>(json, Json) ?? throw new InvalidDataException("empty manifest");
    public static ReferenceManifest Load(string path) => Parse(File.ReadAllText(path));

    /// <summary>All problems that make the manifest unusable for scoring (empty = valid).</summary>
    public List<string> Validate()
    {
        var errs = new List<string>();
        if (string.IsNullOrWhiteSpace(ReferenceId)) errs.Add("referenceId missing");
        if (string.IsNullOrWhiteSpace(ReferencePath)) errs.Add("referencePath missing");
        if (string.IsNullOrWhiteSpace(Haystack)) errs.Add("haystack missing");
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var e in Expected)
        {
            if (!seen.Add(DataRoot.Norm(e.RelPath))) errs.Add("duplicate relPath " + e.RelPath);
            if (e.ExpectedMinClass != "any" && !(int.TryParse(e.ExpectedMinClass, out var n) && n is >= 1 and <= 5)) errs.Add($"bad expectedMinClass '{e.ExpectedMinClass}' for {e.RelPath}");
            if (e.Support is not (Accuracy.Support.Fully or Accuracy.Support.BestEffort or Accuracy.Support.ExpectedMiss)) errs.Add($"bad support '{e.Support}' for {e.RelPath}");
        }
        foreach (var n in Negatives) if (!seen.Add(DataRoot.Norm(n.RelPath))) errs.Add("path both expected/negative or duplicated: " + n.RelPath);
        return errs;
    }
}

/// <summary>Reads a JSON number or string as string (so expectedMinClass can be 3 or "any").</summary>
public sealed class FlexStringConverter : JsonConverter<string>
{
    public override string Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) => reader.TokenType switch
    {
        JsonTokenType.Number => reader.GetInt32().ToString(),
        JsonTokenType.String => reader.GetString() ?? "any",
        _ => throw new JsonException("expected number or string"),
    };
    public override void Write(Utf8JsonWriter writer, string value, JsonSerializerOptions options)
    {
        if (int.TryParse(value, out var n)) writer.WriteNumberValue(n); else writer.WriteStringValue(value);
    }
}

public sealed class IndexEntry
{
    public string ReferenceId { get; set; } = "";
    public string Category { get; set; } = "";
    public string Haystack { get; set; } = "";
    public string Manifest { get; set; } = "";
    public string ReferencePath { get; set; } = "";
    public int Expected { get; set; }
    public int Negatives { get; set; }
}

public sealed class ManifestIndex
{
    public DateTime GeneratedUtc { get; set; }
    public int Seed { get; set; }
    public List<IndexEntry> References { get; set; } = new();
    public Dictionary<string, int> HaystackFiles { get; set; } = new();
    public List<string> Shortfalls { get; set; } = new();

    public void Save(string path) => File.WriteAllText(path, JsonSerializer.Serialize(this, ReferenceManifest.Json));
    public static ManifestIndex Load(string path) => JsonSerializer.Deserialize<ManifestIndex>(File.ReadAllText(path), ReferenceManifest.Json) ?? new();
}
