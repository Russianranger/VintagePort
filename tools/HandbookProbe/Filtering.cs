// Feed a real 1.22.7 handbook's FilterItems method a deterministic catalog.
// Only the scrollbar's texture redraw requires a display, so suppress that call.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using Vintagestory.API.Client;
using Vintagestory.GameContent;

internal static class Filtering
{
    private sealed class HeadlessScrollbar : GuiElementScrollbar
    {
        private HeadlessScrollbar() : base(null, null, null) { }
        public override void RecomposeHandle() { }
    }

    public static void Check(GuiDialog book, bool optimized)
    {
        const BindingFlags fields = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
        static T Bare<T>() => (T)RuntimeHelpers.GetUninitializedObject(typeof(T));
        const int count = 4096;
        var pages = new List<GuiHandbookPage>(count);
        var shown = new List<IFlatListItem>(count);
        var title = typeof(GuiHandbookTextPage).GetField("titleCached", fields);
        for (int i = 0; i < count; ++i)
        {
            var page = Bare<GuiHandbookTextPage>();
            title.SetValue(page, i % 2 == 0 ? "Native copper" : "Granite");
            page.Text = "A description of the material and the crafting recipes it is used in.";
            pages.Add(page);
        }
        var list = Bare<GuiElementFlatList>();
        typeof(GuiElementFlatList).GetField("Elements", fields).SetValue(list, shown);
        typeof(GuiElementFlatList).GetField("insideBounds", fields).SetValue(list, Bare<ElementBounds>());
        var scroll = Bare<HeadlessScrollbar>();
        scroll.Bounds = Bare<ElementBounds>();
        typeof(GuiElementScrollbar).GetField("onNewScrollbarValue", fields).SetValue(scroll, (Action<float>)(_ => { }));
        var gui = Bare<GuiComposer>();
        typeof(GuiComposer).GetField("interactiveElements", fields).SetValue(gui,
            new Dictionary<string, GuiElement> { ["stacklist"] = list, ["scrollbar"] = scroll });
        var type = typeof(GuiDialogHandbook);
        type.GetField("overviewGui", fields).SetValue(book, gui);
        type.GetField("allHandbookPages", fields).SetValue(book, pages);
        type.GetField("shownHandbookPages", fields).SetValue(book, shown);
        var query = type.GetField("currentSearchText", fields);
        var filter = type.GetMethod("FilterItems", fields).CreateDelegate<Action>(book);

        query.SetValue(book, "copper");
        filter();
        if (shown.Count != count / 2 || !shown.ToHashSet().SetEquals(pages.Where((p, i) => i % 2 == 0)))
            throw new InvalidDataException("Unexpected results searching the real page list.");
        query.SetValue(book, "");
        long start = Stopwatch.GetTimestamp();
        long before = GC.GetAllocatedBytesForCurrentThread();
        filter();
        long bytes = GC.GetAllocatedBytesForCurrentThread() - before;
        var elapsed = Stopwatch.GetElapsedTime(start);
        if (!shown.SequenceEqual(pages) || (optimized && bytes > 1024 * 1024))
            throw new InvalidDataException("Clearing the search changed page order or exceeded the allocation budget.");
        Console.WriteLine($"PASS  FilterItems on {count} real text pages with synthetic data, search and clear, clear cost {bytes} bytes, {elapsed.TotalMilliseconds:F3} ms.");
    }
}
