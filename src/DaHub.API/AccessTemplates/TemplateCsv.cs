using System.Text;

namespace DaHub.API.AccessTemplates;

public sealed class TemplateCsvFormatException(string message) : Exception(message);

/// <summary>RFC 4180 reading and writing for the template import/export file.</summary>
public static class TemplateCsv
{
    public static readonly string[] Header =
        ["Name", "Description", "Department", "Location", "JobTitle", "Specialty", "M365LicenseSku", "EHRAccessRequired", "IsActive", "Groups"];

    /// <summary>Returns each nonblank record with the line it starts on. The header is line 1.</summary>
    public static List<(int Line, string[] Fields)> Read(string text)
    {
        var records = new List<(int Line, string[] Fields)>();
        var fields = new List<string>();
        var field = new StringBuilder();
        var quoted = false;
        var afterQuote = false;
        var line = 1;
        var recordLine = 1;
        for (var index = 0; index < text.Length; index++)
        {
            var c = text[index];
            if (quoted)
            {
                if (c != '"')
                {
                    if (c == '\n') line++;
                    field.Append(c);
                }
                else if (index + 1 < text.Length && text[index + 1] == '"')
                {
                    field.Append('"');
                    index++;
                }
                else
                {
                    quoted = false;
                    afterQuote = true;
                }
                continue;
            }
            if (afterQuote && c is not (',' or '\r' or '\n'))
                throw new TemplateCsvFormatException($"Line {line}: text cannot follow a closing quote.");
            switch (c)
            {
                case '"':
                    if (field.Length > 0) throw new TemplateCsvFormatException($"Line {line}: a quote must start the field.");
                    quoted = true;
                    break;
                case ',':
                    EndField();
                    break;
                case '\r' when index + 1 < text.Length && text[index + 1] == '\n':
                    break;
                case '\r' or '\n':
                    EndField();
                    EndRecord();
                    line++;
                    recordLine = line;
                    break;
                default:
                    field.Append(c);
                    break;
            }
        }
        if (quoted) throw new TemplateCsvFormatException($"Line {recordLine}: a quoted field is not closed.");
        EndField();
        EndRecord();
        return records;

        void EndField()
        {
            fields.Add(field.ToString());
            field.Clear();
            afterQuote = false;
        }

        void EndRecord()
        {
            if (fields.Count > 1 || fields[0].Length > 0) records.Add((recordLine, fields.ToArray()));
            fields.Clear();
        }
    }

    public static string Write(IEnumerable<string?[]> rows)
    {
        var builder = new StringBuilder();
        foreach (var row in rows.Prepend(Header))
            builder.Append(string.Join(',', row.Select(Field))).Append("\r\n");
        return builder.ToString();
    }

    /// <summary>
    /// Prefix values that spreadsheets would evaluate as formulas. Values that already begin with an
    /// apostrophe are prefixed too, so <see cref="Unescape"/> restores every exported value exactly.
    /// </summary>
    public static string Escape(string value) =>
        value.Length > 0 && value[0] is '=' or '+' or '-' or '@' or '\'' ? "'" + value : value;

    public static string Unescape(string value) => value.StartsWith('\'') ? value[1..] : value;

    private static string Field(string? value)
    {
        if (value is null) return "";
        value = Escape(value);
        return value.IndexOfAny([',', '"', '\r', '\n']) >= 0
            ? "\"" + value.Replace("\"", "\"\"", StringComparison.Ordinal) + "\""
            : value;
    }
}
