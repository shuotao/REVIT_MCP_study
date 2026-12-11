using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;
using RevitMCP.Agent;

using WpfControl = System.Windows.Controls.Control;
using WpfGrid = System.Windows.Controls.Grid;

namespace RevitMCP.UI
{
    /// <summary>
    /// 內建 AI Agent 設定視窗（純 code-behind WPF，支援多組 OpenAI-compatible Profile 與 MCP 路徑設定）。
    /// </summary>
    internal class AgentSettingsWindow : Window
    {
        private readonly AgentSettings _working;
        private readonly ComboBox _profileCombo;
        private readonly TextBox _nameBox;
        private readonly TextBox _baseUrlBox;
        private readonly TextBox _modelBox;
        private readonly PasswordBox _apiKeyBox;
        private readonly TextBox _tempBox;
        private readonly TextBox _maxTokensBox;

        private readonly TextBox _nodePathBox;
        private readonly TextBox _mcpServerPathBox;
        private readonly ComboBox _permCombo;
        private readonly TextBox _maxStepsBox;
        private readonly TextBox _maxLoadedToolsBox;

        private AgentProviderProfile _currentProfile;
        private bool _suppressSelection;

        public AgentSettings ResultSettings { get; private set; }

        public AgentSettingsWindow(AgentSettings source)
        {
            _working = CloneSettings(source);
            _working.EnsureDefaults();

            Title = "Revit MCP AI 助手設定";
            Width = 540;
            Height = 610;
            MinWidth = 480;
            MinHeight = 520;
            WindowStartupLocation = WindowStartupLocation.CenterScreen;
            Background = CameraManagerTheme.Background;
            FontFamily = CameraManagerTheme.UiFont;
            FontSize = CameraManagerTheme.BodyFontSize;

            var root = new DockPanel { Margin = new Thickness(12), Background = CameraManagerTheme.Background };

            // 底部按鈕列
            var footer = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                HorizontalAlignment = HorizontalAlignment.Right,
                Margin = new Thickness(0, 10, 0, 0)
            };
            var cancelBtn = MakeButton("取消", false);
            cancelBtn.Click += (s, e) => { DialogResult = false; Close(); };
            var saveBtn = MakeButton("儲存設定", true);
            saveBtn.Margin = new Thickness(8, 0, 0, 0);
            saveBtn.Click += OnSaveClick;
            footer.Children.Add(cancelBtn);
            footer.Children.Add(saveBtn);
            DockPanel.SetDock(footer, Dock.Bottom);
            root.Children.Add(footer);

            var scroll = new ScrollViewer
            {
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                Background = CameraManagerTheme.Background
            };
            var body = new StackPanel { Background = CameraManagerTheme.Background };
            scroll.Content = body;
            root.Children.Add(scroll);

            // ── 區塊 1：LLM Provider Profile ──
            var providerStack = new StackPanel();
            providerStack.Children.Add(CameraManagerTheme.SectionTitle("1. LLM 端點設定（OpenAI 相容 API）"));

            var profileBar = new DockPanel { Margin = new Thickness(0, 4, 0, 8) };
            var delBtn = MakeButton("刪除", false);
            delBtn.Margin = new Thickness(6, 0, 0, 0);
            delBtn.Click += OnDeleteProfileClick;
            DockPanel.SetDock(delBtn, Dock.Right);
            profileBar.Children.Add(delBtn);

            var addBtn = MakeButton("新增", false);
            addBtn.Margin = new Thickness(6, 0, 0, 0);
            addBtn.Click += OnAddProfileClick;
            DockPanel.SetDock(addBtn, Dock.Right);
            profileBar.Children.Add(addBtn);

            _profileCombo = new ComboBox { Height = 28 };
            _profileCombo.SelectionChanged += OnProfileSelectionChanged;
            profileBar.Children.Add(_profileCombo);
            providerStack.Children.Add(profileBar);

            _nameBox = MakeTextBox();
            _baseUrlBox = MakeTextBox();
            _modelBox = MakeTextBox();
            _apiKeyBox = new PasswordBox
            {
                Height = 28,
                Padding = new Thickness(6, 4, 6, 4),
                Background = CameraManagerTheme.Surface,
                BorderBrush = CameraManagerTheme.BorderBrush
            };
            _tempBox = MakeTextBox();
            _maxTokensBox = MakeTextBox();

            providerStack.Children.Add(MakeField("Profile 名稱", _nameBox));
            providerStack.Children.Add(MakeField("Base URL（例：https://api.openai.com/v1 或 http://localhost:11434/v1）", _baseUrlBox));
            providerStack.Children.Add(MakeField("Model 名稱（例：gpt-4o-mini、gemini-2.5-flash、qwen2.5:14b）", _modelBox));
            providerStack.Children.Add(MakeField("API Key（Windows DPAPI 加密存檔，本機 Ollama 可留空）", _apiKeyBox));

