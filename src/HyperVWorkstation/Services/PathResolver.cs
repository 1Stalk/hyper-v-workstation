using System.IO;

namespace HyperVWorkstation.Services;

public sealed class PathResolver
{
    public string RepoRoot { get; }
    public string ScriptsDir => Path.Combine(RepoRoot, "scripts");
    public string ConfigDir => Path.Combine(RepoRoot, "config");
    public string StagingDir => Path.Combine(RepoRoot, "staging");
    public string ToolsDir => Path.Combine(RepoRoot, "tools");
    public string IsoDir => Path.Combine(RepoRoot, "iso");
    public string SoftwareDesktopDir => Path.Combine(RepoRoot, "software", "desktop");
    public string ProfilesFile => Path.Combine(ConfigDir, "proxy-profiles.json");
    public string ProfilesExampleFile => Path.Combine(ConfigDir, "proxy-profiles.example.json");
    public string HostProxyManagerScript => Path.Combine(ScriptsDir, "Host-Proxy-Manager.ps1");
    public string CloneVmScript => Path.Combine(ScriptsDir, "05-Clone-VM.ps1");
    public string RandomizeHwidScript => Path.Combine(ScriptsDir, "Host-HyperV-Randomize.ps1");
    public string NoSunshineFlagFile => Path.Combine(StagingDir, "guest_setup", "no_sunshine.flag");

    public PathResolver(string? explicitRoot = null)
    {
        RepoRoot = explicitRoot ?? FindRepoRoot(AppContext.BaseDirectory);
    }

    public static string FindRepoRoot(string startDir)
    {
        var dir = new DirectoryInfo(startDir);
        while (dir != null)
        {
            var scriptsCandidate = Path.Combine(dir.FullName, "scripts", "Host-Proxy-Manager.ps1");
            if (File.Exists(scriptsCandidate))
            {
                return dir.FullName;
            }
            dir = dir.Parent;
        }

        // Fallback to current working directory
        var cwd = Environment.CurrentDirectory;
        if (File.Exists(Path.Combine(cwd, "scripts", "Host-Proxy-Manager.ps1")))
        {
            return cwd;
        }

        return startDir;
    }

    public string? FindMoonlightExecutable()
    {
        var candidates = new[]
        {
            @"C:\Program Files\Moonlight Game Streaming\Moonlight.exe",
            Path.Combine(ToolsDir, "moonlight", "Moonlight.exe"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "Moonlight Game Streaming", "Moonlight.exe")
        };

        return candidates.FirstOrDefault(File.Exists);
    }

    public string? FindMoonlightInstaller()
    {
        var setupExe = Path.Combine(ToolsDir, "moonlight", "MoonlightSetup.exe");
        return File.Exists(setupExe) ? setupExe : null;
    }
}
