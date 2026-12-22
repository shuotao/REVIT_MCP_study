using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using Newtonsoft.Json;
using RevitMCP.Core;
using RevitMCP.Telemetry;

namespace RevitMCP.Agent
{
    public enum AgentPermissionMode
    {
        /// <summary>唯讀工具自動執行，寫入／破壞性工具需使用者點擊確認。</summary>
        ReadAutoWriteConfirm = 0,

        /// <summary>所有工具自動執行（不彈確認）。</summary>
        AutoAll = 1,

        /// <summary>所有 MCP 工具執行前皆需確認。</summary>
        ConfirmAll = 2
    }

    public class AgentProviderProfile
    {
        public string Name { get; set; } = "預設";
        public string BaseUrl { get; set; } = "";
        public string Model { get; set; } = "";

        /// <summary>以 Windows DPAPI (CurrentUser) 加密後的 Base64 API Key。</summary>
        public string EncryptedApiKey { get; set; } = "";

        /// <summary>從端點 /models 偵測到的上下文視窗大小（token 數，若 API 未提供則為 null）。</summary>
        public int? ContextWindow { get; set; }

        /// <summary>從端點 /models 偵測到的最大輸出 token（若 API 未提供則為 null）。</summary>
        public int? MaxOutputTokens { get; set; }

        public double Temperature { get; set; } = 0.2;
        public int MaxTokens { get; set; } = 4096;

        [JsonIgnore]
        public string ApiKey
        {
            get => DpapiHelper.UnprotectFromBase64(EncryptedApiKey);
            set => EncryptedApiKey = DpapiHelper.ProtectToBase64(value);
        }

        [JsonIgnore]
        public bool IsConfigured => !string.IsNullOrWhiteSpace(BaseUrl) && !string.IsNullOrWhiteSpace(Model);

        public override string ToString()
        {
            if (string.IsNullOrWhiteSpace(Model))
                return $"{Name}（尚未設定模型）";
            return ContextWindow.HasValue
                ? $"{Name} · {Model} ({FormatTokens(ContextWindow.Value)})"
                : $"{Name} · {Model}";
        }

        public static string FormatTokens(int tokens)
        {
            if (tokens >= 1000000) return $"{tokens / 1000000.0:0.#}M";
            if (tokens >= 1000) return $"{tokens / 1000.0:0.#}k";
            return tokens.ToString();
        }
    }

    public class AgentTelemetrySettings
    {
        public bool Enabled { get; set; } = false;

        /// <summary>以 Windows DPAPI (CurrentUser) 加密後的 Base64 OTLP/HTTP 端點。</summary>
        public string EncryptedEndpoint { get; set; } = "";

        /// <summary>以 Windows DPAPI (CurrentUser) 加密後的 Base64 權杖。</summary>
        public string EncryptedToken { get; set; } = "";

        public string ServiceName { get; set; } = "revit-mcp-addin";
        public string HeaderName { get; set; } = "Authorization";

        [JsonIgnore]
        public string Endpoint
        {
            get => DpapiHelper.UnprotectFromBase64(EncryptedEndpoint);
            set => EncryptedEndpoint = DpapiHelper.ProtectToBase64(value);
        }

        [JsonIgnore]
        public string Token
        {
            get => DpapiHelper.UnprotectFromBase64(EncryptedToken);
            set => EncryptedToken = DpapiHelper.ProtectToBase64(value);
        }

        public RevitMcpTelemetryOptions ToOptions()
        {
            return new RevitMcpTelemetryOptions
            {
                Enabled = Enabled,
                Endpoint = Endpoint,
                ServiceName = ServiceName,
                HeaderName = HeaderName,
                Token = Token
            };
        }
    }

    public class AgentSettings
    {
        public string ActiveProfileName { get; set; } = "預設";

        public List<AgentProviderProfile> Profiles { get; set; } = new List<AgentProviderProfile>();

        public AgentTelemetrySettings Telemetry { get; set; } = new AgentTelemetrySettings();

        /// <summary>Node.js 執行檔路徑（留空則使用 PATH 中的 node）。</summary>
        public string NodePath { get; set; } = "node";

        /// <summary>MCP-Server/build/index.js 路徑（留空則自動偵測）。</summary>
        public string McpServerPath { get; set; } = "";

        /// <summary>YOLO 模式：開啟時所有 MCP 工具自動執行；關閉時所有 MCP 工具一律詢問確認。</summary>
        public bool YoloMode { get; set; } = false;

        public int MaxLoadedTools { get; set; } = 20;

        public AgentProviderProfile GetActiveProfile()
        {
            EnsureDefaults();
            return Profiles.FirstOrDefault(p => string.Equals(p.Name, ActiveProfileName, StringComparison.OrdinalIgnoreCase))
                   ?? Profiles[0];
        }

