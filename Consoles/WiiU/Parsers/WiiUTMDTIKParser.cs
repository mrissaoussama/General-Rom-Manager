using System.Diagnostics;
using System.Globalization;
using RomManagerShared.Base;
using RomManagerShared.Configuration;
using RomManagerShared.Interfaces;
using RomManagerShared.Utils;
using RomManagerShared.WiiU.Configuration;

namespace RomManagerShared.WiiU.Parsers;

/// <summary>
/// Installable titles (<c>title.tmd</c> + <c>.app</c> contents): ID and version from the TMD. Names and icons come
/// from <c>meta/</c> and <c>code/</c> when the folder is already decrypted, or (opt-in) from a user-supplied cdecrypt.
/// </summary>
public class WiiUTMDTIKParser : IRomParser<WiiUConsole>
{
    private static readonly TimeSpan CdecryptTimeout = TimeSpan.FromMinutes(5);
    private static readonly string[] IconNames = ["iconTex.tga", "bootTvTex.tga", "bootDrcTex.tga"];

    public List<string> Extensions { get; set; } = ["tmd"];

    public Task<List<Rom>> ProcessFile(string path) => ProcessFile(path, CancellationToken.None);

    public async Task<List<Rom>> ProcessFile(string path, CancellationToken ct)
    {
        var tmd = WiiUFormats.ReadTmd(path);
        if (tmd is null)
            return [];

        string directory = Path.GetDirectoryName(path)!;
        var metadir = Path.Combine(directory, "meta");
        var appdir = Path.Combine(directory, "code");

        Rom rom = new();
        bool extracted = Directory.Exists(metadir) && Directory.Exists(appdir);
        if (!extracted && WiiUConfiguration.AllowCdecrypt() && File.Exists(Path.Combine(directory, "title.tik")))
            rom = await DecryptAndRead(rom, path, directory, tmd.Value.TitleId, ct);
        else
            rom = await ReadExtracted(rom, appdir, metadir, iconDir: metadir);

        // The TMD is authoritative for ID and version.
        rom.TitleID = tmd.Value.TitleId;
        rom.Version = tmd.Value.Version.ToString(CultureInfo.InvariantCulture);
        var metadataClass = WiiUUtils.GetRomMetadataClass(rom.TitleID) ?? typeof(WiiUGame);
        if (metadataClass != rom.GetType())
        {
            var typed = (Rom)Activator.CreateInstance(metadataClass)!;
            typed.MergeFrom(rom);
            rom = typed;
        }
        rom.IsFolderFormat = true;
        rom.Path = path;
        return [rom];
    }

    private static async Task<Rom> ReadExtracted(Rom rom, string appdir, string metadir, string iconDir)
    {
        var appXml = Path.Combine(appdir, "app.xml");
        if (File.Exists(appXml))
            rom = WiiUUtils.ParseAppXml(await File.ReadAllTextAsync(appXml), rom);
        var metaXml = Path.Combine(metadir, "meta.xml");
        if (File.Exists(metaXml))
        {
            rom = WiiUUtils.ParseMetaXml(await File.ReadAllTextAsync(metaXml), rom);
            rom.AddImages(IconNames.Select(name => Path.Combine(iconDir, name)).Where(File.Exists));
        }
        return rom;
    }

    /// <summary>
    /// Runs cdecrypt with a timeout. cdecrypt writes its output next to the TMD (or into its working directory,
    /// depending on the build), so the working directory is a temp folder under the cache and every file or folder
    /// that appears in the title folder during the run is deleted afterwards. Icons are copied to the cache first.
    /// </summary>
    private static async Task<Rom> DecryptAndRead(Rom rom, string tmdPath, string directory, string titleId, CancellationToken ct)
    {
        var tool = WiiUConfiguration.GetCdecryptPath();
        if (!File.Exists(tool))
        {
            AppLog.Warn($"[WiiU] cdecrypt not found at '{tool}'");
            return rom;
        }

        var temp = Path.Combine(RomManagerConfiguration.GetCachePath(), "Temp", "cdecrypt-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(temp);
        var before = Snapshot(directory);
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = tool,
                WorkingDirectory = temp,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
            };
            psi.ArgumentList.Add(tmdPath);
            psi.ArgumentList.Add(Path.Combine(directory, "title.tik"));

            using var process = Process.Start(psi)!;
            var stdout = process.StandardOutput.ReadToEndAsync(ct);
            var stderr = process.StandardError.ReadToEndAsync(ct);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(CdecryptTimeout);
            try
            {
                await process.WaitForExitAsync(timeout.Token);
            }
            catch (OperationCanceledException)
            {
                try { process.Kill(entireProcessTree: true); } catch (Exception ex) { AppLog.Warn($"[WiiU] cdecrypt kill failed: {ex.Message}"); }
                if (ct.IsCancellationRequested) throw;
                AppLog.Warn($"[WiiU] cdecrypt timed out after {CdecryptTimeout.TotalMinutes} min on '{tmdPath}'");
                return rom;
            }
            await Task.WhenAll(stdout, stderr);

            // Output either landed in the temp working directory or next to the TMD.
            foreach (var root in new[] { temp, directory })
            {
                var appdir = Path.Combine(root, "code");
                var metadir = Path.Combine(root, "meta");
                if (!File.Exists(Path.Combine(appdir, "app.xml")) && !File.Exists(Path.Combine(metadir, "meta.xml")))
                    continue;
                var iconDir = Path.Combine(RomManagerConfiguration.GetCachePath(), "WiiU", titleId);
                CopyIcons(metadir, iconDir);
                return await ReadExtracted(rom, appdir, metadir, iconDir);
            }
            return rom;
        }
        finally
        {
            DeleteNew(directory, before);
            try { Directory.Delete(temp, true); }
            catch (Exception ex) { AppLog.Warn($"[WiiU] Could not delete '{temp}': {ex.Message}"); }
        }
    }

    private static void CopyIcons(string metadir, string iconDir)
    {
        foreach (var name in IconNames)
        {
            var source = Path.Combine(metadir, name);
            if (!File.Exists(source)) continue;
            Directory.CreateDirectory(iconDir);
            File.Copy(source, Path.Combine(iconDir, name), overwrite: true);
        }
    }

    private static HashSet<string> Snapshot(string directory) =>
        new(Directory.EnumerateFileSystemEntries(directory, "*", SearchOption.AllDirectories), FileUtils.PathComparer);

    /// <summary>Deletes every file and folder under <paramref name="directory"/> that is not in <paramref name="before"/>.</summary>
    private static void DeleteNew(string directory, HashSet<string> before)
    {
        List<string> created;
        try
        {
            created = [.. Directory.EnumerateFileSystemEntries(directory, "*", SearchOption.AllDirectories).Where(p => !before.Contains(p))];
        }
        catch (Exception ex)
        {
            AppLog.Warn($"[WiiU] Could not list '{directory}' after cdecrypt: {ex.Message}");
            return;
        }
        // Files first, then folders deepest first.
        foreach (var file in created.Where(File.Exists))
        {
            try { File.Delete(file); }
            catch (Exception ex) { AppLog.Warn($"[WiiU] Could not delete '{file}' left by cdecrypt: {ex.Message}"); }
        }
        foreach (var dir in created.Where(Directory.Exists).OrderByDescending(d => d.Length))
        {
            try { Directory.Delete(dir, true); }
            catch (Exception ex) { AppLog.Warn($"[WiiU] Could not delete '{dir}' left by cdecrypt: {ex.Message}"); }
        }
    }
}
