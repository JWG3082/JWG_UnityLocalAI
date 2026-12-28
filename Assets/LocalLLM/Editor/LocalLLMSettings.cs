using UnityEditor;
using UnityEngine;

namespace LocalLLM.Editor
{
    /// <summary>
    /// Local LLM / Unity MCP 연결 설정. 값은 상수로 두지 않고 이 에셋(Inspector)에서 조정한다.
    /// </summary>
    [CreateAssetMenu(menuName = "Local LLM/Settings", fileName = "LocalLLMSettings")]
    public class LocalLLMSettings : ScriptableObject
    {
        public const string DefaultAssetPath = "Assets/LocalLLM/Settings/LocalLLMSettings.asset";

        [Header("Unity CLI (stdio)")]
        [Tooltip("Unity CLI 실행 파일. 비워 두면 %LOCALAPPDATA%\\Unity\\bin\\unity.exe")]
        public string unityCliPath = "";

        [Tooltip("unity CLI 인자. 도구 필터 예: --tools \"editor.*\" / --exclude-annotations destructive / --tool-groups")]
        public string unityCliArguments = "mcp --non-interactive --no-banner --no-color";

        [Tooltip("인자에 --project-path <현재 프로젝트>를 자동으로 붙인다")]
        public bool unityCliAppendProjectPath = true;

        [Tooltip("MCP initialize 때 Unity에 보이는 클라이언트 이름")]
        public string clientName = "LocalLLM";

        [Tooltip("MCP 프로토콜 버전 (릴레이 확인값: 2025-06-18)")]
        public string protocolVersion = "2025-06-18";

        [Header("Timeouts (seconds)")]
        [Min(1)] public float initializeTimeout = 30f;
        [Min(1)] public float requestTimeout = 120f;

        [Header("Log")]
        [Tooltip("릴레이 stderr 로그를 Console에 출력")]
        public bool logRelayStderr = false;
        [Tooltip("송수신 JSON을 Console에 출력")]
        public bool logTraffic = false;

        [Header("Ollama 채팅")]
        [Tooltip("Ollama 서버 주소")]
        public string ollamaUrl = "http://localhost:11434";

        [Tooltip("채팅 모델 (도구 호출을 지원하는 모델)")]
        public string model = "qwen2.5-coder:7b";

        [Tooltip("채팅 창 모델 목록에서 숨길 모델 이름 접두사 (예: phi4 → phi4-mini:latest 등 모두 숨김). Ollama에서 삭제하지는 않는다.")]
        public string[] hiddenModelPrefixes = { "phi4" };

        [Tooltip("컨텍스트 크기 (num_ctx). RTX 3070 8GB 기준 8K~16K 권장")]
        [Min(512)] public int numCtx = 16384;

        [Range(0f, 2f)] public float temperature = 0.2f;

        public enum ThinkMode { NotSent, Off, On }

        [Tooltip("생각 과정(think). Off: 끔, On: 켬(느려지고 numPredict를 더 씀, 지원 모델만), NotSent: 요청에 넣지 않고 모델 기본값 사용")]
        public ThinkMode think = ThinkMode.Off;

        [Tooltip("응답 하나의 최대 생성 토큰 수(num_predict). 상한에 걸린 응답은 도구 실행·저장에 사용하지 않습니다.")]
        [Min(1)] public int numPredict = 2048;

        [Tooltip("모델을 메모리에 유지하는 시간 (keep_alive). 예: 5m, 30m, -1(계속)")]
        public string keepAlive = "30m";

        [Tooltip("Ollama 응답 하나를 기다리는 최대 시간(초)")]
        [Min(5)] public float chatTimeout = 300f;

        [TextArea(3, 10)]
        public string systemPrompt =
            "너는 Unity 에디터 안에서 동작하는 도우미다. 한국어로 간결하게 답한다.\n" +
            "Unity 씬·에셋·콘솔 정보가 필요할 때만 도구를 호출하고, 도구 결과를 근거로 답한다.\n" +
            "Unity_RunCommand의 Code는 `internal class CommandScript : IRunCommand` 형식의 C# 코드여야 한다.";

        [Header("후속 요청 문맥")]
        [Tooltip("이전 작업의 대상·필드·요청 요약에 쓸 최대 글자 수. 이전 도구 프로토콜/소스 전문은 재전송하지 않습니다.")]
        [Min(1000)] public int maxHistoricalContextChars = 6000;
        [Tooltip("이전 대화 요약을 JSON 대신 짧은 문장으로 넣는다(지난 get_info 목록 제외). 끄면 예전 JSON 요약. 12-04: JSON 속 changed 모양을 모델이 인자로 베끼고, 지운 오브젝트를 있는 것으로 오해하던 문제 대응.")]
        public bool historyAsPlainText = true;

