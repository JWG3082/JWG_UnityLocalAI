using System;
using System.Collections.Generic;
using System.Linq;
using Newtonsoft.Json.Linq;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace LocalLLM.Editor.Mcp
{
    // Local typed tools: never execute model-authored C#, open/save scenes or edit assets.
    public static partial class CurrentSceneTools
    {
        static readonly string[] Mutations = { "current_scene_create", "current_scene_set_transform", "current_scene_set_parent", "current_scene_rename", "current_scene_set_active", "current_scene_delete" };
        /// <summary>sceneHandle이 필요한 씬 변경 도구(기본 6개 + 컴포넌트·머티리얼 지정·씬 저장).</summary>
        public static bool IsMutation(string name) => Array.IndexOf(Mutations, name) >= 0 || Array.IndexOf(ExtraMutations, name) >= 0;
        /// <summary>승인 없이 실행하는 조회 도구.</summary>
        public static bool IsReadOnly(string name) => name == "current_scene_get_info" || Array.IndexOf(ExtraReadOnly, name) >= 0;
        public static bool Handles(string name) => IsReadOnly(name) || IsMutation(name) || Array.IndexOf(AssetMutations, name) >= 0;
        static JObject Prop(string type, string description) => new JObject { ["type"] = type, ["description"] = description };
        static JObject Vector(string description) => new JObject { ["type"] = "array", ["items"] = new JObject { ["type"] = "number" }, ["minItems"] = 3, ["maxItems"] = 3, ["description"] = description };
        public static IEnumerable<McpTool> List()
        {
            yield return Tool("current_scene_get_info",
                "Read active scene handle and object IDs/paths. Call before editing. IDs are scoped to this scene. " +
                "Objects are listed root objects first; if truncated, call again with filter (part of an object name or path).",
                new JObject
                {
                    ["filter"] = Prop("string", "Optional. Only list objects whose name, hierarchy path, or attached component type name contains this text (case-insensitive). Each object lists its components (duplicates shown as 'Name x2')."),
                    ["maxObjects"] = Prop("integer", "Optional. Maximum objects to list."),
                });
            foreach (var name in Mutations)
            {
                var p = new JObject { ["sceneHandle"] = Prop("string", "Active scene handle returned by current_scene_get_info. Stale scene handles are rejected.") };
                var required = new JArray("sceneHandle");
                if (name == "current_scene_create")
                {
                    p["name"] = Prop("string", "New object name, without slash."); required.Add("name");
                    p["primitive"] = new JObject { ["type"] = "string", ["enum"] = new JArray("Empty", "Cube", "Sphere", "Capsule", "Cylinder", "Plane", "Quad"), ["default"] = "Empty", ["description"] = "Mesh primitive to create. Use Cube for a cube mesh. Omitted or Empty creates a GameObject WITHOUT a mesh." };
                    p["objectType"] = new JObject { ["type"] = "string", ["enum"] = new JArray("GameObject", "Camera", "DirectionalLight", "PointLight", "SpotLight"), ["default"] = "GameObject", ["description"] = "Optional Unity object type. Camera/light choices create real Unity components; primitive is ignored." };
                    p["parent"] = Prop("string", "Optional parent object ID or exact hierarchy path in active scene. Empty means scene root.");
                    p["position"] = Vector("World position [x,y,z], default [0,0,0].");
                    p["active"] = Prop("boolean", "Optional. false creates the object inactive. Default true.");
                }
                else { p["target"] = Prop("string", "Object ID or exact hierarchy path returned by current_scene_get_info, in active scene only."); required.Add("target"); }
                if (name == "current_scene_set_transform") { p["position"] = Vector("World position."); p["rotation"] = Vector("World Euler angles in degrees."); p["scale"] = Vector("Local scale."); }
                if (name == "current_scene_set_parent")
                {
                    p["target"] = Prop("string", "The CHILD: the object that MOVES under parent. ID or exact path from current_scene_get_info.");
                    p["parent"] = Prop("string", "The PARENT: the object that will contain target. ID or exact path; empty means scene root. World transform is preserved. " +
                        "Korean: 'A를 B의 부모로' / 'A는 B의 부모' => target=B, parent=A. 'A를 B의 자식으로' / 'A를 B 밑에' => target=A, parent=B.");
                }
                if (name == "current_scene_rename") { p["name"] = Prop("string", "New name without slash."); required.Add("name"); }
                if (name == "current_scene_set_active") { p["active"] = Prop("boolean", "Set active state."); required.Add("active"); }
                var description = "Modify objects in the active scene only; sceneHandle is mandatory. Supports Undo. Does not save the scene or change assets.";
                if (name == "current_scene_set_parent") description = "Make target a CHILD of parent (target moves; parent stays). " + description;
                if (name == "current_scene_create") description = "Create a new object. For a cube/sphere/etc. set primitive (e.g. Cube); without it the object has no mesh. " + description;
                yield return Tool(name, description, p, required);
            }
            foreach (var t in ExtraTools()) yield return t;
        }
        static McpTool Tool(string name, string description, JObject properties, JArray required = null) => new McpTool
        { Name = name, Description = description, InputSchema = new JObject { ["type"] = "object", ["properties"] = properties, ["required"] = required ?? new JArray(), ["additionalProperties"] = false } };
        public static JObject Execute(string name, JObject args, int infoMaxObjects = 30)
        {
            try
            {
                if (EditorApplication.isPlayingOrWillChangePlaymode) throw new InvalidOperationException("Exit Play Mode before editing scenes.");
                if (PrefabStageUtility.GetCurrentPrefabStage() != null) throw new InvalidOperationException("Prefab Mode is not supported. Return to the scene first.");
                return Result(ExecuteInScene(SceneManager.GetActiveScene(), name, args, infoMaxObjects), false);
            }
            catch (Exception e) { return Result(e.Message, true); }
        }
        internal static JObject Result(object value, bool error) => new JObject { ["isError"] = error, ["content"] = new JArray(new JObject { ["type"] = "text", ["text"] = value is string s ? s : JToken.FromObject(value).ToString() }) };
        static Transform[] Objects(Scene scene) => scene.GetRootGameObjects().SelectMany(g => g.GetComponentsInChildren<Transform>(true)).ToArray();
        // 루트부터 깊이 순(너비 우선). 새로 만든 루트 오브젝트가 수백 개의 본 뒤로 밀려 잘리지 않게 한다.
        static List<Transform> BreadthFirst(Scene scene)
        {
            var list = new List<Transform>();
            var queue = new Queue<Transform>(scene.GetRootGameObjects().Select(g => g.transform));
            while (queue.Count > 0)
            {
                var t = queue.Dequeue();
                list.Add(t);
                foreach (Transform c in t) queue.Enqueue(c);
            }
            return list;
        }
        static string PathOf(Transform t) => t.parent == null ? t.name : PathOf(t.parent) + "/" + t.name;
        static float R(float v) => (float)Math.Round(v, 3);
        // 0~360 오일러를 -180~180으로(요청한 -30이 330으로 보여 모델이 실패로 오해하지 않게).
        static float Wrap(float deg) => deg > 180f ? deg - 360f : deg;
        // 같은 타입이 여러 개 붙어 있으면 "ColorChanger x2"로 보여 중복을 바로 알 수 있게 한다.
        static string[] ComponentSummary(Transform t) => t.GetComponents<Component>()
            .Select(c => c == null ? "(Missing Script)" : c.GetType().Name)
            .GroupBy(n => n).Select(g => g.Count() > 1 ? g.Key + " x" + g.Count() : g.Key).ToArray();
        static bool HasComponentNamed(Transform t, string name) => t.GetComponents<Component>().Any(c => c != null && c.GetType().Name.IndexOf(name, StringComparison.OrdinalIgnoreCase) >= 0);
        static object Describe(Transform t) => new { id = t.gameObject.GetEntityId().ToString(), path = PathOf(t), position = new[] { R(t.position.x), R(t.position.y), R(t.position.z) }, active = t.gameObject.activeSelf, components = ComponentSummary(t) };
        static object Info(Scene scene, JObject a, int defaultMax)
        {
            var all = BreadthFirst(scene);
            var filter = ((string)a?["filter"])?.Trim();
            var matched = string.IsNullOrEmpty(filter) ? all
                : all.Where(t => PathOf(t).IndexOf(filter, StringComparison.OrdinalIgnoreCase) >= 0 || HasComponentNamed(t, filter.EndsWith(".cs", StringComparison.OrdinalIgnoreCase) ? filter.Substring(0, filter.Length - 3) : filter)).ToList();
            int max = a?["maxObjects"] != null && (a["maxObjects"].Type == JTokenType.Integer || a["maxObjects"].Type == JTokenType.Float)
                ? (int)a["maxObjects"] : defaultMax;
            max = Math.Max(1, Math.Min(max, Math.Max(1, defaultMax) * 4));
            bool truncated = matched.Count > max;
            return new
            {
                sceneHandle = scene.handle.ToString(),
                scene = scene.name,
                totalObjects = all.Count,
                filter = string.IsNullOrEmpty(filter) ? null : filter,
                matchedObjects = matched.Count,
                truncated,
                note = matched.Count == 0 && !string.IsNullOrEmpty(filter) ? "No object name/path or component type matches the filter. Try an object name (e.g. Sphere1) or omit filter." : truncated ? $"Only the first {max} matches are listed (root objects first). Call current_scene_get_info again with filter to find others." : null,
                objects = matched.Take(max).Select(Describe).ToArray(),
            };
        }
        static Transform Resolve(Scene scene, string value)
        {
            if (string.IsNullOrWhiteSpace(value)) throw new ArgumentException("An object ID or exact hierarchy path is required.");
            var matches = Objects(scene).Where(t => t.gameObject.GetEntityId().ToString() == value || PathOf(t) == value).ToArray();
            if (matches.Length != 1) throw new ArgumentException("Object is absent from the active scene or path is ambiguous. Use current_scene_get_info IDs.");
            return matches[0];
        }
        static Vector3 V(JToken t, Vector3 fallback)
        {
            if (t == null) return fallback;
            if (!(t is JArray a) || a.Count != 3) throw new ArgumentException("Expected exactly three numeric vector components.");
            var v = new Vector3((float)a[0], (float)a[1], (float)a[2]);
            if (float.IsNaN(v.x) || float.IsNaN(v.y) || float.IsNaN(v.z) || float.IsInfinity(v.x) || float.IsInfinity(v.y) || float.IsInfinity(v.z)) throw new ArgumentException("Vector values must be finite.");
            return v;
        }
        /// <summary>create에 primitive가 없을 때 이름으로 추론할지. McpStdioClient가 설정값(inferCreatePrimitiveFromName)으로 채운다.</summary>
        public static bool InferPrimitiveFromName = true;
        static readonly (string primitive, string[] words)[] s_primitiveWords =
        {
            ("Cube", new[] { "cube", "큐브", "상자", "박스" }), ("Sphere", new[] { "sphere", "스피어", "구체" }),
            ("Capsule", new[] { "capsule", "캡슐" }), ("Cylinder", new[] { "cylinder", "실린더", "원기둥" }),
            ("Plane", new[] { "plane", "평면", "바닥" }), ("Quad", new[] { "quad", "쿼드" }),
        };
        /// <summary>이름에 primitive 단어가 정확히 한 종류만 있으면 그 primitive. 없거나 여러 종류면 null.</summary>
        internal static string PrimitiveFromName(string name)
        {
            var hits = s_primitiveWords.Where(p => p.words.Any(w => (name ?? "").IndexOf(w, StringComparison.OrdinalIgnoreCase) >= 0)).Select(p => p.primitive).ToArray();
            return hits.Length == 1 ? hits[0] : null;
        }
        static string Name(JObject a)
        {
            var n = (string)a["name"];
            if (string.IsNullOrWhiteSpace(n) || n.Contains("/")) throw new ArgumentException("Name must be nonempty and cannot contain slash.");
            return n;
        }
        // Separate core allows tests in isolated preview scenes, without editing the user's scene.
        internal static object ExecuteInScene(Scene scene, string name, JObject a, int infoMaxObjects = 30)
        {
            if (!scene.IsValid() || !scene.isLoaded) throw new InvalidOperationException("No loaded active scene.");
            if (name == "current_scene_get_info") return Info(scene, a, infoMaxObjects);
            if (TryExecuteExtra(scene, name, a, out var extra)) return extra;
            if (!IsMutation(name)) throw new ArgumentException("Unknown current-scene tool.");
            if ((string)a["sceneHandle"] != scene.handle.ToString()) throw new InvalidOperationException("Active scene changed or sceneHandle is missing. Read current_scene_get_info again.");
            Transform target;
            if (name == "current_scene_create")
            {
                var n = Name(a); var position = V(a["position"], Vector3.zero);
                var parent = string.IsNullOrEmpty((string)a["parent"]) ? null : Resolve(scene, (string)a["parent"]);
                if (a["active"] != null && a["active"].Type != JTokenType.Boolean) throw new ArgumentException("active must be boolean.");
                var objectType = ((string)a["objectType"])?.Trim();
                if (!string.IsNullOrEmpty(objectType) && !new[] { "GameObject", "Camera", "DirectionalLight", "PointLight", "SpotLight" }.Contains(objectType, StringComparer.OrdinalIgnoreCase))
                    throw new ArgumentException("Invalid objectType. Use GameObject, Camera, DirectionalLight, PointLight or SpotLight.");
                bool typedObject = !string.IsNullOrEmpty(objectType) && !string.Equals(objectType, "GameObject", StringComparison.OrdinalIgnoreCase);
                var kind = typedObject ? "Empty" : ((string)a["primitive"])?.Trim();
                string inferred = null;
                bool omitted = string.IsNullOrEmpty(kind);
                if (omitted) { inferred = InferPrimitiveFromName ? PrimitiveFromName(n) : null; kind = inferred ?? "Empty"; }
                PrimitiveType primitive = default;
                if (!string.Equals(kind, "Empty", StringComparison.OrdinalIgnoreCase) &&
                    (!Enum.TryParse(kind, true, out primitive) || !Enum.IsDefined(typeof(PrimitiveType), primitive))) throw new ArgumentException("Invalid primitive.");
                // 같은 이름이 이미 있어도 생성은 하되 결과에 분명히 적는다(12-03 #8: 중복 생성 후 "이미 존재"라고 답함).
                int sameName = Objects(scene).Count(t => t.name == n);
                var go = string.Equals(kind, "Empty", StringComparison.OrdinalIgnoreCase) ? new GameObject(n) : GameObject.CreatePrimitive(primitive);
                go.name = n;
                if (typedObject)
                {
                    switch (objectType.ToLowerInvariant())
                    {
                        case "camera": go.AddComponent<Camera>(); break;
                        case "directionallight": go.AddComponent<Light>().type = LightType.Directional; break;
                        case "pointlight": go.AddComponent<Light>().type = LightType.Point; break;
                        case "spotlight": go.AddComponent<Light>().type = LightType.Spot; break;
                    }
                }
                SceneManager.MoveGameObjectToScene(go, scene);
                Undo.RegisterCreatedObjectUndo(go, "Local LLM Create");
                go.transform.SetParent(parent, true); go.transform.position = position; target = go.transform;
                if (a["active"] != null && !(bool)a["active"]) go.SetActive(false);
                EditorSceneManager.MarkSceneDirty(scene);
                return new { sceneHandle = scene.handle.ToString(), changed = Describe(target),
                    note = typedObject ? $"Created Unity {objectType} object." : inferred != null ? $"primitive was omitted; inferred {inferred} from the name." :
                           omitted ? "primitive was omitted: created an empty GameObject without a mesh." : null,
                    duplicateName = sameName > 0 ? $"A NEW object was created. {sameName} other object(s) named '{n}' already existed, so the scene now has {sameName + 1} objects with this name. Do not say it already existed." : null };
            }
            else
            {
                target = Resolve(scene, (string)a["target"]);
                switch (name)
                {
                    case "current_scene_set_transform":
                        // 모델이 이전 결과를 흉내 낸 인자(예: "changed")만 넣으면 아무것도 바뀌지 않는데도 성공으로 보이던 문제 방지.
                        var unknown = a.Properties().Select(p => p.Name).Where(k => k != "sceneHandle" && k != "target" && k != "position" && k != "rotation" && k != "scale").ToList();
                        if (unknown.Count > 0) throw new ArgumentException($"Unknown argument(s): {string.Join(", ", unknown)}. Use only position, rotation (Euler degrees), scale as [x,y,z] arrays.");
                        if (a["position"] == null && a["rotation"] == null && a["scale"] == null) throw new ArgumentException("Nothing to change: give at least one of position, rotation (Euler degrees), scale as [x,y,z].");
                        var pos = V(a["position"], target.position); var rot = V(a["rotation"], target.eulerAngles); var scale = V(a["scale"], target.localScale);
                        Undo.RecordObject(target, "Local LLM Transform"); target.position = pos; target.eulerAngles = rot; target.localScale = scale;
                        PrefabUtility.RecordPrefabInstancePropertyModifications(target);
                        EditorSceneManager.MarkSceneDirty(scene);
                        // 실제로 바꾼 항목만 결과에 넣는다. 안 바꾼 rotation:[0,0,0] 등을 보여 주면 작은 모델이 다음 호출 인자로 베낀다(12-04 로그).
                        var te = target.eulerAngles; var ts = target.localScale;
                        var tr = JObject.FromObject(new { sceneHandle = scene.handle.ToString(), changed = Describe(target) });
                        if (a["rotation"] != null) tr["rotation"] = new JArray(R(Wrap(te.x)), R(Wrap(te.y)), R(Wrap(te.z)));
                        if (a["scale"] != null) tr["scale"] = new JArray(R(ts.x), R(ts.y), R(ts.z));
                        tr["updated"] = new JArray(new[] { a["position"] != null ? "position" : null, a["rotation"] != null ? "rotation" : null, a["scale"] != null ? "scale" : null }.Where(x => x != null));
                        return tr;
                    case "current_scene_set_parent":
                        var parent = string.IsNullOrEmpty((string)a["parent"]) ? null : Resolve(scene, (string)a["parent"]);
                        if (parent == target || (parent != null && parent.IsChildOf(target))) throw new ArgumentException("Parent cycle is not allowed.");
                        Undo.SetTransformParent(target, parent, "Local LLM Parent");
                        EditorSceneManager.MarkSceneDirty(scene);
                        return new { sceneHandle = scene.handle.ToString(), changed = Describe(target),
                            relation = parent == null ? $"'{target.name}' is now a root object." : $"'{parent.name}' is the PARENT; '{target.name}' is its CHILD.",
                            parentActive = parent == null ? (bool?)null : parent.gameObject.activeInHierarchy };
                    case "current_scene_rename":
                        var n = Name(a); Undo.RecordObject(target.gameObject, "Local LLM Rename"); target.name = n; break;
                    case "current_scene_set_active":
                        if (a["active"]?.Type != JTokenType.Boolean) throw new ArgumentException("active must be boolean.");
                        Undo.RecordObject(target.gameObject, "Local LLM Active"); target.gameObject.SetActive((bool)a["active"]); break;
                    case "current_scene_delete":
                        Undo.DestroyObjectImmediate(target.gameObject); EditorSceneManager.MarkSceneDirty(scene); return new { deleted = true, sceneHandle = scene.handle.ToString() };
                }
                if (target != null) { PrefabUtility.RecordPrefabInstancePropertyModifications(target); PrefabUtility.RecordPrefabInstancePropertyModifications(target.gameObject); }
            }
            EditorSceneManager.MarkSceneDirty(scene);
            return new { sceneHandle = scene.handle.ToString(), changed = Describe(target) };
        }
    }
}




