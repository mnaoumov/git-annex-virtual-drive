namespace GitAnnexVirtualDrive;

/// <summary>The answer to a change that a program asks for.</summary>
public enum ChangeResult
{
    Done,

    /// <summary>The settings protect the path, or the change makes no sense.</summary>
    Refused,

    /// <summary>The file was open while it went away in the repository.</summary>
    NotFound,

    /// <summary>The new name is taken.</summary>
    Exists,

    /// <summary>The repository cannot have such a name.</summary>
    InvalidName,

    NotEmpty,

    /// <summary>A file waits outside the repository still, and maybe nowhere else.</summary>
    Waiting,

    /// <summary>The change could not be written to the disk, so it was not made.</summary>
    Failed
}
