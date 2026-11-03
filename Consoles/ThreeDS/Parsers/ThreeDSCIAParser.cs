using System.Globalization;
using DotNet3dsToolkit;
using RomManagerShared.Base;
using RomManagerShared.Interfaces;
using RomManagerShared.Utils;
namespace RomManagerShared.ThreeDS.Parsers;

/// <summary>
/// CIA: title ID, version and SMDH through the vendored reader (over a read-only stream). Encrypted CIAs it cannot
/// open still get their title ID and version from the plain header + TMD; names then come from the title DB.
/// </summary>
public class ThreeDSCIAParser : IRomParser<ThreeDSConsole>
{
    public List<string> Extensions { get; set; } = ["cia"];

    public async Task<List<Rom>> ProcessFile(string path)
    {
        try
        {
            using ThreeDsRom rom = await ThreeDSUtils.OpenReadOnly(path);
            var titleid = rom.GetTitleID().ToString("X16", CultureInfo.InvariantCulture);
            Rom game = ThreeDSUtils.GetRomType(titleid);
            game.ProductCode = rom.GetProductCode();
            // Updates/DLC have no SMDH; titles come from title DB providers.
            ApplySmdh(game, rom, titleid);
            game.Path = path;
            game.TitleID = titleid;
            game.Version = rom.GetTitleVersion().ToString(CultureInfo.InvariantCulture);
            game.MinimumFirmware = rom.GetSystemVersion().ToString(CultureInfo.InvariantCulture);
            return [game];
        }
        catch (Exception ex)
        {
            AppLog.Info($"[3DS] {Path.GetFileName(path)}: full CIA read failed ({ex.Message}); reading the plain header");
        }

        ThreeDSCiaHeader? header;
        using (var stream = FileUtils.OpenRead(path))
            header = ThreeDSCiaHeader.TryRead(stream);
        if (header is null)
        {
            AppLog.Warn($"error reading 3DS file {path}: not a CIA");
            return [];
        }
        var fallback = ThreeDSUtils.GetRomType(header.TitleId);
        fallback.TitleID = header.TitleId;
        fallback.Version = header.Version.ToString(CultureInfo.InvariantCulture);
        fallback.Path = path;
        return [fallback];
    }

    /// <summary>Title, description, publisher, region and icon from the SMDH, when the ExeFS has one.</summary>
    internal static void ApplySmdh(Rom game, ThreeDsRom rom, string titleid)
    {
        if (rom.GetShortDescription() is { } shortDesc)
            game.AddDescription(shortDesc);
        if (rom.GetLongDescription() is { } longDesc)
            game.AddTitleName(longDesc.Replace("\n", " "));
        game.Publisher = rom.GetPublisher();
        game.AddRegion(rom.GetRegion());
        game.Icon = IconCache.Save("3DS", titleid, rom.GetIconPng());
    }
}
