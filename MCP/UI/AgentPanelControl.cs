using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using RevitMCP.Agent;
using RevitMCP.Configuration;
using RevitMCP.Core;

using WpfColor = System.Windows.Media.Color;
using WpfEllipse = System.Windows.Shapes.Ellipse;
using WpfGrid = System.Windows.Controls.Grid;

namespace RevitMCP.UI
{
    /// <summary>
    /// Revit 內建 AI Agent 停靠面板（純 code-behind WPF，無 XAML）。
    /// 所有容器均顯式設定不透明 Background，避免 Revit 停靠面板宿主繪出黑底。
    /// </summary>
    internal class AgentPanelControl : UserControl, IAgentUiCallbacks
    {
        private static readonly Brush UserBubbleBg = FreezeBrush("#E8F1FB");
        private static readonly Brush ToolCardBg = FreezeBrush("#F7FAFD");
        private static readonly Brush WarnCardBg = FreezeBrush("#FFF8EB");
        private static readonly Brush ErrCardBg = FreezeBrush("#FDF2F2");

        private AgentSettings _settings;
        private readonly McpStdioClient _mcpClient;
        private readonly OnDemandToolManager _toolManager;
        private readonly OpenAiCompatClient _llmClient;
        private readonly AgentSession _session;

        private CancellationTokenSource _turnCts;
        private bool _isRunning;
        private bool _isConnecting;
        private TextBox _currentAssistantBox;
        private readonly Dictionary<string, ToolCardRefs> _toolCards = new Dictionary<string, ToolCardRefs>();

        // UI 控制項
        private readonly WpfEllipse _statusDot;
        private readonly TextBlock _statusLabel;
        private readonly Button _connectBtn;
        private readonly ComboBox _profileQuickCombo;
        private readonly ToggleButton _yoloBtn;
        private readonly ScrollViewer _chatScroll;
        private readonly StackPanel _chatStack;
        private readonly TextBlock _toolsBadge;
        private readonly TextBox _inputBox;
        private readonly Button _sendBtn;
        private bool _suppressQuickCombo;

        public AgentPanelControl()
        {
            _settings = AgentSettingsStore.Load();
            _mcpClient = new McpStdioClient();
            _toolManager = new OnDemandToolManager(_settings.MaxLoadedTools);
            _llmClient = new OpenAiCompatClient();
            _session = new AgentSession(_mcpClient, _toolManager, _llmClient);

            _mcpClient.Disconnected += () => Dispatcher.BeginInvoke(new Action(() =>
            {
                UpdateConnectionStatus(false, "MCP 已中斷");
            }));

            Background = CameraManagerTheme.Background;
            FontFamily = CameraManagerTheme.UiFont;
            FontSize = CameraManagerTheme.BodyFontSize;

            var root = new DockPanel
            {
                Background = CameraManagerTheme.Background,
                LastChildFill = true
            };

            // ── 1. 頂部列：連線狀態 + 動作按鈕 ──
            var headerBorder = new Border
            {
                Background = CameraManagerTheme.Surface,
                BorderBrush = CameraManagerTheme.BorderBrush,
                BorderThickness = new Thickness(0, 0, 0, 1),
                Padding = new Thickness(8, 6, 8, 6)
            };
            var headerStack = new StackPanel { Background = CameraManagerTheme.Surface };

            var topRow = new DockPanel { Background = CameraManagerTheme.Surface };

            var rightBtns = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Background = CameraManagerTheme.Surface
            };
            _connectBtn = MakeSmallButton("連線 MCP", true);
            _connectBtn.Click += OnConnectToggleClick;
            var newChatBtn = MakeSmallButton("新對話", false);
            newChatBtn.Margin = new Thickness(4, 0, 0, 0);
            newChatBtn.Click += (s, e) => ResetChat();
            var settingsBtn = MakeSmallButton("設定", false);
            settingsBtn.Margin = new Thickness(4, 0, 0, 0);
            settingsBtn.Click += OnOpenSettingsClick;

            rightBtns.Children.Add(_connectBtn);
            rightBtns.Children.Add(newChatBtn);
            rightBtns.Children.Add(settingsBtn);
            DockPanel.SetDock(rightBtns, Dock.Right);
            topRow.Children.Add(rightBtns);

