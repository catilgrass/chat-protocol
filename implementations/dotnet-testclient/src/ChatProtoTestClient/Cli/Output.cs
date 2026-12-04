namespace ChatProto.Cli;

/// <summary>Console output helpers with NO_COLOR / redirected-stream awareness.</summary>
public static class Out
{
    public static bool Color { get; } = DetectColor();

    private static bool DetectColor()
    {
        if (Environment.GetEnvironmentVariable("NO_COLOR") is { Length: > 0 }) return false;
        if (Environment.GetEnvironmentVariable("CHATPROTO_COLOR") == "1") return true;
        return !Console.IsOutputRedirected;
    }

    private static void Write(string text, string? ansi)
    {
        if (Color && ansi is not null) Console.Write($"\u001b[{ansi}m{text}\u001b[0m");
        else Console.Write(text);
    }

    private static void WriteLine(string text, string? ansi)
    {
        Write(text, ansi);
        Console.WriteLine();
    }

    public static void Raw(string text) => Console.WriteLine(text);
    public static void Line(string text = "") => Console.WriteLine(text);

    public static void Dim(string text) => WriteLine(text, "2");
    public static void Green(string text) => WriteLine(text, "32");
    public static void Yellow(string text) => WriteLine(text, "33");
    public static void Red(string text) => WriteLine(text, "31");
    public static void Cyan(string text) => WriteLine(text, "36");
    public static void Bold(string text) => WriteLine(text, "1");
    public static void BoldInline(string text) => Write(text, "1");

    public static void Section(string title)
    {
        Console.WriteLine();
        WriteLine($"== {title}", "1;36");
    }

    public static void Sub(string title) => WriteLine($"-- {title}", "36");

    public static void Ok(string message) => WriteLine($"  PASS  {message}", "32");
    public static void Fail(string message) => WriteLine($"  FAIL  {message}", "31");
    public static void Skip(string message) => WriteLine($"  SKIP  {message}", "2");
    public static void Info(string message) => Console.WriteLine($"        {message}");
    public static void Warn(string message) => WriteLine($"  WARN  {message}", "33");

    public static void Kv(string key, string? value)
    {
        Write($"  {key,-22}", "2");
        Console.WriteLine(value ?? "");
    }

    public static string Format(object? value) => value?.ToString() ?? "null";
}

/// <summary>Accumulates pass/fail results for one command and produces a summary / exit code.</summary>
public sealed class Checks
{
    private readonly List<string> _failures = [];
    private int _pass;
    private int _skip;

    public int Passed => _pass;
    public int Failed => _failures.Count;
    public int Skipped => _skip;
    public bool Ok => _failures.Count == 0;
    public IReadOnlyList<string> Failures => _failures;

    public void Pass(string name)
    {
        _pass++;
        Out.Ok(name);
    }

    public void Fail(string name, string detail)
    {
        _failures.Add($"{name}: {detail}");
        Out.Fail($"{name}  ({detail})");
    }

    public void Skip(string name, string reason)
    {
        _skip++;
        Out.Skip($"{name}  ({reason})");
    }

    public void Check(bool condition, string name, string detail)
    {
        if (condition) Pass(name);
        else Fail(name, detail);
    }

    public void Equals(string name, string expected, string actual)
    {
        if (string.Equals(expected, actual, StringComparison.Ordinal)) Pass(name);
        else Fail(name, $"expected {Quote(expected)} got {Quote(actual)}");
    }

    public int Finish(string label)
    {
        Console.WriteLine();
        var summary = $"{label}: {_pass} passed, {Failed} failed, {_skip} skipped";
        if (Ok)
        {
            Out.Green(summary);
            return 0;
        }

        Out.Red(summary);
        foreach (var failure in _failures) Out.Info(failure);
        return 1;
    }

    private static string Quote(string s)
    {
        if (s.Length > 160) s = s[..160] + "…";
        return "\"" + s.Replace("\\", "\\\\").Replace("\"", "\\\"").Replace("\n", "\\n") + "\"";
    }
}
