using System.Text;

namespace TeamsSupport.ScreenSpecialist;

public static class SkillCatalog
{
    public static string BuildInstructions(string baseInstructions, string? skillsDirectory = null)
    {
        var directory = skillsDirectory ?? Path.Combine(AppContext.BaseDirectory, "skills");
        if (!Directory.Exists(directory))
        {
            return baseInstructions;
        }

        var files = Directory.GetFiles(directory, "*.md")
            .OrderBy(path => path, StringComparer.OrdinalIgnoreCase)
            .ToArray();
        if (files.Length == 0)
        {
            return baseInstructions;
        }

        var sb = new StringBuilder(baseInstructions.TrimEnd());
        sb.AppendLine();
        sb.AppendLine();
        sb.AppendLine("## Loaded Application Skills");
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
        return sb.ToString();
    }
}
