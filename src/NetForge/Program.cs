using NetForge.Cli;
using NetForge.Core;

namespace NetForge;

/// <summary>
/// Tool interattivo sempre attivo.
/// 1. Al caricamento del CSV verifica subito le credenziali admin di ogni host (login + diritti admin).
/// 2. Le operazioni sugli utenti lavorano SOLO sugli host con credenziali verificate.
/// Non si chiude mai da solo; si esce solo con la voce "0". Ctrl+C interrompe l'operazione in corso.
/// </summary>
internal static class Program
{
    private const string Usage = """
        Uso: netforge [--csv <file>] [--parallel <n>] [--timeout <s>]

          --csv <file>       CSV host da caricare all'avvio (default hosts.csv)
                             formato: ip,user,password,os  (os: windows|linux|vuoto=auto)
          --parallel <n>     host elaborati in parallelo (default 10)
          --timeout <s>      timeout connessione in secondi (default 10)
        """;

    private static string _csvPath = "hosts.csv";
    private static string _usersCsvPath = "utenti.csv";
    private static int _parallel = 10;
    private static int _timeoutSeconds = 10;
    private static CancellationTokenSource? _currentOperation;

    /// <summary>
    /// Nome file che attiva la modalità test: il file NON viene letto, nessun host, credenziali considerate valide.
    /// Serve a provare il menu e i controlli (es. CSV utenti) senza toccare nessuna macchina.
    /// </summary>
    private const string TestModeFileName = "test.csv";

    private static bool IsTestModeFile(string path) =>
        string.Equals(Path.GetFileName(path.Trim().Trim('"')), TestModeFileName, StringComparison.OrdinalIgnoreCase);

    // Stato del CSV caricato
    private static bool _testMode;
    private static string? _loadedPath;
    private static List<OperationResult> _credentialChecks = [];
    /// <summary>Host con credenziali verificate (con OS già risolto se era "auto").</summary>
    private static List<HostEntry> _readyHosts = [];

    private static async Task Main(string[] args)
    {
        Console.OutputEncoding = System.Text.Encoding.UTF8;
        Console.Title = "NetForge";

        // Ctrl+C non chiude il tool: annulla solo l'operazione in corso
        Console.CancelKeyPress += (_, e) =>
        {
            e.Cancel = true;
            if (_currentOperation is { IsCancellationRequested: false } op)
            {
                ConsoleUi.Warn("\nInterruzione dell'operazione in corso...");
                op.Cancel();
            }
        };

        ConsoleUi.Banner();
        var argsOk = true;
        try { ParseArgs(args); }
        catch (NetForgeException ex) { ConsoleUi.Error(ex.Message); Console.WriteLine(Usage); argsOk = false; }

        // Primo caricamento: prima di qualsiasi operazione si verificano le credenziali
        await GuardAsync(async () =>
        {
            if (!argsOk || (!File.Exists(_csvPath) && !IsTestModeFile(_csvPath)))
                _csvPath = ConsoleUi.Ask("File CSV host", _csvPath);
            await LoadAndVerifyAsync(_csvPath);
        });

        while (true)
        {
            var keepRunning = true;
            var closed = await GuardAsync(async () => keepRunning = await MenuIterationAsync());
            if (!keepRunning || closed) return;
        }
    }

    /// <summary>Esegue un blocco gestendo ogni errore senza mai uscire. Restituisce true solo se lo stdin è chiuso.</summary>
    private static async Task<bool> GuardAsync(Func<Task> action)
    {
        try { await action(); }
        catch (InputClosedException) { return true; }
        catch (NetForgeException ex) { ConsoleUi.Error(ex.Message); }
        catch (OperationCanceledException) { ConsoleUi.Warn("Operazione annullata."); }
        catch (Exception ex) { ConsoleUi.Error($"Errore inatteso: {ex.Message}"); }
        return false;
    }

