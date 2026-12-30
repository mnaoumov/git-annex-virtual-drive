namespace GitAnnexVirtualDrive;

/// <summary>The three folders of the drive. Each shows the same paths, All with every file.</summary>
public enum View
{
    All,
    Local,
    Outbox
}

public enum TreeChange
{
    Added,
    Removed,
    Modified
}

/// <summary>A file that waits outside the repository, at its final path.</summary>
public sealed record WaitingFile(string FullPath, long Size, DateTime Time);

/// <summary>What the repository says about a file. The key is <c>git:</c> and a blob id for a file that git itself holds.</summary>
public sealed record CommittedFile(string Key, long Size, DateTime Time, bool LacksCopies);

/// <summary>
/// What the drive changed and the repository does not know yet: a committed path, and where it goes. The new path is null
/// for a deleted file.
/// </summary>
public sealed record PendingChange(string From, string? To, Node Node);

/// <summary>One file or folder. A folder also counts how many files below it are local or lack copies.</summary>
public sealed class Node
{
    private static long lastId;

    internal Node(string name, string repositoryName, bool isFolder)
    {
        Name = name;
        RepositoryName = repositoryName;
        Children = isFolder ? new Dictionary<string, Node>(StringComparer.OrdinalIgnoreCase) : null;
    }

    /// <summary>The name the drive shows.</summary>
    public string Name { get; internal set; }

    /// <summary>The name in the repository. It differs when the system of the drive does not allow it.</summary>
    public string RepositoryName { get; internal set; }

    public ulong Id { get; } = (ulong) Interlocked.Increment(ref lastId);

    public Node? Parent { get; internal set; }

    public Dictionary<string, Node>? Children { get; }

    public bool IsFolder => Children is not null;

    /// <summary>The key file name, <c>git:</c> and a blob id for a file that git itself holds, or null for one that only waits.</summary>
    public string? Key { get; internal set; }

    public WaitingFile? Waiting { get; internal set; }

    public long Size => Waiting?.Size ?? CommittedSize;

    public DateTime Time => Waiting?.Time ?? CommittedTime;

    public int LocalCount { get; internal set; }

    public int OutboxCount { get; internal set; }

    /// <summary>The path in the last commit, where it is not simply the path in the tree.</summary>
    internal string? CommittedPath { get; set; }

    /// <summary>Deleted through the drive. The node is out of the tree, and its path is in the last commit still.</summary>
    internal bool IsDeleted { get; set; }

    /// <summary>An empty folder that is shown all the same. A repository knows no empty folders.</summary>
    internal bool IsMade { get; set; }

    internal long CommittedSize { get; set; }

    internal DateTime CommittedTime { get; set; }

    internal bool LacksCopies { get; set; }

    /// <summary>Rises with every change of the key, so that an answer about copies never judges a newer file.</summary>
    internal long Generation { get; set; }

    internal Node[]? Sorted { get; set; }

    /// <summary>Whether a view shows this file, or a file below this folder.</summary>
    public bool IsIn(View view)
    {
        return view switch
        {
            View.Local => LocalCount > 0,
            View.Outbox => OutboxCount > 0,
            _ => true
        };
    }

    public string GetPath(char separator)
    {
        var parts = new Stack<string>();
        for (var node = this; node.Parent is not null; node = node.Parent)
        {
            parts.Push(node.Name);
        }

        return string.Join(separator, parts);
    }

    /// <summary>The path with the names of the repository.</summary>
    public string GetRepositoryPath()
    {
        var parts = new Stack<string>();
        for (var node = this; node.Parent is not null; node = node.Parent)
        {
            parts.Push(node.RepositoryName);
        }

        return string.Join('/', parts);
    }

    public Node[] GetSorted()
    {
        return Sorted ??= [.. Children!.Values.OrderBy(static child => child.Name, StringComparer.OrdinalIgnoreCase)];
    }
}

/// <summary>All names in memory. A caller holds <see cref="Gate"/> while it reads or changes them.</summary>
public sealed class Tree(Func<string, string> toShownName, Func<string, bool> isKept)
{
    private const char SEPARATOR = '/';
    private readonly SortedDictionary<string, CommittedFile> collisions = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Node> pending = new(StringComparer.Ordinal);
    private readonly HashSet<Node> madeFolders = [];
    private readonly Dictionary<string, bool> removedStates = new(StringComparer.Ordinal);
    private long generation;

