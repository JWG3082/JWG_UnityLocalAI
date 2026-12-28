using System;
using Newtonsoft.Json.Linq;
using UnityEditor;

namespace LocalLLM.Editor.Mcp
{
    /// <summary>
    /// editor_layout: Unity 기본 창 레이아웃(Window/Layouts/...) 중 하나로 바꾼다. 임의 메뉴 실행은 허용하지 않는다.
    /// 레이아웃을 불러오면 Unity가 기존 창을 닫고 다시 만들기 때문에 채팅 창도 닫힌다. 그래서 호출 즉시 바꾸지 않고
    /// 예약만 한 뒤, 진행 중인 채팅 답변이 끝나면 적용하고 채팅 창과 대화 내용을 복원한다(LocalLLMChatWindow.Snapshot/Restore).
    /// </summary>
    public static class LayoutTool
    {
        public const string Name = "editor_layout";
        public static readonly string[] Layouts = { "Default", "2 by 3", "4 Split", "Tall", "Wide" };

        /// <summary>예약된 레이아웃 이름(없으면 null).</summary>
        public static string Pending { get; private set; }

        /// <summary>채팅 답변 진행 중이면 true. 채팅 창이 설정한다.</summary>
        public static Func<bool> IsChatBusy;
        /// <summary>적용 직전 채팅 상태를 저장해 문자열로 돌려준다(채팅 창 없으면 null).</summary>
        public static Func<string> SnapshotChat;
        /// <summary>적용 후 채팅 창을 열고 상태를 복원한다. (snapshot, layout, ok)</summary>
        public static Action<string, string, bool> RestoreChat;

        public static McpTool Tool() => new McpTool
        {
            Name = Name,
            Description =
                "Change the Unity Editor window layout to one of Unity's built-in layouts (same as the Layout dropdown / Window > Layouts menu). " +
                "layout: Default, 2 by 3, 4 Split, Tall, Wide. Korean: '레이아웃/창 배치' => this tool; '기본' => Default, '2x3/2 바이 3' => 2 by 3, " +
                "'4분할' => 4 Split. The change is applied right after this chat reply finishes (the chat window is reopened with the conversation). " +
                "It does not change the scene. Custom layouts are not supported.",
            InputSchema = new JObject
            {
                ["type"] = "object",
                ["properties"] = new JObject
                {
                    ["layout"] = new JObject { ["type"] = "string", ["enum"] = new JArray(Layouts), ["description"] = "Default, 2 by 3, 4 Split, Tall or Wide." },
                },
                ["required"] = new JArray("layout"),
                ["additionalProperties"] = false,
            },
        };

        /// <summary>"2x3", "4split", "default" 같은 표기를 정식 이름으로. 못 찾으면 null.</summary>
        public static string Normalize(string s)
        {
            if (string.IsNullOrWhiteSpace(s)) return null;
            var k = s.Trim().ToLowerInvariant().Replace(" ", "").Replace("_", "").Replace("-", "");
            switch (k)
            {
                case "default": case "기본": return "Default";
                case "2by3": case "2x3": case "2×3": return "2 by 3";
                case "4split": case "4분할": return "4 Split";
                case "tall": return "Tall";
                case "wide": return "Wide";
            }
            return null;
        }

        public static JObject Execute(JObject args)
        {
            try
            {
                if (args != null)
                    foreach (var p in args.Properties())
                        if (p.Name != "layout") throw new ArgumentException($"Unknown argument '{p.Name}'. Only 'layout' is allowed.");
                var layout = Normalize((string)args?["layout"]);
                if (layout == null) throw new ArgumentException("layout must be one of: Default, 2 by 3, 4 Split, Tall, Wide.");
                if (EditorApplication.isCompiling || EditorApplication.isUpdating)
                    throw new InvalidOperationException("Unity is compiling or importing. Wait until it finishes, then try again.");

                var previousPending = Pending;
                Pending = layout;
                EditorApplication.update -= Poll;
                EditorApplication.update += Poll;
                return CurrentSceneTools.Result(new
                {
                    layout,
                    scheduled = true,
                    replacedPending = previousPending,
                    note = "Layout change is scheduled and will be applied right after this reply finishes. The chat window will be reopened.",
                }, false);
            }
            catch (Exception e) { return CurrentSceneTools.Result(e.Message, true); }
        }

        static void Poll()
        {
            if (Pending == null) { EditorApplication.update -= Poll; return; }
            if (IsChatBusy != null && IsChatBusy()) return;
            if (EditorApplication.isCompiling || EditorApplication.isUpdating) return;
            EditorApplication.update -= Poll;
            var layout = Pending;
            Pending = null;
            Apply(layout);
        }

        static void Apply(string layout)
        {
            var snapshot = SnapshotChat?.Invoke();
            bool ok = EditorApplication.ExecuteMenuItem("Window/Layouts/" + layout);
            if (!ok) UnityEngine.Debug.LogWarning($"[LocalLLM] editor_layout: 메뉴 'Window/Layouts/{layout}'를 찾지 못했습니다.");
            // 레이아웃 재구성이 끝난 다음 프레임에 채팅 창 복원
            EditorApplication.delayCall += () => RestoreChat?.Invoke(snapshot, layout, ok);
        }
    }
}
