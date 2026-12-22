using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Microsoft.Win32;
using RevitMCP.Agent;
using RevitMCP.Telemetry;

using WpfGrid = System.Windows.Controls.Grid;
using WpfVisibility = System.Windows.Visibility;

namespace RevitMCP.UI
{
    /// <summary>
    /// 內建 AI Agent 設定視窗（純 code-behind WPF）：
    /// - 不預設任何 API 端點或模型
    /// - 提供「測試連線並抓取模型」按鈕，自動帶入模型下拉與上下文視窗資訊
    /// - MCP 路徑與細部參數自動偵測並收合於進階區，畫面盡量簡潔
    /// </summary>
    internal class AgentSettingsWindow : Window
    {
        private readonly AgentSettings _working;
        private readonly OpenAiCompatClient _probeClient = new OpenAiCompatClient();
        private readonly Dictionary<string, LlmModelInfo> _fetchedModels =
            new Dictionary<string, LlmModelInfo>(StringComparer.OrdinalIgnoreCase);

        private readonly ComboBox _profileCombo;
        private readonly TextBox _nameBox;
        private readonly TextBox _baseUrlBox;
        private readonly PasswordBox _apiKeyBox;
        private readonly Button _testFetchBtn;
        private readonly TextBlock _probeStatusText;
        private readonly ComboBox _modelCombo;
        private readonly TextBlock _modelContextText;
        private readonly StackPanel _manualContextPanel;
        private readonly TextBox _manualContextBox;

        private readonly TextBlock _mcpStatusText;

        // 區塊 3：OpenTelemetry 追蹤
        private readonly CheckBox _otelEnabledBox;
        private readonly TextBox _otelEndpointBox;
        private readonly PasswordBox _otelTokenBox;
        private readonly TextBox _otelServiceNameBox;
        private readonly TextBox _otelHeaderNameBox;
        private readonly Button _otelTestBtn;
        private readonly TextBlock _otelStatusText;

        // 進階設定（預設收合）
        private readonly TextBox _tempBox;
        private readonly TextBox _maxTokensBox;
        private readonly TextBox _maxLoadedToolsBox;
        private readonly TextBox _nodePathBox;
        private readonly TextBox _mcpServerPathBox;

        private AgentProviderProfile _currentProfile;
        private bool _suppressSelection;

        public AgentSettings ResultSettings { get; private set; }

        public AgentSettingsWindow(AgentSettings source)
        {
            _working = CloneSettings(source);
            _working.EnsureDefaults();

            Title = "Revit MCP AI 助手設定";
            Width = 520;
            Height = 640;
            MinWidth = 460;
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

            // ── 區塊 1：API 連線與模型 ──
            var providerStack = new StackPanel();
            providerStack.Children.Add(CameraManagerTheme.SectionTitle("1. AI 模型端點（OpenAI 相容 API）"));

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
            _apiKeyBox = new PasswordBox
            {
                Height = 28,
                Padding = new Thickness(6, 4, 6, 4),
                Background = CameraManagerTheme.Surface,
                BorderBrush = CameraManagerTheme.BorderBrush
            };

            providerStack.Children.Add(MakeField("設定名稱", _nameBox));
            providerStack.Children.Add(MakeField("API Base URL（例：https://.../v1 或 http://localhost:11434/v1）", _baseUrlBox));
            providerStack.Children.Add(MakeField("API Key（Windows DPAPI 加密存檔，本機端點可留空）", _apiKeyBox));

            // 測試連線並抓取模型按鈕列
            var probeRow = new DockPanel { Margin = new Thickness(0, 2, 0, 8) };
            _testFetchBtn = MakeButton("測試連線並抓取模型", true);
            _testFetchBtn.Click += OnTestAndFetchModelsClick;
            DockPanel.SetDock(_testFetchBtn, Dock.Left);
            probeRow.Children.Add(_testFetchBtn);

            _probeStatusText = new TextBlock
            {
                Text = "填完端點與 Key 後點此抓取可用模型",
                FontSize = CameraManagerTheme.SecondaryFontSize,
                Foreground = CameraManagerTheme.SecondaryText,
                VerticalAlignment = VerticalAlignment.Center,
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(10, 0, 0, 0)
            };
            probeRow.Children.Add(_probeStatusText);
            providerStack.Children.Add(probeRow);

            // Model 下拉（可選也可直接輸入）
            _modelCombo = new ComboBox
            {
                Height = 28,
                IsEditable = true,
                IsTextSearchEnabled = true,
                Background = CameraManagerTheme.Surface
            };
            _modelCombo.SelectionChanged += OnModelChanged;
            _modelCombo.AddHandler(System.Windows.Controls.Primitives.TextBoxBase.TextChangedEvent,
                new TextChangedEventHandler((s, e) => UpdateSelectedModelContextDisplay()));
            providerStack.Children.Add(MakeField("Model（抓取後可下拉選擇，或直接輸入模型 ID）", _modelCombo));

            _modelContextText = new TextBlock
            {
                Text = "上下文資訊：尚未偵測",
                FontSize = CameraManagerTheme.SecondaryFontSize,
                Foreground = CameraManagerTheme.SecondaryText,
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, -2, 0, 4)
            };
            providerStack.Children.Add(_modelContextText);

