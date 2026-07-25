using System;
using System.IO;
using System.Linq;
using System.Reflection;

namespace TCCIMDigitalChamberPlugin.CustomerServiceSync
{
    // Loads embedded dependent assemblies (Newtonsoft.Json) from resources when the CLR fails to resolve them.
    internal static class EmbeddedDependencyLoader
    {
        private static bool _initialized;

        public static void Init()
        {
            if (_initialized) return;
            _initialized = true;

            AppDomain.CurrentDomain.AssemblyResolve += (sender, args) =>
            {
                try
                {
                    var requestedName = new AssemblyName(args.Name).Name;
                    if (!requestedName.StartsWith("Newtonsoft.Json", StringComparison.OrdinalIgnoreCase))
                        return null;

                    var asm = Assembly.GetExecutingAssembly();
                    var resourceName = asm.GetManifestResourceNames()
                        .FirstOrDefault(n => n.EndsWith("Newtonsoft.Json.dll", StringComparison.OrdinalIgnoreCase));
                    if (resourceName == null) return null;

                    using (var stream = asm.GetManifestResourceStream(resourceName))
                    {
                        if (stream == null) return null;
                        byte[] raw = new byte[stream.Length];
                        stream.Read(raw, 0, raw.Length);
                        return Assembly.Load(raw);
                    }
                }
                catch
                {
                    return null;
                }
            };
        }
    }
}
