# LocalLLM: Unity 개발을 돕는 한국어 AI 에이전트

Unity 에디터 안의 채팅창에서 한국어로 요청하면, 내 PC에서 실행되는 AI 모델(Ollama)이 씬을 조회하고 편집하는 도구입니다.

소개 자료: [LocalLLM_Unity_AI.pdf](LocalLLM_Unity_AI.pdf)

## 할 수 있는 일

| 기능 | 요청 예시 |
|---|---|
| 씬 조회 | 현재 씬에 있는 오브젝트 이름을 알려줘 |
| 오브젝트 생성 | 큐브 1개 만들고 이름을 Player로 해줘 |
| 위치·크기 변경 | Player를 (0, 1, 3) 위치로 옮기고 크기를 2배로 해줘 |
| 컴포넌트 연결 | Player에 Rotator 스크립트 붙여줘 |
| Inspector 값 변경 | Player의 Rotator speed 값을 90으로 바꿔줘 |
| C# 코드 수정 | Rotator에 public bool isRotating 변수를 추가해줘 |

재생·일시 정지, 에디터 레이아웃과 창 열기도 요청할 수 있습니다.

## 개발 환경

- Windows 10, Unity 6000.6.8f1 (URP)
- [Ollama](https://ollama.com/download), 모델 `qwen3.5:9b`
- Unity CLI 1.1.0 (기본 경로 `%LOCALAPPDATA%\Unity\bin\unity.exe`)
- Unity 패키지 `com.unity.pipeline` 1.0.1, `com.unity.nuget.newtonsoft-json` 3.2.2
- RTX 3070 8GB, RAM 24GB

다른 환경에서는 아직 시험하지 않았습니다.

## 설치

1. Ollama를 설치하고 모델을 내려받습니다.
   ```powershell
   ollama pull qwen3.5:9b
   ```
2. Unity CLI를 설치하고, Package Manager에서 위의 두 패키지를 추가합니다.
3. 이 저장소의 `Assets/LocalLLM` 폴더와 `Assets/LocalLLM.meta`를 Unity 프로젝트의 `Assets`에 복사합니다.
4. Unity 메뉴에서 **Tools → Local LLM → Chat**을 열고 **연결 + 도구 ON**을 누릅니다.

모델, 컨텍스트 크기, 승인 여부 등은 `Assets/LocalLLM/Settings/LocalLLMSettings.asset`에서 바꿉니다.

## 사용 전에 알아둘 점

- **백업을 만들지 않습니다.** 스크립트 저장은 항상 승인을 거치지만, 덮어쓰면 이전 내용은 남지 않습니다. Git 같은 버전 관리와 함께 쓰세요.
- 씬 오브젝트 변경은 기본 설정에서 승인 없이 바로 실행됩니다. 처음에는 테스트용 씬에서 사용해 보세요.
- 첫 응답은 모델을 불러오느라 1~2분 걸릴 수 있습니다. 불러오는 중에 중지하면 처음부터 다시 불러옵니다.
- AI 응답은 틀릴 수 있습니다. 여러 대상을 한 번에 요청하면 일부가 빠지기도 하니 결과를 Unity에서 확인하세요.
- 다른 씬 열기, 프리팹과 프로젝트 설정 편집은 지원하지 않습니다.
- 대화 기록은 프로젝트의 `LocalLLMLogs` 폴더에 저장됩니다. 설정에서 끌 수 있습니다.

## 폴더 구성

```text
Assets/LocalLLM/Editor/Chat/   채팅창, Ollama 통신
Assets/LocalLLM/Editor/Mcp/    Unity 도구, MCP 연결
Assets/LocalLLM/Settings/      설정 에셋
Assets/LocalLLM/VibeCoding/    예제 스크립트(Rotator)
LocalLLM_Unity_AI.pdf          소개 자료
```

이전 버전인 Unity Local AI(v0.2)는 커밋 기록에서 볼 수 있습니다.
