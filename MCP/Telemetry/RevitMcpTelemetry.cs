#if !NETFRAMEWORK
// Revit 2025–2027 (.NET 8/10) only. Revit 2022–2024 (.NET Framework 4.8) get the no-op in
// RevitMcpTelemetry.NetFramework.cs: Revit 2024 ships System.Diagnostics.DiagnosticSource 4.0.1.0 in its
// app base with a redirect capped at 4.0.1.0, so OpenTelemetry's 8.0.0.0 dependency would end probing with
// a FileLoadException (no AssemblyResolve fallback exists).
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using OpenTelemetry;
using OpenTelemetry.Exporter;
using OpenTelemetry.Resources;
using OpenTelemetry.Trace;
using RevitMCP.Core;

namespace RevitMCP.Telemetry
{
    /// <summary>
    /// OpenTelemetry bootstrap for the RevitMCP add-in.
    /// Configuration comes from the AI assistant settings (DPAPI-encrypted).
    /// Disabled (no-op) unless telemetry is enabled with a valid endpoint.
    /// Uses OTLP over HTTP/protobuf.
    /// </summary>
    public static class RevitMcpTelemetry
    {
        public const string AgentSourceName = "RevitMCP.Agent";
        public const string RevitSourceName = "RevitMCP.Revit";

        public static readonly ActivitySource AgentSource = new ActivitySource(AgentSourceName);
        public static readonly ActivitySource RevitSource = new ActivitySource(RevitSourceName);

        private static readonly object InitLock = new object();
        private static readonly HttpClient ProbeHttpClient = new HttpClient { Timeout = TimeSpan.FromSeconds(8) };
        // IDisposable, not TracerProvider: a field typed with an OpenTelemetry type would make the CLR load
        // OpenTelemetry.dll as soon as this class is touched, even with telemetry disabled.
        private static IDisposable? _tracerProvider;
        public static bool IsSupported => true;
        private static bool _shutdown;
        private static volatile bool _isEnabled;
        private static string? _revitVersion;

        public static bool IsEnabled => _isEnabled;

        public static void Initialize(string? revitVersion = null, RevitMcpTelemetryOptions? options = null)
        {
            lock (InitLock)
            {
                if (_revitVersion == null)
                    _revitVersion = revitVersion;

                ConfigureLocked(options);
            }
        }

        /// <summary>
        /// Applies updated settings (e.g. after the user saves the AI assistant settings).
        /// Rebuilds the tracer provider without restarting Revit.
        /// </summary>
        public static void ApplySettings(RevitMcpTelemetryOptions? options)
        {
            lock (InitLock)
            {
                if (_shutdown) return;
                ConfigureLocked(options);
            }
        }

        private static void ConfigureLocked(RevitMcpTelemetryOptions? options)
        {
            DisposeProvider();
            _isEnabled = false;

            try
            {
                if (options == null || !options.Enabled)
                {
                    Logger.Info("OpenTelemetry 未啟用（請於 AI 助手設定 > OpenTelemetry 追蹤開啟）");
                    return;
                }

                string endpoint = options.Endpoint?.Trim() ?? "";
                if (string.IsNullOrWhiteSpace(endpoint))
                {
                    Logger.Info("OpenTelemetry 未啟用（未設定 OTLP/HTTP 端點）");
                    return;
                }

                if (!Uri.TryCreate(endpoint, UriKind.Absolute, out Uri? baseUri) ||
                    (baseUri.Scheme != Uri.UriSchemeHttp && baseUri.Scheme != Uri.UriSchemeHttps))
                {
                    Logger.Info("OpenTelemetry 未啟用（OTLP/HTTP 端點不是有效的 http/https URL）");
                    return;
                }

                Uri exportUri = BuildTracesEndpoint(baseUri);

                string serviceName = string.IsNullOrWhiteSpace(options.ServiceName)
                    ? "revit-mcp-addin"
                    : options.ServiceName.Trim();

                string serviceVersion = Assembly.GetExecutingAssembly().GetName().Version?.ToString() ?? "unknown";

                string headers = BuildAuthHeader(options);

                _tracerProvider = OtelSdkFactory.Create(serviceName, serviceVersion, _revitVersion, exportUri, headers);

                _isEnabled = true;
                Logger.Info(
                    $"OpenTelemetry 已啟用：service={serviceName}, endpoint={baseUri.Authority}, protocol=http/protobuf, auth={(string.IsNullOrEmpty(headers) ? "none" : "configured")}");
            }
            catch (Exception ex)
            {
                Logger.Error("OpenTelemetry 初始化失敗，將以 no-op 模式繼續", ex);
                DisposeProvider();
                _isEnabled = false;
            }
        }

