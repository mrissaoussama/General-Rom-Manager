using AwesomeAssertions;
using RomManagerShared.Utils;

namespace RomManagerTests;

public class EmulatorLauncherTests
{
    [Fact]
    public void BuildStartInfo_ReplacesTokensPerArgument()
    {
        var rom = Path.Combine(Path.GetTempPath(), "roms", "Zelda (USA).nsp");
        var exe = Path.Combine(Path.GetTempPath(), "emu", "ryujinx");

        var info = EmulatorLauncher.BuildStartInfo(exe, "--fullscreen \"{rom}\" --name {name} --dir \"{dir}\"", rom);

        info.FileName.Should().Be(exe);
        info.Arguments.Should().BeEmpty();
        info.ArgumentList.Should().Equal("--fullscreen", rom, "--name", "Zelda (USA)", "--dir", Path.GetDirectoryName(rom));
        info.UseShellExecute.Should().BeFalse();
        info.WorkingDirectory.Should().Be(Path.GetDirectoryName(exe));
    }

    [Fact]
    public void BuildStartInfo_DefaultsToTheRomPath() =>
        EmulatorLauncher.BuildStartInfo("emu", " ", "a b.iso").ArgumentList.Should().Equal("a b.iso");

    [Fact]
    public void Arguments_KeepAPathWithQuotesAndSpacesAsOneArgument()
    {
        // A file name with a quote would have broken out of "{rom}" when the arguments were one string.
        var rom = Path.Combine(Path.GetTempPath(), "Game \" --evil.iso");

        EmulatorLauncher.Arguments("-g \"{rom}\"", rom).Should().Equal("-g", rom);
    }

    [Theory]
    [InlineData("a  b", new[] { "a", "b" })]
    [InlineData("\"a b\" c", new[] { "a b", "c" })]
    [InlineData("--x=\"a b\"", new[] { "--x=a b" })]
    [InlineData("\"\"", new[] { "" })]
    [InlineData("say \\\"hi\\\"", new[] { "say", "\"hi\"" })]
    public void SplitArguments_HandlesQuotes(string line, string[] expected) =>
        EmulatorLauncher.SplitArguments(line).Should().Equal(expected);

    [Fact]
    public void Launch_RejectsAMissingEmulator() =>
        FluentActions.Invoking(() => EmulatorLauncher.Launch(Path.Combine(Path.GetTempPath(), "missing-emu.exe"), null, "x.iso"))
            .Should().Throw<FileNotFoundException>();
}
