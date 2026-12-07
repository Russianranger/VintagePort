// Compare the real 1.22.7 API with and without the private cache. The bulk
// workload reproduces the handbook's three match counts per synthetic page.
// It does not include the time to compose or render an actual dialog.
using System;
using System.Diagnostics;
using System.IO;
using System.Text.RegularExpressions;
using Vintagestory.API.Client;

internal static class Program
{
    private sealed class CustomRegex : Regex
    {
        public CustomRegex() : base("copper") { }
        public override string ToString() => "()";
    }

    private static int checks;

    private static void Check(string text, Regex regex)
    {
        static (int Count, Type Error, string Param) Try(Func<int> operation)
        {
            try { return (operation(), null, null); }
            catch (Exception e) { return (-1, e.GetType(), (e as ArgumentException)?.ParamName); }
        }
        if (Try(() => regex.Matches(text).Count) != Try(() => GuiDialog.CountMatches(text, regex)))
            throw new InvalidDataException($"Search mismatch at case {checks}");
        checks++;
    }

    public static void Main(string[] args)
    {
        bool optimized = args[0] == "optimized";
        string api = Path.GetFileName(typeof(GuiDialog).Assembly.Location);
        if (api != (optimized ? "VintagePort.VintagestoryAPI.dll" : "VintagestoryAPI.dll"))
            throw new InvalidDataException("Expected a different API binding: " + api);

        foreach (string query in new[] { "", " \t ", "copper", "Copper ore", "a.b?", "é", "🍎", "[stone]", "a+b(c)" })
        foreach (bool strict in new[] { false, true })
        {
            var regex = GuiDialog.RegexFromSearchText(query, strict);
            if (query.Length == 0 && regex.ToString() != "()")
                throw new InvalidDataException("Unexpected empty handbook expression.");
            foreach (string text in new[] { "", "copper", "COPPER ore copper", "a.b? [stone] a+b(c)", "é\ne\u0301🍎\ud800", null })
                Check(text, regex);
        }
        Check("copper", null);
        Check(null, null);
        Check("copper ore", new CustomRegex());
        Check("baaa", new Regex("()", RegexOptions.None, TimeSpan.FromSeconds(1)));
        Check("aaa", new Regex("(?=a)"));
        Check("copper COPPER", new Regex("copper", RegexOptions.RightToLeft | RegexOptions.IgnoreCase));
        Check("🍎\r\n", new Regex("()", RegexOptions.RightToLeft));
        Check("copper copper", new Regex("(\\w+) \\1"));

        const int pages = 4096;
        var broad = GuiDialog.RegexFromSearchText("");
        var exact = GuiDialog.RegexFromSearchText("", true);
        string title = "Native copper and ore";
        string description = new string('x', 144);
        long start = Stopwatch.GetTimestamp();
        long before = GC.GetAllocatedBytesForCurrentThread();
        int total = 0;
        for (int i = 0; i < pages; ++i)
        {
            total += GuiDialog.CountMatches(title, broad);
            total += GuiDialog.CountMatches(title, exact);
            total += GuiDialog.CountMatches(description, broad);
        }
        long bytes = GC.GetAllocatedBytesForCurrentThread() - before;
        var elapsed = Stopwatch.GetElapsedTime(start);
        if (total != pages * (2 * title.Length + description.Length + 3))
            throw new InvalidDataException("The empty query lost matches.");
        if (optimized && bytes > 1024 * 1024)
            throw new InvalidDataException("Empty search still allocates per match.");
        Console.WriteLine($"PASS  {args[0]}: {checks} checks, {pages} synthetic pages, {total} matches, {bytes} bytes, {elapsed.TotalMilliseconds:F3} ms");
        Transitions.Check(optimized);
    }
}
