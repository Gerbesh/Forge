using System.Diagnostics;
using Forge.UI;
using static Forge.Sdl;
using static Forge.WindowUi;
using static Forge.WindowWidgets;

namespace Forge;

// A local window over Runner's regular, exclusively locked recording. The game
// still owns the world; the GPU ID buffer belongs to the last presented view.
internal sealed class WindowPlayer(Project project, Session session, Host host, nint window, nint renderer, WindowAudio sound, DirectWindow? direct = null)
{
    internal static void Validate(Args args)
    {
        args.Expect(1, "project", "session", "branch", "width", "height", "locale", "light", "bloom", "shading", "navigation", "sound", "slow-frames",
            "method", "preset", "module", "app-id", "slot-wait-us", "vsync", "reflex", "reflex-module", "reflex-limit", "frame-generation", "streamline-module", "generated-frames", "graphics-menu", "graphics-profile", "dlss-module", "fsr-module", "xess-module", "ray-shadows", "background-dlss", "reflections", "ray-reconstruction", "ray-ao", "ray-gi", "render-ahead", "gpu-budget-ms", "motion-samples");
        Reconstruct.RayOptions(args);
        DirectWindow.LatencyOptions(args);
        GraphicsMenu.Enabled(args);
        ResolutionBudget.Parse(args);
        if (args.Int("motion-samples",1) is <1 or >8)
            throw new ArgumentException("Expected --motion-samples 1..8");
        if (args.Has("method"))
        {
            if (!OperatingSystem.IsWindows()) throw new NotSupportedException("Direct window presentation requires Windows");
            Reconstruct.Parse(args);
            if (args.Get("vsync") is not (null or "on" or "off")) throw new ArgumentException("Expected --vsync on or off");
            if (args.Int("slot-wait-us",0) is <0 or >8000)
                throw new ArgumentException("Expected --slot-wait-us 0..8000");
        }
        else if (args.Has("preset") || args.Has("module") || args.Has("app-id") || args.Has("slot-wait-us") || args.Has("vsync") || args.Has("render-ahead") || args.Has("motion-samples"))
            throw new ArgumentException("Specify --method for direct window options");
        args.SlowFrameLimit();
        if (args.Get("sound") is not (null or "on" or "off"))
            throw new ArgumentException("Expected --sound on or off");
        if (args.Int("width", 1280) is < 960 or > 3840 || args.Int("height", 720) is < 540 or > 2160)
            throw new ArgumentException("Expected 960x540 to 3840x2160");
    }

    internal static object Run(Project project, Session session, Host host, Args args)
    {
        if (args.Get("branch") is string branch) session.Switch(branch);
        bool useDirect=args.Has("method");
        int samples=args.Int("motion-samples",1);
        if (samples>1 && (session.Game is not ISampledScene || session.Hz>240/samples))
            throw new NotSupportedException("Motion samples require ISampledScene and at most 240 source frames per second");
        if (useDirect && session.Game.Flat) throw new NotSupportedException("Direct presentation requires a 3D project");
        if (useDirect && string.IsNullOrEmpty(Environment.GetEnvironmentVariable("WGPU_BACKEND")))
            Environment.SetEnvironmentVariable("WGPU_BACKEND","dx12");
        using var stream=StreamlineOutput.Open(args);
        Resolve();
        try
        {
            Check(SDL_Init(0x20)); // video and events. Audio can fail independently.
            try
            {
                Check(TTF_Init());
                try
                {
                    const int centered = 0x2fff0000;
                    var window = Require(SDL_CreateWindow("Forge", centered, centered,
                        args.Int("width", 1280), args.Int("height", 720), 0x20 | 0x2000)); // resizable, high DPI
                    try
                    {
                        SDL_SetWindowMinimumSize(window, 960, 540);
                        using var sound = new WindowAudio(args.Get("sound") != "off");
                        if (useDirect)
                        {
                            try
                            {
                                using var output=DirectWindow.FromSdl(window,args,project.Design,stream);
                                return new WindowPlayer(project,session,host,window,0,sound,output).Loop(args.SlowFrameLimit());
                            }
                            finally { stream?.Dispose(); FrameRenderer.Shutdown(); }
                        }
                        var renderer = Require(SDL_CreateRenderer(window, -1, 0));
                        try { return new WindowPlayer(project, session, host, window, renderer, sound).Loop(args.SlowFrameLimit()); }
                        finally { SDL_DestroyRenderer(renderer); }
                    }
                    finally { SDL_DestroyWindow(window); }
                }
                finally { TTF_Quit(); }
            }
            finally { SDL_Quit(); }
        }
        catch (DllNotFoundException ex) when (ex.Message.Contains("SDL2", StringComparison.Ordinal))
        {
            throw new InvalidOperationException("play requires system SDL2 and SDL2_ttf. See managed/Forge.Runner/README.md", ex);
        }
    }