    /// <summary>Called inside the gate for each file and folder that comes, goes or changes in a view.</summary>
    public Action<Node, View, TreeChange>? Changed { get; set; }

    /// <summary>Whether a change that a program asked for is being made. The system knows that one already.</summary>
    public bool IsChanging { get; set; }

    /// <summary>Called when a pending change had to take another name, because a new commit has a file there.</summary>
    public Action<string, string>? Displaced { get; set; }

    public Lock Gate { get; } = new();

    public Node Root { get; } = new("", "", isFolder: true);

    public int FileCount { get; private set; }

    public long TotalSize { get; private set; }

    /// <summary>Paths that cannot be shown, because another name in the folder differs from them only by case.</summary>
    public IReadOnlyCollection<string> Collisions => collisions.Keys;

    public long Generation => generation;

    public int PendingCount => pending.Count;

    /// <summary>The empty folders, by their paths in the repository.</summary>
    public string[] MadeFolders => [.. madeFolders.Select(static folder => folder.GetRepositoryPath()).Order(StringComparer.Ordinal)];

    public string ToShownName(string name)
    {
        return toShownName(name);
    }

    /// <summary>Finds a node by the names the drive shows, without regard to case.</summary>
    public Node? FindShown(string path)
    {
        return Find(path, static name => name);
    }

    /// <summary>Finds a node by its path in the last commit, wherever the drive has moved it since.</summary>
    public Node? FindCommitted(string path)
    {
        if (pending.TryGetValue(path, out var changed))
        {
            return changed.IsDeleted ? null : changed;
        }

        var node = Find(path, toShownName);
        return node is { IsFolder: false } && GetCommittedPath(node) == path ? node : null;
    }

    /// <summary>Finds a node by its path in the repository, with the pending changes.</summary>
    public Node? FindCurrent(string path)
    {
        return Find(path, toShownName);
    }

    public void SetCommitted(string path, CommittedFile file)
    {
        if (pending.TryGetValue(path, out var changed) && changed.IsDeleted)
        {
            if (changed.Key == file.Key)
            {
                return;
            }

            // Nobody has seen this version, so the delete does not count for it.
            pending.Remove(path);
        }

        var node = FindCommitted(path);
        if (node is null)
        {
            node = Ensure(path, isExact: true, out var isMerged, out var blocker);
            WaitingFile? waiting = null;
            if (node is null && blocker is { CommittedPath: { } from } && pending.GetValueOrDefault(from) == blocker)
            {
                waiting = blocker.Waiting;
                if (waiting is not null)
                {
                    Change(blocker, () => blocker.Waiting = null);
                }

                var old = blocker.GetRepositoryPath();
                Move(blocker, blocker.Parent!, GetFreeName(blocker.Parent!, blocker.RepositoryName));
                Displaced?.Invoke(old, blocker.GetRepositoryPath());
                node = Ensure(path, isExact: true, out isMerged, out _);
            }

            if (node is null)
            {
                collisions[path] = file;
                return;
            }

            node.CommittedPath = isMerged ? path : null;
            if (waiting is not null)
            {
                Change(node, () => node.Waiting = waiting);
            }
        }

        collisions.Remove(path);
        Change(node, () =>
        {
            node.LacksCopies = file.LacksCopies;
            node.Key = file.Key;
            node.CommittedSize = file.Size;
            node.CommittedTime = file.Time;
            node.Generation = ++generation;
        });
        var time = file.Time;
        for (var folder = node.Parent; folder is not null && folder.CommittedTime < time; folder = folder.Parent)
        {
            folder.CommittedTime = time;
        }
    }

    public void RemoveCommitted(string path)
    {
        if (collisions.Remove(path))
        {
            return;
        }

        var node = FindCommitted(path);
        pending.Remove(path);
        if (node is not { IsFolder: false, Key: not null })
        {
            return;
        }

        removedStates[node.Key] = node.LacksCopies;
        node.CommittedPath = null;
        Change(node, () =>
        {
            node.Key = null;
            node.LacksCopies = false;
            node.CommittedSize = 0;
            node.Generation = ++generation;
        });
        RemoveIfEmpty(node);
    }

