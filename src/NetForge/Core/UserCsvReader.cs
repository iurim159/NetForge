using System.Text;

namespace NetForge.Core;

/// <summary>Un utente da creare, letto dal CSV utenti.</summary>
public sealed record UserSpec(int LineNumber, string Name, string Password, UserRole Role)
{
    public override string ToString() => $"{Name} ({Role})"; // niente password nei log
}

/// <summary>
/// Legge il CSV degli utenti da creare. Tutte e tre le colonne sono obbligatorie
/// (header opzionale, separatore ',' o ';' rilevato automaticamente):
///   user;password;admin
///   mario;Password1!;si
///   luca;Password2!;no
/// Colonna admin: si/no, admin/user, 1/0, true/false.
/// </summary>
public static class UserCsvReader
{
    private static readonly string[] HeaderHints = ["user", "utente", "username", "nome"];

    public static List<UserSpec> Read(string path)
    {
        if (!File.Exists(path))
            throw new NetForgeException($"File CSV utenti non trovato: {path}");

        var lines = File.ReadAllLines(path, Encoding.UTF8);
        var users = new List<UserSpec>();
        var errors = new List<string>();
        var seen = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        char? delimiter = null;

        for (var i = 0; i < lines.Length; i++)
        {
            var raw = lines[i].Trim();
            if (raw.Length == 0 || raw.StartsWith('#'))
                continue;

            delimiter ??= HostCsvReader.DetectDelimiter(raw);
            var fields = HostCsvReader.SplitLine(raw, delimiter.Value);

            if (users.Count == 0 && errors.Count == 0 && HeaderHints.Contains(fields[0].Trim().ToLowerInvariant()))
                continue;

            var lineNo = i + 1;
            if (fields.Count < 3)
            {
                errors.Add($"riga {lineNo}: servono 3 colonne (user;password;admin)");
                continue;
            }
            if (fields.Count > 3)
            {
                errors.Add($"riga {lineNo}: troppe colonne. Se la password contiene '{delimiter}' mettila tra virgolette, es. \"Pass{delimiter}word\"");
                continue;
            }

            var name = fields[0].Trim();
            var password = fields[1]; // non trimmata: gli spazi potrebbero essere voluti
            var roleText = fields[2].Trim();

            if (name.Length == 0)
            {
                errors.Add($"riga {lineNo}: nome utente vuoto");
                continue;
            }
            if (Validation.ValidatePassword(password) is { } pwdError)
            {
                errors.Add($"riga {lineNo} ({name}): {pwdError}");
                continue;
            }
            if (!TryParseRole(roleText, out var role))
            {
                errors.Add($"riga {lineNo} ({name}): colonna admin '{roleText}' non valida (usa si/no)");
                continue;
            }
            if (seen.TryGetValue(name, out var firstLine))
            {
                errors.Add($"riga {lineNo}: utente '{name}' duplicato (già alla riga {firstLine})");
                continue;
            }

            seen[name] = lineNo;
            users.Add(new UserSpec(lineNo, name, password, role));
        }

        if (errors.Count > 0)
            throw new NetForgeException("CSV utenti non valido:\n  " + string.Join("\n  ", errors));
        if (users.Count == 0)
            throw new NetForgeException("Il CSV utenti non contiene utenti.");

        return users;
    }

    private static bool TryParseRole(string text, out UserRole role)
    {
        switch (text.ToLowerInvariant())
        {
            case "si" or "sì" or "s" or "yes" or "y" or "1" or "true" or "admin" or "amministratore" or "administrator":
                role = UserRole.Admin; return true;
            case "no" or "n" or "0" or "false" or "user" or "utente" or "normale" or "standard":
                role = UserRole.User; return true;
            default:
                role = UserRole.User; return false; // vuoto o altro: va specificato esplicitamente
        }
    }
}
