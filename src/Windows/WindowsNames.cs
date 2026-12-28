namespace GitAnnexVirtualDrive.Windows;

/// <summary>Shows names that Windows does not allow. Each forbidden character becomes its full-width twin, as <c>rclone</c> does it.</summary>
public static class WindowsNames
{
    private const string FORBIDDEN = "\"*/:<>?\\|";
    private const int FULL_WIDTH_OFFSET = 0xFEE0;
    private const int CONTROL_PICTURES = 0x2400;
    private const char FULL_WIDTH_DOT = '\uFF0E';
    private const char VISIBLE_SPACE = '\u2420';

    public static string ToShown(string name)
    {
        var isPlain = name.All(static character => character >= ' ' && !FORBIDDEN.Contains(character));
        if (isPlain && name[^1] is not ('.' or ' '))
        {
            return name;
        }

        var characters = name.ToCharArray();
        for (var index = 0; index < characters.Length; index++)
        {
            var character = characters[index];
            if (character < ' ')
            {
                characters[index] = (char) (character + CONTROL_PICTURES);
            }
            else if (FORBIDDEN.Contains(character))
            {
                characters[index] = (char) (character + FULL_WIDTH_OFFSET);
            }
        }

        characters[^1] = characters[^1] switch
        {
            '.' => FULL_WIDTH_DOT,
            ' ' => VISIBLE_SPACE,
            var last => last
        };
        return new string(characters);
    }
}
