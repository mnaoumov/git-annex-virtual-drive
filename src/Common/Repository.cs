using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Text;

namespace GitAnnexVirtualDrive;

/// <summary>A change of one path between two commits. The key is null when the path went away.</summary>
public sealed record CommittedChange(string Path, string? Key, long Size, DateTime Time);

/// <summary>A file in a commit: its mode and its blob.</summary>
public sealed record TreeEntry(string Mode, string Id);

/// <summary>What a commit does to one path. No entry removes it. <see cref="Content"/> is a new blob in place of an id.</summary>
public sealed record Edit(string Path, TreeEntry? Entry, byte[]? Content = null);

/// <summary>A path that a commit changed, with what it was before and after.</summary>
public sealed record EntryChange(string Path, TreeEntry? Old, TreeEntry? New);

/// <summary>A commit that the drive made: a series of changes, or the undo of the commit it names.</summary>
public sealed record DriveCommit(string Id, string? Undoes);

/// <summary>
/// Reads names from a repository with <c>git</c> and <c>git annex</c>. Reading never writes there: git takes no optional
/// locks, and git-annex does not merge its branches. Only <see cref="BuildCommitAsync"/> and
/// <see cref="FastForwardAsync"/> write.
/// </summary>
public sealed class Repository(RepositorySettings settings) : IDisposable
{
    /// <summary>The tree with no files, which every git repository knows.</summary>
    public const string EMPTY_TREE = "4b825dc642cb6eb9a060e54bf8d69288fbee4904";

    /// <summary>Marks a commit of the drive, so that it can be found and undone.</summary>
    public const string SERIES_TRAILER = "Virtual-Drive-Series";

    public const string UNDO_TRAILER = "Virtual-Drive-Undoes";

    // It keeps a commit that has not landed from being collected as garbage.
    private const string NEXT_REF = "refs/git-annex-virtual-drive/next";

    // The hook sees the commit as git commit would show it: staged, in an index of its own.
    private const string CHECK_SCRIPT = """
        !f() {
            index=$(git rev-parse --absolute-git-dir)/git-annex-virtual-drive-index || return 1
            rm -f "$index" "$index.lock"
            GIT_INDEX_FILE=$index
            export GIT_INDEX_FILE
            git read-tree "$1" && git hook run --ignore-missing pre-commit
            result=$?
            rm -f "$index" "$index.lock"
            return $result
        }; f
        """;

    private const int SEARCHED_COMMITS = 2000;
    private const int MAXIMUM_ERROR_LENGTH = 2000;
    public const string HEAD = "HEAD";
    private const string SUBMODULE_MODE = "160000";
    private const char TIME_MARK = '\x01';
    private const int RAW_OLD_ID = 2;
    private const int RAW_NEW_ID = 3;
    private const int RAW_NEW_MODE = 1;
    private const int RAW_STATUS = 4;
    private const int HEXADECIMAL_DIGITS_IN_ID = 32;
    private const int CAT_EXIT_MILLISECONDS = 2000;
    private const int READ_BUFFER_SIZE = 1 << 16;
    private static readonly TimeSpan quickTimeout = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan readTimeout = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan findTimeout = TimeSpan.FromMinutes(60);

    private readonly SemaphoreSlim catGate = new(1);
    private Process? cat;
    private Stream? catOutput;

    /// <summary>The commit a ref names now, or null when there is none. Costs no new process.</summary>
    public async Task<string?> ResolveAsync(string reference)
    {
        var (header, _) = await CatAsync(reference);
        return header.Length > 1 && header[1] == "commit" ? header[0] : null;
    }

    /// <summary>The content of a file that git holds itself.</summary>
    public async Task<byte[]> ReadBlobAsync(string id)
    {
        var (header, body) = await CatAsync(id);
        return header.Length > 1 && header[1] == "blob" ? body : throw new FileNotFoundException($"git has no blob {id}");
    }