            var numGrid = new WpfGrid { Margin = new Thickness(0, 0, 0, 4) };
            numGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            numGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(10) });
            numGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            var tempField = MakeField("Temperature (0~2)", _tempBox);
            var maxTokField = MakeField("Max Tokens", _maxTokensBox);
            WpfGrid.SetColumn(tempField, 0);
            WpfGrid.SetColumn(maxTokField, 2);
            numGrid.Children.Add(tempField);
            numGrid.Children.Add(maxTokField);
            providerStack.Children.Add(numGrid);

            body.Children.Add(CameraManagerTheme.CardWrap(providerStack));

            // ── 區塊 2：MCP Server 與安全設定 ──
            var mcpStack = new StackPanel();
            mcpStack.Children.Add(CameraManagerTheme.SectionTitle("2. MCP Server 與安全控制"));

            _nodePathBox = MakeTextBox();
            _nodePathBox.Text = _working.NodePath ?? "node";
            mcpStack.Children.Add(MakeField("Node.js 執行檔（預設 node）", _nodePathBox));

            var mcpPathRow = new DockPanel();
            var browseBtn = MakeButton("瀏覽…", false);
            browseBtn.Margin = new Thickness(6, 0, 0, 0);
            browseBtn.Click += OnBrowseMcpServerClick;
            DockPanel.SetDock(browseBtn, Dock.Right);
            mcpPathRow.Children.Add(browseBtn);

            _mcpServerPathBox = MakeTextBox();
            _mcpServerPathBox.Text = _working.McpServerPath ?? "";
            mcpPathRow.Children.Add(_mcpServerPathBox);

            string detected = AgentSettingsStore.ResolveMcpServerPath(_working);
            string detectedHint = string.IsNullOrEmpty(detected) ? "（尚未自動偵測到，請手動指定）" : $"自動偵測：{detected}";
            mcpStack.Children.Add(MakeField($"MCP-Server/build/index.js 路徑（留空則自動偵測）\n{detectedHint}", mcpPathRow));

            _permCombo = new ComboBox { Height = 28 };
            _permCombo.Items.Add("查詢自動執行，寫入／刪除前確認（推薦）");
            _permCombo.Items.Add("全部工具自動執行");
            _permCombo.Items.Add("所有工具執行前皆確認");
            _permCombo.SelectedIndex = (int)_working.PermissionMode;
            mcpStack.Children.Add(MakeField("工具執行權限模式", _permCombo));

            var limitGrid = new WpfGrid();
            limitGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            limitGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(10) });
            limitGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

            _maxStepsBox = MakeTextBox();
            _maxStepsBox.Text = _working.MaxSteps.ToString(CultureInfo.InvariantCulture);
            _maxLoadedToolsBox = MakeTextBox();
            _maxLoadedToolsBox.Text = _working.MaxLoadedTools.ToString(CultureInfo.InvariantCulture);

            var stepsField = MakeField("單輪最大呼叫步數 (1~50)", _maxStepsBox);
            var toolsField = MakeField("隨需載入工具上限 (3~60)", _maxLoadedToolsBox);
            WpfGrid.SetColumn(stepsField, 0);
            WpfGrid.SetColumn(toolsField, 2);
            limitGrid.Children.Add(stepsField);
            limitGrid.Children.Add(toolsField);
            mcpStack.Children.Add(limitGrid);

            body.Children.Add(CameraManagerTheme.CardWrap(mcpStack));

            Content = root;

            RefreshProfileCombo(_working.GetActiveProfile());
        }

        private void RefreshProfileCombo(AgentProviderProfile select)
        {
            _suppressSelection = true;
            _profileCombo.Items.Clear();
            foreach (var p in _working.Profiles)
                _profileCombo.Items.Add(p);

            int idx = _working.Profiles.IndexOf(select);
            if (idx < 0) idx = 0;
            _profileCombo.SelectedIndex = idx;
            _suppressSelection = false;
            BindProfileToFields(_working.Profiles[idx]);
        }

        private void OnProfileSelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_suppressSelection) return;
            CommitFieldsToCurrentProfile();
            if (_profileCombo.SelectedItem is AgentProviderProfile selected)
                BindProfileToFields(selected);
        }

        private void BindProfileToFields(AgentProviderProfile profile)
        {
            _currentProfile = profile;
            _nameBox.Text = profile.Name ?? "";
            _baseUrlBox.Text = profile.BaseUrl ?? "";
            _modelBox.Text = profile.Model ?? "";
            _apiKeyBox.Password = profile.ApiKey ?? "";
            _tempBox.Text = profile.Temperature.ToString("0.##", CultureInfo.InvariantCulture);
            _maxTokensBox.Text = profile.MaxTokens.ToString(CultureInfo.InvariantCulture);
        }

        private void CommitFieldsToCurrentProfile()
        {
            if (_currentProfile == null) return;
            string name = _nameBox.Text?.Trim();
            if (!string.IsNullOrEmpty(name))
                _currentProfile.Name = name;
            _currentProfile.BaseUrl = _baseUrlBox.Text?.Trim() ?? "";
            _currentProfile.Model = _modelBox.Text?.Trim() ?? "";
            _currentProfile.ApiKey = _apiKeyBox.Password ?? "";
            if (double.TryParse(_tempBox.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out double temp))
                _currentProfile.Temperature = Math.Max(0, Math.Min(2, temp));
            if (int.TryParse(_maxTokensBox.Text, NumberStyles.Integer, CultureInfo.InvariantCulture, out int maxTok))
                _currentProfile.MaxTokens = Math.Max(256, maxTok);
        }

        private void OnAddProfileClick(object sender, RoutedEventArgs e)
        {
            CommitFieldsToCurrentProfile();
            var newProfile = new AgentProviderProfile
            {
                Name = $"Custom {_working.Profiles.Count + 1}",
                BaseUrl = "https://api.openai.com/v1",
                Model = "gpt-4o-mini",
                Temperature = 0.2,
                MaxTokens = 4096
            };
            _working.Profiles.Add(newProfile);
            RefreshProfileCombo(newProfile);
        }

        private void OnDeleteProfileClick(object sender, RoutedEventArgs e)
        {
            if (_working.Profiles.Count <= 1)
            {
                MessageBox.Show("至少需要保留一組 Profile。", "提示", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }
            if (_currentProfile != null)
            {
                _working.Profiles.Remove(_currentProfile);
                _currentProfile = null;
                RefreshProfileCombo(_working.Profiles[0]);
            }
        }

        private void OnBrowseMcpServerClick(object sender, RoutedEventArgs e)
        {
            var dlg = new OpenFileDialog
            {
                Title = "選擇 MCP-Server/build/index.js",
                Filter = "JavaScript (*.js)|*.js|所有檔案 (*.*)|*.*",
                FileName = "index.js"
            };
            if (dlg.ShowDialog(this) == true)
                _mcpServerPathBox.Text = dlg.FileName;
        }

        private void OnSaveClick(object sender, RoutedEventArgs e)
        {
            CommitFieldsToCurrentProfile();

            if (_currentProfile != null)
                _working.ActiveProfileName = _currentProfile.Name;

            _working.NodePath = string.IsNullOrWhiteSpace(_nodePathBox.Text) ? "node" : _nodePathBox.Text.Trim();
            _working.McpServerPath = _mcpServerPathBox.Text?.Trim() ?? "";
            _working.PermissionMode = (AgentPermissionMode)Math.Max(0, _permCombo.SelectedIndex);

            if (int.TryParse(_maxStepsBox.Text, out int steps))
                _working.MaxSteps = Math.Max(1, Math.Min(50, steps));
            if (int.TryParse(_maxLoadedToolsBox.Text, out int maxTools))
                _working.MaxLoadedTools = Math.Max(3, Math.Min(60, maxTools));

            ResultSettings = _working;
            DialogResult = true;
            Close();
        }

        private static AgentSettings CloneSettings(AgentSettings src)
        {
            var copy = new AgentSettings
            {
                ActiveProfileName = src?.ActiveProfileName ?? "",
                NodePath = src?.NodePath ?? "node",
                McpServerPath = src?.McpServerPath ?? "",
                PermissionMode = src?.PermissionMode ?? AgentPermissionMode.ReadAutoWriteConfirm,
                MaxSteps = src?.MaxSteps ?? 15,
                MaxLoadedTools = src?.MaxLoadedTools ?? 20,
                Profiles = new List<AgentProviderProfile>()
            };
            if (src?.Profiles != null)
            {
                foreach (var p in src.Profiles)
                {
                    copy.Profiles.Add(new AgentProviderProfile
                    {
                        Name = p.Name,
                        BaseUrl = p.BaseUrl,
                        Model = p.Model,
                        EncryptedApiKey = p.EncryptedApiKey,
                        Temperature = p.Temperature,
                        MaxTokens = p.MaxTokens
                    });
                }
            }
            return copy;
        }

        private static TextBox MakeTextBox() => new TextBox
        {
            Height = 28,
            Padding = new Thickness(6, 4, 6, 4),
            Background = CameraManagerTheme.Surface,
            Foreground = CameraManagerTheme.Text,
            BorderBrush = CameraManagerTheme.BorderBrush,
            VerticalContentAlignment = VerticalAlignment.Center
        };

        private static Button MakeButton(string text, bool primary) => new Button
        {
            Content = text,
            Height = 28,
            Padding = new Thickness(12, 0, 12, 0),
            Background = primary ? CameraManagerTheme.Accent : CameraManagerTheme.Surface,
            Foreground = primary ? CameraManagerTheme.WhiteText : CameraManagerTheme.Text,
            BorderBrush = primary ? CameraManagerTheme.Accent : CameraManagerTheme.BorderBrush,
            Cursor = System.Windows.Input.Cursors.Hand
        };

        private static FrameworkElement MakeField(string label, UIElement input)
        {
            var sp = new StackPanel { Margin = new Thickness(0, 0, 0, 8) };
            sp.Children.Add(new TextBlock
            {
                Text = label,
                FontSize = CameraManagerTheme.SecondaryFontSize,
                Foreground = CameraManagerTheme.SecondaryText,
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 0, 0, 3)
            });
            sp.Children.Add(input);
            return sp;
        }
    }
}
