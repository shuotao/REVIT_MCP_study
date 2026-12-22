#!/usr/bin/env node

/**
 * Revit MCP Server
 * Bridge between AI and Revit via MCP
 */

import { Server } from "@modelcontextprotocol/sdk/server/index.js";
import { StdioServerTransport } from "@modelcontextprotocol/sdk/server/stdio.js";
import {
  CallToolRequestSchema,
  ListToolsRequestSchema,
  ListResourcesRequestSchema,
  ReadResourceRequestSchema,
  Tool,
} from "@modelcontextprotocol/sdk/types.js";
import { RevitSocketClient } from "./socket.js";
import { registerRevitTools, executeRevitTool } from "./tools/revit-tools.js";
import { isExperimentalToolBlocked, isToolCallable, EXPERIMENTAL_ENV } from "./tools/index.js";
import { listAppResources, readAppResource } from "./apps/register-apps.js";

// MCP Server Instance
const server = new Server(
  {
    name: "revit-mcp-server",
    version: "1.0.0",
  },
  {
    capabilities: {
      tools: {},
      // MCP Apps (io.modelcontextprotocol/ui): serve ui:// HTML resources for interactive tools.
      resources: {},
    },
  }
);

// Revit Socket Client
const revitClient = new RevitSocketClient();

/**
 * Handle List Tools Request
 */
server.setRequestHandler(ListToolsRequestSchema, async () => {
  const tools = registerRevitTools();
  console.error(`[MCP Server] Registered ${tools.length} Revit tools`);
  return { tools };
});

/**
 * Handle List Resources Request (MCP Apps: ui:// interactive UI resources)
 */
server.setRequestHandler(ListResourcesRequestSchema, async () => {
  return { resources: listAppResources() };
});

/**
 * Handle Read Resource Request (serves the ui:// App HTML)
 */
server.setRequestHandler(ReadResourceRequestSchema, async (request) => {
  const resource = readAppResource(request.params.uri);
  if (!resource) {
    throw new Error(`Resource not found: ${request.params.uri}`);
  }
  return resource;
});

/**
 * Handle Call Tool Request
 */
server.setRequestHandler(CallToolRequestSchema, async (request) => {
  console.error(`[MCP Server] Calling tool: ${request.params.name}`);
  console.error(`[MCP Server] Arguments:`, JSON.stringify(request.params.arguments, null, 2));

  try {
    // 實驗性工具未啟用：在連線 Revit 之前就拒絕（executeRevitTool 內還有同一道檢查）
    if (isExperimentalToolBlocked(request.params.name)) {
      throw new Error(
        `工具 ${request.params.name} 是實驗性工具（未經 Revit 實機驗證），預設停用。` +
          `要使用請在 MCP client 設定 env "${EXPERIMENTAL_ENV}": "1" 後重啟。`
      );
    }
    // 允許清單：只接受 tools/list 列出的名稱（完全相符）。見 tools/index.ts isToolCallable。
    if (!isToolCallable(request.params.name)) {
      throw new Error(`Unknown tool: ${request.params.name}（不在本伺服器目前的工具清單中，名稱需完全相符）`);
    }

    // Check Revit Connection
    if (!revitClient.isConnected()) {
      // 取得目前 AI 客戶端名稱（MCP initialize 的 clientInfo.name），連線時一併回報給 Revit add-in
      const clientInfo = server.getClientVersion();
      revitClient.clientName = clientInfo?.name || "unknown";
      console.error(`[MCP Server] Revit not connected, connecting as client="${revitClient.clientName}"...`);
      await revitClient.connect();
    }

    // Execute Revit Tool
    const result = await executeRevitTool(
      request.params.name,
      request.params.arguments || {},
      revitClient
    );

    console.error(`[MCP Server] Tool executed successfully`);

    // 影像結果（capture_view_image）改用 image content block 回傳。
    // 若照一般路徑塞進 JSON 字串，AI client 拿到的只是一長串 base64 文字，看不到圖 —— 工具等於白做。
    // base64 抽離後，其餘欄位仍以 text block 附上，讓視圖名稱、尺寸、Warnings 不會遺失。
    if (result && typeof result === "object" && typeof (result as any).ImageBase64 === "string") {
      const { ImageBase64, ...meta } = result as Record<string, any>;
      console.error(
        `[MCP Server] Returning image content (${ImageBase64.length} base64 chars, ${meta.MimeType || "image/png"})`
      );
      return {
        content: [
          {
            type: "image",
            data: ImageBase64,
            mimeType: typeof meta.MimeType === "string" ? meta.MimeType : "image/png",
          },
          {
            type: "text",
            text: JSON.stringify(meta, null, 2),
          },
        ],
      };
    }

    return {
      content: [
        {
          type: "text",
          text: JSON.stringify(result, null, 2),
        },
      ],
    };
  } catch (error) {
    const errorMessage = error instanceof Error ? error.message : String(error);
    console.error(`[MCP Server] Tool execution failed: ${errorMessage}`);

    return {
      content: [
        {
          type: "text",
          text: `Error: ${errorMessage}`,
        },
      ],
      isError: true,
    };
  }
});

/**
 * Start Server
 */
async function main() {
  console.error("Revit MCP Server starting...");
  console.error("Waiting for Revit Plugin...");

  const transport = new StdioServerTransport();
  await server.connect(transport);

  const configuredPort = process.env.REVIT_MCP_PORT || "8964";
  console.error("MCP Server Started");
  console.error(`Socket Server listening on ${configuredPort}`);

  // 處理優雅退出
  const shutdown = async () => {
    console.error("\n[MCP Server] 正在關閉伺服器...");
    try {
      await revitClient.disconnect();
      console.error("[MCP Server] 已中斷 Revit 連線");
    } catch (e) {
      // 忽略關閉時的錯誤
    }
    process.exit(0);
  };

  process.on("SIGINT", shutdown);
  process.on("SIGTERM", shutdown);
}

main().catch((error) => {
  console.error("Server startup failed", error);
  process.exit(1);
});