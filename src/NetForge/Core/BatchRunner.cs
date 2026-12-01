using System.Diagnostics;
using NetForge.Detection;
using NetForge.Providers;

namespace NetForge.Core;

/// <summary>Esegue l'operazione su tutti gli host in parallelo, scegliendo il provider in base all'OS.</summary>
public sealed class BatchRunner(int parallelism, TimeSpan timeout)
{
    public event Action<OperationResult>? HostCompleted;

    public async Task<List<OperationResult>> RunAsync(IReadOnlyList<HostEntry> hosts, OperationRequest request, CancellationToken ct)
    {
        var results = new OperationResult[hosts.Count];
        var options = new ParallelOptions { MaxDegreeOfParallelism = parallelism, CancellationToken = ct };

        await Parallel.ForEachAsync(Enumerable.Range(0, hosts.Count), options, async (i, token) =>
        {
            var result = await RunOneAsync(hosts[i], request, token);
            results[i] = result;
            HostCompleted?.Invoke(result);
        });

        return [.. results];
    }

    private async Task<OperationResult> RunOneAsync(HostEntry host, OperationRequest request, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        var os = host.Os;
        try
        {
            if (os == OsType.Unknown)
            {
                os = await OsDetector.DetectAsync(host.Address, TimeSpan.FromSeconds(3), ct);
                if (os == OsType.Unknown)
                    throw new NetForgeException("OS non rilevato: porte 445 e 22 non raggiungibili");
            }
            else
            {
                // Controllo veloce della porta: la connessione SMB di Windows ignora i timeout e può attendere ~40s
                var port = os == OsType.Windows ? 445 : 22;
                if (!await OsDetector.IsPortOpenAsync(host.Address, port, TimeSpan.FromSeconds(3), ct))
                    throw new NetForgeException($"host non raggiungibile sulla porta {port}");
            }

            var provider = CreateProvider(os);

            if (request.Kind == OperationKind.VerifyCredentials)
            {
                var info = await provider.VerifyAsync(host, ct);
                return new OperationResult(host, os, ResultStatus.CredentialsOk, info, sw.Elapsed);
            }

            var nameError = Validation.ValidateUserName(request.TargetUser, os);
            if (nameError is not null)
                throw new NetForgeException(nameError);

            if (request.Kind == OperationKind.DeleteUser)
                Validation.EnsureDeletable(request.TargetUser, host, os);

            var (status, message) = await provider.ExecuteAsync(host, request, ct);
            return new OperationResult(host, os, status, message, sw.Elapsed);
        }
        catch (NetForgeException ex)
        {
            return new OperationResult(host, os, ResultStatus.Failed, ex.Message, sw.Elapsed);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return new OperationResult(host, os, ResultStatus.Failed, $"errore inatteso: {ex.Message}", sw.Elapsed);
        }
    }

    private IUserProvider CreateProvider(OsType os) => os switch
    {
        OsType.Windows when OperatingSystem.IsWindows() => new WindowsSmbProvider(),
        OsType.Windows => throw new NetForgeException("la gestione Windows via SMB richiede che NetForge giri su Windows"),
        OsType.Linux => new LinuxSshProvider(timeout: timeout),
        _ => throw new NetForgeException("OS non supportato"),
    };
}