    // The paused world can have different geometry for different selections.
    // Always swap the texture and its ID map together. BGRA is scratch space
    // for the next upload. The second layer allocates only on a selection change.
    sealed class PausedViews(nint renderer) : IDisposable
    {
        StreamingLayer current = new(renderer), spare = new(renderer);
        uint[] spareIds = [];
        uint? visible, alternate;
        (int Width, int Height, float Angle, float Zoom) camera;

        internal void Invalidate() => visible = alternate = null;

        internal bool Prepare(View view, UiRect viewport, float angle, float zoom, uint selection, bool paused)
        {
            var next = (viewport.Width, viewport.Height, angle, zoom);
            if (!paused || next != camera)
            {
                Invalidate();
                camera = next;
            }
            if (!paused) return false;
            if (visible == selection) return true;
            bool reuse = alternate == selection;
            if (visible.HasValue)
            {
                (current, spare) = (spare, current);
                (view.Ids, spareIds) = (spareIds, view.Ids);
            }
            alternate = visible;
            visible = selection;
            return reuse;
        }

        internal void Upload(View view) => current.Upload(view.Bgra, view.Width, view.Height);
        internal void Draw(UiRect rect) => current.Draw(rect);
        public void Dispose()
        {
            current.Dispose();
            spare.Dispose();
        }
    }

    readonly PausedViews views = new(renderer);
    readonly View view = new() { Design = project.Design };
    readonly Stopwatch clock = new();
    FrameTimeline? trace;
    IGame Game => session.Game;
    StudioDesign Design => project.Design;
    string T(string id) => Design.Text(id);
    uint selected = session.Game.Info.Actor;
    string? focused, notice;
    bool paused = true, quit, redraw = true, dragging, capture;
    int windowWidth, windowHeight, width, height, frames, commands;
    float scale, zoom = 1, angle;
    double elapsed;
    int sample;
    int Samples => direct?.MotionSamples ?? 1;
    double NextSample => (sample+1d)/Samples;
    UiRect viewport, panel, header, footer;
    UiLayout order = null!, controls = null!, title = null!;
    bool resumeAfterMenu;
    PanelState? previous;
    ActionSpec[] previousActions = [];
    string? previousFocus;
    (string Branch, bool Paused)? bar;
    readonly List<string> screenshots = [];

    enum Phase { Wait, Events, Simulation, World, Upload, Interface, Composite, Screenshot, Present, Checkpoint, QueueWait }

