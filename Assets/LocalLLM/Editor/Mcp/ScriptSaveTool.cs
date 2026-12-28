using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using Newtonsoft.Json.Linq;
using UnityEditor;

namespace LocalLLM.Editor.Mcp
{
    /// <summary>
    /// 모델이 만든 C# 스크립트를 파일로 저장하는 로컬 도구(script_save).
    /// 최종 경로·덮어쓰기는 채팅 창 승인 패널에서 사용자가 정한다. 백업 파일은 만들지 않는다.
    /// 저장하면 Unity가 다시 컴파일하므로(도메인 리로드) MCP 연결과 진행 중 대화는 끊긴다.
    /// </summary>
    public static class ScriptSaveTool
    {
        public const string Name = "script_save";
        public const string ReadName = "script_read";

        public static McpTool ReadTool() => new McpTool
        {
            Name = ReadName,
            Description = "Read an existing C# script before editing its source. Accepts an exact Assets/ path or unique filename/class name. Returns the resolved path and full source. Use script_save with that same path to propose the edited complete file; saving requires user approval.",
            InputSchema = new JObject
            {
                ["type"] = "object",
                ["properties"] = new JObject
                {
                    ["path"] = new JObject { ["type"] = "string", ["description"] = "Assets/ script path, filename such as ColorChanger.cs, or class name such as ColorChanger." }
                },
                ["required"] = new JArray("path"),
                ["additionalProperties"] = false
            }
        };

        /// <summary>
        /// script_read 결과를 모델에게 돌려줄 텍스트로 만든다. {path, code} JSON으로 주면 작은 모델이 그 모양을 그대로
        /// 흉내 내 &lt;tool_response&gt;로 수정본을 출력하므로(2026-12-02 로그), 안내문 + 코드 블록으로 주고 다음 행동(script_save)을 명시한다.
        /// </summary>
        public static string FormatReadResult(JObject read)
        {
            var path = (string)read["path"];
            var code = (string)read["code"];
            const string fence = "```";
            return "ORIGINAL SOURCE of " + path + " (read result; this is not your answer)." + Environment.NewLine +
                   "To modify it, call script_save now with path \"" + path + "\" and code = the COMPLETE edited file. " +
                   "Do not print this result, and never write <tool_response> tags." + Environment.NewLine +
                   fence + "csharp" + Environment.NewLine + code + Environment.NewLine + fence;
        }

        public static JObject Read(string path, int maxChars)
        {
            var p = Normalize(path);
            if (!p.Contains("/") && !string.IsNullOrWhiteSpace(p))
            {
                if (!p.EndsWith(".cs", StringComparison.OrdinalIgnoreCase)) p += ".cs";
                var filename = p;
                var matches = AssetDatabase.FindAssets(Path.GetFileNameWithoutExtension(p) + " t:MonoScript", new[] { "Assets" })
                    .Select(AssetDatabase.GUIDToAssetPath)
                    .Where(x => string.Equals(Path.GetFileName(x), filename, StringComparison.OrdinalIgnoreCase)).ToArray();
                if (matches.Length != 1)
                    throw new ArgumentException(matches.Length == 0 ? "Script not found: " + p : "Ambiguous filename; use an exact path: " + string.Join(", ", matches));
                p = matches[0];
            }
            var error = Validate(p, out p);
            if (error != null) throw new ArgumentException(error);
            if (!File.Exists(p)) throw new FileNotFoundException("Script not found: " + p);
            var code = File.ReadAllText(p);
            if (code.Length > maxChars)
                throw new InvalidOperationException("Script exceeds maxScriptReadChars; increase that Inspector setting before reading. Source was not truncated.");
            return new JObject { ["path"] = p, ["code"] = code };
        }


        public static McpTool Tool() => new McpTool
        {
            Name = Name,
            Description = "Save a complete C# script file into the Unity project. Put the FULL file content in code. " +
                          "path is only a suggestion (e.g. Assets/LocalLLM/Generated/MyScript.cs); the user chooses the final path " +
                          "and whether to overwrite in an approval dialog. Saving triggers recompilation, which ends this conversation turn.",
            InputSchema = new JObject
            {
                ["type"] = "object",
                ["properties"] = new JObject
                {
                    ["path"] = new JObject { ["type"] = "string", ["description"] = "Suggested project path under Assets/, ending with .cs." },
                    ["code"] = new JObject { ["type"] = "string", ["description"] = "Full C# source of the file." },
                },
                ["required"] = new JArray("code"),
                ["additionalProperties"] = false,
            },
        };

