using Forge;
using System.Numerics;
using System.Text.Json;

internal static class StreamlineChecks
{
    internal static void Run(string dll, string root, int h, string output, bool interactive)
    {
        int w = h * 16 / 9;
        using var s = new StreamlineSession(dll, Guid.Parse("2585d5c9-cccb-4c8d-81ab-6e6871ad544a"));
        using var form = WindowFixture.Open(root, h, out var mesh, interactive);
        try
        {
            using var session = s;
            var r = new FrameRenderer { TemporalReconstruction = true };
            FrameRenderer.Prepare(WarmupPipelines.ForwardMotion | WarmupPipelines.Temporal);
            session.Attach(form.Handle, 16667);
            var focus = new Vector3(0, 1.3f, 0);
            var offset = new Vector3(7, 17, 24);
            var projection = Matrix4x4.CreateOrthographic(27, 27f * h / w, .1f, 150);
            r.SetScene(mesh.Buffer.AsSpan(0, mesh.Count), focus, .3f);
            var hud = new byte[w * h * 4];
            for (int y = 16; y < 64; y++)
            for (int x = 16; x < 128; x++)
            {
                int i = (y * w + x) * 4;
                hud[i + 2] = hud[i + 3] = 255;
            }
            // A translucent mark at the exact centre also tests the viewport overlay.
            int mid = 4 * (w * (h / 2) + w / 2);
            hud[mid + 1] = hud[mid + 3] = 128;
            var background = new byte[hud.Length];
            var frames = new List<StreamlineReport>();
            for (int i = 0; i < 120; i++)
            {
                bool on = i >= 10 && (i < 60 || i >= 80);
                if (i == 60) session.Pause();
                if (i == 86) r.ResetMotionHistory();
                session.BeginFrame();
                Application.DoEvents();
                if (form.IsDisposed) throw new OperationCanceledException("Closed during display check");
                var eye = focus + Vector3.Transform(offset, Matrix4x4.CreateRotationY(i * .004f));
                var view = Matrix4x4.CreateLookAt(eye, focus, Vector3.UnitY);
                session.BeginRender();
                if (i < 80)
                {
                    r.Submit(w, h, view * projection);
                    r.PresentScaled(w, h, 0);
                }
                else
                {
                    r.Submit(w / 2, h / 2, view * projection);
                    r.PresentCanvas(w, h, background, w / 16, h / 16, w * 7 / 8, h * 7 / 8, 0, revision: 1);
                }
                if (i == 15)
                {
                    session.GeneratedFrames = session.Last.MaximumGenerated + 1;
                    try
                    {
                        session.Present(r, w, h, view, .1f, 150, true, hud);
                        throw new Exception("Accepted unsupported multiplier");
                    }
                    catch (ArgumentOutOfRangeException) { session.GeneratedFrames = 1; }
                }
                session.Present(r, w, h, view, .1f, 150, on, hud);
                frames.Add(session.Last);
                if (i is 50 or 113)
                {
                    byte[] image = new byte[hud.Length], scene = new byte[hud.Length];
                    r.CaptureDisplay(w, h, image);
                    if (i == 50) r.Capture(scene);
                    else r.CaptureCanvas(scene);
                    int marker = (w * 32 + 32) * 4;
                    if (image[marker] != 255 || image[marker + 1] != 0 || image[marker + 2] != 0 ||
                        Math.Abs(image[mid + 1] - (128 + scene[mid + 1] * 127f / 255)) > 1)
                        throw new Exception("Invalid premultiplied HUD");
                    for (int j = 0; j < image.Length; j += 4)
                    {
                        (image[j], image[j + 2]) = (image[j + 2], image[j]);
                        if (hud[j + 3] == 0 && (image[j] != scene[j] || image[j+1] != scene[j+1] || image[j+2] != scene[j+2]))
                            throw new Exception($"Display changed scene at pixel {j/4}");
                    }
                    InterpolationChecks.Save(Path.Combine(output, $"source-{h}-{i}.png"), w, h, image);
                }
            }
            session.Pause();
            File.WriteAllText(Path.Combine(output, $"fg-{h}.json"), JsonSerializer.Serialize(frames));
            if (frames.Any(f => f.Status != 0 || f.MaximumGenerated < 1 || f.Presented > 2) ||
                frames[70..80].Any(f => f.Presented > 1))
                throw new Exception("Unexpected DLSS Frame Generation state");
            int inserted = frames.Count(f => f.Presented == 2);
            Console.WriteLine($"Application frames {frames.Count}, SDK double presents {inserted}");
            if (interactive && (!frames[20..60].Any(f => f.Presented == 2) ||
                                !frames[96..].Any(f => f.Presented == 2)))
                throw new Exception("No double presents in one or both enabled intervals. Check window focus.");
            if (inserted == 0) Console.WriteLine("INCONCLUSIVE: no interpolation observed on the isolated desktop.");
            Console.WriteLine("Verified source UI, viewport, motion reset and mode changes.");
        }
        finally { FrameRenderer.Shutdown(); }
    }
}
