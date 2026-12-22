using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using RevitMCP.Agent;
using RevitMCP.Configuration;
using RevitMCP.Core;
using RevitMCP.Telemetry;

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
        private readonly KnowledgeIndexManager _knowledgeManager;
        private readonly OnDemandToolManager _toolManager;
        private readonly OpenAiCompatClient _llmClient;
        private readonly AgentSession _session;

        private CancellationTokenSource _turnCts;
        private bool _isRunning;
        private bool _isConnecting;
        private bool _userDisconnectedManually;
        private string _conversationId = ConversationStore.CreateNewId();
        private string _conversationTitle = "";
        private DateTime _conversationCreatedAtUtc = DateTime.UtcNow;
        private string _activeDocKey = "";
        private string _activeDocName = "";
        private bool _hasSyncedInitialDoc;

        // 串流文字緩衝：避免每個 token 都排 Dispatcher 或重畫 FlowDocument 導致 UI 執行緒卡死
        private readonly object _streamLock = new object();
        private readonly StringBuilder _streamBuffer = new StringBuilder();
        private int _streamFlushScheduled;
        private Border _currentAssistantBorder;
        private TextBox _currentStreamingBox;

        private ToolGroupRefs _activeToolGroup;
        private readonly Dictionary<string, ToolCardRefs> _toolCards = new Dictionary<string, ToolCardRefs>();

        // UI 控制項
        private readonly WpfEllipse _statusDot;
        private readonly TextBlock _statusLabel;
        private readonly TextBlock _docBadge;
        private readonly Button _connectBtn;
        private readonly ComboBox _profileQuickCombo;
        private readonly Button _yoloBtn;
        private readonly ScrollViewer _chatScroll;
        private readonly StackPanel _chatStack;
        private readonly TextBlock _toolsBadge;
        private readonly TextBlock _contextUsageText;
        private readonly System.Windows.Shapes.Path _contextRingArc;
        private readonly WpfGrid _contextRingHost;
        private readonly Button _compactBtn;
        private readonly TextBox _inputBox;
        private readonly Button _sendBtn;
        private bool _suppressQuickCombo;

        public AgentPanelControl()
        {
            _settings = AgentSettingsStore.Load();
            _mcpClient = new McpStdioClient();
            _knowledgeManager = new KnowledgeIndexManager();
            _knowledgeManager.LoadFromProjectRoot(AgentSettingsStore.ResolveProjectRoot(_settings));
            _toolManager = new OnDemandToolManager(_settings.MaxLoadedTools, _knowledgeManager);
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
            var historyBtn = MakeSmallButton("歷史", false);
            historyBtn.Margin = new Thickness(4, 0, 0, 0);
            historyBtn.ToolTip = "檢視、切換、重新命名或刪除過往對話";
            historyBtn.Click += OnOpenHistoryClick;
            var settingsBtn = MakeSmallButton("設定", false);
            settingsBtn.Margin = new Thickness(4, 0, 0, 0);
            settingsBtn.Click += OnOpenSettingsClick;

            rightBtns.Children.Add(_connectBtn);
            rightBtns.Children.Add(newChatBtn);
            rightBtns.Children.Add(historyBtn);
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

            _yoloBtn = new Button
            {
                Height = 24,
                MinWidth = 84,
                Padding = new Thickness(8, 0, 8, 0),
                FontSize = 11,
                FontWeight = FontWeights.SemiBold,
                Cursor = Cursors.Hand
            };
            _yoloBtn.Click += OnYoloClicked;
            WpfGrid.SetColumn(_yoloBtn, 2);
            quickGrid.Children.Add(_yoloBtn);

            headerStack.Children.Add(quickGrid);

            // 第三列：目前綁定檔案標籤
            _docBadge = new TextBlock
            {
                Text = "📄 未開啟檔案",
                FontSize = 10.5,
                Foreground = CameraManagerTheme.SecondaryText,
                Margin = new Thickness(0, 4, 0, 0),
                TextTrimming = TextTrimming.CharacterEllipsis
            };
            headerStack.Children.Add(_docBadge);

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

            // 狀態列：左側隨需工具數 ＋ 右側「圓圈血條 + 上下文用量 + 壓縮按鈕」
            var statusStrip = new DockPanel
            {
                Margin = new Thickness(0, 0, 0, 6),
                Background = CameraManagerTheme.Surface
            };

            var ctxRight = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                VerticalAlignment = VerticalAlignment.Center,
                Background = CameraManagerTheme.Surface
            };

            // 圓圈血條 (22x22)
            _contextRingHost = new WpfGrid
            {
                Width = 22,
                Height = 22,
                Margin = new Thickness(0, 0, 5, 0),
                VerticalAlignment = VerticalAlignment.Center,
                Background = CameraManagerTheme.Surface,
                ToolTip = "上下文用量（達 80% 自動壓縮）"
            };
            var ringTrack = new WpfEllipse
            {
                Width = 18,
                Height = 18,
                Stroke = CameraManagerTheme.GridDivider,
                StrokeThickness = 3,
                Fill = Brushes.Transparent,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            };
            _contextRingArc = new System.Windows.Shapes.Path
            {
                Stroke = CameraManagerTheme.Accent,
                StrokeThickness = 3,
                StrokeStartLineCap = PenLineCap.Round,
                StrokeEndLineCap = PenLineCap.Round,
                Fill = Brushes.Transparent
            };
            _contextRingHost.Children.Add(ringTrack);
            _contextRingHost.Children.Add(_contextRingArc);

            _contextUsageText = new TextBlock
            {
                Text = "0 / 128k",
                FontSize = 11,
                Foreground = CameraManagerTheme.SecondaryText,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 6, 0)
            };

            _compactBtn = MakeSmallButton("壓縮", false);
            _compactBtn.Height = 20;
            _compactBtn.FontSize = 10.5;
            _compactBtn.Padding = new Thickness(7, 0, 7, 0);
            _compactBtn.ToolTip = "手動壓縮先前對話歷史以釋放上下文（達 80% 時亦會自動壓縮）";
            _compactBtn.Click += OnManualCompactClick;

            ctxRight.Children.Add(_contextRingHost);
            ctxRight.Children.Add(_contextUsageText);
            ctxRight.Children.Add(_compactBtn);
            DockPanel.SetDock(ctxRight, Dock.Right);
            statusStrip.Children.Add(ctxRight);

            _toolsBadge = new TextBlock
            {
                Text = "工具 0/0",
                FontSize = 11,
                Foreground = CameraManagerTheme.SecondaryText,
                VerticalAlignment = VerticalAlignment.Center,
                TextTrimming = TextTrimming.CharacterEllipsis
            };
            statusStrip.Children.Add(_toolsBadge);
            inputStack.Children.Add(statusStrip);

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
            UpdateContextUsageDisplay(_session.GetContextUsage(_settings.GetActiveProfile()));
            TryBackfillProfileContextAsync(_settings.GetActiveProfile());

            // 無論是從 Ribbon、檢視→使用者介面，或 Revit 啟動時自動展開，只要面板顯示就自動啟動並連線 MCP
            Loaded += OnPanelLoadedOrShown;
            IsVisibleChanged += OnPanelIsVisibleChanged;
        }

        private void OnPanelLoadedOrShown(object sender, RoutedEventArgs e)
        {
            if (IsVisible && !_userDisconnectedManually)
                TriggerAutoConnect();
        }

        private void OnPanelIsVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
        {
            if (IsVisible && !_userDisconnectedManually)
                TriggerAutoConnect();
        }

        /// <summary>
        /// 開啟「AI 助手」面板時呼叫：自動啟動 Revit MCP 服務並連線本機 MCP Server。
        /// </summary>
        public void TriggerAutoConnect(bool resetManualDisconnect = false)
        {
            if (resetManualDisconnect)
                _userDisconnectedManually = false;

            Dispatcher.BeginInvoke(new Action(async () =>
            {
                if (_mcpClient.IsConnected || _isConnecting) return;
                await ConnectMcpAsync(silentSuccessNotice: true);
            }));
        }

        public void Shutdown()
        {
            try { SaveCurrentConversationIfNonEmpty(); } catch { }
            try { _turnCts?.Cancel(); } catch { }
            try { _mcpClient.Dispose(); } catch { }
        }

        /// <summary>
        /// 當 Revit 作用中文件切換時由 Application (Idling) 呼叫：
        /// 自動保存前一個檔案的對話，並自動載入新檔案最近一次對話（若無則開啟乾淨新對話）。
        /// </summary>
        public void OnActiveDocumentChanged(string docKey, string docName)
        {
            string normalizedKey = docKey ?? "";
            string normalizedName = docName ?? "";

            Dispatcher.BeginInvoke(new Action(() =>
            {
                if (_hasSyncedInitialDoc &&
                    string.Equals(_activeDocKey, normalizedKey, StringComparison.OrdinalIgnoreCase))
                {
                    if (!string.Equals(_activeDocName, normalizedName, StringComparison.Ordinal))
                    {
                        _activeDocName = normalizedName;
                        UpdateDocBadge();
                    }
                    return;
                }

                // 若剛啟動且尚未有任何對話內容，直接綁定初始檔案並載入其最近對話
                if (_hasSyncedInitialDoc)
                {
                    if (_isRunning)
                    {
                        try { _turnCts?.Cancel(); } catch { }
                    }
                    SaveCurrentConversationIfNonEmpty();
                }

                _hasSyncedInitialDoc = true;
                _activeDocKey = normalizedKey;
                _activeDocName = normalizedName;
                UpdateDocBadge();

                if (string.IsNullOrEmpty(_activeDocKey))
                {
                    StartFreshBlankConversation();
                    return;
                }

                var latest = ConversationStore.GetLatestForDocument(_activeDocKey);
                if (latest != null)
                {
                    LoadConversationRecord(latest);
                }
                else
                {
                    StartFreshBlankConversation();
                }
            }));
        }

        /// <summary>
        /// 另存新檔（Save As）時由 Application (Idling) 呼叫：將目前進行中的對話歸屬遷移至新檔案路徑。
        /// </summary>
        public void OnActiveDocumentSavedAs(string oldDocKey, string newDocKey, string newDocName)
        {
            string oldKey = oldDocKey ?? "";
            string newKey = newDocKey ?? "";
            string newName = newDocName ?? "";

            Dispatcher.BeginInvoke(new Action(() =>
            {
                if (string.IsNullOrEmpty(newKey)) return;

                if (string.IsNullOrEmpty(_activeDocKey) ||
                    string.Equals(_activeDocKey, oldKey, StringComparison.OrdinalIgnoreCase))
                {
                    _hasSyncedInitialDoc = true;
                    _activeDocKey = newKey;
                    _activeDocName = newName;
                    UpdateDocBadge();

                    if (_session.MessageCount > 1)
                    {
                        ConversationStore.RebindDocument(_conversationId, _activeDocKey, _activeDocName);
                        SaveCurrentConversationIfNonEmpty();
                    }
                }
            }));
        }

        private void UpdateDocBadge()
        {
            if (string.IsNullOrEmpty(_activeDocKey))
            {
                _docBadge.Text = "📄 未開啟檔案";
                _docBadge.ToolTip = "尚未開啟 Revit 檔案";
            }
            else
            {
                string display = string.IsNullOrWhiteSpace(_activeDocName) ? _activeDocKey : _activeDocName;
                _docBadge.Text = $"📄 {display}";
                _docBadge.ToolTip = $"對話綁定檔案：{_activeDocKey}";
            }
        }

        private void StartFreshBlankConversation()
        {
            _session.Reset();
            _conversationId = ConversationStore.CreateNewId();
            _conversationTitle = "";
            _conversationCreatedAtUtc = DateTime.UtcNow;
            _toolCards.Clear();
            _activeToolGroup = null;
            _chatStack.Children.Clear();
            UpdateToolsBadge(0, _toolManager.TotalToolCount);
            UpdateContextUsageDisplay(_session.GetContextUsage(_settings.GetActiveProfile()));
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
                UpdateContextUsageDisplay(_session.GetContextUsage(p));
                TryBackfillProfileContextAsync(p);
            }
        }

        private async void TryBackfillProfileContextAsync(AgentProviderProfile profile)
        {
            if (profile == null || !profile.IsConfigured || profile.ContextWindow.HasValue)
                return;

            try
            {
                int? ctx = await _llmClient.TryFetchModelContextAsync(profile.BaseUrl, profile.ApiKey, profile.Model);
                if (!ctx.HasValue)
                {
                    var discovery = await _llmClient.FetchModelsAsync(profile.BaseUrl, profile.ApiKey);
                    var match = discovery.Models.FirstOrDefault(m =>
                        string.Equals(m.Id, profile.Model, StringComparison.OrdinalIgnoreCase));
                    ctx = match?.ContextWindow;
                }

                if (ctx.HasValue && ctx.Value > 0)
                {
                    profile.ContextWindow = ctx.Value;
                    try { AgentSettingsStore.Save(_settings); } catch { }
                    Dispatcher.BeginInvoke(new Action(() =>
                    {
                        RefreshQuickCombos();
                        UpdateContextUsageDisplay(_session.GetContextUsage(_settings.GetActiveProfile()));
                    }));
                }
            }
            catch { }
        }

        private void OnYoloClicked(object sender, RoutedEventArgs e)
        {
            bool enabled = !_settings.YoloMode;
            _settings.YoloMode = enabled;
            UpdateYoloButtonVisual(enabled);
            try { AgentSettingsStore.Save(_settings); } catch { }
        }

        private void UpdateYoloButtonVisual(bool enabled)
        {
            if (enabled)
            {
                _yoloBtn.Content = "⚡ YOLO: 開";
                _yoloBtn.Background = CameraManagerTheme.Accent;
                _yoloBtn.Foreground = CameraManagerTheme.WhiteText;
                _yoloBtn.BorderBrush = CameraManagerTheme.Accent;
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
                _userDisconnectedManually = true;
                _mcpClient.Disconnect();
                UpdateConnectionStatus(false, "已中斷 MCP");
                return;
            }

            _userDisconnectedManually = false;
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
                try
                {
                    RevitMcpTelemetry.ApplySettings(_settings.Telemetry?.ToOptions());
                }
                catch { }
                _knowledgeManager.LoadFromProjectRoot(AgentSettingsStore.ResolveProjectRoot(_settings));
                _toolManager.SetMaxLoadedTools(_settings.MaxLoadedTools);
                RefreshQuickCombos();
                UpdateToolsBadge(_toolManager.LoadedToolCount, _toolManager.TotalToolCount);
                UpdateContextUsageDisplay(_session.GetContextUsage(_settings.GetActiveProfile()));
            }
        }

        private void ResetChat()
        {
            if (_isRunning)
            {
                _turnCts?.Cancel();
            }
            SaveCurrentConversationIfNonEmpty();

            _session.Reset();
            _conversationId = ConversationStore.CreateNewId();
            _conversationTitle = "";
            _conversationCreatedAtUtc = DateTime.UtcNow;
            _toolCards.Clear();
            _activeToolGroup = null;
            _chatStack.Children.Clear();
            UpdateToolsBadge(0, _toolManager.TotalToolCount);
            UpdateContextUsageDisplay(_session.GetContextUsage(_settings.GetActiveProfile()));
            AddSystemNotice("已開啟新對話，已載入的工具清單與上下文已重置。");
        }

        private void OnOpenHistoryClick(object sender, RoutedEventArgs e)
        {
            if (_isRunning) return;
            SaveCurrentConversationIfNonEmpty();

            var dlg = new ConversationHistoryWindow(_conversationId, _activeDocKey, _activeDocName);
            bool? ok = dlg.ShowDialog();

            if (dlg.ActiveConversationDeleted && string.IsNullOrEmpty(dlg.SelectedConversationIdToLoad))
            {
                _session.Reset();
                _conversationId = ConversationStore.CreateNewId();
                _conversationTitle = "";
                _conversationCreatedAtUtc = DateTime.UtcNow;
                _toolCards.Clear();
                _activeToolGroup = null;
                _chatStack.Children.Clear();
                UpdateToolsBadge(0, _toolManager.TotalToolCount);
                UpdateContextUsageDisplay(_session.GetContextUsage(_settings.GetActiveProfile()));
                return;
            }

            if (ok != true) return;

            if (dlg.RequestNewChat)
            {
                ResetChat();
                return;
            }

            if (!string.IsNullOrEmpty(dlg.SelectedConversationIdToLoad))
            {
                var rec = ConversationStore.Load(dlg.SelectedConversationIdToLoad);
                if (rec != null)
                    LoadConversationRecord(rec);
            }
        }

        private void SaveCurrentConversationIfNonEmpty()
        {
            if (_session.MessageCount <= 1) return;
            var msgs = _session.ExportMessages();
            if (string.IsNullOrWhiteSpace(_conversationTitle))
                _conversationTitle = ConversationStore.DeriveTitleFromMessages(msgs);

            ConversationStore.Save(new ConversationRecord
            {
                Id = _conversationId,
                Title = _conversationTitle,
                DocumentKey = _activeDocKey,
                DocumentName = _activeDocName,
                CreatedAtUtc = _conversationCreatedAtUtc,
                UpdatedAtUtc = DateTime.UtcNow,
                Messages = msgs,
                LoadedTools = _toolManager.LoadedToolNames.ToList()
            });
        }

        private void LoadConversationRecord(ConversationRecord rec)
        {
            _conversationId = rec.Id;
            _conversationTitle = rec.Title ?? "";
            _conversationCreatedAtUtc = rec.CreatedAtUtc;

            _session.ImportMessages(rec.Messages);
            _toolManager.RestoreLoadedTools(rec.LoadedTools);
            _toolCards.Clear();
            _activeToolGroup = null;
            _chatStack.Children.Clear();

            // 重建歷史對話 UI
            var toolResultsById = new Dictionary<string, string>(StringComparer.Ordinal);
            if (rec.Messages != null)
            {
                foreach (var m in rec.Messages)
                {
                    if (string.Equals(m["role"]?.Value<string>(), "tool", StringComparison.OrdinalIgnoreCase))
                    {
                        string tcId = m["tool_call_id"]?.Value<string>();
                        if (!string.IsNullOrEmpty(tcId))
                            toolResultsById[tcId] = m["content"]?.Value<string>() ?? "";
                    }
                }

                foreach (var m in rec.Messages)
                {
                    string role = m["role"]?.Value<string>() ?? "";
                    string content = m["content"]?.Value<string>() ?? "";

                    if (role == "system" || role == "tool") continue;

                    if (role == "user")
                    {
                        if (content.StartsWith("[先前對話壓縮摘要]", StringComparison.Ordinal))
                        {
                            AddSystemNotice("🗜 已載入先前壓縮摘要（上下文已保留）");
                            continue;
                        }
                        int hintIdx = content.IndexOf("\n\n[系統提示：", StringComparison.Ordinal);
                        if (hintIdx > 0) content = content.Substring(0, hintIdx);
                        _activeToolGroup = null;
                        AddUserBubble(content);
                    }
                    else if (role == "assistant")
                    {
                        if (!string.IsNullOrWhiteSpace(content))
                        {
                            _activeToolGroup = null;
                            AddStaticAssistantMarkdownBubble(content);
                        }

                        if (m["tool_calls"] is JArray tcs && tcs.Count > 0)
                        {
                            foreach (var tc in tcs)
                            {
                                string id = tc["id"]?.Value<string>() ?? Guid.NewGuid().ToString("N");
                                string fnName = tc["function"]?["name"]?.Value<string>() ?? "tool";
                                string fnArgs = tc["function"]?["arguments"]?.Value<string>() ?? "{}";
                                _toolManager.TryGetTool(fnName, out var tInfo);
                                OnToolCallStarted(id, fnName, fnArgs, _toolManager.IsMetaTool(fnName), tInfo);
                                string res = toolResultsById.TryGetValue(id, out var r) ? r : "";
                                bool err = res.StartsWith("Error:", StringComparison.OrdinalIgnoreCase) || res.Contains("\"error\"");
                                OnToolCallCompleted(id, fnName, res, err);
                            }
                        }
                    }
                }
            }

            UpdateToolsBadge(_toolManager.LoadedToolCount, _toolManager.TotalToolCount);
            UpdateContextUsageDisplay(_session.GetContextUsage(_settings.GetActiveProfile()));
            ScrollToBottom();
        }

        private void AddStaticAssistantMarkdownBubble(string markdown)
        {
            var viewer = new FlowDocumentScrollViewer
            {
                Document = MarkdownFlowRenderer.Render(markdown),
                VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
                IsToolBarVisible = false,
                Background = CameraManagerTheme.Surface,
                BorderThickness = new Thickness(0),
                Padding = new Thickness(0)
            };
            viewer.PreviewMouseWheel += OnInnerPreviewMouseWheel;

            var border = new Border
            {
                Background = CameraManagerTheme.Surface,
                BorderBrush = CameraManagerTheme.BorderBrush,
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(8),
                Padding = new Thickness(10, 8, 10, 8),
                Margin = new Thickness(0, 0, 18, 8),
                Child = viewer
            };
            _chatStack.Children.Add(border);
        }

        private async void OnManualCompactClick(object sender, RoutedEventArgs e)
        {
            if (_isRunning) return;
            var profile = _settings.GetActiveProfile();
            if (!profile.IsConfigured)
            {
                AddSystemNotice("尚未設定 API 端點與模型，無法執行摘要壓縮。", isError: true);
                return;
            }
            if (_session.MessageCount <= 3)
            {
                AddSystemNotice("目前對話內容尚少，暫無需壓縮。");
                return;
            }

            _compactBtn.IsEnabled = false;
            _compactBtn.Content = "壓縮中…";
            try
            {
                bool compacted = await _session.CompactManualAsync(profile, this, CancellationToken.None);
                if (!compacted)
                    AddSystemNotice("目前沒有可壓縮的歷史對話。");
            }
            catch (Exception ex)
            {
                AddSystemNotice($"壓縮失敗：{ex.Message}", isError: true);
            }
            finally
            {
                _compactBtn.Content = "壓縮";
                _compactBtn.IsEnabled = true;
            }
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
            _activeToolGroup = null;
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
                SaveCurrentConversationIfNonEmpty();
            }
        }

        // ── IAgentUiCallbacks（背景執行緒透過非同步 BeginInvoke 更新 WPF，避免死鎖與 UI 卡死） ──

        public void OnAssistantTurnStart()
        {
            lock (_streamLock)
            {
                _streamBuffer.Clear();
            }
            Interlocked.Exchange(ref _streamFlushScheduled, 0);

            Dispatcher.BeginInvoke(new Action(() =>
            {
                _activeToolGroup = null;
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
                    Margin = new Thickness(0, 0, 18, 8),
                    Child = box
                };
                _currentAssistantBorder = border;
                _currentStreamingBox = box;
                _chatStack.Children.Add(border);
                ScrollToBottom();
            }), DispatcherPriority.Background);
        }

        public void OnAssistantTextDelta(string delta)
        {
            if (string.IsNullOrEmpty(delta)) return;

            lock (_streamLock)
            {
                _streamBuffer.Append(delta);
            }

            // 合併排程：同時最多只排 1 個 UI 更新，絕不塞爆 WPF Dispatcher 佇列
            if (Interlocked.CompareExchange(ref _streamFlushScheduled, 1, 0) == 0)
            {
                Dispatcher.BeginInvoke(new Action(() =>
                {
                    Interlocked.Exchange(ref _streamFlushScheduled, 0);
                    string snapshot;
                    lock (_streamLock)
                    {
                        snapshot = _streamBuffer.ToString();
                    }
                    if (_currentStreamingBox != null)
                    {
                        _currentStreamingBox.Text = snapshot;
                        ScrollToBottom();
                    }
                }), DispatcherPriority.Background);
            }
        }

        public void OnAssistantTurnEnd()
        {
            string finalMarkdown;
            lock (_streamLock)
            {
                finalMarkdown = _streamBuffer.ToString();
                _streamBuffer.Clear();
            }
            Interlocked.Exchange(ref _streamFlushScheduled, 0);

            Dispatcher.BeginInvoke(new Action(() =>
            {
                if (_currentAssistantBorder != null && !string.IsNullOrEmpty(finalMarkdown))
                {
                    try
                    {
                        var viewer = new FlowDocumentScrollViewer
                        {
                            Document = MarkdownFlowRenderer.Render(finalMarkdown),
                            VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
                            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
                            IsToolBarVisible = false,
                            Background = CameraManagerTheme.Surface,
                            BorderThickness = new Thickness(0),
                            Padding = new Thickness(0)
                        };
                        viewer.PreviewMouseWheel += OnInnerPreviewMouseWheel;
                        _currentAssistantBorder.Child = viewer;
                    }
                    catch (Exception ex)
                    {
                        Logger.Error($"Markdown 渲染失敗（保留純文字顯示）: {ex.Message}");
                    }
                }
                _currentAssistantBorder = null;
                _currentStreamingBox = null;
                ScrollToBottom();
            }), DispatcherPriority.Background);
        }

        public void OnToolCallStarted(string callId, string toolName, string argumentsJson, bool isMetaTool, McpToolInfo toolInfo)
        {
            Dispatcher.BeginInvoke(new Action(() =>
            {
                if (_activeToolGroup == null)
                {
                    var groupHeader = new TextBlock
                    {
                        Text = $"⏳ 使用 {toolName} ×1",
                        FontSize = 11.5,
                        FontWeight = FontWeights.SemiBold,
                        Foreground = CameraManagerTheme.Text,
                        TextWrapping = TextWrapping.Wrap
                    };

                    var itemsStack = new StackPanel
                    {
                        Background = ToolCardBg,
                        Margin = new Thickness(4, 4, 0, 2)
                    };

                    var groupExpander = new Expander
                    {
                        Header = groupHeader,
                        Content = itemsStack,
                        IsExpanded = false,
                        Background = ToolCardBg,
                        Padding = new Thickness(4)
                    };

                    var groupBorder = new Border
                    {
                        Background = ToolCardBg,
                        BorderBrush = CameraManagerTheme.BorderBrush,
                        BorderThickness = new Thickness(1),
                        CornerRadius = new CornerRadius(6),
                        Padding = new Thickness(6, 4, 6, 4),
                        Margin = new Thickness(0, 0, 12, 8),
                        Child = groupExpander
                    };

                    _activeToolGroup = new ToolGroupRefs
                    {
                        Header = groupHeader,
                        ItemsStack = itemsStack,
                        Container = groupBorder
                    };
                    _chatStack.Children.Add(groupBorder);
                }

                string tag = isMetaTool ? "索引" : (toolInfo?.AccessModeLabel ?? "mcp");
                var itemHeader = new TextBlock
                {
                    Text = $"⏳ [{tag}] {toolName}",
                    FontSize = 11,
                    FontWeight = FontWeights.Medium,
                    Foreground = CameraManagerTheme.Text
                };

                var bodyBox = new TextBox
                {
                    Text = $"參數：\n{PrettyJson(argumentsJson)}\n\n執行中…",
                    IsReadOnly = true,
                    TextWrapping = TextWrapping.Wrap,
                    BorderThickness = new Thickness(0),
                    Background = CameraManagerTheme.Surface,
                    Foreground = CameraManagerTheme.SecondaryText,
                    FontFamily = new FontFamily("Consolas, Microsoft JhengHei UI"),
                    FontSize = 10.8,
                    MaxHeight = 200,
                    VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                    Padding = new Thickness(6, 4, 6, 4)
                };

                var itemExpander = new Expander
                {
                    Header = itemHeader,
                    Content = bodyBox,
                    IsExpanded = false,
                    Background = ToolCardBg,
                    Margin = new Thickness(0, 2, 0, 2)
                };

                var cardRef = new ToolCardRefs
                {
                    Group = _activeToolGroup,
                    ToolName = toolName,
                    Header = itemHeader,
                    Body = bodyBox,
                    Tag = tag,
                    ArgsPretty = PrettyJson(argumentsJson),
                    IsCompleted = false,
                    IsError = false
                };

                _activeToolGroup.Items.Add(cardRef);
                _activeToolGroup.ItemsStack.Children.Add(itemExpander);
                _toolCards[callId] = cardRef;
                UpdateToolGroupHeader(_activeToolGroup);
                ScrollToBottom();
            }), DispatcherPriority.Background);
        }

        public void OnToolCallCompleted(string callId, string toolName, string resultText, bool isError)
        {
            Dispatcher.BeginInvoke(new Action(() =>
            {
                if (_toolCards.TryGetValue(callId, out var card))
                {
                    card.IsCompleted = true;
                    card.IsError = isError;
                    card.Header.Text = $"{(isError ? "✖" : "✔")} [{card.Tag}] {toolName}";
                    card.Header.Foreground = isError ? CameraManagerTheme.Error : CameraManagerTheme.Ok;

                    string displayResult = resultText ?? "";
                    if (displayResult.Length > 4000)
                        displayResult = displayResult.Substring(0, 4000) + "\n…（已截斷顯示）";

                    card.Body.Text = $"參數：\n{card.ArgsPretty}\n\n結果：\n{displayResult}";
                    UpdateToolGroupHeader(card.Group);
                    ScrollToBottom();
                }
            }));
        }

        private static void UpdateToolGroupHeader(ToolGroupRefs group)
        {
            if (group == null || group.Items.Count == 0) return;

            int total = group.Items.Count;
            bool anyPending = group.Items.Any(i => !i.IsCompleted);
            bool anyError = group.Items.Any(i => i.IsError);

            string icon = anyPending ? "⏳" : (anyError ? "⚠" : "✔");

            // 統計各工具出現次數（依首次出現順序）
            var counts = new List<KeyValuePair<string, int>>();
            var indexMap = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            foreach (var item in group.Items)
            {
                if (indexMap.TryGetValue(item.ToolName, out int idx))
                {
                    counts[idx] = new KeyValuePair<string, int>(counts[idx].Key, counts[idx].Value + 1);
                }
                else
                {
                    indexMap[item.ToolName] = counts.Count;
                    counts.Add(new KeyValuePair<string, int>(item.ToolName, 1));
                }
            }

            string summary;
            if (counts.Count == 1)
            {
                summary = $"使用 {counts[0].Key} 工具 ×{total}";
            }
            else if (counts.Count <= 3)
            {
                string parts = string.Join("、", counts.Select(kv => kv.Value > 1 ? $"{kv.Key} ×{kv.Value}" : kv.Key));
                summary = $"使用 {parts}（共 ×{total}）";
            }
            else
            {
                string firstTwo = $"{counts[0].Key}、{counts[1].Key}";
                summary = $"使用 {firstTwo} 等 {counts.Count} 種工具 ×{total}";
            }

            group.Header.Text = $"{icon} {summary}";
            group.Header.Foreground = anyPending
                ? CameraManagerTheme.Text
                : (anyError ? CameraManagerTheme.Error : CameraManagerTheme.Ok);
            if (!anyPending && anyError)
                group.Container.Background = ErrCardBg;
        }

        private void OnInnerPreviewMouseWheel(object sender, MouseWheelEventArgs e)
        {
            if (e.Handled) return;
            e.Handled = true;
            var evt = new MouseWheelEventArgs(e.MouseDevice, e.Timestamp, e.Delta)
            {
                RoutedEvent = UIElement.MouseWheelEvent,
                Source = sender
            };
            _chatScroll.RaiseEvent(evt);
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

        public void OnContextUsageChanged(ContextUsageSnapshot snapshot)
        {
            Dispatcher.BeginInvoke(new Action(() => UpdateContextUsageDisplay(snapshot)));
        }

        public void OnContextCompacted(int beforeTokens, int afterTokens, bool isAuto)
        {
            Dispatcher.BeginInvoke(new Action(() =>
            {
                string mode = isAuto ? "已達門檻自動壓縮上下文" : "已手動壓縮上下文";
                AddSystemNotice($"🗜 {mode}：{AgentProviderProfile.FormatTokens(beforeTokens)} → {AgentProviderProfile.FormatTokens(afterTokens)} tokens");
                SaveCurrentConversationIfNonEmpty();
            }));
        }

        private void UpdateContextUsageDisplay(ContextUsageSnapshot snap)
        {
            if (snap == null) return;
            double ratio = Math.Max(0.0, Math.Min(1.0, snap.Ratio));
            double pct = ratio * 100.0;
            string approx = snap.IsExactUsage ? "" : "~";
            string usedStr = $"{approx}{AgentProviderProfile.FormatTokens(snap.UsedTokens)}";
            string limitStr = AgentProviderProfile.FormatTokens(snap.ContextLimit);
            string limitSource = snap.IsEstimatedLimit ? "（預設，可於設定手動指定）" : "";

            _contextUsageText.Text = $"{usedStr} / {limitStr}";
            string tip = $"上下文用量：{usedStr} / {limitStr}{limitSource} ({pct:0.#}%)\n達 80% 時自動壓縮歷史對話";
            _contextRingHost.ToolTip = tip;
            _contextUsageText.ToolTip = tip;

            Brush ringBrush;
            if (snap.Ratio >= AgentSession.AutoCompactThreshold)
            {
                ringBrush = CameraManagerTheme.Error;
                _contextUsageText.Foreground = CameraManagerTheme.Error;
            }
            else if (snap.Ratio >= 0.65)
            {
                ringBrush = CameraManagerTheme.Warning;
                _contextUsageText.Foreground = CameraManagerTheme.Warning;
            }
            else
            {
                ringBrush = CameraManagerTheme.Accent;
                _contextUsageText.Foreground = CameraManagerTheme.SecondaryText;
            }

            _contextRingArc.Stroke = ringBrush;
            _contextRingArc.Data = BuildRingArcGeometry(11.0, 11.0, 7.5, ratio);
        }

        private static Geometry BuildRingArcGeometry(double cx, double cy, double radius, double ratio)
        {
            if (ratio <= 0.002)
                return Geometry.Empty;

            // 接近滿圓時以 359.5° 繪製，避免起終點重疊導致 WPF ArcSegment 消失
            double angleDeg = ratio >= 0.998 ? 359.5 : ratio * 360.0;
            double startRad = -Math.PI / 2.0; // 12 點鐘方向
            double endRad = startRad + angleDeg * Math.PI / 180.0;

            var startPt = new System.Windows.Point(cx + radius * Math.Cos(startRad), cy + radius * Math.Sin(startRad));
            var endPt = new System.Windows.Point(cx + radius * Math.Cos(endRad), cy + radius * Math.Sin(endRad));

            var seg = new ArcSegment
            {
                Point = endPt,
                Size = new System.Windows.Size(radius, radius),
                IsLargeArc = angleDeg > 180.0,
                SweepDirection = SweepDirection.Clockwise
            };
            var fig = new PathFigure { StartPoint = startPt, IsClosed = false };
            fig.Segments.Add(seg);
            var geo = new PathGeometry();
            geo.Figures.Add(fig);
            geo.Freeze();
            return geo;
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
            string kInfo = (_knowledgeManager.SkillCount > 0 || _knowledgeManager.DomainCount > 0)
                ? $" · {_knowledgeManager.SkillCount}S/{_knowledgeManager.DomainCount}D"
                : "";
            _toolsBadge.Text = $"工具 {loaded}/{total}{kInfo}";
            _toolsBadge.ToolTip =
                $"隨需工具：已掛載 {loaded} 支 / 共索引 {total} 支（上限 {_settings.MaxLoadedTools}）\n" +
                $"知識庫：{_knowledgeManager.SkillCount} 支 Skills / {_knowledgeManager.DomainCount} 份 Domain SOP（可用 /skill-name 或由 AI 隨需搜尋載入）";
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

        private class ToolGroupRefs
        {
            public TextBlock Header;
            public StackPanel ItemsStack;
            public Border Container;
            public List<ToolCardRefs> Items { get; } = new List<ToolCardRefs>();
        }

        private class ToolCardRefs
        {
            public ToolGroupRefs Group;
            public string ToolName;
            public TextBlock Header;
            public TextBox Body;
            public string Tag;
            public string ArgsPretty;
            public bool IsCompleted;
            public bool IsError;
        }
    }
}
