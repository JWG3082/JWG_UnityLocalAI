using System;
using System.Collections.Generic;
using System.Linq;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using UnityEditor;
using UnityEngine;

namespace LocalLLM.Editor.Mcp
{
    /// <summary>
    /// 1단계: Unity MCP 릴레이 연결 테스트 창. 연결 → 도구 목록 → 도구 직접 호출.
    /// (Ollama 연동은 다음 단계에서 이 클라이언트를 재사용한다.)
    /// </summary>
    public class McpConnectionWindow : EditorWindow
    {
        // 도메인 리로드 전까지 유지되는 공용 연결
        static McpStdioClient s_client;
        static List<McpTool> s_tools = new List<McpTool>();
        static string s_status = "연결 안 됨";

        public static McpStdioClient Client => s_client != null && s_client.IsRunning ? s_client : null;
        public static IReadOnlyList<McpTool> Tools => s_tools;

        LocalLLMSettings _settings;
        bool _busy;
        int _selected = -1;
        string _argsJson = "{}";
        string _result = "";
        Vector2 _toolScroll, _resultScroll, _schemaScroll;
        bool _showSchema;

        [MenuItem("Tools/Local LLM/MCP Connection")]
        static void Open() => GetWindow<McpConnectionWindow>("Local LLM · MCP");

        const string ReconnectKey = "LocalLLM.Mcp.ReconnectAfterReload";

        [InitializeOnLoadMethod]
        static void HookLifecycle()
        {
            AssemblyReloadEvents.beforeAssemblyReload += () =>
            {
                // 연결돼 있던 상태에서 리로드되면 표시만 남기고, 리로드 후 다시 연결한다(SessionState는 리로드를 넘어 유지).
                SessionState.SetBool(ReconnectKey, Client != null);
                Shutdown();
            };
            EditorApplication.quitting += Shutdown;
            if (SessionState.GetBool(ReconnectKey, false))
            {
                SessionState.EraseBool(ReconnectKey);
                // 리로드 직후 에셋 로드를 피하려고 한 프레임 미룬다.
                EditorApplication.delayCall += async () =>
                {
                    var settings = LocalLLMSettings.LoadOrCreate();
                    if (settings == null || !settings.autoReconnectAfterReload || Client != null) return;
                    try { await ConnectAsync(settings); Debug.Log("[LocalLLM MCP] 스크립트 리로드 후 자동 재연결"); }
                    catch (Exception e) { Debug.LogWarning($"[LocalLLM MCP] 자동 재연결 실패: {e.Message}"); }
                };
            }
        }

        static void Shutdown()
        {
            s_client?.Dispose();
            s_client = null;
            s_tools = new List<McpTool>();
            s_status = "연결 안 됨";
        }

        void OnEnable()
        {
            _settings = LocalLLMSettings.LoadOrCreate();
            StateChanged += Repaint;
        }

        void OnDisable() => StateChanged -= Repaint;

