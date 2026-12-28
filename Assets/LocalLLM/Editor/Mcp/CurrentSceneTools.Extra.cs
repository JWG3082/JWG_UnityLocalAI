using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using Newtonsoft.Json.Linq;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.SceneManagement;

namespace LocalLLM.Editor.Mcp
{
    // 컴포넌트·머티리얼·씬 저장 도구. 모두 정해진 동작만 하고 모델이 쓴 C#은 실행하지 않는다.
    public static partial class CurrentSceneTools
    {
        static readonly string[] ExtraReadOnly = { "current_scene_get_components", "material_get_properties" };
        static readonly string[] ExtraMutations = { "current_scene_add_component", "current_scene_remove_component", "current_scene_set_field", "current_scene_assign_material", "current_scene_save" };
        static readonly string[] AssetMutations = { "material_set_property", "material_create" };

        /// <summary>설정 플래그로 끌 수 있는 도구 묶음.</summary>
        public static bool IsSceneSave(string name) => name == "current_scene_save";
        public static bool IsMaterialEdit(string name) => name == "material_set_property" || name == "material_create" || name == "current_scene_assign_material";
        public static bool IsComponentEdit(string name) => name == "current_scene_add_component" || name == "current_scene_remove_component" || name == "current_scene_set_field";

        /// <summary>get_components / material_get_properties 가 한 번에 보여줄 속성 수.</summary>
        public static int MaxListedProperties = 40;
        public static int MaxEditedArrayElements = 256;

        static JObject Obj(params (string k, JToken v)[] items) { var o = new JObject(); foreach (var (k, v) in items) o[k] = v; return o; }
        static JObject Handle() => Prop("string", "Active scene handle returned by current_scene_get_info.");
        static JObject Target() => Prop("string", "Object ID or exact hierarchy path from current_scene_get_info.");
        static JObject AnyValue(string d) => new JObject { ["description"] = d };

