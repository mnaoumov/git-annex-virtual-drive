using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Text;
using Fsp;
using Fsp.Interop;
using Microsoft.Win32.SafeHandles;
using FileInfo = Fsp.Interop.FileInfo;

namespace GitAnnexVirtualDrive.Windows;

/// <summary>
/// The file system: the folders All, Local and Outbox over one tree. In All, names can change when the settings allow it.
/// Everything else that would change something is refused with an error.
/// </summary>
public sealed class Drive(Store store, Settings settings, Action<string> log) : FileSystemBase
{
    private const uint FILE_WRITE_DATA = 0x2;
    private const uint FILE_APPEND_DATA = 0x4;
    private const uint FILE_WRITE_EA = 0x10;
    private const uint FILE_DELETE_CHILD = 0x40;
    private const uint FILE_WRITE_ATTRIBUTES = 0x100;
    private const uint DELETE = 0x10000;
    private const uint ADDING_ACCESS = FILE_WRITE_DATA | FILE_APPEND_DATA;
    private const uint WRITE_DAC = 0x40000;
    private const uint WRITE_OWNER = 0x80000;
    private const uint CHANGING_ACCESS = FILE_WRITE_DATA | FILE_APPEND_DATA | FILE_WRITE_EA | FILE_DELETE_CHILD | FILE_WRITE_ATTRIBUTES | DELETE | WRITE_DAC | WRITE_OWNER;
    private const uint ATTRIBUTE_DIRECTORY = 0x10;
    private const uint ATTRIBUTE_NORMAL = 0x80;
    private const uint ATTRIBUTE_OFFLINE = 0x1000;
    private const uint ATTRIBUTE_RECALL_ON_DATA_ACCESS = 0x400000;
    private const uint CLUSTER = 4096;
    private const uint CACHE_MILLISECONDS = 1000;
    private const uint NOTIFY_WAIT_MILLISECONDS = 1000;
    private const int NOTIFY_CHUNK = 64;
    private const int MAXIMUM_NOTIFICATIONS = 20000;
    private const int MAXIMUM_NAME_LENGTH = 255;
    private const int VIEW_COUNT = 4;

    private static readonly byte[] readOnly = GetDescriptor("O:SYG:SYD:P(A;;FRFX;;;WD)");

    // FRFX, and DELETE. A folder also takes new names, whether its own name is fixed or not.
    private static readonly byte[] movable = GetDescriptor("O:SYG:SYD:P(A;;0x1300a9;;;WD)");
    private static readonly byte[] openFolder = GetDescriptor("O:SYG:SYD:P(A;;0x1200af;;;WD)");
    private static readonly byte[] movableFolder = GetDescriptor("O:SYG:SYD:P(A;;0x1300af;;;WD)");
    private static readonly View[] views = [View.All, View.Local, View.Outbox];

    private readonly DateTime startedAt = DateTime.UtcNow;
    private readonly List<NotifyInfo> notifications = [];
    private FileSystemHost? host;
    private long readErrors;

    public long ReadErrors => Interlocked.Read(ref readErrors);

    /// <summary>An open file or folder. The view is null for the top folder.</summary>
    private sealed class Handle
    {
        public required View? View { get; init; }

        public required Node? Node { get; init; }

        public string? Key { get; init; }

        public long Size { get; init; }

        public WaitingFile? Waiting { get; init; }

        public Lazy<SafeFileHandle?>? OnDisk { get; init; }

        public long NextOffset { get; set; }

        public (string Name, View? View, Node? Node)[]? Listing { get; set; }
    }

