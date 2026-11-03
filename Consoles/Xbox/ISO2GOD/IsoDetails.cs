// Vendored code: nullable warnings are not fixed here.
#nullable disable warnings
using RomManagerShared.Utils.ISO2GOD.Chilano.Xbox360.Graphics;
using RomManagerShared.Utils.ISO2GOD.Chilano.Xbox360.IO;
using RomManagerShared.Utils.ISO2GOD.Chilano.Xbox360.Iso;
using RomManagerShared.Utils.ISO2GOD.Chilano.Xbox360.Xbe;
using RomManagerShared.Utils.ISO2GOD.Chilano.Xbox360.Xdbf;
using RomManagerShared.Utils.ISO2GOD.Chilano.Xbox360.Xex;
using RomManagerShared.Xbox360.Configuration;
using System.ComponentModel;
using System.Diagnostics;
using System.Text;

namespace RomManagerShared.Utils.ISO2GOD;

/// <summary>Reads an Xbox / Xbox 360 ISO's default.xbe / default.xex. Dispose it: it holds the ISO open.</summary>
internal sealed class IsoDetails : IDisposable
{
    private static readonly TimeSpan XexToolTimeout = TimeSpan.FromMinutes(2);

    private IsoDetailsArgs args;

    private FileStream f;

    private GDF iso;

    public IsoDetails()
    {

    }

    public void Dispose()
    {
        try { iso?.Dispose(); }
        catch (Exception ex) { AppLog.Info($"closing ISO: {ex.Message}"); }
        f?.Dispose();
        iso = null;
        f = null;
    }

