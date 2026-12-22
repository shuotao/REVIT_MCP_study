using System;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using RevitMCP.Configuration;
using RevitMCP.Core;

namespace RevitMCP.UI
{
    /// <summary>
    /// 「MCP 設定」視窗（取代原本只能看不能改的 TaskDialog）。
    ///
    /// 與相機管理、AI 助手兩個停靠面板共用 <see cref="CameraManagerTheme"/>，三個介面看起來是同一套。
    /// 內容分三張卡：
    ///   1. 服務狀態：服務是否在跑、主機與埠號、目前握有連線鎖的客戶端（唯讀；埠號必須與所有
    ///      client 設定範本一致，見 CLAUDE.md Deployment Rules，所以這裡不提供修改）。
    ///   2. 連線與日誌：切換/釋放連線、開啟即時日誌、開啟設定檔資料夾。
    ///   3. 實驗性功能：是否顯示未經實機驗證的收編介面（儲存後立即顯示／隱藏「MCP 實驗性」面板）。
    /// 只有第 3 張卡的值會寫回 config.json。
    /// </summary>
    internal sealed class McpSettingsWindow : Window
    {
        private readonly CheckBox _experimentalBox;
        private readonly TextBlock _statusText;
        private readonly bool _experimentalAtOpen;

        public McpSettingsWindow()
        {
            ServiceSettings settings = ConfigManager.Instance.Settings;
            _experimentalAtOpen = settings.EnableExperimentalFeatures;

            Title = "Revit MCP 設定";
            Width = 480;
            SizeToContent = SizeToContent.Height;
            ResizeMode = ResizeMode.NoResize;
            WindowStartupLocation = WindowStartupLocation.CenterOwner;
            Background = CameraManagerTheme.Background;
            FontFamily = CameraManagerTheme.UiFont;
            FontSize = CameraManagerTheme.BodyFontSize;
            ShowInTaskbar = false;

            var root = new StackPanel { Margin = new Thickness(12), Background = CameraManagerTheme.Background };

            // ── 1. 服務狀態 ──
            var status = new StackPanel { Background = CameraManagerTheme.Surface };
            status.Children.Add(CameraManagerTheme.SectionTitle("1. 服務狀態"));
            _statusText = new TextBlock
            {
                Foreground = CameraManagerTheme.Text,
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 4, 0, 4)
            };
            status.Children.Add(_statusText);
            status.Children.Add(CameraManagerTheme.Caption(
                $"設定檔：{ConfigFolder}\\config.json"));
            root.Children.Add(CameraManagerTheme.CardWrap(status));

            // ── 2. 連線與日誌 ──
            var conn = new StackPanel { Background = CameraManagerTheme.Surface };
            conn.Children.Add(CameraManagerTheme.SectionTitle("2. 連線與日誌"));
            var row = new WrapPanel { Margin = new Thickness(0, 4, 0, 4), Background = CameraManagerTheme.Surface };
            Button switchBtn = CameraManagerTheme.SecondaryButton("切換／釋放連線");
            switchBtn.Click += (s, e) => OnSwitchConnection();
            Button logBtn = CameraManagerTheme.SecondaryButton("開啟即時日誌");
            // 本視窗是 ShowDialog（強制回應）：開著它時，已經開啟的日誌視窗會被停用、無法操作。
            // 所以先關掉設定視窗再開日誌。
            logBtn.Click += (s, e) => { Close(); LogViewerWindow.ShowWindow(); };
            Button folderBtn = CameraManagerTheme.SecondaryButton("開啟設定資料夾");
            folderBtn.Click += (s, e) => OpenConfigFolder();
            foreach (Button b in new[] { switchBtn, logBtn, folderBtn })
            {
                b.Margin = new Thickness(0, 0, 8, 6);
                row.Children.Add(b);
            }
            conn.Children.Add(row);
            conn.Children.Add(CameraManagerTheme.Caption(
                "同一時間只允許一個 AI 客戶端連線。釋放後由下一個重新連線的客戶端取得連線，無法指定是哪一個。"));
            root.Children.Add(CameraManagerTheme.CardWrap(conn));

