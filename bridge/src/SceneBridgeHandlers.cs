using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Reflection;
using Newtonsoft.Json.Linq;
using TaleWorlds.DotNet;
using TaleWorlds.Engine;
using TaleWorlds.Library;
using TaleWorlds.MountAndBlade;

namespace BannerlordEditorBridge
{
    public sealed class SceneBridgeHandlers
    {
        private const float Deg2Rad = 0.0174532925f;
        private readonly MainThreadDispatcher _dispatcher;
        private readonly EditorExtraHandlers _extraHandlers;
        private readonly Action<string> _log;

        public SceneBridgeHandlers(
            MainThreadDispatcher dispatcher,
            OffscreenCaptureManager captureManager,
            CapturingDebugManager debugManager,
            Action<string> log)
        {
            _dispatcher = dispatcher;
            _log = log;
            _extraHandlers = new EditorExtraHandlers(
                dispatcher,
                captureManager,
                debugManager,
                () => GetActiveScene(out _),
                log
            );
        }

        public BridgeResponse Handle(string method, string path, JObject body)
        {
            if (method == "GET" && path == "/health")
            {
                return _dispatcher.Invoke(GetHealth);
            }

            if (method != "POST")
            {
                return BridgeResponse.Fail("Use GET /health or POST /scene/*, /assets/*, /editor/*", "NOT_FOUND");
            }

            if (_extraHandlers.TryHandle(path, body, out BridgeResponse extraResp))
            {
                return extraResp;
            }

            switch (path)
            {
                case "/scene/info":
                    return _dispatcher.Invoke(GetSceneInfo);
                case "/scene/entities":
                    return _dispatcher.Invoke(() => ListEntities(body));
                case "/scene/entity/get":
                    return _dispatcher.Invoke(() => GetEntity(body));
                case "/scene/entity/create":
                    return _dispatcher.Invoke(() => CreateEntity(body));
                case "/scene/entity/update":
                    return _dispatcher.Invoke(() => UpdateEntity(body));
                case "/scene/entity/delete":
                    return _dispatcher.Invoke(() => DeleteEntity(body));
                case "/scene/entity/tags":
                    return _dispatcher.Invoke(() => EditEntityTags(body));
                case "/scene/entity/script/add":
                    return _dispatcher.Invoke(() => AddScript(body));
                case "/scene/entity/script/remove":
                    return _dispatcher.Invoke(() => RemoveScript(body));
                case "/scene/entity/script/set_variable":
                    return _dispatcher.Invoke(() => SetScriptVariable(body));
                case "/scene/entity/select":
                    return _dispatcher.Invoke(() => SelectEntity(body));
                case "/scene/camera/focus":
                    return _dispatcher.Invoke(() => FocusCamera(body));
                case "/scene/terrain/height":
                    return _dispatcher.Invoke(() => GetTerrainHeight(body));
                case "/scene/prefabs/query":
                    return _dispatcher.Invoke(() => QueryPrefabs(body));
                case "/scene/environment":
                    return _dispatcher.Invoke(() => SetEnvironment(body));
                case "/scene/refresh_tree":
                    return _dispatcher.Invoke(RefreshSceneTree);
                default:
                    return BridgeResponse.Fail("Unknown bridge endpoint: " + path, "NOT_FOUND");
            }
        }

        private static Scene GetActiveScene(out string source)
        {
            source = "none";
            try
            {
                SceneView editorView = MBEditor.GetEditorSceneView();
                if (editorView != null)
                {
                    Scene editorScene = editorView.GetScene();
                    if (editorScene != null)
                    {
                        source = "editor_scene_view";
                        return editorScene;
                    }
                }
            }
            catch { }

            try
            {
                if (Mission.Current != null && Mission.Current.Scene != null)
                {
                    source = "mission_current";
                    return Mission.Current.Scene;
                }
            }
            catch { }

            return null;
        }

        private BridgeResponse GetHealth()
        {
            bool editModeOn = false;
            bool editModeEnabled = false;
            bool editorMissionOn = false;

            try { editModeOn = MBEditor.IsEditModeOn; } catch { }
            try { editModeEnabled = MBEditor.EditModeEnabled; } catch { }
            try { editorMissionOn = MBEditor.IsEditorMissionOn(); } catch { }

            Scene scene = GetActiveScene(out string sceneSource);
            string sceneName = null;
            string modulePath = null;
            int rootCount = 0;
            float timeOfDay = 0f;
            Vec3Dto camPos = null;

            if (scene != null)
            {
                try { sceneName = scene.GetName(); } catch { }
                try { modulePath = scene.GetModulePath(); } catch { }
                try { rootCount = scene.RootEntityCount; } catch { }
                try { timeOfDay = scene.TimeOfDay; } catch { }
                try { camPos = Vec3Dto.FromVec3(scene.LastFinalRenderCameraPosition); } catch { }
            }

            return BridgeResponse.Success(new
            {
                bridgeVersion = "1.1.1",
                processId = System.Diagnostics.Process.GetCurrentProcess().Id,
                tickCount = _dispatcher.TickCount,
                isEditModeOn = editModeOn,
                editModeEnabled = editModeEnabled,
                isEditorMissionOn = editorMissionOn,
                hasActiveScene = scene != null,
                sceneSource = sceneSource,
                sceneName = sceneName,
                modulePath = modulePath,
                rootEntityCount = rootCount,
                timeOfDay = timeOfDay,
                cameraPosition = camPos,
                sceneOpen = _extraHandlers.SceneOpenStatus
            });
        }

