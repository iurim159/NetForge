using System.Text;
using NetForge.Core;

namespace NetForge.Cli;

/// <summary>Lo stdin rediretto è terminato: non può più arrivare input.</summary>
internal sealed class InputClosedException : Exception;

internal static class ConsoleUi
{
    private static readonly Lock WriteLock = new();

    // Glifi stile "ANSI Shadow" (banner compatto per console strette): 6 righe di larghezza costante
    private static readonly Dictionary<char, string[]> Glyphs = new()
    {
        ['N'] = ["███╗   ██╗", "████╗  ██║", "██╔██╗ ██║", "██║╚██╗██║", "██║ ╚████║", "╚═╝  ╚═══╝"],
        ['E'] = ["███████╗", "██╔════╝", "█████╗  ", "██╔══╝  ", "███████╗", "╚══════╝"],
        ['T'] = ["████████╗", "╚══██╔══╝", "   ██║   ", "   ██║   ", "   ██║   ", "   ╚═╝   "],
        ['F'] = ["███████╗", "██╔════╝", "█████╗  ", "██╔══╝  ", "██║     ", "╚═╝     "],
        ['O'] = [" ██████╗ ", "██╔═══██╗", "██║   ██║", "██║   ██║", "╚██████╔╝", " ╚═════╝ "],
        ['R'] = ["██████╗ ", "██╔══██╗", "██████╔╝", "██╔══██╗", "██║  ██║", "╚═╝  ╚═╝"],
        ['G'] = [" ██████╗ ", "██╔════╝ ", "██║  ███╗", "██║   ██║", "╚██████╔╝", " ╚═════╝ "],
    };

    // "NET" freddo (rete), "FORGE" caldo (fuoco della forgia), sfumati dall'alto in basso
    private static readonly ConsoleColor[] NetColors =
        [ConsoleColor.Cyan, ConsoleColor.Cyan, ConsoleColor.Cyan, ConsoleColor.DarkCyan, ConsoleColor.DarkCyan, ConsoleColor.DarkBlue];
    private static readonly ConsoleColor[] ForgeColors =
        [ConsoleColor.Yellow, ConsoleColor.Yellow, ConsoleColor.DarkYellow, ConsoleColor.DarkYellow, ConsoleColor.Red, ConsoleColor.DarkRed];

    // ASCII art originale NetForge (fornita dall'utente). Colonne 0-38 = "NET", 39+ = "FORGE".
    private const int ArtSplitColumn = 39;
    private const string Art = """
                      :----.   .::::::.
         .@@%=   .*@@@-  #@@@@@@@..%@@@@@*=%@@==%@@@@@@@  .+@@@@@@@#- +@@@@@@@@@+    =+*+==.   .*@@@@@@@.
         :@@@%=  .*@@@-  #@@@*+#*..%@@@@@%%@@%-=%@@#+=== .@+@@%*%@@@%-+@@@@@@@@@@. :@@@@@@@@*.  +@@@#+#*.
         :@@@@#. .+@@@-  #@@*. :    ..=@@##+.  =%@@:     +@@@%...+@@@=+@@@=..#@@@. @@@%+=*@@%+. +@@=. .    .
         :@@@@@*. +@@@- .#@@#. .      -@@#*+   =%@@:     =#@@#   =@@@++@@@-  #@@@. @@@%:.=@@%=  +@@=:.
         :@@@@@@+ +@@%-  #@@*..       -@@#*+   =%@@:     @%@@#   =@@@++@@@-  #@@@.:@@@%..=@@@+ .+@@=...
         :@@@@@@@@@@@@- .#@@%.*       -@@#+=   =%@@:     @*@@#   -@@@=+@@*:  #@@@..@+@%  .:--. .+@@+.-.
         :@@@@@@@@@@%%-  #@@+@@@@     -@@##+   +%@%:     @@@@#   -@@%++@@%@@@@@@: .@-@%    .    +@@%%@@%.
         :@@@@@@@@@@#%-  #@@@%%%%     -@@%#+   +#%@@@@@+ +@@@#   -@@@++%%%@@@@@*.  #-@#:%@@%@+  +@@@@%%#.
         -@@@@@@@@@@*#-  #%@+-.       -@@#*+   *@#%%==+. @@@@%.  -@@@**@#%+-*%@@%. %%@%-%@@@@+ .+@#:=:
         :@@%#%@@@@@%%-  #@%+.        -@@*++   *@@@:.    #@@@%:  =@@@**@+#- .#@@@. =@@%=**@@%-  +@#-
         :@@#.-%@@@@#%-  #@++.        -@@%#+   +@@@: .   #@@@%= .+@@@##@@@- :%@@@. %@@@+.=@@%=  +@%-
         :@@#: -%@@@#%-  #@#*.        :%@@@+   =%@%:     *@@@@%+*@@@@##@@@- :%@@@. %@@%=.*@@#-  +%@=
         -@@#:  =@@%*#-  ##@%.        .*@@@+   :#@@-  .  .#@@@@@@@@@*-#@@@- :%@@@. @%@@*-+#@%=  +##*.
         -@@%-  .+@#-+-  #*%@#***:    :#@@@+   -%@@--.::  .-=#@@@#--.-#@@@- -%@@%. +-:*%%#+*   .+#%@#**#.
        .+@@#:   :#@%%-  *#####*#.    -@@@@+   .=#%----        .     -#@@@-:-%@@@.  -*%#%%*:    =#####*#.
          .:.      ...                 .:::.                         .=**+:-.-+++.
                                                                         . . .
        """;

