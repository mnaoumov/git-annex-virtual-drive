using System.Collections.Concurrent;
using System.Diagnostics;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text.Json;

namespace GitAnnexVirtualDrive.Tests;

[Collection(RunningDrive.COLLECTION)]
public sealed class DriveTests : IDisposable
{
    private const int LARGE = (2 * 1024 * 1024) + 777;
    private const int PARALLEL_READS = 16;
    private const int EXIT_NOT_RUNNING = 3;
    private static readonly byte[] large = TestStore.GetContent(LARGE, seed: 1);
    private static readonly byte[] kept = TestStore.GetContent(500, seed: 2);
    private static readonly byte[] waiting = TestStore.GetContent(300, seed: 3);
    private readonly TestStore files = new();
    private readonly RunningDrive drive;

    public DriveTests()
    {
        files.Add("folder/large file.bin", large);
        files.Add("folder/музика/kept.bin", kept, isLocal: true);
        files.Add("lacking.bin", kept);
        files.StageBlob("notes.txt", "hello"u8.ToArray());
        files.SaveAnswer(files.Commit(), "lacking.bin");
        files.AddWaiting(@"new\waiting.bin", waiting);
        drive = new RunningDrive(files.GetSettings(RunningDrive.GetFreeLetter()));
    }

    [Fact]
    public void ShowsTheSamePathsInThreeFolders()
    {
        Assert.Equal(["All", "Local", "Outbox"], Directory.GetDirectories(drive.MountPoint + @"\").Select(Path.GetFileName));
        Assert.Equal([@"folder\large file.bin", @"folder\музика\kept.bin", "lacking.bin", @"new\waiting.bin", "notes.txt"], GetFiles(drive.All));
        Assert.Equal([@"folder\музика\kept.bin", "lacking.bin"], GetFiles(drive.Local));
        Assert.Equal(["lacking.bin", @"new\waiting.bin"], GetFiles(drive.Outbox));
        Assert.True(File.Exists(drive.All + @"\FOLDER\LARGE FILE.BIN"));
        Assert.False(File.Exists(drive.Local + @"\notes.txt"));
    }

    [Fact]
    public void ReadsEveryKindOfFile()
    {
        Assert.Equal(large, File.ReadAllBytes(drive.All + @"\folder\large file.bin"));
        Assert.Equal(kept, File.ReadAllBytes(drive.Local + @"\folder\музика\kept.bin"));
        Assert.Equal(waiting, File.ReadAllBytes(drive.Outbox + @"\new\waiting.bin"));
        Assert.Equal("hello", File.ReadAllText(drive.All + @"\notes.txt"));
        Parallel.For(0, PARALLEL_READS, _ => Assert.Equal(large, File.ReadAllBytes(drive.All + @"\folder\large file.bin")));
    }

    [Fact]
    public void MarksOnlyWhatIsNotOnThisMachine()
    {
        Assert.True(File.GetAttributes(drive.All + @"\folder\large file.bin").HasFlag(FileAttributes.Offline));
        foreach (var path in new[] { @"folder\музика\kept.bin", @"new\waiting.bin", "notes.txt" })
        {
            Assert.False(File.GetAttributes(Path.Combine(drive.All, path)).HasFlag(FileAttributes.Offline));
        }
    }

    [Fact]
    public void RefusesEveryChange()
    {
        foreach (var file in new[] { drive.All + @"\folder\large file.bin", drive.Local + @"\folder\музика\kept.bin", drive.Outbox + @"\new\waiting.bin" })
        {
            AssertRefused(() => File.Delete(file));
            AssertRefused(() => File.Move(file, file + ".moved"));
            AssertRefused(() => File.WriteAllText(file, "x"));
            AssertRefused(() => File.AppendAllText(file, "x"));
            AssertRefused(() => File.SetLastWriteTimeUtc(file, DateTime.UtcNow));
            AssertRefused(() => File.SetAttributes(file, FileAttributes.Hidden));
            AssertRefused(() => new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read, 1, FileOptions.DeleteOnClose).Dispose());
            AssertRefused(() => Allow(file));
        }

        AssertRefused(() => File.WriteAllText(drive.All + @"\fresh.txt", "x"));
        AssertRefused(() => File.WriteAllText(drive.MountPoint + @"\fresh.txt", "x"));
        AssertRefused(() => Directory.CreateDirectory(drive.All + @"\fresh"));
        AssertRefused(() => Directory.Move(drive.All + @"\folder", drive.All + @"\moved"));
        AssertRefused(() => Directory.Delete(drive.All + @"\folder", recursive: true));
        Assert.Equal(5, GetFiles(drive.All).Length);
        Assert.Equal(waiting, File.ReadAllBytes(Path.Combine(files.WaitingFolder, @"new\waiting.bin")));
    }

    [Fact]
    public void ANewCommitIsShownAndReported()
    {
        var events = new ConcurrentBag<string>();
        using var watcher = new FileSystemWatcher(drive.All) { IncludeSubdirectories = true };
        watcher.Created += (_, e) => events.Add($"created {e.Name}");
        watcher.Deleted += (_, e) => events.Add($"deleted {e.Name}");
        watcher.EnableRaisingEvents = true;
        files.Remove("lacking.bin");
        files.Add("folder/renamed.bin", kept);
        files.Commit();
        RunningDrive.WaitFor(() => events.Contains(@"created folder\renamed.bin") && events.Contains("deleted lacking.bin"));
        Assert.Equal(kept, File.ReadAllBytes(drive.All + @"\folder\renamed.bin"));
        Assert.Contains(@"folder\renamed.bin", GetFiles(drive.Outbox));
    }

    [Fact]
    public void AFileThatCannotBeReadFailsAndTheRestWorks()
    {
        Directory.Move(files.RemoteObjects, files.RemoteObjects + "-away");
        var clock = Stopwatch.StartNew();
        Assert.ThrowsAny<IOException>(() => File.ReadAllBytes(drive.All + @"\folder\large file.bin"));
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(10));
        Assert.Equal(kept, File.ReadAllBytes(drive.All + @"\folder\музика\kept.bin"));
        Directory.Move(files.RemoteObjects + "-away", files.RemoteObjects);
        Assert.Equal(large, File.ReadAllBytes(drive.All + @"\folder\large file.bin"));
    }

