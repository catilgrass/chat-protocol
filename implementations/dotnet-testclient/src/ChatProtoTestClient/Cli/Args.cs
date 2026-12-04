using System.Globalization;
using System.Text;

namespace ChatProto.Cli;

/// <summary>Minimal argument parser: positionals, --options, --flags, and combined short flags.</summary>
public sealed class Args
{
    private readonly List<string> _positional = [];
    private readonly Dictionary<string, string?> _options = new(StringComparer.Ordinal);
    private readonly HashSet<string> _flags = new(StringComparer.Ordinal);

    public IReadOnlyList<string> Positional => _positional;

    public static Args Parse(IEnumerable<string> argv)
    {
        var args = new Args();
        var list = argv.ToList();
        for (var i = 0; i < list.Count; i++)
        {
            var token = list[i];

            if (token == "--")
            {
                args._positional.AddRange(list.Skip(i + 1));
                break;
            }

            if (token.StartsWith("--", StringComparison.Ordinal))
            {
                var eq = token.IndexOf('=');
                if (eq > 2)
                {
                    var name = token[2..eq];
                    args._options[name] = token[(eq + 1)..];
                    args._flags.Add(name);
                }
                else
                {
                    var name = token[2..];
                    // Treat as value-taking when a following token is not itself an option.
                    if (i + 1 < list.Count && !list[i + 1].StartsWith('-'))
                    {
                        args._options[name] = list[i + 1];
                        args._flags.Add(name);
                        i++;
                    }
                    else
                    {
                        args._options[name] = null;
                        args._flags.Add(name);
                    }
                }
                continue;
            }

            if (token.Length > 1 && token[0] == '-' && token[1] != '-')
            {
                foreach (var c in token[1..])
                {
                    var name = c.ToString();
                    args._flags.Add(name);
                    if (i + 1 < list.Count && !list[i + 1].StartsWith('-'))
                    {
                        args._options[name] = list[i + 1];
                        i++;
                    }
                }
                continue;
            }

            args._positional.Add(token);
        }
        return args;
    }

    public bool Has(string name) => _flags.Contains(name);

    public string? Value(string name) => _options.GetValueOrDefault(name);

    public string? Value(string name, string? fallback) => _options.TryGetValue(name, out var v) && v is not null ? v : fallback;

    public int Int(string name, int fallback) =>
        int.TryParse(Value(name), NumberStyles.Integer, CultureInfo.InvariantCulture, out var v) ? v : fallback;

    public long Long(string name, long fallback) =>
        long.TryParse(Value(name), NumberStyles.Integer, CultureInfo.InvariantCulture, out var v) ? v : fallback;

    public string? At(int index) => index < _positional.Count ? _positional[index] : null;

    public string PositionalJoined(int from)
    {
        var sb = new StringBuilder();
        for (var i = from; i < _positional.Count; i++)
        {
            if (sb.Length > 0) sb.Append(' ');
            sb.Append(_positional[i]);
        }
        return sb.ToString();
    }
}
