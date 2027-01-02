import fs from "node:fs";
import path from "node:path";
import { McpServer } from "@modelcontextprotocol/sdk/server/mcp.js";
import { z } from "zod";
import type { AppConfig } from "../config.js";
import { resolveSceneFilePath } from "../config.js";
import type { BridgeClient } from "../bridge-client.js";
import { importOrReimportFbx } from "../assets/fbx-import.js";
import { readRglLogEntries, resolveLogFiles } from "../logs/rgl-logs.js";
import {
  checkNavMeshPathOffline,
  generateGridNavMesh,
  inspectNavMesh,
  markNavMeshAreas,
  readNavMeshBin,
  writeNavMeshBin,
  type ZoneShape,
} from "../navmesh/rnm1.js";
import { getXSceneInfo } from "../xml/xscene.js";

const Point2DSchema = z.object({
  x: z.number(),
  y: z.number(),
  z: z.number().optional(),
});

const ZoneSchema = z.discriminatedUnion("type", [
  z.object({
    type: z.literal("rect"),
    minX: z.number(),
    maxX: z.number(),
    minY: z.number(),
    maxY: z.number(),
  }),
  z.object({
    type: z.literal("circle"),
    x: z.number(),
    y: z.number(),
    radius: z.number().positive(),
  }),
  z.object({
    type: z.literal("polygon"),
    points: z
      .array(z.union([z.object({ x: z.number(), y: z.number() }), z.tuple([z.number(), z.number()])]))
      .min(3),
  }),
]);

const SceneLocatorShape = {
  scenePath: z.string().optional().describe("scene.xscene 路径或场景目录路径（如 Modules/GuiyiStreets/SceneObj/Shazhou_848_R12）"),
  moduleId: z.string().optional().describe("模块名（与 sceneName 搭配使用）"),
  sceneName: z.string().optional().describe("场景目录名（与 moduleId 搭配使用）"),
};

function jsonResult(data: unknown) {
  return {
    content: [{ type: "text" as const, text: JSON.stringify(data, null, 2) }],
  };
}

async function resolveNavMeshPath(
  config: AppConfig,
  bridge: BridgeClient,
  locator: { scenePath?: string; moduleId?: string; sceneName?: string }
): Promise<{ navMeshPath: string; sceneDir: string; xscenePath: string; moduleId?: string; sceneName?: string }> {
  if (locator.scenePath || (locator.moduleId && locator.sceneName)) {
    const xscenePath = resolveSceneFilePath(config, locator);
    const sceneDir = path.dirname(xscenePath);
    return {
      navMeshPath: path.join(sceneDir, "navmesh.bin"),
      sceneDir,
      xscenePath,
      moduleId: locator.moduleId,
      sceneName: locator.sceneName || path.basename(sceneDir),
    };
  }

  // Fallback: auto-resolve from active live editor scene
  const health = await bridge.checkHealth();
  if (health.connected && health.health?.hasActiveScene && health.health.sceneName && config.bannerlordDir) {
    const modPath = health.health.modulePath || "";
    const match = /Modules[\\/]([^\\/]+)/i.exec(modPath);
    const modId = match ? match[1] : undefined;
    if (modId) {
      const sceneDir = path.join(config.bannerlordDir, "Modules", modId, "SceneObj", health.health.sceneName);
      return {
        navMeshPath: path.join(sceneDir, "navmesh.bin"),
        sceneDir,
        xscenePath: path.join(sceneDir, "scene.xscene"),
        moduleId: modId,
        sceneName: health.health.sceneName,
      };
    }
  }

  throw new Error(
    "无法定位目标场景：请传入 scenePath 或 (moduleId + sceneName)，或者先在 Bannerlord 编辑器中打开场景。"
  );
}