            _manualContextBox = MakeTextBox();
            _manualContextPanel = new StackPanel
            {
                Margin = new Thickness(0, 4, 0, 4),
                Visibility = WpfVisibility.Collapsed
            };
            _manualContextPanel.Children.Add(new TextBlock
            {
                Text = "自訂上下文長度（端點未回報時可填，例：32768、64k、200k；留空預設 128k）",
                FontSize = CameraManagerTheme.SecondaryFontSize,
                Foreground = CameraManagerTheme.SecondaryText,
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 0, 0, 3)
            });
            _manualContextPanel.Children.Add(_manualContextBox);
            providerStack.Children.Add(_manualContextPanel);

            body.Children.Add(CameraManagerTheme.CardWrap(providerStack));

            // ── 區塊 2：MCP 狀態與進階選項 ──
            var controlStack = new StackPanel();
            controlStack.Children.Add(CameraManagerTheme.SectionTitle("2. MCP 狀態與進階選項"));

            _mcpStatusText = new TextBlock
            {
                FontSize = CameraManagerTheme.SecondaryFontSize,
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 2, 0, 6)
            };
            controlStack.Children.Add(_mcpStatusText);

            // ── 進階設定（預設收合） ──
            var advStack = new StackPanel { Margin = new Thickness(0, 6, 0, 0) };

            var numGrid = new WpfGrid { Margin = new Thickness(0, 0, 0, 4) };
            numGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            numGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(10) });
            numGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            _tempBox = MakeTextBox();
            _maxTokensBox = MakeTextBox();
            var tempField = MakeField("Temperature (0~2)", _tempBox);
            var maxTokField = MakeField("Max Output Tokens", _maxTokensBox);
            WpfGrid.SetColumn(tempField, 0);
            WpfGrid.SetColumn(maxTokField, 2);
            numGrid.Children.Add(tempField);
            numGrid.Children.Add(maxTokField);
            advStack.Children.Add(numGrid);

            _maxLoadedToolsBox = MakeTextBox();
            _maxLoadedToolsBox.Text = _working.MaxLoadedTools.ToString(CultureInfo.InvariantCulture);
            advStack.Children.Add(MakeField("隨需載入工具上限 (3~60)", _maxLoadedToolsBox));

            _nodePathBox = MakeTextBox();
            _nodePathBox.Text = _working.NodePath ?? "node";
            advStack.Children.Add(MakeField("Node.js 執行檔（覆寫，預設 node）", _nodePathBox));

            var mcpPathRow = new DockPanel();
            var browseBtn = MakeButton("瀏覽…", false);
            browseBtn.Margin = new Thickness(6, 0, 0, 0);
            browseBtn.Click += OnBrowseMcpServerClick;
            DockPanel.SetDock(browseBtn, Dock.Right);
            mcpPathRow.Children.Add(browseBtn);
            _mcpServerPathBox = MakeTextBox();
            _mcpServerPathBox.Text = _working.McpServerPath ?? "";
            mcpPathRow.Children.Add(_mcpServerPathBox);
            advStack.Children.Add(MakeField("MCP-Server/build/index.js 路徑（覆寫，留空自動偵測）", mcpPathRow));

            var advExpander = new Expander
            {
                Header = new TextBlock
                {
                    Text = "進階設定（一般不需修改）",
                    FontSize = CameraManagerTheme.SecondaryFontSize,
                    Foreground = CameraManagerTheme.SecondaryText
                },
                IsExpanded = false,
                Content = advStack
            };
            controlStack.Children.Add(advExpander);

            body.Children.Add(CameraManagerTheme.CardWrap(controlStack));

            // ── 區塊 3：OpenTelemetry 追蹤（選填） ──
            var telemetryStack = new StackPanel();
            telemetryStack.Children.Add(CameraManagerTheme.SectionTitle("3. OpenTelemetry 追蹤（選填）"));

            _otelEnabledBox = new CheckBox
            {
                Content = "啟用 OpenTelemetry 追蹤（OTLP/HTTP protobuf）",
                IsChecked = _working.Telemetry.Enabled,
                Foreground = CameraManagerTheme.Text,
                Margin = new Thickness(0, 4, 0, 8)
            };
            telemetryStack.Children.Add(_otelEnabledBox);

            _otelEndpointBox = MakeTextBox();
            _otelEndpointBox.Text = _working.Telemetry.Endpoint;
            telemetryStack.Children.Add(MakeField(
                "OTLP/HTTP 端點（例：http://localhost:4318 或 https://otel.example.com:4318；自動接上 /v1/traces）",
                _otelEndpointBox));

            _otelTokenBox = new PasswordBox
            {
                Height = 28,
                Padding = new Thickness(6, 4, 6, 4),
                Background = CameraManagerTheme.Surface,
                BorderBrush = CameraManagerTheme.BorderBrush
            };
            _otelTokenBox.Password = _working.Telemetry.Token;
            telemetryStack.Children.Add(MakeField(
                "權杖 Token（DPAPI 加密存檔；Authorization 會自動加上 Bearer）",
                _otelTokenBox));

            // 測試 OTLP 連線按鈕列
            var otelTestRow = new DockPanel { Margin = new Thickness(0, 2, 0, 8) };
            _otelTestBtn = MakeButton("測試連線", true);
            _otelTestBtn.Click += OnTestOtelConnectionClick;
            DockPanel.SetDock(_otelTestBtn, Dock.Left);
            otelTestRow.Children.Add(_otelTestBtn);

            _otelStatusText = new TextBlock
            {
                Text = "填完端點與權杖後點此測試",
                FontSize = CameraManagerTheme.SecondaryFontSize,
                Foreground = CameraManagerTheme.SecondaryText,
                VerticalAlignment = VerticalAlignment.Center,
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(10, 0, 0, 0)
            };
            otelTestRow.Children.Add(_otelStatusText);
            telemetryStack.Children.Add(otelTestRow);

            var telGrid = new WpfGrid();
            telGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            telGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(10) });
            telGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

            _otelServiceNameBox = MakeTextBox();
            _otelServiceNameBox.Text = _working.Telemetry.ServiceName ?? "revit-mcp-addin";
            _otelHeaderNameBox = MakeTextBox();
            _otelHeaderNameBox.Text = _working.Telemetry.HeaderName ?? "Authorization";

            var serviceField = MakeField("Service Name", _otelServiceNameBox);
            var headerField = MakeField("權杖 Header 名稱", _otelHeaderNameBox);
            WpfGrid.SetColumn(serviceField, 0);
            WpfGrid.SetColumn(headerField, 2);
            telGrid.Children.Add(serviceField);
            telGrid.Children.Add(headerField);
            telemetryStack.Children.Add(telGrid);

            telemetryStack.Children.Add(new TextBlock
            {
                Text = "端點與權杖以 Windows DPAPI 加密儲存；儲存後立即套用（不需重啟 Revit）。追蹤只送出模型名稱、耗時、token 數與狀態，不送出 API Key、prompt、回覆內容或工具參數。",
                FontSize = CameraManagerTheme.SecondaryFontSize,
                Foreground = CameraManagerTheme.SecondaryText,
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 0, 0, 4)
            });

            if (!RevitMcpTelemetry.IsSupported)
            {
                // Revit 2022–2024：OpenTelemetry 不隨這三版出貨（相依版本與 Revit 內建的衝突），
                // 區塊保留但停用，既有設定值照存不丟，升級到 2025 以上即可直接使用。
                telemetryStack.IsEnabled = false;
                telemetryStack.Children.Insert(1, new TextBlock
                {
                    Text = "此功能需要 Revit 2025 以上版本（Revit 2022–2024 不提供）。",
                    FontSize = CameraManagerTheme.SecondaryFontSize,
                    Foreground = CameraManagerTheme.SecondaryText,
                    TextWrapping = TextWrapping.Wrap,
                    Margin = new Thickness(0, 2, 0, 6)
                });
            }

            body.Children.Add(CameraManagerTheme.CardWrap(telemetryStack));

            Content = root;

            RefreshMcpStatusLabel();
            RefreshProfileCombo(_working.GetActiveProfile());
        }

        private void RefreshMcpStatusLabel()
        {
            string resolved = AgentSettingsStore.ResolveMcpServerPath(_working);
            if (!string.IsNullOrEmpty(resolved))
            {
                _mcpStatusText.Text = "✓ MCP Server 已自動就緒（部署已整合，免額外設定）";
                _mcpStatusText.Foreground = CameraManagerTheme.Ok;
            }
            else
            {
                _mcpStatusText.Text = "⚠ 尚未自動偵測到 MCP-Server/build/index.js，請重新執行 install-addon.ps1 或於下方進階設定指定。";
                _mcpStatusText.Foreground = CameraManagerTheme.Warning;
            }
        }

        private async void OnTestAndFetchModelsClick(object sender, RoutedEventArgs e)
        {
            string baseUrl = _baseUrlBox.Text?.Trim() ?? "";
            string apiKey = _apiKeyBox.Password ?? "";

            if (string.IsNullOrWhiteSpace(baseUrl))
            {
                _probeStatusText.Text = "請先填入 API Base URL";
                _probeStatusText.Foreground = CameraManagerTheme.Error;
                return;
            }

            _testFetchBtn.IsEnabled = false;
            _probeStatusText.Text = "正在連線並抓取模型…";
            _probeStatusText.Foreground = CameraManagerTheme.SecondaryText;

            try
            {
                var discovery = await _probeClient.FetchModelsAsync(baseUrl, apiKey);

                _fetchedModels.Clear();
                string currentModelText = _modelCombo.Text?.Trim() ?? "";
                _modelCombo.Items.Clear();

                foreach (var m in discovery.Models)
                {
                    _fetchedModels[m.Id] = m;
                    _modelCombo.Items.Add(m.Id);
                }

                if (!string.IsNullOrEmpty(currentModelText) && _fetchedModels.ContainsKey(currentModelText))
                {
                    _modelCombo.Text = currentModelText;
                }
                else if (discovery.Models.Count > 0 && string.IsNullOrEmpty(currentModelText))
                {
                    _modelCombo.SelectedIndex = 0;
                }
                else
                {
                    _modelCombo.Text = currentModelText;
                }

                string ctxNote = discovery.ModelsWithContextCount > 0
                    ? $"（{discovery.ModelsWithContextCount} 支含上下文資訊）"
                    : "（此端點未回傳上下文長度）";

                _probeStatusText.Text = $"✓ 連線成功，取得 {discovery.Models.Count} 支模型 {ctxNote}";
                _probeStatusText.Foreground = CameraManagerTheme.Ok;
                UpdateSelectedModelContextDisplay();
            }
            catch (Exception ex)
            {
                _probeStatusText.Text = $"✖ {ex.Message}";
                _probeStatusText.Foreground = CameraManagerTheme.Error;
            }
            finally
            {
                _testFetchBtn.IsEnabled = true;
            }
        }

        private async void OnTestOtelConnectionClick(object sender, RoutedEventArgs e)
        {
            string endpoint = _otelEndpointBox.Text?.Trim() ?? "";
            if (string.IsNullOrWhiteSpace(endpoint))
            {
                _otelStatusText.Text = "請先填入 OTLP/HTTP 端點";
                _otelStatusText.Foreground = CameraManagerTheme.Error;
                return;
            }

            var options = new RevitMcpTelemetryOptions
            {
                Enabled = true,
                Endpoint = endpoint,
                ServiceName = string.IsNullOrWhiteSpace(_otelServiceNameBox.Text)
                    ? "revit-mcp-addin"
                    : _otelServiceNameBox.Text.Trim(),
                HeaderName = string.IsNullOrWhiteSpace(_otelHeaderNameBox.Text)
                    ? "Authorization"
                    : _otelHeaderNameBox.Text.Trim(),
                Token = _otelTokenBox.Password ?? ""
            };

            _otelTestBtn.IsEnabled = false;
            _otelStatusText.Text = "正在測試 OTLP 連線…";
            _otelStatusText.Foreground = CameraManagerTheme.SecondaryText;

            try
            {
                RevitMcpTelemetryTestResult result = await RevitMcpTelemetry.TestConnectionAsync(options);
                _otelStatusText.Text = result.Success ? $"✓ {result.Message}" : $"✖ {result.Message}";
                _otelStatusText.Foreground = result.Success ? CameraManagerTheme.Ok : CameraManagerTheme.Error;
            }
            catch (Exception ex)
            {
                _otelStatusText.Text = $"✖ 測試失敗：{ex.Message}";
                _otelStatusText.Foreground = CameraManagerTheme.Error;
            }
            finally
            {
                _otelTestBtn.IsEnabled = true;
            }
        }

        private void OnModelChanged(object sender, SelectionChangedEventArgs e)
        {
            UpdateSelectedModelContextDisplay();
            TryProbeSelectedModelContextAsync();
        }

        private async void TryProbeSelectedModelContextAsync()
        {
            string modelId = (_modelCombo.SelectedItem as string ?? _modelCombo.Text ?? "").Trim();
            string baseUrl = _baseUrlBox.Text?.Trim() ?? "";
            string apiKey = _apiKeyBox.Password ?? "";
            if (string.IsNullOrEmpty(modelId) || string.IsNullOrEmpty(baseUrl)) return;

            if (_fetchedModels.TryGetValue(modelId, out var existing) && existing.ContextWindow.HasValue)
                return;

            int? ctx = await _probeClient.TryFetchModelContextAsync(baseUrl, apiKey, modelId);
            if (!ctx.HasValue) return;

            if (_fetchedModels.TryGetValue(modelId, out var info))
            {
                info.ContextWindow = ctx;
            }
            else
            {
                _fetchedModels[modelId] = new LlmModelInfo { Id = modelId, ContextWindow = ctx };
            }

            string currentId = (_modelCombo.SelectedItem as string ?? _modelCombo.Text ?? "").Trim();
            if (string.Equals(currentId, modelId, StringComparison.OrdinalIgnoreCase))
            {
                UpdateSelectedModelContextDisplay();
            }
        }

        private void UpdateSelectedModelContextDisplay()
        {
            string modelId = (_modelCombo.SelectedItem as string ?? _modelCombo.Text ?? "").Trim();
            if (string.IsNullOrEmpty(modelId))
            {
                _modelContextText.Text = "上下文資訊：尚未選擇模型";
                _modelContextText.Foreground = CameraManagerTheme.SecondaryText;
                return;
            }

            if (_fetchedModels.TryGetValue(modelId, out var info))
            {
                if (info.ContextWindow.HasValue)
                {
                    if (_currentProfile != null)
                    {
                        _currentProfile.ContextWindow = info.ContextWindow;
                        _currentProfile.MaxOutputTokens = info.MaxOutputTokens;
                    }
                    _modelContextText.Text = $"模型資訊：{info.SummaryLabel}";
                    _modelContextText.Foreground = CameraManagerTheme.Accent;
                    _manualContextPanel.Visibility = WpfVisibility.Collapsed;
                }
                else
                {
                    _modelContextText.Text = $"模型資訊：{info.SummaryLabel}（端點未回傳上下文長度，可在下方手動填寫）";
                    _modelContextText.Foreground = CameraManagerTheme.SecondaryText;
                    _manualContextPanel.Visibility = WpfVisibility.Visible;
                }
            }
            else if (_currentProfile != null && string.Equals(_currentProfile.Model, modelId, StringComparison.OrdinalIgnoreCase) && _currentProfile.ContextWindow.HasValue)
            {
                string outStr = _currentProfile.MaxOutputTokens.HasValue
                    ? $" · 輸出上限 {AgentProviderProfile.FormatTokens(_currentProfile.MaxOutputTokens.Value)}"
                    : "";
                _modelContextText.Text = $"模型資訊：上下文 {AgentProviderProfile.FormatTokens(_currentProfile.ContextWindow.Value)}{outStr}";
                _modelContextText.Foreground = CameraManagerTheme.Accent;
                _manualContextPanel.Visibility = WpfVisibility.Visible;
            }
            else
            {
                _modelContextText.Text = "上下文資訊：點上方「測試連線並抓取模型」查詢，或在下方手動填寫";
                _modelContextText.Foreground = CameraManagerTheme.SecondaryText;
                _manualContextPanel.Visibility = WpfVisibility.Visible;
            }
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
            _apiKeyBox.Password = profile.ApiKey ?? "";
            _modelCombo.Items.Clear();
            _fetchedModels.Clear();
            _modelCombo.Text = profile.Model ?? "";
            _manualContextBox.Text = profile.ContextWindow.HasValue
                ? profile.ContextWindow.Value.ToString(CultureInfo.InvariantCulture)
                : "";
            _tempBox.Text = profile.Temperature.ToString("0.##", CultureInfo.InvariantCulture);
            _maxTokensBox.Text = profile.MaxTokens.ToString(CultureInfo.InvariantCulture);
            _probeStatusText.Text = "填完端點與 Key 後點此抓取可用模型";
            _probeStatusText.Foreground = CameraManagerTheme.SecondaryText;
            if (_otelStatusText != null)
            {
                _otelStatusText.Text = "填完端點與權杖後點此測試";
                _otelStatusText.Foreground = CameraManagerTheme.SecondaryText;
            }
            UpdateSelectedModelContextDisplay();
        }

        private void CommitFieldsToCurrentProfile()
        {
            if (_currentProfile == null) return;
            string name = _nameBox.Text?.Trim();
            if (!string.IsNullOrEmpty(name))
                _currentProfile.Name = name;
            _currentProfile.BaseUrl = _baseUrlBox.Text?.Trim() ?? "";
            _currentProfile.Model = (_modelCombo.SelectedItem as string ?? _modelCombo.Text ?? "").Trim();
            _currentProfile.ApiKey = _apiKeyBox.Password ?? "";

            if (_fetchedModels.TryGetValue(_currentProfile.Model, out var fetched) && fetched.ContextWindow.HasValue)
            {
                _currentProfile.ContextWindow = fetched.ContextWindow;
                _currentProfile.MaxOutputTokens = fetched.MaxOutputTokens;
            }
            else
            {
                int? manualCtx = ParseContextTokensInput(_manualContextBox.Text);
                _currentProfile.ContextWindow = manualCtx;
            }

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
                Name = $"設定 {_working.Profiles.Count + 1}",
                BaseUrl = "",
                Model = "",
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
                MessageBox.Show("至少需要保留一組設定。", "提示", MessageBoxButton.OK, MessageBoxImage.Information);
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
            {
                _mcpServerPathBox.Text = dlg.FileName;
                _working.McpServerPath = dlg.FileName;
                RefreshMcpStatusLabel();
            }
        }

        private void OnSaveClick(object sender, RoutedEventArgs e)
        {
            CommitFieldsToCurrentProfile();

            if (_currentProfile != null)
                _working.ActiveProfileName = _currentProfile.Name;

            _working.NodePath = string.IsNullOrWhiteSpace(_nodePathBox.Text) ? "node" : _nodePathBox.Text.Trim();
            _working.McpServerPath = _mcpServerPathBox.Text?.Trim() ?? "";

            if (int.TryParse(_maxLoadedToolsBox.Text, out int maxTools))
                _working.MaxLoadedTools = Math.Max(3, Math.Min(60, maxTools));

            var telemetry = _working.Telemetry ?? new AgentTelemetrySettings();
            telemetry.Enabled = _otelEnabledBox.IsChecked == true;
            telemetry.Endpoint = _otelEndpointBox.Text?.Trim() ?? "";
            telemetry.Token = _otelTokenBox.Password ?? "";
            telemetry.ServiceName = string.IsNullOrWhiteSpace(_otelServiceNameBox.Text)
                ? "revit-mcp-addin"
                : _otelServiceNameBox.Text.Trim();
            telemetry.HeaderName = string.IsNullOrWhiteSpace(_otelHeaderNameBox.Text)
                ? "Authorization"
                : _otelHeaderNameBox.Text.Trim();

            if (telemetry.Enabled)
            {
                if (string.IsNullOrWhiteSpace(telemetry.Endpoint) ||
                    !Uri.TryCreate(telemetry.Endpoint, UriKind.Absolute, out Uri? endpointUri) ||
                    (endpointUri.Scheme != Uri.UriSchemeHttp && endpointUri.Scheme != Uri.UriSchemeHttps))
                {
                    MessageBox.Show(
                        "啟用 OpenTelemetry 時，請填入有效的 http/https OTLP/HTTP 端點（例：http://localhost:4318）。",
                        "提示",
                        MessageBoxButton.OK,
                        MessageBoxImage.Warning);
                    return;
                }
            }
            _working.Telemetry = telemetry;

            ResultSettings = _working;
            DialogResult = true;
            Close();
        }

        private static int? ParseContextTokensInput(string raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return null;
            string s = raw.Trim().Replace(",", "").Replace("_", "").ToLowerInvariant();
            double multiplier = 1.0;
            if (s.EndsWith("m", StringComparison.Ordinal))
            {
                multiplier = 1000000.0;
                s = s.Substring(0, s.Length - 1).Trim();
            }
            else if (s.EndsWith("k", StringComparison.Ordinal))
            {
                multiplier = 1024.0;
                s = s.Substring(0, s.Length - 1).Trim();
            }

            if (double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out double num) && num > 0)
            {
                long val = (long)Math.Round(num * multiplier);
                if (val >= 1024 && val <= int.MaxValue)
                    return (int)val;
            }
            return null;
        }

        private static AgentSettings CloneSettings(AgentSettings src)
        {
            var copy = new AgentSettings
            {
                ActiveProfileName = src?.ActiveProfileName ?? "",
                NodePath = src?.NodePath ?? "node",
                McpServerPath = src?.McpServerPath ?? "",
                YoloMode = src?.YoloMode ?? false,
                MaxLoadedTools = src?.MaxLoadedTools ?? 20,
                Telemetry = new AgentTelemetrySettings
                {
                    Enabled = src?.Telemetry?.Enabled ?? false,
                    EncryptedEndpoint = src?.Telemetry?.EncryptedEndpoint ?? "",
                    EncryptedToken = src?.Telemetry?.EncryptedToken ?? "",
                    ServiceName = src?.Telemetry?.ServiceName ?? "revit-mcp-addin",
                    HeaderName = src?.Telemetry?.HeaderName ?? "Authorization"
                },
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
                        ContextWindow = p.ContextWindow,
                        MaxOutputTokens = p.MaxOutputTokens,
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
            Cursor = Cursors.Hand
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
