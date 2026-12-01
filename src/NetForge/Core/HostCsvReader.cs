using System.Text;

namespace NetForge.Core;

/// <summary>
/// Legge il CSV degli host. Formato atteso (header opzionale, separatore ',' o ';' rilevato automaticamente):
///   ip,user,password,os
///   192.168.1.10,Administrator,P@ss,windows
///   192.168.1.20,root,secret,linux
///   192.168.1.30,admin,secret,            &lt;- os vuoto o "auto" = rilevamento automatico
/// </summary>
public static class HostCsvReader
{
    private static readonly string[] HeaderHints = ["ip", "host", "address", "indirizzo"];

    public static List<HostEntry> Read(string path)
    {
        if (!File.Exists(path))
            throw new NetForgeException($"File CSV non trovato: {path}");

        var lines = File.ReadAllLines(path, Encoding.UTF8);
        var entries = new List<HostEntry>();
        var errors = new List<string>();
        char? delimiter = null;

        for (var i = 0; i < lines.Length; i++)
        {
            var raw = lines[i].Trim();
            if (raw.Length == 0 || raw.StartsWith('#'))
                continue;

            delimiter ??= DetectDelimiter(raw);
            var fields = SplitLine(raw, delimiter.Value);

            // Salta l'header se presente
            if (entries.Count == 0 && errors.Count == 0 && HeaderHints.Contains(fields[0].Trim().ToLowerInvariant()))
                continue;

            var lineNo = i + 1;
            if (fields.Count < 3)
            {
                errors.Add($"riga {lineNo}: servono almeno 3 colonne (ip,user,password[,os])");
                continue;
            }

            var address = fields[0].Trim();
            var user = fields[1].Trim();
            var password = fields[2]; // la password non viene trimmata: gli spazi potrebbero essere voluti
            var osText = fields.Count > 3 ? fields[3].Trim() : "";

            if (address.Length == 0 || user.Length == 0)
            {
                errors.Add($"riga {lineNo}: ip e user sono obbligatori");
                continue;
            }

            if (!TryParseOs(osText, out var os))
            {
                errors.Add($"riga {lineNo}: OS '{osText}' non valido (usa windows, linux o lascia vuoto per auto)");
                continue;
            }

            entries.Add(new HostEntry(lineNo, address, user, password, os));
        }

        if (errors.Count > 0)
            throw new NetForgeException("CSV non valido:\n  " + string.Join("\n  ", errors));
        if (entries.Count == 0)
            throw new NetForgeException("Il CSV non contiene host.");

        return entries;
    }

    public static bool TryParseOs(string text, out OsType os)
    {
        switch (text.Trim().ToLowerInvariant())
        {
            case "":
            case "auto":
            case "?":
                os = OsType.Unknown; return true;
            case "windows":
            case "win":
            case "w":
                os = OsType.Windows; return true;
            case "linux":
            case "lnx":
            case "l":
                os = OsType.Linux; return true;
            default:
                os = OsType.Unknown; return false;
        }
    }

    internal static char DetectDelimiter(string line)
    {
        // Excel in italiano esporta con ';'
        var semicolons = line.Count(c => c == ';');
        var commas = line.Count(c => c == ',');
        return semicolons > commas ? ';' : ',';
    }

    /// <summary>Split CSV minimale con supporto ai campi tra virgolette ("a,b" e "" come escape).</summary>
    internal static List<string> SplitLine(string line, char delimiter)
    {
        var result = new List<string>();
        var sb = new StringBuilder();
        var inQuotes = false;

        for (var i = 0; i < line.Length; i++)
        {
            var c = line[i];
            if (inQuotes)
            {
                if (c == '"')
                {
                    if (i + 1 < line.Length && line[i + 1] == '"') { sb.Append('"'); i++; }
                    else inQuotes = false;
                }
                else sb.Append(c);
            }
            else if (c == '"') inQuotes = true;
            else if (c == delimiter) { result.Add(sb.ToString()); sb.Clear(); }
            else sb.Append(c);
        }

        result.Add(sb.ToString());
        return result;
    }
}