        static IEnumerable<McpTool> ExtraTools()
        {
            yield return Tool("current_scene_get_components",
                "Read components of one object in the active scene. Without component: lists component types (and renderer material asset paths). " +
                "With component: lists serialized Inspector fields for current_scene_set_field. Optional field selects an exact nested field or array/list and lists its children. For a Transform rotation query, expand field m_LocalRotation and read its child values. Unity stores this as a quaternion; convert it to Inspector Euler degrees before answering (for example, (0, 0.382683456, 0, 0.9238795) is approximately (0, 45, 0) degrees). Do not report the quaternion as the Inspector rotation or infer the current rotation from an earlier request.",
                Obj(("target", Target()), ("component", Prop("string", "Optional component type name, e.g. Rigidbody or HelloLogger.")),
                    ("index", Prop("integer", "Optional, which one when the object has several components of that type (0-based).")),
                    ("field", Prop("string", "Optional exact field path to expand, e.g. colors or colors.Array.data[0]."))),
                new JArray("target"));
            yield return Tool("current_scene_add_component",
                "Ensure a component exists on an object in the active scene (Undo supported). Already present returns changed=false; no duplicate is added by default. " +
                "For an existing user script, call this tool with its class name, .cs filename, or exact Assets/ path. A newly saved script becomes available only after Unity finishes compiling.",
                Obj(("sceneHandle", Handle()), ("target", Target()), ("type", Prop("string", "Component class name, full type name, script filename (HelloTest.cs), or exact Assets/ script path.")),
                    ("allowDuplicate", Prop("boolean", "Optional, default false. Use true only when the user explicitly requested an additional same-type instance and Unity permits duplicates."))),
                new JArray("sceneHandle", "target", "type"));
            yield return Tool("current_scene_remove_component",
                "Remove a component from an object in the active scene (Undo supported). Transform cannot be removed; components required by others are refused.",
                Obj(("sceneHandle", Handle()), ("target", Target()), ("type", Prop("string", "Component class name.")),
                    ("index", Prop("integer", "Optional, which one when several exist (0-based)."))),
                new JArray("sceneHandle", "target", "type"));
            yield return Tool("current_scene_set_field",
                "Set one serialized field of a component in the active scene (Undo supported). Use current_scene_get_components with component first to get exact field paths. " +
                "value: number, bool, string, enum name, vector/color, object ID/path or Assets/ path reference, null to clear a reference; JSON array replaces an array/list, JSON object updates named children of a nested serialized struct. Read exact paths first.",
                Obj(("sceneHandle", Handle()), ("target", Target()), ("component", Prop("string", "Component class name.")),
                    ("index", Prop("integer", "Optional component index (0-based).")),
                    ("field", Prop("string", "Serialized field path from current_scene_get_components, e.g. m_Mass or speed.")),
                    ("value", AnyValue("New value."))),
                new JArray("sceneHandle", "target", "component", "field", "value"));
            yield return Tool("current_scene_assign_material",
                "Assign a material asset (.mat under Assets/) to a Renderer on an object in the active scene (Undo supported).",
                Obj(("sceneHandle", Handle()), ("target", Target()), ("material", Prop("string", "Material asset path, e.g. Assets/Materials/Red.mat.")),
                    ("slot", Prop("integer", "Material slot, default 0."))),
                new JArray("sceneHandle", "target", "material"));
            yield return Tool("current_scene_save",
                "Save the active scene to its existing file. Untitled scenes are refused.",
                Obj(("sceneHandle", Handle())), new JArray("sceneHandle"));
            yield return Tool("material_get_properties",
                "Read shader properties of a material asset (.mat under Assets/): name, type, current value. Use filter for shaders with many properties.",
                Obj(("material", Prop("string", "Material asset path.")), ("filter", Prop("string", "Optional text the property name or description must contain, e.g. Color."))),
                new JArray("material"));
            yield return Tool("material_set_property",
                "Change one shader property of a material asset (.mat under Assets/). Saved to disk immediately; Undo supported in this session. " +
                "value: [r,g,b,a] or \"#RRGGBB\" for Color, number for Float/Range/Int, [x,y,z,w] for Vector, Assets/ texture path or null for Texture.",
                Obj(("material", Prop("string", "Material asset path.")), ("property", Prop("string", "Shader property name, e.g. _BaseColor.")), ("value", AnyValue("New value."))),
                new JArray("material", "property", "value"));
            yield return Tool("material_create",
                "Create a new material asset (.mat) under Assets/. Existing files are never overwritten. Default shader is the project's default (URP Lit). " +
                "Use this before coloring primitives: built-in default materials cannot be edited.",
                Obj(("path", Prop("string", "New asset path ending with .mat, e.g. Assets/LocalLLM/Generated/Red.mat.")),
                    ("shader", Prop("string", "Optional shader name, e.g. Universal Render Pipeline/Lit.")),
                    ("color", AnyValue("Optional main color: [r,g,b,a] (0-1) or \"#RRGGBB\"."))),
                new JArray("path"));
        }

        static bool TryExecuteExtra(Scene scene, string name, JObject a, out object result)
        {
            result = null;
            if (Array.IndexOf(ExtraReadOnly, name) < 0 && Array.IndexOf(ExtraMutations, name) < 0 && Array.IndexOf(AssetMutations, name) < 0) return false;
            if (Array.IndexOf(ExtraMutations, name) >= 0 && (string)a["sceneHandle"] != scene.handle.ToString())
                throw new InvalidOperationException("Active scene changed or sceneHandle is missing. Read current_scene_get_info again.");
            switch (name)
            {
                case "current_scene_get_components": result = GetComponents(scene, a); break;
                case "current_scene_add_component": result = AddComponent(scene, a); break;
                case "current_scene_remove_component": result = RemoveComponent(scene, a); break;
                case "current_scene_set_field": result = SetField(scene, a); break;
                case "current_scene_assign_material": result = AssignMaterial(scene, a); break;
                case "current_scene_save": result = SaveScene(scene); break;
                case "material_get_properties": result = MaterialProperties(a); break;
                case "material_set_property": result = MaterialSet(a); break;
                case "material_create": result = MaterialCreate(a); break;
            }
            return true;
        }

        // ---------------- components ----------------

