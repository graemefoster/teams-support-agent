using System.Text;

namespace TeamsSupport.ScreenSpecialist;

/// <summary>
/// Loads application skill markdown files and appends them to the agent instructions.
/// </summary>
public static class SkillCatalog
{
    /// <summary>
    /// Returns the base instructions followed by a "Loaded Application Skills" section containing
    /// every non-empty <c>*.md</c> file in the skills directory, in case-insensitive name order.
    /// Returns the base instructions unchanged when the directory is missing or has no skills.
    /// </summary>
    /// <param name="baseInstructions">The agent's core instructions.</param>
    /// <param name="skillsDirectory">Skills directory; defaults to <c>skills</c> beside the app.</param>
    public static string BuildInstructions(string baseInstructions, string? skillsDirectory = null)
    {
        var files = FindSkillFiles(skillsDirectory ?? Path.Combine(AppContext.BaseDirectory, "skills"));
        if (files.Length == 0)
        {
            return baseInstructions;
        }

        var sb = new StringBuilder(baseInstructions.TrimEnd());
        sb.AppendLine();
        sb.AppendLine();
        sb.AppendLine("## Loaded Application Skills");
        AppendSkills(sb, files);
        return sb.ToString();
    }

    private static string[] FindSkillFiles(string directory) =>
        Directory.Exists(directory)
            ? Directory.GetFiles(directory, "*.md")
                .OrderBy(path => path, StringComparer.OrdinalIgnoreCase)
                .ToArray()
            : [];

    /// <summary>
    /// Appends each non-empty skill file's trimmed content, preceded by a blank line.
    /// </summary>
    private static void AppendSkills(StringBuilder sb, IEnumerable<string> files)
    {
        foreach (var file in files)
        {
            var content = File.ReadAllText(file).Trim();
            if (content.Length == 0)
            {
                continue;
            }
            sb.AppendLine();
            sb.AppendLine(content);
        }
    }
}