        [Tooltip("요청 내용에 따라 스크립트 수정과 Inspector/컴포넌트 도구를 나눠 모델에 제공합니다. 허용 정책을 넘어서 도구를 추가하지 않습니다.")]
        public bool focusToolsPerRequest = true;
        [Tooltip("같은 Inspector 값 재요청을 최신 조회와 비교할 때 사용할 숫자/단위 표현. value 그룹을 사용합니다.")]
        public string inspectorAssignmentValuePattern = @"(?<value>-?\d+(?:\.\d+)?)\s*(?:초|으로|로)";
        public string inspectorOnlyRequestPattern = @"(?:Inspector|인스펙터)\s*(?:값)?\s*만|스크립트(?:\s*코드)?(?:는|를)?\s*수정하지";
        public string componentRequestPattern = @"(?:컴포넌트|component|Rigidbody|Collider).*(?:붙여|부착|추가|제거|삭제)|스크립트.*(?:붙여|부착)|(?:붙여|부착).*(?:스크립트|컴포넌트)";
        public string sceneObjectRequestPattern = @"(?:오브젝트|객체|큐브|스피어|Cube|Sphere).*(?:생성|만들)|(?:생성|만들).*(?:오브젝트|객체|큐브|스피어|Cube|Sphere)";
        public string sourceEditRequestPattern = @"(?:스크립트|코드|소스).*(?:수정|편집|변경|(?:변수|필드).*(?:추가|삭제|제거))|\.cs.*(?:수정|추가|변경)|(?:색상|색|컬러|color)\s*순서|로직|함수|메서드";
        public string inspectorRequestPattern = @"Inspector|인스펙터|^\s*(?:(?:그럼|그러면|이번엔|이번에는|다시)\s*)?\d+(?:\.\d+)?\s*(?:초|개|배)?\s*(?:로|으로)";
        [Tooltip("요청이 consoleRequestPattern과 맞지 않으면 console_get/console_status를 모델에 주지 않는다(변경 후 요청 없는 콘솔 조회로 답변이 엇나가는 것 방지). 스크립트 수정 요청은 컴파일 오류 확인을 위해 예외.")]
        public bool hideConsoleToolsUnlessAsked = true;
        [Tooltip("변경 도구가 거절 뒤 재호출로 성공했는데 최종 답변이 그 오류 문구를 되풀이하면, 답변을 실제 성공 결과 요약으로 바꾼다.")]
        public bool replaceResolvedErrorEcho = true;
        [Tooltip("변경이 성공한 요청의 최종 답변을 도구 결과와 대조: 태그·오류 문구/도구 호출을 시키는 답변/실제로 바꿨는데 '이미'라는 답변은 결과 요약으로 교체, 내용 없는 짧은 답변엔 결과를 덧붙임. 콘솔 질문에 내용이 없으면 콘솔 요약을 덧붙임.")]
        public bool verifyFinalAnswer = true;
        [Tooltip("사용자에게 도구 호출을 시키는 답변 판정(근사).")]
        public string finalAnswerToolMentionPattern = @"(?:current_scene_\w+|console_(?:get|status)|editor_status|get_info|script_(?:read|save)|material_\w+).{0,20}(?:호출|실행|사용)\s*(?:하세요|해\s*주세요|하십시오|해야)|(?:호출|실행)\s*하세요|\bcall\s+\w+_\w+";
        [Tooltip("실제로 바꿨는데 '이미' 그렇다고 하는 답변 판정(근사).")]
        public string finalAnswerAlreadyPattern = @"이미\s*(?:존재|있|설정|되어|돼|적용|같은|변경)|already\s+(?:exists?|set|there|applied)";
        [Tooltip("이 글자 수보다 짧고 대상 이름도 없는 최종 답변에는 결과 요약을 덧붙인다.")]
        [Min(0)] public int finalAnswerMinChars = 20;
        [Tooltip("콘솔 도구를 줄 요청 판정(근사 정규식).")]
        public string consoleRequestPattern = @"콘솔|console|에러|오류|error|로그|log|경고|warning|컴파일";

        [Header("도구 호출")]
        [Tooltip("MCP가 연결돼 있으면 모델에 도구를 넘긴다")]
        public bool useMcpTools = true;

        [Tooltip("조회 전용 모드에서는 아래 목록의 도구만 허용합니다. 씬 수정, 저장, 임의 코드 실행은 기본 차단됩니다.")]
        public bool readOnlyMode = false;

        [Tooltip("변경은 current_scene_* 도구를 통해 현재 활성 씬의 오브젝트에만 적용합니다. 임의 코드, 다른 씬, 에셋 변경은 차단됩니다.")]
        public bool currentSceneOnly = true;

        public string ModeLabel => readOnlyMode ? "조회 전용" : currentSceneOnly ? "현재 씬만 수정" : "수정 허용";

        [Tooltip("조회 전용에서 허용할 정확한 도구 이름. 필요한 조회 도구만 추가하세요.")]
        public System.Collections.Generic.List<string> readOnlyTools = new System.Collections.Generic.List<string>
        {
            "console_get", "console_status", "editor_status", "scene_list_open", "scene_get_hierarchy",
            "gameobject_find", "gameobject_get_selection", "component_get_fields", "asset_find", "asset_read_text",
        };

        [Tooltip("모델에 넘길 도구 이름. 비우면 전부. 끝에 *를 붙이면 접두사 일치 (예: Unity_SceneView_*)")]
        public System.Collections.Generic.List<string> allowedTools = new System.Collections.Generic.List<string>();

        [Tooltip("도구 실행 전에 사용자 승인을 받는다 (autoApproveTools에 있는 도구는 제외)")]
        [HideInInspector]
        public bool requireApproval = false;

        [Tooltip("승인 없이 실행할 읽기 전용 도구. 끝에 * 가능")]
        [HideInInspector]
        public System.Collections.Generic.List<string> autoApproveTools = new System.Collections.Generic.List<string>
        {
            "Unity_GetConsoleLogs",
            "Unity_Camera_Capture",
            "Unity_SceneView_*",
            "Unity_AssetGeneration_GetModels",
        };

        [Tooltip("한 번의 질문에서 도구 호출을 반복할 최대 횟수")]
        [Min(1)] public int maxToolRounds = 8;

        [Tooltip("모델에 넘길 도구 설명 최대 글자 수 (0 = 자르지 않음). 컨텍스트 절약용")]
        [Min(0)] public int maxToolDescriptionChars = 1500;