    public override int Init(object newHost)
    {
        host = (FileSystemHost) newHost;
        host.SectorSize = (ushort) CLUSTER;
        host.SectorsPerAllocationUnit = 1;
        host.MaxComponentLength = MAXIMUM_NAME_LENGTH;
        host.FileInfoTimeout = CACHE_MILLISECONDS;
        host.CaseSensitiveSearch = false;
        host.CasePreservedNames = true;
        host.UnicodeOnDisk = true;
        host.PersistentAcls = true;
        host.PassQueryDirectoryFileName = true;
        host.VolumeSerialNumber = BitConverter.ToUInt32(SHA256.HashData(Encoding.UTF8.GetBytes(settings.StateFolder.ToUpperInvariant())));
        host.VolumeCreationTime = ToFileTime(startedAt);
        host.FileSystemName = "git-annex";
        return STATUS_SUCCESS;
    }

    public override int Mounted(object newHost)
    {
        lock (store.Tree.Gate)
        {
            store.Tree.Changed = AddNotification;
        }

        return STATUS_SUCCESS;
    }

    public override int ExceptionHandler(Exception e)
    {
        log($"drive: {e}");
        return STATUS_UNEXPECTED_IO_ERROR;
    }

    /// <summary>Tells open windows and watching programs what changed since the last call.</summary>
    public void SendNotifications()
    {
        NotifyInfo[] pending;
        lock (store.Tree.Gate)
        {
            pending = [.. notifications];
            notifications.Clear();
        }

        if (pending.Length == 0 || host is null || host.NotifyBegin(NOTIFY_WAIT_MILLISECONDS) != STATUS_SUCCESS)
        {
            return;
        }

        try
        {
            foreach (var chunk in pending.Chunk(NOTIFY_CHUNK))
            {
                _ = host.Notify(chunk);
            }
        }
        finally
        {
            _ = host.NotifyEnd();
        }
    }

    public override int GetVolumeInfo(out VolumeInfo info)
    {
        info = default;
        lock (store.Tree.Gate)
        {
            info.TotalSize = (ulong) store.Tree.TotalSize;
        }

        info.SetVolumeLabel(settings.VolumeLabel);
        return STATUS_SUCCESS;
    }

    public override int GetSecurityByName(string fileName, out uint attributes, ref byte[] descriptor)
    {
        attributes = 0;
        lock (store.Tree.Gate)
        {
            var status = Resolve(fileName, out var view, out var node);
            if (status != STATUS_SUCCESS)
            {
                return status;
            }

            attributes = GetAttributes(node);
            if (descriptor is not null)
            {
                descriptor = GetSecurity(view, node);
            }

            return STATUS_SUCCESS;
        }
    }

    public override int Open(string fileName, uint options, uint access, out object fileNode, out object fileHandle, out FileInfo info, out string normalized)
    {
        fileNode = fileHandle = normalized = null!;
        info = default;
        if ((options & FILE_DELETE_ON_CLOSE) != 0)
        {
            return STATUS_ACCESS_DENIED;
        }

        lock (store.Tree.Gate)
        {
            var status = Resolve(fileName, out var view, out var node);
            if (status != STATUS_SUCCESS)
            {
                return status;
            }

            if ((access & CHANGING_ACCESS & ~GetChangingAccess(view, node)) != 0)
            {
                return STATUS_ACCESS_DENIED;
            }

            // What the file is now is kept for the whole time it is open, whatever a new commit says.
            var waiting = node?.Waiting;
            var key = node?.Key;
            var size = node is { IsFolder: false } ? node.Size : 0;
            fileHandle = new Handle
            {
                View = view,
                Node = node,
                Key = key,
                Size = size,
                Waiting = waiting,
                OnDisk = node is { IsFolder: false } ? new Lazy<SafeFileHandle?>(() => OpenOnDisk(waiting, key, size)) : null
            };
            normalized = view is null ? "\\" : GetShownPath(view.Value, node!);
            info = GetInfo(view, node);
            return STATUS_SUCCESS;
        }
    }

    public override void Close(object fileNode, object fileHandle)
    {
        if (fileHandle is Handle { OnDisk: { IsValueCreated: true } file })
        {
            file.Value?.Dispose();
        }
    }

