using System.Drawing.Drawing2D;
using System.Numerics;
using System.Text.Json;

namespace Forge;

internal sealed partial class Player
{
    string[] VisibleActions => Design.Custom ? Design.Card.Actions :
        World.Actions.Where(a => !a.TakesCell && !a.TakesPath).Take(3).Select(a => a.Id).ToArray();
    string[] FocusOrder => (Design.Custom ? Design.Card.Focus : VisibleActions).Where(World.CanApply).ToArray();
    void ToggleSound() { audio.Enabled = !audio.Enabled; Invalidate(); }
    void CycleLocale() => UpdateProject(Design.Overrides with { Locale = Design.Locale == "ru" ? "en" : "ru" });
    void CycleView() => UpdateProject(Design.Overrides with { View = StudioDesign.Views[(Design.Mode+1)%StudioDesign.Views.Length] });
    void CycleLight() => UpdateProject(Design.Overrides with { Light = Design.Lights[(Array.IndexOf(Design.Lights, Design.Light) + 1) % Design.Lights.Length] });
    void CycleNavigation() => UpdateProject(Design.Overrides with { Navigation = Design.Navigation == "bfs" ? "astar" : "bfs" });

    object UpdateProject(Preferences options, bool undo = false, bool fromSource = false)
    {
        if (seek.HasValue) throw new InvalidOperationException(T("live"));
        paused = true;
        object report;
        if (host != null)
        {
            report = host.Reload(options, undo, fromSource);
            project = host.Project;
        }
        else
        {
            // The player can select built-in lighting and language, never load
            // an external project, connect to a writer, or execute a build.
            var next = new Project(project.Root, options);
            if (next.Contract != project.Contract) throw new InvalidDataException("Player content has changed");
            session.Rebind(next.Create, next.Contract, next.Design.Validate);
            project.Dispose();
            project = next;
            report = next.Design.Report;
        }
        view.Design = Design;
#if PLAYER
        output?.ChangeDesign(Design);
#endif
        focused = null;
        contact.Cancel();
        ToLive();
        Text = World.Info.Name + "  /  Forge";
        if (fromSource) Notice(T(undo ? "rollback" : "reloaded"));
        Changed();
        return report;
    }

    // The projected line uses the exact matrix of the color and ID passes.
    void Route(Graphics canvas, JsonElement actor)
    {
        if (!actor.TryGetProperty("route", out var route) || !actor.TryGetProperty("position", out var position)) return;
        PointF Project(JsonElement xyz)
        {
            var point = Vector3.Transform(new Vector3(xyz[0].GetSingle(), World.Flat||World is IStreamedScene?xyz[1].GetSingle():.06f, xyz[2].GetSingle()), view.Matrix);
            return new(viewport.Left + (point.X + 1) * viewport.Width * .5f, viewport.Top + (1 - point.Y) * viewport.Height * .5f);
        }
        var state = canvas.Save();
        canvas.SetClip(viewport);
        canvas.SmoothingMode = SmoothingMode.AntiAlias;
        using var halo = new Pen(Rgb(Deep), 6 * scale);
        using var path = new Pen(Rgb(Design.Accent), 3 * scale);
        using var fill = new SolidBrush(Rgb(Design.Accent));
        var last = Project(position);
        foreach (var step in route.EnumerateArray())
        {
            var dest = Project(step);
            canvas.DrawLine(halo, last, dest);
            canvas.DrawLine(path, last, dest);
            canvas.FillEllipse(fill, dest.X - 4 * scale, dest.Y - 4 * scale, 8 * scale, 8 * scale);
            last = dest;
        }
        if (actor.TryGetProperty("blockedBy", out var block) && block.ValueKind == JsonValueKind.Number)
        {
            var obstacle = JsonSerializer.SerializeToElement(World.Inspect(block.GetUInt32()), Wire.Json);
            if (obstacle.TryGetProperty("position", out var target))
            {
                var dest = Project(target);
                using var stop = new Pen(Rgb(Sun), 3 * scale) { DashStyle = DashStyle.Dash };
                canvas.DrawLine(stop, last, dest);
                float r = 10 * scale;
                stop.DashStyle = DashStyle.Solid;
                canvas.DrawLine(stop, dest.X - r, dest.Y - r, dest.X + r, dest.Y + r);
                canvas.DrawLine(stop, dest.X - r, dest.Y + r, dest.X + r, dest.Y - r);
            }
        }
        canvas.Restore(state);
    }
}
