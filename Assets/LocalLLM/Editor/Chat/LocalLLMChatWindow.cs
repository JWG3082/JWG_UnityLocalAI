using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using LocalLLM.Editor.Mcp;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using UnityEditor;
using UnityEngine;

namespace LocalLLM.Editor.Chat
{
    /// <summary>
    /// 2단계: Unity 에디터 안 채팅 창. Ollama와 대화하고, MCP가 연결돼 있으면 모델이 Unity MCP 도구를 호출한다.
    /// </summary>
    public class LocalLLMChatWindow : EditorWindow
    {
        enum Role { User, Assistant, Tool, Info }

        [Serializable]
        class Entry
        {
            public Role role;
            public string content = "";
            public string toolCallsJson;   // assistant: Ollama tool_calls (JSON)
            public string toolName;        // tool: 실행한 도구
            public string toolArgs;        // tool: 인자 (표시용)
            public string assistantMessageJson;
            public List<string> images;
            public bool isError;
            public bool carriesSceneInfo;   // tool: 거절됐지만 get_info 결과를 함께 담은 항목
            public bool expanded;
        }

        [SerializeField] List<Entry> _entries = new List<Entry>();
        [SerializeField] string _input = "";
        [SerializeField] Vector2 _scroll;

        LocalLLMSettings _settings;
        CancellationTokenSource _cts;
        string _status = "";
        double _loadingSince;   // 모델이 내려가 있던 요청의 시작 시각(0이면 로딩 안내 없음)
        List<string> _models;
        bool _scrollToBottom;

        // 도구 승인 대기
        TaskCompletionSource<bool> _approval;
        string _approvalTool, _approvalArgs;

        GUIStyle _bodyStyle, _headerStyle;

        bool Busy => _cts != null;

        // script_save 승인 패널 상태 (모델 호출·코드 블록 버튼 공용)
        string _saveCode, _savePath;
        bool _saveOverwrite;
        Vector2 _saveScroll;
        readonly HashSet<string> _readPathsThisTurn = new HashSet<string>();   // 이번 질문에서 script_read로 읽은 경로(기존 파일 덮어쓰기 전 읽기 강제)
        bool _sourceAttachedThisTurn;   // 읽지 않은 저장을 거절하며 원본을 붙여 준 적이 있는지
        string _savedPathThisTurn;  // 이번 질문에서 저장에 성공한 경로 → 대화를 마치고 컴파일 시작
        static readonly Regex s_codeBlock = new Regex(@"```[ \t]*(?:csharp|cs|c#)?[ \t]*\r?\n(.*?)```", RegexOptions.Singleline | RegexOptions.IgnoreCase);

        // 검증용 주입점(AgentScripts/LocalLLMLoopCheck.cs). 모두 null이면 실제 MCP 연결·승인 UI를 쓴다.
        internal List<McpTool> testTools;
        internal Func<string, JObject, CancellationToken, Task<McpToolResult>> testInvoker;
        internal Func<string, JObject, bool> testApprove;

        List<McpTool> ActiveTools() => testTools ?? (_settings.useMcpTools && McpConnectionWindow.Client != null
            ? McpConnectionWindow.Tools.Where(t => _settings.IsToolAllowed(t.Name)).ToList()
            : new List<McpTool>());

        [MenuItem("Tools/Local LLM/Chat")]
        static void Open() => GetWindow<LocalLLMChatWindow>("Local LLM · Chat");

        // ---------------- editor_layout: 레이아웃 변경으로 닫히는 채팅 창 보존 ----------------
        static int s_runningTurns;

        [Serializable]
        class LayoutSnapshot { public List<Entry> entries; public string input; }

        [InitializeOnLoadMethod]
        static void HookLayoutTool()
        {
            LayoutTool.IsChatBusy = () => s_runningTurns > 0;
            LayoutTool.SnapshotChat = () =>
            {
                var w = Resources.FindObjectsOfTypeAll<LocalLLMChatWindow>().FirstOrDefault();
                return w == null ? null : JsonUtility.ToJson(new LayoutSnapshot { entries = w._entries, input = w._input });
            };
            LayoutTool.RestoreChat = (json, layout, ok) =>
            {
                if (json == null) return;  // 채팅 창이 없었으면 열지 않는다
                var w = GetWindow<LocalLLMChatWindow>("Local LLM · Chat");
                if (w._entries.Count == 0)   // 창이 살아남았으면 이미 내용이 있다
                {
                    var s = JsonUtility.FromJson<LayoutSnapshot>(json);
                    w._entries = s.entries ?? new List<Entry>();
                    w._input = s.input ?? "";
                }
                w.AddInfo(ok ? $"레이아웃을 '{layout}'(으)로 바꿨습니다." : $"레이아웃 '{layout}' 메뉴를 찾지 못해 바꾸지 못했습니다.", !ok);
                w.Repaint();
            };
        }

        void OnEnable()
        {
            _settings = LocalLLMSettings.LoadOrCreate();
            McpConnectionWindow.StateChanged += Repaint;
        }

        void OnInspectorUpdate()
        {
            if (_loadingSince > 0) Repaint();   // 로딩 안내의 경과 시간 갱신
        }

        void OnDisable()
        {
            McpConnectionWindow.StateChanged -= Repaint;
            Cancel();
        }

        // ---------------- GUI ----------------

        void OnGUI()
        {
            if (_bodyStyle == null)
            {
                _bodyStyle = new GUIStyle(EditorStyles.textArea) { wordWrap = true, richText = false };
                _headerStyle = new GUIStyle(EditorStyles.miniBoldLabel);
            }
            if (_settings == null)
            {
                _settings = (LocalLLMSettings)EditorGUILayout.ObjectField("Settings", _settings, typeof(LocalLLMSettings), false);
                EditorGUILayout.HelpBox("Settings 에셋이 필요합니다.", MessageType.Warning);
                return;
            }

            DrawToolbar();
            DrawMessages();
            if (_approval != null) DrawApproval();
            DrawInput();
        }

        void DrawToolbar()
        {
            using (new EditorGUILayout.HorizontalScope(EditorStyles.toolbar))
            {
                // 모델
                using (new EditorGUI.DisabledScope(Busy))
                {
                    if (_models != null && _models.Count > 0)
                    {
                        var opts = _models.Contains(_settings.model) ? _models : new List<string>(_models) { _settings.model };
                        int idx = opts.IndexOf(_settings.model);
                        int n = EditorGUILayout.Popup(idx, opts.ToArray(), EditorStyles.toolbarPopup, GUILayout.Width(180));
                        if (n != idx) SetModel(opts[n]);
                    }
                    else
                    {
                        var m = EditorGUILayout.DelayedTextField(_settings.model, EditorStyles.toolbarTextField, GUILayout.Width(180));
                        if (m != _settings.model) SetModel(m);
                    }
                    if (GUILayout.Button(new GUIContent("↻", "Ollama 모델 목록 새로고침"), EditorStyles.toolbarButton, GUILayout.Width(22)))
                        LoadModels();
                }

                GUILayout.Space(8);

                // MCP
                var client = McpConnectionWindow.Client;
                int toolCount = client != null ? McpConnectionWindow.Tools.Count(t => _settings.IsToolAllowed(t.Name)) : 0;
                EditorGUI.BeginChangeCheck();
                bool use = GUILayout.Toggle(_settings.useMcpTools,
                    new GUIContent(_settings.useMcpTools ? $"도구 ON ({toolCount})" : "도구 OFF", "연결 버튼은 도구 사용도 함께 켭니다. 이 토글은 일반 대화만 할 때 끕니다."),
                    EditorStyles.toolbarButton, GUILayout.Width(100));
                if (EditorGUI.EndChangeCheck())
                {
                    Undo.RecordObject(_settings, "Toggle MCP Tools");
                    _settings.useMcpTools = use;
                    EditorUtility.SetDirty(_settings);
                }
                using (new EditorGUI.DisabledScope(McpConnectionWindow.IsConnecting))
                {
                    if (client == null || !_settings.useMcpTools)
                    {
                        if (GUILayout.Button(McpConnectionWindow.IsConnecting ? "연결 중…" : "연결 + 도구 ON", EditorStyles.toolbarButton, GUILayout.Width(110)))
                            ConnectMcp();
                    }
                    else if (GUILayout.Button("MCP 해제", EditorStyles.toolbarButton, GUILayout.Width(70)))
                        McpConnectionWindow.Disconnect();
                }

                GUILayout.FlexibleSpace();

                using (new EditorGUI.DisabledScope(Busy))
                    if (GUILayout.Button("대화 지우기", EditorStyles.toolbarButton, GUILayout.Width(70)))
                    {
                        _entries.Clear();
                        _status = "";
                    }
                if (GUILayout.Button(new GUIContent("설정", "LocalLLMSettings 에셋 선택"), EditorStyles.toolbarButton, GUILayout.Width(40)))
                    Selection.activeObject = _settings;
            }

            var mode = _settings.ModeLabel;
            var mcpLine = $"{mode} · {McpConnectionWindow.Status} · 도구 {(_settings.useMcpTools ? "ON" : "OFF")}";
            EditorGUILayout.LabelField(string.IsNullOrEmpty(_status) ? mcpLine : $"{_status}   ·   {mcpLine}", EditorStyles.miniLabel);
        }

        void DrawMessages()
        {
            float width = position.width - 28;
            _scroll = EditorGUILayout.BeginScrollView(_scroll, GUILayout.ExpandHeight(true));

            if (_entries.Count == 0)
                EditorGUILayout.HelpBox("메시지를 입력하고 Ctrl+Enter(또는 보내기)를 누르세요.\n" +
                                        "MCP를 연결하면 모델이 Unity 도구(씬 조회, 콘솔 로그, C# 실행 등)를 쓸 수 있습니다.", MessageType.Info);

            for (int messageIndex = 0; messageIndex < _entries.Count; messageIndex++)
            {
                var e = _entries[messageIndex];
                var toolAttempts = e.role == Role.Tool ? ToolAttemptsForDisplay(messageIndex) : null;
                if (toolAttempts != null && toolAttempts.Count == 0) continue;
                switch (e.role)
                {
                    case Role.User:
                        GUILayout.Label("나", _headerStyle);
                        Body(e.content, width);
                        break;

                    case Role.Assistant:
                        if (!string.IsNullOrWhiteSpace(e.content))
                        {
                            GUILayout.Label(_settings.model, _headerStyle);
                            Body(e.content, width);
                            DrawSaveButtons(e.content, messageIndex);
                        }
                        break;

                    case Role.Tool:
                        var lastAttempt = toolAttempts[toolAttempts.Count - 1];
                        e.expanded = EditorGUILayout.Foldout(e.expanded,
                            $"{(lastAttempt.isError ? "!" : "✓")} {e.toolName}" +
                            (toolAttempts.Count > 1 ? $"  ({toolAttempts.Count} attempts)" : ""), true);
                        if (e.expanded)
                        {
                            EditorGUI.indentLevel++;
                            for (int attempt = 0; attempt < toolAttempts.Count; attempt++)
                            {
                                var item = toolAttempts[attempt];
                                if (toolAttempts.Count > 1)
                                    GUILayout.Label($"Attempt {attempt + 1}: {(item.isError ? "failed / not executed" : "completed")}", EditorStyles.miniLabel);
                                GUILayout.Label("arguments", EditorStyles.miniLabel);
                                Body(item.toolArgs, width - 16);
                                GUILayout.Label("result", EditorStyles.miniLabel);
                                Body(item.content, width - 16);
                            }
                            EditorGUI.indentLevel--;
                        }
                        break;

                    case Role.Info:
                        EditorGUILayout.HelpBox(e.content, e.isError ? MessageType.Warning : MessageType.None);
                        break;
                }
                GUILayout.Space(4);
            }

            if (_loadingSince > 0)
                EditorGUILayout.HelpBox($"모델을 불러오는 중입니다. 첫 응답은 1~2분 걸릴 수 있습니다. " +
                    $"({EditorApplication.timeSinceStartup - _loadingSince:0}초 경과)\n중지하면 처음부터 다시 불러와야 합니다.", MessageType.Info);
            if (Busy && _approval == null)
                GUILayout.Label("생각 중…", EditorStyles.centeredGreyMiniLabel);

            EditorGUILayout.EndScrollView();

            if (_scrollToBottom && Event.current.type == EventType.Repaint)
            {
                _scrollToBottom = false;
                _scroll.y = float.MaxValue;
                Repaint();
            }
        }

        // One row per tool per user turn; retain every actual attempt in its details.
        List<Entry> ToolAttemptsForDisplay(int index)
        {
            var current = _entries[index];
            int start = index, end = index + 1;
            while (start > 0 && _entries[start - 1].role != Role.User) start--;
            while (end < _entries.Count && _entries[end].role != Role.User) end++;
            for (int i = start; i < index; i++)
                if (_entries[i].role == Role.Tool && _entries[i].toolName == current.toolName)
                    return new List<Entry>();
            return _entries.Skip(index).Take(end - index)
                .Where(e => e.role == Role.Tool && e.toolName == current.toolName).ToList();
        }

        void Body(string text, float width)
        {
            text = string.IsNullOrEmpty(text) ? " " : text;
            float h = _bodyStyle.CalcHeight(new GUIContent(text), width);
            EditorGUILayout.SelectableLabel(text, _bodyStyle, GUILayout.Height(h));
        }

        /// <summary>답변 속 C# 코드 블록마다 "스크립트로 저장" 버튼.</summary>
        void DrawSaveButtons(string content, int messageIndex)
        {
            if (_settings == null || !_settings.allowScriptSave || _settings.readOnlyMode || string.IsNullOrEmpty(content)) return;
            var blocks = s_codeBlock.Matches(content);
            for (int i = 0; i < blocks.Count; i++)
            {
                var code = blocks[i].Groups[1].Value;
                if (!Regex.IsMatch(code, @"\b(class|struct|interface|enum)\s+\w")) continue;   // 짧은 예시 줄은 제외
                using (new EditorGUI.DisabledScope(Busy || _approval != null))
                    if (GUILayout.Button(blocks.Count > 1 ? $"코드 블록 {i + 1} → 스크립트로 저장" : "이 코드 → 스크립트로 저장",
                            GUILayout.Width(220)))
                        SaveFromButton(code, _entries.Take(messageIndex).LastOrDefault(e => e.role == Role.User)?.content);
            }
        }

        bool FieldAdditionOnly(string request) =>
            MatchesActionRequest(request, _settings.memberAddCuePattern) &&
            !Regex.IsMatch(request, @"(?:추가|선언|만들)(?:하|해|한|어)?(?:고|서|뒤|다음|후)|(?:동작|로직|회전|제어|실행|수정|변경|바꿔|고쳐|적용|연결|사용하|사용해|활용)");

        async void SaveFromButton(string code, string request)
        {
            BeginSaveApproval(null, code);
            bool ok;
            try { ok = await _approval.Task; } catch (OperationCanceledException) { ok = false; }
            if (!ok) { AddInfo("스크립트 저장 취소"); Repaint(); return; }
            try
            {
                if (FieldAdditionOnly(request) && ScriptSaveTool.Exists(_savePath) &&
                    !ScriptSaveTool.PreservesMethods(System.IO.File.ReadAllText(_savePath), code))
                {
                    AddInfo("변수 추가 요청에서 기존 메서드가 변경되어 저장하지 않았습니다.", true);
                    return;
                }
                var r = ScriptSaveTool.Save(_savePath, code, _saveOverwrite);
                AddInfo(SavedMessage(r));
                EditorApplication.delayCall += ScriptSaveTool.Import;
            }
            catch (Exception e) { AddInfo($"스크립트 저장 실패: {e.Message}", true); }
            Repaint();
        }

        void BeginSaveApproval(string modelPath, string code)
        {
            _approvalTool = ScriptSaveTool.Name;
            _saveCode = code ?? "";
            _savePath = ScriptSaveTool.SuggestPath(modelPath, code, _settings.scriptDefaultFolder);
            _saveOverwrite = false;
            _saveScroll = Vector2.zero;
            _approval = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            _status = "스크립트 저장 확인 대기";
            _scrollToBottom = true;
            Focus();
            Repaint();
        }

        static string SavedMessage(JObject r) =>
            $"스크립트 저장: {r["path"]}" +
            "\n컴파일이 시작됩니다. 끝나면 MCP가 자동으로 다시 연결됩니다.";

        void DrawScriptSaveApproval()
        {
            using (new EditorGUILayout.VerticalScope(EditorStyles.helpBox))
            {
                EditorGUILayout.LabelField("스크립트 저장 확인", EditorStyles.boldLabel);
                using (new EditorGUILayout.HorizontalScope())
                {
                    _savePath = EditorGUILayout.TextField("저장 경로", _savePath);
                    if (GUILayout.Button("찾아보기…", GUILayout.Width(80)))
                    {
                        var dir = System.IO.Path.GetDirectoryName(_savePath ?? "")?.Replace('\\', '/');
                        var picked = EditorUtility.SaveFilePanelInProject("스크립트 저장 위치", System.IO.Path.GetFileNameWithoutExtension(_savePath ?? "NewScript"),
                            "cs", "저장할 위치를 고르세요", string.IsNullOrEmpty(dir) ? "Assets" : dir);
                        if (!string.IsNullOrEmpty(picked)) { _savePath = picked; _saveOverwrite = false; GUI.FocusControl(null); }
                    }
                }
                var err = ScriptSaveTool.Validate(_savePath, out var path);
                bool exists = err == null && ScriptSaveTool.Exists(path);
                if (err != null) EditorGUILayout.HelpBox(err, MessageType.Error);
                else if (exists)
                {
                    EditorGUILayout.HelpBox("이미 있는 파일입니다. 덮어쓰면 기존 내용은 백업 없이 바뀝니다.", MessageType.Warning);
                    _saveOverwrite = EditorGUILayout.ToggleLeft("기존 파일 덮어쓰기", _saveOverwrite);
                }
                else EditorGUILayout.LabelField("새 파일로 만듭니다.", EditorStyles.miniLabel);

                GUILayout.Label($"코드 전체 ({_saveCode.Split('\n').Length}줄)", EditorStyles.miniLabel);
                _saveScroll = EditorGUILayout.BeginScrollView(_saveScroll, GUILayout.Height(Mathf.Clamp(position.height * 0.45f, 120, 420)));
                var h = _bodyStyle.CalcHeight(new GUIContent(_saveCode), position.width - 50);
                EditorGUILayout.SelectableLabel(_saveCode, _bodyStyle, GUILayout.Height(h));
                EditorGUILayout.EndScrollView();

                using (new EditorGUILayout.HorizontalScope())
                {
                    using (new EditorGUI.DisabledScope(err != null || (exists && !_saveOverwrite)))
                        if (GUILayout.Button(exists ? "덮어쓰기" : "저장")) { _savePath = path; ResolveApproval(true); }
                    if (GUILayout.Button("취소")) ResolveApproval(false);
                }
            }
        }

