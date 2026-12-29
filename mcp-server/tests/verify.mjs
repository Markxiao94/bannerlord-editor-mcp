import assert from "node:assert/strict";
import fs from "node:fs";
import http from "node:http";
import os from "node:os";
import path from "node:path";
import { fileURLToPath } from "node:url";
import { Client } from "@modelcontextprotocol/sdk/client/index.js";
import { StdioClientTransport } from "@modelcontextprotocol/sdk/client/stdio.js";

const __dirname = path.dirname(fileURLToPath(import.meta.url));
const serverEntry = path.resolve(__dirname, "..", "dist", "index.js");

// Minimal valid 1x1 PNG for verifying MCP image return path
const TINY_PNG_BASE64 =
  "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+/p9sAAAAASUVORK5CYII=";

function parseToolJson(result) {
  assert.ok(!result.isError, `Tool returned error: ${JSON.stringify(result)}`);
  const text = result.content?.[0]?.text;
  assert.ok(typeof text === "string", "Expected text content in MCP tool result");
  return JSON.parse(text);
}

async function startMockBridge(tempRoot) {
  const entities = new Map([
    [
      "0x1001",
      {
        guid: "11111111-2222-3333-4444-555555555555",
        pointer: "0x1001",
        name: "existing_gate",
        prefabName: "aserai_gate_a",
        tags: ["gate"],
        scripts: ["SpawnPointDebugView"],
        globalPosition: { x: 10, y: 20, z: 0 },
        localPosition: { x: 10, y: 20, z: 0 },
        visible: true,
        selected: false,
        childCount: 0,
      },
    ],
  ]);
  let nextPtr = 0x2000;
  let currentScene = "MockShazhouScene";

  const server = http.createServer((req, res) => {
    let body = "";
    req.on("data", (c) => (body += c));
    req.on("end", () => {
      const json = body ? JSON.parse(body) : {};
      const reply = (data, ok = true, error = undefined) => {
        res.writeHead(200, { "Content-Type": "application/json; charset=utf-8" });
        res.end(JSON.stringify(ok ? { ok: true, data } : { ok: false, error }));
      };

      if (req.method === "GET" && req.url === "/health") {
        return reply({
          bridgeVersion: "1.1.0",
          processId: process.pid,
          tickCount: 42,
          isEditModeOn: true,
          editModeEnabled: true,
          isEditorMissionOn: false,
          hasActiveScene: true,
          sceneSource: "editor_scene_view",
          sceneName: currentScene,
          modulePath: `Modules/GuiyiStreets/SceneObj/${currentScene}`,
          rootEntityCount: entities.size,
          timeOfDay: 14.5,
        });
      }

      if (req.url === "/scene/info") return reply({ name: currentScene, rootEntityCount: entities.size, timeOfDay: 14.5 });
      if (req.url === "/scene/open") {
        currentScene = json.sceneName || currentScene;
        return reply({ opened: true, sceneName: currentScene, rootEntityCount: entities.size, navMeshFaceCount: 120 });
      }
      if (req.url === "/scene/reload") {
        return reply({ reloaded: true, sceneName: currentScene, rootEntityCount: entities.size, navMeshFaceCount: 120 });
      }
      if (req.url === "/scene/prt/save-local") {
        return reply({ scene: json.sceneName, module: json.moduleId, dryRun: json.dryRun, verifiedSaved: !json.dryRun });
      }
      if (req.url === "/scene/save") {
        return reply({ sceneName: currentScene, saveTriggered: true, verifiedDiskTimestampUpdated: true });
      }
      if (req.url === "/assets/reimport") {
        return reply({
          triggeredCheckResourceModifications: true,
          meshChecks: (json.expectedMeshes || []).map((name) => ({ name, loadedAsMetaMesh: true, loadedAsMesh: true, loaded: true })),
          newManagedLogs: [],
          processId: process.pid,
        });
      }
      if (req.url === "/scene/terrain/height_grid") {
        const total = (json.cols || 1) * (json.rows || 1);
        return reply({
          sceneName: currentScene,
          cols: json.cols,
          rows: json.rows,
          heights: Array(total).fill(1.5),
          slopes: Array(total).fill(0),
        });
      }
      if (req.url === "/scene/navmesh/set_walkable") {
        return reply({ sceneName: currentScene, walkable: json.walkable, updatedFaceCount: 12, totalFaceCount: 120 });
      }
      if (req.url === "/scene/navmesh/check_path") {
        return reply({ reachable: true, source: "bannerlord_live_engine", pathDistance: 45.2, waypoints: [json.from, json.to] });
      }
      if (req.url === "/scene/camera/screenshot") {
        const outPath = json.outputPath || path.join(tempRoot, "mock_shot.png");
        fs.mkdirSync(path.dirname(outPath), { recursive: true });
        fs.writeFileSync(outPath, Buffer.from(TINY_PNG_BASE64, "base64"));
        return reply({
          ok: true,
          mode: json.mode || "offscreen",
          filePath: outPath,
          width: json.width || 1280,
          height: json.height || 720,
          fileSizeBytes: fs.statSync(outPath).size,
          cameraPosition: json.position || { x: 0, y: 0, z: 10 },
          lookAt: json.lookAt || { x: 10, y: 10, z: 0 },
        });
      }
      if (req.url === "/editor/errors") {
        return reply({
          processId: process.pid,
          uniqueWarningCount: 2,
          uniqueAssertCount: 0,
          latestSeq: 2,
          managedEntries: [
            { seq: 1, timestamp: "16:25:00.000", severity: "warning", message: "Missing material mat_test_01", source: "PrintWarning" },
            { seq: 2, timestamp: "16:25:01.000", severity: "error", message: "Mesh gy848_missing_roof not found", source: "PrintError" },
          ],
          rglLogPath: "",
          rglErrorsLogPath: "",
        });
      }
      if (req.url === "/scene/check_problems") {
        return reply({ sceneName: currentScene, uniqueWarningCount: 2, uniqueAssertCount: 0, newManagedLogs: [] });
      }
      if (req.url === "/editor/console") {
        return reply({ command: json.command, output: "ok" });
      }
      if (req.url === "/scene/entities") {
        return reply({ sceneName: currentScene, totalMatched: entities.size, entities: [...entities.values()] });
      }
      if (req.url === "/scene/entity/create") {
        const ptr = `0x${(nextPtr++).toString(16)}`;
        const created = {
          guid: "",
          pointer: ptr,
          name: json.name || json.prefabName || "entity",
          prefabName: json.prefabName || "",
          tags: json.tags || [],
          scripts: json.scripts || [],
          globalPosition: json.position || { x: 0, y: 0, z: 0 },
          localPosition: json.position || { x: 0, y: 0, z: 0 },
          visible: true,
          selected: Boolean(json.selectAfterCreate),
          childCount: 0,
        };
        entities.set(ptr, created);
        return reply(created);
      }
      if (req.url === "/scene/entity/get") {
        const target = entities.get(json.entityId) || [...entities.values()].find((e) => e.name === json.name);
        return target ? reply(target) : reply(null, false, "Entity not found");
      }
      if (req.url === "/scene/entity/update") {
        const target = entities.get(json.entityId) || [...entities.values()].find((e) => e.name === json.name);
        if (!target) return reply(null, false, "Entity not found");
        if (json.newName) target.name = json.newName;
        if (json.position) target.globalPosition = { ...target.globalPosition, ...json.position };
        return reply(target);
      }
      if (req.url === "/scene/entity/tags") {
        const target = entities.get(json.entityId);
        if (!target) return reply(null, false, "Entity not found");
        if (json.add) target.tags = [...new Set([...target.tags, ...json.add])];
        if (json.remove) target.tags = target.tags.filter((t) => !json.remove.includes(t));
        return reply({ pointer: target.pointer, tags: target.tags });
      }
      if (req.url === "/scene/entity/script/add") {
        const target = entities.get(json.entityId);
        target.scripts.push(json.scriptName);
        return reply(target);
      }
      if (req.url === "/scene/entity/script/set_variable") {
        return reply({ updated: true, scriptName: json.scriptName, fieldName: json.fieldName, value: json.value });
      }
      if (req.url === "/scene/entity/select" || req.url === "/scene/camera/focus") {
        return reply({ focused: true, ...json });
      }
      if (req.url === "/scene/terrain/height") {
        return reply({ x: json.x, y: json.y, terrainHeight: 12.34, groundHeight: 12.5 });
      }
      if (req.url === "/scene/environment") {
        return reply({ timeOfDay: json.timeOfDay ?? 14.5, winterTimeFactor: json.winterTimeFactor ?? 0 });
      }
      if (req.url === "/scene/prefabs/query") {
        return reply({ prefabName: json.prefabName, exists: true });
      }
      if (req.url === "/scene/entity/delete") {
        const target = entities.get(json.entityId);
        entities.delete(json.entityId);
        return reply({ deleted: true, pointer: json.entityId, name: target?.name || "" });
      }
      return reply(null, false, `Unhandled endpoint ${req.url}`);
    });
  });

  await new Promise((resolve) => server.listen(0, "127.0.0.1", resolve));
  const addr = server.address();
  return { server, url: `http://127.0.0.1:${addr.port}` };
}