        static Type FindComponentType(string name)
        {
            if (string.IsNullOrWhiteSpace(name)) throw new ArgumentException("Component type name is required.");
            name = name.Trim().Replace('\\', '/');
            if (name.EndsWith(".cs", StringComparison.OrdinalIgnoreCase))
            {
                string path = name;
                if (!name.Contains("/"))
                {
                    var matches = AssetDatabase.FindAssets(Path.GetFileNameWithoutExtension(name) + " t:MonoScript", new[] { "Assets" })
                        .Select(AssetDatabase.GUIDToAssetPath)
                        .Where(p => string.Equals(Path.GetFileName(p), name, StringComparison.OrdinalIgnoreCase)).ToArray();
                    if (matches.Length > 1)
                        throw new ArgumentException("Ambiguous script filename. Use an exact Assets/ path: " + string.Join(", ", matches));
                    if (matches.Length == 0) throw new ArgumentException("Script asset not found: " + name);
                    path = matches[0];
                }
                if (!path.StartsWith("Assets/", StringComparison.Ordinal) || path.Split('/').Any(part => part == ".." || part == "."))
                    throw new ArgumentException("Script path must be an exact path under Assets/.");
                var script = AssetDatabase.LoadAssetAtPath<MonoScript>(path);
                if (script == null) throw new ArgumentException("Script asset not found: " + path);
                var scriptType = script.GetClass();
                if (scriptType == null)
                    throw new ArgumentException("Script has no compiled class. Check compilation errors and matching file/class names: " + path);
                if (!typeof(MonoBehaviour).IsAssignableFrom(scriptType) || scriptType.IsAbstract || scriptType.ContainsGenericParameters)
                    throw new ArgumentException("Script must define a concrete, non-generic MonoBehaviour: " + path);
                return scriptType;
            }
            var all = TypeCache.GetTypesDerivedFrom<Component>().Where(t => !t.IsAbstract && !t.IsGenericType).ToList();
            var hits = all.Where(t => t.FullName == name || t.Name == name).ToList();
            if (hits.Count == 0) hits = all.Where(t => string.Equals(t.Name, name, StringComparison.OrdinalIgnoreCase) || string.Equals(t.FullName, name, StringComparison.OrdinalIgnoreCase)).ToList();
            if (hits.Count == 1) return hits[0];
            if (hits.Count > 1)
            {
                var engine = hits.Where(t => t.Namespace == "UnityEngine").ToList();
                if (engine.Count == 1) return engine[0];
                throw new ArgumentException("Ambiguous component type. Use a full name: " + string.Join(", ", hits.Select(t => t.FullName).Take(8)));
            }
            throw new ArgumentException($"Component type '{name}' not found. If it is a newly saved script, wait until Unity finishes compiling.");
        }

        static Component FindComponent(Transform t, string typeName, JToken index)
        {
            var type = FindComponentType(typeName);
            var list = t.GetComponents(type);
            if (list.Length == 0) throw new ArgumentException($"'{PathOf(t)}' has no {type.Name} component.");
            int i = index != null && index.Type == JTokenType.Integer ? (int)index : 0;
            if (i < 0 || i >= list.Length) throw new ArgumentException($"index out of range: {type.Name} count is {list.Length}.");
            return list[i];
        }

        static object GetComponents(Scene scene, JObject a)
        {
            var t = Resolve(scene, (string)a["target"]);
            if (string.IsNullOrWhiteSpace((string)a["component"]))
            {
                var comps = t.GetComponents<Component>();
                return new
                {
                    target = PathOf(t),
                    components = comps.Select(c => c == null ? "(Missing Script)" : c.GetType().Name + (c is Behaviour b && !b.enabled ? " (disabled)" : "")).ToArray(),
                    materials = t.TryGetComponent<Renderer>(out var r) ? r.sharedMaterials.Select(m => m == null ? "(none)" : (AssetDatabase.GetAssetPath(m) is string p && p.Length > 0 ? p : m.name + " (built-in, read-only)")).ToArray() : null,
                };
            }
            var comp = FindComponent(t, (string)a["component"], a["index"]);
            var so = new SerializedObject(comp);
            var selectedPath = ((string)a["field"])?.Trim();
            var selected = string.IsNullOrEmpty(selectedPath) ? null : so.FindProperty(selectedPath);
            if (!string.IsNullOrEmpty(selectedPath) && selected == null)
                throw new ArgumentException("Inspector field not found: " + selectedPath);
            var fields = new List<object>();
            bool more = false;
            if (selected != null)
            {
                if (selected.propertyPath == "m_Script") throw new ArgumentException("m_Script is not editable.");
                fields.Add(DescribeField(selected));
                var it = selected.Copy();
                var end = selected.GetEndProperty();
                while (it.NextVisible(true) && !SerializedProperty.EqualContents(it, end))
                {
                    if (fields.Count >= MaxListedProperties) { more = true; break; }
                    fields.Add(DescribeField(it));
                }
            }
            else
            {
                var it = so.GetIterator();
                for (bool enter = true; it.NextVisible(enter); enter = false)
                {
                    if (it.propertyPath == "m_Script") continue;
                    if (fields.Count >= MaxListedProperties) { more = true; break; }
                    fields.Add(DescribeField(it));
                }
            }
            if (comp is Transform transform)
                return new { target = PathOf(t), component = comp.GetType().FullName, inspectorEulerRotation = new[] { R(transform.eulerAngles.x), R(transform.eulerAngles.y), R(transform.eulerAngles.z) }, rotationDisplay = "Inspector Euler degrees", fields, truncated = more };
            return new { target = PathOf(t), component = comp.GetType().FullName, fields, truncated = more };
        }