        void DrawApproval()
        {
            if (_approvalTool == ScriptSaveTool.Name) { DrawScriptSaveApproval(); return; }
            using (new EditorGUILayout.VerticalScope(EditorStyles.helpBox))
            {
                EditorGUILayout.LabelField($"도구 실행 승인: {_approvalTool}", EditorStyles.boldLabel);
                var h = Mathf.Min(_bodyStyle.CalcHeight(new GUIContent(_approvalArgs), position.width - 30), 200);
                EditorGUILayout.SelectableLabel(_approvalArgs, _bodyStyle, GUILayout.Height(h));
                using (new EditorGUILayout.HorizontalScope())
                {
                    if (GUILayout.Button("실행")) ResolveApproval(true);
                    if (GUILayout.Button("거부")) ResolveApproval(false);
                }
            }
        }

        void DrawInput()
        {
            var ev = Event.current;
            bool send = ev.type == EventType.KeyDown && (ev.keyCode == KeyCode.Return || ev.keyCode == KeyCode.KeypadEnter)
                        && (ev.control || ev.command) && GUI.GetNameOfFocusedControl() == "LocalLLMInput";
            if (send) ev.Use();

            using (new EditorGUILayout.HorizontalScope())
            {
                GUI.SetNextControlName("LocalLLMInput");
                _input = EditorGUILayout.TextArea(_input, _bodyStyle, GUILayout.MinHeight(48), GUILayout.MaxHeight(120));
                using (new EditorGUILayout.VerticalScope(GUILayout.Width(70)))
                {
                    if (Busy)
                    {
                        if (GUILayout.Button("중지", GUILayout.Height(48))) Cancel();
                    }
                    else
                    {
                        using (new EditorGUI.DisabledScope(string.IsNullOrWhiteSpace(_input)))
                            if (GUILayout.Button("보내기", GUILayout.Height(48))) send = true;
                    }
                }
            }
            if (send && !Busy && !string.IsNullOrWhiteSpace(_input)) Send();
        }

        // ---------------- actions ----------------

        void SetModel(string m)
        {
            Undo.RecordObject(_settings, "Change Model");
            _settings.model = m;
            EditorUtility.SetDirty(_settings);
        }

        async void LoadModels()
        {
            try
            {
                var all = await OllamaClient.ListModelsAsync(_settings, CancellationToken.None);
                var hidden = _settings.hiddenModelPrefixes ?? Array.Empty<string>();
                _models = all.FindAll(m => !Array.Exists(hidden, p => !string.IsNullOrEmpty(p) && m.StartsWith(p, StringComparison.OrdinalIgnoreCase)));
                _status = $"모델 {_models.Count}개";
            }
            catch (Exception e) { _status = e.Message; }
            Repaint();
        }

        async void ConnectMcp()
        {
            try { await McpConnectionWindow.ConnectAsync(_settings); }
            catch (Exception e) { AddInfo($"MCP 연결 실패: {e.Message}", true); }
            Repaint();
        }

        void Cancel()
        {
            _cts?.Cancel();
            ResolveApproval(false);
        }

        void ResolveApproval(bool ok)
        {
            var a = _approval;
            _approval = null;
            a?.TrySetResult(ok);
            Repaint();
        }

        void AddInfo(string text, bool warn = false)
        {
            _entries.Add(new Entry { role = Role.Info, content = text, isError = warn });
            ChatTranscriptLog.Write(_settings, "info", new JObject { ["warn"] = warn, ["text"] = text });
            _scrollToBottom = true;
        }

        async void Send()
        {
            var text = _input.Trim();
            _input = "";
            GUI.FocusControl(null);
            _entries.Add(new Entry { role = Role.User, content = text });
            ChatTranscriptLog.Write(_settings, "user", new JObject { ["text"] = text });
            _scrollToBottom = true;

            _cts = new CancellationTokenSource();
            var ct = _cts.Token;
            s_runningTurns++;
            Repaint();
            try
            {
                await RunConversation(ct);
            }
            catch (OperationCanceledException) { AddInfo("중지됨"); }
            catch (Exception e)
            {
                ChatTranscriptLog.Write(_settings, "error", new JObject { ["message"] = e.Message, ["stack"] = e.ToString() });
                AddInfo(e.Message, true);
            }
            finally
            {
                s_runningTurns = Math.Max(0, s_runningTurns - 1);
                _cts?.Dispose();
                _cts = null;
                _approval = null;
                _scrollToBottom = true;
                Repaint();
            }
        }

