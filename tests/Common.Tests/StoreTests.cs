using System.Text;

namespace GitAnnexVirtualDrive.Tests;

public sealed class StoreTests : IDisposable
{
    private readonly TestStore files = new();
    private readonly List<string> log = [];
    private Store? store;

    private Store Current => store ?? throw new InvalidOperationException("Call LoadAsync first.");

    [Fact]
    public async Task ShowsANewCommitByItself()
    {
        files.Add("a/old", TestStore.GetContent(10));
        files.StageBlob("notes.txt", "hello"u8.ToArray());
        files.Commit();
        await LoadAsync();
        Assert.Equal(["a/old", "notes.txt"], GetPaths(View.All));
        Assert.Empty(GetPaths(View.Outbox));

        files.Remove("a/old");
        files.Add("b/нове.bin", TestStore.GetContent(20, seed: 2));
        files.Commit();
        await RefreshAsync();
        Assert.Equal(["b/нове.bin", "notes.txt"], GetPaths(View.All));
        Assert.Equal(["b/нове.bin"], GetPaths(View.Outbox));
        Assert.Equal(20, Current.Tree.FindShown("b/нове.bin")!.Size);
    }

    [Fact]
    public async Task ReadsAFileThatGitHolds()
    {
        files.StageBlob("notes.txt", "hello"u8.ToArray());
        files.Commit();
        await LoadAsync();
        var node = Current.Tree.FindShown("notes.txt")!;
        Assert.True(Current.Content.IsLocal(node.Key!));
        Assert.False(node.IsIn(View.Local));
        Assert.Equal("ell", Encoding.UTF8.GetString(await Current.Content.ReadRemoteAsync(node.Key!, node.Size, 1, 3)));
    }

    [Fact]
    public async Task ARenameKeepsTheStateAndARestartKnowsIt()
    {
        var safe = TestStore.GetContent(10, seed: 1);
        var lacking = TestStore.GetContent(10, seed: 2);
        files.Add("safe", safe, isLocal: true);
        files.Add("lacking", lacking);
        files.SaveAnswer(files.Commit(), "lacking");

        // These commits came while no drive was running.
        files.Remove("safe");
        files.Remove("lacking");
        files.Add("moved/safe", safe);
        files.Add("moved/lacking", lacking);
        files.Add("fresh", TestStore.GetContent(10, seed: 3));
        files.Commit();
        await LoadAsync();
        Assert.Equal(["fresh", "moved/lacking"], GetPaths(View.Outbox));
        Assert.Equal(["moved/safe"], GetPaths(View.Local));
    }

    [Fact]
    public async Task AWaitingFileIsShownUntilItGoes()
    {
        var content = TestStore.GetContent(30);
        files.StageBlob("notes.txt", "hello"u8.ToArray());
        files.Commit();
        var waiting = files.AddWaiting("in/new.bin", content);
        files.AddWaiting("in/desktop.ini", content);
        await LoadAsync();
        Assert.Equal(["in/new.bin"], GetPaths(View.Outbox));
        Assert.Equal(["in/new.bin", "notes.txt"], GetPaths(View.All));

        files.Add("in/new.bin", content);
        files.Commit();
        File.Delete(waiting);
        await RefreshAsync();
        Assert.Equal(["in/new.bin", "notes.txt"], GetPaths(View.All));
        Assert.Null(Current.Tree.FindShown("in/new.bin")!.Waiting);
    }

    [Fact]
    public async Task AnUnreadableRepositoryKeepsTheNamesAndIsReported()
    {
        files.Add("a", TestStore.GetContent(10));
        files.Commit();
        await LoadAsync();
        Directory.Move(files.WaitingFolder, files.WaitingFolder + "-away");
        await RefreshAsync();
        Assert.NotNull(Current.GetStatus().RefreshError);
        Assert.Equal(["a"], GetPaths(View.All));

        Directory.Move(files.WaitingFolder + "-away", files.WaitingFolder);
        await RefreshAsync();
        Assert.Null(Current.GetStatus().RefreshError);
    }

    [Fact]
    public async Task TheRepositoryIsNotWrittenTo()
    {
        files.Add("a", TestStore.GetContent(10));
        files.Commit();
        var before = GetRepositoryFiles();
        await LoadAsync();
        await RefreshAsync();
        Assert.Equal(before, GetRepositoryFiles());
    }

    public void Dispose()
    {
        store?.Dispose();
        files.Dispose();
    }

    private async Task LoadAsync()
    {
        store = new Store(files.GetSettings(), static name => name, log.Add);
        await store.LoadAsync(TestContext.Current.CancellationToken);
    }

    private async Task RefreshAsync()
    {
        await Current.RefreshAsync(TestContext.Current.CancellationToken);
        await Current.WaitForCopiesAsync();
    }

    private string[] GetPaths(View view)
    {
        return [.. Tree.Files(Current.Tree.Root).Where(node => node.IsIn(view)).Select(static node => node.GetPath('/')).Order(StringComparer.Ordinal)];
    }

    private string[] GetRepositoryFiles()
    {
        return [.. new DirectoryInfo(files.Repository).EnumerateFiles("*", SearchOption.AllDirectories).Select(static file => $"{file.FullName} {file.Length} {file.LastWriteTimeUtc:O}").Order(StringComparer.Ordinal)];
    }
}