        private static void GetAuthHeader(RevitMcpTelemetryOptions options, out string headerName, out string headerValue)
        {
            headerName = "";
            headerValue = "";

            string token = options.Token?.Trim() ?? "";
            if (string.IsNullOrEmpty(token))
                return;

            headerName = string.IsNullOrWhiteSpace(options.HeaderName)
                ? "Authorization"
                : options.HeaderName.Trim();

            headerValue = token;
            if (string.Equals(headerName, "Authorization", StringComparison.OrdinalIgnoreCase) &&
                !token.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
            {
                headerValue = "Bearer " + token;
            }
        }

        private static string BuildAuthHeader(RevitMcpTelemetryOptions options)
        {
            GetAuthHeader(options, out string headerName, out string headerValue);
            return string.IsNullOrEmpty(headerValue) ? "" : $"{headerName}={headerValue}";
        }

        /// <summary>
        /// Sends a minimal valid OTLP/HTTP trace request to verify endpoint reachability,
        /// authentication and collector acceptance without changing the active tracer provider.
        /// </summary>
        public static async Task<RevitMcpTelemetryTestResult> TestConnectionAsync(
            RevitMcpTelemetryOptions? options,
            CancellationToken ct = default)
        {
            try
            {
                string endpoint = options?.Endpoint?.Trim() ?? "";
                if (string.IsNullOrWhiteSpace(endpoint))
                {
                    return new RevitMcpTelemetryTestResult
                    {
                        Success = false,
                        Message = "請先填入 OTLP/HTTP 端點"
                    };
                }

                if (!Uri.TryCreate(endpoint, UriKind.Absolute, out Uri? baseUri) ||
                    (baseUri.Scheme != Uri.UriSchemeHttp && baseUri.Scheme != Uri.UriSchemeHttps))
                {
                    return new RevitMcpTelemetryTestResult
                    {
                        Success = false,
                        Message = "端點不是有效的 http/https URL"
                    };
                }

                Uri exportUri = BuildTracesEndpoint(baseUri);

                using (var request = new HttpRequestMessage(HttpMethod.Post, exportUri))
                {
                    request.Content = new ByteArrayContent(BuildProbePayload());
                    request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/x-protobuf");

                    GetAuthHeader(options!, out string headerName, out string headerValue);
                    if (!string.IsNullOrEmpty(headerName) && !string.IsNullOrEmpty(headerValue))
                    {
                        request.Headers.TryAddWithoutValidation(headerName, headerValue);
                    }

                    using (var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct))
                    {
                        timeoutCts.CancelAfter(TimeSpan.FromSeconds(8));
                        try
                        {
                            using (HttpResponseMessage response = await ProbeHttpClient
                                .SendAsync(request, timeoutCts.Token)
                                .ConfigureAwait(false))
                            {
                                int code = (int)response.StatusCode;
                                if (response.IsSuccessStatusCode)
                                {
                                    return new RevitMcpTelemetryTestResult
                                    {
                                        Success = true,
                                        StatusCode = code,
                                        Message = $"連線成功（HTTP {code}），Collector 已接受 OTLP 測試 trace"
                                    };
                                }

                                return new RevitMcpTelemetryTestResult
                                {
                                    Success = false,
                                    StatusCode = code,
                                    Message = $"Collector 回應 HTTP {code} {response.ReasonPhrase}（請檢查端點與權杖）"
                                };
                            }
                        }
                        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                        {
                            return new RevitMcpTelemetryTestResult
                            {
                                Success = false,
                                Message = "連線逾時（8 秒），請檢查端點位址與網路"
                            };
                        }
                    }
                }
            }
            catch (HttpRequestException ex)
            {
                return new RevitMcpTelemetryTestResult
                {
                    Success = false,
                    Message = $"無法連線：{ex.Message}"
                };
            }
            catch (Exception ex)
            {
                return new RevitMcpTelemetryTestResult
                {
                    Success = false,
                    Message = $"測試失敗：{ex.Message}"
                };
            }
        }

