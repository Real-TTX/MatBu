using System.Text;
using System.Xml;
using System.Xml.Linq;
using MatBu.Services;
using Microsoft.AspNetCore.DataProtection.Repositories;

namespace MatBu.Data;

/// <summary>
/// The encryption keys in data/keys, in the files ASP.NET Core would write there itself. It does not put them on the disk before it uses them, and a single one it
/// cannot read ends every request. Here a key is on the disk first, and an unreadable file steps aside so that the other keys go on working.
/// </summary>
internal sealed class EncryptionKeys(string folder, ILogger? logger) : IXmlRepository
{
    public IReadOnlyCollection<XElement> GetAllElements()
    {
        if (!Directory.Exists(folder)) return [];
        var elements = new List<XElement>();
        foreach (var path in Directory.GetFiles(folder, "*.xml"))
        {
            try { elements.Add(XElement.Load(path)); }
            catch (FileNotFoundException) { }
            catch (XmlException exception)
            {
                // Never deleted: perhaps somebody still has the content.
                var aside = DurableFile.SetAside(path);
                logger?.LogError(exception, "The encryption key {File} is unreadable and is now called {Aside}. Passwords that were encrypted with it have to be entered again", path, aside ?? path);
            }
        }
        return elements;
    }

    public void StoreElement(XElement element, string friendlyName) =>
        DurableFile.Write(Path.Combine(folder, friendlyName + ".xml"), Encoding.UTF8.GetBytes(element.ToString()), onlyOwner: true);
}
