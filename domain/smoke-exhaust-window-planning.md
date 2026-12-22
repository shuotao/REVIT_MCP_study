---
name: smoke-exhaust-window-planning
description: "排煙窗改善的 plan / apply / undo 三段式流程：新增排煙窗、放大既有窗（同族群換型別並調整窗台高）、置換固定窗。先規劃（唯讀）、確認後一次交易套用、可用 operationId 還原。檢核方法本身仍以 smoke-exhaust-review.md 為準。"
metadata:
  version: "0.1"
  updated: "2026-12-22"
  created: "2026-12-22"
  contributors:
    - "Fanchiang0418"
  references: []
  related:
    - smoke-exhaust-review.md
  referenced_by: []
  tags: [排煙窗, 改善, plan, apply, undo, 新增窗, 放大窗, 置換固定窗, smoke exhaust]
---

# 排煙窗改善：plan / apply / undo 流程

> 本文件對應的工具目前為實驗性（未經本專案 Revit 實機驗證；需 REVIT_MCP_EXPERIMENTAL=1）。
> 檢核方法（有效帶、開啟比例、2% 門檻）以 `domain/smoke-exhaust-review.md` 為準；本文件只說明「改善動作」的工具流程，不定義法規數值。

## 1. 三種改善動作

| 動作 | plan（唯讀） | apply（寫入） | undo（還原） |
|:-----|:-----|:-----|:-----|
| 新增窗 | `plan_smoke_exhaust_window_plan` | `apply_smoke_exhaust_window_plan` | `undo_smoke_exhaust_window_plan` |
| 放大既有兩扇窗 | `plan_smoke_exhaust_window_retrofit` | `apply_smoke_exhaust_window_retrofit` | `undo_smoke_exhaust_window_retrofit` |
| 置換固定窗 | `plan_smoke_exhaust_window_replacement` | `apply_smoke_exhaust_window_replacement` | `undo_smoke_exhaust_window_replacement` |

## 2. 標準流程

1. 先以 `check_smoke_exhaust_windows`（建議 `colorize: false`）取得房間現況。
2. 呼叫 `plan_*`：不開交易，回傳 `planId` 與預測結果（作者自述：只有預測 PASS 且全部放置皆可行時才會暫存計畫）。
3. 人工檢視計畫內容（宿主牆、位置、尺寸、預測有效面積）。
4. 呼叫 `apply_*` 並帶入 `planId`：單一交易，任何一步失敗整批回滾（作者自述）。
5. 需要還原時呼叫 `undo_*` 並帶入 apply 回傳的 `operationId`。

## 3. undo 的安全邊界（本專案審查結果）

- `planId` / `operationId` 只存在 Revit 程序記憶體中（靜態字典），Revit 重啟後即失效；失效時 undo 會直接報錯，不會改動模型。
- 新增窗的 undo 只刪除 apply 當時**記錄下來的** ElementId，且刪除前逐一確認該元素仍是「窗」類別；有任何一個不是就整個中止、不刪任何東西。
- 放大既有窗的 undo 依 apply 前的快照還原型別與窗台高；僅在「apply 時新建的型別」沒有任何實體使用時才刪除該型別。
- 置換固定窗的 undo 依 apply 前的快照重建原窗（型別、宿主、位置、參數、方向、全域參數關聯）。
- 不使用任何幾何推測來決定「要刪哪些元素」。

## 4. 已知限制

- 計畫為暫存，跨文件或跨 session 不可用；plan 後若模型被改動，apply 會重新驗證，不符則拒絕。
- 規劃專用檢核器 `CheckSmokeExhaustWindowsForPlanning` 是作者對檢核邏輯的修改版（窗戶歸屬以 FromRoom/ToRoom 為準、排除不在房間垂直範圍內的窗），與穩定的 `check_smoke_exhaust_windows` 計算結果可能略有差異，兩者尚未對齊。
- 所有數值（窗尺寸、有效面積）以工具本次回傳為準，不得自行推算。
- undo 只驗證「元素還在、類別／類型沒變」，**不比對 apply 之後使用者做的修改**（移動、改參數、翻轉）：這些修改會隨 undo 一起消失。undo 前請先確認那些窗沒有被手動調整過。
- Revit 刪除窗時會連帶刪除依附在它上面的元素（例如之後才加上的窗標籤）。plan undo 會把這些連帶刪除的 ID 列在回傳的 `AlsoDeletedDependentIds`；看到非空時，請確認那些元素是否需要補回（Revit 的「復原」仍可整筆退回）。
- undo 的交易若沒有成功提交，操作記錄會保留，可以再試一次（2026-12-22 收編審查時補上；原版會把記錄刪掉並回報成功）。