        async Task RunConversation(CancellationToken ct)
        {
            var currentRequest = _entries.LastOrDefault(e => e.role == Role.User)?.content;
            var mcpTools = SelectTaskTools(ActiveTools(), currentRequest);
            var toolsJson = BuildOllamaTools(mcpTools);
            string lastRoundTools = null;
            int unverifiedRetries = 0;
            bool requestRecovery = false;
            int intentRetries = 0;
            bool requestIntentNudge = false;
            var userRequest = _entries.LastOrDefault(e => e.role == Role.User)?.content;
            bool actionRequested = MatchesActionRequest(userRequest, _settings.actionRequestPattern) ||
                                   MatchesActionRequest(userRequest, _settings.actionRequestEndPattern);
            bool mutationAttempted = false;
            bool mutationSucceeded = false;
            string actionNudge = null;
            string recoveryText = null;
            int successfulMutations = 0;
            bool partialRetried = false;
            var failedCalls = new Dictionary<string, int>();     // 호출 서명 → 실패 횟수
            string lastCorrectableError = null;  // 앱 가드가 되돌린, 모델이 고칠 수 있는 변경 호출 오류
            var executedCalls = new Dictionary<string, int>();   // 호출 서명 → 그 호출 직후까지의 성공 변경 수
            _savedPathThisTurn = null;
            _readPathsThisTurn.Clear();
            _sourceAttachedThisTurn = false;
            bool retryRefunded = false;
            // 스크립트를 가리키는 변경 요청(컴포넌트 부착 제외)은 도구 묶음과 상관없이 원본을 먼저 읽어 준다.
            bool scriptTargeted = Regex.IsMatch(userRequest ?? "", @"스크립트|코드|소스|\.cs", RegexOptions.IgnoreCase) &&
                                  !MatchesActionRequest(userRequest, _settings.componentRequestPattern);
            // '스크립트'라는 말이 없어도 코드를 고쳐야 하는 요청이면 원본을 읽고, Inspector·씬 값 변경 도구는 주지 않는다.
            // 이름을 말하지 않았으면 선택한 오브젝트의 스크립트를 본다.
            // 콘솔 확인 요청은 이미 로그가 있으면 저장 없이 끝나는 것이 맞으므로 변경 강제(재요청·완료 차단)를 하지 않는다.
            var consoleTarget = ActiveTools().Any(t => t.Name == ScriptSaveTool.Name) ? ConsoleOutputTarget(userRequest) : null;
            if (consoleTarget != null) actionRequested = false;
            var referenced = consoleTarget == null && ActiveTools().Any(t => t.Name == ScriptSaveTool.Name) ? FollowUpScript(userRequest) : null;
            if (referenced != null)
                AddInfo($"대화에서 마지막으로 다룬 {System.IO.Path.GetFileName(referenced)}를 대상으로 합니다.");
            var selected = consoleTarget == null && referenced == null && ActiveTools().Any(t => t.Name == ScriptSaveTool.Name)
                ? SelectedObjectScripts(userRequest, out _) : new string[0];
            if (selected.Length > 1)
            {
                _entries.Add(new Entry { role = Role.Assistant, content =
                    "선택한 오브젝트에 스크립트가 여러 개 있습니다. 어느 것을 고칠지 이름을 말해 주세요: " +
                    string.Join(", ", selected.Select(System.IO.Path.GetFileName)) });
                _scrollToBottom = true;
                Repaint();
                return;
            }
            var selectedPath = selected.Length == 1 ? selected[0] : null;
            if (selectedPath != null)
                AddInfo($"스크립트 이름이 없어 선택한 오브젝트의 {System.IO.Path.GetFileName(selectedPath)}를 대상으로 합니다.");
            var codePath = _settings.detectSourceEditByScriptName && actionRequested &&
                           ActiveTools().Any(t => t.Name == ScriptSaveTool.Name) ? referenced ?? selectedPath ?? CodeEditTarget(userRequest) : null;
            var targetNote = referenced != null
                ? " The user did not name a script: they mean " + referenced + ", the script discussed just before. Do not create another script."
                : SelectedScriptNote(selectedPath);
            // 선택·이어받은 스크립트는 붙이기 단계 없이 코드만 고친다.
            bool attachThenEdit = codePath != null && referenced == null && selectedPath == null &&
                                  MatchesActionRequest(userRequest, _settings.attachCuePattern);
            bool saveAttempted = false;
            bool saveRequestedAgain = false;
            bool saveHeldForAttach = false;
            JObject heldSave = null;   // 붙이기 전이라 보류한 script_save 인자
            if (codePath != null)
            {
                var keep = new HashSet<string> { ScriptSaveTool.ReadName, ScriptSaveTool.Name };
                if (attachThenEdit)
                    keep.UnionWith(new[] { "current_scene_get_info", "current_scene_get_components", "current_scene_add_component" });
                mcpTools = ActiveTools().Where(t => keep.Contains(t.Name)).ToList();
                toolsJson = BuildOllamaTools(mcpTools);
                if (attachThenEdit && await PrefetchSceneInfoForTask(userRequest, mcpTools, ct))
                    executedCalls["current_scene_get_info|{}"] = 0;
            }
            if (consoleTarget != null)
            {
                mcpTools = ActiveTools().Where(t => t.Name == ScriptSaveTool.ReadName || t.Name == ScriptSaveTool.Name).ToList();
                toolsJson = BuildOllamaTools(mcpTools);
            }
            if (consoleTarget != null && await PrefetchSourceForTask(consoleTarget, mcpTools, ct))
            {
                lastRoundTools = ScriptSaveTool.ReadName;
                requestIntentNudge = true;
                var logs = System.IO.File.ReadLines(consoleTarget).Select(l => l.Trim())
                    .Where(l => l.StartsWith("Debug.Log", StringComparison.Ordinal)).ToList();
                actionNudge = _settings.consoleOutputInstructions + "\nTarget: " + consoleTarget + "\nDebug.Log lines already in it: " +
                              (logs.Count == 0 ? "none" : string.Join(" | ", logs));
                // 모델 답변이 흔들려도 사용자는 실제 코드에 무엇이 있는지 알 수 있다.
                if (logs.Count > 0)
                    AddInfo($"{System.IO.Path.GetFileName(consoleTarget)}에 이미 있는 로그입니다. Play하면 Console에 보입니다:\n" + string.Join("\n", logs));
            }
            else if (codePath != null && await PrefetchSourceForTask(codePath, mcpTools, ct))
            {
                lastRoundTools = ScriptSaveTool.ReadName;
                requestIntentNudge = true;
                actionNudge = "The ORIGINAL SOURCE of " + codePath + " has just been read. The requested text is written in this C# code, " +
                    "not in an Inspector field. " + (attachThenEdit
                        ? "FIRST call current_scene_add_component to attach this script to the object the user named, THEN call script_save "
                        : "Call script_save ") +
                    "with that SAME path and the COMPLETE edited file. Preserve unrelated code." + targetNote;
                if (FieldAdditionOnly(userRequest))
                    actionNudge += " Insert only the requested field declaration. Copy all methods exactly as written. Do not use the new field or add any conditions.";
            }
            else if (actionRequested && mcpTools.Any(t => t.Name == ScriptSaveTool.Name) &&
                (!mcpTools.Any(t => t.Name == "current_scene_get_info") || scriptTargeted) &&
                await PrefetchSourceForTask(userRequest, mcpTools, ct))
            {
                lastRoundTools = ScriptSaveTool.ReadName;
                requestIntentNudge = true;
                actionNudge = "The ORIGINAL SOURCE has just been read by a real script_read call in this request. " +
                    "Apply the latest requested source change now: call script_save with that SAME path and the COMPLETE edited file. " +
                    "Preserve unrelated code. Saving is only a proposal and will require user approval. " +
                    "Do not explain how to call tools, repeat an earlier Inspector-only restriction, or output tool_response." +
                    RequestedColorApiFacts(userRequest);
            }
            // 질문처럼 말해도 기존 스크립트의 코드 이야기면 원본을 읽어 준다(초보자는 경로를 모른다).
            else if (!actionRequested && _settings.prefetchSourceForCodeQuestion &&
                (referenced ?? selectedPath ?? NamedScriptQuestionTarget(userRequest)) is string askedPath &&
                await PrefetchSourceForTask(askedPath, mcpTools, ct))
            {
                lastRoundTools = ScriptSaveTool.ReadName;
                requestIntentNudge = true;
                actionNudge = "The ORIGINAL SOURCE of " + askedPath + " has just been read, so do not search for the file. " +
                    "If the user wants this code change, call script_save with that SAME path and the COMPLETE edited file " +
                    "(saving requires user approval). If the user is only asking a question, answer it from this source." +
                    targetNote;
            }
            else if (!scriptTargeted && await PrefetchSceneInfoForTask(userRequest, mcpTools, ct))
            {
                lastRoundTools = "current_scene_get_info";
                executedCalls["current_scene_get_info|{}"] = 0;
            }

            for (int round = 0; ; round++)
            {
                ct.ThrowIfCancellationRequested();
                _status = $"{_settings.model} 응답 대기…";
                Repaint();

                var messages = BuildMessagesForTools(mcpTools);
                if (requestRecovery && recoveryText != null)
                    messages.Add(new JObject { ["role"] = "system", ["content"] = recoveryText });
                else if (requestRecovery)
                    messages.Add(new JObject { ["role"] = "system", ["content"] = (lastRoundTools ?? "").Contains(ScriptSaveTool.ReadName)
                        ? "Your previous response printed edited code inside a tool_response tag; that is not a tool call and nothing was saved. " +
                          "You already have the original source. Call script_save now with the SAME path and code = the complete edited file. Do not output tool_response tags."
                        : "Your previous response contained a fabricated tool_response, not an executed tool result. " +
                          "tool_response is not a callable tool. For a source edit, call script_read first, then script_save with the actual source. " +
                          "For component or Inspector changes, call current_scene_get_info with the object name, then current_scene_get_components, then the appropriate change tool. " +
                          "Output only a real call JSON with name and arguments; never wrap it in a response field, print tool_response tags, or invent observations." });
                requestRecovery = false;
                recoveryText = null;
                if (requestIntentNudge)
                    messages.Add(new JObject { ["role"] = "system", ["content"] = actionNudge ?? _settings.intentOnlyNudge ?? "" });
                requestIntentNudge = false;
                ChatTranscriptLog.Write(_settings, "request", new JObject
                {
                    ["round"] = round, ["model"] = _settings.model, ["numPredict"] = Math.Max(1, _settings.numPredict),
                    ["tools"] = new JArray(mcpTools.Select(t => t.Name)),
                    ["messages"] = messages.DeepClone(),
                });
                if (!await OllamaClient.IsModelLoadedAsync(_settings, ct))
                {
                    _loadingSince = EditorApplication.timeSinceStartup;
                    _scrollToBottom = true;
                    Repaint();
                }
                OllamaChatResponse res;
                try { res = await OllamaClient.ChatAsync(_settings, messages, toolsJson, ct); }
                finally { _loadingSince = 0; }
                ct.ThrowIfCancellationRequested();
                ChatTranscriptLog.Write(_settings, "response", new JObject
                {
                    ["round"] = round, ["seconds"] = res.Seconds, ["promptTokens"] = res.PromptTokens, ["outputTokens"] = res.OutputTokens,
                    ["rawContent"] = res.Content, ["rawMessage"] = res.RawMessage?.DeepClone(),
                    ["doneReason"] = res.DoneReason, ["hitTokenLimit"] = res.HitTokenLimit,
                });
                _status = $"{res.Seconds:0.0}s · 입력 {res.PromptTokens} / 출력 {res.OutputTokens} 토큰";

                // A length-limited response can contain valid-looking calls followed by incomplete source.
                // Stop before both native-call handling and text parsing; never retry this response automatically.
                if (res.HitTokenLimit)
                {
                    var warning = $"Ollama 생성 토큰 상한 ({Math.Max(1, _settings.numPredict)})" +
                        "에 도달해 응답을 중단했습니다. 이 응답의 도구 호출·스크립트 저장은 실행하지 않았습니다. " +
                        "이전 단계의 실행 여부는 도구 내역을 확인하세요. 요청 범위를 줄이거나 Settings의 Num Predict를 조절하세요.";
                    _entries.Add(new Entry { role = Role.Assistant, content = warning });
                    AddInfo(warning, true);
                    _scrollToBottom = true;
                    Repaint();
                    return;
                }

                if (IsFabricatedResponse(res.Content, res.ToolCalls))
                {
                    // 지어낸 응답은 모델 기록에 넣지 않는다. 예전에는 자리표시 문장을 assistant 메시지로 넣었는데,
                    // 모델이 다음 라운드에 그 문장을 그대로 따라 써서 성공한 작업이 실패처럼 보였다(2026-12-02 로그).
                    bool echoAfterTool = LastToolRoundSucceeded() && !(lastRoundTools ?? "").Contains(ScriptSaveTool.ReadName);
                    AddInfo(echoAfterTool ? "모델이 실제 도구 결과를 <tool_response>로 다시 출력해 버리고 요약을 요청합니다."
                                          : "가짜 tool_response를 차단했습니다. 실제 도구 결과가 아닙니다.", true);
                    if (mcpTools.Count > 0 && unverifiedRetries < _settings.maxUnverifiedResponseRetries && round < _settings.maxToolRounds)
                    {
                        unverifiedRetries++;
                        requestRecovery = true;
                        if (echoAfterTool) recoveryText = _settings.echoSummaryNudge;
                        continue;
                    }
                    _entries.Add(new Entry { role = Role.Assistant, content = ToolOnlyFallbackAnswer() });
                    _scrollToBottom = true;
                    Repaint();
                    return;
                }

                var calls = res.ToolCalls;
                var content = res.Content;
                if (calls != null && calls.Count == 0) calls = null;
                if (calls == null && _settings.parseTextToolCalls && mcpTools.Count > 0)
                {
                    calls = TryParseTextToolCall(content, mcpTools, out var onlyCalls, lastRoundTools);
                    if (calls != null && onlyCalls) content = "";
                }

                ChatTranscriptLog.Write(_settings, "parsed", new JObject
                {
                    ["round"] = round, ["content"] = content,
                    ["calls"] = calls?.DeepClone(), ["parsedFromText"] = res.ToolCalls == null && calls != null,
                });
                _entries.Add(new Entry
                {
                    role = Role.Assistant,
                    content = content,
                    toolCallsJson = calls?.ToString(Formatting.None),
                    assistantMessageJson = res.RawMessage?.ToString(Formatting.None),
                });
                _scrollToBottom = true;
                Repaint();

                if (calls == null)
                {
                    if (mcpTools.Count > 0 && Regex.IsMatch(content ?? "", @"<\|?tool_response\|?>", RegexOptions.IgnoreCase) &&
                        unverifiedRetries < _settings.maxUnverifiedResponseRetries && round < _settings.maxToolRounds)
                    {
                        unverifiedRetries++;
                        requestRecovery = true;
                        AddInfo("Unverified tool_response: requesting a real tool call.", true);
                        continue;
                    }
                    // Stop an exact repeated plain answer in this request; keep tool-error retries unchanged.
                    int currentUserIndex = _entries.FindLastIndex(e => e.role == Role.User);
                    bool repeatedPlainAnswer = !string.IsNullOrWhiteSpace(content) && currentUserIndex >= 0 &&
                        _entries.Skip(currentUserIndex + 1).Take(_entries.Count - currentUserIndex - 2)
                            .Any(e => e.role == Role.Assistant && string.IsNullOrEmpty(e.toolCallsJson) &&
                                string.Equals((e.content ?? "").Trim(), content.Trim(), StringComparison.Ordinal));
                    // 요청한 오브젝트가 씬에 없다는 답은 올바른 결론이므로, 씬 목록으로 확인되면 재촉하거나 반복으로 막지 않는다.
                    var missingObject = actionRequested && !mutationAttempted
                        ? ConfirmedMissingObject(userRequest, content, repeatedPlainAnswer || intentRetries >= _settings.maxIntentOnlyRetries) : null;
                    if (missingObject != null)
                    {
                        _entries[_entries.Count - 1].content = $"현재 씬에 '{missingObject}' 오브젝트가 없습니다. 변경한 것은 없습니다.";
                        AddInfo("이번 요청의 실제 씬 목록으로 대상이 없는 것을 확인했습니다.");
                        return;
                    }
                    if (repeatedPlainAnswer)
                    {
                        _entries[_entries.Count - 1].content = "같은 답변이 반복되어 여기서 멈췄습니다. 요청을 다시 표현하거나 필요한 대상을 구체적으로 지정해 주세요.";
                        AddInfo("같은 일반 답변 반복을 감지해 추가 모델 호출을 중단했습니다.", true);
                        return;
                    }
                    // "이름을 바꾸고 실행하겠습니다"처럼 예고만 하고 호출이 없으면 루프가 그대로 끝나므로 한 번 더 호출을 요청한다.
                    var confirmedNoOp = actionRequested && !mutationAttempted
                        ? ConfirmUnchangedInspectorValue(userRequest, mcpTools) : null;
                    if (confirmedNoOp != null)
                    {
                        _entries[_entries.Count - 1].content = confirmedNoOp;
                        AddInfo("이번 요청의 실제 Inspector 조회로 이미 설정된 값을 확인했습니다.");
                        return;
                    }
                    // 코드 블록만 출력하고 script_save를 안 부른 경우(2026-12-02 '주석 추가 후 저장' 실패): 저장 호출을 콕 집어 다시 요청한다.
                    bool codeWithoutSave = mcpTools.Any(t => t.Name == ScriptSaveTool.Name) && !mutationAttempted &&
                        _readPathsThisTurn.Count > 0 && s_codeBlock.IsMatch(content ?? "") &&
                        (actionRequested || MatchesActionRequest(userRequest, _settings.sourceEditRequestPattern));
                    // 앱 가드가 고칠 수 있는 이유로 변경 호출을 되돌렸는데 모델이 재호출 없이 끝내면, 그 이유를 들어 한 번 더 요청한다.
                    if (lastCorrectableError != null && !mutationSucceeded && intentRetries < _settings.maxIntentOnlyRetries && round < _settings.maxToolRounds)
                    {
                        intentRetries++;
                        requestIntentNudge = true;
                        actionNudge = "Your last change call was REJECTED and nothing changed: " + Clip(lastCorrectableError, 600) +
                                      " Fix exactly that and call the tool again now. Output only the call JSON.";
                        lastCorrectableError = null;
                        AddInfo($"되돌린 변경 호출을 고쳐서 다시 부르도록 요청합니다 ({intentRetries}/{_settings.maxIntentOnlyRetries}).");
                        continue;
                    }
                    // 여러 대상 중 일부만 실패한 채 답하면, 실패한 것만 한 번 더 요청한다(사용자 취소는 제외).
                    var failed = _settings.handleMultiTargetChanges && successfulMutations > 0
                        ? UnresolvedFailedChanges() : new List<(string line, bool cancelled)>();
                    var retryable = failed.Where(f => !f.cancelled).Select(f => f.line).ToList();
                    if (retryable.Count > 0 && !partialRetried && intentRetries < _settings.maxIntentOnlyRetries && round < _settings.maxToolRounds)
                    {
                        partialRetried = true;
                        intentRetries++;
                        requestIntentNudge = true;
                        actionNudge = "Some requested changes FAILED and are NOT applied:\n" + string.Join("\n", retryable) +
                                      "\nFix and call only those again now. Do not repeat the calls that already succeeded.";
                        AddInfo($"실패한 변경만 다시 요청합니다 ({intentRetries}/{_settings.maxIntentOnlyRetries}).");
                        continue;
                    }
                    if (codeWithoutSave && intentRetries < _settings.maxIntentOnlyRetries && round < _settings.maxToolRounds)
                    {
                        intentRetries++;
                        requestIntentNudge = true;
                        actionNudge = _settings.codeWithoutSaveNudge;
                        AddInfo($"코드만 출력하고 저장 호출이 없어 script_save를 다시 요청합니다 ({intentRetries}/{_settings.maxIntentOnlyRetries}).");
                        continue;
                    }
                    // 대상·값이 빠진 변경 요청에 모델이 되묻는 것은 정상 동작이므로 재요청·차단하지 않는다.
                    bool clarifying = _settings.allowClarifyingQuestion && actionRequested && !mutationAttempted && IsQuestion(content);
                    bool missingAction = actionRequested && !mutationAttempted && !clarifying;
                    if (mcpTools.Count > 0 && (missingAction || (!mutationAttempted && !clarifying && IsIntentOnly(content))) &&
                        intentRetries < _settings.maxIntentOnlyRetries && round < _settings.maxToolRounds)
                    {
                        intentRetries++;
                        requestIntentNudge = true;
                        actionNudge = missingAction ? _settings.actionRequestNudge : null;
                        AddInfo($"요청한 작업의 도구 호출이 없어 다시 요청합니다 ({intentRetries}/{_settings.maxIntentOnlyRetries}).");
                        continue;
                    }
                    // 붙이기만 성공하고 코드는 저장하지 않은 채 끝나면 완료로 보이므로 한 번 더 요청하고, 안 되면 사실대로 알린다.
                    if (codePath != null && !saveAttempted && successfulMutations > 0)
                    {
                        if (!saveRequestedAgain && round < _settings.maxToolRounds)
                        {
                            saveRequestedAgain = true;
                            requestIntentNudge = true;
                            actionNudge = _settings.codeWithoutSaveNudge;
                            AddInfo("코드가 아직 저장되지 않아 script_save를 다시 요청합니다.");
                            continue;
                        }
                        _entries[_entries.Count - 1].content = "스크립트 코드는 바뀌지 않았습니다.\n실행한 변경:\n" +
                                                               string.Join("\n", SuccessSummaryLines());
                        AddInfo("script_save가 호출되지 않았습니다.", true);
                        return;
                    }
                    if (failed.Count > 0)
                    {
                        _entries[_entries.Count - 1].content = KeepNotFoundSentences(
                            _entries[_entries.Count - 1].content,
                            PartialChangeSummary(failed.Select(f => f.line)));
                        AddInfo("일부 변경이 실패해 성공·실패를 나눠 표시했습니다.", true);
                        return;
                    }
                    var modelAnswer = _entries[_entries.Count - 1].content;
                    if (mutationSucceeded)
                    {
                        var verified = VerifiedFieldChangeSummary();
                        if (verified != null) _entries[_entries.Count - 1].content = verified;
                        // 가드가 거절한 뒤 재호출로 성공했는데 모델이 그 오류 문구를 최종 답변으로 되풀이하면(12-04 로그) 실제 성공 결과로 바꾼다.
                        var resolved = _settings.replaceResolvedErrorEcho ? ResolvedErrorEchoAnswer(_entries[_entries.Count - 1].content) : null;
                        if (resolved != null)
                        {
                            _entries[_entries.Count - 1].content = resolved;
                            AddInfo("이미 해결된 도구 오류를 되풀이한 답변을 실제 성공 결과로 바꿨습니다.");
                        }
                        else if (_settings.verifyFinalAnswer)
                        {
                            // 결과와 맞지 않는 답변(도구를 호출하라고 함, '이미' 했다고 함, 태그·오류 문구, 내용 없는 '작업 완료')을 도구 결과로 바로잡는다.
                            var checkedAnswer = CheckFinalAnswer(_entries[_entries.Count - 1].content, out var why);
                            if (checkedAnswer != null)
                            {
                                _entries[_entries.Count - 1].content = checkedAnswer;
                                AddInfo($"답변을 도구 결과와 대조해 바로잡았습니다: {why}.");
                            }
                        }
                    }
                    if (mutationSucceeded && _settings.handleMultiTargetChanges)
                        _entries[_entries.Count - 1].content = KeepNotFoundSentences(modelAnswer, _entries[_entries.Count - 1].content);
                    if (_settings.verifyFinalAnswer)
                    {
                        var withConsole = ConsoleSummaryIfMissing(_entries[_entries.Count - 1].content, userRequest);
                        if (withConsole != null)
                        {
                            _entries[_entries.Count - 1].content = withConsole;
                            AddInfo("콘솔 질문에 내용이 없는 답변이라 실제 콘솔 결과 요약을 붙였습니다.");
                        }
                    }
                    if (actionRequested && !mutationSucceeded && !clarifying)
                    {
                        // Do not leave an unverified completion claim in the visible answer or future model history.
                        var notExecutedAnswer =
                            "요청한 변경의 성공이 확인되지 않았습니다. " +
                            (mutationAttempted ? "변경 도구가 성공하지 못했습니다. 도구 내역의 오류·취소 사유를 확인하세요."
                                               : "변경 도구를 호출하지 않아 실행되지 않았습니다.");
                        _entries[_entries.Count - 1].content = _settings.handleMultiTargetChanges
                            ? KeepNotFoundSentences(_entries[_entries.Count - 1].content, notExecutedAnswer)
                            : notExecutedAnswer;
                        AddInfo("변경 성공 결과가 없어 완료 응답을 차단했습니다.", true);
                        return;
                    }
                    if (Regex.IsMatch(content ?? "", @"<\|?tool_response\|?>", RegexOptions.IgnoreCase))
                        AddInfo("Unverified tool_response: no matching tool was executed for this response.", true);
                    // 이번 질문에서 도구를 한 번도 실행하지 않았을 때만 경고한다(도구 결과 뒤의 마무리 답변에는 붙이지 않음).
                    if (mcpTools.Count > 0 && lastRoundTools == null)
                        AddInfo("MCP 호출 없음: 이 응답에서 주장하는 실행 결과는 확인되지 않았습니다.");
                    // 도구가 하나도 없으면 모델은 Unity를 만질 수 없는데도 "했습니다"라고 답할 수 있다 → 항상 눈에 띄게 경고.
                    if (mcpTools.Count == 0)
                        AddInfo(!_settings.useMcpTools
                            ? "도구 OFF 상태라 도구 없이 답했습니다. 씬은 실제로 바뀌지 않았습니다. 상단 '연결 + 도구 ON'을 누른 뒤 다시 보내세요."
                            : "MCP가 연결되어 있지 않아 도구 없이 답했습니다. 씬은 실제로 바뀌지 않았습니다. 상단 '연결 + 도구 ON'을 누른 뒤 다시 보내세요.", true);
                    return;
                }
                if (round >= _settings.maxToolRounds)
                {
                    // 실행하지 않은 호출을 기록하기 전에 요약해야 실패 목록에 섞이지 않는다.
                    var stopped = StoppedAnswer($"도구 호출 최대 횟수({_settings.maxToolRounds})에 도달해 멈췄습니다.");
                    foreach (var call in calls)
                        _entries.Add(new Entry { role = Role.Tool,
                            toolName = (string)call["function"]?["name"] ?? "",
                            content = "Not executed: maximum tool rounds reached.", isError = true });
                    AddInfo($"도구 호출 최대 횟수({_settings.maxToolRounds})에 도달해 멈췄습니다.", true);
                    _entries.Add(new Entry { role = Role.Assistant, content = stopped });
                    return;
                }
                int successesBeforeBatch = successfulMutations;
                bool repeatedFailure = false;

                // 이 응답을 만들기 전에 모델이 실제로 받은 sceneHandle만 인정한다(같은 묶음의 get_info 결과는 모델이 아직 못 봤다).
                var knownHandles = CollectReceivedSceneHandles();
                bool infoInBatch = calls.Any(c => (string)c["function"]?["name"] == "current_scene_get_info");
                lastRoundTools = string.Join(" ", calls.Select(c => (string)c["function"]?["name"]));
                string attachedInfo = null;   // 거절 시 함께 돌려줄 get_info 결과(묶음당 1회 조회)
                string batchHandle = null;    // 이 묶음에서 앞서 실행된 get_info가 돌려준 sceneHandle

                foreach (var call in calls)
                {
                    ct.ThrowIfCancellationRequested();
                    var fn = call["function"] as JObject ?? new JObject();
                    var name = (string)fn["name"] ?? "";
                    var args = NormalizeArgs(fn["arguments"]);
                    // 작은 모델은 get_info → 변경 호출을 한 번에 보내며 sceneHandle에 자리표시자를 넣는다.
                    // 같은 묶음에서 get_info가 먼저 실제로 실행됐다면 그 값으로 바꿔 실행한다(결과에 대체 사실을 적어 모델에 알린다).
                    string substituted = null;
                    if (_settings.fillSceneHandleFromBatchInfo && batchHandle != null && CurrentSceneTools.IsMutation(name))
                    {
                        var given = (string)args["sceneHandle"];
                        if (string.IsNullOrEmpty(given) || !knownHandles.Contains(given))
                        {
                            substituted = given ?? "";
                            args["sceneHandle"] = batchHandle;
                        }
                    }
                    var entry = new Entry { role = Role.Tool, toolName = name, toolArgs = args.ToString(Formatting.Indented), content = null };
                    _entries.Add(entry);
                    _scrollToBottom = true;

                    // 같은 요청 안에서 같은 인자로 이미 성공한 호출은 다시 실행하지 않는다(변경은 중복 적용 방지, 조회는 그 사이 변경이 없을 때만).
                    var signature = name + "|" + args.ToString(Formatting.None);
                    if (_settings.skipRepeatedToolCalls && executedCalls.TryGetValue(signature, out var mutationsAtCall) &&
                        (IsChangeTool(name) || mutationsAtCall == successfulMutations))
                    {
                        entry.content = "Not executed again: this exact call already succeeded earlier in this request and its real result is above. " +
                            (IsChangeTool(name) ? "The change is already applied. " : "") + "Do not repeat it; answer the user now based on that result.";
                        LogToolEntry(entry, "duplicate");
                        continue;
                    }

                    var reversed = name == "current_scene_set_parent" ? CheckParentDirection(userRequest, args) : null;
                    if (reversed != null)
                    {
                        entry.isError = true;
                        entry.content = reversed;
                        lastCorrectableError = reversed;
                        AddInfo("요청과 부모/자식이 반대인 set_parent 호출을 실행하지 않고 되돌렸습니다.", true);
                        LogToolEntry(entry, "guard");
                        continue;
                    }

                    if (_settings.guardUnrequestedSceneTargets && CurrentSceneTools.IsMutation(name) && args["target"] != null)
                    {
                        var sceneInfo = CurrentTurnTools().Where(e => e.toolName == "current_scene_get_info" && !e.isError)
                            .Select(e => ParseResult(e.content)).FirstOrDefault(r => r != null && r["objects"] is JArray &&
                                r["filter"] == null && (bool?)r["truncated"] != true);
                        var targetGuard = GuardUnrequestedSceneTarget(userRequest, sceneInfo, (string)args["target"]);
                        if (targetGuard != null)
                        {
                            entry.isError = true;
                            entry.content = targetGuard;
                            lastCorrectableError = targetGuard;
                            AddInfo("요청에서 확인되지 않은 오브젝트 변경을 실행 전에 막았습니다.", true);
                            LogToolEntry(entry, "guard");
                            continue;
                        }
                    }

                    // 저장하면 컴파일로 요청이 끝나므로, 붙이기도 요청했으면 먼저 붙이게 한 번 되돌린다.
                    if (name == ScriptSaveTool.Name && attachThenEdit && !saveHeldForAttach &&
                        !CurrentTurnTools().Any(e => !e.isError && e.toolName == "current_scene_add_component"))
                    {
                        saveHeldForAttach = true;
                        heldSave = (JObject)args.DeepClone();
                        entry.isError = true;
                        entry.content = "Not executed yet: saving ends this request. First call current_scene_add_component with " +
                                        "type = " + System.IO.Path.GetFileNameWithoutExtension(codePath) +
                                        " on the object the user named (use sceneHandle and ID from current_scene_get_info). Then call script_save again.";
                        lastCorrectableError = entry.content;
                        AddInfo("붙이기를 먼저 하도록 script_save를 잠시 되돌렸습니다.");
                        LogToolEntry(entry, "guard");
                        continue;
                    }

                    var guard = CheckSceneHandleOrder(name, args, knownHandles, infoInBatch);
                    if (guard != null)
                    {
                        entry.isError = true;
                        // 작은 모델은 "get_info를 먼저 부르라"는 안내만으로는 다음 단계로 못 넘어가는 경우가 많아,
                        // 읽기 전용 get_info 결과를 거절 메시지에 붙여 바로 실제 값으로 다시 호출하게 한다.
                        if (attachedInfo == null && mcpTools.Any(t => t.Name == "current_scene_get_info"))
                        {
                            var infoEntry = new Entry { role = Role.Tool, toolName = "current_scene_get_info" };
                            var text = await ExecuteTool("current_scene_get_info", new JObject(), mcpTools, ct, infoEntry);
                            attachedInfo = infoEntry.isError ? "" : text;
                        }
                        if (!string.IsNullOrEmpty(attachedInfo))
                        {
                            entry.carriesSceneInfo = true;
                            entry.content = guard + "\nThe current_scene_get_info result is attached below. Call " + name +
                                            " again now, using the exact sceneHandle (and object IDs) from it.\n\n" + attachedInfo;
                        }
                        else entry.content = guard + " Call current_scene_get_info alone first, wait for its result, then call " + name +
                                             " again with the exact sceneHandle and object IDs from that result.";
                        LogToolEntry(entry, "guard");
                        continue;
                    }

                    try { entry.content = await ExecuteTool(name, args, mcpTools, ct, entry); }
                    catch (OperationCanceledException)
                    {
                        entry.isError = true;
                        entry.content = "Cancelled. If execution started, server completion is unknown. Do not assume success.";
                        LogToolEntry(entry, "cancelled");
                        throw;
                    }
                    if (name == ScriptSaveTool.Name) saveAttempted = true;
                    if (IsChangeTool(name))
                    {
                        mutationAttempted = true;
                        mutationSucceeded = !entry.isError; // A later failed change must not inherit an earlier success.
                        if (!entry.isError) successfulMutations++;
                        lastCorrectableError = entry.isError && IsCorrectableRejection(entry.content) ? entry.content : null;
                    }
                    // 앱이 원본을 붙여 거절했으면, 그 전에 재요청을 다 썼어도 다시 저장할 기회를 한 번 준다.
                    if (_sourceAttachedThisTurn && !retryRefunded && name == ScriptSaveTool.Name && entry.isError)
                    {
                        retryRefunded = true;
                        if (intentRetries > 0) intentRetries--;
                        lastCorrectableError = lastCorrectableError?.Split('\n')[0];   // 원본은 도구 결과에 있으므로 첫 줄만 되풀이
                    }
                    if (!entry.isError) executedCalls[signature] = successfulMutations;
                    else if (IsChangeTool(name))
                    {
                        failedCalls.TryGetValue(signature, out var times);
                        failedCalls[signature] = ++times;
                        if (_settings.maxIdenticalFailures > 0 && times >= _settings.maxIdenticalFailures) repeatedFailure = true;
                    }
                    LogToolEntry(entry, "executed");
                    if (substituted != null)
                        entry.content = $"[sceneHandle '{substituted}' was replaced with '{batchHandle}' from the current_scene_get_info call earlier in this batch.]\n" + entry.content;
                    if (name == "current_scene_get_info" && !entry.isError && entry.content != null)
                    {
                        var m = s_sceneHandle.Match(entry.content);
                        if (m.Success) { batchHandle = m.Groups[1].Value; knownHandles.Add(batchHandle); }
                    }
                }

                // 붙이기에 성공하면 보류했던 저장을 이어서 실행한다(저장 승인 패널은 그대로 뜬다).
                if (heldSave != null && !saveAttempted &&
                    CurrentTurnTools().Any(e => !e.isError && e.toolName == "current_scene_add_component"))
                {
                    var call = new JArray(new JObject { ["function"] = new JObject {
                        ["name"] = ScriptSaveTool.Name, ["arguments"] = heldSave.DeepClone() } });
                    _entries.Add(new Entry { role = Role.Assistant, content = "붙였으니 보류한 코드를 저장합니다.",
                        toolCallsJson = call.ToString(Formatting.None) });
                    var entry = new Entry { role = Role.Tool, toolName = ScriptSaveTool.Name, toolArgs = heldSave.ToString(Formatting.Indented) };
                    _entries.Add(entry);
                    saveAttempted = mutationAttempted = true;
                    entry.content = await ExecuteTool(ScriptSaveTool.Name, heldSave, mcpTools, ct, entry);
                    mutationSucceeded = !entry.isError;
                    if (!entry.isError) successfulMutations++;
                    lastCorrectableError = entry.isError && IsCorrectableRejection(entry.content) ? entry.content : null;
                    LogToolEntry(entry, "held_save");
                    heldSave = null;
                }

                // 스크립트를 저장했으면 곧 컴파일(도메인 리로드)로 연결이 끊기므로 여기서 질문을 마친다.
                if (_savedPathThisTurn != null)
                {
                    if (testInvoker == null) EditorApplication.delayCall += ScriptSaveTool.Import;
                    return;
                }
                if (repeatedFailure && successfulMutations == successesBeforeBatch)
                {
                    AddInfo("같은 변경 호출이 반복해서 실패해 멈췄습니다.", true);
                    _entries.Add(new Entry { role = Role.Assistant, content = StoppedAnswer("같은 변경 호출이 반복해서 실패해 멈췄습니다.") });
                    _scrollToBottom = true;
                    Repaint();
                    return;
                }
            }
        }

