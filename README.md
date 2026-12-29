# 骑砍2编辑器 MCP（Bannerlord Editor MCP v1.1.0）

专为《骑马与砍杀2：霸主》（Mount & Blade II: Bannerlord v1.5.7）官方 **Modding Kit 场景编辑器** 与 **Mod / `scene.xscene` / `navmesh.bin`** 设计的 **双模式 MCP Server（共 38 个工具）**，开箱即接入 **Claude Code** 与 **Claude Desktop**。

A **dual-mode MCP server (38 tools)** for the official **Modding Kit scene editor** of Mount & Blade II: Bannerlord v1.5.7, and for **mod files, `scene.xscene` and `navmesh.bin`**. It connects to **Claude Code** and **Claude Desktop**.

## 核心架构 / Architecture

```text
Claude Code / Claude Desktop
          │  (MCP stdio JSON-RPC)
          ▼
  bannerlord-editor-mcp (Node.js / TypeScript)
   ├── 实时联调 (live_*) ──HTTP 127.0.0.1:18480──▶ BannerlordEditorBridge.dll (C# SubModule)
   │                                                 ├── MainThreadDispatcher (OnApplicationTick)
   │                                                 ├── OffscreenCaptureManager (后台离屏 GPU 渲染 PNG，不占屏幕)
   │                                                 ├── CapturingDebugManager (实时拦截编辑器 Error/Warning/Assert)
   │                                                 └── TaleWorlds.MountAndBlade.MBEditor / Scene / GameEntity / Utilities
   └── 离线引擎 (xscene_* / navmesh_* / asset_* / editor_get_errors)
        ├── 原生 RNM1 + LZ4 + NMG9 navmesh.bin 读写 / 生成 / 挖空与补面 / A* 连通检测引擎
        ├── 无损 DOM 级 scene.xscene 读写与原子批量编辑（写入前自动备份）
        └── 原生 rgl_log_<PID>.txt 去噪解析 + FBX AssetSources 导入与 .tpac 校验
```

```text
Claude Code / Claude Desktop
          │  (MCP stdio JSON-RPC)
          ▼
  bannerlord-editor-mcp (Node.js / TypeScript)
   ├── Live mode (live_*) ──HTTP 127.0.0.1:18480──▶ BannerlordEditorBridge.dll (C# SubModule)
   │                                                 ├── MainThreadDispatcher (OnApplicationTick)
   │                                                 ├── OffscreenCaptureManager (offscreen GPU render to PNG)
   │                                                 ├── CapturingDebugManager (captures editor errors/warnings/asserts)
   │                                                 └── TaleWorlds.MountAndBlade.MBEditor / Scene / GameEntity / Utilities
   └── Offline engine (xscene_* / navmesh_* / asset_* / editor_get_errors)
        ├── Native RNM1 + LZ4 + NMG9 navmesh.bin: read, write, generate, cut, fill, A* path checks
        ├── Lossless DOM-level scene.xscene editing with atomic batches (automatic backup before writing)
        └── rgl_log_<PID>.txt parsing with noise filtering + FBX AssetSources import and .tpac checks
```

---

## 重点高频能力一览 / Key features

