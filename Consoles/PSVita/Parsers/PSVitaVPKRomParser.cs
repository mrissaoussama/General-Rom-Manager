using RomManagerShared.Base;
using RomManagerShared.Interfaces;
using RomManagerShared.PSVita;
using RomManagerShared.Utils;
using System.IO.Compression;

namespace RomManagerShared.PSVita.Parsers;

public class PSVitaVPKRomParser : IRomParser<PSVitaConsole>, IContentSniffer
{
    /// <summary>A Vita VPK is a ZIP file; Valve's Source games use ".vpk" for archives of their own (0x55AA1234).</summary>
    public bool CanParse(string path, ReadOnlySpan<byte> header) => header.Length >= 4 && header[..4].SequenceEqual(new byte[] { 0x50, 0x4B, 0x03, 0x04 });

    public PSVitaVPKRomParser()
    {
        Extensions = ["vpk"];
    }
    public List<string> Extensions { get; set; }
    //string[] gameCategories = { "AC", "GC", "GDC" };
    public Task<List<Rom>> ProcessFile(string path)
    {
        List<Rom> list = [];
        if (Path.GetExtension(path).Equals(".vpk", StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                using ZipArchive zipArchive = ZipFile.OpenRead(path);
                ZipArchiveEntry? sfoEntry = zipArchive.GetEntry(PSVitaUtils.vpkSfoFilePath);

                if (sfoEntry != null)
                {
                    using Stream sfoStream = sfoEntry.Open();

                    using MemoryStream memoryStream = new();
                    sfoStream.CopyTo(memoryStream);
                    var sfodata = memoryStream.ToArray();
                    if (PSVitaUtils.IsPSVitaSFO(sfodata))
                    {
                        Rom? vitarom = PSVitaSFOReader.ParseSFO(memoryStream);
                        if (vitarom is not null)
                        {
                            vitarom.Path = path;
                            list.Add(vitarom);
                        }
                    }
                }
                else
                {
                    AppLog.Warn($"{PSVitaUtils.vpkSfoFilePath} not found in the vpk archive.");
                }
            }
            catch (Exception ex)
            {
                AppLog.Warn(ex.Message);

            }
        }
        return Task.FromResult(list);
    }

    private static Region GetRegion(string region)
    {
        return region switch
        {
            "U" => Region.USA,
            "JT" => Region.Japan,
            "J" => Region.Japan,
            "JE" => Region.Europe,
            _ => Region.Unknown,
        };
    }
}
