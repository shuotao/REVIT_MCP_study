using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using RevitMCP.Agent;

namespace RevitMCP.UI
{
    /// <summary>
    /// 對話歷史管理視窗（純 code-behind WPF）：
    /// 支援查看過往對話、載入繼續聊、重新命名、刪除與開啟新對話。
    /// </summary>
    internal class ConversationHistoryWindow : Window
    {
        private readonly string _activeConversationId;
        private readonly string _currentDocKey;
        private readonly string _currentDocName;
        private readonly CheckBox _showAllCheck;
        private readonly ListBox _listBox;
        private readonly TextBox _renameBox;
        private readonly Button _loadBtn;
        private readonly Button _renameBtn;
        private readonly Button _deleteBtn;
        private List<ConversationSummary> _summaries = new List<ConversationSummary>();

        public string SelectedConversationIdToLoad { get; private set; }
        public bool RequestNewChat { get; private set; }
        public bool ActiveConversationDeleted { get; private set; }

        public ConversationHistoryWindow(string activeConversationId, string currentDocKey, string currentDocName)
        {
            _activeConversationId = activeConversationId ?? "";
            _currentDocKey = currentDocKey ?? "";
            _currentDocName = string.IsNullOrWhiteSpace(currentDocName) ? "未開啟檔案" : currentDocName;

            Title = "對話歷史管理";
            Width = 480;
            Height = 460;
            MinWidth = 420;
            MinHeight = 380;
            WindowStartupLocation = WindowStartupLocation.CenterScreen;
            Background = CameraManagerTheme.Background;
            FontFamily = CameraManagerTheme.UiFont;
            FontSize = CameraManagerTheme.BodyFontSize;

            var root = new DockPanel { Margin = new Thickness(12), Background = CameraManagerTheme.Background };

            // 底部動作列
            var bottomStack = new StackPanel { Margin = new Thickness(0, 8, 0, 0), Background = CameraManagerTheme.Background };

            var renameRow = new DockPanel { Margin = new Thickness(0, 0, 0, 8), Background = CameraManagerTheme.Background };
            _renameBtn = MakeButton("改名", false);
            _renameBtn.Margin = new Thickness(6, 0, 0, 0);
            _renameBtn.Click += OnRenameClick;
            DockPanel.SetDock(_renameBtn, Dock.Right);
            renameRow.Children.Add(_renameBtn);

            _renameBox = new TextBox
            {
                Height = 28,
                Padding = new Thickness(6, 4, 6, 4),
                Background = CameraManagerTheme.Surface,
                Foreground = CameraManagerTheme.Text,
                BorderBrush = CameraManagerTheme.BorderBrush,
                VerticalContentAlignment = VerticalAlignment.Center
            };
            renameRow.Children.Add(_renameBox);
            bottomStack.Children.Add(renameRow);

            var btnRow = new DockPanel { Background = CameraManagerTheme.Background };
            var leftBtns = new StackPanel { Orientation = Orientation.Horizontal, Background = CameraManagerTheme.Background };
            var newBtn = MakeButton("＋ 開新對話", false);
            newBtn.Click += (s, e) => { RequestNewChat = true; DialogResult = true; Close(); };
            _deleteBtn = MakeButton("刪除", false);
            _deleteBtn.Margin = new Thickness(6, 0, 0, 0);
            _deleteBtn.Foreground = CameraManagerTheme.Error;
            _deleteBtn.Click += OnDeleteClick;
            leftBtns.Children.Add(newBtn);
            leftBtns.Children.Add(_deleteBtn);
            DockPanel.SetDock(leftBtns, Dock.Left);
            btnRow.Children.Add(leftBtns);

            var rightBtns = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                HorizontalAlignment = HorizontalAlignment.Right,
                Background = CameraManagerTheme.Background
            };
            var closeBtn = MakeButton("關閉", false);
            closeBtn.Click += (s, e) => { DialogResult = false; Close(); };
            _loadBtn = MakeButton("載入對話", true);
            _loadBtn.Margin = new Thickness(6, 0, 0, 0);
            _loadBtn.Click += OnLoadClick;
            rightBtns.Children.Add(closeBtn);
            rightBtns.Children.Add(_loadBtn);
            btnRow.Children.Add(rightBtns);

            bottomStack.Children.Add(btnRow);
            DockPanel.SetDock(bottomStack, Dock.Bottom);
            root.Children.Add(bottomStack);

            // 頂部標題說明＋依檔案篩選勾選框
            var headerRow = new DockPanel { Margin = new Thickness(0, 0, 0, 6), Background = CameraManagerTheme.Background };
            _showAllCheck = new CheckBox
            {
                Content = "顯示全部檔案",
                FontSize = CameraManagerTheme.SecondaryFontSize,
                Foreground = CameraManagerTheme.Text,
                VerticalAlignment = VerticalAlignment.Center,
                IsChecked = string.IsNullOrEmpty(_currentDocKey)
            };
            _showAllCheck.Checked += (s, e) => ReloadList();
            _showAllCheck.Unchecked += (s, e) => ReloadList();
            DockPanel.SetDock(_showAllCheck, Dock.Right);
            headerRow.Children.Add(_showAllCheck);

            var header = new TextBlock
            {
                Text = string.IsNullOrEmpty(_currentDocKey)
                    ? "目前未開啟 Revit 檔案（顯示全部對話）"
                    : $"目前檔案：{_currentDocName}（雙擊載入）",
                FontSize = CameraManagerTheme.SecondaryFontSize,
                Foreground = CameraManagerTheme.SecondaryText,
                VerticalAlignment = VerticalAlignment.Center,
                TextTrimming = TextTrimming.CharacterEllipsis
            };
            headerRow.Children.Add(header);
            DockPanel.SetDock(headerRow, Dock.Top);
            root.Children.Add(headerRow);

