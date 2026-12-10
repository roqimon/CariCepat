using Microsoft.VisualStudio.TestTools.UnitTesting;
using QuickFind.SearchProviders.Native;
using System.Diagnostics;

namespace QuickFind.RegressionTests;

[TestClass]
public sealed class ProviderSeparationTests
{
    [TestMethod]
    public void NativeFileSearchProvider_CanBeCreatedWithoutStartingFullDriveIndex()
    {
        using var provider = new NativeFileSearchProvider(startIndexing: false);

        Assert.IsFalse(provider.IsIndexingStarted);
        Assert.IsFalse(provider.IsIndexingComplete);
    }

    [TestMethod]
    public async Task NativeFileSearchProvider_NotifiesWhenFallbackIndexCompletes()
    {
        string root = Path.Combine(Path.GetTempPath(), "CariCepatNativeIndexTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        await File.WriteAllTextAsync(Path.Combine(root, "completion-signal.txt"), "test");

        try
        {
            using var provider = new NativeFileSearchProvider(new[] { root }, startIndexing: false);
            var completed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            provider.IndexingCompleted += () => completed.TrySetResult();

            provider.StartIndexing();
            await completed.Task.WaitAsync(TimeSpan.FromSeconds(5));

            var results = await provider.SearchAsync("completion-signal", 10);
            Assert.IsTrue(results.Any(result => result.Title == "completion-signal.txt"));
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [TestMethod]
    public async Task NativeFileSearchProvider_SearchesIndexedBatchesBeforeFullScanCompletes()
    {
        string root = Path.Combine(Path.GetTempPath(), "CariCepatNativeIndexTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        await File.WriteAllTextAsync(Path.Combine(root, "early-result-token.txt"), "test");
        Directory.CreateDirectory(Path.Combine(root, "later-folder"));
        using var releaseIndexer = new ManualResetEventSlim(false);

        try
        {
            using var provider = new NativeFileSearchProvider(new[] { root }, startIndexing: false);
            var firstBatch = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var indexingCompleted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            provider.IndexingCompleted += () => indexingCompleted.TrySetResult();
            provider.IndexingProgress += _ =>
            {
                firstBatch.TrySetResult();
                releaseIndexer.Wait(TimeSpan.FromSeconds(5));
            };

            provider.StartIndexing();
            await firstBatch.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.IsFalse(provider.IsIndexingComplete);

            var results = await provider.SearchAsync("early-result-token", 10);
            Assert.IsTrue(results.Any(result => result.Title == "early-result-token.txt"));
            releaseIndexer.Set();
            await indexingCompleted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        }
        finally
        {
            releaseIndexer.Set();
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [TestMethod]
    public async Task NativeFileSearchProvider_DoesNotDuplicateItemsForOverlappingRoots()
    {
        string root = Path.Combine(Path.GetTempPath(), "CariCepatNativeIndexTests", Guid.NewGuid().ToString("N"));
        string nested = Path.Combine(root, "nested");
        Directory.CreateDirectory(nested);
        await File.WriteAllTextAsync(Path.Combine(nested, "unique-target.txt"), "test");

        try
        {
            using var provider = new NativeFileSearchProvider(new[] { root, nested });
            Assert.IsTrue(SpinWait.SpinUntil(() => provider.IsIndexingComplete, TimeSpan.FromSeconds(5)));

            var results = await provider.SearchAsync("unique-target", 10);

            Assert.AreEqual(1, results.Count(result => result.Title == "unique-target.txt"));
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [TestMethod]
    public async Task NativeFileSearchProvider_ReindexesFilesInsideRenamedFolder()
    {
        string root = Path.Combine(Path.GetTempPath(), "CariCepatNativeIndexTests", Guid.NewGuid().ToString("N"));
        string oldFolder = Path.Combine(root, "old-folder");
        string nestedFolder = Path.Combine(oldFolder, "nested");
        Directory.CreateDirectory(nestedFolder);
        await File.WriteAllTextAsync(Path.Combine(nestedFolder, "target-document.txt"), "content");

        try
        {
            using var provider = new NativeFileSearchProvider(new[] { root });
            Assert.IsTrue(SpinWait.SpinUntil(() => provider.IsIndexingComplete, TimeSpan.FromSeconds(5)), "Initial fixture index did not complete.");

            string newFolder = Path.Combine(root, "new-folder");
            Directory.Move(oldFolder, newFolder);
            string expectedPath = Path.Combine(newFolder, "nested", "target-document.txt");
            var stopwatch = Stopwatch.StartNew();
            while (stopwatch.Elapsed < TimeSpan.FromSeconds(5))
            {
                var results = await provider.SearchAsync("target-document", 10);
                if (results.Any(result => result.FullPath.Equals(expectedPath, StringComparison.OrdinalIgnoreCase)))
                    return;
                await Task.Delay(50);
            }

            Assert.Fail("A file under a renamed folder should remain searchable at its new path.");
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }
}
