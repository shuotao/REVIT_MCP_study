#if REVIT2024_OR_GREATER
using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Media;
using System.Windows.Interop;
using System.Windows.Threading;
using UIApplication = Autodesk.Revit.UI.UIApplication;
using Grid = System.Windows.Controls.Grid;
using TextBox = System.Windows.Controls.TextBox;
using ComboBox = System.Windows.Controls.ComboBox;
using Binding = System.Windows.Data.Binding;
using Newtonsoft.Json.Linq;
using RevitMCP.Core;

namespace RevitMCP.UI
{
    internal sealed class LinkDisplayCopyWindow : Window
    {
#if REVIT2025_OR_GREATER
        private const string LinkSelectionDescription = "可勾選自訂模型。單獨複製僅包含 API 支援的設定，範圍不含實例覆寫、半色調、底圖、類別及篩選器覆寫。";
#else
        private const string LinkSelectionDescription = "Revit 2024 無法單獨複製設為「自訂」的連結模型。若要包含自訂設定，請按「返回目標」，再選「複製全部連結」。這會一併套用所有連結模型的顯示設定。";
#endif
        private readonly LinkDisplayCopyJobs.Job _job;
        private readonly Grid _root = new Grid { Margin = new Thickness(20), Background = CameraManagerTheme.Background };
        private List<LinkDisplayChoice> _views;
        private List<LinkDisplayChoice> _targets = new List<LinkDisplayChoice>();
        private List<LinkDisplayChoice> _links = new List<LinkDisplayChoice>();
        private List<LinkDisplayChoice> _rows;
        private readonly Dictionary<int, string[]> _filters = new Dictionary<int, string[]>();
        private DataGrid _table;
        private TextBox _search;
        private ComboBox _kind;
        private ComboBox _type;
        private TextBlock _count;
        private TextBlock _error;
        private Button _primary;
        private Button _secondary;
        private long? _sourceId;
        private int _page;
        private bool _building;
        private bool _closed;
        private bool _submitted;

        internal LinkDisplayCopyWindow(LinkDisplayCopyJobs.Job job, List<LinkDisplayChoice> views)
        {
            _job = job;
            _views = views;
            Title = "複製連結顯示設定";
            Width = 980;
            Height = 720;
            MinWidth = 760;
            MinHeight = 520;
            // 與相機管理／AI 助手／MCP 設定共用 CameraManagerTheme（2026-12-22 介面統一）
            FontFamily = CameraManagerTheme.UiFont;
            FontSize = CameraManagerTheme.BodyFontSize;
            Foreground = CameraManagerTheme.Text;
            Background = CameraManagerTheme.Background;
            WindowStartupLocation = WindowStartupLocation.CenterOwner;
            ShowActivated = true;
            Content = _root;
            _job.Changed = () => Dispatcher.BeginInvoke(new Action(RefreshJob));
            _job.Reveal = ShowAndActivate;
            Closed += (sender, args) =>
            {
                _closed = true;
                _job.Changed = null;
                _job.Reveal = null;
                if (!_submitted) LinkDisplayCopyJobs.Cancel(_job.Id, "使用者已關閉視窗。");
            };
            ShowPage(0);
        }

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool IsIconic(IntPtr window);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool ShowWindow(IntPtr window, int command);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool SetForegroundWindow(IntPtr window);

        internal void ShowAndActivate()
        {
            if (_closed) return;
            IntPtr owner = new WindowInteropHelper(this).Owner;
            if (owner != IntPtr.Zero && IsIconic(owner)) ShowWindow(owner, 9); // SW_RESTORE
            if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
            if (!IsVisible) Show();
            // Wait for the HWND and initial layout before requesting foreground focus.
            Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(ActivateWindow));
        }

        private void ActivateWindow()
        {
            if (_closed || !IsVisible) return;
            bool previousTopmost = Topmost;
            try
            {
                IntPtr handle = new WindowInteropHelper(this).Handle;
                SetForegroundWindow(handle);
                if (!Activate())
                {
                    Topmost = true;
                    Activate();
                }
                Focus();
            }
            catch (Exception ex)
            {
                Logger.Error("複製連結顯示設定視窗啟用失敗", ex);
            }
            finally
            {
                if (!_closed) Topmost = previousTopmost;
            }
        }

        private static Button Button(string text, Action click)
        {
            var button = new Button
            {
                Content = text, MinWidth = 100, Padding = new Thickness(12, 7, 12, 7),
                Margin = new Thickness(0, 0, 8, 0),
                Background = CameraManagerTheme.Surface,
                Foreground = CameraManagerTheme.Text,
                BorderBrush = CameraManagerTheme.BorderBrush
            };
            button.Click += (sender, args) => click();
            return button;
        }

