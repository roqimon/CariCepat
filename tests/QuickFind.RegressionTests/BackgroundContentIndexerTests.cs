using Microsoft.VisualStudio.TestTools.UnitTesting;
using QuickFind.SearchProviders.Documents;

namespace QuickFind.RegressionTests;

[TestClass]
public sealed class BackgroundContentIndexerTests
{
    [TestMethod]
    public void LegacyIndex_StreamsIntoSqliteWithoutChangingOriginal()
    {
        string root = Path.Combine(Path.GetTempPath(), "QuickFindLegacyImport", Guid.NewGuid().ToString("N"));
        string docs = Path.Combine(root, "docs"); Directory.CreateDirectory(docs);
        string file = Path.Combine(docs, "sample.txt"), legacy = Path.Combine(root, "legacy.json");
        File.WriteAllText(file, "legacy complete phrase"); var info = new FileInfo(file);
        var entries = new[] { new CachedDocumentEntry { FullPath = file, FileSize = info.Length, LastWriteTimeUtc = info.LastWriteTimeUtc,
            Content = new() { ExtractorVersion = DocumentTextExtractor.Version, Sections = new() { new() { Text = "legacy complete phrase", Location = "Teks" } } } } };
        string original = System.Text.Json.JsonSerializer.Serialize(entries); File.WriteAllText(legacy, original);
        try
        {
            using var index = new BackgroundContentIndexer(Path.Combine(root, "index.sqlite"), legacy);
            index.StartBackgroundIndexing(new[] { docs });
            Assert.IsTrue(SpinWait.SpinUntil(() => !index.IsRunning, TimeSpan.FromSeconds(10)));
            Assert.AreEqual(0, index.Errors.Count, string.Join(";", index.Errors.Values));
            Assert.AreEqual(1, index.SearchCachedContent("legacy complete phrase").Count);
            Assert.AreEqual(original, File.ReadAllText(legacy));
        }
        finally { Directory.Delete(root, true); }
    }

    [TestMethod]
    public void Reload_DoesNotAllocateTheEntireDocumentCorpus()
    {
        string root = Path.Combine(Path.GetTempPath(), "QuickFindMemoryBound", Guid.NewGuid().ToString("N"));
        string docs = Path.Combine(root, "docs"), cache = Path.Combine(root, "cache.json");
        Directory.CreateDirectory(docs);
        for (int i = 0; i < 12; i++) File.WriteAllText(Path.Combine(docs, $"{i}.txt"), new string('a', 200000));
        try
        {
            using (var index = new BackgroundContentIndexer(cache))
            {
                index.StartBackgroundIndexing(new[] { docs });
                Assert.IsTrue(SpinWait.SpinUntil(() => !index.IsRunning, TimeSpan.FromSeconds(20)));
            }
            long before = GC.GetAllocatedBytesForCurrentThread();
            using var reload = new BackgroundContentIndexer(cache);
            long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
            Assert.AreEqual(12, reload.CachedCount);
            Assert.IsTrue(allocated < 2_000_000, $"Reload allocated {allocated:N0} bytes for a 2.4MB corpus; content must stay on disk.");
        }
        finally { Directory.Delete(root, true); }
    }

