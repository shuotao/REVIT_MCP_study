using System;
using System.Linq;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Autodesk.Revit.UI;
using RevitMCP.Core;

namespace RevitMCP.UI
{
    /// <summary>
    /// 功能區（ribbon）唯一的建立入口。所有按鈕都經過 <see cref="Button"/> 建立，規則集中在這裡：
    ///   • 位置：增益集（Add-Ins）頁籤的「MCP Tools」面板，內部名稱沿用舊值（MCPToggle、OpenLog…）。
    ///     Revit 的快速存取工具列與鍵盤快捷鍵以「頁籤%面板%內部名稱」記錄，換頁籤或改內部名稱都會讓使用者
    ///     已經設好的捷徑失效，所以兩者都不動（2026-12-22 顧問審查結論）。新增的按鈕才用 "RevitMCP." 前綴。
    ///   • 大按鈕：兩行標籤、每行不超過 4 個中文字（第三行會被截掉）。
    ///   • 堆疊小按鈕：單行標籤（堆疊列約 22px 高，換行會被裁掉），只顯示 16px 小圖。
    ///   • ToolTip 一句話說「這顆做什麼」，LongDescription 放細節（滑鼠停久一點才出現）。
    ///   • 大圖 32px、小圖 16px 來自同一個嵌入 PNG；小圖以 DecodePixelWidth=16 解碼後一律轉成
    ///     96 DPI，避免 PNG 的 DPI 中繼資料讓 Revit 把圖示縮放錯。
    ///   • ContextualHelp（F1）指到 BIM HUB 的 https 說明頁。
    /// </summary>
    internal static class RibbonBuilder
    {
        public const string HelpBaseUrl = "https://shuotao.github.io/REVIT_MCP_study/docs/BIM_MCP/";

        /// <summary>取得或建立增益集頁籤上的面板（同名面板只會有一個）。</summary>
        public static RibbonPanel GetOrCreateAddInsPanel(UIControlledApplication app, string panelName)
        {
            RibbonPanel existing = app.GetRibbonPanels(Tab.AddIns).FirstOrDefault(p => p.Name == panelName);
            return existing ?? app.CreateRibbonPanel(panelName);
        }

        /// <summary>
        /// 建立一顆按鈕的資料。internalName 原樣使用（既有按鈕必須維持舊名稱）。
        /// iconFile 為 MCP/Resources 下的 32px PNG（必須以 WPF Resource 編入 csproj）。
        /// smallIconFile 為選用的 16px 專用圖（同樣在 MCP/Resources 下）。
        /// helpPage 為 BIM HUB 下的相對路徑（例如 "reference/deployment-guide.html"），null 則不設 F1 說明。
        /// </summary>
        public static PushButtonData Button(
            string internalName, string label, string commandClass, string iconFile,
            string toolTip, string longDescription = null, string helpPage = null, string smallIconFile = null)
        {
            var data = new PushButtonData(internalName, label, AssemblyPath, commandClass)
            {
                ToolTip = toolTip
            };
            if (!string.IsNullOrEmpty(longDescription)) data.LongDescription = longDescription;

            if (!string.IsNullOrEmpty(iconFile))
            {
                ImageSource large = TryLoadIcon(iconFile, 0);
                // 有專門畫的 16px 圖就用它（細節比縮小的 32px 清楚），否則把 32px 解碼成 16px。
                ImageSource small = !string.IsNullOrEmpty(smallIconFile) ? TryLoadIcon(smallIconFile, 0) : TryLoadIcon(iconFile, 16);
                if (large != null) data.LargeImage = large;
                if (small != null) data.Image = small;
            }

            if (!string.IsNullOrEmpty(helpPage))
            {
                try
                {
                    data.SetContextualHelp(new ContextualHelp(ContextualHelpType.Url, HelpBaseUrl + helpPage));
                }
                catch (Exception ex)
                {
                    Logger.Error($"設定按鈕說明連結失敗（{internalName}）: {ex.Message}");
                }
            }
            return data;
        }

        private static string AssemblyPath => typeof(RibbonBuilder).Assembly.Location;

        /// <summary>
        /// 以明確組件名稱的 pack URI 載入（見 CLAUDE.md：外掛在 Revit.exe 裡不能依賴
        /// Application.ResourceAssembly）。size=0 為原尺寸。結果一律為 96 DPI 並凍結。
        /// 失敗只記錄、回傳 null，不讓整個 ribbon 建立失敗。
        /// </summary>
        public static ImageSource TryLoadIcon(string fileName, int size)
        {
            try
            {
                var image = new BitmapImage();
                image.BeginInit();
                image.UriSource = new Uri(
                    $"pack://application:,,,/RevitMCP;component/Resources/{fileName}", UriKind.Absolute);
                if (size > 0)
                {
                    image.DecodePixelWidth = size;
                    image.DecodePixelHeight = size;
                }
                image.CacheOption = BitmapCacheOption.OnLoad;
                image.EndInit();

                BitmapSource result = To96Dpi(image);
                if (result.CanFreeze) result.Freeze();
                return result;
            }
            catch (Exception ex)
            {
                Logger.Error($"載入功能區圖示失敗（{fileName}, {(size > 0 ? size + "px" : "原尺寸")}）: {ex.Message}");
                return null;
            }
        }

        private static BitmapSource To96Dpi(BitmapSource source)
        {
            if (Math.Abs(source.DpiX - 96) < 0.01 && Math.Abs(source.DpiY - 96) < 0.01) return source;

            BitmapSource bgra = source.Format == PixelFormats.Bgra32
                ? source
                : new FormatConvertedBitmap(source, PixelFormats.Bgra32, null, 0);
            int stride = bgra.PixelWidth * 4;
            var pixels = new byte[stride * bgra.PixelHeight];
            bgra.CopyPixels(pixels, stride, 0);
            return BitmapSource.Create(bgra.PixelWidth, bgra.PixelHeight, 96, 96,
                PixelFormats.Bgra32, null, pixels, stride);
        }
    }
}
