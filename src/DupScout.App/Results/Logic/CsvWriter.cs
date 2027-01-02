using System.IO;
using System.Text;
using System.Text.RegularExpressions;

namespace DupScout.App.Results.Logic;

/// <summary>Minimal RFC 4180 CSV writer (plain StreamWriter use), with neutralisation of spreadsheet formula prefixes.</summary>
public static class CsvWriter
{
    /// <summary>RFC 4180 quoting only: wraps in quotes when the value has a comma, quote, CR/LF or edge whitespace.</summary>
    public static string Escape(string? value)
    {
        if (string.IsNullOrEmpty(value)) return "";
        bool needs = value.IndexOfAny(new[] { ',', '"', '\r', '\n' }) >= 0 || value[0] == ' ' || value[^1] == ' ';
        return needs ? "\"" + value.Replace("\"", "\"\"") + "\"" : value;
    }

    /// <summary>
    /// Like <see cref="Escape"/> but defuses cells a spreadsheet would interpret as a formula (=, +, -, @ and their full-width forms, tab, CR).
    /// Also after a ';', tab or line break inside the value: a spreadsheet that splits on ';' starts a new cell there, and quoting does not
    /// prevent it because the quote is then in the middle of a cell.
    /// </summary>
    public static string Cell(string? value)
    {
        if (string.IsNullOrEmpty(value)) return "";
        value = Inside.Replace(value, "'");
        char c = value[0];
        if (c is '=' or '+' or '-' or '@' or '\t' or '\r' or '＝' or '＋' or '－' or '＠') value = "'" + value;
        return Escape(value);
    }

    // the empty place in front of a formula sign that follows a separator, with nothing but spaces or quotes between
    private static readonly Regex Inside = new("(?=[=+\\-@＝＋－＠])(?<=[;\\t\\r\\n][ \"]*)", RegexOptions.CultureInvariant);

    public static string Line(IEnumerable<string?> cells) => string.Join(",", cells.Select(Cell));

    public static void WriteRow(TextWriter w, IEnumerable<string?> cells)
    {
        w.Write(Line(cells));
        w.Write("\r\n");
    }

    /// <summary>Creates a UTF-8 (with BOM, so Excel detects it) writer for a user-chosen path. Never overwrites silently: the caller picked the path in a save dialog.</summary>
    public static StreamWriter Create(string path) => new(path, false, new UTF8Encoding(true));
}