        void OnGUI()
        {
            EditorGUILayout.Space(4);
            _settings = (LocalLLMSettings)EditorGUILayout.ObjectField("Settings", _settings, typeof(LocalLLMSettings), false);
            if (_settings == null) { EditorGUILayout.HelpBox("Settings 에셋이 필요합니다.", MessageType.Warning); return; }

            EditorGUILayout.LabelField("연결 경로", "Unity CLI → MCP → 현재 프로젝트");
            _settings.ResolveServerCommand(out var exe, out var cmdArgs);
            EditorGUILayout.LabelField("실행", $"{exe} {cmdArgs}", EditorStyles.miniLabel);

            using (new EditorGUILayout.HorizontalScope())
            {
                bool connected = Client != null;
                EditorGUILayout.LabelField("상태", s_status);
                using (new EditorGUI.DisabledScope(_busy || IsConnecting))
                {
                    if ((!connected || !_settings.useMcpTools) && GUILayout.Button("연결 + 도구 사용", GUILayout.Width(130))) Connect();
                    if (connected && GUILayout.Button("도구 새로고침", GUILayout.Width(100))) RefreshTools();
                    if (connected && GUILayout.Button("연결 해제", GUILayout.Width(80))) { Disconnect(); _selected = -1; }
                }
            }
            if (s_client?.ServerInfo != null)
                EditorGUILayout.LabelField("Server",
                    $"{s_client.ServerInfo["name"]} {s_client.ServerInfo["version"]} · protocol {s_client.ServerProtocolVersion}",
                    EditorStyles.miniLabel);

            EditorGUILayout.Space(6);
            EditorGUILayout.LabelField($"도구 ({s_tools.Count})", EditorStyles.boldLabel);
            _toolScroll = EditorGUILayout.BeginScrollView(_toolScroll, GUILayout.Height(140));
            for (int i = 0; i < s_tools.Count; i++)
            {
                var t = s_tools[i];
                var label = (i == _selected ? "▶ " : "   ") + t.Name;
                if (GUILayout.Button(label, i == _selected ? EditorStyles.boldLabel : EditorStyles.label))
                    SelectTool(i);
            }
            EditorGUILayout.EndScrollView();

            if (_selected >= 0 && _selected < s_tools.Count)
            {
                var tool = s_tools[_selected];
                EditorGUILayout.LabelField(tool.Name, EditorStyles.boldLabel);
                EditorGUILayout.HelpBox(Short(tool.Description, 600), MessageType.None);

                _showSchema = EditorGUILayout.Foldout(_showSchema, "inputSchema");
                if (_showSchema)
                {
                    _schemaScroll = EditorGUILayout.BeginScrollView(_schemaScroll, GUILayout.Height(100));
                    EditorGUILayout.SelectableLabel(tool.InputSchema.ToString(Formatting.Indented),
                        EditorStyles.textArea, GUILayout.ExpandHeight(true));
                    EditorGUILayout.EndScrollView();
                }

                EditorGUILayout.LabelField("arguments (JSON)");
                _argsJson = EditorGUILayout.TextArea(_argsJson, GUILayout.MinHeight(60));

                using (new EditorGUI.DisabledScope(_busy || Client == null))
                    if (GUILayout.Button(_busy ? "실행 중…" : "도구 호출")) CallSelected();
            }

            EditorGUILayout.Space(6);
            EditorGUILayout.LabelField("결과", EditorStyles.boldLabel);
            _resultScroll = EditorGUILayout.BeginScrollView(_resultScroll, GUILayout.ExpandHeight(true));
            EditorGUILayout.TextArea(_result, GUILayout.ExpandHeight(true));
            EditorGUILayout.EndScrollView();
        }

        void SelectTool(int i)
        {
            _selected = i;
            _argsJson = BuildArgsSkeleton(s_tools[i].InputSchema).ToString(Formatting.Indented);
            GUI.FocusControl(null);
        }

        /// <summary>연결 상태·도구 목록이 바뀔 때 (메인 스레드). 채팅 창 갱신용.</summary>
        public static event Action StateChanged;
        public static string Status => s_status;
        static bool s_connecting;
        public static bool IsConnecting => s_connecting;

        static void RaiseStateChanged()
        {
            try { StateChanged?.Invoke(); } catch (Exception e) { Debug.LogException(e); }
        }

        /// <summary>공용 MCP 연결을 연다 (이미 연결돼 있으면 아무것도 안 함). 실패하면 예외.</summary>
        public static async System.Threading.Tasks.Task ConnectAsync(LocalLLMSettings settings)
        {
            if (s_connecting) return;
            if (Client != null)
            {
                await ReloadToolsAsync(settings);
                EnableTools(settings);
                return;
            }
            s_connecting = true;
            s_status = "연결 중…";
            RaiseStateChanged();
            var client = McpStdioClient.FromSettings(settings);
            try
            {
                client.Exited += code => EditorApplication.delayCall += () =>
                {
                    if (s_client == client) { s_client = null; s_tools = new List<McpTool>(); s_status = $"릴레이 종료 (exit {code})"; }
                    RaiseStateChanged();
                };
                client.Notification += (method, _) =>
                {
                    if (method == "notifications/tools/list_changed")
                        EditorApplication.delayCall += async () =>
                        {
                            if (s_client != client) return;
                            try { await ReloadToolsAsync(settings); } catch (Exception e) { Debug.LogWarning($"[LocalLLM MCP] 도구 목록 갱신 실패: {e.Message}"); }
                        };
                };
                await client.StartAsync(TimeSpan.FromSeconds(settings.initializeTimeout));
                s_client = client;
                s_status = "연결됨";
                await ReloadToolsAsync(settings);
                EnableTools(settings);
            }
            catch (Exception e)
            {
                client.Dispose();
                if (s_client == client) s_client = null;
                s_status = "연결 실패";
                Debug.LogWarning($"[LocalLLM MCP] 연결 실패: {e.Message}");
                throw;
            }
            finally { s_connecting = false; RaiseStateChanged(); }
        }