        [Tooltip("모델에 돌려줄 도구 결과 최대 글자 수 (0 = 자르지 않음)")]
        [Min(0)] public int maxToolResultChars = 4000;

        [Tooltip("current_scene_get_info가 한 번에 나열할 오브젝트 수(루트부터). 모델이 maxObjects로 이 값의 4배까지 늘릴 수 있다. 결과가 maxToolResultChars에서 잘리지 않게 작게 유지")]
        [Min(1)] public int sceneInfoMaxObjects = 30;

        [Tooltip("모델이 tool_calls 대신 본문에 JSON({\"name\",\"arguments\"})으로 도구 호출을 쓰면 그것도 도구 호출로 처리")]
        public bool parseTextToolCalls = true;

        [Tooltip("한 번에 보낸 호출 묶음에서 current_scene_get_info가 먼저 실행됐으면, 뒤의 변경 호출에 들어 있는 잘못된/자리표시자 sceneHandle을 그 결과값으로 바꿔 실행")]
        public bool fillSceneHandleFromBatchInfo = true;

        [Tooltip("씬 변경 요청이면 모델 호출 전에 앱이 current_scene_get_info를 먼저 실행해 sceneHandle·오브젝트 ID를 넣어 준다(모델이 sceneHandle을 지어내 1라운드씩 낭비하는 문제 방지).")]
        public bool prefetchSceneInfo = true;
        [Tooltip("prefetchSceneInfo를 적용할 요청 표현(대소문자 무시)")]
        public string sceneEditRequestPattern =
            @"생성|만들|삭제|지워|없애|활성|부모|자식|옮겨|이동|회전|크기|위치|이름|바꿔|변경|설정|추가|제거|붙여|부착|속성|컴포넌트|저장";

        [Tooltip("요청에서 부모/자식 관계를 읽는 정규식(named group: parent, child). set_parent 인자가 이것과 정반대면 실행하지 않고 되돌린다. 이름은 영문·숫자만 인식")]
        public System.Collections.Generic.List<string> parentRelationPatterns = new System.Collections.Generic.List<string>
        {
            @"(?<parent>[A-Za-z0-9_\-]+)\s*(?:은|는|이|가|을|를)\s*(?<child>[A-Za-z0-9_\-]+)\s*의\s*부모",
            @"(?<child>[A-Za-z0-9_\-]+)\s*(?:은|는|이|가|을|를)\s*(?<parent>[A-Za-z0-9_\-]+)\s*의\s*(?:자식|하위|child)",
            @"(?<child>[A-Za-z0-9_\-]+)\s*(?:을|를)\s*(?<parent>[A-Za-z0-9_\-]+)\s*(?:밑|아래|안)\s*(?:에|으로|로)",
        };

        [Tooltip("기존 스크립트 수정 저장에서 코드가 원본과 같으면(공백 무시) 저장하지 않고 요청한 변경이 빠졌다고 모델에게 되돌린다.")]
        public bool rejectUnchangedScriptSave = true;

        [Tooltip("current_scene_create에 primitive가 없을 때 이름(Cube1, 큐브 등)으로 Cube/Sphere 등을 추론한다. 끄면 primitive 없이는 빈 오브젝트를 만든다.")]
        public bool inferCreatePrimitiveFromName = true;

        [Tooltip("한 요청 안에서 같은 도구를 같은 인자로 다시 부르면 실행하지 않고 '이미 실행됨'을 돌려준다(변경 중복 적용·조회 반복 방지).")]
        public bool skipRepeatedToolCalls = true;

        [Header("한 요청에 여러 대상 변경")]
        [Tooltip("모델에게 요청한 대상을 모두 바꾸라고 지시하고, 일부만 실패하면 성공·실패를 나눠 보고하며 실패한 호출은 다시 요청한다. 끄면 예전 동작(여러 호출을 막지는 않음)")]
        public bool handleMultiTargetChanges = true;
        [Tooltip("요청에서 식별한 씬 오브젝트와 다른 대상을 모델이 바꾸려 하면 실행 전에 거절한다. 이름·경로가 요청에 명시된 경우에만 적용한다.")]
        public bool guardUnrequestedSceneTargets = true;

        [TextArea(2, 5)]
        public string multiTargetInstructions =
            "One request may name several objects or several changes. Make one tool call for EVERY requested target and change, " +
            "using each target's own ID/path and values. Do not give the final answer until all of them have been called. " +
            "Do not change objects the user did not ask for. " +
            "When a request explicitly marks one target as missing, do not query that name alone or let it block the others; use the full fresh scene list, change every requested target that exists, and treat an unlisted name as missing without another filtered lookup. " +
            "If a requested object does not exist in the current_scene_get_info result, still change the others, " +
            "do not substitute another object, and say in the final answer (in Korean) which name was not found.";

        [Tooltip("요청에 없는 대상으로 명시된 오브젝트 이름을 읽는다. 모델이 안내를 빠뜨려도 변경 결과에 사실대로 덧붙인다.")]
        public string explicitMissingObjectPattern = @"(?:없는|존재하지\s*않는)\s*(?:오브젝트|객체)?\s*(?<name>[A-Za-z_][A-Za-z0-9_-]*|[\p{L}\p{N}_-]+)";

        [Tooltip("앱이 최종 답변을 도구 결과로 바꿀 때, 모델 답변 중 이 정규식과 맞는 문장(못 찾은 대상 안내)은 남긴다. 정규식 근사")]
        public string notFoundSentencePattern = @"찾(?:지|을\s*수)\s*(?:못|없)|존재하지\s*않|not\s+found|does\s+not\s+exist";

