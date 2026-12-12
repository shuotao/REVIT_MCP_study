using System;
using Autodesk.Revit.Attributes;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;
using RevitMCP.UI;

namespace RevitMCP.Commands
{
    /// <summary>
    /// 顯示內建「AI 助手」停靠面板。
    /// </summary>
    [Transaction(TransactionMode.Manual)]
    public class AgentCommand : IExternalCommand
    {
        public Result Execute(
            ExternalCommandData commandData,
            ref string message,
            ElementSet elements)
        {
            try
            {
                Application.SetUiApp(commandData.Application);

                DockablePane pane = commandData.Application.GetDockablePane(AgentPaneProvider.PaneId);
                if (pane == null)
                {
                    message = "找不到 AI 助手停靠面板（可能尚未註冊成功）。";
                    TaskDialog.Show("錯誤", message);
                    return Result.Failed;
                }
                pane.Show();
                Application.AgentPanel?.TriggerAutoConnect(resetManualDisconnect: true);
                return Result.Succeeded;
            }
            catch (Exception ex)
            {
                message = ex.Message;
                TaskDialog.Show("錯誤", "無法顯示 AI 助手面板: " + ex.Message);
                return Result.Failed;
            }
        }
    }
}