        static void EnableTools(LocalLLMSettings settings)
        {
            settings.useMcpTools = true;
            EditorUtility.SetDirty(settings);
            AssetDatabase.SaveAssetIfDirty(settings);
            RaiseStateChanged();
        }

        public static async System.Threading.Tasks.Task ReloadToolsAsync(LocalLLMSettings settings)
        {
            if (Client == null) return;
            var tools = await s_client.ListToolsAsync(TimeSpan.FromSeconds(settings.requestTimeout));
            s_tools = tools.Where(t => settings.IsToolAllowed(t.Name)).ToList();
            s_status = $"연결됨 · {settings.ModeLabel} · 사용 도구 {s_tools.Count}개";
            RaiseStateChanged();
        }

        public static void Disconnect()
        {
            Shutdown();
            RaiseStateChanged();
        }

        async void Connect()
        {
            _busy = true;
            Repaint();
            try { await ConnectAsync(_settings); }
            catch (Exception e) { _result = e.Message; }
            finally { _busy = false; Repaint(); }
        }

        async void RefreshTools()
        {
            if (Client == null) return;
            _busy = true;
            try { await LoadTools(); }
            catch (Exception e) { _result = e.Message; }
            finally { _busy = false; Repaint(); }
        }

        async System.Threading.Tasks.Task LoadTools()
        {
            var prevName = _selected >= 0 && _selected < s_tools.Count ? s_tools[_selected].Name : null;
            await ReloadToolsAsync(_settings);
            _selected = prevName == null ? -1 : s_tools.FindIndex(t => t.Name == prevName);
        }

        async void CallSelected()
        {
            var tool = s_tools[_selected];
            if (!_settings.IsToolAllowed(tool.Name)) { _result = "조회 전용 또는 도구 허용 설정에 의해 차단되었습니다."; return; }
            JObject args;
            try { args = string.IsNullOrWhiteSpace(_argsJson) ? new JObject() : JObject.Parse(_argsJson); }
            catch (Exception e) { _result = $"arguments JSON 오류: {e.Message}"; return; }

            _busy = true;
            _result = $"{tool.Name} 호출 중…";
            Repaint();
            var started = DateTime.Now;
            try
            {
                var r = await s_client.CallToolAsync(tool.Name, args, TimeSpan.FromSeconds(_settings.requestTimeout));
                _result = $"[{(r.IsError ? "isError" : "ok")}] {(DateTime.Now - started).TotalSeconds:0.0}s\n\n{r.Text}";
            }
            catch (Exception e) { _result = $"실패: {e.Message}"; }
            finally { _busy = false; Repaint(); }
        }

        /// <summary>schema의 properties로 인자 뼈대를 만든다(default가 있으면 사용, required만 채우지 않음).</summary>
        static JObject BuildArgsSkeleton(JObject schema)
        {
            var o = new JObject();
            if (!(schema?["properties"] is JObject props)) return o;
            var required = (schema["required"] as JArray)?.Select(x => (string)x).ToHashSet() ?? new HashSet<string>();
            foreach (var p in props.Properties())
            {
                if (!required.Contains(p.Name) && p.Value["default"] == null) continue;
                var def = p.Value["default"];
                if (def != null) { o[p.Name] = def.DeepClone(); continue; }
                switch ((string)p.Value["type"])
                {
                    case "string":
                        var en = p.Value["enum"] as JArray;
                        o[p.Name] = en != null && en.Count > 0 ? en[0].DeepClone() : "";
                        break;
                    case "integer": case "number": o[p.Name] = 0; break;
                    case "boolean": o[p.Name] = false; break;
                    case "array": o[p.Name] = new JArray(); break;
                    case "object": o[p.Name] = new JObject(); break;
                    default: o[p.Name] = null; break;
                }
            }
            return o;
        }

        static string Short(string s, int n) => string.IsNullOrEmpty(s) || s.Length <= n ? s : s.Substring(0, n) + " …";
    }
}
