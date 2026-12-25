using System.IO;
using System.IO.Compression;
using CharmDesk.Core;
using CharmDesk.Core.Interaction;
using CharmDesk.Core.Models;
using CharmDesk.Persistence;

namespace CharmDesk.Tests;

/// <summary>Charm packs and settings files come from outside the app - downloaded, hand-edited or
/// damaged - so none of them may crash it, escape the charms folder, or fill the disk.</summary>
public sealed class UntrustedInputTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "CharmDeskTests", Guid.NewGuid().ToString("N"));
    private readonly string _charms;
    private readonly CharmRegistry _registry;

    public UntrustedInputTests()
    {
        _charms = Path.Combine(_root, "charms");
        _registry = new CharmRegistry(_charms);
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private string Pack(string manifestJson, params (string Name, int Size)[] files)
    {
        var path = Path.Combine(_root, Guid.NewGuid().ToString("N") + ".zip");
        using var zip = ZipFile.Open(path, ZipArchiveMode.Create);
        using (var w = new StreamWriter(zip.CreateEntry("manifest.json").Open())) w.Write(manifestJson);
        foreach (var (name, size) in files)
        {
            using var s = zip.CreateEntry(name).Open();
            var block = new byte[65536];
            for (var left = size; left > 0; left -= block.Length) s.Write(block, 0, Math.Min(left, block.Length));
        }
        return path;
    }

    private void WriteManifest(string folder, string json)
    {
        Directory.CreateDirectory(Path.Combine(_charms, folder));
        File.WriteAllText(Path.Combine(_charms, folder, "manifest.json"), json);
    }

    [Theory]
    [InlineData(@"..\\..\\escaped")]
    [InlineData(@"C:\\Windows\\escaped")]
    [InlineData("../../escaped")]
    [InlineData("CON")]
    [InlineData("")]
    public void ImportPack_HostileId_StaysInsideTheCharmsFolder(string id)
    {
        var package = _registry.ImportPack(Pack($$"""{"id":"{{id}}","name":"x","image":"charm.png"}""", ("charm.png", 10)));
        Assert.Equal(Path.GetFullPath(_charms), Path.GetDirectoryName(Path.GetFullPath(package.Directory)));
        Assert.True(File.Exists(package.ImagePath));
    }

    [Fact]
    public void ImportPack_OnlyExtractsTheFilesTheManifestNames()
    {
        var package = _registry.ImportPack(Pack("""{"id":"a","image":"charm.png"}""", ("charm.png", 10), ("virus.exe", 10)));
        Assert.Equal(new[] { "charm.png", "manifest.json" }, Directory.GetFiles(package.Directory).Select(Path.GetFileName).Order());
    }

    [Fact]
    public void ImportPack_OversizedImage_IsRejectedAndLeavesNothingBehind()
    {
        var pack = Pack("""{"id":"bomb","image":"charm.png"}""", ("charm.png", 40 * 1024 * 1024));
        Assert.Throws<InvalidDataException>(() => _registry.ImportPack(pack));
        Assert.Empty(Directory.GetDirectories(_charms));
    }

    [Fact]
    public void LoadAll_NullsAndAbsurdNumbers_AreRepaired()
    {
        WriteManifest("bad", """{"id":"bad","name":null,"category":null,"image":null,"physics":null,"displayScale":1e300,"clockFace":{"digital":{"timeColor":null,"width":-5}}}""");
        var m = Assert.Single(_registry.LoadAll()).Manifest;
        Assert.Equal("bad", m.Name);
        Assert.Equal("Uncategorized", m.Category);
        Assert.Equal("charm.png", m.Image);
        Assert.Equal(3.0, m.DisplayScale);
        Assert.Equal(120, m.Physics.StringLength);
        Assert.NotNull(m.ClockFace!.Digital!.TimeColor);
        Assert.True(m.ClockFace.Digital.Width >= 1);
    }

    [Theory]
    [InlineData(@"\\\\server\\share\\x.png")]
    [InlineData(@"C:\\Users\\x.png")]
    [InlineData(@"..\\..\\x.png")]
    public void LoadAll_ImagePathOutsideTheCharm_IsConfined(string image)
    {
        WriteManifest("p", $$"""{"id":"p","image":"{{image}}"}""");
        var package = Assert.Single(_registry.LoadAll());
        Assert.StartsWith(Path.GetFullPath(package.Directory), Path.GetFullPath(package.ImagePath));
    }

    [Fact]
    public void BundledCharms_AreUnchangedByNormalize()
    {
        var dir = AppContext.BaseDirectory;
        while (dir is not null && !Directory.Exists(Path.Combine(dir, "charms", "timekeeper"))) dir = Path.GetDirectoryName(dir);
        foreach (var file in Directory.GetFiles(Path.Combine(dir!, "charms"), "manifest.json", SearchOption.AllDirectories))
        {
            var options = new System.Text.Json.JsonSerializerOptions { PropertyNameCaseInsensitive = true };
            var manifest = System.Text.Json.JsonSerializer.Deserialize<CharmManifest>(File.ReadAllText(file), options)!;
            var before = System.Text.Json.JsonSerializer.Serialize(manifest);
            manifest.Normalize();
            Assert.Equal(before, System.Text.Json.JsonSerializer.Serialize(manifest));
        }
    }

    [Theory]
    [InlineData("not an image")]
    [InlineData("\u0089PNG\r\n\u001a\n garbage after a real signature")]
    [InlineData("")]
    public void ImageLoader_DamagedFile_ReturnsNullInsteadOfThrowing(string content)
    {
        var path = Path.Combine(_root, "x.png");
        File.WriteAllText(path, content, System.Text.Encoding.Latin1);
        Assert.Null(ImageLoader.TryLoad(path, "test"));
        Assert.Null(ImageLoader.TryLoadForDisplay(path, "test", 96, out var width));
        Assert.Equal(0, width);
    }

    [Theory]
    [InlineData("""{"CharmScale":1e9,"AnchorXFraction":55,"PhysicsIntensity":-3,"DeletedCharmIds":null}""")]
    [InlineData("{ this is not json")]
    public void Settings_DamagedFile_LoadsUsableValues(string json)
    {
        File.WriteAllText(Path.Combine(_root, "settings.json"), json);
        var s = new SettingsManager(_root).Current;
        Assert.InRange(s.CharmScale, 0.4, 2.5);
        Assert.InRange(s.AnchorXFraction, 0, 1);
        Assert.InRange(s.PhysicsIntensity, 0.2, 2);
        Assert.NotNull(s.DeletedCharmIds);
    }

    [Fact]
    public void Settings_SaveRoundTripsAndLeavesNoTempFile()
    {
        var manager = new SettingsManager(_root);
        manager.Current.AlwaysOnTop = false;
        manager.Save();
        manager.Save(); // overwriting an existing file
        Assert.False(new SettingsManager(_root).Current.AlwaysOnTop);
        Assert.Empty(Directory.GetFiles(_root, "*.tmp"));
    }
}

public sealed class InteractionStateTests
{
    [Fact]
    public void Hover_CanStartAgainAfterThePointerLeavesTheWindow()
    {
        var engine = new PhysicsEngine(new CharmPhysicsSettings());
        var interaction = new InteractionSystem(engine);
        var enters = 0;
        interaction.HoverChanged += on => { if (on) enters++; };

        interaction.OnMouseMove(engine.BobX, engine.BobY);
        interaction.OnMouseLeave();
        interaction.OnMouseMove(engine.BobX, engine.BobY);

        Assert.Equal(2, enters);
    }

    [Fact]
    public void AStretchedString_IsNotAtRest()
    {
        // Held straight down at full stretch: no speed and no angle, but far from hanging still.
        var engine = new PhysicsEngine(new CharmPhysicsSettings()) { Enabled = false };
        engine.BeginGrab(0, 500);
        engine.Step(0.016);
        engine.Enabled = true;
        engine.EndGrab();
        Assert.False(engine.IsAtRest);
    }
}
