using System.Diagnostics;

namespace GitAnnexVirtualDrive.Tests;

/// <summary>
/// The same reading over a real, throwaway git-annex repository with a second store. On Windows it is made inside WSL,
/// as symbolic links need it.
/// </summary>
public sealed class GitAnnexTests
{
    private const string MAKE = """
        set -e
        root=$(mktemp -d)
        export GIT_AUTHOR_NAME=Test GIT_AUTHOR_EMAIL=test@example.com GIT_COMMITTER_NAME=Test GIT_COMMITTER_EMAIL=test@example.com
        git init --quiet --bare "$root/remote"
        git -C "$root/remote" annex init remote >&2
        git init --quiet "$root/repository"
        cd "$root/repository"
        git annex init here >&2
        git annex numcopies 2 >&2
        git remote add remote "$root/remote"
        mkdir -p 'folder/глибше'
        printf 'one content' > 'folder/глибше/one two.txt'
        printf 'second' > unlocked.txt
        printf 'only here' > alone.txt
        git annex add . >&2
        git annex unlock unlocked.txt >&2
        git commit --quiet -m first >&2
        git annex copy --to=remote 'folder/глибше/one two.txt' unlocked.txt >&2
        printf '%s' "$root"
        """;

    [Fact]
    public async Task ReadsARealRepository()
    {
        string[] prefix = OperatingSystem.IsWindows() ? ["wsl.exe", "--exec"] : [];
        var cancellation = TestContext.Current.CancellationToken;
        if (OperatingSystem.IsWindows() && !await HasGitAnnexAsync(prefix))
        {
            Assert.Skip("WSL has no git-annex. The Linux run of the tests covers this.");
        }

        var root = await RunAsync([.. prefix, "bash", "-c", MAKE]);
        var state = Directory.CreateTempSubdirectory("git-annex-virtual-drive-").FullName;
        try
        {
            var shown = OperatingSystem.IsWindows() ? (await RunAsync([.. prefix, "wslpath", "-w", root])).Trim() : root;
            var settings = new Settings
            {
                MountPoint = "X:",
                StateFolder = state,
                Repository = OperatingSystem.IsWindows()
                    ? new RepositorySettings { CommandPrefix = ["wsl.exe", "--cd", $"{root}/repository", "--exec"] }
                    : new RepositorySettings { Folder = $"{root}/repository" },
                Content = new ContentSettings { RemoteObjects = Path.Combine(shown, "remote", "annex", "objects") }
            };
            using var store = new Store(settings, static name => name, new List<string>().Add);
            await store.LoadAsync(cancellation);
            await store.RefreshAsync(cancellation);
            await store.WaitForCopiesAsync();
            var status = store.GetStatus();
            Assert.Null(status.CopiesError);
            Assert.NotNull(status.CopiesAskedAt);
            Assert.Equal(3, status.Files);
            Assert.True(store.Tree.FindShown("alone.txt")!.IsIn(View.Outbox));
            Assert.Equal(1, status.OutboxFiles);
            foreach (var (path, content) in new[] { ("folder/глибше/one two.txt", "one content"), ("unlocked.txt", "second") })
            {
                var node = store.Tree.FindShown(path)!;
                var data = await store.Content.ReadRemoteAsync(node.Key!, node.Size, 0, int.MaxValue);
                Assert.Equal(content, System.Text.Encoding.UTF8.GetString(data));
            }
        }
        finally
        {
            Directory.Delete(state, recursive: true);
            await RunAsync([.. prefix, "bash", "-c", "chmod -R u+w \"$1\" && rm -r \"$1\"", "remove", root]);
        }
    }

    private static async Task<bool> HasGitAnnexAsync(string[] prefix)
    {
        try
        {
            await RunAsync([.. prefix, "git", "annex", "version", "--raw"]);
            return true;
        }
        catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            return false;
        }
    }

    private static async Task<string> RunAsync(string[] command)
    {
        var start = new ProcessStartInfo(command[0], command[1..])
        {
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = System.Text.Encoding.UTF8
        };
        using var process = Process.Start(start)!;
        var error = process.StandardError.ReadToEndAsync();
        var output = await process.StandardOutput.ReadToEndAsync();
        await process.WaitForExitAsync();
        return process.ExitCode == 0 ? output : throw new InvalidOperationException($"{command[0]} ended with {process.ExitCode}: {await error}");
    }
}
