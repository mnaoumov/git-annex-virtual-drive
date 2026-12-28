using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Text;

namespace GitAnnexVirtualDrive;

/// <summary>A change of one path between two commits. The key is null when the path went away.</summary>
public sealed record CommittedChange(string Path, string? Key, long Size, DateTime Time);

/// <summary>
/// Reads names from a repository with <c>git</c> and <c>git annex</c>. It never writes there: git takes no optional
/// locks, and git-annex does not merge its branches.
/// </summary>
public sealed class Repository(RepositorySettings settings) : IDisposable
{
    /// <summary>The tree with no files, which every git repository knows.</summary>
    public const string EMPTY_TREE = "4b825dc642cb6eb9a060e54bf8d69288fbee4904";

    private const string FULL_ID_ZEROS = "0000000000000000000000000000000000000000";
    private const string SUBMODULE_MODE = "160000";
    private const char TIME_MARK = '\x01';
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

    private async Task<Dictionary<string, (string Key, long Size)>> ReadKeysAsync(string[] ids)
    {
        var result = new Dictionary<string, (string Key, long Size)>(ids.Length);
        if (ids.Length == 0)
        {
            return result;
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

            result[id] = AnnexKey.FromBlob(body) is { } key ? (key, AnnexKey.GetSize(key) ?? 0) : (AnnexKey.GIT_PREFIX + id, body.Length);
        }

        await feed;
        await process.WaitForExitAsync();
        return process.ExitCode == 0 ? result : throw new InvalidOperationException($"git cat-file: {await error}");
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

    private async Task<byte[]> RunAsync(TimeSpan timeout, CancellationToken cancellation, params string[] command)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        limit.CancelAfter(timeout);
        var token = limit.Token;
        using var process = Start(command);
        process.StandardInput.Close();
        try
        {
            var error = process.StandardError.ReadToEndAsync(token);
            using var output = new MemoryStream();
            var copy = process.StandardOutput.BaseStream.CopyToAsync(output, token);
            await copy;
            await process.WaitForExitAsync(token);
            return process.ExitCode == 0 ? output.ToArray() : throw new InvalidOperationException($"{string.Join(' ', command)} ended with {process.ExitCode}: {(await error).Replace("\0", "").Trim()}");
        }
        catch (OperationCanceledException)
        {
            Kill(process);
            throw;
        }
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
