---
name: revit-gui-toast-notification-spec
description: "Revit Add-in GUI 介面設計規範，重點規範非阻塞 Toast 浮動通知與 TaskDialog 異常診斷的使用時機與實做標準。"
metadata:
  version: "1.1"
  confidentiality: public
  updated: "2026-12-22"
  created: "2026-09-21"
  related:
    - xaml-decoupled-ui-preview-workflow.md
    - button-and-ai-shared-command-layer.md
  referenced_by:
    - xaml-decoupled-ui-preview-workflow.md
  tags: [gui, toast, notification, taskdialog, wpf, ux]
---

# Revit Add-in GUI Design & Notification Specification
（Revit 增益集 GUI 與通知設計規範）

## 📌 概述
本規範訂定 Revit 增益集 (Add-in) 之使用者介面 (UI) 與互動通知 (UX) 設計標準，區分「非阻塞 Toast 浮動通知」與「阻塞式 TaskDialog / 關鍵對話框」的使用時機與實做標準。

---

## 1. Toast 視窗 (非阻塞浮動通知規範)

### 💡 核心原則
對於**非破壞性、純資訊回報與頻繁操作型**功能（如：複製族群名稱、確認當前檔案狀態/環境、匯出完成提示等），**一律嚴禁使用會卡住 UI 與工作流的阻塞式對話框 (`TaskDialog.Show()` / `MessageBox.Show()`)**。必須採用 **WPF Toast 非阻塞浮動通知視窗**。

### 🎯 使用時機
- **複製/輸出操作成功**：如「複製當前族群名稱」、「檔案路徑已複製」。
- **檔案環境與狀態快速確認**：如「確認當前檔案為專案端 (.rvt)、元件庫本體檔 (.rfa) 還是專案臨時快取檔」。
- **背景任務完成通知**：不需使用者點擊 OK/Cancel 選擇的純狀態回報。

### ⚙️ UI/UX 設計規範
1. **非阻塞 (Non-modal)**：不取得主焦點，不干擾滑鼠點選與繪圖區域操作，使用者無需手動點擊「確定」或按 `Enter`。
2. **自動倒數關閉 (Auto-dismiss)**：顯示於螢幕/Revit 主視窗右下角（或上方），停留 **2.5 ~ 3.5 秒**後自動淡出關閉。
3. **視覺樣式**：
   - 深色/半透明現代化圓角卡片 (`CornerRadius = 10` / `#1E1E1E`)。
   - 包含簡潔 Icon/Badge 標頭、標題與說明文字。
   - 具備 DropShadow 陰影效果提升視覺辨識度。
   - **嚴禁在 UI 中使用 Emoji 符號**（Emoji 在 Revit 的繪製環境中容易顯示成方塊或亂碼，須使用純文字與標準 ASCII 符號）。

---

## 2. 阻塞式 TaskDialog (關鍵確認與異常診斷規範)

### 💡 核心原則
僅在以下狀況使用 Revit 原生 `TaskDialog`：
1. **需使用者做出二選一決定**（例如：覆蓋檔案與否、批次刪除確認）。
2. **未捕獲例外 (Uncaught Exception)**：必須搭配 `ExpandedContent` 呈現完整 Traceback。

---

## 3. UI 互動對照表

| 通知類型 | 互動方式 | 適用時機與範例 |
| :--- | :--- | :--- |
| **Toast 非阻塞通知** | 自動關閉 (2.5s)，不擋滑鼠與鍵盤 | 1. 複製當前族群名稱完成<br>2. 確認當前檔案狀態 (專案端 / 元件庫本體 / 專案臨時快取)<br>3. 快速輸出/備份完成提示 |
| **TaskDialog 阻塞彈窗** | 必須手動點擊 OK / Cancel / 按鍵 | 1. 批次寫回前的二次確認<br>2. 嚴重錯誤與 Exception 堆疊追蹤 (ExpandedContent) |
