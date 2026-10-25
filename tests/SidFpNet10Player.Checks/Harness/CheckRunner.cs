using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;

namespace SidFpNet10Player.Checks.Harness;

/// <summary>What a section or a check needs from the machine it runs on.</summary>
[Flags]
internal enum Needs
{
    None = 0,
    /// <summary>A native player can be created. Fine on a CI runner: miniaudio falls back to its null device.</summary>
    Player = 1,
    /// <summary>The real HVSC collection, for checks against its actual databases.</summary>
    Hvsc = 2,
    /// <summary>
    /// A real audio device and a machine quiet enough for wall-clock timing:
    /// underrun counts and clock drift mean nothing on a shared CI runner.
    /// </summary>
    RealtimeAudio = 4,
}

/// <summary>Thrown from inside a check to report it as skipped rather than passed or failed.</summary>
internal sealed class SkipCheckException(string reason) : Exception(reason);

/// <summary>Runs checks, prints one line per check with its time, and counts the outcomes.</summary>
internal sealed class CheckRunner(TestEnv env, string? onlySection)
{
    private int _passed;
    private int _failed;
    private int _skipped;
    private readonly List<string> _skippedSections = new();
    private bool _matchedAnySection;
    private bool _sectionActive = true;

    public int Failed => _failed;

    /// <summary>
    /// Starts a section. Returns false, after saying why, when the section is
    /// filtered out or the machine lacks what it needs; the caller then returns.
    /// </summary>
    public bool Section(string title, Needs needs = Needs.None)
    {
        _sectionActive = onlySection is null || title.Contains(onlySection, StringComparison.OrdinalIgnoreCase);
        if (!_sectionActive)
            return false;
        _matchedAnySection = true;

        Console.WriteLine();
        Console.ForegroundColor = ConsoleColor.Cyan;
        Console.WriteLine(title);
        Console.ResetColor();

        if (env.Missing(needs) is string reason)
        {
            // Counted as a section, not as one skipped check: it may hold several,
            // and "3 skipped" for a section of three plus two checks hid that five
            // checks had not run.
            Write("SKIP", ConsoleColor.DarkYellow, $"whole section: {reason}", null);
            _skippedSections.Add(title);
            return false;
        }

        return true;
    }

    /// <summary>Ends the current check as skipped, for data the machine does not have.</summary>
    [DoesNotReturn]
    public static void Skip(string reason) => throw new SkipCheckException(reason);

    public void Check(string name, Func<bool> body, string? expectation = null, Needs needs = Needs.None)
    {
        if (!_sectionActive)
            return;

        if (env.Missing(needs) is string missing)
        {
            Write("SKIP", ConsoleColor.DarkYellow, name, null);
            Console.WriteLine("          " + missing);
            _skipped++;
            return;
        }

        bool ok;
        string? detail = null;
        var clock = Stopwatch.StartNew();
        try
        {
            ok = body();
        }
        catch (SkipCheckException skip)
        {
            Write("SKIP", ConsoleColor.DarkYellow, name, clock.Elapsed);
            Console.WriteLine("          " + skip.Message);
            _skipped++;
            return;
        }
        catch (Exception ex)
        {
            ok = false;
            detail = ex.GetType().Name + ": " + ex.Message;
        }

        if (ok) _passed++; else _failed++;
        Write(ok ? "PASS" : "FAIL", ok ? ConsoleColor.Green : ConsoleColor.Red, name, clock.Elapsed);
        if (!ok && expectation is not null) Console.WriteLine("          expected: " + expectation);
        if (detail is not null) Console.WriteLine("          " + detail);
    }

    /// <summary>Prints the totals and returns the process exit code: 0 when nothing failed.</summary>
    public int Summarize()
    {
        Console.WriteLine();
        if (onlySection is not null && !_matchedAnySection)
        {
            // Running nothing is not a pass.
            Console.ForegroundColor = ConsoleColor.Red;
            Console.WriteLine($"No section title contains \"{onlySection}\"; nothing was run.");
            Console.ResetColor();
            return 1;
        }

        string sections = _skippedSections.Count == 0
            ? string.Empty
            : $", {_skippedSections.Count} section{(_skippedSections.Count == 1 ? "" : "s")} skipped ({string.Join(", ", _skippedSections)})";
        Console.ForegroundColor = _failed == 0 ? ConsoleColor.Green : ConsoleColor.Red;
        Console.WriteLine($"{_passed} passed, {_failed} failed, {_skipped} skipped{sections}");
        Console.ResetColor();
        return _failed == 0 ? 0 : 1;
    }

    private static void Write(string outcome, ConsoleColor colour, string name, TimeSpan? elapsed)
    {
        Console.ForegroundColor = colour;
        Console.Write($"  {outcome}  ");
        Console.ResetColor();
        Console.Write(name);
        if (elapsed is TimeSpan e)
        {
            // Every check is timed: a slow load, engine switch or render shows up
            // here long before anyone profiles it.
            Console.ForegroundColor = ConsoleColor.DarkGray;
            Console.Write(e.TotalMilliseconds < 1000 ? $"  ({e.TotalMilliseconds:0} ms)" : $"  ({e.TotalSeconds:0.0} s)");
            Console.ResetColor();
        }
        Console.WriteLine();
    }
}
