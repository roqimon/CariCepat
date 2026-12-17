using System.Runtime.InteropServices;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using QuickFind.SearchProviders.Everything;
using QuickFind.SearchProviders.Native;

namespace QuickFind.RegressionTests;

[TestClass]
public sealed class EverythingConnectionTests
{
    [DllImport("Everything3_x64.dll", ExactSpelling = true)]
    private static extern uint Everything3_GetLastError();

    [TestMethod]
    public void ProviderEntryPoints_ExistInBundledSdk()
    {
        // Guards against EntryPointNotFoundException: a wrong export name is swallowed by the
        // provider's catch blocks and silently turns every search into zero results.
        string dllPath = Path.Combine(AppContext.BaseDirectory, "Everything3_x64.dll");
        Assert.IsTrue(File.Exists(dllPath), $"Missing {dllPath}");

        string[] required =
        {
            "Everything3_ConnectW",
            "Everything3_DestroyClient",
            "Everything3_CreateSearchState",
            "Everything3_DestroySearchState",
            "Everything3_SetSearchTextW",
            "Everything3_SetSearchViewportCount",
            "Everything3_Search",
            "Everything3_DestroyResultList",
            "Everything3_GetResultListViewportCount",
            "Everything3_GetResultListCount",
            "Everything3_GetResultFullPathNameW",
            "Everything3_GetResultSize",
            "Everything3_GetResultDateModified",
            "Everything3_IsFolderResult",
        };

        IntPtr handle = NativeLibrary.Load(dllPath);
        try
        {
            foreach (string name in required)
                Assert.IsTrue(NativeLibrary.TryGetExport(handle, name, out _), $"Everything3_x64.dll has no export {name}");
        }
        finally
        {
            NativeLibrary.Free(handle);
        }
    }

    [TestMethod]
    public void StripEverythingOperators_KeepsOnlyUserTerms()
    {
        Assert.AreEqual("kmatest", EverythingSearchProvider.StripEverythingOperators("ext:pdf kmatest"));
        Assert.AreEqual("kmatest", EverythingSearchProvider.StripEverythingOperators("folder: kmatest"));
        Assert.AreEqual("laporan mingguan", EverythingSearchProvider.StripEverythingOperators("laporan mingguan"));
        Assert.AreEqual("kmatest", EverythingSearchProvider.StripEverythingOperators(
            "\"D:\\Docs\\\\\" ext:pdf;docx size:>=1kb dm:>=2026-12-10 !draft kmatest"));
        Assert.AreEqual(string.Empty, EverythingSearchProvider.StripEverythingOperators("ext:pdf"));
    }

    [TestMethod]
    public void ExistingQuickFindPipe_ConnectsThroughSdk()
    {
        if (Environment.GetEnvironmentVariable("QUICKFIND_TEST_EVERYTHING") != "1")
            Assert.Inconclusive("Set QUICKFIND_TEST_EVERYTHING=1 outside a sandbox that blocks named pipes.");
        if (!Directory.GetFiles(@"\\.\pipe\").Any(p => p.EndsWith("Everything IPC (QuickFind)", StringComparison.OrdinalIgnoreCase)))
            Assert.Inconclusive("No existing Everything QuickFind instance.");
        using var provider = new EverythingSearchProvider("QuickFind");
        bool connected = provider.TryConnect();
        Assert.IsTrue(connected, $"SDK error: 0x{Everything3_GetLastError():X8}");
    }

    [TestMethod]
    public async Task FilenameSearch_FindsL4400ThroughEverythingOrNativeFallback()
    {
        if (Environment.GetEnvironmentVariable("QUICKFIND_TEST_EVERYTHING") != "1")
            Assert.Inconclusive("Requires existing Everything outside sandbox.");
        using var provider = new EverythingSearchProvider("QuickFind");
        Assert.IsTrue(provider.TryConnect());
        var result = await provider.SearchAsync("WSM L4400", 20);
        Console.WriteLine($"Everything indexed items: {provider.HasIndexedItems()}; WSM L4400 results: {result.Count}");
        if (!File.Exists(DocumentAccuracyTests.L4400)) Assert.Inconclusive("L4400 manual unavailable.");
        if (!result.Any(r => r.FullPath.Equals(DocumentAccuracyTests.L4400, StringComparison.OrdinalIgnoreCase)))
        {
            using var fallback = new NativeFileSearchProvider(new[] { Path.GetDirectoryName(DocumentAccuracyTests.L4400)! });
            Assert.IsTrue(SpinWait.SpinUntil(() => fallback.IsIndexingComplete, TimeSpan.FromSeconds(10)));
            result = await fallback.SearchAsync("WSM L4400", 20);
            Console.WriteLine("Verified actual native filename fallback.");
        }
        Assert.IsTrue(result.Any(r => r.FullPath.Equals(DocumentAccuracyTests.L4400, StringComparison.OrdinalIgnoreCase)));
    }
}
