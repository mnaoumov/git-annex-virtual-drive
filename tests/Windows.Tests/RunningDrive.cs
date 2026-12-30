using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;

namespace GitAnnexVirtualDrive.Tests;

/// <summary>The real program in its own process, over a throwaway repository, on a free drive letter.</summary>
public sealed class RunningDrive : IDisposable
{
    /// <summary>Tests with a drive run one after another, or two would take the same free letter.</summary>
    public const string COLLECTION = "drive";

    private const string LETTERS = "ZYXWVUTSRQPONMLKJIH";
    private const int EXIT_MILLISECONDS = 30000;
    private static readonly TimeSpan limit = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan pause = TimeSpan.FromMilliseconds(100);
    private readonly ConcurrentQueue<string> output = new();
    private readonly Process process;
    private readonly string settingsPath;

    public RunningDrive(Settings settings)
    {
        settingsPath = Path.Combine(settings.StateFolder, "settings.json");
        File.WriteAllText(settingsPath, JsonSerializer.Serialize(settings, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase }));
        MountPoint = settings.MountPoint;
        process = Start("mount");
        process.OutputDataReceived += (_, e) => output.Enqueue(e.Data ?? "");
        process.ErrorDataReceived += (_, e) => output.Enqueue(e.Data ?? "");
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
        WaitFor(() => process.HasExited || output.Any(static line => line.Contains(" mounted ")));
        if (process.HasExited)
        {
            throw new InvalidOperationException(string.Join('\n', output));
        }
    }

    public string MountPoint { get; }

    public string All => $@"{MountPoint}\All";

    public string Local => $@"{MountPoint}\Local";

    public string Outbox => $@"{MountPoint}\Outbox";

    public static string GetFreeLetter()
    {
        var used = DriveInfo.GetDrives().Select(static drive => drive.Name[0]).ToHashSet();
        return $"{LETTERS.First(letter => !used.Contains(letter))}:";
    }

    public static void WaitFor(Func<bool> isDone)
    {
        var clock = Stopwatch.StartNew();
        while (!isDone())
        {
            if (clock.Elapsed > limit)
            {
                throw new TimeoutException();
            }

            Thread.Sleep(pause);
        }
    }

    public (int ExitCode, string Output) Ask(string command)
    {
        using var asking = Start(command);
        var error = asking.StandardError.ReadToEndAsync();
        var text = asking.StandardOutput.ReadToEnd();
        asking.WaitForExit();
        return (asking.ExitCode, text + error.Result);
    }

    public bool WaitForExit()
    {
        return process.WaitForExit(EXIT_MILLISECONDS);
    }

    public void Kill()
    {
        process.Kill();
        process.WaitForExit();
    }

    public void Dispose()
    {
        if (!process.HasExited)
        {
            Ask("stop");
            if (!WaitForExit())
            {
                Kill();
            }
        }

        process.Dispose();
    }

    private Process Start(string command)
    {
        var start = new ProcessStartInfo(Path.Combine(AppContext.BaseDirectory, "git-annex-virtual-drive.exe"), [command, settingsPath])
        {
            CreateNoWindow = true,
            RedirectStandardError = true,
            RedirectStandardOutput = true
        };
        return Process.Start(start)!;
    }
}
