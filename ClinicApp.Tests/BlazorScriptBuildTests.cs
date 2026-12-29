using System.Runtime.CompilerServices;
using Xunit;

namespace ClinicApp.Tests;

/// <summary>Without this setting the Docker build leaves out blazor.web.js, and booking and the dashboards stop working.</summary>
public class BlazorScriptBuildTests
{
    [Fact]
    public void Project_AlwaysIncludesTheBlazorScript()
    {
        var project = Path.Combine(Path.GetDirectoryName(ThisFile())!, "..", "ClinicApp", "ClinicApp.csproj");
        Assert.Contains("<RequiresAspNetWebAssets>true</RequiresAspNetWebAssets>", File.ReadAllText(project));
    }

    private static string ThisFile([CallerFilePath] string path = "") => path;
}
