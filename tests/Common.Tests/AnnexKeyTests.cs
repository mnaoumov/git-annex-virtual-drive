using System.Text;

namespace GitAnnexVirtualDrive.Tests;

public sealed class AnnexKeyTests
{
    private const string KEY = "SHA256E-s5--2cf24dba5fb0a30e26e83b2ac5b9e29e1b161e5c1fa7425e73043362938b9824.txt";

    [Theory]
    [InlineData("../../.git/annex/objects/Ab/cD/" + KEY + "/" + KEY)]
    [InlineData("/annex/objects/" + KEY + "\n")]
    [InlineData("/annex/objects/" + KEY + "\r\nmore")]
    [InlineData("..\\.git\\annex\\objects\\Ab\\cD\\" + KEY + "\\" + KEY)]
    public void ReadsLinksAndPointers(string blob)
    {
        Assert.Equal(KEY, AnnexKey.FromBlob(Encoding.UTF8.GetBytes(blob)));
    }

    [Theory]
    [InlineData("")]
    [InlineData("hello")]
    [InlineData("see /annex/objects/" + KEY)]
    public void LeavesOtherContentToGit(string blob)
    {
        Assert.Null(AnnexKey.FromBlob(Encoding.UTF8.GetBytes(blob)));
    }

    [Theory]
    [InlineData(KEY, 5L)]
    [InlineData("SHA256E-s6442450944-S1048576-C3--aa.bin", 6442450944L)]
    [InlineData("WORM-s12-m1700000000--a-s9--b", 12L)]
    [InlineData("URL--http&c%%example.com%a", null)]
    public void ReadsTheSize(string key, long? size)
    {
        Assert.Equal(size, AnnexKey.GetSize(key));
    }
}
