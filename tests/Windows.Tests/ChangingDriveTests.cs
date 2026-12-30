using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using System.Text.Json;

namespace GitAnnexVirtualDrive.Tests;

/// <summary>Renames, moves and deletes as programs ask for them, through a mounted drive.</summary>
[Collection(RunningDrive.COLLECTION)]
public sealed class ChangingDriveTests : IDisposable
{
    private const uint SHELL_MOVE = 1;
    private const uint SHELL_DELETE = 3;
    private const uint SHELL_RENAME = 4;

    // Silent, no questions, to the recycle bin when there is one, no error windows, and no questions about new folders.
    private const ushort SHELL_FLAGS = 0x4 | 0x10 | 0x40 | 0x400 | 0x200;
    private static readonly byte[] one = TestStore.GetContent(1000, seed: 1);
    private static readonly byte[] two = TestStore.GetContent(500, seed: 2);
    private readonly TestStore files = new();
    private RunningDrive drive;

    public ChangingDriveTests()
    {
        files.AddLink("folder/one.bin", one);
        files.AddLink("folder/глибше/two.bin", two);
        files.AddLink("three.bin", two);
        files.StageBlob("tools/tool.txt", "tool"u8.ToArray());
        files.SaveAnswer(files.Commit(), "folder/глибше/two.bin");
        files.CheckOut();
        files.AddWaiting(@"new\waiting.bin", one);
        drive = new RunningDrive(GetSettings(quietSeconds: 1));
    }

    [Fact]
    public void ChangesBecomeACommitAndCanBeUndone()
    {
        var before = files.Files;
        var head = files.Head;
        File.Move(drive.All + @"\folder\one.bin", drive.All + @"\One.bin");
        File.Move(drive.All + @"\One.bin", drive.All + @"\one.bin");
        Directory.CreateDirectory(drive.All + @"\нова\папка");
        Directory.Move(drive.All + @"\folder\глибше", drive.All + @"\нова\папка\two");
        File.Delete(drive.All + @"\three.bin");
        Assert.Equal([@"new\waiting.bin", "one.bin", @"tools\tool.txt", @"нова\папка\two\two.bin"], GetFiles(drive.All));
        Assert.Equal(["one.bin"], Directory.GetFiles(drive.All).Select(Path.GetFileName));
        Assert.Equal(one, File.ReadAllBytes(drive.All + @"\one.bin"));
        Assert.Equal(two, File.ReadAllBytes(drive.Outbox + @"\нова\папка\two\two.bin"));

        RunningDrive.WaitFor(() => files.Head != head && GetPending() == 0);
        Assert.Equal(["one.bin", "tools/tool.txt", "нова/папка/two/two.bin"], files.Files);
        Assert.Equal("", files.Run("status", "--porcelain"));

        var (exitCode, text) = drive.Ask("undo");
        Assert.True(exitCode == 0, text);
        Assert.Equal(before, files.Files);
        Assert.Equal([@"folder\one.bin", @"folder\глибше\two.bin", @"new\waiting.bin", "three.bin", @"tools\tool.txt"], GetFiles(drive.All));
        Assert.Equal(1, drive.Ask("undo").ExitCode);
    }

    [Fact]
    public void AFolderIsDeletedWithEverythingInIt()
    {
        Directory.Delete(drive.All + @"\folder", recursive: true);
        Assert.False(Directory.Exists(drive.All + @"\folder"));
        Assert.Equal(0, drive.Ask("stop").ExitCode);
        Assert.True(drive.WaitForExit());
        Assert.Equal(["three.bin", "tools/tool.txt"], files.Files);

        // Only the names went.
        Assert.Equal(2, Directory.GetFiles(files.RemoteObjects, "*", SearchOption.AllDirectories).Length);
    }

