using System.Text.Json;
using Nitpick.Editor;
using Nitpick.Imaging;
using NUnit.Framework;

namespace Nitpick.App.Tests;

/// <summary>Settings, file names, and game lookup against real files in a temporary folder.</summary>
public sealed class FileTests
{
    private static readonly DateTime Time = new(2026, 12, 21, 22, 40, 15);

    private string _folder = "";

    [SetUp]
    public void CreateFolder() => _folder = Directory.CreateTempSubdirectory("nitpick-tests").FullName;

    [TearDown]
    public void DeleteFolder() => Directory.Delete(_folder, recursive: true);

    #region File names

    [Test]
    public void Choose_GameWithSubfolders_UsesCleanedGameFolder()
    {
        CaptureFileNames names = CaptureFileNames.Choose(new AppSettings { Folder = _folder }, "Half-Life 2: Episode?", Time);

        Assert.That(names.Sdr, Is.EqualTo(Path.Combine(_folder, "Half-Life 2 Episode", "2026-12-21_22-40-15.png")));
        Assert.That(names.Pq, Is.EqualTo(Path.Combine(_folder, "Half-Life 2 Episode", "2026-12-21_22-40-15_hdr.png")));
    }

    [Test]
    public void Choose_SubfoldersOff_UsesBaseFolder()
    {
        CaptureFileNames names = CaptureFileNames.Choose(new AppSettings { Folder = _folder, GameSubfolders = false }, "Game", Time);

        Assert.That(Path.GetDirectoryName(names.Sdr), Is.EqualTo(_folder));
    }

    [TestCase("2026-12-21_22-40-15.png")]
    [TestCase("2026-12-21_22-40-15.jpg")]
    [TestCase("2026-12-21_22-40-15_hdr.png")]
    [TestCase("2026-12-21_22-40-15.mp4")]
    public void Choose_NameTakenInAnyFormat_AddsNumber(string existing)
    {
        File.WriteAllText(Path.Combine(_folder, existing), "");

        CaptureFileNames names = CaptureFileNames.Choose(new AppSettings { Folder = _folder, SdrFormat = SdrFormat.Jpg }, null, Time);

        Assert.That(Path.GetFileName(names.Sdr), Is.EqualTo("2026-12-21_22-40-15_2.jpg"));
        Assert.That(Path.GetFileName(names.Pq), Is.EqualTo("2026-12-21_22-40-15_2_hdr.png"));
    }

    #endregion

    #region Captures

    [Test]
    public async Task WriteAsync_UnsavedCapture_PicksFreeNameOnceAndKeepsIt()
    {
        var image = new LinearImage(1, 1, 200);
        var settings = new AppSettings { Folder = _folder, PqFiles = PqMode.Never };
        var capture = new EditableCapture(null, Time, settings, StoredSource.Full(new EditorSource(image, new ToneMapSettings(ToneCurve.Exact))), service: null!, () => { });
        Assert.That(capture.IsSaved, Is.False);
        Assert.That(Directory.GetFiles(_folder), Is.Empty);

        // Another capture of the same second was saved meanwhile.
        File.WriteAllText(Path.Combine(_folder, "2026-12-21_22-40-15.png"), "");
        await capture.SaveAsync(new EditorSource(image, capture.Source.Tone, [255, 0, 0, 255]));
        await capture.SaveAsync(new EditorSource(image, capture.Source.Tone, [0, 255, 0, 255]));

        Assert.That(capture.IsSaved, Is.True);
        Assert.That(capture.Title, Is.EqualTo("2026-12-21_22-40-15_2.png"));
        Assert.That(Directory.GetFiles(_folder), Has.Length.EqualTo(2));
    }

    #endregion

    #region Settings

    [Test]
    public void Settings_SavedDefaults_LoadUnchanged()
    {
        string path = Path.Combine(_folder, "settings.json");
        SettingsFile.Save(path, new AppSettings());

        string saved = File.ReadAllText(path);
        SettingsFile.Save(path, SettingsFile.Load(path));

        Assert.That(File.ReadAllText(path), Is.EqualTo(saved));
        Assert.That(saved, Does.Contain("\"capture\": \"PrintScreen\""));
    }

    [Test]
    public void Settings_PartialFileWithComments_KeepsOtherDefaults()
    {
        string path = Path.Combine(_folder, "settings.json");
        File.WriteAllText(path, """
            {
              // Only what differs
              "gameCurve": "soft",
              "games": [ { "path": "C:\\spt\\EscapeFromTarkov.exe", "name": "SPT", "curve": "exact" }, ],
            }
            """);

        AppSettings loaded = SettingsFile.Load(path);

        Assert.That(loaded.GameCurve, Is.EqualTo(ToneCurve.Soft));
        Assert.That(loaded.Games.Single(), Is.EqualTo(new GameOverride(@"C:\spt\EscapeFromTarkov.exe", "SPT", true, ToneCurve.Exact)));
        Assert.That(loaded.Hotkeys.Capture, Is.EqualTo("PrintScreen"));
    }

