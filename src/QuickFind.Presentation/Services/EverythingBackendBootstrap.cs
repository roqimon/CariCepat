using System;
using System.Threading;
using System.Threading.Tasks;
using QuickFind.BackgroundServices;
using QuickFind.SearchProviders.Everything;

namespace QuickFind.Presentation.Services;

/// <summary>
/// Makes sure the bundled Everything backend really indexes files before the search window
/// relies on it.
///
/// Why this exists: Everything happily saves an index that contains no volume and no file
/// (the database ends up ~380 bytes). Every later launch loads that empty state, accepts the
/// IPC connection and answers every name query with the drive roots only. The old
/// "connected and returns at least one result" check passed on those drive roots, so the
/// native fallback index never started and newly created files on D:\ stayed invisible.
///
/// The two states are distinguishable through the result count:
///   count == 0          -> the instance is (re)building its index, keep waiting
///   count 1..63         -> drive roots only: stale empty database, quarantine and restart
///   count >= 64         -> usable index
/// </summary>
public static class EverythingBackendBootstrap
{
    public static async Task<bool> EnsureIndexUsableAsync(
        BackendManager backend,
        EverythingSearchProvider provider,
        TimeSpan initialWait,
        TimeSpan rebuildWait,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(backend);
        ArgumentNullException.ThrowIfNull(provider);

        int count = await WaitForCountAsync(provider, initialWait, logProgress: false, cancellationToken).ConfigureAwait(false);
        if (count >= EverythingSearchProvider.MinimumUsefulIndexItems) return true;

        if (!provider.IsConnected)
        {
            AppLogger.Log("Everything: backend tidak bisa dihubungi, memakai indeks native.");
            return false;
        }

        if (count > 0)
        {
            // Drive roots only: the loaded database holds no volume and no file.
            foreach (string path in backend.QuarantineEmptyIndexDatabase())
                AppLogger.Log("Everything: indeks kosong, database lama dipindahkan ke " + path);

            AppLogger.Log("Everything: me-restart backend agar indeks dibangun ulang.");
            provider.ResetConnection();
            backend.RestartBackend();
        }

        count = await WaitForCountAsync(provider, rebuildWait, logProgress: true, cancellationToken).ConfigureAwait(false);
        if (count >= EverythingSearchProvider.MinimumUsefulIndexItems)
        {
            AppLogger.Log("Everything: indeks siap, total item = " + count);
            return true;
        }

        AppLogger.Log("Everything: indeks tetap kosong (total item = " + count + "), memakai indeks native.");
        return false;
    }

    private static async Task<int> WaitForCountAsync(
        EverythingSearchProvider provider,
        TimeSpan timeout,
        bool logProgress,
        CancellationToken cancellationToken)
    {
        var deadline = DateTime.UtcNow + timeout;
        var nextLog = DateTime.UtcNow + TimeSpan.FromSeconds(15);
        int count = provider.GetTotalIndexedItems();

        while (count < EverythingSearchProvider.MinimumUsefulIndexItems && DateTime.UtcNow < deadline)
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (logProgress && DateTime.UtcNow >= nextLog)
            {
                nextLog = DateTime.UtcNow + TimeSpan.FromSeconds(15);
                AppLogger.Log("Everything: menunggu indeks selesai, total item = " + count);
            }

            try
            {
                await Task.Delay(300, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return count;
            }

            count = provider.GetTotalIndexedItems();
            if (!provider.IsConnected) return 0;
        }

        return count;
    }
}