        private void Add(UIElement control, int row)
        {
            Grid.SetRow(control, row);
            _root.Children.Add(control);
        }

        private void SaveFilters()
        {
            if (_search != null && _page < 3)
                _filters[_page] = new[] { _search.Text, _kind.SelectedItem as string, _type.SelectedItem as string };
        }

        private void ShowPage(int page)
        {
            SaveFilters();
            _page = page;
            _building = true;
            _root.Children.Clear();
            _root.RowDefinitions.Clear();
            foreach (GridLength height in new[] { GridLength.Auto, GridLength.Auto, GridLength.Auto,
                GridLength.Auto, new GridLength(1, GridUnitType.Star), GridLength.Auto })
                _root.RowDefinitions.Add(new RowDefinition { Height = height });
            var titles = new[] { "選擇來源", "選擇目標", "選擇連結類型" };
            Add(new TextBlock { Text = titles[page], FontSize = 24, FontWeight = FontWeights.SemiBold }, 0);
            string description = page == 0 ? "選擇一個來源視圖或視圖樣板，確認後再選目標。" :
                page == 1 ? "勾選目標視圖或視圖樣板，再選擇複製範圍。受樣板控制連結圖形的視圖已排除。" :
                LinkSelectionDescription;
            Add(new TextBlock { Text = description, TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 8, 0, 12) }, 1);
            _rows = page == 0 ? _views : page == 1 ? _targets : _links;