        [Tooltip("모델 답변에서 '대상이 없다'는 문장을 알아본다. 앱이 실제 씬 목록에서도 없음을 확인했을 때만 재요청 없이 그대로 안내한다. 정규식 근사")]
        public string missingObjectAnswerPattern = @"없(?:습니다|어|으므로|으니|네요|다)|찾(?:지|을\s*수)\s*(?:못|없)|존재하지\s*않|not\s+found|does\s+not\s+exist";

        [Tooltip("똑같은 인자의 변경 호출이 이 횟수만큼 실패하면, 새로 성공한 변경이 없을 때 반복을 멈추고 성공·실패를 알린다. 0이면 끔")]
        [Min(0)] public int maxIdenticalFailures = 2;

        [Header("코드 수정 요청 인식")]
        [Tooltip("요청에 스크립트 이름이 있고 코드 표현이나 코드 속 문자열을 바꾸라고 하면, '스크립트'라는 말이 없어도 원본을 읽고 씬 값 변경 도구를 빼서 script_save로 고치게 한다")]
        public bool detectSourceEditByScriptName = true;
        [Tooltip("코드를 직접 가리키는 표현(근사 정규식)")]
        public string codeEditCuePattern = @"Debug\.\w+|[A-Za-z_]\w*\([^)]*\)|(?:로그|출력)\s*(?:문구|메시지|내용)|(?<![A-Za-z_])(?:Awake|Start|Update|FixedUpdate|LateUpdate|OnEnable|OnDisable|OnDestroy|OnTrigger\w*|OnCollision\w*)(?![A-Za-z_])|메서드|메소드|함수|코루틴|라이프\s*사이클";
        [Tooltip("스크립트 이름과 함께 쓰면 코드 수정으로 보는 변수·필드 추가 표현. 값 변경 요청은 맞지 않아야 한다(근사 정규식)")]
        public string memberAddCuePattern = @"(?:변수|필드)\s*(?:를|을|로|도)?\s*(?:(?:[A-Za-z_]\w*|\d+|하나|한|두|세|몇|더)\s*개?\s*(?:를|을|도)?\s*){0,3}(?:추가|만들|선언)";
        [Tooltip("코드 수정과 함께 스크립트를 오브젝트에 붙여 달라는 표현(근사 정규식)")]
        public string attachCuePattern = @"붙여|붙이고|부착|넣어\s*(?:주고|줘\s*그리고)|넣고";
        [Tooltip("변경 요청으로 인식되지 않는 문장(\"만드는 거 가능해?\")도 기존 스크립트 이름과 코드 표현이 있으면 경로를 찾아 원본을 먼저 읽어 준다(읽기만)")]
        public bool prefetchSourceForCodeQuestion = true;
        [Tooltip("원본을 읽지 않은 기존 스크립트 저장을 거절할 때 원본을 함께 돌려주고, 재요청 횟수를 한 번 되돌려 준다")]
        public bool attachSourceOnUnreadSave = true;
        [Tooltip("스크립트 이름 없이 코드를 고쳐 달라고 하면, Hierarchy에서 선택한 오브젝트에 붙은 스크립트를 대상으로 잡는다. 여러 개면 되묻는다")]
        public bool useSelectedObjectScript = true;
        [Tooltip("\"이 스크립트\", \"방금 만든 메소드\"처럼 가리키면 대화에서 마지막으로 다룬 스크립트를 대상으로 잡는다(선택한 오브젝트보다 우선)")]
        public bool carryOverLastScript = true;
        [Tooltip("앞에서 다룬 스크립트를 가리키는 표현(근사 정규식)")]
        public string followUpScriptCuePattern = @"(?<![가-힣])(?:이|그|저|해당|위)\s*(?:스크립트|코드|파일|메소드|메서드|함수|클래스)|(?:지금|방금|아까)\s*(?:만든|추가한|작성한|저장한|본)?\s*(?:그\s*)?(?:스크립트|코드|파일|메소드|메서드|함수|클래스)";
        [Tooltip("스크립트를 읽기만 하는 표현. 스크립트 이름과 함께 있으면 원본을 먼저 읽어 준다(근사 정규식)")]
        public string readScriptCuePattern = @"구조|내용|파악|분석|설명|읽어|리뷰|뭐\s*(?:하|야|가\s*있)";
        [Tooltip("asset_find가 종류(type) 조건 때문에 결과가 없으면 조건을 빼고 한 번 더 검색한다")]
        public bool retryAssetFindWithoutType = true;

