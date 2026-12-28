using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace LocalLLM.Editor.Chat
{
    public class OllamaChatResponse
    {
        public string Content;
        public JArray ToolCalls;      // [{function:{name, arguments}}], 없으면 null
        public JObject RawMessage;    // message 객체 그대로 (대화 기록에 다시 넣는다)
        public int PromptTokens;
        public int OutputTokens;
        public string DoneReason;
        public bool HitTokenLimit;
        public double Seconds;
    }

    /// <summary>
    /// Ollama /api/chat (stream=false) 호출. await로만 사용한다 (continuation은 Unity 메인 스레드로 돌아온다).
    /// </summary>
    public static class OllamaClient
    {
        static readonly HttpClient s_http = new HttpClient { Timeout = Timeout.InfiniteTimeSpan };

        public static async Task<OllamaChatResponse> ChatAsync(LocalLLMSettings s, JArray messages, JArray tools,
            CancellationToken ct)
        {
            messages = await PrepareImageMessagesAsync(s, messages, ct);
            var body = new JObject
            {
                ["model"] = s.model,
                ["messages"] = messages,
                ["stream"] = false,
                ["keep_alive"] = s.keepAlive,
                ["options"] = new JObject
                {
                    ["num_ctx"] = s.numCtx,
                    ["num_predict"] = Math.Max(1, s.numPredict),
                    ["temperature"] = s.temperature,
                },
            };
            if (tools != null && tools.Count > 0) body["tools"] = tools;
            if (s.think != LocalLLMSettings.ThinkMode.NotSent) body["think"] = s.think == LocalLLMSettings.ThinkMode.On;

            using (var cts = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                cts.CancelAfter(TimeSpan.FromSeconds(s.chatTimeout));
                var json = await PostAsync(s, "/api/chat", body, cts.Token, ct);

                var msg = json["message"] as JObject ?? new JObject();
                var calls = msg["tool_calls"] as JArray;
                return new OllamaChatResponse
                {
                    Content = (string)msg["content"] ?? "",
                    ToolCalls = calls != null && calls.Count > 0 ? calls : null,
                    RawMessage = msg,
                    PromptTokens = (int?)json["prompt_eval_count"] ?? 0,
                    OutputTokens = (int?)json["eval_count"] ?? 0,
                    DoneReason = (string)json["done_reason"],
                    HitTokenLimit = string.Equals((string)json["done_reason"], "length", StringComparison.OrdinalIgnoreCase) ||
                        (string.IsNullOrEmpty((string)json["done_reason"]) &&
                         ((int?)json["eval_count"] ?? 0) >= Math.Max(1, s.numPredict)),
                    Seconds = ((long?)json["total_duration"] ?? 0) / 1e9,
                };
            }
        }

        /// <summary>설정한 모델이 메모리에 올라와 있는지 (/api/ps). 확인하지 못하면 true(안내를 띄우지 않는다).</summary>
        public static async Task<bool> IsModelLoadedAsync(LocalLLMSettings s, CancellationToken ct)
        {
            using (var cts = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                cts.CancelAfter(TimeSpan.FromSeconds(3));
                try
                {
                    using (var res = await s_http.GetAsync(Url(s, "/api/ps"), cts.Token))
                    {
                        if (!res.IsSuccessStatusCode) return true;
                        if (!(JObject.Parse(await res.Content.ReadAsStringAsync())["models"] is JArray models)) return true;
                        var latest = s.model + ":latest";
                        foreach (var m in models)
                        {
                            var name = (string)m["name"];
                            if (string.Equals(name, s.model, StringComparison.OrdinalIgnoreCase) ||
                                string.Equals(name, latest, StringComparison.OrdinalIgnoreCase)) return true;
                        }
                        return false;
                    }
                }
                catch (Exception) when (!ct.IsCancellationRequested) { return true; }
            }
        }

        /// <summary>설치된 모델 이름 목록 (/api/tags).</summary>
        public static async Task<List<string>> ListModelsAsync(LocalLLMSettings s, CancellationToken ct)
        {
            using (var cts = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                cts.CancelAfter(TimeSpan.FromSeconds(10));
                HttpResponseMessage res;
                try { res = await s_http.GetAsync(Url(s, "/api/tags"), cts.Token); }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                { throw new Exception("Ollama 응답 없음 (/api/tags 10초 초과). ollama serve가 실행 중인지 확인하세요."); }
                catch (HttpRequestException e)
                { throw new Exception($"Ollama 연결 실패 ({s.ollamaUrl}): {e.Message}"); }

                using (res)
                {
                    var text = await res.Content.ReadAsStringAsync();
                    if (!res.IsSuccessStatusCode) throw new Exception($"Ollama {(int)res.StatusCode}: {text}");
                    var list = new List<string>();
                    if (JObject.Parse(text)["models"] is JArray arr)
                        foreach (var m in arr) list.Add((string)m["name"]);
                    list.Sort(StringComparer.OrdinalIgnoreCase);
                    return list;
                }
            }
        }

        static async Task<JObject> PostAsync(LocalLLMSettings s, string path, JObject body,
            CancellationToken token, CancellationToken userToken)
        {
            using var content = new StringContent(body.ToString(Formatting.None), Encoding.UTF8, "application/json");
            HttpResponseMessage res;
            try { res = await s_http.PostAsync(Url(s, path), content, token); }
            catch (OperationCanceledException) when (!userToken.IsCancellationRequested)
            { throw new Exception($"Ollama 응답 시간 초과 ({s.chatTimeout:0}s)"); }
            catch (HttpRequestException e)
            { throw new Exception($"Ollama 연결 실패 ({s.ollamaUrl}): {e.Message}"); }

            using (res)
            {
                var text = await res.Content.ReadAsStringAsync();
                if (!res.IsSuccessStatusCode)
                {
                    string err = text;
                    try { err = (string)JObject.Parse(text)["error"] ?? text; } catch { }
                    throw new Exception($"Ollama {(int)res.StatusCode}: {err}");
                }
                return JObject.Parse(text);
            }
        }

        public static async Task<bool> SupportsVisionAsync(LocalLLMSettings s, CancellationToken ct)
        {
            using (var cts = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                cts.CancelAfter(TimeSpan.FromSeconds(s.chatTimeout));
                var info = await PostAsync(s, "/api/show", new JObject { ["model"] = s.model }, cts.Token, ct);
                if (info["capabilities"] is JArray caps)
                    foreach (var cap in caps) if ((string)cap == "vision") return true;
                return info["projector_info"] is JObject projector && projector.Count > 0;
            }
        }

        static async Task<JArray> PrepareImageMessagesAsync(LocalLLMSettings s, JArray messages, CancellationToken ct)
        {
            bool hasImages = false;
            foreach (var m in messages) if (m["images"] is JArray images && images.Count > 0) hasImages = true;
            if (!hasImages || await SupportsVisionAsync(s, ct)) return messages;
            var copy = (JArray)messages.DeepClone();
            foreach (var m in copy)
                if (m is JObject obj && obj["images"] != null)
                {
                    obj.Remove("images");
                    obj["content"] = ((string)obj["content"] ?? "") +
                        "\n[Images were not sent: this model does not support vision. Do not describe unseen images.]";
                }
            return copy;
        }

        static string Url(LocalLLMSettings s, string path) => (s.ollamaUrl ?? "").TrimEnd('/') + path;
    }
}
