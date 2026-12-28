using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Newtonsoft.Json.Linq;
using UnityEditor;
using UnityEngine;

namespace LocalLLM.Editor.Mcp
{
    /// <summary>
    /// editor_window: 정해진 Unity 에디터 창을 열거나(다른 창 옆 탭으로 붙이기 포함) 닫는다.
    /// 화면을 나눠 붙이는 것은 Unity 내부 API가 필요해 지원하지 않는다(사용자가 직접).
    /// 창 타입 일부는 internal이라 이름으로 찾는다(Unity 6000.6에서 11종 모두 확인).
    /// </summary>
    public static class WindowTool
    {
        public const string Name = "editor_window";
        static readonly string[] Actions = { "open", "close" };

        // 도구에 쓰는 이름 → Unity 창 타입 전체 이름
        static readonly (string name, string type)[] Windows =
        {
            ("Console", "UnityEditor.ConsoleWindow"),
            ("Timeline", "UnityEditor.Timeline.TimelineWindow"),
            ("Animation", "UnityEditor.AnimationWindow"),
            ("Animator", "UnityEditor.Graphs.AnimatorControllerTool"),
            ("Project", "UnityEditor.ProjectBrowser"),
            ("Hierarchy", "UnityEditor.SceneHierarchyWindow"),
            ("Inspector", "UnityEditor.InspectorWindow"),
            ("Scene", "UnityEditor.SceneView"),
            ("Game", "UnityEditor.GameView"),
            ("Lighting", "UnityEditor.LightingWindow"),
            ("Profiler", "UnityEditor.ProfilerWindow"),
        };
        public static IEnumerable<string> WindowNames => Windows.Select(w => w.name);

        public static McpTool Tool() => new McpTool
        {
            Name = Name,
            Description =
                "Open or close a Unity Editor window. action: open | close. window: Console, Timeline, Animation, Animator, Project, Hierarchy, " +
                "Inspector, Scene, Game, Lighting, Profiler. Optional dockNextTo (open only): add the window as a TAB in the same panel as that " +
                "already-open window (e.g. window=Console, dockNextTo=Game). Without dockNextTo a closed window opens floating. " +
                "If the window is already open and dockNextTo is given, it is closed and reopened as a tab there. close closes every open instance. " +
                "Splitting a panel (placing a window above/below/beside another as a separate area) is NOT supported; tell the user to drag the tab. " +
                "Korean: '콘솔' => Console, '타임라인' => Timeline, '애니메이션' => Animation, '애니메이터' => Animator, '프로젝트' => Project, " +
                "'하이어라키/계층' => Hierarchy, '인스펙터' => Inspector, '씬 뷰' => Scene, '게임 뷰' => Game, '라이팅/조명' => Lighting, '프로파일러' => Profiler; " +
                "'열어/추가/띄워' => open, '닫아/없애/빼' => close, 'X 옆에/X 탭에' => dockNextTo=X. This does not change the scene.",
            InputSchema = new JObject
            {
                ["type"] = "object",
                ["properties"] = new JObject
                {
                    ["action"] = new JObject { ["type"] = "string", ["enum"] = new JArray(Actions), ["description"] = "open or close." },
                    ["window"] = new JObject { ["type"] = "string", ["enum"] = new JArray(WindowNames), ["description"] = "Window to open or close." },
                    ["dockNextTo"] = new JObject { ["type"] = "string", ["enum"] = new JArray(WindowNames), ["description"] = "Optional, open only: dock as a tab next to this open window." },
                },
                ["required"] = new JArray("action", "window"),
                ["additionalProperties"] = false,
            },
        };

        /// <summary>대소문자·공백 무시 이름 맞춤. 못 찾으면 null.</summary>
        public static string Normalize(string s)
        {
            if (string.IsNullOrWhiteSpace(s)) return null;
            var k = s.Trim().Replace(" ", "").ToLowerInvariant();
            switch (k)
            {
                case "sceneview": k = "scene"; break;
                case "gameview": k = "game"; break;
                case "projectbrowser": k = "project"; break;
                case "scenehierarchy": k = "hierarchy"; break;
            }
            return Windows.Select(w => w.name).FirstOrDefault(n => n.ToLowerInvariant() == k);
        }

        public static Type ResolveType(string window)
        {
            var full = Windows.FirstOrDefault(w => w.name == window).type;
            if (full == null) return null;
            foreach (var a in AppDomain.CurrentDomain.GetAssemblies())
            {
                var t = a.GetType(full, false);
                if (t != null && typeof(EditorWindow).IsAssignableFrom(t)) return t;
            }
            return null;
        }

        static EditorWindow[] OpenInstances(Type t) => Resources.FindObjectsOfTypeAll(t).OfType<EditorWindow>().ToArray();

