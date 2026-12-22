// 實驗性收編（wave H6，2026-12-22）：@ottina fork 的 DWG 雙線牆建牆（create_walls_from_dwg）。
// 相關方法：domain/dwg-double-line-wall-extraction.md。未經本專案 Revit 實機驗證，只在 REVIT_MCP_EXPERIMENTAL=1 時註冊。
import { Tool } from "@modelcontextprotocol/sdk/types.js";

export const expDwgWallTools: Tool[] = [
    {
        name: "create_walls_from_dwg",
        description: "從 CAD 指定圖層（雙線畫法）自動計算中心線並建立 Revit 牆壁。會自動辨識雙線間距並建立對應的牆壁類型（或使用指定的類型）。",
        inputSchema: {
            type: "object",
            properties: {
                layerName: {
                    type: "string",
                    description: "CAD 牆壁線條的圖層名稱（必填）",
                },
                wallTypeName: {
                    type: "string",
                    description: "（選填）指定的牆壁類型名稱（例如「RC牆-15cm」）。若未指定，則使用系統預設牆壁類型。",
                },
                baseLevel: {
                    type: "string",
                    description: "底部基準樓層名稱（例如「1FL」）",
                },
                topLevel: {
                    type: "string",
                    description: "（選填）頂部樓層名稱。若未指定則使用預設高度。",
                }
            },
            required: ["layerName", "baseLevel"],
        },
    }
];
