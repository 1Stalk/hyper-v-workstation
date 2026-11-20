namespace HyperVWorkstation.Services;

public sealed class AppServices
{
    public PathResolver Paths { get; }
    public ProxyConfigService ProxyConfig { get; }
    public ProxyTestService ProxyTest { get; }
    public PowerShellRunnerService PowerShell { get; }
    public HyperVWmiService Wmi { get; }
    public MoonlightService Moonlight { get; }
    public VmMonitorService VmMonitor { get; }
    public SystemDiagnosticsService Diagnostics { get; }

    public AppServices()
    {
        Paths = new PathResolver();
        ProxyConfig = new ProxyConfigService(Paths);
        ProxyTest = new ProxyTestService();
        PowerShell = new PowerShellRunnerService(Paths);
        Wmi = new HyperVWmiService(ProxyConfig);
        Moonlight = new MoonlightService(Paths);
        VmMonitor = new VmMonitorService(Wmi);
        Diagnostics = new SystemDiagnosticsService(Paths, Wmi);
    }
}
