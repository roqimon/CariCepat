using Microsoft.VisualStudio.TestTools.UnitTesting;
using QuickFind.SearchProviders.Documents;

namespace QuickFind.RegressionTests;

[TestClass]
public sealed class DocumentAccuracyTests
{
    internal static string L4400 => Environment.GetEnvironmentVariable("QUICKFIND_TEST_PDF")
        ?? @"D:\Bina Pertiwi\LLM\Tracktor\L Series\L4400\WSM L4400.pdf";

    [TestMethod]
    public async Task L4400_FindsBothVisualPhrasesOnPage50()
    {
        if (!File.Exists(L4400)) Assert.Inconclusive("Set QUICKFIND_TEST_PDF to the L4400 manual.");
        var provider = new FullTextDocumentSearchProvider();
        foreach (var query in new[] {
            "Use to fix the crankshaft sleeve of the diesel engine",
            "Use exclusively for removing or installing the crankshaft nut",
            "Code No : 07916-32091", "Application : Use to fix" })
        {
            var result = await provider.SearchContentAsync(new[] { L4400 }, query);
            Assert.AreEqual(1, result.Count, query);
            Assert.IsTrue(result[0].Matches.Any(m => m.PageNumber == 50), query);
        }
    }

    [TestMethod]
    public async Task Cache_DoesNotTreatSeparatedWordsAsAnExactPhrase()
    {
        await WithIndexedText("alpha gamma beta", indexer =>
            Assert.AreEqual(0, indexer.SearchCachedContent("alpha beta").Count));
    }

    [TestMethod]
    public async Task Cache_FindsTextBeyond100000Characters()
    {
        await WithIndexedText(new string('x', 110000) + " late document marker", indexer =>
            Assert.AreEqual(1, indexer.SearchCachedContent("late document marker").Count));
    }

    [TestMethod]
    public void Index_IgnoresInvalidFolderWithoutLosingValidRoots()
    {
        string root = Path.Combine(Path.GetTempPath(), "QuickFindInvalidRoot", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            using var indexer = new BackgroundContentIndexer(Path.Combine(root, "cache.json"));
            indexer.StartBackgroundIndexing(new[] { "invalid\0folder", root });
            Assert.IsTrue(SpinWait.SpinUntil(() => !indexer.IsRunning, TimeSpan.FromSeconds(5)));
        }
        finally { Directory.Delete(root, true); }
    }

    private static async Task WithIndexedText(string text, Action<BackgroundContentIndexer> assert)
    {
        string root = Path.Combine(Path.GetTempPath(), "QuickFindAccuracy", Guid.NewGuid().ToString("N"));
        string documents = Path.Combine(root, "documents");
        Directory.CreateDirectory(documents);
        await File.WriteAllTextAsync(Path.Combine(documents, "sample.txt"), text);
        try
        {
            using var indexer = new BackgroundContentIndexer(Path.Combine(root, "index.json"));
            indexer.StartBackgroundIndexing(new[] { documents });
            Assert.IsTrue(SpinWait.SpinUntil(() => !indexer.IsRunning, TimeSpan.FromSeconds(15)));
            assert(indexer);
        }
        finally { Directory.Delete(root, true); }
    }
}
