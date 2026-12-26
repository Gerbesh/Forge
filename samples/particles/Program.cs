using Forge;
using System.Numerics;
using System.Text.Json;

if(args.Length is <1 or >3 || (args.Length==3 && !int.TryParse(args[2],out _)))
    throw new ArgumentException("Particles OUTPUT [1920x1080|2560x1440] [FRAME_COUNT]");
var size=args.ElementAtOrDefault(1)??"1920x1080";
var (width,height)=size switch
{
    "1920x1080" => (1920,1080), "2560x1440" => (2560,1440),
    _ => throw new ArgumentException("Expected 1920x1080 or 2560x1440")
};
int count=args.Length==3 ? int.Parse(args[2]) : 1;
if(count is <1 or >600)throw new ArgumentOutOfRangeException(nameof(count));
string folder=Path.GetFullPath(args[0]);
Directory.CreateDirectory(folder);
if(Directory.EnumerateFileSystemEntries(folder).Any())
    throw new ArgumentException("Select an empty capture folder");

const ParticleFlags Light=ParticleFlags.Additive|ParticleFlags.Loop;
var torch=Workshop.Torch;
ParticleEmitter[] emitters=[
    new() { Origin=new(0,5.6f,0), HalfSize=new(7,0,4), Count=4400, Seed=500,
        Velocity=new(-1.3f,-8,-.4f), Spread=.4f, Lifetime=.82f, ReleaseDuration=.82f,
        StartRadius=.004f, EndRadius=.004f, StreakSeconds=.019f, Flags=Light|ParticleFlags.Floor,
        StartColor=new(.38f,.62f,.85f,.42f), EndColor=new(.18f,.34f,.49f,.31f) },
    new() { Origin=torch, Velocity=new(.55f,1.3f,-.2f), Acceleration=new(.66f,.2f,0),Spread=.27f,
        Lifetime=1.6f, ReleaseDuration=1.6f, Count=100, Seed=38, Flags=ParticleFlags.Loop,
        StartRadius=.055f, EndRadius=.65f, StartColor=new(.21f,.45f,.68f,.075f), EndColor=new(.18f,.28f,.42f,0) },
    new() { Origin=torch, Velocity=new(.7f,1.62f,1.25f), Acceleration=new(0,-10,0),
        Spread=2.86f, Lifetime=1.46f, ReleaseDuration=1.46f, Count=850, Seed=7, StreakSeconds=.032f,
        StartRadius=.014f, EndRadius=.003f, Flags=Light|ParticleFlags.Floor, FloorY=.035f,
        Restitution=.44f, StartColor=new(6,2.4f,.42f,1), EndColor=new(.98f,.072f,.02f,0) },
    new() { Origin=torch, Count=3, Seed=810, Lifetime=.2f, ReleaseDuration=.2f, Flags=Light,
        StartRadius=.3f, EndRadius=.68f, StartColor=new(.18f,.75f,2.1f,.45f),EndColor=new(.12f,.33f,1,0) },
    new() { Origin=torch, Count=42, Seed=35, Velocity=new(0,.25f,.2f), Spread=1.7f, Flags=Light,
        Lifetime=.12f, ReleaseDuration=.12f, StartRadius=.08f, EndRadius=.013f,
        StartColor=new(5,9,16,1), EndColor=new(1,3,7,0) },
];
try
{
    FrameRenderer.Prepare(WarmupPipelines.Particles|WarmupPipelines.Culling);
    var renderer=new FrameRenderer
    {
        GpuCulling=true, Bloom=true, ParticleEmitters=emitters, Lens=new(-2,3.8f,2,4,3.8f),
        SunDirection=new(-.6f,1,.6f),
        Lights=[
            new(torch+new Vector3(.04f,.25f,.2f),3.7f,new(.22f,.62f,1),7),
            new(new(0,3.6f,-4),4.8f,new(.09f,.64f,.9f),2.7f),
            new(new(3.75f,3.18f,-3.3f),2.9f,new(1,.52f,.14f),3),
            new(new(-3.3f,2.84f,1.66f),4.2f,new(1,.4f,.095f),2.6f),
            new(new(-3.2f,3.9f,-2.36f),3.9f,new(.2f,.85f,1),3.3f),
        ],
        Grade="""
        let p = uv - .5;
        let c = rgb * (1.1 - .9*dot(p,p));
        return c / (1. + .53*c);
        """
    };
    new float[]{.78f,.98f,1.47f,.59f,.42f,.6f,.87f,.9f}.CopyTo(renderer.Lighting,0);
    renderer.SetScene(Workshop.Build());
    for(int frame=0;frame<count;frame++)
    {
        float t=frame/30f;
        for(int i=0;i<emitters.Length;i++)emitters[i]=emitters[i] with { Age=2.5f+t };
        var torchLight=renderer.Lights[0];
        renderer.Lights[0]=torchLight with { Energy=7+MathF.Sin(41*t)+MathF.Sin(83*t)*1.5f };
        var focus=new Vector3(0,1.45f,.07f);
        float angle=.35f+.16f*MathF.Sin(t*.9f);
        var eye=focus+new Vector3(MathF.Sin(angle)*11,4.4f,MathF.Cos(angle)*11);
        var camera=Matrix4x4.CreateLookAt(eye,focus,Vector3.UnitY) *
            Matrix4x4.CreatePerspectiveFieldOfView(.46f,16f/9,.1f,72);
        renderer.Draw(width,height,camera,picking:false);
        FrameArchive.WritePng(Path.Combine(folder,$"bay-{frame:D4}.png"),width,height,renderer.Pixels);
    }
    Console.WriteLine(JsonSerializer.Serialize(new{folder,width,height,frames=count,fps=30,device=FrameRenderer.Device,
        particles=emitters.Sum(e=>(long)e.Count),triangles=renderer.Triangles,
        updateMs=FrameRenderer.PassMilliseconds(RenderPass.ParticleUpdate),
        drawMs=FrameRenderer.PassMilliseconds(RenderPass.ParticleDraw)}));
}
finally { FrameRenderer.Shutdown(); }
