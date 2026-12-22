namespace RevitMCP.Telemetry
{
    // Shared by the real implementation (RevitMcpTelemetry.cs, .NET 8/10) and the
    // .NET Framework no-op (RevitMcpTelemetry.NetFramework.cs): settings and the
    // settings window compile against these on every Revit version.

    public sealed class RevitMcpTelemetryOptions
    {
        public bool Enabled { get; set; }
        public string Endpoint { get; set; } = "";
        public string ServiceName { get; set; } = "revit-mcp-addin";
        public string HeaderName { get; set; } = "Authorization";
        public string Token { get; set; } = "";
    }

    public sealed class RevitMcpTelemetryTestResult
    {
        public bool Success { get; set; }
        public int StatusCode { get; set; }
        public string Message { get; set; } = "";
    }
}
