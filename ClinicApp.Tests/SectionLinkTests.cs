using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using Xunit;

namespace ClinicApp.Tests;

/// <summary>App.razor sets base href="/", so a bare "#section" link opens the home page instead of scrolling.</summary>
public class SectionLinkTests
{
    [Fact]
    public void NoPageUsesABareSectionLink()
    {
        var components = Path.Combine(Path.GetDirectoryName(ThisFile())!, "..", "ClinicApp", "Components");
        var offenders = Directory.EnumerateFiles(components, "*.razor", SearchOption.AllDirectories)
            .Where(file => Regex.IsMatch(File.ReadAllText(file), "<a\\b[^>]*\\bhref=\"#"))
            .Select(Path.GetFileName);

        Assert.Empty(offenders);
    }

    private static string ThisFile([CallerFilePath] string path = "") => path;
}