    /// <summary>Runs xextool with a timeout (killed when it hangs); false when it could not run.</summary>
    private static bool RunXexTool(string tool, string workingDirectory, string xexPath)
    {
        var psi = new ProcessStartInfo
        {
            FileName = tool,
            WorkingDirectory = workingDirectory,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        psi.ArgumentList.Add("-d");
        psi.ArgumentList.Add(".");
        psi.ArgumentList.Add(xexPath);
        try
        {
            using var process = Process.Start(psi);
            if (process is null) return false;
            if (!process.WaitForExit(XexToolTimeout))
            {
                try { process.Kill(entireProcessTree: true); } catch (Exception ex) { AppLog.Warn($"xextool kill failed: {ex.Message}"); }
                AppLog.Warn($"xextool timed out on '{xexPath}'");
                return false;
            }
            return true;
        }
        catch (Win32Exception ex)
        {
            AppLog.Warn($"xextool could not start: {ex.Message}");
            return false;
        }
    }

    private static void ReadXdbf(IsoDetailsResults isoDetailsResults, string titleidfile)
    {
        if (!File.Exists(titleidfile)) return;
        Xdbf xdbf = new(File.ReadAllBytes(titleidfile));
        try
        {
            isoDetailsResults.RawThumbnail = xdbf.GetResource(XdbfResource.Thumb, XdbfResourceType.TitleInfo);
        }
        catch (Exception)
        {
            try
            {
                isoDetailsResults.RawThumbnail = xdbf.GetResource(XdbfResource.Thumb, XdbfResourceType.Achievement);
            }
            catch (Exception ex)
            {
                AppLog.Warn(ex.Message);
            }
        }
        foreach (uint type in (uint[])[3, 0])
        {
            try
            {
                var data = xdbf.GetResource(1u, (ushort)type);
                int count = data[17];
                isoDetailsResults.Name = Encoding.UTF8.GetString(data, 18, count);
                return;
            }
            catch (Exception)
            {
                // try the next resource
            }
        }
        isoDetailsResults.Name = "Unable to read name.";
    }

    private static void DeleteQuietly(string dir)
    {
        try { if (Directory.Exists(dir)) Directory.Delete(dir, true); }
        catch (Exception ex) { AppLog.Info($"could not delete '{dir}': {ex.Message}"); }
    }

    public IsoDetailsResults? IsoDetails_DoWork(DoWorkEventArgs e)
    {
        if (e.Argument == null)
        {
            throw new ArgumentNullException("A populated instance of IsoDetailsArgs must be passed.");
        }
        args = (IsoDetailsArgs)e.Argument;
        if (!openIso())
        {
            return null;
        }
        IsoDetailsPlatform isoDetailsPlatform;
        if (iso.Exists("default.xex"))
        {
            isoDetailsPlatform = IsoDetailsPlatform.Xbox360;
        }
        else
        {
            if (!iso.Exists("default.xbe"))
            {
                return null;
            }
            isoDetailsPlatform = IsoDetailsPlatform.Xbox;
        }
        return isoDetailsPlatform switch
        {
            IsoDetailsPlatform.Xbox => readXbeFromIso(e),
            IsoDetailsPlatform.Xbox360 => readXexFromIso(e),
            _ => null,
        };
    }

    private bool openIso()
    {
        try
        {
            f = FileUtils.OpenRead(args.PathISO);
            iso = new GDF(f);
            return true;
        }
        catch (Exception ex)
        {
            AppLog.Warn($"{args.PathISO}: {ex.Message}");
            Dispose();
            return false;
        }
    }
    public static IsoDetailsResults readXbeFromFile(string xbefilepath)
    {
        byte[] array = null;
        try
        {
            using var stream = FileUtils.OpenRead(xbefilepath);
            array = new byte[stream.Length];
            stream.ReadExactly(array);
        }
        catch (Exception ex)
        {
            AppLog.Warn(ex.Message);
            return null;
        }
        return readXbeFromBytes(array);
    }

    public static IsoDetailsResults readXbeFromBytes(byte[] array)
    {
        IsoDetailsResults isoDetailsResults = null;
        using (XbeInfo xbeInfo = new(array))
        {
            if (!xbeInfo.IsValid)
            {
                return null;
            }
            isoDetailsResults = new IsoDetailsResults(xbeInfo.Certifcate.TitleName, xbeInfo.Certifcate.TitleID, xbeInfo.Certifcate.DiskNumber != 0 ? xbeInfo.Certifcate.DiskNumber.ToString() : "1")
            {
                DiscCount = "1"
            };
            foreach (XbeSection section in xbeInfo.Sections)
            {
                if (!(section.Name == "$$XSIMAGE"))
                {
                    continue;
                }
                try
                {
                    XPR xPR = new(section.Data);
                    DDS dDS = xPR.ConvertToDDS(64, 64);
                    isoDetailsResults.RawThumbnail = EncodeThumbnail(xPR.Format, dDS, 64);

                }
                catch (Exception ex2)
                {
                    AppLog.Info(ex2.Message);
                }
            }
            if (isoDetailsResults.RawThumbnail == null)
            {
                foreach (XbeSection section2 in xbeInfo.Sections)
                {
                    if (!(section2.Name == "$$XTIMAGE"))
                    {
                        continue;
                    }
                    try
                    {
                        XPR xPR2 = new(section2.Data);
                        DDS dDS2 = xPR2.ConvertToDDS(128, 128);
                        isoDetailsResults.RawThumbnail = EncodeThumbnail(xPR2.Format, dDS2, 128);

                    }
                    catch (Exception ex3)
                    {
                        AppLog.Info(ex3.Message);
                    }
                }
            }
        }
        return isoDetailsResults;
    }

    public IsoDetailsResults readXbeFromIso(DoWorkEventArgs e)
    {
        byte[] array;
        try
        {
            array = iso.GetFile("default.xbe");
        }
        catch (Exception ex)
        {
            AppLog.Warn(ex.Message);
            return null;
        }
        return array is { Length: > 0 } ? readXbeFromBytes(array) : null;
    }

    private static IsoDetailsResults readXexHeader(byte[] array)
    {
        using XexInfo xexInfo = new(array);
        if (!xexInfo.IsValid || !xexInfo.Header.ContainsKey(XexInfoFields.ExecutionInfo))
        {
            return null;
        }
        XexExecutionInfo xexExecutionInfo = (XexExecutionInfo)xexInfo.Header[XexInfoFields.ExecutionInfo];
        return new IsoDetailsResults("", DataConversion.BytesToHexString(xexExecutionInfo.TitleID), DataConversion.BytesToHexString(xexExecutionInfo.MediaID), xexExecutionInfo.Platform.ToString(), xexExecutionInfo.ExecutableType.ToString(), xexExecutionInfo.DiscNumber.ToString(), xexExecutionInfo.DiscCount.ToString());
    }

    public IsoDetailsResults readXexFromIso(DoWorkEventArgs e)
    {
        byte[] array;
        try
        {
            array = iso.GetFile("default.xex");
        }
        catch (Exception ex)
        {
            AppLog.Warn(ex.Message);
            return null;
        }
        if (array is not { Length: > 0 })
        {
            return null;
        }
        var isoDetailsResults = readXexHeader(array);
        // Header fields need no tool; xextool only adds name and icon. It reads a file, so the XEX is written to a
        // unique temp folder (never a fixed name shared by parallel scans) that is deleted afterwards.
        if (isoDetailsResults is null || string.IsNullOrEmpty(args.PathXexTool) || !File.Exists(args.PathXexTool))
        {
            return isoDetailsResults;
        }
        var dumpDir = Path.Combine(args.PathTemp, "xex-" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(dumpDir);
            var xexPath = Path.Combine(dumpDir, "default.xex");
            File.WriteAllBytes(xexPath, array);
            if (RunXexTool(args.PathXexTool, dumpDir, xexPath))
                ReadXdbf(isoDetailsResults, Path.Combine(dumpDir, isoDetailsResults.TitleID));
        }
        catch (Exception ex)
        {
            AppLog.Warn(ex.Message);
        }
        finally
        {
            DeleteQuietly(dumpDir);
        }
        return isoDetailsResults;
    }

    public static IsoDetailsResults readXexFromFile(string xexfilepath)
    {
        byte[] array;
        try
        {
            using var stream = FileUtils.OpenRead(xexfilepath);
            array = new byte[stream.Length];
            stream.ReadExactly(array);
        }
        catch (Exception ex)
        {
            AppLog.Warn(ex.Message);
            return null;
        }
        if (array.Length == 0)
        {
            return null;
        }
        var isoDetailsResults = readXexHeader(array);
        // Header fields above need no tool; xextool only adds name and icon.
        var tool = Xbox360Configuration.GetXexToolPath();
        if (isoDetailsResults is null || !File.Exists(tool))
        {
            return isoDetailsResults;
        }
        var dumpDir = Path.Combine(FileUtils.GetTempDirectory(), "xex-" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(dumpDir);
            if (RunXexTool(tool, dumpDir, xexfilepath))
                ReadXdbf(isoDetailsResults, Path.Combine(dumpDir, isoDetailsResults.TitleID));
        }
        catch (Exception ex)
        {
            AppLog.Warn(ex.Message);
        }
        finally
        {
            DeleteQuietly(dumpDir);
        }
        return isoDetailsResults;
    }


    // XPR images are square; anything other than ARGB/DXT1 has no thumbnail.
    private static byte[]? EncodeThumbnail(XPRFormat format, DDS dds, int size) => format switch
    {
        XPRFormat.ARGB => PngWriter.Encode(dds.GetRgba(DDSType.ARGB), size, size),
        XPRFormat.DXT1 => PngWriter.Encode(dds.GetRgba(DDSType.DXT1), size, size),
        _ => null,
    };
}
