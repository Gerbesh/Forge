using Forge;
using System.Numerics;
using System.Text.Json;

internal static class FrameArchiveTests
{
    internal static void Check(FrameRenderer renderer, Shot shot, Vertex[] actor)
    {
        string project = Directory.CreateTempSubdirectory("forge-frames-").FullName;
        try
        {
            const int w=1920, h=1080;
            renderer.Draw(w,h,shot,actor);
            var p=renderer.Project(actor.Select(v=>v.Position).Aggregate(Vector3.Add)/3);
            int x=(int)p.X, y=(int)p.Y;
            if(renderer.IdAt(x,y)!=77 || renderer.Normals.Length!=0) throw new Exception("Test needs an ordinary draw");
            var expected=renderer.SurfaceAt(x,y)!.Value;
            var hud=new byte[w*h*4];
            hud[4*(y*w+x+1)+3]=255;
            var color=renderer.Pixels.ToArray();
            color[4*(y*w+x)+2]=119;
            string state="arriving";
            var a=renderer.Archive(project,"side","main",17,id=>new { id, state },color,hud,
                [new FrameControl("front",x,y,3,1),new FrameControl("back",x,y,3,1)]);
            if(renderer.CaptureLayers || renderer.Normals.Length!=w*h || !a.Pixels.ContainsKey(77))
                throw new Exception("Layer replay lost the actor or changed subsequent capture settings");
            state="reused";
            renderer.Draw(w,h,shot,actor);
            var b=renderer.Archive(project,"side","main",17,id=>new { id,state },ui:[new("map",x,y,1,1)]);
            renderer.Draw(w,h,shot);
            if(a.Frame==b.Frame || renderer.IdAt(x,y)==77)throw new Exception("Scene did not change");
            JsonElement Pixel(SavedFrame f,int px,int py) => JsonSerializer.SerializeToElement(
                FrameArchive.Inspect(project,"side",f.Frame,px,py,"main"),Wire.Json);
            var old=Pixel(a,x,y);
            float[] xyz=old.GetProperty("position").Deserialize<float[]>()!;
            if(old.GetProperty("id").GetUInt32()!=77 ||
               old.GetProperty("surface").GetProperty("rgb")[0].GetInt32()!=119 ||
               old.GetProperty("observation").GetProperty("state").GetString()!="arriving" ||
               Vector3.Distance(expected,new(xyz[0],xyz[1],xyz[2]))>.001f ||
               Pixel(a,x+1,y).GetProperty("observation").GetProperty("bounds").GetProperty("name").GetString()!="front" ||
               Pixel(b,x,y).GetProperty("observation").GetProperty("kind").GetString()!="ui" ||
               Pixel(b,x+1,y).GetProperty("observation").GetProperty("state").GetString()!="reused")
                throw new Exception("Historical projection, HUD mask or game observation changed");
            foreach(var (id,point) in a.Pixels)
                if(Pixel(a,point.X,point.Y).GetProperty("id").GetUInt32()!=id)throw new Exception("Sample hidden");
            try { FrameArchive.Inspect(project,"side",a.Frame,x,y,"wrong"); throw new Exception("Wrong branch accepted"); }
            catch(InvalidDataException) { }
            try { Pixel(a,w,0); throw new Exception("Outside image accepted"); }
            catch(ArgumentOutOfRangeException) { }
            try { FrameArchive.Inspect(project,"side","..",0,0); throw new Exception("Invalid frame ID accepted"); }
            catch(ArgumentException) { }
            var invalid=renderer.Depth.ToArray();
            invalid[y*w+x]=float.NaN;
            renderer.CaptureLayers=true;
            renderer.ReadPicking();
            renderer.CaptureLayers=false;
            try
            {
                FrameArchive.Save(project,"side","main",18,Matrix4x4.Identity,
                    new FrameImage(w,h,color,renderer.Ids,invalid,renderer.Normals,renderer.LightMap),_=>null);
                throw new Exception("Invalid depth accepted");
            }
            catch(InvalidDataException) { }
            if(Directory.GetDirectories(Path.GetDirectoryName(a.Directory)!).Length!=2)
                throw new Exception("Published an incomplete archive");
            Console.WriteLine("Standalone archives: immutable state, world projection, HUD mask and failure cleanup passed");
        }
        finally { Directory.Delete(project,true); }
    }
}