    public static void Banner()
    {
        var version = typeof(ConsoleUi).Assembly.GetName().Version?.ToString(3) ?? "";
        const string subtitle = "gestione utenti remota  ·  Windows/SMB  ·  Linux/SSH";

        var artLines = Art.Split('\n').Select(l => l.TrimEnd('\r')).ToArray();
        var artWidth = artLines.Max(l => l.Length);

        // Console larga: ASCII art originale. Più stretta: lettere compatte. Strettissima: una riga.
        if (FitsWidth(artWidth + 4))
            PrintTwoTone(artLines, ArtSplitColumn, artWidth, subtitle, version);
        else if (FitsWidth(72))
        {
            var rows = Enumerable.Range(0, 6)
                .Select(r => string.Concat("NETFORGE".Select(c => Glyphs[c][r])))
                .ToArray();
            var split = string.Concat("NET".Select(c => Glyphs[c][0])).Length;
            PrintTwoTone(rows, split, rows.Max(r => r.Length), subtitle, version);
        }
        else
        {
            WriteColored(ConsoleColor.Cyan, "NET");
            WriteColored(ConsoleColor.DarkYellow, "FORGE");
            Console.WriteLine($"  v{version} — {subtitle}\n");
        }
    }

    /// <summary>Stampa righe con "NET" (colonne &lt; split) in toni freddi e "FORGE" in toni caldi, sfumati dall'alto in basso.</summary>
    private static void PrintTwoTone(string[] lines, int split, int width, string subtitle, string version)
    {
        lock (WriteLock)
        {
            var prev = Console.ForegroundColor;
            Console.WriteLine();
            for (var row = 0; row < lines.Length; row++)
            {
                var shade = row * NetColors.Length / lines.Length;
                var line = lines[row];
                Console.Write("  ");
                Console.ForegroundColor = NetColors[shade];
                Console.Write(line.Length > split ? line[..split] : line);
                if (line.Length > split)
                {
                    Console.ForegroundColor = ForgeColors[shade];
                    Console.Write(line[split..]);
                }
                Console.WriteLine();
            }
            Console.ForegroundColor = ConsoleColor.DarkGray;
            Console.WriteLine($"  {subtitle}{new string(' ', Math.Max(1, width - subtitle.Length - version.Length - 1))}v{version}");
            Console.ForegroundColor = prev;
            Console.WriteLine();
        }
    }

    private static bool FitsWidth(int columns)
    {
        try { return Console.IsOutputRedirected || Console.WindowWidth >= columns; }
        catch { return true; }
    }

    public static void Info(string text) => Console.WriteLine(text);

    public static void Error(string text) => WriteColored(ConsoleColor.Red, text + "\n");

    public static void Success(string text) => WriteColored(ConsoleColor.Green, text + "\n");

    public static void Warn(string text) => WriteColored(ConsoleColor.Yellow, text + "\n");