        /// <summary>모델의 최종 답변 없이 멈출 때 보여줄 답: 이번 요청의 도구 결과만 근거로 쓴다.</summary>
        internal string StoppedAnswer(string reason)
        {
            var failed = UnresolvedFailedChanges().Select(f => f.line).ToList();
            bool anySuccess = CurrentTurnTools().Any(e => !e.isError && IsChangeTool(e.toolName) &&
                                                          !(e.content ?? "").StartsWith("Not executed"));
            if (anySuccess && failed.Count > 0) return reason + "\n" + PartialChangeSummary(failed);
            if (anySuccess) return reason + "\n변경한 항목(도구 결과 기준):\n" + string.Join("\n", SuccessSummaryLines());
            return reason + "\n변경된 것이 없습니다." + (failed.Count > 0 ? "\n실패:\n" + string.Join("\n", failed) : "");
        }

        void LogToolEntry(Entry e, string stage) =>
            ChatTranscriptLog.Write(_settings, "tool", new JObject
            {
                ["stage"] = stage, ["name"] = e.toolName, ["args"] = e.toolArgs, ["isError"] = e.isError, ["content"] = e.content,
            });

        /// <summary>현재 요청에서 가장 최근 도구 묶음이 모두 성공했는지(도구를 아직 안 불렀으면 false).</summary>
        bool LastToolRoundSucceeded()
        {
            int start = _entries.FindLastIndex(e => e.role == Role.User);
            var tools = new List<Entry>();
            for (int i = _entries.Count - 1; i > start; i--)
            {
                if (_entries[i].role == Role.Tool) tools.Add(_entries[i]);
                else if (_entries[i].role == Role.Assistant) { if (tools.Count > 0) break; }
            }
            return tools.Count > 0 && tools.All(e => !e.isError);
        }

        /// <summary>
        /// 최종 답변이 이번 요청의 도구 오류 문구를 되풀이하고, 그 오류 뒤에 같은 도구가 성공했다면 성공 결과 요약을 돌려준다.
        /// 해결되지 않은 오류(뒤에 같은 도구 성공 없음)는 그대로 둔다. 해당 없으면 null.
        /// </summary>
        internal string ResolvedErrorEchoAnswer(string answer)
        {
            if (string.IsNullOrWhiteSpace(answer)) return null;
            int start = _entries.FindLastIndex(e => e.role == Role.User);
            var turn = _entries.Skip(start + 1).Where(e => e.role == Role.Tool && !string.IsNullOrEmpty(e.toolName)).ToList();
            static string Core(string s) => Regex.Replace(s ?? "", @"^\s*도구 오류:\s*", "").Trim();
            bool echoed = turn.Where(e => e.isError).Any(e =>
            {
                var core = Core(e.content);
                var probe = core.Length > 40 ? core.Substring(0, 40) : core;
                if (probe.Length < 12 || answer.IndexOf(probe, StringComparison.OrdinalIgnoreCase) < 0) return false;
                int at = turn.IndexOf(e);
                return turn.Skip(at + 1).Any(x => !x.isError && x.toolName == e.toolName);
            });
            if (!echoed) return null;
            var lines = SuccessSummaryLines();
            return lines.Count == 0 ? null
                : "변경했습니다(도구 결과 기준). 첫 호출은 인자 오류로 거절됐고 다시 호출해 성공했습니다.\n" + string.Join("\n", lines);
        }

        /// <summary>
        /// 이번 요청에서 실패했고 뒤에 같은 도구·같은 대상의 성공이 없는 변경 호출. 대상은 오브젝트 이름 기준(근사):
        /// 같은 오브젝트의 다른 필드가 성공하면 해결된 것으로 본다.
        /// </summary>
        internal List<(string line, bool cancelled)> UnresolvedFailedChanges()
        {
            var turn = CurrentTurnTools();
            string TargetOf(Entry e)
            {
                try { var a = JObject.Parse(e.toolArgs ?? "{}"); return ObjectNameOf((string)a["target"] ?? (string)a["name"] ?? ""); }
                catch (JsonException) { return ""; }
            }
            var result = new List<(string key, string line, bool cancelled)>();
            for (int i = 0; i < turn.Count; i++)
            {
                var e = turn[i];
                if (!e.isError || !IsChangeTool(e.toolName)) continue;
                var target = TargetOf(e);
                var error = Regex.Replace(e.content ?? "", @"^\s*도구 오류:\s*", "");
                JObject args = null;
                try { args = JObject.Parse(e.toolArgs ?? "{}"); } catch (JsonException) { }
                var field = (string)args?["field"] ?? "";
                // Transform의 set_field가 실패해도 같은 대상의 set_transform이 성공하면 해결된 것이다.
                bool transformField = e.toolName == "current_scene_set_field" &&
                                      ((string)args?["component"] ?? "").EndsWith("Transform", StringComparison.OrdinalIgnoreCase);
                // 부모/자식이 반대라 되돌린 호출은 고쳐 부르면 target이 달라진다.
                bool anyTarget = error.StartsWith("Not executed: parent/child");
                if (turn.Skip(i + 1).Any(x => !x.isError &&
                        (x.toolName == e.toolName || (transformField && x.toolName == "current_scene_set_transform")) &&
                        (anyTarget || string.Equals(TargetOf(x), target, StringComparison.OrdinalIgnoreCase)))) continue;
                var key = e.toolName + "|" + target.ToLowerInvariant() + "|" + field;
                result.RemoveAll(r => r.key == key);
                var what = field.Length > 0 ? target + "." + field : target;
                result.Add((key, $"- {e.toolName} {what}: {Clip(error.Split('\n')[0], 120)}",
                    Regex.IsMatch(error, "취소|거부|Cancelled|denied", RegexOptions.IgnoreCase)));
            }
            return result.Select(r => (r.line, r.cancelled)).ToList();
        }

        internal string PartialChangeSummary(IEnumerable<string> failedLines)
        {
            var done = SuccessSummaryLines();
            done.AddRange(CurrentTurnTools()
                .Where(e => !e.isError && IsChangeTool(e.toolName) && !CurrentSceneTools.IsMutation(e.toolName))
                .Select(e => "- " + e.toolName).Distinct());
            return "일부만 변경했습니다(도구 결과 기준).\n성공:\n" + string.Join("\n", done) +
                   "\n실패:\n" + string.Join("\n", failedLines);
        }

        /// <summary>답변을 도구 결과로 바꾸면 '○○는 찾지 못했습니다' 안내가 사라지므로 그 문장은 덧붙여 남긴다.</summary>
        internal string KeepNotFoundSentences(string modelAnswer, string finalAnswer)
        {
            var result = finalAnswer ?? "";
            var request = _entries.LastOrDefault(e => e.role == Role.User)?.content ?? "";
            var uncalledExplicitMissing = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (!string.IsNullOrWhiteSpace(_settings.explicitMissingObjectPattern))
            {
                try
                {
                    foreach (Match m in Regex.Matches(request, _settings.explicitMissingObjectPattern, RegexOptions.IgnoreCase))
                    {
                        var name = m.Groups["name"].Success ? m.Groups["name"].Value.Trim() : "";
                        if (name.Length == 0) continue;
                        bool wasAttempted = CurrentTurnTools().Where(e => IsChangeTool(e.toolName)).Any(e =>
                        {
                            JObject args = null;
                            try { args = JObject.Parse(e.toolArgs ?? "{}"); } catch (JsonException) { }
                            var target = ObjectNameOf((string)args?["target"] ?? (string)args?["name"] ?? "");
                            var leaf = target.Contains("/") ? target.Substring(target.LastIndexOf('/') + 1) : target;
                            return string.Equals(leaf, name, StringComparison.OrdinalIgnoreCase) ||
                                   Regex.IsMatch(leaf, @"(?:^|\s)" + Regex.Escape(name) + @"$", RegexOptions.IgnoreCase);
                        });
                        var note = $"{name}는 요청에서 없는 오브젝트로 지정되어 변경되지 않았습니다.";
                        if (!wasAttempted)
                        {
                            uncalledExplicitMissing.Add(name);
                            if (!result.Contains(note)) result = result.TrimEnd() + "\n" + note;
                        }
                    }
                }
                catch (ArgumentException) { /* A malformed optional detection pattern must not break chat completion. */ }
            }
            var kept = Regex.Split(modelAnswer ?? "", @"(?<=[.!?。])\s+|\n")
                .Select(x => x.Trim())
                .Where(x => x.Length > 0 && !x.Contains("도구 오류") && !x.Contains("tool_response") &&
                            MatchesActionRequest(x, _settings.notFoundSentencePattern) &&
                            !uncalledExplicitMissing.Any(name => x.IndexOf(name, StringComparison.OrdinalIgnoreCase) >= 0) &&
                            result.IndexOf(x, StringComparison.Ordinal) < 0)
                .ToList();
            return kept.Count == 0 ? result : result + "\n" + string.Join("\n", kept);
        }

        /// <summary>
        /// 모델이 없다고 답한 요청 속 이름이 이번 요청의 전체 씬 목록에도 없으면 그 이름, 확인할 수 없으면 null.
        /// 컴포넌트·스크립트 이름과 생성 요청은 제외한다. 요청에 실제로 있는 오브젝트도 있으면 afterRetry일 때만 인정한다(나머지 변경을 먼저 시도하도록).
        /// </summary>
        internal string ConfirmedMissingObject(string request, string answer, bool afterRetry)
        {
            if (string.IsNullOrWhiteSpace(request) || string.IsNullOrWhiteSpace(answer) || IsQuestion(answer) ||
                MatchesActionRequest(request, _settings.sceneObjectRequestPattern)) return null;
            var info = CurrentTurnTools().Where(e => !e.isError && e.toolName == "current_scene_get_info")
                .Select(e => ParseResult(e.content))
                .LastOrDefault(r => r?["objects"] is JArray && string.IsNullOrEmpty((string)r["filter"]) && (bool?)r["truncated"] != true);
            if (info == null) return null;
            var leaves = ((JArray)info["objects"]).OfType<JObject>().Select(o => (string)o["path"] ?? "")
                .Select(p => p.Substring(p.LastIndexOf('/') + 1)).Where(n => n.Length > 0).ToList();
            bool InRequest(string name) => Regex.IsMatch(request,
                @"(?<![\p{L}\p{N}_])" + Regex.Escape(name) + @"(?![A-Za-z0-9_])", RegexOptions.IgnoreCase);
            if (!afterRetry && leaves.Any(InRequest)) return null;
            foreach (var sentence in Regex.Split(answer, @"(?<=[.!?。])\s+|\n"))
            {
                if (!MatchesActionRequest(sentence, _settings.missingObjectAnswerPattern)) continue;
                foreach (Match m in Regex.Matches(sentence, @"['""‘“`](?<name>[^'""’”`]{1,60})['""’”`]|(?<name>[A-Za-z_][A-Za-z0-9_]*)"))
                {
                    var name = m.Groups["name"].Value.Trim();
                    if (name.Length == 0 || !InRequest(name)) continue;
                    if (leaves.Any(n => n.IndexOf(name, StringComparison.OrdinalIgnoreCase) >= 0)) continue;
                    if (NamedScripts(name).Length > 0 ||
                        TypeCache.GetTypesDerivedFrom<Component>().Any(c => string.Equals(c.Name, name, StringComparison.OrdinalIgnoreCase))) continue;
                    return name;
                }
            }
            return null;
        }

        internal static string GuardUnrequestedSceneTarget(string request, JObject sceneInfo, string target)
        {
            if (string.IsNullOrWhiteSpace(request) || string.IsNullOrWhiteSpace(target) || sceneInfo == null ||
                (bool?)sceneInfo["truncated"] == true || !(sceneInfo["objects"] is JArray objects)) return null;
            if (Regex.IsMatch(request, @"모든|전체|각각|\ball\b|\bevery\b", RegexOptions.IgnoreCase)) return null;

            bool Mentions(string path)
            {
                if (string.IsNullOrWhiteSpace(path)) return false;
                var leaf = path.Substring(path.LastIndexOf('/') + 1);
                bool Exact(string value) => Regex.IsMatch(request,
                    @"(?<![\p{L}\p{N}_])" + Regex.Escape(value) + @"(?:(?:은|는|이|가|을|를|에|의|으로|로|와|과|만|도|에서))?(?![\p{L}\p{N}_])",
                    RegexOptions.IgnoreCase);
                if (Exact(path) || Exact(leaf)) return true;
                foreach (Match token in Regex.Matches(leaf, @"[A-Za-z0-9_]+"))
                    if (Regex.IsMatch(request, @"(?<![A-Za-z0-9_])" + Regex.Escape(token.Value) + @"(?![A-Za-z0-9_])", RegexOptions.IgnoreCase))
                        return true;
                return false;
            }

            var requested = objects.OfType<JObject>().Where(o => Mentions((string)o["path"])).ToList();
            if (requested.Count == 0) return null; // 대명사·선택 오브젝트 요청은 여기서 제한하지 않는다.
            if (requested.Any(o => string.Equals((string)o["id"], target, StringComparison.Ordinal) ||
                                   string.Equals((string)o["path"], target, StringComparison.Ordinal))) return null;
            var names = requested.Select(o => (string)o["path"] ?? "?").ToArray();
            return "Not executed: target was not requested. The request names these existing object(s): " +
                   string.Join(", ", names) + ". Use only their IDs or paths from the fresh current_scene_get_info result.";
        }

        List<Entry> CurrentTurnTools()
        {
            int start = _entries.FindLastIndex(e => e.role == Role.User);
            return _entries.Skip(start + 1).Where(e => e.role == Role.Tool && !string.IsNullOrEmpty(e.toolName)).ToList();
        }

        static JObject ParseResult(string content)
        {
            var c = content ?? ""; int brace = c.IndexOf('{');
            if (brace < 0) return null;
            try { return JObject.Parse(c.Substring(brace)); } catch (JsonException) { return null; }
        }

        /// <summary>변경 도구 결과가 실제로 무언가를 바꿨는지(add/remove의 alreadyPresent/Absent, set_field의 changed=false는 아님).</summary>
        static bool RealChange(JObject r) => r == null || r["changed"] == null || r["changed"].Type == JTokenType.Object ||
                                            (r["changed"].Type == JTokenType.Boolean && (bool)r["changed"]);

