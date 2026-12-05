using AwesomeAssertions;
using RomManagerShared.Utils;

namespace RomManagerTests;

public class FileUtilsTests
{
    [Fact]
    public void OpenRead_AllowsConcurrentReaders()
    {
        var path = Path.GetTempFileName();
        try
        {
            File.WriteAllBytes(path, [1, 2, 3]);
            using var first = FileUtils.OpenRead(path);
            using var second = FileUtils.OpenRead(path);

            first.CanWrite.Should().BeFalse();
            second.ReadByte().Should().Be(1);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void Log_FromManyThreads_KeepsEveryLine()
    {
        var marker = Guid.NewGuid().ToString("N");
        var log = Path.Combine(Path.GetTempPath(), marker + ".log");
        RomManagerShared.Logging.LogSink.FilePathOverride = log;
        try
        {
            Parallel.For(0, 200, i => FileUtils.Log($"{marker} {i}"));
            RomManagerShared.Logging.LogSink.Flush();
            // The log stays open for writing: read it the way a viewer does, sharing it.
            using var reader = new StreamReader(new FileStream(log, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete));
            reader.ReadToEnd().Split('\n').Count(l => l.Contains(marker)).Should().Be(200);
        }
        finally
        {
            RomManagerShared.Logging.LogSink.FilePathOverride = null;
            RomManagerShared.Logging.LogSink.Close();
            File.Delete(log);
        }
    }
}
