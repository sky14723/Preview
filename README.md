# Preview

가볍고 빠른 Windows용 미리보기 앱이에요. 이미지, PDF, 문서를 보고 간단한 이미지 편집을 할 수 있어요.

- **기술:** C# · .NET 10 · WinUI 3 (Windows App SDK) · Win2D · Native AOT
- **지원 OS:** Windows 10 (1809) 이상, x64 / ARM64
- 웹뷰를 쓰지 않고, 별도 런타임 설치 없이 폴더째 복사해서 실행할 수 있어요.

## 로드맵

1. 이미지 뷰어, 탐색기 화면, 기본 앱 연결 ✓
2. PDF 뷰어, 텍스트 뷰어 ✓
3. 문서 미리보기 (PowerPoint, Word, Excel, HWP, HWPX) ← 진행 중
4. 이미지 편집 (자르기, 회전, 크기 조절, 텍스트, 도형·연필, 사진 추가, 밝기·명암)
5. 설치 파일

## 탐색기 화면

파일 없이 실행하면 탐색기처럼 왼쪽에 폴더 트리, 오른쪽에 폴더 내용이 나와요.

- 보기 방식: 큰 아이콘(썸네일) / 자세히(이름, 수정한 날짜, 유형, 크기)
- 파일을 더블클릭하거나 Enter를 누르면 새 창에서 열려요. 목록 창은 그대로 남고, 보기 창은 Esc로 닫혀요. (연결 프로그램으로 바로 연 경우에는 Esc로 목록으로 갈 수 있어요.)
- 아직 미리보기를 지원하지 않는 파일은 Windows 기본 앱으로 열려요.
- 뒤로/앞으로 Alt+← / Alt+→, 상위 폴더 Alt+↑ 또는 Backspace, 새로 고침 F5, 주소창에 경로 입력

## 파일 연결 (기본 앱)

탐색기 화면 오른쪽 위 **파일 연결**을 누르면 Preview로 열 형식을 고를 수 있어요. 이미지, PDF, 텍스트, 오피스 문서, 한글 문서 묶음별로 또는 확장자별로 체크하면 돼요(관리자 권한 불필요).

"적용하고 설정 열기"를 누르면 Windows에 등록되고 기본 앱 설정 화면이 열려요. Windows 10/11은 앱이 스스로 기본 앱이 될 수 없게 막아두어서, 설정 화면에서 Preview를 한 번 골라 주셔야 해요. "모두 해제"는 Preview가 등록한 내용을 전부 지워요.

앱 폴더를 다른 곳으로 옮겼다면 Preview를 한 번 실행하면 등록 경로가 자동으로 바뀌어요.

## 이미지 뷰어

지원 형식: JPG, PNG, GIF(첫 프레임), BMP, TIFF, WebP, ICO, JPEG XR, HEIC/HEIF·AVIF(Microsoft Store 확장 설치 시)

| 동작 | 키 / 마우스 |
| --- | --- |
| 파일 열기 / 폴더 열기 | Ctrl+O / Ctrl+Shift+O, 또는 창에 끌어다 놓기 |
| 다음 / 이전 | → ← · PageDown PageUp · Space Backspace |
| 처음 / 마지막 | Home / End |
| 확대 / 축소 | + / − · 마우스 휠 |
| 화면에 맞춤 / 원본 크기 | 0 / 1 · 더블클릭 |
| 이동 | 마우스 드래그 |
| 회전(보기만, 파일은 안 바뀜) | L / R |
| 썸네일 보이기·숨기기 | T |
| 전체 화면 | F11 (나가기 Esc) |

명령줄에서 `Preview.exe <파일 또는 폴더>`로 바로 열 수도 있어요.

## PDF 뷰어

PDFium(Chrome의 PDF 엔진)으로 그려요. 화면에 보이는 쪽만 화면 해상도에 맞춰 그려서 큰 문서도 가벼워요.

| 동작 | 키 / 마우스 |
| --- | --- |
| 확대 / 축소 | Ctrl + 마우스 휠 · Ctrl++ / Ctrl+- |
| 폭 맞춤 / 쪽 맞춤 | Ctrl+0 / Ctrl+9 |
| 쪽 이동 | 툴바의 쪽 번호 입력 · PageUp / PageDown |
| 찾기 | Ctrl+F, 다음 Enter·F3, 이전 Shift+Enter·Shift+F3 |
| 목록으로 | Esc |

암호가 걸린 PDF는 암호를 물어봐요.

## 텍스트 뷰어

.txt, .log, .md, .csv, .json, .xml, 소스 코드 등. 인코딩(UTF-8, UTF-16, 한글 EUC-KR/CP949)을 자동으로 알아내요. 자동 줄 바꿈 켜기·끄기, 글자 크기 Ctrl++ / Ctrl+-. 8MB가 넘는 파일은 앞부분만 보여줘요.

## 문서 미리보기

Word·PowerPoint·Excel(.docx .doc .pptx .ppt .xlsx .xls 등), 한글(.hwp .hwpx)을 Preview 창 안에서 보여줘요.

- **Windows 미리보기 기능**을 써요. 탐색기 미리보기 창과 같은 부품이라 원본 모양 그대로 보이고, Word·한글 프로그램 창은 열리지 않아요. 이 부품은 Microsoft Office나 한컴오피스(무료 한컴오피스 뷰어 포함)를 설치하면 함께 설치돼요.
- 그 부품이 없는 PC에서는 **글자만 뽑아서** 보여줘요. docx, pptx, xlsx, hwpx, hwp(5.0)를 지원해요. 배포용·암호 걸린 한글 문서는 앞부분 미리보기 글자만 보여요.
- 툴바의 "텍스트로 보기"로 언제든 글자만 볼 수 있고, "원래 프로그램으로 열기"로 Word·한글에서 열 수 있어요.

## 빌드

Visual Studio 2026(“WinUI 애플리케이션 개발” 워크로드) 또는 .NET 10 SDK와 C++ 빌드 도구가 필요해요.

```powershell
dotnet publish src/Preview/Preview.csproj -c Release -r win-x64 -p:Platform=x64 -o out/win-x64
```

`out/win-x64/Preview.exe`를 실행하면 돼요. GitHub에 올릴 때마다 Actions가 x64·ARM64로 빌드하고, 결과물을 Artifacts로 내려받을 수 있어요.