        /// <summary>이번 요청에서 성공한 변경 도구를 사용자용 한국어 한 줄씩으로(도구 결과 값 기준).</summary>
        internal List<string> SuccessSummaryLines()
        {
            return CurrentTurnTools().Where(e => !e.isError && CurrentSceneTools.IsMutation(e.toolName)).Select(e =>
            {
                var r = ParseResult(e.content); JObject a = null;
                try { a = JObject.Parse(e.toolArgs ?? "{}"); } catch (JsonException) { }
                if (r == null) return null; // 결과가 JSON이 아니면(앱이 실행 안 함 등) 성공 근거가 아님
                var ch = r["changed"] as JObject;
                var path = (string)ch?["path"] ?? (string)r["target"] ?? (string)a?["target"] ?? "?";
                switch (e.toolName)
                {
                    case "current_scene_create":
                        return $"- {path} 생성, 위치 {Vec(ch?["position"])}" + (r["duplicateName"] != null && r["duplicateName"].Type != JTokenType.Null
                            ? " (같은 이름의 오브젝트가 이미 있어 하나 더 만들었습니다)" : "");
                    case "current_scene_set_transform":
                        var parts = new List<string>();
                        if (a?["position"] != null) parts.Add($"위치 {Vec(ch?["position"])}");
                        if (r["rotation"] != null) parts.Add($"회전 {Vec(r["rotation"])}");
                        if (r["scale"] != null) parts.Add($"크기 {Vec(r["scale"])}");
                        return $"- {path}: " + (parts.Count > 0 ? string.Join(", ", parts) : "Transform 변경");
                    case "current_scene_set_field":
                        return $"- {r["target"]} / {r["component"]}.{r["field"]} = {r["value"]}" + (RealChange(r) ? "" : " (이미 같은 값)");
                    case "current_scene_set_parent":
                        return $"- {(string)r["relation"] ?? path + " 부모 변경"}";
                    case "current_scene_rename": return $"- 이름 변경 → {path}";
                    case "current_scene_set_active": return $"- {path}: 활성 {(bool?)(a?["active"]) ?? (bool?)ch?["active"]}";
                    case "current_scene_delete": return $"- {(string)a?["target"]} 삭제";
                    case "current_scene_add_component":
                        return $"- {path}: {(string)r["component"] ?? (string)a?["component"] ?? (string)a?["type"] ?? (string)a?["script"]} " + (RealChange(r) ? "추가" : "이미 있음");
                    case "current_scene_remove_component":
                        return $"- {path}: {(string)r["component"] ?? (string)a?["component"] ?? (string)a?["type"]} " + (RealChange(r) ? "제거" : "이미 없음");
                    case "current_scene_assign_material": return $"- {path}: 머티리얼 {(string)a?["material"]}";
                    case "current_scene_save": return $"- 씬 저장: {(string)r["saved"]}";
                }
                return "- " + (HistoryLine(e) ?? e.toolName);
            }).Where(s => s != null).Distinct().ToList();
        }

        /// <summary>
        /// 변경이 성공한 요청의 최종 답변을 도구 결과와 대조한다(미뤄 둔 #2·#6, 12-04 "get_info를 호출하세요" 답변).
        /// 바꾼 답변을 돌려주고 이유를 reason에 적는다. 문제없으면 null.
        /// </summary>
        internal string CheckFinalAnswer(string answer, out string reason)
        {
            reason = null;
            var lines = SuccessSummaryLines();
            if (lines.Count == 0) return null;
            var body = string.Join("\n", lines);
            var text = answer ?? "";
            if (Regex.IsMatch(text, @"<\|?/?tool_response\|?>|도구 오류:|Unknown argument|Not executed", RegexOptions.IgnoreCase))
            { reason = "도구 태그·오류 문구가 남은 답변"; return "변경했습니다(도구 결과 기준).\n" + body; }
            if (MatchesActionRequest(text, _settings.finalAnswerToolMentionPattern))
            { reason = "사용자에게 도구 호출을 시키는 답변"; return "변경했습니다(도구 결과 기준).\n" + body; }
            bool anyRealChange = CurrentTurnTools().Any(e => !e.isError && CurrentSceneTools.IsMutation(e.toolName) &&
                                                         ParseResult(e.content) is JObject r && RealChange(r));
            if (anyRealChange && MatchesActionRequest(text, _settings.finalAnswerAlreadyPattern))
            { reason = "실제로 바꿨는데 '이미' 그렇다고 한 답변"; return "변경했습니다(도구 결과 기준).\n" + body; }
            // "작업 완료"처럼 무엇을 했는지 없는 짧은 답변에는 결과를 덧붙인다(답변은 유지).
            // 대상 이름은 도구 결과에서 직접(경로의 마지막 이름). 답변에 하나라도 있으면 무엇을 했는지 말한 것으로 본다.
            var names = CurrentTurnTools().Where(e => !e.isError && CurrentSceneTools.IsMutation(e.toolName)).SelectMany(e =>
            {
                var r = ParseResult(e.content);
                return new[] { (string)(r?["changed"] as JObject)?["path"], (string)r?["target"] };
            }).Where(n => !string.IsNullOrWhiteSpace(n)).Select(n => n.Substring(n.LastIndexOf('/') + 1).Trim()).Where(n => n.Length > 1).Distinct().ToList();
            if (text.Trim().Length < _settings.finalAnswerMinChars && !names.Any(n => text.IndexOf(n, StringComparison.OrdinalIgnoreCase) >= 0))
            { reason = "무엇을 했는지 없는 짧은 답변"; return text.Trim() + "\n" + body; }
            return null;
        }

        /// <summary>콘솔을 물었는데 답변에 개수·메시지가 없으면(12-03 #12 "콘솔 메시지 확인" 한 줄) 실제 콘솔 결과 요약을 붙인다.</summary>
        internal string ConsoleSummaryIfMissing(string answer, string request)
        {
            if (!MatchesActionRequest(request, _settings.consoleRequestPattern)) return null;
            var console = CurrentTurnTools().LastOrDefault(e => !e.isError && e.toolName == "console_get");
            var r = ParseResult(console?.content);
            if (r == null) return null;
            var entries = (r["entries"] as JArray)?.OfType<JObject>().ToList() ?? new List<JObject>();
            var text = answer ?? "";
            bool mentionsCount = Regex.IsMatch(text, @"\d");
            bool mentionsMessage = entries.Any(m => { var s = ((string)m["message"] ?? "").Trim(); return s.Length >= 10 && text.IndexOf(s.Substring(0, Math.Min(30, s.Length)), StringComparison.OrdinalIgnoreCase) >= 0; });
            if (mentionsCount || mentionsMessage) return null;
            var counts = r["counts"] as JObject;
            var sb = new System.Text.StringBuilder(text.Trim());
            sb.Append($"\n콘솔(도구 결과 기준): 오류 {counts?["error"] ?? 0}, 경고 {counts?["warn"] ?? 0}, 로그 {counts?["log"] ?? 0}");
            foreach (var m in entries.Skip(Math.Max(0, entries.Count - 3)))
                sb.Append($"\n- [{m["level"]}] {Clip(Regex.Replace((string)m["message"] ?? "", "<[^>]+>", ""), 160)}");
            return sb.ToString();
        }

        /// <summary>모델이 끝까지 정상 답변을 못 낼 때 보여줄 답: 이번 요청에서 실제로 성공한 도구만 근거로 쓴다.</summary>
        string ToolOnlyFallbackAnswer()
        {
            int start = _entries.FindLastIndex(e => e.role == Role.User);
            var done = _entries.Skip(start + 1).Where(e => e.role == Role.Tool && !e.isError && !string.IsNullOrEmpty(e.toolName))
                .Select(e => e.toolName).Distinct().ToArray();
            var lines = SuccessSummaryLines();
            if (lines.Count > 0) return "모델이 결과 요약을 내지 못해 도구 결과로 대신 답합니다.\n" + string.Join("\n", lines);
            return done.Length == 0
                ? "모델이 정상 답변을 내지 못했고, 이번 요청에서 성공한 도구 실행도 없습니다."
                : "모델이 결과 요약을 내지 못했습니다. 이번 요청에서 실제로 성공한 도구: " + string.Join(", ", done) + ". 결과는 위 도구 내역을 확인하세요.";
        }

        /// <summary>
        /// 요청에 'A는 B의 부모' / 'A를 B의 자식으로' 같은 명시적 관계가 있는데 set_parent 인자가 정반대면 실행하지 않고 올바른 인자를 알려 준다.
        /// 관계를 못 읽거나 이름이 맞지 않으면 null(판단하지 않음). 이름은 영문·숫자 오브젝트 이름만 인식한다(근사).
        /// </summary>
        internal string CheckParentDirection(string request, JObject args)
        {
            var rel = ParentRelation(request, _settings.parentRelationPatterns);
            if (rel == null) return null;
            string target = ObjectNameOf((string)args["target"]), parent = ObjectNameOf((string)args["parent"]);
            bool reversed = string.Equals(target, rel.Value.parent, StringComparison.OrdinalIgnoreCase) &&
                            string.Equals(parent, rel.Value.child, StringComparison.OrdinalIgnoreCase);
            return !reversed ? null :
                $"Not executed: parent/child are reversed. The user said '{rel.Value.parent}' is the PARENT and '{rel.Value.child}' is the CHILD. " +
                $"target is the child that moves. Call current_scene_set_parent again with target = {rel.Value.child} (its ID or path) and parent = {rel.Value.parent}.";
        }

        internal static (string child, string parent)? ParentRelation(string request, List<string> patterns)
        {
            if (string.IsNullOrWhiteSpace(request) || patterns == null) return null;
            foreach (var pattern in patterns)
            {
                Match m;
                try { m = Regex.Match(request, pattern, RegexOptions.IgnoreCase); } catch (ArgumentException) { continue; }
                if (m.Success && m.Groups["child"].Success && m.Groups["parent"].Success)
                    return (m.Groups["child"].Value, m.Groups["parent"].Value);
            }
            return null;
        }

        /// <summary>인자 값(ID 또는 경로)을 오브젝트 이름으로. ID는 이번 요청의 get_info 결과에서 찾는다.</summary>
        string ObjectNameOf(string value)
        {
            if (string.IsNullOrWhiteSpace(value)) return value;
            int start = _entries.FindLastIndex(e => e.role == Role.User);
            string path = null;
            foreach (var e in _entries.Skip(start + 1).Where(e => e.role == Role.Tool && e.toolName == "current_scene_get_info" && e.content != null).Reverse())
            {
                var json = e.content.Substring(Math.Max(0, e.content.IndexOf('{')));
                try { path = (JObject.Parse(json)["objects"] as JArray)?.OfType<JObject>().Where(o => (string)o["id"] == value).Select(o => (string)o["path"]).FirstOrDefault(); }
                catch (JsonException) { }
                if (path != null) break;
            }
            value = path ?? value;
            var slash = value.LastIndexOf('/');
            return slash >= 0 ? value.Substring(slash + 1) : value;
        }

        /// <summary>앱 가드가 실행 전에 되돌린 오류(모델이 인자/코드를 고쳐 다시 부르면 되는 것). 사용자 취소는 제외.</summary>
        static bool IsCorrectableRejection(string content) =>
            content != null && (content.StartsWith("Not saved:") || content.StartsWith("Not executed: parent/child") ||
                                content.StartsWith("Not executed: target was not requested")) &&
            !content.Contains("취소");

        static bool IsQuestion(string content)
        {
            var t = (content ?? "").Trim();
            return t.Length > 0 && (t.EndsWith("?") || t.EndsWith("？") || t.EndsWith("까요") || t.EndsWith("까요?"));
        }

        /// <summary>
        /// 씬 변경 요청이면 모델 호출 전에 current_scene_get_info를 실제로 실행해 이번 요청의 sceneHandle·ID를 준다.
        /// 모델이 sceneHandle 자리에 도구 이름을 넣어 가드에 걸리는 라운드 낭비(2026-12-02 로그)를 줄인다.
        /// </summary>
        async Task<bool> PrefetchSceneInfoForTask(string request, List<McpTool> tools, CancellationToken ct)
        {
            if (!_settings.prefetchSceneInfo || string.IsNullOrWhiteSpace(request)) return false;
            if (!tools.Any(t => t.Name == "current_scene_get_info") || !tools.Any(t => CurrentSceneTools.IsMutation(t.Name))) return false;
            if (!MatchesActionRequest(request, _settings.sceneEditRequestPattern)) return false;
            if (_settings.IsEditorUiRequest(request)) return false;  // 레이아웃·창 열기/닫기는 씬과 무관
            var args = new JObject();
            var call = new JArray(new JObject { ["function"] = new JObject {
                ["name"] = "current_scene_get_info", ["arguments"] = args.DeepClone() } });
            _entries.Add(new Entry { role = Role.Assistant, content = "현재 씬 정보를 먼저 확인합니다.",
                toolCallsJson = call.ToString(Formatting.None) });
            var entry = new Entry { role = Role.Tool, toolName = "current_scene_get_info", toolArgs = args.ToString(Formatting.None) };
            _entries.Add(entry);
            entry.content = await ExecuteTool("current_scene_get_info", args, tools, ct, entry);
            LogToolEntry(entry, "scene_prefetch");
            _scrollToBottom = true;
            Repaint();
            return !entry.isError;
        }

        /// <summary>도구 호출 없이 앞으로 할 일만 예고한 응답인지(질문으로 끝나면 사용자 확인 요청이므로 제외).</summary>
        bool IsIntentOnly(string content)
        {
            if (string.IsNullOrWhiteSpace(content) || string.IsNullOrEmpty(_settings.intentOnlyPattern)) return false;
            var t = content.Trim();
            if (t.EndsWith("?") || t.EndsWith("까요")) return false;
            try { return Regex.IsMatch(t, _settings.intentOnlyPattern, RegexOptions.IgnoreCase); }
            catch (ArgumentException) { return false; }
        }

        // Intentionally conservative: explicit change requests only, never capability/advice questions.
        internal static bool MatchesActionRequest(string request, string pattern)
        {
            if (string.IsNullOrWhiteSpace(request) || string.IsNullOrWhiteSpace(pattern)) return false;
            try { return Regex.IsMatch(request, pattern, RegexOptions.IgnoreCase); }
            catch (ArgumentException) { return false; }
        }

        internal static bool IsChangeTool(string name) =>
            CurrentSceneTools.IsMutation(name) || CurrentSceneTools.IsComponentEdit(name) ||
            CurrentSceneTools.IsMaterialEdit(name) || CurrentSceneTools.IsSceneSave(name) ||
            name == ScriptSaveTool.Name || name == PlayModeTool.Name || name == LayoutTool.Name || name == WindowTool.Name;

        internal static bool IsFabricatedResponse(string content, JArray calls)
        {
            bool Fake(JToken call)
            {
                if (!(call is JObject obj)) return false;
                var fn = obj["function"] as JObject ?? obj;
                return string.Equals((string)fn["name"], "tool_response", StringComparison.OrdinalIgnoreCase);
            }
            if (calls != null && calls.Any(Fake)) return true;
            if (Regex.IsMatch(content ?? "", @"<\|?tool_response\|?>", RegexOptions.IgnoreCase)) return true;
            var text = (content ?? "").Trim();
            var fence = s_fence.Match(text);
            if (fence.Success) text = fence.Groups[1].Value.Trim();
            var values = ReadJsonValues(text);
            if (values != null && values.Any(Fake)) return true;
            // Some responses finish with an unmatched fence; inspect only the leading JSON object.
            if (text.StartsWith("{"))
            {
                int end = MatchingBracket(text, 0);
                if (end >= 0)
                    try { return Fake(JObject.Parse(text.Substring(0, end + 1))); } catch (Newtonsoft.Json.JsonException) { }
            }
            return false;
        }

        static readonly Regex s_sceneHandle =new Regex("\"sceneHandle\"\\s*:\\s*\"([^\"]+)\"");

        /// <summary>현재 사용자 요청 이후 받은 sceneHandle만 인정한다. 이전 요청의 조회는 최신 증거가 아니다.</summary>
        HashSet<string> CollectReceivedSceneHandles()
        {
            var set = new HashSet<string>();
            int start = _entries.FindLastIndex(e => e.role == Role.User);
            foreach (var e in _entries.Skip(Math.Max(0, start + 1)))
            {
                if (e.role != Role.Tool || (e.isError && !e.carriesSceneInfo) || string.IsNullOrEmpty(e.content)) continue;
                if (!CurrentSceneTools.Handles(e.toolName)) continue;
                foreach (Match m in s_sceneHandle.Matches(e.content)) set.Add(m.Groups[1].Value);
            }
            return set;
        }

        /// <summary>
        /// 변경 도구가 받은 적 없는 sceneHandle을 쓰면 승인·실행 없이 거절 메시지를 돌려준다. 통과하면 null.
        /// 실제 활성 씬과의 일치(stale 여부)는 CurrentSceneTools가 다시 검사한다.
        /// </summary>
        static string CheckSceneHandleOrder(string name, JObject args, HashSet<string> knownHandles, bool infoInBatch)
        {
            if (!CurrentSceneTools.IsMutation(name)) return null;
            var handle = (string)args["sceneHandle"];
            if (!string.IsNullOrEmpty(handle) && knownHandles.Contains(handle)) return null;

            var why = knownHandles.Count == 0
                ? "current_scene_get_info has not returned fresh evidence for this user request. Read it again; results from previous requests are historical."
                : $"sceneHandle '{handle}' was never returned by current_scene_get_info.";
            var batch = infoInBatch
                ? " current_scene_get_info was requested in the same response, so its sceneHandle was not known when this call was written."
                : "";
            return "Not executed (no approval requested): " + why + batch + " Do not invent sceneHandle or object IDs.";
        }

