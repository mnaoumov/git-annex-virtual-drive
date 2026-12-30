using System.Collections.Concurrent;
using Microsoft.Win32.SafeHandles;

namespace GitAnnexVirtualDrive;

/// <summary>The store that holds the content did not answer in time, or did not a moment ago.</summary>
public sealed class RemoteUnavailableException(string message, Exception? inner = null) : IOException(message, inner);

/// <summary>
/// Reads the content of a key: from this machine when it is here, else in blocks from the remote store. Everything is
/// opened for reading only, and nothing read is written to a disk.
/// </summary>
public sealed class ContentReader(ContentSettings settings, Repository repository)
{
    public const int BLOCK_SIZE = 1024 * 1024;
    private const int READ_AHEAD_BLOCKS = 4;
    private const int MEMORY_BLOCKS = 64;
    private const int PARALLEL_REMOTE_READS = 8;
    private static readonly TimeSpan longestDownload = TimeSpan.FromHours(1);

    private readonly ConcurrentDictionary<(string Key, long Block), Lazy<Task<byte[]>>> blocks = new();
    private readonly ConcurrentQueue<(string Key, long Block)> order = new();
    private readonly SemaphoreSlim remoteSlots = new(PARALLEL_REMOTE_READS);
    private volatile IReadOnlySet<string> localKeys = new HashSet<string>();
    private long remoteDownUntil;
    private long remoteBytes;

    public bool IsRemotePaused => Environment.TickCount64 < Interlocked.Read(ref remoteDownUntil);

    public long RemoteBytes => Interlocked.Read(ref remoteBytes);

    public int LocalKeyCount => localKeys.Count;

    public bool IsLocal(string key)
    {
        return AnnexKey.IsInGit(key) || localKeys.Contains(key);
    }

    /// <summary>Whether the content of a key lies in a local store, as opposed to in git itself.</summary>
    public bool IsKept(string key)
    {
        return localKeys.Contains(key);
    }

    /// <summary>Lists the local stores again. Returns whether the set of keys changed.</summary>
    public bool ScanLocal()
    {
        var found = new HashSet<string>(StringComparer.Ordinal);
        foreach (var root in settings.LocalObjects)
        {
            // <hash>/<hash>/<key>/<key>: the folder of a key is there only while its content is.
            foreach (var file in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories))
            {
                var name = Path.GetFileName(file);
                if (string.Equals(name, Path.GetFileName(Path.GetDirectoryName(file)), StringComparison.Ordinal))
                {
                    found.Add(name);
                }
            }
        }

        if (localKeys.Count == found.Count && localKeys.All(found.Contains))
        {
            return false;
        }

