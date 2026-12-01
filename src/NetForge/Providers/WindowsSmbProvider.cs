using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Principal;
using NetForge.Core;

namespace NetForge.Providers;

/// <summary>
/// Windows via SMB (TCP 445): autentica una sessione su \\host\IPC$ e usa le API NetUser*/NetLocalGroup*
/// (protocollo SAMR su named pipe). Nessun servizio, nessun file copiato sul target.
///
/// Nota: con un account amministratore LOCALE diverso dal built-in "Administrator" il Remote UAC
/// filtra il token e si ottiene "Accesso negato". Soluzioni: usare l'Administrator built-in,
/// un account di dominio admin, oppure LocalAccountTokenFilterPolicy=1 sul target.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class WindowsSmbProvider : IUserProvider
{
    private const string AdministratorsSid = "S-1-5-32-544";

    public OsType Os => OsType.Windows;

    public Task<(ResultStatus Status, string Message)> ExecuteAsync(HostEntry host, OperationRequest request, CancellationToken ct)
        => Task.Run(() => Execute(host, request), ct);

    public Task<string> VerifyAsync(HostEntry host, CancellationToken ct) => Task.Run(() =>
    {
        var server = @"\\" + host.Address;
        using var session = IpcSession.Open(server, host.AdminUser, host.AdminPassword); // autenticazione

        // Diritti admin: la share ADMIN$ è accessibile solo con token amministrativo pieno
        // (fallisce anche con Remote UAC, che bloccherebbe le stesse operazioni sugli utenti).
        var admin = server + @"\ADMIN$";
        var nr = new NETRESOURCE { dwType = RESOURCETYPE_ANY, lpRemoteName = admin };
        var rc = WNetAddConnection2(ref nr, host.AdminPassword, host.AdminUser, CONNECT_TEMPORARY);
        if (rc == 0)
        {
            WNetCancelConnection2(admin, 0, true);
            return "credenziali valide, diritti amministrativi";
        }
        return rc switch
        {
            ERROR_ACCESS_DENIED => throw new NetForgeException(
                "credenziali valide ma SENZA diritti admin remoti (utente non admin o Remote UAC: usare Administrator o un admin di dominio)"),
            ERROR_BAD_NET_NAME => "credenziali valide (share ADMIN$ disabilitata: diritti admin non verificabili)",
            _ => throw new NetForgeException($"verifica diritti admin fallita: {new Win32Exception(rc).Message} (codice {rc})"),
        };
    });

    private static (ResultStatus, string) Execute(HostEntry host, OperationRequest request)
    {
        var server = @"\\" + host.Address;
        using var session = IpcSession.Open(server, host.AdminUser, host.AdminPassword);

        var exists = UserExists(server, request.TargetUser);

        switch (request.Kind)
        {
            case OperationKind.Check:
                return exists
                    ? (ResultStatus.Exists, $"utente presente{(IsAdmin(server, request.TargetUser) ? " (amministratore)" : "")}")
                    : (ResultStatus.Missing, "utente non presente");

            case OperationKind.EnsureUser:
                if (exists)
                    return (ResultStatus.Exists, $"già presente{(IsAdmin(server, request.TargetUser) ? " (amministratore)" : "")}, nessuna modifica");

                if (!CreateUser(server, request.TargetUser, request.TargetPassword!))
                    return (ResultStatus.Exists, "già presente (creato nel frattempo), nessuna modifica");
                if (request.Role == UserRole.Admin)
                {
                    var group = AddToAdministrators(server, request.TargetUser);
                    return (ResultStatus.Created, $"creato e aggiunto a '{group}'");
                }
                return (ResultStatus.Created, "creato come utente standard");

            case OperationKind.SetPassword:
                if (!exists)
                    throw new NetForgeException("utente non presente, impossibile cambiare la password");
                SetPassword(server, request.TargetUser, request.TargetPassword!);
                return (ResultStatus.PasswordChanged, "password aggiornata");

            case OperationKind.DeleteUser:
            {
                if (!exists)
                    return (ResultStatus.Missing, "non presente, niente da eliminare");
                var wasAdmin = IsAdmin(server, request.TargetUser);
                var rc = NetUserDel(server, request.TargetUser);
                if (rc == NERR_UserNotFound)
                    return (ResultStatus.Missing, "non presente, niente da eliminare");
                if (rc != NERR_Success)
                    throw Fail(rc, "eliminazione utente");
                // la cartella profilo (C:\Users\<utente>) non è gestibile via SAMR e resta sul disco
                return (ResultStatus.Deleted, $"eliminato{(wasAdmin ? " (era amministratore)" : "")}; il profilo in C:\\Users resta sul disco");
            }

            default:
                throw new ArgumentOutOfRangeException(nameof(request));
        }
    }

    // ---------------------------------------------------------------- operazioni

    private static bool UserExists(string server, string user)
    {
        var rc = NetUserGetInfo(server, user, 0, out var buf);
        if (buf != IntPtr.Zero) NetApiBufferFree(buf);
        return rc switch
        {
            NERR_Success => true,
            NERR_UserNotFound => false,
            _ => throw Fail(rc, "verifica utente"),
        };
    }

    /// <summary>Crea l'utente. Restituisce false se esiste già (nessuna modifica).</summary>
    private static bool CreateUser(string server, string user, string password)
    {
        var info = new USER_INFO_1
        {
            usri1_name = user,
            usri1_password = password,
            usri1_priv = USER_PRIV_USER, // finisce automaticamente in "Users"
            usri1_flags = UF_SCRIPT | UF_NORMAL_ACCOUNT,
            usri1_comment = "Creato da NetForge",
        };
        var rc = NetUserAdd(server, 1, ref info, out var parmErr);
        if (rc == NERR_UserExists)
            return false;
        if (rc == NERR_PasswordTooShort)
            throw new NetForgeException("la password non rispetta i criteri di complessità/lunghezza del target");
        if (rc != NERR_Success)
            throw Fail(rc, $"creazione utente (parametro {parmErr})");
        return true;
    }

    private static void SetPassword(string server, string user, string password)
    {
        var info = new USER_INFO_1003 { usri1003_password = password };
        var rc = NetUserSetInfo(server, user, 1003, ref info, out var parmErr);
        if (rc == NERR_PasswordTooShort)
            throw new NetForgeException("la password non rispetta i criteri di complessità/lunghezza del target");
        if (rc != NERR_Success)
            throw Fail(rc, $"cambio password (parametro {parmErr})");
    }

    private static string AddToAdministrators(string server, string user)
    {
        // Il nome del gruppo è localizzato (Administrators / Administratori / ...): lo risolviamo dal SID noto.
        var group = ResolveAdministratorsGroup(server);
        var member = new LOCALGROUP_MEMBERS_INFO_3 { lgrmi3_domainandname = user };
        var rc = NetLocalGroupAddMembers(server, group, 3, ref member, 1);
        if (rc != NERR_Success && rc != ERROR_MEMBER_IN_ALIAS)
            throw Fail(rc, $"aggiunta al gruppo '{group}' (utente creato ma NON admin)");
        return group;
    }

    private static bool IsAdmin(string server, string user)
    {
        try
        {
            var group = ResolveAdministratorsGroup(server);
            var rc = NetLocalGroupGetMembers(server, group, 3, out var buf, MAX_PREFERRED_LENGTH, out var read, out _, IntPtr.Zero);
            try
            {
                if (rc != NERR_Success) return false;
                var size = Marshal.SizeOf<LOCALGROUP_MEMBERS_INFO_3>();
                for (var i = 0; i < read; i++)
                {
                    var m = Marshal.PtrToStructure<LOCALGROUP_MEMBERS_INFO_3>(buf + i * size);
                    var name = m.lgrmi3_domainandname ?? "";
                    var shortName = name.Contains('\\') ? name[(name.LastIndexOf('\\') + 1)..] : name;
                    if (string.Equals(shortName, user, StringComparison.OrdinalIgnoreCase))
                        return true;
                }
                return false;
            }
            finally { if (buf != IntPtr.Zero) NetApiBufferFree(buf); }
        }
        catch { return false; } // informazione accessoria: non deve far fallire l'operazione
    }

    private static string ResolveAdministratorsGroup(string server)
    {
        var sid = new SecurityIdentifier(AdministratorsSid);
        var bin = new byte[sid.BinaryLength];
        sid.GetBinaryForm(bin, 0);

        uint nameLen = 256, domainLen = 256;
        var name = new char[nameLen];
        var domain = new char[domainLen];
        if (!LookupAccountSid(server, bin, name, ref nameLen, domain, ref domainLen, out _))
            return "Administrators"; // fallback
        return new string(name, 0, (int)nameLen);
    }

    private static NetForgeException Fail(int rc, string what)
    {
        var msg = rc switch
        {
            ERROR_ACCESS_DENIED => "accesso negato (credenziali senza diritti admin o Remote UAC attivo)",
            NERR_UserExists => "utente già esistente",
            NERR_UserNotFound => "utente non trovato",
            NERR_GroupNotFound => "gruppo non trovato",
            _ => $"{new Win32Exception(rc).Message} (codice {rc})",
        };
        return new NetForgeException($"{what}: {msg}");
    }

    // ---------------------------------------------------------------- sessione IPC$

    /// <summary>Connessione autenticata a \\host\IPC$; viene chiusa al Dispose.</summary>
    private sealed class IpcSession : IDisposable
    {
        private readonly string _remote;

        private IpcSession(string remote) => _remote = remote;

        public static IpcSession Open(string server, string user, string password)
        {
            var remote = server + @"\IPC$";
            var nr = new NETRESOURCE { dwType = RESOURCETYPE_ANY, lpRemoteName = remote };

            var rc = WNetAddConnection2(ref nr, password, user, CONNECT_TEMPORARY);
            if (rc == ERROR_SESSION_CREDENTIAL_CONFLICT)
            {
                // esiste già una connessione con altre credenziali: la chiudiamo e riproviamo
                WNetCancelConnection2(remote, 0, true);
                rc = WNetAddConnection2(ref nr, password, user, CONNECT_TEMPORARY);
            }

            if (rc != 0)
            {
                var msg = rc switch
                {
                    ERROR_LOGON_FAILURE => "credenziali admin errate",
                    ERROR_ACCESS_DENIED => "accesso negato",
                    ERROR_BAD_NETPATH => "host non raggiungibile su SMB (porta 445)",
                    ERROR_ACCOUNT_DISABLED => "account admin disabilitato",
                    ERROR_PASSWORD_EXPIRED => "password admin scaduta",
                    _ => $"{new Win32Exception(rc).Message} (codice {rc})",
                };
                throw new NetForgeException($"connessione SMB fallita: {msg}");
            }
            return new IpcSession(remote);
        }

        public void Dispose() => WNetCancelConnection2(_remote, 0, true);
    }

    // ---------------------------------------------------------------- P/Invoke

    private const int NERR_Success = 0;
    private const int NERR_GroupNotFound = 2220;
    private const int NERR_UserNotFound = 2221;
    private const int NERR_UserExists = 2224;
    private const int NERR_PasswordTooShort = 2245;
    private const int ERROR_ACCESS_DENIED = 5;
    private const int ERROR_BAD_NETPATH = 53;
    private const int ERROR_BAD_NET_NAME = 67;
    private const int ERROR_SESSION_CREDENTIAL_CONFLICT = 1219;
    private const int ERROR_LOGON_FAILURE = 1326;
    private const int ERROR_ACCOUNT_DISABLED = 1331;
    private const int ERROR_PASSWORD_EXPIRED = 1330;
    private const int ERROR_MEMBER_IN_ALIAS = 1378;
    private const int MAX_PREFERRED_LENGTH = -1;

    private const int USER_PRIV_USER = 1;
    private const int UF_SCRIPT = 0x0001;
    private const int UF_NORMAL_ACCOUNT = 0x0200;
    private const int RESOURCETYPE_ANY = 0;
    private const int CONNECT_TEMPORARY = 0x4;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct USER_INFO_1
    {
        public string usri1_name;
        public string usri1_password;
        public int usri1_password_age;
        public int usri1_priv;
        public string? usri1_home_dir;
        public string? usri1_comment;
        public int usri1_flags;
        public string? usri1_script_path;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct USER_INFO_1003
    {
        public string usri1003_password;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct LOCALGROUP_MEMBERS_INFO_3
    {
        public string? lgrmi3_domainandname;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NETRESOURCE
    {
        public int dwScope;
        public int dwType;
        public int dwDisplayType;
        public int dwUsage;
        public string? lpLocalName;
        public string? lpRemoteName;
        public string? lpComment;
        public string? lpProvider;
    }

    [DllImport("netapi32.dll", CharSet = CharSet.Unicode)]
    private static extern int NetUserGetInfo(string server, string user, int level, out IntPtr buf);

    [DllImport("netapi32.dll", CharSet = CharSet.Unicode)]
    private static extern int NetUserAdd(string server, int level, ref USER_INFO_1 buf, out int parmErr);

    [DllImport("netapi32.dll", CharSet = CharSet.Unicode)]
    private static extern int NetUserDel(string server, string user);

    [DllImport("netapi32.dll", CharSet = CharSet.Unicode)]
    private static extern int NetUserSetInfo(string server, string user, int level, ref USER_INFO_1003 buf, out int parmErr);

    [DllImport("netapi32.dll", CharSet = CharSet.Unicode)]
    private static extern int NetLocalGroupAddMembers(string server, string group, int level, ref LOCALGROUP_MEMBERS_INFO_3 buf, int total);

    [DllImport("netapi32.dll", CharSet = CharSet.Unicode)]
    private static extern int NetLocalGroupGetMembers(string server, string group, int level, out IntPtr buf, int prefMaxLen,
        out int entriesRead, out int totalEntries, IntPtr resumeHandle);

    [DllImport("netapi32.dll")]
    private static extern int NetApiBufferFree(IntPtr buf);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool LookupAccountSid(string system, byte[] sid, char[] name, ref uint nameLen,
        char[] domain, ref uint domainLen, out int use);

    [DllImport("mpr.dll", CharSet = CharSet.Unicode)]
    private static extern int WNetAddConnection2(ref NETRESOURCE netResource, string password, string username, int flags);

    [DllImport("mpr.dll", CharSet = CharSet.Unicode)]
    private static extern int WNetCancelConnection2(string name, int flags, bool force);
}
