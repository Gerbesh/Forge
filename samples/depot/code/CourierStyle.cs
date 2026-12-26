using System.Globalization;
using Forge;

namespace Depot;

internal sealed record CourierMotion(int Schema, float Bounce, float FootLift, float ArmSwing, float HeadSway, float BlockedTurn);
internal sealed record CourierPaint(int Jacket, int Trim, int Pants, int Sole, int Skin, int Hair, int Glove);

internal sealed record CourierStyle(CourierPaint Paint, CourierMotion Motion, CourierSkin? Skin = null)
{
    sealed record Look(int Schema, ResourceReference Material, ResourceReference Animation, ResourceReference? Skin = null);
    sealed record Palette(int Schema, string Jacket, string Trim, string Pants, string Sole, string Skin, string Hair, string Glove);

    // Keep headless worlds and the standalone Scene.Build API usable without a project.
    internal static readonly CourierStyle Default = new(
        new(0x04BED5, 0x057A98, 0x19334F, 0x0B2132, 0xF3AB77, 0x572F28, 0x15344E),
        new(1, .032f, .132f, .22f, .045f, .3f));

    public static CourierStyle Load(GameContent data)
    {
        const string file = "assets/courier/look.json";
        var look = data.Document<Look>(file);
        if (look.Schema != 1) throw new InvalidDataException($"{file}: expected schema 1");
        var p = data.Document<Palette>(look.Material);
        if (p.Schema != 1) throw new InvalidDataException($"{look.Material.Path}: expected schema 1");
        int Colour(string value, string name)
        {
            if (value.Length != 7 || value[0] != '#' || value.AsSpan(1).ContainsAnyExcept("0123456789abcdefABCDEF") ||
                !int.TryParse(value.AsSpan(1), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out int rgb))
                throw new InvalidDataException($"{look.Material.Path}: expected #RRGGBB for {name}");
            return rgb;
        }
        var paint = new CourierPaint(Colour(p.Jacket,"jacket"), Colour(p.Trim,"trim"), Colour(p.Pants,"pants"),
            Colour(p.Sole,"sole"), Colour(p.Skin,"skin"), Colour(p.Hair,"hair"), Colour(p.Glove,"glove"));

        // The gait phase, sole lock, parcel grip and bone lengths are fixed by the rig.
        var m = data.Document<CourierMotion>(look.Animation);
        if (m.Schema != 1) throw new InvalidDataException($"{look.Animation.Path}: expected schema 1");
        void Range(string field, float value, float min, float max)
        {
            if (!float.IsFinite(value) || value < min || value > max)
                throw new InvalidDataException($"{look.Animation.Path}: {field} outside [{min}, {max}]");
        }
        Range("bounce", m.Bounce, .02f, .032f);
        Range("footLift", m.FootLift, .08f, .15f);
        Range("armSwing", m.ArmSwing, .1f, .22f);
        Range("headSway", m.HeadSway, 0, .12f);
        Range("blockedTurn", m.BlockedTurn, 0, .55f);
        var skin = look.Skin is null ? null : new CourierSkin(data, look.Skin);
        return new(paint, m, skin);
    }
}