        localKeys = found;
        return true;
    }

    /// <summary>Opens the content of a key on this machine, or returns null when it is not here or cannot be trusted.</summary>
    public SafeFileHandle? OpenLocal(string key, long size)
    {
        if (!localKeys.Contains(key))
        {
            return null;
        }

        foreach (var root in settings.LocalObjects)
        {
            var path = Path.Combine(root, AnnexKey.GetObjectPath(key));
            SafeFileHandle handle;
            try
            {
                handle = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                continue;
            }

            // With annex.thin an object is a hard link to the work file, so a program that changes the file in place
            // changes the object too. Such an object was written long after it was made.
            if (RandomAccess.GetLength(handle) == size && File.GetLastWriteTimeUtc(handle) - File.GetCreationTimeUtc(handle) < longestDownload)
            {
                return handle;
            }

            handle.Dispose();
        }

        return null;
    }

    /// <summary>Reads a part of a key that is not on this machine. Fails with an exception, and never waits without a limit.</summary>
    public async Task<byte[]> ReadRemoteAsync(string key, long size, long offset, int length)
    {
        length = (int) Math.Min(length, size - offset);
        var result = new byte[length];
        var copied = 0;
        while (copied < length)
        {
            var (block, start) = Math.DivRem(offset + copied, BLOCK_SIZE);
            var data = await GetBlock(key, size, block);
            var count = Math.Min(length - copied, data.Length - (int) start);
            Buffer.BlockCopy(data, (int) start, result, copied, count);
            copied += count;
        }

        return result;
    }

    /// <summary>Starts loading the next blocks. Called only for a reader that goes forward.</summary>
    public void ReadAhead(string key, long size, long offset)
    {
        var next = (offset / BLOCK_SIZE) + 1;
        for (var block = next; block < next + READ_AHEAD_BLOCKS && block * BLOCK_SIZE < size; block++)
        {
            _ = GetBlock(key, size, block);
        }
    }

    private Task<byte[]> GetBlock(string key, long size, long block)
    {
        var id = (key, block);
        if (blocks.TryGetValue(id, out var known) && known is { IsValueCreated: true, Value: { IsCompleted: true, IsCompletedSuccessfully: false } })
        {
            // Whoever saw it fail can ask again before the continuation below has forgotten it.
            blocks.TryRemove(new KeyValuePair<(string, long), Lazy<Task<byte[]>>>(id, known));
        }

        var entry = blocks.GetOrAdd(id, _ => new Lazy<Task<byte[]>>(() => LoadBlock(key, size, block)));
        if (!entry.IsValueCreated)
        {
            order.Enqueue(id);
            while (order.Count > MEMORY_BLOCKS && order.TryDequeue(out var oldest))
            {
                blocks.TryRemove(oldest, out _);
            }

            // A failed block is forgotten, so the next read asks again. Reading the exception marks it as seen.
            _ = entry.Value.ContinueWith(task =>
            {
                _ = task.Exception;
                blocks.TryRemove(new KeyValuePair<(string, long), Lazy<Task<byte[]>>>(id, entry));
            }, TaskContinuationOptions.NotOnRanToCompletion);
        }

        return entry.Value;
    }

    private async Task<byte[]> LoadBlock(string key, long size, long block)
    {
        if (AnnexKey.IsInGit(key))
        {
            var content = await repository.ReadBlobAsync(key[AnnexKey.GIT_PREFIX.Length..]);
            var start = (int) (block * BLOCK_SIZE);
            return content.AsSpan(start, Math.Min(BLOCK_SIZE, content.Length - start)).ToArray();
        }

        if (IsRemotePaused)
        {
            throw new RemoteUnavailableException("The remote store did not answer a moment ago.");
        }

        var timeout = TimeSpan.FromSeconds(settings.RemoteTimeoutSeconds);
        try
        {
            if (!await remoteSlots.WaitAsync(timeout))
            {
                throw new TimeoutException();
            }

            // A dead share blocks its thread for a long time, so the caller waits only for a limited time, and the slot
            // stays taken until the thread is free. That bounds the number of blocked threads.
            var work = Task.Factory.StartNew(() =>
            {
                try
                {
                    return ReadFromRemote(key, size, block);
                }
                finally
                {
                    remoteSlots.Release();
                }
            }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
            _ = work.ContinueWith(static task => task.Exception, TaskContinuationOptions.OnlyOnFaulted);
            return await work.WaitAsync(timeout);
        }
        catch (Exception e) when (e is TimeoutException || (e is IOException && e is not FileNotFoundException and not DirectoryNotFoundException and not EndOfStreamException))
        {
            Interlocked.Exchange(ref remoteDownUntil, Environment.TickCount64 + (long) TimeSpan.FromSeconds(settings.RemotePauseSeconds).TotalMilliseconds);
            throw new RemoteUnavailableException("The remote store does not answer.", e);
        }
    }

    private byte[] ReadFromRemote(string key, long size, long block)
    {
        var path = Path.Combine(settings.RemoteObjects, AnnexKey.GetObjectPath(key));
        using var handle = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        var data = new byte[Math.Min(BLOCK_SIZE, size - (block * BLOCK_SIZE))];
        var done = 0;
        while (done < data.Length)
        {
            var count = RandomAccess.Read(handle, data.AsSpan(done), (block * BLOCK_SIZE) + done);
            if (count == 0)
            {
                throw new EndOfStreamException($"The object of {key} is shorter than its key says.");
            }

            done += count;
        }

        Interlocked.Add(ref remoteBytes, data.Length);
        return data;
    }
}