    public override int Read(object fileNode, object fileHandle, IntPtr buffer, ulong offset, uint length, out uint transferred)
    {
        transferred = 0;
        var handle = (Handle) fileHandle;
        var start = (long) offset;
        if (start >= handle.Size)
        {
            return STATUS_END_OF_FILE;
        }

        if (handle.OnDisk?.Value is { } file)
        {
            var data = new byte[Math.Min(length, handle.Size - start)];
            var count = RandomAccess.Read(file, data, start);
            Marshal.Copy(data, 0, buffer, count);
            transferred = (uint) count;
            return count == 0 ? STATUS_END_OF_FILE : STATUS_SUCCESS;
        }

        if (handle.Key is not { } key)
        {
            // A waiting file that went away before it was read.
            return STATUS_FILE_INVALID;
        }

        // The answer is sent later, so a store that does not answer never holds up another request.
        var hint = host!.GetOperationRequestHint();
        var isSequential = start == handle.NextOffset;
        handle.NextOffset = start + length;
        _ = Task.Run(() => ReadRemoteAsync(handle, key, buffer, start, (int) length, isSequential, hint));
        return STATUS_PENDING;
    }

    public override int GetFileInfo(object fileNode, object fileHandle, out FileInfo info)
    {
        var handle = (Handle) fileHandle;
        info = GetInfo(handle.View, handle.Node);
        return STATUS_SUCCESS;
    }

    public override int GetSecurity(object fileNode, object fileHandle, ref byte[] descriptor)
    {
        var handle = (Handle) fileHandle;
        lock (store.Tree.Gate)
        {
            descriptor = GetSecurity(handle.View, handle.Node);
        }

        return STATUS_SUCCESS;
    }

    public override bool ReadDirectoryEntry(object fileNode, object fileHandle, string pattern, string marker, ref object context, out string fileName, out FileInfo info)
    {
        var handle = (Handle) fileHandle;
        fileName = null!;
        info = default;
        if (context is null)
        {
            if (marker is null || handle.Listing is null)
            {
                lock (store.Tree.Gate)
                {
                    handle.Listing = GetListing(handle);
                }
            }

            context = marker is null ? 0 : Array.FindIndex(handle.Listing, entry => string.Equals(entry.Name, marker, StringComparison.OrdinalIgnoreCase)) + 1;
        }

        var index = (int) context;
        if (index >= handle.Listing!.Length)
        {
            return false;
        }

        (fileName, var view, var node) = handle.Listing[index];
        info = GetInfo(view, node);
        context = index + 1;
        return true;
    }

    public override int GetDirInfoByName(object fileNode, object fileHandle, string fileName, out string normalized, out FileInfo info)
    {
        var handle = (Handle) fileHandle;
        normalized = null!;
        info = default;
        var name = fileName[(fileName.LastIndexOf('\\') + 1)..];
        lock (store.Tree.Gate)
        {
            if (handle.View is not { } view)
            {
                if (FindView(name) is not { } top)
                {
                    return STATUS_OBJECT_NAME_NOT_FOUND;
                }

                normalized = top.ToString();
                info = GetInfo(top, store.Tree.Root);
                return STATUS_SUCCESS;
            }

            if (handle.Node?.Children is not { } children || !children.TryGetValue(name, out var node) || !node.IsIn(view))
            {
                return STATUS_OBJECT_NAME_NOT_FOUND;
            }

            normalized = node.Name;
            info = GetInfo(view, node);
            return STATUS_SUCCESS;
        }
    }

    public override int CanDelete(object fileNode, object fileHandle, string fileName)
    {
        var handle = (Handle) fileHandle;
        lock (store.Tree.Gate)
        {
            return handle is { View: View.All, Node: not null } && store.Changes is { } changes ? ToStatus(changes.CheckDelete(handle.Node)) : STATUS_ACCESS_DENIED;
        }
    }