    object Loop(int keep)
    {
        using var ui = new WindowUi();
        using var scene = views;
        using var card = new StreamingLayer(renderer);
        using var top = new StreamingLayer(renderer);
        using var bottom = new StreamingLayer(renderer);
        if (direct==null) Check(SDL_SetRenderDrawColor(renderer, 6, 13, 18, 255));
        sound.Observe(Game, session.Branch, false);
        trace = keep == 0 ? null : new FrameTimeline(Enum.GetNames<Phase>(), keep).TrackWork((int)Phase.Wait);
        trace?.Start();
        string pickMarker = "";
        while (!quit)
        {
            if (direct?.ReconstructionReady==true || direct?.PollGraphics(viewport)==true) redraw=true;
            // Coalesce input against the last presented scene before updating the
            // simulation. Never discard actions or block the window event pump.
            if (direct?.LimitQueue==true && frames>0 &&
                (redraw || !paused && elapsed+clock.Elapsed.TotalSeconds*session.Hz>=NextSample))
            {
                PumpQueue(direct);
                if (quit) break;
            }
            if (direct?.Pacing==true && (redraw || !paused && elapsed+clock.Elapsed.TotalSeconds*session.Hz>=NextSample))
                direct.BeforeInput();
            if (!paused)
            {
                elapsed += Math.Min(.25, clock.Elapsed.TotalSeconds) * session.Hz;
                clock.Restart();
                long before = Game.Tick;
                while (elapsed >= 1)
                {
                    elapsed--;
                    scene.Invalidate();
                    session.Advance(1);
                    redraw = true;
                    if (!Game.Active && session.Head().GetProperty("pending").GetInt32() == 0)
                    {
                        paused = true;
                        elapsed = 0;
                        host.Save();
                        break;
                    }
                }
                if (Game.Tick != before) sound.Observe(Game, session.Branch, true);
                // Keep fixed gameplay steps. When rendering is late, sample only
                // the latest visible pose rather than draining a queue of poses.
                int target = Math.Min(Samples-1,(int)(elapsed*Samples));
                if (sample!=target) redraw=true;
                sample=target;
            }
            if (direct?.Sampled==true) redraw=true;
            trace?.Mark((int)Phase.Simulation);
            if (redraw && Size())
            {
                redraw = false;
                direct?.BeginRender();
                bool reused = direct?.Prepare(Game,viewport,selected,angle,zoom,sample)
                    ?? scene.Prepare(view, viewport, angle, zoom, selected, paused);
                if (direct==null && !reused) view.Render(Game, viewport.Width, viewport.Height, selected, angle, zoom, depth:false);
                trace?.Mark((int)Phase.World);
                if (direct==null && !reused) scene.Upload(view);
                trace?.Mark((int)Phase.Upload);
                var state = PanelState.From(Game, Design, selected, false, default);
                if (notice != null) state = state with { Hint = notice };
                var actions = Game.Actions;
                if (direct?.Menu?.Visible==true) direct.PaintMenu(ui,card,panel,scale);
                else if (state != previous || previousFocus != focused || !previousActions.SequenceEqual(actions))
                {
                    order = ui.Order(Design, state, scale, actions);
                    if (focused != null && !order.Focus.Contains(focused)) focused = null;
                    ui.Paint(card, order, focused, direct, panel);
                    (previous, previousFocus, previousActions) = (state, focused, actions.ToArray());
                }
                if (bar != (session.Branch, paused))
                {
                    title = Strip(Design, header, scale, [
                        Label("brand", "FORGE", 128, 18, true, Design.Card.Accent),
                        Label("game", Game.Info.Name, 0, 23, true),
                        .. (direct?.Menu is { } menu ? new[] { Button("graphics",menu.Caption,156) } : Array.Empty<UiNode>()),
                        Label("branch", T("branch") + "   " + session.Branch, 288, 16, true, "#AAC2CF"),
                        Label("state", T(paused ? "paused" : "running"), 124, 17, true, paused ? "#FFB05D" : Design.Card.Accent)
                    ]);
                    controls = direct?.Menu?.Visible==true
                        ? Strip(Design, footer, scale, [
                            Label("keys",Design.Locale=="ru" ? "Tab   Выбрать     /     Enter   Подтвердить     /     Esc   Назад"
                                : "Tab   Navigate     /     Enter   Select     /     Esc   Back",0,16,false,"#AAC2CF")
                        ])
                        : Strip(Design, footer, scale, [
                        Label("help", T("camera"), 0, 16, false, "#AAC2CF"),
                        Button("reset", T("reset") + "    Home", 248),
                        Button("restart", T("restart") + "    R", 174),
                        Button("toggle", T(paused ? "play" : "pause") + "    Space", 206)
                    ]);
                    ui.Paint(top, title, null, direct, header);
                    ui.Paint(bottom, controls, null, direct, footer);
                    bar = (session.Branch, paused);
                }
                trace?.Mark((int)Phase.Interface);
                if (direct!=null)
                {
                    direct.Submit();
                    reused = FrameRenderer.LastSceneReused;
                    trace?.Mark((int)Phase.World);
                    direct.Present(viewport,paused ? 0u : (uint)Math.Min(32000,500000/session.Hz/Samples),
                        trace,(ulong)frames+1);
                    if (paused && direct.Settling) redraw=true;
                }
                else
                {
                    Check(SDL_RenderClear(renderer));
                    scene.Draw(viewport);
                    top.Draw(header);
                    card.Draw(panel);
                    bottom.Draw(footer);
                }
                trace?.Mark((int)Phase.Composite);
                if (capture)
                {
                    Screenshot();
                    trace?.Mark((int)Phase.Screenshot);
                }
                if (direct==null) SDL_RenderPresent(renderer);
                if (trace?.MarkPresented((int)Phase.Present) == true)
                    pickMarker = $"   /   [#{frames + 1}]";
                frames++;
                SDL_SetWindowTitle(window, $"{Game.Info.Name}   /   {session.Branch}{direct?.Title}{direct?.LatencyTitle}{pickMarker}   /   {T("step")} {Game.Tick}   /  Forge");
                if (frames == 1) host.Save();
                trace?.Mark((int)Phase.Checkpoint);
                trace?.Finish(Game.Tick, reused);
            }
            int ms = paused ? (redraw ? 1 : 100) : Math.Clamp((int)(1000 * ((NextSample - elapsed) / session.Hz - clock.Elapsed.TotalSeconds)), 1, 16);
            bool gotEvent = direct?.Pacing==true ? direct.WaitInput(ms,dragging,out var ev)
                : SDL_WaitEventTimeout(out ev, ms) != 0;
            // Keep active pacing in the interval, but start a paused redraw
            // when the input arrives. Idle polls never create synthetic frames.
            if (paused) trace?.RestartInterval();
            else trace?.Mark((int)Phase.Wait);
            if (gotEvent)
            {
                Handle(ev);
                // Keep the frame loop responsive under sustained mouse motion.
                for (int count = 0; count < 128 && !quit; count++)
                {
                    if (direct?.Pacing==true ? !direct.PollInput(dragging,out ev) : SDL_PollEvent(out ev)==0) break;
                    Handle(ev);
                }
                trace?.Mark((int)Phase.Events);
            }
        }
        // A quit in the same event batch as a pick has no following swap.
        trace?.RestartInterval();
        host.Save();
        direct?.Collect(trace);
        return new { project = project.Id, session.Name, session.Branch, tick = Game.Tick, hash = Game.Hash(),
            score = Game.Score, frames, commands, width, height, screenshots, device = View.Device, audio = sound.Report(),
            reconstruction=direct?.Report(), reflex=direct?.LatencyReport(),
            timeline = frames == 0 ? null : trace?.Report() };
    }

