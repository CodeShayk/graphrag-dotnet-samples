using System.Globalization;

namespace Contoso.Atlas.Labs;

/// <summary>
/// A deliberately small command-line parser for the chapter labs: one subcommand followed by
/// <c>--name value</c> options. An option may repeat (<c>--k 5 --k 20</c>); <c>--help</c> prints usage.
/// Options named in <c>flags</c> take no value (<c>parse --report</c>).
/// </summary>
public sealed class LabArgs
{
    private readonly Dictionary<string, List<string>> _options = new(StringComparer.Ordinal);

    private LabArgs(string? command) => Command = command;

    public string? Command { get; }

    public bool HelpRequested { get; private set; }

    /// <summary>Plain arguments after the command, for commands named in <c>positional</c> (<c>diff a.json b.json</c>).</summary>
    public IReadOnlyList<string> Positionals => _positionals;

    private readonly List<string> _positionals = [];

    public static LabArgs Parse(string[] args, IReadOnlyDictionary<string, IReadOnlySet<string>> commands,
        IReadOnlySet<string>? flags = null, IReadOnlySet<string>? positional = null)
    {
        if (args.Length == 0 || args[0] is "--help" or "-h" or "help")
            return new LabArgs(null) { HelpRequested = true };

        var command = args[0];
        if (!commands.TryGetValue(command, out var allowed))
            throw new LabUsageException($"Unknown command '{command}'.");

        var parsed = new LabArgs(command);
        for (var i = 1; i < args.Length; i++)
        {
            var arg = args[i];
            if (arg is "--help" or "-h") { parsed.HelpRequested = true; continue; }
            if (!arg.StartsWith("--", StringComparison.Ordinal))
            {
                if (positional?.Contains(command) != true)
                    throw new LabUsageException($"Unexpected argument '{arg}'.");
                parsed._positionals.Add(arg);
                continue;
            }

            var name = arg[2..];
            if (!allowed.Contains(name))
                throw new LabUsageException($"Command '{command}' has no option '--{name}'.");
            if (flags?.Contains(name) == true)
            {
                if (!parsed._options.ContainsKey(name)) parsed._options[name] = ["true"];
                continue;
            }
            if (i + 1 >= args.Length || args[i + 1].StartsWith("--", StringComparison.Ordinal))
                throw new LabUsageException($"Option '--{name}' needs a value.");

            if (!parsed._options.TryGetValue(name, out var values))
                parsed._options[name] = values = [];
            values.Add(args[++i]);
        }
        return parsed;
    }

    public IReadOnlyList<string> All(string name) =>
        _options.TryGetValue(name, out var values) ? values : [];

    public string? Single(string name) =>
        All(name) switch
        {
            [] => null,
            [var one] => one,
            _ => throw new LabUsageException($"Option '--{name}' may be given only once."),
        };

    /// <summary>True when a value-less flag such as <c>--report</c> was given.</summary>
    public bool Flag(string name) => _options.ContainsKey(name);

    public string Required(string name) =>
        Single(name) ?? throw new LabUsageException($"Option '--{name}' is required.");

    public int RequiredInt(string name) => ToInt(name, Required(name));

    public int IntOrDefault(string name, int fallback) => Single(name) is { } value ? ToInt(name, value) : fallback;

    /// <summary>A whole number that may be zero, such as <c>--gleanings 0</c>.</summary>
    public int CountOrDefault(string name, int fallback) =>
        Single(name) is not { } value ? fallback
        : int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var number) && number >= 0 ? number
        : throw new LabUsageException($"Option '--{name}' needs a whole number of 0 or more, not '{value}'.");

    public IReadOnlyList<int> Ints(string name) => [.. All(name).Select(v => ToInt(name, v))];

    private static int ToInt(string name, string value) =>
        int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var number) && number > 0
            ? number
            : throw new LabUsageException($"Option '--{name}' needs a positive whole number, not '{value}'.");
}

public sealed class LabUsageException(string message) : Exception(message);