    // A delete happens when the last handle closes, where no error can be told any more. A file that cannot be deleted
    // then stays, and the log says why.
    public override void Cleanup(object fileNode, object fileHandle, string fileName, uint flags)
    {
        var handle = (Handle) fileHandle;
        if ((flags & CleanupDelete) == 0 || handle is not { View: View.All, Node: not null } || store.Changes is not { } changes)
        {
            return;
        }

        lock (store.Tree.Gate)
        {
            var path = handle.Node.GetPath('/');
            var result = changes.Delete(handle.Node);
            if (result != ChangeResult.Done)
            {
                log($"delete: {path}: {result}");
            }
        }
    }

    public override int Rename(object fileNode, object fileHandle, string fileName, string newFileName, bool isReplacing)
    {
        var handle = (Handle) fileHandle;
        var slash = newFileName.LastIndexOf('\\');
        lock (store.Tree.Gate)
        {
            if (handle is not { View: View.All, Node: not null } || store.Changes is not { } changes)
            {
                return STATUS_ACCESS_DENIED;
            }

            var status = Resolve(newFileName[..slash], out var view, out var folder);
            if (status != STATUS_SUCCESS)
            {
                return status == STATUS_OBJECT_NAME_NOT_FOUND ? STATUS_OBJECT_PATH_NOT_FOUND : status;
            }

            if (view != View.All || folder is not { IsFolder: true })
            {
                return STATUS_ACCESS_DENIED;
            }

            // An old file is never replaced, whatever the program asks for.
            var result = changes.Move(handle.Node, folder, newFileName[(slash + 1)..]);
            return result == ChangeResult.Exists && isReplacing ? STATUS_ACCESS_DENIED : ToStatus(result);
        }
    }

    /// <summary>Makes a folder. New files are refused: they come into the repository in another way.</summary>
    public override int Create(string fileName, uint options, uint access, uint attributes, byte[] descriptor, ulong allocation, out object fileNode, out object fileHandle, out FileInfo info, out string normalized)
    {
        fileNode = fileHandle = normalized = null!;
        info = default;
        if ((options & FILE_DIRECTORY_FILE) == 0 || (options & FILE_DELETE_ON_CLOSE) != 0 || store.Changes is not { } changes)
        {
            return STATUS_ACCESS_DENIED;
        }

        var slash = fileName.LastIndexOf('\\');
        lock (store.Tree.Gate)
        {
            var status = Resolve(fileName[..slash], out var view, out var parent);
            if (status != STATUS_SUCCESS)
            {
                return status == STATUS_OBJECT_NAME_NOT_FOUND ? STATUS_OBJECT_PATH_NOT_FOUND : status;
            }

            if (view != View.All || parent is not { IsFolder: true })
            {
                return STATUS_ACCESS_DENIED;
            }

            var result = changes.MakeFolder(parent, fileName[(slash + 1)..]);
            if (result != ChangeResult.Done)
            {
                return ToStatus(result);
            }

            _ = Resolve(fileName, out _, out var node);
            fileHandle = new Handle { View = view, Node = node };
            normalized = GetShownPath(View.All, node!);
            info = GetInfo(view, node);
            return STATUS_SUCCESS;
        }
    }

    // Everything below would change something else than a name. The security descriptor stops most programs before.

    public override int SetVolumeLabel(string label, out VolumeInfo info)
    {
        info = default;
        return STATUS_ACCESS_DENIED;
    }

    public override int Overwrite(object fileNode, object fileHandle, uint attributes, bool isReplacing, ulong allocation, out FileInfo info)
    {
        info = default;
        return STATUS_ACCESS_DENIED;
    }

    public override int Write(object fileNode, object fileHandle, IntPtr buffer, ulong offset, uint length, bool isAppending, bool isConstrained, out uint transferred, out FileInfo info)
    {
        transferred = 0;
        info = default;
        return STATUS_ACCESS_DENIED;
    }