    bool Size()
    {
        SDL_GetWindowSize(window, out windowWidth, out windowHeight);
        int w,h;
        if (direct!=null) direct.GetSize(out w,out h);
        else Check(SDL_GetRendererOutputSize(renderer, out w, out h));
        if (windowWidth <= 0 || windowHeight <= 0 || w < 320 || h < 180) return false;
        if (w == width && h == height) return true;
        (width, height) = (w, h);
        direct?.Resize(w,h);
        scale = Math.Min(3840 / 1440f, Math.Min(w / 1440f, h / 810f));
        int P(int n) => (int)Math.Round(n * scale);
        int x = (w - P(1440)) / 2, y = (h - P(810)) / 2;
        UiRect Box(int left, int pos, int across, int down) => new(x + P(left), y + P(pos), P(across), P(down));
        header = Box(18, 12, 1404, 60);
        viewport = Box(18, OrderPanel.Y, 1044, OrderPanel.Height);
        panel = Box(OrderPanel.X, OrderPanel.Y, OrderPanel.Width, OrderPanel.Height);
        footer = Box(18, 720, 1404, 72);
        previous = null;
        bar = null;
        return true;
    }

    unsafe void Screenshot()
    {
        capture = false;
        if (width > 4096 || height > 4096 || (long)width * height > 12_000_000) return;
        byte[] pixels = new byte[width * height * 4];
        if (direct!=null) direct.Screenshot(pixels);
        else fixed (byte* p = pixels) Check(SDL_RenderReadPixels(renderer, 0, Argb8888, (nint)p, width * 4));
        string directory = Path.Combine(host.State, "screens");
        Directory.CreateDirectory(directory);
        string file = Path.Combine(directory, $"{session.Branch}-{Game.Tick}-{Guid.NewGuid():N}.png");
        FrameArchive.WritePng(file, width, height, pixels);
        screenshots.Add(file);
    }