    /// <summary>Everything that differs between two commits, with removed paths first. Pass <see cref="EMPTY_TREE"/> for all files.</summary>
    public async Task<List<CommittedChange>> GetChangesAsync(string from, string to)
    {
        var times = await GetTimesAsync(from == EMPTY_TREE ? to : $"{from}..{to}");
        var output = await RunAsync(readTimeout, CancellationToken.None, "git", "--no-optional-locks", "diff-tree", "-r", "--raw", "-z", "--no-renames", "--no-abbrev", from, to);
        var tokens = Encoding.UTF8.GetString(output).Split('\0');
        var removed = new List<CommittedChange>();
        var present = new List<(string Path, string Id)>();
        for (var index = 0; index + 1 < tokens.Length; index += 2)
        {
            var fields = tokens[index].Split(' ');
            var path = tokens[index + 1];
            if (fields[RAW_STATUS] == "D" || fields[RAW_NEW_MODE] == SUBMODULE_MODE)
            {
                removed.Add(new CommittedChange(path, null, 0, default));
            }
            else
            {
                present.Add((path, fields[RAW_NEW_ID]));
            }
        }

        var blobs = await ReadKeysAsync([.. present.Select(static file => file.Id).Distinct()]);
        var now = DateTime.UtcNow;
        return
        [
            .. removed,
            .. present.Select(file => new CommittedChange(file.Path, blobs[file.Id].Key, blobs[file.Id].Size, times.GetValueOrDefault(ToShortId(file.Id), now)))
        ];
    }

    /// <summary>The paths of <c>git annex find</c> with the given matching options. Takes minutes in a large repository.</summary>
    public async Task<HashSet<string>> FindAsync(IEnumerable<string> matching, CancellationToken cancellation)
    {
        var output = await RunAsync(findTimeout, cancellation, ["git", "--no-optional-locks", "-c", "annex.merge-annex-branches=false", "annex", "find", .. matching, "--print0"]);
        return [.. Encoding.UTF8.GetString(output).Split('\0', StringSplitOptions.RemoveEmptyEntries)];
    }

    /// <summary>Every file of a commit.</summary>
    public async Task<Dictionary<string, TreeEntry>> ListAsync(string commit)
    {
        var output = await RunAsync(readTimeout, CancellationToken.None, "git", "--no-optional-locks", "ls-tree", "-r", "-z", "--full-tree", commit);
        var result = new Dictionary<string, TreeEntry>(StringComparer.Ordinal);
        foreach (var line in Encoding.UTF8.GetString(output).Split('\0', StringSplitOptions.RemoveEmptyEntries))
        {
            // <mode> <type> <id> TAB <path>
            var tab = line.IndexOf('\t');
            var fields = line[..tab].Split(' ');
            result[line[(tab + 1)..]] = new TreeEntry(fields[0], fields[^1]);
        }

        return result;
    }

    /// <summary>What a commit changed against its first parent.</summary>
    public async Task<List<EntryChange>> GetEntryChangesAsync(string commit)
    {
        var output = await RunAsync(readTimeout, CancellationToken.None, "git", "--no-optional-locks", "diff-tree", "-r", "--raw", "-z", "--no-renames", "--no-abbrev", $"{commit}^1", commit);
        var tokens = Encoding.UTF8.GetString(output).Split('\0');
        var result = new List<EntryChange>();
        for (var index = 0; index + 1 < tokens.Length; index += 2)
        {
            var fields = tokens[index].TrimStart(':').Split(' ');
            result.Add(new EntryChange(tokens[index + 1], ToEntry(fields[0], fields[RAW_OLD_ID]), ToEntry(fields[RAW_NEW_MODE], fields[RAW_NEW_ID])));
        }

        return result;
    }

    /// <summary>The commits of the drive on the current branch, the newest first.</summary>
    public async Task<List<DriveCommit>> GetDriveCommitsAsync()
    {
        var format = $"--format=%H%x09%(trailers:key={SERIES_TRAILER},valueonly,separator=%x2C)%x09%(trailers:key={UNDO_TRAILER},valueonly,separator=%x2C)";
        var output = await RunAsync(readTimeout, CancellationToken.None, "git", "--no-optional-locks", "log", "--first-parent", "-n", $"{SEARCHED_COMMITS}", format, HEAD);
        return
        [
            .. Encoding.UTF8.GetString(output).Split('\n', StringSplitOptions.RemoveEmptyEntries)
                .Select(static line => line.Trim('\r').Split('\t'))
                .Where(static fields => fields[1].Length > 0 || fields[^1].Length > 0)
                .Select(static fields => new DriveCommit(fields[0], fields[^1].Length > 0 ? fields[^1] : null))
        ];
    }

