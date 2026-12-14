using System.Text;

namespace TelegramMediaRecovery.Core.Reporting;

/// <summary>Reads complete CSV records so a missing suffix cannot hide recovery evidence.</summary>
internal sealed class CsvManifestReader
{
    private enum FieldState { Start, Plain, Quoted, Closed }
    private readonly TextReader _input;
    private readonly CancellationToken _token;
    private readonly List<string> _header;

    public CsvManifestReader(TextReader input, CancellationToken token = default)
    {
        _input = input;
        _token = token;
        _header = ReadRecord(input, token) is { Valid: true } header ? header.Fields : [];
    }

    public int Column(string name) => _header.IndexOf(name);

    public IEnumerable<(List<string> Fields, bool Valid)> Rows()
    {
        while (ReadRecord(_input, _token) is { } record)
        {
            // A damaged row can still identify a path for which another manifest must prove coverage.
            yield return (record.Fields, record.Valid && record.Fields.Count == _header.Count);
        }
    }

    public static IReadOnlyList<string> ReadHashes(string path)
    {
        if (!File.Exists(path)) { return []; }
        using var input = File.OpenText(path);
        var csv = new CsvManifestReader(input);
        var column = csv.Column("sha256");
        return column < 0 ? [] : [.. csv.Rows().Where(row => row.Valid).Select(row => row.Fields[column]).Where(hash => hash.Length > 0)];
    }

    public static List<string> SplitLine(string line)
    {
        using var input = new StringReader(line);
        return ReadRecord(input, default)?.Fields ?? [string.Empty];
    }

    private static (List<string> Fields, bool Valid)? ReadRecord(TextReader input, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (input.Peek() < 0) { return null; }
        var fields = new List<string>();
        var field = new StringBuilder();
        var state = FieldState.Start;
        var valid = true;
        int next;
        while ((next = input.Read()) >= 0)
        {
            var c = (char)next;
            if (state == FieldState.Quoted)
            {
                if (c == '"') { state = FieldState.Closed; }
                else
                {
                    if (c is '\r' or '\n') { token.ThrowIfCancellationRequested(); }
                    field.Append(c);
                }
            }
            else if (c == ',')
            {
                fields.Add(field.ToString());
                field.Clear();
                state = FieldState.Start;
            }
            else if (c is '\r' or '\n')
            {
                if (c == '\r' && input.Peek() == '\n') { input.Read(); }
                break;
            }
            else if (c == '"' && state != FieldState.Plain)
            {
                // A second quote immediately after a closing quote escapes it.
                if (state == FieldState.Closed) { field.Append('"'); }
                state = FieldState.Quoted;
            }
            else
            {
                if (state == FieldState.Closed || c == '"') { valid = false; }
                state = FieldState.Plain;
                field.Append(c);
            }
        }
        fields.Add(field.ToString());
        return (fields, valid && state != FieldState.Quoted);
    }
}
