using System;
using System.Linq;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Debug = UnityEngine.Debug;

namespace LocalLLM.Editor.Mcp
{
    public class McpTool
    {
        public string Name;
        public string Description;
        public JObject InputSchema;
    }

    public class McpToolResult
    {
        public bool IsError;
        public string Text;      // content[].text 를 이어붙인 값
        public JObject Raw;      // result 전체
    }

    public class McpException : Exception
    {
        public McpException(string msg) : base(msg) { }
    }

    /// <summary>
    /// Unity MCP 릴레이(relay_win.exe --mcp)를 자식 프로세스로 띄우고 stdio(줄 단위 JSON-RPC 2.0)로 통신한다.
    /// 주의: 릴레이의 도구 호출은 Unity 메인 스레드에서 실행되므로 메인 스레드에서 Task.Wait()/Result로
    /// 기다리면 교착된다. 반드시 await 로만 사용한다.
    /// </summary>
    public sealed class McpStdioClient : IDisposable
    {
        LocalLLMSettings _settings;
        Func<string, bool> _isToolAllowed;
        readonly string _exe;
        readonly string _args;
        readonly string _clientName;
        readonly string _protocolVersion;
        readonly bool _logStderr;
        readonly bool _logTraffic;

        Process _proc;
        StreamWriter _stdin;
        Thread _readThread;
        Thread _errThread;
        int _nextId;
        readonly object _writeLock = new object();
        readonly ConcurrentDictionary<long, TaskCompletionSource<JObject>> _pending =
            new ConcurrentDictionary<long, TaskCompletionSource<JObject>>();

        public bool IsRunning => _proc != null && !_proc.HasExited;
        public JObject ServerInfo { get; private set; }
        public string ServerProtocolVersion { get; private set; }

        /// <summary>서버 알림(method 이름). 백그라운드 스레드에서 호출된다.</summary>
        public event Action<string, JObject> Notification;
        /// <summary>프로세스 종료. 백그라운드 스레드에서 호출된다.</summary>
        public event Action<int> Exited;

        public McpStdioClient(string exe, string args, string clientName, string protocolVersion,
            bool logStderr, bool logTraffic)
        {
            _exe = exe;
            _args = args ?? "";
            _clientName = clientName;
            _protocolVersion = protocolVersion;
            _logStderr = logStderr;
            _logTraffic = logTraffic;
        }

        public static McpStdioClient FromSettings(LocalLLMSettings s)
        {
            s.ResolveServerCommand(out var exe, out var args);
            return new McpStdioClient(exe, args, s.clientName, s.protocolVersion, s.logRelayStderr, s.logTraffic)
            { _settings = s, _isToolAllowed = s.IsToolAllowed };
        }

        // ---------------- lifecycle ----------------

        public async Task<JObject> StartAsync(TimeSpan initTimeout)
        {
            if (IsRunning) throw new McpException("이미 실행 중입니다.");
            if (!File.Exists(_exe)) throw new McpException($"MCP 서버 실행 파일이 없습니다: {_exe}");

            var psi = new ProcessStartInfo(_exe, _args)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = new UTF8Encoding(false),
                StandardErrorEncoding = new UTF8Encoding(false),
            };
            _proc = new Process { StartInfo = psi, EnableRaisingEvents = true };
            _proc.Exited += (_, __) =>
            {
                int code = -1;
                try { code = _proc.ExitCode; } catch { }
                FailAllPending(new McpException($"릴레이 프로세스 종료 (exit {code})"));
                Exited?.Invoke(code);
            };
            _proc.Start();
            _stdin = new StreamWriter(_proc.StandardInput.BaseStream, new UTF8Encoding(false)) { AutoFlush = true, NewLine = "\n" };

            _readThread = new Thread(ReadLoop) { IsBackground = true, Name = "LocalLLM.Mcp.stdout" };
            _readThread.Start();
            _errThread = new Thread(ErrLoop) { IsBackground = true, Name = "LocalLLM.Mcp.stderr" };
            _errThread.Start();

            var init = await RequestAsync("initialize", new JObject
            {
                ["protocolVersion"] = _protocolVersion,
                ["capabilities"] = new JObject(),
                ["clientInfo"] = new JObject { ["name"] = _clientName, ["version"] = "0.1.0" },
            }, initTimeout);

            ServerInfo = init["serverInfo"] as JObject;
            ServerProtocolVersion = (string)init["protocolVersion"];
            Notify("notifications/initialized", null);
            return init;
        }

        public void Dispose()
        {
            FailAllPending(new McpException("클라이언트 종료"));
            try { _stdin?.Close(); } catch { }
            try
            {
                if (_proc != null && !_proc.HasExited)
                {
                    if (!_proc.WaitForExit(500)) _proc.Kill();
                }
            }
            catch { }
            try { _proc?.Dispose(); } catch { }
            _proc = null;
            _stdin = null;
        }

