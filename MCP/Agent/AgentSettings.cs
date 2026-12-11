using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using Newtonsoft.Json;
using RevitMCP.Core;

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
        public string Name { get; set; } = "Default";
        public string BaseUrl { get; set; } = "https://api.openai.com/v1";
        public string Model { get; set; } = "gpt-4o-mini";

        /// <summary>以 Windows DPAPI (CurrentUser) 加密後的 Base64 API Key。</summary>
        public string EncryptedApiKey { get; set; } = "";

        public double Temperature { get; set; } = 0.2;
        public int MaxTokens { get; set; } = 4096;

        [JsonIgnore]
        public string ApiKey
        {
            get => DpapiHelper.UnprotectFromBase64(EncryptedApiKey);
            set => EncryptedApiKey = DpapiHelper.ProtectToBase64(value);
        }

        public override string ToString() => $"{Name} ({Model})";
    }

    public class AgentSettings
    {
        public string ActiveProfileName { get; set; } = "OpenAI";

        public List<AgentProviderProfile> Profiles { get; set; } = new List<AgentProviderProfile>();

        /// <summary>Node.js 執行檔路徑（留空則使用 PATH 中的 node）。</summary>
        public string NodePath { get; set; } = "node";

        /// <summary>MCP-Server/build/index.js 路徑（留空則自動偵測）。</summary>
        public string McpServerPath { get; set; } = "";

        public AgentPermissionMode PermissionMode { get; set; } = AgentPermissionMode.ReadAutoWriteConfirm;

        public int MaxSteps { get; set; } = 15;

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
                        Name = "OpenAI",
                        BaseUrl = "https://api.openai.com/v1",
                        Model = "gpt-4o-mini",
                        Temperature = 0.2,
                        MaxTokens = 4096
                    },
                    new AgentProviderProfile
                    {
                        Name = "Gemini (OpenAI 相容)",
                        BaseUrl = "https://generativelanguage.googleapis.com/v1beta/openai",
                        Model = "gemini-2.5-flash",
                        Temperature = 0.2,
                        MaxTokens = 4096
                    },
                    new AgentProviderProfile
                    {
                        Name = "OpenRouter",
                        BaseUrl = "https://openrouter.ai/api/v1",
                        Model = "anthropic/claude-sonnet-4",
                        Temperature = 0.2,
                        MaxTokens = 4096
                    },
                    new AgentProviderProfile
                    {
                        Name = "Ollama (本機)",
                        BaseUrl = "http://localhost:11434/v1",
                        Model = "qwen2.5:14b",
                        Temperature = 0.2,
                        MaxTokens = 4096
                    }
                };
            }

            if (string.IsNullOrWhiteSpace(ActiveProfileName))
                ActiveProfileName = Profiles[0].Name;
            if (MaxSteps < 1 || MaxSteps > 50)
                MaxSteps = 15;
            if (MaxLoadedTools < 3 || MaxLoadedTools > 60)
                MaxLoadedTools = 20;
            if (string.IsNullOrWhiteSpace(NodePath))
                NodePath = "node";
        }
    }

    public static class AgentSettingsStore
    {
        private static readonly string SettingsDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "RevitMCP");

        public static readonly string SettingsPath = Path.Combine(SettingsDir, "agent-settings.json");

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
        /// 1. 使用者設定路徑
        /// 2. 環境變數 REVIT_MCP_SERVER_PATH
        /// 3. 從 RevitMCP.dll 所在目錄往上掃描（支援開發目錄與部署目錄）
        /// 4. %APPDATA%\RevitMCP\MCP-Server\build\index.js
        /// </summary>
        public static string ResolveMcpServerPath(AgentSettings settings)
        {
            if (settings != null && !string.IsNullOrWhiteSpace(settings.McpServerPath))
            {
                string expanded = Environment.ExpandEnvironmentVariables(settings.McpServerPath.Trim());
                if (File.Exists(expanded))
                    return expanded;
            }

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
