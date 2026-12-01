using System.Text.RegularExpressions;

namespace NetForge.Core;

public static partial class Validation
{
    // Linux: nomi POSIX "sicuri" (anche per evitare qualsiasi injection nei comandi shell)
    [GeneratedRegex("^[a-z_][a-z0-9_-]{0,31}$")]
    private static partial Regex LinuxUserRegex();

    // Windows: max 20 caratteri, niente " / \ [ ] : ; | = , + * ? < > @
    [GeneratedRegex("^[^\"/\\\\\\[\\]:;|=,+*?<>@]{1,20}$")]
    private static partial Regex WindowsUserRegex();

    /// <summary>Valida il nome utente per gli OS coinvolti. Restituisce null se ok, altrimenti il messaggio d'errore.</summary>
    public static string? ValidateUserName(string name, OsType os) => os switch
    {
        OsType.Linux when !LinuxUserRegex().IsMatch(name) =>
            $"Nome utente '{name}' non valido per Linux (minuscole, cifre, '_' e '-', max 32, non inizia con cifra o '-')",
        OsType.Windows when !WindowsUserRegex().IsMatch(name) || name.EndsWith('.') || name.Trim() != name =>
            $"Nome utente '{name}' non valido per Windows (max 20 caratteri, niente \" / \\ [ ] : ; | = , + * ? < > @)",
        _ => null,
    };

    // Account che NetForge non elimina mai
    private static readonly HashSet<string> ProtectedWindows = new(StringComparer.OrdinalIgnoreCase)
        { "Administrator", "Administrateur", "Administrador", "Guest", "Ospite", "DefaultAccount", "WDAGUtilityAccount", "krbtgt" };
    private static readonly HashSet<string> ProtectedLinux = new(StringComparer.Ordinal) { "root" };

    /// <summary>Impedisce di eliminare account integrati o l'account admin usato per collegarsi a quell'host.</summary>
    public static void EnsureDeletable(string user, HostEntry host, OsType os)
    {
        var admin = host.AdminUser;
        if (admin.Contains('\\')) admin = admin[(admin.LastIndexOf('\\') + 1)..];
        if (admin.Contains('@')) admin = admin[..admin.IndexOf('@')];

        if (string.Equals(user, admin, StringComparison.OrdinalIgnoreCase))
            throw new NetForgeException("eliminazione rifiutata: è l'account admin usato da NetForge per questo host");
        if ((os == OsType.Windows && ProtectedWindows.Contains(user)) || (os == OsType.Linux && ProtectedLinux.Contains(user)))
            throw new NetForgeException($"eliminazione rifiutata: '{user}' è un account di sistema protetto");
    }

    public static string? ValidatePassword(string? password)
    {
        if (string.IsNullOrEmpty(password))
            return "La password non può essere vuota";
        if (password.Contains('\n') || password.Contains('\r') || password.Contains('\0'))
            return "La password non può contenere a-capo o caratteri nulli";
        return null;
    }
}
