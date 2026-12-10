using Microsoft.VisualStudio.TestTools.UnitTesting;
using QuickFind.Presentation.ViewModels;
using QuickFind.SearchProviders.Applications;
using QuickFind.SearchProviders.Documents;
using QuickFind.SearchProviders.Native;

namespace QuickFind.RegressionTests;

[TestClass]
public sealed class FrontendStateTests
{
    [TestMethod]
    public void ContentSearchToggle_DoesNotStartOrCancelBackgroundIndexing()
    {
        string root = Path.Combine(Path.GetTempPath(), "QuickFindBackgroundState", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            using var files = new NativeFileSearchProvider(startIndexing: false);
            using var indexer = new BackgroundContentIndexer(Path.Combine(root, "index.json"));
            using var vm = new MainSearchViewModel(files, new ApplicationSearchProvider(), contentIndexer: indexer);
            vm.IsContentIndexingEnabled = true;
            Assert.IsFalse(indexer.IsRunning, "Cek isi controls querying, not the indexing scheduler.");
            vm.IsContentIndexingEnabled = false;
            string documents = Path.Combine(root, "documents");
            Directory.CreateDirectory(documents);
            for (int i = 0; i < 24; i++) File.WriteAllText(Path.Combine(documents, $"{i}.txt"), "background marker");
            vm.IsContentIndexingEnabled = true;
            indexer.StartBackgroundIndexing(new[] { documents });
            vm.IsContentIndexingEnabled = false;
            Assert.IsTrue(indexer.IsRunning, "Closing content search must not stop the background scan.");
            Assert.IsTrue(SpinWait.SpinUntil(() => !indexer.IsRunning, TimeSpan.FromSeconds(10)));
            Assert.AreEqual(24, indexer.CachedCount);
        }
        finally { Directory.Delete(root, true); }
    }

    [TestMethod]
    public void DisablingContentSearch_ResetsContentOnlyFilter()
    {
        string root = Path.Combine(Path.GetTempPath(), "QuickFindFrontendState", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            using var files = new NativeFileSearchProvider(startIndexing: false);
            using var vm = new MainSearchViewModel(files, new ApplicationSearchProvider(),
                contentIndexer: new BackgroundContentIndexer(Path.Combine(root, "index.json")));
            vm.ResultSourceFilter = "Isi";
            vm.IsContentIndexingEnabled = false;
            Assert.AreEqual("Semua", vm.ResultSourceFilter);
        }
        finally { Directory.Delete(root, true); }
    }
}
