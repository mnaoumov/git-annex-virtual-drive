using System.Text.Json;

namespace GitAnnexVirtualDrive;

/// <summary>What the drive says about itself.</summary>
public sealed record StoreStatus
{
    public string? Commit { get; init; }

    public int Files { get; init; }

    public long TotalSize { get; init; }

    public int LocalFiles { get; init; }

    public int OutboxFiles { get; init; }

    public int WaitingFiles { get; init; }

    /// <summary>When the names were last compared with the repository, whether or not something had changed.</summary>
    public DateTime? RefreshedAt { get; init; }

    public string? RefreshError { get; init; }

    public string? LocalError { get; init; }

    /// <summary>When the last answer about missing copies was asked for. Null until the first answer.</summary>
    public DateTime? CopiesAskedAt { get; init; }

    public bool IsAskingCopies { get; init; }

    public string? CopiesError { get; init; }

    public bool IsRemotePaused { get; init; }

    public long RemoteBytes { get; init; }

    /// <summary>Paths that are not shown, because another name in their folder is the same to Windows.</summary>
    public string[] HiddenPaths { get; init; } = [];

    /// <summary>The drive's own changes. Null for a read-only drive.</summary>
    public ChangesStatus? Changes { get; init; }
}

/// <summary>Keeps the names and their states fresh by itself. Only <see cref="Changes"/> writes to the repository.</summary>
public sealed class Store : IDisposable
{
    private const string ANNEX_BRANCH = "refs/heads/git-annex";
    private const string STATE_FILE = "copies.json";
    private const int MINUTES_AFTER_ERROR = 5;
    private static readonly TimeSpan localScanPause = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan localScanPeriod = TimeSpan.FromHours(1);

    private readonly Settings settings;
    private readonly Action<string> log;
    private readonly Repository repository;
    private readonly List<FileSystemWatcher> watchers = [];
    private readonly Dictionary<string, WaitingFile> waiting = [];
    private readonly HashSet<string> hiddenWaiting = [];
    private readonly SemaphoreSlim repositoryGate = new(1);
    private string? head;
    private CopiesAnswer? copies;
    private DateTime copiesTriedAt;
    private DateTime? refreshedAt;
    private string? refreshError;
    private string? copiesError;
    private string? localError;
    private Task copiesTask = Task.CompletedTask;
    private DateTime localScannedAt;
    private volatile bool isLocalChanged = true;

    public Store(Settings settings, Func<string, string> toShownName, Action<string> log)
    {
        this.settings = settings;
        this.log = log;
        repository = new Repository(settings.Repository);
        Content = new ContentReader(settings.Content, repository);
        Tree = new Tree(toShownName, Content.IsKept);
        if (settings.Changes is not null)
        {
            Directory.CreateDirectory(settings.StateFolder);
            Changes = new Changes(settings.Changes, settings.StateFolder, repository, Tree, log);
        }
    }

    /// <summary>What an answer about missing copies was, for which state of the repository.</summary>
    private sealed record CopiesAnswer(string Head, string? AnnexBranch, DateTime AskedAt, string[] Question, string[] LackingPaths);

    public ContentReader Content { get; }

    public Tree Tree { get; }

    /// <summary>Changes the names, or null when the drive is read-only.</summary>
    public Changes? Changes { get; }

    /// <summary>Called after each look at the repository, outside the gate.</summary>
    public Action? Refreshed { get; set; }

    /// <summary>Reads everything for the first time. Throws when the repository cannot be read.</summary>
    public async Task LoadAsync(CancellationToken cancellation)
    {
        Directory.CreateDirectory(settings.StateFolder);
        ScanLocal();
        if (Changes is not null)
        {
            await Changes.RecoverAsync(cancellation);
        }

        var now = await ResolveHeadAsync();
        copies = ReadAnswer();

        // The saved answer belongs to an older commit. Its names come first, so that whatever is newer counts as new.
        var start = copies is not null && await repository.ResolveAsync(copies.Head) is not null ? copies.Head : now;
        copiesTriedAt = copies?.AskedAt ?? default;
        var lacking = (copies?.LackingPaths ?? []).ToHashSet();
        var files = await repository.GetChangesAsync(Repository.EMPTY_TREE, start);
        cancellation.ThrowIfCancellationRequested();
        lock (Tree.Gate)
        {
            foreach (var file in files)
            {
                Tree.SetCommitted(file.Path, new CommittedFile(file.Key!, file.Size, file.Time, lacking.Contains(file.Path)));
            }
        }

        head = start;
        await RefreshNamesAsync();
        Changes?.Replay();
        RefreshWaiting();
        refreshedAt = DateTime.UtcNow;
        log($"loaded {Tree.FileCount} files at {head}");
    }

    /// <summary>Looks for changes until it is cancelled. An error is kept for the status and tried again.</summary>
    public async Task RunAsync(CancellationToken cancellation)
    {
        WatchLocal();
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(settings.PollSeconds));
        try
        {
            do
            {
                await RefreshAsync(cancellation);
            }
            while (await timer.WaitForNextTickAsync(cancellation));
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            // The drive is being stopped.
        }

