using System.Text.RegularExpressions;

namespace OneArr.Infrastructure.Files;

/// <summary>
/// Sample clips shipped with a release ("sample-episode.mkv", or a "Sample" folder). They are never imported or matched:
/// they would otherwise compete with the real file for the same episode destination.
/// </summary>
public static partial class SampleFiles
{
    public static bool IsSample(string path)
    {
        // Separator-agnostic: relative paths may carry Windows separators on any OS.
        var parts = path.Split(['/', '\\'], StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0) return false;
        var name = Path.GetFileNameWithoutExtension(parts[^1]);
        if (SampleToken().IsMatch(name)) return true;
        return parts[..^1].Any(part =>
            part.Equals("sample", StringComparison.OrdinalIgnoreCase) || part.Equals("samples", StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>"sample" set off by a separator or the ends of the name, so a title such as "The Sample Show" is not a sample.</summary>
    [GeneratedRegex(@"(?i)(^|[-._\[(])sample($|[-._\])])")]
    private static partial Regex SampleToken();
}