    [Fact]
    public void TellsItsStateAndStops()
    {
        var (exitCode, text) = drive.Ask("status");
        Assert.Equal(0, exitCode);
        var status = JsonDocument.Parse(text).RootElement;
        Assert.Equal(5, status.GetProperty("store").GetProperty("files").GetInt32());
        Assert.Equal(2, status.GetProperty("store").GetProperty("outboxFiles").GetInt32());

        Assert.ThrowsAny<InvalidOperationException>(() => new RunningDrive(files.GetSettings(RunningDrive.GetFreeLetter())));
        Assert.Equal(0, drive.Ask("stop").ExitCode);
        Assert.True(drive.WaitForExit());
        Assert.False(Directory.Exists(drive.All));
        Assert.Equal(EXIT_NOT_RUNNING, drive.Ask("status").ExitCode);
    }

    [Fact]
    public void AKilledDriveGoesAwayAndComesBack()
    {
        drive.Kill();
        Assert.False(Directory.Exists(drive.All));
        using var again = new RunningDrive(files.GetSettings(drive.MountPoint));
        Assert.Equal(5, GetFiles(again.All).Length);
    }

    public void Dispose()
    {
        drive.Dispose();
        files.Dispose();
    }

    private static void AssertRefused(Action change)
    {
        var error = Record.Exception(change);
        Assert.True(error is UnauthorizedAccessException or IOException, $"Not refused: {error}");
    }

    private static void Allow(string path)
    {
        var file = new FileInfo(path);
        var security = file.GetAccessControl();
        security.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.WorldSid, null), FileSystemRights.FullControl, AccessControlType.Allow));
        file.SetAccessControl(security);
    }

    private static string[] GetFiles(string folder)
    {
        return [.. Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories).Select(path => Path.GetRelativePath(folder, path)).Order(StringComparer.Ordinal)];
    }
}