        await copiesTask;
        await (Changes?.WaitForAfterCommitAsync() ?? Task.CompletedTask);
    }

    /// <summary>Commits what is pending, for a drive that stops. What fails now stays in the journal for the next start.</summary>
    public async Task FinishAsync()
    {
        if (Changes is null)
        {
            return;
        }

        try
        {
            await CommitChangesAsync();
        }
        catch (Exception e)
        {
            log($"changes: kept for the next start: {e.Message}");
        }
    }

    /// <summary>Undoes a commit of the drive, or its last series. Pending changes are committed first, so they are the last one.</summary>
    public async Task<string> UndoAsync(string? commit)
    {
        if (Changes is null || head is null)
        {
            throw new InvalidOperationException(Changes is null ? "The drive is read-only." : "The drive is not loaded yet.");
        }

        await CommitChangesAsync();
        await repositoryGate.WaitAsync();
        try
        {
            await RefreshNamesAsync();
            return await Changes.UndoAsync(commit, () => head!, RefreshNamesAsync);
        }
        finally
        {
            repositoryGate.Release();
        }
    }

    /// <summary>One look at the repository, the waiting folder and the local stores.</summary>
    public async Task RefreshAsync(CancellationToken cancellation)
    {
        await repositoryGate.WaitAsync(cancellation);
        try
        {
            await RefreshNamesAsync();
            RefreshWaiting();
            if (Changes is not null)
            {
                await Changes.CommitAsync(isForced: false, () => head!, RefreshNamesAsync);
                Changes.RunAfterCommit(cancellation);
            }

            await StartCopiesQueryAsync(cancellation);
            refreshedAt = DateTime.UtcNow;
            SetError(ref refreshError, null, "refresh");
        }
        catch (Exception e)
        {
            SetError(ref refreshError, e.Message, "refresh");
        }
        finally
        {
            repositoryGate.Release();
        }

        var sinceScan = DateTime.UtcNow - localScannedAt;
        if (sinceScan > localScanPeriod || (isLocalChanged && sinceScan > localScanPause))
        {
            ScanLocal();
        }

        Refreshed?.Invoke();
    }

    /// <summary>Waits for a question about copies that is being answered.</summary>
    public Task WaitForCopiesAsync()
    {
        return copiesTask;
    }

    public StoreStatus GetStatus()
    {
        lock (Tree.Gate)
        {
            return new StoreStatus
            {
                Commit = head,
                Files = Tree.FileCount,
                TotalSize = Tree.TotalSize,
                LocalFiles = Tree.Root.LocalCount,
                OutboxFiles = Tree.Root.OutboxCount,
                WaitingFiles = waiting.Count,
                RefreshedAt = refreshedAt,
                RefreshError = refreshError,
                LocalError = localError,
                CopiesAskedAt = copies?.AskedAt,
                IsAskingCopies = !copiesTask.IsCompleted,
                CopiesError = copiesError,
                IsRemotePaused = Content.IsRemotePaused,
                RemoteBytes = Content.RemoteBytes,
                HiddenPaths = [.. Tree.Collisions, .. hiddenWaiting],
                Changes = Changes?.GetStatus()
            };
        }
    }

    public void Dispose()
    {
        foreach (var watcher in watchers)
        {
            watcher.Dispose();
        }

        Changes?.Dispose();
        repository.Dispose();
        repositoryGate.Dispose();
    }

    private async Task CommitChangesAsync()
    {
        await repositoryGate.WaitAsync();
        try
        {
            await RefreshNamesAsync();
            await Changes!.CommitAsync(isForced: true, () => head!, RefreshNamesAsync);
        }
        finally
        {
            repositoryGate.Release();
        }
    }

    private async Task<string> ResolveHeadAsync()
    {
        return await repository.ResolveAsync(Repository.HEAD) ?? throw new InvalidOperationException("The repository has no commit.");
    }

    private async Task RefreshNamesAsync()
    {
        var now = await ResolveHeadAsync();
        if (now != head && Changes is not null && await Changes.SettleAsync(now) is { } settled)
        {
            head = settled;
        }

        if (now != head)
        {
            var changes = await repository.GetChangesAsync(head!, now);
            lock (Tree.Gate)
            {
                Apply(changes);
                head = now;
            }

            log($"{changes.Count} changed paths up to {now}");
        }
    }

    // A key that some file had already keeps its state, so a rename changes nothing. A new key lacks copies until
    // git-annex says otherwise.
    private void Apply(List<CommittedChange> changes)
    {
        var keys = changes.Where(static change => change.Key is not null).Select(static change => change.Key!).ToHashSet();
        var known = Tree.GetLackingCopies(keys);
        foreach (var change in changes)
        {
            if (change.Key is null)
            {
                Tree.RemoveCommitted(change.Path);
            }
            else
            {
                var isLacking = known.TryGetValue(change.Key, out var state) ? state : !AnnexKey.IsInGit(change.Key);
                Tree.SetCommitted(change.Path, new CommittedFile(change.Key, change.Size, change.Time, isLacking));
            }
        }

        Tree.RetryCollisions();
    }

    private void RefreshWaiting()
    {
        if (settings.Outbox.WaitingFolder is not { } folder)
        {
            return;
        }

        var ignored = settings.Outbox.IgnoredNames.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var found = new Dictionary<string, WaitingFile>();
        foreach (var file in new DirectoryInfo(folder).EnumerateFiles("*", SearchOption.AllDirectories))
        {
            if (!ignored.Contains(file.Name))
            {
                found[Path.GetRelativePath(folder, file.FullName).Replace(Path.DirectorySeparatorChar, '/')] = new WaitingFile(file.FullName, file.Length, file.LastWriteTimeUtc);
            }
        }

        lock (Tree.Gate)
        {
            foreach (var path in waiting.Keys.Except(found.Keys).ToArray())
            {
                Tree.RemoveWaiting(path);
                waiting.Remove(path);
            }

            hiddenWaiting.Clear();
            foreach (var (path, file) in found)
            {
                if (waiting.GetValueOrDefault(path) == file)
                {
                    continue;
                }

                if (Tree.SetWaiting(path, file))
                {
                    waiting[path] = file;
                }
                else
                {
                    hiddenWaiting.Add(path);
                }
            }
        }
    }

    private async Task StartCopiesQueryAsync(CancellationToken cancellation)
    {
        var pause = copiesError is null ? settings.Outbox.CheckMinutes : Math.Min(settings.Outbox.CheckMinutes, MINUTES_AFTER_ERROR);
        if (!copiesTask.IsCompleted || DateTime.UtcNow - copiesTriedAt < TimeSpan.FromMinutes(pause))
        {
            return;
        }

        var branch = await repository.ResolveAsync(ANNEX_BRANCH);
        if (copies is not null && copiesError is null && copies.Head == head && copies.AnnexBranch == branch)
        {
            return;
        }

        copiesTriedAt = DateTime.UtcNow;
        copiesTask = AskCopiesAsync(head!, branch, copiesTriedAt, cancellation);
    }

    private async Task AskCopiesAsync(string askedHead, string? branch, DateTime askedAt, CancellationToken cancellation)
    {
        try
        {
            long generation;
            lock (Tree.Gate)
            {
                generation = Tree.Generation;
            }

            var paths = await repository.FindAsync(settings.Outbox.LackingCopies, cancellation);
            lock (Tree.Gate)
            {
                Tree.SetLackingCopies(paths, generation);
            }

            copies = new CopiesAnswer(askedHead, branch, askedAt, settings.Outbox.LackingCopies, [.. paths]);
            SaveAnswer(copies);
            SetError(ref copiesError, null, "copies");
            log($"{paths.Count} files lack copies, answered in {(DateTime.UtcNow - askedAt).TotalSeconds:F0} s");
            Refreshed?.Invoke();
        }
        catch (Exception e)
        {
            if (!cancellation.IsCancellationRequested)
            {
                SetError(ref copiesError, e.Message, "copies");
            }
        }
    }

    private CopiesAnswer? ReadAnswer()
    {
        try
        {
            var answer = JsonSerializer.Deserialize<CopiesAnswer>(File.ReadAllText(Path.Combine(settings.StateFolder, STATE_FILE)));
            return answer is not null && answer.Question.SequenceEqual(settings.Outbox.LackingCopies) ? answer : null;
        }
        catch (Exception e) when (e is IOException or JsonException)
        {
            return null;
        }
    }

    private void SaveAnswer(CopiesAnswer answer)
    {
        var path = Path.Combine(settings.StateFolder, STATE_FILE);
        File.WriteAllText(path + ".new", JsonSerializer.Serialize(answer));
        File.Move(path + ".new", path, overwrite: true);
    }

    private void ScanLocal()
    {
        // Set before the listing, so that a change during it asks for another one.
        isLocalChanged = false;
        try
        {
            if (Content.ScanLocal())
            {
                lock (Tree.Gate)
                {
                    Tree.RecountLocal();
                }

                log($"{Content.LocalKeyCount} keys are on this machine");
            }

            SetError(ref localError, null, "local stores");
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            isLocalChanged = true;
            SetError(ref localError, e.Message, "local stores");
        }

        localScannedAt = DateTime.UtcNow;
    }

    private void WatchLocal()
    {
        foreach (var folder in settings.Content.LocalObjects.Where(Directory.Exists))
        {
            var watcher = new FileSystemWatcher(folder)
            {
                IncludeSubdirectories = true,
                NotifyFilter = NotifyFilters.DirectoryName
            };
            watcher.Created += (_, _) => isLocalChanged = true;
            watcher.Deleted += (_, _) => isLocalChanged = true;
            watcher.Renamed += (_, _) => isLocalChanged = true;
            watcher.Error += (_, _) => isLocalChanged = true;
            watcher.EnableRaisingEvents = true;
            watchers.Add(watcher);
        }
    }

    // An error that stays the same is written to the log once.
    private void SetError(ref string? field, string? message, string what)
    {
        if (field != message)
        {
            log(message is null ? $"{what}: works again" : $"{what}: {message}");
            field = message;
        }
    }
}