    public override int SetBasicInfo(object fileNode, object fileHandle, uint attributes, ulong creation, ulong access, ulong write, ulong change, out FileInfo info)
    {
        info = default;
        return STATUS_ACCESS_DENIED;
    }

    public override int SetFileSize(object fileNode, object fileHandle, ulong size, bool isAllocation, out FileInfo info)
    {
        info = default;
        return STATUS_ACCESS_DENIED;
    }

    public override int SetSecurity(object fileNode, object fileHandle, AccessControlSections sections, byte[] descriptor)
    {
        return STATUS_ACCESS_DENIED;
    }

    private static int ToStatus(ChangeResult result)
    {
        return result switch
        {
            ChangeResult.Done => STATUS_SUCCESS,
            ChangeResult.NotFound => STATUS_OBJECT_NAME_NOT_FOUND,
            ChangeResult.Exists => STATUS_OBJECT_NAME_COLLISION,
            ChangeResult.InvalidName => STATUS_OBJECT_NAME_INVALID,
            ChangeResult.NotEmpty => STATUS_DIRECTORY_NOT_EMPTY,

            // "In use by another program", which is what it is: the file is still being stored.
            ChangeResult.Waiting => STATUS_SHARING_VIOLATION,
            ChangeResult.Failed => STATUS_UNEXPECTED_IO_ERROR,
            _ => STATUS_ACCESS_DENIED
        };
    }

    // What of the changing access a program can get. The descriptors say the same.
    private uint GetChangingAccess(View? view, Node? node)
    {
        if (view != View.All || node is null || store.Changes is not { } changes)
        {
            return 0;
        }

        var path = node.GetRepositoryPath();
        if (node.Parent is not null && changes.IsReadOnly(path))
        {
            return 0;
        }

        var isMovable = node.Parent is not null && !changes.IsFixed(path);
        return (isMovable ? DELETE : 0) | (node.IsFolder ? ADDING_ACCESS : 0);
    }

    private byte[] GetSecurity(View? view, Node? node)
    {
        return GetChangingAccess(view, node) switch
        {
            DELETE => movable,
            ADDING_ACCESS => openFolder,
            DELETE | ADDING_ACCESS => movableFolder,
            _ => readOnly
        };
    }

    private async Task ReadRemoteAsync(Handle handle, string key, IntPtr buffer, long start, int length, bool isSequential, ulong hint)
    {
        try
        {
            if (isSequential && start > 0)
            {
                store.Content.ReadAhead(key, handle.Size, start);
            }

            var data = await store.Content.ReadRemoteAsync(key, handle.Size, start, length);
            Marshal.Copy(data, 0, buffer, data.Length);
            host!.SendReadResponse(hint, STATUS_SUCCESS, (uint) data.Length);
        }
        catch (Exception e)
        {
            Interlocked.Increment(ref readErrors);
            log($"read: {handle.Node!.GetPath('/')}: {e.Message}");
            host!.SendReadResponse(hint, e is RemoteUnavailableException ? STATUS_UNEXPECTED_NETWORK_ERROR : STATUS_UNEXPECTED_IO_ERROR, 0);
        }
    }

