using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace GitAnnexVirtualDrive;

/// <summary>
/// One line of the journal: a move, a delete, a made or a removed folder, or a commit that is about to land. Only the
/// fields of its kind are set. All paths are paths in the repository.
/// </summary>
public sealed record JournalEntry
{
    public string? Move { get; init; }

    public string? To { get; init; }

    public string? Delete { get; init; }

    /// <summary>What the deleted file held. Another file that came to its path since is not deleted.</summary>
    public string? Key { get; init; }

    public string? Make { get; init; }

    public string? Remove { get; init; }

    public string? Commit { get; init; }

    /// <summary>The commit below <see cref="Commit"/>.</summary>
    public string? Parent { get; init; }

    /// <summary>How many lines before this one the commit holds.</summary>
    public int Covered { get; init; }

    /// <summary>The empty folders at the time of the commit.</summary>
    public string[]? Folders { get; init; }

    [JsonIgnore]
    public bool IsChange => Move is not null || Delete is not null || Remove is not null || Make is not null;
}

/// <summary>
/// The changes that no commit has yet, in a file. A line is on the disk before the change counts as done, so nothing is
/// lost when the drive or the machine stops. Not safe for parallel use: a caller holds the gate of the tree.
/// </summary>
public sealed class Journal : IDisposable
{
    private static readonly JsonSerializerOptions jsonOptions = new()
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingDefault,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    private readonly string path;
    private readonly List<JournalEntry> entries = [];
    private FileStream file;

    public Journal(string path)
    {
        this.path = path;
        file = Open();
        try
        {
            Load();
        }
        catch
        {
            file.Dispose();
            throw;
        }
    }

    public IReadOnlyList<JournalEntry> Entries => entries;

    /// <summary>Writes a line through to the disk. Throws when that fails, and then the line does not count.</summary>
    public void Append(JournalEntry entry)
    {
        var length = file.Length;
        try
        {
            file.Position = length;
            file.Write(ToLine(entry));
            file.Flush(flushToDisk: true);
        }
        catch
        {
            file.SetLength(length);
            throw;
        }

        entries.Add(entry);
    }

    /// <summary>Puts other lines in place of all, in one step.</summary>
    public void Replace(IReadOnlyCollection<JournalEntry> newEntries)
    {
        var next = path + ".new";
        using (var stream = new FileStream(next, FileMode.Create, FileAccess.Write))
        {
            foreach (var entry in newEntries)
            {
                stream.Write(ToLine(entry));
            }

            stream.Flush(flushToDisk: true);
        }

        file.Dispose();
        try
        {
            File.Move(next, path, overwrite: true);
            entries.Clear();
            entries.AddRange(newEntries);
        }
        finally
        {
            file = Open();
        }
    }

    public void Dispose()
    {
        file.Dispose();
    }

    private FileStream Open()
    {
        return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.Read);
    }

    private void Load()
    {
        var data = new byte[file.Length];
        file.ReadExactly(data);

        // A line without its end was cut off while it was written, so its change was never reported as done.
        var end = Array.LastIndexOf(data, (byte) '\n') + 1;
        if (end < data.Length)
        {
            file.SetLength(end);
        }

        foreach (var line in Encoding.UTF8.GetString(data, 0, end).Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            entries.Add(JsonSerializer.Deserialize<JournalEntry>(line, jsonOptions) ?? throw new JsonException($"{path} has an empty line."));
        }
    }

    private static byte[] ToLine(JournalEntry entry)
    {
        return Encoding.UTF8.GetBytes(JsonSerializer.Serialize(entry, jsonOptions) + "\n");
    }
}