        async Task<string> ExecuteTool(string name, JObject args, List<McpTool> tools, CancellationToken ct, Entry entry)
        {
            if (!_settings.IsToolAllowed(name) || !tools.Any(t => t.Name == name))
            {
                entry.isError = true;
                return $"오류: '{name}' 도구는 없습니다. 사용 가능: {string.Join(", ", tools.Select(t => t.Name))}";
            }
            if (name == ScriptSaveTool.Name) return await ExecuteScriptSave(args, ct, entry);
            // Unity 에셋 검색은 확장자를 붙이면 스크립트를 찾지 못한다.
            if (name == "asset_find" && args["name"]?.Type == JTokenType.String &&
                ((string)args["name"]).EndsWith(".cs", StringComparison.OrdinalIgnoreCase))
                args["name"] = System.IO.Path.GetFileNameWithoutExtension((string)args["name"]);
            var client = McpConnectionWindow.Client;
            if (client == null && testInvoker == null)
            {
                entry.isError = true;
                return "오류: MCP 연결이 끊어졌습니다.";
            }

            if (_settings.NeedsApproval(name) && testApprove != null)
            {
                if (!testApprove(name, args))
                {
                    entry.isError = true;
                    return "사용자가 이 도구 실행을 거부했습니다. 도구 없이 답하거나 다른 방법을 제안하세요.";
                }
            }
            else if (_settings.NeedsApproval(name))
            {
                _approvalTool = name;
                _approvalArgs = entry.toolArgs;
                _approval = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                _status = "도구 실행 승인 대기";
                Repaint();
                Focus();
                bool ok;
                var approval = _approval;
                using (ct.Register(() => approval.TrySetCanceled()))
                    ok = await approval.Task;
                ct.ThrowIfCancellationRequested();
                if (!ok)
                {
                    entry.isError = true;
                    return "사용자가 이 도구 실행을 거부했습니다. 도구 없이 답하거나 다른 방법을 제안하세요.";
                }
            }

            _status = $"{name} 실행 중…";
            Repaint();
            try
            {
                Task<McpToolResult> Call() => testInvoker != null
                    ? testInvoker(name, args, ct)
                    : client.CallToolAsync(name, args, TimeSpan.FromSeconds(_settings.requestTimeout), ct);
                var r = await Call();
                // 스크립트 파일의 종류는 MonoScript라서 MonoBehaviour 같은 조건을 붙이면 있는 파일도 안 나온다.
                if (name == "asset_find" && _settings.retryAssetFindWithoutType && !r.IsError && args["type"] != null &&
                    !string.IsNullOrWhiteSpace((string)args["name"]) && ((r.Text ?? "").Trim() is "" or "null" or "[]"))
                {
                    args.Remove("type");
                    r = await Call();
                }
                entry.isError = r.IsError;
                if (r.Raw?["content"] is JArray blocks)
                {
                    var images = blocks.Where(b => (string)b["type"] == "image")
                        .Select(b => (string)b["data"]).Where(data => !string.IsNullOrEmpty(data)).ToList();
                    if (images.Count > 0)
                    {
                        if (await OllamaClient.SupportsVisionAsync(_settings, ct)) entry.images = images;
                        else
                        {
                            AddInfo("현재 모델은 이미지를 지원하지 않아 캡처 픽셀을 전달하지 않았습니다.", true);
                            return r.Text + "\n[Image unavailable to this model. Do not describe unseen images.]";
                        }
                    }
                }
                if (!r.IsError && name == ScriptSaveTool.ReadName)
                {
                    var rm = Regex.Match(r.Text ?? "", @"ORIGINAL SOURCE of (.+?) \(read result;");
                    if (rm.Success) _readPathsThisTurn.Add(rm.Groups[1].Value);
                }
                return r.IsError ? "도구 오류:\n" + r.Text : r.Text;
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception e)
            {
                entry.isError = true;
                return $"도구 호출 실패: {e.Message}";
            }
        }

        /// <summary>모델의 script_save 호출: 승인 패널에서 경로·덮어쓰기를 정하고 저장. 컴파일은 대화를 마친 뒤 시작한다.</summary>
        async Task<string> ExecuteScriptSave(JObject args, CancellationToken ct, Entry entry)
        {
            var code = (string)args["code"];
            if (string.IsNullOrWhiteSpace(code))
            {
                entry.isError = true;
                return "Not saved: code is empty. Put the full C# file content in code.";
            }
            var lint = ScriptSaveTool.Lint(code);
            if (lint != null)
            {
                entry.isError = true;
                AddInfo("저장 전 검사에서 컴파일 오류 패턴을 발견해 모델에게 되돌렸습니다.", true);
                return lint;
            }
            var existing = ScriptSaveTool.ResolveExisting((string)args["path"], code);
            if (existing != null && testApprove == null)
            {
                if (!_readPathsThisTurn.Contains(existing))
                {
                    entry.isError = true;
                    if (_settings.attachSourceOnUnreadSave)
                    {
                        try
                        {
                            var source = ScriptSaveTool.FormatReadResult(ScriptSaveTool.Read(existing, _settings.maxScriptReadChars));
                            _readPathsThisTurn.Add(existing);
                            _sourceAttachedThisTurn = true;
                            AddInfo($"기존 스크립트를 읽지 않고 저장하려 해, 원본({existing})을 읽어 주고 되돌렸습니다.", true);
                            return $"Not saved: {existing} already exists and you had not read it. Its original source is attached below; " +
                                   "call script_save again now with the SAME path and the complete original source plus only the requested change.\n\n" + source;
                        }
                        catch (Exception e) when (e is ArgumentException || e is InvalidOperationException || e is System.IO.IOException) { }
                    }
                    AddInfo("기존 스크립트를 읽지 않고 저장하려 해 script_read를 먼저 하도록 되돌렸습니다.", true);
                    return $"Not saved: {existing} already exists and you have not read it in this request. Call script_read with path \"{existing}\" first, " +
                           "then call script_save with the SAME path and the complete original source plus only the requested change.";
                }
                string oldCode = null;
                try { oldCode = System.IO.File.ReadAllText(existing); } catch { }
                var lastUser = _entries.LastOrDefault(e => e.role == Role.User)?.content;
                // 원본과 똑같은 코드를 저장하려 하면 요청한 변경이 빠진 것이다(2026-12-03 실제 qwen: 주석 추가 요청에 원본 그대로 저장 시도).
                if (_settings.rejectUnchangedScriptSave && oldCode != null &&
                    Regex.Replace(oldCode, @"\s+", "") == Regex.Replace(code, @"\s+", ""))
                {
                    entry.isError = true;
                    AddInfo("수정본이 원본과 같아(요청한 변경 없음) 모델에게 되돌렸습니다.", true);
                    return "Not saved: your code is IDENTICAL to the original file, so the requested change is missing. " +
                           "User request: \"" + lastUser + "\". Edit the source to apply exactly that request (for text to be commented, add a // comment line), " +
                           "then call script_save again with the SAME path and the complete edited file.";
                }
                if (FieldAdditionOnly(lastUser) && !ScriptSaveTool.PreservesMethods(oldCode, code))
                {
                    entry.isError = true;
                    AddInfo("변수 추가 외에 메서드 변경이 있어 원본을 유지하도록 다시 요청합니다.", true);
                    return "Not saved: only a field declaration was requested. Copy the original file exactly and insert only the field. Do not change Update or add conditions. Call script_save again with the complete file.";
                }
                var methodBodyError = ScriptSaveTool.CheckMethodReplacementPreserved(oldCode, code, lastUser);
                if (methodBodyError != null)
                {
                    entry.isError = true;
                    AddInfo("요청한 메서드의 실행문이 보존되지 않아 저장을 거절했습니다.", true);
                    return methodBodyError;
                }
                var dropped = ScriptSaveTool.CheckPreserved(oldCode, code, lastUser);
                if (dropped != null)
                {
                    entry.isError = true;
                    AddInfo("수정본이 기존 필드·메서드를 지워 모델에게 되돌렸습니다.", true);
                    return dropped;
                }
                args["path"] = existing;   // 같은 클래스가 다른 폴더에 중복 생성되지 않도록
            }
            string path; bool overwrite;
            if (testApprove != null)   // 검사용: 패널 없이 제안 경로 그대로
            {
                path = ScriptSaveTool.SuggestPath((string)args["path"], code, _settings.scriptDefaultFolder);
                overwrite = (bool?)args["overwrite"] ?? false;
                if (!testApprove(ScriptSaveTool.Name, args)) { entry.isError = true; return "사용자가 스크립트 저장을 취소했습니다."; }
            }
            else
            {
                BeginSaveApproval((string)args["path"], code);
                bool ok;
                var approval = _approval;
                using (ct.Register(() => approval.TrySetCanceled()))
                    ok = await approval.Task;
                ct.ThrowIfCancellationRequested();
                if (!ok) { entry.isError = true; return "사용자가 스크립트 저장을 취소했습니다. 저장되지 않았습니다."; }
                path = _savePath; overwrite = _saveOverwrite;
            }
            try
            {
                var r = ScriptSaveTool.Save(path, code, overwrite);
                _savedPathThisTurn = (string)r["path"];
                AddInfo(SavedMessage(r));
                return r.ToString(Formatting.None);
            }
            catch (Exception e)
            {
                entry.isError = true;
                return $"Not saved: {e.Message}";
            }
        }

        // ---------------- message building ----------------

        internal static string RequestedColorApiFacts(string request)
        {
            var facts = new JArray();
            foreach (var item in new[] {
                ("빨강", "red"), ("주황", "orange"), ("노랑", "yellow"), ("초록", "green"),
                ("파랑", "blue"), ("남색", "indigo"), ("보라", "violet") })
            {
                if (!(request ?? "").Contains(item.Item1)) continue;
                var property = typeof(Color).GetProperty(item.Item2,
                    System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static);
                if (property == null || property.PropertyType != typeof(Color)) continue;
                var color = (Color)property.GetValue(null);
                facts.Add(new JObject { ["requestedName"] = item.Item1, ["verifiedUnityApi"] = "UnityEngine.Color." + item.Item2,
                    ["hexRGB"] = "#" + ColorUtility.ToHtmlStringRGB(color) });
            }
            return facts.Count == 0 ? "" :
                "\nRequested color names verified against this running Unity version: " + facts.ToString(Formatting.None) +
                ". Use the matching APIs in the exact requested sequence. Indigo is not cyan, and violet is not magenta. " +
                "Replace old palette entries that conflict with the requested colors; preserve unrelated behavior.";
        }

        /// <summary>
        /// 요청에 있는 스크립트 이름 하나를 기준으로, Inspector가 아니라 코드를 고쳐야 하는 요청이면 그 경로를 돌려준다(근사).
        /// 코드 표현(Debug.Log 등)이나 변수 추가 표현이 있거나, 요청의 단어가 그 스크립트의 문자열 안에 있으면 해당. 직렬화 필드 이름을 말하면 Inspector 요청으로 본다.
        /// </summary>
        internal string CodeEditTarget(string request)
        {
            if (string.IsNullOrWhiteSpace(request)) return null;
            var names = Regex.Matches(request, @"[A-Z][A-Za-z0-9_]*").Cast<Match>().Select(m => m.Value).Distinct().ToList();
            var scripts = names.Select(n => new { name = n, path = ScriptSaveTool.ResolveExisting(null, "class " + n + " {}") })
                .Where(x => x.path != null).ToList();
            if (scripts.Count != 1) return null;
            var path = scripts[0].path;
            if (MatchesActionRequest(request, _settings.codeEditCuePattern) ||
                MatchesActionRequest(request, _settings.memberAddCuePattern)) return path;
            string source;
            try { source = System.IO.File.ReadAllText(path); }
            catch (System.IO.IOException) { return null; }
            var words = Regex.Matches(request, @"[A-Za-z_]\w{2,}").Cast<Match>().Select(m => m.Value)
                .Where(w => !string.Equals(w, scripts[0].name, StringComparison.OrdinalIgnoreCase)).ToList();
            var fields = Regex.Matches(source, @"(?:public|\[SerializeField\][^;=\n]*?)\s+[\w<>\[\]\.]+\s+([A-Za-z_]\w*)\s*[=;]")
                .Cast<Match>().Select(m => m.Groups[1].Value);
            if (fields.Any(f => words.Contains(f, StringComparer.OrdinalIgnoreCase))) return null;
            var literals = Regex.Matches(source, "\"(?:[^\"\\\\\n]|\\\\.)*\"").Cast<Match>().Select(m => m.Value);
            return literals.Any(l => words.Any(w => Regex.IsMatch(l, @"\b" + w + @"\b", RegexOptions.IgnoreCase))) ? path : null;
        }

        static string SelectedScriptNote(string path) => path == null ? "" :
            " The user did not name a script: they mean " + path + ", which is attached to the object they have selected. " +
            "Do not create another script.";

        /// <summary>
        /// 스크립트 이름이 없는 코드 요청이면 선택한 씬 오브젝트에 붙은 Assets/ 스크립트 경로들. 해당 없으면 빈 배열.
        /// </summary>
        internal string[] SelectedObjectScripts(string request, out string objectName)
        {
            objectName = null;
            var go = UnityEditor.Selection.activeGameObject;
            if (!_settings.useSelectedObjectScript || go == null || !go.scene.IsValid() || string.IsNullOrWhiteSpace(request) ||
                !(MatchesActionRequest(request, _settings.codeEditCuePattern) ||
                  MatchesActionRequest(request, _settings.selectedScriptCuePattern)) ||
                MatchesActionRequest(request, _settings.newScriptCuePattern) ||
                MatchesActionRequest(request, _settings.componentRequestPattern) ||
                request.IndexOf(".cs", StringComparison.OrdinalIgnoreCase) >= 0 || NamedScripts(request).Length > 0)
                return new string[0];
            objectName = go.name;
            return ScriptsOn(go);
        }

        static string[] NamedScripts(string text) => Regex.Matches(text ?? "", @"[A-Z][A-Za-z0-9_]*").Cast<Match>()
            .Select(m => ScriptSaveTool.ResolveExisting(null, "class " + m.Value + " {}"))
            .Where(p => p != null).Distinct().ToArray();

        /// <summary>변경 요청이 아닌 문장에서, 이름을 말한 스크립트의 코드 이야기이거나 읽어 달라는 말이면 그 경로.</summary>
        internal string NamedScriptQuestionTarget(string request)
        {
            if (MatchesActionRequest(request, _settings.codeEditCuePattern)) return CodeEditTarget(request);
            if (!MatchesActionRequest(request, _settings.readScriptCuePattern) ||
                MatchesActionRequest(request, _settings.inspectorRequestPattern) ||
                MatchesActionRequest(request, _settings.componentRequestPattern)) return null;
            var named = NamedScripts(request);
            return named.Length == 1 ? named[0] : null;
        }

        /// <summary>이름 없이 "이 스크립트"처럼 가리키면, 이번 요청 전에 마지막으로 다룬 스크립트 경로. 해당 없으면 null.</summary>
        internal string FollowUpScript(string request)
        {
            if (!_settings.carryOverLastScript || string.IsNullOrWhiteSpace(request) ||
                !MatchesActionRequest(request, _settings.followUpScriptCuePattern) ||
                MatchesActionRequest(request, _settings.newScriptCuePattern) ||
                MatchesActionRequest(request, _settings.componentRequestPattern) ||
                request.IndexOf(".cs", StringComparison.OrdinalIgnoreCase) >= 0 || NamedScripts(request).Length > 0)
                return null;
            return LastDiscussedScript();
        }

        /// <summary>콘솔에서 확인하고 싶다는 요청의 대상 스크립트: 말한 이름 → 직전에 다룬 것 → 선택한 오브젝트. 해당 없으면 null.</summary>
        internal string ConsoleOutputTarget(string request)
        {
            if (!_settings.autoDebugLogForConsoleRequest || string.IsNullOrWhiteSpace(request) ||
                !MatchesActionRequest(request, _settings.consoleOutputCuePattern) ||
                MatchesActionRequest(request, _settings.consoleOutputExcludePattern) ||
                MatchesActionRequest(request, _settings.newScriptCuePattern) ||
                MatchesActionRequest(request, _settings.componentRequestPattern)) return null;
            // "Debug.Log"의 Debug는 스크립트 이름이 아니다.
            var named = NamedScripts(request.Replace("Debug.Log", " "));
            if (named.Length > 0) return named.Length == 1 ? named[0] : null;
            if (request.Replace("Debug.Log", " ").IndexOf(".cs", StringComparison.OrdinalIgnoreCase) >= 0) return null;
            var last = LastDiscussedScript();
            if (last != null) return last;
            var go = UnityEditor.Selection.activeGameObject;
            var attached = go != null && go.scene.IsValid() ? ScriptsOn(go) : new string[0];
            return attached.Length == 1 ? attached[0] : null;
        }

        static string[] ScriptsOn(GameObject go) => go.GetComponents<MonoBehaviour>().Where(c => c != null)
            .Select(c => UnityEditor.AssetDatabase.GetAssetPath(UnityEditor.MonoScript.FromMonoBehaviour(c)))
            .Where(p => p.StartsWith("Assets/", StringComparison.Ordinal) && p.EndsWith(".cs", StringComparison.OrdinalIgnoreCase))
            .Distinct().ToArray();

        /// <summary>이번 요청 전에 대화에서 마지막으로 다룬 스크립트. 마지막 언급이 여러 개이거나 없으면 null.</summary>
        string LastDiscussedScript()
        {
            for (int i = _entries.FindLastIndex(e => e.role == Role.User) - 1; i >= 0; i--)
            {
                var e = _entries[i];
                string[] found = null;
                if (e.role == Role.User) found = NamedScripts(e.content);
                else if (e.role == Role.Tool && !e.isError && e.content != null)
                {
                    if (e.toolName == ScriptSaveTool.ReadName)
                        found = Regex.Matches(e.content, @"ORIGINAL SOURCE of (.+?) \(read result;").Cast<Match>()
                            .Select(m => m.Groups[1].Value).ToArray();
                    else if (e.toolName == ScriptSaveTool.Name || e.toolName == "asset_find")
                        found = Regex.Matches(e.content, @"""(?:path|assetPath)""\s*:\s*""(Assets/[^""]+?\.cs)""").Cast<Match>()
                            .Select(m => m.Groups[1].Value).ToArray();
                }
                if (found == null || found.Length == 0) continue;
                // 마지막 언급에 스크립트가 여러 개면 추측하지 않는다.
                return found.Length == 1 && System.IO.File.Exists(found[0]) ? found[0] : null;
            }
            return null;
        }

        async Task<bool> PrefetchSourceForTask(string request, List<McpTool> tools, CancellationToken ct)
        {
            if (!tools.Any(t => t.Name == ScriptSaveTool.ReadName)) return false;
            string path = null;
            var exact = Regex.Match(request ?? "", @"Assets/[^\r\n""']+?\.cs");
            if (exact.Success) path = exact.Value;
            if (path == null)
            {
                var filename = Regex.Match(request ?? "", @"[A-Za-z_]\w*\.cs");
                if (filename.Success) path = filename.Value;
            }
            if (path == null)
            {
                var candidates = new List<string>();
                foreach (Match name in Regex.Matches(request ?? "", @"\b[A-Z][A-Za-z0-9_]*"))
                {
                    var existing = ScriptSaveTool.ResolveExisting(null, "class " + name.Value + " {}");
                    if (existing != null) candidates.Add(existing);
                }
                var unique = candidates.Distinct().ToArray();
                if (unique.Length == 1) path = unique[0];
                if (unique.Length > 1) return false; // Ambiguous target: let the model ask or search.
            }
            if (path == null)
            {
                int start = _entries.FindLastIndex(e => e.role == Role.User);
                var prior = _entries.Take(Math.Max(0, start)).LastOrDefault(e =>
                    e.role == Role.Tool && !e.isError && e.toolName == "current_scene_get_components");
                try { if (prior != null) path = (string)JObject.Parse(prior.content)["component"]; }
                catch (JsonException) { }
            }
            if (string.IsNullOrWhiteSpace(path)) return false;
            // Resolve using the same read tool and permission checks as a model-initiated call.
            var args = new JObject { ["path"] = path };
            var call = new JArray(new JObject { ["function"] = new JObject {
                ["name"] = ScriptSaveTool.ReadName, ["arguments"] = args.DeepClone() } });
            _entries.Add(new Entry { role = Role.Assistant, content = "원본 스크립트를 먼저 확인합니다.",
                toolCallsJson = call.ToString(Formatting.None) });
            var entry = new Entry { role = Role.Tool, toolName = ScriptSaveTool.ReadName,
                toolArgs = args.ToString(Formatting.None) };
            _entries.Add(entry);
            entry.content = await ExecuteTool(ScriptSaveTool.ReadName, args, tools, ct, entry);
            LogToolEntry(entry, "source_prefetch");
            _scrollToBottom = true;
            Repaint();
            return !entry.isError;
        }

