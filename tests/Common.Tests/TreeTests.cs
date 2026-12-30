namespace GitAnnexVirtualDrive.Tests;

public sealed class TreeTests
{
    private static readonly DateTime time = new(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc);
    private readonly HashSet<string> kept = [];
    private readonly Tree tree;

    public TreeTests()
    {
        tree = new Tree(static name => name.Replace(':', '_'), kept.Contains);
    }

    [Fact]
    public void CountsEachViewInEveryFolder()
    {
        kept.Add("kept");
        Set("a/b/one", "kept");
        Set("a/two", "far", isLacking: true);
        tree.SetWaiting("a/c/three", new WaitingFile("x", 7, time));

        Assert.Equal(3, tree.FileCount);
        Assert.Equal(1 + 1 + 7, tree.TotalSize);
        Assert.Equal((1, 2), (tree.Root.LocalCount, tree.Root.OutboxCount));
        Assert.True(tree.FindShown("A/B")!.IsIn(View.Local));
        Assert.False(tree.FindShown("a/b")!.IsIn(View.Outbox));

        tree.RemoveCommitted("a/b/one");
        tree.RemoveCommitted("a/two");
        tree.RemoveWaiting("a/c/three");
        Assert.Equal((0, 0L, 0, 0), (tree.FileCount, tree.TotalSize, tree.Root.LocalCount, tree.Root.OutboxCount));
        Assert.Empty(tree.Root.Children!);
    }

    [Fact]
    public void KeepsACommittedFileWhenItsWaitingCopyGoes()
    {
        tree.SetWaiting("a", new WaitingFile("x", 7, time));
        Set("a", "key");
        Assert.True(tree.FindShown("a")!.IsIn(View.Outbox));
        tree.RemoveWaiting("a");
        Assert.False(tree.FindShown("a")!.IsIn(View.Outbox));
        Assert.Equal(1, tree.FindShown("a")!.Size);
        Assert.Equal(1, tree.TotalSize);
    }

    [Fact]
    public void AnAnswerAboutCopiesNeverJudgesANewerFile()
    {
        Set("old", "1");
        Set("safe", "2", isLacking: true);
        var askedAt = tree.Generation;
        Set("new", "3", isLacking: true);

        tree.SetLackingCopies(new HashSet<string> { "old", "gone" }, askedAt);
        Assert.True(tree.FindShown("old")!.IsIn(View.Outbox));
        Assert.False(tree.FindShown("safe")!.IsIn(View.Outbox));
        Assert.True(tree.FindShown("new")!.IsIn(View.Outbox));
    }

    [Fact]
    public void ShowsAHiddenNameOnceTheOtherIsGone()
    {
        Set("Name", "1");
        Set("name", "2");
        Set("a:b", "3");
        Set("a_b", "4");
        Assert.Equal(["a_b", "name"], tree.Collisions);

        tree.RemoveCommitted("Name");
        tree.RetryCollisions();
        Assert.Equal("2", tree.FindShown("NAME")!.Key);
        Assert.Equal(["a_b"], tree.Collisions);

        tree.RemoveCommitted("a_b");
        Assert.Empty(tree.Collisions);
        Assert.Equal("3", tree.FindShown("a_b")!.Key);
    }

    [Fact]
    public void ReportsWhatComesAndGoesInEachView()
    {
        var events = new List<string>();
        tree.Changed = (node, view, change) => events.Add($"{view} {change} {node.GetPath('/')}");
        Set("a/one", "1", isLacking: true);
        Assert.Contains("All Added a", events);
        Assert.Contains("All Added a/one", events);
        Assert.Contains("Outbox Added a", events);
        Assert.Contains("Outbox Added a/one", events);

        events.Clear();
        tree.SetLackingCopies(new HashSet<string>(), tree.Generation);
        Assert.Equal(["Outbox Removed a/one", "Outbox Removed a"], events);

        events.Clear();
        tree.RemoveCommitted("a/one");
        Assert.Contains("All Removed a/one", events);
        Assert.Contains("All Removed a", events);
    }

    [Fact]
    public void AMoveCarriesTheCountsAndIsReportedInEachView()
    {
        kept.Add("kept");
        Set("a/b/one", "kept", isLacking: true);
        Set("a/two", "far");
        var events = new List<string>();
        tree.Changed = (node, view, change) => events.Add($"{view} {change} {node.GetPath('/')}");
        tree.Move(tree.FindShown("a/b")!, tree.Root, "c");
        Assert.Contains("Local Removed a/b", events);
        Assert.Contains("Local Removed a", events);
        Assert.Contains("Local Added c", events);
        Assert.Contains("Outbox Added c", events);
        Assert.Equal((0, 0), (tree.FindShown("a")!.LocalCount, tree.FindShown("a")!.OutboxCount));
        Assert.Equal((1, 1), (tree.FindShown("c")!.LocalCount, tree.Root.OutboxCount));
        Assert.Equal((2, 2L), (tree.FileCount, tree.TotalSize));

        tree.Delete(tree.FindShown("c/one")!);
        Assert.Equal((1, 1L, 0, 0), (tree.FileCount, tree.TotalSize, tree.Root.LocalCount, tree.Root.OutboxCount));
        Assert.Equal(["c"], tree.MadeFolders);
    }

    [Fact]
    public void ANameThatIsShownDifferentlyStaysAsItIsInAMove()
    {
        Set("a:b", "1");
        tree.Move(tree.FindShown("a_b")!, tree.MakeFolder(tree.Root, "folder"), "a_b");
        Assert.Equal([("a:b", "folder/a:b")], tree.GetPending().Select(static change => (change.From, change.To!)));
    }

    [Fact]
    public void FoldersOfTwoSpellingsKeepTheirCommittedPaths()
    {
        Set("Folder/one", "1");
        Set("folder/two", "2");
        tree.Move(tree.FindShown("folder")!, tree.Root, "moved");
        Assert.Equal([("Folder/one", "moved/one"), ("folder/two", "moved/two")], tree.GetPending().Select(static change => (change.From, change.To!)).Order());
        tree.RemoveCommitted("folder/two");
        Assert.Equal(1, tree.PendingCount);
    }

    private void Set(string path, string key, bool isLacking = false)
    {
        tree.SetCommitted(path, new CommittedFile(key, 1, time, isLacking));
    }
}