### 1. 寻路网格生成、标「能走/不能走」、保存与连通检测（离线 + 实时双支持） / Navmesh generation, walkable marking, saving and path checks (offline + live)
| 工具名 / Tool | 能力说明 / Description |
|---|---|
| `navmesh_generate` | 生成符合骑砍2原生 `RNM1/NMG9` 二进制格式的 `navmesh.bin`；支持白名单 `walkableZones`、黑名单 `unwalkableZones`（矩形/圆形/多边形）、陡坡过滤 `maxSlopeDegrees`；编辑器在线时自动批量采样真实地形与建筑碰撞高度；保存前自动备份，并可选自动重载编辑器<br>Generates a `navmesh.bin` in Bannerlord's native `RNM1/NMG9` binary format. Supports `walkableZones` (allow list), `unwalkableZones` (block list; rectangle, circle or polygon) and slope filtering with `maxSlopeDegrees`. When the editor is online it samples real terrain and building collision heights in batches. Backs up before saving and can reload the editor automatically. |
| `navmesh_mark_area` | 在现有 `navmesh.bin` 上对任意区域标 **「不能走」**（`walkable: false`，支持 `cutout` 挖空或 `set_group` 隔离）或标 **「能走」**（`walkable: true`，自动补面并与周边网格顶点缝合连通），保存后即可查连通<br>Marks any area of an existing `navmesh.bin` as **not walkable** (`walkable: false`, by `cutout` or by isolating it with `set_group`) or **walkable** (`walkable: true`, which fills in faces and stitches them to the surrounding vertices). Connectivity can be checked as soon as it is saved. |
| `navmesh_check_path` | 检查两点之间（或批量多组起终点 `pairs`）通不通，返回路径长度、路径点、孤岛 ID 及不通原因；既支持直接检测已保存的 `navmesh.bin`，也支持调用运行中编辑器的原生 `DoesPathExistBetweenPositions` / `GetPathBetweenAIFaces`<br>Checks whether two points, or a batch of `pairs`, are connected. Returns path length, waypoints, island IDs and the reason when there is no path. Works on a saved `navmesh.bin` or through the running editor's native `DoesPathExistBetweenPositions` / `GetPathBetweenAIFaces`. |
| `live_navmesh_set_walkable` | 无需重载，直接调用 `SetAbilityOfFaceWithIndex` / `SetAbilityOfFacesWithId` 实时开关区域通行状态<br>Turns an area's walkability on or off live through `SetAbilityOfFaceWithIndex` / `SetAbilityOfFacesWithId`, with no reload. |
| `navmesh_inspect` | 检查 `navmesh.bin` 或实时场景的顶点/边/面数、包围盒、FaceGroup 与孤岛分布<br>Reports vertex, edge and face counts, bounding box, FaceGroups and islands for a `navmesh.bin` or the live scene. |

### 2. 打开、保存、重载场景（无需点文件窗口） / Open, save and reload scenes (no file dialogs)
| 工具名 / Tool | 能力说明 / Description |
|---|---|
| `live_open_scene` | 触发编辑器自己的“打开场景”菜单并填好路径（不能用 `Scene.Read` 或 `MBTestRun.OpenScene`，会让编辑器闪退）<br>Triggers the editor's own "open scene" menu and fills in the path (`Scene.Read` and `MBTestRun.OpenScene` cannot be used: they crash the editor). |
| `live_reload_scene` | 重新从磁盘加载当前场景（离线修改 `scene.xscene` 或更新 `navmesh.bin` 后一键刷新）<br>Reloads the current scene from disk, for example after editing `scene.xscene` offline or updating `navmesh.bin`. |
| live_save_prt_local | 单独触发 GI 的 Save To Local。先传 moduleId、sceneName 和 dryRun=true 核对当前场景与按钮，再传 dryRun=false 执行。优先检查 %ProgramData%\Mount and Blade II Bannerlord\PrtEditData\{场景目录名}\prt_edit_data.bin。同名场景可能共享文件。仅在确认写入后报告成功，不调用场景保存。超时或 PRT_UNVERIFIED 时先检查磁盘，不要直接重试。 |
| `live_save_scene` | 触发编辑器保存当前场景并轮询验证磁盘 `scene.xscene` 时间戳是否更新<br>Tells the editor to save the current scene, then polls the timestamp of `scene.xscene` on disk to confirm it was updated. |
| `editor_dialogs` | 列出编辑器弹窗，或点掉已知无害的弹窗（RGL WARNING 等点确定，Safe Mode 点否），其他弹窗只列不点；不依赖桥接<br>Lists the editor's dialogs, or answers the known harmless ones (OK on RGL WARNING and similar, No on Safe Mode). Other dialogs are only listed. Works without the bridge. |

