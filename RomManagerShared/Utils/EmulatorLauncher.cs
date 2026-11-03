using System.Diagnostics;
using System.Text;

namespace RomManagerShared.Utils;

/// <summary>Starts a user-configured emulator for a rom. The emulator is user-supplied (ADR 0002).</summary>
public static class EmulatorLauncher
{
    public const string DefaultArguments = "\"{rom}\"";

    /// <summary>
    /// Arguments template tokens: <c>{rom}</c> full path, <c>{dir}</c> its folder, <c>{name}</c> file name
    /// without extension. The template is split into arguments first (spaces separate them, double quotes group
    /// them) and the tokens are filled in per argument, so a path with spaces or quotes stays one argument.
    /// </summary>
    public static ProcessStartInfo BuildStartInfo(string emulatorPath, string? argumentsTemplate, string romPath)
    {
        var info = new ProcessStartInfo(emulatorPath)
        {
            UseShellExecute = false,
            WorkingDirectory = Path.GetDirectoryName(emulatorPath) ?? "",
        };
        foreach (var argument in Arguments(argumentsTemplate, romPath))
            info.ArgumentList.Add(argument);
        return info;
    }

    /// <summary>The arguments <see cref="BuildStartInfo"/> passes for <paramref name="romPath"/>.</summary>
    public static IReadOnlyList<string> Arguments(string? argumentsTemplate, string romPath)
    {
        var template = string.IsNullOrWhiteSpace(argumentsTemplate) ? DefaultArguments : argumentsTemplate;
        return [.. SplitArguments(template).Select(a => a
            .Replace("{rom}", romPath, StringComparison.Ordinal)
            .Replace("{dir}", Path.GetDirectoryName(romPath) ?? "", StringComparison.Ordinal)
            .Replace("{name}", Path.GetFileNameWithoutExtension(romPath), StringComparison.Ordinal))];
    }

    /// <summary>Splits a command line: whitespace separates, double quotes group (and are removed), <c>\"</c> is a quote.</summary>
    public static IReadOnlyList<string> SplitArguments(string commandLine)
    {
        var result = new List<string>();
        var current = new StringBuilder();
        bool inQuotes = false, any = false;
        for (int i = 0; i < commandLine.Length; i++)
        {
            var c = commandLine[i];
            if (c == '\\' && i + 1 < commandLine.Length && commandLine[i + 1] == '"')
            {
                current.Append('"');
                any = true;
                i++;
            }
            else if (c == '"')
            {
                inQuotes = !inQuotes;
                any = true;
            }
            else if (char.IsWhiteSpace(c) && !inQuotes)
            {
                if (any) result.Add(current.ToString());
                current.Clear();
                any = false;
            }
            else
            {
                current.Append(c);
                any = true;
            }
        }
        if (any) result.Add(current.ToString());
        return result;
    }

    public static void Launch(string emulatorPath, string? argumentsTemplate, string romPath)
    {
        if (!File.Exists(emulatorPath))
            throw new FileNotFoundException("Emulator not found", emulatorPath);
        using var _ = Process.Start(BuildStartInfo(emulatorPath, argumentsTemplate, romPath));
    }
}