        static readonly Regex s_className = new Regex(@"\b(?:class|struct|interface|enum)\s+([A-Za-z_]\w*)");

        /// <summary>승인 패널의 기본 경로: 모델이 준 경로가 쓸 만하면 그대로, 아니면 기본 폴더 + 클래스 이름.</summary>
        public static string SuggestPath(string modelPath, string code, string defaultFolder)
        {
            if (!string.IsNullOrWhiteSpace(modelPath) && Validate(modelPath.Trim(), out _) == null) return Normalize(modelPath.Trim());
            var m = s_className.Match(code ?? "");
            var file = (m.Success ? m.Groups[1].Value : "NewScript") + ".cs";
            var folder = string.IsNullOrWhiteSpace(defaultFolder) ? "Assets" : defaultFolder.Trim().TrimEnd('/', '\\');
            return Normalize(folder + "/" + file);
        }

        public static string Normalize(string path) => (path ?? "").Trim().Replace('\\', '/');

        /// <summary>경로 검사. 문제 없으면 null, 있으면 사유. normalized에 정리된 경로.</summary>
        public static string Validate(string path, out string normalized)
        {
            normalized = Normalize(path);
            if (normalized.Length == 0) return "경로가 비어 있습니다.";
            if (!normalized.StartsWith("Assets/", StringComparison.Ordinal)) return "경로는 Assets/ 로 시작해야 합니다.";
            if (!normalized.EndsWith(".cs", StringComparison.OrdinalIgnoreCase)) return "파일 확장자는 .cs 여야 합니다.";
            if (normalized.Contains("..") || normalized.Contains("//")) return "경로에 .. 이나 // 를 쓸 수 없습니다.";
            if (normalized.IndexOfAny(Path.GetInvalidPathChars()) >= 0 || Path.GetFileName(normalized).IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
                return "경로에 쓸 수 없는 문자가 있습니다.";
            if (Path.GetFileNameWithoutExtension(normalized).Length == 0) return "파일 이름이 없습니다.";
            return null;
        }

        // 작은 모델이 자주 내는, 컴파일이 확실히 깨지는 패턴만 저장 전에 거른다(깨진 스크립트가 저장되면 에디터 전체 컴파일이 막힌다).
        static readonly Regex s_readOnlyTimeAssign = new Regex(
            @"\bTime\s*\.\s*(deltaTime|unscaledDeltaTime|smoothDeltaTime|time|unscaledTime|fixedTime|frameCount|realtimeSinceStartup)\s*(\+|-|\*|/|%)?=(?!=)");
        static readonly Regex s_structMemberAssign = new Regex(
            @"\b(?:transform|\w+\.transform)\s*\.\s*(position|localPosition|localScale|eulerAngles|localEulerAngles)\s*\.\s*([xyz])\s*(\+|-|\*|/)?=(?!=)");

        static readonly Regex s_timeAsComponent = new Regex(
            @"\b(?:GetComponent(?:InParent|InChildren)?|TryGetComponent|AddComponent)\s*(?:<\s*(?:global::)?(?:UnityEngine\s*\.\s*)?Time\s*>|\(\s*typeof\s*\(\s*(?:global::)?(?:UnityEngine\s*\.\s*)?Time\s*\))|\bnew\s+(?:global::)?(?:UnityEngine\s*\.\s*)?Time\s*\(");

        /// <summary>저장 전 검사. 문제 없으면 null, 있으면 모델에게 돌려줄 오류 설명(수정해서 script_save를 다시 호출하게 한다).</summary>
        public static string Lint(string code)
        {
            if (string.IsNullOrEmpty(code)) return null;
            var sb = new StringBuilder();
            if (s_timeAsComponent.IsMatch(code))
                sb.Append("Invalid Unity Time usage (can cause CS0176): Time is not a Component. " +
                    "Never use GetComponent<Time>(), TryGetComponent<Time>(), AddComponent<Time>(), or new Time(). " +
                    "Read UnityEngine.Time properties through the type, and track elapsed time in your own private timer field " +
                    "(accumulate Time.deltaTime, compare with the existing interval, then reset/subtract the interval). ");
            var m = s_readOnlyTimeAssign.Match(code);
            if (m.Success)
                sb.Append($"Compile error CS0200: 'Time.{m.Groups[1].Value}' is read-only and cannot be assigned. Never assign to or accumulate into Time.* properties; ")
                  .Append("read them and keep your own state in a private field of the class (declare the field, update it from Time.deltaTime, compare it to the threshold). ");
            m = s_structMemberAssign.Match(code);
            if (m.Success)
                sb.Append($"Compile error CS1612: cannot assign transform.{m.Groups[1].Value}.{m.Groups[2].Value} directly (it is a struct copy); assign a whole new Vector3 instead. ");
            return sb.Length == 0 ? null : "Not saved: " + sb + "Fix the code and call script_save again with the complete file (keep all unrelated behavior).";
        }

        /// <summary>
        /// 이 저장이 덮어쓸 기존 스크립트 경로. 모델이 준 경로가 이미 있으면 그것, 없으면 코드의 클래스 이름과 같은 파일이 프로젝트에 하나 있으면 그것.
        /// (경로 없이 저장하면 기본 폴더에 같은 클래스가 하나 더 생겨 컴파일이 깨지므로 기존 파일을 찾아 준다.) 없으면 null.
        /// </summary>
        public static string ResolveExisting(string modelPath, string code)
        {
            if (!string.IsNullOrWhiteSpace(modelPath) && Validate(modelPath.Trim(), out var p) == null && File.Exists(p)) return p;
            var m = s_className.Match(code ?? "");
            if (!m.Success) return null;
            var file = m.Groups[1].Value + ".cs";
            var matches = AssetDatabase.FindAssets(m.Groups[1].Value + " t:MonoScript", new[] { "Assets" })
                .Select(AssetDatabase.GUIDToAssetPath)
                .Where(x => string.Equals(Path.GetFileName(x), file, StringComparison.OrdinalIgnoreCase)).ToArray();
            return matches.Length == 1 ? matches[0] : null;
        }

        // 필드·메서드 선언 이름 추출(근사). 한 줄에서 "형식 이름 (" 또는 "형식 이름 =/;" 꼴.
        static readonly Regex s_member = new Regex(
            @"^\s*(?:\[[^\]]*\]\s*)*(?:(?:public|private|protected|internal|static|readonly|const|override|virtual|abstract|async|sealed)\s+)*" +
            @"[A-Za-z_][\w<>\[\],\.\?]*\s+([A-Za-z_]\w*)\s*(?:\(|=|;|\{)", RegexOptions.Multiline);
        static readonly string[] s_notMember = { "return", "new", "else", "using", "namespace", "class", "struct", "enum", "interface", "if", "for", "foreach", "while", "switch", "var" };
        static readonly Regex s_removeWords = new Regex(@"삭제|제거|지워|없애|빼|delete|remove|drop", RegexOptions.IgnoreCase);

        static System.Collections.Generic.HashSet<string> MemberNames(string code)
        {
            var set = new System.Collections.Generic.HashSet<string>();
            foreach (Match m in s_member.Matches(code ?? ""))
            {
                var line = m.Value.TrimStart();
                var first = line.Split(' ', '\t', '(')[0];
                if (Array.IndexOf(s_notMember, first) >= 0) continue;
                set.Add(m.Groups[1].Value);
            }
            return set;
        }

        /// <summary>
        /// 기존 파일을 덮어쓰는 수정본이 원래 있던 필드·메서드를 말없이 지웠는지 검사한다(작은 모델이 원본을 안 읽고 새로 쓰는 문제 방어).
        /// 사용자 요청에 삭제/제거 표현이 있으면 통과. 문제 없으면 null.
        /// </summary>
        /// <summary>"Update를 Start로", "update로 되어 있는 거 Start로"처럼 그 멤버를 다른 것으로 바꾸라고 했는지(근사).</summary>
        static bool AskedToReplace(string request, string member) => request != null && Regex.IsMatch(request,
            @"(?<![A-Za-z0-9_])" + Regex.Escape(member) + @"\s*(?:\(\))?\s*(?:메서드|메소드|함수)?\s*" +
            @"(?:(?:으?로)\s*되어\s*있는\s*(?:거|것|부분|걸)?\s*)?(?:를|을|->|→)?\s*[A-Za-z_]\w*\s*(?:\(\))?\s*(?:메서드|메소드|함수)?\s*(?:으?로)",
            RegexOptions.IgnoreCase);

        public static string CheckPreserved(string oldCode, string newCode, string userRequest)
        {
            if (string.IsNullOrEmpty(oldCode) || (userRequest != null && s_removeWords.IsMatch(userRequest))) return null;
            var missing = MemberNames(oldCode).Where(n => !MemberNames(newCode).Contains(n) && !AskedToReplace(userRequest, n)).ToArray();
            if (missing.Length == 0) return null;
            return "Not saved: your edited file dropped existing members that were not asked to be removed: " + string.Join(", ", missing) +
                   ". Keep ALL original fields and methods; change only what the user asked for, and call script_save again with the complete file.";
        }

        static readonly Regex s_methodReplacement = new Regex(
            @"(?<![A-Za-z0-9_])(?<source>[A-Za-z_][A-Za-z0-9_]*)\s*(?:(?:메서드|메소드|함수)\s*)?" +
            @"(?:로\s*되어\s*있는\s*(?:거|것|부분|걸)?\s*)?(?:를|을)?\s*" +
            @"(?<target>[A-Za-z_][A-Za-z0-9_]*)\s*(?:(?:메서드|메소드|함수)\s*)?(?:으?로)\s*(?:바꿔|바꾸|바꿀|변경|옮겨|옮기)",
            RegexOptions.IgnoreCase);

        /// <summary>
        /// "Update를 Start로"처럼 기존 메서드 이동을 요청했을 때 본문이 잘려 저장되는 것을 막는다.
        /// 실행문이 있는 원본 본문은 대상 메서드 안에 그대로 남아야 한다. 주석만 든 빈 메서드는 제거할 수 있다.
        /// </summary>
        public static string CheckMethodReplacementPreserved(string oldCode, string newCode, string userRequest)
        {
            if (string.IsNullOrEmpty(oldCode) || string.IsNullOrEmpty(newCode) || string.IsNullOrEmpty(userRequest)) return null;
            var request = s_methodReplacement.Match(userRequest);
            if (!request.Success) return null;
            var sourceName = request.Groups["source"].Value;
            var targetName = request.Groups["target"].Value;
            if (string.Equals(sourceName, targetName, StringComparison.OrdinalIgnoreCase)) return null;
            if (!TryGetMethodBody(oldCode, sourceName, out var sourceBody)) return null;

            var executableSource = NormalizeExecutableBody(sourceBody);
            if (executableSource.Length == 0) return null;
            if (TryGetMethodBody(newCode, sourceName, out var remainingSource) && NormalizeExecutableBody(remainingSource).Length > 0)
                return $"Not saved: the requested method {sourceName} still has executable statements. Move its complete body into {targetName} and remove the old method.";
            if (!TryGetMethodBody(newCode, targetName, out var targetBody) ||
                !NormalizeExecutableBody(targetBody).Contains(executableSource))
                return $"Not saved: changing {sourceName} to {targetName} must preserve its complete executable body. Move every original statement into {targetName}; do not keep only its condition or replace it with comments.";
            return null;
        }

        // 일반적인 블록형 메서드 본문을 순서대로 비교한다. 오버로드도 각각 검사한다.
        static readonly Regex s_methodStart = new Regex(
            @"(?m)^[ \t]*(?:(?:public|private|protected|internal|static|virtual|override|abstract|async|new|sealed|extern|partial)\s+)*" +
            @"[A-Za-z_][\w<>\[\],.?]*\s+(?<name>[A-Za-z_]\w*)\s*\([^{};]*\)\s*\{");

        public static bool PreservesMethods(string original, string proposal)
        {
            if (string.IsNullOrWhiteSpace(original) || string.IsNullOrWhiteSpace(proposal)) return false;
            string[] Bodies(string source)
            {
                var bodies = new System.Collections.Generic.List<string>();
                for (var m = s_methodStart.Match(source); m.Success; )
                {
                    int open = m.Index + m.Length - 1;
                    int close = FindMatchingBrace(source, open);
                    if (close < 0) return null;
                    bodies.Add(m.Groups["name"].Value + ":" +
                        NormalizeExecutableBody(source.Substring(open + 1, close - open - 1)).Trim());
                    m = s_methodStart.Match(source, close + 1);
                }
                return bodies.ToArray();
            }
            var before = Bodies(original);
            var after = Bodies(proposal);
            return before != null && after != null && before.SequenceEqual(after);
        }

        static bool TryGetMethodBody(string code, string methodName, out string body)
        {
            body = null;
            var declaration = Regex.Match(code ?? "", @"(?m)^[ \t]*(?:(?:public|private|protected|internal|static|virtual|override|abstract|async|new|sealed|extern)\s+)*" +
                @"[A-Za-z_][\w<>\[\],.?]*\s+" + Regex.Escape(methodName) + @"\s*\([^{};]*\)\s*\{");
            if (!declaration.Success) return false;
            int open = declaration.Index + declaration.Length - 1;
            int close = FindMatchingBrace(code, open);
            if (close < 0) return false;
            body = code.Substring(open + 1, close - open - 1);
            return true;
        }

        static int FindMatchingBrace(string code, int open)
        {
            int depth = 0;
            bool lineComment = false, blockComment = false, inString = false, inChar = false, verbatim = false;
            for (int i = open; i < code.Length; i++)
            {
                char c = code[i], next = i + 1 < code.Length ? code[i + 1] : '\0';
                if (lineComment) { if (c == '\n') lineComment = false; continue; }
                if (blockComment) { if (c == '*' && next == '/') { blockComment = false; i++; } continue; }
                if (inString)
                {
                    if (verbatim && c == '"' && next == '"') { i++; continue; }
                    if (!verbatim && c == '\\') { i++; continue; }
                    if (c == '"') inString = false;
                    continue;
                }
                if (inChar)
                {
                    if (c == '\\') { i++; continue; }
                    if (c == '\'') inChar = false;
                    continue;
                }
                if (c == '/' && next == '/') { lineComment = true; i++; continue; }
                if (c == '/' && next == '*') { blockComment = true; i++; continue; }
                if (c == '"') { inString = true; verbatim = i > 0 && code[i - 1] == '@'; continue; }
                if (c == '\'') { inChar = true; continue; }
                if (c == '{') depth++;
                else if (c == '}' && --depth == 0) return i;
            }
            return -1;
        }

        static string NormalizeExecutableBody(string body)
        {
            var clean = new StringBuilder();
            bool lineComment = false, blockComment = false, inString = false, inChar = false, verbatim = false;
            for (int i = 0; i < (body ?? "").Length; i++)
            {
                char c = body[i], next = i + 1 < body.Length ? body[i + 1] : '\0';
                if (lineComment) { if (c == '\n') { lineComment = false; clean.Append(' '); } continue; }
                if (blockComment) { if (c == '*' && next == '/') { blockComment = false; i++; clean.Append(' '); } continue; }
                if (inString)
                {
                    clean.Append(c);
                    if (verbatim && c == '"' && next == '"') { clean.Append(next); i++; continue; }
                    if (!verbatim && c == '\\' && i + 1 < body.Length) { clean.Append(body[++i]); continue; }
                    if (c == '"') inString = false;
                    continue;
                }
                if (inChar)
                {
                    clean.Append(c);
                    if (c == '\\' && i + 1 < body.Length) { clean.Append(body[++i]); continue; }
                    if (c == '\'') inChar = false;
                    continue;
                }
                if (c == '/' && next == '/') { lineComment = true; i++; continue; }
                if (c == '/' && next == '*') { blockComment = true; i++; continue; }
                if (c == '"') { inString = true; verbatim = i > 0 && body[i - 1] == '@'; clean.Append(c); continue; }
                if (c == '\'') { inChar = true; clean.Append(c); continue; }
                if (!char.IsWhiteSpace(c)) clean.Append(c);
            }
            return clean.ToString();
        }

        public static bool Exists(string path) => File.Exists(Normalize(path));

        /// <summary>
        /// 파일을 저장한다(임포트는 하지 않음 — 호출 측에서 대화를 정리한 뒤 Import()로 컴파일을 시작한다).
        /// 백업 파일은 만들지 않는다(사용자 지시, 2026-12-03). 결과 JSON: saved, path, created(새 파일 여부).
        /// </summary>
        public static JObject Save(string path, string code, bool overwrite)
        {
            var err = Validate(path, out var p);
            if (err != null) throw new ArgumentException(err);
            if (string.IsNullOrWhiteSpace(code)) throw new ArgumentException("code가 비어 있습니다.");

            // All save routes, including the code-block button, must validate before any file write.
            var lint = Lint(code);
            if (lint != null) throw new InvalidOperationException(lint);

            bool exists = File.Exists(p);
            if (exists && !overwrite) throw new InvalidOperationException($"이미 있는 파일입니다: {p} (덮어쓰기를 선택하지 않음)");
            var dir = Path.GetDirectoryName(p);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            File.WriteAllText(p, code.Replace("\r\n", "\n"), new UTF8Encoding(false));

            return new JObject
            {
                ["saved"] = true, ["path"] = p, ["created"] = !exists,
                ["note"] = "Saved. Unity will recompile now; MCP reconnects automatically after the reload.",
            };
        }

        /// <summary>저장한 파일을 임포트해 컴파일을 시작한다(새 폴더일 수 있어 Refresh 사용).</summary>
        public static void Import() => AssetDatabase.Refresh();
    }
}