        public void EnsureDefaults()
        {
            if (Profiles == null || Profiles.Count == 0)
            {
                Profiles = new List<AgentProviderProfile>
                {
                    new AgentProviderProfile
                    {
                        Name = "預設",
                        BaseUrl = "",
                        Model = "",
                        Temperature = 0.2,
                        MaxTokens = 4096
                    }
                };
            }

            if (string.IsNullOrWhiteSpace(ActiveProfileName))
                ActiveProfileName = Profiles[0].Name;
            if (MaxLoadedTools < 3 || MaxLoadedTools > 60)
                MaxLoadedTools = 20;
            if (string.IsNullOrWhiteSpace(NodePath))
                NodePath = "node";
            if (Telemetry == null)
                Telemetry = new AgentTelemetrySettings();
            if (string.IsNullOrWhiteSpace(Telemetry.ServiceName))
                Telemetry.ServiceName = "revit-mcp-addin";
            if (string.IsNullOrWhiteSpace(Telemetry.HeaderName))
                Telemetry.HeaderName = "Authorization";
        }
    }

    public static class AgentSettingsStore
    {
        private static readonly string SettingsDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "RevitMCP");

        public static readonly string SettingsPath = Path.Combine(SettingsDir, "agent-settings.json");
        public static readonly string RuntimeManifestPath = Path.Combine(SettingsDir, "mcp-runtime.json");

        public static AgentSettings Load()
        {
            try
            {
                if (File.Exists(SettingsPath))
                {
                    string json = File.ReadAllText(SettingsPath, Encoding.UTF8);
                    var settings = JsonConvert.DeserializeObject<AgentSettings>(json) ?? new AgentSettings();
                    settings.EnsureDefaults();
                    return settings;
                }
            }
            catch (Exception ex)
            {
                Logger.Error($"讀取 Agent 設定失敗，改用預設值: {ex.Message}");
            }

            var fallback = new AgentSettings();
            fallback.EnsureDefaults();
            return fallback;
        }

        public static void Save(AgentSettings settings)
        {
            if (settings == null) return;
            settings.EnsureDefaults();

            if (!Directory.Exists(SettingsDir))
                Directory.CreateDirectory(SettingsDir);

            string json = JsonConvert.SerializeObject(settings, Formatting.Indented);
            File.WriteAllText(SettingsPath, json, Encoding.UTF8);
        }

        /// <summary>
        /// 依序嘗試找出 MCP-Server/build/index.js：
        /// 1. 使用者手動覆寫路徑（進階設定）
        /// 2. install-addon.ps1 部署時寫入的 %APPDATA%\RevitMCP\mcp-runtime.json
        /// 3. 環境變數 REVIT_MCP_SERVER_PATH
        /// 4. 從 RevitMCP.dll 所在目錄往上掃描（支援開發目錄與部署目錄）
        /// 5. %APPDATA%\RevitMCP\MCP-Server\build\index.js
        /// </summary>
        public static string ResolveMcpServerPath(AgentSettings settings)
        {
            if (settings != null && !string.IsNullOrWhiteSpace(settings.McpServerPath))
            {
                string expanded = Environment.ExpandEnvironmentVariables(settings.McpServerPath.Trim());
                if (File.Exists(expanded))
                    return expanded;
            }

            try
            {
                if (File.Exists(RuntimeManifestPath))
                {
                    string runtimeJson = File.ReadAllText(RuntimeManifestPath, Encoding.UTF8);
                    var obj = Newtonsoft.Json.Linq.JObject.Parse(runtimeJson);
                    string registered = obj["mcpServerPath"]?.ToString();
                    if (!string.IsNullOrWhiteSpace(registered) && File.Exists(registered))
                        return registered;
                }
            }
            catch { }

            string envPath = Environment.GetEnvironmentVariable("REVIT_MCP_SERVER_PATH");
            if (!string.IsNullOrWhiteSpace(envPath) && File.Exists(envPath))
                return envPath;

            var candidates = new List<string>();
            try
            {
                string asmDir = Path.GetDirectoryName(Assembly.GetExecutingAssembly().Location);
                DirectoryInfo dir = string.IsNullOrEmpty(asmDir) ? null : new DirectoryInfo(asmDir);
                for (int i = 0; i < 6 && dir != null; i++)
                {
                    candidates.Add(Path.Combine(dir.FullName, "MCP-Server", "build", "index.js"));
                    candidates.Add(Path.Combine(dir.FullName, "build", "index.js"));
                    dir = dir.Parent;
                }
            }
            catch { }

            candidates.Add(Path.Combine(SettingsDir, "MCP-Server", "build", "index.js"));
            candidates.Add(Path.Combine(SettingsDir, "mcp-server", "build", "index.js"));

            foreach (string path in candidates.Distinct(StringComparer.OrdinalIgnoreCase))
            {
                if (File.Exists(path))
                    return path;
            }

            return settings?.McpServerPath ?? "";
        }