        [Header("콘솔에서 확인 요청 → Debug.Log")]
        [Tooltip("\"콘솔에서 확인하고 싶어\"라고 하면 대상 스크립트(말한 이름 → 직전에 다룬 것 → 선택한 오브젝트)를 읽고 Debug.Log를 넣게 한다")]
        public bool autoDebugLogForConsoleRequest = true;
        [Tooltip("콘솔에 값을 보여 달라는 표현(근사 정규식)")]
        public string consoleOutputCuePattern = @"(?:콘솔|console|Debug\.Log|디버그\s*로그).*(?:확인|볼\s*수|보이|보여|보고\s*싶|출력|찍|뜨|나오|사용|넣|추가)";
        [Tooltip("위 표현이 있어도 Debug.Log 추가로 보지 않는 표현(오류 조회·삭제 요청, 근사 정규식)")]
        public string consoleOutputExcludePattern = @"에러|오류|경고|error|warning|지워|삭제|제거|없애|빼\s*줘";
        [TextArea(3, 8)]
        [Tooltip("위 요청일 때 모델에게 주는 지침")]
        public string consoleOutputInstructions =
            "The user wants to SEE values in the Unity Console when pressing Play. In Unity C# that is Debug.Log (there is no console.log or Console.log). " +
            "If the source already logs every value the user asked about, do not save anything: answer in Korean that the Debug.Log is already there and to press Play. " +
            "Otherwise call script_save now with the SAME path and the COMPLETE file, adding Debug.Log in Start (or right where the value is computed) " +
            "and keeping all existing code and logs.";
        [Tooltip("이름 없이도 '코드를 고치는 말'로 보는 표현. codeEditCuePattern에 더해 적용(근사 정규식)")]
        public string selectedScriptCuePattern = @"(?:변수|필드)\s*(?:를|을)?\s*(?:하나\s*)?(?:더\s*)?(?:추가|만들|선언)|(?:이|선택한)\s*(?:스크립트|코드)";
        [Tooltip("새 스크립트를 만들라는 표현. 맞으면 선택한 오브젝트의 스크립트를 쓰지 않는다(근사 정규식)")]
        public string newScriptCuePattern = @"(?:새|새로운)\s*(?:스크립트|클래스)|(?:스크립트|클래스)\s*(?:를|을)?\s*(?:하나\s*)?(?:새로\s*)?(?:만들|생성|작성)";

        [TextArea(2, 5)]
        [Tooltip("기존 메서드 이름을 바꾸라는 코드 수정 요청에서 모델이 본문을 주석 처리하거나 버리지 않도록 하는 편집 지침.")]
        public string sourceEditInstructions =
            "When the user asks to change or replace a method (including Unity lifecycle methods such as Update and Start), preserve every executable statement and its behavior. Move the complete requested method body to the destination method; if that method already exists, merge the statements into it instead of creating a duplicate. Never satisfy a method replacement by commenting out or deleting the source body. If the requested move changes behavior (for example per-frame Update work becoming one-time Start work), explain the consequence and ask a focused question instead of silently changing semantics. Keep unrelated code unchanged.";

        [Header("Tool response recovery")]
        [Min(0)] public int maxUnverifiedResponseRetries = 1;

        [Tooltip("도구가 이미 성공했는데 모델이 그 결과를 <tool_response>로 다시 출력하면, 같은 도구를 또 부르지 말고 결과를 요약하라고 보내는 문구")]
        [TextArea(2, 5)]
        public string echoSummaryNudge =
            "The tool already ran and its REAL result is in the tool message above. Do not call it again and do not print tool_response tags. " +
            "Answer the user now in plain Korean text with a short summary of that result.";

        [Header("Intent-only recovery (\"하겠습니다\"만 말하고 도구를 안 부를 때)")]
        [Tooltip("도구 호출 없이 '하겠습니다' 같은 예고만 한 응답에 다시 호출을 요청하는 최대 횟수 (질문 1개당). 0이면 끔")]
        [Min(0)] public int maxIntentOnlyRetries = 2;

        [Tooltip("도구 호출이 없는 응답이 이 정규식과 맞으면 '예고만 하고 멈춘 응답'으로 본다 (대소문자 무시)")]
        public string intentOnlyPattern = @"겠습니다|하겠|할게요|드릴게요|해볼게|\b(I will|I'll|Let me|Let's|Now I|Next,? I)\b";

        [Tooltip("예고만 한 응답 뒤에 모델에게 보내는 재요청 문구")]
        [TextArea(2, 5)]
        public string intentOnlyNudge =
            "You announced an action but did not call any tool, so nothing was executed. " +
            "If the user's request is not finished, call the next tool now and output only the call JSON " +
            "{\"name\":\"tool_name\",\"arguments\":{...}}. If it is already finished, give the final answer based only on actual tool results.";

        [Header("실행 요청 복구")]
        [Tooltip("사용자의 명시적인 변경 요청을 찾는 정규식. 재시도 횟수는 maxIntentOnlyRetries로 제한합니다. 동일한 일반 답변 반복은 별도로 감지해 중단합니다.")]
        public string actionRequestPattern =
            @"(?:(?:삭제|제거|추가|변경|수정|생성|저장|적용|부착|연결|설정|조절)\s*(?:해\s*줘|해주세요|해\s*줄래)|(?:줄여|바꿔|고쳐|지워|없애|붙여|만들어|옮겨)(?:\s*줘|주세요|\s*줄래)?[.!?\sㅡㅋㅠ]*$|(?:바꿀|고칠|수정할|변경할|추가할|삭제할|조절할|설정할)\s*수\s*있(?:어|니|나요|을까)|(?:바꾸는|수정하는|변경하는|추가하는)\s*(?:거|것)?\s*가능|^(?:그럼|그러면|이번엔|이번에는|다시)\s*(?:\d+(?:\.\d+)?\s*(?:초|개|배)?\s*(?:로|으로)|원래대로)|^\s*\d+(?:\.\d+)?\s*(?:초|개|배)?\s*(?:로|으로)[.!?\s]*$)";

        [Tooltip("actionRequestPattern에 더해, '스크립트 저장'·'부모로 설정해'처럼 변경 동사로 끝나는 짧은 요청도 변경 요청으로 본다. 물음표로 끝나면 제외.")]
        public string actionRequestEndPattern =
            @"(?:삭제|제거|추가|변경|수정|생성|저장|적용|부착|연결|설정|조절|활성화|비활성화|이동|회전)\s*(?:해\s*줘|해\s*주세요|해|하자|해라|하기)?[.!\s]*$";