        static object DescribeField(SerializedProperty p) => new
        {
            field = p.propertyPath, type = p.propertyType.ToString(), value = Show(p),
            isArray = p.isArray && p.propertyType != SerializedPropertyType.String,
            arraySize = p.isArray && p.propertyType != SerializedPropertyType.String ? (int?)p.arraySize : null,
            hasChildren = p.hasVisibleChildren
        };

        static string Show(SerializedProperty p)
        {
            switch (p.propertyType)
            {
                case SerializedPropertyType.Integer: return p.longValue.ToString(CultureInfo.InvariantCulture);
                case SerializedPropertyType.Boolean: return p.boolValue ? "true" : "false";
                case SerializedPropertyType.Float: return p.type == "float" ? p.floatValue.ToString("R", CultureInfo.InvariantCulture) : p.doubleValue.ToString("R", CultureInfo.InvariantCulture);
                case SerializedPropertyType.String: return p.stringValue;
                case SerializedPropertyType.Enum: return p.enumValueIndex >= 0 && p.enumValueIndex < p.enumNames.Length ? p.enumNames[p.enumValueIndex] : p.intValue.ToString();
                case SerializedPropertyType.Color: return "[" + string.Join(",", new[] { p.colorValue.r, p.colorValue.g, p.colorValue.b, p.colorValue.a }.Select(R)) + "]";
                case SerializedPropertyType.Vector2: return $"[{R(p.vector2Value.x)},{R(p.vector2Value.y)}]";
                case SerializedPropertyType.Vector3: return $"[{R(p.vector3Value.x)},{R(p.vector3Value.y)},{R(p.vector3Value.z)}]";
                case SerializedPropertyType.Vector4: return $"[{R(p.vector4Value.x)},{R(p.vector4Value.y)},{R(p.vector4Value.z)},{R(p.vector4Value.w)}]";
                case SerializedPropertyType.ObjectReference:
                    var o = p.objectReferenceValue;
                    if (o == null) return "null";
                    var path = AssetDatabase.GetAssetPath(o);
                    return path.Length > 0 ? path : o is Component c ? PathOf(c.transform) + " (" + o.GetType().Name + ")" : o is GameObject g ? PathOf(g.transform) : o.name;
                default: return p.isArray ? $"(array/list, {p.arraySize} items; query this field to inspect children, set with a JSON array)" : p.hasVisibleChildren ? "(nested fields; query this field to inspect children)" : "(not editable here)";
            }
        }

        static object AddComponent(Scene scene, JObject a)
        {
            var t = Resolve(scene, (string)a["target"]);
            var type = FindComponentType((string)a["type"]);
            if (type == typeof(Transform) || typeof(Transform).IsAssignableFrom(type)) throw new ArgumentException("Transform cannot be added.");
            if (t.GetComponent(type) != null && !((bool?)a["allowDuplicate"] ?? false))
                return new { sceneHandle = scene.handle.ToString(), target = PathOf(t), component = type.FullName,
                    changed = false, alreadyPresent = true, count = t.GetComponents(type).Length };
            if (t.GetComponent(type) != null && Attribute.IsDefined(type, typeof(DisallowMultipleComponent), true))
                throw new InvalidOperationException(type.Name + " does not allow duplicate components.");
            var c = Undo.AddComponent(t.gameObject, type);
            if (c == null) throw new InvalidOperationException($"Unity refused to add {type.Name} (e.g. DisallowMultipleComponent or an incompatible component).");
            EditorSceneManager.MarkSceneDirty(scene);
            return new { sceneHandle = scene.handle.ToString(), target = PathOf(t), added = type.FullName, changed = true, components = t.GetComponents<Component>().Select(x => x == null ? "(Missing Script)" : x.GetType().Name).ToArray() };
        }

