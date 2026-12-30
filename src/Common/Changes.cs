using System.Text;

namespace GitAnnexVirtualDrive;

/// <summary>What the drive says about its own changes.</summary>
public sealed record ChangesStatus
{
    /// <summary>Files with a change that is not in a commit yet.</summary>
    public int Pending { get; init; }

    /// <summary>Why the last commit or undo did not land. The changes are kept, and it is tried again.</summary>
    public string? Error { get; init; }

    /// <summary>Why the command after a commit failed. It is tried again.</summary>
    public string? AfterCommitError { get; init; }

    /// <summary>The last commit of the drive since it started.</summary>
    public string? LastCommit { get; init; }
}

/// <summary>
/// Changes of names through the drive. Each one is in the journal first and in the tree next. A series of them becomes one
/// commit on top of the current one. Whoever calls the asynchronous part takes care that only one call runs at a time.
/// </summary>
public sealed class Changes : IDisposable
{
    private const string JOURNAL_FILE = "changes.jsonl";
    private const string AFTER_COMMIT_FILE = "after-commit.txt";
    private const string GIT_NAME = ".git";
    private const int MAXIMUM_NAME_BYTES = 255;
    private const int ATTEMPTS = 5;
    private const int LANDING_ATTEMPTS = 10;
    private const int COMMIT_ID_LENGTH = 40;
    private static readonly TimeSpan landingPause = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan errorPause = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan afterCommitPause = TimeSpan.FromMinutes(5);
    private static readonly UTF8Encoding strictEncoding = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    private readonly ChangeSettings settings;
    private readonly Repository repository;
    private readonly Tree tree;
    private readonly Action<string> log;
    private readonly Journal journal;
    private readonly string afterCommitPath;
    private Landing? landing;
    private long lastChangeAt;
    private long retryAt;
    private long afterCommitAt;
    private string? error;
    private string? afterCommitError;
    private string? lastCommit;
    private string? approved;
    private Task afterCommitTask = Task.CompletedTask;

    public Changes(ChangeSettings settings, string stateFolder, Repository repository, Tree tree, Action<string> log)
    {
        this.settings = settings;
        this.repository = repository;
        this.tree = tree;
        this.log = log;
        journal = new Journal(Path.Combine(stateFolder, JOURNAL_FILE));
        afterCommitPath = Path.Combine(stateFolder, AFTER_COMMIT_FILE);
        tree.Displaced = (from, to) => log($"changes: {from} is {to} now, because a new commit has a file there");
    }

    /// <summary>A commit that is made and maybe not taken in yet. The changes are null for an undo.</summary>
    private sealed record Landing(string Commit, string Parent, IReadOnlyCollection<PendingChange>? Changes, int Covered, string[] Folders);

    /// <summary>Whether a path keeps its place and its name.</summary>
    public bool IsFixed(string path)
    {
        return IsReadOnly(path) || settings.ReadOnlyPaths.Concat(settings.FixedFolders).Any(kept => IsSameOrIn(kept, path));
    }

    /// <summary>Whether nothing at a path or in it can change.</summary>
    public bool IsReadOnly(string path)
    {
        return settings.ReadOnlyPaths.Any(kept => IsSameOrIn(path, kept));
    }

    public ChangeResult CheckMove(Node node, Node folder, string name)
    {
        if (!tree.IsAttached(node) || !tree.IsAttached(folder))
        {
            return ChangeResult.NotFound;
        }

        var target = Combine(folder, name);
        if (node.Parent is null || IsFixed(node.GetRepositoryPath()) || IsReadOnly(target) || IsIn(folder, node))
        {
            return ChangeResult.Refused;
        }

        if (!IsValidName(name))
        {
            return ChangeResult.InvalidName;
        }

        if (folder.Children!.TryGetValue(name, out var taken) && taken != node)
        {
            return ChangeResult.Exists;
        }

        if (node.IsFolder && tree.HasCollisionIn(node))
        {
            return ChangeResult.Refused;
        }

        return IsWaiting(node) ? ChangeResult.Waiting : ChangeResult.Done;
    }

