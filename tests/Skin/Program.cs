using Forge;
using System.Numerics;

const string file = "assets/arm/manifest.json";
string corrupt = Path.Combine(args[1], "assets/arm");

static void Require(bool ok, string detail)
{
    if (!ok) throw new Exception(detail);
}

static void Near(Vector3 got, Vector3 expected)
{
    Require(Vector3.Distance(got, expected) < .00001f, $"{got} != {expected}");
}

var graph = new ResourceGraph(args[0]);
graph.Scan([file]);
Require(graph.Errors.Count == 0 && graph.Direct(file).Count() == 2, string.Join("; ", graph.Errors));

var content = new GameContent(args[0], "bfs", "en", new Dictionary<string,string>());
static SkinnedMesh ReadSkin(string file) => SkinnedMesh.Load(Path.GetDirectoryName(file)!);
var mesh = content.Resource(new ResourceReference(file), ReadSkin);
Require(ReferenceEquals(mesh, content.Resource(new ResourceReference(file), ReadSkin)), "mesh was not shared");
try
{
    content.Resource(new ResourceReference("models/arm.glb"), _ => mesh);
    throw new Exception("accepted authoring input as installed resource");
}
catch (InvalidDataException) {}
var actor = mesh.CreatePose();
var second = mesh.CreatePose();
int root = mesh.JointIndex("root"), elbow = mesh.JointIndex("elbow");
Require(mesh.TriangleCount == 1 && mesh.VertexCount == 3 && mesh.Duration("bend") == 2, "wrong metadata");
Near(actor.Position(1), new(2,0,0));
actor.Sample("bend", 2);
Near(actor.Position(1), new(1,4,0));
Near(actor.Position(2), new(0, 3+1/3f, 0));
Near(second.Position(1), new(2,0,0));
actor.Sample("bend", 1);
float q = MathF.Sqrt(.5f);
Near(actor.Position(1), new(1+q,q,0));
actor.Sample("bend", -1, loop:true);
Near(actor.Position(1), new(1+q,q,0));
actor.Sample("bend", 6, loop:true);
Near(actor.Position(1), new(2,0,0));
actor.Blend("bend", 0, "bend", 2, .5f);
Near(actor.Position(1), new(1+q,1.5f+q,0));
actor.Sample("stretch", 1);
Near(actor.Position(1), new(3.5f,0,0));
var output = new List<Vertex>();
actor.AppendTo(output, 73, new(new(0,0,1), Quaternion.Identity));
Near(output[1].Position, new(3.5f,0,1));
Near(output[1].Normal, Vector3.Normalize(new(1,1.75f,0)));
Require(output.All(v => v.Id == 73), "lost object id");

actor.Reset();
actor.Target(root, Matrix4x4.CreateTranslation(5,0,0));
Near(actor.Joint(elbow).Translation, new(6,0,0));
Near(actor.Position(1), new(7,0,0));
actor.Sample("bend", -1);
Near(actor.Position(1), new(2,0,0));

Vertex Corner(uint id = 7, float x = 0)
{
    output.Clear();
    actor.AppendTo(output, id, new(new(x,0,0), Quaternion.Identity));
    return output[1];
}

actor.Sample("bend",0);
var first = Corner();
actor.Sample("bend",0);
Require(first == Corner(), "unstable repeated draw");
Require(Corner(13).Id == 13, "stale picking id");
Near(Corner(13,5).Position,new(7,0,0));
actor.Target(root, Matrix4x4.CreateTranslation(5,0,0));
Near(Corner(13,5).Position,new(12,0,0));
actor.Sample("bend",0);
Near(Corner(13,5).Position,new(7,0,0));
actor.Blend("bend",0,"bend",2,.5f);
Near(Corner(13,5).Position,new(6+q,1.5f+q,0));
actor.Sample("bend",0);
Near(Corner(13,5).Position,new(7,0,0));
actor.Sample("bend",2);
Near(Corner().Position,new(1,4,0));
actor.Sample("bend",2,true);
Require(first == Corner(), "loop flag ignored");
actor.Reset();
actor.Reset();
Require(first == Corner(), "reset did not restore rest pose");

for (int pass = 0; pass < 2; ++pass)
{
    long before = GC.GetAllocatedBytesForCurrentThread();
    for (int i = 0; i < 2048; ++i)
    {
        actor.Sample("bend", i*.01f, true);
        output.Clear();
        actor.AppendTo(output, 1, new(Vector3.Zero, Quaternion.Identity));
    }
    long bytes = GC.GetAllocatedBytesForCurrentThread() - before;
    if (pass > 0) Require(bytes == 0, $"allocated {bytes} bytes in steady state");
}
try { SkinnedMesh.Load(corrupt); throw new Exception("accepted tampered geometry"); }
catch (InvalidDataException) {}
var invalid = new ResourceGraph(args[1]);
invalid.Scan([file]);
Require(invalid.Errors.Count > 0, "bad skin did not invalidate graph");
Console.WriteLine("skin: playback, rewind, contacts, normals, isolation, allocations and integrity OK");
