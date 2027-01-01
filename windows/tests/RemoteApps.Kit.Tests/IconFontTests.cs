using System.Xml.Linq;
using Xunit;

namespace RemoteApps.Kit.Tests;

public class IconFontTests
{
    /// <summary>Písmo ikon nemá písmena. Nabídka nebo nápověda, která ho po tlačítku zdědí, ukáže místo textu čtverečky.</summary>
    [Fact]
    public void MenusDoNotInheritTheIconFont()
    {
        var found = 0;
        foreach (var file in Directory.GetFiles(Path.GetDirectoryName(Fixture.Path("windows", "src", "RemoteApps.Win", "App.xaml"))!, "*.xaml", SearchOption.AllDirectories))
        {
            foreach (var popup in XDocument.Load(file).Descendants().Where(element => element.Name.LocalName is "ContextMenu" or "ToolTip"))
            {
                found++;
                var font = popup.AncestorsAndSelf().Select(element => (string?)element.Attribute("FontFamily")).FirstOrDefault(value => value is not null);
                Assert.False(font?.Contains("Icons") == true, $"{Path.GetFileName(file)}: {popup.Name.LocalName} dědí písmo ikon.");
            }
        }
        Assert.True(found > 0);
    }
}
