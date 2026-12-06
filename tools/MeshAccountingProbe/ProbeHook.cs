// Optional desktop runtime hook for observing assembly order and inducing a conflict.
using System;
using System.IO;
using System.Linq;
using System.Reflection;

public static class StartupHook
{
    public static void Initialize()
    {
        AppDomain.CurrentDomain.AssemblyLoad += (_, args) =>
        {
            if (args.LoadedAssembly.GetName().Name == "TouchController")
                AppContext.SetData("Probe.ApiBeforeController", AppDomain.CurrentDomain.GetAssemblies()
                    .Any(a => a.GetName().Name == "VintagestoryAPI"));
        };
        if (Environment.GetEnvironmentVariable("PROBE_PRELOAD_STOCK") == "1")
            Assembly.LoadFrom(Path.Combine(AppContext.BaseDirectory, "VintagestoryAPI.dll"));
    }
}
