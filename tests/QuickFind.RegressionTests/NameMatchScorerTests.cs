using Microsoft.VisualStudio.TestTools.UnitTesting;
using QuickFind.ApplicationCore.Services;

namespace QuickFind.RegressionTests;

[TestClass]
public sealed class NameMatchScorerTests
{
    private static int Score(string name, string path, string clause, bool isDirectory = false)
    {
        return NameMatchScorer.Score(name, path, NameMatchScorer.Tokenize(clause), clause, isDirectory);
    }

    [TestMethod]
    public void WholeWordKma_OutranksCamelCaseSubstring()
    {
        int document = Score("RPL FD30C-17 PT KMA TJ API API.xls", @"D:\Bina Pertiwi\Dokumen\RPL\RPL FD30C-17 PT KMA TJ API API.xls", "kma");
        int lodash = Score("isWeakMap.js", @"D:\Apps\Helper_Magang\node_modules\lodash-es\isWeakMap.js", "kma");

        Assert.IsTrue(document > 0, "KMA document must match");
        Assert.IsTrue(lodash > 0, "WeakMap still matches as a substring");
        Assert.IsTrue(document > lodash, $"whole word ({document}) must outrank substring in node_modules ({lodash})");
    }

    [TestMethod]
    public void DependencyAndBuildTrees_AreDemoted()
    {
        int projectDoc = Score("kma-laporan.docx", @"D:\Bina Pertiwi\Dokumen\kma-laporan.docx", "kma");
        int nodeModules = Score("kma-laporan.docx", @"D:\Apps\Helper\node_modules\pkg\kma-laporan.docx", "kma");

        Assert.IsTrue(projectDoc > nodeModules, $"project doc ({projectDoc}) must outrank node_modules copy ({nodeModules})");
        Assert.IsTrue(NameMatchScorer.PathNoisePenalty(@"D:\Apps\Helper\node_modules\pkg\x.js", false) >= 80);
        Assert.AreEqual(0, NameMatchScorer.PathNoisePenalty(@"D:\Bina Pertiwi\Dokumen\RPL\x.xls", false));
    }

    [TestMethod]
    public void ExactName_OutranksLongerNames()
    {
        int exact = Score("kma.xlsx", @"D:\Bina Pertiwi\Dokumen\kma.xlsx", "kma");
        int longer = Score("RPL FD30C-17 PT KMA TJ API API.xls", @"D:\Bina Pertiwi\Dokumen\RPL\RPL FD30C-17 PT KMA TJ API API.xls", "kma");

        Assert.IsTrue(exact > longer, $"exact name ({exact}) must outrank decoration ({longer})");
    }

    [TestMethod]
    public void MissingToken_DoesNotMatch()
    {
        Assert.AreEqual(0, Score("other.txt", @"D:\other.txt", "kma"));
        Assert.IsTrue(Score("kma report.docx", @"D:\kma report.docx", "kma report") > 0);
        Assert.AreEqual(0, Score("kma.docx", @"D:\kma.docx", "kma report"));
    }

    [TestMethod]
    public void FolderHit_StillMatchesWithLowerScore()
    {
        int folder = Score("KMA", @"D:\Bina Pertiwi\Dokumen\KMA", "kma", isDirectory: true);
        Assert.IsTrue(folder > 0);
    }

    [TestMethod]
    public void SystemTrees_AreDemoted()
    {
        int vote = Score("RPL FD30C-17 PT KMA TJ API API.xls", @"D:\Bina Pertiwi\Dokumen\RPL\RPL FD30C-17 PT KMA TJ API API.xls", "kma");
        int blockMap = Score("AppxBlockMap.xml", @"C:\Program Files\WindowsApps\SomeApp_1.0_x64\AppxBlockMap.xml", "kma");

        Assert.IsTrue(vote > blockMap, $"real KMA document ({vote}) must outrank WindowsApps noise ({blockMap})");
        Assert.IsTrue(NameMatchScorer.PathNoisePenalty(@"C:\Program Files\WindowsApps.tmp\App\x.xml", false) > 0);
    }
}
