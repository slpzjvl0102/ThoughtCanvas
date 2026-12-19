# ThoughtCanvas

손글씨로 생각을 넓은 캔버스에 펼쳐 두면, AI가 그 필기를 읽어 주제별 문서와 구조화된 기록으로 정리해 주는 Windows 앱입니다.

- 플랫폼: Windows (S Pen 노트북 NT950QDA 기준으로 개발, 마우스·터치도 지원)
- 최신 버전: [Releases](https://github.com/slpzjvl0102/ThoughtCanvas/releases/latest)에서 `ThoughtCanvasApp-win-Setup.exe`
- 상태: 0.7.3에서 기능 추가를 마무리하고, 이후 버전은 성능 개선·리팩토링·버그 수정 위주로 진행 중입니다.

<!-- 스크린샷 자리: 손글씨 Canvas, AI가 만든 주제별 문서, 원본과 문서를 함께 보는 화면 -->

## 만든 이유

제 브레인스토밍용으로 만들었습니다. 생각은 손으로 자유롭게 펼치고, 그 내용을 나중에 찾고 쓸 수 있게 정리하는 일은 AI에게 맡기되, **원본 필기는 지우거나 바꾸지 않는** 도구가 필요했습니다.
AI가 만든 문서의 항목에서 그 내용이 나온 원본 필기를 열어 확인할 수 있습니다.

## 주요 기능

- **Infinite Canvas 필기:** Pen·Eraser·Lasso·Text 도구, S Pen 버튼으로 도구 전환, 두 손가락 이동·확대, Undo/Redo 50회, Dark mode.
- **AI 정리 (Gemini):** 필기를 구역별로 읽어 주제 → 분류 구조의 Markdown 문서와 구조화 기록(맥락·이유·상태·관계)을 만듭니다. 사용자가 고친 문서는 덮어쓰지 않고, AI의 갱신 제안을 문단별로 골라 반영합니다.
- **취소·보류 인식:** 글자 위의 취소선·X 표시는 취소로 보고 검토 문서에 따로 남깁니다. 애매하면 문서에 남기고 확인을 요청합니다.
- **검색:** 모든 Board의 필기 Text·문서·구조화 기록을 Keyword로 찾고, AI 관련 검색으로 Keyword가 없는 관련 아이디어도 찾습니다.
- **기기 간 작업:** Google Drive 폴더를 통해 PC와 노트북이 같은 Board를 이어 씁니다. 두 기기의 내용이 다르면 열기 전에 유지·교체·합치기를 고릅니다.
- **PC·노트북 공동 편집:** 같은 네트워크에서 Code로 참여해 실시간으로 함께 편집합니다(AES-GCM 암호화).
- **Export:** PNG, HTML, Markdown, JSON, PDF, 그리고 Notion Page로 보내기.
- **자동 업데이트:** 설치형 앱이 GitHub Release에서 새 버전을 받아 적용합니다.

## 기술 스택

- C# / WPF, .NET 10
- SQLite (Microsoft.Data.Sqlite) — Board 원본·Revision·문서·검증 기록 저장
- Google Gemini API — 필기 인식과 문서 정리
- Velopack — 설치와 자동 업데이트
- GitHub Actions — push마다 Windows 빌드와 자동 검증, 수동 Release 배포

## 설치와 실행

1. [Releases](https://github.com/slpzjvl0102/ThoughtCanvas/releases/latest)에서 `ThoughtCanvasApp-win-Setup.exe`를 받아 설치합니다. 코드 서명이 없어 처음 설치할 때 SmartScreen 경고가 나옵니다(추가 정보 → 실행).
2. 작업 → 연결 설정에서 기기 이름과 Google Drive 폴더 경로를 설정합니다.
3. AI 정리를 쓰려면 Gemini API key를 `GEMINI_API_KEY` 환경 변수나 연결 설정에 넣습니다.

## 개발

```
dotnet build -c Release
ThoughtCanvas.exe --self-test <결과 파일 경로>
```

.NET 10 SDK와 Windows가 필요합니다. 자동 검증은 앱 상단 오른쪽 "자동 검증" 버튼으로도 실행할 수 있습니다.

| 폴더 | 내용 |
|---|---|
| `Core` | Model, 저장(SQLite), 문서 |
| `Canvas` | 필기 Canvas (Layer 분리 렌더링, 선택, Text) |
| `Input` | S Pen Raw Input과 버튼 감지 |
| `AI` | Gemini 요청, 부분 갱신, 검색 |
| `Sync` | Drive 폴더 동기화, 공동 편집 |
| `Export` | HTML·Markdown·PDF·Notion |
| `UI` | MainWindow와 Dialog |
| `Update` | 자동 업데이트 |
| `Tests` | 자동 검증 |

## 문서

- [README.txt](README.txt): 자세한 사용법과 버전별 변경 내역
- [검증기록.txt](검증기록.txt): 버전별 검증·사용자 확인 기록
- [업데이트예정.txt](업데이트예정.txt): 예정·보류 작업
