# Preview

가볍고 빠른 Windows용 미리보기 앱이에요. 이미지, PDF, 문서를 보고 간단한 이미지 편집을 할 수 있어요.

- **기술:** C# · .NET 10 · WinUI 3 (Windows App SDK) · Win2D · Native AOT
- **지원 OS:** Windows 10 (1809) 이상, x64 / ARM64
- 웹뷰를 쓰지 않고, 별도 런타임 설치 없이 폴더째 복사해서 실행할 수 있어요.

## 로드맵

1. 이미지 뷰어, 탐색기 화면, 기본 앱 연결 ✓
2. PDF 뷰어, 텍스트 뷰어 ✓
3. 문서 미리보기 (PowerPoint, Word, Excel, HWP, HWPX) ✓
4. 이미지 편집 (자르기, 회전, 크기 조절, 텍스트, 도형·연필, 사진 추가, 밝기·명암) ← 진행 중
5. 설치 파일

## 탐색기 화면

파일 없이 실행하면 탐색기처럼 왼쪽에 폴더 트리, 오른쪽에 폴더 내용이 나와요.

- 보기 방식: 큰 아이콘(썸네일) / 자세히(이름, 수정한 날짜, 유형, 크기)
- Preview로 열 수 있는 파일만 보여요("보기 > 모든 파일 보기"로 전부 볼 수 있어요). 파일을 더블클릭하거나 Enter를 누르면 새 창에서 열려요. 목록 창은 그대로 남고, 보기 창은 Esc로 닫혀요. (연결 프로그램으로 바로 연 경우에는 Esc로 목록으로 갈 수 있어요.)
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

### 카메라 RAW

DNG, CR2, CR3, NEF, ARW, ORF, RW2, RAF, PEF, SRW 등 카메라 RAW도 열려요. Store의 "Raw Image Extension"이 있으면 RAW를 직접 현상해서 보여주고, 없으면 카메라가 파일 안에 넣어 둔 JPEG 미리보기(보통 원본 크기)를 찾아 보여줘요. 상태 표시줄에 "RAW 내장 미리보기"라고 나와요.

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

- **PowerPoint(.pptx .pptm .ppsx)는 앱이 직접 그려요.** 왼쪽에 슬라이드 목록이 나오고 ←/→, PageUp/PageDown, 마우스 휠로 넘겨요. 글상자, 그림, 기본·자유 도형, 표, 배경, 테마 색·글꼴을 그리고 차트·SmartArt·효과는 빠져요. "Windows 미리보기로 보기"로 바꿀 수 있어요.
- 그 밖의 문서는 **Windows 미리보기 기능**을 써요. 탐색기 미리보기 창과 같은 부품이라 원본 모양 그대로 보이고, Word·한글 프로그램 창은 열리지 않아요. 이 부품은 Microsoft Office나 한컴오피스(무료 한컴오피스 뷰어 포함)를 설치하면 함께 설치돼요.
- 그 부품이 없는 PC에서는 **글자만 뽑아서** 보여줘요. docx, pptx, xlsx, hwpx, hwp(5.0)를 지원해요. 배포용·암호 걸린 한글 문서는 앞부분 미리보기 글자만 보여요.
- 툴바의 "텍스트로 보기"로 언제든 글자만 볼 수 있고, "원래 프로그램으로 열기"로 Word·한글에서 열 수 있어요.

## 압축 파일

