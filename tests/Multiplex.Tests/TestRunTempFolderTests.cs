using Multiplex.Tests.Shared;

namespace Multiplex.Tests;

/// <summary>
/// Issue #524: a test run deletes what earlier runs left in the temp folder,
/// and never a file of a run that is still going or of its own run.
/// </summary>
public sealed class TestRunTempFolderTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "test-run-folders-" + Guid.NewGuid().ToString("N"));

    public TestRunTempFolderTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { }
    }

    [Fact]
    public void ThisTestProcess_KeepsItsTempFilesInAFolderOfItsOwn()
    {
        Assert.NotNull(TestRunTempFolder.Current);
        Assert.Equal(TestRunTempFolder.Current, Path.TrimEndingDirectorySeparator(Path.GetTempPath()));
        Assert.Equal(TestRunTempFolder.RootName, Path.GetFileName(Path.GetDirectoryName(TestRunTempFolder.Current)));
    }

    [Fact]
    public void StartingARun_DeletesAnEndedRunWithItsFilesAndItsLock()
    {
        FolderWithAFile("ea111001", out var held);
        held.Dispose();

        var (folder, current) = TestRunTempFolder.StartRun(_root, "c0ffee01");
        using (current)
        {
            Assert.Equal([folder, folder + ".lock"], Directory.EnumerateFileSystemEntries(_root).Order(StringComparer.Ordinal));
        }
    }

    [Fact]
    public void AnotherRunThatIsStillGoing_IsKept()
    {
        var running = FolderWithAFile("a1111001", out var held);
        using (held)
        {
            TestRunTempFolder.DeleteEarlierRuns(_root, "c0ffee01");

            Assert.True(File.Exists(Path.Combine(running, "left", "behind.txt")));
        }
    }

    [Fact]
    public void AnEndedProcessOfTheSameRun_IsKept()
    {
        var sameRun = FolderWithAFile("c0ffee01", out var held);
        held.Dispose();

        TestRunTempFolder.DeleteEarlierRuns(_root, "c0ffee01");

        Assert.True(File.Exists(Path.Combine(sameRun, "left", "behind.txt")));
    }

    [Fact]
    public void AFolderThatLostItsLockFile_IsStillDeleted()
    {
        var earlier = FolderWithAFile("ea111001", out var held);
        held.Dispose();
        File.Delete(earlier + ".lock");

        TestRunTempFolder.DeleteEarlierRuns(_root, "c0ffee01");

        Assert.False(Directory.Exists(earlier));
    }

    [Fact]
    public void ProcessesThatCleanUpTogether_LeaveNoLockFileBehind()
    {
        for (var i = 0; i < 100; i++)
        {
            FolderWithAFile($"{i:x8}", out var held);
            held.Dispose();
        }

        Parallel.For(0, 8, _ => TestRunTempFolder.DeleteEarlierRuns(_root, "c0ffee01"));

        Assert.Empty(Directory.EnumerateFileSystemEntries(_root));
    }

    [Theory]
    [InlineData("unrelated")]
    [InlineData("notes-123-abcdef01")]
    [InlineData("abcdef01-123-nope")]
    public void UnrelatedFolders_AreNeverDeletedOrGivenALock(string name)
    {
        var unrelated = Directory.CreateDirectory(Path.Combine(_root, name)).FullName;
        var sentinel = Path.Combine(unrelated, "keep.txt");
        File.WriteAllText(sentinel, "keep");

        TestRunTempFolder.DeleteEarlierRuns(_root, "c0ffee01");

        Assert.Equal("keep", File.ReadAllText(sentinel));
        Assert.False(File.Exists(unrelated + ".lock"));
    }

    [Fact]
    public void AMissingRoot_IsNotAnError()
    {
        Assert.Null(Record.Exception(() => TestRunTempFolder.DeleteEarlierRuns(Path.Combine(_root, "never-made"), "c0ffee01")));
    }

    [Fact]
    public void TheProjectsOfOneDotnetTest_ShareARunId()
    {
        var first = OutputFolder("first", "4242_6f0c");
        var second = OutputFolder("second", "4242_6f0c");
        var otherRun = OutputFolder("other", "4242_91aa");

        var id = TestRunTempFolder.ResolveRunId(first, pid => pid == 4242);

        Assert.Equal(id, TestRunTempFolder.ResolveRunId(second, pid => pid == 4242));
        Assert.NotEqual(id, TestRunTempFolder.ResolveRunId(otherRun, pid => pid == 4242));
    }

    [Theory]
    [InlineData("4242_6f0c")]
    [InlineData("not an id")]
    [InlineData("")]
    [InlineData(null)]
    public void WithoutALiveDotnetTest_EachProcessIsARunOfItsOwn(string? staleId)
    {
        var output = OutputFolder("output", staleId);

        Assert.NotEqual(TestRunTempFolder.ResolveRunId(output, _ => false), TestRunTempFolder.ResolveRunId(output, _ => false));
    }

    private string FolderWithAFile(string runId, out FileStream held)
    {
        (var folder, held) = TestRunTempFolder.Create(_root, runId);
        Directory.CreateDirectory(Path.Combine(folder, "left"));
        File.WriteAllText(Path.Combine(folder, "left", "behind.txt"), "x");
        return folder;
    }

    private string OutputFolder(string name, string? runId)
    {
        var folder = Directory.CreateDirectory(Path.Combine(_root, name)).FullName;
        if (runId is not null)
        {
            File.WriteAllText(Path.Combine(folder, TestRunTempFolder.RunIdFileName), runId + Environment.NewLine);
        }

        return folder;
    }
}
