using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using AALC.Runtime.Automation;
using Xunit;

namespace AALC.Core.Tests;

public sealed class GuidanceContractTests
{
    private static string RepositoryRoot([CallerFilePath] string sourceFile = "") => Path.GetFullPath(
        Path.Combine(Path.GetDirectoryName(sourceFile)!, "..", ".."));

    [Fact]
    public void CoreProjectHasNoExternalDependencies()
    {
        var project = XDocument.Load(Path.Combine(RepositoryRoot(), "src", "AALC.Core", "AALC.Core.csproj"));
        Assert.Empty(project.Descendants("ProjectReference"));
        Assert.Empty(project.Descendants("PackageReference"));
    }

    [Fact]
    public void CoreSourceDoesNotReferenceEffectLayers()
    {
        string[] forbidden =
        [
            "using Avalonia", "using OpenCvSharp", "using Microsoft.ML.OnnxRuntime",
            "using System.Windows", "using AALC.Platform", "using AALC.Vision", "using AALC.Desktop"
        ];
        var violations = Directory.EnumerateFiles(Path.Combine(RepositoryRoot(), "src", "AALC.Core"), "*.cs",
                SearchOption.AllDirectories)
            .SelectMany(path => File.ReadLines(path).Select((line, index) => (path, line, index: index + 1)))
            .Where(item => forbidden.Any(prefix => item.line.StartsWith(prefix, StringComparison.Ordinal)))
            .Select(item => $"{Path.GetRelativePath(RepositoryRoot(), item.path)}:{item.index}: {item.line.Trim()}")
            .ToArray();
        Assert.Empty(violations);
    }

    [Fact]
    public void AutomationContractsRequireCancellationOnEveryAsyncOperation()
    {
        Type[] contracts = [typeof(IGameSession), typeof(IGameVision), typeof(IGameInput), typeof(IGameRestarter)];
        var violations = new List<string>();
        foreach (var contract in contracts)
        foreach (var method in contract.GetMethods(BindingFlags.Public | BindingFlags.Instance))
        {
            var returnsAwaitable = method.ReturnType == typeof(Task)
                || method.ReturnType == typeof(ValueTask)
                || method.ReturnType.IsGenericType
                    && (method.ReturnType.GetGenericTypeDefinition() == typeof(Task<>)
                        || method.ReturnType.GetGenericTypeDefinition() == typeof(ValueTask<>));
            if (!returnsAwaitable) continue;
            var parameters = method.GetParameters();
            if (!parameters.Any(parameter => parameter.ParameterType == typeof(CancellationToken)))
                violations.Add($"{contract.Name}.{method.Name}");
        }
        Assert.Empty(violations);
    }

    [Fact]
    public void DesktopStartupDoesNotConstructHeavyAutomationServices()
    {
        var path = Path.Combine(RepositoryRoot(), "src", "AALC.Desktop", "App.axaml.cs");
        var source = File.ReadAllText(path);
        string[] forbidden = ["new GameSession(", "new MirrorMapReader(", "new PageTextReader(", "new GameWindow("];
        foreach (var fragment in forbidden)
            Assert.DoesNotContain(fragment, source, StringComparison.Ordinal);
    }

    [Fact]
    public void DesktopRejectsOverlappingRuns()
    {
        var path = Path.Combine(RepositoryRoot(), "src", "AALC.Desktop", "MainViewModel.cs");
        var source = File.ReadAllText(path);
        Assert.Contains("if (IsRunning) throw new InvalidOperationException", source, StringComparison.Ordinal);
        Assert.Contains("CanConfigure => !IsRunning", source, StringComparison.Ordinal);
    }

    [Fact]
    public void DesktopStopAndShutdownUseExistingCancellationContracts()
    {
        var root = RepositoryRoot();
        var window = File.ReadAllText(Path.Combine(root, "src", "AALC.Desktop", "MainWindow.axaml"));
        var code = File.ReadAllText(Path.Combine(root, "src", "AALC.Desktop", "MainWindow.axaml.cs"));
        Assert.Contains("Gesture=\"Escape\"", window, StringComparison.Ordinal);
        Assert.Contains("StopCommand", window, StringComparison.Ordinal);
        Assert.Contains("ShutdownCloneAsync", code, StringComparison.Ordinal);
        Assert.Contains("TimeSpan.FromSeconds(5)", code, StringComparison.Ordinal);
    }

    [Fact]
    public void DesktopPagesUseTokensAndAvoidForbiddenButtonClasses()
    {
        var root = Path.Combine(RepositoryRoot(), "src", "AALC.Desktop");
        var files = Directory.EnumerateFiles(root, "*.axaml", SearchOption.AllDirectories)
            .Where(path => !path.EndsWith(Path.Combine("Styles", "Tokens.axaml"), StringComparison.OrdinalIgnoreCase)
                && !path.EndsWith(Path.Combine("Styles", "Logos.axaml"), StringComparison.OrdinalIgnoreCase));
        var violations = new List<string>();
        foreach (var path in files)
        {
            var source = Regex.Replace(File.ReadAllText(path), "<!--.*?-->", string.Empty,
                RegexOptions.Singleline);
            if (Regex.IsMatch(source, "Color\\s*=\\s*\"#[0-9A-Fa-f]{6,8}\"", RegexOptions.IgnoreCase))
                violations.Add($"{Path.GetRelativePath(RepositoryRoot(), path)}: hard-coded color");
            if (Regex.IsMatch(source, "Classes\\s*=\\s*\"[^\"]*\\b(Flat|Basic)\\b", RegexOptions.IgnoreCase))
                violations.Add($"{Path.GetRelativePath(RepositoryRoot(), path)}: forbidden button class");
        }
        Assert.Empty(violations);
    }
}
