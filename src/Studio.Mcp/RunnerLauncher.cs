using System.Diagnostics;
using Romulans.Studio;

namespace Studio.Mcp;

/// <summary>
/// Starts a long-running command (cig-sync, analyze) from its own copy of this program, so the build output stays free
/// for rebuilds while the job runs for days.
/// </summary>
internal static class RunnerLauncher
{
    public static int Start(StudioSettings settings, string command, string extraArgs)
    {
        var source = AppContext.BaseDirectory;
        var target = Path.Combine(settings.DataDir, $"runner-{command}");
        if (Directory.Exists(target)) Directory.Delete(target, true);
        foreach (var file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
        {
            var dest = Path.Combine(target, Path.GetRelativePath(source, file));
            Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
            File.Copy(file, dest, true);
        }
        var dll = Path.Combine(target, Path.GetFileName(typeof(RunnerLauncher).Assembly.Location));
        var dotnet = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "dotnet", "dotnet.exe");
        var commandLine = $"\"{dotnet}\" \"{dll}\" {command} {extraArgs}".TrimEnd();
        // Created by Windows (WMI) instead of as our child: VS Code / a tool host that ends must not take the job with it.
        var ps = new ProcessStartInfo("powershell.exe")
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true,
        };
        ps.ArgumentList.Add("-NoProfile");
        ps.ArgumentList.Add("-Command");
        ps.ArgumentList.Add($"$r = Invoke-CimMethod -ClassName Win32_Process -MethodName Create -Arguments @{{CommandLine='{commandLine.Replace("'", "''")}'; CurrentDirectory='{target.Replace("'", "''")}'}}; \"$($r.ReturnValue) $($r.ProcessId)\"");
        using var p = Process.Start(ps) ?? throw new InvalidOperationException("Could not start powershell.");
        var output = p.StandardOutput.ReadToEnd().Trim();
        p.WaitForExit();
        var parts = output.Split(' ');
        if (parts.Length < 2 || parts[0] != "0" || !int.TryParse(parts[1], out var pid))
            throw new InvalidOperationException($"Could not start {command}: {output} {p.StandardError.ReadToEnd()}".Trim());
        return pid;
    }
}