zip, 7z, rar, tar, gz, bz2, xz, zst, cbz/cbr/cb7(만화책)을 [SharpCompress](https://github.com/adamhathcock/sharpcompress)(MIT)로 열어요.

- 압축 파일을 열면 안에 든 파일 목록이 나오고, 폴더로 들어가고(Enter·더블클릭) 나올(Backspace) 수 있어요.
- 이미지는 **압축을 풀지 않고** 메모리에서 바로 보여줘요. 뷰어에서 ←/→로 같은 폴더의 다음 그림으로 넘어가고, Esc를 누르면 압축 목록으로 돌아와요.
- PDF, 문서, 동영상 같은 다른 파일은 그 파일 하나만 임시 폴더에 꺼내서 열어요.
- "압축 풀기"로 전체를 압축 파일 옆 폴더에 풀 수 있어요. 한국어 Windows에서 만든 zip(CP949 파일 이름)도 깨지지 않아요.
- 암호가 걸린 파일은 아직 열 수 없어요.

## 동영상·음악

mp4, mov, mkv, webm, avi, wmv, ts, 3gp 등 동영상과 mp3, m4a, wav, flac, ogg 등 음악을 Windows 기본 재생 엔진(Media Foundation)으로 틀어요. 하드웨어 가속을 쓰고, 설치된 코덱을 그대로 써요.

- Space 재생/일시 정지, ←/→ 10초 이동(Ctrl은 1분), ↑/↓ 볼륨, M 음소거, L 반복, F 전체 화면
- HEVC(H.265)는 Store의 "HEVC Video Extensions", VP9·AV1 webm/mkv는 "VP9 Video Extensions"·"AV1 Video Extension"이 필요할 수 있어요.
- 파일 연결 화면에도 "동영상"·"음악"이 생겼고, 처음엔 꺼져 있어요.
- Windows가 못 트는 파일(flv, rmvb, vob, 코덱이 없는 HEVC·VP9·AV1 등)은 **ffmpeg로 H.264/AAC MP4로 바꿔서** 틀어요. H.264 영상은 다시 인코딩하지 않고 그릇만 바꿔서 빨라요. 변환 결과는 `%LOCALAPPDATA%\Preview\media-cache`에 최대 4GB까지 저장해 두고, 같은 파일은 다시 바꾸지 않아요.
- ffmpeg는 앱에 넣지 않아요(라이선스·용량). 없으면 화면의 "ffmpeg 설치 (winget)" 버튼으로 `Gyan.FFmpeg`를 사용자 계정에 설치해요. winget이 없으면 내려받는 곳 링크를 보여줘요.

## 이미지 편집

뷰어에서 **편집** 버튼(또는 E)을 누르면 들어가요.

| 도구 | 키 | 사용법 |
| --- | --- | --- |
| 선택·이동 | V | 개체를 눌러 선택, 끌어서 이동, 파란 네모로 크기 조절, Delete로 삭제, 빈 곳을 끌면 화면 이동 |
| 연필 | P | 끌어서 그리기 |
| 사각형 / 원 / 선 / 화살표 | R / O / L / A | 끌어서 그리기, "도형 채우기"로 속 채우기 |
| 텍스트 | T | 누른 곳에 입력, Ctrl+Enter로 완료. 선택 도구에서 글자를 더블클릭하면 다시 고칠 수 있어요 |
| 자르기 | C | 남길 영역을 끌어서 고르고 Enter |

- 사진 추가: 다른 사진을 불러와 개체로 올려요. 옮기고 크기를 바꿀 수 있어요.
- 회전·반전, 크기 조절, 밝기·명암(사진에만 적용)
- 색·두께·글자 크기는 선택한 개체에도 바로 적용돼요.
- 실행 취소 Ctrl+Z, 다시 실행 Ctrl+Y, 저장 Ctrl+S(원본 덮어쓰기 전 한 번 확인), 다른 이름으로 저장 Ctrl+Shift+S
- 마우스 휠로 확대·축소, 가운데 버튼 끌기로 화면 이동
- 자르기·회전·크기 조절을 하면 그 위의 개체는 사진에 합쳐져요.
- WebP·HEIC 등 저장할 수 없는 형식은 PNG/JPEG 등으로 다른 이름으로 저장해요.

## 오류 안내

- 앱이 돌아가는 중에 오류가 나면 "오류가 발생했어요" 창으로 알려주고, 가능하면 앱은 계속 쓸 수 있어요. 더 이어갈 수 없는 오류면 닫히기 전에 알려줘요.
- 앱이 갑자기 꺼졌다면(네이티브 오류, 강제 종료 포함) 다음에 켤 때 "지난번에 앱이 비정상 종료됐어요" 창이 뜨고, 남은 오류 기록을 보여주고 복사하거나 기록 폴더를 열 수 있어요.
- 기록은 `%LOCALAPPDATA%\Preview\crash.log`, `diagnostics.log`에 남아요.

## 빌드

Visual Studio 2026(“WinUI 애플리케이션 개발” 워크로드) 또는 .NET 10 SDK와 C++ 빌드 도구가 필요해요.

```powershell
dotnet publish src/Preview/Preview.csproj -c Release -r win-x64 -p:Platform=x64 -o out/win-x64
```

`out/win-x64/Preview.exe`를 실행하면 돼요. GitHub에 올릴 때마다 Actions가 x64·ARM64로 빌드하고, 결과물을 Artifacts로 내려받을 수 있어요.
