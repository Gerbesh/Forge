using Forge;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;

internal static class WindowFixture
{
    [DllImport("kernel32.dll")] static extern uint GetCurrentThreadId();
    [DllImport("user32.dll")] static extern nint GetThreadDesktop(uint thread);
    [DllImport("user32.dll",CharSet=CharSet.Unicode)]
    static extern bool GetUserObjectInformationW(nint obj,int index,StringBuilder buffer,int bytes,out int needed);

    static void Check(bool ok,string detail)
    {
        if (!ok) throw new Exception(detail);
    }

    internal static Form Open(string root,int h,out GeometrySlice mesh,bool interactive=false)
    {
        int w=h*16/9;
        var name=new StringBuilder(128);
        Check(GetUserObjectInformationW(GetThreadDesktop(GetCurrentThreadId()),2,name,256,out _) &&
            (interactive ? name.ToString().Equals("Default",StringComparison.OrdinalIgnoreCase) :
                name.ToString().StartsWith("Forge-QA-",StringComparison.Ordinal)) &&
            Environment.GetEnvironmentVariable("FORGE_QA_SILENT")=="1" &&
            Environment.GetEnvironmentVariable("FORGE_QA_RESOLUTION")==$"{w}x{h}" && h is 1080 or 1440,
            "Use the appropriate desktop test launcher");
        Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);
        var game=new Coast.Service();
        game.Configure(new GameContent(root,"","en",
            JsonSerializer.Deserialize<Dictionary<string,string>>(File.ReadAllText(Path.Combine(root,"localization/en.json")))!));
        mesh=game.BuildFrame(71,0,27);
        var form=new Form { FormBorderStyle=FormBorderStyle.None, ShowInTaskbar=interactive, Text="Forge | DLSS Frame Generation",
            StartPosition=interactive ? FormStartPosition.CenterScreen : FormStartPosition.Manual, AutoScaleMode=AutoScaleMode.None, ClientSize=new(w,h) };
        form.Show();
        Application.DoEvents();
        Check(form.ClientSize==new Size(w,h),"Window size");
        return form;
    }
}