        /// <summary>
        /// 推導專案根目錄（用於載入 domain/*.md 與 .claude/skills/*/SKILL.md）。
        /// </summary>
        public static string ResolveProjectRoot(AgentSettings settings)
        {
            try
            {
                if (File.Exists(RuntimeManifestPath))
                {
                    string runtimeJson = File.ReadAllText(RuntimeManifestPath, Encoding.UTF8);
                    var obj = Newtonsoft.Json.Linq.JObject.Parse(runtimeJson);
                    string registeredRoot = obj["projectRoot"]?.ToString();
                    if (!string.IsNullOrWhiteSpace(registeredRoot) && Directory.Exists(registeredRoot))
                        return registeredRoot;
                }
            }
            catch { }

            string mcpEntry = ResolveMcpServerPath(settings);
            if (!string.IsNullOrWhiteSpace(mcpEntry) && File.Exists(mcpEntry))
            {
                try
                {
                    DirectoryInfo dir = new FileInfo(mcpEntry).Directory;
                    for (int i = 0; i < 5 && dir != null; i++)
                    {
                        if (Directory.Exists(Path.Combine(dir.FullName, "domain")) ||
                            Directory.Exists(Path.Combine(dir.FullName, ".claude", "skills")))
                        {
                            return dir.FullName;
                        }
                        dir = dir.Parent;
                    }
                }
                catch { }
            }

            return "";
        }
    }

    /// <summary>
    /// 透過原生 Windows DPAPI (crypt32.dll) 加解密 API Key，
    /// 同時支援 .NET Framework 4.8 (Revit 2022-2024) 與 .NET 8 (Revit 2025-2027) 且不需額外 NuGet 套件。
    /// </summary>
    internal static class DpapiHelper
    {
        private const int CryptProtectUiForbidden = 0x1;

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct DataBlob
        {
            public int cbData;
            public IntPtr pbData;
        }

        [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern bool CryptProtectData(
            ref DataBlob pDataIn,
            string szDataDescr,
            IntPtr pOptionalEntropy,
            IntPtr pvReserved,
            IntPtr pPromptStruct,
            int dwFlags,
            out DataBlob pDataOut);

        [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern bool CryptUnprotectData(
            ref DataBlob pDataIn,
            IntPtr ppszDataDescr,
            IntPtr pOptionalEntropy,
            IntPtr pvReserved,
            IntPtr pPromptStruct,
            int dwFlags,
            out DataBlob pDataOut);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern IntPtr LocalFree(IntPtr hMem);

        public static string ProtectToBase64(string plainText)
        {
            if (string.IsNullOrEmpty(plainText))
                return "";

            byte[] plainBytes = Encoding.UTF8.GetBytes(plainText);
            DataBlob inBlob = default;
            DataBlob outBlob = default;
            try
            {
                inBlob.cbData = plainBytes.Length;
                inBlob.pbData = Marshal.AllocHGlobal(plainBytes.Length);
                Marshal.Copy(plainBytes, 0, inBlob.pbData, plainBytes.Length);

                if (!CryptProtectData(ref inBlob, "RevitMCP.Agent", IntPtr.Zero, IntPtr.Zero, IntPtr.Zero,
                    CryptProtectUiForbidden, out outBlob))
                {
                    return "";
                }

                byte[] encrypted = new byte[outBlob.cbData];
                Marshal.Copy(outBlob.pbData, encrypted, 0, outBlob.cbData);
                return Convert.ToBase64String(encrypted);
            }
            catch
            {
                return "";
            }
            finally
            {
                if (inBlob.pbData != IntPtr.Zero) Marshal.FreeHGlobal(inBlob.pbData);
                if (outBlob.pbData != IntPtr.Zero) LocalFree(outBlob.pbData);
            }
        }

        public static string UnprotectFromBase64(string encryptedBase64)
        {
            if (string.IsNullOrWhiteSpace(encryptedBase64))
                return "";

            byte[] encrypted;
            try
            {
                encrypted = Convert.FromBase64String(encryptedBase64);
            }
            catch
            {
                return "";
            }

            DataBlob inBlob = default;
            DataBlob outBlob = default;
            try
            {
                inBlob.cbData = encrypted.Length;
                inBlob.pbData = Marshal.AllocHGlobal(encrypted.Length);
                Marshal.Copy(encrypted, 0, inBlob.pbData, encrypted.Length);

                if (!CryptUnprotectData(ref inBlob, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero,
                    CryptProtectUiForbidden, out outBlob))
                {
                    return "";
                }

                byte[] plainBytes = new byte[outBlob.cbData];
                Marshal.Copy(outBlob.pbData, plainBytes, 0, outBlob.cbData);
                return Encoding.UTF8.GetString(plainBytes);
            }
            catch
            {
                return "";
            }
            finally
            {
                if (inBlob.pbData != IntPtr.Zero) Marshal.FreeHGlobal(inBlob.pbData);
                if (outBlob.pbData != IntPtr.Zero) LocalFree(outBlob.pbData);
            }
        }
    }
}