        // ---------------- MCP methods ----------------

        public async Task<List<McpTool>> ListToolsAsync(TimeSpan timeout)
        {
            var tools = new List<McpTool>();
            string cursor = null;
            do
            {
                var p = new JObject();
                if (cursor != null) p["cursor"] = cursor;
                var r = await RequestAsync("tools/list", p, timeout);
                if (r["tools"] is JArray arr)
                {
                    foreach (var t in arr)
                    {
                        tools.Add(new McpTool
                        {
                            Name = (string)t["name"],
                            Description = (string)t["description"] ?? "",
                            InputSchema = t["inputSchema"] as JObject ?? new JObject { ["type"] = "object" },
                        });
                    }
                }
                cursor = (string)r["nextCursor"];
            } while (!string.IsNullOrEmpty(cursor));
            if (_settings != null) { tools.AddRange(CurrentSceneTools.List()); tools.Add(ScriptSaveTool.Tool()); tools.Add(ScriptSaveTool.ReadTool()); tools.Add(PlayModeTool.Tool()); tools.Add(LayoutTool.Tool()); tools.Add(WindowTool.Tool()); }
            // Local tools are appended last; their schemas must win when the CLI exposes the same name.
            return tools.GroupBy(t => t.Name, StringComparer.Ordinal).Select(g => g.Last()).ToList();
        }

        public Task<McpToolResult> CallToolAsync(string name, JObject arguments, TimeSpan timeout) =>
            CallToolAsync(name, arguments, timeout, CancellationToken.None);

        public async Task<McpToolResult> CallToolAsync(string name, JObject arguments, TimeSpan timeout, CancellationToken ct)
        {
            var r = await RequestAsync("tools/call", new JObject
            {
                ["name"] = name,
                ["arguments"] = arguments ?? new JObject(),
            }, timeout, ct);

            var sb = new StringBuilder();
            if (r["content"] is JArray content)
            {
                foreach (var c in content)
                {
                    var type = (string)c["type"];
                    if (type == "text") sb.AppendLine((string)c["text"]);
                    else if (type == "image") sb.AppendLine($"[image {(string)c["mimeType"]}, {((string)c["data"])?.Length ?? 0} b64 chars]");
                    else sb.AppendLine($"[{type}]");
                }
            }
            if (r["structuredContent"] != null && sb.Length == 0)
                sb.AppendLine(r["structuredContent"].ToString(Formatting.Indented));

            return new McpToolResult
            {
                IsError = (bool?)r["isError"] ?? false,
                Text = sb.ToString().TrimEnd(),
                Raw = r,
            };
        }

        // ---------------- JSON-RPC ----------------

