namespace GitAnnexVirtualDrive;

/// <summary>A file that waits outside the repository, at its final path.</summary>
public sealed record WaitingFile(string FullPath, long Size, DateTime Time);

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
    public string Name { get; }

    /// <summary>The name in the repository. It differs when the system of the drive does not allow it.</summary>
    public string RepositoryName { get; }

    public ulong Id { get; } = (ulong)Interlocked.Increment(ref lastId);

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

    internal long CommittedSize { get; set; }

    internal DateTime CommittedTime { get; set; }

    internal bool LacksCopies { get; set; }

    /// <summary>Rises with every change of the key, so that an answer about copies never judges a newer file.</summary>
    internal long Generation { get; set; }

    internal Node[]? Sorted { get; set; }

    public string GetPath(char separator)
    {
        var parts = new Stack<string>();
        for (var node = this; node.Parent is not null; node = node.Parent)
        {
            parts.Push(node.Name);
        }

        return string.Join(separator, parts);
    }

    public Node[] GetSorted()
    {
        return Sorted ??= [.. Children!.Values.OrderBy(static child => child.Name, StringComparer.OrdinalIgnoreCase)];
    }
}

/// <summary>All names in memory. A caller holds <see cref="Gate"/> while it reads or changes them.</summary>
public sealed class Tree(Func<string, string> toShownName, Func<string, bool> isLocal)
{
    private const char SEPARATOR = '/';
    private long generation;

    public Lock Gate { get; } = new();

    public Node Root { get; } = new("", "", isFolder: true);

    public int FileCount { get; private set; }

    public long TotalSize { get; private set; }

    /// <summary>Paths that cannot be shown, because another name in the folder differs from them only by case.</summary>
    public SortedSet<string> Collisions { get; } = new(StringComparer.Ordinal);

    public long Generation => generation;

    /// <summary>Finds a node by the names the drive shows, without regard to case.</summary>
    public Node? FindShown(string path)
    {
        return Find(path, static name => name);
    }

    /// <summary>Finds a node by its path in the repository.</summary>
    public Node? FindCommitted(string path)
    {
        var node = Find(path, toShownName);
        return node is not null && IsSameName(node, path) ? node : null;
    }

    public void SetCommitted(string path, string key, long size, DateTime time)
    {
        var node = Ensure(path);
        if (node is null)
        {
            Collisions.Add(path);
            return;
        }

        Change(node, () =>
        {
            node.LacksCopies = node.Key != key && key != "" && !key.StartsWith("git:", StringComparison.Ordinal);
            node.Key = key;
            node.CommittedSize = size;
            node.CommittedTime = time;
            node.Generation = ++generation;
        });
        for (var folder = node.Parent; folder is not null && folder.CommittedTime < time; folder = folder.Parent)
        {
            folder.CommittedTime = time;
        }
    }

    public void RemoveCommitted(string path)
    {
        Collisions.Remove(path);
        if (FindCommitted(path) is not { IsFolder: false } node)
        {
            return;
        }

        Change(node, () => node.Key = null);
        RemoveIfEmpty(node);
    }

    /// <summary>Puts a waiting file at its path, over the committed file there if there is one.</summary>
    public void SetWaiting(string path, WaitingFile file)
    {
        if (Ensure(path, isExact: false) is { } node)
        {
            Change(node, () => node.Waiting = file);
        }
        else
        {
            Collisions.Add(path);
        }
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
                Change(node, () => node.LacksCopies = !node.LacksCopies);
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
                Change(node, static () => { });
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

    // The folders of two spellings are merged, as Windows does it, so only the last name has to be the same.
    private static bool IsSameName(Node node, string path)
    {
        return path.AsSpan(path.LastIndexOf(SEPARATOR) + 1).SequenceEqual(node.RepositoryName);
    }

    /// <summary>The file at a path, made when it is missing. Null when the name is taken by a folder or by another spelling.</summary>
    private Node? Ensure(string path, bool isExact = true)
    {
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
                RemoveEmptyFolders(folder);
                return null;
            }

            folder = child;
        }

        if (!folder.Children!.TryGetValue(toShownName(parts[^1]), out var node))
        {
            return Attach(folder, parts[^1], isFolder: false);
        }

        return node.IsFolder || (isExact && node.Key is not null && node.RepositoryName != parts[^1]) ? null : node;
    }

    private Node Attach(Node folder, string repositoryName, bool isFolder)
    {
        var node = new Node(toShownName(repositoryName), repositoryName, isFolder) { Parent = folder };
        folder.Children!.Add(node.Name, node);
        folder.Sorted = null;
        FileCount += isFolder ? 0 : 1;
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

    private static void RemoveEmptyFolders(Node folder)
    {
        while (folder.Parent is not null && folder.Children!.Count == 0)
        {
            var parent = folder.Parent;
            Detach(folder);
            folder = parent;
        }
    }

    // The parent stays set, because an open handle may still ask for the path.
    private static void Detach(Node node)
    {
        node.Parent!.Children!.Remove(node.Name);
        node.Parent.Sorted = null;
    }

    private void Change(Node node, Action change)
    {
        var size = node.Size;
        change();
        TotalSize += node.Size - size;
        var local = CountLocal(node) - node.LocalCount;
        var outbox = (node.Waiting is not null || (node.Key is not null && node.LacksCopies) ? 1 : 0) - node.OutboxCount;
        if (local == 0 && outbox == 0)
        {
            return;
        }

        for (var current = node; current is not null; current = current.Parent)
        {
            current.LocalCount += local;
            current.OutboxCount += outbox;
        }
    }

    private int CountLocal(Node node)
    {
        return node.Key is not null && isLocal(node.Key) ? 1 : 0;
    }
}
