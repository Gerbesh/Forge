using System.Drawing.Drawing2D;
using System.Numerics;
using System.Text.Json;
namespace Forge;

internal sealed partial class Player
{
    void PoseOverlay(Graphics g,JsonElement pose)
    {
        PointF Point(JsonElement xyz)
        {
            var v=Vector3.Transform(new Vector3(xyz[0].GetSingle(),xyz[1].GetSingle(),xyz[2].GetSingle()),view.Matrix);
            return new(viewport.Left+(v.X+1)*viewport.Width*.5f,viewport.Top+(1-v.Y)*viewport.Height*.5f);
        }
        var state=g.Save();
        g.SetClip(viewport);g.SmoothingMode=SmoothingMode.AntiAlias;
        using var edge = new Pen(Rgb(Deep),5*scale);
        using var line = new Pen(Rgb(0xE2FFFF),2*scale);
        using var joint = new SolidBrush(Rgb(0x55EAFF));
        using var touch = new SolidBrush(Rgb(Sun));
        void Chain(JsonElement part,bool contact,params string[] keys)
        {
            var points=keys.Select(k=>Point(part.GetProperty(k))).ToArray();
            g.DrawLines(edge,points);g.DrawLines(line,points);
            for(int i=0;i<points.Length;i++){
                bool on=contact&&i==points.Length-1;
                float r=(on?4.7f:2.6f)*scale;
                var circle=new RectangleF(points[i].X-r,points[i].Y-r,2*r,2*r);
                g.DrawEllipse(edge,circle);g.FillEllipse(on?touch:joint,circle);
            }
        }
        try{
            Chain(pose,false,"head","chest","pelvis");
            foreach(string side in new[]{"left","right"}){
                var arm=pose.GetProperty("arms").GetProperty(side);
                var leg=pose.GetProperty("legs").GetProperty(side);
                Chain(arm,arm.GetProperty("contact").GetBoolean(),"shoulder","elbow","hand");
                Chain(leg,leg.GetProperty("planted").GetBoolean(),"hip","knee","ankle","sole");
            }
        }finally{g.Restore(state);}
    }
}
