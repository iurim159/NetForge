using System.Text;
using NetForge.Core;
using Renci.SshNet;
using Renci.SshNet.Common;

namespace NetForge.Providers;

/// <summary>
/// Linux via SSH (TCP 22): esegue solo comandi remoti (useradd/chpasswd/usermod), nessun file caricato.
/// Le password non compaiono mai nella riga di comando (visibile con ps): passano sullo stdin.
/// Supporta login come root, sudo NOPASSWD e sudo con password (la stessa password admin del CSV).
/// </summary>
public sealed class LinuxSshProvider(int port = 22, TimeSpan? timeout = null) : IUserProvider
{
    private readonly TimeSpan _timeout = timeout ?? TimeSpan.FromSeconds(10);

    public OsType Os => OsType.Linux;

    public Task<(ResultStatus Status, string Message)> ExecuteAsync(HostEntry host, OperationRequest request, CancellationToken ct)
        => Task.Run(() => Execute(host, request), ct);

    public Task<string> VerifyAsync(HostEntry host, CancellationToken ct) => Task.Run(() =>
    {
        using var client = Connect(host); // autenticazione SSH
        switch (DetectPrivilege(client, host))
        {
            case Privilege.Root:
                return "credenziali valide, utente root";
            case Privilege.SudoNoPassword:
                return "credenziali valide, sudo senza password";
            default:
                // verifica concreta che la password del CSV funzioni anche per sudo
                var r = Run(client, "sudo -S -k -p \"\" true", host.AdminPassword + "\n");
                if (r.Exit != 0)
                    throw new NetForgeException($"login SSH ok ma sudo negato per '{host.AdminUser}' (password errata o utente non nei sudoers)");
                return "credenziali valide, sudo con password";
        }
    }, ct);

    private (ResultStatus, string) Execute(HostEntry host, OperationRequest request)
    {
        using var client = Connect(host);
        var priv = DetectPrivilege(client, host);
        var user = request.TargetUser; // già validato con regex POSIX: sicuro da inserire nei comandi

        var exists = Run(client, $"id -u {user}").Exit == 0;

        switch (request.Kind)
        {
            case OperationKind.Check:
                return exists
                    ? (ResultStatus.Exists, $"utente presente{(IsAdmin(client, user) ? " (amministratore)" : "")}")
                    : (ResultStatus.Missing, "utente non presente");

            case OperationKind.EnsureUser:
            {
                if (exists)
                    return (ResultStatus.Exists, $"già presente{(IsAdmin(client, user) ? " (amministratore)" : "")}, nessuna modifica");

                var script = CreateScript(user, request.Role == UserRole.Admin);
                var r = RunPrivileged(client, priv, host, script, $"{user}:{request.TargetPassword}\n");
                if (r.Exit == 0 && r.Out.Contains("STEP=exists"))
                    return (ResultStatus.Exists, "già presente (creato nel frattempo), nessuna modifica");
                var created = r.Out.Contains("STEP=created");
                if (r.Exit != 0)
                {
                    var prefix = created ? "utente creato ma configurazione incompleta" : "creazione fallita";
                    throw new NetForgeException($"{prefix}: {Clean(r.Err)}");
                }
                var group = ExtractValue(r.Out, "GROUP=");
                return (ResultStatus.Created, request.Role == UserRole.Admin
                    ? $"creato e aggiunto al gruppo '{group}'"
                    : "creato come utente standard");
            }

            case OperationKind.SetPassword:
            {
                if (!exists)
                    throw new NetForgeException("utente non presente, impossibile cambiare la password");
                var r = RunPrivileged(client, priv, host, Preamble + "chpasswd\n", $"{user}:{request.TargetPassword}\n");
                if (r.Exit != 0)
                    throw new NetForgeException($"cambio password fallito: {Clean(r.Err)}");
                return (ResultStatus.PasswordChanged, "password aggiornata");
            }

            case OperationKind.DeleteUser:
            {
                if (!exists)
                    return (ResultStatus.Missing, "non presente, niente da eliminare");
                var wasAdmin = IsAdmin(client, user);
                var r = RunPrivileged(client, priv, host, DeleteScript(user, request.RemoveHome), "");
                if (r.Out.Contains("STEP=missing"))
                    return (ResultStatus.Missing, "non presente, niente da eliminare");
                if (r.Exit != 0 || !r.Out.Contains("STEP=deleted"))
                    throw new NetForgeException($"eliminazione fallita: {Clean(r.Err)}");
                var home = request.RemoveHome ? "home rimossa" : "home conservata";
                var warn = r.Err.Trim().Length > 0 ? $" (avvisi: {Clean(r.Err)})" : "";
                return (ResultStatus.Deleted, $"eliminato{(wasAdmin ? " (era amministratore)" : "")}, {home}{warn}");
            }

            default:
                throw new ArgumentOutOfRangeException(nameof(request));
        }
    }