            var statusRow = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                VerticalAlignment = VerticalAlignment.Center,
                Background = CameraManagerTheme.Surface
            };
            _statusDot = new WpfEllipse
            {
                Width = 9,
                Height = 9,
                Fill = CameraManagerTheme.SecondaryText,
                Margin = new Thickness(0, 0, 6, 0),
                VerticalAlignment = VerticalAlignment.Center
            };
            _statusLabel = new TextBlock
            {
                Text = "未連線",
                Foreground = CameraManagerTheme.Text,
                FontWeight = FontWeights.SemiBold,
                VerticalAlignment = VerticalAlignment.Center,
                TextTrimming = TextTrimming.CharacterEllipsis
            };
            statusRow.Children.Add(_statusDot);
            statusRow.Children.Add(_statusLabel);
            topRow.Children.Add(statusRow);
            headerStack.Children.Add(topRow);

            // 第二列：Profile 快選 + YOLO 切換按鈕
            var quickGrid = new WpfGrid
            {
                Margin = new Thickness(0, 6, 0, 0),
                Background = CameraManagerTheme.Surface
            };
            quickGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            quickGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(6) });
            quickGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            _profileQuickCombo = new ComboBox { Height = 24, FontSize = 11 };
            _profileQuickCombo.SelectionChanged += OnProfileQuickChanged;
            WpfGrid.SetColumn(_profileQuickCombo, 0);
            quickGrid.Children.Add(_profileQuickCombo);

            _yoloBtn = new ToggleButton
            {
                Height = 24,
                MinWidth = 84,
                Padding = new Thickness(8, 0, 8, 0),
                FontSize = 11,
                FontWeight = FontWeights.SemiBold,
                Cursor = Cursors.Hand
            };
            _yoloBtn.Checked += OnYoloToggled;
            _yoloBtn.Unchecked += OnYoloToggled;
            WpfGrid.SetColumn(_yoloBtn, 2);
            quickGrid.Children.Add(_yoloBtn);

            headerStack.Children.Add(quickGrid);
            headerBorder.Child = headerStack;
            DockPanel.SetDock(headerBorder, Dock.Top);
            root.Children.Add(headerBorder);

            // ── 2. 底部輸入區 ──
            var inputBorder = new Border
            {
                Background = CameraManagerTheme.Surface,
                BorderBrush = CameraManagerTheme.BorderBrush,
                BorderThickness = new Thickness(0, 1, 0, 0),
                Padding = new Thickness(8, 6, 8, 8)
            };
            var inputStack = new StackPanel { Background = CameraManagerTheme.Surface };

            _toolsBadge = new TextBlock
            {
                Text = "隨需工具：0 / 0（請先點擊「連線 MCP」）",
                FontSize = CameraManagerTheme.SecondaryFontSize,
                Foreground = CameraManagerTheme.SecondaryText,
                Margin = new Thickness(0, 0, 0, 4)
            };
            inputStack.Children.Add(_toolsBadge);

            var inputRow = new DockPanel { Background = CameraManagerTheme.Surface };
            _sendBtn = MakeSmallButton("送出", true);
            _sendBtn.Width = 64;
            _sendBtn.Height = 52;
            _sendBtn.Margin = new Thickness(6, 0, 0, 0);
            _sendBtn.Click += OnSendOrStopClick;
            DockPanel.SetDock(_sendBtn, Dock.Right);
            inputRow.Children.Add(_sendBtn);

            _inputBox = new TextBox
            {
                Height = 52,
                AcceptsReturn = true,
                TextWrapping = TextWrapping.Wrap,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                Padding = new Thickness(6, 4, 6, 4),
                Background = CameraManagerTheme.Background,
                Foreground = CameraManagerTheme.Text,
                BorderBrush = CameraManagerTheme.BorderBrush
            };
            _inputBox.PreviewKeyDown += OnInputPreviewKeyDown;
            inputRow.Children.Add(_inputBox);

            inputStack.Children.Add(inputRow);
            inputBorder.Child = inputStack;
            DockPanel.SetDock(inputBorder, Dock.Bottom);
            root.Children.Add(inputBorder);

            // ── 3. 中央對話區 ──
            _chatStack = new StackPanel
            {
                Background = CameraManagerTheme.Background,
                Margin = new Thickness(8, 8, 8, 8)
            };
            _chatScroll = new ScrollViewer
            {
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
                Background = CameraManagerTheme.Background,
                Content = _chatStack
            };
            root.Children.Add(_chatScroll);

            Content = root;

            RefreshQuickCombos();
        }

        /// <summary>
        /// 開啟「AI 助手」面板時由 AgentCommand 呼叫：自動啟動 Revit MCP 服務並連線本機 MCP Server。
        /// </summary>
        public void TriggerAutoConnect()
        {
            Dispatcher.BeginInvoke(new Action(async () =>
            {
                if (_mcpClient.IsConnected || _isConnecting) return;
                await ConnectMcpAsync(silentSuccessNotice: true);
            }));
        }

        public void Shutdown()
        {
            try { _turnCts?.Cancel(); } catch { }
            try { _mcpClient.Dispose(); } catch { }
        }

        private void RefreshQuickCombos()
        {
            _suppressQuickCombo = true;
            _profileQuickCombo.Items.Clear();
            foreach (var p in _settings.Profiles)
                _profileQuickCombo.Items.Add(p);

            var active = _settings.GetActiveProfile();
            int idx = _settings.Profiles.IndexOf(active);
            _profileQuickCombo.SelectedIndex = idx >= 0 ? idx : 0;
            _yoloBtn.IsChecked = _settings.YoloMode;
            UpdateYoloButtonVisual(_settings.YoloMode);
            _suppressQuickCombo = false;
        }

        private void OnProfileQuickChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_suppressQuickCombo) return;
            if (_profileQuickCombo.SelectedItem is AgentProviderProfile p)
            {
                _settings.ActiveProfileName = p.Name;
                try { AgentSettingsStore.Save(_settings); } catch { }
            }
        }

        private void OnYoloToggled(object sender, RoutedEventArgs e)
        {
            if (_suppressQuickCombo) return;
            bool enabled = _yoloBtn.IsChecked == true;
            _settings.YoloMode = enabled;
            UpdateYoloButtonVisual(enabled);
            try { AgentSettingsStore.Save(_settings); } catch { }
        }

        private void UpdateYoloButtonVisual(bool enabled)
        {
            if (enabled)
            {
                _yoloBtn.Content = "⚡ YOLO: 開";
                _yoloBtn.Background = CameraManagerTheme.Warning;
                _yoloBtn.Foreground = CameraManagerTheme.WhiteText;
                _yoloBtn.BorderBrush = CameraManagerTheme.Warning;
                _yoloBtn.ToolTip = "YOLO 模式已開啟：所有 MCP 工具會直接自動執行，不再詢問";
            }
            else
            {
                _yoloBtn.Content = "YOLO: 關";
                _yoloBtn.Background = CameraManagerTheme.Surface;
                _yoloBtn.Foreground = CameraManagerTheme.SecondaryText;
                _yoloBtn.BorderBrush = CameraManagerTheme.BorderBrush;
                _yoloBtn.ToolTip = "安全模式（預設）：所有 MCP 工具執行前皆會詢問確認";
            }
        }

        private async void OnConnectToggleClick(object sender, RoutedEventArgs e)
        {
            if (_mcpClient.IsConnected)
            {
                _mcpClient.Disconnect();
                UpdateConnectionStatus(false, "已中斷 MCP");
                return;
            }

            await ConnectMcpAsync(silentSuccessNotice: false);
        }

        private async Task<bool> ConnectMcpAsync(bool silentSuccessNotice = false)
        {
            if (_isConnecting) return _mcpClient.IsConnected;
            _isConnecting = true;
            _connectBtn.IsEnabled = false;
            UpdateConnectionStatus(false, "正在啟動並連線 MCP…");

            try
            {
                // 自動靜默啟動 Revit 端 WebSocket MCP Service
                bool serviceReady = Application.EnsureMcpServiceStartedSilent();
                if (!serviceReady)
                {
                    AddSystemNotice("提示：Revit MCP WebSocket 服務尚未啟動，請先點 Ribbon 的「MCP 服務 (開/關)」啟動後，工具呼叫才能連上 Revit。");
                }
                else
                {
                    // 若目前連線被其他客戶端佔用，主動釋放以便內建 Agent 取得連線
                    var svc = Application.SocketService;
                    if (svc != null && svc.IsRunning)
                    {
                        var snap = svc.GetStatusSnapshot();
                        if (snap.locked && !string.Equals(snap.clientName, "revit-builtin-agent", StringComparison.OrdinalIgnoreCase))
                        {
                            svc.SwitchConnection();
                            AddSystemNotice($"已釋放原 MCP 連線（{snap.clientName}），切換至內建 AI 助手。");
                        }
                    }
                }

                string scriptPath = AgentSettingsStore.ResolveMcpServerPath(_settings);
                int port = ConfigManager.Instance.Settings.Port;
                var tools = await _mcpClient.ConnectAsync(_settings.NodePath, scriptPath, port);

                _toolManager.SetMaxLoadedTools(_settings.MaxLoadedTools);
                _toolManager.LoadCatalog(tools);
                UpdateConnectionStatus(true, $"已連線 ({tools.Count} 工具)");
                UpdateToolsBadge(_toolManager.LoadedToolCount, _toolManager.TotalToolCount);
                if (!silentSuccessNotice)
                    AddSystemNotice($"已成功連上 MCP Server，共索引 {tools.Count} 支 Revit 工具（隨需載入模式）。");
                return true;
            }
            catch (Exception ex)
            {
                UpdateConnectionStatus(false, "連線失敗");
                AddSystemNotice($"連線 MCP Server 失敗：{ex.Message}", isError: true);
                return false;
            }
            finally
            {
                _isConnecting = false;
                _connectBtn.IsEnabled = true;
            }
        }

        private void OnOpenSettingsClick(object sender, RoutedEventArgs e)
        {
            var dlg = new AgentSettingsWindow(_settings);
            if (dlg.ShowDialog() == true && dlg.ResultSettings != null)
            {
                _settings = dlg.ResultSettings;
                AgentSettingsStore.Save(_settings);
                _toolManager.SetMaxLoadedTools(_settings.MaxLoadedTools);
                RefreshQuickCombos();
                UpdateToolsBadge(_toolManager.LoadedToolCount, _toolManager.TotalToolCount);
            }
        }

        private void ResetChat()
        {
            if (_isRunning)
            {
                _turnCts?.Cancel();
            }
            _session.Reset();
            _toolCards.Clear();
            _chatStack.Children.Clear();
            UpdateToolsBadge(0, _toolManager.TotalToolCount);
            AddSystemNotice("已開啟新對話，已載入的工具清單已重置。");
        }

        private void OnInputPreviewKeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.Enter && (Keyboard.Modifiers & ModifierKeys.Shift) == 0)
            {
                e.Handled = true;
                if (!_isRunning)
                    OnSendOrStopClick(sender, e);
            }
        }

        private async void OnSendOrStopClick(object sender, RoutedEventArgs e)
        {
            if (_isRunning)
            {
                _turnCts?.Cancel();
                return;
            }

            string text = _inputBox.Text?.Trim();
            if (string.IsNullOrEmpty(text)) return;

            var profile = _settings.GetActiveProfile();
            if (!profile.IsConfigured)
            {
                AddSystemNotice("尚未設定 API 端點或模型，請先點右上角「設定」填入後再試。", isError: true);
                return;
            }

            if (!_mcpClient.IsConnected)
            {
                bool ok = await ConnectMcpAsync();
                if (!ok) return;
            }

            _inputBox.Text = "";
            AddUserBubble(text);

            _isRunning = true;
            _sendBtn.Content = "停止";
            _sendBtn.Background = CameraManagerTheme.Error;
            _sendBtn.BorderBrush = CameraManagerTheme.Error;

            _turnCts = new CancellationTokenSource();

            try
            {
                await _session.RunUserTurnAsync(
                    text,
                    profile,
                    () => _settings.YoloMode,
                    _settings.MaxSteps,
                    this,
                    _turnCts.Token);
            }
            catch (OperationCanceledException)
            {
                AddSystemNotice("已中止本次回覆。");
            }
            catch (Exception ex)
            {
                AddSystemNotice($"執行失敗：{ex.Message}", isError: true);
                Logger.Error("Built-in Agent 執行失敗", ex);
            }
            finally
            {
                _isRunning = false;
                _turnCts?.Dispose();
                _turnCts = null;
                _sendBtn.Content = "送出";
                _sendBtn.Background = CameraManagerTheme.Accent;
                _sendBtn.BorderBrush = CameraManagerTheme.Accent;
            }
        }

        // ── IAgentUiCallbacks（背景執行緒透過 Dispatcher 更新 WPF） ──

        public void OnAssistantTurnStart()
        {
            Dispatcher.Invoke(() =>
            {
                var box = new TextBox
                {
                    Text = "",
                    IsReadOnly = true,
                    TextWrapping = TextWrapping.Wrap,
                    BorderThickness = new Thickness(0),
                    Background = CameraManagerTheme.Surface,
                    Foreground = CameraManagerTheme.Text,
                    FontFamily = CameraManagerTheme.UiFont,
                    FontSize = CameraManagerTheme.BodyFontSize
                };
                var border = new Border
                {
                    Background = CameraManagerTheme.Surface,
                    BorderBrush = CameraManagerTheme.BorderBrush,
                    BorderThickness = new Thickness(1),
                    CornerRadius = new CornerRadius(8),
                    Padding = new Thickness(10, 8, 10, 8),
                    Margin = new Thickness(0, 0, 24, 8),
                    Child = box
                };
                _currentAssistantBox = box;
                _chatStack.Children.Add(border);
                ScrollToBottom();
            });
        }

        public void OnAssistantTextDelta(string delta)
        {
            Dispatcher.BeginInvoke(new Action(() =>
            {
                if (_currentAssistantBox != null)
                {
                    _currentAssistantBox.AppendText(delta);
                    ScrollToBottom();
                }
            }));
        }

        public void OnAssistantTurnEnd()
        {
            Dispatcher.BeginInvoke(new Action(() =>
            {
                _currentAssistantBox = null;
                ScrollToBottom();
            }));
        }

        public void OnToolCallStarted(string callId, string toolName, string argumentsJson, bool isMetaTool, McpToolInfo toolInfo)
        {
            Dispatcher.Invoke(() =>
            {
                string tag = isMetaTool ? "索引" : (toolInfo?.AccessModeLabel ?? "mcp");
                var headerText = new TextBlock
                {
                    Text = $"⏳ [{tag}] {toolName}",
                    FontSize = 11.5,
                    FontWeight = FontWeights.SemiBold,
                    Foreground = CameraManagerTheme.Text
                };

                var bodyBox = new TextBox
                {
                    Text = $"參數：\n{PrettyJson(argumentsJson)}\n\n執行中…",
                    IsReadOnly = true,
                    TextWrapping = TextWrapping.Wrap,
                    BorderThickness = new Thickness(0),
                    Background = ToolCardBg,
                    Foreground = CameraManagerTheme.SecondaryText,
                    FontFamily = new FontFamily("Consolas, Microsoft JhengHei UI"),
                    FontSize = 11,
                    MaxHeight = 220,
                    VerticalScrollBarVisibility = ScrollBarVisibility.Auto
                };

                var expander = new Expander
                {
                    Header = headerText,
                    Content = bodyBox,
                    IsExpanded = false,
                    Background = ToolCardBg,
                    Padding = new Thickness(4)
                };

                var border = new Border
                {
                    Background = ToolCardBg,
                    BorderBrush = CameraManagerTheme.BorderBrush,
                    BorderThickness = new Thickness(1),
                    CornerRadius = new CornerRadius(6),
                    Padding = new Thickness(6, 4, 6, 4),
                    Margin = new Thickness(0, 0, 12, 6),
                    Child = expander
                };

                _toolCards[callId] = new ToolCardRefs
                {
                    Header = headerText,
                    Body = bodyBox,
                    Container = border,
                    Tag = tag,
                    ArgsPretty = PrettyJson(argumentsJson)
                };

                _chatStack.Children.Add(border);
                ScrollToBottom();
            });
        }

        public void OnToolCallCompleted(string callId, string toolName, string resultText, bool isError)
        {
            Dispatcher.BeginInvoke(new Action(() =>
            {
                if (_toolCards.TryGetValue(callId, out var card))
                {
                    card.Header.Text = $"{(isError ? "✖" : "✔")} [{card.Tag}] {toolName}";
                    card.Header.Foreground = isError ? CameraManagerTheme.Error : CameraManagerTheme.Ok;
                    if (isError)
                        card.Container.Background = ErrCardBg;

                    string displayResult = resultText ?? "";
                    if (displayResult.Length > 4000)
                        displayResult = displayResult.Substring(0, 4000) + "\n…（已截斷顯示）";

                    card.Body.Text = $"參數：\n{card.ArgsPretty}\n\n結果：\n{displayResult}";
                    ScrollToBottom();
                }
            }));
        }

        public Task<bool> RequestToolApprovalAsync(string toolName, string argumentsJson, McpToolInfo toolInfo, CancellationToken ct)
        {
            var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            ct.Register(() => tcs.TrySetCanceled(ct));

            Dispatcher.BeginInvoke(new Action(() =>
            {
                bool destructive = toolInfo?.DestructiveHint ?? false;
                bool readOnly = toolInfo?.ReadOnlyHint ?? false;
                string titleText = destructive
                    ? $"⚠ 破壞性操作確認：{toolName}"
                    : (readOnly ? $"🔍 查詢工具確認：{toolName}" : $"✏ 模型寫入確認：{toolName}");
                var cardStack = new StackPanel { Background = WarnCardBg };

                cardStack.Children.Add(new TextBlock
                {
                    Text = titleText,
                    FontWeight = FontWeights.Bold,
                    Foreground = destructive ? CameraManagerTheme.Error : (readOnly ? CameraManagerTheme.Accent : CameraManagerTheme.Warning),
                    Margin = new Thickness(0, 0, 0, 4)
                });

                cardStack.Children.Add(new TextBox
                {
                    Text = PrettyJson(argumentsJson),
                    IsReadOnly = true,
                    TextWrapping = TextWrapping.Wrap,
                    MaxHeight = 140,
                    VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                    Background = CameraManagerTheme.Surface,
                    BorderBrush = CameraManagerTheme.BorderBrush,
                    FontFamily = new FontFamily("Consolas, Microsoft JhengHei UI"),
                    FontSize = 11,
                    Padding = new Thickness(6, 4, 6, 4),
                    Margin = new Thickness(0, 0, 0, 8)
                });

                var btnRow = new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    HorizontalAlignment = HorizontalAlignment.Right,
                    Background = WarnCardBg
                };
                var approveBtn = MakeSmallButton("允許執行", true);
                var rejectBtn = MakeSmallButton("拒絕", false);
                rejectBtn.Margin = new Thickness(6, 0, 0, 0);

                var statusTxt = new TextBlock
                {
                    FontSize = 11,
                    Foreground = CameraManagerTheme.SecondaryText,
                    VerticalAlignment = VerticalAlignment.Center,
                    Margin = new Thickness(0, 0, 8, 0)
                };

                approveBtn.Click += (s, e) =>
                {
                    approveBtn.IsEnabled = false;
                    rejectBtn.IsEnabled = false;
                    statusTxt.Text = "已允許";
                    tcs.TrySetResult(true);
                };
                rejectBtn.Click += (s, e) =>
                {
                    approveBtn.IsEnabled = false;
                    rejectBtn.IsEnabled = false;
                    statusTxt.Text = "已拒絕";
                    tcs.TrySetResult(false);
                };

                btnRow.Children.Add(statusTxt);
                btnRow.Children.Add(approveBtn);
                btnRow.Children.Add(rejectBtn);
                cardStack.Children.Add(btnRow);

                var border = new Border
                {
                    Background = WarnCardBg,
                    BorderBrush = destructive ? CameraManagerTheme.Error : CameraManagerTheme.Warning,
                    BorderThickness = new Thickness(1),
                    CornerRadius = new CornerRadius(8),
                    Padding = new Thickness(10, 8, 10, 8),
                    Margin = new Thickness(0, 0, 12, 8),
                    Child = cardStack
                };

                _chatStack.Children.Add(border);
                ScrollToBottom();
            }));

            return tcs.Task;
        }

        public void OnToolsCountChanged(int loadedCount, int totalCount)
        {
            Dispatcher.BeginInvoke(new Action(() => UpdateToolsBadge(loadedCount, totalCount)));
        }

        // ── UI Helpers ──

        private void UpdateConnectionStatus(bool connected, string label)
        {
            _statusDot.Fill = connected ? CameraManagerTheme.Ok : CameraManagerTheme.SecondaryText;
            _statusLabel.Text = label;
            _connectBtn.Content = connected ? "中斷" : "連線 MCP";
            _connectBtn.Background = connected ? CameraManagerTheme.Surface : CameraManagerTheme.Accent;
            _connectBtn.Foreground = connected ? CameraManagerTheme.Text : CameraManagerTheme.WhiteText;
            _connectBtn.BorderBrush = connected ? CameraManagerTheme.BorderBrush : CameraManagerTheme.Accent;
        }

        private void UpdateToolsBadge(int loaded, int total)
        {
            _toolsBadge.Text = $"隨需工具：已載入 {loaded} / 共 {total} 支（上限 {_settings.MaxLoadedTools}）";
        }

        private void AddUserBubble(string text)
        {
            var box = new TextBox
            {
                Text = text,
                IsReadOnly = true,
                TextWrapping = TextWrapping.Wrap,
                BorderThickness = new Thickness(0),
                Background = UserBubbleBg,
                Foreground = CameraManagerTheme.Text,
                FontFamily = CameraManagerTheme.UiFont,
                FontSize = CameraManagerTheme.BodyFontSize
            };
            var border = new Border
            {
                Background = UserBubbleBg,
                BorderBrush = CameraManagerTheme.BorderBrush,
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(8),
                Padding = new Thickness(10, 8, 10, 8),
                Margin = new Thickness(28, 0, 0, 8),
                Child = box
            };
            _chatStack.Children.Add(border);
            ScrollToBottom();
        }

        private void AddSystemNotice(string text, bool isError = false)
        {
            var tb = new TextBlock
            {
                Text = text,
                TextWrapping = TextWrapping.Wrap,
                FontSize = CameraManagerTheme.SecondaryFontSize,
                Foreground = isError ? CameraManagerTheme.Error : CameraManagerTheme.SecondaryText
            };
            var border = new Border
            {
                Background = isError ? ErrCardBg : ToolCardBg,
                BorderBrush = isError ? CameraManagerTheme.Error : CameraManagerTheme.BorderBrush,
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(6),
                Padding = new Thickness(8, 6, 8, 6),
                Margin = new Thickness(0, 0, 0, 8),
                Child = tb
            };
            _chatStack.Children.Add(border);
            ScrollToBottom();
        }

        private void ScrollToBottom()
        {
            _chatScroll.ScrollToEnd();
        }

        private static Button MakeSmallButton(string text, bool primary) => new Button
        {
            Content = text,
            Height = 26,
            Padding = new Thickness(9, 0, 9, 0),
            FontSize = 11.5,
            Background = primary ? CameraManagerTheme.Accent : CameraManagerTheme.Surface,
            Foreground = primary ? CameraManagerTheme.WhiteText : CameraManagerTheme.Text,
            BorderBrush = primary ? CameraManagerTheme.Accent : CameraManagerTheme.BorderBrush,
            Cursor = Cursors.Hand
        };

        private static string PrettyJson(string raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return "{}";
            try
            {
                return JToken.Parse(raw).ToString(Formatting.Indented);
            }
            catch
            {
                return raw;
            }
        }

        private static Brush FreezeBrush(string hex)
        {
            var b = new SolidColorBrush((WpfColor)ColorConverter.ConvertFromString(hex));
            b.Freeze();
            return b;
        }

        private class ToolCardRefs
        {
            public TextBlock Header;
            public TextBox Body;
            public Border Container;
            public string Tag;
            public string ArgsPretty;
        }
    }
}
