using Kolonka.AppCore.Services;

namespace Kolonka.AppCore.ViewModels;

public sealed partial class AppViewModel
{
    /// <summary>Set by the host; its history is included in the diagnostics bundle.</summary>
    public HealthMonitor? Health { get; set; }
    /// <summary>Version text shown in the diagnostics bundle (set by the host).</summary>
    public string VersionText { get; set; } = "dev";

    public string? BuildEngineSummary() => _receivers.HealthSummary();

    /// <summary>Sanitized text for "Copy diagnostics": version, OS, resource counters, settings, log tail. Nothing leaves the PC by itself.</summary>
    public string BuildDiagnostics() =>
        DiagnosticsBundle.Build(VersionText, S, Devices.Select(d => d.Name).Concat(S.Devices.Values.Select(d => d.Name)), _log.ToText(), _log.VerboseSnapshot(),
            ProcessMetrics.Capture(), Health?.History ?? Array.Empty<ProcessSnapshot>(), _receivers.HealthSummary());
}