        private BridgeResponse GetSceneInfo()
        {
            Scene scene = GetActiveScene(out string sceneSource);
            if (scene == null)
            {
                return BridgeResponse.Fail("No active scene is currently open in the Bannerlord Editor.", "NO_ACTIVE_SCENE");
            }

            float minH = 0f, maxH = 0f;
            bool hasMinMax = false;
            try { hasMinMax = scene.GetTerrainMinMaxHeight(out minH, out maxH); } catch { }

            var upgradeLevels = new List<string>();
            try
            {
                int count = scene.GetUpgradeLevelCount();
                for (int i = 0; i < count; i++)
                {
                    upgradeLevels.Add(scene.GetUpgradeLevelNameOfIndex(i));
                }
            }
            catch { }

            TransformDto camTransform = null;
            try
            {
                camTransform = TransformDto.FromMatrixFrame(scene.LastFinalRenderCameraFrame);
            }
            catch { }

            return BridgeResponse.Success(new
            {
                sceneSource = sceneSource,
                name = scene.GetName(),
                modulePath = scene.GetModulePath(),
                rootEntityCount = scene.RootEntityCount,
                containsTerrain = scene.ContainsTerrain,
                hasTerrainHeightmap = scene.HasTerrainHeightmap,
                terrainMinHeight = hasMinMax ? (float?)minH : null,
                terrainMaxHeight = hasMinMax ? (float?)maxH : null,
                isAtmosphereIndoor = scene.IsAtmosphereIndoor,
                isDayTime = scene.IsDayTime,
                timeOfDay = scene.TimeOfDay,
                winterTimeFactor = scene.GetWinterTimeFactor(),
                upgradeLevels = upgradeLevels,
                camera = camTransform
            });
        }

        private static List<GameEntity> GetRootEntityList(Scene scene)
        {
            var result = new List<GameEntity>();
            NativeObjectArray array = NativeObjectArray.Create();
            try
            {
                scene.GetRootEntities(array);
                int count = array.Count;
                for (int i = 0; i < count; i++)
                {
                    if (array.GetElementAt(i) is GameEntity ge)
                    {
                        result.Add(ge);
                    }
                }
            }
            finally
            {
                array.Clear();
            }
            return result;
        }

        private static string GetEntityPointerKey(GameEntity entity)
        {
            return "0x" + entity.Pointer.ToUInt64().ToString("X", CultureInfo.InvariantCulture);
        }

        private static string SafeGetGuid(GameEntity entity)
        {
            try
            {
                if (entity.IsGuidValid())
                {
                    return entity.GetGuid();
                }
            }
            catch { }
            return "";
        }