    [Fact]
    public void TheWindowsShellCanRenameMoveAndDelete()
    {
        RunShell(SHELL_RENAME, drive.All + @"\folder\one.bin", drive.All + @"\folder\1.bin");
        Directory.CreateDirectory(drive.All + @"\target");
        RunShell(SHELL_MOVE, drive.All + @"\folder", drive.All + @"\target");
        RunShell(SHELL_DELETE, drive.All + @"\three.bin", null);
        Assert.Equal([@"new\waiting.bin", @"target\folder\1.bin", @"target\folder\глибше\two.bin", @"tools\tool.txt"], GetFiles(drive.All));
        RunShell(SHELL_DELETE, drive.All + @"\target", null);
        Assert.Equal([@"new\waiting.bin", @"tools\tool.txt"], GetFiles(drive.All));
        Assert.Equal(["All", "Local", "Outbox"], Directory.GetFileSystemEntries(drive.MountPoint + @"\").Select(Path.GetFileName));
    }

    [Fact]
    public void AKillRightAfterAChangeLosesNothing()
    {
        drive.Kill();
        drive.Dispose();
        drive = new RunningDrive(GetSettings(quietSeconds: 3600));
        for (var number = 0; number < 20; number++)
        {
            File.Move(drive.All + $@"\{(number == 0 ? "three" : $"{number}")}.bin", drive.All + $@"\{number + 1}.bin");
        }

        File.Delete(drive.All + @"\folder\one.bin");
        drive.Kill();
        drive.Dispose();
        drive = new RunningDrive(GetSettings(quietSeconds: 1));
        Assert.Equal(["20.bin", @"folder\глибше\two.bin", @"new\waiting.bin", @"tools\tool.txt"], GetFiles(drive.All));
        RunningDrive.WaitFor(() => files.Files.Contains("20.bin"));
        Assert.Equal(["20.bin", "folder/глибше/two.bin", "tools/tool.txt"], files.Files);
    }

    [Fact]
    public void RefusesEverythingElse()
    {
        var file = drive.All + @"\folder\one.bin";
        AssertRefused(() => File.WriteAllText(file, "x"));
        AssertRefused(() => File.AppendAllText(file, "x"));
        AssertRefused(() => File.Copy(drive.All + @"\three.bin", file, overwrite: true));
        AssertRefused(() => File.Move(drive.All + @"\three.bin", file, overwrite: true));
        AssertRefused(() => File.Move(drive.All + @"\three.bin", file));
        AssertRefused(() => File.SetAttributes(file, FileAttributes.Hidden));
        AssertRefused(() => File.WriteAllText(drive.All + @"\fresh.txt", "x"));
        AssertRefused(() => File.Move(drive.All + @"\tools\tool.txt", drive.All + @"\tool.txt"));
        AssertRefused(() => File.Delete(drive.All + @"\tools\tool.txt"));
        AssertRefused(() => Directory.Move(drive.All + @"\tools", drive.All + @"\tools2"));
        AssertRefused(() => File.Move(drive.All + @"\new\waiting.bin", drive.All + @"\waiting.bin"));
        AssertRefused(() => File.Delete(drive.All + @"\new\waiting.bin"));
        AssertRefused(() => Directory.Move(drive.All + @"\new", drive.All + @"\new2"));
        AssertRefused(() => Directory.Delete(drive.All + @"\folder"));
        AssertRefused(() => File.Move(drive.All + @"\three.bin", drive.All + $@"\{new string('ж', 200)}"));
        AssertRefused(() => File.Move(drive.All + @"\three.bin", drive.Local + @"\three.bin"));
        AssertRefused(() => File.Move(drive.All + @"\three.bin", drive.MountPoint + @"\three.bin"));
        AssertRefused(() => Directory.Move(drive.All, drive.MountPoint + @"\Everything"));
        AssertRefused(() => Directory.CreateDirectory(drive.MountPoint + @"\fresh"));
        foreach (var view in new[] { drive.Local, drive.Outbox })
        {
            AssertRefused(() => Directory.CreateDirectory(view + @"\fresh"));
        }

        AssertRefused(() => File.Move(drive.Outbox + @"\folder\глибше\two.bin", drive.Outbox + @"\two.bin"));
        AssertRefused(() => File.Delete(drive.Outbox + @"\folder\глибше\two.bin"));
        Assert.Equal([@"folder\one.bin", @"folder\глибше\two.bin", @"new\waiting.bin", "three.bin", @"tools\tool.txt"], GetFiles(drive.All));
        Assert.Equal(0, GetPending());
    }

    [Fact]
    public void AMoveIsReportedInTheOtherFolders()
    {
        var events = new ConcurrentBag<string>();
        using var watcher = new FileSystemWatcher(drive.Outbox) { IncludeSubdirectories = true };
        watcher.Created += (_, e) => events.Add($"created {e.Name}");
        watcher.Deleted += (_, e) => events.Add($"deleted {e.Name}");
        watcher.EnableRaisingEvents = true;
        Directory.Move(drive.All + @"\folder", drive.All + @"\moved");
        RunningDrive.WaitFor(() => events.Contains("created moved") && events.Contains("deleted folder"));
    }

    public void Dispose()
    {
        drive.Dispose();
        files.Dispose();
    }

    private Settings GetSettings(int quietSeconds)
    {
        var letter = drive?.MountPoint ?? RunningDrive.GetFreeLetter();
        return files.GetSettings(letter) with { Changes = new ChangeSettings { QuietSeconds = quietSeconds, ReadOnlyPaths = ["tools"] } };
    }

    private int GetPending()
    {
        return JsonDocument.Parse(drive.Ask("status").Output).RootElement.GetProperty("store").GetProperty("changes").GetProperty("pending").GetInt32();
    }

    private static void AssertRefused(Action change)
    {
        var error = Record.Exception(change);
        Assert.True(error is UnauthorizedAccessException or IOException, $"Not refused: {error}");
    }

    private static string[] GetFiles(string folder)
    {
        return [.. Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories).Select(path => Path.GetRelativePath(folder, path)).Order(StringComparer.Ordinal)];
    }

    private static void RunShell(uint function, string from, string? to)
    {
        var operation = new ShellOperation { Function = function, From = from + "\0", To = to is null ? null : to + "\0", Flags = SHELL_FLAGS };
        var result = SHFileOperation(ref operation);
        Assert.True(result == 0 && operation.IsAborted == 0, $"The shell answered {result:X} for {from}");
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, EntryPoint = "SHFileOperationW")]
    private static extern int SHFileOperation(ref ShellOperation operation);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct ShellOperation
    {
        public IntPtr Window;
        public uint Function;
        [MarshalAs(UnmanagedType.LPWStr)]
        public string From;
        [MarshalAs(UnmanagedType.LPWStr)]
        public string? To;
        public ushort Flags;
        public int IsAborted;
        public IntPtr NameMappings;
        [MarshalAs(UnmanagedType.LPWStr)]
        public string? Title;
    }
}
