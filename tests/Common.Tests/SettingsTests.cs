using System.Text.Json;

namespace GitAnnexVirtualDrive.Tests;

public sealed class SettingsTests
{
    private const string SMALLEST = """
        {
          // A comment is allowed.
          "mountPoint": "X:",
          "stateFolder": "state",
          "repository": {},
          "content": { "remoteObjects": "remote" },
        }
        """;

    [Fact]
    public void FillsInTheDefaults()
    {
        var settings = Settings.Parse(SMALLEST);
        Assert.Equal(10, settings.PollSeconds);
        Assert.Equal(["--lackingcopies=1"], settings.Outbox.LackingCopies);
        Assert.Empty(settings.Content.LocalObjects);
    }

    [Theory]
    [InlineData("\"mountPoint\"", "\"mountpiont\"")]
    [InlineData("\"stateFolder\": \"state\"", "\"stateFolder\": \"state\", \"pollSeconds\": 0")]
    public void RefusesAMistake(string text, string mistake)
    {
        Assert.Throws<JsonException>(() => Settings.Parse(SMALLEST.Replace(text, mistake)));
    }
}