            // 中央清單
            _listBox = new ListBox
            {
                Background = CameraManagerTheme.Surface,
                BorderBrush = CameraManagerTheme.BorderBrush,
                BorderThickness = new Thickness(1),
                HorizontalContentAlignment = HorizontalAlignment.Stretch
            };
            _listBox.SelectionChanged += OnSelectionChanged;
            _listBox.MouseDoubleClick += (s, e) =>
            {
                if (GetSelectedSummary() != null)
                    OnLoadClick(s, e);
            };
            root.Children.Add(_listBox);

            Content = root;
            ReloadList();
        }

        private void ReloadList()
        {
            bool showAll = _showAllCheck.IsChecked == true || string.IsNullOrEmpty(_currentDocKey);
            _summaries = ConversationStore.ListSummaries(showAll ? null : _currentDocKey);
            _listBox.Items.Clear();

            int selectIdx = -1;
            for (int i = 0; i < _summaries.Count; i++)
            {
                var s = _summaries[i];
                bool isActive = string.Equals(s.Id, _activeConversationId, StringComparison.OrdinalIgnoreCase);
                if (isActive) selectIdx = i;

                var itemPanel = new StackPanel { Margin = new Thickness(4, 4, 4, 4) };
                var titleRow = new DockPanel();
                if (isActive)
                {
                    var badge = new TextBlock
                    {
                        Text = "目前",
                        FontSize = 10,
                        FontWeight = FontWeights.Bold,
                        Foreground = CameraManagerTheme.Accent,
                        Margin = new Thickness(6, 0, 0, 0),
                        VerticalAlignment = VerticalAlignment.Center
                    };
                    DockPanel.SetDock(badge, Dock.Right);
                    titleRow.Children.Add(badge);
                }
                titleRow.Children.Add(new TextBlock
                {
                    Text = s.Title,
                    FontWeight = isActive ? FontWeights.Bold : FontWeights.SemiBold,
                    Foreground = CameraManagerTheme.Text,
                    TextTrimming = TextTrimming.CharacterEllipsis
                });

                itemPanel.Children.Add(titleRow);
                string docSuffix = showAll && !string.IsNullOrWhiteSpace(s.DocumentName)
                    ? $" · 📄 {s.DocumentName}"
                    : "";
                itemPanel.Children.Add(new TextBlock
                {
                    Text = $"{s.UpdatedAtUtc.ToLocalTime():yyyy-MM-dd HH:mm} · {s.TurnCount} 輪對話{docSuffix}",
                    FontSize = 10.5,
                    Foreground = CameraManagerTheme.SecondaryText,
                    Margin = new Thickness(0, 2, 0, 0),
                    TextTrimming = TextTrimming.CharacterEllipsis
                });

                _listBox.Items.Add(new ListBoxItem { Content = itemPanel, Tag = s });
            }

            if (selectIdx >= 0)
                _listBox.SelectedIndex = selectIdx;
            else if (_listBox.Items.Count > 0)
                _listBox.SelectedIndex = 0;

            UpdateButtonsState();
        }

        private ConversationSummary GetSelectedSummary()
        {
            return (_listBox.SelectedItem as ListBoxItem)?.Tag as ConversationSummary;
        }

        private void OnSelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            var sel = GetSelectedSummary();
            _renameBox.Text = sel?.Title ?? "";
            UpdateButtonsState();
        }

        private void UpdateButtonsState()
        {
            bool hasSel = GetSelectedSummary() != null;
            _loadBtn.IsEnabled = hasSel;
            _renameBtn.IsEnabled = hasSel;
            _deleteBtn.IsEnabled = hasSel;
            _renameBox.IsEnabled = hasSel;
        }

        private void OnLoadClick(object sender, RoutedEventArgs e)
        {
            var sel = GetSelectedSummary();
            if (sel == null) return;
            SelectedConversationIdToLoad = sel.Id;
            DialogResult = true;
            Close();
        }

        private void OnRenameClick(object sender, RoutedEventArgs e)
        {
            var sel = GetSelectedSummary();
            if (sel == null) return;
            string newTitle = _renameBox.Text?.Trim();
            if (string.IsNullOrEmpty(newTitle)) return;

            if (ConversationStore.Rename(sel.Id, newTitle))
                ReloadList();
        }

        private void OnDeleteClick(object sender, RoutedEventArgs e)
        {
            var sel = GetSelectedSummary();
            if (sel == null) return;

            var ans = MessageBox.Show(
                $"確定要刪除對話「{sel.Title}」嗎？此動作無法復原。",
                "刪除確認",
                MessageBoxButton.YesNo,
                MessageBoxImage.Question);
            if (ans != MessageBoxResult.Yes) return;

            if (ConversationStore.Delete(sel.Id))
            {
                if (string.Equals(sel.Id, _activeConversationId, StringComparison.OrdinalIgnoreCase))
                    ActiveConversationDeleted = true;
                ReloadList();
            }
        }

        private static Button MakeButton(string text, bool primary) => new Button
        {
            Content = text,
            Height = 28,
            Padding = new Thickness(10, 0, 10, 0),
            Background = primary ? CameraManagerTheme.Accent : CameraManagerTheme.Surface,
            Foreground = primary ? CameraManagerTheme.WhiteText : CameraManagerTheme.Text,
            BorderBrush = primary ? CameraManagerTheme.Accent : CameraManagerTheme.BorderBrush,
            Cursor = Cursors.Hand
        };
    }
}
