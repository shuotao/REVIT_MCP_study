using Autodesk.Revit.DB;
using Autodesk.Revit.UI;

namespace RevitMCP.UI
{
    /// <summary>
    /// 「MCP 實驗性」面板：放從 fork 收編、只經過編譯與離線檢查、尚未在 Revit 實機驗證的按鈕。
    ///
    /// 面板在啟動時就建立好、以 <see cref="RibbonPanel.Visible"/> 控制顯示，所以使用者在「MCP 設定」
    /// 勾選實驗性功能後立即出現，不必重啟（命令類別只是被登記，不會在建立時執行）。
    /// 沒有任何實驗性按鈕時回傳 null，功能區上就不會多一個空面板。
    ///
    /// 新增按鈕：用 <see cref="RibbonBuilder.Button"/> 建立，內部名稱以 "RevitMCP.Exp." 開頭，
    /// 標籤後不必另加「實驗性」字樣（面板名稱已經說明）。某顆按鈕實機驗證通過後，
    /// 把它移到正式面板即可「轉正」。
    /// </summary>
    internal static class ExperimentalRibbon
    {
        public const string PanelName = "MCP 實驗性";

        private const string ProjectOnly = "RevitMCP.UI.ProjectDocumentAvailability";

        public static RibbonPanel Create(UIControlledApplication app)
        {
#if REVIT2024_OR_GREATER
            RibbonPanel panel = RibbonBuilder.GetOrCreateAddInsPanel(app, PanelName);

            // 整地圖說（收編自 7alexhuang-ux fork，wave H5；Toposolid 為 Revit 2024 起的 API）。
            // 前兩顆是方案流程，後四顆是樓板／邊坡的單項工具。標籤沿用原作者的用語。
            panel.AddItem(Grading("RevitMCP.Exp.NewGradingScheme", "新整地\n方案", "NewGradingSchemeCommand", "new",
                "選取地形與控制樓板，選擇整地模式後執行，並記錄成一筆方案（再按一次＝做下一個方案）"));
            panel.AddItem(Grading("RevitMCP.Exp.SchemeOverview", "方案\n總覽", "SchemeOverviewCommand", "overview",
                "整地方案總覽：檢視、分析、出圖、還原、刪除、匯出"));
            panel.AddSeparator();
            panel.AddItem(Grading("RevitMCP.Exp.DuplicateFloorDraft", "複製\n樓板", "DuplicateFloorDraftCommand", "duplicate",
                "複製選取的樓板作為草稿，並在目前視圖隱藏原樓板"));
            panel.AddItem(Grading("RevitMCP.Exp.FloorElevation", "板高程\n斜板", "FloorElevationCommand", "elev",
                "設定樓板高程偏移、改成斜板，或還原成平板"));
            panel.AddItem(Grading("RevitMCP.Exp.EdgeSlope", "邊坡\n坡率", "EdgeSlopeCommand", "edge",
                "點選樓板邊緣，指定該邊的例外邊坡坡率"));
            panel.AddItem(Grading("RevitMCP.Exp.BalancedElevation", "平衡高程\n試算", "BalancedElevationCommand", "balance",
                "以二分法試算統一升降量，讓淨土方逼近目標值"));
            return panel;
#else
            // Revit 2022/2023 沒有 Toposolid API，整地命令不編譯；目前也沒有其他實驗性按鈕。
            return null;
#endif
        }

#if REVIT2024_OR_GREATER
        private static PushButtonData Grading(string name, string label, string commandClass, string iconKey, string toolTip)
        {
            PushButtonData data = RibbonBuilder.Button(
                name, label, "RevitMCP.Commands." + commandClass, $"icons/{iconKey}_32.png", toolTip,
                "實驗性：收編自社群 fork，尚未在 Revit 實機驗證；請在不會存檔的測試模型上使用。",
                smallIconFile: $"icons/{iconKey}_16.png");
            data.AvailabilityClassName = ProjectOnly;
            return data;
        }
#endif
    }

    /// <summary>只有在開啟專案文件（不是族群文件）時才可按；沒開文件時按鈕呈灰色，命令就不會在沒有文件時執行。</summary>
    public class ProjectDocumentAvailability : IExternalCommandAvailability
    {
        public bool IsCommandAvailable(UIApplication applicationData, CategorySet selectedCategories)
        {
            Document doc = applicationData?.ActiveUIDocument?.Document;
            return doc != null && !doc.IsFamilyDocument;
        }
    }
}