        static object RemoveComponent(Scene scene, JObject a)
        {
            var t = Resolve(scene, (string)a["target"]);
            var requestedType = FindComponentType((string)a["type"]);
            if (t.GetComponents(requestedType).Length == 0)
                return new { sceneHandle = scene.handle.ToString(), target = PathOf(t), component = requestedType.FullName,
                    changed = false, alreadyAbsent = true, remainingOfType = 0 };
            var comp = FindComponent(t, (string)a["type"], a["index"]);
            int countBefore = t.GetComponents(comp.GetType()).Length;
            if (comp is Transform) throw new ArgumentException("Transform cannot be removed.");
            var type = comp.GetType();
            // 다른 컴포넌트의 [RequireComponent]가 이 타입을 요구하고, 같은 타입이 하나뿐이면 거절
            if (t.GetComponents(type).Length == 1)
                foreach (var other in t.GetComponents<Component>())
                {
                    if (other == null || other == comp) continue;
                    foreach (RequireComponent req in other.GetType().GetCustomAttributes(typeof(RequireComponent), true))
                        foreach (var rt in new[] { req.m_Type0, req.m_Type1, req.m_Type2 })
                            if (rt != null && rt.IsAssignableFrom(type))
                                throw new InvalidOperationException($"{other.GetType().Name} requires {type.Name}. Remove {other.GetType().Name} first.");
                }
            Undo.DestroyObjectImmediate(comp);
            if (comp != null) throw new InvalidOperationException($"Unity refused to remove {type.Name}.");
            EditorSceneManager.MarkSceneDirty(scene);
            return new { sceneHandle = scene.handle.ToString(), target = PathOf(t), removed = type.FullName, changed = true, remainingOfType = countBefore - 1, note = countBefore > 1 ? "Same-type duplicates existed; removed only one (index " + (a["index"] ?? 0) + ")." : null };
        }

        static object SetField(Scene scene, JObject a)
        {
            var t = Resolve(scene, (string)a["target"]);
            var comp = FindComponent(t, (string)a["component"], a["index"]);
            var so = new SerializedObject(comp);
            var fieldName = ((string)a["field"])?.Trim();
            if (string.IsNullOrEmpty(fieldName)) throw new ArgumentException("field is required.");
            var p = so.FindProperty(fieldName) ?? so.FindProperty("m_" + char.ToUpperInvariant(fieldName[0]) + fieldName.Substring(1));
            if (p == null) throw new ArgumentException($"Field '{fieldName}' not found on {comp.GetType().Name}. Call current_scene_get_components with component to see field paths.");
            if (p.propertyPath == "m_Script") throw new ArgumentException("m_Script cannot be changed.");
            var previous = Show(p);
            Assign(p, a["value"], scene);
            bool changed = so.ApplyModifiedProperties();   // Undo 기록 포함
            EditorSceneManager.MarkSceneDirty(scene);
            return new { sceneHandle = scene.handle.ToString(), target = PathOf(t), component = comp.GetType().Name, field = p.propertyPath, previous, changed, value = Show(so.FindProperty(p.propertyPath)) };
        }

