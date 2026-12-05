namespace RomManagerShared.Interfaces;

/// <summary>
/// Base type for console marker classes. Each console module declares one (e.g. <c>SwitchConsole</c>) with a
/// <see cref="ConsoleInfoAttribute"/>; its class name is the console's id in settings and the library.
/// </summary>
public class GamingConsole
{
    public string Name { get; set; } = "";
    public string Icon { get; set; } = "";
}

/// <summary>How a console is shown: full name, manufacturer (badge colour) and short badge text.</summary>
[AttributeUsage(AttributeTargets.Class, Inherited = false)]
public sealed class ConsoleInfoAttribute(string displayName, string manufacturer, string badge) : Attribute
{
    public string DisplayName { get; } = displayName;
    public string Manufacturer { get; } = manufacturer;
    public string Badge { get; } = badge;
}

/// <summary>
/// The 4-letter prefixes of the console's title IDs (<c>CUSA</c> in <c>CUSA00190</c>). A title ID in a file or folder
/// name decides the console when the file's header cannot (an unreadable package, a game folder), see
/// <c>ConsoleDetector.FromName</c>. Only prefixes that no other console uses.
/// </summary>
[AttributeUsage(AttributeTargets.Class, Inherited = false)]
public sealed class TitleIdPrefixesAttribute(params string[] prefixes) : Attribute
{
    public IReadOnlyList<string> Prefixes { get; } = prefixes;
}
