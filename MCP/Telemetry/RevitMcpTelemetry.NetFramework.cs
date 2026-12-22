#if NETFRAMEWORK
// Revit 2022–2024 (.NET Framework 4.8): OpenTelemetry is not shipped for these versions.
//
// Why: Revit 2024 ships System.Diagnostics.DiagnosticSource 4.0.1.0 in its application base,
// and Revit.exe.config redirects only 0.0.0.0–4.0.1.0. OpenTelemetry 1.9 needs 8.0.0.0; on
// .NET Framework, probing that finds the 4.0.1.0 file in the app base stops with a
// FileLoadException instead of falling through to the add-in folder. Without an
// AssemblyResolve handler that would fail every agent turn (and, before the 2026-12-22
// hardening, OnStartup itself). So the OpenTelemetry packages are referenced only for
// .NET 8/10 targets (see RevitMCP.csproj) and this file keeps the same public surface as a
// no-op, so callers compile unchanged on every Revit version.
using System;
using System.Threading;
using System.Threading.Tasks;

namespace RevitMCP.Telemetry
{
    internal static class RevitMcpTelemetry
    {
        public const string AgentSourceName = "RevitMCP.Agent";
        public const string RevitSourceName = "RevitMCP.Revit";

        /// <summary>False on Revit 2022–2024; the settings window disables the section.</summary>
        public static bool IsSupported => false;
        public static bool IsEnabled => false;

        public static void Initialize(string? revitVersion = null, RevitMcpTelemetryOptions? options = null) { }
        public static void ApplySettings(RevitMcpTelemetryOptions? options) { }
        public static void Shutdown() { }

        public static System.Diagnostics.Activity? StartAgentActivity(string name, System.Diagnostics.ActivityKind kind = System.Diagnostics.ActivityKind.Internal) => null;
        public static System.Diagnostics.Activity? StartRevitActivity(string name, System.Diagnostics.ActivityKind kind = System.Diagnostics.ActivityKind.Internal) => null;
        public static void MarkError(System.Diagnostics.Activity? activity, Exception? ex) { }

        public static Task<RevitMcpTelemetryTestResult> TestConnectionAsync(
            RevitMcpTelemetryOptions? options,
            CancellationToken ct = default)
        {
            return Task.FromResult(new RevitMcpTelemetryTestResult
            {
                Success = false,
                Message = "OpenTelemetry 追蹤僅支援 Revit 2025 以上版本"
            });
        }
    }
}

namespace System.Diagnostics
{
    // Compile-only stand-ins so agent code that tags activities builds on .NET Framework,
    // where these types would otherwise come from the System.Diagnostics.DiagnosticSource
    // package. They are never instantiated: StartAgentActivity/StartRevitActivity return null
    // above, and every call site null-checks before use.
    internal enum ActivityKind { Internal = 0, Server = 1, Client = 2, Producer = 3, Consumer = 4 }

    internal enum ActivityStatusCode { Unset = 0, Ok = 1, Error = 2 }

    internal readonly struct ActivityEvent
    {
        public ActivityEvent(string name) { Name = name; }
        public string Name { get; }
    }

    internal sealed class Activity : IDisposable
    {
        private Activity() { }
        public Activity SetTag(string key, object? value) => this;
        public Activity SetStatus(ActivityStatusCode code, string? description = null) => this;
        public Activity AddEvent(ActivityEvent e) => this;
        public void Dispose() { }
    }
}
#endif
