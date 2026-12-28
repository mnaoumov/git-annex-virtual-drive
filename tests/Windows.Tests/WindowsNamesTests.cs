using GitAnnexVirtualDrive.Windows;

namespace GitAnnexVirtualDrive.Tests;

public sealed class WindowsNamesTests
{
    [Theory]
    [InlineData("plain name.txt", "plain name.txt")]
    [InlineData("що це?", "що це\uFF1F")]
    [InlineData("a:b|c", "a\uFF1Ab\uFF5Cc")]
    [InlineData("ends with a dot.", "ends with a dot\uFF0E")]
    [InlineData("ends with a space ", "ends with a space\u2420")]
    [InlineData("tab\t", "tab\u2409")]
    public void ShowsWhatWindowsAllows(string name, string shown)
    {
        Assert.Equal(shown, WindowsNames.ToShown(name));
    }
}