    [TestMethod]
    public void FailedTransaction_IsRetriedWithoutCachingUncommittedContent()
    {
        string root = Path.Combine(Path.GetTempPath(), "QuickFindSaveRetry", Guid.NewGuid().ToString("N"));
        string docs = Path.Combine(root, "docs"), cache = Path.Combine(root, "cache.json");
        Directory.CreateDirectory(docs);
        File.WriteAllText(Path.Combine(docs, "sample.txt"), "persistent background marker");
        try
        {
            using var index = new BackgroundContentIndexer(cache);
            using (var locked = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={cache};Pooling=False"))
            {
                locked.Open();
                using var transaction = locked.BeginTransaction();
                index.StartBackgroundIndexing(new[] { docs });
                Assert.IsTrue(SpinWait.SpinUntil(() => !index.IsRunning, TimeSpan.FromSeconds(10)));
                Assert.AreEqual(0, index.CachedCount, "Failed transactions must not appear committed.");
                Assert.IsTrue(index.Errors.ContainsKey(Path.Combine(docs, "sample.txt")));
            }
            index.StartBackgroundIndexing(new[] { docs });
            Assert.IsTrue(SpinWait.SpinUntil(() => !index.IsRunning, TimeSpan.FromSeconds(10)));
            Assert.AreEqual(1, index.CachedCount, "An unchanged scan must retry the previously uncommitted document.");
            using var reloaded = new BackgroundContentIndexer(cache);
            Assert.AreEqual(1, reloaded.SearchCachedContent("persistent background marker").Count);
        }
        finally { Directory.Delete(root, true); }
    }

    [TestMethod]
    public async Task StopBackgroundIndexing_CancelsActiveRun()
    {
        string root = Path.Combine(Path.GetTempPath(), "CariCepatContentIndexTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        string cachePath = Path.Combine(root, "cache", "content.json");
        for (int i = 0; i < 300; i++)
            await File.WriteAllTextAsync(Path.Combine(root, $"document-{i}.txt"), new string('x', 2048));

        try
        {
            using var indexer = new BackgroundContentIndexer(cachePath);
            indexer.StartBackgroundIndexing(new[] { root });
            Assert.IsTrue(indexer.IsRunning, "Index run should be observable immediately after starting.");

            indexer.StopBackgroundIndexing();

            Assert.IsTrue(SpinWait.SpinUntil(() => !indexer.IsRunning, TimeSpan.FromSeconds(5)), "Index run did not stop promptly after cancellation.");
            Assert.AreEqual(0, indexer.CachedCount, "A canceled scan should not finish indexing the remaining fixture documents.");
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [TestMethod]
    public async Task BackgroundIndexing_ReportsProgressAfterPersistedBatches()
    {
        string testRoot = Path.Combine(Path.GetTempPath(), "CariCepatContentIndexTests", Guid.NewGuid().ToString("N"));
        string root = Path.Combine(testRoot, "documents");
        Directory.CreateDirectory(root);
        string cachePath = Path.Combine(testRoot, "cache", "content.json");
        for (int i = 0; i < 120; i++)
            await File.WriteAllTextAsync(Path.Combine(root, $"progress-{i}.txt"), $"progress-token-{i}");

        try
        {
            using var indexer = new BackgroundContentIndexer(cachePath);
            int updates = 0;
            bool usedThreadPool = false;
            bool usedBackgroundIoMode = false;
            ThreadPriority observedPriority = ThreadPriority.Normal;
            indexer.IndexUpdated += () => {
                usedThreadPool |= Thread.CurrentThread.IsThreadPoolThread;
                usedBackgroundIoMode |= indexer.IsWindowsBackgroundModeActive;
                observedPriority = Thread.CurrentThread.Priority;
                Interlocked.Increment(ref updates);
            };
            indexer.StartBackgroundIndexing(new[] { root });

            Assert.IsTrue(SpinWait.SpinUntil(() => !indexer.IsRunning, TimeSpan.FromSeconds(25)), "Content index did not complete.");
            Assert.IsTrue(updates >= 2, "Index should report a persisted batch and the final completion update.");
            Assert.AreEqual(120, indexer.CachedCount);
            Assert.IsFalse(usedThreadPool, "Index extraction must not compete on the foreground search thread pool.");
            if (OperatingSystem.IsWindows()) Assert.IsTrue(usedBackgroundIoMode, "Windows background CPU/I/O mode was not active.");
            Assert.IsTrue(observedPriority is ThreadPriority.BelowNormal or ThreadPriority.Lowest,
                $"Indexer priority was {observedPriority}.");
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }
}