    public ChangeResult CheckDelete(Node node)
    {
        if (!tree.IsAttached(node))
        {
            return ChangeResult.NotFound;
        }

        if (node.Parent is null || IsFixed(node.GetRepositoryPath()))
        {
            return ChangeResult.Refused;
        }

        if (node.IsFolder)
        {
            return node.Children!.Count > 0 || tree.HasCollisionIn(node) ? ChangeResult.NotEmpty : ChangeResult.Done;
        }

        return IsWaiting(node) ? ChangeResult.Waiting : ChangeResult.Done;
    }

    public ChangeResult Move(Node node, Node folder, string name)
    {
        var result = CheckMove(node, folder, name);
        if (result != ChangeResult.Done || (node.Parent == folder && node.Name == name))
        {
            return result;
        }

        var repositoryName = name == node.Name ? node.RepositoryName : name;
        return Make(new JournalEntry { Move = node.GetRepositoryPath(), To = Combine(folder, repositoryName) }, () => tree.Move(node, folder, name));
    }

    /// <summary>Deletes a file, or a folder that is empty.</summary>
    public ChangeResult Delete(Node node)
    {
        var result = CheckDelete(node);
        if (result != ChangeResult.Done)
        {
            return result;
        }

        var path = node.GetRepositoryPath();
        return node.IsFolder
            ? Make(new JournalEntry { Remove = path }, () => tree.RemoveFolder(node))
            : Make(new JournalEntry { Delete = path, Key = node.Key }, () => tree.Delete(node));
    }

    public ChangeResult MakeFolder(Node parent, string name)
    {
        if (!tree.IsAttached(parent))
        {
            return ChangeResult.NotFound;
        }

        if (parent.Children!.ContainsKey(name))
        {
            return ChangeResult.Exists;
        }

        var path = Combine(parent, name);
        return IsReadOnly(path) ? ChangeResult.Refused
            : !IsValidName(name) ? ChangeResult.InvalidName
            : Make(new JournalEntry { Make = path }, () => tree.MakeFolder(parent, name));
    }

    /// <summary>
    /// Finishes a commit that an earlier run may have left half taken in. Called before the names are read, because the
    /// changes in the journal are the ones that the repository does not have.
    /// </summary>
    public async Task RecoverAsync(CancellationToken cancellation)
    {
        if (journal.Entries.LastOrDefault(static entry => entry.Commit is not null) is not { } mark)
        {
            return;
        }

        var left = new Landing(mark.Commit!, mark.Parent!, null, mark.Covered, mark.Folders ?? []);
        var hasLanded = false;
        for (var attempt = 1; ; attempt++)
        {
            var head = await repository.ResolveAsync(Repository.HEAD);
            hasLanded = head is not null && await repository.IsAncestorAsync(left.Commit, head);
            if (hasLanded || head != left.Parent || attempt > LANDING_ATTEMPTS)
            {
                break;
            }

            try
            {
                await repository.FastForwardAsync(left.Commit);
            }
            catch (InvalidOperationException e)
            {
                log($"changes: {e.Message}");
                await Task.Delay(landingPause, cancellation);
            }
        }

        log($"changes: the commit {left.Commit} of the last run {(hasLanded ? "is in the repository" : "was dropped, and its changes are made again")}");
        lock (tree.Gate)
        {
            if (hasLanded)
            {
                WantAfterCommit(left.Commit);
                Uncover(left.Covered, left.Folders);
            }
            else
            {
                journal.Replace([.. journal.Entries.Where(static entry => entry.Commit is null)]);
            }
        }
    }

