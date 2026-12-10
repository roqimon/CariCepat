using Microsoft.VisualStudio.TestTools.UnitTesting;
using QuickFind.ApplicationCore.Services;

namespace QuickFind.RegressionTests;

[TestClass]
public sealed class ProviderFallbackTests
{
    [TestMethod]
    public async Task StartFallbackWhenPrimaryUnavailable_DoesNotStartFallbackIfPrimaryConnectsDuringRetry()
    {
        int connectionChecks = 0;
        int fallbackStarts = 0;

        await ProviderFallbackPolicy.StartFallbackWhenPrimaryUnavailableAsync(
            () => ++connectionChecks >= 2,
            () => fallbackStarts++,
            maxAttempts: 3,
            retryDelay: TimeSpan.Zero,
            CancellationToken.None);

        Assert.AreEqual(2, connectionChecks);
        Assert.AreEqual(0, fallbackStarts);
    }

    [TestMethod]
    public async Task StartFallbackWhenPrimaryUnavailable_StartsFallbackAfterAllConnectionAttemptsFail()
    {
        int connectionChecks = 0;
        int fallbackStarts = 0;

        await ProviderFallbackPolicy.StartFallbackWhenPrimaryUnavailableAsync(
            () =>
            {
                connectionChecks++;
                return false;
            },
            () => fallbackStarts++,
            maxAttempts: 3,
            retryDelay: TimeSpan.Zero,
            CancellationToken.None);

        Assert.AreEqual(3, connectionChecks);
        Assert.AreEqual(1, fallbackStarts);
    }
}
