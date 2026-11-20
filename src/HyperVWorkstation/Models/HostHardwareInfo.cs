namespace HyperVWorkstation.Models;

public sealed record HostHardwareInfo(
    string CpuName,
    int LogicalCores,
    double TotalRamGb,
    string GpuName,
    int GpuVramMb)
{
    public static HostHardwareInfo Default => new(
        CpuName: "Hyper-V Host CPU",
        LogicalCores: Environment.ProcessorCount,
        TotalRamGb: 16,
        GpuName: "GPU-PV Adapter",
        GpuVramMb: 4096);

    public string FooterSummary =>
        $"Hyper-V GPU Partitioning Management Suite • {CpuName} ({LogicalCores} потоков) • {GpuName}";
}
