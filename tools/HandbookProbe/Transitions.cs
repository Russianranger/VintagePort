// Exercise the actual patched GuiManager callbacks and the real survival and
// command handbook types, without constructing a window, world or GL context.
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;
using VintagePort;
using Vintagestory.API.Client;

internal static class Transitions
{
    public static void Check(bool optimized)
    {
        var renderer = Assembly.Load("VintagestoryLib");
        Assembly.LoadFrom("Mods/VSEssentials.dll");
        var mod = Assembly.LoadFrom("Mods/VSSurvivalMod.dll");
        object Bare(Assembly assembly, string type) =>
            RuntimeHelpers.GetUninitializedObject(assembly.GetType(type, throwOnError: true));
        var book = (GuiDialog)Bare(mod, "Vintagestory.GameContent.GuiDialogSurvivalHandbook");
        var commands = (GuiDialog)Bare(mod, "Vintagestory.GameContent.GuiDialogCommandHandbook");
        Filtering.Check(book, optimized);
        var main = Bare(renderer, "Vintagestory.Client.NoObf.ClientMain");
        var manager = Bare(renderer, "Vintagestory.Client.NoObf.GuiManager");
        const BindingFlags flags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
        var opened = new List<GuiDialog>();
        main.GetType().GetField("OpenedGuis", flags).SetValue(main, opened);
        main.GetType().GetField("LoadedGuis", flags).SetValue(main, new List<GuiDialog> { book, commands });
        manager.GetType().BaseType.GetField("game", flags).SetValue(manager, main);
        Action<GuiDialog> Handler(string name) =>
            manager.GetType().GetMethod(name, flags).CreateDelegate<Action<GuiDialog>>(manager);
        var open = Handler("OnGuiOpened");
        var close = Handler("OnGuiClosed");

        static void Frame()
        {
            FramePhases.EnterFrame();
            FramePhases.EnterClient(true);
            FramePhases.BeforeSwap();
            FramePhases.AfterSwap();
        }
        var output = Console.Out;
        using var log = new StringWriter();
        try
        {
            Console.SetOut(log);
            FramePhases.AfterSwap();
            open(commands);
            Frame();
            close(commands);
            Frame();
            open(book);
            if (!opened.Contains(book)) throw new InvalidDataException("Open callback did not register the handbook.");
            Thread.Sleep(110);  // Simulate slow dispatch in the opening frame.
            Frame();
            Frame();
            GC.KeepAlive(new byte[4096]);
            Thread.Sleep(110);  // A separate slow frame while browsing.
            Frame();
            close(book);
            if (opened.Count != 0) throw new InvalidDataException("Close callback left a dialog registered.");
            Frame();
            open(book);
            close(book);
            Frame();
            open(book);
            Frame();
            close(book);
            Frame();
        }
        finally { Console.SetOut(output); }

        var records = log.ToString().Split('\n').Where(l => l.StartsWith("VintagePort handbook ")).ToArray();
        long Get(int row, string key) => long.Parse(records[row].Split(' ').Single(s => s.StartsWith(key + "=")).Split('=')[1]);
        if (records.Length != 5 || !records[0].Contains("event=open ") || Get(0, "frameUs") < 100000 ||
            !records[1].Contains("event=close ") || Get(1, "readFrames") != 2 || Get(1, "readMaxUs") < 100000 ||
            Get(1, "readOver25") < 1 || Get(1, "readOver100") < 1 || Get(1, "throughCloseAllocatedBytes") < 4096 ||
            Get(1, "readMaxEndMs") <= Get(0, "uptimeMs") || Get(1, "readMaxEndMs") > Get(1, "uptimeMs") ||
            !records[2].Contains("event=mixed ") || Get(2, "visible") != 0 || Get(2, "opens") != 1 ||
            Get(2, "closes") != 1 || Get(2, "throughCloseAllocatedBytes") != -1 ||
            Get(3, "visible") != 1 || Get(4, "visible") != 0 || Get(4, "readFrames") != 0 || Get(4, "readMaxUs") != 0)
            throw new InvalidDataException("Unexpected handbook telemetry: " + log);
        Console.WriteLine("PASS  Real game dialog callbacks, unrelated dialog exclusion, slow open and browsing, rapid toggles and reset.");
    }
}
