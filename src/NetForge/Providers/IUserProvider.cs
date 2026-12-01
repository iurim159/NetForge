using NetForge.Core;

namespace NetForge.Providers;

/// <summary>
/// Gestione utenti su un host remoto. Ogni implementazione lavora "agentless":
/// non copia file né installa nulla sulla macchina di destinazione.
/// </summary>
public interface IUserProvider
{
    OsType Os { get; }

    /// <summary>
    /// Si collega con le credenziali admin e verifica i privilegi, senza modificare nulla.
    /// Restituisce una descrizione dei privilegi; lancia NetForgeException se non utilizzabili.
    /// </summary>
    Task<string> VerifyAsync(HostEntry host, CancellationToken ct);

    Task<(ResultStatus Status, string Message)> ExecuteAsync(HostEntry host, OperationRequest request, CancellationToken ct);
}