    /// <summary>Whether a commit is in the history of another one. False also when the repository does not have it.</summary>
    public async Task<bool> IsAncestorAsync(string commit, string of)
    {
        if (await ResolveAsync(commit) is null)
        {
            return false;
        }

        var output = await RunAsync(quickTimeout, CancellationToken.None, "git", "--no-optional-locks", "rev-list", "--count", commit, $"^{of}");
        return Encoding.ASCII.GetString(output).Trim() == "0";
    }

    /// <summary>
    /// Makes a commit on top of another one, beside the branch, the index and the work tree. Returns its id.
    /// </summary>
    public async Task<string> BuildCommitAsync(string parent, IEnumerable<Edit> edits, string message)
    {
        var identity = Encoding.UTF8.GetString(await RunAsync(quickTimeout, CancellationToken.None, "git", "var", "GIT_COMMITTER_IDENT")).Trim();
        using var input = new MemoryStream();
        Write($"commit {NEXT_REF}\nmark :1\nauthor {identity}\ncommitter {identity}\n");
        WriteData(Encoding.UTF8.GetBytes(message));
        Write($"from {parent}\n");
        foreach (var edit in edits.OrderBy(static edit => edit.Entry is not null))
        {
            if (edit.Entry is not { } entry)
            {
                Write($"D {Quote(edit.Path)}\n");
            }
            else if (edit.Content is null)
            {
                Write($"M {entry.Mode} {entry.Id} {Quote(edit.Path)}\n");
            }
            else
            {
                Write($"M {entry.Mode} inline {Quote(edit.Path)}\n");
                WriteData(edit.Content);
            }
        }

        Write("\nget-mark :1\ndone\n");
        var output = await RunAsync(readTimeout, CancellationToken.None, input.ToArray(), "git", "fast-import", "--quiet", "--force", "--done", "--date-format=raw");
        return Encoding.ASCII.GetString(output).Trim();

        void Write(string text)
        {
            input.Write(Encoding.UTF8.GetBytes(text));
        }

        void WriteData(byte[] data)
        {
            Write($"data {data.Length}\n");
            input.Write(data);
            Write("\n");
        }
    }

    /// <summary>Asks the <c>pre-commit</c> hook of the repository about a commit. Throws when it refuses.</summary>
    public async Task CheckCommitAsync(string commit)
    {
        _ = await RunAsync(findTimeout, CancellationToken.None, "git", "-c", $"alias.check-names={CHECK_SCRIPT.ReplaceLineEndings("\n")}", "check-names", commit);
    }

    /// <summary>
    /// Moves the branch, the index and the work tree to a commit made on top of the current one. Git refuses it when
    /// another writer holds the index or has committed since, and when it would overwrite something. What others have
    /// staged stays staged.
    /// </summary>
    public async Task FastForwardAsync(string commit)
    {
        _ = await RunAsync(readTimeout, CancellationToken.None, "git", "merge", "--ff-only", "--quiet", "--no-stat", "--no-autostash", "--no-verify-signatures", commit);
    }

    /// <summary>Runs a command of the settings in the repository.</summary>
    public async Task RunCommandAsync(string[] command, CancellationToken cancellation)
    {
        _ = await RunAsync(findTimeout, cancellation, command);
    }

    /// <summary>The contents of blobs, by their ids.</summary>
    public async Task<Dictionary<string, byte[]>> ReadBlobsAsync(string[] ids)
    {
        var result = new Dictionary<string, byte[]>(ids.Length);
        await ReadBlobsAsync(ids, (id, body) => result[id] = body);
        return result;
    }

    public void Dispose()
    {
        StopCat();
        catGate.Dispose();
    }

