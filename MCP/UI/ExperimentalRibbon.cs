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

        public static RibbonPanel Create(UIControlledApplication app)
        {
            // 目前沒有實驗性按鈕。收編的介面加在這裡，例如：
            //   RibbonPanel panel = RibbonBuilder.GetOrCreateAddInsPanel(app, PanelName);
            //   panel.AddItem(RibbonBuilder.Button("RevitMCP.Exp.Xxx", "…\n…", "RevitMCP.Commands.XxxCommand", "icons/xxx_32.png", "…"));
            //   return panel;
            return null;
        }
    }
}
