---
name: link-display-copy-workflow
description: "複製 Revit 連結顯示設定。使用者要求複製連結模型顯示方式、Copy Links Display 或 copy_link_display_settings 時，依本流程選擇來源、目標與複製範圍。"
metadata:
  version: "1.0"
  created: "2026-12-15"
  updated: "2026-12-15"
  contributors: ["Codex"]
  references:
    - "https://www.revitapidocs.com/2024/3ecc27ef-b5f0-26e0-6584-7cb7668ed1f2.htm"
    - "https://www.revitapidocs.com/2025/news"
  related: [view-template-filter-override-sync.md]
  referenced_by: []
  tags: [連結顯示設定, 連結模型, 視圖樣板, Copy Links Display, copy_link_display_settings]
---

# 複製 Revit 連結顯示設定

將同一份 Revit 文件內，一個來源視圖或視圖樣板的 RVT 連結顯示設定套用到一個或多個目標。操作前先確認哪些連結模型在目標視圖中必須保留原有設定。

## 操作

1. AI 呼叫一次 `copy_link_display_settings`，傳入 `{"action":"open"}`，保留回傳的 `requestId`。請使用者在 Revit 視窗完成選擇。
2. 在「選擇來源」選一個視圖或視圖樣板，按「下一步」。同名樓層視圖可依「視圖類型」辨識平面或天花平面。
3. 在「選擇目標」勾選要更新的視圖或視圖樣板。工具會排除由樣板控制連結圖形的目標視圖。
4. 若所有連結都要同步，按「複製全部連結」。若只要部分模型，按「選擇複製連結模型」，勾選連結類型後按「開始複製」。
5. 使用者確認後，MCP 自動執行，Revit 視窗顯示各目標的結果。只有需要在對話中查詢進度或結果時，才以同一個 `requestId` 呼叫 `action=status`。

## 如何選擇範圍

假設來源視圖的 **A.rvt** 使用自訂顯示，而使用者要求目標視圖的 **B.rvt** 保留原設定。

| 複製範圍 | 套用結果 |
|---|---|
| 複製全部連結 | 透過視圖樣板轉移整組 RVT 連結顯示設定，包含 A 的自訂設定，也會套用來源中 B 的設定。 |
| 選擇複製連結模型 | 只勾 A 時，只對 A 的連結類型寫入支援的設定，B 保留原設定。可勾選的項目依 Revit 版本而異。 |

- **Revit 2024** 的指定模式會停用自訂模型。若需求是「只複製自訂的 A、保留 B」，請說明此組合無法執行。只有使用者明確接受同步全部模型時，才可按「返回目標」再選「複製全部連結」。
- **Revit 2025 起**，指定模式可以勾選自訂的 A。工具只轉移 API 支援的連結類型設定，範圍不含實例覆寫、半色調、底圖、類別及篩選器覆寫。若需求包含這些細項，應在確認前說明限制。

若使用者要同步的是視圖樣板本身的篩選器圖形覆寫，請參閱[視圖樣板篩選器圖形覆寫同步方法](view-template-filter-override-sync.md)。