    void PumpQueue(DirectWindow output)
    {
        long start = Stopwatch.GetTimestamp();
        bool waited = false;
        int inputs = 0;
        while (!FrameRenderer.PollQueueIdle())
        {
            waited = true;
            bool got = SDL_WaitEventTimeout(out var ev, 1) != 0;
            trace?.Mark((int)Phase.QueueWait);
            if (got)
            {
                Handle(ev);
                inputs++;
                trace?.Mark((int)Phase.Events);
                if (quit) break;
            }
            // Fall back to the regular submit path if a device stops progressing.
            if (Stopwatch.GetElapsedTime(start).TotalMilliseconds >= 500) break;
        }
        trace?.Mark((int)Phase.QueueWait);
        if (waited) output.RecordQueueWait(inputs, Stopwatch.GetElapsedTime(start).TotalMilliseconds);
    }

    void Handle(Event e)
    {
        switch (e.Type)
        {
            case 0x100: quit = true; break; // SDL_QUIT
            case 0x200:
                if (e.WindowEvent == 14) quit = true;
                if (e.WindowEvent == 13) { resumeAfterMenu = false; dragging = false; paused = true; sound.Stop(); host.Save(); }
                redraw = true;
                break;
            case 0x300 when e.Scan == 20 && (e.Modifiers & 0xC0) != 0: quit = true; break; // Ctrl+Q
            case 0x300 when e.Repeat == 0: Key(e.Scan, (e.Modifiers & 3) != 0); break;
            case 0x400 when dragging: angle += e.DeltaX * .007f; redraw = true; break;
            case 0x401 when windowWidth > 0 && windowHeight > 0 && frames > 0:
                int x = (int)((long)e.X * width / windowWidth), y = (int)((long)e.Y * height / windowHeight);
                if (direct?.Menu?.Visible!=true && e.Button == 3 && viewport.Contains(x, y) && !Game.Flat) dragging = true;
                if (e.Button == 1) Click(x, y, e.Timestamp);
                break;
            case 0x402 when e.Button == 3: dragging = false; break;
            case 0x403 when direct?.Menu?.Visible!=true: Zoom(e.Direction == 1 ? -e.Wheel : e.Wheel); break;
        }
    }

    void ToggleMenu()
    {
        if (direct?.Menu is not { } menu) return;
        if (!menu.Visible)
        {
            resumeAfterMenu=!paused;
            paused=true;
            dragging=false;
            sound.Stop();
        }
        else
        {
            paused=!resumeAfterMenu;
            clock.Restart();
        }
        menu.Toggle(direct.Requested,direct.Lighting);
        previous=null;
        bar=null;
        redraw=true;
    }

    void MenuAction(string? action)
    {
        if (action=="back") { ToggleMenu(); return; }
        if (action!=null && direct?.Menu?.Choose(action) is { } mode)
            direct.ApplyGraphics(mode);
        redraw=true;
    }

    void Key(int scan, bool shift)
    {
        if (direct?.Menu is { } menu)
        {
            if (scan==59) { ToggleMenu(); return; } // F2
            if (!menu.Visible && scan is 58 or >=60 and <=64) menu.Profile?.Preview();
            if (menu.Visible && scan!=69)
            {
                if (scan==41) ToggleMenu();
                else if (scan is 40 or 44) MenuAction(menu.Focus);
                else if (scan is 43 or 79 or 80 or 81 or 82)
                    menu.Move(scan is 80 or 82 || scan==43 && shift ? -1 : 1);
                redraw=true;
                return;
            }
        }
        // Physical SDL scancodes keep action keys usable with a Cyrillic keyboard layout.
        switch (scan)
        {
            case 41: selected = Game.Info.Actor; focused = null; notice = null; break;
            case 40 when focused != null: Issue(new Input(focused)); break;
            case 43 or 81 or 82 when frames > 0: focused = order.Move(focused, scan == 82 || (scan == 43 && shift) ? -1 : 1); break;
            case 44: Control("toggle"); break;
            case 74: Control("reset"); break;
            case 21: Control("restart"); break;
            case 58 when direct!=null: direct.ToggleIndirect(); break; // F1
            case 60 when direct!=null: direct.ToggleAmbient(); break; // F3
            case 61 when direct!=null: direct.ToggleReflections(); break; // F4
            case 62 when direct!=null: direct.CycleShadows(); break; // F5
            case 63 when direct!=null: direct.Toggle(); break; // F6
            case 64 when direct!=null: direct.CyclePreset(); break; // F7
            case 65 when direct!=null: direct.ToggleLatency(); break; // F8
            case 66: sound.Toggle(Game, session.Branch); break; // F9
            case 69: capture = true; break; // F12
            case 20 or 8 when !Game.Flat: angle += scan == 20 ? -.14f : .14f; break;
            case 45 or 86: Zoom(-1); break;
            case 46 or 87: Zoom(1); break;
            case >= 4 and <= 29:
                string key = ((char)('A' + scan - 4)).ToString();
                if (Game.Actions.FirstOrDefault(a => a.Key == key && !a.TakesCell && !a.TakesPath) is { } action)
                    Issue(new Input(action.Id));
                break;
            default: return;
        }
        redraw = true;
    }

