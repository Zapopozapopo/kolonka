namespace Kolonka.AppCore.Services;

/// <summary>Finds the unpacked browser extension: shipped next to Kolonka.exe (zip/installer) or, in a repository checkout, <c>browser-extension\extension</c> in a parent folder.</summary>
public static class ExtensionLocator
{
    public static string? Find(string baseDirectory, Func<string, bool>? hasManifest = null)
    {
        hasManifest ??= d => File.Exists(Path.Combine(d, "manifest.json"));
        var shipped = Path.Combine(baseDirectory, "browser-extension", "extension");
        if (hasManifest(shipped)) return shipped;
        var dir = new DirectoryInfo(baseDirectory);
        for (int i = 0; i < 8 && dir != null; i++, dir = dir.Parent)
        {
            var dev = Path.Combine(dir.FullName, "browser-extension", "extension");
            if (hasManifest(dev)) return dev;
        }
        return null;
    }
}