export function registerAdvancedTools(server: McpServer, config: AppConfig, bridge: BridgeClient) {
  // =========================================================================
  // 1. Import & Re-import FBX Models
  // =========================================================================

  server.tool(
    "asset_import_fbx",
    "[模型导入/重导] 传入本地 FBX 路径与目标模块，自动放入/更新到 Modules/<moduleId>/AssetSources，触发运行中 Modding Kit 的 CheckResourceModifications 重导资源，并校验 .tpac 更新、引擎 Mesh 加载状态与导入报错。",
    {
      fbxPath: z.string().describe("本地 .fbx 模型文件绝对路径"),
      moduleId: z.string().describe("目标骑砍2模块名，例如 GuiyiStreets、GuiyiCity88"),
      subFolder: z.string().optional().describe("可选，AssetSources 下的子目录名"),
      expectedMeshNames: z
        .array(z.string())
        .optional()
        .describe("可选，期望在引擎中验证加载的 Mesh/MetaMesh 名称列表（不传则自动从 FBX 内提取）"),
      waitMs: z.number().int().min(500).max(10000).optional().default(2000).describe("触发重导后等待引擎刷盘校验的毫秒数"),
    },
    async (args) => jsonResult(await importOrReimportFbx(config, bridge, args))
  );

  // =========================================================================
  // 2. Open / Reload / Save Scene
  // =========================================================================

  server.tool(
    "live_open_scene",
    "[实时编辑器-场景管理] 通过编辑器自己的“打开场景”菜单打开指定场景，并自动填好文件路径。大场景约需一分钟：返回 loading 时请轮询 editor_status 的 sceneOpen.state，直到 opened，不要重复调用。",
    {
      sceneName: z.string().describe("场景目录名，例如 Shazhou_848_R12"),
      moduleId: z.string().optional().describe("所属模块名，例如 GuiyiStreets（建议提供以避免同名冲突）"),
      unsavedChanges: z.enum(["ask", "save", "discard"]).optional().default("ask").describe("编辑器询问是否保存当前场景时：ask=停下等用户自己选（默认）；save=选 Yes，先保存再继续（覆盖前自动备份 scene.xscene，结果看 previousScene）；discard=选 No，丢弃未保存改动，仅在用户明确同意时使用"),
    },
    async (args) => jsonResult(await bridge.post("/scene/open", args))
  );

  server.tool(
    "live_reload_scene",
    "[实时编辑器-场景管理] 重新从磁盘加载当前打开的场景（在离线修改 scene.xscene 或生成/更新 navmesh.bin 后，一键刷新编辑器视口与寻路数据）。",
    {
      moduleId: z.string().optional().describe("可选，显式指定模块名"),
      unsavedChanges: z.enum(["ask", "save", "discard"]).optional().default("ask").describe("编辑器询问是否保存当前场景时：ask=停下等用户自己选（默认）；save=选 Yes，先保存再继续（覆盖前自动备份 scene.xscene，结果看 previousScene），注意会盖掉刚在磁盘上离线改的 scene.xscene，离线改过就别用；discard=选 No，丢弃未保存改动，仅在用户明确同意时使用"),
    },
    async (args) => jsonResult(await bridge.post("/scene/reload", args))
  );

  server.tool(
    "live_save_prt_local",
    "单独执行 GI 的 Save To Local，保存探针编辑数据。不会保存整张场景或发布游戏用 prt_data.bin。先用 dryRun 检查。超时勿直接重试。",
    {
      sceneName: z.string().min(1).describe("当前场景目录名，必须匹配"),
      moduleId: z.string().min(1).describe("当前模块目录名，必须匹配"),
      dryRun: z.boolean().default(false),
    },
    async (args) => jsonResult(await bridge.post("/scene/prt/save-local", args))
  );

  server.tool(
    "live_save_scene",
    "[实时编辑器-场景管理] 触发编辑器保存当前场景到磁盘，并自动轮询校验 scene.xscene 时间戳是否实际更新。",
    {
      waitMs: z.number().int().min(500).max(10000).optional().default(3000).describe("等待磁盘保存完成的超时时间（毫秒）"),
    },
    async (args) => jsonResult(await bridge.post("/scene/save", args))
  );

  // =========================================================================
  // 3. NavMesh Generate / Mark Walkable or Unwalkable / Inspect / Check Path
  // =========================================================================

  server.tool(
    "navmesh_inspect",
    "[寻路网格] 检查场景的寻路网格信息（顶点/边/面数、包围盒、FaceGroup 分布、连通孤岛数）。支持直接读 navmesh.bin，也支持读运行中编辑器的实时 NavMesh。",
    {
      ...SceneLocatorShape,
      preferLive: z.boolean().optional().default(false).describe("为 true 时优先读取运行中编辑器的实时 NavMesh 状态"),
    },
    async ({ preferLive, ...locator }) => {
      if (preferLive) {
        return jsonResult(await bridge.post("/scene/navmesh/info", {}));
      }
      const { navMeshPath } = await resolveNavMeshPath(config, bridge, locator);
      const mesh = readNavMeshBin(navMeshPath);
      return jsonResult(inspectNavMesh(mesh, navMeshPath));
    }
  );

  server.tool(
    "navmesh_generate",
    "[寻路网格-生成并保存] 为场景生成符合骑砍2原生 RNM1/NMG9 格式的 navmesh.bin：支持指定「能走区域 (walkableZones)」与「不能走区域 (unwalkableZones)」，自动采样实时地形/物理地面高度并过滤陡坡，保存前自动备份旧 navmesh.bin，可选自动重载编辑器并立即支持连通性查询。",
    {
      ...SceneLocatorShape,
      bounds: z
        .object({
          minX: z.number(),
          maxX: z.number(),
          minY: z.number(),
          maxY: z.number(),
        })
        .optional()
        .describe("生成范围；不传则自动读取 scene.xscene 中的 flora_bounding_rect / physics_world 范围"),
      cellSize: z.number().min(0.5).max(20).optional().default(4.0).describe("网格单元边长（米），默认 4.0m，越精细面数越多"),
      walkableZones: z
        .array(ZoneSchema)
        .optional()
        .describe("可选白名单：仅在这些区域内生成「能走」的寻路网格（不传则默认整个 bounds 内均可走）"),
      unwalkableZones: z
        .array(ZoneSchema)
        .optional()
        .describe("「不能走」的障碍区域列表（矩形/圆形/多边形），这些区域会被挖空不生成寻路面"),
      maxSlopeDegrees: z.number().min(5).max(89).optional().default(42).describe("超过该坡度（度）的地面自动标为不能走，默认 42°"),
      heightSource: z
        .enum(["auto", "live_scene", "flat"])
        .optional()
        .default("auto")
        .describe("高度来源：auto（编辑器在线时自动采样真实地形/建筑表面，离线时回退 flat）、live_scene 或 flat"),
      includeEntityCollisions: z.boolean().optional().default(true).describe("采样高度时是否包含建筑/地面实体碰撞面"),
      baseHeight: z.number().optional().default(0).describe("flat 模式下的固定高度 Z"),
      faceGroupId: z.number().int().optional().default(2).describe("寻路面的 FaceGroup ID，骑砍2标准可通行地面为 2"),
      reloadInEditor: z.boolean().optional().default(true).describe("保存 navmesh.bin 后，若编辑器在线且当前打开的正是该场景，自动重载生效"),
    },
    async ({
      scenePath,
      moduleId,
      sceneName,
      bounds,
      cellSize,
      walkableZones,
      unwalkableZones,
      maxSlopeDegrees,
      heightSource,
      includeEntityCollisions,
      baseHeight,
      faceGroupId,
      reloadInEditor,
    }) => {
      const loc = await resolveNavMeshPath(config, bridge, { scenePath, moduleId, sceneName });

      // Resolve bounds from scene.xscene if omitted
      let effectiveBounds = bounds;
      if (!effectiveBounds && fs.existsSync(loc.xscenePath)) {
        const info = getXSceneInfo(loc.xscenePath);
        if (info.floraBoundingRect) {
          const [minX, minY] = info.floraBoundingRect.min.split(",").map((s) => Number.parseFloat(s.trim()));
          const [maxX, maxY] = info.floraBoundingRect.max.split(",").map((s) => Number.parseFloat(s.trim()));
          if ([minX, minY, maxX, maxY].every(Number.isFinite) && maxX > minX && maxY > minY) {
            effectiveBounds = { minX, maxX, minY, maxY };
          }
        }
      }
      if (!effectiveBounds) {
        throw new Error("请提供 bounds ({minX, maxX, minY, maxY})，或确保 scene.xscene 含有效 flora_bounding_rect。");
      }

      const cols = Math.max(1, Math.ceil((effectiveBounds.maxX - effectiveBounds.minX) / cellSize));
      const rows = Math.max(1, Math.ceil((effectiveBounds.maxY - effectiveBounds.minY) / cellSize));
      const vCols = cols + 1;
      const vRows = rows + 1;
      if (vCols * vRows > 45000) {
        throw new Error(
          `网格顶点数 ${vCols * vRows} 超过单次上限 45,000（当前范围 ${(effectiveBounds.maxX - effectiveBounds.minX).toFixed(1)}m x ${(effectiveBounds.maxY - effectiveBounds.minY).toFixed(1)}m，cellSize=${cellSize}m）。请调大 cellSize 或缩小 bounds。`
        );
      }

      let heights: number[] | null = null;
      let slopes: number[] | null = null;
      let usedHeightSource = "flat";

      const health = await bridge.checkHealth();
      const canUseLive =
        health.connected &&
        health.health?.hasActiveScene &&
        (heightSource === "live_scene" || heightSource === "auto");

      if (canUseLive) {
        const grid = await bridge.post<{ heights: number[]; slopes: number[] }>("/scene/terrain/height_grid", {
          minX: effectiveBounds.minX,
          minY: effectiveBounds.minY,
          cellSize,
          cols: vCols,
          rows: vRows,
          includeEntities: includeEntityCollisions,
        });
        heights = grid.heights;
        slopes = grid.slopes;
        usedHeightSource = "live_scene";
      } else if (heightSource === "live_scene") {
        throw new Error("heightSource='live_scene' 需要 Bannerlord 编辑器在线并打开目标场景。");
      }

      const mesh = generateGridNavMesh({
        minX: effectiveBounds.minX,
        maxX: effectiveBounds.maxX,
        minY: effectiveBounds.minY,
        maxY: effectiveBounds.maxY,
        cellSize,
        faceGroupId,
        walkableZones: walkableZones as ZoneShape[] | undefined,
        unwalkableZones: unwalkableZones as ZoneShape[] | undefined,
        maxSlopeDegrees,
        heightAt: (c, r) => {
          if (heights && slopes) {
            const idx = r * vCols + c;
            return { z: heights[idx] ?? baseHeight, slopeDeg: slopes[idx] ?? 0 };
          }
          return { z: baseHeight, slopeDeg: 0 };
        },
      });

      const saved = writeNavMeshBin(config, loc.navMeshPath, mesh);
      const summary = inspectNavMesh(mesh, loc.navMeshPath);

      let reloaded = false;
      let reloadStatus: unknown;
      if (
        reloadInEditor &&
        health.connected &&
        health.health?.hasActiveScene &&
        loc.sceneName &&
        health.health.sceneName?.toLowerCase() === loc.sceneName.toLowerCase()
      ) {
        // The file is already saved, so a reload problem is reported, not thrown.
        try {
          const r = await bridge.post<{ status?: string }>("/scene/reload", { moduleId: loc.moduleId });
          reloaded = r.status === "opened";
          reloadStatus = r;
        } catch (err) {
          reloadStatus = { status: "failed", error: err instanceof Error ? err.message : String(err) };
        }
      }

      return jsonResult({
        generated: true,
        usedHeightSource,
        reloadedInEditor: reloaded,
        reloadStatus,
        saved,
        summary,
      });
    }
  );

  server.tool(
    "navmesh_mark_area",
    "[寻路网格-标能走/不能走] 在现有 navmesh.bin 上给指定区域（矩形/圆形/多边形）标「不能走」（挖空删除面或改独立 FaceGroup）或标「能走」（补全并与周围缝合），自动备份并保存 navmesh.bin，可选同步重载编辑器。",
    {
      ...SceneLocatorShape,
      walkable: z.boolean().describe("true = 标为「能走」（补全并缝合寻路网格）；false = 标为「不能走」（挖空或隔离）"),
      zones: z.array(ZoneSchema).min(1).describe("要标记的区域列表（rect / circle / polygon）"),
      unwalkableMode: z
        .enum(["cutout", "set_group"])
        .optional()
        .default("cutout")
        .describe("标「不能走」时的策略：cutout=彻底挖空（推荐，保存后完全不可走）；set_group=保留面但分配到独立 FaceGroup"),
      targetFaceGroupId: z.number().int().optional().describe("可走默认 2，set_group 禁走默认 100"),
      cellSize: z.number().min(0.5).max(10).optional().default(2.0).describe("walkable=true 补全网格时的单元大小（米）"),
      baseHeight: z.number().optional().default(0).describe("无相邻面参考时的默认高度"),
      reloadInEditor: z.boolean().optional().default(true).describe("保存后若编辑器正打开该场景，自动重载刷新"),
    },
    async ({
      scenePath,
      moduleId,
      sceneName,
      walkable,
      zones,
      unwalkableMode,
      targetFaceGroupId,
      cellSize,
      baseHeight,
      reloadInEditor,
    }) => {
      const loc = await resolveNavMeshPath(config, bridge, { scenePath, moduleId, sceneName });
      const existing = readNavMeshBin(loc.navMeshPath);

      const edited = markNavMeshAreas(existing, {
        walkable,
        zones: zones as ZoneShape[],
        unwalkableMode,
        targetFaceGroupId,
        cellSize,
        baseHeight,
      });

      const saved = writeNavMeshBin(config, loc.navMeshPath, edited.mesh);
      const summary = inspectNavMesh(edited.mesh, loc.navMeshPath);

      let reloaded = false;
      let reloadStatus: unknown;
      const health = await bridge.checkHealth();
      if (
        reloadInEditor &&
        health.connected &&
        health.health?.hasActiveScene &&
        loc.sceneName &&
        health.health.sceneName?.toLowerCase() === loc.sceneName.toLowerCase()
      ) {
        // The file is already saved, so a reload problem is reported, not thrown.
        try {
          const r = await bridge.post<{ status?: string }>("/scene/reload", { moduleId: loc.moduleId });
          reloaded = r.status === "opened";
          reloadStatus = r;
        } catch (err) {
          reloadStatus = { status: "failed", error: err instanceof Error ? err.message : String(err) };
        }
      }

      return jsonResult({
        walkable,
        removedFaces: edited.removedFaces,
        addedFaces: edited.addedFaces,
        modifiedFaces: edited.modifiedFaces,
        reloadedInEditor: reloaded,
        reloadStatus,
        saved,
        summary,
      });
    }
  );

  server.tool(
    "live_navmesh_set_walkable",
    "[实时编辑器-寻路即时开关] 不重启不重载，直接通过引擎 API (SetAbilityOfFaceWithIndex / SetAbilityOfFacesWithId) 实时切换当前场景指定区域或 FaceGroup 的能走/不能走状态（适合快速测试路径阻断）。",
    {
      walkable: z.boolean().describe("true=允许通行，false=禁止通行"),
      faceGroupId: z.number().int().optional().describe("按 FaceGroup ID 批量开关"),
      faceIndices: z.array(z.number().int()).optional().describe("按面索引列表开关"),
      zones: z.array(ZoneSchema).optional().describe("按地面区域（矩形/圆形/多边形）筛选面开关"),
    },
    async (args) => jsonResult(await bridge.post("/scene/navmesh/set_walkable", args))
  );

  server.tool(
    "navmesh_check_path",
    "[寻路网格-查两点通不通] 检查两点之间（或批量多组起终点）在寻路网格上是否连通，并返回路径长度、路径点、起终点所在孤岛及不通原因。支持实时调用 Bannerlord 原生寻路引擎，也支持直接离线检测已保存的 navmesh.bin。",
    {
      ...SceneLocatorShape,
      source: z
        .enum(["auto", "live", "file"])
        .optional()
        .default("auto")
        .describe("检测来源：auto（若未指定文件且编辑器在线则用引擎实时检测，否则读已保存的 navmesh.bin）、live 或 file"),
      from: Point2DSchema.optional().describe("单次查询起点 {x, y, z?}"),
      to: Point2DSchema.optional().describe("单次查询终点 {x, y, z?}"),
      pairs: z
        .array(
          z.object({
            name: z.string().optional(),
            from: Point2DSchema,
            to: Point2DSchema,
          })
        )
        .optional()
        .describe("批量检查多对路线，例如 [{name:'东门到集市', from:{x:100,y:200}, to:{x:250,y:310}}]"),
      agentRadius: z.number().min(0.1).max(3.0).optional().default(0.4).describe("角色碰撞半径（米），默认 0.4"),
      excludedFaceGroups: z.array(z.number().int()).optional().describe("file 模式下视为不可通行的 FaceGroup ID 列表"),
    },
    async ({ scenePath, moduleId, sceneName, source, from, to, pairs, agentRadius, excludedFaceGroups }) => {
      const explicitFile = Boolean(scenePath || (moduleId && sceneName));
      const health = source !== "file" ? await bridge.checkHealth() : { connected: false, health: undefined };
      const useLive =
        source === "live" ||
        (source === "auto" && !explicitFile && health.connected && Boolean(health.health?.hasActiveScene));

      if (useLive) {
        return jsonResult(
          await bridge.post("/scene/navmesh/check_path", {
            from,
            to,
            pairs,
            agentRadius,
          })
        );
      }

      const loc = await resolveNavMeshPath(config, bridge, { scenePath, moduleId, sceneName });
      const mesh = readNavMeshBin(loc.navMeshPath);

      if (pairs && pairs.length > 0) {
        const results = pairs.map((p) =>
          checkNavMeshPathOffline(mesh, p.from, p.to, {
            label: p.name,
            excludedFaceGroups,
          })
        );
        return jsonResult({
          navMeshPath: loc.navMeshPath,
          totalPairs: results.length,
          reachableCount: results.filter((r) => r.reachable).length,
          unreachableCount: results.filter((r) => !r.reachable).length,
          results,
        });
      }

      if (!from || !to) {
        throw new Error("请提供 from 与 to，或提供 pairs 列表。");
      }

      return jsonResult(
        checkNavMeshPathOffline(mesh, from, to, {
          excludedFaceGroups,
        })
      );
    }
  );

  // =========================================================================
  // 4. Camera Jump & Background Offscreen Screenshot
  // =========================================================================

  server.tool(
    "live_camera_screenshot",
    "[后台镜头截图] 让镜头跳到指定坐标/朝向（或指定实体）并截成 PNG。默认使用 mode='offscreen' 离屏 GPU 渲染，完全在后台检查，不抢焦点、不占你的屏幕、不扰动你当前的编辑器视角！也可传 mode='topdown' 拍全局俯视图，或 mode='viewport' 移动主视口截屏。",
    {
      mode: z
        .enum(["offscreen", "viewport", "topdown"])
        .optional()
        .default("offscreen")
        .describe("offscreen=后台离屏渲染（默认，不占屏幕）；topdown=俯视全景图；viewport=移动编辑器主镜头并截屏"),
      position: z
        .object({ x: z.number(), y: z.number(), z: z.number().optional() })
        .optional()
        .describe("相机位置 {x, y, z?}（不传 z 会自动取地面高度）"),
      lookAt: z
        .object({ x: z.number(), y: z.number(), z: z.number().optional() })
        .optional()
        .describe("相机看向的目标点 {x, y, z?}"),
      targetEntityName: z.string().optional().describe("快捷聚焦到指定实体名称并拍照"),
      distance: z.number().optional().default(18).describe("配合 targetEntityName 且未指定 position 时的拍摄距离"),
      heightOffset: z.number().optional().default(10).describe("配合 targetEntityName 时的相机抬高高度"),
      elevationDegrees: z.number().optional().describe("俯仰角（度），例如 -30 表示向下俯视 30°"),
      bearingDegrees: z.number().optional().describe("方位角（度）"),
      fov: z.number().min(15).max(130).optional().default(65).describe("垂直视场角（度），默认 65"),
      width: z.number().int().min(128).max(3840).optional().default(1280),
      height: z.number().int().min(128).max(2160).optional().default(720),
      outputPath: z.string().optional().describe("自定义 PNG 保存路径（留空则自动保存到临时目录）"),
      returnImage: z.boolean().optional().default(true).describe("是否把截图以 MCP 图像直接返回给 Claude 查看，默认 true"),
    },
    async ({ returnImage, ...args }) => {
      const res = await bridge.post<{
        ok: boolean;
        mode: string;
        filePath: string;
        width: number;
        height: number;
        fileSizeBytes: number;
        cameraPosition?: { x: number; y: number; z: number };
        lookAt?: { x: number; y: number; z: number };
        error?: string;
      }>("/scene/camera/screenshot", args);

      const content: Array<
        { type: "text"; text: string } | { type: "image"; data: string; mimeType: string }
      > = [{ type: "text", text: JSON.stringify(res, null, 2) }];

      if (returnImage && res.filePath && fs.existsSync(res.filePath)) {
        const imgBytes = fs.readFileSync(res.filePath);
        if (imgBytes.length > 0 && imgBytes.length < 15 * 1024 * 1024) {
          content.push({
            type: "image",
            data: imgBytes.toString("base64"),
            mimeType: "image/png",
          });
        }
      }

      return { content };
    }
  );

  // =========================================================================
  // 5. Read Editor Errors, Warnings, Scene Diagnostics & Engine Console
  // =========================================================================

  server.tool(
    "editor_get_errors",
    "[读编辑器报错] 读取 Bannerlord 编辑器实时拦截的 C# 错误/警告/断言 + 原生引擎日志 (rgl_log_*.txt 与 rgl_log_errors_*.txt)，自动过滤无害的 libpng/Qt 噪音，直击真正的报错。即使编辑器已崩溃退出也可离线读取最近一次日志！",
    {
      severity: z.enum(["all", "error", "warning"]).optional().default("all").describe("过滤级别：all / error / warning"),
      keyword: z.string().optional().describe("按关键字过滤报错内容（如 navmesh、fbx、material、xml）"),
      excludeNoise: z.boolean().optional().default(true).describe("是否自动过滤 libpng iCCP / QLayout 无害刷屏，默认 true"),
      limit: z.number().int().min(1).max(300).optional().default(80),
      clearLiveBuffer: z.boolean().optional().default(false).describe("读取后是否清空桥接内存中的已读报错缓存"),
    },
    async ({ severity, keyword, excludeNoise, limit, clearLiveBuffer }) => {
      const health = await bridge.checkHealth();
      let liveData: {
        processId: number;
        uniqueWarningCount: number;
        uniqueAssertCount: number;
        latestSeq: number;
        managedEntries: unknown[];
        rglLogPath: string;
        rglErrorsLogPath: string;
      } | null = null;

      if (health.connected) {
        liveData = await bridge.post("/editor/errors", {
          severity,
          keyword,
          limit,
          clearBuffer: clearLiveBuffer,
        });
      }

      const logFiles = resolveLogFiles(liveData?.processId);
      const rglMain = readRglLogEntries(liveData?.rglLogPath || logFiles.rglLogPath, {
        severity,
        keyword,
        excludeNoise,
        limit,
      });
      const rglErrors = readRglLogEntries(liveData?.rglErrorsLogPath || logFiles.rglErrorsPath, {
        severity: "all",
        keyword,
        excludeNoise: false,
        limit: Math.min(limit, 100),
      });

      return jsonResult({
        bridgeConnected: health.connected,
        processId: liveData?.processId ?? null,
        uniqueWarningCount: liveData?.uniqueWarningCount ?? null,
        uniqueAssertCount: liveData?.uniqueAssertCount ?? null,
        managedErrorCount: liveData?.managedEntries?.length ?? 0,
        managedEntries: liveData?.managedEntries ?? [],
        rglLogFile: rglMain.filePath,
        rglLogEntries: rglMain.entries,
        rglCrashErrorsFile: rglErrors.filePath,
        rglCrashErrors: rglErrors.entries,
      });
    }
  );

  server.tool(
    "live_check_scene_problems",
    "[读编辑器报错-场景体检] 主动触发 Bannerlord 引擎内置的 scene.CheckResources 与 Utilities.CheckSceneForProblems，捕获当前场景缺失的 Mesh/材质/Prefab/出生点/边界/寻路问题。",
    {
      checkInvisibleEntities: z.boolean().optional().default(true),
    },
    async ({ checkInvisibleEntities }) => {
      const health = await bridge.checkHealth();
      const pid = (health.health as unknown as { processId?: number })?.processId;
      const logFiles = resolveLogFiles(pid);
      const beforeSize = logFiles.rglLogPath && fs.existsSync(logFiles.rglLogPath) ? fs.statSync(logFiles.rglLogPath).size : 0;

      const checkRes = await bridge.post("/scene/check_problems", { checkInvisibleEntities });
      const newLogEntries = readRglLogEntries(logFiles.rglLogPath, {
        afterByteOffset: beforeSize,
        excludeNoise: true,
        severity: "all",
        limit: 100,
      });

      return jsonResult({
        checkResult: checkRes,
        newRglLogProblems: newLogEntries.entries,
      });
    }
  );

  server.tool(
    "live_console_command",
    "[实时编辑器-引擎控制台] 执行 Bannerlord 引擎控制台命令 (Utilities.ExecuteCommandLineCommand)，或传 listPrefix 搜索当前版本支持的引擎命令。",
    {
      command: z.string().optional().describe("要执行的完整控制台命令"),
      listPrefix: z.string().optional().describe("搜索以该前缀开头的可用控制台命令（传空字符串 '' 枚举前 200 条）"),
    },
    async (args) => jsonResult(await bridge.post("/editor/console", args))
  );

  server.tool(
    "live_preview_animation",
    "[实时编辑器-纯MCP后台动画预览] 绝不动鼠标/屏幕、绝不修改当前场景。在隔离的临时离屏场景中加载指定骨架与 Animation Clip，多帧采样关键骨骼位移并可选离屏 GPU 渲染关键帧 PNG 回传；也可传 openModelViewer=true 直接用引擎内部 Qt 动作打开 Model Viewer。",
    {
      clipName: z.string().optional().describe("要预览的 Animation Clip 名称（如 hx_cao_catchsleeve、hx_stone_checkstep）"),
      skeletonName: z.string().optional().default("human_skeleton").describe("骨架名，默认 human_skeleton"),
      progressList: z.array(z.number().min(0).max(1)).optional().describe("采样进度点 [0..1]，默认 [0, 0.25, 0.5, 0.75, 1]"),
      render: z.boolean().optional().default(true).describe("是否离屏 GPU 渲染关键帧 PNG，默认 true"),
      returnImages: z.boolean().optional().default(true).describe("是否在工具结果中直接回传 PNG 图片，默认 true"),
      meshNames: z.array(z.string()).optional().describe("可选挂到骨架上的 MetaMesh 列表（默认尝试 Native 基础人形网格）"),
      outputDir: z.string().optional().describe("可选输出目录"),
      width: z.number().int().min(128).max(1920).optional().default(640),
      height: z.number().int().min(128).max(1080).optional().default(640),
      cameraDistance: z.number().min(0.8).max(12).optional().default(2.6),
      cameraYawDeg: z.number().optional().default(25),
      cameraHeight: z.number().optional().default(1.25),
      openModelViewer: z.boolean().optional().default(false).describe("若为 true，直接通过内部 Qt 动作打开 Model Viewer（不碰鼠标）"),
    },
    async ({ openModelViewer, returnImages, ...args }) => {
      if (openModelViewer) {
        return jsonResult(await bridge.post("/assets/browser", { action: "model_viewer" }));
      }
      if (!args.clipName) {
        throw new Error("请提供 clipName，或设置 openModelViewer=true。");
      }
      const res = await bridge.post<{
        clipName: string;
        loadedAnimation: string;
        animationIndex: number;
        skeletonName: string;
        boneCount: number;
        attachedMeshes: string[];
        maxBoneDisplacementM: number;
        samples: Array<{
          progress: number;
          bones: Record<string, number[]>;
          imagePath?: string;
          imageBytes?: number;
          renderError?: string;
        }>;
      }>("/assets/animation_preview", args);

      const content: Array<
        { type: "text"; text: string } | { type: "image"; data: string; mimeType: string }
      > = [{ type: "text", text: JSON.stringify(res, null, 2) }];

      if (returnImages && Array.isArray(res.samples)) {
        for (const s of res.samples) {
          if (s.imagePath && fs.existsSync(s.imagePath)) {
            const imgBytes = fs.readFileSync(s.imagePath);
            if (imgBytes.length > 0 && imgBytes.length < 10 * 1024 * 1024) {
              content.push({
                type: "image",
                data: imgBytes.toString("base64"),
                mimeType: "image/png",
              });
            }
          }
        }
      }

      return { content };
    }
  );
}
