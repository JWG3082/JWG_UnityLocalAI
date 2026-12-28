using System;
using System.IO;
using System.Text;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace LocalLLM.Editor.Chat
{
    /// <summary>
    /// 채팅 한 줄 = JSON 한 줄(JSONL)로 Assets 밖 폴더에 이어 쓴다. 도메인 리로드·창 닫기와 무관하게 남아
    /// 실패한 대화를 나중에 분석할 수 있다. 로그 쓰기 실패는 채팅을 막지 않는다.
    /// 종류(kind): user / request / response / tool / info / error
    /// </summary>
    public static class ChatTranscriptLog
    {
        static string s_path;
        static string s_day;

        public static string CurrentPath => s_path;

        public static void Write(LocalLLMSettings settings, string kind, JObject data)
        {
            if (settings == null || !settings.saveChatLog) return;
            try
            {
                var folder = string.IsNullOrWhiteSpace(settings.chatLogFolder) ? "LocalLLMLogs" : settings.chatLogFolder.Trim();
                var day = DateTime.Now.ToString("yyyyMMdd");
                if (s_path == null || s_day != day || !s_path.StartsWith(folder, StringComparison.Ordinal))
                {
                    Directory.CreateDirectory(folder);
                    s_day = day;
                    s_path = folder.TrimEnd('/', '\\') + "/chat_" + day + ".jsonl";
                }
                var line = new JObject { ["time"] = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff"), ["kind"] = kind };
                if (data != null) foreach (var p in data.Properties()) line[p.Name] = p.Value;
                File.AppendAllText(s_path, line.ToString(Formatting.None) + "\n", new UTF8Encoding(false));
            }
            catch (Exception) { /* 로그 실패는 무시 */ }
        }
    }
}
