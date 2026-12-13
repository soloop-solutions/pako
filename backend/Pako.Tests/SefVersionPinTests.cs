using System.Text.Json;
using System.Xml.Linq;

namespace Pako.Tests;

public class SefVersionPinTests
{
    [Fact]
    public void AllReferencesUseThePinnedVersion()
    {
        var root = FindRepoRoot();
        using var pin = JsonDocument.Parse(File.ReadAllText(Path.Combine(root, "sef.version.json")));
        var pinned = pin.RootElement.GetProperty("version").GetString();
        Assert.False(string.IsNullOrWhiteSpace(pinned));

        var backend = Path.Combine(root, "backend");
        var files = Directory.EnumerateFiles(backend, "*.csproj", SearchOption.AllDirectories)
            .Concat(new[] { "Directory.Build.props", "Directory.Packages.props" }
                .Select(f => Path.Combine(backend, f))
                .Where(File.Exists))
            .Where(f => !f.Split(Path.DirectorySeparatorChar).Any(p => p is "bin" or "obj"))
            .ToList();

        var properties = files
            .SelectMany(f => XDocument.Load(f).Descendants().Where(e => e.Name.LocalName == "SefVersion"))
            .Select(e => e.Value.Trim())
            .ToList();
        Assert.NotEmpty(properties);
        Assert.All(properties, v => Assert.Equal(pinned, v));

        var sefReferences = 0;
        foreach (var file in files)
        {
            var doc = XDocument.Load(file);
            foreach (var reference in doc.Descendants().Where(e => e.Name.LocalName is "PackageReference" or "PackageVersion"))
            {
                var id = (string?)reference.Attribute("Include") ?? (string?)reference.Attribute("Update") ?? "";
                if (!id.StartsWith("Sef.", StringComparison.OrdinalIgnoreCase))
                    continue;
                sefReferences++;
                var version = (string?)reference.Attribute("Version")
                    ?? reference.Elements().FirstOrDefault(e => e.Name.LocalName == "Version")?.Value;
                var trimmed = version?.Trim() ?? "";
                Assert.True(trimmed.StartsWith('[') && trimmed.EndsWith(']'), $"{Path.GetFileName(file)}: {id} version '{version}' is not an exact [x] range");
                var inner = trimmed.Length > 2 ? trimmed[1..^1] : "";
                var resolved = inner == "$(SefVersion)" ? pinned : inner;
                Assert.True(resolved == pinned, $"{Path.GetFileName(file)}: {id} uses version '{version}', pinned is '{pinned}'");
            }

            foreach (var reference in doc.Descendants().Where(e => e.Name.LocalName == "ProjectReference"))
            {
                var include = ((string?)reference.Attribute("Include") ?? "").Replace('\\', '/');
                Assert.False(include.Contains("sef/", StringComparison.OrdinalIgnoreCase),
                    $"{Path.GetFileName(file)} has a ProjectReference into sef/: {include}");
            }
        }
        Assert.True(sefReferences > 0, "no Sef.* PackageReference found");
    }

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "sef.version.json")))
            dir = dir.Parent;
        return dir?.FullName ?? throw new InvalidOperationException("sef.version.json not found above " + AppContext.BaseDirectory);
    }
}
