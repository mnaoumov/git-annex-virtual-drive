using System.IO.Pipes;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Fsp;

namespace GitAnnexVirtualDrive.Windows;

/// <summary>What <c>status</c> prints.</summary>
public sealed record DriveStatus(int ProcessId, string Version, string MountPoint, DateTime StartedAt, long MemoryMegabytes, long ReadErrors, StoreStatus Store);

public static class Program
{
    private const int EXIT_OK = 0;
    private const int EXIT_FAILED = 1;
    private const int EXIT_USAGE = 2;
    private const int EXIT_NOT_RUNNING = 3;
    private const int CONNECT_MILLISECONDS = 5000;
    private const int PIPE_NAME_BYTES = 8;
    private const int BYTES_IN_MEGABYTE_SHIFT = 20;
    private const string STATUS = "status";
    private const string STOP = "stop";
    private const string UNDO = "undo";
    private const string FAILED = "failed: ";
    private static readonly TimeSpan loadPause = TimeSpan.FromSeconds(30);
    private static readonly JsonSerializerOptions jsonOptions = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase, WriteIndented = true };
    private static readonly Lock logGate = new();

    private static string Version => Assembly.GetExecutingAssembly().GetName().Version!.ToString(3);

    public static async Task<int> Main(string[] arguments)
    {
        Console.OutputEncoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
        try
        {
            switch (arguments)
            {
                case ["mount", var path]:
                    return await MountAsync(Settings.Read(path));
                case [STATUS or STOP, var path]:
                    return await AskAsync(Settings.Read(path), arguments[0]);
                case [UNDO, var path]:
                    return await AskAsync(Settings.Read(path), UNDO);
                case [UNDO, var path, var commit]:
                    return await AskAsync(Settings.Read(path), $"{UNDO} {commit}");
                case ["--version"]:
                    Console.WriteLine(Version);
                    return EXIT_OK;
                case ["--help"]:
                    PrintHelp(Console.Out);
                    return EXIT_OK;
                default:
                    PrintHelp(Console.Error);
                    return EXIT_USAGE;
            }
        }
        catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException)
        {
            await Console.Error.WriteLineAsync(e.Message);
            return EXIT_FAILED;
        }
    }

    private static void PrintHelp(TextWriter writer)
    {
        writer.WriteLine($"""
            git-annex-virtual-drive {Version}: a drive over a git-annex repository

            git-annex-virtual-drive mount <settings.json>    show the drive until it is stopped
            git-annex-virtual-drive status <settings.json>   print the state of the running drive as JSON
            git-annex-virtual-drive stop <settings.json>     commit what is pending, and stop the running drive
            git-annex-virtual-drive undo <settings.json> [commit]
                                                             undo the last series of changes, or the given commit of
                                                             the drive, with a new commit

            Exit codes: 0 done, 1 failed, 2 wrong usage, 3 no such drive is running.

            WinFsp - Windows File System Proxy, Copyright (C) Bill Zissimopoulos
            https://github.com/winfsp/winfsp
            """);
    }

    private static async Task<int> MountAsync(Settings settings)
    {
        using var stopping = new CancellationTokenSource();
        using var finished = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) =>
        {
            e.Cancel = true;
            stopping.Cancel();
        };

        // The pipe comes first: it also refuses a second drive over the same state folder.
        NamedPipeServerStream pipe;
        try
        {
            pipe = CreatePipe(settings, isFirst: true);
        }
        catch (Exception e) when (e is UnauthorizedAccessException or IOException)
        {
            await Console.Error.WriteLineAsync("A drive with this state folder is running already.");
            return EXIT_FAILED;
        }

        using var store = new Store(settings, WindowsNames.ToShown, Log);
        var drive = new Drive(store, settings, Log);
        var startedAt = DateTime.UtcNow;
        var serving = ServeAsync(pipe, settings, store, () => GetStatus(settings, startedAt, drive, store), stopping, finished.Token);
        if (!await LoadAsync(store, stopping.Token))
        {
            await finished.CancelAsync();
            await serving;
            return EXIT_OK;
        }

        using var host = new FileSystemHost(drive);
        int status;
        try
        {
            status = host.Mount(settings.MountPoint);
        }
        catch (Exception e) when (e is TypeInitializationException or DllNotFoundException)
        {
            await Console.Error.WriteLineAsync($"WinFsp is not installed (https://winfsp.dev): {e.GetBaseException().Message}");
            return EXIT_FAILED;
        }

        if (status != FileSystemBase.STATUS_SUCCESS)
        {
            await Console.Error.WriteLineAsync($"{settings.MountPoint} cannot be mounted: status {status:X8}");
            return EXIT_FAILED;
        }

        Log($"mounted {settings.MountPoint}, process {Environment.ProcessId}");
        store.Refreshed = drive.SendNotifications;
        await store.RunAsync(stopping.Token);
        host.Unmount();
        Log("unmounted");
        await store.FinishAsync();

        // Until here the pipe answers, so whoever stopped the drive can see when it is really gone.
        await finished.CancelAsync();
        await serving;
        return EXIT_OK;
    }

    // An empty drive would look like lost files, so nothing is mounted before the names are there. At logon the
    // repository may need a while to answer.
    private static async Task<bool> LoadAsync(Store store, CancellationToken cancellation)
    {
        while (!cancellation.IsCancellationRequested)
        {
            try
            {
                await store.LoadAsync(cancellation);
                return true;
            }
            catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
            {
                return false;
            }
            catch (Exception e)
            {
                Log($"not loaded, next try in {loadPause.TotalSeconds:F0} s: {e.Message}");
            }

            try
            {
                await Task.Delay(loadPause, cancellation);
            }
            catch (OperationCanceledException)
            {
                return false;
            }
        }

        return false;
    }

    private static DriveStatus GetStatus(Settings settings, DateTime startedAt, Drive drive, Store store)
    {
        return new DriveStatus(Environment.ProcessId, Version, settings.MountPoint, startedAt, Environment.WorkingSet >> BYTES_IN_MEGABYTE_SHIFT, drive.ReadErrors, store.GetStatus());
    }

    private static async Task ServeAsync(NamedPipeServerStream pipe, Settings settings, Store store, Func<DriveStatus> getStatus, CancellationTokenSource stopping, CancellationToken finished)
    {
        while (true)
        {
            try
            {
                await using (pipe)
                {
                    await pipe.WaitForConnectionAsync(finished);
                    using var limit = CancellationTokenSource.CreateLinkedTokenSource(finished);
                    limit.CancelAfter(CONNECT_MILLISECONDS);
                    using var reader = new StreamReader(pipe, leaveOpen: true);
                    var command = await reader.ReadLineAsync(limit.Token);
                    var answer = command switch
                    {
                        STOP => "stopping",
                        _ when command?.Split(' ')[0] == UNDO => await UndoAsync(store, command[UNDO.Length..].Trim()),
                        _ => JsonSerializer.Serialize(getStatus(), jsonOptions)
                    };
                    await using (var writer = new StreamWriter(pipe, leaveOpen: true))
                    {
                        await writer.WriteLineAsync(answer);
                    }

                    if (command == STOP)
                    {
                        await stopping.CancelAsync();
                    }
                }
            }
            catch (OperationCanceledException) when (finished.IsCancellationRequested)
            {
                return;
            }
            catch (Exception e) when (e is IOException or OperationCanceledException)
            {
                Log($"command: {e.Message}");
            }

            pipe = CreatePipe(settings, isFirst: false);
        }
    }

    private static async Task<string> UndoAsync(Store store, string commit)
    {
        try
        {
            return $"undone: {await store.UndoAsync(commit.Length == 0 ? null : commit)}";
        }
        catch (Exception e)
        {
            Log($"undo: {e.Message}");
            return FAILED + e.Message;
        }
    }

    private static async Task<int> AskAsync(Settings settings, string command)
    {
        await using var pipe = new NamedPipeClientStream(".", GetPipeName(settings), PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        try
        {
            await pipe.ConnectAsync(CONNECT_MILLISECONDS);
        }
        catch (TimeoutException)
        {
            await Console.Error.WriteLineAsync("The drive is not running.");
            return EXIT_NOT_RUNNING;
        }

        await using (var writer = new StreamWriter(pipe, leaveOpen: true))
        {
            await writer.WriteLineAsync(command);
        }

        using var reader = new StreamReader(pipe);
        var answer = await reader.ReadToEndAsync();
        Console.Write(answer);
        return answer.StartsWith(FAILED, StringComparison.Ordinal) ? EXIT_FAILED : EXIT_OK;
    }

    private static NamedPipeServerStream CreatePipe(Settings settings, bool isFirst)
    {
        var options = PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly | (isFirst ? PipeOptions.FirstPipeInstance : PipeOptions.None);
        return new NamedPipeServerStream(GetPipeName(settings), PipeDirection.InOut, 1, PipeTransmissionMode.Byte, options);
    }

    private static string GetPipeName(Settings settings)
    {
        var folder = Path.GetFullPath(settings.StateFolder).ToUpperInvariant();
        return $"git-annex-virtual-drive-{Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(folder)).AsSpan(0, PIPE_NAME_BYTES))}";
    }

    private static void Log(string message)
    {
        lock (logGate)
        {
            Console.WriteLine($"{DateTime.Now:yyyy-MM-dd HH:mm:ss} {message}");
        }
    }
}
