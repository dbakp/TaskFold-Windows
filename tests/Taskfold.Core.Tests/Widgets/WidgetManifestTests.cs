using System.Xml.Linq;
using Taskfold.Core;

namespace Taskfold.Core.Tests.Widgets;

/// <summary>The package manifest (packaging/widgets) must list exactly the widgets Core builds cards for, with the same sizes.</summary>
public class WidgetManifestTests
{
    static XDocument Manifest()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "packaging", "widgets", "AppxManifest.xml.in"))) dir = dir.Parent;
        Assert.NotNull(dir);
        return XDocument.Load(Path.Combine(dir!.FullName, "packaging", "widgets", "AppxManifest.xml.in"));
    }

    [Fact]
    public void DefinitionsMatchTheCatalog()
    {
        var definitions = Manifest().Descendants().Where(e => e.Name.LocalName == "Definition").ToList();
        Assert.Equal(WidgetCatalog.All.Select(d => d.Id), definitions.Select(d => (string)d.Attribute("Id")!));
        foreach (var definition in definitions)
        {
            var catalog = WidgetCatalog.FromId((string)definition.Attribute("Id")!)!;
            var sizes = definition.Descendants().Where(e => e.Name.LocalName == "Size").Select(e => (string)e.Attribute("Name")!).ToList();
            Assert.Equal(catalog.Sizes.Select(s => s.ToString().ToLowerInvariant()), sizes);
            Assert.Equal(catalog.Title, (string)definition.Attribute("DisplayName")!);
            Assert.Equal(catalog.Description, (string)definition.Attribute("Description")!);
            Assert.Equal(catalog.NeedsChoice, (bool)definition.Attribute("IsCustomizable")!);
        }
    }

    [Fact]
    public void ProviderClassIdMatchesTheComServerAndTheActivation()
    {
        var text = Manifest().ToString();
        Assert.Equal(2, System.Text.RegularExpressions.Regex.Matches(text, "5A1E9C7B-4D3F-4B8E-9A62-7C1F0D2E8B35").Count);
        Assert.Contains("-RegisterProcessAsComServer", text);
        Assert.Contains("Taskfold.Widgets.exe", text);
    }
}