        static void Assign(SerializedProperty p, JToken v, Scene scene)
        {
            if (p.isArray && p.propertyType != SerializedPropertyType.String)
            {
                if (!(v is JArray items)) throw new ArgumentException("Array/list value must be a JSON array.");
                if (items.Count > MaxEditedArrayElements)
                    throw new ArgumentException($"Array/list exceeds maxEditedArrayElements ({MaxEditedArrayElements}).");
                p.arraySize = items.Count;
                for (int i = 0; i < items.Count; i++) Assign(p.GetArrayElementAtIndex(i), items[i], scene);
                return;
            }
            if (p.propertyType == SerializedPropertyType.Generic && v is JObject members)
            {
                foreach (var member in members.Properties())
                {
                    var child = p.FindPropertyRelative(member.Name);
                    if (child == null) throw new ArgumentException("Nested field not found: " + p.propertyPath + "." + member.Name);
                    Assign(child, member.Value, scene);
                }
                return;
            }
            switch (p.propertyType)
            {
                case SerializedPropertyType.Integer: p.longValue = Num<long>(v); break;
                case SerializedPropertyType.Boolean:
                    if (v?.Type != JTokenType.Boolean) throw new ArgumentException("Expected true or false.");
                    p.boolValue = (bool)v; break;
                case SerializedPropertyType.Float: p.doubleValue = Num<double>(v); break;
                case SerializedPropertyType.String: p.stringValue = v?.Type == JTokenType.Null ? "" : (string)v; break;
                case SerializedPropertyType.Enum:
                    if (v?.Type == JTokenType.Integer) { p.intValue = (int)v; break; }
                    var s = (string)v;
                    int idx = Array.FindIndex(p.enumNames, n => string.Equals(n, s, StringComparison.OrdinalIgnoreCase));
                    if (idx < 0) idx = Array.FindIndex(p.enumDisplayNames, n => string.Equals(n, s, StringComparison.OrdinalIgnoreCase));
                    if (idx < 0) throw new ArgumentException("Enum value must be one of: " + string.Join(", ", p.enumNames));
                    p.enumValueIndex = idx; break;
                case SerializedPropertyType.Color: p.colorValue = ToColor(v); break;
                case SerializedPropertyType.Vector2: { var f = Floats(v, 2); p.vector2Value = new Vector2(f[0], f[1]); break; }
                case SerializedPropertyType.Vector3: { var f = Floats(v, 3); p.vector3Value = new Vector3(f[0], f[1], f[2]); break; }
                case SerializedPropertyType.Vector4: { var f = Floats(v, 4); p.vector4Value = new Vector4(f[0], f[1], f[2], f[3]); break; }
                case SerializedPropertyType.ObjectReference: AssignReference(p, v, scene); break;
                default: throw new ArgumentException($"Field type {p.propertyType} cannot be set with this tool.");
            }
        }

        static void AssignReference(SerializedProperty p, JToken v, Scene scene)
        {
            if (v == null || v.Type == JTokenType.Null || (string)v == "") { p.objectReferenceValue = null; return; }
            var s = ((string)v).Trim();
            var candidates = new List<UnityEngine.Object>();
            if (s.StartsWith("Assets/", StringComparison.Ordinal))
            {
                var main = AssetDatabase.LoadMainAssetAtPath(s);
                if (main == null) throw new ArgumentException($"Asset not found: {s}");
                candidates.Add(main);
                candidates.AddRange(AssetDatabase.LoadAllAssetsAtPath(s).Where(x => x != main));
            }
            else
            {
                var t = Resolve(scene, s);
                candidates.Add(t.gameObject);
                candidates.AddRange(t.GetComponents<Component>().Where(c => c != null));
            }
            foreach (var c in candidates)
            {
                p.objectReferenceValue = c;
                if (p.objectReferenceValue == c) return;   // Unity가 타입이 안 맞는 참조는 받아들이지 않는다
            }
            p.objectReferenceValue = null;
            throw new ArgumentException($"'{s}' has no object of the type this field needs.");
        }

        static T Num<T>(JToken v)
        {
            if (v == null || (v.Type != JTokenType.Integer && v.Type != JTokenType.Float))
            {
                if (v?.Type == JTokenType.String && double.TryParse((string)v, NumberStyles.Float, CultureInfo.InvariantCulture, out var d)) return (T)Convert.ChangeType(d, typeof(T));
                throw new ArgumentException("Expected a number.");
            }
            var x = v.ToObject<double>();
            if (double.IsNaN(x) || double.IsInfinity(x)) throw new ArgumentException("Number must be finite.");
            return (T)Convert.ChangeType(typeof(T) == typeof(long) ? Math.Round(x) : x, typeof(T));
        }

        /// <summary>작은 모델은 배열을 "[2,1,0]" 문자열로 보내기도 한다(12-07 로그). JSON 배열 모양이면 배열로 읽는다.</summary>
        static JToken UnquoteArray(JToken v)
        {
            if (v?.Type != JTokenType.String) return v;
            var s = ((string)v).Trim();
            if (!s.StartsWith("[") || !s.EndsWith("]")) return v;
            try { return JArray.Parse(s); } catch (Newtonsoft.Json.JsonException) { return v; }
        }

        static float[] Floats(JToken v, int n)
        {
            v = UnquoteArray(v);
            if (!(v is JArray arr) || arr.Count != n) throw new ArgumentException($"Expected an array of {n} numbers.");
            return arr.Select(x => (float)Num<double>(x)).ToArray();
        }