        [Tooltip("변경 요청인데 모델이 도구 없이 되묻는 질문(?/까요로 끝남)으로 답하면 재요청·차단하지 않고 그대로 보여준다(대상·값이 빠진 모호한 요청용).")]
        public bool allowClarifyingQuestion = true;

        [TextArea(2, 5)]
        public string actionRequestNudge =
            "The user requested an actual Unity change, but no change tool has been executed in this request. " +
            "Changing the answer text or listing components does not change Unity. " +
            "Call the next available tool now using only valid call JSON. For a scene component change, " +
            "first get current_scene_get_info with the OBJECT name, inspect current_scene_get_components, " +
            "then call the appropriate change tool using the real sceneHandle, target and index. " +
            "For existing script changes, script_read first, then script_save preserving unrelated behavior. " +
            "Only claim completion after the corresponding change tool succeeds. Respect disabled tools and user cancellation.";

        [Header("스크립트 저장 (script_save)")]
        [Tooltip("모델이 만든 C# 스크립트를 파일로 저장하는 도구를 쓴다. 저장 전에는 항상 승인 패널(코드 전체·경로·덮어쓰기)을 띄운다. 조회 전용에서는 꺼진다.")]
        public bool allowScriptSave = true;

        [Min(1000)] public int maxScriptReadChars = 16000;

        [Tooltip("모델이 경로를 안 주거나 잘못 줬을 때 승인 패널에 미리 채울 폴더 (최종 경로는 저장 전에 직접 정함)")]
        public string scriptDefaultFolder = "Assets/LocalLLM/Generated";

        [Tooltip("모델이 코드 블록만 출력하고 script_save를 부르지 않았을 때 다시 요청하는 문구")]
        [TextArea(2, 5)]
        public string codeWithoutSaveNudge =
            "You printed C# code as text, but nothing was saved. Printing code does not change the file. " +
            "Call script_save now with the SAME path you read and code = the COMPLETE edited file that includes the requested change. " +
            "Output only the call JSON.";

        [Header("대화 로그")]
        [Tooltip("모든 요청·모델 원문 응답·도구 호출/결과를 JSONL 파일로 남긴다(실패 분석용). 요청에는 시스템 프롬프트와 전체 대화가 들어가므로 파일이 커질 수 있다.")]
        public bool saveChatLog = true;

        [Tooltip("로그 폴더(프로젝트 루트 기준, Assets 밖). 하루 한 파일 chat_yyyyMMdd.jsonl")]
        public string chatLogFolder = "LocalLLMLogs";

        [Header("컴포넌트 · 머티리얼 · 씬 저장")]
        [Tooltip("current_scene_add_component / remove_component / set_field 사용")]
        public bool allowComponentEdits = true;

        [Tooltip("material_set_property / material_create / current_scene_assign_material 사용 (.mat 에셋만, 백업 없음)")]
        public bool allowMaterialEdits = true;

        [Tooltip("current_scene_save 사용 (항상 승인, 백업 없음)")]
        public bool allowSceneSave = true;

        [Header("Play 모드")]
        [Tooltip("editor_play 도구 사용 (Play 시작·정지·일시정지·재개). 조회 전용 모드에서는 꺼진다")]
        public bool allowPlayModeControl = true;

        [Tooltip("editor_play 실행 전에 승인 패널(실행/거부)을 띄운다")]
        public bool requirePlayModeApproval = true;

        [Header("에디터 레이아웃")]
        [Tooltip("editor_layout 도구 사용 (Unity 기본 레이아웃 Default/2 by 3/4 Split/Tall/Wide 중 선택). 조회 전용 모드에서는 꺼진다")]
        public bool allowLayoutControl = true;

        [Tooltip("editor_layout 실행 전에 승인 패널(실행/거부)을 띄운다. 저장하지 않은 사용자 창 배치는 레이아웃을 바꾸면 사라진다")]
        public bool requireLayoutApproval = false;

        [Tooltip("이 정규식과 맞는 요청은 레이아웃 요청으로 보고 씬 정보 미리 조회(prefetchSceneInfo)와 도구 묶음 축소를 건너뛴다. 정규식 근사")]
        public string layoutRequestPattern = @"레이아웃|layout|창\s*배치|2\s*(?:by|x|×|바이)\s*3|4\s*(?:split|분할)";

        [Header("에디터 창 열기·닫기")]
        [Tooltip("editor_window 도구 사용 (Console/Timeline/Animation/Animator/Project/Hierarchy/Inspector/Scene/Game/Lighting/Profiler 열기·닫기, 다른 창 옆 탭으로 붙이기). 조회 전용 모드에서는 꺼진다")]
        public bool allowWindowControl = true;

        [Tooltip("editor_window 실행 전에 승인 패널(실행/거부)을 띄운다")]
        public bool requireWindowApproval = false;

        [Tooltip("이 정규식과 맞는 요청은 창 열기·닫기 요청으로 보고 씬 정보 미리 조회와 도구 묶음 축소를 건너뛴다. 정규식 근사")]
        public string windowRequestPattern =
            @"^(?!.*(?:컴포넌트|component|스크립트|script|머티리얼|material))(?:.*(?:콘솔|타임라인|애니메이션|애니메이터|프로젝트|하이어라키|계층|인스펙터|씬\s*뷰|게임\s*뷰|라이팅|조명|프로파일러|console|timeline|animation|animator|project|hierarchy|inspector|scene\s*view|game\s*view|lighting|profiler|창|윈도우|window).*(?:열어|닫아|띄워|추가|없애|빼|켜|꺼|붙여|옆에|탭에|탭으로))";