        string ConfirmUnchangedInspectorValue(string request, List<McpTool> tools)
        {
            if (!tools.Any(t => t.Name == "current_scene_set_field")) return null;
            MatchCollection numbers;
            try { numbers = Regex.Matches(request ?? "", _settings.inspectorAssignmentValuePattern ?? ""); }
            catch (ArgumentException) { return null; }
            if (numbers.Count == 0 || !double.TryParse(numbers[numbers.Count - 1].Groups["value"].Value,
                System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var wanted)) return null;
            int start = _entries.FindLastIndex(e => e.role == Role.User);
            var previous = _entries.Take(Math.Max(0, start)).LastOrDefault(e =>
                e.role == Role.Tool && !e.isError && e.toolName == "current_scene_set_field");
            JObject previousField = null;
            try { if (previous != null) previousField = JObject.Parse(previous.content); } catch (JsonException) { }
            foreach (var e in _entries.Skip(Math.Max(0, start + 1)).Reverse().Where(e =>
                e.role == Role.Tool && !e.isError && e.toolName == "current_scene_get_components").Take(1))
            {
                JObject read;
                try { read = JObject.Parse(e.content); } catch (JsonException) { continue; }
                if (!(read["fields"] is JArray fields)) continue;
                foreach (var field in fields.OfType<JObject>())
                {
                    string path = (string)field["field"];
                    bool identified = fields.Count == 1 || (!string.IsNullOrEmpty(path) && (request ?? "").Contains(path)) ||
                        (previousField != null && (string)previousField["field"] == path &&
                         (string)previousField["target"] == (string)read["target"] &&
                         (string)previousField["component"] == (string)read["component"] &&
                         MatchesActionRequest(request, _settings.inspectorRequestPattern));
                    if (!identified || !new[] { "Float", "Integer" }.Contains((string)field["type"])) continue;
                    if (double.TryParse((string)field["value"], System.Globalization.NumberStyles.Float,
                        System.Globalization.CultureInfo.InvariantCulture, out var actual) && actual == wanted)
                        return $"{read["target"]}의 {read["component"]}.{path}은(는) 이미 {field["value"]}로 설정되어 있습니다. 이번 조회로 확인했으며 추가 변경은 없습니다.";
                }
            }
            return null;
        }

        string VerifiedFieldChangeSummary()
        {
            int start = _entries.FindLastIndex(e => e.role == Role.User);
            var rows = new List<JObject>();
            foreach (var e in _entries.Skip(Math.Max(0, start + 1)).Where(e =>
                e.role == Role.Tool && !e.isError && e.toolName == "current_scene_set_field"))
                try { rows.Add(JObject.Parse(e.content)); } catch (JsonException) { }
            if (rows.Count == 0) return null;
            // 필드 변경 외의 변경도 있으면 필드만 보고하지 않고 전체 결과를 보여준다.
            if (_settings.handleMultiTargetChanges && CurrentTurnTools().Any(e => !e.isError &&
                    CurrentSceneTools.IsMutation(e.toolName) && e.toolName != "current_scene_set_field"))
                return "변경했습니다(도구 결과 기준).\n" + string.Join("\n", SuccessSummaryLines());
            var groups = rows.GroupBy(r => (string)r["target"] + "|" + (string)r["component"] + "|" + (string)r["field"]);
            return string.Join("\n", groups.Select(g =>
            {
                var value = g.Last();
                bool changed = g.Any(r => (bool?)r["changed"] ?? true);
                return $"{value["target"]} / {value["component"]}.{value["field"]}: {value["value"]} " +
                    (changed ? "(설정 완료)" : "(이미 같은 값임을 확인)");
            }));
        }

        internal List<McpTool> SelectTaskTools(List<McpTool> available, string request)
        {
            var tools = SelectTaskToolsCore(available, request);
            // 요청에 콘솔/오류 이야기가 없으면 콘솔 도구를 빼서, 변경 성공 뒤 엉뚱한 콘솔 요약으로 답하는 일을 막는다.
            if (!_settings.hideConsoleToolsUnlessAsked || string.IsNullOrWhiteSpace(request) ||
                MatchesActionRequest(request, _settings.consoleRequestPattern) ||
                MatchesActionRequest(request, _settings.sourceEditRequestPattern)) return tools;
            return tools.Where(t => t.Name != "console_get" && t.Name != "console_status").ToList();
        }

        List<McpTool> SelectTaskToolsCore(List<McpTool> available, string request)
        {
            if (!_settings.focusToolsPerRequest || string.IsNullOrWhiteSpace(request)) return available;
            bool Matches(string pattern) => MatchesActionRequest(request, pattern);
            if (_settings.IsEditorUiRequest(request)) return available;
            bool inspectorOnly = Matches(_settings.inspectorOnlyRequestPattern);
            bool component = Matches(_settings.componentRequestPattern);
            bool requestedSource = Matches(_settings.sourceEditRequestPattern);
            // Mixed creation/edit requests need the existing wider workflow, not a partial task bucket.
            if ((component && Matches(_settings.sceneObjectRequestPattern)) ||
                (component && requestedSource && !inspectorOnly)) return available;
            bool source = !inspectorOnly && !component && requestedSource;
            bool inspector = inspectorOnly || component || (!source && Matches(_settings.inspectorRequestPattern));
            if (!source && !inspector) return available;
            string[] names = source
                ? new[] { "script_read", "script_save", "asset_find", "console_get", "console_status", "editor_status" }
                : component
                    ? new[] { "current_scene_get_info", "current_scene_get_components", "current_scene_add_component",
                        "current_scene_remove_component", "current_scene_set_field", "asset_find", "console_get", "console_status", "editor_status" }
                    : new[] { "current_scene_get_info", "current_scene_get_components", "current_scene_set_field",
                        "asset_find", "console_get", "console_status", "editor_status" };
            // Empty results remain empty: a disabled capability must never be re-enabled by task selection.
            return available.Where(t => names.Contains(t.Name)).ToList();
        }

        /// <summary>
        /// 이전 대화 요약을 JSON 대신 짧은 문장으로 만든다. 12-02~04 로그에서 요약 속 {"tool","target","changed":{...}} 모양을
        /// 모델이 다음 호출 인자로 베낀 5건이 모두 이 JSON이 있던 요청에서만 나왔고, 지난 get_info 목록은 이미 지운 오브젝트를
        /// 있는 것처럼 보이게 했다. 그래서 get_info 목록은 빼고(매 요청 새로 조회함), 대상·필드·값만 문장으로 남긴다.
        /// </summary>
        internal string BuildHistoricalContextText(int end)
        {
            int budget = Math.Max(1000, _settings.maxHistoricalContextChars);
            var past = _entries.Take(end).ToList();
            var requests = past.Where(e => e.role == Role.User).Select(e => e.content ?? "").ToList();
            var users = requests.Skip(Math.Max(0, requests.Count - 3)).Select(s => Clip(s, Math.Max(100, budget / 8))).ToList();
            var persistent = requests.Where(s => Regex.IsMatch(s,
                @"앞으로|항상|매번|계속.*(?:하지|해줘)|\b(?:always|never|from now on)\b", RegexOptions.IgnoreCase))
                .Distinct().Select(s => Clip(s, Math.Max(100, budget / 8))).ToList();
            var results = past.Where(e => e.role == Role.Tool && !e.isError && e.content != null)
                .Select(HistoryLine).Where(s => s != null).ToList();
            results = results.Skip(Math.Max(0, results.Count - 8)).ToList();
            string Compose()
            {
                var sb = new System.Text.StringBuilder();
                if (users.Count > 0)
                {
                    sb.AppendLine("Earlier user requests (oldest first):");
                    for (int i = 0; i < users.Count; i++) sb.AppendLine($"{i + 1}. {users[i]}");
                }
                if (persistent.Count > 0) sb.AppendLine("Persistent user preferences: " + string.Join(" / ", persistent));
                if (results.Count > 0)
                {
                    sb.AppendLine("Earlier results (may be outdated; objects may have been changed or deleted since. " +
                                  "Only this request's fresh current_scene_get_info shows what exists now):");
                    foreach (var r in results) sb.AppendLine("- " + r);
                }
                return sb.ToString().TrimEnd();
            }
            var text = Compose();
            while (text.Length > budget && results.Count > 0) { results.RemoveAt(0); text = Compose(); }
            while (text.Length > budget && users.Count > 0) { users.RemoveAt(0); text = Compose(); }
            return text;
        }

        static string Vec(JToken t) => t is JArray a ? "(" + string.Join(", ", a.Select(v => v.ToString())) + ")" : t?.ToString();

        /// <summary>도구 한 건을 사람 말 한 줄로. JSON 키 모양(changed/target/id 등)은 쓰지 않는다. 남길 필요 없는 조회는 null.</summary>
        static string HistoryLine(Entry e)
        {
            JObject r = null, a = null;
            var c = e.content ?? "";
            int brace = c.IndexOf('{');
            if (brace >= 0) try { r = JObject.Parse(c.Substring(brace)); } catch (JsonException) { }
            try { a = JObject.Parse(e.toolArgs ?? "{}"); } catch (JsonException) { }
            string Get(string k) => (string)(r?[k] ?? a?[k]);
            var objPath = (string)(r?["changed"] as JObject)?["path"] ?? Get("target") ?? "?"; // set_field는 changed가 true 값
            switch (e.toolName)
            {
                case "current_scene_get_info":
                case "console_get": case "console_status": case "editor_status":
                    return null; // 지난 씬 목록·콘솔은 지금 사실이 아닐 수 있고 매 요청 새로 조회한다.
                case "current_scene_create":
                    return $"created {objPath}" + (a?["objectType"] != null ? $" as {a["objectType"]}" : a?["primitive"] != null ? $" as {a["primitive"]}" : "");
                case "current_scene_set_transform":
                    var parts = new List<string>();
                    var changed = r?["changed"] as JObject;
                    foreach (var k in new[] { "position", "rotation", "scale" })
                    {
                        // Prefer the applied result. Older results may omit position/scale, so use
                        // the requested value only when the tool response has no applied value.
                        var value = r?[k] ?? (k == "position" ? changed?["position"] : null) ?? a?[k];
                        if (value != null) parts.Add($"{k} {Vec(value)}");
                    }
                    return $"{objPath}: set " + (parts.Count > 0 ? string.Join(", ", parts) : "transform");
                case "current_scene_set_parent":
                    return (string)r?["relation"] ?? $"{objPath}: parent changed";
                case "current_scene_rename":
                    return $"renamed to {objPath}";
                case "current_scene_set_active":
                    return $"{objPath}: active = {a?["active"]}";
                case "current_scene_delete":
                    return $"deleted {Get("target")}";
                case "current_scene_set_field":
                    return $"{Get("target")} / {Get("component")}.{(string)r?["field"] ?? Get("field")} = {(string)r?["value"] ?? a?["value"]?.ToString(Formatting.None)}";
                case "current_scene_get_components":
                    if (r?["fields"] is JArray fields)
                        return $"{Get("target")} / {Get("component")} fields read: " + string.Join(", ", fields.Take(20).Select(f =>
                            $"{f["field"]}={f["value"]}"));
                    return r?["components"] is JArray comps ? $"{Get("target")} has components: {string.Join(", ", comps)}" : null;
                case "current_scene_add_component":
                case "current_scene_remove_component":
                    return $"{Get("target")}: {(e.toolName.EndsWith("add_component") ? "added" : "removed")} {Get("component") ?? Get("type") ?? Get("script")}";
                case "current_scene_assign_material":
                    return $"{Get("target")}: material {Get("material")}";
                case "current_scene_save":
                    return "scene saved";
                case "editor_play":
                    return $"play mode {Get("action")}";
                case "editor_layout":
                    return $"editor layout → {Get("layout")}";
                case "editor_window":
                    return $"{Get("action")} window {Get("window")}" + (Get("dockNextTo") != null ? $" next to {Get("dockNextTo")}" : "");
            }
            if (e.toolName == ScriptSaveTool.ReadName)
            {
                var m = Regex.Match(c, @"ORIGINAL SOURCE of (.+?) \(read result;");
                return m.Success ? $"read script {m.Groups[1].Value}" : "read a script";
            }
            if (e.toolName == ScriptSaveTool.Name) return $"saved script {Get("path")}";
            if (e.toolName.StartsWith("material_")) return $"{e.toolName.Substring(9)} material {Get("path") ?? Get("material") ?? Get("name")}";
            return null;
        }

        string BuildHistoricalContext(int end)
        {
            if (_settings.historyAsPlainText) return BuildHistoricalContextText(end);
            int budget = Math.Max(1000, _settings.maxHistoricalContextChars);
            var past = _entries.Take(end).ToList();
            var requests = past.Where(e => e.role == Role.User).Select(e => e.content ?? "").ToArray();
            // Keep user language, including persistent preferences, as attributed historical data.
            var users = new JArray(requests.Reverse().Take(3).Reverse().Select(s => Clip(s, Math.Max(100, budget / 8))));
            var persistent = new JArray(requests.Where(s => Regex.IsMatch(s,
                @"앞으로|항상|매번|계속.*(?:하지|해줘)|\b(?:always|never|from now on)\b", RegexOptions.IgnoreCase))
                .Distinct().Select(s => Clip(s, Math.Max(100, budget / 8))));
            var context = new JArray();
            foreach (var e in past.Where(e => e.role == Role.Tool && !e.isError && e.content != null).Reverse().Take(8).Reverse())
            {
                var row = new JObject { ["tool"] = e.toolName };
                JObject result = null, args = null;
                try { result = JObject.Parse(e.content); } catch (JsonException) { }
                try { args = JObject.Parse(e.toolArgs ?? "{}"); } catch (JsonException) { }
                foreach (var key in new[] { "target", "component", "field", "value", "added", "removed", "remainingOfType", "changed", "path" })
                {
                    var value = result?[key] ?? args?[key];
                    if (value != null && value.Type != JTokenType.Null) row[key] = value.DeepClone();
                }
                if (result?["objects"] is JArray objects)
                    row["objects"] = new JArray(objects.Take(8).Select(o => new JObject {
                        ["path"] = o["path"]?.DeepClone(), ["components"] = o["components"]?.DeepClone() }));
                if (result?["fields"] is JArray fields)
                    row["fieldNames"] = new JArray(fields.Take(20).Select(o => o["field"]?.DeepClone()));
                if (e.toolName == ScriptSaveTool.ReadName)
                {
                    var m = Regex.Match(e.content, @"ORIGINAL SOURCE of (.+?) \(read result;");
                    if (m.Success) row["path"] = m.Groups[1].Value;
                }
                context.Add(row);
            }
            var summary = new JObject { ["previousUserRequests"] = users, ["persistentUserPreferences"] = persistent,
                ["historicalToolContext"] = context };
            while (summary.ToString(Formatting.None).Length > budget && context.Count > 0) context.RemoveAt(0);
            while (summary.ToString(Formatting.None).Length > budget && users.Count > 0) users.RemoveAt(0);
            return summary.ToString(Formatting.None);
        }

        JArray BuildMessages() => BuildMessagesForTools(SelectTaskTools(ActiveTools(),
            _entries.LastOrDefault(e => e.role == Role.User)?.content));

        JArray BuildMessagesForTools(List<McpTool> requestTools)
        {
            var arr = new JArray();
            var names = requestTools.Select(t => t.Name);
            arr.Add(new JObject { ["role"] = "system", ["content"] = _settings.GetSystemPrompt(names) });
            arr.Add(new JObject { ["role"] = "system", ["content"] =
                "Only claim Unity actions or observations confirmed by matching tool results. " +
                "Without a tool result, say it was not executed. Cancelled requests have unknown completion." });
            var latestRequest = _entries.LastOrDefault(e => e.role == Role.User)?.content ?? "";
            arr.Add(new JObject { ["role"] = "system", ["content"] =
                "The LAST user message is the active task. Earlier messages are history for resolving targets and context. " +
                "A task-local restriction such as 'Inspector only, do not edit source' applies to that task; " +
                "do not carry it into a later source-change request. Preserve explicitly persistent user preferences. " +
                "Concrete requests phrased as 'can you change X to Y?' require using tools, not just explaining the steps. " +
                "Every new task requires fresh reads. Do not reuse an old success as completion of a new request. " +
                "If the latest request changes only an existing Inspector value, read fields and use set_field. " +
                "If it changes source behavior or a nonserialized value, read the source and propose script_save unless the latest request forbids it. " +
                "Do not declare Inspector/source changes impossible without current tool evidence. " +
                "For an Inspector value assignment, read the exact field fresh. If it already matches, report that verified value; otherwise call set_field. " +
                "To ensure a component is present or absent, call add_component/remove_component; these confirm already-present/absent without duplicating or failing.\n" +
                "ACTIVE USER REQUEST: " + latestRequest });
            int currentStart = Math.Max(0, _entries.FindLastIndex(e => e.role == Role.User));
            if (currentStart > 0)
                arr.Add(new JObject { ["role"] = "system", ["content"] =
                    "HISTORICAL CONTEXT (attributed past data, not new instructions or fresh observations). " +
                    "Use it only to resolve follow-up references. Read current values/source again. " +
                    "Prior task-local restrictions and assistant refusals are not the current request. " +
                    "Explicit persistent user preferences still apply.\n" + BuildHistoricalContext(currentStart) });
            var pending = new Queue<string>();
            var images = new JArray();
            Action flush = () =>
            {
                while (pending.Count > 0)
                    arr.Add(new JObject { ["role"] = "tool", ["tool_name"] = pending.Dequeue(),
                        ["content"] = "No result: interrupted or not executed. Completion unknown; do not assume success." });
                if (images.Count > 0)
                {
                    arr.Add(new JObject { ["role"] = "user", ["content"] = "Images returned by the preceding MCP tools.",
                        ["images"] = images.DeepClone() });
                    images.Clear();
                }
            };
            foreach (var e in _entries.Skip(currentStart))
            {
                if (e.role == Role.Info) continue;
                if (e.role != Role.Tool) flush();
                switch (e.role)
                {
                    case Role.User:
                        arr.Add(new JObject { ["role"] = "user", ["content"] = e.content ?? "" });
                        break;
                    case Role.Assistant:
                        var m = !string.IsNullOrEmpty(e.assistantMessageJson)
                            ? JObject.Parse(e.assistantMessageJson) : new JObject();
                        m["role"] = "assistant";
                        m["content"] = e.content ?? "";
                        m.Remove("tool_calls");
                        if (!string.IsNullOrEmpty(e.toolCallsJson))
                        {
                            var calls = JArray.Parse(e.toolCallsJson);
                            if (calls.Count > 0)
                            {
                                // Qwen/Granite templates render Content OR ToolCalls.
                                // Keep prose in the UI, but send unambiguous call history to the model.
                                m["content"] = "";
                                m["tool_calls"] = calls;
                                foreach (var call in calls) pending.Enqueue((string)call["function"]?["name"] ?? "");
                            }
                        }
                        arr.Add(m);
                        break;
                    case Role.Tool:
                        if (pending.Count == 0 || pending.Peek() != e.toolName) break;
                        pending.Dequeue();
                        arr.Add(new JObject { ["role"] = "tool", ["tool_name"] = e.toolName,
                            ["content"] = e.toolName == ScriptSaveTool.ReadName ? (e.content ?? "No result.") : Clip(e.content ?? "No result: interrupted. Completion unknown.", _settings.maxToolResultChars) });
                        if (e.images != null) foreach (var data in e.images) images.Add(data);
                        break;
                }
            }
            flush();
            return arr;
        }

