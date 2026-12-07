using System.Collections.Concurrent;
using System.Runtime.InteropServices;

namespace Preview.Shell;

/// <summary>Friendly type names ("PowerShell 스크립트", "로그 파일") for the file list and status bars.</summary>
public static unsafe partial class FileTypeNames
{
    private static readonly Dictionary<string, string> s_known = new(StringComparer.OrdinalIgnoreCase)
    {
        [".txt"] = "텍스트 문서",
        [".log"] = "로그 파일",
        [".md"] = "마크다운 문서",
        [".markdown"] = "마크다운 문서",
        [".ps1"] = "파워셸 스크립트",
        [".psm1"] = "파워셸 모듈",
        [".psd1"] = "파워셸 데이터 파일",
        [".psd"] = "Photoshop 이미지",
        [".psb"] = "Photoshop 큰 문서",
        [".bat"] = "배치 파일",
        [".cmd"] = "명령 스크립트",
        [".sh"] = "셸 스크립트",
        [".json"] = "JSON 파일",
        [".xml"] = "XML 문서",
        [".xaml"] = "XAML 파일",
        [".csproj"] = "C# 프로젝트",
        [".sln"] = "Visual Studio 솔루션",
        [".yaml"] = "YAML 파일",
        [".yml"] = "YAML 파일",
        [".toml"] = "TOML 파일",
        [".ini"] = "구성 설정",
        [".cfg"] = "구성 설정",
        [".conf"] = "구성 설정",
        [".properties"] = "속성 파일",
        [".env"] = "환경 변수 파일",
        [".reg"] = "등록 항목",
        [".csv"] = "CSV 파일 (쉼표로 구분)",
        [".tsv"] = "TSV 파일 (탭으로 구분)",
        [".srt"] = "자막 파일",
        [".sql"] = "SQL 스크립트",
        [".html"] = "HTML 문서",
        [".htm"] = "HTML 문서",
        [".css"] = "CSS 스타일시트",
        [".js"] = "JavaScript 파일",
        [".jsx"] = "JavaScript (JSX) 파일",
        [".ts"] = "TypeScript 파일",
        [".tsx"] = "TypeScript (TSX) 파일",
        [".c"] = "C 소스 파일",
        [".h"] = "C 헤더 파일",
        [".cpp"] = "C++ 소스 파일",
        [".cc"] = "C++ 소스 파일",
        [".hpp"] = "C++ 헤더 파일",
        [".cs"] = "C# 소스 파일",
        [".java"] = "Java 소스 파일",
        [".kt"] = "Kotlin 소스 파일",
        [".py"] = "Python 스크립트",
        [".go"] = "Go 소스 파일",
        [".rs"] = "Rust 소스 파일",
        [".swift"] = "Swift 소스 파일",
        [".php"] = "PHP 스크립트",
        [".rb"] = "Ruby 스크립트",
        [".gitignore"] = "Git 제외 목록",
        [".pdf"] = "PDF 문서",
        [".zip"] = "ZIP 압축 파일",
        [".7z"] = "7z 압축 파일",
        [".rar"] = "RAR 압축 파일",
    };

    private static readonly ConcurrentDictionary<string, string> s_cache = new(StringComparer.OrdinalIgnoreCase);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct SHFILEINFOW
    {
        public nint hIcon;
        public int iIcon;
        public uint dwAttributes;
        public fixed char szDisplayName[260];
        public fixed char szTypeName[80];
    }

    [LibraryImport("shell32.dll", EntryPoint = "SHGetFileInfoW", StringMarshalling = StringMarshalling.Utf16)]
    private static partial nint SHGetFileInfo(string pszPath, uint dwFileAttributes, SHFILEINFOW* psfi, uint cbFileInfo, uint uFlags);

    public static string For(string path)
    {
        string ext = Path.GetExtension(path);
        if (string.IsNullOrEmpty(ext)) return "파일";
        if (s_known.TryGetValue(ext, out var known)) return known;
        return s_cache.GetOrAdd(ext, static e =>
        {
            try
            {
                SHFILEINFOW info;
                // SHGFI_TYPENAME | SHGFI_USEFILEATTRIBUTES: by extension only, no disk access.
                if (SHGetFileInfo("x" + e, 0x80, &info, (uint)sizeof(SHFILEINFOW), 0x400 | 0x10) != 0)
                {
                    string name = new(info.szTypeName);
                    if (!string.IsNullOrWhiteSpace(name)) return name;
                }
            }
            catch
            {
            }

            return $"{e[1..].ToUpperInvariant()} 파일";
        });
    }
}