    /// <summary>Makes the changes of the journal again, in a tree that shows the current commit and nothing else.</summary>
    public void Replay()
    {
        lock (tree.Gate)
        {
            foreach (var entry in journal.Entries.Where(static entry => entry.IsChange))
            {
                Replay(entry);
            }

            if (tree.PendingCount > 0)
            {
                log($"changes: {tree.PendingCount} files have changes that are not in a commit yet");
            }

            lastChangeAt = Environment.TickCount64;
        }
    }

    /// <summary>Whether a landing commit is in the history of <paramref name="head"/>. Then its changes are settled.</summary>
    public async Task<string?> SettleAsync(string head)
    {
        if (landing is not { } current || (head != current.Commit && !await repository.IsAncestorAsync(current.Commit, head)))
        {
            return null;
        }

        lock (tree.Gate)
        {
            if (current.Changes is not null)
            {
                tree.Settle(current.Changes);
            }

            WantAfterCommit(current.Commit);
            Uncover(current.Covered, current.Folders);
        }

        landing = null;
        lastCommit = current.Commit;
        log($"changes: committed {current.Commit}, {current.Changes?.Count.ToString() ?? "an undo"}");

        // The tree shows the commit already, unless it is an undo.
        return current.Changes is null ? null : current.Commit;
    }

    /// <summary>
    /// Commits the pending changes when the series is over, or at once. <paramref name="getHead"/> is the commit that the
    /// tree shows, and <paramref name="refresh"/> brings the tree to the current one.
    /// </summary>
    public async Task CommitAsync(bool isForced, Func<string> getHead, Func<Task> refresh)
    {
        var now = Environment.TickCount64;
        if (!isForced && (now < retryAt || now - Interlocked.Read(ref lastChangeAt) < TimeSpan.FromSeconds(settings.QuietSeconds).TotalMilliseconds))
        {
            return;
        }

        try
        {
            for (var attempt = 1; ; attempt++)
            {
                if (landing is null && !await BuildAsync(getHead()))
                {
                    break;
                }

                if (await LandAsync(refresh))
                {
                    if (!isForced)
                    {
                        break;
                    }

                    // Changes may have come while this commit was made.
                    attempt = 0;
                }

                if (attempt == ATTEMPTS)
                {
                    throw new InvalidOperationException("Other writers were always first.");
                }
            }

            SetError(ref error, null, "changes");
        }
        catch (Exception e)
        {
            retryAt = Environment.TickCount64 + (long) errorPause.TotalMilliseconds;
            SetError(ref error, e.Message, "changes");
            if (isForced)
            {
                throw;
            }
        }
    }

    /// <summary>
    /// Undoes a commit of the drive with a new commit: the given one, or the last series that is not undone yet. Every
    /// pending change has to be committed before. Returns the commit that was undone.
    /// </summary>
    public async Task<string> UndoAsync(string? commit, Func<string> getHead, Func<Task> refresh)
    {
        var target = Choose(await repository.GetDriveCommitsAsync(), commit);
        for (var attempt = 1; ; attempt++)
        {
            var head = getHead();
            var edits = await Series.GetUndoAsync(repository, head, target);
            var id = await BuildAsync(head, edits, Series.GetUndoMessage(settings.MessagePrefix, target));
            Mark(new Landing(id, head, null, 0, []));
            if (await LandAsync(refresh))
            {
                return target;
            }

            if (attempt == ATTEMPTS)
            {
                throw new InvalidOperationException("Other writers were always first. Nothing was changed.");
            }
        }
    }

    /// <summary>Starts the command of the settings when a commit wants it. It runs in the background.</summary>
    public void RunAfterCommit(CancellationToken cancellation)
    {
        if (settings.AfterCommit.Length > 0 && afterCommitTask.IsCompleted && Environment.TickCount64 >= afterCommitAt && File.Exists(afterCommitPath))
        {
            afterCommitTask = RunAfterCommitAsync(cancellation);
        }
    }

    public Task WaitForAfterCommitAsync()
    {
        return afterCommitTask;
    }

