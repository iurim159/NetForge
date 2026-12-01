namespace NetForge.Core;

public enum OsType
{
    Unknown,
    Windows,
    Linux,
}

public enum UserRole
{
    User,
    Admin,
}

/// <summary>Una riga del CSV: host di destinazione + credenziali amministrative.</summary>
public sealed record HostEntry(int LineNumber, string Address, string AdminUser, string AdminPassword, OsType Os)
{
    public override string ToString() => $"{Address} ({Os})"; // niente password nei log
}

/// <summary>Cosa fare sull'host.</summary>
public enum OperationKind
{
    /// <summary>Verifica che le credenziali admin del CSV funzionino e abbiano diritti amministrativi.</summary>
    VerifyCredentials,
    /// <summary>Solo verifica se l'utente esiste.</summary>
    Check,
    /// <summary>Crea l'utente se non esiste.</summary>
    EnsureUser,
    /// <summary>Cambia la password di un utente esistente.</summary>
    SetPassword,
    /// <summary>Elimina l'utente se esiste.</summary>
    DeleteUser,
}

/// <param name="RemoveHome">Solo per DeleteUser su Linux: elimina anche la home directory.</param>
public sealed record OperationRequest(OperationKind Kind, string TargetUser, string? TargetPassword, UserRole Role, bool RemoveHome = false);

public enum ResultStatus
{
    /// <summary>Credenziali admin valide e con privilegi sufficienti.</summary>
    CredentialsOk,
    /// <summary>L'utente esiste già (nessuna modifica).</summary>
    Exists,
    /// <summary>L'utente non esiste (solo per Check).</summary>
    Missing,
    Created,
    PasswordChanged,
    Deleted,
    Failed,
}

public sealed record OperationResult(HostEntry Host, OsType DetectedOs, ResultStatus Status, string Message, TimeSpan Elapsed);

/// <summary>Errore "atteso" (autenticazione, utente inesistente, ecc.) con messaggio leggibile.</summary>
public sealed class NetForgeException(string message, Exception? inner = null) : Exception(message, inner);
