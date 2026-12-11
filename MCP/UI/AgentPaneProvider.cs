using System;
using Autodesk.Revit.UI;

namespace RevitMCP.UI
{
    /// <summary>
    /// 內建 AI Agent 停靠面板的註冊 Provider（固定 GUID，不可隨意更換）。
    /// </summary>
    internal class AgentPaneProvider : IDockablePaneProvider
    {
        public static readonly DockablePaneId PaneId =
            new DockablePaneId(new Guid("7F4B2C91-3D8E-4A65-B1C0-9E2F5A8D4C31"));

        private readonly AgentPanelControl _panel;

        public AgentPaneProvider(AgentPanelControl panel)
        {
            _panel = panel;
        }

        public void SetupDockablePane(DockablePaneProviderData data)
        {
            data.FrameworkElement = _panel;
            data.VisibleByDefault = false;
            data.InitialState = new DockablePaneState
            {
                DockPosition = DockPosition.Right
            };
            try { data.InitialState.MinimumWidth = 340; }
            catch (Exception ex) { RevitMCP.Core.Logger.Error("AI 助手面板：設定最小寬度失敗（略過）", ex); }
        }
    }
}
