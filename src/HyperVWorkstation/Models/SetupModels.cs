namespace HyperVWorkstation.Models;

public enum DiagnosticState
{
    Pending,
    Ok,
    Warning,
    Error,
    Info
}

public sealed record DiagnosticCheckResult(
    string Key,
    DiagnosticState State,
    string Text,
    string LogMessage);

public sealed record SystemDiagnosticsReport(
    IReadOnlyList<DiagnosticCheckResult> Checks,
    int ErrorCount,
    int WarningCount,
    bool ShowEnableHyperVButton,
    bool ToolsReady,
    bool NetworkReady,
    bool DriversReady,
    bool BaseVhdReady,
    bool FirstVmReady,
    string ToolsBadgeLabel,
    bool IsAmdGpu = false,
    int HostGpuVramMb = 4096,
    ulong TotalPartitionUnits = 1_000_000_000UL);

public enum PipelineStepStatus
{
    Wait,
    Running,
    Done,
    Error
}

public sealed record SetupStepSpec(
    int StepNumber,
    string Title,
    string ScriptPath,
    string Arguments);