        static readonly FieldInfo s_parent = typeof(EditorWindow).GetField("m_Parent", BindingFlags.NonPublic | BindingFlags.Instance);
        static object Parent(EditorWindow w) => s_parent == null || w == null ? null : s_parent.GetValue(w);

        static readonly MethodInfo s_getWindowDock = typeof(EditorWindow).GetMethods(BindingFlags.Public | BindingFlags.Static)
            .FirstOrDefault(m => m.Name == "GetWindow" && m.IsGenericMethodDefinition &&
                                 m.GetParameters().Length == 1 && m.GetParameters()[0].ParameterType == typeof(Type[]));

        public static JObject Execute(JObject args)
        {
            try
            {
                if (args != null)
                    foreach (var p in args.Properties())
                        if (p.Name != "action" && p.Name != "window" && p.Name != "dockNextTo")
                            throw new ArgumentException($"Unknown argument '{p.Name}'. Allowed: action, window, dockNextTo.");
                var action = ((string)args?["action"])?.Trim().ToLowerInvariant();
                if (Array.IndexOf(Actions, action) < 0) throw new ArgumentException("action must be open or close.");
                var window = Normalize((string)args?["window"]);
                if (window == null) throw new ArgumentException("window must be one of: " + string.Join(", ", WindowNames) + ".");
                var rawDock = (string)args?["dockNextTo"];
                string dock = null;
                if (!string.IsNullOrWhiteSpace(rawDock))
                {
                    if (action == "close") throw new ArgumentException("dockNextTo is only for action=open.");
                    dock = Normalize(rawDock);
                    if (dock == null) throw new ArgumentException("dockNextTo must be one of: " + string.Join(", ", WindowNames) + ".");
                    if (dock == window) throw new ArgumentException("dockNextTo must be a different window.");
                }
                var type = ResolveType(window);
                if (type == null) throw new InvalidOperationException($"The {window} window is not available in this Unity Editor (package missing?).");

                var open = OpenInstances(type);
                if (action == "close")
                {
                    if (open.Length == 0) return CurrentSceneTools.Result(new { action, window, changed = false, note = $"{window} window is not open." }, false);
                    foreach (var w in open) w.Close();
                    return CurrentSceneTools.Result(new { action, window, changed = true, closed = open.Length, note = $"Closed {open.Length} {window} window(s)." }, false);
                }

                if (dock == null)
                {
                    if (open.Length > 0)
                    {
                        open[0].Show(); open[0].Focus();
                        return CurrentSceneTools.Result(new { action, window, changed = false, docked = open[0].docked, note = $"{window} window was already open; focused it." }, false);
                    }
                    var nw = EditorWindow.GetWindow(type);
                    return CurrentSceneTools.Result(new { action, window, changed = true, docked = nw.docked, note = $"Opened {window} window (floating; drag its tab to place it)." }, false);
                }

                var dockType = ResolveType(dock);
                var target = dockType == null ? null : OpenInstances(dockType).FirstOrDefault();
                if (target == null)
                    throw new InvalidOperationException($"Cannot dock next to {dock}: the {dock} window is not open. Open it first or omit dockNextTo.");
                if (open.Any(w => Parent(w) != null && Parent(w) == Parent(target)))
                {
                    var same = open.First(w => Parent(w) == Parent(target));
                    same.Focus();
                    return CurrentSceneTools.Result(new { action, window, dockNextTo = dock, changed = false, nextToTarget = true, note = $"{window} is already a tab next to {dock}; focused it." }, false);
                }
                bool moved = open.Length > 0;
                foreach (var w in open) w.Close();   // 이미 열린 창은 옮길 공개 API가 없어 닫고 다시 연다
                if (s_getWindowDock == null) throw new InvalidOperationException("EditorWindow.GetWindow<T>(params Type[]) not found in this Unity version.");
                var opened = (EditorWindow)s_getWindowDock.MakeGenericMethod(type).Invoke(null, new object[] { new[] { dockType } });
                bool nextTo = Parent(opened) != null && Parent(opened) == Parent(target);
                return CurrentSceneTools.Result(new
                {
                    action, window, dockNextTo = dock, changed = true, moved, nextToTarget = nextTo,
                    note = nextTo ? $"{(moved ? "Moved" : "Opened")} {window} as a tab next to {dock}."
                                  : $"Opened {window}, but Unity did not dock it next to {dock} (nextToTarget=false).",
                }, false);
            }
            catch (TargetInvocationException e) { return CurrentSceneTools.Result(e.InnerException?.Message ?? e.Message, true); }
            catch (Exception e) { return CurrentSceneTools.Result(e.Message, true); }
        }
    }
}