    /// <summary>Shows the paths that could not be shown before, where the name in their way is gone.</summary>
    public void RetryCollisions()
    {
        foreach (var (path, file) in collisions.ToArray())
        {
            SetCommitted(path, file);
        }
    }

    /// <summary>For each of the keys that a file has now, or had since the start: whether it lacks copies.</summary>
    public Dictionary<string, bool> GetLackingCopies(IReadOnlySet<string> keys)
    {
        var result = new Dictionary<string, bool>();
        foreach (var node in Files(Root))
        {
            if (node.Key is not null && keys.Contains(node.Key))
            {
                result[node.Key] = node.LacksCopies || result.GetValueOrDefault(node.Key);
            }
        }

        foreach (var key in keys)
        {
            if (removedStates.TryGetValue(key, out var state))
            {
                result.TryAdd(key, state);
            }
        }

        return result;
    }

    /// <summary>
    /// Puts a waiting file at its path, over the committed file there if there is one. Returns false when a name is in its way.
    /// </summary>
    public bool SetWaiting(string path, WaitingFile file)
    {
        if (Ensure(path, isExact: false, out _, out _) is not { } node)
        {
            return false;
        }

        Change(node, () => node.Waiting = file);
        return true;
    }

    public void RemoveWaiting(string path)
    {
        if (Find(path, toShownName) is { Waiting: not null } node)
        {
            Change(node, () => node.Waiting = null);
            RemoveIfEmpty(node);
        }
    }

    /// <summary>
    /// Takes over an answer of git-annex that was asked for at <paramref name="askedAt"/>. A file that is newer than the
    /// question keeps its state.
    /// </summary>
    public void SetLackingCopies(IReadOnlySet<string> paths, long askedAt)
    {
        var lacking = new HashSet<Node>();
        foreach (var path in paths)
        {
            if (FindCommitted(path) is { } node)
            {
                lacking.Add(node);
            }
        }

        foreach (var node in Files(Root))
        {
            if (node.Generation <= askedAt && node.LacksCopies != lacking.Contains(node))
            {
                Change(node, () => node.LacksCopies = !node.LacksCopies, isContentChange: false);
            }
        }
    }

    /// <summary>Asks again which files are local.</summary>
    public void RecountLocal()
    {
        foreach (var node in Files(Root))
        {
            if (node.LocalCount != CountLocal(node))
            {
                Recount(node);
            }
        }
    }

    /// <summary>Whether a node is in the tree still. An open handle can outlive its file.</summary>
    public bool IsAttached(Node node)
    {
        for (; node.Parent is not null; node = node.Parent)
        {
            if (node.Parent.Children!.GetValueOrDefault(node.Name) != node)
            {
                return false;
            }
        }

        return node == Root;
    }

