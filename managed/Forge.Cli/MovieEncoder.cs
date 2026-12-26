#if !PLAYER
using System.Diagnostics;
namespace Forge;

internal static class MovieEncoder
{
    internal static void Encode(string file, int width, int height, int fps, Action<Stream> write, string? wave = null)
    {
        string binary = OperatingSystem.IsWindows() ? "ffmpeg.exe" : "ffmpeg";
        string? encoder = Environment.GetEnvironmentVariable("PATH")?.Split(Path.PathSeparator)
            .Where(Path.IsPathFullyQualified).Select(d => Path.Combine(d, binary)).FirstOrDefault(File.Exists);
        if (encoder == null) throw new FileNotFoundException($"Video export needs {binary} on PATH");
        var psi = new ProcessStartInfo(encoder) { CreateNoWindow = true, UseShellExecute = false, RedirectStandardInput = true, RedirectStandardError = true };
        foreach (string value in new[]{"-nostdin","-n","-loglevel","error","-f","rawvideo","-pix_fmt","bgra","-s",$"{width}x{height}",
            "-framerate",fps.ToString(),"-i","pipe:0"}) psi.ArgumentList.Add(value);
        if (wave == null) psi.ArgumentList.Add("-an");
        else
            foreach (string value in new[]{"-f","wav","-i",wave,"-map","0:v:0","-map","1:a:0","-c:a","aac","-b:a","128k"})
                psi.ArgumentList.Add(value);
        foreach (string value in new[]{"-c:v","libx264","-threads","4","-preset","veryfast",
            "-crf","17","-pix_fmt","yuv420p","-movflags","+faststart",file}) psi.ArgumentList.Add(value);
        using var proc = Process.Start(psi)!;
        var errors = proc.StandardError.ReadToEndAsync();
        try
        {
            using (var target = proc.StandardInput.BaseStream)
                write(target);
            if (!proc.WaitForExit(60000)) throw new TimeoutException("Video encoder timeout");
            if (proc.ExitCode != 0) throw new IOException(errors.Result);
        }
        finally
        {
            if (!proc.HasExited) { proc.Kill(); proc.WaitForExit(); }
        }
    }
}
#endif
