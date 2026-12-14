---
name: tag-leader-orthogonal-alignment
description: "標籤引線正交整理方法：以 Revit API 讀取 IndependentTag 的幾何姿態（LeaderEnd、LeaderElbow、TagHeadPosition）與視圖方向軸，將斜向引線整理成 90 度折線，箭頭端點不動。當使用者提到標籤引線整理、引線拉直、正交引線、出圖整理、IndependentTag、LeaderElbow、orthogonal tag leader 時觸發。"
metadata:
  version: "1.0"
  updated: "2026-12-15"
  created: "2026-12-15"
  references:
    - "Autodesk.Revit.DB.IndependentTag (LeaderEndCondition, GetTaggedReferences, GetLeaderEnd, HasLeaderElbow, SetLeaderElbow, TagHeadPosition)"
    - "Autodesk.Revit.DB.View (RightDirection, UpDirection)"
  related:
    - view-link-cleanup-workflow.md
    - section-datum-adjustment.md
    - auto-dimension-workflow.md
    - dedup-detail-elements-workflow.md
    - auto-sheet-layout.md
  referenced_by: []
  tags: [tag, leader, annotation, orthogonal, IndependentTag, 標籤, 引線, 正交, 出圖整理]
---

# 標籤引線正交整理（Orthogonal Tag Leader Alignment）

把視圖中歪斜的標籤引線整理成沿視圖水平／垂直軸的 90 度折線。

> **工具現況**：本文件是方法文件，目前**沒有對應的 MCP 工具**（標籤工具僅有唯讀的 `get_all_tags`）。AI Agent 不可假設可以直接呼叫。
>
> **實測範圍**：Revit 2027，平面視圖、旋轉 30 度的平面視圖、剖面視圖；門標籤與牆標籤；`Attached` 與 `Free` 兩種引線。立面視圖、多重引線標籤、其他 Revit 版本尚未實測。

## 1. 原則：用幾何姿態計算，不用截圖猜座標

引線端點、折點與標籤位置都能由 API 直接讀到，以數學計算即可得到確定的結果，不需要視覺模型判讀截圖。

## 2. 步驟

### 2.1 解除終點貼附

```csharp
if (tag.LeaderEndCondition != LeaderEndCondition.Free)
{
    tag.LeaderEndCondition = LeaderEndCondition.Free;
    doc.Regenerate();
}
```

`Attached` 狀態下無法讀取 `GetLeaderEnd`。

### 2.2 讀取姿態

| 資料 | 來源 |
| :--- | :--- |
| 箭頭端點 | `tag.GetLeaderEnd(reference)`，逐一走訪 `GetTaggedReferences()` |
| 目前折點 | `tag.HasLeaderElbow(reference)` 為真時才呼叫 `GetLeaderElbow` |
| 落點 | `tag.TagHeadPosition` |
| 視圖軸 | `view.RightDirection`、`view.UpDirection` |

### 2.3 計算折點

```csharp
double du = (tag.TagHeadPosition - end).DotProduct(view.RightDirection);
double dv = (tag.TagHeadPosition - end).DotProduct(view.UpDirection);

XYZ horizontalFirst = end + view.RightDirection * du;  // 先水平、後垂直
XYZ verticalFirst   = end + view.UpDirection * dv;     // 先垂直、後水平
```

- 目前折點在視圖平面上等於 `horizontalFirst` 時改用 `verticalFirst`，否則用 `horizontalFirst`，重複執行即可切換。
- `du` 或 `dv` 為 0 時引線本來就是直線，折點取中點。

### 2.4 寫入

`tag.SetLeaderElbow(reference, elbow)`，只寫折點，不寫箭頭端點。整批放在一個 `Transaction`（一次復原），每個標籤再包一個 `SubTransaction`，失敗時單獨還原並回報。

## 3. 實測踩坑

1. **不可用 `tag.get_BoundingBox(view)` 推算落點**：外框包含引線，邊緣落在箭頭上，折點會與箭頭重合，引線仍是一條斜線。
2. **不可用標籤文字框中心當落點**：文字框中心與 `TagHeadPosition` 可能有偏移，最後一段會微斜。實測中引線接向 `TagHeadPosition`。
3. **剛解除貼附時箭頭座標可能不可信**：標籤尚未被畫出，或先前的切換被還原後尚未重畫時，`GetLeaderEnd` 可能回傳標籤頭，寫入折點會把箭頭搬走。讀到的箭頭等於標籤頭時應跳過並回報，畫面更新後再執行。
4. **世界座標 X/Y 不適用旋轉平面與剖面**：一律用視圖軸分解。

## 4. 驗收檢查

- 兩段引線分別平行視圖水平軸與垂直軸（另一軸的差值為 0）。
- 箭頭端點座標與整理前相同。
- 一次復原可回到整理前狀態。
- 匯出視圖影像目視確認：只看數值可能漏掉「最後一段微斜」。

## 5. 出圖整理連續技（Drawing Cleanup Combo）

引線整理適合排在視圖內容定型之後、上圖紙之前，可與既有流程串接：

| 順序 | 文件 | MCP 工具 | 排在這裡的原因 |
| :---: | :--- | :--- | :--- |
| 1 | `view-link-cleanup-workflow.md` | `get_link_display_settings`、`set_link_display_settings` | 先清掉連結模型的基準元件雜訊 |
| 2 | `section-datum-adjustment.md` | `adjust_section_datums` | 基準線與裁剪範圍先定型 |
| 3 | `dedup-detail-elements-workflow.md`、`auto-dimension-workflow.md` | `dedup_detail_elements_in_view`、`auto_dimension_walls` | 詳圖與尺寸先就位，標籤不再被推擠 |
| 4 | **本文件** | （尚無工具） | 註記的最後精修 |
| 5 | `auto-sheet-layout.md` | `set_layout_boundary`、`auto_layout_sheets` | 視圖整理完再排入圖紙 |

- 此順序是建議流程；**僅第 4 步的幾何方法經過本文件的實測**，整條串接尚未端到端跑過。
- 若流程中要改視圖比例，請在第 4 步之前完成。

## 6. 工具介面建議（尚未實作）

| 項目 | 內容 |
| :--- | :--- |
| 名稱 | `align_tag_leaders_orthogonal` |
| 輸入 | `viewId`（選填）、`elementIds`（選填）、`mode`：`toggle`（預設）／`horizontal_first`／`vertical_first` |
| 回傳 | `adjustedCount`、`skippedCount`，每個標籤的 `elementId`、`leaderEnd`、`previousElbow`、`newElbow`、`tagHead` |
