using System.Numerics;
using Forge;

internal static class WorldPlaneTests
{
    internal static void Check(int w, int h)
    {
        static void Expect(bool ok, string detail)
        {
            if (!ok) throw new Exception("World plane batch: " + detail);
        }
        static void Reject<T>(Action action) where T : Exception
        {
            try { action(); }
            catch (T) { return; }
            throw new Exception("Expected " + typeof(T).Name);
        }

        var r = new FrameRenderer { MotionVectors = true };
        Vertex V(float x, float y) => new(new(x, y, -5), Vector3.UnitZ, Vector3.One, 3);
        r.SetScene([V(-10,-6), V(10,-6), V(0,8)]);
        var camera = Matrix4x4.CreateOrthographic(16, 9, .5f, 20);
        var batch = new WorldPlaneBatch();
        var a = OverlayQuad.World(2, new(0,0,-2), Vector3.UnitX, -Vector3.UnitY, default,
            d: new(0,1,0,1));
        var b = OverlayQuad.World(3, new(-4,1,-2), Vector3.UnitX, -Vector3.UnitY, Vector4.One);
        var rotated = OverlayQuad.World(2, new(.25f,0,-2), Vector3.UnitY * 2, Vector3.UnitX,
            default, d: a.D);
        void Begin()
        {
            r.Submit(w, h, camera);
            batch.Begin(r);
        }
        Reject<InvalidOperationException>(() => batch.Track(1, a));
        Begin();
        batch.Track(1, a);
        batch.Track(2, b);
        Expect(!batch.Animated && batch.Quads.Length == 2, "tracked a spawn");
        Reject<ArgumentException>(() => batch.Track(1, b));
        Reject<InvalidOperationException>(() => batch.Begin(r));

        Begin();
        batch.Track(2, b);
        batch.Track(1, rotated, .6f, .8f);
        Expect(batch.Animated && batch.Quads.Length == 3, "missing pose");
        var data = batch.Quads;
        Expect(data[0].D == new Vector4(-4,1,-2,.5f) && data[0].Down.W == -3, "reordered translation");
        Expect(data[1].D == a.D && data[1].Down.W == -5.8f &&
            data[2].A == new Vector4(0,0,-2,.6f) && data[2].B == new Vector4(1,0,0,0) &&
            data[2].C == new Vector4(0,-1,0,0), "reordered corners or lost parameters");
        batch.Add(default);
        Reject<InvalidOperationException>(() => batch.Track(3, b));
        Reject<InvalidOperationException>(() => batch.Add(b.BeforeReconstruction()));
        r.Present(0, quads: batch.Quads, pixelShader: "return d;");
        var pixels = new byte[4*w*h];
        r.Capture(pixels);
        int centre = 4*(w*(h/2)+w/2);
        Expect(pixels[centre] == 0 && pixels[centre+1] == 255 && pixels[centre+2] == 0,
            "fallback lost D or drew metadata");

        Begin();
        batch.Track(1, rotated);
        Expect(!batch.Animated, "idle pose moved");
        Begin();
        batch.Track(2, b);
        batch.Track(1, b);
        Expect(batch.Quads.Length == 2 && !batch.Animated, "reappeared or changed material");
        r.Submit(w, h, camera);
        Begin();
        batch.Track(2, b);
        Expect(batch.Quads[0].Down.W == -1, "skipped submission");
        r.ResetMotionHistory();
        Begin();
        batch.Track(2, b);
        Expect(batch.Quads[0].Down.W == -1, "camera cut");
        Reject<ArgumentOutOfRangeException>(() => batch.Track(4, b, float.NaN));
        Reject<ArgumentOutOfRangeException>(() => batch.Track(4, b, reactivity: 2));
        Reject<ArgumentException>(() => batch.Track(4, b.BeforeReconstruction()));
        Reject<ArgumentException>(() => batch.Track(4, b with { Across = new(float.NaN) }));
        Console.WriteLine($"{w}x{h} world plane tracking, order, fallback and cuts passed");
    }
}