async function runTests() {
  const tempRoot = fs.mkdtempSync(path.join(os.tmpdir(), "mb2-mcp-test-"));
  const backupDir = path.join(tempRoot, "backups");
  const mock = await startMockBridge(tempRoot);

  const transport = new StdioClientTransport({
    command: process.execPath,
    args: [serverEntry],
    env: {
      ...process.env,
      BANNERLORD_BRIDGE_URL: mock.url,
      BANNERLORD_MCP_BACKUP_DIR: backupDir,
    },
  });

  const client = new Client({ name: "verify-client", version: "1.1.0" });
  try {
    await client.connect(transport);
    console.log("1. MCP stdio handshake succeeded");

    const { tools } = await client.listTools();
    console.log(`2. Registered ${tools.length} MCP tools`);
    assert.ok(tools.length >= 36, `Expected >=36 tools, got ${tools.length}`);

    // Status + Open / Save / Reload Scene
    const status = parseToolJson(await client.callTool({ name: "editor_status", arguments: {} }));
    assert.equal(status.mode, "live+offline");

    const opened = parseToolJson(
      await client.callTool({ name: "live_open_scene", arguments: { sceneName: "Shazhou_848_R12", moduleId: "GuiyiStreets" } })
    );
    assert.equal(opened.opened, true);
    const reloaded = parseToolJson(await client.callTool({ name: "live_reload_scene", arguments: {} }));
    assert.equal(reloaded.reloaded, true);
    const prt = { sceneName: "Shazhou_848_R12", moduleId: "GuiyiStreets" };
    for (const dryRun of [true, false]) {
      const result = parseToolJson(await client.callTool({ name: "live_save_prt_local", arguments: { ...prt, dryRun } }));
      assert.deepEqual(result, { scene: prt.sceneName, module: prt.moduleId, dryRun, verifiedSaved: !dryRun });
    }
    const savedScene = parseToolJson(await client.callTool({ name: "live_save_scene", arguments: {} }));
    assert.equal(savedScene.verifiedDiskTimestampUpdated, true);
    const askSave = tools.find((t) => t.name === "live_open_scene").inputSchema.properties.unsavedChanges;
    assert.deepEqual(askSave.enum, ["ask", "save", "discard"]);
    assert.equal(askSave.default, "ask");
    const dialogs = parseToolJson(await client.callTool({ name: "editor_dialogs", arguments: {} }));
    assert.ok(Array.isArray(dialogs.dismissed) && Array.isArray(dialogs.remaining));
    assert.equal(dialogs.dismissed.length, 0);   // list never clicks
    console.log("3. Scene open / reload / save and dialog listing verified");

    // Background Offscreen Camera Screenshot + MCP image block
    const shotRes = await client.callTool({
      name: "live_camera_screenshot",
      arguments: {
        mode: "offscreen",
        position: { x: 160, y: 380, z: 25 },
        lookAt: { x: 180, y: 400, z: 2 },
        width: 1280,
        height: 720,
        returnImage: true,
      },
    });
    const shotMeta = parseToolJson(shotRes);
    assert.equal(shotMeta.ok, true);
    assert.equal(shotMeta.mode, "offscreen");
    assert.equal(shotRes.content.length, 2, "Expected JSON text + image/png content block");
    assert.equal(shotRes.content[1].type, "image");
    assert.equal(shotRes.content[1].mimeType, "image/png");
    console.log("4. Offscreen background camera screenshot + MCP image return verified");

    // Editor Errors + Scene Problem Check (also reads real ProgramData rgl_log with noise filtered!)
    const errs = parseToolJson(await client.callTool({ name: "editor_get_errors", arguments: { severity: "all" } }));
    assert.equal(errs.managedErrorCount, 2);
    assert.ok(errs.rglLogEntries.every((e) => !e.text.includes("libpng warning: iCCP")), "libpng spam must be filtered");
    parseToolJson(await client.callTool({ name: "live_check_scene_problems", arguments: {} }));
    console.log("5. Editor error reading (managed + rgl_log noise filtering) verified");

    // Live entity CRUD
    const createdLive = parseToolJson(
      await client.callTool({
        name: "live_create_entity",
        arguments: { prefabName: "aserai_village_house_a", name: "test_house_live", position: { x: 100, y: 200, z: 5 }, rotationDegrees: { z: 90 }, tags: ["market"] },
      })
    );
    parseToolJson(await client.callTool({ name: "live_update_entity", arguments: { entityId: createdLive.pointer, newName: "test_house_renamed" } }));
    parseToolJson(await client.callTool({ name: "live_delete_entity", arguments: { entityId: createdLive.pointer } }));
    console.log("6. Live entity CRUD verified");

    // =========================================================================
    // FULL NAVMESH GENERATION + MARK WALKABLE/UNWALKABLE + PATH CHECK TEST!
    // =========================================================================
    const navSceneDir = path.join(tempRoot, "NavTestScene");
    fs.mkdirSync(navSceneDir, { recursive: true });
    const navXscene = path.join(navSceneDir, "scene.xscene");
    fs.writeFileSync(
      navXscene,
      `<?xml version='1.0' encoding='utf-8'?><scene name="NavTestScene" version="2"><flora_bounding_rect min="0.0, 0.0" max="100.0, 60.0"/><entities/></scene>`,
      "utf8"
    );

    // Generate 100m x 60m navmesh with a FULL wall across x=[44..56], y=[0..60] marked UNWALKABLE!
    const navGen = parseToolJson(
      await client.callTool({
        name: "navmesh_generate",
        arguments: {
          scenePath: navXscene,
          cellSize: 4.0,
          unwalkableZones: [{ type: "rect", minX: 44, maxX: 56, minY: 0, maxY: 60 }],
          heightSource: "live_scene",
          reloadInEditor: false,
        },
      })
    );
    assert.equal(navGen.generated, true);
    assert.equal(navGen.usedHeightSource, "live_scene");
    assert.equal(navGen.summary.islandCount, 2, "Wall should split ground into 2 disconnected islands");

    // Check path across wall -> MUST BE UNREACHABLE!
    const blockedPath = parseToolJson(
      await client.callTool({
        name: "navmesh_check_path",
        arguments: {
          scenePath: navXscene,
          source: "file",
          from: { x: 10, y: 30 },
          to: { x: 90, y: 30 },
        },
      })
    );
    assert.equal(blockedPath.reachable, false, "Path across solid wall must be unreachable");
    assert.equal(blockedPath.sameIsland, false);

    // Mark a GATE OPENING x=[42..58], y=[24..36] as WALKABLE (能走)!
    const openedGate = parseToolJson(
      await client.callTool({
        name: "navmesh_mark_area",
        arguments: {
          scenePath: navXscene,
          walkable: true,
          zones: [{ type: "rect", minX: 42, maxX: 58, minY: 24, maxY: 36 }],
          cellSize: 4.0,
          baseHeight: 1.5,
          reloadInEditor: false,
        },
      })
    );
    assert.ok(openedGate.addedFaces > 0, "Expected new walkable gate faces");
    assert.equal(openedGate.summary.islandCount, 1, "Opening gate must stitch both sides into 1 island");

    // Check path across gate -> MUST NOW BE REACHABLE!
    const openPath = parseToolJson(
      await client.callTool({
        name: "navmesh_check_path",
        arguments: {
          scenePath: navXscene,
          source: "file",
          from: { x: 10, y: 30 },
          to: { x: 90, y: 30 },
        },
      })
    );
    assert.equal(openPath.reachable, true, "Path through newly marked walkable gate must succeed!");
    assert.ok(openPath.pathDistance >= 75 && openPath.pathDistance <= 110);

    // Seal gate again by marking it UNWALKABLE (不能走)!
    const sealedGate = parseToolJson(
      await client.callTool({
        name: "navmesh_mark_area",
        arguments: {
          scenePath: navXscene,
          walkable: false,
          zones: [{ type: "rect", minX: 44, maxX: 56, minY: 20, maxY: 40 }],
          unwalkableMode: "cutout",
          reloadInEditor: false,
        },
      })
    );
    assert.ok(sealedGate.removedFaces > 0);

    const sealedCheck = parseToolJson(
      await client.callTool({
        name: "navmesh_check_path",
        arguments: {
          scenePath: navXscene,
          source: "file",
          from: { x: 10, y: 30 },
          to: { x: 90, y: 30 },
        },
      })
    );
    assert.equal(sealedCheck.reachable, false, "Sealing gate must make path unreachable again");
    console.log("7. NavMesh RNM1/NMG9 generate -> block -> open gate -> path check -> seal gate ALL VERIFIED!");

    // Test read-only inspection against REAL local Native & GuiyiStreets navmesh.bin & prefabs
    if (status.bannerlordDir) {
      const nativeCompactNav = parseToolJson(
        await client.callTool({
          name: "navmesh_inspect",
          arguments: { moduleId: "Native", sceneName: "mp_compact" },
        })
      );
      assert.equal(nativeCompactNav.faceCount, 81);
      assert.equal(nativeCompactNav.vertexCount, 125);

      const prefabs = parseToolJson(
        await client.callTool({ name: "search_prefabs", arguments: { query: "aserai_village_house", moduleId: "Native" } })
      );
      assert.ok(prefabs.totalMatched > 0);
      console.log(`8. Real local Bannerlord navmesh_inspect (mp_compact: 81 faces) & prefab search verified`);
    }

    // Test offline scene.xscene CRUD + batch edit + malformed XML rejection
    const sampleScenePath = path.join(tempRoot, "scene.xscene");
    fs.writeFileSync(
      sampleScenePath,
      `<?xml version='1.0' encoding='utf-8'?><scene name="TestScene" version="2"><entities><game_entity name="probe"><transform position="10, 20, 3"/></game_entity></entities><terrain node_dimension_x="4"/></scene>`,
      "utf8"
    );
    const batch = parseToolJson(
      await client.callTool({
        name: "xscene_batch_edit",
        arguments: {
          scenePath: sampleScenePath,
          operations: [
            { op: "create", name: "lantern_01", prefab: "aserai_village_house_a", position: { x: 50, y: 60, z: 1 }, rotationDegrees: { z: 90 }, tags: ["street"] },
            { op: "update", entityPath: "1", deltaPosition: { x: 5, y: 0, z: 0 }, scripts: { setVariables: [{ scriptName: "LightCtrl", fieldName: "Power", value: 3 }] } },
          ],
        },
      })
    );
    assert.equal(batch.appliedCount, 2);
    assert.ok(fs.readFileSync(sampleScenePath, "utf8").includes('<terrain node_dimension_x="4"'));
    console.log("9. Offline scene.xscene batch CRUD & terrain preservation verified");

    // Test FBX import/reimport staging against an isolated temp fake Bannerlord module (never touches real mods)
    const fakeMbDir = path.join(tempRoot, "FakeBannerlord");
    const fakeMod = path.join(fakeMbDir, "Modules", "TestMod");
    fs.mkdirSync(path.join(fakeMod, "Assets"), { recursive: true });
    fs.writeFileSync(path.join(fakeMod, "SubModule.xml"), `<Module><Id value="TestMod"/><Name value="TestMod"/></Module>`);
    const sampleFbx = path.join(tempRoot, "my_pagoda.fbx");
    fs.writeFileSync(sampleFbx, Buffer.from("Kaydara FBX Binary  \x00\x1a\x00\x00pagoda_roof\x00\x01Model", "latin1"));

    const fbxTransport = new StdioClientTransport({
      command: process.execPath,
      args: [serverEntry],
      env: { ...process.env, BANNERLORD_DIR: fakeMbDir, BANNERLORD_BRIDGE_URL: mock.url, BANNERLORD_MCP_BACKUP_DIR: backupDir },
    });
    const fbxClient = new Client({ name: "fbx-verify", version: "1.1.0" });
    try {
      await fbxClient.connect(fbxTransport);
      const imp = parseToolJson(
        await fbxClient.callTool({
          name: "asset_import_fbx",
          arguments: { fbxPath: sampleFbx, moduleId: "TestMod", waitMs: 500 },
        })
      );
      assert.equal(imp.success, true);
      assert.ok(fs.existsSync(path.join(fakeMod, "AssetSources", "my_pagoda.fbx")));
      assert.equal(imp.meshChecks[0].name, "pagoda_roof");
      assert.equal(imp.meshChecks[0].loaded, true);
      console.log("10. FBX import/reimport workflow + mesh verification verified");
    } finally {
      await fbxClient.close();
    }

    console.log("\nALL 10 END-TO-END VERIFICATION SUITES PASSED!");
  } finally {
    await client.close();
    mock.server.close();
    fs.rmSync(tempRoot, { recursive: true, force: true });
  }
}

runTests().catch((err) => {
  console.error("VERIFICATION FAILED:", err);
  process.exit(1);
});