    /// <summary>When each blob first came to its path. A rename in one folder keeps the blob, so it keeps the date.</summary>
    private async Task<Dictionary<UInt128, DateTime>> GetTimesAsync(string range)
    {
        var output = await RunAsync(readTimeout, CancellationToken.None, "git", "--no-optional-locks", "log", "--raw", "-z", "--no-abbrev", "--no-renames", "--diff-filter=AMT", $"--format={TIME_MARK}%ct", "-m", "--first-parent", range);
        var result = new Dictionary<UInt128, DateTime>();
        var time = default(DateTime);
        foreach (var token in Split(output))
        {
            var text = output.AsSpan(token).TrimStart("\n"u8);
            if (text.Length > 0 && text[0] == TIME_MARK)
            {
                time = DateTimeOffset.FromUnixTimeSeconds(long.Parse(text[1..].TrimEnd("\n"u8), CultureInfo.InvariantCulture)).UtcDateTime;
            }
            else if (text.Length > 0 && text[0] == ':')
            {
                // The newest commit comes first, so the last write is the oldest one.
                var fields = Encoding.ASCII.GetString(text).Split(' ');
                result[ToShortId(fields[RAW_NEW_ID])] = time;
            }
        }

        return result;
    }

    private static IEnumerable<Range> Split(byte[] data)
    {
        var start = 0;
        while (start < data.Length)
        {
            var end = Array.IndexOf(data, (byte) 0, start);
            end = end < 0 ? data.Length : end;
            yield return start..end;
            start = end + 1;
        }
    }

    private static UInt128 ToShortId(string id)
    {
        return UInt128.Parse(id.AsSpan(0, HEXADECIMAL_DIGITS_IN_ID), NumberStyles.HexNumber, CultureInfo.InvariantCulture);
    }

    private static TreeEntry? ToEntry(string mode, string id)
    {
        return id.All(static digit => digit == '0') ? null : new TreeEntry(mode, id);
    }

