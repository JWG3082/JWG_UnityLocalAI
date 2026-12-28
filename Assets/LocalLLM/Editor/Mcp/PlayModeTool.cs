using System;
using Newtonsoft.Json.Linq;
using UnityEditor;

namespace LocalLLM.Editor.Mcp
{
    /// <summary>
    /// editor_play: 에디터 Play 모드 시작·정지·일시정지·재개.
    /// 상태 변경은 Unity가 다음 에디터 프레임에 적용하므로 결과는 "요청함"과 이전 상태를 돌려준다.
    /// </summary>
    public static class PlayModeTool
    {
        public const string Name = "editor_play";
        static readonly string[] Actions = { "play", "stop", "pause", "resume" };

        public static McpTool Tool() => new McpTool
        {
            Name = Name,
            Description =
                "Control the Unity Editor Play Mode (like the Play/Pause buttons). action: play = enter Play Mode, stop = exit Play Mode, " +
                "pause = pause the running game, resume = unpause. Korean: '플레이/실행/시작/재생' => play, '정지/종료/끝내/그만' => stop, " +
                "'일시정지/멈춰' => pause, '재개/계속/다시 진행' => resume. Scene objects cannot be edited while playing; changes made during Play Mode are lost on stop.",
            InputSchema = new JObject
            {
                ["type"] = "object",
                ["properties"] = new JObject
                {
                    ["action"] = new JObject { ["type"] = "string", ["enum"] = new JArray(Actions), ["description"] = "play, stop, pause or resume." },
                },
                ["required"] = new JArray("action"),
                ["additionalProperties"] = false,
            },
        };

        static string State() =>
            !EditorApplication.isPlaying ? (EditorApplication.isPlayingOrWillChangePlaymode ? "entering" : "stopped")
            : !EditorApplication.isPlayingOrWillChangePlaymode ? "exiting"
            : EditorApplication.isPaused ? "paused" : "playing";

        public static JObject Execute(JObject args)
        {
            try
            {
                var action = ((string)args?["action"])?.Trim().ToLowerInvariant();
                if (Array.IndexOf(Actions, action) < 0) throw new ArgumentException("action must be one of: play, stop, pause, resume.");
                if (EditorApplication.isCompiling || EditorApplication.isUpdating)
                    throw new InvalidOperationException("Unity is compiling or importing. Wait until it finishes, then try again.");

                var before = State();
                bool changed = true;
                string note;
                switch (action)
                {
                    case "play":
                        if (before == "playing" || before == "entering") { changed = false; note = "Already in Play Mode."; }
                        else if (before == "paused") { EditorApplication.isPaused = false; note = "Was paused; resumed."; }
                        else { EditorApplication.isPaused = false; EditorApplication.isPlaying = true; note = "Entering Play Mode on the next editor frame."; }
                        break;
                    case "stop":
                        if (before == "stopped" || before == "exiting") { changed = false; note = "Already stopped (not in Play Mode)."; }
                        else { EditorApplication.isPlaying = false; note = "Exiting Play Mode on the next editor frame. Changes made during play are discarded."; }
                        break;
                    case "pause":
                        if (before == "stopped" || before == "exiting") throw new InvalidOperationException("Not in Play Mode. Use action=play first.");
                        if (before == "paused") { changed = false; note = "Already paused."; }
                        else { EditorApplication.isPaused = true; note = "Paused."; }
                        break;
                    default: // resume
                        if (before == "stopped" || before == "exiting") throw new InvalidOperationException("Not in Play Mode. Use action=play to start.");
                        if (before != "paused") { changed = false; note = "Not paused; already running."; }
                        else { EditorApplication.isPaused = false; note = "Resumed."; }
                        break;
                }
                return CurrentSceneTools.Result(new { action, previousState = before, changed, note }, false);
            }
            catch (Exception e) { return CurrentSceneTools.Result(e.Message, true); }
        }
    }
}
