#!/usr/bin/env node
import { McpServer } from "@modelcontextprotocol/sdk/server/mcp.js";
import { StdioServerTransport } from "@modelcontextprotocol/sdk/server/stdio.js";
import { loadConfig } from "./config.js";
import { BridgeClient } from "./bridge-client.js";
import { registerWorkspaceTools } from "./tools/workspace-tools.js";
import { registerBridgeTools } from "./tools/bridge-tools.js";
import { registerXSceneTools } from "./tools/xscene-tools.js";
import { registerAdvancedTools } from "./tools/advanced-tools.js";

const config = loadConfig();
const bridge = new BridgeClient(config);

const server = new McpServer(
  {
    name: "bannerlord-editor-mcp",
    version: "1.1.0",
  },
  {
    instructions: [
      "你是《骑马与砍杀2：霸主》(Mount & Blade II: Bannerlord) 场景与 Mod 编辑器 MCP 助手。",
      "使用前建议先调用 editor_status 判断当前处于『实时联调模式 (live+offline)』还是『离线模式 (offline-only)』：",
      "- 场景管理：live_open_scene / live_reload_scene / live_save_scene 可直接开关、重载和保存场景。",
      "- 编辑器弹窗：editor_dialogs 可列出弹窗，或用 dismiss_warnings 点掉 RGL WARNING 等已知无害弹窗（桥接没连上也能用）；“是否保存”由 live_open_scene / live_reload_scene 的 unsavedChanges 决定。",
      "- 模型导入/重导：asset_import_fbx 可将 FBX 导入/更新到目标模块 AssetSources，触发 CheckResourceModifications 并校验 .tpac 与 Mesh 加载结果。",
      "- 寻路网格 (NavMesh)：navmesh_generate 生成并保存原生 RNM1/NMG9 navmesh.bin；navmesh_mark_area 给指定区域标「能走/不能走」；live_navmesh_set_walkable 实时开关通行；navmesh_check_path 检查两点（或批量路线）通不通。",
      "- 后台镜头截图：live_camera_screenshot 默认 mode='offscreen'，在后台 GPU 离屏渲染指定镜头角度并直接回传截图，不占用户屏幕。",
      "- 读编辑器报错：editor_get_errors 读取实时 C# 异常/警告与 rgl_log 原生日志（自动去噪）；live_check_scene_problems 触发当前场景资源与问题体检。",
      "- 实体与场景编辑：在线用 live_* 工具，离线或大批量修改用 xscene_* 工具（自动备份、无损保留地形）。",
    ].join("\n"),
  }
);

registerWorkspaceTools(server, config, bridge);
registerBridgeTools(server, bridge);
registerXSceneTools(server, config);
registerAdvancedTools(server, config, bridge);

async function main() {
  const transport = new StdioServerTransport();
  await server.connect(transport);
}

main().catch((err) => {
  console.error("bannerlord-editor-mcp fatal error:", err);
  process.exit(1);
});