    /// <summary>Whether a folder holds a file that cannot be shown, so it is not as empty as it looks.</summary>
    public bool HasCollisionIn(Node folder)
    {
        var prefix = folder.GetRepositoryPath() + SEPARATOR;
        return collisions.Keys.Any(path => path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>A name like this one that nothing in the folder has.</summary>
    public string GetFreeName(Node folder, string name)
    {
        var extension = Path.GetExtension(name);
        var stem = name[..^extension.Length];
        for (var number = 2; ; number++)
        {
            var free = $"{stem} ({number}){extension}";
            if (!folder.Children!.ContainsKey(toShownName(free)))
            {
                return free;
            }
        }
    }

    /// <summary>Gives a file or a folder another place or name. The caller has checked that the name is free.</summary>
    public void Move(Node node, Node folder, string name)
    {
        Node[] files = node.IsFolder ? [.. Files(node)] : [node];
        foreach (var file in files)
        {
            file.CommittedPath ??= file.GetRepositoryPath();
        }

        var old = node.Parent!;
        Report(node, TreeChange.Removed);
        old.Children!.Remove(node.Name);
        old.Sorted = null;
        AddCounts(old, -node.LocalCount, -node.OutboxCount);

        // A name that only looks different on this system stays as it is in the repository.
        node.RepositoryName = name == node.Name ? node.RepositoryName : name;
        node.Name = toShownName(node.RepositoryName);
        node.Parent = folder;
        AddChild(folder, node);
        AddCounts(folder, node.LocalCount, node.OutboxCount);
        Report(node, TreeChange.Added);
        KeepIfEmpty(old);
        foreach (var file in files)
        {
            Track(file);
        }
    }

    /// <summary>Takes a committed file out of the tree.</summary>
    public void Delete(Node node)
    {
        node.CommittedPath ??= node.GetRepositoryPath();
        removedStates[node.Key!] = node.LacksCopies;
        var folder = node.Parent!;
        Report(node, TreeChange.Removed);
        folder.Children!.Remove(node.Name);
        folder.Sorted = null;
        AddCounts(folder, -node.LocalCount, -node.OutboxCount);
        TotalSize -= node.Size;
        FileCount--;
        KeepIfEmpty(folder);
        node.IsDeleted = true;
        Track(node);
    }

    public Node MakeFolder(Node parent, string name)
    {
        var folder = Attach(parent, name, isFolder: true);
        folder.CommittedTime = DateTime.UtcNow;
        KeepIfEmpty(folder);
        return folder;
    }

    /// <summary>Makes an empty folder by its path in the repository, with the folders above it. Does nothing when it is there.</summary>
    public void MakeFolder(string path)
    {
        var folder = Root;
        foreach (var part in path.Split(SEPARATOR, StringSplitOptions.RemoveEmptyEntries))
        {
            if (folder.Children!.TryGetValue(toShownName(part), out var child))
            {
                if (!child.IsFolder)
                {
                    return;
                }

                folder = child;
            }
            else
            {
                folder = MakeFolder(folder, part);
            }
        }
    }

    public void RemoveFolder(Node folder)
    {
        var parent = folder.Parent!;
        Detach(folder);
        KeepIfEmpty(parent);
    }

    /// <summary>What the drive changed since the last commit.</summary>
    public PendingChange[] GetPending()
    {
        return [.. pending.Select(static entry => new PendingChange(entry.Key, entry.Value.IsDeleted ? null : entry.Value.GetRepositoryPath(), entry.Value))];
    }

    /// <summary>Takes over that these changes are committed. What was changed again since then stays pending.</summary>
    public void Settle(IReadOnlyCollection<PendingChange> changes)
    {
        foreach (var change in changes)
        {
            pending.Remove(change.From);
        }

        foreach (var change in changes)
        {
            change.Node.CommittedPath = change.To;
            change.Node.Generation = ++generation;
            if (change.To is not null)
            {
                Track(change.Node);
            }
        }
    }

    public static IEnumerable<Node> Files(Node node)
    {
        var folders = new Stack<Node>([node]);
        while (folders.TryPop(out var folder))
        {
            foreach (var child in folder.Children!.Values)
            {
                if (child.IsFolder)
                {
                    folders.Push(child);
                }
                else
                {
                    yield return child;
                }
            }
        }
    }

    private Node? Find(string path, Func<string, string> toName)
    {
        var node = Root;
        foreach (var part in path.Split(SEPARATOR, StringSplitOptions.RemoveEmptyEntries))
        {
            if (node.Children is null || !node.Children.TryGetValue(toName(part), out var child))
            {
                return null;
            }

            node = child;
        }

        return node;
    }

    private static string GetCommittedPath(Node node)
    {
        return node.CommittedPath ?? node.GetRepositoryPath();
    }

    // Keeps the list of changes right after a file got its place. Back at its committed path it is no change.
    private void Track(Node file)
    {
        if (file.Key is null || file.CommittedPath is not { } from)
        {
            file.CommittedPath = null;
        }
        else if (!file.IsDeleted && from == file.GetRepositoryPath())
        {
            pending.Remove(from);
            file.CommittedPath = null;
        }
        else
        {
            pending[from] = file;
        }
    }

    private void Report(Node node, TreeChange change)
    {
        foreach (var view in Enum.GetValues<View>())
        {
            if (node.IsIn(view))
            {
                Changed?.Invoke(node, view, change);
            }
        }
    }

    // A program that empties a folder expects it to stay until it is deleted.
    private void KeepIfEmpty(Node folder)
    {
        if (folder.Parent is not null && folder.Children!.Count == 0)
        {
            folder.IsMade = true;
            madeFolders.Add(folder);
        }
    }

    private void AddChild(Node folder, Node child)
    {
        folder.Children!.Add(child.Name, child);
        folder.Sorted = null;
        if (folder.IsMade)
        {
            folder.IsMade = false;
            madeFolders.Remove(folder);
        }
    }

    /// <summary>
    /// The file at a path, made when it is missing. Null when the name is taken by a folder or by another file, which is
    /// the blocker then. The folders of two spellings are merged, as Windows does it.
    /// </summary>
    private Node? Ensure(string path, bool isExact, out bool isMerged, out Node? blocker)
    {
        isMerged = false;
        blocker = null;
        var folder = Root;
        var parts = path.Split(SEPARATOR, StringSplitOptions.RemoveEmptyEntries);
        foreach (var part in parts.AsSpan(0, parts.Length - 1))
        {
            if (!folder.Children!.TryGetValue(toShownName(part), out var child))
            {
                child = Attach(folder, part, isFolder: true);
            }

            if (!child.IsFolder)
            {
                blocker = child;
                RemoveEmptyFolders(folder);
                return null;
            }

            isMerged |= child.RepositoryName != part;
            folder = child;
        }

        if (!folder.Children!.TryGetValue(toShownName(parts[^1]), out var node))
        {
            return Attach(folder, parts[^1], isFolder: false);
        }

        if (node.IsFolder || (isExact && node.Key is not null && GetCommittedPath(node) != path))
        {
            blocker = node;
            return null;
        }

        return node;
    }

    private Node Attach(Node folder, string repositoryName, bool isFolder)
    {
        var node = new Node(toShownName(repositoryName), repositoryName, isFolder) { Parent = folder };
        AddChild(folder, node);
        FileCount += isFolder ? 0 : 1;
        Changed?.Invoke(node, View.All, TreeChange.Added);
        return node;
    }

    private void RemoveIfEmpty(Node node)
    {
        if (node.Key is null && node.Waiting is null)
        {
            var folder = node.Parent!;
            Detach(node);
            FileCount--;
            RemoveEmptyFolders(folder);
        }
    }

    private void RemoveEmptyFolders(Node folder)
    {
        while (folder.Parent is not null && folder.Children!.Count == 0 && !folder.IsMade)
        {
            var parent = folder.Parent;
            Detach(folder);
            folder = parent;
        }
    }

    // The parent stays set, because an open handle may still ask for the path.
    private void Detach(Node node)
    {
        Changed?.Invoke(node, View.All, TreeChange.Removed);
        node.Parent!.Children!.Remove(node.Name);
        node.Parent.Sorted = null;
        madeFolders.Remove(node);
    }

    private void Change(Node node, Action change, bool isContentChange = true)
    {
        var size = node.Size;
        change();
        TotalSize += node.Size - size;
        Recount(node);
        if (isContentChange)
        {
            Changed?.Invoke(node, View.All, TreeChange.Modified);
        }
    }

    private void Recount(Node node)
    {
        var local = CountLocal(node) - node.LocalCount;
        var outbox = (node.Waiting is not null || (node.Key is not null && node.LacksCopies) ? 1 : 0) - node.OutboxCount;
        if (local == 0 && outbox == 0)
        {
            return;
        }

        AddCounts(node, local, outbox);
    }

    private void AddCounts(Node node, int local, int outbox)
    {
        for (var current = node; current is not null; current = current.Parent)
        {
            current.LocalCount += local;
            current.OutboxCount += outbox;
            ReportView(current, View.Local, current.LocalCount, local);
            ReportView(current, View.Outbox, current.OutboxCount, outbox);
        }
    }

    // A node comes into a view with its first file there, and goes with its last one.
    private void ReportView(Node node, View view, int count, int change)
    {
        if (node.Parent is null || change == 0)
        {
            return;
        }

        if (count == 0)
        {
            Changed?.Invoke(node, view, TreeChange.Removed);
        }
        else if (count == change)
        {
            Changed?.Invoke(node, view, TreeChange.Added);
        }
    }

    private int CountLocal(Node node)
    {
        return node.Key is not null && isKept(node.Key) ? 1 : 0;
    }
}
