using AwesomeAssertions;
using RomManagerShared.Base;
using RomManagerShared.Utils;

namespace RomManagerTests;

[Collection(nameof(TitleNamesTests))]
public sealed class TitleNamesTests : IDisposable
{
    public void Dispose() => TitleNames.Clear();

    [Fact]
    public void ReadTsv_KeepsTheFirstNameOfEachTitle_AndOnlyThoseColumns()
    {
        var tsv = "Title ID\tRegion\tName\tzRIF\nPCSE00398\tUS\tHatsune Miku: Project DIVA f\tKEY\nPCSE00398\tUS\tOther\tKEY\n\tUS\tNo ID\t\n"
                  + "PCSE01279\tUS\tDeath Mark (3.61+!) [3.68]\t\nPCSE00378\tUS\tBest of Board Games (DEMO - needs DLC to unlock full)\t\n";

        TitleNames.ReadTsv(new StringReader(tsv), "Title ID", "Name")
            .Should().BeEquivalentTo(new Dictionary<string, string>
            {
                ["PCSE00398"] = "Hatsune Miku: Project DIVA f", ["PCSE01279"] = "Death Mark", ["PCSE00378"] = "Best of Board Games",
            });
    }

    [Fact]
    public void FolderOfOnlyDlc_IsNamedAfterTheListedGame()
    {
        TitleNames.Register([new("PCSE00398", "Hatsune Miku: Project DIVA f")]);
        var dlc = new DLC { TitleID = "PCSE00398" };
        dlc.AddTitleName("Wedding Bouquet");

        FileRenamer.GenerateFolderName([dlc], "[{TitleID}] {TitleName} [{DLCCount} DLC]")
            .Should().Be("[PCSE00398] Hatsune Miku_ Project DIVA f [1 DLC]");
    }
}
