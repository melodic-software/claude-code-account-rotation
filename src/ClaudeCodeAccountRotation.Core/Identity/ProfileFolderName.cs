namespace ClaudeCodeAccountRotation.Core.Identity;

public static class ProfileFolderName
{
    private static readonly char[] _forbiddenCharacters = ['<', '>', ':', '"', '/', '\\', '|', '?', '*'];

    public static string FromEmail(AccountEmail email)
    {
        char[] characters = email.Value.ToLowerInvariant().ToCharArray();
        for (int index = 0; index < characters.Length; index++)
        {
            if (char.IsControl(characters[index]) || Array.IndexOf(_forbiddenCharacters, characters[index]) >= 0)
            {
                characters[index] = '_';
            }
        }

        string folderName = new string(characters).TrimEnd('.', ' ');
        return folderName.Length == 0 ? "unknown" : folderName;
    }
}