    void Zoom(int steps) { zoom = Math.Clamp(zoom + steps * .1f, .65f, 2.4f); redraw = true; }

    void Click(int x, int y, uint timestamp)
    {
        if (title.Hit(x-header.X,y-header.Y)=="graphics") { ToggleMenu(); return; }
        if (direct?.Menu is { Visible:true } menu)
        {
            MenuAction(menu.Layout?.Hit(x-panel.X,y-panel.Y));
            return;
        }
        if (controls.Hit(x - footer.X, y - footer.Y) is string control) { Control(control); return; }
        if (order.Hit(x - panel.X, y - panel.Y) is string action) { Issue(new Input(action)); return; }
        if (!viewport.Contains(x, y)) return;
        // SDL timestamps use a wrapping millisecond clock. Keep it separate
        // from the higher-resolution lookup and presentation intervals.
        int age = trace != null && timestamp != 0 ? unchecked((int)(SDL_GetTicks() - timestamp)) : -1;
        long start = trace == null ? 0 : Stopwatch.GetTimestamp();
        uint id;
        if (direct!=null)
        {
            if (!direct.Pick(x-viewport.X,y-viewport.Y,out id)) { redraw=true; return; }
        }
        else id = view.Pick(x - viewport.X, y - viewport.Y);
        trace?.RecordPick(start, Stopwatch.GetTimestamp(), id != 0, age < 0 ? null : age);
        if (Game.PickAction(id) is Input immediate) { Issue(immediate); return; }
        redraw = true;
        notice = null;
        focused = null;
        if (selected == Game.Info.Cargo && Game.PickCell(id) is Cell cell)
        {
            if (Game.Place(cell) is Input move) Issue(move);
            else notice = T("occupied");
        }
        else selected = id == 0 ? Game.Info.Actor : id;
    }

    void Control(string id)
    {
        switch (id)
        {
            case "reset": angle = 0; zoom = 1; break;
            case "restart":
                var taken = session.List().EnumerateArray().Select(b => b.GetProperty("branch").GetString()).ToHashSet();
                int n = 1;
                while (taken.Contains("run" + n)) n++;
                views.Invalidate();
                direct?.Invalidate();
                session.Fork("run" + n, point:"origin");
                sound.Observe(Game, session.Branch, false);
                selected = Game.Info.Actor;
                focused = notice = null;
                paused = true;
                elapsed = sample = 0;
                break;
            case "toggle":
                paused = !paused;
                if (Samples==1) elapsed = 0;
                clock.Restart();
                break;
        }
        host.Save();
        redraw = true;
    }

    void Issue(Input input)
    {
        if (!Game.CanApply(input.Action)) return;
        views.Invalidate();
        direct?.Invalidate();
        try { session.Submit(input); }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
        {
            notice = ex.Message;
            redraw = true;
            return;
        }
        sound.Observe(Game, session.Branch, true);
        commands++;
        focused = notice = null;
        selected = Game.Info.Actor;
        paused = !Game.Active;
        elapsed = sample = 0;
        host.Save();
        clock.Restart();
        redraw = true;
    }
}
