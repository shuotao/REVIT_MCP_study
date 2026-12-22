using System;

namespace RevitMCP.Configuration
{
    /// <summary>
    /// MCP 服務設定
    /// </summary>
    [Serializable]
    public class ServiceSettings
    {
        /// <summary>
        /// 設定檔格式版本（用於偵測舊版設定檔並自動修正）
        /// </summary>
        public int ConfigVersion { get; set; } = 2;

        /// <summary>
        /// 目前設定檔格式版本號
        /// </summary>
        public static int CurrentConfigVersion => 2;

        /// <summary>
        /// 預設 WebSocket 埠號
        /// </summary>
        public const int DefaultPort = 8964;

        /// <summary>
        /// WebSocket 伺服器主機位址
        /// </summary>
        public string Host { get; set; } = "localhost";

        /// <summary>
        /// WebSocket 伺服器埠號
        /// </summary>
        public int Port { get; set; } = DefaultPort;

        /// <summary>
        /// 是否啟用 MCP 服務
        /// </summary>
        public bool IsEnabled { get; set; } = false;

        /// <summary>
        /// 自動重連間隔（毫秒）
        /// </summary>
        public int ReconnectInterval { get; set; } = 5000;

        /// <summary>
        /// 命令執行逾時時間（毫秒）
        /// </summary>
        public int CommandTimeout { get; set; } = 30000;

        /// <summary>
        /// 是否啟用連線獨佔鎖：已鎖定時拒絕新連線 (409)，避免多個 client 互相搶走連線。
        /// 逃生旗標，關閉後回退成舊行為 (新連線直接覆蓋)。
        /// </summary>
        public bool ExclusiveLock { get; set; } = true;

        /// <summary>
        /// 是否顯示實驗性功能的功能區按鈕（從 fork 收編、尚未經 Revit 實機驗證的介面）。
        /// 預設關閉；在「MCP 設定」視窗勾選後立即顯示（面板啟動時已預先建立）。只管 Revit 端的按鈕——
        /// AI 端的實驗性 MCP 工具另由 MCP client 設定的環境變數 REVIT_MCP_EXPERIMENTAL=1 控制。
        /// </summary>
        public bool EnableExperimentalFeatures { get; set; } = false;

        /// <summary>
        /// 相機管理停靠面板的本機設定（人視高預設值等）。只存本機，不隨 .rvt 走。
        /// </summary>
        public RevitMCP.Core.CameraManagerSettings CameraManager { get; set; } = new RevitMCP.Core.CameraManagerSettings();

        /// <summary>
        /// 驗證並修正設定值。回傳 true 表示有修正（需存檔）。
        /// </summary>
        public bool ValidateAndFix()
        {
            bool changed = false;

            // 偵測舊版設定檔（沒有 ConfigVersion 欄位時反序列化為 0）
            if (ConfigVersion < CurrentConfigVersion)
            {
                // 舊版設定檔：強制將 Port 修正為預設值
                Port = DefaultPort;
                ConfigVersion = CurrentConfigVersion;
                changed = true;
            }

            // Port 合法範圍檢查
            if (Port < 1024 || Port > 65535)
            {
                Port = DefaultPort;
                changed = true;
            }

            // 相機管理：室外範圍半徑（m）超出 [5, 1000] 或非有限值 → 回預設 60 m
            if (CameraManager == null)
            {
                CameraManager = new RevitMCP.Core.CameraManagerSettings();
                changed = true;
            }
            else
            {
                double r = CameraManager.OutdoorRadiusM;
                if (double.IsNaN(r) || double.IsInfinity(r) ||
                    r < RevitMCP.Core.CameraManagerSettings.MinOutdoorRadiusM || r > RevitMCP.Core.CameraManagerSettings.MaxOutdoorRadiusM)
                {
                    CameraManager.OutdoorRadiusM = RevitMCP.Core.CameraManagerSettings.DefaultOutdoorRadiusM;
                    changed = true;
                }
            }

            return changed;
        }
    }
}
