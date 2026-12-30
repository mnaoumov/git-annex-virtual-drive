using System.Text.Json;
using System.Text.Json.Serialization;

namespace GitAnnexVirtualDrive;

/// <summary>Everything that differs between two stores. Nothing about a store is written in the code.</summary>
public sealed record Settings
{
    private static readonly JsonSerializerOptions jsonOptions = new()
    {
        AllowTrailingCommas = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        ReadCommentHandling = JsonCommentHandling.Skip,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
    };

    /// <summary>Where the drive appears, for example <c>X:</c>.</summary>
    public required string MountPoint { get; init; }

    public string VolumeLabel { get; init; } = "git-annex";

    public required RepositorySettings Repository { get; init; }

    public required ContentSettings Content { get; init; }

    public OutboxSettings Outbox { get; init; } = new();

    /// <summary>What the drive may change. Without it the drive is read-only.</summary>
    public ChangeSettings? Changes { get; init; }

    /// <summary>How often a new commit and a new waiting file are looked for.</summary>
    public int PollSeconds { get; init; } = 10;

    /// <summary>A folder for what the drive remembers between two starts. It never holds file content.</summary>
    public required string StateFolder { get; init; }

    public static Settings Read(string path)
    {
        return Parse(File.ReadAllText(path));
    }

    public static Settings Parse(string json)
    {
        var settings = JsonSerializer.Deserialize<Settings>(json, jsonOptions) ?? throw new JsonException("The settings are empty.");
        if (settings.PollSeconds < 1 || settings.Content.RemoteTimeoutSeconds < 1 || settings.Outbox.CheckMinutes < 1 || settings.Changes is { QuietSeconds: < 1 })
        {
            throw new JsonException("pollSeconds, remoteTimeoutSeconds, checkMinutes and quietSeconds must be 1 or more.");
        }

        return settings with
        {
            StateFolder = Environment.ExpandEnvironmentVariables(settings.StateFolder)
        };
    }
}

/// <summary>How to run <c>git</c> in the repository whose names the drive shows.</summary>
public sealed record RepositorySettings
{
    /// <summary>What comes before <c>git</c>, for a repository inside WSL or on another machine. Empty for one on this machine.</summary>
    public string[] CommandPrefix { get; init; } = [];

    /// <summary>The working directory of the command. Not needed when the prefix sets it.</summary>
    public string? Folder { get; init; }
}

/// <summary>Where the content of a key is read from.</summary>
public sealed record ContentSettings
{
    /// <summary>The <c>annex/objects</c> folders on this machine. A file whose content is in one of them is shown in Local.</summary>
    public string[] LocalObjects { get; init; } = [];

    /// <summary>The <c>annex/objects</c> folder of the store that holds everything. It is opened for reading only.</summary>
    public required string RemoteObjects { get; init; }

    public int RemoteTimeoutSeconds { get; init; } = 10;

    /// <summary>After a timeout, how long a read fails at once instead of waiting again.</summary>
    public int RemotePauseSeconds { get; init; } = 5;
}

/// <summary>How renames, moves and deletes in the drive become commits. All paths are paths in the repository.</summary>
public sealed record ChangeSettings
{
    /// <summary>After this long without a change, the changes since the last commit become one commit.</summary>
    public int QuietSeconds { get; init; } = 60;

    /// <summary>What a commit message starts with, for example <c>chore: </c>.</summary>
    public string MessagePrefix { get; init; } = "";

    /// <summary>Files and folders that stay as they are, with everything in them and with the names of the folders above.</summary>
    public string[] ReadOnlyPaths { get; init; } = [];

    /// <summary>Folders that keep their place, with the names of the folders above. What is in them can change.</summary>
    public string[] FixedFolders { get; init; } = [];

    /// <summary>A command that runs in the repository after a commit of the drive, for example to publish it.</summary>
    public string[] AfterCommit { get; init; } = [];
}

/// <summary>Which files lack copies.</summary>
public sealed record OutboxSettings
{
    /// <summary>The matching options of <c>git annex find</c> that select the files that lack copies.</summary>
    public string[] LackingCopies { get; init; } = ["--lackingcopies=1"];

    /// <summary>The shortest time between two such queries. They run in the background.</summary>
    public int CheckMinutes { get; init; } = 60;

    /// <summary>A folder with files that are not in the repository yet, each at its final path.</summary>
    public string? WaitingFolder { get; init; }

    public string[] IgnoredNames { get; init; } = ["desktop.ini", "Thumbs.db", ".DS_Store"];
}