打开和重载场景时，`unsavedChanges` 决定“是否保存”弹窗怎么答：`ask` 等用户选，`save` 点 Yes，`discard` 点 No。<br>When opening or reloading a scene, `unsavedChanges` answers the save prompt: `ask` waits for the user, `save` presses Yes, `discard` presses No.

### 3. 导入和重导模型（FBX） / Import and reimport models (FBX)
| 工具名 / Tool | 能力说明 / Description |
|---|---|
| `asset_import_fbx` | 传入本地 `.fbx` 路径和目标模块名，自动放入/更新到 `Modules/<moduleId>/AssetSources/`，触发 `Utilities.CheckResourceModifications()` 重导资源，校验 `.tpac` 更新、引擎 `MetaMesh/Mesh` 加载状态以及最新日志报错，并明确告知成功或失败原因。<br>*提示：对于已生成过 `.tpac` 的模型可全自动一键重导；全新从未导过的 FBX 会先自动就位并提示在 Resource Browser 完成首次导入设定。*<br>Takes a local `.fbx` path and a target module, places or updates the file in `Modules/<moduleId>/AssetSources/`, and triggers `Utilities.CheckResourceModifications()`. It then checks the `.tpac` update, the engine's `MetaMesh/Mesh` load state and the latest log errors, and reports success or the reason for failure.<br>*Note: models that already have a `.tpac` reimport fully automatically. A brand-new FBX is put in place first, and you are prompted to finish its first import in the Resource Browser.* |

### 4. 镜头跳到指定位置并后台截图（不占屏幕） / Camera screenshots in the background
| 工具名 / Tool | 能力说明 / Description |
|---|---|
| `live_camera_screenshot` | 默认 `mode="offscreen"`：在引擎内部创建独立离屏 `SceneView` + `Camera` + `RenderTarget` 直接渲染为 PNG 并以图像形式回传给 Claude 检查，**不抢窗口焦点、不占你的屏幕、不移动你的编辑器主相机**！另支持 `mode="topdown"`（俯视全景）与 `mode="viewport"`（主视口截屏）<br>Default `mode="offscreen"`: renders to PNG through a separate offscreen `SceneView` + `Camera` + `RenderTarget` inside the engine and returns the image to Claude. **It does not take window focus, use your screen or move your editor camera.** Also supports `mode="topdown"` (overhead view) and `mode="viewport"` (main viewport capture). |

### 5. 读编辑器报错与场景体检 / Editor errors and scene health check
| 工具名 / Tool | 能力说明 / Description |
|---|---|
| `editor_get_errors` | 同时聚合实时拦截的 C# 报错/警告/断言与 `C:\ProgramData\Mount and Blade II Bannerlord\logs\rgl_log_<PID>.txt` / `rgl_log_errors_<PID>.txt`，默认自动过滤 `libpng iCCP` / `QLayout` 无害刷屏；即使编辑器已退出也能读最近一次日志<br>Combines C# errors, warnings and asserts captured live with `rgl_log_<PID>.txt` / `rgl_log_errors_<PID>.txt` from the log folder above. Harmless `libpng iCCP` / `QLayout` spam is filtered by default. The most recent log can still be read after the editor has closed. |
| `live_check_scene_problems` | 主动触发 `scene.CheckResources` + `Utilities.CheckSceneForProblems` 并抓取新产生的缺失资源/场景问题<br>Runs `scene.CheckResources` + `Utilities.CheckSceneForProblems` and collects newly reported missing resources and scene problems. |
| `live_console_command` | 执行或检索 Bannerlord 原生控制台命令<br>Runs or searches Bannerlord's native console commands. |