    [TestCase("compressedPng", SdrFormat.NearLosslessPng)]
    [TestCase("CompressedPNG", SdrFormat.NearLosslessPng)]
    [TestCase("nearLosslessPng", SdrFormat.NearLosslessPng)]
    [TestCase("png", SdrFormat.Png)]
    [TestCase("jpg", SdrFormat.Jpg)]
    public void Settings_FormatOfAnyVersion_IsUnderstoodAndSavedWithItsCurrentName(string stored, object expected)
    {
        string path = Path.Combine(_folder, "settings.json");

        AppSettings loaded = SettingsFile.Parse($$"""{ "sdrFormat": "{{stored}}" }""");
        SettingsFile.Save(path, loaded);

        Assert.That(loaded.SdrFormat, Is.EqualTo(expected));
        Assert.That(File.ReadAllText(path), Does.Contain($"\"sdrFormat\": \"{JsonNamingPolicy.CamelCase.ConvertName(expected.ToString()!)}\""));
    }

    [TestCase("\"compressedPngs\"")]
    [TestCase("0")]
    public void Settings_UnknownFormat_IsReported(string stored)
    {
        Assert.That(() => SettingsFile.Parse($$"""{ "sdrFormat": {{stored}} }"""), Throws.InstanceOf<JsonException>());
    }

    [Test]
    public void Settings_MisspelledName_IsReported()
    {
        string path = Path.Combine(_folder, "settings.json");
        File.WriteAllText(path, """{ "gameSubfolder": false }""");

        Assert.That(() => SettingsFile.Load(path), Throws.InstanceOf<JsonException>());
    }

    #endregion

    #region Games

    [Test]
    public void Identify_SteamGame_UsesNameFromManifest()
    {
        string library = Directory.CreateDirectory(Path.Combine(_folder, "steamapps")).FullName;
        File.WriteAllText(Path.Combine(library, "appmanifest_1.acf"), "\"AppState\"\n{\n\t\"name\"\t\t\"Another Game\"\n\t\"installdir\"\t\t\"other\"\n}");
        File.WriteAllText(Path.Combine(library, "appmanifest_2.acf"), "\"AppState\"\n{\n\t\"name\"\t\t\"Trails in the Sky\"\n\t\"installdir\"\t\t\"sora\"\n}");

        GameIdentity? game = new GameLibrary().Identify(Path.Combine(library, "common", "Sora", "bin", "game.exe"), []);

        Assert.That(game?.Name, Is.EqualTo("Trails in the Sky"));
    }

    [Test]
    public void Identify_SameExecutableNameInTwoFolders_OverridesOnlyMatchingPath()
    {
        string live = CreateUnityGame("live");
        string modded = CreateUnityGame("spt");
        GameOverride[] overrides = [new(modded.ToUpperInvariant(), "SPT", Curve: ToneCurve.Soft)];
        var library = new GameLibrary();

        Assert.That(library.Identify(modded, overrides), Is.EqualTo(new GameIdentity("SPT", ToneCurve.Soft)));
        Assert.That(library.Identify(live, overrides), Is.EqualTo(new GameIdentity("EscapeFromTarkov")));
    }

    [Test]
    public void Identify_OverrideSaysNotAGame_ReturnsNull()
    {
        string executable = CreateUnityGame("tool");

        Assert.That(new GameLibrary().Identify(executable, [new(executable, IsGame: false)]), Is.Null);
    }

    [Test]
    public void Identify_OrdinaryApp_ReturnsNull()
    {
        Assert.That(new GameLibrary().Identify(Path.Combine(Environment.SystemDirectory, "notepad.exe"), []), Is.Null);
    }

    [Test]
    public void Identify_AddedOrdinaryApp_IsGameWithDetectedName()
    {
        string executable = Path.Combine(_folder, "Old Game.exe");
        File.WriteAllText(executable, "");
        AppSettings settings = new AppSettings().AddGame(executable);

        Assert.That(new GameLibrary().Identify(executable, settings.Games), Is.EqualTo(new GameIdentity("Old Game")));
    }

    [Test]
    public void AddGame_SamePathInOtherCase_IsRefused()
    {
        AppSettings settings = new AppSettings().AddGame(@"C:\Games\a.exe");

        Assert.That(() => settings.AddGame(@"c:\games\A.EXE"), Throws.InstanceOf<FormatException>());
    }

    [Test]
    public void ChangeAndRemoveGame_TwoGames_LeaveTheOtherAlone()
    {
        AppSettings settings = new AppSettings().AddGame(@"C:\a.exe").AddGame(@"C:\b.exe");

        settings = settings.ChangeGame(@"C:\b.exe", g => g with { Curve = ToneCurve.Soft });
        Assert.That(settings.Games, Is.EqualTo(new GameOverride[] { new(@"C:\a.exe"), new(@"C:\b.exe", Curve: ToneCurve.Soft) }));

        Assert.That(settings.RemoveGame(@"C:\a.exe").Games.Single().Path, Is.EqualTo(@"C:\b.exe"));
    }

    private string CreateUnityGame(string folder)
    {
        string directory = Directory.CreateDirectory(Path.Combine(_folder, folder)).FullName;
        File.WriteAllText(Path.Combine(directory, "UnityPlayer.dll"), "");
        string executable = Path.Combine(directory, "EscapeFromTarkov.exe");
        File.WriteAllText(executable, "");
        return executable;
    }

    #endregion
}
