using System.Text.RegularExpressions;

namespace SiloPlayer.Tests;

public sealed class AdminListMotionSourceTests
{
    /// <summary>The default ListView and GridView styles slide their items in, so each list an Admin page builds in code must replace those transitions.</summary>
    [Fact]
    public void EveryListBuiltByAnAdminPageReplacesTheDefaultItemTransitions()
    {
        var views = Path.Combine(FindRepositoryRoot(), "src", "SiloPlayer", "Views", "Admin");
        var built = new List<string>();
        var missing = new List<string>();
        foreach (var file in Directory.EnumerateFiles(views, "*.cs", SearchOption.AllDirectories))
        {
            var code = File.ReadAllText(file);
            // A named list and what it is built with, up to the end of that statement or initializer line.
            foreach (Match match in Regex.Matches(code, @"(?<name>\w+)\s*=\s*(?:U\.Named\()?new(?:\s+(?:ListView|GridView)\b|(?<=ListView\s+\w+\s*=\s*new)\s*\()"))
            {
                var name = match.Groups["name"].Value;
                var where = Path.GetFileName(file) + ": " + name;
                var end = code.IndexOf(';', match.Index);
                var creation = code[match.Index..end];
                built.Add(where);
                if (!creation.Contains("ItemContainerTransitions", StringComparison.Ordinal) &&
                    !Regex.IsMatch(code, $@"\b{name}\.ItemContainerTransitions\s*="))
                    missing.Add(where);
            }
        }

        Assert.Contains("AdminSignInSettingsPage.cs: list", built);
        Assert.Contains("AdminLiveTvSettingsPage.cs: accounts", built);
        Assert.Contains("AdminTvAccessPicker.cs: _list", built);
        Assert.Contains("AdminHomeSectionsPage.cs: _list", built);
        Assert.Contains("AdminHomeSectionsPage.Editor.cs: copies", built);
        Assert.Empty(missing);
    }

    private static string FindRepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory != null && !File.Exists(Path.Combine(directory.FullName, "SiloPlayer.sln")))
            directory = directory.Parent;
        return directory?.FullName ?? throw new DirectoryNotFoundException("Repository root not found.");
    }
}