    /// <summary>Un giro di menu. Restituisce false solo se l'utente sceglie di uscire.</summary>
    private static async Task<bool> MenuIterationAsync()
    {
        Console.WriteLine();
        if (_testMode)
            ConsoleUi.Warn($"CSV: {_loadedPath}  —  MODALITÀ TEST (nessun host, nessuna macchina toccata)");
        else
            ConsoleUi.Info(_loadedPath is null
                ? "CSV: nessun file caricato"
                : $"CSV: {_loadedPath}  —  credenziali valide su {_readyHosts.Count}/{_credentialChecks.Count} host");
        Console.WriteLine("""
              1) Verifica se un utente esiste
              2) Crea utenti da CSV (user;password;admin)
              3) Cambia password utente
              4) Elimina utente
              5) Carica un altro CSV (con verifica credenziali)
              6) Ricarica CSV e riverifica credenziali
              7) Mostra host e stato credenziali
              0) Esci
            """);

        switch (ConsoleUi.Ask("Scelta"))
        {
            case "1": await RunOperationAsync(OperationKind.Check); break;
            case "2": await RunCreateFromCsvAsync(); break;
            case "3": await RunOperationAsync(OperationKind.SetPassword); break;
            case "4": await RunOperationAsync(OperationKind.DeleteUser); break;
            case "5": await LoadAndVerifyAsync(ConsoleUi.Ask("File CSV", _loadedPath ?? _csvPath)); break;
            case "6":
                if (_loadedPath is null) throw new NetForgeException("Nessun CSV caricato: usa la voce 5.");
                await LoadAndVerifyAsync(_loadedPath);
                break;
            case "7": ShowHosts(); break;
            case "0":
                if (ConsoleUi.Confirm("Uscire da NetForge?")) return false;
                break;
            case "": break;
            default: ConsoleUi.Warn("Scelta non valida."); break;
        }
        return true;
    }

    // ---------------------------------------------------------------- caricamento + verifica credenziali

    private static async Task LoadAndVerifyAsync(string path)
    {
        path = path.Trim().Trim('"');
        if (IsTestModeFile(path))
        {
            // Modalità test: il file non viene letto (può anche non esistere), nessun host, credenziali "valide"
            _testMode = true;
            _loadedPath = Path.GetFullPath(path);
            _csvPath = path;
            _credentialChecks = [];
            _readyHosts = [];
            Console.WriteLine();
            ConsoleUi.Warn($"MODALITÀ TEST: '{TestModeFileName}' non viene letto, credenziali considerate valide, nessun host.");
            ConsoleUi.Warn("Puoi usare tutto il menu: i controlli vengono eseguiti, ma nessuna macchina viene toccata.");
            return;
        }

        var hosts = HostCsvReader.Read(path); // se il CSV non è valido resta attivo quello precedente

        Console.WriteLine();
        ConsoleUi.Info($"Verifica credenziali su {hosts.Count} host ({Path.GetFullPath(path)})...");
        Console.WriteLine();

        var results = await RunBatchAsync(hosts, new OperationRequest(OperationKind.VerifyCredentials, "", null, UserRole.User));

        _testMode = false;
        _loadedPath = Path.GetFullPath(path);
        _csvPath = path;
        _credentialChecks = results.OrderBy(r => r.Host.LineNumber).ToList();
        _readyHosts = _credentialChecks
            .Where(r => r.Status == ResultStatus.CredentialsOk)
            .Select(r => r.Host with { Os = r.DetectedOs }) // l'OS rilevato non va ricalcolato ad ogni operazione
            .ToList();

        Console.WriteLine();
        if (_readyHosts.Count == hosts.Count)
            ConsoleUi.Success($"Credenziali valide su tutti i {hosts.Count} host: pronto per lavorare.");
        else if (_readyHosts.Count == 0)
            ConsoleUi.Error("Nessun host con credenziali valide: correggi il CSV e ricaricalo (voce 6).");
        else
            ConsoleUi.Warn($"Credenziali valide su {_readyHosts.Count}/{hosts.Count} host. " +
                           $"Le operazioni verranno eseguite solo su questi; gli altri {hosts.Count - _readyHosts.Count} sono esclusi.");
    }

    // ---------------------------------------------------------------- operazioni utenti

    private static void EnsureHostsReady()
    {
        if (_loadedPath is null)
            throw new NetForgeException("Nessun CSV host caricato: usa la voce 5.");
        if (_testMode)
            return; // in modalità test si può percorrere tutto il flusso, senza host
        if (_readyHosts.Count == 0)
            throw new NetForgeException("Nessun host con credenziali verificate: correggi il CSV e ricaricalo (voce 6).");
    }

