namespace QuickFind.ApplicationCore.Services;

/// <summary>
/// Starts a fallback provider if the primary provider does not become available in time.
/// </summary>
public static class ProviderFallbackPolicy
{
    public static async Task StartFallbackWhenPrimaryUnavailableAsync(
        Func<bool> isPrimaryAvailable,
        Action startFallback,
        int maxAttempts,
        TimeSpan retryDelay,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(isPrimaryAvailable);
        ArgumentNullException.ThrowIfNull(startFallback);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxAttempts);
        ArgumentOutOfRangeException.ThrowIfLessThan(retryDelay, TimeSpan.Zero);

        for (int attempt = 0; attempt < maxAttempts; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (isPrimaryAvailable()) return;
            if (attempt + 1 < maxAttempts && retryDelay > TimeSpan.Zero)
                await Task.Delay(retryDelay, cancellationToken).ConfigureAwait(false);
        }

        cancellationToken.ThrowIfCancellationRequested();
        startFallback();
    }
}
