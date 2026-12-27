using System.Text;
using System.Text.RegularExpressions;

namespace Agent42.Agents;

/// <summary>
/// What user-app source may contain (ADR 0182). The only file-level directive allowed is
/// <c>#:package Name@exact.version</c>: <c>#:sdk</c>, <c>#:project</c>, <c>#:property</c> and a floating version all
/// change what the build does or pulls in without the reviewer seeing it.
/// </summary>
public static partial class AppSourceValidation
{
    // Every line terminator C# knows: a directive after a U+2028 is a directive to the compiler.
    private static readonly char[] LineBreaks = ['\r', '\n', '\u0085', '\u2028', '\u2029'];

    /// <summary>Why the source is refused, or null when it is acceptable.</summary>
    public static string? Check(string? code)
    {
        if (string.IsNullOrWhiteSpace(code))
        {
            return "The code is empty.";
        }

        if (Encoding.UTF8.GetByteCount(code) > AppLimits.MaxCodeBytes)
        {
            return $"The code is over {AppLimits.MaxCodeBytes / 1024} KB.";
        }

        var refused = code.Split(LineBreaks)
            .Select(line => line.Trim().TrimStart('\uFEFF').TrimStart())
            .FirstOrDefault(line => Directive().IsMatch(line) && !ExactPackage().IsMatch(line));
        return refused is null ? null : $"Only '#:package Name@exact.version' is allowed, not '{refused}'.";
    }

    /// <summary>The packages the source asks for directly, as <c>Name@version</c>.</summary>
    public static IReadOnlyList<string> Packages(string code) =>
        [.. code.Split(LineBreaks)
            .Select(line => ExactPackage().Match(line.Trim().TrimStart('\uFEFF').TrimStart()))
            .Where(match => match.Success)
            .Select(match => match.Groups["package"].Value)];

    [GeneratedRegex(@"^#\s*:")]
    private static partial Regex Directive();

    [GeneratedRegex(@"^#:package[ \t]+(?<package>[A-Za-z0-9_.\-]+@\d+(\.\d+){2,3}(-[0-9A-Za-z.\-]+)?)$")]
    private static partial Regex ExactPackage();
}