    // ---------------------------------------------------------------- script remoti

    private const string Preamble = "set -e\nPATH=\"$PATH:/usr/sbin:/sbin:/usr/bin:/bin\"\n";

    private static string CreateScript(string user, bool admin)
    {
        var sb = new StringBuilder(Preamble);
        sb.Append($"U='{user}'\n");
        sb.Append("""
            if id -u "$U" >/dev/null 2>&1; then
              echo STEP=exists; exit 0
            fi
            if command -v useradd >/dev/null 2>&1; then
              S=/bin/sh; [ -x /bin/bash ] && S=/bin/bash
              useradd -m -s "$S" "$U"
            elif command -v adduser >/dev/null 2>&1; then
              adduser -D "$U"
            else
              echo "useradd/adduser non disponibili sul sistema" >&2; exit 10
            fi
            echo STEP=created
            chpasswd
            echo STEP=password

            """);
        if (admin)
        {
            sb.Append("""
                if grep -q '^sudo:' /etc/group; then G=sudo
                elif grep -q '^wheel:' /etc/group; then G=wheel
                else echo "nessun gruppo sudo/wheel trovato: utente creato ma NON admin" >&2; exit 11; fi
                if command -v usermod >/dev/null 2>&1; then usermod -aG "$G" "$U"; else addgroup "$U" "$G"; fi
                echo "GROUP=$G"

                """);
        }
        return sb.ToString();
    }

    private static string DeleteScript(string user, bool removeHome)
    {
        var sb = new StringBuilder(Preamble);
        sb.Append($"U='{user}'\n");
        sb.Append($"RH={(removeHome ? "1" : "0")}\n");
        sb.Append("""
            if ! id -u "$U" >/dev/null 2>&1; then echo STEP=missing; exit 0; fi
            # protezione account di sistema (uid sotto UID_MIN, root compreso)
            MIN=$(awk '/^UID_MIN/{print $2}' /etc/login.defs 2>/dev/null); [ -n "$MIN" ] || MIN=1000
            UIDN=$(id -u "$U")
            if [ "$UIDN" -lt "$MIN" ]; then echo "account di sistema (uid $UIDN < $MIN): eliminazione rifiutata" >&2; exit 20; fi
            set +e
            if command -v userdel >/dev/null 2>&1; then
              if [ "$RH" = 1 ]; then userdel -r "$U"; else userdel "$U"; fi
            else
              if [ "$RH" = 1 ]; then deluser --remove-home "$U"; else deluser "$U"; fi
            fi
            # userdel -r può uscire != 0 per semplici avvisi (es. mail spool assente): conta se l'utente è sparito
            if id -u "$U" >/dev/null 2>&1; then exit 1; fi
            echo STEP=deleted

            """);
        return sb.ToString();
    }

    private static bool IsAdmin(SshClient client, string user)
    {
        var r = Run(client, $"id -u {user}; id -nG {user}");
        if (r.Exit != 0) return false;
        var tokens = r.Out.Split((char[])[' ', '\n', '\r'], StringSplitOptions.RemoveEmptyEntries);
        return tokens.FirstOrDefault() == "0" || tokens.Skip(1).Any(g => g is "sudo" or "wheel" or "admin" or "root");
    }

    // ---------------------------------------------------------------- privilegi

    private enum Privilege { Root, SudoNoPassword, SudoWithPassword }

    private static Privilege DetectPrivilege(SshClient client, HostEntry host)
    {
        if (Run(client, "id -u").Out.Trim() == "0")
            return Privilege.Root;
        if (Run(client, "sudo -n true").Exit == 0)
            return Privilege.SudoNoPassword;
        if (Run(client, "command -v sudo").Exit != 0)
            throw new NetForgeException($"'{host.AdminUser}' non è root e sudo non è installato");
        return Privilege.SudoWithPassword;
    }