    private SafeFileHandle? OpenOnDisk(WaitingFile? waiting, string? key, long size)
    {
        if (waiting is not null)
        {
            try
            {
                return File.OpenHandle(waiting.FullPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            }
            catch (IOException e)
            {
                // It may have just been filed, and then its key has the same content.
                log($"read: {waiting.FullPath}: {e.Message}");
            }
        }

        return key is null ? null : store.Content.OpenLocal(key, size);
    }

    private int Resolve(string fileName, out View? view, out Node? node)
    {
        view = null;
        node = null;
        var parts = fileName.Split('\\', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0)
        {
            return STATUS_SUCCESS;
        }

        view = FindView(parts[0]);
        if (view is not { } found)
        {
            return parts.Length > 1 ? STATUS_OBJECT_PATH_NOT_FOUND : STATUS_OBJECT_NAME_NOT_FOUND;
        }

        node = store.Tree.Root;
        for (var index = 1; index < parts.Length; index++)
        {
            if (node.Children is null || !node.Children.TryGetValue(parts[index], out var child) || !child.IsIn(found))
            {
                return index < parts.Length - 1 || node.Children is null ? STATUS_OBJECT_PATH_NOT_FOUND : STATUS_OBJECT_NAME_NOT_FOUND;
            }

            node = child;
        }

        return STATUS_SUCCESS;
    }

    private static View? FindView(string name)
    {
        foreach (var view in views)
        {
            if (string.Equals(view.ToString(), name, StringComparison.OrdinalIgnoreCase))
            {
                return view;
            }
        }

        return null;
    }

    private (string Name, View? View, Node? Node)[] GetListing(Handle handle)
    {
        if (handle.View is not { } view)
        {
            return [.. views.Select(top => (top.ToString(), (View?) top, (Node?) store.Tree.Root))];
        }

        return
        [
            (".", null, null),
            ("..", null, null),
            .. handle.Node!.GetSorted().Where(child => child.IsIn(view)).Select(child => (child.Name, (View?)view, (Node?)child))
        ];
    }

    private uint GetAttributes(Node? node)
    {
        if (node is null || node.IsFolder)
        {
            return ATTRIBUTE_DIRECTORY;
        }

        var isHere = node.Waiting is not null || node.Key is not { } key || store.Content.IsLocal(key);
        return isHere ? ATTRIBUTE_NORMAL : ATTRIBUTE_RECALL_ON_DATA_ACCESS | ATTRIBUTE_OFFLINE;
    }

    private FileInfo GetInfo(View? view, Node? node)
    {
        var time = ToFileTime(node?.Time ?? startedAt);
        var size = node is { IsFolder: false } ? (ulong) node.Size : 0;
        return new FileInfo
        {
            FileAttributes = GetAttributes(node),
            FileSize = size,
            AllocationSize = (size + CLUSTER - 1) / CLUSTER * CLUSTER,
            CreationTime = time,
            LastAccessTime = time,
            LastWriteTime = time,
            ChangeTime = time,
            IndexNumber = ((node?.Id ?? 0) * VIEW_COUNT) + (view is { } shown ? (ulong) shown + 1 : 0)
        };
    }

    private void AddNotification(Node node, View view, TreeChange change)
    {
        // The system tells everybody about a change that it asked for itself, but knows only the folder All of it.
        if (store.Tree.IsChanging && view == View.All)
        {
            return;
        }

        if (notifications.Count >= MAXIMUM_NOTIFICATIONS)
        {
            // Nobody follows that many. An open window shows them when it is opened again.
            return;
        }

        notifications.Add(new NotifyInfo
        {
            FileName = GetShownPath(view, node),
            Action = change switch
            {
                TreeChange.Added => NotifyAction.Added,
                TreeChange.Removed => NotifyAction.Removed,
                _ => NotifyAction.Modified
            },
            Filter = change == TreeChange.Modified
                ? NotifyFilter.ChangeSize | NotifyFilter.ChangeLastWrite | NotifyFilter.ChangeAttributes
                : node.IsFolder ? NotifyFilter.ChangeDirName : NotifyFilter.ChangeFileName
        });
    }

    private static string GetShownPath(View view, Node node)
    {
        return node.Parent is null ? $"\\{view}" : $"\\{view}\\{node.GetPath('\\')}";
    }

    private static ulong ToFileTime(DateTime time)
    {
        return time == default ? 0 : (ulong) time.ToFileTimeUtc();
    }

    private static byte[] GetDescriptor(string text)
    {
        var descriptor = new RawSecurityDescriptor(text);
        var bytes = new byte[descriptor.BinaryLength];
        descriptor.GetBinaryForm(bytes, 0);
        return bytes;
    }
}