    public ChangesStatus GetStatus()
    {
        return new ChangesStatus { Pending = tree.PendingCount, Error = error, AfterCommitError = afterCommitError, LastCommit = lastCommit };
    }

    public void Dispose()
    {
        journal.Dispose();
    }

    private static string Choose(List<DriveCommit> commits, string? wanted)
    {
        if (wanted is not null)
        {
            var found = commits.Where(commit => commit.Id.StartsWith(wanted, StringComparison.OrdinalIgnoreCase)).ToArray();
            return found.Length == 1 && wanted.Length <= COMMIT_ID_LENGTH ? found[0].Id : throw new InvalidOperationException($"{wanted} is not a commit of the drive.");
        }

        var undone = new HashSet<string>(StringComparer.Ordinal);
        foreach (var commit in commits.Where(commit => !undone.Contains(commit.Id)))
        {
            if (commit.Undoes is null)
            {
                return commit.Id;
            }

            undone.Add(commit.Undoes);
        }

        throw new InvalidOperationException("The drive has made no changes that can be undone.");
    }

    // The journal has the change before the tree shows it, and before the caller tells that it is done.
    private ChangeResult Make(JournalEntry entry, Action change)
    {
        try
        {
            journal.Append(entry);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            log($"changes: the journal cannot be written: {e.Message}");
            return ChangeResult.Failed;
        }

        tree.IsChanging = true;
        try
        {
            change();
        }
        finally
        {
            tree.IsChanging = false;
        }

        Interlocked.Exchange(ref lastChangeAt, Environment.TickCount64);
        return ChangeResult.Done;
    }

    private void Replay(JournalEntry entry)
    {
        if (entry.Make is not null)
        {
            tree.MakeFolder(entry.Make);
            return;
        }

        var path = entry.Move ?? entry.Delete ?? entry.Remove!;
        var node = tree.FindCurrent(path);
        if (entry.Remove is not null)
        {
            if (node is { IsFolder: true, Parent: not null, Children.Count: 0 })
            {
                tree.RemoveFolder(node);
            }

            return;
        }

        if (node?.Parent is null || IsWaiting(node) || (entry.Delete is not null && node.Key != entry.Key))
        {
            log($"changes: {path} is another one now, so its change is left out");
        }
        else if (entry.Delete is not null)
        {
            tree.Delete(node);
        }
        else
        {
            var to = entry.To!;
            var slash = to.LastIndexOf('/');
            tree.MakeFolder(to[..Math.Max(slash, 0)]);
            var name = to[(slash + 1)..];
            if (tree.FindCurrent(to[..Math.Max(slash, 0)]) is not { IsFolder: true } folder || IsIn(folder, node))
            {
                log($"changes: {to} cannot be made any more, so {path} stays");
                return;
            }

            var isFree = !folder.Children!.TryGetValue(tree.ToShownName(name), out var taken) || taken == node;
            tree.Move(node, folder, isFree ? name : tree.GetFreeName(folder, name));
        }
    }

    private async Task<bool> BuildAsync(string head)
    {
        PendingChange[] changes;
        JournalEntry[] entries;
        string[] folders;
        lock (tree.Gate)
        {
            changes = tree.GetPending();
            entries = [.. journal.Entries];
            folders = tree.MadeFolders;
            if (changes.Length == 0)
            {
                // Everything is back where it was, or only folders changed.
                if (entries.Any(static entry => entry.IsChange && entry.Make is null))
                {
                    Uncover(entries.Length, folders);
                }

                return false;
            }
        }

        var edits = await Series.GetEditsAsync(repository, head, changes);
        var commit = await BuildAsync(head, edits, Series.GetMessage(settings.MessagePrefix, entries, changes.Length));
        Mark(new Landing(commit, head, changes, entries.Length, folders));
        return true;
    }