    /// <summary>
    /// Creazione utenti: SOLO da CSV utenti (user;password;admin). Per ogni utente: verifica se esiste
    /// su ogni host verificato e lo crea dove manca, con il ruolo indicato nel CSV.
    /// </summary>
    private static async Task RunCreateFromCsvAsync()
    {
        EnsureHostsReady();

        var path = ConsoleUi.Ask("File CSV utenti (user;password;admin)", _usersCsvPath);
        var users = UserCsvReader.Read(path);
        _usersCsvPath = path;

        // Nomi validati subito per tutti gli OS coinvolti: se uno non va bene non si tocca nessuna macchina
        // in modalità test non ci sono host: si valida per entrambi gli OS
        List<OsType> osInUse = _testMode ? [OsType.Windows, OsType.Linux] : _readyHosts.Select(h => h.Os).Distinct().ToList();
        var nameErrors = users
            .SelectMany(u => osInUse.Select(os => Validation.ValidateUserName(u.Name, os) is { } e ? $"riga {u.LineNumber}: {e}" : null))
            .OfType<string>()
            .Distinct()
            .ToList();
        if (nameErrors.Count > 0)
            throw new NetForgeException("CSV utenti non valido:\n  " + string.Join("\n  ", nameErrors));

        Console.WriteLine();
        Console.WriteLine($"  {"riga",-5} {"utente",-22} {"tipo",-15} password");
        foreach (var u in users)
            Console.WriteLine($"  {u.LineNumber,-5} {u.Name,-22} {(u.Role == UserRole.Admin ? "AMMINISTRATORE" : "utente normale"),-15} {new string('*', 8)}");
        Console.WriteLine();

        var excluded = _credentialChecks.Count - _readyHosts.Count;
        ConsoleUi.Info($"{users.Count} utenti × {_readyHosts.Count} host verificati — ogni utente viene creato solo dove non esiste");
        if (excluded > 0)
            ConsoleUi.Warn($"{excluded} host esclusi per credenziali non valide (voce 7 per i dettagli).");
        if (!ConsoleUi.Confirm("Procedere?"))
        {
            ConsoleUi.Warn("Annullato.");
            return;
        }
        if (_testMode)
        {
            ConsoleUi.Warn($"MODALITÀ TEST: CSV utenti valido ({users.Count} utenti), nessuna macchina toccata.");
            return;
        }

        var all = new List<(UserSpec User, List<OperationResult> Results)>();
        foreach (var u in users)
        {
            Console.WriteLine();
            ConsoleUi.Info($"── {u.Name} ({(u.Role == UserRole.Admin ? "amministratore" : "utente normale")}) ──");
            var results = await RunBatchAsync(_readyHosts, new OperationRequest(OperationKind.EnsureUser, u.Name, u.Password, u.Role));
            all.Add((u, results));
        }

        // Riepilogo finale per utente
        Console.WriteLine();
        Console.WriteLine($"  {"utente",-22} {"creato",7} {"esisteva",9} {"errori",7}");
        foreach (var (u, results) in all)
        {
            var errors = results.Count(r => r.Status == ResultStatus.Failed);
            var line = $"  {u.Name,-22} {results.Count(r => r.Status == ResultStatus.Created),7} {results.Count(r => r.Status == ResultStatus.Exists),9} {errors,7}";
            if (errors > 0) ConsoleUi.Error(line); else Console.WriteLine(line);
        }
        var failed = all.SelectMany(x => x.Results.Where(r => r.Status == ResultStatus.Failed).Select(r => (x.User, r))).ToList();
        if (failed.Count > 0)
        {
            ConsoleUi.Error($"Errori ({failed.Count}):");
            foreach (var (u, r) in failed)
                Console.WriteLine($"  {u.Name,-15} {r.Host.Address,-18} {r.Message}");
        }
    }