    // The path form of git fast-import. Everything but these three stands for itself between quotes.
    private static string Quote(string path)
    {
        return $"\"{path.Replace("\\", "\\\\").Replace("\"", "\\\"").Replace("\n", "\\n")}\"";
    }

    private async Task<Dictionary<string, (string Key, long Size)>> ReadKeysAsync(string[] ids)
    {
        var result = new Dictionary<string, (string Key, long Size)>(ids.Length);
        await ReadBlobsAsync(ids, (id, body) => result[id] = AnnexKey.FromBlob(body) is { } key ? (key, AnnexKey.GetSize(key) ?? 0) : (AnnexKey.GIT_PREFIX + id, body.Length));
        return result;
    }

    private async Task ReadBlobsAsync(string[] ids, Action<string, byte[]> take)
    {
        if (ids.Length == 0)
        {
            return;
        }

        using var process = Start(["git", "--no-optional-locks", "cat-file", "--batch", "--buffer"]);
        using var limit = new CancellationTokenSource(readTimeout);
        await using var registration = limit.Token.Register(() => Kill(process));
        var error = process.StandardError.ReadToEndAsync();
        var feed = Task.Run(async () =>
        {
            await process.StandardInput.BaseStream.WriteAsync(Encoding.ASCII.GetBytes(string.Join('\n', ids) + "\n"));
            process.StandardInput.Close();
        });
        await using var output = new BufferedStream(process.StandardOutput.BaseStream, READ_BUFFER_SIZE);
        foreach (var id in ids)
        {
            var (header, body) = await ReadObjectAsync(output);
            if (header.Length < RAW_NEW_ID || header[0] != id)
            {
                throw new InvalidDataException($"git cat-file answered '{string.Join(' ', header)}' for {id}");
            }

            take(id, body);
        }

        await feed;
        await process.WaitForExitAsync();
        if (process.ExitCode != 0)
        {
            throw new InvalidOperationException($"git cat-file: {await error}");
        }
    }

    private async Task<(string[] Header, byte[] Body)> CatAsync(string name)
    {
        await catGate.WaitAsync();
        try
        {
            if (cat is null or { HasExited: true })
            {
                StopCat();
                cat = Start(["git", "--no-optional-locks", "cat-file", "--batch"]);
                cat.BeginErrorReadLine();
                catOutput = new BufferedStream(cat.StandardOutput.BaseStream, READ_BUFFER_SIZE);
            }

            await cat.StandardInput.BaseStream.WriteAsync(Encoding.UTF8.GetBytes(name + "\n"));
            await cat.StandardInput.BaseStream.FlushAsync();
            return await ReadObjectAsync(catOutput!).WaitAsync(quickTimeout);
        }
        catch
        {
            // Half an answer may be left in the pipe, so the next call starts a new process.
            StopCat();
            throw;
        }
        finally
        {
            catGate.Release();
        }
    }

    private static async Task<(string[] Header, byte[] Body)> ReadObjectAsync(Stream stream)
    {
        var line = new List<byte>();
        var single = new byte[1];
        while (true)
        {
            await stream.ReadExactlyAsync(single);
            if (single[0] == '\n')
            {
                break;
            }

            line.Add(single[0]);
        }

        var header = Encoding.UTF8.GetString([.. line]).Split(' ');
        if (header.Length != RAW_NEW_ID || !long.TryParse(header[^1], out var size))
        {
            return (header, []);
        }

        var body = new byte[size];
        await stream.ReadExactlyAsync(body);
        await stream.ReadExactlyAsync(single);
        return (header, body);
    }

    private void StopCat()
    {
        if (cat is null)
        {
            return;
        }

        // The end of its input ends git by itself, also behind a launcher or inside WSL, where a kill would not reach it.
        try
        {
            cat.StandardInput.Close();
        }
        catch (IOException)
        {
            // It ended before.
        }

        if (!cat.WaitForExit(CAT_EXIT_MILLISECONDS))
        {
            Kill(cat);
        }

        cat.Dispose();
        cat = null;
        catOutput = null;
    }

    private static void Kill(Process process)
    {
        try
        {
            process.Kill(entireProcessTree: true);
        }
        catch (Exception e) when (e is InvalidOperationException or Win32Exception or AggregateException)
        {
            // It ended by itself.
        }
    }

    private Task<byte[]> RunAsync(TimeSpan timeout, CancellationToken cancellation, params string[] command)
    {
        return RunAsync(timeout, cancellation, [], command);
    }

    private async Task<byte[]> RunAsync(TimeSpan timeout, CancellationToken cancellation, byte[] input, params string[] command)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        limit.CancelAfter(timeout);
        var token = limit.Token;
        using var process = Start(command);
        var feed = FeedAsync(process, input, token);
        try
        {
            var error = process.StandardError.ReadToEndAsync(token);
            using var output = new MemoryStream();
            var copy = process.StandardOutput.BaseStream.CopyToAsync(output, token);
            await copy;
            await process.WaitForExitAsync(token);
            await feed;
            return process.ExitCode == 0 ? output.ToArray() : throw new InvalidOperationException($"{GetShortName(command)} ended with {process.ExitCode}: {GetEnd((await error).Replace("\0", "").Trim())}");
        }
        catch (OperationCanceledException)
        {
            Kill(process);
            throw;
        }
    }

    private static async Task FeedAsync(Process process, byte[] input, CancellationToken cancellation)
    {
        try
        {
            await process.StandardInput.BaseStream.WriteAsync(input, cancellation);
            process.StandardInput.Close();
        }
        catch (IOException)
        {
            // It ended before it read everything, and its exit code says why.
        }
    }

    private static string GetEnd(string text)
    {
        return text.Length > MAXIMUM_ERROR_LENGTH ? text[^MAXIMUM_ERROR_LENGTH..] : text;
    }

    // A script in a command would hide what the error says.
    private static string GetShortName(string[] command)
    {
        return string.Join(' ', command.Where(static part => !part.Contains('\n')));
    }

    private Process Start(string[] command)
    {
        string[] full = [.. settings.CommandPrefix, .. command];
        var start = new ProcessStartInfo(full[0], full[1..])
        {
            CreateNoWindow = true,
            RedirectStandardError = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            WorkingDirectory = settings.Folder ?? ""
        };
        return Process.Start(start) ?? throw new InvalidOperationException($"{full[0]} did not start");
    }
}
