namespace HyperVWorkstation.Models;

public enum VmPowerState
{
    Unknown,
    Off,
    Running,
    Starting,
    Stopping,
    Paused,
    Saved
}

public sealed record VmSnapshot(
    string Name,
    string Guid,
    VmPowerState State,
    int CpuCount,
    double RamStartupGb,
    int VramMb,
    string IpAddress,
    bool IsGamingSwitchConnected);