        public async Task<JObject> RequestAsync(string method, JObject @params, TimeSpan timeout,
            CancellationToken ct = default)
        {
            ct.ThrowIfCancellationRequested();
            if (method == "tools/call" && _isToolAllowed != null && !_isToolAllowed((string)@params?["name"] ?? ""))
                throw new McpException("조회 전용 또는 도구 허용 설정에 의해 차단된 호출입니다.");
            if (!IsRunning) throw new McpException("MCP server is not running.");
            if (method == "tools/call" && _settings != null && CurrentSceneTools.Handles((string)@params?["name"]))
            {
                CurrentSceneTools.MaxListedProperties = _settings.maxListedProperties;
                CurrentSceneTools.InferPrimitiveFromName = _settings.inferCreatePrimitiveFromName;
                CurrentSceneTools.MaxEditedArrayElements = Math.Max(1, _settings.maxEditedArrayElements);
                return CurrentSceneTools.Execute((string)@params["name"], @params["arguments"] as JObject ?? new JObject(), _settings.sceneInfoMaxObjects);
            }
            if (method == "tools/call" && _settings != null && (string)@params?["name"] == PlayModeTool.Name)
                return PlayModeTool.Execute(@params["arguments"] as JObject ?? new JObject());
            if (method == "tools/call" && _settings != null && (string)@params?["name"] == LayoutTool.Name)
                return LayoutTool.Execute(@params["arguments"] as JObject ?? new JObject());
            if (method == "tools/call" && _settings != null && (string)@params?["name"] == WindowTool.Name)
                return WindowTool.Execute(@params["arguments"] as JObject ?? new JObject());
            // MCP 창에서 직접 호출할 때용. 채팅 창은 승인 패널에서 경로를 정한 뒤 자체적으로 저장한다.
            if (method == "tools/call" && _settings != null && (string)@params?["name"] == ScriptSaveTool.Name)
            {
                var a = @params["arguments"] as JObject ?? new JObject();
                try
                {
                    var r = ScriptSaveTool.Save((string)a["path"], (string)a["code"], (bool?)a["overwrite"] ?? false);
                    UnityEditor.EditorApplication.delayCall += ScriptSaveTool.Import;
                    return CurrentSceneTools.Result(r, false);
                }
                catch (Exception e) { return CurrentSceneTools.Result(e.Message, true); }
            }
            if (method == "tools/call" && _settings != null && (string)@params?["name"] == ScriptSaveTool.ReadName)
            {
                try { return CurrentSceneTools.Result(ScriptSaveTool.FormatReadResult(ScriptSaveTool.Read((string)@params["arguments"]?["path"], _settings.maxScriptReadChars)), false); }
                catch (Exception e) { return CurrentSceneTools.Result(e.Message, true); }
            }
            long id = Interlocked.Increment(ref _nextId);
            var tcs = new TaskCompletionSource<JObject>(TaskCreationOptions.RunContinuationsAsynchronously);
            _pending[id] = tcs;
            try
            {
                var msg = new JObject { ["jsonrpc"] = "2.0", ["id"] = id, ["method"] = method };
                if (@params != null) msg["params"] = @params;
                Write(msg);
                using (var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct))
                {
                    deadline.CancelAfter(timeout);
                    using (deadline.Token.Register(() => tcs.TrySetCanceled()))
                    {
                        try { return await tcs.Task; }
                        catch (OperationCanceledException)
                        {
                            if (method != "initialize")
                            {
                                try { Notify("notifications/cancelled", new JObject
                                {
                                    ["requestId"] = id,
                                    ["reason"] = ct.IsCancellationRequested ? "User cancelled" : "Request timed out",
                                }); } catch { }
                            }
                            ct.ThrowIfCancellationRequested();
                            throw new McpException($"{method} timed out ({timeout.TotalSeconds:0}s). Server completion is unknown.");
                        }
                    }
                }
            }
            finally { _pending.TryRemove(id, out _); }
        }

        public void Notify(string method, JObject @params)
        {
            var msg = new JObject { ["jsonrpc"] = "2.0", ["method"] = method };
            if (@params != null) msg["params"] = @params;
            Write(msg);
        }

        void Write(JObject msg)
        {
            var line = msg.ToString(Formatting.None);
            if (_logTraffic) Debug.Log($"[LocalLLM MCP →] {Trim(line)}");
            lock (_writeLock)
            {
                if (_stdin == null) throw new McpException("stdin 닫힘");
                _stdin.WriteLine(line);
            }
        }

        void ReadLoop()
        {
            try
            {
                var reader = _proc.StandardOutput;
                string line;
                while ((line = reader.ReadLine()) != null)
                {
                    if (string.IsNullOrWhiteSpace(line)) continue;
                    if (_logTraffic) Debug.Log($"[LocalLLM MCP ←] {Trim(line)}");
                    JObject msg;
                    try { msg = JObject.Parse(line); }
                    catch (Exception e) { Debug.LogWarning($"[LocalLLM MCP] JSON 파싱 실패: {e.Message}\n{Trim(line)}"); continue; }
                    Dispatch(msg);
                }
                FailAllPending(new McpException("MCP stdout closed."));
            }
            catch (Exception e)
            {
                FailAllPending(e);
                if (_proc != null) Debug.LogWarning($"[LocalLLM MCP] stdout 읽기 종료: {e.Message}");
            }
        }

        void Dispatch(JObject msg)
        {
            var idTok = msg["id"];
            var method = (string)msg["method"];

            if (method != null && idTok != null)
            {
                // 서버→클라이언트 요청(ping 등). 지원하지 않는 것은 오류로 응답.
                if (method == "ping")
                    Write(new JObject { ["jsonrpc"] = "2.0", ["id"] = idTok, ["result"] = new JObject() });
                else
                    Write(new JObject
                    {
                        ["jsonrpc"] = "2.0", ["id"] = idTok,
                        ["error"] = new JObject { ["code"] = -32601, ["message"] = $"Method not found: {method}" },
                    });
                return;
            }
            if (method != null)
            {
                try { Notification?.Invoke(method, msg["params"] as JObject); }
                catch (Exception e) { Debug.LogException(e); }
                return;
            }
            if (idTok == null || idTok.Type != JTokenType.Integer) return;
            if (!_pending.TryRemove((long)idTok, out var tcs)) return;

            if (msg["error"] is JObject err)
                tcs.TrySetException(new McpException($"MCP 오류 {(int?)err["code"]}: {(string)err["message"]}"));
            else
                tcs.TrySetResult(msg["result"] as JObject ?? new JObject());
        }

        void ErrLoop()
        {
            try
            {
                var reader = _proc.StandardError;
                string line;
                while ((line = reader.ReadLine()) != null)
                    if (_logStderr) Debug.Log($"[LocalLLM relay] {line}");
            }
            catch { }
        }

        void FailAllPending(Exception e)
        {
            foreach (var kv in _pending)
                if (_pending.TryRemove(kv.Key, out var tcs)) tcs.TrySetException(e);
        }

        static string Trim(string s) => s.Length > 2000 ? s.Substring(0, 2000) + " …" : s;
    }
}