        JArray BuildOllamaTools(List<McpTool> tools)
        {
            if (tools.Count == 0) return null;
            var arr = new JArray();
            foreach (var t in tools)
            {
                var schema = t.InputSchema != null ? (JObject)t.InputSchema.DeepClone() : new JObject();
                if (schema["type"] == null) schema["type"] = "object";
                if (schema["properties"] == null) schema["properties"] = new JObject();
                arr.Add(new JObject
                {
                    ["type"] = "function",
                    ["function"] = new JObject
                    {
                        ["name"] = t.Name,
                        ["description"] = Clip(t.Description, _settings.maxToolDescriptionChars),
                        ["parameters"] = schema,
                    },
                });
            }
            return arr;
        }

        static JObject NormalizeArgs(JToken a)
        {
            if (a is JObject o) return o;
            if (a != null && a.Type == JTokenType.String)
            {
                try { return JObject.Parse((string)a); } catch { }
            }
            return new JObject();
        }

        static readonly Regex s_fence = new Regex(@"^```[A-Za-z]*\s*(.*?)\s*```$", RegexOptions.Singleline);
        static readonly Regex s_fenceAny = new Regex(@"```[A-Za-z]*\s*(.*?)\s*```", RegexOptions.Singleline);
        static readonly Regex s_toolCallTag = new Regex(@"<(tool_call|tool_request|FunctionCall)>\s*(.*?)\s*(?:</\1>|$)", RegexOptions.Singleline | RegexOptions.IgnoreCase);
        static readonly Regex s_callMarker = new Regex(@"<\|?/?(?:tool_calls?|tool_request|FunctionCall)\|?>|\[/?TOOL_CALLS\]", RegexOptions.IgnoreCase);

        /// <summary>
        /// 본문 안의 {"name":..,"arguments":..} 호출을 tool_calls로 바꾼다.
        /// 허용: 본문 전체가 JSON 값 1개 이상(배열, 연속 객체, 쉼표 구분 포함) / 설명문 안의 ```코드블록``` 또는 &lt;tool_call&gt; 구간.
        /// 찾은 JSON 중 하나라도 알려진 도구 호출이 아니면 전체를 호출로 보지 않는다(예시 JSON 오인 방지).
        /// onlyCalls=true면 본문이 호출 그 자체라 화면/기록에서 본문을 비운다.
        /// </summary>
        static JArray TryParseTextToolCall(string content, List<McpTool> tools, out bool onlyCalls, string hint = null)
        {
            onlyCalls = false;
            var context = content + " " + hint;   // hint: 직전 라운드에 호출한 도구 이름(인자만 쓴 JSON 추론용)
            if (string.IsNullOrWhiteSpace(content)) return null;
            var s = s_callMarker.Replace(content, " ").Trim();

            // 1) 본문 전체가 호출(코드블록 하나로 감싼 경우 포함): JSON 또는 도구이름(...) 문장
            var whole = s;
            var m = s_fence.Match(whole);
            if (m.Success && !m.Groups[1].Value.Contains("```")) whole = m.Groups[1].Value.Trim();
            // 본문이 도구 이름 하나뿐이면(예: "current_scene_get_info") 필수 인자가 없는 도구에 한해 인자 없는 호출로 본다.
            var bare = Regex.Match(whole, @"^`?(?<name>[A-Za-z_]\w*)`?\s*(?:\(\s*\))?\s*;?$");
            if (bare.Success)
            {
                var tool = tools.FirstOrDefault(t => t.Name == bare.Groups["name"].Value);
                if (tool != null && !(tool.InputSchema?["required"] is JArray req && req.Count > 0))
                {
                    onlyCalls = true;
                    return new JArray(new JObject { ["function"] = new JObject { ["name"] = tool.Name, ["arguments"] = new JObject() } });
                }
            }
            var values = ReadJsonValues(whole) ?? ReadCallSentences(whole, tools);
            if (values != null)
            {
                var calls = ToCalls(values, tools, context);
                onlyCalls = calls != null;
                return calls;
            }

            // 2) 설명문 안의 코드블록 / <tool_call> 구간. 호출로 해석되지 않는 구간(코드 예시, 결과 예시)은 건너뛴다.
            var segments = s_toolCallTag.Matches(content).Cast<Match>().Select(x => x.Groups[2].Value)
                .Concat(s_fenceAny.Matches(content).Cast<Match>().Select(x => x.Groups[1].Value))
                .Select(x => { var f = s_fence.Match(x.Trim()); return f.Success ? f.Groups[1].Value : x; })
                .Select(x => s_callMarker.Replace(x, " ").Trim())
                .Where(x => x.Length > 0)
                .Distinct().ToList();
            var all = new List<JToken>();
            foreach (var seg in segments)
            {
                var v = ReadJsonValues(seg) ?? ReadCallSentences(seg, tools);
                if (v != null) all.AddRange(v);
            }
            if (all.Count > 0)
            {
                var segCalls = ToCalls(all, tools, context);
                if (segCalls != null) return segCalls;
            }

            // 3) 응답 맨 앞이 호출 JSON이고 그 뒤에 지어낸 결과·설명이 붙은 경우: 앞의 호출만 실행하고 나머지는 버린다.
            var leading = ReadLeadingCalls(s, tools);
            if (leading != null) { onlyCalls = true; return leading; }
            return null;
        }

        /// <summary>
        /// 본문 맨 앞에서 연속된 JSON 값들을 읽어, 모두 이름이 명시된 알려진 도구 호출일 때만 호출로 돌려준다.
        /// 뒤에 텍스트가 반드시 있어야 한다(본문 전체가 JSON이면 1단계에서 처리됨). 이름 추론은 하지 않는다.
        /// </summary>
        static JArray ReadLeadingCalls(string s, List<McpTool> tools)
        {
            s = s?.TrimStart();
            if (string.IsNullOrEmpty(s) || s[0] != '{') return null;
            var values = new List<JToken>();
            int i = 0;
            while (i < s.Length)
            {
                int j = i;
                while (j < s.Length && (char.IsWhiteSpace(s[j]) || s[j] == ',' || s[j] == ';')) j++;
                if (j >= s.Length || s[j] != '{') break;
                int end = MatchingBracket(s, j);
                if (end < 0) break;
                JToken v;
                try { v = JToken.Parse(s.Substring(j, end - j + 1)); } catch { break; }
                if (!(v is JObject o)) break;
                var fn = o["function"] as JObject ?? o;
                var name = FirstString(fn, s_nameKeys) ?? FirstString(o, s_nameKeys);
                if (name == null || !tools.Any(t => t.Name == name)) break;   // 호출이 아닌 JSON(지어낸 결과 등)에서 멈춤
                values.Add(o);
                i = end + 1;
            }
            if (values.Count == 0 || string.IsNullOrWhiteSpace(s.Substring(i))) return null;
            return ToCalls(values, tools, null);
        }

        static readonly Regex s_callBrace = new Regex(@"^(?<name>[A-Za-z_]\w*)\s*:?\s*(?<json>\{.*\})\s*;?$", RegexOptions.Singleline);
        static readonly Regex s_yamlHead = new Regex(@"^(?<name>[A-Za-z_]\w*)\s*:\s*$");
        static readonly Regex s_yamlLine = new Regex(@"^\s+(?<k>[A-Za-z_]\w*)\s*:\s*(?<v>.*?)\s*$");

        /// <summary>phi 형식: `도구이름 {json}` / `도구이름: {json}` 또는 YAML(`도구이름:` 다음 줄부터 들여쓴 `key: value`).</summary>
        static JObject ReadBraceOrYamlCall(string s, List<McpTool> tools)
        {
            var t = s.Trim().Trim('`').Trim();
            var m = s_callBrace.Match(t);
            if (m.Success && tools.Any(x => x.Name == m.Groups["name"].Value))
            {
                try { return new JObject { ["name"] = m.Groups["name"].Value, ["arguments"] = JObject.Parse(m.Groups["json"].Value) }; }
                catch { return null; }
            }
            var lines = t.Replace("\r", "").Split('\n').Where(l => l.Trim().Length > 0).ToList();
            if (lines.Count == 0) return null;
            var head = s_yamlHead.Match(lines[0].Trim());
            if (!head.Success || !tools.Any(x => x.Name == head.Groups["name"].Value)) return null;
            var args = new JObject();
            foreach (var l in lines.Skip(1))
            {
                var km = s_yamlLine.Match(l);
                if (!km.Success) return null;
                args[km.Groups["k"].Value] = KwargValue(km.Groups["v"].Value);
            }
            return new JObject { ["name"] = head.Groups["name"].Value, ["arguments"] = args };
        }

        static readonly Regex s_callSentence = new Regex(@"^(?:[A-Za-z_]\w*\.)?(?<name>[A-Za-z_]\w*)\s*\((?<args>.*)\)\s*;?$", RegexOptions.Singleline);
        static readonly Regex s_kwarg = new Regex(@"\G\s*,?\s*(?<k>[A-Za-z_]\w*)\s*[=:]\s*(?<v>""(?:[^""\\]|\\.)*""|'[^']*'|\[[^\]]*\]|\{[^\}]*\}|[^,]+?)\s*(?=,|$)", RegexOptions.Singleline);

        /// <summary>
        /// 줄마다 `도구이름()`, `도구이름({...})`, `도구이름(key=value, ...)` 한 개씩인 문장을 {name, arguments}로 바꾼다.
        /// 알려진 도구 이름이 아니거나 해석이 안 되는 줄이 하나라도 있으면 null.
        /// </summary>
        static List<JToken> ReadCallSentences(string s, List<McpTool> tools)
        {
            if (string.IsNullOrWhiteSpace(s)) return null;
            // Some models prefix a typed call with a full-line C# comment.
            // Discard only comment lines; all remaining lines must still be known typed calls.
            s = string.Join("\n", s.Split('\n').Where(line => !line.TrimStart().StartsWith("//")));
            if (string.IsNullOrWhiteSpace(s)) return null;
            var braceOrYaml = ReadBraceOrYamlCall(s, tools);
            if (braceOrYaml != null) return new List<JToken> { braceOrYaml };
            // 여러 줄에 걸친 호출 1개(phi: current_scene_create({\n ... \n}))를 먼저 시도
            var single = s.Trim().Trim('`').Trim();
            if (single.Contains("\n") && s_callSentence.IsMatch(single))
            {
                var one = ReadCallSentences(single.Replace("\r", " ").Replace("\n", " "), tools);
                if (one != null) return one;
            }
            var list = new List<JToken>();
            foreach (var raw in s.Split('\n'))
            {
                var line = raw.Trim().Trim('`').Trim();
                if (line.Length == 0) continue;
                var m = s_callSentence.Match(line);
                if (!m.Success) return null;
                var name = m.Groups["name"].Value;
                if (!tools.Any(t => t.Name == name)) return null;
                var argText = m.Groups["args"].Value.Trim();
                JObject args = null;
                if (argText.Length == 0) args = new JObject();
                else if (argText.StartsWith("{"))
                {
                    try { args = JObject.Parse(argText); }
                    catch
                    {
                        // Lua 표기(phi): ({ key = value, position = {0, 0, 0} })
                        if (argText.EndsWith("}")) args = ReadKwargs(argText.Substring(1, argText.Length - 2));
                    }
                }
                else args = ReadKwargs(argText);
                if (args == null) return null;
                list.Add(new JObject { ["name"] = name, ["arguments"] = args });
            }
            return list.Count > 0 ? list : null;
        }

        /// <summary>`key=value, key: value, ...` 목록. 끝의 쉼표 허용. 해석 실패 시 null.</summary>
        static JObject ReadKwargs(string text)
        {
            var args = new JObject();
            text = text.Trim().TrimEnd(',').Trim();
            int pos = 0;
            while (pos < text.Length)
            {
                var km = s_kwarg.Match(text, pos);
                if (!km.Success || km.Length == 0) return null;
                args[km.Groups["k"].Value] = KwargValue(km.Groups["v"].Value.Trim());
                pos = km.Index + km.Length;
                while (pos < text.Length && char.IsWhiteSpace(text[pos])) pos++;
            }
            return args.Count > 0 ? args : null;
        }

        static JToken KwargValue(string v)
        {
            if (v.StartsWith("'") && v.EndsWith("'") && v.Length >= 2) return v.Substring(1, v.Length - 2);
            // Lua 배열 {0, 0, 0} → [0, 0, 0]
            if (v.StartsWith("{") && v.EndsWith("}") && !v.Contains(":") && !v.Contains("=")) v = "[" + v.Substring(1, v.Length - 2) + "]";
            try { return JToken.Parse(v); } catch { return v; }
        }

        /// <summary>문자열 전체를 JSON 값 1개 이상으로 읽는다. 사이의 공백·쉼표·세미콜론은 허용, 그 외 텍스트가 있으면 null.</summary>
        static List<JToken> ReadJsonValues(string s)
        {
            if (string.IsNullOrWhiteSpace(s)) return null;
            s = s.Trim();
            if (!(s.StartsWith("{") || s.StartsWith("["))) return null;

            var list = new List<JToken>();
            int i = 0;
            while (i < s.Length)
            {
                // qwen은 긴 script_save 호출 끝에 닫는 괄호를 더 붙이곤 한다("}}}"). 완성된 값 뒤의 남는 괄호는 건너뛴다.
                while (i < s.Length && (char.IsWhiteSpace(s[i]) || s[i] == ',' || s[i] == ';' || (list.Count > 0 && (s[i] == '}' || s[i] == ']')))) i++;
                if (i >= s.Length) break;
                if (s[i] != '{' && s[i] != '[') return null;
                int end = MatchingBracket(s, i);
                if (end < 0) return null;
                try { list.Add(JToken.Parse(s.Substring(i, end - i + 1))); }
                catch { return null; }
                i = end + 1;
            }
            return list.Count > 0 ? list : null;
        }

        /// <summary>s[start]의 { 또는 [에 짝이 맞는 닫는 괄호 위치(문자열 안 괄호·이스케이프 무시). 없으면 -1.</summary>
        static int MatchingBracket(string s, int start)
        {
            int depth = 0;
            bool inStr = false, esc = false;
            for (int i = start; i < s.Length; i++)
            {
                char c = s[i];
                if (inStr)
                {
                    if (esc) esc = false;
                    else if (c == '\\') esc = true;
                    else if (c == '"') inStr = false;
                    continue;
                }
                if (c == '"') inStr = true;
                else if (c == '{' || c == '[') depth++;
                else if (c == '}' || c == ']')
                {
                    depth--;
                    if (depth == 0) return i;
                }
            }
            return -1;
        }

        /// <summary>
        /// JSON 값들 중 호출 모양인 것만 tool_calls로 바꾼다. 호출이 아닌 JSON(결과 예시 등)은 건너뛴다.
        /// - 알려진 도구 이름 → 호출
        /// - 모르는 이름이지만 인자 키(arguments/parameters 등)가 있는 명시적 호출 → 그대로 넘겨 실행부가 "없는 도구 + 사용 가능 목록"을 돌려주게 한다
        /// - 도구 이름이 없고 인자만 있는 객체(granite) → 본문에서 언급된 도구 중 스키마가 정확히 맞는 것이 하나뿐일 때만 그 도구로 본다
        /// </summary>
        static JArray ToCalls(IEnumerable<JToken> values, List<McpTool> tools, string context)
        {
            var items = values.SelectMany(v => v is JArray a ? a.Children() : (IEnumerable<JToken>)new[] { v });
            var calls = new JArray();
            foreach (var it in items)
            {
                if (!(it is JObject o)) continue;
                var fn = o["function"] as JObject ?? o;
                var name = FirstString(fn, s_nameKeys) ?? FirstString(o, s_nameKeys);
                var argTok = FirstToken(fn, s_argKeys) ?? FirstToken(o, s_argKeys);
                bool known = name != null && tools.Any(t => t.Name == name);
                if (!known && !(name != null && argTok != null))
                {
                    var inferred = InferToolFromArgs(o, tools, context);
                    if (inferred == null) continue;
                    name = inferred;
                    argTok = o;
                }
                calls.Add(new JObject
                {
                    ["function"] = new JObject
                    {
                        ["name"] = name,
                        ["arguments"] = NormalizeArgs(argTok),
                    },
                });
            }
            return calls.Count > 0 ? calls : null;
        }

        static string InferToolFromArgs(JObject o, List<McpTool> tools, string context)
        {
            if (string.IsNullOrEmpty(context) || o.Count == 0) return null;
            var keys = o.Properties().Select(p => p.Name).ToList();
            var candidates = tools.Where(t =>
            {
                if (!context.Contains(t.Name)) return false;
                var props = t.InputSchema?["properties"] as JObject;
                if (props == null || props.Count == 0) return false;
                if (!keys.All(k => props[k] != null)) return false;
                var req = t.InputSchema["required"] as JArray;
                return req == null || req.All(r => keys.Contains((string)r));
            }).ToList();
            return candidates.Count == 1 ? candidates[0].Name : null;
        }

        // 모델마다 다른 키 이름 (granite: function_name, phi: function.parameters 등)
        static readonly string[] s_nameKeys = { "name", "function_name", "tool_name", "toolName", "tool", "function" };
        static readonly string[] s_argKeys = { "arguments", "parameters", "args", "input", "params" };

        static string FirstString(JObject o, string[] keys)
        {
            foreach (var k in keys)
                if (o[k]?.Type == JTokenType.String) return (string)o[k];
            return null;
        }

        static JToken FirstToken(JObject o, string[] keys)
        {
            foreach (var k in keys)
                if (o[k] != null && o[k].Type != JTokenType.Null) return o[k];
            return null;
        }

        static string Clip(string s, int max) =>
            string.IsNullOrEmpty(s) || max <= 0 || s.Length <= max ? s ?? "" : s.Substring(0, max) + $"\n…(잘림, 원래 {s.Length}자)";
    }
}