            var filters = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 8) };
            _kind = new ComboBox { Width = 160, Margin = new Thickness(0, 0, 12, 0),
                ItemsSource = new[] { "全部", "視圖", "視圖樣板" }, SelectedIndex = 0 };
            _type = new ComboBox { Width = 160, ItemsSource = new[] { "全部類型" }
                .Concat(_rows.Select(r => r.Group).Where(g => g != null).Distinct().OrderBy(g => g)).ToList(), SelectedIndex = 0 };
            filters.Children.Add(_kind);
            filters.Children.Add(_type);
            filters.Visibility = page == 2 ? System.Windows.Visibility.Collapsed : System.Windows.Visibility.Visible;
            Add(filters, 2);
            _search = new TextBox { MinHeight = 30, Padding = new Thickness(6), Margin = new Thickness(0, 0, 0, 10),
                ToolTip = "搜尋名稱、類型、狀態或元素 ID" };
            var searchPanel = new DockPanel();
            searchPanel.Children.Add(new TextBlock { Text = "搜尋", Margin = new Thickness(0, 6, 10, 0) });
            searchPanel.Children.Add(_search);
            Add(searchPanel, 3);
            _table = new DataGrid
            {
                AutoGenerateColumns = false, CanUserAddRows = false, CanUserDeleteRows = false,
                SelectionMode = DataGridSelectionMode.Single, SelectionUnit = DataGridSelectionUnit.FullRow,
                RowHeaderWidth = 0, Background = CameraManagerTheme.Surface, HeadersVisibility = DataGridHeadersVisibility.Column
            };
            CameraManagerTheme.StyleDataGrid(_table);
            if (page > 0)
            {
                var factory = new FrameworkElementFactory(typeof(CheckBox));
                factory.SetBinding(CheckBox.IsCheckedProperty, new Binding(nameof(LinkDisplayChoice.Selected))
                    { Mode = BindingMode.TwoWay, UpdateSourceTrigger = UpdateSourceTrigger.PropertyChanged });
                factory.SetBinding(CheckBox.IsEnabledProperty, new Binding(nameof(LinkDisplayChoice.CanSelect)));
                factory.SetValue(FrameworkElement.HorizontalAlignmentProperty, HorizontalAlignment.Center);
                _table.Columns.Add(new DataGridTemplateColumn { Header = "選取", Width = 55,
                    CellTemplate = new DataTemplate { VisualTree = factory }, CanUserSort = false });
            }
            Column("名稱", nameof(LinkDisplayChoice.Name), new DataGridLength(1, DataGridLengthUnitType.Star));
            if (page == 2)
            {
                Column("顯示模式", nameof(LinkDisplayChoice.Mode), 110);
                Column("載入狀態", nameof(LinkDisplayChoice.Loaded), 90);
                Column("支援狀態", nameof(LinkDisplayChoice.Support), 200);
            }
            else
            {
                Column("種類", nameof(LinkDisplayChoice.Kind), 100);
                Column("視圖類型", nameof(LinkDisplayChoice.Group), 100);
            }
            Column("元素 ID", nameof(LinkDisplayChoice.Id), 100);
            Add(_table, 4);
            var footer = new StackPanel { Margin = new Thickness(0, 12, 0, 0) };
            _error = new TextBlock { Foreground = CameraManagerTheme.Error, TextWrapping = TextWrapping.Wrap };
            _count = new TextBlock { Margin = new Thickness(0, 5, 0, 10) };
            footer.Children.Add(_error);
            footer.Children.Add(_count);
            var buttons = new WrapPanel();
            _secondary = null;
            if (page > 0)
            {
                buttons.Children.Add(Button("全選目前顯示", () => SetVisible(true)));
                buttons.Children.Add(Button("清除全部", () => SetVisible(false)));
                buttons.Children.Add(Button(page == 1 ? "上一步" : "返回目標", () => ShowPage(page - 1)));
            }
            _primary = Button(page == 0 ? "下一步" : page == 1 ? "複製全部連結" : "開始複製",
                () => { if (page == 0) ConfirmSource(); else Submit(page == 1); });
            buttons.Children.Add(_primary);
            if (page == 1)
            {
                _secondary = Button("選擇複製連結模型", () => ShowPage(2));
                buttons.Children.Add(_secondary);
            }
            buttons.Children.Add(Button("取消", Close));
            footer.Children.Add(buttons);
            Add(footer, 5);

            _kind.SelectionChanged += (sender, args) => Filter();
            _type.SelectionChanged += (sender, args) => Filter();
            _search.TextChanged += (sender, args) => Filter();
            _table.SelectionChanged += (sender, args) => UpdateCount();
            _table.MouseDoubleClick += (sender, args) =>
            {
                if (_page == 0 && _table.SelectedItem != null && _table.CurrentColumn != null &&
                    args.OriginalSource is FrameworkElement element &&
                    element.DataContext is LinkDisplayChoice) ConfirmSource();
            };
            if (_filters.TryGetValue(page, out string[] saved))
            {
                _search.Text = saved[0];
                if (_kind.Items.Contains(saved[1])) _kind.SelectedItem = saved[1];
                if (_type.Items.Contains(saved[2])) _type.SelectedItem = saved[2];
            }
            foreach (var row in _rows)
            {
                row.PropertyChanged -= RowChanged;
                row.PropertyChanged += RowChanged;
            }
            _building = false;
            Filter();
            if (page == 0 && _sourceId.HasValue)
                _table.SelectedItem = _rows.FirstOrDefault(r => r.Id == _sourceId.Value);
        }

        private void RowChanged(object sender, System.ComponentModel.PropertyChangedEventArgs args) => UpdateCount();

        private void Column(string title, string property, DataGridLength width)
        {
            _table.Columns.Add(new DataGridTextColumn { Header = title, Binding = new Binding(property),
                Width = width, MinWidth = property == nameof(LinkDisplayChoice.Name) ? 240 : 60,
                IsReadOnly = true });
        }

        private void Filter()
        {
            if (_building) return;
            string query = _search.Text.Trim();
            string kind = _kind.SelectedItem as string;
            string type = _type.SelectedItem as string;
            _table.ItemsSource = _rows.Where(row =>
                (_page == 2 || kind == "全部" || row.Kind == kind) &&
                (_page == 2 || type == "全部類型" || row.Group == type) &&
                string.Join(" ", row.Name, row.Kind, row.Group, row.ViewType, row.Id, row.Mode, row.Loaded, row.Support)
                    .IndexOf(query, StringComparison.CurrentCultureIgnoreCase) >= 0).ToList();
            UpdateCount();
        }

        private void UpdateCount()
        {
            if (_building || _page > 2 || _count == null) return;
            int selected = _page == 0 ? (_table.SelectedItem == null ? 0 : 1) : _rows.Count(r => r.Selected);
            _count.Text = $"已選 {selected} 項　顯示 {_table.Items.Count} / {_rows.Count} 項";
            _primary.IsEnabled = selected > 0;
            if (_secondary != null) _secondary.IsEnabled = selected > 0;
        }

        private void SetVisible(bool select)
        {
            var rows = select ? _table.Items.Cast<LinkDisplayChoice>().ToList() : _rows;
            foreach (var row in rows.Where(r => r.CanSelect)) row.Selected = select;
            UpdateCount();
        }

        private void ReadInRevit(Action<UIApplication> read)
        {
            _root.IsEnabled = false;
            _error.Text = "正在確認文件與選項，請稍候。";
            ExternalEventManager.Instance.ExecuteCommand(app =>
            {
                try
                {
                    if (_closed || LinkDisplayCopyJobs.Get(_job.Id).Value<string>("status") != "awaiting_input") return;
                    LinkDisplayCopyService.RequireDocument(app, _job.Document);
                    read(app);
                }
                catch (Exception ex)
                {
                    Dispatcher.BeginInvoke(new Action(() => { if (!_closed) _error.Text = ex.Message; }));
                }
                finally
                {
                    Dispatcher.BeginInvoke(new Action(() => { if (!_closed) _root.IsEnabled = true; }));
                }
            });
        }

        private void ConfirmSource()
        {
            if (!(_table.SelectedItem is LinkDisplayChoice source)) return;
            SaveFilters();
            var targetsSelected = new HashSet<long>(_targets.Where(r => r.Selected).Select(r => r.Id));
            var linksSelected = new HashSet<long>(_links.Where(r => r.Selected).Select(r => r.Id));
            bool unchanged = _sourceId == source.Id;
            ReadInRevit(app =>
            {
                var views = LinkDisplayCopyService.ReadViews(_job.Document);
                if (!views.Any(v => v.Id == source.Id)) throw new InvalidOperationException("來源已失效，請重新開啟工具。");
                var targets = views.Where(v => v.Id != source.Id && !v.TemplateControlsLinks).ToList();
                if (targets.Count == 0) throw new InvalidOperationException("找不到合格的目標視圖或樣板。");
                var links = LinkDisplayCopyService.ReadLinks(_job.Document, source.Id);
                Dispatcher.BeginInvoke(new Action(() =>
                {
                    if (_closed || LinkDisplayCopyJobs.Get(_job.Id).Value<string>("status") != "awaiting_input") return;
                    _sourceId = source.Id;
                    _views = views;
                    _targets = targets;
                    _links = links;
                    if (unchanged)
                    {
                        foreach (var target in targets) target.Selected = targetsSelected.Contains(target.Id);
                        foreach (var link in links) link.Selected = link.CanSelect && linksSelected.Contains(link.Id);
                    }
                    else { _filters.Remove(1); _filters.Remove(2); }
                    ShowPage(1);
                }));
            });
        }

        private void Submit(bool all)
        {
            var selection = new JObject
            {
                ["sourceId"] = _sourceId.Value,
                ["targetIds"] = new JArray(_targets.Where(r => r.Selected).Select(r => r.Id)),
                ["mode"] = all ? "all" : "selected",
                ["linkTypeIds"] = new JArray(all ? Enumerable.Empty<long>() : _links.Where(r => r.Selected && r.CanSelect).Select(r => r.Id))
            };
            ReadInRevit(app =>
            {
                LinkDisplayCopyJobs.Submit(_job.Id, selection);
                Dispatcher.BeginInvoke(new Action(() => { _submitted = true; RefreshJob(); }));
            });
        }

        private void RefreshJob()
        {
            if (_closed) return;
            JObject snapshot = LinkDisplayCopyJobs.Get(_job.Id);
            string status = snapshot.Value<string>("status");
            if (status == "awaiting_input") return;
            _submitted = status != "cancelled";
            _page = 3;
            _search = null;
            _root.Children.Clear();
            _root.RowDefinitions.Clear();
            _root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            _root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
            _root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            Add(new TextBlock { Text = snapshot.Value<string>("message"), FontSize = 20,
                TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 16) }, 0);
            string details = "";
            if (snapshot["result"] is JObject result)
            {
                details = "來源　" + result.Value<string>("sourceName") + Environment.NewLine +
                    result.Value<string>("note") + Environment.NewLine + Environment.NewLine;
                foreach (JObject row in result["copied"]) details += "成功　" + row.Value<string>("name") + Environment.NewLine;
                foreach (JObject row in result["failed"]) details += "失敗並回滾　" + row.Value<string>("name") + "　" + row.Value<string>("error") + Environment.NewLine;
                foreach (string warning in result["warnings"].Values<string>()) details += "交易訊息　" + warning + Environment.NewLine;
            }
            Add(new TextBox { Text = details, IsReadOnly = true, TextWrapping = TextWrapping.Wrap,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Background = CameraManagerTheme.Surface }, 1);
            bool terminal = status == "completed" || status == "failed" || status == "cancelled";
            var footer = new WrapPanel { Margin = new Thickness(0, 12, 0, 0) };
            if (!terminal && status != "running") footer.Children.Add(Button("取消工作", () => LinkDisplayCopyJobs.Cancel(_job.Id, "使用者已取消工作。")));
            footer.Children.Add(Button(terminal ? "關閉" : "關閉視窗", Close));
            Add(footer, 2);
        }
    }
}
#endif