    private static async Task RunOperationAsync(OperationKind kind)
    {
        EnsureHostsReady();

        var user = ConsoleUi.Ask("Nome utente");
        if (string.IsNullOrWhiteSpace(user))
        {
            ConsoleUi.Warn("Nessun utente indicato.");
            return;
        }

        var role = UserRole.User;

        var removeHome = false;
        if (kind == OperationKind.DeleteUser && _readyHosts.Any(h => h.Os == OsType.Linux))
            removeHome = ConsoleUi.Confirm("Sui Linux eliminare anche la home directory?");

        string? password = null;
        if (kind == OperationKind.SetPassword)
        {
            password = ConsoleUi.ReadPassword($"Password per '{user}'");
            if (ConsoleUi.ReadPassword("Conferma password") != password)
                throw new NetForgeException("Le password non coincidono.");
            var pwdError = Validation.ValidatePassword(password);
            if (pwdError is not null) throw new NetForgeException(pwdError);
        }

        var action = kind switch
        {
            OperationKind.Check => $"verifica utente '{user}'",
            OperationKind.SetPassword => $"cambio password di '{user}'",
            _ => $"ELIMINAZIONE di '{user}'{(removeHome ? " con home directory (Linux)" : "")}",
        };
        var excluded = _credentialChecks.Count - _readyHosts.Count;
        ConsoleUi.Info($"{_readyHosts.Count} host verificati — {action}");
        if (excluded > 0)
            ConsoleUi.Warn($"{excluded} host esclusi per credenziali non valide (voce 7 per i dettagli).");

        if (kind == OperationKind.DeleteUser)
        {
            // operazione irreversibile: conferma riscrivendo il nome utente
            ConsoleUi.Warn($"Attenzione: l'eliminazione è irreversibile su tutti i {_readyHosts.Count} host.");
            if (ConsoleUi.Ask($"Per confermare riscrivi il nome utente ('{user}')") != user)
            {
                ConsoleUi.Warn("Nome non corrispondente: annullato.");
                return;
            }
        }
        else if (kind != OperationKind.Check && !ConsoleUi.Confirm("Procedere?"))
        {
            ConsoleUi.Warn("Annullato.");
            return;
        }
        Console.WriteLine();

        if (_testMode)
        {
            ConsoleUi.Warn("MODALITÀ TEST: nessun host, operazione non eseguita su nessuna macchina.");
            return;
        }

        var results = await RunBatchAsync(_readyHosts, new OperationRequest(kind, user, password, role, removeHome));
        ConsoleUi.PrintSummary(results);
    }

    private static async Task<List<OperationResult>> RunBatchAsync(IReadOnlyList<HostEntry> hosts, OperationRequest request)
    {
        using var cts = new CancellationTokenSource();
        _currentOperation = cts;
        try
        {
            var runner = new BatchRunner(_parallel, TimeSpan.FromSeconds(_timeoutSeconds));
            runner.HostCompleted += ConsoleUi.PrintResult;
            return await runner.RunAsync(hosts, request, cts.Token);
        }
        finally
        {
            _currentOperation = null;
        }
    }

    private static void ShowHosts()
    {
        if (_loadedPath is null)
            throw new NetForgeException("Nessun CSV caricato: usa la voce 5.");
        if (_testMode)
        {
            ConsoleUi.Warn("MODALITÀ TEST: nessun host caricato.");
            return;
        }

        Console.WriteLine();
        Console.WriteLine($"  {"riga",-5} {"ip",-18} {"utente admin",-22} {"os",-8} credenziali");
        foreach (var r in _credentialChecks)
        {
            var ok = r.Status == ResultStatus.CredentialsOk;
            Console.Write($"  {r.Host.LineNumber,-5} {r.Host.Address,-18} {r.Host.AdminUser,-22} {ConsoleUi.OsLabel(r.DetectedOs),-8} ");
            if (ok) ConsoleUi.Success($"OK - {r.Message}");
            else ConsoleUi.Error($"KO - {r.Message}");
        }
    }

    private static void ParseArgs(string[] args)
    {
        for (var i = 0; i < args.Length; i++)
        {
            var a = args[i];
            string Next() => i + 1 < args.Length ? args[++i] : throw new NetForgeException($"Manca il valore per {a}");

            switch (a)
            {
                case "-c" or "--csv": _csvPath = Next(); break;
                case "--parallel": _parallel = ParseInt(a, Next(), 1, 256); break;
                case "--timeout": _timeoutSeconds = ParseInt(a, Next(), 1, 300); break;
                case "-h" or "--help" or "/?": Console.WriteLine(Usage); break;
                default:
                    // consente anche "netforge hosts.csv" (o trascinare il file sull'exe)
                    if (i == 0 && !a.StartsWith('-')) _csvPath = a;
                    else throw new NetForgeException($"Opzione sconosciuta '{a}'");
                    break;
            }
        }
    }

    private static int ParseInt(string name, string value, int min, int max) =>
        int.TryParse(value, out var n) && n >= min && n <= max
            ? n
            : throw new NetForgeException($"{name}: valore tra {min} e {max}");
}
