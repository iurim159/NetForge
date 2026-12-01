using System.Net.Sockets;
using System.Text;
using NetForge.Core;

namespace NetForge.Detection;

/// <summary>
/// Rilevamento rapido dell'OS tramite probe TCP (nessun pacchetto speciale, nessun privilegio richiesto):
///  - solo 445 aperta           -> Windows
///  - solo 22 aperta            -> Linux
///  - entrambe                  -> banner SSH: "OpenSSH_for_Windows" => Windows, altrimenti Linux (es. Samba)
/// Usato quando la colonna OS del CSV è vuota o "auto". Base per il prossimo step (scansione senza colonna OS).
/// </summary>
public static class OsDetector
{
    public static async Task<OsType> DetectAsync(string address, TimeSpan timeout, CancellationToken ct)
    {
        var smbTask = IsPortOpenAsync(address, 445, timeout, ct);
        var sshTask = ReadSshBannerAsync(address, 22, timeout, ct);
        await Task.WhenAll(smbTask, sshTask);

        var smb = smbTask.Result;
        var banner = sshTask.Result;

        return (smb, banner) switch
        {
            (true, null) => OsType.Windows,
            (false, not null) => OsType.Linux,
            (true, not null) => banner.Contains("Windows", StringComparison.OrdinalIgnoreCase) ? OsType.Windows : OsType.Linux,
            _ => OsType.Unknown,
        };
    }

    public static async Task<bool> IsPortOpenAsync(string address, int port, TimeSpan timeout, CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(timeout);
        try
        {
            using var tcp = new TcpClient();
            await tcp.ConnectAsync(address, port, cts.Token);
            return true;
        }
        catch { return false; }
    }

    /// <summary>Restituisce il banner SSH (es. "SSH-2.0-OpenSSH_8.9p1 Ubuntu"), "" se la porta è aperta ma senza banner, null se chiusa.</summary>
    private static async Task<string?> ReadSshBannerAsync(string address, int port, TimeSpan timeout, CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(timeout);
        try
        {
            using var tcp = new TcpClient();
            await tcp.ConnectAsync(address, port, cts.Token);
            try
            {
                var buf = new byte[256];
                var n = await tcp.GetStream().ReadAsync(buf, cts.Token);
                return Encoding.ASCII.GetString(buf, 0, n).Trim();
            }
            catch { return ""; }
        }
        catch { return null; }
    }
}