    /// <summary>
    /// Esegue uno script come root. Lo script viaggia in base64 nella riga di comando (non contiene segreti);
    /// password sudo e dati sensibili passano sullo stdin.
    /// </summary>
    private static (int Exit, string Out, string Err) RunPrivileged(SshClient client, Privilege priv, HostEntry host, string script, string stdin)
    {
        var b64 = Convert.ToBase64String(Encoding.UTF8.GetBytes(script));
        var inner = $"sh -c \"$(echo {b64} | base64 -d)\"";

        string command;
        switch (priv)
        {
            case Privilege.Root:
                command = inner;
                break;
            case Privilege.SudoNoPassword:
                command = "sudo -n " + inner;
                break;
            default:
                // -k forza sempre la richiesta della password, così la prima riga di stdin è sempre per sudo
                command = "sudo -S -k -p \"\" " + inner; // niente apici singoli: siamo dentro sh -c '...'
                stdin = host.AdminPassword + "\n" + stdin;
                break;
        }

        // wrapper sh: funziona anche se la login shell remota non è POSIX (csh/fish)
        var r = Run(client, $"sh -c '{command}'", stdin);

        if (priv == Privilege.SudoWithPassword && r.Exit != 0 &&
            (r.Err.Contains("incorrect password", StringComparison.OrdinalIgnoreCase) ||
             r.Err.Contains("try again", StringComparison.OrdinalIgnoreCase) ||
             r.Err.Contains("not in the sudoers", StringComparison.OrdinalIgnoreCase) ||
             r.Err.Contains("may not run sudo", StringComparison.OrdinalIgnoreCase)))
        {
            throw new NetForgeException($"sudo negato per '{host.AdminUser}' (password errata o utente non nei sudoers)");
        }
        if (r.Err.Contains("requiretty", StringComparison.OrdinalIgnoreCase))
            throw new NetForgeException("sudo richiede un TTY (Defaults requiretty): disabilitalo o usa root");

        return r;
    }

    // ---------------------------------------------------------------- SSH

    private SshClient Connect(HostEntry host)
    {
        var kbd = new KeyboardInteractiveAuthenticationMethod(host.AdminUser);
        kbd.AuthenticationPrompt += (_, e) =>
        {
            foreach (var prompt in e.Prompts)
                prompt.Response = host.AdminPassword;
        };
        var info = new ConnectionInfo(host.Address, port, host.AdminUser,
            new PasswordAuthenticationMethod(host.AdminUser, host.AdminPassword), kbd)
        {
            Timeout = _timeout,
        };

        var client = new SshClient(info);
        // Nessun file known_hosts: la chiave host viene accettata (rete interna gestita)
        client.HostKeyReceived += (_, e) => e.CanTrust = true;

        try
        {
            client.Connect();
            return client;
        }
        catch (SshAuthenticationException)
        {
            client.Dispose();
            throw new NetForgeException("connessione SSH fallita: credenziali admin errate");
        }
        catch (Exception ex) when (ex is SshException or System.Net.Sockets.SocketException or SshOperationTimeoutException)
        {
            client.Dispose();
            throw new NetForgeException($"connessione SSH fallita: {ex.Message}");
        }
    }

    private static (int Exit, string Out, string Err) Run(SshClient client, string commandText, string? stdin = null)
    {
        using var cmd = client.CreateCommand(commandText);
        cmd.CommandTimeout = TimeSpan.FromSeconds(60);

        var ar = cmd.BeginExecute();
        using (var input = cmd.CreateInputStream())
        {
            if (!string.IsNullOrEmpty(stdin))
            {
                var bytes = Encoding.UTF8.GetBytes(stdin);
                input.Write(bytes, 0, bytes.Length);
            }
        } // Dispose = EOF sullo stdin remoto
        cmd.EndExecute(ar);

        return (cmd.ExitStatus ?? -1, cmd.Result ?? "", cmd.Error ?? "");
    }

    private static string ExtractValue(string output, string key)
    {
        foreach (var line in output.Split('\n'))
            if (line.StartsWith(key)) return line[key.Length..].Trim();
        return "?";
    }

    private static string Clean(string err)
    {
        var s = err.Replace("\r", "").Trim();
        return s.Length == 0 ? "errore sconosciuto" : s.Replace("\n", " | ");
    }
}
