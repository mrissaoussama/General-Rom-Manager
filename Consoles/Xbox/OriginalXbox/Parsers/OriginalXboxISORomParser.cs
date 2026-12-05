using RomManagerShared.Base;
using RomManagerShared.Interfaces;
using RomManagerShared.OriginalXbox.Configuration;
using RomManagerShared.Utils;
using RomManagerShared.Utils.ISO2GOD;
using RomManagerShared.Xbox360.Configuration;
using System.ComponentModel;
namespace RomManagerShared.OriginalXbox.Parsers;

public class OriginalXboxISORomParser : IRomParser<OriginalXboxConsole>, IContentSniffer
{
    /// <summary>An Xbox game image (extracted, or a full XGD1 dump): not any .iso.</summary>
    public bool CanParse(string path, ReadOnlySpan<byte> header) =>
        FileMagic.XboxDiscKind(path) is FileMagic.XboxDisc.Extracted or FileMagic.XboxDisc.Xgd1;

    public OriginalXboxISORomParser()
    {
        Extensions = ["iso"];
    }
    public List<string> Extensions { get; set; }
    public Task<List<Rom>> ProcessFile(string path)
    {
        List<Rom> list = [];
        IsoDetailsResults? results = null;
        try
        {
            IsoDetailsArgs args = new(path, FileUtils.GetTempDirectory(), Xbox360Configuration.GetXexToolPath());
            DoWorkEventArgs workargs = new(args);
            using IsoDetails isoDetails = new();
            results = isoDetails.IsoDetails_DoWork(workargs);
            if (results is null || results.ConsolePlatform != IsoDetailsPlatform.Xbox)
                return Task.FromResult(list);
            OriginalXboxGame OriginalXboxrom = new();
            OriginalXboxrom.AddTitleName(results.Name.RemoveTrailingNullTerminators());
            OriginalXboxrom.TitleID = results.TitleID;
            if (results.RawThumbnail != null)
            {
                OriginalXboxrom.AddImage(SaveImageToPath(results.RawThumbnail, results.TitleID));
            }
            OriginalXboxrom.Size = FileUtils.GetFileSize(path);
            OriginalXboxrom.Path = path;
            list.Add(OriginalXboxrom);
        }
        catch (Exception ex)
        {
            AppLog.Warn(ex.Message);
        }
        return Task.FromResult(list);

    }
    public static string SaveImageToPath(byte[] png, string titleid)
    {
        var xbox360cache = OriginalXboxConfiguration.GetThumbnailCachePath();
        var titleidfolder = Path.Combine(xbox360cache, titleid);
        Directory.CreateDirectory(titleidfolder);
        var imagefilepath = Path.Combine(titleidfolder, "Thumbnail.png");
        File.WriteAllBytes(imagefilepath, png);
        return imagefilepath;
    }
}

