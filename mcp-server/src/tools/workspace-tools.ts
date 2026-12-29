import { execFile } from "node:child_process";
import { fileURLToPath } from "node:url";
import { promisify } from "node:util";
import { McpServer } from "@modelcontextprotocol/sdk/server/mcp.js";
import { z } from "zod";
import type { AppConfig } from "../config.js";
import type { BridgeClient } from "../bridge-client.js";
import { listModules, listScenes, readModXml, writeModXml } from "../xml/module-xml.js";
import { searchPrefabs } from "../xml/prefabs.js";

function jsonResult(data: unknown) {
  return {
    content: [{ type: "text" as const, text: JSON.stringify(data, null, 2) }],
  };
}

const dialogScript = fileURLToPath(new URL("../../scripts/editor-dialogs.ps1", import.meta.url));

/** Runs outside the editor, so it works before the bridge is loaded and while a dialog blocks the main thread. */
async function editorDialogs(dismiss: boolean, watchSeconds: number): Promise<unknown> {
  const args = ["-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-File", dialogScript, "-WatchSeconds", String(watchSeconds)];
  if (dismiss) args.push("-Dismiss");
  const { stdout } = await promisify(execFile)("powershell.exe", args, {
    windowsHide: true,
    timeout: (watchSeconds + 30) * 1000,
    maxBuffer: 8 * 1024 * 1024,
  });
  return JSON.parse(stdout);
}

export function registerWorkspaceTools(server: McpServer, config: AppConfig, bridge: BridgeClient) {
  server.tool(
    "editor_status",
    "检查骑砍2编辑器实时桥接 (BannerlordEditorBridge) 是否在线、当前打开的场景状态，以及本地 Bannerlord 安装路径与离线读写模式状态。",
    {},
    async () => {
      const health = await bridge.checkHealth();
      return jsonResult({
        mode: health.connected ? "live+offline" : "offline-only",
        bridgeUrl: config.bridgeUrl,
        bridgeConnected: health.connected,
        bridgeHealth: health.health ?? null,
        bridgeHint: health.connected
          ? health.health?.hasActiveScene
            ? `已连接到运行中的编辑器场景: ${health.health.sceneName}`
            : "桥接已连接，但当前未打开场景。请在 Bannerlord Modding Kit 中打开场景，或直接使用 xscene_* 离线工具。"
          : "实时桥接未连接（请先在 Modding Kit 启动器勾选 BannerlordEditorBridge 并启动编辑器），当前可直接使用离线 xscene_* / search_prefabs / mod_* 工具。",
        bannerlordDir: config.bannerlordDir,
        modulesDir: config.modulesDir,
        backupDir: config.backupDir,
      });
    }
  );

  server.tool(
    "editor_dialogs",
    "[编辑器弹窗] 查看编辑器当前的弹窗，并可自动点掉已知的无害弹窗：RGL WARNING / RGL CONTENT WARNING / Always Ignore? / Mod change 点确定，Safe Mode 和 “application faced a problem” 点否。其他弹窗（包括“是否保存”）只列出不点。不依赖桥接，编辑器启动阶段也能用；启动时可设 watchSeconds 持续盯着。只管编辑器，不碰游戏客户端。",
    {
      action: z.enum(["list", "dismiss_warnings"]).optional().default("list").describe("list=只看不点（默认）；dismiss_warnings=点掉上述已知弹窗，并返回每个弹窗的原文"),
      watchSeconds: z.number().int().min(0).max(120).optional().default(0).describe("持续盯多少秒，0=只处理当前这一批；编辑器启动约需几分钟，可多次调用"),
    },
    async ({ action, watchSeconds }) => jsonResult(await editorDialogs(action === "dismiss_warnings", watchSeconds))
  );

  server.tool(
    "list_modules",
    "列出本地骑砍2 Modules 目录下的所有官方/自定义 Mod 模块（包含 SceneObj / Prefabs / ModuleData / Editor DLL 状态）。",
    {
      includeOfficial: z.boolean().optional().default(true).describe("是否包含官方模块（Native/SandBox 等），默认 true"),
    },
    async ({ includeOfficial }) => {
      const modules = listModules(config, includeOfficial);
      return jsonResult({
        modulesDir: config.modulesDir,
        count: modules.length,
        modules,
      });
    }
  );

  server.tool(
    "list_scenes",
    "列出骑砍2所有模块或指定模块中的 scene.xscene 场景文件（含体积与 8MB 稳定性预警）。",
    {
      moduleId: z.string().optional().describe("限定模块文件夹名，例如 GuiyiStreets 或 Native"),
      nameContains: z.string().optional().describe("按场景名称关键字过滤（不区分大小写）"),
      includeBackups: z.boolean().optional().default(false).describe("是否包含 Backups 目录下的备份场景，默认 false"),
      limit: z.number().int().min(1).max(300).optional().default(100),
    },
    async (args) => {
      return jsonResult(listScenes(config, args));
    }
  );

  server.tool(
    "search_prefabs",
    "离线检索游戏本体与所有 Mod 的 Prefabs/*.xml，快速查找可用 Prefab 名称、标签和关联 Mesh（可用于 live_create_entity 或 xscene_create_entity）。",
    {
      query: z.string().optional().describe("Prefab 名称关键字（不区分大小写），例如 aserai_house、lamp、wall"),
      moduleId: z.string().optional().describe("限定在某个模块内搜索，例如 Native 或自定义 Mod"),
      tag: z.string().optional().describe("按 Tag 精确匹配"),
      meshContains: z.string().optional().describe("按 meta_mesh_component 名称关键字过滤"),
      offset: z.number().int().min(0).optional().default(0),
      limit: z.number().int().min(1).max(200).optional().default(50),
    },
    async (args) => {
      return jsonResult(searchPrefabs(config, args));
    }
  );

  server.tool(
    "mod_read_xml",
    "读取骑砍2 Mod 中的 XML 文件片段（如 SubModule.xml、Prefabs/*.xml、ModuleData/*.xml），支持按行范围分页阅读。",
    {
      filePath: z.string().describe("XML 文件的绝对路径"),
      startLine: z.number().int().min(1).optional().default(1),
      endLine: z.number().int().min(1).optional(),
    },
    async ({ filePath, startLine, endLine }) => {
      return jsonResult(readModXml(config, filePath, { startLine, endLine }));
    }
  );

  server.tool(
    "mod_write_xml",
    "安全写入骑砍2 Mod 的 XML 文件（写入前强制进行 XML 语法校验、自动备份原文件并原子替换）。注意：编辑 scene.xscene 优先使用专用 xscene_* 工具。",
    {
      filePath: z.string().describe("目标 XML 文件绝对路径"),
      xmlContent: z.string().describe("完整的合法 XML 内容"),
    },
    async ({ filePath, xmlContent }) => {
      return jsonResult(writeModXml(config, filePath, xmlContent));
    }
  );
}
