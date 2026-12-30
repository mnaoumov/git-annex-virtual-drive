using System.Security.Cryptography;
using System.Text;

namespace GitAnnexVirtualDrive;

/// <summary>Turns changes of names into a commit: what it does to each path, and what its message says.</summary>
public static class Series
{
    private const char SEPARATOR = '/';
    private const string LINK_MODE = "120000";
    private const string LINK_TARGET = ".git/annex/objects/";
    private const string UP = "../";
    private const int LISTED_CHANGES = 20;

    /// <summary>
    /// The edits for a list of changes on top of a commit. A link gets the way back to <c>.git</c> that its new depth needs.
    /// Everything else keeps its blob, so no content is read.
    /// </summary>
    public static async Task<List<Edit>> GetEditsAsync(Repository repository, string head, IReadOnlyCollection<PendingChange> changes)
    {
        var files = await repository.ListAsync(head);
        var result = new List<Edit>();
        var links = new List<(string Path, TreeEntry Entry)>();
        foreach (var change in changes)
        {
            var entry = files.GetValueOrDefault(change.From) ?? throw new InvalidOperationException($"{change.From} is not in the commit {head}.");
            result.Add(new Edit(change.From, null));
            if (change.To is null)
            {
                continue;
            }

            if (entry.Mode == LINK_MODE && GetDepth(change.From) != GetDepth(change.To))
            {
                links.Add((change.To, entry));
            }
            else
            {
                result.Add(new Edit(change.To, entry));
            }
        }

        var targets = await repository.ReadBlobsAsync([.. links.Select(static link => link.Entry.Id).Distinct()]);
        result.AddRange(links.Select(link => new Edit(link.Path, link.Entry, GetMovedLink(targets[link.Entry.Id], GetDepth(link.Path)))));
        Check(files, result, canReplace: false);
        return result;
    }

    /// <summary>The edits that put back what a commit changed. Throws when one of its paths was changed again since.</summary>
    public static async Task<List<Edit>> GetUndoAsync(Repository repository, string head, string commit)
    {
        var files = await repository.ListAsync(head);
        var changes = await repository.GetEntryChangesAsync(commit);
        var changed = changes.Where(change => files.GetValueOrDefault(change.Path) != change.New).Select(static change => change.Path).ToArray();
        if (changed.Length > 0)
        {
            throw new InvalidOperationException($"{commit} cannot be undone, because {changed.Length} of its paths changed again since, for example {changed[0]}. Nothing was changed.");
        }

        var result = changes.Select(static change => new Edit(change.Path, change.Old)).ToList();
        Check(files, result, canReplace: true);
        return result;
    }

    /// <summary>The same text for the same edits.</summary>
    public static string GetSignature(IEnumerable<Edit> edits)
    {
        var lines = edits.Select(static edit => $"{edit.Path}\0{edit.Entry}").Order(StringComparer.Ordinal);
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('\0', lines))));
    }

    /// <summary>What happened, for people: one change in full, of many the first ones.</summary>
    public static string GetMessage(string prefix, IReadOnlyCollection<JournalEntry> entries, int fileCount)
    {
        var lines = entries.Where(static entry => entry.Move is not null || entry.Delete is not null)
            .Select(static entry => entry.Delete is not null ? $"delete {entry.Delete}" : $"move {entry.Move} -> {entry.To}")
            .Select(static line => line.Replace('\n', ' '))
            .ToArray();
        var subject = entries.Count(static entry => entry.Move is not null || entry.Delete is not null) == 1
            ? GetSubject(entries.First(static entry => entry.Move is not null || entry.Delete is not null))
            : $"change the names of {fileCount} {(fileCount == 1 ? "file" : "files")} in the drive";
        var rest = lines.Length > LISTED_CHANGES ? $"\nand {lines.Length - LISTED_CHANGES} more" : "";
        return $"{prefix}{subject}\n\n{string.Join('\n', lines.Take(LISTED_CHANGES))}{rest}\n\n{Repository.SERIES_TRAILER}: {fileCount}\n";
    }

    public static string GetUndoMessage(string prefix, string commit)
    {
        return $"{prefix}undo the changes of {commit[..12]} in the drive\n\n{Repository.UNDO_TRAILER}: {commit}\n";
    }

    private static string GetSubject(JournalEntry entry)
    {
        var name = GetName(entry.Delete ?? entry.Move!);
        var text = entry.Delete is not null ? $"delete {name}"
            : name == GetName(entry.To!) ? $"move {name}"
            : $"rename {name} to {GetName(entry.To!)}";
        return text.Replace('\n', ' ');
    }

    private static string GetName(string path)
    {
        return path[(path.LastIndexOf(SEPARATOR) + 1)..];
    }

    private static int GetDepth(string path)
    {
        return path.Count(static character => character == SEPARATOR);
    }

    // Any other link, one that git-annex did not make, stays as it is.
    private static byte[] GetMovedLink(byte[] target, int depth)
    {
        var text = Encoding.UTF8.GetString(target);
        var start = 0;
        while (text.AsSpan(start).StartsWith(UP, StringComparison.Ordinal))
        {
            start += UP.Length;
        }

        return text.AsSpan(start).StartsWith(LINK_TARGET, StringComparison.Ordinal)
            ? Encoding.UTF8.GetBytes(string.Concat(Enumerable.Repeat(UP, depth)) + text[start..])
            : target;
    }

    // Git replaces without a word what is in the way of a new path. Nothing may go that nobody asked for.
    private static void Check(Dictionary<string, TreeEntry> files, List<Edit> edits, bool canReplace)
    {
        var final = files.Keys.Except(edits.Select(static edit => edit.Path)).ToHashSet(StringComparer.Ordinal);
        var folders = new HashSet<string>(StringComparer.Ordinal);
        var removed = edits.Where(static edit => edit.Entry is null).Select(static edit => edit.Path).ToHashSet(StringComparer.Ordinal);
        var added = edits.Where(static edit => edit.Entry is not null).Select(static edit => edit.Path).ToArray();
        foreach (var path in added)
        {
            var isTaken = !canReplace && files.ContainsKey(path) && !removed.Contains(path);
            if (isTaken || !final.Add(path))
            {
                throw new InvalidOperationException($"Two files would have the path {path}.");
            }
        }

        foreach (var path in final)
        {
            for (var folder = GetFolder(path); folder.Length > 0 && folders.Add(folder); folder = GetFolder(folder))
            {
                // Each folder is added with the ones above it, until one is known already.
            }
        }

        if (added.FirstOrDefault(folders.Contains) is { } taken)
        {
            throw new InvalidOperationException($"{taken} would be a file and a folder.");
        }

        foreach (var path in added)
        {
            for (var folder = GetFolder(path); folder.Length > 0; folder = GetFolder(folder))
            {
                if (final.Contains(folder))
                {
                    throw new InvalidOperationException($"{folder} would be a file and a folder.");
                }
            }
        }
    }

    private static string GetFolder(string path)
    {
        return path[..Math.Max(path.LastIndexOf(SEPARATOR), 0)];
    }
}