    public static void PrintResult(OperationResult r)
    {
        var label = StatusLabel(r.Status);
        var color = r.Status switch
        {
            ResultStatus.Created or ResultStatus.PasswordChanged or ResultStatus.CredentialsOk => ConsoleColor.Green,
            ResultStatus.Deleted => ConsoleColor.Magenta,
            ResultStatus.Exists => ConsoleColor.DarkYellow,
            ResultStatus.Missing => ConsoleColor.Gray,
            _ => ConsoleColor.Red,
        };

        lock (WriteLock)
        {
            var prev = Console.ForegroundColor;
            Console.ForegroundColor = color;
            Console.Write($"[{label,-9}] ");
            Console.ForegroundColor = prev;
            Console.WriteLine($"{r.Host.Address,-18} {OsLabel(r.DetectedOs),-8} {r.Message}  ({r.Elapsed.TotalSeconds:0.0}s)");
        }
    }

    public static void PrintSummary(IReadOnlyCollection<OperationResult> results)
    {
        Console.WriteLine();
        var groups = results.GroupBy(r => r.Status).Select(g => $"{StatusLabel(g.Key).ToLowerInvariant()}: {g.Count()}");
        Console.WriteLine($"Riepilogo ({results.Count} host) — {string.Join(", ", groups)}");

        var failed = results.Where(r => r.Status == ResultStatus.Failed).ToList();
        if (failed.Count > 0)
        {
            WriteColored(ConsoleColor.Red, $"Host in errore ({failed.Count}):\n");
            foreach (var r in failed.OrderBy(r => r.Host.LineNumber))
                Console.WriteLine($"  riga {r.Host.LineNumber,-4} {r.Host.Address,-18} {r.Message}");
        }
    }

    private static string StatusLabel(ResultStatus s) => s switch
    {
        ResultStatus.CredentialsOk => "OK",
        ResultStatus.Created => "CREATO",
        ResultStatus.PasswordChanged => "PASSWORD",
        ResultStatus.Deleted => "ELIMINATO",
        ResultStatus.Exists => "ESISTE",
        ResultStatus.Missing => "ASSENTE",
        _ => "ERRORE",
    };

    public static string OsLabel(OsType os) => os switch
    {
        OsType.Windows => "windows",
        OsType.Linux => "linux",
        _ => "?",
    };

    public static string Ask(string prompt, string? defaultValue = null)
    {
        Console.Write(defaultValue is null ? $"{prompt}: " : $"{prompt} [{defaultValue}]: ");
        var line = ReadLine().Trim();
        return line.Length == 0 ? defaultValue ?? "" : line;
    }

    public static bool Confirm(string prompt)
    {
        Console.Write($"{prompt} [s/N]: ");
        var line = ReadLine().Trim().ToLowerInvariant();
        return line is "s" or "si" or "sì" or "y" or "yes";
    }

    /// <summary>
    /// ReadLine che non restituisce mai null: su console un null arriva da Ctrl+C e vale come riga vuota;
    /// con input rediretto significa fine dello stream, l'unico caso in cui il tool termina.
    /// </summary>
    private static string ReadLine()
    {
        var line = Console.ReadLine();
        if (line is not null) return line;
        if (Console.IsInputRedirected) throw new InputClosedException();
        Console.WriteLine();
        return "";
    }

    /// <summary>Legge una password senza mostrarla a video.</summary>
    public static string ReadPassword(string prompt)
    {
        Console.Write($"{prompt}: ");
        if (Console.IsInputRedirected)
            return ReadLine();

        var sb = new StringBuilder();
        while (true)
        {
            var key = Console.ReadKey(intercept: true);
            if (key.Key == ConsoleKey.Enter) break;
            if (key.Key == ConsoleKey.Backspace)
            {
                if (sb.Length > 0) { sb.Length--; Console.Write("\b \b"); }
                continue;
            }
            if (!char.IsControl(key.KeyChar))
            {
                sb.Append(key.KeyChar);
                Console.Write('*');
            }
        }
        Console.WriteLine();
        return sb.ToString();
    }

    private static void WriteColored(ConsoleColor color, string text)
    {
        lock (WriteLock)
        {
            var prev = Console.ForegroundColor;
            Console.ForegroundColor = color;
            Console.Write(text);
            Console.ForegroundColor = prev;
        }
    }
}