### 6. 场景与实体编辑 + Mod 文件管理（实时 `live_*` & 离线 `xscene_*`） / Scene and entity editing, mod files (live `live_*` and offline `xscene_*`)
- **实时实体编辑**：`live_get_scene_info`、`live_list_entities`、`live_get_entity`、`live_create_entity`、`live_update_entity`、`live_delete_entity`、`live_edit_entity_tags`、`live_manage_entity_script`、`live_select_and_focus`、`live_get_terrain_height`、`live_set_environment`、`live_query_prefabs`
- **离线场景与 Mod 工具**：`editor_status`、`list_modules`、`list_scenes`、`search_prefabs`、`xscene_get_info`、`xscene_list_entities`、`xscene_get_entity`、`xscene_create_entity`、`xscene_update_entity`、`xscene_delete_entity`、`xscene_batch_edit`、`mod_read_xml`、`mod_write_xml`

- **Live entity editing**: the `live_*` tools in the first list above. They read scene info; list, read, create, update and delete entities; edit tags and scripts; select and focus; query terrain height and prefabs; and set the environment.
- **Offline scene and mod tools**: the tools in the second list above. They report editor status; list modules and scenes; search prefabs; read and edit `scene.xscene` entities one by one or in batches; and read and write mod XML.

---

## 快速上手 / Quick start

环境要求：Windows、Node.js 18+；实时联调还需要 Bannerlord Modding Kit 和 C# 编译器（Visual Studio 或 Build Tools）。

Requirements: Windows and Node.js 18+. Live mode also needs the Bannerlord Modding Kit and a C# compiler (Visual Studio or Build Tools).

先构建 MCP Server：

Build the MCP server first:

```powershell
cd .\mcp-server
npm.cmd install
npm.cmd run build
```

1. **Claude Code**：把 `configs/claude-code-mcp.example.json` 里的路径改成你自己的，合并到 `%USERPROFILE%\.claude.json` 的 `mcpServers`，然后新开 Claude Code 会话。
2. **Claude Desktop**：把 `configs/claude-desktop-config.example.json` 里的路径改成你自己的，合并到 `%APPDATA%\Claude\claude_desktop_config.json` 后重启。
3. **启用编辑器实时联调**：
   - 运行 `bridge\build.ps1`，编译桥接模块并部署到游戏的 `Modules\BannerlordEditorBridge\`。脚本会自动查找游戏目录，也可以用 `-BannerlordDir` 或环境变量 `BANNERLORD_DIR` 指定。
   - 在 Steam 启动 **Mount & Blade II: Bannerlord - Modding Kit** 时勾选 **Bannerlord Editor MCP Bridge**（位于 `Native` 之后），打开任意场景即可连通（日志位于 `%TEMP%\BannerlordEditorBridge.log`）。
   - 即使不打开编辑器，离线寻路网格（`navmesh_*`）、离线场景（`xscene_*`）、Prefab 搜索与历史日志读取均可直接使用。

English:

1. **Claude Code**: edit the paths in `configs/claude-code-mcp.example.json`, merge it into `mcpServers` in `%USERPROFILE%\.claude.json`, then start a new Claude Code session.
2. **Claude Desktop**: edit the paths in `configs/claude-desktop-config.example.json`, merge it into `%APPDATA%\Claude\claude_desktop_config.json`, then restart the app.
3. **Enable live mode**:
   - Run `bridge\build.ps1` to compile the bridge module and deploy it to the game's `Modules\BannerlordEditorBridge\`. The script looks for the game folder automatically; you can also set it with `-BannerlordDir` or the `BANNERLORD_DIR` environment variable.
   - Launch **Mount & Blade II: Bannerlord - Modding Kit** from Steam with **Bannerlord Editor MCP Bridge** ticked (after `Native`), then open any scene to connect. The log is at `%TEMP%\BannerlordEditorBridge.log`.
   - Without the editor, offline navmesh tools (`navmesh_*`), offline scene tools (`xscene_*`), prefab search and past logs still work.

## 重新构建与测试 / Rebuild and test

```powershell
# 重新编译并部署 C# 桥接模块 / Rebuild and deploy the C# bridge module
powershell -ExecutionPolicy Bypass -File .\bridge\build.ps1

# 编译并运行 10 项端到端自动化验证 / Build, then run the 10 end-to-end checks
cd .\mcp-server
npm.cmd run build
npm.cmd test
```