        /// <summary>레이아웃 또는 창 열기·닫기 요청(씬과 무관한 에디터 UI 요청)인가.</summary>
        public bool IsEditorUiRequest(string request)
        {
            if (string.IsNullOrWhiteSpace(request)) return false;
            foreach (var p in new[] { layoutRequestPattern, windowRequestPattern })
            {
                if (string.IsNullOrWhiteSpace(p)) continue;
                try { if (System.Text.RegularExpressions.Regex.IsMatch(request, p, System.Text.RegularExpressions.RegexOptions.IgnoreCase)) return true; }
                catch (System.ArgumentException) { }
            }
            return false;
        }

        [Tooltip("컴포넌트 필드·머티리얼 속성 조회 결과에 한 번에 보여줄 개수")]
        [Min(5)] public int maxListedProperties = 40;

        [Tooltip("Inspector 배열·리스트 한 필드에 저장할 최대 원소 수")]
        [Min(1)] public int maxEditedArrayElements = 256;

        [Tooltip("스크립트 컴파일(도메인 리로드)로 끊긴 MCP 연결을 리로드 후 자동으로 다시 연결")]
        public bool autoReconnectAfterReload = true;

        [TextArea(4, 12)]
        public string toolCallInstructions =
            "Use native function tool_calls when a Unity action or fresh observation is requested. " +
            "If native calls are unavailable, output only {\"name\":\"tool_name\",\"arguments\":{...}} with real schema arguments. " +
            "Never write tool_response tags or invent tool results. Wait for the actual tool result. " +
            "For scene edits, call current_scene_get_info alone first, then use its exact sceneHandle. " +
            "For a Cube mesh, current_scene_create needs primitive=Cube; omitting primitive creates an Empty object. " +
            "For a fresh existence check, call current_scene_get_info with filter matching the object name; prior results are not a fresh check.";


        public static bool MatchesAny(string name, System.Collections.Generic.List<string> patterns)
        {
            if (patterns == null) return false;
            foreach (var p in patterns)
            {
                if (string.IsNullOrWhiteSpace(p)) continue;
                var t = p.Trim();
                if (t.EndsWith("*") ? name.StartsWith(t.Substring(0, t.Length - 1), System.StringComparison.Ordinal)
                                    : name == t) return true;
            }
            return false;
        }

        public bool IsToolAllowed(string name) => name == Mcp.WindowTool.Name
            ? allowWindowControl && !readOnlyMode &&
              (allowedTools == null || allowedTools.TrueForAll(string.IsNullOrWhiteSpace) || MatchesAny(name, allowedTools))
            : name == Mcp.LayoutTool.Name
            ? allowLayoutControl && !readOnlyMode &&
              (allowedTools == null || allowedTools.TrueForAll(string.IsNullOrWhiteSpace) || MatchesAny(name, allowedTools))
            : name == Mcp.PlayModeTool.Name
            ? allowPlayModeControl && !readOnlyMode &&
              (allowedTools == null || allowedTools.TrueForAll(string.IsNullOrWhiteSpace) || MatchesAny(name, allowedTools))
            : name == Mcp.ScriptSaveTool.ReadName
            ? (allowedTools == null || allowedTools.TrueForAll(string.IsNullOrWhiteSpace) || MatchesAny(name, allowedTools))
            : name == Mcp.ScriptSaveTool.Name
            ? allowScriptSave && !readOnlyMode &&
              (allowedTools == null || allowedTools.TrueForAll(string.IsNullOrWhiteSpace) || MatchesAny(name, allowedTools))
            : (!Mcp.CurrentSceneTools.IsComponentEdit(name) || allowComponentEdits) &&
              (!Mcp.CurrentSceneTools.IsMaterialEdit(name) || allowMaterialEdits) &&
              (!Mcp.CurrentSceneTools.IsSceneSave(name) || allowSceneSave) &&
              (readOnlyMode
                ? (Mcp.CurrentSceneTools.IsReadOnly(name) || (readOnlyTools != null && readOnlyTools.Contains(name)))
                : (!currentSceneOnly || Mcp.CurrentSceneTools.Handles(name) || (readOnlyTools != null && readOnlyTools.Contains(name)))) &&
            (allowedTools == null || allowedTools.TrueForAll(string.IsNullOrWhiteSpace) || MatchesAny(name, allowedTools));

        // script_save는 경로·덮어쓰기를 사용자가 정해야 하므로 설정과 무관하게 항상 승인 패널을 띄운다.
        public bool NeedsApproval(string name) => name == Mcp.ScriptSaveTool.Name || (name == Mcp.PlayModeTool.Name && requirePlayModeApproval) ||
            (name == Mcp.LayoutTool.Name && requireLayoutApproval) ||
            (name == Mcp.WindowTool.Name && requireWindowApproval);

