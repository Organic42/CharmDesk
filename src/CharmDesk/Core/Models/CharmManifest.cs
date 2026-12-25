using System;
using System.IO;
using System.Text.Json.Serialization;

namespace CharmDesk.Core.Models;

/// <summary>Physics tuning for a single charm, all values overridable per-package.</summary>
public sealed class CharmPhysicsSettings
{
    public double StringLength { get; set; } = 120;
    public double Gravity { get; set; } = 980;
    public double Damping { get; set; } = 0.92;
    public double Stiffness { get; set; } = 0.15;
    public double Mass { get; set; } = 1.0;
}

/// <summary>How a charm reacts to being clicked/double-clicked/hovered - a per-charm
/// "personality" knob, data-driven rather than a bespoke behavior class per charm.</summary>
[JsonConverter(typeof(JsonStringEnumConverter))]
public enum ReactionStyle
{
    Default,
    Playful,
    Gentle,
    Dramatic,
}

/// <summary>1:1 model of a charm package's manifest.json.</summary>
public sealed class CharmManifest
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string Description { get; set; } = "";
    public string Category { get; set; } = "Uncategorized";
    public string Image { get; set; } = "charm.png";
    public string Thumbnail { get; set; } = "thumbnail.png";
    public bool Enabled { get; set; } = true;
    public double DisplayScale { get; set; } = 1.0;
    public ReactionStyle ReactionStyle { get; set; } = ReactionStyle.Default;
    public CharmPhysicsSettings Physics { get; set; } = new();

    /// <summary>Present only for charms whose art is a blank display face with live content
    /// rendered on top - e.g. Timekeeper. Absent for every ordinary static-image charm.</summary>
    public ClockFaceSettings? ClockFace { get; set; }

    [JsonIgnore]
    public string? SourceDirectory { get; set; }

    /// <summary>
    /// Repairs anything a hand-edited or downloaded manifest can get wrong, so the rest of the app
    /// never has to second-guess one. JSON can put null in any of these fields and any number in
    /// the numeric ones, and a single bad charm used to stop CharmDesk from starting at all.
    /// Ranges are deliberately a little wider than the Charm Manager's sliders.
    /// </summary>
    public void Normalize()
    {
        Id ??= "";
        Name = string.IsNullOrWhiteSpace(Name) ? Id : Name;
        Description ??= "";
        Category = string.IsNullOrWhiteSpace(Category) ? "Uncategorized" : Category;
        Image = SafeAssetName(Image, "charm.png");
        Thumbnail = SafeAssetName(Thumbnail, "thumbnail.png");
        if (!Enum.IsDefined(ReactionStyle)) ReactionStyle = ReactionStyle.Default;
        DisplayScale = Finite(DisplayScale, 0.3, 3.0, 1.0);

        Physics ??= new CharmPhysicsSettings();
        Physics.StringLength = Finite(Physics.StringLength, 20, 400, 120);
        Physics.Gravity = Finite(Physics.Gravity, 100, 4000, 980);
        Physics.Damping = Finite(Physics.Damping, 0.3, 0.995, 0.92);
        Physics.Stiffness = Finite(Physics.Stiffness, 0.01, 1.0, 0.15);
        Physics.Mass = Finite(Physics.Mass, 0.15, 10, 1.0);

        if (ClockFace?.Digital is { } digital)
        {
            digital.X = Finite(digital.X, 0, 20000, 0);
            digital.Y = Finite(digital.Y, 0, 20000, 0);
            digital.Width = Finite(digital.Width, 1, 20000, 100);
            digital.Height = Finite(digital.Height, 1, 20000, 100);
            digital.TimeColor ??= "#5FD4FF";
            digital.DateColor ??= "#3E8FB0";
        }
    }

    /// <summary>Asset paths must stay inside the charm's own folder. A manifest is untrusted input:
    /// an absolute or network path here would have CharmDesk open files elsewhere on the PC, or
    /// contact another machine, just by listing the charm.</summary>
    private static string SafeAssetName(string? value, string fallback)
    {
        if (string.IsNullOrWhiteSpace(value) || value.IndexOfAny(Path.GetInvalidPathChars()) >= 0) return fallback;
        var unsafePath = Path.IsPathRooted(value) || value.Contains("..") || value.Contains(':');
        var name = unsafePath ? Path.GetFileName(value.Replace(':', '_')) : value;
        return string.IsNullOrWhiteSpace(name) || name == ".." ? fallback : name;
    }

    private static double Finite(double value, double min, double max, double fallback) =>
        double.IsFinite(value) ? Math.Clamp(value, min, max) : fallback;
}

/// <summary>Optional live-rendered overlay for a charm - currently just a digital time readout,
/// with room to add an analog hands layer later without touching charms that don't use it.</summary>
public sealed class ClockFaceSettings
{
    public ClockDigitalSettings? Digital { get; set; }
}

/// <summary>Placement and styling for a live digital time readout, in the charm's own source
/// image pixel coordinates (top-left origin, unscaled). Scaled at render time by the same
/// factor the charm image itself is scaled by, so it stays correctly positioned at any
/// DisplayScale or Charm Scale setting.</summary>
public sealed class ClockDigitalSettings
{
    public double X { get; set; }
    public double Y { get; set; }
    public double Width { get; set; }
    public double Height { get; set; }
    public bool ShowDate { get; set; } = true;
    public string TimeColor { get; set; } = "#5FD4FF";
    public string DateColor { get; set; } = "#3E8FB0";
}
