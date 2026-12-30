using System.Text;

namespace GitAnnexVirtualDrive.Tests;

public sealed class ChangesTests : IDisposable
{
    private static readonly byte[] one = TestStore.GetContent(10, seed: 1);
    private static readonly byte[] two = TestStore.GetContent(20, seed: 2);
    private static readonly byte[] three = TestStore.GetContent(30, seed: 3);
    private readonly TestStore files = new();
    private readonly List<string> log = [];
    private ChangeSettings settings = new() { QuietSeconds = 1, MessagePrefix = "chore: ", ReadOnlyPaths = ["tools", "Books/Library"], FixedFolders = ["Audio/Music"] };
    private Store? store;

    public ChangesTests()
    {
        files.AddLink("a/one.bin", one);
        files.AddLink("a/deep/two.bin", two);
        files.AddLink("three.bin", three);
        files.StageBlob("notes.txt", "hello"u8.ToArray());
        files.StageBlob("tools/x.sh", "x"u8.ToArray());
        files.StageBlob("Books/Library/book.txt", "book"u8.ToArray());
        files.StageBlob("Audio/Music/song.txt", "song"u8.ToArray());
        files.SaveAnswer(files.Commit(), "a/one.bin");
        files.CheckOut();
    }

    private Store Current => store ?? throw new InvalidOperationException("Call LoadAsync first.");

    private Changes Drive => Current.Changes!;

    [Fact]
    public async Task ASeriesBecomesOneCommit()
    {
        var before = files.Head;
        await LoadAsync();
        Move("a/one.bin", "renamed.bin");
        Move("a/deep", "б/глибоко");
        Delete("notes.txt");
        Make("empty");
        Assert.Equal(before, files.Head);
        await CommitAsync();

        Assert.Equal(before, files.Run("rev-parse", "HEAD^").Trim());
        Assert.Equal(["Audio/Music/song.txt", "Books/Library/book.txt", "renamed.bin", "three.bin", "tools/x.sh", "б/глибоко/two.bin"], files.Files);
        Assert.Equal(TestStore.GetLink("renamed.bin", TestStore.GetKey(one)), files.Run("cat-file", "blob", "HEAD:renamed.bin"));
        Assert.Equal(TestStore.GetLink("б/глибоко/two.bin", TestStore.GetKey(two)), files.Run("cat-file", "blob", "HEAD:б/глибоко/two.bin"));
        AssertClean();

        // The state is the one from before, and nothing was asked again.
        Assert.Equal(["renamed.bin"], GetPaths(View.Outbox));
        Assert.Equal(0, Current.GetStatus().Changes!.Pending);
        Assert.NotNull(Current.Tree.FindShown("empty"));
        Assert.StartsWith("chore: change the names of 3 files in the drive\n\nmove a/one.bin -> renamed.bin\n", files.Run("log", "-1", "--format=%B"));
    }

    [Fact]
    public async Task ASeriesWaitsForAQuietTime()
    {
        settings = settings with { QuietSeconds = 3600 };
        var before = files.Head;
        await LoadAsync();
        Move("a/one.bin", "a/1.bin");
        await RefreshAsync();
        Assert.Equal(before, files.Head);
        Assert.Equal(1, Current.GetStatus().Changes!.Pending);

        await Current.FinishAsync();
        Assert.Equal("chore: rename one.bin to 1.bin", files.Run("log", "-1", "--format=%s").Trim());
    }

    [Fact]
    public async Task WhatIsBackWhereItWasIsNoCommit()
    {
        var before = files.Head;
        await LoadAsync();
        Move("a", "b");
        Move("b/one.bin", "one.bin");
        Move("one.bin", "b/one.bin");
        Move("b", "a");
        await CommitAsync();
        Assert.Equal(before, files.Head);
        Assert.Equal(0, new FileInfo(Journal).Length);
    }

    [Fact]
    public async Task NamesCanBeSwapped()
    {
        await LoadAsync();
        Swap();
        await CommitAsync();
        AssertSwapped();
    }

