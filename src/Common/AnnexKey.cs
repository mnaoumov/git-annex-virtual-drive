using System.Security.Cryptography;
using System.Text;

namespace GitAnnexVirtualDrive;

/// <summary>Reads what git stores for an annexed file, and finds the object of a key.</summary>
public static class AnnexKey
{
    /// <summary>Stands before a blob id, in place of a key, for a file whose content git itself holds.</summary>
    public const string GIT_PREFIX = "git:";

    private const string OBJECTS = "annex/objects/";
    private const int HASH_FOLDER_LENGTH = 3;

    /// <summary>The longest pointer or link target that is looked at. git-annex itself stops at 32 KiB.</summary>
    public const int MAXIMUM_POINTER_LENGTH = 32768;

    /// <summary>
    /// The key file name in a link target (<c>../.git/annex/objects/Ab/cD/KEY/KEY</c>) or in the first line of a pointer
    /// (<c>/annex/objects/KEY</c>), or null when the text is neither.
    /// </summary>
    public static string? FromBlob(ReadOnlySpan<byte> blob)
    {
        if (blob.Length > MAXIMUM_POINTER_LENGTH)
        {
            return null;
        }

        var lineEnd = blob.IndexOf((byte) '\n');
        var line = Encoding.UTF8.GetString(lineEnd < 0 ? blob : blob[..lineEnd]).TrimEnd('\r').Replace('\\', '/');
        var isPointer = line.StartsWith("/" + OBJECTS, StringComparison.Ordinal);
        var isLink = line.Contains(".git/" + OBJECTS, StringComparison.Ordinal);
        if (!isPointer && !isLink)
        {
            return null;
        }

        var name = line[(line.LastIndexOf('/') + 1)..];
        return name.Length == 0 ? null : name;
    }

    public static bool IsInGit(string key)
    {
        return key.StartsWith(GIT_PREFIX, StringComparison.Ordinal);
    }

    /// <summary>The size a key states, or null for a key without one.</summary>
    public static long? GetSize(string keyFileName)
    {
        var end = keyFileName.IndexOf("--", StringComparison.Ordinal);
        if (end < 0)
        {
            return null;
        }

        foreach (var field in keyFileName[..end].Split('-').Skip(1))
        {
            if (field.StartsWith('s') && long.TryParse(field.AsSpan(1), out var size))
            {
                return size;
            }
        }

        return null;
    }

    /// <summary>The path of a key's object below an <c>annex/objects</c> folder that uses the lower-case hash folders.</summary>
    public static string GetObjectPath(string keyFileName)
    {
        var hash = Convert.ToHexStringLower(MD5.HashData(Encoding.UTF8.GetBytes(Unescape(keyFileName))));
        return Path.Combine(hash[..HASH_FOLDER_LENGTH], hash[HASH_FOLDER_LENGTH..(2 * HASH_FOLDER_LENGTH)], keyFileName, keyFileName);
    }

    // git-annex writes a key as a file name with these replacements, and hashes the key itself.
    private static string Unescape(string keyFileName)
    {
        return keyFileName.Replace('%', '/').Replace("&c", ":").Replace("&s", "%").Replace("&a", "&");
    }
}
