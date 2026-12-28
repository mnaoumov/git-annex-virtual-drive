using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace GitAnnexVirtualDrive.Tests;

/// <summary>
/// A small repository with annex pointers, an objects folder that plays the remote store, and a waiting folder. It needs
/// only git: what git-annex itself does is tested in <c>GitAnnexTests</c>.
/// </summary>
public sealed class TestStore : IDisposable
{
    private const int DELETE_ATTEMPTS = 50;
    private const int DELETE_PAUSE_MILLISECONDS = 100;

    public TestStore()
    {
        Root = Directory.CreateTempSubdirectory("git-annex-virtual-drive-").FullName;
        foreach (var folder in new[] { Repository, RemoteObjects, LocalObjects, WaitingFolder, StateFolder })
        {
            Directory.CreateDirectory(folder);
        }

        Git("init", "--quiet", "--initial-branch=main");
        Git("config", "user.name", "Test");
        Git("config", "user.email", "test@example.com");
        Git("config", "core.autocrlf", "false");
        Git("config", "core.ignorecase", "false");
        Git("config", "commit.gpgsign", "false");
    }

    public string Root { get; }

    public string Repository => Path.Combine(Root, "repository");

    public string RemoteObjects => Path.Combine(Root, "remote");

    public string LocalObjects => Path.Combine(Root, "local");

    public string WaitingFolder => Path.Combine(Root, "waiting");

    public string StateFolder => Path.Combine(Root, "state");

    public Settings GetSettings(string mountPoint = "X:")
    {
        return new Settings
        {
            MountPoint = mountPoint,
            PollSeconds = 1,
            StateFolder = StateFolder,
            Repository = new RepositorySettings { Folder = Repository },
            Content = new ContentSettings { RemoteObjects = RemoteObjects, LocalObjects = [LocalObjects], RemoteTimeoutSeconds = 2, RemotePauseSeconds = 1 },
            Outbox = new OutboxSettings { WaitingFolder = WaitingFolder }
        };
    }

    public static string GetKey(byte[] content, string extension = ".bin")
    {
        return $"SHA256E-s{content.Length}--{Convert.ToHexStringLower(SHA256.HashData(content))}{extension}";
    }

    public static byte[] GetContent(int length, int seed = 1)
    {
        var content = new byte[length];
        new Random(seed).NextBytes(content);
        return content;
    }

    /// <summary>Stages a pointer without a file in the work tree, so any name can be used on any system.</summary>
    public string Add(string path, byte[] content, bool isRemote = true, bool isLocal = false)
    {
        var key = GetKey(content);
        StageBlob(path, Encoding.UTF8.GetBytes($"/annex/objects/{key}\n"));
        if (isRemote)
        {
            WriteObject(RemoteObjects, key, content);
        }

        if (isLocal)
        {
            WriteObject(LocalObjects, key, content);
        }

        return key;
    }

    public void StageBlob(string path, byte[] content)
    {
        var id = Encoding.ASCII.GetString(Git(content, "hash-object", "-w", "--stdin")).Trim();
        // The list goes through the standard input, where no shell and no code page changes a name.
        Git(Encoding.UTF8.GetBytes($"100644 {id}\t{path}\0"), "update-index", "-z", "--index-info");
    }

    public void Remove(string path)
    {
        Git(Encoding.UTF8.GetBytes($"0 {new string('0', 40)}\t{path}\0"), "update-index", "-z", "--index-info");
    }

    public string Commit()
    {
        Git("commit", "--quiet", "--message", "test");
        return Encoding.ASCII.GetString(Git([], "rev-parse", "HEAD")).Trim();
    }

    public static string WriteObject(string objects, string key, byte[] content)
    {
        var path = Path.Combine(objects, AnnexKey.GetObjectPath(key));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, content);
        return path;
    }

    public string AddWaiting(string path, byte[] content)
    {
        var full = Path.Combine(WaitingFolder, path);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllBytes(full, content);
        return full;
    }

    /// <summary>Writes an answer about missing copies as an earlier run of the drive would have left it.</summary>
    public void SaveAnswer(string head, params string[] lackingPaths)
    {
        var answer = new { Head = head, AnnexBranch = (string?) null, AskedAt = DateTime.UtcNow, Question = new OutboxSettings().LackingCopies, LackingPaths = lackingPaths };
        File.WriteAllText(Path.Combine(StateFolder, "copies.json"), JsonSerializer.Serialize(answer));
    }

    public void Dispose()
    {
        foreach (var file in new DirectoryInfo(Root).EnumerateFiles("*", SearchOption.AllDirectories))
        {
            file.Attributes = FileAttributes.Normal;
        }

        // A process that was just ended keeps its working folder for a moment.
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                Directory.Delete(Root, recursive: true);
                return;
            }
            catch (IOException) when (attempt < DELETE_ATTEMPTS)
            {
                Thread.Sleep(DELETE_PAUSE_MILLISECONDS);
            }
        }
    }

    private void Git(params string[] arguments)
    {
        Git([], arguments);
    }

    private byte[] Git(byte[] input, params string[] arguments)
    {
        var start = new ProcessStartInfo("git", arguments)
        {
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            WorkingDirectory = Repository
        };
        using var process = Process.Start(start)!;
        process.StandardInput.BaseStream.Write(input);
        process.StandardInput.Close();
        using var output = new MemoryStream();
        process.StandardOutput.BaseStream.CopyTo(output);
        process.WaitForExit();
        return process.ExitCode == 0 ? output.ToArray() : throw new InvalidOperationException($"git {string.Join(' ', arguments)} ended with {process.ExitCode}");
    }
}