    [Fact]
    public async Task UndoPutsTheLastSeriesBackAndThenTheOneBefore()
    {
        await LoadAsync();
        var names = files.Files;
        var tree = files.Run("rev-parse", "HEAD^{tree}");
        Move("a", "first/a");
        await CommitAsync();
        var middle = files.Files;
        Delete("first/a/deep/two.bin");
        Swap("three.bin", "first/a/one.bin");

        // The pending changes are the last series.
        await Current.UndoAsync(null);
        Assert.Equal(middle, files.Files);
        Assert.Equal(middle, GetPaths(View.All));
        await Current.UndoAsync(null);
        Assert.Equal(names, files.Files);
        Assert.Equal(tree, files.Run("rev-parse", "HEAD^{tree}"));
        Assert.Equal(names, GetPaths(View.All));
        Assert.Equal(["a/one.bin"], GetPaths(View.Outbox));
        AssertClean();
        await Assert.ThrowsAsync<InvalidOperationException>(() => Current.UndoAsync(null));

        // An undo is a commit of the drive too, so it can be undone by its id.
        await Current.UndoAsync(files.Head);
        Assert.Equal(middle, files.Files);
    }

    [Fact]
    public async Task UndoRefusesWhatChangedSince()
    {
        await LoadAsync();
        Move("a/one.bin", "b.bin");
        await CommitAsync();
        files.AddLink("b.bin", three);
        var head = files.Commit();
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => Current.UndoAsync(null));
        Assert.Contains("b.bin", error.Message);
        Assert.Equal(head, files.Head);
        await Assert.ThrowsAsync<InvalidOperationException>(() => Current.UndoAsync(head));
    }

    [Fact]
    public async Task AKillBeforeTheCommitLosesNothing()
    {
        await LoadAsync();
        Swap();
        Make("empty");
        Delete("notes.txt");
        store!.Dispose();

        // A line that was being written when the power went out.
        File.AppendAllText(Journal, "{\"move\":\"thr");
        await LoadAsync();
        Assert.DoesNotContain("notes.txt", GetPaths(View.All));
        Assert.NotNull(Current.Tree.FindShown("empty"));
        await CommitAsync();
        AssertSwapped();
    }

    [Fact]
    public async Task AKillWhileTheCommitLandsNeitherLosesNorRepeatsIt()
    {
        var before = files.Head;
        await LoadAsync();
        Swap();

        // The commit is made, and git cannot take it in.
        var gitLock = Path.Combine(files.Repository, ".git", "index.lock");
        File.WriteAllText(gitLock, "");
        await RefreshAfterQuietAsync();
        Assert.Contains("index.lock", Current.GetStatus().Changes!.Error);
        Assert.Equal(before, files.Head);
        store!.Dispose();
        var journal = File.ReadAllBytes(Journal);
        File.Delete(gitLock);
        await LoadAsync();
        AssertSwapped();
        Assert.Equal(before, files.Run("rev-parse", "HEAD^").Trim());

        // Now it is killed after git took it in, and before the journal knew.
        store!.Dispose();
        File.WriteAllBytes(Journal, journal);
        var landed = files.Head;
        await LoadAsync();
        await CommitAsync();
        AssertSwapped();
        Assert.Equal(landed, files.Head);
    }

    [Fact]
    public async Task AnotherWriterKeepsWhatItWrote()
    {
        await LoadAsync();
        Move("a/one.bin", "b/target.bin");
        Move("a/deep/two.bin", "b/two.bin");
        Delete("three.bin");
        Delete("notes.txt");
        Move("Audio/Music/song.txt", "song.txt");

        // It takes one new name, edits a moved and a deleted file, removes a moved one, and has something staged.
        var added = TestStore.GetContent(40, seed: 4);
        var edited = TestStore.GetContent(50, seed: 5);
        files.AddLink("b/target.bin", added);
        files.AddLink("a/deep/two.bin", edited);
        files.AddLink("three.bin", edited);
        files.Remove("Audio/Music/song.txt");
        var other = files.Commit();
        files.AddLink("staged.bin", added);
        files.CheckOut();
        await CommitAsync();

        Assert.Equal(other, files.Run("rev-parse", "HEAD^").Trim());
        Assert.Equal(["Books/Library/book.txt", "b/target (2).bin", "b/target.bin", "b/two.bin", "three.bin", "tools/x.sh"], files.Files);
        Assert.Contains(TestStore.GetKey(added), files.Run("cat-file", "blob", "HEAD:b/target.bin"));
        Assert.Contains(TestStore.GetKey(one), files.Run("cat-file", "blob", "HEAD:b/target (2).bin"));
        Assert.Contains(TestStore.GetKey(edited), files.Run("cat-file", "blob", "HEAD:b/two.bin"));
        Assert.Equal("A  staged.bin", files.Run("status", "--porcelain", "--untracked-files=no").Trim());
        Assert.Equal(files.Files, GetPaths(View.All));
    }

    [Fact]
    public async Task AWriterThatComesInBetweenIsBuiltUpon()
    {
        // The hook runs between the making and the landing of the commit, and only once for the same changes.
        await LoadAsync();
        files.SetHook("pre-commit", """
            test -f .git/came && exit 1
            touch .git/came
            unset GIT_INDEX_FILE
            git commit --quiet --allow-empty --no-verify -m other
            """);
        Swap();
        await CommitAsync();
        AssertSwapped();
        Assert.Equal("other", files.Run("log", "-1", "--format=%s", "HEAD^").Trim());
    }

    [Fact]
    public async Task ARefusingHookKeepsTheChangesPending()
    {
        var before = files.Head;
        files.SetHook("pre-commit", "git diff --cached --name-only | grep '\\.md$' && echo 'no markdown' >&2 && exit 1\nexit 0");
        await LoadAsync();
        Move("notes.txt", "notes.md");
        await RefreshAfterQuietAsync();
        Assert.Contains("no markdown", Current.GetStatus().Changes!.Error);
        Assert.Equal(before, files.Head);
        Move("notes.md", "notes2.txt");
        await Current.FinishAsync();
        Assert.Contains("notes2.txt", files.Files);
        Assert.Null(Current.GetStatus().Changes!.Error);
        AssertClean();
    }

    [Fact]
    public async Task ACommandRunsAfterACommitUntilItWorks()
    {
        settings = settings with { AfterCommit = ["git", "tag", "--force", "published"] };
        await LoadAsync();
        await RefreshAsync();
        Assert.Empty(files.Run("tag"));
        Move("three.bin", "3.bin");
        await CommitAsync();
        await Drive.WaitForAfterCommitAsync();
        Assert.Equal(files.Head, files.Run("rev-parse", "published").Trim());

        store!.Dispose();
        settings = settings with { AfterCommit = ["git", "no-such-command"] };
        await LoadAsync();
        Move("3.bin", "4.bin");
        await CommitAsync();
        await Drive.WaitForAfterCommitAsync();
        Assert.Contains("no-such-command", Current.GetStatus().Changes!.AfterCommitError);
        store!.Dispose();
        settings = settings with { AfterCommit = ["git", "tag", "--force", "published"] };
        await LoadAsync();
        await RefreshAsync();
        await Drive.WaitForAfterCommitAsync();
        Assert.Equal(files.Head, files.Run("rev-parse", "published").Trim());
    }

    [Fact]
    public async Task RefusesWhatMayNotChange()
    {
        files.AddWaiting("a/waiting.bin", one);
        files.AddWaiting("three.bin", three);
        await LoadAsync();
        foreach (var path in new[] { "tools", "tools/x.sh", "Books", "Books/Library", "Books/Library/book.txt", "Audio", "Audio/Music" })
        {
            Assert.Equal(ChangeResult.Refused, Drive.Move(Find(path), Current.Tree.Root, "moved"));
            Assert.Equal(ChangeResult.Refused, Drive.Delete(Find(path)));
        }

        Assert.Equal(ChangeResult.Refused, Drive.Move(Find("notes.txt"), Find("tools"), "notes.txt"));
        Assert.Equal(ChangeResult.Refused, Drive.MakeFolder(Find("Books/Library"), "new"));
        Assert.Equal(ChangeResult.Refused, Drive.Move(Find("a"), Find("a/deep"), "a"));
        Assert.Equal(ChangeResult.Waiting, Drive.Move(Find("a"), Current.Tree.Root, "b"));
        Assert.Equal(ChangeResult.Waiting, Drive.Delete(Find("a/waiting.bin")));
        Assert.Equal(ChangeResult.Waiting, Drive.Delete(Find("three.bin")));
        Assert.Equal(ChangeResult.NotEmpty, Drive.Delete(Find("a")));
        Assert.Equal(ChangeResult.Exists, Drive.Move(Find("notes.txt"), Current.Tree.Root, "Three.bin"));
        Assert.Equal(ChangeResult.Exists, Drive.MakeFolder(Current.Tree.Root, "A"));
        Assert.Equal(ChangeResult.InvalidName, Drive.Move(Find("notes.txt"), Current.Tree.Root, ".gitignore"));
        Assert.Equal(ChangeResult.InvalidName, Drive.Move(Find("notes.txt"), Current.Tree.Root, new string('ж', 128)));
        Assert.Equal(ChangeResult.InvalidName, Drive.Move(Find("notes.txt"), Current.Tree.Root, "\uD800"));
        Assert.Equal(ChangeResult.Done, Drive.Move(Find("notes.txt"), Current.Tree.Root, "NOTES.txt"));
        Assert.Equal(ChangeResult.Done, Drive.Move(Find("Audio/Music/song.txt"), Current.Tree.Root, new string('ж', 127)));
        Assert.Equal(2, Current.GetStatus().Changes!.Pending);
    }

    [Fact]
    public async Task AnEmptiedFolderStaysUntilItIsDeleted()
    {
        await LoadAsync();
        Move("a/deep/two.bin", "two.bin");
        Assert.NotNull(Current.Tree.FindShown("a/deep"));
        await CommitAsync();
        store!.Dispose();
        await LoadAsync();
        Assert.Equal(ChangeResult.Done, Drive.Delete(Find("a/deep")));
        store!.Dispose();
        await LoadAsync();
        Assert.Null(Current.Tree.FindShown("a/deep"));
    }

    [Fact]
    public async Task AnAnswerAboutCopiesFindsAMovedFile()
    {
        await LoadAsync();
        var askedAt = Current.Tree.Generation;
        Move("a", "b");
        Current.Tree.SetLackingCopies(new HashSet<string> { "a/deep/two.bin" }, askedAt);
        Assert.Equal(["b/deep/two.bin"], GetPaths(View.Outbox));

        // An answer with the old paths says nothing about a file that was committed at a new one since.
        await CommitAsync();
        Current.Tree.SetLackingCopies(new HashSet<string> { "a/deep/two.bin" }, askedAt);
        Assert.Equal(["b/deep/two.bin"], GetPaths(View.Outbox));
    }

    public void Dispose()
    {
        store?.Dispose();
        files.Dispose();
    }

    private string Journal => Path.Combine(files.StateFolder, "changes.jsonl");

    private async Task LoadAsync()
    {
        store = new Store(files.GetSettings() with { Changes = settings }, static name => name, log.Add);
        await store.LoadAsync(TestContext.Current.CancellationToken);
    }

    private Task RefreshAsync()
    {
        return Current.RefreshAsync(TestContext.Current.CancellationToken);
    }

    private async Task RefreshAfterQuietAsync()
    {
        await Task.Delay(TimeSpan.FromSeconds(settings.QuietSeconds + 0.1), TestContext.Current.CancellationToken);
        await RefreshAsync();
    }

    private async Task CommitAsync()
    {
        await RefreshAfterQuietAsync();
        var status = Current.GetStatus();
        Assert.True(status is { RefreshError: null, Changes: { Error: null, Pending: 0 } }, string.Join('\n', log));
    }

    private Node Find(string path)
    {
        return Current.Tree.FindShown(path) ?? throw new FileNotFoundException(path);
    }

    private void Move(string from, string to)
    {
        var slash = to.LastIndexOf('/');
        var folder = to[..Math.Max(slash, 0)];
        if (Current.Tree.FindShown(folder) is null)
        {
            Make(folder);
        }

        Assert.Equal(ChangeResult.Done, Drive.Move(Find(from), Find(folder), to[(slash + 1)..]));
    }

    private void Delete(string path)
    {
        Assert.Equal(ChangeResult.Done, Drive.Delete(Find(path)));
    }

    private void Make(string path)
    {
        var slash = path.LastIndexOf('/');
        Assert.Equal(ChangeResult.Done, Drive.MakeFolder(Find(path[..Math.Max(slash, 0)]), path[(slash + 1)..]));
    }

    private void Swap(string first = "a/one.bin", string second = "three.bin")
    {
        Move(first, "between");
        Move(second, first);
        Move("between", second);
    }

    private void AssertSwapped()
    {
        Assert.Equal(TestStore.GetLink("a/one.bin", TestStore.GetKey(three)), files.Run("cat-file", "blob", "HEAD:a/one.bin"));
        Assert.Equal(TestStore.GetLink("three.bin", TestStore.GetKey(one)), files.Run("cat-file", "blob", "HEAD:three.bin"));
        Assert.Equal(TestStore.GetKey(three), Find("a/one.bin").Key);
        Assert.Equal(TestStore.GetKey(one), Find("three.bin").Key);
        AssertClean();
    }

    private void AssertClean()
    {
        Assert.Equal("", files.Run("status", "--porcelain"));
    }

    private string[] GetPaths(View view)
    {
        return [.. Tree.Files(Current.Tree.Root).Where(node => node.IsIn(view)).Select(static node => node.GetPath('/')).OrderBy(static path => path, new Bytes())];
    }

    // The order of git.
    private sealed class Bytes : IComparer<string>
    {
        public int Compare(string? x, string? y)
        {
            return Encoding.UTF8.GetBytes(x!).AsSpan().SequenceCompareTo(Encoding.UTF8.GetBytes(y!));
        }
    }
}
