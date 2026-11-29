using System.Drawing;
using System.Reflection;

namespace FolderVault;

/// <summary>应用图标：优先取 exe 内嵌图标，退回程序集里的 app.ico。</summary>
internal static class AppIcon
{
    private static Icon? _icon;
    private static bool _loaded;

    public static Icon? Get()
    {
        if (_loaded) return _icon;
        _loaded = true;

        try
        {
            string exe = Environment.ProcessPath ?? Application.ExecutablePath;
            _icon = Icon.ExtractAssociatedIcon(exe);
        }
        catch (Exception) { }

        if (_icon == null)
        {
            try
            {
                var asm = Assembly.GetExecutingAssembly();
                string? name = asm.GetManifestResourceNames()
                    .FirstOrDefault(x => x.EndsWith("app.ico", StringComparison.OrdinalIgnoreCase));
                using Stream? stream = name == null ? null : asm.GetManifestResourceStream(name);
                if (stream != null) _icon = new Icon(stream);
            }
            catch (Exception) { }
        }

        return _icon;
    }
}