        /// <summary>
        /// Builds a minimal valid ExportTraceServiceRequest protobuf with one probe span.
        /// Avoids collectors rejecting an empty request body.
        /// </summary>
        private static byte[] BuildProbePayload()
        {
            long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() * 1000000L;

            byte[] anyValue = EncodeMessage(s => WriteString(s, 1, "revit-mcp-addin"));
            byte[] keyValue = EncodeMessage(s =>
            {
                WriteString(s, 1, "service.name");
                WriteBytes(s, 2, anyValue);
            });
            byte[] resource = EncodeMessage(s => WriteBytes(s, 1, keyValue));

            byte[] scope = EncodeMessage(s =>
            {
                WriteString(s, 1, "RevitMCP.Telemetry.Probe");
                WriteString(s, 2, "1.0");
            });

            byte[] traceId = Guid.NewGuid().ToByteArray();
            byte[] spanId = Guid.NewGuid().ToByteArray();
            Array.Resize(ref spanId, 8);

            byte[] span = EncodeMessage(s =>
            {
                WriteBytes(s, 1, traceId);
                WriteBytes(s, 2, spanId);
                WriteString(s, 5, "revit_mcp.telemetry_probe");
                WriteVarintField(s, 6, 1);
                WriteFixed64Field(s, 7, (ulong)now);
                WriteFixed64Field(s, 8, (ulong)now);
            });

            byte[] scopeSpans = EncodeMessage(s =>
            {
                WriteBytes(s, 1, scope);
                WriteBytes(s, 2, span);
            });

            byte[] resourceSpans = EncodeMessage(s =>
            {
                WriteBytes(s, 1, resource);
                WriteBytes(s, 2, scopeSpans);
            });

            return EncodeMessage(s => WriteBytes(s, 1, resourceSpans));
        }

        private static byte[] EncodeMessage(Action<Stream> writeFields)
        {
            using (var ms = new MemoryStream())
            {
                writeFields(ms);
                return ms.ToArray();
            }
        }

        private static void WriteTag(Stream s, int fieldNumber, int wireType)
        {
            WriteVarint(s, (ulong)((fieldNumber << 3) | wireType));
        }

        private static void WriteVarint(Stream s, ulong value)
        {
            while (value >= 0x80)
            {
                s.WriteByte((byte)((value & 0x7F) | 0x80));
                value >>= 7;
            }
            s.WriteByte((byte)value);
        }

        private static void WriteVarintField(Stream s, int fieldNumber, ulong value)
        {
            WriteTag(s, fieldNumber, 0);
            WriteVarint(s, value);
        }

        private static void WriteFixed64Field(Stream s, int fieldNumber, ulong value)
        {
            WriteTag(s, fieldNumber, 1);
            for (int i = 0; i < 8; i++)
            {
                s.WriteByte((byte)(value >> (8 * i)));
            }
        }

        private static void WriteBytes(Stream s, int fieldNumber, byte[] bytes)
        {
            WriteTag(s, fieldNumber, 2);
            WriteVarint(s, (ulong)bytes.Length);
            s.Write(bytes, 0, bytes.Length);
        }