        private static GameEntity FindEntity(Scene scene, JObject body, string prefix = "")
        {
            string guid = body.Value<string>(prefix + "guid");
            string pointerStr = body.Value<string>(prefix + "pointer");
            string name = body.Value<string>(prefix + "name");
            string entityId = body.Value<string>(prefix + "entityId");

            if (!string.IsNullOrWhiteSpace(entityId))
            {
                if (entityId.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
                {
                    pointerStr = entityId;
                }
                else
                {
                    guid = entityId;
                }
            }

            if (!string.IsNullOrWhiteSpace(guid))
            {
                try
                {
                    GameEntity byGuid = scene.GetEntityWithGuid(guid);
                    if (byGuid != null) return byGuid;
                }
                catch { }
            }

            ulong targetPtr = 0;
            bool hasPtr = false;
            if (!string.IsNullOrWhiteSpace(pointerStr))
            {
                string hex = pointerStr.StartsWith("0x", StringComparison.OrdinalIgnoreCase)
                    ? pointerStr.Substring(2)
                    : pointerStr;
                hasPtr = ulong.TryParse(hex, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out targetPtr);
            }

            if (hasPtr || !string.IsNullOrWhiteSpace(guid))
            {
                foreach (GameEntity e in EnumerateAllEntities(scene))
                {
                    if (hasPtr && e.Pointer.ToUInt64() == targetPtr) return e;
                    if (!string.IsNullOrWhiteSpace(guid) && string.Equals(SafeGetGuid(e), guid, StringComparison.OrdinalIgnoreCase)) return e;
                }
            }

            if (!string.IsNullOrWhiteSpace(name))
            {
                GameEntity direct = scene.FindEntityWithName(name);
                if (direct != null) return direct;

                foreach (GameEntity e in EnumerateAllEntities(scene))
                {
                    if (string.Equals(e.Name, name, StringComparison.OrdinalIgnoreCase))
                    {
                        return e;
                    }
                }
            }

            return null;
        }

        private static IEnumerable<GameEntity> EnumerateAllEntities(Scene scene)
        {
            var stack = new Stack<GameEntity>();
            List<GameEntity> roots = GetRootEntityList(scene);
            for (int i = roots.Count - 1; i >= 0; i--)
            {
                stack.Push(roots[i]);
            }

            while (stack.Count > 0)
            {
                GameEntity current = stack.Pop();
                yield return current;

                int childCount = current.ChildCount;
                for (int i = childCount - 1; i >= 0; i--)
                {
                    GameEntity child = current.GetChild(i);
                    if (child != null)
                    {
                        stack.Push(child);
                    }
                }
            }
        }

        private static EntitySummaryDto BuildSummary(GameEntity e, int remainingDepth)
        {
            var dto = new EntitySummaryDto
            {
                guid = SafeGetGuid(e),
                pointer = GetEntityPointerKey(e),
                name = e.Name ?? "",
                prefabName = SafeStr(() => e.GetPrefabName()),
                oldPrefabName = SafeStr(() => e.GetOldPrefabName()),
                parentPointer = e.Parent != null ? GetEntityPointerKey(e.Parent) : null,
                parentName = e.Parent != null ? e.Parent.Name : null,
                childCount = e.ChildCount,
                visible = SafeBool(() => e.GetVisibilityExcludeParents(), true),
                selected = SafeBool(() => e.IsSelectedOnEditor(), false),
                tags = e.Tags ?? new string[0],
                globalPosition = Vec3Dto.FromVec3(e.GlobalPosition),
                localPosition = Vec3Dto.FromVec3(e.GetLocalFrame().origin)
            };

            try
            {
                foreach (ScriptComponentBehavior sc in e.GetScriptComponents())
                {
                    if (sc != null)
                    {
                        dto.scripts.Add(sc.GetType().Name);
                    }
                }
            }
            catch { }

            if (remainingDepth > 0 && e.ChildCount > 0)
            {
                dto.children = new List<EntitySummaryDto>(e.ChildCount);
                for (int i = 0; i < e.ChildCount; i++)
                {
                    GameEntity child = e.GetChild(i);
                    if (child != null)
                    {
                        dto.children.Add(BuildSummary(child, remainingDepth - 1));
                    }
                }
            }

            return dto;
        }

        private static EntityDetailDto BuildDetail(GameEntity e, int childDepth)
        {
            var dto = new EntityDetailDto
            {
                guid = SafeGetGuid(e),
                pointer = GetEntityPointerKey(e),
                name = e.Name ?? "",
                prefabName = SafeStr(() => e.GetPrefabName()),
                oldPrefabName = SafeStr(() => e.GetOldPrefabName()),
                parentPointer = e.Parent != null ? GetEntityPointerKey(e.Parent) : null,
                parentName = e.Parent != null ? e.Parent.Name : null,
                childCount = e.ChildCount,
                visible = SafeBool(() => e.GetVisibilityExcludeParents(), true),
                selected = SafeBool(() => e.IsSelectedOnEditor(), false),
                tags = e.Tags ?? new string[0],
                globalPosition = Vec3Dto.FromVec3(e.GlobalPosition),
                localPosition = Vec3Dto.FromVec3(e.GetLocalFrame().origin),
                globalTransform = TransformDto.FromMatrixFrame(e.GetGlobalFrame()),
                localTransform = TransformDto.FromMatrixFrame(e.GetLocalFrame()),
                globalBoxMin = Vec3Dto.FromVec3(e.GlobalBoxMin),
                globalBoxMax = Vec3Dto.FromVec3(e.GlobalBoxMax),
                multiMeshCount = e.MultiMeshComponentCount
            };

            try
            {
                int mmCount = e.MultiMeshComponentCount;
                for (int i = 0; i < mmCount; i++)
                {
                    MetaMesh mm = e.GetMetaMesh(i);
                    if (mm != null)
                    {
                        dto.metaMeshes.Add(mm.GetName());
                    }
                }
            }
            catch { }

            try
            {
                foreach (ScriptComponentBehavior sc in e.GetScriptComponents())
                {
                    if (sc == null) continue;
                    Type t = sc.GetType();
                    dto.scripts.Add(t.Name);
                    var scDto = new ScriptComponentDto
                    {
                        name = t.Name,
                        fullTypeName = t.FullName
                    };

                    foreach (FieldInfo fi in GetEditableFields(t))
                    {
                        object rawVal = null;
                        try { rawVal = fi.GetValue(sc); } catch { }
                        scDto.fields.Add(new ScriptFieldDto
                        {
                            name = fi.Name,
                            type = fi.FieldType.Name,
                            value = ConvertFieldValueToJson(rawVal),
                            writable = !fi.IsInitOnly && !fi.IsLiteral
                        });
                    }
                    dto.scriptDetails.Add(scDto);
                }
            }
            catch { }

            if (childDepth > 0 && e.ChildCount > 0)
            {
                dto.children = new List<EntitySummaryDto>(e.ChildCount);
                for (int i = 0; i < e.ChildCount; i++)
                {
                    GameEntity child = e.GetChild(i);
                    if (child != null)
                    {
                        dto.children.Add(BuildSummary(child, childDepth - 1));
                    }
                }
            }

            return dto;
        }

        private static IEnumerable<FieldInfo> GetEditableFields(Type type)
        {
            const BindingFlags flags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
            var seen = new HashSet<string>();
            Type current = type;
            while (current != null && current != typeof(ScriptComponentBehavior) && current != typeof(object))
            {
                foreach (FieldInfo fi in current.GetFields(flags | BindingFlags.DeclaredOnly))
                {
                    if (fi.IsLiteral || fi.IsStatic) continue;
                    if (!seen.Add(fi.Name)) continue;

                    var visAttr = fi.GetCustomAttribute<EditorVisibleScriptComponentVariable>();
                    bool include = fi.IsPublic;
                    if (visAttr != null)
                    {
                        include = visAttr.Visible;
                    }
                    if (include)
                    {
                        yield return fi;
                    }
                }
                current = current.BaseType;
            }
        }

        private static object ConvertFieldValueToJson(object val)
        {
            if (val == null) return null;
            if (val is string || val is bool || val is int || val is long || val is float || val is double)
                return val;
            if (val is Enum)
                return val.ToString();
            if (val is Vec3 v3)
                return Vec3Dto.FromVec3(v3);
            if (val is MatrixFrame mf)
                return TransformDto.FromMatrixFrame(mf);
            return val.ToString();
        }

        private BridgeResponse ListEntities(JObject body)
        {
            Scene scene = GetActiveScene(out _);
            if (scene == null)
                return BridgeResponse.Fail("No active scene is currently open.", "NO_ACTIVE_SCENE");

            string nameContains = body.Value<string>("nameContains");
            string tag = body.Value<string>("tag");
            string prefabContains = body.Value<string>("prefabContains");
            string scriptName = body.Value<string>("scriptName");
            bool onlySelected = body.Value<bool?>("onlySelected") ?? false;
            bool includeDescendants = body.Value<bool?>("includeDescendants") ?? true;
            int treeDepth = Math.Max(0, Math.Min(6, body.Value<int?>("treeDepth") ?? 0));
            int offset = Math.Max(0, body.Value<int?>("offset") ?? 0);
            int limit = Math.Max(1, Math.Min(500, body.Value<int?>("limit") ?? 100));

            IEnumerable<GameEntity> source;
            if (!string.IsNullOrWhiteSpace(body.Value<string>("parentId")) ||
                !string.IsNullOrWhiteSpace(body.Value<string>("parentName")))
            {
                GameEntity parent = FindEntity(scene, body, "parent");
                if (parent == null)
                    return BridgeResponse.Fail("Parent entity not found.", "ENTITY_NOT_FOUND");

                var list = new List<GameEntity>();
                for (int i = 0; i < parent.ChildCount; i++)
                {
                    GameEntity c = parent.GetChild(i);
                    if (c != null) list.Add(c);
                }
                source = list;
            }
            else if (includeDescendants)
            {
                source = EnumerateAllEntities(scene);
            }
            else
            {
                source = GetRootEntityList(scene);
            }

            var matched = new List<EntitySummaryDto>();
            int totalMatched = 0;

            foreach (GameEntity e in source)
            {
                if (onlySelected && !SafeBool(() => e.IsSelectedOnEditor(), false)) continue;

                if (!string.IsNullOrWhiteSpace(nameContains))
                {
                    string n = e.Name ?? "";
                    if (n.IndexOf(nameContains, StringComparison.OrdinalIgnoreCase) < 0) continue;
                }

                if (!string.IsNullOrWhiteSpace(tag) && !e.HasTag(tag)) continue;

                if (!string.IsNullOrWhiteSpace(prefabContains))
                {
                    string p = SafeStr(() => e.GetPrefabName());
                    string op = SafeStr(() => e.GetOldPrefabName());
                    if (p.IndexOf(prefabContains, StringComparison.OrdinalIgnoreCase) < 0 &&
                        op.IndexOf(prefabContains, StringComparison.OrdinalIgnoreCase) < 0)
                        continue;
                }

                if (!string.IsNullOrWhiteSpace(scriptName) && !e.HasScriptComponent(scriptName))
                {
                    bool foundManaged = false;
                    try
                    {
                        foreach (ScriptComponentBehavior sc in e.GetScriptComponents())
                        {
                            if (sc != null && string.Equals(sc.GetType().Name, scriptName, StringComparison.OrdinalIgnoreCase))
                            {
                                foundManaged = true;
                                break;
                            }
                        }
                    }
                    catch { }
                    if (!foundManaged) continue;
                }

                totalMatched++;
                if (totalMatched <= offset) continue;
                if (matched.Count < limit)
                {
                    matched.Add(BuildSummary(e, treeDepth));
                }
            }

            return BridgeResponse.Success(new
            {
                sceneName = scene.GetName(),
                totalMatched = totalMatched,
                offset = offset,
                limit = limit,
                returned = matched.Count,
                entities = matched
            });
        }

        private BridgeResponse GetEntity(JObject body)
        {
            Scene scene = GetActiveScene(out _);
            if (scene == null)
                return BridgeResponse.Fail("No active scene is currently open.", "NO_ACTIVE_SCENE");

            GameEntity entity = FindEntity(scene, body);
            if (entity == null)
                return BridgeResponse.Fail("Entity not found in active scene.", "ENTITY_NOT_FOUND");

            int childDepth = Math.Max(0, Math.Min(4, body.Value<int?>("childDepth") ?? 1));
            return BridgeResponse.Success(BuildDetail(entity, childDepth));
        }

        private BridgeResponse CreateEntity(JObject body)
        {
            Scene scene = GetActiveScene(out _);
            if (scene == null)
                return BridgeResponse.Fail("No active scene is currently open.", "NO_ACTIVE_SCENE");

            string prefabName = body.Value<string>("prefabName");
            string name = body.Value<string>("name");
            string metaMeshName = body.Value<string>("metaMeshName");
            bool snapToGround = body.Value<bool?>("snapToGround") ?? false;
            bool selectAfter = body.Value<bool?>("selectAfterCreate") ?? false;
            bool zoomTo = body.Value<bool?>("zoomToEntity") ?? false;

            MatrixFrame frame = BuildMatrixFrameFromJson(body, MatrixFrame.Identity, scene, snapToGround);

            GameEntity created;
            if (!string.IsNullOrWhiteSpace(prefabName))
            {
                if (!GameEntity.PrefabExists(prefabName))
                {
                    return BridgeResponse.Fail("Prefab does not exist in loaded modules: " + prefabName, "PREFAB_NOT_FOUND");
                }
                created = GameEntity.Instantiate(scene, prefabName, frame, true);
                if (created == null)
                {
                    return BridgeResponse.Fail("Failed to instantiate prefab: " + prefabName, "CREATE_FAILED");
                }
            }
            else if (!string.IsNullOrWhiteSpace(body.Value<string>("cloneFromId")) ||
                     !string.IsNullOrWhiteSpace(body.Value<string>("cloneFromName")))
            {
                var cloneLookup = new JObject
                {
                    ["entityId"] = body.Value<string>("cloneFromId"),
                    ["name"] = body.Value<string>("cloneFromName")
                };
                GameEntity source = FindEntity(scene, cloneLookup);
                if (source == null)
                {
                    return BridgeResponse.Fail("Source entity to clone was not found.", "ENTITY_NOT_FOUND");
                }
                created = GameEntity.CopyFrom(scene, source, true, true);
                created.SetGlobalFrame(in frame, false);
            }
            else
            {
                created = GameEntity.CreateEmpty(scene, true, true, true);
                created.SetGlobalFrame(in frame, false);
            }

            if (!string.IsNullOrWhiteSpace(name))
            {
                created.Name = name;
            }

            if (!string.IsNullOrWhiteSpace(metaMeshName))
            {
                MetaMesh mm = MetaMesh.GetCopy(metaMeshName, true, true);
                if (mm != null)
                {
                    created.AddMultiMesh(mm, true);
                }
            }

            if (!string.IsNullOrWhiteSpace(body.Value<string>("parentId")) ||
                !string.IsNullOrWhiteSpace(body.Value<string>("parentName")))
            {
                GameEntity parent = FindEntity(scene, body, "parent");
                if (parent != null)
                {
                    bool autoLocalize = body.Value<bool?>("autoLocalizeFrame") ?? true;
                    parent.AddChild(created, autoLocalize);
                }
            }

            if (body["tags"] is JArray tagArr)
            {
                foreach (JToken t in tagArr)
                {
                    string tag = t.Value<string>();
                    if (!string.IsNullOrWhiteSpace(tag))
                    {
                        created.AddTag(tag);
                    }
                }
            }

            if (body["scripts"] is JArray scriptArr)
            {
                foreach (JToken s in scriptArr)
                {
                    string script = s.Value<string>();
                    if (!string.IsNullOrWhiteSpace(script))
                    {
                        created.CreateAndAddScriptComponent(script, true);
                    }
                }
            }

            created.UpdateGlobalBounds();
            created.UpdateTriadFrameForEditor();
            try { MBEditor.UpdateSceneTree(true); } catch { }

            if (selectAfter)
            {
                try { created.SelectEntityOnEditor(); } catch { }
            }
            if (zoomTo)
            {
                try { MBEditor.ZoomToPosition(created.GlobalPosition); } catch { }
            }

            return BridgeResponse.Success(BuildDetail(created, 1));
        }

        private BridgeResponse UpdateEntity(JObject body)
        {
            Scene scene = GetActiveScene(out _);
            if (scene == null)
                return BridgeResponse.Fail("No active scene is currently open.", "NO_ACTIVE_SCENE");

            GameEntity entity = FindEntity(scene, body);
            if (entity == null)
                return BridgeResponse.Fail("Entity not found in active scene.", "ENTITY_NOT_FOUND");

            bool treeDirty = false;

            string newName = body.Value<string>("newName");
            if (!string.IsNullOrWhiteSpace(newName))
            {
                entity.Name = newName;
                treeDirty = true;
            }

            bool? visible = body.Value<bool?>("visible");
            if (visible.HasValue)
            {
                entity.SetVisibilityExcludeParents(visible.Value);
            }

            if (body.ContainsKey("parentId") || body.ContainsKey("parentName") || (body.Value<bool?>("detachParent") ?? false))
            {
                bool detach = body.Value<bool?>("detachParent") ?? false;
                if (detach)
                {
                    if (entity.Parent != null)
                    {
                        entity.Parent.RemoveChild(entity, true, true, false, 0);
                        treeDirty = true;
                    }
                }
                else
                {
                    GameEntity newParent = FindEntity(scene, body, "parent");
                    if (newParent == null)
                        return BridgeResponse.Fail("Target parent entity not found.", "ENTITY_NOT_FOUND");

                    if (entity.Parent != null)
                    {
                        entity.Parent.RemoveChild(entity, true, true, false, 0);
                    }
                    bool autoLocalize = body.Value<bool?>("autoLocalizeFrame") ?? true;
                    newParent.AddChild(entity, autoLocalize);
                    treeDirty = true;
                }
            }

            bool hasTransformUpdate =
                body["position"] != null ||
                body["deltaPosition"] != null ||
                body["rotationEuler"] != null ||
                body["rotationDegrees"] != null ||
                body["scale"] != null ||
                (body.Value<bool?>("snapToGround") ?? false);

            if (hasTransformUpdate)
            {
                string space = (body.Value<string>("space") ?? "global").ToLowerInvariant();
                bool snapToGround = body.Value<bool?>("snapToGround") ?? false;
                MatrixFrame baseFrame = space == "local" ? entity.GetLocalFrame() : entity.GetGlobalFrame();
                MatrixFrame updated = BuildMatrixFrameFromJson(body, baseFrame, scene, snapToGround);

                if (space == "local")
                {
                    entity.SetLocalFrame(ref updated, false);
                }
                else
                {
                    entity.SetGlobalFrame(in updated, false);
                }

                entity.UpdateGlobalBounds();
                entity.UpdateTriadFrameForEditor();
            }

            if (treeDirty)
            {
                try { MBEditor.UpdateSceneTree(true); } catch { }
            }

            return BridgeResponse.Success(BuildDetail(entity, 1));
        }

        private BridgeResponse DeleteEntity(JObject body)
        {
            Scene scene = GetActiveScene(out _);
            if (scene == null)
                return BridgeResponse.Fail("No active scene is currently open.", "NO_ACTIVE_SCENE");

            GameEntity entity = FindEntity(scene, body);
            if (entity == null)
                return BridgeResponse.Fail("Entity not found in active scene.", "ENTITY_NOT_FOUND");

            string deletedName = entity.Name;
            string deletedPtr = GetEntityPointerKey(entity);
            string deletedGuid = SafeGetGuid(entity);

            entity.Remove(0);
            try { MBEditor.UpdateSceneTree(true); } catch { }

            return BridgeResponse.Success(new
            {
                deleted = true,
                name = deletedName,
                pointer = deletedPtr,
                guid = deletedGuid
            });
        }

        private BridgeResponse EditEntityTags(JObject body)
        {
            Scene scene = GetActiveScene(out _);
            if (scene == null)
                return BridgeResponse.Fail("No active scene is currently open.", "NO_ACTIVE_SCENE");

            GameEntity entity = FindEntity(scene, body);
            if (entity == null)
                return BridgeResponse.Fail("Entity not found in active scene.", "ENTITY_NOT_FOUND");

            if (body["set"] is JArray setArr)
            {
                foreach (string existing in (entity.Tags ?? new string[0]).ToArray())
                {
                    entity.RemoveTag(existing);
                }
                foreach (JToken t in setArr)
                {
                    string tag = t.Value<string>();
                    if (!string.IsNullOrWhiteSpace(tag)) entity.AddTag(tag);
                }
            }

            if (body["add"] is JArray addArr)
            {
                foreach (JToken t in addArr)
                {
                    string tag = t.Value<string>();
                    if (!string.IsNullOrWhiteSpace(tag) && !entity.HasTag(tag)) entity.AddTag(tag);
                }
            }

            if (body["remove"] is JArray remArr)
            {
                foreach (JToken t in remArr)
                {
                    string tag = t.Value<string>();
                    if (!string.IsNullOrWhiteSpace(tag) && entity.HasTag(tag)) entity.RemoveTag(tag);
                }
            }

            return BridgeResponse.Success(new
            {
                name = entity.Name,
                pointer = GetEntityPointerKey(entity),
                tags = entity.Tags ?? new string[0]
            });
        }

        private BridgeResponse AddScript(JObject body)
        {
            Scene scene = GetActiveScene(out _);
            if (scene == null)
                return BridgeResponse.Fail("No active scene is currently open.", "NO_ACTIVE_SCENE");

            GameEntity entity = FindEntity(scene, body);
            if (entity == null)
                return BridgeResponse.Fail("Entity not found in active scene.", "ENTITY_NOT_FOUND");

            string scriptName = body.Value<string>("scriptName");
            if (string.IsNullOrWhiteSpace(scriptName))
                return BridgeResponse.Fail("scriptName is required.", "INVALID_ARGUMENT");

            bool callCallbacks = body.Value<bool?>("callScriptCallbacks") ?? true;
            entity.CreateAndAddScriptComponent(scriptName, callCallbacks);
            try { MBEditor.UpdateSceneTree(true); } catch { }

            return BridgeResponse.Success(BuildDetail(entity, 0));
        }

        private BridgeResponse RemoveScript(JObject body)
        {
            Scene scene = GetActiveScene(out _);
            if (scene == null)
                return BridgeResponse.Fail("No active scene is currently open.", "NO_ACTIVE_SCENE");

            GameEntity entity = FindEntity(scene, body);
            if (entity == null)
                return BridgeResponse.Fail("Entity not found in active scene.", "ENTITY_NOT_FOUND");

            string scriptName = body.Value<string>("scriptName");
            if (string.IsNullOrWhiteSpace(scriptName))
                return BridgeResponse.Fail("scriptName is required.", "INVALID_ARGUMENT");

            ScriptComponentBehavior target = null;
            foreach (ScriptComponentBehavior sc in entity.GetScriptComponents())
            {
                if (sc != null && (
                    string.Equals(sc.GetType().Name, scriptName, StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(sc.GetType().FullName, scriptName, StringComparison.OrdinalIgnoreCase)))
                {
                    target = sc;
                    break;
                }
            }

            if (target == null || target.ScriptComponent == null)
            {
                return BridgeResponse.Fail("Managed script component not found on entity: " + scriptName, "SCRIPT_NOT_FOUND");
            }

            entity.RemoveScriptComponent(target.ScriptComponent.Pointer, 0);
            try { MBEditor.UpdateSceneTree(true); } catch { }
            return BridgeResponse.Success(BuildDetail(entity, 0));
        }

        private BridgeResponse SetScriptVariable(JObject body)
        {
            Scene scene = GetActiveScene(out _);
            if (scene == null)
                return BridgeResponse.Fail("No active scene is currently open.", "NO_ACTIVE_SCENE");

            GameEntity entity = FindEntity(scene, body);
            if (entity == null)
                return BridgeResponse.Fail("Entity not found in active scene.", "ENTITY_NOT_FOUND");

            string scriptName = body.Value<string>("scriptName");
            string fieldName = body.Value<string>("fieldName");
            JToken valueToken = body["value"];
            bool isNative = body.Value<bool?>("nativeScript") ?? false;

            if (string.IsNullOrWhiteSpace(scriptName) || string.IsNullOrWhiteSpace(fieldName))
                return BridgeResponse.Fail("scriptName and fieldName are required.", "INVALID_ARGUMENT");

            if (isNative)
            {
                string fieldTypeStr = body.Value<string>("fieldType") ?? "string";
                if (!TryBuildNativeFieldHolder(fieldTypeStr, valueToken, out ScriptComponentFieldHolder holder, out RglScriptFieldType rglType, out string err))
                {
                    return BridgeResponse.Fail(err, "INVALID_ARGUMENT");
                }
                entity.SetNativeScriptComponentVariable(scriptName, fieldName, ref holder, rglType);
                return BridgeResponse.Success(new
                {
                    entity = entity.Name,
                    scriptName = scriptName,
                    fieldName = fieldName,
                    nativeScript = true,
                    updated = true
                });
            }

            ScriptComponentBehavior target = null;
            foreach (ScriptComponentBehavior sc in entity.GetScriptComponents())
            {
                if (sc != null && (
                    string.Equals(sc.GetType().Name, scriptName, StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(sc.GetType().FullName, scriptName, StringComparison.OrdinalIgnoreCase)))
                {
                    target = sc;
                    break;
                }
            }

            if (target == null)
            {
                return BridgeResponse.Fail("Managed script component not found on entity: " + scriptName + ". If this is a C++ native script, pass nativeScript=true and fieldType.", "SCRIPT_NOT_FOUND");
            }

            const BindingFlags flags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
            FieldInfo fi = FindFieldInHierarchy(target.GetType(), fieldName, flags);
            if (fi == null)
            {
                return BridgeResponse.Fail("Field '" + fieldName + "' not found on script '" + scriptName + "'.", "FIELD_NOT_FOUND");
            }

            object converted = ConvertJsonTokenToType(valueToken, fi.FieldType);
            fi.SetValue(target, converted);

            // Notify editor callback just like the Scene Editor inspector does
            try
            {
                MethodInfo cb = target.GetType().GetMethod("OnEditorVariableChanged", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                cb?.Invoke(target, new object[] { fi.Name });
            }
            catch (Exception ex)
            {
                _log("OnEditorVariableChanged warning: " + ex.Message);
            }

            return BridgeResponse.Success(BuildDetail(entity, 0));
        }

        private BridgeResponse SelectEntity(JObject body)
        {
            Scene scene = GetActiveScene(out _);
            if (scene == null)
                return BridgeResponse.Fail("No active scene is currently open.", "NO_ACTIVE_SCENE");

            GameEntity entity = FindEntity(scene, body);
            if (entity == null)
                return BridgeResponse.Fail("Entity not found in active scene.", "ENTITY_NOT_FOUND");

            bool select = body.Value<bool?>("select") ?? true;
            bool zoom = body.Value<bool?>("zoom") ?? false;

            if (select) entity.SelectEntityOnEditor();
            else entity.DeselectEntityOnEditor();

            if (zoom)
            {
                MBEditor.ZoomToPosition(entity.GlobalPosition);
            }

            return BridgeResponse.Success(new
            {
                name = entity.Name,
                pointer = GetEntityPointerKey(entity),
                selected = entity.IsSelectedOnEditor(),
                position = Vec3Dto.FromVec3(entity.GlobalPosition)
            });
        }

        private BridgeResponse FocusCamera(JObject body)
        {
            Scene scene = GetActiveScene(out _);
            if (scene == null)
                return BridgeResponse.Fail("No active scene is currently open.", "NO_ACTIVE_SCENE");

            if (body["delta"] is JObject deltaObj)
            {
                Vec3 delta = ParseVec3(deltaObj, Vec3.Zero);
                MBEditor.ApplyDeltaToEditorCamera(delta);
                return BridgeResponse.Success(new
                {
                    action = "apply_delta",
                    delta = Vec3Dto.FromVec3(delta),
                    cameraPosition = Vec3Dto.FromVec3(scene.LastFinalRenderCameraPosition)
                });
            }

            Vec3 targetPos;
            if (body["position"] is JObject posObj)
            {
                targetPos = ParseVec3(posObj, Vec3.Zero);
            }
            else
            {
                GameEntity entity = FindEntity(scene, body);
                if (entity == null)
                    return BridgeResponse.Fail("Provide either 'position' or an entity identifier ('entityId'/'guid'/'name').", "INVALID_ARGUMENT");
                targetPos = entity.GlobalPosition;
            }

            MBEditor.ZoomToPosition(targetPos);
            return BridgeResponse.Success(new
            {
                action = "zoom_to_position",
                targetPosition = Vec3Dto.FromVec3(targetPos)
            });
        }

        private BridgeResponse GetTerrainHeight(JObject body)
        {
            Scene scene = GetActiveScene(out _);
            if (scene == null)
                return BridgeResponse.Fail("No active scene is currently open.", "NO_ACTIVE_SCENE");

            float x = body.Value<float?>("x") ?? 0f;
            float y = body.Value<float?>("y") ?? 0f;
            bool includeEntities = body.Value<bool?>("includeEntities") ?? true;

            Vec2 pos2d = new Vec2(x, y);
            float terrainHeight = 0f;
            Vec3 terrainNormal = Vec3.Up;
            try
            {
                scene.GetTerrainHeightAndNormal(pos2d, out terrainHeight, out terrainNormal);
            }
            catch
            {
                terrainHeight = scene.GetTerrainHeight(pos2d, true);
            }

            float groundHeight = terrainHeight;
            Vec3 groundNormal = terrainNormal;
            if (includeEntities)
            {
                try
                {
                    groundHeight = scene.GetGroundHeightAtPosition(new Vec3(x, y, terrainHeight + 500f, -1f), out groundNormal, BodyFlags.CommonCollisionExcludeFlags);
                }
                catch { }
            }

            return BridgeResponse.Success(new
            {
                x = x,
                y = y,
                terrainHeight = terrainHeight,
                terrainNormal = Vec3Dto.FromVec3(terrainNormal),
                groundHeight = groundHeight,
                groundNormal = Vec3Dto.FromVec3(groundNormal)
            });
        }

        private BridgeResponse QueryPrefabs(JObject body)
        {
            string checkName = body.Value<string>("prefabName");
            string tag = body.Value<string>("tag");

            bool? exists = null;
            if (!string.IsNullOrWhiteSpace(checkName))
            {
                exists = GameEntity.PrefabExists(checkName);
            }

            string[] byTag = null;
            if (!string.IsNullOrWhiteSpace(tag))
            {
                string raw = MBEditor.GetAllPrefabsAndChildWithTag(tag) ?? "";
                byTag = raw.Split(new[] { '\n', '\r', ',', ';' }, StringSplitOptions.RemoveEmptyEntries)
                           .Select(s => s.Trim())
                           .Where(s => s.Length > 0)
                           .Distinct()
                           .ToArray();
            }

            return BridgeResponse.Success(new
            {
                prefabName = checkName,
                exists = exists,
                tag = tag,
                prefabsWithTag = byTag
            });
        }

        private BridgeResponse SetEnvironment(JObject body)
        {
            Scene scene = GetActiveScene(out _);
            if (scene == null)
                return BridgeResponse.Fail("No active scene is currently open.", "NO_ACTIVE_SCENE");

            float? timeOfDay = body.Value<float?>("timeOfDay");
            if (timeOfDay.HasValue)
            {
                scene.TimeOfDay = timeOfDay.Value;
            }

            string atmosphereName = body.Value<string>("atmosphereName");
            if (!string.IsNullOrWhiteSpace(atmosphereName))
            {
                scene.SetAtmosphereWithName(atmosphereName);
            }

            float? winterFactor = body.Value<float?>("winterTimeFactor");
            if (winterFactor.HasValue)
            {
                scene.SetWinterTimeFactor(winterFactor.Value);
            }

            return BridgeResponse.Success(new
            {
                timeOfDay = scene.TimeOfDay,
                winterTimeFactor = scene.GetWinterTimeFactor(),
                isDayTime = scene.IsDayTime
            });
        }

        private BridgeResponse RefreshSceneTree()
        {
            MBEditor.UpdateSceneTree(true);
            return BridgeResponse.Success(new { refreshed = true });
        }

        private static MatrixFrame BuildMatrixFrameFromJson(JObject body, MatrixFrame baseFrame, Scene scene, bool snapToGround)
        {
            Vec3 origin = baseFrame.origin;
            Vec3 existingScale = baseFrame.rotation.GetScaleVector();
            if (existingScale.x <= 1e-6f) existingScale.x = 1f;
            if (existingScale.y <= 1e-6f) existingScale.y = 1f;
            if (existingScale.z <= 1e-6f) existingScale.z = 1f;

            Mat3 unitRot = baseFrame.rotation;
            unitRot.Orthonormalize();
            Vec3 euler = unitRot.GetEulerAngles();

            if (body["position"] is JObject posObj)
            {
                origin = ParseVec3(posObj, origin);
            }

            if (body["deltaPosition"] is JObject deltaObj)
            {
                Vec3 delta = ParseVec3(deltaObj, Vec3.Zero);
                origin = new Vec3(origin.x + delta.x, origin.y + delta.y, origin.z + delta.z, -1f);
            }

            if (snapToGround && scene != null)
            {
                float zOffset = body.Value<float?>("groundOffset") ?? 0f;
                try
                {
                    float gh = scene.GetGroundHeightAtPosition(new Vec3(origin.x, origin.y, origin.z + 200f, -1f), BodyFlags.CommonCollisionExcludeFlags);
                    origin.z = gh + zOffset;
                }
                catch
                {
                    float th = scene.GetTerrainHeight(new Vec2(origin.x, origin.y), true);
                    origin.z = th + zOffset;
                }
            }

            if (body["rotationEuler"] is JObject rotRadObj)
            {
                euler = ParseVec3(rotRadObj, euler);
            }
            else if (body["rotationDegrees"] is JObject rotDegObj)
            {
                Vec3 deg = ParseVec3(rotDegObj, new Vec3(euler.x / Deg2Rad, euler.y / Deg2Rad, euler.z / Deg2Rad, -1f));
                euler = new Vec3(deg.x * Deg2Rad, deg.y * Deg2Rad, deg.z * Deg2Rad, -1f);
            }

            Vec3 scale = existingScale;
            if (body["scale"] is JObject scaleObj)
            {
                scale = ParseVec3(scaleObj, existingScale);
            }
            else if (body["scale"] != null && (body["scale"].Type == JTokenType.Float || body["scale"].Type == JTokenType.Integer))
            {
                float u = body["scale"].Value<float>();
                scale = new Vec3(u, u, u, -1f);
            }

            Mat3 rot = Mat3.Identity;
            rot.ApplyEulerAngles(in euler);
            rot.ApplyScaleLocal(in scale);

            return new MatrixFrame(rot, origin);
        }

        private static Vec3 ParseVec3(JObject obj, Vec3 fallback)
        {
            float x = obj.Value<float?>("x") ?? fallback.x;
            float y = obj.Value<float?>("y") ?? fallback.y;
            float z = obj.Value<float?>("z") ?? fallback.z;
            return new Vec3(x, y, z, -1f);
        }

        private static FieldInfo FindFieldInHierarchy(Type t, string name, BindingFlags flags)
        {
            while (t != null && t != typeof(object))
            {
                FieldInfo fi = t.GetField(name, flags | BindingFlags.DeclaredOnly);
                if (fi != null) return fi;
                t = t.BaseType;
            }
            return null;
        }

        private static object ConvertJsonTokenToType(JToken token, Type targetType)
        {
            if (token == null || token.Type == JTokenType.Null)
            {
                return targetType.IsValueType ? Activator.CreateInstance(targetType) : null;
            }
            if (targetType == typeof(string)) return token.ToString();
            if (targetType == typeof(bool)) return token.Value<bool>();
            if (targetType == typeof(int)) return token.Value<int>();
            if (targetType == typeof(long)) return token.Value<long>();
            if (targetType == typeof(float)) return token.Value<float>();
            if (targetType == typeof(double)) return token.Value<double>();
            if (targetType.IsEnum) return Enum.Parse(targetType, token.ToString(), true);
            if (targetType == typeof(Vec3) && token is JObject jo) return ParseVec3(jo, Vec3.Zero);
            return Convert.ChangeType(token.ToObject<object>(), targetType, CultureInfo.InvariantCulture);
        }

        private static bool TryBuildNativeFieldHolder(
            string fieldTypeStr,
            JToken token,
            out ScriptComponentFieldHolder holder,
            out RglScriptFieldType rglType,
            out string error)
        {
            holder = new ScriptComponentFieldHolder();
            rglType = RglScriptFieldType.RglSftInvalid;
            error = null;

            switch (fieldTypeStr.ToLowerInvariant())
            {
                case "string":
                    rglType = RglScriptFieldType.RglSftString;
                    holder.s = token?.ToString() ?? "";
                    return true;
                case "bool":
                case "boolean":
                    rglType = RglScriptFieldType.RglSftBool;
                    holder.b = (token != null && token.Value<bool>()) ? 1 : 0;
                    return true;
                case "int":
                case "int32":
                    rglType = RglScriptFieldType.RglSftInt;
                    holder.i = token?.Value<int>() ?? 0;
                    return true;
                case "float":
                case "single":
                    rglType = RglScriptFieldType.RglSftFloat;
                    holder.f = token?.Value<float>() ?? 0f;
                    return true;
                case "double":
                    rglType = RglScriptFieldType.RglSftDouble;
                    holder.d = token?.Value<double>() ?? 0.0;
                    return true;
                case "vec3":
                    rglType = RglScriptFieldType.RglSftVec3;
                    holder.v3 = token is JObject jo ? ParseVec3(jo, Vec3.Zero) : Vec3.Zero;
                    return true;
                case "enum":
                    rglType = RglScriptFieldType.RglSftEnum;
                    holder.enumValue = token?.ToString() ?? "";
                    return true;
                default:
                    error = "Unsupported native fieldType: " + fieldTypeStr + ". Supported: string, bool, int, float, double, vec3, enum.";
                    return false;
            }
        }

        private static string SafeStr(Func<string> fn)
        {
            try { return fn() ?? ""; } catch { return ""; }
        }

        private static bool SafeBool(Func<bool> fn, bool fallback)
        {
            try { return fn(); } catch { return fallback; }
        }
    }
}
