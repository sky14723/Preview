# 업데이트 정보

Preview는 실행할 때 이 폴더의 `latest.json`을 읽어서 새 버전이 있는지 확인해요.

```json
{
  "version": "1.0.1",
  "published": "2026-12-05T00:00:00Z",
  "notes": "바뀐 내용",
  "files": {
    "win-x64":   { "url": "https://github.com/z3ro2201/Preview/releases/download/v1.0.1/Preview-1.0.1-win-x64.zip",   "sha256": "...", "size": 0 },
    "win-arm64": { "url": "https://github.com/z3ro2201/Preview/releases/download/v1.0.1/Preview-1.0.1-win-arm64.zip", "sha256": "...", "size": 0 }
  }
}
```

- 업데이트 파일(zip, 설치 프로그램)은 용량이 커서 저장소가 아닌 **GitHub Releases**에 올리고, 이 파일에는 버전과 주소, SHA-256만 적어요.
- 직접 고칠 필요는 없어요. `v1.0.1`처럼 태그를 올리면 Actions가 빌드, 릴리스 업로드, 이 파일 갱신까지 해요.

```powershell
git tag v1.0.1
git push origin v1.0.1
```