        static Color ToColor(JToken v)
        {
            v = UnquoteArray(v);
            if (v?.Type == JTokenType.String)
            {
                if (ColorUtility.TryParseHtmlString(((string)v).Trim(), out var c)) return c;
                throw new ArgumentException("Color string must be like #FF0000 or a color name (red, blue...).");
            }
            if (v is JArray arr && (arr.Count == 3 || arr.Count == 4))
            {
                var f = arr.Select(x => (float)Num<double>(x)).ToArray();
                if (f.Any(x => x > 1f)) f = f.Select(x => x / 255f).ToArray();   // 0~255로 준 경우
                return new Color(f[0], f[1], f[2], f.Length == 4 ? f[3] : 1f);
            }
            throw new ArgumentException("Color must be [r,g,b] / [r,g,b,a] (0-1) or \"#RRGGBB\".");
        }

        // ---------------- materials ----------------

        static Material LoadEditableMaterial(string path)
        {
            path = (path ?? "").Trim().Replace('\\', '/');
            if (!path.StartsWith("Assets/", StringComparison.Ordinal) || !path.EndsWith(".mat", StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException("material must be a .mat asset path under Assets/ (materials inside models or built-in materials are read-only; create one with material_create).");
            var m = AssetDatabase.LoadAssetAtPath<Material>(path);
            if (m == null) throw new ArgumentException($"Material not found: {path}");
            return m;
        }

        static object MaterialProperties(JObject a)
        {
            var m = LoadEditableMaterial((string)a["material"]);
            var filter = ((string)a["filter"])?.Trim();
            var sh = m.shader;
            var list = new List<object>();
            int matched = 0;
            for (int i = 0; i < sh.GetPropertyCount(); i++)
            {
                if ((sh.GetPropertyFlags(i) & ShaderPropertyFlags.HideInInspector) != 0) continue;
                var n = sh.GetPropertyName(i); var desc = sh.GetPropertyDescription(i);
                if (!string.IsNullOrEmpty(filter) && n.IndexOf(filter, StringComparison.OrdinalIgnoreCase) < 0 && desc.IndexOf(filter, StringComparison.OrdinalIgnoreCase) < 0) continue;
                matched++;
                if (list.Count >= MaxListedProperties) continue;
                var type = sh.GetPropertyType(i);
                string value;
                switch (type)
                {
                    case ShaderPropertyType.Color: var c = m.GetColor(n); value = $"[{R(c.r)},{R(c.g)},{R(c.b)},{R(c.a)}]"; break;
                    case ShaderPropertyType.Vector: var v = m.GetVector(n); value = $"[{R(v.x)},{R(v.y)},{R(v.z)},{R(v.w)}]"; break;
                    case ShaderPropertyType.Float: case ShaderPropertyType.Range: value = R(m.GetFloat(n)).ToString(CultureInfo.InvariantCulture); break;
                    case ShaderPropertyType.Int: value = m.GetInteger(n).ToString(); break;
                    case ShaderPropertyType.Texture: var tex = m.GetTexture(n); value = tex == null ? "null" : AssetDatabase.GetAssetPath(tex); break;
                    default: value = "?"; break;
                }
                list.Add(new { property = n, description = desc, type = type.ToString(), value });
            }
            return new { material = AssetDatabase.GetAssetPath(m), shader = sh.name, matchedProperties = matched, properties = list,
                note = matched > list.Count ? $"Only the first {list.Count} are listed. Call again with filter." : null };
        }

        static object MaterialSet(JObject a)
        {
            var m = LoadEditableMaterial((string)a["material"]);
            var n = ((string)a["property"])?.Trim();
            var sh = m.shader;
            int i = string.IsNullOrEmpty(n) ? -1 : sh.FindPropertyIndex(n);
            if (i < 0) throw new ArgumentException($"Shader '{sh.name}' has no property '{n}'. Use material_get_properties.");
            var v = a["value"];
            Undo.RecordObject(m, "Local LLM Material");
            switch (sh.GetPropertyType(i))
            {
                case ShaderPropertyType.Color: m.SetColor(n, ToColor(v)); break;
                case ShaderPropertyType.Vector: { var f = Floats(v, 4); m.SetVector(n, new Vector4(f[0], f[1], f[2], f[3])); break; }
                case ShaderPropertyType.Float: case ShaderPropertyType.Range: m.SetFloat(n, (float)Num<double>(v)); break;
                case ShaderPropertyType.Int: m.SetInteger(n, (int)Num<long>(v)); break;
                case ShaderPropertyType.Texture:
                    if (v == null || v.Type == JTokenType.Null || (string)v == "") { m.SetTexture(n, null); break; }
                    var tex = AssetDatabase.LoadAssetAtPath<Texture>(((string)v).Trim());
                    if (tex == null) throw new ArgumentException($"Texture not found: {v}");
                    m.SetTexture(n, tex); break;
                default: throw new ArgumentException("Unsupported property type.");
            }
            EditorUtility.SetDirty(m);
            AssetDatabase.SaveAssetIfDirty(m);
            return new { material = AssetDatabase.GetAssetPath(m), property = n, saved = true };
        }

        static object MaterialCreate(JObject a)
        {
            var path = ((string)a["path"] ?? "").Trim().Replace('\\', '/');
            if (!path.StartsWith("Assets/", StringComparison.Ordinal) || !path.EndsWith(".mat", StringComparison.OrdinalIgnoreCase) || path.Contains(".."))
                throw new ArgumentException("path must be under Assets/ and end with .mat.");
            if (File.Exists(path)) throw new InvalidOperationException($"Already exists (never overwritten): {path}");
            Shader shader;
            var shaderName = ((string)a["shader"])?.Trim();
            if (!string.IsNullOrEmpty(shaderName))
            {
                shader = Shader.Find(shaderName);
                if (shader == null) throw new ArgumentException($"Shader not found: {shaderName}");
            }
            else
            {
                // Quality settings can override the Graphics settings pipeline.
                var pipeline = GraphicsSettings.currentRenderPipeline;
                shader = pipeline != null && pipeline.defaultMaterial != null
                    ? pipeline.defaultMaterial.shader
                    : Shader.Find(pipeline != null ? "Universal Render Pipeline/Lit" : "Standard");
                if (shader == null) throw new InvalidOperationException("The active render pipeline has no available default shader.");
            }
            var m = new Material(shader);
            if (a["color"] != null && a["color"].Type != JTokenType.Null) m.color = ToColor(a["color"]);
            EnsureFolder(Path.GetDirectoryName(path).Replace('\\', '/'));
            AssetDatabase.CreateAsset(m, path);
            AssetDatabase.SaveAssets();
            return new { created = path, shader = shader.name, color = a["color"] != null ? $"[{R(m.color.r)},{R(m.color.g)},{R(m.color.b)},{R(m.color.a)}]" : null };
        }

        static void EnsureFolder(string folder)
        {
            if (AssetDatabase.IsValidFolder(folder)) return;
            var parent = Path.GetDirectoryName(folder).Replace('\\', '/');
            EnsureFolder(parent);
            AssetDatabase.CreateFolder(parent, Path.GetFileName(folder));
        }

        static object AssignMaterial(Scene scene, JObject a)
        {
            var t = Resolve(scene, (string)a["target"]);
            if (!t.TryGetComponent<Renderer>(out var r)) throw new ArgumentException($"'{PathOf(t)}' has no Renderer.");
            var m = LoadEditableMaterial((string)a["material"]);
            int slot = a["slot"] != null && a["slot"].Type == JTokenType.Integer ? (int)a["slot"] : 0;
            var mats = r.sharedMaterials;
            if (slot < 0 || slot >= Math.Max(1, mats.Length)) throw new ArgumentException($"slot out of range (0..{mats.Length - 1}).");
            if (mats.Length == 0) mats = new Material[1];
            Undo.RecordObject(r, "Local LLM Material");
            mats[slot] = m;
            r.sharedMaterials = mats;
            PrefabUtility.RecordPrefabInstancePropertyModifications(r);
            EditorSceneManager.MarkSceneDirty(scene);
            return new { sceneHandle = scene.handle.ToString(), target = PathOf(t), slot, material = AssetDatabase.GetAssetPath(m) };
        }

        // ---------------- scene save ----------------

        static object SaveScene(Scene scene)
        {
            if (string.IsNullOrEmpty(scene.path)) throw new InvalidOperationException("This scene has never been saved (no file). Save it once manually with File > Save As.");
            if (!EditorSceneManager.SaveScene(scene)) throw new InvalidOperationException("Unity failed to save the scene.");
            return new { sceneHandle = scene.handle.ToString(), saved = scene.path };
        }
    }
}