    // The hook can take long. When another writer came in between, the same edits are not judged again, or a busy
    // writer would always be first.
    private async Task<string> BuildAsync(string head, List<Edit> edits, string message)
    {
        var commit = await repository.BuildCommitAsync(head, edits, message);
        var signature = Series.GetSignature(edits);
        if (signature != approved)
        {
            await repository.CheckCommitAsync(commit);
            approved = signature;
        }

        return commit;
    }

    // From here on a commit can land without this program, so the journal has to know it.
    private void Mark(Landing next)
    {
        lock (tree.Gate)
        {
            journal.Append(new JournalEntry { Commit = next.Commit, Parent = next.Parent, Covered = next.Covered, Folders = next.Folders });
        }

        landing = next;
    }

    // Returns whether the commit is in the repository. False means that another writer was first, so it is built again.
    private async Task<bool> LandAsync(Func<Task> refresh)
    {
        var current = landing!;
        Exception? failure = null;
        if (await repository.ResolveAsync(Repository.HEAD) == current.Parent)
        {
            try
            {
                await repository.FastForwardAsync(current.Commit);
            }
            catch (Exception e)
            {
                failure = e;
            }
        }

        await refresh();
        if (landing is null)
        {
            return true;
        }

        if (await repository.ResolveAsync(Repository.HEAD) == current.Parent)
        {
            throw failure ?? new InvalidOperationException($"git did not take in the commit {current.Commit}.");
        }

        landing = null;
        return false;
    }

    // Takes the lines out of the journal that a commit holds. The empty folders of that time stay.
    private void Uncover(int covered, string[] folders)
    {
        journal.Replace(
        [
            .. folders.Select(static folder => new JournalEntry { Make = folder }),
            .. journal.Entries.Skip(covered).Where(static entry => entry.IsChange)
        ]);
    }

    // The file stays until the command has worked, so a stop in between does not lose the wish.
    private void WantAfterCommit(string commit)
    {
        if (settings.AfterCommit.Length > 0)
        {
            File.WriteAllText(afterCommitPath, commit);
        }
    }

    private async Task RunAfterCommitAsync(CancellationToken cancellation)
    {
        try
        {
            var commit = await File.ReadAllTextAsync(afterCommitPath, cancellation);
            await repository.RunCommandAsync(settings.AfterCommit, cancellation);
            lock (tree.Gate)
            {
                // A commit that came while the command ran wants it again.
                if (File.ReadAllText(afterCommitPath) == commit)
                {
                    File.Delete(afterCommitPath);
                }
            }

            SetError(ref afterCommitError, null, "after the commit");
        }
        catch (Exception e)
        {
            afterCommitAt = Environment.TickCount64 + (long) afterCommitPause.TotalMilliseconds;
            if (!cancellation.IsCancellationRequested)
            {
                SetError(ref afterCommitError, e.Message, "after the commit");
            }
        }
    }

    private static bool IsWaiting(Node node)
    {
        return node.IsFolder ? Tree.Files(node).Any(static file => file.Waiting is not null) : node.Waiting is not null;
    }

    private static bool IsIn(Node? node, Node folder)
    {
        for (; node is not null; node = node.Parent)
        {
            if (node == folder)
            {
                return true;
            }
        }

        return false;
    }

    // Case does not count, as nowhere in the drive.
    private static bool IsSameOrIn(string path, string folder)
    {
        return path.StartsWith(folder, StringComparison.OrdinalIgnoreCase) && (path.Length == folder.Length || path[folder.Length] == '/');
    }

    private static string Combine(Node folder, string name)
    {
        return folder.Parent is null ? name : $"{folder.GetRepositoryPath()}/{name}";
    }

    private static bool IsValidName(string name)
    {
        try
        {
            return name.Length > 0 && !name.StartsWith(GIT_NAME, StringComparison.OrdinalIgnoreCase) && strictEncoding.GetByteCount(name) <= MAXIMUM_NAME_BYTES;
        }
        catch (EncoderFallbackException)
        {
            return false;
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