            // ── 3. 實驗性功能 ──
            var exp = new StackPanel { Background = CameraManagerTheme.Surface };
            exp.Children.Add(CameraManagerTheme.SectionTitle("3. 實驗性功能"));
            _experimentalBox = new CheckBox
            {
                Content = "在功能區顯示實驗性功能（未經 Revit 實機驗證）",
                IsChecked = settings.EnableExperimentalFeatures,
                Foreground = CameraManagerTheme.Text,
                Margin = new Thickness(0, 4, 0, 6)
            };
            exp.Children.Add(_experimentalBox);
            exp.Children.Add(CameraManagerTheme.Caption(
                "實驗性功能是從社群 fork 收編、只經過編譯與離線檢查、尚未在 Revit 實機驗證的介面。" +
                "建議先在不會存檔的測試模型上使用。AI 端的實驗性 MCP 工具另需在 MCP 客戶端設定 " +
                "環境變數 REVIT_MCP_EXPERIMENTAL=1，兩者互不影響。"));
            if (RevitMCP.Application.ExperimentalPanel == null)
            {
                exp.Children.Add(CameraManagerTheme.Caption(
                    "目前這個版本沒有實驗性的功能區按鈕；勾選後只會記住設定，等有新的實驗性按鈕時才會出現。"));
            }
            root.Children.Add(CameraManagerTheme.CardWrap(exp));

            // ── 底部 ──
            var footer = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                HorizontalAlignment = HorizontalAlignment.Right,
                Margin = new Thickness(0, 10, 0, 0),
                Background = CameraManagerTheme.Background
            };
            Button closeBtn = CameraManagerTheme.SecondaryButton("取消");
            closeBtn.Click += (s, e) => Close();
            Button saveBtn = CameraManagerTheme.PrimaryButton("儲存");
            saveBtn.Margin = new Thickness(8, 0, 0, 0);
            saveBtn.Click += (s, e) => OnSave();
            footer.Children.Add(closeBtn);
            footer.Children.Add(saveBtn);
            root.Children.Add(footer);

            Content = root;
            RefreshStatus();
        }

        private static string ConfigFolder => Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "RevitMCP");

        private void RefreshStatus()
        {
            ServiceSettings settings = ConfigManager.Instance.Settings;
            SocketService svc = RevitMCP.Application.SocketService;
            bool running = svc?.IsRunning == true;

            string text =
                $"MCP 服務：{(running ? "執行中" : "已停止")}\n" +
                $"監聽位址：{settings.Host}:{settings.Port}";

            if (running)
            {
                var (locked, clientName, remote, sinceUtc) = svc.GetStatusSnapshot();
                string client = string.IsNullOrEmpty(clientName)
                    ? (remote ?? "—")
                    : clientName + " (" + (remote ?? "?") + ")";
                text +=
                    $"\n連線狀態：{(locked ? "已有客戶端連線" : "閒置，等待連入")}" +
                    $"\n目前客戶端：{client}" +
                    $"\n連線時間：{(sinceUtc.HasValue ? sinceUtc.Value.ToLocalTime().ToString() : "—")}";
            }
            _statusText.Text = text;
        }

        private void OnSwitchConnection()
        {
            SocketService svc = RevitMCP.Application.SocketService;
            if (svc == null || !svc.IsRunning)
            {
                MessageBox.Show(this, "MCP 服務尚未啟動。", "切換／釋放連線", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }
            var (released, prev) = svc.SwitchConnection();
            MessageBox.Show(this,
                released
                    ? $"已釋放連線（原客戶端 {prev}）。下一個重新連線的客戶端將取得連線。"
                    : "目前沒有已鎖定的連線。下一個連入的客戶端會直接取得連線。",
                "切換／釋放連線", MessageBoxButton.OK, MessageBoxImage.Information);
            RefreshStatus();
        }

        private static void OpenConfigFolder()
        {
            try
            {
                Directory.CreateDirectory(ConfigFolder);
                Process.Start(new ProcessStartInfo("explorer.exe", "\"" + ConfigFolder + "\"") { UseShellExecute = true });
            }
            catch (Exception ex)
            {
                Logger.Error("開啟設定資料夾失敗", ex);
            }
        }

        private void OnSave()
        {
            bool newValue = _experimentalBox.IsChecked == true;
            var settings = ConfigManager.Instance.Settings;
            bool previous = settings.EnableExperimentalFeatures;
            settings.EnableExperimentalFeatures = newValue;
            try
            {
                ConfigManager.Instance.SaveSettings();
            }
            catch (Exception ex)
            {
                // 存檔失敗就把記憶體裡的值還原，避免與 config.json 不一致；視窗保持開啟讓使用者知道沒存成。
                settings.EnableExperimentalFeatures = previous;
                Logger.Error($"儲存 MCP 設定失敗: {ex.Message}");
                MessageBox.Show(this, $"設定沒有儲存成功：{ex.Message}", "Revit MCP 設定",
                    MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            // 面板是啟動時預先建立的，這裡直接切換可見性（本視窗由 IExternalCommand 開啟，在 UI 執行緒上）。
            if (newValue != _experimentalAtOpen && RevitMCP.Application.ExperimentalPanel != null)
            {
                RevitMCP.Application.ExperimentalPanel.Visible = newValue;
            }
            Close();
        }
    }
}
