using System.Globalization;
using RomManagerShared.Base;
using RomManagerShared.Interfaces;
using RomManagerShared.OriginalXbox.Configuration;
using RomManagerShared.Utils;
using RomManagerShared.Utils.ISO2GOD;
namespace RomManagerShared.OriginalXbox.Parsers;

/// <summary>
/// Extracted games: <c>&lt;game&gt;/default.xbe</c>. Other .xbe files (dashboards, tools, extra executables of a game)
/// are not games. Name, title ID and thumbnail from the XBE, version from its certificate.
/// </summary>
public class OriginalXboxXBERomParser : IRomParser<OriginalXboxConsole>
{
    public List<string> Extensions { get; set; } = ["xbe"];

    public Task<List<Rom>> ProcessFile(string path)
    {
        List<Rom> list = [];
        if (!Path.GetFileName(path).Equals("default.xbe", StringComparison.OrdinalIgnoreCase))
        {
            AppLog.Info($"{Path.GetFileName(path)}: only default.xbe is a game");
            return Task.FromResult(list);
        }
        try
        {
            byte[] data;
            using (var stream = FileUtils.OpenRead(path))
            {
                data = new byte[stream.Length];
                stream.ReadExactly(data);
            }
            var results = IsoDetails.readXbeFromBytes(data);
            if (results is null)
                return Task.FromResult(list);
            OriginalXboxGame rom = new();
            rom.AddTitleName(results.Name.RemoveTrailingNullTerminators());
            rom.TitleID = results.TitleID;
            try
            {
                rom.Version = XbeReader.ReadCertificate(data).Version.ToString(CultureInfo.InvariantCulture);
            }
            catch (Exception ex)
            {
                AppLog.Info($"{Path.GetFileName(path)}: certificate version: {ex.Message}");
            }
            rom.IsFolderFormat = true;
            if (results.RawThumbnail != null)
                rom.AddImage(SaveImageToPath(results.RawThumbnail, results.TitleID));
            rom.Size = FileUtils.GetFileSize(path);
            rom.Path = path;
            list.Add(rom);
        }
        catch (Exception ex)
        {
            AppLog.Warn($"{path}: {ex.Message}");
        }
        return Task.FromResult(list);
    }

    public static string SaveImageToPath(byte[] png, string titleid)
    {
        var titleidfolder = Path.Combine(OriginalXboxConfiguration.GetThumbnailCachePath(), titleid);
        Directory.CreateDirectory(titleidfolder);
        var imagefilepath = Path.Combine(titleidfolder, "Thumbnail.png");
        File.WriteAllBytes(imagefilepath, png);
        return imagefilepath;
    }
}