        public string GetSystemPrompt(System.Collections.Generic.IEnumerable<string> toolNames)
        {
            var prompt = (systemPrompt ?? "").Replace(
                "Unity_RunCommand의 Code는 `internal class CommandScript : IRunCommand` 형식의 C# 코드여야 한다.", "");
            var names = new System.Collections.Generic.HashSet<string>(toolNames);
            if (names.Count > 0 && !string.IsNullOrWhiteSpace(toolCallInstructions))
                prompt += "\n" + toolCallInstructions;

            if (names.Count == 0)
                return prompt + "\n현재 실행 가능한 도구가 없습니다. 직접 실행했다고 말하지 마세요.";
            prompt += "\n지금 제공된 도구만 실제 호출하세요. 실행 요청에는 코드 예시만 답하지 말고 알맞은 도구를 호출하세요.";
            prompt += "\nInspector value changes: get_info -> get_components(component=type) -> set_field with the returned field path. " +
                      "For arrays/lists or nested structs, query get_components with field=the exact path to inspect children. " +
                      "Set a whole array/list with a JSON array; set a nested struct with a JSON object, or edit its exact child path. " +
                      "Do not edit C# just to change an existing serialized value. Source changes still require script_read -> script_save. " +
                      "tool_response is NEVER a tool name; do not call it or copy an error message into a tool call.";
            if (names.Contains("current_scene_add_component"))
                prompt += "\nTo attach an existing script to an object, call current_scene_get_info then current_scene_add_component. " +
                          "Set target to the object ID/path and type to the script class name, filename (HelloTest.cs), or Assets/ script path. " +
                          "Do not call script_save merely to attach an existing script. Do not claim a script is not MonoBehaviour or cannot be attached without a real tool error. " +
                          "If a newly saved script is still compiling, wait until compilation finishes before attaching.";
            if (names.Contains(Mcp.ScriptSaveTool.Name))
                prompt += "\nChanging Update logic, Time.frameCount to Time.deltaTime, timers, or other C# expressions requires editing script source with script_save, not current_scene_set_field. " +
                          "Time.deltaTime is a Unity API, not a serialized component field named timeDelta. " +
                          "Use set_field only for an existing serialized field returned by get_components. " +
                          "For existing-source edits, call script_read first to obtain the actual source and resolved path, then script_save with the edited complete source and the SAME path. Preserve unrelated code and the existing behavior except for exactly what was asked. Never invent a field. " +
                          "Time.deltaTime and other Time.* values are read-only: never assign to them; keep a timer in your own private field.";
            if (names.Contains(Mcp.ScriptSaveTool.Name) && !string.IsNullOrWhiteSpace(sourceEditInstructions))
                prompt += "\n" + sourceEditInstructions;
            if (names.Contains(Mcp.ScriptSaveTool.Name))
                prompt += "\n스크립트 작성·적용 요청이면 script_save를 호출해 code에 파일 전체 C# 코드를 넣으세요(path는 제안값, 최종 경로는 사용자가 정함). " +
                          "MonoBehaviour는 파일 이름과 클래스 이름을 같게 하세요. 저장 후 Unity가 다시 컴파일하므로 저장은 그 턴의 마지막 호출로 하세요.";
            if (readOnlyMode)
                return prompt + "\n현재 조회 전용입니다. 씬·에셋 생성, 수정, 삭제, 저장과 코드 실행은 차단됩니다. 변경 요청에는 조회 전용임을 설명하세요.";
            if (handleMultiTargetChanges && !string.IsNullOrWhiteSpace(multiTargetInstructions))
                prompt += "\n" + multiTargetInstructions;
            if (currentSceneOnly)
            {
                if (names.Contains("current_scene_get_info"))
                    prompt += "\n현재 활성 씬만 수정합니다. current_scene_get_info로 이번 요청의 sceneHandle과 대상을 다시 확인하세요. " +
                              "컴포넌트는 get_components로 확인한 뒤 add_component/remove_component/set_field를 사용하세요. 중복은 index로 구분합니다.";
                if (names.Contains("material_create"))
                    prompt += "\n기본 머티리얼 색 변경은 material_create 후 current_scene_assign_material을 사용합니다.";
                if (names.Contains("current_scene_save"))
                    prompt += "\n씬 저장은 사용자 요청 시에만 current_scene_save로 합니다.";
                return prompt + "\n현재 제공된 도구만 사용하세요. 다른 씬 열기와 임의 코드 실행은 차단됩니다. 이전 작업의 Inspector 전용 조건을 새로운 소스 수정 요청에 적용하지 마세요.";
            }
            if (names.Contains("script_eval"))
                prompt += "\n현재 Unity CLI MCP입니다. C# 실행은 script_eval의 code 인자에 C# 문장을 전달합니다. IRunCommand 래퍼와 Unity_RunCommand는 사용하지 마세요.";
            return prompt;
        }

        public string ResolvedUnityCliPath
        {
            get
            {
                if (!string.IsNullOrWhiteSpace(unityCliPath)) return unityCliPath;
                var local = System.Environment.GetFolderPath(System.Environment.SpecialFolder.LocalApplicationData);
                return System.IO.Path.Combine(local, "Unity", "bin", "unity.exe");
            }
        }

        /// <summary>선택된 서버의 실행 파일과 인자.</summary>
        public void ResolveServerCommand(out string exe, out string args)
        {
            exe = ResolvedUnityCliPath;
            args = unityCliArguments ?? "";
            if (unityCliAppendProjectPath && !args.Contains("--project-path"))
            {
                var project = System.IO.Path.GetDirectoryName(Application.dataPath);
                args += $" --project-path \"{project}\"";
            }
        }

        public static LocalLLMSettings LoadOrCreate()
        {
            var s = AssetDatabase.LoadAssetAtPath<LocalLLMSettings>(DefaultAssetPath);
            if (s != null) return s;

            var dir = System.IO.Path.GetDirectoryName(DefaultAssetPath).Replace('\\', '/');
            if (!AssetDatabase.IsValidFolder(dir))
                AssetDatabase.CreateFolder("Assets/LocalLLM", "Settings");

            s = CreateInstance<LocalLLMSettings>();
            AssetDatabase.CreateAsset(s, DefaultAssetPath);
            AssetDatabase.SaveAssets();
            return s;
        }
    }
}