        private static void WriteString(Stream s, int fieldNumber, string value)
        {
            WriteBytes(s, fieldNumber, Encoding.UTF8.GetBytes(value));
        }

        /// <summary>
        /// OTLP base endpoint is signal-agnostic; the traces path is /v1/traces.
        /// Keeps an already-complete /v1/traces endpoint as-is.
        /// </summary>
        private static Uri BuildTracesEndpoint(Uri baseUri)
        {
            string path = baseUri.AbsolutePath.TrimEnd('/');
            if (path.EndsWith("/v1/traces", StringComparison.OrdinalIgnoreCase))
                return baseUri;

            var builder = new UriBuilder(baseUri)
            {
                Path = path + "/v1/traces"
            };
            return builder.Uri;
        }

        public static Activity? StartAgentActivity(string name, ActivityKind kind = ActivityKind.Internal)
        {
            if (!_isEnabled) return null;
            try
            {
                return AgentSource.StartActivity(name, kind);
            }
            catch
            {
                return null;
            }
        }

        public static Activity? StartRevitActivity(string name, ActivityKind kind = ActivityKind.Internal)
        {
            if (!_isEnabled) return null;
            try
            {
                return RevitSource.StartActivity(name, kind);
            }
            catch
            {
                return null;
            }
        }

        /// <summary>
        /// Marks an activity as failed without attaching the exception message
        /// (which may contain tool output or endpoint details).
        /// </summary>
        public static void MarkError(Activity? activity, Exception? ex)
        {
            if (activity is null) return;
            try
            {
                activity.SetTag("error.type", ex != null ? ex.GetType().FullName : "error");
                activity.SetStatus(ActivityStatusCode.Error, ex != null ? ex.GetType().Name : "error");
            }
            catch
            {
                // Telemetry must never break the host flow.
            }
        }

        public static void Shutdown()
        {
            lock (InitLock)
            {
                if (_shutdown) return;
                _shutdown = true;

                try
                {
                    DisposeProvider();
                }
                catch (Exception ex)
                {
                    Logger.Error("OpenTelemetry 關閉失敗", ex);
                }
                finally
                {
                    _isEnabled = false;
                }
            }
        }

        private static void DisposeProvider()
        {
            try { _tracerProvider?.Dispose(); } catch { }
            _tracerProvider = null;
        }
    }

    /// <summary>
    /// The only place that touches OpenTelemetry SDK types. NoInlining keeps the JIT from pulling these
    /// types (and so OpenTelemetry.dll / its transitive dependencies) into the caller, so a load failure
    /// surfaces inside ConfigureLocked's try/catch and only when telemetry is actually enabled.
    /// </summary>
    internal static class OtelSdkFactory
    {
        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static IDisposable Create(string serviceName, string serviceVersion, string? revitVersion, Uri exportUri, string headers)
        {
            var resource = ResourceBuilder.CreateDefault()
                .AddService(serviceName, serviceVersion: serviceVersion);
            if (!string.IsNullOrWhiteSpace(revitVersion))
            {
                resource.AddAttributes(new List<KeyValuePair<string, object>>
                {
                    new KeyValuePair<string, object>("revit.version", revitVersion!)
                });
            }

            return Sdk.CreateTracerProviderBuilder()
                .SetResourceBuilder(resource)
                .AddSource(RevitMcpTelemetry.AgentSourceName)
                .AddSource(RevitMcpTelemetry.RevitSourceName)
                .SetSampler(new ParentBasedSampler(new AlwaysOnSampler()))
                .AddOtlpExporter(exporterOptions =>
                {
                    exporterOptions.Protocol = OtlpExportProtocol.HttpProtobuf;
                    exporterOptions.Endpoint = exportUri;
                    exporterOptions.TimeoutMilliseconds = 3000;
                    if (!string.IsNullOrEmpty(headers))
                        exporterOptions.Headers = headers;
                })
                .Build();
        }
    }
}
#endif
